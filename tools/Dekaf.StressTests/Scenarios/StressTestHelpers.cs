using System.Diagnostics;
using System.Runtime.CompilerServices;
using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;

namespace Dekaf.StressTests.Scenarios;

internal static class StressTestHelpers
{
    // Run the same consumer, replay loop and observers in warmup and measurement.
    // ProducerWarmup's existing six-cycle scheduler records completed workload and
    // runtime samples; each consumer iterator unwinds before the next cycle begins.
    internal static async Task<StressTestResult> RunConsumerAsync(
        StressTestOptions options, IStressTestScenario scenario,
        Func<ThroughputTracker, CancellationToken, Task> consume,
        int connectionsPerBroker,
        Func<ConsumerDiagnosticSnapshot?>? captureConsumerDiagnostics = null,
        CancellationToken cancellationToken = default)
    {
        var throughput = new ThroughputTracker();
        Console.WriteLine($"  Warming up {scenario.Client} {scenario.Name}: {options.ProducerWarmupSeconds}s of replay workload...");
        throughput.Warmup = await ProducerWarmup.RunAsync(options.ProducerWarmupSeconds,
            async (duration, cycleThroughput, token) =>
            {
                (StressTestResult Result, double WorkloadSeconds) cycle = await RunConsumerCycleAsync(options, scenario, consume, connectionsPerBroker,
                    captureConsumerDiagnostics, duration, cycleThroughput, token).ConfigureAwait(false);
                return new ProducerWorkloadResult(cycle.WorkloadSeconds, cycle.Result.Throughput, cycle.Result.GcStats);
            }, cancellationToken).ConfigureAwait(false);
        return (await RunConsumerCycleAsync(options, scenario, consume, connectionsPerBroker,
            captureConsumerDiagnostics, TimeSpan.FromMinutes(options.DurationMinutes), throughput, cancellationToken).ConfigureAwait(false)).Result;
    }

    internal static async Task<(StressTestResult Result, double WorkloadSeconds)> RunConsumerCycleAsync(
        StressTestOptions options, IStressTestScenario scenario,
        Func<ThroughputTracker, CancellationToken, Task> consume, int connectionsPerBroker,
        Func<ConsumerDiagnosticSnapshot?>? captureConsumerDiagnostics,
        TimeSpan duration, ThroughputTracker tracker, CancellationToken token)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var gcStats = new GcStats();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The duration stops ingress. Observers stay alive until the consumer has
        // finished its current pass and drained, including any deadline overrun.
        using var observations = CancellationTokenSource.CreateLinkedTokenSource(token);
        using ConsumerFetchDiagnosticsTracker? diagnostics = captureConsumerDiagnostics is null ? null
            : new ConsumerFetchDiagnosticsTracker(options.Topic, enabled: options.EnableConsumerFetchDiagnostics);
        if (captureConsumerDiagnostics?.Invoke() is { } initial)
        {
            diagnostics?.Start(initial);
        }

        DateTime startedAt = DateTime.UtcNow;
        if (tracker.Warmup is not null)
        {
            Console.WriteLine($"  Running {scenario.Client} {scenario.Name} stress test for {options.DurationMinutes} minutes...");
        }

