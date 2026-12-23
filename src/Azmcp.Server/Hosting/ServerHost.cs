using Azmcp.Server.Authentication;
using Azmcp.Server.Commands;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azmcp.Server.Services.Logging;
using Azmcp.Server.Services.Notifications;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Server;
using Serilog;
using Serilog.Debugging;
using Serilog.Events;

namespace Azmcp.Server.Hosting;

public static class ServerHost
{
    public static WebApplication CreateHttpApplication(ServerOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        ConfigureHttpUrls(builder, options);
        AddHttpServices(builder, options);
        var app = builder.Build();
        MapHttpEndpoints(app);
        return app;
    }

    internal static void ConfigureHttpUrls(
        WebApplicationBuilder builder,
        ServerOptions options,
        string? aspNetCorePort = null)
    {
        if (options.Urls is not null)
        {
            builder.WebHost.UseUrls(options.Urls);
            return;
        }

        if (!string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
        {
            return;
        }

        aspNetCorePort ??= Environment.GetEnvironmentVariable("ASPNETCORE_PORT");
        if (string.IsNullOrWhiteSpace(aspNetCorePort))
        {
            return;
        }

        if (!int.TryParse(aspNetCorePort, System.Globalization.CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            throw new ToolInputException("ASPNETCORE_PORT must be an integer between 1 and 65535.");
        }

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
    }

    public static void AddHttpServices(WebApplicationBuilder builder, ServerOptions options)
    {
        var cloud = AzureCloudSettings.Load(builder.Configuration);
        var entra = EntraSettings.Load(builder.Configuration, cloud);
        AddCommonServices(
            builder.Services,
            builder.Logging,
            options,
            cloud,
            builder.Configuration,
            IsolationSettings.Load(builder.Configuration));
        builder.Services.AddSingleton(entra);

        if (entra.UseOnBehalfOf)
        {
            builder.Services.AddSingleton<IAzureTokenCredentialProvider, OnBehalfOfTokenCredentialProvider>();
        }
        else
        {
            builder.Services.AddSingleton<IAzureTokenCredentialProvider, HostingEnvironmentTokenCredentialProvider>();
        }
        builder.Services.AddSingleton<IAzureAccessTokenProvider, AzureAccessTokenProvider>();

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
            jwt.TokenValidationParameters.ValidIssuers = entra.IsAzureChina
                ? [entra.Authority, $"{entra.Cloud.AuthorityHost.AbsoluteUri.TrimEnd('/')}/{entra.TenantId}/v2.0"]
                : [entra.Authority];
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.ValidateIssuerSigningKey = true;
        })
        .AddMcp(authentication =>
        {
            authentication.ResourceMetadataUri =
                new Uri(entra.Resource, "/.well-known/oauth-protected-resource/mcp");
            authentication.ResourceMetadata = new ProtectedResourceMetadata
            {
                Resource = entra.Resource.AbsoluteUri,
                AuthorizationServers = [entra.AuthorizationServer],
                ScopesSupported =
                [
                    $"api://{entra.ClientId}/{EntraSettings.RequiredScope}",
                    $"api://{entra.ClientId}/{EntraSettings.RequiredIsolationScope}"
                ],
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

    private static void AddCommonServices(
        IServiceCollection services,
        ILoggingBuilder logging,
        ServerOptions options,
        AzureCloudSettings cloud,
        IConfiguration configuration,
        IsolationSettings isolationSettings)
    {
        services.AddSingleton(options);
        services.AddSingleton(cloud);
        services.AddSingleton(isolationSettings);
        var logQueue = new PostgresLogQueue
        {
            Enabled = isolationSettings.Enabled && isolationSettings.LogToPostgres
        };
        services.AddSingleton(logQueue);
        services.AddSingleton<PostgresConnectionFactory>();
        services.AddSingleton<IPostgresLogWriter, PostgresLogWriter>();
        if (logQueue.Enabled)
        {
            services.AddHostedService<PostgresLogBackgroundService>();
        }

        services.AddSingleton<IIsolationCallerContext, HttpIsolationCallerContext>();
        services.AddSingleton<IIsolationService, IsolationService>();
        services.AddSingleton<IIsolationRepository, PostgresIsolationRepository>();
        services.AddSingleton<IArmResourceClient, ArmResourceClient>();
        services.AddSingleton<IsolationNotificationFactory>();
        services.AddSingleton<IAppServiceIsolationExecutor, AppServiceIsolationExecutor>();
        services.AddSingleton<IVirtualMachineIsolationExecutor, VirtualMachineIsolationExecutor>();
        services.AddSingleton<IIsolationOperationProcessor, IsolationOperationProcessor>();
        if (isolationSettings.Enabled && isolationSettings.WorkerEnabled && !options.ReadOnly)
        {
            services.AddHostedService<IsolationWorker>();
        }

        services.AddSingleton<INotificationTokenCredentialProvider, NotificationTokenCredentialProvider>();
        services.AddSingleton<INotificationAccessTokenProvider, NotificationAccessTokenProvider>();
        services.AddSingleton<IGraphMailSender, GraphMailSender>();
        services.AddSingleton<IIsolationNotificationRepository, PostgresNotificationRepository>();
        services.AddSingleton<NotificationOperationProcessor>();
        if (isolationSettings.Enabled
            && isolationSettings.Notification?.IsActive == true
            && !options.ReadOnly)
        {
            services.AddHostedService<NotificationWorker>();
        }

        services.AddSingleton<IsolateCommand>();
        services.AddSingleton<McpToolRouter>();
        services.AddSingleton<IConfigureOptions<McpServerOptions>, McpServerOptionsSetup>();
        services.AddHttpContextAccessor();
        services.AddHttpClient("arm").ConfigurePrimaryHttpMessageHandler(
            static () => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient("graph").ConfigurePrimaryHttpMessageHandler(
            static () => new HttpClientHandler { AllowAutoRedirect = false });
        ConfigureLogging(logging, configuration, cloud, logQueue);
    }

    private static void ConfigureLogging(
        ILoggingBuilder logging,
        IConfiguration configuration,
        AzureCloudSettings cloud,
        PostgresLogQueue logQueue)
    {
        logging.ClearProviders();
        SelfLog.Enable(Console.Error);
        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.Is(ParseSerilogLevel(configuration["Logging:LogLevel:Default"]))
            .Enrich.FromLogContext()
            .Enrich.WithProperty("ApplicationName", "azmcp-resource-quarantine")
            .Enrich.WithProperty(
                "EnvironmentName",
                configuration["DOTNET_ENVIRONMENT"] ?? configuration["ASPNETCORE_ENVIRONMENT"] ?? "Production")
            .Enrich.WithProperty("AzureAuthority", cloud.AuthorityHost.Host)
            .WriteTo.Console(
                outputTemplate:
                    "[{Timestamp:O} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}",
                standardErrorFromLevel: LogEventLevel.Verbose);
        foreach (var level in configuration.GetSection("Logging:LogLevel").GetChildren())
        {
            if (!level.Key.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                loggerConfiguration.MinimumLevel.Override(level.Key, ParseSerilogLevel(level.Value));
            }
        }

        if (logQueue.Enabled)
        {
            loggerConfiguration.WriteTo.Sink(
                new PostgresSerilogSink(
                    logQueue,
                    configuration["DOTNET_ENVIRONMENT"]
                        ?? configuration["ASPNETCORE_ENVIRONMENT"]
                        ?? "Production"));
        }

        logging.AddSerilog(loggerConfiguration.CreateLogger(), dispose: true);
    }

    private static LogEventLevel ParseSerilogLevel(string? value) =>
        value?.ToLowerInvariant() switch
        {
            "verbose" or "trace" => LogEventLevel.Verbose,
            "debug" => LogEventLevel.Debug,
            "warning" => LogEventLevel.Warning,
            "error" => LogEventLevel.Error,
            "critical" or "fatal" => LogEventLevel.Fatal,
            "none" => LogEventLevel.Fatal + 1,
            _ => LogEventLevel.Information
        };
}
