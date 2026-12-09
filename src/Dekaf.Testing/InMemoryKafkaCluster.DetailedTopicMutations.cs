using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private const int MaxTopicNameLength = 249;

    /// <param name="topic">The topic to create.</param>
    /// <param name="validateOnly">Whether to validate without creating the topic.</param>
    /// <param name="createdByRequest">
    /// The topics that the same request already created. Kafka compares a new name only with topics that
    /// existed before the request, so these never collide. A created topic is added to the set.
    /// </param>
    internal ErrorCode CreateTopicDetailed(CreateTopicData topic, bool validateOnly, HashSet<string> createdByRequest)
    {
        lock (_gate)
        {
            if (_topics.ContainsKey(topic.Name))
            {
                return ErrorCode.TopicAlreadyExists;
            }

            if (!IsValidTopicName(topic.Name) || CollidesWithExistingTopicUnderLock(topic.Name, createdByRequest))
            {
                return ErrorCode.InvalidTopicException;
            }

            int partitions = topic.NumPartitions == -1 ? _options.DefaultPartitionCount : topic.NumPartitions;
            if (topic.Assignments is { Count: > 0 } assignments)
            {
                if (topic.NumPartitions != -1 || topic.ReplicationFactor != -1)
                {
                    return ErrorCode.InvalidRequest;
                }

                partitions = assignments.Count;
                foreach (CreateTopicAssignment assignment in assignments)
                {
                    if ((uint)assignment.PartitionIndex >= (uint)partitions ||
                        assignment.BrokerIds.Count != 1 || assignment.BrokerIds[0] != 0)
                    {
                        return ErrorCode.InvalidReplicaAssignment;
                    }
                }
            }
            else if (topic.ReplicationFactor is < -1 or 0)
            {
                // Kafka checks the replication factor before the partition count.
                return ErrorCode.InvalidReplicationFactor;
            }
            else if (topic.NumPartitions is < -1 or 0)
            {
                return ErrorCode.InvalidPartitions;
            }
            else if (topic.ReplicationFactor > 1)
            {
                return ErrorCode.InvalidReplicationFactor;
            }

            if (!validateOnly)
            {
                var configs = topic.Configs?.ToDictionary(static config => config.Name, static config => config.Value!);
                EnsureTopic(topic.Name, partitions, configs);
                createdByRequest.Add(topic.Name);
            }

            return ErrorCode.None;
        }
    }

    // Kafka treats '.' and '_' as the same character here, because metric names replace '.' with '_'.
    private bool CollidesWithExistingTopicUnderLock(string name, HashSet<string> createdByRequest)
    {
        string normalizedName = name.Replace('.', '_');
        foreach (string existing in _topics.Keys)
        {
            if (existing.Length == name.Length &&
                existing.Replace('.', '_') == normalizedName &&
                !createdByRequest.Contains(existing))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidTopicName(string name)
    {
        if (name is "" or "." or ".." || name.Length > MaxTopicNameLength)
        {
            return false;
        }

        foreach (char c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    internal ErrorCode AlterPartitionReassignmentDetailed(TopicPartition partition, int[]? replicas)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(partition.Topic, out TopicState? topic) || (uint)partition.Partition >= (uint)topic.Partitions.Count)
            {
                return ErrorCode.UnknownTopicOrPartition;
            }
            // The in-memory cluster has one broker and no asynchronous replica movement.
            if (replicas is null)
            {
                return ErrorCode.NoReassignmentInProgress;
            }

            return replicas.Length == 1 && replicas[0] == 0 ? ErrorCode.None : ErrorCode.InvalidReplicaAssignment;
        }
    }
}
