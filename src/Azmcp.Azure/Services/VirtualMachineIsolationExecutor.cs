using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class VirtualMachineIsolationExecutor(
    IArmResourceClient armClient,
    IsolationSettings settings) : IVirtualMachineIsolationExecutor
{
    private const string InboundRuleName = "DenyAllInbound";
    private const string OutboundRuleName = "DenyAllOutbound";

    public Task<VirtualMachineBaseline> ReadBaselineAsync(
        string resourceId,
        Guid operationId,
        CancellationToken cancellationToken) =>
        ReadBaselineAsync(resourceId, operationId, isPreview: false, cancellationToken);

    public Task<VirtualMachineBaseline> ReadPreviewBaselineAsync(
        string resourceId,
        Guid operationId,
        CancellationToken cancellationToken) =>
        ReadBaselineAsync(resourceId, operationId, isPreview: true, cancellationToken);

    private async Task<VirtualMachineBaseline> ReadBaselineAsync(
        string resourceId,
        Guid operationId,
        bool isPreview,
        CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateVirtualMachine(resourceId))
        {
            throw new InvalidOperationException("The Virtual Machine resource ID is invalid.");
        }

        using var vmResponse = await armClient.ReadAsync(
            resourceId,
            settings.ComputeArmApiVersion,
            "read Virtual Machine network profile",
            isPreview,
            cancellationToken);
        await using var vmStream = await vmResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var vmDocument = await JsonDocument.ParseAsync(vmStream, cancellationToken: cancellationToken);
        var root = vmDocument.RootElement;
        var actualResourceId = ReadRequiredString(root, "id", "Virtual Machine GET returned no resource ID.");
        if (!AzureResourceId.Normalize(actualResourceId).Equals(
                AzureResourceId.Normalize(resourceId),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different Virtual Machine resource than requested.");
        }

        if (!root.TryGetProperty("properties", out var vmProperties)
            || !vmProperties.TryGetProperty("networkProfile", out var networkProfile)
            || networkProfile.ValueKind != JsonValueKind.Object
            || !networkProfile.TryGetProperty("networkInterfaces", out var networkInterfaces)
            || networkInterfaces.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                "Virtual Machine GET did not return a valid network interface list.");
        }

        var nicIds = networkInterfaces.EnumerateArray()
            .Select(item => ReadRequiredString(item, "id", "Virtual Machine NIC entry returned no resource ID."))
            .Select(AzureResourceId.Normalize)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (nicIds.Length == 0)
        {
            throw new InvalidOperationException("The Virtual Machine has no network interfaces to isolate.");
        }

        var nicStates = new List<VirtualMachineNicBaseline>(nicIds.Length);
        for (var index = 0; index < nicIds.Length; index++)
        {
            var nic = await ReadNetworkInterfaceAsync(nicIds[index], isPreview, cancellationToken);
            var isolationNsgId = BuildIsolationNsgId(nic.ResourceId, operationId, index);
            nicStates.Add(new VirtualMachineNicBaseline(
                nic.ResourceId,
                nic.Location,
                nic.ETag,
                nic.NetworkSecurityGroupId,
                isolationNsgId));
        }

        var hashInput = string.Join(
            '\n',
            new[] { AzureResourceId.Normalize(actualResourceId) }
                .Concat(nicStates.Select(nic => string.Join(
                    '|',
                    AzureResourceId.Normalize(nic.ResourceId),
                    nic.Location.ToLowerInvariant(),
                    nic.ETag ?? string.Empty,
                    nic.ExistingNetworkSecurityGroupId is null
                        ? string.Empty
                        : AzureResourceId.Normalize(nic.ExistingNetworkSecurityGroupId)))));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)));
        return new VirtualMachineBaseline(actualResourceId, hash, nicStates.ToArray());
    }

    public async Task ApplyIsolationAsync(
        VirtualMachineBaseline baseline,
        CancellationToken cancellationToken)
    {
        if (baseline.NetworkInterfaces.Length == 0)
        {
            throw new InvalidOperationException("The persisted VM baseline contains no network interfaces.");
        }

        foreach (var nic in baseline.NetworkInterfaces)
        {
            await CreateDenyAllNetworkSecurityGroupAsync(
                nic,
                baseline.NetworkDirection,
                cancellationToken);
        }

        foreach (var nic in baseline.NetworkInterfaces)
        {
            if (string.IsNullOrWhiteSpace(nic.ETag)
                || !EntityTagHeaderValue.TryParse(nic.ETag, out var etag))
            {
                throw new InvalidOperationException(
                    $"The NIC {nic.ResourceId} has no valid ETag for a conditional association update.");
            }

            var body = JsonSerializer.Serialize(new
            {
                properties = new
                {
                    networkSecurityGroup = new { id = nic.IsolationNetworkSecurityGroupId }
                }
            });
            using var response = await armClient.SendAsync(
                HttpMethod.Patch,
                nic.ResourceId,
                settings.NetworkArmApiVersion,
                "associate isolation NSG with NIC",
                body,
                etag,
                cancellationToken);
        }
    }

    public async Task<bool> IsIsolatedAsync(
        VirtualMachineBaseline baseline,
        CancellationToken cancellationToken)
    {
        var currentNicIds = await ReadVirtualMachineNicIdsAsync(baseline.ResourceId, cancellationToken);
        var expectedNicIds = baseline.NetworkInterfaces
            .Select(nic => AzureResourceId.Normalize(nic.ResourceId))
            .Order(StringComparer.Ordinal);
        if (!currentNicIds.SequenceEqual(expectedNicIds, StringComparer.Ordinal))
        {
            return false;
        }

        foreach (var expected in baseline.NetworkInterfaces)
        {
            var current = await ReadNetworkInterfaceAsync(expected.ResourceId, isPreview: false, cancellationToken);
            if (!string.Equals(
                    AzureResourceId.Normalize(current.NetworkSecurityGroupId ?? string.Empty),
                    AzureResourceId.Normalize(expected.IsolationNetworkSecurityGroupId),
                    StringComparison.Ordinal)
                || !await HasDenyAllRulesAsync(
                    expected,
                    baseline.NetworkDirection,
                    cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private async Task CreateDenyAllNetworkSecurityGroupAsync(
        VirtualMachineNicBaseline nic,
        string networkDirection,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            location = nic.Location,
            tags = new Dictionary<string, string>
            {
                ["managed-by"] = "azmcp-resource-quarantine"
            },
            properties = new
            {
                securityRules = BuildDenyAllRules(networkDirection)
            }
        });
        using var response = await armClient.SendAsync(
            HttpMethod.Put,
            nic.IsolationNetworkSecurityGroupId,
            settings.NetworkArmApiVersion,
            "create deny-all NSG",
            body,
            null,
            cancellationToken);
    }

    private async Task<bool> HasDenyAllRulesAsync(
        VirtualMachineNicBaseline nic,
        string networkDirection,
        CancellationToken cancellationToken)
    {
        using var response = await armClient.SendAsync(
            HttpMethod.Get,
            nic.IsolationNetworkSecurityGroupId,
            settings.NetworkArmApiVersion,
            "verify isolation NSG",
            null,
            null,
            cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var actualResourceId = ReadRequiredString(root, "id", "NSG GET returned no resource ID.");
        if (!AzureResourceId.Normalize(actualResourceId).Equals(
                AzureResourceId.Normalize(nic.IsolationNetworkSecurityGroupId),
                StringComparison.Ordinal))
        {
            return false;
        }

        if (!root.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty("securityRules", out var rules)
            || rules.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return networkDirection switch
        {
            VirtualMachineIsolationDirection.Inbound =>
                rules.GetArrayLength() == 1
                && HasDenyAllRule(rules, InboundRuleName, "Inbound"),
            VirtualMachineIsolationDirection.Outbound =>
                rules.GetArrayLength() == 1
                && HasDenyAllRule(rules, OutboundRuleName, "Outbound"),
            VirtualMachineIsolationDirection.Both =>
                rules.GetArrayLength() == 2
                && HasDenyAllRule(rules, InboundRuleName, "Inbound")
                && HasDenyAllRule(rules, OutboundRuleName, "Outbound"),
            _ => throw new InvalidOperationException("The VM isolation network direction is invalid.")
        };
    }

    private async Task<string[]> ReadVirtualMachineNicIdsAsync(
        string resourceId,
        CancellationToken cancellationToken)
    {
        using var response = await armClient.SendAsync(
            HttpMethod.Get,
            resourceId,
            settings.ComputeArmApiVersion,
            "read Virtual Machine network profile",
            null,
            null,
            cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var actualResourceId = ReadRequiredString(root, "id", "Virtual Machine GET returned no resource ID.");
        if (!AzureResourceId.Normalize(actualResourceId).Equals(
                AzureResourceId.Normalize(resourceId),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different Virtual Machine resource than requested.");
        }

        if (!root.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty("networkProfile", out var profile)
            || !profile.TryGetProperty("networkInterfaces", out var interfaces)
            || interfaces.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Virtual Machine GET returned an invalid network interface list.");
        }

        return interfaces.EnumerateArray()
            .Select(item => ReadRequiredString(item, "id", "Virtual Machine NIC entry returned no resource ID."))
            .Select(AzureResourceId.Normalize)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<NetworkInterfaceState> ReadNetworkInterfaceAsync(
        string resourceId,
        bool isPreview,
        CancellationToken cancellationToken)
    {
        using var response = await armClient.ReadAsync(
            resourceId,
            settings.NetworkArmApiVersion,
            "read NIC state",
            isPreview,
            cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var id = ReadRequiredString(root, "id", "NIC GET returned no resource ID.");
        if (!AzureResourceId.Normalize(id).Equals(
                AzureResourceId.Normalize(resourceId),
                StringComparison.Ordinal)
            || !AzureResourceId.TryValidateArmResource(id)
            || !id.Contains("/providers/microsoft.network/networkinterfaces/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ARM returned an invalid NIC resource ID.");
        }

        var location = ReadRequiredString(root, "location", "NIC GET returned no location.");
        string? networkSecurityGroupId = null;
        if (root.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("networkSecurityGroup", out var networkSecurityGroup)
            && networkSecurityGroup.ValueKind == JsonValueKind.Object)
        {
            networkSecurityGroupId = ReadRequiredString(
                networkSecurityGroup,
                "id",
                "NIC GET returned an invalid networkSecurityGroup association.");
        }

        return new NetworkInterfaceState(
            id,
            location,
            ReadETag(response),
            networkSecurityGroupId);
    }

    private static string BuildIsolationNsgId(string nicResourceId, Guid operationId, int index)
    {
        var marker = "/providers/Microsoft.Network/networkInterfaces/";
        var nicIndex = nicResourceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (nicIndex < 0)
        {
            throw new InvalidOperationException("A NIC resource ID could not be used to derive its NSG resource ID.");
        }

        return $"{nicResourceId[..nicIndex]}/providers/Microsoft.Network/networkSecurityGroups/azmcp-vmiso-{operationId:N}-{index}";
    }

    private static object[] BuildDenyAllRules(string networkDirection)
    {
        if (!VirtualMachineIsolationDirection.IsKnown(networkDirection))
        {
            throw new InvalidOperationException("The VM isolation network direction is invalid.");
        }

        var rules = new List<object>();
        if (networkDirection is VirtualMachineIsolationDirection.Inbound
            or VirtualMachineIsolationDirection.Both)
        {
            rules.Add(CreateDenyAllRule(InboundRuleName, "Inbound"));
        }

        if (networkDirection is VirtualMachineIsolationDirection.Outbound
            or VirtualMachineIsolationDirection.Both)
        {
            rules.Add(CreateDenyAllRule(OutboundRuleName, "Outbound"));
        }

        return rules.ToArray();
    }

    private static object CreateDenyAllRule(string name, string direction) => new
    {
        name,
        properties = new
        {
            priority = 100,
            protocol = "*",
            access = "Deny",
            direction,
            sourceAddressPrefix = "*",
            sourcePortRange = "*",
            destinationAddressPrefix = "*",
            destinationPortRange = "*"
        }
    };

    private static bool HasDenyAllRule(JsonElement rules, string name, string direction)
    {
        foreach (var rule in rules.EnumerateArray())
        {
            if (!rule.TryGetProperty("name", out var ruleName)
                || !string.Equals(ruleName.GetString(), name, StringComparison.Ordinal)
                || !rule.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            if (ReadOptionalString(properties, "access") == "Deny"
                && ReadOptionalString(properties, "direction") == direction
                && ReadOptionalString(properties, "protocol") == "*"
                && ReadOptionalString(properties, "sourceAddressPrefix") == "*"
                && ReadOptionalString(properties, "sourcePortRange") == "*"
                && ReadOptionalString(properties, "destinationAddressPrefix") == "*"
                && ReadOptionalString(properties, "destinationPortRange") == "*"
                && properties.TryGetProperty("priority", out var priority)
                && priority.TryGetInt32(out var priorityValue)
                && priorityValue == 100)
            {
                return true;
            }
        }

        return false;
    }

    private static string ReadRequiredString(JsonElement value, string name, string error) =>
        value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(property.GetString())
                ? property.GetString()!
                : throw new InvalidOperationException(error);

    private static string? ReadOptionalString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? ReadETag(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } parsed)
        {
            return parsed.Tag;
        }

        if (!response.Headers.TryGetValues("ETag", out var values))
        {
            return null;
        }

        var raw = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var opaqueTag = raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? raw[2..].Trim() : raw;
        if (opaqueTag.Contains('"', StringComparison.Ordinal)
            || !EntityTagHeaderValue.TryParse($"\"{opaqueTag}\"", out parsed))
        {
            return null;
        }

        return raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase)
            ? new EntityTagHeaderValue(parsed.Tag, isWeak: true).Tag
            : parsed.Tag;
    }

    private sealed record NetworkInterfaceState(
        string ResourceId,
        string Location,
        string? ETag,
        string? NetworkSecurityGroupId);
}
