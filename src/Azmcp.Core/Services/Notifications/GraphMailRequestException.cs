namespace Azmcp.Server.Services.Notifications;

public sealed class GraphMailRequestException(int status) :
    Exception($"Microsoft Graph sendMail failed with HTTP {status}.")
{
    public int Status { get; } = status;
}
