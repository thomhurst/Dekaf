using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : IShareGroupOffsetQueryAdminClient
{
    public ValueTask<IReadOnlyDictionary<string, ShareGroupOffsetsResult>> ListShareGroupOffsetsAsync(
        IReadOnlyDictionary<string, ListShareGroupOffsetsSpec> groupSpecs,
        ListShareGroupOffsetsOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupSpecs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        (string GroupId, TopicPartition[]? Partitions)[] requests = ValidateGroupOffsetQueries(groupSpecs, static spec => spec.TopicPartitions);
        cancellationToken.ThrowIfCancellationRequested();
        ListShareGroupOffsetsOptions opts = options ?? new ListShareGroupOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (requests.Length == 0)
        {
            return new(new Dictionary<string, ShareGroupOffsetsResult>(StringComparer.Ordinal));
        }

        AdminClient.ThrowIfShareOffsetQueryDeadlineExpired(opts.TimeoutMs);
        return ExecuteWithTimeoutAsync<IReadOnlyDictionary<string, ShareGroupOffsetsResult>>(async token =>
        {
            var results = new Dictionary<string, ShareGroupOffsetsResult>(requests.Length, StringComparer.Ordinal);
            foreach ((string groupId, TopicPartition[]? selected) in requests)
            {
                if (selected is { Length: 0 })
                {
                    results.Add(groupId, AdminClient.ShareGroupOffsetsError(groupId, ErrorCode.None));
                    continue;
                }

                try
                {
                    await ApplyAdminFaultAsync(token, groupId: groupId).ConfigureAwait(false);
                    IReadOnlyDictionary<TopicPartition, long> stored = _cluster.GetShareGroupOffsets(groupId);
                    TopicPartition[] targets = selected ?? stored.Keys.ToArray();
                    var offsets = new Dictionary<TopicPartition, ShareGroupOffsetDescription>(targets.Length);
                    foreach (TopicPartition partition in targets)
                    {
                        try
                        {
                            await ApplyAdminFaultAsync(token, partition.Topic, partition.Partition, groupId).ConfigureAwait(false);
                            offsets.Add(partition, DescribeShareGroupOffset(
                                partition,
                                stored.TryGetValue(partition, out long offset) ? offset : null));
                        }
                        catch (KafkaException exception)
                        {
                            token.ThrowIfCancellationRequested();
                            offsets.Add(partition, new()
                            {
                                TopicPartition = partition,
                                ErrorCode = exception.ErrorCode ?? ErrorCode.UnknownServerError,
                                ErrorMessage = exception.Message,
                                StartOffset = -1,
                                LeaderEpoch = -1
                            });
                        }
                    }

                    results.Add(groupId, new()
                    {
                        GroupId = groupId,
                        Offsets = offsets
                    });
                }
                catch (KafkaException exception)
                {
                    token.ThrowIfCancellationRequested();
                    results.Add(groupId, AdminClient.ShareGroupOffsetsError(groupId,
                        exception.ErrorCode ?? ErrorCode.UnknownServerError, exception.Message));
                }
            }

            token.ThrowIfCancellationRequested();
            return results;
        }, opts.TimeoutMs, nameof(ListShareGroupOffsetsAsync), cancellationToken);
    }

    // As on a broker, a partition without a stored offset is not an error, even when the group, topic or
    // partition does not exist.
    private ShareGroupOffsetDescription DescribeShareGroupOffset(TopicPartition partition, long? startOffset)
    {
        return new ShareGroupOffsetDescription
        {
            TopicPartition = partition,
            StartOffset = startOffset ?? -1,
            LeaderEpoch = 0,
            Lag = startOffset is { } offset ? Math.Max(0, _cluster.GetWatermarks(partition).High - offset) : -1,
            ErrorCode = ErrorCode.None
        };
    }
}
