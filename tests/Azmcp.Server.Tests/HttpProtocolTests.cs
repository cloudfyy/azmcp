using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Commands;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class HttpProtocolTests()
{
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("only-for-local-tests-not-a-production-signing-key"));
    private static string Issuer => $"https://login.microsoftonline.com/{AuthenticationTests.Tenant}/v2.0";

    [Fact]
    public async Task LoggingLevelsFollowConfiguredCategoryOverrides()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Entra:TenantId"] = AuthenticationTests.Tenant,
            ["Entra:ClientId"] = AuthenticationTests.Client,
            ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity",
            ["Mcp:Resource"] = "http://localhost/mcp",
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Azmcp"] = "Information"
        });
        ServerHost.AddHttpServices(builder, new("http", null, false));
        await using var app = builder.Build();
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger<ResourceGroupCreateCommand>().IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("Other").IsEnabled(LogLevel.Information));
        Assert.True(factory.CreateLogger("Other").IsEnabled(LogLevel.Warning));
    }

    [Fact]
    public async Task NoneLoggingLevelSuppressesAllSeverities()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Entra:TenantId"] = AuthenticationTests.Tenant,
            ["Entra:ClientId"] = AuthenticationTests.Client,
            ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity",
            ["Mcp:Resource"] = "http://localhost/mcp",
            ["Logging:LogLevel:Default"] = "None"
        });
        ServerHost.AddHttpServices(builder, new("http", null, false));
        await using var app = builder.Build();

        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger<ResourceGroupCreateCommand>();

        Assert.False(logger.IsEnabled(LogLevel.Critical));
    }

    [Fact]
    public async Task AnonymousMcpIsRejectedAndMetadataIsDiscoverable()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("resource_metadata", response.Headers.WwwAuthenticate.ToString());
        using var metadata = await client.GetAsync(
            "/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("http://localhost/mcp", json.RootElement.GetProperty("resource").GetString());
    }

    [Fact]
    public async Task ChinaHttpUsesChinaIssuerAndAdvertisesIt()
    {
        var chinaIssuer = $"https://login.chinacloudapi.cn/{AuthenticationTests.Tenant}/v2.0";
        await using var app = await StartAsync(cloud: "AzureChina");
        using var client = app.GetTestClient();
        using var metadata = await client.GetAsync(
            "/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(chinaIssuer, json.RootElement.GetProperty("authorization_servers")[0].GetString());

        using var accepted = await client.SendAsync(Request(Token(issuer: chinaIssuer)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var rejected = await client.SendAsync(Request(Token()), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task InvalidOrInsufficientTokensCannotAccessMcp(bool wrongAudience, bool hasScope)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var request = Request(Token(hasScope, wrongAudience));
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(wrongAudience ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AuthorizedClientCanDiscoverToolAndSchema()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        var tool = Assert.Single(await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ResourceGroupCreateCommand.ToolName, tool.Name);
        Assert.True(tool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("resourceGroup", out _));
        Assert.True(tool.ProtocolTool.OutputSchema?.GetProperty("properties").TryGetProperty("created", out _));
    }

    [Fact]
    public async Task EnabledHttpServerDiscoversAndRoutesIsolate()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(tools, tool => tool.Name == ResourceGroupCreateCommand.ToolName);
        Assert.Contains(tools, tool => tool.Name == IsolateCommand.ToolName);

        var result = await mcp.CallToolAsync(
            IsolateCommand.ToolName,
            new Dictionary<string, object?>
            {
                ["action"] = "preview",
                ["target"] = "20.10.20.30",
                ["ticket"] = "INC-42"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("ready-for-confirmation", result.StructuredContent?.GetProperty("status").GetString());
    }

    [Fact]
    public async Task BaseMcpPermissionDoesNotDiscoverIsolate()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([ResourceGroupCreateCommand.ToolName], tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task ReadOnlyDiscoveryDoesNotExposeWriteTool()
    {
        await using var app = await StartAsync(readOnly: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        Assert.Empty(await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuthorizedClientCanCallToolWithoutContactingAzure()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        var result = await mcp.CallToolAsync(
            ResourceGroupCreateCommand.ToolName,
            new Dictionary<string, object?>
            {
                ["subscription"] = "test",
                ["resourceGroup"] = "demo",
                ["location"] = "eastus"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.True(result.StructuredContent?.GetProperty("created").GetBoolean());
    }

    private static async Task<WebApplication> StartAsync(
        bool readOnly = false,
        string cloud = "AzurePublic",
        bool isolationEnabled = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Entra:TenantId"] = AuthenticationTests.Tenant,
            ["Entra:ClientId"] = AuthenticationTests.Client,
            ["AzureAuth:Cloud"] = cloud,
            ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity",
            ["Mcp:Resource"] = "http://localhost/mcp"
        });
        if (isolationEnabled)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Isolation:Enabled"] = "true",
                ["Isolation:LogToPostgres"] = "false",
                ["Isolation:PostgresHost"] = "postgres.example.test",
                ["Isolation:PostgresUsername"] = "control-principal",
                ["Isolation:ProtectedResourceIds:0"] =
                    "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Automation/automationAccounts/aa-scanner",
                ["Isolation:ProtectedResourceIds:1"] =
                    "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.DBforPostgreSQL/flexibleServers/psql-inventory",
                ["Isolation:ProtectedResourceIds:2"] =
                    "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"
            });
        }
        ServerHost.AddHttpServices(builder, new("http", null, readOnly));
        var service = Substitute.For<IResourceGroupService>();
        service.CreateAsync(Arg.Any<ResourceGroupCreateOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ResourceGroupCreateResult("/subscriptions/test/resourceGroups/demo", "demo", "eastus", true));
        builder.Services.AddSingleton(service);
        if (isolationEnabled)
        {
            var isolation = Substitute.For<IIsolationService>();
            isolation.ExecuteAsync(
                    Arg.Any<IsolateOptions>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>())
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
            builder.Services.AddSingleton(isolation);
        }
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
        {
            var issuer = cloud == "AzureChina"
                ? $"https://login.chinacloudapi.cn/{AuthenticationTests.Tenant}/v2.0"
                : Issuer;
            var metadata = new OpenIdConnectConfiguration { Issuer = issuer };
            metadata.SigningKeys.Add(SigningKey);
            jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
            jwt.TokenValidationParameters.IssuerSigningKey = SigningKey;
        });
        var app = builder.Build();
        ServerHost.MapHttpEndpoints(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static HttpRequestMessage Request(string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """
                {"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":{
                  "io.modelcontextprotocol/protocolVersion":"2026-07-28",
                  "io.modelcontextprotocol/clientCapabilities":{},
                  "io.modelcontextprotocol/clientInfo":{"name":"azmcp-tests","version":"1.0"}}}}
                """,
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/list");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static Task<McpClient> ConnectAsync(
        HttpClient client,
        bool includeIsolationPermission = false)
    {
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token(includeIsolationPermission: includeIsolationPermission));
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri("http://localhost/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            },
            client,
            loggerFactory: null,
            ownsHttpClient: false);
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static string Token(
        bool hasScope = true,
        bool wrongAudience = false,
        string? issuer = null,
        bool includeIsolationPermission = false)
    {
        var token = new JwtSecurityToken(
            issuer ?? Issuer,
            wrongAudience ? AuthenticationTests.Tenant : AuthenticationTests.Client,
            [
                new Claim("tid", AuthenticationTests.Tenant),
                new Claim("oid", "33333333-3333-3333-3333-333333333333"),
                new Claim("scp",
                    hasScope
                        ? includeIsolationPermission
                            ? $"{EntraSettings.RequiredScope} {EntraSettings.RequiredIsolationScope}"
                            : EntraSettings.RequiredScope
                        : "unrelated")
            ],
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
