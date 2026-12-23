using System.Net;
using System.Net.Http.Headers;
using Azmcp.Server.Authentication;
using Azmcp.Server.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class ArmResourceClientTests
{
    private const string ResourceId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/isolation-lab/providers/Microsoft.Web/sites/app-test";

    [Fact]
    public async Task XmsRetryAfterMillisecondsTakesPrecedenceAndResponseBodyIsNotExposed()
    {
        var requests = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"secret":"backend"}""")
            };
            response.Headers.TryAddWithoutValidation("x-ms-retry-after-ms", "1750");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(9));
            return Task.FromResult(response);
        });
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(httpClient);

        var error = await Assert.ThrowsAsync<ArmRequestException>(() =>
            client.SendAsync(
                HttpMethod.Get,
                ResourceId,
                "2024-04-01",
                "read App Service state",
                null,
                null,
                TestContext.Current.CancellationToken));

        Assert.Equal(429, error.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(1750), error.RetryAfter);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task StandardRetryAfterIsUsedWhenArmSpecificHeaderIsMissing()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return Task.FromResult(response);
        });
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(httpClient);

        var error = await Assert.ThrowsAsync<ArmRequestException>(() =>
            client.SendAsync(
                HttpMethod.Get,
                ResourceId,
                "2024-04-01",
                "read App Service state",
                null,
                null,
                TestContext.Current.CancellationToken));

        Assert.Equal(TimeSpan.FromSeconds(12), error.RetryAfter);
    }

    private static ArmResourceClient CreateClient(HttpClient httpClient)
    {
        var provider = Substitute.For<IAzureTokenCredentialProvider>();
        provider.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(new TestTokenCredential()));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("arm").Returns(httpClient);
        var cloud = AzureCloudSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAuth:Cloud"] = "AzureChina"
            })
            .Build());
        return new ArmResourceClient(
            new AzureAccessTokenProvider(provider),
            factory,
            cloud);
    }
}
