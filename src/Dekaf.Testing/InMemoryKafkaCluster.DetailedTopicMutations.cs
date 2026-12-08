using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private const int MaxTopicNameLength = 249;

    internal ErrorCode CreateTopicDetailed(CreateTopicData topic, bool validateOnly)
    {
        lock (_gate)
        {
            if (_topics.ContainsKey(topic.Name))
            {
                return ErrorCode.TopicAlreadyExists;
            }

            if (!IsValidTopicName(topic.Name))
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
            else if (topic.ReplicationFactor > 1)
            {
                return ErrorCode.InvalidReplicationFactor;
            }

            if (!validateOnly)
            {
                var configs = topic.Configs?.ToDictionary(static config => config.Name, static config => config.Value!);
                EnsureTopic(topic.Name, partitions, configs);
            }

            return ErrorCode.None;
        }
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
