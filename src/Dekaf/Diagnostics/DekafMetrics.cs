using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Diagnostics;

/// <summary>
/// Static metric instruments for Dekaf. All instruments are no-ops (~3ns) when
/// no <see cref="MeterListener"/> or OTel SDK is attached.
/// </summary>
internal static class DekafMetrics
{
    // OTel semantic convention metrics (messaging.* namespace is reserved for the
    // spec-defined instruments; everything Dekaf-specific lives under dekaf.*)
    internal static readonly Counter<long> MessagesSent =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "messaging.client.sent.messages",
            unit: "{message}",
            description: "Number of messages sent to Kafka, including broker rejections.");

    internal static void RecordRejectedMessages(string topic, int recordCount)
    {
        if (!MessagesSent.Enabled)
        {
            return;
        }

        try
        {
            MessagesSent.Add(recordCount, DekafDiagnostics.MessagingSystemTag, DekafDiagnostics.SendOperationTag,
                DekafDiagnostics.DestinationTag(topic));
        }
        catch
        {
            // A listener must never prevent the caller from receiving the delivery failure.
        }
    }

    internal static readonly Counter<long> BytesSent =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.sent.bytes",
            unit: "By",
            description: "Total encoded record-batch bytes published to Kafka.");

    internal static readonly Histogram<long> BatchSize = DekafDiagnostics.Meter.CreateHistogram<long>(
        "dekaf.producer.batch.size", unit: "By", description: "Encoded bytes per delivered batch after compression.",
        tags: null, advice: new InstrumentAdvice<long>
        {
            HistogramBucketBoundaries = [128, 512, 1024, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576, 4194304]
        });

    internal static readonly Histogram<long> BatchRecords = DekafDiagnostics.Meter.CreateHistogram<long>(
        "dekaf.producer.batch.records", unit: "{record}", description: "Records per delivered batch.",
        tags: null, advice: new InstrumentAdvice<long>
        {
            HistogramBucketBoundaries = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192]
        });

#if NET
    // Copy the producer's invariant tags to the stack before filling the shared topic slot.
    // Each call owns its copy, including concurrent and reentrant listener callbacks.
    [InlineArray(4)]
    internal struct DeliveryTags
    {
        private KeyValuePair<string, object?> _element0;

        internal DeliveryTags(string? clientId)
        {
            this = default;
            this[0] = DekafDiagnostics.MessagingSystemTag;
            this[1] = DekafDiagnostics.SendOperationTag;
            this[3] = new(DekafDiagnostics.MessagingClientId, clientId ?? ProducerOptions.DefaultClientId);
        }
    }

    private static readonly DeliveryTags s_defaultDeliveryTags = new(ProducerOptions.DefaultClientId);
