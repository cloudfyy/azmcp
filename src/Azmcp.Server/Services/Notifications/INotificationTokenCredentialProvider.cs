using Azure.Core;

namespace Azmcp.Server.Services.Notifications;

public interface INotificationTokenCredentialProvider
{
    Task<TokenCredential> GetCredentialAsync(CancellationToken cancellationToken);
}
