using System.Text.Json;
using Azmcp.Server.Models;
using Npgsql;
using NpgsqlTypes;

namespace Azmcp.Server.Services;

public sealed class PostgresIsolationRepository(
    PostgresConnectionFactory connectionFactory) : IIsolationRepository
{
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
                expires_at, completed_at, outcome, manual_rollback_steps
            ) VALUES (
                @operationId, @inventoryGenerationId, @actorId, @target, @hostname, @port,
                @requestPath, @ticket, @resourceId, @publicNetworkAccessBefore, @siteStateBefore,
                @baselineETag, @baselineHash, @planDigest, @status, @createdAt,
                @expiresAt, NULL, NULL, @rollbackSteps::jsonb
            )
            """;
        command.Parameters.AddWithValue("operationId", operation.OperationId);
        command.Parameters.AddWithValue("inventoryGenerationId", operation.InventoryGenerationId);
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
        command.CommandText = """
            SELECT operation_id, inventory_generation_id, actor_id, target, hostname, port,
                   request_path, ticket, resource_id, public_network_access_before, site_state_before,
                   baseline_etag, baseline_hash, plan_digest, status, created_at,
                   expires_at, completed_at, outcome, manual_rollback_steps::text
            FROM isolation.operations
            WHERE operation_id = @operationId
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var rollbackJson = reader.GetString(19);
        var rollbackSteps = JsonSerializer.Deserialize(rollbackJson, AzmcpJsonContext.Default.StringArray)
            ?? throw new InvalidOperationException("Stored manual rollback steps are invalid.");
        return new IsolationOperation(
            reader.GetGuid(0),
            reader.GetGuid(1),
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
            rollbackSteps);
    }

    public async Task<bool> ClaimPreviewAsync(Guid operationId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = 'applying'
            WHERE operation_id = @operationId
              AND status = 'preview'
              AND expires_at > now()
            RETURNING operation_id
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    public async Task RecordOutcomeAsync(
        Guid operationId,
        string status,
        string outcome,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE isolation.operations
            SET status = @status, outcome = @outcome, completed_at = now()
            WHERE operation_id = @operationId
              AND status IN ('preview', 'applying')
            """;
        command.Parameters.AddWithValue("operationId", operationId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("outcome", outcome);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updated != 1)
        {
            throw new InvalidOperationException("The isolation operation could not be transitioned.");
        }
    }

}
