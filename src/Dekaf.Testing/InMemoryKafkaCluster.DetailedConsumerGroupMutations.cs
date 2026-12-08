using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    internal ErrorCode AlterConsumerGroupOffsetDetailed(string groupId, TopicPartitionOffset offset)
    {
        lock (_gate)
        {
            if (_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) && members.Count != 0)
            {
                return ErrorCode.UnknownMemberId;
            }

            var partition = new TopicPartition(offset.Topic, offset.Partition);
            ErrorCode error = GetTopicPartitionErrorUnderLock(partition);
            if (error != ErrorCode.None)
            {
                return ConsumerOffsetError(error);
            }

            GetOrCreateConsumerGroupOffsetsUnderLock(groupId)[partition] = offset;
            return ErrorCode.None;
        }
    }

    internal ErrorCode DeleteConsumerGroupOffsetDetailed(string groupId, TopicPartition partition)
    {
        return ConsumerOffsetError(DeleteStreamsGroupOffsets(groupId, [partition])[partition]);
    }

    /// <summary>
    /// Deletes the offsets of every valid partition and returns the error that a broker lists first.
    /// </summary>
    /// <param name="groupId">The consumer group ID.</param>
    /// <param name="partitions">The partitions to delete offsets for.</param>
    /// <param name="failedPartition">The rejected partition, or <see langword="null"/> when the group is missing.</param>
    internal ErrorCode DeleteConsumerGroupOffsets(
        string groupId,
        IReadOnlyList<TopicPartition> partitions,
        out TopicPartition? failedPartition)
    {
        failedPartition = null;
        lock (_gate)
        {
            if (!_consumerGroupOffsets.ContainsKey(groupId) && !_consumerGroupGenerations.ContainsKey(groupId))
            {
                return ErrorCode.GroupIdNotFound;
            }

            ErrorCode firstError = ErrorCode.None;
            IReadOnlyDictionary<TopicPartition, ErrorCode> results = DeleteStreamsGroupOffsets(groupId, partitions);
            foreach (TopicPartition partition in partitions)
            {
                ErrorCode error = ConsumerOffsetError(results[partition]);

                // A broker lists unknown partitions before the partitions that the group coordinator rejects.
                if (error == ErrorCode.UnknownTopicOrPartition)
                {
                    failedPartition = partition;
                    return error;
                }

                if (error != ErrorCode.None && firstError == ErrorCode.None)
                {
                    failedPartition = partition;
                    firstError = error;
                }
            }

            return firstError;
        }
    }

    // The simulator's consumer-group APIs accept topic names. OffsetDelete has no topic-ID version.
    private static ErrorCode ConsumerOffsetError(ErrorCode error)
    {
        return error == ErrorCode.UnknownTopicId ? ErrorCode.UnknownTopicOrPartition : error;
    }
}
