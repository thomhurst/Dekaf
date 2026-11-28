using System.Runtime.ExceptionServices;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;

namespace Dekaf.Admin;

public sealed partial class AdminClient : IClassicGroupDescriptionAdminClient
{
    public ValueTask<IReadOnlyDictionary<string, ClassicGroupDescriptionResult>> DescribeClassicGroupsAsync(
        IEnumerable<string> groupIds, DescribeClassicGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        string[] groups = ValidateClassicGroupIds(groupIds, cancellationToken);
        DescribeClassicGroupsOptions opts = options ?? new DescribeClassicGroupsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        if (groups.Length == 0)
        {
            return new(new Dictionary<string, ClassicGroupDescriptionResult>(StringComparer.Ordinal));
        }

        return ExecuteWithTimeoutAsync(
            token => DescribeClassicGroupsCoreAsync(groups, opts.IncludeAuthorizedOperations, token),
            opts.TimeoutMs, nameof(DescribeClassicGroupsAsync), cancellationToken);
    }

    internal static string[] ValidateClassicGroupIds(IEnumerable<string> groupIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        string[] groups = groupIds.ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string group in groups)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(group, nameof(groupIds));
            if (!seen.Add(group))
            {
                throw new ArgumentException($"Group ID '{group}' is duplicated.", nameof(groupIds));
            }
        }

        return groups;
    }

    private async ValueTask<IReadOnlyDictionary<string, ClassicGroupDescriptionResult>> DescribeClassicGroupsCoreAsync(
        string[] groupIds, bool includeAuthorizedOperations, CancellationToken cancellationToken)
    {
        try
        {
            await InitializeUntilDeadlineAsync(nameof(DescribeClassicGroupsAsync), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested &&
            (exception is KafkaException or InvalidOperationException { InnerException: KafkaException } ||
             RetryHelper.IsRetriableRequestFailure(exception)))
        {
            throw CancellationWithCause(exception, cancellationToken);
        }

        var results = new Dictionary<string, ClassicGroupDescriptionResult>(groupIds.Length, StringComparer.Ordinal);
        var retryErrors = new Dictionary<string, ClassicGroupDescriptionResult>(StringComparer.Ordinal);
        try
        {
            await WithRetryAsync(async attemptToken =>
            {
                retryErrors.Clear();
                Exception? retryFailure = null;
                Exception? fatalFailure = null;
                var batches = new Dictionary<int, List<string>>();
                // Start independent requests together, then update shared outcomes on this
                // continuation only. Every started operation is observed before propagating failure.
                var discoveries = new ValueTask<int>[groupIds.Length];
                for (int i = 0; i < groupIds.Length; i++)
                {
                    if (!results.ContainsKey(groupIds[i]))
                    {
                        discoveries[i] = FindGroupCoordinatorAsync(groupIds[i], attemptToken);
                    }
                }

                for (int i = 0; i < groupIds.Length; i++)
                {
                    string groupId = groupIds[i];
                    if (results.ContainsKey(groupId))
                    {
                        continue;
                    }

                    try
                    {
                        int coordinatorId = await discoveries[i].ConfigureAwait(false);
                        if (!batches.TryGetValue(coordinatorId, out List<string>? batch))
                        {
                            batches.Add(coordinatorId, batch = []);
                        }

                        batch.Add(groupId);
                    }
                    catch (KafkaException exception) when (exception.ErrorCode is { } code &&
                        !RetryHelper.IsRetriableRequestFailure(exception))
                    {
                        results[groupId] = ClassicGroupError(groupId, code, exception.Message);
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !attemptToken.IsCancellationRequested)
                    {
                        retryErrors[groupId] = ClassicGroupError(groupId, GetRetryErrorCode(exception), exception.Message);
                        retryFailure ??= exception;
                    }
                    catch (Exception exception)
                    {
                        fatalFailure ??= exception;
                    }
                }

                if (fatalFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(fatalFailure).Throw();
                }

                attemptToken.ThrowIfCancellationRequested();

                var descriptions = new (int CoordinatorId, List<string> Groups, ValueTask<DescribeGroupsResponse> Operation)[batches.Count];
                int batchIndex = 0;
                foreach ((int coordinatorId, List<string>? batch) in batches)
                {
                    descriptions[batchIndex++] = (coordinatorId, batch,
                        DescribeClassicGroupBatchAsync(coordinatorId, batch, includeAuthorizedOperations, attemptToken));
                }

                foreach ((int coordinatorId, List<string> batch, ValueTask<DescribeGroupsResponse> operation) in descriptions)
                {
                    try
                    {
                        DescribeGroupsResponse response = await operation.ConfigureAwait(false);
                        var missing = new HashSet<string>(batch, StringComparer.Ordinal);
                        foreach (DescribeGroupsResponseGroup group in response.Groups)
                        {
                            if (!missing.Remove(group.GroupId))
                            {
                                continue;
                            }

                            if (group.ErrorCode.IsRetriable())
                            {
                                retryErrors[group.GroupId] = ClassicGroupError(group.GroupId, group.ErrorCode, group.ErrorMessage);
                                retryFailure ??= new GroupException(group.ErrorCode,
                                    group.ErrorMessage ?? $"DescribeClassicGroups failed: {group.ErrorCode}")
                                {
                                    GroupId = group.GroupId
                                };
                            }
                            else
                            {
                                results[group.GroupId] = group.ErrorCode == ErrorCode.None
                                    ? MapClassicGroup(group, coordinatorId, includeAuthorizedOperations)
                                    : ClassicGroupError(group.GroupId, group.ErrorCode, group.ErrorMessage);
                            }
                        }

                        foreach (string groupId in missing)
                        {
                            results[groupId] = ClassicGroupError(groupId, ErrorCode.UnknownServerError,
                                "DescribeGroups omitted the requested group.");
                        }
                    }
                    catch (KafkaException exception) when (exception.ErrorCode is { } code &&
                        !RetryHelper.IsRetriableRequestFailure(exception))
                    {
                        foreach (string groupId in batch)
                        {
                            results.TryAdd(groupId, ClassicGroupError(groupId, code, exception.Message));
                        }
                    }
                    catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
                        !attemptToken.IsCancellationRequested)
                    {
                        foreach (string groupId in batch)
                        {
                            if (!results.ContainsKey(groupId))
                            {
                                retryErrors[groupId] = ClassicGroupError(groupId, GetRetryErrorCode(exception), exception.Message);
                            }
                        }

                        retryFailure ??= exception;
                    }
                    catch (Exception exception)
                    {
                        fatalFailure ??= exception;
                    }
                }

                if (fatalFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(fatalFailure).Throw();
                }

                attemptToken.ThrowIfCancellationRequested();
                if (retryFailure is not null)
                {
                    throw retryFailure;
                }
            }, cancellationToken, Timeout.Infinite, nameof(DescribeClassicGroupsAsync)).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested &&
            (exception is KafkaException or InvalidOperationException { InnerException: KafkaException } ||
                RetryHelper.IsRetriableRequestFailure(exception)))
        {
            throw CancellationWithCause(exception, cancellationToken);
        }
        catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception) &&
            !cancellationToken.IsCancellationRequested)
        {
            foreach (string groupId in groupIds)
            {
                if (!results.ContainsKey(groupId))
                {
                    results[groupId] = retryErrors.TryGetValue(groupId, out ClassicGroupDescriptionResult? error)
                        ? error : ClassicGroupError(groupId, GetRetryErrorCode(exception), exception.Message);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private async ValueTask<DescribeGroupsResponse> DescribeClassicGroupBatchAsync(int coordinatorId,
        List<string> groups, bool includeAuthorizedOperations, CancellationToken cancellationToken)
    {
        using KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = lease.Connection;
        short version = _metadataManager.GetNegotiatedApiVersion(connection, ApiKey.DescribeGroups,
            DescribeGroupsRequest.LowestSupportedVersion, DescribeGroupsRequest.HighestSupportedVersion);
        return await connection.SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
            new()
            {
                Groups = groups,
                IncludeAuthorizedOperations = includeAuthorizedOperations
            },
            version, cancellationToken).ConfigureAwait(false);
    }

    internal static ClassicGroupDescriptionResult MapClassicGroup(DescribeGroupsResponseGroup group,
        int coordinatorId, bool includeAuthorizedOperations)
    {
        var members = new ClassicGroupMemberDescription[group.Members.Count];
        bool consumer = string.Equals(group.ProtocolType, "consumer", StringComparison.Ordinal);
        for (int i = 0; i < members.Length; i++)
        {
            DescribeGroupsResponseMember member = group.Members[i];
            members[i] = new ClassicGroupMemberDescription
            {
                MemberId = member.MemberId,
                GroupInstanceId = member.GroupInstanceId,
                ClientId = member.ClientId,
                ClientHost = member.ClientHost,
                Metadata = member.MemberMetadata,
                AssignmentData = member.MemberAssignment,
                Assignment = consumer ? ParseMemberAssignment(member.MemberAssignment) : null
            };
        }

        return new ClassicGroupDescriptionResult
        {
            GroupId = group.GroupId,
            Description = new ClassicGroupDescription
            {
                GroupId = group.GroupId,
                ProtocolType = group.ProtocolType,
                ProtocolData = group.ProtocolData,
                State = group.GroupState,
                CoordinatorId = coordinatorId,
                Members = members,
                AuthorizedOperations = includeAuthorizedOperations && group.AuthorizedOperations != int.MinValue
                    ? group.AuthorizedOperations : null
            }
        };
    }

    internal static ClassicGroupDescriptionResult ClassicGroupError(string groupId, ErrorCode code, string? message = null)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = code,
            ErrorMessage = message
        };
    }
}
