using System.Text.RegularExpressions;

namespace Azmcp.Server.Models;

public static partial class AzureResourceId
{
    [GeneratedRegex(
        @"^/subscriptions/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/resourceGroups/([A-Za-z0-9_.()\-]{1,90})/providers/Microsoft\.Web/sites/([A-Za-z0-9](?:[A-Za-z0-9\-]{0,58}[A-Za-z0-9])?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppServiceSitePattern();

    [GeneratedRegex(
        @"^/subscriptions/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/resourceGroups/([A-Za-z0-9_.()\-]{1,90})/providers/Microsoft\.Compute/virtualMachines/([A-Za-z0-9_.\-]{1,64})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VirtualMachinePattern();

    public static bool TryValidateWebSite(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && AppServiceSitePattern().IsMatch(value.TrimEnd('/'));

    public static bool TryValidateVirtualMachine(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && VirtualMachinePattern().IsMatch(value.TrimEnd('/'));

    public static bool TryValidateIsolationTarget(string value) =>
        TryValidateWebSite(value) || TryValidateVirtualMachine(value) || TryValidateApplicationGateway(value);

    public static bool TryValidateApplicationGateway(string value) =>
        IsTopLevelNetworkResource(value, "applicationGateways");

    public static bool TryValidateNetworkSecurityGroup(string value) =>
        IsTopLevelNetworkResource(value, "networkSecurityGroups");

    public static bool TryValidateVirtualNetworkSubnet(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith('/'))
        {
            return false;
        }

        var parts = value.TrimEnd('/').Split('/');
        return parts.Length == 11 && TryValidateArmResource(value)
            && parts[6].Equals("Microsoft.Network", StringComparison.OrdinalIgnoreCase)
            && parts[7].Equals("virtualNetworks", StringComparison.OrdinalIgnoreCase)
            && parts[9].Equals("subnets", StringComparison.OrdinalIgnoreCase)
            && parts[4].Length <= 90 && parts[8].Length <= 128 && parts[10].Length <= 80
            && parts[4].All(IsNetworkNameCharacter)
            && parts[8].All(IsNetworkNameCharacter)
            && parts[10].All(IsNetworkNameCharacter)
            && parts[4] is not ("." or "..")
            && parts[8] is not ("." or "..")
            && parts[10] is not ("." or "..");
    }

    private static bool IsNetworkNameCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '_' or '.' or '(' or ')' or '-';

    private static bool IsTopLevelNetworkResource(string value, string type)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith('/'))
        {
            return false;
        }

        var parts = value.TrimEnd('/').Split('/');
        return parts.Length == 9 && TryValidateArmResource(value)
            && parts[6].Equals("Microsoft.Network", StringComparison.OrdinalIgnoreCase)
            && parts[7].Equals(type, StringComparison.OrdinalIgnoreCase)
            && parts[4].Length <= 90 && parts[8].Length <= 128
            && parts[4].All(IsNetworkNameCharacter)
            && parts[8].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')
            && parts[4] is not ("." or "..") && parts[8] is not ("." or "..");
    }

    public static bool TryValidateAppServiceSite(string value) =>
        TryValidateWebSite(value);

    public static bool TryValidateArmResource(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var segments = value.Trim('/').Split('/');
        return segments.Length >= 8
            && segments[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(segments[1], "D", out _)
            && segments[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(segments[3])
            && segments[4].Equals("providers", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(segments[5])
            && !string.IsNullOrWhiteSpace(segments[6])
            && !string.IsNullOrWhiteSpace(segments[7]);
    }

    public static string Normalize(string value) =>
        value.Trim().TrimEnd('/').ToLowerInvariant();
}
