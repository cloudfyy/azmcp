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
using Azmcp.Server.Services.Logging;
using Azmcp.Server.Services.Notifications;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class HttpProtocolTests()
{
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("only-for-local-tests-not-a-production-signing-key"));
    private static string Issuer => $"https://login.microsoftonline.com/{AuthenticationTests.Tenant}/v2.0";

    [Fact]
    public void AppServiceAssignedUrlIsPreservedWithoutExplicitOverride()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration["urls"] = "http://127.0.0.1:7431";

        ServerHost.ConfigureHttpUrls(builder, new ServerOptions(null, false));

        Assert.Equal("http://127.0.0.1:7431", builder.Configuration["urls"]);
    }

    [Fact]
    public void AppServiceAssignedPortIsUsedWithoutConfiguredUrl()
    {
        var builder = WebApplication.CreateSlimBuilder();

        ServerHost.ConfigureHttpUrls(
            builder,
            new ServerOptions(null, false),
            "7431");

        Assert.Equal("http://127.0.0.1:7431", builder.Configuration["urls"]);
    }

    [Fact]
    public void InvalidAppServiceAssignedPortFailsExplicitly()
    {
        var builder = WebApplication.CreateSlimBuilder();

        Assert.Throws<ToolInputException>(() =>
            ServerHost.ConfigureHttpUrls(
                builder,
                new ServerOptions(null, false),
                "invalid"));
    }

    [Fact]
    public void ExplicitUrlOverridesConfiguredHostUrl()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration["urls"] = "http://127.0.0.1:7431";

        ServerHost.ConfigureHttpUrls(
            builder,
            new ServerOptions("http://127.0.0.1:5100", false));

        Assert.Equal("http://127.0.0.1:5100", builder.Configuration["urls"]);
    }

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
        ServerHost.AddHttpServices(builder, new(null, false));
        await using var app = builder.Build();
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger<IsolateCommand>().IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("Other").IsEnabled(LogLevel.Information));
        Assert.True(factory.CreateLogger("Other").IsEnabled(LogLevel.Warning));
    }

    [Fact]
    public async Task CoreServiceGraphResolvesWithoutCircularDependencies()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Entra:TenantId"] = AuthenticationTests.Tenant,
            ["Entra:ClientId"] = AuthenticationTests.Client,
            ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity",
            ["Mcp:Resource"] = "http://localhost/mcp"
        });
        ServerHost.AddHttpServices(builder, new(null, false));
        await using var app = builder.Build();

        var services = app.Services;
        Assert.NotNull(services.GetRequiredService<IAzureTokenCredentialProvider>());
        Assert.NotNull(services.GetRequiredService<IAzureAccessTokenProvider>());
        Assert.NotNull(services.GetRequiredService<INotificationTokenCredentialProvider>());
        Assert.NotNull(services.GetRequiredService<INotificationAccessTokenProvider>());
        Assert.NotNull(services.GetRequiredService<IArmResourceClient>());
        Assert.NotNull(services.GetRequiredService<IAppServiceIsolationExecutor>());
        Assert.NotNull(services.GetRequiredService<IVirtualMachineIsolationExecutor>());
        Assert.NotNull(services.GetRequiredService<IIsolationService>());
        Assert.NotNull(services.GetRequiredService<IIsolationOperationProcessor>());
        Assert.NotNull(services.GetRequiredService<IGraphMailSender>());
        Assert.NotNull(services.GetRequiredService<IIsolationNotificationRepository>());
        Assert.NotNull(services.GetRequiredService<NotificationOperationProcessor>());
        Assert.NotNull(services.GetRequiredService<PostgresConnectionFactory>());
        Assert.NotNull(services.GetRequiredService<IPostgresLogWriter>());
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
        ServerHost.AddHttpServices(builder, new(null, false));
        await using var app = builder.Build();

        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger<IsolateCommand>();

        Assert.False(logger.IsEnabled(LogLevel.Critical));
    }

    [Fact]
    public async Task AnonymousMcpIsRejectedAndMetadataIsDiscoverable()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(
            "resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"",
            response.Headers.WwwAuthenticate.ToString());
        using var metadata = await client.GetAsync(
            "/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("http://localhost/mcp", json.RootElement.GetProperty("resource").GetString());
    }

    [Fact]
    public async Task ChinaHttpUsesChinaIssuerAndAdvertisesIt()
    {
        var chinaIssuer = $"https://login.partner.microsoftonline.cn/{AuthenticationTests.Tenant}/v2.0";
        var legacyChinaIssuer = $"https://login.chinacloudapi.cn/{AuthenticationTests.Tenant}/v2.0";
        var chinaAuthorizationServer =
            $"https://login.partner.microsoftonline.cn/{AuthenticationTests.Tenant}/oauth21/2026-08";
        await using var app = await StartAsync(cloud: "AzureChina");
        using var client = app.GetTestClient();
        using var metadata = await client.GetAsync(
            "/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(chinaAuthorizationServer, json.RootElement.GetProperty("authorization_servers")[0].GetString());

        using var accepted = await client.SendAsync(Request(Token(issuer: chinaIssuer)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var legacyAccepted = await client.SendAsync(Request(Token(issuer: legacyChinaIssuer)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, legacyAccepted.StatusCode);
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

    [Theory]
    [InlineData(EntraSettings.RequiredRole, HttpStatusCode.OK)]
    [InlineData("unrelated", HttpStatusCode.Forbidden)]
    public async Task ServicePrincipalRequiresAssignedApplicationRole(
        string role,
        HttpStatusCode expectedStatus)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(
            Request(ApplicationToken(role)),
            TestContext.Current.CancellationToken);

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    [Fact]
    public async Task AuthorizedClientCanDiscoverToolAndSchema()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, tools.Count);
        var tool = Assert.Single(tools, item => item.Name == IsolateCommand.AppServiceToolName);
        Assert.Equal(5, tool.ProtocolTool.InputSchema.GetProperty("oneOf").GetArrayLength());
        Assert.True(tool.ProtocolTool.OutputSchema?.GetProperty("properties")
            .TryGetProperty("manualRollbackSteps", out _));
        Assert.True(tool.ProtocolTool.OutputSchema?.GetProperty("properties")
            .TryGetProperty("operations", out _));
        Assert.Contains(
            tools,
            item => item.Name == IsolateCommand.VirtualMachineToolName
                && item.ProtocolTool.Description?.Contains("Virtual Machine", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task EnabledHttpServerDiscoversAndRoutesIsolate()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(
            [IsolateCommand.AppServiceToolName, IsolateCommand.VirtualMachineToolName],
            tools.Select(tool => tool.Name));

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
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
    public async Task AuthorizedClientCanPreviewDirectResourceId()
    {
        const string resourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.Web/sites/app-test";
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(Arg.Any<IsolateOptions>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(new IsolateResult(
                "preview", "ready-for-confirmation", Guid.NewGuid(), resourceId,
                [], [], null, "confirm explicitly", []));
        await using var app = await StartAsync(isolationEnabled: true, isolationService: service);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
            new Dictionary<string, object?>
            {
                ["action"] = "preview",
                ["target"] = resourceId,
                ["ticket"] = "INC-42"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Target == resourceId),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task LegacyIsolateNameRemainsCallableForWebAndFunctionApps()
    {
        const string resourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.Web/sites/app-test";
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(new IsolateResult(
                "preview", "ready-for-confirmation", Guid.NewGuid(), resourceId,
                [], [], null, "confirm explicitly", []));
        await using var app = await StartAsync(isolationEnabled: true, isolationService: service);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var listedTools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(listedTools, tool => tool.Name == IsolateCommand.LegacyAppServiceToolName);

        var result = await mcp.CallToolAsync(
            IsolateCommand.LegacyAppServiceToolName,
            new Dictionary<string, object?>
            {
                ["action"] = "preview",
                ["target"] = resourceId,
                ["ticket"] = "INC-LEGACY-42"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Target == resourceId),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task AuthorizedClientCanRouteVirtualMachineTool()
    {
        const string resourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm-test";
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(new IsolateResult(
                "preview", "ready-for-confirmation", Guid.NewGuid(), resourceId,
                [], [], null, "confirm explicitly", []));
        await using var app = await StartAsync(isolationEnabled: true, isolationService: service);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var result = await mcp.CallToolAsync(
            IsolateCommand.VirtualMachineToolName,
            new Dictionary<string, object?>
            {
                ["action"] = "preview",
                ["target"] = resourceId,
                ["ticket"] = "INC-VM-42"
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Target == resourceId),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.VirtualMachine);
    }

    [Fact]
    public async Task QueryReturnsSerializableOperationRows()
    {
        const string resourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.Web/sites/app-test";
        var operationId = Guid.NewGuid();
        var service = Substitute.For<IIsolationService>();
        service.ExecuteAsync(Arg.Any<IsolateOptions>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(new IsolateResult(
                "query",
                "query-results",
                null,
                resourceId,
                [],
                [],
                null,
                "Found 1 isolation operation(s).",
                [],
                Operations:
                [
                    new IsolationOperationSummary(
                        operationId,
                        resourceId,
                        null,
                        resourceId,
                        "INC-42",
                        IsolationOperationStatus.Queued,
                        true,
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow.AddMinutes(10),
                        DateTimeOffset.UtcNow,
                        null,
                        null,
                        null,
                        0,
                        null,
                        null)
                ]));
        await using var app = await StartAsync(isolationEnabled: true, isolationService: service);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
            new Dictionary<string, object?>
            {
                ["action"] = "query",
                ["target"] = resourceId,
                ["limit"] = 10
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        var row = Assert.Single(
            result.StructuredContent?.GetProperty("operations").EnumerateArray().ToArray()!);
        Assert.Equal(operationId, row.GetProperty("operationId").GetGuid());
        Assert.True(row.GetProperty("cancellable").GetBoolean());
        await service.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options =>
                options.Action == "query"
                && options.Target == resourceId
                && options.Limit == 10),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task BaseMcpPermissionDoesNotDiscoverIsolate()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        var tools = await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(tools);
    }

    [Fact]
    public async Task UnsupportedElicitationReturnsExplicitApprovalFallback()
    {
        var operationId = Guid.NewGuid();
        var digest = new string('a', 64);
        var isolation = Substitute.For<IIsolationService>();
        isolation.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(ApprovalRequired(operationId, digest));
        await using var app = await StartAsync(
            isolationEnabled: true,
            isolationService: isolation);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
            ConfirmArguments(operationId, digest),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("ApprovalRequired", result.StructuredContent?.GetProperty("status").GetString());
        await isolation.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Confirmation == null),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task SupportedElicitationQueuesOnlyAfterUserAcceptance()
    {
        var operationId = Guid.NewGuid();
        var digest = new string('a', 64);
        var elicitationCalled = false;
        string? elicitationMessage = null;
        var isolation = Substitute.For<IIsolationService>();
        isolation.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(call =>
                call.Arg<IsolateOptions>().Confirmation is null
                    ? Task.FromResult(ApprovalRequired(operationId, digest))
                    : Task.FromResult(Queued(operationId)));
        await using var app = await StartAsync(
            isolationEnabled: true,
            isolationService: isolation);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(
            client,
            includeIsolationPermission: true,
            elicitationHandler: (request, _) =>
            {
                elicitationCalled = true;
                elicitationMessage = request?.Message;
                return new ValueTask<ElicitResult>(
                    new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement>
                        {
                            ["approve"] = JsonSerializer.SerializeToElement(true)
                        }
                    });
            });

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
            ConfirmArguments(operationId, digest),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(elicitationCalled);
        Assert.Equal(
            string.Join(
                "\n",
                "Review the isolation change before approving.",
                "",
                $"Operation: {operationId:D}",
                "Target: /subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test",
                "",
                "Change: properties.publicNetworkAccess",
                "  Enabled -> Disabled",
                $"Plan digest: {digest}",
                "",
                "Approving queues this operation for asynchronous execution.",
                "No automatic rollback will be performed."),
            elicitationMessage);
        Assert.Equal(IsolationOperationStatus.Queued, result.StructuredContent?.GetProperty("status").GetString());
        await isolation.Received(2).ExecuteAsync(
            Arg.Any<IsolateOptions>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
        await isolation.Received(1).ExecuteAsync(
            Arg.Is<IsolateOptions>(options =>
                options.Confirmation == $"APPROVE {operationId:D} {digest}"),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task ElicitationDeclineDoesNotQueueOperation()
    {
        var operationId = Guid.NewGuid();
        var digest = new string('a', 64);
        var isolation = Substitute.For<IIsolationService>();
        isolation.ExecuteAsync(
                Arg.Any<IsolateOptions>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>())
            .Returns(ApprovalRequired(operationId, digest));
        await using var app = await StartAsync(
            isolationEnabled: true,
            isolationService: isolation);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(
            client,
            includeIsolationPermission: true,
            elicitationHandler: (_, _) => new ValueTask<ElicitResult>(
                new ElicitResult
                {
                    Action = "decline"
                }));

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
            ConfirmArguments(operationId, digest),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ApprovalDeclined", result.StructuredContent?.GetProperty("status").GetString());
        await isolation.Received(2).ExecuteAsync(
            Arg.Is<IsolateOptions>(options => options.Confirmation == null),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            IsolationTargetType.AppService);
    }

    [Fact]
    public async Task ReadOnlyDiscoveryDoesNotExposeWriteTool()
    {
        await using var app = await StartAsync(readOnly: true, isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client);

        Assert.Empty(await mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.DoesNotContain(
            app.Services.GetServices<IHostedService>(),
            service => service is IsolationWorker);
    }

    [Fact]
    public async Task EmptyRecipientsDoNotRegisterNotificationWorker()
    {
        await using var app = await StartAsync(isolationEnabled: true);

        Assert.DoesNotContain(
            app.Services.GetServices<IHostedService>(),
            service => service is NotificationWorker);
    }

    [Fact]
    public async Task AuthorizedClientCanCallToolWithoutContactingAzure()
    {
        await using var app = await StartAsync(isolationEnabled: true);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true);

        var result = await mcp.CallToolAsync(
            IsolateCommand.AppServiceToolName,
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

    private static async Task<WebApplication> StartAsync(
        bool readOnly = false,
        string cloud = "AzurePublic",
        bool isolationEnabled = false,
        IIsolationService? isolationService = null)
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
                ["Isolation:WorkerEnabled"] = "false",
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
        ServerHost.AddHttpServices(builder, new(null, readOnly));
        if (isolationEnabled)
        {
            if (isolationService is null)
            {
                isolationService = Substitute.For<IIsolationService>();
                isolationService.ExecuteAsync(
                        Arg.Any<IsolateOptions>(),
                        Arg.Any<string>(),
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
            }

            builder.Services.AddSingleton(isolationService);
        }
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
        {
            var issuer = cloud == "AzureChina"
                ? $"https://login.partner.microsoftonline.cn/{AuthenticationTests.Tenant}/v2.0"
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
        bool includeIsolationPermission = false,
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicitationHandler = null)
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
        var clientOptions = elicitationHandler is null
            ? null
            : new McpClientOptions
            {
                ProtocolVersion = "2026-07-28",
                Capabilities = new ClientCapabilities
                {
                    Elicitation = new ElicitationCapability
                    {
                        Form = new FormElicitationCapability()
                    }
                },
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = elicitationHandler
                }
            };
        return McpClient.CreateAsync(
            transport,
            clientOptions,
            loggerFactory: null,
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private static Dictionary<string, object?> ConfirmArguments(Guid operationId, string digest) =>
        new()
        {
            ["action"] = "confirm",
            ["operationId"] = operationId,
            ["planDigest"] = digest
        };

    private static IsolateResult ApprovalRequired(Guid operationId, string digest) =>
        new(
            "confirm",
            "ApprovalRequired",
            operationId,
            "20.10.20.30",
            [],
            [],
            new IsolationPreviewPlan(
                operationId,
                Guid.NewGuid(),
                "20.10.20.30",
                "INC-42",
                "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test",
                "properties.publicNetworkAccess",
                "Enabled",
                "Disabled",
                new string('b', 64),
                digest,
                DateTimeOffset.UtcNow.AddMinutes(10),
                ["az rest --method patch --url 'restore'"]),
            $"Confirm with: APPROVE {operationId:D} {digest}",
            ["az rest --method patch --url 'restore'"]);

    private static IsolateResult Queued(Guid operationId) =>
        new(
            "confirm",
            IsolationOperationStatus.Queued,
            operationId,
            "20.10.20.30",
            [],
            [],
            null,
            "Queued.",
            ["az rest --method patch --url 'restore'"],
            QueuedAt: DateTimeOffset.UtcNow);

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

    private static string ApplicationToken(string role)
    {
        var token = new JwtSecurityToken(
            Issuer,
            AuthenticationTests.Client,
            [
                new Claim("tid", AuthenticationTests.Tenant),
                new Claim("oid", "44444444-4444-4444-4444-444444444444"),
                new Claim("idtyp", "app"),
                new Claim("roles", role)
            ],
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
