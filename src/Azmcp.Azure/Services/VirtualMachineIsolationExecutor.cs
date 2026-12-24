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
    private const int NsgProvisioningPollAttempts = 30;
    private static readonly TimeSpan NsgProvisioningPollInterval = TimeSpan.FromSeconds(1);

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

        var updates = new List<NetworkInterfaceUpdate>(baseline.NetworkInterfaces.Length);
        foreach (var nic in baseline.NetworkInterfaces)
        {
            updates.Add(await BuildNetworkInterfaceUpdateAsync(nic, cancellationToken));
        }

        foreach (var nic in baseline.NetworkInterfaces)
        {
            await CreateDenyAllNetworkSecurityGroupAsync(
                nic,
                baseline.NetworkDirection,
                cancellationToken);
        }

        foreach (var update in updates)
        {
            using var response = await armClient.SendAsync(
                HttpMethod.Put,
                update.ResourceId,
                settings.NetworkArmApiVersion,
                "associate isolation NSG with NIC",
                update.Body,
                update.ETag,
                cancellationToken);
        }
    }

    private async Task<NetworkInterfaceUpdate> BuildNetworkInterfaceUpdateAsync(
        VirtualMachineNicBaseline nic,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(nic.ETag)
            || !EntityTagHeaderValue.TryParse(nic.ETag, out var expectedEtag))
        {
            throw new InvalidOperationException(
                $"The NIC {nic.ResourceId} has no valid ETag for a conditional association update.");
        }

        using var response = await armClient.SendAsync(
            HttpMethod.Get,
            nic.ResourceId,
            settings.NetworkArmApiVersion,
            "read NIC update state",
            null,
            null,
            cancellationToken);
        var currentEtagText = ReadETag(response);
        if (string.IsNullOrWhiteSpace(currentEtagText)
            || !EntityTagHeaderValue.TryParse(currentEtagText, out var currentEtag))
        {
            throw new InvalidOperationException(
                $"The NIC {nic.ResourceId} returned no valid ETag for a conditional association update.");
        }

        if (!string.Equals(expectedEtag.Tag, currentEtag.Tag, StringComparison.Ordinal))
        {
            throw new ArmRequestException(412, "validate NIC ETag before association update");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var actualResourceId = ReadRequiredString(root, "id", "NIC GET returned no resource ID.");
        if (!AzureResourceId.Normalize(actualResourceId).Equals(
                AzureResourceId.Normalize(nic.ResourceId),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ARM returned a different NIC than requested for update.");
        }

        var location = ReadRequiredString(root, "location", "NIC GET returned no location.");
        if (!root.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty("ipConfigurations", out var ipConfigurations)
            || ipConfigurations.ValueKind != JsonValueKind.Array
            || ipConfigurations.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("NIC GET returned no writable IP configurations.");
        }

        return new NetworkInterfaceUpdate(
            nic.ResourceId,
            BuildNetworkInterfaceUpdateBody(
                root,
                properties,
                ipConfigurations,
                location,
                nic.IsolationNetworkSecurityGroupId),
            currentEtag);
    }

    private static string BuildNetworkInterfaceUpdateBody(
        JsonElement root,
        JsonElement properties,
        JsonElement ipConfigurations,
        string location,
        string isolationNetworkSecurityGroupId)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("location", location);
        if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
        {
            writer.WritePropertyName("tags");
            tags.WriteTo(writer);
        }

        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        writer.WritePropertyName("networkSecurityGroup");
        writer.WriteStartObject();
        writer.WriteString("id", isolationNetworkSecurityGroupId);
        writer.WriteEndObject();
        writer.WritePropertyName("ipConfigurations");
        writer.WriteStartArray();
        foreach (var ipConfiguration in ipConfigurations.EnumerateArray())
        {
            writer.WriteStartObject();
            writer.WriteString(
                "name",
                ReadRequiredString(
                    ipConfiguration,
                    "name",
                    "NIC GET returned an IP configuration without a name."));
            if (!ipConfiguration.TryGetProperty("properties", out var ipProperties)
                || ipProperties.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    "NIC GET returned invalid IP configuration properties.");
            }

            writer.WritePropertyName("properties");
            writer.WriteStartObject();
            foreach (var property in ipProperties.EnumerateObject())
            {
                if (!property.NameEquals("provisioningState"))
                {
                    property.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        WriteWritableProperty(properties, writer, "enableAcceleratedNetworking");
        WriteWritableProperty(properties, writer, "enableIPForwarding");
        WriteWritableProperty(properties, writer, "disableTcpStateTracking");
        WriteWritableProperty(properties, writer, "nicType");
        WriteWritableProperty(properties, writer, "auxiliaryMode");
        WriteWritableProperty(properties, writer, "auxiliarySku");
        WriteWritableProperty(properties, writer, "hostedWorkloads");
        WriteWritableProperty(properties, writer, "tapConfigurations");
        if (properties.TryGetProperty("dnsSettings", out var dnsSettings)
            && dnsSettings.ValueKind == JsonValueKind.Object
            && dnsSettings.TryGetProperty("dnsServers", out var dnsServers))
        {
            writer.WritePropertyName("dnsSettings");
            writer.WriteStartObject();
            writer.WritePropertyName("dnsServers");
            dnsServers.WriteTo(writer);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteWritableProperty(
        JsonElement source,
        Utf8JsonWriter writer,
        string name)
    {
        if (source.TryGetProperty(name, out var value)
            && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            writer.WritePropertyName(name);
            value.WriteTo(writer);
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
        var body = BuildDenyAllNetworkSecurityGroupBody(nic.Location, networkDirection);
        using var response = await armClient.SendAsync(
            HttpMethod.Put,
            nic.IsolationNetworkSecurityGroupId,
            settings.NetworkArmApiVersion,
            "create deny-all NSG",
            body,
            null,
            cancellationToken);
        await WaitForNetworkSecurityGroupAsync(nic.IsolationNetworkSecurityGroupId, cancellationToken);
    }

    private async Task WaitForNetworkSecurityGroupAsync(
        string resourceId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= NsgProvisioningPollAttempts; attempt++)
        {
            using var response = await armClient.SendAsync(
                HttpMethod.Get,
                resourceId,
                settings.NetworkArmApiVersion,
                "read isolation NSG provisioning state",
                null,
                null,
                cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken);
            var root = document.RootElement;
            var actualResourceId = ReadRequiredString(
                root,
                "id",
                "Isolation NSG GET returned no resource ID.");
            if (!AzureResourceId.Normalize(actualResourceId).Equals(
                    AzureResourceId.Normalize(resourceId),
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "ARM returned a different isolation NSG than requested.");
            }

            if (!root.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    "Isolation NSG GET returned invalid properties.");
            }

            var provisioningState = ReadRequiredString(
                properties,
                "provisioningState",
                "Isolation NSG GET returned no provisioning state.");
            if (provisioningState.Equals("Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!provisioningState.Equals("Updating", StringComparison.OrdinalIgnoreCase)
                && !provisioningState.Equals("Creating", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Isolation NSG entered terminal provisioning state {provisioningState}.");
            }

            if (attempt < NsgProvisioningPollAttempts)
            {
                await Task.Delay(NsgProvisioningPollInterval, cancellationToken);
            }
        }

        throw new HttpRequestException(
            "Isolation NSG did not reach Succeeded within the bounded provisioning window.");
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

    private static string BuildDenyAllNetworkSecurityGroupBody(
        string location,
        string networkDirection)
    {
        if (!VirtualMachineIsolationDirection.IsKnown(networkDirection))
        {
            throw new InvalidOperationException("The VM isolation network direction is invalid.");
        }

        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("location", location);
        writer.WritePropertyName("tags");
        writer.WriteStartObject();
        writer.WriteString("managed-by", "azmcp-resource-quarantine");
        writer.WriteEndObject();
        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        writer.WritePropertyName("securityRules");
        writer.WriteStartArray();
        if (networkDirection is VirtualMachineIsolationDirection.Inbound
            or VirtualMachineIsolationDirection.Both)
        {
            WriteDenyAllRule(writer, InboundRuleName, "Inbound");
        }

        if (networkDirection is VirtualMachineIsolationDirection.Outbound
            or VirtualMachineIsolationDirection.Both)
        {
            WriteDenyAllRule(writer, OutboundRuleName, "Outbound");
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteDenyAllRule(
        Utf8JsonWriter writer,
        string name,
        string direction)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        writer.WriteNumber("priority", 100);
        writer.WriteString("protocol", "*");
        writer.WriteString("access", "Deny");
        writer.WriteString("direction", direction);
        writer.WriteString("sourceAddressPrefix", "*");
        writer.WriteString("sourcePortRange", "*");
        writer.WriteString("destinationAddressPrefix", "*");
        writer.WriteString("destinationPortRange", "*");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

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
            return parsed.ToString();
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

    private sealed record NetworkInterfaceUpdate(
        string ResourceId,
        string Body,
        EntityTagHeaderValue ETag);
}
