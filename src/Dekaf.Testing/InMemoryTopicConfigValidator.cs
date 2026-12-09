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
    /// Only new or changed entries are checked by name and value, and only the rules that involve a new, changed
    /// or removed entry are checked, so overrides seeded through <see cref="InMemoryKafkaCluster.CreateTopic"/>
    /// without validation do not block later changes.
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

            if (CheckValue(config.Key, definition, config.Value) is { } reason)
            {
                return reason;
            }
        }

        return ValidateCombination(existing, proposed);
    }

    // Returns Kafka's ConfigException message for a value that does not parse or fails its validator.
    private static string? CheckValue(string name, Definition definition, string value)
    {
        string trimmed = value.Trim();
        switch (definition.Type)
        {
            case ConfigType.Int:
                return int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int intValue)
                    ? CheckRange(name, definition, intValue, intValue.ToString(CultureInfo.InvariantCulture))
                    : Invalid(name, value, "Not a number of type INT");
            case ConfigType.GzipLevel:
                if (!int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int level))
                {
                    return Invalid(name, value, "Not a number of type INT");
                }

                // -1 selects the default level.
                return level == -1 || (level >= definition.Min && level <= definition.Max)
                    ? null
                    : Invalid(name, level.ToString(CultureInfo.InvariantCulture), $"Value must be between {definition.Min} and {definition.Max} or equal to -1");
            case ConfigType.Long:
                return long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long longValue)
                    ? CheckRange(name, definition, longValue, longValue.ToString(CultureInfo.InvariantCulture))
                    : Invalid(name, value, "Not a number of type LONG");
            case ConfigType.Double:
                return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue)
                    ? CheckRange(name, definition, doubleValue, FormatDouble(doubleValue))
                    : Invalid(name, value, "Not a number of type DOUBLE");
            case ConfigType.Boolean:
                return bool.TryParse(trimmed, out _) ? null : Invalid(name, value, "Expected value to be either true or false");
            case ConfigType.String:
                return Array.IndexOf(definition.Allowed!, trimmed) >= 0 ? null : NotOneOf(name, trimmed, definition.Allowed!);
            case ConfigType.CleanupPolicyList:
                // Kafka removes a repeated policy before it checks the list.
                foreach (string policy in SplitList(trimmed))
                {
                    if (policy.Length == 0)
                    {
                        return $"Configuration '{name}' values must not be empty.";
                    }

                    if (Array.IndexOf(definition.Allowed!, policy) < 0)
                    {
                        return NotOneOf(name, policy, definition.Allowed!);
                    }
                }

                return null;
            case ConfigType.ThrottledReplicaList:
                string[] replicas = SplitList(trimmed);
                // Kafka joins the entries before it compares them with "*".
                if (string.Concat(replicas) == "*")
                {
                    return null;
                }

                foreach (string replica in replicas)
                {
                    if (replica.Length != 0 && !IsPartitionBrokerPair(replica))
                    {
                        return Invalid(name, $"[{string.Join(", ", replicas)}]",
                            $"{name} must be the literal '*' or a list of replicas in the following format: [partitionId]:[brokerId],[partitionId]:[brokerId],...");
                    }
                }

                return null;
            default:
                throw new ArgumentOutOfRangeException(nameof(definition), definition.Type, null);
        }
    }

    private static string? CheckRange(string name, Definition definition, double value, string formatted)
    {
        if (definition.Min != long.MinValue && value < definition.Min)
        {
            return Invalid(name, formatted, $"Value must be at least {definition.Min}");
        }

        return definition.Max != long.MaxValue && value > definition.Max
            ? Invalid(name, formatted, $"Value must be no more than {definition.Max}")
            : null;
    }

    private static string NotOneOf(string name, string value, string[] allowed)
    {
        return Invalid(name, value, $"String must be one of: {string.Join(", ", allowed)}");
    }

    private static string Invalid(string name, string value, string message)
    {
        return $"Invalid value {value} for configuration {name}: {message}";
    }

    // Formats a double as Java's Double.toString does: the shortest round-trip digits, in fixed-point
    // notation with at least one fractional digit from 10^-3 up to 10^7, otherwise as d.dddE[-]n.
    private static string FormatDouble(double value)
    {
        if (!double.IsFinite(value))
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (value == 0)
        {
            return double.IsNegative(value) ? "-0.0" : "0.0";
        }

        double magnitude = Math.Abs(value);
        string sign = value < 0 ? "-" : string.Empty;
        // .NET's round-trip format is fixed-point throughout Java's fixed-point range.
        string roundTrip = magnitude.ToString("R", CultureInfo.InvariantCulture);
        if (magnitude is >= 1e-3 and < 1e7)
        {
            return sign + (roundTrip.Contains('.') ? roundTrip : roundTrip + ".0");
        }

        // Split the round-trip text ("1E+15", "1.5E-05", "12345678.9") into its significant digits
        // and the decimal exponent of the first one.
        int exponentIndex = roundTrip.IndexOf('E');
        string mantissa = exponentIndex < 0 ? roundTrip : roundTrip[..exponentIndex];
        int exponent = exponentIndex < 0 ? 0 : int.Parse(roundTrip.AsSpan(exponentIndex + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int point = mantissa.IndexOf('.');
        string digits = point < 0 ? mantissa : string.Concat(mantissa.AsSpan(0, point), mantissa.AsSpan(point + 1));
        string trimmed = digits.Trim('0');
        // Leading zeros ("0.0001") lower the exponent of the first significant digit.
        exponent += (point < 0 ? mantissa.Length : point) - 1 - digits.IndexOf(trimmed[0]);
        string fraction = trimmed.Length > 1 ? trimmed[1..] : "0";
        if (trimmed.Length == 1)
        {
            // Java prints at least two significant digits and picks the two-digit decimal closest to
            // the value when it still round-trips: Double.MIN_VALUE is 4.9E-324, not 5.0E-324. Only
            // subnormals have rounding intervals wide enough for that to differ from d.0.
            string twoDigits = magnitude.ToString("E1", CultureInfo.InvariantCulture);
            if (double.Parse(twoDigits, CultureInfo.InvariantCulture) == magnitude)
            {
                int twoDigitExponent = int.Parse(twoDigits.AsSpan(4), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                return string.Create(CultureInfo.InvariantCulture, $"{sign}{twoDigits.AsSpan(0, 3)}E{twoDigitExponent}");
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{sign}{trimmed[0]}.{fraction}E{exponent}");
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
        if (minCompactionLag > maxCompactionLag && AnyChanged(existing, proposed, MinCompactionLagMs, MaxCompactionLagMs))
        {
            return $"conflict topic config setting {MinCompactionLagMs} ({minCompactionLag}) > {MaxCompactionLagMs} ({maxCompactionLag})";
        }

        if (!GetBoolean(proposed, RemoteStorageEnable))
        {
            // Kafka reads the stored value without trimming it here.
            bool wasEnabled = existing.TryGetValue(RemoteStorageEnable, out string? previous)
                && string.Equals(previous, "true", StringComparison.OrdinalIgnoreCase);
            return wasEnabled && !GetBoolean(proposed, RemoteDeleteOnDisable)
                ? "It is invalid to disable remote storage without deleting remote data. "
                    + "If you want to keep the remote data and turn to read only, please set `remote.storage.enable=true,remote.log.copy.disable=true`. "
                    + "If you want to disable remote storage and delete all remote data, please set `remote.storage.enable=false,remote.log.delete.on.disable=true`."
                : null;
        }

        // Kafka removes a repeated policy first, so "delete,delete" is a single delete policy.
        if (proposed.TryGetValue(CleanupPolicy, out string? cleanupPolicy)
            && Array.Exists(SplitList(cleanupPolicy.Trim()), static policy => policy != "delete")
            && AnyChanged(existing, proposed, RemoteStorageEnable, CleanupPolicy))
        {
            return "Remote log storage only supports topics with cleanup.policy=delete or cleanup.policy being an empty list.";
        }

        long retentionMs = GetLong(proposed, RetentionMs, DefaultRetentionMs);
        long retentionBytes = GetLong(proposed, RetentionBytes, -1);
        long localRetentionMs = GetLong(proposed, LocalRetentionMs, -2);
        long localRetentionBytes = GetLong(proposed, LocalRetentionBytes, -2);
        if (retentionBytes > -1 && localRetentionBytes != -2 && (localRetentionBytes == -1 || localRetentionBytes > retentionBytes)
            && AnyChanged(existing, proposed, RemoteStorageEnable, RetentionBytes, LocalRetentionBytes))
        {
            return LocalRetentionReason(LocalRetentionBytes, localRetentionBytes, RetentionBytes, retentionBytes);
        }

        if (retentionMs != -1 && localRetentionMs != -2 && (localRetentionMs == -1 || localRetentionMs > retentionMs)
            && AnyChanged(existing, proposed, RemoteStorageEnable, RetentionMs, LocalRetentionMs))
        {
            return LocalRetentionReason(LocalRetentionMs, localRetentionMs, RetentionMs, retentionMs);
        }

        long effectiveLocalBytes = localRetentionBytes == -2 ? retentionBytes : localRetentionBytes;
        long copyLagBytes = GetLong(proposed, RemoteCopyLagBytes, -1);
        if (copyLagBytes > 0 && effectiveLocalBytes >= 0 && copyLagBytes > effectiveLocalBytes
            && AnyChanged(existing, proposed, RemoteStorageEnable, RemoteCopyLagBytes, RetentionBytes, LocalRetentionBytes))
        {
            return $"Invalid value {copyLagBytes} for configuration {RemoteCopyLagBytes}: Value must not exceed {LocalRetentionBytes} (effective value: {effectiveLocalBytes})";
        }

        long effectiveLocalMs = localRetentionMs == -2 ? retentionMs : localRetentionMs;
        long copyLagMs = GetLong(proposed, RemoteCopyLagMs, 0);
        if (copyLagMs > 0 && effectiveLocalMs >= 0 && copyLagMs > effectiveLocalMs
            && AnyChanged(existing, proposed, RemoteStorageEnable, RemoteCopyLagMs, RetentionMs, LocalRetentionMs))
        {
            return $"Invalid value {copyLagMs} for configuration {RemoteCopyLagMs}: Value must not exceed {LocalRetentionMs} (effective value: {effectiveLocalMs})";
        }

        if (GetBoolean(proposed, RemoteCopyDisable)
            && AnyChanged(existing, proposed, RemoteStorageEnable, RemoteCopyDisable, RetentionBytes, LocalRetentionBytes, RetentionMs, LocalRetentionMs))
        {
            if (localRetentionBytes != -2 && localRetentionBytes != retentionBytes)
            {
                return RemoteCopyDisabledReason(LocalRetentionBytes, RetentionBytes);
            }

            if (localRetentionMs != -2 && localRetentionMs != retentionMs)
            {
                return RemoteCopyDisabledReason(LocalRetentionMs, RetentionMs);
            }
        }

        return null;
    }

    // Kafka 4.4.0 LogConfig.validateRemoteStorageRetentionSize and validateRemoteStorageRetentionTime.
    private static string LocalRetentionReason(string localName, long localValue, string totalName, long totalValue)
    {
        return localValue == -1
            ? $"Invalid value {localValue} for configuration {localName}: Value must not be -1 as {totalName} value is set as {totalValue}."
            : $"Invalid value {localValue} for configuration {localName}: Value must not be more than {totalName} property value: {totalValue}";
    }

    // Kafka 4.4.0 LogConfig.validateRetentionConfigsWhenRemoteCopyDisabled.
    private static string RemoteCopyDisabledReason(string localName, string totalName)
    {
        return $"When `{RemoteCopyDisable}` is set to true, the `{localName}` and `{totalName}` must be set to the identical value "
            + "because there will be no more logs copied to the remote storage.";
    }

    // A rule whose entries are all unchanged held before the change (or was seeded without validation), so it is not checked.
    private static bool AnyChanged(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string> proposed, params ReadOnlySpan<string> names)
    {
        foreach (string name in names)
        {
            bool had = existing.TryGetValue(name, out string? before);
            bool has = proposed.TryGetValue(name, out string? after);
            if (had != has || before != after)
            {
                return true;
            }
        }

        return false;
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
