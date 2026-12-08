using Dekaf.Consumer;

namespace Dekaf;

/// <summary>
/// Extension methods that forward advanced consumer operations to focused facets.
/// </summary>
public static class ConsumerFacetExtensions
{
    /// <summary>
    /// Manually assigns partitions.
    /// </summary>
    public static void Assign<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.Assign(partitions);
    }

    /// <summary>
    /// Unassigns all manually assigned partitions. Throws while the consumer is subscribed;
    /// see <see cref="IConsumerPartitions.Unassign"/>.
    /// </summary>
    public static void Unassign<TKey, TValue>(this IKafkaConsumer<TKey, TValue> consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.Unassign();
    }

    /// <summary>
    /// Manually adds partitions to the current assignment. Replaces any subscription and leaves the
    /// group; see <see cref="IConsumerPartitions.IncrementalAssign"/>.
    /// </summary>
    public static void IncrementalAssign<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        IEnumerable<TopicPartitionOffset> partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.IncrementalAssign(partitions);
    }

    /// <summary>
    /// Manually removes partitions from the current assignment. Throws while the consumer is
    /// subscribed; see <see cref="IConsumerPartitions.IncrementalUnassign"/>.
    /// </summary>
    public static void IncrementalUnassign<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        IEnumerable<TopicPartition> partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.IncrementalUnassign(partitions);
    }

    /// <summary>
    /// Gets the committed offset for a partition.
    /// </summary>
    public static ValueTask<long?> GetCommittedOffsetAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition partition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return consumer.Positions.GetCommittedOffsetAsync(partition, cancellationToken);
    }

    /// <summary>
    /// Gets committed offsets and leader epochs for the requested partitions in one request.
    /// Partitions without a committed offset are absent from the returned dictionary.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// The consumer implementation does not support bulk committed-offset lookup.
    /// </exception>
    public static ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> GetCommittedOffsetsAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        IReadOnlyCollection<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(partitions);
        if (consumer is not IConsumerCommittedOffsets committedOffsets)
        {
            throw new NotSupportedException(
                "The consumer does not support bulk committed-offset lookup");
        }

        return committedOffsets.GetCommittedOffsetsAsync(partitions, cancellationToken);
    }

    /// <summary>
    /// Gets the current position for a partition.
    /// </summary>
    public static long? GetPosition<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition partition)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return consumer.Positions.GetPosition(partition);
    }

    /// <summary>
    /// Gets cached lag for an assigned partition without performing network I/O.
    /// Returns null when assignment, position, or high-watermark data is unavailable, or when an
    /// assignment publication races the cache read.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// The consumer implementation does not expose partition lag.
    /// </exception>
    public static long? GetCurrentLag<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition partition)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return GetLagCapability(consumer).GetCurrentLag(partition);
    }

    /// <summary>
    /// Refreshes the partition high watermark from the broker and returns current lag.
    /// Returns null when the partition is unassigned or its position is unavailable.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// The consumer implementation does not expose partition lag.
    /// </exception>
    public static ValueTask<long?> QueryCurrentLagAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition partition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return GetLagCapability(consumer).QueryCurrentLagAsync(partition, cancellationToken);
    }

    /// <summary>
    /// Seeks to a specific offset.
    /// </summary>
    public static void Seek<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartitionOffset offset)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Positions.Seek(offset);
    }

    /// <summary>
    /// Seeks to the beginning of partitions, or of every assigned partition when
    /// <paramref name="partitions"/> is empty.
    /// </summary>
    public static void SeekToBeginning<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Positions.SeekToBeginning(partitions);
    }

    /// <summary>
    /// Seeks to the end of partitions, or of every assigned partition when
    /// <paramref name="partitions"/> is empty.
    /// </summary>
    public static void SeekToEnd<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Positions.SeekToEnd(partitions);
    }

    /// <summary>
    /// Pauses consumption from partitions.
    /// </summary>
    public static void Pause<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.Pause(partitions);
    }

    /// <summary>
    /// Resumes consumption from partitions.
    /// </summary>
    public static void Resume<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        consumer.Partitions.Resume(partitions);
    }

    /// <summary>
    /// Looks up offsets for partitions by timestamp.
    /// </summary>
    public static ValueTask<IReadOnlyDictionary<TopicPartition, long>> GetOffsetsForTimesAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        IEnumerable<TopicPartitionTimestamp> timestampsToSearch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return consumer.Offsets.GetOffsetsForTimesAsync(timestampsToSearch, cancellationToken);
    }

    /// <summary>
    /// Gets cached watermark offsets for a partition.
    /// </summary>
    public static WatermarkOffsets? GetWatermarkOffsets<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition topicPartition)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return consumer.Offsets.GetWatermarkOffsets(topicPartition);
    }

    /// <summary>
    /// Queries current watermark offsets for a partition.
    /// </summary>
    public static ValueTask<WatermarkOffsets> QueryWatermarkOffsetsAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        TopicPartition topicPartition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        return consumer.Offsets.QueryWatermarkOffsetsAsync(topicPartition, cancellationToken);
    }

    private static IConsumerLag GetLagCapability<TKey, TValue>(IKafkaConsumer<TKey, TValue> consumer)
    {
        return consumer as IConsumerLag
        ?? throw new NotSupportedException("The consumer does not expose partition lag");
    }
}
