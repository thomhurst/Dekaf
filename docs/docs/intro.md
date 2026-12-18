---
sidebar_position: 1
slug: /
description: "Dekaf is a high-performance, pure C# Apache Kafka client for .NET."
---

# Introduction

**Dekaf** is a high-performance, pure C# Apache Kafka client for .NET. Use fluent builders to configure a producer, read messages with `await foreach`, or run a consumer inside a hosted service.

[Get started](./getting-started) with a local broker and send your first message.

## What You Get

### Performance

- `Span<T>` and `ref struct` keep allocations out of hot paths
- Object pooling for anything we can't avoid allocating
- `ValueTask` where operations might complete synchronously
- Channel-based batching for efficient message handling

### .NET APIs

- Nullable reference types (no more guessing what can be null)
- `IAsyncEnumerable<T>` for streaming consumption
- `KafkaClient` root objects when producers, consumers, and admin clients should share connections and memory budgeting
- `ConfigureAwait(false)` everywhere
- Fluent builders that guide you to valid configurations

### Full Kafka Protocol Support

Everything you'd expect from a production Kafka client:

- Producer with acks, batching, and compression
- Consumer groups with automatic rebalancing
- [Share groups (KIP-932)](./consumer/share-consumers) for queue-style consumption with per-record acknowledgement
- Manual partition assignment when you need control
- Transactions and exactly-once semantics
- Idempotent producers
- All the compression codecs (LZ4, Zstd, Snappy, Gzip)

### Batteries Included for Real Services

Most consumers live inside an ASP.NET Core or Worker Service app, so Dekaf ships the service plumbing too:

- [Hosted consumer services](./hosted-services) — write one `ProcessAsync` override, get the consume loop, graceful shutdown, and final offset commit for free
- Failure handling built in: in-place retries, [tiered retry topics, and dead letter queues](./consumer/dead-letter-queues)
- [Transactional outbox](./producer/outbox/index.md) — at-least-once database-to-Kafka publishing with ordered submission: write the message in the same transaction as your business data, and a background relay delivers it. Partial publish failures can change consumer-observed order; see the [ordering contract](./producer/outbox/index.md#partial-failures-and-consumer-order).
- [Dependency injection](./dependency-injection) with `appsettings.json` binding, keyed clients, and global interceptors
- [Aspire integrations](./aspire) — a Kafka broker with share groups and Streams groups, and a Schema Registry for the AppHost, plus client registrations with health checks and telemetry
- [OpenTelemetry observability](./observability) — traces with W3C context propagation and OTel semantic-convention metrics, one line to enable

## Is Dekaf Right for You?

Dekaf makes sense if you:

- Want a pure .NET solution (no native DLLs to wrangle)
- Care about predictable performance and low GC pressure
- Like modern C# APIs (async streams, nullable references, etc.)
- Target .NET 10 or .NET 11 (the core packages also ship `netstandard2.0` assets; see [API and Runtime Compatibility](api-compatibility.md))

## Getting Help

- **Documentation** - You're reading it!
- **GitHub Issues** - [Report bugs or request features](https://github.com/thomhurst/Dekaf/issues)
- **Source Code** - [Browse the implementation](https://github.com/thomhurst/Dekaf)

Ready to get started? Head to the [Getting Started](./getting-started) guide.
