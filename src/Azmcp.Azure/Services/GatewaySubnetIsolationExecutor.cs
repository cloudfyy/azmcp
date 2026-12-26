using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class GatewaySubnetIsolationExecutor(
    IArmResourceClient armClient,
    IsolationSettings settings) : IGatewaySubnetIsolationExecutor
{
    private const string IsolationPurpose = "application-gateway-isolation";
    private static readonly string[] WritableSubnetProperties =
    [
        "addressPrefix", "addressPrefixes", "networkSecurityGroup", "routeTable", "natGateway",
        "serviceEndpoints", "serviceEndpointPolicies", "delegations", "privateEndpointNetworkPolicies",
        "privateLinkServiceNetworkPolicies", "ipAllocations", "defaultOutboundAccess", "sharingScope"
    ];

    private static readonly string[] ReadOnlySubnetProperties =
    [
        "provisioningState", "ipConfigurations", "privateEndpoints", "resourceNavigationLinks",
        "serviceAssociationLinks", "applicationGatewayIPConfigurations", "purpose"
    ];

    private static readonly string[] WritableSecurityRuleProperties =
    [
        "description", "protocol", "sourcePortRange", "destinationPortRange", "sourceAddressPrefix",
        "destinationAddressPrefix", "access", "priority", "direction", "sourcePortRanges",
        "destinationPortRanges", "sourceAddressPrefixes", "destinationAddressPrefixes",
        "sourceApplicationSecurityGroups", "destinationApplicationSecurityGroups"
    ];

    public async Task<GatewaySubnetIsolationBaseline> ReadPreviewAsync(
        string gatewayId,
        Guid operationId,
        bool preview,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
        {
            throw new ToolInputException("A nonempty operation ID is required for Application Gateway isolation.");
        }

        gatewayId = AzureResourceId.Normalize(gatewayId);
        if (!AzureResourceId.TryValidateApplicationGateway(gatewayId))
        {
            throw new ToolInputException("An exact Application Gateway resource ID is required.");
        }

        settings.EnsureCanIsolate(gatewayId);
        var (gateway, gatewayETag) = await ReadResourceAsync(
            gatewayId,
            "read Application Gateway",
            preview,
            cancellationToken);
        var gatewayProperties = Object(gateway, "properties");
        var sku = Text(Object(gatewayProperties, "sku"), "tier");
        Require(sku is "Standard_v2" or "WAF_v2",
            "Application Gateway isolation supports only Standard_v2 and WAF_v2.");
        Require(Text(gatewayProperties, "operationalState") == "Running"
            && Text(gatewayProperties, "provisioningState") == "Succeeded",
            "Application Gateway isolation requires a running, provisioned gateway.");

        var gatewayIpConfigurations = Items(gatewayProperties, "gatewayIPConfigurations");
        Require(gatewayIpConfigurations.Length == 1,
            "Application Gateway isolation requires exactly one gateway subnet reference.");
        var subnetId = AzureResourceId.Normalize(
            Reference(Object(gatewayIpConfigurations[0], "properties"), "subnet"));
        Require(AzureResourceId.TryValidateVirtualNetworkSubnet(subnetId),
            "Application Gateway returned an invalid subnet reference.");
        settings.EnsureCanIsolate(subnetId);

        var (subnet, subnetETag) = await ReadResourceAsync(
            subnetId,
            "read Application Gateway subnet",
            preview,
            cancellationToken);
        ValidateDedicatedSubnet(subnet, gatewayId);
        var subnetProperties = Object(subnet, "properties");
        Require(OptionalText(subnetProperties, "provisioningState") is null or "Succeeded",
            "The Application Gateway subnet is not provisioned.");

        var location = Text(gateway, "location");
        var isolationNsgId = BuildIsolationNsgId(subnetId, operationId);
        settings.EnsureCanIsolate(isolationNsgId);

        var existingNsgId = OptionalReference(subnetProperties, "networkSecurityGroup");
        string? existingNsgETag = null;
        string[] outboundRules = [];
        JsonElement? existingNsg = null;
        if (existingNsgId is not null)
        {
            existingNsgId = AzureResourceId.Normalize(existingNsgId);
            Require(AzureResourceId.TryValidateNetworkSecurityGroup(existingNsgId),
                "The Application Gateway subnet has an invalid NSG reference.");
            settings.EnsureCanIsolate(existingNsgId);
            var read = await ReadResourceAsync(existingNsgId, "read Application Gateway subnet NSG", preview, cancellationToken);
            existingNsg = read.Body;
            existingNsgETag = read.ETag;
            if (SameId(existingNsgId, isolationNsgId))
            {
                Require(IsExactIsolationNsg(read.Body, operationId, gatewayId, subnetId),
                    "The operation-specific isolation NSG has invalid ownership or rules.");
                var existingHash = HashNode(BuildWritableNsg(read.Body));
                return new(
                    operationId,
                    gatewayId,
                    subnetId,
                    Text(gateway, "location"),
                    gatewayETag,
                    subnetETag,
                    null,
                    null,
                    existingNsgId,
                    [],
                    HashSubnet(subnet),
                    existingHash,
                    true);
            }

            outboundRules = ReadOutboundRules(read.Body);
        }

        var desiredNsg = BuildIsolationNsgBody(
            operationId,
            gatewayId,
            subnetId,
            location,
            outboundRules);
        return new(
            operationId,
            gatewayId,
            subnetId,
            location,
            gatewayETag,
            subnetETag,
            existingNsgId,
            existingNsgETag,
            isolationNsgId,
            outboundRules,
            HashSubnet(subnet),
            HashNode(desiredNsg),
            false);
    }

    public async Task<bool> IsIsolatedAsync(
        GatewaySubnetIsolationBaseline baseline,
        CancellationToken cancellationToken)
    {
        ValidateBaseline(baseline);
        var (gateway, _) = await ReadResourceAsync(
            baseline.GatewayId,
            "verify Application Gateway",
            false,
            cancellationToken);
        var gatewayProperties = Object(gateway, "properties");
        Require(Text(gatewayProperties, "operationalState") == "Running"
            && Text(gatewayProperties, "provisioningState") == "Succeeded",
            "Application Gateway is not running and provisioned during verification.");
        Require(GatewaySubnetId(gatewayProperties) == AzureResourceId.Normalize(baseline.SubnetId),
            "Application Gateway no longer references the previewed subnet.");

        var (subnet, _) = await ReadResourceAsync(
            baseline.SubnetId,
            "verify Application Gateway subnet",
            false,
            cancellationToken);
        ValidateDedicatedSubnet(subnet, baseline.GatewayId);
        if (!SameId(OptionalReference(Object(subnet, "properties"), "networkSecurityGroup"),
                baseline.IsolationNetworkSecurityGroupId)
            || HashSubnet(subnet) != baseline.SubnetContentHash)
        {
            return false;
        }

        try
        {
            var (nsg, _) = await ReadResourceAsync(
                baseline.IsolationNetworkSecurityGroupId,
                "verify Application Gateway isolation NSG",
                false,
                cancellationToken);
                return IsExactIsolationNsg(
                    nsg,
                    baseline.OperationId,
                    baseline.GatewayId,
                    baseline.SubnetId)
                && HashNode(BuildWritableNsg(nsg)) == baseline.IsolationNetworkSecurityGroupHash;
        }
        catch (ArmRequestException exception) when (exception.Status == 404)
        {
            return false;
        }
    }

    public async Task ApplyAsync(
        GatewaySubnetIsolationBaseline baseline,
        CancellationToken cancellationToken)
    {
        ValidateBaseline(baseline);
        if (await IsIsolatedAsync(baseline, cancellationToken))
        {
            return;
        }

        var current = await ReadPreviewAsync(
            baseline.GatewayId,
            baseline.OperationId,
            false,
            cancellationToken);
        Require(!current.IsIsolated
            && current.GatewayETag == baseline.GatewayETag
            && current.SubnetContentHash == baseline.SubnetContentHash
            && SameId(current.ExistingNetworkSecurityGroupId, baseline.ExistingNetworkSecurityGroupId)
            && current.ExistingNetworkSecurityGroupETag == baseline.ExistingNetworkSecurityGroupETag
            && current.IsolationNetworkSecurityGroupHash == baseline.IsolationNetworkSecurityGroupHash,
            "The Application Gateway, subnet, or original NSG changed since preview.");

        var desiredNsg = BuildIsolationNsgBody(
            baseline.OperationId,
            baseline.GatewayId,
            baseline.SubnetId,
            baseline.Location,
            baseline.OriginalOutboundSecurityRules);
        var nsgExists = true;
        try
        {
            var (nsg, _) = await ReadResourceAsync(
                baseline.IsolationNetworkSecurityGroupId,
                "read operation-specific Application Gateway isolation NSG",
                false,
                cancellationToken);
                Require(IsExactIsolationNsg(
                    nsg,
                    baseline.OperationId,
                    baseline.GatewayId,
                    baseline.SubnetId)
                && HashNode(BuildWritableNsg(nsg)) == baseline.IsolationNetworkSecurityGroupHash,
                "The operation-specific isolation NSG already exists with different ownership or contents.");
        }
        catch (ArmRequestException exception) when (exception.Status == 404)
        {
            nsgExists = false;
        }

        if (!nsgExists)
        {
            using var create = await armClient.SendAsync(
                HttpMethod.Put,
                baseline.IsolationNetworkSecurityGroupId,
                settings.GatewayArmApiVersion,
                "create Application Gateway isolation NSG",
                desiredNsg.ToJsonString(),
                null,
                EntityTagHeaderValue.Any,
                cancellationToken);
            EnsureSuccess(create, "create Application Gateway isolation NSG");
        }

        var createdNsg = await ReadProvisionedNsgAsync(
            baseline.IsolationNetworkSecurityGroupId,
            cancellationToken);
        Require(IsExactIsolationNsg(
                createdNsg,
                baseline.OperationId,
                baseline.GatewayId,
                baseline.SubnetId)
            && HashNode(BuildWritableNsg(createdNsg)) == baseline.IsolationNetworkSecurityGroupHash,
            "The operation-specific isolation NSG could not be verified.");

        var (freshSubnet, freshSubnetETag) = await ReadResourceAsync(
            baseline.SubnetId,
            "refresh Application Gateway subnet before isolation",
            false,
            cancellationToken);
        ValidateDedicatedSubnet(freshSubnet, baseline.GatewayId);
        Require(HashSubnet(freshSubnet) == baseline.SubnetContentHash
            && SameId(OptionalReference(Object(freshSubnet, "properties"), "networkSecurityGroup"),
                baseline.ExistingNetworkSecurityGroupId),
            "The Application Gateway subnet changed before NSG association.");

        var subnetBody = BuildWritableSubnet(freshSubnet, baseline.IsolationNetworkSecurityGroupId);
        using var update = await armClient.SendAsync(
            HttpMethod.Put,
            baseline.SubnetId,
            settings.GatewayArmApiVersion,
            "associate Application Gateway isolation NSG",
            subnetBody.ToJsonString(),
            ExactETag(freshSubnetETag),
            cancellationToken);
        EnsureSuccess(update, "associate Application Gateway isolation NSG");
    }

    private async Task<JsonElement> ReadProvisionedNsgAsync(
        string networkSecurityGroupId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 21; attempt++)
        {
            try
            {
                var (nsg, _) = await ReadResourceAsync(
                    networkSecurityGroupId,
                    "verify created Application Gateway isolation NSG",
                    false,
                    cancellationToken);
                var state = OptionalText(Object(nsg, "properties"), "provisioningState");
                if (state is null or "Succeeded")
                {
                    return nsg;
                }

                Require(state is "Updating" or "Creating",
                    "The operation-specific isolation NSG provisioning failed.");
            }
            catch (ArmRequestException exception) when (exception.Status == 404 && attempt < 20)
            {
            }

            if (attempt < 20)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
        }

        throw new ToolInputException(
            "The operation-specific isolation NSG did not finish provisioning within 60 seconds.",
            409);
    }

    private async Task<(JsonElement Body, string ETag)> ReadResourceAsync(
        string resourceId,
        string operation,
        bool preview,
        CancellationToken cancellationToken)
    {
        using var response = await armClient.ReadAsync(
            resourceId,
            settings.GatewayArmApiVersion,
            operation,
            preview,
            cancellationToken);
        EnsureSuccess(response, operation);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        var body = document.RootElement;
        Require(SameId(Text(body, "id"), resourceId), "ARM returned a different resource ID.");

        var bodyTag = OptionalText(body, "etag");
        if (response.Headers.TryGetValues("ETag", out var headerValues))
        {
            var headers = headerValues.ToArray();
            Require(headers.Length == 1, "ARM returned ambiguous ETags.");
            var headerTag = ExactETag(headers[0]).ToString();
            Require(bodyTag is null || ExactETag(bodyTag).ToString() == headerTag,
                "ARM returned inconsistent ETags.");
            return (body.Clone(), headerTag);
        }

        return (body.Clone(), ExactETag(bodyTag).ToString());
    }

    private static void ValidateDedicatedSubnet(JsonElement subnet, string gatewayId)
    {
        OnlyFields(subnet, "id", "name", "type", "etag", "properties", "systemData");
        var properties = Object(subnet, "properties");
        OnlyFields(properties, [.. WritableSubnetProperties, .. ReadOnlySubnetProperties]);
        Require(Items(properties, "privateEndpoints").Length == 0,
            "The Application Gateway subnet contains a private endpoint.");
        ValidateGatewayDelegations(properties);
        Require(Items(properties, "resourceNavigationLinks").Length == 0
            && Items(properties, "serviceAssociationLinks").Length == 0,
            "The Application Gateway subnet contains an unsupported service association.");
        var configurations = Items(properties, "ipConfigurations")
            .Concat(Items(properties, "applicationGatewayIPConfigurations"))
            .ToArray();
        Require(configurations.Length > 0,
            "ARM did not return subnet IP configuration ownership evidence.");
        var prefix = AzureResourceId.Normalize(gatewayId) + "/gatewayipconfigurations/";
        Require(configurations.All(item =>
                AzureResourceId.Normalize(Text(item, "id")).StartsWith(prefix, StringComparison.Ordinal)),
            "The Application Gateway subnet is shared by another resource or gateway.");
    }

    private static void ValidateGatewayDelegations(JsonElement subnetProperties)
    {
        var delegations = Items(subnetProperties, "delegations");
        Require(delegations.Length <= 1,
            "The Application Gateway subnet contains multiple delegations.");
        if (delegations.Length == 0)
        {
            return;
        }

        var properties = Object(delegations[0], "properties");
        Require(Text(properties, "serviceName") == "Microsoft.Network/applicationGateways",
            "The Application Gateway subnet contains an unsupported delegation.");
    }

    private static string[] ReadOutboundRules(JsonElement nsg)
    {
        var properties = Object(nsg, "properties");
        Require(OptionalText(properties, "provisioningState") is null or "Succeeded",
            "The original Application Gateway NSG is not provisioned.");
        var priorities = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var rule in Items(properties, "securityRules"))
        {
            var ruleProperties = Object(rule, "properties");
            if (!Text(ruleProperties, "direction").Equals("Outbound", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = Text(rule, "name");
            var priority = Integer(ruleProperties, "priority");
            Require(names.Add(name) && priority is >= 100 and <= 4096 && priorities.Add(priority),
                "The original NSG contains duplicate or invalid outbound rules.");
            var writable = BuildWritableSecurityRule(rule);
            result.Add(writable.ToJsonString());
        }

        return result.OrderBy(rule =>
        {
            using var document = JsonDocument.Parse(rule);
            return Integer(Object(document.RootElement, "properties"), "priority");
        }).ToArray();
    }

    private static JsonObject BuildIsolationNsgBody(
        Guid operationId,
        string gatewayId,
        string subnetId,
        string location,
        IEnumerable<string> outboundRules)
    {
        var rules = new JsonArray(
            SecurityRule("AzmcpAllowGatewayManager", 100, "Tcp", "Allow", "Inbound",
                "GatewayManager", "*", "*", "65200-65535"),
            SecurityRule("AzmcpAllowAzureLoadBalancer", 110, "*", "Allow", "Inbound",
                "AzureLoadBalancer", "*", "*", "*"),
            SecurityRule("AzmcpDenyAllInbound", 200, "*", "Deny", "Inbound",
                "*", "*", "*", "*"));
        foreach (var rule in outboundRules)
        {
            rules.Add(JsonNode.Parse(rule));
        }

        return new JsonObject
        {
            ["location"] = location,
            ["tags"] = new JsonObject
            {
                ["azmcp-purpose"] = IsolationPurpose,
                ["azmcp-operation-id"] = operationId.ToString("D"),
                ["azmcp-gateway-id-hash"] = HashText(AzureResourceId.Normalize(gatewayId)),
                ["azmcp-subnet-id-hash"] = HashText(AzureResourceId.Normalize(subnetId))
            },
            ["properties"] = new JsonObject { ["securityRules"] = rules }
        };
    }

    private static JsonObject SecurityRule(
        string name,
        int priority,
        string protocol,
        string access,
        string direction,
        string sourceAddress,
        string destinationAddress,
        string sourcePort,
        string destinationPort) => new()
    {
        ["name"] = name,
        ["properties"] = new JsonObject
        {
            ["priority"] = priority,
            ["protocol"] = protocol,
            ["access"] = access,
            ["direction"] = direction,
            ["sourceAddressPrefix"] = sourceAddress,
            ["destinationAddressPrefix"] = destinationAddress,
            ["sourcePortRange"] = sourcePort,
            ["destinationPortRange"] = destinationPort
        }
    };

    private static JsonObject BuildWritableNsg(JsonElement nsg)
    {
        var body = new JsonObject
        {
            ["location"] = Text(nsg, "location"),
            ["tags"] = Present(nsg, "tags") ? JsonNode.Parse(Get(nsg, "tags").GetRawText()) : new JsonObject()
        };
        var writableRules = Items(Object(nsg, "properties"), "securityRules")
            .Select(BuildWritableSecurityRule)
            .OrderBy(rule => (string?)rule["properties"]?["direction"] == "Inbound" ? 0 : 1)
            .ThenBy(rule => (int?)rule["properties"]?["priority"] ?? int.MaxValue)
            .ThenBy(rule => (string?)rule["name"], StringComparer.Ordinal)
            .ToArray();
        var rules = new JsonArray();
        foreach (var rule in writableRules)
        {
            rules.Add(rule);
        }

        body["properties"] = new JsonObject { ["securityRules"] = rules };
        return body;
    }

    private static JsonObject BuildWritableSecurityRule(JsonElement rule)
    {
        OnlyFields(rule, "id", "name", "type", "etag", "properties");
        var properties = Object(rule, "properties");
        OnlyFields(properties, [.. WritableSecurityRuleProperties, "provisioningState"]);
        Require(Items(properties, "sourceApplicationSecurityGroups").Length == 0
            && Items(properties, "destinationApplicationSecurityGroups").Length == 0,
            "Application Security Group references are not supported in copied outbound rules.");
        var writableProperties = new JsonObject();
        foreach (var name in WritableSecurityRuleProperties)
        {
            var value = Get(properties, name);
            var omitArmDefaultEmptyArray = value.ValueKind == JsonValueKind.Array
                && value.GetArrayLength() == 0
                && name is "sourcePortRanges" or "destinationPortRanges"
                    or "sourceAddressPrefixes" or "destinationAddressPrefixes"
                    or "sourceApplicationSecurityGroups" or "destinationApplicationSecurityGroups";
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && !omitArmDefaultEmptyArray)
            {
                writableProperties[name] = JsonNode.Parse(value.GetRawText());
            }
        }

        return new JsonObject
        {
            ["name"] = Text(rule, "name"),
            ["properties"] = writableProperties
        };
    }

    private static JsonObject BuildWritableSubnet(JsonElement subnet, string? networkSecurityGroupId)
    {
        var source = Object(subnet, "properties");
        var properties = new JsonObject();
        foreach (var name in WritableSubnetProperties)
        {
            if (name == "networkSecurityGroup")
            {
                if (networkSecurityGroupId is not null)
                {
                    properties[name] = new JsonObject { ["id"] = networkSecurityGroupId };
                }
                continue;
            }

            if (name == "delegations")
            {
                var delegations = new JsonArray();
                foreach (var delegation in Items(source, name))
                {
                    OnlyFields(delegation, "id", "name", "type", "etag", "properties");
                    var delegationProperties = Object(delegation, "properties");
                    OnlyFields(delegationProperties, "serviceName", "actions", "provisioningState");
                    delegations.Add(new JsonObject
                    {
                        ["name"] = Text(delegation, "name"),
                        ["properties"] = new JsonObject
                        {
                            ["serviceName"] = Text(delegationProperties, "serviceName")
                        }
                    });
                }

                if (delegations.Count > 0)
                {
                    properties[name] = delegations;
                }
                continue;
            }

            var value = Get(source, name);
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                properties[name] = JsonNode.Parse(value.GetRawText());
            }
        }

        return new JsonObject { ["properties"] = properties };
    }

    private static string HashSubnet(JsonElement subnet) =>
        HashNode(BuildWritableSubnet(subnet, null));

    private static bool IsExactIsolationNsg(
        JsonElement nsg,
        Guid operationId,
        string gatewayId,
        string subnetId)
    {
        if (!Present(nsg, "tags"))
        {
            return false;
        }

        var tags = Object(nsg, "tags");
        if (OptionalText(tags, "azmcp-purpose") != IsolationPurpose
            || OptionalText(tags, "azmcp-operation-id") != operationId.ToString("D")
            || OptionalText(tags, "azmcp-gateway-id-hash") != HashText(AzureResourceId.Normalize(gatewayId))
            || OptionalText(tags, "azmcp-subnet-id-hash") != HashText(AzureResourceId.Normalize(subnetId)))
        {
            return false;
        }

        var expected = BuildIsolationNsgBody(
            operationId,
            gatewayId,
            subnetId,
            Text(nsg, "location"),
            ReadOutboundRules(nsg));
        return HashNode(BuildWritableNsg(nsg)) == HashNode(expected);
    }

    private static string GatewaySubnetId(JsonElement gatewayProperties)
    {
        var configurations = Items(gatewayProperties, "gatewayIPConfigurations");
        Require(configurations.Length == 1,
            "Application Gateway isolation requires exactly one gateway subnet reference.");
        return AzureResourceId.Normalize(Reference(Object(configurations[0], "properties"), "subnet"));
    }

    private static string BuildIsolationNsgId(string subnetId, Guid operationId)
    {
        var parts = subnetId.Split('/');
        return AzureResourceId.Normalize(
            $"/subscriptions/{parts[2]}/resourceGroups/{parts[4]}/providers/Microsoft.Network/networkSecurityGroups/azmcp-agwiso-{operationId:N}");
    }

    private static void ValidateBaseline(GatewaySubnetIsolationBaseline baseline)
    {
        Require(baseline.OperationId != Guid.Empty
            && AzureResourceId.TryValidateApplicationGateway(baseline.GatewayId)
            && AzureResourceId.TryValidateVirtualNetworkSubnet(baseline.SubnetId)
            && AzureResourceId.TryValidateNetworkSecurityGroup(baseline.IsolationNetworkSecurityGroupId)
            && (baseline.ExistingNetworkSecurityGroupId is null
                || AzureResourceId.TryValidateNetworkSecurityGroup(baseline.ExistingNetworkSecurityGroupId))
            && baseline.SubnetContentHash is { Length: 64 }
            && baseline.SubnetContentHash.All(char.IsAsciiHexDigit)
            && baseline.IsolationNetworkSecurityGroupHash is { Length: 64 }
            && baseline.IsolationNetworkSecurityGroupHash.All(char.IsAsciiHexDigit),
            "The Application Gateway subnet isolation baseline is invalid.");
    }

    private static string HashNode(JsonNode node)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, node);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static string HashText(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var pair in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(pair.Key);
                    WriteCanonical(writer, pair.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var value in array)
                {
                    WriteCanonical(writer, value);
                }
                writer.WriteEndArray();
                break;
            case null:
                writer.WriteNullValue();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    private static EntityTagHeaderValue ExactETag(string? value) =>
        EntityTagHeaderValue.TryParse(value, out var tag)
            && tag.Tag.Length > 2 && tag.Tag != "\"*\""
            && tag.Tag.AsSpan(1, tag.Tag.Length - 2).IndexOf('"') < 0
            ? tag
            : throw new ToolInputException(
                "Application Gateway isolation requires an exact ETag for every updated resource.", 409);

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new ArmRequestException((int)response.StatusCode, operation);
        }
    }

    private static string Reference(JsonElement value, string name) => Text(Object(value, name), "id");
    private static string? OptionalReference(JsonElement value, string name) =>
        Present(value, name) ? Reference(value, name) : null;
    private static bool SameId(string? left, string? right) =>
        left is null && right is null
        || left is not null && right is not null
        && AzureResourceId.Normalize(left) == AzureResourceId.Normalize(right);
    private static bool Present(JsonElement value, string name) =>
        Get(value, name).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static JsonElement Get(JsonElement value, string name)
    {
        Require(value.ValueKind == JsonValueKind.Object, $"Expected an ARM object containing {name}.");
        return value.TryGetProperty(name, out var property) ? property : default;
    }

    private static JsonElement Object(JsonElement value, string name)
    {
        var property = Get(value, name);
        Require(property.ValueKind == JsonValueKind.Object, $"Expected ARM object {name}.");
        return property;
    }

    private static JsonElement[] Items(JsonElement value, string name) => Get(value, name) switch
    {
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().ToArray(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => [],
        _ => throw new ToolInputException($"Expected ARM array {name}.", 409)
    };

    private static string Text(JsonElement value, string name) => TextValue(Get(value, name), name);
    private static string TextValue(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new ToolInputException($"Expected a nonempty ARM string for {name}.", 409);
    private static string? OptionalText(JsonElement value, string name) => Get(value, name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ToolInputException($"Expected ARM string {name}.", 409)
    };
    private static int Integer(JsonElement value, string name) =>
        Get(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var result)
            ? result
            : throw new ToolInputException($"Expected ARM integer {name}.", 409);
    private static void OnlyFields(JsonElement value, params string[] allowed) =>
        Require(value.ValueKind == JsonValueKind.Object
            && value.EnumerateObject().All(property => allowed.Contains(property.Name, StringComparer.Ordinal)),
            "ARM returned an unsupported object shape; refusing to rewrite network configuration.");
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ToolInputException(message, 409);
        }
    }
}