using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azmcp.Server.Services.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class NotificationOperationProcessorTests
{
    private const string LeaseOwner = "notification-worker";

    [Fact]
    public async Task GraphAcceptanceMarksNotificationAccepted()
    {
        var (processor, repository, sender) = CreateProcessor();
        var notification = Notification();

        await processor.ProcessAsync(notification, TestContext.Current.CancellationToken);

        await sender.Received(1).SendAsync(
            notification,
            false,
            Arg.Any<CancellationToken>());
        await repository.Received(1).MarkAcceptedAsync(
            notification.NotificationId,
            LeaseOwner,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransientGraphFailureIsRequeued()
    {
        var (processor, repository, sender) = CreateProcessor();
        var notification = Notification();
        sender.SendAsync(
                notification,
                false,
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new GraphMailRequestException(429));

        await processor.ProcessAsync(notification, TestContext.Current.CancellationToken);

        await repository.Received(1).RequeueAsync(
            notification.NotificationId,
            LeaseOwner,
            Arg.Is<DateTimeOffset>(time => time > DateTimeOffset.UtcNow),
            "Graph HTTP 429",
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .MarkFailedAsync(Guid.Empty, null!, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PermanentGraphFailureDoesNotRetry()
    {
        var (processor, repository, sender) = CreateProcessor();
        var notification = Notification();
        sender.SendAsync(
                notification,
                false,
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new GraphMailRequestException(403));

        await processor.ProcessAsync(notification, TestContext.Current.CancellationToken);

        await repository.Received(1).MarkFailedAsync(
            notification.NotificationId,
            LeaseOwner,
            "Graph HTTP 403",
            Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .RequeueAsync(Guid.Empty, null!, default, null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MaxAttemptsFailsWithoutAnotherGraphCall()
    {
        var (processor, repository, sender) = CreateProcessor();
        var notification = Notification() with { AttemptCount = 6 };

        await processor.ProcessAsync(notification, TestContext.Current.CancellationToken);

        await repository.Received(1).MarkFailedAsync(
            notification.NotificationId,
            LeaseOwner,
            Arg.Is<string>(message => message.Contains("Maximum", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await sender.DidNotReceiveWithAnyArgs()
            .SendAsync(null!, false, TestContext.Current.CancellationToken);
    }

    private static (
        NotificationOperationProcessor Processor,
        IIsolationNotificationRepository Repository,
        IGraphMailSender Sender) CreateProcessor()
    {
        var repository = Substitute.For<IIsolationNotificationRepository>();
        repository.MarkAcceptedAsync(
                Arg.Any<Guid>(),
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
        repository.MarkFailedAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        var sender = Substitute.For<IGraphMailSender>();
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            [],
            Notification: new NotificationSettings(
                true,
                string.Empty,
                "sender@example.cn",
                ["soc@example.cn"],
                "[Emergency Isolation]",
                [IsolationOperationStatus.Isolated],
                false,
                5,
                120,
                5,
                10,
                60));
        return (
            new NotificationOperationProcessor(
                settings,
                repository,
                sender,
                NullLogger<NotificationOperationProcessor>.Instance),
            repository,
            sender);
    }

    private static IsolationNotification Notification() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        IsolationOperationStatus.Isolated,
        "sender@example.cn",
        ["soc@example.cn"],
        "[Emergency Isolation] Isolated: INC-42",
        "Operation completed.",
        IsolationNotificationStatus.Sending,
        1,
        DateTimeOffset.UtcNow,
        null,
        LeaseOwner,
        DateTimeOffset.UtcNow.AddMinutes(1));
}
