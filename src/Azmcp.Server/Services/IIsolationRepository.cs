using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IIsolationRepository
{
    Task<InventoryLookup> GetLatestLookupAsync(string target, CancellationToken cancellationToken);

    Task CreatePreviewAsync(IsolationOperation operation, CancellationToken cancellationToken);

    Task<IsolationOperation?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<IsolationOperation>> QueryOperationsAsync(
        string actorId,
        string target,
        string? operationStatus,
        int limit,
        CancellationToken cancellationToken,
        string? targetResourceType = null);

    Task<bool> CancelAsync(
        Guid operationId,
        string actorId,
        string outcome,
        CancellationToken cancellationToken);

    Task<bool> QueueAsync(Guid operationId, CancellationToken cancellationToken);

    Task<bool> ExpirePreviewAsync(
        Guid operationId,
        string outcome,
        CancellationToken cancellationToken);

    Task<int> ExpirePendingPreviewsAsync(CancellationToken cancellationToken);

    Task<IsolationOperation?> ClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> BeginVerifyingAsync(
        Guid operationId,
        string leaseOwner,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<bool> CompleteAsync(
        Guid operationId,
        string leaseOwner,
        string status,
        string outcome,
        CancellationToken cancellationToken);

    Task<bool> RequeueAsync(
        Guid operationId,
        string leaseOwner,
        DateTimeOffset nextAttemptAt,
        string lastError,
        CancellationToken cancellationToken);
}
