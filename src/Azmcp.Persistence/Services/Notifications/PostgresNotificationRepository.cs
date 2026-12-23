using System.Text.Json;
using Azmcp.Server.Models;
using Npgsql;

namespace Azmcp.Server.Services.Notifications;

public sealed class PostgresNotificationRepository(
    PostgresConnectionFactory connectionFactory) : IIsolationNotificationRepository
{
    public async Task<int> FailExpiredLeasesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.notifications
            SET status = 'Failed',
                last_error = 'Previous Graph sendMail outcome is unknown because the notification lease expired.',
                lease_owner = NULL,
                lease_expires_at = NULL,
                next_attempt_at = NULL
            WHERE status = 'Sending'
              AND (lease_expires_at IS NULL OR lease_expires_at <= now())
            """;
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IsolationNotification?> ClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH next_notification AS (
                SELECT notification_id
                FROM isolation.notifications
                WHERE status = 'Pending'
                  AND next_attempt_at <= now()
                ORDER BY next_attempt_at NULLS FIRST, created_at, notification_id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE isolation.notifications notification
            SET status = 'Sending',
                lease_owner = @leaseOwner,
                lease_expires_at = @leaseExpiresAt,
                attempt_count = attempt_count + 1,
                next_attempt_at = NULL,
                last_error = NULL
            FROM next_notification
            WHERE notification.notification_id = next_notification.notification_id
            RETURNING notification.notification_id,
                      notification.operation_id,
                      notification.operation_status,
                      notification.sender_user_id,
                      notification.recipient_addresses::text,
                      notification.subject,
                      notification.body,
                      notification.status,
                      notification.attempt_count,
                      notification.created_at,
                      notification.next_attempt_at,
                      notification.lease_owner,
                      notification.lease_expires_at,
                      notification.last_error,
                      notification.accepted_at,
                      notification.save_to_sent_items
            """;
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("leaseExpiresAt", DateTimeOffset.UtcNow.Add(leaseDuration));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadNotification(reader)
            : null;
    }

    public async Task<bool> MarkAcceptedAsync(
        Guid notificationId,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.notifications
            SET status = 'Accepted',
                accepted_at = now(),
                last_error = NULL,
                next_attempt_at = NULL,
                lease_owner = NULL,
                lease_expires_at = NULL
            WHERE notification_id = @notificationId
              AND status = 'Sending'
              AND lease_owner = @leaseOwner
            """;
        command.Parameters.AddWithValue("notificationId", notificationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RequeueAsync(
        Guid notificationId,
        string leaseOwner,
        DateTimeOffset nextAttemptAt,
        string lastError,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.notifications
            SET status = 'Pending',
                next_attempt_at = @nextAttemptAt,
                last_error = @lastError,
                lease_owner = NULL,
                lease_expires_at = NULL
            WHERE notification_id = @notificationId
              AND status = 'Sending'
              AND lease_owner = @leaseOwner
            """;
        command.Parameters.AddWithValue("notificationId", notificationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("nextAttemptAt", nextAttemptAt);
        command.Parameters.AddWithValue("lastError", lastError);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkFailedAsync(
        Guid notificationId,
        string leaseOwner,
        string lastError,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.notifications
            SET status = 'Failed',
                last_error = @lastError,
                next_attempt_at = NULL,
                lease_owner = NULL,
                lease_expires_at = NULL
            WHERE notification_id = @notificationId
              AND status = 'Sending'
              AND lease_owner = @leaseOwner
            """;
        command.Parameters.AddWithValue("notificationId", notificationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("lastError", lastError);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static IsolationNotification ReadNotification(NpgsqlDataReader reader)
    {
        var recipients = JsonSerializer.Deserialize(
            reader.GetString(4),
            AzmcpJsonContext.Default.StringArray)
            ?? throw new InvalidOperationException("Stored notification recipients are invalid.");
        return new IsolationNotification(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            recipients,
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt32(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.GetBoolean(15));
    }
}
