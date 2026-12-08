using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;

namespace Dekaf.Admin;

public sealed partial class AdminClient
{
    public ValueTask<IReadOnlyDictionary<string, StreamsGroupOffsetsResult>> ListStreamsGroupOffsetsAsync(
        IReadOnlyDictionary<string, ListStreamsGroupOffsetsSpec> groupSpecs,
        ListStreamsGroupOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupSpecs);
        cancellationToken.ThrowIfCancellationRequested();

        var requests = new Dictionary<string, IReadOnlyList<TopicPartition>?>(groupSpecs.Count, StringComparer.Ordinal);
        foreach ((string? groupId, ListStreamsGroupOffsetsSpec? spec) in groupSpecs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            ArgumentNullException.ThrowIfNull(spec);
            requests.Add(groupId, ValidateDistinctPartitions(spec.TopicPartitions, nameof(groupSpecs)));
        }

        ListStreamsGroupOffsetsOptions opts = options ?? new ListStreamsGroupOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (requests.Count == 0)
        {
            return new ValueTask<IReadOnlyDictionary<string, StreamsGroupOffsetsResult>>(
                new Dictionary<string, StreamsGroupOffsetsResult>(StringComparer.Ordinal));
        }

        return ExecuteWithTimeoutAsync(
            token => ListStreamsGroupOffsetsCoreAsync(requests, opts.RequireStable, token, cancellationToken),
            opts.TimeoutMs,
            nameof(ListStreamsGroupOffsetsAsync),
            cancellationToken);
    }

    public ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>> AlterStreamsGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartitionOffset> offsets,
        AlterStreamsGroupOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(offsets);
        cancellationToken.ThrowIfCancellationRequested();

        TopicPartitionOffset[] offsetList = offsets.ToArray();
        var seen = new HashSet<TopicPartition>();
        foreach (TopicPartitionOffset offset in offsetList)
        {
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            ValidateTopicPartition(partition, nameof(offsets));
            ArgumentOutOfRangeException.ThrowIfNegative(offset.Offset, nameof(offsets));
            if (!seen.Add(partition))
            {
                throw new ArgumentException($"Partition '{partition.Topic}-{partition.Partition}' is duplicated.", nameof(offsets));
            }
        }

        AlterStreamsGroupOffsetsOptions opts = options ?? new AlterStreamsGroupOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (offsetList.Length == 0)
        {
            return EmptyPartitionOperationResults();
        }

        return ExecuteWithTimeoutAsync(
            token => AlterStreamsGroupOffsetsCoreAsync(groupId, offsetList, token, cancellationToken),
            opts.TimeoutMs,
            nameof(AlterStreamsGroupOffsetsAsync),
            cancellationToken);
    }

    public ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>> DeleteStreamsGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartition> partitions,
        DeleteStreamsGroupOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(partitions);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<TopicPartition> partitionList = ValidateDistinctPartitions(partitions, nameof(partitions))!;
        DeleteStreamsGroupOffsetsOptions opts = options ?? new DeleteStreamsGroupOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (partitionList.Count == 0)
        {
            return EmptyPartitionOperationResults();
        }

        return ExecuteWithTimeoutAsync(
            token => DeleteStreamsGroupOffsetsCoreAsync(groupId, partitionList, token, cancellationToken),
            opts.TimeoutMs,
            nameof(DeleteStreamsGroupOffsetsAsync),
            cancellationToken);
    }

    public ValueTask<IReadOnlyDictionary<string, DeleteStreamsGroupResult>> DeleteStreamsGroupsAsync(
        IEnumerable<string> groupIds,
        DeleteStreamsGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();

        string[] groupIdList = groupIds.ToArray();
        var uniqueGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string groupId in groupIdList)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            if (!uniqueGroupIds.Add(groupId))
            {
                throw new ArgumentException($"Streams group ID '{groupId}' is duplicated.", nameof(groupIds));
            }
        }

        DeleteStreamsGroupsOptions opts = options ?? new DeleteStreamsGroupsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (groupIdList.Length == 0)
        {
            return new ValueTask<IReadOnlyDictionary<string, DeleteStreamsGroupResult>>(
                new Dictionary<string, DeleteStreamsGroupResult>(StringComparer.Ordinal));
        }

        return ExecuteWithTimeoutAsync(
            token => DeleteStreamsGroupsCoreAsync(groupIdList, token, cancellationToken),
            opts.TimeoutMs,
            nameof(DeleteStreamsGroupsAsync),
            cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, StreamsGroupOffsetsResult>> ListStreamsGroupOffsetsCoreAsync(
        IReadOnlyDictionary<string, IReadOnlyList<TopicPartition>?> requests,
        bool requireStable,
        CancellationToken cancellationToken,
        CancellationToken callerToken,
        bool deferUnstableOffsets = false)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<string, StreamsGroupOffsetsResult>(requests.Count, StringComparer.Ordinal);
        var retries = new BatchRetryTracker<string, StreamsGroupOffsetsResult>(results, s_countedRetryDeadline);
        var retryResults = new Dictionary<string, StreamsGroupOffsetsResult>(requests.Count, StringComparer.Ordinal);
        var mappingRetryResults = new Dictionary<string, StreamsGroupOffsetsResult>(requests.Count, StringComparer.Ordinal);
        foreach ((string? groupId, IReadOnlyList<TopicPartition>? partitions) in requests)
        {
            if (partitions is { Count: 0 })
            {
                results.Add(groupId, EmptyGroupOffsetsResult(groupId));
            }
        }

        try
        {
            return await WithCountedRetryAsync<IReadOnlyDictionary<string, StreamsGroupOffsetsResult>>(async () =>
            {
                if (deferUnstableOffsets)
                {
                    // Another group's retries can last until the deadline. Read unstable offsets
                    // again with them, so that a transaction that ends meanwhile is seen.
                    foreach (string groupId in requests.Keys)
                    {
                        if (results.TryGetValue(groupId, out StreamsGroupOffsetsResult? fetched) && HasUnstableOffsets(fetched))
                        {
                            results.Remove(groupId);
                        }
                    }
                }

                var groupsByCoordinator = new Dictionary<int, List<string>>();
                foreach (string groupId in requests.Keys)
                {
                    if (results.ContainsKey(groupId))
                    {
                        continue;
                    }

                    int coordinatorId;
                    try
                    {
                        coordinatorId = await FindGroupCoordinatorAsync(groupId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Errors.GroupException exception) when (exception.ErrorCode is { } errorCode &&
                        !errorCode.IsRetriable() &&
                        !errorCode.RequiresMetadataRefresh())
                    {
                        results[groupId] = GroupOffsetsError(groupId, errorCode);
                        continue;
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        if (RetryHelper.IsCoordinatorUnavailable(exception))
                        {
                            OverlayRetriableGroupError(
                                groupId,
                                GetRetryErrorCode(exception),
                                retryResults,
                                mappingRetryResults);
                        }

                        Fail(groupId, exception);
                        continue;
                    }

                    if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? coordinatorGroups))
                    {
                        coordinatorGroups = [];
                        groupsByCoordinator[coordinatorId] = coordinatorGroups;
                    }

                    coordinatorGroups.Add(groupId);
                }

                foreach ((int coordinatorId, List<string>? coordinatorGroups) in groupsByCoordinator)
                {
                    try
                    {
                        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(
                            coordinatorId,
                            cancellationToken).ConfigureAwait(false);
                        IKafkaConnection connection = connectionLease.Connection;
                        // Fetch-all needs topic names in the response because its topics are unknown before the request.
                        short highestVersion = coordinatorGroups.Any(groupId => requests[groupId] is null)
                            ? (short)(OffsetFetchRequest.TopicIdVersion - 1)
                            : OffsetFetchRequest.HighestSupportedVersion;
                        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                            connection,
                            Protocol.ApiKey.OffsetFetch,
                            requireStable
                                ? OffsetFetchRequest.RequireStableVersion
                                : OffsetFetchRequest.LowestSupportedVersion,
                            highestVersion);

                        if (apiVersion < 8)
                        {
                            foreach (string groupId in coordinatorGroups)
                            {
                                try
                                {
                                    await ListStreamsGroupOffsetsBatchAsync(
                                        connection,
                                        [groupId],
                                        requests,
                                        requireStable,
                                        apiVersion,
                                        results,
                                        retryResults,
                                        mappingRetryResults,
                                        Fail,
                                        deferUnstableOffsets,
                                        cancellationToken).ConfigureAwait(false);
                                }
                                catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                                    !cancellationToken.IsCancellationRequested)
                                {
                                    Fail(groupId, exception);
                                }
                            }
                        }
                        else
                        {
                            await ListStreamsGroupOffsetsBatchAsync(
                                connection,
                                coordinatorGroups,
                                requests,
                                requireStable,
                                apiVersion,
                                results,
                                retryResults,
                                mappingRetryResults,
                                Fail,
                                deferUnstableOffsets,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        foreach (string groupId in coordinatorGroups)
                        {
                            if (!results.ContainsKey(groupId))
                            {
                                Fail(groupId, exception);
                            }
                        }
                    }
                }

                retries.ThrowIfRetryNeeded();
                return OrderGroupResults(requests.Keys, results);
            }, retries.IsCounted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (retries.CanCompleteAtDeadline(exception, requests.Keys, cancellationToken, callerToken) &&
            !(deferUnstableOffsets && results.Values.Any(HasUnstableOffsets)))
        {
            retries.CompleteWithLastFailures();
            return OrderGroupResults(requests.Keys, results);
        }
        catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
            !cancellationToken.IsCancellationRequested)
        {
            retries.CompleteWithLastFailures();
            ErrorCode fallbackError = GetRetryErrorCode(exception);
            foreach (string groupId in requests.Keys)
            {
                results.TryAdd(groupId, GroupOffsetsError(groupId, fallbackError));
            }

            return OrderGroupResults(requests.Keys, results);
        }

        // Offsets already read for the group are reported with the failure.
        void Fail(string groupId, Exception failure)
        {
            if (!mappingRetryResults.TryGetValue(groupId, out StreamsGroupOffsetsResult? result) &&
                !retryResults.TryGetValue(groupId, out result))
            {
                result = GroupOffsetsError(groupId, GetRetryErrorCode(failure));
            }

            retries.Fail(groupId, failure, result);
        }
    }

    private async ValueTask ListStreamsGroupOffsetsBatchAsync(
        IKafkaConnection connection,
        IReadOnlyList<string> groupIds,
        IReadOnlyDictionary<string, IReadOnlyList<TopicPartition>?> requests,
        bool requireStable,
        short apiVersion,
        Dictionary<string, StreamsGroupOffsetsResult> results,
        Dictionary<string, StreamsGroupOffsetsResult> retryResults,
        Dictionary<string, StreamsGroupOffsetsResult> mappingRetryResults,
        Action<string, Exception> fail,
        bool deferUnstableOffsets,
        CancellationToken cancellationToken)
    {
        using IDisposable? interest = apiVersion >= OffsetFetchRequest.TopicIdVersion
            ? await RefreshRoutingMetadataAsync(groupIds.SelectMany(groupId => requests[groupId] ?? []).Select(static tp => tp.Topic),
                cancellationToken).ConfigureAwait(false)
            : null;

        var topicMaps = new Dictionary<string, OffsetTopicIdRequestMap?>(groupIds.Count, StringComparer.Ordinal);
        var mappingErrorsByGroup = new Dictionary<string, Dictionary<TopicPartition, Protocol.ErrorCode>?>(
            groupIds.Count,
            StringComparer.Ordinal);
        var mappingFailuresByGroup = new Dictionary<string, KafkaException?>(groupIds.Count, StringComparer.Ordinal);
        var requestGroups = new List<OffsetFetchRequestGroup>(groupIds.Count);
        bool anyFailed = false;
        foreach (string groupId in groupIds)
        {
            IReadOnlyList<OffsetFetchRequestTopic>? topics = BuildOffsetFetchTopics(
                requests[groupId],
                apiVersion,
                nameof(ListStreamsGroupOffsetsAsync),
                out OffsetTopicIdRequestMap? topicMap,
                out Dictionary<TopicPartition, ErrorCode>? mappingErrors,
                out Errors.KafkaException? mappingFailure);
            if (mappingErrors is not null && !retryResults.ContainsKey(groupId))
            {
                mappingRetryResults[groupId] = GroupOffsetsPartitionErrors(
                    groupId,
                    requests[groupId],
                    mappingErrors,
                    Protocol.ErrorCode.UnknownServerError);
            }
            else if (mappingErrors is null)
            {
                mappingRetryResults.Remove(groupId);
            }

            anyFailed |= mappingFailure is not null;
            if (topics is { Count: 0 })
            {
                if (mappingFailure is not null)
                {
                    fail(groupId, mappingFailure);
                }

                continue;
            }

            topicMaps[groupId] = topicMap;
            mappingErrorsByGroup[groupId] = mappingErrors;
            mappingFailuresByGroup[groupId] = mappingFailure;
            requestGroups.Add(new OffsetFetchRequestGroup
            {
                GroupId = groupId,
                Topics = topics,
                MemberId = null,
                MemberEpoch = -1
            });
        }

        if (requestGroups.Count == 0)
        {
            return;
        }

        string[] sentGroupIds = requestGroups.Select(static group => group.GroupId).ToArray();

        OffsetFetchRequestGroup firstGroup = requestGroups[0];
        OffsetFetchResponse response = await connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            new OffsetFetchRequest
            {
                GroupId = firstGroup.GroupId,
                Topics = firstGroup.Topics,
                Groups = apiVersion >= 8 ? requestGroups : null,
                RequireStable = requireStable
            },
            apiVersion,
            cancellationToken).ConfigureAwait(false);

        if (apiVersion < 8)
        {
            string groupId = sentGroupIds[0];
            Exception? failure = CaptureListStreamsGroupResult(
                groupId,
                response.ErrorCode,
                response.Topics ?? [],
                requests[groupId],
                topicMaps[groupId],
                mappingErrorsByGroup[groupId],
                mappingFailuresByGroup[groupId],
                results,
                retryResults,
                deferUnstableOffsets);
            if (failure is not null)
            {
                if (mappingFailuresByGroup[groupId] is not null &&
                    retryResults.TryGetValue(groupId, out StreamsGroupOffsetsResult? retryResult))
                {
                    mappingRetryResults[groupId] = retryResult;
                }

                OverlayRetriableGroupError(
                    groupId,
                    response.ErrorCode,
                    retryResults,
                    mappingRetryResults);
                fail(groupId, failure);
            }

            return;
        }

        var requestedGroupIds = new HashSet<string>(sentGroupIds, StringComparer.Ordinal);
        var responseGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (OffsetFetchResponseGroup group in response.Groups ?? [])
        {
            if (!requestedGroupIds.Contains(group.GroupId))
            {
                continue;
            }

            responseGroupIds.Add(group.GroupId);
            Exception? failure = CaptureListStreamsGroupResult(
                group.GroupId,
                group.ErrorCode,
                group.Topics,
                requests[group.GroupId],
                topicMaps[group.GroupId],
                mappingErrorsByGroup[group.GroupId],
                mappingFailuresByGroup[group.GroupId],
                results,
                retryResults,
                deferUnstableOffsets);
            if (failure is not null)
            {
                if (mappingFailuresByGroup[group.GroupId] is not null &&
                    retryResults.TryGetValue(group.GroupId, out StreamsGroupOffsetsResult? retryResult))
                {
                    mappingRetryResults[group.GroupId] = retryResult;
                }

                OverlayRetriableGroupError(
                    group.GroupId,
                    group.ErrorCode,
                    retryResults,
                    mappingRetryResults);
                fail(group.GroupId, failure);
                anyFailed = true;
            }
        }

        foreach (string groupId in sentGroupIds)
        {
            if (!responseGroupIds.Contains(groupId))
            {
                if (!anyFailed)
                {
                    results[groupId] = GroupOffsetsError(groupId, Protocol.ErrorCode.UnknownServerError);
                }
                else
                {
                    fail(groupId, OmittedResult(groupId, "ListStreamsGroupOffsets"));
                }
            }
        }
    }

    // The response left out an entity while others must be retried, so it is asked for again.
    private static Errors.GroupException OmittedResult(string groupId, string operation)
    {
        return new(
            Protocol.ErrorCode.UnknownServerError,
            $"{operation} returned no result for a requested entity of group '{groupId}'.",
            isRetriable: true)
        {
            GroupId = groupId
        };
    }

    private static void OverlayRetriableGroupError(
        string groupId,
        Protocol.ErrorCode errorCode,
        Dictionary<string, StreamsGroupOffsetsResult> retryResults,
        Dictionary<string, StreamsGroupOffsetsResult> mappingRetryResults)
    {
        if (!errorCode.IsRetriable() && !errorCode.RequiresMetadataRefresh())
        {
            return;
        }

        if (retryResults.TryGetValue(groupId, out StreamsGroupOffsetsResult? retryResult))
        {
            retryResults[groupId] = GroupOffsetsError(groupId, errorCode, retryResult.Offsets);
        }

        if (mappingRetryResults.TryGetValue(groupId, out StreamsGroupOffsetsResult? mappingRetryResult))
        {
            mappingRetryResults[groupId] = GroupOffsetsError(groupId, errorCode, mappingRetryResult.Offsets);
        }
    }

    private Exception? CaptureListStreamsGroupResult(
        string groupId,
        Protocol.ErrorCode groupError,
        IReadOnlyList<OffsetFetchResponseTopic> responseTopics,
        IReadOnlyList<TopicPartition>? requestedPartitions,
        OffsetTopicIdRequestMap? topicMap,
        IReadOnlyDictionary<TopicPartition, Protocol.ErrorCode>? mappingErrors,
        KafkaException? mappingFailure,
        Dictionary<string, StreamsGroupOffsetsResult> results,
        Dictionary<string, StreamsGroupOffsetsResult> retryResults,
        bool deferUnstableOffsets)
    {
        if ((!deferUnstableOffsets || groupError != Protocol.ErrorCode.UnstableOffsetCommit) &&
            (groupError.IsRetriable() || groupError.RequiresMetadataRefresh()))
        {
            return new Errors.GroupException(
                groupError,
                $"ListStreamsGroupOffsets failed for group '{groupId}': {groupError}",
                isRetriable: true)
            {
                GroupId = groupId
            };
        }

        if (groupError != Protocol.ErrorCode.None)
        {
            results[groupId] = new StreamsGroupOffsetsResult
            {
                GroupId = groupId,
                ErrorCode = groupError,
                Offsets = new Dictionary<TopicPartition, StreamsGroupOffsetDescription>()
            };
            return null;
        }

        var requested = requestedPartitions?.ToHashSet();
        var offsets = new Dictionary<TopicPartition, StreamsGroupOffsetDescription>();
        if (mappingErrors is not null)
        {
            foreach ((TopicPartition topicPartition, ErrorCode errorCode) in mappingErrors)
            {
                offsets[topicPartition] = new StreamsGroupOffsetDescription
                {
                    TopicPartition = topicPartition,
                    Offset = -1,
                    LeaderEpoch = -1,
                    ErrorCode = errorCode
                };
            }
        }

        ClusterMetadataSnapshot? responseSnapshot = topicMap?.CaptureResponseSnapshot();
        Exception? retryFailure = mappingFailure;
        Protocol.ErrorCode? responseMismatchError = null;
        foreach (OffsetFetchResponseTopic topic in responseTopics)
        {
            string topicName;
            try
            {
                topicName = topicMap is null
                    ? topic.Name
                    : topicMap.MatchResponseTopic(
                        topic.TopicId,
                        responseSnapshot!,
                        nameof(ListStreamsGroupOffsetsAsync),
                        responseMismatchIsRetriable: true);
            }
            catch (KafkaException exception)
            {
                responseMismatchError ??= exception.ErrorCode ?? Protocol.ErrorCode.UnknownTopicId;
                if (exception.IsRetriable)
                {
                    retryFailure ??= exception;
                }

                continue;
            }

            foreach (OffsetFetchResponsePartition partition in topic.Partitions)
            {
                var topicPartition = new TopicPartition(topicName, partition.PartitionIndex);
                if (requested is not null && !requested.Contains(topicPartition))
                {
                    continue;
                }

                offsets[topicPartition] = new StreamsGroupOffsetDescription
                {
                    TopicPartition = topicPartition,
                    Offset = partition.CommittedOffset,
                    LeaderEpoch = partition.CommittedLeaderEpoch,
                    Metadata = partition.Metadata,
                    ErrorCode = partition.ErrorCode
                };
                // The consumer query's outer stability loop owns this condition. Keep
                // ordinary coordinator, transport and metadata retries bounded here.
                if ((!deferUnstableOffsets || partition.ErrorCode != Protocol.ErrorCode.UnstableOffsetCommit) &&
                    (partition.ErrorCode.IsRetriable() || partition.ErrorCode.RequiresMetadataRefresh()))
                {
                    retryFailure ??= new Errors.GroupException(
                        partition.ErrorCode,
                        $"ListStreamsGroupOffsets failed for {topicName}-{partition.PartitionIndex}: {partition.ErrorCode}",
                        isRetriable: true)
                    {
                        GroupId = groupId
                    };
                    continue;
                }
            }
        }

        if (requested is not null)
        {
            foreach (TopicPartition topicPartition in requested)
            {
                if (!offsets.ContainsKey(topicPartition))
                {
                    offsets[topicPartition] = new StreamsGroupOffsetDescription
                    {
                        TopicPartition = topicPartition,
                        ErrorCode = responseMismatchError ?? Protocol.ErrorCode.UnknownServerError
                    };
                }
            }
        }

        var result = new StreamsGroupOffsetsResult
        {
            GroupId = groupId,
            ErrorCode = Protocol.ErrorCode.None,
            Offsets = offsets
        };

        if (retryFailure is not null)
        {
            retryResults[groupId] = result;
            return retryFailure;
        }

        results[groupId] = result;
        return null;
    }

    private async ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>> AlterStreamsGroupOffsetsCoreAsync(
        string groupId,
        IReadOnlyList<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<TopicPartition, StreamsGroupOffsetOperationResult>(offsets.Count);
        TopicPartition[] requestedPartitions = offsets
            .Select(static offset => new TopicPartition(offset.Topic, offset.Partition))
            .ToArray();
        var retries = new BatchRetryTracker<TopicPartition, StreamsGroupOffsetOperationResult>(results, s_countedRetryDeadline);

        try
        {
            return await WithCountedRetryAsync<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>>(async () =>
            {
                try
                {
                    await AlterPendingOffsetsAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception))
                {
                    // Nothing was answered per partition, so every partition that was to be sent failed.
                    // One without a topic ID was not, and keeps that error.
                    foreach (TopicPartition topicPartition in requestedPartitions)
                    {
                        if (retries.IsUnanswered(topicPartition))
                        {
                            Fail(topicPartition, exception);
                        }
                    }
                }

                retries.ThrowIfRetryNeeded();
                return OrderPartitionResults(requestedPartitions, results);
            }, retries.IsCounted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (retries.CanCompleteAtDeadline(exception, requestedPartitions, cancellationToken, callerToken))
        {
            retries.CompleteWithLastFailures();
            return OrderPartitionResults(requestedPartitions, results);
        }
        catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
            !cancellationToken.IsCancellationRequested)
        {
            retries.CompleteWithLastFailures();
            return CompletePartitionResults(requestedPartitions, results, GetRetryErrorCode(exception));
        }

        void Fail(TopicPartition topicPartition, Exception failure)
        {
            retries.Fail(topicPartition, failure, PartitionResult(topicPartition, GetRetryErrorCode(failure)));
        }

        async ValueTask AlterPendingOffsetsAsync()
        {
            int coordinatorId;
            try
            {
                coordinatorId = await FindGroupCoordinatorAsync(groupId, cancellationToken).ConfigureAwait(false);
            }
            catch (Errors.GroupException exception) when (exception.ErrorCode is { } errorCode &&
                !errorCode.IsRetriable() &&
                !errorCode.RequiresMetadataRefresh())
            {
                CompletePartitionResults(requestedPartitions, results, errorCode);
                return;
            }

            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.OffsetCommit,
                OffsetCommitRequest.LowestSupportedVersion,
                OffsetCommitRequest.HighestSupportedVersion);

            TopicPartitionOffset[] pendingOffsets = offsets
                .Where(offset => !results.ContainsKey(new TopicPartition(offset.Topic, offset.Partition)))
                .ToArray();
            using IDisposable? interest = apiVersion >= OffsetCommitRequest.TopicIdVersion
                ? await RefreshRoutingMetadataAsync(pendingOffsets.Select(static offset => offset.Topic), cancellationToken).ConfigureAwait(false)
                : null;

            IReadOnlyList<OffsetCommitRequestTopic> topics = BuildOffsetCommitTopics(
                pendingOffsets,
                apiVersion,
                nameof(AlterStreamsGroupOffsetsAsync),
                out OffsetTopicIdRequestMap? topicMap,
                out Dictionary<TopicPartition, ErrorCode>? mappingErrors,
                out Errors.KafkaException? mappingFailure);
            if (mappingErrors is not null)
            {
                foreach (TopicPartition topicPartition in mappingErrors.Keys)
                {
                    Fail(topicPartition, mappingFailure!);
                }
            }

            if (topics.Count == 0)
            {
                return;
            }

            retries.Sending(requestedPartitions.Where(partition =>
                !results.ContainsKey(partition) && mappingErrors?.ContainsKey(partition) != true));
            OffsetCommitResponse response = await connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                new OffsetCommitRequest
                {
                    GroupId = groupId,
                    GenerationIdOrMemberEpoch = -1,
                    MemberId = string.Empty,
                    Topics = topics
                },
                apiVersion,
                cancellationToken).ConfigureAwait(false);

            var pending = new HashSet<TopicPartition>();
            foreach (TopicPartitionOffset offset in pendingOffsets)
            {
                var partition = new TopicPartition(offset.Topic, offset.Partition);
                if (!results.ContainsKey(partition) && mappingErrors?.ContainsKey(partition) != true)
                {
                    pending.Add(partition);
                }
            }

            ClusterMetadataSnapshot? responseSnapshot = topicMap?.CaptureResponseSnapshot();
            bool anyFailed = mappingFailure is not null;
            Protocol.ErrorCode? responseMismatchError = null;
            foreach (OffsetCommitResponseTopic topic in response.Topics)
            {
                string topicName;
                try
                {
                    topicName = topicMap is null
                        ? topic.Name
                        : topicMap.MatchResponseTopic(
                            topic.TopicId,
                            responseSnapshot!,
                            nameof(AlterStreamsGroupOffsetsAsync),
                            responseMismatchIsRetriable: false);
                }
                catch (KafkaException exception)
                {
                    responseMismatchError ??= exception.ErrorCode ?? Protocol.ErrorCode.UnknownTopicId;
                    continue;
                }

                foreach (OffsetCommitResponsePartition partition in topic.Partitions)
                {
                    var topicPartition = new TopicPartition(topicName, partition.PartitionIndex);
                    if (!pending.Remove(topicPartition))
                    {
                        continue;
                    }

                    if (partition.ErrorCode.IsRetriable() || partition.ErrorCode.RequiresMetadataRefresh())
                    {
                        anyFailed = true;
                        Fail(topicPartition, new Errors.GroupException(
                            partition.ErrorCode,
                            $"AlterStreamsGroupOffsets failed for {topicName}-{partition.PartitionIndex}: {partition.ErrorCode}",
                            isRetriable: true)
                        {
                            GroupId = groupId
                        });
                        continue;
                    }

                    results[topicPartition] = PartitionResult(topicPartition, partition.ErrorCode);
                }
            }

            foreach (TopicPartition topicPartition in pending)
            {
                StreamsGroupOffsetOperationResult omitted = PartitionResult(
                    topicPartition,
                    responseMismatchError ?? Protocol.ErrorCode.UnknownServerError);
                if (anyFailed)
                {
                    retries.Fail(topicPartition, OmittedResult(groupId, "AlterStreamsGroupOffsets"), omitted);
                }
                else
                {
                    results[topicPartition] = omitted;
                }
            }
        }
    }

    private async ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>> DeleteStreamsGroupOffsetsCoreAsync(
        string groupId,
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<TopicPartition, StreamsGroupOffsetOperationResult>(partitions.Count);
        var retries = new BatchRetryTracker<TopicPartition, StreamsGroupOffsetOperationResult>(results, s_countedRetryDeadline);
        var ambiguousPartitions = new HashSet<TopicPartition>();
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        try
        {
            return await WithCountedRetryAsync<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>>(async () =>
            {
                try
                {
                    await DeletePendingOffsetsAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception))
                {
                    // Nothing was answered per partition, so every partition without a result failed.
                    foreach (TopicPartition topicPartition in partitions)
                    {
                        if (retries.IsUnanswered(topicPartition))
                        {
                            Fail(topicPartition, exception);
                        }
                    }
                }

                retries.ThrowIfRetryNeeded();
                return OrderPartitionResults(partitions, results);
            }, retries.IsCounted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (retries.CanCompleteAtDeadline(exception, partitions, cancellationToken, callerToken))
        {
            retries.CompleteWithLastFailures();
            return OrderPartitionResults(partitions, results);
        }
        catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
            !cancellationToken.IsCancellationRequested)
        {
            retries.CompleteWithLastFailures();
            return CompletePartitionResults(partitions, results, GetRetryErrorCode(exception));
        }

        void Fail(TopicPartition topicPartition, Exception failure)
        {
            retries.Fail(topicPartition, failure, PartitionResult(topicPartition, GetRetryErrorCode(failure)));
        }

        async ValueTask DeletePendingOffsetsAsync()
        {
            TopicPartition[] pending = partitions.Where(partition => !results.ContainsKey(partition)).ToArray();
            int coordinatorId;
            try
            {
                coordinatorId = await FindGroupCoordinatorAsync(groupId, cancellationToken).ConfigureAwait(false);
            }
            catch (Errors.GroupException exception) when (exception.ErrorCode is { } errorCode &&
                !errorCode.IsRetriable() &&
                !errorCode.RequiresMetadataRefresh())
            {
                CompletePartitionResults(partitions, results, errorCode);
                return;
            }

            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.OffsetDelete,
                OffsetDeleteRequest.LowestSupportedVersion,
                OffsetDeleteRequest.HighestSupportedVersion);

            retries.Sending(pending);
            OffsetDeleteResponse response;
            try
            {
                response = await SendObservingWriteAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                    writeContext,
                    connection,
                    new OffsetDeleteRequest
                    {
                        GroupId = groupId,
                        Topics = BuildOffsetDeleteTopics(pending)
                    },
                    apiVersion,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                !cancellationToken.IsCancellationRequested)
            {
                if (writeContext.WriteStarted)
                {
                    ambiguousPartitions.UnionWith(pending);
                }

                throw;
            }

            ErrorCode groupError = response.ErrorCode;
            if (groupError.IsRetriable() || groupError.RequiresMetadataRefresh())
            {
                if (MayHaveAppliedDespiteError(groupError))
                {
                    ambiguousPartitions.UnionWith(pending);
                }

                throw new Errors.GroupException(
                    groupError,
                    $"DeleteStreamsGroupOffsets failed for group '{groupId}': {groupError}",
                    isRetriable: true)
                {
                    GroupId = groupId
                };
            }

            bool anyFailed = false;
            if (groupError != Protocol.ErrorCode.None)
            {
                foreach (TopicPartition topicPartition in pending)
                {
                    ErrorCode errorCode = groupError == Protocol.ErrorCode.GroupIdNotFound &&
                                    ambiguousPartitions.Contains(topicPartition)
                        ? Protocol.ErrorCode.None
                        : groupError;
                    results[topicPartition] = PartitionResult(topicPartition, errorCode);
                }
            }
            else
            {
                HashSet<TopicPartition> missing = pending.ToHashSet();
                foreach (OffsetDeleteResponseTopic topic in response.Topics)
                {
                    foreach (OffsetDeleteResponsePartition partition in topic.Partitions)
                    {
                        var topicPartition = new TopicPartition(topic.Name, partition.PartitionIndex);
                        if (!missing.Remove(topicPartition))
                        {
                            continue;
                        }

                        if (partition.ErrorCode.IsRetriable() || partition.ErrorCode.RequiresMetadataRefresh())
                        {
                            if (MayHaveAppliedDespiteError(partition.ErrorCode))
                            {
                                ambiguousPartitions.Add(topicPartition);
                            }

                            anyFailed = true;
                            Fail(topicPartition, new Errors.GroupException(
                                partition.ErrorCode,
                                $"DeleteStreamsGroupOffsets failed for {topic.Name}-{partition.PartitionIndex}: {partition.ErrorCode}",
                                isRetriable: true)
                            {
                                GroupId = groupId
                            });
                            continue;
                        }

                        results[topicPartition] = PartitionResult(topicPartition, partition.ErrorCode);
                    }
                }

                foreach (TopicPartition topicPartition in missing)
                {
                    if (anyFailed)
                    {
                        Fail(topicPartition, OmittedResult(groupId, "DeleteStreamsGroupOffsets"));
                    }
                    else
                    {
                        results[topicPartition] = PartitionResult(topicPartition, Protocol.ErrorCode.UnknownServerError);
                    }
                }
            }
        }
    }

    private async ValueTask<IReadOnlyDictionary<string, DeleteStreamsGroupResult>> DeleteStreamsGroupsCoreAsync(
        IReadOnlyList<string> groupIds,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<string, DeleteStreamsGroupResult>(groupIds.Count, StringComparer.Ordinal);
        var ambiguousGroups = new HashSet<string>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);
        var retries = new BatchRetryTracker<string, DeleteStreamsGroupResult>(results, s_countedRetryDeadline);

        try
        {
            return await WithCountedRetryAsync<IReadOnlyDictionary<string, DeleteStreamsGroupResult>>(async () =>
            {
                var groupsByCoordinator = new Dictionary<int, List<string>>();
                foreach (string groupId in groupIds)
                {
                    if (results.ContainsKey(groupId))
                    {
                        continue;
                    }

                    int coordinatorId;
                    try
                    {
                        coordinatorId = await FindGroupCoordinatorAsync(
                            groupId,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Errors.GroupException exception) when (exception.ErrorCode is { } errorCode &&
                        !errorCode.IsRetriable() &&
                        !errorCode.RequiresMetadataRefresh())
                    {
                        results[groupId] = DeleteGroupResult(groupId, errorCode);
                        continue;
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        retries.Fail(groupId, exception, DeleteGroupResult(groupId, GetRetryErrorCode(exception)));
                        continue;
                    }

                    if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? coordinatorGroups))
                    {
                        coordinatorGroups = [];
                        groupsByCoordinator[coordinatorId] = coordinatorGroups;
                    }

                    coordinatorGroups.Add(groupId);
                }

                foreach ((int coordinatorId, List<string>? coordinatorGroups) in groupsByCoordinator)
                {
                    // Set once the frame write starts. A failure before it sent nothing, so the
                    // batch's GROUP_ID_NOT_FOUND on a retry would not mean it was deleted.
                    writeContext.Reset();
                    try
                    {
                        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(
                            coordinatorId,
                            cancellationToken).ConfigureAwait(false);
                        IKafkaConnection connection = connectionLease.Connection;
                        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                            connection,
                            Protocol.ApiKey.DeleteGroups,
                            DeleteGroupsRequest.LowestSupportedVersion,
                            DeleteGroupsRequest.HighestSupportedVersion);

                        retries.Sending(coordinatorGroups);
                        DeleteGroupsResponse response = await SendObservingWriteAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                            writeContext,
                            connection,
                            new DeleteGroupsRequest { GroupsNames = coordinatorGroups },
                            apiVersion,
                            cancellationToken).ConfigureAwait(false);

                        var requested = new HashSet<string>(coordinatorGroups, StringComparer.Ordinal);
                        foreach (DeleteGroupsResponseResult groupResult in response.Results)
                        {
                            if (!requested.Contains(groupResult.GroupId))
                            {
                                continue;
                            }

                            ErrorCode errorCode = groupResult.ErrorCode;
                            if (errorCode.IsRetriable() || errorCode.RequiresMetadataRefresh())
                            {
                                if (MayHaveAppliedDespiteError(errorCode))
                                {
                                    ambiguousGroups.Add(groupResult.GroupId);
                                }

                                var failure = new Errors.GroupException(
                                    errorCode,
                                    FormatDeleteGroupFailure("DeleteStreamsGroups", groupResult),
                                    isRetriable: true)
                                {
                                    GroupId = groupResult.GroupId
                                };
                                retries.Fail(
                                    groupResult.GroupId,
                                    failure,
                                    DeleteGroupResult(groupResult.GroupId, errorCode, groupResult.ErrorMessage));
                                continue;
                            }

                            if (errorCode == Protocol.ErrorCode.GroupIdNotFound &&
                                ambiguousGroups.Contains(groupResult.GroupId))
                            {
                                errorCode = Protocol.ErrorCode.None;
                            }

                            results[groupResult.GroupId] = DeleteGroupResult(
                                groupResult.GroupId,
                                errorCode,
                                errorCode == Protocol.ErrorCode.None ? null : groupResult.ErrorMessage);
                        }
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        if (writeContext.WriteStarted)
                        {
                            ambiguousGroups.UnionWith(coordinatorGroups);
                        }

                        ErrorCode errorCode = GetRetryErrorCode(exception);
                        foreach (string groupId in coordinatorGroups)
                        {
                            retries.Fail(groupId, exception, DeleteGroupResult(groupId, errorCode));
                        }
                    }
                }

                if (retries.AnyFailedInAttempt)
                {
                    // A group the response left out is sent again with the others, up to its own
                    // retry limit. It may already be deleted.
                    foreach (string groupId in groupIds)
                    {
                        if (retries.IsUnanswered(groupId))
                        {
                            ambiguousGroups.Add(groupId);
                            retries.Fail(
                                groupId,
                                OmittedResult(groupId, "DeleteStreamsGroups"),
                                DeleteGroupResult(groupId, Protocol.ErrorCode.UnknownServerError));
                        }
                    }
                }

                retries.ThrowIfRetryNeeded();
                return CompleteDeleteGroupResults(groupIds, results);
            }, retries.IsCounted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (retries.CanCompleteAtDeadline(exception, groupIds, cancellationToken, callerToken) ||
            (RetryHelper.IsRetriableRequestFailure(exception) && !cancellationToken.IsCancellationRequested))
        {
            retries.CompleteWithLastFailures();
            return CompleteDeleteGroupResults(groupIds, results);
        }
    }

    private IReadOnlyList<OffsetFetchRequestTopic>? BuildOffsetFetchTopics(
        IReadOnlyList<TopicPartition>? partitions,
        short apiVersion,
        string operation,
        out OffsetTopicIdRequestMap? topicMap,
        out Dictionary<TopicPartition, Protocol.ErrorCode>? mappingErrors,
        out KafkaException? mappingFailure)
    {
        topicMap = null;
        mappingErrors = null;
        mappingFailure = null;
        if (partitions is null)
        {
            return null;
        }

        IGrouping<string, TopicPartition>[] groups = partitions.GroupBy(static partition => partition.Topic).ToArray();
        OffsetTopicIdRequestMap? requestTopicMap = apiVersion >= OffsetFetchRequest.TopicIdVersion
            ? new OffsetTopicIdRequestMap(_metadataManager.Metadata, groups.Length)
            : null;
        topicMap = requestTopicMap;
        var topics = new List<OffsetFetchRequestTopic>(groups.Length);
        foreach (IGrouping<string, TopicPartition> group in groups)
        {
            Guid topicId;
            try
            {
                topicId = requestTopicMap?.AddTopic(group.Key, operation) ?? Guid.Empty;
            }
            catch (KafkaException exception) when (exception.ErrorCode == Protocol.ErrorCode.UnknownTopicId)
            {
                mappingFailure ??= exception;
                mappingErrors ??= [];
                ErrorCode errorCode = exception.ErrorCode ?? Protocol.ErrorCode.UnknownTopicId;
                foreach (TopicPartition partition in group)
                {
                    mappingErrors[partition] = errorCode;
                }

                continue;
            }

            topics.Add(new OffsetFetchRequestTopic
            {
                Name = group.Key,
                TopicId = topicId,
                PartitionIndexes = group.Select(static partition => partition.Partition).ToArray()
            });
        }

        return topics;
    }

    private IReadOnlyList<OffsetCommitRequestTopic> BuildOffsetCommitTopics(
        IReadOnlyList<TopicPartitionOffset> offsets,
        short apiVersion,
        string operation,
        out OffsetTopicIdRequestMap? topicMap,
        out Dictionary<TopicPartition, Protocol.ErrorCode>? mappingErrors,
        out KafkaException? mappingFailure)
    {
        IGrouping<string, TopicPartitionOffset>[] groups = offsets.GroupBy(static offset => offset.Topic).ToArray();
        OffsetTopicIdRequestMap? requestTopicMap = apiVersion >= OffsetCommitRequest.TopicIdVersion
            ? new OffsetTopicIdRequestMap(_metadataManager.Metadata, groups.Length)
            : null;
        topicMap = requestTopicMap;
        mappingErrors = null;
        mappingFailure = null;
        var topics = new List<OffsetCommitRequestTopic>(groups.Length);
        foreach (IGrouping<string, TopicPartitionOffset> group in groups)
        {
            Guid topicId;
            try
            {
                topicId = requestTopicMap?.AddTopic(group.Key, operation) ?? Guid.Empty;
            }
            catch (KafkaException exception) when (exception.ErrorCode == Protocol.ErrorCode.UnknownTopicId)
            {
                mappingFailure ??= exception;
                mappingErrors ??= [];
                ErrorCode errorCode = exception.ErrorCode ?? Protocol.ErrorCode.UnknownTopicId;
                foreach (TopicPartitionOffset offset in group)
                {
                    mappingErrors[new TopicPartition(offset.Topic, offset.Partition)] = errorCode;
                }

                continue;
            }

            topics.Add(new OffsetCommitRequestTopic
            {
                Name = group.Key,
                TopicId = topicId,
                Partitions = group.Select(static offset => new OffsetCommitRequestPartition
                {
                    PartitionIndex = offset.Partition,
                    CommittedOffset = offset.Offset,
                    CommittedLeaderEpoch = offset.LeaderEpoch,
                    CommittedMetadata = offset.Metadata
                }).ToArray()
            });
        }

        return topics;
    }

    private static IReadOnlyList<OffsetDeleteRequestTopic> BuildOffsetDeleteTopics(
        IEnumerable<TopicPartition> partitions)
    {
        return partitions
        .GroupBy(static partition => partition.Topic)
        .Select(static group => new OffsetDeleteRequestTopic
        {
            Name = group.Key,
            Partitions = group.Select(static partition => new OffsetDeleteRequestPartition
            {
                PartitionIndex = partition.Partition
            }).ToArray()
        })
        .ToArray();
    }

    private static IReadOnlyList<TopicPartition>? ValidateDistinctPartitions(
        IEnumerable<TopicPartition>? partitions,
        string paramName)
    {
        if (partitions is null)
        {
            return null;
        }

        TopicPartition[] result = partitions.ToArray();
        var seen = new HashSet<TopicPartition>();
        foreach (TopicPartition partition in result)
        {
            ValidateTopicPartition(partition, paramName);
            if (!seen.Add(partition))
            {
                throw new ArgumentException($"Partition '{partition.Topic}-{partition.Partition}' is duplicated.", paramName);
            }
        }

        return result;
    }

    private static StreamsGroupOffsetOperationResult PartitionResult(
        TopicPartition topicPartition,
        Protocol.ErrorCode errorCode)
    {
        return new()
        {
            TopicPartition = topicPartition,
            ErrorCode = errorCode
        };
    }

    private static IReadOnlyDictionary<string, TResult> OrderGroupResults<TResult>(
        IEnumerable<string> groupIds,
        IReadOnlyDictionary<string, TResult> results)
    {
        var ordered = new Dictionary<string, TResult>(results.Count, StringComparer.Ordinal);
        foreach (string groupId in groupIds)
        {
            ordered[groupId] = results[groupId];
        }

        return ordered;
    }

    private static StreamsGroupOffsetsResult GroupOffsetsError(
        string groupId,
        Protocol.ErrorCode errorCode,
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetDescription>? offsets = null)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = errorCode,
            Offsets = offsets ?? new Dictionary<TopicPartition, StreamsGroupOffsetDescription>()
        };
    }

    private static StreamsGroupOffsetsResult EmptyGroupOffsetsResult(string groupId)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = Protocol.ErrorCode.None,
            Offsets = new Dictionary<TopicPartition, StreamsGroupOffsetDescription>()
        };
    }

    private static StreamsGroupOffsetsResult GroupOffsetsPartitionErrors(
        string groupId,
        IReadOnlyList<TopicPartition>? partitions,
        IReadOnlyDictionary<TopicPartition, Protocol.ErrorCode> errors,
        Protocol.ErrorCode fallbackError)
    {
        var offsets = new Dictionary<TopicPartition, StreamsGroupOffsetDescription>(partitions?.Count ?? 0);
        if (partitions is not null)
        {
            foreach (TopicPartition partition in partitions)
            {
                offsets[partition] = new StreamsGroupOffsetDescription
                {
                    TopicPartition = partition,
                    Offset = -1,
                    LeaderEpoch = -1,
                    ErrorCode = errors.GetValueOrDefault(partition, fallbackError)
                };
            }
        }

        return new StreamsGroupOffsetsResult
        {
            GroupId = groupId,
            ErrorCode = Protocol.ErrorCode.None,
            Offsets = offsets
        };
    }

    private static IReadOnlyDictionary<string, DeleteStreamsGroupResult> OrderDeleteGroupResults(
        IEnumerable<string> groupIds,
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results)
    {
        var ordered = new Dictionary<string, DeleteStreamsGroupResult>(results.Count, StringComparer.Ordinal);
        foreach (string groupId in groupIds)
        {
            ordered[groupId] = results[groupId];
        }

        return ordered;
    }

    private static IReadOnlyDictionary<string, DeleteStreamsGroupResult> CompleteDeleteGroupResults(
        IReadOnlyList<string> groupIds,
        Dictionary<string, DeleteStreamsGroupResult> results)
    {
        foreach (string groupId in groupIds)
        {
            results.TryAdd(
                groupId,
                DeleteGroupResult(groupId, Protocol.ErrorCode.UnknownServerError));
        }

        return OrderDeleteGroupResults(groupIds, results);
    }

    private static DeleteStreamsGroupResult DeleteGroupResult(
        string groupId,
        Protocol.ErrorCode errorCode,
        string? errorMessage = null)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };
    }

    private static Protocol.ErrorCode GetRetryErrorCode(Exception exception)
    {
        return exception is Errors.KafkaException { ErrorCode: { } errorCode }
            ? errorCode
            : Protocol.ErrorCode.UnknownServerError;
    }

    private static IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> CompletePartitionResults(
        IReadOnlyList<TopicPartition> partitions,
        Dictionary<TopicPartition, StreamsGroupOffsetOperationResult> results,
        Protocol.ErrorCode fallbackError)
    {
        foreach (TopicPartition topicPartition in partitions)
        {
            results.TryAdd(topicPartition, PartitionResult(topicPartition, fallbackError));
        }

        return OrderPartitionResults(partitions, results);
    }

    private static IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> OrderPartitionResults(
        IEnumerable<TopicPartition> partitions,
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results)
    {
        var ordered = new Dictionary<TopicPartition, StreamsGroupOffsetOperationResult>(results.Count);
        foreach (TopicPartition partition in partitions)
        {
            ordered[partition] = results[partition];
        }

        return ordered;
    }

    private static ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>> EmptyPartitionOperationResults()
    {
        return new(new Dictionary<TopicPartition, StreamsGroupOffsetOperationResult>());
    }

    private static async ValueTask<T> ExecuteWithTimeoutAsync<T>(
        Func<CancellationToken, ValueTask<T>> operation,
        int timeoutMs,
        string operationName,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeoutMs);
        try
        {
            return await operation(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested &&
            timeoutSource.IsCancellationRequested)
        {
            // A retry loop reports the deadline ending its wait as a cancellation that carries the
            // last failure it saw; that failure is the cause, as in the retry wrapper's timeouts.
            var configuredTimeout = TimeSpan.FromMilliseconds(timeoutMs);
            throw new KafkaTimeoutException(
                TimeoutKind.Api,
                configuredTimeout,
                configuredTimeout,
                $"{operationName} timed out after {timeoutMs} ms.",
                exception.InnerException ?? exception);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancellation(ex, cancellationToken);
        }
    }
}
