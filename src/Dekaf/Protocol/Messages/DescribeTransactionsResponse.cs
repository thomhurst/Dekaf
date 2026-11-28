namespace Dekaf.Protocol.Messages;

/// <summary>
/// DescribeTransactions response (API key 65).
/// Contains transaction coordinator state for transactional IDs.
/// </summary>
public sealed class DescribeTransactionsResponse : IKafkaResponse
{
    internal const int MaxTransactionCount = 100_000;

    public static ApiKey ApiKey => ApiKey.DescribeTransactions;
    public static short LowestSupportedVersion => 0;
    // Kafka 4.4.0 ships DescribeTransactions v0 only. The v1 codec (KIP-994 TransactionLastUpdateTimeMs)
    // is kept for a future release, but v1 must not be negotiated until a released schema is re-verified.
    public static short HighestSupportedVersion => 0;

    public int ThrottleTimeMs
    {
        get; init;
    }
    public required IReadOnlyList<DescribeTransactionsResponseState> TransactionStates
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        DescribeTransactionsResponseState[] transactionStates = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => DescribeTransactionsResponseState.Read(ref r, v),
            version,
            minElementSize: version >= 1 ? 36 : 28,
            maxCount: MaxTransactionCount);

        reader.SkipTaggedFields();

        return new DescribeTransactionsResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            TransactionStates = transactionStates
        };
    }
}

/// <summary>
/// Transaction state in a DescribeTransactions response.
/// </summary>
public sealed class DescribeTransactionsResponseState
{
    public ErrorCode ErrorCode
    {
        get; init;
    }
    public required string TransactionalId
    {
        get; init;
    }
    public required string TransactionState
    {
        get; init;
    }
    public int TransactionTimeoutMs
    {
        get; init;
    }
    public long TransactionStartTimeMs
    {
        get; init;
    }
    public long? TransactionLastUpdateTimeMs
    {
        get; init;
    }
    public long ProducerId
    {
        get; init;
    }
    public short ProducerEpoch
    {
        get; init;
    }
    public required IReadOnlyList<DescribeTransactionsResponseTopic> Topics
    {
        get; init;
    }

    public static DescribeTransactionsResponseState Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();
        string transactionalId = reader.ReadCompactNonNullableString();
        string transactionState = reader.ReadCompactNonNullableString();
        int transactionTimeoutMs = reader.ReadInt32();
        long transactionStartTimeMs = reader.ReadInt64();
        long? transactionLastUpdateTimeMs = version >= 1 ? reader.ReadInt64() : null;
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        DescribeTransactionsResponseTopic[] topics = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r) => DescribeTransactionsResponseTopic.Read(ref r),
            minElementSize: 3,
            maxCount: ResponseArrayLimits.MaxTopicCount);

        reader.SkipTaggedFields();

        return new DescribeTransactionsResponseState
        {
            ErrorCode = errorCode,
            TransactionalId = transactionalId,
            TransactionState = transactionState,
            TransactionTimeoutMs = transactionTimeoutMs,
            TransactionStartTimeMs = transactionStartTimeMs,
            TransactionLastUpdateTimeMs = transactionLastUpdateTimeMs,
            ProducerId = producerId,
            ProducerEpoch = producerEpoch,
            Topics = topics
        };
    }
}

/// <summary>
/// Topic in a DescribeTransactions response state.
/// </summary>
public sealed class DescribeTransactionsResponseTopic
{
    public required string Topic
    {
        get; init;
    }
    public required IReadOnlyList<int> Partitions
    {
        get; init;
    }

    public static DescribeTransactionsResponseTopic Read(ref KafkaProtocolReader reader)
    {
        string topic = reader.ReadCompactNonNullableString();
        int[] partitions = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r) => r.ReadInt32(),
            minElementSize: 4,
            maxCount: ResponseArrayLimits.MaxPartitionCount);

        reader.SkipTaggedFields();

        return new DescribeTransactionsResponseTopic
        {
            Topic = topic,
            Partitions = partitions
        };
    }
}
