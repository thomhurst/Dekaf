namespace Dekaf.Protocol.Messages;

/// <summary>
/// ListOffsets response (API key 2).
/// </summary>
public sealed class ListOffsetsResponse : IKafkaResponse
{
    internal const int MaxOldStyleOffsetCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.ListOffsets;
    public static short LowestSupportedVersion => 6;
    public static short HighestSupportedVersion => 11;

    /// <summary>
    /// Throttle time in milliseconds (v2+).
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Topics with partition offset information.
    /// </summary>
    public required IReadOnlyList<ListOffsetsResponseTopic> Topics
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        ListOffsetsResponseTopic[] topics = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => ListOffsetsResponseTopic.Read(ref r, v),
            version,
            minElementSize: 3,
            maxCount: ResponseArrayLimits.MaxTopicCount);
        reader.SkipTaggedFields();

        return new ListOffsetsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Topics = topics
        };
    }
}

/// <summary>
/// Topic in a ListOffsets response.
/// </summary>
public sealed class ListOffsetsResponseTopic
{
    public required string Name
    {
        get; init;
    }
    public required IReadOnlyList<ListOffsetsResponsePartition> Partitions
    {
        get; init;
    }

    public static ListOffsetsResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        string name = reader.ReadCompactString()!;

        ListOffsetsResponsePartition[] partitions = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => ListOffsetsResponsePartition.Read(ref r, v),
            version,
            minElementSize: version == 0 ? 11 : 27,
            maxCount: ResponseArrayLimits.MaxPartitionCount);
        reader.SkipTaggedFields();

        return new ListOffsetsResponseTopic
        {
            Name = name,
            Partitions = partitions
        };
    }
}

/// <summary>
/// Partition in a ListOffsets response.
/// </summary>
public sealed class ListOffsetsResponsePartition
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// Timestamps returned (v0 only, deprecated).
    /// </summary>
    public IReadOnlyList<long>? OldStyleOffsets
    {
        get; init;
    }

    /// <summary>
    /// The timestamp associated with the offset (v1+).
    /// </summary>
    public long Timestamp
    {
        get; init;
    }

    /// <summary>
    /// The returned offset (v1+).
    /// </summary>
    public long Offset
    {
        get; init;
    }

    /// <summary>
    /// Leader epoch (v4+).
    /// </summary>
    public int LeaderEpoch
    {
        get; init;
    } = -1;

    public static ListOffsetsResponsePartition Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();

        IReadOnlyList<long>? oldStyleOffsets = null;
        long timestamp = -1;
        long offset = -1;
        int leaderEpoch = -1;

        if (version == 0)
        {
            // v0 has array of offsets
            oldStyleOffsets = reader.ReadArray(
                static (ref KafkaProtocolReader r) => r.ReadInt64(),
                minElementSize: 8,
                maxCount: ListOffsetsResponse.MaxOldStyleOffsetCount);
            if (oldStyleOffsets.Count > 0)
            {
                offset = oldStyleOffsets[0];
            }
        }
        else
        {
            timestamp = reader.ReadInt64();
            offset = reader.ReadInt64();

            leaderEpoch = reader.ReadInt32();
        }

        reader.SkipTaggedFields();

        return new ListOffsetsResponsePartition
        {
            PartitionIndex = partitionIndex,
            ErrorCode = errorCode,
            OldStyleOffsets = oldStyleOffsets,
            Timestamp = timestamp,
            Offset = offset,
            LeaderEpoch = leaderEpoch
        };
    }
}
