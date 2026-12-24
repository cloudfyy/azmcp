using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IGatewayWafIsolationExecutor
{
    Task<GatewayWafBaseline> ReadAsync(string gatewayId, string hostname, bool preview, CancellationToken cancellationToken);

    Task ApplyAsync(GatewayWafBaseline baseline, CancellationToken cancellationToken);
}