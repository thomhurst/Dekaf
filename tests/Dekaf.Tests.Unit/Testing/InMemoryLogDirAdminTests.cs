using Dekaf.Admin;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected results were recorded with the real admin client against Kafka 4.4.0 (see #4761).
/// </summary>
public sealed class InMemoryLogDirAdminTests
{
    private const string LogDir = "in-memory";

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AlterReplicaLogDirs_MixedReplicas_ReportsEachResult(bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreateTopics);
        await using var admin = new InMemoryAdminClient(cluster);
        var expected = new Dictionary<TopicPartitionReplica, (string LogDir, ErrorCode Error)>
        {
            [new TopicPartitionReplica("missing", 0, 0)] = (LogDir, ErrorCode.UnknownTopicOrPartition),
            [new TopicPartitionReplica("orders", 0, 0)] = (LogDir, ErrorCode.None),
            [new TopicPartitionReplica("orders", 9, 0)] = (LogDir, ErrorCode.UnknownTopicOrPartition),
            [new TopicPartitionReplica("orders", 1, 0)] = ("/unknown", ErrorCode.LogDirNotFound),

            // The broker checks the directory before the partition.
            [new TopicPartitionReplica("missing", 1, 0)] = ("/unknown", ErrorCode.LogDirNotFound)
        };

        IReadOnlyDictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo> results =
            await admin.AlterReplicaLogDirsAsync(expected.ToDictionary(
                static item => item.Key,
                static item => item.Value.LogDir));

        await Assert.That(results).Count().IsEqualTo(expected.Count);
        foreach ((TopicPartitionReplica replica, (_, ErrorCode error)) in expected)
        {
            await Assert.That(results[replica].TopicPartitionReplica).IsEqualTo(replica);
            await Assert.That(results[replica].ErrorCode).IsEqualTo(error);
        }

        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DescribeLogDirs_MixedPartitions_OmitsMissingOnes(bool autoCreateTopics)
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreateTopics);
        await using var admin = new InMemoryAdminClient(cluster);
        var existing = new TopicPartition("orders", 1);

        IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>> results =
            await admin.DescribeLogDirsAsync([0], [new TopicPartition("missing", 0), existing, new TopicPartition("orders", 9)]);

        await Assert.That(results[0][LogDir].ReplicaInfos.Keys).IsEquivalentTo([existing]);
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments("orders", 9)]
    public async Task DescribeLogDirs_OnlyMissingPartition_ReturnsDirectoryWithoutReplicas(string topic, int partition)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster(autoCreateTopics: true));

        IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>> results =
            await admin.DescribeLogDirsAsync([0], [new TopicPartition(topic, partition)]);

        await Assert.That(results[0].Keys).IsEquivalentTo([LogDir]);
        await Assert.That(results[0][LogDir].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[0][LogDir].ReplicaInfos).IsEmpty();
    }

    private static InMemoryKafkaCluster CreateCluster(bool autoCreateTopics)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreateTopics });
        cluster.CreateTopic("orders", 2);
        return cluster;
    }
}
