namespace Dekaf.Protocol.Messages;

/// <summary>
/// AddPartitionsToTxn response (API key 24).
/// Contains the results of adding partitions to a transaction.
/// v0-v3: Flat format with topic results.
/// v4+: Wrapped in ResultsByTransaction array (supports batched responses).
/// </summary>
public sealed class AddPartitionsToTxnResponse : IKafkaResponse
{
    // A response echoes one client request. One million entries is deliberately
    // conservative while still bounding hostile frame-valid object allocation.
    internal const int MaxTopicCount = 1_000_000;
    internal const int MaxPartitionCount = 1_000_000;

    public static ApiKey ApiKey => ApiKey.AddPartitionsToTxn;
    public static short LowestSupportedVersion => 3;
    public static short HighestSupportedVersion => 3;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Top-level error code (v4+ only). Defaults to None.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// The results for each topic.
    /// </summary>
    public required IReadOnlyList<AddPartitionsToTxnTopicResult> Results
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();

        if (version >= 4)
        {
            return ReadV4(ref reader, throttleTimeMs);
        }

        return ReadV0ToV3(ref reader, version, throttleTimeMs);
    }

    private static IKafkaResponse ReadV4(ref KafkaProtocolReader reader, int throttleTimeMs)
    {
        // v4+: ErrorCode (top-level, new in v4)
        var errorCode = (ErrorCode)reader.ReadInt16();

        // ResultsByTransaction compact array — unwrap the first (and typically only) transaction result
        int transactionCount = reader.ReadUnsignedVarInt() - 1;
        var results = new List<AddPartitionsToTxnTopicResult>();

        for (int t = 0; t < transactionCount; t++)
        {
            // TransactionalId (we skip it — we only send one transaction at a time)
            _ = reader.ReadCompactNonNullableString();

            // TopicResults compact array
            int topicCount = reader.ReadUnsignedVarInt() - 1;
            for (int i = 0; i < topicCount; i++)
            {
                results.Add(AddPartitionsToTxnTopicResult.Read(ref reader, 4));
            }

            // Transaction-level tagged fields
            reader.SkipTaggedFields();
        }

        // Response-level tagged fields
        reader.SkipTaggedFields();

        return new AddPartitionsToTxnResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode,
            Results = results
        };
    }

    private static IKafkaResponse ReadV0ToV3(ref KafkaProtocolReader reader, short version, int throttleTimeMs)
    {
        AddPartitionsToTxnTopicResult[] results = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => AddPartitionsToTxnTopicResult.Read(ref r, v),
            version,
            minElementSize: 3,
            maxCount: MaxTopicCount);

        reader.SkipTaggedFields();

        return new AddPartitionsToTxnResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            Results = results
        };
    }
}

/// <summary>
/// Per-topic result in an AddPartitionsToTxn response.
/// </summary>
public sealed class AddPartitionsToTxnTopicResult
{
    public required string Name
    {
        get; init;
    }
    public required IReadOnlyList<AddPartitionsToTxnPartitionResult> Partitions
    {
        get; init;
    }

    public static AddPartitionsToTxnTopicResult Read(ref KafkaProtocolReader reader, short version)
    {
        string name = reader.ReadCompactNonNullableString();

        AddPartitionsToTxnPartitionResult[] partitions = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => AddPartitionsToTxnPartitionResult.Read(ref r, v),
            version,
            minElementSize: 7,
            maxCount: AddPartitionsToTxnResponse.MaxPartitionCount);

        reader.SkipTaggedFields();

        return new AddPartitionsToTxnTopicResult
        {
            Name = name,
            Partitions = partitions
        };
    }
}

/// <summary>
/// Per-partition result in an AddPartitionsToTxn response.
/// </summary>
public sealed class AddPartitionsToTxnPartitionResult
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required ErrorCode ErrorCode
    {
        get; init;
    }

    public static AddPartitionsToTxnPartitionResult Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();

        reader.SkipTaggedFields();

        return new AddPartitionsToTxnPartitionResult
        {
            PartitionIndex = partitionIndex,
            ErrorCode = errorCode
        };
    }
}
