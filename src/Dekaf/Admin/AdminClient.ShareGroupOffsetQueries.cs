using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;

namespace Dekaf.Admin;

public sealed partial class AdminClient : IShareGroupOffsetQueryAdminClient
{
    public ValueTask<IReadOnlyDictionary<string, ShareGroupOffsetsResult>> ListShareGroupOffsetsAsync(
        IReadOnlyDictionary<string, ListShareGroupOffsetsSpec> groupSpecs,
        ListShareGroupOffsetsOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupSpecs);
        cancellationToken.ThrowIfCancellationRequested();
        var requests = new Dictionary<string, IReadOnlyList<TopicPartition>?>(groupSpecs.Count, StringComparer.Ordinal);
        foreach ((string? groupId, ListShareGroupOffsetsSpec? spec) in groupSpecs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            ArgumentNullException.ThrowIfNull(spec);
            requests.Add(groupId, ValidateDistinctPartitions(spec.TopicPartitions, nameof(groupSpecs)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        ListShareGroupOffsetsOptions opts = options ?? new ListShareGroupOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (requests.Count == 0)
        {
            return new(new Dictionary<string, ShareGroupOffsetsResult>(StringComparer.Ordinal));
        }

        ThrowIfShareOffsetQueryDeadlineExpired(opts.TimeoutMs);
        return ExecuteWithTimeoutAsync(token => ListShareGroupOffsetsCoreAsync(requests, token, cancellationToken),
            opts.TimeoutMs, nameof(ListShareGroupOffsetsAsync), cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, ShareGroupOffsetsResult>> ListShareGroupOffsetsCoreAsync(
        Dictionary<string, IReadOnlyList<TopicPartition>?> requests, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        var results = new Dictionary<string, ShareGroupOffsetsResult>(requests.Count, StringComparer.Ordinal);
        var requestGroups = new Dictionary<string, DescribeShareGroupOffsetsRequestGroup>(requests.Count, StringComparer.Ordinal);
        foreach ((string? groupId, IReadOnlyList<TopicPartition>? partitions) in requests)
        {
            if (partitions is { Count: 0 })
            {
                results.Add(groupId, ShareGroupOffsetsError(groupId, ErrorCode.None));
                continue;
            }

            IReadOnlyList<DescribeShareGroupOffsetsRequestTopic>? topics = null;
            if (partitions is not null)
            {
                var byTopic = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach (TopicPartition partition in partitions)
                {
                    if (!byTopic.TryGetValue(partition.Topic, out List<int>? indexes))
                    {
                        byTopic.Add(partition.Topic, indexes = []);
                    }

                    indexes.Add(partition.Partition);
                }

                var topicList = new List<DescribeShareGroupOffsetsRequestTopic>(byTopic.Count);
                foreach ((string? topic, List<int>? indexes) in byTopic)
                {
                    topicList.Add(new()
                    {
                        TopicName = topic,
                        Partitions = indexes
                    });
                }

                topics = topicList;
            }

            requestGroups.Add(groupId, new()
            {
                GroupId = groupId,
                Topics = topics
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (requestGroups.Count == 0)
        {
            return results;
        }

        await InitializeUntilDeadlineAsync(nameof(ListShareGroupOffsetsAsync), cancellationToken).ConfigureAwait(false);
        var retries = new BatchRetryTracker<string, ShareGroupOffsetsResult>(
            results, CreateRetryDeadline(nameof(ListShareGroupOffsetsAsync), Timeout.Infinite));
        try
        {
            await WithRetryAsync(async attemptToken =>
            {
                var byCoordinator = new Dictionary<int, List<DescribeShareGroupOffsetsRequestGroup>>();
                foreach ((string? groupId, DescribeShareGroupOffsetsRequestGroup? request) in requestGroups)
                {
                    if (results.ContainsKey(groupId))
                    {
                        continue;
                    }

                    try
                    {
                        int coordinator = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
                        if (!byCoordinator.TryGetValue(coordinator, out List<DescribeShareGroupOffsetsRequestGroup>? groups))
                        {
                            byCoordinator.Add(coordinator, groups = []);
                        }

                        groups.Add(request);
                    }
                    catch (Exception exception) when (IsShareOffsetQueryFailure(exception, attemptToken))
                    {
                        CaptureFailure(groupId, exception);
                    }
                }

                foreach ((int coordinator, List<DescribeShareGroupOffsetsRequestGroup>? groups) in byCoordinator)
                {
                    try
                    {
                        using KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(coordinator, attemptToken).ConfigureAwait(false);
                        // Both supported versions batch groups and allow null selection. Version 0 omits lag.
                        short version = _metadataManager.GetNegotiatedApiVersion(lease.Connection, ApiKey.DescribeShareGroupOffsets,
                            DescribeShareGroupOffsetsRequest.LowestSupportedVersion, DescribeShareGroupOffsetsRequest.HighestSupportedVersion);
                        DescribeShareGroupOffsetsResponse response = await lease.Connection.SendAsync<DescribeShareGroupOffsetsRequest, DescribeShareGroupOffsetsResponse>(
                            new()
                            {
                                Groups = groups
                            }, version, attemptToken).ConfigureAwait(false);
                        attemptToken.ThrowIfCancellationRequested();
                        var responseGroups = new Dictionary<string, DescribeShareGroupOffsetsResponseGroup?>(StringComparer.Ordinal);
                        foreach (DescribeShareGroupOffsetsResponseGroup group in response.Groups)
                        {
                            if (!responseGroups.TryAdd(group.GroupId, group))
                            {
                                responseGroups[group.GroupId] = null;
                            }
                        }

                        foreach (DescribeShareGroupOffsetsRequestGroup request in groups)
                        {
                            if (!responseGroups.TryGetValue(request.GroupId, out DescribeShareGroupOffsetsResponseGroup? found) || found is null)
                            {
                                results[request.GroupId] = ShareGroupOffsetsError(request.GroupId, ErrorCode.UnknownServerError,
                                    "The broker returned missing or duplicate group outcomes.");
                                continue;
                            }

                            if (found.ErrorCode.IsRetriable())
                            {
                                retries.Fail(
                                    request.GroupId,
                                    new GroupException(found.ErrorCode, found.ErrorMessage ?? "Share-group offset query failed.") { GroupId = found.GroupId },
                                    ShareGroupOffsetsError(request.GroupId, found.ErrorCode, found.ErrorMessage));
                            }
                            else
                            {
                                results[request.GroupId] = MapShareGroupOffsets(found, requests[request.GroupId], version);
                            }
                        }
                    }
                    catch (Exception exception) when (IsShareOffsetQueryFailure(exception, attemptToken))
                    {
                        foreach (DescribeShareGroupOffsetsRequestGroup request in groups)
                        {
                            if (!results.ContainsKey(request.GroupId))
                            {
                                CaptureFailure(request.GroupId, exception);
                            }
                        }
                    }
                }

                retries.ThrowIfRetryNeeded();

                void CaptureFailure(string groupId, Exception exception)
                {
                    ShareGroupOffsetsResult error = ShareGroupOffsetsError(groupId, ShareOffsetQueryErrorCode(exception), exception.Message);
                    if (RetryHelper.IsRetriableRequestFailure(exception))
                    {
                        retries.Fail(groupId, exception, error);
                    }
                    else
                    {
                        results[groupId] = error;
                    }
                }
            }, cancellationToken, Timeout.Infinite, nameof(ListShareGroupOffsetsAsync), retries.IsCounted).ConfigureAwait(false);
        }
        catch (Exception exception) when (retries.CanCompleteAtDeadline(exception, requests.Keys, cancellationToken, callerToken))
        {
            retries.CompleteWithLastFailures();
            return OrderGroupResults(requests.Keys, results);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested &&
            (exception is KafkaException || RetryHelper.IsRetriableRequestFailure(exception)))
        {
            throw CancellationWithCause(exception, cancellationToken);
        }
        catch (Exception exception) when (IsShareOffsetQueryFailure(exception, cancellationToken))
        {
            retries.CompleteWithLastFailures();
            foreach (string groupId in requests.Keys)
            {
                results.TryAdd(groupId, ShareGroupOffsetsError(groupId, ShareOffsetQueryErrorCode(exception), exception.Message));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ordered = new Dictionary<string, ShareGroupOffsetsResult>(requests.Count, StringComparer.Ordinal);
        foreach (string groupId in requests.Keys)
        {
            ordered.Add(groupId, results[groupId]);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ordered;
    }

    private static bool IsShareOffsetQueryFailure(Exception exception, CancellationToken token)
    {
        return !token.IsCancellationRequested && (exception is KafkaException || RetryHelper.IsRetriableRequestFailure(exception));
    }

    private static ErrorCode ShareOffsetQueryErrorCode(Exception exception)
    {
        return exception is BrokerVersionException ? ErrorCode.UnsupportedVersion : GetRetryErrorCode(exception);
    }

    internal static void ThrowIfShareOffsetQueryDeadlineExpired(int timeoutMs)
    {
        if (timeoutMs == 0)
        {
            throw new KafkaTimeoutException(TimeoutKind.Api, TimeSpan.Zero, TimeSpan.Zero,
                "ListShareGroupOffsetsAsync timed out before querying offsets.");
        }
    }

    internal static ShareGroupOffsetsResult ShareGroupOffsetsError(string groupId, ErrorCode errorCode, string? message = null)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = errorCode,
            ErrorMessage = message,
            Offsets = new Dictionary<TopicPartition, ShareGroupOffsetDescription>()
        };
    }

    private static ShareGroupOffsetsResult MapShareGroupOffsets(DescribeShareGroupOffsetsResponseGroup group,
        IReadOnlyList<TopicPartition>? selected, short version)
    {
        if (group.ErrorCode != ErrorCode.None)
        {
            return ShareGroupOffsetsError(group.GroupId, group.ErrorCode, group.ErrorMessage);
        }

        var offsets = new Dictionary<TopicPartition, ShareGroupOffsetDescription>();
        HashSet<TopicPartition>? requested = selected is null ? null : new HashSet<TopicPartition>(selected);
        foreach (DescribeShareGroupOffsetsResponseTopic topic in group.Topics)
        {
            foreach (DescribeShareGroupOffsetsResponsePartition partition in topic.Partitions)
            {
                var key = new TopicPartition(topic.TopicName, partition.PartitionIndex);
                if (requested is not null && !requested.Contains(key))
                {
                    continue;
                }

                bool duplicate = offsets.ContainsKey(key);
                offsets[key] = new ShareGroupOffsetDescription
                {
                    TopicPartition = key,
                    StartOffset = duplicate ? -1 : partition.StartOffset,
                    LeaderEpoch = duplicate ? -1 : partition.LeaderEpoch,
                    Lag = !duplicate && version >= 1 ? partition.Lag : -1,
                    ErrorCode = duplicate ? ErrorCode.UnknownServerError : partition.ErrorCode,
                    ErrorMessage = duplicate ? "The broker returned duplicate partition outcomes." : partition.ErrorMessage
                };
            }
        }

        if (selected is not null)
        {
            foreach (TopicPartition key in selected)
            {
                if (!offsets.ContainsKey(key))
                {
                    offsets.Add(key, new ShareGroupOffsetDescription
                    {
                        TopicPartition = key,
                        StartOffset = -1,
                        LeaderEpoch = -1,
                        ErrorCode = ErrorCode.UnknownServerError,
                        ErrorMessage = "The broker omitted the requested partition."
                    });
                }
            }
        }

        return new()
        {
            GroupId = group.GroupId,
            ErrorCode = group.ErrorCode,
            ErrorMessage = group.ErrorMessage,
            Offsets = offsets
        };
    }
}
