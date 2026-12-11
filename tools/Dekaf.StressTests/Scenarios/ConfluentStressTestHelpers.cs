using System.Diagnostics;
using Dekaf.StressTests.Metrics;
using Dekaf.Tooling;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.StressTests.Scenarios;

internal static class ConfluentStressTestHelpers
{
    /// <summary>
    /// librdkafka local queue byte bound, derived from Dekaf's
    /// <see cref="StressTestHelpers.ProducerBufferMemoryBytes"/> so both clients absorb
    /// the same backlog before backpressure kicks in.
    /// </summary>
    internal const int QueueBufferingMaxKbytes = (int)(StressTestHelpers.ProducerBufferMemoryBytes / 1024);

    /// <summary>
    /// librdkafka's maximum, so the byte bound above is always the binding limit —
    /// matching Dekaf's bytes-only BufferMemory regardless of --message-size (the
    /// default 100k count cap would bind first for messages under ~10 KB).
    /// </summary>
    internal const int QueueBufferingMaxMessages = ConfluentProducerBackpressure.QueueBufferingMaxMessages;

    // --- Consumer fetch sizing -------------------------------------------------------------
    // Mirrors Dekaf's ConsumerBuilder.ForHighThroughput() preset (src/Dekaf/Builders.cs) so the
    // Confluent consumer stress test fetches with the same bounds instead of librdkafka's much
    // smaller defaults (max.partition.fetch.bytes 1 MB, fetch.max.bytes 50 MB, fetch.wait.max.ms
    // 500 ms, queued.max.messages.kbytes 64 MB). Without this the "consumer" scenario measures a
    // configuration gap rather than the client — the producer scenarios already match buffers
    // this way via QueueBufferingMaxKbytes. Keep these in sync with ForHighThroughput() by hand:
    // the preset's fields are private, so there is no compile-time link (same constraint as
    // QueueBufferingMaxMessages above). librdkafka has no adaptive-fetch-sizing or explicit
    // max-poll-records equivalent, so these pin the preset's base fetch sizes; the consume loop
    // is single-message (consumer.Consume) either way. CRC validation is aligned implicitly:
    // ForHighThroughput() sets CheckCrcs=false, matching librdkafka's check.crcs default (false),
    // so neither client re-validates CRC32C on fetch.
    //
    // Known unmatchable asymmetry, disclosed rather than hidden: ForHighThroughput() gives the
    // Dekaf consumer 3 connections per broker (2 usable fetch paths + 1 coordination), while
    // librdkafka uses a single fetch connection per broker and exposes no knob to add more. The
    // JSON results record this as ConsumerConnectionsPerBroker (3 vs 1) and the markdown report
    // carries a caveat line. Dekaf's deserialization path is otherwise identical to Confluent's:
    // the scenarios deliberately do NOT enable WithCachedStringValues(), which would let Dekaf
    // skip per-message UTF-8 decode entirely on the identical-value seed data.

    /// <summary>Dekaf <c>_fetchMinBytes</c> — fetch.min.bytes.</summary>
    internal const int FetchMinBytes = 1024;

    /// <summary>Dekaf <c>_fetchMaxWaitMs</c> — fetch.wait.max.ms.</summary>
    internal const int FetchMaxWaitMs = 200;

    /// <summary>Dekaf <c>_maxPartitionFetchBytes</c> (preset base, pre-adaptive) — max.partition.fetch.bytes.</summary>
    internal const int MaxPartitionFetchBytes = 4 * 1024 * 1024;

    /// <summary>Dekaf <c>_fetchMaxBytes</c> (preset base, pre-adaptive) — fetch.max.bytes.</summary>
    internal const int FetchMaxBytes = 100 * 1024 * 1024;

    /// <summary>
    /// librdkafka's local fetch queue is its prefetch pipeline (analogous to Dekaf's
    /// <c>_prefetchPipelineDepth = 5</c>). Size it well above the 64 MB default so prefetch, not
    /// the client's decode loop, is never the bottleneck. Range is 1..2097151 KB (≈2 GB).
    /// </summary>
    internal const int QueuedMaxMessagesKbytes = 1024 * 1024;

    /// <summary>Companion to <see cref="QueuedMaxMessagesKbytes"/> — raise the message-count prefetch cap above the 100k default.</summary>
    internal const int QueuedMinMessages = 1_000_000;

    /// <summary>
    /// Queries the high watermark of each partition, mirroring
    /// <see cref="StressTestHelpers.QueryEndOffsetsAsync"/> for Confluent scenarios
    /// (which stay Dekaf-free end to end).
    /// </summary>
    internal static long[] QueryEndOffsets<TKey, TValue>(
        ConfluentKafka.IConsumer<TKey, TValue> consumer,
        string topic,
        int partitionCount,
        TimeSpan timeout)
    {
        long[] endOffsets = new long[partitionCount];
        for (int p = 0; p < partitionCount; p++)
        {
            ConfluentKafka.WatermarkOffsets watermarks = consumer.QueryWatermarkOffsets(new ConfluentKafka.TopicPartition(topic, p), timeout);
            endOffsets[p] = watermarks.High.Value;
        }

        return endOffsets;
    }

