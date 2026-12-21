using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Schema;
using Azmcp.Server.Authentication;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure;
using Azure.Identity;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;

namespace Azmcp.Server.Commands;

public sealed class IsolateCommand(
    IIsolationService service,
    IIsolationCallerContext callerContext,
    IsolationSettings settings,
    ServerOptions options,
    ILogger<IsolateCommand> logger)
{
    public const string ToolName = "isolate";

    public ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken) =>
        new(ExecuteAsync(request.Params, cancellationToken));

    public async Task<CallToolResult> ExecuteAsync(
        CallToolRequestParams? request,
        CancellationToken cancellationToken)
    {
        var invocationId = Guid.NewGuid();
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation("Tool {ToolName} started. InvocationId={InvocationId}", ToolName, invocationId);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request?.Name != ToolName)
            {
                throw new ToolInputException("Unknown tool. Call tools/list to discover available tools.", 404);
            }

            if (options.ReadOnly)
            {
                throw new ToolInputException("isolate is unavailable in read-only mode.", 403);
            }

            if (options.Transport != "http" || !settings.Enabled)
            {
                throw new ToolInputException("isolate is available only on an enabled HTTP server.", 503);
            }

            var arguments = IsolateOptions.Parse(request.Arguments);
            var actorId = callerContext.GetRequiredCallerId();
            var result = await service.ExecuteAsync(arguments, actorId, cancellationToken);
            var content = JsonSerializer.SerializeToElement(
                result,
                AzmcpJsonContext.Default.IsolateResult);
            logger.LogInformation(
                "Tool {ToolName} succeeded. InvocationId={InvocationId} DurationMs={DurationMs} Action={Action} Status={Status}",
                ToolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                result.Action, result.Status);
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
                "Tool {ToolName} cancelled. InvocationId={InvocationId} DurationMs={DurationMs}",
                ToolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        catch (Exception exception)
        {
            var error = MapException(exception);
            var level = error.Status < 500 ? LogLevel.Warning : LogLevel.Error;
            logger.Log(level,
                "Tool {ToolName} failed. InvocationId={InvocationId} DurationMs={DurationMs} Status={Status} ExceptionType={ExceptionType}",
                ToolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                error.Status, exception.GetType().Name);
            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(error, AzmcpJsonContext.Default.ToolErrorResult)
                    }
                ],
                IsError = true
            };
        }
    }

    public static Tool CreateToolDefinition() => new()
    {
        Name = ToolName,
        Description = """
            Previews or confirms isolation of an inventory-confirmed Azure App Service target.
            A preview performs no Azure writes, records an audit preview in PostgreSQL, checks the
            latest complete inventory generation, and returns candidates plus a short-lived plan
            digest and manual restore instructions.
            Confirm requires the exact operation ID, plan digest, and confirmation text returned by
            preview. The service rechecks the fresh ARM baseline before setting only
            properties.publicNetworkAccess to Disabled, then verifies it with ARM readback.
            It never executes rollback. Drift, ambiguity, stale evidence, or an unknown result requires
            reconciliation of the original operation instead of a retry.
            """,
        Annotations = new ToolAnnotations
        {
            Title = "Preview or Confirm Azure App Service Isolation",
            ReadOnlyHint = false,
            DestructiveHint = true,
            IdempotentHint = false,
            OpenWorldHint = true
        },
        InputSchema = JsonSerializer.Deserialize(
            """
            {
              "type": "object",
              "oneOf": [
                {
                  "type": "object",
                  "properties": {
                    "action": { "const": "preview" },
                    "target": {
                      "type": "string",
                      "description": "Public IP address or DNS hostname to resolve.",
                      "minLength": 1,
                      "maxLength": 253
                    },
                    "hostname": {
                      "type": "string",
                      "description": "Optional normalized hostname that provides additional incident context."
                    },
                    "port": {
                      "type": "integer",
                      "description": "Optional ingress port recorded for the incident.",
                      "minimum": 1,
                      "maximum": 65535
                    },
                    "path": {
                      "type": "string",
                      "description": "Optional HTTP path beginning with slash, recorded for evidence.",
                      "maxLength": 2048
                    },
                    "ticket": {
                      "type": "string",
                      "description": "Incident or change ticket that authorizes this preview.",
                      "minLength": 1,
                      "maxLength": 128
                    },
                    "selectedResourceId": {
                      "type": "string",
                      "description": "Exact App Service site resource ID selected from the returned candidates."
                    }
                  },
                  "required": ["action", "target", "ticket"],
                  "additionalProperties": false
                },
                {
                  "type": "object",
                  "properties": {
                    "action": { "const": "confirm" },
                    "operationId": {
                      "type": "string",
                      "format": "uuid",
                      "description": "Operation ID returned by preview."
                    },
                    "planDigest": {
                      "type": "string",
                      "description": "SHA-256 plan digest returned by preview.",
                      "minLength": 64,
                      "maxLength": 64
                    },
                    "confirmation": {
                      "type": "string",
                      "description": "Exact APPROVE text returned by preview."
                    }
                  },
                  "required": ["action", "operationId", "planDigest", "confirmation"],
                  "additionalProperties": false
                }
              ]
            }
            """,
            AzmcpJsonContext.Default.JsonElement),
        OutputSchema = JsonSerializer.SerializeToElement(
            AzmcpJsonContext.Default.IsolateResult.GetJsonSchemaAsNode(),
            AzmcpJsonContext.Default.JsonNode)
    };

    private static ToolErrorResult MapException(Exception exception) =>
        exception switch
        {
            ToolInputException input => new(input.Status, input.Message),
            IsolationWriteException write => new(write.Status, write.Message),
            ArmRequestException arm => new(
                arm.Status switch
                {
                    401 => 401,
                    403 => 403,
                    404 => 404,
                    409 or 412 => 409,
                    429 => 429,
                    >= 500 => 502,
                    _ => 400
                },
                "Azure could not complete the App Service request. Check permission, state, and service availability."),
            UnauthorizedAccessException => new(401, "The isolate caller or hosting identity is not authorized."),
            CredentialUnavailableException => new(401, "No Azure credential is available for the control service."),
            AuthenticationFailedException => new(401, "Azure authentication failed for the control service."),
            RequestFailedException { Status: 401 } => new(401, "Azure rejected the control identity."),
            RequestFailedException { Status: 403 } => new(403, "The control identity lacks the required App Service permission."),
            RequestFailedException { Status: 429 } => new(429, "Azure throttled the isolation request. Do not auto-retry the operation."),
            RequestFailedException { Status: >= 500 } => new(502, "Azure could not verify the isolation operation."),
            RequestFailedException => new(502, "Azure returned an unexpected isolation error."),
            NpgsqlException => new(502, "PostgreSQL inventory or operation storage is unavailable."),
            HttpRequestException => new(502, "An Azure or PostgreSQL dependency could not be reached."),
            _ => new(500, "Isolation failed. Check sanitized server logs and reconcile the operation if it may have started.")
        };
}
