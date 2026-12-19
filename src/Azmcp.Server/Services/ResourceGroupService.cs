using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azure;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using Azure.ResourceManager.Resources;

namespace Azmcp.Server.Services;

public sealed class ResourceGroupService(
    IAzureTokenCredentialProvider credentialProvider,
    IHttpClientFactory httpClientFactory,
    AzureCloudSettings cloud) : IResourceGroupService
{
    public async Task<ResourceGroupCreateResult> CreateAsync(
        ResourceGroupCreateOptions options,
        CancellationToken cancellationToken)
    {
        options.Validate();
        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        using var httpClient = httpClientFactory.CreateClient("arm");
        var clientOptions = new ArmClientOptions
        {
            Environment = cloud.ArmEnvironment,
            Transport = new HttpClientTransport(httpClient)
        };
        var client = new ArmClient(credential, defaultSubscriptionId: null, options: clientOptions);
        var subscription = await ResolveSubscriptionAsync(client, options.Subscription, cancellationToken);
        var groups = subscription.GetResourceGroups();
        var existing = await groups.GetIfExistsAsync(options.ResourceGroup, cancellationToken);
        if (existing.HasValue)
        {
            var group = existing.Value
                ?? throw new InvalidOperationException("Azure returned an empty resource group response.");
            if (!string.Equals(group.Data.Location.ToString(), options.Location, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolInputException(
                    "The resource group already exists in a different location. Choose another name or use its existing location.",
                    409);
            }

            return ToResult(group.Data, created: false);
        }

        var operation = await groups.CreateOrUpdateAsync(
            WaitUntil.Started,
            options.ResourceGroup,
            new ResourceGroupData(options.Location),
            cancellationToken);
        var completed = await operation.WaitForCompletionAsync(cancellationToken);
        return ToResult(completed.Value.Data, created: true);
    }

    private static async Task<SubscriptionResource> ResolveSubscriptionAsync(
        ArmClient client,
        string subscription,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(subscription, out var id))
        {
            return client.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(id.ToString()));
        }

        SubscriptionResource? match = null;
        await foreach (var candidate in client.GetSubscriptions().GetAllAsync(cancellationToken).WithCancellation(cancellationToken))
        {
            if (!string.Equals(candidate.Data.DisplayName, subscription, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null)
            {
                throw new ToolInputException("The subscription display name is ambiguous. Supply its subscription ID.");
            }

            match = candidate;
        }

        return match ?? throw new ToolInputException("No accessible subscription matches the supplied display name.", 404);
    }

    private static ResourceGroupCreateResult ToResult(ResourceGroupData data, bool created) =>
        new(data.Id.ToString(), data.Name, data.Location.ToString(), created);
}
