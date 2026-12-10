---
sidebar_position: 8
description: "Queue-style consumption with share groups (KIP-932): record-level acknowledgement, Accept/Release/Reject, implicit vs explicit modes, and acquisition lock renewal."
---

# Share Consumers (KIP-932)

Share consumers implement [KIP-932 "Queues for Kafka"](https://cwiki.apache.org/confluence/display/KAFKA/KIP-932%3A+Queues+for+Kafka). Instead of assigning each partition to exactly one group member, a **share group** lets every member consume from any partition, with the broker handing out records under short-lived acquisition locks. Each record is acknowledged individually — accepted, released for redelivery, or rejected — giving you traditional message-queue semantics on top of Kafka topics.

## Consumer or Share Consumer?

The two models differ in who owns partitions and how progress is tracked:

| | Consumer group | Share group |
|---|---|---|
| Partition ownership | Each partition assigned to exactly one member | None — any member fetches from any partition |
| Max parallelism | Partition count (extra consumers idle) | Unlimited — scale consumers past partition count |
| Ordering | Guaranteed within a partition | Not guaranteed; records from one partition process concurrently |
| Progress tracking | Committed offset per partition | Per-record acknowledgement (Accept / Release / Reject) |
| Failure handling | Coarse: reprocess from committed offset; one poison message blocks the partition behind it | Per-record: release or reject one record, the rest keep flowing |
| Position control | Seek, pause, offset reset, replay history | None — the broker manages the delivery window |
| Delivery counting | Not tracked | `DeliveryCount` per record, enabling max-attempts logic |
| Broker requirement | Kafka 4.0+ | Kafka 4.2+ with `group.share.enable=true` |

**Pick a [regular consumer group](./consumer-groups)** when you need per-partition ordering, offset-based replay, or stream-processing semantics — event sourcing, changelog consumption, windowed aggregation.

**Pick a share consumer** when you want work-queue semantics — more workers than partitions, per-message retry without blocking neighbors, or you are replacing a queue system (RabbitMQ, SQS, Azure Service Bus) with Kafka.

If you are unsure, start with a regular consumer group: it is the standard Kafka model, has no broker feature flag, and supports the full offset toolbox. Reach for share groups when partition-count ceilings or head-of-line blocking become the actual problem.

## Requirements

Share groups require **Kafka 4.2+** with share groups enabled on the broker:

```properties
group.share.enable=true
```

## Creating a Share Consumer

Use the fluent builder:

```csharp
using Dekaf;

await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("order-workers")   // Share group ID (required)
    .SubscribeTo("orders")
    .BuildAsync();
```

Or from a root `KafkaClient` when multiple clients share connections:

```csharp
await using var kafka = Kafka.Connect("localhost:9092");

await using var consumer = await kafka.CreateShareConsumer<string, string>("order-workers")
    .SubscribeTo("orders")
    .BuildAsync();
```

Share groups do not support manual partition assignment — `Subscribe` is the only way to receive records. The share group coordinator decides which partitions each member fetches from; the current set is exposed via `consumer.Assignment`.

## Starting offsets

Kafka stores `share.auto.offset.reset` on the **group**, with `latest` as its default.
A new share group can therefore skip records produced before its delivery window is initialized.
For queue workloads that must include retained records, configure the policy before joining:

```csharp
using Dekaf.Consumer;

await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("order-workers")
    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
    .SubscribeTo("orders")
    .BuildAsync();
```

`WithAutoOffsetReset(AutoOffsetReset.Latest)` explicitly selects latest.
`WithAutoOffsetResetByDuration(TimeSpan.FromHours(1))` selects a non-negative lookback.
`AutoOffsetReset.None` is not supported for share groups. There is no separate client
policy for new partitions.

The consumer applies an explicit policy through `IncrementalAlterConfigs` during
`InitializeAsync` (also called by `BuildAsync`), before it can join or fetch. This requires
`ALTER_CONFIGS` permission on the group. Configuration failures fail initialization;
the consumer never silently joins with a different policy. The authenticated connection
pool is reused, including when the consumer belongs to a `KafkaClient`.

Omitting both methods leaves the existing group configuration untouched. The equivalent
`ShareConsumerOptions` properties are nullable `AutoOffsetReset` and
`AutoOffsetResetDuration`, and work with dependency injection and configuration binding.
Use the same policy for all members: these settings affect the entire group. They initialize
new delivery windows; they do not rewind existing offsets or replay accepted records.
For an existing group, use the [share-group offset admin APIs](../admin/detailed-share-group-offsets).

See Kafka's [group configuration reference](https://kafka.apache.org/42/configuration/group-configs/#share.auto.offset.reset)
for the broker semantics.

## Broker dead-letter queues (KIP-1191)

Kafka 4.4 can dead-letter share-group records on the broker
([KIP-1191](https://cwiki.apache.org/confluence/x/fApJFg)). The broker writes a record to the
group's dead-letter topic when a consumer acknowledges it with `AcknowledgeType.Reject`, or
when it reaches the group's delivery limit (`share.delivery.count.limit`, default 5). The
client sends no extra requests, so this works the same in every acknowledgement mode.

Create the dead-letter topic with `errors.deadletterqueue.group.enable=true`, then point the
group at it:

```csharp
using Dekaf.Admin;

await using var admin = Kafka.CreateAdminClient().WithBootstrapServers("localhost:9092").Build();
await admin.CreateTopicsAsync(
[
    new NewTopic
    {
        Name = "dlq.order-workers",
        Configs = new Dictionary<string, string> { ["errors.deadletterqueue.group.enable"] = "true" }
    }
]);

await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("order-workers")
    .WithDeadLetterQueue("dlq.order-workers", copyRecord: true)
    .SubscribeTo("orders")
    .BuildAsync();
```

`WithDeadLetterQueue` sets the group configs `errors.deadletterqueue.topic.name` and
`errors.deadletterqueue.copy.record.enable` during initialization, in the same
`IncrementalAlterConfigs` request as the [starting-offset policy](#starting-offsets). It has the
same rules: it needs `ALTER_CONFIGS` on the group, it affects every member, and a failure fails
initialization. Omit it to leave the group configuration untouched. The equivalent
`ShareConsumerOptions` properties are `DeadLetterQueueTopic` and `DeadLetterQueueCopyRecord`.
Each is nullable, and null leaves that setting unchanged.

The topic name must be a valid topic name that does not start with `__`. The broker also has
dynamic configs `errors.deadletterqueue.auto.create.topics.enable` (default `false`) and
`errors.deadletterqueue.topic.name.prefix` (default `dlq.`), which govern topics the broker
creates for you. Name the topic with the prefix if you rely on auto-creation.

### Dead-letter records

Each dead-letter record carries these context headers. Numeric values are UTF-8 decimal strings.

| Header | Value |
| --- | --- |
| `__dlq.errors.topic` | Source topic |
| `__dlq.errors.partition` | Source partition |
| `__dlq.errors.offset` | Source offset |
| `__dlq.errors.group` | Share group |
| `__dlq.errors.delivery.count` | Delivery count when the record was dead-lettered |
| `__dlq.errors.message` | Reason, for example `Offset rejected by client.` or `Offset delivery count exceeded the threshold.` |

With `copyRecord: true` the broker copies the original key and value. With `false`, the
default, the key and value are null. Kafka 4.4.0 does not copy the original headers in either
mode. Read the headers with `ShareGroupDeadLetterHeaders`, which parses the numeric headers
without allocating:

```csharp
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Serialization;

await using var reader = await Kafka.CreateConsumer<string?, string?>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("dlq-inspector")
    .WithAutoOffsetReset(AutoOffsetReset.Earliest) // read records already in the topic
    .WithValueDeserializer(Serializers.NullableString)
    .SubscribeTo("dlq.order-workers")
    .BuildAsync();

await foreach (var record in reader.ConsumeAsync(cancellationToken))
{
    if (ShareGroupDeadLetterHeaders.TryParse(record.Headers, out var source))
        logger.LogWarning("{Topic}-{Partition}@{Offset} dead-lettered by {Group} after {Count} deliveries: {Reason}",
            source.Topic, source.Partition, source.Offset, source.Group, source.DeliveryCount, source.Message);
}
```

The dead-letter write is not atomic with the share-state write. A record can occasionally
produce more than one dead-letter record, so make dead-letter processing idempotent, for
example by keying on group, topic, partition, and offset.

### Broker support

| Broker | Outcome |
| --- | --- |
| Kafka 4.4+ with `share.version=2` (the default for new 4.4 clusters) | Rejected and over-limit records are written to the dead-letter topic. |
| Kafka 4.4 with `share.version=1` | The group configs are accepted, but the broker writes no dead-letter records. Records are archived as before. Upgrade with `kafka-features.sh upgrade --feature share.version=2`; every broker must support it. |
| Kafka 4.2 and 4.3 | The broker rejects the unknown group config, so `WithDeadLetterQueue` fails initialization with a `KafkaException` whose `ErrorCode` is `InvalidConfig`. Topic creation with `errors.deadletterqueue.group.enable` also fails. |
| Dead-letter topic missing or without `errors.deadletterqueue.group.enable=true` | The broker logs the failure and archives the record anyway; nothing is written. |

This is separate from Dekaf's client-side [dead letter queues](dead-letter-queues.md), which
the hosted consumer and [hosted share consumer](../hosted-services.md#hosted-share-consumers)
services produce themselves. See
[Share groups and broker dead-letter queues](dead-letter-queues.md#share-groups-and-broker-dead-letter-queues).

## Borrowed batch delivery

`PollBatchesAsync` is an optional capability exposed by Dekaf's share consumer through
`IKafkaShareBatchConsumer<TKey, TValue>`. The extension method on `IKafkaShareConsumer<TKey, TValue>`
throws `NotSupportedException` for implementations without this capability.

```csharp
using Dekaf.ShareConsumer;

await foreach (var batch in shareConsumer.PollBatchesAsync(cancellationToken))
{
    foreach (var record in batch)
    {
        Process(record.Value);
        batch.Acknowledge(record, AcknowledgeType.Accept);
    }
}
```

The outer iterator fetches batches asynchronously; the inner `foreach` uses a struct enumerator
and value-type record views. Record views and first-use acknowledgement state live in pooled
batch storage. Batch wrappers, network requests, and acknowledgement wire vectors have costs
per batch. Deserializers that create strings or other objects still allocate for those results.

Choose `PollAsync` or `PollBatchesAsync` for a consumer instance. Switching between these polling
APIs on the same instance throws `InvalidOperationException`. The class-based `PollAsync` API
continues to return independent record objects with its existing retention behavior.

### Ownership and partial enumeration

A batch lease ends when you dispose it, advance or dispose the outer iterator, close the consumer,
or unsubscribe. Record payload and offset properties reject access after the lease ends. `KeyBytes`, `ValueBytes`,
header memory, and deserializer results that borrow their input must be read or copied before
that boundary; an already copied memory slice cannot check whether the lease has ended.

`record.Headers` enumerates `ShareBatchHeader` values in wire order, preserving duplicate keys and
null values. Header keys are UTF-8 bytes in `KeyUtf8`, so reading headers does not require allocating
strings. Call `Encoding.UTF8.GetString(header.KeyUtf8.Span)` only when you need a string key.
Deserializers that request string-based header context may incur header materialization costs.

Enumeration is forward-only. A new enumerator resumes at the next record, and only enumerated
records count as delivered. Breaking the inner loop does not acknowledge the remaining records.
`Count` reports available records; `DeliveredCount` reports how many this lease delivered.

You can leave the outer loop, or cancel it, before you have read every batch of a fetch. The consumer keeps
the unread batches, and the next `PollBatchesAsync` call sends pending outcomes and then returns those batches
without another fetch. Their acquisition locks keep running in the meantime, so poll again before the locks
expire. `CloseAsync` and `Unsubscribe` release the unread records.

Call `batch.Acknowledge(record, type)` before the lease ends. `CommitAsync` can send those stored
dispositions afterwards. Disposing a batch releases local ownership without sending or accepting
records. In implicit mode, the next poll or commit accepts delivered records without an explicit
disposition. Closing releases implicit dispositions that were never submitted, preserving explicit
Accept, Release, and Reject decisions and the outcome of a previously attempted request.

Renew requires explicit acknowledgement mode and broker support for ShareFetch/ShareAcknowledge v2;
an older leader drops it as described in [renewal](#acquisition-locks-and-renewal).
A successful Renew retains the acquired payload internally and replays it through a new batch lease
with the original `DeliveryCount`. Release requests broker redelivery, which increments that count.
Acknowledgement failures retain pending state for retry; a newer decision overrides an older failed
request. All batch and consumer operations require the same external synchronization as `PollAsync`.

## Consuming and Acknowledging

`PollAsync` returns an `IAsyncEnumerable` of acquired records:

```csharp
await foreach (var record in shareConsumer.PollAsync(cancellationToken))
{
    try
    {
        await ProcessAsync(record.Value);
        shareConsumer.Acknowledge(record, AcknowledgeType.Accept);
    }
    catch (TransientException)
    {
        // Redeliver to any group member (this one or another)
        shareConsumer.Acknowledge(record, AcknowledgeType.Release);
    }
    catch (PoisonMessageException)
    {
        // Permanently reject - never redelivered
        shareConsumer.Acknowledge(record, AcknowledgeType.Reject);
    }
}
```

Cancelling `PollAsync` or `PollBatchesAsync` stops waiting right away. If a ShareFetch request already
reached the broker, it keeps running in the background, and the next poll delivers the records it
acquired. Without this, those records would stay locked to this consumer until their acquisition lock
expired. `CommitAsync` and `CloseAsync` wait for that request first, so that their requests use
the share session it advances.

The three acknowledgement types:

| Type | Effect |
|------|--------|
| `Accept` | Record processed successfully; removed from the share partition |
| `Release` | Record returned to the group for redelivery (increments its delivery count) |
| `Reject` | Record is unprocessable; permanently discarded, never redelivered |

`ShareConsumeResult<TKey, TValue>` carries the usual `Topic`, `Partition`, `Offset`, `Key`, `Value`, `Headers`, and `Timestamp`, plus `DeliveryCount` — how many times the broker has delivered this record (first delivery = 1). Use it to dead-letter records that keep failing:

```csharp
if (record.DeliveryCount >= 5)
{
    await deadLetterProducer.ProduceAsync("orders-dlq", record.Key, record.Value);
    shareConsumer.Acknowledge(record, AcknowledgeType.Reject);
    return;
}
```

## Records That Cannot Be Deserialized

When the key or value of a record cannot be deserialized, `PollAsync` and `PollBatchesAsync` first return
the valid records before it and then throw `RecordDeserializationException`. The exception has the topic, partition,
offset, headers and original bytes of the record, and the deserializer's exception as its inner exception.

The exception ends that enumeration, not the consumer. Poll again to continue with the
records after the failed one. Pass the exception to `Acknowledge` first to set the outcome of the record:

```csharp
while (!cancellationToken.IsCancellationRequested)
{
    try
    {
        await foreach (var record in shareConsumer.PollAsync(cancellationToken))
        {
            await ProcessAsync(record.Value);
            shareConsumer.Acknowledge(record);
        }
    }
    catch (RecordDeserializationException exception)
    {
        logger.LogError(exception, "Rejected {Partition}@{Offset}", exception.TopicPartition, exception.Offset);
        shareConsumer.Acknowledge(exception, AcknowledgeType.Reject);
    }
}
```

Without that call, the record is released in both acknowledgement modes, as in the Java client. The
broker then delivers it again until it reaches the group's delivery limit. Use `Reject` for a record that
can never be read, and `Accept` after you have stored a copy of it elsewhere. `Renew` is not supported here.

In implicit mode, the records returned before the exception are accepted by the next poll as usual.

With `PollBatchesAsync`, the valid records before and after the failed one arrive in separate batches. Pass
the exception to `Acknowledge` on the consumer, as above. After the outcome has been sent, that call throws
`InvalidOperationException`.

## Acknowledgement Modes

The mode controls what happens to records you do *not* explicitly acknowledge. It maps to Kafka's `share.acknowledgement.mode`:

```csharp
await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("order-workers")
    .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
    .BuildAsync(cancellationToken);
```

**Implicit (default):** records from the previous poll that were not passed to `Acknowledge` are automatically accepted when the next `PollAsync` iteration or `CommitAsync` sends acknowledgements. Call `Acknowledge(record, Release)` or `Reject` *before* the next poll if a record must not be auto-accepted.

**Explicit:** only records passed to `Acknowledge` are acknowledged. Unacknowledged records stay locked until their acquisition lock expires, then return to the group for redelivery.

Acknowledgements are batched and piggy-backed onto the next ShareFetch. To flush them immediately without fetching more records, call:

```csharp
await consumer.CommitAsync(cancellationToken);
```

## Observing Acknowledgement Outcomes

Register an acknowledgement commit callback when application bookkeeping must observe the broker's final result:

```csharp
await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("order-workers")
    .WithAcknowledgementCommitCallback(results =>
    {
        foreach (var result in results)
        {
            if (result.Exception is null)
            {
                Console.WriteLine($"Acknowledged {result.TopicPartition}: " +
                    $"{result.Offsets.Length} record(s)");
            }
            else
            {
                Console.Error.WriteLine(
                    $"Acknowledgement failed for {result.TopicPartition}: {result.Exception.Message}");
            }
        }
    })
    .BuildAsync();
```

Each `ShareAcknowledgementCommitResult` identifies the acquired `TopicId` and `TopicPartition`. If a topic is deleted and recreated, match the result to the record or batch by topic ID and partition, even when both records have the same offset. Dekaf reports the stale acquisition with `InvalidRecordState` and sends the replacement's disposition to Kafka. Results are ordered by topic name (ordinal), partition and topic ID. Within each result, `Offsets` are ascending and `Succeeded` is true when `Exception` is null.

The result span is valid only while the callback runs. Copy individual result values when they must be retained. Each result's `Offsets` is an allocation-free view that supports indexed access, `foreach`, and `CopyTo`.

The callback covers both acknowledgement transports:

- inline acknowledgements piggy-backed by `PollAsync`;
- standalone acknowledgements sent by `CommitAsync` or the close/dispose flush.

Dekaf invokes it once after broker retries finish and after successful acknowledgements are applied and failed acknowledgements are requeued. Acknowledgements for acquisitions the broker no longer holds are reported and dropped, not requeued or retried: `INVALID_RECORD_STATE`, `NOT_LEADER_OR_FOLLOWER` and `FENCED_LEADER_EPOCH` after the partition's leadership moved, and `UNKNOWN_TOPIC_OR_PARTITION` and `UNKNOWN_TOPIC_ID` after its topic was deleted. The broker redelivers those records. Batch consumption keeps requeueing failed batch outcomes instead, including these. If cancellation ends a commit, failed partitions are requeued and reported before `OperationCanceledException` reaches the caller. A callback exception is logged and ignored; it never replaces the broker outcome or changes retry state.

The callback runs synchronously on the thread continuing the poll, commit, or close operation. Keep it short and non-blocking. Re-entering the same consumer from the callback is unsupported; record work for later processing instead.

## Acquisition Locks and Renewal

Records are delivered under a broker-side acquisition lock (default 30 seconds, broker config `group.share.record.lock.duration.ms`). If the lock expires before the record is acknowledged, the broker redelivers it to another member. The active timeout is exposed via `consumer.AcquisitionLockTimeoutMs`.

For work that outlives the lock, renew it:

```csharp
shareConsumer.Acknowledge(record, AcknowledgeType.Renew);
await shareConsumer.CommitAsync(cancellationToken); // Sends the renewal
// ...continue long-running processing, then Accept/Release/Reject as normal
```

Renewal requires explicit acknowledgement mode and brokers supporting ShareFetch/ShareAcknowledge v2. When a partition's leader is older, Dekaf drops the Renew and reports `BrokerVersionException` for that partition: `CommitAsync` throws it, and a poll passes it to the acknowledgement commit callback. The broker's other acknowledgements are still sent, and the record is redelivered when its acquisition lock expires.

## Leadership Changes and Deleted Topics

When a partition's leadership moves, the old leader answers `ShareFetch` with `NOT_LEADER_OR_FOLLOWER` or `FENCED_LEADER_EPOCH` and usually names the new leader. Dekaf applies that hint, so the next poll fetches the partition from the new leader without waiting for a metadata refresh. Without a hint, and for other partition errors such as `UNKNOWN_TOPIC_ID` or `UNKNOWN_TOPIC_OR_PARTITION` for a deleted topic, Dekaf refreshes metadata and stops fetching that partition for the retry backoff (`RetryBackoffMs`, doubling up to `RetryBackoffMaxMs`). The other partitions keep being fetched. A warning is logged when a partition's error starts or changes; repeats log at debug level.

The share-partition state belongs to the partition leader. After a move, the new leader makes the records that were in flight available again, so acknowledgements for them fail as described in [Observing Acknowledgement Outcomes](#observing-acknowledgement-outcomes) and the records are redelivered.

During share coordinator discovery, an empty broker list in cached metadata is a transient condition, including during a graceful broker restart. Dekaf refreshes metadata from the bootstrap servers and retries discovery with the existing backoff, within `SessionTimeoutMs` for a join and the session window for a running heartbeat. Caller cancellation and fatal authentication or authorization errors still stop the operation.

## Configuration

Common builder options. For TLS and SASL, see [Connecting with TLS and SASL](#connecting-with-tls-and-sasl).

| Option | Default | Description |
|--------|---------|-------------|
| `WithGroupId` | — (required) | Share group ID |
| `WithRackId` | — (not set) | Rack ID that the consumer sends to the group coordinator when it joins (`client.rack`); configuration key `RackId`. Producers and consumers use `WithClientRack` |
| `WithAcknowledgementMode` | `Implicit` | Implicit vs explicit acknowledgement (`share.acknowledgement.mode`) |
| `WithAcknowledgementCommitCallback` | — | Reports ordered per-partition broker outcomes after retries and internal bookkeeping |
| `WithShareAcquireMode` | `BatchOptimized` | `BatchOptimized` acquires along producer batch boundaries; `RecordLimit` strictly caps at `MaxPollRecords` (`share.acquire.mode`) |
| `WithMaxPollRecords` | 500 | Maximum records per poll |
| `WithFetchMinBytes` / `WithFetchMaxBytes` | 1 / 50 MiB | Broker fetch accumulation bounds |
| `WithMaxPartitionFetchBytes` | 1 MiB | Per-partition fetch cap for ShareFetch version 0 (Kafka 4.0 early access) only. No effect on Kafka 4.1 and later; use `WithFetchMaxBytes` to limit the whole fetch response |
| `WithMaxDecompressedBatchBytes` | 100 MiB | Most bytes one fetched batch may decompress to. A poll also stops reading further batches once it holds this much decompressed data, and the next poll reads on. The records before a batch over it are delivered first; then the poll fails with a `ConsumeException` naming its offsets, and the records after it are delivered by the next polls. Share consumers cannot seek: the batch goes back to the broker (`PollBatchesAsync` leaves it to the acquisition lock), which delivers it again and archives it at the group's delivery count limit |
| `WithFetchMaxWaitMs` | 200 | Max broker wait in milliseconds for `FetchMinBytes`; 0 makes the broker answer immediately |
| `WithRequestTimeoutMs` | 30000 | Timeout for broker requests, in milliseconds (`request.timeout.ms`); configuration key `RequestTimeoutMs`. Producers and consumers use `WithRequestTimeout`, which takes a `TimeSpan` |
| `WithSessionTimeoutMs` | 45000 | Coordinator removes the member without a heartbeat within this window |
| `WithHeartbeatIntervalMs` | 3000 | Initial heartbeat interval (broker may adjust) |
| `WithMetadataMaxAge` | 15 minutes | How often the client refreshes cluster metadata (`metadata.max.age.ms`); configuration key `MetadataMaxAgeMs`, in milliseconds |
| `WithMetadataRecoveryStrategy` | `Rebootstrap` | `Rebootstrap` uses the bootstrap servers again when no known broker is reachable; `None` does not (`metadata.recovery.strategy`); configuration key `MetadataRecoveryStrategy` |
| `WithMetadataRecoveryRebootstrapTrigger` | 5 minutes | How long all known brokers must be unreachable before a rebootstrap (`metadata.recovery.rebootstrap.trigger.ms`); configuration key `MetadataRecoveryRebootstrapTriggerMs`, in milliseconds |
| `WithProxy` | — (connect directly) | [SOCKS5 proxy](../configuration/proxy.md) for broker connections; configuration key `Proxy` |

### Connecting with TLS and SASL

Share consumers support the same TLS and SASL features as producers and consumers, but some builder methods have different names. This example connects with TLS and SCRAM-SHA-512:

```csharp
using Dekaf;

await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .WithGroupId("order-workers")
    .WithTls()
    .WithSaslScram512("username", "password")
    .SubscribeTo("orders")
    .BuildAsync();
```

For mutual TLS, create a `TlsConfig` and pass it to `WithTlsConfig`, which also enables TLS:

```csharp
using Dekaf;
using Dekaf.Security;

var tlsConfig = TlsConfig.CreateMutualTls(
    caCertPath: "/path/to/ca.crt",
    clientCertPath: "/path/to/client.crt",
    clientKeyPath: "/path/to/client.key",
    keyPassword: "optional-password");

await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .WithGroupId("order-workers")
    .WithTlsConfig(tlsConfig)
    .SubscribeTo("orders")
    .BuildAsync();
```

`TlsConfig.CreateMutualTls` also accepts `X509Certificate2` objects.

When you copy an example from the [TLS](../security/tls.md), [SASL](../security/sasl.md) or [OAuth](../security/oauth.md) page, replace these names:

| Producer and consumer builders | Share consumer builder |
|--------------------------------|------------------------|
| `UseTls()` | `WithTls()` |
| `UseTls(tlsConfig)` | `WithTlsConfig(tlsConfig)` |
| `UseMutualTls(...)` | `WithTlsConfig(TlsConfig.CreateMutualTls(...))` |
| `WithSaslScramSha256(...)` | `WithSaslScram256(...)` |
| `WithSaslScramSha512(...)` | `WithSaslScram512(...)` |
| `WithGssapi(gssapiConfig)` | `WithGssapiConfig(gssapiConfig)` |
| `WithOAuthBearer(tokenProvider)` | `WithOAuthBearerTokenProvider(tokenProvider)` |

The other TLS and SASL methods on those pages, such as `WithSaslPlain`, `WithOAuthBearer(oauthConfig)` and `WithAwsMskIam`, have the same names.

A share consumer created from a root `KafkaClient` uses the client's connections. Configure TLS and SASL on the client builder, which uses `UseTls` and the SASL names in the left column. The TLS and SASL methods on the share consumer builder then throw `InvalidOperationException`.

## Built-in client telemetry

Share consumers publish the KIP-932 client metrics under `org.apache.kafka.consumer.share.` through [broker-side telemetry](../observability#broker-side-telemetry-kip-714). The broker selects metric prefixes. Recording starts when a supported broker subscribes to those metrics; application-only subscriptions leave the built-in recorder inactive.

The built-in metrics cover poll intervals and idle ratio; coordinator heartbeat latency, activity and rebalances; fetch latency, throttling, request counts, serialized bytes and records; and acknowledgement sends and errors. Totals use monotonic OTLP sums with the broker's requested cumulative or delta temporality. Rates measure activity since the previous export of that rate, while averages and maxima retain their observation history. Record and byte averages divide by requests observed while record metrics were selected; fetch-only subscription periods do not dilute those averages. Age gauges report `-1` before the first observed poll or heartbeat. Metric points have no partition or group attributes; the broker associates the push with its assigned client instance identity.

For streaming polling, a poll is one acquisition round. Time between rounds includes application processing; the idle ratio includes coordination, fetching and record preparation, excluding time spent in application code between yields. Record and byte totals count successfully deserialized acquired records, including the prepared portion of a partially consumed batch. A record that cannot be deserialized is not counted; the records returned before it are. Bytes include the encoded record and its length prefix, excluding record-batch headers and unacquired offsets. Local renewal replay does not increment fetched totals. Acknowledgement totals count submitted records per request attempt, excluding gap placeholders; retry attempts and failed partitions contribute their own send/error counts.

Measurements aggregate per request, partition parsing window or record batch. The recorder keeps a reusable sample per broker and creates exported metric objects only at telemetry collection. Existing classic polling allocations still apply; enabling telemetry does not make the classic API allocation-free.

## Application telemetry

Share consumers can publish application counters and gauges through [broker-side telemetry](../observability#broker-side-telemetry-kip-714). Register metrics on the builder or on a running consumer:

```csharp
using System.Threading;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;

long completed = 0;
await using var consumer = await Kafka.CreateShareConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("jobs")
    .RegisterMetricForSubscription(new ApplicationTelemetryMetric(
        "com.example.jobs.completed", ApplicationTelemetryMetricKind.Counter,
        () => Interlocked.Read(ref completed)))
    .BuildAsync();

consumer.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
    "com.example.jobs.queue.depth", ApplicationTelemetryMetricKind.Gauge,
    () => 42));
consumer.UnregisterMetricFromSubscription("com.example.jobs.queue.depth");
```

The broker's client-metrics configuration selects metric name prefixes, collection interval, compression, and counter temporality. Supply a cumulative monotonic value for a counter; Dekaf computes deltas when requested. Observation callbacks run on the telemetry background loop, so keep them fast, non-blocking, and safe to call alongside application work. Metrics outside requested prefixes are not observed.

Registering the same name replaces its previous metric and resets counter history. Removing a missing name does nothing. Builders snapshot registrations for each built consumer; `ShareConsumerOptions.ApplicationMetrics` also supplies initial registrations. Metric attributes are copied when the metric is created. Registration and removal after consumer disposal throw `ObjectDisposedException`.

Runtime methods use the optional `IApplicationTelemetryShareConsumer` capability. Existing implementations of `IKafkaShareConsumer<TKey, TValue>` remain compatible; the extension methods throw `NotSupportedException` when that capability is absent. A supported broker receives the encoded application metrics under the client's assigned instance identity, including the final telemetry push during shutdown.

## Thread Safety

`IKafkaShareConsumer<TKey, TValue>` is **not thread-safe**. Call `Subscribe`, `PollAsync`, `Acknowledge`, `CommitAsync`, and `Unsubscribe` from a single thread or with external synchronization. Run multiple consumer instances for parallelism — that is the point of share groups.

## Shutdown

`CloseAsync` and `DisposeAsync` release delivered records that have not yet been
implicitly acknowledged by the next poll or `CommitAsync`. This includes disposal
when application processing throws and records left after partial enumeration.
Records fetched or parsed but never yielded are not implicitly accepted; session
closure releases their acquisition locks.

Explicitly selected `Accept`, `Release` and `Reject` outcomes are preserved. Outcomes
already submitted by a previous poll/commit remain selected even if their failed
request is retried during close. A pending `Renew` is attempted as a renewal, never
as acceptance; session closure then releases remaining locks and stops local replay.
Shutdown is best-effort: if cancellation or broker failure prevents release, records
remain available for redelivery after the broker's acquisition lock expires.

`Unsubscribe` releases unacknowledged records, sends acknowledgements you already recorded unchanged, clears the subscription and leaves the share group, so the group can become empty for admin operations such as `DeleteShareGroupsAsync`. A later `Subscribe` and poll rejoin under the same member ID. To close:

```csharp
await consumer.CloseAsync();
// or rely on await using for disposal
```

## Administration

`IAdminClient` covers share group operations: `ListShareGroupsAsync`, `DescribeShareGroupsAsync`, `DeleteShareGroupsAsync`, `DescribeShareGroupOffsetsAsync`, `AlterShareGroupOffsetsAsync`, and `DeleteShareGroupOffsetsAsync`.

Group deletion returns one result per requested ID, so a batch preserves partial failures instead of throwing away successful results:

```csharp
var results = await admin.DeleteShareGroupsAsync(["jobs-a", "jobs-b"]);
foreach (var (groupId, result) in results)
{
    Console.WriteLine($"{groupId}: {result.ErrorCode}");
}
```

The operation uses the group coordinator and Kafka's `DeleteGroups` API, matching Kafka 4.3's `deleteShareGroups` implementation. Active groups normally return `NonEmptyGroup`; close their consumers before deletion. On Kafka 4.4+ (DeleteGroups v3, KIP-1331), `DeleteShareGroupResult.ErrorMessage` carries the broker's reason for a failed deletion, for example with the non-retriable `GroupDeletionFailed`, which means the group was not deleted.

A coordinator that moved or is still loading (`NotCoordinator`, `CoordinatorNotAvailable`, `CoordinatorLoadInProgress`) is retried until the API timeout. If only such groups are left then, each gets its last coordinator error and the other groups keep their results. If a request keeps failing with another retriable error, the call throws after retries are exhausted and returns no results. Duplicate group IDs raise `ArgumentException` before any request is sent. Dekaf's built-in and in-memory admin clients expose deletion through `IShareGroupDeletionAdminClient`; the `IAdminClient` extension preserves the same call syntax for binary compatibility.

## Migration note: implicit acknowledgement on shutdown

Earlier versions treated outstanding implicit deliveries as `Accept` during close,
which could acknowledge records whose application processing failed. Close and
await-using disposal now release these deliveries. After successfully processing
the final records, call `CommitAsync` before closing when they should be accepted,
or explicitly call `Acknowledge(record, AcknowledgeType.Accept)` for each completed
record. Do not commit from an unconditional `finally` block after failed processing.
The in-memory share consumer follows the same provisional-delivery shutdown rule.

## Testing

`Dekaf.Testing` provides `InMemoryShareConsumer<TKey, TValue>` for broker-free unit tests, and `AddDekafInMemory()` swaps DI registrations for in-memory doubles. See [Testing](../testing).

Set `InMemoryShareConsumerOptions.DeadLetterQueueTopic` (and optionally `DeadLetterQueueCopyRecord`) to model the broker dead-letter queue: each record that is rejected, or that reaches the delivery limit, is written to that topic with the context headers above. The setting applies to the whole group. As on the broker, the topic must already exist with `errors.deadletterqueue.group.enable=true`; otherwise the record is archived and nothing is written. The delivery limit is `InMemoryKafkaClusterOptions.DeliveryCountLimit` (default 5).

## Hosted polling retries

`KafkaShareConsumerService` restarts after transient failures that occur while no record is in
hand: consumer and routing producer initialization, subscription, and polling. Transient failures
are retriable Kafka errors, timeouts (including share-group join timeouts and an unreachable
broker at startup), transport errors, and authorization errors from an ACL that is not yet
granted. It reports each
failure through `OnErrorAsync`, then tries again after `PollRetryBackoff` (one second by
default). Consecutive failures double the delay up to `MaxPollRetryBackoff` (30 seconds by
default), and a delivered record resets it. Configure both through
`KafkaShareConsumerServiceOptions`; `PollRetryBackoff` must be at least 1 millisecond. Shutdown
cancels the delay. Processing failures are not retried by this policy; they follow the terminal
disposition, which defaults to `Redeliver` (release the record and keep polling). A lapsed
acquisition lock, or an acknowledgement the broker rejects with `INVALID_RECORD_STATE`, leaves the
record for broker redelivery without stopping the service. So does an acknowledgement or lock
renewal that fails with a retriable error, a timeout or a transport error, or because the member
or share session that acquired the record no longer exists (`UNKNOWN_MEMBER_ID`,
`FENCED_MEMBER_EPOCH`, `SHARE_SESSION_NOT_FOUND`, `INVALID_SHARE_SESSION_EPOCH`): the consumer
keeps the acknowledgement pending and resends it, or the broker redelivers the record once its
lock expires. The service logs a warning and keeps running. Every other failure, such as
misconfiguration, authentication errors, or a non-retriable Kafka error, stops the service. A record
that cannot be deserialized also stops it, unless a
[dead-letter queue](dead-letter-queues.md#hosted-share-consumers) is configured. If a dependency of the
deserializer failed instead, the service polls again if the failure is transient, such as a schema
registry request that timed out or got HTTP 503, and stops otherwise.

Repeated join timeouts need investigation. On a single-broker development cluster, verify
that `share.coordinator.state.topic.replication.factor` and
`share.coordinator.state.topic.min.isr` are both `1`; otherwise Kafka cannot create the
share coordinator's state topic. The timeout's inner exception, when present, records the
last join failure.
