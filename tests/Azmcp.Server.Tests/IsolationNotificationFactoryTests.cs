using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azmcp.Server.Services.Notifications;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolationNotificationFactoryTests
{
    [Fact]
    public void EmptyRecipientsSkipNotificationCreation()
    {
        var factory = CreateFactory(enabled: true, recipients: []);

        var notification = factory.TryCreate(
            Guid.NewGuid(),
            IsolationOperationStatus.Isolated,
            "20.10.20.30",
            "INC-42",
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Web/sites/app-test",
            "Enabled",
            "ARM verified Disabled.",
            DateTimeOffset.UtcNow,
            ["Restore after approval."]);

        Assert.Null(notification);
    }

    [Fact]
    public void NotificationIncludesResourceActionAndManualRecoverySteps()
    {
        var factory = CreateFactory(
            enabled: true,
            recipients: ["soc@example.cn", "incident-group@example.cn"]);
        var operationId = Guid.NewGuid();
        var resourceId =
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Web/sites/app-test";

        var notification = factory.TryCreate(
            operationId,
            IsolationOperationStatus.ManualRequired,
            "20.10.20.30",
            "INC-42",
            resourceId,
            "Enabled",
            "ARM readback was unavailable.",
            DateTimeOffset.UtcNow,
            ["Restore with a separately approved az rest command.", "Verify ingress."]);

        Assert.NotNull(notification);
        Assert.Equal(IsolationNotificationStatus.Pending, notification.Status);
        Assert.Equal(operationId, notification.OperationId);
        Assert.Contains(resourceId, notification.Body, StringComparison.Ordinal);
        Assert.Contains("publicNetworkAccess=Enabled", notification.Body, StringComparison.Ordinal);
        Assert.Contains("1. Restore with a separately approved", notification.Body, StringComparison.Ordinal);
        Assert.Contains("2. Verify ingress.", notification.Body, StringComparison.Ordinal);
        Assert.Equal(2, notification.RecipientAddresses.Length);
    }

    [Fact]
    public void UnconfiguredStatusIsSkipped()
    {
        var factory = CreateFactory(
            enabled: true,
            recipients: ["soc@example.cn"],
            statuses: [IsolationOperationStatus.Isolated]);

        var notification = factory.TryCreate(
            Guid.NewGuid(),
            IsolationOperationStatus.Failed,
            "20.10.20.30",
            "INC-42",
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Web/sites/app-test",
            "Enabled",
            "Failed.",
            DateTimeOffset.UtcNow,
            ["Reconcile."]);

        Assert.Null(notification);
    }

    [Fact]
    public void VirtualMachineNotificationDescribesNicNsgAction()
    {
        var factory = CreateFactory(enabled: true, recipients: ["soc@example.cn"]);

        var notification = factory.TryCreate(
            Guid.NewGuid(),
            IsolationOperationStatus.Isolated,
            "vm-test",
            "INC-42",
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Compute/virtualMachines/vm-test",
            "NotApplicable",
            "ARM verified deny-all NSGs on every NIC.",
            DateTimeOffset.UtcNow,
            ["Restore the previous NSG association."]);

        Assert.NotNull(notification);
        Assert.Contains("deny-all inbound and outbound NSGs", notification.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("publicNetworkAccess=NotApplicable", notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void VirtualMachineInboundNotificationDoesNotClaimOutboundDenial()
    {
        var factory = CreateFactory(enabled: true, recipients: ["soc@example.cn"]);

        var notification = factory.TryCreate(
            Guid.NewGuid(),
            IsolationOperationStatus.Isolated,
            "vm-test",
            "INC-42",
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Compute/virtualMachines/vm-test",
            "NotApplicable",
            "ARM verified inbound isolation.",
            DateTimeOffset.UtcNow,
            ["Restore the previous NSG association."],
            VirtualMachineIsolationDirection.Inbound);

        Assert.NotNull(notification);
        Assert.Contains("deny-all inbound NSGs", notification.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("outbound", notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void VirtualMachineOutboundNotificationDoesNotClaimInboundDenial()
    {
        var factory = CreateFactory(enabled: true, recipients: ["soc@example.cn"]);

        var notification = factory.TryCreate(
            Guid.NewGuid(),
            IsolationOperationStatus.Isolated,
            "vm-test",
            "INC-42",
            "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Compute/virtualMachines/vm-test",
            "NotApplicable",
            "ARM verified outbound isolation.",
            DateTimeOffset.UtcNow,
            ["Restore the previous NSG association."],
            VirtualMachineIsolationDirection.Outbound);

        Assert.NotNull(notification);
        Assert.Contains("deny-all outbound NSGs", notification.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("inbound", notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void GatewayNotificationNamesDedicatedSubnetNsgScope()
    {
        var factory = CreateFactory(enabled: true, recipients: ["soc@example.cn"]);
        var notification = factory.TryCreate(Guid.NewGuid(), IsolationOperationStatus.Isolated,
            "203.0.113.10", "INC-42", "/subscriptions/test/resourceGroups/lab/providers/Microsoft.Network/applicationGateways/gw",
            "OriginalNsg", "ARM verified the subnet NSG association.", DateTimeOffset.UtcNow,
            ["Restore the original subnet NSG association."],
            targetResourceType: IsolationTargetType.ApplicationGateway);

        Assert.NotNull(notification);
        Assert.Contains("inbound deny-all NSG", notification.Body, StringComparison.Ordinal);
        Assert.Contains("dedicated subnet", notification.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("publicNetworkAccess", notification.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("WAF policy", notification.Body, StringComparison.Ordinal);
    }

    private static IsolationNotificationFactory CreateFactory(
        bool enabled,
        string[] recipients,
        string[]? statuses = null)
    {
        var notification = new NotificationSettings(
            enabled,
            string.Empty,
            "sender@example.cn",
            recipients,
            "[Emergency Isolation]",
            statuses ??
            [
                IsolationOperationStatus.Isolated,
                IsolationOperationStatus.Failed,
                IsolationOperationStatus.ManualRequired
            ],
            false,
            5,
            120,
            5,
            10,
            60);
        return new IsolationNotificationFactory(
            new IsolationSettings(
                true,
                "postgres.example.test",
                "inventory",
                "control-principal",
                "2024-04-01",
                TimeSpan.FromHours(1),
                TimeSpan.FromMinutes(10),
                [],
                Notification: notification));
    }
}
