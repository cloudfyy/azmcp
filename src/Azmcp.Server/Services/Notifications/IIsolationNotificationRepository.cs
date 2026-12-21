using Azmcp.Server.Models;

namespace Azmcp.Server.Services.Notifications;

public interface IIsolationNotificationRepository
{
    Task<int> FailExpiredLeasesAsync(CancellationToken cancellationToken);

    Task<IsolationNotification?> ClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> MarkAcceptedAsync(
        Guid notificationId,
        string leaseOwner,
        CancellationToken cancellationToken);

    Task<bool> RequeueAsync(
        Guid notificationId,
        string leaseOwner,
        DateTimeOffset nextAttemptAt,
        string lastError,
        CancellationToken cancellationToken);

    Task<bool> MarkFailedAsync(
        Guid notificationId,
        string leaseOwner,
        string lastError,
        CancellationToken cancellationToken);
}
