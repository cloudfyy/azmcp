using System.Security.Claims;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication;

namespace Azmcp.Server.Authentication;

public sealed class OnBehalfOfTokenCredentialProvider(
    IHttpContextAccessor httpContextAccessor,
    EntraSettings settings) : IAzureTokenCredentialProvider
{
    public async Task<TokenCredential> GetCredentialAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = httpContextAccessor.HttpContext
            ?? throw new UnauthorizedAccessException("OBO requires an authenticated HTTP request.");
        ValidateCaller(context.User, settings.TenantId);
        var assertion = await context.GetTokenAsync("access_token");
        if (string.IsNullOrWhiteSpace(assertion))
        {
            throw new UnauthorizedAccessException("OBO requires the authenticated user's access token.");
        }

        var secret = settings.ClientSecret
            ?? throw new InvalidOperationException("OBO client credentials are not configured.");
        return new OnBehalfOfCredential(settings.TenantId, settings.ClientId, secret, assertion,
            new OnBehalfOfCredentialOptions { AuthorityHost = settings.Cloud.AuthorityHost });
    }

    internal static void ValidateCaller(ClaimsPrincipal user, string tenant)
    {
        if (user.Identity?.IsAuthenticated != true
            || !string.Equals(user.FindFirst("tid")?.Value, tenant, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("OBO requires an authenticated user in the configured tenant.");
        }

        if (string.Equals(user.FindFirst("idtyp")?.Value, "app", StringComparison.OrdinalIgnoreCase)
            || !user.HasClaim(claim => claim.Type == "scp" && !string.IsNullOrWhiteSpace(claim.Value)))
        {
            throw new UnauthorizedAccessException("OBO requires a delegated user token, not an application-only token.");
        }
    }
}
