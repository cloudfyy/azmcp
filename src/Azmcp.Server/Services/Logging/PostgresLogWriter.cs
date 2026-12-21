using Npgsql;
using NpgsqlTypes;

namespace Azmcp.Server.Services.Logging;

public interface IPostgresLogWriter
{
    Task WriteAsync(IReadOnlyList<PostgresLogEntry> entries, CancellationToken cancellationToken);
}

public sealed class PostgresLogWriter(PostgresConnectionFactory connectionFactory) : IPostgresLogWriter
{
    public async Task WriteAsync(
        IReadOnlyList<PostgresLogEntry> entries,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO isolation.service_logs (
                log_id, logged_at, level, source_kind, source_context,
                message_template, message, exception_type, operation_id,
                invocation_id, properties, environment
            ) VALUES (
                @logId, @loggedAt, @level, @sourceKind, @sourceContext,
                @messageTemplate, @message, @exceptionType, @operationId,
                @invocationId, @properties::jsonb, @environment
            )
            ON CONFLICT (log_id) DO NOTHING
            """;
        try
        {
            foreach (var entry in entries)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("logId", entry.LogId);
                command.Parameters.AddWithValue("loggedAt", entry.LoggedAt);
                command.Parameters.AddWithValue("level", entry.Level);
                command.Parameters.AddWithValue("sourceKind", entry.SourceKind);
                command.Parameters.AddWithValue("sourceContext", entry.SourceContext);
                command.Parameters.AddWithValue("messageTemplate", entry.MessageTemplate);
                command.Parameters.AddWithValue("message", entry.Message);
                command.Parameters.AddWithValue("exceptionType", (object?)entry.ExceptionType ?? DBNull.Value);
                command.Parameters.AddWithValue("operationId", (object?)entry.OperationId ?? DBNull.Value);
                command.Parameters.AddWithValue("invocationId", (object?)entry.InvocationId ?? DBNull.Value);
                command.Parameters.AddWithValue("properties", NpgsqlDbType.Jsonb, entry.PropertiesJson);
                command.Parameters.AddWithValue("environment", entry.EnvironmentName);
                var affected = await command.ExecuteNonQueryAsync(cancellationToken);
                if (affected is < 0 or > 1)
                {
                    throw new InvalidOperationException("PostgreSQL returned an invalid Serilog insert result.");
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
