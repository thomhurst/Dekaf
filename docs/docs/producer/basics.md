---
sidebar_position: 1
description: "Create a producer and send messages, covering acks and delivery guarantees, batching, compression, the idempotent producer, and ordering."
---

# Producer Basics

The producer sends messages to Kafka. Let's cover the essentials: creating a producer, sending messages, and understanding delivery guarantees.

## Creating a Producer

Use the fluent builder API to create a producer:

```csharp
using Dekaf;

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .BuildAsync();
```

The type parameters `<TKey, TValue>` define the types for message keys and values. Dekaf includes built-in serializers for common types.

If the producer is part of an app that also creates consumers or admin clients for the same cluster, use a root client so those clients share one connection pool and memory budget:

```csharp
await using var kafka = Kafka.Connect("localhost:9092");

await using var producer = await kafka.CreateProducer<string, string>()
    .BuildAsync();
```

## Sending Messages

### With Acknowledgment (Recommended)

Use `ProduceAsync` to send a message and wait for the broker to acknowledge it:

```csharp
var metadata = await producer.ProduceAsync("my-topic", "key", "value");

Console.WriteLine($"Partition: {metadata.Partition}");
Console.WriteLine($"Offset: {metadata.Offset}");
Console.WriteLine($"Timestamp: {metadata.Timestamp}");
```

This method returns a `ValueTask<RecordMetadata>` containing details about where the message was stored.

### Simple Overload

For quick sends to a topic:

```csharp
await producer.ProduceAsync("my-topic", "key", "value");
```

### With a Message Object

For more control, create a `ProducerMessage`:

```csharp
var message = new ProducerMessage<string, string>
{
    Topic = "my-topic",
    Key = "key",
    Value = "value",
    Headers = Headers.Create().Add("trace-id", traceId),
    Partition = 0,  // Optional: specific partition
    Timestamp = DateTimeOffset.UtcNow  // Optional: custom timestamp
};

await producer.ProduceAsync(message);
```

## Delivery Guarantees (Acks)

The `Acks` setting controls when the broker considers a message "delivered":

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithAcks(Acks.All)  // Wait for all in-sync replicas
    .BuildAsync();
```

| Acks Value | Behavior | Trade-off |
|------------|----------|-----------|
| `Acks.None` | Don't wait for any acknowledgment | Fastest, but messages can be lost |
| `Acks.Leader` | Wait for partition leader only | Good balance of speed and safety |
| `Acks.All` | Wait for all in-sync replicas | Safest, but slower |

:::tip
For most applications, use `Acks.All` (the default) to ensure messages aren't lost if a broker fails.
:::

## Batching

Dekaf automatically batches messages for efficiency. You can tune the batching behavior:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithLinger(TimeSpan.FromMilliseconds(5)) // Wait up to 5ms to collect more messages
    .WithBatchSize(65536)  // Maximum batch size in bytes
    .BuildAsync();
```

- **`LingerMs`** - How long to wait before sending a batch that isn't full. Higher values = better batching but more latency.
- **`BatchSize`** - Maximum size of a batch. Larger batches are more efficient but use more memory.

## Compression

Enable compression to reduce network usage. Install `Dekaf.Compression.Lz4` for this example:

```csharp
using Dekaf;
using Dekaf.Compression;
using Dekaf.Compression.Lz4;

CompressionCodecRegistry.Default.AddLz4();

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .UseLz4Compression()  // Fast and good compression
    .BuildAsync();
```

Available compression methods:

| Method | Package | Characteristics |
|--------|---------|-----------------|
| `UseLz4Compression()` | `Dekaf.Compression.Lz4` | Fast, good compression ratio |
| `UseZstdCompression()` | `Dekaf.Compression.Zstd` | Best compression ratio |
| `UseSnappyCompression()` | `Dekaf.Compression.Snappy` | Very fast, moderate compression |
| `UseGzipCompression()` | Built-in | Widely compatible, slower |

Import the namespace matching the optional package and explicitly register the codec at
startup, as shown above. The builder method selects the producer's compression type.
Consumer applications also need codec registration. See [Compression](../compression.md).

:::tip
LZ4 is recommended for most use cases - it provides a good balance of speed and compression ratio.
:::

## Idempotent Producer

Enable idempotence to prevent duplicate messages during retries:

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithIdempotence(true)
    .BuildAsync();
```

With idempotence enabled:
- Retries won't create duplicates
- Messages are delivered in order
- Requires `Acks.All` (set automatically)

## In-Flight Requests and Ordering

`WithMaxInFlightRequestsPerConnection` controls how many produce requests can be outstanding on one broker connection. Idempotent and transactional producers are capped at 5, which is the Kafka protocol limit for sequence tracking.

When idempotence is disabled, Dekaf defaults to 100 in-flight requests per connection so fire-and-forget and `Acks.Leader` workloads can keep the broker pipeline full across partitions. Each partition stays on one connection, and Kafka processes healthy requests on a connection in order, so Dekaf also pipelines several batches of the same partition. Non-idempotent batches have no sequence numbers, though: if an earlier request fails after a later one was written, the retry lands after the later records and reorders the partition, and retries can also produce duplicates. Enable idempotence, or call `WithMaxInFlightRequestsPerConnection(1)`, when you need retry-safe per-partition order.

## Error Handling

`ProduceAsync` throws exceptions for delivery failures:

```csharp
try
{
    await producer.ProduceAsync("my-topic", "key", "value");
}
catch (ProduceException ex)
{
    Console.WriteLine($"Delivery failed: {ex.Message}");
    Console.WriteLine($"Topic: {ex.Topic}");
    Console.WriteLine($"Retriable: {ex.IsRetriable}");
}
```

Check `IsRetriable` to determine if retrying might succeed. A non-retriable error fails only that
call; the producer stays usable. `IsFatal` is `true` only when a transactional producer must be
recreated: for a `FatalTransactionException`, and for the error that made it fatal, such as a
cluster authorization failure that a produce call or a batch reports, or a timeout after a
commit, abort or producer ID request was sent and never answered. A producer that isn't
transactional recovers from every error by itself.

## Producer Lifecycle

Producers aren't cheap to create—they establish TCP connections, negotiate protocol versions, and fetch topic metadata. So:

1. **Create once, reuse forever** - Don't create a producer per message or per request
2. **Use `await using`** - This flushes pending messages and closes connections cleanly
3. **Thread-safe** - Call it from anywhere, it handles the synchronization

```csharp
// Good: Single producer for the application lifetime
public class OrderService
{
    private readonly IKafkaProducer<string, string> _producer;

    public OrderService(IKafkaProducer<string, string> producer)
    {
        _producer = producer;
    }

    public async Task ProcessOrderAsync(Order order)
    {
        await _producer.ProduceAsync("orders", order.Id, JsonSerializer.Serialize(order));
    }
}
```

## Flushing

When disposing a producer, pending messages are automatically flushed. You can also flush manually:

```csharp
// Flush all pending messages
await producer.FlushAsync();
```

This is useful when you need to ensure all messages are sent before proceeding.
