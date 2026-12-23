namespace Azmcp.Server.Authentication;

public interface IAzureAccessTokenProvider
{
    Task<string> GetAccessTokenAsync(string scope, CancellationToken cancellationToken);
}
