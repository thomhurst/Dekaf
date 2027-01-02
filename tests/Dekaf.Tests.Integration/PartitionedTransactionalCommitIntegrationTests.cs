using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedTransactionalCommitIntegrationTests(KafkaTestContainer kafka)
    : KafkaIntegrationTest(kafka)
{
    private const int RecordsPerPartition = 20;

    [Test]
    public async Task RunPartitionedAsync_TransactionalCommit_FailedRunLeavesNoDuplicateOutput(CancellationToken cancellationToken)
    {
        string input = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string output = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"partitioned-txn-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> inputProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken))
        {
            for (int offset = 0; offset < RecordsPerPartition; offset++)
            {
                for (int partition = 0; partition < 2; partition++)
                {
                    await inputProducer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = input,
                        Partition = partition,
                        Key = $"key-{offset % 3}",
                        Value = $"{partition}-{offset}"
                    }, cancellationToken);
                }
            }
        }

        // The first run fails part way: its open transaction aborts, so its output after the last
        // committed transaction is never visible and the second run produces it again, once.
        Exception? failingRun = await RunTransformAsync(input, output, groupId, failAt: "0-12", cancellationToken);
        await Assert.That(failingRun).IsTypeOf<InvalidOperationException>();

        Exception? completedRun = await RunTransformAsync(input, output, groupId, failAt: null, cancellationToken);
        await Assert.That(completedRun).IsNull();

        List<string> values = await ReadCommittedAsync(output, expected: 2 * RecordsPerPartition, cancellationToken);
        await Assert.That(values.Count).IsEqualTo(2 * RecordsPerPartition);
        await Assert.That(values.Distinct().Count()).IsEqualTo(2 * RecordsPerPartition);
    }

    [Test]
    public async Task RunPartitionedAsync_TransactionalDrainStopDuringPeriodicCommit_CommitsInFlightOutput(CancellationToken cancellationToken)
    {
        string input = await KafkaContainer.CreateTestTopicAsync();
        string output = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"partitioned-txn-drain-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> inputProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken))
        {
            await inputProducer.ProduceAsync(input, "key", "value", cancellationToken);
        }

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"{groupId}-txn")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(input);

        var control = new PartitionedProcessingControl();
        var outcomes = new List<PartitionedTransactionOutcome>();
        var produced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var stop = new CancellationTokenSource();
        Task run = consumer.RunPartitionedAsync(
            async (context, message, handlerCancellation) =>
            {
                await producer.ProduceAsync(output, message.Key, message.Value, handlerCancellation);
                produced.TrySetResult();

                // Stay in flight until shutdown asks the handler to finish.
                var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration = context.StopRequestedToken.Register(() => stopping.TrySetResult());
                await stopping.Task.WaitAsync(handlerCancellation);
            },
            new PartitionedProcessingOptions
            {
                Control = control,
                OnTransactionCompleted = outcomes.Add,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                CommitInterval = TimeSpan.FromMilliseconds(100),
                StopPolicy = PartitionStopPolicy.Drain,
                TransactionalProducer = PartitionedTransactionalProducer.Create(producer)
            },
            stop.Token).AsTask();

        await produced.Task.WaitAsync(timeout.Token);
        // Stop while the periodic commit waits for the in-flight handler.
        var runtime = (PartitionedConsumerRuntime<string, string>)control.Target!;
        while (!runtime.IsTransactionReadGateClosed)
        {
            await Task.Delay(1, timeout.Token);
        }

        await stop.CancelAsync();
        try
        {
            await run.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
        {
        }

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> committed = await consumer.GetCommittedOffsetsAsync([new TopicPartition(input, 0)], cancellationToken);
        await Assert.That(committed[new TopicPartition(input, 0)].Offset).IsEqualTo(1);
        List<string> values = await ReadCommittedAsync(output, expected: 1, cancellationToken);
        await Assert.That(values.Count).IsEqualTo(1);
        await Assert.That(values[0]).IsEqualTo("value");
        await Assert.That(outcomes).IsEquivalentTo([PartitionedTransactionOutcome.Committed], EqualityComparer<PartitionedTransactionOutcome>.Default);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TransactionalBatchWait_SeekDiscardsOrCommitFlushesPartialBatch(bool seek, CancellationToken cancellationToken)
    {
        string input = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"partitioned-txn-seek-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> writer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        await writer.ProduceAsync(input, "key", "partial", cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"{groupId}-txn")
            .WithAcks(Acks.All)
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(input);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var control = new PartitionedProcessingControl();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new TaskCompletionSource<long[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = new TaskCompletionSource<PartitionedTransactionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Key lookup happens after the transactional read, before the partial batch can run.
        var comparer = EqualityComparer<string>.Create(StringComparer.Ordinal.Equals, key =>
        {
            read.TrySetResult();
            return StringComparer.Ordinal.GetHashCode(key);
        });
        Task run = consumer.RunPartitionedBatchesAsync((_, batch, _) =>
        {
            handled.TrySetResult(batch.Select(static record => record.Offset).ToArray());
            return default;
        }, new PartitionedProcessingOptions
        {
            Control = control,
            Ordering = PartitionedProcessingOrder.Key,
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(2),
            CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
            TransactionalProducer = PartitionedTransactionalProducer.Create(producer),
            OnTransactionCompleted = outcome => transaction.TrySetResult(outcome),
            CommitInterval = seek ? TimeSpan.FromMinutes(5) : TimeSpan.FromMilliseconds(100),
            StopPolicy = PartitionStopPolicy.Drain
        }, comparer, stop.Token).AsTask();

        try
        {
            await read.Task.WaitAsync(timeout.Token);
            if (seek)
            {
                await control.SeekAsync(new TopicPartitionOffset(input, 0, 1), timeout.Token);
                await writer.ProduceAsync(input, "key", "first", timeout.Token);
                await writer.ProduceAsync(input, "key", "second", timeout.Token);
            }

            long[] expected = seek ? [1, 2] : [0];
            await Assert.That(await handled.Task.WaitAsync(timeout.Token)).IsEquivalentTo(expected, EqualityComparer<long>.Default);
            if (!seek)
            {
                // Handler entry precedes offset commit. Let the periodic commit finish before shutdown.
                await Assert.That(await transaction.Task.WaitAsync(timeout.Token)).IsEqualTo(PartitionedTransactionOutcome.Committed);
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(input, 0), timeout.Token)).IsEqualTo(seek ? 3L : 1L);
    }

    private async Task<Exception?> RunTransformAsync(
        string input,
        string output,
        string groupId,
        string? failAt,
        CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"{groupId}-txn")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(input);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        // A run that does not fail stops once the group committed every input record. The second
        // run resumes after the first run's commits, so counting its own records cannot tell.
        bool reachedEnd = false;
        Task stopAtEnd = failAt is null ? StopAtInputEndAsync() : Task.CompletedTask;
        try
        {
            await consumer.RunPartitionedAsync(
                async (_, message, handlerCancellation) =>
                {
                    if (message.Value == failAt)
                    {
                        throw new InvalidOperationException("handler failed");
                    }

                    await producer.ProduceAsync(output, message.Key, message.Value, handlerCancellation).ConfigureAwait(false);
                },
                new PartitionedProcessingOptions
                {
                    Ordering = PartitionedProcessingOrder.Key,
                    MaxConcurrentHandlersPerPartition = 3,
                    CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                    CommitInterval = TimeSpan.FromMilliseconds(100),
                    TransactionalProducer = PartitionedTransactionalProducer.Create(producer)
                },
                cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await stopAtEnd;
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Without a handler failure, only reaching the input end counts as completion, not the safety timeout.
        return failAt is null && !reachedEnd
            ? new TimeoutException("The run did not commit every input record in time.")
            : null;

        async Task StopAtInputEndAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cts.Token);
                // The bulk lookup asks the coordinator; the single-partition lookup returns the consumer's
                // cached offset, which does not see commits made through the transactional producer.
                IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> committed = await consumer.GetCommittedOffsetsAsync(
                    [new TopicPartition(input, 0), new TopicPartition(input, 1)], cts.Token);
                bool committedToEnd = committed.Count == 2 && committed.Values.All(offset => offset.Offset >= RecordsPerPartition);

                if (committedToEnd)
                {
                    reachedEnd = true;
                    await cts.CancelAsync();
                    return;
                }
            }
        }
    }

    private async Task<List<string>> ReadCommittedAsync(string topic, int expected, CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-txn-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var values = new List<string>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        // Read past the expected count for a moment, so a duplicate would be seen.
        while (values.Count <= expected
            && await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(values.Count < expected ? 10 : 2), cts.Token) is { } record)
        {
            values.Add(record.Value);
        }

        return values;
    }
}
