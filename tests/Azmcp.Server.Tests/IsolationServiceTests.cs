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
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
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
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AlreadyDisabledTargetDoesNotCreateExecutablePlan()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadBaselineAsync(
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

    [Fact]
    public async Task MissingEtagPreventsUnconditionalPreviewPlan()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadBaselineAsync(
                Arg.Is<string>(id => id == FirstResourceId.ToLowerInvariant()),
                Arg.Any<CancellationToken>())
            .Returns(Baseline() with { ETag = null });

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Preview(), Actor, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DisabledConcurrencyModeAllowsReadOnlyCheckButRejectsExecutablePlan()
    {
        var (service, repository, executor) = CreateService(
            concurrencyMode: IsolationConcurrencyMode.Disabled);
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadBaselineAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Baseline());

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Preview(), Actor, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains("disabled", error.Message, StringComparison.OrdinalIgnoreCase);
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SingleWriterPreviewRequiresExplicitNonAtomicConfirmation()
    {
        var (service, repository, executor) = CreateService(
            concurrencyMode: IsolationConcurrencyMode.SingleWriterReconcile);
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadBaselineAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Baseline());
        IsolationOperation? stored = null;
        repository.CreatePreviewAsync(
                Arg.Do<IsolationOperation>(operation => stored = operation),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await service.ExecuteAsync(
            Preview(), Actor, TestContext.Current.CancellationToken);

        Assert.NotNull(stored);
        Assert.Contains(result.Gaps, gap => gap.Contains("NON-ATOMIC", StringComparison.Ordinal));
        Assert.Equal(
            $"Confirm with: APPROVE NON-ATOMIC {stored!.OperationId:D} {stored.PlanDigest}",
            result.Outcome);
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
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PreviewPersistsBoundPendingPlanAndManualRestore()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FirstResourceId));
        executor.ReadBaselineAsync(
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
        executor.ReadBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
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
        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(Confirm(stored), "tenant:other", TestContext.Current.CancellationToken));
        Assert.Equal(403, error.Status);
        var approval = await service.ExecuteAsync(
            Confirm(stored, includeConfirmation: false), Actor, TestContext.Current.CancellationToken);
        Assert.Equal("ApprovalRequired", approval.Status);
        await repository.DidNotReceiveWithAnyArgs().QueueAsync(Guid.Empty, CancellationToken.None);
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
        await executor.DidNotReceiveWithAnyArgs().ReadBaselineAsync(null!, CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().CreatePreviewAsync(null!, CancellationToken.None);
    }

    [Fact]
    public async Task DirectResourceIdDoesNotCreatePlanWhenArmReadFails()
    {
        var (service, repository, executor) = CreateService();
        executor.ReadBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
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
        executor.ReadBaselineAsync(FirstResourceId.ToLowerInvariant(), Arg.Any<CancellationToken>())
            .Returns(Baseline(resourceId: SecondResourceId));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(
                Preview() with { Target = FirstResourceId },
                Actor,
                TestContext.Current.CancellationToken));

        await repository.DidNotReceiveWithAnyArgs().CreatePreviewAsync(null!, CancellationToken.None);
    }

    [Fact]
    public async Task FunctionAppIsAcceptedAsSupportedWebSiteTarget()
    {
        var (service, repository, executor) = CreateService();
        repository.GetLatestLookupAsync("20.10.20.30", Arg.Any<CancellationToken>())
            .Returns(Lookup(FunctionResourceId));
        executor.ReadBaselineAsync(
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
    public async Task DisabledModeStillRejectsLegacyAtomicConfirmationText()
    {
        var (service, repository, _) = CreateService(
            concurrencyMode: IsolationConcurrencyMode.Disabled);
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);
        var options = Confirm(operation) with
        {
            Confirmation = $"APPROVE {operation.OperationId:D} {operation.PlanDigest}"
        };

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(options, Actor, TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        Assert.Contains("APPROVE NON-ATOMIC", error.Message, StringComparison.Ordinal);
        await repository.DidNotReceiveWithAnyArgs()
            .QueueAsync(Guid.Empty, TestContext.Current.CancellationToken);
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
    public async Task ExpiredPreviewIsMarkedFailedInsteadOfQueued()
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
        string concurrencyMode = IsolationConcurrencyMode.SingleWriterReconcile)
    {
        var repository = Substitute.For<IIsolationRepository>();
        var executor = Substitute.For<IAppServiceIsolationExecutor>();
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
            ],
            ConcurrencyMode: concurrencyMode);
        return (
            new IsolationService(
                cloud,
                settings,
                repository,
                executor,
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
        includeConfirmation
            ? $"APPROVE NON-ATOMIC {operation.OperationId:D} {operation.PlanDigest}"
            : null);

    private static IsolateOptions Status(IsolationOperation operation) => new(
        "status", null, null, null, null, null, null, operation.OperationId, null, null);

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
        hash);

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
