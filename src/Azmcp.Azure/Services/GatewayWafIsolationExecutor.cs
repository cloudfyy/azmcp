using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azmcp.Server.Models;

namespace Azmcp.Server.Services;

public sealed class GatewayWafIsolationExecutor(
    IArmResourceClient armClient,
    IsolationSettings settings) : IGatewayWafIsolationExecutor
{
    private const int MaxPriority = 100;

    public async Task<GatewayWafBaseline> ReadAsync(
        string gatewayId, string hostname, bool preview, CancellationToken cancellationToken) =>
        (await ReadStateAsync(gatewayId, hostname, preview, cancellationToken)).Baseline;

    public async Task ApplyAsync(GatewayWafBaseline baseline, CancellationToken cancellationToken)
    {
        _ = ExactETag(baseline.GatewayETag);
        var ifMatch = ExactETag(baseline.PolicyETag);
        var current = await ReadStateAsync(baseline.GatewayId, baseline.Hostname, false, cancellationToken);
        Require(current.Baseline == baseline, "The gateway or WAF policy changed since preview.");
        if (baseline.IsBlocked)
        {
            return;
        }

        // Only the policy has an atomic write precondition; the gateway is checked by re-read.
        const string operation = "apply hostname quarantine to WAF policy";
        using var response = await armClient.SendAsync(
            HttpMethod.Put, baseline.PolicyId, settings.GatewayWafArmApiVersion, operation,
            current.PutBody, ifMatch, cancellationToken);
        EnsureSuccess(response, operation);
    }

    private async Task<(GatewayWafBaseline Baseline, string? PutBody)> ReadStateAsync(
        string gatewayId, string hostname, bool preview, CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateApplicationGateway(gatewayId))
        {
            throw new ToolInputException("An exact Application Gateway resource ID is required.");
        }

        if (hostname is null || !hostname.All(char.IsAscii)
            || !GatewayWafBaseline.IsExactHostname(hostname.ToLowerInvariant()))
        {
            throw new ToolInputException("An exact DNS hostname without a port or trailing dot is required.");
        }

        hostname = hostname.ToLowerInvariant();
        gatewayId = AzureResourceId.Normalize(gatewayId);
        settings.EnsureCanIsolate(gatewayId);
        var (gateway, gatewayETag) = await ReadResourceAsync(gatewayId, "read Application Gateway", preview, cancellationToken);
        var gatewayProperties = Object(gateway, "properties");
        Require(Text(gatewayProperties, "operationalState") == "Running"
            && Text(gatewayProperties, "provisioningState") == "Succeeded"
            && Text(Object(gatewayProperties, "sku"), "tier") == "WAF_v2",
            "Hostname isolation requires a running, provisioned WAF_v2 gateway.");

        var policyId = Reference(gatewayProperties, "firewallPolicy");
        Require(AzureResourceId.TryValidateGatewayWafPolicy(policyId), "An exact global WAF policy reference is required.");
        policyId = AzureResourceId.Normalize(policyId);
        settings.EnsureGatewayWafPolicyAllowed(policyId);
        ValidateRoutes(gatewayProperties, gatewayId, policyId, hostname);

        var (policy, policyETag) = await ReadResourceAsync(policyId, "read gateway WAF policy", preview, cancellationToken);
        var properties = Object(policy, "properties");
        ValidatePolicy(policy, properties, gatewayId);

        var ruleName = "AzmcpHost" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(hostname)))[..20];
        var pattern = $@"^{hostname.Replace(".", @"\.", StringComparison.Ordinal)}\.?(?::[0-9]{{1,5}})?\z";
        var (priority, isBlocked) = InspectRules(Items(properties, "customRules"), ruleName, pattern);
        var body = BuildWritablePolicy(policy);
        var rules = (body["properties"]!["customRules"] ??= new JsonArray()).AsArray();
        if (isBlocked)
        {
            rules.Remove(rules.Single(rule => rule!["name"]!.GetValue<string>() == ruleName));
        }

        var hash = HashPolicy(body);
        var baseline = new GatewayWafBaseline(gatewayId, hostname, policyId, gatewayETag, policyETag,
            ruleName, priority, isBlocked, hash);
        if (isBlocked)
        {
            return (baseline, null);
        }

        rules.Add(QuarantineRule(ruleName, priority, pattern));
        return (baseline, body.ToJsonString());
    }

    private static void ValidateRoutes(JsonElement gateway, string gatewayId, string policyId, string hostname)
    {
        foreach (var field in new[] { "listeners", "routingRules", "backendSettingsCollection",
                     "advancedRoutingMaps", "advancedRoutingConditionSets", "loadDistributionPolicies" })
        {
            Require(Items(gateway, field).Length == 0, "Layer-4 and advanced gateway routing are not supported.");
        }

        var listeners = Children(gateway, gatewayId, "httpListeners");
        var pools = Children(gateway, gatewayId, "backendAddressPools");
        var backends = Children(gateway, gatewayId, "backendHttpSettingsCollection");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, listener) in listeners)
        {
            var hosts = Items(listener, "hostNames").Select(node => TextValue(node, "hostNames")).ToList();
            if (OptionalText(listener, "hostName") is { Length: > 0 } singleHost)
            {
                Require(hosts.Count == 0 || hosts.Count == 1 && hosts[0].Equals(singleHost, StringComparison.OrdinalIgnoreCase),
                    "Conflicting hostname fields on an HTTP listener are not supported.");
                if (hosts.Count == 0)
                {
                    hosts.Add(singleHost);
                }
            }

            Require(hosts.Count != 0 && hosts.All(host => host.All(char.IsAscii)
                && GatewayWafBaseline.IsExactHostname(host.ToLowerInvariant())),
                "Wildcard, catch-all or ambiguous HTTP listener hostnames are not supported.");
            Require(Text(listener, "protocol") is "Http" or "Https", "Only HTTP(S) listeners are supported.");
            var policyOverride = OptionalReference(listener, "firewallPolicy");
            Require(!SameId(policyOverride, policyId), "The global policy is also attached at listener scope.");
            if (hosts.Contains(hostname, StringComparer.OrdinalIgnoreCase))
            {
                Require(policyOverride is null, "A target listener has a WAF policy override.");
                RequireSucceededIfPresent(listener);
                targets.Add(id);
            }
        }

        // Cross-check forward references even if the policy's backlinks omit them.
        foreach (var map in Items(gateway, "urlPathMaps"))
        {
            foreach (var path in Items(Object(map, "properties"), "pathRules"))
            {
                Require(!SameId(OptionalReference(Object(path, "properties"), "firewallPolicy"), policyId),
                    "The global policy is also attached at path scope.");
            }
        }

        var routed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Items(gateway, "requestRoutingRules"))
        {
            var route = Object(entry, "properties");
            var listenerId = Reference(route, "httpListener");
            Require(listeners.ContainsKey(listenerId), "A routing rule references an unknown HTTP listener.");
            var type = Text(route, "ruleType");
            Require(type is "Basic" or "PathBasedRouting" && !Present(route, "advancedRoutingMap"),
                "Advanced gateway routing is not supported.");
            if (!targets.Contains(listenerId))
            {
                continue;
            }

            Require(type == "Basic" && !Present(route, "redirectConfiguration") && !Present(route, "urlPathMap")
                && !Present(route, "loadDistributionPolicy") && !Present(route, "rewriteRuleSet"),
                "Every target listener must use Basic routing without redirects, rewrites or path maps.");
            RequireSucceededIfPresent(route);
            var pool = Reference(route, "backendAddressPool");
            var backend = Reference(route, "backendHttpSettings");
            Require(pools.ContainsKey(pool) && backends.ContainsKey(backend),
                "The target routing rule must reference a local backend pool and HTTP settings.");
            RequireSucceededIfPresent(pools[pool]);
            RequireSucceededIfPresent(backends[backend]);
            Require(Text(backends[backend], "protocol") is "Http" or "Https", "The target backend must use HTTP(S).");
            Require(routed.Add(listenerId), "A target listener has ambiguous routing rules.");
        }

        Require(targets.Count > 0 && routed.SetEquals(targets), "Every exact target listener must have an active Basic route.");
    }

    private static Dictionary<string, JsonElement> Children(JsonElement gateway, string gatewayId, string collection)
    {
        var children = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var prefix = $"{gatewayId}/{collection}/";
        foreach (var entry in Items(gateway, collection))
        {
            var id = Text(entry, "id");
            Require(id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && id.Length > prefix.Length
                && id.AsSpan(prefix.Length).IndexOf('/') < 0 && children.TryAdd(id, Object(entry, "properties")),
                $"Invalid or duplicate gateway child in {collection}.");
        }

        return children;
    }

    private static void ValidatePolicy(JsonElement policy, JsonElement properties, string gatewayId)
    {
        OnlyFields(policy, "id", "name", "type", "etag", "systemData", "location", "tags", "properties");
        OnlyFields(properties, "customRules", "managedRules", "policySettings", "tier", "provisioningState",
            "resourceState", "applicationGateways", "httpListeners", "pathBasedRules", "applicationGatewayForContainers");
        _ = Text(policy, "location");
        if (Present(policy, "tags"))
        {
            Require(Object(policy, "tags").EnumerateObject().All(tag => tag.Value.ValueKind == JsonValueKind.String),
                "The WAF policy tags are invalid.");
        }

        var policySettings = Object(properties, "policySettings");
        Require(Text(properties, "provisioningState") == "Succeeded"
            && OptionalText(properties, "resourceState") is null or "Enabled"
            && Text(policySettings, "state") == "Enabled" && Text(policySettings, "mode") == "Prevention",
            "The WAF policy must be provisioned, enabled and in Prevention mode.");
        var gateways = Items(properties, "applicationGateways");
        Require(gateways.Length == 1 && SameId(Text(gateways[0], "id"), gatewayId)
            && Items(properties, "httpListeners").Length == 0 && Items(properties, "pathBasedRules").Length == 0
            && Items(properties, "applicationGatewayForContainers").Length == 0,
            "The WAF policy must explicitly reference only this gateway, at global scope.");

        var managed = Object(properties, "managedRules");
        Require(Get(managed, "managedRuleSets").ValueKind == JsonValueKind.Array,
            "The WAF policy must include its managed rules configuration.");
        foreach (var set in Items(managed, "managedRuleSets"))
        {
            _ = Text(set, "ruleSetType");
            _ = Text(set, "ruleSetVersion");
        }
    }

    private static (int Priority, bool IsBlocked) InspectRules(JsonElement[] rules, string ruleName, string pattern)
    {
        var priorities = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var limit = MaxPriority + 1;
        int? existing = null;
        foreach (var rule in rules)
        {
            var name = Text(rule, "name");
            var priority = Integer(rule, "priority");
            Require(name.Length <= 128 && names.Add(name) && priority is >= 1 and <= MaxPriority
                && priorities.Add(priority), "Invalid or duplicate WAF rule name or priority.");
            var action = Text(rule, "action");
            ValidateCustomRule(rule, action);
            if (name.Equals(ruleName, StringComparison.OrdinalIgnoreCase))
            {
                var actual = JsonNode.Parse(rule.GetRawText())!.AsObject();
                RemoveRuleResponseFields(actual);
                Require(JsonNode.DeepEquals(actual, QuarantineRule(ruleName, priority, pattern)),
                    "The quarantine rule name is already in use with different contents.");
                existing = priority;
            }

            if (action is not ("Log" or "Block"))
            {
                limit = Math.Min(limit, priority);
            }
        }

        if (existing is { } currentPriority)
        {
            Require(currentPriority < limit, "An earlier WAF rule can prevent evaluation of the quarantine rule.");
            return (currentPriority, true);
        }

        for (var priority = 1; priority < limit; priority++)
        {
            if (!priorities.Contains(priority))
            {
                return (priority, false);
            }
        }

        throw new ToolInputException("No free WAF priority precedes all non-Log/non-Block rules.", 409);
    }

    private static void ValidateCustomRule(JsonElement rule, string action)
    {
        OnlyFields(rule, "name", "priority", "action", "ruleType", "state", "matchConditions", "etag",
            "rateLimitDuration", "rateLimitThreshold", "groupByUserSession", "skippedManagedRuleSets");
        Require(Get(rule, "skippedManagedRuleSets") is { ValueKind: JsonValueKind.Undefined }
            or { ValueKind: JsonValueKind.Array } && Items(rule, "skippedManagedRuleSets").Length == 0,
            "A nonempty or invalid skippedManagedRuleSets value is not supported.");
        var type = Text(rule, "ruleType");
        Require(action is "Allow" or "Block" or "Log" or "JSChallenge" or "CAPTCHA"
            && type is "MatchRule" or "RateLimitRule" && OptionalText(rule, "state") is null or "Enabled" or "Disabled",
            "Unsupported WAF custom rule action, type or state.");
        var sessions = Items(rule, "groupByUserSession");
        if (type == "RateLimitRule")
        {
            Require(Text(rule, "rateLimitDuration") is "OneMin" or "FiveMins" && Integer(rule, "rateLimitThreshold") > 0,
                "Invalid WAF rate-limit settings.");
            foreach (var session in sessions)
            {
                OnlyFields(session, "groupByVariables");
                var groups = Items(session, "groupByVariables");
                Require(groups.Length > 0, "Invalid WAF rate-limit grouping.");
                foreach (var group in groups)
                {
                    OnlyFields(group, "variableName");
                    Require(Text(group, "variableName") is "None" or "ClientAddr" or "GeoLocation"
                        or "ClientAddrXFFHeader" or "GeoLocationXFFHeader", "Invalid WAF rate-limit grouping variable.");
                }
            }
        }
        else
        {
            Require(sessions.Length == 0 && !Present(rule, "rateLimitDuration") && !Present(rule, "rateLimitThreshold"),
                "Rate-limit settings are not valid on a WAF match rule.");
        }

        var conditions = Items(rule, "matchConditions");
        Require(conditions.Length > 0, "A WAF custom rule must have match conditions.");
        foreach (var condition in conditions)
        {
            OnlyFields(condition, "operator", "negationConditon", "matchValues", "matchVariables", "transforms");
            var op = Text(condition, "operator");
            Require(op is "Any" or "IPMatch" or "Equal" or "Contains" or "LessThan" or "GreaterThan"
                or "LessThanOrEqual" or "GreaterThanOrEqual" or "BeginsWith" or "EndsWith" or "Regex" or "GeoMatch",
                "Invalid WAF match operator.");
            Require(Get(condition, "negationConditon").ValueKind is JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False,
                "Invalid WAF match condition negation.");
            var values = Items(condition, "matchValues");
            Require((op == "Any" || values.Length > 0) && values.All(value => value.ValueKind == JsonValueKind.String)
                && Items(condition, "transforms").All(value => TextValue(value, "transforms") is
                    "Uppercase" or "Lowercase" or "Trim" or "UrlDecode" or "UrlEncode" or "RemoveNulls" or "HtmlEntityDecode"),
                "Invalid WAF match values or transforms.");
            var variables = Items(condition, "matchVariables");
            Require(variables.Length > 0, "A WAF match condition must specify variables.");
            foreach (var variable in variables)
            {
                OnlyFields(variable, "variableName", "selector");
                Require(Text(variable, "variableName") is "RemoteAddr" or "RequestMethod" or "QueryString"
                    or "PostArgs" or "RequestUri" or "RequestHeader" or "RequestHeaders" or "RequestBody" or "RequestCookies",
                    "Invalid WAF match variable.");
                _ = OptionalText(variable, "selector");
            }
        }
    }

    private static JsonObject QuarantineRule(string name, int priority, string pattern) => new()
    {
        ["name"] = name,
        ["priority"] = priority,
        ["ruleType"] = "MatchRule",
        ["action"] = "Block",
        ["state"] = "Enabled",
        ["matchConditions"] = new JsonArray(new JsonObject
        {
            ["matchVariables"] = new JsonArray(new JsonObject { ["variableName"] = "RequestHeaders", ["selector"] = "Host" }),
            ["operator"] = "Regex",
            ["negationConditon"] = false,
            ["matchValues"] = new JsonArray(JsonValue.Create(pattern)),
            ["transforms"] = new JsonArray(JsonValue.Create("Lowercase"))
        })
    };

    private static JsonObject BuildWritablePolicy(JsonElement policy)
    {
        // The envelope is allowlisted; nested writable content is retained verbatim in the DOM.
        var body = JsonNode.Parse(policy.GetRawText())!.AsObject();
        foreach (var name in new[] { "id", "name", "type", "etag", "systemData" })
        {
            body.Remove(name);
        }

        var properties = body["properties"]!.AsObject();
        foreach (var name in new[] { "provisioningState", "resourceState", "applicationGateways", "httpListeners",
                     "pathBasedRules", "applicationGatewayForContainers" })
        {
            properties.Remove(name);
        }

        foreach (var set in properties["managedRules"]!["managedRuleSets"]!.AsArray())
        {
            set!.AsObject().Remove("computedDisabledRules");
        }

        var rules = (properties["customRules"] ??= new JsonArray()).AsArray();
        foreach (var rule in rules)
        {
            RemoveRuleResponseFields(rule!.AsObject());
        }

        return body;
    }

    private static void RemoveRuleResponseFields(JsonObject rule)
    {
        rule.Remove("etag");
        // China ARM 2024-05-01 materializes this empty default on a MatchRule GET.
        // ValidateCustomRule has already rejected populated or malformed values.
        rule.Remove("skippedManagedRuleSets");
    }

    private static string HashPolicy(JsonObject policy)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, policy);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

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

    private async Task<(JsonElement Body, string ETag)> ReadResourceAsync(
        string id, string operation, bool preview, CancellationToken cancellationToken)
    {
        using var response = await armClient.ReadAsync(id, settings.GatewayWafArmApiVersion, operation, preview, cancellationToken);
        EnsureSuccess(response, operation);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        var body = document.RootElement;
        Require(SameId(Text(body, "id"), id), "ARM returned a different resource ID.");

        var bodyTag = OptionalText(body, "etag");
        if (response.Headers.TryGetValues("ETag", out var headerValues))
        {
            var headers = headerValues.ToArray();
            Require(headers.Length == 1, "ARM returned ambiguous ETags.");
            var headerTag = ExactETag(headers[0]).ToString();
            Require(bodyTag is null || ExactETag(bodyTag).ToString() == headerTag, "ARM returned inconsistent ETags.");
            return (body.Clone(), headerTag);
        }

        return (body.Clone(), ExactETag(bodyTag).ToString());
    }

    // Microsoft.Network can issue weak tags. Keep the qualifier on the wire; deployment
    // qualification requires proving that the target API rejects a stale tag with HTTP 412.
    private static EntityTagHeaderValue ExactETag(string? value) =>
        EntityTagHeaderValue.TryParse(value, out var tag)
            && tag.Tag.Length > 2 && tag.Tag != "\"*\"" && tag.Tag.AsSpan(1, tag.Tag.Length - 2).IndexOf('"') < 0
            ? tag
            : throw new ToolInputException("Hostname isolation requires an exact ETag for both resources.", 409);

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new ArmRequestException((int)response.StatusCode, operation);
        }
    }

    private static void RequireSucceededIfPresent(JsonElement value) =>
        Require(OptionalText(value, "provisioningState") is null or "Succeeded", "A target gateway binding is not provisioned.");

    private static string Reference(JsonElement value, string name) => Text(Object(value, name), "id");
    private static string? OptionalReference(JsonElement value, string name) => Present(value, name) ? Reference(value, name) : null;
    private static bool SameId(string? a, string b) => a is not null && a.TrimEnd('/').Equals(b, StringComparison.OrdinalIgnoreCase);
    private static bool Present(JsonElement value, string name) => Get(value, name).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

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
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new ToolInputException($"Expected a nonempty ARM string for {name}.", 409);

    private static string? OptionalText(JsonElement value, string name) => Get(value, name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ToolInputException($"Expected ARM string {name}.", 409)
    };

    private static int Integer(JsonElement value, string name) =>
        Get(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var result)
            ? result : throw new ToolInputException($"Expected ARM integer {name}.", 409);

    private static void OnlyFields(JsonElement value, params string[] allowed) =>
        Require(value.ValueKind == JsonValueKind.Object
            && value.EnumerateObject().All(property => allowed.Contains(property.Name, StringComparer.Ordinal)),
            "ARM returned an unsupported field or object shape; refusing to rewrite the WAF policy.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ToolInputException(message, 409);
        }
    }
}