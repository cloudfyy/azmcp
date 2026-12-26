using System.Globalization;
using System.Net.Http.Headers;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Polly.Timeout;

namespace Azmcp.Server.Services;

public sealed class ArmResourceClient(
    IAzureAccessTokenProvider accessTokenProvider,
    IHttpClientFactory httpClientFactory,
    AzureCloudSettings cloud) : IArmResourceClient
{
    public Task<HttpResponseMessage> ReadAsync(
        string resourceId,
        string apiVersion,
        string operation,
        bool isPreview,
        CancellationToken cancellationToken) =>
        SendAsync(
            isPreview ? ArmHttpClients.PreviewName : ArmHttpClients.DefaultName,
            HttpMethod.Get, resourceId, apiVersion, operation, null, null, null, cancellationToken);

    public Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string resourceId,
        string apiVersion,
        string operation,
        string? body,
        EntityTagHeaderValue? ifMatch,
        CancellationToken cancellationToken) =>
        SendAsync(
            ArmHttpClients.DefaultName, method, resourceId, apiVersion, operation, body, ifMatch, null, cancellationToken);

    public Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string resourceId,
        string apiVersion,
        string operation,
        string? body,
        EntityTagHeaderValue? ifMatch,
        EntityTagHeaderValue? ifNoneMatch,
        CancellationToken cancellationToken) =>
        SendAsync(
            ArmHttpClients.DefaultName, method, resourceId, apiVersion, operation, body, ifMatch, ifNoneMatch, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(
        string clientName,
        HttpMethod method,
        string resourceId,
        string apiVersion,
        string operation,
        string? body,
        EntityTagHeaderValue? ifMatch,
        EntityTagHeaderValue? ifNoneMatch,
        CancellationToken cancellationToken)
    {
        if (!AzureResourceId.TryValidateArmResource(resourceId))
        {
            throw new InvalidOperationException("An ARM resource ID is invalid.");
        }

        var token = await accessTokenProvider.GetAccessTokenAsync(
            cloud.ArmTokenScope,
            cancellationToken);
        var uri = new Uri(
            cloud.ArmEndpoint,
            $"{resourceId.TrimStart('/')}?api-version={apiVersion}");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        if (ifMatch is not null)
        {
            request.Headers.IfMatch.Add(ifMatch);
        }

        if (ifNoneMatch is not null)
        {
            request.Headers.IfNoneMatch.Add(ifNoneMatch);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }

        var client = httpClientFactory.CreateClient(clientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (TimeoutRejectedException exception)
        {
            throw new HttpRequestException("The ARM preview request timed out.", exception);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = (int)response.StatusCode;
        TimeSpan? retryAfter;
        try
        {
            retryAfter = GetRetryAfter(response);
        }
        finally
        {
            response.Dispose();
        }

        throw new ArmRequestException(status, operation, retryAfter);
    }

    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("x-ms-retry-after-ms", out var retryAfterValues)
            && long.TryParse(
                retryAfterValues.FirstOrDefault(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var milliseconds)
            && milliseconds >= 0
            && milliseconds <= (long)TimeSpan.MaxValue.TotalMilliseconds)
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        var retryCondition = response.Headers.RetryAfter;
        if (retryCondition?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (retryCondition?.Date is { } retryDate)
        {
            var remaining = retryDate - DateTimeOffset.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        return null;
    }
}
