using System.Diagnostics;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.StressTests.Scenarios;

internal sealed class ProducerRoundTripStressTest : IStressTestScenario
{
    public string Name => "producer-roundtrip-steady";
    public string Client => "Dekaf";

    public async Task<StressTestResult> RunAsync(StressTestOptions options, CancellationToken cancellationToken)
    {
        RoundTripScenarioHelpers.ValidateOptions(options);

        var throughput = new ThroughputTracker();
        var factory = new RoundTripMessageFactory(Guid.NewGuid().ToString("N"), options.Partitions, options.MessageSizeBytes);
        DateTime startedAt = DateTime.UtcNow;

        await using IKafkaConsumer<string, byte[]> consumer = await Kafka.CreateConsumer<string, byte[]>()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(options.BootstrapServers)
            .WithClientId("stress-roundtrip-consumer-dekaf")
            .WithGroupId($"stress-roundtrip-dekaf-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            // The Confluent round-trip consumer runs EnableAutoCommit=false. Match it:
            // with Auto mode the background loop would send OffsetCommit RPCs every 5s
            // during a latency-measured scenario that Confluent's side never pays.
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            // Same fetch and prefetch bounds as the Confluent round-trip consumer, taken from
            // the ForHighThroughput() values that ConfluentStressTestHelpers mirrors. Without
            // them each client consumes on its own defaults and the consume phase measures the
            // configuration gap instead of the client (#5040). Connection count, adaptive
            // sizing and CRC checks stay at their defaults: librdkafka has no matching knobs.
            .WithFetchMinBytes(ConfluentStressTestHelpers.FetchMinBytes)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(ConfluentStressTestHelpers.FetchMaxWaitMs))
            .WithMaxPartitionFetchBytes(ConfluentStressTestHelpers.MaxPartitionFetchBytes)
            .WithFetchMaxBytes(ConfluentStressTestHelpers.FetchMaxBytes)
            .WithFetchBufferMemory(ConfluentStressTestHelpers.QueuedMaxMessagesKbytes * 1024L)
            .BuildAsync(cancellationToken);

        ProducerBuilder<string, byte[]> builder = Kafka.CreateProducer<string, byte[]>()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(options.BootstrapServers)
            .WithClientId("stress-roundtrip-producer-dekaf")
            // Deliberately exercise retry duplicate detection; idempotent producers
            // would suppress the failure class this scenario is meant to expose.
            .WithIdempotence(false)
            .WithAcks(Acks.All)
            .WithPartitioner(PartitionerType.Murmur2)
            .WithLinger(TimeSpan.FromMilliseconds(options.LingerMs))
            .WithBatchSize(options.BatchSize)
            .WithBufferMemory(StressTestHelpers.ProducerBufferMemoryBytes)
            .WithConnectionsPerBroker(options.ConnectionsPerBroker)
            // Confluent uses exactly the configured connection count. Keep this comparison
            // fixed too so adaptive scale events cannot change ordering or the test profile.
            .WithStressConnectionPolicy(options);

        _ = options.Compression switch
        {
            "lz4" => builder.UseLz4Compression(),
            "snappy" => builder.UseSnappyCompression(),
            "zstd" => builder.UseZstdCompression(),
            _ => builder
        };
        StressTestHelpers.ConfigureProducerDeliveryDiagnostics(builder, options);

        using DekafDeliveryErrorListener deliveryErrorListener = CreateDeliveryErrorListener(throughput);
        await using IKafkaProducer<string, byte[]> producer = await builder.BuildAsync(cancellationToken);
        _ = await StressTestHelpers.WarmUpProducerAndQueryStartOffsetAsync(
            producer,
            options,
            "Dekaf round-trip producer",
            throughput,
            "warmup",
            new byte[options.MessageSizeBytes],
            cancellationToken).ConfigureAwait(false);
        long[] startOffsets = await StressTestHelpers.QueryEndOffsetsAsync(
            consumer,
            options.Topic,
            options.Partitions,
            cancellationToken).ConfigureAwait(false);
        StressTestHelpers.ResetProducerDeliveryDiagnostics(producer);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var gcStats = new GcStats();
        throughput.Start();
        await using StressTestHelpers.ThroughputSampler sampler = StressTestHelpers.StartSampler(throughput, cancellationToken);
        var produceTimer = Stopwatch.StartNew();

        using (options.ProgressWatchdog.Track(
                   throughput,
                   Client,
                   Name,
                   () => StressTestHelpers.CaptureProducerDeliveryDiagnostics(producer, options)))
        using (var produceTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            produceTimeout.CancelAfter(RoundTripScenarioHelpers.GetTimeout(options));

            Console.WriteLine(RoundTripScenarioHelpers.GetProduceDescription(options, "Dekaf"));
            long estimatedLogBytes = 0L;
            int ordinal;
            for (ordinal = 0;
                 !RoundTripScenarioHelpers.HasReachedProduceLimit(
                     options,
                     estimatedLogBytes,
                     produceTimer.Elapsed);
                 ordinal++)
            {
                if (RoundTripScenarioHelpers.TryRecordProduceTimeout(
                        produceTimeout.IsCancellationRequested,
                        throughput,
                        client: "Dekaf",
                        ordinal: ordinal,
                        cancellationToken: cancellationToken))
                {
                    break;
                }

                // Safe to reuse the factory's per-partition buffer: FireAsync copies
                // key/value before its ValueTask completes (#2472).
                RoundTripMessage message = factory.Create(ordinal % options.Partitions);
                estimatedLogBytes += RoundTripScenarioHelpers.EstimateLogBytes(message);
                try
                {
                    await producer.FireAsync(options.Topic, message.Key, message.Value).ConfigureAwait(false);
                    throughput.RecordMessage(message.Value.Length);
                }
                catch (Exception ex)
                {
                    throughput.RecordError(ex, "Round-trip produce", ordinal);
                }

                if ((ordinal + 1) % 50_000 == 0)
                {
                    RoundTripScenarioHelpers.LogProduceProgress(
                        options,
                        ordinal + 1,
                        produceTimer.Elapsed);
                }
            }

            RoundTripScenarioHelpers.LogProduceWindowEnd(options, ordinal, estimatedLogBytes, produceTimer.Elapsed);
            await StressTestHelpers.FlushWithTimeoutAsync(producer, throughput).ConfigureAwait(false);
        }

        produceTimer.Stop();
        ProducerDeliveryDiagnosticsSnapshot? producerDiagnostics = StressTestHelpers.CaptureProducerDeliveryDiagnostics(producer, options);
        await sampler.StopAsync().ConfigureAwait(false);

        long[]? queriedEndOffsets = await RoundTripScenarioHelpers.TryQueryEndOffsetsAsync(
            token => StressTestHelpers.QueryEndOffsetsAsync(
                consumer,
                options.Topic,
                options.Partitions,
                token),
            throughput,
            StressTestHelpers.OperationTimeout,
            cancellationToken).ConfigureAwait(false);
        // Empty ranges let reporting preserve the produce/flush errors and delivery
        // diagnostics; timedOut below still makes the unverifiable validation fail.
        long[] endOffsets = queriedEndOffsets ?? startOffsets;
        long delivered = RoundTripScenarioHelpers.CountRecords(startOffsets, endOffsets);
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        var consumeProgress = new ThroughputTracker();
        consumeProgress.Start();
        var consumeTimer = Stopwatch.StartNew();
        using IDisposable consumeWatchdog = options.ProgressWatchdog.Track(
            consumeProgress,
            Client,
            $"{Name}-consume",
            captureConsumerDiagnostics: () => StressTestHelpers.CaptureConsumerDiagnostics(consumer));
        bool timedOut;
        try
        {
            timedOut = queriedEndOffsets is null || await ConsumeAndValidateAsync(
                    consumer,
                    options,
                    startOffsets,
                    endOffsets,
                    validator,
                    throughput,
                    cancellationToken,
                    () => consumeProgress.RecordMessage(0))
                .ConfigureAwait(false);
        }
        finally
        {
            consumeTimer.Stop();
            consumeProgress.Stop();
        }

        throughput.Stop();

        gcStats.Capture();
        RoundTripValidationSnapshot validation = validator.CreateSnapshot(timedOut);
        RoundTripScenarioHelpers.LogValidation(validation);

        return RoundTripScenarioHelpers.CreateResult(
            Name,
            Client,
            options,
            startedAt,
            throughput,
            gcStats,
            delivered,
            validation,
            RoundTripScenarioHelpers.CreatePhaseSnapshot(
                throughput.MessageCount,
                produceTimer.Elapsed,
                validation.ConsumedMessages,
                consumeTimer.Elapsed),
            producerDiagnostics);
    }

