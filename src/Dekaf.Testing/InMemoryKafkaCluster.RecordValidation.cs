using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // The broker's default for max.message.bytes.
    private const int DefaultMaxMessageBytes = 1_048_588;

    /// <summary>
    /// The check of the real producer, which never sends a record that needs a request above its limit.
    /// </summary>
    private static void ThrowIfRequestTooLarge(
        string topic,
        int partition,
        byte[] key,
        bool isKeyNull,
        byte[] value,
        bool isValueNull,
        Header[]? headers,
        string? transactionalId,
        int maxRequestSize)
    {
        RecordAccumulator.ThrowIfRecordExceedsMaxRequestSizeSlow(
            topic,
            partition,
            isKeyNull,
            key.Length,
            isValueNull,
            value.Length,
            headers,
            headers?.Length ?? 0,
            maxRequestSize,
            ProduceRequestSizeCalculator.GetConservativeSingleBatchFixedSize(transactionalId, topic));
    }

    /// <summary>
    /// Returns the error that a broker reports for the record. The broker checks the size first. It limits the size
    /// of a batch, and the real producer splits a batch that is too large, so a record only has to fit on its own.
    /// </summary>
    private static ErrorCode ValidateRecord(
        TopicState topic,
        byte[] key,
        bool isKeyNull,
        byte[] value,
        bool isValueNull,
        Header[]? headers)
    {
        int bodySize = Record.ComputeBodySize(
            timestampDelta: 0,
            offsetDelta: 0,
            isKeyNull,
            key.Length,
            isValueNull,
            value.Length,
            headers,
            headers?.Length ?? 0);
        int batchSize = checked(RecordBatch.TotalBatchHeaderSize + Record.VarIntSize(bodySize) + bodySize);
        if (batchSize > topic.MaxMessageBytes)
        {
            return ErrorCode.MessageTooLarge;
        }

        return isKeyNull && topic.IsCompacted ? ErrorCode.InvalidRecord : ErrorCode.None;
    }

    // Same exception types as the real producer.
    private static KafkaException CreateRejectedRecordException(ErrorCode error, string topic, int partition)
    {
        string message = $"Produce failed: {error}";
        return error == ErrorCode.MessageTooLarge
            ? new ProduceException(error, message)
            {
                Topic = topic,
                Partition = partition
            }
            : KafkaException.FromErrorCode(error, message);
    }
}
