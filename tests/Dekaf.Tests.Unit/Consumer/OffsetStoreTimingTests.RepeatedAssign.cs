using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A partition that stays assigned keeps its fetched records: the fetch position is already after them.
/// </summary>
public sealed partial class OffsetStoreTimingTests
{
    private static readonly TopicPartition s_kept = new(Topic, 0);
    private static readonly TopicPartition s_other = new(Topic, 1);

    [Test]
    [MatrixDataSource]
    public async Task Assign_PartitionStaysAssigned_ContinuesAfterTheLastReturnedRecord(
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix(false, true)] bool addPartition,
        [Matrix(false, true)] bool paused)
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(commitMode);
        EnqueueBufferedFetches(consumer, [BufferedFetch(0, 0, 3), BufferedFetch(0, 3, 2)]);
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5)))!.Value.Offset).IsEqualTo(0);
        if (paused)
        {
            consumer.Pause(s_kept);
        }

        consumer.Assign(addPartition ? [s_kept, s_other] : [s_kept]);
        GetFetchPositions(consumer)[s_other] = 0;
        MarkManualAssignmentCurrent(consumer);

        await Assert.That(consumer.Paused.Contains(s_kept)).IsEqualTo(paused);
        await Assert.That(consumer.GetPosition(s_kept)).IsEqualTo(1);
        consumer.Resume(s_kept);
        await Assert.That(await ReadOffsetsAsync(consumer, 4)).IsEquivalentTo(new long[] { 1, 2, 3, 4 });
    }

    [Test]
    public async Task Assign_RemovedPartition_DiscardsOnlyItsRecords()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(
            BufferedFetch(1, 0, 2), BufferedFetch(0, 0, 2), BufferedFetch(1, 2, 2));

        consumer.Assign(s_kept);
        MarkManualAssignmentCurrent(consumer);

        await Assert.That(GetPendingFetches(consumer).Select(fetch => fetch.TopicPartition).ToArray())
            .IsEquivalentTo(new[] { s_kept });
        await Assert.That(GetFetchPositions(consumer).ContainsKey(s_other)).IsFalse();
        await Assert.That(await ReadOffsetsAsync(consumer, 2)).IsEquivalentTo(new long[] { 0, 1 });
    }

    [Test]
    [MatrixDataSource]
    public async Task RemovedPausedPartition_KeepsNoPositionOrStoredOffset(
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix(false, true)] bool incremental)
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(commitMode);
        EnqueueBufferedFetches(consumer, [BufferedFetch(1, 0, 3), BufferedFetch(0, 0, 2)]);
        await Assert.That(await ReadOffsetsAsync(consumer, 2)).IsEquivalentTo(new long[] { 0, 1 });
        // No read follows the pause, so the removal is the first to set the partition's fetch aside.
        consumer.Pause(s_other);

        if (incremental)
        {
            consumer.IncrementalUnassign([s_other]);
        }
        else
        {
            consumer.Assign(s_kept);
        }

        MarkManualAssignmentCurrent(consumer);

        await Assert.That(consumer.Paused.Contains(s_other)).IsFalse();
        await Assert.That(GetPositions(consumer).ContainsKey(s_other)).IsFalse();
        await Assert.That(GetFetchPositions(consumer).ContainsKey(s_other)).IsFalse();
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(s_other)).IsFalse();
        await Assert.That(await ReadOffsetsAsync(consumer, 2)).IsEquivalentTo(new long[] { 0, 1 });
    }

    [Test]
    [MatrixDataSource]
    [Timeout(30_000)]
    public async Task Assign_InsideAStream_ContinuesTheStream(
        [Matrix(false, true)] bool pause,
        [Matrix(false, true)] bool resume,
        CancellationToken cancellationToken)
    {
        // The other partition's fetch is the one that follows when the paused one is set aside.
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(
            BufferedFetch(0, 0, 3), BufferedFetch(1, 0, 2));
        var removed = new TopicPartition(Topic, 2);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 2, 0)]);
        MarkManualAssignmentCurrent(consumer);
        var records = new List<(int Partition, long Offset)>();

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken))
        {
            records.Add((record.Partition, record.Offset));
            if (records.Count == 1)
            {
                if (pause)
                {
                    consumer.Pause(s_kept);
                }

                consumer.Assign(s_kept, s_other);
                MarkManualAssignmentCurrent(consumer);
                if (resume)
                {
                    consumer.Resume(s_kept);
                }
            }

            if (records.Count == 3 && pause && !resume)
            {
                consumer.Resume(s_kept);
            }

            if (records.Count == 5)
            {
                break;
            }
        }

        await Assert.That(consumer.Assignment.Contains(removed)).IsFalse();
        await Assert.That(records.Where(static record => record.Partition == 0).Select(static record => record.Offset).ToArray())
            .IsEquivalentTo(new long[] { 0, 1, 2 });
        await Assert.That(records.Where(static record => record.Partition == 1).Select(static record => record.Offset).ToArray())
            .IsEquivalentTo(new long[] { 0, 1 });
    }

    private static async Task<long[]> ReadOffsetsAsync(KafkaConsumer<string, string> consumer, int count)
    {
        long[] offsets = new long[count];
        for (int i = 0; i < count; i++)
        {
            offsets[i] = (await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5)))!.Value.Offset;
        }

        return offsets;
    }
}
