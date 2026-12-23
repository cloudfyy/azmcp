using System.Net;
using System.Text;
using System.Text.Json;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azmcp.Server.Services.Notifications;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class GraphMailSenderTests
{
    [Fact]
    public async Task ChinaNotificationUsesChinaGraphScopeAndConfiguredRecipients()
    {
        var scopes = new List<string>();
        string? requestUri = null;
        string? requestBody = null;
        using var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            requestUri = request.RequestUri?.ToString();
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("graph").Returns(client);
        var credentials = Substitute.For<INotificationTokenCredentialProvider>();
        credentials.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(
                new TestTokenCredential(context => scopes.AddRange(context.Scopes))));
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAuth:Cloud"] = "AzureChina"
            })
            .Build());
        var mailSender = new GraphMailSender(
            new NotificationAccessTokenProvider(credentials),
            factory,
            cloud);

        await mailSender.SendAsync(
            Notification(),
            saveToSentItems: false,
            TestContext.Current.CancellationToken);

        Assert.Contains(
            "https://microsoftgraph.chinacloudapi.cn/.default",
            scopes);
        Assert.StartsWith(
            "https://microsoftgraph.chinacloudapi.cn/v1.0/users/",
            requestUri,
            StringComparison.Ordinal);
        Assert.Contains("sender%40example.cn", requestUri, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(requestBody!);
        Assert.False(body.RootElement.GetProperty("saveToSentItems").GetBoolean());
        var recipients = body.RootElement
            .GetProperty("message")
            .GetProperty("toRecipients");
        Assert.Equal(2, recipients.GetArrayLength());
        Assert.Equal(
            "soc@example.cn",
            recipients[0].GetProperty("emailAddress").GetProperty("address").GetString());
    }

    [Fact]
    public async Task GraphNonAcceptedResponseIsExplicitFailure()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    """{"secret":"backend"}""",
                    Encoding.UTF8,
                    "application/json")
            }));
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("graph").Returns(client);
        var credentials = Substitute.For<INotificationTokenCredentialProvider>();
        credentials.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(new TestTokenCredential()));
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAuth:Cloud"] = "AzureChina"
            })
            .Build());
        var mailSender = new GraphMailSender(
            new NotificationAccessTokenProvider(credentials),
            factory,
            cloud);

        var error = await Assert.ThrowsAsync<GraphMailRequestException>(() =>
            mailSender.SendAsync(
                Notification(),
                saveToSentItems: false,
                TestContext.Current.CancellationToken));

        Assert.Equal(403, error.Status);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    private static IsolationNotification Notification() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        IsolationOperationStatus.Isolated,
        "sender@example.cn",
        ["soc@example.cn", "group@example.cn"],
        "[Emergency Isolation] Isolated: INC-42",
        "Operation completed.",
        IsolationNotificationStatus.Sending,
        1,
        DateTimeOffset.UtcNow,
        null,
        "worker-a",
        DateTimeOffset.UtcNow.AddMinutes(1));
}
