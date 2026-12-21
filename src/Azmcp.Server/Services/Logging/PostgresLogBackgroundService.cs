using Serilog.Debugging;

namespace Azmcp.Server.Services.Logging;

public sealed class PostgresLogBackgroundService(
    PostgresLogQueue queue,
    IPostgresLogWriter writer) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            PostgresLogEntry entry;
            try
            {
                entry = await queue.ReadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            var batch = new List<PostgresLogEntry>(100) { entry };
            while (batch.Count < 100 && queue.TryRead(out var next))
            {
                batch.Add(next);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await writer.WriteAsync(batch, stoppingToken);
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    SelfLog.WriteLine(
                        "PostgreSQL Serilog sink stopped with {0} event(s) not persisted.",
                        batch.Count);
                    return;
                }
                catch (Exception exception)
                {
                    SelfLog.WriteLine(
                        "PostgreSQL Serilog sink failed to persist {0} event(s) ({1}); the batch remains queued for retry.",
                        batch.Count, exception.GetType().FullName);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        SelfLog.WriteLine(
                            "PostgreSQL Serilog sink stopped with {0} event(s) not persisted.",
                            batch.Count);
                        return;
                    }
                }
            }
        }
    }
}
