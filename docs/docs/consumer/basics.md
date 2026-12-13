---
sidebar_position: 1
description: "Create a consumer, subscribe to topics, and process records with await foreach, including auto offset reset, error handling, and graceful shutdown."
---

# Consumer Basics

The consumer reads messages from Kafka topics. We use `IAsyncEnumerable` so you can process messages with a simple `await foreach` loop.

This page covers the standard Kafka consumer: partition-based, ordered, offset-tracked. Dekaf also ships a [share consumer (KIP-932)](./share-consumers) for queue-style workloads — see the [comparison](./share-consumers#consumer-or-share-consumer) if you're unsure which fits.

## Creating a Consumer

Use the fluent builder API:

```csharp
using Dekaf;

await using var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-consumer-group")
    .BuildAsync();
```

The type parameters `<TKey, TValue>` define the expected key and value types.

For services with multiple Kafka clients, create a root client once and build consumers from it. Bootstrap servers, TLS/SASL, and memory budgeting are owned by the root; group IDs and subscription settings stay on the consumer builder.

```csharp
await using var kafka = Kafka.Connect("localhost:9092");

await using var consumer = await kafka.CreateConsumer<string, string>("my-consumer-group")
    .SubscribeTo("my-topic")
    .BuildAsync();
```

## Subscribing to Topics

Before consuming, subscribe to one or more topics. Subscribing requires a group ID, because the consumer group assigns the partitions. Without `WithGroupId(...)`, `Subscribe` throws `InvalidOperationException`, and so does building a consumer that uses `SubscribeTo`. To read partitions without a group, use [manual assignment](./manual-assignment.md).

```csharp
using Dekaf;

// Single topic
consumer.Subscribe("my-topic");

// Multiple topics
consumer.Subscribe("topic1", "topic2", "topic3");

// Using the builder
var subscribedConsumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .SubscribeTo("my-topic")  // Subscribe during build
    .BuildAsync();
```

A later `Subscribe` replaces the subscription. Topics that stay subscribed continue after the last record returned, and no more records of removed topics are returned.

Consumer mutation methods are commands and return `void`. Keep live consumer operations as separate statements:

```csharp
// Before (invalid: Subscribe returns void)
// consumer.Subscribe("my-topic").Pause(new TopicPartition("my-topic", 0));

// After
consumer.Subscribe("my-topic");
consumer.Partitions.Pause(new TopicPartition("my-topic", 0));
```

## Consuming Messages

The primary way to consume is with `await foreach`:

```csharp
await foreach (var message in consumer.ConsumeAsync(cancellationToken))
{
    Console.WriteLine($"Key: {message.Key}");
    Console.WriteLine($"Value: {message.Value}");
    Console.WriteLine($"Topic: {message.Topic}");
    Console.WriteLine($"Partition: {message.Partition}");
    Console.WriteLine($"Offset: {message.Offset}");
    Console.WriteLine($"Timestamp: {message.Timestamp}");
}
```

The loop continues until the cancellation token is triggered or an error occurs. Cancel the token to unblock an in-flight fetch and stop the consume loop.

## ConsumeResult Properties

Each message gives you access to:

| Property | Type | Description |
|----------|------|-------------|
| `Key` | `TKey?` | The deserialized message key |
| `Value` | `TValue` | The deserialized message value |
| `Topic` | `string` | The topic name |
| `Partition` | `int` | The partition number |
| `Offset` | `long` | The offset within the partition |
| `Timestamp` | `DateTimeOffset` | When the message was produced |
| `TimestampType` | `TimestampType` | Whether timestamp is create time or log append time |
| `Headers` | `IReadOnlyList<Header>` | Message headers (empty when the record has none; never null) |
| `LeaderEpoch` | `int?` | The leader epoch (for exactly-once) |

## Consuming a Single Message

For polling-style consumption:

```csharp
var message = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cancellationToken);

if (message != null)
{
    ProcessMessage(message);
}
else
{
    Console.WriteLine("No message received within timeout");
}
```

## Auto Offset Reset

When a consumer starts with no committed offset, `AutoOffsetReset` determines where to begin:

```csharp
using Dekaf;

var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .WithAutoOffsetReset(AutoOffsetReset.Earliest)  // Start from beginning
    .BuildAsync();

var recentConsumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("recent-only")
    .WithAutoOffsetResetByDuration(TimeSpan.FromHours(24))
    .BuildAsync();
```

| Value | Behavior |
|-------|----------|
| `Earliest` | Start from the oldest available message |
| `Latest` | Start from new messages only (default) |
| `None` | Throw an exception if no offset is committed |
| `ByDuration` | Start from the first offset at or after `DateTimeOffset.UtcNow - duration` |

### Protecting newly expanded partitions

KIP-1327 lets the group coordinator classify partitions that a topic gains, so the consumer can
apply a separate reset policy to them. This avoids the blind window where a `Latest` consumer would
otherwise skip records written before it discovers the new partition.

:::caution
KIP-1327 is not in any released Kafka version yet; Kafka 4.4.0 ships `ConsumerGroupHeartbeat`
v0-1 only. Until a release ships it, Dekaf does not negotiate `ConsumerGroupHeartbeat` v2 and
newly expanded partitions use the base policy.
:::

You can configure the policy now; it takes effect once Dekaf enables the KIP for a broker release
that ships it:

```csharp
var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("live-orders")
    .WithAutoOffsetReset(AutoOffsetReset.Latest) // Skip history predating the group
    .WithAutoOffsetResetNewPartitions(AutoOffsetReset.Earliest) // Read all hot expansion data
    .BuildAsync();
```

The new-partition policy is optional and supports `Earliest`, `Latest`, and `ByDuration` (through
`WithAutoOffsetResetNewPartitionsByDuration`). Committed offsets always win. If a committed offset
becomes out of range, the base policy is used. Brokers that do not send the classification leave
Dekaf on the base policy. The option requires group subscription and is rejected for manual
assignment.

## Error Handling

Wrap your consume loop in try-catch:

```csharp
try
{
    await foreach (var message in consumer.ConsumeAsync(ct))
    {
        try
        {
            await ProcessAsync(message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process message at offset {Offset}", message.Offset);
            // Decide: continue, break, or rethrow
        }
    }
}
catch (OperationCanceledException)
{
    _logger.LogInformation("Consumer cancelled");
}
catch (ConsumeException ex)
{
    _logger.LogError(ex, "Consume error: {Reason}", ex.Message);
}
```

When a consume call throws a `KafkaException` whose `IsFatal` is `true`, the consumer has stopped
fetching for good, after an authentication, authorization or other non-retriable fetch failure,
and every later consume call throws the same error. Dispose the consumer and create a new one.
Any other error leaves the consumer usable.

:::caution Catching an exception still acknowledges the message
Dekaf's default is at-least-once: a message that makes your handler **throw out of the loop**
is not committed and is redelivered after a restart or rebalance. But the loop cannot see
inside your `catch` — if you log-and-continue like above, the next loop iteration counts the
failed message as processed and its offset is committed within the auto-commit interval
(5 seconds by default). The message is then never redelivered.

If you need to catch exceptions and keep consuming *without* losing failed messages, disable
auto offset store and store offsets only after processing succeeds (see the complete example
below), or switch to [manual commits](offset-management.md). The full contract is on the
[Delivery Semantics](delivery-semantics.md) page.
:::

## Graceful Shutdown

Always dispose the consumer properly:

```csharp
using Dekaf;

await using var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("my-group")
    .SubscribeTo("my-topic")
    .BuildAsync();

using var cts = new CancellationTokenSource();

// Handle shutdown signals by cancelling the consume token
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await foreach (var msg in consumer.ConsumeAsync(cts.Token))
    {
        await ProcessAsync(msg);
    }
}
catch (OperationCanceledException)
{
    // Expected on shutdown
}

// Consumer.DisposeAsync() is called by await using:
// - Commits pending offsets (if auto-commit enabled)
// - Leaves the consumer group
// - Closes connections
```

## Pausing and Resuming

Temporarily stop consuming from specific partitions:

```csharp
// Pause consumption from a partition
consumer.Partitions.Pause(new TopicPartition("my-topic", 0));

// Check what's paused
var paused = consumer.Partitions.Paused;

// Resume
consumer.Partitions.Resume(new TopicPartition("my-topic", 0));
```

This is useful for backpressure - if your processing can't keep up, pause some partitions.

`Pause` stops new fetches and suppresses records already present in Dekaf's pending or
prefetch buffers for `ConsumeOneAsync`, `ConsumeAsync`, `ConsumeBatchAsync`, and
`ConsumeRawBatchAsync`.
Buffered records are retained: `Resume` delivers them with their original offsets and
in their original per-partition order. Other assigned partitions continue consuming.
A rebalance or explicit unassignment is different: records buffered for partitions no
longer assigned may be discarded.

Pause is applied at the record-delivery boundary. If `Pause` races a consume operation
whose final internal delivery check has already completed, that one in-progress record
may still reach the caller; the next record (or next record from an already-returned
batch) is suppressed until `Resume`.

When pause wins the final delivery check after deserialization or interceptor execution,
Dekaf replays the suppressed record after resume. Deserializers and consume interceptors
must tolerate running more than once for that record.

## Using a Consumer from Several Threads

A consumer supports one read at a time. Only some calls are safe from another thread while a read
is pending, which means that `ConsumeOneAsync`, or the next step of an `await foreach` over a
consume method, has not completed.

| | Calls |
|---|---|
| Safe during a read | `Pause`, `Resume`, `StoreOffset`, `StoreOffsets`, `CommitAsync(offsets)`, `GetCommittedOffsetAsync`, `GetCommittedOffsetsAsync`, `GetPosition`, `GetCurrentLag`, `QueryCurrentLagAsync`, `GetOffsetsForTimesAsync`, `GetWatermarkOffsets`, `QueryWatermarkOffsetsAsync`, and properties such as `Assignment` and `Paused` |
| Not safe during a read | Another read, `Subscribe`, `SubscribePattern`, `Unsubscribe`, `Assign`, `Unassign`, `IncrementalAssign`, `IncrementalUnassign`, `Seek`, `SeekToBeginning`, `SeekToEnd`, `SeekToTailAsync`, `CommitAsync()` without offsets, `CloseAsync`, `DisposeAsync` |

`GetPosition` and the lag calls do not change the consumer. During a read, they count a record that
your application is still processing as consumed.

The unsafe calls use the fetched records that the read uses, so the read can throw
`ObjectDisposedException` or `InvalidOperationException`.

The body of an `await foreach` loop runs between reads, so it can make any of these calls except
another read. Await the call before the next iteration.

To make an unsafe call from another thread, such as a change to the assignment, cancel the read,
wait for it to end, make the call, and start a new read:

```csharp
var readCts = new CancellationTokenSource();
var reading = ReadAsync(readCts.Token);

// Later, from another thread: end the read first.
readCts.Cancel();
await reading;
readCts.Dispose();

consumer.Partitions.IncrementalUnassign([new TopicPartition("my-topic", 0)]);

readCts = new CancellationTokenSource();
reading = ReadAsync(readCts.Token);

async Task ReadAsync(CancellationToken readToken)
{
    try
    {
        await foreach (var message in consumer.ConsumeAsync(readToken))
        {
            await ProcessAsync(message);
        }
    }
    catch (OperationCanceledException) when (readToken.IsCancellationRequested)
    {
        // The read was cancelled to change the assignment.
    }
}
```

Records that were fetched but not delivered stay in the consumer, and the new read returns them if
their partition is still assigned.

[Rebalance callbacks](consumer-groups.md#when-callbacks-run) run inside a read, never while your
code is between reads. Every [call on `IRebalanceConsumer`](consumer-groups.md#calls-from-a-callback)
is safe there, and so are the same calls on the consumer itself. The other unsafe calls in the table
stay unsafe in a callback.

## Batch offset checkpoints

Typed `ConsumeBatchAsync` and raw `ConsumeRawBatchAsync` batches expose
`TryGetNextOffset(out TopicPartitionOffset checkpoint)`. Capture the value after processing
succeeds and before advancing or disposing the outer batch enumerator. The value includes the
next offset and its leader epoch, owns no pooled memory, and can be retained after the batch expires.

With `OffsetCommitMode.Manual`, commit the captured checkpoint explicitly:

```csharp
await foreach (var batch in consumer.ConsumeBatchAsync(cancellationToken))
{
    foreach (var record in batch)
        await ProcessAsync(record, cancellationToken);

    if (batch.TryGetNextOffset(out var checkpoint))
        await consumer.CommitAsync([checkpoint], cancellationToken);
}
```

For a transactional consume/process/produce pipeline, initialize a transactional producer first,
then send the checkpoint with the output transaction. Use the input consumer's group metadata:

```csharp
await foreach (var batch in consumer.ConsumeBatchAsync(cancellationToken))
{
    await using var transaction = producer.BeginTransaction();
    foreach (var record in batch)
    {
        await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "processed",
            Key = record.Key,
            Value = record.Value
        }, cancellationToken);
    }

    // Read the metadata before the checkpoint
    var groupMetadata = consumer.ConsumerGroupMetadata;
    if (groupMetadata is null || !batch.TryGetNextOffset(out var checkpoint))
        continue; // The partition has moved, or there is no progress: disposal aborts the transaction

    await transaction.SendOffsetsToTransactionAsync([checkpoint], groupMetadata, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
}
```

Keep that order. If a rebalance moves the partition during processing, either the capture returns
`false` or the broker rejects the older metadata, so two consumers cannot commit the same records. See
[Rebalances During Processing](../producer/transactions.md#rebalances-during-processing).

The same capture method applies to raw batches; process or copy borrowed bytes before advancing
the outer enumerator. Checkpoint capture neither stores offsets nor proves application success.
Do not commit a captured value if processing failed or the consumer no longer owns that partition.

- Before this window advances, capture returns `false`.
- Partial enumeration covers only delivered or deliberately filtered records, never the undisclosed
  remainder. `MaxPollRecords` stops checkpoint advancement before the buffered next record.
- Full enumeration includes trailing compacted offsets, control records, and aborted transactions.
  A control-only window can therefore expose a checkpoint despite yielding zero records. An empty
  fetch or EOF notification alone does not create progress.
- Pause retains already consumed progress. Seek, revocation, pooled-buffer disposal, or requesting
  another outer batch invalidates further capture from the old batch. Previously captured values
  remain snapshots; they do not authorize committing after assignment changes.

## Accessing Metadata

```csharp
// Current subscription
IReadOnlySet<string> topics = consumer.Subscription;

// Current assignment (partitions being consumed)
IReadOnlySet<TopicPartition> partitions = consumer.Partitions.Assignment;

// Consumer's member ID in the group
string? memberId = consumer.MemberId;
```

## Inspecting a Built Consumer's Configuration

When builder callbacks you do not control configure a consumer, for example a host framework's,
check what they set through `IConsumerConfigurationInfo`. Dekaf's consumers implement it. It
exposes non-secret settings only: credentials and authentication settings are not available.

```csharp
var info = (IConsumerConfigurationInfo)consumer;
if (info.GroupId is not null || info.HasInterceptors || info.HasRecordFilter)
{
    throw new InvalidOperationException("Expected a group-less consumer without interceptors or filters.");
}

IReadOnlyList<string> bootstrapServers = info.BootstrapServers;
```

`IAdminClientConfigurationInfo` does the same for an admin client: bootstrap servers or
controllers, client id, and whether metadata lookups may auto-create topics.

## Complete Example

This example processes orders with strict at-least-once semantics: automatic offset storage is
disabled, offsets are stored only after processing succeeds, and a processing failure stops the
consumer instead of skipping the order — so the failed order is redelivered on restart rather
than being silently committed away. Background auto-commit still handles the actual commits.

The explicit `StoreOffset` pattern is stricter than Dekaf's (already at-least-once) default:
it keeps failed orders safe even when an exception is caught somewhere and the loop continues,
because nothing is committed without your explicit acknowledgment.

```csharp
using Dekaf;

public class OrderConsumer : BackgroundService
{
    private readonly ILogger<OrderConsumer> _logger;

    public OrderConsumer(ILogger<OrderConsumer> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var consumer = await Kafka.CreateConsumer<string, Order>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("order-processor")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithAutoOffsetStore(false) // Only commit offsets we explicitly store
            .SubscribeTo("orders")
            .BuildAsync();

        _logger.LogInformation("Order consumer started");

        try
        {
            await foreach (var message in consumer.ConsumeAsync(stoppingToken))
            {
                _logger.LogInformation(
                    "Processing order {OrderId} from partition {Partition}",
                    message.Key,
                    message.Partition
                );

                try
                {
                    await ProcessOrderAsync(message.Value, stoppingToken);

                    // Mark this offset as safe to commit only after processing succeeded
                    consumer.StoreOffset(message);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process order {OrderId}", message.Key);
                    // Offset not stored: rethrow so the failure isn't silently
                    // swallowed. By default this stops the host process; pair it
                    // with a process supervisor (systemd, Kubernetes, container
                    // restart policy) so the service restarts and the order is
                    // redelivered. Do NOT swallow and continue — storing any later
                    // offset would commit past this one and lose it. If you must
                    // keep consuming, dead-letter the failed order first.
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Order consumer stopping");
        }
    }

    private async Task ProcessOrderAsync(Order order, CancellationToken ct)
    {
        // Your business logic here
        await Task.Delay(100, ct);
    }
}
```

If you would rather not maintain this loop yourself, `KafkaConsumerService<TKey, TValue>` packages the same lifecycle — plus retries, [dead letter queue routing](dead-letter-queues.md), and graceful shutdown — behind a single `ProcessAsync` override. See [Hosted Consumer Services](../hosted-services.md); it is the recommended starting point for background consumers in hosted apps.
