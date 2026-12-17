---
sidebar_position: 3
description: "Offset commit modes, commit strategies, seeking, and inspecting committed offsets, so you can choose the right delivery guarantee."
---

# Offset Management

Offsets are how Kafka tracks where you left off. Get this wrong and you'll either lose messages or process them twice. Neither is fun.

## Understanding Offsets

Each message in a Kafka partition has a unique, sequential offset:

```
Partition 0: [msg@0] [msg@1] [msg@2] [msg@3] [msg@4] ...
                                       ^
                                   committed offset = 3
                                   (next read will be offset 3)
```

When you commit offset 3, you're saying "I've processed messages 0, 1, and 2. Start at 3 next time."

## Offset Commit Modes

Dekaf provides two modes for managing offsets, matching standard Apache Kafka's `enable.auto.commit` setting:

### Auto Mode (Default)

Offsets are automatically committed in the background:

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .WithOffsetCommitMode(OffsetCommitMode.Auto)
    .BuildAsync();

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    // Offset is automatically committed periodically
    ProcessMessage(msg);
}
```

**Pros:** Simple, no extra code needed — and safe by default
**Cons:** Duplicates are possible after failures; processing must be idempotent

:::info Dekaf's auto-commit default is at-least-once
Unlike Confluent.Kafka, a message's offset only becomes committable once your loop has
demonstrably moved past it — by requesting the next message. If your handler throws and the
exception exits the loop, the failed message is **not** committed and is redelivered after a
restart or rebalance. See [Delivery Semantics](delivery-semantics.md) for the full contract,
including the two caveats (catch-and-continue counts as processed; `break` leaves the last
message uncommitted unless you `CommitAsync()`).
Prefer stating the intent explicitly with `WithAtLeastOnceProcessing()`. For Confluent-style
at-most-once staging, use `WithAtMostOnceProcessing()`.
:::

### Auto-Commit with Manual Offset Store

Keep background auto-commit, but only let it commit offsets you have explicitly marked as
processed. This is the strict form of at-least-once: unlike the default, it survives
catch-and-continue, because acknowledgment is your explicit `StoreOffset` call rather than
loop progress.

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .WithAutoOffsetStore(false) // Auto-commit only commits explicitly stored offsets
    .BuildAsync();

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessMessageAsync(msg);  // Process first
    consumer.StoreOffset(msg);       // Then mark as safe to commit (no network call)
}
```

`StoreOffset` is a cheap in-memory operation; the background auto-commit loop batches the actual
network commits. If processing throws before `StoreOffset`, the message's offset is never staged
and it will be redelivered — even if you catch the exception and keep consuming.

A subscribed (group-managed) consumer commits stored offsets only for partitions it currently
owns, as Java's `commitSync()` does. An offset stored, or a `Seek` made, for a partition that a
rebalance has moved to another member is dropped instead of being committed over that member's
progress. `StoreOffset(result)` for a record fetched before its partition was revoked and
assigned back to this member is ignored too, since it belongs to the ended ownership. Once the
coordinator has revoked a partition, its revocation commit sends what was stored until then;
after that, `StoreOffset(result)` for the partition is ignored and later commits skip it until
the member's assignment is updated. Explicit
`CommitAsync(offsets)` and manually assigned consumers commit what you pass or store, unchanged.

:::caution
Offsets are positions, not per-message acknowledgements. Storing a later offset also commits
everything before it — if you skip a failed message and keep storing later offsets, the failed
message is still lost. To preserve it, stop consuming the partition, or route the failure to a
dead-letter topic before moving on.
:::

### Manual Mode

