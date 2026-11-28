namespace Dekaf.Protocol.Messages;

/// <summary>
/// TxnOffsetCommit request (API key 28).
/// Commits offsets within a transaction.
/// </summary>
public sealed class TxnOffsetCommitRequest : IKafkaRequest<TxnOffsetCommitResponse>
{
    internal const short TopicIdVersion = 6;

    public static ApiKey ApiKey => ApiKey.TxnOffsetCommit;
    public static short LowestSupportedVersion => 3;
    public static short HighestSupportedVersion => TopicIdVersion;

    private int _generationIdOrMemberEpoch = -1;

    /// <summary>
    /// The transactional ID.
    /// </summary>
    public required string TransactionalId
    {
        get; init;
    }

    /// <summary>
    /// The consumer group ID.
    /// </summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>
    /// The producer ID.
    /// </summary>
    public long ProducerId
    {
        get; init;
    }

    /// <summary>
    /// The producer epoch.
    /// </summary>
    public short ProducerEpoch
    {
        get; init;
    }

    /// <summary>
    /// The classic generation ID or consumer-protocol member epoch (v3+). Default -1.
    /// </summary>
    public int GenerationIdOrMemberEpoch
    {
        get
        {
            return _generationIdOrMemberEpoch;
        }
        init
        {
            _generationIdOrMemberEpoch = value;
        }
    }

    /// <summary>
    /// The generation ID of the consumer group (v3+). Use
    /// <see cref="GenerationIdOrMemberEpoch"/> for classic and consumer protocols.
    /// </summary>
    [Obsolete($"Use {nameof(GenerationIdOrMemberEpoch)} instead.")]
    public int GenerationId
    {
        get
        {
            return _generationIdOrMemberEpoch;
        }
        init
        {
            _generationIdOrMemberEpoch = value;
        }
    }

    /// <summary>
    /// The member ID of the consumer (v3+).
    /// </summary>
    public string MemberId
    {
        get; init;
    } = string.Empty;

    /// <summary>
    /// The group instance ID for static membership (v3+).
    /// </summary>
    public string? GroupInstanceId
    {
        get; init;
    }

    /// <summary>
    /// The topics and partitions with offsets to commit.
    /// </summary>
    public required IReadOnlyList<TxnOffsetCommitRequestTopic> Topics
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        writer.WriteCompactString(TransactionalId);

        writer.WriteCompactString(GroupId);

        writer.WriteInt64(ProducerId);
        writer.WriteInt16(ProducerEpoch);

        writer.WriteInt32(GenerationIdOrMemberEpoch);
        writer.WriteCompactString(MemberId);
        writer.WriteCompactNullableString(GroupInstanceId);

        writer.WriteCompactArray(
                    Topics,
                    static (ref KafkaProtocolWriter w, TxnOffsetCommitRequestTopic t, short v) => t.Write(ref w, v),
                    version);

        writer.WriteEmptyTaggedFields();
    }
}

/// <summary>
/// Topic in a TxnOffsetCommit request.
/// </summary>
public sealed class TxnOffsetCommitRequestTopic
{
    public string Name
    {
        get; init;
    } = string.Empty;
    public Guid TopicId
    {
        get; init;
    }
    public required IReadOnlyList<TxnOffsetCommitRequestPartition> Partitions
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (version >= TxnOffsetCommitRequest.TopicIdVersion)
        {
            writer.WriteUuid(TopicId);
        }
        else
        {
            writer.WriteCompactString(Name);
        }

        writer.WriteCompactArray(
            Partitions,
            static (ref KafkaProtocolWriter w, TxnOffsetCommitRequestPartition p, short v) => p.Write(ref w, v),
            version);

        writer.WriteEmptyTaggedFields();
    }
}

/// <summary>
/// Partition in a TxnOffsetCommit request.
/// </summary>
public sealed class TxnOffsetCommitRequestPartition
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required long CommittedOffset
    {
        get; init;
    }

    /// <summary>
    /// The committed leader epoch (v2+). Default -1.
    /// </summary>
    public int CommittedLeaderEpoch
    {
        get; init;
    } = -1;

    /// <summary>
    /// Optional metadata for the committed offset.
    /// </summary>
    public string? CommittedMetadata
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        writer.WriteInt32(PartitionIndex);
        writer.WriteInt64(CommittedOffset);

        writer.WriteInt32(CommittedLeaderEpoch);

        writer.WriteCompactNullableString(CommittedMetadata);

        writer.WriteEmptyTaggedFields();
    }
}