        LogResourceUsage("Initial");
        tracker.Start();
        Task stop = ProducerWorkload.StopIngressAsync(cts, duration, TimeProvider.System);
        using IDisposable watchdog = options.ProgressWatchdog.Track(tracker, scenario.Client, scenario.Name,
            captureConsumerDiagnostics: captureConsumerDiagnostics);
        Task sampler = RunSamplerAsync(tracker, observations.Token);
        Task resources = RunResourceMonitorAsync(observations.Token);
        Task diagnosticSampler = diagnostics?.RunSamplerAsync(captureConsumerDiagnostics!, observations.Token) ?? Task.CompletedTask;
        double workloadSeconds;
        try
        {
            await consume(tracker, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // The declared workload duration ended; the iterator has unwound.
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // Retain the replay failure even if an observer also fails during cleanup.
            Console.Error.WriteLine($"  {scenario.Client} {scenario.Name} error: {error}");
            tracker.RecordError(error, $"{scenario.Name} loop");
        }
        finally
        {
            workloadSeconds = tracker.Elapsed.TotalSeconds;
            cts.Cancel();
            observations.Cancel();
            await stop.ConfigureAwait(false);
            try
            {
                await Task.WhenAll(sampler, resources, diagnosticSampler).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (observations.IsCancellationRequested) { }

            tracker.Stop();
            gcStats.Capture();
        }

        token.ThrowIfCancellationRequested();
        if (captureConsumerDiagnostics is not null)
        {
            diagnostics?.TryTakeSample(captureConsumerDiagnostics);
        }

        Console.WriteLine($"  Completed: {tracker.MessageCount:N0} messages, {tracker.GetAverageMessagesPerSecond():N0} msg/sec");
        LogResourceUsage("Final");
        return (new StressTestResult
        {
            Scenario = scenario.Name,
            Client = scenario.Client,
            DurationMinutes = options.DurationMinutes,
            BrokerCount = options.BrokerCount,
            MessageSizeBytes = options.MessageSizeBytes,
            ConsumerSeedBatchSizeBytes = options.ConsumerSeedBatchSizeBytes,
            ConsumerConnectionsPerBroker = connectionsPerBroker,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTime.UtcNow,
            Throughput = tracker.GetSnapshot(),
            Latency = null,
            GcStats = gcStats.ToSnapshot(),
            CpuTimeSeconds = tracker.CpuTimeSeconds,
            ConsumerFetchDiagnostics = diagnostics?.GetSnapshot()
        }, workloadSeconds);
    }

    /// <summary>
    /// Pins the configured connection count for like-for-like comparison with Confluent
    /// unless the run asked to measure Dekaf's default adaptive scaling.
    /// </summary>
    internal static ProducerBuilder<TKey, TValue> WithStressConnectionPolicy<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        StressTestOptions options)
    {
        return options.AdaptiveConnections ? builder : builder.WithoutAdaptiveConnections();
    }

    /// <summary>
    /// Producer scenarios sample true end-to-end delivery latency on 1 in N messages.
    /// Fire-and-forget latency only measures buffer-append time, which says nothing
    /// about broker round-trips; sampling keeps the measurement honest without
    /// stalling the produce loop.
    /// </summary>
    internal const int LatencySampleInterval = 1000;

    /// <summary>
    /// Explicit producer buffer bound, mirrored on the Confluent side
    /// (<see cref="ConfluentStressTestHelpers.QueueBufferingMaxKbytes"/>). Without an
    /// explicit value, Dekaf auto-tunes BufferMemory to a share of total system RAM
    /// (multi-GB on CI runners), which lets fire-and-forget appends run far ahead of
    /// what the broker ever accepts and makes accepted-message counts meaningless as
    /// a throughput proxy.
    /// </summary>
    internal const ulong ProducerBufferMemoryBytes = 512UL * 1024 * 1024;

    /// <summary>
    /// Shared with <see cref="ConfluentStressTestHelpers"/> so both clients drain the
    /// same warmup target — a mismatch would corrupt one side's start-offset arithmetic
    /// and surface as a phantom shortfall on that client only.
    /// </summary>
    internal const int ProducerWarmupMessageCount = 1000;

