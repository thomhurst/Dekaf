---
description: "Translate consumer group offsets between clusters mirrored by MirrorMaker 2 to resume consumers after a disaster-recovery failover."
---

# MirrorMaker 2 Offset Translation

When MirrorMaker 2 replicates a topic to another cluster, the copy has different offsets: the target topic can start later, skip records that were already deleted, or hold transaction markers in other places. A consumer group that fails over to the target cluster therefore cannot reuse its committed offsets. `Dekaf.Mirroring` reads the records MirrorMaker 2 keeps for this purpose and translates a group's offsets, so the consumers can resume on the target cluster near where they stopped.

```bash
dotnet add package Dekaf.Mirroring
```

The package depends only on `Dekaf` and adds nothing to the core client.

## How MirrorMaker 2 tracks offsets

MirrorMaker 2 writes two internal topics:

| Topic | Cluster | Content |
|---|---|---|
| `mm2-offset-syncs.<target>.internal` | source | Pairs of source and target offsets of replicated records |
| `mm2-offset-syncs.<source>.internal` | target, instead of the row above, with `offset-syncs.topic.location = target` | The same offset syncs, named after the source cluster |
| `<source>.checkpoints.internal` | target | Each consumer group's committed offsets, translated to the target cluster |

MirrorMaker 2 writes checkpoints only for groups that match its `groups` filter, every `emit.checkpoints.interval.seconds`. Offset syncs cover every replicated partition, so you can translate the offsets of any group from them, but you need the source cluster to read the group's committed offsets.

## Fail over to the target cluster

In a disaster, the source cluster may be unreachable. Read the checkpoints on the target cluster, write the offsets to the group there, then start the consumers:

```csharp
await using KafkaClient target = Kafka.Connect("target-broker:9092");
IMirrorClient mirror = target.CreateMirrorClient();

// Offsets of the group's source-cluster commits, translated by MirrorMaker 2. Keys are the
// replicated topic partitions on the target cluster, for example "us-west.orders".
IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> remoteOffsets =
    await mirror.RemoteConsumerOffsetsAsync("order-processor", sourceClusterAlias: "us-west");

// The group must have no active members on the target cluster.
await using IAdminClient admin = target.CreateAdminClient().Build();
await admin.AlterConsumerGroupOffsetsAsync("order-processor", remoteOffsets.Values);

await using IKafkaConsumer<string, string> consumer = await target
    .CreateConsumer<string, string>("order-processor")
    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
    .BuildAsync();
consumer.Subscribe("us-west.orders");
```

