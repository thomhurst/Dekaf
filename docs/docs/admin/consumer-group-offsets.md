---
sidebar_position: 9
description: "Query complete consumer-group checkpoints, batch groups, and wait for transactionally stable offsets."
---

# Consumer group offsets

Query multiple groups with complete committed offsets, leader epochs, and application metadata:

```csharp
using Dekaf;
using Dekaf.Admin;

await using var admin = Kafka.CreateAdminClient()
    .WithBootstrapServers("localhost:9092")
    .Build();

var results = await admin.ListConsumerGroupOffsetsAsync(
    new Dictionary<string, ListConsumerGroupOffsetsSpec>
    {
        ["orders"] = new() { TopicPartitions = [new("orders", 0)] },
        ["payments"] = new() // All committed partitions
    },
    new ListConsumerGroupOffsetsOptions
    {
        RequireStable = true,
        TimeoutMs = 30_000
    },
    cancellationToken: default);
```

`TopicPartitions = null` fetches all committed partitions. An empty selection fetches none. Duplicate or invalid partitions are rejected before the query runs. Groups sharing a coordinator are batched when that coordinator supports multi-group OffsetFetch; older destinations receive individual requests. Each destination's capabilities determine the request version.

## Results and checkpoint reuse

Check `results[groupId].ErrorCode` for a group-level failure, then each partition result's `ErrorCode`. Successful partitions remain available alongside failed partitions or groups. A partition with `ErrorCode.None` and `Offset == null` has no committed offset; a failed lookup also has a null offset but carries its error code. A selected partition omitted from a malformed broker response is an error, not an absent commit.

A non-null `Offset` is a `TopicPartitionOffset` containing `Offset`, `LeaderEpoch`, and `Metadata`. It can be passed directly to `AlterConsumerGroupOffsetsAsync` or a transaction's `SendOffsetsToTransactionAsync`, preserving the checkpoint's epoch and application metadata.

`AlterConsumerGroupOffsetsAsync` and `AlterConsumerGroupOffsetsDetailedAsync` throw `ArgumentOutOfRangeException` for a negative offset and change no offset. An offset lookup by timestamp returns -1 when no record matches, so check its result first. To remove a committed offset, call `DeleteConsumerGroupOffsetsAsync`.

The original `ListConsumerGroupOffsetsAsync(string groupId, CancellationToken)` remains available and returns only committed `long` offsets. It omits absent commits and throws for lookup errors. Existing `IAdminClient` implementations remain compatible: the rich overload is an extension backed by the optional `IConsumerGroupOffsetQueryAdminClient` capability. Implementations without that capability throw `NotSupportedException` for the rich overload.

## Transactional stability

`RequireStable = false` returns the last committed checkpoint even if a transaction has newer offset commits pending. With `RequireStable = true`, Dekaf retries `UnstableOffsetCommit` until the transaction commits or aborts, or the operation's total timeout/cancellation budget expires. A commit exposes the new checkpoint; an abort leaves the previous checkpoint visible. Stability requires OffsetFetch v7 or newer; an unsupported destination fails with `BrokerVersionException`. Kafka defines this behavior in [OffsetFetch](https://github.com/apache/kafka/blob/trunk/clients/src/main/resources/common/message/OffsetFetchRequest.json) and exposes the same flag in its [admin options](https://kafka.apache.org/43/javadoc/org/apache/kafka/clients/admin/ListConsumerGroupOffsetsOptions.html).

`TimeoutMs` covers initialization, coordinator discovery, network operations, and all stability retries together. Expiry throws `KafkaTimeoutException`; caller cancellation throws `OperationCanceledException`. Completed groups are retained while pending groups are retried. A coordinator that moved or is still loading (`NotCoordinator`, `CoordinatorNotAvailable`, `CoordinatorLoadInProgress`) is retried until `TimeoutMs`. If only such groups are left when the time ends, the call returns the completed groups, and the last coordinator error for the others, instead of throwing. Other transient group or partition failures are retried up to three times and retain their final error codes in the result.

Pending transactional offsets use the stability polling interval without refreshing metadata or using up retries. While another group in the call is retried, they are read again with it. Transport failures are retried up to three times.

`Dekaf.Testing.InMemoryAdminClient`, including the `IAdminClient` registered by `AddDekafInMemory`, supports the rich overload. It preserves checkpoint metadata, leader epochs, absent commits, and partition errors. Both consumer and Streams offset queries honor `RequireStable`: selected partitions wait for all staged transactional offsets to commit or abort, within one timeout/cancellation budget. Fetch-all queries wait for pending offsets anywhere in the group; empty selections return immediately.

## Consumer group lag

`ListConsumerGroupLagAsync` joins each group's committed offsets with the partitions' end offsets, so monitoring, autoscaling, and health checks do not need to combine two admin calls themselves:

```csharp
using Dekaf.Protocol.Messages;

ConsumerGroupLagResult lag = await admin.ListConsumerGroupLagAsync(
    "orders",
    new ListConsumerGroupLagOptions { IsolationLevel = IsolationLevel.ReadCommitted });

foreach ((TopicPartition partition, ConsumerGroupPartitionLag info) in lag.Partitions)
{
    Console.WriteLine($"{partition}: committed {info.CommittedOffset}, end {info.EndOffset}, lag {info.Lag}");
}
```

Other overloads take several group IDs, or a `ListConsumerGroupOffsetsSpec` per group to select partitions, and return results in request order. The committed offsets of all groups come from one batched OffsetFetch per coordinator, and the end offsets of all their partitions from one ListOffsets request per partition leader.

- `IsolationLevel` picks the end offset: the high watermark for `ReadUncommitted` (the default), or the last stable offset for `ReadCommitted`. Use the level the group's consumers read with.
- `Lag` is `EndOffset - CommittedOffset`, never negative. It is null when the group has not committed an offset for a selected partition; `EndOffset` is still filled in.
- A group can keep an offset for a topic or partition that no longer exists. That partition reports `ErrorCode.UnknownTopicOrPartition` with null `EndOffset` and `Lag`, and the other partitions are unaffected. Group-level and partition lookup errors from the offset fetch are reported the same way, as with `ListConsumerGroupOffsetsAsync`. A non-retriable end-offset error for one partition, such as `ErrorCode.TopicAuthorizationFailed`, is also reported on that partition only.
- `RequireStable` and `TimeoutMs` behave as above; `TimeoutMs` covers both lookups.

The method is backed by the optional `IConsumerGroupLagAdminClient` capability, which `AdminClient` and `Dekaf.Testing.InMemoryAdminClient` implement. Other `IAdminClient` implementations throw `NotSupportedException`.
