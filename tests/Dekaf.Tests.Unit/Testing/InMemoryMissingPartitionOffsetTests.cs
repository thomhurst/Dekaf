using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryMissingPartitionOffsetTests
{
    private static readonly TopicPartition s_missingTopic = new("missing", 0);
    private static readonly TopicPartition s_missingPartition = new("events", 1);
    private static readonly TopicPartition s_emptyPartition = new("events", 0);

    public static IEnumerable<(TopicPartition Partition, bool AutoCreateTopics)> MissingPartitions()
    {
        yield return (s_missingTopic, false);
        yield return (s_missingTopic, true);
        yield return (s_missingPartition, false);
        yield return (s_missingPartition, true);
    }

    [Test]
    [MethodDataSource(nameof(MissingPartitions))]
    public async Task QueryWatermarkOffsetsAsync_MissingPartition_Throws(TopicPartition partition, bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);

        KafkaException? error = await Assert.That(async () =>
            await consumer.QueryWatermarkOffsetsAsync(partition)).Throws<KafkaException>();

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(cluster.ContainsTopicPartition(partition)).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(MissingPartitions))]
    public async Task SeekToTailAsync_MissingPartition_Throws(TopicPartition partition, bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(partition);

        KafkaException? error = await Assert.That(async () =>
            await consumer.SeekToTailAsync(partition, 1)).Throws<KafkaException>();

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
    }

    [Test]
    [MethodDataSource(nameof(MissingPartitions))]
    public async Task ListOffsetsAsync_MissingPartition_ThrowsForEverySpec(
        TopicPartition partition,
        bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics);
        await using var admin = new InMemoryAdminClient(cluster);

        foreach (OffsetSpec spec in Enum.GetValues<OffsetSpec>())
        {
            KafkaException? error = await Assert.That(async () =>
                await admin.ListOffsetsAsync([
                    new TopicPartitionOffsetSpec { TopicPartition = s_emptyPartition, Spec = spec, Timestamp = 0 },
                    new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = spec, Timestamp = 0 }
                ])).Throws<KafkaException>();

            await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        }

        await Assert.That(cluster.ContainsTopicPartition(partition)).IsFalse();
    }

    [Test]
    public async Task ListOffsetsAsync_TopicDeletedDuringLaterPartitionFault_Throws()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([
            new NewTopic { Name = "deleted", NumPartitions = 1 },
            new NewTopic { Name = "events", NumPartitions = 1 }
        ]);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Admin, "events", 0));

        Task<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> query = admin.ListOffsetsAsync([
            new TopicPartitionOffsetSpec { TopicPartition = new TopicPartition("deleted", 0), Spec = OffsetSpec.Latest },
            new TopicPartitionOffsetSpec { TopicPartition = s_emptyPartition, Spec = OffsetSpec.Latest }
        ]).AsTask();
        await barrier.WaitUntilEnteredAsync();
        await admin.DeleteTopicsAsync(["deleted"]);
        barrier.Release();

        KafkaException? error = await Assert.That(async () => await query).Throws<KafkaException>();
        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
    }

    [Test]
    public async Task OffsetQueries_EmptyPartition_ReturnZero()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(autoCreateTopics: false);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        await using var admin = new InMemoryAdminClient(cluster);
        consumer.Assign(s_emptyPartition);

        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(s_emptyPartition);
        TopicPartitionOffset tail = await consumer.SeekToTailAsync(s_emptyPartition, 1);

        await Assert.That(watermarks).IsEqualTo(new WatermarkOffsets(0, 0));
        await Assert.That(tail.Offset).IsEqualTo(0L);
        foreach (OffsetSpec spec in new[] { OffsetSpec.Earliest, OffsetSpec.Latest })
        {
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
                [new TopicPartitionOffsetSpec { TopicPartition = s_emptyPartition, Spec = spec }]);
            await Assert.That(offsets[s_emptyPartition].Offset).IsEqualTo(0L);
        }
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(bool autoCreateTopics)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreateTopics });
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = s_emptyPartition.Topic, NumPartitions = 1 }]);
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(InMemoryKafkaCluster cluster)
    {
        return new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = "workers" });
    }
}
