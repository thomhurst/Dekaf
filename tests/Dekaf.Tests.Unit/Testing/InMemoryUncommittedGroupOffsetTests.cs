using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// UncommittedGroupOffsetTests checks the same results against a broker.
public sealed class InMemoryUncommittedGroupOffsetTests
{
    private const string Group = "workers";
    private static readonly TopicPartition s_first = new("orders", 0);
    private static readonly TopicPartition s_second = new("orders", 1);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Group_ExistsFromSendUntilAfterTransactionEnds(bool commit)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await Assert.That(await admin.ListConsumerGroupsAsync()).IsEmpty();

        await transaction.SendOffsetsToTransactionAsync([Offset(s_first, 3)], Group);
        await AssertEmptyClassicGroupAsync(admin);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();

        if (commit)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await transaction.AbortAsync();
        }

        await AssertEmptyClassicGroupAsync(admin);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets.Count).IsEqualTo(commit ? 1 : 0);
        await Assert.That(offsets.GetValueOrDefault(s_first, -1)).IsEqualTo(commit ? 3 : -1);
    }

    [Test]
    public async Task StableQueryForAllPartitions_WaitsOnlyForPartitionsWithCommittedOffset()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(s_first, 3)], Group);

        Task<ConsumerGroupOffsetsResult> none = QueryStableAsync(admin, null);
        await Assert.That(none.IsCompleted).IsTrue();
        await Assert.That((await none).Offsets).IsEmpty();
        Task<ConsumerGroupOffsetsResult> named = QueryStableAsync(admin, [s_first]);
        await Assert.That(named.IsCompleted).IsFalse();

        await admin.AlterConsumerGroupOffsetsAsync(Group, [Offset(s_second, 5)]);
        Task<ConsumerGroupOffsetsResult> other = QueryStableAsync(admin, null);
        await Assert.That(other.IsCompleted).IsTrue();
        await Assert.That((await other).Offsets.Keys).IsEquivalentTo([s_second]);

        await transaction.SendOffsetsToTransactionAsync([Offset(s_second, 6)], Group);
        Task<ConsumerGroupOffsetsResult> all = QueryStableAsync(admin, null);
        await Assert.That(all.IsCompleted).IsFalse();
        await Assert.That(async () => await QueryStableAsync(admin, null, timeoutMs: 1)).Throws<KafkaTimeoutException>();

        await transaction.CommitAsync();
        await Assert.That((await named).Offsets[s_first].Offset!.Value.Offset).IsEqualTo(3);
        await Assert.That((await all).Offsets[s_second].Offset!.Value.Offset).IsEqualTo(6);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeletingGroupOrOffset_DiscardsUncommittedOffset(bool deleteGroup)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(s_first, 3), Offset(s_second, 4)], Group);
        Task<ConsumerGroupOffsetsResult> waiting = QueryStableAsync(admin, [s_first]);
        await Assert.That(waiting.IsCompleted).IsFalse();

        if (deleteGroup)
        {
            await admin.DeleteConsumerGroupsAsync([Group]);
        }
        else
        {
            await admin.DeleteConsumerGroupOffsetsAsync(Group, [s_first]);
        }

        // The query waited only for the discarded offset.
        await Assert.That((await waiting).Offsets[s_first].Offset).IsNull();
        await Assert.That((await admin.ListConsumerGroupsAsync()).Count).IsEqualTo(deleteGroup ? 0 : 1);

        await transaction.CommitAsync();

        await Assert.That((await admin.ListConsumerGroupsAsync()).Count).IsEqualTo(deleteGroup ? 0 : 1);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets.ContainsKey(s_first)).IsFalse();
        await Assert.That(offsets.GetValueOrDefault(s_second, -1)).IsEqualTo(deleteGroup ? -1 : 4);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_first.Topic, partitionCount: 2);
        return cluster;
    }

    private static async Task<InMemoryProducer<string, string>> CreateProducerAsync(InMemoryKafkaCluster cluster)
    {
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        return producer;
    }

    private static TopicPartitionOffset Offset(TopicPartition partition, long offset)
    {
        return new TopicPartitionOffset(partition.Topic, partition.Partition, offset);
    }

    private static async Task AssertEmptyClassicGroupAsync(InMemoryAdminClient admin)
    {
        GroupListing listing = (await admin.ListConsumerGroupsAsync()).Single();
        await Assert.That(listing.GroupId).IsEqualTo(Group);
        await Assert.That(listing.State).IsEqualTo("Empty");
        await Assert.That(listing.GroupType).IsEqualTo("classic");
        GroupDescription description = (await admin.DescribeConsumerGroupsAsync([Group]))[Group];
        await Assert.That(description.State).IsEqualTo("Empty");
        await Assert.That(description.Members).IsEmpty();
    }

    private static async Task<ConsumerGroupOffsetsResult> QueryStableAsync(
        InMemoryAdminClient admin, TopicPartition[]? partitions, int timeoutMs = 30_000)
    {
        return (await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Group] = new() { TopicPartitions = partitions } },
            new ListConsumerGroupOffsetsOptions { RequireStable = true, TimeoutMs = timeoutMs }))[Group];
    }
}
