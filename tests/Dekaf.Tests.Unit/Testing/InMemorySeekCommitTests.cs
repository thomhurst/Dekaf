using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The offset that the in-memory consumer commits after a seek, compared with the real consumer.
/// </summary>
public sealed class InMemorySeekCommitTests
{
    private const string Group = "workers";
    private static readonly TopicPartition s_partition = new("orders", 0);

    [Test]
    [Arguments(SeekTarget.End, OffsetCommitMode.Manual, 3L)]
    [Arguments(SeekTarget.End, OffsetCommitMode.Auto, 3L)]
    [Arguments(SeekTarget.NegativeEnd, OffsetCommitMode.Manual, 3L)]
    [Arguments(SeekTarget.NegativeEnd, OffsetCommitMode.Auto, 3L)]
    public async Task SeekToEnd_ReadWithoutRecord_CommitsResolvedOffset(
        SeekTarget target,
        OffsetCommitMode commitMode,
        long expected)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using (InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, commitMode))
        {
            consumer.Assign(s_partition);
            await consumer.CommitAsync([new TopicPartitionOffset(s_partition.Topic, 0, 1)]);

            ApplySeek(consumer, target);
            await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
            await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(expected);
            if (commitMode == OffsetCommitMode.Manual)
            {
                await consumer.CommitAsync();
            }
        }

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(expected);

        await using InMemoryConsumer<string, string> next = CreateConsumer(cluster);
        next.Assign(s_partition);
        await Assert.That(await next.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
    }

    [Test]
    [Arguments(SeekTarget.Beginning)]
    [Arguments(SeekTarget.NegativeBeginning)]
    public async Task SeekToBeginning_ReadWithoutRecord_CommitsLogStartOffset(SeekTarget target)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        cluster.DeleteRecords(new Dictionary<TopicPartition, long> { [s_partition] = 3 });
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_partition);
        await consumer.CommitAsync([new TopicPartitionOffset(s_partition.Topic, 0, 1)]);

        ApplySeek(consumer, target);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(3L);
    }

    [Test]
    public async Task SeekToBeginning_RecordsDeletedBeforeRead_CommitsNewLogStartOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_partition);

        consumer.SeekToBeginning(s_partition);
        cluster.DeleteRecords(new Dictionary<TopicPartition, long> { [s_partition] = 3 });
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(3L);
    }

    [Test]
    public async Task SeekToEnd_SnapshotWithoutRecord_CommitsResolvedOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_partition);

        consumer.SeekToEnd(s_partition);
        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeSnapshotAsync())
        {
            Assert.Fail("The snapshot has no records after a seek to the end.");
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(3L);
    }

    [Test]
    [MatrixDataSource]
    public async Task Seek_WithoutRead_KeepsCommittedOffset(
        [Matrix] SeekTarget target,
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix(true, false)] bool hasCommittedOffset)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using (InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, commitMode))
        {
            consumer.Assign(s_partition);
            if (hasCommittedOffset)
            {
                await consumer.CommitAsync([new TopicPartitionOffset(s_partition.Topic, 0, 2)]);
            }

            // The seek also replaces an offset that was stored but not committed.
            consumer.StoreOffset(new TopicPartitionOffset(s_partition.Topic, 0, 1));
            ApplySeek(consumer, target);
            if (commitMode == OffsetCommitMode.Manual)
            {
                await consumer.CommitAsync();
                await Assert.That(await consumer.GetCommittedOffsetAsync(s_partition))
                    .IsEqualTo(hasCommittedOffset ? 2L : null);
            }
        }

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(hasCommittedOffset ? 2L : null);
    }

    [Test]
    [Arguments(SeekTarget.Beginning, 0L)]
    [Arguments(SeekTarget.NegativeBeginning, 0L)]
    [Arguments(SeekTarget.OutOfRange, 0L)]
    [Arguments(SeekTarget.End, null)]
    [Arguments(SeekTarget.NegativeEnd, null)]
    public async Task Seek_ReadsFromTarget(SeekTarget target, long? expectedOffset)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_partition);
        await consumer.CommitAsync([new TopicPartitionOffset(s_partition.Topic, 0, 2)]);

        ApplySeek(consumer, target);
        await consumer.CommitAsync();
        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(record?.Offset).IsEqualTo(expectedOffset);
    }

    [Test]
    public async Task Seek_OutOfRange_ResetWithoutRecord_KeepsCommittedOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, autoOffsetReset: AutoOffsetReset.Latest);
        consumer.Assign(s_partition);
        await consumer.CommitAsync([new TopicPartitionOffset(s_partition.Topic, 0, 2)]);

        ApplySeek(consumer, SeekTarget.OutOfRange);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();

        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(3L);
        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(2L);
    }

    [Test]
    [Arguments(SeekTarget.End)]
    [Arguments(SeekTarget.NegativeEnd)]
    public async Task SeekToEnd_ApplicationStoresOffsets_CommitsOnlyStoredOffset(SeekTarget target)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, enableAutoOffsetStore: false);
        consumer.Assign(s_partition);
        consumer.StoreOffset(new TopicPartitionOffset(s_partition.Topic, 0, 1));

        ApplySeek(consumer, target);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(1L);
    }

    [Test]
    public async Task SeekToEnd_PausedPartition_IsCommittedOnlyAfterResume()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(recordCount: 3);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        consumer.Assign(s_partition);
        consumer.Pause(s_partition);
        consumer.SeekToEnd(s_partition);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsNull();

        consumer.Resume(s_partition);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_partition)).IsEqualTo(3L);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(int recordCount)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < recordCount; i++)
        {
            await producer.ProduceAsync(s_partition.Topic, "key", $"value-{i}");
        }

        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        OffsetCommitMode commitMode = OffsetCommitMode.Manual,
        bool enableAutoOffsetStore = true,
        AutoOffsetReset autoOffsetReset = AutoOffsetReset.Earliest)
    {
        return new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = Group,
                AutoOffsetReset = autoOffsetReset,
                OffsetCommitMode = commitMode,
                EnableAutoOffsetStore = enableAutoOffsetStore
            });
    }

    private static void ApplySeek(InMemoryConsumer<string, string> consumer, SeekTarget target)
    {
        switch (target)
        {
            case SeekTarget.Beginning:
                consumer.SeekToBeginning(s_partition);
                break;
            case SeekTarget.End:
                consumer.SeekToEnd(s_partition);
                break;
            case SeekTarget.NegativeEnd:
                consumer.Seek(new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, -1));
                break;
            case SeekTarget.NegativeBeginning:
                consumer.Seek(new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, -2));
                break;
            case SeekTarget.OutOfRange:
                consumer.Seek(new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, -5));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }
    }

    public enum SeekTarget
    {
        Beginning,
        End,
        NegativeEnd,
        NegativeBeginning,
        OutOfRange
    }
}
