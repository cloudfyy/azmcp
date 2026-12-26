using System.Text.Json;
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
    public static bool IsGatewayLiveEnabled =>
        Environment.GetEnvironmentVariable("AZMCP_GATEWAY_LIVE") == "1";

    [Fact(Skip = "Requires an owned Azure China Application Gateway v2 fixture and an ephemeral ARM token.",
        SkipUnless = nameof(IsGatewayLiveEnabled))]
    [Trait("TestType", "Live")]
    public async Task GatewayLiveMcpAssociatesOperationSpecificIsolationNsg()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = Environment.GetEnvironmentVariable("AZMCP_GATEWAY_LIVE_RUN") ?? string.Empty;
        Assert.Matches(@"\A[a-f0-9]{12}\z", run);
        var gateway = Environment.GetEnvironmentVariable("AZMCP_GATEWAY_LIVE_RESOURCE_ID") ?? string.Empty;
        Assert.True(AzureResourceId.TryValidateApplicationGateway(gateway));
        gateway = AzureResourceId.Normalize(gateway);

        var tokenProvider = Substitute.For<IAzureAccessTokenProvider>();
        var armToken = Environment.GetEnvironmentVariable("AZMCP_GATEWAY_LIVE_ARM_TOKEN");
        Environment.SetEnvironmentVariable("AZMCP_GATEWAY_LIVE_ARM_TOKEN", null);
        Assert.True(!string.IsNullOrWhiteSpace(armToken), "Missing ephemeral ARM token.");
        tokenProvider.GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(armToken!);

        var repository = Substitute.For<IIsolationRepository>();
        IsolationOperation? operation = null;
        const string leaseOwner = "gateway-live-test-worker";
        repository.When(x => x.CreatePreviewAsync(Arg.Any<IsolationOperation>(), Arg.Any<CancellationToken>()))
            .Do(call => operation = call.Arg<IsolationOperation>());
        repository.GetOperationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => operation?.OperationId == call.Arg<Guid>() ? operation : null);
        repository.QueueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.NotNull(operation);
            Assert.Equal(operation.OperationId, call.Arg<Guid>());
            operation = operation with { Status = IsolationOperationStatus.Queued, QueuedAt = DateTimeOffset.UtcNow };
            return true;
        });
        repository.BeginVerifyingAsync(Arg.Any<Guid>(), leaseOwner, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Assert.NotNull(operation);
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

        await using var app = await StartAsync(
            cloud: "AzureChina",
            isolationEnabled: true,
            gatewayEnabled: true,
            isolationRepository: repository,
            armAccessTokenProvider: tokenProvider);
        using var client = app.GetTestClient();
        await using var mcp = await ConnectAsync(
            client,
            includeIsolationPermission: true,
            issuer: $"https://login.partner.microsoftonline.cn/{AuthenticationTests.Tenant}/v2.0");
        var listed = await mcp.ListToolsAsync(cancellationToken: cancellationToken);
        Assert.Contains(listed, tool => tool.Name == IsolateCommand.GatewayToolName);

        var arguments = GatewayPreviewArguments(gateway);
        arguments["ticket"] = $"LAB-GATEWAY-{run}";
        var preview = ToolContent(await CallGatewayAsync(mcp, arguments));
        Assert.Equal("ready-for-confirmation", preview.GetProperty("status").GetString());
        var operationId = preview.GetProperty("operationId").GetGuid();
        var digest = preview.GetProperty("plan").GetProperty("planDigest").GetString()!;
        var confirm = ConfirmArguments(operationId, digest);
        confirm["confirmation"] = $"APPROVE {operationId:D} {digest}";
        Assert.Equal(IsolationOperationStatus.Queued,
            ToolContent(await CallGatewayAsync(mcp, confirm)).GetProperty("status").GetString());

        Assert.NotNull(operation);
        var now = DateTimeOffset.UtcNow;
        operation = operation with
        {
            Status = IsolationOperationStatus.Running,
            LeaseOwner = leaseOwner,
            StartedAt = now,
            LeaseExpiresAt = now.AddSeconds(120),
            AttemptCount = 1
        };
        await app.Services.GetRequiredService<IIsolationOperationProcessor>()
            .ProcessAsync(operation, cancellationToken);
        var status = ToolContent(await CallGatewayAsync(
            mcp,
            new() { ["action"] = "status", ["operationId"] = operationId }));
        Assert.Equal(IsolationOperationStatus.Isolated, status.GetProperty("status").GetString());

        var baseline = JsonSerializer.Deserialize(
            operation.BaselineStateJson!,
            AzmcpJsonContext.Default.GatewaySubnetIsolationBaseline)!;
        var executor = app.Services.GetRequiredService<IGatewaySubnetIsolationExecutor>();
        Assert.True(await executor.IsIsolatedAsync(baseline, cancellationToken));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Operation={operationId:D}; status=Isolated; attempts=1; subnet={baseline.SubnetId}; isolationNsg={baseline.IsolationNetworkSecurityGroupId}");
    }
}