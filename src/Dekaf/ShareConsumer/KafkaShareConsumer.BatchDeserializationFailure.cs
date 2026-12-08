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

    // Keeps the responses for the next poll, which continues at the cursor. Close and Unsubscribe
    // abandon a detached fetch, so a consumer that already stopped must not detach another one.
    private void DetachFetchAt(
        List<Task<ShareFetchBrokerResult>> fetchTasks, ShareFetchBrokerResult[] fetchResults, BatchFetchCursor cursor)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0 || _subscriptionSnapshot.Count == 0)
        {
            return;
        }

        _detachedFetch = new DetachedShareFetch(fetchTasks, null, 0)
        {
            Results = fetchResults,
            BatchCursor = cursor
        };
    }

    /// <summary>The first record of a producer batch that is not parsed yet.</summary>
    private readonly record struct BatchParserPosition(int ByteOffset, int ParsedCount, int PreviousOffsetDelta)
    {
        internal static BatchParserPosition Start => new(0, 0, -1);
    }

    private sealed record BatchDeserializationFailure(RecordDeserializationException Exception, BatchParserPosition Next);

    /// <summary>
    /// Where the next poll continues in a fetch. The producer batch is decoded again from the response,
    /// because the batch delivered before the failure owns the decoded one.
    /// </summary>
    private sealed record BatchFetchCursor(
        int BrokerIndex, int TopicIndex, int PartitionIndex,
        int BatchByteOffset, BatchParserPosition Position, long NextGapOffset, int GapRangeIndex)
    {
        internal bool IsAt(int brokerIndex, int topicIndex)
        {
            return BrokerIndex == brokerIndex && TopicIndex == topicIndex;
        }

        internal bool IsAt(int brokerIndex, int topicIndex, int partitionIndex)
        {
            return IsAt(brokerIndex, topicIndex) && PartitionIndex == partitionIndex;
        }
    }
}
