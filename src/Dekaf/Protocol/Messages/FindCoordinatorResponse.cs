namespace Dekaf.Protocol.Messages;

/// <summary>
/// FindCoordinator response (API key 10).
/// Contains the coordinator node information.
/// </summary>
public sealed class FindCoordinatorResponse : IKafkaResponse
{
    public static ApiKey ApiKey => ApiKey.FindCoordinator;
    public static short LowestSupportedVersion => 4;
    public static short HighestSupportedVersion => 6;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Coordinator responses.
    /// </summary>
    public required IReadOnlyList<Coordinator> Coordinators
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        Coordinator[] coordinators = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => Coordinator.Read(ref r, v),
            version,
            minElementSize: 14,
            maxCount: ResponseArrayLimits.MaxCoordinatorCount);

        reader.SkipTaggedFields();

        return new FindCoordinatorResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Coordinators = coordinators
        };
    }
}

/// <summary>
/// Coordinator information (v4+).
/// </summary>
public sealed class Coordinator
{
    public required string Key
    {
        get; init;
    }
    public required int NodeId
    {
        get; init;
    }
    public required string Host
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
    public ErrorCode ErrorCode
    {
        get; init;
    }
    public string? ErrorMessage
    {
        get; init;
    }

    public static Coordinator Read(ref KafkaProtocolReader reader, short version)
    {
        string key = reader.ReadCompactNonNullableString();
        int nodeId = reader.ReadInt32();
        string host = reader.ReadCompactNonNullableString();
        int port = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();
        string? errorMessage = reader.ReadCompactString();

        reader.SkipTaggedFields();

        return new Coordinator
        {
            Key = key,
            NodeId = nodeId,
            Host = host,
            Port = port,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };
    }
}
