using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Azmcp.Server.Authentication;
using Azmcp.Server.Models;
using Azure.Core;

namespace Azmcp.Server.Services.Notifications;

public sealed class GraphMailSender(
    INotificationTokenCredentialProvider credentialProvider,
    IHttpClientFactory httpClientFactory,
    AzureCloudSettings cloud) : IGraphMailSender
{
    public async Task SendAsync(
        IsolationNotification notification,
        bool saveToSentItems,
        CancellationToken cancellationToken)
    {
        var credential = await credentialProvider.GetCredentialAsync(cancellationToken);
        var token = await credential.GetTokenAsync(
            new TokenRequestContext([cloud.GraphTokenScope]),
            cancellationToken);
        var sender = Uri.EscapeDataString(notification.SenderUserId);
        var requestUri = new Uri(
            cloud.GraphEndpoint,
            $"v1.0/users/{sender}/sendMail");
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = new StringContent(
            BuildBody(notification, saveToSentItems).ToJsonString(),
            Encoding.UTF8,
            "application/json");
        using var client = httpClientFactory.CreateClient("graph");
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            return;
        }

        await response.Content.CopyToAsync(Stream.Null, cancellationToken);
        throw new GraphMailRequestException((int)response.StatusCode);
    }

    private static JsonObject BuildBody(
        IsolationNotification notification,
        bool saveToSentItems)
    {
        var recipients = new JsonArray();
        foreach (var address in notification.RecipientAddresses)
        {
            recipients.Add(new JsonObject
            {
                ["emailAddress"] = new JsonObject
                {
                    ["address"] = address
                }
            });
        }

        return new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["subject"] = notification.Subject,
                ["body"] = new JsonObject
                {
                    ["contentType"] = "Text",
                    ["content"] = notification.Body
                },
                ["toRecipients"] = recipients
            },
            ["saveToSentItems"] = saveToSentItems
        };
    }
}
