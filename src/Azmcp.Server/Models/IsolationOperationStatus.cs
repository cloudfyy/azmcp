namespace Azmcp.Server.Models;

public static class IsolationOperationStatus
{
    public const string PendingApproval = "PendingApproval";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Verifying = "Verifying";
    public const string Expired = "Expired";
    public const string Cancelled = "Cancelled";
    public const string Isolated = "Isolated";
    public const string Failed = "Failed";
    public const string ManualRequired = "ManualRequired";

    public static bool IsTerminal(string status) =>
        status is Expired or Cancelled or Isolated or Failed or ManualRequired;

    public static bool IsActive(string status) =>
        status is Queued or Running or Verifying;

    public static bool CanCancel(
        string status,
        DateTimeOffset expiresAt,
        DateTimeOffset now) =>
        status == Queued
        || status == PendingApproval && expiresAt > now;

    public static string GetEffectiveStatus(
        string status,
        DateTimeOffset expiresAt,
        DateTimeOffset now) =>
        status == PendingApproval && expiresAt <= now
            ? Expired
            : status;

    public static bool IsKnown(string status) =>
        status is PendingApproval
            or Queued
            or Running
            or Verifying
            or Expired
            or Cancelled
            or Isolated
            or Failed
            or ManualRequired;
}
