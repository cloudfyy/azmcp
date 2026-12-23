using Azmcp.Server.Models;

namespace Azmcp.Server.Services.Notifications;

public sealed class NotificationOperationProcessor(
    IsolationSettings settings,
    IIsolationNotificationRepository repository,
    IGraphMailSender sender,
    ILogger<NotificationOperationProcessor> logger)
{
    public async Task ProcessAsync(
        IsolationNotification notification,
        CancellationToken cancellationToken)
    {
        if (settings.Notification is null)
        {
            return;
        }

        if (notification.AttemptCount > settings.Notification.WorkerMaxAttempts)
        {
            await MarkFailedAsync(
                notification,
                $"Maximum notification attempts ({settings.Notification.WorkerMaxAttempts}) exceeded.",
                cancellationToken);
            return;
        }

        try
        {
            await sender.SendAsync(
                notification,
                notification.SaveToSentItems,
                cancellationToken);
            if (!await repository.MarkAcceptedAsync(
                    notification.NotificationId,
                    notification.LeaseOwner!,
                    cancellationToken))
            {
                logger.LogWarning(
                    "Notification lease was lost after Graph acceptance. NotificationId={NotificationId}",
                    notification.NotificationId);
                return;
            }

            logger.LogInformation(
                "Isolation notification accepted by Microsoft Graph. NotificationId={NotificationId} OperationId={OperationId}",
                notification.NotificationId, notification.OperationId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await HandleFailureAsync(notification, exception, cancellationToken);
        }
    }

    private async Task HandleFailureAsync(
        IsolationNotification notification,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var safeError = SafeError(exception);
        if (!IsTransient(exception)
            || notification.AttemptCount >= settings.Notification!.WorkerMaxAttempts)
        {
            await MarkFailedAsync(notification, safeError, cancellationToken);
            return;
        }

        var nextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(
            CalculateRetryDelaySeconds(notification.AttemptCount));
        if (!await repository.RequeueAsync(
                notification.NotificationId,
                notification.LeaseOwner!,
                nextAttemptAt,
                safeError,
                cancellationToken))
        {
            logger.LogWarning(
                "Notification lease was lost while scheduling retry. NotificationId={NotificationId}",
                notification.NotificationId);
            return;
        }

        logger.LogWarning(
            "Isolation notification requeued. NotificationId={NotificationId} Attempt={Attempt} NextAttemptAt={NextAttemptAt} Error={Error}",
            notification.NotificationId, notification.AttemptCount, nextAttemptAt, safeError);
    }

    private async Task MarkFailedAsync(
        IsolationNotification notification,
        string error,
        CancellationToken cancellationToken)
    {
        if (!await repository.MarkFailedAsync(
                notification.NotificationId,
                notification.LeaseOwner!,
                error,
                cancellationToken))
        {
            logger.LogWarning(
                "Notification lease was lost before failure recording. NotificationId={NotificationId}",
                notification.NotificationId);
            return;
        }

        logger.LogError(
            "Isolation notification failed permanently. NotificationId={NotificationId} OperationId={OperationId} Error={Error}",
            notification.NotificationId, notification.OperationId, error);
    }

    private int CalculateRetryDelaySeconds(int attemptCount)
    {
        var notification = settings.Notification!;
        var exponent = Math.Max(0, Math.Min(10, attemptCount - 1));
        var delay = notification.WorkerRetryBaseSeconds * Math.Pow(2, exponent);
        return (int)Math.Min(notification.WorkerRetryMaxSeconds, delay);
    }

    private static bool IsTransient(Exception exception) =>
        exception is HttpRequestException
        || exception is GraphMailRequestException { Status: 408 or 429 or >= 500 };

    private static string SafeError(Exception exception) =>
        exception switch
        {
            GraphMailRequestException graph => $"Graph HTTP {graph.Status}",
            HttpRequestException => nameof(HttpRequestException),
            _ => exception.GetType().Name
        };
}
