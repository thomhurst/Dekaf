namespace Dekaf.Protocol.Messages;

/// <summary>
/// AddOffsetsToTxn request (API key 25).
/// Adds a consumer group's offsets to a transaction.
/// </summary>
/// <remarks>
/// Versions 0-2 are not flexible. Apache Kafka 4.0+ brokers accept v2+, but other Kafka-compatible
/// brokers (Redpanda, for example) only offer v0-1, so the legacy encoding is kept for them.
/// </remarks>
public sealed class AddOffsetsToTxnRequest : IKafkaRequest<AddOffsetsToTxnResponse>
{
    public static ApiKey ApiKey => ApiKey.AddOffsetsToTxn;
    public static short LowestSupportedVersion => 0;
    public static short HighestSupportedVersion => 4;

    /// <summary>
    /// The transactional ID.
    /// </summary>
    public required string TransactionalId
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
    /// The consumer group ID whose offsets should be included in the transaction.
    /// </summary>
    public required string GroupId
    {
        get; init;
    }

    public static bool IsFlexibleVersion(short version)
    {
        return version >= 3;
    }

    public static short GetRequestHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)2 : (short)1;
    }

    public static short GetResponseHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)1 : (short)0;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        bool flexible = IsFlexibleVersion(version);

        if (flexible)
        {
            writer.WriteCompactString(TransactionalId);
        }
        else
        {
            writer.WriteString(TransactionalId);
        }

        writer.WriteInt64(ProducerId);
        writer.WriteInt16(ProducerEpoch);

        if (flexible)
        {
            writer.WriteCompactString(GroupId);
            writer.WriteEmptyTaggedFields();
        }
        else
        {
            writer.WriteString(GroupId);
        }
    }
}
