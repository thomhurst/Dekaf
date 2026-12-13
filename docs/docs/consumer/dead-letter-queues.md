---
sidebar_position: 7
description: "Park repeatedly failing records in a companion topic instead of stalling the consumer, with tiered retry topics, failure counting, and custom routing."
---

# Dead Letter Queues and Retry Topics

When processing a record fails repeatedly, you have three choices: stop consuming, silently skip the record, or park it somewhere it can be inspected and replayed. The dead letter queue (DLQ) pattern is the third option: failed records are produced to a companion topic (`orders` → `orders.DLQ`) with headers describing where they came from and why they failed.

Dekaf ships DLQ and tiered retry-topic support in the [hosted consumer service](../hosted-services.md) (`KafkaConsumerService<TKey, TValue>`) and the [hosted share consumer service](../hosted-services.md#hosted-share-consumers) (`KafkaShareConsumerService<TKey, TValue>`). The examples below use the ordinary consumer service; [Hosted share consumers](#hosted-share-consumers) lists what differs for share groups. It is not part of the raw consumer API — routing decisions belong at the layer that owns the processing loop and offset commits.

## Enabling the DLQ

Through DI, pass a DLQ callback when registering the service. The DLQ producer inherits the consumer's bootstrap servers unless you override them:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumerService<OrderProcessorService, string, Order>(
        consumer => consumer
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("orders-service")
            .WithValueDeserializer(new JsonSerializer<Order>()),
        dlq => dlq
            .WithMaxFailures(3));
});
```

(The same `dlq` callback is available on `AddConsumer` if you register the consumer and hosted service separately — the options are then registered keyed by `typeof(IKafkaConsumer<TKey, TValue>)` or your service key, so resolve them with `[FromKeyedServices]` in your manually-registered service.)

Options are registered keyed per consumer registration — never as a plain singleton — so multiple DLQ-enabled consumers each get their own configuration and one consumer's settings can never leak into another service. If your service's constructor forgets the `DeadLetterOptions` parameter, `AddConsumerService` fails at service construction with a clear error rather than silently running without dead-lettering.

`AddConsumerService` hands the registered options to the service's `DeadLetterOptions` constructor parameter, which forwards them to the base constructor:

```csharp
public sealed class OrderProcessorService : KafkaConsumerService<string, Order>
{
    public OrderProcessorService(
        IKafkaConsumer<string, Order> consumer,
        ILogger<OrderProcessorService> logger,
        DeadLetterOptions deadLetterOptions)
        : base(consumer, logger, deadLetterOptions)
    {
    }

    protected override IEnumerable<string> Topics => ["orders"];

