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
    private static readonly TimeSpan s_defaultDelegationTokenLifetime = TimeSpan.FromHours(24);

    internal Action<CancellationTokenSource>? ConfigureTimeoutSourceTestHook;

    private readonly InMemoryKafkaCluster _cluster;
    private readonly Dictionary<ClientQuotaEntity, Dictionary<string, double>> _clientQuotas = new();
    private readonly object _delegationTokenGate = new();
    private readonly Dictionary<string, DelegationToken> _delegationTokens = new(StringComparer.Ordinal);
    private readonly object _featureGate = new();
    private readonly Dictionary<string, FeatureVersionRange> _supportedFeatures;
    private readonly Dictionary<string, FeatureVersionRange> _finalizedFeatures = new(StringComparer.Ordinal);
    private long _finalizedFeaturesEpoch = -1;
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
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        return Array.Empty<ConfigResourceListing>();
    }

    public async ValueTask CreateTopicsAsync(
        IEnumerable<NewTopic> topics,
        CreateTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topics);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        List<Protocol.Messages.CreateTopicData> topicList = AdminClient.SnapshotDetailedTopics(topics);
        if (topicList.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var createdByRequest = new HashSet<string>(StringComparer.Ordinal);
        KafkaException? failure = null;
        for (int index = 0; index < topicList.Count; index++)
        {
            Protocol.Messages.CreateTopicData topic = topicList[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                topic: topic.Name).ConfigureAwait(false);

            ErrorCode error = _cluster.CreateTopicDetailed(topic, options?.ValidateOnly == true, createdByRequest);
            if (error != ErrorCode.None)
            {
                failure ??= new KafkaException(error, $"Topic '{topic.Name}' could not be created: {error}.");
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public async ValueTask DeleteTopicsAsync(
        IEnumerable<string> topicNames,
        DeleteTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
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
        }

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
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        return _cluster.TopicListings(options?.ListInternal == true);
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
            ControllerId = 0,
            Nodes =
            [
                new BrokerNode
                {
                    NodeId = 0,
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

        lock (_featureGate)
        {
            return new FeatureMetadata
            {
                FinalizedFeaturesEpoch = _finalizedFeaturesEpoch,
                SupportedFeatures = new Dictionary<string, FeatureVersionRange>(
                    _supportedFeatures,
                    StringComparer.Ordinal),
                FinalizedFeatures = new Dictionary<string, FeatureVersionRange>(
                    _finalizedFeatures,
                    StringComparer.Ordinal)
            };
        }
    }

    public async ValueTask<IReadOnlyDictionary<string, FeatureUpdateResultInfo>> UpdateFeaturesAsync(
        IReadOnlyDictionary<string, FeatureUpdate> updates,
        UpdateFeaturesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        KeyValuePair<string, FeatureUpdate>[] updateList = updates.ToArray();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        if (options?.ValidateOnly != true)
        {
            lock (_featureGate)
            {
                foreach (KeyValuePair<string, FeatureUpdate> update in updateList)
                {
                    _finalizedFeatures[update.Key] = new FeatureVersionRange(
                        update.Value.MaxVersionLevel,
                        update.Value.MaxVersionLevel);
                }

                _finalizedFeaturesEpoch++;
            }
        }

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

        var result = new Dictionary<TopicPartition, long>(offsetSnapshot.Count);
        if (offsetSnapshot.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach ((TopicPartition partition, long offset) in offsetSnapshot)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
            IReadOnlyDictionary<TopicPartition, long> deleted = _cluster.DeleteRecords(
                new Dictionary<TopicPartition, long>(1) { [partition] = offset });
            result[partition] = deleted[partition];
        }

        return result;
    }

    public async ValueTask CreatePartitionsAsync(
        IReadOnlyDictionary<string, int> newPartitionCounts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newPartitionCounts);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        KeyValuePair<string, int>[] partitionCounts = newPartitionCounts.ToArray();
        if (partitionCounts.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach ((string? topicName, int partitionCount) in partitionCounts)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
            ArgumentOutOfRangeException.ThrowIfLessThan(partitionCount, 1);
        }

        foreach ((string? topicName, int partitionCount) in partitionCounts)
        {
            await ApplyAdminFaultAsync(cancellationToken, topic: topicName).ConfigureAwait(false);
            _cluster.CreatePartitions(topicName, partitionCount);
        }
    }

    public async ValueTask AlterPartitionReassignmentsAsync(
        IReadOnlyDictionary<TopicPartition, Optional<NewPartitionReassignment>> reassignments,
        AlterPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reassignments);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        KeyValuePair<TopicPartition, Optional<NewPartitionReassignment>>[] reassignmentList = reassignments.ToArray();
        if (reassignmentList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach ((TopicPartition topicPartition, Optional<NewPartitionReassignment> reassignment) in reassignmentList)
        {
            ValidateTopicPartition(topicPartition);
            if (reassignment.HasValue)
            {
                foreach (int replica in reassignment.Value.TargetReplicas)
                {
                    ArgumentOutOfRangeException.ThrowIfNegative(replica);
                }
            }
        }

        foreach ((TopicPartition topicPartition, _) in reassignmentList)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                topicPartition.Topic,
                topicPartition.Partition).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, PartitionReassignment>> ListPartitionReassignmentsAsync(
        IEnumerable<TopicPartition>? partitions = null,
        ListPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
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
        TimeSpan lifetime = ValidateDelegationTokenDuration(
            maxLifetime,
            nameof(maxLifetime),
            s_defaultDelegationTokenLifetime);
        DelegationTokenPrincipal[] renewerList = renewers?.ToArray() ?? [];
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset maxTimestamp = now + lifetime;
        byte[] hmac = Guid.NewGuid().ToByteArray();
        var token = new DelegationToken
        {
            Owner = owner ?? new DelegationTokenPrincipal("User", "in-memory"),
            TokenRequester = new DelegationTokenPrincipal("User", "in-memory"),
            IssueTimestamp = now,
            ExpiryTimestamp = maxTimestamp,
            MaxTimestamp = maxTimestamp,
            TokenId = Guid.NewGuid().ToString("N"),
            Hmac = hmac,
            Renewers = renewerList
        };

        lock (_delegationTokenGate)
        {
            _delegationTokens[DelegationTokenKey(hmac)] = CloneDelegationToken(token);
        }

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
        TimeSpan period = ValidateDelegationTokenDuration(
            renewPeriod,
            nameof(renewPeriod),
            s_defaultDelegationTokenLifetime);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        string key = DelegationTokenKey(hmac);

        return UpdateDelegationTokenExpiry(key, period);
    }

    public async ValueTask<DateTimeOffset> ExpireDelegationTokenAsync(
        byte[] hmac,
        TimeSpan? expiryTimePeriod = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hmac);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        TimeSpan period = ValidateDelegationTokenDuration(
            expiryTimePeriod,
            nameof(expiryTimePeriod),
            TimeSpan.Zero);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        string key = DelegationTokenKey(hmac);

        return UpdateDelegationTokenExpiry(key, period);
    }

    public async ValueTask<IReadOnlyList<DelegationToken>> DescribeDelegationTokensAsync(
        IEnumerable<DelegationTokenPrincipal>? owners = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var ownerFilter = owners?.ToHashSet();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        lock (_delegationTokenGate)
        {
            IReadOnlyList<DelegationToken> tokens = _delegationTokens.Values
                .Where(token => ownerFilter is null || ownerFilter.Contains(token.Owner))
                .Select(token => CloneDelegationToken(token))
                .ToArray();

            return tokens;
        }
    }

    public async ValueTask<IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>>> DescribeConfigsAsync(
        IEnumerable<ConfigResource> resources,
        DescribeConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resources);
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
            ErrorCode error = _cluster.ReplaceConfigs(item.Resource, item.Changes, options?.ValidateOnly ?? false);
            if (error != ErrorCode.None)
            {
                failure ??= KafkaException.FromErrorCode(error, $"Failed to alter configs for {item.Resource}.");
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
            ErrorCode error = _cluster.IncrementallyAlterConfigs(item.Resource, item.Changes, options?.ValidateOnly ?? false);
            if (error != ErrorCode.None)
            {
                failure ??= KafkaException.FromErrorCode(error, $"Failed to incrementally alter configs for {item.Resource}.");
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

        for (int index = 0; index < partitionList.Length; index++)
        {
            TopicPartition partition = partitionList[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition,
                groupId).ConfigureAwait(false);
            if (!_cluster.DeleteGroupOffsets(groupId, [partition]))
            {
                throw new GroupException(
                    ErrorCode.GroupIdNotFound,
                    $"DeleteConsumerGroupOffsets failed for group '{groupId}': {ErrorCode.GroupIdNotFound}")
                {
                    GroupId = groupId
                };
            }
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> ListOffsetsAsync(
        IEnumerable<TopicPartitionOffsetSpec> specs,
        ListOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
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

        IsolationLevel isolationLevel = options?.IsolationLevel ?? IsolationLevel.ReadUncommitted;
        var result = new Dictionary<TopicPartition, ListOffsetsResultInfo>(specList.Length);
        foreach (TopicPartitionOffsetSpec spec in specList)
        {
            TopicPartition partition = spec.TopicPartition;
            InMemoryKafkaCluster.OffsetAndTimestamp found = spec.Spec switch
            {
                // Without tiered storage, the local log is the whole log.
                OffsetSpec.Earliest or OffsetSpec.EarliestLocal => _cluster.FindOffsetForTimestamp(
                    partition, TopicPartitionTimestamp.Earliest, isolationLevel),
                OffsetSpec.Latest => _cluster.FindOffsetForTimestamp(
                    partition, TopicPartitionTimestamp.Latest, isolationLevel),
                OffsetSpec.MaxTimestamp => _cluster.FindMaxTimestamp(partition, isolationLevel),
                OffsetSpec.Timestamp => _cluster.FindOffsetForTimestamp(
                    partition, spec.Timestamp ?? 0, isolationLevel),
                _ => InMemoryKafkaCluster.OffsetAndTimestamp.NotFound
            };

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
            partition => new ElectLeadersResultInfo
            {
                TopicPartition = partition,
                ErrorCode = ErrorCode.None
            });

        return result;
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
    }

    public async ValueTask<IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>>> DescribeClientQuotasAsync(
        ClientQuotaFilter filter,
        DescribeClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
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

        Dictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> result;
        lock (_clientQuotas)
        {
            result = _clientQuotas
                .Where(quota => MatchesClientQuotaFilter(quota.Key, filter))
                .ToDictionary(
                    quota => CloneClientQuotaEntity(quota.Key),
                    quota => (IReadOnlyDictionary<string, double>)new Dictionary<string, double>(quota.Value, StringComparer.Ordinal));
        }

        return result;
    }

    public async ValueTask AlterClientQuotasAsync(
        IEnumerable<ClientQuotaAlteration> alterations,
        AlterClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alterations);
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

        if (options?.ValidateOnly == true)
        {
            return;
        }

        lock (_clientQuotas)
        {
            foreach (ClientQuotaAlteration alteration in materialized)
            {
                ApplyClientQuotaAlteration(alteration);
            }
        }
    }

    public async ValueTask<ListTransactionsResult> ListTransactionsAsync(
        ListTransactionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return new ListTransactionsResult
        {
            UnknownStateFilters = [],
            Transactions = []
        };
    }

    public async ValueTask<IReadOnlyDictionary<string, TransactionDescription>> DescribeTransactionsAsync(
        IEnumerable<string> transactionalIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] ids = transactionalIds.ToArray();
        ValidateNames(ids, nameof(transactionalIds), requireDistinct: true);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, TransactionDescription> result = ids.ToDictionary(
            transactionalId => transactionalId,
            transactionalId => new TransactionDescription
            {
                TransactionalId = transactionalId,
                ErrorCode = ErrorCode.TransactionalIdNotFound,
                TransactionState = "Unknown",
                TransactionTimeoutMs = 0,
                TransactionStartTimeMs = -1,
                ProducerId = -1,
                ProducerEpoch = -1,
                CoordinatorId = 0,
                TopicPartitions = []
            },
            StringComparer.Ordinal);

        return result;
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo>> DescribeProducersAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[] partitionList = partitions.ToArray();
        for (int index = 0; index < partitionList.Length; index++)
        {
            ValidateTopicPartition(partitionList[index]);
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

        Dictionary<TopicPartition, DescribeProducersResultInfo> result = partitionList.ToDictionary(
                partition => partition,
                partition => new DescribeProducersResultInfo
                {
                    TopicPartition = partition,
                    ErrorCode = ErrorCode.None,
                    ActiveProducers = []
                });

        return result;
    }

    public async ValueTask<IReadOnlyDictionary<string, FenceProducersResultInfo>> FenceProducersAsync(
        IEnumerable<string> transactionalIds,
        FenceProducersOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] ids = transactionalIds.ToArray();
        ValidateNames(ids, nameof(transactionalIds), requireDistinct: true);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        Dictionary<string, FenceProducersResultInfo> result = ids.ToDictionary(
            transactionalId => transactionalId,
            transactionalId => new FenceProducersResultInfo
            {
                TransactionalId = transactionalId,
                ErrorCode = ErrorCode.TransactionalIdNotFound
            },
            StringComparer.Ordinal);

        return result;
    }

    public async ValueTask<ForceTerminateTransactionResultInfo> ForceTerminateTransactionAsync(
        string transactionalId,
        ForceTerminateTransactionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionalId);
        if (options?.TimeoutMs is { } timeoutMs)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return new ForceTerminateTransactionResultInfo
        {
            TransactionalId = transactionalId,
            ErrorCode = ErrorCode.TransactionalIdNotFound
        };
    }

    public async ValueTask<AbortTransactionResultInfo> AbortTransactionAsync(
        AbortTransactionSpec transaction,
        AbortTransactionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateTopicPartition(transaction.TopicPartition);
        await ApplyAdminFaultAsync(
            cancellationToken,
            transaction.TopicPartition.Topic,
            transaction.TopicPartition.Partition).ConfigureAwait(false);

        return new AbortTransactionResultInfo
        {
            TopicPartition = transaction.TopicPartition,
            ProducerId = transaction.ProducerId,
            ProducerEpoch = transaction.ProducerEpoch,
            CoordinatorEpoch = transaction.CoordinatorEpoch,
            ErrorCode = ErrorCode.None
        };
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

            Dictionary<TopicPartition, ReplicaLogDirInfo> replicas = targetPartitions.ToDictionary(
                partition => partition,
                partition =>
                {
                    WatermarkOffsets watermarks = _cluster.GetWatermarks(partition);
                    return new ReplicaLogDirInfo
                    {
                        Size = Math.Max(0, watermarks.High - watermarks.Low),
                        OffsetLag = 0,
                        IsFuture = false
                    };
                });

            result[brokerId] = new Dictionary<string, LogDirDescription>(StringComparer.Ordinal)
            {
                ["in-memory"] = new()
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

        foreach ((TopicPartitionReplica replica, _) in assignments)
        {
            await ApplyAdminFaultAsync(
                cancellationToken,
                replica.TopicPartition.Topic,
                replica.TopicPartition.Partition).ConfigureAwait(false);

            result[replica] = new AlterReplicaLogDirResultInfo
            {
                TopicPartitionReplica = replica,
                ErrorCode = ErrorCode.None
            };
        }

        return result;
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
                CurrentReplicaLogDir = exists ? "in-memory" : null,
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
    /// Describes streams groups. The in-memory cluster stores no topology descriptions, so a requested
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
            groupId => new StreamsGroupDescription
            {
                GroupId = groupId,
                GroupState = "Stable",
                Members = [],
                TopologyDescriptionStatus = topologyDescriptionStatus
            },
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

        var listedGroups = _cluster.ListShareGroups().ToDictionary(
            static group => group.GroupId,
            static group => group.HasActiveMembers,
            StringComparer.Ordinal);
        Dictionary<string, ShareGroupDescription> result = groups.ToDictionary(
            groupId => groupId,
            groupId => new ShareGroupDescription
            {
                GroupId = groupId,
                GroupState = listedGroups.TryGetValue(groupId, out bool hasActiveMembers) && !hasActiveMembers
                    ? "Empty"
                    : "Stable",
                Members = []
            },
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
            long offset = groupOffsets.GetValueOrDefault(partition);
            long high = _cluster.GetWatermarks(partition).High;
            result[index] = new ShareGroupOffsetDescription
            {
                TopicPartition = partition,
                StartOffset = offset,
                LeaderEpoch = 0,
                Lag = Math.Max(0, high - offset),
                ErrorCode = ErrorCode.None
            };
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

    private void ApplyClientQuotaAlteration(ClientQuotaAlteration alteration)
    {
        if (!_clientQuotas.TryGetValue(alteration.Entity, out Dictionary<string, double>? quotas))
        {
            if (alteration.Operations.All(operation => operation.Remove))
            {
                return;
            }

            quotas = new Dictionary<string, double>(StringComparer.Ordinal);
            _clientQuotas[CloneClientQuotaEntity(alteration.Entity)] = quotas;
        }

        foreach (ClientQuotaOperation operation in alteration.Operations)
        {
            if (operation.Remove)
            {
                quotas.Remove(operation.Key);
            }
            else
            {
                quotas[operation.Key] = operation.Value;
            }
        }

        if (quotas.Count == 0)
        {
            _clientQuotas.Remove(alteration.Entity);
        }
    }

    private static bool MatchesClientQuotaFilter(ClientQuotaEntity entity, ClientQuotaFilter filter)
    {
        if (filter.Strict && entity.Components.Count != filter.Components.Count)
        {
            return false;
        }

        return filter.Components.All(component => MatchesClientQuotaFilterComponent(entity, component));
    }

    private static bool MatchesClientQuotaFilterComponent(ClientQuotaEntity entity, ClientQuotaFilterComponent filterComponent)
    {
        return entity.Components.Any(component =>
            component.EntityType == filterComponent.EntityType &&
            filterComponent.MatchType switch
            {
                ClientQuotaMatchType.Exact => component.Name == filterComponent.Match,
                ClientQuotaMatchType.Default => component.Name is null,
                ClientQuotaMatchType.AnySpecified => component.Name is not null,
                _ => false
            });
    }

    private static ClientQuotaEntity CloneClientQuotaEntity(ClientQuotaEntity entity)
    {
        return new()
        {
            Components = entity.Components
                .Select(component => new ClientQuotaEntityComponent
                {
                    EntityType = component.EntityType,
                    Name = component.Name
                })
                .ToArray()
        };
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

    private static TimeSpan ValidateDelegationTokenDuration(
        TimeSpan? value,
        string parameterName,
        TimeSpan defaultValue)
    {
        if (value is null)
        {
            return defaultValue;
        }

        if (value.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Duration cannot be negative.");
        }

        return value.Value;
    }

    private DateTimeOffset UpdateDelegationTokenExpiry(string key, TimeSpan period)
    {
        lock (_delegationTokenGate)
        {
            if (!_delegationTokens.TryGetValue(key, out DelegationToken? token))
            {
                throw KafkaException.FromErrorCode(
                    ErrorCode.DelegationTokenNotFound,
                    "Delegation token was not found.");
            }

            DateTimeOffset expiry = DateTimeOffset.UtcNow + period;
            if (expiry > token.MaxTimestamp)
            {
                expiry = token.MaxTimestamp;
            }

            _delegationTokens[key] = CloneDelegationToken(token, expiry);
            return expiry;
        }
    }

    private static string DelegationTokenKey(byte[] hmac)
    {
        return Convert.ToBase64String(hmac);
    }

    private static DelegationToken CloneDelegationToken(
        DelegationToken token,
        DateTimeOffset? expiryTimestamp = null)
    {
        return new DelegationToken
        {
            Owner = token.Owner,
            TokenRequester = token.TokenRequester,
            IssueTimestamp = token.IssueTimestamp,
            ExpiryTimestamp = expiryTimestamp ?? token.ExpiryTimestamp,
            MaxTimestamp = token.MaxTimestamp,
            TokenId = token.TokenId,
            Hmac = token.Hmac.ToArray(),
            Renewers = token.Renewers.ToArray()
        };
    }
}
