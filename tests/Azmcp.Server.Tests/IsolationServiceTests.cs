using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolationServiceTests
{
    private const string FirstResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";
    private const string SecondResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test-two";
    private const string FunctionResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/func-test";
    private const string VirtualMachineResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Compute/virtualMachines/vm-test";
    private const string ControlAppResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control";
    private const string AutomationResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Automation/automationAccounts/aa-scanner";
    private const string PostgresResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.DBforPostgreSQL/flexibleServers/psql-inventory";
    private const string Actor = "tenant:caller";
    private const string BaselineHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task AmbiguousPreviewReturnsCandidatesWithoutReadingOrWritingAzure()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId, SecondResourceId));

        var result = await service.ExecuteAsync(
            Preview(),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("needs-selection", result.Status);
        Assert.Equal(2, result.Candidates.Length);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, TestContext.Current.CancellationToken);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StaleInventoryStopsBeforeAzureReadOrAuditPreview()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(LookupAt(DateTimeOffset.UtcNow.AddHours(-2), FirstResourceId));

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Preview(), Actor, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, TestContext.Current.CancellationToken);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AlreadyDisabledTargetDoesNotCreateExecutablePlan()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadPreviewBaselineAsync(
                Arg.Is<string>(id => id == FirstResourceId.ToLowerInvariant()),
                Arg.Any<CancellationToken>())
            .Returns(Baseline("Disabled"));

        var result = await service.ExecuteAsync(
            Preview(),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("already-isolated", result.Status);
        Assert.Null(result.Plan);
        Assert.Null(result.OperationId);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, "Enabled")]
    [InlineData(true, "Disabled")]
    public async Task AseTargetCannotCreatePreview(bool directResourceId, string publicNetworkAccess)
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadPreviewBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
            .Returns(Baseline(publicNetworkAccess) with { IsAppServiceEnvironment = true });

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                directResourceId ? Preview() with { Target = FirstResourceId } : Preview(),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains("ASE", error.Message, StringComparison.Ordinal);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MissingEtagPreventsUnconditionalPreviewPlan()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadPreviewBaselineAsync(
                Arg.Is<string>(id => id == FirstResourceId.ToLowerInvariant()),
                Arg.Any<CancellationToken>())
            .Returns(Baseline() with { ETag = null });

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Preview(), Actor, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(ControlAppResourceId)]
    [InlineData(AutomationResourceId)]
    [InlineData(PostgresResourceId)]
    public async Task ProtectedControlPlaneResourceCannotBeSelected(string resourceId)
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(resourceId));

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Preview(), Actor, TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PreviewPersistsBoundPendingPlanAndManualRestore()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadPreviewBaselineAsync(
                Arg.Is<string>(id => id == FirstResourceId.ToLowerInvariant()),
                Arg.Any<CancellationToken>())
            .Returns(Baseline());
        IsolationOperation? stored = null;
        repository.CreatePreviewAsync(
                Arg.Do<IsolationOperation>(operation => stored = operation),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await service.ExecuteAsync(
            Preview(),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("ready-for-confirmation", result.Status);
        Assert.NotNull(stored);
        Assert.Equal(stored!.PlanDigest, result.Plan!.PlanDigest);
        Assert.Equal(IsolationOperationStatus.PendingApproval, stored.Status);
        Assert.Contains(stored.ManualRollbackSteps,
            step => step.StartsWith("az rest --method patch", StringComparison.Ordinal));
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DirectResourceIdPreviewUsesArmWithoutInventoryAndPersistsApprovalPlan()
    {
        var (service, repository, executor) = CreateService();
        executor.ReadPreviewBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
            .Returns(Baseline());
        IsolationOperation? stored = null;
        repository.CreatePreviewAsync(
                Arg.Do<IsolationOperation>(operation => stored = operation),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await service.ExecuteAsync(
            Preview() with { Target = FirstResourceId },
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("ready-for-confirmation", result.Status);
        Assert.NotNull(stored);
        Assert.Null(stored.InventoryGenerationId);
        Assert.Null(result.Plan!.InventoryGenerationId);
        Assert.Equal(FirstResourceId.ToLowerInvariant(), result.Plan.ResourceId);
        Assert.Equal(Actor, stored.ActorId);
        Assert.Equal(IsolationOperationStatus.PendingApproval, stored.Status);
        Assert.Contains(result.Gaps, gap => gap.Contains("without inventory", StringComparison.Ordinal));
        await repository.DidNotReceiveWithAnyArgs().GetLatestLookupAsync(null!, CancellationToken.None);
        await executor.DidNotReceiveWithAnyArgs().DisablePublicNetworkAsync(null!, null!, CancellationToken.None);

        repository.GetOperationAsync(stored.OperationId, Arg.Any<CancellationToken>()).Returns(stored);
        var ownershipError = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Confirm(stored), "tenant:other", TestContext.Current.CancellationToken));
        Assert.Equal(403, ownershipError.Status);
        var approval = await service.ExecuteAsync(
            Confirm(stored, includeConfirmation: false), Actor, TestContext.Current.CancellationToken);
        Assert.Equal("ApprovalRequired", approval.Status);
        await repository.DidNotReceiveWithAnyArgs().QueueAsync(Guid.Empty, CancellationToken.None);
    }

    [Fact]
    public async Task AppServiceToolRejectsVirtualMachineResourceIdBeforeArmRead()
    {
        var virtualMachineExecutor = Substitute.For<IVirtualMachineIsolationExecutor>();
        var (service, repository, executor) = CreateService(
            virtualMachineExecutor: virtualMachineExecutor);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Preview() with { Target = VirtualMachineResourceId },
                Actor,
                TestContext.Current.CancellationToken,
                IsolationTargetType.AppService));

        Assert.Equal(400, error.Status);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, TestContext.Current.CancellationToken);
        await virtualMachineExecutor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, Guid.Empty, TestContext.Current.CancellationToken);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AppServiceToolFiltersVirtualMachinesFromInventoryCandidates()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId, SecondResourceId, VirtualMachineResourceId));

        var result = await service.ExecuteAsync(
            Preview(),
            Actor,
            TestContext.Current.CancellationToken,
            IsolationTargetType.AppService);

        Assert.Equal("needs-selection", result.Status);
        Assert.Equal(2, result.Candidates.Length);
        Assert.DoesNotContain(
            result.Candidates,
            candidate => AzureResourceId.TryValidateVirtualMachine(candidate.ResourceId));
        await executor.DidNotReceiveWithAnyArgs()
            .ReadPreviewBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResourceToolCannotReadAnotherTypeOfOperation()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ResourceId = VirtualMachineResourceId,
            TargetResourceType = IsolationTargetType.VirtualMachine
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Status(operation),
                Actor,
                TestContext.Current.CancellationToken,
                IsolationTargetType.AppService));

        Assert.Equal(409, error.Status);
    }

    [Fact]
    public async Task DirectResourceIdRejectsProtectedSiteBeforeArmRead()
    {
        var (service, repository, executor) = CreateService();

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Preview() with { Target = ControlAppResourceId },
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        await executor.DidNotReceiveWithAnyArgs().ReadPreviewBaselineAsync(null!, CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().CreatePreviewAsync(null!, CancellationToken.None);
    }

    [Fact]
    public async Task DirectResourceIdDoesNotCreatePlanWhenArmReadFails()
    {
        var (service, repository, executor) = CreateService();
        executor.ReadPreviewBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(404, "read"));

        await Assert.ThrowsAsync<ArmRequestException>(() =>
            service.ExecuteAsync(
                Preview() with { Target = FirstResourceId },
                Actor,
                TestContext.Current.CancellationToken));

        await repository.DidNotReceiveWithAnyArgs().CreatePreviewAsync(null!, CancellationToken.None);
    }

    [Fact]
    public async Task DirectResourceIdDoesNotCreatePlanForMismatchedArmResource()
    {
        var (service, repository, executor) = CreateService();
        executor.ReadPreviewBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
            .Returns(Baseline(resourceId: SecondResourceId));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(
                Preview() with { Target = FirstResourceId },
                Actor,
                TestContext.Current.CancellationToken));

        await repository.DidNotReceiveWithAnyArgs().CreatePreviewAsync(null!, CancellationToken.None);
    }

    [Theory]
    [InlineData(null, VirtualMachineIsolationDirection.Inbound)]
    [InlineData(VirtualMachineIsolationDirection.Outbound, VirtualMachineIsolationDirection.Outbound)]
    [InlineData(VirtualMachineIsolationDirection.Both, VirtualMachineIsolationDirection.Both)]
    public async Task VirtualMachinePreviewPersistsDirectionNicBaselineAndManualRollbackCommands(
        string? requestedDirection,
        string expectedDirection)
    {
        var virtualMachineExecutor = Substitute.For<IVirtualMachineIsolationExecutor>();
        var (service, repository, _) = CreateService(virtualMachineExecutor: virtualMachineExecutor);
        var nicId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkInterfaces/vm-test-nic";
        var originalNsgId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkSecurityGroups/original-nsg";
        var baseline = new VirtualMachineBaseline(
            VirtualMachineResourceId.ToLowerInvariant(),
            BaselineHash,
            [
                new VirtualMachineNicBaseline(
                    nicId,
                    "chinanorth3",
                    "\"nic-etag\"",
                    originalNsgId,
                    $"{nicId[..nicId.IndexOf("/providers/", StringComparison.Ordinal)]}/providers/Microsoft.Network/networkSecurityGroups/azmcp-vmiso-operation-0")
            ]);
        virtualMachineExecutor.ReadPreviewBaselineAsync(
                VirtualMachineResourceId.ToLowerInvariant(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(baseline);
        IsolationOperation? stored = null;
        repository.CreatePreviewAsync(
                Arg.Do<IsolationOperation>(operation => stored = operation),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await service.ExecuteAsync(
            Preview() with
            {
                Target = VirtualMachineResourceId,
                NetworkDirection = requestedDirection
            },
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("ready-for-confirmation", result.Status);
        Assert.Equal("networkInterfaces[*].properties.networkSecurityGroup.id", result.Plan!.Field);
        Assert.Equal(IsolationTargetType.VirtualMachine, stored!.TargetResourceType);
        Assert.NotNull(stored.BaselineStateJson);
        var storedBaseline = System.Text.Json.JsonSerializer.Deserialize(
            stored.BaselineStateJson,
            AzmcpJsonContext.Default.VirtualMachineBaseline);
        Assert.Equal(expectedDirection, storedBaseline!.NetworkDirection);
        if (expectedDirection == VirtualMachineIsolationDirection.Both)
        {
            Assert.Contains("deny-all inbound and outbound NSGs", result.Plan.ProposedValue, StringComparison.Ordinal);
        }
        else if (expectedDirection == VirtualMachineIsolationDirection.Inbound)
        {
            Assert.Contains("deny-all inbound NSGs", result.Plan.ProposedValue, StringComparison.Ordinal);
            Assert.DoesNotContain("outbound", result.Plan.ProposedValue, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("deny-all outbound NSGs", result.Plan.ProposedValue, StringComparison.Ordinal);
            Assert.DoesNotContain("inbound", result.Plan.ProposedValue, StringComparison.Ordinal);
        }
        Assert.Contains(result.ManualRollbackSteps,
            step => step.Contains(originalNsgId, StringComparison.Ordinal));
        Assert.Contains(result.ManualRollbackSteps,
            step => step.StartsWith("az network nsg delete", StringComparison.Ordinal));
        await repository.DidNotReceiveWithAnyArgs()
            .GetLatestLookupAsync(null!, CancellationToken.None);
        repository.GetOperationAsync(stored.OperationId, Arg.Any<CancellationToken>())
            .Returns(stored);

        var approval = await service.ExecuteAsync(
            Confirm(stored, includeConfirmation: false),
            Actor,
            TestContext.Current.CancellationToken,
            IsolationTargetType.VirtualMachine);

        Assert.Equal("networkInterfaces[*].properties.networkSecurityGroup.id", approval.Plan!.Field);
        Assert.Equal(result.Plan.ProposedValue, approval.Plan!.ProposedValue);
    }

    [Fact]
    public async Task FunctionAppIsAcceptedAsSupportedWebSiteTarget()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FunctionResourceId));
        executor.ReadPreviewBaselineAsync(
                Arg.Is<string>(id => id == FunctionResourceId.ToLowerInvariant()),
                Arg.Any<CancellationToken>())
            .Returns(Baseline(
                resourceId: FunctionResourceId,
                kind: "functionapp,windows"));

        var result = await service.ExecuteAsync(
            Preview(),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("ready-for-confirmation", result.Status);
        Assert.Equal(FunctionResourceId.ToLowerInvariant(), result.Plan!.ResourceId);
    }

    [Fact]
    public async Task ConfirmWithoutTextReturnsApprovalRequiredWithoutQueuing()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var result = await service.ExecuteAsync(
            Confirm(operation, includeConfirmation: false),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("ApprovalRequired", result.Status);
        Assert.NotNull(result.Plan);
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmRejectsDigestMismatchBeforeQueue()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Confirm(operation, new string('b', 64)),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StatusProjectsExpiredPendingApprovalWithoutWaitingForWorker()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var result = await service.ExecuteAsync(
            Status(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Expired, result.Status);
        Assert.NotNull(result.CompletedAt);
        Assert.Empty(result.ManualRollbackSteps);
    }

    [Fact]
    public async Task ExpiredPendingOperationCannotBeCancelled()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Cancel(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains(IsolationOperationStatus.Expired, error.Message, StringComparison.Ordinal);
        await repository.DidNotReceiveWithAnyArgs()
            .CancelAsync(Guid.Empty, null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmRejectsTargetThatBecameProtectedAfterPreview()
    {
        var (service, repository, _) = CreateService([FirstResourceId.ToUpperInvariant()]);
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Confirm(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmQueuesWithoutCallingArm()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        var queued = operation with
        {
            Status = IsolationOperationStatus.Queued,
            QueuedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation, queued);
        repository.QueueAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await service.ExecuteAsync(
            Confirm(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Queued, result.Status);
        Assert.NotNull(result.QueuedAt);
        await repository.Received(1).QueueAsync(operation.OperationId, Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RepeatedConfirmReturnsOriginalQueuedOperation()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = IsolationOperationStatus.Queued,
            QueuedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            NextAttemptAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var result = await service.ExecuteAsync(
            Confirm(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Queued, result.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(IsolationOperationStatus.PendingApproval)]
    [InlineData(IsolationOperationStatus.Queued)]
    public async Task UnstartedOperationCanBeCancelledWithAuditReason(string status)
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = status,
            QueuedAt = status == IsolationOperationStatus.Queued ? DateTimeOffset.UtcNow : null
        };
        var cancelled = operation with
        {
            Status = IsolationOperationStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Cancelled by the operation owner before execution: Duplicate request."
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation, cancelled);
        repository.CancelAsync(
                operation.OperationId,
                Actor,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await service.ExecuteAsync(
            Cancel(operation, "Duplicate request"),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Cancelled, result.Status);
        Assert.Empty(result.ManualRollbackSteps);
        await repository.Received(1).CancelAsync(
            operation.OperationId,
            Actor,
            Arg.Is<string>(reason => reason.Contains("Duplicate request", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryPassesTheSelectedResourceTypeToTheRepository()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ResourceId = VirtualMachineResourceId,
            TargetResourceType = IsolationTargetType.VirtualMachine
        };
        repository.QueryOperationsAsync(
                Actor,
                VirtualMachineResourceId,
                null,
                20,
                Arg.Any<CancellationToken>(),
                IsolationTargetType.VirtualMachine)
            .Returns([operation]);

        var result = await service.ExecuteAsync(
            Query(VirtualMachineResourceId),
            Actor,
            TestContext.Current.CancellationToken,
            IsolationTargetType.VirtualMachine);

        Assert.Single(result.Operations!);
        await repository.Received(1).QueryOperationsAsync(
            Actor,
            VirtualMachineResourceId,
            null,
            20,
            Arg.Any<CancellationToken>(),
            IsolationTargetType.VirtualMachine);
    }

    [Fact]
    public async Task RepeatedCancellationIsIdempotent()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = IsolationOperationStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var result = await service.ExecuteAsync(
            Cancel(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Cancelled, result.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .CancelAsync(Guid.Empty, null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DifferentCallerCannotCancelOperation()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Cancel(operation),
                "tenant:other",
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .CancelAsync(Guid.Empty, null!, null!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(IsolationOperationStatus.Isolated)]
    [InlineData(IsolationOperationStatus.Failed)]
    [InlineData(IsolationOperationStatus.ManualRequired)]
    public async Task CompletedOperationCannotBeCancelled(string status)
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Cancel(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains("cannot be cancelled", error.Message, StringComparison.Ordinal);
        await repository.DidNotReceiveWithAnyArgs()
            .CancelAsync(Guid.Empty, null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RunningOperationCannotBeCancelled()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = IsolationOperationStatus.Running,
            StartedAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Cancel(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains("already in progress", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryReturnsCallerScopedOperationsWithTableFriendlySummary()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = IsolationOperationStatus.Queued,
            QueuedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow
        };
        repository.QueryOperationsAsync(
                Actor,
                FirstResourceId,
                IsolationOperationStatus.Queued,
                10,
                Arg.Any<CancellationToken>())
            .Returns([operation]);

        var result = await service.ExecuteAsync(
            Query(FirstResourceId, IsolationOperationStatus.Queued, 10),
            Actor,
            TestContext.Current.CancellationToken);

        var summary = Assert.Single(result.Operations!);
        Assert.Equal("query-results", result.Status);
        Assert.Equal(operation.OperationId, summary.OperationId);
        Assert.Equal(FirstResourceId, summary.ResourceId);
        Assert.Equal(operation.Ticket, summary.Ticket);
        Assert.Equal(IsolationOperationStatus.Queued, summary.Status);
        Assert.True(summary.Cancellable);
        await repository.Received(1).QueryOperationsAsync(
            Actor,
            FirstResourceId,
            IsolationOperationStatus.Queued,
            10,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryRejectsRowsOwnedByAnotherCaller()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with { ActorId = "tenant:other" };
        repository.QueryOperationsAsync(
                Actor,
                FirstResourceId,
                null,
                20,
                Arg.Any<CancellationToken>())
            .Returns([operation]);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Query(FirstResourceId),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
    }

    [Fact]
    public async Task QueryMarksExpiredPreviewAndMakesItNonCancellable()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        repository.QueryOperationsAsync(
                Actor,
                FirstResourceId,
                null,
                20,
                Arg.Any<CancellationToken>())
            .Returns([operation]);

        var result = await service.ExecuteAsync(
            Query(FirstResourceId),
            Actor,
            TestContext.Current.CancellationToken);

        var summary = Assert.Single(result.Operations!);
        Assert.Equal(IsolationOperationStatus.Expired, summary.Status);
        Assert.False(summary.Cancellable);
        Assert.NotNull(summary.CompletedAt);
    }

    [Fact]
    public async Task ConcurrentConfirmReturnsWinnerQueuedOperation()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation();
        var queued = operation with
        {
            Status = IsolationOperationStatus.Queued,
            QueuedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation, queued);
        repository.QueueAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await service.ExecuteAsync(
            Confirm(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal(IsolationOperationStatus.Queued, result.Status);
        await repository.Received(1).QueueAsync(operation.OperationId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StatusReturnsExistingOperationForOriginalCaller()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            Status = IsolationOperationStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            AttemptCount = 2,
            LeaseOwner = "worker-a",
            LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1)
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var result = await service.ExecuteAsync(
            Status(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("status", result.Action);
        Assert.Equal(IsolationOperationStatus.Running, result.Status);
        Assert.Equal(2, result.AttemptCount);
    }

    [Fact]
    public async Task ExpiredPreviewIsMarkedExpiredInsteadOfQueued()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation() with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1)
        };
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Confirm(operation),
                Actor,
                TestContext.Current.CancellationToken));

        await repository.Received(1).ExpirePreviewAsync(
            operation.OperationId,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StatusRejectsDifferentCaller()
    {
        var (service, repository, _) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Status(operation),
                "tenant:other",
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
    }

    private static (
        IsolationService Service,
        IIsolationRepository Repository,
        IAppServiceIsolationExecutor Executor) CreateService(
        string[]? protectedResourceIds = null,
        IVirtualMachineIsolationExecutor? virtualMachineExecutor = null)
    {
        var repository = Substitute.For<IIsolationRepository>();
        var executor = Substitute.For<IAppServiceIsolationExecutor>();
        virtualMachineExecutor ??= Substitute.For<IVirtualMachineIsolationExecutor>();
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder().Build());
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            protectedResourceIds ?? [
                ControlAppResourceId.ToLowerInvariant(),
                AutomationResourceId.ToLowerInvariant(),
                PostgresResourceId.ToLowerInvariant()
            ]);
        return (
            new IsolationService(
                cloud,
                settings,
                repository,
                executor,
                virtualMachineExecutor,
                NullLogger<IsolationService>.Instance),
            repository,
            executor);
    }

    private static IsolateOptions Preview() => new(
        "preview", "20.10.20.30", "app.example.cn", 443, "/api", "INC-42",
        null, null, null, null);

    private static IsolateOptions Confirm(
        IsolationOperation operation,
        string? digest = null,
        bool includeConfirmation = true) => new(
        "confirm", null, null, null, null, null, null, operation.OperationId,
        digest ?? operation.PlanDigest,
        includeConfirmation ? $"APPROVE {operation.OperationId:D} {operation.PlanDigest}" : null);

    private static IsolateOptions Status(IsolationOperation operation) => new(
        "status", null, null, null, null, null, null, operation.OperationId, null, null);

    private static IsolateOptions Cancel(
        IsolationOperation operation,
        string? reason = null) =>
        new(
            "cancel", null, null, null, null, null, null, operation.OperationId,
            null, null, reason);

    private static IsolateOptions Query(
        string target,
        string? operationStatus = null,
        int limit = 20) =>
        new(
            "query", target, null, null, null, null, null, null,
            null, null, null, operationStatus, limit);

    private static InventoryLookup Lookup(params string[] resourceIds) =>
        LookupAt(DateTimeOffset.UtcNow.AddMinutes(-1), resourceIds);

    private static InventoryLookup LookupAt(DateTimeOffset completedAt, params string[] resourceIds)
    {
        var mappings = resourceIds.Select((resourceId, index) => new InventoryMapping(
            Guid.NewGuid(),
            "20.10.20.30",
            "app.example.cn",
            resourceId,
            $"$.candidate[{index}]",
            "arg-endpoint-hostname",
            completedAt)).ToArray();
        return new InventoryLookup(Guid.NewGuid(), completedAt, mappings);
    }

    private static AppServiceBaseline Baseline(
        string publicNetworkAccess = "Enabled",
        string state = "Running",
        string hash = BaselineHash,
        string resourceId = FirstResourceId,
        string kind = "app") => new(
        resourceId,
        kind,
        publicNetworkAccess,
        state,
        "\"baseline-etag\"",
        hash,
        false);

    private static IsolationOperation Operation()
    {
        var operationId = Guid.NewGuid();
        return new IsolationOperation(
            operationId,
            Guid.NewGuid(),
            Actor,
            "20.10.20.30",
            "app.example.cn",
            443,
            "/api",
            "INC-42",
            FirstResourceId,
            "Enabled",
            "Running",
            "\"baseline-etag\"",
            BaselineHash,
            new string('a', 64),
            IsolationOperationStatus.PendingApproval,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10),
            null,
            null,
            ["az rest --method patch --url 'restore'"]);
    }
}
