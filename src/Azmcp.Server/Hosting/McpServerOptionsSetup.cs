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
            "Manages approved Azure control operations. isolate supports preview, approval/queue, and status. Review and bind the preview digest. Confirm with user elicitation when supported or exact explicit confirmation; then use status for the PostgreSQL worker result. Never retry an unknown write or execute restore automatically.";
        options.Handlers = new()
        {
            ListToolsHandler = commandRouter.ListToolsAsync,
            CallToolHandler = commandRouter.CallToolAsync
        };
    }
}
