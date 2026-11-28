namespace Dekaf.Protocol.Messages;

/// <summary>
/// DeleteGroups response (API key 42).
/// Contains the results of group deletion requests.
/// </summary>
public sealed class DeleteGroupsResponse : IKafkaResponse
{
    public static ApiKey ApiKey => ApiKey.DeleteGroups;
    public static short LowestSupportedVersion => 2;
    public static short HighestSupportedVersion => 3;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation
    /// (zero if not throttled).
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Results for each group.
    /// </summary>
    public required IReadOnlyList<DeleteGroupsResponseResult> Results
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        IReadOnlyList<DeleteGroupsResponseResult> results;
        results = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => DeleteGroupsResponseResult.Read(ref r, v),
            version,
            minElementSize: 4,
            maxCount: ResponseArrayLimits.MaxGroupCount) ?? [];

        reader.SkipTaggedFields();

        return new DeleteGroupsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Results = results
        };
    }
}

/// <summary>
/// Per-group result for DeleteGroups.
/// </summary>
public sealed class DeleteGroupsResponseResult
{
    /// <summary>
    /// The group ID.
    /// </summary>
    public required string GroupId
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
    /// The broker's error message, or null if there was no error or the broker sent none (v3+).
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    public static DeleteGroupsResponseResult Read(ref KafkaProtocolReader reader, short version)
    {
        string groupId = reader.ReadCompactString() ?? string.Empty;

        var errorCode = (ErrorCode)reader.ReadInt16();
        string? errorMessage = version >= 3 ? reader.ReadCompactString() : null;

        reader.SkipTaggedFields();

        return new DeleteGroupsResponseResult
        {
            GroupId = groupId,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };
    }
}
