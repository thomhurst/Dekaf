namespace Dekaf.Mirroring;

internal sealed class MirrorClient : IMirrorClient
{
    private readonly IMirrorTopicSource _source;

    public MirrorClient(IMirrorTopicSource source, IReplicationPolicy replicationPolicy)
    {
        _source = source;
        ReplicationPolicy = replicationPolicy;
    }

    public IReplicationPolicy ReplicationPolicy
    {
        get;
    }

    public async ValueTask<IReadOnlyList<MirrorCheckpoint>> ReadCheckpointsAsync(
        string sourceClusterAlias,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);

        Dictionary<(string Group, TopicPartition Partition), MirrorCheckpoint> latest =
            await ReadLatestCheckpointsAsync(sourceClusterAlias, consumerGroupId: null, cancellationToken)
                .ConfigureAwait(false);
        return [.. latest.Values];
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> RemoteConsumerOffsetsAsync(
        string consumerGroupId,
        string sourceClusterAlias,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumerGroupId);
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);

        Dictionary<(string Group, TopicPartition Partition), MirrorCheckpoint> latest =
            await ReadLatestCheckpointsAsync(sourceClusterAlias, consumerGroupId, cancellationToken)
                .ConfigureAwait(false);
        var offsets = new Dictionary<TopicPartition, TopicPartitionOffset>(latest.Count);
        foreach (MirrorCheckpoint checkpoint in latest.Values)
        {
            // MirrorMaker 2 writes a negative offset for an offset it could not translate.
            if (checkpoint.DownstreamOffset >= 0)
            {
                offsets[checkpoint.Partition] = checkpoint.ToTopicPartitionOffset();
            }
        }

        return offsets;
    }

    public async ValueTask<OffsetSyncHistory> ReadOffsetSyncsAsync(
        string targetClusterAlias,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetClusterAlias);

        IReadOnlyList<MirrorOffsetSync> offsetSyncs = await ReadRecordsAsync(
                ReplicationPolicy.OffsetSyncsTopic(targetClusterAlias),
                static (key, value) => MirrorRecordSerializer.DeserializeOffsetSync(key, value),
                cancellationToken)
            .ConfigureAwait(false);
        var history = new OffsetSyncHistory();
        foreach (MirrorOffsetSync offsetSync in offsetSyncs)
        {
            if (offsetSync.UpstreamOffset >= 0 && offsetSync.DownstreamOffset >= 0 && offsetSync.SourcePartition.Partition >= 0)
            {
                history.Add(offsetSync);
            }
        }

        return history;
    }

    public async ValueTask<MirroredConsumerGroupOffsets> TranslateConsumerGroupOffsetsAsync(
        string consumerGroupId,
        string sourceClusterAlias,
        string targetClusterAlias,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumerGroupId);
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);
        ArgumentException.ThrowIfNullOrEmpty(targetClusterAlias);

        // Read the group's offsets first: the offset syncs read afterwards then cover every committed
        // offset that MirrorMaker 2 had replicated by the time the offsets were read.
        IReadOnlyDictionary<TopicPartition, long> sourceOffsets = await _source
            .ListConsumerGroupOffsetsAsync(consumerGroupId, cancellationToken)
            .ConfigureAwait(false);
        OffsetSyncHistory history = await ReadOffsetSyncsAsync(targetClusterAlias, cancellationToken).ConfigureAwait(false);
        return history.TranslateConsumerGroupOffsets(sourceOffsets, sourceClusterAlias, ReplicationPolicy);
    }

    public ValueTask<IReadOnlySet<string>> HeartbeatTopicsAsync(CancellationToken cancellationToken = default)
    {
        return ListTopicsAsync(ReplicationPolicy.IsHeartbeatsTopic, cancellationToken);
    }

    public ValueTask<IReadOnlySet<string>> CheckpointTopicsAsync(CancellationToken cancellationToken = default)
    {
        return ListTopicsAsync(ReplicationPolicy.IsCheckpointsTopic, cancellationToken);
    }

    public async ValueTask<IReadOnlySet<string>> UpstreamClustersAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlySet<string> heartbeatTopics = await HeartbeatTopicsAsync(cancellationToken).ConfigureAwait(false);
        var clusters = new HashSet<string>(StringComparer.Ordinal);
        foreach (string heartbeatTopic in heartbeatTopics)
        {
            clusters.UnionWith(SourceChain(heartbeatTopic));
        }

        return clusters;
    }

    public async ValueTask<int> ReplicationHopsAsync(string upstreamClusterAlias, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(upstreamClusterAlias);

        IReadOnlySet<string> heartbeatTopics = await HeartbeatTopicsAsync(cancellationToken).ConfigureAwait(false);
        int fewest = -1;
        foreach (string heartbeatTopic in heartbeatTopics)
        {
            int index = SourceChain(heartbeatTopic).IndexOf(upstreamClusterAlias);
            if (index >= 0 && (fewest < 0 || index + 1 < fewest))
            {
                fewest = index + 1;
            }
        }

        return fewest;
    }

    /// <summary>
    /// Gets the cluster aliases a replicated topic passed through, nearest first, stopping at a
    /// topic that names no source or at a cycle.
    /// </summary>
    private List<string> SourceChain(string topic)
    {
        var chain = new List<string>();
        string? current = topic;
        while (current is not null
            && ReplicationPolicy.TopicSource(current) is { } source
            && !chain.Contains(source, StringComparer.Ordinal))
        {
            chain.Add(source);
            current = ReplicationPolicy.UpstreamTopic(current);
        }

        return chain;
    }

    private async ValueTask<IReadOnlySet<string>> ListTopicsAsync(Func<string, bool> predicate, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> topics = await _source.ListTopicsAsync(cancellationToken).ConfigureAwait(false);
        var matching = new HashSet<string>(StringComparer.Ordinal);
        foreach (string topic in topics)
        {
            if (predicate(topic))
            {
                matching.Add(topic);
            }
        }

        return matching;
    }

    private async ValueTask<Dictionary<(string Group, TopicPartition Partition), MirrorCheckpoint>> ReadLatestCheckpointsAsync(
        string sourceClusterAlias,
        string? consumerGroupId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MirrorCheckpoint> checkpoints = await ReadRecordsAsync(
                ReplicationPolicy.CheckpointsTopic(sourceClusterAlias),
                static (key, value) => MirrorRecordSerializer.DeserializeCheckpoint(key, value),
                cancellationToken)
            .ConfigureAwait(false);
        var latest = new Dictionary<(string Group, TopicPartition Partition), MirrorCheckpoint>();
        foreach (MirrorCheckpoint checkpoint in checkpoints)
        {
            if (consumerGroupId is null || string.Equals(checkpoint.ConsumerGroupId, consumerGroupId, StringComparison.Ordinal))
            {
                // Records of one key share a partition and are in offset order, so the last one wins.
                latest[(checkpoint.ConsumerGroupId, checkpoint.Partition)] = checkpoint;
            }
        }

        return latest;
    }

    private async ValueTask<IReadOnlyList<T>> ReadRecordsAsync<T>(
        string topic,
        Func<byte[], byte[], T> deserialize,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MirrorTopicRecord> records = await _source.ReadTopicAsync(topic, cancellationToken).ConfigureAwait(false);
        var values = new List<T>(records.Count);
        foreach (MirrorTopicRecord record in records)
        {
            if (record.Key is not { } key || record.Value is not { } value)
            {
                continue;
            }

            try
            {
                values.Add(deserialize(key, value));
            }
            catch (MirrorRecordFormatException exception)
            {
                throw new MirrorRecordFormatException(
                    $"The record at offset {record.Offset} of {topic}-{record.Partition} is not in the MirrorMaker 2 format: {exception.Message}",
                    exception);
            }
        }

        return values;
    }
}
