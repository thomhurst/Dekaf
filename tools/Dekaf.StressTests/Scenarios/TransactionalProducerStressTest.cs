using System.Runtime.ExceptionServices;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;

namespace Dekaf.StressTests.Scenarios;

internal sealed class TransactionalProducerStressTest : IStressTestScenario
{
    internal const int RecordsPerTransaction = 100;
    internal const int AbortEveryTransactions = 4;

    // Upper bound on the broker log bytes of one record beyond its key and value. Measured on
    // the CI brokers (run 48872311091, 1000-byte values, ~47-byte keys): ~1,070 bytes/record for
    // Dekaf and ~1,130 for Confluent, whose smaller transactional batches amortize less batch
    // framing. 96 deliberately overestimates both so the real log stays under the budget.
    private const int EstimatedPerRecordLogOverheadBytes = 96;

    // Upper bound on one transaction marker: a control batch (61-byte header plus one small
    // control record) and its index entries, written to every partition the transaction touched.
    private const int EstimatedControlMarkerLogBytes = 128;

    // Widest key ordinal: long.MaxValue has 19 digits.
    private const int MaxKeyOrdinalDigits = 19;

    public string Name => "producer-transactional";
    public string Client => "Dekaf";

    public async Task<StressTestResult> RunAsync(StressTestOptions options, CancellationToken cancellationToken)
    {
        string messageValue = new string('x', options.MessageSizeBytes);
        string runId = $"tx-{Guid.NewGuid():N}";
        var throughput = new ThroughputTracker();
        DateTime startedAt = DateTime.UtcNow;

        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(options.BootstrapServers)
            .WithClientId("stress-producer-transactional-dekaf")
            .WithTransactionalId($"stress-{runId}")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(options.LingerMs))
            .WithBatchSize(options.BatchSize)
            .WithBufferMemory(StressTestHelpers.ProducerBufferMemoryBytes);

        _ = options.Compression switch
        {
            "lz4" => builder.UseLz4Compression(),
            "snappy" => builder.UseSnappyCompression(),
            "zstd" => builder.UseZstdCompression(),
            _ => builder
        };

        StressTestHelpers.ConfigureProducerDeliveryDiagnostics(builder, options);
        IKafkaProducer<string, string> producer = await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
        await producer.InitTransactionsAsync(cancellationToken).ConfigureAwait(false);
        await WarmUpAsync(producer, options.Topic, cancellationToken).ConfigureAwait(false);
        StressTestHelpers.ResetProducerDeliveryDiagnostics(producer);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var gcStats = new GcStats();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runCts.CancelAfter(TimeSpan.FromMinutes(options.DurationMinutes));

        Console.WriteLine(
            $"  Running Dekaf transactional EOS stress test for {options.DurationMinutes} minutes " +
            $"(log budget {MarkdownReporter.FormatDiagnosticBytes(options.RetentionFreeMaxLogBytes)})...");
        Console.WriteLine($"  Pattern: {AbortEveryTransactions - 1} committed transaction(s), then 1 aborted; " +
            $"{RecordsPerTransaction:N0} records each");
        Console.WriteLine($"  Run id: {runId}");
        StressTestHelpers.LogResourceUsage("Initial");

        throughput.Start();
        var progress = new PeriodicProgressReporter(throughput);
        Task samplerTask = StressTestHelpers.RunSamplerAsync(throughput, runCts.Token);
        Task resourceMonitorTask = StressTestHelpers.RunResourceMonitorAsync(runCts.Token);
        long committedMessages = 0L;
        long abortedMessages = 0L;
        long failedCommitMessages = 0L;
        long transactionIndex = 0L;
        long transactionLogBytes = EstimateTransactionLogBytes(runId, options.MessageSizeBytes, options.Partitions);
        var pendingDeliveries = new ValueTask<RecordMetadata>[RecordsPerTransaction];