You control when offsets are committed by calling `CommitAsync()`:

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .WithOffsetCommitMode(OffsetCommitMode.Manual)
    .BuildAsync();

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessMessageAsync(msg);  // Process first
    await consumer.CommitAsync();    // Then commit
}
```

**Pros:** Commit after processing ensures at-least-once delivery
**Cons:** Slightly more code, some overhead from frequent commits

## Committing Offsets

### Commit All Consumed Offsets

```csharp
await consumer.CommitAsync();
```

This commits the current position for all assigned partitions - i.e., the offset of the next message to be consumed.

### Commit Specific Offsets

For fine-grained control, you can commit specific offsets:

```csharp
await consumer.CommitAsync(new[]
{
    new TopicPartitionOffset("my-topic", 0, 100),
    new TopicPartitionOffset("my-topic", 1, 50)
});
```

This is useful when you need to:
- Skip messages that failed processing
- Implement custom batching logic
- Coordinate commits with external systems

:::caution

Skipping by committing past a message is permanent for the consumer group — it will never be redelivered. If the message should be processed *eventually*, park it on a retry or dead-letter topic before committing, or pause the partition instead. See [Filtering Skips Messages Permanently](./linq-extensions.md#filtering-skips-messages-permanently).

:::

## Commit Strategies

### Commit After Each Message

Safest, but slowest:

```csharp
await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessAsync(msg);
    await consumer.CommitAsync();  // Network round-trip per message
}
```

### Commit in Batches

Applied directly to `KafkaConsumer.ConsumeAsync`, `.Batch(n)` defers automatic offset proof
until the next batch is requested. Commit after the whole batch succeeds to avoid a network
round-trip per record and to include the final batch when you break the loop:

```csharp
await foreach (var batch in consumer.ConsumeAsync(ct).Batch(100))
{
    foreach (var msg in batch)
    {
        await ProcessAsync(msg);
    }
    await consumer.CommitAsync();  // One commit per 100 messages
}
```

### Commit Periodically

Good for high-throughput:

```csharp
var lastCommit = DateTime.UtcNow;
var commitInterval = TimeSpan.FromSeconds(5);

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessAsync(msg);

    if (DateTime.UtcNow - lastCommit > commitInterval)
    {
        await consumer.CommitAsync();
        lastCommit = DateTime.UtcNow;
    }
}
```

## Observing Automatic Commits

In `Auto` mode the consumer sends commits itself. To measure them, for example with a
span per commit, pass an `IOffsetCommitObserver` to `WithCommitObserver`:

```csharp
var source = new ActivitySource("Orders");

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .WithCommitObserver(new CommitTracing(source))
    .BuildAsync();

sealed class CommitTracing(ActivitySource source) : IOffsetCommitObserver
{
    public object? OnCommitStarting(OffsetCommitObservation observation)
        => source.StartActivity($"commit {observation.Reason}");

    public void OnCommitCompleted(OffsetCommitObservation observation, object? state, Exception? exception)
    {
        if (state is not Activity activity)
            return;
        if (exception is not null)
            activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity.Dispose();
    }
}
```

The same observer type works for the commits `RunPartitionedAsync` sends; see
[Observing Runtime Commits](./partitioned-processing-api.md#observing-runtime-commits).
`OnCommitStarting` runs before each commit request and `OnCommitCompleted` runs once
after it, with the exception when it failed. The reason is `Periodic` for the
automatic commit, `Revoke` for the commit of revoked partitions during a rebalance,
and `Stop` for the commit on close. Each commit is observed once, including the
coordinator's own retries of retriable errors, so the measured duration covers them;
when an automatic commit fails and the consumer tries it again after a backoff, the
second attempt is observed as another commit. Commits you request with
`CommitAsync` are not observed. The observer cannot change what is committed: an
exception it throws is logged and the commit continues.

With `WithAutoOffsetStore(false)`, `CompletedRecordCount` is the number of offsets you
stored with `StoreOffset` or `StoreOffsets` for the committed partitions since the
previous successful commit of each, so storing once per processed record gives the
number of records the commit covers. It is a count of stores, not a difference of
offsets, so compacted offsets and transaction markers add nothing. When a commit fails,
the next commit of those partitions reports its count again. Your own `CommitAsync`
calls are not observed, but they do end the count for the stores they commit: a
`CommitAsync(offsets)` call ends a partition's count when it commits that partition's
stored offset or a later one. The count is read when a commit starts, so commits that
overlap, such as an automatic commit sent while a revoke commit or your own
`CommitAsync` call is still in flight, can each count the same stores.

With automatic offset storage, `CompletedRecordCount` is zero: the consumer stores
offsets itself, by default once per fetch rather than once per record, so it has no
record count to report.

## Checking Committed Offsets

```csharp
// Get committed offset for a partition
long? committed = await consumer.Positions.GetCommittedOffsetAsync(
    new TopicPartition("my-topic", 0)
);

