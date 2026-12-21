using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using System.Text.RegularExpressions;

namespace Azmcp.Server.Services;

public sealed record IsolationSettings(
    bool Enabled,
    string PostgresHost,
    string PostgresDatabase,
    string PostgresUsername,
    string ArmApiVersion,
    TimeSpan MaxInventoryAge,
    TimeSpan PreviewLifetime,
    string[] ProtectedResourceIds,
    bool LogToPostgres = true,
    bool WorkerEnabled = true,
    int WorkerPollIntervalSeconds = 2,
    int WorkerLeaseDurationSeconds = 120,
    int WorkerMaxAttempts = 3,
    int WorkerRetryBaseSeconds = 5,
    int WorkerRetryMaxSeconds = 60)
{
    private static readonly Regex ApiVersionPattern =
        new(@"^\d{4}-\d{2}-\d{2}(-preview)?$", RegexOptions.CultureInvariant);

    public static IsolationSettings Load(IConfiguration configuration)
    {
        var enabled = bool.TryParse(configuration["Isolation:Enabled"], out var parsed) && parsed;
        var host = configuration["Isolation:PostgresHost"]?.Trim() ?? string.Empty;
        var database = configuration["Isolation:PostgresDatabase"]?.Trim() ?? "inventory";
        var username = configuration["Isolation:PostgresUsername"]?.Trim() ?? string.Empty;
        var apiVersion = configuration["Isolation:ArmApiVersion"]?.Trim() ?? "2024-04-01";
        var maxAgeMinutes = ReadPositiveInt(configuration, "Isolation:MaxInventoryAgeMinutes", 60);
        var previewMinutes = ReadPositiveInt(configuration, "Isolation:PreviewLifetimeMinutes", 10);
        var protectedResources = configuration.GetSection("Isolation:ProtectedResourceIds")
            .GetChildren()
            .Select(child => child.Value)
            .Concat([configuration["Isolation:ProtectedResourceIds"]])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(AzureResourceId.Normalize)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var settings = new IsolationSettings(
            enabled,
            host,
            database,
            username,
            apiVersion,
            TimeSpan.FromMinutes(maxAgeMinutes),
            TimeSpan.FromMinutes(previewMinutes),
            protectedResources,
            ReadBoolean(configuration, "Isolation:LogToPostgres", true),
            ReadBoolean(configuration, "Isolation:WorkerEnabled", true),
            ReadPositiveInt(configuration, "Isolation:WorkerPollIntervalSeconds", 2),
            ReadPositiveInt(configuration, "Isolation:WorkerLeaseDurationSeconds", 120),
            ReadPositiveInt(configuration, "Isolation:WorkerMaxAttempts", 3),
            ReadPositiveInt(configuration, "Isolation:WorkerRetryBaseSeconds", 5),
            ReadPositiveInt(configuration, "Isolation:WorkerRetryMaxSeconds", 60));
        settings.Validate(configuration["AzureAuth:Strategy"]);
        return settings;
    }

    public bool IsProtectedResource(string resourceId) =>
        ProtectedResourceIds.Contains(AzureResourceId.Normalize(resourceId), StringComparer.Ordinal);

    public void Validate(string? authenticationStrategy)
    {
        if (!Enabled)
        {
            return;
        }

        if (!string.Equals(authenticationStrategy ?? "HostingEnvironmentIdentity", "HostingEnvironmentIdentity",
                StringComparison.Ordinal))
        {
            throw new ToolInputException(
                "Isolation requires AzureAuth__Strategy=HostingEnvironmentIdentity so the control identity owns the write.");
        }

        if (string.IsNullOrWhiteSpace(PostgresHost)
            || string.IsNullOrWhiteSpace(PostgresDatabase)
            || string.IsNullOrWhiteSpace(PostgresUsername)
            || string.IsNullOrWhiteSpace(ArmApiVersion)
            || ProtectedResourceIds.Length == 0)
        {
            throw new ToolInputException(
                "Enabled isolation requires PostgresHost, PostgresDatabase, PostgresUsername, ArmApiVersion, and protected control-plane resource IDs.");
        }

        if (ProtectedResourceIds.Any(resourceId => !AzureResourceId.TryValidateArmResource(resourceId)))
        {
            throw new ToolInputException("Isolation protected resource entries must be exact Azure resource IDs.");
        }

        if (!ProtectedResourceIds.Any(id =>
                id.Contains("/providers/microsoft.automation/automationaccounts/", StringComparison.OrdinalIgnoreCase))
            || !ProtectedResourceIds.Any(id =>
                id.Contains("/providers/microsoft.dbforpostgresql/flexibleservers/", StringComparison.OrdinalIgnoreCase))
            || !ProtectedResourceIds.Any(AzureResourceId.TryValidateAppServiceSite))
        {
            throw new ToolInputException(
                "Isolation protected resources must include the Automation Account, PostgreSQL Flexible Server, and control App Service.");
        }

        if (!ApiVersionPattern.IsMatch(ArmApiVersion))
        {
            throw new ToolInputException("Isolation:ArmApiVersion must be an Azure ARM date version.");
        }

        if (WorkerRetryBaseSeconds > WorkerRetryMaxSeconds)
        {
            throw new ToolInputException(
                "Isolation:WorkerRetryBaseSeconds must not exceed Isolation:WorkerRetryMaxSeconds.");
        }
    }

    private static int ReadPositiveInt(IConfiguration configuration, string key, int defaultValue)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return defaultValue;
        }

        return int.TryParse(text, out var value) && value is > 0 and <= 1440
            ? value
            : throw new ToolInputException($"{key} must be an integer between 1 and 1440.");
    }

    private static bool ReadBoolean(
        IConfiguration configuration,
        string key,
        bool defaultValue)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return defaultValue;
        }

        return bool.TryParse(text, out var value)
            ? value
            : throw new ToolInputException($"{key} must be true or false.");
    }
}