    private const int EndOffsetQueryMaxAttempts = 3;
    private static readonly TimeSpan s_endOffsetQueryAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_endOffsetQueryRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Sums the high watermarks across all partitions of <paramref name="topic"/> via a
    /// short-lived Confluent consumer. Retries brief transient client-startup failures
    /// (such as librdkafka's broker-handle replacement race on a fresh multi-broker consumer)
    /// while still returning null when the broker is genuinely unreachable. See
    /// <see cref="StressTestHelpers.QueryTotalEndOffsetAsync"/> for why producer
    /// scenarios snapshot this before and after the run.
    /// </summary>
    internal static Task<long?> QueryTotalEndOffsetAsync(string bootstrapServers, string topic, int partitionCount)
    {
        return QueryTotalEndOffsetWithRetriesAsync(
            () =>
            {
                var config = new ConfluentKafka.ConsumerConfig
                {
                    BootstrapServers = bootstrapServers,
                    ClientId = "stress-watermark-query",
                    GroupId = $"stress-watermark-{Guid.NewGuid():N}"
                };

                using ConfluentKafka.IConsumer<ConfluentKafka.Ignore, ConfluentKafka.Ignore> consumer = new ConfluentKafka.ConsumerBuilder<ConfluentKafka.Ignore, ConfluentKafka.Ignore>(config).Build();
                return QueryEndOffsets(consumer, topic, partitionCount, s_endOffsetQueryAttemptTimeout).Sum();
            },
            EndOffsetQueryMaxAttempts,
            s_endOffsetQueryRetryDelay);
    }

