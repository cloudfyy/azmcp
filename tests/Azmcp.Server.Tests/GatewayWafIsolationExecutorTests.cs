using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class GatewayWafIsolationExecutorTests
{
    private const string Network = "/subscriptions/11111111-1111-1111-1111-111111111111/resourcegroups/rg/providers/microsoft.network/";
    private const string Gateway = Network + "applicationgateways/gateway";
    private const string Policy = Network + "applicationgatewaywebapplicationfirewallpolicies/policy";
    private const string Host = "site.example.test";

    [Fact]
    public async Task PutPreservesWritablePolicyAndAddsOnlyExactHostBlock()
    {
        var arm = new FakeArm();
        arm.Rules.Add(Rule("ExistingBlock", 1, "Block"));
        arm.Rules.Add(Rule("ExistingLog", 2, "Log"));
        arm.Rules.Add(Rule("ExistingAllow", 4, "Allow"));
        var executor = Executor(arm);
        var baseline = await executor.ReadAsync(Gateway, Host.ToUpperInvariant(), true, TestContext.Current.CancellationToken);
        Assert.Equal(Host, baseline.Hostname);
        Assert.False(baseline.IsBlocked);
        Assert.Equal(3, baseline.Priority);
        Assert.Matches("^[A-Za-z0-9]{1,40}$", baseline.RuleName);
        Assert.Equal("\"gw\"", baseline.GatewayETag);
        Assert.Equal("\"waf\"", baseline.PolicyETag);
        Assert.Empty(arm.Writes);

        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);
        var write = Assert.Single(arm.Writes);
        Assert.Equal(HttpMethod.Put, write.Method);
        Assert.Equal(Policy, write.Id);
        Assert.Equal("\"waf\"", write.Tag!.ToString());
        Assert.Equal([(Gateway, true), (Policy, true), (Gateway, false), (Policy, false)], arm.Reads);

        var body = JsonNode.Parse(write.Body!)!.AsObject();
        var properties = body["properties"]!.AsObject();
        var rules = properties["customRules"]!.AsArray();
        Assert.Equal(4, rules.Count);
        var block = rules[3]!.AsObject();
        Assert.Equal(baseline.RuleName, (string?)block["name"]);
        Assert.Equal("Block", (string?)block["action"]);
        Assert.Equal("MatchRule", (string?)block["ruleType"]);
        Assert.Equal("Enabled", (string?)block["state"]);
        Assert.Equal(3, (int?)block["priority"]);
        var condition = Assert.Single(block["matchConditions"]!.AsArray())!.AsObject();
        Assert.Equal("Host", (string?)condition["matchVariables"]![0]!["selector"]);
        Assert.Equal("RequestHeaders", (string?)condition["matchVariables"]![0]!["variableName"]);
        Assert.Equal("Regex", (string?)condition["operator"]);
        Assert.False((bool)condition["negationConditon"]!);
        Assert.False(condition.ContainsKey("negationCondition"));
        Assert.Equal("Lowercase", (string?)Assert.Single(condition["transforms"]!.AsArray()));
        var pattern = (string)Assert.Single(condition["matchValues"]!.AsArray())!;
        foreach (var value in new[] { Host, "SITE.Example.test.", "site.example.test:443", "site.example.test.:8080" })
        {
            Assert.Matches(pattern, value.ToLowerInvariant());
        }

        foreach (var value in new[] { "other.example.test", "siteXexample.test", "site.example.test.evil", "x.site.example.test", Host + "\n" })
        {
            Assert.DoesNotMatch(pattern, value);
        }

        var expected = (JsonObject)arm.PolicyBody.DeepClone();
        foreach (var field in new[] { "id", "name", "type", "etag", "systemData" })
        {
            expected.Remove(field);
        }

        var expectedProperties = expected["properties"]!.AsObject();
        foreach (var field in new[] { "applicationGateways", "httpListeners", "pathBasedRules", "applicationGatewayForContainers", "provisioningState", "resourceState" })
        {
            expectedProperties.Remove(field);
        }

        expectedProperties["managedRules"]!["managedRuleSets"]![0]!.AsObject().Remove("computedDisabledRules");
        foreach (var existing in expectedProperties["customRules"]!.AsArray())
        {
            existing!.AsObject().Remove("etag");
        }

        rules.RemoveAt(3);
        Assert.True(JsonNode.DeepEquals(expected, body));

        // Simulate the ARM GET after deployment, including its computed fields.
        block["etag"] = "computed";
        block["skippedManagedRuleSets"] = new JsonArray();
        arm.Rules.Add(block);
        var blocked = await executor.ReadAsync(Gateway, Host, false, TestContext.Current.CancellationToken);
        Assert.Equal(baseline with { IsBlocked = true }, blocked);
        await executor.ApplyAsync(blocked, TestContext.Current.CancellationToken);
        Assert.Single(arm.Writes);
    }

    [Theory]
    [InlineData("catchall")]
    [InlineData("wildcard")]
    [InlineData("hostFieldConflict")]
    [InlineData("redirect")]
    [InlineData("pathRoute")]
    [InlineData("alternatePolicy")]
    [InlineData("localPolicyReuse")]
    [InlineData("unrouted")]
    [InlineData("secondTargetRoute")]
    [InlineData("unknownBackend")]
    [InlineData("l4")]
    [InlineData("advanced")]
    [InlineData("notRunning")]
    [InlineData("notProvisioned")]
    [InlineData("wrongSku")]
    public async Task RejectsUnsupportedGatewayTopology(string scenario)
    {
        var arm = new FakeArm();
        var listener = arm.GatewayProperties["httpListeners"]![0]!["properties"]!.AsObject();
        var other = arm.GatewayProperties["httpListeners"]![1]!["properties"]!.AsObject();
        var routes = arm.GatewayProperties["requestRoutingRules"]!.AsArray();
        var route = routes[0]!["properties"]!.AsObject();
        switch (scenario)
        {
            case "catchall": other.Remove("hostNames"); break;
            case "wildcard": other["hostNames"] = new JsonArray("*.example.test"); break;
            case "hostFieldConflict": listener["hostNames"] = new JsonArray("different.example.test"); break;
            case "redirect": route["redirectConfiguration"] = Ref(Gateway + "/redirectConfigurations/next"); break;
            case "pathRoute": route["ruleType"] = "PathBasedRouting"; break;
            case "alternatePolicy": listener["firewallPolicy"] = Ref(Policy + "2"); break;
            case "localPolicyReuse": other["firewallPolicy"] = Ref(Policy); break;
            case "unrouted": routes.RemoveAt(0); break;
            case "secondTargetRoute":
                other["hostNames"] = new JsonArray(Host);
                routes[1]!["properties"]!["redirectConfiguration"] = Ref(Gateway + "/redirectConfigurations/other");
                break;
            case "unknownBackend": route["backendAddressPool"] = Ref(Gateway + "/backendAddressPools/missing"); break;
            case "l4": arm.GatewayProperties["routingRules"] = new JsonArray(new JsonObject()); break;
            case "advanced": arm.GatewayProperties["advancedRoutingMaps"] = new JsonArray(new JsonObject()); break;
            case "notRunning": arm.GatewayProperties["operationalState"] = "Stopped"; break;
            case "notProvisioned": route["provisioningState"] = "Failed"; break;
            case "wrongSku": arm.GatewayProperties["sku"]!["tier"] = "Standard_v2"; break;
        }

        await RejectRead(arm);
        Assert.Equal((Gateway, true), Assert.Single(arm.Reads));
    }

    [Theory]
    [InlineData("detection")]
    [InlineData("disabled")]
    [InlineData("updating")]
    [InlineData("shared")]
    [InlineData("missingBacklink")]
    [InlineData("mismatchedBacklink")]
    [InlineData("httpListeners")]
    [InlineData("pathBasedRules")]
    [InlineData("applicationGatewayForContainers")]
    [InlineData("unknownRoot")]
    [InlineData("unknownProperty")]
    public async Task RejectsPolicyWithoutExclusiveActiveGlobalBinding(string scenario)
    {
        var arm = new FakeArm();
        var properties = arm.PolicyProperties;
        switch (scenario)
        {
            case "detection": properties["policySettings"]!["mode"] = "Detection"; break;
            case "disabled": properties["policySettings"]!["state"] = "Disabled"; break;
            case "updating": properties["provisioningState"] = "Updating"; break;
            case "shared": properties["applicationGateways"]!.AsArray().Add(Ref(Gateway + "2")); break;
            case "missingBacklink": properties.Remove("applicationGateways"); break;
            case "mismatchedBacklink": properties["applicationGateways"] = new JsonArray(Ref(Gateway + "2")); break;
            case "unknownRoot": arm.PolicyBody["futureField"] = true; break;
            case "unknownProperty": properties["futureField"] = true; break;
            default: properties[scenario] = new JsonArray(Ref(Gateway + "/child")); break;
        }

        await RejectRead(arm);
        Assert.Equal(2, arm.Reads.Count);
    }

    [Theory]
    [InlineData("priorityCollision")]
    [InlineData("nameCollision")]
    [InlineData("range")]
    [InlineData("noSlot")]
    [InlineData("action")]
    [InlineData("condition")]
    [InlineData("negation")]
    [InlineData("variable")]
    [InlineData("rateSettingsOnMatchRule")]
    [InlineData("skippedManagedRuleSets")]
    [InlineData("invalidSkippedManagedRuleSets")]
    [InlineData("reservedName")]
    public async Task RejectsMalformedRulesAndUnsafePriority(string scenario)
    {
        var arm = new FakeArm();
        var first = Rule("Existing", 2, "Log");
        arm.Rules.Add(first);
        switch (scenario)
        {
            case "priorityCollision": arm.Rules.Add(Rule("Second", 2, "Block")); break;
            case "nameCollision": arm.Rules.Add(Rule("EXISTING", 3, "Block")); break;
            case "range": first["priority"] = 101; break;
            case "noSlot": arm.Rules.Add(Rule("EarlyChallenge", 1, "JSChallenge")); break;
            case "action": first["action"] = "Unknown"; break;
            case "condition": first["matchConditions"] = new JsonArray(); break;
            case "negation": first["matchConditions"]![0]!["negationConditon"] = "false"; break;
            case "variable": first["matchConditions"]![0]!["matchVariables"]![0]!["variableName"] = "Unknown"; break;
            case "rateSettingsOnMatchRule": first["rateLimitThreshold"] = 1; break;
            case "skippedManagedRuleSets": first["skippedManagedRuleSets"] = new JsonArray(new JsonObject()); break;
            case "invalidSkippedManagedRuleSets": first["skippedManagedRuleSets"] = new JsonObject(); break;
            case "reservedName":
                first["name"] = (await Read(arm)).RuleName;
                first["action"] = "Block";
                break;
        }

        await RejectRead(arm);
    }

    [Theory]
    [InlineData("priority")]
    [InlineData("state")]
    [InlineData("regex")]
    [InlineData("selector")]
    public async Task RejectsAlteredQuarantineRule(string scenario)
    {
        var arm = new FakeArm();
        var executor = Executor(arm);
        await executor.ApplyAsync(await Read(arm), TestContext.Current.CancellationToken);
        var block = JsonNode.Parse(Assert.Single(arm.Writes).Body!)!["properties"]!["customRules"]![0]!.DeepClone();
        var condition = block["matchConditions"]![0]!;
        switch (scenario)
        {
            case "priority": block["priority"] = 10; arm.Rules.Add(Rule("EarlyAllow", 5, "Allow")); break;
            case "state": block["state"] = "Disabled"; break;
            case "regex": condition["matchValues"]![0] = "^other[.]example[.]test$"; break;
            case "selector": condition["matchVariables"]![0]!["selector"] = "X-Other"; break;
        }

        arm.Rules.Add(block);
        arm.Writes.Clear();
        await RejectRead(arm);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    [InlineData("\"*\"")]
    [InlineData("W/\"*\"")]
    [InlineData("waf")]
    [InlineData("\"waf\", \"other\"")]
    public async Task RejectsMissingWildcardOrMalformedETag(string? etag)
    {
        var arm = new FakeArm { PolicyHeader = etag };
        arm.PolicyBody.Remove("etag");
        await RejectRead(arm);
    }

    [Theory]
    [InlineData("\"other\"")]
    [InlineData("W/\"waf\"")]
    public async Task RejectsConflictingHeaderAndBodyETags(string header)
    {
        await RejectRead(new FakeArm { PolicyHeader = header });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"waf\"")]
    public async Task PreservesWeakProviderETagsThroughConditionalWrite(string? header)
    {
        var arm = new FakeArm { PolicyHeader = header };
        arm.GatewayBody["etag"] = "W/\"gw\"";
        arm.PolicyBody["etag"] = "W/\"waf\"";
        var baseline = await Read(arm);
        Assert.Equal("W/\"gw\"", baseline.GatewayETag);
        Assert.Equal("W/\"waf\"", baseline.PolicyETag);

        await Executor(arm).ApplyAsync(baseline, TestContext.Current.CancellationToken);
        Assert.Equal("W/\"waf\"", Assert.Single(arm.Writes).Tag!.ToString());
    }

    [Theory]
    [InlineData("gatewayTag")]
    [InlineData("policyTag")]
    [InlineData("priority")]
    [InlineData("ruleName")]
    [InlineData("policyId")]
    [InlineData("isBlocked")]
    public async Task ApplyRejectsBaselineDriftWithoutWriting(string scenario)
    {
        var arm = new FakeArm();
        var baseline = await Read(arm);
        switch (scenario)
        {
            case "gatewayTag": arm.GatewayBody["etag"] = "\"changed\""; break;
            case "policyTag": arm.PolicyHeader = "\"changed\""; arm.PolicyBody["etag"] = arm.PolicyHeader; break;
            case "priority": arm.Rules.Add(Rule("NewBlock", 1, "Block")); break;
            case "ruleName": baseline = baseline with { RuleName = "Other" }; break;
            case "policyId": baseline = baseline with { PolicyId = Policy + "2" }; break;
            case "isBlocked": baseline = baseline with { IsBlocked = true }; break;
        }

        await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ApplyAsync(baseline, TestContext.Current.CancellationToken));
        Assert.Equal([(Gateway, true), (Policy, true), (Gateway, false), (Policy, false)], arm.Reads);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task DoesNotRetryARejectedConditionalPut()
    {
        var arm = new FakeArm { WriteStatus = HttpStatusCode.PreconditionFailed };
        var baseline = await Read(arm);
        await Assert.ThrowsAsync<ArmRequestException>(() => Executor(arm).ApplyAsync(baseline, TestContext.Current.CancellationToken));
        Assert.Single(arm.Writes);
    }

    [Fact]
    public async Task RefusesUnapprovedPolicyBeforeReadingIt()
    {
        var arm = new FakeArm();
        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            Executor(arm, Policy + "2").ReadAsync(Gateway, Host, true, TestContext.Current.CancellationToken));
        Assert.Equal(403, error.Status);
        Assert.Equal((Gateway, true), Assert.Single(arm.Reads));
        Assert.Empty(arm.Writes);
    }

    [Theory]
    [InlineData(Gateway, 0)]
    [InlineData(Policy, 1)]
    public async Task RefusesProtectedResources(string protectedId, int expectedReads)
    {
        var arm = new FakeArm();
        var executor = Executor(arm, protectedIds: [protectedId]);
        var error = await Assert.ThrowsAsync<ToolInputException>(() =>
            executor.ReadAsync(Gateway, Host, true, TestContext.Current.CancellationToken));
        Assert.Equal(403, error.Status);
        Assert.Equal(expectedReads, arm.Reads.Count);
        Assert.Empty(arm.Writes);
    }

    private static async Task RejectRead(FakeArm arm)
    {
        await Assert.ThrowsAsync<ToolInputException>(() => Read(arm));
        Assert.Empty(arm.Writes);
    }

    private static Task<GatewayWafBaseline> Read(FakeArm arm) =>
        Executor(arm).ReadAsync(Gateway, Host, true, TestContext.Current.CancellationToken);

    private static GatewayWafIsolationExecutor Executor(FakeArm arm, string allowedPolicy = Policy, string[]? protectedIds = null) =>
        new(arm, new IsolationSettings(true, "db", "inventory", "user", "2024-04-01",
            TimeSpan.FromHours(1), TimeSpan.FromMinutes(10), protectedIds ?? [], GatewayWafPolicyIds: [allowedPolicy]));

    private static JsonObject Ref(string id) => new() { ["id"] = id };

    private static JsonObject Rule(string name, int priority, string action) => new()
    {
        ["name"] = name, ["priority"] = priority, ["action"] = action, ["ruleType"] = "MatchRule", ["etag"] = "computed",
        ["matchConditions"] = JsonNode.Parse("""[{"operator":"Equal","matchVariables":[{"variableName":"RequestMethod"}],"matchValues":["OPTIONS"]}]""")
    };

    private sealed class FakeArm : IArmResourceClient
    {
                public JsonObject GatewayBody { get; } = JsonNode.Parse($$$$"""
                        {"id":"{{{{Gateway}}}}","etag":"\"gw\"","properties":{
              "sku":{"tier":"WAF_v2"},"operationalState":"Running","provisioningState":"Succeeded",
                            "firewallPolicy":{"id":"{{{{Policy}}}}"},
              "httpListeners":[
                                {"id":"{{{{Gateway}}}}/httpListeners/target","properties":{"protocol":"Https","hostName":"SITE.example.test"}},
                                {"id":"{{{{Gateway}}}}/httpListeners/other","properties":{"protocol":"Http","hostNames":["other.example.test"]}}
              ],
                            "backendAddressPools":[{"id":"{{{{Gateway}}}}/backendAddressPools/pool","properties":{"backendAddresses":[{"fqdn":"backend.example.test"}]}}],
                            "backendHttpSettingsCollection":[{"id":"{{{{Gateway}}}}/backendHttpSettingsCollection/settings","properties":{"protocol":"Http","port":80}}],
              "requestRoutingRules":[
                                {"properties":{"ruleType":"Basic","httpListener":{"id":"{{{{Gateway}}}}/httpListeners/target"},"backendAddressPool":{"id":"{{{{Gateway}}}}/backendAddressPools/pool"},"backendHttpSettings":{"id":"{{{{Gateway}}}}/backendHttpSettingsCollection/settings"}}},
                                {"properties":{"ruleType":"Basic","httpListener":{"id":"{{{{Gateway}}}}/httpListeners/other"},"backendAddressPool":{"id":"{{{{Gateway}}}}/backendAddressPools/pool"},"backendHttpSettings":{"id":"{{{{Gateway}}}}/backendHttpSettingsCollection/settings"}}}
              ]
            } }
            """)!.AsObject();

        public JsonObject PolicyBody { get; } = JsonNode.Parse($$$"""
            {"id":"{{{Policy}}}","name":"policy","type":"Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies",
             "etag":"\"waf\"","systemData":{},"location":"chinaeast2","tags":{"etag":"keep-tag","service":"shared"},"properties":{
              "provisioningState":"Succeeded","resourceState":"Enabled","tier":"Standard",
              "applicationGateways":[{"id":"{{{Gateway}}}"}],"httpListeners":[],"pathBasedRules":[],"applicationGatewayForContainers":[],
              "policySettings":{"state":"Enabled","mode":"Prevention","logScrubbing":{"state":"Enabled"},"requestBodyCheck":false},
              "customRules":[],"managedRules":{"exceptions":[],"exclusions":[],
                "managedRuleSets":[{"ruleSetType":"OWASP","ruleSetVersion":"3.2","computedDisabledRules":[],
                  "ruleGroupOverrides":[{"ruleGroupName":"TEST","rules":[{"ruleId":"123","state":"Disabled"}]}]}]}
            }}
            """)!.AsObject();

        public JsonObject GatewayProperties => GatewayBody["properties"]!.AsObject();
        public JsonObject PolicyProperties => PolicyBody["properties"]!.AsObject();
        public JsonArray Rules => PolicyProperties["customRules"]!.AsArray();
        public string? PolicyHeader { get; set; } = "\"waf\"";
        public HttpStatusCode WriteStatus { get; init; } = HttpStatusCode.OK;
        public List<(string Id, bool Preview)> Reads { get; } = [];
        public List<(HttpMethod Method, string Id, string? Body, EntityTagHeaderValue? Tag)> Writes { get; } = [];

        public Task<HttpResponseMessage> ReadAsync(string resourceId, string apiVersion, string operation, bool isPreview,
            CancellationToken cancellationToken)
        {
            Assert.Equal("2024-05-01", apiVersion);
            Reads.Add((resourceId, isPreview));
            var body = resourceId switch { Gateway => GatewayBody, Policy => PolicyBody, _ => throw new InvalidOperationException(resourceId) };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
            if (resourceId == Policy && PolicyHeader is not null)
            {
                response.Headers.TryAddWithoutValidation("ETag", PolicyHeader);
            }

            return Task.FromResult(response);
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string resourceId, string apiVersion, string operation,
            string? body, EntityTagHeaderValue? ifMatch, CancellationToken cancellationToken)
        {
            Assert.Equal("2024-05-01", apiVersion);
            Writes.Add((method, resourceId, body, ifMatch));
            return Task.FromResult(new HttpResponseMessage(WriteStatus));
        }
    }
}