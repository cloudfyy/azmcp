using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class VirtualMachineIsolationExecutorTests
{
    private const string VirtualMachineResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Compute/virtualMachines/vm-test";
    private const string NicResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkInterfaces/vm-test-nic";
    private const string OriginalNsgResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkSecurityGroups/original-nsg";

    [Fact]
    public async Task PreviewReadsTheVmAndItsNicThroughThePreviewClient()
    {
        var paths = new List<string>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (StringComparer.OrdinalIgnoreCase.Equals(path, VirtualMachineResourceId))
            {
                return Task.FromResult(Response(HttpStatusCode.OK, VirtualMachineJson()));
            }

            var response = Response(HttpStatusCode.OK, NicJson(OriginalNsgResourceId));
            response.Headers.ETag = new EntityTagHeaderValue("\"nic-etag\"");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client, isPreview: true);

        var baseline = await executor.ReadPreviewBaselineAsync(
            VirtualMachineResourceId, Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal([VirtualMachineResourceId, NicResourceId], paths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(OriginalNsgResourceId, Assert.Single(baseline.NetworkInterfaces).ExistingNetworkSecurityGroupId);
    }

    [Theory]
    [InlineData(VirtualMachineIsolationDirection.Inbound, 1)]
    [InlineData(VirtualMachineIsolationDirection.Outbound, 1)]
    [InlineData(VirtualMachineIsolationDirection.Both, 2)]
    public async Task ReadApplyAndVerifyUsesRequestedDenyAllRulesAndConditionalNicUpdate(
        string networkDirection,
        int expectedRuleCount)
    {
        var operationId = Guid.NewGuid();
        var isolationNsgResourceId =
            $"/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkSecurityGroups/azmcp-vmiso-{operationId:N}-0";
        var calls = 0;
        using var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            var call = calls++;
            if (call is 0 or 6)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Contains("Microsoft.Compute", request.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("api-version=2024-07-01", request.RequestUri.Query, StringComparison.Ordinal);
                return Response(HttpStatusCode.OK, VirtualMachineJson());
            }

            if (call == 1)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("2024-05-01", request.RequestUri!.Query.Split('=').Last());
                var response = Response(HttpStatusCode.OK, NicJson(OriginalNsgResourceId));
                response.Headers.ETag = new EntityTagHeaderValue("\"nic-etag\"", isWeak: true);
                return response;
            }

            if (call == 2)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Contains(NicResourceId, request.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                var response = Response(HttpStatusCode.OK, NicJson(OriginalNsgResourceId));
                response.Headers.ETag = new EntityTagHeaderValue("\"nic-etag\"", isWeak: true);
                return response;
            }

            if (call == 3)
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.Contains(isolationNsgResourceId, request.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(body);
                var rules = document.RootElement.GetProperty("properties").GetProperty("securityRules");
                Assert.Equal(expectedRuleCount, rules.GetArrayLength());
                if (networkDirection == VirtualMachineIsolationDirection.Outbound)
                {
                    AssertDenyAllRule(rules[0], "DenyAllOutbound", "Outbound");
                }
                else
                {
                    AssertDenyAllRule(rules[0], "DenyAllInbound", "Inbound");
                    if (networkDirection == VirtualMachineIsolationDirection.Both)
                    {
                        AssertDenyAllRule(rules[1], "DenyAllOutbound", "Outbound");
                    }
                }
                return Response(HttpStatusCode.Created, "{}");
            }

            if (call == 4)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Contains(isolationNsgResourceId, request.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                return Response(HttpStatusCode.OK, DenyAllNsgJson(isolationNsgResourceId, networkDirection));
            }

            if (call == 5)
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.Equal("\"nic-etag\"", Assert.Single(request.Headers.IfMatch).Tag);
                Assert.True(Assert.Single(request.Headers.IfMatch).IsWeak);
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                Assert.Equal("chinanorth3", root.GetProperty("location").GetString());
                var properties = root.GetProperty("properties");
                Assert.Equal(
                    isolationNsgResourceId,
                    properties.GetProperty("networkSecurityGroup").GetProperty("id").GetString());
                var ipConfiguration = Assert.Single(properties.GetProperty("ipConfigurations").EnumerateArray());
                Assert.False(ipConfiguration.TryGetProperty("id", out _));
                Assert.False(ipConfiguration.GetProperty("properties").TryGetProperty("provisioningState", out _));
                return Response(HttpStatusCode.OK, "{}");
            }

            if (call == 7)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var response = Response(HttpStatusCode.OK, NicJson(isolationNsgResourceId));
                response.Headers.ETag = new EntityTagHeaderValue("\"nic-etag-after\"");
                return response;
            }

            if (call == 8)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Contains(isolationNsgResourceId, request.RequestUri!.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                return Response(HttpStatusCode.OK, DenyAllNsgJson(isolationNsgResourceId, networkDirection));
            }

            throw new InvalidOperationException($"Unexpected ARM request #{call}.");
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);

        var baseline = await executor.ReadBaselineAsync(
            VirtualMachineResourceId,
            operationId,
            TestContext.Current.CancellationToken);

        baseline = baseline with { NetworkDirection = networkDirection };
        Assert.Equal(OriginalNsgResourceId, baseline.NetworkInterfaces.Single().ExistingNetworkSecurityGroupId);
        Assert.Equal(isolationNsgResourceId, baseline.NetworkInterfaces.Single().IsolationNetworkSecurityGroupId);
        Assert.Equal(64, baseline.Hash.Length);

        await executor.ApplyIsolationAsync(baseline, TestContext.Current.CancellationToken);
        var isolated = await executor.IsIsolatedAsync(baseline, TestContext.Current.CancellationToken);

        Assert.True(isolated);
        Assert.Equal(9, calls);
    }

    [Fact]
    public void LegacyBaselineWithoutDirectionDefaultsToBoth()
    {
        var json = JsonSerializer.Serialize(new
        {
            resourceId = VirtualMachineResourceId,
            hash = new string('b', 64),
            networkInterfaces = Array.Empty<object>()
        });

        var baseline = JsonSerializer.Deserialize(
            json,
            AzmcpJsonContext.Default.VirtualMachineBaseline);

        Assert.NotNull(baseline);
        Assert.Equal(VirtualMachineIsolationDirection.Both, baseline.NetworkDirection);
    }

    [Fact]
    public async Task VerificationRejectsUnexpectedAllowRuleInIsolationNsg()
    {
        var operationId = Guid.NewGuid();
        var isolationNsgResourceId =
            $"/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/networkSecurityGroups/azmcp-vmiso-{operationId:N}-0";
        var calls = 0;
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = calls++ switch
            {
                0 => Response(HttpStatusCode.OK, VirtualMachineJson()),
                1 => Response(HttpStatusCode.OK, NicJson(isolationNsgResourceId)),
                2 => Response(HttpStatusCode.OK, DenyAllNsgJsonWithAllow(isolationNsgResourceId)),
                _ => throw new InvalidOperationException("Unexpected ARM request.")
            };
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var executor = CreateExecutor(client);
        var baseline = new VirtualMachineBaseline(
            VirtualMachineResourceId,
            new string('b', 64),
            [
                new VirtualMachineNicBaseline(
                    NicResourceId,
                    "chinanorth3",
                    "\"nic-etag\"",
                    null,
                    isolationNsgResourceId)
            ]);

        var isolated = await executor.IsIsolatedAsync(baseline, TestContext.Current.CancellationToken);

        Assert.False(isolated);
        Assert.Equal(3, calls);
    }

    private static VirtualMachineIsolationExecutor CreateExecutor(HttpClient client, bool isPreview = false)
    {
        var provider = Substitute.For<IAzureTokenCredentialProvider>();
        provider.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(new TestTokenCredential()));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(isPreview ? ArmHttpClients.PreviewName : ArmHttpClients.DefaultName).Returns(client);
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAuth:Cloud"] = "AzureChina"
            })
            .Build());
        var settings = new IsolationSettings(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            ["/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/control/providers/Microsoft.Web/sites/app-control"]);
        return new(new ArmResourceClient(
            new AzureAccessTokenProvider(provider),
            factory,
            cloud), settings);
    }

    private static string VirtualMachineJson() => JsonSerializer.Serialize(new
    {
        id = VirtualMachineResourceId,
        properties = new
        {
            networkProfile = new
            {
                networkInterfaces = new[] { new { id = NicResourceId } }
            }
        }
    });

    private static string NicJson(string nsgResourceId) => JsonSerializer.Serialize(new
    {
        id = NicResourceId,
        location = "chinanorth3",
        tags = new { purpose = "isolation-test" },
        properties = new
        {
            provisioningState = "Succeeded",
            networkSecurityGroup = new { id = nsgResourceId },
            ipConfigurations = new[]
            {
                new
                {
                    name = "ipconfig1",
                    id = $"{NicResourceId}/ipConfigurations/ipconfig1",
                    type = "Microsoft.Network/networkInterfaces/ipConfigurations",
                    properties = new
                    {
                        provisioningState = "Succeeded",
                        privateIPAddress = "10.0.0.4",
                        privateIPAllocationMethod = "Dynamic",
                        subnet = new
                        {
                            id = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Network/virtualNetworks/vnet/subnets/default"
                        },
                        primary = true,
                        privateIPAddressVersion = "IPv4"
                    }
                }
            },
            dnsSettings = new
            {
                dnsServers = Array.Empty<string>(),
                appliedDnsServers = Array.Empty<string>(),
                internalDomainNameSuffix = "example.internal"
            },
            enableAcceleratedNetworking = false,
            enableIPForwarding = false,
            disableTcpStateTracking = false,
            nicType = "Standard",
            auxiliaryMode = "None",
            auxiliarySku = "None"
        }
    });

    private static string DenyAllNsgJson(
        string nsgResourceId,
        string networkDirection = VirtualMachineIsolationDirection.Both) => JsonSerializer.Serialize(new
        {
            id = nsgResourceId,
            properties = new
            {
                provisioningState = "Succeeded",
                securityRules = networkDirection switch
                {
                    VirtualMachineIsolationDirection.Inbound =>
                        new[] { Rule("DenyAllInbound", "Inbound") },
                    VirtualMachineIsolationDirection.Outbound =>
                        new[] { Rule("DenyAllOutbound", "Outbound") },
                    _ => new[]
                    {
                        Rule("DenyAllInbound", "Inbound"),
                        Rule("DenyAllOutbound", "Outbound")
                    }
                }
            }
        });

    private static string DenyAllNsgJsonWithAllow(string nsgResourceId) => JsonSerializer.Serialize(new
    {
        id = nsgResourceId,
        properties = new
        {
            securityRules = new[]
            {
                Rule("DenyAllInbound", "Inbound"),
                Rule("AllowInbound", "Inbound", "Allow", 50),
                Rule("DenyAllOutbound", "Outbound")
            }
        }
    });

    private static object Rule(string name, string direction, string access = "Deny", int priority = 100) => new
    {
        name,
        properties = new
        {
            priority,
            protocol = "*",
            access,
            direction,
            sourceAddressPrefix = "*",
            sourcePortRange = "*",
            destinationAddressPrefix = "*",
            destinationPortRange = "*"
        }
    };

    private static void AssertDenyAllRule(JsonElement rule, string name, string direction)
    {
        var properties = rule.GetProperty("properties");
        Assert.Equal(name, rule.GetProperty("name").GetString());
        Assert.Equal("Deny", properties.GetProperty("access").GetString());
        Assert.Equal(direction, properties.GetProperty("direction").GetString());
        Assert.Equal("*", properties.GetProperty("protocol").GetString());
        Assert.Equal(100, properties.GetProperty("priority").GetInt32());
        Assert.Equal("*", properties.GetProperty("sourceAddressPrefix").GetString());
        Assert.Equal("*", properties.GetProperty("sourcePortRange").GetString());
        Assert.Equal("*", properties.GetProperty("destinationAddressPrefix").GetString());
        Assert.Equal("*", properties.GetProperty("destinationPortRange").GetString());
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
