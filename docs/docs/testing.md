---
sidebar_position: 12
description: "Dekaf.Testing provides in-memory producers and consumers for fast unit tests, plus DI wiring, admin and offset fakes, and NativeAOT smoke validation."
---

# Testing

`Dekaf.Testing` provides in-memory implementations of the main Dekaf client interfaces for fast application unit tests:

- `InMemoryKafkaCluster`
- `InMemoryProducer<TKey, TValue>`
- `InMemoryConsumer<TKey, TValue>`
- `InMemoryShareConsumer<TKey, TValue>`
- `InMemoryAdminClient`

The cluster stores serialized bytes, not typed values, so custom serializers and deserializers still run during tests.

## Documentation snippet gate

CI extracts every C# fence from this documentation and the README, then compiles it against the current source projects. Shared imports and application context let fragments validate public API shape; this gate does not prove every fence is a standalone program. Shell examples are checked against packable package IDs and existing project paths. New C# fences compile by default.

Run the gate locally with:

```bash
dotnet run --project tests/Dekaf.DocTests --configuration Release --framework net10.0 -- --repository-root .
```

Every extracted C# fence must compile. The gate has no failure baseline, exclusions, or suppression directives: one compiler or source-generator error fails the run. Keep fragments focused by using the shared application context only for prerequisites that the surrounding documentation intentionally omits.

## Direct use

```csharp
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Testing;

var cluster = new InMemoryKafkaCluster();
cluster.CreateTopic("orders", partitionCount: 3);

var producer = new InMemoryProducer<string, string>(cluster);
var consumer = new InMemoryConsumer<string, string>(
    cluster,
    new InMemoryConsumerOptions
    {
        GroupId = "orders-service",
        AutoOffsetReset = AutoOffsetReset.Earliest
    });

await producer.ProduceAsync(new ProducerMessage<string, string>
{
    Topic = "orders",
    Key = "order-1",
    Value = "created"
});

consumer.Subscribe("orders");
var record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
```

## Batch consumption

`InMemoryConsumer` supports `ConsumeBatchAsync` and `ConsumeRawBatchAsync`. Each batch holds every
record currently readable from one partition, starting at the consumer's position. As with the real
consumer, requesting the next batch proves only the records you enumerated: a batch you skip is
redelivered after the other partitions' batches, and a partially enumerated batch resumes after its last
enumerated record. An explicit
`CommitAsync()` also proves the enumerated records, including after you break out of the stream. Pausing the
partition during iteration holds the rest of the batch; revoking or seeking it stops the batch.
`ConsumeBatchAsync` rejects asynchronous deserializers, like the real consumer.

