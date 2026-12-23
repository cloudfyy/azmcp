using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Azmcp.Server.Services;

public static class ArmHttpClients
{
    internal const string DefaultName = "arm";
    internal const string PreviewName = "arm-preview";

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    public static void AddArmHttpClients(this IServiceCollection services)
    {
        services.AddHttpClient(DefaultName)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
        services.AddHttpClient(PreviewName)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler)
            .AddResilienceHandler("preview-read", static builder =>
            {
                var retry = new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = 2,
                    Delay = TimeSpan.FromMilliseconds(250),
                    MaxDelay = MaxRetryDelay,
                    ShouldHandle = static args => ValueTask.FromResult(ShouldRetry(args.Outcome)),
                    DelayGenerator = static args => ValueTask.FromResult(
                        args.Outcome.Result is { } response ? ArmResourceClient.GetRetryAfter(response) : null)
                };
                retry.DisableForUnsafeHttpMethods();
                builder.AddTimeout(TimeSpan.FromSeconds(15)).AddRetry(retry);
            });
    }

    private static HttpClientHandler CreatePrimaryHandler() => new() { AllowAutoRedirect = false };

    private static bool ShouldRetry(Outcome<HttpResponseMessage> outcome)
    {
        if (outcome.Result is { } response)
        {
            return response.StatusCode is HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout
                && (ArmResourceClient.GetRetryAfter(response) is not { } delay || delay <= MaxRetryDelay);
        }

        return outcome.Exception is HttpRequestException
        {
            StatusCode: null,
            HttpRequestError: HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError
                or HttpRequestError.ResponseEnded
        };
    }
}