        while (!runCts.IsCancellationRequested
               && !HasReachedLogBudget(options, transactionIndex, transactionLogBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool shouldCommit = transactionIndex % AbortEveryTransactions != AbortEveryTransactions - 1;
            int transactionAccepted = 0;
            await using ITransaction<string, string> transaction = producer.BeginTransaction();

            try
            {
                // Enqueue the whole transaction before awaiting any delivery, as a high-throughput
                // transactional producer does. Awaiting one record at a time would make each record
                // wait out linger.ms on its own and measure that wait instead of transactions (#5039).
                Exception? produceFailure = null;
                try
                {
                    for (; transactionAccepted < RecordsPerTransaction; transactionAccepted++)
                    {
                        long ordinal = shouldCommit
                            ? committedMessages + transactionAccepted
                            : abortedMessages + transactionAccepted;
                        string key = shouldCommit
                            ? TransactionalSequenceOracle.CommittedKey(runId, ordinal)
                            : TransactionalSequenceOracle.AbortedKey(runId, ordinal);

                        // Componentwise overload: no per-message ProducerMessage allocation (#2471).
                        pendingDeliveries[transactionAccepted] =
                            transaction.ProduceAsync(options.Topic, key, messageValue, cancellationToken);
                    }
                }
                catch (Exception exception)
                {
                    produceFailure = exception;
                }

                Exception? deliveryFailure = await ObserveDeliveriesAsync(
                    pendingDeliveries,
                    transactionAccepted,
                    throughput,
                    options.MessageSizeBytes).ConfigureAwait(false);
                if ((produceFailure ?? deliveryFailure) is { } failure)
                {
                    ExceptionDispatchInfo.Throw(failure);
                }

                if (shouldCommit)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    committedMessages += transactionAccepted;
                }
                else
                {
                    await transaction.AbortAsync(cancellationToken).ConfigureAwait(false);
                    abortedMessages += transactionAccepted;
                }

                transactionIndex++;
                progress.RecordMessage();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throughput.RecordError(exception, "Transactional produce loop", throughput.MessageCount);
                try
                {
                    await transaction.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                    if (shouldCommit)
                    {
                        failedCommitMessages += transactionAccepted;
                    }
                    else
                    {
                        abortedMessages += transactionAccepted;
                    }
                }
                catch (Exception abortException)
                {
                    throughput.RecordError(abortException, "Abort failed transaction", throughput.MessageCount);
                }

                break;
            }
        }

