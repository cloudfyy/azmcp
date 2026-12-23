using Azure.Core;

namespace Azmcp.Server.Authentication;

public static class AzureTokenCredentialExtensions
{
    public static ValueTask<AccessToken> GetAccessTokenAsync(
        this TokenCredential credential,
        string scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        return credential.GetTokenAsync(
            new TokenRequestContext([scope]),
            cancellationToken);
    }
}
