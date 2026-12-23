using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class IsolationOperationProcessor(
    IsolationSettings settings,
    IIsolationRepository repository,
    IAppServiceIsolationExecutor executor,
    ILogger<IsolationOperationProcessor> logger) : IIsolationOperationProcessor
{
    private const string Disabled = "Disabled";

    public async Task ProcessAsync(
        IsolationOperation operation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operation.LeaseOwner))
        {
            throw new InvalidOperationException("A claimed isolation operation must have a lease owner.");
        }

        var protectionViolation = settings.GetProtectionViolation(operation.ResourceId);
        if (protectionViolation is not null)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Failed,
                $"{protectionViolation} No isolation read or write was attempted.",
                cancellationToken);
            return;
        }

        if (operation.AttemptCount > settings.WorkerMaxAttempts)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Failed,
                $"Maximum worker attempts ({settings.WorkerMaxAttempts}) exceeded without verification.",
                cancellationToken);
            return;
        }

        AppServiceBaseline current;
        try
        {
            current = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await HandlePreWriteFailureAsync(operation, exception, cancellationToken);
            return;
        }

        if (!AzureResourceId.Normalize(current.ResourceId).Equals(
                AzureResourceId.Normalize(operation.ResourceId),
                StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "ARM readback returned a different App Service resource.",
                cancellationToken);
            return;
        }

        if (current.IsAppServiceEnvironment)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "Isolation of apps hosted in an App Service Environment (ASE) is not supported; no isolation write was attempted.",
                cancellationToken);
            return;
        }

        if (current.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                "ARM already reports publicNetworkAccess=Disabled; no duplicate write was attempted.",
                cancellationToken);
            return;
        }

        if (!current.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal)
            || !current.PublicNetworkAccess.Equals(
                operation.PublicNetworkAccessBefore, StringComparison.OrdinalIgnoreCase)
            || !current.State.Equals(operation.SiteStateBefore, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The ARM baseline drifted after preview; no isolation write was attempted.",
                cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(current.ETag))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "ARM did not return an ETag; no unconditional isolation write was attempted.",
                cancellationToken);
            return;
        }

        var leaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(settings.WorkerLeaseDurationSeconds);
        if (!await repository.BeginVerifyingAsync(
                operation.OperationId,
                operation.LeaseOwner,
                leaseExpiresAt,
                cancellationToken))
        {
            logger.LogWarning(
                "Isolation lease was lost before PATCH. OperationId={OperationId}",
                operation.OperationId);
            return;
        }

        try
        {
            await executor.DisablePublicNetworkAsync(
                operation.ResourceId,
                current.ETag,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await ReconcileWriteFailureAsync(operation, exception, cancellationToken);
            return;
        }

        AppServiceBaseline after;
        try
        {
            after = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                $"PATCH completed but verification was unavailable ({exception.GetType().Name}); reconcile the operation.",
                cancellationToken);
            return;
        }

        if (after.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                "ARM readback verified publicNetworkAccess=Disabled.",
                cancellationToken);
            return;
        }

        await CompleteAsync(
            operation,
            IsolationOperationStatus.ManualRequired,
            "PATCH returned success but ARM readback did not report publicNetworkAccess=Disabled.",
            cancellationToken);
    }

    private async Task HandlePreWriteFailureAsync(
        IsolationOperation operation,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (IsTransient(exception))
        {
            await RetryOrFailAsync(
                operation,
                exception,
                cancellationToken);
            return;
        }

        await CompleteAsync(
            operation,
            IsolationOperationStatus.Failed,
            $"Pre-write ARM read failed ({SafeError(exception)}); no isolation write was attempted.",
            cancellationToken);
    }

    private async Task ReconcileWriteFailureAsync(
        IsolationOperation operation,
        Exception writeException,
        CancellationToken cancellationToken)
    {
        AppServiceBaseline after;
        try
        {
            after = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception readbackException)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                $"PATCH result is unknown: write {SafeError(writeException)}, readback {readbackException.GetType().Name}.",
                cancellationToken);
            return;
        }

        if (after.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                $"PATCH reported {SafeError(writeException)}, but ARM readback verified publicNetworkAccess=Disabled.",
                cancellationToken);
            return;
        }

        if (!after.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "PATCH failed and ARM no longer matches the preview baseline; no retry was attempted.",
                cancellationToken);
            return;
        }

        if (writeException is ArmRequestException { Status: 409 or 412 })
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                $"PATCH was rejected by an ARM concurrency condition ({SafeError(writeException)}); reconcile the target.",
                cancellationToken);
            return;
        }

        if (IsTransient(writeException))
        {
            await RetryOrFailAsync(operation, writeException, cancellationToken);
            return;
        }

        await CompleteAsync(
            operation,
            IsolationOperationStatus.Failed,
            $"PATCH failed ({SafeError(writeException)}) and ARM confirmed the target remained unchanged.",
            cancellationToken);
    }

    private async Task RetryOrFailAsync(
        IsolationOperation operation,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var error = SafeError(exception);
        if (operation.AttemptCount >= settings.WorkerMaxAttempts)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Failed,
                $"Maximum worker attempts ({settings.WorkerMaxAttempts}) reached after {error}.",
                cancellationToken);
            return;
        }

        var nextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(CalculateRetryDelaySeconds(operation.AttemptCount));
        if (!await repository.RequeueAsync(
                operation.OperationId,
                operation.LeaseOwner!,
                nextAttemptAt,
                error,
                cancellationToken))
        {
            logger.LogWarning(
                "Isolation lease was lost while scheduling retry. OperationId={OperationId}",
                operation.OperationId);
            return;
        }

        logger.LogWarning(
            "Isolation operation requeued. OperationId={OperationId} Attempt={Attempt} NextAttemptAt={NextAttemptAt} Error={Error}",
            operation.OperationId, operation.AttemptCount, nextAttemptAt, error);
    }

    private async Task CompleteAsync(
        IsolationOperation operation,
        string status,
        string outcome,
        CancellationToken cancellationToken)
    {
        if (!await repository.CompleteAsync(
                operation.OperationId,
                operation.LeaseOwner!,
                status,
                outcome,
                cancellationToken))
        {
            logger.LogWarning(
                "Isolation lease was lost before completion. OperationId={OperationId} IntendedStatus={IntendedStatus}",
                operation.OperationId, status);
            return;
        }

        logger.LogInformation(
            "Isolation operation completed. OperationId={OperationId} Status={Status}",
            operation.OperationId, status);
    }

    private int CalculateRetryDelaySeconds(int attemptCount)
    {
        var exponent = Math.Max(0, Math.Min(10, attemptCount - 1));
        var delay = settings.WorkerRetryBaseSeconds * Math.Pow(2, exponent);
        return (int)Math.Min(settings.WorkerRetryMaxSeconds, delay);
    }

    private static bool IsTransient(Exception exception) =>
        exception is HttpRequestException
        || exception is ArmRequestException { Status: 408 or 429 or >= 500 };

    private static string SafeError(Exception exception) =>
        exception switch
        {
            ArmRequestException arm => $"ARM HTTP {arm.Status}",
            HttpRequestException => nameof(HttpRequestException),
            _ => exception.GetType().Name
        };
}
