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
    private const string Subscription = "11111111-1111-1111-1111-111111111111";
    private const string FirstResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";
    private const string SecondResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test-two";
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
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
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
        await repository.DidNotReceiveWithAnyArgs()
            .CreatePreviewAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PreviewPersistsBoundPlanAndManualAzureCliRestore()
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
        Assert.NotNull(result.Plan);
        Assert.NotNull(stored);
        Assert.Equal(stored!.PlanDigest, result.Plan!.PlanDigest);
        Assert.Equal("preview", stored.Status);
        Assert.Contains(stored.ManualRollbackSteps, step => step.StartsWith("az rest --method patch", StringComparison.Ordinal));
        Assert.Contains(stored.ManualRollbackSteps, step => step.Contains("\"Enabled\"", StringComparison.Ordinal));
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmRejectsDigestMismatchBeforeClaimOrAzureWrite()
    {
        var (service, repository, executor) = CreateService();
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
            .ClaimPreviewAsync(Guid.Empty, TestContext.Current.CancellationToken);
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmRejectsBaselineDriftWithoutClaimingOrWriting()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);
        executor.ReadBaselineAsync(operation.ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline("Enabled", "Running", "different"));

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            service.ExecuteAsync(
                Confirm(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
        await repository.Received(1).RecordOutcomeAsync(
            operation.OperationId,
            "failed",
            Arg.Is<string>(message => message.Contains("drifted", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .ClaimPreviewAsync(Guid.Empty, TestContext.Current.CancellationToken);
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmClaimsThenWritesAndVerifiesExactlyOnce()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);
        repository.ClaimPreviewAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(true);
        executor.ReadBaselineAsync(operation.ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline("Disabled"));

        var result = await service.ExecuteAsync(
            Confirm(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("verified", result.Status);
        await executor.Received(1).DisablePublicNetworkAsync(
            operation.ResourceId,
            operation.BaselineETag,
            Arg.Any<CancellationToken>());
        await repository.Received(1).RecordOutcomeAsync(
            operation.OperationId,
            "verified",
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WriteErrorWithDisabledReadbackIsReconciledAsVerified()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);
        repository.ClaimPreviewAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(true);
        executor.ReadBaselineAsync(operation.ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline("Disabled"));
        executor.DisablePublicNetworkAsync(
                operation.ResourceId,
                operation.BaselineETag,
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        var result = await service.ExecuteAsync(
            Confirm(operation),
            Actor,
            TestContext.Current.CancellationToken);

        Assert.Equal("verified", result.Status);
        await repository.Received(1).RecordOutcomeAsync(
            operation.OperationId,
            "verified",
            Arg.Is<string>(message => message.Contains("readback", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownWriteOutcomeIsMarkedForReconciliationAndIsNotRetried()
    {
        var (service, repository, executor) = CreateService();
        var operation = Operation();
        repository.GetOperationAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(operation);
        repository.ClaimPreviewAsync(operation.OperationId, Arg.Any<CancellationToken>())
            .Returns(true);
        executor.ReadBaselineAsync(operation.ResourceId, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(Baseline()),
                Task.FromException<AppServiceBaseline>(new HttpRequestException("readback unavailable")));
        executor.DisablePublicNetworkAsync(
                operation.ResourceId,
                operation.BaselineETag,
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        var error = await Assert.ThrowsAsync<IsolationWriteException>(() =>
            service.ExecuteAsync(
                Confirm(operation),
                Actor,
                TestContext.Current.CancellationToken));

        Assert.Equal(503, error.Status);
        await repository.Received(1).RecordOutcomeAsync(
            operation.OperationId,
            "needs_reconciliation",
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await executor.Received(1).DisablePublicNetworkAsync(
            operation.ResourceId,
            operation.BaselineETag,
            Arg.Any<CancellationToken>());
    }

    private static (
        IsolationService Service,
        IIsolationRepository Repository,
        IAppServiceIsolationExecutor Executor) CreateService()
    {
        var repository = Substitute.For<IIsolationRepository>();
        var executor = Substitute.For<IAppServiceIsolationExecutor>();
        var configuration = new ConfigurationBuilder().Build();
        var cloud = AzureCloudSettings.Load(configuration);
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            [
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
                NullLogger<IsolationService>.Instance),
            repository,
            executor);
    }

    private static IsolateOptions Preview() => new(
        "preview", "20.10.20.30", "app.example.cn", 443, "/api", "INC-42",
        null, null, null, null);

    private static IsolateOptions Confirm(
        IsolationOperation operation,
        string? digest = null) => new(
        "confirm", null, null, null, null, null, null, operation.OperationId,
        digest ?? operation.PlanDigest,
        $"APPROVE {operation.OperationId:D} {operation.PlanDigest}");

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
        string hash = BaselineHash) => new(
        FirstResourceId,
        publicNetworkAccess,
        state,
        "\"baseline-etag\"",
        hash);

    private static IsolationOperation Operation()
    {
        var operationId = Guid.NewGuid();
        var digest = new string('a', 64);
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
            digest,
            "preview",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10),
            null,
            null,
            ["az rest --method patch --url 'restore'"]);
    }
}
