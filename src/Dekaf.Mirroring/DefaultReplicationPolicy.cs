namespace Dekaf.Mirroring;

/// <summary>
/// MirrorMaker 2's default replication policy: a replicated topic is named
/// <c>{sourceClusterAlias}{separator}{topic}</c>, for example <c>us-west.orders</c>.
/// </summary>
/// <remarks>
/// Matches <c>org.apache.kafka.connect.mirror.DefaultReplicationPolicy</c>, including the
/// <c>replication.policy.separator</c> and
/// <c>replication.policy.internal.topic.separator.enabled</c> settings.
/// </remarks>
public sealed class DefaultReplicationPolicy : IReplicationPolicy
{
    /// <summary>
    /// The default separator between a cluster alias and a topic name.
    /// </summary>
    public const string DefaultSeparator = ".";

    private readonly string _internalSeparator;
    private readonly string _internalSuffix;
    private readonly string _checkpointsSuffix;

    /// <summary>
    /// Creates a policy that uses the default separator, <c>.</c>.
    /// </summary>
    public DefaultReplicationPolicy()
        : this(DefaultSeparator)
    {
    }

    /// <summary>
    /// Creates a policy with the given separator.
    /// </summary>
    /// <param name="separator">The value of <c>replication.policy.separator</c>.</param>
    /// <param name="internalTopicSeparatorEnabled">
    /// The value of <c>replication.policy.internal.topic.separator.enabled</c>. When
    /// <see langword="false"/>, the offset-syncs and checkpoints topic names use <c>.</c> whatever
    /// the separator is.
    /// </param>
    public DefaultReplicationPolicy(string separator, bool internalTopicSeparatorEnabled = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(separator);

        Separator = separator;
        _internalSeparator = internalTopicSeparatorEnabled ? separator : DefaultSeparator;
        _internalSuffix = _internalSeparator + "internal";
        _checkpointsSuffix = _internalSeparator + "checkpoints" + _internalSuffix;
    }

    /// <summary>
    /// Gets the separator between a cluster alias and a topic name.
    /// </summary>
    public string Separator
    {
        get;
    }

    /// <inheritdoc />
    public string HeartbeatsTopic => "heartbeats";

    /// <inheritdoc />
    public string FormatRemoteTopic(string sourceClusterAlias, string topic)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);
        ArgumentException.ThrowIfNullOrEmpty(topic);

        return sourceClusterAlias + Separator + topic;
    }

    /// <inheritdoc />
    public string? TopicSource(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        int index = topic.IndexOf(Separator, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        // MirrorMaker 2 splits on the separator and drops trailing empty parts, so a topic
        // whose only separators are at the end names no source cluster.
        ReadOnlySpan<char> remainder = topic.AsSpan(index + Separator.Length);
        while (remainder.EndsWith(Separator, StringComparison.Ordinal))
        {
            remainder = remainder[..^Separator.Length];
        }

        return remainder.IsEmpty ? null : topic[..index];
    }

    /// <inheritdoc />
    public string? UpstreamTopic(string topic)
    {
        string? source = TopicSource(topic);
        return source is null ? null : topic[(source.Length + Separator.Length)..];
    }

    /// <inheritdoc />
    public string OriginalTopic(string topic)
    {
        return ReplicationPolicyRules.OriginalTopic(this, topic);
    }

    /// <inheritdoc />
    public string OffsetSyncsTopic(string otherClusterAlias)
    {
        ArgumentException.ThrowIfNullOrEmpty(otherClusterAlias);

        return "mm2-offset-syncs" + _internalSeparator + otherClusterAlias + _internalSuffix;
    }

    /// <inheritdoc />
    public string CheckpointsTopic(string sourceClusterAlias)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceClusterAlias);

        return sourceClusterAlias + _checkpointsSuffix;
    }

    /// <inheritdoc />
    public bool IsHeartbeatsTopic(string topic)
    {
        return ReplicationPolicyRules.IsHeartbeatsTopic(this, topic);
    }

    /// <inheritdoc />
    public bool IsCheckpointsTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        return topic.EndsWith(_checkpointsSuffix, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public bool IsMirrorInternalTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        return (topic.StartsWith("mm2", StringComparison.Ordinal) && topic.EndsWith(_internalSuffix, StringComparison.Ordinal))
            || IsCheckpointsTopic(topic);
    }

    /// <inheritdoc />
    public bool IsInternalTopic(string topic)
    {
        return IsMirrorInternalTopic(topic) || ReplicationPolicyRules.IsKafkaInternalTopic(topic);
    }
}
