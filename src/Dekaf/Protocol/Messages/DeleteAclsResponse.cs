namespace Dekaf.Protocol.Messages;

/// <summary>
/// DeleteAcls response (API key 31).
/// Contains the results of ACL deletion requests.
/// </summary>
public sealed class DeleteAclsResponse : IKafkaResponse
{
    internal const int MaxFilterResultCount = 1_000_000;
    internal const int MaxMatchingAclCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.DeleteAcls;
    public static short LowestSupportedVersion => 2;
    public static short HighestSupportedVersion => 3;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// The results for each filter.
    /// </summary>
    public required IReadOnlyList<DeleteAclsFilterResult> FilterResults
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        IReadOnlyList<DeleteAclsFilterResult> filterResults;
        filterResults = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => DeleteAclsFilterResult.Read(ref r, v),
            version,
            minElementSize: 5,
            maxCount: MaxFilterResultCount);

        reader.SkipTaggedFields();

        return new DeleteAclsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            FilterResults = filterResults
        };
    }
}

/// <summary>
/// The result of a delete ACL filter.
/// </summary>
public sealed class DeleteAclsFilterResult
{
    /// <summary>
    /// The error code, or 0 if the filter was a success.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The error message, or null if the filter was a success.
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    /// <summary>
    /// The ACLs that were deleted.
    /// </summary>
    public required IReadOnlyList<DeleteAclsMatchingAcl> MatchingAcls
    {
        get; init;
    }

    public static DeleteAclsFilterResult Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();

        string? errorMessage;
        errorMessage = reader.ReadCompactString();

        IReadOnlyList<DeleteAclsMatchingAcl> matchingAcls;
        matchingAcls = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => DeleteAclsMatchingAcl.Read(ref r, v),
            version,
            minElementSize: 11,
            maxCount: DeleteAclsResponse.MaxMatchingAclCount);

        reader.SkipTaggedFields();

        return new DeleteAclsFilterResult
        {
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            MatchingAcls = matchingAcls
        };
    }
}

/// <summary>
/// An ACL that was deleted by a filter.
/// </summary>
public sealed class DeleteAclsMatchingAcl
{
    /// <summary>
    /// The deletion error code, or 0 if the deletion succeeded.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The deletion error message, or null if the deletion succeeded.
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

    /// <summary>
    /// The resource pattern type (v1+).
    /// </summary>
    public sbyte PatternType
    {
        get; init;
    } = 3; // Literal

    /// <summary>
    /// The principal.
    /// </summary>
    public required string Principal
    {
        get; init;
    }

    /// <summary>
    /// The host.
    /// </summary>
    public required string Host
    {
        get; init;
    }

    /// <summary>
    /// The operation.
    /// </summary>
    public sbyte Operation
    {
        get; init;
    }

    /// <summary>
    /// The permission type.
    /// </summary>
    public sbyte PermissionType
    {
        get; init;
    }

    public static DeleteAclsMatchingAcl Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();

        string? errorMessage;
        errorMessage = reader.ReadCompactString();

        sbyte resourceType = reader.ReadInt8();

        string resourceName;
        resourceName = reader.ReadCompactString() ?? string.Empty;

        sbyte patternType = reader.ReadInt8();

        string principal;
        string host;
        principal = reader.ReadCompactString() ?? string.Empty;
        host = reader.ReadCompactString() ?? string.Empty;

        sbyte operation = reader.ReadInt8();
        sbyte permissionType = reader.ReadInt8();

        reader.SkipTaggedFields();

        return new DeleteAclsMatchingAcl
        {
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            ResourceType = resourceType,
            ResourceName = resourceName,
            PatternType = patternType,
            Principal = principal,
            Host = host,
            Operation = operation,
            PermissionType = permissionType
        };
    }
}
