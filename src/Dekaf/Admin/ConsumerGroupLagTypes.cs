using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Admin;

/// <summary>Options for computing consumer-group lag.</summary>
public sealed class ListConsumerGroupLagOptions
{
    /// <summary>
    /// Selects the end offset lag is measured against: the log-end offset (high watermark) for
    /// <see cref="IsolationLevel.ReadUncommitted"/>, or the last stable offset for
    /// <see cref="IsolationLevel.ReadCommitted"/>. Match the isolation level the group's consumers use.
    /// </summary>
    public IsolationLevel IsolationLevel
    {
        get; init;
    } = IsolationLevel.ReadUncommitted;

    /// <summary>Waits for pending transactional offset commits to commit or abort before reading them.</summary>
    public bool RequireStable
    {
        get; init;
    }

    /// <summary>Total operation budget in milliseconds, covering the committed-offset and end-offset lookups.</summary>
    public int TimeoutMs
    {
        get; init;
    } = 30000;
}

/// <summary>Group-level status and per-partition lag for one consumer group.</summary>
public sealed class ConsumerGroupLagResult
{
    public required string GroupId
    {
        get; init;
    }

    /// <summary>The group lookup error; when set, <see cref="Partitions"/> is empty.</summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// Lag per partition: every partition with a committed offset, or the selected partitions
    /// when the query names them.
    /// </summary>
    public required IReadOnlyDictionary<TopicPartition, ConsumerGroupPartitionLag> Partitions
    {
        get; init;
    }

    internal static ConsumerGroupLagResult Create(
        ConsumerGroupOffsetsResult offsets,
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>? endOffsets,
        IReadOnlyDictionary<TopicPartition, ErrorCode>? partitionErrors)
    {
        var partitions = new Dictionary<TopicPartition, ConsumerGroupPartitionLag>(offsets.Offsets.Count);
        foreach ((TopicPartition partition, ConsumerGroupOffsetResult committed) in offsets.Offsets)
        {
            long? committedOffset = committed.Offset?.Offset;
            ErrorCode errorCode = committed.ErrorCode;
            long? endOffset = null;
            if (errorCode == ErrorCode.None && partitionErrors is not null &&
                partitionErrors.TryGetValue(partition, out ErrorCode partitionError))
            {
                errorCode = partitionError;
            }
            else if (errorCode == ErrorCode.None && endOffsets is not null &&
                endOffsets.TryGetValue(partition, out ListOffsetsResultInfo? end))
            {
                endOffset = end.Offset;
            }

            partitions.Add(partition, new ConsumerGroupPartitionLag
            {
                TopicPartition = partition,
                ErrorCode = errorCode,
                CommittedOffset = committedOffset,
                EndOffset = endOffset,
                // An offset committed past the end (for example after the log was truncated)
                // is reported as no lag rather than negative lag.
                Lag = committedOffset is { } c && endOffset is { } e ? Math.Max(0, e - c) : null
            });
        }

        return new ConsumerGroupLagResult { GroupId = offsets.GroupId, ErrorCode = offsets.ErrorCode, Partitions = partitions };
    }
}

/// <summary>Committed offset, end offset and lag for one partition of a consumer group.</summary>
public sealed class ConsumerGroupPartitionLag
{
    public required TopicPartition TopicPartition
    {
        get; init;
    }

    /// <summary>
    /// The partition lookup error, for example <see cref="ErrorCode.UnknownTopicOrPartition"/> when
    /// the group still has an offset for a deleted topic, or <see cref="ErrorCode.TopicAuthorizationFailed"/>
    /// when the caller cannot read the partition's end offset. When set, <see cref="EndOffset"/> and
    /// <see cref="Lag"/> are null.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>The group's committed offset, or null when the group has not committed one.</summary>
    public long? CommittedOffset
    {
        get; init;
    }

    /// <summary>The end offset for the requested isolation level, or null when it could not be read.</summary>
    public long? EndOffset
    {
        get; init;
    }

    /// <summary>
    /// <see cref="EndOffset"/> minus <see cref="CommittedOffset"/>, never negative; null when either is null.
    /// </summary>
    public long? Lag
    {
        get; init;
    }
}
