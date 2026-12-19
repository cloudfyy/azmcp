using System.Text.Json;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class ResourceGroupLiveTests()
{
    public static bool LiveTestsEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("AZMCP_RUN_LIVE_TESTS"), "true", StringComparison.Ordinal);

    [Fact(Skip = "Live Azure writes require explicit approval and AZMCP_RUN_LIVE_TESTS=true.", SkipUnless = nameof(LiveTestsEnabled))]
    [Trait("TestType", "Live")]
    public async Task CreatesGroupAndRepeatedCallDoesNotUpdateIt()
    {
        var path = Environment.GetEnvironmentVariable("AZMCP_LIVE_SETTINGS")
            ?? throw new InvalidOperationException("Set AZMCP_LIVE_SETTINGS to an explicit testsettings.local.json path.");
        using var document = JsonDocument.Parse(
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        var options = ResourceGroupCreateOptions.Parse(document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone()));
        using var host = ServerHost.CreateStdioHost(new("stdio", null, false));
        var service = host.Services.GetRequiredService<IResourceGroupService>();

        var created = await service.CreateAsync(options, TestContext.Current.CancellationToken);
        var repeated = await service.CreateAsync(options, TestContext.Current.CancellationToken);

        Assert.Equal(options.ResourceGroup, created.Name);
        Assert.Equal(created.Id, repeated.Id);
        Assert.False(repeated.Created);
    }
}
