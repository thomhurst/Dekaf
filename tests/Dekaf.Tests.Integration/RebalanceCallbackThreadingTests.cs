using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Rebalance callbacks run inside a read, as in librdkafka and the Java client: never while the
/// application is between reads, and during a read that is waiting for records.
/// </summary>
[Category("ConsumerGroup")]
public sealed class RebalanceCallbackThreadingTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    public enum ReadMode
    {
        Timed,
        ZeroTimeout,
        Stream,
        Batch,
        RawBatch
    }

    [Test]
    [Arguments(ReadMode.Timed)]
    [Arguments(ReadMode.ZeroTimeout)]
    [Arguments(ReadMode.Stream)]
    [Arguments(ReadMode.Batch)]
    [Arguments(ReadMode.RawBatch)]
    [Timeout(120_000)]
    public async Task Revocation_WhileTheLoopProcessesARecord_RunsOnlyInsideTheNextRead(
        ReadMode mode,
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"callback-threading-{Guid.NewGuid():N}";
        await ProduceAsync(topic, partitions: 2, perPartition: 200);

        var listener = new RecordingListener();
        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, listener);
        first.Subscribe(topic);
        while (first.Assignment.Count < 2)
        {
            await listener.ReadOneAsync(first, TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        bool zeroTimeout = mode == ReadMode.ZeroTimeout;
        IAsyncEnumerable<long>? offsets = mode switch
        {
            ReadMode.Stream => first.ConsumeAsync(cancellationToken).Select(static record => record.Offset),
            ReadMode.Batch => first.ConsumeBatchAsync(cancellationToken).Select(static batch => batch.Single().Offset),
            ReadMode.RawBatch => first.ConsumeRawBatchAsync(cancellationToken).Select(static batch => batch.Single().Offset),
            _ => null
        };
        await using IAsyncEnumerator<long>? records = offsets?.GetAsyncEnumerator(cancellationToken);
        if (records is not null)
        {
            await listener.AdvanceAsync(records);
        }

        // The loop now processes a record while a second member joins. The broker hands it
        // partitions only once the first member has released them, which needs a read.
        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(groupId, listener: null);
        second.Subscribe(topic);
        using var secondReads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task secondReader = ReadUntilCancelledAsync(second, secondReads.Token);
        try
        {
            ConsumerCoordinator coordinator = ConsumerInternals.Coordinator(first);
            await Assert.That(() => coordinator.HasCallbacksForPoll)
                .Eventually(queued => queued.IsTrue(), TimeSpan.FromSeconds(45));
            await Assert.That(listener.Revocations).IsEmpty();
            await Assert.That(second.Assignment).IsEmpty();

            // The next reads deliver the revocation, inside a read.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            if (records is not null)
            {
                await listener.AdvanceAsync(records);
                await Assert.That(listener.Revocations).Count().IsEqualTo(1);
            }

            while (listener.Revocations.IsEmpty)
            {
                deadline.Token.ThrowIfCancellationRequested();
                await listener.ReadOneAsync(first, zeroTimeout ? TimeSpan.Zero : TimeSpan.FromMilliseconds(200), deadline.Token);
                if (zeroTimeout && listener.Revocations.IsEmpty)
                {
                    await Task.Delay(10, deadline.Token);
                }
            }

            await Assert.That(listener.Revocations.All(static insideRead => insideRead)).IsTrue();
            await Assert.That(listener.CallbacksOutsideRead).IsEqualTo(0);
            await Assert.That(() => second.Assignment.Count)
                .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(30));
        }
        finally
        {
            await secondReads.CancelAsync();
            await secondReader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task Revocation_DuringAReadWaitingForRecords_IsDeliveredByThatRead(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"callback-pending-read-{Guid.NewGuid():N}";

        var listener = new RecordingListener();
        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, listener);
        first.Subscribe(topic);
        while (first.Assignment.Count < 2)
        {
            await listener.ReadOneAsync(first, TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(groupId, listener: null);
        second.Subscribe(topic);
        using var secondReads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A read waits for records (the topic is empty) while a second member joins.
        using var pendingReads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<ConsumeResult<string, string>?> pending =
            listener.ReadOneAsync(first, TimeSpan.FromSeconds(60), pendingReads.Token);
        Task secondReader = ReadUntilCancelledAsync(second, secondReads.Token);
        try
        {
            await Assert.That(() => second.Assignment.Count)
                .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(45));
            await Assert.That(pending.IsCompleted).IsFalse();
            await Assert.That(listener.Revocations).IsNotEmpty();
            await Assert.That(listener.Revocations.All(static insideRead => insideRead)).IsTrue();
            await Assert.That(listener.CallbacksOutsideRead).IsEqualTo(0);
        }
        finally
        {
            await pendingReads.CancelAsync();
            await secondReads.CancelAsync();
            await secondReader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                await pending;
            }
            catch (OperationCanceledException) when (pendingReads.IsCancellationRequested)
            {
            }
        }
    }

    private static async Task ReadUntilCancelledAsync(IKafkaConsumer<string, string> consumer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private async Task ProduceAsync(string topic, int partitions, int perPartition)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int partition = 0; partition < partitions; partition++)
        {
            for (int i = 0; i < perPartition; i++)
            {
                await producer.FireAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = $"key-{partition}-{i}",
                    Value = $"value-{partition}-{i}"
                });
            }
        }

        await producer.FlushAsync();
    }

    private Task<IKafkaConsumer<string, string>> CreateConsumerAsync(string groupId, IRebalanceListener? listener)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithMaxPollRecords(1)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual);
        if (listener is not null)
        {
            builder = builder.WithRebalanceListener(listener);
        }

        return builder.BuildAsync().AsTask();
    }

    /// <summary>Records whether each callback ran while the test was inside a read.</summary>
    private sealed class RecordingListener : IRebalanceListener
    {
        private int _insideRead;
        private int _callbacksOutsideRead;

        public System.Collections.Concurrent.ConcurrentQueue<bool> Revocations
        {
            get;
        } = new();

        public int CallbacksOutsideRead => Volatile.Read(ref _callbacksOutsideRead);

        public async Task AdvanceAsync(IAsyncEnumerator<long> records)
        {
            Volatile.Write(ref _insideRead, 1);
            try
            {
                await Assert.That(await records.MoveNextAsync()).IsTrue();
            }
            finally
            {
                Volatile.Write(ref _insideRead, 0);
            }
        }

        public async Task<ConsumeResult<string, string>?> ReadOneAsync(
            IKafkaConsumer<string, string> consumer,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Volatile.Write(ref _insideRead, 1);
            try
            {
                return await consumer.ConsumeOneAsync(timeout, cancellationToken);
            }
            finally
            {
                Volatile.Write(ref _insideRead, 0);
            }
        }

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Observe();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Revocations.Enqueue(Observe());
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Observe();
            return ValueTask.CompletedTask;
        }

        private bool Observe()
        {
            bool insideRead = Volatile.Read(ref _insideRead) == 1;
            if (!insideRead)
            {
                Interlocked.Increment(ref _callbacksOutsideRead);
            }

            return insideRead;
        }
    }
}