#endif

    /// <summary>
    /// Records a delivered batch's sent counters and histograms. Called once per batch from
    /// <c>ReadyBatch.CompleteSend</c> — the single once-guarded choke point both the acked
    /// and fire-and-forget send paths funnel through — so fire-and-forget traffic is counted
    /// and awaited traffic (which emits only its operation duration) is never double-counted.
    /// Per-batch, not per-message; tag storage stays on the stack.
    /// </summary>
    /// <remarks>
    /// The emission itself lives in a separate method. Counters and histograms run listener
    /// callbacks (user or exporter code) inline on the caller's thread, and this is called
    /// after <c>ReadyBatch</c>'s once-only completion guard is claimed but before the
    /// completion sources are signalled — an escaping listener exception would retire the
    /// batch with its awaiters unsignalled, and every later Fail would short-circuit on the
    /// same guard, leaving ProduceAsync callers waiting forever. Dropping a telemetry sample
    /// is the correct trade. RyuJIT never inlines a method containing an exception handler,
    /// so the catch sits in the cold callee and the no-listener fast path stays inlinable.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordBatchDelivered(string topic, int recordCount, long encodedBytes, RecordAccumulator? owner = null)
    {
        if (!MessagesSent.Enabled && !BytesSent.Enabled && !BatchSize.Enabled && !BatchRecords.Enabled)
        {
            return;
        }

        EmitBatchDelivered(topic, recordCount, encodedBytes, owner);
    }

    private static void EmitBatchDelivered(string topic, int recordCount, long encodedBytes, RecordAccumulator? owner)
    {
        try
        {
            KeyValuePair<string, object?> topicTag = DekafDiagnostics.DestinationTag(topic);
#if NET
            DeliveryTags tags = owner is null ? s_defaultDeliveryTags : owner.BatchDeliveryTags;
            tags[2] = topicTag;
            MessagesSent.Add(recordCount, tags[..3]);
            BytesSent.Add(encodedBytes, tags[..3]);
#else
            // netstandard2.0 lacks stack-backed inline arrays for managed tags.
            MessagesSent.Add(recordCount, DekafDiagnostics.MessagingSystemTag, DekafDiagnostics.SendOperationTag, topicTag);
            BytesSent.Add(encodedBytes, DekafDiagnostics.MessagingSystemTag, DekafDiagnostics.SendOperationTag, topicTag);
#endif
            if (!BatchSize.Enabled && !BatchRecords.Enabled)
            {
                return;
            }

#if NET
            BatchSize.Record(encodedBytes, tags[2..]);
            BatchRecords.Record(recordCount, tags[2..]);
#else
            KeyValuePair<string, object?> clientTag = new(DekafDiagnostics.MessagingClientId, owner?.ClientId ?? ProducerOptions.DefaultClientId);
            BatchSize.Record(encodedBytes, topicTag, clientTag);
            BatchRecords.Record(recordCount, topicTag, clientTag);
#endif
        }
        catch
        {
            // Listener exceptions must not escape into batch completion — see the remarks above.
        }
    }

    /// <summary>
    /// Records produce errors for a failed batch's records that have no awaiter to observe them
    /// (fire-and-forget and callback appends). Isolated from the caller for the same reason as
    /// <see cref="RecordBatchDelivered"/>: the batch's completion guard is already claimed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordUnobservedProduceErrors(string topic, int errorCount)
    {
        if (errorCount <= 0 || !ProduceErrors.Enabled)
        {
            return;
        }

        EmitUnobservedProduceErrors(topic, errorCount);
    }

    private static void EmitUnobservedProduceErrors(string topic, int errorCount)
    {
        try
        {
            ProduceErrors.Add(errorCount, new System.Diagnostics.TagList
            {
                { DekafDiagnostics.MessagingDestinationName, topic }
            });
        }
        catch
        {
            // See RecordBatchDelivered — a throwing listener must not strand the batch's awaiters.
        }
    }

    /// <summary>
    /// Records a KIP-126 batch split. Isolated from the caller so a throwing listener cannot
    /// escape into the sender loop between queueing the child batches and signalling the wakeup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordBatchSplit(string topic)
    {
        if (!BatchSplits.Enabled)
        {
            return;
        }

        EmitBatchSplit(topic);
    }

    private static void EmitBatchSplit(string topic)
    {
        try
        {
            BatchSplits.Add(1, new System.Diagnostics.TagList
            {
                { DekafDiagnostics.MessagingDestinationName, topic }
            });
        }
        catch
        {
            // See RecordBatchDelivered.
        }
    }

    internal static readonly Histogram<double> OperationDuration =
        DekafDiagnostics.Meter.CreateHistogram<double>(
            "messaging.client.operation.duration",
            unit: "s",
            description: "Duration of messaging operations (produce or consume).",
            tags: null,
            advice: DekafDiagnostics.DurationAdvice);

    internal static readonly Counter<long> ProduceErrors =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.send.errors",
            unit: "{error}",
            description: "Number of produce errors.");

    internal static readonly Counter<long> Retries =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.send.retries",
            unit: "{retry}",
            description: "Number of produce retries.");

    internal static readonly Counter<long> BatchSplits =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.batch.splits",
            unit: "{split}",
            description: "Number of oversized produce batches split for KIP-126 retry.");

    internal static readonly Counter<long> EpochBumps =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.epoch_bumps",
            unit: "{bump}",
            description: "Times an idempotent producer bumped its epoch or replaced its producer ID to recover from a broker error.");

    /// <summary>Records a local epoch bump after <paramref name="error"/> (KIP-360). Recovery path only.</summary>
    internal static void RecordEpochBump(string? clientId, ErrorCode error)
    {
        EmitEpochBump(clientId, error switch
        {
            ErrorCode.OutOfOrderSequenceNumber => "out_of_order_sequence_number",
            ErrorCode.InvalidProducerEpoch => "invalid_producer_epoch",
            ErrorCode.UnknownProducerId => "unknown_producer_id",
            _ => "other"
        });
    }

    /// <summary>Records that a producer ID without epochs left was replaced. Recovery path only.</summary>
    internal static void RecordProducerIdReset(string? clientId)
    {
        EmitEpochBump(clientId, "epoch_exhausted");
    }

    private static void EmitEpochBump(string? clientId, string reason)
    {
        if (!EpochBumps.Enabled)
        {
            return;
        }

        try
        {
            EpochBumps.Add(1, new System.Diagnostics.TagList
            {
                { DekafDiagnostics.MessagingClientId, clientId },
                { DekafDiagnostics.DekafEpochBumpReason, reason }
            });
        }
        catch
        {
            // A throwing listener must not fail the recovery.
        }
    }

    internal static readonly Counter<long> InlineContinuationExceptions =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.inline_continuation.exceptions",
            unit: "{exception}",
            description: "Exceptions isolated from inline transactional produce continuations.");

    internal static readonly Counter<long> CompletionSourceFaults =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.completion_source.faults",
            unit: "{fault}",
            description: "Producer completion-source faults isolated while completing messages.");

    internal static readonly Counter<long> PendingResponseCleanupDeferred =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.pending_response.cleanup.deferred",
            unit: "{response}",
            description: "Pending responses whose pooled arrays remained owned by a send loop after disposal timed out.");

    internal static readonly Counter<long> PendingResponseCleanupRecovered =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.producer.pending_response.cleanup.recovered",
            unit: "{response}",
            description: "Deferred pending-response array cleanups later completed by the send loop; deferred minus recovered is still stranded.");

    // Consumer metrics
    internal static readonly Counter<long> MessagesReceived =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "messaging.client.consumed.messages",
            unit: "{message}",
            description: "Number of messages received from Kafka.");

    internal static readonly Counter<long> BytesReceived =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.consumer.consumed.bytes",
            unit: "By",
            description: "Total bytes received from Kafka.");

    internal static readonly Histogram<double> RebalanceDuration =
        DekafDiagnostics.Meter.CreateHistogram<double>(
            "dekaf.consumer.rebalance.duration",
            unit: "s",
            description: "Duration of consumer group rebalances.",
            tags: null,
            advice: DekafDiagnostics.LongDurationAdvice);

    internal static readonly Histogram<double> FetchDuration =
        DekafDiagnostics.Meter.CreateHistogram<double>(
            "dekaf.consumer.fetch.duration",
            unit: "s",
            description: "Round-trip time of fetch requests to Kafka brokers.",
            tags: null,
            advice: DekafDiagnostics.DurationAdvice);

    internal static readonly Counter<long> BatchParseErrors =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.consumer.batch.parse.errors",
            unit: "{error}",
            description: "Number of record batches that failed protocol parsing.");

    internal static readonly Counter<long> ConsumerOffsetResets =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.consumer.offset_resets",
            unit: "{reset}",
            description: "Times the consumer moved a partition to a position that no commit or seek chose.");

    /// <summary>
    /// Records an applied offset reset. A throwing listener must not escape: the position has
    /// already changed, and the caller still has other partitions to position.
    /// </summary>
    internal static void RecordConsumerOffsetReset(System.Diagnostics.TagList tags)
    {
        try
        {
            ConsumerOffsetResets.Add(1, tags);
        }
        catch
        {
            // Dropping a telemetry sample is the correct trade.
        }
    }

    // Consumer gauges share callback registries across instances.
    // Each KafkaConsumer instance registers/unregisters its callback, avoiding
    // duplicate instrument registration and ensuring disposed consumers stop reporting.

    private static readonly ConcurrentDictionary<Func<IEnumerable<Measurement<long>>>, byte> s_consumerLagCallbacks = new();
    private static readonly ConcurrentDictionary<ConsumerFetchBufferStateSource, byte> s_consumerFetchBufferStateSources = new();

    private static readonly ConcurrentDictionary<Func<bool, Measurement<long>>, byte> s_groupCallbacks = new();

    internal static readonly ObservableGauge<long> ConsumerGroupCoordinatorId =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.group.coordinator.id", () => ObserveGroups(coordinatorId: true),
            unit: "1", description: "Group coordinator broker ID, or -1 when unknown.");

    internal static readonly ObservableGauge<long> ConsumerGroupState =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.group.state", () => ObserveGroups(coordinatorId: false),
            unit: "1", description: "Group membership (0 unjoined, 1 joining, 2 stable).");

    internal static void RegisterConsumerGroupCallback(Func<bool, Measurement<long>> callback)
    {
        s_groupCallbacks.TryAdd(callback, 0);
    }

    internal static void UnregisterConsumerGroupCallback(Func<bool, Measurement<long>> callback)
    {
        s_groupCallbacks.TryRemove(callback, out _);
    }

    private static IEnumerable<Measurement<long>> ObserveGroups(bool coordinatorId)
    {
        foreach ((Func<bool, Measurement<long>> callback, _) in s_groupCallbacks)
        {
            yield return callback(coordinatorId);
        }
    }

    internal static readonly ObservableGauge<long> ConsumerLagGauge =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.lag",
            observeValues: ObserveAllConsumerLag,
            unit: "{message}",
            description: "Difference between the visible end offset (high watermark, or last stable offset under read_committed) and consumed position per partition.");

    internal static readonly ObservableGauge<long> ConsumerFetchBufferUsedBytes =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.fetch_buffer.used_bytes",
            observeValues: static () => ObserveConsumerFetchBuffers(static source => source.UsedBytes()),
            unit: "By",
            description: "Raw Fetch response bytes reserved across queued and in-flight requests.");

    internal static readonly ObservableGauge<long> ConsumerFetchBufferFreeBytes =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.fetch_buffer.free_bytes",
            observeValues: static () => ObserveConsumerFetchBuffers(static source => source.FreeBytes()),
            unit: "By",
            description: "Unreserved raw Fetch response memory.");

    internal static readonly ObservableGauge<double> ConsumerFetchBufferDepletedPercent =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.consumer.fetch_buffer.depleted_percent",
            observeValues: static () => ObserveConsumerFetchBuffers(static source => source.DepletedPercent()),
            unit: "%",
            description: "Percentage of consumer lifetime spent waiting for Fetch response memory.");

    internal static readonly ObservableCounter<double> ConsumerFetchBufferDepletedDuration =
        DekafDiagnostics.Meter.CreateObservableCounter(
            "dekaf.consumer.fetch_buffer.depleted_duration",
            observeValues: static () => ObserveConsumerFetchBuffers(static source => source.DepletedDuration()),
            unit: "s",
            description: "Total duration spent waiting for Fetch response memory.");

    // Per-partition fetch state — same registry pattern as consumer lag, same tags.
    private static readonly ConcurrentDictionary<Func<IEnumerable<PartitionFetchSnapshot>>, byte> s_consumerPartitionCallbacks = new();

    internal static readonly ObservableGauge<long> ConsumerPartitionFetchState = PartitionGauge<long>(
        "dekaf.consumer.partition.fetch_state", "1",
        "Fetch state: 0 not started, 1 active, 2 paused, 3 resolving position, 4 waiting for leader, 5 validating epoch, 6 backing off after a failed fetch, 7 stopping.",
        static snapshot => (long)snapshot.Status);

    internal static readonly ObservableGauge<double> ConsumerPartitionTimeSinceLastFetch = PartitionGauge<double>(
        "dekaf.consumer.partition.time_since_last_fetch", "s",
        "Time since a fetch last returned records for the partition, or since its assignment when none has.",
        static snapshot => snapshot.TimeSinceProgress.TotalSeconds);

    internal static readonly ObservableUpDownCounter<long> ConsumerPartitionBufferedRecords = PartitionUpDownCounter(
        "dekaf.consumer.partition.record.buffered", "{record}",
        "Fetched records of the partition that the consumer has not finished delivering.",
        static snapshot => snapshot.BufferedRecords);

    internal static readonly ObservableUpDownCounter<long> ConsumerPartitionBufferedBytes = PartitionUpDownCounter(
        "dekaf.consumer.partition.buffer.size", "By",
        "Encoded record-batch bytes of the partition that the consumer has not finished delivering.",
        static snapshot => snapshot.BufferedBytes);

    internal static readonly ObservableGauge<long> ConsumerPartitionCommittedOffset = PartitionGauge<long>(
        "dekaf.consumer.partition.committed_offset", "{offset}",
        "Last committed offset of the partition known to this consumer.",
        static snapshot => snapshot.CommittedOffset);

    internal static readonly ObservableGauge<long> ConsumerPartitionLeaderId = PartitionGauge<long>(
        "dekaf.consumer.partition.leader.id", "1",
        "Broker ID of the partition leader, or -1 when no leader is available.",
        static snapshot => snapshot.LeaderId);

    /// <summary>
    /// Registers a per-partition fetch state callback. Called from <c>KafkaConsumer</c> constructor.
    /// </summary>
    internal static void RegisterConsumerPartitionCallback(Func<IEnumerable<PartitionFetchSnapshot>> callback)
    {
        s_consumerPartitionCallbacks.TryAdd(callback, 0);
    }

    /// <summary>
    /// Unregisters a per-partition fetch state callback. Called from <c>KafkaConsumer.DisposeAsync</c>.
    /// </summary>
    internal static void UnregisterConsumerPartitionCallback(Func<IEnumerable<PartitionFetchSnapshot>> callback)
    {
        s_consumerPartitionCallbacks.TryRemove(callback, out _);
    }

    private static ObservableGauge<T> PartitionGauge<T>(
        string name, string unit, string description, Func<PartitionFetchSnapshot, T?> selector)
        where T : struct
    {
        return DekafDiagnostics.Meter.CreateObservableGauge(
            name, () => ObserveConsumerPartitions(selector), unit, description);
    }

    // For amounts that add up across partitions; gauges are for values whose sum means nothing.
    private static ObservableUpDownCounter<long> PartitionUpDownCounter(
        string name, string unit, string description, Func<PartitionFetchSnapshot, long?> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableUpDownCounter(
            name, () => ObserveConsumerPartitions(selector), unit, description);
    }

    // A null value means the partition has nothing to report for that instrument. A consumer that
    // throws (e.g. mid-disposal) is skipped, as in ObserveProducers.
    private static List<Measurement<T>> ObserveConsumerPartitions<T>(Func<PartitionFetchSnapshot, T?> selector)
        where T : struct
    {
        var measurements = new List<Measurement<T>>();
        foreach ((Func<IEnumerable<PartitionFetchSnapshot>>? callback, _) in s_consumerPartitionCallbacks)
        {
            try
            {
                foreach (PartitionFetchSnapshot snapshot in callback())
                {
                    if (selector(snapshot) is { } value)
                    {
                        measurements.Add(new Measurement<T>(value, snapshot.Tags));
                    }
                }
            }
            catch
            {
                // Keep what the other consumers report.
            }
        }

        return measurements;
    }

    /// <summary>
    /// Registers a consumer lag observation callback. Called from <c>KafkaConsumer</c> constructor.
    /// </summary>
    internal static void RegisterConsumerLagCallback(Func<IEnumerable<Measurement<long>>> callback)
    {
        s_consumerLagCallbacks.TryAdd(callback, 0);
    }

    /// <summary>
    /// Unregisters a consumer lag observation callback. Called from <c>KafkaConsumer.DisposeAsync</c>.
    /// </summary>
    internal static void UnregisterConsumerLagCallback(Func<IEnumerable<Measurement<long>>> callback)
    {
        s_consumerLagCallbacks.TryRemove(callback, out _);
    }

    internal static void RegisterConsumerFetchBufferState(ConsumerFetchBufferStateSource source)
    {
        s_consumerFetchBufferStateSources.TryAdd(source, 0);
    }

    internal static void UnregisterConsumerFetchBufferState(ConsumerFetchBufferStateSource source)
    {
        s_consumerFetchBufferStateSources.TryRemove(source, out _);
    }

    private static IEnumerable<Measurement<long>> ObserveAllConsumerLag()
    {
        foreach ((Func<IEnumerable<Measurement<long>>>? callback, _) in s_consumerLagCallbacks)
        {
            IEnumerable<Measurement<long>> measurements;
            try
            {
                measurements = callback();
            }
            catch
            {
                // Skip callbacks that throw (e.g., consumer mid-disposal)
                continue;
            }

            foreach (Measurement<long> measurement in measurements)
            {
                yield return measurement;
            }
        }
    }

    private static IEnumerable<Measurement<T>> ObserveConsumerFetchBuffers<T>(
        Func<ConsumerFetchBufferStateSource, Measurement<T>> selector)
        where T : struct
    {
        foreach ((ConsumerFetchBufferStateSource? source, _) in s_consumerFetchBufferStateSources)
        {
            Measurement<T> measurement;
            try
            {
                measurement = selector(source);
            }
            catch
            {
                continue;
            }

            yield return measurement;
        }
    }

    // Producer internal controller state — same registry pattern as consumer lag.
    // Diagnosing controller pathologies (budget stuck low, delivery-rate ratchet,
    // connection scale-down inversion, buffer backpressure) requires this state as
    // a live time series; throughput curves only show the symptom. Observable
    // instruments are pull-based, so nothing here ever runs on the produce hot path
    // and the closures below only execute when a metrics listener polls.

    private static readonly ConcurrentDictionary<ProducerStateSource, byte> s_producerStateSources = new();

    internal static readonly ObservableGauge<long> ProducerBufferUsedBytes = ProducerGauge(
        "dekaf.producer.buffer.used_bytes", "By",
        "Bytes currently reserved in the producer's BufferMemory.",
        static source => source.BufferUsedBytes());

    internal static readonly ObservableGauge<long> ProducerBufferLimitBytes = ProducerGauge(
        "dekaf.producer.buffer.limit_bytes", "By",
        "Configured producer BufferMemory limit.",
        static source => source.BufferLimitBytes());

    internal static readonly ObservableCounter<long> ProducerBufferPressureEvents =
        DekafDiagnostics.Meter.CreateObservableCounter(
            "dekaf.producer.buffer.pressure_events",
            observeValues: () => ObserveProducers(static source => source.BufferPressureEvents()),
            unit: "{event}",
            description: "Times ProduceAsync entered the buffer-full slow path.");

    internal static readonly ObservableUpDownCounter<long> ProducerPendingRecords = ProducerUpDownCounter(
        "dekaf.producer.record.pending", "{record}",
        "Records buffered or in flight, not yet delivered or failed.",
        static source => source.PendingRecords());

    internal static readonly ObservableGauge<long> ProducerId = ProducerValuesGauge(
        "dekaf.producer.id", "1",
        "Current producer ID of an idempotent or transactional producer.",
        static source => source.ProducerId());

    internal static readonly ObservableGauge<long> ProducerEpoch = ProducerValuesGauge(
        "dekaf.producer.epoch", "1",
        "Current producer epoch of an idempotent or transactional producer.",
        static source => source.ProducerEpoch());

    internal static readonly ObservableUpDownCounter<long> ProducerPartitionQueuedRecords = ProducerValuesUpDownCounter(
        "dekaf.producer.partition.record.queued", "{record}",
        "Records of the partition waiting to be sent or retried.",
        static source => source.PartitionBacklogValues(static backlog => backlog.QueuedRecords));

    internal static readonly ObservableUpDownCounter<long> ProducerPartitionQueuedBytes = ProducerValuesUpDownCounter(
        "dekaf.producer.partition.queue.size", "By",
        "Uncompressed encoded bytes of the partition's queued records.",
        static source => source.PartitionBacklogValues(static backlog => backlog.QueuedBytes));

    internal static readonly ObservableUpDownCounter<long> ProducerPartitionInFlightRecords = ProducerValuesUpDownCounter(
        "dekaf.producer.partition.record.in_flight", "{record}",
        "Records of the partition sent to a broker that has not answered yet.",
        static source => source.PartitionBacklogValues(static backlog => backlog.InFlightRecords));

    internal static readonly ObservableGauge<long> ProducerPartitionLeaderId = ProducerValuesGauge(
        "dekaf.producer.partition.leader.id", "1",
        "Broker ID of the partition leader, or -1 when no leader is available.",
        static source => source.PartitionLeaderIds());

    // Per-broker budget stats: keep this selector set in sync with
    // RecordAccumulator.CreateBrokerBudgetDiagnostic, which exports the same
    // state into the opt-in delivery-diagnostics snapshot.
    internal static readonly ObservableGauge<long> ProducerBrokerBudgetBytes = BudgetGauge(
        "dekaf.producer.broker.budget_bytes", "By",
        "Published unacked-byte admission budget per broker.",
        static budget => budget.BudgetBytes);

    internal static readonly ObservableGauge<long> ProducerBrokerUnackedBytes = BudgetGauge(
        "dekaf.producer.broker.unacked_bytes", "By",
        "Standing unacked bytes charged against the broker budget.",
        static budget => budget.UnackedBytes);

    internal static readonly ObservableGauge<long> ProducerBrokerMinRtt = BudgetGauge(
        "dekaf.producer.broker.min_rtt", "us",
        "Minimum-RTT window estimate driving the budget horizon.",
        static budget => budget.MinimumRttMicros);

    internal static readonly ObservableGauge<long> ProducerBrokerMaxDeliveryRate = BudgetGauge(
        "dekaf.producer.broker.max_delivery_rate", "By/s",
        "Windowed-max delivery rate estimate per broker.",
        static budget => budget.MaxRateBytesPerSecond);

    internal static readonly ObservableGauge<long> ProducerBrokerQueueLatencyEwma = BudgetGauge(
        "dekaf.producer.broker.queue_latency_ewma", "us",
        "Seal-to-send queue latency EWMA per broker.",
        static budget => budget.DeliveryLatencyEwmaMicros);

    internal static readonly ObservableGauge<double> ProducerBrokerLatencyBudgetScale =
        DekafDiagnostics.Meter.CreateObservableGauge(
            "dekaf.producer.broker.latency_budget_scale",
            observeValues: () => ObserveProducers(static source => source.BudgetValues<double>(static budget => budget.LatencyBudgetScale)),
            unit: "1",
            description: "Latency-governed budget derating factor (1.0 = no derating).");

    internal static readonly ObservableCounter<long> ProducerBrokerAdmissionBlocks = BudgetCounter(
        "dekaf.producer.broker.admission_blocks", "{event}",
        "Times the admission gate blocked a send on the broker budget.",
        static budget => budget.AdmissionBlockEvents);

    internal static readonly ObservableCounter<long> ProducerBrokerCapacityProbeSuccesses = BudgetCounter(
        "dekaf.producer.broker.capacity_probe.successes", "{probe}",
        "Capacity probes that raised the broker budget.",
        static budget => budget.CapacityProbeSuccessCount);

    internal static readonly ObservableCounter<long> ProducerBrokerCapacityProbeFailures = BudgetCounter(
        "dekaf.producer.broker.capacity_probe.failures", "{probe}",
        "Capacity probes that failed and restored the prior budget.",
        static budget => budget.CapacityProbeFailureCount);

    internal static readonly ObservableGauge<long> ProducerBrokerConnections = SenderGauge(
        "dekaf.producer.broker.connections", "{connection}",
        "Current adaptive connection width per broker.",
        static sender => sender.CurrentConnectionCount);

    internal static readonly ObservableGauge<long> ProducerBrokerInFlightBytes = SenderGauge(
        "dekaf.producer.broker.in_flight_bytes", "By",
        "Bytes written but not yet acknowledged per broker.",
        static sender => sender.InFlightBytes);

    internal static readonly ObservableGauge<long> ProducerBrokerInFlightRequests = SenderGauge(
        "dekaf.producer.broker.in_flight_requests", "{request}",
        "Produce requests awaiting a broker response.",
        static sender => sender.InFlightRequestCount);

    /// <summary>
    /// Registers a producer's state source. Called from the <c>KafkaProducer</c> constructor.
    /// </summary>
    internal static void RegisterProducerState(ProducerStateSource source)
    {
        s_producerStateSources.TryAdd(source, 0);
    }

    /// <summary>
    /// Unregisters a producer's state source. Called from <c>KafkaProducer.DisposeAsync</c>.
    /// </summary>
    internal static void UnregisterProducerState(ProducerStateSource source)
    {
        s_producerStateSources.TryRemove(source, out _);
    }

    private static ObservableGauge<long> ProducerGauge(
        string name, string unit, string description, Func<ProducerStateSource, Measurement<long>> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableGauge(
            name, () => ObserveProducers(selector), unit, description);
    }

    // Amounts that add up across producers and partitions are UpDownCounters; gauges are for values
    // whose sum means nothing, such as IDs.
    private static ObservableUpDownCounter<long> ProducerUpDownCounter(
        string name, string unit, string description, Func<ProducerStateSource, Measurement<long>> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableUpDownCounter(
            name, () => ObserveProducers(selector), unit, description);
    }

    private static ObservableUpDownCounter<long> ProducerValuesUpDownCounter(
        string name, string unit, string description, Func<ProducerStateSource, IEnumerable<Measurement<long>>> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableUpDownCounter(
            name, () => ObserveProducers(selector), unit, description);
    }

    private static ObservableGauge<long> ProducerValuesGauge(
        string name, string unit, string description, Func<ProducerStateSource, IEnumerable<Measurement<long>>> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableGauge(
            name, () => ObserveProducers(selector), unit, description);
    }

    private static ObservableGauge<long> BudgetGauge(
        string name, string unit, string description, Func<BrokerUnackedByteBudget, long> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableGauge(
            name, () => ObserveProducers(source => source.BudgetValues(selector)), unit, description);
    }

    private static ObservableCounter<long> BudgetCounter(
        string name, string unit, string description, Func<BrokerUnackedByteBudget, long> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableCounter(
            name, () => ObserveProducers(source => source.BudgetValues(selector)), unit, description);
    }

    private static ObservableGauge<long> SenderGauge(
        string name, string unit, string description, Func<BrokerSender, long> selector)
    {
        return DekafDiagnostics.Meter.CreateObservableGauge(
            name, () => ObserveProducers(source => source.SenderValues(selector)), unit, description);
    }

    // A source that throws (e.g. producer mid-disposal) is skipped rather than
    // aborting the scrape for every other registered producer — the same
    // isolation ObserveAllConsumerLag applies. Selectors are lazy iterators, so
    // each source is materialized inside the guard to also cover enumeration.
    private static IEnumerable<Measurement<T>> ObserveProducers<T>(
        Func<ProducerStateSource, IEnumerable<Measurement<T>>> selector)
        where T : struct
    {
        foreach ((ProducerStateSource? source, _) in s_producerStateSources)
        {
            Measurement<T>[] measurements;
            try
            {
                measurements = selector(source).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (Measurement<T> measurement in measurements)
            {
                yield return measurement;
            }
        }
    }

    private static IEnumerable<Measurement<long>> ObserveProducers(
        Func<ProducerStateSource, Measurement<long>> selector)
    {
        foreach ((ProducerStateSource? source, _) in s_producerStateSources)
        {
            Measurement<long> measurement;
            try
            {
                measurement = selector(source);
            }
            catch
            {
                continue;
            }

            yield return measurement;
        }
    }
}
