using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// A member removed by the admin client cannot commit until it rejoins. The broker behavior is covered by
/// <c>RemovedMemberCommitTests</c> in the integration tests.
/// </summary>
public sealed class InMemoryRemovedMemberCommitTests
{
    private const string Topic = "orders";
    private const string Group = "workers";

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Commit_AfterRemoval_ThrowsUntilConsumerRejoins(bool explicitOffsets, bool hasOtherMember)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b");
        removed.Subscribe(Topic);
        if (hasOtherMember)
        {
            other.Subscribe(Topic);
        }

        ConsumeResult<string, string> record = (await removed.ConsumeOneAsync(TimeSpan.Zero))!.Value;
        var partition = new TopicPartition(Topic, record.Partition);
        await RemoveAsync(cluster, "a");

        // A rejected commit keeps its offsets, so the next commit is rejected too.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            GroupException? exception = await Assert.That(CommitAsync).Throws<GroupException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
            await Assert.That(exception.GroupId).IsEqualTo(Group);
            await Assert.That(exception.IsRetriable).IsFalse();
        }

        await Assert.That(cluster.GetCommittedOffset(Group, partition)).IsNull();

        // The next consume call joins the group again, without another Subscribe call.
        await other.CloseAsync();
        record = (await removed.ConsumeOneAsync(TimeSpan.Zero))!.Value;
        partition = new TopicPartition(Topic, record.Partition);
        await CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, partition)).IsEqualTo(record.Offset + 1);

        async Task CommitAsync()
        {
            if (explicitOffsets)
            {
                await removed.CommitAsync([new TopicPartitionOffset(Topic, record.Partition, record.Offset + 1)]);
            }
            else
            {
                await removed.CommitAsync();
            }
        }
    }

    [Test]
    public async Task Commit_AfterConsumerObservedRemoval_RejectsExplicitOffsetsAndHasNoStoredOffsets()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        removed.Subscribe(Topic);
        _ = await removed.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster, "a");
        await Assert.That(removed.Assignment).IsEmpty();

        GroupException? explicitFailure = await Assert.That(async () =>
            await removed.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)])).Throws<GroupException>();
        GroupException? emptyFailure = await Assert.That(async () => await removed.CommitAsync([])).Throws<GroupException>();
        await removed.CommitAsync();

        await Assert.That(explicitFailure!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(explicitFailure.GroupId).IsEqualTo(Group);
        await Assert.That(explicitFailure.IsRetriable).IsFalse();
        await Assert.That(emptyFailure!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task CommitWithoutOffsets_AfterRemoval_Succeeds()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        removed.Subscribe(Topic);
        await RemoveAsync(cluster, "a");

        await removed.CommitAsync([]);
        await removed.CommitAsync();

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task StoredOffset_AfterRemoval_IsRejected()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a", autoOffsetStore: false);
        removed.Subscribe(Topic);
        ConsumeResult<string, string> record = (await removed.ConsumeOneAsync(TimeSpan.Zero))!.Value;
        removed.StoreOffset(record);
        await RemoveAsync(cluster, "a");

        GroupException? exception = await Assert.That(async () => await removed.CommitAsync()).Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task EnumeratedBatch_AfterRemoval_IsRejected()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        removed.Subscribe(Topic);
        GroupException? exception = null;
        await foreach (ConsumeBatch<string, string> batch in removed.ConsumeBatchAsync())
        {
            foreach (ConsumeResult<string, string> _ in batch)
            {
            }

            await RemoveAsync(cluster, "a");
            exception = await Assert.That(async () => await removed.CommitAsync()).Throws<GroupException>();
            break;
        }

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemovalDuringCommit_IsRejected(bool hasOtherMember)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b");
        removed.Subscribe(Topic);
        if (hasOtherMember)
        {
            other.Subscribe(Topic);
        }

        _ = await removed.ConsumeOneAsync(TimeSpan.Zero);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: Group));
        Task commit = removed.CommitAsync().AsTask();
        await barrier.WaitUntilEnteredAsync();
        await RemoveAsync(cluster, "a");
        barrier.Release();

        GroupException? exception = await Assert.That(async () => await commit).Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    [Arguments(OffsetStoreTiming.OnDelivery, false)]
    [Arguments(OffsetStoreTiming.OnDelivery, true)]
    [Arguments(OffsetStoreTiming.AfterProcessing, false)]
    [Arguments(OffsetStoreTiming.AfterProcessing, true)]
    public async Task AutomaticAndCloseCommit_AfterRemoval_AreIgnored(OffsetStoreTiming timing, bool observeRemoval)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(
            cluster, "a", OffsetCommitMode.Auto, timing);
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b");
        removed.Subscribe(Topic);
        other.Subscribe(Topic);
        _ = await removed.ConsumeOneAsync(TimeSpan.Zero);
        IReadOnlyDictionary<TopicPartition, long> before = cluster.GetGroupOffsets(Group);
        await RemoveAsync(cluster, "a");

        if (observeRemoval)
        {
            await Assert.That(removed.Assignment).IsEmpty();
        }

        await removed.CloseAsync();

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEquivalentTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitFromLostCallback_IsRejected(bool switchToManualAssignment)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        var listener = new CommitOnLostListener();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a", listener: listener);
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b");
        listener.Consumer = removed;
        removed.Subscribe(Topic);
        other.Subscribe(Topic);
        _ = await removed.ConsumeOneAsync(TimeSpan.Zero);
        await RemoveAsync(cluster, "a");
        if (switchToManualAssignment)
        {
            removed.Assign(new TopicPartition(Topic, 0));
        }

        _ = await removed.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Failure).IsNotNull();
        await Assert.That(listener.Failure!.ErrorCode).IsEqualTo(
            switchToManualAssignment ? ErrorCode.UnknownMemberId : ErrorCode.FencedMemberEpoch);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitAfterUnsubscribe_DependsOnRemainingMembers(bool hasOtherMember)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b");
        removed.Subscribe(Topic);
        if (hasOtherMember)
        {
            other.Subscribe(Topic);
        }

        await RemoveAsync(cluster, "a");
        removed.Unsubscribe();

        // The consumer no longer uses its membership, so it commits like any other non-member.
        if (hasOtherMember)
        {
            GroupException? exception = await Assert.That(CommitAsync).Throws<GroupException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        }
        else
        {
            await CommitAsync();
            await Assert.That(cluster.GetCommittedOffset(Group, new TopicPartition(Topic, 0))).IsEqualTo(1);
        }

        async Task CommitAsync()
        {
            await removed.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejoinDuringCommit_RejectsCommitOfRemovedMembership(bool explicitOffsets)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> removed = CreateConsumer(cluster, "a");
        removed.Subscribe(Topic);
        ConsumeResult<string, string> record = (await removed.ConsumeOneAsync(TimeSpan.Zero))!.Value;
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: Group));
        Task commit = explicitOffsets
            ? removed.CommitAsync([new TopicPartitionOffset(Topic, record.Partition, record.Offset + 1)]).AsTask()
            : removed.CommitAsync().AsTask();
        await barrier.WaitUntilEnteredAsync();
        await RemoveAsync(cluster, "a");
        await Assert.That(await removed.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        barrier.Release();

        GroupException? exception = await Assert.That(async () => await commit).Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int partition = 0; partition < 2; partition++)
        {
            for (int index = 0; index < 2; index++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Partition = partition,
                    Key = "key",
                    Value = "value"
                });
            }
        }

        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string instanceId,
        OffsetCommitMode mode = OffsetCommitMode.Manual,
        OffsetStoreTiming timing = OffsetStoreTiming.AfterProcessing,
        bool autoOffsetStore = true,
        IRebalanceListener? listener = null)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            GroupInstanceId = instanceId,
            MemberId = instanceId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode,
            OffsetStoreTiming = timing,
            EnableAutoOffsetStore = autoOffsetStore,
            RebalanceListener = listener
        });
    }

    private static async Task RemoveAsync(InMemoryKafkaCluster cluster, string instanceId)
    {
        await using var admin = new InMemoryAdminClient(cluster);
        RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(
            Group, [new ConsumerGroupMemberToRemove { GroupInstanceId = instanceId }]);
        await Assert.That(result.Succeeded).IsTrue();
    }

    private sealed class CommitOnLostListener : IRebalanceListener
    {
        public InMemoryConsumer<string, string>? Consumer
        {
            get;
            set;
        }

        public GroupException? Failure
        {
            get;
            private set;
        }

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            try
            {
                await Consumer!.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)], cancellationToken);
            }
            catch (GroupException exception)
            {
                Failure = exception;
            }
        }
    }
}
