using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.ShareConsumer;

// A record that its deserializer rejects ends the batch before it. PollBatchesAsync yields the records
// before it, throws, and keeps the fetch detached so the next poll continues after it. Everything here
// runs only for a failed or cancelled batch.
internal sealed partial class KafkaShareConsumer<TKey, TValue>
{
    // Handed from the batch parser to PollBatchesAsync, which takes it as soon as the parser returns.
    private BatchDeserializationFailure? _batchDeserializationFailure;

    // The record loop does not keep the failed record for its handler, so read it again.
    private void CaptureBatchDeserializationFailure(
        TopicPartition partition, RecordBatch source, in BorrowedParserState state, Exception exception)
    {
        var reader = new KafkaProtocolReader(source.GetUnparsedRecordData()[state.RecordByteOffset..]);
        ShareBatchRecordData raw = ShareBatchRecordReader.Read(ref reader);
        CaptureBatchDeserializationFailure(
            state.Stage == BorrowedRecordStage.Key ? SerializationComponent.Key : SerializationComponent.Value,
            partition, source, in raw, in state, exception);
    }

    private void CaptureBatchDeserializationFailure(
        SerializationComponent component,
        TopicPartition partition,
        RecordBatch source,
        in ShareBatchRecordData raw,
        in BorrowedParserState state,
        Exception exception)
    {
        var headers = new Header[raw.HeaderCount];
        var reader = new KafkaProtocolReader(raw.HeaderBytes);
        for (int index = 0; index < headers.Length; index++)
        {
            headers[index] = HeaderProtocol.Read(ref reader, raw.HeaderBytes.Length);
        }

        // The exception copies the record, so it stays readable after the batch storage is released.
        var failure = new RecordDeserializationException(
            component == SerializationComponent.Key ? DeserializationExceptionOrigin.Key : DeserializationExceptionOrigin.Value,
            partition,
            source.BaseOffset + raw.OffsetDelta,
            source.GetRecordTimestamp(raw.TimestampDelta),
            (source.Attributes & RecordBatchAttributes.TimestampTypeLogAppendTime) != 0
                ? TimestampType.LogAppendTime
                : TimestampType.CreateTime,
            raw.Key,
            raw.IsKeyNull,
            raw.Value,
            raw.IsValueNull,
            headers,
            headers.Length,
            exception);
        _batchDeserializationFailure = new BatchDeserializationFailure(
            failure, new BatchParserPosition(state.ByteOffset, state.ParsedCount, state.PreviousOffsetDelta));
    }

    private BatchDeserializationFailure? TakeBatchDeserializationFailure()
    {
        BatchDeserializationFailure? failure = _batchDeserializationFailure;
        _batchDeserializationFailure = null;
        return failure;
    }

    // The failed offset holds a record, so only the acquired offsets below it are gaps.
    private long TrackGapsBeforeFailure(TopicPartition partition, TopicInfo topicInfo,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, ref int rangeIndex, long failedOffset, long nextGapOffset)
    {
        if (nextGapOffset < failedOffset)
        {
            TrackAcquiredGaps(partition, topicInfo, acquiredRecords, ref rangeIndex, nextGapOffset, failedOffset - 1);
        }

        return Math.Max(nextGapOffset, failedOffset + 1);
    }

    // Release is the outcome unless the application acknowledges the exception before the next poll or
    // commit. The record gets its own storage, so it is sent, retried and superseded like a delivered one.
    private void ReleaseBatchDeserializationFailure(RecordDeserializationException failure, TopicInfo topicInfo)
    {
        var source = RecordBatch.RentFromPool();
        source.BaseOffset = failure.Offset;
        var storage = new ShareBatchStorage<TKey, TValue>(failure.TopicPartition, source, 1, _options.AcknowledgementMode)
        {
            Count = 1
        };
        using var lease = new ShareConsumeBatch<TKey, TValue>(storage);
        _batchAcknowledgements!.Register(lease, topicInfo);
        storage.Deliver(0);
        storage.Acknowledge(0, AcknowledgeType.Release);
        failure.ShareRecord = storage;
    }

    // A batch the consumer cannot decode is released at once, so the broker delivers it again without waiting for
    // the acquisition lock, and archives it at the delivery count limit. Its acquired offsets get storage of their
    // own, so the release is sent, retried and superseded like a delivered record's. Error path only.
    private void ReleaseUnreadableBatch(TopicPartition partition, TopicInfo topicInfo,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, long firstOffset, long lastOffset)
    {
        int count = 0;
        foreach (ShareFetchAcquiredRecords range in acquiredRecords)
        {
            long first = Math.Max(range.FirstOffset, firstOffset);
            long last = Math.Min(range.LastOffset, lastOffset);
            if (first <= last)
            {
                count = checked(count + (int)(last - first + 1));
            }
        }

        if (count == 0)
        {
            return;
        }

        var source = RecordBatch.RentFromPool();
        source.BaseOffset = firstOffset;
        var storage = new ShareBatchStorage<TKey, TValue>(partition, source, count, _options.AcknowledgementMode)
        {
            Count = count
        };
        int index = 0;
        foreach (ShareFetchAcquiredRecords range in acquiredRecords)
        {
            long last = Math.Min(range.LastOffset, lastOffset);
            for (long offset = Math.Max(range.FirstOffset, firstOffset); offset <= last; offset++)
            {
                storage.Entries[index++].Raw = new ShareBatchRecordData { OffsetDelta = checked((int)(offset - firstOffset)) };
            }
        }

        using var lease = new ShareConsumeBatch<TKey, TValue>(storage);
        _batchAcknowledgements!.Register(lease, topicInfo);
        for (index = 0; index < count; index++)
        {
            storage.Deliver(index);
            storage.Acknowledge(index, AcknowledgeType.Release);
        }
    }

    internal bool IsTrackedByAnotherConsumer(ShareBatchStorage<TKey, TValue> storage)
    {
        return storage.Tracker is { } tracker && !ReferenceEquals(tracker, _batchAcknowledgements);
    }

    /// <summary>The first record of a producer batch that is not parsed yet.</summary>
    private readonly record struct BatchParserPosition(int ByteOffset, int ParsedCount, int PreviousOffsetDelta)
    {
        internal static BatchParserPosition Start => new(0, 0, -1);
    }

    private sealed record BatchDeserializationFailure(RecordDeserializationException Exception, BatchParserPosition Next);
}
