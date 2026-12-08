using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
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

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string? memberId = null,
        OffsetCommitMode mode = OffsetCommitMode.Manual)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            MemberId = memberId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode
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
