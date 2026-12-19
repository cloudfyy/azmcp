using System.Text.Json;

namespace Azmcp.Server.Models;

public sealed record ResourceGroupCreateOptions(string Subscription, string ResourceGroup, string Location)
{
    public static ResourceGroupCreateOptions Parse(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Keys.Any(key => key is not ("subscription" or "resourceGroup" or "location")))
        {
            throw new ToolInputException("Provide only subscription, resourceGroup, and location.");
        }

        var options = new ResourceGroupCreateOptions(
            ReadString(arguments, "subscription"),
            ReadString(arguments, "resourceGroup"),
            ReadString(arguments, "location"));
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Subscription) || Subscription.Length > 256
            || Subscription != Subscription.Trim() || Subscription.Any(char.IsControl)
            || (Guid.TryParse(Subscription, out var subscription) && subscription == Guid.Empty))
        {
            throw new ToolInputException("subscription must be a nonempty subscription ID or exact display name.");
        }

        if (string.IsNullOrWhiteSpace(ResourceGroup) || ResourceGroup.Length > 90 || ResourceGroup[^1] == '.'
            || !ResourceGroup.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.' or '(' or ')'))
        {
            throw new ToolInputException(
                "resourceGroup must contain 1-90 letters, digits, underscores, hyphens, periods, or parentheses, and must not end with a period.");
        }

        if (string.IsNullOrWhiteSpace(Location) || Location.Length > 64 || !Location.All(char.IsAsciiLetterOrDigit))
        {
            throw new ToolInputException("location must be an Azure region name such as eastus or westeurope.");
        }
    }

    private static string ReadString(IDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new ToolInputException($"The {name} argument is required and must be a string.");
        }

        return value.GetString()
            ?? throw new ToolInputException($"The {name} argument must not be null.");
    }
}
