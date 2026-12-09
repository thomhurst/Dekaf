---
sidebar_position: 6
description: "Assign specific partitions directly instead of joining a consumer group, with manual offset management, seeking, and incremental assignment."
---

# Manual Partition Assignment

Instead of using consumer groups, you can manually assign specific partitions to a consumer. This gives you full control over which partitions are consumed.

## When to Use Manual Assignment

Manual assignment is useful when:

- You need to consume from specific partitions only
- You're implementing your own partition assignment logic
- You want to replay data from specific offsets
- You don't need consumer group coordination

## Assigning Partitions

Use `Assign` instead of `Subscribe`:

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    // No group ID needed for manual assignment
    .BuildAsync();

// Assign specific partitions
consumer.Partitions.Assign(
    new TopicPartition("my-topic", 0),
    new TopicPartition("my-topic", 1)
);

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    Console.WriteLine($"Partition {msg.Partition}: {msg.Value}");
}
```

## Assign with Starting Offsets

Specify where to start consuming:

```csharp
var first = new TopicPartition("my-topic", 0);
var second = new TopicPartition("my-topic", 1);

consumer.Partitions.Assign(first, second);
consumer.Positions.Seek(new TopicPartitionOffset("my-topic", 0, 100));  // Start at offset 100
consumer.Positions.Seek(new TopicPartitionOffset("my-topic", 1, 200));  // Start at offset 200
```

## Differences from Subscribe

| Feature | Subscribe (Consumer Group) | Assign (Manual) |
|---------|---------------------------|-----------------|
| Partition assignment | Automatic | Manual |
| Offset tracking | Per group | You manage |
| Rebalancing | Automatic | None |
| Scaling | Add consumers | You coordinate |
| Group ID | Required | Optional |

:::caution
Don't mix `Subscribe` and `Assign` on the same consumer. Use one or the other.
:::

## Managing Offsets Manually

With manual assignment, you're responsible for tracking offsets:

Manual assignment does not require a group ID, but Kafka offset commits do. A consumer built
without `WithGroupId(...)` must persist offsets in its own storage, as shown below. Calling either
`CommitAsync` overload without a group ID throws `InvalidOperationException`. If you want Kafka to
store offsets while retaining manual partition assignment, configure `WithGroupId(...)` before
building the consumer.

With a group ID, a manually assigned partition that has no explicit position (`Assign`, or
`IncrementalAssign` with a negative offset) starts from the group's committed offset, as in the
Java client and librdkafka. `AutoOffsetReset` applies only when the group has no committed offset
for that partition. A position set with `Seek` or a non-negative `IncrementalAssign` offset takes
precedence.

With a group ID and `OffsetCommitMode.Auto` (the default), the consumer also commits processed
offsets every `AutoCommitIntervalMs` and when it closes. Kafka rejects these commits while the group
has subscribed members. The consumer logs a warning, keeps consuming, and tries again at the next
interval. Use a separate group ID for manually assigned consumers.

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .BuildAsync();

// Load saved offsets from your storage
var savedOffsets = await LoadOffsetsFromDatabaseAsync();

var partitions = savedOffsets
    .Select(o => new TopicPartition(o.Topic, o.Partition))
    .ToArray();

consumer.Partitions.Assign(partitions);

foreach (var offset in savedOffsets)
{
    consumer.Positions.Seek(new TopicPartitionOffset(offset.Topic, offset.Partition, offset.Offset));
}

await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessAsync(msg);

    // Save offset to your storage
    await SaveOffsetAsync(msg.Topic, msg.Partition, msg.Offset + 1);
}
```

A later `Assign` replaces the assignment. Partitions that stay assigned keep their position and pause state, and continue after the last record returned.

## Incremental Assignment

Add or remove partitions without replacing the entire assignment:

```csharp
// Initial assignment
consumer.Partitions.Assign(new TopicPartition("my-topic", 0));

// Later, add partition 1
consumer.Partitions.IncrementalAssign(new[]
{
    new TopicPartitionOffset("my-topic", 1, 0)
});

// Remove partition 0
consumer.Partitions.IncrementalUnassign(new[]
{
    new TopicPartition("my-topic", 0)
});
```

