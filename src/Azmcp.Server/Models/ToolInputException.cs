namespace Azmcp.Server.Models;

public sealed class ToolInputException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}
