namespace Azmcp.Server.Services;

public sealed class ArmRequestException(
    int status,
    string operation,
    TimeSpan? retryAfter = null) : Exception(
    $"ARM {operation} failed with HTTP {status}.")
{
    public int Status { get; } = status;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}
