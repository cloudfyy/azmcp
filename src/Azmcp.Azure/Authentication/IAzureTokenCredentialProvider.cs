using Azure.Core;

namespace Azmcp.Server.Authentication;

public interface IAzureTokenCredentialProvider
{
    Task<TokenCredential> GetCredentialAsync(CancellationToken cancellationToken);
}
