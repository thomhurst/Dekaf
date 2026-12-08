---
sidebar_position: 6
description: "Atomic writes across partitions and topics for exactly-once semantics, covering consume-transform-produce, isolation levels, timeouts, and error handling."
---

# Transactions

Kafka transactions enable exactly-once semantics (EOS) by allowing you to atomically write to multiple partitions and topics. Either all messages in a transaction are committed, or none are.

## When to Use Transactions

Transactions are useful when you need to:

- **Atomically write to multiple topics** - All succeed or all fail
- **Implement exactly-once processing** - Consume, process, produce without duplicates
- **Maintain consistency** - Ensure related messages are visible together

## Setting Up a Transactional Producer

Create a producer with a transactional ID:

```csharp
using Dekaf;

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithTransactionalId("my-service-instance-1")  // Must be unique per instance
    .BuildAsync();

// Initialize transactions (required before first transaction)
await producer.InitTransactionsAsync();
```

By default, code after `await transaction.ProduceAsync(...)` resumes inline on the broker
sender thread for maximum throughput. That thread also sends, retries, and handles timeouts
for other work using the same broker connection, so continuation code must not block or do
long-running synchronous work.

If your continuation code cannot guarantee that, isolate it from broker processing:

```csharp
await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithTransactionalId("my-service-instance-1")
    .WithInlineTransactionCompletions(false)
    .BuildAsync();
```

This schedules transactional produce continuations asynchronously and prevents a blocking
continuation from stalling sends, retries, or timeout handling on that broker. It adds one
continuation dispatch per transactional produce.

:::warning
The transactional ID must be unique per producer instance. If two producers use the same ID, one will be fenced (killed) by Kafka.
:::

## Basic Transaction Flow

```csharp
await using var transaction = producer.BeginTransaction();
try
{
    // Send messages within the transaction
    await transaction.ProduceAsync("orders", orderId, orderJson);
    await transaction.ProduceAsync("audit-log", orderId, auditEntry);
    await transaction.ProduceAsync("notifications", userId, notification);

    // Commit - all messages become visible atomically
    await transaction.CommitAsync();
}
catch (Exception ex)
{
    // Abort - none of the messages become visible
    await transaction.AbortAsync();
    throw;
}
```

A transactional producer only produces inside an open transaction. `ProduceAsync`, `ProduceAllAsync` and `FireAsync` on the producer throw `TransactionException` with `ErrorCode.InvalidTxnState` before `InitTransactionsAsync`, between a commit or abort and the next `BeginTransaction`, and while a commit or abort runs. `FireAsync` with a delivery handler reports the error through the handler. Java and librdkafka refuse these sends too. Without the check, the broker would open a transaction that the producer does not track. Use a separate non-transactional producer for records that must not be part of a transaction.

If a produce started before `CommitAsync` is still waiting for topic metadata or a serializer when the commit seals the transaction, it fails with `ProduceErrorKind.TransactionAborted` and the commit does not include it. Await your produces before you commit.

## Two-Phase Commit Participation

For external transaction coordinators, enable KIP-939 two-phase commit participation:

```csharp
await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithTransactionalId("orders-2pc")
    .WithTwoPhaseCommit()
    .BuildAsync();

await producer.InitTransactionsAsync();

await using var transaction = producer.BeginTransaction();
await transaction.ProduceAsync(new ProducerMessage<string, string>
{
    Topic = "orders",
    Key = orderId,
    Value = orderJson
});

var prepared = await transaction.PrepareAsync();

// Store prepared.ToString() with the external transaction decision.
await producer.CompletePreparedTransactionAsync(prepared, committed: true);
```

If the process restarts after prepare, initialize with `keepPreparedTransaction: true`
and complete using the stored state plus the external coordinator's decision:

```csharp
await producer.InitTransactionsAsync(keepPreparedTransaction: true);
var prepared = PreparedTransactionState.Parse(storedPreparedState);
await producer.CompletePreparedTransactionAsync(prepared, committed: shouldCommit);
```

