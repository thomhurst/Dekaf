namespace Dekaf.Mirroring;

/// <summary>
/// Rules that MirrorMaker 2's <c>ReplicationPolicy</c> interface defines for every policy.
/// </summary>
internal static class ReplicationPolicyRules
{
    public static string OriginalTopic(IReplicationPolicy policy, string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        string current = topic;
        while (true)
        {
            string? upstream = policy.UpstreamTopic(current);
            if (upstream is null || string.Equals(upstream, current, StringComparison.Ordinal))
            {
                return current;
            }

            current = upstream;
        }
    }

    public static bool IsHeartbeatsTopic(IReplicationPolicy policy, string topic)
    {
        return string.Equals(policy.HeartbeatsTopic, OriginalTopic(policy, topic), StringComparison.Ordinal);
    }

    public static bool IsKafkaOrConnectInternalTopic(string topic)
    {
        return topic.StartsWith("__", StringComparison.Ordinal)
            || topic.StartsWith('.')
            || topic.EndsWith("-internal", StringComparison.Ordinal)
            || topic.EndsWith(".internal", StringComparison.Ordinal);
    }
}
