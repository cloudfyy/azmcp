namespace Azmcp.Server.Models;

public static class IsolationOperationStatus
{
    public const string PendingApproval = "PendingApproval";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Verifying = "Verifying";
    public const string Cancelled = "Cancelled";
    public const string Isolated = "Isolated";
    public const string Failed = "Failed";
    public const string ManualRequired = "ManualRequired";

    public static bool IsTerminal(string status) =>
        status is Cancelled or Isolated or Failed or ManualRequired;

    public static bool IsActive(string status) =>
        status is Queued or Running or Verifying;

    public static bool CanCancel(string status) =>
        status is PendingApproval or Queued;

    public static bool IsKnown(string status) =>
        status is PendingApproval
            or Queued
            or Running
            or Verifying
            or Cancelled
            or Isolated
            or Failed
            or ManualRequired;
}