    internal static DekafDeliveryErrorListener CreateDeliveryErrorListener(
        ThroughputTracker throughput,
        string? topic = null)
    {
        return new(throughput, topic);
    }

    internal static async Task<bool> ConsumeAndValidateAsync(
        IKafkaConsumer<string, byte[]> consumer,
        StressTestOptions options,
        long[] startOffsets,
        long[] endOffsets,
        RoundTripValidator validator,
        ThroughputTracker throughput,
        CancellationToken cancellationToken,
        Action? recordProgress = null)
    {
        var completion = new RoundTripCompletionTracker(startOffsets, endOffsets);
        if (completion.IsComplete)
        {
            return false;
        }

        consumer.IncrementalAssign(Enumerable.Range(0, options.Partitions)
            .Select(partition => new TopicPartitionOffset(options.Topic, partition, startOffsets[partition])));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RoundTripScenarioHelpers.GetTimeout(options));

        try
        {
            // ConsumeAsync is intentional: ConsumeOneAsync and ConsumeBatchAsync currently
            // violate per-partition order across buffered fetches (#1813), which would make
            // this strict validator report false client correctness failures.
            await foreach (ConsumeResult<string, byte[]> record in consumer.ConsumeAsync(timeout.Token).ConfigureAwait(false))
            {
                recordProgress?.Invoke();
                int partition = record.Partition;
                if (completion.Record(partition, record.Offset))
                {
                    validator.Record(record.Key, record.Value, partition, record.Offset);
                }
                else
                {
                    validator.RecordUnexpected();
                }

                if (completion.IsComplete)
                {
                    return false;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throughput.RecordError(ex, "Round-trip consume");
            return false;
        }

        return !completion.IsComplete;
    }
}

internal sealed class ConfluentProducerRoundTripStressTest : IStressTestScenario
{
    public string Name => "producer-roundtrip-steady";
    public string Client => "Confluent";

