using System.Collections.Concurrent;
using Dekaf.SchemaRegistry;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Integration;

[Timeout(120_000)]
[ClassDataSource<KafkaWithSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
[Category("Serialization")]
public sealed class SchemaRegistryOAuthConcurrencyIntegrationTests(KafkaWithSchemaRegistryContainer testInfra)
{
    [Test]
    public async Task ConcurrentRegistryRequests_ShareOneCustomTokenRefresh(CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<OAuthBearerToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        int providerCalls = 0;
        using var handler = new AuthorizationCaptureHandler(new SocketsHttpHandler());
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl,
            OAuthBearerTokenProvider = cancellationToken =>
            {
                Interlocked.Increment(ref providerCalls);
                return new ValueTask<OAuthBearerToken>(response.Task.WaitAsync(cancellationToken));
            }
        }, handler);
        var requests = new Task[16];
        for (int index = 0; index < requests.Length; index++)
        {
            requests[index] = client.GetAllSubjectsAsync(cancellationToken);
        }

        int callsBeforeCompletion = Volatile.Read(ref providerCalls);
        int sentBeforeCompletion = handler.Tokens.Count;
        response.SetResult(new OAuthBearerToken
        {
            TokenValue = "shared-custom-token",
            PrincipalName = "integration-test",
            Expiration = DateTimeOffset.UtcNow.AddHours(1)
        });
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

        await Assert.That(callsBeforeCompletion).IsEqualTo(1);
        await Assert.That(providerCalls).IsEqualTo(1);
        await Assert.That(sentBeforeCompletion).IsEqualTo(0);
        await Assert.That(handler.Tokens.Count).IsEqualTo(requests.Length);
        foreach (string? token in handler.Tokens)
        {
            await Assert.That(token).IsEqualTo("Bearer shared-custom-token");
        }
    }

    private sealed class AuthorizationCaptureHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        internal ConcurrentBag<string?> Tokens
        {
            get;
        } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Tokens.Add(request.Headers.Authorization?.ToString());
            return base.SendAsync(request, cancellationToken);
        }
    }
}
