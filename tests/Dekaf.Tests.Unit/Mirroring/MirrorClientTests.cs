using Dekaf.Mirroring;

namespace Dekaf.Tests.Unit.Mirroring;

public sealed class MirrorClientTests
{
    private static readonly string[] s_heartbeatTopics = ["heartbeats", "a.heartbeats", "b.a.heartbeats", "c.heartbeats"];
    private static readonly string[] s_checkpointTopics = ["a.checkpoints.internal"];
    private static readonly string[] s_upstreamClusters = ["a", "b", "c"];

    [Test]
    public async Task RemoteConsumerOffsets_ReturnsLatestCheckpointOfTheGroup()
    {
        var source = new FakeTopicSource();
        var first = new TopicPartition("us-west.orders", 0);
        var second = new TopicPartition("us-west.orders", 2);
        var untranslated = new TopicPartition("us-west.orders", 1);
        source.AddCheckpoint(new MirrorCheckpoint("app", first, 10, 8, "m1"));
        source.AddCheckpoint(new MirrorCheckpoint("other", first, 90, 88, ""));
        source.AddCheckpoint(new MirrorCheckpoint("app", first, 20, 18, "m2"));
        source.AddCheckpoint(new MirrorCheckpoint("app", second, 30, 27, "m3"));
        source.AddCheckpoint(new MirrorCheckpoint("app", untranslated, 5, -1, ""));
        source.Topics["us-west.checkpoints.internal"].Add(new MirrorTopicRecord(0, 99, Key: [1], Value: null));
        IMirrorClient client = source.CreateClient();

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = await client.RemoteConsumerOffsetsAsync("app", "us-west");

        await Assert.That(offsets.Count).IsEqualTo(2);
        await Assert.That(offsets.ContainsKey(untranslated)).IsFalse();

        TopicPartitionOffset firstOffset = offsets[first];
        await Assert.That(firstOffset.Topic).IsEqualTo(first.Topic);
        await Assert.That(firstOffset.Partition).IsEqualTo(first.Partition);
        await Assert.That(firstOffset.Offset).IsEqualTo(18);
        await Assert.That(firstOffset.Metadata).IsEqualTo("m2");

        TopicPartitionOffset secondOffset = offsets[second];
        await Assert.That(secondOffset.Topic).IsEqualTo(second.Topic);
        await Assert.That(secondOffset.Partition).IsEqualTo(second.Partition);
        await Assert.That(secondOffset.Offset).IsEqualTo(27);
        await Assert.That(secondOffset.Metadata).IsEqualTo("m3");
    }

    [Test]
    public async Task ReadCheckpoints_ReturnsLatestPerGroupAndPartition()
    {
        var source = new FakeTopicSource();
        source.AddCheckpoint(new MirrorCheckpoint("app", new TopicPartition("us-west.orders", 0), 10, 8, ""));
        source.AddCheckpoint(new MirrorCheckpoint("app", new TopicPartition("us-west.orders", 0), 20, 18, ""));
        source.AddCheckpoint(new MirrorCheckpoint("other", new TopicPartition("us-west.orders", 0), 30, 28, ""));
        IMirrorClient client = source.CreateClient();

        IReadOnlyList<MirrorCheckpoint> checkpoints = await client.ReadCheckpointsAsync("us-west");

        await Assert.That(checkpoints.Count).IsEqualTo(2);
        await Assert.That(checkpoints.Single(c => c.ConsumerGroupId == "app").DownstreamOffset).IsEqualTo(18);
    }

    [Test]
    public async Task ReadCheckpoints_MalformedRecord_NamesTopicAndOffset()
    {
        var source = new FakeTopicSource();
        source.Topics["us-west.checkpoints.internal"] = [new MirrorTopicRecord(2, 17, [0, 9], [0, 0])];
        IMirrorClient client = source.CreateClient();

        await Assert.That(async () => await client.ReadCheckpointsAsync("us-west"))
            .Throws<MirrorRecordFormatException>()
            .WithMessageContaining("offset 17 of us-west.checkpoints.internal-2");
    }

    [Test]
    public async Task TranslateConsumerGroupOffsets_UsesOffsetSyncsOfTheTargetFlow()
    {
        var source = new FakeTopicSource();
        source.AddOffsetSync("us-east", new MirrorOffsetSync(new TopicPartition("orders", 0), 100, 40));
        source.AddOffsetSync("eu", new MirrorOffsetSync(new TopicPartition("orders", 0), 100, 900));
        source.GroupOffsets["app"] = new Dictionary<TopicPartition, long> { [new TopicPartition("orders", 0)] = 100 };
        IMirrorClient client = source.CreateClient();

        MirroredConsumerGroupOffsets result = await client.TranslateConsumerGroupOffsetsAsync("app", "us-west", "us-east");

        await Assert.That(result.Offsets[new TopicPartition("us-west.orders", 0)].Offset).IsEqualTo(40);
    }

