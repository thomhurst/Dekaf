using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// MissingPartitionConsumerTests pins the same results for the real clients.
public sealed class InMemoryMissingPartitionCommitTests
{
    private const string Group = "workers";
    private static readonly TopicPartitionOffset s_existing = new("orders", 0, 1);
    private static readonly TopicPartitionOffset s_missingPartition = new("orders", 9, 1);
    private static readonly TopicPartitionOffset s_missingTopic = new("missing", 0, 1);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitAsync_MissingPartition_ThrowsAndCommitsOthers(bool subscribed)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        if (subscribed)
        {
            consumer.Subscribe("orders");
        }
        else
        {
            consumer.Assign(new TopicPartition("orders", 0));
        }

        GroupException? alone = await Assert.That(async () => await consumer.CommitAsync([s_missingPartition]))
            .Throws<GroupException>();
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
        GroupException? mixed = await Assert.That(async () => await consumer.CommitAsync([s_missingPartition, s_existing]))
            .Throws<GroupException>();

        foreach (GroupException? error in new[] { alone, mixed })
        {
            await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            await Assert.That(error.GroupId).IsEqualTo(Group);
            await Assert.That(error.IsRetriable).IsTrue();
        }

        await AssertOnlyExistingOffsetAsync(cluster);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitAsync_MissingTopic_ThrowsWithoutCommitting(bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreateTopics);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(new TopicPartition("orders", 0));

        foreach (TopicPartitionOffset[] offsets in new TopicPartitionOffset[][]
                 {
                     [s_missingTopic],
                     [s_existing, s_missingTopic],
                     [s_missingPartition, s_missingTopic],
                     [new TopicPartitionOffset("bad name!", 0, 1)]
                 })
        {
            KafkaException? error = await Assert.That(async () => await consumer.CommitAsync(offsets))
                .ThrowsExactly<KafkaException>();
            await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        }

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
        await Assert.That(cluster.ListGroups()).IsEmpty();
    }

    [Test]
    public async Task CommitAsync_NonMemberWithMissingPartition_ReportsPartitionAndCommitsNothing()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryConsumer<string, string> member = CreateConsumer(cluster);
        await using InMemoryConsumer<string, string> manual = CreateConsumer(cluster);
        member.Subscribe("orders");
        manual.Assign(new TopicPartition("orders", 0));

        GroupException? error = await Assert.That(async () => await manual.CommitAsync([s_existing, s_missingPartition]))
            .Throws<GroupException>();

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task CommitAsync_AssignedTopicDeletedAfterConsume_Throws()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(new TopicPartition("orders", 0));
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        cluster.DeleteTopic("orders");

        for (int attempt = 0; attempt < 2; attempt++)
        {
            KafkaException? error = await Assert.That(async () => await consumer.CommitAsync()).ThrowsExactly<KafkaException>();
            await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
            await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        }

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task CommitAsync_SubscribedTopicDeletedAfterConsume_CommitsNothing()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Subscribe("orders");
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        cluster.DeleteTopic("orders");
        await consumer.CommitAsync();

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    public async Task CloseAsync_AssignedTopicDeletedWithAutoCommit_DoesNotThrow()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "first");
        await producer.ProduceAsync("orders", "key", "second");
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Auto);
        consumer.Assign(new TopicPartition("orders", 0));
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        cluster.DeleteTopic("orders");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CloseAsync();

        await Assert.That(cluster.GetGroupOffsets(Group)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendOffsetsToTransactionAsync_MissingPartition_ThrowsAndKeepsOthers(bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreateTopics);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await AssertTimeoutAsync(transaction, [s_missingPartition]);
        await AssertTimeoutAsync(transaction, [new TopicPartitionOffset("bad name!", 0, 1)]);
        await AssertTimeoutAsync(transaction, [s_existing, s_missingPartition]);
        await transaction.CommitAsync();

        await AssertOnlyExistingOffsetAsync(cluster);
    }

    [Test]
    public async Task SendOffsetsToTransactionAsync_MissingTopicWithoutAutoCreate_ThrowsAndKeepsOthers()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await AssertTimeoutAsync(transaction, [s_missingTopic, s_existing]);
        await transaction.CommitAsync();

        await AssertOnlyExistingOffsetAsync(cluster);
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }

    [Test]
    public async Task SendOffsetsToTransactionAsync_MissingTopicWithAutoCreate_CreatesTopic()
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreateTopics: true);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await transaction.SendOffsetsToTransactionAsync([s_missingTopic], Group);
        await transaction.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, new TopicPartition("missing", 0))).IsEqualTo(1L);
        await Assert.That(cluster.ListTopics()).Contains("missing");
    }

    private static async Task AssertTimeoutAsync(
        ITransaction<string, string> transaction, TopicPartitionOffset[] offsets)
    {
        KafkaTimeoutException? error = await Assert.That(async () =>
            await transaction.SendOffsetsToTransactionAsync(offsets, Group)).Throws<KafkaTimeoutException>();
        await Assert.That(error!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(error.ErrorCode).IsNull();
        await Assert.That(error.IsRetriable).IsFalse();
    }

    private static async Task AssertOnlyExistingOffsetAsync(InMemoryKafkaCluster cluster)
    {
        IReadOnlyDictionary<TopicPartition, long> offsets = cluster.GetGroupOffsets(Group);
        await Assert.That(offsets).Count().IsEqualTo(1);
        await Assert.That(offsets[new TopicPartition("orders", 0)]).IsEqualTo(1L);
    }

    private static InMemoryKafkaCluster CreateCluster(bool autoCreateTopics = false)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreateTopics });
        cluster.CreateTopic("orders");
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster, OffsetCommitMode commitMode = OffsetCommitMode.Manual)
    {
        return new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = Group,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = commitMode
        });
    }
}
