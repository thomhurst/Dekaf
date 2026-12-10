namespace Dekaf.Mirroring;

/// <summary>
/// The offset syncs of one MirrorMaker 2 replication flow, indexed for offset translation.
/// </summary>
/// <remarks>
/// <para>
/// Add offset syncs in the order they were written to the offset-syncs topic, or read them with
/// <see cref="IMirrorClient.ReadOffsetSyncsAsync"/>. A translation uses the nearest offset sync at
/// or before the requested offset, as MirrorMaker 2 does for its checkpoints, so a translated offset
/// is never after the true position: a consumer can receive some records again but skips none.
/// </para>
/// <para>
/// When an offset sync moves backwards on either cluster, or a later source offset maps to the
/// same target offset (the source or target topic was truncated, deleted and recreated, or
/// MirrorMaker 2 restarted from an earlier position), the earlier offset syncs of that partition
/// no longer describe the logs and are discarded.
/// </para>
/// <para>
/// The translation is a snapshot: MirrorMaker 2 keeps replicating after it is read. Instances are
/// not safe for concurrent use while syncs are added.
/// </para>
/// </remarks>
public sealed class OffsetSyncHistory
{
    private readonly Dictionary<TopicPartition, List<MirrorOffsetSync>> _syncs = [];

    /// <summary>
    /// Gets the source partitions that have at least one offset sync.
    /// </summary>
    public IReadOnlyCollection<TopicPartition> Partitions => _syncs.Keys;

    /// <summary>
    /// Adds an offset sync. Add syncs in the order MirrorMaker 2 wrote them.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">An offset or the partition is negative.</exception>
    public void Add(MirrorOffsetSync offsetSync)
    {
        ArgumentNullException.ThrowIfNull(offsetSync.SourcePartition.Topic, nameof(offsetSync));
        ArgumentOutOfRangeException.ThrowIfNegative(offsetSync.SourcePartition.Partition, nameof(offsetSync));
        ArgumentOutOfRangeException.ThrowIfNegative(offsetSync.UpstreamOffset, nameof(offsetSync));
        ArgumentOutOfRangeException.ThrowIfNegative(offsetSync.DownstreamOffset, nameof(offsetSync));

        if (!_syncs.TryGetValue(offsetSync.SourcePartition, out List<MirrorOffsetSync>? partitionSyncs))
        {
            _syncs.Add(offsetSync.SourcePartition, [offsetSync]);
            return;
        }

        MirrorOffsetSync latest = partitionSyncs[^1];
        if (offsetSync.UpstreamOffset < latest.UpstreamOffset
            || offsetSync.DownstreamOffset < latest.DownstreamOffset
            || (offsetSync.DownstreamOffset == latest.DownstreamOffset && offsetSync.UpstreamOffset > latest.UpstreamOffset))
        {
            // A log was truncated or recreated: earlier syncs no longer map one log onto the other.
            // Two source records at one target offset mean the same, because replication writes
            // every later source record after the earlier one.
            partitionSyncs.Clear();
            partitionSyncs.Add(offsetSync);
        }
        else if (offsetSync.UpstreamOffset == latest.UpstreamOffset)
        {
            partitionSyncs[^1] = offsetSync;
        }
        else
        {
            partitionSyncs.Add(offsetSync);
        }
    }

    /// <summary>
    /// Gets the most recent offset sync of a source partition.
    /// </summary>
    public bool TryGetLatest(TopicPartition sourcePartition, out MirrorOffsetSync offsetSync)
    {
        if (_syncs.TryGetValue(sourcePartition, out List<MirrorOffsetSync>? partitionSyncs))
        {
            offsetSync = partitionSyncs[^1];
            return true;
        }

        offsetSync = default;
        return false;
    }

    /// <summary>
    /// Translates an offset of a source partition to the offset of its replica on the target cluster.
    /// </summary>
    /// <param name="sourcePartition">The topic partition on the source cluster.</param>
    /// <param name="upstreamOffset">
    /// The offset on the source cluster, such as a consumer group's committed offset (the next
    /// record to consume).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="upstreamOffset"/> is negative.</exception>
    public OffsetTranslation Translate(TopicPartition sourcePartition, long upstreamOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(upstreamOffset);

        if (!_syncs.TryGetValue(sourcePartition, out List<MirrorOffsetSync>? partitionSyncs))
        {
            return new OffsetTranslation(OffsetTranslationStatus.NoSync, -1, null);
        }

        int index = FindLastAtOrBefore(partitionSyncs, upstreamOffset);
        if (index < 0)
        {
            return new OffsetTranslation(OffsetTranslationStatus.BeforeOldestSync, -1, partitionSyncs[0]);
        }

        MirrorOffsetSync sync = partitionSyncs[index];
        return sync.UpstreamOffset == upstreamOffset
            ? new OffsetTranslation(OffsetTranslationStatus.Exact, sync.DownstreamOffset, sync)
            : new OffsetTranslation(OffsetTranslationStatus.AfterSync, sync.DownstreamOffset + 1, sync);
    }

    /// <summary>
    /// Translates a consumer group's committed offsets on the source cluster to the replicated
    /// topic partitions on the target cluster.
    /// </summary>
    /// <param name="sourceOffsets">
    /// The group's committed offsets on the source cluster, for example from
    /// <c>IAdminClient.ListConsumerGroupOffsetsAsync</c>. Negative offsets (no committed offset)
    /// are ignored.
    /// </param>
    /// <param name="sourceClusterAlias">The alias MirrorMaker 2 uses for the source cluster.</param>
    /// <param name="replicationPolicy">
    /// The policy that names replicated topics; <see langword="null"/> for <see cref="DefaultReplicationPolicy"/>.
    /// </param>
    public MirroredConsumerGroupOffsets TranslateConsumerGroupOffsets(
        IReadOnlyDictionary<TopicPartition, long> sourceOffsets,
        string sourceClusterAlias,
        IReplicationPolicy? replicationPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(sourceOffsets);
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);

        replicationPolicy ??= new DefaultReplicationPolicy();
        var offsets = new Dictionary<TopicPartition, TopicPartitionOffset>();
        var untranslated = new Dictionary<TopicPartition, OffsetTranslation>();
        foreach (KeyValuePair<TopicPartition, long> sourceOffset in sourceOffsets)
        {
            if (sourceOffset.Value < 0)
            {
                continue;
            }

            OffsetTranslation translation = Translate(sourceOffset.Key, sourceOffset.Value);
            if (!translation.IsTranslated)
            {
                untranslated.Add(sourceOffset.Key, translation);
                continue;
            }

            string remoteTopic = replicationPolicy.FormatRemoteTopic(sourceClusterAlias, sourceOffset.Key.Topic);
            var remotePartition = new TopicPartition(remoteTopic, sourceOffset.Key.Partition);
            offsets[remotePartition] = new TopicPartitionOffset(remoteTopic, remotePartition.Partition, translation.DownstreamOffset);
        }

        return new MirroredConsumerGroupOffsets(offsets, untranslated);
    }

    private static int FindLastAtOrBefore(List<MirrorOffsetSync> syncs, long upstreamOffset)
    {
        int low = 0;
        int high = syncs.Count - 1;
        int result = -1;
        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            if (syncs[middle].UpstreamOffset <= upstreamOffset)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return result;
    }
}
