using System.Text.Json;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class IsolationOperationProcessor(
    IsolationSettings settings,
    IIsolationRepository repository,
    IAppServiceIsolationExecutor executor,
    IVirtualMachineIsolationExecutor virtualMachineExecutor,
    ILogger<IsolationOperationProcessor> logger,
    IGatewayWafIsolationExecutor? gatewayWaf = null) : IIsolationOperationProcessor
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
                FailureStatus(operation),
                $"{protectionViolation} No isolation read or write was attempted.",
                cancellationToken);
            return;
        }

        if (operation.AttemptCount > settings.WorkerMaxAttempts)
        {
            await CompleteAsync(
                operation,
                FailureStatus(operation),
                $"Maximum worker attempts ({settings.WorkerMaxAttempts}) exceeded without verification.",
                cancellationToken);
            return;
        }

        if (operation.TargetResourceType == IsolationTargetType.VirtualMachine)
        {
            await ProcessVirtualMachineAsync(operation, cancellationToken);
            return;
        }

        if (operation.TargetResourceType == IsolationTargetType.ApplicationGateway)
        {
            await ProcessGatewayWafAsync(operation, cancellationToken);
            return;
        }

        if (operation.TargetResourceType != IsolationTargetType.AppService)
        {
            await CompleteAsync(operation, IsolationOperationStatus.ManualRequired,
                "Unsupported persisted isolation target type; no write was attempted.", cancellationToken);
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

    private async Task ProcessGatewayWafAsync(IsolationOperation operation, CancellationToken cancellationToken)
    {
        const int maxReadbackAttempts = 21;
        var outcome = "The exact WAF hostname block could not be verified; reconcile manually and do not repeat confirm.";
        var status = IsolationOperationStatus.ManualRequired;
        try
        {
            var planned = IsolationService.ReadGatewayBaseline(operation);
            settings.EnsureGatewayWafPolicyAllowed(planned.PolicyId);
            var adapter = gatewayWaf ?? throw new InvalidOperationException("The WAF isolation executor is unavailable.");
            var current = await adapter.ReadAsync(planned.GatewayId, planned.Hostname, false, cancellationToken);
            if (!MatchesBlock(current, planned))
            {
                if (current != planned || operation.AttemptCount != 1)
                {
                    await CompleteAsync(operation, status,
                        "WAF baseline drifted or this is a reclaimed operation; no write was attempted.", cancellationToken);
                    return;
                }

                var verifyUntil = DateTimeOffset.UtcNow.AddSeconds(settings.WorkerLeaseDurationSeconds);
                if (!await repository.BeginVerifyingAsync(operation.OperationId, operation.LeaseOwner!,
                        verifyUntil, cancellationToken))
                {
                    return;
                }

                using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var remaining = verifyUntil - DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(500);
                if (remaining <= TimeSpan.Zero)
                {
                    await CompleteAsync(operation, status, "WAF verification lease elapsed before write; no write was attempted.", cancellationToken);
                    return;
                }

                verification.CancelAfter(remaining);
                var verifyToken = verification.Token;
                try
                {
                    await adapter.ApplyAsync(planned, verifyToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("WAF update requires readback. OperationId={OperationId} Error={Error}",
                        operation.OperationId, SafeError(exception));
                }

                // An accepted policy PUT can leave the gateway or policy transiently Updating.
                // Keep polling within the lease; never replay the accepted write.
                for (var i = 0; i < maxReadbackAttempts; i++)
                {
                    try
                    {
                        current = await adapter.ReadAsync(planned.GatewayId, planned.Hostname, false, verifyToken);
                        if (current.IsBlocked)
                        {
                            // A present block with a changed baseline is drift, not pending propagation.
                            break;
                        }
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested && i + 1 < maxReadbackAttempts)
                    {
                        logger.LogDebug("WAF readback pending. OperationId={OperationId} Error={Error}",
                            operation.OperationId, SafeError(exception));
                    }

                    if (i + 1 < maxReadbackAttempts)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), verifyToken);
                    }
                }
            }

            if (MatchesBlock(current, planned))
            {
                status = IsolationOperationStatus.Isolated;
                outcome = "ARM verified the exact enabled WAF hostname block. Data-plane access and unaffected applications require independent verification.";
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("WAF isolation requires reconciliation. OperationId={OperationId} Error={Error}",
                operation.OperationId, SafeError(exception));
        }

        await CompleteAsync(operation, status, outcome, cancellationToken);
    }

    private static bool MatchesBlock(GatewayWafBaseline current, GatewayWafBaseline planned) =>
        current.IsBlocked && current.GatewayId == planned.GatewayId && current.PolicyId == planned.PolicyId
        && current.Hostname == planned.Hostname && current.RuleName == planned.RuleName
        && current.Priority == planned.Priority && current.PolicyContentHash == planned.PolicyContentHash;

    private static string FailureStatus(IsolationOperation operation) =>
        operation.TargetResourceType == IsolationTargetType.ApplicationGateway && operation.VerifyingAt is not null
            ? IsolationOperationStatus.ManualRequired : IsolationOperationStatus.Failed;

    private async Task ProcessVirtualMachineAsync(
        IsolationOperation operation,
        CancellationToken cancellationToken)
    {
        VirtualMachineBaseline? plannedBaseline;
        try
        {
            plannedBaseline = operation.BaselineStateJson is null
                ? null
                : JsonSerializer.Deserialize(
                    operation.BaselineStateJson,
                    AzmcpJsonContext.Default.VirtualMachineBaseline);
        }
        catch (JsonException)
        {
            plannedBaseline = null;
        }

        if (plannedBaseline is null
            || plannedBaseline.NetworkInterfaces.Length == 0
            || !VirtualMachineIsolationDirection.IsKnown(plannedBaseline.NetworkDirection)
            || !AzureResourceId.Normalize(plannedBaseline.ResourceId).Equals(
                AzureResourceId.Normalize(operation.ResourceId),
                StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The persisted Virtual Machine NIC baseline is missing or invalid; no isolation write was attempted.",
                cancellationToken);
            return;
        }

        VirtualMachineBaseline current;
        try
        {
            current = await virtualMachineExecutor.ReadBaselineAsync(
                operation.ResourceId,
                operation.OperationId,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (IsTransient(exception))
            {
                await RetryOrFailAsync(operation, exception, cancellationToken);
            }
            else
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.Failed,
                    $"Pre-write VM/NIC ARM read failed ({SafeError(exception)}); no isolation write was attempted.",
                    cancellationToken);
            }

            return;
        }

        if (!AzureResourceId.Normalize(current.ResourceId).Equals(
                AzureResourceId.Normalize(operation.ResourceId),
                StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "ARM readback returned a different Virtual Machine resource.",
                cancellationToken);
            return;
        }

        try
        {
            if (await virtualMachineExecutor.IsIsolatedAsync(plannedBaseline, cancellationToken))
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.Isolated,
                    $"ARM already verifies deny-all {VirtualMachineIsolationDirection.Describe(plannedBaseline.NetworkDirection)} NSGs on all {plannedBaseline.NetworkInterfaces.Length} NIC(s); no duplicate association update was attempted.",
                    cancellationToken);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (IsTransient(exception))
            {
                await RetryOrFailAsync(operation, exception, cancellationToken);
            }
            else
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.Failed,
                    $"Pre-write VM isolation verification failed ({SafeError(exception)}); no isolation write was attempted.",
                    cancellationToken);
            }

            return;
        }

        if (!current.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "The VM/NIC topology or original NSG association drifted after preview; no isolation write was attempted.",
                cancellationToken);
            return;
        }

        var updatedBaseline = plannedBaseline with
        {
            NetworkInterfaces = plannedBaseline.NetworkInterfaces
                .Select(planned =>
                {
                    var currentNic = current.NetworkInterfaces.FirstOrDefault(
                        nic => AzureResourceId.Normalize(nic.ResourceId).Equals(
                            AzureResourceId.Normalize(planned.ResourceId),
                            StringComparison.Ordinal));
                    return currentNic is null
                        ? planned
                        : planned with { ETag = currentNic.ETag };
                })
                .ToArray()
        };
        if (updatedBaseline.NetworkInterfaces.Any(nic => string.IsNullOrWhiteSpace(nic.ETag)))
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                "A NIC ETag is unavailable; no unconditional association update was attempted.",
                cancellationToken);
            return;
        }

        var leaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(settings.WorkerLeaseDurationSeconds);
        if (!await repository.BeginVerifyingAsync(
                operation.OperationId,
                operation.LeaseOwner!,
                leaseExpiresAt,
                cancellationToken))
        {
            logger.LogWarning(
                "Isolation lease was lost before NIC updates. OperationId={OperationId}",
                operation.OperationId);
            return;
        }

        try
        {
            await virtualMachineExecutor.ApplyIsolationAsync(updatedBaseline, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "VM isolation NIC update failed. OperationId={OperationId} ExceptionMessage={ExceptionMessage}",
                operation.OperationId,
                exception.Message);
            await ReconcileVirtualMachineWriteFailureAsync(
                operation,
                plannedBaseline,
                exception,
                cancellationToken);
            return;
        }

        try
        {
            if (await virtualMachineExecutor.IsIsolatedAsync(plannedBaseline, cancellationToken))
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.Isolated,
                    $"ARM readback verified deny-all {VirtualMachineIsolationDirection.Describe(plannedBaseline.NetworkDirection)} NSGs on all {plannedBaseline.NetworkInterfaces.Length} NIC(s).",
                    cancellationToken);
                return;
            }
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
                $"NIC updates completed but VM isolation verification was unavailable ({SafeError(exception)}); use the manual rollback steps if required.",
                cancellationToken);
            return;
        }

        await CompleteAsync(
            operation,
            IsolationOperationStatus.ManualRequired,
            "NIC updates completed but ARM readback did not verify deny-all NSGs on every NIC; use the manual rollback steps if required.",
            cancellationToken);
    }

    private async Task ReconcileVirtualMachineWriteFailureAsync(
        IsolationOperation operation,
        VirtualMachineBaseline plannedBaseline,
        Exception writeException,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await virtualMachineExecutor.IsIsolatedAsync(plannedBaseline, cancellationToken))
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.Isolated,
                    $"NIC update reported {SafeError(writeException)}, but ARM verified deny-all {VirtualMachineIsolationDirection.Describe(plannedBaseline.NetworkDirection)} NSGs on every NIC.",
                    cancellationToken);
                return;
            }

            var current = await virtualMachineExecutor.ReadBaselineAsync(
                operation.ResourceId,
                operation.OperationId,
                cancellationToken);
            if (!current.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal))
            {
                await CompleteAsync(
                    operation,
                    IsolationOperationStatus.ManualRequired,
                    "A NIC update failed after the VM/NIC state changed; do not retry automatically. Use the manual rollback steps to restore the captured NSG associations.",
                    cancellationToken);
                return;
            }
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
                $"NIC update result is unknown: write {SafeError(writeException)}, readback {SafeError(readbackException)}. Use the manual rollback steps if isolation was partially applied.",
                cancellationToken);
            return;
        }

        if (writeException is ArmRequestException { Status: 409 or 412 })
        {
            await CompleteAsync(
                operation,
                IsolationOperationStatus.ManualRequired,
                $"A NIC update was rejected by an ARM concurrency condition ({SafeError(writeException)}); reconcile the target.",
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
            $"NIC update failed ({SafeError(writeException)}) and ARM confirmed the original NIC associations remain unchanged.",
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

        var retryDelay = CalculateRetryDelay(operation.AttemptCount);
        if (exception is ArmRequestException { RetryAfter: { } retryAfter }
            && retryAfter > retryDelay)
        {
            retryDelay = retryAfter;
        }

        var now = DateTimeOffset.UtcNow;
        var maxDelay = DateTimeOffset.MaxValue - now;
        var nextAttemptAt = now.Add(retryDelay > maxDelay ? maxDelay : retryDelay);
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

    private TimeSpan CalculateRetryDelay(int attemptCount)
    {
        var exponent = Math.Max(0, Math.Min(10, attemptCount - 1));
        var maxDelaySeconds = Math.Min(
            settings.WorkerRetryMaxSeconds,
            settings.WorkerRetryBaseSeconds * Math.Pow(2, exponent));
        var jitteredDelaySeconds = maxDelaySeconds * (0.8 + Random.Shared.NextDouble() * 0.2);
        return TimeSpan.FromSeconds(jitteredDelaySeconds);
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