// Fetch selected partitions in one OffsetFetch request. Values include leader epochs.
// Partitions with no committed offset are absent from the dictionary.
var committedOffsets = await consumer.GetCommittedOffsetsAsync(
    [
        new TopicPartition("my-topic", 0),
        new TopicPartition("my-topic", 1)
    ]
);

// Get current position (next offset to be consumed)
long? position = consumer.Positions.GetPosition(new TopicPartition("my-topic", 0));
```

`GetCommittedOffsetAsync` and `GetCommittedOffsetsAsync` ask the group coordinator on each call, so
they also return offsets that another consumer, a transaction or an admin client committed. Each call
is a network request: do not call them for each record.

`GetPosition` returns `null` until the partition has a real offset. That includes the time between
`SeekToBeginning` or `SeekToEnd` and the fetch that resolves the seek, so a position you read is
always safe to pass to `CommitAsync`. `CommitAsync` with explicit offsets rejects a negative offset,
a negative partition, or an empty topic with an `ArgumentException` before it sends anything.

## Checking Current Lag

For an assigned partition with an initialized position, use the cached query when a recent fetch
watermark is sufficient:

```csharp
var partition = new TopicPartition("my-topic", 0);
long? cachedLag = consumer.GetCurrentLag(partition);
```

`GetCurrentLag` performs no network I/O and allocates zero bytes. It returns `null` while the
partition is unassigned, before its position is initialized, or before an isolation-visible end
offset has been cached. It can also transiently return `null` when any assignment publication races
the cache read; retrying reads the newly published assignment snapshot. A completed assignment
change for another partition preserves this partition's cached lag. The end offset is the high
watermark for `ReadUncommitted` and the last stable offset for `ReadCommitted`; it is a snapshot
from the latest fetch or explicit query, so newly appended or newly committed records can make the
result stale.

`GetWatermarkOffsets` preserves a partition's last broker watermark after unassignment. The
snapshot remains observable until the consumer retains 256 newer unassigned snapshots; assigning
that partition again invalidates it immediately. This bounds cache growth for long-lived consumers
that sweep across many manual assignments. Call `QueryWatermarkOffsetsAsync` when a current broker
value is required.

Refresh the isolation-visible end offset when the caller needs a current broker value:

```csharp
long? currentLag = await consumer.QueryCurrentLagAsync(partition, ct);
```

The async query uses the consumer's isolation-aware `ListOffsets` path, supports cancellation, and
uses `DefaultApiTimeoutMs`. It returns `null` without network I/O when assignment or position data is
unavailable. Lag is clamped to zero when a seek or log truncation temporarily places the position
beyond the broker end offset. Dekaf's broker-backed and in-memory consumers expose this through
the optional `IConsumerLag` capability; custom wrappers can implement the capability without a
binary-breaking change to `IKafkaConsumer<TKey, TValue>`.

Lag is consumer-local runtime state. For topic-wide partition metadata—partition count, leaders,
replicas, and ISR—use `IAdminClient.DescribeTopicsAsync` instead of duplicating metadata inspection
on the consumer. Consumer-group membership is KIP-848-only; `enforceRebalance` remains intentionally
unsupported as documented in [Consumer Groups](./consumer-groups.md).

## Seeking to Offsets

Jump to a specific position:

```csharp
// Seek to specific offset
consumer.Positions.Seek(new TopicPartitionOffset("my-topic", 0, 100));

// Seek to beginning
consumer.Positions.SeekToBeginning(new TopicPartition("my-topic", 0));

