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
        TryValidateWebSite(value) || TryValidateVirtualMachine(value);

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
