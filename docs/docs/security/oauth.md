---
sidebar_position: 3
description: "OAUTHBEARER authentication with custom token providers, JWT-bearer and client assertion grants, Azure AD, AWS MSK IAM, and token refresh."
---

# OAuth / OAUTHBEARER

OAUTHBEARER authentication allows using OAuth 2.0 tokens for Kafka authentication.

## Using OAuth Configuration

```csharp
using Dekaf;

var oauthConfig = new OAuthBearerConfig
{
    TokenEndpointUrl = "https://auth.example.com/oauth2/token",
    ClientId = "my-kafka-client",
    ClientSecret = "client-secret",
    Scope = "kafka"
};

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearer(oauthConfig)
    .BuildAsync();
```

## Custom Token Provider

For more control, implement a custom token provider:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearer(async ct =>
    {
        var token = await GetTokenFromIdentityProviderAsync(ct);
        return new OAuthBearerToken
        {
            TokenValue = token.AccessToken,
            Expiration = token.ExpiresAt,
            PrincipalName = token.Subject
        };
    })
    .BuildAsync();
```

On a share consumer, pass the token provider to `WithOAuthBearerTokenProvider` instead. See [Connecting a share consumer with TLS and SASL](../consumer/share-consumers.md#connecting-with-tls-and-sasl).

## JWT-Bearer Grant

Use the JWT-bearer grant when your identity provider exchanges a signed assertion for
an access token:

```csharp
using System.Security.Cryptography;
using Dekaf;

var privateKey = RSA.Create();
privateKey.ImportFromPem(File.ReadAllText("client-key.pem"));

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearerJwtBearer(options =>
    {
        options.TokenEndpoint = "https://auth.example.com/oauth2/token";
        options.ClientId = "my-kafka-client";
        options.PrivateKey = privateKey;
        options.Audience = "kafka";
        options.Scopes = ["kafka:produce", "kafka:consume"];
        options.KeyId = "key-2026-07";
    })
    .BuildAsync();
```

Dekaf signs assertions with RSA or ECDSA keys, posts `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`
and `assertion=<jwt>` to the token endpoint, then caches the returned access token until it nears expiration.
Keep the `PrivateKey` object alive until every client configured with it has been disposed; token refreshes reuse
the same key object to sign new assertions.

`AdditionalClaims` supports AOT-safe JSON values: strings, numbers, booleans,
`null`, `DateTime`, `DateTimeOffset`, `Guid`, `JsonElement`, `JsonDocument`,
`byte[]`, nested `IReadOnlyDictionary<string, object?>`, and arrays/enumerables
of those values. Use `JsonElement` when you need to pass a custom object shape.

## Client Assertion Authentication (KIP-1258)

Use private-key JWT client authentication when the identity provider requires
`private_key_jwt` but the OAuth grant must remain `client_credentials`:

```csharp
using System.Security.Cryptography;
using Dekaf;

var privateKey = RSA.Create();
privateKey.ImportFromPem(File.ReadAllText("client-key.pem"));

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearerClientAssertion(options =>
    {
        options.TokenEndpoint = "https://auth.example.com/oauth2/token";
        options.ClientId = "my-kafka-client";
        options.PrivateKey = privateKey;
        options.Audience = "https://auth.example.com/oauth2/token";
        options.Scopes = ["kafka:produce", "kafka:consume"];
        options.KeyId = "key-2026-07";
    })
    .BuildAsync();
```

Dekaf posts `grant_type=client_credentials`, `client_assertion_type`, and a freshly
signed `client_assertion`. It does not send HTTP Basic credentials or fall back to a
client secret if assertion signing or token retrieval fails. The same builder method
is available for producers, consumers, share consumers, admin clients, and shared
`KafkaClient` instances.

## Azure AD Example

```csharp
using Dekaf;

var credential = new DefaultAzureCredential();

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearer(async ct =>
    {
        var token = await credential.GetTokenAsync(
            new TokenRequestContext(new[] { "https://eventhubs.azure.net/.default" }),
            ct
        );

        return new OAuthBearerToken
        {
            TokenValue = token.Token,
            Expiration = token.ExpiresOn,
            PrincipalName = "azure-ad"
        };
    })
    .BuildAsync();
```

## Azure IMDS Managed Identity

On Azure VMs and AKS nodes with managed identity, Dekaf can fetch OAUTHBEARER
tokens directly from the Azure Instance Metadata Service:

```csharp
using Dekaf;

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithOAuthBearerAzureImds(options =>
    {
        options.Resource = "api://kafka";
        // Optional: set for user-assigned managed identity.
        options.ClientId = "managed-identity-client-id";
    })
    .BuildAsync();
```

The built-in provider calls
`http://169.254.169.254/metadata/identity/oauth2/token` with
`Metadata: true`, `api-version=2018-02-01`, and the configured `resource`.
Omit `ClientId` for a system-assigned managed identity.

## AWS MSK IAM

For Amazon MSK IAM access control, prefer the native AWS_MSK_IAM mechanism:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("b-1.example.c2.kafka.us-east-1.amazonaws.com:9098")
    .UseTls()
    .WithAwsMskIam()
    .BuildAsync();
