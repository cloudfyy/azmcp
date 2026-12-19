using Azmcp.Server.Commands;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Hosting;

public sealed class McpServerOptionsSetup(ResourceGroupCreateCommand command) : IConfigureOptions<McpServerOptions>
{
    public void Configure(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = "azmcp-resource-quarantine", Version = "0.1.0" };
        options.ServerInstructions =
            "Creates Azure resource groups. This is a write operation: review the explicit subscription, resource group, and location before calling.";
        options.Handlers = new()
        {
            ListToolsHandler = command.ListToolsAsync,
            CallToolHandler = command.CallToolAsync
        };
    }
}
