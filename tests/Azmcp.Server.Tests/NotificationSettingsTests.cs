using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class NotificationSettingsTests
{
    [Fact]
    public void EmptyRecipientsDisableNotificationEvenWhenFlagIsTrue()
    {
        var values = BaseIsolation();
        values["Isolation:Notification:Enabled"] = "true";

        var settings = IsolationSettings.Load(Configuration(values));

        Assert.NotNull(settings.Notification);
        Assert.False(settings.Notification.IsActive);
        Assert.Empty(settings.Notification.RecipientAddresses);
    }

    [Fact]
    public void ConfiguredRecipientsRequireValidSenderAndAddresses()
    {
        var values = BaseIsolation();
        values["Isolation:Notification:Enabled"] = "true";
        values["Isolation:Notification:RecipientAddresses:0"] = "soc@example.cn";

        var error = Assert.Throws<ToolInputException>(
            () => IsolationSettings.Load(Configuration(values)));

        Assert.Contains("sender", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActiveNotificationAcceptsUsersAndMailEnabledGroupAddresses()
    {
        var values = ActiveNotification();

        var settings = IsolationSettings.Load(Configuration(values));

        Assert.True(settings.Notification?.IsActive);
        Assert.Equal(
            ["soc@example.cn", "incident-group@example.cn"],
            settings.Notification!.RecipientAddresses);
        Assert.Contains(IsolationOperationStatus.Isolated, settings.Notification.TerminalStatuses);
    }

    [Fact]
    public void InvalidRecipientAddressFailsOnlyWhenNotificationIsActive()
    {
        var values = ActiveNotification();
        values["Isolation:Notification:RecipientAddresses:0"] = "not-an-address";

        Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(values)));

        values["Isolation:Notification:Enabled"] = "false";
        var disabled = IsolationSettings.Load(Configuration(values));
        Assert.False(disabled.Notification!.IsActive);
    }

    [Fact]
    public void InvalidRetryBoundsAreRejected()
    {
        var values = ActiveNotification();
        values["Isolation:Notification:WorkerRetryBaseSeconds"] = "600";
        values["Isolation:Notification:WorkerRetryMaxSeconds"] = "60";

        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(values)));

        Assert.Contains("must not exceed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DedicatedMailIdentityMustBeUuid()
    {
        var values = ActiveNotification();
        values["Isolation:Notification:ManagedIdentityClientId"] = "not-a-guid";

        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(values)));

        Assert.Contains("identity client ID", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string?> ActiveNotification()
    {
        var values = BaseIsolation();
        values["Isolation:Notification:Enabled"] = "true";
        values["Isolation:Notification:SenderUserId"] = "isolation-mailer@example.cn";
        values["Isolation:Notification:RecipientAddresses:0"] = "soc@example.cn";
        values["Isolation:Notification:RecipientAddresses:1"] = "incident-group@example.cn";
        return values;
    }

    private static Dictionary<string, string?> BaseIsolation() => new()
    {
        ["Isolation:Enabled"] = "true",
        ["Isolation:PostgresHost"] = "postgres.example.test",
        ["Isolation:PostgresUsername"] = "control-principal",
        ["Isolation:ProtectedResourceIds:0"] =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Automation/automationAccounts/aa-scanner",
        ["Isolation:ProtectedResourceIds:1"] =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.DBforPostgreSQL/flexibleServers/psql-inventory",
        ["Isolation:ProtectedResourceIds:2"] =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control",
        ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity"
    };

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
