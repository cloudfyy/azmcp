using System.Threading.Channels;
using Serilog.Debugging;

namespace Azmcp.Server.Services.Logging;

public sealed class PostgresLogQueue
{
    private readonly Channel<PostgresLogEntry> _entries = Channel.CreateBounded<PostgresLogEntry>(
        new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    public bool Enabled { get; init; }

    public bool TryWrite(PostgresLogEntry entry)
    {
        if (!Enabled)
        {
            return true;
        }

        if (_entries.Writer.TryWrite(entry))
        {
            return true;
        }

        SelfLog.WriteLine(
            "PostgreSQL log queue is full; log {0} was not enqueued and remains unavailable to the database audit sink.",
            entry.LogId);
        return false;
    }

    public ValueTask<PostgresLogEntry> ReadAsync(CancellationToken cancellationToken) =>
        _entries.Reader.ReadAsync(cancellationToken);

    public bool TryRead(out PostgresLogEntry entry) =>
        _entries.Reader.TryRead(out entry!);
}