This requires broker support for `transaction.version` 3 and `InitProducerId` v6.
After `PrepareAsync`, only commit, abort, dispose, or `CompletePreparedTransactionAsync`
are valid until the prepared transaction is finished.
`CompletePreparedTransactionAsync` also completes the transaction handle that prepared it:
its commit, abort, prepare, and offset methods throw `InvalidOperationException`, and
disposing it leaves any later transaction untouched. If the completion fails before it reaches
the coordinator, the transaction stays open and abortable, and the handle can still abort it.

## Exactly-Once Processing (Consume-Transform-Produce)

The most common use case for transactions is exactly-once stream processing:

```csharp
using Dekaf;

await using var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithGroupId("processor-group")
    .WithOffsetCommitMode(OffsetCommitMode.Manual)  // We'll commit via transaction
    .WithIsolationLevel(IsolationLevel.ReadCommitted)  // Only read committed messages
    .SubscribeTo("input-topic")
    .BuildAsync();

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithTransactionalId($"processor-{Environment.MachineName}")
    .BuildAsync();

await producer.InitTransactionsAsync();

await foreach (var message in consumer.ConsumeAsync(ct))
{
    // Outside the try block: if the producer cannot begin a transaction, the loop stops
    await using var transaction = producer.BeginTransaction();

    try
    {
        // Process and produce output
        var result = message.Value.ToUpperInvariant();
        await transaction.ProduceAsync("output-topic", message.Key, result);

        // Commit offsets within the transaction
        await transaction.SendOffsetsToTransactionAsync(
            new[] { new TopicPartitionOffset(message.Topic, message.Partition, message.Offset + 1) },
            consumer.ConsumerGroupMetadata
        );

        await transaction.CommitAsync();
    }
    catch (Exception ex) when (ex is not FatalTransactionException)
    {
        _logger.LogError(ex, "Failed to process message; retrying it in a new transaction");

        // Disposal aborts the transaction, but only a seek makes the consumer read the message again
        consumer.Seek(new TopicPartitionOffset(message.Topic, message.Partition, message.Offset));
    }
}
```

In this pattern:
- Consumer offsets are committed atomically with outputs
- A message whose transaction aborts is processed again, and `ReadCommitted` consumers never see the aborted output
- Each input message therefore affects the committed output once, although your processing code can run more than once

### Retrying After a Failure