    protected override ValueTask ProcessAsync(
        ConsumeResult<string, Order> result,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
```

Without DI, construct `DeadLetterOptions` directly — the same properties the builder sets are all `init`-settable.

## Options

| Option | Builder method | Default | Meaning |
|---|---|---|---|
| `TopicSuffix` | `WithTopicSuffix` | `".DLQ"` | Appended to the source topic to form the DLQ topic name. |
| `MaxFailures` | `WithMaxFailures` | `1` | Processing failures required before dead-lettering. |
| `IncludeExceptionInHeaders` | `ExcludeExceptionFromHeaders` | `true` | Include exception message and type in DLQ headers. |
| `AwaitDelivery` | `AwaitDelivery` / `FireAndForget` | `true` | Await broker acknowledgment of the DLQ write before continuing. |
| `BootstrapServers` | `WithBootstrapServers` | consumer's servers | Cluster where the shared producer writes both DLQ and retry records. Retry subscriptions stay on the consumer’s cluster. |
| `ConfigureProducer` | `WithProducerConfig` | — | Customize the internal `byte[]` DLQ producer (acks, compression, TLS, ...). |
| `RetryTopics` | `WithRetryTopics` | disabled | Tiered retry topics tried before the DLQ (below). |

An empty `TopicSuffix` gives the DLQ topic the same name as the source topic. To use one, call `WithBootstrapServers` on the `dlq` builder with the servers of a **different cluster**. On the same cluster, each failed record is written back to the topic it came from and consumed again, in an endless loop. Dekaf does not check that the servers belong to another cluster. Using a separate cluster prevents this loop but does not enable automatic cross-cluster retries.

Without that `WithBootstrapServers` call, an empty or whitespace suffix throws `InvalidOperationException` when the consumer is registered or resolved. Servers set through `WithProducerConfig` do not count. A null suffix always throws `ArgumentNullException`. `DeadLetterOptions` that you construct directly are not checked.

## What a Dead-Lettered Message Looks Like

The DLQ copy carries the **original raw key and value bytes** — the service captures them from the fetch buffer on the first failure, so nothing is re-serialized. A record that [cannot be deserialized](#records-that-cannot-be-deserialized) keeps its original bytes too. The original headers are kept, and DLQ metadata is appended:

| Header | Content |
|---|---|
| `dlq.source.topic` | Original topic. |
| `dlq.source.partition` | Original partition. |
| `dlq.source.offset` | Original offset. |
| `dlq.failure.count` | Total processing failures across all hops. |
| `dlq.timestamp` | When the record was dead-lettered (ISO 8601, UTC). |
| `dlq.error.message` | Exception message (unless excluded). |
| `dlq.error.type` | Exception type name (unless excluded). |

The header keys are available as constants on `DeadLetterHeaders`, so a DLQ inspector or replayer never needs magic strings.

If you replay a dead-lettered record with its headers and it fails again, the headers in this table are replaced, so the new DLQ copy describes only the latest failure. Earlier `dlq.error.*` headers are removed even when exception details are excluded. All other headers keep their values and order.

## Records That Cannot Be Deserialized

A record whose key or value the deserializer rejects, for example invalid JSON, never reaches `ProcessAsync`. With a DLQ, the hosted consumer service moves it to the dead-letter topic and continues with the next record. Without a DLQ, the service stops at the record.

- The record is moved at the **first failure**. `MaxFailures`, the `IRetryPolicy`, and retry topics do not apply, because reading the same bytes again gives the same result.
- `OnErrorAsync` is called with a `RecordDeserializationException` and a `null` result. The exception has the topic, partition, offset, headers, and original bytes. `dlq.error.type` is `RecordDeserializationException`.
- The [delivery guarantee](#delivery-guarantee) is the same as for other records: the offset is committed only after the DLQ write succeeds. If the write fails, `OnDeadLetterRoutingFailedAsync` and `GetFailureDispositionAsync` are called as usual, and by default the record is read again after a backoff. In both hooks, the key and value of the record are the default values of their types.

Some deserialization failures are not caused by the record. When the deserializer reports a network error, a timeout, a Schema Registry error, a failure to get an OAuth token for Schema Registry, or a failed call to a key management service (KMS), the record is not moved, because an outage would otherwise move every valid record to the DLQ. The record stays uncommitted, and what happens next depends on the failure, with or without a DLQ:

- **Temporary:** the service logs a warning, waits, and reads the record again. It uses the [restart delay](../hosted-services.md#startup-and-polling-failures) for polling failures. Temporary failures are timeouts, connection errors, retriable Kafka errors, HTTP 408, 429, and 5xx responses, and the registry's own 500xx error codes.
- **Not temporary:** the service stops, for example when the registry answers 401 or 403, or when the OAuth token endpoint rejects the client or sends a response that is not a token.

This also applies to the KMS that unwraps the key of an [encrypted record](../serialization/schema-registry.md), with the AWS, Azure, Google Cloud, Alibaba Cloud, and Vault providers. Timeouts, connection errors, throttling, and 5xx responses are temporary. Rejected credentials, missing permissions, and a disabled or missing KMS key stop the service. So do configuration errors: no provider registered for the KMS type, an invalid key identifier, or incomplete credentials. An empty wrapped key, or one that the provider or the KMS rejects as invalid, moves the record. A custom `ISchemaRegistryKmsProvider` follows the rule for custom deserializers below.

A Schema Registry rule that needs something the application did not register also stops the service: a handler for the rule type, the action that `onSuccess` or `onFailure` names, or a `SchemaRegistryRuleExecutor` for migration rules. A missing `onFailure` action stops the service even when the rule rejected the record. Without an `onFailure` action, a rule that rejects the content of the record, such as a CEL condition that is false, moves the record.

Two kinds of Schema Registry error do move the record: the registry's own "not found" (404xx) and "unprocessable" (422xx) error codes, for example for a schema ID that does not exist. A plain HTTP 404 or 422, which a wrong URL or a proxy returns, does not. A custom deserializer gets the same behavior when it throws `HttpRequestException`, `SocketException`, `TimeoutException`, Dekaf's `AuthenticationException`, or a retriable `KafkaException`, directly or as an inner exception.

[Hosted share consumers](#hosted-share-consumers) handle such a record in the same way, except that they report a temporary failure through `OnErrorAsync`.

## Delivery Guarantee

By default (`AwaitDelivery = true`), the service awaits the broker's acknowledgment of the DLQ write before moving past the failed record. Combined with the consumer's [at-least-once commit staging](delivery-semantics.md), this means a failed record cannot be committed away before its dead-letter copy is durable — a crash mid-routing redelivers the original record rather than losing it. The same holds during shutdown: if stopping the service (or the drain timeout) cancels an in-flight DLQ or retry-topic write, the cancellation propagates, the record's offset is never committed, and it is redelivered on restart.

Call `FireAndForget()` (or set `AwaitDelivery = false`) to trade that guarantee for lower per-failure latency: DLQ writes become fire-and-forget, and a crash after the offset commits but before the DLQ write lands can lose the dead-letter copy. This is only worth considering when failures are frequent enough that the extra round-trip matters — for the typical case where dead-lettering is rare, keep the default.

If the DLQ produce itself fails (DLQ topic missing, cluster unreachable), the service invokes `OnDeadLetterRoutingFailedAsync`, which logs by default. If no other durable routing path succeeds, `GetFailureDispositionAsync` then applies its default `Redeliver` disposition: the source record stays uncommitted, and its partition is rewound and paused with backoff before the record is redelivered. Override the routing hook for metrics or alerts; override the disposition hook only if discarding the original record is intentional:

```csharp
public sealed class OrderProcessorService : KafkaConsumerService<string, Order>
{
    public OrderProcessorService(
        IKafkaConsumer<string, Order> consumer,
        ILogger<OrderProcessorService> logger)
        : base(consumer, logger) { }

    protected override IEnumerable<string> Topics => ["orders"];

    protected override ValueTask ProcessAsync(
        ConsumeResult<string, Order> result,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    protected override ValueTask OnDeadLetterRoutingFailedAsync(
        Exception exception, ConsumeResult<string, Order> result, CancellationToken cancellationToken)
    {
        _metrics.DlqRoutingFailures.Add(1);
        return ValueTask.CompletedTask;
    }
}
```

## Failure Counting

- **Without retry topics or a retry policy:** the record is retried in place until `MaxFailures` is reached, then dead-lettered. The default `MaxFailures = 1` dead-letters on the first failure.
- **With an `IRetryPolicy`:** the policy's in-place retries run first; when it is exhausted, the total attempt count is compared against `MaxFailures`. Keep `MaxFailures` ≤ the policy's maximum attempts if every exhausted message should reach the DLQ. Otherwise terminal disposition applies; the default `Redeliver` disposition keeps the service running, leaves the source record uncommitted, and redelivers it after rewinding and pausing its partition with backoff.
- **With retry topics:** each hop makes one local attempt (plus any retry-policy attempts), and the cumulative count travels with the record in headers.

## Tiered Retry Topics

For transient failures (a dependency briefly down), immediate in-place retries are often wasted. Retry topics give failed records escalating delays without ever blocking the main topic's partition.

To keep automatic retries on the source cluster, set `WithBootstrapServers` only on the consumer. The `dlq` builder inherits those servers and uses the nonempty default suffix `.DLQ` in this example.

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumerService<OrderProcessorService, string, Order>(
        consumer => consumer
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("orders-service"),
        dlq => dlq
            .WithRetryTopics(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5))
            .WithMaxFailures(4));
});
```

With this configuration a record that keeps failing flows `orders` → `orders-retry-5s` → `orders-retry-30s` → `orders-retry-5m` → `orders.DLQ`. How it works:

- Topic names come from `TopicSuffixFormat` (default `-retry-{0}`), where `{0}` is a compact delay label (`5s`, `30s`, `5m`, `1h`, `2d`). Override with `WithRetryTopicSuffixFormat`.
- The service **automatically subscribes to the retry topics** for each of its `Topics` on the source cluster.
- Each retry copy carries `retry.*` headers: original topic/partition/offset, cumulative failure count, tier delay, and a due timestamp.
- When a retry-topic record arrives before its due time, the service pauses that partition, waits out the remaining delay, then resumes and reprocesses. The main topic's partitions are never paused by this.
- When all tiers are exhausted, the record goes to the DLQ regardless of `MaxFailures`.

The same producer writes retry records and dead letters. If you point `dlq.WithBootstrapServers` at a second cluster, a write to `orders-retry-5s` there can succeed even though the service only reads `orders-retry-5s` on the source cluster. Creating the topic on both clusters is insufficient. The service can retry that record only if you replicate it back to the source cluster.

Retry-topic and DLQ writes use the same `AwaitDelivery` setting, and retry-topic produce failures invoke `OnRetryTopicRoutingFailedAsync`. If neither a retry-topic write nor a later DLQ write succeeds, terminal disposition defaults to `Redeliver`: the source record stays uncommitted and is redelivered with backoff while the service keeps running.

## Custom Routing Policy

The default policy dead-letters after `MaxFailures` and maps `orders` → `orders{TopicSuffix}`. Implement `IDeadLetterPolicy<TKey, TValue>` to route on exception type or send everything to one shared topic, and pass it as the `deadLetterPolicy` parameter of the `KafkaConsumerService` base constructor (alongside `DeadLetterOptions`, which still controls the producer and delivery settings). The service consults `ShouldDeadLetter` on every processing failure and `GetDeadLetterTopic` when routing:

```csharp
public sealed class InvalidOrderPolicy : IDeadLetterPolicy<string, Order>
{
    public bool ShouldDeadLetter(ConsumeResult<string, Order> result, Exception exception, int failureCount)
        => exception is OrderValidationException || failureCount >= 5; // thrown by ProcessAsync

    // Also chooses the topic for records that cannot be deserialized.
    public string GetDeadLetterTopic(string sourceTopic) => "poison-messages";
}
```

For a record that [cannot be deserialized](#records-that-cannot-be-deserialized), the policy chooses only the topic. `ShouldDeadLetter` is not called, so the policy cannot keep the record out of the DLQ or ask for more attempts, and a check for an exception of the deserializer, such as `JsonException`, has no effect on it.

```csharp
public sealed class OrderProcessorService : KafkaConsumerService<string, Order>
{
    public OrderProcessorService(
        IKafkaConsumer<string, Order> consumer,
        ILogger<OrderProcessorService> logger,
        DeadLetterOptions deadLetterOptions,
        IDeadLetterPolicy<string, Order> deadLetterPolicy)
        : base(consumer, logger, deadLetterOptions,
            retryPolicy: null, serviceOptions: null,
            deadLetterPolicy: deadLetterPolicy)
    {
    }

    protected override IEnumerable<string> Topics => ["orders"];

    protected override ValueTask ProcessAsync(
        ConsumeResult<string, Order> result,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
```

One thing the policy does *not* control: how many local attempts a record gets. That still comes from `MaxFailures` (or an `IRetryPolicy`), so for the `failureCount >= 5` branch above to ever be reached, the DLQ registration must allow five attempts.

If the local attempts run out before the policy returns `true`, and no retry topics are configured, the record is not dead-lettered. By default it stays uncommitted and is redelivered with backoff. Its failure count starts again at 1 on each redelivery, so a threshold above the number of local attempts is never reached, and later records in that partition wait for as long as the record keeps failing. To skip such a record instead, override `GetFailureDispositionAsync` to return `MessageFailureDisposition.Discard`; see [Failure Handling](../hosted-services.md#failure-handling).

Align `WithMaxFailures` with the policy's threshold:

```csharp
builder.Services.AddDekaf(dekaf =>
    dekaf.AddConsumerService<OrderProcessorService, string, Order>(
        configuration,
        configureDeadLetterQueue: dlq => dlq
            .WithMaxFailures(5))); // align local attempts with the policy's threshold
```

## Hosted share consumers

[Hosted share consumers](../hosted-services.md#hosted-share-consumers) route failed records to retry topics and a DLQ with the same options and headers. Pass the `dlq` callback to `AddShareConsumerService`. Two things differ from ordinary hosted consumers:

- `FireAndForget()` (`AwaitDelivery = false`) is rejected when the service starts. The source record is accepted only after the retry-topic or DLQ write is confirmed.
- A retry-topic record that arrives before its due time stays acquired while the service waits, which holds up that worker. No partition is paused, and other share workers can continue acquiring records.

A record whose key or value cannot be deserialized never reaches `ProcessAsync`. With a DLQ, the hosted share consumer writes its original key, value, and headers to the dead-letter topic with the `dlq.*` headers, accepts it after that write is confirmed, and continues with the next record. Without a DLQ, the service stops at the record.

- The record is moved at the first failure. `MaxFailures`, the `IRetryPolicy`, retry topics, and `ShouldDeadLetter` of a custom policy do not apply, because the same bytes fail again. The policy still chooses the topic.
- `OnErrorAsync` receives a `RecordDeserializationException` and a `null` result. If the DLQ write fails, `OnDeadLetterRoutingFailedAsync` and `GetFailureDispositionAsync` are called as usual, with a record whose key and value are the default values of their types.
- A failure that the record did not cause, such as a network error, a timeout, an unavailable Schema Registry or KMS, a rejected OAuth token request, or a Schema Registry rule handler that is not registered, does not move the record. With or without a DLQ, the service [polls again after a backoff](share-consumers.md#hosted-polling-retries) if the error is [temporary](#records-that-cannot-be-deserialized), and stops otherwise. Each attempt releases the record and increases its delivery count. In a long outage the record can reach the group's delivery limit (`share.delivery.count.limit`, default 5). The broker then stops delivering it, and writes it to the [broker's dead-letter topic](share-consumers.md#broker-dead-letter-queues-kip-1191) if the group has one.

## Topic Provisioning

Dekaf does not create DLQ or retry topics. Create them ahead of time (an `orders.DLQ` with the same partition count as `orders` preserves the ability to replay in order), or rely on broker auto-creation if your cluster allows it. Retention on DLQ topics is usually set much longer than the source topic — the whole point is that someone gets to look at these records later.

## Share groups and broker dead-letter queues

Everything above is client-side: the hosted consumer or
[hosted share consumer](../hosted-services.md#hosted-share-consumers) service decides when a record
has failed and produces it to the DLQ itself, with `dlq.*` headers.

Share groups on Kafka 4.4+ with `share.version=2` have a broker-side alternative
([KIP-1191](https://cwiki.apache.org/confluence/x/fApJFg)). The broker writes the record when a
share consumer rejects it or when it reaches the group's delivery limit. Configure it with
`ShareConsumerBuilder.WithDeadLetterQueue` and read the `__dlq.errors.*` headers with
`ShareGroupDeadLetterHeaders`. See [Broker dead-letter queues](share-consumers.md#broker-dead-letter-queues-kip-1191).

| | Client-side DLQ | Broker DLQ (share groups) |
| --- | --- | --- |
| Groups | Consumer groups and share groups, through [hosted consumers](../hosted-services.md) and [hosted share consumers](../hosted-services.md#hosted-share-consumers) | Share groups only |
| Broker | Any | Kafka 4.4+ with `share.version=2` |
| Who writes the record | Dekaf's DLQ producer | The broker |
| Trigger | `MaxFailures`, `IRetryPolicy`, or `IDeadLetterPolicy` | `AcknowledgeType.Reject`, or `share.delivery.count.limit` reached |
| Headers | `dlq.source.*`, `dlq.error.*`, plus the original headers | `__dlq.errors.*` only |
| Topic | Created by you | Created by you with `errors.deadletterqueue.group.enable=true`, or auto-created by the broker when enabled |
| Duplicates | At-least-once, see [Delivery Guarantee](#delivery-guarantee) | Occasional duplicates, because the write is not atomic with the share state |
