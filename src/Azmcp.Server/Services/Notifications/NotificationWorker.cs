using Azmcp.Server.Models;

namespace Azmcp.Server.Services.Notifications;

public sealed class NotificationWorker(
    IsolationSettings settings,
    IIsolationNotificationRepository repository,
    NotificationOperationProcessor processor,
    ILogger<NotificationWorker> logger) : BackgroundService
{
    private readonly string _workerId =
        $"{Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID") ?? Environment.MachineName}:notifications:{Environment.ProcessId}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Notification is not { IsActive: true } notificationSettings)
        {
            return;
        }

        logger.LogInformation(
            "PostgreSQL notification worker started. WorkerId={WorkerId}",
            _workerId);
        while (!stoppingToken.IsCancellationRequested)
        {
            IsolationNotification? notification;
            try
            {
                var expired = await repository.FailExpiredLeasesAsync(stoppingToken);
                if (expired > 0)
                {
                    logger.LogWarning(
                        "Notification leases expired with an unknown Graph outcome. Count={Count}",
                        expired);
                }

                notification = await repository.ClaimNextAsync(
                    _workerId,
                    TimeSpan.FromSeconds(notificationSettings.WorkerLeaseDurationSeconds),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Notification worker could not claim a PostgreSQL outbox row. ExceptionType={ExceptionType}",
                    exception.GetType().Name);
                await DelayAsync(notificationSettings.WorkerPollIntervalSeconds, stoppingToken);
                continue;
            }

            if (notification is null)
            {
                await DelayAsync(notificationSettings.WorkerPollIntervalSeconds, stoppingToken);
                continue;
            }

            try
            {
                await processor.ProcessAsync(notification, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Notification processing failed. NotificationId={NotificationId} ExceptionType={ExceptionType}",
                    notification.NotificationId, exception.GetType().Name);
                await DelayAsync(notificationSettings.WorkerPollIntervalSeconds, stoppingToken);
            }
        }

        logger.LogInformation(
            "PostgreSQL notification worker stopped. WorkerId={WorkerId}",
            _workerId);
    }

    private static async Task DelayAsync(int seconds, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
