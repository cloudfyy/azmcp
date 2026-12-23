using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IVirtualMachineIsolationExecutor
{
    Task<VirtualMachineBaseline> ReadBaselineAsync(
        string resourceId,
        Guid operationId,
        CancellationToken cancellationToken);

    Task<VirtualMachineBaseline> ReadPreviewBaselineAsync(
        string resourceId,
        Guid operationId,
        CancellationToken cancellationToken);

    Task ApplyIsolationAsync(
        VirtualMachineBaseline baseline,
        CancellationToken cancellationToken);

    Task<bool> IsIsolatedAsync(
        VirtualMachineBaseline baseline,
        CancellationToken cancellationToken);
}
