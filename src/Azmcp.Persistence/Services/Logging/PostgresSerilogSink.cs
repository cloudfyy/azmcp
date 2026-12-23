using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog.Core;
using Serilog.Events;

namespace Azmcp.Server.Services.Logging;

public sealed class PostgresSerilogSink(
    PostgresLogQueue queue,
    string environmentName) : ILogEventSink
{
    private static readonly HashSet<string> SafeProperties =
        new(StringComparer.Ordinal)
        {
            "InvocationId",
            "OperationId",
            "ToolName",
            "Action",
            "Status",
            "DurationMs",
            "ExceptionType",
            "Created",
            "AzureStatus",
            "TargetResourceId"
        };

    public void Emit(LogEvent logEvent)
    {
        var sourceContext = ReadScalar(logEvent, "SourceContext") ?? "application";
        var sourceKind = ClassifySource(sourceContext);
        var commandInvocationId = ReadGuid(logEvent, "InvocationId")
            ?? (sourceKind == "mcp-command" ? ReadGuid(logEvent, "OperationId") : null);
        queue.TryWrite(new PostgresLogEntry(
            Guid.NewGuid(),
            logEvent.Timestamp,
            logEvent.Level.ToString(),
            sourceKind,
            sourceContext,
            logEvent.MessageTemplate.Text,
            RenderSanitizedMessage(logEvent),
            logEvent.Exception?.GetType().FullName
                ?? ReadScalar(logEvent, "ExceptionType"),
            sourceKind == "isolation-service" ? ReadGuid(logEvent, "OperationId") : null,
            commandInvocationId,
            SerializeSafeProperties(logEvent),
            environmentName));
    }

    private static string ClassifySource(string sourceContext)
    {
        if (sourceContext.Contains(".Commands.", StringComparison.Ordinal))
        {
            return "mcp-command";
        }

        if (sourceContext.Contains(".Services.IsolationService", StringComparison.Ordinal))
        {
            return "isolation-service";
        }

        if (sourceContext.Contains(".Services.IsolationOperationProcessor", StringComparison.Ordinal)
            || sourceContext.Contains(".Services.IsolationWorker", StringComparison.Ordinal))
        {
            return "isolation-worker";
        }

        if (sourceContext.Contains(".Services.Notifications.NotificationOperationProcessor", StringComparison.Ordinal)
            || sourceContext.Contains(".Services.Notifications.NotificationWorker", StringComparison.Ordinal))
        {
            return "notification-worker";
        }

        if (sourceContext.Contains(".Services.Notifications.GraphMailSender", StringComparison.Ordinal))
        {
            return "graph-mail";
        }

        if (sourceContext.Contains(".Services.AppServiceIsolationExecutor", StringComparison.Ordinal)
            || sourceContext.Contains(".Services.VirtualMachineIsolationExecutor", StringComparison.Ordinal)
            || sourceContext.Contains(".Services.ArmResourceClient", StringComparison.Ordinal))
        {
            return "azure-arm";
        }

        if (sourceContext.Contains(".Services.Postgres", StringComparison.Ordinal))
        {
            return "postgres";
        }

        if (sourceContext.StartsWith("ModelContextProtocol", StringComparison.Ordinal))
        {
            return "mcp-framework";
        }

        if (sourceContext.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
        {
            return "http-framework";
        }

        return "application";
    }

    private static string SerializeSafeProperties(LogEvent logEvent)
    {
        var properties = new JsonObject();
        foreach (var property in logEvent.Properties)
        {
            if (!SafeProperties.Contains(property.Key)
                || property.Value is not ScalarValue scalar)
            {
                continue;
            }

            properties[property.Key] = scalar.Value switch
            {
                null => null,
                string value => JsonValue.Create(value),
                bool value => JsonValue.Create(value),
                byte value => JsonValue.Create(value),
                sbyte value => JsonValue.Create(value),
                short value => JsonValue.Create(value),
                ushort value => JsonValue.Create(value),
                int value => JsonValue.Create(value),
                uint value => JsonValue.Create(value),
                long value => JsonValue.Create(value),
                ulong value => JsonValue.Create(value),
                float value => JsonValue.Create(value),
                double value => JsonValue.Create(value),
                decimal value => JsonValue.Create(value),
                Guid value => JsonValue.Create(value),
                DateTime value => JsonValue.Create(value),
                DateTimeOffset value => JsonValue.Create(value),
                _ => JsonValue.Create(scalar.Value.ToString())
            };
        }

        return properties.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static string RenderSanitizedMessage(LogEvent logEvent)
    {
        var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
        foreach (var property in logEvent.Properties)
        {
            if (!IsSensitiveProperty(property.Key)
                || property.Value is not ScalarValue { Value: not null } scalar)
            {
                continue;
            }

            var value = scalar.Value.ToString();
            if (!string.IsNullOrEmpty(value))
            {
                message = message.Replace(value, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return message;
    }

    private static bool IsSensitiveProperty(string name) =>
        name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || name.Contains("connectionstring", StringComparison.OrdinalIgnoreCase)
        || name.Contains("confirmation", StringComparison.OrdinalIgnoreCase);

    private static string? ReadScalar(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var property)
        && property is ScalarValue { Value: not null } scalar
            ? scalar.Value.ToString()
            : null;

    private static Guid? ReadGuid(LogEvent logEvent, string name) =>
        Guid.TryParse(ReadScalar(logEvent, name), out var value)
            ? value
            : null;
}
