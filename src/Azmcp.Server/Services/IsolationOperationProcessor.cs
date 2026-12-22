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

        if (settings.ConcurrencyMode != IsolationConcurrencyMode.SingleWriterReconcile)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "Isolation writes are disabled because single-writer-reconcile mode is not configured.",
                cancellationToken);
            return;
        }

        if (!operation.PlanDigest.Equals(
                IsolationPlanDigest.Compute(operation),
                StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The queued plan predates or does not match the approved non-atomic execution model; create a new preview.",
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

        if (!IsExpectedResource(current, operation))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "ARM readback returned a different App Service resource.",
                cancellationToken);
            return;
        }

        if (current.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                "ARM reports publicNetworkAccess=Disabled; the desired state is satisfied and no duplicate write was attempted.",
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

        if (!string.Equals(current.ETag, operation.BaselineETag, StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The ARM ETag changed after preview; no isolation write was attempted.",
                cancellationToken);
            return;
        }

        AppServiceBaseline secondRead;
        try
        {
            secondRead = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            await HandlePreWriteFailureAsync(operation, exception, cancellationToken);
            return;
        }

        if (!IsExpectedResource(secondRead, operation))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The second ARM read returned a different App Service resource; no write was attempted.",
                cancellationToken);
            return;
        }

        if (secondRead.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                "ARM reports publicNetworkAccess=Disabled after the second pre-write read; the desired state is satisfied and no PATCH was attempted.",
                cancellationToken);
            return;
        }

        if (secondRead.Hash != current.Hash || secondRead.ETag != current.ETag)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The non-atomic write baseline changed between consecutive reads; no write was attempted.",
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
                operation.BaselineETag,
                cancellationToken);
        }
        catch (Exception exception)
        {
            await ReconcileWriteFailureAsync(operation, exception, CancellationToken.None);
            return;
        }

        AppServiceBaseline after;
        try
        {
            after = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        }
        catch (Exception exception)
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                $"PATCH completed but verification was unavailable ({exception.GetType().Name}); reconcile the operation.",
                CancellationToken.None);
            return;
        }

        if (!IsExpectedResource(after, operation))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "PATCH completed but ARM verification returned a different App Service resource.",
                CancellationToken.None);
            return;
        }

        if (after.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                "ARM readback verified publicNetworkAccess=Disabled using single-writer-reconcile mode.",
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

        if (!IsExpectedResource(after, operation))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "PATCH result is unknown and ARM readback returned a different App Service resource.",
                cancellationToken);
            return;
        }

        if (after.PublicNetworkAccess.Equals(Disabled, StringComparison.OrdinalIgnoreCase))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.Isolated,
                $"PATCH reported {SafeError(writeException)}, but ARM reports publicNetworkAccess=Disabled; the desired state is satisfied.",
                cancellationToken);
            return;
        }

        await CompleteAsync(
            operation,
            IsolationOperationStatus.ManualRequired,
            after.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal)
                ? $"PATCH result is unknown ({SafeError(writeException)}); ARM currently matches the preview baseline, but no automatic retry is safe."
                : $"PATCH result is unknown ({SafeError(writeException)}) and ARM no longer matches the preview baseline.",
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

    private static bool IsExpectedResource(
        AppServiceBaseline baseline,
        IsolationOperation operation) =>
        AzureResourceId.Normalize(baseline.ResourceId).Equals(
            AzureResourceId.Normalize(operation.ResourceId),
            StringComparison.Ordinal);

    private static string SafeError(Exception exception) =>
        exception switch
        {
            ArmRequestException arm => $"ARM HTTP {arm.Status}",
            HttpRequestException => nameof(HttpRequestException),
            _ => exception.GetType().Name
        };
}