// Seek to end
consumer.Positions.SeekToEnd(new TopicPartition("my-topic", 0));
```

With automatic offset storage (the default), the next commit includes the new position, even when no
record arrives after the seek. `SeekToBeginning` and `SeekToEnd` get their offset from the next read,
so a commit before that read keeps the group's committed offset for the partition. With automatic
offset storage off, a seek changes nothing that is committed: only offsets you store are.

### Tail and Finite Snapshots

`SeekToTailAsync` resolves an isolation-aware watermark and seeks to the final number of Kafka
**offsets**. The count is deliberately not a visible-record count: compacted records, aborted
transactions, and control batches occupy offsets but are not returned.

```csharp
var partition = new TopicPartition("my-topic", 0);

// Resolves max(low watermark, high watermark - 100) and applies the seek.
TopicPartitionOffset start = await consumer.SeekToTailAsync(partition, 100, ct);

// Captures the assigned partitions' ends once, then terminates at those bounds.
await foreach (var record in consumer.ConsumeSnapshotAsync(ct))
{
    await ProcessAsync(record, ct);
}
```

`ConsumeSnapshotAsync` starts at the consumer's current positions. It captures the current
assignment and each partition's isolation-aware end offset when enumeration begins. Records
appended afterward remain available to a later normal consume loop. Empty partitions finish
immediately; control batches, aborted transactions, compaction holes, and retention gaps advance
progress without being returned, so the snapshot cannot wait forever for a user-visible record
after its bound.

With `ReadCommitted`, the captured end is the last stable offset. Open transactions beyond it do
not delay completion, and aborted records plus transaction markers advance progress without being
returned.

Snapshot ordering is the normal consumer ordering: offsets increase within each partition, while
cross-partition order follows fetch arrival. Topic partitions added after capture are excluded. A
rebalance, manual assignment change, or pause-state change invalidates the snapshot and throws
`InvalidOperationException`; restart it after the consumer state stabilizes. Resume paused assigned
partitions before starting a snapshot. Cancellation bounds the wait; there is no implicit timeout.

The methods are exposed as extensions on `IKafkaConsumer<TKey, TValue>`. Dekaf's broker-backed and
in-memory consumers implement `IBoundedKafkaConsumer<TKey, TValue>`; custom consumer wrappers can
implement that capability to participate without breaking existing `IKafkaConsumer` implementations.

Seek and pause/resume operations mutate current consumer state and return `void`. Keep them as separate statements:

```csharp
// Before (invalid: Seek returns void)
// consumer.Seek(new TopicPartitionOffset("my-topic", 0, 100))
//     .Pause(new TopicPartition("my-topic", 0));

// After
consumer.Positions.Seek(new TopicPartitionOffset("my-topic", 0, 100));
consumer.Partitions.Pause(new TopicPartition("my-topic", 0));
```

### Seek by Timestamp

Find offsets for a specific time:

```csharp
var targetTime = DateTimeOffset.UtcNow.AddHours(-1);

var offsets = await consumer.Offsets.GetOffsetsForTimesAsync(new[]
{
    new TopicPartitionTimestamp("my-topic", 0, targetTime.ToUnixTimeMilliseconds())
});

