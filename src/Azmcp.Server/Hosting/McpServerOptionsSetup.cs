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
            "Manages approved Azure isolation operations through isolate_web_or_function_app and isolate_virtual_machine. Both tools support preview, approval/queue, status, cancellation, and caller-scoped task query by IP address, hostname, or resource ID, and share the same backend operation service and worker. Use the tool matching the target resource type. Review and bind the preview digest. Confirm with user elicitation when supported or exact explicit confirmation. Cancel only unexpired pending or queued tasks, use status for the PostgreSQL worker result, and never retry an unknown write or execute restore automatically.";
        options.Handlers = new()
        {
            ListToolsHandler = commandRouter.ListToolsAsync,
            CallToolHandler = commandRouter.CallToolAsync
        };
    }
}
