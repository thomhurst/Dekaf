namespace Dekaf.Protocol.Messages;

/// <summary>
/// AddOffsetsToTxn response (API key 25).
/// </summary>
public sealed class AddOffsetsToTxnResponse : IKafkaResponse
{
    public static ApiKey ApiKey => ApiKey.AddOffsetsToTxn;
    public static short LowestSupportedVersion => 0;
    public static short HighestSupportedVersion => 4;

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

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();

        if (AddOffsetsToTxnRequest.IsFlexibleVersion(version))
        {
            reader.SkipTaggedFields();
        }

        return new AddOffsetsToTxnResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode
        };
    }
}
