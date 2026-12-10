using Dekaf.Metadata;
using Dekaf.Protocol;

namespace Dekaf.Admin;

public sealed partial class AdminClient : IConsumerGroupLagAdminClient
{
    public ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagAsync(
        IReadOnlyDictionary<string, ListConsumerGroupOffsetsSpec> groupSpecs,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupSpecs);
        cancellationToken.ThrowIfCancellationRequested();
        var requests = new Dictionary<string, IReadOnlyList<TopicPartition>?>(groupSpecs.Count, StringComparer.Ordinal);
        foreach ((string? groupId, ListConsumerGroupOffsetsSpec? spec) in groupSpecs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            ArgumentNullException.ThrowIfNull(spec);
            requests.Add(groupId, ValidateDistinctPartitions(spec.TopicPartitions, nameof(groupSpecs)));
        }

        ListConsumerGroupLagOptions opts = options ?? new ListConsumerGroupLagOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (requests.Count == 0)
        {
            return new(new Dictionary<string, ConsumerGroupLagResult>(StringComparer.Ordinal));
        }

        return ExecuteWithTimeoutAsync(
            token => ListConsumerGroupLagCoreAsync(requests, opts, token, cancellationToken),
            opts.TimeoutMs,
            nameof(ListConsumerGroupLagAsync),
            cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagCoreAsync(
        Dictionary<string, IReadOnlyList<TopicPartition>?> requests,
        ListConsumerGroupLagOptions options,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> committed = await ListConsumerGroupOffsetDetailsCoreAsync(
            requests, options.RequireStable, cancellationToken, callerToken).ConfigureAwait(false);

        // Every group's partitions share one end-offset lookup, which ListOffsets batches by leader.
        var partitions = new HashSet<TopicPartition>();
        var topics = new HashSet<string>(StringComparer.Ordinal);
        foreach (ConsumerGroupOffsetsResult group in committed.Values)
        {
            if (group.ErrorCode != ErrorCode.None)
            {
                continue;
            }

            foreach ((TopicPartition partition, ConsumerGroupOffsetResult offset) in group.Offsets)
            {
                if (offset.ErrorCode == ErrorCode.None && partitions.Add(partition))
                {
                    topics.Add(partition.Topic);
                }
            }
        }

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>? endOffsets = null;
        Dictionary<TopicPartition, ErrorCode>? partitionErrors = null;
        if (partitions.Count != 0)
        {
            using IDisposable? interest = _metadataManager.SharedTopics?.Retain(topics);
            try
            {
                await _metadataManager.RefreshTopicMetadataAsync(topics, allowAutoTopicCreation: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (cancellationToken.IsCancellationRequested &&
                Retry.RetryHelper.IsRetriableRequestFailure(exception))
            {
                throw CancellationWithCause(exception, cancellationToken);
            }

            // A group keeps offsets for a deleted topic or partition until they expire. Report those
            // partitions individually instead of letting one stale offset fail the whole lookup.
            ClusterMetadata metadata = _metadataManager.Metadata;
            var specs = new List<TopicPartitionOffsetSpec>(partitions.Count);
            foreach (TopicPartition partition in partitions)
            {
                ErrorCode error = GetLagPartitionError(metadata, partition);
                if (error == ErrorCode.None)
                {
                    specs.Add(new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest });
                }
                else
                {
                    partitionErrors ??= [];
                    partitionErrors.Add(partition, error);
                }
            }

            if (specs.Count != 0)
            {
                // A partition the caller cannot read (TopicAuthorizationFailed, for example) is reported on
                // that partition so it does not hide the lag of every other partition and group.
                (endOffsets, Dictionary<TopicPartition, ErrorCode>? endOffsetErrors) = await ListOffsetsCoreAsync(
                    specs,
                    new ListOffsetsOptions { IsolationLevel = options.IsolationLevel, TimeoutMs = options.TimeoutMs },
                    reportPartitionErrors: true,
                    cancellationToken).ConfigureAwait(false);
                if (endOffsetErrors is not null)
                {
                    partitionErrors ??= [];
                    foreach ((TopicPartition partition, ErrorCode error) in endOffsetErrors)
                    {
                        partitionErrors[partition] = error;
                    }
                }
            }
        }

        callerToken.ThrowIfCancellationRequested();
        var results = new Dictionary<string, ConsumerGroupLagResult>(committed.Count, StringComparer.Ordinal);
        foreach ((string groupId, ConsumerGroupOffsetsResult group) in committed)
        {
            results.Add(groupId, ConsumerGroupLagResult.Create(group, endOffsets, partitionErrors));
        }

        return results;
    }

    private static ErrorCode GetLagPartitionError(ClusterMetadata metadata, TopicPartition partition)
    {
        TopicInfo? topic = metadata.GetTopic(partition.Topic);
        if (topic is null)
        {
            return ErrorCode.UnknownTopicOrPartition;
        }

        // A leaderless partition is transient: ListOffsets retries it until the deadline.
        if (topic.ErrorCode is not (ErrorCode.None or ErrorCode.LeaderNotAvailable))
        {
            return topic.ErrorCode;
        }

        return metadata.GetPartitionInfo(partition.Topic, partition.Partition) is null
            ? ErrorCode.UnknownTopicOrPartition
            : ErrorCode.None;
    }
}
