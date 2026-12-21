namespace Azmcp.Server.Models;

public static class IsolationOperationStatus
{
    public const string PendingApproval = "PendingApproval";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Verifying = "Verifying";
    public const string Isolated = "Isolated";
    public const string Failed = "Failed";
    public const string ManualRequired = "ManualRequired";

    public static bool IsTerminal(string status) =>
        status is Isolated or Failed or ManualRequired;

    public static bool IsActive(string status) =>
        status is Queued or Running or Verifying;
}