Do not call these methods, or `Assign` and `Unassign`, from another thread while a read is pending: the read can throw. Cancel the read, wait for it to end, change the assignment, and start a new read. [Using a Consumer from Several Threads](basics.md#using-a-consumer-from-several-threads) has an example.

Both methods are manual assignment. They do not accept or release partitions that a consumer group assigns:

- `IncrementalAssign`, like `Assign`, replaces any subscription. A consumer that has joined its group leaves it, and the group moves its partitions to other members.
- `IncrementalUnassign` throws `InvalidOperationException` while the consumer is subscribed, because the group coordinator owns that assignment.

Do not call either method from a rebalance listener. With the KIP-848 protocol the consumer applies the coordinator's assignments itself. When you migrate code that called these methods from partitions-assigned or partitions-revoked handlers, remove those calls.

Assignment and seek methods mutate a live consumer and return `void`, so write them as sequential commands:

```csharp
// Before (invalid: Assign returns void)
// consumer.Assign(new TopicPartition("my-topic", 0))
//     .SeekToBeginning(new TopicPartition("my-topic", 0));

// After
consumer.Partitions.Assign(new TopicPartition("my-topic", 0));
consumer.Positions.SeekToBeginning(new TopicPartition("my-topic", 0));
```

## Seeking

With manual assignment, you can freely seek to any offset:

```csharp
consumer.Partitions.Assign(new TopicPartition("my-topic", 0));

// Seek to beginning
consumer.Positions.SeekToBeginning(new TopicPartition("my-topic", 0));

// Seek to end
consumer.Positions.SeekToEnd(new TopicPartition("my-topic", 0));

// Seek to specific offset
consumer.Positions.Seek(new TopicPartitionOffset("my-topic", 0, 12345));
```

Call `SeekToBeginning` or `SeekToEnd` without partitions to move every assigned partition:

```csharp
consumer.Positions.SeekToBeginning();
```

The call uses the partitions assigned at that time, and does nothing when none is assigned. In a partitions-assigned callback it includes the partitions that the callback announced. An empty array has the same meaning, so check the length of a computed list first if an empty list must not move anything.

## Unassigning

Remove all partition assignments:

```csharp
consumer.Partitions.Unassign();
```

## Complete Example: Partition Reader

```csharp
using Dekaf;

// Usage: Read messages 100-200 from partition 0
var reader = new PartitionReader();
await reader.ReadPartitionAsync(
    "localhost:9092",
    "my-topic",
    partition: 0,
    startOffset: 100,
    endOffset: 200,
    async msg => Console.WriteLine(msg.Value),
    cancellationToken
);

public class PartitionReader
{
    public async Task ReadPartitionAsync(
        string bootstrapServers,
        string topic,
        int partition,
        long startOffset,
        long? endOffset,
        Func<ConsumeResult<string, string>, Task> processor,
        CancellationToken ct)
    {
        await using var consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.None)
            .BuildAsync();

        var topicPartition = new TopicPartition(topic, partition);
        consumer.Partitions.Assign(topicPartition);
        consumer.Positions.Seek(new TopicPartitionOffset(topic, partition, startOffset));

        await foreach (var msg in consumer.ConsumeAsync(ct))
        {
            await processor(msg);

            // Stop if we've reached the end offset
            if (endOffset.HasValue && msg.Offset >= endOffset.Value)
            {
                break;
            }
        }
    }
}
```

## Complete Example: Multi-Partition Worker

```csharp
using Dekaf;

public class MultiPartitionWorker
{
    private readonly IKafkaConsumer<string, string> _consumer;
    private readonly ConcurrentDictionary<int, long> _offsets = new();

    public static async Task<MultiPartitionWorker> CreateAsync(string bootstrapServers)
    {
        var consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .BuildAsync();
        return new MultiPartitionWorker(consumer);
    }

    private MultiPartitionWorker(IKafkaConsumer<string, string> consumer) => _consumer = consumer;

    public async Task StartAsync(string topic, int[] partitions, CancellationToken ct)
    {
        // Load offsets from storage
        foreach (var partition in partitions)
        {
            var offset = await LoadOffsetAsync(topic, partition);
            _offsets[partition] = offset;
        }

        // Assign with loaded offsets
        var assignedPartitions = partitions
            .Select(p => new TopicPartition(topic, p))
            .ToArray();

        _consumer.Partitions.Assign(assignedPartitions);

        foreach (var assignedPartition in assignedPartitions)
        {
            _consumer.Positions.Seek(new TopicPartitionOffset(
                assignedPartition.Topic,
                assignedPartition.Partition,
                _offsets[assignedPartition.Partition]));
        }

        // Process messages
        await foreach (var msg in _consumer.ConsumeAsync(ct))
        {
            await ProcessAsync(msg);

            // Update local offset tracking
            _offsets[msg.Partition] = msg.Offset + 1;

            // Periodically save offsets
            if (msg.Offset % 100 == 0)
            {
                await SaveOffsetsAsync();
            }
        }

        // Save final offsets on shutdown
        await SaveOffsetsAsync();
    }

    private async Task SaveOffsetsAsync()
    {
        foreach (var (partition, offset) in _offsets)
        {
            await SaveOffsetAsync(partition, offset);
        }
    }

    private Task<long> LoadOffsetAsync(string topic, int partition) => Task.FromResult(0L);
    private Task SaveOffsetAsync(int partition, long offset) => Task.CompletedTask;
    private Task ProcessAsync(ConsumeResult<string, string> msg) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _consumer.DisposeAsync();
    }
}
```
