using System.Net;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class ResourceGroupServiceTests()
{
    private const string Subscription = "11111111-1111-1111-1111-111111111111";
    private const string GroupJson = """
        {"id":"/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/demo",
         "name":"demo","type":"Microsoft.Resources/resourceGroups","location":"eastus",
         "tags":{"keep":"unchanged"},"properties":{"provisioningState":"Succeeded"}}
        """;

    [Theory]
    [InlineData("AzurePublic", "management.azure.com", "https://management.azure.com//.default")]
    [InlineData("AzureChina", "management.chinacloudapi.cn", "https://management.chinacloudapi.cn/.default")]
    public async Task CloudControlsArmEndpointAndTokenScope(string cloud, string host, string scope)
    {
        var scopes = new List<string>();
        var requests = new List<string>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(host, request.RequestUri?.Host);
            requests.Add($"{request.Method} {request.RequestUri?.AbsolutePath}");
            if (request.RequestUri?.AbsolutePath == "/subscriptions")
            {
                return Task.FromResult(Response(HttpStatusCode.OK, """
                    {"value":[{"id":"/subscriptions/11111111-1111-1111-1111-111111111111",
                      "subscriptionId":"11111111-1111-1111-1111-111111111111",
                      "displayName":"test-subscription","state":"Enabled"}]}
                    """));
            }

            return Task.FromResult(request.Method == HttpMethod.Get
                ? Response(HttpStatusCode.NotFound, """{"error":{"code":"ResourceGroupNotFound","message":"Not found"}}""")
                : Response(HttpStatusCode.Created, GroupJson));
        });
        using var client = new HttpClient(handler);

        var result = await CreateService(client, cloud, context => scopes.AddRange(context.Scopes)).CreateAsync(
            new("test-subscription", "demo", "eastus"), TestContext.Current.CancellationToken);

        Assert.True(result.Created);
        Assert.Equal([
            "GET /subscriptions",
            $"GET /subscriptions/{Subscription}/resourcegroups/demo",
            $"PUT /subscriptions/{Subscription}/resourcegroups/demo"
        ], requests, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(scope, scopes);
    }

    [Fact]
    public async Task MissingGroupIsCreatedThroughFactoryTransport()
    {
        var requests = new List<HttpMethod>();
        using var handler = new StubHttpMessageHandler(async (request, token) =>
        {
            Assert.Equal("management.azure.com", request.RequestUri?.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            requests.Add(request.Method);
            if (request.Method == HttpMethod.Get)
            {
                return Response(HttpStatusCode.NotFound, """{"error":{"code":"ResourceGroupNotFound","message":"Not found"}}""");
            }

            Assert.Equal(HttpMethod.Put, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("eastus", body.RootElement.GetProperty("location").GetString());
            return Response(HttpStatusCode.Created, GroupJson);
        });
        using var client = new HttpClient(handler);

        var result = await CreateService(client).CreateAsync(
            new(Subscription, "demo", "eastus"), TestContext.Current.CancellationToken);

        Assert.True(result.Created);
        Assert.Equal("demo", result.Name);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put], requests);
    }

    [Fact]
    public async Task ExistingGroupIsReturnedWithoutMutation()
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            calls++;
            return Task.FromResult(Response(HttpStatusCode.OK, GroupJson));
        });
        using var client = new HttpClient(handler);

        var result = await CreateService(client).CreateAsync(
            new(Subscription, "demo", "EASTUS"), TestContext.Current.CancellationToken);

        Assert.False(result.Created);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExistingGroupInDifferentLocationIsNotUpdated()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(Response(HttpStatusCode.OK, GroupJson));
        });
        using var client = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            CreateService(client).CreateAsync(new(Subscription, "demo", "westus"), TestContext.Current.CancellationToken));

        Assert.Equal(409, error.Status);
    }

    [Fact]
    public async Task AmbiguousSubscriptionNameFailsBeforeResourceAccess()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal("/subscriptions", request.RequestUri?.AbsolutePath);
            return Task.FromResult(Response(HttpStatusCode.OK, """
                {"value":[
                  {"id":"/subscriptions/11111111-1111-1111-1111-111111111111","subscriptionId":"11111111-1111-1111-1111-111111111111","displayName":"shared","state":"Enabled"},
                  {"id":"/subscriptions/22222222-2222-2222-2222-222222222222","subscriptionId":"22222222-2222-2222-2222-222222222222","displayName":"shared","state":"Enabled"}
                ]}
                """));
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<ToolInputException>(() =>
            CreateService(client).CreateAsync(new("shared", "demo", "eastus"), TestContext.Current.CancellationToken));
    }

    private static ResourceGroupService CreateService(
        HttpClient client, string? cloud = null, Action<TokenRequestContext>? onRequest = null)
    {
        var provider = Substitute.For<IAzureTokenCredentialProvider>();
        provider.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(new TestTokenCredential(onRequest)));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("arm").Returns(client);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AzureAuth:Cloud"] = cloud })
            .Build();
        return new(provider, factory, AzureCloudSettings.Load(configuration));
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
