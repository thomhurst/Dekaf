using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Telemetry;

namespace Dekaf.Testing;

/// <summary>
/// In-memory <see cref="IAdminClient"/> for common topic and group-offset test operations.
/// </summary>
public sealed partial class InMemoryAdminClient :
    IAdminClient,
    IReplicaLogDirAdminClient,
    ITopicIdAdminClient,
    ITopicDescriptionAdminClient,
    IStreamsGroupManagementAdminClient,
    IStreamsGroupDescriptionAdminClient,
    ITransactionRemediationAdminClient,
    IShareGroupDeletionAdminClient
{
    private const string LogDir = "in-memory";

    private static readonly TimeSpan s_defaultDelegationTokenLifetime = TimeSpan.FromHours(24);

    internal Action<CancellationTokenSource>? ConfigureTimeoutSourceTestHook;

    private readonly InMemoryKafkaCluster _cluster;
    private readonly Dictionary<string, FeatureVersionRange> _supportedFeatures;
    private bool _disposed;

    public InMemoryAdminClient(InMemoryKafkaCluster cluster)
    {
        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
        _supportedFeatures = new Dictionary<string, FeatureVersionRange>(
            cluster.Options.SupportedFeatures,
            StringComparer.Ordinal);
    }

    public ClusterMetadata Metadata
    {
        get;
    } = new();

    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        ThrowIfDisposed();
    }

    public void UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfDisposed();
    }

    public async ValueTask<IReadOnlyList<ClientMetricsResourceListing>> ListClientMetricsResourcesAsync(
        ListClientMetricsResourcesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        return Array.Empty<ClientMetricsResourceListing>();
    }

    public async ValueTask<IReadOnlyList<ConfigResourceListing>> ListConfigResourcesAsync(
        ListConfigResourcesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ConfigResourceType[] types = options?.ResourceTypes?.ToArray() ?? [];
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        return _cluster.ListConfigResources(types);
    }

    public async ValueTask CreateTopicsAsync(
        IEnumerable<NewTopic> topics,
        CreateTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topics);
        CreateTopicsOptions opts = options ?? new CreateTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        // Like the real client, send every topic and let the cluster answer for each one.
        List<Protocol.Messages.CreateTopicData> topicList = SnapshotCreateTopics(topics);
        if (topicList.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        // Kafka answers a repeated name with InvalidRequest after the other topics, and creates none of its copies.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? duplicates = null;
        string? firstDuplicate = null;
        foreach (Protocol.Messages.CreateTopicData topic in topicList)
        {
            if (!seen.Add(topic.Name))
            {
                (duplicates ??= new HashSet<string>(StringComparer.Ordinal)).Add(topic.Name);
                firstDuplicate ??= topic.Name;
            }
        }

        var createdByRequest = new HashSet<string>(StringComparer.Ordinal);
        KafkaException? failure = null;
        foreach (Protocol.Messages.CreateTopicData topic in topicList)
        {
            bool duplicate = duplicates?.Contains(topic.Name) == true;

            // The broker still receives a repeated name, so faults apply once per distinct name.
            // A fault scope cannot name a blank topic, so a blank name matches only unscoped faults.
            if (!duplicate || seen.Remove(topic.Name))
            {
                await ApplyAdminFaultAsync(
                    cancellationToken,
                    topic: string.IsNullOrWhiteSpace(topic.Name) ? null : topic.Name).ConfigureAwait(false);
            }

            if (duplicate)
            {
                continue;
            }

            (ErrorCode error, string? reason) = _cluster.CreateTopicDetailed(topic, opts.ValidateOnly, createdByRequest);
            if (error != ErrorCode.None)
            {
                failure ??= new KafkaException(error, $"Topic '{topic.Name}' could not be created: {reason ?? error.ToString() + "."}");
            }
        }

        if (firstDuplicate is not null)
        {
            failure ??= new KafkaException(ErrorCode.InvalidRequest, $"Topic '{firstDuplicate}' could not be created: Duplicate topic name.");
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    // Copies the request like the real CreateTopicsAsync, which leaves invalid partition counts, replication
    // factors, names, assignments and repeated names for the broker to reject.
    private static List<Protocol.Messages.CreateTopicData> SnapshotCreateTopics(IEnumerable<NewTopic> topics)
    {
        var result = new List<Protocol.Messages.CreateTopicData>();
        foreach (NewTopic topic in topics)
        {
            ArgumentNullException.ThrowIfNull(topic);
            ArgumentNullException.ThrowIfNull(topic.Name, nameof(topics));
            bool hasAssignments = topic.ReplicaAssignments is { Count: > 0 };
            List<Protocol.Messages.CreateTopicAssignment>? assignments = null;
            if (topic.ReplicaAssignments is { } requested)
            {
                assignments = new(requested.Count);
                foreach (KeyValuePair<int, IReadOnlyList<int>> pair in requested)
                {
                    ArgumentNullException.ThrowIfNull(pair.Value, nameof(topics));
                    assignments.Add(new()
                    {
                        PartitionIndex = pair.Key,
                        BrokerIds = pair.Value.ToArray()
                    });
                }
            }

            result.Add(new()
            {
                Name = topic.Name,
                NumPartitions = hasAssignments ? -1 : topic.NumPartitions,
                ReplicationFactor = hasAssignments ? (short)-1 : topic.ReplicationFactor,
                Assignments = assignments,
                Configs = topic.Configs?.Select(static pair => new Protocol.Messages.CreateTopicConfig { Name = pair.Key, Value = pair.Value }).ToArray()
            });
        }

        return result;
    }

    public async ValueTask DeleteTopicsAsync(
        IEnumerable<string> topicNames,
        DeleteTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        DeleteTopicsOptions opts = options ?? new DeleteTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] names = topicNames.Distinct(StringComparer.Ordinal).ToArray();
        ValidateNames(names, nameof(topicNames), requireDistinct: false);
        if (names.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        KafkaException? failure = null;
        for (int index = 0; index < names.Length; index++)
        {
            string topicName = names[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                topic: topicName).ConfigureAwait(false);
            if (!_cluster.DeleteTopic(topicName))
            {
                failure ??= new KafkaException(ErrorCode.UnknownTopicOrPartition, $"Topic '{topicName}' does not exist.");
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public async ValueTask DeleteTopicsAsync(
        IEnumerable<Guid> topicIds,
        DeleteTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        Guid[] ids = topicIds.Distinct().ToArray();
        foreach (Guid topicId in ids)
        {
            if (topicId == Guid.Empty)
            {
                throw new ArgumentException("Topic IDs cannot contain the empty UUID.", nameof(topicIds));
            }
        }

        if (ids.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        DeleteTopicsOptions opts = options ?? new DeleteTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        KafkaException? failure = null;
        foreach (Guid topicId in ids)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                topic: _cluster.GetTopicName(topicId)).ConfigureAwait(false);
            if (!_cluster.DeleteTopic(topicId))
            {
                failure ??= new KafkaException(ErrorCode.UnknownTopicId, $"Topic ID '{topicId}' does not exist.");
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public async ValueTask<IReadOnlyList<TopicListing>> ListTopicsAsync(
        ListTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListTopicsOptions opts = options ?? new ListTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        return _cluster.TopicListings(opts.ListInternal);
    }

    public ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<string> topicNames,
        CancellationToken cancellationToken = default)
    {
        return DescribeTopicsCoreAsync(topicNames, allowAutoCreate: false, cancellationToken);
    }

    /// <remarks>
    /// Setting <see cref="DescribeTopicsOptions.AllowAutoTopicCreation"/> to <see langword="false"/> stops a
    /// cluster with <see cref="InMemoryKafkaClusterOptions.AutoCreateTopics"/> creating a missing topic.
    /// </remarks>
    public ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<string> topicNames,
        DescribeTopicsOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return DescribeTopicsCoreAsync(topicNames, options.AllowAutoTopicCreation ?? false, cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsCoreAsync(
        IEnumerable<string> topicNames,
        bool allowAutoCreate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] names = topicNames.ToArray();
        ValidateNames(names, nameof(topicNames), requireDistinct: true);
        if (names.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < names.Length; index++)
        {
            await ApplyAdminFaultAsync(cancellationToken, topic: names[index]).ConfigureAwait(false);
        }

        return _cluster.DescribeTopics(names, allowAutoCreate);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<Guid> topicIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        Guid[] ids = topicIds.Distinct().ToArray();
        for (int index = 0; index < ids.Length; index++)
        {
            if (ids[index] == Guid.Empty)
            {
                throw new ArgumentException("Topic IDs cannot contain the empty UUID.", nameof(topicIds));
            }
        }

        if (ids.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < ids.Length; index++)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                topic: _cluster.GetTopicName(ids[index])).ConfigureAwait(false);
        }

        return _cluster.DescribeTopics(ids);
    }

    public ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicPartitionsAsync(
        IEnumerable<string> topicNames,
        DescribeTopicPartitionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return DescribeTopicsAsync(topicNames, cancellationToken);
    }

    public async ValueTask<DescribeTopicPartitionsPage> DescribeTopicPartitionsPageAsync(
        IEnumerable<string> topicNames,
        DescribeTopicPartitionsPageOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] names = topicNames.ToArray();
        ValidateNames(names, nameof(topicNames), requireDistinct: true);
        if (names.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < names.Length; index++)
        {
            await ApplyAdminFaultAsync(cancellationToken, topic: names[index]).ConfigureAwait(false);
        }

        return new DescribeTopicPartitionsPage
        {
            Topics = _cluster.DescribeTopics(names),
            NextCursor = null
        };
    }

    public async ValueTask<ClusterDescription> DescribeClusterAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return new ClusterDescription
        {
            ClusterId = _cluster.Options.ClusterId,
            ControllerId = InMemoryKafkaCluster.BrokerId,
            Nodes =
            [
                new BrokerNode
                {
                    NodeId = InMemoryKafkaCluster.BrokerId,
                    Host = "in-memory",
                    Port = 0
                }
            ]
        };
    }

    public async ValueTask<FeatureMetadata> DescribeFeaturesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return _cluster.DescribeFeatures(_supportedFeatures);
    }

    public async ValueTask<IReadOnlyDictionary<string, FeatureUpdateResultInfo>> UpdateFeaturesAsync(
        IReadOnlyDictionary<string, FeatureUpdate> updates,
        UpdateFeaturesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        KeyValuePair<string, FeatureUpdate>[] updateList = updates.ToArray();
        foreach (KeyValuePair<string, FeatureUpdate> update in updateList)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(update.Key);
            ArgumentNullException.ThrowIfNull(update.Value);
            if (!Enum.IsDefined(update.Value.UpgradeType))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(updates),
                    update.Value.UpgradeType,
                    "Feature upgrade type is not defined.");
            }
        }

        UpdateFeaturesOptions opts = options ?? new UpdateFeaturesOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        _cluster.UpdateFinalizedFeatures(updateList, _supportedFeatures, opts.ValidateOnly);

        return updateList.ToDictionary(
            static update => update.Key,
            static _ => new FeatureUpdateResultInfo(),
            StringComparer.Ordinal);
    }

    public async ValueTask<IReadOnlyDictionary<string, GroupDescription>> DescribeConsumerGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] groups = groupIds.ToArray();
        ValidateNames(groups, nameof(groupIds), requireDistinct: true);
        if (groups.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < groups.Length; index++)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groups[index]).ConfigureAwait(false);
        }

        Dictionary<string, GroupDescription> result = groups.ToDictionary(
            static groupId => groupId,
            _cluster.DescribeConsumerGroup,
            StringComparer.Ordinal);

        return result;
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListConsumerGroupsAsync(
        ListConsumerGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new ListConsumerGroupsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        return ListGroupsCoreAsync(options?.States, s_consumerGroupTypes, s_consumerProtocolTypes, cancellationToken);
    }

    public async ValueTask DeleteConsumerGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] groups = groupIds.ToArray();
        ValidateNames(groups, nameof(groupIds), requireDistinct: false);
        if (groups.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var processedGroups = new HashSet<string>(StringComparer.Ordinal);
        GroupException? firstError = null;
        for (int index = 0; index < groups.Length; index++)
        {
            string groupId = groups[index];
            if (!processedGroups.Add(groupId))
            {
                continue;
            }

            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
            ErrorCode errorCode = _cluster.DeleteGroup(groupId);
            if (errorCode != ErrorCode.None && firstError is null)
            {
                firstError = new GroupException(
                    errorCode,
                    $"DeleteConsumerGroups failed for group '{groupId}': {errorCode}")
                {
                    GroupId = groupId
                };
            }
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }

    public async ValueTask<RemoveMembersFromConsumerGroupResult> RemoveMembersFromConsumerGroupAsync(
        string groupId,
        IEnumerable<ConsumerGroupMemberToRemove> members,
        RemoveMembersFromConsumerGroupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(members);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ConsumerGroupMemberToRemove[] memberList = members.ToArray();
        if (memberList.Length == 0)
        {
            throw new ArgumentException("At least one static member is required.", nameof(members));
        }
        // Match the production overload: validate every original member before
        // duplicate detection, so a later null cannot be hidden by an earlier duplicate.
        foreach (ConsumerGroupMemberToRemove member in memberList)
        {
            ArgumentNullException.ThrowIfNull(member);
            ArgumentException.ThrowIfNullOrWhiteSpace(member.GroupInstanceId);
        }

        var identities = new ConsumerGroupMemberIdentity[memberList.Length];
        HashSet<string>? instanceIds = memberList.Length > 1
            ? new HashSet<string>(memberList.Length, StringComparer.Ordinal)
            : null;
        for (int index = 0; index < memberList.Length; index++)
        {
            string instanceId = memberList[index].GroupInstanceId;
            if (instanceIds is not null && !instanceIds.Add(instanceId))
            {
                throw new ArgumentException("Static member group.instance.id values must be unique.", nameof(members));
            }

            identities[index] = new ConsumerGroupMemberIdentity { GroupInstanceId = instanceId };
        }

        await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return _cluster.RemoveConsumerGroupMembers(groupId, identities);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> ListConsumerGroupOffsetsAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        return _cluster.GetGroupOffsets(groupId);
    }

    public async ValueTask AlterConsumerGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(offsets);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartitionOffset[] offsetList = offsets.ToArray();
        foreach (TopicPartitionOffset offset in offsetList)
        {
            ValidateTopicPartition(new TopicPartition(offset.Topic, offset.Partition));
            ArgumentOutOfRangeException.ThrowIfNegative(offset.Offset, nameof(offsets));
        }

        if (offsetList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        }

        GroupException? firstError = null;
        for (int index = 0; index < offsetList.Length; index++)
        {
            TopicPartitionOffset offset = offsetList[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                offset.Topic,
                offset.Partition,
                groupId).ConfigureAwait(false);
            ErrorCode errorCode = _cluster.AlterConsumerGroupOffsetDetailed(groupId, offset);
            if (errorCode != ErrorCode.None && firstError is null)
            {
                firstError = new GroupException(errorCode,
                    $"AlterConsumerGroupOffsets failed for {offset.Topic}-{offset.Partition}: {errorCode}")
                {
                    GroupId = groupId
                };
            }
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> DeleteRecordsAsync(
        IReadOnlyDictionary<TopicPartition, long> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var offsetSnapshot = new Dictionary<TopicPartition, long>(offsets);
        foreach (TopicPartition partition in offsetSnapshot.Keys)
        {
            ValidateTopicPartition(partition);
        }

        if (offsetSnapshot.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (TopicPartition partition in offsetSnapshot.Keys)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
        }

        return _cluster.DeleteRecords(offsetSnapshot);
    }

    public async ValueTask CreatePartitionsAsync(
        IReadOnlyDictionary<string, int> newPartitionCounts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newPartitionCounts);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await CreatePartitionsCoreAsync(
            AdminClient.BuildPartitionExpansionTopics(AdminClient.BuildPartitionCountTopics(newPartitionCounts)),
            validateOnly: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AlterPartitionReassignmentsAsync(
        IReadOnlyDictionary<TopicPartition, Optional<NewPartitionReassignment>> reassignments,
        AlterPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reassignments);
        AlterPartitionReassignmentsOptions opts = options ?? new AlterPartitionReassignmentsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        // A null replica list cancels a reassignment, and so does an empty one.
        var reassignmentList = new List<(TopicPartition Partition, int[]? Replicas)>(reassignments.Count);
        foreach ((TopicPartition topicPartition, Optional<NewPartitionReassignment> reassignment) in reassignments)
        {
            ValidateTopicPartition(topicPartition);
            int[]? replicas = reassignment is { HasValue: true, Value.TargetReplicas: { Count: > 0 } targets }
                ? targets.ToArray()
                : null;

            reassignmentList.Add((topicPartition, replicas));
        }

        if (reassignmentList.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach ((TopicPartition topicPartition, _) in reassignmentList)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                topicPartition.Topic,
                topicPartition.Partition).ConfigureAwait(false);
        }

        // The real client sends partitions grouped by topic and in partition order, and reports the first error
        // it cannot retry. It reports a retriable error, such as a missing partition, only when there is no other.
        KafkaException? definitiveFailure = null;
        KafkaException? retriableFailure = null;
        foreach ((TopicPartition topicPartition, int[]? replicas) in reassignmentList
                     .GroupBy(static item => item.Partition.Topic)
                     .SelectMany(static topic => topic.OrderBy(static item => item.Partition.Partition)))
        {
            ErrorCode error = _cluster.AlterPartitionReassignmentDetailed(topicPartition, replicas);
            if (error == ErrorCode.None)
            {
                continue;
            }

            var failure = new KafkaException(
                error,
                $"AlterPartitionReassignments failed for {topicPartition.Topic}-{topicPartition.Partition}: {error}");
            if (error.IsRetriable())
            {
                retriableFailure ??= failure;
            }
            else
            {
                definitiveFailure ??= failure;
            }
        }

        if ((definitiveFailure ?? retriableFailure) is { } reassignmentFailure)
        {
            throw reassignmentFailure;
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, PartitionReassignment>> ListPartitionReassignmentsAsync(
        IEnumerable<TopicPartition>? partitions = null,
        ListPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListPartitionReassignmentsOptions opts = options ?? new ListPartitionReassignmentsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[]? partitionList = partitions?.ToArray();
        if (partitionList is not null)
        {
            if (partitionList.Length == 0)
            {
                await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (TopicPartition partition in partitionList)
            {
                ValidateTopicPartition(partition);
            }

            foreach (TopicPartition partition in partitionList)
            {
                await ApplyAdminFaultAsync(
                    cancellationToken,
                    partition.Topic,
                    partition.Partition).ConfigureAwait(false);
            }
        }
        else
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        return new Dictionary<TopicPartition, PartitionReassignment>();
    }

    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>>> DescribeUserScramCredentialsAsync(
        IEnumerable<string>? users = null,
        DescribeUserScramCredentialsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new DescribeUserScramCredentialsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] userList = users?.ToArray() ?? [];
        ValidateNames(userList, nameof(users), requireDistinct: true);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, IReadOnlyList<ScramCredentialInfo>> result = userList.ToDictionary(
            user => user,
            _ => (IReadOnlyList<ScramCredentialInfo>)Array.Empty<ScramCredentialInfo>(),
            StringComparer.Ordinal);

        return result;
    }

    public async ValueTask AlterUserScramCredentialsAsync(
        IEnumerable<UserScramCredentialAlteration> alterations,
        AlterUserScramCredentialsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alterations);
        int timeoutMs = (options ?? new AlterUserScramCredentialsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        _ = alterations.Count();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<DelegationToken> CreateDelegationTokenAsync(
        DelegationTokenPrincipal? owner = null,
        IEnumerable<DelegationTokenPrincipal>? renewers = null,
        TimeSpan? maxLifetime = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateDelegationTokenDuration(maxLifetime, nameof(maxLifetime));
        TimeSpan lifetime = DelegationTokenDurationOrDefault(maxLifetime);
        DelegationTokenPrincipal[] renewerList = renewers?.ToArray() ?? [];
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset now = _cluster.DelegationTokenTimeProvider.GetUtcNow();
        DateTimeOffset maxTimestamp = now + lifetime;
        var token = new DelegationToken
        {
            Owner = owner ?? new DelegationTokenPrincipal("User", "in-memory"),
            TokenRequester = new DelegationTokenPrincipal("User", "in-memory"),
            IssueTimestamp = now,
            ExpiryTimestamp = maxTimestamp,
            MaxTimestamp = maxTimestamp,
            TokenId = Guid.NewGuid().ToString("N"),
            Hmac = Guid.NewGuid().ToByteArray(),
            Renewers = renewerList
        };

        _cluster.AddDelegationToken(token);
        return token;
    }

    public async ValueTask<DateTimeOffset> RenewDelegationTokenAsync(
        byte[] hmac,
        TimeSpan? renewPeriod = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hmac);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateDelegationTokenDuration(renewPeriod, nameof(renewPeriod));
        TimeSpan period = DelegationTokenDurationOrDefault(renewPeriod);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return _cluster.UpdateDelegationTokenExpiry(hmac, period);
    }

    public async ValueTask<DateTimeOffset> ExpireDelegationTokenAsync(
        byte[] hmac,
        TimeSpan? expiryTimePeriod = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hmac);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateDelegationTokenDuration(expiryTimePeriod, nameof(expiryTimePeriod));
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return expiryTimePeriod is { } period
            ? _cluster.UpdateDelegationTokenExpiry(hmac, period)
            : _cluster.DeleteDelegationToken(hmac);
    }

    public async ValueTask<IReadOnlyList<DelegationToken>> DescribeDelegationTokensAsync(
        IEnumerable<DelegationTokenPrincipal>? owners = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var ownerFilter = owners?.ToHashSet();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return _cluster.DescribeDelegationTokens(ownerFilter);
    }

    public async ValueTask<IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>>> DescribeConfigsAsync(
        IEnumerable<ConfigResource> resources,
        DescribeConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resources);
        DescribeConfigsOptions opts = options ?? new DescribeConfigsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        ConfigResource[] resourceList = resources.ToArray();
        ValidateConfigResources(resourceList, nameof(resources), requireDistinct: true);
        if (resourceList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var result = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>(resourceList.Length);
        foreach (ConfigResource resource in resourceList)
        {
            await ApplyAdminResourceFaultAsync(resource, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(resource, _cluster.DescribeConfigs(resource));
        }

        return result;
    }

    public async ValueTask AlterConfigsAsync(
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs,
        AlterConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configs);
        int timeoutMs = (options ?? new AlterConfigsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        List<AdminClient.ConfigMutation> items = AdminClient.SnapshotDetailedConfigs(configs, static entry => ConfigAlter.Set(entry.Name, entry.Value));
        if (items.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        KafkaException? failure = null;
        foreach (AdminClient.ConfigMutation item in items)
        {
            await ApplyAdminResourceFaultAsync(item.Resource, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            (ErrorCode error, string? reason) = _cluster.ReplaceConfigs(item.Resource, item.Changes, options?.ValidateOnly ?? false);
            if (error != ErrorCode.None)
            {
                failure ??= KafkaException.FromErrorCode(error, $"Failed to alter configs for {item.Resource}." + (reason is null ? "" : " " + reason));
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public async ValueTask IncrementalAlterConfigsAsync(
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigAlter>> configs,
        IncrementalAlterConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configs);
        int timeoutMs = (options ?? new IncrementalAlterConfigsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        List<AdminClient.ConfigMutation> items = AdminClient.SnapshotDetailedConfigs(configs, static change => new ConfigAlter
        {
            Name = change.Name,
            Value = change.Value,
            Operation = change.Operation
        });
        if (items.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        KafkaException? failure = null;
        foreach (AdminClient.ConfigMutation item in items)
        {
            await ApplyAdminResourceFaultAsync(item.Resource, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            (ErrorCode error, string? reason) = _cluster.IncrementallyAlterConfigs(item.Resource, item.Changes, options?.ValidateOnly ?? false);
            if (error != ErrorCode.None)
            {
                failure ??= KafkaException.FromErrorCode(error, $"Failed to incrementally alter configs for {item.Resource}." + (reason is null ? "" : " " + reason));
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public async ValueTask CreateAclsAsync(
        IEnumerable<AclBinding> aclBindings,
        CreateAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aclBindings);
        int timeoutMs = (options ?? new CreateAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        AclBinding[] bindings = aclBindings.ToArray();
        if (bindings.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (AclBinding binding in bindings)
        {
            await ApplyAdminAclResourceFaultAsync(
                binding.Pattern.Type,
                binding.Pattern.Name,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<AclBinding>> DeleteAclsAsync(
        IEnumerable<AclBindingFilter> filters,
        DeleteAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        int timeoutMs = (options ?? new DeleteAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        AclBindingFilter[] filterList = filters.ToArray();
        if (filterList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (AclBindingFilter filter in filterList)
        {
            await ApplyAdminAclResourceFaultAsync(
                filter.ResourceType,
                filter.ResourceName,
                cancellationToken).ConfigureAwait(false);
        }

        return Array.Empty<AclBinding>();
    }

    public async ValueTask<IReadOnlyList<AclBinding>> DescribeAclsAsync(
        AclBindingFilter filter,
        DescribeAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int timeoutMs = (options ?? new DescribeAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminAclResourceFaultAsync(
            filter.ResourceType,
            filter.ResourceName,
            cancellationToken).ConfigureAwait(false);
        return Array.Empty<AclBinding>();
    }

    public async ValueTask DeleteConsumerGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartition> partitions,
        DeleteConsumerGroupOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(partitions);
        int timeoutMs = (options ?? new DeleteConsumerGroupOffsetsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[] partitionList = partitions.ToArray();
        foreach (TopicPartition partition in partitionList)
        {
            ValidateTopicPartition(partition);
        }

        if (partitionList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        }

        foreach (TopicPartition partition in partitionList)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition,
                groupId).ConfigureAwait(false);
        }

        // One request carries every partition, so a rejected partition does not stop the others.
        ErrorCode error = _cluster.DeleteConsumerGroupOffsets(groupId, partitionList, out TopicPartition? failedPartition);
        if (error != ErrorCode.None)
        {
            string target = failedPartition is { } failed
                ? $"{failed.Topic}-{failed.Partition}"
                : $"group '{groupId}'";
            throw new GroupException(error, $"DeleteConsumerGroupOffsets failed for {target}: {error}")
            {
                GroupId = groupId
            };
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> ListOffsetsAsync(
        IEnumerable<TopicPartitionOffsetSpec> specs,
        ListOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ListOffsetsOptions opts = options ?? new ListOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartitionOffsetSpec[] specList = specs.ToArray();
        HashSet<TopicPartition>? seenPartitions = specList.Length > 1 ? [] : null;
        foreach (TopicPartitionOffsetSpec spec in specList)
        {
            ValidateTopicPartition(spec.TopicPartition);
            if (seenPartitions is not null && !seenPartitions.Add(spec.TopicPartition))
            {
                throw new ArgumentException("Partition specifications must be unique.", nameof(specs));
            }
        }

        if (specList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < specList.Length; index++)
        {
            TopicPartition partition = specList[index].TopicPartition;
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
        }

        IsolationLevel isolationLevel = opts.IsolationLevel;
        var result = new Dictionary<TopicPartition, ListOffsetsResultInfo>(specList.Length);
        foreach (TopicPartitionOffsetSpec spec in specList)
        {
            TopicPartition partition = spec.TopicPartition;
            InMemoryKafkaCluster.OffsetAndTimestamp found = _cluster.FindOffset(spec, isolationLevel);

            result[partition] = new ListOffsetsResultInfo
            {
                Offset = found.Offset,
                Timestamp = found.Timestamp,
                LeaderEpoch = found.Offset >= 0 ? 0 : null
            };
        }

        return result;
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo>> ElectLeadersAsync(
        ElectionType electionType,
        IEnumerable<TopicPartition>? partitions = null,
        ElectLeadersOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ElectLeadersOptions opts = options ?? new ElectLeadersOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[] partitionList = partitions?.ToArray() ?? [];
        foreach (TopicPartition partition in partitionList)
        {
            ValidateTopicPartition(partition);
        }

        ValidateDistinct(partitionList, nameof(partitions));

        if (partitionList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < partitionList.Length; index++)
        {
            TopicPartition partition = partitionList[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
        }

        Dictionary<TopicPartition, ElectLeadersResultInfo> result = partitionList.ToDictionary(
            partition => partition,
            ElectLeader);

        return result;
    }

    // The only broker always leads an existing partition, so an election has nothing to change.
    private ElectLeadersResultInfo ElectLeader(TopicPartition partition)
    {
        ErrorCode error = _cluster.GetTopicPartitionError(partition);
        return new ElectLeadersResultInfo
        {
            TopicPartition = partition,
            ErrorCode = error == ErrorCode.None ? ErrorCode.None : ErrorCode.UnknownTopicOrPartition,
            ErrorMessage = error switch
            {
                ErrorCode.None => null,
                ErrorCode.UnknownTopicId => $"No such topic as {partition.Topic}",
                _ => $"No such partition as {partition.Topic}-{partition.Partition}"
            }
        };
    }

    public async ValueTask<MetadataQuorumDescription> DescribeMetadataQuorumAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return new MetadataQuorumDescription
        {
            LeaderId = 0,
            LeaderEpoch = 0,
            HighWatermark = 0,
            CurrentVoters =
            [
                new QuorumReplicaState
                {
                    ReplicaId = 0,
                    LogEndOffset = 0
                }
            ],
            Observers = [],
            Nodes =
            [
                new QuorumNode
                {
                    NodeId = 0,
                    Listeners =
                    [
                        new RaftVoterEndpoint
                        {
                            Name = "PLAINTEXT",
                            Host = "in-memory",
                            Port = 0
                        }
                    ]
                }
            ]
        };
    }

    public async ValueTask AddRaftVoterAsync(
        int voterId,
        Guid voterDirectoryId,
        IEnumerable<RaftVoterEndpoint> endpoints,
        AddRaftVoterOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(voterId);
        if (voterDirectoryId == Guid.Empty)
        {
            throw new ArgumentException("Voter directory ID must not be empty.", nameof(voterDirectoryId));
        }

        ValidateRaftVoterEndpoints(endpoints);
        AddRaftVoterOptions opts = options ?? new AddRaftVoterOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RemoveRaftVoterAsync(
        int voterId,
        Guid voterDirectoryId,
        RemoveRaftVoterOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(voterId);
        if (voterDirectoryId == Guid.Empty)
        {
            throw new ArgumentException("Voter directory ID must not be empty.", nameof(voterDirectoryId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask UnregisterBrokerAsync(int brokerId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(brokerId);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        if (brokerId != InMemoryKafkaCluster.BrokerId)
        {
            throw new KafkaException(ErrorCode.BrokerIdNotRegistered, $"Broker ID {brokerId} is not currently registered.");
        }
    }

    public async ValueTask<IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>>> DescribeClientQuotasAsync(
        ClientQuotaFilter filter,
        DescribeClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int timeoutMs = (options ?? new DescribeClientQuotasOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (filter.Components is null)
        {
            throw new ArgumentException("Client quota filter components must not be null.", nameof(filter));
        }

        foreach (ClientQuotaFilterComponent component in filter.Components)
        {
            ArgumentNullException.ThrowIfNull(component);
            component.Validate();
        }

        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return _cluster.DescribeClientQuotas(filter);
    }

    public async ValueTask AlterClientQuotasAsync(
        IEnumerable<ClientQuotaAlteration> alterations,
        AlterClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alterations);
        AlterClientQuotasOptions opts = options ?? new AlterClientQuotasOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        ClientQuotaAlteration[] materialized = alterations.Select(alteration =>
        {
            ArgumentNullException.ThrowIfNull(alteration);
            alteration.Validate();
            return alteration;
        }).ToArray();

        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        if (materialized.Length == 0)
        {
            return;
        }

        if (_cluster.AlterClientQuotas(materialized, opts.ValidateOnly) is { } rejection)
        {
            throw new KafkaException(
                ErrorCode.InvalidRequest,
                $"AlterClientQuotas failed for entity '{rejection.Entity}': {rejection.Reason}");
        }
    }

    public async ValueTask<IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>>> DescribeLogDirsAsync(
        IEnumerable<int> brokerIds,
        IEnumerable<TopicPartition>? partitions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(brokerIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[] targetPartitions = partitions?.Distinct().ToArray() ??
            _cluster.ListTopics().SelectMany(_cluster.GetTopicPartitions).ToArray();
        int[] targetBrokerIds = brokerIds.Distinct().Order().ToArray();
        for (int index = 0; index < targetBrokerIds.Length; index++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(targetBrokerIds[index]);
        }

        foreach (TopicPartition partition in targetPartitions)
        {
            ValidateTopicPartition(partition);
        }

        foreach (TopicPartition partition in targetPartitions)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
        }

        if (targetPartitions.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        if (targetBrokerIds.Length == 0)
        {
            return new Dictionary<int, IReadOnlyDictionary<string, LogDirDescription>>();
        }

        var result = new Dictionary<int, IReadOnlyDictionary<string, LogDirDescription>>();
        foreach (int brokerId in targetBrokerIds)
        {
            if (brokerId != 0)
            {
                result[brokerId] = new Dictionary<string, LogDirDescription>();
                continue;
            }

            // A broker leaves out the partitions that it does not host.
            var replicas = new Dictionary<TopicPartition, ReplicaLogDirInfo>(targetPartitions.Length);
            foreach (TopicPartition partition in targetPartitions)
            {
                if (_cluster.TryGetWatermarks(partition, IsolationLevel.ReadUncommitted, out WatermarkOffsets watermarks))
                {
                    replicas[partition] = new ReplicaLogDirInfo
                    {
                        Size = Math.Max(0, watermarks.High - watermarks.Low),
                        OffsetLag = 0,
                        IsFuture = false
                    };
                }
            }

            result[brokerId] = new Dictionary<string, LogDirDescription>(StringComparer.Ordinal)
            {
                [LogDir] = new()
                {
                    ErrorCode = ErrorCode.None,
                    ReplicaInfos = replicas
                }
            };
        }

        return result;
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>> AlterReplicaLogDirsAsync(
        IReadOnlyDictionary<TopicPartitionReplica, string> replicaAssignments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replicaAssignments);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        KeyValuePair<TopicPartitionReplica, string>[] assignments = replicaAssignments.ToArray();
        foreach ((TopicPartitionReplica replica, string? logDir) in assignments)
        {
            ValidateTopicPartition(replica.TopicPartition);
            ArgumentOutOfRangeException.ThrowIfNegative(replica.BrokerId);
            ArgumentException.ThrowIfNullOrWhiteSpace(logDir);
        }

        var result = new Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>(assignments.Length);
        if (assignments.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach ((TopicPartitionReplica replica, string logDir) in assignments)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                replica.TopicPartition.Topic,
                replica.TopicPartition.Partition).ConfigureAwait(false);

            result[replica] = new AlterReplicaLogDirResultInfo
            {
                TopicPartitionReplica = replica,
                ErrorCode = GetAlterReplicaLogDirError(replica.TopicPartition, logDir)
            };
        }

        return result;
    }

    private ErrorCode GetAlterReplicaLogDirError(TopicPartition partition, string logDir)
    {
        // The broker checks the directory before the partition.
        if (!string.Equals(logDir, LogDir, StringComparison.Ordinal))
        {
            return ErrorCode.LogDirNotFound;
        }

        return _cluster.ContainsTopicPartition(partition)
            ? ErrorCode.None
            : ErrorCode.UnknownTopicOrPartition;
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>> DescribeReplicaLogDirsAsync(
        IEnumerable<TopicPartitionReplica> replicas,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replicas);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartitionReplica[] replicaList = replicas.ToArray();
        foreach (TopicPartitionReplica replica in replicaList)
        {
            ValidateTopicPartition(replica.TopicPartition);
            ArgumentOutOfRangeException.ThrowIfNegative(replica.BrokerId);
        }

        var result = new Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>(replicaList.Length);
        if (replicaList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (TopicPartitionReplica replica in replicaList)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                replica.TopicPartition.Topic,
                replica.TopicPartition.Partition).ConfigureAwait(false);

            bool exists = replica.BrokerId == 0 && _cluster.ContainsTopicPartition(replica.TopicPartition);
            result[replica] = new DescribeReplicaLogDirResultInfo
            {
                TopicPartitionReplica = replica,
                CurrentReplicaLogDir = exists ? LogDir : null,
                CurrentReplicaOffsetLag = exists ? 0 : -1,
                FutureReplicaOffsetLag = -1,
                ErrorCode = ErrorCode.None
            };
        }

        return result;
    }

    public ValueTask<IReadOnlyDictionary<string, StreamsGroupDescription>> DescribeStreamsGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        return DescribeStreamsGroupsAsync(groupIds, options: null, cancellationToken);
    }

    /// <summary>
    /// Describes streams groups. A missing group throws <see cref="GroupException"/> with
    /// <see cref="ErrorCode.GroupIdNotFound"/>. The in-memory cluster stores no topology descriptions, so a requested
    /// description reports <see cref="StreamsGroupTopologyDescriptionStatus.NotStored"/>. It has no broker task
    /// assignors either, so <see cref="StreamsGroupDescription.AssignorName"/> is null.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<string, StreamsGroupDescription>> DescribeStreamsGroupsAsync(
        IEnumerable<string> groupIds,
        DescribeStreamsGroupsOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] groups = groupIds.ToArray();
        ValidateNames(groups, nameof(groupIds), requireDistinct: true);
        if (groups.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < groups.Length; index++)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groups[index]).ConfigureAwait(false);
        }

        StreamsGroupTopologyDescriptionStatus topologyDescriptionStatus = options?.IncludeTopologyDescription == true
            ? StreamsGroupTopologyDescriptionStatus.NotStored
            : StreamsGroupTopologyDescriptionStatus.NotRequested;
        Dictionary<string, StreamsGroupDescription> result = groups.ToDictionary(
            groupId => groupId,
            groupId => _cluster.DescribeStreamsGroup(groupId, topologyDescriptionStatus),
            StringComparer.Ordinal);

        return result;
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListStreamsGroupsAsync(
        ListStreamsGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ListGroupsCoreAsync(options?.States, s_streamsGroupTypes, null, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, ShareGroupDescription>> DescribeShareGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] groups = groupIds.ToArray();
        ValidateNames(groups, nameof(groupIds), requireDistinct: true);
        if (groups.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < groups.Length; index++)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groups[index]).ConfigureAwait(false);
        }

        Dictionary<string, ShareGroupDescription> result = groups.ToDictionary(
            groupId => groupId,
            _cluster.DescribeShareGroup,
            StringComparer.Ordinal);

        return result;
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListShareGroupsAsync(
        ListShareGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ListGroupsCoreAsync(options?.States, s_shareGroupTypes, null, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, DeleteShareGroupResult>> DeleteShareGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] groupIdList = groupIds.ToArray();
        var uniqueGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string groupId in groupIdList)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            if (!uniqueGroupIds.Add(groupId))
            {
                throw new ArgumentException($"Share group ID '{groupId}' is duplicated.", nameof(groupIds));
            }
        }

        var results = new Dictionary<string, DeleteShareGroupResult>(groupIdList.Length, StringComparer.Ordinal);
        if (groupIdList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (string groupId in groupIdList)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
            results[groupId] = new DeleteShareGroupResult
            {
                GroupId = groupId,
                ErrorCode = _cluster.DeleteShareGroup(groupId)
            };
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<ShareGroupOffsetDescription>> DescribeShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartition>? partitions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        IReadOnlyDictionary<TopicPartition, long> groupOffsets = _cluster.GetShareGroupOffsets(groupId);
        TopicPartition[] targetPartitions = partitions?.ToArray() ?? groupOffsets.Keys.ToArray();
        foreach (TopicPartition partition in targetPartitions)
        {
            ValidateTopicPartition(partition);
        }

        if (targetPartitions.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        }

        for (int index = 0; index < targetPartitions.Length; index++)
        {
            TopicPartition partition = targetPartitions[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition,
                groupId).ConfigureAwait(false);
        }

        ShareGroupOffsetDescription[] result = targetPartitions.Length == 0
            ? Array.Empty<ShareGroupOffsetDescription>()
            : new ShareGroupOffsetDescription[targetPartitions.Length];
        for (int index = 0; index < targetPartitions.Length; index++)
        {
            TopicPartition partition = targetPartitions[index];
            result[index] = DescribeShareGroupOffset(
                partition,
                groupOffsets.TryGetValue(partition, out long offset) ? offset : null);
        }

        return result;
    }

    public async ValueTask AlterShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<ShareGroupOffsetAlteration> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(offsets);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        ShareGroupOffsetAlteration[] offsetList = offsets.ToArray();
        foreach (ShareGroupOffsetAlteration offset in offsetList)
        {
            ValidateTopicPartition(offset.TopicPartition);
            ArgumentOutOfRangeException.ThrowIfNegative(offset.StartOffset, nameof(offsets));
        }

        if (offsetList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        }

        GroupException? firstError = null;
        for (int index = 0; index < offsetList.Length; index++)
        {
            ShareGroupOffsetAlteration offset = offsetList[index];
            TopicPartition partition = offset.TopicPartition;
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition,
                groupId).ConfigureAwait(false);
            ErrorCode errorCode = _cluster.AlterShareGroupOffsetDetailed(groupId, offset);
            if (errorCode != ErrorCode.None && firstError is null)
            {
                firstError = new GroupException(errorCode,
                    $"AlterShareGroupOffsets failed for {partition.Topic}-{partition.Partition}: {errorCode}")
                {
                    GroupId = groupId
                };
            }
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }

    public async ValueTask DeleteShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<string> topics,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(topics);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var topicSet = topics.ToHashSet(StringComparer.Ordinal);
        foreach (string topic in topicSet)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        }

        if (topicSet.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken, groupId: groupId).ConfigureAwait(false);
        }

        GroupException? firstError = null;
        foreach (string topic in topicSet)
        {
            await ApplyAdminFaultAsync(cancellationToken, topic, groupId: groupId).ConfigureAwait(false);
            ErrorCode errorCode = _cluster.DeleteShareGroupOffsetsDetailed(groupId, topic);
            if (errorCode != ErrorCode.None && firstError is null)
            {
                firstError = new GroupException(errorCode,
                    $"DeleteShareGroupOffsets failed for topic '{topic}': {errorCode}")
                {
                    GroupId = groupId
                };
            }
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    private ValueTask ApplyAdminFaultAsync(
        CancellationToken cancellationToken,
        string? topic = null,
        int? partition = null,
        string? groupId = null)
    {
        return _cluster.FaultPlan.ApplyAsync(
            new KafkaFaultScope(KafkaFaultOperation.Admin, topic, partition, groupId),
            cancellationToken);
    }

    private ValueTask ApplyAdminResourceFaultAsync(
        ConfigResource resource,
        CancellationToken cancellationToken)
    {
        return resource.Type switch
        {
            ConfigResourceType.Topic =>
                ApplyAdminFaultAsync(cancellationToken, topic: resource.Name),
            ConfigResourceType.Group =>
                ApplyAdminFaultAsync(cancellationToken, groupId: resource.Name),
            _ => ApplyAdminFaultAsync(cancellationToken)
        };
    }

    private ValueTask ApplyAdminAclResourceFaultAsync(
        ResourceType resourceType,
        string? resourceName,
        CancellationToken cancellationToken)
    {
        return resourceType switch
        {
            ResourceType.Topic when !string.IsNullOrWhiteSpace(resourceName) =>
                ApplyAdminFaultAsync(cancellationToken, topic: resourceName),
            ResourceType.Group when !string.IsNullOrWhiteSpace(resourceName) =>
                ApplyAdminFaultAsync(cancellationToken, groupId: resourceName),
            _ => ApplyAdminFaultAsync(cancellationToken)
        };
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static void ValidateNames(
        IReadOnlyList<string> names,
        string parameterName,
        bool requireDistinct)
    {
        HashSet<string>? seen = requireDistinct && names.Count > 1
            ? new(StringComparer.Ordinal)
            : null;
        for (int index = 0; index < names.Count; index++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(names[index], parameterName);
            if (seen is not null && !seen.Add(names[index]))
            {
                throw new ArgumentException("Values must be unique.", parameterName);
            }
        }
    }

    private static void ValidateDistinct<T>(IReadOnlyList<T> values, string parameterName)
        where T : notnull
    {
        if (values.Count < 2)
        {
            return;
        }

        var seen = new HashSet<T>();
        for (int index = 0; index < values.Count; index++)
        {
            ArgumentNullException.ThrowIfNull(values[index], parameterName);
            if (!seen.Add(values[index]))
            {
                throw new ArgumentException("Values must be unique.", parameterName);
            }
        }
    }

    private static void ValidateConfigResources(
        IReadOnlyList<ConfigResource> resources,
        string parameterName,
        bool requireDistinct)
    {
        HashSet<ConfigResource>? seen = requireDistinct && resources.Count > 1 ? [] : null;
        for (int index = 0; index < resources.Count; index++)
        {
            ConfigResource resource = resources[index];
            ArgumentNullException.ThrowIfNull(resource, parameterName);
            ArgumentNullException.ThrowIfNull(resource.Name, parameterName);
            if (resource.Type is ConfigResourceType.Topic or ConfigResourceType.Group)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(resource.Name, parameterName);
            }

            if (seen is not null && !seen.Add(resource))
            {
                throw new ArgumentException("Values must be unique.", parameterName);
            }
        }
    }

    private static void ValidateTopicPartition(TopicPartition topicPartition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicPartition.Topic);
        ArgumentOutOfRangeException.ThrowIfNegative(topicPartition.Partition);
    }

    private static void ValidateRaftVoterEndpoints(IEnumerable<RaftVoterEndpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        int count = 0;
        foreach (RaftVoterEndpoint endpoint in endpoints)
        {
            count++;
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Host);
            if (endpoint.Port is < 0 or > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(endpoints), endpoint.Port, "Port must be between 0 and 65535.");
            }
        }

        if (count == 0)
        {
            throw new ArgumentException("At least one listener endpoint is required.", nameof(endpoints));
        }
    }

    private static void ValidateDelegationTokenDuration(TimeSpan? value, string parameterName)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Duration cannot be negative.");
        }
    }

    // A broker gets whole milliseconds and uses its default for a lifetime or renewal period of zero.
    private static TimeSpan DelegationTokenDurationOrDefault(TimeSpan? value)
    {
        return value is { } duration && duration >= TimeSpan.FromMilliseconds(1)
            ? duration
            : s_defaultDelegationTokenLifetime;
    }
}
