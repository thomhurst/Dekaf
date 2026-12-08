using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// DeleteTopicGroupOffsetTests checks the same results against a broker.
public sealed class InMemoryDeleteTopicOffsetsTests
{
    private const string Group = "workers";
    private static readonly TopicPartition s_deleted = new("orders", 0);
    private static readonly TopicPartition s_deletedSecond = new("orders", 1);
    private static readonly TopicPartition s_kept = new("payments", 0);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteTopic_RemovesItsOffsetsFromEveryGroup(bool byId)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        TopicPartitionOffset[] offsets = [Offset(s_deleted, 3), Offset(s_deletedSecond, 4), Offset(s_kept, 5)];
        await admin.AlterConsumerGroupOffsetsAsync(Group, offsets);
        await admin.AlterConsumerGroupOffsetsAsync("other-group", offsets);

        if (byId)
        {
            Guid topicId = (await admin.DescribeTopicsAsync([s_deleted.Topic]))[s_deleted.Topic].TopicId;
            await admin.DeleteTopicsAsync([topicId]);
        }
        else
        {
            await admin.DeleteTopicsAsync([s_deleted.Topic]);
        }

        foreach (string group in (string[])[Group, "other-group"])
        {
            IReadOnlyDictionary<TopicPartition, long> remaining = await admin.ListConsumerGroupOffsetsAsync(group);
            await Assert.That(remaining.Count).IsEqualTo(1);
            await Assert.That(remaining[s_kept]).IsEqualTo(5);
        }
    }

    [Test]
    public async Task RecreatedTopic_IsReadFromTheStart()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using (InMemoryConsumer<string, string> first = CreateConsumer(cluster))
        {
            first.Assign(s_deleted);
            await first.CommitAsync([Offset(s_deleted, 3)]);
        }

        await admin.DeleteTopicsAsync([s_deleted.Topic]);
        cluster.CreateTopic(s_deleted.Topic);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(s_deleted.Topic, "key", "value");
        }

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster);
        second.Assign(s_deleted);

        await Assert.That(await second.GetCommittedOffsetAsync(s_deleted)).IsNull();
        await Assert.That((await second.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "classic", "")]
    [Arguments(true, "consumer", "consumer")]
    public async Task GroupWithoutRemainingOffsets_IsStillListedAndDescribed(bool subscribe, string groupType, string protocolType)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using (InMemoryConsumer<string, string> consumer = CreateConsumer(cluster))
        {
            if (subscribe)
            {
                consumer.Subscribe(s_deleted.Topic);
            }
            else
            {
                consumer.Assign(s_deleted);
            }

            await consumer.CommitAsync([Offset(s_deleted, 3)]);
        }

        await admin.DeleteTopicsAsync([s_deleted.Topic]);

        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();
        GroupListing listing = (await admin.ListConsumerGroupsAsync()).Single(group => group.GroupId == Group);
        await Assert.That(listing.State).IsEqualTo("Empty");
        await Assert.That(listing.GroupType).IsEqualTo(groupType);
        GroupDescription description = (await admin.DescribeConsumerGroupsAsync([Group]))[Group];
        await Assert.That(description.State).IsEqualTo("Empty");
        await Assert.That(description.ProtocolType).IsEqualTo(protocolType);
        await Assert.That(description.Members).IsEmpty();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OpenTransaction_CommitsOnlyOffsetsOfOtherTopics(bool recreate, bool prepared)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(Group, [Offset(s_deleted, 2)]);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(s_deleted, 3), Offset(s_kept, 4)], Group);
        PreparedTransactionState state = prepared ? await transaction.PrepareAsync() : default;

        await admin.DeleteTopicsAsync([s_deleted.Topic]);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();
        if (recreate)
        {
            cluster.CreateTopic(s_deleted.Topic);
        }

        if (prepared)
        {
            await producer.CompletePreparedTransactionAsync(state, true);
        }
        else
        {
            await transaction.CommitAsync();
        }

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets.Count).IsEqualTo(1);
        await Assert.That(offsets[s_kept]).IsEqualTo(4);
    }

    [Test]
    public async Task OpenTransaction_StableQueryStopsWaitingForDeletedTopic()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(s_deleted, 3), Offset(s_kept, 4)], Group);
        Task<IReadOnlyDictionary<string, ConsumerGroupOffsetsResult>> deletedQuery = QueryStableAsync(s_deleted);
        Task<IReadOnlyDictionary<string, ConsumerGroupOffsetsResult>> keptQuery = QueryStableAsync(s_kept);
        await Assert.That(deletedQuery.IsCompleted).IsFalse();

        await admin.DeleteTopicsAsync([s_deleted.Topic]);

        await Assert.That((await deletedQuery)[Group].Offsets[s_deleted].Offset).IsNull();
        await Assert.That(keptQuery.IsCompleted).IsFalse();

        await transaction.CommitAsync();
        await Assert.That((await keptQuery)[Group].Offsets[s_kept].Offset!.Value.Offset).IsEqualTo(4);

        Task<IReadOnlyDictionary<string, ConsumerGroupOffsetsResult>> QueryStableAsync(TopicPartition partition)
        {
            return admin.ListConsumerGroupOffsetsAsync(
                new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Group] = new() { TopicPartitions = [partition] } },
                new ListConsumerGroupOffsetsOptions { RequireStable = true }).AsTask();
        }
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_deleted.Topic, partitionCount: 2);
        cluster.CreateTopic(s_kept.Topic);
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(InMemoryKafkaCluster cluster)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = OffsetCommitMode.Manual
        });
    }

    private static TopicPartitionOffset Offset(TopicPartition partition, long offset)
    {
        return new(partition.Topic, partition.Partition, offset);
    }
}
