using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Testing;

internal readonly record struct InMemoryShareGroupListing(
    string GroupId,
    bool HasActiveMembers);

/// <summary>
/// Shared in-memory topic, partition, offset, and group-offset store.
/// </summary>
public sealed partial class InMemoryKafkaCluster
{
    // DeleteRecords treats this offset as the current high watermark of the partition.
    private const long DeleteToHighWatermark = -1;

    private readonly object _gate = new();
    private readonly Dictionary<string, TopicState> _topics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<TopicPartition, TopicPartitionOffset>> _consumerGroupOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<TopicPartition, TopicPartitionOffset>> _shareGroupOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, ConsumerGroupMemberState>> _consumerGroupMembers = new(StringComparer.Ordinal);
    private Dictionary<(string GroupId, string InstanceId), string>? _staticConsumerGroupMembers;
    private readonly ConcurrentDictionary<string, int> _consumerGroupGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ShareGroupMemberRegistration>> _shareGroupMembers = new(StringComparer.Ordinal);
    // Epoch of each group that has had a member. Each join and leave raises it.
    private readonly Dictionary<string, int> _shareGroupEpochs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<TopicPartition, Dictionary<long, ShareRecordState>>> _shareRecords = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _produceFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<object, IInMemoryPreparedTransaction> _preparedTransactions = [];
    private readonly Dictionary<InMemoryTransactionMarker, HashSet<PartitionState>> _transactionPartitions = [];
    private readonly InMemoryKafkaClusterOptions _options;
    private TaskCompletionSource _recordsChanged = NewRecordsChangedSource();
    private long _topologyVersion;
    private long _nextProducerId;
    private long _nextShareAcquisitionId;
    private long _nextConsumerGroupRegistrationId;
    private TimeSpan _produceLatency;
    private int _nextConsumerGroupGeneration;
    private Dictionary<InMemoryTransactionMarker, Dictionary<string, InMemoryPendingGroupOffsets>>? _pendingConsumerGroupOffsets;
    private TaskCompletionSource? _groupOffsetsChanged;

    public InMemoryKafkaCluster()
        : this(new InMemoryKafkaClusterOptions(), new KafkaFaultPlan())
    {
    }

    public InMemoryKafkaCluster(InMemoryKafkaClusterOptions options)
        : this(options, new KafkaFaultPlan())
    {
    }

    public InMemoryKafkaCluster(IKafkaFaultPlan faultPlan)
        : this(new InMemoryKafkaClusterOptions(), faultPlan)
    {
    }

