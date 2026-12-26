using System.Net;
using System.Net.Http.Headers;
using Azmcp.Server.Authentication;
using Azmcp.Server.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewRetriesShortArmHintsAtMostTwice(bool succeeds)
    {
        var requests = 0;
        using var services = CreateServices((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = new HttpResponseMessage(++requests switch
            {
                1 => HttpStatusCode.TooManyRequests,
                3 when succeeds => HttpStatusCode.OK,
                _ => HttpStatusCode.ServiceUnavailable
            });
            response.Headers.RetryAfter = new RetryConditionHeaderValue(
                requests == 1 ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
            if (requests == 1)
            {
                response.Headers.TryAddWithoutValidation("x-ms-retry-after-ms", "0");
            }

            return Task.FromResult(response);
        });
        var client = CreateClient(services.GetRequiredService<IHttpClientFactory>());
        var cancellationToken = TestContext.Current.CancellationToken;

        if (succeeds)
        {
            using var response = await client.ReadAsync(
                ResourceId, "2024-04-01", "read preview", isPreview: true, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ArmRequestException>(() => client.ReadAsync(
                ResourceId, "2024-04-01", "read preview", isPreview: true, cancellationToken));
            Assert.Equal(503, error.Status);
        }

        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task PreviewReturnsLongArmRetryHintWithoutRetryingEarly()
    {
        var requests = 0;
        using var services = CreateServices((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("x-ms-retry-after-ms", "2001");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        var client = CreateClient(services.GetRequiredService<IHttpClientFactory>());

        var error = await Assert.ThrowsAsync<ArmRequestException>(() => client.ReadAsync(
            ResourceId, "2024-04-01", "read preview", isPreview: true, TestContext.Current.CancellationToken));

        Assert.Equal(429, error.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(2001), error.RetryAfter);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task PreviewRecoversFromTransientConnectionError()
    {
        var requests = 0;
        using var services = CreateServices((_, _) =>
        {
            if (++requests == 1)
            {
                return Task.FromException<HttpResponseMessage>(
                    new HttpRequestException(HttpRequestError.ConnectionError, "Connection reset."));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = CreateClient(services.GetRequiredService<IHttpClientFactory>());

        using var response = await client.ReadAsync(
            ResourceId, "2024-04-01", "read preview", isPreview: true, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ConditionalCreateSendsIfNoneMatchWildcard()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Empty(request.Headers.IfMatch);
            Assert.Single(request.Headers.IfNoneMatch);
            Assert.Equal(EntityTagHeaderValue.Any, request.Headers.IfNoneMatch.Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        using var httpClient = new HttpClient(handler);
        var client = CreateClient(httpClient);

        using var response = await client.SendAsync(
            HttpMethod.Put,
            ResourceId,
            "2024-04-01",
            "create resource",
            "{}",
            null,
            EntityTagHeaderValue.Any,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("PATCH", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("PUT", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("GET", true, HttpStatusCode.Unauthorized)]
    [InlineData("GET", true, HttpStatusCode.Forbidden)]
    [InlineData("GET", true, HttpStatusCode.NotFound)]
    public async Task WorkerReadsWritesAndPermanentPreviewErrorsAreNotRetried(
        string method,
        bool isPreview,
        HttpStatusCode status)
    {
        var requests = 0;
        using var services = CreateServices((request, _) =>
        {
            requests++;
            Assert.Equal(method, request.Method.Method);
            var response = new HttpResponseMessage(status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        var client = CreateClient(services.GetRequiredService<IHttpClientFactory>());
        var cancellationToken = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<ArmRequestException>(() => method == "GET"
            ? client.ReadAsync(ResourceId, "2024-04-01", "read state", isPreview, cancellationToken)
            : client.SendAsync(new HttpMethod(method), ResourceId, "2024-04-01", "update state",
                "{}", new EntityTagHeaderValue("\"etag\""), cancellationToken));

        Assert.Equal((int)status, error.Status);
        Assert.Equal(1, requests);
    }

    private static ServiceProvider CreateServices(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync)
    {
        var services = new ServiceCollection();
        services.AddArmHttpClients();
        services.AddHttpClient(ArmHttpClients.DefaultName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHttpMessageHandler(sendAsync));
        services.AddHttpClient(ArmHttpClients.PreviewName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHttpMessageHandler(sendAsync));
        return services.BuildServiceProvider();
    }

    private static ArmResourceClient CreateClient(HttpClient httpClient)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(ArmHttpClients.DefaultName).Returns(httpClient);
        return CreateClient(factory);
    }

    private static ArmResourceClient CreateClient(IHttpClientFactory factory)
    {
        var provider = Substitute.For<IAzureTokenCredentialProvider>();
        provider.GetCredentialAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TokenCredential>(new TestTokenCredential()));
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
