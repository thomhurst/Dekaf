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

    /// <summary>
    /// Kafka's internal topics (<c>__</c> prefix) and hidden topics (<c>.</c> prefix). Since Kafka 4.0
    /// (KIP-1074) MirrorMaker 2 no longer treats topics ending in <c>-internal</c> or <c>.internal</c>
    /// as internal, so user topics with those names replicate.
    /// </summary>
    public static bool IsKafkaInternalTopic(string topic)
    {
        return topic.StartsWith("__", StringComparison.Ordinal) || topic.StartsWith('.');
    }
}
