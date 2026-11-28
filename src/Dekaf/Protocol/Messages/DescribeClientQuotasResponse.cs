namespace Dekaf.Protocol.Messages;

/// <summary>
/// DescribeClientQuotas response (API key 48).
/// Contains client quota values for matching entities.
/// </summary>
public sealed class DescribeClientQuotasResponse : IKafkaResponse
{
    internal const int MaxEntryCount = 1_000_000;
    internal const int MaxEntityCount = 1_000_000;
    internal const int MaxValueCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.DescribeClientQuotas;
    public static short LowestSupportedVersion => 0;
    public static short HighestSupportedVersion => 1;

    /// <summary>
    /// The duration in milliseconds for which the request was throttled due to quota violation.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// The message-level error code, or 0 if there was no error.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The message-level error message, or null if there was no error.
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    /// <summary>
    /// The matching quota entries, or null when the broker returns no entry array.
    /// </summary>
    public IReadOnlyList<DescribeClientQuotasResponseEntry>? Entries
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        int throttleTimeMs = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();
        string? errorMessage = ReadString(ref reader, flexible);

        DescribeClientQuotasResponseEntry[]? entries = flexible
            ? reader.ReadCompactNullableArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasResponseEntry.Read(ref r, v),
                version,
                minElementSize: 3,
                maxCount: MaxEntryCount)
            : reader.ReadNullableArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasResponseEntry.Read(ref r, v),
                version,
                minElementSize: 8,
                maxCount: MaxEntryCount);

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeClientQuotasResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            Entries = entries
        };
    }

    internal static string ReadRequiredString(ref KafkaProtocolReader reader, bool flexible)
    {
        return flexible ? reader.ReadCompactNonNullableString() : reader.ReadString() ?? string.Empty;
    }

    internal static string? ReadString(ref KafkaProtocolReader reader, bool flexible)
    {
        return flexible ? reader.ReadCompactString() : reader.ReadString();
    }
}

/// <summary>
/// Client quota entry in a DescribeClientQuotas response.
/// </summary>
public sealed class DescribeClientQuotasResponseEntry
{
    /// <summary>
    /// Entity components for the quota entry.
    /// </summary>
    public required IReadOnlyList<DescribeClientQuotasEntityData> Entity
    {
        get; init;
    }

    /// <summary>
    /// Quota key/value pairs for the entity.
    /// </summary>
    public required IReadOnlyList<DescribeClientQuotasValueData> Values
    {
        get; init;
    }

    public static DescribeClientQuotasResponseEntry Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        DescribeClientQuotasEntityData[] entity = flexible
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasEntityData.Read(ref r, v),
                version,
                minElementSize: 3,
                maxCount: DescribeClientQuotasResponse.MaxEntityCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasEntityData.Read(ref r, v),
                version,
                minElementSize: 4,
                maxCount: DescribeClientQuotasResponse.MaxEntityCount);

        DescribeClientQuotasValueData[] values = flexible
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasValueData.Read(ref r, v),
                version,
                minElementSize: 10,
                maxCount: DescribeClientQuotasResponse.MaxValueCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => DescribeClientQuotasValueData.Read(ref r, v),
                version,
                minElementSize: 10,
                maxCount: DescribeClientQuotasResponse.MaxValueCount);

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeClientQuotasResponseEntry
        {
            Entity = entity,
            Values = values
        };
    }
}

/// <summary>
/// Client quota entity component data.
/// </summary>
public sealed class DescribeClientQuotasEntityData
{
    /// <summary>
    /// Entity type name: user, client-id, or ip.
    /// </summary>
    public required string EntityType
    {
        get; init;
    }

    /// <summary>
    /// Entity name, or null for the default entity.
    /// </summary>
    public string? EntityName
    {
        get; init;
    }

    public static DescribeClientQuotasEntityData Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        string entityType = DescribeClientQuotasResponse.ReadRequiredString(ref reader, flexible);
        string? entityName = DescribeClientQuotasResponse.ReadString(ref reader, flexible);

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeClientQuotasEntityData
        {
            EntityType = entityType,
            EntityName = entityName
        };
    }
}

/// <summary>
/// Client quota value data.
/// </summary>
public sealed class DescribeClientQuotasValueData
{
    /// <summary>
    /// Quota key.
    /// </summary>
    public required string Key
    {
        get; init;
    }

    /// <summary>
    /// Quota value.
    /// </summary>
    public required double Value
    {
        get; init;
    }

    public static DescribeClientQuotasValueData Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        string key = DescribeClientQuotasResponse.ReadRequiredString(ref reader, flexible);
        double value = reader.ReadFloat64();

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new DescribeClientQuotasValueData
        {
            Key = key,
            Value = value
        };
    }
}