        runCts.Cancel();
        throughput.Stop();
        bool endedByLogBudget = LogBudgetEnd(options, transactionIndex, transactionLogBytes, throughput.Elapsed);
        gcStats.Capture();
        try
        {
            await samplerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        try
        {
            await resourceMonitorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        Console.WriteLine(
            $"  Workload complete: accepted={throughput.MessageCount:N0}, committed={committedMessages:N0}, " +
            $"aborted={abortedMessages + failedCommitMessages:N0}, " +
            $"failedCommitAborts={failedCommitMessages:N0}, transactions={transactionIndex:N0}");
        StressTestHelpers.LogResourceUsage("Final");

        bool sentinelsCommitted = await CommitPartitionSentinelsAsync(
            producer,
            options,
            runId,
            throughput,
            cancellationToken).ConfigureAwait(false);
        ProducerDeliveryDiagnosticsSnapshot? producerDiagnostics = StressTestHelpers.CaptureProducerDeliveryDiagnostics(producer, options);
        await DisposeProducerAsync(producer, throughput).ConfigureAwait(false);

        TransactionVerificationSnapshot verification = await VerifyReadCommittedAsync(
            options,
            runId,
            throughput.MessageCount,
            committedMessages,
            abortedMessages,
            failedCommitMessages,
            sentinelsCommitted,
            cancellationToken).ConfigureAwait(false);

        Console.WriteLine(
            $"  Transaction verification: accepted={verification.AcceptedMessages:N0}, " +
            $"committed={verification.CommittedMessages:N0}, aborted={verification.AbortedMessages:N0}, " +
            $"delivered={verification.DeliveredMessages:N0}, duplicates={verification.DuplicateMessages:N0}, " +
            $"shortfall={verification.ShortfallMessages:N0}, leakedAborted={verification.LeakedAbortedMessages:N0}, " +
            $"unexpected={verification.UnexpectedMessages:N0}, " +
            $"missingSentinels={verification.MissingSentinelPartitions:N0}, " +
            $"sentinelCommitFailed={verification.SentinelCommitFailed}");

        return new StressTestResult
        {
            Scenario = Name,
            Client = Client,
            DurationMinutes = options.DurationMinutes,
            BrokerCount = options.BrokerCount,
            MessageSizeBytes = options.MessageSizeBytes,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTime.UtcNow,
            Throughput = throughput.GetSnapshot(),
            DeliveredMessages = verification.DeliveredMessages,
            GcStats = gcStats.ToSnapshot(),
            CpuTimeSeconds = throughput.CpuTimeSeconds,
            ProducerDeliveryDiagnostics = producerDiagnostics,
            TransactionVerification = verification,
            EndedByLogBudget = endedByLogBudget
        };
    }

    /// <summary>
    /// Estimates the broker log bytes one transaction adds to the retention-free topic. Every
    /// record lands in the log whether its transaction commits or aborts, and each transaction
    /// ends with a marker on every partition it touched.
    /// </summary>
    internal static long EstimateTransactionLogBytes(string runId, int messageSizeBytes, int partitions)
    {
        // CommittedKey and AbortedKey: "{runId}:c:{ordinal}" and "{runId}:a:{ordinal}".
        long recordLogBytes = runId.Length + 3 + MaxKeyOrdinalDigits + messageSizeBytes + EstimatedPerRecordLogOverheadBytes;
        int partitionsTouched = Math.Min(partitions, RecordsPerTransaction);
        return (RecordsPerTransaction * recordLogBytes) + (partitionsTouched * (long)EstimatedControlMarkerLogBytes);
    }

    /// <summary>
    /// The transactional topic disables retention so verification can read every record from
    /// earliest, which means the broker log dir must hold the whole workload. The workload ends
    /// at the configured duration or at this budget, whichever comes first, so a fast producer
    /// cannot fill the broker's tmpfs and halt the broker.
    /// </summary>
    internal static bool HasReachedLogBudget(StressTestOptions options, long completedTransactions, long transactionLogBytes)
    {
        return completedTransactions * transactionLogBytes >= options.RetentionFreeMaxLogBytes;
    }

    /// <returns><see langword="true"/> when the log budget, not the duration, ended the workload.</returns>
    internal static bool LogBudgetEnd(
        StressTestOptions options,
        long completedTransactions,
        long transactionLogBytes,
        TimeSpan elapsed)
    {
        if (HasReachedLogBudget(options, completedTransactions, transactionLogBytes))
        {
            Console.WriteLine(
                $"  Log budget ({MarkdownReporter.FormatDiagnosticBytes(options.RetentionFreeMaxLogBytes)} estimated) " +
                $"ended the workload after {elapsed.TotalSeconds:N1}s / {options.DurationMinutes * 60:N0}s " +
                $"at {completedTransactions:N0} transactions.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// Awaits each of the first <paramref name="count"/> enqueued deliveries once, counting every
    /// acknowledged record, so none is left unobserved when another one fails.
    /// </summary>
    /// <returns>The first delivery failure, or <see langword="null"/> when every record was acknowledged.</returns>
    internal static async Task<Exception?> ObserveDeliveriesAsync<TResult>(
        ValueTask<TResult>[] pendingDeliveries,
        int count,
        ThroughputTracker throughput,
        int messageSizeBytes)
    {
        Exception? firstFailure = null;
        for (int index = 0; index < count; index++)
        {
            ValueTask<TResult> delivery = pendingDeliveries[index];
            pendingDeliveries[index] = default;
            try
            {
                await delivery.ConfigureAwait(false);
                throughput.RecordMessage(messageSizeBytes);
            }
            catch (Exception exception)
            {
                firstFailure ??= exception;
            }
        }

        return firstFailure;
    }

    private static async Task WarmUpAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        CancellationToken cancellationToken)
    {
        Console.WriteLine("  Warming up Dekaf transactional producer...");
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(topic, "transactional-warmup", "warmup", cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> CommitPartitionSentinelsAsync(
        IKafkaProducer<string, string> producer,
        StressTestOptions options,
        string runId,
        ThroughputTracker throughput,
        CancellationToken cancellationToken)
    {
        try
        {
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            for (int partition = 0; partition < options.Partitions; partition++)
            {
                await transaction.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = options.Topic,
                    Key = TransactionalSequenceOracle.SentinelKey(runId, partition),
                    Value = "sentinel",
                    Partition = partition
                }, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throughput.RecordError(exception, "Commit partition sentinels", throughput.MessageCount);
            return false;
        }
    }

    private static async Task DisposeProducerAsync(
        IKafkaProducer<string, string> producer,
        ThroughputTracker throughput)
    {
        try
        {
            await producer.DisposeAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throughput.RecordError(exception, "Dispose transactional producer", throughput.MessageCount);
        }
    }

    private static async Task<TransactionVerificationSnapshot> VerifyReadCommittedAsync(
        StressTestOptions options,
        string runId,
        long acceptedMessages,
        long committedMessages,
        long abortedMessages,
        long failedCommitMessages,
        bool sentinelsCommitted,
        CancellationToken cancellationToken)
    {
        var oracle = new TransactionalSequenceOracle(
            runId,
            committedMessages,
            abortedMessages,
            options.Partitions,
            failedCommitMessages);
        if (!sentinelsCommitted)
        {
            return oracle.CreateSnapshot(acceptedMessages, sentinelCommitFailed: true);
        }

        var verificationProgress = new ThroughputTracker();
        verificationProgress.Start();
        using IDisposable verificationWatchdog = options.ProgressWatchdog.Track(
            verificationProgress,
            client: "Dekaf",
            scenario: "producer-transactional-read-committed-verification");

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(options.BootstrapServers)
            .WithClientId("stress-transaction-verifier")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .BuildAsync(cancellationToken).ConfigureAwait(false);

        TopicPartition[] partitions = Enumerable.Range(0, options.Partitions)
            .Select(partition => new TopicPartition(options.Topic, partition))
            .ToArray();
        consumer.Assign(partitions);

        int verificationMinutes = Math.Clamp(options.DurationMinutes, 2, 30);
        using var verificationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        verificationCts.CancelAfter(TimeSpan.FromMinutes(verificationMinutes));

        try
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(verificationCts.Token).ConfigureAwait(false))
            {
                verificationProgress.RecordMessage(0);
                oracle.Observe(record.Key);
                if (oracle.AllSentinelsSeen)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine(
                $"  Warning: read_committed verification timed out after {verificationMinutes:N0} minute(s).");
        }
        finally
        {
            verificationProgress.Stop();
        }

        return oracle.CreateSnapshot(acceptedMessages);
    }
}
