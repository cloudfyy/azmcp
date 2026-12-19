using Azure.Core;
using Azure.Identity;

namespace Azmcp.Server.Authentication;

public sealed class HostingEnvironmentTokenCredentialProvider(
    IConfiguration configuration,
    AzureCloudSettings cloud) : IAzureTokenCredentialProvider
{
    private readonly TokenCredential _credential = CreateCredential(configuration, cloud);

    public Task<TokenCredential> GetCredentialAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_credential);
    }

    private static ChainedTokenCredential CreateCredential(IConfiguration configuration, AzureCloudSettings cloud)
    {
        var clientId = configuration["AzureAuth:ManagedIdentityClientId"];
        var identity = string.IsNullOrWhiteSpace(clientId)
            ? ManagedIdentityId.SystemAssigned
            : ManagedIdentityId.FromUserAssignedClientId(clientId);
        var cliOptions = new AzureCliCredentialOptions();
        if (configuration["Entra:TenantId"] is { Length: > 0 } tenant)
        {
            cliOptions.TenantId = tenant;
        }

        return new ChainedTokenCredential(
            new EnvironmentCredential(new EnvironmentCredentialOptions { AuthorityHost = cloud.AuthorityHost }),
            new ManagedIdentityCredential(new ManagedIdentityCredentialOptions(identity)),
            new AzureCliCredential(cliOptions));
    }
}
