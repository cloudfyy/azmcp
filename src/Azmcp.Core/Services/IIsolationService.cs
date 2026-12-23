using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IIsolationService
{
    Task<IsolateResult> ExecuteAsync(
        IsolateOptions options,
        string actorId,
        CancellationToken cancellationToken,
        string? requiredTargetResourceType = null);
}
