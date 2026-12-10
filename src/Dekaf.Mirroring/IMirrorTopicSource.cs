namespace Dekaf.Mirroring;

/// <summary>
/// The cluster operations that <see cref="MirrorClient"/> needs, so that its logic can be tested
/// without a cluster.
/// </summary>
internal interface IMirrorTopicSource
{
    ValueTask<IReadOnlyList<string>> ListTopicsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads every committed record of a topic that exists when the call starts, up to the end
    /// offsets read when the call starts. Records of one partition are in offset order.
    /// </summary>
    ValueTask<IReadOnlyList<MirrorTopicRecord>> ReadTopicAsync(string topic, CancellationToken cancellationToken);

    ValueTask<IReadOnlyDictionary<TopicPartition, long>> ListConsumerGroupOffsetsAsync(
        string consumerGroupId,
        CancellationToken cancellationToken);
}

internal readonly record struct MirrorTopicRecord(int Partition, long Offset, byte[]? Key, byte[]? Value);
