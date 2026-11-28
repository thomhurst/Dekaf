namespace Dekaf.Protocol.Messages;

/// <summary>
/// InitProducerId response (API key 22).
/// Contains the allocated producer ID and epoch.
/// </summary>
public sealed class InitProducerIdResponse : IKafkaResponse
{
    public static ApiKey ApiKey => ApiKey.InitProducerId;
    public static short LowestSupportedVersion => 2;
    public static short HighestSupportedVersion => 6;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// The error code, or 0 if there was no error.
    /// </summary>
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The producer ID.
    /// </summary>
    public long ProducerId
    {
        get; init;
    } = -1;

    /// <summary>
    /// The producer epoch.
    /// </summary>
    public short ProducerEpoch
    {
        get; init;
    } = -1;

    /// <summary>
    /// Producer ID for an ongoing prepared transaction returned by InitProducerId v6.
    /// </summary>
    public long OngoingTransactionProducerId
    {
        get; init;
    } = -1;

    /// <summary>
    /// Producer epoch for an ongoing prepared transaction returned by InitProducerId v6.
    /// </summary>
    public short OngoingTransactionProducerEpoch
    {
        get; init;
    } = -1;

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        long ongoingTransactionProducerId = -1L;
        short ongoingTransactionProducerEpoch = -1;

        if (version >= 6)
        {
            ongoingTransactionProducerId = reader.ReadInt64();
            ongoingTransactionProducerEpoch = reader.ReadInt16();
        }

        reader.SkipTaggedFields();

        return new InitProducerIdResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode,
            ProducerId = producerId,
            ProducerEpoch = producerEpoch,
            OngoingTransactionProducerId = ongoingTransactionProducerId,
            OngoingTransactionProducerEpoch = ongoingTransactionProducerEpoch
        };
    }
}
