using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public class AcknowledgementTrackerTests
{
    [Test]
    public async Task Flush_DoesNotBorrowOrClearOutstandingPollContainers()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 10, 12);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> poll = tracker.FlushForPoll();
        tracker.TrackDeliveredRecords(partition, 20, 22);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> owned = tracker.Flush();
        tracker.ReturnPollBatches(owned);
        await Assert.That(poll[partition][0].FirstOffset).IsEqualTo(10);
        tracker.ReturnPollBatches(poll);
        tracker.TrackDeliveredRecords(partition, 30, 32);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> nextPoll = tracker.FlushForPoll();
        tracker.ReturnPollBatches(nextPoll);
        await Assert.That(owned[partition][0].FirstOffset).IsEqualTo(20);
        await Assert.That(owned[partition][0].LastOffset).IsEqualTo(22);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TrackDeliveredRecord_AfterFlushReusesPooledPartition_KeepsPartitionsApart(bool forPoll)
    {
        var tracker = new AcknowledgementTracker();
        var first = new AcquiredPartition(new TopicPartition("topic", 0), null);
        var second = new AcquiredPartition(new TopicPartition("topic", 1), null);
        tracker.TrackDeliveredRecord(first, 10);
        tracker.TrackDeliveredRecord(first, 11);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = forPoll ? tracker.FlushForPoll() : tracker.Flush();
        await Assert.That(flushed[first.Partition][0].LastOffset).IsEqualTo(11);
        tracker.ReturnPollBatches(flushed);

        // The second partition rents the first one's pooled state; the first must not append to it.
        tracker.TrackDeliveredRecord(second, 20);
        tracker.TrackDeliveredRecord(first, 12);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> next = tracker.Flush();

        await Assert.That(next[second.Partition].Count).IsEqualTo(1);
        await Assert.That(next[second.Partition][0].FirstOffset).IsEqualTo(20);
        await Assert.That(next[second.Partition][0].LastOffset).IsEqualTo(20);
        await Assert.That(next[first.Partition].Count).IsEqualTo(1);
        await Assert.That(next[first.Partition][0].FirstOffset).IsEqualTo(12);
        await Assert.That(next[first.Partition][0].LastOffset).IsEqualTo(12);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReleaseUndeliveredRecords_KeepsGapsAndCloseFlushDoesNotReleaseThem(bool releaseFirst)
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        if (releaseFirst)
        {
            tracker.ReleaseUndeliveredRecords(partition, 10, 19);
        }

        tracker.TrackGapRecords(partition, 12, 13);
        tracker.TrackGapRecords(partition, 16, 16);
        tracker.TrackDeliveredRecords(partition, 20, 20);
        if (!releaseFirst)
        {
            tracker.ReleaseUndeliveredRecords(partition, 10, 19);
        }

        List<AcknowledgementBatchData> batches = tracker.Flush(releaseImplicit: true)[partition];

        var types = new Dictionary<long, byte>();
        foreach (AcknowledgementBatchData batch in batches)
        {
            for (long offset = batch.FirstOffset; offset <= batch.LastOffset; offset++)
            {
                types.Add(offset, batch.GetAcknowledgeType(checked((int)(offset - batch.FirstOffset))));
            }
        }

        byte gap = (byte)AcknowledgeType.Gap;
        byte release = (byte)AcknowledgeType.Release;
        await Assert.That(types).IsEquivalentTo(new Dictionary<long, byte>
        {
            [10] = release,
            [11] = release,
            [12] = gap,
            [13] = gap,
            [14] = release,
            [15] = release,
            [16] = gap,
            [17] = release,
            [18] = release,
            [19] = release,
            [20] = release
        });
    }

    [Test]
    public async Task TrackGapRecords_FlushesSingleTypeGapBatch()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackGapRecords(partition, 100, 1_000_099);

        AcknowledgementBatchData batch = tracker.Flush()[partition].Single();

        await Assert.That(batch.FirstOffset).IsEqualTo(100);
        await Assert.That(batch.LastOffset).IsEqualTo(1_000_099);
        await Assert.That(batch.AcknowledgeTypes.Length).IsEqualTo(1);
        await Assert.That(batch.IsGapOnly).IsTrue();
        await Assert.That(batch.PublicAcknowledgeTypes).IsNotSameReferenceAs(batch.AcknowledgeTypes);
    }

    [Test]
    public async Task TrackGapRecords_AdjacentDeliveries_KeepGapBatchSingleType()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        // The parser queues gaps before the records around them are delivered.
        tracker.TrackGapRecords(partition, 1, 1_000_000);
        tracker.TrackDeliveredRecords(partition, 0, 0);
        tracker.TrackDeliveredRecords(partition, 1_000_001, 1_000_001);

        List<AcknowledgementBatchData> batches = tracker.Flush()[partition];

        await Assert.That(batches.Count).IsEqualTo(3);
        await Assert.That(batches[0].FirstOffset).IsEqualTo(0);
        await Assert.That(batches[0].LastOffset).IsEqualTo(0);
        await Assert.That(batches[0].GetAcknowledgeType(0)).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(batches[1].FirstOffset).IsEqualTo(1);
        await Assert.That(batches[1].LastOffset).IsEqualTo(1_000_000);
        await Assert.That(batches[1].IsGapOnly).IsTrue();
        await Assert.That(batches[2].FirstOffset).IsEqualTo(1_000_001);
        await Assert.That(batches[2].LastOffset).IsEqualTo(1_000_001);
        await Assert.That(batches[2].GetAcknowledgeType(0)).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task RequeueAcks_GapBatch_MergesWithLaterGapsWithoutExpanding()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackGapRecords(partition, 1, 1_000_000);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> failed = tracker.Flush();
        tracker.TrackGapRecords(partition, 999_999, 1_000_005);

        tracker.RequeueAcks(failed);
        AcknowledgementBatchData batch = tracker.Flush()[partition].Single();

        await Assert.That(batch.FirstOffset).IsEqualTo(1);
        await Assert.That(batch.LastOffset).IsEqualTo(1_000_005);
        await Assert.That(batch.IsGapOnly).IsTrue();
    }

    [Test]
    public async Task TrackGapRecords_InterleavedWithLaterDeliveries_FlushesOrderedDispositions()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        // A transactional poll: every 4-record batch is followed by a COMMIT marker. The
        // markers are queued while parsing, before any record is delivered.
        const int Batches = 64;
        for (int batch = 0; batch < Batches; batch++)
        {
            tracker.TrackGapRecords(partition, batch * 5 + 4, batch * 5 + 4);
        }

        for (int batch = 0; batch < Batches; batch++)
        {
            for (int record = 0; record < 4; record++)
            {
                tracker.TrackDeliveredRecords(partition, batch * 5 + record, batch * 5 + record);
            }
        }

        List<AcknowledgementBatchData> batches = tracker.Flush()[partition];

        long next = 0L;
        foreach (AcknowledgementBatchData batch in batches)
        {
            await Assert.That(batch.FirstOffset).IsEqualTo(next);
            for (long offset = batch.FirstOffset; offset <= batch.LastOffset; offset++)
            {
                AcknowledgeType expected = offset % 5 == 4 ? AcknowledgeType.Gap : AcknowledgeType.Accept;
                await Assert.That(batch.GetAcknowledgeType(checked((int)(offset - batch.FirstOffset))))
                    .IsEqualTo((byte)expected);
            }

            next = batch.LastOffset + 1;
        }

        await Assert.That(next).IsEqualTo(Batches * 5L);
    }

    [Test]
    public async Task ExplicitAcknowledgements_AroundManyGaps_FlushOrderedDispositions()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        // Markers split the delivered offsets into one range per producer batch. Explicit
        // outcomes land inside those ranges, inside a gap, and outside every range.
        const int Batches = 64;
        for (int batch = 0; batch < Batches; batch++)
        {
            tracker.TrackGapRecords(partition, batch * 5 + 4, batch * 5 + 4);
        }

        tracker.TrackGapRecords(partition, 1_000, 1_000_000);
        for (int batch = 0; batch < Batches; batch++)
        {
            for (int record = 0; record < 4; record++)
            {
                tracker.TrackDeliveredRecords(partition, batch * 5 + record, batch * 5 + record);
            }
        }

        for (long offset = 0L; offset < Batches * 5; offset++)
        {
            if (offset % 5 != 4)
            {
                tracker.Acknowledge(partition, offset, offset % 3 == 0 ? AcknowledgeType.Reject : AcknowledgeType.Accept);
            }
        }

        tracker.Acknowledge(partition, 500_000, AcknowledgeType.Release, requireTracked: false);
        tracker.Acknowledge(partition, 2_000_000, AcknowledgeType.Release, requireTracked: false);
        tracker.Acknowledge(partition, 2_000_001, AcknowledgeType.Reject, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[partition];

        var types = new Dictionary<long, byte>();
        long previousLast = long.MinValue;
        foreach (AcknowledgementBatchData batch in batches)
        {
            await Assert.That(batch.FirstOffset).IsGreaterThan(previousLast);
            previousLast = batch.LastOffset;
            if (batch.FirstOffset >= 1_000 && batch.LastOffset < 2_000_000)
            {
                continue;
            }

            for (long offset = batch.FirstOffset; offset <= batch.LastOffset; offset++)
            {
                types.Add(offset, batch.GetAcknowledgeType(checked((int)(offset - batch.FirstOffset))));
            }
        }

        for (long offset = 0L; offset < Batches * 5; offset++)
        {
            AcknowledgeType expected = offset % 5 == 4 ? AcknowledgeType.Gap
                : offset % 3 == 0 ? AcknowledgeType.Reject : AcknowledgeType.Accept;
            await Assert.That(types[offset]).IsEqualTo((byte)expected);
        }

        await Assert.That(types[2_000_000]).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(types[2_000_001]).IsEqualTo((byte)AcknowledgeType.Reject);

        AcknowledgementBatchData hole = batches.Single(static batch => batch.FirstOffset == 1_000);
        await Assert.That(hole.LastOffset).IsEqualTo(1_000_000);
        await Assert.That(hole.GetAcknowledgeType(499_000)).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(hole.GetAcknowledgeType(0)).IsEqualTo((byte)AcknowledgeType.Gap);
    }

    [Test]
    public async Task FlushForPoll_DoesNotReuseAnOutstandingSnapshot()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 10, 12);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> first = tracker.FlushForPoll();
        tracker.TrackDeliveredRecords(partition, 20, 22);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> second = tracker.FlushForPoll();
        tracker.ReturnPollBatches(second);
        await Assert.That(first[partition][0].FirstOffset).IsEqualTo(10);
        tracker.ReturnPollBatches(first);
        await Assert.That(second[partition][0].FirstOffset).IsEqualTo(20);
    }

    [Test]
    public async Task FlushForPoll_MaterializationFailureReturnsTemporaryContainers()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 0, 1);
        tracker.TrackDeliveredRecords(new("topic", 1), 0, long.MaxValue);
        // A uniform range stays one byte; an outcome inside it needs per-offset storage.
        tracker.Acknowledge(new("topic", 1), 5, AcknowledgeType.Reject);
        await Assert.That(() => tracker.FlushForPoll()).Throws<OverflowException>();
        await Assert.That(tracker.HasPending).IsFalse();
        tracker.TrackDeliveredRecords(partition, 20, 22);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> snapshot = tracker.FlushForPoll();
        await Assert.That(snapshot.Count).IsEqualTo(1);
        await Assert.That(snapshot[partition][0].FirstOffset).IsEqualTo(20);
        tracker.ReturnPollBatches(snapshot);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept)]
    [Arguments(AcknowledgeType.Reject)]
    [Arguments(AcknowledgeType.Renew)]
    public async Task ReleaseRange_RetryPreservesEveryOffsetAndNewExplicitOutcome(AcknowledgeType outcome)
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.ReleaseUndeliveredRecords(partition, 100, 227);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> submitted = tracker.Flush();
        AcknowledgementBatchData release = submitted[partition][0];
        await Assert.That(release.AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
        await Assert.That(release.FirstOffset).IsEqualTo(100);
        await Assert.That(release.LastOffset).IsEqualTo(227);

        tracker.Acknowledge(partition, 150, outcome, requireTracked: false);
        tracker.RequeueAcks(submitted);
        List<AcknowledgementBatchData> retried = tracker.Flush()[partition];
        var offsets = new ShareAcknowledgedOffsets(retried);
        await Assert.That(offsets.Length).IsEqualTo(128);
        foreach (AcknowledgementBatchData batch in retried)
        {
            for (int index = 0; index < batch.OffsetCount; index++)
            {
                await Assert.That(batch.GetAcknowledgeType(index)).IsEqualTo(
                    (byte)(batch.FirstOffset + index == 150 ? outcome : AcknowledgeType.Release));
            }
        }

        await Assert.That(release.AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
    }

    [Test]
    [Arguments(1)]
    [Arguments(64)]
    public async Task Flush_ReusedStateDoesNotChangePreviousBatchesOrCarryExplicitOutcomes(int partitionCount)
    {
        var tracker = new AcknowledgementTracker();
        var first = new TopicPartition("first", 0);
        var second = new TopicPartition("second", 1);
        tracker.TrackDeliveredRecords(first, 10, 12);
        tracker.Acknowledge(first, 11, AcknowledgeType.Reject);
        for (int index = 1; index < partitionCount; index++)
        {
            tracker.TrackDeliveredRecords(new TopicPartition("first", index), 10, 12);
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> original = tracker.Flush();

        tracker.TrackDeliveredRecords(second, 40, 42);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> released = tracker.Flush(releaseImplicit: true);
        tracker.TrackDeliveredRecords(first, 50, 50);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> final = tracker.Flush();

        await Assert.That(original.Count).IsEqualTo(partitionCount);
        await Assert.That(original[first][0].FirstOffset).IsEqualTo(10);
        await Assert.That(original[first][0].LastOffset).IsEqualTo(12);
        await Assert.That(original[first][0].AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(original[first][0].AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Reject);
        await Assert.That(original[first][0].AcknowledgeTypes[2]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(released.Count).IsEqualTo(1);
        await Assert.That(released[second][0].LastOffset).IsEqualTo(42);
        await Assert.That(released[second][0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
        await Assert.That(final.Count).IsEqualTo(1);
        await Assert.That(final[first][0].FirstOffset).IsEqualTo(50);
        await Assert.That(final[first][0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 1 });
        await Assert.That(tracker.HasPending).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Flush_MaterializationFailureDetachesPendingState(bool shrinkBeforeFailure)
    {
        var tracker = new AcknowledgementTracker();
        if (shrinkBeforeFailure)
        {
            for (int index = 0; index < 64; index++)
            {
                tracker.TrackDeliveredRecords(new TopicPartition("previous", index), 0, 0);
            }

            tracker.Flush();
        }

        var valid = new TopicPartition("valid", 0);
        var oversized = new TopicPartition("oversized", 1);
        tracker.TrackDeliveredRecords(valid, 0, 0);
        tracker.TrackDeliveredRecords(oversized, 0, long.MaxValue);
        tracker.Acknowledge(oversized, 5, AcknowledgeType.Reject);
        await Assert.That(() => tracker.Flush()).Throws<OverflowException>();
        await Assert.That(tracker.HasPending).IsFalse();

        tracker.TrackDeliveredRecords(valid, 50, 50);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(result[valid][0].FirstOffset).IsEqualTo(50);
        await Assert.That(result[valid][0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 1 });
    }

    [Test]
    public async Task CloseFlush_ReleasesImplicitAndPreservesExplicitOutcomes()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 0, 4);
        tracker.Acknowledge(partition, 1, AcknowledgeType.Accept);
        tracker.Acknowledge(partition, 2, AcknowledgeType.Release);
        tracker.Acknowledge(partition, 3, AcknowledgeType.Reject);
        tracker.Acknowledge(partition, 4, AcknowledgeType.Renew);

        byte[] types = tracker.Flush(releaseImplicit: true)[partition][0].AcknowledgeTypes;

        byte[] expected = [2, 1, 2, 3, 4];
        await Assert.That(types).IsEquivalentTo(expected);
        await Assert.That(types[0]).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(types[1]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task CloseFlush_RetriedImplicitCommit_PreservesSubmittedAccept()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 0, 0);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> submitted = tracker.Flush();
        tracker.RequeueAcks(submitted);
        tracker.TrackDeliveredRecords(partition, 1, 1);

        byte[] types = tracker.Flush(releaseImplicit: true)[partition][0].AcknowledgeTypes;

        await Assert.That(types[0]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(types[1]).IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    public async Task CloseFlush_RetriedRelease_RemainsReleaseOnOrdinaryCommit()
    {
        var tracker = new AcknowledgementTracker();
        var partition = new TopicPartition("topic", 0);
        tracker.TrackDeliveredRecords(partition, 0, 0);
        tracker.RequeueAcks(tracker.Flush(releaseImplicit: true));

        byte[] types = tracker.Flush()[partition][0].AcknowledgeTypes;

        await Assert.That(types[0]).IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    public async Task TrackDeliveredRecords_AllDefaultToAccept()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 14);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result).ContainsKey(tp);
        await Assert.That(result[tp].Count).IsEqualTo(1);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(14);
        await Assert.That(batch.OffsetCount).IsEqualTo(5);
        // One shared Accept byte covers the whole range, without a per-range array.
        await Assert.That(batch.AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
    }

    [Test]
    public async Task Acknowledge_ChangesSpecificOffset()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 14);
        tracker.Acknowledge(tp, 12, AcknowledgeType.Release);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        AcknowledgementBatchData batch = result[tp][0];

        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(batch.AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(batch.AcknowledgeTypes[2]).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(batch.AcknowledgeTypes[3]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(batch.AcknowledgeTypes[4]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task Acknowledge_Reject_SetsCorrectType()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 5, 7);
        tracker.Acknowledge(tp, 6, AcknowledgeType.Reject);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        AcknowledgementBatchData batch = result[tp][0];

        await Assert.That(batch.AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Reject);
    }

    [Test]
    public async Task Acknowledge_UnknownOffset_Throws()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 12);

        // Acknowledge an offset that was never tracked — should throw
        await Assert.That(() => tracker.Acknowledge(tp, 99, AcknowledgeType.Reject))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Acknowledge_UnknownPartition_Throws()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        var unknownTp = new TopicPartition("topic1", 99);

        tracker.TrackDeliveredRecords(tp, 10, 12);

        // Acknowledge on a partition that was never tracked — should throw
        await Assert.That(() => tracker.Acknowledge(unknownTp, 10, AcknowledgeType.Reject))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Acknowledge_UntrackedAllowed_AddsExplicitAck()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.Acknowledge(tp, 10, AcknowledgeType.Release, requireTracked: false);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        AcknowledgementBatchData batch = result[tp][0];

        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(10);
        await Assert.That(batch.AcknowledgeTypes.Length).IsEqualTo(1);
        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    public async Task Flush_ClearsTrackedState()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 12);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> firstFlush = tracker.Flush();
        await Assert.That(firstFlush).ContainsKey(tp);

        // Second flush should be empty
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> secondFlush = tracker.Flush();
        await Assert.That(secondFlush.Count).IsEqualTo(0);
    }

    [Test]
    public async Task HasPending_TrueAfterTrack_FalseAfterFlush()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        await Assert.That(tracker.HasPending).IsFalse();

        tracker.TrackDeliveredRecords(tp, 0, 2);
        await Assert.That(tracker.HasPending).IsTrue();

        tracker.Flush();
        await Assert.That(tracker.HasPending).IsFalse();
    }

    [Test]
    public async Task NonConsecutiveOffsets_ProducesSeparateBatches()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        // Track two non-consecutive ranges
        tracker.TrackDeliveredRecords(tp, 10, 12);
        tracker.TrackDeliveredRecords(tp, 20, 22);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result[tp].Count).IsEqualTo(2);

        AcknowledgementBatchData batch1 = result[tp][0];
        await Assert.That(batch1.FirstOffset).IsEqualTo(10);
        await Assert.That(batch1.LastOffset).IsEqualTo(12);
        await Assert.That(batch1.OffsetCount).IsEqualTo(3);

        AcknowledgementBatchData batch2 = result[tp][1];
        await Assert.That(batch2.FirstOffset).IsEqualTo(20);
        await Assert.That(batch2.LastOffset).IsEqualTo(22);
        await Assert.That(batch2.OffsetCount).IsEqualTo(3);
    }

    [Test]
    public async Task MultiplePartitions_TrackedIndependently()
    {
        var tracker = new AcknowledgementTracker();
        var tp0 = new TopicPartition("topic1", 0);
        var tp1 = new TopicPartition("topic1", 1);

        tracker.TrackDeliveredRecords(tp0, 0, 2);
        tracker.TrackDeliveredRecords(tp1, 100, 102);

        tracker.Acknowledge(tp0, 1, AcknowledgeType.Release);
        tracker.Acknowledge(tp1, 101, AcknowledgeType.Reject);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result.Count).IsEqualTo(2);

        await Assert.That(result[tp0][0].AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(result[tp1][0].AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Reject);
    }

    [Test]
    public async Task SingleOffset_ProducesSingleElementBatch()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 42, 42);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result[tp].Count).IsEqualTo(1);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(42);
        await Assert.That(batch.LastOffset).IsEqualTo(42);
        await Assert.That(batch.AcknowledgeTypes.Length).IsEqualTo(1);
        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task Acknowledge_Renew_SetsCorrectType()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 0, 2);
        tracker.Acknowledge(tp, 1, AcknowledgeType.Renew);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result[tp][0].AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Renew);
    }

    [Test]
    public async Task ConsecutiveRanges_MergedIntoSingleBatch()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        // Track two consecutive ranges — they should merge into one batch
        tracker.TrackDeliveredRecords(tp, 10, 12);
        tracker.TrackDeliveredRecords(tp, 13, 15);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result[tp].Count).IsEqualTo(1);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(15);
        await Assert.That(batch.OffsetCount).IsEqualTo(6);
        await Assert.That(batch.AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
    }

    [Test]
    public async Task MultipleDifferentTopics_TrackedIndependently()
    {
        var tracker = new AcknowledgementTracker();
        var tp1 = new TopicPartition("topic-a", 0);
        var tp2 = new TopicPartition("topic-b", 0);

        tracker.TrackDeliveredRecords(tp1, 0, 1);
        tracker.TrackDeliveredRecords(tp2, 0, 1);

        tracker.Acknowledge(tp1, 0, AcknowledgeType.Reject);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        // topic-a offset 0 should be Reject
        await Assert.That(result[tp1][0].AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Reject);
        // topic-b offset 0 should still be Accept
        await Assert.That(result[tp2][0].AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task EmptyTracker_FlushReturnsEmpty()
    {
        var tracker = new AcknowledgementTracker();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        await Assert.That(result.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Acknowledge_OverwritesPreviousAck()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 12);

        tracker.Acknowledge(tp, 11, AcknowledgeType.Release);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Reject);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        // Last ack wins
        await Assert.That(result[tp][0].AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Reject);
    }

    [Test]
    public async Task RequeueAcks_RestoresFlushDataBackIntoTracker()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 12);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Release);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();
        await Assert.That(tracker.HasPending).IsFalse();

        // Re-queue the flushed data
        tracker.RequeueAcks(flushed);
        await Assert.That(tracker.HasPending).IsTrue();

        // Flush again — should produce the same batches
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(12);
        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(batch.AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(batch.AcknowledgeTypes[2]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task RequeueAcks_PreservesNewerExplicitAckOverRequeued()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        // Track and flush initial records (all Accept by default)
        tracker.TrackDeliveredRecords(tp, 10, 12);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();

        // Simulate: new records delivered for same offsets (e.g., redelivery after failed commit)
        tracker.TrackDeliveredRecords(tp, 10, 12);
        // User explicitly rejects offset 11
        tracker.Acknowledge(tp, 11, AcknowledgeType.Reject);

        // Now re-queue the stale flushed data (all Accept) — TryAdd should NOT overwrite
        // the newer Reject that was set after the flush
        tracker.RequeueAcks(flushed);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(12);
        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
        // The explicit Reject should survive — TryAdd preserves the existing entry
        await Assert.That(batch.AcknowledgeTypes[1]).IsEqualTo((byte)AcknowledgeType.Reject);
        await Assert.That(batch.AcknowledgeTypes[2]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task RequeueAcks_PreservesOlderRangeWhenNewerRangeAlreadyTracked()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 50, 60);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();

        tracker.TrackDeliveredRecords(tp, 100, 110);
        tracker.RequeueAcks(flushed);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);
        await Assert.That(result[tp].Count).IsEqualTo(2);

        AcknowledgementBatchData olderBatch = result[tp][0];
        await Assert.That(olderBatch.FirstOffset).IsEqualTo(50);
        await Assert.That(olderBatch.LastOffset).IsEqualTo(60);
        await Assert.That(olderBatch.OffsetCount).IsEqualTo(11);
        await Assert.That(olderBatch.AcknowledgeTypes).IsEquivalentTo(new byte[] { (byte)AcknowledgeType.Accept });

        AcknowledgementBatchData newerBatch = result[tp][1];
        await Assert.That(newerBatch.FirstOffset).IsEqualTo(100);
        await Assert.That(newerBatch.LastOffset).IsEqualTo(110);
        await Assert.That(newerBatch.OffsetCount).IsEqualTo(11);
    }

    [Test]
    public async Task RequeueAcks_PreservesOlderRangeAndExplicitGapAck()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 50, 60);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();

        tracker.TrackDeliveredRecords(tp, 100, 110);
        tracker.Acknowledge(tp, 75, AcknowledgeType.Release, requireTracked: false);
        tracker.RequeueAcks(flushed);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);
        await Assert.That(result[tp].Count).IsEqualTo(3);

        AcknowledgementBatchData olderBatch = result[tp][0];
        await Assert.That(olderBatch.FirstOffset).IsEqualTo(50);
        await Assert.That(olderBatch.LastOffset).IsEqualTo(60);

        AcknowledgementBatchData gapBatch = result[tp][1];
        await Assert.That(gapBatch.FirstOffset).IsEqualTo(75);
        await Assert.That(gapBatch.LastOffset).IsEqualTo(75);
        await Assert.That(gapBatch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Release);

        AcknowledgementBatchData newerBatch = result[tp][2];
        await Assert.That(newerBatch.FirstOffset).IsEqualTo(100);
        await Assert.That(newerBatch.LastOffset).IsEqualTo(110);
    }

    [Test]
    public async Task TrackDeliveredRecords_OverwritesRequeuedDifferentTypeRange()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 10);
        tracker.Acknowledge(tp, 10, AcknowledgeType.Reject);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();

        tracker.RequeueAcks(flushed);
        tracker.TrackDeliveredRecords(tp, 10, 10);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);
        await Assert.That(result[tp].Count).IsEqualTo(1);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(10);
        await Assert.That(batch.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Accept);
    }

    [Test]
    public async Task TrackDeliveredRecords_SplitsRequeuedDifferentTypeOverlap()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);

        tracker.TrackDeliveredRecords(tp, 10, 14);
        for (int offset = 10; offset <= 14; offset++)
        {
            tracker.Acknowledge(tp, offset, AcknowledgeType.Reject);
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> flushed = tracker.Flush();

        tracker.RequeueAcks(flushed);
        tracker.TrackDeliveredRecords(tp, 12, 16);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();
        await Assert.That(result).ContainsKey(tp);
        await Assert.That(result[tp].Count).IsEqualTo(1);

        AcknowledgementBatchData batch = result[tp][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(10);
        await Assert.That(batch.LastOffset).IsEqualTo(16);
        for (int i = 0; i < 2; i++)
        {
            await Assert.That(batch.AcknowledgeTypes[i]).IsEqualTo((byte)AcknowledgeType.Reject);
        }

        for (int i = 2; i < batch.AcknowledgeTypes.Length; i++)
        {
            await Assert.That(batch.AcknowledgeTypes[i]).IsEqualTo((byte)AcknowledgeType.Accept);
        }
    }

    [Test]
    public async Task Flush_InOrderExplicitAcknowledgements_ShareOneTypeBytePerRun()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        for (long offset = 10; offset <= 12; offset++)
        {
            tracker.Acknowledge(tp, offset, AcknowledgeType.Accept, requireTracked: false);
        }

        tracker.Acknowledge(tp, 20, AcknowledgeType.Reject, requireTracked: false);
        tracker.Acknowledge(tp, 21, AcknowledgeType.Reject, requireTracked: false);
        tracker.Acknowledge(tp, 30, AcknowledgeType.Renew, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(3);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 12L));
        await Assert.That(batches[0].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
        await Assert.That((batches[1].FirstOffset, batches[1].LastOffset)).IsEqualTo((20L, 21L));
        await Assert.That(batches[1].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.RejectTypes);
        await Assert.That((batches[2].FirstOffset, batches[2].LastOffset)).IsEqualTo((30L, 30L));
        await Assert.That(batches[2].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.RenewTypes);
        await Assert.That(batches[2].PublicAcknowledgeTypes).IsNotSameReferenceAs(AcknowledgementBatchData.RenewTypes);
    }

    [Test]
    public async Task Flush_TouchingExplicitRunsOfDifferentTypes_FormOneMixedBatch()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.Acknowledge(tp, 10, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 12, AcknowledgeType.Reject, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 12L));
        await Assert.That(batches[0].AcknowledgeTypes.SequenceEqual(new byte[] { 1, 1, 3 })).IsTrue();
    }

    [Test]
    public async Task Flush_OutOfOrderAndReplacedExplicitAcknowledgements_KeepLatestOutcomes()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.Acknowledge(tp, 12, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 10, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Reject, requireTracked: false);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 14, AcknowledgeType.Release, requireTracked: false);
        tracker.Acknowledge(tp, 15, AcknowledgeType.Reject, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 12L));
        await Assert.That(batches[0].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
        await Assert.That((batches[1].FirstOffset, batches[1].LastOffset)).IsEqualTo((14L, 15L));
        await Assert.That(batches[1].AcknowledgeTypes.SequenceEqual(new byte[] { 2, 3 })).IsTrue();
    }

    [Test]
    public async Task Flush_ReplacedExplicitRunEndingAtMaxOffset_DoesNotWrap()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.Acknowledge(tp, long.MaxValue - 1, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, long.MaxValue, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, long.MaxValue, AcknowledgeType.Reject, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((long.MaxValue - 1, long.MaxValue));
        await Assert.That(batches[0].AcknowledgeTypes.SequenceEqual(new byte[] { 1, 3 })).IsTrue();
    }

    [Test]
    public async Task Flush_ExplicitRunEndingAtMaxOffsetInsideDeliveredRange_DoesNotWrap()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.TrackDeliveredRecords(tp, long.MaxValue - 2, long.MaxValue);
        tracker.Acknowledge(tp, long.MaxValue - 1, AcknowledgeType.Reject);
        tracker.Acknowledge(tp, long.MaxValue, AcknowledgeType.Reject);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((long.MaxValue - 2, long.MaxValue));
        await Assert.That(batches[0].AcknowledgeTypes.SequenceEqual(new byte[] { 1, 3, 3 })).IsTrue();
    }

    [Test]
    public async Task Flush_ExplicitRunInsideDeliveredRange_OverridesOnlyThoseOffsets()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.TrackDeliveredRecords(tp, 10, 14);
        tracker.TrackDeliveredRecords(tp, 30, 31);
        tracker.Acknowledge(tp, 12, AcknowledgeType.Reject);
        tracker.Acknowledge(tp, 13, AcknowledgeType.Reject);
        tracker.Acknowledge(tp, 20, AcknowledgeType.Release, requireTracked: false);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(3);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 14L));
        await Assert.That(batches[0].AcknowledgeTypes.SequenceEqual(new byte[] { 1, 1, 3, 3, 1 })).IsTrue();
        await Assert.That((batches[1].FirstOffset, batches[1].LastOffset)).IsEqualTo((20L, 20L));
        await Assert.That(batches[1].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.ReleaseTypes);
        await Assert.That((batches[2].FirstOffset, batches[2].LastOffset)).IsEqualTo((30L, 31L));
        await Assert.That(batches[2].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
    }

    [Test]
    public async Task Flush_ReleasedRangeOverExplicitRun_KeepsExplicitOutcomes()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Accept, requireTracked: false);
        tracker.Acknowledge(tp, 12, AcknowledgeType.Accept, requireTracked: false);
        tracker.ReleaseUndeliveredRecords(tp, 10, 13);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 13L));
        await Assert.That(batches[0].AcknowledgeTypes.SequenceEqual(new byte[] { 2, 1, 1, 2 })).IsTrue();
    }

    [Test]
    public async Task Discard_SplitsExplicitRun()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        for (long offset = 10; offset <= 14; offset++)
        {
            tracker.Acknowledge(tp, offset, AcknowledgeType.Accept, requireTracked: false);
        }

        tracker.Discard(tp, 12, acquisitionTopic: null);

        List<AcknowledgementBatchData> batches = tracker.Flush()[tp];

        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 11L));
        await Assert.That((batches[1].FirstOffset, batches[1].LastOffset)).IsEqualTo((13L, 14L));
        await Assert.That(batches[1].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.AcceptTypes);
    }

    [Test]
    public async Task Flush_ReusedPartitionDoesNotCarryExplicitRuns()
    {
        var tracker = new AcknowledgementTracker();
        var tp = new TopicPartition("topic1", 0);
        tracker.Acknowledge(tp, 10, AcknowledgeType.Reject, requireTracked: false);
        tracker.Acknowledge(tp, 11, AcknowledgeType.Reject, requireTracked: false);
        tracker.Flush();

        tracker.TrackDeliveredRecords(tp, 10, 11);
        List<AcknowledgementBatchData> batches = tracker.Flush(releaseImplicit: true)[tp];

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That((batches[0].FirstOffset, batches[0].LastOffset)).IsEqualTo((10L, 11L));
        await Assert.That(batches[0].AcknowledgeTypes).IsSameReferenceAs(AcknowledgementBatchData.ReleaseTypes);
    }
}
