using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        var isAppServiceEnvironment = false;
        if (properties.TryGetProperty("hostingEnvironmentProfile", out var hostingEnvironment)
            && hostingEnvironment.ValueKind != JsonValueKind.Null)
        {
            if (hostingEnvironment.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    "App Service GET returned an invalid hostingEnvironmentProfile.");
            }

            isAppServiceEnvironment = true;
        }

        if (string.IsNullOrWhiteSpace(kind)
            || string.IsNullOrWhiteSpace(publicNetworkAccess)
            || string.IsNullOrWhiteSpace(state))
        {
            throw new InvalidOperationException(
                "Web site GET did not return kind, publicNetworkAccess, and state.");
        }

        var id = document.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("App Service GET returned no resource ID.");
        var etag = ReadETag(response);
        var hash = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\n',
                AzureResourceId.Normalize(id), kind, publicNetworkAccess, state))));
        return new AppServiceBaseline(
            id, kind, publicNetworkAccess, state, etag, hash, isAppServiceEnvironment);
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
            || !EntityTagHeaderValue.TryParse(baselineETag, out var etag))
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

    private static string? ReadETag(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } parsed)
        {
            return parsed.Tag;
        }

        if (!response.Headers.TryGetValues("ETag", out var values))
        {
            return null;
        }

        var raw = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var isWeak = raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase);
        var opaqueTag = isWeak ? raw[2..].Trim() : raw;
        if (opaqueTag.Contains('"', StringComparison.Ordinal)
            || !EntityTagHeaderValue.TryParse($"\"{opaqueTag}\"", out parsed))
        {
            return null;
        }

        return isWeak
            ? new EntityTagHeaderValue(parsed.Tag, isWeak: true).Tag
            : parsed.Tag;
    }
}
