using System.Text.Json;
using Azmcp.Server.Commands;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class ResourceGroupCreateCommandTests()
{
    private readonly IResourceGroupService _service = Substitute.For<IResourceGroupService>();

    [Fact]
    public async Task ValidRequestReturnsStructuredResultAndPropagatesCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var expected = new ResourceGroupCreateResult("/subscriptions/test/resourceGroups/demo", "demo", "eastus", true);
        _service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), token).Returns(expected);
        var command = CreateCommand();

        var response = await command.ExecuteAsync(Request(), token);

        Assert.False(response.IsError);
        Assert.True(response.StructuredContent?.GetProperty("created").GetBoolean());
        Assert.Equal("demo", response.StructuredContent?.GetProperty("name").GetString());
        await _service.Received(1).CreateAsync(
            new ResourceGroupCreateOptions("11111111-1111-1111-1111-111111111111", "demo", "eastus"),
            token);
    }

    [Theory]
    [InlineData("""{"subscription":"sub","resourceGroup":"bad/name","location":"eastus"}""")]
    [InlineData("""{"subscription":"sub","resourceGroup":"trailing.","location":"eastus"}""")]
    [InlineData("""{"subscription":"sub","resourceGroup":"demo","location":"east us"}""")]
    [InlineData("""{"subscription":"sub","resourceGroup":"demo","location":42}""")]
    [InlineData("""{"subscription":" ","resourceGroup":"demo","location":"eastus"}""")]
    [InlineData("""{"subscription":"sub","resourceGroup":"demo","location":"eastus","endpoint":"https://example.com"}""")]
    [InlineData("""{"subscription":"sub","resourceGroup":"demo"}""")]
    public async Task InvalidInputDoesNotCallAzure(string json)
    {
        var result = await CreateCommand().ExecuteAsync(Request(json), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        await _service.DidNotReceiveWithAnyArgs().CreateAsync(null!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("group_(1).test")]
    [InlineData("\u8d44\u6e90\u7ec4")]
    public void ResourceNamesFollowAzureCharacterRules(string name) =>
        new ResourceGroupCreateOptions("sub", name, "eastus").Validate();

    [Fact]
    public void ResourceNameLengthAndUtf16RulesAreEnforced()
    {
        new ResourceGroupCreateOptions("sub", new string('a', 90), "eastus").Validate();
        Assert.Throws<ToolInputException>(() =>
            new ResourceGroupCreateOptions("sub", new string('a', 91), "eastus").Validate());
        Assert.Throws<ToolInputException>(() =>
            new ResourceGroupCreateOptions("sub", "\U00010400", "eastus").Validate());
    }

    [Theory]
    [InlineData(400, 400)]
    [InlineData(401, 401)]
    [InlineData(403, 403)]
    [InlineData(429, 429)]
    [InlineData(500, 502)]
    public async Task AzureErrorsDoNotDiscloseBackendBodies(int status, int expectedStatus)
    {
        const string sensitive = "backend-message-that-must-not-be-returned";
        _service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RequestFailedException(status, sensitive));

        var result = await CreateCommand().ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain(sensitive, text);
        using var error = JsonDocument.Parse(text);
        Assert.Equal(expectedStatus, error.RootElement.GetProperty("status").GetInt32());
        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public async Task MissingCredentialsProduceActionableAuthenticationError()
    {
        _service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CredentialUnavailableException("credential-provider-detail"));

        var result = await CreateCommand().ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        using var error = JsonDocument.Parse(text);
        Assert.Equal(401, error.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("Azure CLI", text);
        Assert.DoesNotContain("credential-provider-detail", text);
    }

    [Fact]
    public async Task ReadOnlyModeRejectsDirectCalls()
    {
        var result = await CreateCommand(readOnly: true).ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        await _service.DidNotReceiveWithAnyArgs().CreateAsync(null!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancellationIsNotReportedAsSuccess()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateCommand().ExecuteAsync(Request(), cancellation.Token));
    }

    [Fact]
    public async Task SuccessfulInvocationLogsCorrelatedOutcomeWithoutArguments()
    {
        var logger = new RecordingLogger();
        _service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ResourceGroupCreateResult("/subscriptions/test/resourceGroups/demo", "demo", "eastus", true));
        var command = new ResourceGroupCreateCommand(_service, new("stdio", null, false), logger);

        await command.ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(2, logger.Entries.Count);
        var start = logger.Entries[0];
        var end = logger.Entries[1];
        Assert.Equal(LogLevel.Information, end.Level);
        Assert.Equal(start.Fields["OperationId"], end.Fields["OperationId"]);
        Assert.True(Guid.TryParseExact(Assert.IsType<string>(end.Fields["OperationId"]), "N", out _));
        Assert.Equal(ResourceGroupCreateCommand.ToolName, end.Fields["ToolName"]);
        Assert.Equal(true, end.Fields["Created"]);
        Assert.True(Assert.IsType<double>(end.Fields["DurationMs"]) >= 0);
        Assert.DoesNotContain("11111111", string.Join(" ", logger.Entries.Select(entry => entry.Message)));
    }

    [Theory]
    [InlineData(403, 403, LogLevel.Warning)]
    [InlineData(429, 429, LogLevel.Warning)]
    [InlineData(500, 502, LogLevel.Error)]
    public async Task FailureLogsSafeStatusAndCorrelation(int azureStatus, int status, LogLevel level)
    {
        const string sensitive = "secret-backend-response";
        var logger = new RecordingLogger();
        _service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RequestFailedException(azureStatus, sensitive));
        var command = new ResourceGroupCreateCommand(_service, new("stdio", null, false), logger);

        var result = await command.ExecuteAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        var failure = Assert.Single(logger.Entries, entry => entry.Level == level);
        Assert.Equal(logger.Entries[0].Fields["OperationId"], failure.Fields["OperationId"]);
        Assert.Equal(status, failure.Fields["Status"]);
        Assert.Equal(azureStatus, failure.Fields["AzureStatus"]);
        Assert.Equal(nameof(RequestFailedException), failure.Fields["ExceptionType"]);
        Assert.DoesNotContain(sensitive, failure.Message);
        Assert.DoesNotContain("11111111", failure.Message);
    }

    [Fact]
    public async Task CancellationIsLoggedAndPropagated()
    {
        var logger = new RecordingLogger();
        var command = new ResourceGroupCreateCommand(_service, new("stdio", null, false), logger);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteAsync(Request(), cancellation.Token));

        Assert.Equal(2, logger.Entries.Count);
        Assert.Equal(logger.Entries[0].Fields["OperationId"], logger.Entries[1].Fields["OperationId"]);
        Assert.Contains("cancelled", logger.Entries[1].Message);
    }

    private sealed class RecordingLogger : ILogger<ResourceGroupCreateCommand>
    {
        public List<(LogLevel Level, string Message, Dictionary<string, object?> Fields)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            Entries.Add((logLevel, formatter(state, exception), fields));
        }
    }

    private ResourceGroupCreateCommand CreateCommand(bool readOnly = false) =>
        new(_service, new ServerOptions("stdio", null, readOnly), NullLogger<ResourceGroupCreateCommand>.Instance);

    private static CallToolRequestParams Request(
        string json = """{"subscription":"11111111-1111-1111-1111-111111111111","resourceGroup":"demo","location":"eastus"}""")
    {
        using var document = JsonDocument.Parse(json);
        return new()
        {
            Name = ResourceGroupCreateCommand.ToolName,
            Arguments = document.RootElement.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone())
        };
    }
}
