using Azure.Core;

namespace Azmcp.Server.Tests;

internal sealed class TestTokenCredential(Action<TokenRequestContext>? onRequest = null) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        onRequest?.Invoke(requestContext);
        return new("fake-test-token", DateTimeOffset.UtcNow.AddHours(1));
    }

    public override ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}
