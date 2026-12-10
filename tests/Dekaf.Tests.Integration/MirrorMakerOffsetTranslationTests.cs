using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Mirroring;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Translates consumer group offsets across a real MirrorMaker 2 replication flow. A fresh topic is
/// replicated record for record, so a record's target offset equals its source offset and its value
/// names that offset: a consumer that resumes on the target cluster can be checked for skipped records.
/// </summary>
[Category("Mirroring")]
[Timeout(300_000)]
[ClassDataSource<MirrorMakerClusters>(Shared = SharedType.PerClass)]
public sealed class MirrorMakerOffsetTranslationTests(MirrorMakerClusters clusters)
{
    private static readonly TimeSpan s_replicationTimeout = TimeSpan.FromSeconds(150);

    [Test]
    public async Task Failover_CheckpointsResumeTheGroupOnTheTargetWithoutSkippingRecords(CancellationToken cancellationToken)
    {
        string topic = $"mirror-orders-{Guid.NewGuid():N}";
        string group = $"mirror-app-{Guid.NewGuid():N}";
        string remoteTopic = $"{MirrorMakerClusters.SourceAlias}.{topic}";
        var partition = new TopicPartition(topic, 0);
        await using KafkaClient source = Kafka.Connect(clusters.SourceBootstrapServers);
        IMirrorClient sourceMirror = source.CreateMirrorClient();
        await CreateTopicAsync(clusters.SourceBootstrapServers, topic, partitions: 1, cancellationToken);

        // MirrorMaker 2 can drop offset syncs under load and translates nothing before its oldest
        // one. Wait for a sync just before the committed offset so that a checkpoint exists.
        await ProduceAsync(partition, firstOffset: 0, count: 60, cancellationToken);
        await WaitForOffsetSyncAsync(sourceMirror, [partition], 59, cancellationToken);
        await ProduceAsync(partition, firstOffset: 60, count: 40, cancellationToken);
        await CommitAsync(clusters.SourceBootstrapServers, group, [new TopicPartitionOffset(topic, 0, 60)], cancellationToken);
        await WaitForEndOffsetAsync(clusters.TargetBootstrapServers, new TopicPartition(remoteTopic, 0), 100, cancellationToken);

        await using KafkaClient target = Kafka.Connect(clusters.TargetBootstrapServers);
        IMirrorClient targetMirror = target.CreateMirrorClient();
        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = await WaitForAsync(
            async ct =>
            {
                try
                {
                    return await targetMirror.RemoteConsumerOffsetsAsync(group, MirrorMakerClusters.SourceAlias, ct);
                }
                catch (KafkaException exception) when (exception.ErrorCode == Protocol.ErrorCode.UnknownTopicOrPartition)
                {
                    // MirrorMaker 2 creates the checkpoints topic when it first emits checkpoints.
                    return new Dictionary<TopicPartition, TopicPartitionOffset>();
                }
            },
            result => result.ContainsKey(new TopicPartition(remoteTopic, 0)),
            "a checkpoint for the group",
            cancellationToken);

        long translated = offsets[new TopicPartition(remoteTopic, 0)].Offset;
        await Assert.That(translated).IsBetween(0, 60);

        // Migrate the group, then start a consumer of the group on the target cluster.
        await CommitAsync(clusters.TargetBootstrapServers, group, offsets.Values, cancellationToken);
        await using IKafkaConsumer<string, string> consumer = await target.CreateConsumer<string, string>(group)
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(remoteTopic);
        ConsumeResult<string, string> first = await ConsumeFirstAsync(consumer, cancellationToken);

        await Assert.That(first.Offset).IsEqualTo(translated);
        await Assert.That(first.Value).IsEqualTo($"0-{translated}");
    }

