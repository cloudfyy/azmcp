using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IAppServiceIsolationExecutor
{
    Task<AppServiceBaseline> ReadBaselineAsync(string resourceId, CancellationToken cancellationToken);

    Task<AppServiceBaseline> ReadPreviewBaselineAsync(string resourceId, CancellationToken cancellationToken);

    Task DisablePublicNetworkAsync(
        string resourceId,
        string? baselineETag,
        CancellationToken cancellationToken);
}