    public async Task<StressTestResult> RunAsync(StressTestOptions options, CancellationToken cancellationToken)
    {
        RoundTripScenarioHelpers.ValidateOptions(options);

        var throughput = new ThroughputTracker();
        var factory = new RoundTripMessageFactory(Guid.NewGuid().ToString("N"), options.Partitions, options.MessageSizeBytes);
        DateTime startedAt = DateTime.UtcNow;

        var consumerConfig = new ConfluentKafka.ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = "stress-roundtrip-consumer-confluent",
            GroupId = $"stress-roundtrip-confluent-{Guid.NewGuid():N}",
            AutoOffsetReset = ConfluentKafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            // Match the Dekaf round-trip consumer's fetch and prefetch bounds. On librdkafka's
            // defaults the consume phase took 148.6s against Dekaf's 7.0s for the same 19.8M
            // records (#5040), so the round-trip rate measured configuration, not the client.
            FetchMinBytes = ConfluentStressTestHelpers.FetchMinBytes,
            FetchWaitMaxMs = ConfluentStressTestHelpers.FetchMaxWaitMs,
            MaxPartitionFetchBytes = ConfluentStressTestHelpers.MaxPartitionFetchBytes,
            FetchMaxBytes = ConfluentStressTestHelpers.FetchMaxBytes,
            QueuedMaxMessagesKbytes = ConfluentStressTestHelpers.QueuedMaxMessagesKbytes,
            QueuedMinMessages = ConfluentStressTestHelpers.QueuedMinMessages
        };

        using ConfluentKafka.IConsumer<string, byte[]> consumer = new ConfluentKafka.ConsumerBuilder<string, byte[]>(consumerConfig).Build();
        var producerConfig = new ConfluentKafka.ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = "stress-roundtrip-producer-confluent",
            // Match Dekaf's non-idempotent retry semantics so duplicate detection is exercised.
            EnableIdempotence = false,
            Acks = ConfluentKafka.Acks.All,
            Partitioner = ConfluentKafka.Partitioner.Murmur2,
            LingerMs = options.LingerMs,
            BatchSize = options.BatchSize,
            QueueBufferingMaxKbytes = ConfluentStressTestHelpers.QueueBufferingMaxKbytes,
            QueueBufferingMaxMessages = ConfluentStressTestHelpers.QueueBufferingMaxMessages,
            CompressionType = options.Compression switch
            {
                "lz4" => ConfluentKafka.CompressionType.Lz4,
                "snappy" => ConfluentKafka.CompressionType.Snappy,
                "zstd" => ConfluentKafka.CompressionType.Zstd,
                _ => ConfluentKafka.CompressionType.None
            }
        };

