using System.Text.Json;

namespace Azmcp.Server.Models;

public sealed record IsolateOptions(
    string Action,
    string? Target,
    string? Hostname,
    int? Port,
    string? Path,
    string? Ticket,
    string? SelectedResourceId,
    Guid? OperationId,
    string? PlanDigest,
    string? Confirmation)
{
    public static IsolateOptions Parse(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
        {
            throw new ToolInputException("The isolate arguments are required.");
        }

        string[] allowed =
        [
            "action", "target", "hostname", "port", "path", "ticket",
            "selectedResourceId", "operationId", "planDigest", "confirmation"
        ];
        if (arguments.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
        {
            throw new ToolInputException("The isolate request contains an unknown property.");
        }

        var action = ReadRequiredString(arguments, "action");
        var confirmOnly = new[] { "operationId", "planDigest", "confirmation" };
        var previewOnly = new[] { "target", "hostname", "port", "path", "ticket", "selectedResourceId" };
        if (action == "preview" && arguments.Keys.Any(confirmOnly.Contains))
        {
            throw new ToolInputException("A preview request cannot contain confirmation properties.");
        }

        if (action == "confirm" && arguments.Keys.Any(previewOnly.Contains))
        {
            throw new ToolInputException("A confirm request cannot contain preview properties.");
        }

        if (action == "status"
            && arguments.Keys.Any(key => key is not ("action" or "operationId")))
        {
            throw new ToolInputException("A status request accepts only action and operationId.");
        }

        var options = action switch
        {
            "preview" => new IsolateOptions(
                action,
                ReadRequiredString(arguments, "target"),
                ReadOptionalString(arguments, "hostname"),
                ReadOptionalInt(arguments, "port"),
                ReadOptionalString(arguments, "path"),
                ReadRequiredString(arguments, "ticket"),
                ReadOptionalString(arguments, "selectedResourceId"),
                null,
                null,
                null),
            "confirm" => new IsolateOptions(
                action,
                null,
                null,
                null,
                null,
                null,
                null,
                ReadRequiredGuid(arguments, "operationId"),
                ReadRequiredString(arguments, "planDigest").ToLowerInvariant(),
                ReadOptionalString(arguments, "confirmation")),
            "status" => new IsolateOptions(
                action,
                null,
                null,
                null,
                null,
                null,
                null,
                ReadRequiredGuid(arguments, "operationId"),
                null,
                null),
            _ => throw new ToolInputException("action must be preview, confirm, or status.")
        };
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (Action == "preview")
        {
            ValidateTarget(Target);
            ValidateOptionalHost(Hostname);
            if (Port is < 1 or > 65535)
            {
                throw new ToolInputException("port must be between 1 and 65535.");
            }

            if (Path is not null
                && (Path.Length > 2048 || !Path.StartsWith('/')
                    || Path.Any(char.IsControl)))
            {
                throw new ToolInputException("path must start with '/' and contain at most 2048 non-control characters.");
            }

            ValidateTicket(Ticket);
            ValidateOptionalResourceId(SelectedResourceId);
            if (AzureResourceId.TryValidateWebSite(Target!)
                && SelectedResourceId is not null
                && AzureResourceId.Normalize(Target!) != AzureResourceId.Normalize(SelectedResourceId))
            {
                throw new ToolInputException("selectedResourceId must match the target resource ID.");
            }

            return;
        }

        if (Action == "status")
        {
            if (OperationId is null || OperationId == Guid.Empty)
            {
                throw new ToolInputException("operationId is required for status.");
            }

            return;
        }

        if (Action != "confirm")
        {
            throw new ToolInputException("action must be preview, confirm, or status.");
        }

        if (OperationId is null || OperationId == Guid.Empty)
        {
            throw new ToolInputException("operationId is required for confirmation.");
        }

        if (string.IsNullOrWhiteSpace(PlanDigest) || PlanDigest.Length != 64
            || !PlanDigest.All(char.IsAsciiHexDigit))
        {
            throw new ToolInputException("planDigest must be a 64-character SHA-256 hexadecimal digest.");
        }

        if (Confirmation is not null
            && (string.IsNullOrWhiteSpace(Confirmation) || Confirmation.Any(char.IsControl)
                || Confirmation.Length > 512))
        {
            throw new ToolInputException("confirmation must be a nonempty string of at most 512 characters.");
        }
    }

    private static void ValidateTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > 2048 || target != target.Trim()
            || target.Any(char.IsControl))
        {
            throw new ToolInputException("target must be a trimmed IP address, domain, or Web App resource ID.");
        }

        if (!AzureResourceId.TryValidateWebSite(target)
            && (target.Length > 253
                || (!System.Net.IPAddress.TryParse(target, out _)
                    && (target != NormalizeHostname(target) || Uri.CheckHostName(target) != UriHostNameType.Dns))))
        {
            throw new ToolInputException("target is not a valid DNS hostname, IP address, or Web App resource ID.");
        }
    }

    private static void ValidateOptionalHost(string? host)
    {
        if (host is not null
            && (host.Length > 253 || host != NormalizeHostname(host)
                || Uri.CheckHostName(host) != UriHostNameType.Dns))
        {
            throw new ToolInputException("hostname must be a normalized DNS hostname without a scheme or path.");
        }
    }

    private static void ValidateTicket(string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 128 || ticket != ticket.Trim()
            || ticket.Any(char.IsControl))
        {
            throw new ToolInputException("ticket must be a trimmed nonempty incident identifier of at most 128 characters.");
        }
    }

    private static void ValidateOptionalResourceId(string? resourceId)
    {
        if (resourceId is not null
            && (resourceId.Length > 2048 || !AzureResourceId.TryValidateWebSite(resourceId)))
        {
            throw new ToolInputException(
                "selectedResourceId must be an Azure Web App or Function App site resource ID.");
        }
    }

    internal static string NormalizeHostname(string value) =>
        value.TrimEnd('.').ToLowerInvariant();

    private static string ReadRequiredString(IDictionary<string, JsonElement> arguments, string name)
    {
        var value = ReadOptionalString(arguments, name);
        return value ?? throw new ToolInputException($"The {name} argument is required and must be a string.");
    }

    private static string? ReadOptionalString(IDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new ToolInputException($"The {name} argument must be a string.");
    }

    private static int? ReadOptionalInt(IDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result)
            ? result
            : throw new ToolInputException($"The {name} argument must be an integer.");
    }

    private static Guid ReadRequiredGuid(IDictionary<string, JsonElement> arguments, string name)
    {
        var text = ReadRequiredString(arguments, name);
        return Guid.TryParseExact(text, "D", out var value) && value != Guid.Empty
            ? value
            : throw new ToolInputException($"The {name} argument must be a nonempty UUID.");
    }
}
