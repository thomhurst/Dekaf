---
sidebar_position: 7
description: "Limit the memory Dekaf producers and consumers use for buffering, with SetBudget for standalone clients and WithMemoryBudget for root clients."
---

# Memory Budget

Dekaf sizes producer buffers and consumer prefetch queues from a memory budget. By default, a budget is 40% of the memory available to the process, including any container limit.

Which budget a client uses depends on how you create it:

| Client | Budget | Set it with |
|--------|--------|-------------|
| Created without a root client, for example with `Kafka.CreateProducer` or `Kafka.CreateConsumer` | One budget shared by all such clients in the process | `DekafMemoryBudget.SetBudget` |
| Created from a root client (`Kafka.Connect`) | One budget for each root client | `WithMemoryBudget` on the root client's builder |

The budgets are independent. `SetBudget` does not change clients created from a root client, and `WithMemoryBudget` does not change any others.

## Set the Budget

### Clients without a root client

Call `SetBudget` at startup, before you build clients. It takes a number of bytes, or a fraction of the available memory:

```csharp
using Dekaf;
using Dekaf.Internal;

DekafMemoryBudget.SetBudget(600UL * 1024 * 1024); // 600 MiB
// Or: DekafMemoryBudget.SetBudget(0.25);         // 25% of available memory

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .BuildAsync();
```

### Root clients

Call `WithMemoryBudget` on the root client's builder. It takes a number of bytes:

```csharp
using Dekaf;

await using var client = Kafka.Connect("localhost:9092", builder => builder
    .WithMemoryBudget(600UL * 1024 * 1024)); // 600 MiB

await using var producer = await client.CreateProducer<string, string>()
    .BuildAsync();
```

Each root client without `WithMemoryBudget` has its own budget of 40% of the available memory, so two root clients can use 80% between them. If an application has several root clients, set `WithMemoryBudget` on each one so that the budgets add up to the memory you want Dekaf to use. If it also creates clients without a root client, include the `SetBudget` value in that total.

## How Clients Share a Budget

The producers and consumers that use the same budget share it:

- With both producers and consumers, the producers get 75% and the consumers get 25%. With only one kind, it gets the whole budget.
- Each share is divided equally between the clients of that kind.
- A producer's buffer limit is one sixth of its part. The rest is left for memory that the buffer limit does not count, such as pooled buffers and requests in flight. A consumer's prefetch limit is its whole part.
- Dekaf recalculates the limits when a producer or consumer is built or disposed.

For example, with a budget of 600 MiB:

| Clients | Limit for each producer | Limit for each consumer |
|---------|------------------------:|------------------------:|
| 1 producer | 100 MiB | - |
| 2 producers | 50 MiB | - |
| 1 producer and 1 consumer | 75 MiB | 150 MiB |

### Minimum per client

An automatically sized producer always gets a buffer limit of at least 32 MiB, and an automatically sized consumer gets a prefetch limit of at least 16 MiB. With a small budget or many clients, these minimums can add up to more than the budget, so it is a target and not a hard cap.

## Explicit Limits

[`WithBufferMemory`](./producer-options.md#withbuffermemory) on a producer, or [`WithQueuedMaxMessagesKbytes`](./consumer-options.md#withqueuedmaxmessageskbytes) on a consumer, replaces the automatic limit for that client. Dekaf subtracts the value you set from the client's budget, then shares what is left between the automatically sized clients.

For example, with a budget of 600 MiB and one producer with `WithBufferMemory(200 * 1024 * 1024)`, the other clients share 400 MiB. The explicit limit is not reduced to fit the budget, and it is not divided by six. A busy producer can use several times its buffer limit in total, so allow for that when you set it.

A client with an explicit limit does not count as a producer or consumer in the 75% and 25% split.

## What the Budget Does Not Cover

The budget sizes producer buffers and consumer prefetch queues only. Share consumers and admin clients do not use it. The consumer's [`WithFetchBufferMemory`](./consumer-options.md#fetch-tuning) limit is separate.

To see the limit of each producer, read the `dekaf.producer.buffer.limit_bytes` [metric](../observability.md).
