using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class IsolationWorker(
    IsolationSettings settings,
    IIsolationRepository repository,
    IIsolationOperationProcessor processor,
    ILogger<IsolationWorker> logger) : BackgroundService
{
    private readonly string _workerId =
        $"{Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID") ?? Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "PostgreSQL isolation worker started. WorkerId={WorkerId}",
            _workerId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var expiredCount = await repository.ExpirePendingPreviewsAsync(stoppingToken);
                if (expiredCount > 0)
                {
                    logger.LogInformation(
                        "Expired isolation previews completed. Count={Count}",
                        expiredCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "PostgreSQL isolation worker could not expire pending previews. ExceptionType={ExceptionType}",
                    exception.GetType().Name);
                await DelayAsync(stoppingToken);
                continue;
            }

            IsolationOperation? operation;
            try
            {
                operation = await repository.ClaimNextAsync(
                    _workerId,
                    TimeSpan.FromSeconds(settings.WorkerLeaseDurationSeconds),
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
                    "PostgreSQL isolation worker could not claim an operation. ExceptionType={ExceptionType}",
                    exception.GetType().Name);
                await DelayAsync(stoppingToken);
                continue;
            }

            if (operation is null)
            {
                await DelayAsync(stoppingToken);
                continue;
            }

            try
            {
                await processor.ProcessAsync(operation, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Isolation worker processing failed. OperationId={OperationId} ExceptionType={ExceptionType}",
                    operation.OperationId, exception.GetType().Name);
                await DelayAsync(stoppingToken);
            }
        }

        logger.LogInformation(
            "PostgreSQL isolation worker stopped. WorkerId={WorkerId}",
            _workerId);
    }

    private async Task DelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(
                TimeSpan.FromSeconds(settings.WorkerPollIntervalSeconds),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
