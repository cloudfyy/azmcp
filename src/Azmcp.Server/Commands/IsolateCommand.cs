using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Schema;
using Azmcp.Server.Authentication;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure;
using Azure.Identity;
using ModelContextProtocol;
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
    public const string AppServiceToolName = "isolate_web_or_function_app";
    public const string VirtualMachineToolName = "isolate_virtual_machine";
    public const string GatewayWafToolName = "isolate_application_gateway_hostname";
    public const string LegacyAppServiceToolName = "isolate";

    public ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken) =>
        new(ExecuteAsync(request.Params, cancellationToken, request.Server));

    public async Task<CallToolResult> ExecuteAsync(
        CallToolRequestParams? request,
        CancellationToken cancellationToken,
        McpServer? server = null)
    {
        var invocationId = Guid.NewGuid();
        var started = Stopwatch.GetTimestamp();
        var toolName = request?.Name ?? "unknown";
        logger.LogInformation("Tool {ToolName} started. InvocationId={InvocationId}", toolName, invocationId);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetTargetResourceType(request?.Name, out var targetResourceType))
            {
                throw new ToolInputException("Unknown tool. Call tools/list to discover available tools.", 404);
            }

            if (options.ReadOnly)
            {
                throw new ToolInputException("Resource isolation tools are unavailable in read-only mode.", 403);
            }

            if (!settings.Enabled)
            {
                throw new ToolInputException("Resource isolation tools are not enabled on this server.", 503);
            }

            var arguments = IsolateOptions.Parse(request!.Arguments);
            if (targetResourceType == IsolationTargetType.ApplicationGateway
                && !settings.GatewayWafEnabled && arguments.Action is "preview" or "confirm")
            {
                throw new ToolInputException("Application Gateway hostname isolation is not enabled.", 503);
            }

            var actorId = callerContext.GetRequiredCallerId();
            var mrtrDecision = TryResolveMrtrApproval(request!, arguments);
            if (mrtrDecision == ElicitationDecision.Accepted)
            {
                arguments = arguments with
                {
                    Confirmation = ExpectedConfirmation(
                        arguments.OperationId!.Value,
                        arguments.PlanDigest!)
                };
            }

            var result = await service.ExecuteAsync(
                arguments,
                actorId,
                cancellationToken,
                targetResourceType);
            if (arguments.Action == "confirm"
                && mrtrDecision != ElicitationDecision.Accepted
                && arguments.Confirmation is null
                && result.Status == "ApprovalRequired")
            {
                var elicitation = mrtrDecision;
                var clientSupportsForm = server?.ClientCapabilities?.Elicitation?.Form is not null;
                if (elicitation == ElicitationDecision.Unavailable
                    && server?.IsMrtrSupported == true
                    && clientSupportsForm)
                {
                    throw CreateMrtrApprovalRequest(result);
                }

                if (elicitation == ElicitationDecision.Unavailable
                    && server?.IsMrtrSupported != true
                    && clientSupportsForm
                    && server is not null)
                {
                    elicitation = await TryElicitApprovalAsync(
                        server,
                        result,
                        cancellationToken);
                }

                if (elicitation == ElicitationDecision.Accepted)
                {
                    arguments = arguments with
                    {
                        Confirmation = GetExpectedConfirmation(result)
                    };
                    result = await service.ExecuteAsync(
                        arguments,
                        actorId,
                        cancellationToken,
                        targetResourceType);
                }
                else if (elicitation == ElicitationDecision.Declined)
                {
                    result = result with
                    {
                        Status = "ApprovalDeclined",
                        Outcome = "The user declined the isolation approval; the operation was not queued."
                    };
                }
                else if (elicitation == ElicitationDecision.Cancelled)
                {
                    result = result with
                    {
                        Status = "ApprovalCancelled",
                        Outcome = "The approval prompt was cancelled; the operation was not queued."
                    };
                }
            }
            var content = JsonSerializer.SerializeToElement(
                result,
                AzmcpJsonContext.Default.IsolateResult);
            logger.LogInformation(
                "Tool {ToolName} succeeded. InvocationId={InvocationId} DurationMs={DurationMs} Action={Action} Status={Status}",
                toolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                result.Action, result.Status);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = content.GetRawText() }],
                StructuredContent = content,
                IsError = false
            };
        }
        catch (InputRequiredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "Tool {ToolName} cancelled. InvocationId={InvocationId} DurationMs={DurationMs}",
                toolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        catch (Exception exception)
        {
            var error = MapException(exception);
            var level = error.Status < 500 ? LogLevel.Warning : LogLevel.Error;
            logger.Log(level,
                "Tool {ToolName} failed. InvocationId={InvocationId} DurationMs={DurationMs} Status={Status} ExceptionType={ExceptionType}",
                toolName, invocationId, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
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

    private static InputRequiredException CreateMrtrApprovalRequest(IsolateResult result)
    {
        var request = CreateElicitationRequest(result);
        return new InputRequiredException(
            new Dictionary<string, InputRequest>
            {
                ["approval"] = InputRequest.ForElicitation(request)
            },
            CreateRequestState(result));
    }

    private static ElicitationDecision TryResolveMrtrApproval(
        CallToolRequestParams request,
        IsolateOptions options)
    {
        if (options.Action != "confirm"
            || (request.RequestState is null && request.InputResponses is null))
        {
            return ElicitationDecision.Unavailable;
        }

        var expectedState = CreateRequestState(options.OperationId!.Value, options.PlanDigest!);
        if (request.RequestState is not string state
            || !state.Equals(expectedState, StringComparison.Ordinal)
            || request.InputResponses is null
            || !request.InputResponses.TryGetValue("approval", out var inputResponse))
        {
            throw new ToolInputException("The MRTR approval response does not match the requested operation.", 409);
        }

        var response = inputResponse.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
        if (response is null)
        {
            return ElicitationDecision.Unavailable;
        }

        if (!response.IsAccepted)
        {
            return response.Action == "decline"
                ? ElicitationDecision.Declined
                : ElicitationDecision.Cancelled;
        }

        return response.Content is not null
            && response.Content.TryGetValue("approve", out var approved)
            && approved.ValueKind == JsonValueKind.True
                ? ElicitationDecision.Accepted
                : ElicitationDecision.Declined;
    }

    private static string CreateRequestState(IsolateResult result)
    {
        var plan = result.Plan
            ?? throw new InvalidOperationException("ApprovalRequired must include the preview plan.");
        return CreateRequestState(plan.OperationId, plan.PlanDigest);
    }

    private static string CreateRequestState(Guid operationId, string planDigest) =>
        $"{operationId:D}|{planDigest}";

    private static async Task<ElicitationDecision> TryElicitApprovalAsync(
        McpServer server,
        IsolateResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await server.ElicitAsync(
                CreateElicitationRequest(result),
                cancellationToken);
            if (!response.IsAccepted)
            {
                return response.Action == "decline"
                    ? ElicitationDecision.Declined
                    : ElicitationDecision.Cancelled;
            }

            return response.Content is not null
                && response.Content.TryGetValue("approve", out var approved)
                && approved.ValueKind == JsonValueKind.True
                    ? ElicitationDecision.Accepted
                    : ElicitationDecision.Declined;
        }
        catch (InvalidOperationException)
        {
            return ElicitationDecision.Unavailable;
        }
        catch (McpException)
        {
            return ElicitationDecision.Unavailable;
        }
    }

    private static ElicitRequestParams CreateElicitationRequest(IsolateResult result)
    {
        var plan = result.Plan
            ?? throw new InvalidOperationException("ApprovalRequired must include the preview plan.");
        return new ElicitRequestParams
        {
            Mode = "form",
            Message = string.Join(
                "\n",
                "Review the isolation change before approving.",
                "",
                $"Operation: {plan.OperationId:D}",
                $"Target: {plan.ResourceId}",
                "",
                $"Change: {plan.Field}",
                $"  {plan.CurrentValue} -> {plan.ProposedValue}",
                $"Plan digest: {plan.PlanDigest}",
                "",
                "Approving queues this operation for asynchronous execution.",
                "No automatic rollback will be performed."),
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    ["approve"] = new ElicitRequestParams.BooleanSchema
                    {
                        Title = "Approve isolation",
                        Description =
                            "Approve this exact operation, resource, and plan digest.",
                        Default = false
                    }
                },
                Required = ["approve"]
            }
        };
    }

    private static string GetExpectedConfirmation(IsolateResult result)
    {
        var plan = result.Plan
            ?? throw new InvalidOperationException("ApprovalRequired must include the preview plan.");
        return ExpectedConfirmation(plan.OperationId, plan.PlanDigest);
    }

    private static string ExpectedConfirmation(Guid operationId, string planDigest) =>
        $"APPROVE {operationId:D} {planDigest}";

    private enum ElicitationDecision
    {
        Accepted,
        Declined,
        Cancelled,
        Unavailable
    }

    public static Tool CreateToolDefinition(string targetResourceType)
    {
        var toolName = GetToolName(targetResourceType);
        var isWaf = targetResourceType == IsolationTargetType.ApplicationGateway;
        var (targetDescription, methodDescription, unsupportedDescription) = targetResourceType switch
        {
            IsolationTargetType.VirtualMachine => ("Virtual Machine",
                "attaching direction-specific deny-all NSGs to every NIC (inbound by default; outbound or both when explicitly requested)", ""),
            IsolationTargetType.ApplicationGateway => ("Application Gateway WAF v2 hostname",
                "adding an exact HTTP Host block to an approved, exclusive WAF policy without stopping the gateway",
                "IP and gateway ID only locate the gateway; supply the exact hostname separately. No source-IP block, path-only block, or whole-gateway isolation. "),
            _ => ("Web App or Function App", "setting publicNetworkAccess to Disabled", "ASE-hosted apps are not supported. ")
        };
        var tool = new Tool
        {
            Name = toolName,
            Description = $"""
            Previews, confirms, queries, or cancels isolation of an Azure {targetDescription}.
            {unsupportedDescription}Isolation is performed by {methodDescription}.
            A preview performs no Azure writes, records an audit preview in PostgreSQL, checks the
            latest complete inventory generation for IP or hostname targets, or verifies a direct
            resource ID against Azure ARM without inventory confirmation. It returns candidates plus
            a short-lived plan digest and manual restore instructions.
            Confirm requires the exact operation ID and plan digest. When the client does not provide
            the confirmation text, the server returns ApprovalRequired for elicitation or explicit
            confirmation fallback. A confirmed operation is queued in PostgreSQL and processed
            asynchronously by the isolation worker. Use action=status with the original operation ID
            to observe PendingApproval, Queued, Running, Verifying, Expired, Cancelled, Isolated,
            Failed, or ManualRequired. action=cancel rejects expired, started, or completed operations
            and atomically cancels only unexpired PendingApproval or Queued operations. action=query
            searches the caller's own operations by IP address, hostname, or exact resource ID and
            returns a flat operations array suitable for table display.
            The worker rechecks the ARM baseline before writing, then verifies configuration with ARM readback.
            It never executes rollback.
            """,
            Annotations = new ToolAnnotations
            {
                Title = $"Manage {targetDescription} Isolation",
                ReadOnlyHint = false,
                DestructiveHint = true,
                IdempotentHint = true,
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
                          "description": "IP address or DNS hostname to resolve from inventory, or an exact resource ID supported by this tool.",
                          "minLength": 1,
                          "maxLength": 2048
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
                          "description": "Exact resource ID selected from the candidates supported by this tool."
                                                },
                                                "networkDirection": {
                                                    "type": "string",
                                                    "description": "Virtual Machine only. Defaults to inbound. Choose outbound for egress-only denial; use both only when the user explicitly requests all traffic or full isolation.",
                                                    "enum": ["inbound", "outbound", "both"],
                                                    "default": "inbound"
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
                          "description": "Exact APPROVE text returned by preview. Omit to request MCP elicitation or receive the explicit-confirmation fallback."
                        }
                      },
                      "required": ["action", "operationId", "planDigest"],
                      "additionalProperties": false
                    },
                    {
                      "type": "object",
                      "properties": {
                        "action": { "const": "status" },
                        "operationId": {
                          "type": "string",
                          "format": "uuid",
                          "description": "Operation ID returned by preview or confirm."
                        }
                      },
                      "required": ["action", "operationId"],
                      "additionalProperties": false
                    },
                    {
                      "type": "object",
                      "properties": {
                        "action": { "const": "cancel" },
                        "operationId": {
                          "type": "string",
                          "format": "uuid",
                          "description": "Operation ID returned by preview. Only unexpired PendingApproval or Queued operations can be cancelled."
                        },
                        "reason": {
                          "type": "string",
                          "description": "Optional audit reason for cancellation.",
                          "maxLength": 512
                        }
                      },
                      "required": ["action", "operationId"],
                      "additionalProperties": false
                    },
                    {
                      "type": "object",
                      "properties": {
                        "action": { "const": "query" },
                        "target": {
                          "type": "string",
                          "description": "Exact IP address, DNS hostname, or supported resource ID to search.",
                          "minLength": 1,
                          "maxLength": 2048
                        },
                        "operationStatus": {
                          "type": "string",
                          "description": "Optional exact operation status filter.",
                          "enum": ["PendingApproval", "Queued", "Running", "Verifying", "Expired", "Cancelled", "Isolated", "Failed", "ManualRequired"]
                        },
                        "limit": {
                          "type": "integer",
                          "description": "Maximum matching operations to return, newest first.",
                          "default": 20,
                          "minimum": 1,
                          "maximum": 100
                        }
                      },
                      "required": ["action", "target"],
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
            if (isWaf)
            {
                var schema = System.Text.Json.Nodes.JsonNode.Parse(tool.InputSchema.GetRawText())!;
                var properties = schema["oneOf"]![0]!["properties"]!.AsObject();
                properties.Remove("port");
                properties.Remove("path");
                properties.Remove("networkDirection");
                properties["hostname"]!["description"] = "Exact lowercase DNS name to block; required for IP or gateway ID targets. Must equal target if target is a hostname.";
                tool.InputSchema = JsonSerializer.SerializeToElement(schema, AzmcpJsonContext.Default.JsonNode);
            }

            return tool;
    }

    public static string GetToolName(string targetResourceType) =>
        targetResourceType switch
        {
            IsolationTargetType.AppService => AppServiceToolName,
            IsolationTargetType.VirtualMachine => VirtualMachineToolName,
            IsolationTargetType.ApplicationGateway => GatewayWafToolName,
            _ => throw new ArgumentOutOfRangeException(nameof(targetResourceType))
        };

    public static bool TryGetTargetResourceType(string? toolName, out string targetResourceType)
    {
        targetResourceType = toolName switch
        {
            AppServiceToolName => IsolationTargetType.AppService,
            VirtualMachineToolName => IsolationTargetType.VirtualMachine,
            GatewayWafToolName => IsolationTargetType.ApplicationGateway,
            LegacyAppServiceToolName => IsolationTargetType.AppService,
            _ => string.Empty
        };
        return targetResourceType.Length > 0;
    }

    private static ToolErrorResult MapException(Exception exception) =>
        exception switch
        {
            ToolInputException input => new(input.Status, input.Message),
            ArmRequestException { Status: 429 } arm => new(
                429,
                arm.RetryAfter is { } retryAfter
                    ? $"Azure throttled the ARM request. Retry after at least {retryAfter.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} seconds."
                    : "Azure throttled the ARM request. Retry later with backoff."),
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
                "Azure could not complete the resource isolation request. Check permission, state, and service availability."),
            UnauthorizedAccessException => new(401, "The isolation caller or hosting identity is not authorized."),
            CredentialUnavailableException => new(401, "No Azure credential is available for the control service."),
            AuthenticationFailedException => new(401, "Azure authentication failed for the control service."),
            RequestFailedException { Status: 401 } => new(401, "Azure rejected the control identity."),
            RequestFailedException { Status: 403 } => new(403, "The control identity lacks the required resource isolation permission."),
            RequestFailedException { Status: 429 } => new(429, "Azure throttled the isolation request. Do not auto-retry the operation."),
            RequestFailedException { Status: >= 500 } => new(502, "Azure could not verify the isolation operation."),
            RequestFailedException => new(502, "Azure returned an unexpected isolation error."),
            NpgsqlException => new(502, "PostgreSQL inventory or operation storage is unavailable."),
            HttpRequestException => new(502, "An Azure or PostgreSQL dependency could not be reached."),
            _ => new(500, "Isolation failed. Check sanitized server logs and reconcile the operation if it may have started.")
        };
}
