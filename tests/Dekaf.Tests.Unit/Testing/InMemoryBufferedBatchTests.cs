using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary><c>ConsumeAsync().Batch(n)</c> on the in-memory consumer commits what the real consumer does.</summary>
public sealed class InMemoryBufferedBatchTests
{
    private static readonly TopicPartition s_partition0 = new("topic", 0);
    private static readonly TopicPartition s_partition1 = new("topic", 1);

    [Test]
    [Arguments(1, null)]
    [Arguments(2, 3L)]
    public async Task FailedBatch_IsNotCommitted(int failingBatch, long? expected)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        await FailBatchAsync(consumer, batchSize: 3, failingBatch);
        await consumer.CloseAsync();

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(expected);
        await using InMemoryConsumer<string, string> next = CreateConsumer(cluster);
        ConsumeResult<string, string>? record = await next.ConsumeOneAsync(TimeSpan.FromSeconds(5));
        await Assert.That(record!.Value.Offset).IsEqualTo(expected ?? 0);
    }

    [Test]
    public async Task FailedBatch_AcrossPartitions_CommitsNeitherPartition()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 5);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        // The first batch holds partition 0 and one record of partition 1, the second only partition 1.
        await FailBatchAsync(consumer, batchSize: 4, failingBatch: 1);
        await consumer.CloseAsync();

        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();
        await Assert.That(GetCommitted(cluster, s_partition1)).IsNull();

        await using InMemoryConsumer<string, string> next = CreateConsumer(cluster);
        await FailBatchAsync(next, batchSize: 4, failingBatch: 2);
        await next.CloseAsync();

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(3L);
        await Assert.That(GetCommitted(cluster, s_partition1)).IsEqualTo(1L);
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto)]
    [Arguments(OffsetCommitMode.Manual)]
    [Timeout(30_000)]
    public async Task CancelledPartialBatch_ExplicitCommitAndNextReadStartAtUnreturnedRecords(
        OffsetCommitMode mode, CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, mode);

        await CancelSecondBatchAsync(consumer, batchSize: 4, cancellationToken);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(4L);
        await consumer.CommitAsync(cancellationToken);

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(4L);
        await Assert.That(await ReadOffsetsAsync(consumer, 2, cancellationToken)).IsEquivalentTo([4L, 5L]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task CancelledPartialBatch_AcrossPartitions_RewindsBoth(CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6, partition1: 1);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        await CancelSecondBatchAsync(consumer, batchSize: 4, cancellationToken);
        await consumer.CommitAsync(cancellationToken);

        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(4L);
        await Assert.That(consumer.GetPosition(s_partition1)).IsEqualTo(0L);
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(4L);
        await Assert.That(GetCommitted(cluster, s_partition1)).IsNull();
    }

    [Test]
    [Timeout(30_000)]
    public async Task AtMostOnce_CommitsEachRecordAsItIsRead(CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster failed = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> failing = CreateConsumer(failed, timing: OffsetStoreTiming.OnDelivery);
        await FailBatchAsync(failing, batchSize: 3, failingBatch: 1);
        await Assert.That(GetCommitted(failed, s_partition0)).IsEqualTo(3L);

        // An unreturned batch can be lost.
        InMemoryKafkaCluster cancelled = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> cancelling = CreateConsumer(cancelled, timing: OffsetStoreTiming.OnDelivery);
        await CancelSecondBatchAsync(cancelling, batchSize: 4, cancellationToken);
        await Assert.That(GetCommitted(cancelled, s_partition0)).IsEqualTo(6L);
        await Assert.That(cancelling.GetPosition(s_partition0)).IsEqualTo(6L);
    }

    [Test]
    public async Task ManualCommit_CommitsOnlyOnRequest()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
            consumer.ConsumeAsync().Batch(2).GetAsyncEnumerator();

        await batches.MoveNextAsync();
        await batches.MoveNextAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();

        // An explicit commit vouches for the batch the application has.
        await consumer.CommitAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(4L);
    }

    [Test]
    public async Task DisabledAutomaticStore_CommitsOnlyStoredOffsets()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, autoStore: false);
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
            consumer.ConsumeAsync().Batch(3).GetAsyncEnumerator();

        await batches.MoveNextAsync();
        await consumer.CommitAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();

        consumer.StoreOffset(batches.Current[1]);
        await batches.MoveNextAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(2L);
    }

    [Test]
    public async Task ExplicitCommitAfterFailedBatch_CommitsIt()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        await FailBatchAsync(consumer, batchSize: 3, failingBatch: 1);
        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();
        await consumer.CommitAsync();

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(3L);
    }

    [Test]
    public async Task ExplicitCommitAfterLaterStream_DoesNotMoveBackToFailedBatch()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        await FailBatchAsync(consumer, batchSize: 2, failingBatch: 1);
        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Take(3))
        {
        }

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(5L);
        await consumer.CommitAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(5L);
    }

    [Test]
    public async Task SeekInHandler_KeepsSoughtPosition()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
            consumer.ConsumeAsync().Batch(3).GetAsyncEnumerator();

        await batches.MoveNextAsync();
        consumer.Seek(new TopicPartitionOffset("topic", 0, 1));
        await batches.MoveNextAsync();

        await Assert.That(batches.Current.Select(static record => record.Offset)).IsEquivalentTo([1L, 2L, 3L]);
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(1L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task AbortedRecordsAfterFailedBatch_DoNotCommitIt(CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 2, partition1: 1);
        await AbortTransactionAsync(cluster);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, isolation: IsolationLevel.ReadCommitted);

        // Filling the batch skips the aborted record of partition 0 to reach partition 1.
        await FailBatchAsync(consumer, batchSize: 3, failingBatch: 1);

        // A later read skips it again and waits, which must not commit the failed batch either.
        await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(20), cancellationToken);
        await consumer.CloseAsync(cancellationToken);

        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();
        await Assert.That(GetCommitted(cluster, s_partition1)).IsNull();
    }

    [Test]
    public async Task CommitFault_ThrowsFromLoopAndKeepsProcessedBatchStored()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        var failure = new InvalidOperationException("commit failed");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Commit, "topic", 0, "group"), failure);
        int batches = 0;

        InvalidOperationException? actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync().Batch(3))
            {
                batches++;
            }
        });

        await Assert.That(actual).IsSameReferenceAs(failure);
        await Assert.That(batches).IsEqualTo(1);
        await Assert.That(GetCommitted(cluster, s_partition0)).IsNull();

        // The application finished the batch, so close commits it.
        await consumer.CloseAsync();
        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(3L);
    }

    [Test]
    public async Task ActiveBatchStream_RejectsOtherStreams()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        await using (IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
                     consumer.ConsumeAsync().Batch(2).GetAsyncEnumerator())
        {
            await batches.MoveNextAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await ReadOffsetsAsync(consumer, 1, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await FailBatchAsync(consumer, batchSize: 2, failingBatch: 2));
        }

        await Assert.That(await ReadOffsetsAsync(consumer, 1, CancellationToken.None)).IsEquivalentTo([2L]);
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, 3L)]
    public async Task CloseAfterFailedBatch_CommitsItOnlyIfListenerDoes(bool commitOnRevoke, long? expected)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 6);
        var listener = new CommitOnRevokeListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, listener: listener);
        listener.Consumer = commitOnRevoke ? consumer : null;

        await FailBatchAsync(consumer, batchSize: 3, failingBatch: 1);
        await consumer.CloseAsync();

        await Assert.That(GetCommitted(cluster, s_partition0)).IsEqualTo(expected);
    }

    private static async Task FailBatchAsync(
        InMemoryConsumer<string, string> consumer, int batchSize, int failingBatch)
    {
        var failure = new InvalidOperationException("handler failed");
        int batches = 0;
        try
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync().Batch(batchSize))
            {
                if (++batches == failingBatch)
                {
                    throw failure;
                }
            }
        }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure))
        {
        }
    }

    /// <summary>Takes one batch, then cancels once the second holds every remaining record and waits.</summary>
    private static async Task CancelSecondBatchAsync(
        InMemoryConsumer<string, string> consumer, int batchSize, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
            consumer.ConsumeAsync(stop.Token).Batch(batchSize, CancellationToken.None).GetAsyncEnumerator(CancellationToken.None);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();

        // The fill reads every available record before it first suspends.
        ValueTask<bool> second = batches.MoveNextAsync();
        await Assert.That(second.IsCompleted).IsFalse();
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(6L);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await second);
    }

    private static async Task<List<long>> ReadOffsetsAsync(
        InMemoryConsumer<string, string> consumer, int count, CancellationToken cancellationToken)
    {
        var offsets = new List<long>();
        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken).Take(count))
        {
            offsets.Add(record.Offset);
        }

        return offsets;
    }

    private static long? GetCommitted(InMemoryKafkaCluster cluster, TopicPartition partition)
    {
        return cluster.GetCommittedOffset("group", partition);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(int partition0, int partition1 = 0)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < partition0 + partition1; i++)
        {
            await producer.ProduceAsync(CreateMessage(i < partition0 ? 0 : 1));
        }

        return cluster;
    }

    private static async Task AbortTransactionAsync(InMemoryKafkaCluster cluster)
    {
        await using var producer = new InMemoryProducer<string, string>(
            cluster, new InMemoryProducerOptions { TransactionalId = "tx" });
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(CreateMessage(0));
        await transaction.AbortAsync();
    }

    private static ProducerMessage<string, string> CreateMessage(int partition)
    {
        return new ProducerMessage<string, string>
        {
            Topic = "topic",
            Partition = partition,
            Key = "key",
            Value = "value"
        };
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        OffsetCommitMode mode = OffsetCommitMode.Auto,
        bool autoStore = true,
        OffsetStoreTiming timing = OffsetStoreTiming.AfterProcessing,
        IsolationLevel isolation = IsolationLevel.ReadUncommitted,
        IRebalanceListener? listener = null)
    {
        var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = "group",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode,
            EnableAutoOffsetStore = autoStore,
            OffsetStoreTiming = timing,
            IsolationLevel = isolation,
            RebalanceListener = listener
        });
        consumer.Subscribe("topic");
        return consumer;
    }

    private sealed class CommitOnRevokeListener : IRebalanceListener
    {
        public InMemoryConsumer<string, string>? Consumer
        {
            get;
            set;
        }

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return Consumer?.CommitAsync(cancellationToken) ?? ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
