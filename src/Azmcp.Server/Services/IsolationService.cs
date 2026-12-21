using System.Security.Cryptography;
using System.Text;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azure;
using Azure.Identity;
using Npgsql;

namespace Azmcp.Server.Services;

public sealed class IsolationService(
    AzureCloudSettings cloud,
    IsolationSettings settings,
    IIsolationRepository repository,
    IAppServiceIsolationExecutor executor,
    ILogger<IsolationService> logger) : IIsolationService
{
    private const string Field = "properties.publicNetworkAccess";
    private const string ProposedValue = "Disabled";

    public Task<IsolateResult> ExecuteAsync(
        IsolateOptions options,
        string actorId,
        CancellationToken cancellationToken) =>
        options.Action switch
        {
            "preview" => PreviewAsync(options, actorId, cancellationToken),
            "confirm" => ConfirmAsync(options, actorId, cancellationToken),
            _ => throw new ToolInputException("action must be preview or confirm.")
        };

    private async Task<IsolateResult> PreviewAsync(
        IsolateOptions options,
        string actorId,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var lookup = await repository.GetLatestLookupAsync(
            options.Target!,
            cancellationToken);
        if (lookup.GenerationId == Guid.Empty)
        {
            throw new ToolInputException("No complete inventory generation exists.", 409);
        }

        var age = DateTimeOffset.UtcNow - lookup.CompletedAt;
        if (age < TimeSpan.Zero || age > settings.MaxInventoryAge)
        {
            throw new ToolInputException(
                $"Inventory evidence is stale. It must be newer than {settings.MaxInventoryAge.TotalMinutes:0} minutes.",
                409);
        }

        var candidates = BuildCandidates(lookup.Mappings);
        if (candidates.Length == 0)
        {
            throw new ToolInputException("No inventory candidate matched the supplied target.", 404);
        }

        var selected = SelectCandidate(candidates, options.SelectedResourceId);
        if (selected is null)
        {
            return new IsolateResult(
                "preview",
                "needs-selection",
                null,
                options.Target,
                candidates,
                ["Select exactly one candidate using selectedResourceId before confirmation."],
                null,
                null,
                []);
        }

        if (!selected.Supported)
        {
            throw new ToolInputException(
                "The selected candidate is protected control infrastructure or is not a supported App Service site.",
                403);
        }

        var baseline = await executor.ReadBaselineAsync(selected.ResourceId, cancellationToken);
        if (!string.Equals(AzureResourceId.Normalize(baseline.ResourceId), selected.ResourceId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different App Service resource than requested.");
        }

        if (baseline.PublicNetworkAccess.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return new IsolateResult(
                "preview",
                "already-isolated",
                null,
                options.Target,
                candidates,
                ["No change is required because publicNetworkAccess is already Disabled."],
                null,
                null,
                []);
        }

        if (!baseline.PublicNetworkAccess.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolInputException(
                $"The current publicNetworkAccess value '{baseline.PublicNetworkAccess}' is unsupported.",
                409);
        }

        var now = DateTimeOffset.UtcNow;
        var operationId = Guid.NewGuid();
        var expiresAt = now.Add(settings.PreviewLifetime);
        var restoreUrl =
            new Uri(cloud.ArmEndpoint, $"{selected.ResourceId.TrimStart('/')}?api-version={settings.ArmApiVersion}");
        var rollbackSteps =
            new[]
            {
                "Run only after separate approval; this service never executes the restore command.",
                $"az rest --method patch --url '{restoreUrl}' --headers Content-Type=application/json --body '{{\"properties\":{{\"publicNetworkAccess\":\"{baseline.PublicNetworkAccess}\"}}}}'",
                $"az rest --method get --url '{restoreUrl}' --query properties.publicNetworkAccess -o tsv",
                "Verify the approved retained ingress path separately, then reconcile the original operation; do not rerun confirm."
            };
        var planDigest = HashPlan(
            operationId,
            lookup.GenerationId,
            actorId,
            options.Target!,
            options.Hostname,
            options.Port,
            options.Path,
            options.Ticket!,
            selected.ResourceId,
            Field,
            baseline.Hash,
            ProposedValue,
            expiresAt);
        var plan = new IsolationPreviewPlan(
            operationId,
            lookup.GenerationId,
            options.Target!,
            options.Ticket!,
            selected.ResourceId,
            Field,
            baseline.PublicNetworkAccess,
            ProposedValue,
            baseline.Hash,
            planDigest,
            expiresAt,
            rollbackSteps);
        var operation = new IsolationOperation(
            operationId,
            lookup.GenerationId,
            actorId,
            options.Target!,
            options.Hostname,
            options.Port,
            options.Path,
            options.Ticket!,
            selected.ResourceId,
            baseline.PublicNetworkAccess,
            baseline.State,
            baseline.ETag,
            baseline.Hash,
            planDigest,
            "preview",
            now,
            expiresAt,
            null,
            null,
            rollbackSteps);
        await repository.CreatePreviewAsync(operation, cancellationToken);
        logger.LogInformation(
            "Isolation preview created. OperationId={OperationId} TargetResourceId={TargetResourceId}",
            operationId, selected.ResourceId);

        return new IsolateResult(
            "preview",
            "ready-for-confirmation",
            operationId,
            options.Target,
            candidates,
            [],
            plan,
            $"Confirm with: APPROVE {operationId:D} {planDigest}",
            rollbackSteps);
    }

    private async Task<IsolateResult> ConfirmAsync(
        IsolateOptions options,
        string actorId,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var operation = await repository.GetOperationAsync(options.OperationId!.Value, cancellationToken)
            ?? throw new ToolInputException("The isolation operation does not exist.", 404);
        if (!operation.ActorId.Equals(actorId, StringComparison.Ordinal))
        {
            throw new ToolInputException("The isolation preview belongs to a different caller.", 403);
        }

        if (operation.Status == "verified")
        {
            return ConfirmedResult(operation);
        }

        if (operation.Status is not "preview")
        {
            throw new ToolInputException(
                $"The isolation operation is {operation.Status} and cannot be rerun; reconcile the original operation.",
                409);
        }

        if (DateTimeOffset.UtcNow >= operation.ExpiresAt)
        {
            await repository.RecordOutcomeAsync(
                operation.OperationId,
                "failed",
                "Preview expired before confirmation.",
                cancellationToken);
            throw new ToolInputException("The isolation preview expired. Create a new preview.", 409);
        }

        if (!FixedEquals(operation.PlanDigest, options.PlanDigest!))
        {
            throw new ToolInputException("The confirmation planDigest does not match the preview.", 409);
        }

        var expectedConfirmation = $"APPROVE {operation.OperationId:D} {operation.PlanDigest}";
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedConfirmation),
                Encoding.UTF8.GetBytes(options.Confirmation!)))
        {
            throw new ToolInputException(
                $"confirmation must be exactly '{expectedConfirmation}'.",
                409);
        }

        var current = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
        if (!current.Hash.Equals(operation.BaselineHash, StringComparison.Ordinal)
            || !current.PublicNetworkAccess.Equals(
                operation.PublicNetworkAccessBefore, StringComparison.OrdinalIgnoreCase)
            || !current.State.Equals(operation.SiteStateBefore, StringComparison.OrdinalIgnoreCase))
        {
            await repository.RecordOutcomeAsync(
                operation.OperationId,
                "failed",
                "Baseline drifted before confirmation; no Azure write was attempted.",
                cancellationToken);
            throw new ToolInputException(
                "The App Service changed after preview. Create a new preview; no isolation write was attempted.",
                409);
        }

        if (!await repository.ClaimPreviewAsync(operation.OperationId, cancellationToken))
        {
            throw new ToolInputException(
                "The isolation operation was already claimed. Reconcile the original operation instead of retrying.",
                409);
        }

        try
        {
            await executor.DisablePublicNetworkAsync(
                operation.ResourceId,
                operation.BaselineETag,
                cancellationToken);
            var after = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
            if (!after.PublicNetworkAccess.Equals(ProposedValue, StringComparison.OrdinalIgnoreCase))
            {
                await repository.RecordOutcomeAsync(
                    operation.OperationId,
                    "needs_reconciliation",
                    "ARM accepted the write but readback did not show publicNetworkAccess=Disabled.",
                    cancellationToken);
                throw new ToolInputException(
                    "Isolation write did not verify. Reconcile the operation before taking another action.",
                    503);
            }

            await repository.RecordOutcomeAsync(
                operation.OperationId,
                "verified",
                "App Service publicNetworkAccess is Disabled; no automatic rollback was attempted.",
                cancellationToken);
            logger.LogInformation("Isolation operation verified. OperationId={OperationId}", operation.OperationId);
            return ConfirmedResult(operation);
        }
        catch (ToolInputException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Isolation request was cancelled after the operation was claimed. OperationId={OperationId} requires reconciliation.",
                operation.OperationId);
            throw;
        }
        catch (Exception exception)
        {
            var outcome = await ReconcileWriteAsync(operation, exception, cancellationToken);
            if (outcome.Verified)
            {
                return ConfirmedResult(operation);
            }

            throw new IsolationWriteException(outcome.Status, outcome.Message, exception);
        }
    }

    private async Task<(bool Verified, int Status, string Message)> ReconcileWriteAsync(
        IsolationOperation operation,
        Exception writeException,
        CancellationToken cancellationToken)
    {
        try
        {
            var after = await executor.ReadBaselineAsync(operation.ResourceId, cancellationToken);
            if (after.PublicNetworkAccess.Equals(ProposedValue, StringComparison.OrdinalIgnoreCase))
            {
                await repository.RecordOutcomeAsync(
                    operation.OperationId,
                    "verified",
                    $"The write response failed ({writeException.GetType().Name}), but ARM readback verified Disabled.",
                    cancellationToken);
                logger.LogWarning(
                    "Isolation write returned an error but was verified. OperationId={OperationId} ExceptionType={ExceptionType}",
                    operation.OperationId, writeException.GetType().Name);
                return (true, 200, "Verified by ARM readback.");
            }

            await repository.RecordOutcomeAsync(
                operation.OperationId,
                "failed",
                "The isolation write failed and ARM readback confirmed publicNetworkAccess was unchanged.",
                cancellationToken);
            return (false, 502, "The isolation write failed and did not change the target.");
        }
        catch (Exception readbackException)
        {
            await repository.RecordOutcomeAsync(
                operation.OperationId,
                "needs_reconciliation",
                $"Write result is unknown because readback failed ({readbackException.GetType().Name}).",
                cancellationToken);
            logger.LogError(
                "Isolation operation requires reconciliation. OperationId={OperationId} WriteException={WriteException} ReadbackException={ReadbackException}",
                operation.OperationId, writeException.GetType().Name, readbackException.GetType().Name);
            return (false, 503, "The write outcome is unknown and requires reconciliation of the original operation.");
        }
    }

    private IsolateResult ConfirmedResult(IsolationOperation operation) =>
        new(
            "confirm",
            "verified",
            operation.OperationId,
            operation.Target,
            [],
            [],
            null,
            "App Service publicNetworkAccess is Disabled. Automatic rollback was not attempted.",
            operation.ManualRollbackSteps);

    private IsolationCandidate[] BuildCandidates(IReadOnlyList<InventoryMapping> mappings) =>
        mappings
            .GroupBy(mapping => AzureResourceId.Normalize(mapping.ResourceId), StringComparer.Ordinal)
            .Select(group =>
            {
                var resourceId = group.Key;
                var protectedResource = settings.IsProtectedResource(resourceId);
                var supported = AzureResourceId.TryValidateAppServiceSite(resourceId)
                    && !protectedResource;
                return new IsolationCandidate(
                    resourceId,
                    group.Where(mapping => mapping.IpAddress is not null)
                        .Select(mapping => mapping.IpAddress!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    group.Where(mapping => mapping.Hostname is not null)
                        .Select(mapping => mapping.Hostname!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    group.Select(mapping => mapping.IngressPath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    group.Select(mapping => mapping.EvidenceSource)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    group.Max(mapping => mapping.ObservedAt),
                    supported,
                    protectedResource);
            })
            .OrderBy(candidate => candidate.ResourceId, StringComparer.Ordinal)
            .ToArray();

    private static IsolationCandidate? SelectCandidate(
        IsolationCandidate[] candidates,
        string? selectedResourceId)
    {
        if (selectedResourceId is not null)
        {
            var normalized = AzureResourceId.Normalize(selectedResourceId);
            return candidates.FirstOrDefault(candidate => candidate.ResourceId == normalized);
        }

        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static string HashPlan(params object?[] values)
    {
        using var stream = new MemoryStream();
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value switch
            {
                null => string.Empty,
                DateTimeOffset offset => offset.ToUnixTimeMilliseconds().ToString(),
                IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            });
            stream.Write(BitConverter.GetBytes(bytes.Length));
            stream.Write(bytes);
        }

        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static bool FixedEquals(string expected, string actual)
    {
        var expectedBytes = Encoding.ASCII.GetBytes(expected.ToLowerInvariant());
        var actualBytes = Encoding.ASCII.GetBytes(actual.ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private void EnsureEnabled()
    {
        if (!settings.Enabled)
        {
            throw new ToolInputException("isolate is not enabled on this server.", 503);
        }
    }
}

public sealed class IsolationWriteException(int status, string message, Exception inner) :
    Exception(message, inner)
{
    public int Status { get; } = status;
}
