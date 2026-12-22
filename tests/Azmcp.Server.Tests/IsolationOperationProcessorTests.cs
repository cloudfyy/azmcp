using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolationOperationProcessorTests
{
    private const string ResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";
    private const string BaselineHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string LeaseOwner = "worker-test";

    [Fact]
    public async Task DesiredStateIsCompletedWithoutDuplicatePatch()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline("Disabled"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Isolated,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LegacyPlanWithoutNonAtomicDigestRequiresNewPreview()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation() with { PlanDigest = new string('a', 64) };

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("new preview", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BaselineDriftRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline("Enabled", "Stopped", new string('c', 64)));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("drift", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MissingEtagRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline() with { ETag = null });

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("ETag", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EtagChangedAfterPreviewRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline() with { ETag = "\"changed\"" });

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("ETag changed", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactBaselineIsPatchedAndVerified(bool hasInventoryGeneration)
    {
        var (processor, repository, executor) = CreateProcessor();
        var operationWithoutDigest = Operation() with
        {
            InventoryGenerationId = hasInventoryGeneration ? Guid.NewGuid() : null
        };
        var operation = operationWithoutDigest with
        {
            PlanDigest = IsolationPlanDigest.Compute(operationWithoutDigest)
        };
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline(), Baseline("Disabled"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).BeginVerifyingAsync(
            operation.OperationId,
            LeaseOwner,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
        await executor.Received(1).DisablePublicNetworkAsync(
            ResourceId,
            "\"baseline-etag\"",
            Arg.Any<CancellationToken>());
        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Isolated,
            Arg.Is<string>(message => message.Contains("readback", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransientPreWriteFailureIsRequeuedWithBoundedDelay()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(429, "read"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).RequeueAsync(
            operation.OperationId,
            LeaseOwner,
            Arg.Is<DateTimeOffset>(time => time > DateTimeOffset.UtcNow),
            "ARM HTTP 429",
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PatchErrorWithDisabledReadbackCompletesDesiredState()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline(), Baseline("Disabled"));
        executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"baseline-etag\"",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Isolated,
            Arg.Is<string>(message => message.Contains("desired state", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PatchErrorWithUnchangedBaselineIsNotRetried()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline(), Baseline());
        executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"baseline-etag\"",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("no automatic retry", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .RequeueAsync(Guid.Empty, null!, default, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EtagConflictRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline(), Baseline());
        executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"baseline-etag\"",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(412, "patch"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("unknown", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .RequeueAsync(Guid.Empty, null!, default, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnknownWriteOutcomeRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(Baseline()),
                Task.FromResult(Baseline()),
                Task.FromException<AppServiceBaseline>(new HttpRequestException("readback unavailable")));
        executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"baseline-etag\"",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("unknown", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .RequeueAsync(Guid.Empty, null!, default, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResourceDeletedBeforeWriteFailsWithoutPatch()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(404, "read"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Failed,
            Arg.Is<string>(message => message.Contains("no isolation write", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResourceDeletedAfterWriteStartsRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(Baseline()),
                Task.FromResult(Baseline()),
                Task.FromException<AppServiceBaseline>(new ArmRequestException(404, "readback")));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("verification was unavailable", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SingleWriterModeRequiresTwoIdenticalReadsBeforePatch()
    {
        var (processor, repository, executor) = CreateProcessor(
            concurrencyMode: IsolationConcurrencyMode.SingleWriterReconcile);
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline() with { ETag = "\"changed\"" });

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("consecutive reads", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentSameStopCompletesDesiredStateWithoutPatch()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline("Disabled"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Isolated,
            Arg.Is<string>(message => message.Contains("desired state", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentSameStopFromDifferentResourceRequiresReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(
                Baseline(),
                Baseline("Disabled") with { ResourceId = ResourceId.Replace("app-test", "other-app") });

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("different", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AttemptAboveLimitFailsWithoutArmRead()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation() with { AttemptCount = 4 };

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Failed,
            Arg.Is<string>(message => message.Contains("Maximum", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ProtectedTargetFailsWithoutArmReadOrWrite()
    {
        var (processor, repository, executor) = CreateProcessor([ResourceId.ToUpperInvariant()]);
        var operation = Operation();

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Failed,
            Arg.Is<string>(message => message.Contains("protected", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
        await executor.DidNotReceiveWithAnyArgs()
            .ReadBaselineAsync(null!, TestContext.Current.CancellationToken);
        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LostLeaseStopsBeforePatch()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline());
        repository.BeginVerifyingAsync(
                operation.OperationId,
                LeaseOwner,
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>())
            .Returns(false);

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await executor.DidNotReceiveWithAnyArgs()
            .DisablePublicNetworkAsync(null!, null!, TestContext.Current.CancellationToken);
    }

    private static (
        IsolationOperationProcessor Processor,
        IIsolationRepository Repository,
        IAppServiceIsolationExecutor Executor) CreateProcessor(
        string[]? protectedResourceIds = null,
        string concurrencyMode = IsolationConcurrencyMode.SingleWriterReconcile)
    {
        var repository = Substitute.For<IIsolationRepository>();
        repository.BeginVerifyingAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        repository.CompleteAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        repository.RequeueAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        var executor = Substitute.For<IAppServiceIsolationExecutor>();
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            protectedResourceIds ?? ["/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"],
            WorkerMaxAttempts: 3,
            ConcurrencyMode: concurrencyMode);
        return (
            new IsolationOperationProcessor(
                settings,
                repository,
                executor,
                NullLogger<IsolationOperationProcessor>.Instance),
            repository,
            executor);
    }

    private static IsolationOperation Operation()
    {
        var operation = new IsolationOperation(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "tenant:caller",
            "20.10.20.30",
            "app.example.cn",
            443,
            "/api",
            "INC-42",
            ResourceId,
            "Enabled",
            "Running",
            "\"baseline-etag\"",
            BaselineHash,
            string.Empty,
            IsolationOperationStatus.Running,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10),
            null,
            null,
            ["az rest --method patch --url 'restore'"],
            DateTimeOffset.UtcNow.AddSeconds(-1),
            DateTimeOffset.UtcNow,
            null,
            1,
            null,
            null,
            LeaseOwner,
            DateTimeOffset.UtcNow.AddMinutes(1));
        return operation with { PlanDigest = IsolationPlanDigest.Compute(operation) };
    }

    private static AppServiceBaseline Baseline(
        string publicNetworkAccess = "Enabled",
        string state = "Running",
        string hash = BaselineHash,
        string kind = "app") => new(
        ResourceId,
        kind,
        publicNetworkAccess,
        state,
        "\"baseline-etag\"",
        hash);
}
