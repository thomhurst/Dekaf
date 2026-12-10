namespace Dekaf.Mirroring;

/// <summary>
/// One record of a MirrorMaker 2 offset-syncs topic: the offset of a source record and the offset
/// of its copy on the target cluster.
/// </summary>
/// <param name="SourcePartition">The topic partition on the source cluster.</param>
/// <param name="UpstreamOffset">The offset of the record on the source cluster.</param>
/// <param name="DownstreamOffset">The offset of the replicated record on the target cluster.</param>
public readonly record struct MirrorOffsetSync(TopicPartition SourcePartition, long UpstreamOffset, long DownstreamOffset);