    [Test]
    public async Task ReadOffsetSyncs_TargetHostedTopic_IsNamedAfterTheSourceCluster()
    {
        // With offset-syncs.topic.location = target, MirrorMaker 2 stores the topic on the target
        // cluster and names it after the source cluster: mm2-offset-syncs.us-west.internal.
        var target = new FakeTopicSource();
        target.AddOffsetSync("us-west", new MirrorOffsetSync(new TopicPartition("orders", 0), 100, 40));
        IMirrorClient client = target.CreateClient();

        OffsetSyncHistory history = await client.ReadOffsetSyncsAsync(otherClusterAlias: "us-west");

        await Assert.That(target.Topics.ContainsKey("mm2-offset-syncs.us-west.internal")).IsTrue();
        await Assert.That(history.Translate(new TopicPartition("orders", 0), 100).DownstreamOffset).IsEqualTo(40);
    }

    [Test]
    public async Task HeartbeatTopology_CountsHopsAndUpstreamClusters()
    {
        var source = new FakeTopicSource();
        foreach (string topic in new[] { "heartbeats", "a.heartbeats", "b.a.heartbeats", "c.heartbeats", "orders", "a.orders", "a.checkpoints.internal" })
        {
            source.Topics[topic] = [];
        }

        IMirrorClient client = source.CreateClient();

        await Assert.That(await client.HeartbeatTopicsAsync()).IsEquivalentTo(s_heartbeatTopics);
        await Assert.That(await client.CheckpointTopicsAsync()).IsEquivalentTo(s_checkpointTopics);
        await Assert.That(await client.UpstreamClustersAsync()).IsEquivalentTo(s_upstreamClusters);
        await Assert.That(await client.ReplicationHopsAsync("a")).IsEqualTo(1);
        await Assert.That(await client.ReplicationHopsAsync("b")).IsEqualTo(1);
        await Assert.That(await client.ReplicationHopsAsync("c")).IsEqualTo(1);
        await Assert.That(await client.ReplicationHopsAsync("z")).IsEqualTo(-1);
    }

    [Test]
    public async Task ReplicationHops_CountsMultiHopPaths()
    {
        var source = new FakeTopicSource();
        source.Topics["b.a.heartbeats"] = [];
        IMirrorClient client = source.CreateClient();

        await Assert.That(await client.ReplicationHopsAsync("a")).IsEqualTo(2);
        await Assert.That(await client.ReplicationHopsAsync("b")).IsEqualTo(1);
    }

    private sealed class FakeTopicSource : IMirrorTopicSource
    {
        private readonly DefaultReplicationPolicy _policy = new();

        public Dictionary<string, List<MirrorTopicRecord>> Topics
        {
            get;
        } = [];

        public Dictionary<string, IReadOnlyDictionary<TopicPartition, long>> GroupOffsets
        {
            get;
        } = [];

        public IMirrorClient CreateClient()
        {
            return new MirrorClient(this, _policy);
        }

        public void AddCheckpoint(MirrorCheckpoint checkpoint, string sourceAlias = "us-west")
        {
            Add(
                _policy.CheckpointsTopic(sourceAlias),
                MirrorRecordSerializer.SerializeCheckpointKey(checkpoint),
                MirrorRecordSerializer.SerializeCheckpointValue(checkpoint));
        }

        public void AddOffsetSync(string otherClusterAlias, MirrorOffsetSync sync)
        {
            Add(
                _policy.OffsetSyncsTopic(otherClusterAlias),
                MirrorRecordSerializer.SerializeOffsetSyncKey(sync),
                MirrorRecordSerializer.SerializeOffsetSyncValue(sync));
        }

        public ValueTask<IReadOnlyList<string>> ListTopicsAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<string>>([.. Topics.Keys]);
        }

        public ValueTask<IReadOnlyList<MirrorTopicRecord>> ReadTopicAsync(string topic, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<MirrorTopicRecord>>(Topics[topic]);
        }

        public ValueTask<IReadOnlyDictionary<TopicPartition, long>> ListConsumerGroupOffsetsAsync(
            string consumerGroupId,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(GroupOffsets[consumerGroupId]);
        }

        private void Add(string topic, byte[] key, byte[] value)
        {
            if (!Topics.TryGetValue(topic, out List<MirrorTopicRecord>? records))
            {
                records = [];
                Topics[topic] = records;
            }

            records.Add(new MirrorTopicRecord(0, records.Count, key, value));
        }
    }
}
