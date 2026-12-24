using Azmcp.Server.Authentication;
using Azmcp.Server.Commands;
using Azmcp.Server.Models;
using Azmcp.Server.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed partial class HttpProtocolTests
{
    public static bool IsGatewayWafLiveEnabled =>
        Environment.GetEnvironmentVariable("AZMCP_WAF_LIVE") == "1";

    [Fact(Skip = "Requires an owned Azure China WAF v2 fixture and an ephemeral ARM token.",
        SkipUnless = nameof(IsGatewayWafLiveEnabled))]
    [Trait("TestType", "Live")]
    public async Task GatewayWafLiveMcpAppliesExactHostnameBlock()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = Environment.GetEnvironmentVariable("AZMCP_WAF_LIVE_RUN") ?? string.Empty;
        Assert.Matches(@"\A[a-f0-9]{12}\z", run);
        Assert.True(Guid.TryParseExact(Environment.GetEnvironmentVariable("AZMCP_WAF_LIVE_SUBSCRIPTION"), "D", out var subscription));
        var network = $"/subscriptions/{subscription:D}/resourcegroups/rg-azmcp-waf-live-{run}/providers/microsoft.network/";
        var gateway = network + $"applicationgateways/gw-{run}";
        var policy = network + $"applicationgatewaywebapplicationfirewallpolicies/waf-{run}";
        var hostname = $"target-{run}.example.test";
        var tokenProvider = Substitute.For<IAzureAccessTokenProvider>();
        var armToken = Environment.GetEnvironmentVariable("AZMCP_WAF_LIVE_ARM_TOKEN");
        Environment.SetEnvironmentVariable("AZMCP_WAF_LIVE_ARM_TOKEN", null);
        Assert.True(!string.IsNullOrWhiteSpace(armToken), "Missing ephemeral ARM token.");
        tokenProvider.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(armToken!);

        var repository = Substitute.For<IIsolationRepository>();
        IsolationOperation? operation = null;
        const string leaseOwner = "waf-live-test-worker";
        repository.When(x => x.CreatePreviewAsync(Arg.Any<IsolationOperation>(), Arg.Any<CancellationToken>()))
            .Do(call => operation = call.Arg<IsolationOperation>());
        repository.GetOperationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => operation?.OperationId == call.Arg<Guid>() ? operation : null);
        repository.QueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.NotNull(operation);
            Assert.Equal(operation.OperationId, call.Arg<Guid>());
            Assert.Equal(IsolationOperationStatus.PendingApproval, operation.Status);
            operation = operation with { Status = IsolationOperationStatus.Queued, QueuedAt = DateTimeOffset.UtcNow };
            return true;
        });
        repository.BeginVerifyingAsync(Arg.Any<Guid>(), leaseOwner, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Assert.NotNull(operation);
                Assert.Equal(IsolationOperationStatus.Running, operation.Status);
                operation = operation with { Status = IsolationOperationStatus.Verifying, VerifyingAt = DateTimeOffset.UtcNow };
                return true;
            });
        repository.CompleteAsync(Arg.Any<Guid>(), leaseOwner, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Assert.NotNull(operation);
                operation = operation with
                {
                    Status = call.ArgAt<string>(2), Outcome = call.ArgAt<string>(3), CompletedAt = DateTimeOffset.UtcNow
                };
                return true;
            });

        await using var app = await StartAsync(cloud: "AzureChina", isolationEnabled: true, gatewayWafPolicyId: policy,
            isolationRepository: repository, armAccessTokenProvider: tokenProvider);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(client, includeIsolationPermission: true,
            issuer: $"https://login.partner.microsoftonline.cn/{AuthenticationTests.Tenant}/v2.0");
        var listed = await mcp.ListToolsAsync(cancellationToken: cancellationToken);
        Assert.Contains(listed, tool => tool.Name == IsolateCommand.GatewayWafToolName);

        var executor = app.Services.GetRequiredService<IGatewayWafIsolationExecutor>();
        var before = await executor.ReadAsync(gateway, hostname, true, cancellationToken);
        Assert.False(before.IsBlocked);
        var arguments = WafPreviewArguments(gateway, hostname);
        arguments["ticket"] = $"LAB-WAF-{run}";
        var preview = ToolContent(await CallWafAsync(mcp, arguments));
        Assert.Equal("ready-for-confirmation", preview.GetProperty("status").GetString());
        var operationId = preview.GetProperty("operationId").GetGuid();
        var plan = preview.GetProperty("plan");
        Assert.Equal(gateway, plan.GetProperty("resourceId").GetString());
        Assert.Equal(before.Field, plan.GetProperty("field").GetString());
        Assert.Equal(before, await executor.ReadAsync(gateway, hostname, true, cancellationToken));
        var digest = plan.GetProperty("planDigest").GetString()!;
        var confirm = ConfirmArguments(operationId, digest);
        confirm["confirmation"] = $"APPROVE {operationId:D} {digest}";
        Assert.Equal(IsolationOperationStatus.Queued,
            ToolContent(await CallWafAsync(mcp, confirm)).GetProperty("status").GetString());

        Assert.NotNull(operation);
        var now = DateTimeOffset.UtcNow;
        operation = operation with
        {
            Status = IsolationOperationStatus.Running, LeaseOwner = leaseOwner,
            StartedAt = now, LeaseExpiresAt = now.AddSeconds(120), AttemptCount = 1
        };
        await app.Services.GetRequiredService<IIsolationOperationProcessor>().ProcessAsync(operation, cancellationToken);
        var status = ToolContent(await CallWafAsync(mcp, new() { ["action"] = "status", ["operationId"] = operationId }));
        Assert.True(status.GetProperty("status").GetString() == IsolationOperationStatus.Isolated,
            status.GetProperty("outcome").GetString());
        Assert.Equal(1, status.GetProperty("attemptCount").GetInt32());
        var after = await executor.ReadAsync(gateway, hostname, false, cancellationToken);
        Assert.True(after.IsBlocked);
        Assert.NotEqual(before.PolicyETag, after.PolicyETag);
        Assert.Equal(before.PolicyContentHash, after.PolicyContentHash);
        Assert.Equal(before.RuleName, after.RuleName);
        TestContext.Current.TestOutputHelper?.WriteLine($"Operation={operationId:D}; status=Isolated; attempts=1; rule={after.RuleName}");
    }
}