Aborting a transaction does not move the consumer back. The consumer has already moved past the
failed message, so without the `Seek` call the next transaction commits an offset after that
message, and the message is never processed. If a transaction covers several messages, move each
partition back to its first offset in that transaction, as the
[complete example](#complete-example) does.

A message that always fails is retried until your application handles it, and the messages after it
in the same partition wait. To continue past it, limit the number of attempts, then produce the
message to a dead-letter topic and commit its offset in one transaction.

Do not retry after a `FatalTransactionException`. Both examples let it end the loop. Dispose the
producer and the consumer and create new ones: the new consumer continues from the last committed
offsets.

This loop processes one message per transaction. To process partitions and keys in
parallel with the same guarantee, use `RunPartitionedAsync` with
`PartitionCommitPolicy.CommitCompletedInTransaction`; see
[Exactly-once processing](../consumer/partitioned-processing-api.md#exactly-once-processing).

## Transaction Isolation Levels

Consumers can choose whether to read uncommitted messages:

```csharp
// Read all messages, including uncommitted (default)
var readUncommitted = Kafka.CreateConsumer<string, string>()
    .WithIsolationLevel(IsolationLevel.ReadUncommitted);

// Only read committed messages
var readCommitted = Kafka.CreateConsumer<string, string>()
    .WithIsolationLevel(IsolationLevel.ReadCommitted);
```

:::tip
Use `ReadCommitted` when consuming from topics that receive transactional writes to avoid seeing messages that might be aborted.
:::

## Transaction Timeouts

Transactions have a timeout to prevent hanging transactions:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithTransactionalId("my-service")
    .WithTransactionTimeout(TimeSpan.FromMinutes(2))  // Default is 1 minute
    .BuildAsync();
```

If a transaction isn't committed or aborted within the timeout, Kafka will abort it automatically.

## Error Handling

Different errors require different handling:

```csharp
await using var transaction = producer.BeginTransaction();
try
{
    // ... produce messages ...
    await transaction.CommitAsync();
}
catch (FatalTransactionException)
{
    // Another producer with the same transactional ID took over
    // This producer is no longer valid - must recreate
    throw;
}
catch (AbortableTransactionException)
{
    // Transaction was aborted by Kafka (timeout, etc.)
    // Can retry with a new transaction
    await transaction.AbortAsync();
}
catch (Exception ex)
{
    // Other errors - abort and possibly retry
    await transaction.AbortAsync();
    throw;
}
```

## Best Practices

### 1. Keep Transactions Short

Long-running transactions:
- Increase memory usage on brokers
- May timeout
- Block consumers using `ReadCommitted`

```csharp
// ✅ Good - quick transaction
await using (var shortTransaction = producer.BeginTransaction())
{
    await shortTransaction.ProduceAsync("topic", key, value);
    await shortTransaction.CommitAsync();
}

// ❌ Bad - long-running transaction
await using (var longTransaction = producer.BeginTransaction())
{
    foreach (var item in millionsOfItems)  // Too many items!
    {
        await longTransaction.ProduceAsync("topic", item, item);
    }
    await longTransaction.CommitAsync();
}
```

### 2. Unique Transactional IDs

Use instance-specific IDs to avoid fencing:

```csharp
// ✅ Good - unique per instance
var uniqueTransactionalId = $"order-processor-{Environment.MachineName}-{Guid.NewGuid():N}";

// ❌ Bad - will cause fencing when scaled
var sharedTransactionalId = "order-processor";  // Same ID for all instances!
```

### 3. Idempotent Operations

Even with transactions, make your processing idempotent when possible:

```csharp
// Use deterministic IDs
var outputKey = $"{inputMessage.Topic}-{inputMessage.Partition}-{inputMessage.Offset}";

// Check if already processed (in your database, cache, etc.)
if (await IsAlreadyProcessedAsync(outputKey))
{
    // Skip - this handles edge cases during recovery
    Console.WriteLine("Already processed");
}
```

## Complete Example

```csharp
public class ExactlyOnceProcessor
{
    private readonly IKafkaConsumer<string, string> _consumer;
    private readonly IKafkaProducer<string, string> _producer;
    private readonly ILogger _logger;

    public async Task RunAsync(CancellationToken ct)
    {
        await _producer.InitTransactionsAsync();

        await foreach (var batch in _consumer.ConsumeAsync(ct).Batch(100))
        {
            // Outside the try block: if the producer cannot begin a transaction, the loop stops
            await using var transaction = _producer.BeginTransaction();

            try
            {
                var offsets = new List<TopicPartitionOffset>();

                foreach (var msg in batch)
                {
                    var result = Transform(msg.Value);
                    await transaction.ProduceAsync("output", msg.Key, result);
                    offsets.Add(new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1));
                }

                await transaction.SendOffsetsToTransactionAsync(
                    offsets,
                    _consumer.ConsumerGroupMetadata
                );

                await transaction.CommitAsync();
                _logger.LogInformation("Committed batch of {Count} messages", batch.Count);
            }
            catch (Exception ex) when (ex is not FatalTransactionException)
            {
                _logger.LogError(ex, "Transaction failed; retrying its messages in a new transaction");
                SeekToStartOf(batch);
            }
        }
    }

    // Disposal aborts the transaction, but only a seek makes the consumer read the messages again
    private void SeekToStartOf(IReadOnlyList<ConsumeResult<string, string>> batch)
    {
        var partitions = new HashSet<TopicPartition>();

        foreach (var msg in batch)
        {
            // The first message of each partition in the batch has its lowest offset
            if (partitions.Add(new TopicPartition(msg.Topic, msg.Partition)))
            {
                _consumer.Seek(new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset));
            }
        }
    }

    private string Transform(string input) => input.ToUpperInvariant();
}
```
