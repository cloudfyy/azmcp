using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IGatewaySubnetIsolationExecutor
{
    Task<GatewaySubnetIsolationBaseline> ReadPreviewAsync(
        string gatewayId,
        Guid operationId,
        bool preview,
        CancellationToken cancellationToken);

    Task<bool> IsIsolatedAsync(
        GatewaySubnetIsolationBaseline baseline,
        CancellationToken cancellationToken);

    Task ApplyAsync(
        GatewaySubnetIsolationBaseline baseline,
        CancellationToken cancellationToken);
}