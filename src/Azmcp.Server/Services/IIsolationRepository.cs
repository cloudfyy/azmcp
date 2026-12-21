using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IIsolationRepository
{
    Task<InventoryLookup> GetLatestLookupAsync(string target, CancellationToken cancellationToken);

    Task CreatePreviewAsync(IsolationOperation operation, CancellationToken cancellationToken);

    Task<IsolationOperation?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken);

    Task<bool> ClaimPreviewAsync(Guid operationId, CancellationToken cancellationToken);

    Task RecordOutcomeAsync(
        Guid operationId,
        string status,
        string outcome,
        CancellationToken cancellationToken);
}
