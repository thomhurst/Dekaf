using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    /// <summary>
    /// Finds the offset for an admin offset query. Throws when the partition does not exist.
    /// </summary>
    internal OffsetAndTimestamp FindOffset(TopicPartitionOffsetSpec spec, IsolationLevel isolationLevel)
    {
        TopicPartition partition = spec.TopicPartition;

        // One lock covers the check and the read, so a concurrent delete cannot look like an empty partition.
        lock (_gate)
        {
            if (!ContainsTopicPartitionUnderLock(partition))
            {
                throw CreateNoLeaderException(partition);
            }

            return spec.Spec switch
            {
                // Without tiered storage, the local log is the whole log.
                OffsetSpec.Earliest or OffsetSpec.EarliestLocal => FindOffsetForTimestamp(
                    partition, TopicPartitionTimestamp.Earliest, isolationLevel),
                OffsetSpec.Latest => FindOffsetForTimestamp(
                    partition, TopicPartitionTimestamp.Latest, isolationLevel),
                OffsetSpec.MaxTimestamp => FindMaxTimestamp(partition, isolationLevel),
                OffsetSpec.Timestamp => FindOffsetForTimestamp(
                    partition, spec.Timestamp ?? 0, isolationLevel),
                _ => OffsetAndTimestamp.NotFound
            };
        }
    }

    /// <summary>
    /// Reads a partition's end offset for the isolation level, checking under the same lock that the partition exists.
    /// Returns the partition error, or <see cref="ErrorCode.None"/> when <paramref name="found"/> holds the end offset.
    /// </summary>
    internal ErrorCode FindLatestOffset(TopicPartition partition, IsolationLevel isolationLevel, out OffsetAndTimestamp found)
    {
        lock (_gate)
        {
            ErrorCode error = GetTopicPartitionErrorUnderLock(partition);
            found = error == ErrorCode.None
                ? FindOffsetForTimestamp(partition, TopicPartitionTimestamp.Latest, isolationLevel)
                : OffsetAndTimestamp.NotFound;
            return error;
        }
    }

    /// <summary>
    /// Finds the first record, including transaction control records, at or after a timestamp.
    /// The earliest and latest sentinels return an offset without a timestamp, as a broker does.
    /// </summary>
    internal OffsetAndTimestamp FindOffsetForTimestamp(
        TopicPartition topicPartition,
        long timestamp,
        IsolationLevel isolationLevel)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
                (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
            {
                return OffsetAndTimestamp.NotFound;
            }

            PartitionState partition = topic.Partitions[topicPartition.Partition];
            if (timestamp == TopicPartitionTimestamp.Earliest)
            {
                return new OffsetAndTimestamp(partition.LogStartOffset, -1);
            }

            long endOffset = GetWatermarks(topicPartition, isolationLevel).High;
            if (timestamp == TopicPartitionTimestamp.Latest)
            {
                return new OffsetAndTimestamp(endOffset, -1);
            }

            OffsetAndTimestamp found = OffsetAndTimestamp.NotFound;
            foreach (InMemoryRecord record in partition.Records)
            {
                if (record.TimestampMs >= timestamp)
                {
                    found = new OffsetAndTimestamp(record.Offset, record.TimestampMs);
                    break;
                }
            }

            foreach (OffsetAndTimestamp control in partition.ControlRecords)
            {
                if (control.Timestamp >= timestamp)
                {
                    if (found.Offset < 0 || control.Offset < found.Offset)
                    {
                        found = control;
                    }

                    break;
                }
            }

            return found.Offset < endOffset ? found : OffsetAndTimestamp.NotFound;
        }
    }

    /// <summary>
    /// Finds the first record, including transaction control records, with the highest timestamp.
    /// </summary>
    internal OffsetAndTimestamp FindMaxTimestamp(TopicPartition topicPartition, IsolationLevel isolationLevel)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
                (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
            {
                return OffsetAndTimestamp.NotFound;
            }

            PartitionState partition = topic.Partitions[topicPartition.Partition];
            OffsetAndTimestamp found = OffsetAndTimestamp.NotFound;
            foreach (InMemoryRecord record in partition.Records)
            {
                if (found.Offset < 0 || record.TimestampMs > found.Timestamp)
                {
                    found = new OffsetAndTimestamp(record.Offset, record.TimestampMs);
                }
            }

            foreach (OffsetAndTimestamp control in partition.ControlRecords)
            {
                if (found.Offset < 0 ||
                    control.Timestamp > found.Timestamp ||
                    (control.Timestamp == found.Timestamp && control.Offset < found.Offset))
                {
                    found = control;
                }
            }

            // A broker searches the whole log and then applies the isolation level. It does not fall
            // back to the newest record below the last stable offset.
            return found.Offset < GetWatermarks(topicPartition, isolationLevel).High
                ? found
                : OffsetAndTimestamp.NotFound;
        }
    }

    internal readonly record struct OffsetAndTimestamp(long Offset, long Timestamp)
    {
        internal static OffsetAndTimestamp NotFound => new(-1, -1);
    }
}