        using ConfluentKafka.IProducer<string, byte[]> producer = new ConfluentKafka.ProducerBuilder<string, byte[]>(producerConfig).Build();
        _ = await ConfluentStressTestHelpers.WarmUpProducerAndQueryStartOffsetAsync(
            producer,
            options,
            "Confluent round-trip producer",
            throughput,
            "warmup",
            new byte[options.MessageSizeBytes]).ConfigureAwait(false);
        long[] startOffsets = ConfluentStressTestHelpers.QueryEndOffsets(
            consumer,
            options.Topic,
            options.Partitions,
            TimeSpan.FromSeconds(30));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var gcStats = new GcStats();
        throughput.Start();
        await using StressTestHelpers.ThroughputSampler sampler = StressTestHelpers.StartSampler(throughput, cancellationToken);
        var produceTimer = Stopwatch.StartNew();

        using IDisposable watchdog = options.ProgressWatchdog.Track(throughput, Client, Name);
        using var produceTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        produceTimeout.CancelAfter(RoundTripScenarioHelpers.GetTimeout(options));

        // No per-message delivery handler: librdkafka would invoke the managed delegate for
        // every message, CPU the Dekaf side (error-only MeterListener) never pays — the same
        // skew the acks-all scenario avoids (see ConfluentStressTestHelpers). Lost messages
        // still fail the run via the consume-side completion tracker + CRC validation.
        Console.WriteLine(RoundTripScenarioHelpers.GetProduceDescription(options, "Confluent.Kafka"));
        // One reused envelope: librdkafka copies key/value during Produce, so neither
        // the envelope nor the factory's reused payload buffer needs a fresh allocation
        // per message (#2472).
        var envelope = new ConfluentKafka.Message<string, byte[]>();
        long estimatedLogBytes = 0L;
        int ordinal;
        for (ordinal = 0;
             !RoundTripScenarioHelpers.HasReachedProduceLimit(
                 options,
                 estimatedLogBytes,
                 produceTimer.Elapsed);
             ordinal++)
        {
            if (RoundTripScenarioHelpers.TryRecordProduceTimeout(
                    produceTimeout.IsCancellationRequested,
                    throughput,
                    client: "Confluent",
                    ordinal: ordinal,
                    cancellationToken: cancellationToken))
            {
                break;
            }

            RoundTripMessage message = factory.Create(ordinal % options.Partitions);
            estimatedLogBytes += RoundTripScenarioHelpers.EstimateLogBytes(message);
            envelope.Key = message.Key;
            envelope.Value = message.Value;
            try
            {
                ConfluentStressTestHelpers.ProduceWithBackpressure(
                    producer,
                    options.Topic,
                    envelope,
                    deliveryHandler: null,
                    produceTimeout.Token);
                throughput.RecordMessage(message.Value.Length);
            }
            catch (OperationCanceledException) when (produceTimeout.IsCancellationRequested)
            {
                _ = RoundTripScenarioHelpers.TryRecordProduceTimeout(
                    produceTimeout.IsCancellationRequested,
                    throughput,
                    client: "Confluent",
                    ordinal: ordinal,
                    cancellationToken: cancellationToken);
                break;
            }
            catch (Exception ex)
            {
                throughput.RecordError(ex, "Round-trip produce", ordinal);
            }

            if ((ordinal + 1) % 50_000 == 0)
            {
                RoundTripScenarioHelpers.LogProduceProgress(
                    options,
                    ordinal + 1,
                    produceTimer.Elapsed);
                await Task.Yield();
            }
        }

        RoundTripScenarioHelpers.LogProduceWindowEnd(options, ordinal, estimatedLogBytes, produceTimer.Elapsed);
        ConfluentStressTestHelpers.FlushWithTimeout(producer, throughput);
        produceTimer.Stop();
        await sampler.StopAsync().ConfigureAwait(false);

        long[] endOffsets = ConfluentStressTestHelpers.QueryEndOffsets(
            consumer,
            options.Topic,
            options.Partitions,
            TimeSpan.FromSeconds(30));
        long delivered = RoundTripScenarioHelpers.CountRecords(startOffsets, endOffsets);
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        var consumeTimer = Stopwatch.StartNew();
        bool timedOut = ConsumeAndValidate(
            consumer,
            options,
            startOffsets,
            endOffsets,
            validator,
            throughput,
            cancellationToken);
        consumeTimer.Stop();

        throughput.Stop();

        gcStats.Capture();
        RoundTripValidationSnapshot validation = validator.CreateSnapshot(timedOut);
        RoundTripScenarioHelpers.LogValidation(validation);

