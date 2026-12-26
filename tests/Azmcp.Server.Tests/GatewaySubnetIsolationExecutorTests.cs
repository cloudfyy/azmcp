using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class GatewaySubnetIsolationExecutorTests
{
    private const string Network = "/subscriptions/11111111-1111-1111-1111-111111111111/resourcegroups/rg/providers/microsoft.network/";
    private const string Gateway = Network + "applicationgateways/gateway";
    private const string Vnet = Network + "virtualnetworks/vnet";
    private const string Subnet = Vnet + "/subnets/gateway";
    private const string OriginalNsg = Network + "networksecuritygroups/original";

    [Fact]
    public async Task CreatesIsolationNsgPreservesOutboundRulesAndConditionallyAssociatesSubnet()
    {
        var arm = new FakeArm(includeOriginalNsg: true);
        var operationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var executor = Executor(arm);

        var baseline = await executor.ReadPreviewAsync(
            Gateway, operationId, true, TestContext.Current.CancellationToken);

        Assert.False(baseline.IsIsolated);
        Assert.Equal(Gateway, baseline.GatewayId);
        Assert.Equal(Subnet, baseline.SubnetId);
        Assert.Equal(OriginalNsg, baseline.ExistingNetworkSecurityGroupId);
        Assert.Equal("\"subnet\"", baseline.SubnetETag);
        Assert.Single(baseline.OriginalOutboundSecurityRules);
        Assert.Empty(arm.Writes);

        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);

        Assert.Equal(2, arm.Writes.Count);
        var create = arm.Writes[0];
        Assert.Equal(HttpMethod.Put, create.Method);
        Assert.Equal(baseline.IsolationNetworkSecurityGroupId, create.Id);
        Assert.Null(create.Tag);
        Assert.Equal(EntityTagHeaderValue.Any, create.IfNoneMatch);
        var nsgBody = JsonNode.Parse(create.Body!)!.AsObject();
        Assert.Equal("application-gateway-isolation", (string?)nsgBody["tags"]!["azmcp-purpose"]);
        var rules = nsgBody["properties"]!["securityRules"]!.AsArray();
        Assert.Equal(4, rules.Count);
        Assert.Equal("AzmcpAllowGatewayManager", (string?)rules[0]!["name"]);
        Assert.Equal(100, (int?)rules[0]!["properties"]!["priority"]);
        Assert.Equal("AzmcpAllowAzureLoadBalancer", (string?)rules[1]!["name"]);
        Assert.Equal("AzmcpDenyAllInbound", (string?)rules[2]!["name"]);
        Assert.Equal("Deny", (string?)rules[2]!["properties"]!["access"]);
        Assert.Equal("*", (string?)rules[2]!["properties"]!["destinationPortRange"]);
        Assert.Equal("KeepBackendOnly", (string?)rules[3]!["name"]);
        Assert.Equal("Outbound", (string?)rules[3]!["properties"]!["direction"]);

        var associate = arm.Writes[1];
        Assert.Equal(Subnet, associate.Id);
        Assert.Equal("\"subnet\"", associate.Tag!.ToString());
        var subnetBody = JsonNode.Parse(associate.Body!)!;
        Assert.Equal(baseline.IsolationNetworkSecurityGroupId,
            (string?)subnetBody["properties"]!["networkSecurityGroup"]!["id"]);
        Assert.Equal("10.0.0.0/24", (string?)subnetBody["properties"]!["addressPrefix"]);

        Assert.True(await executor.IsIsolatedAsync(baseline, TestContext.Current.CancellationToken));
        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);
        Assert.Equal(2, arm.Writes.Count);
    }

    [Fact]
    public async Task SupportsSubnetWithoutOriginalNsg()
    {
        var arm = new FakeArm(includeOriginalNsg: false);
        var baseline = await Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        Assert.Null(baseline.ExistingNetworkSecurityGroupId);
        Assert.Null(baseline.ExistingNetworkSecurityGroupETag);
        Assert.Empty(baseline.OriginalOutboundSecurityRules);

        await Executor(arm).ApplyAsync(baseline, TestContext.Current.CancellationToken);
        var rules = JsonNode.Parse(arm.Writes[0].Body!)!["properties"]!["securityRules"]!.AsArray();
        Assert.Equal(3, rules.Count);
        Assert.True(await Executor(arm).IsIsolatedAsync(baseline, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IgnoresArmDefaultEmptyPluralRuleProperties()
    {
        var arm = new FakeArm(includeOriginalNsg: true)
        {
            AddEmptyPluralRulePropertiesOnWrite = true
        };
        var executor = Executor(arm);
        var baseline = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);

        Assert.Equal(2, arm.Writes.Count);
        Assert.True(await executor.IsIsolatedAsync(baseline, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Standard_v2")]
    [InlineData("WAF_v2")]
    public async Task SupportsBothV2SkuTiers(string tier)
    {
        var arm = new FakeArm();
        arm.GatewayProperties["sku"]!["tier"] = tier;

        var baseline = await Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        Assert.False(baseline.IsIsolated);
    }

    [Theory]
    [InlineData("Standard")]
    [InlineData("WAF")]
    [InlineData("Basic")]
    public async Task RejectsUnsupportedSku(string tier)
    {
        var arm = new FakeArm();
        arm.GatewayProperties["sku"]!["tier"] = tier;

        await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task RejectsSharedSubnet()
    {
        var arm = new FakeArm();
        arm.SubnetProperties["ipConfigurations"] = new JsonArray(new JsonObject
        {
            ["id"] = Network + "applicationgateways/other/gatewayIPConfigurations/default"
        });

        var error = await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));

        Assert.Contains("shared", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task SupportsLegacyIpConfigurationsOwnershipShape()
    {
        var arm = new FakeArm();
        arm.SubnetProperties["ipConfigurations"] =
            arm.SubnetProperties["applicationGatewayIPConfigurations"]!.DeepClone();
        arm.SubnetProperties.Remove("applicationGatewayIPConfigurations");

        var baseline = await Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        Assert.False(baseline.IsIsolated);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task RejectsOutboundApplicationSecurityGroupRule()
    {
        var arm = new FakeArm(includeOriginalNsg: true);
        arm.OriginalNsgProperties["securityRules"]![1]!["properties"]!["destinationApplicationSecurityGroups"] =
            new JsonArray(new JsonObject { ["id"] = Network + "applicationsecuritygroups/backend" });

        await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task RejectsBaselineDriftBeforeCreatingNsg()
    {
        var arm = new FakeArm(includeOriginalNsg: true);
        var executor = Executor(arm);
        var baseline = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);
        arm.SubnetProperties["routeTable"] = new JsonObject { ["id"] = Network + "routetables/changed" };

        await Assert.ThrowsAsync<ToolInputException>(() =>
            executor.ApplyAsync(baseline, TestContext.Current.CancellationToken));
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task RejectsProtectedSubnetBeforeReadingIt()
    {
        var arm = new FakeArm();
        var executor = Executor(arm, [Subnet]);

        var error = await Assert.ThrowsAsync<ToolInputException>(() => executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        Assert.Single(arm.Reads);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task ConditionalSubnetFailureIsNotRetried()
    {
        var arm = new FakeArm { SubnetWriteStatus = HttpStatusCode.PreconditionFailed };
        var executor = Executor(arm);
        var baseline = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArmRequestException>(() =>
            executor.ApplyAsync(baseline, TestContext.Current.CancellationToken));

        Assert.Equal(2, arm.Writes.Count);
        Assert.Equal(Subnet, arm.Writes[1].Id);
    }

    [Fact]
    public async Task RejectsUnknownSubnetPropertyBeforeWriting()
    {
        var arm = new FakeArm();
        arm.SubnetProperties["futureWritableProperty"] = true;

        var error = await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));

        Assert.Contains("unsupported object shape", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(arm.Writes);
    }

    [Theory]
    [InlineData("resourceNavigationLinks")]
    [InlineData("serviceAssociationLinks")]
    public async Task RejectsSubnetServiceAssociation(string property)
    {
        var arm = new FakeArm();
        arm.SubnetProperties[property] = new JsonArray(new JsonObject { ["id"] = Network + "associations/other" });

        var error = await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));

        Assert.Contains("service association", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task PreservesApplicationGatewaySubnetDelegation()
    {
        var arm = new FakeArm();
        arm.SubnetProperties["delegations"] = new JsonArray(new JsonObject
        {
            ["name"] = "application-gateway",
            ["properties"] = new JsonObject
            {
                ["serviceName"] = "Microsoft.Network/applicationGateways",
                ["actions"] = new JsonArray("Microsoft.Network/virtualNetworks/subnets/action")
            }
        });
        var executor = Executor(arm);
        var baseline = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);

        var delegation = JsonNode.Parse(arm.Writes[1].Body!)!["properties"]!["delegations"]![0]!;
        Assert.Equal("Microsoft.Network/applicationGateways",
            (string?)delegation["properties"]!["serviceName"]);
    }

    [Fact]
    public async Task RejectsUnsupportedSubnetDelegation()
    {
        var arm = new FakeArm();
        arm.SubnetProperties["delegations"] = new JsonArray(new JsonObject
        {
            ["name"] = "other",
            ["properties"] = new JsonObject { ["serviceName"] = "Microsoft.Web/serverFarms" }
        });

        var error = await Assert.ThrowsAsync<ToolInputException>(() => Executor(arm).ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken));

        Assert.Contains("unsupported delegation", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(arm.Writes);
    }

    [Fact]
    public async Task NewOperationReplacesPriorOperationIsolationNsg()
    {
        var arm = new FakeArm(includeOriginalNsg: true);
        var executor = Executor(arm);
        var first = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);
        await executor.ApplyAsync(first, TestContext.Current.CancellationToken);

        var second = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);
        Assert.False(second.IsIsolated);
        Assert.Equal(first.IsolationNetworkSecurityGroupId, second.ExistingNetworkSecurityGroupId);
        Assert.NotEqual(first.IsolationNetworkSecurityGroupId, second.IsolationNetworkSecurityGroupId);
        Assert.Single(second.OriginalOutboundSecurityRules);

        await executor.ApplyAsync(second, TestContext.Current.CancellationToken);
        Assert.Equal(4, arm.Writes.Count);
        Assert.True(await executor.IsIsolatedAsync(second, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectsTamperedOperationSpecificIsolationNsg()
    {
        var arm = new FakeArm();
        var executor = Executor(arm);
        var operationId = Guid.NewGuid();
        var baseline = await executor.ReadPreviewAsync(
            Gateway, operationId, true, TestContext.Current.CancellationToken);
        await executor.ApplyAsync(baseline, TestContext.Current.CancellationToken);
        arm.IsolationNsgBody!["properties"]!["securityRules"]![2]!["properties"]!["access"] = "Allow";

        var error = await Assert.ThrowsAsync<ToolInputException>(() => executor.ReadPreviewAsync(
            Gateway, operationId, false, TestContext.Current.CancellationToken));

        Assert.Contains("invalid ownership or rules", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, arm.Writes.Count);
    }

    [Fact]
    public async Task ConditionalNsgCreateFailureDoesNotOverwriteResource()
    {
        var arm = new FakeArm { IsolationNsgWriteStatus = HttpStatusCode.PreconditionFailed };
        var executor = Executor(arm);
        var baseline = await executor.ReadPreviewAsync(
            Gateway, Guid.NewGuid(), true, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArmRequestException>(() =>
            executor.ApplyAsync(baseline, TestContext.Current.CancellationToken));

        Assert.Single(arm.Writes);
        Assert.Equal(EntityTagHeaderValue.Any, arm.Writes[0].IfNoneMatch);
        Assert.Null(arm.IsolationNsgBody);
    }

    private static GatewaySubnetIsolationExecutor Executor(FakeArm arm, string[]? protectedIds = null) =>
        new(arm, new IsolationSettings(
            true,
            "db",
            "inventory",
            "user",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            protectedIds ?? [],
            GatewayEnabled: true));

    private sealed class FakeArm : IArmResourceClient
    {
        private readonly bool includeOriginalNsg;

        public FakeArm(bool includeOriginalNsg = true)
        {
            this.includeOriginalNsg = includeOriginalNsg;
            if (includeOriginalNsg)
            {
                SubnetProperties["networkSecurityGroup"] = new JsonObject { ["id"] = OriginalNsg };
            }
        }

        public JsonObject GatewayBody { get; } = JsonNode.Parse($$$$"""
            {"id":"{{{{Gateway}}}}","name":"gateway","type":"Microsoft.Network/applicationGateways",
             "location":"chinanorth3","etag":"\"gateway\"","properties":{
              "sku":{"tier":"Standard_v2"},"operationalState":"Running","provisioningState":"Succeeded",
              "gatewayIPConfigurations":[{"id":"{{{{Gateway}}}}/gatewayIPConfigurations/default","properties":{"subnet":{"id":"{{{{Subnet}}}}"}}}]
             }}
            """)!.AsObject();

        public JsonObject SubnetBody { get; } = JsonNode.Parse($$$$"""
            {"id":"{{{{Subnet}}}}","name":"gateway","type":"Microsoft.Network/virtualNetworks/subnets",
             "etag":"\"subnet\"","properties":{"provisioningState":"Succeeded","addressPrefix":"10.0.0.0/24",
                            "applicationGatewayIPConfigurations":[{"id":"{{{{Gateway}}}}/gatewayIPConfigurations/default"}]}}
            """)!.AsObject();

        public JsonObject OriginalNsgBody { get; } = JsonNode.Parse($$$$"""
            {"id":"{{{{OriginalNsg}}}}","name":"original","type":"Microsoft.Network/networkSecurityGroups",
             "location":"chinanorth3","etag":"\"original\"","tags":{"owner":"customer"},"properties":{
              "provisioningState":"Succeeded","securityRules":[
               {"id":"{{{{OriginalNsg}}}}/securityRules/AllowWeb","name":"AllowWeb","type":"Microsoft.Network/networkSecurityGroups/securityRules",
                "properties":{"priority":100,"protocol":"Tcp","access":"Allow","direction":"Inbound","sourceAddressPrefix":"*","destinationAddressPrefix":"*","sourcePortRange":"*","destinationPortRange":"443","provisioningState":"Succeeded"}},
               {"id":"{{{{OriginalNsg}}}}/securityRules/KeepBackendOnly","name":"KeepBackendOnly","type":"Microsoft.Network/networkSecurityGroups/securityRules",
                "properties":{"priority":300,"protocol":"Tcp","access":"Allow","direction":"Outbound","sourceAddressPrefix":"*","destinationAddressPrefix":"10.1.0.0/24","sourcePortRange":"*","destinationPortRange":"443","description":"preserve","provisioningState":"Succeeded"}}
              ]}}
            """)!.AsObject();

        public JsonObject GatewayProperties => GatewayBody["properties"]!.AsObject();
        public JsonObject SubnetProperties => SubnetBody["properties"]!.AsObject();
        public JsonObject OriginalNsgProperties => OriginalNsgBody["properties"]!.AsObject();
        public JsonObject? IsolationNsgBody { get; private set; }
        public bool AddEmptyPluralRulePropertiesOnWrite { get; init; }
        public HttpStatusCode SubnetWriteStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode IsolationNsgWriteStatus { get; init; } = HttpStatusCode.OK;
        public List<(string Id, bool Preview)> Reads { get; } = [];
        public List<(HttpMethod Method, string Id, string? Body, EntityTagHeaderValue? Tag,
            EntityTagHeaderValue? IfNoneMatch)> Writes { get; } = [];

        public Task<HttpResponseMessage> ReadAsync(
            string resourceId,
            string apiVersion,
            string operation,
            bool isPreview,
            CancellationToken cancellationToken)
        {
            Assert.Equal("2024-05-01", apiVersion);
            Reads.Add((resourceId, isPreview));
            JsonObject body;
            if (resourceId == Gateway)
            {
                body = GatewayBody;
            }
            else if (resourceId == Subnet)
            {
                body = SubnetBody;
            }
            else if (resourceId == OriginalNsg && includeOriginalNsg)
            {
                body = OriginalNsgBody;
            }
            else if (IsolationNsgBody is not null
                && resourceId == (string?)IsolationNsgBody["id"])
            {
                body = IsolationNsgBody;
            }
            else
            {
                throw new ArmRequestException(404, operation);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body.ToJsonString())
            });
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string resourceId,
            string apiVersion,
            string operation,
            string? body,
            EntityTagHeaderValue? ifMatch,
            CancellationToken cancellationToken) =>
            SendAsync(method, resourceId, apiVersion, operation, body, ifMatch, null, cancellationToken);

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string resourceId,
            string apiVersion,
            string operation,
            string? body,
            EntityTagHeaderValue? ifMatch,
            EntityTagHeaderValue? ifNoneMatch,
            CancellationToken cancellationToken)
        {
            Assert.Equal("2024-05-01", apiVersion);
            Writes.Add((method, resourceId, body, ifMatch, ifNoneMatch));
            if (resourceId.Contains("/networksecuritygroups/azmcp-agwiso-", StringComparison.Ordinal))
            {
                if (IsolationNsgWriteStatus != HttpStatusCode.OK)
                {
                    throw new ArmRequestException((int)IsolationNsgWriteStatus, operation);
                }

                IsolationNsgBody = JsonNode.Parse(body!)!.AsObject();
                IsolationNsgBody["id"] = resourceId;
                IsolationNsgBody["name"] = resourceId.Split('/')[^1];
                IsolationNsgBody["type"] = "Microsoft.Network/networkSecurityGroups";
                IsolationNsgBody["etag"] = "\"isolation\"";
                IsolationNsgBody["properties"]!["provisioningState"] = "Succeeded";
                foreach (var rule in IsolationNsgBody["properties"]!["securityRules"]!.AsArray())
                {
                    rule!["id"] = resourceId + "/securityRules/" + (string?)rule["name"];
                    rule["type"] = "Microsoft.Network/networkSecurityGroups/securityRules";
                    rule["properties"]!["provisioningState"] = "Succeeded";
                    if (AddEmptyPluralRulePropertiesOnWrite)
                    {
                        rule["properties"]!["sourcePortRanges"] = new JsonArray();
                        rule["properties"]!["destinationPortRanges"] = new JsonArray();
                        rule["properties"]!["sourceAddressPrefixes"] = new JsonArray();
                        rule["properties"]!["destinationAddressPrefixes"] = new JsonArray();
                    }
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            if (resourceId == Subnet)
            {
                if (SubnetWriteStatus != HttpStatusCode.OK)
                {
                    throw new ArmRequestException((int)SubnetWriteStatus, operation);
                }

                var update = JsonNode.Parse(body!)!;
                SubnetProperties["networkSecurityGroup"] = update["properties"]!["networkSecurityGroup"]!.DeepClone();
                SubnetBody["etag"] = "\"subnet-updated\"";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            throw new InvalidOperationException(resourceId);
        }
    }
}