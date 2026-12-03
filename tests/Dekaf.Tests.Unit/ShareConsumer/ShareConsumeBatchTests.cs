using System.Buffers;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareConsumeBatchTests
{
    [Test]
    public async Task Parser_TruncatedTailPreservesCompleteRecords()
    {
        var raw = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(raw);
        new Record { OffsetDelta = 0, IsKeyNull = true, IsValueNull = true }.Write(ref writer);
        var tail = new ArrayBufferWriter<byte>();
        var tailWriter = new KafkaProtocolWriter(tail);
        new Record { OffsetDelta = 1, IsKeyNull = true, Value = "partial"u8.ToArray() }.Write(ref tailWriter);
        writer.WriteRawBytes(tail.WrittenSpan[..^3]);
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), WrapRawRecords(raw.WrittenMemory, 2), Acquired(100, 101), 2, default);
        await Assert.That(batch.Count).IsEqualTo(1);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(100);
        await Assert.That(records.Current.IsKeyNull).IsTrue();
        await Assert.That(records.Current.IsValueNull).IsTrue();
    }

    [Test]
    public async Task Parser_InteriorCorruptionDoesNotBecomeTailTruncation()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0);
        bodyWriter.WriteVarLong(0);
        bodyWriter.WriteVarInt(1);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(1);
        bodyWriter.WriteVarInt(-1); // A null header key is invalid inside a complete record body.
        bodyWriter.WriteVarInt(-1);
        var raw = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(raw);
        new Record { OffsetDelta = 0, IsKeyNull = true, IsValueNull = true }.Write(ref writer);
        writer.WriteVarInt(body.WrittenCount);
        writer.WriteRawBytes(body.WrittenSpan);
        new Record { OffsetDelta = 2, IsKeyNull = true, IsValueNull = true }.Write(ref writer);
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        await Assert.That(async () => await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), WrapRawRecords(raw.WrittenMemory, 3), Acquired(100, 102), 3, default))
            .Throws<MalformedProtocolDataException>();
    }

    [Test]
    // RecordBatch.Begin/EndTrackingPoolReturnsForCurrentThread is a process-wide single-owner tracker.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    public async Task CancelledPreparation_ReturnsSourceEvenWhenPreparerIgnoresCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit,
            value: new CancellingDeserializer(cancellation));
        RecordBatch source = CreateSource(1);
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        bool cancelled = false;
        int returned;
        try
        {
            using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
                new TopicPartition("batch", 0), source, Acquired(100, 100), 1, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            returned = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(cancelled).IsTrue();
        await Assert.That(returned).IsEqualTo(1);
    }

    [Test]
    // RecordBatch.Begin/EndTrackingPoolReturnsForCurrentThread is a process-wide single-owner tracker.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    public async Task Tracker_DisposingUnreadLeaseReturnsSourceExactlyOnce()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        int returned;
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        try
        {
            batch.Dispose();
            batch.Dispose();
        }
        finally
        {
            returned = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(returned).IsEqualTo(1);
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task Tracker_ClosedLeasePreservesPendingAcknowledgementUntilCompletion(ShareAcknowledgementMode mode)
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(mode);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        if (mode == ShareAcknowledgementMode.Explicit)
        {
            batch.Acknowledge(records.Current);
        }

        batch.Dispose();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(1);
        await Assert.That(batch.Storage.TrackedCount).IsEqualTo(1);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = tracker.Flush();
        List<AcknowledgementBatchData> wire = pending[new TopicPartition("batch", 0)];
        await Assert.That(wire).HasSingleItem();
        await Assert.That(wire[0].FirstOffset).IsEqualTo(100);
        await Assert.That(wire[0].LastOffset).IsEqualTo(100);
        tracker.ApplySuccessfulAcknowledgements(pending);
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_SparseAcknowledgementsDoNotAcknowledgeUndeliveredOffsets()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            if (record.Offset != 101)
            {
                batch.Acknowledge(record);
            }
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush();
        List<AcknowledgementBatchData> submitted = wire[new TopicPartition("batch", 0)];
        // Type 0 is GAP on the wire, which archives the record. Offset 101 must be absent.
        await Assert.That(submitted.Count).IsEqualTo(2);
        await Assert.That(submitted[0].FirstOffset).IsEqualTo(100);
        await Assert.That(submitted[0].LastOffset).IsEqualTo(100);
        await Assert.That(submitted[0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 1 });
        await Assert.That(submitted[1].FirstOffset).IsEqualTo(102);
        await Assert.That(submitted[1].LastOffset).IsEqualTo(102);
        await Assert.That(submitted[1].AcknowledgeTypes).IsEquivalentTo(new byte[] { 1 });
        tracker.ApplySuccessfulAcknowledgements(wire);
        batch.Dispose();
        tracker.Prune();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_NewAcquisitionSupersedesOldPendingDisposition()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> first = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(first, new TopicInfo { Name = "batch", TopicId = Guid.NewGuid(), Partitions = [] });
        ShareConsumeBatch<int, int>.Enumerator firstRecords = first.GetEnumerator();
        _ = firstRecords.MoveNext();
        ShareBatchRecord<int, int> old = firstRecords.Current;
        first.Acknowledge(old, AcknowledgeType.Reject);
        using ShareConsumeBatch<int, int> second = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        var replacement = new TopicInfo { Name = "batch", TopicId = Guid.NewGuid(), Partitions = [] };
        tracker.Register(second, replacement);
        await Assert.That(() => first.Acknowledge(old)).Throws<InvalidOperationException>();
        ShareConsumeBatch<int, int>.Enumerator secondRecords = second.GetEnumerator();
        _ = secondRecords.MoveNext();
        second.Acknowledge(secondRecords.Current, AcknowledgeType.Release);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush();
        var dispositions = (AcquisitionBatches)wire[second.TopicPartition];
        await Assert.That(dispositions.AcquisitionTopic?.TopicId).IsEqualTo(replacement.TopicId);
        await Assert.That(wire[new TopicPartition("batch", 0)][0].AcknowledgeTypes)
            .IsEquivalentTo(new byte[] { 2 });
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(1);
    }

    [Test]
    public async Task Tracker_AssignmentLossEndsAcquisitionAndClearAllowsResubscription()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> first = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(first);
        ShareConsumeBatch<int, int>.Enumerator records = first.GetEnumerator();
        _ = records.MoveNext();
        first.Acknowledge(records.Current, AcknowledgeType.Renew);
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        tracker.RemoveOutsideAssignment(new HashSet<TopicPartition>());
        await Assert.That(tracker.GetReplays(10)).IsNull();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
        await Assert.That(() => first.Acknowledge(records.Current)).Throws<InvalidOperationException>();
        tracker.Clear();
        using ShareConsumeBatch<int, int> second = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(second);
        ShareConsumeBatch<int, int>.Enumerator newRecords = second.GetEnumerator();
        _ = newRecords.MoveNext();
        second.Acknowledge(newRecords.Current);
        await Assert.That(tracker.Flush().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Parser_RejectsDuplicateOffsetsBeforeTracking()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        await Assert.That(async () => await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3, [0, 0, 2]), Acquired(100, 102), 3, default))
            .Throws<MalformedProtocolDataException>();
    }

    [Test]
    public async Task Parser_CreateTimeRejectsUnrepresentableTimestamp()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        await Assert.That(async () => await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3, baseTimestamp: long.MaxValue - 1),
            Acquired(100, 102), 3, default))
            .Throws<MalformedProtocolDataException>();
    }

    [Test]
    public async Task Parser_LogAppendTimeIgnoresDeltaAndGivesEveryRecordMaxTimestamp()
    {
        // BaseTimestamp + delta overflows for the third record, but a LogAppendTime record never adds
        // its delta: every record takes the broker's append time in MaxTimestamp (#4209).
        const long AppendTime = 1_795_880_559_800;
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0),
            CreateSource(3, attributes: RecordBatchAttributes.TimestampTypeLogAppendTime,
                baseTimestamp: long.MaxValue - 1, maxTimestamp: AppendTime),
            Acquired(100, 102), 3, default);
        await Assert.That(batch.Count).IsEqualTo(3);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        for (int index = 0; index < 3; index++)
        {
            await Assert.That(iterator.MoveNext()).IsTrue();
            await Assert.That(iterator.Current.TimestampMs).IsEqualTo(AppendTime);
        }
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task PartialEnumeration_TracksOnlyDeliveredRecords(ShareAcknowledgementMode mode)
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(mode);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        await Assert.That(batch.Count).IsEqualTo(3);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        await Assert.That(iterator.MoveNext()).IsTrue();
        ShareBatchRecord<int, int> record = iterator.Current;
        await Assert.That(record.Offset).IsEqualTo(100);
        await Assert.That(record.Key).IsEqualTo(0);
        await Assert.That(record.Value).IsEqualTo(1);
        await Assert.That(record.DeliveryCount).IsEqualTo(4);
        ShareBatchHeaders.Enumerator headers = record.Headers.GetEnumerator();
        await Assert.That(headers.MoveNext()).IsTrue();
        await Assert.That(headers.Current.KeyUtf8.Span.SequenceEqual("kind"u8)).IsTrue();
        await Assert.That(headers.Current.Value.Span.SequenceEqual("test"u8)).IsTrue();

        await Assert.That(batch.Storage.PendingCount).IsEqualTo(mode == ShareAcknowledgementMode.Implicit ? 1 : 0);
        batch.Acknowledge(record, AcknowledgeType.Release);
        await Assert.That(batch.Storage.PendingCount).IsEqualTo(1);
        await Assert.That(batch.Storage.Entries[0].PendingAcknowledgement).IsEqualTo((byte)AcknowledgeType.Release);
        await Assert.That(batch.Storage.Entries[1].Delivered).IsFalse();
        batch.Dispose();
        await Assert.That(() => record.Value).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task AcquiredRangesAndPollLimit_FilterBeforeDelivery()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(5), Acquired(101, 104), 2, default);
        await Assert.That(batch.Count).IsEqualTo(2);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        await Assert.That(iterator.MoveNext()).IsTrue();
        await Assert.That(iterator.Current.Offset).IsEqualTo(101);
        await Assert.That(iterator.MoveNext()).IsTrue();
        await Assert.That(iterator.Current.Offset).IsEqualTo(102);
        await Assert.That(iterator.MoveNext()).IsFalse();
    }

    [Test]
    public async Task Acknowledge_RejectsForeignRecordsAndImplicitRenew()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        using ShareConsumeBatch<int, int> first = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        using ShareConsumeBatch<int, int> second = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        ShareConsumeBatch<int, int>.Enumerator iterator = first.GetEnumerator();
        _ = iterator.MoveNext();
        ShareBatchRecord<int, int> record = iterator.Current;
        await Assert.That(() => second.Acknowledge(record)).Throws<ArgumentException>();
        await Assert.That(() => first.Acknowledge(record, AcknowledgeType.Renew)).Throws<InvalidOperationException>();
        await Assert.That(() => first.Acknowledge(record, AcknowledgeType.Gap)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ColdValuePreparation_DecodesEachKeyOnceAndPreservesBorrowedPayload()
    {
        var key = new CountingDeserializer();
        var value = new ColdDeserializer();
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit, key, value);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        await Assert.That(key.Calls).IsEqualTo(3);
        await Assert.That(value.Preparations).IsEqualTo(3);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        int expected = 1;
        while (iterator.MoveNext())
        {
            await Assert.That(iterator.Current.Value).IsEqualTo(expected++);
        }

        await Assert.That(expected).IsEqualTo(4);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task Parser_PreparationResumesAcrossAcquisitionGapsAndTruncatedTail(
        bool prepareKey, bool truncateTail)
    {
        var cold = new ColdDeserializer();
        var synchronous = new CountingDeserializer();
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit,
            prepareKey ? cold : synchronous, prepareKey ? synchronous : cold);
        using RecordBatch encoded = CreateSource(5);
        ReadOnlyMemory<byte> raw = encoded.GetUnparsedRecordData();
        if (truncateTail)
        {
            raw = raw[..^3];
        }

        ShareFetchAcquiredRecords[] acquired =
        [
            new() { FirstOffset = 101, LastOffset = 101, DeliveryCount = 2 },
            new() { FirstOffset = 103, LastOffset = 103, DeliveryCount = 3 }
        ];

        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), WrapRawRecords(raw, 5), acquired, 5, default);

        await Assert.That(batch.Count).IsEqualTo(2);
        await Assert.That(cold.Preparations).IsEqualTo(2);
        await Assert.That(synchronous.Calls).IsEqualTo(2);
        int index = 0;
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            int expectedKey = 1 + index * 2;
            await Assert.That(record.Offset).IsEqualTo(100 + expectedKey);
            await Assert.That(record.Key).IsEqualTo(expectedKey);
            await Assert.That(record.Value).IsEqualTo(expectedKey + 1);
            await Assert.That(record.DeliveryCount).IsEqualTo(index + 2);
            await Assert.That(record.Headers.Count).IsEqualTo(1);
            ShareBatchHeaders.Enumerator headers = record.Headers.GetEnumerator();
            await Assert.That(headers.MoveNext()).IsTrue();
            await Assert.That(headers.Current.KeyUtf8.Span.SequenceEqual("kind"u8)).IsTrue();
            await Assert.That(headers.Current.Value.Span.SequenceEqual("test"u8)).IsTrue();
            batch.Acknowledge(record);
            index++;
        }

        await Assert.That(index).IsEqualTo(2);
    }

    [Test]
    public async Task Tracker_CloseReleasesOnlyDeliveredImplicitRecords()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        _ = iterator.MoveNext();
        batch.Dispose();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush(releaseImplicit: true);
        List<AcknowledgementBatchData> acknowledgements = wire[new TopicPartition("batch", 0)];
        await Assert.That(acknowledgements.Count).IsEqualTo(1);
        await Assert.That(acknowledgements[0].FirstOffset).IsEqualTo(100);
        await Assert.That(acknowledgements[0].LastOffset).IsEqualTo(100);
        await Assert.That(acknowledgements[0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
        tracker.ApplySuccessfulAcknowledgements(wire);
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_FirstAcknowledgementsForDistinctOffsets_AllocateZeroBytes()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(256), Acquired(100, 355), 256, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = 0;
        while (iterator.MoveNext())
        {
            batch.Acknowledge(iterator.Current, count % 2 == 0 ? AcknowledgeType.Accept : AcknowledgeType.Release);
            count++;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(count).IsEqualTo(256);
        await Assert.That(allocated).IsEqualTo(0);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush();
        byte[] outcomes = wire[new TopicPartition("batch", 0)][0].AcknowledgeTypes;
        await Assert.That(outcomes.Length).IsEqualTo(256);
        for (int index = 0; index < outcomes.Length; index++)
        {
            await Assert.That(outcomes[index]).IsEqualTo((byte)(index % 2 == 0 ? 1 : 2));
        }
    }

    [Test]
    public async Task Tracker_RetryPreservesNewerDisposition()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        _ = iterator.MoveNext();
        ShareBatchRecord<int, int> record = iterator.Current;
        batch.Acknowledge(record, AcknowledgeType.Release);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> first = tracker.Flush();
        batch.Acknowledge(record, AcknowledgeType.Reject);
        tracker.RequeueAcknowledgements(first);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> second = tracker.Flush();
        await Assert.That(second[new TopicPartition("batch", 0)][0].AcknowledgeTypes)
            .IsEquivalentTo(new byte[] { 3 });
        tracker.ApplySuccessfulAcknowledgements(second);
        await Assert.That(tracker.HasPending).IsFalse();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
        await Assert.That(() => batch.Acknowledge(record)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Tracker_RequeuedGapsMergeWithOverlappingAndEarlierGaps()
    {
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        var partition = new TopicPartition("batch", 0);
        tracker.AddGap(partition, 3, 3);
        tracker.AddGap(partition, 10, 11);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> failed = tracker.Flush();
        // The acquisitions expired, so the broker acquires the same offsets again and the
        // parser queues them before the failed send's gaps come back.
        tracker.AddGap(partition, 3, 4);
        tracker.AddGap(partition, 8, 10);
        tracker.RequeueAcknowledgements(failed);
        tracker.AddGap(partition, 1, 1);

        List<AcknowledgementBatchData> wire = tracker.Flush()[partition];

        // The broker rejects overlapping acknowledgement batches.
        await Assert.That(wire.Select(static batch => (batch.FirstOffset, batch.LastOffset)))
            .IsEquivalentTo(new (long, long)[] { (1, 1), (3, 4), (8, 11) });
        foreach (AcknowledgementBatchData batch in wire)
        {
            await Assert.That(batch.IsGapOnly).IsTrue();
        }
    }

    [Test]
    [Arguments(false, false, AcknowledgeType.Accept)]
    [Arguments(false, true, AcknowledgeType.Accept)]
    [Arguments(true, false, AcknowledgeType.Accept)]
    [Arguments(true, true, AcknowledgeType.Accept)]
    [Arguments(false, false, AcknowledgeType.Renew)]
    [Arguments(false, true, AcknowledgeType.Renew)]
    [Arguments(true, false, AcknowledgeType.Renew)]
    [Arguments(true, true, AcknowledgeType.Renew)]
    public async Task Tracker_OlderCompletionCannotSettleNewerSubmission(
        bool redelivered, bool olderSucceeded, AcknowledgeType disposition)
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        var partition = new TopicPartition("batch", 0);
        using ShareConsumeBatch<int, int> original = await consumer.ParseRecordBatchAsync(
            partition, CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(original);
        ShareConsumeBatch<int, int>.Enumerator iterator = original.GetEnumerator();
        _ = iterator.MoveNext();
        ShareBatchRecord<int, int> originalRecord = iterator.Current;
        original.Acknowledge(originalRecord, disposition);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> older = tracker.Flush();

        using ShareConsumeBatch<int, int>? replacement = redelivered ? await consumer.ParseRecordBatchAsync(
            partition, CreateSource(1), Acquired(100, 100), 1, default) : null;
        ShareConsumeBatch<int, int> current = replacement ?? original;
        ShareBatchRecord<int, int> currentRecord = originalRecord;
        if (replacement is not null)
        {
            tracker.Register(replacement);
            iterator = replacement.GetEnumerator();
            await Assert.That(iterator.MoveNext()).IsTrue();
            currentRecord = iterator.Current;
        }

        current.Acknowledge(currentRecord, disposition);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> newer = tracker.Flush();

        if (olderSucceeded)
        {
            tracker.ApplySuccessfulAcknowledgements(older);
        }
        else
        {
            tracker.RequeueAcknowledgements(older);
        }

        await Assert.That(tracker.HasPending).IsFalse();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(1);
        await Assert.That(tracker.GetReplays(1)).IsNull();

        // Only the newer request's failure may queue its retry. Both wire requests
        // have the same offset and acknowledgement type, but distinct submissions.
        tracker.RequeueAcknowledgements(newer);
        await Assert.That(tracker.HasPending).IsTrue();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> retry = tracker.Flush();
        await Assert.That(retry[partition][0].AcknowledgeTypes)
            .IsEquivalentTo(new byte[] { (byte)disposition });
        tracker.ApplySuccessfulAcknowledgements(retry);
        await Assert.That(tracker.HasPending).IsFalse();
        if (disposition == AcknowledgeType.Renew)
        {
            List<ShareConsumeBatch<int, int>> replays = tracker.GetReplays(1)!;
            await Assert.That(replays.Count).IsEqualTo(1);
            using ShareConsumeBatch<int, int> replay = replays[0];
            ShareConsumeBatch<int, int>.Enumerator replayIterator = replay.GetEnumerator();
            await Assert.That(replayIterator.MoveNext()).IsTrue();
            replay.Acknowledge(replayIterator.Current, AcknowledgeType.Accept);
            tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        }

        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_RenewalRetainsPayloadAfterOriginalLeaseCloses()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        _ = iterator.MoveNext();
        batch.Acknowledge(iterator.Current, AcknowledgeType.Renew);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> renewal = tracker.Flush();
        batch.Dispose();
        tracker.ApplySuccessfulAcknowledgements(renewal);
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(1);
        List<ShareConsumeBatch<int, int>> replays = tracker.GetReplays(3)!;
        await Assert.That(replays.Count).IsEqualTo(1);
        using ShareConsumeBatch<int, int> replay = replays[0];
        ShareConsumeBatch<int, int>.Enumerator replayIterator = replay.GetEnumerator();
        await Assert.That(replayIterator.MoveNext()).IsTrue();
        await Assert.That(replayIterator.Current.Offset).IsEqualTo(100);
        await Assert.That(replayIterator.Current.Value).IsEqualTo(1);
        await Assert.That(replayIterator.Current.DeliveryCount).IsEqualTo(4);
        replay.Acknowledge(replayIterator.Current);
        await Assert.That(replayIterator.MoveNext()).IsFalse();
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_BoundedReplayPreservesUnreadRecordsAndEarlierRenewals()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(7), Acquired(100, 106), 7, default);
        tracker.Register(batch);
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            batch.Acknowledge(record, AcknowledgeType.Renew);
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());

        using (ShareConsumeBatch<int, int> unread = tracker.GetReplays(2)![0])
        {
            await Assert.That(unread.Count).IsEqualTo(2);
        }

        using (ShareConsumeBatch<int, int> first = tracker.GetReplays(2)![0])
        {
            long next = 100L;
            foreach (ShareBatchRecord<int, int> record in first)
            {
                await Assert.That(record.Offset).IsEqualTo(next++);
                first.Acknowledge(record, AcknowledgeType.Renew);
            }
        }
        // Keep the first two renewals in flight while later chunks advance.
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingRenewal = tracker.Flush();
        for (long offset = 102L; offset <= 106;)
        {
            using ShareConsumeBatch<int, int> replay = tracker.GetReplays(2)![0];
            foreach (ShareBatchRecord<int, int> record in replay)
            {
                await Assert.That(record.Offset).IsEqualTo(offset++);
                replay.Acknowledge(record);
            }

            tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        }

        await Assert.That(tracker.GetReplays(2)).IsNull();
        tracker.ApplySuccessfulAcknowledgements(pendingRenewal);
        using (ShareConsumeBatch<int, int> renewed = tracker.GetReplays(2)![0])
        {
            long next = 100L;
            foreach (ShareBatchRecord<int, int> record in renewed)
            {
                await Assert.That(record.Offset).IsEqualTo(next++);
                renewed.Acknowledge(record);
            }

            await Assert.That(next).IsEqualTo(102);
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.GetReplays(2)).IsNull();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ColdKeyPreparation_ResumesWithSynchronousOrColdValue(bool coldValue)
    {
        var key = new ColdDeserializer();
        var cold = new ColdDeserializer();
        var synchronous = new CountingDeserializer();
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit,
            key, coldValue ? cold : synchronous);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        await Assert.That(key.Preparations).IsEqualTo(3);
        await Assert.That(cold.Preparations).IsEqualTo(coldValue ? 3 : 0);
        await Assert.That(synchronous.Calls).IsEqualTo(coldValue ? 0 : 3);
        ShareConsumeBatch<int, int>.Enumerator iterator = batch.GetEnumerator();
        int expected = 0;
        while (iterator.MoveNext())
        {
            ShareBatchRecord<int, int> record = iterator.Current;
            await Assert.That(record.Key).IsEqualTo(expected);
            await Assert.That(record.Value).IsEqualTo(expected + 1);
            await Assert.That(record.Offset).IsEqualTo(100L + expected);
            await Assert.That(record.Headers.Count).IsEqualTo(1);
            expected++;
        }

        await Assert.That(expected).IsEqualTo(3);
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit, false)]
    [Arguments(ShareAcknowledgementMode.Implicit, true)]
    [Arguments(ShareAcknowledgementMode.Explicit, false)]
    [Arguments(ShareAcknowledgementMode.Explicit, true)]
    public async Task Tracker_PendingStateFollowsSubmissionRetryAndRegistration(
        ShareAcknowledgementMode mode, bool deliverBeforeRegistration)
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(mode);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(2), Acquired(100, 101), 2, default);
        if (!deliverBeforeRegistration)
        {
            tracker.Register(batch);
        }

        foreach (ShareBatchRecord<int, int> record in batch)
        {
            batch.Acknowledge(record, AcknowledgeType.Release);
            batch.Acknowledge(record, AcknowledgeType.Reject);
        }

        if (deliverBeforeRegistration)
        {
            tracker.Register(batch);
        }

        await Assert.That(tracker.HasPending).IsTrue();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> first = tracker.Flush();
        await Assert.That(tracker.HasPending).IsFalse();
        tracker.RequeueAcknowledgements(first);
        await Assert.That(tracker.HasPending).IsTrue();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> retry = tracker.Flush();
        await Assert.That(tracker.HasPending).IsFalse();
        tracker.ApplySuccessfulAcknowledgements(retry);
        await Assert.That(tracker.HasPending).IsFalse();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Tracker_RemovedStorageCannotRestorePendingState(bool clearAll)
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> first = await consumer.ParseRecordBatchAsync(
            new TopicPartition("first", 0), CreateSource(2), Acquired(100, 101), 2, default);
        using ShareConsumeBatch<int, int> second = await consumer.ParseRecordBatchAsync(
            new TopicPartition("second", 0), CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(first);
        tracker.Register(second);
        ShareConsumeBatch<int, int>.Enumerator iterator = first.GetEnumerator();
        _ = iterator.MoveNext();
        await Assert.That(tracker.HasPending).IsTrue();
        if (clearAll)
        {
            tracker.Clear();
        }
        else
        {
            tracker.RemoveOutsideAssignment(new HashSet<TopicPartition> { second.TopicPartition });
        }

        await Assert.That(tracker.HasPending).IsFalse();
        // The caller still holds the removed lease. Reading its unread tail must
        // not make the tracker's pending aggregate include detached storage.
        _ = iterator.MoveNext();
        await Assert.That(tracker.HasPending).IsFalse();
        if (!clearAll)
        {
            ShareConsumeBatch<int, int>.Enumerator remaining = second.GetEnumerator();
            _ = remaining.MoveNext();
            await Assert.That(tracker.HasPending).IsTrue();
            tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
            await Assert.That(tracker.HasPending).IsFalse();
        }
    }

    [Test]
    public async Task Tracker_SupersededLeaseDuringDeliveryDoesNotLeavePendingState()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Implicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> original = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(1), Acquired(100, 100), 1, default);
        using ShareConsumeBatch<int, int> replacement = await consumer.ParseRecordBatchAsync(
            original.TopicPartition, CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(original);
        tracker.Register(replacement);
        ShareConsumeBatch<int, int>.Enumerator stale = original.GetEnumerator();
        _ = stale.MoveNext();
        await Assert.That(tracker.HasPending).IsFalse();
        ShareConsumeBatch<int, int>.Enumerator current = replacement.GetEnumerator();
        _ = current.MoveNext();
        await Assert.That(tracker.HasPending).IsTrue();
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.HasPending).IsFalse();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_ReacquisitionReplacesCompletedHolesAndPreservesRenewals()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> original = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(8), Acquired(100, 107), 8, default);
        tracker.Register(original);
        foreach (ShareBatchRecord<int, int> record in original)
        {
            original.Acknowledge(record, AcknowledgeType.Renew);
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        original.Dispose();
        List<ShareConsumeBatch<int, int>> firstReplay = tracker.GetReplays(8)!;
        foreach (ShareConsumeBatch<int, int> replay in firstReplay)
        {
            foreach (ShareBatchRecord<int, int> record in replay)
            {
                if (record.Offset % 2 == 0)
                {
                    replay.Acknowledge(record);
                }
            }

            replay.Dispose();
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());

        ShareFetchAcquiredRecords[] acquired =
        [
            new() { FirstOffset = 100, LastOffset = 100, DeliveryCount = 2 },
            new() { FirstOffset = 102, LastOffset = 102, DeliveryCount = 2 },
            new() { FirstOffset = 104, LastOffset = 104, DeliveryCount = 2 },
            new() { FirstOffset = 106, LastOffset = 106, DeliveryCount = 2 }
        ];
        using ShareConsumeBatch<int, int> replacement = await consumer.ParseRecordBatchAsync(
            original.TopicPartition, CreateSource(8), acquired, 8, default);
        tracker.Register(replacement);
        foreach (ShareBatchRecord<int, int> record in replacement)
        {
            replacement.Acknowledge(record, AcknowledgeType.Release);
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush();
        // The renewed odd offsets stay out of the payload; type 0 would archive them as gaps.
        List<AcknowledgementBatchData> released = wire[original.TopicPartition];
        await Assert.That(released.Select(static batch => batch.FirstOffset)).IsEquivalentTo(new long[] { 100, 102, 104, 106 });
        foreach (AcknowledgementBatchData batch in released)
        {
            await Assert.That(batch.LastOffset).IsEqualTo(batch.FirstOffset);
            await Assert.That(batch.AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
        }

        tracker.ApplySuccessfulAcknowledgements(wire);
        replacement.Dispose();

        var offsets = new List<long>();
        foreach (ShareConsumeBatch<int, int> replay in tracker.GetReplays(8)!)
        {
            foreach (ShareBatchRecord<int, int> record in replay)
            {
                offsets.Add(record.Offset);
                replay.Acknowledge(record);
            }

            replay.Dispose();
        }

        await Assert.That(offsets).IsEquivalentTo(new long[] { 101, 103, 105, 107 });
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
        await Assert.That(tracker.HasPending).IsFalse();
    }

    [Test]
    public async Task Tracker_LateAcknowledgementInOpenLeaseExtendsFlushBounds()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        _ = records.MoveNext();
        batch.Acknowledge(records.Current);
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        _ = records.MoveNext();
        _ = records.MoveNext();
        batch.Acknowledge(records.Current, AcknowledgeType.Release);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> wire = tracker.Flush();
        await Assert.That(wire[batch.TopicPartition][0].FirstOffset).IsEqualTo(102);
        await Assert.That(wire[batch.TopicPartition][0].AcknowledgeTypes).IsEquivalentTo(new byte[] { 2 });
        tracker.ApplySuccessfulAcknowledgements(wire);
        batch.Dispose();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_CompletedTailDoesNotGrowIndexBehindLongLivedRenewal()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        var partition = new TopicPartition("batch", 0);
        using ShareConsumeBatch<int, int> retained = await consumer.ParseRecordBatchAsync(
            partition, CreateSource(1), Acquired(100, 100), 1, default);
        tracker.Register(retained);
        foreach (ShareBatchRecord<int, int> record in retained)
        {
            retained.Acknowledge(record, AcknowledgeType.Renew);
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        retained.Dispose();
        for (int offset = 101; offset < 1125; offset++)
        {
            RecordBatch source = CreateSource(1);
            source.BaseOffset = offset;
            using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
                partition, source, Acquired(offset, offset), 1, default);
            tracker.Register(batch);
            foreach (ShareBatchRecord<int, int> record in batch)
            {
                batch.Acknowledge(record);
            }

            batch.Dispose();
            tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        }

        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(1);
        ShareBatchAcknowledgements<int, int>.PartitionIndex index = retained.Storage.PartitionIndex!;
        var slots = (Array)index.GetType().GetField("_records",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(index)!;
        await Assert.That(slots.Length).IsLessThanOrEqualTo(32);
        foreach (ShareConsumeBatch<int, int> replay in tracker.GetReplays(1)!)
        {
            foreach (ShareBatchRecord<int, int> record in replay)
            {
                replay.Acknowledge(record);
            }

            replay.Dispose();
        }

        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Tracker_OriginalLeaseCanCloseWhileRenewalReplayRemainsOpen()
    {
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(ShareAcknowledgementMode.Explicit);
        using var tracker = new ShareBatchAcknowledgements<int, int>();
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition("batch", 0), CreateSource(3), Acquired(100, 102), 3, default);
        tracker.Register(batch);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        _ = records.MoveNext();
        batch.Acknowledge(records.Current, AcknowledgeType.Renew);
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        ShareConsumeBatch<int, int> replay = tracker.GetReplays(1)![0];
        batch.Dispose();
        await Assert.That(batch.Storage.TrackedCount).IsEqualTo(1);
        ShareConsumeBatch<int, int>.Enumerator renewed = replay.GetEnumerator();
        await Assert.That(renewed.MoveNext()).IsTrue();
        await Assert.That(renewed.Current.Offset).IsEqualTo(100);
        replay.Acknowledge(renewed.Current);
        replay.Dispose();
        tracker.ApplySuccessfulAcknowledgements(tracker.Flush());
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    private static KafkaShareConsumer<int, int> CreateConsumer(
        ShareAcknowledgementMode mode, IDeserializer<int>? key = null, IDeserializer<int>? value = null)
    {
        return new(new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "batch-parser",
            AcknowledgementMode = mode
        }, key ?? Serializers.Int32, value ?? Serializers.Int32);
    }

    private static ShareFetchAcquiredRecords[] Acquired(long first, long last)
    {
        return [new ShareFetchAcquiredRecords { FirstOffset = first, LastOffset = last, DeliveryCount = 4 }];
    }

    private static RecordBatch CreateSource(int count, int[]? offsets = null,
        RecordBatchAttributes attributes = RecordBatchAttributes.None, long baseTimestamp = 1000,
        long maxTimestamp = 0)
    {
        var records = new Record[count];
        for (int index = 0; index < count; index++)
        {
            var key = new ArrayBufferWriter<byte>();
            var value = new ArrayBufferWriter<byte>();
            Serializers.Int32.Serialize(index, ref key, default);
            Serializers.Int32.Serialize(index + 1, ref value, default);
            records[index] = new Record
            {
                OffsetDelta = offsets?[index] ?? index,
                TimestampDelta = index,
                Key = key.WrittenMemory,
                Value = value.WrittenMemory,
                Headers = [new Header("kind", "test"u8.ToArray())],
                HeaderCount = 1
            };
        }

        using var source = new RecordBatch
        {
            BaseOffset = 100,
            Attributes = attributes,
            BaseTimestamp = baseTimestamp,
            MaxTimestamp = maxTimestamp,
            Records = records
        };
        var output = new ArrayBufferWriter<byte>();
        source.Write(output);
        var reader = new KafkaProtocolReader(output.WrittenMemory);
        return RecordBatch.Read(ref reader);
    }

    private static RecordBatch WrapRawRecords(ReadOnlyMemory<byte> raw, int declaredCount)
    {
        using var source = new RecordBatch { BaseOffset = 100, Records = new Record[declaredCount] };
        source.SetPreEncodedRecords(raw);
        var buffer = new ArrayBufferWriter<byte>();
        source.Write(buffer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        return RecordBatch.Read(ref reader);
    }

    private sealed class CountingDeserializer : IDeserializer<int>
    {
        internal int Calls;
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            Calls++;
            return Serializers.Int32.Deserialize(data, context);
        }
    }

    private sealed class CancellingDeserializer(CancellationTokenSource cancellation)
        : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        private bool _prepared;
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return 1;
        }
        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = 1;
            return _prepared;
        }
        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            _prepared = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ColdDeserializer : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        private int _prepared = -1;
        internal int Preparations;
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            throw new InvalidOperationException("The preparation-aware path must be used.");
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = Serializers.Int32.Deserialize(data, context);
            return value == _prepared;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            _prepared = Serializers.Int32.Deserialize(data, context);
            Preparations++;
        }
    }
}
