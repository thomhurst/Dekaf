using Dekaf.Protocol;

namespace Dekaf.Consumer;

internal static class AutoOffsetResetStrategy
{
    /// <summary>The policy for a partition without a position. Partitions added to a topic later can have their own.</summary>
    public static AutoOffsetReset GetPolicy(ConsumerOptions options, bool isNewPartition)
    {
        return isNewPartition && options.AutoOffsetResetNewPartitions is { } newPartitionPolicy
            ? newPartitionPolicy
            : options.AutoOffsetReset;
    }

    public static long GetListOffsetsTimestamp(
        ConsumerOptions options,
        DateTimeOffset now,
        TopicPartition? partition = null,
        bool isNewPartition = false)
    {
        AutoOffsetReset policy = GetPolicy(options, isNewPartition);
        TimeSpan? duration = isNewPartition && options.AutoOffsetResetNewPartitions is not null
            ? options.AutoOffsetResetNewPartitionsDuration
            : options.AutoOffsetResetDuration;

        return policy switch
        {
            AutoOffsetReset.Earliest => -2,
            AutoOffsetReset.Latest => -1,
            AutoOffsetReset.ByDuration => GetByDurationTimestamp(duration, now),
            AutoOffsetReset.None => throw new KafkaException(
                ErrorCode.OffsetOutOfRange,
                GetOffsetResetNoneMessage(partition, options.GroupId)),
            _ => throw new InvalidOperationException($"Unknown AutoOffsetReset value: {policy}")
        };
    }

    private static string GetOffsetResetNoneMessage(TopicPartition? partition, string? groupId)
    {
        return (partition, groupId) switch
        {
            ({ } tp, { Length: > 0 } group) =>
                $"No committed offset for group '{group}', partition {tp.Topic}-{tp.Partition} and auto.offset.reset is 'none'",
            ({ } tp, _) =>
                $"No committed offset for {tp.Topic}-{tp.Partition} and auto.offset.reset is 'none'",
            (_, { Length: > 0 } group) =>
                $"No committed offset for group '{group}' and auto.offset.reset is 'none'",
            _ => "No committed offset and auto.offset.reset is 'none'"
        };
    }

    /// <summary>
    /// The error for a fetch position the broker reports out of range when
    /// auto.offset.reset is 'none'. Unlike a missing committed offset, a seek to a valid
    /// offset recovers the partition.
    /// </summary>
    public static KafkaException CreateOutOfRangeException(TopicPartition partition, long fetchPosition)
    {
        return new KafkaException(
            ErrorCode.OffsetOutOfRange,
            $"Fetch position {fetchPosition} is out of range for {partition.Topic}-{partition.Partition} and auto.offset.reset is 'none'");
    }

    public static long GetByDurationTimestamp(TimeSpan? duration, DateTimeOffset now)
    {
        if (duration is null)
        {
            throw new InvalidOperationException(
                $"{nameof(ConsumerOptions.AutoOffsetResetDuration)} must be set when {nameof(ConsumerOptions.AutoOffsetReset)} is {nameof(AutoOffsetReset.ByDuration)}.");
        }

        ValidateDuration(duration.Value);
        return now.Subtract(duration.Value).ToUnixTimeMilliseconds();
    }

    public static void ValidateOptions(ConsumerOptions options)
    {
        if (options.AutoOffsetReset == AutoOffsetReset.ByDuration)
        {
            if (options.AutoOffsetResetDuration is null)
            {
                throw new InvalidOperationException(
                    $"{nameof(ConsumerOptions.AutoOffsetResetDuration)} must be set when {nameof(ConsumerOptions.AutoOffsetReset)} is {nameof(AutoOffsetReset.ByDuration)}.");
            }

            ValidateDuration(options.AutoOffsetResetDuration.Value);
        }

        if (options.AutoOffsetResetNewPartitions == AutoOffsetReset.None)
        {
            throw new InvalidOperationException(
                $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitions)} does not support {nameof(AutoOffsetReset.None)}. " +
                "Use Earliest, Latest, or ByDuration.");
        }

        if (options.AutoOffsetResetNewPartitions == AutoOffsetReset.ByDuration)
        {
            if (options.AutoOffsetResetNewPartitionsDuration is null)
            {
                throw new InvalidOperationException(
                    $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitionsDuration)} must be set when " +
                    $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitions)} is {nameof(AutoOffsetReset.ByDuration)}.");
            }

            ValidateDuration(options.AutoOffsetResetNewPartitionsDuration.Value);
        }

        if (options.AutoOffsetResetNewPartitions is not null && string.IsNullOrWhiteSpace(options.GroupId))
        {
            throw new InvalidOperationException(
                $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitions)} requires a consumer group subscription.");
        }
    }

    public static void ValidateDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Duration-based offset reset does not allow negative durations.");
        }
    }
}
