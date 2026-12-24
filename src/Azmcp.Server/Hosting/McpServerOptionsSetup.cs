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
            "Manages approved Azure isolation operations. Call tools/list and use the tool matching the target resource type. Application Gateway hostname isolation, when enabled, affects only exact HTTP(S) Host matching on approved WAF v2 policies; an IP or gateway ID never authorizes a gateway-wide block. Review the preview digest and confirm with user elicitation or exact explicit confirmation. Cancel only unexpired pending or queued tasks, use status for the PostgreSQL worker result, and never retry an unknown write or restore automatically.";
        options.Handlers = new()
        {
            ListToolsHandler = commandRouter.ListToolsAsync,
            CallToolHandler = commandRouter.CallToolAsync
        };
    }
}