    /// <summary>
    /// Throughput sampler tick. The stall detector in Program.CheckForFailures converts
    /// its seconds threshold using this, so changing the tick rescales nothing silently.
    /// </summary>
    internal const int SamplerIntervalSeconds = 1;

    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] s_preAllocatedKeys = CreatePreAllocatedKeys(10_000);
    private static readonly TimeSpan s_producerEndOffsetCatchUpTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_producerEndOffsetCatchUpDelay = TimeSpan.FromMilliseconds(500);

    private static string[] CreatePreAllocatedKeys(int count)
    {
        string[] keys = new string[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = $"key-{i}";
        }

        return keys;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string GetKey(long index)
    {
        return s_preAllocatedKeys[index % s_preAllocatedKeys.Length];
    }

    /// <summary>
    /// Histogram for sampled delivery latency. The sample includes time queued in the
    /// client's send buffer, which under saturation is seconds deep — so the range must
    /// be much wider than the LatencyTracker default (coarser buckets keep it at ~2.4 MB).
    /// Capture outliers from 100ms so the bounded timeline includes the multi-hundred-ms
    /// stalls that producer diagnostics correlate against probes, GC, and throughput.
    /// </summary>
    internal static LatencyTracker CreateDeliveryLatencyTracker()
    {
        return new(maxValueMs: 30_000, bucketWidthUs: 100, outlierThresholdMs: 100);
    }

    /// <summary>
    /// Queries the high watermark of each partition, giving the fixed end offsets that
    /// consumer scenarios replay against.
    /// </summary>
    internal static async Task<long[]> QueryEndOffsetsAsync<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        string topic,
        int partitionCount,
        CancellationToken cancellationToken)
    {
        long[] endOffsets = new long[partitionCount];
        for (int p = 0; p < partitionCount; p++)
        {
            WatermarkOffsets watermarks = await consumer
                .QueryWatermarkOffsetsAsync(new TopicPartition(topic, p), cancellationToken)
                .ConfigureAwait(false);
            endOffsets[p] = watermarks.High;
        }

        return endOffsets;
    }

    /// <summary>
    /// Sums the end offsets across all partitions of <paramref name="topic"/> via a
    /// short-lived Dekaf admin client (one batched ListOffsets request, no consumer
    /// group). Producer scenarios snapshot this before and after the run: the delta is
    /// the broker-confirmed delivered count, independent of how many appends the client
    /// accepted into its local buffer. Returns null on failure (e.g. broker unresponsive
    /// after the run); <see cref="ComputeDelivered"/> escalates that to a scenario
    /// failure so a dead broker can never masquerade as a throughput result.
    /// </summary>
    internal static async Task<long?> QueryTotalEndOffsetAsync(string bootstrapServers, string topic, int partitionCount)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using IAdminClient adminClient = Kafka.CreateAdminClient()
                .WithLoggerFactory(StressClientLogging.LoggerFactory)
                .WithBootstrapServers(bootstrapServers)
                .WithClientId("stress-watermark-query")
                .Build();

            IEnumerable<TopicPartitionOffsetSpec> specs = Enumerable.Range(0, partitionCount)
                .Select(p => new TopicPartitionOffsetSpec
                {
                    TopicPartition = new TopicPartition(topic, p),
                    Spec = OffsetSpec.Latest
                });

            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await adminClient.ListOffsetsAsync(specs, cancellationToken: cts.Token).ConfigureAwait(false);
            if (offsets.Count != partitionCount)
            {
                throw new InvalidOperationException(
                    $"end offset query returned {offsets.Count:N0} of {partitionCount:N0} partitions");
            }

            return offsets.Values.Sum(static info => info.Offset);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Warning: end offset query failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Runs the measured producer workload for <see cref="StressTestOptions.ProducerWarmupSeconds"/>
    /// across six load/drain cycles. <paramref name="awaitDelivery"/> selects per-message
    /// delivery waiting or fire-and-forget with sampled delivery latency, matching measurement.
    /// The final watermark must include CompletedMessages plus one for the metadata-priming
    /// ProduceAsync, so no warmup delivery can inflate the measured end-offset delta.
    /// </summary>
    internal static async Task<long?> WarmUpProducerAndQueryStartOffsetAsync(
        IKafkaProducer<string, string> producer,
        StressTestOptions options,
        IStressTestScenario scenario,
        ThroughputTracker throughput,
        LatencyTracker latency,
        CancellationToken cancellationToken,
        bool awaitDelivery = false)
    {
        long? startOffset = await QueryTotalEndOffsetAsync(
            options.BootstrapServers, options.Topic, options.Partitions).ConfigureAwait(false);
        string value = new string('x', options.MessageSizeBytes);
        Console.WriteLine($"  Warming up {scenario.Client} {scenario.Name}: {options.ProducerWarmupSeconds}s of workload in six drain/reuse cycles...");
        // Prime metadata asynchronously before timed warmup. Rotate the same keys and use
        // the same payload size as measurement, rather than warming one tiny keyed batch.
        await producer.ProduceAsync(options.Topic, GetKey(0), value, cancellationToken).ConfigureAwait(false);
        throughput.Warmup = await ProducerWarmup.RunAsync(
            options.ProducerWarmupSeconds,
            (duration, cycleThroughput, token) => ProducerWorkload.RunAsync(producer, options, scenario.Client, scenario.Name, cycleThroughput,
                latency,
                duration, awaitDelivery, token), cancellationToken,
            deliveryErrorTopic: awaitDelivery ? null : options.Topic).ConfigureAwait(false);
        long? offset = await QueryTotalEndOffsetAfterProducerDrainAsync(
            options.BootstrapServers, options.Topic, options.Partitions, startOffset,
            throughput.Warmup.CompletedMessages + 1, throughput, "Warmup drain").ConfigureAwait(false);
        ResetProducerDeliveryDiagnostics(producer);
        return offset;
    }

    internal static async Task<long?> WarmUpProducerAndQueryStartOffsetAsync<TKey, TValue>(
        IKafkaProducer<TKey, TValue> producer,
        StressTestOptions options,
        string producerName,
        ThroughputTracker throughput,
        TKey warmupKey,
        TValue warmupValue,
        CancellationToken cancellationToken)
    {
        long? warmupStartOffset = await QueryTotalEndOffsetAsync(
            options.BootstrapServers,
            options.Topic,
            options.Partitions).ConfigureAwait(false);

        Console.WriteLine($"  Warming up {producerName}...");
        // First produce uses ProduceAsync to prime the topic metadata cache asynchronously.
        // Send() would block the thread via FetchTopicMetadataSync (.GetAwaiter().GetResult())
        // which hangs if the broker is slow to respond to new topic metadata requests.
        await producer.ProduceAsync(options.Topic, warmupKey, warmupValue, cancellationToken).ConfigureAwait(false);
        for (int i = 1; i < ProducerWarmupMessageCount; i++)
        {
            await producer.FireAsync(options.Topic, warmupKey, warmupValue).ConfigureAwait(false);
        }

        await producer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        // A stale start snapshot is a correctness hazard, not just noise: warmup messages
        // landing after the snapshot would inflate the run's delivered count and mask real
        // loss, so a catch-up timeout here is recorded as an error via the tracker.
        long? startOffset = await QueryTotalEndOffsetAfterProducerDrainAsync(
            options.BootstrapServers,
            options.Topic,
            options.Partitions,
            warmupStartOffset,
            ProducerWarmupMessageCount,
            throughput,
            "Warmup drain").ConfigureAwait(false);
        ResetProducerDeliveryDiagnostics(producer);
        return startOffset;
    }

    /// <summary>
    /// Producer flush waits for broker responses, but replicated topic watermarks can
    /// trail leader-ack writes briefly. Wait for the post-run watermark snapshot to
    /// reach the accepted-message target before returning the final snapshot.
    /// </summary>
    internal static Task<long?> QueryTotalEndOffsetAfterProducerDrainAsync(
        string bootstrapServers,
        string topic,
        int partitionCount,
        long? startOffset,
        long acceptedMessages,
        ThroughputTracker throughput,
        string operation)
    {
        return WaitForEndOffsetCatchUpAsync(
            () => QueryTotalEndOffsetAsync(bootstrapServers, topic, partitionCount),
            startOffset,
            acceptedMessages,
            throughput,
            operation);
    }

    /// <summary>
    /// Client-agnostic catch-up loop shared by the Dekaf and Confluent scenarios; each
    /// side supplies its own watermark query so Confluent runs stay Dekaf-free. A catch-up
    /// timeout is recorded as an error on <paramref name="throughput"/> because a lagging
    /// snapshot either masks loss (warmup) or is loss (post-run).
    /// </summary>
    internal static async Task<long?> WaitForEndOffsetCatchUpAsync(
        Func<Task<long?>> queryTotalEndOffset,
        long? startOffset,
        long acceptedMessages,
        ThroughputTracker throughput,
        string operation)
    {
        if (startOffset is not { } start || acceptedMessages <= 0)
        {
            return await queryTotalEndOffset().ConfigureAwait(false);
        }

        long expectedEndOffset = start + acceptedMessages;
        DateTime deadline = DateTime.UtcNow + s_producerEndOffsetCatchUpTimeout;
        bool loggedWait = false;

        while (true)
        {
            long? endOffset = await queryTotalEndOffset().ConfigureAwait(false);
            if (endOffset is null || endOffset >= expectedEndOffset)
            {
                if (loggedWait && endOffset is not null)
                {
                    Console.WriteLine($"  End offsets caught up: observed {endOffset:N0}, target {expectedEndOffset:N0}");
                }

                return endOffset;
            }

            long lag = expectedEndOffset - endOffset.Value;
            if (DateTime.UtcNow >= deadline)
            {
                string message =
                    $"end offsets still lag accepted messages after " +
                    $"{s_producerEndOffsetCatchUpTimeout.TotalSeconds:N0}s: observed {endOffset:N0}, " +
                    $"target {expectedEndOffset:N0}, lag {lag:N0}";
                Console.WriteLine($"  Error: {message}");
                throughput.RecordError("EndOffsetCatchUpTimeout", message, operation);
                return endOffset;
            }

            if (!loggedWait)
            {
                Console.WriteLine(
                    $"  Waiting for broker end offsets to catch up: observed {endOffset:N0}, " +
                    $"target {expectedEndOffset:N0}, lag {lag:N0}");
                loggedWait = true;
            }

            await Task.Delay(s_producerEndOffsetCatchUpDelay, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Flushes the producer, recording a timeout as an error: a flush that cannot drain
    /// within the configured timeout (30 seconds by default) means the producer is stuck, and any
    /// still-buffered messages will surface as undelivered loss.
    /// </summary>
    internal static Task FlushWithTimeoutAsync<TKey, TValue>(
        IKafkaProducer<TKey, TValue> producer,
        ThroughputTracker throughput)
    {
        return FlushWithinDeadlineAsync(producer, throughput, OperationTimeout, CancellationToken.None);
    }

    internal static async Task FlushWithinDeadlineAsync<TKey, TValue>(
        IKafkaProducer<TKey, TValue> producer, ThroughputTracker throughput,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task flushing = producer.FlushAsync(cancellationToken).AsTask();
        try
        {
            await flushing.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            string message = $"Flush did not complete within {timeout.TotalSeconds:N3} seconds";
            Console.WriteLine($"  Error: {message}");
            throughput.RecordError("FlushTimeout", message, "FlushAsync");
        }
        finally
        {
            // A broken producer may ignore cancellation and fault after the bounded wait.
            if (!flushing.IsCompletedSuccessfully)
            {
                _ = flushing.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Disposes the producer, recording a timeout as an error — a hung dispose is a
    /// shutdown bug even when every message was already delivered.
    /// </summary>
    internal static Task DisposeWithTimeoutAsync(
        IKafkaProducer<string, string> producer,
        ThroughputTracker throughput)
    {
        return DisposeWithTimeoutAsync(producer, throughput, OperationTimeout);
    }

    internal static async Task DisposeWithTimeoutAsync(
        IKafkaProducer<string, string> producer,
        ThroughputTracker throughput,
        TimeSpan timeout)
    {
        try
        {
            await producer.DisposeAsync().AsTask()
                .WaitAsync(timeout, CancellationToken.None).ConfigureAwait(false);
            Console.WriteLine($"  Producer disposed successfully");
        }
        catch (TimeoutException)
        {
            string message = $"Dispose did not complete within {timeout.TotalSeconds:N0} seconds";
            Console.WriteLine($"  Error: {message}");
            throughput.RecordError("DisposeTimeout", message, "DisposeAsync");
        }
    }

    /// <summary>
    /// Computes the delivered-message count from before/after end-offset snapshots and
    /// logs it against the client-accepted count so the gap (buffered-but-never-delivered
    /// messages) is visible in run output. Throws when either snapshot is missing: that
    /// means the broker was unreachable, the producer result is meaningless, and the
    /// scenario must fail loudly instead of letting reporting fall back to the
    /// client-side append rate (which once published a dead broker's buffer churn as
    /// headline throughput).
    /// </summary>
    internal static long ComputeDelivered(long? startOffset, long? endOffset, ThroughputTracker throughput)
    {
        if (startOffset is not { } start || endOffset is not { } end)
        {
            throw new InvalidOperationException(
                "Broker-confirmed delivered count unavailable (end-offset query failed — broker likely " +
                "unhealthy or dead). Failing the scenario rather than reporting the client-side append rate.");
        }

        long delivered = end - start;
        double elapsedSeconds = throughput.Elapsed.TotalSeconds;
        long accepted = throughput.MessageCount;
        double rate = elapsedSeconds > 0 ? delivered / elapsedSeconds : 0;
        Console.WriteLine($"  Delivered (broker-confirmed): {delivered:N0} messages, {rate:N0} msg/sec " +
            $"({(accepted > 0 ? delivered * 100.0 / accepted : 0):F1}% of {accepted:N0} accepted)");
        return delivered;
    }

    internal static void ConfigureProducerDeliveryDiagnostics<TKey, TValue>(
        ProducerBuilder<TKey, TValue> builder,
        StressTestOptions options)
    {
        if (options.EnableProducerDeliveryDiagnostics)
        {
            builder.WithDeliveryDiagnostics();
        }
    }

    internal static ProducerDeliveryDiagnosticsSnapshot? CaptureProducerDeliveryDiagnostics<TKey, TValue>(
        IKafkaProducer<TKey, TValue> producer,
        StressTestOptions options)
    {
        if (producer is not IProducerDiagnostics diagnostics)
        {
            return null;
        }

        ProducerDeliveryDiagnosticsSnapshot snapshot = diagnostics.GetDeliveryDiagnosticsSnapshot();
        if (options.EnableProducerDeliveryDiagnostics && snapshot.Batches.Count > 0)
        {
            Console.WriteLine($"  Captured producer delivery diagnostics: " +
                $"inFlight={snapshot.InFlightBatchCount:N0}, batches={snapshot.Batches.Count:N0}");
        }

        return snapshot;
    }

    internal static void ResetProducerDeliveryDiagnostics<TKey, TValue>(
        IKafkaProducer<TKey, TValue> producer)
    {
        if (producer is IProducerDiagnostics diagnostics)
        {
            diagnostics.ResetProduceRequestDiagnostics();
        }
    }

    internal static ConsumerDiagnosticSnapshot? CaptureConsumerDiagnostics<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer)
    {
        return (consumer as KafkaConsumer<TKey, TValue>)?.CaptureDiagnosticSnapshot();
    }

    /// <summary>
    /// Produces one message via ProduceAsync and records the full delivery round-trip
    /// into <paramref name="latency"/> when it completes. The append (including
    /// BufferMemory backpressure) runs synchronously like FireAsync; only the wait
    /// for the broker acknowledgment is fire-and-forget, so the produce loop is not
    /// stalled by the delivery round-trip.
    /// </summary>
    internal static void SampleDeliveryLatency(
        IKafkaProducer<string, string> producer,
        string topic,
        string key,
        string value,
        LatencyTracker latency,
        ThroughputTracker throughput,
        long? messageIndex = null)
    {
        latency.BeginDeliverySample();
        _ = SampleAsync();

        async Task SampleAsync()
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                await producer.ProduceAsync(topic, key, value).ConfigureAwait(false);
                latency.RecordTicks(Stopwatch.GetTimestamp() - start, messageIndex);
            }
            catch (Exception ex)
            {
                // Detail only: the failure count is already captured via the producer's
                // dekaf.producer.send.errors metric (DekafDeliveryErrorListener), and
                // this message was accepted into MessageCount before delivery failed.
                throughput.RecordDeliveryErrorDetail(ex, "SampleDeliveryLatency", messageIndex);
            }
            finally
            {
                latency.CompleteDeliverySample();
            }
        }
    }

    internal static ThroughputSampler StartSampler(
        ThroughputTracker throughput,
        CancellationToken cancellationToken)
    {
        return new(throughput, cancellationToken);
    }

    internal sealed class ThroughputSampler : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly Task _samplerTask;

        internal ThroughputSampler(ThroughputTracker throughput, CancellationToken cancellationToken)
        {
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _samplerTask = RunSamplerAsync(throughput, _cancellation.Token);
        }

        internal async ValueTask StopAsync()
        {
            _cancellation.Cancel();
            await _samplerTask.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                _cancellation.Dispose();
            }
        }
    }

    internal static Task RunSamplerAsync(ThroughputTracker throughput, CancellationToken cancellationToken)
    {
        return RunPeriodicAsync(
            TimeSpan.FromSeconds(SamplerIntervalSeconds),
            throughput.TakeSample,
            cancellationToken);
    }

    internal static async Task RunResourceMonitorAsync(CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        await RunPeriodicAsync(
            TimeSpan.FromSeconds(5),
            () => LogResourceUsage("Monitor", process),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RunPeriodicAsync(
        TimeSpan interval,
        Action action,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                action();
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal static void LogResourceUsage(string label, Process? process = null)
    {
        if (process is null)
        {
            using var ownedProcess = Process.GetCurrentProcess();
            LogResourceUsage(label, ownedProcess);
            return;
        }
        // Refresh is essential: Process caches metrics at creation time, so without
        // this call the properties below would return stale values.
        process.Refresh();

        double workingSet = process.WorkingSet64 / (1024.0 * 1024.0);
        double privateMemory = process.PrivateMemorySize64 / (1024.0 * 1024.0);
        double gcHeap = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        int threadCount = process.Threads.Count;
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);

        Console.WriteLine($"  [{DateTime.UtcNow:HH:mm:ss}] {label} Resources: " +
            $"WorkingSet={workingSet:F1}MB, Private={privateMemory:F1}MB, GCHeap={gcHeap:F1}MB, " +
            $"Threads={threadCount}, GC=[{gen0}/{gen1}/{gen2}]");
    }
}
