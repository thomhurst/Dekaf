---
sidebar_position: 12
description: "Dekaf's built-in ActivitySource and Meter for OpenTelemetry tracing and metrics, plus broker-side telemetry (KIP-714). Zero cost when nothing is listening."
---

# Observability (OpenTelemetry)

Dekaf is instrumented with the standard .NET diagnostics primitives — a `System.Diagnostics.ActivitySource` for tracing and a `System.Diagnostics.Metrics.Meter` for metrics, both named `"Dekaf"`. Kafka Streams and the transactional outbox publish their metrics on [their own meters](#meters). Instrumentation is zero-cost when nothing is listening: spans are guarded by `HasListeners()`, counters are ~3ns no-ops without a listener, and all internal state gauges are pull-based observable instruments that never touch the produce/consume hot paths.

The `Dekaf.OpenTelemetry` package provides one-line registration extensions for the OpenTelemetry SDK.

## Installation

```bash
dotnet add package Dekaf.OpenTelemetry
```

## Quick Start

```csharp
using Dekaf.OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddDekafInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddDekafInstrumentation()
        .AddOtlpExporter());
```

The package is a thin convenience layer. If you prefer not to reference it, register the source and [meter names](#meters) directly:

```csharp
using Dekaf.Diagnostics;
using Dekaf.Outbox;

tracing.AddSource(DekafDiagnostics.ActivitySourceName); // "Dekaf"
metrics.AddMeter(DekafDiagnostics.MeterName);           // "Dekaf"
metrics.AddMeter("Dekaf.Streams");                      // only with Dekaf.Streams
metrics.AddMeter(OutboxDiagnostics.MeterName);          // "Dekaf.Outbox", only with Dekaf.Outbox
```

## Tracing

Dekaf emits spans following the [OpenTelemetry messaging semantic conventions](https://opentelemetry.io/docs/specs/semconv/messaging/kafka/). Span names use the spec's `{operation name} {destination}` format:

| Span | Kind | When |
|------|------|------|
| `send {topic}` | `Producer` | Each `ProduceAsync` / `FireAsync` |
| `process {topic}` | `Consumer` | Each message from streaming `ConsumeAsync` |
| `poll {topic}` | `Client` | Each message from `ConsumeOne` / `ConsumeOneAsync` |
| `outbox relay {topic}` | `Internal` | Each outbox row the relay publishes with a stored trace context ([Transactional Outbox](./producer/outbox/index.md#tracing)) |

A `send` span is a child of the `Activity.Current` at the time of the call, so sends made while handling a request nest under that request's span. The send span never becomes `Activity.Current` for the caller: each send from a long-lived loop is a sibling under the loop's ambient span, or its own root trace when there is none, rather than a child of the previous send.

The two consume flavors match the span's actual lifetime. In the streaming `ConsumeAsync` path the span stays open while your handler runs and is ended when the next record is requested — a `process` operation (`CONSUMER` kind) whose duration covers message handling. Note the span is not `Activity.Current` inside your loop body, so spans your handler creates are **not** automatically parented under it; to correlate handler work with the message, create your own span and use the producer's trace context from the message `traceparent` header, or rely on duration overlap within the trace. In the single-record `ConsumeOne` paths the span ends before the record is returned, covering only delivery and deserialization — a `receive` operation (`CLIENT` kind).

### Trace Context Propagation

Producer spans inject W3C `traceparent` (and `tracestate`) headers into the outgoing message. On the consumer side, the extracted producer context is attached as a **span link** rather than a parent — consumer spans start a new trace linked to the producing trace, per the OTel messaging conventions. Messages without a valid `traceparent` header produce an unlinked consumer span.

When forwarding a record, set `PreserveTraceHeaders = true` on the outgoing `ProducerMessage<TKey, TValue>` to record the native `send` span and carry the supplied `traceparent` and `tracestate` headers verbatim. Missing headers stay absent. The option applies to that message, including tombstones.

Malformed trace context is ignored without interrupting record delivery. Extraction
requires lowercase hexadecimal, nonzero trace/span IDs and a valid version/length;
unknown future versions may append opaque fields after the standard prefix, as
specified by [W3C Trace Context](https://www.w3.org/TR/trace-context/#versioning-of-traceparent).

### Span Attributes

Both spans set `messaging.system.name = kafka` (see [Renamed attribute](#renamed-attribute-messagingsystem)) plus:

| Attribute | Send | Process / Poll |
|-----------|------|----------------|
| `messaging.destination.name` (topic) | ✓ | ✓ |
| `messaging.operation.name` | `send` | `process` / `poll` |
| `messaging.operation.type` | `send` | `process` / `receive` |
| `messaging.client.id` | ✓ | ✓ |
| `kafka.message.key` | ✓ (string-convertible keys) | |
| `messaging.destination.partition.id` | ✓ (on delivery) | ✓ |
| `kafka.offset` | ✓ (on delivery) | ✓ |
| `kafka.cluster.id` | ✓ (when known) | ✓ (when known) |
| `kafka.message.tombstone` | ✓ (null-value messages) | ✓ (tombstone records) |
| `messaging.consumer.group.name` | | ✓ |

`messaging.destination.partition.id` is a string (for example `"3"`), as the messaging conventions specify, on spans, on the `dekaf.consumer.lag` gauge and on the `dekaf.consumer.partition.*` instruments. Dekaf does not set the opt-in `messaging.message.body.size` attribute.

Failures set the span status to `Error`, set `error.type` to the exception's fully-qualified type name, and record an `exception` event with `exception.type`, `exception.message`, and `exception.stacktrace`. Successful spans leave the status unset, per the OTel span-status guidance.

#### Renamed attributes: `messaging.kafka.*`

Version 1.45.0 of the OpenTelemetry conventions moved the Kafka attributes out of the `messaging` namespace. Dekaf 1.32.1 and earlier set the old names on spans. Later versions set only the new names:

| Old name | New name |
|----------|----------|
| `messaging.kafka.offset` | `kafka.offset` |
| `messaging.kafka.message.key` | `kafka.message.key` |
| `messaging.kafka.message.tombstone` | `kafka.message.tombstone` |
| `messaging.kafka.cluster.id` | `kafka.cluster.id` |

The values are unchanged. Update trace queries, dashboards and sampling rules that use the old names. While old and new clients run side by side, match either name, or copy the new attributes to the old ones in your OpenTelemetry Collector.

## Metrics

### Meters

`AddDekafInstrumentation()` on a `MeterProviderBuilder` collects all of these meters. A meter whose package the application does not use adds nothing, and calling `AddMeter` for one of them as well does not export its measurements twice.

| Meter | Published by | Instruments |
|-------|--------------|-------------|
| `Dekaf` | Producers and consumers | [Standard messaging metrics](#standard-messaging-metrics) and [Dekaf internal metrics](#dekaf-internal-metrics) |
| `Dekaf.Streams` | Kafka Streams applications | [Streams observability](./streams/index.md#observability) |
| `Dekaf.Outbox` | The transactional outbox relay | [Outbox operational metrics](./producer/outbox/index.md#operational-metrics) |

Collecting the `Dekaf.Outbox` backlog gauges makes the relay [query the outbox store periodically](./producer/outbox/index.md#backlog-sampling).

### Standard Messaging Metrics

These are the spec-defined instruments from the [OTel messaging metrics conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-metrics/):

| Instrument | Type | Unit | Description |
|------------|------|------|-------------|
| `messaging.client.sent.messages` | Counter | `{message}` | Messages sent to Kafka, including broker rejections and fire-and-forget sends. Counted once per record at batch completion. Retries add no extra count. Local rejections before send are excluded. |
| `messaging.client.operation.duration` | Histogram | `s` | Produce operation duration (successes and failures) |
| `messaging.client.consumed.messages` | Counter | `{message}` | Messages received |

All three carry the spec-required `messaging.system.name = kafka` and `messaging.operation.name` (`send`/`poll`) tags plus `messaging.destination.name`. Failed produce operations record `messaging.client.operation.duration` with an additional `error.type` tag, per the spec's error model.

#### Renamed attribute: `messaging.system`

Version 1.45.0 of the OpenTelemetry conventions renamed `messaging.system` to `messaging.system.name`. Dekaf 1.32.1 and earlier set the old name on spans and on the standard messaging metrics. Later versions set only the new name, because setting both would add an allocation to every traced record. Update dashboards, alerts and sampling rules that filter on `messaging.system`. While old and new clients run side by side, match either name, or copy the new attribute to the old one in your OpenTelemetry Collector.

#### Histogram buckets

The duration histograms advise bucket boundaries in seconds, which the OpenTelemetry SDK uses unless a view sets others. `messaging.client.operation.duration` and `dekaf.consumer.fetch.duration` use the boundaries of the conventions, from 5 ms to 10 s. `dekaf.consumer.rebalance.duration` adds 30, 60, 120 and 300 s, because a rebalance can wait for other group members. The duration histograms of the `Dekaf.Streams` and `Dekaf.Outbox` meters use the boundaries of the conventions too, and `dekaf.outbox.cycle.duration` has the same four extra ones. Dekaf 1.32.1 and earlier used the SDK's default boundaries, which put nearly every duration in one bucket.

### Dekaf Internal Metrics

Dekaf-specific instruments live under the `dekaf.*` prefix — the `messaging.*` namespace is reserved for spec-defined instruments. These cover throughput detail beyond the spec metrics plus internal controller state, useful for diagnosing backpressure, buffer exhaustion, and adaptive-connection behavior. Per-broker instruments carry a `dekaf.broker.id` tag.

**Broker connections and requests (all client types):**

Producers, consumers, share consumers and admin clients record these per broker. Every measurement carries `dekaf.broker.id`, and `messaging.client.id` when the client has a client ID. The last column names the closest field in the [librdkafka statistics](https://github.com/confluentinc/librdkafka/blob/master/STATISTICS.md#brokers) that Confluent.Kafka reports.

| Instrument | Type | Unit | Description | librdkafka field |
|------------|------|------|-------------|------------------|
| `dekaf.broker.connection.attempts` | Counter | `{attempt}` | Completed connection attempts. `error.type` is set only on attempts that failed before the connection was ready | `connects`; failed attempts are part of `disconnects` |
| `dekaf.broker.disconnects` | Counter | `{connection}` | Established connections that ended, by `dekaf.broker.disconnect.reason` | `disconnects` |
| `dekaf.broker.requests` | Counter | `{request}` | Requests written to the broker, by `dekaf.api.key`. Includes `Acks.None` produce requests, which get no response | `req`; the sum over all APIs is `tx` |
| `dekaf.broker.request.duration` | Histogram | `s` | Time from writing a request to receiving its whole response, by `dekaf.api.key`. Requests without a usable response record nothing: timeouts, lost connections and unreadable responses | `rtt` |
| `dekaf.broker.request.failures` | Counter | `{request}` | Requests that failed without a usable response, by `error.type`. `timeout` means that the broker did not answer within the request timeout | `req_timeouts` for `timeout`, otherwise `txerrs` + `rxerrs` |
| `dekaf.broker.throttle.duration` | Histogram | `s` | Nonzero throttle time reported in a response | `throttle` |

`dekaf.api.key` is the Kafka API name, for example `Produce`, `Fetch`, `Metadata`, `OffsetCommit` or `ConsumerGroupHeartbeat`.

`dekaf.broker.disconnect.reason` is one of:

| Value | Meaning |
|-------|---------|
| `peer_closed` | The broker, or a proxy in front of it, closed the connection |
| `io_error` | A socket read or write failed, for example after a connection reset |
| `timeout` | The client dropped a connection on which the broker stopped responding |
| `authentication` | SASL re-authentication failed |
| `idle` | The client closed a connection that was idle for longer than its maximum idle time |
| `client_close` | The client closed the connection: shutdown, fewer connections per broker, or a broker that moved to another address |

`error.type` is `transport`, `timeout`, `authentication` (SASL or TLS), `dns`, `unsupported_version`, `protocol` (an unreadable response) or `_OTHER`. Requests use only `timeout`, `transport`, `authentication` and `protocol`.

How to read these instruments:

- To alert on a flapping connection, use the rate of `dekaf.broker.disconnects` with reason `peer_closed`, `io_error` or `timeout`, plus the rate of `dekaf.broker.connection.attempts` where `error.type` is set.
- A client reconnects only when it needs the broker. After a broker stops, an idle producer counts the disconnect at once and the first failed attempt at its next metadata refresh; a consumer in a group retries with its next heartbeat or fetch.
- A broker that accepts the TCP connection but does not complete the handshake counts as a failed connection attempt with `error.type = timeout`, not as a failed request.
- Connection attempts that your code cancels, or that are cut off because the client shuts down, are not counted, and such requests are not counted as failures. An error code in a broker response is not a failed request either.
- Filter `dekaf.broker.request.duration` by `dekaf.api.key` before you alert on it. A broker holds a `Fetch` or `ShareFetch` open while there are no new records, so their durations also show an idle topic.
- `dekaf.broker.request.duration` leaves out the time a request waits in the client before it is written, so a backlog of unsent requests does not raise it. For the producer's own queue, read `dekaf.producer.broker.queue_latency_ewma`. `dekaf.consumer.fetch.duration` does include that wait. There is no equivalent of the librdkafka field `outbuf_latency`.
- A consumer that runs out of fetch response memory stops reading from the connection until the application consumes records. That raises `dekaf.broker.request.duration` although the broker is not slow. Check `dekaf.consumer.fetch_buffer.depleted_percent` before you blame the broker.
- `dekaf.broker.requests` counts a request when its write finishes. If the request times out or is cancelled before that, it is not counted there, even when the write still finishes later. A timeout after the write started counts in `dekaf.broker.request.failures`. A request that gives up while it still waits to be written counts in neither.
- The requests that set up a connection (`ApiVersions` and the first SASL exchange) are part of the connection attempt and appear in neither request instrument.
- `dekaf.broker.id` is `-1` for a bootstrap connection until metadata names the one broker at that address.

**Producer:**

| Instrument | Description |
|------------|-------------|
| `dekaf.producer.sent.bytes` | Encoded record-batch bytes published (wire size after compression; counted per delivered batch, includes fire-and-forget) |
| `dekaf.producer.batch.size` | Histogram of encoded batch bytes (`By`) after compression, including the batch header. Matches librdkafka topic `batchsize` |
| `dekaf.producer.batch.records` | Histogram of records per batch (`{record}`). Matches librdkafka topic `batchcnt` |
| `dekaf.producer.send.errors` | Produce errors (includes fire-and-forget delivery failures) |
| `dekaf.producer.send.retries` | Produce retries |
| `dekaf.producer.buffer.used_bytes` / `limit_bytes` | `BufferMemory` reservation vs configured limit |
| `dekaf.producer.buffer.pressure_events` | Times `ProduceAsync` entered the buffer-full slow path |
| `dekaf.producer.broker.budget_bytes` / `unacked_bytes` | Per-broker unacked-byte admission budget and standing charge |
| `dekaf.producer.broker.min_rtt` / `max_delivery_rate` | BBR-style estimator inputs driving the budget |
| `dekaf.producer.broker.queue_latency_ewma` | Seal-to-send queue latency EWMA |
| `dekaf.producer.broker.latency_budget_scale` | Latency-governor derating factor (1.0 = no derating) |
| `dekaf.producer.broker.admission_blocks` | Sends blocked on the broker budget |
| `dekaf.producer.broker.capacity_probe.successes` / `failures` | Capacity probe outcomes |
| `dekaf.producer.broker.connections` | Current adaptive connection width per broker |
| `dekaf.producer.broker.in_flight_bytes` / `in_flight_requests` | Written-but-unacknowledged bytes/requests |
| `dekaf.producer.batch.splits` | Oversized batches split for retry (KIP-126) |

Both batch histograms report one sample per successfully delivered batch, including fire-and-forget deliveries. Group by `messaging.client.id` and `messaging.destination.name` to see how linger time and batch size affect each topic. Retries do not add extra samples.

**Producer, pending records and producer ID:**

These instruments carry `messaging.client.id`. The last column names the matching [librdkafka statistics](https://github.com/confluentinc/librdkafka/blob/master/STATISTICS.md) field.

| Instrument | Type | Unit | Description | librdkafka field |
|------------|------|------|-------------|------------------|
| `dekaf.producer.record.pending` | ObservableUpDownCounter | `{record}` | Records buffered or in flight, not yet delivered or failed. Records whose produce call still waits for metadata or buffer space are not included. `GetStatus().Producer.PendingRecordCount` returns the same count | `msg_cnt` |
| `dekaf.producer.epoch_bumps` | Counter | `{bump}` | Recoveries of an idempotent producer from a broker error, with the reason in `dekaf.producer.epoch_bump.reason` | `eos.epoch_cnt`, which also counts the first producer ID |
| `dekaf.producer.id` | ObservableGauge | `1` | Current producer ID. Not reported before the broker assigned one | `eos.producer_id` |
| `dekaf.producer.epoch` | ObservableGauge | `1` | Current producer epoch. Not reported before the broker assigned one | `eos.producer_epoch` |

`dekaf.producer.epoch_bump.reason` is the broker error that made the producer bump its epoch: `out_of_order_sequence_number`, `invalid_producer_epoch` or `unknown_producer_id`. The value `epoch_exhausted` means that no epochs were left, so the producer replaced its producer ID. Several brokers can report the same error, but each bump counts once, and the first producer ID does not count. An occasional bump is harmless; alert when the counter keeps growing. Epoch changes that belong to normal transaction handling are not counted, although the two gauges show them.

In Confluent.Kafka, `Flush(TimeSpan.Zero)` returns the number of pending records. In Dekaf, read `PendingRecordCount`, for example after a `FlushAsync` that was cancelled during shutdown.

**Producer, per partition:**

These instruments show which partition holds the backlog. Each reports one value per partition, with the tags `messaging.client.id`, `messaging.destination.name` and `messaging.destination.partition.id`. A partition that the producer no longer uses stops being reported after a while.

| Instrument | Type | Unit | Description | librdkafka field |
|------------|------|------|-------------|------------------|
| `dekaf.producer.partition.record.queued` | ObservableUpDownCounter | `{record}` | Records waiting to be sent, including records that wait for a retry | `msgq_cnt` + `xmit_msgq_cnt` |
| `dekaf.producer.partition.queue.size` | ObservableUpDownCounter | `By` | Encoded size of those records before compression | `msgq_bytes` + `xmit_msgq_bytes` |
| `dekaf.producer.partition.record.in_flight` | ObservableUpDownCounter | `{record}` | Records sent in a request that the broker has not answered. Always zero with `Acks.None` | `msgs_inflight` |
| `dekaf.producer.partition.leader.id` | ObservableGauge | `1` | Broker ID of the partition leader, `-1` when none is available | `leader` |

When `record.queued` grows on some partitions only, compare their `leader.id`: a shared leader points to a slow or unavailable broker.

**Consumer:**

| Instrument | Description |
|------------|-------------|
| `dekaf.consumer.consumed.bytes` | Bytes received (key + value) |
| `dekaf.consumer.lag` | High watermark (last stable offset under read_committed) minus consumed position, per partition (ObservableGauge) |
| `dekaf.consumer.rebalance.duration` | Consumer group rebalance duration (Histogram, `s`) |
| `dekaf.consumer.fetch.duration` | Fetch request round-trip time per broker (Histogram, `s`) |
| `dekaf.consumer.batch.parse.errors` | Record batches that failed protocol parsing |
| `dekaf.consumer.offset_resets` | Times a partition moved to a position that no commit or seek chose (Counter). See [Offset resets](#offset-resets) |
| `dekaf.consumer.fetch_buffer.used_bytes` / `free_bytes` | Fetch response memory reserved vs available |
| `dekaf.consumer.fetch_buffer.depleted_percent` / `depleted_duration` | Time spent waiting for fetch response memory |

**Consumer group**

Consumers configured with a group ID expose two observable gauges tagged with `messaging.client.id` and `messaging.consumer.group.name`. They read the same state as `GetStatus().ConsumerGroup` when collected. Before subscribing, a consumer reports an unknown coordinator and unjoined membership. Disposal removes both series.

| Instrument | Values | [librdkafka group statistics](https://github.com/confluentinc/librdkafka/blob/master/STATISTICS.md#cgrp) |
|------------|--------|----------------------------|
| `dekaf.consumer.group.coordinator.id` | Broker ID, or `-1` when unknown | `cgrp.state` describes coordinator connectivity. There is no numeric coordinator ID in `cgrp`. |
| `dekaf.consumer.group.state` | `0` unjoined, `1` joining or rejoining, `2` stable | `cgrp.join_state` describes membership in more detail. |

**Consumer, per partition:**

These instruments explain why a partition's lag grows: whether fetched records wait for a slow handler, or the partition is not being fetched. Each reports one value per assigned partition, with the same tags as `dekaf.consumer.lag` (`messaging.destination.name`, `messaging.destination.partition.id` and `messaging.consumer.group.name`). The last column names the matching [librdkafka statistics](https://github.com/confluentinc/librdkafka/blob/master/STATISTICS.md#partitions) field.

| Instrument | Type | Unit | Description | librdkafka field |
|------------|------|------|-------------|------------------|
| `dekaf.consumer.partition.fetch_state` | ObservableGauge | `1` | Fetch state code, see the table below | `fetch_state` |
| `dekaf.consumer.partition.time_since_last_fetch` | ObservableGauge | `s` | Time since a fetch last returned records, or since the assignment when none has. It also grows while a partition has no new records, so read it together with the lag or the fetch state | none |
| `dekaf.consumer.partition.record.buffered` | ObservableUpDownCounter | `{record}` | Fetched records not yet delivered. All records one fetch returned for the partition count until the last of them is consumed, even when they span several batches. Transaction markers and aborted records count too | `fetchq_cnt` |
| `dekaf.consumer.partition.buffer.size` | ObservableUpDownCounter | `By` | Size of those records as received from the broker (compressed). It also drops only when the last record of a fetch is consumed | `fetchq_size` |
| `dekaf.consumer.partition.committed_offset` | ObservableGauge | `{offset}` | Last committed offset this consumer knows: its latest successful commit, or before that the group offset it read when the partition was assigned. Not reported before either. Commits by other clients or in a transaction are not seen | `committed_offset` |
| `dekaf.consumer.partition.leader.id` | ObservableGauge | `1` | Broker ID of the partition leader, `-1` when none is available | `leader` |

`dekaf.consumer.partition.fetch_state` values:

| Value | State | Meaning | librdkafka `fetch_state` |
|-------|-------|---------|--------------------------|
| `0` | Not started | Assigned, but no fetch has succeeded yet | `none` |
| `1` | Active | The latest fetch succeeded. A partition stays active while a full fetch buffer delays its next fetch | `active` |
| `2` | Paused | Paused by the application | none |
| `3` | Resolving position | The committed or reset offset is not known yet | `offset-query`, `offset-wait` |
| `4` | Waiting for leader | The cluster metadata names no available leader | none |
| `5` | Validating epoch | The log diverged after a leader change and the position is being reset | `validate-epoch-wait` |
| `6` | Backing off | The latest fetch failed and is being retried | none |
| `7` | Stopping | Fetching stopped until the consumer drops records buffered before a revocation or seek | `stopping` |

To find a stuck partition, alert when `fetch_state` is neither `1` nor `2` for several minutes. When the lag grows while `fetch_state` is `1` and `record.buffered` stays above zero, the handler is the bottleneck.

#### Offset resets

A reset makes the consumer read records again (`earliest`) or skip them (`latest`). `dekaf.consumer.offset_resets` counts each one when the new position is applied. It has the same tags as `dekaf.consumer.lag` (`messaging.destination.name`, `messaging.destination.partition.id` and `messaging.consumer.group.name`), plus:

| Tag | Value | Meaning |
|-----|-------|---------|
| `dekaf.consumer.offset_reset.reason` | `no_committed_offset` | The partition was assigned and has no committed offset: a new group, an expired offset, or a consumer without a group |
| | `out_of_range` | The broker no longer has, or never had, the offset to fetch |
| | `log_truncation` | The log was truncated after a leader change. The consumer resumes from the end offset the broker reports |
| | `topic_recreated` | The topic was deleted and created again |
| `dekaf.consumer.offset_reset.policy` | `earliest`, `latest`, `by_duration` | The `AutoOffsetReset` policy that chose the position, or the `AutoOffsetResetNewPartitions` policy for a partition added to the topic later. Not set for `log_truncation`, which uses no policy |

The first start of a new group counts one `no_committed_offset` per partition. For a group that has committed before, the same reason means its offsets were lost, for example because they expired while the group was stopped. With `AutoOffsetReset.None` nothing is counted, because the consumer throws instead of resetting.

All observable instruments are registered per client instance and stop reporting when the client is disposed.

## Connectivity and Fatal-Error Notifications

To react the moment a client loses or regains its brokers, for example to flip readiness, fail over or alert, register an `IClientStateListener` with `WithClientStateListener` on the producer, consumer, Share Consumer or Admin client builder. It is the push counterpart of polling `IKafkaClientStatusProvider.GetStatus()`:

```csharp
using Dekaf.Diagnostics;
using Dekaf.Errors;

await using var producer = Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("localhost:9092")
    .WithClientStateListener(new ReadinessListener())
    .Build();

sealed class ReadinessListener : IClientStateListener
{
    public void OnBrokerStateChanged(BrokerStateChange change) =>
        Console.WriteLine($"Broker {change.BrokerId} ({change.Host}:{change.Port}): {change.Kind} {change.DisconnectReason}");

    public void OnConnectivityChanged(ClientConnectivityChange change) =>
        Console.WriteLine(change.AllBrokersDown ? "No broker reachable" : "Brokers reachable again");

    public void OnFatalError(KafkaException exception) =>
        Console.WriteLine($"Client must be recreated: {exception.Message}");
}
```

| Callback | When |
|----------|------|
| `OnBrokerStateChanged` | `Connected` when the client opens its first connection to a broker; `Disconnected` when the broker's last connection ends, with a `DisconnectReason` (`PeerClosed`, `IoError`, `Timeout`, `Authentication`, `Idle`); `ConnectionFailed` or `AuthenticationFailed` when an attempt fails while the broker has no open connection |
| `OnConnectivityChanged` | `AllBrokersDown` is `true` when no broker connection is open and the latest connections or attempts failed, and `false` once a broker connects again |
| `OnFatalError` | Once, with the first error that leaves the client unusable (`KafkaException.IsFatal`): the error that stopped a consumer's fetch, or the one that made a transactional producer fatal |

Notifications report changes, not every attempt: a broker that keeps refusing connections reports `ConnectionFailed` once, until it connects again or fails differently. Connections the client closes itself (on disposal, or when it retires a connection) are not reported, and an idle close is reported but does not count towards `AllBrokersDown`. Callbacks run one at a time, in order, on a background task, never inline on the client's network loops. Exceptions they throw are logged and ignored. Each notification is allocated when the state changes, never per message.

Clients created from a shared `KafkaClient` share its connections, so their builders reject `WithClientStateListener`.

## Broker-Side Telemetry (KIP-714)

Independently of OpenTelemetry, Dekaf implements [KIP-714 client metrics push telemetry](https://cwiki.apache.org/confluence/display/KAFKA/KIP-714%3A+Client+metrics+and+observability). When a broker has a client-metrics subscription configured, Dekaf clients automatically push standard client metrics to the broker at the subscribed interval — no client configuration required.

Applications can also contribute their own metrics to broker subscriptions via `ProducerOptions.ApplicationMetrics` / `ConsumerOptions.ApplicationMetrics` with `ApplicationTelemetryMetric` (name, kind, and an observe callback).

### Turning metrics push off

Call `WithMetricsPush(false)` on a producer, consumer, share consumer or admin client builder (the equivalent of
`enable.metrics.push=false` in the Java client and librdkafka) to stop that client from taking part in broker telemetry.
It then sends no `GetTelemetrySubscriptions` or `PushTelemetry` requests, records no telemetry metrics, and its client
instance ID stays `null`. `KafkaClientBuilder.WithMetricsPush(false)` sets the default for every client created from that
root client; a child builder can override it. In configuration binding the key is `EnableMetricsPush`.

```csharp
await using var admin = Kafka.CreateAdminClient()
    .WithBootstrapServers("localhost:9092")
    .WithMetricsPush(false)
    .Build();
```

### Standard producer and consumer metrics

Ordinary producers and consumers export the following metrics when their names match
a broker subscription prefix. All names below start with `org.apache.kafka.`.
Share consumer metrics use their separate `consumer.share.` namespace.

Children created through `Kafka.Connect` export these metrics for their logical
producer or consumer. Connection totals and rates describe the shared physical
pool for that role; do not sum them across children sharing that pool. Each child
keeps its own collection cursor. Request timing and throttle samples belong to the
child issuing the request. Fetch and commit timing also cover bootstrap connections
whose broker ID is unknown; node latency metrics require a known broker ID.
Logical request attribution includes transaction coordination, group heartbeats,
coordinator discovery, and offset queries. Shared root metadata refreshes have no
individual child owner. Write-observed transaction requests retain their callback
and collector in pooled state until completion; a pipelined response keeps its own
collector after the write completes.

| Metric suffix | OTLP kind and unit | Measurement |
| --- | --- | --- |
| `producer.connection.creation.total`, `consumer.connection.creation.total` | Monotonic Sum, connections | Successful connection creations |
| `producer.connection.creation.rate`, `consumer.connection.creation.rate` | Gauge, `1/s` | Connection creations divided by elapsed time since the previous collection |
| `producer.node.request.latency.avg`, `.max`; `consumer.node.request.latency.avg`, `.max` | Gauge, milliseconds | Request dispatch through parsed response, with a `node_id` data-point attribute |
| `producer.produce.throttle.time.avg`, `.max`; `consumer.fetch.manager.fetch.throttle.time.avg`, `.max` | Gauge, milliseconds | Broker-reported throttle duration |
| `producer.record.queue.time.avg`, `.max` | Gauge, `ms` | Batch creation through removal from the send buffer into a produce request |
| `consumer.coordinator.commit.latency.avg`, `.max` | Gauge, `ms` | OffsetCommit request dispatch through parsed response |
| `consumer.coordinator.assigned.partitions` | Gauge, `1` | Current local assignment, including manual assignment; zero after clearing it |
| `consumer.coordinator.rebalance.latency.avg`, `.max` | Gauge, `ms` | Successful group join/rejoin, or changed heartbeat assignment, through rebalance listener completion |
| `consumer.coordinator.rebalance.latency.total` | Monotonic Sum, `ms` | Total duration of observed successful rebalances |
| `consumer.fetch.manager.fetch.latency.avg`, `.max` | Gauge, `ms` | Fetch request dispatch through parsed response, including broker long-poll time |
| `consumer.poll.idle.ratio.avg` | Gauge, `1` | Fraction of elapsed collection time spent in foreground consumer waits |

Queue, commit, fetch and rebalance average/maximum gauges aggregate samples while
their metric group remains subscribed. They have no value before the first sample;
collection does not consume their samples. Unsubscribing and later resubscribing
starts a fresh gauge window. Operations that started before that window are omitted.
Queue samples are weighted equally per batch, including retry attempts; they are
not weighted by record count. A retry samples the batch's age at its next send attempt.
Request construction must succeed before its queue samples are published; an aborted
build contributes no samples. Samples accumulate per batch and merge once per request.
Request timing starts after connection admission and before serialization. It includes
serialization, waiting for the connection's write lock, socket writing, broker time,
and response parsing. Local send contention therefore contributes to request latency.
Connection acquisition, broker-throttle waits, reauthentication admission, and pending
request-slot waits happen before this measurement starts. This dispatch boundary applies
to both ordinary and pipelined requests. The [Apache Kafka reference implementation](https://github.com/apache/kafka/blob/4.3.0/clients/src/main/java/org/apache/kafka/clients/ClientResponse.java#L104)
also includes pre-send request time in the latency used by fetch and commit metrics.
Measurements include parsed error responses but omit transport failures and canceled
response waits. Rebalance measurements omit failed or canceled rebalances.

Rates always use elapsed collection windows, regardless of the broker's requested
Sum temporality. Rebalance totals retain the observed cumulative total and use an
independent cursor for delta pushes. Newly subscribed rates and delta totals exclude
activity from before that subscription. The original node-latency and throttle
gauges retain their existing delta/cumulative collection behavior.

Dekaf's asynchronous poll ratio counts foreground waits for assignment, direct
fetches, prefetched data, and retry/no-assignment delays. Nested waits count once;
an in-flight wait contributes to each collection window it overlaps. Time outside
these waits, including application processing, counts toward the denominator only.
Background prefetch, heartbeat and auto-commit work do not count as foreground idle
time. This is an elapsed-time-weighted ratio, not an unweighted average of individual
`poll()` calls. It works across the single-record, stream and batch consumption APIs
without a clock read per returned record. No ratio is emitted until a subscribed
foreground wait is observed; a wait begun while unsubscribed is omitted.

Recording costs are amortized per connection, request, batch, foreground wait or
rebalance. Collection and OTLP encoding allocate per push. Empty and unmatched
subscriptions produce empty payloads; shutdown emits the final subscribed snapshot
before disabling recording.

### Client resource attributes

Each nonempty broker telemetry push includes applicable KIP-714 labels in the
OTLP `ResourceMetrics.resource.attributes` message. These apply to both built-in
and application metrics; data-point attributes such as `node_id` and application
labels retain their original scope.

| Attribute | Source |
| --- | --- |
| `client_rack` | Producer/consumer `ClientRack`, or share consumer `RackId`, when configured |
| `group_id` | Consumer or share consumer `GroupId` |
| `group_instance_id` | Ordinary consumer `GroupInstanceId`, when a group is configured |
| `group_member_id` | Current joined consumer/share member identity at collection time |
| `transactional_id` | Producer `TransactionalId`, when configured |

Absent and empty values are omitted. Member identity is sampled once per push;
joining, fenced, unjoined or disposed coordinators omit it. A later push reflects
a new member identity without changing earlier snapshots. Share consumers have no
static-member configuration, and Admin clients supply none of these attributes.
Collection and encoding costs are per push, with no added per-message work.

The receiving broker plugin supplies connection-derived labels such as
`client_instance_id`, `client_id`, software name/version, source address/port,
principal, and receiving `node_id`. Dekaf does not invent these labels or copy
credentials into resource attributes. A data-point `node_id` still identifies
the broker measured by that particular metric.

### Client instance IDs

Built-in producers, consumers, Share Consumers, and Admin clients implement the optional
`IKafkaClientInstanceIdentity` capability. Its `ClientInstanceId` property exposes the latest
broker-assigned KIP-714 identity without blocking or starting network I/O:

```csharp
using Dekaf.Diagnostics;

var identity = (IKafkaClientInstanceIdentity)producer;
Guid? clientInstanceId = identity.ClientInstanceId;
```

The property is `null` before telemetry negotiation succeeds, and remains `null` when
telemetry is unavailable, unsupported by the broker, or turned off with `WithMetricsPush(false)`. Reads use an allocation-free cache.
Admin clients configured with `BootstrapControllers` do not start broker client telemetry,
so their client instance ID remains `null`.
After assignment, a refreshed subscription publishes its latest accepted identity atomically;
the last assigned value remains readable after disposal.

`IKafkaClientStatusProvider.GetStatus()` includes the same value in its immutable
`KafkaClientStatus.ClientInstanceId` snapshot. Status snapshots are intended for low-frequency
readiness and support diagnostics because snapshot construction allocates. Use the direct
identity property for frequent reads, and use the `Dekaf` OpenTelemetry meter above for
continuous client metrics.
