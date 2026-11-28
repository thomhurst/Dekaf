namespace Dekaf.Protocol.Messages;

/// <summary>
/// CreateTopics response (API key 19).
/// Contains the results of topic creation requests.
/// </summary>
public sealed class CreateTopicsResponse : IKafkaResponse
{
    internal const int MaxTopicCount = 1_000_000;
    internal const int MaxConfigCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.CreateTopics;
    public static short LowestSupportedVersion => 5;
    public static short HighestSupportedVersion => 7;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation
    /// (v2+, zero if not throttled).
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Results for each topic.
    /// </summary>
    public required IReadOnlyList<CreateTopicsResponseTopic> Topics
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        IReadOnlyList<CreateTopicsResponseTopic> topics;
        topics = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => CreateTopicsResponseTopic.Read(ref r, v),
            version,
            minElementSize: version >= 7 ? 28 : 12,
            maxCount: MaxTopicCount);

        reader.SkipTaggedFields();

        return new CreateTopicsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Topics = topics
        };
    }
}

/// <summary>
/// Per-topic response for CreateTopics.
/// </summary>
public sealed class CreateTopicsResponseTopic
{
    /// <summary>
    /// The topic name.
    /// </summary>
    public required string Name
    {
        get; init;
    }

    /// <summary>
    /// The topic ID (v7+).
    /// </summary>
    public Guid TopicId
    {
        get; init;
    }

    /// <summary>
    /// The error code, or 0 if there was no error.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The error message, or null if there was no error (v1+).
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    /// <summary>
    /// Number of partitions of the topic (v5+).
    /// </summary>
    public int NumPartitions
    {
        get; init;
    } = -1;

    /// <summary>
    /// Replication factor of the topic (v5+).
    /// </summary>
    public short ReplicationFactor
    {
        get; init;
    } = -1;

    /// <summary>
    /// Configuration entries (v5+).
    /// </summary>
    public IReadOnlyList<CreateTopicsResponseConfig>? Configs
    {
        get; init;
    }

    public static CreateTopicsResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        string name = reader.ReadCompactString() ?? string.Empty;

        Guid topicId = version >= 7 ? reader.ReadUuid() : Guid.Empty;

        var errorCode = (ErrorCode)reader.ReadInt16();

        string? errorMessage = null;
        errorMessage = reader.ReadCompactString();

        int numPartitions = reader.ReadInt32();
        short replicationFactor = reader.ReadInt16();

        IReadOnlyList<CreateTopicsResponseConfig>? configs = null;
        configs = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => CreateTopicsResponseConfig.Read(ref r, v),
            version,
            minElementSize: 6,
            maxCount: CreateTopicsResponse.MaxConfigCount);

        reader.SkipTaggedFields();

        return new CreateTopicsResponseTopic
        {
            Name = name,
            TopicId = topicId,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            NumPartitions = numPartitions,
            ReplicationFactor = replicationFactor,
            Configs = configs
        };
    }
}

/// <summary>
/// Configuration entry in CreateTopics response.
/// </summary>
public sealed class CreateTopicsResponseConfig
{
    /// <summary>
    /// The configuration name.
    /// </summary>
    public required string Name
    {
        get; init;
    }

    /// <summary>
    /// The configuration value.
    /// </summary>
    public string? Value
    {
        get; init;
    }

    /// <summary>
    /// True if the configuration is read-only.
    /// </summary>
    public bool ReadOnly
    {
        get; init;
    }

    /// <summary>
    /// The configuration source (v5+).
    /// </summary>
    public sbyte ConfigSource
    {
        get; init;
    } = -1;

    /// <summary>
    /// True if the config is sensitive.
    /// </summary>
    public bool IsSensitive
    {
        get; init;
    }

    public static CreateTopicsResponseConfig Read(ref KafkaProtocolReader reader, short version)
    {
        string name = reader.ReadCompactString() ?? string.Empty;

        string? value = reader.ReadCompactString();

        bool readOnly = reader.ReadBoolean();
        sbyte configSource = reader.ReadInt8();
        bool isSensitive = reader.ReadBoolean();

        reader.SkipTaggedFields();

        return new CreateTopicsResponseConfig
        {
            Name = name,
            Value = value,
            ReadOnly = readOnly,
            ConfigSource = configSource,
            IsSensitive = isSensitive
        };
    }
}
