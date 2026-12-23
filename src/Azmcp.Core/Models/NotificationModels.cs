namespace Azmcp.Server.Models;

public static class IsolationNotificationStatus
{
    public const string Pending = "Pending";
    public const string Sending = "Sending";
    public const string Accepted = "Accepted";
    public const string Failed = "Failed";
}

public sealed record IsolationNotification(
    Guid NotificationId,
    Guid OperationId,
    string OperationStatus,
    string SenderUserId,
    string[] RecipientAddresses,
    string Subject,
    string Body,
    string Status,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt = null,
    string? LeaseOwner = null,
    DateTimeOffset? LeaseExpiresAt = null,
    string? LastError = null,
    DateTimeOffset? AcceptedAt = null,
    bool SaveToSentItems = false);
