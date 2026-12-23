using Azmcp.Server.Authentication;
using Azure.Core;
using Azure.Identity;

namespace Azmcp.Server.Services.Notifications;

public sealed class NotificationTokenCredentialProvider(
    IAzureTokenCredentialProvider hostingCredentialProvider,
    IsolationSettings settings) : INotificationTokenCredentialProvider
{
    private readonly TokenCredential? _dedicatedCredential = CreateDedicatedCredential(settings);

    public Task<TokenCredential> GetCredentialAsync(CancellationToken cancellationToken) =>
        _dedicatedCredential is null
            ? hostingCredentialProvider.GetCredentialAsync(cancellationToken)
            : Task.FromResult(_dedicatedCredential);

    private static TokenCredential? CreateDedicatedCredential(IsolationSettings settings)
    {
        var clientId = settings.Notification?.ManagedIdentityClientId;
        return string.IsNullOrWhiteSpace(clientId)
            ? null
            : new ManagedIdentityCredential(
                ManagedIdentityId.FromUserAssignedClientId(clientId.Trim()));
    }
}
