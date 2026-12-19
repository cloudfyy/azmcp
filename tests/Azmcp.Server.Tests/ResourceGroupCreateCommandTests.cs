using System.Text.Json;
using Azmcp.Server.Commands;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure;
using Azure.Identity;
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
