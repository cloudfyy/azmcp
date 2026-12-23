using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azure.Core;

namespace Azmcp.Server.Services;

public sealed class VirtualMachineIsolationExecutor(
    IAzureTokenCredentialProvider credentialProvider,
    IHttpClientFactory httpClientFactory,
    AzureCloudSettings cloud,
    IsolationSettings settings) : IVirtualMachineIsolationExecutor
{
    private const string InboundRuleName = "DenyAllInbound";
    private const string OutboundRuleName = "DenyAllOutbound";

    public async Task<VirtualMachineBaseline> ReadBaselineAsync(
        string resourceId,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateVirtualMachine(resourceId))
        {
            throw new InvalidOperationException("The Virtual Machine resource ID is invalid.");
        }

        using var vmResponse = await SendAsync(
            HttpMethod.Get,
            resourceId,
            settings.ComputeArmApiVersion,
            null,
            null,
            cancellationToken);
        await EnsureSuccessAsync(vmResponse, "read Virtual Machine network profile");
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
            var nic = await ReadNetworkInterfaceAsync(nicIds[index], cancellationToken);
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
            await CreateDenyAllNetworkSecurityGroupAsync(nic, cancellationToken);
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
            using var response = await SendAsync(
                HttpMethod.Patch,
                nic.ResourceId,
                settings.NetworkArmApiVersion,
                body,
                etag,
                cancellationToken);
            await EnsureSuccessAsync(response, "associate isolation NSG with NIC");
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
            var current = await ReadNetworkInterfaceAsync(expected.ResourceId, cancellationToken);
            if (!string.Equals(
                    AzureResourceId.Normalize(current.NetworkSecurityGroupId ?? string.Empty),
                    AzureResourceId.Normalize(expected.IsolationNetworkSecurityGroupId),
                    StringComparison.Ordinal)
                || !await HasDenyAllRulesAsync(expected, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private async Task CreateDenyAllNetworkSecurityGroupAsync(
        VirtualMachineNicBaseline nic,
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
                securityRules = new object[]
                {
                    new
                    {
                        name = InboundRuleName,
                        properties = new
                        {
                            priority = 100,
                            protocol = "*",
                            access = "Deny",
                            direction = "Inbound",
                            sourceAddressPrefix = "*",
                            sourcePortRange = "*",
                            destinationAddressPrefix = "*",
                            destinationPortRange = "*"
                        }
                    },
                    new
                    {
                        name = OutboundRuleName,
                        properties = new
                        {
                            priority = 100,
                            protocol = "*",
                            access = "Deny",
                            direction = "Outbound",
                            sourceAddressPrefix = "*",
                            sourcePortRange = "*",
                            destinationAddressPrefix = "*",
                            destinationPortRange = "*"
                        }
                    }
                }
            }
        });
        using var response = await SendAsync(
            HttpMethod.Put,
            nic.IsolationNetworkSecurityGroupId,
            settings.NetworkArmApiVersion,
            body,
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, "create deny-all NSG");
    }

    private async Task<bool> HasDenyAllRulesAsync(
        VirtualMachineNicBaseline nic,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            nic.IsolationNetworkSecurityGroupId,
            settings.NetworkArmApiVersion,
            null,
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, "verify isolation NSG");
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
            || rules.ValueKind != JsonValueKind.Array
            || rules.GetArrayLength() != 2)
        {
            return false;
        }

        return HasDenyAllRule(rules, InboundRuleName, "Inbound")
            && HasDenyAllRule(rules, OutboundRuleName, "Outbound");
    }

    private async Task<string[]> ReadVirtualMachineNicIdsAsync(
        string resourceId,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            resourceId,
            settings.ComputeArmApiVersion,
            null,
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, "read Virtual Machine network profile");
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
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            resourceId,
            settings.NetworkArmApiVersion,
            null,
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, "read NIC state");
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

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string resourceId,
        string apiVersion,
        string? body,
        EntityTagHeaderValue? etag,
        CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateArmResource(resourceId))
        {
            throw new InvalidOperationException("An ARM resource ID is invalid.");
        }

        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        var token = await credential.GetTokenAsync(
            new TokenRequestContext([cloud.ArmTokenScope]),
            cancellationToken);
        var uri = new Uri(
            cloud.ArmEndpoint,
            $"{resourceId.TrimStart('/')}?api-version={apiVersion}");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Accept.ParseAdd("application/json");
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var client = httpClientFactory.CreateClient("arm");
        return await client.SendAsync(request, cancellationToken);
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

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        await response.Content.CopyToAsync(Stream.Null);
        throw new ArmRequestException((int)response.StatusCode, operation);
    }

    private sealed record NetworkInterfaceState(
        string ResourceId,
        string Location,
        string? ETag,
        string? NetworkSecurityGroupId);
}
