using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Retry;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;

namespace Dekaf.Testing;

/// <summary>
/// In-memory <see cref="IKafkaShareConsumer{TKey,TValue}"/> backed by an <see cref="InMemoryKafkaCluster"/>.
/// </summary>
public sealed class InMemoryShareConsumer<TKey, TValue> : IKafkaShareConsumer<TKey, TValue>, IApplicationTelemetryShareConsumer, IShareConsumerConfiguration, IInMemoryShareConsumerSubscription, IProcessingRetryPolicySource
{
    private readonly object _gate = new();
    private readonly InMemoryKafkaCluster _cluster;
    private readonly IDeserializer<TKey> _keyDeserializer;
    private readonly IDeserializer<TValue> _valueDeserializer;
    // Non-null when the caller configured an IAsyncDeserializer for that component. The matching
    // synchronous slot then holds a throwing placeholder so a missed asynchronous divert fails
    // loudly instead of silently decoding nothing.
    private readonly IAsyncDeserializer<TKey>? _asyncKeyDeserializer;
    private readonly IAsyncDeserializer<TValue>? _asyncValueDeserializer;
    private readonly bool _keyUsesRecordHeaders;
    private readonly bool _valueUsesRecordHeaders;
    private readonly bool _requiresAsyncDeserialization;
    private readonly InMemoryShareConsumerOptions _options;
    private readonly HashSet<string> _subscription = new(StringComparer.Ordinal);
    private readonly HashSet<TopicPartition> _assignment = [];
    // Subscribed topics that did not exist when the assignment was last refreshed.
    private readonly List<string> _missingTopics = [];
    private readonly Dictionary<ShareConsumeResult<TKey, TValue>, PendingShareRecord> _pending = [];
    // First offset to offer after a record that could not be deserialized, until no other record is left.
    private readonly Dictionary<TopicPartition, long> _offsetsAfterFailure = [];
    private readonly SemaphoreSlim _commitSemaphore = new(1, 1);
    private KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord>[] _commitSnapshot = [];
    private PendingShareRecord[] _commitRecords = [];
    private InMemoryShareRecordCompletion[] _completedRecords = [];
    private bool[] _deadLetterEligible = [];
    private readonly string _memberId;
    private ShareGroupMemberRegistration? _registration;
    private long _assignmentTopologyVersion = -1;
    private int _shareFaultIndexVersion = -1;
    private int _shareFaultOperationMask;
    private bool _disposed;

