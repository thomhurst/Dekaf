---
sidebar_position: 2
description: "SASL/PLAIN, SCRAM, delegation token, GSSAPI (Kerberos), and AWS_MSK_IAM authentication for Dekaf, including Confluent Cloud setup and securing credentials."
---

# SASL Authentication

SASL (Simple Authentication and Security Layer) provides username/password authentication for Kafka.

## SASL/PLAIN

Simple username/password authentication:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()  // Always use TLS with PLAIN to encrypt credentials
    .WithSaslPlain("username", "password")
    .BuildAsync();
```

:::warning
SASL/PLAIN sends credentials in clear text. Always combine with TLS encryption.
:::

## SASL/SCRAM

Challenge-response authentication that doesn't send passwords:

### SCRAM-SHA-256

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithSaslScramSha256("username", "password")
    .BuildAsync();
```

### SCRAM-SHA-512 (Recommended)

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithSaslScramSha512("username", "password")
    .BuildAsync();
```

### Server iteration limit

Dekaf rejects SCRAM challenges requesting more than **1,000,000 PBKDF2 iterations** before deriving the password key. This bounds server-requested authentication CPU work. Set a lower limit to match your broker credentials, or raise it deliberately for credentials configured above the default:

```csharp
var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithSaslScramSha256("username", "password")
    .WithSaslScramMaxIterations(8192)
    .BuildAsync();
```

`WithSaslScramMaxIterations` is available on producer, consumer, share consumer, admin, and shared `KafkaClient` builders. Configure it on the shared client when connections are shared. Options objects and dependency injection configuration use `SaslScramMaxIterations`. The value must be positive; it limits both SCRAM hashes and delegation-token authentication, without changing the broker's iteration count.

Malformed challenges, duplicate attributes, unsupported mandatory extensions, invalid encodings, and excessive iteration counts fail with `Dekaf.Errors.AuthenticationException`. Valid optional extensions are ignored, and server signatures use constant-time comparison. These checks follow the SCRAM message grammar and extension handling in [RFC 5802](https://datatracker.ietf.org/doc/html/rfc5802).

### Delegation tokens

A delegation token is a credential that a broker issues to an already authenticated client. You can hand it to other processes, such as short-lived workers, so that they do not need the main credentials. Tokens use SCRAM: the token ID is the username and the Base64-encoded HMAC is the password.

Create a token with the admin client:

```csharp
using Dekaf;

await using var admin = Kafka.CreateAdminClient()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithSaslScramSha512("username", "password")
    .Build();

var token = await admin.CreateDelegationTokenAsync(maxLifetime: TimeSpan.FromHours(24));

var tokenId = token.TokenId;
var tokenHmac = Convert.ToBase64String(token.Hmac);
```

Then authenticate with the token ID and HMAC:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .UseTls()
    .WithSaslScramSha512DelegationToken(tokenId, tokenHmac)
    .BuildAsync();
```

Use `WithSaslScramSha256DelegationToken` when the listener enables SCRAM-SHA-256 instead. Both methods are available on producer, consumer, share consumer, admin, and shared `KafkaClient` builders. Configure them on the shared client when connections are shared.

