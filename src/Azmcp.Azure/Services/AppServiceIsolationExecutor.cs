using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class AppServiceIsolationExecutor(
    IArmResourceClient armClient,
    IsolationSettings settings) : IAppServiceIsolationExecutor
{
    public Task<AppServiceBaseline> ReadBaselineAsync(
        string resourceId,
        CancellationToken cancellationToken) =>
        ReadBaselineAsync(resourceId, isPreview: false, cancellationToken);

    public Task<AppServiceBaseline> ReadPreviewBaselineAsync(
        string resourceId,
        CancellationToken cancellationToken) =>
        ReadBaselineAsync(resourceId, isPreview: true, cancellationToken);

    private async Task<AppServiceBaseline> ReadBaselineAsync(
        string resourceId,
        bool isPreview,
        CancellationToken cancellationToken)
    {
        EnsureWebSiteResourceId(resourceId);
        using var response = await armClient.ReadAsync(
            resourceId,
            settings.ArmApiVersion,
            "read App Service state",
            isPreview,
            cancellationToken);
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

        if (string.IsNullOrWhiteSpace(baselineETag)
            || !EntityTagHeaderValue.TryParse(baselineETag, out var etag))
        {
            throw new InvalidOperationException(
                "The App Service isolation PATCH requires a valid ETag for an If-Match condition.");
        }

        EnsureWebSiteResourceId(resourceId);
        using var response = await armClient.SendAsync(
            HttpMethod.Patch,
            resourceId,
            settings.ArmApiVersion,
            "disable App Service public network access",
            """{"properties":{"publicNetworkAccess":"Disabled"}}""",
            etag,
            cancellationToken);
    }

    private static void EnsureWebSiteResourceId(string resourceId)
    {
        if (!AzureResourceId.TryValidateWebSite(resourceId))
        {
            throw new InvalidOperationException("The Web App or Function App resource ID is invalid.");
        }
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