    [Test]
    public async Task PlannedMigration_OffsetSyncsTranslateEveryPartitionToTheNearestPrecedingSync(CancellationToken cancellationToken)
    {
        string topic = $"mirror-payments-{Guid.NewGuid():N}";
        string group = $"mirror-billing-{Guid.NewGuid():N}";
        string remoteTopic = $"{MirrorMakerClusters.SourceAlias}.{topic}";
        var partition0 = new TopicPartition(topic, 0);
        var partition1 = new TopicPartition(topic, 1);
        await using KafkaClient source = Kafka.Connect(clusters.SourceBootstrapServers);
        IMirrorClient sourceMirror = source.CreateMirrorClient();
        await CreateTopicAsync(clusters.SourceBootstrapServers, topic, partitions: 2, cancellationToken);

        // Partition 0 gets a sync at 29 at the latest, and every later sync is at 30 or after,
        // so offset 30 translates to exactly 30: through a sync at 30, or one past the sync at 29.
        await ProduceAsync(partition0, firstOffset: 0, count: 30, cancellationToken);
        await WaitForOffsetSyncAsync(sourceMirror, [partition0], 29, cancellationToken);
        await ProduceAsync(partition0, firstOffset: 30, count: 20, cancellationToken);
        await ProduceAsync(partition1, firstOffset: 0, count: 50, cancellationToken);
        await CommitAsync(
            clusters.SourceBootstrapServers,
            group,
            [new TopicPartitionOffset(topic, 0, 30), new TopicPartitionOffset(topic, 1, 50)],
            cancellationToken);

        // MirrorMaker 2 writes the offset sync of the last replicated record on its next commit.
        OffsetSyncHistory history = await WaitForOffsetSyncAsync(sourceMirror, [partition0, partition1], 49, cancellationToken);

        // The topic is replicated record for record, so every real offset sync maps an offset onto itself.
        foreach (TopicPartition partition in new[] { partition0, partition1 })
        {
            await Assert.That(history.TryGetLatest(partition, out MirrorOffsetSync latest)).IsTrue();
            await Assert.That(latest.DownstreamOffset).IsEqualTo(latest.UpstreamOffset);
        }

        MirroredConsumerGroupOffsets result = await sourceMirror.TranslateConsumerGroupOffsetsAsync(
            group, MirrorMakerClusters.SourceAlias, MirrorMakerClusters.TargetAlias, cancellationToken);

        await Assert.That(result.Untranslated).IsEmpty();
        await Assert.That(result.Offsets[new TopicPartition(remoteTopic, 0)].Offset).IsEqualTo(30);

        // The group is at the end of partition 1, one past the last sync: it resumes at the end.
        await Assert.That(result.Offsets[new TopicPartition(remoteTopic, 1)].Offset).IsEqualTo(50);

        // Seek a consumer without a group to the translated offset.
        await using KafkaClient target = Kafka.Connect(clusters.TargetBootstrapServers);
        await using IKafkaConsumer<string, string> consumer = await target.CreateConsumer<string, string>().BuildAsync(cancellationToken);
        consumer.IncrementalAssign([result.Offsets[new TopicPartition(remoteTopic, 0)]]);
        ConsumeResult<string, string> first = await ConsumeFirstAsync(consumer, cancellationToken);

        await Assert.That(first.Offset).IsEqualTo(30);
        await Assert.That(first.Value).IsEqualTo("0-30");
    }

    [Test]
    public async Task Topology_HeartbeatsShowTheSourceClusterOneHopUpstream(CancellationToken cancellationToken)
    {
        await using KafkaClient target = Kafka.Connect(clusters.TargetBootstrapServers);
        IMirrorClient targetMirror = target.CreateMirrorClient();

        IReadOnlySet<string> upstream = await WaitForAsync(
            ct => targetMirror.UpstreamClustersAsync(ct).AsTask(),
            result => result.Contains(MirrorMakerClusters.SourceAlias),
            "the replicated source heartbeats topic",
            cancellationToken);

        await Assert.That(upstream).Contains(MirrorMakerClusters.SourceAlias);
        await Assert.That(await targetMirror.ReplicationHopsAsync(MirrorMakerClusters.SourceAlias, cancellationToken)).IsEqualTo(1);
        await Assert.That(await targetMirror.ReplicationHopsAsync("elsewhere", cancellationToken)).IsEqualTo(-1);
    }