        return RoundTripScenarioHelpers.CreateResult(
            Name,
            Client,
            options,
            startedAt,
            throughput,
            gcStats,
            delivered,
            validation,
            RoundTripScenarioHelpers.CreatePhaseSnapshot(
                throughput.MessageCount,
                produceTimer.Elapsed,
                validation.ConsumedMessages,
                consumeTimer.Elapsed),
            producerDeliveryDiagnostics: null);
    }

    private static bool ConsumeAndValidate(
        ConfluentKafka.IConsumer<string, byte[]> consumer,
        StressTestOptions options,
        long[] startOffsets,
        long[] endOffsets,
        RoundTripValidator validator,
        ThroughputTracker throughput,
        CancellationToken cancellationToken)
    {
        var completion = new RoundTripCompletionTracker(startOffsets, endOffsets);
        if (completion.IsComplete)
        {
            return false;
        }

        consumer.Assign(Enumerable.Range(0, options.Partitions)
            .Select(partition => new ConfluentKafka.TopicPartitionOffset(
                options.Topic,
                partition,
                startOffsets[partition])));

        DateTime deadline = DateTime.UtcNow + RoundTripScenarioHelpers.GetTimeout(options);
        while (!completion.IsComplete && DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ConfluentKafka.ConsumeResult<string, byte[]> record = consumer.Consume(TimeSpan.FromMilliseconds(100));
                if (record is null)
                {
                    continue;
                }

                int partition = record.Partition.Value;
                long offset = record.Offset.Value;
                if (completion.Record(partition, offset))
                {
                    validator.Record(record.Message.Key, record.Message.Value, partition, offset);
                }
                else
                {
                    validator.RecordUnexpected();
                }
            }
            catch (ConfluentKafka.ConsumeException ex)
            {
                throughput.RecordError(ex, "Round-trip consume");
            }
        }

        return !completion.IsComplete;
    }
}

internal static class RoundTripScenarioHelpers
{
    // Upper-bound estimate of what one record costs in broker log-dir bytes beyond its
    // key and value: record framing varints, timestamp/offset deltas, batch header
    // amortization, index entries, and producer snapshots. Measured on the CI broker
    // (run 29536760536: 33.1M records with 128-byte payloads and ~40-byte keys filled
    // ~6.0 GB): ~12 bytes/record beyond key+value. 32 deliberately overestimates so the
    // real log stays under the budget.
    private const int EstimatedPerRecordLogOverheadBytes = 32;

