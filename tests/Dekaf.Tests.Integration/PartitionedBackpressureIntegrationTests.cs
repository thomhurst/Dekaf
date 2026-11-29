using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedBackpressureIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AwaitCapacity_HandlerCommitsReachBrokerWhileFullOrDraining(bool shutdown)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var partition = new TopicPartition(topic, 0);
        string groupId = $"backpressure-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        for (int offset = 0; offset < 3; offset++)
        {
            await producer.ProduceAsync(topic, "key", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        TaskCompletionSource allowCommit = NewSignal();
        TaskCompletionSource firstCommitted = NewSignal();
        TaskCompletionSource releaseFirst = NewSignal();
        TaskCompletionSource allCommitted = NewSignal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = new CancellationTokenSource();
        using var commitQueued = new ManualResetEventSlim();
        TaskCompletionSource thirdRecordRead = NewSignal();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1)
            .WithValueDeserializer(new ThirdRecordDeserializer(thirdRecordRead, shutdown ? () =>
            {
                // Force shutdown after the rejected record is decoded and before routing
                // can service the handler commit with the canceled input token.
                stop.Cancel();
                allowCommit.TrySetResult();
                commitQueued.Wait(timeout.Token);
            }
        : null))
            .BuildAsync();
        await using Admin.IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        consumer.Subscribe(topic);

        Task running = consumer.RunPartitionedAsync(async (context, token) =>
        {
            await foreach (ConsumeResult<string, string> record in context.Messages.WithCancellation(token))
            {
                if (record.Offset == 0)
                {
                    await allowCommit.Task.WaitAsync(token);
                }

                context.MarkProcessed(record);
                ValueTask committing = context.CommitProcessedAsync(token);
                commitQueued.Set();
                await committing;
                if (record.Offset == 0)
                {
                    firstCommitted.TrySetResult();
                    if (!shutdown)
                    {
                        await releaseFirst.Task.WaitAsync(token);
                    }
                }

                if (record.Offset == 2)
                {
                    allCommitted.TrySetResult();
                }
            }
        }, new PartitionedProcessingOptions
        {
            BackpressureMode = PartitionBackpressureMode.AwaitCapacity,
            MaxBufferedRecordsPerPartition = 1,
            CommitPolicy = PartitionCommitPolicy.UserManaged,
            StopPolicy = PartitionStopPolicy.Drain,
            StopTimeout = TimeSpan.FromSeconds(10)
        }, stop.Token).AsTask();

        try
        {
            await thirdRecordRead.Task.WaitAsync(timeout.Token);
            allowCommit.TrySetResult();

            if (shutdown)
            {
                await Assert.That(async () => await running.WaitAsync(timeout.Token))
                    .Throws<OperationCanceledException>();
                IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(groupId, timeout.Token);
                // Offset 2 was fetched but never appended to the full lane.
                await Assert.That(offsets[partition]).IsEqualTo(2);
            }
            else
            {
                await firstCommitted.Task.WaitAsync(timeout.Token);
                IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(groupId, timeout.Token);
                await Assert.That(offsets[partition]).IsEqualTo(1);
                await Assert.That(allCommitted.Task.IsCompleted).IsFalse();
                releaseFirst.TrySetResult();
                await allCommitted.Task.WaitAsync(timeout.Token);
                offsets = await admin.ListConsumerGroupOffsetsAsync(groupId, timeout.Token);
                await Assert.That(offsets[partition]).IsEqualTo(3);
            }
        }
        finally
        {
            allowCommit.TrySetResult();
            releaseFirst.TrySetResult();
            await stop.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                await Assert.That(running.IsCanceled).IsTrue();
            }
        }
    }

    [Test]
    [Arguments(PartitionBackpressureMode.PauseResume, PartitionedProcessingOrder.Partition)]
    [Arguments(PartitionBackpressureMode.AwaitCapacity, PartitionedProcessingOrder.Key)]
    public async Task ConsumerWideLimits_BoundHandlersAndCommitEveryPartition(
        PartitionBackpressureMode mode,
        PartitionedProcessingOrder ordering)
    {
        const int PartitionCount = 6;
        const int RecordsPerPartition = 50;
        const int HandlerLimit = 2;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        string groupId = $"consumer-wide-limits-{Guid.NewGuid():N}";
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync())
        {
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                for (int offset = 0; offset < RecordsPerPartition; offset++)
                {
                    await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Partition = partition,
                        Key = $"key-{offset % 5}",
                        Value = offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    });
                }
            }
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var stop = new CancellationTokenSource();
        TaskCompletionSource allProcessed = NewSignal();
        int active = 0;
        int maxActive = 0;
        int processed = 0;
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync();
        await using Admin.IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        consumer.Subscribe(topic);

        Task running = consumer.RunPartitionedAsync(async (_, _, token) =>
        {
            int now = Interlocked.Increment(ref active);
            int observed = Volatile.Read(ref maxActive);
            while (now > observed && Interlocked.CompareExchange(ref maxActive, now, observed) != observed)
            {
                observed = Volatile.Read(ref maxActive);
            }

            await Task.Yield();
            Interlocked.Decrement(ref active);
            if (Interlocked.Increment(ref processed) == PartitionCount * RecordsPerPartition)
            {
                allProcessed.TrySetResult();
            }
        }, new PartitionedProcessingOptions
        {
            Ordering = ordering,
            BackpressureMode = mode,
            MaxConcurrentHandlersPerPartition = 4,
            MaxConcurrentHandlers = HandlerLimit,
            MaxBufferedRecords = 8,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
        }, stop.Token).AsTask();

        try
        {
            await allProcessed.Task.WaitAsync(timeout.Token);
            await Assert.That(Volatile.Read(ref maxActive)).IsLessThanOrEqualTo(HandlerLimit);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await running.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        // Shutdown commits every partition's completed offset, so no paused partition was left behind.
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(groupId, timeout.Token);
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            await Assert.That(offsets[new TopicPartition(topic, partition)]).IsEqualTo(RecordsPerPartition);
        }
    }

    private static TaskCompletionSource NewSignal()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ThirdRecordDeserializer(TaskCompletionSource thirdRecordRead, Action? beforeReturn) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            if (data.Span.SequenceEqual("2"u8))
            {
                thirdRecordRead.TrySetResult();
                beforeReturn?.Invoke();
            }

            return Serializers.String.Deserialize(data, context);
        }
    }
}