    public InMemoryShareConsumer(InMemoryKafkaCluster cluster)
        : this(
            cluster,
            InMemorySerdeResolver.Deserializer<TKey>(),
            InMemorySerdeResolver.Deserializer<TValue>(),
            new InMemoryShareConsumerOptions())
    {
    }

    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        InMemoryShareConsumerOptions options)
        : this(
            cluster,
            InMemorySerdeResolver.Deserializer<TKey>(),
            InMemorySerdeResolver.Deserializer<TValue>(),
            options)
    {
    }

    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryShareConsumerOptions())
    {
    }

    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        InMemoryShareConsumerOptions options)
        : this(
            cluster,
            InMemorySerdeResolver.Required(keyDeserializer, nameof(keyDeserializer)),
            InMemorySerdeResolver.Required(valueDeserializer, nameof(valueDeserializer)),
            asyncKeyDeserializer: null,
            asyncValueDeserializer: null,
            options)
    {
    }

    /// <summary>
    /// Creates a share consumer that awaits <see cref="IAsyncDeserializer{T}"/> for both components.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryShareConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a share consumer that awaits <see cref="IAsyncDeserializer{T}"/> for both components.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer,
        InMemoryShareConsumerOptions options)
        : this(
            cluster,
            keyDeserializer: null,
            valueDeserializer: null,
            InMemorySerdeResolver.Required(keyDeserializer, nameof(keyDeserializer)),
            InMemorySerdeResolver.Required(valueDeserializer, nameof(valueDeserializer)),
            options)
    {
    }

    /// <summary>
    /// Creates a share consumer with a synchronous key deserializer and an asynchronous value deserializer.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryShareConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a share consumer with a synchronous key deserializer and an asynchronous value deserializer.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer,
        InMemoryShareConsumerOptions options)
        : this(
            cluster,
            InMemorySerdeResolver.Required(keyDeserializer, nameof(keyDeserializer)),
            valueDeserializer: null,
            asyncKeyDeserializer: null,
            InMemorySerdeResolver.Required(valueDeserializer, nameof(valueDeserializer)),
            options)
    {
    }

    /// <summary>
    /// Creates a share consumer with an asynchronous key deserializer and a synchronous value deserializer.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryShareConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a share consumer with an asynchronous key deserializer and a synchronous value deserializer.
    /// </summary>
    public InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        InMemoryShareConsumerOptions options)
        : this(
            cluster,
            keyDeserializer: null,
            InMemorySerdeResolver.Required(valueDeserializer, nameof(valueDeserializer)),
            InMemorySerdeResolver.Required(keyDeserializer, nameof(keyDeserializer)),
            asyncValueDeserializer: null,
            options)
    {
    }

    private InMemoryShareConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer,
        IAsyncDeserializer<TKey>? asyncKeyDeserializer,
        IAsyncDeserializer<TValue>? asyncValueDeserializer,
        InMemoryShareConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.GroupId);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPollRecords, 1);
        if (options.AcknowledgementMode is not (ShareAcknowledgementMode.Implicit or ShareAcknowledgementMode.Explicit))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown acknowledgement mode.");
        }

        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
        _asyncKeyDeserializer = asyncKeyDeserializer;
        _asyncValueDeserializer = asyncValueDeserializer;
        _keyDeserializer = asyncKeyDeserializer is null
            ? keyDeserializer!
            : AsyncOnlyDeserializerPlaceholder<TKey>.Instance;
        _valueDeserializer = asyncValueDeserializer is null
            ? valueDeserializer!
            : AsyncOnlyDeserializerPlaceholder<TValue>.Instance;
        _keyUsesRecordHeaders = asyncKeyDeserializer is not null
            ? asyncKeyDeserializer is IRecordHeaderDeserializer { ConsumesRecordHeaders: true }
            : RecordHeaderDeserializer.UsesCallerOwnedHeaders(_keyDeserializer);
        _valueUsesRecordHeaders = asyncValueDeserializer is not null
            ? asyncValueDeserializer is IRecordHeaderDeserializer { ConsumesRecordHeaders: true }
            : RecordHeaderDeserializer.UsesCallerOwnedHeaders(_valueDeserializer);
        _requiresAsyncDeserialization = asyncKeyDeserializer is not null || asyncValueDeserializer is not null
            || DeserializerPreparation.RequiresPreparation(_keyDeserializer)
            || DeserializerPreparation.RequiresPreparation(_valueDeserializer);
        if (options.DeadLetterQueueTopic is { } deadLetterQueueTopic)
        {
            ShareDeadLetterQueueConfiguration.ValidateTopicName(deadLetterQueueTopic, nameof(options));
        }

        InMemoryKafkaCluster.ValidateShareOffsetReset(options);
        _options = options;
        _memberId = _options.MemberId ?? Guid.NewGuid().ToString("N");
    }

    public IReadOnlySet<string> Subscription
    {
        get
        {
            lock (_gate)
            {
                return _subscription.ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    public IReadOnlySet<TopicPartition> Assignment
    {
        get
        {
            lock (_gate)
            {
                RefreshAssignmentUnderLock();
                return _assignment.ToHashSet();
            }
        }
    }

    public string? MemberId => _memberId;
    public int? AcquisitionLockTimeoutMs => null;
    ShareAcknowledgementMode IShareConsumerConfiguration.AcknowledgementMode => _options.AcknowledgementMode;
    IRetryPolicy? IProcessingRetryPolicySource.RetryPolicy => _options.RetryPolicy;

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return ValueTask.CompletedTask;
    }

    public IKafkaShareConsumer<TKey, TValue> Subscribe(params string[] topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfDisposed();
            ReleasePendingUnderLock();
            UnregisterShareGroupMemberUnderLock();
            _subscription.Clear();
            foreach (string topic in topics.Where(topic => !string.IsNullOrWhiteSpace(topic)))
            {
                _subscription.Add(topic);
            }

            ClearAssignmentUnderLock();
            if (_subscription.Count != 0)
            {
                _cluster.ConfigureShareOffsetReset(_options);
                _registration = _cluster.RegisterShareGroupMember(_options.GroupId, _memberId);
                RefreshAssignmentUnderLock();
            }
        }

        return this;
    }

    void IInMemoryShareConsumerSubscription.Subscribe(string[] topics)
    {
        Subscribe(topics);
    }

    public IKafkaShareConsumer<TKey, TValue> Unsubscribe()
    {
        ThrowIfDisposed();

        lock (_gate)
        {
            ReleasePendingUnderLock();
            _subscription.Clear();
            ClearAssignmentUnderLock();
            UnregisterShareGroupMemberUnderLock();
        }

        return this;
    }

    public async IAsyncEnumerable<ShareConsumeResult<TKey, TValue>> PollAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await CommitAsync(cancellationToken).ConfigureAwait(false);

        List<ShareConsumeResult<TKey, TValue>>? renewed = null;
        lock (_gate)
        {
            RefreshAssignmentUnderLock();
            if (_missingTopics.Count != 0 && _registration is { } registration)
            {
                _cluster.RecordSharePollOfMissingTopics(_options.GroupId, registration, _missingTopics);
            }

            foreach (KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair in _pending)
            {
                if (pair.Value.IsRenewed)
                {
                    (renewed ??= []).Add(pair.Key);
                }
            }
        }

        int recordCount = 0;
        // Reserve the poll budget for fresh records before replaying renewed acquisitions.
        while (recordCount < _options.MaxPollRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The fault index below covers only assigned partitions, so refresh the assignment first.
            RefreshAssignment();
            ShareConsumeResult<TKey, TValue>? record = HasPotentialFault(KafkaFaultOperation.ShareConsume)
                ? await TryTakeAvailableRecordWithFaultAsync(cancellationToken).ConfigureAwait(false)
                : _requiresAsyncDeserialization
                ? await TryTakeAvailableRecordAsync(cancellationToken).ConfigureAwait(false)
                : TryTakeAvailableRecord();
            if (record is null)
            {
                if (OfferFailedRecordsAgain())
                {
                    continue;
                }

                break;
            }

            recordCount++;
            yield return record;
        }

        if (renewed is not null)
        {
            foreach (ShareConsumeResult<TKey, TValue> record in renewed)
            {
                if (recordCount == _options.MaxPollRecords)
                {
                    yield break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (!_pending.TryGetValue(record, out PendingShareRecord? pending) || !pending.IsRenewed)
                    {
                        continue;
                    }

                    if (!IsCurrentRecord(pending))
                    {
                        _pending.Remove(record);
                        continue;
                    }
                }

                recordCount++;
                yield return record;
            }
        }
    }

    public void Acknowledge(
        ShareConsumeResult<TKey, TValue> record,
        AcknowledgeType type = AcknowledgeType.Accept)
    {
        ArgumentNullException.ThrowIfNull(record);
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfGreaterThan((byte)type, (byte)AcknowledgeType.Renew);
        if (type == AcknowledgeType.Renew && _options.AcknowledgementMode != ShareAcknowledgementMode.Explicit)
        {
            throw new InvalidOperationException("Renew acknowledgements require explicit acknowledgement mode.");
        }

        lock (_gate)
        {
            if (!_pending.TryGetValue(record, out PendingShareRecord? pending))
            {
                throw new InvalidOperationException("Record was not returned by the current poll.");
            }

            if (!IsCurrentRecord(pending))
            {
                // Preserve the existing stale-acknowledgement no-op while discarding the delivery.
                _pending.Remove(record);
                return;
            }

            pending.AcknowledgeType = type;
            if (type != AcknowledgeType.Renew)
            {
                pending.IsRenewed = false;
            }
        }
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        return CommitAsync(allowDisposed: false, cancellationToken);
    }

    private ValueTask CommitAsync(bool allowDisposed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_commitSemaphore.Wait(0, cancellationToken))
        {
            return CommitAfterWaitAsync(allowDisposed, cancellationToken);
        }

        return AwaitCommitSemaphoreAsync(
            _commitSemaphore.WaitAsync(cancellationToken),
            allowDisposed,
            cancellationToken);
    }

    private async ValueTask AwaitCommitSemaphoreAsync(
        Task wait,
        bool allowDisposed,
        CancellationToken cancellationToken)
    {
        await wait.ConfigureAwait(false);
        await CommitAfterWaitAsync(allowDisposed, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask CommitAfterWaitAsync(bool allowDisposed, CancellationToken cancellationToken)
    {
        if (HasPotentialFault(KafkaFaultOperation.ShareAcknowledge))
        {
            return CommitWithFaultAsync(allowDisposed, cancellationToken);
        }

        try
        {
            lock (_gate)
            {
                if (allowDisposed && _disposed)
                {
                    return ValueTask.CompletedTask;
                }

                ThrowIfDisposed();
                RemoveInvalidPendingUnderLock();
                if (_pending.Count == 0)
                {
                    return ValueTask.CompletedTask;
                }

                EnsureCommitRecordCapacity(_pending.Count);
                EnsureSnapshotCapacity(_pending.Count);
                int recordCount = 0;
                foreach (KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair in _pending)
                {
                    pair.Value.ResolveImplicitAcknowledgement(allowDisposed, _options.AcknowledgementMode);
                    if (!pair.Value.HasAcknowledgement)
                    {
                        continue;
                    }

                    _commitSnapshot[recordCount] = pair;
                    _commitRecords[recordCount++] = pair.Value;
                }

                try
                {
                    CompleteRecords(recordCount);
                    RemoveCompletedRecords(recordCount);
                }
                finally
                {
                    Array.Clear(_commitRecords, 0, recordCount);
                    Array.Clear(_completedRecords, 0, recordCount);
                    Array.Clear(_commitSnapshot, 0, recordCount);
                }
            }

            return ValueTask.CompletedTask;
        }
        finally
        {
            _commitSemaphore.Release();
        }
    }

    private ValueTask CommitWithFaultAsync(bool allowDisposed, CancellationToken cancellationToken)
    {
        int snapshotCount = 0;
        try
        {
            lock (_gate)
            {
                if (allowDisposed && _disposed)
                {
                    _commitSemaphore.Release();
                    return ValueTask.CompletedTask;
                }

                ThrowIfDisposed();
                RemoveInvalidPendingUnderLock();
                if (_pending.Count == 0)
                {
                    _commitSemaphore.Release();
                    return ValueTask.CompletedTask;
                }

                EnsureSnapshotCapacity(_pending.Count);
                foreach (KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair in _pending)
                {
                    pair.Value.ResolveImplicitAcknowledgement(allowDisposed, _options.AcknowledgementMode);
                    if (pair.Value.HasAcknowledgement)
                    {
                        _commitSnapshot[snapshotCount++] = pair;
                    }
                }
            }

            for (int index = 0; index < snapshotCount; index++)
            {
                PendingShareRecord record = _commitSnapshot[index].Value;
                if (!HasPotentialFault(KafkaFaultOperation.ShareAcknowledge, record.TopicPartition))
                {
                    continue;
                }

                ValueTask apply = _cluster.FaultPlan.ApplyAsync(
                    new KafkaFaultScope(
                        KafkaFaultOperation.ShareAcknowledge,
                        record.TopicPartition.Topic,
                        record.TopicPartition.Partition,
                        _options.GroupId),
                    cancellationToken);
                if (!apply.IsCompletedSuccessfully)
                {
                    return AwaitCommitFaultAsync(apply, index + 1, snapshotCount, cancellationToken);
                }

                apply.GetAwaiter().GetResult();
            }

            CompleteFaultedRecords(snapshotCount);
            Array.Clear(_commitSnapshot, 0, snapshotCount);
            _commitSemaphore.Release();
            return ValueTask.CompletedTask;
        }
        catch
        {
            Array.Clear(_commitSnapshot, 0, snapshotCount);
            _commitSemaphore.Release();
            throw;
        }
    }

    private async ValueTask AwaitCommitFaultAsync(
        ValueTask apply,
        int nextIndex,
        int snapshotCount,
        CancellationToken cancellationToken)
    {
        try
        {
            await apply.ConfigureAwait(false);
            for (int index = nextIndex; index < snapshotCount; index++)
            {
                PendingShareRecord record = _commitSnapshot[index].Value;
                if (!HasPotentialFault(KafkaFaultOperation.ShareAcknowledge, record.TopicPartition))
                {
                    continue;
                }

                await _cluster.FaultPlan.ApplyAsync(
                    new KafkaFaultScope(
                        KafkaFaultOperation.ShareAcknowledge,
                        record.TopicPartition.Topic,
                        record.TopicPartition.Partition,
                        _options.GroupId),
                    cancellationToken).ConfigureAwait(false);
            }

            CompleteFaultedRecords(snapshotCount);
        }
        finally
        {
            Array.Clear(_commitSnapshot, 0, snapshotCount);
            _commitSemaphore.Release();
        }
    }

    private void CompleteFaultedRecords(int snapshotCount)
    {
        lock (_gate)
        {
            RemoveInvalidPendingUnderLock();
            EnsureCommitRecordCapacity(snapshotCount);
            int recordCount = 0;
            for (int index = 0; index < snapshotCount; index++)
            {
                KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair = _commitSnapshot[index];
                if (_pending.TryGetValue(pair.Key, out PendingShareRecord? record) && ReferenceEquals(record, pair.Value))
                {
                    _commitRecords[recordCount++] = record;
                }
            }

            if (recordCount == 0)
            {
                return;
            }

            try
            {
                CompleteRecords(recordCount);
                RemoveCompletedRecords(snapshotCount);
            }
            finally
            {
                Array.Clear(_commitRecords, 0, recordCount);
                Array.Clear(_completedRecords, 0, recordCount);
            }
        }
    }

    private void RemoveCompletedRecords(int snapshotCount)
    {
        for (int index = 0; index < snapshotCount; index++)
        {
            KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair = _commitSnapshot[index];
            if (pair.Value.HasAcknowledgement &&
                _pending.TryGetValue(pair.Key, out PendingShareRecord? record) && ReferenceEquals(record, pair.Value))
            {
                _pending.Remove(pair.Key);
            }
        }
    }

    /// <summary>
    /// Validates the registration without collecting or publishing telemetry.
    /// </summary>
    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        ThrowIfDisposed();
    }

    /// <summary>
    /// Validates the metric name without collecting or publishing telemetry.
    /// </summary>
    public void UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfDisposed();
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await CommitAsync(allowDisposed: true, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ReleasePendingUnderLock();
            UnregisterShareGroupMemberUnderLock();
            _disposed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await CloseAsync().ConfigureAwait(false);
    }

    private ShareConsumeResult<TKey, TValue>? TryTakeAvailableRecord()
    {
        TopicPartition[] assignment = OrderedAssignment(out ShareGroupMemberRegistration? registration);
        foreach (TopicPartition partition in assignment)
        {
            if (!TryAcquireRecord(
                    partition,
                    registration,
                    out InMemoryRecord record,
                    out int deliveryCount,
                    out ShareGroupMemberRegistration acquiredRegistration))
            {
                continue;
            }

            ShareConsumeResult<TKey, TValue> result;
            try
            {
                result = ToShareResult(record, deliveryCount);
            }
            catch (Exception exception)
            {
                OnDeserializationFailed(partition, record, deliveryCount, exception, acquiredRegistration);
                throw;
            }

            return RegisterPending(partition, record, deliveryCount, result, acquiredRegistration);
        }

        return null;
    }

    /// <summary>
    /// Poll path for asynchronous deserialization or preparation.
    /// Deliberate mirror of <see cref="TryTakeAvailableRecord"/>: both drive the same acquisition
    /// and pending-record bookkeeping helpers.
    /// </summary>
    private async ValueTask<ShareConsumeResult<TKey, TValue>?> TryTakeAvailableRecordAsync(
        CancellationToken cancellationToken)
    {
        TopicPartition[] assignment = OrderedAssignment(out ShareGroupMemberRegistration? registration);
        foreach (TopicPartition partition in assignment)
        {
            if (!TryAcquireRecord(
                    partition,
                    registration,
                    out InMemoryRecord record,
                    out int deliveryCount,
                    out ShareGroupMemberRegistration acquiredRegistration))
            {
                continue;
            }

            ShareConsumeResult<TKey, TValue> result;
            try
            {
                result = await ToShareResultAsync(record, deliveryCount, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                OnDeserializationFailed(partition, record, deliveryCount, exception, acquiredRegistration);
                throw;
            }

            return RegisterPending(partition, record, deliveryCount, result, acquiredRegistration);
        }

        return null;
    }

    private async ValueTask<ShareConsumeResult<TKey, TValue>?> TryTakeAvailableRecordWithFaultAsync(
        CancellationToken cancellationToken)
    {
        TopicPartition[] assignment = OrderedAssignment(out ShareGroupMemberRegistration? assignmentRegistration);
        foreach (TopicPartition partition in assignment)
        {
            bool hasPotentialFault = HasPotentialFault(KafkaFaultOperation.ShareConsume, partition);
            InMemoryRecord record;
            int deliveryCount;
            ShareGroupMemberRegistration registration;
            if (hasPotentialFault)
            {
                if (!TryAcquireRecordForFault(
                        partition,
                        assignmentRegistration,
                        out record,
                        out registration))
                {
                    continue;
                }

                try
                {
                    await _cluster.FaultPlan.ApplyAsync(
                        new KafkaFaultScope(
                            KafkaFaultOperation.ShareConsume,
                            partition.Topic,
                            partition.Partition,
                            _options.GroupId),
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _cluster.RollbackShareRecordAcquisition(
                        _options.GroupId,
                        _memberId,
                        registration,
                        partition,
                        record);
                    throw;
                }

                if (!_cluster.TryCompleteShareRecordAcquisition(
                        _options.GroupId,
                        _memberId,
                        registration,
                        partition,
                        record,
                        out deliveryCount))
                {
                    _cluster.RollbackShareRecordAcquisition(
                        _options.GroupId,
                        _memberId,
                        registration,
                        partition,
                        record);
                    continue;
                }
            }
            else if (!TryAcquireRecord(
                         partition,
                         assignmentRegistration,
                         out record,
                         out deliveryCount,
                         out registration))
            {
                continue;
            }

            ShareConsumeResult<TKey, TValue> result;
            try
            {
                result = _requiresAsyncDeserialization
                    ? await ToShareResultAsync(record, deliveryCount, cancellationToken).ConfigureAwait(false)
                    : ToShareResult(record, deliveryCount);
            }
            catch (Exception exception)
            {
                OnDeserializationFailed(partition, record, deliveryCount, exception, registration);
                throw;
            }

            return RegisterPending(partition, record, deliveryCount, result, registration);
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasPotentialFault(KafkaFaultOperation operation)
    {
        if (_cluster.FaultPlan is not KafkaFaultPlan indexedPlan)
        {
            return true;
        }

        int version = indexedPlan.ShareFaultIndexVersion;
        if (Volatile.Read(ref _shareFaultIndexVersion) != version)
        {
            return RefreshShareFaultIndex(indexedPlan, operation);
        }

        return (Volatile.Read(ref _shareFaultOperationMask) & (1 << (int)operation)) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasPotentialFault(KafkaFaultOperation operation, TopicPartition partition)
    {
        return _cluster.FaultPlan is not KafkaFaultPlan indexedPlan ||
        indexedPlan.HasPotentialShareMatch(
            operation,
            partition.Topic,
            partition.Partition,
            _options.GroupId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool RefreshShareFaultIndex(KafkaFaultPlan faultPlan, KafkaFaultOperation operation)
    {
        lock (_gate)
        {
            int version;
            int operationMask;
            do
            {
                version = faultPlan.ShareFaultIndexVersion;
                operationMask = 0;
                if (faultPlan.HasPotentialShareMatch(
                        KafkaFaultOperation.ShareConsume,
                        _options.GroupId,
                        _assignment))
                {
                    operationMask |= 1 << (int)KafkaFaultOperation.ShareConsume;
                }

                if (faultPlan.HasPotentialShareMatch(
                        KafkaFaultOperation.ShareAcknowledge,
                        _options.GroupId,
                        _assignment))
                {
                    operationMask |= 1 << (int)KafkaFaultOperation.ShareAcknowledge;
                }
            }
            while (version != faultPlan.ShareFaultIndexVersion);

            Volatile.Write(ref _shareFaultOperationMask, operationMask);
            Volatile.Write(ref _shareFaultIndexVersion, version);
            return (operationMask & (1 << (int)operation)) != 0;
        }
    }

    private void RefreshAssignment()
    {
        if (Volatile.Read(ref _assignmentTopologyVersion) == _cluster.TopologyVersion)
        {
            return;
        }

        lock (_gate)
        {
            RefreshAssignmentUnderLock();
        }
    }

    private void RefreshAssignmentUnderLock()
    {
        // Read the version first: a change during the refresh then causes another refresh.
        long version = _cluster.TopologyVersion;
        if (_registration is null || _assignmentTopologyVersion == version)
        {
            return;
        }

        ClearAssignmentUnderLock();
        foreach (string topic in _subscription)
        {
            if (!_cluster.TryGetTopicPartitionCount(topic, out int partitionCount))
            {
                _missingTopics.Add(topic);
                continue;
            }

            for (int partition = 0; partition < partitionCount; partition++)
            {
                _assignment.Add(new TopicPartition(topic, partition));
            }
        }

        Volatile.Write(ref _assignmentTopologyVersion, version);
    }

    private void ClearAssignmentUnderLock()
    {
        _assignment.Clear();
        _missingTopics.Clear();
        Volatile.Write(ref _assignmentTopologyVersion, -1);
        Volatile.Write(ref _shareFaultIndexVersion, -1);
    }

    private TopicPartition[] OrderedAssignment(out ShareGroupMemberRegistration? registration)
    {
        lock (_gate)
        {
            registration = _registration;
            return _assignment
                .OrderBy(item => item.Topic, StringComparer.Ordinal)
                .ThenBy(item => item.Partition)
                .ToArray();
        }
    }

    // A broker hands out a batch, so a released record comes back only after the records fetched with it.
    private long GetFirstOffset(TopicPartition partition)
    {
        lock (_gate)
        {
            return _offsetsAfterFailure.GetValueOrDefault(partition);
        }
    }

    private bool OfferFailedRecordsAgain()
    {
        lock (_gate)
        {
            bool skipped = _offsetsAfterFailure.Count != 0;
            _offsetsAfterFailure.Clear();
            return skipped;
        }
    }

    private bool TryAcquireRecord(
        TopicPartition partition,
        ShareGroupMemberRegistration? registration,
        out InMemoryRecord record,
        out int deliveryCount,
        out ShareGroupMemberRegistration acquiredRegistration)
    {
        if (registration is null)
        {
            record = null!;
            deliveryCount = 0;
            acquiredRegistration = null!;
            return false;
        }

        acquiredRegistration = registration;
        return _cluster.TryAcquireShareRecord(
            _options.GroupId,
            _memberId,
            registration,
            partition,
            GetFirstOffset(partition),
            out record,
            out deliveryCount);
    }

    private bool TryAcquireRecordForFault(
        TopicPartition partition,
        ShareGroupMemberRegistration? registration,
        out InMemoryRecord record,
        out ShareGroupMemberRegistration acquiredRegistration)
    {
        if (registration is null)
        {
            record = null!;
            acquiredRegistration = null!;
            return false;
        }

        acquiredRegistration = registration;
        return _cluster.TryAcquireShareRecordForFault(
            _options.GroupId,
            _memberId,
            registration,
            partition,
            GetFirstOffset(partition),
            out record);
    }

    /// <summary>
    /// Releases a record acquired for delivery that never became a pending result — a deserializer
    /// threw or was cancelled. Without this the lease has no owner in <c>_pending</c>, so no
    /// acknowledge, commit, unsubscribe or close path can ever release it and the record stays
    /// unavailable to the group's other members.
    /// </summary>
    private void ReleaseAcquiredRecord(
        InMemoryRecord record,
        ShareGroupMemberRegistration registration)
    {
        _cluster.ReleaseShareRecords(
            _options.GroupId,
            _memberId,
            registration,
            [record]);
    }

    /// <summary>
    /// Keeps a record that was rejected by its deserializer pending as released, so the caller can still
    /// acknowledge it before the next poll or commit. Releases it at once for any other failure.
    /// </summary>
    private void OnDeserializationFailed(
        TopicPartition partition,
        InMemoryRecord record,
        int deliveryCount,
        Exception exception,
        ShareGroupMemberRegistration registration)
    {
        if (exception is not RecordDeserializationException failure)
        {
            ReleaseAcquiredRecord(record, registration);
            return;
        }

        var result = ShareConsumeResult<TKey, TValue>.CreateUndeserialized(failure, deliveryCount, acquisitionTopic: null);
        failure.ShareRecord = result;
        lock (_gate)
        {
            _offsetsAfterFailure[partition] = record.Offset + 1;
        }

        _ = RegisterPending(partition, record, deliveryCount, result, registration, AcknowledgeType.Release);
    }

    private static RecordDeserializationException CreateDeserializationException(
        DeserializationExceptionOrigin origin,
        InMemoryRecord record,
        Exception innerException)
    {
        return new RecordDeserializationException(
            origin,
            new TopicPartition(record.Topic, record.Partition),
            record.Offset,
            record.TimestampMs,
            TimestampType.CreateTime,
            record.IsKeyNull ? (ReadOnlyMemory<byte>?)null : record.Key,
            record.IsValueNull ? (ReadOnlyMemory<byte>?)null : record.Value,
            record.Headers,
            innerException);
    }

    private ShareConsumeResult<TKey, TValue>? RegisterPending(
        TopicPartition partition,
        InMemoryRecord record,
        int deliveryCount,
        ShareConsumeResult<TKey, TValue> result,
        ShareGroupMemberRegistration registration,
        AcknowledgeType? acknowledgement = null)
    {
        var pending = new PendingShareRecord(partition, record, deliveryCount);
        if (acknowledgement is { } type)
        {
            pending.AcknowledgeType = type;
        }

        bool disposed;

        lock (_gate)
        {
            disposed = _disposed;
            if (!disposed && ReferenceEquals(_registration, registration) &&
                _cluster.IsCurrentShareRecord(_options.GroupId, registration, record))
            {
                _pending[result] = pending;
                return result;
            }
        }

        ReleaseAcquiredRecord(record, registration);
        if (disposed)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }

        return null;
    }

    private async ValueTask<ShareConsumeResult<TKey, TValue>> ToShareResultAsync(
        InMemoryRecord record,
        int deliveryCount,
        CancellationToken cancellationToken)
    {
        Headers? serializationHeaders = _keyUsesRecordHeaders || _valueUsesRecordHeaders
            ? new Headers(record.Headers)
            : null;
        TKey? key;
        TValue? value;
        DeserializationExceptionOrigin origin = DeserializationExceptionOrigin.Key;
        try
        {
            key = record.IsKeyNull
                ? default
                : await InMemoryDeserializer.DeserializeAsync(
                    _asyncKeyDeserializer,
                    _keyDeserializer,
                    record.Key,
                    Context(
                        record.Topic,
                        SerializationComponent.Key,
                        _keyUsesRecordHeaders ? serializationHeaders : null,
                        isNull: false),
                    cancellationToken).ConfigureAwait(false);

            origin = DeserializationExceptionOrigin.Value;
            value = await InMemoryDeserializer.DeserializeAsync(
                _asyncValueDeserializer,
                _valueDeserializer,
                record.IsValueNull ? ReadOnlyMemory<byte>.Empty : record.Value,
                Context(
                    record.Topic,
                    SerializationComponent.Value,
                    _valueUsesRecordHeaders ? serializationHeaders : null,
                    isNull: record.IsValueNull,
                    keyData: record.Key,
                    isKeyNull: record.IsKeyNull),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw CreateDeserializationException(origin, record, exception);
        }

        return new ShareConsumeResult<TKey, TValue>
        {
            Topic = record.Topic,
            Partition = record.Partition,
            Offset = record.Offset,
            Key = key,
            Value = value,
            Headers = record.Headers,
            TimestampMs = record.TimestampMs,
            DeliveryCount = deliveryCount
        };
    }

    private ShareConsumeResult<TKey, TValue> ToShareResult(InMemoryRecord record, int deliveryCount)
    {
        Headers? serializationHeaders = _keyUsesRecordHeaders || _valueUsesRecordHeaders
            ? new Headers(record.Headers)
            : null;
        TKey? key;
        TValue? value;
        DeserializationExceptionOrigin origin = DeserializationExceptionOrigin.Key;
        try
        {
            key = record.IsKeyNull
                ? default
                : _keyDeserializer.Deserialize(
                    record.Key,
                    Context(
                        record.Topic,
                        SerializationComponent.Key,
                        _keyUsesRecordHeaders ? serializationHeaders : null,
                        isNull: false));

            origin = DeserializationExceptionOrigin.Value;
            value = record.IsValueNull
                ? _valueDeserializer.Deserialize(
                    ReadOnlyMemory<byte>.Empty,
                    Context(
                        record.Topic,
                        SerializationComponent.Value,
                        _valueUsesRecordHeaders ? serializationHeaders : null,
                        isNull: true,
                        keyData: record.Key,
                        isKeyNull: record.IsKeyNull))
                : _valueDeserializer.Deserialize(
                    record.Value,
                    Context(
                        record.Topic,
                        SerializationComponent.Value,
                        _valueUsesRecordHeaders ? serializationHeaders : null,
                        isNull: false,
                        keyData: record.Key,
                        isKeyNull: record.IsKeyNull));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw CreateDeserializationException(origin, record, exception);
        }

        return new ShareConsumeResult<TKey, TValue>
        {
            Topic = record.Topic,
            Partition = record.Partition,
            Offset = record.Offset,
            Key = key,
            Value = value,
            Headers = record.Headers,
            TimestampMs = record.TimestampMs,
            DeliveryCount = deliveryCount
        };
    }

    private bool IsCurrentRecord(PendingShareRecord record)
    {
        return _registration is { } registration &&
        _cluster.IsCurrentShareRecord(_options.GroupId, registration, record.Record);
    }

    private void RemoveInvalidPendingUnderLock()
    {
        foreach (KeyValuePair<ShareConsumeResult<TKey, TValue>, PendingShareRecord> pair in _pending)
        {
            if (!IsCurrentRecord(pair.Value))
            {
                _pending.Remove(pair.Key);
            }
        }
    }

    private void ReleasePendingUnderLock()
    {
        _offsetsAfterFailure.Clear();
        if (_pending.Count == 0)
        {
            return;
        }

        _cluster.ReleaseShareRecords(
            _options.GroupId,
            _memberId,
            _registration!,
            BuildCompletedRecords(_pending.Values));
        _pending.Clear();
    }

    private void UnregisterShareGroupMemberUnderLock()
    {
        if (_registration is not { } registration)
        {
            return;
        }

        _cluster.UnregisterShareGroupMember(_options.GroupId, _memberId, registration);
        _registration = null;
    }

    private void EnsureSnapshotCapacity(int count)
    {
        if (_commitSnapshot.Length < count)
        {
            Array.Resize(ref _commitSnapshot, count);
        }
    }

    private void EnsureCommitRecordCapacity(int count)
    {
        if (_commitRecords.Length < count)
        {
            Array.Resize(ref _commitRecords, count);
        }

        if (_completedRecords.Length < count)
        {
            Array.Resize(ref _completedRecords, count);
        }

        if (_options.DeadLetterQueueTopic is not null && _deadLetterEligible.Length < count)
        {
            Array.Resize(ref _deadLetterEligible, count);
        }
    }

    private void CompleteRecords(int recordCount)
    {
        for (int index = 0; index < recordCount; index++)
        {
            PendingShareRecord record = _commitRecords[index];
            _completedRecords[index] = new InMemoryShareRecordCompletion(
                record.Record,
                record.AcknowledgeType);
        }

        _cluster.CompleteShareRecords(
            _options.GroupId,
            _memberId,
            _registration!,
            _completedRecords,
            recordCount,
            _deadLetterEligible);

        for (int index = 0; index < recordCount; index++)
        {
            PendingShareRecord record = _commitRecords[index];
            if (record.AcknowledgeType == AcknowledgeType.Renew)
            {
                record.CompleteRenewal();
            }
        }

        if (_options.DeadLetterQueueTopic is not { } deadLetterQueueTopic)
        {
            return;
        }

        // KIP-1191: the broker writes each rejected record to the group's dead-letter topic.
        for (int index = 0; index < recordCount; index++)
        {
            PendingShareRecord record = _commitRecords[index];
            if (_deadLetterEligible[index])
            {
                _cluster.AppendShareDeadLetterRecord(
                    deadLetterQueueTopic,
                    _options.DeadLetterQueueCopyRecord,
                    _options.GroupId,
                    record.Record,
                    record.DeliveryCount);
            }
        }
    }

    private static InMemoryRecord[] BuildCompletedRecords(IEnumerable<PendingShareRecord> records)
    {
        return records
            .Select(record => record.Record)
            .ToArray();
    }

    private static SerializationContext Context(
        string topic,
        SerializationComponent component,
        Headers? headers,
        bool isNull,
        ReadOnlyMemory<byte> keyData = default,
        bool isKeyNull = false)
    {
        return new()
        {
            Topic = topic,
            Component = component,
            Headers = headers,
            KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull),
            IsNull = isNull
        };
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class PendingShareRecord
    {
        public PendingShareRecord(TopicPartition topicPartition, InMemoryRecord record, int deliveryCount)
        {
            TopicPartition = topicPartition;
            Record = record;
            DeliveryCount = deliveryCount;
        }

        public TopicPartition TopicPartition
        {
            get;
        }
        public InMemoryRecord Record
        {
            get;
        }
        public int DeliveryCount
        {
            get;
        }
        public long Offset => Record.Offset;
        // Only implicit mode accepts a provisional delivery. Close releases it in either mode.
        private const AcknowledgeType ImplicitDelivery = (AcknowledgeType)byte.MaxValue;
        public AcknowledgeType AcknowledgeType
        {
            get; set;
        } = ImplicitDelivery;
        public bool HasAcknowledgement => AcknowledgeType != ImplicitDelivery;
        public bool IsRenewed
        {
            get; set;
        }

        public void ResolveImplicitAcknowledgement(bool closing, ShareAcknowledgementMode mode)
        {
            if (!HasAcknowledgement && (closing || mode == ShareAcknowledgementMode.Implicit))
            {
                AcknowledgeType = closing ? AcknowledgeType.Release : AcknowledgeType.Accept;
            }
        }

        public void CompleteRenewal()
        {
            AcknowledgeType = ImplicitDelivery;
            IsRenewed = true;
        }
    }
}