    public InMemoryKafkaCluster(InMemoryKafkaClusterOptions options, IKafkaFaultPlan faultPlan)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(faultPlan);
        ArgumentNullException.ThrowIfNull(options.SupportedFeatures);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DefaultPartitionCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DeliveryCountLimit, 1);
        _options = options;
        FaultPlan = faultPlan;
    }

    public InMemoryKafkaClusterOptions Options => _options;

    /// <summary>
    /// Gets the deterministic fault plan consumed by in-memory client operations.
    /// </summary>
    public IKafkaFaultPlan FaultPlan
    {
        get;
    }

    public TimeSpan ProduceLatency
    {
        get
        {
            lock (_gate)
            {
                return _produceLatency;
            }
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            lock (_gate)
            {
                _produceLatency = value;
            }
        }
    }

    public void FailProduces(string topic, Exception exception)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(exception);

        lock (_gate)
        {
            _produceFailures[topic] = exception;
        }
    }

    public bool ClearProduceFailure(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        lock (_gate)
        {
            return _produceFailures.Remove(topic);
        }
    }

    public void CreateTopic(string name, int partitionCount = 1, IReadOnlyDictionary<string, string>? configs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(partitionCount, 1);

        lock (_gate)
        {
            EnsureTopic(name, partitionCount, configs);
        }
    }

    public bool DeleteTopic(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        lock (_gate)
        {
            return DeleteTopicUnderLock(name);
        }
    }

    internal bool DeleteTopic(Guid topicId)
    {
        if (topicId == Guid.Empty)
        {
            return false;
        }

        lock (_gate)
        {
            string? topicName = null;
            foreach (TopicState topic in _topics.Values)
            {
                if (topic.TopicId == topicId)
                {
                    topicName = topic.Name;
                    break;
                }
            }

            return topicName is not null && DeleteTopicUnderLock(topicName);
        }
    }

    private bool DeleteTopicUnderLock(string name)
    {
        if (!_topics.Remove(name))
        {
            return false;
        }

        foreach (Dictionary<TopicPartition, Dictionary<long, ShareRecordState>> records in _shareRecords.Values)
        {
            RemoveTopicPartitions(records, name);
        }

        foreach (Dictionary<TopicPartition, TopicPartitionOffset> offsets in _shareGroupOffsets.Values)
        {
            RemoveTopicPartitions(offsets, name);
        }

        // Like a broker, keep a group whose last offset is removed here. It is still listed and described.
        foreach (Dictionary<TopicPartition, TopicPartitionOffset> offsets in _consumerGroupOffsets.Values)
        {
            RemoveTopicPartitions(offsets, name);
        }

        RemovePendingConsumerGroupOffsetsUnderLock(name);
        OnTopologyChangedUnderLock();
        return true;
    }

    private static void RemoveTopicPartitions<T>(Dictionary<TopicPartition, T> partitions, string topicName)
    {
        TopicPartition[] removed = partitions.Keys.Where(partition => StringComparer.Ordinal.Equals(partition.Topic, topicName)).ToArray();
        foreach (TopicPartition partition in removed)
        {
            partitions.Remove(partition);
        }
    }

    public IReadOnlyList<string> ListTopics()
    {
        lock (_gate)
        {
            return _topics.Keys.Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal long TopologyVersion => Volatile.Read(ref _topologyVersion);

    internal (long Version, (string Name, Guid Id, int PartitionCount)[] Topics) GetTopologySnapshot()
    {
        lock (_gate)
        {
            (string Name, Guid TopicId, int Count)[] topics = _topics.Values
                .Select(static topic => (topic.Name, topic.TopicId, topic.Partitions.Count))
                .ToArray();
            return (_topologyVersion, topics);
        }
    }

    private void OnTopologyChangedUnderLock()
    {
        Interlocked.Increment(ref _topologyVersion);
        _recordsChanged.TrySetResult();
    }

    public IReadOnlyList<TopicPartition> GetTopicPartitions(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        lock (_gate)
        {
            TopicState state = GetOrAutoCreateTopic(topic);
            return Enumerable.Range(0, state.Partitions.Count)
                .Select(partition => new TopicPartition(topic, partition))
                .ToArray();
        }
    }

    internal bool TryGetTopicPartitionCount(string topic, out int partitionCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        lock (_gate)
        {
            if (_topics.TryGetValue(topic, out TopicState? state))
            {
                partitionCount = state.Partitions.Count;
                return true;
            }

            partitionCount = 0;
            return false;
        }
    }

    internal bool ContainsTopicPartition(TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return ContainsTopicPartitionUnderLock(topicPartition);
        }
    }

    internal ErrorCode GetTopicPartitionError(TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return GetTopicPartitionErrorUnderLock(topicPartition);
        }
    }

    internal int RegisterConsumerGroupMember(
        string groupId,
        string memberId,
        IEnumerable<TopicPartition> subscribedPartitions,
        out long registrationId, string? groupInstanceId = null, long previousRegistrationId = 0,
        bool isManualAssignment = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentNullException.ThrowIfNull(subscribedPartitions);

        if (groupInstanceId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupInstanceId);
        }

        HashSet<TopicPartition> partitions = groupInstanceId is null
            ? new HashSet<TopicPartition>(subscribedPartitions)
            : new StaticMemberPartitions(subscribedPartitions, groupInstanceId);

        lock (_gate)
        {
            _removedConsumerGroupRegistrations.Remove(previousRegistrationId);
            if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
            {
                members = new Dictionary<string, ConsumerGroupMemberState>(StringComparer.Ordinal);
                _consumerGroupMembers[groupId] = members;
            }

            bool hasPreviousMember = members.TryGetValue(memberId, out ConsumerGroupMemberState replaced);
            Dictionary<TopicPartition, int> ownership = hasPreviousMember && replaced.RegistrationId == previousRegistrationId
                ? replaced.Ownership
                : new Dictionary<TopicPartition, int>();
            registrationId = ++_nextConsumerGroupRegistrationId;
            if (_staticConsumerGroupMembers is not null && hasPreviousMember &&
                replaced.GroupInstanceId is { } replacedInstance)
            {
                _staticConsumerGroupMembers.Remove((groupId, replacedInstance));
            }

            if (groupInstanceId is not null)
            {
                Dictionary<(string GroupId, string InstanceId), string> staticMembers = _staticConsumerGroupMembers ??= new();
                (string groupId, string groupInstanceId) identity = (groupId, groupInstanceId);
                ref string? previousMember = ref CollectionsMarshal.GetValueRefOrAddDefault(staticMembers, identity, out bool exists);
                if (exists)
                {
                    members.Remove(previousMember!);
                }

                previousMember = memberId;
            }

            members[memberId] = new ConsumerGroupMemberState(registrationId, partitions, ownership, isManualAssignment);
            int generation = ++_nextConsumerGroupGeneration;
            _consumerGroupGenerations[groupId] = generation;
            RefreshConsumerGroupOwnershipUnderLock(groupId);
            return generation;
        }
    }

    internal void UpdateConsumerGroupSubscription(
        string groupId,
        string memberId,
        long registrationId,
        IReadOnlySet<TopicPartition> subscribedPartitions)
    {
        lock (_gate)
        {
            // A metadata refresh must not rejoin a member removed or fenced by the admin client.
            if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) ||
                !members.TryGetValue(memberId, out ConsumerGroupMemberState member) ||
                member.RegistrationId != registrationId ||
                member.SubscribedPartitions.SetEquals(subscribedPartitions))
            {
                return;
            }

            member.SubscribedPartitions.Clear();
            member.SubscribedPartitions.UnionWith(subscribedPartitions);
            _consumerGroupGenerations[groupId] = ++_nextConsumerGroupGeneration;
            RefreshConsumerGroupOwnershipUnderLock(groupId);
        }
    }

    internal void UnregisterConsumerGroupMember(
        string groupId,
        string memberId,
        long registrationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        lock (_gate)
        {
            _removedConsumerGroupRegistrations.Remove(registrationId);
            if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
            {
                return;
            }

            if (!members.TryGetValue(memberId, out ConsumerGroupMemberState member) ||
                member.RegistrationId != registrationId)
            {
                return;
            }

            members.Remove(memberId);
            if (member.GroupInstanceId is { } instanceId)
            {
                _staticConsumerGroupMembers!.Remove((groupId, instanceId));
            }

            if (members.Count == 0)
            {
                _consumerGroupMembers.Remove(groupId);
                _consumerGroupGenerations[groupId] = 0;
                // Wake a removed consumer that waits for this member's identity to join again.
                _recordsChanged.TrySetResult();
            }
            else
            {
                _consumerGroupGenerations[groupId] = ++_nextConsumerGroupGeneration;
                RefreshConsumerGroupOwnershipUnderLock(groupId);
            }
        }
    }

    internal IReadOnlySet<TopicPartition> GetConsumerGroupAssignment(
        string groupId,
        string memberId,
        long registrationId,
        out int generation)
    {
        return GetConsumerGroupAssignment(groupId, memberId, registrationId, out generation, out _);
    }

    internal IReadOnlySet<TopicPartition> GetConsumerGroupAssignment(
        string groupId,
        string memberId,
        long registrationId,
        out int generation,
        out IReadOnlyDictionary<TopicPartition, int> ownership)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        lock (_gate)
        {
            if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) ||
                !members.TryGetValue(memberId, out ConsumerGroupMemberState member) ||
                member.RegistrationId != registrationId)
            {
                generation = -1;
                ownership = new Dictionary<TopicPartition, int>();
                return new HashSet<TopicPartition>();
            }

            generation = _consumerGroupGenerations.GetValueOrDefault(groupId);
            ownership = new Dictionary<TopicPartition, int>(member.Ownership);
            return member.Ownership.Keys.ToHashSet();
        }
    }

    internal int GetConsumerGroupGeneration(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        return _consumerGroupGenerations.TryGetValue(groupId, out int generation)
            ? generation
            : 0;
    }

    public IReadOnlyList<InMemoryRecord> ReadRecords(string topic, int partition = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentOutOfRangeException.ThrowIfLessThan(partition, 0);

        lock (_gate)
        {
            TopicState state = GetOrAutoCreateTopic(topic);
            PartitionState partitionState = GetPartitionForRead(state, partition);
            var visible = new List<InMemoryRecord>(partitionState.Records.Count);
            foreach (InMemoryRecord record in partitionState.Records)
            {
                if (record.Offset >= partitionState.FirstUnstableOffset)
                {
                    break;
                }

                if (IsRecordVisibleUnderLock(record))
                {
                    visible.Add(CloneRecord(record));
                }
            }

            return visible;
        }
    }

    /// <summary>
    /// Looks up the topic of a fire-and-forget record, creating it when the cluster allows that.
    /// Returns false for an invalid name, which the append reports, and for a topic with a failure
    /// from <c>FailProduces</c>, which takes precedence as it does in <see cref="AppendAsync"/>.
    /// </summary>
    internal bool IsTopicMissingForFire(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return false;
        }

        lock (_gate)
        {
            return !_produceFailures.ContainsKey(topic) &&
                   GetOrAutoCreateTopicUnderLock(topic, out _) == ErrorCode.UnknownTopicOrPartition;
        }
    }

    internal ValueTask<RecordMetadata> AppendAsync(
        string topic,
        int? partition,
        byte[] key,
        bool isKeyNull,
        byte[] value,
        bool isValueNull,
        Header[]? headers,
        DateTimeOffset timestamp,
        string? transactionalId,
        int maxRequestSize,
        CancellationToken cancellationToken,
        KafkaFaultOperation faultOperation = KafkaFaultOperation.Produce,
        InMemoryTransactionMarker? transactionMarker = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();

        TimeSpan latency;
        Exception? failure;
        TaskCompletionSource? signal = null;
        RecordMetadata metadata = default;
        bool hasMatchingFault = FaultPlan is not KafkaFaultPlan indexedPlan ||
                               indexedPlan.HasPotentialProduceMatch(faultOperation, topic);
        ErrorCode topicError = ErrorCode.None;
        lock (_gate)
        {
            failure = _produceFailures.GetValueOrDefault(topic);
            latency = _produceLatency;
            if (latency == TimeSpan.Zero && failure is null && !hasMatchingFault)
            {
                topicError = GetOrAutoCreateTopicUnderLock(topic, out TopicState? state);
                if (state is not null)
                {
                    int selectedPartition = SelectPartition(state, partition, key, isKeyNull);
                    ThrowIfRequestTooLarge(
                        topic, selectedPartition, key, isKeyNull, value, isValueNull, headers, transactionalId, maxRequestSize);
                    metadata = AppendRecordUnderLock(
                        topic,
                        state,
                        selectedPartition,
                        key,
                        isKeyNull,
                        value,
                        isValueNull,
                        headers,
                        timestamp,
                        transactionMarker,
                        out signal);
                }
            }
        }

        if (topicError != ErrorCode.None)
        {
            return ValueTask.FromException<RecordMetadata>(CreateTopicProduceException(topic, topicError));
        }

        if (signal is not null)
        {
            signal.TrySetResult();
            return new ValueTask<RecordMetadata>(metadata);
        }

        return AppendSlowAsync(
            topic,
            partition,
            key,
            isKeyNull,
            value,
            isValueNull,
            headers,
            timestamp,
            transactionalId,
            maxRequestSize,
            faultOperation,
            transactionMarker,
            latency,
            failure,
            cancellationToken);
    }

    private async ValueTask<RecordMetadata> AppendSlowAsync(
        string topic,
        int? partition,
        byte[] key,
        bool isKeyNull,
        byte[] value,
        bool isValueNull,
        Header[]? headers,
        DateTimeOffset timestamp,
        string? transactionalId,
        int maxRequestSize,
        KafkaFaultOperation faultOperation,
        InMemoryTransactionMarker? transactionMarker,
        TimeSpan latency,
        Exception? failure,
        CancellationToken cancellationToken)
    {
        if (latency > TimeSpan.Zero)
        {
            await Task.Delay(latency, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (failure is not null)
        {
            throw failure;
        }

        TopicState? selectedTopic;
        int selectedPartition;
        lock (_gate)
        {
            ErrorCode topicError = GetOrAutoCreateTopicUnderLock(topic, out selectedTopic);
            if (selectedTopic is null)
            {
                throw CreateTopicProduceException(topic, topicError);
            }

            selectedPartition = SelectPartition(selectedTopic, partition, key, isKeyNull);
            ThrowIfRequestTooLarge(
                topic, selectedPartition, key, isKeyNull, value, isValueNull, headers, transactionalId, maxRequestSize);
        }

        await FaultPlan.ApplyAsync(
            new KafkaFaultScope(faultOperation, topic, selectedPartition),
            cancellationToken).ConfigureAwait(false);

        TaskCompletionSource signal;
        RecordMetadata metadata;
        lock (_gate)
        {
            if (!_topics.TryGetValue(topic, out TopicState? state) ||
                !ReferenceEquals(state, selectedTopic) ||
                (uint)selectedPartition >= (uint)state.Partitions.Count)
            {
                throw new ProduceException(
                    ErrorCode.UnknownTopicOrPartition,
                    $"Topic '{topic}' changed while the produce operation was paused.")
                {
                    Topic = topic,
                    Partition = selectedPartition
                };
            }

            metadata = AppendRecordUnderLock(
                topic,
                state,
                selectedPartition,
                key,
                isKeyNull,
                value,
                isValueNull,
                headers,
                timestamp,
                transactionMarker,
                out signal);
        }

        signal.TrySetResult();
        return metadata;
    }

    private RecordMetadata AppendRecordUnderLock(
        string topic,
        TopicState state,
        int selectedPartition,
        byte[] key,
        bool isKeyNull,
        byte[] value,
        bool isValueNull,
        Header[]? headers,
        DateTimeOffset timestamp,
        InMemoryTransactionMarker? transactionMarker,
        out TaskCompletionSource signal)
    {
        PartitionState partitionState = state.Partitions[selectedPartition];
        if (transactionMarker is not null)
        {
            ThrowIfProduceFencedUnderLock(transactionMarker, partitionState, topic, selectedPartition);
        }

        if (transactionMarker is { State: not InMemoryTransactionState.Ongoing })
        {
            throw new InvalidOperationException(
                "The in-memory transaction completed while the produce operation was paused.");
        }

        if (transactionMarker is not null)
        {
            // The broker adds the partition to the transaction before it validates the record, so a rejected
            // record also gets a marker when the transaction ends.
            JoinTransactionUnderLock(transactionMarker, new TopicPartition(topic, selectedPartition));
            if (!_transactionPartitions.TryGetValue(transactionMarker, out HashSet<PartitionState>? transactionPartitions))
            {
                transactionPartitions = [];
                _transactionPartitions.Add(transactionMarker, transactionPartitions);
            }

            transactionPartitions.Add(partitionState);
        }

        ErrorCode recordError = ValidateRecord(state, key, isKeyNull, value, isValueNull, headers);
        if (recordError != ErrorCode.None)
        {
            throw CreateRejectedRecordException(recordError, topic, selectedPartition);
        }

        long offset = partitionState.HighWatermark;
        TimestampType timestampType = state.TimestampType;
        if (timestampType == TimestampType.LogAppendTime)
        {
            // Kafka stores append times in whole milliseconds, and the metadata reports the stored time.
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        long timestampMs = timestamp.ToUnixTimeMilliseconds();
        InMemoryPartitionTransaction? partitionTransaction = transactionMarker is null
            ? null
            : partitionState.JoinTransaction(transactionMarker, offset, timestampMs);

        var record = new InMemoryRecord
        {
            Topic = topic,
            Partition = selectedPartition,
            Offset = offset,
            Key = key,
            IsKeyNull = isKeyNull,
            Value = value,
            IsValueNull = isValueNull,
            Headers = CopyHeaders(headers),
            TimestampMs = timestampMs,
            TimestampType = timestampType,
            Transaction = partitionTransaction
        };

        partitionState.Append(record);
        signal = _recordsChanged;
        return new RecordMetadata
        {
            Topic = topic,
            Partition = selectedPartition,
            Offset = offset,
            Timestamp = timestamp,
            KeySize = isKeyNull ? 0 : key.Length,
            ValueSize = isValueNull ? 0 : value.Length
        };
    }

    internal bool TryRead(TopicPartition topicPartition, long offset, out InMemoryRecord record)
    {
        return TryRead(topicPartition, offset, IsolationLevel.ReadCommitted, borrowStoredRecord: false, out record, out _);
    }

    internal bool TryRead(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        out InMemoryRecord record)
    {
        return TryRead(topicPartition, offset, isolationLevel, borrowStoredRecord: false, out record, out _);
    }

    internal bool TryRead(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        bool borrowStoredRecord,
        out InMemoryRecord record)
    {
        return TryRead(topicPartition, offset, isolationLevel, borrowStoredRecord, out record, out _);
    }

    internal bool TryRead(
        TopicPartition topicPartition,
        long offset,
        out InMemoryRecord record,
        out bool blockedByOngoingTransaction)
    {
        return TryRead(
            topicPartition,
            offset,
            IsolationLevel.ReadCommitted,
            borrowStoredRecord: false,
            out record,
            out blockedByOngoingTransaction);
    }

    internal bool TryRead(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        bool borrowStoredRecord,
        out InMemoryRecord record,
        out bool blockedByOngoingTransaction)
    {
        return TryRead(
            topicPartition,
            offset,
            isolationLevel,
            borrowStoredRecord,
            out record,
            out blockedByOngoingTransaction,
            out _);
    }

    internal bool TryRead(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        bool borrowStoredRecord,
        out InMemoryRecord record,
        out bool blockedByOngoingTransaction,
        out long nextReadableOffset)
    {
        lock (_gate)
        {
            if (!TryReadRecordUnderLock(
                    topicPartition,
                    offset,
                    isolationLevel,
                    out InMemoryRecord candidate,
                    out blockedByOngoingTransaction))
            {
                record = null!;
                nextReadableOffset = GetReadEndOffsetUnderLock(topicPartition, isolationLevel, offset);
                return false;
            }

            record = borrowStoredRecord ? candidate : CloneRecord(candidate);
            nextReadableOffset = candidate.Offset;
            return true;
        }
    }

    /// <summary>
    /// Appends every record readable from <paramref name="offset"/> onward, in one pass under one
    /// lock. Matches repeated <see cref="TryRead(TopicPartition, long, IsolationLevel, bool, out InMemoryRecord, out bool, out long)"/>
    /// calls: hidden records are skipped and read-committed reads stop at the first unstable offset.
    /// </summary>
    internal void ReadRecordsFrom(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        bool borrowStoredRecords,
        List<InMemoryRecord> destination)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
                (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
            {
                return;
            }

            PartitionState partition = topic.Partitions[topicPartition.Partition];
            foreach (InMemoryRecord candidate in partition.Records)
            {
                if (isolationLevel == IsolationLevel.ReadCommitted &&
                    candidate.Offset >= partition.FirstUnstableOffset)
                {
                    return;
                }

                if (candidate.Offset < offset ||
                    isolationLevel == IsolationLevel.ReadCommitted && !IsRecordVisibleUnderLock(candidate))
                {
                    continue;
                }

                destination.Add(borrowStoredRecords ? candidate : CloneRecord(candidate));
            }
        }
    }

    private long GetReadEndOffsetUnderLock(
        TopicPartition topicPartition,
        IsolationLevel isolationLevel,
        long fallbackOffset)
    {
        if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic)
            || (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
        {
            return fallbackOffset;
        }

        PartitionState partition = topic.Partitions[topicPartition.Partition];
        return isolationLevel == IsolationLevel.ReadCommitted
            && partition.FirstUnstableOffset != long.MaxValue
                ? Math.Min(partition.HighWatermark, partition.FirstUnstableOffset)
                : partition.HighWatermark;
    }

    internal bool TryAcquireShareRecord(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        TopicPartition topicPartition,
        long offset,
        out InMemoryRecord record,
        out int deliveryCount)
    {
        lock (_gate)
        {
            if (!TryAcquireShareRecordUnderLock(groupId, memberId, registration, topicPartition, offset, out record, out ShareRecordState state))
            {
                deliveryCount = 0;
                return false;
            }

            deliveryCount = ++state.DeliveryCount;
            return true;
        }
    }

    internal bool TryAcquireShareRecordForFault(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        TopicPartition topicPartition,
        long offset,
        out InMemoryRecord record)
    {
        lock (_gate)
        {
            return TryAcquireShareRecordUnderLock(groupId, memberId, registration, topicPartition, offset, out record, out _);
        }
    }

    private bool TryAcquireShareRecordUnderLock(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        TopicPartition topicPartition,
        long offset,
        out InMemoryRecord record,
        out ShareRecordState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        record = null!;
        state = null!;
        if (!registration.IsActive ||
            !_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
            (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
        {
            return false;
        }

        offset = Math.Max(offset, GetOrInitializeShareOffsetUnderLock(groupId, topicPartition));
        PartitionState partition = topic.Partitions[topicPartition.Partition];
        Dictionary<long, ShareRecordState> records = GetShareRecordPartition(groupId, topicPartition, create: true)!;
        IsolationLevel isolationLevel = GetShareIsolationUnderLock(groupId);
        // Not foreach: a dead-letter write can append to this partition.
        for (int index = 0; index < partition.Records.Count; index++)
        {
            InMemoryRecord candidate = partition.Records[index];
            if (isolationLevel == IsolationLevel.ReadCommitted &&
                candidate.Offset >= partition.FirstUnstableOffset)
            {
                break;
            }

            if (candidate.Offset < offset ||
                (isolationLevel == IsolationLevel.ReadCommitted && !IsRecordVisibleUnderLock(candidate)))
            {
                continue;
            }

            if (!records.TryGetValue(candidate.Offset, out ShareRecordState? candidateState))
            {
                candidateState = new ShareRecordState();
                records.Add(candidate.Offset, candidateState);
            }

            if (candidateState.Archived || candidateState.Registration is { IsActive: true })
            {
                continue;
            }

            // An inactive member's lease is available to every member, including a different ID.
            if (candidateState.DeliveryCount >= _options.DeliveryCountLimit)
            {
                candidateState.Registration = null;
                candidateState.Archived = true;
                AppendShareDeadLetterRecordUnderLock(groupId, candidate, candidateState.DeliveryCount, DeliveryLimitReason);
                AdvanceShareStartOffsetUnderLock(groupId, topicPartition, records);
                offset = Math.Max(offset, GetCommittedShareOffset(groupId, topicPartition) ?? offset);
                continue;
            }

            candidateState.Registration = registration;
            // Fence delayed work even when a topic or lease is recreated under the same member.
            candidateState.AcquisitionId = ++_nextShareAcquisitionId;
            state = candidateState;
            record = CloneRecord(candidate, candidateState.AcquisitionId);
            return true;
        }

        return false;
    }

    internal bool TryCompleteShareRecordAcquisition(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        TopicPartition topicPartition,
        InMemoryRecord record,
        out int deliveryCount)
    {
        lock (_gate)
        {
            Dictionary<long, ShareRecordState>? records = GetShareRecordPartition(groupId, topicPartition, create: false);
            if (!registration.IsActive || records is null ||
                !records.TryGetValue(record.Offset, out ShareRecordState? state) ||
                !OwnsShareRecord(state, memberId, registration, record.ShareAcquisitionId))
            {
                deliveryCount = 0;
                return false;
            }

            deliveryCount = ++state.DeliveryCount;
            return true;
        }
    }

    internal void ReleaseShareRecords(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        IEnumerable<InMemoryRecord> records)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentNullException.ThrowIfNull(records);
        lock (_gate)
        {
            HashSet<TopicPartition>? archivedPartitions = null;
            foreach (InMemoryRecord record in records)
            {
                if (CompleteShareRecordUnderLock(groupId, memberId, registration, record, AcknowledgeType.Release))
                {
                    (archivedPartitions ??= []).Add(new TopicPartition(record.Topic, record.Partition));
                }
            }

            AdvanceShareStartOffsetsUnderLock(groupId, archivedPartitions);
        }
    }

    internal void CompleteShareRecords(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        InMemoryShareRecordCompletion[] records,
        int recordCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentOutOfRangeException.ThrowIfNegative(recordCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recordCount, records.Length);

        lock (_gate)
        {
            HashSet<TopicPartition>? archivedPartitions = null;
            for (int index = 0; index < recordCount; index++)
            {
                InMemoryShareRecordCompletion record = records[index];
                if (CompleteShareRecordUnderLock(groupId, memberId, registration, record.Record, record.Type))
                {
                    (archivedPartitions ??= []).Add(new TopicPartition(record.Record.Topic, record.Record.Partition));
                }
            }

            AdvanceShareStartOffsetsUnderLock(groupId, archivedPartitions);
        }
    }

    private void AdvanceShareStartOffsetsUnderLock(string groupId, HashSet<TopicPartition>? partitions)
    {
        if (partitions is null)
        {
            return;
        }

        foreach (TopicPartition partition in partitions)
        {
            AdvanceShareStartOffsetUnderLock(groupId, partition, GetShareRecordPartition(groupId, partition, create: false)!);
        }
    }

    private bool CompleteShareRecordUnderLock(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        InMemoryRecord record,
        AcknowledgeType type)
    {
        var partition = new TopicPartition(record.Topic, record.Partition);
        Dictionary<long, ShareRecordState>? records = GetShareRecordPartition(groupId, partition, create: false);
        if (records is null || !records.TryGetValue(record.Offset, out ShareRecordState? state) ||
            !OwnsShareRecord(state, memberId, registration, record.ShareAcquisitionId))
        {
            return false;
        }

        // Renewal keeps the current acquisition, including at the delivery count limit.
        if (type == AcknowledgeType.Renew)
        {
            return false;
        }

        state.Registration = null;
        state.Archived = type is AcknowledgeType.Accept or AcknowledgeType.Reject ||
                         state.DeliveryCount >= _options.DeliveryCountLimit;
        if (state.Archived && type != AcknowledgeType.Accept)
        {
            AppendShareDeadLetterRecordUnderLock(
                groupId,
                record,
                state.DeliveryCount,
                type == AcknowledgeType.Reject ? RejectedReason : DeliveryLimitReason);
        }

        return state.Archived;
    }

    internal bool IsCurrentShareRecord(
        string groupId,
        ShareGroupMemberRegistration registration,
        InMemoryRecord record)
    {
        lock (_gate)
        {
            var partition = new TopicPartition(record.Topic, record.Partition);
            Dictionary<long, ShareRecordState>? records = GetShareRecordPartition(groupId, partition, create: false);
            return registration.IsActive && records is not null &&
                   records.TryGetValue(record.Offset, out ShareRecordState? state) &&
                   OwnsShareRecord(state, registration.MemberId, registration, record.ShareAcquisitionId);
        }
    }

    private static bool OwnsShareRecord(
        ShareRecordState state,
        string memberId,
        ShareGroupMemberRegistration registration,
        long acquisitionId)
    {
        return state.AcquisitionId == acquisitionId &&
        ReferenceEquals(state.Registration, registration) &&
        StringComparer.Ordinal.Equals(registration.MemberId, memberId);
    }

    internal string? GetTopicName(Guid topicId)
    {
        if (topicId == Guid.Empty)
        {
            return null;
        }

        lock (_gate)
        {
            foreach (TopicState topic in _topics.Values)
            {
                if (topic.TopicId == topicId)
                {
                    return topic.Name;
                }
            }
        }

        return null;
    }

    internal void RollbackShareRecordAcquisition(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration,
        TopicPartition topicPartition,
        InMemoryRecord record)
    {
        lock (_gate)
        {
            Dictionary<long, ShareRecordState>? records = GetShareRecordPartition(groupId, topicPartition, create: false);
            if (records is not null && records.TryGetValue(record.Offset, out ShareRecordState? state) &&
                OwnsShareRecord(state, memberId, registration, record.ShareAcquisitionId))
            {
                state.Registration = null;
            }
        }
    }

    internal async Task WaitForRecordsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task task;
        lock (_gate)
        {
            task = _recordsChanged.Task;
            if (task.IsCompleted)
            {
                _recordsChanged = NewRecordsChangedSource();
            }
        }

        if (timeout == Timeout.InfiniteTimeSpan)
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    internal Task ObserveRecordsChanged()
    {
        lock (_gate)
        {
            Task task = _recordsChanged.Task;
            if (task.IsCompleted)
            {
                _recordsChanged = NewRecordsChangedSource();
            }

            return task;
        }
    }

    internal void SignalRecordsChanged()
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            signal = _recordsChanged;
        }

        signal.TrySetResult();
    }

    internal WatermarkOffsets GetWatermarks(TopicPartition topicPartition)
    {
        return GetWatermarks(topicPartition, IsolationLevel.ReadUncommitted);
    }

    internal WatermarkOffsets GetWatermarks(
        TopicPartition topicPartition,
        IsolationLevel isolationLevel)
    {
        return TryGetWatermarks(topicPartition, isolationLevel, out WatermarkOffsets watermarks)
            ? watermarks
            : new WatermarkOffsets(0, 0);
    }

    internal bool TryGetWatermarks(
        TopicPartition topicPartition,
        IsolationLevel isolationLevel,
        out WatermarkOffsets watermarks)
    {
        lock (_gate)
        {
            if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
                (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
            {
                watermarks = default;
                return false;
            }

            PartitionState partition = topic.Partitions[topicPartition.Partition];
            long highWatermark = isolationLevel == IsolationLevel.ReadCommitted
                && partition.FirstUnstableOffset != long.MaxValue
                    ? Math.Min(partition.HighWatermark, partition.FirstUnstableOffset)
                    : partition.HighWatermark;
            // Deletion can move the log start past an open transaction's first offset.
            watermarks = new WatermarkOffsets(
                partition.LogStartOffset,
                Math.Max(partition.LogStartOffset, highWatermark));
            return true;
        }
    }

    /// <summary>
    /// Creates the error that the real clients report when metadata has no leader for a partition,
    /// which includes a missing topic and a partition number that is too high.
    /// </summary>
    internal static KafkaException CreateNoLeaderException(TopicPartition topicPartition)
    {
        return new KafkaException(
            ErrorCode.LeaderNotAvailable,
            $"No leader available for {topicPartition.Topic}-{topicPartition.Partition}");
    }

    internal long GetOffsetForTimestamp(
        TopicPartition topicPartition,
        long timestamp,
        IsolationLevel isolationLevel = IsolationLevel.ReadUncommitted)
    {
        return FindOffsetForTimestamp(topicPartition, timestamp, isolationLevel).Offset;
    }

    internal long? GetCommittedOffset(string groupId, TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets) &&
                   offsets.TryGetValue(topicPartition, out TopicPartitionOffset offset)
                ? offset.Offset
                : null;
        }
    }

    internal TopicPartitionOffset? GetCommittedOffsetInfo(
        string groupId,
        TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets) &&
                   offsets.TryGetValue(topicPartition, out TopicPartitionOffset offset)
                ? offset
                : null;
        }
    }

    internal IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> GetCommittedOffsets(
        string groupId,
        IReadOnlyCollection<TopicPartition> partitions)
    {
        lock (_gate)
        {
            var result = new Dictionary<TopicPartition, TopicPartitionOffset>(partitions.Count);
            if (!_consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets))
            {
                return result;
            }

            foreach (TopicPartition partition in partitions)
            {
                if (offsets.TryGetValue(partition, out TopicPartitionOffset offset))
                {
                    result[partition] = offset;
                }
            }

            return result;
        }
    }

    internal void CommitOffsets(string groupId, IEnumerable<TopicPartitionOffset> offsets)
    {
        lock (_gate)
        {
            CommitOffsetsUnderLock(groupId, offsets);
        }
    }

    internal long? GetCommittedShareOffset(string groupId, TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return _shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets) &&
                   offsets.TryGetValue(topicPartition, out TopicPartitionOffset offset)
                ? offset.Offset
                : null;
        }
    }

    internal void CommitShareOffsets(string groupId, IEnumerable<TopicPartitionOffset> offsets)
    {
        lock (_gate)
        {
            ErrorCode errorCode = GetShareGroupMutationErrorUnderLock(groupId, allowMissing: true);
            if (errorCode != ErrorCode.None)
            {
                throw new KafkaException(errorCode, $"Share group '{groupId}' must be empty before altering offsets.");
            }

            CommitShareOffsetsUnderLock(groupId, offsets);
        }
    }

    /// <inheritdoc cref="CommitOffsets(string, IReadOnlyList{TopicPartitionOffset}, int, OffsetCommitter)"/>
    internal KafkaException? CommitOffsets(string groupId, IReadOnlyList<TopicPartitionOffset> offsets, OffsetCommitter committer = default)
    {
        return CommitOffsets(groupId, offsets, offsets.Count, committer);
    }

    /// <summary>
    /// Commits the first <paramref name="count"/> offsets. Returns the error that the real consumer reports, or null.
    /// A missing topic rejects the whole commit. A missing partition rejects only its own offset. The
    /// group can also reject the commit because of its <paramref name="committer"/>.
    /// </summary>
    internal KafkaException? CommitOffsets(
        string groupId,
        IReadOnlyList<TopicPartitionOffset> offsets,
        int count,
        OffsetCommitter committer)
    {
        lock (_gate)
        {
            TopicPartitionOffset? missingPartition = null;
            int existingCount = 0;
            for (int index = 0; index < count; index++)
            {
                TopicPartitionOffset offset = offsets[index];
                ErrorCode error = GetTopicPartitionErrorUnderLock(new TopicPartition(offset.Topic, offset.Partition));
                if (error == ErrorCode.UnknownTopicId)
                {
                    // The real consumer sends topic IDs, so it fails before it sends the request.
                    return CreateMissingTopicIdException("OffsetCommit", offset.Topic);
                }

                if (error == ErrorCode.None)
                {
                    existingCount++;
                }
                else
                {
                    missingPartition ??= offset;
                }
            }

            bool isRejected = !AcceptsOffsetCommitUnderLock(groupId, committer);
            if (!isRejected && existingCount != 0)
            {
                Dictionary<TopicPartition, TopicPartitionOffset> groupOffsets = GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
                for (int index = 0; index < count; index++)
                {
                    TopicPartitionOffset offset = offsets[index];
                    var partition = new TopicPartition(offset.Topic, offset.Partition);
                    if (missingPartition is null || ContainsTopicPartitionUnderLock(partition))
                    {
                        StoreConsumerGroupOffsetUnderLock(groupId, groupOffsets, offset);
                    }
                }
            }

            // The broker checks the partitions before the membership.
            if (missingPartition is { } missing)
            {
                return CreateCommitException(groupId, missing, ErrorCode.UnknownTopicOrPartition);
            }

            return isRejected && count != 0
                ? CreateCommitException(groupId, offsets[0], ErrorCode.UnknownMemberId)
                : null;
        }
    }

    internal bool IsConsumerGroupMember(string groupId, string memberId, long registrationId)
    {
        lock (_gate)
        {
            return IsConsumerGroupMemberUnderLock(groupId, memberId, registrationId);
        }
    }

    private bool IsConsumerGroupMemberUnderLock(string groupId, string memberId, long registrationId)
    {
        return _consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) &&
               members.TryGetValue(memberId, out ConsumerGroupMemberState member) &&
               member.RegistrationId == registrationId;
    }

    // A member that was removed cannot commit even when the group is empty. A consumer that does not
    // use the group's membership can commit only then.
    private bool AcceptsOffsetCommitUnderLock(string groupId, OffsetCommitter committer)
    {
        return committer.Kind switch
        {
            OffsetCommitterKind.Unchecked => true,
            OffsetCommitterKind.Member =>
                IsConsumerGroupMemberUnderLock(groupId, committer.MemberId!, committer.RegistrationId),
            _ => !HasConsumerGroupMembersUnderLock(groupId)
        };
    }

    /// <summary>
    /// Creates the error that the real consumer reports when a group request needs the ID of a topic that does not exist.
    /// </summary>
    internal static KafkaException CreateMissingTopicIdException(string operation, string topic)
    {
        return new KafkaException(
            ErrorCode.UnknownTopicId,
            $"{operation} requires a topic ID for '{topic}', but the topic does not exist");
    }

    internal static GroupException CreateCommitException(string groupId, TopicPartitionOffset offset, ErrorCode error)
    {
        return new GroupException(error, $"OffsetCommit failed for {offset.Topic}-{offset.Partition}: {error}")
        {
            GroupId = groupId
        };
    }

    private bool HasConsumerGroupMembersUnderLock(string groupId)
    {
        return _consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) &&
               members.Count != 0;
    }

    internal IReadOnlyDictionary<TopicPartition, long> GetGroupOffsets(string groupId)
    {
        lock (_gate)
        {
            return _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets)
                ? offsets.ToDictionary(static item => item.Key, static item => item.Value.Offset)
                : new Dictionary<TopicPartition, long>();
        }
    }

    internal IReadOnlyDictionary<TopicPartition, long> GetShareGroupOffsets(string groupId)
    {
        lock (_gate)
        {
            return _shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets)
                ? offsets.ToDictionary(static item => item.Key, static item => item.Value.Offset)
                : new Dictionary<TopicPartition, long>();
        }
    }

    internal Dictionary<TopicPartition, TopicPartitionOffset> GetGroupOffsetDetails(string groupId)
    {
        lock (_gate)
        {
            return _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets)
                ? new Dictionary<TopicPartition, TopicPartitionOffset>(offsets)
                : new Dictionary<TopicPartition, TopicPartitionOffset>();
        }
    }

    internal IReadOnlyList<string> ListGroups()
    {
        lock (_gate)
        {
            var groups = new HashSet<string>(_consumerGroupOffsets.Keys, StringComparer.Ordinal);
            groups.UnionWith(_consumerGroupGenerations.Keys);
            return groups.Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal IReadOnlyList<InMemoryShareGroupListing> ListShareGroups()
    {
        lock (_gate)
        {
            var groupIds = new HashSet<string>(_shareGroupEpochs.Keys, StringComparer.Ordinal);
            groupIds.UnionWith(_shareGroupOffsets.Keys);
            groupIds.UnionWith(_shareGroupMembers.Keys);
            groupIds.UnionWith(_shareRecords.Keys);
            var result = new InMemoryShareGroupListing[groupIds.Count];
            int index = 0;
            foreach (string groupId in groupIds.Order(StringComparer.Ordinal))
            {
                result[index++] = new InMemoryShareGroupListing(groupId, _shareGroupMembers.ContainsKey(groupId));
            }

            return result;
        }
    }

    internal ShareGroupMemberRegistration RegisterShareGroupMember(
        string groupId,
        string memberId,
        string[]? subscribedTopics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        lock (_gate)
        {
            if (!_shareGroupMembers.TryGetValue(groupId, out List<ShareGroupMemberRegistration>? members))
            {
                members = [];
                _shareGroupMembers[groupId] = members;
            }

            var registration = new ShareGroupMemberRegistration(memberId, subscribedTopics ?? []);
            members.Add(registration);
            _shareGroupEpochs[groupId] = GetShareGroupEpochUnderLock(groupId) + 1;
            return registration;
        }
    }

    internal void UnregisterShareGroupMember(
        string groupId,
        string memberId,
        ShareGroupMemberRegistration registration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);

        lock (_gate)
        {
            if (!registration.IsActive)
            {
                return;
            }

            registration.IsActive = false;
            if (!_shareGroupMembers.TryGetValue(groupId, out List<ShareGroupMemberRegistration>? members) ||
                !members.Remove(registration))
            {
                return;
            }

            _shareGroupEpochs[groupId] = GetShareGroupEpochUnderLock(groupId) + 1;
            if (members.Count == 0)
            {
                _shareGroupMembers.Remove(groupId);
            }
        }
    }

    internal ErrorCode DeleteShareGroup(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        lock (_gate)
        {
            if (!ShareGroupExistsUnderLock(groupId))
            {
                return ErrorCode.GroupIdNotFound;
            }

            if (_shareGroupMembers.ContainsKey(groupId) ||
                (_shareRecords.TryGetValue(groupId, out Dictionary<TopicPartition, Dictionary<long, ShareRecordState>>? records) &&
                 HasShareRecordLeases(records)))
            {
                return ErrorCode.NonEmptyGroup;
            }

            _shareGroupOffsets.Remove(groupId);
            _shareRecords.Remove(groupId);
            _shareGroupEpochs.Remove(groupId);
            _shareOffsetResetOptions.Remove(groupId);
            _shareDeadLetterQueueOptions.Remove(groupId);
            ForgetSharePollsOfMissingTopicsUnderLock(groupId);
            return ErrorCode.None;
        }
    }

    internal ErrorCode DeleteGroup(string groupId)
    {
        lock (_gate)
        {
            if (HasConsumerOrStreamsGroupMembersUnderLock(groupId))
            {
                return ErrorCode.NonEmptyGroup;
            }

            bool hadClassicDescription = false;
            if (_classicGroupDescriptions is { } classicDescriptions)
            {
                if (classicDescriptions.TryGetValue(groupId, out ClassicGroupDescription? classic) && classic.Members.Count != 0)
                {
                    return ErrorCode.NonEmptyGroup;
                }

                hadClassicDescription = classicDescriptions.Remove(groupId);
            }

            return RemoveConsumerGroupUnderLock(groupId) || hadClassicDescription
                ? ErrorCode.None
                : ErrorCode.GroupIdNotFound;
        }
    }

    internal void DeleteShareGroupOffsets(string groupId, string topicName)
    {
        lock (_gate)
        {
            ErrorCode errorCode = GetShareGroupMutationErrorUnderLock(groupId, allowMissing: true);
            if (errorCode != ErrorCode.None)
            {
                throw new KafkaException(errorCode, $"Share group '{groupId}' must be empty before deleting offsets.");
            }

            if (_shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets))
            {
                RemoveTopicPartitions(offsets, topicName);
                if (offsets.Count == 0)
                {
                    _shareGroupOffsets.Remove(groupId);
                }
            }

            ForgetSharePollOfMissingTopicUnderLock(groupId, topicName);
            ClearShareTopicRecordsUnderLock(groupId, topicName);
        }
    }

    private void ClearShareTopicRecordsUnderLock(string groupId, string topicName)
    {
        if (_shareRecords.TryGetValue(groupId, out Dictionary<TopicPartition, Dictionary<long, ShareRecordState>>? records))
        {
            RemoveTopicPartitions(records, topicName);
        }
    }

    internal IReadOnlyDictionary<TopicPartition, ErrorCode> AlterStreamsGroupOffsets(
        string groupId,
        IReadOnlyList<TopicPartitionOffset> offsets)
    {
        lock (_gate)
        {
            var results = new Dictionary<TopicPartition, ErrorCode>(offsets.Count);
            if (HasConsumerOrStreamsGroupMembersUnderLock(groupId))
            {
                foreach (TopicPartitionOffset offset in offsets)
                {
                    results[new TopicPartition(offset.Topic, offset.Partition)] = ErrorCode.UnknownMemberId;
                }

                return results;
            }

            Dictionary<TopicPartition, TopicPartitionOffset>? groupOffsets = null;
            foreach (TopicPartitionOffset offset in offsets)
            {
                var partition = new TopicPartition(offset.Topic, offset.Partition);
                ErrorCode errorCode = GetTopicPartitionErrorUnderLock(partition);
                if (errorCode != ErrorCode.None)
                {
                    results[partition] = errorCode;
                    continue;
                }

                groupOffsets ??= GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
                StoreConsumerGroupOffsetUnderLock(groupId, groupOffsets, offset);
                results[partition] = ErrorCode.None;
            }

            if (groupOffsets is not null)
            {
                (_streamsGroupIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(groupId);
            }

            return results;
        }
    }

    internal IReadOnlyDictionary<TopicPartition, ErrorCode> DeleteStreamsGroupOffsets(
        string groupId,
        IReadOnlyList<TopicPartition> partitions)
    {
        lock (_gate)
        {
            var results = new Dictionary<TopicPartition, ErrorCode>(partitions.Count);
            _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets);
            if (offsets is null && !_consumerGroupGenerations.ContainsKey(groupId) &&
                _streamsGroupIds?.Contains(groupId) != true)
            {
                foreach (TopicPartition partition in partitions)
                {
                    results[partition] = ErrorCode.GroupIdNotFound;
                }

                return results;
            }

            _consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members);
            foreach (TopicPartition partition in partitions)
            {
                ErrorCode errorCode = GetTopicPartitionErrorUnderLock(partition);
                if (errorCode != ErrorCode.None)
                {
                    results[partition] = errorCode;
                    continue;
                }

                bool isSubscribed = IsStreamsGroupSubscribedUnderLock(groupId, partition.Topic);
                if (!isSubscribed && members is not null)
                {
                    foreach (ConsumerGroupMemberState member in members.Values)
                    {
                        // A broker does not see a manually assigned consumer as a group member.
                        if (member.IsManualAssignment)
                        {
                            continue;
                        }

                        foreach (TopicPartition subscribedPartition in member.SubscribedPartitions)
                        {
                            if (subscribedPartition.Topic != partition.Topic)
                            {
                                continue;
                            }

                            isSubscribed = true;
                            break;
                        }

                        if (isSubscribed)
                        {
                            break;
                        }
                    }
                }

                if (isSubscribed)
                {
                    results[partition] = ErrorCode.GroupSubscribedToTopic;
                    continue;
                }

                offsets?.Remove(partition);
                RemovePendingConsumerGroupOffsetUnderLock(groupId, partition);
                results[partition] = ErrorCode.None;
            }

            return results;
        }
    }

    internal IReadOnlyDictionary<TopicPartition, long> DeleteRecords(IReadOnlyDictionary<TopicPartition, long> offsets)
    {
        lock (_gate)
        {
            // The real client finds every partition leader before it sends a request, so one missing
            // partition fails the call before any record is deleted.
            foreach (TopicPartition topicPartition in offsets.Keys)
            {
                if (GetTopicPartitionErrorUnderLock(topicPartition) != ErrorCode.None)
                {
                    throw new KafkaException(
                        ErrorCode.LeaderNotAvailable,
                        $"No leader available for {topicPartition.Topic}-{topicPartition.Partition}");
                }
            }

            var result = new Dictionary<TopicPartition, long>(offsets.Count);
            KafkaException? firstError = null;
            foreach ((TopicPartition topicPartition, long offset) in offsets)
            {
                PartitionState partition = _topics[topicPartition.Topic].Partitions[topicPartition.Partition];
                long target = offset == DeleteToHighWatermark ? partition.HighWatermark : offset;
                if (target < 0 || target > partition.HighWatermark)
                {
                    // A broker still deletes from the other partitions in the request.
                    firstError ??= new KafkaException(
                        ErrorCode.OffsetOutOfRange,
                        $"DeleteRecords failed for {topicPartition.Topic}-{topicPartition.Partition}: {ErrorCode.OffsetOutOfRange}");
                    continue;
                }

                target = Math.Max(target, partition.LogStartOffset);
                partition.Records.RemoveAll(record => record.Offset < target);
                partition.ControlRecords.RemoveAll(control => control.Offset < target);
                partition.LogStartOffset = target;
                result[topicPartition] = target;
            }

            return firstError is null ? result : throw firstError;
        }
    }

    internal void CreatePartitions(CreatePartitionsTopic expansion, bool validateOnly)
    {
        lock (_gate)
        {
            // Validation must never auto-create a missing topic, including with AutoCreateTopics enabled.
            if (!_topics.TryGetValue(expansion.Name, out TopicState? topic))
            {
                throw new KafkaException(ErrorCode.UnknownTopicOrPartition, $"Topic '{expansion.Name}' does not exist.");
            }

            if (expansion.Count <= topic.Partitions.Count)
            {
                throw new KafkaException(ErrorCode.InvalidPartitions, "The total partition count must increase.");
            }

            if (expansion.Assignments is { } assignments)
            {
                if (assignments.Count != expansion.Count - topic.Partitions.Count)
                {
                    throw new KafkaException(ErrorCode.InvalidReplicaAssignment, "Assignments must describe every additional partition.");
                }

                foreach (CreatePartitionsAssignment assignment in assignments)
                {
                    // In-memory metadata models one broker, with replication factor one.
                    if (assignment.BrokerIds.Count != 1 || assignment.BrokerIds[0] != 0)
                    {
                        throw new KafkaException(ErrorCode.InvalidReplicaAssignment, "The in-memory cluster supports only replica broker 0.");
                    }
                }
            }

            if (!validateOnly)
            {
                while (topic.Partitions.Count < expansion.Count)
                {
                    topic.Partitions.Add(new PartitionState());
                }

                OnTopologyChangedUnderLock();
            }
        }
    }

    internal IReadOnlyDictionary<string, TopicDescription> DescribeTopics(
        IEnumerable<string> topicNames,
        bool allowAutoCreate = false)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, TopicDescription>(StringComparer.Ordinal);
            foreach (string name in topicNames)
            {
                ErrorCode error = GetOrAutoCreateTopicUnderLock(name, out TopicState? topic, allowAutoCreate);
                result[name] = topic is not null
                    ? DescribeTopic(topic)
                    : new TopicDescription
                    {
                        Name = name,
                        Partitions = [],
                        ErrorCode = error
                    };
            }

            return result;
        }
    }

    internal IReadOnlyDictionary<Guid, TopicDescription> DescribeTopics(IEnumerable<Guid> topicIds)
    {
        lock (_gate)
        {
            var result = new Dictionary<Guid, TopicDescription>();
            foreach (Guid topicId in topicIds)
            {
                if (topicId == Guid.Empty)
                {
                    throw new ArgumentException("Topic IDs cannot contain the empty UUID.", nameof(topicIds));
                }

                if (result.ContainsKey(topicId))
                {
                    continue;
                }

                TopicState? found = null;
                foreach (TopicState topic in _topics.Values)
                {
                    if (topic.TopicId == topicId)
                    {
                        found = topic;
                        break;
                    }
                }

                result[topicId] = found is not null
                    ? DescribeTopic(found)
                    : new TopicDescription
                    {
                        Name = string.Empty,
                        TopicId = topicId,
                        Partitions = [],
                        ErrorCode = ErrorCode.UnknownTopicId
                    };
            }

            return result;
        }
    }

    internal IReadOnlyList<TopicListing> TopicListings(bool includeInternal)
    {
        lock (_gate)
        {
            return _topics.Values
                .Where(topic => includeInternal || !topic.IsInternal)
                .OrderBy(topic => topic.Name, StringComparer.Ordinal)
                .Select(topic => new TopicListing
                {
                    Name = topic.Name,
                    TopicId = topic.TopicId,
                    IsInternal = topic.IsInternal
                })
                .ToArray();
        }
    }

    private TopicState GetOrAutoCreateTopic(string name)
    {
        return GetOrAutoCreateTopicUnderLock(name, out TopicState? state) == ErrorCode.None
            ? state!
            : throw new InvalidOperationException($"Topic '{name}' does not exist.");
    }

    /// <summary>
    /// Finds a topic, or creates it when the cluster allows that and a broker would accept the name.
    /// Otherwise returns the error that a broker reports for the topic, and <paramref name="state"/> is null.
    /// </summary>
    private ErrorCode GetOrAutoCreateTopicUnderLock(string name, out TopicState? state, bool allowAutoCreate = true)
    {
        if (_topics.TryGetValue(name, out state))
        {
            return ErrorCode.None;
        }

        ErrorCode error = GetMissingTopicError(name);
        if (error == ErrorCode.InvalidTopicException ||
            !allowAutoCreate ||
            !_options.AutoCreateTopics ||
            CollidesWithExistingTopicUnderLock(name))
        {
            return error;
        }

        state = EnsureTopic(name, _options.DefaultPartitionCount, configs: null);
        return ErrorCode.None;
    }

    /// <summary>Returns the error that a broker's metadata response has for a topic that does not exist.</summary>
    internal static ErrorCode GetMissingTopicError(string name)
    {
        return IsValidTopicName(name) ? ErrorCode.UnknownTopicOrPartition : ErrorCode.InvalidTopicException;
    }

    // Kafka does not create a topic whose name differs from an existing one only in '.' and '_'.
    private bool CollidesWithExistingTopicUnderLock(string name)
    {
        string normalizedName = name.Replace('.', '_');
        foreach (string existing in _topics.Keys)
        {
            if (existing.Length == name.Length && existing.Replace('.', '_') == normalizedName)
            {
                return true;
            }
        }

        return false;
    }

    // Not retriable, like the real producer, which reports these only after its own metadata lookup gave up.
    private static ProduceException CreateTopicProduceException(string topic, ErrorCode error)
    {
        return new ProduceException(error, $"Cannot produce to topic '{topic}': {error}", isRetriable: false)
        {
            Topic = topic
        };
    }

    private bool TryReadRecordUnderLock(
        TopicPartition topicPartition,
        long offset,
        IsolationLevel isolationLevel,
        out InMemoryRecord record,
        out bool blockedByOngoingTransaction)
    {
        if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
            (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
        {
            record = null!;
            blockedByOngoingTransaction = false;
            return false;
        }

        PartitionState partition = topic.Partitions[topicPartition.Partition];
        foreach (InMemoryRecord candidate in partition.Records)
        {
            if (isolationLevel == IsolationLevel.ReadCommitted &&
                candidate.Offset >= partition.FirstUnstableOffset)
            {
                record = null!;
                blockedByOngoingTransaction = true;
                return false;
            }

            if (candidate.Offset < offset)
            {
                continue;
            }

            if (isolationLevel == IsolationLevel.ReadUncommitted ||
                IsRecordVisibleUnderLock(candidate))
            {
                record = candidate;
                blockedByOngoingTransaction = false;
                return true;
            }
        }

        record = null!;
        blockedByOngoingTransaction = isolationLevel == IsolationLevel.ReadCommitted &&
            partition.FirstUnstableOffset != long.MaxValue;
        return false;
    }

    private static bool IsRecordVisibleUnderLock(InMemoryRecord record)
    {
        return record.Transaction is not { IsCommitted: false };
    }

    private FatalTransactionException? ValidateConsumerGroupMetadataUnderLock(
        string groupId,
        ConsumerGroupMetadata? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        int generation = _consumerGroupGenerations.GetValueOrDefault(groupId);
        if (generation != metadata.GenerationId ||
            !_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) ||
            !members.ContainsKey(metadata.MemberId))
        {
            return new FatalTransactionException(
                ErrorCode.IllegalGeneration,
                $"Consumer group metadata for '{groupId}' is no longer current.");
        }

        return null;
    }

    private void RefreshConsumerGroupOwnershipUnderLock(string groupId)
    {
        if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
        {
            return;
        }

        Dictionary<string, HashSet<TopicPartition>> assignments = BuildConsumerGroupAssignments(groupId);
        int generation = _consumerGroupGenerations[groupId];
        foreach ((string memberId, ConsumerGroupMemberState member) in members)
        {
            HashSet<TopicPartition> assigned = assignments[memberId];
            foreach (TopicPartition partition in member.Ownership.Keys.ToArray())
            {
                if (!assigned.Contains(partition))
                {
                    member.Ownership.Remove(partition);
                }
            }

            foreach (TopicPartition partition in assigned)
            {
                member.Ownership.TryAdd(partition, generation);
            }
        }

        // Wake consumers blocked waiting for records so they observe the new assignment.
        // Continuations run asynchronously, so completing under the lock is safe.
        _recordsChanged.TrySetResult();
    }

    private Dictionary<string, HashSet<TopicPartition>> BuildConsumerGroupAssignments(string groupId)
    {
        var result = new Dictionary<string, HashSet<TopicPartition>>(StringComparer.Ordinal);
        if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
        {
            return result;
        }

        foreach (string memberId in members.Keys)
        {
            result[memberId] = [];
        }

        TopicPartition[] partitions = members
            .Values
            .SelectMany(static item => item.SubscribedPartitions)
            .Distinct()
            .OrderBy(static item => item.Topic, StringComparer.Ordinal)
            .ThenBy(static item => item.Partition)
            .ToArray();

        for (int i = 0; i < partitions.Length; i++)
        {
            TopicPartition partition = partitions[i];
            string[] eligibleMembers = members
                .Where(member => member.Value.SubscribedPartitions.Contains(partition))
                .Select(static member => member.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();

            if (eligibleMembers.Length == 0)
            {
                continue;
            }

            string owner = eligibleMembers[i % eligibleMembers.Length];
            result[owner].Add(partition);
        }

        return result;
    }

    private void CommitOffsetsUnderLock(string groupId, IEnumerable<TopicPartitionOffset> offsets)
    {
        Dictionary<TopicPartition, TopicPartitionOffset> groupOffsets = GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
        foreach (TopicPartitionOffset offset in offsets)
        {
            StoreConsumerGroupOffsetUnderLock(groupId, groupOffsets, offset);
        }
    }

    private Dictionary<TopicPartition, TopicPartitionOffset> GetOrCreateConsumerGroupOffsetsUnderLock(
        string groupId)
    {
        if (!_consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? groupOffsets))
        {
            groupOffsets = [];
            _consumerGroupOffsets[groupId] = groupOffsets;
        }

        return groupOffsets;
    }

    private void CommitShareOffsetsUnderLock(string groupId, IEnumerable<TopicPartitionOffset> offsets)
    {
        using IEnumerator<TopicPartitionOffset> enumerator = offsets.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return;
        }

        if (!_shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? groupOffsets))
        {
            groupOffsets = [];
            _shareGroupOffsets[groupId] = groupOffsets;
        }

        do
        {
            TopicPartitionOffset offset = enumerator.Current;
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            groupOffsets[partition] = offset;
            if (_shareRecords.TryGetValue(groupId, out Dictionary<TopicPartition, Dictionary<long, ShareRecordState>>? records))
            {
                records.Remove(partition);
            }
        }
        while (enumerator.MoveNext());
    }

    private bool ContainsTopicPartitionUnderLock(TopicPartition topicPartition)
    {
        return GetTopicPartitionErrorUnderLock(topicPartition) == ErrorCode.None;
    }

    private ErrorCode GetTopicPartitionErrorUnderLock(TopicPartition topicPartition)
    {
        if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic))
        {
            return ErrorCode.UnknownTopicId;
        }

        return (uint)topicPartition.Partition < (uint)topic.Partitions.Count
            ? ErrorCode.None
            : ErrorCode.UnknownTopicOrPartition;
    }

    private bool RemoveConsumerGroupUnderLock(string groupId)
    {
        RemovePendingConsumerGroupUnderLock(groupId);
        bool existed = _consumerGroupOffsets.Remove(groupId);
        bool hadGeneration = _consumerGroupGenerations.TryRemove(groupId, out _);
        bool hadStreamsType = _streamsGroupIds?.Remove(groupId) == true;
        ResetStreamsGroupUnderLock(groupId);
        return hadGeneration || existed || hadStreamsType;
    }

    private Dictionary<long, ShareRecordState>? GetShareRecordPartition(
        string groupId,
        TopicPartition topicPartition,
        bool create)
    {
        if (!_shareRecords.TryGetValue(groupId, out Dictionary<TopicPartition, Dictionary<long, ShareRecordState>>? groupRecords))
        {
            if (!create)
            {
                return null;
            }

            groupRecords = [];
            _shareRecords.Add(groupId, groupRecords);
        }

        if (!groupRecords.TryGetValue(topicPartition, out Dictionary<long, ShareRecordState>? records))
        {
            if (!create)
            {
                return null;
            }

            records = [];
            groupRecords.Add(topicPartition, records);
        }

        return records;
    }

    private void AdvanceShareStartOffsetUnderLock(
        string groupId,
        TopicPartition partition,
        Dictionary<long, ShareRecordState> records)
    {
        if (!_topics.TryGetValue(partition.Topic, out TopicState? topic) ||
            (uint)partition.Partition >= (uint)topic.Partitions.Count)
        {
            return;
        }

        long start = GetCommittedShareOffset(groupId, partition) ?? GetWatermarks(partition).Low;
        long next = start;
        PartitionState partitionState = topic.Partitions[partition.Partition];
        IsolationLevel isolationLevel = GetShareIsolationUnderLock(groupId);
        int lower = 0;
        int upper = partitionState.Records.Count;
        while (lower < upper)
        {
            int middle = lower + (upper - lower) / 2;
            if (partitionState.Records[middle].Offset < start)
            {
                lower = middle + 1;
            }
            else
            {
                upper = middle;
            }
        }

        for (int index = lower; index < partitionState.Records.Count; index++)
        {
            InMemoryRecord record = partitionState.Records[index];
            if (isolationLevel == IsolationLevel.ReadCommitted &&
                record.Offset >= partitionState.FirstUnstableOffset)
            {
                break;
            }

            next = record.Offset;
            if (isolationLevel == IsolationLevel.ReadUncommitted || IsRecordVisibleUnderLock(record))
            {
                if (!records.TryGetValue(next, out ShareRecordState? state) || !state.Archived)
                {
                    break;
                }

                records.Remove(next);
            }

            next++;
        }

        if (next <= start)
        {
            return;
        }

        if (!_shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets))
        {
            offsets = [];
            _shareGroupOffsets.Add(groupId, offsets);
        }

        offsets[partition] = new TopicPartitionOffset(partition.Topic, partition.Partition, next);
    }

    private static bool HasShareRecordLeases(Dictionary<TopicPartition, Dictionary<long, ShareRecordState>> partitions)
    {
        foreach (Dictionary<long, ShareRecordState> records in partitions.Values)
        {
            foreach (ShareRecordState state in records.Values)
            {
                // A closed member can still have an in-flight deserializer releasing its lease.
                if (state.Registration is not null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class ShareRecordState
    {
        public long AcquisitionId
        {
            get; set;
        }
        public ShareGroupMemberRegistration? Registration
        {
            get; set;
        }
        public int DeliveryCount
        {
            get; set;
        }
        public bool Archived
        {
            get; set;
        }
    }

    private TopicState EnsureTopic(string name, int partitionCount, IReadOnlyDictionary<string, string>? configs)
    {
        if (_topics.TryGetValue(name, out TopicState? existing))
        {
            return existing;
        }

        var state = new TopicState(name, partitionCount, configs);
        _topics[name] = state;
        InitializeShareOffsetsOfNewTopicUnderLock(state);
        OnTopologyChangedUnderLock();
        return state;
    }

    private static PartitionState GetPartitionForRead(TopicState topic, int partition)
    {
        if ((uint)partition >= (uint)topic.Partitions.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(partition), $"Topic '{topic.Name}' has {topic.Partitions.Count} partitions.");
        }

        return topic.Partitions[partition];
    }

    private int SelectPartition(TopicState topic, int? requestedPartition, byte[] key, bool isKeyNull)
    {
        return SelectPartition(topic, requestedPartition, key, isKeyNull, _options.Partitioner);
    }

    private static int SelectPartition(
        TopicState topic,
        int? requestedPartition,
        byte[] key,
        bool isKeyNull,
        IPartitioner? partitioner)
    {
        if (requestedPartition is { } partition)
        {
            if ((uint)partition >= (uint)topic.Partitions.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(requestedPartition), $"Topic '{topic.Name}' has {topic.Partitions.Count} partitions.");
            }

            return partition;
        }

        if (partitioner is not null)
        {
            // No producer batches exist here, so sticky state cannot receive batch callbacks.
            if (partitioner is IUniformStickyPartitioner sticky && sticky.UsesStickyPartition(topic.Name, key, isKeyNull))
            {
                throw new NotSupportedException(
                    "In-memory producers do not support sticky partition selection. Use an explicit partition or a partitioner that does not require batch callbacks.");
            }

            int selectedByPartitioner = partitioner.Partition(topic.Name, key, isKeyNull, topic.Partitions.Count);
            if ((uint)selectedByPartitioner >= (uint)topic.Partitions.Count)
            {
                throw new InvalidOperationException(
                    $"Partitioner returned partition {selectedByPartitioner} for topic '{topic.Name}' with {topic.Partitions.Count} partitions.");
            }

            return selectedByPartitioner;
        }

        // Same mapping as the producer's DefaultPartitioner: Kafka-compatible Murmur2 for keyed
        // records. Null and empty keys use sticky partitioning there; rotate here instead.
        if (!isKeyNull && key.Length > 0)
        {
            return Murmur2.Partition(key, topic.Partitions.Count);
        }

        int selected = topic.NextPartition;
        topic.NextPartition = (topic.NextPartition + 1) % topic.Partitions.Count;
        return selected;
    }

    private static IReadOnlyList<Header> CopyHeaders(IReadOnlyList<Header>? headers)
    {
        return headers is null ? Array.Empty<Header>() : LazyConsumeHeaders.CreateSnapshot(headers);
    }

    private static InMemoryRecord CloneRecord(InMemoryRecord record, long shareAcquisitionId = 0)
    {
        return record with
        {
            ShareAcquisitionId = shareAcquisitionId,
            Key = record.Key.ToArray(),
            Value = record.Value.ToArray(),
            Headers = CopyHeaders(record.Headers)
        };
    }

    private static TopicDescription DescribeTopic(TopicState topic)
    {
        PartitionInfo[] partitions = topic.Partitions
            .Select((_, index) => new PartitionInfo
            {
                PartitionIndex = index,
                LeaderId = 0,
                LeaderEpoch = 0,
                ReplicaNodes = [0],
                IsrNodes = [0],
                OfflineReplicas = [],
                ErrorCode = ErrorCode.None
            })
            .ToArray();

        return new TopicDescription
        {
            Name = topic.Name,
            TopicId = topic.TopicId,
            IsInternal = topic.IsInternal,
            Partitions = partitions,
            ErrorCode = ErrorCode.None
        };
    }

    private static TaskCompletionSource NewRecordsChangedSource()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TopicState
    {
        public TopicState(string name, int partitionCount, IReadOnlyDictionary<string, string>? configs)
        {
            Name = name;
            Configs = configs is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(configs, StringComparer.Ordinal);

            for (int i = 0; i < partitionCount; i++)
            {
                Partitions.Add(new PartitionState());
            }
        }

        public string Name
        {
            get;
        }
        public Guid TopicId
        {
            get;
        } = Guid.NewGuid();
        public bool IsInternal => Name.StartsWith("__", StringComparison.Ordinal);
        public Dictionary<string, string> Configs
        {
            get;
        }
        public TimestampType TimestampType =>
            Configs.TryGetValue("message.timestamp.type", out string? type) && type.AsSpan().Trim().SequenceEqual(nameof(TimestampType.LogAppendTime))
                ? TimestampType.LogAppendTime
                : TimestampType.CreateTime;
        public bool IsCompacted =>
            Configs.TryGetValue("cleanup.policy", out string? policies) &&
            policies.Split(',', StringSplitOptions.TrimEntries).Contains("compact", StringComparer.OrdinalIgnoreCase);
        public int MaxMessageBytes =>
            Configs.TryGetValue("max.message.bytes", out string? value) &&
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxMessageBytes)
                ? maxMessageBytes
                : DefaultMaxMessageBytes;
        public List<PartitionState> Partitions
        {
            get;
        } = [];
        public int NextPartition
        {
            get; set;
        }
    }

    private sealed class PartitionState
    {
        private readonly Dictionary<InMemoryTransactionMarker, InMemoryPartitionTransaction> _openTransactions = [];
        private Dictionary<long, TransactionalProducerState>? _transactionalProducers;

        public List<InMemoryRecord> Records
        {
            get;
        } = [];
        public List<OffsetAndTimestamp> ControlRecords
        {
            get;
        } = [];
        public long LogStartOffset
        {
            get; set;
        }
        public long HighWatermark
        {
            get; private set;
        }
        public long FirstUnstableOffset
        {
            get; private set;
        } = long.MaxValue;

        public void Append(InMemoryRecord record)
        {
            Records.Add(record);
            HighWatermark = record.Offset + 1;
        }

        /// <summary>The producers that wrote transactional records, as DescribeProducers reports them.</summary>
        public ActiveProducerDescription[] DescribeTransactionalProducers()
        {
            if (_transactionalProducers is null)
            {
                return [];
            }

            var producers = new ActiveProducerDescription[_transactionalProducers.Count];
            int index = 0;
            foreach ((long producerId, TransactionalProducerState producer) in _transactionalProducers)
            {
                producers[index++] = new ActiveProducerDescription
                {
                    ProducerId = producerId,
                    ProducerEpoch = producer.ProducerEpoch,
                    LastSequence = producer.LastSequence,
                    LastTimestamp = producer.LastTimestampMs,
                    CoordinatorEpoch = producer.CoordinatorEpoch,
                    CurrentTransactionStartOffset = producer.TransactionStartOffset
                };
            }

            return producers;
        }

        /// <summary>
        /// Adds a record to the transaction. The first record, also the first one after
        /// <see cref="AbortTransaction"/>, opens the transaction on this partition.
        /// </summary>
        public InMemoryPartitionTransaction JoinTransaction(
            InMemoryTransactionMarker transaction,
            long offset,
            long timestampMs)
        {
            InMemoryProducerSession session = transaction.Session;
            if (!_openTransactions.TryGetValue(transaction, out InMemoryPartitionTransaction? openTransaction))
            {
                openTransaction = new InMemoryPartitionTransaction(session.ProducerId, offset);
                _openTransactions.Add(transaction, openTransaction);
                FirstUnstableOffset = Math.Min(FirstUnstableOffset, offset);
            }

            TransactionalProducerState producer = GetOrAddTransactionalProducer(session.ProducerId);
            producer.ProducerEpoch = session.ProducerEpoch;
            producer.LastSequence++;
            producer.LastTimestampMs = timestampMs;
            producer.TransactionStartOffset = openTransaction.StartOffset;
            return openTransaction;
        }

        /// <summary>Returns true when a marker on this partition used a newer epoch than the producer has.</summary>
        public bool IsFenced(InMemoryProducerSession session)
        {
            return _transactionalProducers is not null &&
                   _transactionalProducers.TryGetValue(session.ProducerId, out TransactionalProducerState? producer) &&
                   producer.ProducerEpoch > session.ProducerEpoch;
        }

        /// <summary>Writes the marker of the transaction coordinator, whose epoch is always 0.</summary>
        public void CompleteTransaction(
            InMemoryTransactionMarker transaction,
            long producerId,
            short producerEpoch,
            bool committed)
        {
            if (ValidateMarker(producerId, producerEpoch, coordinatorEpoch: 0) != ErrorCode.None)
            {
                return;
            }

            // There is no open transaction when the admin client aborted it. The partition still gets the marker.
            _openTransactions.Remove(transaction, out InMemoryPartitionTransaction? openTransaction);
            AppendMarker(openTransaction, producerId, producerEpoch, coordinatorEpoch: 0, committed);
        }

        /// <summary>
        /// Writes an abort marker for the admin client. Like a broker, this does not require an open transaction
        /// or a known producer.
        /// </summary>
        public ErrorCode AbortTransaction(long producerId, short producerEpoch, int coordinatorEpoch)
        {
            ErrorCode error = ValidateMarker(producerId, producerEpoch, coordinatorEpoch);
            if (error != ErrorCode.None)
            {
                return error;
            }

            InMemoryPartitionTransaction? aborted = null;
            foreach ((InMemoryTransactionMarker transaction, InMemoryPartitionTransaction candidate) in _openTransactions)
            {
                if (candidate.ProducerId == producerId)
                {
                    aborted = candidate;
                    _openTransactions.Remove(transaction);
                    break;
                }
            }

            AppendMarker(aborted, producerId, producerEpoch, coordinatorEpoch, committed: false);
            return ErrorCode.None;
        }

        private ErrorCode ValidateMarker(long producerId, short producerEpoch, int coordinatorEpoch)
        {
            if (producerId < 0 || producerEpoch < 0)
            {
                return ErrorCode.UnknownServerError;
            }

            TransactionalProducerState? producer = _transactionalProducers?.GetValueOrDefault(producerId);
            if (producerEpoch < producer?.ProducerEpoch)
            {
                return ErrorCode.InvalidProducerEpoch;
            }

            // The coordinator epoch is -1 until the producer gets its first marker.
            return coordinatorEpoch < (producer?.CoordinatorEpoch ?? -1)
                ? ErrorCode.TransactionCoordinatorFenced
                : ErrorCode.None;
        }

        private void AppendMarker(
            InMemoryPartitionTransaction? transaction,
            long producerId,
            short producerEpoch,
            int coordinatorEpoch,
            bool committed)
        {
            long completedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TransactionalProducerState producer = GetOrAddTransactionalProducer(producerId);
            if (producerEpoch > producer.ProducerEpoch)
            {
                producer.ProducerEpoch = producerEpoch;
                producer.LastSequence = -1;
            }

            producer.LastTimestampMs = completedMs;
            producer.CoordinatorEpoch = coordinatorEpoch;
            producer.TransactionStartOffset = -1;

            // A broker appends one invisible COMMIT/ABORT control record per touched partition.
            // Reserve its offset without adding a user record to the in-memory log. Timestamp lookups
            // can still return it.
            ControlRecords.Add(new OffsetAndTimestamp(HighWatermark, completedMs));
            HighWatermark++;
            if (transaction is null)
            {
                return;
            }

            transaction.IsCommitted = committed;
            if (transaction.StartOffset != FirstUnstableOffset)
            {
                return;
            }

            FirstUnstableOffset = long.MaxValue;
            foreach (InMemoryPartitionTransaction remaining in _openTransactions.Values)
            {
                FirstUnstableOffset = Math.Min(FirstUnstableOffset, remaining.StartOffset);
            }
        }

        private TransactionalProducerState GetOrAddTransactionalProducer(long producerId)
        {
            _transactionalProducers ??= [];
            if (!_transactionalProducers.TryGetValue(producerId, out TransactionalProducerState? producer))
            {
                producer = new TransactionalProducerState();
                _transactionalProducers.Add(producerId, producer);
            }

            return producer;
        }
    }

    private sealed class TransactionalProducerState
    {
        public short ProducerEpoch
        {
            get; set;
        } = -1;
        public int LastSequence
        {
            get; set;
        } = -1;
        public long LastTimestampMs
        {
            get; set;
        }
        public int CoordinatorEpoch
        {
            get; set;
        } = -1;
        public long TransactionStartOffset
        {
            get; set;
        } = -1;
    }

    private readonly record struct ConsumerGroupMemberState(
        long RegistrationId,
        HashSet<TopicPartition> SubscribedPartitions,
        // Ownership survives retained assignments, but changes after any loss and regain, even
        // when the consumer does not poll between those two group transitions.
        Dictionary<TopicPartition, int> Ownership,
        bool IsManualAssignment)
    {
        public string? GroupInstanceId => (SubscribedPartitions as StaticMemberPartitions)?.GroupInstanceId;
    }

    // Only static members need the additional identity reference.
    private sealed class StaticMemberPartitions(IEnumerable<TopicPartition> partitions, string groupInstanceId)
        : HashSet<TopicPartition>(partitions)
    {
        public string GroupInstanceId
        {
            get;
        } = groupInstanceId;
    }
}

internal sealed class ShareGroupMemberRegistration
{
    internal ShareGroupMemberRegistration(string memberId, string[] subscribedTopics)
    {
        MemberId = memberId;
        SubscribedTopics = subscribedTopics;
    }

    internal string MemberId
    {
        get;
    }
    internal string[] SubscribedTopics
    {
        get;
    }
    internal bool IsActive
    {
        get; set;
    } = true;
}

internal readonly record struct InMemoryShareRecordCompletion(InMemoryRecord Record, AcknowledgeType Type);
