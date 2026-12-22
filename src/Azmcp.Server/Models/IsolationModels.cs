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
    string Hash);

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
    DateTimeOffset? LeaseExpiresAt = null);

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
    public static IsolationOperationSummary FromOperation(IsolationOperation operation) =>
        new(
            operation.OperationId,
            operation.Target,
            operation.Hostname,
            operation.ResourceId,
            operation.Ticket,
            operation.Status,
            IsolationOperationStatus.CanCancel(operation.Status),
            operation.CreatedAt,
            operation.ExpiresAt,
            operation.QueuedAt,
            operation.StartedAt,
            operation.VerifyingAt,
            operation.CompletedAt,
            operation.AttemptCount,
            operation.Outcome,
            operation.LastError);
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
