using Dekaf.Protocol.Messages;

namespace Dekaf.Admin;

public sealed partial class AdminClient
{
    /// <inheritdoc />
    public async ValueTask CreatePartitionsAsync(
        IReadOnlyDictionary<string, NewPartitions> newPartitions,
        CreatePartitionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newPartitions);
        cancellationToken.ThrowIfCancellationRequested();
        int timeoutMs = options?.TimeoutMs ?? 30000;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        // Snapshot caller-owned collections before any await so retries preserve replica order.
        List<CreatePartitionsTopic> topics = BuildPartitionExpansionTopics(newPartitions);

        await CreatePartitionsCoreAsync(topics, timeoutMs, options?.ValidateOnly ?? false, cancellationToken).ConfigureAwait(false);
    }

    internal static Dictionary<string, NewPartitions> BuildPartitionCountTopics(IReadOnlyDictionary<string, int> newPartitionCounts)
    {
        var topics = new Dictionary<string, NewPartitions>(newPartitionCounts.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, int> pair in newPartitionCounts)
        {
            topics.Add(pair.Key, new()
            {
                TotalCount = pair.Value
            });
        }

        return topics;
    }

    internal static List<CreatePartitionsTopic> BuildPartitionExpansionTopics(IReadOnlyDictionary<string, NewPartitions> newPartitions)
    {
        var topics = new List<CreatePartitionsTopic>(newPartitions.Count);
        foreach (KeyValuePair<string, NewPartitions> pair in newPartitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pair.Key);
            ArgumentNullException.ThrowIfNull(pair.Value);
            ArgumentOutOfRangeException.ThrowIfLessThan(pair.Value.TotalCount, 1);
            topics.Add(new CreatePartitionsTopic
            {
                Name = pair.Key,
                Count = pair.Value.TotalCount,
                Assignments = CopyPartitionAssignments(pair.Value, nameof(newPartitions))
            });
        }

        return topics;
    }

    private static CreatePartitionsAssignment[]? CopyPartitionAssignments(NewPartitions partitions, string parameterName)
    {
        IReadOnlyList<IReadOnlyList<int>>? assignments = partitions.ReplicaAssignments;
        if (assignments is null)
        {
            return null;
        }

        if (assignments.Count == 0 || assignments.Count >= partitions.TotalCount)
        {
            throw new ArgumentException("Assignments must describe only the additional partitions of an existing topic.", parameterName);
        }

        var result = new CreatePartitionsAssignment[assignments.Count];
        int replicationFactor = 0;
        for (int index = 0; index < assignments.Count; index++)
        {
            IReadOnlyList<int> replicas = assignments[index];
            if (replicas is null || replicas.Count == 0 || (index > 0 && replicas.Count != replicationFactor))
            {
                throw new ArgumentException("Each assignment must contain the same nonzero number of replicas.", parameterName);
            }

            replicationFactor = replicas.Count;
            int[] brokerIds = new int[replicas.Count];
            var seen = new HashSet<int>();
            for (int replica = 0; replica < replicas.Count; replica++)
            {
                int brokerId = replicas[replica];
                if (brokerId < 0 || !seen.Add(brokerId))
                {
                    throw new ArgumentException("Replica broker IDs must be nonnegative and unique within a partition.", parameterName);
                }

                brokerIds[replica] = brokerId;
            }

            result[index] = new CreatePartitionsAssignment { BrokerIds = brokerIds };
        }

        return result;
    }

    private static CreatePartitionsTopic GetRequestedPartitionExpansion(IReadOnlyList<CreatePartitionsTopic> topics, string name)
    {
        // Only used while resolving an ambiguous admin mutation, never on a message path.
        for (int index = 0; index < topics.Count; index++)
        {
            if (topics[index].Name == name)
            {
                return topics[index];
            }
        }

        throw new InvalidOperationException($"Unexpected CreatePartitions response topic '{name}'.");
    }
}