foreach (var (tp, offset) in offsets)
{
    consumer.Positions.Seek(new TopicPartitionOffset(tp.Topic, tp.Partition, offset));
}
```

The result has an entry for every requested partition. If a partition has no leader, for example
because it does not exist or a leader election is in progress, the call retries and then throws a
`KafkaException` that names the partition.

The `TopicPartitionTimestamp(TopicPartition, DateTimeOffset)` overload also converts the time
to Unix milliseconds. One millisecond before the Unix epoch becomes `-1` (`Latest`), so seeking
to the returned offset skips the backlog. Two milliseconds before the epoch becomes `-2` (`Earliest`).

Reject calculated times when `targetTime < DateTimeOffset.UnixEpoch` before constructing the query.
For a full replay of retained records, request the first available offset explicitly with
`new TopicPartitionTimestamp(partition, TopicPartitionTimestamp.Earliest)`.

### Log Truncation Recovery

After broker failover, leader-epoch validation can report that a new leader's log ends before
records already prefetched from the previous leader. Dekaf clears stale buffered records for the
affected partition. When an automatic offset-reset policy is configured, Dekaf resumes from the
broker's precise divergence offset and logs a warning. Offsets from the truncated tail can therefore
appear again with different records; this is required to avoid silently skipping the replacement log.

With `AutoOffsetReset.None`, Dekaf throws `LogTruncationException` instead. Its
`TruncationOffsets` identify the first divergent offset and last common leader epoch for each
affected partition. Catch it, reconcile downstream state, then seek to the selected recovery offset.
Other `OffsetOutOfRange` handling continues to follow the configured auto-offset-reset policy.

## Delivery Semantics

The full contract — including exactly when an offset becomes committable and how Dekaf compares
to the Java and Confluent clients — lives on the
[Delivery Semantics](delivery-semantics.md) page. Summary:

| Mode | Semantics | Risk |
|------|-----------|------|
| Auto (defaults, = `WithAtLeastOnceProcessing()`) | At-least-once | May reprocess after failures; swallowed exceptions still commit |
| `WithAutoOffsetStore(false)` + `StoreOffset` after process | At-least-once (strict) | May reprocess on crash |
| `WithAtMostOnceProcessing()` | At-most-once | Loses messages whose processing failed |
| Manual (commit after process) | At-least-once | May reprocess on crash |
| Manual + External storage | Exactly-once | Most complex |

### Achieving Exactly-Once

True exactly-once requires coordinating offset commits with your output:

```csharp
// Using transactions
await using var transaction = producer.BeginTransaction();
await transaction.ProduceAsync("output", key, result);
var groupMetadata = consumer.ConsumerGroupMetadata;
// Check here that the consumer still owns the partitions in offsets
await transaction.SendOffsetsToTransactionAsync(offsets, groupMetadata);
await transaction.CommitAsync();

// Or with a database transaction
using var dbTransaction = await db.BeginTransactionAsync();
await SaveResultAsync(result, dbTransaction);
await SaveOffsetAsync(message.TopicPartitionOffset, dbTransaction);
await dbTransaction.CommitAsync();
```

A rebalance can move a partition while you process its messages.
[Rebalances During Processing](../producer/transactions.md#rebalances-during-processing) shows how to
check ownership before you send the offsets.

## Best Practices

1. **Make commits reflect completed processing** - the default already does this for sequential loops; add `WithAutoOffsetStore(false)` + `StoreOffset` after each successfully processed message when you catch exceptions and keep consuming, or use Manual mode

2. **Batch your commits** - committing after every message is slow

3. **Make processing idempotent** - then at-least-once becomes effectively exactly-once

4. **Don't commit before processing** - the offset says "I'm done with everything up to here"

5. **Handle rebalances** - a commit can fail because the consumer lost its partitions or its group membership changed; catch `GroupException` by `ErrorCode` and keep reading

```csharp
using Dekaf.Errors;
using Dekaf.Protocol;

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessAsync(msg);

    try
    {
        await consumer.CommitAsync();
    }
    catch (GroupException ex) when (ex.ErrorCode is
        ErrorCode.FencedMemberEpoch or ErrorCode.StaleMemberEpoch or ErrorCode.UnknownMemberId)
    {
        // Keep reading: the next read rejoins the group if the consumer is no longer a member
        _logger.LogWarning(ex, "Commit rejected after a group change; records can be delivered again");
    }
}
```

The rejected offsets are not committed. If the consumer lost the partitions, it also discards their
stored offsets and does not commit them later. The next owner of each partition, which can be this
consumer, starts from the last committed offset and reads the later records again, so processing
must be idempotent. The consumer rejoins the group when it reads again.

After partitions are lost, and until the consumer rejoins, the two overloads behave differently:

| Call | Result |
| --- | --- |
| `CommitAsync()` | Returns without an error and commits nothing, because the stored offsets were discarded. It can still throw `GroupException` when the partitions are lost while the commit is in progress. |
| `CommitAsync(offsets)` | Throws `GroupException` with `FencedMemberEpoch`. Before the consumer detects the loss, the broker can reject the commit with `UnknownMemberId` or `StaleMemberEpoch` instead. |

A `CommitAsync()` that returns is therefore not proof that the records you processed were committed.
To react to the loss itself, implement
[`OnPartitionsLostAsync`](consumer-groups.md#rebalance-listener).
