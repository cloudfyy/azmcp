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
    string? Confirmation,
    string? Reason = null,
    string? OperationStatus = null,
    int? Limit = null,
    string? NetworkDirection = null)
{
    public static IsolateOptions Parse(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
        {
            throw new ToolInputException("The isolation tool arguments are required.");
        }

        var action = ReadRequiredString(arguments, "action");
        string[] allowed = action switch
        {
            "preview" =>
            [
                "action", "target", "hostname", "port", "path", "ticket", "selectedResourceId",
                "networkDirection"
            ],
            "confirm" =>
            [
                "action", "operationId", "planDigest", "confirmation"
            ],
            "status" =>
            [
                "action", "operationId"
            ],
            "cancel" =>
            [
                "action", "operationId", "reason"
            ],
            "query" =>
            [
                "action", "target", "operationStatus", "limit"
            ],
            _ => throw new ToolInputException(
                "action must be preview, confirm, status, cancel, or query.")
        };
        if (arguments.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
        {
            throw new ToolInputException(
                $"The {action} request contains a property that is not valid for that action.");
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
                null,
                NetworkDirection: ReadOptionalString(arguments, "networkDirection")),
            "confirm" => new IsolateOptions(
                action,
                null,
                null,
                null,
                null,
                null,
                null,
                ReadRequiredGuid(arguments, "operationId"),
                ReadRequiredString(arguments, "planDigest"),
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
            "cancel" => new IsolateOptions(
                Action: action,
                Target: null,
                Hostname: null,
                Port: null,
                Path: null,
                Ticket: null,
                SelectedResourceId: null,
                OperationId: ReadRequiredGuid(arguments, "operationId"),
                PlanDigest: null,
                Confirmation: null,
                Reason: ReadOptionalString(arguments, "reason")),
            "query" => new IsolateOptions(
                Action: action,
                Target: ReadRequiredString(arguments, "target"),
                Hostname: null,
                Port: null,
                Path: null,
                Ticket: null,
                SelectedResourceId: null,
                OperationId: null,
                PlanDigest: null,
                Confirmation: null,
                OperationStatus: ReadOptionalString(arguments, "operationStatus"),
                Limit: ReadOptionalInt(arguments, "limit") ?? 20),
            _ => throw new ToolInputException(
                "action must be preview, confirm, status, cancel, or query.")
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
            if (NetworkDirection is not null
                && !VirtualMachineIsolationDirection.IsKnown(NetworkDirection))
            {
                throw new ToolInputException("networkDirection must be inbound, outbound, or both.");
            }

            if (AzureResourceId.TryValidateIsolationTarget(Target!)
                && SelectedResourceId is not null
                && AzureResourceId.Normalize(Target!) != AzureResourceId.Normalize(SelectedResourceId))
            {
                throw new ToolInputException("selectedResourceId must match the target resource ID.");
            }

            return;
        }

        if (Action == "status")
        {
            ValidateOperationId("status");
            return;
        }

        if (Action == "cancel")
        {
            ValidateOperationId("cancellation");
            if (Reason is not null
                && (string.IsNullOrWhiteSpace(Reason)
                    || Reason.Length > 512
                    || Reason != Reason.Trim()
                    || Reason.Any(char.IsControl)))
            {
                throw new ToolInputException(
                    "reason must be a trimmed, nonempty string of at most 512 non-control characters.");
            }

            return;
        }

        if (Action == "query")
        {
            ValidateTarget(Target);
            if (OperationStatus is not null && !IsolationOperationStatus.IsKnown(OperationStatus))
            {
                throw new ToolInputException("operationStatus is not a recognized isolation status.");
            }

            if (Limit is < 1 or > 100)
            {
                throw new ToolInputException("limit must be between 1 and 100.");
            }

            return;
        }

        if (Action != "confirm")
        {
            throw new ToolInputException(
                "action must be preview, confirm, status, cancel, or query.");
        }

        ValidateOperationId("confirmation");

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

    private void ValidateOperationId(string operation)
    {
        if (OperationId is null || OperationId == Guid.Empty)
        {
            throw new ToolInputException($"operationId is required for {operation}.");
        }
    }

    private static void ValidateTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > 2048 || target != target.Trim()
            || target.Any(char.IsControl))
        {
            throw new ToolInputException(
                "target must be a trimmed IP address, domain, Web App, Function App, or Virtual Machine resource ID.");
        }

        if (!AzureResourceId.TryValidateIsolationTarget(target)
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
            && (resourceId.Length > 2048 || !AzureResourceId.TryValidateIsolationTarget(resourceId)))
        {
            throw new ToolInputException(
                "selectedResourceId must be an Azure Web App, Function App, or Virtual Machine resource ID.");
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
