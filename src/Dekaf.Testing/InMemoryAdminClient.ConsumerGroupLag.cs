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
            var specs = new List<TopicPartitionOffsetSpec>(partitions.Count);
            foreach (TopicPartition partition in partitions)
            {
                ErrorCode error = _cluster.GetTopicPartitionError(partition);
                if (error == ErrorCode.None)
                {
                    specs.Add(new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest });
                }
                else
                {
                    partitionErrors ??= [];
                    partitionErrors.Add(partition, error == ErrorCode.UnknownTopicId ? ErrorCode.UnknownTopicOrPartition : error);
                }
            }

            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>? endOffsets = specs.Count == 0
                ? null
                : await ListOffsetsAsync(
                    specs,
                    new ListOffsetsOptions { IsolationLevel = opts.IsolationLevel, TimeoutMs = opts.TimeoutMs },
                    token).ConfigureAwait(false);

            var results = new Dictionary<string, ConsumerGroupLagResult>(committed.Count, StringComparer.Ordinal);
            foreach ((string groupId, ConsumerGroupOffsetsResult group) in committed)
            {
                results.Add(groupId, ConsumerGroupLagResult.Create(group, endOffsets, partitionErrors));
            }

            token.ThrowIfCancellationRequested();
            return (IReadOnlyDictionary<string, ConsumerGroupLagResult>)results;
        }, opts.TimeoutMs, nameof(ListConsumerGroupLagAsync), cancellationToken).ConfigureAwait(false);
    }
}
