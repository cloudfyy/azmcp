using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using System.Net.Mail;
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
    int WorkerRetryMaxSeconds = 60,
    NotificationSettings? Notification = null,
    string ComputeArmApiVersion = "2024-07-01",
    string NetworkArmApiVersion = "2024-05-01",
    string[]? GatewayWafPolicyIds = null,
    string GatewayWafArmApiVersion = "2024-05-01")
{
    public bool GatewayWafEnabled => Enabled && GatewayWafPolicyIds is { Length: > 0 };

    public void EnsureGatewayWafPolicyAllowed(string policyId)
    {
        EnsureCanIsolate(policyId);
        if (!GatewayWafEnabled || !GatewayWafPolicyIds!.Any(id =>
                AzureResourceId.Normalize(id) == AzureResourceId.Normalize(policyId)))
        {
            throw new ToolInputException("The WAF policy is not enabled for hostname isolation.", 403);
        }
    }
    private static readonly Regex ApiVersionPattern =
        new(@"^\d{4}-\d{2}-\d{2}(-preview)?$", RegexOptions.CultureInvariant);

    public static IsolationSettings Load(IConfiguration configuration)
    {
        var enabled = bool.TryParse(configuration["Isolation:Enabled"], out var parsed) && parsed;
        var host = configuration["Isolation:PostgresHost"]?.Trim() ?? string.Empty;
        var database = configuration["Isolation:PostgresDatabase"]?.Trim() ?? "inventory";
        var username = configuration["Isolation:PostgresUsername"]?.Trim() ?? string.Empty;
        var apiVersion = configuration["Isolation:ArmApiVersion"]?.Trim() ?? "2024-04-01";
        var computeApiVersion =
            configuration["Isolation:ComputeArmApiVersion"]?.Trim() ?? "2024-07-01";
        var networkApiVersion =
            configuration["Isolation:NetworkArmApiVersion"]?.Trim() ?? "2024-05-01";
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
            ReadPositiveInt(configuration, "Isolation:WorkerRetryMaxSeconds", 60),
            NotificationSettings.Load(configuration),
            computeApiVersion,
            networkApiVersion,
            configuration.GetSection("Isolation:GatewayWafPolicyIds").GetChildren()
                .Select(child => child.Value ?? string.Empty).ToArray(),
            configuration["Isolation:GatewayWafArmApiVersion"]?.Trim() ?? "2024-05-01");
        settings.Validate(configuration["AzureAuth:Strategy"]);
        return settings;
    }

    public bool IsProtectedResource(string resourceId)
    {
        var normalizedResourceId = AzureResourceId.Normalize(resourceId);
        return ProtectedResourceIds.Any(
            protectedResourceId =>
                AzureResourceId.Normalize(protectedResourceId).Equals(
                    normalizedResourceId,
                    StringComparison.Ordinal));
    }

    public string? GetProtectionViolation(string resourceId) =>
        IsProtectedResource(resourceId)
            ? "The requested resource is protected control-plane infrastructure and cannot be isolated."
            : null;

    public void EnsureCanIsolate(string resourceId)
    {
        if (GetProtectionViolation(resourceId) is { } violation)
        {
            throw new ToolInputException(violation, 403);
        }
    }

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

        if (GatewayWafPolicyIds?.Any(id => !AzureResourceId.TryValidateGatewayWafPolicy(id)
                || IsProtectedResource(id)) == true)
        {
            throw new ToolInputException("GatewayWafPolicyIds must contain exact, unprotected Application Gateway WAF Policy IDs.");
        }

        if (!ProtectedResourceIds.Any(id =>
                id.Contains("/providers/microsoft.automation/automationaccounts/", StringComparison.OrdinalIgnoreCase))
            || !ProtectedResourceIds.Any(id =>
                id.Contains("/providers/microsoft.dbforpostgresql/flexibleservers/", StringComparison.OrdinalIgnoreCase))
            || !ProtectedResourceIds.Any(AzureResourceId.TryValidateWebSite))
        {
            throw new ToolInputException(
                "Isolation protected resources must include the Automation Account, PostgreSQL Flexible Server, and control App Service.");
        }

        if (!ApiVersionPattern.IsMatch(ArmApiVersion)
            || !ApiVersionPattern.IsMatch(ComputeArmApiVersion)
            || !ApiVersionPattern.IsMatch(NetworkArmApiVersion)
            || !ApiVersionPattern.IsMatch(GatewayWafArmApiVersion))
        {
            throw new ToolInputException(
                "Isolation ARM API version settings must be Azure ARM date versions.");
        }

        if (WorkerRetryBaseSeconds > WorkerRetryMaxSeconds)
        {
            throw new ToolInputException(
                "Isolation:WorkerRetryBaseSeconds must not exceed Isolation:WorkerRetryMaxSeconds.");
        }
    }

    internal static int ReadPositiveInt(IConfiguration configuration, string key, int defaultValue)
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

    internal static bool ReadBoolean(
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

public sealed record NotificationSettings(
    bool Enabled,
    string ManagedIdentityClientId,
    string SenderUserId,
    string[] RecipientAddresses,
    string SubjectPrefix,
    string[] TerminalStatuses,
    bool SaveToSentItems,
    int WorkerPollIntervalSeconds,
    int WorkerLeaseDurationSeconds,
    int WorkerMaxAttempts,
    int WorkerRetryBaseSeconds,
    int WorkerRetryMaxSeconds)
{
    public bool IsActive => Enabled && RecipientAddresses.Length > 0;

    public static NotificationSettings Load(IConfiguration configuration)
    {
        var recipients = ReadList(
            configuration,
            "Isolation:Notification:RecipientAddresses",
            alternateKey: "Isolation:Notification:Recipients");
        var statuses = ReadList(
            configuration,
            "Isolation:Notification:TerminalStatuses",
            alternateKey: "Isolation:Notification:Statuses");
        var settings = new NotificationSettings(
            IsolationSettings.ReadBoolean(configuration, "Isolation:Notification:Enabled", false),
            configuration["Isolation:Notification:ManagedIdentityClientId"]?.Trim() ?? string.Empty,
            configuration["Isolation:Notification:SenderUserId"]?.Trim() ?? string.Empty,
            recipients,
            configuration["Isolation:Notification:SubjectPrefix"]?.Trim() ?? "[Emergency Isolation]",
            statuses.Length > 0
                ? statuses
                :
                [
                    IsolationOperationStatus.Isolated,
                    IsolationOperationStatus.Failed,
                    IsolationOperationStatus.ManualRequired
                ],
            IsolationSettings.ReadBoolean(configuration, "Isolation:Notification:SaveToSentItems", false),
            IsolationSettings.ReadPositiveInt(
                configuration, "Isolation:Notification:WorkerPollIntervalSeconds", 5),
            IsolationSettings.ReadPositiveInt(
                configuration, "Isolation:Notification:WorkerLeaseDurationSeconds", 120),
            IsolationSettings.ReadPositiveInt(
                configuration, "Isolation:Notification:WorkerMaxAttempts", 5),
            IsolationSettings.ReadPositiveInt(
                configuration, "Isolation:Notification:WorkerRetryBaseSeconds", 10),
            IsolationSettings.ReadPositiveInt(
                configuration, "Isolation:Notification:WorkerRetryMaxSeconds", 600));
        settings.Validate();
        return settings;
    }

    public bool Includes(string status) =>
        TerminalStatuses.Contains(status, StringComparer.Ordinal);

    public void Validate()
    {
        if (!IsActive)
        {
            return;
        }

        if (!IsSenderIdentifier(SenderUserId))
        {
            throw new ToolInputException(
                "Isolation notification requires a sender user UPN/email address or object ID.");
        }

        if (!string.IsNullOrWhiteSpace(ManagedIdentityClientId)
            && (!Guid.TryParseExact(ManagedIdentityClientId, "D", out var identityClientId)
                || identityClientId == Guid.Empty))
        {
            throw new ToolInputException(
                "Isolation notification managed identity client ID must be a nonempty UUID.");
        }

        if (RecipientAddresses.Length > 50)
        {
            throw new ToolInputException("Isolation notification supports at most 50 recipients.");
        }

        if (RecipientAddresses.Any(address => !IsEmailAddress(address)))
        {
            throw new ToolInputException(
                "Isolation notification recipients must be valid SMTP addresses for users or mail-enabled groups.");
        }

        var terminalStatuses = new[]
        {
            IsolationOperationStatus.Isolated,
            IsolationOperationStatus.Failed,
            IsolationOperationStatus.ManualRequired
        };
        if (TerminalStatuses.Length == 0
            || TerminalStatuses.Any(status =>
                !terminalStatuses.Contains(status, StringComparer.Ordinal)))
        {
            throw new ToolInputException(
                "Isolation notification terminal statuses must be Isolated, Failed, or ManualRequired.");
        }

        if (SubjectPrefix.Length > 100 || SubjectPrefix.Any(char.IsControl))
        {
            throw new ToolInputException(
                "Isolation notification subject prefix must contain at most 100 non-control characters.");
        }

        if (WorkerRetryBaseSeconds > WorkerRetryMaxSeconds)
        {
            throw new ToolInputException(
                "Isolation:Notification:WorkerRetryBaseSeconds must not exceed WorkerRetryMaxSeconds.");
        }
    }

    private static string[] ReadList(
        IConfiguration configuration,
        string key,
        string alternateKey)
    {
        var section = configuration.GetSection(key);
        var values = section.GetChildren()
            .Select(child => child.Value)
            .Concat([configuration[key], configuration[alternateKey]])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value!.Split(
                [';', ','],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return values;
    }

    private static bool IsSenderIdentifier(string value) =>
        Guid.TryParseExact(value, "D", out _)
        || IsEmailAddress(value);

    private static bool IsEmailAddress(string value) =>
        MailAddress.TryCreate(value, out var address)
        && address.Address.Equals(value, StringComparison.OrdinalIgnoreCase);
}
