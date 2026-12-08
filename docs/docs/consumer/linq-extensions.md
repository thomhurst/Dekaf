---
sidebar_position: 5
description: "LINQ-style Where, Select, Take, Batch, and ForEachAsync operators over consumed messages, and why filtering skips records permanently."
---

# LINQ Extensions

Dekaf provides LINQ-like extension methods for `IAsyncEnumerable<ConsumeResult<TKey, TValue>>`, making it easy to filter, transform, and batch consumed messages.

## Available Extensions

All extensions are in the `Dekaf.Consumer` namespace:

```csharp
using Dekaf.Consumer;
```

## Filtering Skips Messages Permanently

:::warning Filtered messages are gone once you commit past them

The filtering operators (`Where`, `SkipWhile`, `TakeWhile`) run **after** the consumer has already consumed the message and advanced its position. Kafka commits are watermarks, not per-message acknowledgements: committing offset N tells the broker that *everything* below N is done (see [Understanding Offsets](./offset-management.md#understanding-offsets)). There is no way to commit a later message while "keeping" an earlier skipped one.

That means once any commit advances past a skipped message — the periodic auto-commit (the default `OffsetCommitMode.Auto`), `CommitAsync()`, or committing a stored/specific offset for a later message — the skipped message will **never be redelivered** to your consumer group.

Use these operators only when you want to **permanently ignore** some messages on a topic (tombstones, other tenants' keys, irrelevant event types). For a deterministic predicate this is exactly right: redelivering a skipped message would just get it filtered again.

Do **not** use them to *defer* messages you intend to process later:

```csharp
// ❌ DATA LOSS - messages skipped while unhealthy are dropped forever
await foreach (var msg in consumer.ConsumeAsync(ct)
    .Where(_ => downstream.IsHealthy))
{
    await ProcessAsync(msg);
    consumer.StoreOffset(msg);
    await consumer.CommitAsync(); // commits past every skipped message
}
```

If you need to defer instead of drop:

- **Pause consumption** while you can't process — no messages are consumed, so no offsets advance. See [Pausing and Resuming](./basics.md#pausing-and-resuming).
- **Park unprocessable messages** on a retry or dead-letter topic (and await delivery) *before* committing, then continue.
- **Use manual commit mode** and only commit offsets where everything below them is truly handled.

:::

## Where - Filtering Messages

Filter messages based on a predicate:

```csharp
await foreach (var msg in consumer.ConsumeAsync(ct)
    .Where(m => m.Key != null))
{
    // Only messages with non-null keys
}

// Multiple conditions
await foreach (var msg in consumer.ConsumeAsync(ct)
    .Where(m => m.Partition == 0)
    .Where(m => m.Value.Contains("important")))
{
    // Partition 0 messages containing "important"
}
```

Filtered-out messages are skipped permanently (see [warning above](#filtering-skips-messages-permanently)). Keep predicates deterministic: a message should be filtered because of *what it is*, not because of *when it arrived* or the current state of your application.

### Handling Filtered Messages Before Continuing

`Where` has an overload that awaits an `onFiltered` callback before requesting the next message. Use it to record, inspect, or park rejected messages:

```csharp
// Build this consumer with OffsetCommitMode.Manual.
await foreach (var msg in consumer.ConsumeAsync(ct).Where(
    CanProcess,
    async filtered =>
    {
        await ParkOnRetryTopicAsync(filtered, ct);
    },
    ct))
{
    await ProcessAsync(msg);
    consumer.StoreOffset(msg);
    await consumer.CommitAsync(ct);
}
```

The callback must complete before enumeration continues, and a callback failure stops enumeration. This prevents a later manually committed offset from passing a rejected message before it has been parked.

:::warning Manual commit is required for crash-safe parking

The callback cannot suspend a consumer's background periodic auto-commit. If a rejected message must be parked durably before **any** commit advances past it, configure `OffsetCommitMode.Manual` and commit only after every earlier message has been processed or parked.

:::

## Select - Transforming Messages

Project messages to a different type:

```csharp
// Extract just the values
await foreach (var value in consumer.ConsumeAsync(ct)
    .Select(m => m.Value))
{
    Console.WriteLine(value);
}

// Transform to a different type
await foreach (var order in consumer.ConsumeAsync(ct)
    .Select(m => JsonSerializer.Deserialize<Order>(m.Value)!))
{
    await ProcessOrderAsync(order);
}

// Create a view model
await foreach (var vm in consumer.ConsumeAsync(ct)
    .Select(m => new
    {
        m.Key,
        m.Value,
        m.Timestamp,
        Age = DateTimeOffset.UtcNow - m.Timestamp
    }))
{
    Console.WriteLine($"{vm.Key}: {vm.Value} (age: {vm.Age})");
}
```

## Take - Limiting Messages

Consume only a specific number of messages:

```csharp
// Consume exactly 100 messages then stop
await foreach (var msg in consumer.ConsumeAsync(ct).Take(100))
{
    await ProcessAsync(msg);
}
Console.WriteLine("Processed 100 messages");

// Useful for testing or sampling
var sample = new List<ConsumeResult<string, string>>();
await foreach (var msg in consumer.ConsumeAsync(ct).Take(10))
{
    sample.Add(msg);
}
```

When `Take(n)` directly follows `ConsumeAsync` and your loop finishes all `n` records, automatic
commits include the last one, so the next run of the consumer group starts after it. `Take` does not
fetch or wait for another record to do this. If the loop body throws or breaks on a record, including
the last one, that record is not committed.

:::caution Keep Take directly after ConsumeAsync, or commit after the loop

With another operator in between, such as `Where`, `Take` cannot tell the consumer that the last record
was processed. That record is not committed, and the next run reads it again. Call `CommitAsync` after
the loop to commit it:

```csharp
await foreach (var msg in consumer.ConsumeAsync(ct)
    .Where(m => m.Value.Contains("important"))
    .Take(100))
{
    await ProcessAsync(msg);
}
await consumer.CommitAsync();
```

The same applies if the file has no `using Dekaf.Consumer;`: `Take` is then the .NET
`System.Linq` method, which does not know about offsets.

:::

## TakeWhile - Conditional Limiting

Consume while a condition is true:

```csharp
// Process until we see a "stop" message
await foreach (var msg in consumer.ConsumeAsync(ct)
    .TakeWhile(m => m.Value != "STOP"))
{
    await ProcessAsync(msg);
}

// Process until a specific time
var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
await foreach (var msg in consumer.ConsumeAsync(ct)
    .TakeWhile(m => m.Timestamp < deadline))
{
    await ProcessAsync(msg);
}
```

:::caution The next run reads the message that ended the loop first

The first message that fails the predicate (the `"STOP"` message above) ends the loop, and your loop never receives it. With the default settings it is not committed, so the next run of the consumer group reads it first. This is what the deadline example needs, because that message belongs to the next run. With a marker such as `"STOP"`, the next run would end at once without processing anything.

To continue after a marker, call `CommitAsync` after the loop:

```csharp
await foreach (var msg in consumer.ConsumeAsync(ct)
    .TakeWhile(m => m.Value != "STOP"))
{
    await ProcessAsync(msg);
}
await consumer.CommitAsync(); // also commits the "STOP" message
```

This skips the message that ended the loop for the whole consumer group, so do not do it when a later run must process that message.

With `WithAtMostOnceProcessing()`, a message can be committed as soon as it is read. The message that ended the loop is then committed automatically, at the latest when the consumer closes normally, and the next run starts after it.

:::

## SkipWhile - Skipping Initial Messages

Skip messages until a condition becomes false:

```csharp
// Skip messages until we find the start marker
await foreach (var msg in consumer.ConsumeAsync(ct)
    .SkipWhile(m => m.Value != "START")
    .Take(100))  // Then take 100
{
    await ProcessAsync(msg);
}
```

:::caution

Everything skipped before the marker is [dropped permanently once committed past](#filtering-skips-messages-permanently). To start from a known position without consuming and discarding messages, prefer [`Seek`](./offset-management.md#seeking-to-offsets).

:::

## Batch - Grouping Messages

Group messages into batches for bulk processing:

Applied directly to `KafkaConsumer.ConsumeAsync`, `Batch(n)` defers offset proof until you
request the next batch. With the default `AfterProcessing` timing, a failing batch remains
uncommitted, including records from several fetches or partitions. Explicit `CommitAsync`
still vouches for all records delivered so far, so call it only after processing succeeds.

When the token is cancelled or a record fails while a batch is still being filled, that batch is
not returned. `CommitAsync` then commits only the batches you received, and the consumer moves back
to the first record of the unreturned batch, so the next read returns those records again. With
`WithAtMostOnceProcessing()` each record is stored as it is read, so an unreturned batch can be lost.

:::warning Keep Batch directly after ConsumeAsync for automatic proof
An intervening operator such as `Where` hides the consume stream and can prove records
before the batch handler runs. With intervening operators or another source implementation,
use `WithAutoOffsetStore(false)` and `StoreOffset` after success, or manual commit mode and
`CommitAsync` after success. See [delivery semantics](delivery-semantics.md#at-least-once-the-default).
:::

```csharp
// Process in batches of 100
await foreach (var batch in consumer.ConsumeAsync(ct).Batch(100))
{
    Console.WriteLine($"Processing batch of {batch.Count} messages");

    // Batch is IReadOnlyList<ConsumeResult<TKey, TValue>>
    await BulkInsertAsync(batch.Select(m => m.Value));

    // Commit after processing the batch
    await consumer.CommitAsync();
}
```

Batching is great for:
- Bulk database inserts
- Batch API calls
- Reducing commit frequency
- Aggregation

```csharp
// Batch insert to database
await foreach (var batch in consumer.ConsumeAsync(ct).Batch(500))
{
    using var transaction = await db.BeginTransactionAsync();

    foreach (var msg in batch)
    {
        await db.InsertAsync(msg.Value, transaction);
    }

    await transaction.CommitAsync();
    await consumer.CommitAsync();

    _logger.LogInformation("Inserted {Count} records", batch.Count);
}
```

### A partial batch waits for more records

`Batch(n)` returns a batch only when it holds `n` records or the source ends. It has no time limit,
and a live consumer stream does not normally end. With `Batch(100)`, up to 99 records can wait
until enough new records arrive, however long that takes. After an operator such as `Where`, only
the records that pass the filter count.

:::warning Cancellation does not flush a partial batch
When you cancel the token while `Batch` waits for more records, the loop normally throws
`OperationCanceledException` and the partial batch is not returned.

When `Batch` directly follows `KafkaConsumer.ConsumeAsync`, `CommitAsync()` is still safe after that:
it commits only the batches you received, and the next read returns the unreturned records again.
There are two exceptions:

- With `WithAtMostOnceProcessing()`, the unreturned records can be lost.
- After an operator such as `Where`, `CommitAsync()` without offsets can commit records that your
  code never received. Commit inside the loop, after each batch succeeds.
:::

When records must not wait for a fixed count, use `ConsumeBatchAsync`. Each batch holds the records
of one fetch from one partition, so its size varies:

```csharp
await foreach (var batch in consumer.ConsumeBatchAsync(ct))
{
    var values = new List<string>();

    foreach (var msg in batch)
    {
        values.Add(msg.Value);
    }

    await BulkInsertAsync(values);
}
```

`ConsumeBatchAsync` does not support asynchronous deserializers. To commit its batches yourself, see
[batch offset checkpoints](./basics.md#batch-offset-checkpoints).

## ForEachAsync - Simple Processing

For simple message processing loops:

```csharp
// Async processor
await consumer.ForEachAsync(async msg =>
{
    await ProcessAsync(msg);
}, cancellationToken);

// Sync processor
await consumer.ForEachAsync(msg =>
{
    Process(msg);
}, cancellationToken);
```

This is equivalent to:

```csharp
await foreach (var msg in consumer.ConsumeAsync(ct))
{
    await ProcessAsync(msg);
}
```

## Chaining Extensions

Extensions can be chained for complex pipelines:

```csharp
// Filter, transform, batch
await foreach (var messages in consumer.ConsumeAsync(ct)
    .Where(m => m.Key != null)
    .Where(m => m.Value.Length > 0)
    .Batch(50))
{
    var batch = messages
        .Select(m => new ProcessedMessage(m.Key!, m.Value, m.Timestamp))
        .ToArray();
    await ProcessBatchAsync(batch);
    await consumer.CommitAsync();
}
```

```csharp
// Skip old messages, take a sample
var recentMessages = new List<ConsumeResult<string, string>>();
var cutoff = DateTimeOffset.UtcNow.AddHours(-1);

await foreach (var msg in consumer.ConsumeAsync(ct)
    .SkipWhile(m => m.Timestamp < cutoff)
    .Take(1000))
{
    recentMessages.Add(msg);
}
```

## Performance Considerations

### Filtering Early

Filter as early as possible to avoid unnecessary work:

```csharp
// ✅ Good - filter before expensive operations
await foreach (var msg in consumer.ConsumeAsync(ct)
    .Where(m => m.Key?.StartsWith("order-") == true)
    .Select(m => ExpensiveDeserialization(m.Value)))
{
    // Only deserialize relevant messages
}

// ❌ Less efficient - deserialize everything then filter
await foreach (var item in consumer.ConsumeAsync(ct)
    .Select(m => ExpensiveDeserialization(m.Value))
    .Where(item => item.Type == "Order"))
{
    // Wasted work on non-order messages
}
```

### Batch Size

Choose batch sizes based on your use case:

```csharp
// Smaller batches: less work to repeat when a batch fails
consumer.ConsumeAsync(ct).Batch(10);

// Larger batches for bulk operations
consumer.ConsumeAsync(ct).Batch(1000);

// Consider memory when batching large messages
consumer.ConsumeAsync(ct).Batch(100);  // If messages are large
```

A small batch size does not limit latency on a quiet topic: with `Batch(10)`, up to 9 records can
still [wait without a time limit](#a-partial-batch-waits-for-more-records). Use `ConsumeBatchAsync`
when records must not wait for a fixed count.

## Real-World Examples

### Log Processing

```csharp
// Process only error logs, batch for Elasticsearch
await foreach (var messages in consumer.ConsumeAsync(ct)
    .Where(m => m.Value.Contains("\"level\":\"error\""))
    .Batch(200))
{
    var batch = messages
        .Select(m => JsonSerializer.Deserialize<LogEntry>(m.Value)!)
        .ToArray();
    await elasticClient.BulkIndexAsync(batch);
    await consumer.CommitAsync();
}
```

### Event Aggregation

```csharp
// Aggregate events by user
await foreach (var batch in consumer.ConsumeAsync(ct)
    .Where(m => m.Key != null)
    .Batch(1000))
{
    var byUser = batch.GroupBy(m => m.Key);

    foreach (var userEvents in byUser)
    {
        await UpdateUserAggregateAsync(userEvents.Key!, userEvents.ToList());
    }

    await consumer.CommitAsync();
}
```

### Sampling

```csharp
// Take a sample of messages for analysis
var sample = new List<string>();

await foreach (var value in consumer.ConsumeAsync(ct)
    .Where(m => Random.Shared.NextDouble() < 0.01)  // 1% sample
    .Select(m => m.Value)
    .Take(1000))
{
    sample.Add(value);
}

await AnalyzeSampleAsync(sample);
```

Sampling deliberately discards the other 99% of messages. Run it under a dedicated consumer group ID so its committed offsets don't advance past messages a real processing group still needs.
