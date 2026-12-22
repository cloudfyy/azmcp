using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolationSettingsTests
{
    private const string ControlAppResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control";
    private const string AutomationResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Automation/automationAccounts/aa-scanner";
    private const string PostgresResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.DBforPostgreSQL/flexibleServers/psql-inventory";

    [Fact]
    public void DisabledIsolationDoesNotBreakExistingOBOConfiguration()
    {
        var settings = IsolationSettings.Load(Configuration(new()
        {
            ["Isolation:Enabled"] = "false",
            ["AzureAuth:Strategy"] = "OnBehalfOf"
        }));

        Assert.False(settings.Enabled);
    }

    [Fact]
    public void EnabledIsolationRequiresHostingIdentity()
    {
        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(Enabled("OnBehalfOf"))));

        Assert.Contains("HostingEnvironmentIdentity", error.Message);
    }

    [Fact]
    public void EnabledIsolationRequiresProtectedControlResources()
    {
        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(Enabled("HostingEnvironmentIdentity", false))));

        Assert.Contains("protected", error.Message);
    }

    [Fact]
    public void EnabledIsolationLoadsIndexedProtectedResources()
    {
        var settings = IsolationSettings.Load(Configuration(Enabled("HostingEnvironmentIdentity")));

        Assert.True(settings.Enabled);
        Assert.Equal(3, settings.ProtectedResourceIds.Length);
        Assert.True(settings.IsProtectedResource(ControlAppResourceId.ToUpperInvariant()));
        Assert.True(settings.IsProtectedResource(AutomationResourceId));
        Assert.True(settings.IsProtectedResource(PostgresResourceId));
    }

    [Fact]
    public void EnabledIsolationRejectsIncompleteProtectedResourceSet()
    {
        var values = Enabled("HostingEnvironmentIdentity");
        values.Remove("Isolation:ProtectedResourceIds:1");

        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(values)));

        Assert.Contains("Automation Account, PostgreSQL Flexible Server, and control App Service", error.Message);
    }

    [Fact]
    public void WorkerDefaultsAndRetryBoundsAreValidated()
    {
        var settings = IsolationSettings.Load(Configuration(Enabled("HostingEnvironmentIdentity")));

        Assert.True(settings.WorkerEnabled);
        Assert.Equal(3, settings.WorkerMaxAttempts);
        Assert.True(settings.WorkerRetryBaseSeconds <= settings.WorkerRetryMaxSeconds);

        var values = Enabled("HostingEnvironmentIdentity");
        values["Isolation:WorkerRetryBaseSeconds"] = "60";
        values["Isolation:WorkerRetryMaxSeconds"] = "5";
        var error = Assert.Throws<ToolInputException>(() => IsolationSettings.Load(Configuration(values)));
        Assert.Contains("must not exceed", error.Message);
    }

    [Fact]
    public void InvalidConcurrencyModeIsRejected()
    {
        var values = Enabled("HostingEnvironmentIdentity");
        values["Isolation:ConcurrencyMode"] = "force";

        var error = Assert.Throws<ToolInputException>(() =>
            IsolationSettings.Load(Configuration(values)));

        Assert.Contains("ConcurrencyMode", error.Message, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> Enabled(
        string strategy,
        bool includeTarget = true)
    {
        var values = new Dictionary<string, string?>
        {
            ["Isolation:Enabled"] = "true",
            ["Isolation:PostgresHost"] = "postgres.example.test",
            ["Isolation:PostgresUsername"] = "control-principal",
            ["Isolation:ProtectedResourceIds"] = null,
            ["AzureAuth:Strategy"] = strategy
        };
        if (includeTarget)
        {
            values["Isolation:ProtectedResourceIds:0"] = AutomationResourceId;
            values["Isolation:ProtectedResourceIds:1"] = PostgresResourceId;
            values["Isolation:ProtectedResourceIds:2"] = ControlAppResourceId;
        }

        return values;
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
