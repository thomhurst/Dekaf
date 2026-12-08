using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// The heartbeat delivers rebalance callbacks on a background task, so a callback runs while the
/// application reads. Every call on the callback's consumer must leave that read undisturbed.
/// </summary>
[Category("ConsumerGroup")]
[SupportsKafka(400)]
public sealed class RebalanceCallbackDuringReadTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int Partitions = 4;
    private const int Rebalances = 3;

    [Test]
    [Timeout(180_000)]
    [Arguments(OffsetCommitMode.Manual)]
    [Arguments(OffsetCommitMode.Auto)]
    public async Task CommitPositionAndSeekInCallbacks_DoNotDisturbTheRead(
        OffsetCommitMode commitMode,
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: Partitions);
        string groupId = $"callback-during-read-{Guid.NewGuid():N}";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        Task producing = ProduceUntilStoppedAsync(producer, topic, stop.Token);

        var listener = new BusyListener();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(commitMode)
            .WithRebalanceListener(listener)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var gaps = new ConcurrentQueue<string>();
        long consumed = 0;
        Task reading = ReadUntilStoppedAsync();
        try
        {
            await WaitForAsync(() => Volatile.Read(ref consumed) > 0);
            for (int i = 0; i < Rebalances; i++)
            {
                int callbacks = listener.RetainedCallbacks;
                await using (IKafkaConsumer<string, string> other = await Kafka.CreateConsumer<string, string>()
                                 .WithBootstrapServers(KafkaContainer.BootstrapServers)
                                 .WithGroupId(groupId)
                                 .WithOffsetCommitMode(OffsetCommitMode.Manual)
                                 .BuildAsync(cancellationToken))
                {
                    other.Subscribe(topic);
                    // Joins the group and takes partitions, but never commits.
                    Task<ConsumeResult<string, string>?> joining = other
                        .ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken).AsTask();
                    await WaitForAsync(() => listener.RetainedCallbacks > callbacks);
                    await joining;
                }

                await WaitForAsync(() => consumer.Assignment.Count == Partitions);
            }

            // The read still delivers after the last callback.
            long before = Volatile.Read(ref consumed);
            await WaitForAsync(() => Volatile.Read(ref consumed) > before);
        }
        finally
        {
            await stop.CancelAsync();
        }

        await reading;
        await producing;
        await Assert.That(listener.Failures).IsEmpty();
        await Assert.That(gaps).IsEmpty();

        async Task ReadUntilStoppedAsync()
        {
            // A seek to the position, or a resume from the committed offset, can repeat records. It
            // never skips one: the other member commits nothing.
            long[] next = new long[Partitions];
            try
            {
                await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(stop.Token))
                {
                    if (record.Offset > next[record.Partition])
                    {
                        gaps.Enqueue($"{record.Partition}: expected {next[record.Partition]}, got {record.Offset}");
                    }

                    next[record.Partition] = Math.Max(next[record.Partition], record.Offset + 1);
                    Interlocked.Increment(ref consumed);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        async Task WaitForAsync(Func<bool> condition)
        {
            while (!condition())
            {
                if (reading.IsCompleted)
                {
                    await reading;
                    throw new InvalidOperationException("The read ended before the test stopped it.");
                }

                await Task.Delay(20, cancellationToken);
            }
        }
    }

    private static async Task ProduceUntilStoppedAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                for (int partition = 0; partition < Partitions; partition++)
                {
                    for (int i = 0; i < 20; i++)
                    {
                        await producer.FireAsync(new ProducerMessage<string, string>
                        {
                            Topic = topic,
                            Partition = partition,
                            Value = "value"
                        });
                    }
                }

                await Task.Delay(1, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private sealed class BusyListener : IConsumerAwareRebalanceListener
    {
        private int _retainedCallbacks;

        public int RetainedCallbacks => Volatile.Read(ref _retainedCallbacks);

        public ConcurrentQueue<Exception> Failures
        {
            get;
        } = new();

        public ValueTask OnPartitionsAssignedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return UseConsumerAsync(consumer, partitions, cancellationToken);
        }

        public ValueTask OnPartitionsRevokedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return UseConsumerAsync(consumer, partitions, cancellationToken);
        }

        public ValueTask OnPartitionsLostAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        private async ValueTask UseConsumerAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> changed,
            CancellationToken cancellationToken)
        {
            TopicPartition[] retained = consumer.Assignment.Except(changed).ToArray();
            if (retained.Length == 0)
            {
                return;
            }

            try
            {
                for (int commit = 0; commit < 100; commit++)
                {
                    // Many short calls between the commits, so that some meet the read in its queues.
                    for (int i = 0; i < 100; i++)
                    {
                        foreach (TopicPartition partition in retained)
                        {
                            if (consumer.GetPosition(partition) is { } position)
                            {
                                consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, position));
                            }
                        }

                        // Lets the read fetch and deliver between the seeks.
                        if (i % 10 == 0)
                        {
                            await Task.Delay(1, cancellationToken);
                        }
                    }

                    await consumer.CommitAsync(cancellationToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Failures.Enqueue(exception);
            }

            Interlocked.Increment(ref _retainedCallbacks);
        }
    }
}
