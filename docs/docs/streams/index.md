---
sidebar_position: 1
description: "Dekaf.Streams runs stateful stream-processing topologies on Kafka 4.4+: a typed DSL, changelog-backed state, windows, joins and exactly-once processing."
---

# Stream Processing

`Dekaf.Streams` is a stream-processing library on top of the Dekaf client. You declare a topology of typed operators; the library runs it as a member of a Kafka streams group, keeps its state in changelog topics, and by default commits output, state and consumed offsets in one transaction.

:::caution Beta
The `Dekaf.Streams` packages are published as prereleases, for example `1.28.0-beta`. They are tested against real brokers, but the API may change in breaking ways between releases while feedback comes in. Install them with `dotnet add package Dekaf.Streams --prerelease`, and please report what works and what does not on [GitHub](https://github.com/thomhurst/Dekaf/issues).
:::

## Requirements

- **Kafka 4.4 or later** with the streams group protocol enabled, which is the default on clusters created with Kafka 4.2 or later. There is no fallback to consumer groups.
- The application's principal needs permission to read and write its topics and to create its internal topics. The group coordinator creates the internal topics when the first instance joins.

## Packages

| Package | Contents |
| --- | --- |
| `Dekaf.Streams` | Topology DSL, processor API, the runtime, in-memory state |
| `Dekaf.Streams.Storage.ZoneTree` | State kept on disk in ZoneTree, a managed LSM engine |
| `Dekaf.Streams.Extensions.Hosting` | Runs an application with the .NET generic host |
| `Dekaf.Streams.Testing` | `TopologyTestDriver` for tests without a broker |

## A first application

```csharp
using Dekaf.Serialization;
using Dekaf.Streams;

var topology = new StreamsBuilder("word-count");
topology.Stream("sentences", Serializers.String, Serializers.String)
    .SelectMany<string>(static (key, sentence, words) =>
    {
        foreach (var word in sentence.Split(' '))
        {
            words.Add(word);
        }
    })
    .GroupBy(static (key, word) => word, Serializers.String, Serializers.String)
    .Count("counts")
    .ToStream()
    .ToTopic("word-counts", Serializers.String, Serializers.Int64);

var streams = KafkaStreams.Create(topology.Build())
    .WithBootstrapServers("localhost:9092")
    .Build();

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

await streams.RunAsync(shutdown.Token);
```

When the token is cancelled, `RunAsync` finishes the record that each thread is processing, commits, closes its tasks, leaves the group and returns. It throws when the application fails. An instance with an [instance ID](#keeping-tasks-during-a-restart) keeps its place in the group instead of leaving.

The application id (`word-count`) is the streams group id and the prefix of every internal topic. This topology creates two:

- `word-count-counts-repartition`, because `GroupBy` changes the key and the count must see all records of a word in one partition;
- `word-count-counts-changelog`, which records every update of the `counts` store.

## Running with the generic host

```csharp
using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Extensions.Hosting;

var host = Host.CreateApplicationBuilder(args);
host.Services.AddDekafStreams(
    "word-count",
    topology => topology
        .Stream("sentences", Serializers.String, Serializers.String)
        .GroupByKey()
        .Count("counts")
        .ToStream()
        .ToTopic("sentence-counts", Serializers.String, Serializers.Int64),
    streams => streams.WithBootstrapServers(host.Configuration["Kafka:BootstrapServers"]!));

await host.Build().RunAsync();
```

The application starts and stops with the host and logs through the host's logger factory. If it fails, the hosted service faults, which stops the host under the default `BackgroundServiceExceptionBehavior`.

## How it runs

A topology is split into **subtopologies** wherever records pass through a repartition topic. Each subtopology runs as one **task** per input partition. A task owns its partitions, its processors and its own instance of every state store, and is executed by one thread at a time, so operators and stores need no locking.

The group coordinator assigns tasks to the members of the group. Each processing thread of each instance is one member. To scale out, start more instances with the same application id, or raise `WithThreads`. When the assignment changes, a thread finishes the record it is processing. A task that moves is then committed and closed where it was, and restored and resumed where it goes.

A new application starts at the beginning of its input topics: a partition without a committed offset is read from its oldest record. After a restart, each partition continues at its committed offset. If retention deleted the record at that offset, processing continues at the oldest record that is still on the topic. The deleted records are not processed, and a warning is logged.

`Topology.Describe()` prints the subtopologies, their topics and their stores.

## Keeping tasks during a restart

By default, an instance that stops leaves the group. Its tasks move to the other instances, which restore their state, and some tasks move again when the instance comes back. To avoid this during a short restart, such as a rolling deployment, give each instance an ID:

```csharp
using Dekaf.Streams;

Topology topology = null!;

var streams = KafkaStreams.Create(topology)
    .WithBootstrapServers("localhost:9092")
    .WithInstanceId(Environment.GetEnvironmentVariable("POD_NAME")!) // for example word-count-0
    .WithThreads(2)
    .Build();
```

The instance is then a static member of the group. If it stops and starts again with the same ID before the session timeout, it gets its previous tasks back, and the other instances keep theirs.

- **The ID must be unique** among the running instances of the application, and **the same after each restart**. The pod name of a Kubernetes `StatefulSet` fits; the pod name of a `Deployment` does not, because it changes.
- **While the instance is down, nobody processes its tasks.** Their input waits in Kafka and is processed after the restart.
- **The broker limits that time** with `group.streams.session.timeout.ms`, 45 seconds by default. If the instance is not back by then, its tasks move to the other instances. To change the timeout for one application, set `streams.session.timeout.ms` on its group. The broker rejects a value above `group.streams.max.session.timeout.ms`, which is 60 seconds by default.
- **Stopping an instance for good has the same delay.** Its tasks also wait for the session timeout before they move.
- **Each thread is a member of its own.** Its ID is the instance ID and the thread number: `word-count-0-0` and `word-count-0-1` in the example. If you restart with fewer threads, the tasks of the missing threads wait for the session timeout.
- **After a crash, the ID stays in use until the session timeout.** The restarted instance waits for that and logs a warning. The tasks may have moved by then, so it does not always get the same ones back. The same warning, repeated without end, means that two running instances have the same ID.

An instance ID keeps the tasks in place, not their state. Stores in memory are still restored in full after each restart. To restart quickly with large stores, also keep the [state on disk](#state).

## Processing guarantees

```csharp
using Dekaf.Streams;

Topology topology = null!;

var streams = KafkaStreams.Create(topology)
    .WithBootstrapServers("localhost:9092")
    .WithProcessingGuarantee(ProcessingGuarantee.ExactlyOnce) // the default
    .WithCommitInterval(TimeSpan.FromMilliseconds(100))       // the default
    .Build();
```

| Guarantee | What a commit does | After a failure |
| --- | --- | --- |
| `ExactlyOnce` (default) | Output records, changelog records and consumed offsets commit in one Kafka transaction | Uncommitted work is aborted and redone. Each input record affects output and state once |
| `AtLeastOnce` | Output is flushed, then offsets are committed, without a transaction | Input since the last commit is processed again, so output and state updates can repeat |

Exactly-once covers Kafka only. A side effect in your own code, such as an HTTP call, can run more than once.

Under exactly-once, consumers of your output topics must read with `IsolationLevel.ReadCommitted` to see only committed results, and they see them once per commit interval.

If an instance crashes with a transaction open, the broker aborts that transaction after the transaction timeout (`WithTransactionTimeout`, 10 seconds by default). Until then, read-committed consumers of the affected partitions wait.

Under exactly-once, the commit interval must not be longer than the transaction timeout, because the broker would abort each transaction before its commit. `Build()` throws an `InvalidOperationException` in that case. To commit less often than every 10 seconds, raise `WithTransactionTimeout` as well.

One record must not take longer than the transaction timeout either. A commit waits for the record that is being processed, so the broker can abort the transaction first, and the same records are then processed again. If a processor makes slow calls, set `WithTransactionTimeout` higher than the commit interval plus the longest time one record can take. The broker rejects a timeout above its `transaction.max.timeout.ms`, which is 15 minutes by default.

## State

Stores are in memory by default. When a task starts, its stores are rebuilt from their changelog topics before it processes anything, so in-memory state survives restarts and moves with the task. The cost is restore time: the whole changelog is read every time a task starts.

To keep state on disk, add `Dekaf.Streams.Storage.ZoneTree`:

```csharp
using Dekaf.Streams;
using Dekaf.Streams.Storage.ZoneTree;

Topology topology = null!;

var streams = KafkaStreams.Create(topology)
    .WithBootstrapServers("localhost:9092")
    .UseZoneTreeState("/var/lib/word-count/state")
    .Build();
```

- After a **clean shutdown**, each task leaves a checkpoint, and the next start reads only the changelog records written since.
- After a **crash**, there is no checkpoint. The local state may contain uncommitted writes, so it is discarded and rebuilt from the changelog.
- If the changelog **now starts after the checkpoint**, for example because records of the topic behind a table were deleted while the instance was stopped, the local state of that store is also discarded and rebuilt from the records that are left. The other stores of the task keep their state.
- If the checkpoint is **older than the changelog's `delete.retention.ms`** (24 hours by default) and the changelog was written to since, the local state of that store is also discarded and rebuilt in full, and a warning is logged. Compaction may have removed a delete that the instance never read, and the deleted key would come back. This happens when an instance was stopped for longer than that, or when a task ran on another instance for longer. Raise `delete.retention.ms` on the changelog to keep local state for longer. A table read with `StreamsBuilder.Table` follows the same rule with its source topic, but keeps its state when the checkpoint is already at the group's committed offset.
- Reading `delete.retention.ms` needs the `DescribeConfigs` permission on the topic. Without it, a warning is logged and 24 hours is assumed.
- If the changelog **was deleted and created again**, as in an [application reset](#changing-a-topology), the local state of that store belongs to the old topic. It is discarded, a warning is logged, and the store is rebuilt from the new changelog. The same applies to a table when its source topic was created again, or when the group has no committed offset for that topic.
- A checkpoint written by a version that did not store topic ids is ignored. The first start after such an upgrade discards the local state and restores in full.
- Instances that run on the same machine need separate directories. A task directory is locked while in use.

The changelog is always the source of truth; the directory is a cache of it. It is safe to delete while the instance is stopped.

Changelog topics are created with `cleanup.policy=compact`, so Kafka keeps the last record of each key however old it is. A window stays open until later input closes it, even if that takes days. When a window closes, its entries are deleted from the store and the changelog. The changelog of a window store also has a `retention.ms`, which Kafka does not apply while `cleanup.policy` is only `compact`. It lets the group detect changed windows; do not add `delete` to the policy.

A table read from a topic with `StreamsBuilder.Table` uses that topic as its changelog. Give such topics `cleanup.policy=compact`.

When such a table is restored, its records are deserialized and written to the store with the table's serializers, the same as when they are processed. Two encodings of one key, for example JSON with and without a space, are therefore one row. Compaction compares the key bytes and treats them as two keys, so use one encoding per topic when you delete keys: after a delete in one encoding is compacted away, an older record in the other encoding is restored.

### Window stores created by an earlier version

Earlier prereleases created the changelog of a window store with `cleanup.policy=compact,delete` and a retention of the window size, the grace period and 24 hours. Kafka could then delete the state of a window that was still open. An existing application still starts, but its topics keep those settings, and each start logs a warning. Change every window store's changelog once:

```bash
kafka-configs.sh --bootstrap-server localhost:9092 --alter \
  --topic <application id>-<store name>-changelog --add-config cleanup.policy=compact
```

The application can keep running while you do this. The warning continues, because the group keeps the settings it was created with. State that Kafka already deleted does not come back.

During a rolling upgrade, old and new instances can share the existing group. A group that the new version created does not accept instances of the earlier version.

### Settings of internal topics

`WithInternalTopicConfig` sets a topic configuration on every repartition and changelog topic of the application. For example, a broker rejects records with a timestamp more than one hour in the future by default, which stops an application that writes such a record to an internal topic. To accept them:

```csharp
using Dekaf.Streams;

var topology = new StreamsBuilder("orders");
topology.WithInternalTopicConfig("message.timestamp.after.max.ms", "9223372036854775807");
```

The input and output topics need the same setting; create them with it. `cleanup.policy`, `retention.ms` and `retention.bytes` cannot be set, because Kafka could then delete state or unprocessed records.

The settings are part of the topology, so on Kafka 4.4 they cannot be added to an existing group (see [Changing a topology](#changing-a-topology)). For an existing application, change the internal topics with `kafka-configs.sh` instead.

## Schema Registry

A topology accepts the Schema Registry serializers and deserializers for its topics and its stores, except that a store cannot use a serializer that writes [schema IDs in record headers](#schema-ids-in-record-headers). Source topics, repartition topics and stores need a serde that does both, so combine a pair with `Serde.Create`:

```csharp
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Streams;

using var registry = new SchemaRegistryClient(new SchemaRegistryConfig { Url = "http://localhost:8081" });

const string OrderSchema = """{"type":"object","properties":{"id":{"type":"integer"}}}""";
await using var serializer = new JsonSchemaRegistrySerializer<Order>(
    registry, OrderSchema, subjectNameStrategy: SubjectNameStrategy.AssociatedName);
await using var deserializer = new JsonSchemaRegistryDeserializer<Order>(registry);
ISerde<Order> orders = Serde.Create(serializer, deserializer);

var topology = new StreamsBuilder("orders");
topology.Stream("orders", Serializers.String, orders)
    .Where(static (key, order) => order.Id > 0)
    .ToTopic("valid-orders", Serializers.String, orders);

public sealed record Order(int Id);
```

- The topology does not dispose the serializer, the deserializer or the client. Dispose them after `RunAsync` returns.
- The first record that needs a schema waits for the registry. Records after it use the cached schema and do not wait. Under exactly-once, the wait counts towards the [transaction timeout](#processing-guarantees).
- A registry request that fails is a failure of the record, and goes to [`OnError`](#failures). With `Continue`, the record is skipped, so use `Fail` for failures that are temporary.
- If the application stops during the wait, the record is not skipped. The current commit interval is not committed, and its input is processed again after a restart. State on disk is then rebuilt from the changelog.
- A store's serde is called with the store's changelog topic, `<application id>-<store name>-changelog`, or with the source topic of a table. Subjects and topic associations are looked up for that name.

### Schema IDs in record headers

A store keeps only key and value bytes, so its serde cannot write the schema ID to a record header. A serializer with `SchemaIdSerializerStrategy.Header` works for `ToTopic`, `Repartition` and the value serde of `GroupBy`. For a store, including the key serde of the stream that is grouped, it is rejected with a `TopologyException` that names the store.

To keep a topic with header schema IDs in a store, combine a serializer that uses the default `Prefix` strategy with the default deserializer, which reads both formats:

```csharp
using System.Text.Json;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Streams;

using var registry = new SchemaRegistryClient(new SchemaRegistryConfig { Url = "http://localhost:8081" });

const string OrderSchema = """{"type":"object","properties":{"id":{"type":"integer"}}}""";
await using var deserializer = new JsonSchemaRegistryDeserializer<Order>(registry);

// Reads records with a header or a prefix, and stores values with a prefix.
await using var storeSerializer = new JsonSchemaRegistrySerializer<Order>(registry, OrderSchema);
ISerde<Order> storedOrders = Serde.Create(storeSerializer, deserializer);

// Writes the schema ID of output records to a header.
await using var headerSerializer = new JsonSchemaRegistrySerializer<Order>(
    registry,
    OrderSchema,
    (JsonSerializerOptions?)null,
    new JsonSchemaSerializerConfig { SchemaIdStrategy = SchemaIdSerializerStrategy.Header });

var topology = new StreamsBuilder("orders");
topology.Table("orders", "orders-store", Serializers.String, storedOrders)
    .ToStream()
    .ToTopic("order-updates", Serializers.String, headerSerializer);

public sealed record Order(int Id);
```

### Other serializers that need preparation

Any other serializer that implements `IAsyncSerializerPreparer<T>`, or deserializer that implements `IAsyncDeserializerPreparer<T>`, is prepared in the same way.

## Failures

A record that fails to deserialize or process goes to the handler set with `StreamsBuilder.OnError`:

```csharp
using Dekaf.Streams;

var topology = new StreamsBuilder("orders");
topology.OnError(error => error.Exception is FormatException
    ? ErrorResponse.DeadLetter("orders-dead-letter")
    : ErrorResponse.Fail);
```

| Response | Effect |
| --- | --- |
| `Fail` (default) | The application stops and `RunAsync` throws. Nothing from the current commit interval is committed |
| `Continue` | The record is skipped |
| `DeadLetter(topic)` | The record's original key, value, timestamp and headers are written to the topic, and it is skipped |

When an operator fails after earlier operators already forwarded output for the same record, that output is not withdrawn.

A table record that was skipped because it cannot be deserialized is also left out when the table is restored from its topic, so the table keeps the key's previous value after a restart. The handler is called again for such a record during restore: `Continue` and `DeadLetter` leave it out, without writing it to the dead-letter topic again, and `Fail` stops the application.

Compaction can remove the previous value. A topic with `cleanup.policy=compact` keeps only the last record of a key, also when that record cannot be deserialized. A table that is then restored from the beginning of the topic has no value for the key.

Failures that are not about one record are handled by the runtime:

- A commit that cannot complete, for example because the group rebalanced, is aborted. The affected tasks are rebuilt from committed state and their input is processed again.
- A member that the coordinator fenced, for example after a long pause, discards its uncommitted work and rejoins.
- A produce failure that a retry cannot fix, such as a record the broker rejects as too large, stops the application.

### Timestamps far in the future

Output, changelog, repartition and dead-letter records keep the timestamp of the input record. This includes a timestamp after the year 9999, for example from a producer that writes microseconds instead of milliseconds.

By default, Kafka rejects a record whose timestamp is more than one hour ahead of the broker's clock. A rejected record is a produce failure: it stops the application and does not go to `OnError`. If an input topic accepts such timestamps because its `message.timestamp.after.max.ms` is higher, set the same value on the output and dead-letter topics, and on the application's internal topics (`<application id>-…-repartition` and `<application id>-…-changelog`). The group coordinator creates the internal topics with the broker's default. Change the setting on the topics after the first start, or raise the broker's `log.message.timestamp.after.max.ms`.

## Observability

Logs go to the logger factory passed to `WithLoggerFactory`. Metrics are published on the `Dekaf.Streams` meter. [`AddDekafInstrumentation()`](../observability.md#quick-start) from `Dekaf.OpenTelemetry` collects it; without that package, add `.AddMeter("Dekaf.Streams")` to the `MeterProviderBuilder`.

| Instrument | Meaning |
| --- | --- |
| `dekaf.streams.records.processed` | Records processed, counted at commit |
| `dekaf.streams.records.dropped` | Records that operators dropped, counted at commit |
| `dekaf.streams.records.restored` | Changelog records applied while restoring state |
| `dekaf.streams.commits` | Completed commits |
| `dekaf.streams.commits.aborted` | Aborted commits |
| `dekaf.streams.commit.duration` | Commit time in seconds |
| `dekaf.streams.tasks.active` | Tasks currently owned |

An operator drops a record, and `dekaf.streams.records.dropped` counts it, for one of these reasons:

- The key is null and the operator needs one: a table, a join, an aggregation, or `Process` with per-key state.
- The value is null and the aggregation skips null values.
- Every window the record belongs to is closed. If this happens often, the grace period may be too short.
- The timestamp is negative, or so large that the window end exceeds `long.MaxValue`, in a windowed aggregation.

A record that several operators drop is counted once for each. Dropped records are also included in `dekaf.streams.records.processed`. Records that `OnError` skips, that `Where` filters out, or that find no match in a `Join` are not counted as dropped.

The underlying producers and consumers publish the client metrics described in [Observability](../observability.md). The group itself can be inspected with the [streams group admin API](../admin/streams-group-management.md).

## Performance

Per record, the topology engine deserializes once at the source, makes one virtual call per operator, serializes once per sink or store write, and allocates nothing of its own. Deserializing into a reference type allocates what your serde allocates.

The runtime adds, per record written to Kafka, one copy of the serialized key and value and one `ProducerMessage` object. A consumed record that has headers gets one copy of them.

## Changing a topology

Kafka 4.4 does not let a streams group change its topology. When a changed topology is started under an existing application id, the coordinator rejects it and `RunAsync` throws a `StreamsException` that says so. Use a new application id for a changed topology, or stop every instance and delete the group and its internal topics first.

Deleting the group and its internal topics resets the application: the next start reads its input from the beginning with empty state. State on disk does not have to be deleted. The application detects that it belongs to the deleted topics and discards it. Records that are already on the output topics stay there.

Operator and store names are part of the topology: they name the internal topics. Renaming a stateful operator starts it with empty state.

For a window store, the coordinator compares only the sum of the window size and the grace period. It does not detect a change that keeps the sum, or a changed advance of hopping windows. Use a new application id for those changes too, because the stored windows no longer match.

## Current limits

- No stream-stream joins, foreign-key joins or global tables. Joins are stream-table.
- Windows are tumbling and hopping. No session or sliding windows.
- No timers or punctuation in the processor API.
- A table supports `ToStream` and being joined against; it has no `Where` or `Select` of its own.
- Standby and warmup tasks are acknowledged but not kept up to date. A task that moves restores from its changelog.
- Stores cannot be queried from outside the topology.
