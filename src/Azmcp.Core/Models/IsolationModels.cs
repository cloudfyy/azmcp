namespace Azmcp.Server.Models;

public sealed record InventoryLookup(
    Guid GenerationId,
    DateTimeOffset CompletedAt,
    IReadOnlyList<InventoryMapping> Mappings);

public sealed record InventoryMapping(
    Guid MappingId,
    string? IpAddress,
    string? Hostname,
    string ResourceId,
    string IngressPath,
    string EvidenceSource,
    DateTimeOffset ObservedAt);

public sealed record IsolationCandidate(
    string ResourceId,
    string[] IpAddresses,
    string[] Hostnames,
    string[] IngressPaths,
    string[] EvidenceSources,
    DateTimeOffset LastObservedAt,
    bool Supported,
    bool Protected);

public sealed record AppServiceBaseline(
    string ResourceId,
    string Kind,
    string PublicNetworkAccess,
    string State,
    string? ETag,
    string Hash,
    bool IsAppServiceEnvironment);

public sealed record VirtualMachineBaseline(
    string ResourceId,
    string Hash,
    VirtualMachineNicBaseline[] NetworkInterfaces,
    string NetworkDirection = VirtualMachineIsolationDirection.Both);

public static class VirtualMachineIsolationDirection
{
    public const string Inbound = "inbound";
    public const string Outbound = "outbound";
    public const string Both = "both";

    public static bool IsKnown(string value) =>
        value is Inbound or Outbound or Both;

    public static string Describe(string value) =>
        value switch
        {
            Inbound => "inbound",
            Outbound => "outbound",
            Both => "inbound and outbound",
            _ => throw new InvalidOperationException("The VM isolation network direction is invalid.")
        };
}

public sealed record VirtualMachineNicBaseline(
    string ResourceId,
    string Location,
    string? ETag,
    string? ExistingNetworkSecurityGroupId,
    string IsolationNetworkSecurityGroupId);

public static class IsolationTargetType
{
    public const string AppService = "AppService";
    public const string VirtualMachine = "VirtualMachine";
    public const string ApplicationGateway = "ApplicationGateway";
}

public sealed record IsolationPreviewPlan(
    Guid OperationId,
    Guid? InventoryGenerationId,
    string Target,
    string Ticket,
    string ResourceId,
    string Field,
    string CurrentValue,
    string ProposedValue,
    string BaselineHash,
    string PlanDigest,
    DateTimeOffset ExpiresAt,
    string[] ManualRollbackSteps);

public sealed record IsolationOperation(
    Guid OperationId,
    Guid? InventoryGenerationId,
    string ActorId,
    string Target,
    string? Hostname,
    int? Port,
    string? RequestPath,
    string Ticket,
    string ResourceId,
    string PublicNetworkAccessBefore,
    string SiteStateBefore,
    string? BaselineETag,
    string BaselineHash,
    string PlanDigest,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? CompletedAt,
    string? Outcome,
    string[] ManualRollbackSteps,
    DateTimeOffset? QueuedAt = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? VerifyingAt = null,
    int AttemptCount = 0,
    DateTimeOffset? NextAttemptAt = null,
    string? LastError = null,
    string? LeaseOwner = null,
    DateTimeOffset? LeaseExpiresAt = null,
    string TargetResourceType = IsolationTargetType.AppService,
    string? BaselineStateJson = null)
{
    public const string PreviewExpiredOutcome = "Preview expired before confirmation.";

    public IsolationOperation ProjectAt(DateTimeOffset now)
    {
        var status = IsolationOperationStatus.GetEffectiveStatus(
            Status,
            ExpiresAt,
            now);
        if (status != IsolationOperationStatus.Expired)
        {
            return this;
        }

        return this with
        {
            Status = IsolationOperationStatus.Expired,
            CompletedAt = CompletedAt ?? ExpiresAt,
            Outcome = Outcome ?? PreviewExpiredOutcome,
            ManualRollbackSteps = [],
            LastError = null
        };
    }
}

public sealed record IsolationOperationSummary(
    Guid OperationId,
    string Target,
    string? Hostname,
    string ResourceId,
    string Ticket,
    string Status,
    bool Cancellable,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? QueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? VerifyingAt,
    DateTimeOffset? CompletedAt,
    int AttemptCount,
    string? Outcome,
    string? LastError)
{
    public static IsolationOperationSummary FromOperation(
        IsolationOperation operation,
        DateTimeOffset? now = null)
    {
        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var projected = operation.ProjectAt(effectiveNow);
        return new(
            projected.OperationId,
            projected.Target,
            projected.Hostname,
            projected.ResourceId,
            projected.Ticket,
            projected.Status,
            IsolationOperationStatus.CanCancel(
                projected.Status,
                projected.ExpiresAt,
                effectiveNow),
            projected.CreatedAt,
            projected.ExpiresAt,
            projected.QueuedAt,
            projected.StartedAt,
            projected.VerifyingAt,
            projected.CompletedAt,
            projected.AttemptCount,
            projected.Outcome,
            projected.LastError);
    }
}

public sealed record IsolateResult(
    string Action,
    string Status,
    Guid? OperationId,
    string? Target,
    IsolationCandidate[] Candidates,
    string[] Gaps,
    IsolationPreviewPlan? Plan,
    string? Outcome,
    string[] ManualRollbackSteps,
    DateTimeOffset? QueuedAt = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? VerifyingAt = null,
    DateTimeOffset? CompletedAt = null,
    int AttemptCount = 0,
    DateTimeOffset? NextAttemptAt = null,
    string? LastError = null,
    IsolationOperationSummary[]? Operations = null);
