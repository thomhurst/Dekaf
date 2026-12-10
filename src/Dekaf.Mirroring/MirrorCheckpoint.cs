namespace Dekaf.Mirroring;

/// <summary>
/// One record of a MirrorMaker 2 checkpoints topic: a consumer group's committed offset on the
/// source cluster and MirrorMaker 2's translation of it for the target cluster.
/// </summary>
/// <param name="ConsumerGroupId">The consumer group.</param>
/// <param name="Partition">The replicated topic partition on the target cluster, for example <c>us-west.orders</c>.</param>
/// <param name="UpstreamOffset">The group's committed offset on the source cluster.</param>
/// <param name="DownstreamOffset">The translated offset on the target cluster.</param>
/// <param name="Metadata">The metadata committed with the offset on the source cluster.</param>
public sealed record MirrorCheckpoint(
    string ConsumerGroupId,
    TopicPartition Partition,
    long UpstreamOffset,
    long DownstreamOffset,
    string Metadata)
{
    /// <summary>
    /// Gets the translated offset as a <see cref="TopicPartitionOffset"/> for the target cluster,
    /// with the committed metadata.
    /// </summary>
    public TopicPartitionOffset ToTopicPartitionOffset()
    {
        return new TopicPartitionOffset(Partition.Topic, Partition.Partition, DownstreamOffset)
        {
            Metadata = Metadata
        };
    }
}
