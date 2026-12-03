namespace Dekaf.ShareConsumer;

/// <summary>
/// Reports the broker outcome for one acquired topic ID and partition in a completed share-consumer
/// acknowledgement commit.
/// </summary>
public readonly struct ShareAcknowledgementCommitResult
{
    internal static ShareAcknowledgementCommitResult FromBatches(TopicPartition partition, List<AcknowledgementBatchData> batches, Exception? exception)
    {
        Guid topicId = (batches as AcquisitionBatches)?.AcquisitionTopic?.TopicId ?? Guid.Empty;
        return new ShareAcknowledgementCommitResult(partition, new ShareAcknowledgedOffsets(batches), exception, topicId);
    }

    internal ShareAcknowledgementCommitResult(
        TopicPartition topicPartition,
        ShareAcknowledgedOffsets offsets,
        Exception? exception, Guid topicId = default)
    {
        TopicPartition = topicPartition;
        TopicId = topicId;
        Offsets = offsets;
        Exception = exception;
    }

    /// <summary>
    /// Gets the topic-partition whose acknowledgements completed.
    /// </summary>
    public TopicPartition TopicPartition
    {
        get;
    }

    /// <summary>Gets the acquired topic ID, or <see cref="Guid.Empty"/> when unavailable.</summary>
    public Guid TopicId
    {
        get;
    }

    /// <summary>
    /// Gets an allocation-free view of the acknowledged offsets in ascending order.
    /// </summary>
    public ShareAcknowledgedOffsets Offsets
    {
        get;
    }

    /// <summary>
    /// Gets the final exception after broker retries, or <see langword="null"/> when all
    /// acknowledgements for this acquisition topic ID and partition succeeded.
    /// </summary>
    public Exception? Exception
    {
        get;
    }

    /// <summary>
    /// Gets whether all acknowledgements for this acquisition topic ID and partition succeeded.
    /// </summary>
    public bool Succeeded => Exception is null;
}
