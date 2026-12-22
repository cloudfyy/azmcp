using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolationWorkerTests
{
    [Fact]
    public async Task WorkerExpiresPendingPreviewsBeforeClaimingWork()
    {
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = Substitute.For<IIsolationRepository>();
        repository.ExpirePendingPreviewsAsync(Arg.Any<CancellationToken>())
            .Returns(2);
        repository.ClaimNextAsync(
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                claimed.TrySetResult();
                return Task.FromResult<IsolationOperation?>(null);
            });
        var processor = Substitute.For<IIsolationOperationProcessor>();
        var worker = new IsolationWorker(
            Settings(),
            repository,
            processor,
            NullLogger<IsolationWorker>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await claimed.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            repository.ExpirePendingPreviewsAsync(Arg.Any<CancellationToken>());
            repository.ClaimNextAsync(
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>());
        });
        await processor.DidNotReceiveWithAnyArgs()
            .ProcessAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WorkerDoesNotClaimWorkWhenExpirationCleanupFails()
    {
        var cleanupAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = Substitute.For<IIsolationRepository>();
        repository.ExpirePendingPreviewsAsync(Arg.Any<CancellationToken>())
            .Returns<Task<int>>(_ =>
            {
                cleanupAttempted.TrySetResult();
                return Task.FromException<int>(
                    new InvalidOperationException("database unavailable"));
            });
        var worker = new IsolationWorker(
            Settings(),
            repository,
            Substitute.For<IIsolationOperationProcessor>(),
            NullLogger<IsolationWorker>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await cleanupAttempted.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        await repository.DidNotReceiveWithAnyArgs()
            .ClaimNextAsync(null!, default, TestContext.Current.CancellationToken);
    }

    private static IsolationSettings Settings() =>
        new(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            ["/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"],
            WorkerPollIntervalSeconds: 1);
}
