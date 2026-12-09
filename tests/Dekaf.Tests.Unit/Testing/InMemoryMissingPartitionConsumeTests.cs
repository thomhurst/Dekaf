using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// MissingPartitionConsumerTests pins the same errors for the real consumer.
public sealed class InMemoryMissingPartitionConsumeTests
{
    private static readonly TopicPartition s_missingTopic = new("missing", 0);
    private static readonly TopicPartition s_missingPartition = new("events", 1);
    private static readonly TopicPartition s_existing = new("events", 0);

    public enum ConsumeApi
    {
        One,
        Stream,
        Batch,
        RawBatch,
        Snapshot
    }

    public static IEnumerable<(TopicPartition Partition, string? GroupId, AutoOffsetReset Reset, ErrorCode Error)> Errors()
    {
        foreach (AutoOffsetReset reset in Enum.GetValues<AutoOffsetReset>())
        {
            ErrorCode error = reset == AutoOffsetReset.None ? ErrorCode.OffsetOutOfRange : ErrorCode.LeaderNotAvailable;
            yield return (s_missingTopic, null, reset, error);
            yield return (s_missingTopic, "workers", reset, ErrorCode.UnknownTopicId);
            yield return (s_missingPartition, null, reset, error);
            yield return (s_missingPartition, "workers", reset, error);
        }
    }

