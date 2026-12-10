---
sidebar_position: 3
description: "Complete reference for every consumer setting, covering connection, group coordination, offsets, fetch and session tuning, subscription, and rebalancing."
---

# Consumer Options

Complete reference for all consumer configuration options.

These methods are available anywhere a `ConsumerBuilder<TKey,TValue>` is used, including dependency injection registration:

```csharp
// Before: DI examples only showed connection and group settings.
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumer<string, string>(consumer => consumer
        .WithBootstrapServers("localhost:9092")
        .WithGroupId("orders"));
});

// After: DI uses the full consumer builder.
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumer<string, string>(consumer => consumer
        .WithBootstrapServers("localhost:9092")
        .WithGroupId("orders")
        .WithFetchMinBytes(1024)
        .WithFetchMaxBytes(50 * 1024 * 1024)
        .WithPrefetchPipelineDepth(4)
        .WithSaslScramSha512("user", "password")
        .SubscribeTo("orders"));
});
```

## Configuration Binding

`Dekaf.Extensions.DependencyInjection` can bind consumer settings from an `IConfiguration` section. Keys use `ConsumerOptions` property names:

```json
{
  "Kafka": {
    "Consumers": {
      "Orders": {
        "BootstrapServers": [
          "broker1:9092",
          "broker2:9092"
        ],
        "ClientId": "orders-consumer",
        "GroupId": "orders",
        "AutoOffsetReset": "Earliest",
        "OffsetCommitMode": "Manual",
        "FetchMinBytes": 1024,
        "FetchMaxBytes": 52428800,
        "FetchBufferMemoryBytes": 104857600,
        "FetchMaxWaitMs": 500,
        "MaxPollRecords": 500,
        "UseTls": true
      }
    }
  }
}
```

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumer<string, Order>(
        builder.Configuration.GetSection("Kafka:Consumers:Orders"),
        consumer => consumer
            .WithValueDeserializer(new JsonSerializer<Order>())
            .SubscribeTo("orders"));
});
```

Configuration is applied before the optional fluent callback, so fluent calls can override values from `appsettings.json`.

| Fluent API | Config key | Notes |
|------------|------------|-------|
| `WithBootstrapServers(...)` | `BootstrapServers` | Server list (prefer `params string[]` in code; comma-separated string and JSON arrays are also supported) |
| `WithClientId(...)` | `ClientId` | String |
| `WithClientDnsLookup(...)` | `ClientDnsLookup` | `UseAllDnsIps` or `ResolveCanonicalBootstrapServersOnly` |
| `WithBootstrapResolveTimeout(...)` | `BootstrapResolveTimeoutMs` | Milliseconds; default 120000 |
| `WithProxy(...)` | `Proxy` | Proxy URI string, such as `socks5h://proxy.example:1080`. See [SOCKS5 proxy](./proxy.md) |
| `WithGroupId(...)` | `GroupId` | String |
| `WithGroupInstanceId(...)` | `GroupInstanceId` | String |
| `WithClientRack(...)` | `ClientRack` | String; Kafka `client.rack`, default none. See [WithClientRack](#withclientrack) |
| `WithGroupRemoteAssignor(...)` | `GroupRemoteAssignor` | Common values: `uniform`, `range` |
| `WithOffsetCommitMode(...)` | `OffsetCommitMode` | `Auto` or `Manual` |
| `WithOffsetStoreTiming(...)` | `OffsetStoreTiming` | `AfterProcessing` (default, at-least-once) or `OnDelivery` (at-most-once) |
| `WithAutoOffsetStore(...)` | `EnableAutoOffsetStore` | Boolean; disable for explicit `StoreOffset` acknowledgment |
| `WithAutoCommitInterval(...)` | `AutoCommitIntervalMs` | Milliseconds |
| `WithAutoOffsetReset(...)` | `AutoOffsetReset` | `Latest`, `Earliest`, `None` |
| `WithAutoOffsetResetByDuration(...)` | `AutoOffsetReset`, `AutoOffsetResetDuration` | Use `AutoOffsetReset: ByDuration` plus a duration, or Kafka-style `by_duration:PT24H` |
| `WithAutoOffsetResetNewPartitions(...)` | `AutoOffsetResetNewPartitions` | Optional KIP-1327 policy for newly-expanded partitions; `Latest` or `Earliest` |
| `WithAutoOffsetResetNewPartitionsByDuration(...)` | `AutoOffsetResetNewPartitions`, `AutoOffsetResetNewPartitionsDuration` | Optional independent duration policy for newly-expanded partitions |
| `WithFetchMinBytes(...)` | `FetchMinBytes` | Bytes |
| `WithFetchMaxBytes(...)` | `FetchMaxBytes` | Bytes |
| `WithFetchBufferMemory(...)` | `FetchBufferMemoryBytes` | Aggregate raw Fetch response bytes; default 100 MiB |
| `WithMaxPartitionFetchBytes(...)` | `MaxPartitionFetchBytes` | Bytes |
| `WithMaxDecompressedBatchBytes(...)` | `MaxDecompressedBatchBytes` | Bytes one fetched batch may decompress to; default 100 MiB |
| `WithFetchMaxWait(...)` | `FetchMaxWaitMs` | Milliseconds |
| `WithFetchSessions(...)` | `EnableFetchSessions` | Boolean |
| `WithMaxPollRecords(...)` | `MaxPollRecords` | Integer |
| `WithRecordFilter(...)` | Runtime callback | Allocation-free invocation path before key/value deserialization; user predicates must avoid allocations to preserve zero-allocation delivery. See [Filtering and routing](../consumer/filtering-and-routing.md) |
| `WithMaxPollInterval(...)` | `MaxPollIntervalMs` | Milliseconds |
| `WithSessionTimeout(...)` | `SessionTimeoutMs` | Milliseconds |
| `WithHeartbeatInterval(...)` | `HeartbeatIntervalMs` | Milliseconds |
| `WithRebalanceTimeout(...)` | `RebalanceTimeoutMs` | Broker-visible KIP-848 rebalance window in milliseconds; default 60000 |
| `WithRequestTimeout(...)` | `RequestTimeoutMs` | Milliseconds; Kafka `request.timeout.ms`, default 30000 |
| `WithDefaultApiTimeout(...)` | `DefaultApiTimeoutMs` | Milliseconds; Kafka `default.api.timeout.ms`, default 60000 |
| `WithRetryBackoff(...)` | `RetryBackoffMs` | Milliseconds; Kafka `retry.backoff.ms`, default 100 |
| `WithRetryBackoffMax(...)` | `RetryBackoffMaxMs` | Milliseconds; Kafka `retry.backoff.max.ms`, default 1000 |
| `WithReconnectBackoff(...)` | `ReconnectBackoffMs` | Milliseconds; Kafka `reconnect.backoff.ms`, default 50; `0` disables the delay |
| `WithReconnectBackoffMax(...)` | `ReconnectBackoffMaxMs` | Milliseconds; Kafka `reconnect.backoff.max.ms`, default 1000, or `ReconnectBackoffMs` when only that key is set |
| `WithCheckCrcs(...)` | `CheckCrcs` | Boolean; Kafka `check.crcs`, default `true` |
| `WithIsolationLevel(...)` | `IsolationLevel` | `ReadUncommitted` or `ReadCommitted` |
| `WithPartitionEof(...)` | `EnablePartitionEof` | Boolean |
| `WithQueuedMinMessages(...)` | `QueuedMinMessages` | Integer; `1` turns prefetching off, every higher value turns it on |
| `WithQueuedMaxMessagesKbytes(...)` | `QueuedMaxMessagesKbytes` | KiB; omit to keep auto-tuning |
| `WithPrefetchPipelineDepth(...)` | `PrefetchPipelineDepth` | Integer |
| `WithConnectionsMaxIdle(...)` | `ConnectionsMaxIdleMs` | Milliseconds; `-1` disables |
| `WithConnectionTimeout(...)` | `ConnectionTimeout` | TimeSpan |
| `WithConnectionTimeoutMax(...)` | `ConnectionTimeoutMax` | TimeSpan; Kafka `socket.connection.setup.timeout.max.ms` |
| `WithTcpKeepAlive(...)` | `EnableTcpKeepAlive`, `TcpKeepAliveTime`, `TcpKeepAliveInterval`, `TcpKeepAliveRetryCount` | Socket keepalive |
| `WithSocketSendBufferBytes(...)` | `SocketSendBufferBytes` | Bytes; Kafka `send.buffer.bytes`, `0` (default) uses the OS default |
| `WithSocketReceiveBufferBytes(...)` | `SocketReceiveBufferBytes` | Bytes; Kafka `receive.buffer.bytes`, `0` (default) uses the OS default |
| `WithConnectionsPerBroker(...)` | `ConnectionsPerBroker` | Integer |
| `WithAdaptiveConnections(...)` | `EnableAdaptiveConnections`, `MaxConnectionsPerBroker` | Set `EnableAdaptiveConnections` to `false` to disable |
| `WithAdaptiveFetchSizing(...)` | `EnableAdaptiveFetchSizing`, `AdaptiveFetchSizingOptions` | Bind nested adaptive sizing fields |
| `UseTls(...)` | `UseTls`, `TlsConfig` | `TlsConfig` can bind certificate path fields |
| `WithRemoteCertificateValidationCallback(...)` | Runtime callback | Custom TLS certificate validation |
| `WithSaslPlain(...)` / `WithSaslScramSha512(...)` | `SaslMechanism`, `SaslUsername`, `SaslPassword` | `SaslMechanism` values match the enum names |
| `WithSaslScramSha256DelegationToken(...)` / `WithSaslScramSha512DelegationToken(...)` | `SaslMechanism`, `SaslUsername`, `SaslPassword`, `SaslScramTokenAuth` | Set `SaslScramTokenAuth` to `true` (default `false`). See [Delegation tokens](../security/sasl.md#delegation-tokens) |
| `WithSaslScramMaxIterations(...)` | `SaslScramMaxIterations` | Integer; default 1000000. See [Server iteration limit](../security/sasl.md#server-iteration-limit) |
| `WithGssapi(...)` | `SaslMechanism`, `GssapiConfig` | Use `SaslMechanism: Gssapi` |
| `WithOAuthBearer(...)` | `SaslMechanism`, `OAuthBearerConfig` | Use `SaslMechanism: OAuthBearer` |
| `WithOAuthBearerJwtBearer(...)` | Runtime callback | Signs JWT assertions with RSA/ECDSA keys |
| `WithAwsMskIam(...)` | `SaslMechanism`, `AwsMskIamConfig` | Use `SaslMechanism: AwsMskIam`. See [AWS_MSK_IAM](../security/sasl.md#aws_msk_iam-amazon-msk-iam) |
| `WithMetadataMaxAge(...)` | `MetadataMaxAgeMs` | How often the client refreshes cluster metadata, in milliseconds; Kafka `metadata.max.age.ms`. Minimum 1, default 900000 (15 minutes) |
| `WithMetadataRecoveryStrategy(...)` | `MetadataRecoveryStrategy` | `None` or `Rebootstrap` |
| `WithMetadataClusterCheck(...)` | `MetadataClusterCheckEnabled` | KIP-1242 identity check; default `true`, ignored with `None` recovery |
| `WithAllowAutoCreateTopics(...)` | `AllowAutoCreateTopics` | Boolean; Kafka `allow.auto.create.topics`, default `false` |
| `WithMetricsPush(...)` | `EnableMetricsPush` | Boolean; Kafka `enable.metrics.push` (KIP-714 telemetry), default `true` |
| `WithMetadataRecoveryRebootstrapTrigger(...)` | `MetadataRecoveryRebootstrapTriggerMs` | Milliseconds |
| `WithRetryPolicy(...)` | Code only | In-place retries in hosted services; default none. See [WithRetryPolicy](#withretrypolicy) |

Topics, deserializers, rebalance listeners, interceptors, and retry policies are objects or runtime choices, so configure those in the fluent callback.

## Connection Settings

### WithBootstrapServers

Kafka broker addresses. Prefer the typed `params string[]` overload in code; the single-string overload remains a convenience for configuration-style comma-separated values.

```csharp
.WithBootstrapServers("localhost:9092")
.WithBootstrapServers("broker1:9092", "broker2:9092")
.WithBootstrapServers("broker1:9092,broker2:9092")
```

### WithClientId

Client identifier:

```csharp
.WithClientId("order-processor")
```

## Consumer Group Settings

### WithGroupId

Consumer group identifier (required for group consumption):

```csharp
.WithGroupId("order-processors")
```

### WithGroupInstanceId

Static membership ID for faster rebalances:

```csharp
.WithGroupInstanceId("instance-1")
```

### WithClientRack

The rack or availability zone that the consumer runs in, Kafka's `client.rack`:

```csharp
.WithClientRack("eu-west-1a")
```

Use the same names as the brokers' `broker.rack` setting. The consumer sends its rack to the brokers, which can use it in two ways:

- **Fetching from a nearby replica:** the partition leader can direct the consumer to a replica in its own rack, which reduces traffic between zones. The brokers must set `replica.selector.class` to `org.apache.kafka.common.replica.RackAwareReplicaSelector`; by default, consumers always read from the leader. If the replica fails, the consumer returns to the leader.
- **Assigning partitions:** the consumer sends its rack when it joins a group, so a rack-aware assignor on the broker can take it into account.

By default no rack is set, and the consumer fetches from partition leaders.

## Offset Management

### WithOffsetCommitMode

How offsets are committed (matches Kafka's `enable.auto.commit`):

```csharp
.WithOffsetCommitMode(OffsetCommitMode.Auto)    // Automatic commit in background (default)
.WithOffsetCommitMode(OffsetCommitMode.Manual)  // You call CommitAsync() explicitly
```

### Processing Guarantees

Intent-level methods that configure commit mode, offset storage, and staging timing together
(see [Delivery Semantics](../consumer/delivery-semantics.md)):

```csharp
.WithAtLeastOnceProcessing()  // The default, stated explicitly: offsets become committable
                              // only after the loop demonstrably processed the record
.WithAtMostOnceProcessing()   // Confluent-style: offsets committable at delivery,
                              // before processing runs
.WithAutoOffsetStore(false)   // Strict at-least-once: only offsets you pass to
                              // StoreOffset(...) are ever committed
.WithOffsetStoreTiming(OffsetStoreTiming.AfterProcessing) // Granular knob behind the
                              // intent methods (AfterProcessing | OnDelivery)
```

### WithAutoCommitInterval

Control how often offsets are committed in Auto mode:

```csharp
.WithAutoCommitInterval(TimeSpan.FromSeconds(5))
```

The interval must be at least 1 ms. Zero, negative, and sub-millisecond values throw `ArgumentOutOfRangeException`. To turn off automatic commits, use `WithOffsetCommitMode(OffsetCommitMode.Manual)`.

### WithAutoOffsetReset

Where to start when no committed offset exists:

```csharp
.WithAutoOffsetReset(AutoOffsetReset.Latest)    // New messages only (default)
.WithAutoOffsetReset(AutoOffsetReset.Earliest)  // From beginning
.WithAutoOffsetReset(AutoOffsetReset.None)      // Throw exception
.WithAutoOffsetResetByDuration(TimeSpan.FromHours(24))
```

Configuration can use either a separate duration value:

```json
{
  "AutoOffsetReset": "ByDuration",
  "AutoOffsetResetDuration": "24:00:00"
}
```

or Kafka's ISO-8601 form:

```json
{
  "AutoOffsetReset": "by_duration:PT24H"
}
```

With KIP-1327, newly-expanded partitions can use an independent policy. No released Kafka version ships KIP-1327 yet (Kafka 4.4.0 ships `ConsumerGroupHeartbeat` v0-1), so until then Dekaf applies the base policy to every partition:

```csharp
.WithAutoOffsetResetNewPartitions(AutoOffsetReset.Earliest)
.WithAutoOffsetResetNewPartitionsByDuration(TimeSpan.FromHours(1))
```

Use `AutoOffsetResetNewPartitions` and `AutoOffsetResetNewPartitionsDuration` for configuration binding. If unset, newly-expanded partitions use the base policy above. Committed offsets still take precedence.

## Fetch Settings

### WithMaxPollRecords

Maximum messages per poll:

```csharp
.WithMaxPollRecords(500)  // Default: 500
```

### Fetch Tuning

Control how data is fetched from brokers:

```csharp
.WithFetchMinBytes(1024)
.WithFetchMaxBytes(50 * 1024 * 1024)
.WithFetchBufferMemory(100L * 1024 * 1024)
.WithMaxPartitionFetchBytes(4 * 1024 * 1024)
.WithFetchMaxWait(TimeSpan.FromMilliseconds(500))
.WithFetchSessions(enabled: true)
```

`WithFetchMaxWait` is the longest time a broker holds a fetch while it has fewer than `WithFetchMinBytes`
bytes to return. With the default minimum of 1 byte, the broker answers as soon as a record arrives, so a
longer wait lowers the CPU use of a caught-up consumer without delaying new records. A partition that you
resume, seek or assign while a fetch to the same broker is waiting can be fetched only after that fetch
returns; lower the wait if that matters more to you.

`WithFetchBufferMemory` bounds the exact aggregate bytes held by raw Fetch responses
across brokers and pipelined requests. It must be at least the configured `FetchMaxBytes`.
An adaptive or oversized first-batch response larger than the limit is admitted only when
it is the sole reservation. Coordinator responses do not consume this budget. Observe current pressure through
`dekaf.consumer.fetch_buffer.used_bytes`, `free_bytes`,
`depleted_percent`, and `depleted_duration`.

The fetch buffer counts bytes as they arrive from the broker, which are compressed when the producer
compressed them. The consumer decompresses each compressed batch whole before reading its records, and
counts the decompressed batches against the same budget while it holds them. A response's own bytes
do not count against its batches: one response can always decompress up to the budget. When
decompressed batches fill it, the consumer keeps the batches it has parsed and fetches the rest of the
response again after the application consumes, so a consumer of highly compressed data under a tight
budget fetches some data twice. One batch per response may go past the budget so the consumer always
makes progress. `WithMaxDecompressedBatchBytes` bounds each batch:

```csharp
.WithMaxDecompressedBatchBytes(100 * 1024 * 1024) // Default: 100 MiB, as librdkafka
```

The records before a batch that would decompress to more are delivered first. Then the partition fails with
a `ConsumeException` that names the batch's offsets, and the partition stays at the batch. If the application
keeps consuming without skipping it, the consumer fetches the batch again after `RetryBackoffMs`, doubling the
wait with each repeat up to 30 seconds; a seek, rebalance or assignment change starts it over. Raise the limit
if a producer legitimately writes batches that large, or skip the batch with
`consumer.Seek(exception.SkipOffset!.Value)`. Under read_committed, a batch of an aborted transaction is
skipped instead, since its records are never delivered. The limit stops a small, highly compressed batch, written by
mistake or by anyone who can write to the topic, from making every consumer of the topic allocate gigabytes.
For zstd, a batch whose decoding window is larger than both the limit and 128 MiB fails the same way.

### WithQueuedMinMessages

Whether the consumer fetches messages in the background before the application asks for them:

```csharp
.WithQueuedMinMessages(1)       // Prefetching off: fetch on demand
.WithQueuedMinMessages(100_000) // Default: prefetching on
```

The value is a switch, not a message count. Every value above `1` behaves the same, so lowering it from `100000` to `500` does not reduce memory use. To limit the memory that prefetched messages use, set [`WithQueuedMaxMessagesKbytes`](#withqueuedmaxmessageskbytes).

### WithQueuedMaxMessagesKbytes

Maximum size of the messages the consumer prefetches, in KiB:

```csharp
.WithQueuedMaxMessagesKbytes(64 * 1024)  // 64 MiB
```

Default: auto-tuned from the [memory budget](./memory-budget.md) of the root client that created the consumer, or from the process-wide budget if there is no root client.

### WithCheckCrcs

Whether the consumer verifies the CRC-32C checksum of each record batch that it fetches, Kafka's `check.crcs`:

```csharp
.WithCheckCrcs(true)  // Default
.WithCheckCrcs(false) // Less CPU work, but corrupted batches are not detected
```

`ForHighThroughput()` turns the check off. To keep it, call `WithCheckCrcs(true)` after the preset. See [Presets](./presets.md#consumer-presets).

## Session Settings

### WithSessionTimeout

Dekaf retries transient heartbeat failures within this window, measured from the last successful
heartbeat. Once the window expires, the consumer rejoins the group. With KIP-848, the broker
setting `group.consumer.session.timeout.ms` controls how long Kafka waits before evicting a member.

```csharp
.WithSessionTimeout(TimeSpan.FromSeconds(45)) // Default
```

### WithHeartbeatInterval

Dekaf uses this fallback until a heartbeat response supplies a positive interval. The broker
controls the heartbeat cadence with `group.consumer.heartbeat.interval.ms`.

```csharp
.WithHeartbeatInterval(TimeSpan.FromSeconds(3)) // Default
```

### WithMaxPollInterval

The longest time between polls, Kafka's `max.poll.interval.ms`. A member that does not poll within it leaves the group and gives up its partitions:

```csharp
.WithMaxPollInterval(TimeSpan.FromMinutes(5)) // Default
```

The client enforces this limit and does not send it to the broker.

### WithRebalanceTimeout

The KIP-848 rebalance timeout that the consumer sends on its group heartbeats: the time it has to give up the partitions a rebalance moves away from it. It also bounds how long a join is retried and the automatic commit of revoked offsets:

```csharp
.WithRebalanceTimeout(TimeSpan.FromSeconds(60)) // Default
```

The Java consumer sends its `max.poll.interval.ms` (5 minutes by default) as this timeout. Dekaf sends `RebalanceTimeoutMs`, which is set separately.

## Subscription

### Topic creation on upgrade

In 1.32.0, a standalone consumer could create a missing topic during a routine metadata refresh after subscribing by name or assigning a partition, even before polling. Earlier versions could also trigger creation when resolving offsets for a manual assignment. The broker used its default partition count and configuration.

Consumers now leave missing topics for a producer or admin to create by default. Applications that relied on consumer creation can opt in with `.WithAllowAutoCreateTopics(true)` when the broker enables `auto.create.topics.enable`. For consumers created from a shared `KafkaClient`, configure `KafkaClientBuilder` instead. Its setting also applies to producer metadata lookups and admin topic descriptions.

### SubscribeTo

Subscribe to topics during build:

```csharp
.SubscribeTo("orders")
.SubscribeTo("orders", "payments", "notifications")
```

### SubscribeToPattern

Subscribe with a broker-side topic name pattern:

```csharp
.SubscribeToPattern("orders-.*")
```

Kafka evaluates the pattern on the broker using RE2/J-compatible syntax. Dekaf sends the pattern as-is; .NET regular expression syntax is not translated.

Server-side pattern subscription requires Kafka 4.1+ brokers with `ConsumerGroupHeartbeat` v1. Use `Subscribe(Func<string, bool>)` on `IKafkaConsumer` when you need arbitrary .NET predicates or compatibility with older brokers. That overload remains client-side and refreshes metadata to find matching topics.

## Rebalancing

### WithRebalanceListener

Get notified of partition changes. If the listener also implements
`IPartitionStopListener`, `OnPartitionsStoppedAsync` runs during graceful
`CloseAsync` or `DisposeAsync` with the current assignment before final
auto-commit, `LeaveGroup`, assignment cleanup, and resource disposal:

```csharp
.WithRebalanceListener(new MyRebalanceListener())
.WithPartitionStopTimeout(TimeSpan.FromSeconds(30)) // Default: 5 seconds
```

`WithRebalanceListener` also accepts `IConsumerAwareRebalanceListener`. Its callbacks receive an
`IRebalanceConsumer` view with safe commit, seek, pause/resume, metadata, and offset
operations. The view is invalidated as soon as the callback completes.

`WithPartitionStopTimeout` bounds how long shutdown awaits the stop callback. When
the timeout expires, Dekaf cancels the callback token and continues local cleanup;
a callback that ignores cancellation can continue running after the consumer has
closed. Caller cancellation or `WithDefaultApiTimeout` can shorten the available
window. `ConsumerCloseOptions` only controls group-membership behavior and does not
override this timeout.

## Networking

### WithRequestTimeout

How long the consumer waits for a broker to answer a request, Kafka's `request.timeout.ms`:

```csharp
.WithRequestTimeout(TimeSpan.FromSeconds(30)) // Default
```

It also bounds fetching committed offsets, including retries, and the request that leaves the group on unsubscribe. When the consumer resolves start positions from the offset reset policy, it limits how long failed lookups are retried, but does not cancel a lookup that is already in progress.

Keep the request timeout longer than `WithFetchMaxWait`, because a broker with no new records holds a fetch request open for that long.

For a consumer created from a shared `KafkaClient`, the client's request timeout applies to each request. `WithRequestTimeout` on the consumer then only applies to those offset and leave operations. A start position lookup in progress can therefore outlast the consumer's value, up to the client's request timeout for each request.

### WithDefaultApiTimeout

Total time that one consumer operation can take, Kafka's `default.api.timeout.ms`:

```csharp
.WithDefaultApiTimeout(TimeSpan.FromSeconds(60)) // Default
```

It covers the whole operation, including metadata lookups, finding the group coordinator and retries, while `WithRequestTimeout` limits a single request. It applies to initialization, `CommitAsync`, reading committed offsets, querying watermarks, looking up offsets by timestamp, and `CloseAsync`. An operation that takes longer fails with a `KafkaTimeoutException`. `DisposeAsync` uses this value or 30 seconds, whichever is shorter, as the time limit for closing the consumer.

The timeout does not apply to the `ConsumeAsync`, `ConsumeBatchAsync` and `ConsumeRawBatchAsync` streams. Use their cancellation token to stop them.

### WithRetryBackoff / WithRetryBackoffMax

Delay before the client retries a failed broker request, Kafka's `retry.backoff.ms` and `retry.backoff.max.ms`:

```csharp
.WithRetryBackoff(TimeSpan.FromMilliseconds(100)) // Default
.WithRetryBackoffMax(TimeSpan.FromSeconds(1))     // Default
```

The consumer uses this delay when it retries requests such as offset commits, offset lookups and metadata requests. A partition whose fetch fails with a temporary broker error is not fetched again until the initial delay has passed. The delay doubles after each consecutive failure, up to the maximum, and then varies by ±20% so that clients do not all retry at the same moment. If the maximum is lower than the initial delay, the initial delay applies to every retry. Setting either value to zero removes the delay.

### WithRetryPolicy

Retry a message in place when its handler fails in a [hosted service](../hosted-services.md#failure-handling):

```csharp
.WithRetryPolicy(new FixedDelayRetryPolicy
{
    Delay = TimeSpan.FromMilliseconds(100),
    MaxAttempts = 3
})
```

`KafkaConsumerService` and `KafkaShareConsumerService` use this policy when their constructor receives none. A policy passed to the constructor takes precedence. The consumer itself does not use the policy, so it has no effect on fetching or on messages that you consume without a hosted service.

### WithConnectionsMaxIdle

Maximum time an unused broker connection stays open before the client closes it:

```csharp
.WithConnectionsMaxIdle(TimeSpan.FromMinutes(9)) // Default: 540000ms
.WithConnectionsMaxIdle(Timeout.InfiniteTimeSpan) // Disable idle reaping
```

The default is 9 minutes, slightly below Kafka's broker-side `connections.max.idle.ms` default of 10 minutes. Connections with in-flight requests are not reaped.

### WithConnectionTimeout

Maximum time allowed for socket connection setup, including TLS and SASL handshakes:

```csharp
.WithConnectionTimeout(TimeSpan.FromSeconds(10))
```

Set a larger maximum to enable KIP-601 adaptive setup deadlines. Consecutive failures grow the effective timeout exponentially with ±20% jitter, capped at the maximum. A successful setup resets it. Reconnect backoff remains separate.

```csharp
.WithConnectionTimeout(TimeSpan.FromSeconds(10))
.WithConnectionTimeoutMax(TimeSpan.FromSeconds(127))
```

When only `WithConnectionTimeout` is set, the maximum follows the initial value, preserving fixed-timeout behavior. Failure progression follows the broker ID plus advertised `host:port`. DNS address rotation for that broker and endpoint retains it; a different broker ID or advertised endpoint starts fresh.

### WithReconnectBackoff / WithReconnectBackoffMax

Delay before the client connects again to a broker after a failed connection attempt, Kafka's `reconnect.backoff.ms` and `reconnect.backoff.max.ms`:

```csharp
.WithReconnectBackoff(TimeSpan.FromMilliseconds(50)) // Default
.WithReconnectBackoffMax(TimeSpan.FromSeconds(1))    // Default
```

The delay doubles after each consecutive failure to connect to the same broker, up to the maximum, and then varies by ±20%. A successful connection resets it. `TimeSpan.Zero` as the initial delay disables the delay.

If you set only `WithReconnectBackoff`, the maximum uses the same value, so the delay does not grow. Set both to keep exponential growth. Building the consumer fails when the maximum is lower than the initial delay.

### WithMetadataMaxAge

How often the client refreshes its view of the cluster (brokers, topics and partition leaders) in the background, Kafka's `metadata.max.age.ms`:

```csharp
.WithMetadataMaxAge(TimeSpan.FromMinutes(15)) // Default
```

Routing errors, such as a moved partition leader, also trigger a refresh, so a shorter interval is mainly useful to discover new partitions sooner. The interval must be between 1 millisecond and about 49.7 days (about 24.8 days in the .NET Standard 2.0 build). The configuration key is `MetadataMaxAgeMs`, in milliseconds.

For consumers created from a shared `KafkaClient`, set the metadata age, the retry backoff and the reconnect backoff on `KafkaClientBuilder` instead; the consumer methods throw `InvalidOperationException`.

### WithTcpKeepAlive

Enable, disable, or tune TCP keepalive probes:

```csharp
.WithTcpKeepAlive(false) // Disable keepalive
.WithTcpKeepAlive(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30), retryCount: 3)
```

### WithSocketSendBufferBytes / WithSocketReceiveBufferBytes

TCP socket buffer sizes. A larger receive buffer can improve fetch throughput, for example on a link with high latency:

```csharp
.WithSocketSendBufferBytes(1_048_576)    // 1 MiB send buffer
.WithSocketReceiveBufferBytes(1_048_576) // 1 MiB receive buffer
```

The default, `0`, uses the operating system's default. For consumers created from a shared `KafkaClient`, set these on `KafkaClientBuilder` instead; the consumer methods throw `InvalidOperationException`.

## Security

### UseTls

Enable TLS:

```csharp
.UseTls()
.UseTls(tlsConfig)
.UseMutualTls(caCert, clientCert, clientKey)
```

Custom TLS certificate validation can be attached for pinning or private PKI.
Setting a callback enables TLS for the connection.

```csharp
.WithRemoteCertificateValidationCallback((sender, cert, chain, errors) =>
    errors == SslPolicyErrors.None)
```

### SASL Authentication

```csharp
.WithSaslPlain("username", "password")
.WithSaslScramSha256("username", "password")
.WithSaslScramSha512("username", "password")
.WithSaslScramSha256DelegationToken(tokenId, tokenHmac)
.WithSaslScramSha512DelegationToken(tokenId, tokenHmac)
.WithAwsMskIam()
.WithOAuthBearerJwtBearer(options =>
{
    options.TokenEndpoint = "https://auth.example.com/oauth2/token";
    options.ClientId = "my-kafka-client";
    options.PrivateKey = rsaOrEcdsaPrivateKey;
    options.Audience = "kafka";
    options.Scopes = ["kafka:consume"];
})
```

See [SASL Authentication](../security/sasl.md) for each mechanism, including [delegation tokens](../security/sasl.md#delegation-tokens), [Amazon MSK IAM](../security/sasl.md#aws_msk_iam-amazon-msk-iam) and the [SCRAM iteration limit](../security/sasl.md#server-iteration-limit) (`WithSaslScramMaxIterations`).

## Serialization

### WithKeyDeserializer / WithValueDeserializer

Custom deserializers:

```csharp
.WithKeyDeserializer(new JsonSerializer<OrderKey>())
.WithValueDeserializer(new JsonSerializer<Order>())
```

## Advanced Settings

### WithPartitionEof

Receive notification when reaching end of partition. Under `IsolationLevel.ReadCommitted` the end is the
last stable offset, so EOF fires even while a transaction is open on the partition:

```csharp
.WithPartitionEof(true)
```

### WithIsolationLevel

For transactional reads:

```csharp
.WithIsolationLevel(IsolationLevel.ReadCommitted)    // Only committed messages
.WithIsolationLevel(IsolationLevel.ReadUncommitted)  // All messages (default)
```

## Observability

### WithLoggerFactory

```csharp
.WithLoggerFactory(loggerFactory)
```

## All Options Reference

| Method | Default | Description |
|--------|---------|-------------|
| `WithBootstrapServers` | (required) | Broker addresses |
| `WithClientId` | "dekaf-consumer" | Client identifier |
| `WithClientDnsLookup` | UseAllDnsIps | DNS lookup mode |
| `WithBootstrapResolveTimeout` | 120000ms | Initial bootstrap DNS retry deadline |
| `WithProxy` | null (connect directly) | [SOCKS5 proxy](./proxy.md) for broker connections |
| `WithGroupId` | null | Consumer group ID |
| `WithGroupInstanceId` | null | Static membership ID |
| `WithClientRack` | null | Consumer rack, for fetching from a nearby replica and rack-aware assignment |
| `WithOffsetCommitMode` | Auto | Offset management mode |
| `WithOffsetStoreTiming` | AfterProcessing | When offsets become committable (at-least-once default) |
| `WithAutoOffsetStore` | true | Automatic offset staging |
| `WithAutoCommitInterval` | 5000ms | Auto-commit interval |
| `WithAutoOffsetReset`, `WithAutoOffsetResetByDuration` | Latest | Start position |
| `WithFetchMinBytes` | 1 | Minimum fetch bytes |
| `WithFetchMaxBytes` | 52428800 | Maximum total fetch bytes |
| `WithFetchBufferMemory` | 104857600 | Aggregate queued and in-flight raw Fetch response limit |
| `WithMaxPartitionFetchBytes` | 1048576 | Maximum fetch bytes per partition |
| `WithMaxDecompressedBatchBytes` | 104857600 | Maximum decompressed size of one fetched batch |
| `WithFetchMaxWait` | 500ms | Maximum fetch wait |
| `WithFetchSessions` | true | Enable incremental fetch sessions |
| `WithMaxPollRecords` | 500 | Max messages per poll |
| `WithMaxPollInterval` | 300000ms | Maximum time between polls |
| `WithSessionTimeout` | 45000ms | Local retry window for transient heartbeat failures |
| `WithHeartbeatInterval` | 3000ms | Fallback until the broker supplies a heartbeat interval |
| `WithRebalanceTimeout` | 60000ms | KIP-848 rebalance timeout |
| `WithRequestTimeout` | 30000ms | How long to wait for a broker to answer a request |
| `WithDefaultApiTimeout` | 60000ms | Total time for one operation, such as a commit or an offset lookup |
| `WithRetryBackoff` | 100ms | Initial delay before retrying a failed broker request |
| `WithRetryBackoffMax` | 1000ms | Maximum delay before retrying a failed broker request |
| `WithReconnectBackoff` | 50ms | Initial delay before reconnecting to a broker |
| `WithReconnectBackoffMax` | 1000ms (same as `WithReconnectBackoff` when only that is set) | Maximum delay before reconnecting to a broker |
| `WithMetadataMaxAge` | 15 minutes | Interval between background metadata refreshes |
| `WithCheckCrcs` | true | Verify the checksum of fetched record batches |
| `WithRetryPolicy` | null | In-place retries of failed messages in hosted services |
| `SubscribeTo` | (none) | Topics to subscribe |
| `SubscribeToPattern` | (none) | Broker-side topic regex subscription; Kafka 4.1+ |
| `WithRebalanceListener` | null | Rebalance callbacks |
| `AddRebalanceListener` | (none) | Add a listener that runs after the one set with `WithRebalanceListener` |
| `WithCommitObserver` | null | [Observe automatic offset commits](../consumer/offset-management.md#observing-automatic-commits) |
| `WithPartitionEof` | false | EOF notifications |
| `WithQueuedMinMessages` | 100000 | `1` turns prefetching off; every higher value turns it on and behaves the same. See [WithQueuedMinMessages](#withqueuedminmessages) |
| `WithQueuedMaxMessagesKbytes` | auto-tuned | Prefetch memory limit; see [Memory Budget](./memory-budget.md) |
| `WithPrefetchPipelineDepth` | 3 | Overlapping prefetch operations |
| `WithConnectionsMaxIdle` | 540000ms | Close unused broker connections; `Timeout.InfiniteTimeSpan` disables |
| `WithConnectionsPerBroker` | 2 | TCP connections per broker |
| `WithAdaptiveConnections` | enabled (max 4) | Auto-scale connections under load |
| `WithoutAdaptiveConnections` | - | Disable adaptive scaling |
| `WithCachedStringValues` | off | Reuse strings for repeated values; only for the built-in string deserializer |
| `WithConnectionTimeout` | 30000ms | Socket connection setup timeout |
| `WithConnectionTimeoutMax` | Same as initial | Maximum adaptive connection setup timeout |
| `WithTcpKeepAlive` | enabled | TCP keepalive; 2m idle, 30s interval, 3 retries |
| `WithSocketSendBufferBytes` | OS default | TCP send buffer size |
| `WithSocketReceiveBufferBytes` | OS default | TCP receive buffer size |
| `UseTls` | false | Enable TLS |
| `WithRemoteCertificateValidationCallback` | null | Custom TLS certificate validation |
| `WithSaslScramSha256DelegationToken`, `WithSaslScramSha512DelegationToken` | not used | Authenticate with a [delegation token](../security/sasl.md#delegation-tokens) |
| `WithSaslScramMaxIterations` | 1000000 | [Maximum SCRAM iterations](../security/sasl.md#server-iteration-limit) that a broker can request |
| `WithAwsMskIam` | not used | [Amazon MSK IAM authentication](../security/sasl.md#aws_msk_iam-amazon-msk-iam) |
| `WithOAuthBearerClientAssertion` | not used | OAuth with a [signed client assertion](../security/oauth.md#client-assertion-authentication-kip-1258) |
| `WithOAuthBearerAzureImds` | not used | OAuth with an [Azure managed identity](../security/oauth.md#azure-imds-managed-identity) |
| `AddInterceptor` | (none) | Add an [interceptor](../dependency-injection.md#per-instance-interceptors); interceptors run in the order they are added |
| `RegisterMetricForSubscription`, `UnregisterMetricFromSubscription` | (none) | [Application metrics](../performance.md#broker-telemetry-application-metrics) that the client pushes to the brokers |
