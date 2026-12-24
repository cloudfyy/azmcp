using Azmcp.Server.Models;

namespace Azmcp.Server.Services.Notifications;

public sealed class IsolationNotificationFactory(IsolationSettings settings)
{
    public IsolationNotification? TryCreate(
        Guid operationId,
        string status,
        string target,
        string ticket,
        string resourceId,
        string publicNetworkAccessBefore,
        string outcome,
        DateTimeOffset completedAt,
        string[] manualRollbackSteps,
        string? networkDirection = null)
    {
        var notification = settings.Notification;
        if (notification is null
            || !notification.IsActive
            || !notification.Includes(status))
        {
            return null;
        }

        var subjectTicket = ticket.Trim();
        var subject = string.IsNullOrWhiteSpace(notification.SubjectPrefix)
            ? $"{status}: {subjectTicket}"
            : $"{notification.SubjectPrefix} {status}: {subjectTicket}";
        var requestedAction = publicNetworkAccessBefore.Equals(
            "NotApplicable",
            StringComparison.Ordinal)
                ? $"Attach deny-all {VirtualMachineIsolationDirection.Describe(networkDirection ?? VirtualMachineIsolationDirection.Both)} NSGs to every Virtual Machine NIC."
                : $"Change {resourceId} from publicNetworkAccess={publicNetworkAccessBefore} to Disabled.";
        var body = $$"""
            Emergency isolation operation completed.

            Operation ID: {{operationId:D}}
            Ticket: {{ticket}}
            Target: {{target}}
            Resource: {{resourceId}}
            Outcome: {{status}}
            Completed: {{completedAt.UtcDateTime:O}}

            Requested action:
            - {{requestedAction}}
            - Worker outcome: {{status}}.

            Summary:
            {{outcome}}

            Manual recovery steps (separate approval required):
            {{string.Join(Environment.NewLine, manualRollbackSteps.Select((step, index) => $"{index + 1}. {step}"))}}

            This email is a notification only. It does not execute restoration.
            """;
        return new IsolationNotification(
            Guid.NewGuid(),
            operationId,
            status,
            notification.SenderUserId,
            [.. notification.RecipientAddresses],
            subject,
            body,
            IsolationNotificationStatus.Pending,
            0,
            DateTimeOffset.UtcNow,
            SaveToSentItems: notification.SaveToSentItems);
    }
}
