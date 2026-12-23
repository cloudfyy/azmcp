using Azmcp.Server.Models;

namespace Azmcp.Server.Services.Notifications;

public interface IGraphMailSender
{
    Task SendAsync(
        IsolationNotification notification,
        bool saveToSentItems,
        CancellationToken cancellationToken);
}