For [configuration binding](../configuration/producer-options.md#configuration-binding), set `SaslScramTokenAuth` to `true` with a SCRAM mechanism:

```json
{
  "UseTls": true,
  "SaslMechanism": "ScramSha512",
  "SaslUsername": "<token ID>",
  "SaslPassword": "<Base64-encoded HMAC>",
  "SaslScramTokenAuth": true
}
```

Keep the following in mind:

- Delegation tokens must be enabled on the brokers, and the listener must enable the SCRAM mechanism that you use.
- A new token can take a moment to reach every broker. Until then, authentication with it can fail.
- A token expires unless it is renewed, and it cannot be renewed past its maximum lifetime. Dekaf does not renew tokens for you. Call `RenewDelegationTokenAsync(token.Hmac)` on an admin client before `ExpiryTimestamp`. Renewal keeps the token ID and HMAC, so clients that use the token need no change.
- After the maximum lifetime, create a new token and build new clients with it.
- `ExpireDelegationTokenAsync(token.Hmac, TimeSpan.Zero)` revokes a token immediately.

## SASL/GSSAPI (Kerberos)

GSSAPI is implemented in the `net10.0` and `net11.0` core package assets using
`System.Net.Security.NegotiateAuthentication`. No optional authentication package
is needed. The `netstandard2.0` asset exposes configuration but throws
`PlatformNotSupportedException` when authentication starts.

| Client OS | Credential backend and requirements |
| --- | --- |
| Windows | SSPI and the Windows credential store or process service identity. Explicit `KeytabPath` throws `NotSupportedException` during configuration validation. |
| Linux | MIT/Heimdal Kerberos libraries (`libgssapi_krb5`) and credentials available through a ticket cache or configured client keytab. |
| macOS | Platform Heimdal Kerberos and available credentials. |

CI runs local MIT KDC round trips on Linux for clean .NET 10 and .NET 11 package
consumers. Windows/macOS backend support is established by the implementation;
those round trips do not validate a Windows domain or macOS deployment.
Initialize credentials before starting the process (for example, `kinit -kt ...`
with `KRB5_CONFIG` and `KRB5CCNAME`). Keytab selection is process-wide; different
keytabs in one process are rejected. `Principal` selects an identity, not a stored
password, and the platform must be able to obtain credentials for that identity.

For Kerberos authentication:

```csharp
using Dekaf;
using Dekaf.Security.Sasl;

var gssapiConfig = new GssapiConfig
{
    ServiceName = "kafka",
    Realm = "EXAMPLE.COM",
    KeytabPath = "/path/to/client.keytab",
    Principal = "client@EXAMPLE.COM"
};

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .WithGssapi(gssapiConfig)
    .BuildAsync();
```

## AWS_MSK_IAM (Amazon MSK IAM)

Use the native AWS_MSK_IAM mechanism for Amazon MSK clusters with IAM access control:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("b-1.example.c2.kafka.us-east-1.amazonaws.com:9098")
    .UseTls()
    .WithAwsMskIam()
    .BuildAsync();
```

Dekaf signs the SASL payload with SigV4 using the default AWS credential chain:
environment variables, web identity, shared AWS profiles, ECS credentials, then EC2 instance metadata.
Credentials that carry an expiration are refreshed five minutes before they expire; environment and shared-profile
credentials are re-read every five minutes, so rotated keys and session tokens apply without restarting the client.

If the source of the current credentials fails temporarily during a refresh (connection failure, timeout, HTTP 408, 429
or 5xx, or STS throttling or an unreachable identity provider), Dekaf does not switch to another source, because that
source can belong to a different IAM role. It keeps using the current credentials until they expire and tries to refresh
them again each time a connection authenticates. After they expire, authentication fails with an error that names the
source until it recovers. Only the first lookup continues with the next source after a temporary failure.

When a temporary failure leaves Dekaf without credentials, it throws an `AuthenticationException` with `IsRetriable` set to
`true`. Operations such as a group join or `InitTransactionsAsync` then retry with the limits that apply when a broker is
unreachable. If the retries run out, the exception or one of its inner exceptions is that `AuthenticationException`. It
names the source that failed and keeps the original error as its inner exception.

Missing credentials are not retried: authentication fails immediately with an `InvalidOperationException`. An EC2 instance
metadata service that has never answered counts as missing, because that is also how a computer outside AWS behaves.

Set `ProfileName` to sign in with one specific shared AWS profile. Credentials then come only from that profile, even when
environment variables or web identity are configured, and authentication fails if the profile is missing or has no access
key. The `AWS_PROFILE` environment variable does not change the order: it only selects which profile the default chain reads.

The AWS region is inferred from standard MSK broker hostnames; set it explicitly when using a custom DNS name:

```csharp
using Dekaf;
using Dekaf.Security.Sasl;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.internal.example.com:9098")
    .UseTls()
    .WithAwsMskIam(new AwsMskIamConfig
    {
        Region = "us-east-1",
        ProfileName = "msk-prod"
    })
    .BuildAsync();
```

For non-standard credential sources, provide a custom credentials provider without adding the AWS SDK to Dekaf:

```csharp
using Dekaf;
using Dekaf.Security.Sasl;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("b-1.example.c2.kafka.us-east-1.amazonaws.com:9098")
    .UseTls()
    .WithAwsMskIam(new AwsMskIamConfig
    {
        CredentialsProviderFunc = async ct =>
        {
            var credentials = await LoadCredentialsAsync(ct);
            return new AwsCredentials(
                credentials.AccessKeyId,
                credentials.SecretAccessKey,
                credentials.SessionToken,
                credentials.ExpiresAt);
        }
    })
    .BuildAsync();
```

## Consumer Configuration

Same methods work for consumers:

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("kafka.example.com:9092")
    .WithGroupId("my-group")
    .UseTls()
    .WithSaslScramSha512("username", "password")
    .SubscribeTo("my-topic")
    .BuildAsync();
```

### Share consumers

Some SASL methods have different names on the share consumer builder, for example `WithSaslScram512` instead of `WithSaslScramSha512`. See [Connecting a share consumer with TLS and SASL](../consumer/share-consumers.md#connecting-with-tls-and-sasl).

## Confluent Cloud Example

```csharp
using Dekaf;

var apiKey = Environment.GetEnvironmentVariable("CONFLUENT_API_KEY");
var apiSecret = Environment.GetEnvironmentVariable("CONFLUENT_API_SECRET");

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("pkc-xxxxx.us-east-1.aws.confluent.cloud:9092")
    .UseTls()
    .WithSaslPlain(apiKey, apiSecret)
    .BuildAsync();
```

## Securing Credentials

Never hardcode credentials:

```csharp
// ✅ Good - from environment
var environmentPassword = Environment.GetEnvironmentVariable("KAFKA_PASSWORD");

// ✅ Good - from configuration
var configuredPassword = configuration["Kafka:Password"];

// ✅ Good - from secret manager
var managedPassword = await secretManager.GetSecretAsync("kafka-password");

// ❌ Bad - hardcoded
var insecureProducer = Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithSaslPlain("user", "MySecretPassword123");
```

## Complete Example

```csharp
using Dekaf;

public class SecureKafkaClient
{
    private readonly IConfiguration _config;

    public async Task<IKafkaProducer<string, string>> CreateProducer()
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(_config["Kafka:BootstrapServers"])
            .UseTls()
            .WithSaslScramSha512(
                _config["Kafka:Username"],
                _config["Kafka:Password"]
            )
            .ForReliability()
            .BuildAsync();
    }
}
```
