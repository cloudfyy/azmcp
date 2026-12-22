using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azure.Core;

namespace Azmcp.Server.Services;

public sealed class ArmRequestException(int status, string operation) : Exception(
    $"ARM {operation} failed with HTTP {status}.")
{
    public int Status { get; } = status;
}

public sealed class AppServiceIsolationExecutor(
    IAzureTokenCredentialProvider credentialProvider,
    IHttpClientFactory httpClientFactory,
    AzureCloudSettings cloud,
    IsolationSettings settings) : IAppServiceIsolationExecutor
{
    private static readonly Regex BareETagPattern = new(
        "^[A-Za-z0-9._:-]{1,128}$",
        RegexOptions.CultureInvariant);

    public async Task<AppServiceBaseline> ReadBaselineAsync(
        string resourceId,
        CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(HttpMethod.Get, resourceId, cancellationToken);
        using var client = httpClientFactory.CreateClient("arm");
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, "read App Service state");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var properties = document.RootElement.GetProperty("properties");
        var kind = document.RootElement.TryGetProperty("kind", out var kindProperty)
            ? kindProperty.GetString()
            : null;
        var publicNetworkAccess = properties.TryGetProperty("publicNetworkAccess", out var access)
            ? access.GetString()
            : null;
        var state = properties.TryGetProperty("state", out var stateProperty)
            ? stateProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(kind)
            || string.IsNullOrWhiteSpace(publicNetworkAccess)
            || string.IsNullOrWhiteSpace(state))
        {
            throw new InvalidOperationException(
                "Web site GET did not return kind, publicNetworkAccess, and state.");
        }

        var id = document.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("App Service GET returned no resource ID.");
        var etag = ReadStrongETag(response.Headers);
        var hash = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\n',
                AzureResourceId.Normalize(id), kind, publicNetworkAccess, state))));
        return new AppServiceBaseline(id, kind, publicNetworkAccess, state, etag, hash);
    }

    public async Task DisablePublicNetworkAsync(
        string resourceId,
        string? baselineETag,
        CancellationToken cancellationToken)
    {
        settings.EnsureCanIsolate(resourceId);

        using var request = await CreateRequestAsync(
            HttpMethod.Patch,
            resourceId,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(baselineETag)
            || !EntityTagHeaderValue.TryParse(baselineETag, out var etag)
            || etag.IsWeak
            || etag.Tag == "*")
        {
            throw new InvalidOperationException(
                "The App Service isolation PATCH requires a valid ETag for an If-Match condition.");
        }

        request.Headers.IfMatch.Add(etag);
        request.Content = new StringContent(
            """{"properties":{"publicNetworkAccess":"Disabled"}}""",
            Encoding.UTF8,
            "application/json");
        using var client = httpClientFactory.CreateClient("arm");
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, "disable App Service public network access");
    }

    private static string? ReadStrongETag(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("ETag", out var rawValues))
        {
            return null;
        }

        var values = rawValues.ToArray();
        if (values.Length != 1)
        {
            return null;
        }

        var value = values[0];
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 128
            || value.Any(char.IsControl)
            || value.Contains(',', StringComparison.Ordinal))
        {
            return null;
        }

        if (EntityTagHeaderValue.TryParse(value, out var parsed))
        {
            return parsed.IsWeak || parsed.Tag == "*" ? null : parsed.ToString();
        }

        return BareETagPattern.IsMatch(value) ? $"\"{value}\"" : null;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string resourceId,
        CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateWebSite(resourceId))
        {
            throw new InvalidOperationException("The Web App or Function App resource ID is invalid.");
        }

        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        var token = await credential.GetTokenAsync(
            new TokenRequestContext([cloud.ArmTokenScope]),
            cancellationToken);
        var uri = new Uri(
            cloud.ArmEndpoint,
            $"{resourceId.TrimStart('/')}?api-version={settings.ArmApiVersion}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        await response.Content.CopyToAsync(Stream.Null);
        throw new ArmRequestException((int)response.StatusCode, operation);
    }
}
