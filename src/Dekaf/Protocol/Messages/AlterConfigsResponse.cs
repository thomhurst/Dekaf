namespace Dekaf.Protocol.Messages;

/// <summary>
/// AlterConfigs response (API key 33).
/// Contains the results of altering the configuration for resources.
/// </summary>
public sealed class AlterConfigsResponse : IKafkaResponse
{
    internal const int MaxResourceCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.AlterConfigs;
    public static short LowestSupportedVersion => 2;
    public static short HighestSupportedVersion => 2;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// The responses for each resource.
    /// </summary>
    public required IReadOnlyList<AlterConfigsResourceResponse> Responses
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        IReadOnlyList<AlterConfigsResourceResponse> responses;
        responses = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => AlterConfigsResourceResponse.Read(ref r, v),
            version,
            minElementSize: 6,
            maxCount: MaxResourceCount);

        reader.SkipTaggedFields();

        return new AlterConfigsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Responses = responses
        };
    }
}

/// <summary>
/// Per-resource response for AlterConfigs.
/// </summary>
public sealed class AlterConfigsResourceResponse
{
    /// <summary>
    /// The error code, or 0 if there was no error.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The error message, or null if there was no error.
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    /// <summary>
    /// The resource type.
    /// </summary>
    public sbyte ResourceType
    {
        get; init;
    }

    /// <summary>
    /// The resource name.
    /// </summary>
    public required string ResourceName
    {
        get; init;
    }

    public static AlterConfigsResourceResponse Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();

        string? errorMessage;
        errorMessage = reader.ReadCompactString();

        sbyte resourceType = reader.ReadInt8();

        string resourceName;
        resourceName = reader.ReadCompactString() ?? string.Empty;

        reader.SkipTaggedFields();

        return new AlterConfigsResourceResponse
        {
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            ResourceType = resourceType,
            ResourceName = resourceName
        };
    }
}
