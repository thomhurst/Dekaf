---
sidebar_position: 5
description: "Translate existing Confluent-style configuration to Dekaf, including Aspire setup, a settings compatibility matrix, and CoreWCF Kafka migration."
---

# Migrate Confluent configuration

:::tip Migrating application code?

Start with [Migrate from Confluent.Kafka](../migrating-from-confluent-kafka.md) for side-by-side
producer and consumer examples, offset-semantics differences, serializers, transactions, and a
rollout checklist.

:::

`Dekaf.Extensions.DependencyInjection` can translate existing Confluent-style `ProducerConfig`
and `ConsumerConfig` sections. This is a migration adapter: it accepts only settings that Dekaf
can represent exactly, then lets a fluent callback add or override native Dekaf settings.

```bash
dotnet add package Dekaf.Extensions.DependencyInjection
```

The package has **no runtime dependency on `Confluent.Kafka` or librdkafka**. Configuration is
read through `Microsoft.Extensions.Configuration` and translated directly to Dekaf builders.

## Aspire configuration

The [Aspire Kafka integration](https://aspire.dev/integrations/messaging/apache-kafka/apache-kafka-connect/)
uses these default sections:

```text
Aspire:Confluent:Kafka:Producer:Config
Aspire:Confluent:Kafka:Consumer:Config
```

Named clients use:

```text
Aspire:Confluent:Kafka:Producer:{name}:Config
Aspire:Confluent:Kafka:Consumer:{name}:Config
```

For example, this existing Aspire configuration needs no JSON rewrite:

```json
{
  "ConnectionStrings": {
    "kafka": "kafka:9092",
    "orders": "orders-kafka:9092"
  },
  "Aspire": {
    "Confluent": {
      "Kafka": {
        "Producer": {
          "Config": {
            "BootstrapServers": "json-default:9092",
            "ClientId": "default-producer",
            "Acks": "All",
            "MessageSendMaxRetries": 7
          },
          "orders": {
            "Config": {
              "BootstrapServers": "json-orders:9092",
              "ClientId": "orders-producer",
              "CompressionType": "Lz4"
            }
          }
        },
        "Consumer": {
          "Config": {
            "BootstrapServers": "json-default:9092",
            "ClientId": "default-consumer",
            "GroupId": "default-group",
            "AutoOffsetReset": "Latest",
            "FetchMinBytes": 4096
          },
          "orders": {
            "Config": {
              "BootstrapServers": "json-orders:9092",
              "ClientId": "orders-consumer",
              "GroupId": "orders-group",
              "AutoOffsetReset": "Earliest"
            }
          }
        }
      }
    }
  }
}
```

Pass each exact `Config` leaf to Dekaf. Use the Aspire resource name as the keyed DI service key:

```csharp
using Dekaf.Extensions.DependencyInjection;

var configuration = builder.Configuration;
var ordersProducerConfig = new ConfigurationBuilder()
    .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Producer:Config"))
    .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Producer:orders:Config"))
    .Build();
var ordersConsumerConfig = new ConfigurationBuilder()
    .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Consumer:Config"))
    .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Consumer:orders:Config"))
    .Build();

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducerFromConfluentConfig<string, string>(
        configuration.GetSection("Aspire:Confluent:Kafka:Producer:Config"),
        producer => producer.WithBootstrapServers(
            configuration.GetConnectionString("kafka")!));

    dekaf.AddConsumerFromConfluentConfig<string, string>(
        configuration.GetSection("Aspire:Confluent:Kafka:Consumer:Config"),
        consumer => consumer
            .WithBootstrapServers(configuration.GetConnectionString("kafka")!)
            .SubscribeTo("events"));

    dekaf.AddProducerFromConfluentConfig<string, string>(
        "orders",
        ordersProducerConfig,
        producer => producer.WithBootstrapServers(
            configuration.GetConnectionString("orders")!));

    dekaf.AddConsumerFromConfluentConfig<string, string>(
        "orders",
        ordersConsumerConfig,
        consumer => consumer
            .WithBootstrapServers(configuration.GetConnectionString("orders")!)
            .SubscribeTo("orders"));
});
```

Resolve named clients with `[FromKeyedServices("orders")]` or
`GetRequiredKeyedService<T>("orders")`.

### Precedence

Aspire's Confluent integration applies settings in this order:

1. Default `Config` section.
2. Named `Config` section, when a client name is used.
3. `ConnectionStrings:{name}` into the Aspire client settings.
4. The Aspire settings callback.
5. The resulting connection string as `Config.BootstrapServers`.

Dekaf does not merge Aspire's default and named sections automatically. For a named client,
compose default then named with `AddConfiguration`, as above. Later providers override earlier
ones. The Dekaf fluent callback runs after translation, so calling
`WithBootstrapServers(GetConnectionString(name))` makes the connection string override a
`BootstrapServers` value inside JSON, matching Aspire's final precedence.

Aspire settings outside `Config`, such as health-check or tracing switches, are integration-host
settings rather than Kafka client properties. Configure equivalent application behavior
separately when replacing the Aspire Confluent integration.

## Compatibility matrix

Property names and enum values are case-insensitive. Hyphens and underscores in enum values are
ignored. Numeric enum values use Confluent.Kafka's numbering (for example, `SaslMechanism=4` is
`OAuthBearer`). An unknown property, unsupported value, or value that cannot be represented exactly
throws during DI registration; it is never silently ignored. The one exception is
[`QueuedMinMessages`](#consumer-properties), which is accepted with a warning.

### Shared client properties

These properties are translated for both producers and consumers:

| Status | Confluent properties |
| --- | --- |
| Translated | `BootstrapServers`, `ClientDnsLookup`, `ClientId`, `ClientRack`, `ConnectionsMaxIdleMs`, `EnableMetricsPush`, `MetadataMaxAgeMs`, `MetadataRecoveryRebootstrapTriggerMs`, `MetadataRecoveryStrategy`, `ReconnectBackoffMs`, `ReconnectBackoffMaxMs`, `RetryBackoffMs`, `RetryBackoffMaxMs`, `SocketConnectionSetupTimeoutMs`, `SocketKeepaliveEnable`, `SocketNagleDisable=true`, `SocketReceiveBufferBytes`, `SocketSendBufferBytes` |
| Translated: TLS | `SecurityProtocol`, `EnableSslCertificateVerification`, `SslCaLocation`, `SslCertificateLocation`, `SslEndpointIdentificationAlgorithm`, `SslKeyLocation`, `SslKeyPassword`, `SslKeystoreLocation`, `SslKeystorePassword` |
| Translated: SASL | `SaslMechanism`, `SaslUsername`, `SaslPassword`, `SaslKerberosKeytab`, `SaslKerberosPrincipal`, `SaslKerberosServiceName`, `SaslOauthbearerClientId`, `SaslOauthbearerClientSecret`, `SaslOauthbearerGrantType`, `SaslOauthbearerMethod`, `SaslOauthbearerScope`, `SaslOauthbearerTokenEndpointUrl` |
| Rejected value | `SocketNagleDisable=false`; Dekaf always disables Nagle's algorithm |
| Native-only | Connection sharing, `ConnectionsPerBroker`, retry policies, interceptors, logging, and other Dekaf builder features |

TLS properties require `SecurityProtocol=Ssl` or `SaslSsl`. SASL properties require
`SecurityProtocol=SaslPlaintext` or `SaslSsl`. Unsupported security combinations fail at startup.

### Producer properties

| Status | Properties or behavior |
| --- | --- |
| Translated | `Acks`, `BatchNumMessages`, `BatchSize`, `CompressionLevel`, `CompressionType`, `EnableIdempotence`, `LingerMs`, `MaxInFlight`, `MessageMaxBytes`, `MessageSendMaxRetries`, `MessageTimeoutMs`, `Partitioner`, `QueueBufferingMaxKbytes`, `QueueBufferingMaxMessages`, `RequestTimeoutMs`, `SocketTimeoutMs`, `TopicMetadataPropagationMaxMs`, `TransactionTimeoutMs`, `TransactionalId` |
| Native-only | Key/value serializers, producer interceptors, retry policy, presets, custom codecs, explicit partitioner implementations, and connection-pool controls |
| Rejected property | Any producer property absent from the translated rows, including `EnableBackgroundPoll`, `DeliveryReportFields`, `EnableDeliveryReports`, `StatisticsIntervalMs`, and `Debug` |
| Rejected value | `MessageTimeoutMs=0` (infinite), a fractional `LingerMs`, or a `CompressionType`/`Partitioner` enum without an exact Dekaf mapping |

`BatchNumMessages` becomes `WithMaxRecordsPerBatch`. Confluent applies a default of 10,000 when the
property is omitted; Dekaf then has no record-count limit and batches only by `BatchSize`.

`QueueBufferingMaxMessages` becomes `WithMaxBufferedRecords`; 0 means no record-count limit, as in
librdkafka. Confluent applies a default of 100,000 when the property is omitted; Dekaf then has no
record-count limit and bounds the buffer only by bytes (`QueueBufferingMaxKbytes`).

`MessageSendMaxRetries` limits how many times a batch is resent after a retriable failure of a
request that reached the broker; `MessageTimeoutMs` still bounds the total time. A send that fails
before the request is written, such as while a broker is unreachable, does not use up a retry.
With `EnableIdempotence=true` it must be at least 1.

`RequestTimeoutMs` is sent to the broker as the ProduceRequest timeout, and `SocketTimeoutMs` sets
how long the producer waits for each response (`WithResponseTimeout`). Without `SocketTimeoutMs`,
the producer waits for `RequestTimeoutMs`, not librdkafka's 60-second `socket.timeout.ms` default.
`MessageTimeoutMs` must be at least that wait plus `LingerMs`. Consumer configurations still reject
`SocketTimeoutMs`.

`TopicMetadataPropagationMaxMs` limits how long a produce waits for a topic that brokers report as
missing. Confluent defaults to 30 seconds; when the configuration omits it, Dekaf waits for up to
`MaxBlockMs` (60 seconds by default). The produce then fails with `ErrorCode.UnknownTopicOrPartition`
instead of Confluent's `Local_UnknownTopic`.

Supported compression values are `None`, `Gzip`, `Snappy`, `Lz4`, and `Zstd`. Supported
partitioner values are `Random`, `Consistent`, `ConsistentRandom`, `Murmur2`, `Murmur2Random`,
`Fnv1a`, and `Fnv1aRandom`.

When the configuration omits `Partitioner`, the adapter uses `ConsistentRandom`, Confluent's
`consistent_random` default, instead of Dekaf's Murmur2 `Default` partitioner. A nonempty key
therefore lands on the same partition as it did with Confluent.Kafka (CRC32 of the key), so
per-key ordering and compacted state survive a migration or a rolling deployment that mixes both
clients. Empty and null keys go to a random partition, as in librdkafka. A partitioner set in the
fluent callback still wins.

Dekaf's Brotli codec is not a producer compression option. Standard Kafka brokers reject Brotli,
so the producer builder throws `NotSupportedException` from `Build()`, even when both clients
install `Dekaf.Compression.Brotli`. Use `BrotliCompressionCodec` directly only for client-side
data such as local or custom storage.

Compression configuration selects a codec but does not load its package or register it.
For LZ4, Zstd, or Snappy, install the matching package and call
`CompressionCodecRegistry.Default.AddLz4()`, `AddZstd()`, or `AddSnappy()` at startup,
before resolving clients. Register codecs in consumer applications too. See
[Compression](../compression.md) for complete examples and imports.

### Consumer properties

| Status | Properties or behavior |
| --- | --- |
| Translated | `AutoCommitIntervalMs`, `AutoOffsetReset`, `CheckCrcs`, `ConsumeResultFields`, `EnableAutoCommit`, `EnableAutoOffsetStore`, `EnablePartitionEof`, `FetchMaxBytes`, `FetchMinBytes`, `FetchWaitMaxMs`, `GroupId`, `GroupInstanceId`, `GroupProtocol`, `GroupProtocolType`, `GroupRemoteAssignor`, `IsolationLevel`, `MaxPartitionFetchBytes`, `MaxPollIntervalMs`, `PartitionAssignmentStrategy`, `QueuedMaxMessagesKbytes`, `QueuedMinMessages` |
| Native-only | Subscription/manual assignment, safer offset-store timing, `ByDuration` offset reset, prefetch pipeline depth, rebalance listeners, retry policies, interceptors, partitioned processing, and dead-letter queues |
| Rejected property | Any consumer property absent from the translated rows, including `FetchErrorBackoffMs`, `SessionTimeoutMs`, `HeartbeatIntervalMs`, `StatisticsIntervalMs`, and `Debug` |
| Rejected value | `GroupProtocol=Classic`, `GroupProtocolType` other than `consumer`, `PartitionAssignmentStrategy` other than `Range`, `GroupRemoteAssignor` other than `range` or `uniform`, or `ConsumeResultFields` other than `all` |

`EnableAutoCommit=false` or `AutoCommitIntervalMs=0` selects manual commits. To match
librdkafka delivery semantics, the adapter selects `OffsetStoreTiming.OnDelivery`. Configure
Dekaf natively instead when you want its safer processing-completion semantics.

`QueuedMinMessages` has a different meaning in Dekaf. In librdkafka it is a message count: fetching
for a partition stops once that many messages are queued for it. In Dekaf it only turns prefetching
off (`1`) or on (any higher value). A value other than `1` or the default `100000` is accepted, but
the consumer logs a warning when it is created, because the count has no effect. To limit prefetch
memory, set `QueuedMaxMessagesKbytes`, which applies to the whole consumer. To remove the warning,
delete `QueuedMinMessages` from the configuration or set it to `100000`.

`GroupProtocol=Classic` is rejected by design, not silently translated. See the
[Classic protocol support decision](../consumer/consumer-groups.md#classic-protocol-support-decision)
for the Kafka roadmap, migration alternatives, and reopen gates.

## CoreWCF Kafka migration

CoreWCF's [Kafka transport binding](https://corewcf.github.io/blog/2023/10/21/kafkabinding)
uses Confluent.Kafka underneath. Remove the CoreWCF Kafka package and Confluent runtime after all
Kafka endpoints have moved; the Dekaf adapter itself does not retain either dependency.

Suppose the old binding values are stored like this:

```json
{
  "CoreWCF": {
    "Kafka": {
      "Endpoint": "net.kafka://kafka:9092/orders",
      "ConsumerConfig": {
        "GroupId": "orders-service",
        "AutoOffsetReset": "Earliest",
        "IsolationLevel": "ReadCommitted"
      },
      "ProducerConfig": {
        "Acks": "All",
        "CompressionType": "Lz4"
      }
    }
  }
}
```

Bind the existing Confluent config leaves into Dekaf, while moving endpoint values to their
native Dekaf locations:

```csharp
using Dekaf.Extensions.DependencyInjection;

var kafka = builder.Configuration.GetSection("CoreWCF:Kafka");
var endpoint = new Uri(kafka["Endpoint"]!);
var bootstrapServers = endpoint.Authority;
var topic = endpoint.AbsolutePath.TrimStart('/');

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumerFromConfluentConfig<string, byte[]>(
        kafka.GetSection("ConsumerConfig"),
        consumer => consumer
            .WithBootstrapServers(bootstrapServers)
            .SubscribeTo(topic));

    dekaf.AddProducerFromConfluentConfig<string, byte[]>(
        kafka.GetSection("ProducerConfig"),
        producer => producer.WithBootstrapServers(bootstrapServers));
});
```

Publish with `producer.ProduceAsync(topic, key, value)`. Replace the CoreWCF service contract and
message encoder with application handlers plus Dekaf serializers/deserializers.

| CoreWCF Kafka binding value | Dekaf migration |
| --- | --- |
| `net.kafka://host:port/topic` authority | `WithBootstrapServers("host:port")` or an Aspire connection string |
| Endpoint path | Consumer `SubscribeTo(topic)`; producer topic passed to `ProduceAsync` |
| `GroupId`, `AutoOffsetReset`, `IsolationLevel` | Keep in `ConsumerConfig`; the consumer adapter translates them |
| Custom binding `ConsumerConfig`/`ProducerConfig` values | Pass the appropriate configuration leaf to the matching adapter, subject to the matrix above |
| TLS/SASL transport properties | Keep supported properties in each `Config` leaf or configure Dekaf security builders directly |
| `DeliverySemantics` | Choose Dekaf commit/store timing and processing API explicitly; this is not a Confluent config property |
| `ErrorHandlingStrategy` and dead-letter queue | Configure Dekaf hosted-service error handling and dead-letter queue explicitly |
| Message encoding and CoreWCF contract dispatch | Replace with Dekaf serializers/deserializers and application handlers |

Do not pass the whole CoreWCF or Aspire parent section to an adapter. Pass an exact producer or
consumer `Config` leaf, or a default-plus-named merge of those leaves. Outer integration and
transport settings need explicit mapping.
