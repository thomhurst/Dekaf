using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

// InMemoryUncommittedGroupOffsetTests expects the same results from the in-memory cluster.
[Category("Transaction")]
public sealed class UncommittedGroupOffsetTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Group_ExistsFromSendUntilAfterTransactionEnds(bool commit, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"uncommitted-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 3)], group, cancellationToken);
        await AssertEmptyClassicGroupAsync(admin, group, cancellationToken);

        if (commit)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            await transaction.AbortAsync(cancellationToken);
        }

        await AssertEmptyClassicGroupAsync(admin, group, cancellationToken);
        TopicPartitionOffset? offset = await GetStableOffsetAsync(admin, group, new TopicPartition(topic, 0), cancellationToken);
        await Assert.That(offset?.Offset).IsEqualTo(commit ? 3 : null);
    }

    [Test]
    public async Task StableQueryForAllPartitions_WaitsOnlyForPartitionsWithCommittedOffset(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"uncommitted-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 3)], group, cancellationToken);

        ConsumerGroupOffsetsResult none = await QueryStableAsync(admin, group, null, 30_000, cancellationToken);
        await Assert.That(none.Offsets).IsEmpty();
        await Assert.That(async () => await QueryStableAsync(admin, group, [new(topic, 0)], 1_000, cancellationToken))
            .Throws<KafkaTimeoutException>();

        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 1, 5)], cancellationToken);
        ConsumerGroupOffsetsResult other = await QueryStableAsync(admin, group, null, 30_000, cancellationToken);
        await Assert.That(other.Offsets.Keys).IsEquivalentTo([new TopicPartition(topic, 1)], EqualityComparer<TopicPartition>.Default);

        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 1, 6)], group, cancellationToken);
        await Assert.That(async () => await QueryStableAsync(admin, group, null, 1_000, cancellationToken))
            .Throws<KafkaTimeoutException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeletingGroupOrOffset_DiscardsUncommittedOffset(bool deleteGroup, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"uncommitted-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset(topic, 0, 3), new TopicPartitionOffset(topic, 1, 4)], group, cancellationToken);

        if (deleteGroup)
        {
            await admin.DeleteConsumerGroupsAsync([group], cancellationToken);
        }
        else
        {
            await admin.DeleteConsumerGroupOffsetsAsync(group, [new TopicPartition(topic, 0)], cancellationToken: cancellationToken);
        }

        bool listedWhileOpen = await IsListedAsync(admin, group, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        TopicPartitionOffset? first = await GetStableOffsetAsync(admin, group, new TopicPartition(topic, 0), cancellationToken);
        TopicPartitionOffset? second = await GetStableOffsetAsync(admin, group, new TopicPartition(topic, 1), cancellationToken);
        bool listedAfterCommit = await IsListedAsync(admin, group, cancellationToken);

        await Assert.That(first).IsNull();
        await Assert.That(second?.Offset).IsEqualTo(deleteGroup ? null : 4);
        await Assert.That(listedWhileOpen).IsEqualTo(!deleteGroup);
        await Assert.That(listedAfterCommit).IsEqualTo(!deleteGroup);
    }

    private IAdminClient CreateAdmin()
    {
        return Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
    }

    private async Task<IKafkaProducer<string, string>> CreateProducerAsync(CancellationToken cancellationToken)
    {
        IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"uncommitted-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        return producer;
    }

    private static async Task<bool> IsListedAsync(IAdminClient admin, string group, CancellationToken cancellationToken)
    {
        return (await admin.ListConsumerGroupsAsync(cancellationToken: cancellationToken)).Any(item => item.GroupId == group);
    }

    private static async Task AssertEmptyClassicGroupAsync(IAdminClient admin, string group, CancellationToken cancellationToken)
    {
        GroupListing listing = (await admin.ListConsumerGroupsAsync(cancellationToken: cancellationToken))
            .Single(item => item.GroupId == group);
        await Assert.That(listing.State).IsEqualTo("Empty");
        await Assert.That(listing.GroupType).IsEqualTo("classic").IgnoringCase();
        GroupDescription description = (await admin.DescribeConsumerGroupsAsync([group], cancellationToken))[group];
        await Assert.That(description.State).IsEqualTo("Empty");
        await Assert.That(description.Members).IsEmpty();
    }

    // The coordinator can apply the end of a transaction after the producer call returns, so wait for a stable offset.
    private static async Task<TopicPartitionOffset?> GetStableOffsetAsync(
        IAdminClient admin, string group, TopicPartition partition, CancellationToken cancellationToken)
    {
        return (await QueryStableAsync(admin, group, [partition], 30_000, cancellationToken)).Offsets[partition].Offset;
    }

    private static async Task<ConsumerGroupOffsetsResult> QueryStableAsync(
        IAdminClient admin, string group, TopicPartition[]? partitions, int timeoutMs, CancellationToken cancellationToken)
    {
        return (await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [group] = new() { TopicPartitions = partitions } },
            new ListConsumerGroupOffsetsOptions { RequireStable = true, TimeoutMs = timeoutMs },
            cancellationToken))[group];
    }
}
