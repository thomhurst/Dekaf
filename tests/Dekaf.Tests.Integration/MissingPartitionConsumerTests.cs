using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

// InMemoryMissingPartitionConsumeTests and InMemoryMissingPartitionCommitTests expect the same results from the
// in-memory clients. Brokers before 4.2 take topic names instead of IDs, so a missing topic has other errors there.
[Category("Transaction")]
[SupportsKafka(420)]
public sealed class MissingPartitionConsumerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int MissingPartition = 9;

    [Test]
    [Arguments(true, false, AutoOffsetReset.None, ErrorCode.OffsetOutOfRange)]
    [Arguments(true, true, AutoOffsetReset.Earliest, ErrorCode.UnknownTopicId)]
    [Arguments(true, true, AutoOffsetReset.None, ErrorCode.UnknownTopicId)]
    [Arguments(false, false, AutoOffsetReset.Earliest, ErrorCode.LeaderNotAvailable)]
    [Arguments(false, false, AutoOffsetReset.None, ErrorCode.OffsetOutOfRange)]
    [Arguments(false, true, AutoOffsetReset.Earliest, ErrorCode.LeaderNotAvailable)]
    [Arguments(false, true, AutoOffsetReset.None, ErrorCode.OffsetOutOfRange)]
    public async Task Consume_AssignedPartitionMissing_Throws(
        bool missingTopic, bool hasGroup, AutoOffsetReset reset, ErrorCode expected, CancellationToken cancellationToken)
    {
        TopicPartition partition = missingTopic
            ? new TopicPartition(NewMissingTopic(), 0)
            : new TopicPartition(await KafkaContainer.CreateTestTopicAsync(), MissingPartition);
        await using IKafkaConsumer<string, string> consumer = await BuildConsumerAsync(
            hasGroup ? NewGroup() : null, reset, cancellationToken);
        consumer.Assign(partition);

        KafkaException? error = await Assert.That(async () =>
            await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken)).Throws<KafkaException>();

        await Assert.That(error!.ErrorCode).IsEqualTo(expected);
    }

    [Test]
    public async Task Consume_MissingPartitionWithStartOffset_OnlySnapshotThrows(CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> consumer = await BuildConsumerAsync(
            group: null, AutoOffsetReset.None, cancellationToken);
        consumer.IncrementalAssign([new TopicPartitionOffset(NewMissingTopic(), 0, 5)]);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(4), cancellationToken)).IsNull();
        KafkaException? error = await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in ((IBoundedKafkaConsumer<string, string>)consumer).ConsumeSnapshotAsync(cancellationToken))
            {
            }
        }).Throws<KafkaException>();
        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
    }

    [Test]
    public async Task CommitAsync_MissingPartitionOrTopic_Throws(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = NewGroup();
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await using IKafkaConsumer<string, string> consumer = await BuildConsumerAsync(
            group, AutoOffsetReset.Earliest, cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));

        KafkaException? missingTopic = await Assert.That(async () => await consumer.CommitAsync(
            [new(topic, 0, 1), new(NewMissingTopic(), 0, 1)], cancellationToken)).ThrowsExactly<KafkaException>();
        await Assert.That(missingTopic!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(await GetOffsetsAsync(admin, group, topic, cancellationToken)).IsEquivalentTo(new long?[] { null, null }, EqualityComparer<long?>.Default);

        GroupException? missingPartition = await Assert.That(async () => await consumer.CommitAsync(
            [new(topic, 0, 1), new(topic, MissingPartition, 1)], cancellationToken)).Throws<GroupException>();
        await Assert.That(missingPartition!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await GetOffsetsAsync(admin, group, topic, cancellationToken)).IsEquivalentTo(new long?[] { 1, null }, EqualityComparer<long?>.Default);
    }

    [Test]
    public async Task CommitAsync_AssignedTopicDeletedAfterConsume_Throws(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "value", cancellationToken);
        await using IKafkaConsumer<string, string> consumer = await BuildConsumerAsync(
            NewGroup(), AutoOffsetReset.Earliest, cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken)).IsNotNull();

        await admin.DeleteTopicsAsync([topic], cancellationToken: cancellationToken);

        KafkaException? error = await Assert.That(async () => await consumer.CommitAsync(cancellationToken))
            .ThrowsExactly<KafkaException>();
        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendOffsetsToTransactionAsync_PartitionMissing_ThrowsAndKeepsOthers(
        bool missingTopic, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = NewGroup();
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"missing-partition-{Guid.NewGuid():N}")
            .WithAllowAutoCreateTopics(false)
            .WithMaxBlock(TimeSpan.FromSeconds(10))
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        // The broker finds the group coordinator before the send that has to time out.
        await transaction.SendOffsetsToTransactionAsync([new(topic, 0, 1)], group, cancellationToken);

        TopicPartitionOffset missing = missingTopic ? new(NewMissingTopic(), 0, 2) : new(topic, MissingPartition, 2);
        KafkaTimeoutException? error = await Assert.That(async () =>
            await transaction.SendOffsetsToTransactionAsync([new(topic, 0, 2), missing], group, cancellationToken))
            .Throws<KafkaTimeoutException>();
        await transaction.CommitAsync(cancellationToken);

        await Assert.That(error!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(await GetOffsetsAsync(admin, group, topic, cancellationToken)).IsEquivalentTo(new long?[] { 2, null }, EqualityComparer<long?>.Default);
    }

    // The coordinator can apply a transaction after CommitAsync returns, so wait for stable offsets.
    private static async Task<long?[]> GetOffsetsAsync(
        IAdminClient admin, string group, string topic, CancellationToken cancellationToken)
    {
        TopicPartition[] partitions = [new(topic, 0), new(topic, MissingPartition)];
        ConsumerGroupOffsetsResult result = (await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [group] = new() { TopicPartitions = partitions } },
            new ListConsumerGroupOffsetsOptions { RequireStable = true },
            cancellationToken))[group];
        return [.. partitions.Select(partition => result.Offsets[partition].Offset?.Offset)];
    }

    private ValueTask<IKafkaConsumer<string, string>> BuildConsumerAsync(
        string? group, AutoOffsetReset reset, CancellationToken cancellationToken)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(reset);
        return (group is null ? builder : builder.WithGroupId(group).WithOffsetCommitMode(OffsetCommitMode.Manual))
            .BuildAsync(cancellationToken);
    }

    private static string NewMissingTopic()
    {
        return $"missing-{Guid.NewGuid():N}";
    }

    private static string NewGroup()
    {
        return $"missing-partition-{Guid.NewGuid():N}";
    }
}
