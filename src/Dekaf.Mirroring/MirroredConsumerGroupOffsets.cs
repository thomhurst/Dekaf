namespace Dekaf.Mirroring;

/// <summary>
/// A consumer group's source-cluster offsets translated to the target cluster.
/// </summary>
public sealed class MirroredConsumerGroupOffsets
{
    internal MirroredConsumerGroupOffsets(
        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets,
        IReadOnlyDictionary<TopicPartition, OffsetTranslation> untranslated)
    {
        Offsets = offsets;
        Untranslated = untranslated;
    }

    /// <summary>
    /// Gets the translated offsets, keyed by the replicated topic partition on the target cluster.
    /// Pass the values to <c>IAdminClient.AlterConsumerGroupOffsetsAsync</c> on the target cluster,
    /// or seek a consumer to them.
    /// </summary>
    public IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> Offsets
    {
        get;
    }

    /// <summary>
    /// Gets the source partitions whose offset could not be translated, keyed by the topic
    /// partition on the source cluster, with the reason.
    /// </summary>
    public IReadOnlyDictionary<TopicPartition, OffsetTranslation> Untranslated
    {
        get;
    }
}
