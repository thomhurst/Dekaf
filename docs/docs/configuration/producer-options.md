---
sidebar_position: 2
description: "Complete reference for every producer setting, covering connection, delivery guarantees, batching, compression, partitioning, transactions, and security."
---

# Producer Options

Complete reference for all producer configuration options.

These methods are available anywhere a `ProducerBuilder<TKey,TValue>` is used, including dependency injection registration:

```csharp
using Dekaf.Compression;
using Dekaf.Compression.Lz4;

// Install Dekaf.Compression.Lz4 and register it before configuring clients.
CompressionCodecRegistry.Default.AddLz4();

// Before: DI examples only showed the small common subset.
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092"));
});

// After: DI uses the full producer builder.
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092")
        .WithLinger(TimeSpan.FromMilliseconds(5))
        .WithBatchSize(64 * 1024)
        .WithBufferMemory(256 * 1024 * 1024)
        .WithSaslScramSha512("user", "password")
        .ForHighThroughput());
});
```

## Configuration Binding

`Dekaf.Extensions.DependencyInjection` can bind producer settings from an `IConfiguration` section. Keys use `ProducerOptions` property names:

```json
{
  "Kafka": {
    "Producers": {
      "Orders": {
        "BootstrapServers": "broker1:9092,broker2:9092",
        "ClientId": "orders-producer",
        "Acks": "All",
        "LingerMs": 5,
        "BatchSize": 65536,
        "CompressionType": "Lz4",
        "EnableIdempotence": true,
        "UseTls": true,
        "SaslMechanism": "ScramSha512",
        "SaslUsername": "user",
        "SaslPassword": "password"
      }
    }
  }
}
```

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, Order>(
        builder.Configuration.GetSection("Kafka:Producers:Orders"),
        producer => producer.WithValueSerializer(new JsonSerializer<Order>()));
});
```

Configuration is applied before the optional fluent callback, so fluent calls can override values from `appsettings.json`.

| Fluent API | Config key | Notes |
|------------|------------|-------|
| `WithBootstrapServers(...)` | `BootstrapServers` | Server list (prefer `params string[]` in code; comma-separated string and JSON arrays are also supported) |
| `WithClientId(...)` | `ClientId` | String |
| `WithClientDnsLookup(...)` | `ClientDnsLookup` | `UseAllDnsIps` or `ResolveCanonicalBootstrapServersOnly` |
| `WithBootstrapResolveTimeout(...)` | `BootstrapResolveTimeoutMs` | Milliseconds; default 120000 |
| `WithProxy(...)` | `Proxy` | Proxy URI string, such as `socks5h://proxy.example:1080`. See [SOCKS5 proxy](./proxy.md) |
| `WithAcks(...)` | `Acks` | `None`, `Leader`, `All` |
| `WithLinger(...)` | `LingerMs` | Milliseconds |
| `WithBatchSize(...)` | `BatchSize` | Bytes |
| `WithMaxRecordsPerBatch(...)` | `MaxRecordsPerBatch` | Records; omit for no record-count limit |
| `WithMaxRequestSize(...)` | `MaxRequestSize` | Bytes; Kafka `max.request.size`, default 1048576; checks each record's uncompressed size |
| `WithBufferMemory(...)` | `BufferMemory` | Bytes; omit to keep auto-tuning |
| `WithMaxBufferedRecords(...)` | `MaxBufferedRecords` | Records; omit for no record-count limit |
| `WithBufferMemoryAllocationStrategy(...)` | `BufferMemoryAllocationStrategy` | `Full` or `Incremental` |
| `WithMaxBlock(...)` | `MaxBlockMs` | Milliseconds |
| `WithTopicMetadataPropagationTimeout(...)` | `TopicMetadataPropagationTimeoutMs` | Milliseconds; `0` fails on the first missing-topic answer; omit to wait up to `MaxBlockMs` |
| `WithDeliveryLatencyTarget(...)` | `DeliveryLatencyTargetMs` | Milliseconds; `0` disables; default 10 |
| `WithDeliveryTimeout(...)` | `DeliveryTimeoutMs` | Milliseconds |
| `WithRequestTimeout(...)` | `RequestTimeoutMs` | Milliseconds; Kafka `request.timeout.ms` |
| `WithResponseTimeout(...)` | `ResponseTimeoutMs` | Milliseconds; librdkafka `socket.timeout.ms`; omit to use `RequestTimeoutMs` |
| `WithCloseTimeout(...)` | `CloseTimeoutMs` | Milliseconds; `0` waits without a limit; default 30000 |
| `WithIdempotence(...)` | `EnableIdempotence` | Boolean |
| `WithMaxInFlightRequestsPerConnection(...)` | `MaxInFlightRequestsPerConnection` | Integer; default 5 with idempotence (also the cap), 100 without |
| `WithRetries(...)` | `Retries` | Maximum resends of a batch after a retriable failure; default unlimited, bounded by `DeliveryTimeoutMs`. Must be at least 1 with idempotence |
| `WithRetryBackoff(...)` | `RetryBackoffMs` | Milliseconds; Kafka `retry.backoff.ms`, default 100 |
| `WithRetryBackoffMax(...)` | `RetryBackoffMaxMs` | Milliseconds; Kafka `retry.backoff.max.ms`, default 1000 |
| `WithRetryPolicy(...)` | Code only | Retries of failed `ProduceAsync` calls; default none. See [WithRetryPolicy](#withretrypolicy) |
| `WithReconnectBackoff(...)` | `ReconnectBackoffMs` | Milliseconds; Kafka `reconnect.backoff.ms`, default 50; `0` disables the delay |
| `WithReconnectBackoffMax(...)` | `ReconnectBackoffMaxMs` | Milliseconds; Kafka `reconnect.backoff.max.ms`, default 1000, or `ReconnectBackoffMs` when only that key is set |
| `WithConnectionsMaxIdle(...)` | `ConnectionsMaxIdleMs` | Milliseconds; `-1` disables |
| `WithConnectionTimeout(...)` | `ConnectionTimeout` | TimeSpan |
| `WithConnectionTimeoutMax(...)` | `ConnectionTimeoutMax` | TimeSpan; Kafka `socket.connection.setup.timeout.max.ms` |
| `WithTcpKeepAlive(...)` | `EnableTcpKeepAlive`, `TcpKeepAliveTime`, `TcpKeepAliveInterval`, `TcpKeepAliveRetryCount` | Socket keepalive |
| `WithConnectionsPerBroker(...)` | `ConnectionsPerBroker` | Integer |
| `WithAdaptiveConnections(...)` | `EnableAdaptiveConnections`, `MaxConnectionsPerBroker` | Set `EnableAdaptiveConnections` to `false` to disable |
| `WithTransactionalId(...)` | `TransactionalId` | String |
| `WithTransactionTimeout(...)` | `TransactionTimeoutMs` | Milliseconds |
| `UseCompression(...)` | `CompressionType` | `None`, `Gzip`, `Snappy`, `Lz4`, `Zstd` |
| `WithCompressionLevel(...)` | `CompressionLevel` | Codec-specific integer |
| `WithPartitioner(...)` | `Partitioner` | `Default`, `Sticky`, `RoundRobin` |
| `WithCustomPartitioner(...)` | Code only | Your own `IPartitioner`; default none. See [WithCustomPartitioner](#withcustompartitioner) |
| `WithAdaptivePartitioning(...)` | `EnableAdaptivePartitioning` | Boolean; Kafka `partitioner.adaptive.partitioning.enable` |
| `WithPartitionerAvailabilityTimeout(...)` | `PartitionerAvailabilityTimeoutMs` | Milliseconds; Kafka `partitioner.availability.timeout.ms` |
| `WithPartitionerIgnoreKeys(...)` | `IgnorePartitionerKeys` | Boolean; Kafka `partitioner.ignore.keys` |
| `WithClientRack(...)` | `ClientRack` | String; Kafka `client.rack` |
| `WithRackAwarePartitioning(...)` | `EnableRackAwarePartitioning` | Boolean; Kafka `partitioner.rack.aware` |
| `UseTls(...)` | `UseTls`, `TlsConfig` | `TlsConfig` can bind certificate path fields |
| `WithRemoteCertificateValidationCallback(...)` | Runtime callback | Custom TLS certificate validation |
| `WithSaslPlain(...)` / `WithSaslScramSha512(...)` | `SaslMechanism`, `SaslUsername`, `SaslPassword` | `SaslMechanism` values match the enum names |
| `WithSaslScramSha256DelegationToken(...)` / `WithSaslScramSha512DelegationToken(...)` | `SaslMechanism`, `SaslUsername`, `SaslPassword`, `SaslScramTokenAuth` | Set `SaslScramTokenAuth` to `true` (default `false`). See [Delegation tokens](../security/sasl.md#delegation-tokens) |
| `WithSaslScramMaxIterations(...)` | `SaslScramMaxIterations` | Integer; default 1000000. See [Server iteration limit](../security/sasl.md#server-iteration-limit) |
| `WithGssapi(...)` | `SaslMechanism`, `GssapiConfig` | Use `SaslMechanism: Gssapi` |
| `WithOAuthBearer(...)` | `SaslMechanism`, `OAuthBearerConfig` | Use `SaslMechanism: OAuthBearer` |
| `WithOAuthBearerJwtBearer(...)` | Runtime callback | Signs JWT assertions with RSA/ECDSA keys |
| `WithAwsMskIam(...)` | `SaslMechanism`, `AwsMskIamConfig` | Use `SaslMechanism: AwsMskIam`. See [AWS_MSK_IAM](../security/sasl.md#aws_msk_iam-amazon-msk-iam) |
| `WithSocketSendBufferBytes(...)` | `SocketSendBufferBytes` | Bytes |
| `WithSocketReceiveBufferBytes(...)` | `SocketReceiveBufferBytes` | Bytes |
| `WithMetadataMaxIdle(...)` | `MetadataMaxIdleMs` | How long a standalone producer retains metadata for an unused topic, in milliseconds. Minimum 1, default 300000 (5 minutes). Pending deliveries retain their routes. |
| `WithMetadataMaxAge(...)` | `MetadataMaxAgeMs` | How often the client refreshes cluster metadata, in milliseconds; Kafka `metadata.max.age.ms`. Minimum 1, default 900000 (15 minutes) |
| `WithMetadataRecoveryStrategy(...)` | `MetadataRecoveryStrategy` | `None` or `Rebootstrap` |
| `WithMetadataClusterCheck(...)` | `MetadataClusterCheckEnabled` | KIP-1242 identity check; default `true`, ignored with `None` recovery |
| `WithAllowAutoCreateTopics(...)` | `AllowAutoCreateTopics` | Boolean; Kafka `allow.auto.create.topics`, default `true` |
| `WithMetricsPush(...)` | `EnableMetricsPush` | Boolean; Kafka `enable.metrics.push` (KIP-714 telemetry), default `true` |
| `WithMetadataRecoveryRebootstrapTrigger(...)` | `MetadataRecoveryRebootstrapTriggerMs` | Milliseconds |

Serializers, custom partitioners, interceptors, and retry policies are objects, so configure those in the fluent callback.

## Connection Settings

### WithBootstrapServers

Kafka broker addresses for initial connection. Prefer the typed `params string[]` overload in code; the single-string overload remains a convenience for configuration-style comma-separated values.

```csharp
// Single server
.WithBootstrapServers("localhost:9092")

// Multiple servers (typed params)
.WithBootstrapServers("broker1:9092", "broker2:9092", "broker3:9092")

// Convenience for comma-separated configuration values
.WithBootstrapServers("broker1:9092,broker2:9092,broker3:9092")
```

### WithClientId

Identifier sent to brokers for logging and metrics:

```csharp
.WithClientId("order-service-producer")
```

## Delivery Settings

### WithAcks

Choose how many replicas must acknowledge a write. Each example starts with a default producer builder.

```csharp
// Wait for all in-sync replicas (default)
.WithAcks(Acks.All)
```

```csharp
// Wait for the partition leader only
.WithIdempotence(false)
.WithAcks(Acks.Leader)
```

```csharp
// Send without waiting for a broker acknowledgment
.WithIdempotence(false)
.WithAcks(Acks.None)
```

### WithIdempotence

Idempotence is enabled by default. The producer uses sequence numbers so the broker can discard duplicates when the producer retries a batch.

```csharp
.WithIdempotence(true)
```

With idempotence enabled, the builder promotes `Acks.Leader` to `Acks.All` and rejects `Acks.None`. Disabling idempotence allows retries to write duplicate records.

### WithMaxInFlightRequestsPerConnection

Maximum number of produce requests outstanding on one broker connection:

```csharp
.WithIdempotence(false)
.WithMaxInFlightRequestsPerConnection(1) // Keep partition order across retries
```

The default is 5 with idempotence enabled, which is also the cap, and 100 with idempotence disabled. See [In-Flight Requests and Ordering](../producer/basics.md#in-flight-requests-and-ordering). For producers created from a shared `KafkaClient`, set it on the client builder instead.

### WithRetries

Maximum number of times a batch is resent after a retriable failure of a request that reached the broker:

```csharp
.WithRetries(5)
```

By default the number of retries is unlimited and `WithDeliveryTimeout` bounds the total time. The delivery timeout still applies when you set a limit. With idempotence enabled, the value must be at least 1.

When the delivery timeout ends, the record fails with a `KafkaTimeoutException` whose `TimeoutKind` is `Delivery`. If the producer's last attempt to reach the partition's leader had no usable connection (the connection was refused, its setup failed or timed out, or it was reset or closed with the request on it), the exception's `InnerException` is that failure, for example a `SocketException`, and the message says there was no usable connection to the broker. When the broker was reached but did not acknowledge the record in time, including a request that timed out on a live connection, `InnerException` is `null`. The failure is tracked per broker, not per record: a response from that broker on another connection clears it, so treat `InnerException` as a diagnostic, not a guarantee about the record's own last attempt.

### WithRetryBackoff / WithRetryBackoffMax

Delay before the client retries a failed broker request, Kafka's `retry.backoff.ms` and `retry.backoff.max.ms`:

```csharp
.WithRetryBackoff(TimeSpan.FromMilliseconds(100)) // Default
.WithRetryBackoffMax(TimeSpan.FromSeconds(1))     // Default
```

The producer uses this delay when it sends a failed batch again and when it retries transaction requests. `WithDeliveryTimeout` and `WithRetries` limit how long and how often a batch is retried. The delay doubles after each consecutive failure, up to the maximum, and then varies by ±20% so that clients do not all retry at the same moment. If the maximum is lower than the initial delay, the initial delay applies to every retry. Setting either value to zero removes the delay.

### WithRetryPolicy

Retry a `ProduceAsync` call that fails with a retriable error after the producer's own retries have ended:

```csharp
.WithRetryPolicy(new ExponentialBackoffRetryPolicy
{
    BaseDelay = TimeSpan.FromMilliseconds(100),
    MaxDelay = TimeSpan.FromSeconds(30),
    MaxAttempts = 3
})
```

By default there is no policy, and the call fails. The policy is called only for a `KafkaException` with `IsRetriable` set to `true`, and it does not apply to `FireAsync`. Each retry produces the message as a new record, so it can write a duplicate if an earlier attempt did reach the broker, even with idempotence enabled.

[Hosted services](../hosted-services.md#fixed-retry-delays) describes the built-in policies and their limits.

### WithResponseTimeout

`WithRequestTimeout` sets two things: the `timeout_ms` the broker gets in every ProduceRequest,
which is how long it waits for `acks=all` replication, and how long the producer waits for the
response. `WithResponseTimeout` sets only the producer's wait, like librdkafka's `socket.timeout.ms`.
Use it to stop waiting on a broker that stopped answering, and retry, without asking the broker to
give up on replication sooner:

```csharp
var producer = Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithRequestTimeout(TimeSpan.FromSeconds(30))  // broker-side replication timeout
    .WithResponseTimeout(TimeSpan.FromSeconds(5))  // client-side wait for each response
    .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
    .Build();
```

The delivery timeout must be at least the response timeout plus the linger time. A producer created
from a shared `KafkaClient` uses the client's connections, which still close after the client's
request timeout; the response timeout bounds how long the producer itself waits for each produce
response.

### WithCloseTimeout

Time budget for disposing the producer:

```csharp
.WithCloseTimeout(TimeSpan.FromSeconds(30)) // Default
.WithCloseTimeout(TimeSpan.Zero)            // Wait without a limit
```

Disposal spends up to 40% of this time flushing pending messages, then cancels what is still in flight. The budget is a target, not a strict deadline: cleanup still runs when the budget is used up, so disposal can take longer. Call `FlushAsync` before disposing when delivery needs more time.

## Batching Settings

### WithLinger

Time to wait before sending a batch:

```csharp
.WithLinger(TimeSpan.FromMilliseconds(5))  // Same, using TimeSpan
```

Higher values = more batching, higher latency.

### WithBatchSize

Maximum batch size in bytes:

```csharp
.WithBatchSize(65536)  // 64KB batches
```

### WithMaxRecordsPerBatch

Maximum number of records in one batch, like librdkafka's `batch.num.messages`. By default there is no record-count limit, only the byte limit of `WithBatchSize`:

```csharp
.WithMaxRecordsPerBatch(200)
```

A batch is sent when it reaches this count or `BatchSize`, whichever comes first, without waiting for the linger time. With small records, use it to bound how many records one slow or failed batch delays or fails.

The builder accepts values of 1 or more. In `ProducerOptions` and in a configuration section, `MaxRecordsPerBatch` of 0 means no limit.

### WithMaxRequestSize

Maximum size of a produce request in bytes:

```csharp
.WithMaxRequestSize(8 * 1024 * 1024) // 8 MiB; default is 1 MiB
```

This also limits the size of a single record, measured before compression. A larger record fails with `MessageTooLarge`, even if it would compress to well below the broker's limits. Java's `max.request.size` behaves the same way.

The broker's `message.max.bytes` and the topic's `max.message.bytes` apply to the record batch after compression. Compression can bring a large record under those limits, but not under this one. To send larger records:

- Raise `WithMaxRequestSize` to at least the records' uncompressed size, including when you rely on compression to fit them on the broker.
- Raise the topic's `max.message.bytes` (or the broker's `message.max.bytes`) when the records, after compression, are still larger than it.

You do not have to raise `WithBatchSize`: a record larger than the batch size is sent in a batch of its own.

## Compression

### UseCompression / Specific Methods

Enable message compression:

```csharp
.UseLz4Compression()    // Fast, good ratio (recommended)
.UseZstdCompression()   // Best ratio, more CPU
.UseSnappyCompression() // Very fast, lower ratio
.UseGzipCompression()   // Compatible, slower

// Or specify directly
.UseCompression(CompressionType.Lz4)
```

Install the matching package and explicitly register optional codecs at startup with
`CompressionCodecRegistry.Default.AddLz4()`, `AddZstd()`, or `AddSnappy()` before building
the producer. Import the matching namespace, such as `Dekaf.Compression.Lz4`.
The builder methods above select the compression type. See
[Compression](../compression.md) for complete registration examples.

## Partitioning

### WithPartitioner

Control how messages are assigned to partitions:

```csharp
.WithPartitioner(PartitionerType.Default)     // Hash key or sticky null keys
.WithPartitioner(PartitionerType.Sticky)      // Stick null keys for batching
.WithPartitioner(PartitionerType.RoundRobin)  // Even distribution
.WithPartitioner(PartitionerType.ConsistentRandom) // librdkafka default
.WithPartitioner(PartitionerType.Fnv1ARandom)      // librdkafka/Sarama-compatible
```

The built-in default and sticky partitioners use KIP-794 behavior for sticky records: they stay on a partition until at least `BatchSize` bytes have been produced to it. Adaptive partitioning is enabled by default and weights new sticky choices away from partitions with queued batches. Set `.WithAdaptivePartitioning(false)` for uniform switching, `.WithPartitionerAvailabilityTimeout(...)` to exclude backed-up partitions after a timeout, or `.WithPartitionerIgnoreKeys()` to use sticky partitioning even when records have keys. KIP-1123 rack-aware partitioning is opt-in with `.WithClientRack("rack-a").WithRackAwarePartitioning()`. It prefers local partition leaders and falls back to all leaders when none are usable; uneven rack placement can therefore produce an uneven partition distribution.

Sticky records are records with a null key, or any key when `.WithPartitionerIgnoreKeys()` is set. Like librdkafka, the built-in default and sticky partitioners also treat an **empty (zero-length) key** as keyless, so those records are sticky and rack-steered instead of hashed. The Java client hashes every non-null key with murmur2, including an empty one; if you migrate from Java and rely on empty keys mapping to one fixed partition, use a non-empty key or `PartitionerType.Murmur2Random`, which hashes every non-null key, including an empty one, as Java does. When a sticky partitioner switches partitions, it chooses only partitions that currently have a leader, and uses all partitions only when none of them has one.

### WithCustomPartitioner

Choose partitions with your own `IPartitioner`:

```csharp
using Dekaf.Producer;

public sealed class FirstBytePartitioner : IPartitioner
{
    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        return keyIsNull || key.IsEmpty ? 0 : key[0] % partitionCount;
    }
}
```

```csharp
.WithCustomPartitioner(new FirstBytePartitioner())
```

The partitioner receives the serialized key and must return a value from 0 to `partitionCount - 1`. The key span is valid only during the call. Concurrent produce calls can call the same instance at the same time, so it must be thread-safe, and it runs for every message without an explicit partition, so keep it fast.

A custom partitioner takes precedence over `WithPartitioner`. The adaptive, availability timeout, ignore-keys and rack-aware settings apply only to the built-in default and sticky partitioners.

## Transactions

### WithTransactionalId

Enable transactional producer:

```csharp
.WithTransactionalId("my-service-tx-1")
```

Must be unique per producer instance.

### WithTwoPhaseCommit

Enable KIP-939 two-phase commit participation for transactional producers:

```csharp
.WithTransactionalId("my-service-tx-1")
.WithTwoPhaseCommit()
```

Requires broker support for `transaction.version` 3 and `InitProducerId` v6.

## Security

### UseTls

Enable TLS encryption:

```csharp
.UseTls()                    // Basic TLS
.UseTls(tlsConfig)           // Custom TLS config
.UseMutualTls(caCert, clientCert, clientKey)  // mTLS
```

### SASL Authentication

```csharp
.WithSaslPlain("username", "password")
.WithSaslScramSha256("username", "password")
.WithSaslScramSha512("username", "password")
.WithSaslScramSha256DelegationToken(tokenId, tokenHmac)
.WithSaslScramSha512DelegationToken(tokenId, tokenHmac)
.WithAwsMskIam()
.WithGssapi(gssapiConfig)
.WithOAuthBearer(oauthConfig)
.WithOAuthBearerJwtBearer(options =>
{
    options.TokenEndpoint = "https://auth.example.com/oauth2/token";
    options.ClientId = "my-kafka-client";
    options.PrivateKey = rsaOrEcdsaPrivateKey;
    options.Audience = "kafka";
    options.Scopes = ["kafka:produce"];
})
```

See [SASL Authentication](../security/sasl.md) for each mechanism, including [delegation tokens](../security/sasl.md#delegation-tokens), [Amazon MSK IAM](../security/sasl.md#aws_msk_iam-amazon-msk-iam) and the [SCRAM iteration limit](../security/sasl.md#server-iteration-limit) (`WithSaslScramMaxIterations`).

## Serialization

### WithKeySerializer / WithValueSerializer

Custom serializers:

```csharp
.WithKeySerializer(new JsonSerializer<OrderKey>())
.WithValueSerializer(new JsonSerializer<Order>())
```

## Networking

### WithConnectionsPerBroker

Number of TCP connections to each broker:

```csharp
.WithConnectionsPerBroker(3)  // 3 parallel connections per broker
```

Default: 1. Idempotent producers can use more than one connection: partition affinity keeps each partition on one connection, so sequence order is preserved. Transactional producers must use 1, because transaction coordinator requests need a single connection per broker; `Build()` throws when `WithTransactionalId` is combined with a value greater than 1.

### WithConnectionsMaxIdle

Maximum time an unused broker connection stays open before the client closes it:

```csharp
.WithConnectionsMaxIdle(TimeSpan.FromMinutes(9)) // Default: 540000ms
.WithConnectionsMaxIdle(Timeout.InfiniteTimeSpan) // Disable idle reaping
```

The default is 9 minutes, slightly below Kafka's broker-side `connections.max.idle.ms` default of 10 minutes. This lets Dekaf close unused connections first and avoid a request racing a broker idle close.

### WithConnectionTimeout

Maximum time allowed for socket connection setup, including TLS and SASL handshakes:

```csharp
.WithConnectionTimeout(TimeSpan.FromSeconds(10))
```

Set a larger maximum to enable KIP-601 adaptive setup deadlines. Consecutive failures grow the effective timeout exponentially with ±20% jitter, capped at the maximum. A successful setup resets it. Reconnect backoff remains a separate delay between attempts.

```csharp
.WithConnectionTimeout(TimeSpan.FromSeconds(10))
.WithConnectionTimeoutMax(TimeSpan.FromSeconds(127))
```

When only `WithConnectionTimeout` is set, the maximum follows the initial value, preserving fixed-timeout behavior. Failure progression follows the broker ID plus advertised `host:port`. DNS address rotation for that broker and endpoint retains it; a different broker ID or advertised endpoint starts fresh.

### WithReconnectBackoff / WithReconnectBackoffMax

Delay before the client connects again to a broker after a failed connection attempt, Kafka's `reconnect.backoff.ms` and `reconnect.backoff.max.ms`:

```csharp
.WithReconnectBackoff(TimeSpan.FromMilliseconds(50)) // Default
.WithReconnectBackoffMax(TimeSpan.FromSeconds(1))    // Default
```

The delay doubles after each consecutive failure to connect to the same broker, up to the maximum, and then varies by ±20%. A successful connection resets it. `TimeSpan.Zero` as the initial delay disables the delay.

If you set only `WithReconnectBackoff`, the maximum uses the same value, so the delay does not grow. Set both to keep exponential growth. Building the producer fails when the maximum is lower than the initial delay.

### WithMetadataMaxAge

How often the client refreshes its view of the cluster (brokers, topics and partition leaders) in the background, Kafka's `metadata.max.age.ms`:

```csharp
.WithMetadataMaxAge(TimeSpan.FromMinutes(15)) // Default
```

Routing errors, such as a moved partition leader, also trigger a refresh, so a shorter interval is mainly useful to discover new partitions sooner. The interval must be between 1 millisecond and about 49.7 days (about 24.8 days in the .NET Standard 2.0 build). The configuration key is `MetadataMaxAgeMs`, in milliseconds.

For producers created from a shared `KafkaClient`, set the metadata age, the retry backoff and the reconnect backoff on `KafkaClientBuilder` instead; the producer methods throw `InvalidOperationException`.

### WithTcpKeepAlive

Enable, disable, or tune TCP keepalive probes:

```csharp
.WithTcpKeepAlive(false) // Disable keepalive
.WithTcpKeepAlive(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30), retryCount: 3)
```

### WithRemoteCertificateValidationCallback

Attach a custom TLS certificate validation callback for pinning or private PKI.
Setting a callback enables TLS for the connection.

```csharp
.WithRemoteCertificateValidationCallback((sender, cert, chain, errors) =>
    errors == SslPolicyErrors.None)
```

### WithAdaptiveConnections

Configure adaptive connection scaling. When sustained buffer backpressure is detected, the producer automatically adds connections per broker to increase drain throughput:

```csharp
// Use defaults (max 3 connections per broker)
.WithAdaptiveConnections()

// Custom maximum
.WithAdaptiveConnections(maxConnections: 5)
```

Adaptive scaling is **enabled by default** for idempotent and acknowledged non-idempotent producers. Idempotent producers keep each partition on one connection (partition affinity), so sequence order is preserved as connections are added. Scaling is disabled for transactional producers, because transaction coordinator requests need a single connection per broker, and for `Acks.None`, because no broker acknowledgement marks a safe point to move partitions between connections.

The producer scales up only under sustained pressure, and only after a cooldown since the last scale change. Any one of these pressure signals is enough:
- **Send-loop pressure**: the send loop keeps reaching its in-flight request limit or leaving ready batches for the next pass
- **Blocked admissions**: produce calls keep waiting on the per-broker unacked-byte admission budget
- **Buffer pressure**: enough new buffer-full events while the buffer is mostly full

Connections also scale down. When buffer and in-flight utilization stay low for a sustained period, the producer drains and removes connections it added. Producers created through `Kafka.Connect(...)` share the client's connection pool, so they stop routing to those connections but leave them open for other clients. The thresholds are internal tuning values in `BrokerSender` and can change between releases.

### WithoutAdaptiveConnections

Disable adaptive scaling and use a fixed connection count:

```csharp
.WithoutAdaptiveConnections()
```

### WithBufferMemory

Maximum memory the producer uses for buffering unsent messages:

```csharp
.WithBufferMemory(256 * 1024 * 1024)  // 256MB
```

Default: auto-tuned from the [memory budget](./memory-budget.md) of the root client that created the producer, or from the process-wide budget if there is no root client. When the buffer is full, `ProduceAsync` and `FireAsync` wait for space for up to the `WithMaxBlock` duration. Increase if profiling shows significant time in backpressure waits; decrease in memory-constrained environments.

### WithMaxBufferedRecords

Maximum number of records the producer buffers, like librdkafka's `queue.buffering.max.messages`. By default there is no record-count limit, only the byte limit of `WithBufferMemory`:

```csharp
.WithMaxBufferedRecords(100_000)
```

A record counts from the moment it is appended until its batch is delivered or fails. When the limit is reached, `ProduceAsync` and `FireAsync` wait exactly as when `BufferMemory` is full: for up to the `WithMaxBlock` duration, and in order with other waiting produce calls. `ProduceAsync` with a cancellation token stops waiting when it is cancelled before the record is appended; `FireAsync` has no cancellation token. Use it to bound how many records are lost or resent if the process stops, independent of record size.

The builder accepts values of 1 or more. In `ProducerOptions` and in a configuration section, `MaxBufferedRecords` of 0 means no limit.

### WithBufferMemoryAllocationStrategy

Controls when each partition batch allocates its record storage:

```csharp
.WithBufferMemoryAllocationStrategy(BufferMemoryAllocationStrategy.Incremental)
```

`Full` (the default) reserves one contiguous arena when a batch starts. `Incremental` rents
pooled chunks as records arrive, which substantially reduces retained memory when a producer
has many active partitions whose batches are only partly filled. Records remain zero-copy:
compression reads the chunk sequence directly, and unencrypted single-batch sends use TCP
scatter/gather. `BufferMemory`, batch limits, oversized-record behavior, retries, idempotence,
and transactions have identical semantics under both strategies.

With `Full`, every batch arena is `BatchSize` plus 12.5% (about 1.1MB with the default 1MB
`BatchSize`), even when the batch holds one small record. Arenas are pinned and allocated without
zeroing, so container RSS metrics undercount them while the GC heap limit counts them in full.
Idle arenas are kept for reuse in a pool shared by every producer in the process. Each producer
allows the smaller of its `BufferMemory` and 10% of the memory available to the GC (75% of the
container memory limit by default), and the pool keeps no more than the largest allowance among
live producers. In small containers with low-volume topics, a smaller `WithBatchSize` or the
`Incremental` strategy keeps live batch memory proportional to the records buffered.

### WithDeliveryLatencyTarget

Soft target for per-broker queueing latency (append to broker acknowledgement):

```csharp
.WithDeliveryLatencyTarget(TimeSpan.FromMilliseconds(10)) // default
.WithDeliveryLatencyTarget(TimeSpan.Zero)                 // disable the bound
```

Default: 10ms. The target is end to end, so the configured `WithLinger` delay counts against it: the controller governs the remainder (target minus linger, never below half the target) as controllable queueing latency. With the default 10ms target and a 5ms linger, standing per-broker queueing is steered toward 5ms. Before a broker's first successful acknowledgement, the producer admits one configured batch per current connection. This prevents an unsampled startup burst from filling the full pipeline. The adaptive controller then starts from a wider request window and probes up and down for the smallest whole-request window that preserves acknowledged goodput without increasing controllable queueing delay. `Acks.None` keeps the normal controller window because no acknowledgement can end the startup phase. When a broker reaches its budget, produce calls block exactly like `BufferMemory` exhaustion (subject to `WithMaxBlock` and cancellation). Raise the target if you prefer deeper buffering over latency; set `TimeSpan.Zero` to disable the bound.

### WithTopicMetadataPropagationTimeout

Limit how long a produce call waits for a topic that brokers report as missing:

```csharp
.WithTopicMetadataPropagationTimeout(TimeSpan.FromSeconds(5))
```

Default: wait for up to the `WithMaxBlock` duration. The call then fails with `ErrorCode.UnknownTopicOrPartition`: `ProduceAsync` throws a `ProduceException` and `FireAsync` a `KafkaTimeoutException`. An unreachable cluster never reports that error code, so you can branch on it, for example to create the topic with the admin client and produce again.

Only time during which brokers report the topic missing counts. Buffer backpressure and an unreachable cluster are still bounded by `WithMaxBlock` alone, which also caps this wait. If a metadata request is unanswered when the time ends, the call waits for its outcome, so that an outage is not reported as a missing topic. If `WithMaxBlock` expires first, a request that has been unanswered for a second or more counts as an outage. `TimeSpan.Zero` fails on the first missing-topic answer. If the broker creates topics automatically, allow enough time for it to do so.

### WithSocketSendBufferBytes / WithSocketReceiveBufferBytes

TCP socket buffer sizes:

```csharp
.WithSocketSendBufferBytes(1_048_576)    // 1MB send buffer
.WithSocketReceiveBufferBytes(1_048_576) // 1MB receive buffer
```

## Observability

### WithLoggerFactory

Enable logging:

```csharp
.WithLoggerFactory(loggerFactory)
```

## All Options Reference

| Method | Default | Description |
|--------|---------|-------------|
| `WithBootstrapServers` | (required) | Broker addresses |
| `WithClientId` | "dekaf-producer" | Client identifier |
| `WithClientDnsLookup` | UseAllDnsIps | DNS lookup mode |
| `WithBootstrapResolveTimeout` | 120000ms | Initial bootstrap DNS retry deadline |
| `WithProxy` | null (connect directly) | [SOCKS5 proxy](./proxy.md) for broker connections |
| `WithAcks` | All | Acknowledgment mode |
| `WithLinger` | 0ms | Batch wait time |
| `WithBatchSize` | 1048576 | Max batch size in bytes |
| `WithMaxRecordsPerBatch` | no limit | Max records in one batch |
| `WithMaxRequestSize` | 1048576 | Max produce request size in bytes; also limits a single record's uncompressed size |
| `WithIdempotence` | true | Prevent duplicates |
| `WithMaxInFlightRequestsPerConnection` | 5 (100 without idempotence) | Max outstanding requests per connection |
| `WithRetries` | unlimited | Max resends of a batch, within the delivery timeout |
| `WithRetryBackoff` | 100ms | Initial delay before retrying a failed broker request |
| `WithRetryBackoffMax` | 1000ms | Maximum delay before retrying a failed broker request |
| `WithReconnectBackoff` | 50ms | Initial delay before reconnecting to a broker |
| `WithReconnectBackoffMax` | 1000ms (same as `WithReconnectBackoff` when only that is set) | Maximum delay before reconnecting to a broker |
| `WithMetadataMaxAge` | 15 minutes | Interval between background metadata refreshes |
| `WithRetryPolicy` | null | Application-level retries of failed `ProduceAsync` calls |
| `WithTransactionalId` | null | Transaction ID |
| `WithTransactionTimeout` | 60000ms | Transaction timeout |
| `WithInlineTransactionCompletions` | true | Run code after a transactional `ProduceAsync` on the sender thread; see [Transactions](../producer/transactions.md#setting-up-a-transactional-producer) |
| `UseCompression` | None | Compression codec |
| `WithCompressionLevel` | null | Codec-specific compression level |
| `WithPartitioner` | Default | Partition strategy |
| `WithCustomPartitioner` | null | Your own `IPartitioner`; takes precedence over `WithPartitioner` |
| `WithAdaptivePartitioning` | true | Adapt sticky partition choices to queued broker load |
| `WithPartitionerAvailabilityTimeout` | 0ms | Exclude backed-up partitions after timeout; 0 disables |
| `WithPartitionerIgnoreKeys` | false | Ignore keys for built-in sticky partitioning |
| `WithClientRack` | null | Producer rack for rack-aware partitioning |
| `WithRackAwarePartitioning` | false | Prefer partition leaders in the producer rack |
| `WithConnectionsPerBroker` | 1 | TCP connections per broker |
| `WithConnectionsMaxIdle` | 540000ms | Close unused broker connections; `Timeout.InfiniteTimeSpan` disables |
| `WithConnectionTimeout` | 30000ms | Socket connection setup timeout |
| `WithConnectionTimeoutMax` | Same as initial | Maximum adaptive connection setup timeout |
| `WithTcpKeepAlive` | enabled | TCP keepalive; 2m idle, 30s interval, 3 retries |
| `WithAdaptiveConnections` | enabled (max 3, or `ConnectionsPerBroker` when higher) | Auto-scale connections under load |
| `WithoutAdaptiveConnections` | - | Disable adaptive scaling |
| `WithBufferMemory` | auto-tuned | Max buffer for unsent messages; see [Memory Budget](./memory-budget.md) |
| `WithMaxBufferedRecords` | no limit | Max records buffered until delivered or failed |
| `WithBufferMemoryAllocationStrategy` | Full | Full arena or pooled incremental chunks |
| `WithDeliveryLatencyTarget` | 10ms | Per-broker delivery latency target (append to ack, linger counts against it); `TimeSpan.Zero` disables |
| `WithMaxBlock` | 60000ms | Max time produce calls wait for metadata or buffer space |
| `WithTopicMetadataPropagationTimeout` | Same as `WithMaxBlock` | Max time produce calls wait for a topic that brokers report as missing, before failing with `ErrorCode.UnknownTopicOrPartition` |
| `WithDeliveryTimeout` | 120000ms | Max time for delivery success or failure |
| `WithRequestTimeout` | 15000ms (the client's request timeout for a producer created from a shared `KafkaClient`) | Sent to the broker as each ProduceRequest's replication timeout (`timeout_ms`); also the client's response timeout unless `WithResponseTimeout` is set |
| `WithResponseTimeout` | Same as `WithRequestTimeout` | How long the producer waits for a broker response before it closes the connection and retries the batch, until the delivery timeout or the retry limit. `WithDeliveryTimeout` must be at least this plus the linger time |
| `WithCloseTimeout` | 30000ms | Time budget for disposal, not a strict deadline; `TimeSpan.Zero` waits without a limit |
| `WithSocketSendBufferBytes` | OS default | TCP send buffer size |
| `WithSocketReceiveBufferBytes` | OS default | TCP receive buffer size |
| `UseTls` | false | Enable TLS |
| `WithRemoteCertificateValidationCallback` | null | Custom TLS certificate validation |
| `WithSaslScramSha256DelegationToken`, `WithSaslScramSha512DelegationToken` | not used | Authenticate with a [delegation token](../security/sasl.md#delegation-tokens) |
| `WithSaslScramMaxIterations` | 1000000 | [Maximum SCRAM iterations](../security/sasl.md#server-iteration-limit) that a broker can request |
| `WithAwsMskIam` | not used | [Amazon MSK IAM authentication](../security/sasl.md#aws_msk_iam-amazon-msk-iam) |
| `WithOAuthBearerClientAssertion` | not used | OAuth with a [signed client assertion](../security/oauth.md#client-assertion-authentication-kip-1258) |
| `WithOAuthBearerAzureImds` | not used | OAuth with an [Azure managed identity](../security/oauth.md#azure-imds-managed-identity) |
| `AddInterceptor` | (none) | Add an [interceptor](../dependency-injection.md#per-instance-interceptors); interceptors run in the order they are added |
| `RegisterMetricForSubscription`, `UnregisterMetricFromSubscription` | (none) | [Application metrics](../performance.md#broker-telemetry-application-metrics) that the client pushes to the brokers |
| `WithKeySerializer` | inferred | Key serializer |
| `WithValueSerializer` | inferred | Value serializer |
