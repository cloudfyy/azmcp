using Azmcp.Server.Commands;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Hosting;

public sealed class McpServerOptionsSetup(McpToolRouter commandRouter) : IConfigureOptions<McpServerOptions>
{
    internal const string Instructions =
        "Manages approved Azure isolation operations. Call tools/list and use the tool matching the target resource type. Application Gateway isolation, when enabled, blocks new inbound connections to the whole Standard_v2 or WAF_v2 gateway by conditionally attaching an operation-specific NSG to its dedicated gateway subnet; use the exact gateway resource ID. Review the change preview and approval digest, then confirm with user elicitation or exact explicit confirmation. Cancel only unexpired pending or queued tasks, use status for the PostgreSQL worker result, and never retry an unknown write or restore automatically.";

    public void Configure(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = "azmcp-resource-quarantine", Version = "0.1.0" };
        options.ServerInstructions = Instructions;
        options.Handlers = new()
        {
            ListToolsHandler = commandRouter.ListToolsAsync,
            CallToolHandler = commandRouter.CallToolAsync
        };
    }
}
