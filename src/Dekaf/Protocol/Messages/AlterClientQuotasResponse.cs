namespace Dekaf.Protocol.Messages;

/// <summary>
/// AlterClientQuotas response (API key 49).
/// Contains per-entity alteration results.
/// </summary>
public sealed class AlterClientQuotasResponse : IKafkaResponse
{
    internal const int MaxEntryCount = 1_000_000;
    internal const int MaxEntityCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.AlterClientQuotas;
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
    /// Results for each entity alteration.
    /// </summary>
    public required IReadOnlyList<AlterClientQuotasResponseEntry> Entries
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        int throttleTimeMs = reader.ReadInt32();
        AlterClientQuotasResponseEntry[] entries = flexible
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => AlterClientQuotasResponseEntry.Read(ref r, v),
                version,
                minElementSize: 5,
                maxCount: MaxEntryCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => AlterClientQuotasResponseEntry.Read(ref r, v),
                version,
                minElementSize: 8,
                maxCount: MaxEntryCount);

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new AlterClientQuotasResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Entries = entries
        };
    }
}

/// <summary>
/// Per-entity result for AlterClientQuotas.
/// </summary>
public sealed class AlterClientQuotasResponseEntry
{
    /// <summary>
    /// Error code for this entity alteration.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// Error message for this entity alteration.
    /// </summary>
    public string? ErrorMessage
    {
        get; init;
    }

    /// <summary>
    /// Entity components for this result.
    /// </summary>
    public required IReadOnlyList<AlterClientQuotasEntityData> Entity
    {
        get; init;
    }

    public static AlterClientQuotasResponseEntry Read(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        var errorCode = (ErrorCode)reader.ReadInt16();
        string? errorMessage = flexible ? reader.ReadCompactString() : reader.ReadString();
        AlterClientQuotasEntityData[] entity = flexible
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r, short v) => ReadEntity(ref r, v),
                version,
                minElementSize: 3,
                maxCount: AlterClientQuotasResponse.MaxEntityCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r, short v) => ReadEntity(ref r, v),
                version,
                minElementSize: 4,
                maxCount: AlterClientQuotasResponse.MaxEntityCount);

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new AlterClientQuotasResponseEntry
        {
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            Entity = entity
        };
    }

    private static AlterClientQuotasEntityData ReadEntity(ref KafkaProtocolReader reader, short version)
    {
        bool flexible = version >= 1;
        string entityType = flexible ? reader.ReadCompactNonNullableString() : reader.ReadString() ?? string.Empty;
        string? entityName = flexible ? reader.ReadCompactString() : reader.ReadString();

        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new AlterClientQuotasEntityData
        {
            EntityType = entityType,
            EntityName = entityName
        };
    }
}
