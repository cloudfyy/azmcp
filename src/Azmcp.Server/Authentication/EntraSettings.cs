using System.Security.Claims;
using Azmcp.Server.Models;

namespace Azmcp.Server.Authentication;

public sealed record EntraSettings(
    string TenantId,
    string ClientId,
    string? ClientSecret,
    Uri Resource,
    bool UseOnBehalfOf,
    AzureCloudSettings Cloud)
{
    public const string RequiredScope = "Mcp.Tools.ReadWrite";
    public const string RequiredRole = "Mcp.Tools.ReadWrite.All";
    public const string RequiredIsolationScope = "Mcp.Tools.Isolate";
    public const string RequiredIsolationRole = "Mcp.Tools.Isolate.All";
    public bool IsAzureChina => Cloud.AuthorityHost == Azure.Identity.AzureAuthorityHosts.AzureChina;
    public string Authority => IsAzureChina
        ? $"https://login.partner.microsoftonline.cn/{TenantId}/v2.0"
        : $"{Cloud.AuthorityHost.AbsoluteUri.TrimEnd('/')}/{TenantId}/v2.0";
    public string AuthorizationServer => IsAzureChina
        ? $"https://login.partner.microsoftonline.cn/{TenantId}/oauth21/2026-08"
        : Authority;

    public static EntraSettings Load(IConfiguration configuration, AzureCloudSettings cloud)
    {
        if (!Guid.TryParse(configuration["Entra:TenantId"], out var tenant) || tenant == Guid.Empty
            || !Guid.TryParse(configuration["Entra:ClientId"], out var client) || client == Guid.Empty)
        {
            throw new ToolInputException("HTTP requires Entra__TenantId and Entra__ClientId as nonempty UUIDs.");
        }

        var strategy = configuration["AzureAuth:Strategy"] ?? "HostingEnvironmentIdentity";
        if (strategy is not ("OnBehalfOf" or "HostingEnvironmentIdentity"))
        {
            throw new ToolInputException("AzureAuth__Strategy must be OnBehalfOf or HostingEnvironmentIdentity.");
        }

        var secret = configuration["Entra:ClientSecret"];
        if (strategy == "OnBehalfOf" && string.IsNullOrWhiteSpace(secret))
        {
            throw new ToolInputException(
                "HTTP OBO requires Entra__ClientSecret. Supply it securely through an environment variable or secret store.");
        }

        if (!Uri.TryCreate(configuration["Mcp:Resource"], UriKind.Absolute, out var resource)
            || resource.AbsolutePath != "/mcp"
            || !string.IsNullOrEmpty(resource.UserInfo)
            || !string.IsNullOrEmpty(resource.Query)
            || !string.IsNullOrEmpty(resource.Fragment)
            || (resource.Scheme != Uri.UriSchemeHttps
                && (resource.Scheme != Uri.UriSchemeHttp || !resource.IsLoopback)))
        {
            throw new ToolInputException(
                "Mcp__Resource must be an HTTPS URL ending in /mcp, without user info, query, or fragment. HTTP is allowed only on loopback.");
        }

        return new(tenant.ToString(), client.ToString(), secret, resource, strategy == "OnBehalfOf", cloud);
    }

    public static bool HasToolPermission(ClaimsPrincipal user) =>
        user.FindAll("scp").Any(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(RequiredScope, StringComparer.Ordinal))
        || user.FindAll("roles").Any(claim => claim.Value == RequiredRole);

    public static bool HasIsolationPermission(ClaimsPrincipal user) =>
        user.FindAll("scp").Any(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(RequiredIsolationScope, StringComparer.Ordinal))
        || user.FindAll("roles").Any(claim => claim.Value == RequiredIsolationRole);
}
