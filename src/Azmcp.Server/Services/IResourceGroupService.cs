using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IResourceGroupService
{
    Task<ResourceGroupCreateResult> CreateAsync(
        ResourceGroupCreateOptions options,
        CancellationToken cancellationToken);
}
