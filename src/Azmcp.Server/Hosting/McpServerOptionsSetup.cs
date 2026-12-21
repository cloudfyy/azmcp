using Azmcp.Server.Commands;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Hosting;

public sealed class McpServerOptionsSetup(McpToolRouter commandRouter) : IConfigureOptions<McpServerOptions>
{
    public void Configure(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = "azmcp-resource-quarantine", Version = "0.1.0" };
        options.ServerInstructions =
            "Manages approved Azure control operations. Use tools/list to discover enabled tools. isolate is a two-stage preview and confirmation workflow; never call confirm without reviewing and binding the preview digest.";
        options.Handlers = new()
        {
            ListToolsHandler = commandRouter.ListToolsAsync,
            CallToolHandler = commandRouter.CallToolAsync
        };
    }
}
