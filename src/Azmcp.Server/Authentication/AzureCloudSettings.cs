using Azmcp.Server.Models;
using Azure.Identity;
using Azure.ResourceManager;

namespace Azmcp.Server.Authentication;

public sealed record AzureCloudSettings(Uri AuthorityHost, ArmEnvironment ArmEnvironment)
{
    public static AzureCloudSettings Load(IConfiguration configuration) =>
        configuration["AzureAuth:Cloud"] switch
        {
            null or "AzurePublic" => new(AzureAuthorityHosts.AzurePublicCloud, ArmEnvironment.AzurePublicCloud),
            "AzureChina" => new(AzureAuthorityHosts.AzureChina, ArmEnvironment.AzureChina),
            _ => throw new ToolInputException("AzureAuth__Cloud must be AzurePublic or AzureChina.")
        };
}
