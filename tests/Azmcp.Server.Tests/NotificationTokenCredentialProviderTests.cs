using Azmcp.Server.Authentication;
using Azmcp.Server.Services;
using Azmcp.Server.Services.Notifications;
using Azure.Core;
using Azure.Identity;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class NotificationTokenCredentialProviderTests
{
    [Fact]
    public async Task EmptyClientIdReusesHostingCredential()
    {
        var hosting = Substitute.For<IAzureTokenCredentialProvider>();
        var credential = Substitute.For<TokenCredential>();
        hosting.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(credential));
        var provider = new NotificationTokenCredentialProvider(
            hosting,
            Settings(string.Empty));

        var result = await provider.GetCredentialAsync(TestContext.Current.CancellationToken);

        Assert.Same(credential, result);
        await hosting.Received(1).GetCredentialAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DedicatedClientIdUsesManagedIdentityCredential()
    {
        var hosting = Substitute.For<IAzureTokenCredentialProvider>();
        var provider = new NotificationTokenCredentialProvider(
            hosting,
            Settings("11111111-1111-1111-1111-111111111111"));

        var result = await provider.GetCredentialAsync(TestContext.Current.CancellationToken);

        Assert.IsType<ManagedIdentityCredential>(result);
        await hosting.DidNotReceiveWithAnyArgs()
            .GetCredentialAsync(TestContext.Current.CancellationToken);
    }

    private static IsolationSettings Settings(string managedIdentityClientId) =>
        new(
            true,
            "postgres.example.test",
            "inventory",
            "control-principal",
            "2024-04-01",
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),
            [],
            Notification: new NotificationSettings(
                true,
                managedIdentityClientId,
                "sender@example.cn",
                ["soc@example.cn"],
                "[Emergency Isolation]",
                [],
                false,
                5,
                120,
                5,
                10,
                60));
}