    [Test]
    [MethodDataSource(nameof(Errors))]
    public async Task Consume_AssignedPartitionMissing_Throws(
        TopicPartition partition, string? groupId, AutoOffsetReset reset, ErrorCode expected)
    {
        foreach (bool autoCreateTopics in new[] { false, true })
        {
            foreach (ConsumeApi api in Enum.GetValues<ConsumeApi>())
            {
                InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics);
                await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, groupId);
                consumer.Assign(partition);

                await AssertThrowsAsync(consumer, api, expected);
                await AssertThrowsAsync(consumer, api, expected);

                await Assert.That(cluster.ContainsTopicPartition(partition)).IsFalse();
            }
        }
    }

    [Test]
    [MethodDataSource(nameof(Errors))]
    public async Task Consume_MissingPartitionPausedBesideReadableOne_Throws(
        TopicPartition partition, string? groupId, AutoOffsetReset reset, ErrorCode expected)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, groupId);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(s_existing.Topic, s_existing.Partition, 0),
            new TopicPartitionOffset(partition.Topic, partition.Partition, -1)
        ]);
        consumer.Pause(partition);

        await AssertThrowsAsync(consumer, ConsumeApi.One, expected);
        await AssertThrowsAsync(consumer, ConsumeApi.Snapshot, expected);
    }

    [Test]
    public async Task Consume_GroupMissesTopicAndPartition_ReportsTopic()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.Earliest, "workers");
        consumer.Assign(s_missingPartition, s_missingTopic);

        await AssertThrowsAsync(consumer, ConsumeApi.One, ErrorCode.UnknownTopicId);
    }

    [Test]
    [Arguments(0L, AutoOffsetReset.None)]
    [Arguments(5L, AutoOffsetReset.None)]
    [Arguments(5L, AutoOffsetReset.Earliest)]
    public async Task Consume_MissingPartitionWithStartOffset_ReturnsRecordsOfOthers(long offset, AutoOffsetReset reset)
    {
        foreach (TopicPartition partition in new[] { s_missingTopic, s_missingPartition })
        {
            InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: true);
            await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, "workers");
            consumer.IncrementalAssign([
                new TopicPartitionOffset(partition.Topic, partition.Partition, offset),
                new TopicPartitionOffset(s_existing.Topic, s_existing.Partition, 0)
            ]);

            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.Zero);
            ConsumeResult<string, string>? none = await consumer.ConsumeOneAsync(TimeSpan.Zero);

            await Assert.That(record!.Value.Topic).IsEqualTo(s_existing.Topic);
            await Assert.That(none).IsNull();
            await Assert.That(consumer.GetPosition(partition)).IsEqualTo(offset);
            await AssertThrowsAsync(consumer, ConsumeApi.Snapshot, ErrorCode.LeaderNotAvailable);
            await Assert.That(cluster.ContainsTopicPartition(partition)).IsFalse();
        }
    }

    [Test]
    [Arguments(-2L)]
    [Arguments(-1L)]
    [Arguments(0L)]
    public async Task Consume_MissingPartitionAfterSeek_ReturnsNull(long offset)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.None, groupId: null);
        consumer.Assign(s_missingTopic);
        consumer.Seek(new TopicPartitionOffset(s_missingTopic.Topic, s_missingTopic.Partition, offset));

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
    }

    [Test]
    public async Task Consume_MissingPartitionAfterSeekToBeginning_ReturnsNull()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.None, groupId: null);
        consumer.Assign(s_missingTopic);
        consumer.SeekToBeginning(s_missingTopic);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
    }

    [Test]
    public async Task Consume_SubscribedTopicMissing_ReturnsNull()
    {
        foreach (AutoOffsetReset reset in new[] { AutoOffsetReset.Earliest, AutoOffsetReset.None })
        {
            InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: true);
            await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, "workers");
            consumer.Subscribe(s_missingTopic.Topic);

            await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
            await Assert.That(await consumer.ConsumeSnapshotAsync().ToListAsync()).IsEmpty();
            await Assert.That(cluster.ContainsTopicPartition(s_missingTopic)).IsFalse();
        }
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest, 0L)]
    [Arguments(AutoOffsetReset.ByDuration, 0L)]
    [Arguments(AutoOffsetReset.Latest, null)]
    public async Task Consume_TopicCreatedAfterError_StartsFromResetPolicy(AutoOffsetReset reset, long? expectedOffset)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, "workers");
        consumer.Assign(s_missingTopic);
        await AssertThrowsAsync(consumer, ConsumeApi.One, ErrorCode.UnknownTopicId);

        cluster.CreateTopic(s_missingTopic.Topic);
        await ProduceAsync(cluster, s_missingTopic.Topic);

        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(record?.Offset).IsEqualTo(expectedOffset);
    }

    [Test]
    public async Task Consume_TopicCreatedAfterError_StartsFromCommittedOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.None, "workers");
        consumer.Assign(s_missingTopic);
        await AssertThrowsAsync(consumer, ConsumeApi.One, ErrorCode.UnknownTopicId);

        cluster.CreateTopic(s_missingTopic.Topic);
        await ProduceAsync(cluster, s_missingTopic.Topic);
        await ProduceAsync(cluster, s_missingTopic.Topic);
        await consumer.CommitAsync([new TopicPartitionOffset(s_missingTopic.Topic, s_missingTopic.Partition, 1)]);

        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(record!.Value.Offset).IsEqualTo(1L);
    }

    private static async Task AssertThrowsAsync(
        InMemoryConsumer<string, string> consumer, ConsumeApi api, ErrorCode expected)
    {
        // Only a call that waits for records instead of throwing reaches the timeout.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        KafkaException? error = await Assert.That(async () =>
        {
            switch (api)
            {
                case ConsumeApi.One:
                    await consumer.ConsumeOneAsync(TimeSpan.Zero, timeout.Token);
                    break;
                case ConsumeApi.Stream:
                    await consumer.ConsumeAsync(timeout.Token).GetAsyncEnumerator(timeout.Token).MoveNextAsync();
                    break;
                case ConsumeApi.Batch:
                    await consumer.ConsumeBatchAsync(timeout.Token).GetAsyncEnumerator(timeout.Token).MoveNextAsync();
                    break;
                case ConsumeApi.RawBatch:
                    await consumer.ConsumeRawBatchAsync(timeout.Token).GetAsyncEnumerator(timeout.Token).MoveNextAsync();
                    break;
                default:
                    await consumer.ConsumeSnapshotAsync(timeout.Token).GetAsyncEnumerator(timeout.Token).MoveNextAsync();
                    break;
            }
        }).Throws<KafkaException>();
        await Assert.That(error!.ErrorCode).IsEqualTo(expected);
        await Assert.That(error.IsRetriable).IsEqualTo(expected != ErrorCode.OffsetOutOfRange);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(bool autoCreateTopics)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreateTopics });
        cluster.CreateTopic(s_existing.Topic);
        await ProduceAsync(cluster, s_existing.Topic);
        return cluster;
    }

    private static async Task ProduceAsync(InMemoryKafkaCluster cluster, string topic)
    {
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(topic, "key", "value");
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster, AutoOffsetReset reset, string? groupId)
    {
        return new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = groupId,
            AutoOffsetReset = reset,
            AutoOffsetResetDuration = reset == AutoOffsetReset.ByDuration ? TimeSpan.FromHours(1) : null
        });
    }
}
