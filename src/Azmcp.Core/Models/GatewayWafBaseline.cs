using System.Text.RegularExpressions;

namespace Azmcp.Server.Models;

public sealed record GatewayWafBaseline(
    string GatewayId,
    string Hostname,
    string PolicyId,
    string GatewayETag,
    string PolicyETag,
    string RuleName,
    int Priority,
    bool IsBlocked,
    string PolicyContentHash)
{
    public string Field => $"{PolicyId}/properties.customRules/{RuleName}";
    public string ProposedValue => $"Block all HTTP(S) requests with Host {Hostname} on this gateway (priority {Priority}).";

    public static bool IsExactHostname(string? value) =>
        value is { Length: <= 253 } && value.Contains('.')
        && !System.Net.IPAddress.TryParse(value, out _)
        && Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}