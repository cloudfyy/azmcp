using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class AppServiceIsolationExecutorTests
{
    private const string ResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";

    [Fact]
    public async Task PreviewUsesChinaArmScopeAndCapturesBaseline()
    {
        var scopes = new List<string>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("management.chinacloudapi.cn", request.RequestUri?.Host);
            Assert.Equal("2024-04-01", request.RequestUri?.Query.TrimStart('?').Split('=')[1]);
            var response = Response(
                HttpStatusCode.OK,
                $"{{\"id\":\"{ResourceId}\",\"kind\":\"app\",\"properties\":{{\"publicNetworkAccess\":\"Enabled\",\"state\":\"Running\"}}}}");
            response.Headers.ETag = new EntityTagHeaderValue("\"123\"");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client, scopes, isPreview: true);

        var baseline = await executor.ReadPreviewBaselineAsync(
            ResourceId,
            TestContext.Current.CancellationToken);

        Assert.Equal("Enabled", baseline.PublicNetworkAccess);
        Assert.Equal("app", baseline.Kind);
        Assert.Equal("Running", baseline.State);
        Assert.Equal("\"123\"", baseline.ETag);
        Assert.False(baseline.IsAppServiceEnvironment);
        Assert.Contains("https://management.chinacloudapi.cn//.default", scopes);
        Assert.Equal(64, baseline.Hash.Length);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("""{"id":"/subscriptions/test/resourceGroups/test/providers/Microsoft.Web/hostingEnvironments/ase"}""", true)]
    [InlineData("{}", true)]
    public async Task ReadIdentifiesAppServiceEnvironment(string profile, bool expected)
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(Response(
                HttpStatusCode.OK,
                $"{{\"id\":\"{ResourceId}\",\"kind\":\"app\",\"properties\":{{\"publicNetworkAccess\":\"Enabled\",\"state\":\"Running\",\"hostingEnvironmentProfile\":{profile}}}}}")));
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        var baseline = await executor.ReadBaselineAsync(ResourceId, TestContext.Current.CancellationToken);

        Assert.Equal(expected, baseline.IsAppServiceEnvironment);
    }

    [Fact]
    public async Task ReadRejectsInvalidHostingEnvironmentProfile()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(Response(
                HttpStatusCode.OK,
                $"{{\"id\":\"{ResourceId}\",\"kind\":\"app\",\"properties\":{{\"publicNetworkAccess\":\"Enabled\",\"state\":\"Running\",\"hostingEnvironmentProfile\":\"invalid\"}}}}")));
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ReadBaselineAsync(ResourceId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FunctionAppKindIsCapturedInBaseline()
    {
        var functionId = ResourceId.Replace("app-test", "func-test", StringComparison.Ordinal);
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = Response(
                HttpStatusCode.OK,
                $"{{\"id\":\"{functionId}\",\"kind\":\"functionapp,windows\",\"properties\":{{\"publicNetworkAccess\":\"Enabled\",\"state\":\"Running\"}}}}");
            response.Headers.ETag = new EntityTagHeaderValue("\"function-etag\"");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        var baseline = await executor.ReadBaselineAsync(
            functionId,
            TestContext.Current.CancellationToken);

        Assert.Equal("functionapp,windows", baseline.Kind);
        Assert.Equal("\"function-etag\"", baseline.ETag);
    }

    [Fact]
    public async Task UnquotedArmEtagIsNormalizedForConditionalWrite()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = Response(
                HttpStatusCode.OK,
                $"{{\"id\":\"{ResourceId}\",\"kind\":\"app\",\"properties\":{{\"publicNetworkAccess\":\"Enabled\",\"state\":\"Running\"}}}}");
            response.Headers.TryAddWithoutValidation("ETag", "1DD91E43434DBF5");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        var baseline = await executor.ReadBaselineAsync(
            ResourceId,
            TestContext.Current.CancellationToken);

        Assert.Equal("\"1DD91E43434DBF5\"", baseline.ETag);
    }

    [Fact]
    public async Task FunctionAppUsesConditionalPatch()
    {
        var functionId = ResourceId.Replace("app-test", "func-test", StringComparison.Ordinal);
        using var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("\"function-etag\"", Assert.Single(request.Headers.IfMatch).Tag);
            Assert.Contains($"/{functionId.TrimStart('/')}", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Equal("""{"properties":{"publicNetworkAccess":"Disabled"}}""", body);
            return Response(HttpStatusCode.OK, "{}");
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        await executor.DisablePublicNetworkAsync(
            functionId,
            "\"function-etag\"",
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DisablePatchesOnlyTheApprovedFieldWithETag()
    {
        using var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("\"123\"", Assert.Single(request.Headers.IfMatch).Tag);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Equal("""{"properties":{"publicNetworkAccess":"Disabled"}}""", body);
            return Response(HttpStatusCode.OK, "{}");
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        await executor.DisablePublicNetworkAsync(
            ResourceId,
            "\"123\"",
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ArmFailureDoesNotExposeResponseBody()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(Response(HttpStatusCode.Forbidden, """{"secret":"backend"}""")));
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        var error = await Assert.ThrowsAsync<ArmRequestException>(() =>
            executor.ReadBaselineAsync(ResourceId, TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisableRejectsMissingEtagBeforeSendingPatch()
    {
        var sent = false;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            sent = true;
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.DisablePublicNetworkAsync(
                ResourceId,
                null,
                TestContext.Current.CancellationToken));
        Assert.False(sent);
    }

    [Fact]
    public async Task DisableRejectsInvalidEtagBeforeSendingPatch()
    {
        var sent = false;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            sent = true;
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.DisablePublicNetworkAsync(
                ResourceId,
                "invalid-etag",
                TestContext.Current.CancellationToken));
        Assert.False(sent);
    }

    [Fact]
    public async Task ReadRejectsNonWebSiteResourceIdBeforeSendingRequest()
    {
        var sent = false;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            sent = true;
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);
        const string invalidResourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Compute/virtualMachines/vm-test";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ReadBaselineAsync(invalidResourceId, TestContext.Current.CancellationToken));
        Assert.False(sent);
    }

    [Fact]
    public async Task DisableRejectsProtectedResourceBeforeSendingPatch()
    {
        var sent = false;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            sent = true;
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client, protectedResourceIds: [ResourceId.ToUpperInvariant()]);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            executor.DisablePublicNetworkAsync(
                ResourceId,
                "\"123\"",
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        Assert.False(sent);
    }

    private static AppServiceIsolationExecutor CreateExecutor(
        HttpClient client,
        List<string>? scopes = null,
        string[]? protectedResourceIds = null,
        bool isPreview = false)
    {
        var provider = Substitute.For<IAzureTokenCredentialProvider>();
        provider.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(
                new TestTokenCredential(context => scopes?.AddRange(context.Scopes))));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(isPreview ? ArmHttpClients.PreviewName : ArmHttpClients.DefaultName).Returns(client);
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAuth:Cloud"] = "AzureChina"
            })
            .Build());
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            protectedResourceIds ?? ["/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"]);
        return new(new ArmResourceClient(
            new AzureAccessTokenProvider(provider),
            factory,
            cloud), settings);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
