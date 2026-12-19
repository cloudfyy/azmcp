using Azmcp.Server.Commands;
using Azmcp.Server.Hosting;
using ModelContextProtocol.Client;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class StdioProtocolTests()
{
    [Fact]
    public async Task IndependentProcessSupportsInitializeAndToolDiscovery()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var server = Environment.GetEnvironmentVariable("AZMCP_TEST_SERVER_PATH")
            ?? typeof(ServerHost).Assembly.Location;
        var managed = server.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = managed ? "dotnet" : server,
            Arguments = managed ? [server, "--transport", "stdio"] : ["--transport", "stdio"]
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);

        Assert.Equal(ResourceGroupCreateCommand.ToolName, Assert.Single(tools).Name);
    }
}