    internal static async Task<long?> QueryTotalEndOffsetWithRetriesAsync(
        Func<long> query,
        int maxAttempts,
        TimeSpan retryDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return query();
            }
            catch (Exception ex)
            {
                if (attempt == maxAttempts)
                {
                    Console.WriteLine($"  Warning: end offset query failed after {attempt} attempts: {ex.Message}");
                    return null;
                }

                Console.WriteLine($"  Warning: end offset query attempt {attempt}/{maxAttempts} failed: {ex.Message}; retrying...");

                if (retryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelay).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Produces one message, blocking briefly and retrying while librdkafka's local
    /// queue is full. This mirrors Dekaf's BufferMemory backpressure: without it,
    /// queue-full messages are silently dropped and counted as errors, which makes
    /// throughput numbers incomparable (drops vs. delivered goodput).
    /// </summary>
    internal static void ProduceWithBackpressure<TKey, TValue>(
        ConfluentKafka.IProducer<TKey, TValue> producer,
        string topic,
        ConfluentKafka.Message<TKey, TValue> message,
        Action<ConfluentKafka.DeliveryReport<TKey, TValue>>? deliveryHandler,
        CancellationToken cancellationToken)
    {
        ConfluentProducerBackpressure.ProduceWithBackpressure(
            producer,
            topic,
            message,
            deliveryHandler,
            cancellationToken);
    }

    /// <summary>
    /// Produces one message and records the full delivery round-trip into
    /// <paramref name="latency"/> via the delivery report callback, without
    /// stalling the produce loop.
    /// </summary>
    internal static void SampleDeliveryLatency(
        ConfluentKafka.IProducer<string, string> producer,
        string topic,
        ConfluentKafka.Message<string, string> message,
        LatencyTracker latency,
        ThroughputTracker throughput,
        CancellationToken cancellationToken,
        long? messageIndex = null)
    {
        long start = Stopwatch.GetTimestamp();
        latency.BeginDeliverySample();
        try
        {
            ProduceWithBackpressure(producer, topic, message, report =>
            {
                try
                {
                    if (report.Error.IsError)
                    {
                        // The message was already accepted into MessageCount when enqueued, so a
                        // failed delivery report is a delivery error, not a loop error. Unsampled
                        // fire-and-forget messages carry no report handler (the per-message handler
                        // shim would skew the throughput comparison), so their failures surface via
                        // the always-fatal delivered-vs-accepted shortfall check instead.
                        throughput.RecordDeliveryError(
                            "Confluent.Kafka.Error",
                            report.Error.ToString(),
                            "SampleDeliveryLatency delivery report",
                            messageIndex);
                    }
                    else
                    {
                        latency.RecordTicks(Stopwatch.GetTimestamp() - start, messageIndex);
                    }
                }
                finally
                {
                    latency.CompleteDeliverySample();
                }
            }, cancellationToken);
        }
        catch
        {
            latency.CompleteDeliverySample();
            throw;
        }
    }

    /// <summary>
    /// Warms up the producer and snapshots the pre-run end offset, waiting for the
    /// warmup messages to drain first — mirroring
    /// <see cref="StressTestHelpers.WarmUpProducerAndQueryStartOffsetAsync"/>. Without the
    /// drain wait, warmup messages landing after the snapshot inflate the run's delivered
    /// count and can mask real loss.
    /// </summary>
    internal static async Task<long?> WarmUpProducerAndQueryStartOffsetAsync(
        ConfluentKafka.IProducer<string, string> producer,
        StressTestOptions options,
        IStressTestScenario scenario,
        ThroughputTracker throughput,
        LatencyTracker latency,
        CancellationToken cancellationToken,
        bool awaitDelivery = false)
    {
        long? startOffset = await QueryTotalEndOffsetAsync(options.BootstrapServers, options.Topic, options.Partitions).ConfigureAwait(false);
        string value = new string('x', options.MessageSizeBytes);
        Console.WriteLine($"  Warming up {scenario.Client} {scenario.Name}: {options.ProducerWarmupSeconds}s of workload in six drain/reuse cycles...");
        await producer.ProduceAsync(options.Topic, new ConfluentKafka.Message<string, string>
        {
            Key = StressTestHelpers.GetKey(0),
            Value = value
        }, cancellationToken).ConfigureAwait(false);
        throughput.Warmup = await ProducerWarmup.RunAsync(
            options.ProducerWarmupSeconds,
            (duration, cycleThroughput, token) => ProducerWorkload.RunAsync(producer, options, scenario.Client, scenario.Name, cycleThroughput,
                latency,
                duration, awaitDelivery, token), cancellationToken).ConfigureAwait(false);
        return await QueryTotalEndOffsetAfterProducerDrainAsync(
            options, startOffset, throughput.Warmup.CompletedMessages + 1, throughput,
            "Warmup drain").ConfigureAwait(false);
    }

    internal static async Task<long?> WarmUpProducerAndQueryStartOffsetAsync<TKey, TValue>(
        ConfluentKafka.IProducer<TKey, TValue> producer,
        StressTestOptions options,
        string producerName,
        ThroughputTracker throughput,
        TKey warmupKey,
        TValue warmupValue)
    {
        long? warmupStartOffset = await QueryTotalEndOffsetAsync(options.BootstrapServers, options.Topic, options.Partitions).ConfigureAwait(false);

        Console.WriteLine($"  Warming up {producerName}...");
        for (int i = 0; i < StressTestHelpers.ProducerWarmupMessageCount; i++)
        {
            producer.Produce(options.Topic, new ConfluentKafka.Message<TKey, TValue>
            {
                Key = warmupKey,
                Value = warmupValue
            });
        }

        FlushWithTimeout(producer, throughput);

        return await QueryTotalEndOffsetAfterProducerDrainAsync(
            options,
            warmupStartOffset,
            StressTestHelpers.ProducerWarmupMessageCount,
            throughput,
            "Warmup drain").ConfigureAwait(false);
    }

    /// <summary>
    /// Confluent counterpart of
    /// <see cref="StressTestHelpers.QueryTotalEndOffsetAfterProducerDrainAsync"/>: same
    /// shared catch-up loop, Confluent-only watermark query so these scenarios stay
    /// Dekaf-free end to end.
    /// </summary>
    internal static Task<long?> QueryTotalEndOffsetAfterProducerDrainAsync(
        StressTestOptions options,
        long? startOffset,
        long acceptedMessages,
        ThroughputTracker throughput,
        string operation)
    {
        return StressTestHelpers.WaitForEndOffsetCatchUpAsync(
            () => QueryTotalEndOffsetAsync(options.BootstrapServers, options.Topic, options.Partitions),
            startOffset,
            acceptedMessages,
            throughput,
            operation);
    }

    /// <summary>
    /// Flushes the producer, recording an error when messages remain queued after the
    /// timeout: a flush that cannot drain against a healthy broker means the client is
    /// stuck, and the leftover messages will surface as undelivered loss.
    /// </summary>
    internal static void FlushWithTimeout<TKey, TValue>(
        ConfluentKafka.IProducer<TKey, TValue> producer,
        ThroughputTracker throughput,
        TimeSpan? timeout = null)
    {
        int remaining = producer.Flush(timeout ?? StressTestHelpers.OperationTimeout);
        if (remaining > 0)
        {
            string message = $"Flush timed out with {remaining:N0} messages still queued";
            Console.WriteLine($"  Error: {message}");
            throughput.RecordError("FlushTimeout", message, "Flush");
        }
    }
}
