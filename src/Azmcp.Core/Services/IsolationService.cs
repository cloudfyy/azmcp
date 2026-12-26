using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class IsolationService(
    AzureCloudSettings cloud,
    IsolationSettings settings,
    IIsolationRepository repository,
    IAppServiceIsolationExecutor executor,
    IVirtualMachineIsolationExecutor virtualMachineExecutor,
    ILogger<IsolationService> logger,
    IGatewaySubnetIsolationExecutor? gatewaySubnet = null) : IIsolationService
{
    private const string Field = "properties.publicNetworkAccess";
    private const string ProposedValue = "Disabled";

    public Task<IsolateResult> ExecuteAsync(
        IsolateOptions options,
        string actorId,
        CancellationToken cancellationToken,
        string? requiredTargetResourceType = null) =>
        options.Action switch
        {
            "preview" => PreviewAsync(options, actorId, requiredTargetResourceType, cancellationToken),
            "confirm" => ConfirmAsync(options, actorId, requiredTargetResourceType, cancellationToken),
            "status" => StatusAsync(options, actorId, requiredTargetResourceType, cancellationToken),
            "cancel" => CancelAsync(options, actorId, requiredTargetResourceType, cancellationToken),
            "query" => QueryAsync(options, actorId, requiredTargetResourceType, cancellationToken),
            _ => throw new ToolInputException(
                "action must be preview, confirm, status, cancel, or query.")
        };

    private async Task<IsolateResult> PreviewAsync(
        IsolateOptions options,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        if (requiredTargetResourceType == IsolationTargetType.ApplicationGateway && !settings.GatewayIsolationEnabled)
        {
            throw new ToolInputException("Application Gateway isolation is not enabled.", 503);
        }

        if (requiredTargetResourceType == IsolationTargetType.ApplicationGateway
            && (options.Hostname is not null || options.Port is not null
                || options.Path is not null || options.NetworkDirection is not null))
        {
            throw new ToolInputException("Application Gateway isolation applies to the whole dedicated gateway subnet; hostname, port, path and networkDirection are not supported.");
        }

        Guid? inventoryGenerationId = null;
        IsolationCandidate[] candidates;
        IsolationCandidate? selected;
        var directResourceId = AzureResourceId.TryValidateIsolationTarget(options.Target!);
        if (directResourceId)
        {
            var resourceId = AzureResourceId.Normalize(options.Target!);
            EnsureResourceType(resourceId, requiredTargetResourceType);
            if (options.SelectedResourceId is not null
                && AzureResourceId.Normalize(options.SelectedResourceId) != resourceId)
            {
                throw new ToolInputException("selectedResourceId must match the target resource ID.");
            }

            var protectedResource = settings.IsProtectedResource(resourceId);
            selected = new IsolationCandidate(
                resourceId, [], [], [], ["arm-baseline"], DateTimeOffset.UtcNow,
                !protectedResource, protectedResource);
            candidates = [selected];
        }
        else
        {
            var lookup = await repository.GetLatestLookupAsync(options.Target!, cancellationToken);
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

            inventoryGenerationId = lookup.GenerationId;
            candidates = BuildCandidates(lookup.Mappings);
            if (requiredTargetResourceType is not null)
            {
                candidates = candidates
                    .Where(candidate => MatchesResourceType(candidate.ResourceId, requiredTargetResourceType))
                    .ToArray();
            }

            if (candidates.Length == 0)
            {
                throw new ToolInputException(
                    "No inventory candidate of the resource type supported by this tool matched the supplied target.",
                    404);
            }

            selected = SelectCandidate(candidates, options.SelectedResourceId);
        }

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
                "The selected candidate is protected control infrastructure or is not supported by this isolation tool.",
                403);
        }

        if (AzureResourceId.TryValidateVirtualMachine(selected.ResourceId))
        {
            return await PreviewVirtualMachineAsync(
                options,
                actorId,
                inventoryGenerationId,
                candidates,
                selected,
                directResourceId,
                cancellationToken);
        }

        if (AzureResourceId.TryValidateApplicationGateway(selected.ResourceId))
        {
            if (requiredTargetResourceType != IsolationTargetType.ApplicationGateway || gatewaySubnet is null)
            {
                throw new ToolInputException("Use the Application Gateway isolation tool.");
            }

            return await PreviewGatewaySubnetAsync(options, actorId, inventoryGenerationId, candidates,
                selected.ResourceId, cancellationToken);
        }

        if (options.NetworkDirection is not null)
        {
            throw new ToolInputException(
                "networkDirection is supported only for Virtual Machine isolation.");
        }

        var baseline = await executor.ReadPreviewBaselineAsync(selected.ResourceId, cancellationToken);
        if (!string.Equals(AzureResourceId.Normalize(baseline.ResourceId), selected.ResourceId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different App Service resource than requested.");
        }

        if (baseline.IsAppServiceEnvironment)
        {
            throw new ToolInputException(
                "Isolation of apps hosted in an App Service Environment (ASE) is not supported.", 409);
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

        if (string.IsNullOrWhiteSpace(baseline.ETag))
        {
            throw new ToolInputException(
                "ARM did not return an ETag for the App Service; a conditional isolation plan cannot be created.",
                409);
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
            inventoryGenerationId,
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
            inventoryGenerationId,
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
            inventoryGenerationId,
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
            IsolationOperationStatus.PendingApproval,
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
            directResourceId ? ["Resource ID was verified against ARM without inventory confirmation."] : [],
            plan,
            $"Confirm with: APPROVE {operationId:D} {planDigest}",
            rollbackSteps);
    }

    private async Task<IsolateResult> PreviewGatewaySubnetAsync(
        IsolateOptions options, string actorId, Guid? inventoryGenerationId,
        IsolationCandidate[] candidates, string gatewayId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var operationId = Guid.NewGuid();
        var baseline = await gatewaySubnet!.ReadPreviewAsync(
            gatewayId,
            operationId,
            true,
            cancellationToken);
        if (baseline.GatewayId != gatewayId)
        {
            throw new InvalidOperationException("The Application Gateway subnet baseline does not match the requested gateway.");
        }

        string[] gaps =
        [
            "The operation blocks new inbound connections to the whole Application Gateway. Existing stateful connections may continue until they close.",
            "The service never restores the original subnet NSG automatically."
        ];
        if (baseline.IsIsolated)
        {
            return new("preview", "already-isolated", null, options.Target, candidates, gaps, null,
                "ARM already reports an azmcp isolation NSG on the dedicated Application Gateway subnet.", []);
        }

        var expiresAt = now.Add(settings.PreviewLifetime);
        var state = JsonSerializer.Serialize(
            baseline,
            AzmcpJsonContext.Default.GatewaySubnetIsolationBaseline);
        var hash = HashPlan(state);
        var digest = HashPlan(
            operationId,
            inventoryGenerationId,
            actorId,
            options.Target,
            options.Hostname,
            options.Ticket,
            gatewayId,
            baseline.Field,
            hash,
            baseline.ProposedValue,
            expiresAt);
        string[] rollback =
        [
            "Run only after separate approval; this service never executes the restore commands.",
            baseline.ExistingNetworkSecurityGroupId is null
                ? $"az network vnet subnet update --ids '{baseline.SubnetId}' --remove networkSecurityGroup"
                : $"az network vnet subnet update --ids '{baseline.SubnetId}' --network-security-group '{baseline.ExistingNetworkSecurityGroupId}'",
            $"az network vnet subnet show --ids '{baseline.SubnetId}' --query networkSecurityGroup.id --output tsv",
            $"After the original association is verified and the isolation NSG is unattached, delete '{baseline.IsolationNetworkSecurityGroupId}' under separate approval.",
            "Verify the Application Gateway accepts new connections again; do not rerun confirm."
        ];
        var plan = new IsolationPreviewPlan(
            operationId,
            inventoryGenerationId,
            options.Target!,
            options.Ticket!,
            gatewayId,
            baseline.Field,
            baseline.CurrentValue,
            baseline.ProposedValue,
            hash,
            digest,
            expiresAt,
            rollback);
        await repository.CreatePreviewAsync(new IsolationOperation(operationId, inventoryGenerationId,
            actorId, options.Target!, options.Hostname, null, null, options.Ticket!, gatewayId,
            baseline.ExistingNetworkSecurityGroupId ?? "None", "Running", baseline.SubnetETag, hash, digest,
            IsolationOperationStatus.PendingApproval, now, expiresAt, null, null, rollback,
            TargetResourceType: IsolationTargetType.ApplicationGateway, BaselineStateJson: state), cancellationToken);
        return new("preview", "ready-for-confirmation", operationId, options.Target, candidates, gaps, plan,
            $"Confirm with: APPROVE {operationId:D} {digest}", rollback);
    }

    private async Task<IsolateResult> PreviewVirtualMachineAsync(
        IsolateOptions options,
        string actorId,
        Guid? inventoryGenerationId,
        IsolationCandidate[] candidates,
        IsolationCandidate selected,
        bool directResourceId,
        CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid();
        var baseline = await virtualMachineExecutor.ReadPreviewBaselineAsync(
            selected.ResourceId,
            operationId,
            cancellationToken);
        baseline = baseline with
        {
            NetworkDirection = options.NetworkDirection
                ?? VirtualMachineIsolationDirection.Inbound
        };
        if (!string.Equals(
                AzureResourceId.Normalize(baseline.ResourceId),
                selected.ResourceId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different Virtual Machine than requested.");
        }

        if (baseline.NetworkInterfaces.Length == 0
            || baseline.NetworkInterfaces.Any(nic => string.IsNullOrWhiteSpace(nic.ETag)))
        {
            throw new ToolInputException(
                "Every Virtual Machine NIC must have a readable ETag and be included in the baseline.",
                409);
        }

        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(settings.PreviewLifetime);
        var field = "networkInterfaces[*].properties.networkSecurityGroup.id";
        var proposedValue = BuildVirtualMachineProposedValue(baseline);
        var currentValue = $"Preserve original NSG association on all {baseline.NetworkInterfaces.Length} NIC(s)";
        var baselineStateJson = JsonSerializer.Serialize(
            baseline,
            AzmcpJsonContext.Default.VirtualMachineBaseline);
        var rollbackSteps = BuildVirtualMachineRollbackSteps(baseline);
        var planDigest = HashPlan(
            operationId,
            inventoryGenerationId,
            actorId,
            options.Target!,
            options.Hostname,
            options.Port,
            options.Path,
            options.Ticket!,
            selected.ResourceId,
            field,
            baseline.Hash,
            proposedValue,
            expiresAt);
        var plan = new IsolationPreviewPlan(
            operationId,
            inventoryGenerationId,
            options.Target!,
            options.Ticket!,
            selected.ResourceId,
            field,
            currentValue,
            proposedValue,
            baseline.Hash,
            planDigest,
            expiresAt,
            rollbackSteps);
        var operation = new IsolationOperation(
            operationId,
            inventoryGenerationId,
            actorId,
            options.Target!,
            options.Hostname,
            options.Port,
            options.Path,
            options.Ticket!,
            selected.ResourceId,
            "NotApplicable",
            "NotApplicable",
            null,
            baseline.Hash,
            planDigest,
            IsolationOperationStatus.PendingApproval,
            now,
            expiresAt,
            null,
            null,
            rollbackSteps,
            TargetResourceType: IsolationTargetType.VirtualMachine,
            BaselineStateJson: baselineStateJson);
        await repository.CreatePreviewAsync(operation, cancellationToken);
        logger.LogInformation(
            "VM isolation preview created. OperationId={OperationId} TargetResourceId={TargetResourceId} NicCount={NicCount}",
            operationId, selected.ResourceId, baseline.NetworkInterfaces.Length);

        return new IsolateResult(
            "preview",
            "ready-for-confirmation",
            operationId,
            options.Target,
            candidates,
            directResourceId ? ["Resource ID was verified against ARM without inventory confirmation."] : [],
            plan,
            $"Confirm with: APPROVE {operationId:D} {planDigest}",
            rollbackSteps);
    }

    private static string[] BuildVirtualMachineRollbackSteps(VirtualMachineBaseline baseline)
    {
        var steps = new List<string>
        {
            "Run only after separate approval; this service never executes the rollback commands.",
            "Restore each NIC's original NSG association before deleting the isolation NSGs."
        };
        foreach (var nic in baseline.NetworkInterfaces)
        {
            steps.Add(nic.ExistingNetworkSecurityGroupId is null
                ? $"az network nic update --ids '{nic.ResourceId}' --remove networkSecurityGroup"
                : $"az network nic update --ids '{nic.ResourceId}' --network-security-group '{nic.ExistingNetworkSecurityGroupId}'");
            steps.Add(
                $"az network nsg delete --ids '{nic.IsolationNetworkSecurityGroupId}'");
            steps.Add(
                $"az network nic show --ids '{nic.ResourceId}' --query networkSecurityGroup.id --output tsv");
        }

        return steps.ToArray();
    }

    private static string BuildVirtualMachineProposedValue(VirtualMachineBaseline baseline) =>
        $"Attach deny-all {VirtualMachineIsolationDirection.Describe(baseline.NetworkDirection)} NSGs to all {baseline.NetworkInterfaces.Length} NIC(s)";

    private async Task<IsolateResult> ConfirmAsync(
        IsolateOptions options,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var operation = await GetOwnedOperationAsync(
            options.OperationId!.Value,
            actorId,
            requiredTargetResourceType,
            cancellationToken);

        if (operation.Status == IsolationOperationStatus.PendingApproval)
        {
            settings.EnsureCanIsolate(operation.ResourceId);
            if (operation.TargetResourceType == IsolationTargetType.ApplicationGateway)
            {
                var baseline = ReadGatewayBaseline(operation);
                settings.EnsureCanIsolate(baseline.SubnetId);
                settings.EnsureCanIsolate(baseline.IsolationNetworkSecurityGroupId);
                if (baseline.ExistingNetworkSecurityGroupId is { } originalNsg)
                {
                    settings.EnsureCanIsolate(originalNsg);
                }
            }
        }

        if (!FixedEquals(operation.PlanDigest, options.PlanDigest!))
        {
            throw new ToolInputException("The confirmation planDigest does not match the preview.", 409);
        }

        if (operation.Status == IsolationOperationStatus.Expired
            || (operation.Status == IsolationOperationStatus.PendingApproval
                && DateTimeOffset.UtcNow >= operation.ExpiresAt))
        {
            if (operation.Status == IsolationOperationStatus.PendingApproval)
            {
                await repository.ExpirePreviewAsync(
                    operation.OperationId,
                    IsolationOperation.PreviewExpiredOutcome,
                    cancellationToken);
            }

            throw new ToolInputException("The isolation preview expired. Create a new preview.", 409);
        }

        if (operation.Status is not IsolationOperationStatus.PendingApproval)
        {
            ValidateConfirmation(operation, options.Confirmation, required: options.Confirmation is not null);
            return OperationResult(operation, "confirm");
        }

        if (options.Confirmation is null)
        {
            return ApprovalRequiredResult(operation);
        }

        ValidateConfirmation(operation, options.Confirmation, required: true);

        if (!await repository.QueueAsync(operation.OperationId, cancellationToken))
        {
            operation = await GetOwnedOperationAsync(
                operation.OperationId,
                actorId,
                requiredTargetResourceType,
                cancellationToken);
            if (operation.Status == IsolationOperationStatus.PendingApproval)
            {
                if (DateTimeOffset.UtcNow >= operation.ExpiresAt)
                {
                    await repository.ExpirePreviewAsync(
                        operation.OperationId,
                        IsolationOperation.PreviewExpiredOutcome,
                        cancellationToken);
                    throw new ToolInputException("The isolation preview expired before it could be queued.", 409);
                }

                throw new ToolInputException("The isolation operation could not be queued. Check its original state.", 409);
            }

            if (operation.Status == IsolationOperationStatus.Expired)
            {
                throw new ToolInputException("The isolation preview expired. Create a new preview.", 409);
            }

            return OperationResult(operation, "confirm");
        }

        operation = await GetOwnedOperationAsync(
            operation.OperationId,
            actorId,
            requiredTargetResourceType,
            cancellationToken);
        logger.LogInformation(
            "Isolation operation queued. OperationId={OperationId} TargetResourceId={TargetResourceId}",
            operation.OperationId, operation.ResourceId);
        return OperationResult(operation, "confirm");
    }

    private async Task<IsolateResult> StatusAsync(
        IsolateOptions options,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var operation = await GetOwnedOperationAsync(
            options.OperationId!.Value,
            actorId,
            requiredTargetResourceType,
            cancellationToken);
        return OperationResult(operation, "status");
    }

    private async Task<IsolateResult> CancelAsync(
        IsolateOptions options,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var operation = await GetOwnedOperationAsync(
            options.OperationId!.Value,
            actorId,
            requiredTargetResourceType,
            cancellationToken);
        if (operation.Status == IsolationOperationStatus.Cancelled)
        {
            return OperationResult(operation, "cancel");
        }

        EnsureCancellable(operation);
        var outcome = options.Reason is null
            ? "Cancelled by the operation owner before execution."
            : $"Cancelled by the operation owner before execution: {options.Reason}";
        if (!await repository.CancelAsync(
                operation.OperationId,
                actorId,
                outcome,
                cancellationToken))
        {
            operation = await GetOwnedOperationAsync(
                operation.OperationId,
                actorId,
                requiredTargetResourceType,
                cancellationToken);
            if (operation.Status == IsolationOperationStatus.Cancelled)
            {
                return OperationResult(operation, "cancel");
            }

            EnsureCancellable(operation);
            throw new ToolInputException(
                "The isolation operation could not be cancelled. Query its latest status and retry only if it remains queued.",
                409);
        }

        operation = await GetOwnedOperationAsync(
            operation.OperationId,
            actorId,
            requiredTargetResourceType,
            cancellationToken);
        logger.LogInformation(
            "Isolation operation cancelled. OperationId={OperationId} TargetResourceId={TargetResourceId}",
            operation.OperationId, operation.ResourceId);
        return OperationResult(operation, "cancel");
    }

    private async Task<IsolateResult> QueryAsync(
        IsolateOptions options,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var operations = await repository.QueryOperationsAsync(
            actorId,
            options.Target!,
            options.OperationStatus,
            options.Limit ?? 20,
            cancellationToken,
            requiredTargetResourceType);
        foreach (var operation in operations)
        {
            ValidateActor(operation, actorId);
        }

        var effectiveNow = DateTimeOffset.UtcNow;
        var summaries = operations
            .Select(operation => IsolationOperationSummary.FromOperation(operation, effectiveNow))
            .ToArray();
        logger.LogInformation(
            "Isolation operations queried. Status={Status} Limit={Limit} Count={Count}",
            options.OperationStatus ?? "Any",
            options.Limit,
            summaries.Length);
        return new IsolateResult(
            "query",
            "query-results",
            null,
            options.Target,
            [],
            [],
            null,
            $"Found {summaries.Length} isolation operation(s).",
            [],
            Operations: summaries);
    }

    private async Task<IsolationOperation> GetOwnedOperationAsync(
        Guid operationId,
        string actorId,
        string? requiredTargetResourceType,
        CancellationToken cancellationToken)
    {
        var operation = await GetOperationAsync(
            operationId,
            cancellationToken);
        ValidateActor(operation, actorId);
        EnsureOperationResourceType(operation, requiredTargetResourceType);
        return operation;
    }

    private async Task<IsolationOperation> GetOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken) =>
        await repository.GetOperationAsync(operationId, cancellationToken)
        ?? throw new ToolInputException("The isolation operation does not exist.", 404);

    private IsolateResult ApprovalRequiredResult(IsolationOperation operation)
    {
        var field = Field;
        var currentValue = operation.PublicNetworkAccessBefore;
        var proposedValue = ProposedValue;
        if (operation.TargetResourceType == IsolationTargetType.VirtualMachine)
        {
            var baseline = operation.BaselineStateJson is null
                ? throw new InvalidOperationException("VM isolation operation has no persisted baseline.")
                : JsonSerializer.Deserialize(
                    operation.BaselineStateJson,
                    AzmcpJsonContext.Default.VirtualMachineBaseline)
                    ?? throw new InvalidOperationException("VM isolation baseline could not be deserialized.");
            var nicCount = baseline.NetworkInterfaces.Length;
            field = "networkInterfaces[*].properties.networkSecurityGroup.id";
            currentValue = $"Preserve original NSG association on all {nicCount} NIC(s)";
            proposedValue = BuildVirtualMachineProposedValue(baseline);
        }
        else if (operation.TargetResourceType == IsolationTargetType.ApplicationGateway)
        {
            var baseline = ReadGatewayBaseline(operation);
            field = baseline.Field;
            currentValue = baseline.CurrentValue;
            proposedValue = baseline.ProposedValue;
        }

        return new(
            "confirm",
            "ApprovalRequired",
            operation.OperationId,
            operation.Target,
            [],
            [],
            new IsolationPreviewPlan(
                operation.OperationId,
                operation.InventoryGenerationId,
                operation.Target,
                operation.Ticket,
                operation.ResourceId,
                field,
                currentValue,
                proposedValue,
                operation.BaselineHash,
                operation.PlanDigest,
                operation.ExpiresAt,
                operation.ManualRollbackSteps),
            $"Confirm with: {ExpectedConfirmation(operation)}",
            operation.ManualRollbackSteps,
            AttemptCount: operation.AttemptCount);
    }

    private IsolateResult OperationResult(IsolationOperation operation, string action) =>
        OperationResult(operation, action, DateTimeOffset.UtcNow);

    internal static GatewaySubnetIsolationBaseline ReadGatewayBaseline(IsolationOperation operation)
    {
        var state = operation.BaselineStateJson;
        if (state is null || JsonSerializer.Deserialize(
                state,
                AzmcpJsonContext.Default.GatewaySubnetIsolationBaseline) is not { } baseline
            || !AzureResourceId.TryValidateApplicationGateway(baseline.GatewayId)
            || !AzureResourceId.TryValidateVirtualNetworkSubnet(baseline.SubnetId)
            || !AzureResourceId.TryValidateNetworkSecurityGroup(baseline.IsolationNetworkSecurityGroupId)
            || (baseline.ExistingNetworkSecurityGroupId is not null
                && !AzureResourceId.TryValidateNetworkSecurityGroup(baseline.ExistingNetworkSecurityGroupId))
            || baseline.GatewayId != AzureResourceId.Normalize(operation.ResourceId)
            || baseline.SubnetContentHash is not { Length: 64 }
            || !baseline.SubnetContentHash.All(char.IsAsciiHexDigit)
            || baseline.IsolationNetworkSecurityGroupHash is not { Length: 64 }
            || !baseline.IsolationNetworkSecurityGroupHash.All(char.IsAsciiHexDigit)
            || baseline.IsIsolated
            || HashPlan(JsonSerializer.Serialize(
                baseline,
                AzmcpJsonContext.Default.GatewaySubnetIsolationBaseline)) != operation.BaselineHash)
        {
            throw new InvalidOperationException("The persisted Application Gateway subnet isolation baseline is invalid.");
        }

        return baseline;
    }

    private IsolateResult OperationResult(
        IsolationOperation operation,
        string action,
        DateTimeOffset now)
    {
        var projected = operation.ProjectAt(now);
        return new(
            action,
            projected.Status,
            projected.OperationId,
            projected.Target,
            [],
            [],
            null,
            projected.Outcome ?? $"Operation is {projected.Status}.",
            projected.Status is IsolationOperationStatus.Cancelled or IsolationOperationStatus.Expired
                ? []
                : projected.ManualRollbackSteps,
            projected.QueuedAt,
            projected.StartedAt,
            projected.VerifyingAt,
            projected.CompletedAt,
            projected.AttemptCount,
            projected.NextAttemptAt,
            projected.LastError);
    }

    private static void EnsureCancellable(IsolationOperation operation)
    {
        var now = DateTimeOffset.UtcNow;
        var projected = operation.ProjectAt(now);
        if (IsolationOperationStatus.CanCancel(
                projected.Status,
                projected.ExpiresAt,
                now))
        {
            return;
        }

        if (IsolationOperationStatus.IsTerminal(projected.Status))
        {
            throw new ToolInputException(
                $"The isolation operation is already in terminal status '{projected.Status}' and cannot be cancelled.",
                409);
        }

        throw new ToolInputException(
            $"The isolation operation is already in progress with status '{operation.Status}' and cannot be safely cancelled.",
            409);
    }

    private static void ValidateConfirmation(
        IsolationOperation operation,
        string? confirmation,
        bool required)
    {
        if (!required)
        {
            return;
        }

        var expectedConfirmation = ExpectedConfirmation(operation);
        if (confirmation is null
            || confirmation.Length != expectedConfirmation.Length
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedConfirmation),
                Encoding.UTF8.GetBytes(confirmation)))
        {
            throw new ToolInputException(
                $"confirmation must be exactly '{expectedConfirmation}'.",
                409);
        }
    }

    private static string ExpectedConfirmation(IsolationOperation operation) =>
        $"APPROVE {operation.OperationId:D} {operation.PlanDigest}";

    private static void ValidateActor(IsolationOperation operation, string actorId)
    {
        if (!operation.ActorId.Equals(actorId, StringComparison.Ordinal))
        {
            throw new ToolInputException("The isolation operation belongs to a different caller.", 403);
        }
    }

    private static void EnsureResourceType(string resourceId, string? requiredTargetResourceType)
    {
        if (requiredTargetResourceType is not null
            && !MatchesResourceType(resourceId, requiredTargetResourceType))
        {
            throw new ToolInputException(
                "The resource ID is not supported by this isolation tool.",
                400);
        }
    }

    private static bool MatchesResourceType(string resourceId, string targetResourceType) =>
        targetResourceType switch
        {
            IsolationTargetType.AppService => AzureResourceId.TryValidateWebSite(resourceId),
            IsolationTargetType.VirtualMachine => AzureResourceId.TryValidateVirtualMachine(resourceId),
            IsolationTargetType.ApplicationGateway => AzureResourceId.TryValidateApplicationGateway(resourceId),
            _ => false
        };

    private static void EnsureOperationResourceType(
        IsolationOperation operation,
        string? requiredTargetResourceType)
    {
        if (requiredTargetResourceType is not null
            && operation.TargetResourceType != requiredTargetResourceType)
        {
            throw new ToolInputException(
                "The operation belongs to a different resource-specific isolation tool.",
                409);
        }
    }

    private IsolationCandidate[] BuildCandidates(IReadOnlyList<InventoryMapping> mappings) =>
        mappings
            .GroupBy(mapping => AzureResourceId.Normalize(mapping.ResourceId), StringComparer.Ordinal)
            .Select(group =>
            {
                var resourceId = group.Key;
                var protectedResource = settings.IsProtectedResource(resourceId);
                var supported = AzureResourceId.TryValidateIsolationTarget(resourceId)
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
            throw new ToolInputException("Resource isolation is not enabled on this server.", 503);
        }
    }
}
