using System.Text.Json;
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
    private const string VirtualMachineResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Compute/virtualMachines/vm-test";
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

    [Theory]
    [InlineData("Enabled")]
    [InlineData("Disabled")]
    public async Task AseTargetRequiresManualReconciliationWithoutPatch(string publicNetworkAccess)
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(publicNetworkAccess) with { IsAppServiceEnvironment = true });

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.ManualRequired,
            Arg.Is<string>(message => message.Contains("ASE", StringComparison.Ordinal)),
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactBaselineIsPatchedAndVerified(bool hasInventoryGeneration)
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation() with
        {
            InventoryGenerationId = hasInventoryGeneration ? Guid.NewGuid() : null
        };
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline("Disabled"));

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
    public async Task VirtualMachineIsolationAppliesAndVerifiesEveryNicNsg()
    {
        var virtualMachineExecutor = Substitute.For<IVirtualMachineIsolationExecutor>();
        var (processor, repository, _) = CreateProcessor(virtualMachineExecutor: virtualMachineExecutor);
        var nicId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkInterfaces/vm-test-nic";
        var baseline = new VirtualMachineBaseline(
            VirtualMachineResourceId,
            BaselineHash,
            [
                new VirtualMachineNicBaseline(
                    nicId,
                    "chinanorth3",
                    "\"nic-etag\"",
                    null,
                    "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkSecurityGroups/azmcp-vmiso-test-0")
            ]);
        var operation = Operation() with
        {
            ResourceId = VirtualMachineResourceId,
            TargetResourceType = IsolationTargetType.VirtualMachine,
            BaselineStateJson = JsonSerializer.Serialize(
                baseline,
                AzmcpJsonContext.Default.VirtualMachineBaseline)
        };
        virtualMachineExecutor.ReadBaselineAsync(
                VirtualMachineResourceId,
                operation.OperationId,
                Arg.Any<CancellationToken>())
            .Returns(baseline);
        virtualMachineExecutor.IsIsolatedAsync(
                Arg.Any<VirtualMachineBaseline>(),
                Arg.Any<CancellationToken>())
            .Returns(false, true);

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await virtualMachineExecutor.Received(1).ApplyIsolationAsync(
            Arg.Is<VirtualMachineBaseline>(actual =>
                actual.ResourceId == VirtualMachineResourceId
                && actual.NetworkInterfaces.Single().ETag == "\"nic-etag\""),
            Arg.Any<CancellationToken>());
        await repository.Received(1).CompleteAsync(
            operation.OperationId,
            LeaseOwner,
            IsolationOperationStatus.Isolated,
            Arg.Is<string>(message => message.Contains("all 1 NIC", StringComparison.Ordinal)),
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
    public async Task ArmRetryAfterOverridesLocalRetryDelay()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        var requestedAt = DateTimeOffset.UtcNow;
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(429, "read", TimeSpan.FromSeconds(90)));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).RequeueAsync(
            operation.OperationId,
            LeaseOwner,
            Arg.Is<DateTimeOffset>(time => time >= requestedAt.AddSeconds(90)),
            "ARM HTTP 429",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PatchErrorWithDisabledReadbackCompletesAsIsolated()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline("Disabled"));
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
            Arg.Is<string>(message => message.Contains("readback", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PatchErrorWithUnchangedBaselineIsRequeued()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline());
        executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"baseline-etag\"",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArmRequestException(500, "patch"));

        await processor.ProcessAsync(operation, TestContext.Current.CancellationToken);

        await repository.Received(1).RequeueAsync(
            operation.OperationId,
            LeaseOwner,
            Arg.Any<DateTimeOffset>(),
            "ARM HTTP 500",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EtagConflictRequiresManualReconciliation()
    {
        var (processor, repository, executor) = CreateProcessor();
        var operation = Operation();
        executor.ReadBaselineAsync(ResourceId, Arg.Any<CancellationToken>())
            .Returns(Baseline(), Baseline());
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
            Arg.Is<string>(message => message.Contains("concurrency", StringComparison.OrdinalIgnoreCase)),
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
        IVirtualMachineIsolationExecutor? virtualMachineExecutor = null)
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
        virtualMachineExecutor ??= Substitute.For<IVirtualMachineIsolationExecutor>();
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            protectedResourceIds ?? ["/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"],
            WorkerMaxAttempts: 3);
        return (
            new IsolationOperationProcessor(
                settings,
                repository,
                executor,
                virtualMachineExecutor,
                NullLogger<IsolationOperationProcessor>.Instance),
            repository,
            executor);
    }

    private static IsolationOperation Operation() => new(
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
        new string('a', 64),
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
        hash,
        false);
}
