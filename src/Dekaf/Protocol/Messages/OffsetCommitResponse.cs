namespace Dekaf.Protocol.Messages;

/// <summary>
/// OffsetCommit response (API key 8).
/// </summary>
public sealed class OffsetCommitResponse : IKafkaResponse
{
    public static ApiKey ApiKey => ApiKey.OffsetCommit;
    public static short LowestSupportedVersion => 8;
    public static short HighestSupportedVersion => OffsetCommitRequest.TopicIdVersion;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Topics with commit results.
    /// </summary>
    public required IReadOnlyList<OffsetCommitResponseTopic> Topics
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        OffsetCommitResponseTopic[] topics = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => OffsetCommitResponseTopic.Read(ref r, v),
            version,
            minElementSize: version >= OffsetCommitRequest.TopicIdVersion ? 18 : 3,
            maxCount: ResponseArrayLimits.MaxTopicCount);

        reader.SkipTaggedFields();

        return new OffsetCommitResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Topics = topics
        };
    }
}

/// <summary>
/// Topic in an OffsetCommit response.
/// </summary>
public sealed class OffsetCommitResponseTopic
{
    public string Name
    {
        get; init;
    } = string.Empty;
    public Guid TopicId
    {
        get; init;
    }
    public required IReadOnlyList<OffsetCommitResponsePartition> Partitions
    {
        get; init;
    }

    public static OffsetCommitResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        string name = version >= OffsetCommitRequest.TopicIdVersion
            ? string.Empty
            : reader.ReadCompactNonNullableString();
        Guid topicId = version >= OffsetCommitRequest.TopicIdVersion ? reader.ReadUuid() : Guid.Empty;
        OffsetCommitResponsePartition[] partitions = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => OffsetCommitResponsePartition.Read(ref r, v),
            version,
            minElementSize: 7,
            maxCount: ResponseArrayLimits.MaxPartitionCount);

        reader.SkipTaggedFields();

        return new OffsetCommitResponseTopic
        {
            Name = name,
            TopicId = topicId,
            Partitions = partitions
        };
    }
}

/// <summary>
/// Partition in an OffsetCommit response.
/// </summary>
public sealed class OffsetCommitResponsePartition
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    public static OffsetCommitResponsePartition Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();

        reader.SkipTaggedFields();

        return new OffsetCommitResponsePartition
        {
            PartitionIndex = partitionIndex,
            ErrorCode = errorCode
        };
    }
}
