using System.Globalization;

namespace Dekaf.Testing;

/// <summary>
/// Checks topic configuration overrides as a Kafka 4.4.0 controller with tiered storage enabled does:
/// the name must be a topic configuration, the value must parse as its type and fall in its range,
/// and the resulting overrides must be consistent with each other.
/// </summary>
internal static class InMemoryTopicConfigValidator
{
    private const string CleanupPolicy = "cleanup.policy";
    private const string RetentionMs = "retention.ms";
    private const string RetentionBytes = "retention.bytes";
    private const string LocalRetentionMs = "local.retention.ms";
    private const string LocalRetentionBytes = "local.retention.bytes";
    private const string RemoteStorageEnable = "remote.storage.enable";
    private const string RemoteCopyDisable = "remote.log.copy.disable";
    private const string RemoteDeleteOnDisable = "remote.log.delete.on.disable";
    private const string RemoteCopyLagMs = "remote.copy.lag.ms";
    private const string RemoteCopyLagBytes = "remote.copy.lag.bytes";
    private const string MinCompactionLagMs = "min.compaction.lag.ms";
    private const string MaxCompactionLagMs = "max.compaction.lag.ms";
    private const long DefaultRetentionMs = 7L * 24 * 60 * 60 * 1000;

    private enum ConfigType
    {
        Int,
        GzipLevel,
        Long,
        Double,
        Boolean,
        String,
        CleanupPolicyList,
        ThrottledReplicaList
    }

    private readonly record struct Definition(ConfigType Type, long Min = long.MinValue, long Max = long.MaxValue, string[]? Allowed = null);

    // The topic configurations of Kafka 4.4.0 (LogConfig), with their types and validators.
    private static readonly Dictionary<string, Definition> s_definitions = new(StringComparer.Ordinal)
    {
        ["segment.bytes"] = new(ConfigType.Int, 1024 * 1024),
        ["segment.ms"] = new(ConfigType.Long, 1),
        ["segment.jitter.ms"] = new(ConfigType.Long, 0),
        ["segment.index.bytes"] = new(ConfigType.Int, 4),
        ["flush.messages"] = new(ConfigType.Long, 1),
        ["flush.ms"] = new(ConfigType.Long, 0),
        [RetentionBytes] = new(ConfigType.Long),
        [RetentionMs] = new(ConfigType.Long, -1),
        ["max.message.bytes"] = new(ConfigType.Int, 0),
        ["max.decompressed.message.bytes"] = new(ConfigType.Int, 1, int.MaxValue - 8),
        ["index.interval.bytes"] = new(ConfigType.Int, 0),
        ["delete.retention.ms"] = new(ConfigType.Long, 0),
        [MinCompactionLagMs] = new(ConfigType.Long, 0),
        [MaxCompactionLagMs] = new(ConfigType.Long, 1),
        ["file.delete.delay.ms"] = new(ConfigType.Long, 0),
        ["min.cleanable.dirty.ratio"] = new(ConfigType.Double, 0, 1),
        [CleanupPolicy] = new(ConfigType.CleanupPolicyList, Allowed: ["compact", "delete"]),
        ["unclean.leader.election.enable"] = new(ConfigType.Boolean),
        ["min.insync.replicas"] = new(ConfigType.Int, 1),
        ["compression.type"] = new(ConfigType.String, Allowed: ["uncompressed", "zstd", "lz4", "snappy", "gzip", "producer"]),
        ["compression.gzip.level"] = new(ConfigType.GzipLevel, 1, 9),
        ["compression.lz4.level"] = new(ConfigType.Int, 1, 17),
        ["compression.zstd.level"] = new(ConfigType.Int, -131072, 22),
        ["preallocate"] = new(ConfigType.Boolean),
        ["message.timestamp.type"] = new(ConfigType.String, Allowed: ["CreateTime", "LogAppendTime"]),
        ["message.timestamp.before.max.ms"] = new(ConfigType.Long, 0),
        ["message.timestamp.after.max.ms"] = new(ConfigType.Long, 0),
        ["leader.replication.throttled.replicas"] = new(ConfigType.ThrottledReplicaList),
        ["follower.replication.throttled.replicas"] = new(ConfigType.ThrottledReplicaList),
        [RemoteStorageEnable] = new(ConfigType.Boolean),
        [LocalRetentionMs] = new(ConfigType.Long, -2),
        [LocalRetentionBytes] = new(ConfigType.Long, -2),
        [RemoteCopyDisable] = new(ConfigType.Boolean),
        [RemoteCopyLagMs] = new(ConfigType.Long, -1),
        [RemoteCopyLagBytes] = new(ConfigType.Long, -1),
        [RemoteDeleteOnDisable] = new(ConfigType.Boolean),
        ["errors.deadletterqueue.group.enable"] = new(ConfigType.Boolean),
        // An internal configuration that Kafka accepts for tests.
        ["internal.segment.bytes"] = new(ConfigType.Int)
    };

