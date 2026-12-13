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

You can commit or abort a transaction that has no records or offsets. The producer then sends nothing to the broker. If you tried to add records or offsets but all of them failed before they were sent, `CommitAsync` throws `AbortableTransactionException` and you must abort the transaction.

If a record fails because of its topic, metadata, authorization, size or a full send buffer, the transaction can no longer commit. This applies even if you catch the error, or use `FireAsync` and never see it. `CommitAsync` and later produces throw `AbortableTransactionException`, with the first failure as the inner exception, and you must abort the transaction. With a retry policy, this applies only after the policy gives up. A cluster authorization failure throws `FatalTransactionException` instead, and you must close the producer.

Two kinds of failure leave the transaction open, as in Java:

- A `SerializationException`, or an invalid argument such as a negative partition. If a serializer throws a Kafka timeout, authentication or authorization exception instead, for example because it could not get an OAuth token for Schema Registry, you must abort the transaction.
- A `ProduceAsync` that you cancel before its record is queued. The record is not sent. If you cancel after the record is queued, it is still part of the transaction.

`CommitAsync` then commits the other records, if any were sent. Abort the transaction if it must not commit without that one.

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
Completing a prepared transaction that has no records or offsets still sends one request, so its
saved state can never match a later transaction.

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

// Each batch holds messages of one partition
await foreach (var batch in consumer.ConsumeBatchAsync(ct))
{
    // If a message cannot be read, the loop stops
    var messages = batch.ToList();

    for (var attempt = 0; ; attempt++)
    {
        if (attempt > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);

            // Do not retry a batch whose partition has moved
            if (!batch.TryGetNextOffset(out _))
            {
                break;
            }
        }

        // Outside the try block: if the producer cannot begin a transaction, the loop stops
        await using var transaction = producer.BeginTransaction();

        try
        {
            // Process and produce output
            foreach (var message in messages)
            {
                var result = message.Value.ToUpperInvariant();
                await transaction.ProduceAsync("output-topic", message.Key, result);
            }

            // Read the group metadata first, then check that this consumer still owns the partition
            var groupMetadata = consumer.ConsumerGroupMetadata;
            if (groupMetadata is null || !batch.TryGetNextOffset(out var nextOffset))
            {
                // Disposal aborts the transaction; the partition's new owner processes these messages
                break;
            }

            // Commit offsets within the transaction
            await transaction.SendOffsetsToTransactionAsync(new[] { nextOffset }, groupMetadata);
            await transaction.CommitAsync();
            break;
        }
        catch (Exception ex) when (ex is not FatalTransactionException)
        {
            // Disposal aborts the transaction, then the next attempt processes the same messages
            _logger.LogError(ex, "Transaction failed; retrying the batch");
        }
    }
}
```

In this pattern:
- Consumer offsets are committed atomically with outputs
- Messages whose transaction aborts are processed again, and `ReadCommitted` consumers never see the aborted output
- If a partition moves to another consumer during processing, only one of the two consumers can commit its messages
- Each input message therefore affects the committed output once, although your processing code can run more than once

`SendOffsetsToTransactionAsync` throws `ArgumentOutOfRangeException` for a negative offset and sends none of
the offsets. Abort the transaction then, because its input offsets were not added.

### Rebalances During Processing

A partition can move to another consumer while you process its messages. A revocation waits for your
next read, because [rebalance callbacks run inside a read](../consumer/consumer-groups.md#when-callbacks-run),
but a loss does not: if processing outlasts the maximum poll interval, or the session expires, the
consumer gives up its partitions at once and another consumer can take them. The broker checks that the
group metadata you send is current. It does not check that your consumer still owns the partitions in
`offsets`. If you commit with group metadata that is current but no longer covers the partition, for
example because a revocation ran during a read that a batch spans, the broker accepts the commit, and
both consumers commit output for the same messages.

Before you send offsets, do these steps in this order:

1. Read `consumer.ConsumerGroupMetadata` into a variable.
2. Call `batch.TryGetNextOffset`. It returns `false` if the partition was revoked or lost after the
   batch was read, even if the partition has since come back. Do not commit the transaction then.
3. Send the offset with the metadata from step 1.

If the partition moves after step 2, the metadata is out of date and the broker rejects the offsets.
If you read the metadata after the check, a rebalance between the two steps goes unnoticed.

Do not use `consumer.ConsumeAsync(ct).Batch(n)` for this loop. It reads until it has `n` messages, a
revocation can run in one of those reads, and its batches do not have `TryGetNextOffset`.
`consumer.Partitions.Assignment` does not replace the check, because it can still contain a partition
that was just revoked.

### Retrying After a Failure

Aborting a transaction does not move the consumer back. If the loop continued with the next batch
after a failure, the next transaction would commit an offset after the failed messages, and they would
never be processed. The examples therefore process the same batch again in a new transaction, and
request the next batch only after a commit or after the partition has moved.

Each attempt reads the group metadata and calls `TryGetNextOffset` again, so a rebalance between two
attempts is safe. The examples also call `TryGetNextOffset` before each retry. Without that call, a
message that always fails would keep the loop on a batch whose partition has moved, because processing
would never reach the check before the commit.

Do not call `consumer.Seek` to retry instead. The partition can move away and come back just before the
seek, which then moves the consumer back to messages that another consumer has already committed.

A message that always fails is retried until your application handles it, and the consumer reads no
other messages in the meantime. If the retries take longer than the maximum poll interval, the consumer
leaves the group and another consumer gets the partition. To continue past the message, limit the number
of attempts, then produce the message to a dead-letter topic and commit its offset in one transaction.

Read the whole batch before you produce output, as `batch.ToList()` does. If a deserializer or a record
filter throws, the consumer moves back only to the message that it could not read, and
`TryGetNextOffset` returns `false` although the partition has not moved. If your code had already
produced output for earlier messages in the batch, the abort would discard that output and the next
transaction would commit past those messages.

Both examples let a read failure and a `FatalTransactionException` end the loop. Do not start the loop
again with the same clients. Dispose the producer and the consumer and create new ones: the new
consumer continues from the last committed offsets. A message that can never be read stops the new
consumer too, until you fix the deserializer or move the committed offset past the message.

This loop processes one batch at a time. To process partitions and keys in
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

        await foreach (var batch in _consumer.ConsumeBatchAsync(ct))
        {
            // If a message cannot be read, the loop stops
            var messages = batch.ToList();

            for (var attempt = 0; ; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);

                    // Do not retry a batch whose partition has moved
                    if (!batch.TryGetNextOffset(out _))
                    {
                        break;
                    }
                }

                // Outside the try block: if the producer cannot begin a transaction, the loop stops
                await using var transaction = _producer.BeginTransaction();

                try
                {
                    foreach (var msg in messages)
                    {
                        await transaction.ProduceAsync("output", msg.Key, Transform(msg.Value));
                    }

                    // Read the group metadata first, then check that this consumer still owns the partition
                    var groupMetadata = _consumer.ConsumerGroupMetadata;
                    if (groupMetadata is null || !batch.TryGetNextOffset(out var nextOffset))
                    {
                        _logger.LogInformation("{Partition} has moved; its new owner processes the batch", batch.TopicPartition);
                        break;
                    }

                    await transaction.SendOffsetsToTransactionAsync(new[] { nextOffset }, groupMetadata);
                    await transaction.CommitAsync();
                    _logger.LogInformation("Committed batch of {Count} messages", messages.Count);
                    break;
                }
                catch (Exception ex) when (ex is not FatalTransactionException)
                {
                    // Disposal aborts the transaction, then the next attempt processes the same messages
                    _logger.LogError(ex, "Transaction failed; retrying the batch");
                }
            }
        }
    }

    private string Transform(string input) => input.ToUpperInvariant();
}
```