Partitions that have no checkpoint are absent from the result, and `AlterConsumerGroupOffsetsAsync` leaves their target-cluster commits unchanged. The consumer resumes such a partition from its existing commit on the target cluster, and uses its `AutoOffsetReset` policy only when the partition has no valid commit there (none, or one outside the partition's current offset range). Check partitions missing from the result for existing commits (`ListConsumerGroupOffsetsAsync`), and reset any that are stale.

To resume without a consumer group, seek instead of committing:

```csharp
consumer.IncrementalAssign(remoteOffsets.Values);
```

MirrorMaker 2 can also commit translated offsets to the target cluster itself (`sync.group.offsets.enabled = true`). Use `Dekaf.Mirroring` when you want to control when the offsets are applied, translate groups that MirrorMaker 2 does not sync, or check the offsets before a failover.

## Planned migration from the source cluster

While both clusters are up, translate a group's current committed offsets from the offset syncs on the source cluster. This uses the group's latest commit rather than the last checkpoint:

```csharp
await using KafkaClient source = Kafka.Connect("source-broker:9092");
IMirrorClient mirror = source.CreateMirrorClient();

MirroredConsumerGroupOffsets result = await mirror.TranslateConsumerGroupOffsetsAsync(
    "order-processor", sourceClusterAlias: "us-west", targetClusterAlias: "us-east");

foreach ((TopicPartition partition, OffsetTranslation translation) in result.Untranslated)
{
    Console.WriteLine($"{partition}: {translation.Status}");
}

await using KafkaClient target = Kafka.Connect("target-broker:9092");
await using IAdminClient admin = target.CreateAdminClient().Build();
await admin.AlterConsumerGroupOffsetsAsync("order-processor", result.Offsets.Values);
```

Stop the group's consumers on the source cluster first. Otherwise the group keeps committing there after the offsets are read.

To translate offsets you hold yourself, for example offsets stored in a database, read the offset syncs and translate each one:

```csharp
// On the source cluster, name the target cluster. When MirrorMaker 2 stores the offset syncs on the
// target cluster (offset-syncs.topic.location = target), connect to the target and name the source.
OffsetSyncHistory syncs = await mirror.ReadOffsetSyncsAsync(otherClusterAlias: "us-east");
OffsetTranslation translation = syncs.Translate(new TopicPartition("orders", 0), 1_250);
if (translation.IsTranslated)
{
    long targetOffset = translation.DownstreamOffset;
}
```

## Approximation and staleness

A translated offset is approximate. Dekaf uses the same rule as MirrorMaker 2:

- An offset with an offset sync for exactly that offset translates exactly (`OffsetTranslationStatus.Exact`).
- Any other offset translates to one past the target offset of the nearest preceding offset sync (`AfterSync`). This is never after the true position, so a consumer that resumes there skips no record, but it can receive again records that it already processed on the source cluster. Make processing idempotent, or deduplicate, if that matters.
- An offset before the oldest known offset sync cannot be translated (`BeforeOldestSync`). MirrorMaker 2 compacts the offset-syncs topic and writes syncs sparsely under load (`offset.lag.max`), so only recent offsets translate precisely, and offsets of a group that has fallen far behind may not translate at all.
- A partition with no offset sync cannot be translated (`NoSync`): the topic is not replicated, MirrorMaker 2 has not replicated a record of it yet, or the offset-syncs topic belongs to another flow.

Every result is a snapshot. Checkpoints lag the group's commits by up to `emit.checkpoints.interval.seconds` plus the replication lag, and MirrorMaker 2 keeps replicating after you read. After a failover, the records that the source cluster had not yet replicated are not on the target cluster at all.

Other boundaries:

- **Truncation and recreated topics.** When an offset sync moves backwards on either cluster, the earlier syncs of that partition no longer describe the logs and are discarded, so older offsets become `BeforeOldestSync`.
- **Retention.** If the target cluster has deleted the records at a translated offset, the consumer resets by its `AutoOffsetReset` policy.
- **Partition expansion.** A partition added on the source cluster translates once MirrorMaker 2 has created it on the target and replicated a record of it.
- **Two clusters, two failures.** Every call reads one cluster. Translate from checkpoints on the target cluster when the source cluster is down, and pass a `CancellationToken` to bound calls to a cluster that does not respond.

## Replication policies

The names of replicated and internal topics come from MirrorMaker 2's replication policy. Pass the policy the deployment uses:

```csharp
// replication.policy.separator = _
IMirrorClient underscore = target.CreateMirrorClient(new DefaultReplicationPolicy("_"));

// replication.policy.class = org.apache.kafka.connect.mirror.IdentityReplicationPolicy
IMirrorClient identity = target.CreateMirrorClient(new IdentityReplicationPolicy(sourceClusterAlias: "us-west"));
```

`DefaultReplicationPolicy` and `IdentityReplicationPolicy` follow MirrorMaker 2's classes of the same names, including `replication.policy.internal.topic.separator.enabled`. Implement `IReplicationPolicy` for a custom policy.

## Topology

The heartbeats topics show which clusters replicate to a cluster, as MirrorMaker 2's `RemoteClusterUtils` does:

```csharp
IReadOnlySet<string> upstream = await mirror.UpstreamClustersAsync();
int hops = await mirror.ReplicationHopsAsync("us-west");
IReadOnlySet<string> checkpointTopics = await mirror.CheckpointTopicsAsync();
```

`ReplicationHopsAsync` returns `-1` when the cluster does not replicate to this one.

## Wire format

`MirrorRecordSerializer` reads and writes the offset-syncs and checkpoints records, for tools and tests that process them directly. A record in another format throws `MirrorRecordFormatException`, which usually means a wrong topic name.
