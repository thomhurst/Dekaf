namespace Dekaf.Mirroring;

/// <summary>
/// Reads MirrorMaker 2's heartbeats, offset-syncs and checkpoints topics on one Kafka cluster and
/// translates consumer offsets between mirrored clusters. The equivalent of MirrorMaker 2's
/// <c>MirrorClient</c> and <c>RemoteClusterUtils</c>.
/// </summary>
/// <remarks>
/// <para>
/// Create one with <see cref="KafkaClientMirroringExtensions.CreateMirrorClient"/> for the cluster to
/// read. Every call reads the topics again from the start, so results are a snapshot: MirrorMaker 2
/// keeps replicating, and a translated offset can be behind the group's current position. Calls
/// are safe to run concurrently.
/// </para>
/// <para>
/// In a disaster-recovery failover, the source cluster can be unavailable. Use
/// <see cref="RemoteConsumerOffsetsAsync"/> on the target cluster, which needs only the checkpoints
/// that MirrorMaker 2 wrote there. <see cref="TranslateConsumerGroupOffsetsAsync"/> reads the source
/// cluster, so use it for a planned migration while both clusters are up.
/// </para>
/// </remarks>
public interface IMirrorClient
{
    /// <summary>
    /// Gets the policy that names replicated and internal topics.
    /// </summary>
    IReplicationPolicy ReplicationPolicy
    {
        get;
    }

    /// <summary>
    /// Reads the checkpoints that MirrorMaker 2 wrote on this cluster for consumer groups of the
    /// cluster named <paramref name="sourceClusterAlias"/>, and returns the latest checkpoint of
    /// each group and partition.
    /// </summary>
    /// <exception cref="Errors.KafkaException">
    /// The checkpoints topic does not exist on this cluster or cannot be read. Check the cluster alias.
    /// </exception>
    /// <exception cref="MirrorRecordFormatException">A record is not a checkpoint.</exception>
    ValueTask<IReadOnlyList<MirrorCheckpoint>> ReadCheckpointsAsync(
        string sourceClusterAlias,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a consumer group's offsets on this cluster, translated by MirrorMaker 2 from its
    /// committed offsets on the cluster named <paramref name="sourceClusterAlias"/>. The equivalent of
    /// <c>RemoteClusterUtils.translateOffsets</c>.
    /// </summary>
    /// <returns>
    /// The translated offsets, keyed by the replicated topic partition on this cluster, with the
    /// committed metadata. Pass the values to <c>IAdminClient.AlterConsumerGroupOffsetsAsync</c>, or
    /// seek a consumer to them. Empty when MirrorMaker 2 has no checkpoint for the group.
    /// </returns>
    /// <exception cref="Errors.KafkaException">
    /// The checkpoints topic does not exist on this cluster or cannot be read. Check the cluster alias.
    /// </exception>
    /// <exception cref="MirrorRecordFormatException">A record is not a checkpoint.</exception>
    ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> RemoteConsumerOffsetsAsync(
        string consumerGroupId,
        string sourceClusterAlias,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the offset syncs that MirrorMaker 2 wrote on this cluster for replication to the cluster
    /// named <paramref name="targetClusterAlias"/>.
    /// </summary>
    /// <remarks>
    /// MirrorMaker 2 writes the offset-syncs topic on the source cluster, unless it is configured
    /// with <c>offset-syncs.topic.location = target</c>.
    /// </remarks>
    /// <exception cref="Errors.KafkaException">
    /// The offset-syncs topic does not exist on this cluster or cannot be read. Check the cluster alias.
    /// </exception>
    /// <exception cref="MirrorRecordFormatException">A record is not an offset sync.</exception>
    ValueTask<OffsetSyncHistory> ReadOffsetSyncsAsync(
        string targetClusterAlias,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Translates a consumer group's committed offsets on this cluster, the source cluster, to the
    /// cluster named <paramref name="targetClusterAlias"/>, with the offset syncs stored on this cluster.
    /// </summary>
    /// <param name="consumerGroupId">The consumer group on this cluster.</param>
    /// <param name="sourceClusterAlias">The alias MirrorMaker 2 uses for this cluster.</param>
    /// <param name="targetClusterAlias">The alias MirrorMaker 2 uses for the target cluster.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="Errors.KafkaException">
    /// The offset-syncs topic does not exist on this cluster or cannot be read. Check the cluster
    /// aliases and <c>offset-syncs.topic.location</c>.
    /// </exception>
    ValueTask<MirroredConsumerGroupOffsets> TranslateConsumerGroupOffsetsAsync(
        string consumerGroupId,
        string sourceClusterAlias,
        string targetClusterAlias,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the heartbeats topics on this cluster, local and replicated.
    /// </summary>
    ValueTask<IReadOnlySet<string>> HeartbeatTopicsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the checkpoints topics on this cluster.
    /// </summary>
    ValueTask<IReadOnlySet<string>> CheckpointTopicsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the aliases of the clusters that replicate to this cluster, directly or through other
    /// clusters, found from the replicated heartbeats topics.
    /// </summary>
    ValueTask<IReadOnlySet<string>> UpstreamClustersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the number of replication hops from the cluster named <paramref name="upstreamClusterAlias"/>
    /// to this cluster, found from the replicated heartbeats topics, or <c>-1</c> when it does not
    /// replicate to this cluster.
    /// </summary>
    ValueTask<int> ReplicationHopsAsync(string upstreamClusterAlias, CancellationToken cancellationToken = default);
}
