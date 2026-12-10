using Dekaf.Admin;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : IConsumerGroupLagAdminClient
{
    public async ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagAsync(
        IReadOnlyDictionary<string, ListConsumerGroupOffsetsSpec> groupSpecs,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupSpecs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateGroupOffsetQueries(groupSpecs, static spec => spec.TopicPartitions);
        ListConsumerGroupLagOptions opts = options ?? new ListConsumerGroupLagOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (groupSpecs.Count == 0)
        {
            return new Dictionary<string, ConsumerGroupLagResult>(StringComparer.Ordinal);
        }

        return await ExecuteWithTimeoutAsync(async token =>
        {
            IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> committed = await ListConsumerGroupOffsetsAsync(
                groupSpecs,
                new ListConsumerGroupOffsetsOptions { RequireStable = opts.RequireStable, TimeoutMs = opts.TimeoutMs },
                token).ConfigureAwait(false);

            var partitions = new HashSet<TopicPartition>();
            foreach (ConsumerGroupOffsetsResult group in committed.Values)
            {
                if (group.ErrorCode != ErrorCode.None)
                {
                    continue;
                }

                foreach ((TopicPartition partition, ConsumerGroupOffsetResult offset) in group.Offsets)
                {
                    if (offset.ErrorCode == ErrorCode.None)
                    {
                        partitions.Add(partition);
                    }
                }
            }

            // Offsets for a deleted topic or partition are reported per partition, as the broker client does.
            Dictionary<TopicPartition, ErrorCode>? partitionErrors = null;
            var live = new List<TopicPartition>(partitions.Count);
            foreach (TopicPartition partition in partitions)
            {
                ErrorCode error = _cluster.GetTopicPartitionError(partition);
                if (error == ErrorCode.None)
                {
                    live.Add(partition);
                }
                else
                {
                    partitionErrors ??= [];
                    partitionErrors.Add(partition, ToLagPartitionError(error));
                }
            }

            foreach (TopicPartition partition in live)
            {
                await ApplyAdminFaultAsync(token, partition.Topic, partition.Partition).ConfigureAwait(false);
            }

            // A topic deleted while an end-offset lookup is paused is also reported on its partitions only.
            Dictionary<TopicPartition, ListOffsetsResultInfo>? endOffsets = live.Count == 0 ? null : new(live.Count);
            foreach (TopicPartition partition in live)
            {
                ErrorCode error = _cluster.FindLatestOffset(partition, opts.IsolationLevel, out InMemoryKafkaCluster.OffsetAndTimestamp found);
                if (error != ErrorCode.None)
                {
                    partitionErrors ??= [];
                    partitionErrors.Add(partition, ToLagPartitionError(error));
                    continue;
                }

                endOffsets!.Add(partition, new ListOffsetsResultInfo
                {
                    Offset = found.Offset,
                    Timestamp = found.Timestamp,
                    LeaderEpoch = found.Offset >= 0 ? 0 : null
                });
            }

            var results = new Dictionary<string, ConsumerGroupLagResult>(committed.Count, StringComparer.Ordinal);
            foreach ((string groupId, ConsumerGroupOffsetsResult group) in committed)
            {
                results.Add(groupId, ConsumerGroupLagResult.Create(group, endOffsets, partitionErrors));
            }

            token.ThrowIfCancellationRequested();
            return (IReadOnlyDictionary<string, ConsumerGroupLagResult>)results;
        }, opts.TimeoutMs, nameof(ListConsumerGroupLagAsync), cancellationToken).ConfigureAwait(false);
    }

    private static ErrorCode ToLagPartitionError(ErrorCode error)
    {
        return error == ErrorCode.UnknownTopicId ? ErrorCode.UnknownTopicOrPartition : error;
    }
}
