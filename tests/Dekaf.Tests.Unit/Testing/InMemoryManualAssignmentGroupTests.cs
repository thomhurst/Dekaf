using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// A manually assigned consumer uses its group only to store offsets. It is not a group member, as in Kafka.
/// </summary>
public sealed class InMemoryManualAssignmentGroupTests
{
    private const string Topic = "orders";
    private const string Group = "tool";
    private static readonly TopicPartition s_first = new(Topic, 0);
    private static readonly TopicPartition s_second = new(Topic, 1);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescribeGroup_HasNoMembers(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        AssignPartition(consumer, s_first, incremental);
        await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);

        GroupDescription group = (await admin.DescribeConsumerGroupsAsync([Group]))[Group];

        await Assert.That(group.Members).IsEmpty();
        await Assert.That(group.State).IsEqualTo("Empty");
        await Assert.That(consumer.ConsumerGroupMetadata).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AlterOffsets_Succeeds(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        AssignPartition(consumer, s_first, incremental);
        await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);

        await admin.AlterConsumerGroupOffsetsAsync(Group, [new TopicPartitionOffset(Topic, 0, 5)]);

        await Assert.That(await consumer.GetCommittedOffsetAsync(s_first)).IsEqualTo(5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteGroup_SucceedsAndConsumerKeepsItsPartition(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        AssignPartition(consumer, s_first, incremental);
        await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);

        await admin.DeleteConsumerGroupsAsync([Group]);

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsNull();
        await Assert.That(consumer.Assignment.SetEquals([s_first])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoConsumers_BothReadTheSamePartition(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 0);
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster);

        AssignPartition(first, s_first, incremental);
        AssignPartition(second, s_first, incremental);

        await Assert.That(first.Assignment.SetEquals([s_first])).IsTrue();
        await Assert.That(second.Assignment.SetEquals([s_first])).IsTrue();
        await Assert.That((await first.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);
        await Assert.That((await second.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task SubscribedMember_DoesNotShareItsPartitionsWithManualConsumer()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 1);
        await using InMemoryConsumer<string, string> manual = CreateConsumer(cluster, "a");
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster, "b");
        manual.Assign(s_first, s_second);
        manual.Pause(s_first);

        member.Subscribe(Topic);

        await Assert.That(member.Assignment.SetEquals([s_first, s_second])).IsTrue();
        await Assert.That(manual.Assignment.SetEquals([s_first, s_second])).IsTrue();
        await Assert.That(manual.Paused.SetEquals([s_first])).IsTrue();
        await Assert.That((await manual.ConsumeOneAsync(TimeSpan.Zero))!.Value.Partition).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SwitchFromSubscription_LeavesGroup(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryConsumer<string, string> switching = CreateConsumer(cluster, "a");
        await using InMemoryConsumer<string, string> remaining = CreateConsumer(cluster, "b");
        switching.Subscribe(Topic);
        remaining.Subscribe(Topic);
        TopicPartition owned = switching.Assignment.Single();

        AssignPartition(switching, owned, incremental);

        // The incremental switch keeps the owned partition, not the one the other member had.
        await Assert.That(switching.Assignment.SetEquals([owned])).IsTrue();
        await Assert.That(remaining.Assignment.SetEquals([s_first, s_second])).IsTrue();
        GroupDescription group = (await admin.DescribeConsumerGroupsAsync([Group]))[Group];
        await Assert.That(group.Members.Single().MemberId).IsEqualTo("b");
    }

    [Test]
    public async Task SwitchToSubscription_JoinsGroup()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a");
        consumer.Assign(s_first);

        consumer.Subscribe(Topic);

        await Assert.That(consumer.Assignment.SetEquals([s_first, s_second])).IsTrue();
        GroupDescription group = (await admin.DescribeConsumerGroupsAsync([Group]))[Group];
        await Assert.That(group.Members.Single().MemberId).IsEqualTo("a");
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto)]
    [Arguments(OffsetCommitMode.Manual)]
    public async Task ConsumedOffset_IsCommittedAndResumed(OffsetCommitMode mode)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 0);
        await ProduceAsync(cluster, 0);
        await using (InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, mode: mode))
        {
            consumer.Assign(s_first);
            _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
            if (mode == OffsetCommitMode.Manual)
            {
                await consumer.CommitAsync();
            }
            else
            {
                // The next consume call proves that the first record was processed.
                _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
            }
        }

        await using InMemoryConsumer<string, string> resumed = CreateConsumer(cluster);
        resumed.Assign(s_first);

        await Assert.That((await resumed.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AssignDuringWaitingConsume_DeliversExistingRecord(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 1);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_first);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ConsumeResult<string, string>?> consume = consumer
            .ConsumeOneAsync(Timeout.InfiniteTimeSpan, timeout.Token)
            .AsTask();
        await Assert.That(consume.IsCompleted).IsFalse();

        AssignPartition(consumer, s_second, incremental);

        await Assert.That((await consume)!.Value.Partition).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Commit_WhileGroupHasMembers_ThrowsAndKeepsOffset(bool incremental, bool explicitOffsets)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 0);
        await using InMemoryConsumer<string, string> manual = CreateConsumer(cluster);
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster);
        AssignPartition(manual, s_first, incremental);
        await manual.CommitAsync([new TopicPartitionOffset(Topic, 0, 0)]);
        _ = await manual.ConsumeOneAsync(TimeSpan.Zero);
        member.Subscribe(Topic);

        GroupException? exception = await Assert.That(CommitAsync).Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(exception.GroupId).IsEqualTo(Group);
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(0);

        // The same commit succeeds after the last member leaves.
        await member.CloseAsync();
        await CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(1);

        async Task CommitAsync()
        {
            if (explicitOffsets)
            {
                await manual.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);
            }
            else
            {
                await manual.CommitAsync();
            }
        }
    }

    [Test]
    public async Task CommitWithoutOffsets_WhileGroupHasMembers_Succeeds()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryConsumer<string, string> manual = CreateConsumer(cluster);
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster);
        manual.Assign(s_first);
        member.Subscribe(Topic);

        await manual.CommitAsync();
        await manual.CommitAsync([]);

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsNull();
    }

    [Test]
    [Arguments(OffsetStoreTiming.OnDelivery)]
    [Arguments(OffsetStoreTiming.AfterProcessing)]
    public async Task AutomaticAndCloseCommit_WhileGroupHasMembers_AreIgnored(OffsetStoreTiming timing)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 0);
        await ProduceAsync(cluster, 0);
        await using InMemoryConsumer<string, string> automatic = CreateConsumer(
            cluster, mode: OffsetCommitMode.Auto, timing: timing);
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster);
        automatic.Assign(s_first);
        member.Subscribe(Topic);

        await Assert.That((await automatic.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);
        await Assert.That((await automatic.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(1);
        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsNull();
        await automatic.CloseAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsNull();
    }

    [Test]
    public async Task RejectedAutomaticCommit_IsCommittedOnCloseAfterMembersLeave()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await ProduceAsync(cluster, 0);
        await ProduceAsync(cluster, 0);
        await using InMemoryConsumer<string, string> automatic = CreateConsumer(cluster, mode: OffsetCommitMode.Auto);
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster);
        automatic.Assign(s_first);
        member.Subscribe(Topic);
        _ = await automatic.ConsumeOneAsync(TimeSpan.Zero);
        _ = await automatic.ConsumeOneAsync(TimeSpan.Zero);
        await member.CloseAsync();

        await automatic.CloseAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(1);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string? memberId = null,
        OffsetCommitMode mode = OffsetCommitMode.Manual,
        OffsetStoreTiming timing = OffsetStoreTiming.AfterProcessing)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            MemberId = memberId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode,
            OffsetStoreTiming = timing
        });
    }

    private static void AssignPartition(InMemoryConsumer<string, string> consumer, TopicPartition partition, bool incremental)
    {
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, -1)]);
        }
        else
        {
            consumer.Assign(partition);
        }
    }

    private static async Task ProduceAsync(InMemoryKafkaCluster cluster, int partition)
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
}
