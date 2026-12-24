using System.Text.Json;
using Azmcp.Server.Models;
using Azmcp.Server.Services.Notifications;
using Npgsql;
using NpgsqlTypes;

namespace Azmcp.Server.Services;

public sealed class PostgresIsolationRepository(
    PostgresConnectionFactory connectionFactory,
    IsolationNotificationFactory notificationFactory) : IIsolationRepository
{
    private const string OperationColumns = """
        operation_id, inventory_generation_id, actor_id, target, hostname, port,
        request_path, ticket, resource_id, public_network_access_before, site_state_before,
        baseline_etag, baseline_hash, plan_digest, status, created_at,
        expires_at, completed_at, outcome, manual_rollback_steps::text,
        queued_at, started_at, verifying_at, attempt_count, next_attempt_at,
        last_error, lease_owner, lease_expires_at, target_resource_type, baseline_state::text
        """;

    public async Task<InventoryLookup> GetLatestLookupAsync(
        string target,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var generation = connection.CreateCommand();
        generation.CommandText = """
            SELECT generation_id, completed_at
            FROM inventory.generations
            WHERE status = 'complete' AND completed_at IS NOT NULL
            ORDER BY completed_at DESC
            LIMIT 1
            """;
        await using var generationReader = await generation.ExecuteReaderAsync(cancellationToken);
        if (!await generationReader.ReadAsync(cancellationToken))
        {
            return new InventoryLookup(Guid.Empty, DateTimeOffset.MinValue, []);
        }

        var generationId = generationReader.GetGuid(0);
        var completedAt = generationReader.GetFieldValue<DateTimeOffset>(1);
        await generationReader.CloseAsync();

        await using var mappings = connection.CreateCommand();
        var isIp = System.Net.IPAddress.TryParse(target, out _);
        mappings.CommandText = isIp
            ? """
              SELECT mapping_id, m.ip_address::text, hostname, resource_id,
                     ingress_path, evidence_source, observed_at
              FROM inventory.mappings m
              WHERE generation_id = @generationId
                AND resource_id IS NOT NULL
                AND m.ip_address >>= @target::inet
              ORDER BY resource_id, observed_at
              """
            : """
              SELECT mapping_id, m.ip_address::text, hostname, resource_id,
                     ingress_path, evidence_source, observed_at
              FROM inventory.mappings m
              WHERE generation_id = @generationId
                AND resource_id IS NOT NULL
                AND lower(hostname) = @target
              ORDER BY resource_id, observed_at
              """;
        mappings.Parameters.AddWithValue("generationId", generationId);
        mappings.Parameters.AddWithValue("target", isIp ? target : target.TrimEnd('.').ToLowerInvariant());
        var rows = new List<InventoryMapping>();
        await using var reader = await mappings.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new InventoryMapping(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return new InventoryLookup(generationId, completedAt, rows);
    }

    public async Task CreatePreviewAsync(
        IsolationOperation operation,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO isolation.operations (
                operation_id, inventory_generation_id, actor_id, target, hostname, port,
                request_path, ticket, resource_id, public_network_access_before, site_state_before,
                baseline_etag, baseline_hash, plan_digest, status, created_at,
                expires_at, completed_at, outcome, manual_rollback_steps, attempt_count,
                target_resource_type, baseline_state
            ) VALUES (
                @operationId, @inventoryGenerationId, @actorId, @target, @hostname, @port,
                @requestPath, @ticket, @resourceId, @publicNetworkAccessBefore, @siteStateBefore,
                @baselineETag, @baselineHash, @planDigest, @status, @createdAt,
                @expiresAt, NULL, NULL, @rollbackSteps::jsonb, 0,
                @targetResourceType, @baselineState::jsonb
            )
            """;
        command.Parameters.AddWithValue("operationId", operation.OperationId);
        command.Parameters.AddWithValue("inventoryGenerationId", NpgsqlDbType.Uuid,
            (object?)operation.InventoryGenerationId ?? DBNull.Value);
        command.Parameters.AddWithValue("actorId", operation.ActorId);
        command.Parameters.AddWithValue("target", operation.Target);
        command.Parameters.AddWithValue("hostname", (object?)operation.Hostname ?? DBNull.Value);
        command.Parameters.AddWithValue("port", (object?)operation.Port ?? DBNull.Value);
        command.Parameters.AddWithValue("requestPath", (object?)operation.RequestPath ?? DBNull.Value);
        command.Parameters.AddWithValue("ticket", operation.Ticket);
        command.Parameters.AddWithValue("resourceId", operation.ResourceId);
        command.Parameters.AddWithValue("publicNetworkAccessBefore", operation.PublicNetworkAccessBefore);
        command.Parameters.AddWithValue("siteStateBefore", operation.SiteStateBefore);
        command.Parameters.AddWithValue("baselineETag", (object?)operation.BaselineETag ?? DBNull.Value);
        command.Parameters.AddWithValue("baselineHash", operation.BaselineHash);
        command.Parameters.AddWithValue("planDigest", operation.PlanDigest);
        command.Parameters.AddWithValue("status", operation.Status);
        command.Parameters.AddWithValue("createdAt", operation.CreatedAt);
        command.Parameters.AddWithValue("expiresAt", operation.ExpiresAt);
        command.Parameters.AddWithValue("rollbackSteps",
            NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(operation.ManualRollbackSteps, AzmcpJsonContext.Default.StringArray));
        command.Parameters.AddWithValue("targetResourceType", operation.TargetResourceType);
        command.Parameters.AddWithValue(
            "baselineState",
            NpgsqlDbType.Jsonb,
            operation.BaselineStateJson ?? "{}");
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken);
        if (inserted != 1)
        {
            throw new InvalidOperationException("PostgreSQL did not persist exactly one isolation preview.");
        }
    }

    public async Task<IsolationOperation?> GetOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {OperationColumns}
            FROM isolation.operations
            WHERE operation_id = @operationId
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadOperation(reader);
    }

    public async Task<IReadOnlyList<IsolationOperation>> QueryOperationsAsync(
        string actorId,
        string target,
        string? operationStatus,
        int limit,
        CancellationToken cancellationToken,
        string? targetResourceType = null)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {OperationColumns}
            FROM isolation.operations
            WHERE actor_id = @actorId
              AND (
                    lower(resource_id) = @target
                    OR lower(target) = @target
                    OR lower(hostname) = @target
                  )
              AND (
                    @operationStatus IS NULL
                    OR CASE
                        WHEN status = 'PendingApproval' AND expires_at <= now()
                            THEN 'Expired'
                        ELSE status
                       END = @operationStatus
                  )
              AND (@targetResourceType IS NULL OR target_resource_type = @targetResourceType)
            ORDER BY created_at DESC, operation_id DESC
            LIMIT @limit
            """;
        command.Parameters.AddWithValue("actorId", actorId);
        command.Parameters.AddWithValue("target", target.TrimEnd('/').ToLowerInvariant());
        command.Parameters.AddWithValue(
            "operationStatus",
            NpgsqlDbType.Text,
            (object?)operationStatus ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "targetResourceType",
            NpgsqlDbType.Text,
            (object?)targetResourceType ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var operations = new List<IsolationOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadOperation(reader));
        }

        return operations;
    }

    public async Task<bool> CancelAsync(
        Guid operationId,
        string actorId,
        string outcome,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Cancelled',
                outcome = @outcome,
                completed_at = now(),
                last_error = NULL,
                next_attempt_at = NULL
            WHERE operation_id = @operationId
              AND actor_id = @actorId
              AND (
                    status = 'Queued'
                    OR (status = 'PendingApproval' AND expires_at > now())
                  )
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("actorId", actorId);
        command.Parameters.AddWithValue("outcome", outcome);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> QueueAsync(Guid operationId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Queued',
                queued_at = now(),
                next_attempt_at = now(),
                completed_at = NULL,
                outcome = NULL,
                last_error = NULL
            WHERE operation_id = @operationId
              AND status = 'PendingApproval'
              AND expires_at > now()
            RETURNING operation_id
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    public async Task<bool> ExpirePreviewAsync(
        Guid operationId,
        string outcome,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Expired',
                outcome = @outcome,
                completed_at = now(),
                last_error = NULL,
                next_attempt_at = NULL
            WHERE operation_id = @operationId
              AND status = 'PendingApproval'
              AND expires_at <= now()
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("outcome", outcome);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<int> ExpirePendingPreviewsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Expired',
                outcome = @outcome,
                completed_at = now(),
                last_error = NULL,
                next_attempt_at = NULL
            WHERE status = 'PendingApproval'
              AND expires_at <= now()
            """;
        command.Parameters.AddWithValue("outcome", IsolationOperation.PreviewExpiredOutcome);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IsolationOperation?> ClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var completed = false;
        try
        {
            var select = connection.CreateCommand();
            await using (select)
            {
                select.Transaction = transaction;
                select.CommandText = $"""
                    SELECT {OperationColumns}
                    FROM isolation.operations operation
                    WHERE (
                            (operation.status = 'Queued'
                             AND operation.next_attempt_at <= now())
                            OR
                            (operation.status IN ('Running', 'Verifying')
                             AND (operation.lease_expires_at IS NULL
                                  OR operation.lease_expires_at <= now()))
                          )
                      AND NOT EXISTS (
                            SELECT 1
                            FROM isolation.operations active
                            WHERE active.resource_id = operation.resource_id
                              AND active.operation_id <> operation.operation_id
                              AND (active.status IN ('Running', 'Verifying')
                                   OR (active.target_resource_type = 'ApplicationGateway'
                                       AND active.status = 'ManualRequired'
                                       AND active.verifying_at IS NOT NULL
                                       AND active.waf_write_reconciled_at IS NULL))
                          )
                    ORDER BY
                        CASE WHEN operation.status = 'Queued' THEN 1 ELSE 0 END,
                        operation.next_attempt_at NULLS FIRST,
                        operation.queued_at NULLS FIRST,
                        operation.created_at,
                        operation.operation_id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                    """;
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await reader.CloseAsync();
                    await transaction.CommitAsync(cancellationToken);
                    return null;
                }

                var operation = ReadOperation(reader);
                await reader.CloseAsync();

                var advisory = connection.CreateCommand();
                await using (advisory)
                {
                    advisory.Transaction = transaction;
                    advisory.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@resourceId, 0))";
                    advisory.Parameters.AddWithValue("resourceId", operation.ResourceId);
                    await advisory.ExecuteScalarAsync(cancellationToken);
                }

                var active = connection.CreateCommand();
                await using (active)
                {
                    active.Transaction = transaction;
                    active.CommandText = """
                        SELECT EXISTS (
                            SELECT 1
                            FROM isolation.operations
                            WHERE resource_id = @resourceId
                              AND operation_id <> @operationId
                              AND (status IN ('Running', 'Verifying')
                                   OR (target_resource_type = 'ApplicationGateway'
                                       AND status = 'ManualRequired'
                                       AND verifying_at IS NOT NULL
                                       AND waf_write_reconciled_at IS NULL))
                        )
                        """;
                    active.Parameters.AddWithValue("resourceId", operation.ResourceId);
                    active.Parameters.AddWithValue("operationId", operation.OperationId);
                    if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return null;
                    }
                }

                var leaseExpiresAt = DateTimeOffset.UtcNow.Add(leaseDuration);
                var update = connection.CreateCommand();
                await using (update)
                {
                    update.Transaction = transaction;
                    update.CommandText = """
                        UPDATE isolation.operations
                        SET status = 'Running',
                            started_at = COALESCE(started_at, now()),
                            verifying_at = CASE WHEN target_resource_type = 'ApplicationGateway' THEN verifying_at ELSE NULL END,
                            lease_owner = @leaseOwner,
                            lease_expires_at = @leaseExpiresAt,
                            attempt_count = attempt_count + 1,
                            next_attempt_at = NULL,
                            last_error = NULL
                        WHERE operation_id = @operationId
                        RETURNING attempt_count
                        """;
                    update.Parameters.AddWithValue("leaseOwner", leaseOwner);
                    update.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt);
                    update.Parameters.AddWithValue("operationId", operation.OperationId);
                    var attemptCount = (int)(await update.ExecuteScalarAsync(cancellationToken)
                        ?? throw new InvalidOperationException("PostgreSQL did not claim the isolation operation."));
                    operation = operation with
                    {
                        Status = IsolationOperationStatus.Running,
                        StartedAt = operation.StartedAt ?? DateTimeOffset.UtcNow,
                        VerifyingAt = operation.TargetResourceType == IsolationTargetType.ApplicationGateway
                            ? operation.VerifyingAt : null,
                        AttemptCount = attemptCount,
                        NextAttemptAt = null,
                        LastError = null,
                        LeaseOwner = leaseOwner,
                        LeaseExpiresAt = leaseExpiresAt
                    };
                }

                await transaction.CommitAsync(cancellationToken);
                completed = true;
                return operation;
            }
        }
        catch
        {
            if (!completed && transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    public async Task<bool> BeginVerifyingAsync(
        Guid operationId,
        string leaseOwner,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Verifying',
                verifying_at = now(),
                lease_expires_at = @leaseExpiresAt
            WHERE operation_id = @operationId
              AND status = 'Running'
              AND lease_owner = @leaseOwner
                            AND lease_expires_at > now()
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> CompleteAsync(
        Guid operationId,
        string leaseOwner,
        string status,
        string outcome,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE isolation.operations
            SET status = @status,
                outcome = @outcome,
                completed_at = now(),
                last_error = CASE WHEN @status IN ('Failed', 'ManualRequired') THEN @outcome ELSE NULL END,
                lease_owner = NULL,
                lease_expires_at = NULL,
                next_attempt_at = NULL
            WHERE operation_id = @operationId
              AND status IN ('Running', 'Verifying')
              AND lease_owner = @leaseOwner
                            AND lease_expires_at > now()
            RETURNING target, ticket, resource_id, completed_at, status, outcome,
                      public_network_access_before, manual_rollback_steps::text,
                      baseline_state::text, target_resource_type, hostname
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("outcome", outcome);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.CloseAsync();
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var completion = ReadCompletion(reader);
        await reader.CloseAsync();
        await TryInsertNotificationAsync(
            connection,
            transaction,
            operationId,
            completion,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RequeueAsync(
        Guid operationId,
        string leaseOwner,
        DateTimeOffset nextAttemptAt,
        string lastError,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'Queued',
                outcome = NULL,
                next_attempt_at = @nextAttemptAt,
                last_error = @lastError,
                lease_owner = NULL,
                lease_expires_at = NULL,
                verifying_at = NULL
            WHERE operation_id = @operationId
              AND status IN ('Running', 'Verifying')
              AND lease_owner = @leaseOwner
                            AND lease_expires_at > now()
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("nextAttemptAt", nextAttemptAt);
        command.Parameters.AddWithValue("lastError", lastError);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static IsolationOperation ReadOperation(NpgsqlDataReader reader)
    {
        var rollbackJson = reader.GetString(19);
        var rollbackSteps = JsonSerializer.Deserialize(rollbackJson, AzmcpJsonContext.Default.StringArray)
            ?? throw new InvalidOperationException("Stored manual rollback steps are invalid.");
        return new IsolationOperation(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetString(12),
            reader.GetString(13),
            reader.GetString(14),
            reader.GetFieldValue<DateTimeOffset>(15),
            reader.GetFieldValue<DateTimeOffset>(16),
            reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            rollbackSteps,
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20),
            reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            reader.IsDBNull(22) ? null : reader.GetFieldValue<DateTimeOffset>(22),
            reader.GetInt32(23),
            reader.IsDBNull(24) ? null : reader.GetFieldValue<DateTimeOffset>(24),
            reader.IsDBNull(25) ? null : reader.GetString(25),
            reader.IsDBNull(26) ? null : reader.GetString(26),
            reader.IsDBNull(27) ? null : reader.GetFieldValue<DateTimeOffset>(27),
            reader.GetString(28),
            reader.GetString(29));
    }

    private async Task TryInsertNotificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        CompletionRow completion,
        CancellationToken cancellationToken)
    {
        var notification = notificationFactory.TryCreate(
            operationId,
            completion.Status,
            completion.Target,
            completion.Ticket,
            completion.ResourceId,
            completion.PublicNetworkAccessBefore,
            completion.Outcome,
            completion.CompletedAt,
            completion.ManualRollbackSteps,
            completion.NetworkDirection,
            completion.TargetResourceType,
            completion.Hostname);
        if (notification is null)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO isolation.notifications (
                notification_id, operation_id, operation_status, sender_user_id,
                recipient_addresses, subject, body, status, attempt_count,
                next_attempt_at, created_at, save_to_sent_items
            ) VALUES (
                @notificationId, @operationId, @operationStatus, @senderUserId,
                @recipientAddresses::jsonb, @subject, @body, 'Pending', 0,
                now(), @createdAt, @saveToSentItems
            )
            ON CONFLICT (operation_id, operation_status) DO NOTHING
            """;
        command.Parameters.AddWithValue("notificationId", notification.NotificationId);
        command.Parameters.AddWithValue("operationId", notification.OperationId);
        command.Parameters.AddWithValue("operationStatus", notification.OperationStatus);
        command.Parameters.AddWithValue("senderUserId", notification.SenderUserId);
        command.Parameters.AddWithValue(
            "recipientAddresses",
            JsonSerializer.Serialize(
                notification.RecipientAddresses,
                AzmcpJsonContext.Default.StringArray));
        command.Parameters.AddWithValue("subject", notification.Subject);
        command.Parameters.AddWithValue("body", notification.Body);
        command.Parameters.AddWithValue("createdAt", notification.CreatedAt);
        command.Parameters.AddWithValue("saveToSentItems", notification.SaveToSentItems);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static CompletionRow ReadCompletion(NpgsqlDataReader reader)
    {
        var rollbackSteps = JsonSerializer.Deserialize(
            reader.GetString(7),
            AzmcpJsonContext.Default.StringArray)
            ?? throw new InvalidOperationException("Stored manual rollback steps are invalid.");
        var targetType = reader.GetString(9);
        var networkDirection = targetType == IsolationTargetType.VirtualMachine
            ? ReadNetworkDirection(reader.GetString(8))
            : null;
        return new CompletionRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
            reader.GetString(6),
            rollbackSteps,
            networkDirection,
            targetType,
            reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    private static string ReadNetworkDirection(string baselineStateJson)
    {
        try
        {
            var networkDirection = JsonSerializer.Deserialize(
                baselineStateJson,
                AzmcpJsonContext.Default.VirtualMachineBaseline)?.NetworkDirection;
            return networkDirection is not null
                && VirtualMachineIsolationDirection.IsKnown(networkDirection)
                    ? networkDirection
                    : VirtualMachineIsolationDirection.Both;
        }
        catch (JsonException)
        {
            return VirtualMachineIsolationDirection.Both;
        }
    }

    private sealed record CompletionRow(
        string Target,
        string Ticket,
        string ResourceId,
        DateTimeOffset CompletedAt,
        string Status,
        string Outcome,
        string PublicNetworkAccessBefore,
        string[] ManualRollbackSteps,
        string? NetworkDirection,
        string TargetResourceType,
        string? Hostname);
}
