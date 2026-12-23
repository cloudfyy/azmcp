using Azmcp.Server.Authentication;
using Azmcp.Server.Services.Notifications;

namespace Azmcp.Server.Services.Notifications;

public sealed class NotificationAccessTokenProvider(
    INotificationTokenCredentialProvider credentialProvider) : INotificationAccessTokenProvider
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
