using Azmcp.Server.Authentication;

namespace Azmcp.Server.Authentication;

public sealed class AzureAccessTokenProvider(
    IAzureTokenCredentialProvider credentialProvider) : IAzureAccessTokenProvider
{
    public async Task<string> GetAccessTokenAsync(
        string scope,
        CancellationToken cancellationToken)
    {
        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        var token = await credential.GetAccessTokenAsync(scope, cancellationToken);
        return token.Token;
    }
}
