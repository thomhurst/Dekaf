namespace Dekaf.Protocol.Messages;

/// <summary>
/// DescribeLogDirs response (API key 35).
/// </summary>
public sealed class DescribeLogDirsResponse : IKafkaResponse
{
    internal const int MaxLogDirCount = 100_000;
    internal const int MaxTopicCount = 1_000_000;
    internal const int MaxPartitionCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.DescribeLogDirs;
    public static short LowestSupportedVersion => 1;
    public static short HighestSupportedVersion => 5;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Top-level error code for v3+ responses.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The log directories reported by the broker.
    /// </summary>
    public required IReadOnlyList<DescribeLogDirsResponseDir> Results
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        ErrorCode errorCode = version >= 3 ? (ErrorCode)reader.ReadInt16() : ErrorCode.None;
        int minLogDirSize = version switch
        {
            >= 5 => 22,
            >= 4 => 21,
            >= 2 => 5,
            _ => 8
        };

        DescribeLogDirsResponseDir[] results = version >= 2
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponseDir.Read(ref r, v),
                version,
                minElementSize: minLogDirSize,
                maxCount: MaxLogDirCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponseDir.Read(ref r, v),
                version,
                minElementSize: minLogDirSize,
                maxCount: MaxLogDirCount);

        if (version >= 2)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeLogDirsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode,
            Results = results
        };
    }
}

/// <summary>
/// Log directory result in a DescribeLogDirs response.
/// </summary>
public sealed class DescribeLogDirsResponseDir
{
    public required ErrorCode ErrorCode
    {
        get; init;
    }
    public required string LogDir
    {
        get; init;
    }
    public required IReadOnlyList<DescribeLogDirsResponseTopic> Topics
    {
        get; init;
    }
    public long? TotalBytes
    {
        get; init;
    }
    public long? UsableBytes
    {
        get; init;
    }
    public bool? IsCordoned
    {
        get; init;
    }

    public static DescribeLogDirsResponseDir Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();
        string logDir = version >= 2
            ? reader.ReadCompactString() ?? string.Empty
            : reader.ReadString() ?? string.Empty;

        DescribeLogDirsResponseTopic[] topics = version >= 2
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponseTopic.Read(ref r, v),
                version,
                minElementSize: 3,
                maxCount: DescribeLogDirsResponse.MaxTopicCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponseTopic.Read(ref r, v),
                version,
                minElementSize: 6,
                maxCount: DescribeLogDirsResponse.MaxTopicCount);

        long? totalBytes = null;
        long? usableBytes = null;
        bool? isCordoned = null;

        if (version >= 4)
        {
            totalBytes = reader.ReadInt64();
            usableBytes = reader.ReadInt64();
        }

        if (version >= 5)
        {
            isCordoned = reader.ReadBoolean();
        }

        if (version >= 2)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeLogDirsResponseDir
        {
            ErrorCode = errorCode,
            LogDir = logDir,
            Topics = topics,
            TotalBytes = totalBytes,
            UsableBytes = usableBytes,
            IsCordoned = isCordoned
        };
    }
}

/// <summary>
/// Topic in a DescribeLogDirs response.
/// </summary>
public sealed class DescribeLogDirsResponseTopic
{
    public required string Name
    {
        get; init;
    }
    public required IReadOnlyList<DescribeLogDirsResponsePartition> Partitions
    {
        get; init;
    }

    public static DescribeLogDirsResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        string name = version >= 2
            ? reader.ReadCompactString() ?? string.Empty
            : reader.ReadString() ?? string.Empty;

        DescribeLogDirsResponsePartition[] partitions = version >= 2
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponsePartition.Read(ref r, v),
                version,
                minElementSize: 22,
                maxCount: DescribeLogDirsResponse.MaxPartitionCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => DescribeLogDirsResponsePartition.Read(ref r, v),
                version,
                minElementSize: 21,
                maxCount: DescribeLogDirsResponse.MaxPartitionCount);

        if (version >= 2)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeLogDirsResponseTopic
        {
            Name = name,
            Partitions = partitions
        };
    }
}

/// <summary>
/// Partition information in a DescribeLogDirs response.
/// </summary>
public sealed class DescribeLogDirsResponsePartition
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required long PartitionSize
    {
        get; init;
    }
    public required long OffsetLag
    {
        get; init;
    }
    public required bool IsFutureKey
    {
        get; init;
    }

    public static DescribeLogDirsResponsePartition Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        long partitionSize = reader.ReadInt64();
        long offsetLag = reader.ReadInt64();
        bool isFutureKey = reader.ReadBoolean();

        if (version >= 2)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeLogDirsResponsePartition
        {
            PartitionIndex = partitionIndex,
            PartitionSize = partitionSize,
            OffsetLag = offsetLag,
            IsFutureKey = isFutureKey
        };
    }
}
