using System.Text.Json;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azmcp.Server.Authentication;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Commands;

public sealed class McpToolRouter(
    IsolateCommand isolateCommand,
    IIsolationCallerContext isolationCallerContext,
    IsolationSettings isolationSettings,
    ServerOptions options)
{
    public ValueTask<ListToolsResult> ListToolsAsync(
        RequestContext<ListToolsRequestParams> request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tools = new List<Tool>();
        if (!options.ReadOnly
            && isolationSettings.Enabled
            && isolationCallerContext.HasIsolationPermission())
        {
            tools.Add(IsolateCommand.CreateToolDefinition(IsolationTargetType.AppService));
            tools.Add(IsolateCommand.CreateToolDefinition(IsolationTargetType.VirtualMachine));
            if (isolationSettings.GatewayIsolationEnabled)
            {
                tools.Add(IsolateCommand.CreateToolDefinition(IsolationTargetType.ApplicationGateway));
            }
        }

        return ValueTask.FromResult(new ListToolsResult { Tools = tools });
    }

    public ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var toolName = request.Params?.Name;
        return toolName switch
        {
            IsolateCommand.AppServiceToolName
                or IsolateCommand.VirtualMachineToolName
                or IsolateCommand.GatewayToolName
                or IsolateCommand.LegacyAppServiceToolName =>
                isolateCommand.CallToolAsync(request, cancellationToken),
            _ => ValueTask.FromResult(new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(
                            new ToolErrorResult(404, "Unknown tool. Call tools/list to discover available tools."),
                            AzmcpJsonContext.Default.ToolErrorResult)
                    }
                ],
                IsError = true
            })
        };
    }
}