    [Test]
    public async Task WrongAlias_ReportsTheMissingTopic(CancellationToken cancellationToken)
    {
        await using KafkaClient target = Kafka.Connect(clusters.TargetBootstrapServers);
        IMirrorClient targetMirror = target.CreateMirrorClient();

        await Assert.That(async () => await targetMirror.RemoteConsumerOffsetsAsync("mirror-any", "no-such-cluster", cancellationToken))
            .Throws<KafkaException>()
            .WithMessageContaining("no-such-cluster.checkpoints.internal");
    }

    private static async Task CreateTopicAsync(string bootstrapServers, string topic, int partitions, CancellationToken cancellationToken)
    {
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(bootstrapServers).Build();
        await admin.CreateTopicsAsync(
            [new NewTopic { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }],
            cancellationToken: cancellationToken);
    }

    private async Task ProduceAsync(TopicPartition partition, int firstOffset, int count, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(clusters.SourceBootstrapServers)
            .BuildAsync(cancellationToken);
        for (int offset = firstOffset; offset < firstOffset + count; offset++)
        {
            RecordMetadata metadata = await producer.ProduceAsync(
                new ProducerMessage<string, string>
                {
                    Topic = partition.Topic,
                    Partition = partition.Partition,
                    Key = null,
                    Value = $"{partition.Partition}-{offset}"
                },
                cancellationToken);
            if (metadata.Offset != offset)
            {
                throw new InvalidOperationException($"Expected offset {offset} but the record was written at {metadata.Offset}.");
            }
        }
    }

    private Task<OffsetSyncHistory> WaitForOffsetSyncAsync(
        IMirrorClient sourceMirror,
        TopicPartition[] partitions,
        long upstreamOffset,
        CancellationToken cancellationToken)
    {
        return WaitForAsync(
            async ct =>
            {
                try
                {
                    return await sourceMirror.ReadOffsetSyncsAsync(MirrorMakerClusters.TargetAlias, ct);
                }
                catch (KafkaException exception) when (exception.ErrorCode == Protocol.ErrorCode.UnknownTopicOrPartition)
                {
                    // MirrorMaker 2 creates the offset-syncs topic when it first replicates.
                    return new OffsetSyncHistory();
                }
            },
            history => partitions.All(partition => history.TryGetLatest(partition, out MirrorOffsetSync latest) && latest.UpstreamOffset >= upstreamOffset),
            $"offset syncs at or after offset {upstreamOffset} of {string.Join(", ", partitions)}",
            cancellationToken);
    }

    private async Task CommitAsync(
        string bootstrapServers,
        string group,
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken)
    {
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(bootstrapServers).Build();
        TopicPartitionOffset[] committed = [.. offsets];

        // A fresh cluster can take a few seconds to load the group coordinator.
        await WaitForAsync(
            async ct =>
            {
                try
                {
                    await admin.AlterConsumerGroupOffsetsAsync(group, committed, ct);
                    return true;
                }
                catch (KafkaException exception) when (exception.IsRetriable)
                {
                    return false;
                }
            },
            static done => done,
            $"the group coordinator of {group}",
            cancellationToken);
    }

    private async Task WaitForEndOffsetAsync(
        string bootstrapServers,
        TopicPartition partition,
        long endOffset,
        CancellationToken cancellationToken)
    {
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(bootstrapServers).Build();
        await WaitForAsync(
            async ct =>
            {
                try
                {
                    IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
                        [new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest }],
                        cancellationToken: ct);
                    return offsets[partition].Offset;
                }
                catch (KafkaException)
                {
                    // The replicated topic does not exist until MirrorMaker 2 creates it.
                    return -1;
                }
            },
            offset => offset >= endOffset,
            $"replication of {partition}",
            cancellationToken);
    }

    private static async Task<ConsumeResult<string, string>> ConsumeFirstAsync(
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(timeout.Token))
        {
            return result;
        }

        throw new InvalidOperationException("The consumer received no record.");
    }

    private async Task<T> WaitForAsync<T>(
        Func<CancellationToken, Task<T>> read,
        Func<T, bool> isReady,
        string description,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + s_replicationTimeout;
        while (true)
        {
            T value = await read(cancellationToken);
            if (isReady(value))
            {
                return value;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Timed out waiting for {description}. MirrorMaker 2 log tail:{Environment.NewLine}{await clusters.GetMirrorMakerLogTailAsync()}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }
}
