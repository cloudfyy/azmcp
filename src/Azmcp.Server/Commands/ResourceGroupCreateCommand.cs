using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Schema;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure;
using Azure.Identity;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Commands;

public sealed class ResourceGroupCreateCommand(
    IResourceGroupService service,
    ServerOptions options,
    ILogger<ResourceGroupCreateCommand> logger)
{
    public const string ToolName = "resourcegroup_create";

    public ValueTask<ListToolsResult> ListToolsAsync(
        RequestContext<ListToolsRequestParams> request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ListToolsResult
        {
            Tools = options.ReadOnly ? [] : [CreateToolDefinition()]
        });
    }

    public ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken) =>
        new(ExecuteAsync(request.Params, cancellationToken));

    public async Task<CallToolResult> ExecuteAsync(
        CallToolRequestParams? request,
        CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid().ToString("N");
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation("Tool {ToolName} started. OperationId={OperationId}", ToolName, operationId);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request?.Name != ToolName)
            {
                throw new ToolInputException("Unknown tool. Call tools/list to discover available tools.", 404);
            }

            if (options.ReadOnly)
            {
                throw new ToolInputException("Resource group creation is unavailable in read-only mode.", 403);
            }

            var arguments = ResourceGroupCreateOptions.Parse(request.Arguments);
            var result = await service.CreateAsync(arguments, cancellationToken);
            var content = JsonSerializer.SerializeToElement(result, AzmcpJsonContext.Default.ResourceGroupCreateResult);
            logger.LogInformation(
                "Tool {ToolName} succeeded. OperationId={OperationId} DurationMs={DurationMs} Created={Created}",
                ToolName, operationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds, result.Created);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = content.GetRawText() }],
                StructuredContent = content,
                IsError = false
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "Tool {ToolName} cancelled. OperationId={OperationId} DurationMs={DurationMs}",
                ToolName, operationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        catch (Exception exception)
        {
            var error = MapException(exception);
            var level = error.Status < 500 ? LogLevel.Warning : LogLevel.Error;
            logger.Log(level,
                "Tool {ToolName} failed. OperationId={OperationId} DurationMs={DurationMs} Status={Status} AzureStatus={AzureStatus} ExceptionType={ExceptionType}",
                ToolName, operationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds, error.Status,
                (exception as RequestFailedException)?.Status, exception.GetType().Name);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, AzmcpJsonContext.Default.ToolErrorResult) }],
                IsError = true
            };
        }
    }

    public static Tool CreateToolDefinition() => new()
    {
        Name = ToolName,
        Description = """
            Creates an Azure resource group using an explicit subscription ID or exact display name,
            resourceGroup name, and location such as eastus. Returns its id, name, location, and created flag.
            An existing group in the same location is returned without an update; a different location is an error.
            Requires Microsoft.Resources/subscriptions/resourceGroups/read and write permissions.
            Does not create resources inside the group or delete anything.
            """,
        Annotations = new ToolAnnotations
        {
            Title = "Create Azure Resource Group",
            ReadOnlyHint = false,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false
        },
        InputSchema = JsonSerializer.Deserialize(
            """
            {
              "type": "object",
              "properties": {
                "subscription": {
                  "type": "string",
                  "description": "Azure subscription ID or exact subscription display name.",
                  "minLength": 1,
                  "maxLength": 256
                },
                "resourceGroup": {
                  "type": "string",
                  "description": "Resource group name; 1-90 letters, digits, underscores, hyphens, periods, or parentheses, without a trailing period.",
                  "minLength": 1,
                  "maxLength": 90
                },
                "location": {
                  "type": "string",
                  "description": "Azure region name, for example eastus or westeurope.",
                  "pattern": "^[A-Za-z0-9]{1,64}$"
                }
              },
              "required": ["subscription", "resourceGroup", "location"],
              "additionalProperties": false
            }
            """,
            AzmcpJsonContext.Default.JsonElement),
        OutputSchema = JsonSerializer.SerializeToElement(
            AzmcpJsonContext.Default.ResourceGroupCreateResult.GetJsonSchemaAsNode(),
            AzmcpJsonContext.Default.JsonNode)
    };

    private static ToolErrorResult MapException(Exception exception) =>
        exception switch
        {
            ToolInputException input => new ToolErrorResult(input.Status, input.Message),
            UnauthorizedAccessException => new(403, "OBO requires an authenticated delegated user in the configured tenant."),
            CredentialUnavailableException => new(401, "No Azure credential is available. Sign in with Azure CLI or configure the hosting identity."),
            AuthenticationFailedException => new(401, "Azure authentication failed. Check the configured identity and its consent."),
            RequestFailedException { Status: 400 } => new(400, "Azure rejected the input. Verify the resource group name and region for this subscription."),
            RequestFailedException { Status: 401 } => new(401, "Azure rejected the credential. Sign in again or check the hosting identity."),
            RequestFailedException { Status: 403 } => new(403, "Access denied. Grant the identity resource group read/write access on the subscription."),
            RequestFailedException { Status: 404 } => new(404, "The Azure subscription or resource could not be found."),
            RequestFailedException { Status: 409 } => new(409, "Azure reported a resource group conflict. Verify its existing location and state."),
            RequestFailedException { Status: 429 } => new(429, "Azure throttled the request. Wait before retrying."),
            RequestFailedException => new(502, "Azure could not complete the request. Check service availability and retry."),
            _ => new(500, "Resource group creation failed. Check the server logs and Azure permissions.")
        };
}