```

You can still use OAUTHBEARER for MSK clusters configured for that mechanism:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("broker.msk.us-east-1.amazonaws.com:9098")
    .UseTls()
    .WithOAuthBearer(async ct =>
    {
        // Use AWS SDK to generate IAM token
        var token = await GenerateMskIamTokenAsync(ct);
        return new OAuthBearerToken
        {
            TokenValue = token,
            Expiration = DateTimeOffset.UtcNow.AddMinutes(5),
            PrincipalName = "aws-msk"
        };
    })
    .BuildAsync();
```

## Token Refresh

Dekaf automatically refreshes tokens before they expire. The token provider is called whenever a new token is needed.

Each `OAuthBearerAuthenticator` serializes its token refreshes. Concurrent callers
wait for the active refresh, then reuse its cached token if it remains outside the
60-second refresh buffer. This also applies to a shared Schema Registry client
configured with a custom token provider. Separate authenticators do not share this
gate, so a provider shared across clients must support concurrent calls.

Cancelling a waiting caller stops only that caller's wait. The caller performing
the refresh passes its token to the provider. If that refresh fails or is cancelled,
the gate is released and another caller can retry; the failure is not cached.
Providers must honor cancellation to bound their active work. Tokens returned
inside the refresh buffer can trigger another refresh on the next call.

When a broker rejects a token from the built-in `OAuthBearerTokenProvider` (for
example, because the token was revoked or the broker's clock is ahead of the
client's), the provider drops it, and the next connection or re-authentication
fetches a new token instead of resending the rejected one. A token fetched less
than 10 seconds earlier is replaced once those 10 seconds have passed, so a broker
that rejects every token does not trigger a token request on each reconnect.
Custom token provider delegates decide their own caching.

```csharp
.WithOAuthBearer(async ct =>
{
    _logger.LogDebug("Refreshing OAuth token");

    var token = await _tokenService.GetTokenAsync(ct);

    _logger.LogDebug("Token refreshed");

    return token;
})
```

When Dekaf requests the token itself (`WithOAuthBearer(OAuthBearerConfig)`, the JWT-bearer
grant, client assertions, and Azure IMDS), it starts to refresh `TokenRefreshBufferSeconds`
before the token expires (60 seconds by default). If that refresh fails temporarily, Dekaf
keeps using the current token until it expires. Temporary failures are a failed connection,
no answer within 5 seconds, and HTTP 408, 429, or 5xx. For the next 10 seconds, or until the
token expires if that is sooner, Dekaf uses the current token without a new request. After that,
it tries to refresh again the next time a token is needed. A larger buffer gives the token
endpoint more time to recover.

The 5-second limit applies only while the current token can still be used. Without an unexpired
token, the request can take as long as the HTTP client and the connection timeout allow, and its
failure is reported. Other HTTP errors, such as 400 or 401, and cancellation are reported at once.
This fallback does not apply to a custom token provider.

### Token Endpoint Failures

With `WithOAuthBearer(OAuthBearerConfig)`, the JWT-bearer grant, client assertions, and
Azure IMDS, Dekaf requests the token itself and decides from the HTTP status whether to retry:

| Token endpoint result | Behavior |
| --- | --- |
| Connection refused or reset | Retried |
| HTTP 408, 429, or 5xx | Retried |
| Any other unsuccessful status, such as 400 `invalid_client` or 401 | Fails immediately with `AuthenticationException` |

If the current token has not expired, a retried failure does not reach the operation: Dekaf
keeps using that token, as described in [Token Refresh](#token-refresh).

Retries use the limits of the operation that needs the connection, the same limits that
apply when a broker is unreachable. `BuildAsync` retries for the metadata initialization
timeout, and a running consumer keeps retrying its fetches. If the retries run out, the
exception or one of its inner exceptions is an `AuthenticationException` that contains the
HTTP status, with `IsRetriable` set to `true`.

A running producer is different for records that it has already accepted: it retries every
token endpoint failure, including a 401, until the delivery timeout.

With a custom token provider, the exception type decides. An `AuthenticationException` is
handled like a 401, and an `IOException`, `TimeoutException`, or `SocketException` like a 503.

## Complete Example

```csharp
using Dekaf;

public class OAuthKafkaClientFactory
{
    private readonly ITokenService _tokenService;
    private readonly IConfiguration _config;

    public OAuthKafkaClientFactory(ITokenService tokenService, IConfiguration config)
    {
        _tokenService = tokenService;
        _config = config;
    }

    public async Task<IKafkaProducer<string, string>> CreateProducer()
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(_config["Kafka:BootstrapServers"])
            .UseTls()
            .WithOAuthBearer(GetTokenAsync)
            .BuildAsync();
    }

    private async ValueTask<OAuthBearerToken> GetTokenAsync(CancellationToken ct)
    {
        var token = await _tokenService.GetAccessTokenAsync(
            _config["OAuth:Scope"],
            ct
        );

        return new OAuthBearerToken
        {
            TokenValue = token.AccessToken,
            Expiration = token.ExpiresAt,
            PrincipalName = token.Subject
        };
    }
}
```
