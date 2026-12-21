using Azmcp.Server.Models;
using Azure.Identity;

namespace Azmcp.Server.Authentication;

public sealed record AzureCloudSettings(
    Uri AuthorityHost,
    Uri ArmEndpoint,
    string ArmTokenScope,
    string PostgresTokenScope)
{
    public static AzureCloudSettings Load(IConfiguration configuration) =>
        configuration["AzureAuth:Cloud"] switch
        {
            null or "AzurePublic" => new(
                AzureAuthorityHosts.AzurePublicCloud,
                new Uri("https://management.azure.com/"),
                "https://management.azure.com//.default",
                "https://ossrdbms-aad.database.windows.net/.default"),
            "AzureChina" => new(
                AzureAuthorityHosts.AzureChina,
                new Uri("https://management.chinacloudapi.cn/"),
                "https://management.chinacloudapi.cn//.default",
                "https://ossrdbms-aad.database.chinacloudapi.cn/.default"),
            _ => throw new ToolInputException("AzureAuth__Cloud must be AzurePublic or AzureChina.")
        };
}
