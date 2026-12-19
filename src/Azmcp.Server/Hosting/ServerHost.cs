using Azmcp.Server.Authentication;
using Azmcp.Server.Commands;
using Azmcp.Server.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Server;

namespace Azmcp.Server.Hosting;

public static class ServerHost
{
    public static IHost CreateStdioHost(ServerOptions options)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        ConfigureLogging(builder.Logging);
        AddCommonServices(builder.Services, options, AzureCloudSettings.Load(builder.Configuration));
        builder.Services.AddSingleton<IAzureTokenCredentialProvider, HostingEnvironmentTokenCredentialProvider>();
        builder.Services.AddMcpServer().WithStdioServerTransport();
        return builder.Build();
    }

    public static WebApplication CreateHttpApplication(ServerOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.WebHost.UseUrls(options.Urls ?? "http://localhost:5000");
        AddHttpServices(builder, options);
        var app = builder.Build();
        MapHttpEndpoints(app);
        return app;
    }

    public static void AddHttpServices(WebApplicationBuilder builder, ServerOptions options)
    {
        var cloud = AzureCloudSettings.Load(builder.Configuration);
        var entra = EntraSettings.Load(builder.Configuration, cloud);
        ConfigureLogging(builder.Logging);
        AddCommonServices(builder.Services, options, cloud);
        builder.Services.AddSingleton(entra);
        builder.Services.AddHttpContextAccessor();

        if (entra.UseOnBehalfOf)
        {
            builder.Services.AddSingleton<IAzureTokenCredentialProvider, OnBehalfOfTokenCredentialProvider>();
        }
        else
        {
            builder.Services.AddSingleton<IAzureTokenCredentialProvider, HostingEnvironmentTokenCredentialProvider>();
        }

        builder.Services.AddAuthentication(authentication =>
        {
            authentication.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            authentication.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(jwt =>
        {
            jwt.Authority = entra.Authority;
            jwt.Audience = entra.ClientId;
            jwt.MapInboundClaims = false;
            jwt.SaveToken = true;
            jwt.RequireHttpsMetadata = true;
            jwt.TokenValidationParameters.ValidateIssuer = true;
            jwt.TokenValidationParameters.ValidIssuer = entra.Authority;
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.ValidateIssuerSigningKey = true;
        })
        .AddMcp(authentication =>
        {
            authentication.ResourceMetadataUri = new Uri("/.well-known/oauth-protected-resource/mcp", UriKind.Relative);
            authentication.ResourceMetadata = new ProtectedResourceMetadata
            {
                Resource = entra.Resource.AbsoluteUri,
                AuthorizationServers = [entra.Authority],
                ScopesSupported = [$"api://{entra.ClientId}/{EntraSettings.RequiredScope}"],
                BearerMethodsSupported = ["header"]
            };
        });

        builder.Services.AddAuthorizationBuilder().AddPolicy("McpAccess", policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => EntraSettings.HasToolPermission(context.User));
        });
        builder.Services.AddHealthChecks();
        builder.Services.AddMcpServer().WithHttpTransport(transport => transport.Stateless = true);
    }

    public static void MapHttpEndpoints(WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcp("/mcp").RequireAuthorization("McpAccess");
        app.MapHealthChecks("/health").AllowAnonymous();
    }

    private static void AddCommonServices(IServiceCollection services, ServerOptions options, AzureCloudSettings cloud)
    {
        services.AddSingleton(options);
        services.AddSingleton(cloud);
        services.AddSingleton<ResourceGroupCreateCommand>();
        services.AddSingleton<IResourceGroupService, ResourceGroupService>();
        services.AddSingleton<IConfigureOptions<McpServerOptions>, McpServerOptionsSetup>();
        services.AddHttpClient("arm").ConfigurePrimaryHttpMessageHandler(
            static () => new HttpClientHandler { AllowAutoRedirect = false });
    }

    private static void ConfigureLogging(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    }
}