    public static void ValidateOptions(StressTestOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RoundTripSteadySeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RoundTripSteadyMaxLogBytes, 1L);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MessageSizeBytes, RoundTripMessageCodec.MinimumPayloadSize);
    }

    public static long EstimateLogBytes(RoundTripMessage message)
    {
        return message.Key.Length + message.Value.Length + EstimatedPerRecordLogOverheadBytes;
    }

    // The round-trip topic disables retention so validation can consume every produced
    // byte, which means the broker log dir must hold the whole produce phase. The byte
    // budget bounds that: the phase ends at the configured duration or the budget,
    // whichever comes first, so a fast producer cannot fill the broker's tmpfs.
    public static bool HasReachedProduceLimit(
        StressTestOptions options,
        long estimatedLogBytes,
        TimeSpan elapsed)
    {
        return elapsed >= TimeSpan.FromSeconds(options.RoundTripSteadySeconds)
        || estimatedLogBytes >= options.RoundTripSteadyMaxLogBytes;
    }

    public static string GetProduceDescription(StressTestOptions options, string client)
    {
        return $"  Producing sequenced messages with {client} for up to {options.RoundTripSteadySeconds:N0}s " +
        $"(log budget {MarkdownReporter.FormatDiagnosticBytes(options.RoundTripSteadyMaxLogBytes)})...";
    }

    public static void LogProduceProgress(
        StressTestOptions options,
        long messagesProduced,
        TimeSpan elapsed)
    {
        Console.WriteLine(
            $"  Produced {messagesProduced:N0}; elapsed {elapsed.TotalSeconds:N1}s / " +
            $"{options.RoundTripSteadySeconds:N0}s");
    }

    public static void LogProduceWindowEnd(
        StressTestOptions options,
        long messagesProduced,
        long estimatedLogBytes,
        TimeSpan elapsed)
    {
        if (estimatedLogBytes >= options.RoundTripSteadyMaxLogBytes)
        {
            Console.WriteLine(
                $"  Log budget ({MarkdownReporter.FormatDiagnosticBytes(options.RoundTripSteadyMaxLogBytes)} estimated) " +
                $"ended the produce window after {elapsed.TotalSeconds:N1}s / {options.RoundTripSteadySeconds:N0}s " +
                $"at {messagesProduced:N0} messages.");
        }
    }

    public static TimeSpan GetTimeout(StressTestOptions options)
    {
        return TimeSpan.FromMinutes(Math.Max(5, options.DurationMinutes));
    }

    public static bool TryRecordProduceTimeout(
        bool timeoutExpired,
        ThroughputTracker throughput,
        string client,
        long ordinal,
        CancellationToken cancellationToken)
    {
        if (!timeoutExpired)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throughput.RecordError(
            new TimeoutException($"{client} round-trip produce phase exceeded its timeout."),
            "Round-trip produce",
            ordinal);
        return true;
    }

    public static async Task<long[]?> TryQueryEndOffsetsAsync(
        Func<CancellationToken, Task<long[]>> query,
        ThroughputTracker throughput,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var queryTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            return await query(queryTimeout.Token)
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            queryTimeout.Cancel();
            throughput.RecordError(
                new TimeoutException(
                    $"Round-trip end offset query did not complete within {timeout.TotalSeconds:N0} seconds.",
                    ex),
                "Round-trip end offset query");
            return null;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throughput.RecordError(ex, "Round-trip end offset query");
            return null;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throughput.RecordError(ex, "Round-trip end offset query");
            return null;
        }
    }

    public static long CountRecords(long[] startOffsets, long[] endOffsets)
    {
        if (startOffsets.Length != endOffsets.Length)
        {
            throw new ArgumentException("Start and end offset arrays must have the same length.");
        }

        long count = 0L;
        for (int partition = 0; partition < startOffsets.Length; partition++)
        {
            if (startOffsets[partition] < 0 || endOffsets[partition] < startOffsets[partition])
            {
                throw new ArgumentOutOfRangeException(
                    nameof(endOffsets),
                    "Every offset range must be non-negative and end at or after its start.");
            }

            count += endOffsets[partition] - startOffsets[partition];
        }

        return count;
    }

    public static void LogValidation(RoundTripValidationSnapshot validation)
    {
        Console.WriteLine(
            $"  Round-trip validation: expected={validation.ExpectedMessages:N0}, " +
            $"consumed={validation.ConsumedMessages:N0}, missing={validation.MissingMessages:N0}, " +
            $"duplicates={validation.DuplicateMessages:N0}, corrupt={validation.CorruptMessages:N0}, " +
            $"out-of-order={validation.OutOfOrderMessages:N0}, " +
            $"mispartitioned={validation.MispartitionedMessages:N0}, " +
            $"unexpected={validation.UnexpectedMessages:N0}, timed-out={validation.TimedOut}");
    }

    public static StressTestResult CreateResult(
        string scenario,
        string client,
        StressTestOptions options,
        DateTime startedAt,
        ThroughputTracker throughput,
        GcStats gcStats,
        long delivered,
        RoundTripValidationSnapshot validation,
        RoundTripPhaseSnapshot phases,
        ProducerDeliveryDiagnosticsSnapshot? producerDeliveryDiagnostics)
    {
        return new()
        {
            Scenario = scenario,
            Client = client,
            DurationMinutes = options.DurationMinutes,
            BrokerCount = options.BrokerCount,
            MessageSizeBytes = options.MessageSizeBytes,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTime.UtcNow,
            Throughput = throughput.GetSnapshot(),
            DeliveredMessages = delivered,
            Latency = null,
            GcStats = gcStats.ToSnapshot(),
            CpuTimeSeconds = throughput.CpuTimeSeconds,
            RoundTripValidation = validation,
            RoundTripPhases = phases,
            RoundTripSteadySeconds = options.RoundTripSteadySeconds,
            ProducerDeliveryDiagnostics = producerDeliveryDiagnostics
        };
    }

    public static RoundTripPhaseSnapshot CreatePhaseSnapshot(
        long producedMessages,
        TimeSpan produceElapsed,
        long consumedMessages,
        TimeSpan consumeElapsed)
    {
        return new()
        {
            ProducedMessages = producedMessages,
            ProduceElapsedSeconds = produceElapsed.TotalSeconds,
            ConsumedMessages = consumedMessages,
            ConsumeElapsedSeconds = consumeElapsed.TotalSeconds
        };
    }
}
