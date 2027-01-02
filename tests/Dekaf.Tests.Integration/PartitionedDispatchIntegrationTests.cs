using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedDispatchIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeyChurn_PreservesConcurrencyOrderAndFinalCommit(bool batches)
    {
        const int Count = 128;
        const int Keys = 7;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int index = 0; index < Count; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, int>
            {
                Topic = topic,
                Partition = 0,
                Key = index % Keys,
                Value = index
            });
        }

        await using IKafkaConsumer<int, int> consumer = await Kafka.CreateConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-churn-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        TaskCompletionSource firstStarted = NewSignal();
        TaskCompletionSource otherKeyProcessed = NewSignal();
        TaskCompletionSource releaseFirst = NewSignal();
        TaskCompletionSource allProcessed = NewSignal();
        int[] seen = new int[Count];
        long[] lastByKey = new long[Keys];
        Array.Fill(lastByKey, -1);
        int handled = 0;

        async ValueTask HandleRecord(ConsumeResult<int, int> record, CancellationToken token)
        {
            if (record.Offset == 0)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
            }

            await Assert.That(record.Value).IsEqualTo(checked((int)record.Offset));
            await Assert.That(Interlocked.Exchange(ref seen[record.Value], 1)).IsEqualTo(0);
            long previous = Interlocked.Exchange(ref lastByKey[record.Key], record.Offset);
            await Assert.That(record.Offset).IsGreaterThan(previous);
            if (record.Key != 0)
            {
                otherKeyProcessed.TrySetResult();
            }

            if (Interlocked.Increment(ref handled) == Count)
            {
                allProcessed.TrySetResult();
            }
        }

        var options = new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 3,
            MaxBufferedRecordsPerPartition = 8,
            MaxHandlerBatchSize = 4,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            StopPolicy = PartitionStopPolicy.Drain
        };
        Task run = batches
            ? consumer.RunPartitionedBatchesAsync(async (_, records, token) =>
            {
                int key = records[0].Key;
                for (int index = 0; index < records.Count; index++)
                {
                    await Assert.That(records[index].Key).IsEqualTo(key);
                    await HandleRecord(records[index], token);
                }
            }, options, stop.Token).AsTask()
            : consumer.RunPartitionedAsync((_, record, token) => HandleRecord(record, token), options, stop.Token).AsTask();

        try
        {
            await firstStarted.Task.WaitAsync(deadline.Token);
            await otherKeyProcessed.Task.WaitAsync(deadline.Token);
            await Assert.That(Volatile.Read(ref seen[0])).IsEqualTo(0);
            releaseFirst.TrySetResult();
            await Task.WhenAny(allProcessed.Task, run).WaitAsync(deadline.Token);
            if (run.IsCompleted)
            {
                await run;
            }

            await allProcessed.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await stop.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        await Assert.That(handled).IsEqualTo(Count);
        await Assert.That(seen).IsEquivalentTo(Enumerable.Repeat(1, Count), EqualityComparer<int>.Default);
        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), deadline.Token))
            .IsEqualTo(Count);
    }

    [Test]
    [Arguments(PartitionedProcessingOrder.Key)]
    [Arguments(PartitionedProcessingOrder.Partition)]
    public async Task BatchWait_FillsBatchAndCommits(PartitionedProcessingOrder order)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int index = 0; index < 10; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, int> { Topic = topic, Key = 1, Value = index });
        }

        await using IKafkaConsumer<int, int> consumer = await Kafka.CreateConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"batch-wait-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync();
        consumer.Subscribe(topic);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var first = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = consumer.RunPartitionedBatchesAsync((_, batch, _) =>
        {
            first.TrySetResult(batch.Select(static record => record.Value).ToArray());
            return default;
        }, new PartitionedProcessingOptions
        {
            Ordering = order,
            MaxHandlerBatchSize = 10,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(2),
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            StopPolicy = PartitionStopPolicy.Drain
        }, stop.Token).AsTask();

        try
        {
            await Task.WhenAny(first.Task, run).WaitAsync(deadline.Token);
            if (run.IsCompleted)
            {
                await run;
            }

            await Assert.That(await first.Task.WaitAsync(deadline.Token)).IsEquivalentTo(Enumerable.Range(0, 10), EqualityComparer<int>.Default);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), deadline.Token))
            .IsEqualTo(10L);
    }

    [Test]
    [Arguments(PartitionedProcessingOrder.Key)]
    [Arguments(PartitionedProcessingOrder.Partition)]
    public async Task MarkedBatchRecords_AreNotDeliveredToNextOwner(PartitionedProcessingOrder order)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"batch-mark-{Guid.NewGuid():N}";
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int index = 0; index < 10; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, int> { Topic = topic, Key = 1, Value = index });
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var options = new PartitionedProcessingOptions
        {
            Ordering = order,
            MaxHandlerBatchSize = 10,
            MaxHandlerBatchWait = TimeSpan.FromSeconds(5),
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            StopPolicy = PartitionStopPolicy.Drain
        };
        TaskCompletionSource parked = NewSignal();
        await RunUntilAsync(async (context, batch, _) =>
        {
            for (int index = 0; index < 5; index++)
            {
                context.MarkProcessed(batch[index]);
            }

            parked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.StopRequestedToken);
        }, parked.Task);

        var redelivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunUntilAsync((_, batch, _) =>
        {
            redelivered.TrySetResult(batch[0].Offset);
            return default;
        }, redelivered.Task);
        await Assert.That(await redelivered.Task).IsEqualTo(5L);

        async Task RunUntilAsync(PartitionBatchProcessor<int, int> handler, Task reached)
        {
            await using IKafkaConsumer<int, int> consumer = await Kafka.CreateConsumer<int, int>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .BuildAsync();
            consumer.Subscribe(topic);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            Task run = consumer.RunPartitionedBatchesAsync(handler, options, stop.Token).AsTask();
            try
            {
                await Task.WhenAny(reached, run).WaitAsync(deadline.Token);
                if (run.IsCompleted)
                {
                    await run;
                }
            }
            finally
            {
                await stop.CancelAsync();
                try
                {
                    await run.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
            }
        }
    }

    [Test]
    public async Task BatchWait_IgnoreReplaysSparseKeyWithoutRepeatingFailedBatch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int index = 0; index < 4; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, int>
            {
                Topic = topic,
                Partition = 0,
                Key = index is 1 or 2 ? 1 : 0,
                Value = index
            });
        }

        await using IKafkaConsumer<int, int> consumer = await Kafka.CreateConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-ignore-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync();
        consumer.Subscribe(topic);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        TaskCompletionSource last = NewSignal();
        var seen = new List<long>();
        Task run = consumer.RunPartitionedBatchesAsync((_, batch, _) =>
        {
            seen.AddRange(batch.Select(static record => record.Offset));
            if (seen.Count == 2)
            {
                throw new InvalidOperationException("ignored failure");
            }

            last.TrySetResult();
            return default;
        }, new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 1,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(2),
            MaxHandlerBatchSize = 2,
            MaxBufferedRecordsPerPartition = 8,
            ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            StopPolicy = PartitionStopPolicy.Drain
        }, stop.Token).AsTask();

        try
        {
            await Task.WhenAny(last.Task, run).WaitAsync(deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        await Assert.That(seen.ToArray()).IsEquivalentTo(new long[] { 1, 2, 0, 3 }, EqualityComparer<long>.Default);
        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), deadline.Token))
            .IsEqualTo(4);
    }

    [Test]
    public async Task Ignore_ReplaysBusyKeyWithoutRepeatingCompletedKey()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int index = 0; index < 4; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, int>
            {
                Topic = topic,
                Partition = 0,
                Key = index == 2 ? 1 : 0,
                Value = index
            });
        }

        await using IKafkaConsumer<int, int> consumer = await Kafka.CreateConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-ignore-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync();
        consumer.Subscribe(topic);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        TaskCompletionSource otherKey = NewSignal();
        TaskCompletionSource last = NewSignal();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<long>();
        Task run = consumer.RunPartitionedAsync(async (_, record, token) =>
        {
            seen.Enqueue(record.Offset);
            switch (record.Offset)
            {
                case 0:
                    await otherKey.Task.WaitAsync(token);
                    throw new InvalidOperationException("ignored failure");
                case 2:
                    otherKey.TrySetResult();
                    break;
                case 3:
                    last.TrySetResult();
                    break;
            }
        }, new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 2,
            MaxBufferedRecordsPerPartition = 8,
            ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            StopPolicy = PartitionStopPolicy.Drain
        }, stop.Token).AsTask();

        try
        {
            await Task.WhenAny(last.Task, run).WaitAsync(deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        await Assert.That(seen.ToArray()).IsEquivalentTo(new long[] { 0, 2, 1, 3 }, EqualityComparer<long>.Default);
        await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), deadline.Token))
            .IsEqualTo(4);
    }

    private static TaskCompletionSource NewSignal()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
