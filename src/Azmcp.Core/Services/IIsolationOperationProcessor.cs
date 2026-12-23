using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public interface IIsolationOperationProcessor
{
    Task ProcessAsync(IsolationOperation operation, CancellationToken cancellationToken);
}
