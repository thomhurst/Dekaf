using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedProcessingIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task RunPartitionedAsync_MultiPartition_ProcessesOrderedLanesConcurrentlyAndCommits()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"partitioned-runtime-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int offset = 0; offset < 3; offset++)
        {
            for (int partition = 0; partition < 2; partition++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = $"key-{partition}-{offset}",
                    Value = $"value-{partition}-{offset}"
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var processed = new ConcurrentDictionary<int, List<long>>();
        TaskCompletionSource firstPartitionStarted = NewCompletionSource();
        TaskCompletionSource releaseFirstPartition = NewCompletionSource();
        TaskCompletionSource secondPartitionProcessedWhileFirstBlocked = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    if (message.Partition == 0 && message.Offset == 0)
                    {
                        firstPartitionStarted.SetResult();
                        await releaseFirstPartition.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    List<long> offsets = processed.GetOrAdd(message.Partition, static _ => []);
                    lock (offsets)
                    {
                        offsets.Add(message.Offset);
                    }

                    context.MarkProcessed(message);

                    if (message.Partition == 1 && !releaseFirstPartition.Task.IsCompleted)
                    {
                        secondPartitionProcessedWhileFirstBlocked.TrySetResult();
                    }

                    if (processed.Values.Sum(static values =>
                        {
                            lock (values)
                            {
                                return values.Count;
                            }
                        }) >= 6)
                    {
                        await cts.CancelAsync().ConfigureAwait(false);
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                MaxBufferedRecordsPerPartition = 4,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopPolicy = PartitionStopPolicy.Drain
            },
            cts.Token).AsTask();

        await firstPartitionStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await secondPartitionProcessedWhileFirstBlocked.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        releaseFirstPartition.SetResult();

        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        await Assert.That(Snapshot(processed, 0)).IsEquivalentTo([0L, 1L, 2L], EqualityComparer<long>.Default);
        await Assert.That(Snapshot(processed, 1)).IsEquivalentTo([0L, 1L, 2L], EqualityComparer<long>.Default);

        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), CancellationToken.None))
            .IsEqualTo(3);
        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 1), CancellationToken.None))
            .IsEqualTo(3);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreRedeliversRecordsQueuedBehindTheFailedRecord()
    {
        const int RecordCount = 20;
        const long FailingOffset = 2;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"partitioned-ignore-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            for (int offset = 0; offset < RecordCount; offset++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = $"key-{offset}",
                    Value = $"value-{offset}"
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        int attempts = 0;
        var processed = new ConcurrentQueue<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                bool firstAttempt = Interlocked.Increment(ref attempts) == 1;
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    // The fetch delivers every record at once, so the failure leaves the
                    // records after it queued in the lane.
                    if (firstAttempt && message.Offset == FailingOffset)
                    {
                        throw new InvalidOperationException("ignored failure");
                    }

                    processed.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                    if (message.Offset == RecordCount - 1)
                    {
                        await cts.CancelAsync().ConfigureAwait(false);
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromMilliseconds(10),
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        long[] expected = Enumerable.Range(0, RecordCount)
            .Where(static offset => offset != FailingOffset)
            .Select(static offset => (long)offset)
            .ToArray();
        await Assert.That(processed.ToArray()).IsEquivalentTo(expected, EqualityComparer<long>.Default);
        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), CancellationToken.None))
            .IsEqualTo(RecordCount);
    }

    [Test]
    public async Task RunPartitionedAsync_ConsumerWithoutGroup_StopsOnCancellationWithoutCommitting()
    {
        const int RecordCount = 3;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            for (int offset = 0; offset < RecordCount; offset++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = $"key-{offset}",
                    Value = $"value-{offset}"
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var processed = new ConcurrentQueue<long>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    processed.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                    if (processed.Count >= RecordCount)
                    {
                        await cts.CancelAsync().ConfigureAwait(false);
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(10)
            },
            cts.Token).AsTask();

        // Without a group there is nothing to commit to: the run ends on cancellation
        // instead of failing in a periodic or stop commit.
        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        await Assert.That(processed.ToArray()).IsEquivalentTo([0L, 1L, 2L], EqualityComparer<long>.Default);
    }

    private static TaskCompletionSource NewCompletionSource()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static long[] Snapshot(
        ConcurrentDictionary<int, List<long>> processed,
        int partition)
    {
        if (!processed.TryGetValue(partition, out List<long>? offsets))
        {
            return [];
        }

        lock (offsets)
        {
            return offsets.ToArray();
        }
    }
}
