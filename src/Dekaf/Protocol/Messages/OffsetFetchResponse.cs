namespace Dekaf.Protocol.Messages;

/// <summary>
/// OffsetFetch response (API key 9).
/// </summary>
public sealed class OffsetFetchResponse : IKafkaResponse
{
    // Group results are cluster-level; topic and partition caps allow extreme requests
    // while preventing one frame from driving effectively unbounded object allocation.
    internal const int MaxGroupCount = 100_000;
    internal const int MaxTopicCount = 1_000_000;
    internal const int MaxPartitionCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.OffsetFetch;
    public static short LowestSupportedVersion => 6;
    public static short HighestSupportedVersion => OffsetFetchRequest.TopicIdVersion;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Topics with offsets (v0-v7).
    /// </summary>
    public IReadOnlyList<OffsetFetchResponseTopic>? Topics
    {
        get; init;
    }

    /// <summary>
    /// Error code (v2-v7).
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// Groups (v8+).
    /// </summary>
    public IReadOnlyList<OffsetFetchResponseGroup>? Groups
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        IReadOnlyList<OffsetFetchResponseTopic>? topics = null;
        ErrorCode errorCode = ErrorCode.None;
        IReadOnlyList<OffsetFetchResponseGroup>? groups = null;

        if (version < 8)
        {
            topics = reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => OffsetFetchResponseTopic.Read(ref r, v),
                version,
                minElementSize: 3,
                maxCount: MaxTopicCount);
            errorCode = (ErrorCode)reader.ReadInt16();
        }
        else
        {
            groups = reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => OffsetFetchResponseGroup.Read(ref r, v),
                version,
                minElementSize: 5,
                maxCount: MaxGroupCount);
        }

        reader.SkipTaggedFields();

        return new OffsetFetchResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Topics = topics,
            ErrorCode = errorCode,
            Groups = groups
        };
    }
}

/// <summary>
/// Topic in an OffsetFetch response.
/// </summary>
public sealed class OffsetFetchResponseTopic
{
    public string Name
    {
        get; init;
    } = string.Empty;
    public Guid TopicId
    {
        get; init;
    }
    public required IReadOnlyList<OffsetFetchResponsePartition> Partitions
    {
        get; init;
    }

    public static OffsetFetchResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        string name = version >= OffsetFetchRequest.TopicIdVersion
            ? string.Empty
            : reader.ReadCompactNonNullableString();
        Guid topicId = version >= OffsetFetchRequest.TopicIdVersion ? reader.ReadUuid() : Guid.Empty;
        OffsetFetchResponsePartition[] partitions = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => OffsetFetchResponsePartition.Read(ref r, v),
            version,
            minElementSize: 20,
            maxCount: OffsetFetchResponse.MaxPartitionCount);

        reader.SkipTaggedFields();

        return new OffsetFetchResponseTopic
        {
            Name = name,
            TopicId = topicId,
            Partitions = partitions
        };
    }
}

/// <summary>
/// Partition in an OffsetFetch response.
/// </summary>
public sealed class OffsetFetchResponsePartition
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required long CommittedOffset
    {
        get; init;
    }
    public int CommittedLeaderEpoch
    {
        get; init;
    } = -1;
    public string? Metadata
    {
        get; init;
    }
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    public static OffsetFetchResponsePartition Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        long committedOffset = reader.ReadInt64();
        int committedLeaderEpoch = reader.ReadInt32();
        string? metadata = reader.ReadCompactString();
        var errorCode = (ErrorCode)reader.ReadInt16();

        reader.SkipTaggedFields();

        return new OffsetFetchResponsePartition
        {
            PartitionIndex = partitionIndex,
            CommittedOffset = committedOffset,
            CommittedLeaderEpoch = committedLeaderEpoch,
            Metadata = metadata,
            ErrorCode = errorCode
        };
    }
}

/// <summary>
/// Group in an OffsetFetch response (v8+).
/// </summary>
public sealed class OffsetFetchResponseGroup
{
    public required string GroupId
    {
        get; init;
    }
    public required IReadOnlyList<OffsetFetchResponseTopic> Topics
    {
        get; init;
    }
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    public static OffsetFetchResponseGroup Read(ref KafkaProtocolReader reader, short version)
    {
        string groupId = reader.ReadCompactNonNullableString();

        OffsetFetchResponseTopic[] topics = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => OffsetFetchResponseTopic.Read(ref r, v),
            version,
            minElementSize: version >= OffsetFetchRequest.TopicIdVersion ? 18 : 3,
            maxCount: OffsetFetchResponse.MaxTopicCount);

        var errorCode = (ErrorCode)reader.ReadInt16();

        reader.SkipTaggedFields();

        return new OffsetFetchResponseGroup
        {
            GroupId = groupId,
            Topics = topics,
            ErrorCode = errorCode
        };
    }
}