    /// <summary>
    /// Returns why Kafka rejects replacing <paramref name="existing"/> with <paramref name="proposed"/>,
    /// or null when it accepts the change.
    /// </summary>
    /// <remarks>
    /// Only new or changed entries are checked by name and value, so overrides seeded through
    /// <see cref="InMemoryKafkaCluster.CreateTopic"/> without validation do not block later changes.
    /// </remarks>
    internal static string? Validate(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string> proposed)
    {
        foreach (KeyValuePair<string, string> config in proposed)
        {
            if (existing.TryGetValue(config.Key, out string? current) && current == config.Value)
            {
                continue;
            }

            if (!s_definitions.TryGetValue(config.Key, out Definition definition))
            {
                return $"Unknown topic config name: {config.Key}";
            }

            if (!IsValid(definition, config.Value.Trim()))
            {
                return $"Invalid value {config.Value} for configuration {config.Key}";
            }
        }

        return ValidateCombination(existing, proposed);
    }

    private static bool IsValid(Definition definition, string value)
    {
        switch (definition.Type)
        {
            case ConfigType.Int:
                return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int intValue)
                    && intValue >= definition.Min && intValue <= definition.Max;
            case ConfigType.GzipLevel:
                // -1 selects the default level.
                return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int level)
                    && (level == -1 || (level >= definition.Min && level <= definition.Max));
            case ConfigType.Long:
                return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long longValue)
                    && longValue >= definition.Min && longValue <= definition.Max;
            case ConfigType.Double:
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue)
                    && !(doubleValue < definition.Min || doubleValue > definition.Max);
            case ConfigType.Boolean:
                return bool.TryParse(value, out _);
            case ConfigType.String:
                return Array.IndexOf(definition.Allowed!, value) >= 0;
            case ConfigType.CleanupPolicyList:
                // Kafka 4.4.0 accepts a repeated policy.
                foreach (string policy in SplitList(value))
                {
                    if (Array.IndexOf(definition.Allowed!, policy) < 0)
                    {
                        return false;
                    }
                }

                return true;
            case ConfigType.ThrottledReplicaList:
                string[] replicas = SplitList(value);
                // Kafka joins the entries before it compares them with "*".
                if (string.Concat(replicas) == "*")
                {
                    return true;
                }

                foreach (string replica in replicas)
                {
                    if (replica.Length != 0 && !IsPartitionBrokerPair(replica))
                    {
                        return false;
                    }
                }

                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(definition), definition.Type, null);
        }
    }

    // Matches Kafka's ([0-9]+:[0-9]+)? for one throttled replica.
    private static bool IsPartitionBrokerPair(string replica)
    {
        int separator = replica.IndexOf(':');
        return separator > 0 && separator < replica.Length - 1
            && replica.AsSpan(0, separator).IndexOfAnyExceptInRange('0', '9') < 0
            && replica.AsSpan(separator + 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static string[] SplitList(string value)
    {
        return value.Length == 0 ? [] : value.Split(',', StringSplitOptions.TrimEntries);
    }

    private static string? ValidateCombination(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string> proposed)
    {
        long minCompactionLag = GetLong(proposed, MinCompactionLagMs, 0);
        long maxCompactionLag = GetLong(proposed, MaxCompactionLagMs, long.MaxValue);
        if (minCompactionLag > maxCompactionLag)
        {
            return $"conflict topic config setting {MinCompactionLagMs} ({minCompactionLag}) > {MaxCompactionLagMs} ({maxCompactionLag})";
        }

        if (!GetBoolean(proposed, RemoteStorageEnable))
        {
            // Kafka reads the stored value without trimming it here.
            bool wasEnabled = existing.TryGetValue(RemoteStorageEnable, out string? previous)
                && string.Equals(previous, "true", StringComparison.OrdinalIgnoreCase);
            return wasEnabled && !GetBoolean(proposed, RemoteDeleteOnDisable)
                ? "It is invalid to disable remote storage without deleting remote data."
                : null;
        }

        if (proposed.TryGetValue(CleanupPolicy, out string? cleanupPolicy) && SplitList(cleanupPolicy.Trim()) is not ([] or ["delete"]))
        {
            return "Remote log storage only supports topics with cleanup.policy=delete or cleanup.policy being an empty list.";
        }

        long retentionMs = GetLong(proposed, RetentionMs, DefaultRetentionMs);
        long retentionBytes = GetLong(proposed, RetentionBytes, -1);
        long localRetentionMs = GetLong(proposed, LocalRetentionMs, -2);
        long localRetentionBytes = GetLong(proposed, LocalRetentionBytes, -2);
        if (retentionBytes > -1 && localRetentionBytes != -2 && (localRetentionBytes == -1 || localRetentionBytes > retentionBytes))
        {
            return $"Invalid value {localRetentionBytes} for configuration {LocalRetentionBytes}: it must not be -1 or more than {RetentionBytes} ({retentionBytes}).";
        }

        if (retentionMs != -1 && localRetentionMs != -2 && (localRetentionMs == -1 || localRetentionMs > retentionMs))
        {
            return $"Invalid value {localRetentionMs} for configuration {LocalRetentionMs}: it must not be -1 or more than {RetentionMs} ({retentionMs}).";
        }

        long effectiveLocalBytes = localRetentionBytes == -2 ? retentionBytes : localRetentionBytes;
        long copyLagBytes = GetLong(proposed, RemoteCopyLagBytes, -1);
        if (copyLagBytes > 0 && effectiveLocalBytes >= 0 && copyLagBytes > effectiveLocalBytes)
        {
            return $"Invalid value {copyLagBytes} for configuration {RemoteCopyLagBytes}: it must not exceed {LocalRetentionBytes} (effective value: {effectiveLocalBytes}).";
        }

        long effectiveLocalMs = localRetentionMs == -2 ? retentionMs : localRetentionMs;
        long copyLagMs = GetLong(proposed, RemoteCopyLagMs, 0);
        if (copyLagMs > 0 && effectiveLocalMs >= 0 && copyLagMs > effectiveLocalMs)
        {
            return $"Invalid value {copyLagMs} for configuration {RemoteCopyLagMs}: it must not exceed {LocalRetentionMs} (effective value: {effectiveLocalMs}).";
        }

        if (GetBoolean(proposed, RemoteCopyDisable)
            && ((localRetentionBytes != -2 && localRetentionBytes != retentionBytes)
                || (localRetentionMs != -2 && localRetentionMs != retentionMs)))
        {
            return $"When {RemoteCopyDisable} is set to true, {LocalRetentionBytes} and {LocalRetentionMs} must equal {RetentionBytes} and {RetentionMs}.";
        }

        return null;
    }

    // A stored value that does not parse can only come from an unvalidated seed; treat it as the default.
    private static long GetLong(IReadOnlyDictionary<string, string> configs, string name, long defaultValue)
    {
        return configs.TryGetValue(name, out string? value)
            && long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed)
                ? parsed
                : defaultValue;
    }

    /// <summary>Returns whether a boolean configuration is set to true, as Kafka reads it.</summary>
    internal static bool GetBoolean(IReadOnlyDictionary<string, string> configs, string name)
    {
        return configs.TryGetValue(name, out string? value) && bool.TryParse(value, out bool parsed) && parsed;
    }
}
