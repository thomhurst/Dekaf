using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.ShareConsumer;

// A record that its deserializer rejects ends the parsed window. The records before it are delivered
// first, then the poll throws. The records after it stay undisclosed for the next poll.
internal sealed partial class KafkaShareConsumer<TKey, TValue>
{
    // Follows every buffered record; nothing more is parsed until it is thrown or discarded.
    private RecordDeserializationException? _deserializationFailure;
    private long _deserializationFailureReceivedTimestamp;

    // A batch the parser could not decode and stepped past (SkipUnreadableBatch). The poll throws it
    // once the records parsed before it are delivered.
    private ConsumeException? _skippedBatchFailure;
    private TopicPartition _skippedBatchPartition;
    private long _skippedBatchLastOffset;

    private void CaptureDeserializationFailure(
        SerializationComponent component,
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        RecordBatch batch,
        in Record record,
        int deliveryCount,
        Exception exception)
    {
        long offset = batch.BaseOffset + record.OffsetDelta;
        var failure = new RecordDeserializationException(
            component == SerializationComponent.Key ? DeserializationExceptionOrigin.Key : DeserializationExceptionOrigin.Value,
            new TopicPartition(topicInfo.Name, partition.PartitionIndex),
            offset,
            batch.GetRecordTimestamp(record.TimestampDelta),
            (batch.Attributes & RecordBatchAttributes.TimestampTypeLogAppendTime) != 0
                ? TimestampType.LogAppendTime
                : TimestampType.CreateTime,
            record.Key,
            record.IsKeyNull,
            record.Value,
            record.IsValueNull,
            record.Headers,
            record.HeaderCount,
            exception);
        failure.ShareRecord = ShareConsumeResult<TKey, TValue>.CreateUndeserialized(failure, deliveryCount, topicInfo);
        _deserializationFailure = failure;
    }

    // The parser stopped at the record that needed preparation.
    private void CapturePreparationFailure(
        SerializationComponent component,
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        ref DeserializerPreparationParserState parserState,
        Exception exception)
    {
        RecordBatch batch = parserState.CurrentBatch!;
        Record record = batch.Records[parserState.RecordIndex];
        ActiveAcquiredRange acquiredRange = default;
        int deliveryCount = acquiredRange.GetDeliveryCount(
            partition.AcquiredRecords, batch.BaseOffset + record.OffsetDelta, ref parserState.AcquiredRecordIndex);
        CaptureDeserializationFailure(component, topicInfo, partition, batch, in record, deliveryCount, exception);
        parserState.RecordIndex++;
        if (parserState.RecordIndex >= batch.Records.Count)
        {
            // Finish the partition as the parser does, so the next poll fetches instead of resuming here.
            // The poll window can already have found a truncated tail, whose offsets must not become gaps.
            CompleteParsedBatch(topicInfo, partition, ref parserState);
            TrackTrailingGaps(topicInfo, partition, ref parserState);
        }

        if (_activeTelemetryFetch is { } telemetryFetch)
        {
            // The records before this one are delivered, so this window's accounting is complete.
            ShareMetrics!.Parsed(telemetryFetch, telemetryFetch.PendingBytes, telemetryFetch.PendingRecords);
            telemetryFetch.ResetPending();
        }
    }

    private void ThrowDeserializationFailure()
    {
        RecordDeserializationException failure = _deserializationFailure!;
        _acquisitionStartedTimestamp = _deserializationFailureReceivedTimestamp;
        RemoveRenewedDeserializationFailure();
        ReleaseDeserializationFailure();
        throw failure;
    }

    // The broker delivered the record again, which ends an earlier renewal of it.
    private void RemoveRenewedDeserializationFailure()
    {
        if (_deserializationFailure?.ShareRecord is ShareConsumeResult<TKey, TValue> record)
        {
            RemoveRenewedRecord(record.AcquiredPartition, record.Offset);
        }
    }

    // Release is the outcome unless the application acknowledges the record before the next poll or
    // commit. Tracking it also lets an implicit-mode consumer acknowledge the record.
    private void ReleaseDeserializationFailure()
    {
        var record = (ShareConsumeResult<TKey, TValue>)_deserializationFailure!.ShareRecord!;
        _deserializationFailure = null;
        _ackTracker.ReleaseUndeliveredRecords(
            new TopicPartition(record.Topic, record.Partition), record.Offset, record.Offset, record.AcquisitionTopic);
    }
}
