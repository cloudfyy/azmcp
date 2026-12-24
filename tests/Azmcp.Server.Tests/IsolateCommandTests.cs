using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Commands;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class IsolateCommandTests
{
    private const string ResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";
    private const string ControlAppResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control";
    private const string AutomationResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Automation/automationAccounts/aa-scanner";
    private const string PostgresResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.DBforPostgreSQL/flexibleServers/psql-inventory";

    [Fact]
    public async Task ValidPreviewReturnsStructuredResultAndBindsAuthenticatedCaller()
    {
        var service = Substitute.For<IIsolationService>();
        var caller = Substitute.For<IIsolationCallerContext>();
        caller.HasIsolationPermission().Returns(true);
        caller.GetRequiredCallerId().Returns("tenant:caller");
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                "tenant:caller",
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(new IsolateResult(
                "preview",
                "ready-for-confirmation",
                Guid.NewGuid(),
                "20.10.20.30",
                [],
                [],
                null,
                "confirm explicitly",
                ["az rest --method patch --url 'restore'"]));
        var command = CreateCommand(service, caller);

        var result = await command.ExecuteAsync(
            Request(
                """{"action":"preview","target":"20.10.20.30","ticket":"INC-42","selectedResourceId":""" +
                JsonSerializer.Serialize(ResourceId) + "}"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("ready-for-confirmation", result.StructuredContent?.GetProperty("status").GetString());
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Ticket == "INC-42"),
            "tenant:caller",
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task VirtualMachineToolBindsTheVirtualMachineResourceType()
    {
        var service = Substitute.For<IIsolationService>();
        var caller = Substitute.For<IIsolationCallerContext>();
        caller.GetRequiredCallerId().Returns("tenant:caller");
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(new IsolateResult(
                "preview",
                "ready-for-confirmation",
                Guid.NewGuid(),
                "vm-test",
                [],
                [],
                null,
                "confirm explicitly",
                []));

        var result = await CreateCommand(service, caller).ExecuteAsync(
            Request(
                """{"action":"preview","target":"20.10.20.30","ticket":"INC-42"}""",
                IsolateCommand.VirtualMachineToolName),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Action == "preview"),
            "tenant:caller",
            Arg.Any<CancellationToken>(),
            IsolationTargetType.VirtualMachine);
    }

    [Fact]
    public async Task ReadOnlyModeBlocksService()
    {
        var service = Substitute.For<IIsolationService>();
        var command = CreateCommand(
            service,
            Substitute.For<IIsolationCallerContext>(),
            readOnly: true);

        var result = await command.ExecuteAsync(
            Request("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42"}"""),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        await service.DidNotReceiveWithAnyArgs()
            .ExecuteAsync(null!, null!, TestContext.Current.CancellationToken, null);
    }

    [Fact]
    public async Task BackendExceptionIsSanitized()
    {
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .ThrowsAsync(new ArmRequestException(403, "sensitive backend operation"));
        var caller = Substitute.For<IIsolationCallerContext>();
        caller.HasIsolationPermission().Returns(true);
        caller.GetRequiredCallerId().Returns("tenant:caller");

        var result = await CreateCommand(service, caller).ExecuteAsync(
            Request("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42"}"""),
            TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError);
        Assert.Contains("\"status\":403", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArmThrottleReturnsRetryableStatusAndSafeDelayHint()
    {
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .ThrowsAsync(new ArmRequestException(429, "sensitive operation", TimeSpan.FromSeconds(12)));
        var caller = Substitute.For<IIsolationCallerContext>();
        caller.HasIsolationPermission().Returns(true);
        caller.GetRequiredCallerId().Returns("tenant:caller");

        var result = await CreateCommand(service, caller).ExecuteAsync(
            Request("""{"action":"preview","target":"20.10.20.30","ticket":"INC-42"}"""),
            TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError);
        Assert.Contains("\"status\":429", text, StringComparison.Ordinal);
        Assert.Contains("12 seconds", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolDefinitionDocumentsTaskManagementActions()
    {
        var tool = IsolateCommand.CreateToolDefinition(IsolationTargetType.AppService);

        Assert.Equal(IsolateCommand.AppServiceToolName, tool.Name);
        Assert.Contains("Function App", tool.Description, StringComparison.Ordinal);
        Assert.Contains("ASE", tool.Description, StringComparison.Ordinal);
        Assert.True(tool.Annotations?.DestructiveHint);
        var actions = tool.InputSchema.GetProperty("oneOf").EnumerateArray().ToArray();
        Assert.Equal(5, actions.Length);
        var confirm = actions[1];
        Assert.DoesNotContain(
            confirm.GetProperty("required").EnumerateArray().Select(element => element.GetString()),
            required => required == "confirmation");
        var query = actions[4];
        Assert.Contains(
            query.GetProperty("properties")
                .GetProperty("operationStatus")
                .GetProperty("enum")
                .EnumerateArray()
                .Select(status => status.GetString()),
            status => status == IsolationOperationStatus.Expired);
        Assert.True(tool.OutputSchema?.GetProperty("properties")
            .TryGetProperty("manualRollbackSteps", out _));
        Assert.True(tool.OutputSchema?.GetProperty("properties")
            .TryGetProperty("operations", out _));
    }

    [Fact]
    public void VirtualMachineToolDefinitionDefaultsNetworkDirectionToInbound()
    {
        var tool = IsolateCommand.CreateToolDefinition(IsolationTargetType.VirtualMachine);
        var direction = tool.InputSchema
            .GetProperty("oneOf")[0]
            .GetProperty("properties")
            .GetProperty("networkDirection");

        Assert.Equal("inbound", direction.GetProperty("default").GetString());
        Assert.Equal(
            [
                VirtualMachineIsolationDirection.Inbound,
                VirtualMachineIsolationDirection.Outbound,
                VirtualMachineIsolationDirection.Both
            ],
            direction.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("egress-only", direction.GetProperty("description").GetString(), StringComparison.Ordinal);
    }

    private static IsolateCommand CreateCommand(
        IIsolationService service,
        IIsolationCallerContext caller,
        bool readOnly = false) =>
        new(
            service,
            caller,
            new IsolationSettings(
                true,
                "postgres.example.test",
                "inventory",
                "control-principal",
                "2024-04-01",
                TimeSpan.FromHours(1),
                TimeSpan.FromMinutes(10),
                [
                    ControlAppResourceId.ToLowerInvariant(),
                    AutomationResourceId.ToLowerInvariant(),
                    PostgresResourceId.ToLowerInvariant()
                ]),
            new ServerOptions(null, readOnly),
            NullLogger<IsolateCommand>.Instance);

    private static CallToolRequestParams Request(
        string json,
        string toolName = IsolateCommand.AppServiceToolName)
    {
        using var document = JsonDocument.Parse(json);
        return new CallToolRequestParams
        {
            Name = toolName,
            Arguments = document.RootElement.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone())
        };
    }
}
