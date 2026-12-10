namespace Dekaf.Mirroring;

/// <summary>
/// Defines how MirrorMaker 2 names replicated (remote) topics and its internal topics. This mirrors
/// MirrorMaker 2's <c>ReplicationPolicy</c>; use the policy that the MirrorMaker 2 deployment is
/// configured with (<c>replication.policy.class</c> and <c>replication.policy.separator</c>).
/// </summary>
/// <seealso cref="DefaultReplicationPolicy"/>
/// <seealso cref="IdentityReplicationPolicy"/>
public interface IReplicationPolicy
{
    /// <summary>
    /// Gets the name of the topic that MirrorMaker 2 writes when it replicates
    /// <paramref name="topic"/> from the cluster named <paramref name="sourceClusterAlias"/>.
    /// </summary>
    string FormatRemoteTopic(string sourceClusterAlias, string topic);

    /// <summary>
    /// Gets the alias of the cluster that <paramref name="topic"/> was replicated from, or
    /// <see langword="null"/> when the name does not identify a source cluster.
    /// </summary>
    string? TopicSource(string topic);

    /// <summary>
    /// Gets the name of <paramref name="topic"/> on the cluster it was replicated from, or
    /// <see langword="null"/> when the name does not identify a source cluster.
    /// </summary>
    string? UpstreamTopic(string topic);

    /// <summary>
    /// Gets the name of the topic on the cluster where it was first written, following every
    /// replication hop.
    /// </summary>
    string OriginalTopic(string topic);

    /// <summary>
    /// Gets the name of the heartbeats topic.
    /// </summary>
    string HeartbeatsTopic
    {
        get;
    }

    /// <summary>
    /// Gets the name of the offset-syncs topic that MirrorMaker 2 writes for replication to the
    /// cluster named <paramref name="targetClusterAlias"/>.
    /// </summary>
    string OffsetSyncsTopic(string targetClusterAlias);

    /// <summary>
    /// Gets the name of the checkpoints topic that MirrorMaker 2 writes on the target cluster for
    /// consumer groups of the cluster named <paramref name="sourceClusterAlias"/>.
    /// </summary>
    string CheckpointsTopic(string sourceClusterAlias);

    /// <summary>
    /// Returns whether <paramref name="topic"/> is a heartbeats topic, local or replicated.
    /// </summary>
    bool IsHeartbeatsTopic(string topic);

    /// <summary>
    /// Returns whether <paramref name="topic"/> is a MirrorMaker 2 checkpoints topic.
    /// </summary>
    bool IsCheckpointsTopic(string topic);

    /// <summary>
    /// Returns whether <paramref name="topic"/> is a MirrorMaker 2 internal topic, such as an
    /// offset-syncs or checkpoints topic.
    /// </summary>
    bool IsMirrorInternalTopic(string topic);

    /// <summary>
    /// Returns whether <paramref name="topic"/> is internal to Kafka, Kafka Connect or MirrorMaker 2,
    /// and so is never replicated.
    /// </summary>
    bool IsInternalTopic(string topic);
}
