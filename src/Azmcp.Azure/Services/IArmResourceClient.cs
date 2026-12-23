using System.Net.Http.Headers;

namespace Azmcp.Server.Services;

public interface IArmResourceClient
{
    Task<HttpResponseMessage> ReadAsync(
        string resourceId,
        string apiVersion,
        string operation,
        bool isPreview,
        CancellationToken cancellationToken);

    Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string resourceId,
        string apiVersion,
        string operation,
        string? body,
        EntityTagHeaderValue? ifMatch,
        CancellationToken cancellationToken);
}
