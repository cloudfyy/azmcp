using System.Text.Json;
using Azmcp.Server.Services;
using Azmcp.Server.Services.Logging;
using Serilog;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class PostgresSerilogSinkTests
{
    [Fact]
    public void SinkSeparatesSourceAndStoresOnlySafeStructuredProperties()
    {
        var queue = new PostgresLogQueue { Enabled = true };
        using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new PostgresSerilogSink(queue, "Testing"))
            .CreateLogger();
        var operationId = Guid.NewGuid();

        logger
            .ForContext<IsolationService>()
            .ForContext("OperationId", operationId)
            .ForContext("Action", "preview")
            .ForContext("AccessToken", "must-not-be-stored")
            .Information("Isolation {Action} completed", "preview");

        Assert.True(queue.TryRead(out var entry));
        Assert.Equal("isolation-service", entry.SourceKind);
        Assert.Equal(typeof(IsolationService).FullName, entry.SourceContext);
        Assert.Equal(operationId, entry.OperationId);
        Assert.Equal("Testing", entry.EnvironmentName);
        Assert.Equal("""Isolation "preview" completed""", entry.Message);
        Assert.DoesNotContain("AccessToken", entry.PropertiesJson, StringComparison.Ordinal);
        using var properties = JsonDocument.Parse(entry.PropertiesJson);
        Assert.Equal("preview", properties.RootElement.GetProperty("Action").GetString());
    }

    [Theory]
    [InlineData("Azmcp.Server.Commands.IsolateCommand", "mcp-command")]
    [InlineData("Azmcp.Server.Services.AppServiceIsolationExecutor", "azure-arm")]
    [InlineData("Azmcp.Server.Services.VirtualMachineIsolationExecutor", "azure-arm")]
    [InlineData("Azmcp.Server.Services.ArmResourceClient", "azure-arm")]
    [InlineData("Azmcp.Server.Services.PostgresIsolationRepository", "postgres")]
    [InlineData("Azmcp.Server.Services.IsolationWorker", "isolation-worker")]
    [InlineData("Azmcp.Server.Services.IsolationOperationProcessor", "isolation-worker")]
    [InlineData("Azmcp.Server.Services.Notifications.NotificationWorker", "notification-worker")]
    [InlineData("Azmcp.Server.Services.Notifications.GraphMailSender", "graph-mail")]
    [InlineData("ModelContextProtocol.Server.McpServer", "mcp-framework")]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", "http-framework")]
    public void SourceContextIsClassifiedForDatabaseQueries(string sourceContext, string expected)
    {
        var queue = new PostgresLogQueue { Enabled = true };
        using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new PostgresSerilogSink(queue, "Testing"))
            .CreateLogger();

        logger.ForContext("SourceContext", sourceContext).Information("event");

        Assert.True(queue.TryRead(out var entry));
        Assert.Equal(expected, entry.SourceKind);
        Assert.Equal(sourceContext, entry.SourceContext);
    }

    [Fact]
    public void NonIsolationOperationIdIsStoredOnlyAsInvocationId()
    {
        var queue = new PostgresLogQueue { Enabled = true };
        using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new PostgresSerilogSink(queue, "Testing"))
            .CreateLogger();
        var commandOperationId = Guid.NewGuid();

        logger
            .ForContext("SourceContext", "Azmcp.Server.Commands.GenericCommand")
            .ForContext("OperationId", commandOperationId.ToString("N"))
            .Information("MCP command completed");

        Assert.True(queue.TryRead(out var entry));
        Assert.Null(entry.OperationId);
        Assert.Equal(commandOperationId, entry.InvocationId);
    }

    [Fact]
    public void SensitiveTemplateValuesAreRedactedFromStoredMessage()
    {
        var queue = new PostgresLogQueue { Enabled = true };
        using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new PostgresSerilogSink(queue, "Testing"))
            .CreateLogger();

        logger
            .ForContext("AccessToken", "secret-token-value")
            .Information("Credential {AccessToken}", "secret-token-value");

        Assert.True(queue.TryRead(out var entry));
        Assert.DoesNotContain("secret-token-value", entry.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", entry.Message, StringComparison.Ordinal);
    }
}