`ConsumeAsync().Batch(n)` also commits the same offsets as the real consumer: a batch whose handler fails
stays uncommitted, and a batch cancelled while it is being filled is read again. See
[Batch](./consumer/linq-extensions.md#batch---grouping-messages).

## Transactions

Call `InitTransactionsAsync()` successfully on each in-memory producer before `BeginTransaction()`.
Failed or canceled initialization does not enable transactions. This matches the production
producer's initialization requirement, including producers without an explicit transactional identity.

Setting `InMemoryProducerOptions.TransactionalId` or successfully initializing transactions puts
an in-memory producer in transactional mode. Use the transaction handle to produce records;
producer-level `ProduceAsync`, `ProduceAllAsync`, and `FireAsync` reject sends with
`TransactionException` and `ErrorCode.InvalidTxnState`. The `FireAsync` delivery handler receives
the error when supplied. Use a separate producer for ordinary records.

As with a broker, `CommitAsync` and `PrepareAsync` throw `AbortableTransactionException` with
`ErrorCode.InvalidTxnState` when every record and offset of the transaction failed before it was sent,
for example because it was cancelled or could not be serialized. Abort the transaction, then start a new one.

### Fencing

A transactional ID belongs to one producer at a time. When a second producer with the same
`TransactionalId` calls `InitTransactionsAsync()`, or the admin client calls `FenceProducersAsync` or `ForceTerminateTransactionAsync`,
the cluster aborts the open transaction of the first producer and discards its pending consumer offsets.
The first producer then fails as it does against Kafka:

- `CommitAsync`, `AbortAsync` and `InitTransactionsAsync` throw `FatalTransactionException` with `ErrorCode.ProducerFenced`.
- `ProduceAsync` throws `AbortableTransactionException` with `ErrorCode.InvalidProducerEpoch`, and the abort that follows reports the fence.
- `SendOffsetsToTransactionAsync` throws `FatalTransactionException` with `ErrorCode.InvalidProducerEpoch`.

After a `FatalTransactionException`, close the producer and create a new one. Producers without a `TransactionalId` never fence each other.

### Aborting a transaction on one partition

`AbortTransactionAsync` on the admin client ends an open transaction on one partition, as it does against Kafka.
Pass the producer ID, producer epoch and coordinator epoch that `DescribeProducersAsync` reports.

- Consumers that read only committed records continue, and skip the aborted records.
- The producer does not notice. The transaction stays open on its other partitions, and a later `CommitAsync` succeeds. It also commits the records that the producer wrote to the partition after the abort.
- Every successful call adds a control record to the partition, also when you repeat it or the producer ID is unknown.
- An older producer epoch returns `ErrorCode.InvalidProducerEpoch`, and an older coordinator epoch returns `ErrorCode.TransactionCoordinatorFenced`.
- A missing topic or partition throws `KafkaException` with `ErrorCode.LeaderNotAvailable`.

Do not pass newer epochs than `DescribeProducersAsync` reports. Kafka may then never finish the transaction
(`PrepareCommit` or `PrepareAbort`), but the in-memory cluster reports it as complete.

### Describing transactions

`ListTransactionsAsync` and `DescribeTransactionsAsync` report the transactional IDs that were used, with
the states of a broker: `Empty`, `Ongoing`, `CompleteCommit` and `CompleteAbort`. A prepared transaction is `Ongoing`.
As with a broker, `TransactionalIdPattern` must match the whole ID, and a pattern with a lookaround or a backreference
throws `KafkaException` with `ErrorCode.InvalidRegularExpression`.
`DescribeProducersAsync` reports the producers that wrote to a partition in a transaction, but not the ones that
wrote outside a transaction.

## Prepared transaction recovery

Set `InMemoryProducerOptions.TransactionalId` when testing prepared transaction recovery (KIP-939).
Pass the same identity to the original producer and each replacement producer, using the
`InMemoryProducer(cluster, options)` overload or the serializer overloads with options last.
Without an explicit identity, each producer has a private identity and cannot recover another
producer's prepared transaction.

`InitTransactionsAsync` on a replacement producer fences the original one, so only the replacement can complete the prepared transaction.
After `InitTransactionsAsync(keepPreparedTransaction: true)` adopts a prepared transaction,
`BeginTransaction()` rejects new work until `CompletePreparedTransactionAsync` completes it.
The default `InitTransactionsAsync()` and the explicit `false` overload abort a prepared transaction
for that identity, discard its pending consumer offsets, and unblock read-committed consumers.
Completion with a missing or mismatched pending state throws `TransactionException` with
`ErrorCode.InvalidTxnState`.

For dependency injection, register `InMemoryProducerOptions` with the desired `TransactionalId`
before or after `AddDekafInMemory()`. All producers resolved with those options share that identity;
use separate registrations or construct producers directly when testing multiple transactional identities.

## Asynchronous serializers

Serdes that perform per-message I/O (`IAsyncSerializer<T>`, `IAsyncDeserializer<T>`, `IAsyncSerde<T>`)
can be passed to the in-memory clients, so code built around them is unit-testable without a broker.
Each component is independent — mix a synchronous serializer for the key with an asynchronous one for
the value if that is how the real client is configured:

```csharp
using Dekaf.Serialization;
using Dekaf.Testing;

var cluster = new InMemoryKafkaCluster();
IAsyncSerde<Order> orderSerde = new EncryptingOrderSerde(keyVault);

var producer = new InMemoryProducer<string, Order>(cluster, Serializers.String, orderSerde);
var consumer = new InMemoryConsumer<string, Order>(
    cluster,
    Serializers.String,
    orderSerde,
    new InMemoryConsumerOptions
    {
        GroupId = "orders-service",
        AutoOffsetReset = AutoOffsetReset.Earliest
    });
```

The in-memory clients await asynchronous serdes exactly where the real clients do: on
`ProduceAsync`/`FireAsync` and on `ConsumeAsync`/`ConsumeOneAsync` (and `PollAsync` for the share
consumer). `InMemoryShareConsumer<TKey, TValue>` accepts the same combinations.

## Rebalance listeners

Set `InMemoryConsumerOptions.RebalanceListener` to test `IRebalanceListener` code without a broker.
A subscribed consumer reports assignment changes on its next `ConsumeAsync` or `ConsumeOneAsync`
call: the partitions it gains after subscribing or when another member leaves, and the partitions
revoked when another member joins. A consume call blocked waiting for records wakes to report the
change. `CommitAsync()` called from `OnPartitionsRevokedAsync` still commits the offsets the revoked
partitions held, including when `Unsubscribe` and `CloseAsync` revoke them before the member leaves.
As with `KafkaConsumer`, an exception other than cancellation thrown by a callback is ignored and
does not stop consumption. Removing the member through the admin client reports its partitions
to `OnPartitionsLostAsync`. The same consume call then joins the group again and reports the new
assignment. Manual assignment does not invoke the listener.

A consumer that calls `Assign` or `IncrementalAssign` does not join its group, as in Kafka. Several
consumers can read the same partition. It can commit offsets only while the group has no members. Otherwise
`CommitAsync` throws `GroupException` with `ErrorCode.UnknownMemberId`, and automatic commits and the commit on
close are ignored.

A subscribed consumer that the admin client removed from its group joins again on its next consume call, as
in Kafka, and continues from the committed offsets. Reading `Assignment` or committing does not join the group.
If another consumer has taken its `GroupInstanceId` or `MemberId` since the removal, it joins once that consumer leaves.

Until it joins again, the consumer cannot commit, even when the group is empty:

- `CommitAsync` throws `GroupException` with `ErrorCode.UnknownMemberId` if the consumer has offsets to commit and
  has not noticed the removal yet.
- After a read of `Assignment` notices the removal, the consumed offsets are discarded.
  `CommitAsync()` then commits nothing, and `CommitAsync(offsets)` throws with `ErrorCode.FencedMemberEpoch`.
- In `OnPartitionsLostAsync`, `CommitAsync` behaves the same way.
- Automatic commits and the commit on close are ignored.

```csharp
using Dekaf.Testing;

var cluster = new InMemoryKafkaCluster();
var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
{
    GroupId = "orders-service",
    RebalanceListener = new MyRebalanceListener()
});
```

## Share consumer offset reset

Share groups start at `Latest` by default, matching Kafka. The first poll of each partition
persists the group's start offset, even when the poll returns no records. Later members and
polls reuse that offset. To replay records produced before the first poll, set
`InMemoryShareConsumerOptions.AutoOffsetReset` to `AutoOffsetReset.Earliest`.
For a timestamp lookback, use `AutoOffsetReset.ByDuration` and set `AutoOffsetResetDuration`.
An explicit policy applies to every member of the group and does not rewind initialized partitions.
The most recently configured explicit policy applies to partitions that have not yet been initialized.
Leaving the policy null preserves the group's existing policy.

`AddDekafInMemory` preserves the group ID, reset policy, retry policy and `SubscribeTo` topics configured through
`ShareConsumerBuilder`, including keyed and hosted registrations. The share consumer is subscribed when
it is resolved from the container. Builder registrations still require
bootstrap servers and a group ID, even though the in-memory client does not connect to a broker.
A registered `InMemoryShareConsumerOptions.MemberId` is preserved alongside these builder settings.

Subscribing a share consumer does not create a missing topic. You can create the topic later with the
partition count you need, and the consumer reads all its partitions. If the group polled before the topic
existed, it starts at the first record of the topic, whatever the reset policy.

## Dependency Injection

Use `AddDekafInMemory()` to replace producer, consumer, share consumer, and admin client registrations with in-memory doubles backed by one shared cluster:

```csharp
using Dekaf.Testing;

services.AddDekafInMemory(options =>
{
    options.DefaultPartitionCount = 3;
});
```

These `InMemoryKafkaClusterOptions` settings control the shared cluster:

| Option | Default | Effect |
| --- | --- | --- |
| `DefaultPartitionCount` | `1` | Number of partitions of an automatically created topic |
| `AutoCreateTopics` | `true` | Creates a missing topic on first use, for example when a producer sends to it. When `false`, `ProduceAsync` to a missing topic throws `ProduceException`. `FireAsync` throws `KafkaTimeoutException`, or passes it to the delivery handler, without waiting. Both exceptions have `ErrorCode.UnknownTopicOrPartition`. A name that Kafka does not allow is never created, whatever this option is set to: `ProduceAsync` throws `ProduceException` with `ErrorCode.InvalidTopicException`, the delivery handler gets the same exception, and `FireAsync` without a handler does not throw. Subscribing a share consumer never creates a topic |
| `ClusterId` | `"dekaf-in-memory"` | Cluster ID that the in-memory admin client returns |
| `DeliveryCountLimit` | `5` | Number of times a share group delivers a record before it stops redelivering it, like the broker's `group.share.delivery.count.limit`. The record then goes to the group's [dead-letter topic](consumer/share-consumers.md#testing), if one is set. Creating the cluster with a value below 1 throws `ArgumentOutOfRangeException` |

`DeliveryCountLimit` can be set only in an object initializer, not in the `AddDekafInMemory` callback. To change it, register the options after `AddDekafInMemory()`. The registered options replace those from the callback, so set every option the test needs on them:

```csharp
using Dekaf.Testing;

services.AddDekafInMemory();
services.AddSingleton(new InMemoryKafkaClusterOptions
{
    DefaultPartitionCount = 3,
    DeliveryCountLimit = 2
});
```

Consumers registered with `AddConsumer` or `AddConsumerService` keep these builder settings, including keyed and hosted registrations:

- the subscription from `SubscribeTo` or `SubscribeToPattern`
- the group ID and group instance ID
- the offset reset policy and its duration
- the offset commit mode, automatic offset storage and offset store timing
- the isolation level
- the retry policy for hosted services
- listeners added with `WithRebalanceListener(IRebalanceListener)` and `AddRebalanceListener`

Other builder settings, including deserializers and `IConsumerAwareRebalanceListener`, are not used. A consumer with a configured subscription joins its group when it is resolved from the container.

To override these settings in a test, register an `InMemoryConsumerOptions` before or after `AddDekafInMemory()`. Every consumer then uses those options instead of its builder settings, and you must call `Subscribe` yourself, because the builder's subscription is not applied either:

```csharp
using Dekaf.Consumer;
using Dekaf.Testing;

services.AddSingleton(new InMemoryConsumerOptions
{
    GroupId = "orders-test",
    AutoOffsetReset = AutoOffsetReset.Earliest
});
services.AddDekafInMemory();
```

Register `ISerializer<T>` and `IDeserializer<T>` in DI when your application uses custom payload types. Built-in Dekaf serializers are used automatically for common primitive types.

## Partitioning

Records produced without an explicit partition go where the real producer's default partitioner puts them: keyed records use Kafka-compatible Murmur2, so a key lands on the same partition as with `KafkaProducer` or the Java client. Records with a null or empty key rotate across partitions; the real producer uses sticky partitioning for them, so tests should not depend on their placement.

When your application configures a different partitioner, set the same one on the cluster options so tests see the same placement:

```csharp
var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
{
    Partitioner = new Murmur2RandomPartitioner()
});
```

The cluster calls `IPartitioner.Partition` only. It does not simulate producer batches or call batch callbacks. Configured `DefaultPartitioner` and `StickyPartitioner` instances can hash nonempty keys, but a record that needs their sticky selection throws `NotSupportedException`: null or empty keys, or any key when `ignoreKeys: true`. An explicit record partition bypasses the partitioner. Use a real broker to test sticky batch placement.

## Rejected records

The in-memory producer rejects the records that the real producer or a broker rejects, and does not store them:

- A record that needs a produce request above `InMemoryProducerOptions.MaxRequestSize` (1048576 bytes by default, as `ProducerOptions.MaxRequestSize`) fails with `ProduceException` and `ErrorCode.MessageTooLarge`. The size includes the request overhead, which depends on the topic name and the transactional ID.
- A record whose batch is larger than the topic's `max.message.bytes` (1048588 bytes by default) also fails with `MessageTooLarge`. To produce larger records, raise both limits.
- A record without a key fails with `KafkaException` and `ErrorCode.InvalidRecord` when the topic's `cleanup.policy` contains `compact`. An empty key is a key.

```csharp
var cluster = new InMemoryKafkaCluster();
cluster.CreateTopic("customers", configs: new Dictionary<string, string> { ["cleanup.policy"] = "compact" });
await using var producer = new InMemoryProducer<string, string>(
    cluster,
    new InMemoryProducerOptions { MaxRequestSize = 64 * 1024 });
```

Sizes are those of an uncompressed batch with one record, because the cluster does not compress or batch records.
The real producer sends several records in one batch, and the broker rejects the whole batch; in-memory only the
invalid record fails. `FireAsync` reports the failure to its delivery handler, and `ProduceAllAsync` throws it after
sending the other records. In a transaction, the failure makes the transaction abortable. A record that the broker
rejects still adds its partition to the transaction, so the abort writes a marker there. A dead-letter record that the
dead-letter topic rejects is not written, and the acknowledgement still succeeds.

With `AddDekafInMemory()`, register `InMemoryProducerOptions` to set the limit. The producer builder's
`WithMaxRequestSize` is not used.

## Admin and offsets

`InMemoryAdminClient` supports common unit-test operations such as creating, deleting, listing, and describing topics, altering/listing group offsets, deleting records, creating partitions, and listing offsets.

Deleting a topic also deletes the offsets that consumer groups committed for it, including offsets in a transaction that is still open. If the topic is created again, its groups start from their offset reset policy. As with a broker, a group that has no offsets left is still listed.

Sending offsets to a transaction creates the consumer group, and the group stays when the transaction aborts. Deleting the group, or its offset for a partition, also discards the matching offsets of open transactions. With `RequireStable`, a query for named partitions waits while any of them has an uncommitted offset. A query for all partitions waits only for partitions that already have a committed offset.

When a transaction commits its consumer group offsets, each partition keeps the offset that was sent last, as with a broker. The commit does not replace an offset that was committed after the transaction sent its own. With two open transactions, the order in which they commit does not matter.

`DescribeShareGroupsAsync` and `DescribeStreamsGroupsAsync` list the current members of a group:

- A missing group throws `GroupException` with `ErrorCode.GroupIdNotFound`, also when you request it together with existing groups.
- The state is `Stable` while the group has members and `Empty` after the last one leaves. Other broker states, such as `Assigning`, do not occur.
- Share group members report their subscribed topics and assigned partitions. Streams group members, created as `InMemoryStreamsGroupMember` with the same cluster, report their tasks and the values they sent, such as the process ID and task offsets.
- The client ID and client host are empty.

`DescribeShareGroupOffsetsAsync` and `ListShareGroupOffsetsAsync` return start offset and lag `-1`, without an error, for a requested partition that has no stored offset. As with a broker, this includes a missing group or topic.

`ListOffsetsAsync` honors `ListOffsetsOptions.IsolationLevel` and, like a broker:

- returns the timestamp of the matching record for `OffsetSpec.Timestamp` and `OffsetSpec.MaxTimestamp`, or offset and timestamp `-1` when no record matches.
- counts the control record that ends a transaction, so these queries can return an offset that consumers skip.
- returns `-1` for `MaxTimestamp` with `ReadCommitted` while the newest record is at or after the first open transaction.

`GetOffsetsForTimesAsync` on the in-memory consumer also counts control records.

Topic configuration overrides are stored in the shared `InMemoryKafkaCluster`, including configurations supplied when creating a topic:

- `DescribeConfigsAsync` returns the stored overrides with `ConfigSource.DynamicTopicConfig`. It does not include broker defaults.
- `AlterConfigsAsync` replaces all topic overrides. Omitted entries and entries with null values are removed.
- `IncrementalAlterConfigsAsync` applies `Set` and `Delete` while preserving unrelated overrides. `Set` requires a non-null value. List operations (`Append` and `Subtract`) are rejected with `ErrorCode.InvalidConfig`, without applying any changes to that resource, even with `ValidateOnly`.
- `AlterConfigsDetailedAsync` and `IncrementalAlterConfigsDetailedAsync` use the same configuration store and semantics, returning per-resource results. Both simple and detailed mutation APIs honor `ValidateOnly`: they validate without changing stored overrides.

Like a Kafka 4.4.0 broker, `CreateTopicsAsync`, `AlterConfigsAsync` and `IncrementalAlterConfigsAsync` reject a topic configuration with `ErrorCode.InvalidConfig`, also with `ValidateOnly`, and their detailed variants report the same error for that topic or resource:

- The name must be a topic configuration of Kafka 4.4.0. Names are case-sensitive, and removed configurations such as `message.format.version` are unknown. Deleting an unknown name with `IncrementalAlterConfigsAsync` succeeds.
- The value must parse as the configuration's type and be in its range or list of allowed values, for example a whole number of at least `-1` for `retention.ms`, `compact` and `delete` for `cleanup.policy`, or `CreateTime` and `LogAppendTime` for `message.timestamp.type`. Kafka trims the value first and ignores case only for `true` and `false`.
- The resulting overrides must be consistent: `min.compaction.lag.ms` cannot exceed `max.compaction.lag.ms`.
- `CreateTopicsAsync` rejects a null value.

A rejected topic is not created, and a rejected change leaves every override of that topic as it was. A configuration is checked before the topic's partitions and replicas, and before `AlterConfigsAsync` and `IncrementalAlterConfigsAsync` check that the topic exists. The error message gives Kafka's reason, for example `Invalid value abc for configuration retention.ms: Not a number of type LONG`. `InMemoryKafkaCluster.CreateTopic` does not check configurations, and later changes check only the overrides they add or change and the consistency rules that involve them.

The in-memory cluster accepts `remote.storage.enable=true`, as a broker with tiered storage enabled does, and applies that broker's other checks: such a topic needs `cleanup.policy=delete` or an empty policy, the local retention settings cannot exceed the total retention, and disabling remote storage requires `remote.log.delete.on.disable=true`. A broker without tiered storage rejects `remote.storage.enable=true`.

`ListConfigResourcesAsync` returns the resources that the cluster knows:

- every topic, with or without overrides.
- every group with a stored `share.isolation.level`. A group is no longer listed after you remove that setting.
- one `Broker` and one `BrokerLogger` entry for the in-memory broker, with the node ID that `DescribeClusterAsync` reports.

Set `ResourceTypes` to list only some types. `ClientMetrics` returns nothing, because the cluster does not store client metrics configuration. A type that Kafka cannot list, such as `Unknown`, throws `KafkaException` with `ErrorCode.UnsupportedVersion`.

For maintained create/alter/describe examples and assertions on changed overrides, see [InMemoryConfigTests](https://github.com/thomhurst/Dekaf/blob/main/tests/Dekaf.Tests.Unit/Testing/InMemoryConfigTests.cs). [InMemoryIncrementalConfigTests](https://github.com/thomhurst/Dekaf/blob/main/tests/Dekaf.Tests.Unit/Testing/InMemoryIncrementalConfigTests.cs) covers incremental operations, validation-only requests, and rejected list operations through both simple and detailed APIs.

Client quotas, delegation tokens and finalized feature levels are also stored in the cluster. Every admin client of the same `InMemoryKafkaCluster` sees them, also after the client that set them is disposed. They do not change how the cluster behaves: quotas, for example, never throttle a client.

Delegation tokens expire as on a broker. `ExpireDelegationTokenAsync` without a period deletes the token, and later calls for it throw `KafkaException` with `ErrorCode.DelegationTokenNotFound`. After an expiry with `TimeSpan.Zero`, or when its expiry time passes, the token is still listed, but renewing it or setting a new expiry throws `ErrorCode.DelegationTokenExpired`. The in-memory client never removes expired tokens by itself.

Like Kafka, `AlterClientQuotasAsync` rejects an invalid quota with `ErrorCode.InvalidRequest`, also with `ValidateOnly`:

| Entity | Quota | Value |
| --- | --- | --- |
| User, client ID, or both | `producer_byte_rate`, `consumer_byte_rate` | Whole number greater than 0 |
| User, client ID, or both | `request_percentage`, `controller_mutation_rate` | Number greater than 0, fractions allowed |
| IP address | `connection_creation_rate` | Whole number from 1 to 2147483647 |

An IP address cannot be combined with a user or client ID, and names cannot be empty. The in-memory cluster checks only the syntax of an IP entity, while Kafka also rejects host names that it cannot resolve. A rejected entity keeps its quotas, but the valid entities of the same call are still altered. `AlterClientQuotasDetailedAsync` returns the result of each entity. `DescribeClientQuotasAsync` rejects a filter that repeats an entity type, or that combines an IP address with another type.

`UpdateFeaturesAsync` accepts only features that are in `InMemoryKafkaClusterOptions.SupportedFeatures`, which is empty by default, so add a feature there before you update it:

```csharp
var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
{
    SupportedFeatures = new Dictionary<string, FeatureVersionRange>
    {
        ["share.version"] = new(0, 2)
    }
});
```

A level outside the supported range, a lower level with `FeatureUpgradeType.Upgrade`, and a higher level with a downgrade type fail with `ErrorCode.InvalidUpdateVersion`. If one update of a call fails, none is applied. Level 0 removes the feature from `FinalizedFeatures`. Kafka's additional rules for `metadata.version`, `kraft.version` and dependencies between features are not modeled.

Group configuration models only `share.isolation.level` (`read_committed` or `read_uncommitted`, defaulting to `read_uncommitted`); other group settings are ignored. Broker configuration is not modeled: `DescribeConfigsAsync` returns no entries for a broker and mutations are accepted as no-ops. Of the topic overrides, `message.timestamp.type`, `errors.deadletterqueue.group.enable`, `cleanup.policy` and `max.message.bytes` change how the cluster behaves ([Rejected records](#rejected-records)); others, such as retention settings, are only stored. Records are never compacted or deleted. With `message.timestamp.type=LogAppendTime`, records get the time of the append instead of the producer's timestamp. Changing the setting affects only new records. ACL and SCRAM APIs also remain no-ops or return empty results.

`ListOffsetsAsync` on the admin client, and `QueryWatermarkOffsetsAsync` and `SeekToTailAsync` on the consumer, throw `KafkaException` with `ErrorCode.LeaderNotAvailable` for a missing topic or partition, as the real clients do. They never create the topic, even when `AutoCreateTopics` is `true`.

The in-memory broker has one log directory, `in-memory`. `AlterReplicaLogDirsAsync` reports `ErrorCode.LogDirNotFound` for any other directory, and `ErrorCode.UnknownTopicOrPartition` for a missing topic or partition. `DescribeLogDirsAsync` leaves missing partitions out of the directory. Neither call creates the topic.

A missing topic or partition also fails in these calls, with the errors that the real clients report for Kafka 4.2 or later, but without the wait:

| Call | Result |
| --- | --- |
| Consuming from a manually assigned partition without a start position | `KafkaException` with `ErrorCode.LeaderNotAvailable`, or `ErrorCode.OffsetOutOfRange` with `AutoOffsetReset.None`. With a group ID, a missing topic gives `ErrorCode.UnknownTopicId` |
| Consuming from a manually assigned partition after a seek, or with a start offset | No record. `ConsumeSnapshotAsync` throws `KafkaException` with `ErrorCode.LeaderNotAvailable` |
| `CommitAsync` on the consumer, missing topic | `KafkaException` with `ErrorCode.UnknownTopicId`. No offset is committed |
| `CommitAsync` on the consumer, missing partition | `GroupException` with `ErrorCode.UnknownTopicOrPartition`. The offsets of existing partitions are committed |
| `SendOffsetsToTransactionAsync` | `KafkaTimeoutException`. The transaction stays usable and keeps the offsets of existing partitions. With `AutoCreateTopics`, a missing topic is created first. If nothing else reaches the cluster, `CommitAsync` throws `AbortableTransactionException` |
| `ElectLeadersAsync` on the admin client | Does not throw. The result of that partition has `ErrorCode.UnknownTopicOrPartition` |
| `AlterPartitionReassignmentsAsync` on the admin client | `KafkaException` with `ErrorCode.UnknownTopicOrPartition`, unless another partition in the call fails with an error that is not retriable |

Consuming, `CommitAsync` and these two admin calls never create the topic. Subscribing to a missing topic returns no record until the topic exists.

The in-memory cluster has one broker, with ID 0, and does not move replicas. `AlterPartitionReassignmentsAsync` throws `KafkaException` with `ErrorCode.InvalidReplicaAssignment` for any other broker, and with `ErrorCode.NoReassignmentInProgress` when you cancel a reassignment, because none is ever in progress.

Use Testcontainers or another real broker for protocol compatibility and integration coverage.

## Protocol capability regression tests

Physical-connection API negotiation has deterministic coverage for heterogeneous brokers,
reconnect generations, `ApiVersions` fallback, finalized-feature epochs, concurrent replacement,
and handshake disposal. Run the focused cross-platform suite with:

```bash
dotnet run --project tests/Dekaf.Tests.Unit/Dekaf.Tests.Unit.csproj \
  --framework net10.0 -- \
  --treenode-filter "/*/*/(KafkaConnectionCapabilitiesTests|KafkaConnectionCapabilityHandshakeTests)/*"
```

Run the capability creation and lookup benchmarks with:

```bash
dotnet run --configuration Release \
  --project tools/Dekaf.Benchmarks/Dekaf.Benchmarks.csproj -- \
  --filter "*ApiVersionNegotiationBenchmarks*"
```

The ready-connection send path performs an O(1), allocation-free packed-array lookup and no
network call. Mandatory negotiation adds one `ApiVersions` request/response round trip when a
physical connection is created. A broker that rejects v4 adds one v3 fallback round trip. Snapshot
creation happens once per physical connection generation and is measured separately from lookup.

The release integration matrix retains Kafka 4.0.2 as the compatibility floor and Kafka 4.4.0 as
the current release, with intermediate 4.1.2, 4.2.1 and 4.3.1 coverage. NativeAOT release gates cover the
4.0.2 floor and 4.4.0 current release.

## NativeAOT smoke validation

CI runs a `NativeAOT Smoke` pull-request job for the supported `linux-x64`
runtime. It publishes each smoke executable with `PublishAot=true` and
`TreatWarningsAsErrors=true`, then runs the published binary.

Run the same validation locally on Linux after installing the NativeAOT
toolchain:

```bash
sudo apt-get update && sudo apt-get install -y clang zlib1g-dev

dotnet publish tests/Dekaf.Tests.Aot/Dekaf.Tests.Aot.csproj \
  --configuration Release \
  --framework net11.0 \
  --runtime linux-x64 \
  --self-contained true \
  --output artifacts/aot/core \
  -p:PublishAot=true \
  -p:ContinuousIntegrationBuild=true \
  -p:TreatWarningsAsErrors=true
./artifacts/aot/core/Dekaf.Tests.Aot

dotnet publish tests/Dekaf.Tests.Aot.DependencyInjection/Dekaf.Tests.Aot.DependencyInjection.csproj \
  --configuration Release \
  --framework net11.0 \
  --runtime linux-x64 \
  --self-contained true \
  --output artifacts/aot/dependency-injection \
  -p:PublishAot=true \
  -p:ContinuousIntegrationBuild=true \
  -p:TreatWarningsAsErrors=true
./artifacts/aot/dependency-injection/Dekaf.Tests.Aot.DependencyInjection
```
