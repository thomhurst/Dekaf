using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// A member removed by the admin client joins its group again when it consumes. The broker behavior is covered
/// by <c>EvictedMember_ReportsItsPartitionsLostBeforeTheRejoinAssignment</c> in the integration tests.
/// </summary>
public sealed class InMemoryRemovedMemberRejoinTests
{
    private const string Topic = "orders";
    private const string Group = "workers";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum ConsumeMethod
    {
        One,
        Stream,
        Batch,
        RawBatch,
        BufferedBatch,
        Snapshot
    }

    [Test]
    [MatrixDataSource]
    public async Task Consume_AfterRemoval_RejoinsAndReturnsRecordsFromCommittedOffset(
        [Matrix] ConsumeMethod method, [Matrix] bool withListener)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, listener: withListener ? listener : null);
        consumer.Subscribe(Topic);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await consumer.CommitAsync();
        ConsumeResult<string, string>? uncommitted = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(uncommitted!.Value.Offset).IsEqualTo(1);
        await RemoveAsync(cluster);

        long offset = await ConsumeOffsetAsync(consumer, method);

        await Assert.That(offset).IsEqualTo(1);
        await Assert.That(consumer.Assignment).IsEquivalentTo([new TopicPartition(Topic, 0)]);
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).Count().IsEqualTo(1);
        if (withListener)
        {
            await Assert.That(listener.Callbacks).IsEquivalentTo(
                ["assigned:orders-0", "lost:orders-0", "assigned:orders-0"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }

        await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, offset + 1)]);
        await Assert.That(cluster.GetCommittedOffset(Group, new TopicPartition(Topic, 0))).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AssignmentAndCommit_AfterRemoval_DoNotRejoin(bool withListener)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, listener: withListener ? new RecordingListener() : null);
        consumer.Subscribe(Topic);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster);

        await Assert.That(async () => await consumer.CommitAsync()).Throws<GroupException>();
        await Assert.That(consumer.Assignment).IsEmpty();
        await consumer.CommitAsync();
        await Assert.That(async () => await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]))
            .Throws<GroupException>();

        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).IsEmpty();
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BlockedConsume_WhenRemoved_RejoinsAndReturnsNextRecord(bool withListener)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(records: 0);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, listener: withListener ? listener : null);
        consumer.Subscribe(Topic);
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(s_timeout).AsTask();

        await RemoveAsync(cluster);
        await ProduceAsync(cluster);

        await Assert.That((await consume)!.Value.Offset).IsEqualTo(0);
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Rejoin_WithOtherMember_SharesPartitionsAgain()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partitions: 2);
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster);
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b", "b");
        removed.Subscribe(Topic);
        other.Subscribe(Topic);
        await RemoveAsync(cluster);
        await Assert.That(other.Assignment).Count().IsEqualTo(2);

        await Assert.That(await removed.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        await Assert.That(removed.Assignment).Count().IsEqualTo(1);
        await Assert.That(other.Assignment).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Rejoin_WhenTopicWasAddedAfterRemoval_IncludesIt()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(records: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Subscribe(static _ => true);
        await RemoveAsync(cluster);
        cluster.CreateTopic("payments");

        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(consumer.Assignment).IsEquivalentTo(
            [new TopicPartition(Topic, 0), new TopicPartition("payments", 0)]);
    }

    [Test]
    public async Task ReplacedStaticMember_DoesNotTakeItsPlaceBack()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> replaced = CreateConsumer(cluster, "old");
        await using InMemoryConsumer<string, string> replacement = CreateConsumer(cluster, "new");
        replaced.Subscribe(Topic);
        replacement.Subscribe(Topic);

        await Assert.That(await replaced.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(await replacement.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await replacement.CloseAsync();

        await Assert.That(await replaced.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemovedStaticMember_WaitsUntilItsIdentityIsFree(bool unsubscribe)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "old");
        await using InMemoryConsumer<string, string> replacement = CreateConsumer(cluster, "new");
        removed.Subscribe(Topic);
        await RemoveAsync(cluster);
        replacement.Subscribe(Topic);

        await Assert.That(await removed.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(replacement.Assignment).Count().IsEqualTo(1);

        Task<ConsumeResult<string, string>?> consume = removed.ConsumeOneAsync(s_timeout).AsTask();
        if (unsubscribe)
        {
            replacement.Unsubscribe();
        }
        else
        {
            await replacement.CloseAsync();
        }

        await Assert.That(await consume).IsNotNull();
    }

    [Test]
    [Arguments(KafkaFaultOperation.JoinGroup)]
    [Arguments(KafkaFaultOperation.SyncGroup)]
    [Arguments(KafkaFaultOperation.Rebalance)]
    public async Task RejoinFault_IsThrownOnceAfterTheLossAndNextConsumeRejoins(KafkaFaultOperation operation)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, listener: listener);
        consumer.Subscribe(Topic);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster);
        var failure = new GroupException(ErrorCode.GroupAuthorizationFailed, "rejoin");
        cluster.FaultPlan.Fail(new KafkaFaultScope(operation, groupId: Group), failure);

        GroupException? thrown = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero))
            .Throws<GroupException>();

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).IsEmpty();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(listener.Callbacks).IsEquivalentTo(
            ["assigned:orders-0", "lost:orders-0", "assigned:orders-0"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task UnsubscribeDuringRejoin_DoesNotJoin()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Subscribe(Topic);
        await RemoveAsync(cluster);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.JoinGroup, groupId: Group));
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await barrier.WaitUntilEnteredAsync().AsTask().WaitAsync(s_timeout);

        consumer.Unsubscribe();
        barrier.Release();

        await Assert.That(await consume).IsNull();
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).IsEmpty();
    }

    [Test]
    public async Task ConcurrentConsume_WaitsForTheLostCallbackBeforeRejoining()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, listener: listener);
        consumer.Subscribe(Topic);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnLost = async () =>
        {
            // A consume call from the callback must neither join nor wait for the callback.
            await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
            await release.Task;
        };

        Task<ConsumeResult<string, string>?> first = consumer.ConsumeOneAsync(s_timeout).AsTask();
        Task<ConsumeResult<string, string>?> second = consumer.ConsumeOneAsync(s_timeout).AsTask();
        await Assert.That(second.IsCompleted).IsFalse();
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).IsEmpty();
        release.SetResult();

        await Assert.That(await first).IsNotNull();
        await Assert.That(await second).IsNotNull();
        await Assert.That(listener.Callbacks).IsEquivalentTo(
            ["assigned:orders-0", "lost:orders-0", "assigned:orders-0"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SubscriptionChangeDuringLostCallback_DoesNotRejoinBeforeTheCallbackEnds(bool consumeFromCallback)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, listener: listener);
        consumer.Subscribe(static _ => true);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumeResult<string, string>? fromCallback = null;
        listener.OnLost = async () =>
        {
            cluster.CreateTopic("payments");
            if (consumeFromCallback)
            {
                fromCallback = await consumer.ConsumeOneAsync(TimeSpan.Zero);
            }

            await release.Task;
        };

        Task<ConsumeResult<string, string>?> first = consumer.ConsumeOneAsync(s_timeout).AsTask();
        Task<ConsumeResult<string, string>?> second = consumer.ConsumeOneAsync(s_timeout).AsTask();
        bool secondCompleted = second.IsCompleted;
        int membersDuringCallback = cluster.SnapshotConsumerGroupMembers(Group).Length;
        release.SetResult();

        await Assert.That(await first).IsNotNull();
        await Assert.That(await second).IsNotNull();
        await Assert.That(fromCallback).IsNull();
        await Assert.That(secondCompleted).IsFalse();
        await Assert.That(membersDuringCallback).IsEqualTo(0);
        await Assert.That(listener.Callbacks).Count().IsEqualTo(3);
        await Assert.That(listener.Callbacks[1]).IsEqualTo("lost:orders-0");
        await Assert.That(listener.Callbacks[2]).StartsWith("assigned:");
    }

    [Test]
    public async Task CancelledLostCallback_IsRepeatedBeforeRejoining()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, listener: listener);
        consumer.Subscribe(Topic);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster);
        listener.OnLost = static () => throw new OperationCanceledException();

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();
        await Assert.That(cluster.SnapshotConsumerGroupMembers(Group)).IsEmpty();
        listener.OnLost = null;

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(listener.Callbacks).IsEquivalentTo(
            ["assigned:orders-0", "lost:orders-0", "lost:orders-0", "assigned:orders-0"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private static async Task<long> ConsumeOffsetAsync(InMemoryConsumer<string, string> consumer, ConsumeMethod method)
    {
        using var deadline = new CancellationTokenSource(s_timeout);
        switch (method)
        {
            case ConsumeMethod.One:
                return (await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset;
            case ConsumeMethod.Stream:
                return (await consumer.ConsumeAsync(deadline.Token).FirstAsync()).Offset;
            case ConsumeMethod.Batch:
                await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(deadline.Token))
                {
                    foreach (ConsumeResult<string, string> record in batch)
                    {
                        return record.Offset;
                    }
                }

                break;
            case ConsumeMethod.RawBatch:
                await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(deadline.Token))
                {
                    foreach (ConsumeRawRecord record in batch)
                    {
                        return record.Offset;
                    }
                }

                break;
            case ConsumeMethod.BufferedBatch:
                return (await consumer.ConsumeAsync(deadline.Token).Batch(1).FirstAsync())[0].Offset;
            case ConsumeMethod.Snapshot:
                return (await consumer.ConsumeSnapshotAsync(deadline.Token).FirstAsync()).Offset;
        }

        throw new InvalidOperationException("No record was consumed.");
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(int partitions = 1, int records = 3)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, partitions);
        for (int partition = 0; partition < partitions; partition++)
        {
            for (int index = 0; index < records; index++)
            {
                await ProduceAsync(cluster, partition);
            }
        }

        return cluster;
    }

    private static async Task ProduceAsync(InMemoryKafkaCluster cluster, int partition = 0)
    {
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Partition = partition,
            Key = "key",
            Value = "value"
        });
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string memberId = "a",
        string instanceId = "a",
        IRebalanceListener? listener = null)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            GroupInstanceId = instanceId,
            MemberId = memberId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = OffsetCommitMode.Manual,
            RebalanceListener = listener
        });
    }

    private static async Task RemoveAsync(InMemoryKafkaCluster cluster)
    {
        await using var admin = new InMemoryAdminClient(cluster);
        RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(
            Group, [new ConsumerGroupMemberToRemove { GroupInstanceId = "a" }]);
        await Assert.That(result.Succeeded).IsTrue();
    }

    private sealed class RecordingListener : IRebalanceListener
    {
        public List<string> Callbacks
        {
            get;
        } = [];

        public Func<Task>? OnLost
        {
            get;
            set;
        }

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Record("assigned", partitions);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Record("revoked", partitions);
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Record("lost", partitions);
            if (OnLost is { } onLost)
            {
                await onLost();
            }
        }

        private void Record(string callback, IEnumerable<TopicPartition> partitions)
        {
            Callbacks.Add($"{callback}:{string.Join(',', partitions.Select(static item => $"{item.Topic}-{item.Partition}"))}");
        }
    }
}
