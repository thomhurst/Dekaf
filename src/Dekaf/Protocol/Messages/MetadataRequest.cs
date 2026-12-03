namespace Dekaf.Protocol.Messages;

/// <summary>
/// Metadata request (API key 3).
/// Used to discover cluster topology, topic partitions, and leaders.
/// </summary>
public sealed class MetadataRequest : IKafkaRequest<MetadataResponse>
{
    // Metadata v10 introduced the wire field. Broker lookups by ID require v12.
    internal const short MinTopicIdLookupVersion = 12;

    public static ApiKey ApiKey => ApiKey.Metadata;
    public static short LowestSupportedVersion => 5;
    public static short HighestSupportedVersion => 13;
    public static bool IsFlexibleVersion(short version)
    {
        return version >= 9;
    }
    public static short GetRequestHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)2 : (short)1;
    }
    public static short GetResponseHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)1 : (short)0;
    }

    /// <summary>
    /// Topics to fetch metadata for. Null means all topics.
    /// </summary>
    public IReadOnlyList<MetadataRequestTopic>? Topics
    {
        get; init;
    }

    /// <summary>
    /// Whether to allow auto topic creation (v4+).
    /// </summary>
    public bool AllowAutoTopicCreation
    {
        get; init;
    } = true;

    /// <summary>
    /// Whether to include cluster authorized operations (v8–v10).
    /// </summary>
    public bool IncludeClusterAuthorizedOperations
    {
        get; init;
    }

    /// <summary>
    /// Whether to include topic authorized operations (v8+).
    /// </summary>
    public bool IncludeTopicAuthorizedOperations
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (!IsFlexibleVersion(version))
        {
            writer.WriteNullableArray(
                Topics,
                static (ref KafkaProtocolWriter w, MetadataRequestTopic topic) =>
                    w.WriteString(topic.Name ?? throw new InvalidOperationException(
                        "Metadata v5-v8 requires topic names.")));
            writer.WriteBoolean(AllowAutoTopicCreation);

            if (version >= 8)
            {
                writer.WriteBoolean(IncludeClusterAuthorizedOperations);
                writer.WriteBoolean(IncludeTopicAuthorizedOperations);
            }

            return;
        }

        if (Topics is null)
        {
            // Null array means fetch all topics
            writer.WriteUnsignedVarInt(0); // 0 means null for compact nullable arrays
        }
        else
        {
            writer.WriteCompactArray(
                Topics,
                static (ref KafkaProtocolWriter w, MetadataRequestTopic t, short v) => t.Write(ref w, v),
                version);
        }

        writer.WriteBoolean(AllowAutoTopicCreation);

        if (version <= 10)
        {
            writer.WriteBoolean(IncludeClusterAuthorizedOperations);
        }

        writer.WriteBoolean(IncludeTopicAuthorizedOperations);

        writer.WriteEmptyTaggedFields();
    }

    /// <summary>
    /// Creates a request to fetch metadata for all topics.
    /// </summary>
    public static MetadataRequest ForAllTopics()
    {
        return new()
        {
            Topics = null
        };
    }

    /// <summary>
    /// Creates a request to fetch metadata for specific topics.
    /// </summary>
    public static MetadataRequest ForTopics(params string[] topicNames)
    {
        // Pre-allocate array to avoid intermediate List allocation
        var topics = new MetadataRequestTopic[topicNames.Length];
        for (int i = 0; i < topicNames.Length; i++)
        {
            topics[i] = new MetadataRequestTopic { Name = topicNames[i] };
        }

        return new MetadataRequest { Topics = topics };
    }

    /// <summary>
    /// Creates a request to fetch metadata for specific topics.
    /// </summary>
    public static MetadataRequest ForTopics(IEnumerable<string> topicNames)
    {
        return ForTopics(topicNames, allowAutoTopicCreation: true);
    }

    internal static MetadataRequest ForTopicIds(IReadOnlyList<Guid> topicIds)
    {
        var topics = new MetadataRequestTopic[topicIds.Count];
        for (int i = 0; i < topics.Length; i++)
        {
            topics[i] = new MetadataRequestTopic { TopicId = topicIds[i] };
        }

        return new MetadataRequest { Topics = topics, AllowAutoTopicCreation = false };
    }

    internal static MetadataRequest ForTopics(
        IEnumerable<string> topicNames,
        bool allowAutoTopicCreation)
    {
        // Optimize for common collection types to avoid multiple enumerations
        if (topicNames is ICollection<string> collection)
        {
            var topics = new MetadataRequestTopic[collection.Count];
            int i = 0;
            foreach (string name in collection)
            {
                topics[i++] = new MetadataRequestTopic { Name = name };
            }

            return new MetadataRequest
            {
                Topics = topics,
                AllowAutoTopicCreation = allowAutoTopicCreation
            };
        }

        List<MetadataRequestTopic> topicList = topicNames.TryGetNonEnumeratedCount(out int count)
            ? new List<MetadataRequestTopic>(count)
            : [];

        foreach (string name in topicNames)
        {
            topicList.Add(new MetadataRequestTopic { Name = name });
        }

        return new MetadataRequest
        {
            Topics = topicList,
            AllowAutoTopicCreation = allowAutoTopicCreation
        };
    }
}

/// <summary>
/// Topic in a metadata request.
/// </summary>
public sealed class MetadataRequestTopic
{
    /// <summary>
    /// Topic ID (v10+). Null means use name.
    /// </summary>
    public Guid? TopicId
    {
        get; init;
    }

    /// <summary>
    /// Topic name. Null if using topic ID.
    /// </summary>
    public string? Name
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (version >= 10)
        {
            writer.WriteUuid(TopicId ?? Guid.Empty);
        }

        writer.WriteCompactNullableString(Name);
        writer.WriteEmptyTaggedFields();
    }
}
