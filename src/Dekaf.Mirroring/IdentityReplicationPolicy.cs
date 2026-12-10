namespace Dekaf.Mirroring;

/// <summary>
/// MirrorMaker 2's identity replication policy: a replicated topic keeps its name. Heartbeats
/// topics are still named like <see cref="DefaultReplicationPolicy"/> names them, so that
/// replication hops can be traced.
/// </summary>
/// <remarks>
/// Matches <c>org.apache.kafka.connect.mirror.IdentityReplicationPolicy</c>. A topic name alone
/// cannot tell which cluster it came from, so <see cref="TopicSource"/> returns the configured
/// <c>source.cluster.alias</c> for every topic other than a heartbeats topic.
/// </remarks>
public sealed class IdentityReplicationPolicy : IReplicationPolicy
{
    private readonly DefaultReplicationPolicy _heartbeatPolicy;

    /// <summary>
    /// Creates an identity policy that uses the default separator for heartbeats and internal topics.
    /// </summary>
    /// <param name="sourceClusterAlias">
    /// The value of <c>source.cluster.alias</c>, or <see langword="null"/> when it is not set.
    /// </param>
    public IdentityReplicationPolicy(string? sourceClusterAlias = null)
        : this(sourceClusterAlias, DefaultReplicationPolicy.DefaultSeparator)
    {
    }

    /// <summary>
    /// Creates an identity policy.
    /// </summary>
    /// <param name="sourceClusterAlias">
    /// The value of <c>source.cluster.alias</c>, or <see langword="null"/> when it is not set.
    /// </param>
    /// <param name="separator">The value of <c>replication.policy.separator</c>.</param>
    /// <param name="internalTopicSeparatorEnabled">
    /// The value of <c>replication.policy.internal.topic.separator.enabled</c>.
    /// </param>
    public IdentityReplicationPolicy(string? sourceClusterAlias, string separator, bool internalTopicSeparatorEnabled = true)
    {
        _heartbeatPolicy = new DefaultReplicationPolicy(separator, internalTopicSeparatorEnabled);
        SourceClusterAlias = sourceClusterAlias;
    }

    /// <summary>
    /// Gets the configured <c>source.cluster.alias</c>, or <see langword="null"/>.
    /// </summary>
    public string? SourceClusterAlias
    {
        get;
    }

    /// <inheritdoc />
    public string HeartbeatsTopic => _heartbeatPolicy.HeartbeatsTopic;

    /// <inheritdoc />
    public string FormatRemoteTopic(string sourceClusterAlias, string topic)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);
        ArgumentException.ThrowIfNullOrEmpty(topic);

        return LooksLikeHeartbeat(topic) ? _heartbeatPolicy.FormatRemoteTopic(sourceClusterAlias, topic) : topic;
    }

    /// <inheritdoc />
    public string? TopicSource(string topic)
    {
        return LooksLikeHeartbeat(topic) ? _heartbeatPolicy.TopicSource(topic) : SourceClusterAlias;
    }

    /// <inheritdoc />
    public string? UpstreamTopic(string topic)
    {
        return LooksLikeHeartbeat(topic) ? _heartbeatPolicy.UpstreamTopic(topic) : topic;
    }

    /// <inheritdoc />
    public string OriginalTopic(string topic)
    {
        return ReplicationPolicyRules.OriginalTopic(this, topic);
    }

    /// <inheritdoc />
    public string OffsetSyncsTopic(string targetClusterAlias)
    {
        return _heartbeatPolicy.OffsetSyncsTopic(targetClusterAlias);
    }

    /// <inheritdoc />
    public string CheckpointsTopic(string sourceClusterAlias)
    {
        return _heartbeatPolicy.CheckpointsTopic(sourceClusterAlias);
    }

    /// <inheritdoc />
    public bool IsHeartbeatsTopic(string topic)
    {
        return ReplicationPolicyRules.IsHeartbeatsTopic(this, topic);
    }

    /// <inheritdoc />
    public bool IsCheckpointsTopic(string topic)
    {
        return _heartbeatPolicy.IsCheckpointsTopic(topic);
    }

    /// <inheritdoc />
    public bool IsMirrorInternalTopic(string topic)
    {
        return _heartbeatPolicy.IsMirrorInternalTopic(topic);
    }

    /// <inheritdoc />
    public bool IsInternalTopic(string topic)
    {
        return _heartbeatPolicy.IsInternalTopic(topic);
    }

    private bool LooksLikeHeartbeat(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        return topic.EndsWith(HeartbeatsTopic, StringComparison.Ordinal);
    }
}
