using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using Dekaf.Serialization;
using Dekaf.Telemetry;

namespace Dekaf.Testing;

/// <summary>
/// In-memory <see cref="IKafkaConsumer{TKey,TValue}"/> backed by an <see cref="InMemoryKafkaCluster"/>.
/// </summary>
public sealed partial class InMemoryConsumer<TKey, TValue> :
    IKafkaConsumer<TKey, TValue>,
    IBoundedKafkaConsumer<TKey, TValue>,
    IConsumerPositions,
    IConsumerCommittedOffsets,
    IConsumerLag,
    IConsumerPartitions,
    IConsumerOffsets,
    IConsumerBatchOffsetStore,
    IConsumerOffsetStoreTimingConfiguration,
    IInMemoryConsumerSubscription,
    IConsumerFetchControl,
    IProcessingRetryPolicySource
{
    // Position of an assigned partition that has no start offset yet: the partition does not exist, or the group
    // has no committed offset under AutoOffsetReset.None. The next consume call resolves it or throws.
    private const long NoStartPosition = -3;

    private readonly record struct SnapshotPartitionBound(
        TopicPartition Partition,
        long EndOffset);

    private readonly record struct PendingAutoCommitAdvancement(
        long Position,
        bool ResumePartition,
        TaskCompletionSource<CapturedAutoCommitProof> Completion,
        CapturedCommitOffsets CapturedCommit,
        bool Invalidated = false);

    private readonly record struct CapturedCommitOffsets(
        TopicPartitionOffset[] Offsets,
        int ConsumerGroupGeneration);

    private readonly record struct CapturedAutoCommitProof(
        TopicPartition Partition,
        long Position,
        CapturedCommitOffsets Commit,
        bool SharedWaiter,
        TaskCompletionSource<CapturedAutoCommitProof>? SharedWaiterCompletion);

    private readonly record struct ConsumeAttemptResult(
        ConsumeResult<TKey, TValue>? Result,
        bool StopPolling,
        bool Retry = false);

    private readonly record struct ConsumerSelectionVersion(
        int ConsumerState,
        int ConsumerGroupGeneration);

    private readonly object _gate = new();
    private readonly InMemoryKafkaCluster _cluster;
    private readonly KafkaFaultPlan? _indexedFaultPlan;
    private readonly IDeserializer<TKey> _keyDeserializer;
    private readonly IDeserializer<TValue> _valueDeserializer;
    // Non-null when the caller configured an IAsyncDeserializer for that component. The matching
    // synchronous slot then holds a throwing placeholder, mirroring KafkaConsumer: reaching it
    // means a consume path missed the asynchronous divert and must fail loudly.
    private readonly IAsyncDeserializer<TKey>? _asyncKeyDeserializer;
    private readonly IAsyncDeserializer<TValue>? _asyncValueDeserializer;
    private readonly bool _requiresAsyncDeserialization;
    private readonly bool _borrowStoredRecords;
    private readonly InMemoryConsumerOptions _options;
    private readonly ConsumerOptions _offsetResetOptions;
    private readonly HashSet<string> _subscription = new(StringComparer.Ordinal);
    private readonly HashSet<TopicPartition> _assignment = [];
    private readonly HashSet<TopicPartition> _paused = [];
    private IReadOnlyDictionary<TopicPartition, int> _assignmentOwnership = new Dictionary<TopicPartition, int>();
    private readonly Dictionary<TopicPartition, long> _positions = [];
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _storedOffsets = [];
    private KafkaFaultScope[] _commitFaultScopes = new KafkaFaultScope[4];
    private TopicPartitionOffset[] _commitOffsets = new TopicPartitionOffset[4];
    private Dictionary<TopicPartition, PendingAutoCommitAdvancement>? _pendingAutoCommitAdvancements;
    private int _storedOffsetsVersion;
    private long _potentialFaultPlanVersion = -1;
    private int _potentialFaultConsumerStateVersion = -1;
    private int _potentialFaultConsumerGroupGeneration = -1;
    private int _potentialFaultStoredOffsetsVersion = -1;
    private bool _hasPotentialConsumerFault;
    private IReadOnlySet<TopicPartition>? _potentialFaultAssignment;
    private IReadOnlySet<TopicPartition>? _potentialFaultActiveResources;
    private int _potentialFaultAssignmentConsumerStateVersion = -1;
    private int _potentialFaultAssignmentConsumerGroupGeneration = -1;
    private TopicPartition[] _orderedAssignment = [];
    private int _orderedAssignmentConsumerStateVersion = -1;
    private int _orderedAssignmentConsumerGroupGeneration = -1;
    private int _committableOffsetConsumerStateVersion = -1;
    private int _committableOffsetConsumerGroupGeneration = -1;
    private int _committableOffsetStoredOffsetsVersion = -1;
    private bool _hasCommittableStoredOffset;
    // In-doubt record under OffsetStoreTiming.AfterProcessing: delivered but not yet proven
    // processed. Staged for commit only when the next consume call or an explicit commit
    // proves it; an unwind (or close) leaves it unstaged so it is redelivered.
    private TopicPartition _inDoubtPartition;
    private long _inDoubtNextOffset = -1;
    // Wakes a shared ConsumeAsync stream after the commit-proof owner aborts. The next
    // poll consumes this marker and retries the unchanged in-doubt proof.
    private TopicPartition _retryInDoubtPartition;
    private long _retryInDoubtNextOffset = -1;
    private int _consumerStateVersion;
    private bool _snapshotActive;
    private readonly string? _groupId;
    private readonly string? _memberId;
    private int _consumerGroupGeneration = -1;
    private long _consumerGroupRegistrationId;
    private string? _subscriptionPattern;
    private Regex? _subscriptionRegex;
    private Func<string, bool>? _topicFilter;
    private long _subscriptionTopologyVersion = -1;
    private Dictionary<string, Guid> _subscriptionTopicIds = new(StringComparer.Ordinal);
    private TaskCompletionSource? _autoCommitAdvancementWaiterEntered;
    private Task? _closeTask;
    private bool _disposed;
    // Async-only header state stays at the cold field tail so synchronous consume layout remains stable.
    private readonly bool _keyUsesRecordHeaders;
    private readonly bool _valueUsesRecordHeaders;
    private readonly Headers? _asyncDeserializationHeaders;
    // Rebalance listener state: the partitions last reported as assigned, the consumer state
    // version they were computed at, and an Unsubscribe revocation that completed asynchronously.
    private readonly CompositeRebalanceListener? _rebalanceListener;
    private readonly HashSet<TopicPartition> _listenerAssignment = [];
    // Partitions of an interrupted assignment that at least one listener was told about. They are
    // assigned again to the listeners that did not complete it, or revoked if they leave first.
    private readonly HashSet<TopicPartition> _partialListenerAssignment = [];
    // Ownership token each reported partition had, so a partition lost and regained between consume calls is reported again.
    private readonly Dictionary<TopicPartition, int> _listenerOwnership = [];
    // The consumer whose rebalance callback is running on this async flow, so a callback that
    // closes or unsubscribes does not wait for itself.
    private static readonly AsyncLocal<object?> s_rebalanceCallbackOwner = new();
    // Whether that callback reports lost partitions, which the member can no longer commit.
    private static readonly AsyncLocal<bool> s_isLostCallback = new();
    // Set when a transition ends an evicted subscription before the listener saw the loss.
    private bool _listenerAssignmentLost;
    private int _listenerConsumerStateVersion = -1;
    private bool _leavingGroup;
    private Task? _pendingRebalanceCallback;
    // Callbacks a consume call is running; leaving the group waits for them, as KafkaConsumer serializes rebalance callbacks.
    private Task<RebalanceDeliveryOutcome>? _activeRebalanceDelivery;
    // Incremented when leaving the group takes its snapshot, so a delivery that started earlier hands
    // its unfinished partitions to the leave instead of restoring them.
    private int _listenerLeaveVersion;
    // Offsets the revoked partitions held, committed by CommitAsync until the revocation callback returns.
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _departingOffsets = [];

    [ThreadStatic]
    private static Action? s_afterLagWatermarkReadForTest;

    internal static Action? AfterLagWatermarkReadForTest
    {
        get
        {
            return s_afterLagWatermarkReadForTest;
        }
        set
        {
            s_afterLagWatermarkReadForTest = value;
        }
    }

    public InMemoryConsumer(InMemoryKafkaCluster cluster)
        : this(
            cluster,
            InMemorySerdeResolver.Deserializer<TKey>(),
            InMemorySerdeResolver.Deserializer<TValue>(),
            new InMemoryConsumerOptions())
    {
    }

    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        InMemoryConsumerOptions options)
        : this(
            cluster,
            InMemorySerdeResolver.Deserializer<TKey>(),
            InMemorySerdeResolver.Deserializer<TValue>(),
            options)
    {
    }

    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryConsumerOptions())
    {
    }

    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        InMemoryConsumerOptions options)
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
    /// Creates a consumer that awaits <see cref="IAsyncDeserializer{T}"/> for both components.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a consumer that awaits <see cref="IAsyncDeserializer{T}"/> for both components.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer,
        InMemoryConsumerOptions options)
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
    /// Creates a consumer with a synchronous key deserializer and an asynchronous value deserializer.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a consumer with a synchronous key deserializer and an asynchronous value deserializer.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey> keyDeserializer,
        IAsyncDeserializer<TValue> valueDeserializer,
        InMemoryConsumerOptions options)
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
    /// Creates a consumer with an asynchronous key deserializer and a synchronous value deserializer.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer)
        : this(cluster, keyDeserializer, valueDeserializer, new InMemoryConsumerOptions())
    {
    }

    /// <summary>
    /// Creates a consumer with an asynchronous key deserializer and a synchronous value deserializer.
    /// </summary>
    public InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IAsyncDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        InMemoryConsumerOptions options)
        : this(
            cluster,
            keyDeserializer: null,
            InMemorySerdeResolver.Required(valueDeserializer, nameof(valueDeserializer)),
            InMemorySerdeResolver.Required(keyDeserializer, nameof(keyDeserializer)),
            asyncValueDeserializer: null,
            options)
    {
    }

    private InMemoryConsumer(
        InMemoryKafkaCluster cluster,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer,
        IAsyncDeserializer<TKey>? asyncKeyDeserializer,
        IAsyncDeserializer<TValue>? asyncValueDeserializer,
        InMemoryConsumerOptions options)
    {
        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
        _indexedFaultPlan = _cluster.FaultPlan as KafkaFaultPlan;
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
        _borrowStoredRecords = CanBorrowStoredInput(_keyDeserializer, asyncKeyDeserializer) &&
                              CanBorrowStoredInput(_valueDeserializer, asyncValueDeserializer);
        _asyncDeserializationHeaders = _requiresAsyncDeserialization
                                       && (_keyUsesRecordHeaders || _valueUsesRecordHeaders)
            ? new Headers(2)
            : null;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        // A single listener is wrapped too, so its interrupted assignments are tracked the same way.
        _rebalanceListener = options.RebalanceListener switch
        {
            null => null,
            CompositeRebalanceListener composite => composite,
            { } listener => new CompositeRebalanceListener([listener])
        };
        // Match KafkaConsumer, which treats an empty GroupId as "no consumer group"
        // (no coordinator, no commits). Normalizing here keeps every group-dependent
        // code path in this class consistent with production behavior.
        _groupId = string.IsNullOrEmpty(options.GroupId) ? null : options.GroupId;
        _memberId = _groupId is null ? null : options.MemberId ?? Guid.NewGuid().ToString("N");
        _offsetResetOptions = new ConsumerOptions
        {
            BootstrapServers = [],
            GroupId = _groupId,
            AutoOffsetReset = options.AutoOffsetReset,
            AutoOffsetResetDuration = options.AutoOffsetResetDuration
        };
    }

    public IReadOnlySet<string> Subscription
    {
        get
        {
            lock (_gate)
            {
                RefreshSubscriptionUnderLock();
                return _subscription.ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    public string? SubscriptionPattern
    {
        get
        {
            lock (_gate)
            {
                return _subscriptionPattern;
            }
        }
    }

    public IReadOnlySet<TopicPartition> Assignment
    {
        get
        {
            lock (_gate)
            {
                return GetCurrentAssignmentUnderLock().ToHashSet();
            }
        }
    }

    public IReadOnlySet<TopicPartition> Paused
    {
        get
        {
            lock (_gate)
            {
                _ = GetCurrentAssignmentUnderLock();
                var paused = _paused.ToHashSet();
                if (_pendingAutoCommitAdvancements is not null)
                {
                    foreach ((TopicPartition partition, PendingAutoCommitAdvancement pending) in _pendingAutoCommitAdvancements)
                    {
                        if (pending.ResumePartition)
                        {
                            paused.Remove(partition);
                        }
                    }
                }

                return paused;
            }
        }
    }

    public string? MemberId => _memberId;

    public ConsumerGroupMetadata? ConsumerGroupMetadata
    {
        get
        {
            lock (_gate)
            {
                return _groupId is null || _memberId is null || _consumerGroupGeneration < 0
                    ? null
                    : new ConsumerGroupMetadata
                    {
                        GroupId = _groupId,
                        GenerationId = _consumerGroupGeneration,
                        MemberId = _memberId,
                        GroupInstanceId = _options.GroupInstanceId
                    };
            }
        }
    }

    public IConsumerPositions Positions => this;

    public IConsumerPartitions Partitions => this;

    public IConsumerOffsets Offsets => this;

    OffsetCommitMode IConsumerCommitConfiguration.OffsetCommitMode => _options.OffsetCommitMode;

    bool IConsumerCommitConfiguration.EnableAutoOffsetStore => _options.EnableAutoOffsetStore;

    bool IConsumerCommitConfiguration.HasConsumerGroup => _groupId is not null;

    IRetryPolicy? IProcessingRetryPolicySource.RetryPolicy => _options.RetryPolicy;

    bool IConsumerOffsetStoreTimingConfiguration.StoresOffsetsOnDelivery =>
        _options.EnableAutoOffsetStore &&
        _options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery;

    IReadOnlySet<TopicPartition> IConsumerPartitions.Assignment => Assignment;

    IReadOnlySet<TopicPartition> IConsumerPartitions.Paused => Paused;

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return ValueTask.CompletedTask;
    }

    public void Subscribe(params string[] topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        SubscribeTopics(topics, topicFilter: null);
    }

    private void SubscribeTopics(string[] topics, Func<string, bool>? topicFilter)
    {
        ThrowIfDisposed();
        SubscriptionGroupValidator.ThrowIfNoGroup(_groupId);

        string[] subscription = topics
            .Where(topic => !string.IsNullOrWhiteSpace(topic))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            ApplyGroupTransitionFaults();
            ThrowIfDisposed();
            ObserveListenerMembershipLossUnderLock();
            IReadOnlySet<TopicPartition>? retainable = GetSubscribedAssignmentUnderLock();
            _subscriptionPattern = null;
            _subscriptionRegex = null;
            _topicFilter = topicFilter;
            _subscription.Clear();
            foreach (string topic in subscription)
            {
                _subscription.Add(topic);
            }

            RefreshSubscriptionUnderLock(replaceAssignment: true, retainable);
            RegisterConsumerGroupMemberUnderLock();
        }
    }

    /// <summary>
    /// The partitions a subscribed consumer keeps the position of when it subscribes again, or null
    /// when it was not subscribed. Called before the subscription changes.
    /// </summary>
    private IReadOnlySet<TopicPartition>? GetSubscribedAssignmentUnderLock()
    {
        return _subscriptionTopologyVersion < 0 ? null : GetCurrentAssignmentUnderLock();
    }

    public void Subscribe(Func<string, bool> topicFilter)
    {
        ArgumentNullException.ThrowIfNull(topicFilter);
        ThrowIfDisposed();

        SubscribeTopics([], topicFilter);
    }

    public void SubscribePattern(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("Subscription pattern must be specified.", nameof(pattern));
        }

        if (string.IsNullOrWhiteSpace(_groupId))
        {
            throw new InvalidOperationException("Server-side regex subscriptions require a consumer group ID.");
        }

        ThrowIfDisposed();

        Regex regex = CreateTopicRegex(pattern);
        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            ApplyGroupTransitionFaults();
            ThrowIfDisposed();
            ObserveListenerMembershipLossUnderLock();
            IReadOnlySet<TopicPartition>? retainable = GetSubscribedAssignmentUnderLock();
            _subscriptionPattern = pattern;
            _subscriptionRegex = regex;
            _topicFilter = null;
            _subscription.Clear();
            RefreshSubscriptionUnderLock(replaceAssignment: true, retainable);
            RegisterConsumerGroupMemberUnderLock();
        }
    }

    public void Unsubscribe()
    {
        ThrowIfDisposed();

        // The listener's commit includes the offsets the departing partitions held now, even when
        // the callback completes asynchronously; the next consume or close call awaits it.
        // A failed transition also keeps the started callback pending, so later calls await it.
        ValueTask revocation = StartListenerRevocation(closing: false, CancellationToken.None);
        Task? pending = null;
        try
        {
            UnsubscribeCore();
        }
        finally
        {
            lock (_gate)
            {
                _leavingGroup = _disposed;
            }

            if (!revocation.IsCompleted)
            {
                pending = revocation.AsTask();
                Volatile.Write(ref _pendingRebalanceCallback, pending);
            }
        }

        if (pending is not null)
        {
            return;
        }

        revocation.GetAwaiter().GetResult();
    }

    private void UnsubscribeCore()
    {
        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            if (_groupId is not null)
            {
                ApplyGroupTransitionFaultUnderLock(KafkaFaultOperation.Rebalance);
            }

            _subscriptionPattern = null;
            _subscriptionRegex = null;
            _topicFilter = null;
            _subscriptionTopologyVersion = -1;
            _subscriptionTopicIds.Clear();
            _subscription.Clear();
            _assignment.Clear();
            _paused.Clear();
            _positions.Clear();
            MarkAllRepositionedUnderLock();
            _storedOffsets.Clear();
            _storedOffsetsVersion++;
            ClearInDoubtRecordUnderLock();
            _consumerStateVersion++;
            UnregisterConsumerGroupMemberUnderLock();
        }
    }

#pragma warning disable CS8424 // Preserve shipped metadata; the returned async-iterator core performs token merging.
    public IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
#pragma warning restore CS8424
    {
        return new ConsumeStream(this, cancellationToken);
    }

    private async IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeCoreAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ResumeFetching();
        while (!cancellationToken.IsCancellationRequested)
        {
            ConsumeResult<TKey, TValue>? result = await ConsumeOneCoreAsync(
                Timeout.InfiniteTimeSpan,
                streaming: true,
                cancellationToken).ConfigureAwait(false);
            if (result is not { } consumed)
            {
                await WaitForCurrentAutoCommitDeliveryAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            yield return consumed;

            // Resuming after the yield proves that the caller processed this record.
            // Do this before the loop observes cancellation, matching KafkaConsumer.
            ThrowIfDisposed();
            CapturedAutoCommitProof? capturedProof = await ApplyInDoubtAutoCommitFaultAsync(
                CancellationToken.None).ConfigureAwait(false);
            ThrowIfDisposed();
            if (capturedProof is { SharedWaiter: true })
            {
                await WaitForSharedAutoCommitDeliveryAsync(
                    capturedProof.Value,
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            ProveInDoubtRecord(capturedProof);
        }
    }

    private void ProveInDoubtRecord(CapturedAutoCommitProof? capturedProof)
    {
        try
        {
            lock (_gate)
            {
                ProveInDoubtRecordUnderLock(capturedProof);
            }
        }
        finally
        {
            CompleteSharedAutoCommitWaiters(capturedProof);
        }
    }

    private sealed class ConsumeStream(InMemoryConsumer<TKey, TValue> consumer, CancellationToken sourceToken)
        : IAsyncEnumerable<ConsumeResult<TKey, TValue>>, IProcessedRecordStream, IBufferedBatchStream<TKey, TValue>
    {
        public IAsyncEnumerator<ConsumeResult<TKey, TValue>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            consumer.ThrowIfBufferedBatchActive();
            return consumer.ConsumeCoreAsync(sourceToken).GetAsyncEnumerator(cancellationToken);
        }

        public IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> Batch(int batchSize)
        {
            return consumer.ConsumeBufferedBatchesAsync(batchSize, sourceToken);
        }

        public async ValueTask MarkLastRecordProcessedAsync()
        {
            // The loop body can close the consumer on its last record, as with KafkaConsumer.
            if (consumer._disposed)
            {
                return;
            }

            CapturedAutoCommitProof? capturedProof = await consumer.ApplyInDoubtAutoCommitFaultAsync(
                CancellationToken.None).ConfigureAwait(false);
            consumer.ThrowIfDisposed();

            // A concurrent consume call that proves the same record also commits it.
            if (capturedProof is not { SharedWaiter: true })
            {
                consumer.ProveInDoubtRecord(capturedProof);
            }
        }
    }

    public async IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeSnapshotAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        SnapshotPartitionBound[] partitions;
        int consumerStateVersion;
        int consumerGroupGeneration;
        // Report assignment changes before capturing the snapshot bounds, as the single-record
        // path does, so the listener can seek first. The capture lock rechecks after refreshing
        // ownership and repeats delivery for a change made during a callback or before the lock.
        while (true)
        {
            await UpdateGroupMembershipAsync(cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                ThrowIfDisposed();
                if (_snapshotActive)
                {
                    throw new InvalidOperationException(
                        "Only one snapshot enumeration can be active on a consumer.");
                }

                IReadOnlySet<TopicPartition> assignment = GetCurrentAssignmentUnderLock(out consumerGroupGeneration);
                if (_rebalanceListener is not null && !_leavingGroup &&
                    _listenerConsumerStateVersion != _consumerStateVersion)
                {
                    continue;
                }

                _snapshotActive = true;
                try
                {
                    ThrowIfStartPartitionMissingUnderLock(assignment);
                    partitions = new SnapshotPartitionBound[assignment.Count];
                    int partitionIndex = 0;
                    foreach (TopicPartition partition in assignment)
                    {
                        if (_paused.Contains(partition))
                        {
                            throw new InvalidOperationException(
                                $"Cannot start a snapshot while assigned partition {partition} is paused.");
                        }

                        if (!_cluster.TryGetWatermarks(partition, _options.IsolationLevel, out WatermarkOffsets watermarks))
                        {
                            throw InMemoryKafkaCluster.CreateNoLeaderException(partition);
                        }

                        partitions[partitionIndex++] = new SnapshotPartitionBound(partition, watermarks.High);
                    }

                    Array.Sort(partitions, static (left, right) =>
                    {
                        int topicComparison = StringComparer.Ordinal.Compare(
                            left.Partition.Topic,
                            right.Partition.Topic);
                        return topicComparison != 0
                            ? topicComparison
                            : left.Partition.Partition.CompareTo(right.Partition.Partition);
                    });
                    consumerStateVersion = _consumerStateVersion;
                }
                catch
                {
                    _snapshotActive = false;
                    throw;
                }

                break;
            }
        }

        try
        {
            bool applyRecordFaults = HasPotentialConsumerFault();
            int activePartitionIndex = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CapturedAutoCommitProof? capturedProof = await ApplyInDoubtAutoCommitFaultAsync(
                    cancellationToken).ConfigureAwait(false);
                ThrowIfDisposed();
                if (capturedProof is { SharedWaiter: true })
                {
                    ThrowSnapshotStateChanged();
                }

                TopicPartition partition;
                InMemoryRecord record;
                long position;
                bool complete;
                bool pendingAutoCommitAdvancement;
                try
                {
                    lock (_gate)
                    {
                        ThrowIfSnapshotStateChangedUnderLock(
                            consumerStateVersion,
                            consumerGroupGeneration);

                        ProveInDoubtRecordUnderLock(capturedProof);
                        complete = !TrySelectSnapshotRecordUnderLock(
                                partitions,
                                ref activePartitionIndex,
                                out partition,
                                out record,
                                out position,
                                out pendingAutoCommitAdvancement) &&
                            !pendingAutoCommitAdvancement;
                    }
                }
                finally
                {
                    CompleteSharedAutoCommitWaiters(capturedProof);
                }

                if (pendingAutoCommitAdvancement)
                {
                    await WaitForAutoCommitAdvancementAsync(
                        partition,
                        cancellationToken).ConfigureAwait(false);
                    applyRecordFaults = HasPotentialConsumerFault(
                        consumerStateVersion,
                        consumerGroupGeneration);
                    continue;
                }

                if (complete)
                {
                    CapturedCommitOffsets completionOffsets;
                    ValueTask commitFaultApplication;
                    lock (_gate)
                    {
                        ThrowIfSnapshotStateChangedUnderLock(
                            consumerStateVersion,
                            consumerGroupGeneration);
                        completionOffsets = CaptureStoredAutoCommitOffsetsUnderLock(
                            cancellationToken,
                            out commitFaultApplication);
                    }

                    await commitFaultApplication.ConfigureAwait(false);
                    lock (_gate)
                    {
                        ThrowIfSnapshotStateChangedUnderLock(
                            consumerStateVersion,
                            consumerGroupGeneration);
                        CommitCapturedOffsetsUnderLock(in completionOffsets);
                    }

                    yield break;
                }

                var fetchScope = new KafkaFaultScope(
                    KafkaFaultOperation.Fetch,
                    partition.Topic,
                    partition.Partition,
                    _groupId);
                if (applyRecordFaults && _cluster.FaultPlan.HasMatchingFault(fetchScope))
                {
                    await _cluster.FaultPlan.ApplyAsync(
                        fetchScope,
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfSnapshotStateChanged(
                        consumerStateVersion,
                        consumerGroupGeneration);
                }

                ConsumeResult<TKey, TValue> result = _requiresAsyncDeserialization
                    ? await ToConsumeResultAsync(
                        partition,
                        record,
                        cancellationToken).ConfigureAwait(false)
                    : ToConsumeResult(partition, record);

                applyRecordFaults = HasPotentialConsumerFault(
                    consumerStateVersion,
                    consumerGroupGeneration);

                var consumeScope = new KafkaFaultScope(
                    KafkaFaultOperation.Consume,
                    partition.Topic,
                    partition.Partition,
                    _groupId);
                if (applyRecordFaults && _cluster.FaultPlan.HasMatchingFault(consumeScope))
                {
                    await _cluster.FaultPlan.ApplyAsync(
                        consumeScope,
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfSnapshotStateChanged(
                        consumerStateVersion,
                        consumerGroupGeneration);
                }

                if (!TryPrepareSnapshotOnDeliveryAutoCommitFault(
                        partition,
                        position,
                        record.Offset + 1,
                        consumerStateVersion,
                        consumerGroupGeneration,
                        cancellationToken,
                        out bool hasAutoCommitReservation,
                        out ValueTask autoCommitFaultApplication))
                {
                    continue;
                }

                if (hasAutoCommitReservation)
                {
                    await ApplyOnDeliveryAutoCommitFaultAsync(
                        autoCommitFaultApplication,
                        partition,
                        position,
                        cancellationToken).ConfigureAwait(false);
                }

                bool positionAdvanced = hasAutoCommitReservation
                    ? TryAdvanceReservedSnapshotPosition(
                        partition,
                        record,
                        position,
                        consumerStateVersion,
                        consumerGroupGeneration)
                    : TryAdvanceSnapshotPosition(
                        partition,
                        record,
                        position,
                        consumerStateVersion,
                        consumerGroupGeneration);
                if (!positionAdvanced)
                {
                    continue;
                }

                yield return result;
                // The caller can add fault rules while enumeration is suspended at the yield.
                // Reuse the fault-cache state reads to validate the snapshot before a commit
                // fault can be consumed on the next iteration.
                applyRecordFaults = HasPotentialConsumerFault(
                    consumerStateVersion,
                    consumerGroupGeneration);
            }
        }
        finally
        {
            lock (_gate)
            {
                _snapshotActive = false;
            }
        }
    }

    public ValueTask<TopicPartitionOffset> SeekToTailAsync(
        TopicPartition partition,
        int offsetCount,
        CancellationToken cancellationToken = default)
    {
        if (offsetCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offsetCount), "Offset count cannot be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (!_cluster.TryGetWatermarks(partition, _options.IsolationLevel, out WatermarkOffsets watermarks))
        {
            return ValueTask.FromException<TopicPartitionOffset>(
                InMemoryKafkaCluster.CreateNoLeaderException(partition));
        }

        var resolved = new TopicPartitionOffset(
            partition.Topic,
            partition.Partition,
            Math.Max(watermarks.Low, watermarks.High - offsetCount));
        Seek(resolved);
        return ValueTask.FromResult(resolved);
    }

    public ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        return ConsumeOneCoreAsync(timeout, streaming: false, cancellationToken);
    }

    private async ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneCoreAsync(
        TimeSpan timeout,
        bool streaming,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        DateTimeOffset? deadline = timeout == Timeout.InfiniteTimeSpan ? (DateTimeOffset?)null : DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Observe the wake signal before checking, so a change after the check is not missed.
            Task recordsChanged = _cluster.ObserveRecordsChanged();
            // Read before checking too: a stop during the check signals the wait below and is retried.
            bool returnWhenEmpty = !streaming && IsFetchingStopped;
            await UpdateGroupMembershipAsync(cancellationToken).ConfigureAwait(false);

            if (!_requiresAsyncDeserialization && !HasPotentialConsumerFault())
            {
                if (TryConsumeOne(out ConsumeResult<TKey, TValue> result, out bool retry))
                {
                    return result;
                }

                if (retry)
                {
                    continue;
                }
            }
            else
            {
                ConsumeAttemptResult attempt = await TryConsumeOneAsync(cancellationToken).ConfigureAwait(false);
                if (attempt.Result is { } asyncResult)
                {
                    return asyncResult;
                }

                if (attempt.Retry)
                {
                    continue;
                }

                if (attempt.StopPolling)
                {
                    break;
                }
            }

            if (returnWhenEmpty)
            {
                break;
            }

            if (deadline is null)
            {
                await recordsChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDisposed();
                continue;
            }

            TimeSpan remaining = deadline.Value - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            try
            {
                await recordsChanged.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
                ThrowIfDisposed();
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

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

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string groupId = GetCommitGroupId();

        TopicPartitionOffset? inDoubtRecord;
        CapturedCommitOffsets capturedCommit;
        bool hasFaultApplication;
        ValueTask faultApplication;
        int rejoinVersion;
        lock (_gate)
        {
            rejoinVersion = _rejoinVersion;
            // Checked before the assignment is refreshed, which discards the offsets of a removed member.
            if (TryGetRemovedMemberOffsetUnderLock(out TopicPartitionOffset rejected))
            {
                throw InMemoryKafkaCluster.CreateCommitException(groupId, rejected, ErrorCode.UnknownMemberId);
            }

            _ = GetCurrentAssignmentUnderLock();
            StageBufferedBatchesUnderLock();
            StageUnprovenBatchUnderLock();
            inDoubtRecord = _inDoubtNextOffset >= 0
                ? new TopicPartitionOffset(
                    _inDoubtPartition.Topic,
                    _inDoubtPartition.Partition,
                    _inDoubtNextOffset)
                : null;
            TopicPartitionOffset? inDoubtCommitOffset = _options.EnableAutoOffsetStore
                ? inDoubtRecord
                : null;
            capturedCommit = CaptureCommitOffsetsUnderLock(inDoubtCommitOffset);
            hasFaultApplication = TryApplyMatchingCapturedCommitFault(
                groupId,
                capturedCommit.Offsets,
                cancellationToken,
                out faultApplication);
        }

        if (hasFaultApplication)
        {
            await faultApplication.ConfigureAwait(false);
            ThrowIfDisposed();
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (IsCapturedCommitCurrentUnderLock(in capturedCommit) &&
                inDoubtRecord is { } capturedInDoubt &&
                _inDoubtNextOffset == capturedInDoubt.Offset &&
                _inDoubtPartition.Topic == capturedInDoubt.Topic &&
                _inDoubtPartition.Partition == capturedInDoubt.Partition)
            {
                // Explicit commit proves the record that was in doubt when this call began.
                if (_options.EnableAutoOffsetStore)
                {
                    StoreOffsetUnderLock(capturedInDoubt);
                }

                ClearInDoubtRecordUnderLock();
            }

            if (capturedCommit.Offsets.Length != 0 && _rejoinVersion != rejoinVersion)
            {
                // The commit was sent for the membership that was removed while it was in flight.
                throw InMemoryKafkaCluster.CreateCommitException(groupId, capturedCommit.Offsets[0], ErrorCode.UnknownMemberId);
            }

            if (CommitCapturedOffsetsCoreUnderLock(in capturedCommit) is { } error)
            {
                throw error;
            }
        }
    }

    public async ValueTask CommitAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string groupId = GetCommitGroupId();
        IKafkaFaultPlan faultPlan = _cluster.FaultPlan;
        int rejoinVersion = Volatile.Read(ref _rejoinVersion);
        var offsetList = offsets as IReadOnlyList<TopicPartitionOffset>;
        if (faultPlan.Count == 0)
        {
            offsetList ??= offsets.ToArray();
            TopicPartitionOffsetValidator.Validate(offsetList, nameof(offsets));
            lock (_gate)
            {
                ThrowIfDisposed();
                CommitExplicitOffsetsUnderLock(groupId, offsetList);
            }

            return;
        }

        bool faultApplied = false;
        if (faultPlan is KafkaFaultPlan indexedPlan &&
            offsetList is null &&
            indexedPlan.HasPotentialMatch(KafkaFaultOperation.Commit, groupId))
        {
            offsetList = offsets.ToArray();
            TopicPartitionOffsetValidator.Validate(offsetList, nameof(offsets));
            if (indexedPlan.TryApplyLeadingUnconditionalCommitFault(
                    groupId,
                    out ValueTask unconditionalApplication,
                    cancellationToken))
            {
                await unconditionalApplication.ConfigureAwait(false);
                ThrowIfDisposed();
                faultApplied = true;
            }
        }

        offsetList ??= offsets.ToArray();
        TopicPartitionOffsetValidator.Validate(offsetList, nameof(offsets));
        if (!faultApplied &&
            offsetList.Count == 0 &&
            faultPlan is KafkaFaultPlan emptyInputPlan &&
            emptyInputPlan.HasPotentialMatch(KafkaFaultOperation.Commit, groupId) &&
            emptyInputPlan.TryApplyUnconditionalCommitFault(
                groupId,
                out ValueTask emptyInputApplication,
                cancellationToken))
        {
            await emptyInputApplication.ConfigureAwait(false);
            ThrowIfDisposed();
            faultApplied = true;
        }

        if (!faultApplied && faultPlan is KafkaFaultPlan orderedPlan)
        {
            if (orderedPlan.HasPotentialMatch(KafkaFaultOperation.Commit, groupId))
            {
                if (ReferenceEquals(offsetList, offsets))
                {
                    offsetList = offsetList.ToArray();
                }

                if (orderedPlan.TryApplyFirstMatchingCommitFault(
                        groupId,
                        offsetList,
                        out ValueTask faultApplication,
                        cancellationToken))
                {
                    await faultApplication.ConfigureAwait(false);
                    ThrowIfDisposed();
                }
            }
        }
        else if (!faultApplied && faultPlan.Count != 0)
        {
            if (ReferenceEquals(offsetList, offsets))
            {
                offsetList = offsetList.ToArray();
            }

            var candidateScopes = new KafkaFaultScope[offsetList.Count + 1];
            candidateScopes[0] = new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: groupId);
            for (int index = 0; index < offsetList.Count; index++)
            {
                TopicPartitionOffset offset = offsetList[index];
                candidateScopes[index + 1] = new KafkaFaultScope(
                    KafkaFaultOperation.Commit,
                    offset.Topic,
                    offset.Partition,
                    groupId);
            }

            if (faultPlan.TryApplyFirstMatchingFault(
                    candidateScopes,
                    out ValueTask faultApplication,
                    cancellationToken))
            {
                await faultApplication.ConfigureAwait(false);
                ThrowIfDisposed();
            }
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (offsetList.Count != 0 && _rejoinVersion != rejoinVersion)
            {
                // The commit was sent for the membership that was removed while it was in flight.
                throw InMemoryKafkaCluster.CreateCommitException(groupId, offsetList[0], ErrorCode.UnknownMemberId);
            }

            CommitExplicitOffsetsUnderLock(groupId, offsetList);
        }
    }

    private void CommitExplicitOffsetsUnderLock(string groupId, IReadOnlyList<TopicPartitionOffset> offsets)
    {
        // KafkaConsumer sends no commit once it knows that it lost its membership.
        if (IsGroupMembershipLostUnderLock())
        {
            throw new GroupException(
                ErrorCode.FencedMemberEpoch,
                "Offset commit rejected because this member was removed from the group and has not rejoined it")
            {
                GroupId = groupId
            };
        }

        // A commit without offsets has no partition for the broker to report an error on.
        if (offsets.Count == 0)
        {
            return;
        }

        if (_cluster.CommitOffsets(groupId, offsets, GetOffsetCommitterUnderLock()) is { } error)
        {
            throw error;
        }

        MarkOffsetsCommittedUnderLock(offsets);
    }

    // KafkaConsumer runs the revocation callback before it leaves the group, but this consumer can
    // run it afterwards, so a commit from the callback still counts as the member's. A removed
    // member gets the lost callback instead, which cannot commit for it.
    private OffsetCommitter GetOffsetCommitterUnderLock()
    {
        if (_subscriptionTopologyVersion >= 0)
        {
            return OffsetCommitter.Member(_memberId!, _consumerGroupRegistrationId);
        }

        return ReferenceEquals(s_rebalanceCallbackOwner.Value, this) && !s_isLostCallback.Value
            ? OffsetCommitter.Unchecked
            : OffsetCommitter.NonMember;
    }

    private bool IsRemovedFromGroupUnderLock()
    {
        return _subscriptionTopologyVersion >= 0 &&
               !_cluster.IsConsumerGroupMember(_groupId!, _memberId!, _consumerGroupRegistrationId);
    }

    /// <summary>
    /// Gets an offset that <see cref="CommitAsync(CancellationToken)"/> would send for a member that
    /// was removed from the group and does not know it yet. Kafka rejects that commit.
    /// </summary>
    private bool TryGetRemovedMemberOffsetUnderLock(out TopicPartitionOffset offset)
    {
        offset = default;
        if (IsGroupMembershipLostUnderLock() || !IsRemovedFromGroupUnderLock())
        {
            return false;
        }

        foreach (TopicPartition partition in _positions.Keys)
        {
            if (TryGetUncommittedOffsetUnderLock(partition, out offset))
            {
                return true;
            }
        }

        foreach (TopicPartitionOffset departing in _departingOffsets.Values)
        {
            offset = departing;
            return true;
        }

        return false;
    }

    private string GetCommitGroupId()
    {
        return _groupId
        ?? throw new InvalidOperationException(
            "Offset commits require a consumer group. Configure one with ConsumerBuilder.WithGroupId(...).");
    }

    public void StoreOffset(ConsumeResult<TKey, TValue> result)
    {
        ThrowIfDisposed();
        if (result.IsPartitionEof)
        {
            return;
        }

        StoreOffset(new TopicPartitionOffset(
            result.Topic,
            result.Partition,
            checked(result.Offset + 1),
            result.LeaderEpoch ?? -1));
    }

    public void StoreOffset(TopicPartitionOffset offset)
    {
        ThrowIfDisposed();
        TopicPartitionOffsetValidator.Validate(offset, nameof(offset));
        ApplySynchronousFaultIfMatching(new KafkaFaultScope(
            KafkaFaultOperation.StoreOffset,
            offset.Topic,
            offset.Partition,
            _groupId));
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfDisposed();
            StoreOffsetUnderLock(offset);
        }
    }

    public void StoreOffsets<TOffsets>(TOffsets offsets)
        where TOffsets : IReadOnlyList<TopicPartitionOffset>
    {
        if (offsets is null)
        {
            throw new ArgumentNullException(nameof(offsets));
        }

        ThrowIfDisposed();

        int count = offsets.Count;
        var snapshot = new TopicPartitionOffset[count];
        for (int index = 0; index < count; index++)
        {
            TopicPartitionOffset offset = offsets[index];
            TopicPartitionOffsetValidator.Validate(offset, nameof(offsets));
            snapshot[index] = offset;
        }

        for (int index = 0; index < count; index++)
        {
            TopicPartitionOffset offset = snapshot[index];
            ApplySynchronousFaultIfMatching(new KafkaFaultScope(
                KafkaFaultOperation.StoreOffset,
                offset.Topic,
                offset.Partition,
                _groupId));
            ThrowIfDisposed();
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            for (int index = 0; index < count; index++)
            {
                StoreOffsetUnderLock(snapshot[index]);
            }
        }
    }

    public void StoreOffsets(ReadOnlySpan<TopicPartitionOffset> offsets)
    {
        ThrowIfDisposed();

        TopicPartitionOffset[] snapshot = offsets.ToArray();
        for (int index = 0; index < offsets.Length; index++)
        {
            TopicPartitionOffsetValidator.Validate(snapshot[index], nameof(offsets));
        }

        for (int index = 0; index < snapshot.Length; index++)
        {
            TopicPartitionOffset offset = snapshot[index];
            ApplySynchronousFaultIfMatching(new KafkaFaultScope(
                KafkaFaultOperation.StoreOffset,
                offset.Topic,
                offset.Partition,
                _groupId));
            ThrowIfDisposed();
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            for (int index = 0; index < snapshot.Length; index++)
            {
                StoreOffsetUnderLock(snapshot[index]);
            }
        }
    }

    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        return CloseAsync(new ConsumerCloseOptions(), cancellationToken);
    }

    public ValueTask CloseAsync(
        ConsumerCloseOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.GroupMembershipOperation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.GroupMembershipOperation,
                "The group membership operation is invalid.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        Task closeTask;
        TaskCompletionSource? closeCompletion = null;
        lock (_gate)
        {
            if (_closeTask is { IsCompleted: false } activeClose)
            {
                // A callback the active close is running must not wait for that close.
                if (ReferenceEquals(s_rebalanceCallbackOwner.Value, this))
                {
                    return ValueTask.CompletedTask;
                }

                closeTask = activeClose;
            }
            else
            {
                if (_disposed)
                {
                    return ValueTask.CompletedTask;
                }

                closeCompletion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                closeTask = closeCompletion.Task;
                _closeTask = closeTask;
            }
        }

        if (closeCompletion is not null)
        {
            _ = RunCloseAsync(closeCompletion, cancellationToken);
            return new ValueTask(closeTask);
        }

        return cancellationToken.CanBeCanceled
            ? new ValueTask(closeTask.WaitAsync(cancellationToken))
            : new ValueTask(closeTask);
    }

    private async ValueTask RunCloseAsync(
        TaskCompletionSource completion,
        CancellationToken cancellationToken)
    {
        CapturedCommitOffsets? capturedCommit = null;
        Exception? failure = null;
        Exception? listenerFailure = null;
        try
        {
            // Revoke before the final commit so the listener can commit what it still owns.
            await StartListenerRevocation(closing: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            listenerFailure = ex;
        }

        // Match the production close's bounded, best-effort commit. The fake retries
        // immediately because it has no broker recovery or retry backoff to wait for.
        const int MaxAttempts = 3;
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValueTask commitFaultApplication;
                lock (_gate)
                {
                    capturedCommit = CaptureStoredAutoCommitOffsetsUnderLock(
                        cancellationToken,
                        out commitFaultApplication);
                }

                await commitFaultApplication.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                break;
            }
            catch (OperationCanceledException)
            {
                capturedCommit = null;
                break;
            }
            catch (Exception)
            {
                capturedCommit = null;
            }
        }

        // An injected commit cancellation ends the attempts, but only the caller's
        // cancellation cancels close. Cleanup still runs in either case.
        if (cancellationToken.IsCancellationRequested)
        {
            failure = new OperationCanceledException(cancellationToken);
            capturedCommit = null;
        }

        try
        {
            await CompleteClose(capturedCommit).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = failure is null
                ? ex
                : new AggregateException(failure, ex);
        }

        // A listener cancelled by the close token is the same cancellation as close's own.
        if (listenerFailure is not null
            && !(listenerFailure is OperationCanceledException && failure is OperationCanceledException))
        {
            failure = failure is null
                ? listenerFailure
                : new AggregateException(listenerFailure, failure);
        }

        if (failure is null)
        {
            completion.TrySetResult();
        }
        else if (failure is OperationCanceledException canceled)
        {
            completion.TrySetCanceled(canceled.CancellationToken);
        }
        else
        {
            completion.TrySetException(failure);
        }
    }

    private ValueTask CompleteClose(CapturedCommitOffsets? capturedCommit)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (capturedCommit is { } captured)
            {
                CommitCapturedOffsetsUnderLock(in captured);
            }

            // The in-memory cluster has no broker session timer. Always unregister on close so
            // RemainInGroup cannot create an immortal member that permanently owns partitions.
            UnregisterConsumerGroupMemberUnderLock();
            _consumerStateVersion++;
            _disposed = true;
            _unprovenBatch = null;
            _autoCommitAdvancementWaiterEntered?.TrySetResult();
            _autoCommitAdvancementWaiterEntered = null;
            if (_pendingAutoCommitAdvancements is not null)
            {
                foreach ((TopicPartition partition, PendingAutoCommitAdvancement pending) in _pendingAutoCommitAdvancements)
                {
                    _paused.Remove(partition);
                    pending.Completion.TrySetResult(new CapturedAutoCommitProof(
                        partition,
                        pending.Position,
                        pending.CapturedCommit,
                        SharedWaiter: true,
                        SharedWaiterCompletion: null));
                }

                _pendingAutoCommitAdvancements = null;
            }
        }

        _cluster.SignalRecordsChanged();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        return CloseAsync();
    }

    public ValueTask<long?> GetCommittedOffsetAsync(
        TopicPartition partition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        long? offset = _groupId is null
            ? null
            : _cluster.GetCommittedOffset(_groupId, partition);

        return ValueTask.FromResult(offset);
    }

    public ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> GetCommittedOffsetsAsync(
        IReadOnlyCollection<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = _groupId is null
            ? new Dictionary<TopicPartition, TopicPartitionOffset>()
            : _cluster.GetCommittedOffsets(_groupId, partitions);

        return ValueTask.FromResult<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>>(offsets);
    }

    public long? GetPosition(TopicPartition partition)
    {
        ThrowIfDisposed();

        // Matches KafkaConsumer: a negative position is a seek sentinel, not a consumable offset.
        lock (_gate)
        {
            _ = GetCurrentAssignmentUnderLock();
            return _positions.TryGetValue(partition, out long position) && position >= 0 ? position : null;
        }
    }

    public void Seek(TopicPartitionOffset offset)
    {
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfSnapshotActiveUnderLock();
            _ = GetCurrentAssignmentUnderLock();
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            DiscardInDoubtRecordUnderLock(partition);
            MarkRepositionedUnderLock(partition);
            _positions[partition] = offset.Offset;
            if (offset.Offset < 0)
            {
                StageUnresolvedSeekUnderLock(partition, offset.Offset);
            }
            else if (_options.EnableAutoOffsetStore)
            {
                StoreOffsetUnderLock(partition, offset.Offset);
            }
        }
    }

    public void SeekToBeginning(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfSnapshotActiveUnderLock();
            _ = GetCurrentAssignmentUnderLock();
            foreach (TopicPartition partition in SelectTargetPartitions(partitions))
            {
                long position = _cluster.GetWatermarks(partition, _options.IsolationLevel).Low;
                DiscardInDoubtRecordUnderLock(partition);
                MarkRepositionedUnderLock(partition);
                _positions[partition] = position;
                StageUnresolvedSeekUnderLock(partition, TopicPartitionTimestamp.Earliest);
            }
        }
    }

    public void SeekToEnd(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfSnapshotActiveUnderLock();
            _ = GetCurrentAssignmentUnderLock();
            foreach (TopicPartition partition in SelectTargetPartitions(partitions))
            {
                long position = _cluster.GetWatermarks(partition, _options.IsolationLevel).High;
                DiscardInDoubtRecordUnderLock(partition);
                MarkRepositionedUnderLock(partition);
                _positions[partition] = position;
                StageUnresolvedSeekUnderLock(partition, TopicPartitionTimestamp.Latest);
            }
        }
    }

    public void Assign(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            ObserveListenerMembershipLossUnderLock();
            // A subscribed consumer keeps only the partitions the group gave this member.
            IReadOnlySet<TopicPartition> retainable = GetCurrentAssignmentUnderLock();
            _subscriptionPattern = null;
            _subscriptionRegex = null;
            _topicFilter = null;
            _subscriptionTopologyVersion = -1;
            _subscriptionTopicIds.Clear();
            _subscription.Clear();
            UnregisterConsumerGroupMemberUnderLock();
            ReplaceAssignment(partitions, retainable: retainable);
            // A consume call that is waiting for records must read from the new assignment.
            _cluster.SignalRecordsChanged();
        }
    }

    public void Unassign()
    {
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            if (_subscriptionPattern is not null || _topicFilter is not null || _subscription.Count != 0)
            {
                throw new InvalidOperationException(
                    $"{nameof(Unassign)} applies only to manually assigned partitions and cannot be used " +
                    "while the consumer is subscribed. Call Unsubscribe to leave the group.");
            }

            _subscriptionTopologyVersion = -1;
            _subscriptionTopicIds.Clear();
            _assignment.Clear();
            _paused.Clear();
            _positions.Clear();
            MarkAllRepositionedUnderLock();
            _storedOffsets.Clear();
            _storedOffsetsVersion++;
            ClearInDoubtRecordUnderLock();
            _consumerStateVersion++;
            UnregisterConsumerGroupMemberUnderLock();
        }
    }

    public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            // Reconcile any unseen handoff before explicit offsets replace the old positions.
            IReadOnlySet<TopicPartition> current = GetCurrentAssignmentUnderLock();
            ObserveListenerMembershipLossUnderLock();
            // The listener's revocation commit still sees the subscribed partitions' offsets.
            foreach (TopicPartition partition in _listenerAssignment)
            {
                PreserveDepartingOffsetUnderLock(partition);
            }
            // Manual assignment replaces any subscription, as KafkaConsumer.IncrementalAssign does,
            // even for an empty enumerable, so ending one must also reach the listener.
            bool changed = _subscriptionTopologyVersion >= 0;
            if (changed)
            {
                // Keep only the partitions the group gave this member, not all of the subscribed ones.
                _assignment.IntersectWith(current);
            }

            _subscriptionPattern = null;
            _subscriptionRegex = null;
            _topicFilter = null;
            _subscriptionTopologyVersion = -1;
            _subscriptionTopicIds.Clear();
            _subscription.Clear();
            UnregisterConsumerGroupMemberUnderLock();
            foreach (TopicPartitionOffset offset in partitions)
            {
                changed = true;
                var partition = new TopicPartition(offset.Topic, offset.Partition);
                if (offset.Offset < 0 && _assignment.Contains(partition) && HasStartPositionUnderLock(partition))
                {
                    continue;
                }

                long position = offset.Offset >= 0 ? offset.Offset : GetStartOffset(partition);
                DiscardInDoubtRecordUnderLock(partition);
                MarkRepositionedUnderLock(partition);
                _assignment.Add(partition);
                _positions[partition] = position;
            }

            if (changed)
            {
                EnsureCommitOffsetCapacity(_assignment.Count);
                _consumerStateVersion++;
                _cluster.SignalRecordsChanged();
            }
        }
    }

    public void IncrementalUnassign(IEnumerable<TopicPartition> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            ThrowIfAutoCommitAdvancementPendingUnderLock();
            if (_subscriptionPattern is not null || _topicFilter is not null || _subscription.Count != 0)
            {
                throw new InvalidOperationException(
                    $"{nameof(IncrementalUnassign)} applies only to manually assigned partitions and cannot be used " +
                    "while the consumer is subscribed. Call Unsubscribe to leave the group.");
            }

            bool changed = false;
            foreach (TopicPartition partition in partitions)
            {
                changed = true;
                _assignment.Remove(partition);
                _paused.Remove(partition);
                _positions.Remove(partition);
                if (_storedOffsets.Remove(partition))
                {
                    _storedOffsetsVersion++;
                }

                DiscardInDoubtRecordUnderLock(partition);
                MarkRepositionedUnderLock(partition);
            }

            if (changed)
            {
                _consumerStateVersion++;
            }
        }
    }

    public void Pause(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            if (SetPauseStateUnderLock(partitions, pause: true))
            {
                _consumerStateVersion++;
            }
        }
    }

    public void Resume(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ThrowIfDisposed();

        lock (_gate)
        {
            if (SetPauseStateUnderLock(partitions, pause: false))
            {
                _consumerStateVersion++;
            }
        }
    }

    private bool SetPauseStateUnderLock(IReadOnlyList<TopicPartition> partitions, bool pause)
    {
        _ = GetCurrentAssignmentUnderLock();
        bool changed = false;
        for (int index = 0; index < partitions.Count; index++)
        {
            TopicPartition partition = partitions[index];
            if (_pendingAutoCommitAdvancements is not null &&
                _pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending))
            {
                bool resumePartition = !pause;
                if (pending.ResumePartition != resumePartition)
                {
                    _pendingAutoCommitAdvancements[partition] = pending with
                    {
                        ResumePartition = resumePartition
                    };
                    changed = true;
                }
            }
            else
            {
                changed |= pause ? _paused.Add(partition) : _paused.Remove(partition);
            }
        }

        return changed;
    }

    public ValueTask<IReadOnlyDictionary<TopicPartition, long>> GetOffsetsForTimesAsync(
        IEnumerable<TopicPartitionTimestamp> timestampsToSearch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timestampsToSearch);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var result = timestampsToSearch.ToDictionary(
            item => item.TopicPartition,
            item => _cluster.GetOffsetForTimestamp(item.TopicPartition, item.Timestamp, _options.IsolationLevel));

        return ValueTask.FromResult<IReadOnlyDictionary<TopicPartition, long>>(result);
    }

    public WatermarkOffsets? GetWatermarkOffsets(TopicPartition topicPartition)
    {
        ThrowIfDisposed();
        return _cluster.GetWatermarks(topicPartition, _options.IsolationLevel);
    }

    public long? GetCurrentLag(TopicPartition partition)
    {
        ThrowIfDisposed();

        lock (_gate)
        {
            IReadOnlySet<TopicPartition> assignment = GetCurrentAssignmentUnderLock(out int consumerGroupGeneration);
            if (!assignment.Contains(partition)
                || !_positions.TryGetValue(partition, out long position)
                || position < 0)
            {
                return null;
            }

            WatermarkOffsets watermarks = _cluster.GetWatermarks(partition, _options.IsolationLevel);
            AfterLagWatermarkReadForTest?.Invoke();
            if (consumerGroupGeneration >= 0
                && _groupId is not null
                && _cluster.GetConsumerGroupGeneration(_groupId) != consumerGroupGeneration)
            {
                return null;
            }

            return position >= watermarks.High ? 0 : watermarks.High - position;
        }
    }

    public ValueTask<long?> QueryCurrentLagAsync(
        TopicPartition partition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(GetCurrentLag(partition));
    }

    public ValueTask<WatermarkOffsets> QueryWatermarkOffsetsAsync(
        TopicPartition topicPartition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return _cluster.TryGetWatermarks(topicPartition, _options.IsolationLevel, out WatermarkOffsets watermarks)
            ? ValueTask.FromResult(watermarks)
            : ValueTask.FromException<WatermarkOffsets>(
                InMemoryKafkaCluster.CreateNoLeaderException(topicPartition));
    }

    private bool TryConsumeOne(
        out ConsumeResult<TKey, TValue> result,
        out bool retry)
    {
        retry = false;
        bool previousRecordProven = false;
        while (true)
        {
            if (!TrySelectRecordWithVersion(
                    ref previousRecordProven,
                    capturedProof: null,
                    out TopicPartition partition,
                    out InMemoryRecord record,
                    out long position,
                    out ConsumerSelectionVersion selectionVersion,
                    out bool rebalancePending))
            {
                retry = rebalancePending;
                result = default;
                return false;
            }

            // Run user deserializers before advancing any delivery or commit state. A failure
            // leaves the selected offset untouched so the next consume retries the record.
            ConsumeResult<TKey, TValue> selectedResult = ToConsumeResult(partition, record);

            if (Volatile.Read(ref _potentialFaultPlanVersion) != GetFaultPlanVersion() &&
                HasPotentialConsumerFault())
            {
                retry = true;
                result = default;
                return false;
            }

            if (!TryAdvancePosition(partition, record, position, in selectionVersion))
            {
                continue;
            }

            result = selectedResult;
            return true;
        }
    }

    private bool TrySelectSnapshotRecordUnderLock(
        SnapshotPartitionBound[] partitions,
        ref int activePartitionIndex,
        out TopicPartition selectedPartition,
        out InMemoryRecord selectedRecord,
        out long selectedPosition,
        out bool pendingAutoCommitAdvancement)
    {
        if (IsInDoubtAutoCommitAdvancementPendingUnderLock())
        {
            selectedPartition = _inDoubtPartition;
            selectedRecord = null!;
            selectedPosition = -1;
            pendingAutoCommitAdvancement = true;
            return false;
        }

        while (activePartitionIndex < partitions.Length)
        {
            SnapshotPartitionBound bound = partitions[activePartitionIndex];
            if (_pendingAutoCommitAdvancements is not null &&
                _pendingAutoCommitAdvancements.ContainsKey(bound.Partition))
            {
                selectedPartition = bound.Partition;
                selectedRecord = null!;
                selectedPosition = -1;
                pendingAutoCommitAdvancement = true;
                return false;
            }

            bool hasPosition = _positions.TryGetValue(bound.Partition, out long position);
            // A snapshot already past its captured end does not fetch or rewind, unless a seek still
            // needs the fetch that resolves it.
            if (hasPosition && (position < bound.EndOffset || _unresolvedSeeks.ContainsKey(bound.Partition)))
            {
                position = ResolveFetchPositionUnderLock(bound.Partition, position);
            }

            if (hasPosition && position < bound.EndOffset)
            {
                if (_cluster.TryRead(
                        bound.Partition,
                        position,
                        _options.IsolationLevel,
                        _borrowStoredRecords,
                        out InMemoryRecord record,
                        out bool blockedByOngoingTransaction) &&
                    record.Offset < bound.EndOffset)
                {
                    selectedPartition = bound.Partition;
                    selectedRecord = record;
                    selectedPosition = position;
                    pendingAutoCommitAdvancement = false;
                    return true;
                }

                if (blockedByOngoingTransaction)
                {
                    activePartitionIndex++;
                    continue;
                }
            }

            if (!_positions.TryGetValue(bound.Partition, out position)
                || position < bound.EndOffset)
            {
                _positions[bound.Partition] = bound.EndOffset;
                if (_options.EnableAutoOffsetStore)
                {
                    StoreSkippedOffsetUnderLock(bound.Partition, bound.EndOffset);
                }
            }

            activePartitionIndex++;
        }

        selectedPartition = default;
        selectedRecord = null!;
        selectedPosition = -1;
        pendingAutoCommitAdvancement = false;
        return false;
    }

    private ValueTask WaitForAutoCommitAdvancementAsync(
        TopicPartition partition,
        CancellationToken cancellationToken)
    {
        Task? advancementChanged;
        lock (_gate)
        {
            advancementChanged = _pendingAutoCommitAdvancements is not null &&
                                 _pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending)
                ? pending.Completion.Task
                : null;
            if (advancementChanged is not null)
            {
                _autoCommitAdvancementWaiterEntered?.TrySetResult();
                _autoCommitAdvancementWaiterEntered = null;
            }
        }

        return advancementChanged is null
            ? ValueTask.CompletedTask
            : new ValueTask(advancementChanged.WaitAsync(cancellationToken));
    }

    internal Task WaitUntilAutoCommitAdvancementWaiterEnteredAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (_autoCommitAdvancementWaiterEntered is { Task.IsCompleted: false } existing)
            {
                return existing.Task;
            }

            _autoCommitAdvancementWaiterEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            return _autoCommitAdvancementWaiterEntered.Task;
        }
    }

    private void ThrowIfSnapshotActiveUnderLock()
    {
        if (_snapshotActive)
        {
            throw new InvalidOperationException(
                "Cannot change consumer position while a snapshot enumeration is active.");
        }

        ThrowIfAutoCommitAdvancementPendingUnderLock();
    }

    private void ThrowIfSnapshotStateChangedUnderLock(
        int consumerStateVersion,
        int consumerGroupGeneration)
    {
        ThrowIfDisposed();

        if (_consumerStateVersion != consumerStateVersion)
        {
            ThrowSnapshotStateChanged();
        }

        if (consumerGroupGeneration < 0
            || _groupId is null
            || _memberId is null
            || _cluster.GetConsumerGroupGeneration(_groupId) == consumerGroupGeneration)
        {
            return;
        }

        ThrowSnapshotStateChanged();
    }

    private void ThrowIfSnapshotStateChanged(
        int consumerStateVersion,
        int consumerGroupGeneration)
    {
        lock (_gate)
        {
            ThrowIfSnapshotStateChangedUnderLock(
                consumerStateVersion,
                consumerGroupGeneration);
        }
    }

    [DoesNotReturn]
    private static void ThrowSnapshotStateChanged()
    {
        throw new InvalidOperationException(
            "The consumer assignment or pause state changed while a snapshot enumeration was active.");
    }

    /// <summary>
    /// Consume path used when fault injection is active or a component has an
    /// <see cref="IAsyncDeserializer{T}"/> or asynchronous preparation. Faults run before
    /// position advancement so a retry sees the same record.
    /// </summary>
    private async ValueTask<ConsumeAttemptResult> TryConsumeOneAsync(
        CancellationToken cancellationToken)
    {
        CapturedAutoCommitProof? capturedProof = await ApplyInDoubtAutoCommitFaultAsync(
            cancellationToken).ConfigureAwait(false);
        ThrowIfDisposed();
        if (capturedProof is { SharedWaiter: true })
        {
            return new ConsumeAttemptResult(Result: null, StopPolling: true);
        }

        try
        {
            bool previousRecordProven = false;
            while (true)
            {
                if (!TrySelectRecordWithVersion(
                        ref previousRecordProven,
                        capturedProof,
                        out TopicPartition partition,
                        out InMemoryRecord record,
                        out long position,
                        out ConsumerSelectionVersion selectionVersion,
                        out bool rebalancePending))
                {
                    return new ConsumeAttemptResult(Result: null, StopPolling: false, Retry: rebalancePending);
                }

                var fetchScope = new KafkaFaultScope(
                    KafkaFaultOperation.Fetch,
                    partition.Topic,
                    partition.Partition,
                    _groupId);
                if (HasMatchingFault(fetchScope))
                {
                    await _cluster.FaultPlan.ApplyAsync(
                        fetchScope,
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                    if (!IsRecordSelectionCurrent(partition, position, in selectionVersion))
                    {
                        continue;
                    }
                }

                ConsumeResult<TKey, TValue> selectedResult = _requiresAsyncDeserialization
                    ? await ToConsumeResultAsync(partition, record, cancellationToken).ConfigureAwait(false)
                    : ToConsumeResult(partition, record);

                ThrowIfDisposed();
                if (!IsRecordSelectionCurrent(partition, position, in selectionVersion))
                {
                    continue;
                }

                var consumeScope = new KafkaFaultScope(
                    KafkaFaultOperation.Consume,
                    partition.Topic,
                    partition.Partition,
                    _groupId);
                if (HasMatchingFault(consumeScope))
                {
                    await _cluster.FaultPlan.ApplyAsync(
                        consumeScope,
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposed();
                    if (!IsRecordSelectionCurrent(partition, position, in selectionVersion))
                    {
                        continue;
                    }
                }

                if (!TryPrepareOnDeliveryAutoCommitFault(
                        partition,
                        position,
                        record.Offset + 1,
                        in selectionVersion,
                        cancellationToken,
                        out bool hasAutoCommitReservation,
                        out ValueTask autoCommitFaultApplication))
                {
                    continue;
                }

                if (hasAutoCommitReservation)
                {
                    await ApplyOnDeliveryAutoCommitFaultAsync(
                        autoCommitFaultApplication,
                        partition,
                        position,
                        cancellationToken).ConfigureAwait(false);
                }

                bool positionAdvanced = hasAutoCommitReservation
                    ? TryAdvanceReservedPosition(partition, record, position, in selectionVersion)
                    : TryAdvancePosition(partition, record, position, in selectionVersion);
                if (!positionAdvanced)
                {
                    continue;
                }

                return new ConsumeAttemptResult(selectedResult, StopPolling: false);
            }
        }
        finally
        {
            CompleteSharedAutoCommitWaiters(capturedProof);
        }
    }

    private bool TrySelectRecordWithVersion(
        ref bool previousRecordProven,
        CapturedAutoCommitProof? capturedProof,
        out TopicPartition selectedPartition,
        out InMemoryRecord selectedRecord,
        out long selectedPosition,
        out ConsumerSelectionVersion selectionVersion,
        out bool rebalancePending,
        TopicPartition? startAfter = null)
    {
        rebalancePending = false;
        lock (_gate)
        {
            if (!previousRecordProven)
            {
                // A new consume call proves the previously delivered record was processed
                // (poll contract) — stage it before selecting the next one.
                ProveInDoubtRecordUnderLock(capturedProof);
                if (IsInDoubtAutoCommitAdvancementPendingUnderLock())
                {
                    selectedPartition = default;
                    selectedRecord = null!;
                    selectedPosition = -1;
                    selectionVersion = default;
                    return false;
                }

                previousRecordProven = true;
            }

            TopicPartition[] assignment = GetOrderedCurrentAssignmentUnderLock(out int consumerGroupGeneration);
            // Group membership can change while rebalance callbacks run. Report the change to the
            // listener before delivering a record from a regained partition.
            if (_rebalanceListener is not null && _subscriptionTopologyVersion >= 0 && !_leavingGroup &&
                _listenerConsumerStateVersion != _consumerStateVersion)
            {
                rebalancePending = true;
                selectedPartition = default;
                selectedRecord = null!;
                selectedPosition = -1;
                selectionVersion = default;
                return false;
            }

            ThrowIfStartPartitionMissingUnderLock(assignment);
            selectionVersion = new ConsumerSelectionVersion(
                _consumerStateVersion,
                consumerGroupGeneration);
            // Batch selection starts after the last batch's partition, so a skipped batch does
            // not block other partitions.
            int startIndex = startAfter is { } previous ? Array.IndexOf(assignment, previous) + 1 : 0;
            for (int partitionIndex = 0; partitionIndex < assignment.Length; partitionIndex++)
            {
                TopicPartition partition = assignment[(startIndex + partitionIndex) % assignment.Length];
                if (_paused.Contains(partition))
                {
                    continue;
                }

                if (!_positions.TryGetValue(partition, out long position))
                {
                    continue;
                }

                long fetchEndOffset = GetFetchEndOffsetUnderLock(partition);
                if (position >= fetchEndOffset)
                {
                    continue;
                }

                position = ResolveFetchPositionUnderLock(partition, position);
                if (!_cluster.TryRead(
                        partition,
                        position,
                        _options.IsolationLevel,
                        _borrowStoredRecords,
                        out InMemoryRecord record,
                        out _,
                        out long nextReadableOffset))
                {
                    if (nextReadableOffset > position)
                    {
                        _positions[partition] = nextReadableOffset;
                        if (_options.EnableAutoOffsetStore)
                        {
                            StoreSkippedOffsetUnderLock(partition, nextReadableOffset);
                        }
                    }

                    continue;
                }

                if (record.Offset >= fetchEndOffset)
                {
                    continue;
                }

                selectedPartition = partition;
                selectedRecord = record;
                selectedPosition = position;
                return true;
            }
        }

        selectedPartition = default;
        selectedRecord = null!;
        selectedPosition = -1;
        selectionVersion = default;
        return false;
    }

    /// <summary>
    /// Publishes a delivered record's offset state. Returns false when the position moved while
    /// user deserializers ran, in which case the caller must reselect instead of publishing a
    /// stale result.
    /// </summary>
    private bool TryAdvancePosition(
        TopicPartition partition,
        InMemoryRecord record,
        long expectedPosition,
        in ConsumerSelectionVersion selectionVersion)
    {
        lock (_gate)
        {
            if (_pendingAutoCommitAdvancements is not null &&
                _pendingAutoCommitAdvancements.ContainsKey(partition))
            {
                return false;
            }

            if (!IsRecordSelectionCurrentUnderLock(
                    partition,
                    expectedPosition,
                    in selectionVersion))
            {
                return false;
            }

            AdvancePositionUnderLock(partition, record);
            return true;
        }
    }

    private bool TryAdvanceReservedPosition(
        TopicPartition partition,
        InMemoryRecord record,
        long expectedPosition,
        in ConsumerSelectionVersion selectionVersion)
    {
        lock (_gate)
        {
            try
            {
                RefreshSubscriptionUnderLock();
                if (_pendingAutoCommitAdvancements is null ||
                    !_pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending) ||
                    pending.Position != expectedPosition ||
                    pending.Invalidated)
                {
                    return false;
                }

                if (!IsReservedRecordSelectionCurrentUnderLock(
                        partition,
                        expectedPosition,
                        pending.ResumePartition,
                        in selectionVersion))
                {
                    return false;
                }

                AdvancePositionUnderLock(partition, record, pending.CapturedCommit);
                return true;
            }
            finally
            {
                ClearPendingAutoCommitAdvancementUnderLock(partition, expectedPosition);
            }
        }
    }

    private bool IsRecordSelectionCurrent(
        TopicPartition partition,
        long expectedPosition,
        in ConsumerSelectionVersion selectionVersion)
    {
        lock (_gate)
        {
            return IsRecordSelectionCurrentUnderLock(
                partition,
                expectedPosition,
                in selectionVersion);
        }
    }

    private bool IsRecordSelectionCurrentUnderLock(
        TopicPartition partition,
        long expectedPosition,
        in ConsumerSelectionVersion selectionVersion)
    {
        ThrowIfDisposed();
        if (_consumerStateVersion != selectionVersion.ConsumerState ||
            selectionVersion.ConsumerGroupGeneration >= 0 &&
            _groupId is not null &&
            _cluster.GetConsumerGroupGeneration(_groupId) != selectionVersion.ConsumerGroupGeneration)
        {
            return false;
        }

        return _positions.TryGetValue(partition, out long currentPosition) &&
               currentPosition == expectedPosition;
    }

    private bool IsReservedRecordSelectionCurrentUnderLock(
        TopicPartition partition,
        long expectedPosition,
        bool resumePartition,
        in ConsumerSelectionVersion selectionVersion)
    {
        ThrowIfDisposed();
        if (!resumePartition ||
            !_assignment.Contains(partition) ||
            selectionVersion.ConsumerGroupGeneration >= 0 &&
            _groupId is not null &&
            _cluster.GetConsumerGroupGeneration(_groupId) != selectionVersion.ConsumerGroupGeneration)
        {
            return false;
        }

        return _positions.TryGetValue(partition, out long currentPosition) &&
               currentPosition == expectedPosition;
    }

    private void AdvancePositionUnderLock(
        TopicPartition partition,
        InMemoryRecord record,
        CapturedCommitOffsets? capturedCommit = null)
    {
        _positions[partition] = record.Offset + 1;
        if (_options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery)
        {
            if (_options.EnableAutoOffsetStore)
            {
                StoreOffsetUnderLock(partition, record.Offset + 1);
            }

            if (_options.OffsetCommitMode == OffsetCommitMode.Auto)
            {
                if (capturedCommit is null)
                {
                    CommitStoredOffsets();
                }
                else
                {
                    CapturedCommitOffsets captured = capturedCommit.Value;
                    CommitCapturedOffsetsUnderLock(in captured);
                }
            }
        }
        else
        {
            SetInDoubtRecordUnderLock(partition, record.Offset + 1);
        }
    }

    private bool TryAdvanceSnapshotPosition(
        TopicPartition partition,
        InMemoryRecord record,
        long expectedPosition,
        int consumerStateVersion,
        int consumerGroupGeneration)
    {
        lock (_gate)
        {
            if (_pendingAutoCommitAdvancements is not null &&
                _pendingAutoCommitAdvancements.ContainsKey(partition))
            {
                return false;
            }

            return TryAdvanceSnapshotPositionUnderLock(
                partition,
                record,
                expectedPosition,
                consumerStateVersion,
                consumerGroupGeneration);
        }
    }

    private bool TryAdvanceReservedSnapshotPosition(
        TopicPartition partition,
        InMemoryRecord record,
        long expectedPosition,
        int consumerStateVersion,
        int consumerGroupGeneration)
    {
        lock (_gate)
        {
            if (_pendingAutoCommitAdvancements is null ||
                !_pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending) ||
                pending.Position != expectedPosition)
            {
                return false;
            }

            try
            {
                ThrowIfSnapshotStateChangedUnderLock(
                    consumerStateVersion,
                    consumerGroupGeneration);
                if (!_positions.TryGetValue(partition, out long currentPosition) ||
                    currentPosition != expectedPosition)
                {
                    return false;
                }

                AdvancePositionUnderLock(partition, record, pending.CapturedCommit);
                return true;
            }
            finally
            {
                ClearPendingAutoCommitAdvancementUnderLock(partition, expectedPosition);
            }
        }
    }

    private bool TryAdvanceSnapshotPositionUnderLock(
        TopicPartition partition,
        InMemoryRecord record,
        long expectedPosition,
        int consumerStateVersion,
        int consumerGroupGeneration)
    {
        ThrowIfSnapshotStateChangedUnderLock(
            consumerStateVersion,
            consumerGroupGeneration);
        if (!_positions.TryGetValue(partition, out long currentPosition) || currentPosition != expectedPosition)
        {
            return false;
        }

        _positions[partition] = record.Offset + 1;
        if (_options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery)
        {
            if (_options.EnableAutoOffsetStore)
            {
                StoreOffsetUnderLock(partition, record.Offset + 1);
            }

            if (_options.OffsetCommitMode == OffsetCommitMode.Auto)
            {
                CommitStoredOffsets();
            }
        }
        else
        {
            SetInDoubtRecordUnderLock(partition, record.Offset + 1);
        }

        return true;
    }

    /// <summary>
    /// Stages (and under Auto mode commits) the in-doubt record's offset. Called when the
    /// application demonstrably moved past it: a subsequent consume call or explicit commit.
    /// </summary>
    private void ProveInDoubtRecordUnderLock(
        CapturedAutoCommitProof? capturedProof = null,
        bool commitAutomatically = true)
    {
        _ = GetPotentialFaultAssignmentUnderLock(out _, out _);
        if (_inDoubtNextOffset < 0)
        {
            return;
        }

        if (capturedProof is { } proof &&
            (_inDoubtNextOffset != proof.Position || !_inDoubtPartition.Equals(proof.Partition)))
        {
            return;
        }

        if (capturedProof is { } captured)
        {
            CapturedCommitOffsets capturedCommit = captured.Commit;
            if (!IsCapturedCommitCurrentUnderLock(in capturedCommit))
            {
                return;
            }
        }

        if (IsInDoubtAutoCommitAdvancementPendingUnderLock())
        {
            return;
        }

        if (_options.EnableAutoOffsetStore)
        {
            StoreOffsetUnderLock(_inDoubtPartition, _inDoubtNextOffset);
        }

        ClearInDoubtRecordUnderLock();

        if (commitAutomatically && _options.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            if (capturedProof is null)
            {
                CommitStoredOffsets();
            }
            else
            {
                CapturedCommitOffsets capturedCommit = capturedProof.Value.Commit;
                CommitCapturedOffsetsUnderLock(in capturedCommit);
            }
        }
    }

    private bool IsInDoubtAutoCommitAdvancementPendingUnderLock()
    {
        return _inDoubtNextOffset >= 0 &&
        _pendingAutoCommitAdvancements is not null &&
        _pendingAutoCommitAdvancements.TryGetValue(_inDoubtPartition, out PendingAutoCommitAdvancement pending) &&
        pending.Position == _inDoubtNextOffset;
    }

    private void DiscardInDoubtRecordUnderLock(TopicPartition partition)
    {
        if (_inDoubtNextOffset >= 0 && _inDoubtPartition.Equals(partition))
        {
            ClearInDoubtRecordUnderLock();
        }
    }

    private void SetInDoubtRecordUnderLock(TopicPartition partition, long nextOffset)
    {
        if (_bufferedBatch is { } buffered)
        {
            buffered.Add(partition, nextOffset);
            return;
        }

        _inDoubtPartition = partition;
        _inDoubtNextOffset = nextOffset;
    }

    private void ClearInDoubtRecordUnderLock()
    {
        if (_inDoubtNextOffset < 0)
        {
            return;
        }

        _inDoubtNextOffset = -1;
        _cluster.SignalRecordsChanged();
    }

    private ConsumeResult<TKey, TValue> ToConsumeResult(TopicPartition topicPartition, InMemoryRecord record)
    {
        try
        {
            return ConsumeResult<TKey, TValue>.CreateWithCallerOwnedHeaders(
                topic: topicPartition.Topic,
                partition: topicPartition.Partition,
                offset: record.Offset,
                keyData: record.Key,
                isKeyNull: record.IsKeyNull,
                valueData: record.Value,
                isValueNull: record.IsValueNull,
                headers: record.Headers,
                timestampMs: record.TimestampMs,
                timestampType: record.TimestampType,
                leaderEpoch: null,
                keyDeserializer: _keyDeserializer,
                valueDeserializer: _valueDeserializer,
                deferHeaderSnapshot: _borrowStoredRecords);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw CreateDeserializationException(
                ConsumeResult<TKey, TValue>.LastDeserializationOrigin,
                topicPartition,
                record,
                ex);
        }
    }

    /// <summary>
    /// Deserializes a record via asynchronous deserialization or preparation when configured,
    /// then builds the result from the awaited values. Null-ness semantics mirror the eager
    /// <see cref="ConsumeResult{TKey,TValue}"/> constructor used by the synchronous path: null keys
    /// skip the deserializer, null values invoke it with empty data and <c>IsNull = true</c>.
    /// </summary>
    private async ValueTask<ConsumeResult<TKey, TValue>> ToConsumeResultAsync(
        TopicPartition topicPartition,
        InMemoryRecord record,
        CancellationToken cancellationToken)
    {
        Headers? serializationHeaders = _keyUsesRecordHeaders || _valueUsesRecordHeaders
            ? _asyncDeserializationHeaders!
            : null;
        if (serializationHeaders is not null)
        {
            serializationHeaders.Clear();
            for (int index = 0; index < record.Headers.Count; index++)
            {
                serializationHeaders.Add(record.Headers[index]);
            }
        }

        TKey? key = default;
        if (!record.IsKeyNull)
        {
            var keyContext = new SerializationContext
            {
                Topic = topicPartition.Topic,
                Component = SerializationComponent.Key,
                Headers = _keyUsesRecordHeaders ? serializationHeaders : null,
                KeyData = ReadOnlyMemory<byte>.Empty,
                IsNull = false
            };

            try
            {
                key = await InMemoryDeserializer.DeserializeAsync(
                    _asyncKeyDeserializer, _keyDeserializer, record.Key, keyContext, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw CreateDeserializationException(DeserializationExceptionOrigin.Key, topicPartition, record, ex);
            }
        }

        var valueContext = new SerializationContext
        {
            Topic = topicPartition.Topic,
            Component = SerializationComponent.Value,
            Headers = _valueUsesRecordHeaders ? serializationHeaders : null,
            KeyData = SerializationContext.NormalizeKeyData(record.Key, record.IsKeyNull),
            IsNull = record.IsValueNull
        };
        ReadOnlyMemory<byte> valueData = record.IsValueNull ? ReadOnlyMemory<byte>.Empty : record.Value;

        TValue value;
        try
        {
            value = await InMemoryDeserializer.DeserializeAsync(
                _asyncValueDeserializer, _valueDeserializer, valueData, valueContext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw CreateDeserializationException(DeserializationExceptionOrigin.Value, topicPartition, record, ex);
        }

        return new ConsumeResult<TKey, TValue>(
            topicPartition.Topic,
            topicPartition.Partition,
            record.Offset,
            key,
            value,
            record.Headers,
            record.TimestampMs,
            record.TimestampType,
            leaderEpoch: null,
            deferHeaderSnapshot: _borrowStoredRecords,
            isKeyNull: record.IsKeyNull);
    }

    private RecordDeserializationException CreateDeserializationException(
        DeserializationExceptionOrigin origin,
        TopicPartition topicPartition,
        InMemoryRecord record,
        Exception innerException)
    {
        return ConsumeResult<TKey, TValue>.CreateDeserializationException(
            origin,
            topicPartition.Topic,
            topicPartition.Partition,
            record.Offset,
            record.TimestampMs,
            record.TimestampType,
            record.Key,
            record.IsKeyNull,
            record.Value,
            record.IsValueNull,
            _borrowStoredRecords
                ? LazyConsumeHeaders.CreateSnapshot(record.Headers)
                : record.Headers,
            pooledHeaders: null,
            pooledHeaderCount: 0,
            innerException);
    }

    /// <summary>
    /// Replaces the assignment. Partitions that are also in <paramref name="retainable"/> keep their
    /// position, paused state, stored offset and delivered record in doubt; all others start anew.
    /// </summary>
    private void ReplaceAssignment(
        IEnumerable<TopicPartition> partitions,
        bool initializePositions = true,
        IReadOnlySet<TopicPartition>? retainable = null)
    {
        var next = partitions.ToHashSet();
        var retained = new HashSet<TopicPartition>();
        var startPositions = new Dictionary<TopicPartition, long>();
        foreach (TopicPartition partition in next)
        {
            if (retainable is not null && retainable.Contains(partition))
            {
                retained.Add(partition);
                if (HasStartPositionUnderLock(partition))
                {
                    continue;
                }

                // Without one, the group's next assignment looks the committed offset up again.
                _positions.Remove(partition);
            }

            if (initializePositions)
            {
                startPositions[partition] = GetStartOffset(partition);
            }
        }

        // A manual assignment ends the ownership of every reported partition, a new subscription
        // only that of the partitions it drops.
        bool endsMembership = _subscriptionTopologyVersion < 0;
        foreach (TopicPartition partition in _listenerAssignment)
        {
            if (endsMembership || !retained.Contains(partition))
            {
                PreserveDepartingOffsetUnderLock(partition);
            }
        }

        foreach (TopicPartition partition in _assignment.Concat(_positions.Keys).Concat(next).ToHashSet())
        {
            if (!retained.Contains(partition))
            {
                _positions.Remove(partition);
                DiscardInDoubtRecordUnderLock(partition);
                MarkRepositionedUnderLock(partition);
            }
        }

        _paused.IntersectWith(retained);
        foreach (TopicPartition partition in _storedOffsets.Keys.ToArray())
        {
            if (!retained.Contains(partition))
            {
                _storedOffsets.Remove(partition);
            }
        }

        _storedOffsetsVersion++;
        _assignmentOwnership = _assignmentOwnership
            .Where(ownership => retained.Contains(ownership.Key))
            .ToDictionary(static ownership => ownership.Key, static ownership => ownership.Value);

        _assignment.Clear();
        _assignment.UnionWith(next);
        foreach ((TopicPartition partition, long position) in startPositions)
        {
            _positions[partition] = position;
        }

        EnsureCommitOffsetCapacity(_assignment.Count);
        _consumerStateVersion++;
    }

    private bool HasStartPositionUnderLock(TopicPartition partition)
    {
        return _positions.TryGetValue(partition, out long position) && position != NoStartPosition;
    }

    private long GetStartOffset(TopicPartition partition)
    {
        if (GetCommittedStartOffset(partition) is { } committed)
        {
            return committed;
        }

        // Keep an unresolved position until consumption so None does not fail assignment.
        return _options.AutoOffsetReset == AutoOffsetReset.None ? NoStartPosition : GetResetOffset(partition);
    }

    private long? GetCommittedStartOffset(TopicPartition partition)
    {
        return _groupId is null ? null : _cluster.GetCommittedOffset(_groupId, partition);
    }

    private long GetResetOffset(TopicPartition partition)
    {
        long timestamp = AutoOffsetResetStrategy.GetListOffsetsTimestamp(
            _offsetResetOptions, DateTimeOffset.UtcNow, partition);
        if (!_cluster.TryGetWatermarks(partition, _options.IsolationLevel, out WatermarkOffsets watermarks))
        {
            return NoStartPosition;
        }

        if (timestamp == TopicPartitionTimestamp.Latest)
        {
            return watermarks.High;
        }

        // Without a record at or after the timestamp, the consumer starts at the end.
        long offset = _cluster.GetOffsetForTimestamp(partition, timestamp, _options.IsolationLevel);
        return offset < 0 ? watermarks.High : offset;
    }

    /// <summary>
    /// Throws the error that the real consumer reports when a manually assigned partition without a start position
    /// does not exist. A paused partition also throws. The group assigns only partitions that exist.
    /// </summary>
    private void ThrowIfStartPartitionMissingUnderLock(IReadOnlyCollection<TopicPartition> assignment)
    {
        if (_subscriptionTopologyVersion >= 0)
        {
            return;
        }

        TopicPartition? missing = null;
        foreach (TopicPartition partition in assignment)
        {
            if (HasStartPositionUnderLock(partition))
            {
                continue;
            }

            ErrorCode error = _cluster.GetTopicPartitionError(partition);
            if (error == ErrorCode.UnknownTopicId && _groupId is not null)
            {
                // The real consumer first requests the group's committed offsets, which needs the topic ID.
                throw InMemoryKafkaCluster.CreateMissingTopicIdException("OffsetFetch", partition.Topic);
            }

            if (error != ErrorCode.None)
            {
                missing ??= partition;
            }
        }

        if (missing is { } missingPartition)
        {
            // Throws for AutoOffsetReset.None, which needs no partition leader.
            _ = AutoOffsetResetStrategy.GetListOffsetsTimestamp(
                _offsetResetOptions, DateTimeOffset.UtcNow, missingPartition);
            throw InMemoryKafkaCluster.CreateNoLeaderException(missingPartition);
        }
    }

    private long ResolveFetchPositionUnderLock(TopicPartition partition, long position)
    {
        // Range validation uses the log end, not the read-committed transaction boundary.
        if (!_cluster.TryGetWatermarks(partition, IsolationLevel.ReadUncommitted, out WatermarkOffsets watermarks))
        {
            // The position stays valid for a topic that is created later.
            return position;
        }

        if (position == NoStartPosition && GetCommittedStartOffset(partition) is { } committed)
        {
            position = committed;
            _positions[partition] = committed;
        }

        bool isSeek = _unresolvedSeeks.Remove(partition, out long seekSentinel);
        if (position >= watermarks.Low && position <= watermarks.High)
        {
            if (isSeek && _options.EnableAutoOffsetStore)
            {
                StoreOffsetUnderLock(partition, position);
            }

            return position;
        }

        long resolved = (isSeek ? seekSentinel : position) switch
        {
            TopicPartitionTimestamp.Latest => _cluster.GetWatermarks(partition, _options.IsolationLevel).High,
            TopicPartitionTimestamp.Earliest => watermarks.Low,
            _ => GetResetOffset(partition)
        };
        _positions[partition] = resolved;
        if (isSeek)
        {
            // Without automatic storage, an offset that the application stored survives the seek.
            if (_options.EnableAutoOffsetStore)
            {
                StoreOffsetUnderLock(partition, resolved);
            }
        }
        // A reset is not consumed progress, and invalidates any previously stored offset.
        else if (_storedOffsets.Remove(partition))
        {
            _storedOffsetsVersion++;
        }

        return resolved;
    }

    private IEnumerable<TopicPartition> SelectTargetPartitions(TopicPartition[] partitions)
    {
        return partitions.Length == 0 ? _assignment.ToArray() : partitions;
    }

    /// <summary>The broker matches a pattern against the whole topic name, so "a|ab" matches "ab".</summary>
    private static Regex CreateTopicRegex(string pattern)
    {
        // Validates the caller's pattern: "a)|(b" is invalid, but would compile inside the group below.
        _ = new Regex(pattern, RegexOptions.CultureInvariant);
        return new Regex($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant);
    }

    private void CommitStoredOffsets()
    {
        CommitOffsetsFrom(_storedOffsets);
    }

    private CapturedCommitOffsets CaptureCommitOffsetsUnderLock(
        TopicPartitionOffset? inDoubtOffset)
    {
        IReadOnlySet<TopicPartition> assignment = GetCurrentAssignmentUnderLock(out int consumerGroupGeneration);
        // An evicted member's revoked partitions may already have newer offsets from their new owner.
        if (IsGroupMembershipLostUnderLock())
        {
            _departingOffsets.Clear();
        }

        TopicPartition? inDoubtPartition = inDoubtOffset is { } pending
            ? new TopicPartition(pending.Topic, pending.Partition)
            : (TopicPartition?)null;
        bool includeInDoubt = inDoubtPartition is { } pendingPartition &&
                             assignment.Contains(pendingPartition);
        int count = includeInDoubt ? 1 : 0;
        foreach (TopicPartition partition in _storedOffsets.Keys)
        {
            if (partition != inDoubtPartition && assignment.Contains(partition))
            {
                count++;
            }
        }

        foreach (TopicPartition partition in _departingOffsets.Keys)
        {
            if (!HasCurrentCommitOffset(partition))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return new CapturedCommitOffsets([], consumerGroupGeneration);
        }

        var offsets = new TopicPartitionOffset[count];
        int index = 0;
        if (includeInDoubt && inDoubtOffset is { } capturedInDoubt)
        {
            offsets[index++] = capturedInDoubt;
        }

        foreach ((TopicPartition partition, TopicPartitionOffset offset) in _storedOffsets)
        {
            if (partition != inDoubtPartition && assignment.Contains(partition))
            {
                offsets[index++] = offset;
            }
        }

        foreach ((TopicPartition partition, TopicPartitionOffset offset) in _departingOffsets)
        {
            if (!HasCurrentCommitOffset(partition))
            {
                offsets[index++] = offset;
            }
        }

        return new CapturedCommitOffsets(offsets, consumerGroupGeneration);

        // A partition reassigned manually keeps its departing offset until it has a new one.
        bool HasCurrentCommitOffset(TopicPartition partition)
        {
            return partition == inDoubtPartition
                ? includeInDoubt
                : assignment.Contains(partition) && _storedOffsets.ContainsKey(partition);
        }
    }

    private bool TryApplyMatchingCapturedCommitFault(
        string groupId,
        IReadOnlyList<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken,
        out ValueTask faultApplication)
    {
        faultApplication = ValueTask.CompletedTask;
        if (offsets.Count == 0)
        {
            return false;
        }

        IKafkaFaultPlan faultPlan = _cluster.FaultPlan;
        if (faultPlan is KafkaFaultPlan indexedPlan)
        {
            return indexedPlan.HasPotentialMatch(KafkaFaultOperation.Commit, groupId) &&
                   indexedPlan.TryApplyFirstMatchingCommitFault(
                       groupId,
                       offsets,
                       out faultApplication,
                       cancellationToken);
        }

        if (faultPlan.Count == 0)
        {
            return false;
        }

        var candidateScopes = new KafkaFaultScope[offsets.Count + 1];
        candidateScopes[0] = new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: groupId);
        for (int index = 0; index < offsets.Count; index++)
        {
            TopicPartitionOffset offset = offsets[index];
            candidateScopes[index + 1] = new KafkaFaultScope(
                KafkaFaultOperation.Commit,
                offset.Topic,
                offset.Partition,
                groupId);
        }

        return faultPlan.TryApplyFirstMatchingFault(
            candidateScopes,
            out faultApplication,
            cancellationToken);
    }

    internal void CommitOffsetsFrom(Dictionary<TopicPartition, TopicPartitionOffset> positions)
    {
        if (_groupId is null || positions.Count == 0)
        {
            return;
        }

        IReadOnlySet<TopicPartition> assignment = GetPotentialFaultAssignmentUnderLock(out _, out _);
        int count = 0;
        foreach ((TopicPartition partition, TopicPartitionOffset offset) in positions)
        {
            if (!assignment.Contains(partition))
            {
                continue;
            }

            _commitOffsets[count++] = offset;
        }

        if (count == 0)
        {
            return;
        }

        // KafkaConsumer ignores a rejected automatic commit and keeps the offsets for the next one.
        if (_cluster.CommitOffsets(_groupId, _commitOffsets, count, GetOffsetCommitterUnderLock()) is not null)
        {
            return;
        }

        for (int index = 0; index < count; index++)
        {
            MarkOffsetCommittedUnderLock(_commitOffsets[index]);
        }
    }

    private void MarkOffsetsCommittedUnderLock(IReadOnlyList<TopicPartitionOffset> offsets)
    {
        for (int index = 0; index < offsets.Count; index++)
        {
            MarkOffsetCommittedUnderLock(offsets[index]);
        }
    }

    private void MarkOffsetCommittedUnderLock(TopicPartitionOffset offset)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        if (_storedOffsets.TryGetValue(partition, out TopicPartitionOffset stored) && stored == offset)
        {
            _storedOffsets.Remove(partition);
            _storedOffsetsVersion++;
        }
    }

    private void EnsureCommitOffsetCapacity(int count)
    {
        if (count <= _commitOffsets.Length)
        {
            return;
        }

        int capacity = _commitOffsets.Length;
        while (capacity < count)
        {
            capacity = checked(capacity * 2);
        }

        Array.Resize(ref _commitOffsets, capacity);
    }

    private static bool CanBorrowStoredInput<T>(
        IDeserializer<T> deserializer,
        IAsyncDeserializer<T>? asyncDeserializer)
    {
        return asyncDeserializer is null
            ? deserializer is IInputIsolatedDeserializer
              && deserializer is not ICallerOwnedHeaderDeserializer<T>
            : asyncDeserializer is IInputIsolatedDeserializer;
    }

    private bool TryPrepareOnDeliveryAutoCommitFault(
        TopicPartition partition,
        long expectedPosition,
        long nextOffset,
        in ConsumerSelectionVersion selectionVersion,
        CancellationToken cancellationToken,
        out bool hasReservation,
        out ValueTask faultApplication)
    {
        lock (_gate)
        {
            if (!IsRecordSelectionCurrentUnderLock(
                    partition,
                    expectedPosition,
                    in selectionVersion))
            {
                hasReservation = false;
                faultApplication = ValueTask.CompletedTask;
                return false;
            }

            return TryPrepareOnDeliveryAutoCommitFaultUnderLock(
                partition,
                expectedPosition,
                nextOffset,
                in selectionVersion,
                cancellationToken,
                out hasReservation,
                out faultApplication);
        }
    }

    private bool TryPrepareSnapshotOnDeliveryAutoCommitFault(
        TopicPartition partition,
        long expectedPosition,
        long nextOffset,
        int consumerStateVersion,
        int consumerGroupGeneration,
        CancellationToken cancellationToken,
        out bool hasReservation,
        out ValueTask faultApplication)
    {
        lock (_gate)
        {
            ThrowIfSnapshotStateChangedUnderLock(
                consumerStateVersion,
                consumerGroupGeneration);
            var selectionVersion = new ConsumerSelectionVersion(
                consumerStateVersion,
                consumerGroupGeneration);
            return TryPrepareOnDeliveryAutoCommitFaultUnderLock(
                partition,
                expectedPosition,
                nextOffset,
                in selectionVersion,
                cancellationToken,
                out hasReservation,
                out faultApplication);
        }
    }

    private bool TryPrepareOnDeliveryAutoCommitFaultUnderLock(
        TopicPartition partition,
        long expectedPosition,
        long nextOffset,
        in ConsumerSelectionVersion selectionVersion,
        CancellationToken cancellationToken,
        out bool hasReservation,
        out ValueTask faultApplication)
    {
        ThrowIfDisposed();
        hasReservation = false;
        faultApplication = ValueTask.CompletedTask;
        if (!_positions.TryGetValue(partition, out long currentPosition) ||
            currentPosition != expectedPosition)
        {
            return false;
        }

        if (_options.OffsetCommitMode != OffsetCommitMode.Auto ||
            _options.OffsetStoreTiming != OffsetStoreTiming.OnDelivery)
        {
            return true;
        }

        if (_pendingAutoCommitAdvancements is not null &&
            _pendingAutoCommitAdvancements.ContainsKey(partition))
        {
            return false;
        }

        // The partition can be paused while an async deserializer runs. Do not consume
        // its commit fault until this delivery can reserve the partition.
        if (_paused.Contains(partition))
        {
            return false;
        }

        TopicPartitionOffset? pendingOffset = _options.EnableAutoOffsetStore
            ? new TopicPartitionOffset(partition.Topic, partition.Partition, nextOffset)
            : (TopicPartitionOffset?)null;
        if (TryCaptureAndApplyMatchingCommitFaultUnderLock(
                partition,
                expectedPosition,
                pendingOffset,
                in selectionVersion,
                cancellationToken,
                out _,
                out faultApplication))
        {
            hasReservation = true;
        }

        return true;
    }

    private bool TryCaptureAndApplyMatchingCommitFaultUnderLock(
        TopicPartition reservationPartition,
        long reservationPosition,
        TopicPartitionOffset? pendingOffset,
        in ConsumerSelectionVersion selectionVersion,
        CancellationToken cancellationToken,
        out CapturedCommitOffsets capturedCommit,
        out ValueTask faultApplication)
    {
        capturedCommit = default;
        faultApplication = ValueTask.CompletedTask;
        if (_groupId is null)
        {
            return false;
        }

        IKafkaFaultPlan faultPlan = _cluster.FaultPlan;
        bool hasMatchingCommitFault;
        long faultPlanVersion;
        do
        {
            faultPlanVersion = faultPlan.Version;
            hasMatchingCommitFault = HasMatchingCommitFaultUnderLock(faultPlan, pendingOffset);
        }
        while (faultPlanVersion != faultPlan.Version);
        if (!hasMatchingCommitFault ||
            !IsRecordSelectionCurrentUnderLock(
                reservationPartition,
                reservationPosition,
                in selectionVersion))
        {
            return false;
        }

        capturedCommit = CaptureCommitOffsetsUnderLock(pendingOffset);
        bool resumePartition = _paused.Add(reservationPartition);
        if (resumePartition)
        {
            InvalidatePotentialFaultActiveResourcesUnderLock();
        }

        (_pendingAutoCommitAdvancements ??= [])[reservationPartition] = new PendingAutoCommitAdvancement(
            reservationPosition,
            resumePartition,
            new TaskCompletionSource<CapturedAutoCommitProof>(
                TaskCreationOptions.RunContinuationsAsynchronously),
            capturedCommit);

        try
        {
            if (TryApplyMatchingCapturedCommitFault(
                    _groupId,
                    capturedCommit.Offsets,
                    cancellationToken,
                    out faultApplication))
            {
                // Fault observers run synchronously and may re-enter this consumer. A close
                // from the observer abandons the fault application; observe its failure.
                if (_disposed)
                {
                    TaskFaultObserver.ObserveFault(faultApplication.AsTask());
                    faultApplication = ValueTask.CompletedTask;
                    ThrowIfDisposed();
                }

                return true;
            }
        }
        catch
        {
            ClearPendingAutoCommitAdvancementUnderLock(reservationPartition, reservationPosition);
            throw;
        }

        ClearPendingAutoCommitAdvancementUnderLock(reservationPartition, reservationPosition);
        capturedCommit = default;
        return false;
    }

    private bool HasMatchingCommitFaultUnderLock(
        IKafkaFaultPlan faultPlan,
        TopicPartitionOffset? pendingOffset)
    {
        string groupId = _groupId!;
        IReadOnlySet<TopicPartition> assignment = GetPotentialFaultAssignmentUnderLock(out _, out _);
        if (!faultPlan.HasPotentialFault(
                KafkaFaultOperation.Commit,
                groupId,
                assignment))
        {
            return false;
        }

        int scopeCount = 0;
        AddCommitFaultScopeUnderLock(
            ref scopeCount,
            new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: groupId));
        TopicPartition? pendingPartition = null;
        if (pendingOffset is { } pending)
        {
            pendingPartition = new TopicPartition(pending.Topic, pending.Partition);
            if (assignment.Contains(pendingPartition.Value))
            {
                AddCommitFaultScopeUnderLock(
                    ref scopeCount,
                    new KafkaFaultScope(
                        KafkaFaultOperation.Commit,
                        pending.Topic,
                        pending.Partition,
                        groupId));
            }
        }

        foreach (TopicPartition partition in _storedOffsets.Keys)
        {
            if (partition == pendingPartition || !assignment.Contains(partition))
            {
                continue;
            }

            AddCommitFaultScopeUnderLock(
                ref scopeCount,
                new KafkaFaultScope(
                    KafkaFaultOperation.Commit,
                    partition.Topic,
                    partition.Partition,
                    groupId));
        }

        return scopeCount > 1 && faultPlan.TryGetFirstMatchingFaultScope(
            _commitFaultScopes.AsSpan(0, scopeCount),
            out _);
    }

    private void AddCommitFaultScopeUnderLock(ref int scopeCount, KafkaFaultScope scope)
    {
        if (scopeCount == _commitFaultScopes.Length)
        {
            Array.Resize(ref _commitFaultScopes, _commitFaultScopes.Length * 2);
        }

        _commitFaultScopes[scopeCount++] = scope;
    }

    private async ValueTask ApplyOnDeliveryAutoCommitFaultAsync(
        ValueTask faultApplication,
        TopicPartition partition,
        long expectedPosition,
        CancellationToken cancellationToken)
    {
        try
        {
            await faultApplication.ConfigureAwait(false);
            ThrowIfDisposed();
        }
        catch
        {
            ClearPendingAutoCommitAdvancement(partition, expectedPosition);
            throw;
        }
    }

    private TaskCompletionSource<CapturedAutoCommitProof>? ClearPendingAutoCommitAdvancement(
        TopicPartition partition,
        long expectedPosition,
        bool completeWaiters = true)
    {
        lock (_gate)
        {
            return ClearPendingAutoCommitAdvancementUnderLock(
                partition,
                expectedPosition,
                completeWaiters);
        }
    }

    private TaskCompletionSource<CapturedAutoCommitProof>? ClearPendingAutoCommitAdvancementUnderLock(
        TopicPartition partition,
        long expectedPosition,
        bool completeWaiters = true)
    {
        if (_pendingAutoCommitAdvancements is null ||
            !_pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending) ||
            pending.Position != expectedPosition)
        {
            return null;
        }

        _pendingAutoCommitAdvancements.Remove(partition);
        if (pending.ResumePartition && _paused.Remove(partition))
        {
            InvalidatePotentialFaultActiveResourcesUnderLock();
        }

        if (_pendingAutoCommitAdvancements.Count == 0)
        {
            _pendingAutoCommitAdvancements = null;
        }

        if (completeWaiters)
        {
            pending.Completion.TrySetResult(new CapturedAutoCommitProof(
                partition,
                pending.Position,
                pending.CapturedCommit,
                SharedWaiter: true,
                SharedWaiterCompletion: null));
        }

        _cluster.SignalRecordsChanged();
        return pending.Completion;
    }

    private void ThrowIfAutoCommitAdvancementPendingUnderLock()
    {
        if (_pendingAutoCommitAdvancements is not null)
        {
            ThrowAutoCommitAdvancementPending();
        }
    }

    [DoesNotReturn]
    private static void ThrowAutoCommitAdvancementPending()
    {
        throw new InvalidOperationException(
            "Cannot change consumer assignment or position while an automatic commit fault is pending.");
    }

    private ValueTask<CapturedAutoCommitProof?> ApplyInDoubtAutoCommitFaultAsync(
        CancellationToken cancellationToken)
    {
        if (_options.OffsetCommitMode != OffsetCommitMode.Auto)
        {
            return default;
        }

        TopicPartition inDoubtPartition;
        long inDoubtNextOffset;
        CapturedCommitOffsets capturedCommit;
        ValueTask faultApplication;
        lock (_gate)
        {
            ThrowIfDisposed();
            _ = GetPotentialFaultAssignmentUnderLock(out _, out _);
            if (_inDoubtNextOffset < 0)
            {
                return default;
            }

            inDoubtPartition = _inDoubtPartition;
            inDoubtNextOffset = _inDoubtNextOffset;
            if (_retryInDoubtNextOffset == inDoubtNextOffset &&
                _retryInDoubtPartition.Equals(inDoubtPartition))
            {
                _retryInDoubtNextOffset = -1;
            }

            if (_pendingAutoCommitAdvancements is not null &&
                _pendingAutoCommitAdvancements.TryGetValue(inDoubtPartition, out PendingAutoCommitAdvancement pending) &&
                pending.Position == inDoubtNextOffset)
            {
                return AwaitPendingAutoCommitProofAsync(
                    pending.Completion.Task,
                    cancellationToken);
            }

            if (_indexedFaultPlan is { Count: 0 })
            {
                return default;
            }

            TopicPartitionOffset? inDoubtOffset = _options.EnableAutoOffsetStore
                ? new TopicPartitionOffset(
                    inDoubtPartition.Topic,
                    inDoubtPartition.Partition,
                    inDoubtNextOffset)
                : (TopicPartitionOffset?)null;
            IReadOnlySet<TopicPartition> assignment = GetCurrentAssignmentUnderLock(out int consumerGroupGeneration);
            if (!assignment.Contains(inDoubtPartition))
            {
                return default;
            }

            var selectionVersion = new ConsumerSelectionVersion(
                _consumerStateVersion,
                consumerGroupGeneration);
            if (!TryCaptureAndApplyMatchingCommitFaultUnderLock(
                    inDoubtPartition,
                    inDoubtNextOffset,
                    inDoubtOffset,
                    in selectionVersion,
                    cancellationToken,
                    out capturedCommit,
                    out faultApplication))
            {
                return default;
            }
        }

        return ApplyInDoubtAutoCommitFaultAndClearAsync(
            faultApplication,
            inDoubtPartition,
            inDoubtNextOffset,
            capturedCommit);
    }

    private static async ValueTask<CapturedAutoCommitProof?> AwaitPendingAutoCommitProofAsync(
        Task<CapturedAutoCommitProof> completion,
        CancellationToken cancellationToken)
    {
        return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CapturedAutoCommitProof?> ApplyInDoubtAutoCommitFaultAndClearAsync(
        ValueTask faultApplication,
        TopicPartition partition,
        long expectedPosition,
        CapturedCommitOffsets capturedCommit)
    {
        try
        {
            await faultApplication.ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                ClearPendingAutoCommitAdvancementUnderLock(partition, expectedPosition);
                if (_inDoubtNextOffset == expectedPosition &&
                    _inDoubtPartition.Equals(partition))
                {
                    _retryInDoubtPartition = partition;
                    _retryInDoubtNextOffset = expectedPosition;
                }
            }

            throw;
        }

        TaskCompletionSource<CapturedAutoCommitProof>? completion = ClearPendingAutoCommitAdvancement(
            partition,
            expectedPosition,
            completeWaiters: false);
        return new CapturedAutoCommitProof(
            partition,
            expectedPosition,
            capturedCommit,
            SharedWaiter: false,
            completion);
    }

    private void CompleteSharedAutoCommitWaiters(CapturedAutoCommitProof? capturedProof)
    {
        if (capturedProof is not
            {
                SharedWaiter: false,
                SharedWaiterCompletion: { } completion
            } proof)
        {
            return;
        }

        completion.TrySetResult(new CapturedAutoCommitProof(
            proof.Partition,
            proof.Position,
            proof.Commit,
            SharedWaiter: true,
            SharedWaiterCompletion: null));
        _cluster.SignalRecordsChanged();
    }

    private async ValueTask WaitForSharedAutoCommitDeliveryAsync(
        CapturedAutoCommitProof sharedProof,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Task recordsChanged = _cluster.ObserveRecordsChanged();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_inDoubtNextOffset < 0 ||
                    _inDoubtPartition.Equals(sharedProof.Partition) &&
                    _inDoubtNextOffset == sharedProof.Position)
                {
                    return;
                }
            }

            await recordsChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask WaitForCurrentAutoCommitDeliveryAsync(
        CancellationToken cancellationToken)
    {
        TopicPartition partition;
        long position;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_inDoubtNextOffset < 0)
            {
                return;
            }

            partition = _inDoubtPartition;
            position = _inDoubtNextOffset;
            if (_retryInDoubtNextOffset == position &&
                _retryInDoubtPartition.Equals(partition))
            {
                return;
            }
        }

        while (true)
        {
            Task recordsChanged = _cluster.ObserveRecordsChanged();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_inDoubtNextOffset < 0 ||
                    !_inDoubtPartition.Equals(partition) ||
                    _inDoubtNextOffset != position ||
                    _retryInDoubtNextOffset == position &&
                    _retryInDoubtPartition.Equals(partition))
                {
                    return;
                }
            }

            await recordsChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private CapturedCommitOffsets CaptureStoredAutoCommitOffsetsUnderLock(
        CancellationToken cancellationToken,
        out ValueTask faultApplication)
    {
        faultApplication = ValueTask.CompletedTask;
        if (_options.OffsetCommitMode != OffsetCommitMode.Auto || _groupId is null)
        {
            return new CapturedCommitOffsets([], -1);
        }

        CapturedCommitOffsets capturedCommit = CaptureCommitOffsetsUnderLock(inDoubtOffset: null);
        _ = TryApplyMatchingCapturedCommitFault(
            _groupId,
            capturedCommit.Offsets,
            cancellationToken,
            out faultApplication);
        return capturedCommit;
    }

    private void CommitCapturedOffsetsUnderLock(in CapturedCommitOffsets capturedCommit)
    {
        // KafkaConsumer ignores a rejected automatic commit and keeps the offsets for the next one.
        _ = CommitCapturedOffsetsCoreUnderLock(in capturedCommit);
    }

    /// <summary>Returns the error when the commit is rejected, otherwise null.</summary>
    private KafkaException? CommitCapturedOffsetsCoreUnderLock(in CapturedCommitOffsets capturedCommit)
    {
        if (_groupId is null || capturedCommit.Offsets.Length == 0)
        {
            return null;
        }

        if (!IsCapturedCommitCurrentUnderLock(in capturedCommit))
        {
            return IsRemovedFromGroupUnderLock()
                ? InMemoryKafkaCluster.CreateCommitException(_groupId, capturedCommit.Offsets[0], ErrorCode.UnknownMemberId)
                : null;
        }

        if (_cluster.CommitOffsets(_groupId, capturedCommit.Offsets, GetOffsetCommitterUnderLock()) is { } error)
        {
            return error;
        }

        MarkOffsetsCommittedUnderLock(capturedCommit.Offsets);
        return null;
    }

    private bool IsCapturedCommitCurrentUnderLock(in CapturedCommitOffsets capturedCommit)
    {
        return capturedCommit.ConsumerGroupGeneration < 0 ||
        _groupId is not null &&
        _cluster.GetConsumerGroupGeneration(_groupId) == capturedCommit.ConsumerGroupGeneration;
    }

    private bool HasPotentialConsumerFault()
    {
        return HasPotentialConsumerFault(expectedConsumerStateVersion: -1, expectedConsumerGroupGeneration: -1);
    }

    private bool HasPotentialConsumerFault(
        int expectedConsumerStateVersion,
        int expectedConsumerGroupGeneration)
    {
        long subscriptionTopologyVersion = Volatile.Read(ref _subscriptionTopologyVersion);
        if (subscriptionTopologyVersion >= 0 && subscriptionTopologyVersion != _cluster.TopologyVersion)
        {
            lock (_gate)
            {
                RefreshSubscriptionUnderLock();
            }
        }

        IKafkaFaultPlan faultPlan = _cluster.FaultPlan;
        KafkaFaultPlan? indexedPlan = _indexedFaultPlan;
        long planVersion = indexedPlan is null ? faultPlan.Version : indexedPlan.Version;
        int consumerStateVersion = Volatile.Read(ref _consumerStateVersion);
        bool autoCommitEnabled = _groupId is not null &&
                                _options.OffsetCommitMode == OffsetCommitMode.Auto;
        bool commitFaultEligible = autoCommitEnabled &&
                                  (indexedPlan is null ||
                                   indexedPlan.HasPotentialMatch(
                                       KafkaFaultOperation.Commit,
                                       _groupId!));
        bool requiresStoredOffset = commitFaultEligible &&
                                   !_options.EnableAutoOffsetStore;
        int storedOffsetsVersion = requiresStoredOffset
            ? Volatile.Read(ref _storedOffsetsVersion)
            : -1;
        int consumerGroupGeneration = GetObservedConsumerGroupGeneration();
        if (expectedConsumerStateVersion >= 0)
        {
            ThrowIfDisposed();
            if (consumerStateVersion != expectedConsumerStateVersion ||
                consumerGroupGeneration != expectedConsumerGroupGeneration)
            {
                ThrowSnapshotStateChanged();
            }
        }

        if (Volatile.Read(ref _potentialFaultPlanVersion) == planVersion &&
            Volatile.Read(ref _potentialFaultConsumerStateVersion) == consumerStateVersion &&
            Volatile.Read(ref _potentialFaultConsumerGroupGeneration) == consumerGroupGeneration &&
            Volatile.Read(ref _potentialFaultStoredOffsetsVersion) == storedOffsetsVersion)
        {
            return Volatile.Read(ref _hasPotentialConsumerFault);
        }

        lock (_gate)
        {
            consumerStateVersion = _consumerStateVersion;
            storedOffsetsVersion = requiresStoredOffset ? _storedOffsetsVersion : -1;
            IReadOnlySet<TopicPartition> assignment = GetPotentialFaultAssignmentUnderLock(
                out IReadOnlySet<TopicPartition> activeResources,
                out consumerGroupGeneration);

            bool includeCommit = commitFaultEligible &&
                                (_options.EnableAutoOffsetStore ||
                                 HasCommittableStoredOffsetUnderLock(
                                     assignment,
                                     consumerGroupGeneration));
            bool hasPotentialFault;
            if (indexedPlan is not null)
            {
                hasPotentialFault = indexedPlan.HasPotentialConsumerMatch(
                    _groupId,
                    activeResources,
                    assignment,
                    includeCommit,
                    out planVersion);
            }
            else
            {
                do
                {
                    planVersion = faultPlan.Version;
                    hasPotentialFault =
                        faultPlan.HasPotentialFault(KafkaFaultOperation.Fetch, _groupId, activeResources) ||
                        faultPlan.HasPotentialFault(KafkaFaultOperation.Consume, _groupId, activeResources) ||
                        includeCommit &&
                        faultPlan.HasPotentialFault(KafkaFaultOperation.Commit, _groupId, assignment);
                }
                while (planVersion != faultPlan.Version);
            }

            Volatile.Write(ref _hasPotentialConsumerFault, hasPotentialFault);
            Volatile.Write(ref _potentialFaultConsumerStateVersion, consumerStateVersion);
            Volatile.Write(ref _potentialFaultConsumerGroupGeneration, consumerGroupGeneration);
            Volatile.Write(ref _potentialFaultStoredOffsetsVersion, storedOffsetsVersion);
            Volatile.Write(ref _potentialFaultPlanVersion, planVersion);
            return hasPotentialFault;
        }
    }

    private IReadOnlySet<TopicPartition> GetPotentialFaultAssignmentUnderLock(
        out IReadOnlySet<TopicPartition> activeResources,
        out int consumerGroupGeneration)
    {
        RefreshSubscriptionUnderLock();
        while (true)
        {
            consumerGroupGeneration = GetObservedConsumerGroupGeneration();
            if (_potentialFaultAssignment is not null &&
                _potentialFaultAssignmentConsumerStateVersion == _consumerStateVersion &&
                _potentialFaultAssignmentConsumerGroupGeneration == consumerGroupGeneration)
            {
                activeResources = _potentialFaultActiveResources!;
                return _potentialFaultAssignment;
            }

            IReadOnlySet<TopicPartition> assignment = GetCurrentAssignmentUnderLock(out int assignmentGeneration);
            if (_groupId is not null &&
                assignmentGeneration >= 0 &&
                assignmentGeneration != _cluster.GetConsumerGroupGeneration(_groupId))
            {
                continue;
            }

            consumerGroupGeneration = assignmentGeneration;
            _potentialFaultAssignment = assignment;
            if (_paused.Count == 0)
            {
                activeResources = assignment;
            }
            else
            {
                var unpaused = new HashSet<TopicPartition>(assignment.Count);
                foreach (TopicPartition partition in assignment)
                {
                    if (!_paused.Contains(partition))
                    {
                        unpaused.Add(partition);
                    }
                }

                activeResources = unpaused;
            }

            _potentialFaultActiveResources = activeResources;
            _potentialFaultAssignmentConsumerStateVersion = _consumerStateVersion;
            _potentialFaultAssignmentConsumerGroupGeneration = consumerGroupGeneration;
            return assignment;
        }
    }

    private void InvalidatePotentialFaultActiveResourcesUnderLock()
    {
        Volatile.Write(ref _potentialFaultConsumerStateVersion, -1);
        _potentialFaultAssignmentConsumerStateVersion = -1;
    }

    private bool HasCommittableStoredOffsetUnderLock(
        IReadOnlySet<TopicPartition> assignment,
        int consumerGroupGeneration)
    {
        if (_committableOffsetConsumerStateVersion == _consumerStateVersion &&
            _committableOffsetConsumerGroupGeneration == consumerGroupGeneration &&
            _committableOffsetStoredOffsetsVersion == _storedOffsetsVersion)
        {
            return _hasCommittableStoredOffset;
        }

        bool hasCommittableStoredOffset = false;
        foreach (TopicPartition partition in _storedOffsets.Keys)
        {
            if (!assignment.Contains(partition))
            {
                continue;
            }

            hasCommittableStoredOffset = true;
            break;
        }

        _hasCommittableStoredOffset = hasCommittableStoredOffset;
        _committableOffsetConsumerStateVersion = _consumerStateVersion;
        _committableOffsetConsumerGroupGeneration = consumerGroupGeneration;
        _committableOffsetStoredOffsetsVersion = _storedOffsetsVersion;
        return hasCommittableStoredOffset;
    }

    private bool HasMatchingFault(in KafkaFaultScope operationScope)
    {
        return _cluster.FaultPlan.HasMatchingFault(operationScope);
    }

    private void StoreOffsetUnderLock(TopicPartitionOffset offset)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        if (_groupId is not null && _subscriptionTopologyVersion >= 0 &&
            !GetPotentialFaultAssignmentUnderLock(out _, out _).Contains(partition))
        {
            return;
        }

        _storedOffsets[partition] = offset;
        _storedOffsetsVersion++;
        DropCoveredBatchOffsetUnderLock(partition, offset.Offset);
    }

    private void StoreOffsetUnderLock(TopicPartition partition, long offset)
    {
        _storedOffsets[partition] = new TopicPartitionOffset(
            partition.Topic,
            partition.Partition,
            offset);
        _storedOffsetsVersion++;
        DropCoveredBatchOffsetUnderLock(partition, offset);
    }

    // Rebalances of the group do not affect a manually assigned consumer, because it is not a member.
    private int GetObservedConsumerGroupGeneration()
    {
        return _groupId is null || Volatile.Read(ref _subscriptionTopologyVersion) < 0
            ? -1
            : _cluster.GetConsumerGroupGeneration(_groupId);
    }

    private IReadOnlySet<TopicPartition> GetCurrentAssignmentUnderLock()
    {
        return GetCurrentAssignmentUnderLock(out _);
    }

    private TopicPartition[] GetOrderedCurrentAssignmentUnderLock(
        out int consumerGroupGeneration)
    {
        IReadOnlySet<TopicPartition> assignment = GetPotentialFaultAssignmentUnderLock(
            out _,
            out consumerGroupGeneration);
        if (_orderedAssignmentConsumerStateVersion == _consumerStateVersion &&
            _orderedAssignmentConsumerGroupGeneration == consumerGroupGeneration)
        {
            return _orderedAssignment;
        }

        var orderedAssignment = new TopicPartition[assignment.Count];
        int partitionIndex = 0;
        foreach (TopicPartition partition in assignment)
        {
            orderedAssignment[partitionIndex++] = partition;
        }

        Array.Sort(orderedAssignment, static (left, right) =>
        {
            int topicComparison = string.CompareOrdinal(left.Topic, right.Topic);
            return topicComparison != 0
                ? topicComparison
                : left.Partition.CompareTo(right.Partition);
        });

        _orderedAssignment = orderedAssignment;
        _orderedAssignmentConsumerStateVersion = _consumerStateVersion;
        _orderedAssignmentConsumerGroupGeneration = consumerGroupGeneration;
        return orderedAssignment;
    }

    private IReadOnlySet<TopicPartition> GetCurrentAssignmentUnderLock(out int consumerGroupGeneration)
    {
        RefreshSubscriptionUnderLock();
        // The group assigns partitions only to subscribed consumers.
        if (_groupId is null || _memberId is null || _subscriptionTopologyVersion < 0)
        {
            consumerGroupGeneration = -1;
            return _assignment;
        }

        if (_consumerGroupGeneration < 0 || _consumerGroupRegistrationId == 0)
        {
            consumerGroupGeneration = -1;
            return new HashSet<TopicPartition>();
        }

        IReadOnlySet<TopicPartition> owned = _cluster.GetConsumerGroupAssignment(
            _groupId,
            _memberId,
            _consumerGroupRegistrationId,
            out consumerGroupGeneration,
            out IReadOnlyDictionary<TopicPartition, int> ownership);
        var current = owned.Where(_assignment.Contains).ToHashSet();
        var addedPositions = new Dictionary<TopicPartition, long>();
        foreach (TopicPartition partition in current)
        {
            if (!_assignmentOwnership.TryGetValue(partition, out int previousOwnership) ||
                previousOwnership != ownership[partition] || !_positions.ContainsKey(partition))
            {
                addedPositions[partition] = GetStartOffset(partition);
            }
        }

        foreach (TopicPartition partition in _positions.Keys.ToArray())
        {
            if (!current.Contains(partition) || addedPositions.ContainsKey(partition))
            {
                RevokePartitionUnderLock(partition);
            }
        }

        foreach ((TopicPartition partition, long position) in addedPositions)
        {
            _positions[partition] = position;
        }

        if (consumerGroupGeneration != _consumerGroupGeneration || addedPositions.Count != 0)
        {
            _consumerStateVersion++;
        }

        _assignmentOwnership = ownership;
        _consumerGroupGeneration = consumerGroupGeneration;
        return current;
    }

    /// <summary>
    /// Reports assignment changes observed since the last call: revoked (or lost, after an
    /// administrative removal) partitions first, then newly assigned ones.
    /// </summary>
    private async ValueTask DeliverRebalanceEventsAsync(
        CompositeRebalanceListener listener,
        CancellationToken cancellationToken)
    {
        while (await TryDeliverRebalanceEventsAsync(listener, cancellationToken).ConfigureAwait(false) is { } activeDelivery)
        {
            await activeDelivery.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns the delivery of another consume call that must end before the changes can be reported,
    /// or <see langword="null"/> when there is nothing left to report.
    /// </summary>
    private async ValueTask<Task?> TryDeliverRebalanceEventsAsync(
        CompositeRebalanceListener listener,
        CancellationToken cancellationToken)
    {
        await AwaitPendingRebalanceCallbackAsync(cancellationToken).ConfigureAwait(false);

        List<TopicPartition>? revoked = null;
        List<TopicPartition>? assigned = null;
        List<(TopicPartition Partition, int Ownership)>? regained = null;
        bool lost;
        int leaveVersion;
        Task<RebalanceDeliveryOutcome>? outerDelivery;
        TaskCompletionSource<RebalanceDeliveryOutcome> delivery;
        RebalanceDeliveryOutcome outcome = default;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_leavingGroup)
            {
                return null;
            }

            leaveVersion = _listenerLeaveVersion;

            bool subscribed = _subscriptionTopologyVersion >= 0;
            IReadOnlySet<TopicPartition>? current = subscribed ? GetCurrentAssignmentUnderLock() : null;
            if (_listenerConsumerStateVersion == _consumerStateVersion)
            {
                return null;
            }

            outerDelivery = _activeRebalanceDelivery;
            if (outerDelivery is not null && !ReferenceEquals(s_rebalanceCallbackOwner.Value, this))
            {
                // Callbacks run one at a time. Only a callback that consumes must not wait for itself.
                return outerDelivery;
            }

            _listenerConsumerStateVersion = _consumerStateVersion;
            lost = _listenerAssignmentLost || IsGroupMembershipLostUnderLock();
            _listenerAssignmentLost = false;
            foreach (TopicPartition partition in _listenerAssignment)
            {
                if (current is null || !current.Contains(partition))
                {
                    (revoked ??= []).Add(partition);
                }
                else if (_listenerOwnership.TryGetValue(partition, out int reportedOwnership) &&
                         _assignmentOwnership.TryGetValue(partition, out int ownership) &&
                         reportedOwnership != ownership)
                {
                    // Lost and regained since the last report: its position was reset, so the
                    // listener sees it revoked and assigned again.
                    (revoked ??= []).Add(partition);
                    (assigned ??= []).Add(partition);
                    (regained ??= []).Add((partition, reportedOwnership));
                }
            }

            foreach (TopicPartition partition in _partialListenerAssignment)
            {
                if (current is null || !current.Contains(partition))
                {
                    (revoked ??= []).Add(partition);
                }
                else if (_listenerOwnership.TryGetValue(partition, out int reportedOwnership) &&
                         _assignmentOwnership.TryGetValue(partition, out int ownership) &&
                         reportedOwnership != ownership)
                {
                    // Lost and regained since the interrupted assignment; assigned again below.
                    (revoked ??= []).Add(partition);
                    (regained ??= []).Add((partition, reportedOwnership));
                }
            }

            if (current is not null)
            {
                foreach (TopicPartition partition in current)
                {
                    if (!_listenerAssignment.Contains(partition))
                    {
                        if (!_partialListenerAssignment.Contains(partition))
                        {
                            listener.Forget(partition);
                        }

                        (assigned ??= []).Add(partition);
                    }
                }
            }

            _partialListenerAssignment.Clear();
            if (revoked is not null)
            {
                _listenerAssignment.ExceptWith(revoked);
            }

            if (assigned is not null)
            {
                _listenerAssignment.UnionWith(assigned);
                foreach (TopicPartition partition in assigned)
                {
                    if (_assignmentOwnership.TryGetValue(partition, out int ownership))
                    {
                        _listenerOwnership[partition] = ownership;
                    }
                }
            }
            // Lost partitions cannot be committed; a partition regained before this call kept its offsets.
            foreach (TopicPartition partition in _listenerAssignment)
            {
                _departingOffsets.Remove(partition);
            }

            if (lost && revoked is not null)
            {
                RemoveDepartingOffsetsUnderLock(revoked);
            }
            // Published under the lock, so a leave that snapshots the assignment after this waits for it.
            delivery = new TaskCompletionSource<RebalanceDeliveryOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeRebalanceDelivery = delivery.Task;
        }

        bool revocationDelivered = revoked is null;
        try
        {
            if (revoked is not null)
            {
                if (lost)
                {
                    await InvokeListenerAsync(
                        static (listener, partitions, token) => listener.OnPartitionsLostAsync(partitions, token),
                        listener, revoked, cancellationToken, lost: true).ConfigureAwait(false);
                }
                else
                {
                    await RevokeListenerPartitionsAsync(listener, revoked, cancellationToken).ConfigureAwait(false);
                }
            }

            revocationDelivered = true;
            if (assigned is not null)
            {
                // A revocation callback that closed or unsubscribed has already revoked everything.
                lock (_gate)
                {
                    if (_leavingGroup || _disposed || !_listenerAssignment.Contains(assigned[0]))
                    {
                        return null;
                    }
                }

                await InvokeListenerAsync(
                    static (listener, partitions, token) => listener.OnPartitionsAssignedAsync(partitions, token),
                    listener, assigned, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            // A callback that did not complete is reported again by the next consume call, as
            // KafkaConsumer keeps interrupted rebalance callbacks pending. An interrupted
            // revocation keeps its departing offsets committable until it completes.
            lock (_gate)
            {
                if (_listenerLeaveVersion != leaveVersion)
                {
                    // Leaving the group already took its snapshot; it also revokes the interrupted
                    // partitions. The composite skips an assignment the listeners never saw.
                    outcome = new RebalanceDeliveryOutcome(revocationDelivered ? null : revoked, lost);
                    throw;
                }

                if (!revocationDelivered)
                {
                    _listenerAssignment.UnionWith(revoked!);
                    _listenerAssignmentLost |= lost;
                }

                if (assigned is not null)
                {
                    _listenerAssignment.ExceptWith(assigned);
                }

                if (!revocationDelivered && regained is not null)
                {
                    // A regained partition keeps its old token, so the retry reports it again.
                    foreach ((TopicPartition partition, int ownership) in regained)
                    {
                        _listenerAssignment.Add(partition);
                        _listenerOwnership[partition] = ownership;
                    }
                }

                if (assigned is not null)
                {
                    foreach (TopicPartition partition in assigned)
                    {
                        if (!_listenerAssignment.Contains(partition) && listener.IsKnownToAnyListener(partition))
                        {
                            _partialListenerAssignment.Add(partition);
                        }
                    }
                }

                _listenerConsumerStateVersion = -1;
            }

            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeRebalanceDelivery, delivery.Task))
                {
                    // A delivery from inside a callback ends before that callback does.
                    _activeRebalanceDelivery = outerDelivery is { IsCompleted: false } ? outerDelivery : null;
                }

                // Completed under the lock, so a nested delivery never restores one that has ended.
                delivery.SetResult(outcome);
            }
        }
    }

    private async ValueTask RevokeListenerPartitionsAsync(
        CompositeRebalanceListener listener,
        IEnumerable<TopicPartition> revoked,
        CancellationToken cancellationToken)
    {
        // A cancelled callback keeps the offsets for its retry. Another revocation may have
        // started meanwhile; keep the offsets it saved.
        await InvokeListenerAsync(
            static (listener, partitions, token) => listener.OnPartitionsRevokedAsync(partitions, token),
            listener, revoked, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            RemoveDepartingOffsetsUnderLock(revoked);
        }
    }

    // An administrative removal evicted the subscribed member; Unsubscribe clears the registration instead.
    private bool IsGroupMembershipLostUnderLock()
    {
        return _subscriptionTopologyVersion >= 0 && _consumerGroupRegistrationId != 0 && _consumerGroupGeneration < 0;
    }

    private void RemoveDepartingOffsetsUnderLock(IEnumerable<TopicPartition> partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            _departingOffsets.Remove(partition);
        }
    }

    /// <summary>
    /// Runs a listener callback the way <c>KafkaConsumer</c> does: an exception other than
    /// <see cref="OperationCanceledException"/> is ignored and does not stop consumption.
    /// </summary>
    private async ValueTask InvokeListenerAsync(
        Func<CompositeRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        CompositeRebalanceListener listener,
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken,
        bool lost = false)
    {
        // Flows into the callback only; the async method restores the previous value on return.
        s_rebalanceCallbackOwner.Value = this;
        s_isLostCallback.Value = lost;
        try
        {
            await callback(listener, partitions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // KafkaConsumer logs the failure; the in-memory consumer has no logger.
        }
    }

    /// <summary>
    /// Called before a transition replaces an evicted subscription: the reported partitions are
    /// lost, so their offsets must not become committable and the listener must see a loss.
    /// </summary>
    private void ObserveListenerMembershipLossUnderLock()
    {
        if ((_listenerAssignment.Count == 0 && _partialListenerAssignment.Count == 0) || _subscriptionTopologyVersion < 0)
        {
            return;
        }

        _ = GetCurrentAssignmentUnderLock();
        if (!IsGroupMembershipLostUnderLock())
        {
            return;
        }

        RemoveDepartingOffsetsUnderLock(_listenerAssignment);
        _listenerAssignmentLost = true;
    }

    private void PreserveDepartingOffsetUnderLock(TopicPartition partition)
    {
        if (_listenerAssignmentLost || !_listenerAssignment.Contains(partition))
        {
            return;
        }

        if (TryGetUncommittedOffsetUnderLock(partition, out TopicPartitionOffset offset))
        {
            _departingOffsets[partition] = offset;
        }
    }

    /// <summary>
    /// Gets the offset that <see cref="CommitAsync(CancellationToken)"/> would commit for the partition.
    /// With automatic offset storage, the commit proves the batch progress or the record in doubt.
    /// </summary>
    private bool TryGetUncommittedOffsetUnderLock(TopicPartition partition, out TopicPartitionOffset offset)
    {
        if (_options.EnableAutoOffsetStore &&
            (TryGetDepartingBatchCheckpointUnderLock(partition, out long nextOffset) ||
             TryGetInDoubtOffsetUnderLock(partition, out nextOffset) ||
             TryGetReturnedBatchOffsetUnderLock(partition, out nextOffset)))
        {
            offset = new TopicPartitionOffset(partition.Topic, partition.Partition, nextOffset);
            return true;
        }

        return _storedOffsets.TryGetValue(partition, out offset);
    }

    private bool TryGetInDoubtOffsetUnderLock(TopicPartition partition, out long nextOffset)
    {
        nextOffset = _inDoubtNextOffset;
        return nextOffset >= 0 && _inDoubtPartition.Equals(partition);
    }

    /// <summary>
    /// Revokes every partition reported to the listener because the member is leaving its group.
    /// Suppresses further notifications until the caller finishes leaving.
    /// </summary>
    private ValueTask StartListenerRevocation(bool closing, CancellationToken cancellationToken)
    {
        if (_rebalanceListener is not { } listener)
        {
            return ValueTask.CompletedTask;
        }

        TopicPartition[] revoked;
        bool lost;
        Task<RebalanceDeliveryOutcome>? activeDelivery;
        lock (_gate)
        {
            if (closing ? _disposed : _leavingGroup)
            {
                return ValueTask.CompletedTask;
            }

            // Refresh membership first: after an administrative removal the partitions are lost
            // and must not stay committable from the callback.
            bool subscribed = _subscriptionTopologyVersion >= 0;
            if (subscribed)
            {
                _ = GetCurrentAssignmentUnderLock();
            }

            lost = _listenerAssignmentLost || IsGroupMembershipLostUnderLock();
            _listenerAssignmentLost = false;
            _leavingGroup = true;
            if (lost)
            {
                RemoveDepartingOffsetsUnderLock(_listenerAssignment);
            }
            else
            {
                foreach (TopicPartition partition in _listenerAssignment)
                {
                    PreserveDepartingOffsetUnderLock(partition);
                }
            }

            revoked = [.. _listenerAssignment, .. _partialListenerAssignment];
            _listenerAssignment.Clear();
            _partialListenerAssignment.Clear();
            _listenerConsumerStateVersion = -1;
            _listenerLeaveVersion++;
            // Captured with the snapshot: a delivery that ends after this hands its unfinished
            // partitions to this task's outcome, even if it clears the field first.
            activeDelivery = _activeRebalanceDelivery;
        }

        return RevokeAsync(listener, revoked, lost, activeDelivery, cancellationToken);

        async ValueTask RevokeAsync(
            CompositeRebalanceListener listener,
            TopicPartition[] revoked,
            bool lost,
            Task<RebalanceDeliveryOutcome>? activeDelivery,
            CancellationToken cancellationToken)
        {
            // A callback that closes or unsubscribes must not wait for its own completion.
            if (!ReferenceEquals(s_rebalanceCallbackOwner.Value, this))
            {
                await AwaitPendingRebalanceCallbackAsync(cancellationToken).ConfigureAwait(false);
                if (activeDelivery is { } delivery)
                {
                    RebalanceDeliveryOutcome outcome = await delivery.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (outcome.Restored is not null)
                    {
                        revoked = [.. revoked.Union(outcome.Restored)];
                        if (outcome.Lost && !lost)
                        {
                            lost = true;
                            lock (_gate)
                            {
                                RemoveDepartingOffsetsUnderLock(revoked);
                            }
                        }
                    }
                }
            }

            if (revoked.Length == 0)
            {
                return;
            }

            try
            {
                await InvokeListenerAsync(
                    lost
                        ? static (listener, partitions, token) => listener.OnLeavingAsync(partitions, lost: true, token)
                        : static (listener, partitions, token) => listener.OnLeavingAsync(partitions, lost: false, token),
                    listener, revoked, cancellationToken, lost).ConfigureAwait(false);
            }
            finally
            {
                // Leaving the group never retries the callback, so its offsets must not stay
                // committable, even when the callback was cancelled.
                lock (_gate)
                {
                    RemoveDepartingOffsetsUnderLock(revoked);
                }
            }
        }
    }

    /// <summary>
    /// Waits for an Unsubscribe revocation that completed asynchronously. Cancellation stops the
    /// wait but keeps the callback pending, so a later consume or close call still awaits it.
    /// </summary>
    private async ValueTask AwaitPendingRebalanceCallbackAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _pendingRebalanceCallback) is not { } pending)
        {
            return;
        }

        await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        _ = Interlocked.CompareExchange(ref _pendingRebalanceCallback, null, pending);
    }

    /// <summary>
    /// The interrupted revocation that a consume-time rebalance delivery left unfinished after
    /// leaving the group took its snapshot.
    /// </summary>
    private readonly record struct RebalanceDeliveryOutcome(List<TopicPartition>? Restored, bool Lost);

    private void RevokePartitionUnderLock(TopicPartition partition)
    {
        PreserveDepartingOffsetUnderLock(partition);
        if (_pendingAutoCommitAdvancements is not null &&
            _pendingAutoCommitAdvancements.TryGetValue(partition, out PendingAutoCommitAdvancement pending))
        {
            // Keep the internal pause until the reservation completes. Revocation drops any
            // caller pause, so completion must resume a partition that has since been regained.
            _pendingAutoCommitAdvancements[partition] = pending with
            {
                Invalidated = true,
                ResumePartition = true
            };
        }
        else
        {
            _paused.Remove(partition);
        }

        _positions.Remove(partition);
        if (_storedOffsets.Remove(partition))
        {
            _storedOffsetsVersion++;
        }

        DiscardInDoubtRecordUnderLock(partition);
        MarkRepositionedUnderLock(partition);
        if (_retryInDoubtPartition.Equals(partition))
        {
            _retryInDoubtNextOffset = -1;
        }
    }

    private void RefreshSubscriptionUnderLock(
        bool replaceAssignment = false,
        IReadOnlySet<TopicPartition>? retainable = null)
    {
        if (!replaceAssignment &&
            (_subscriptionTopologyVersion < 0 || _subscriptionTopologyVersion == _cluster.TopologyVersion))
        {
            return;
        }

        (long version, (string Name, Guid Id, int PartitionCount)[] topics) = _cluster.GetTopologySnapshot();
        var partitions = new HashSet<TopicPartition>();
        var topicIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach ((string Name, Guid Id, int PartitionCount) topic in topics)
        {
            bool matches;
            if (_subscriptionRegex is not null)
            {
                matches = _subscriptionRegex.IsMatch(topic.Name);
            }
            else if (_topicFilter is not null)
            {
                matches = _topicFilter(topic.Name);
            }
            else
            {
                matches = _subscription.Contains(topic.Name);
            }

            if (!matches)
            {
                continue;
            }

            topicIds.Add(topic.Name, topic.Id);
            for (int partition = 0; partition < topic.PartitionCount; partition++)
            {
                partitions.Add(new TopicPartition(topic.Name, partition));
            }
        }

        if (replaceAssignment)
        {
            ReplaceAssignment(partitions, initializePositions: false, retainable);
        }
        else
        {
            var added = new HashSet<TopicPartition>();
            foreach (TopicPartition partition in partitions)
            {
                if (!_assignment.Contains(partition) ||
                    !_subscriptionTopicIds.TryGetValue(partition.Topic, out Guid previousId) ||
                    previousId != topicIds[partition.Topic])
                {
                    added.Add(partition);
                }
            }

            TopicPartition[] removed = _assignment
                .Where(partition => !partitions.Contains(partition) || added.Contains(partition))
                .ToArray();
            foreach (TopicPartition partition in removed)
            {
                _assignment.Remove(partition);
                RevokePartitionUnderLock(partition);
            }

            _assignment.UnionWith(added);

            if (removed.Length != 0 || added.Count != 0)
            {
                EnsureCommitOffsetCapacity(_assignment.Count);
                _consumerStateVersion++;
                if (_groupId is not null && _memberId is not null && _consumerGroupRegistrationId != 0)
                {
                    _cluster.UpdateConsumerGroupSubscription(_groupId, _memberId, _consumerGroupRegistrationId, _assignment);
                }
            }
        }

        if (_topicFilter is not null)
        {
            _subscription.Clear();
            _subscription.UnionWith(topicIds.Keys);
        }

        _subscriptionTopicIds = topicIds;
        Volatile.Write(ref _subscriptionTopologyVersion, version);
    }

    private void RegisterConsumerGroupMemberUnderLock()
    {
        if (_groupId is null || _memberId is null)
        {
            return;
        }

        long previousRegistrationId = _consumerGroupRegistrationId;
        _consumerGroupGeneration = _cluster.RegisterConsumerGroupMember(
            _groupId,
            _memberId,
            _assignment,
            out _consumerGroupRegistrationId, _options.GroupInstanceId, previousRegistrationId,
            isManualAssignment: _subscriptionTopologyVersion < 0);
        _ = GetCurrentAssignmentUnderLock();
    }

    private void UnregisterConsumerGroupMemberUnderLock()
    {
        if (_groupId is null || _memberId is null)
        {
            return;
        }

        _cluster.UnregisterConsumerGroupMember(
            _groupId,
            _memberId,
            _consumerGroupRegistrationId);
        _consumerGroupGeneration = -1;
        _consumerGroupRegistrationId = 0;
        _assignmentOwnership = new Dictionary<TopicPartition, int>();
    }

    private void ApplyGroupTransitionFaults()
    {
        if (_groupId is null)
        {
            return;
        }

        ApplyGroupTransitionFaultUnderLock(KafkaFaultOperation.JoinGroup);
        ApplyGroupTransitionFaultUnderLock(KafkaFaultOperation.SyncGroup);
        ApplyGroupTransitionFaultUnderLock(KafkaFaultOperation.Rebalance);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetFaultPlanVersion()
    {
        KafkaFaultPlan? indexedPlan = _indexedFaultPlan;
        return indexedPlan is null
            ? _cluster.FaultPlan.Version
            : indexedPlan.Version;
    }

    private void ApplyGroupTransitionFaultUnderLock(KafkaFaultOperation operation)
    {
        ApplySynchronousFault(new KafkaFaultScope(operation, groupId: _groupId));
        ThrowIfDisposed();
        ThrowIfAutoCommitAdvancementPendingUnderLock();
    }

    private void ApplySynchronousFault(KafkaFaultScope scope)
    {
        ValueTask operation = _cluster.FaultPlan.ApplyAsync(scope);
        if (!operation.IsCompleted)
        {
            throw new InvalidOperationException(
                "Pause barriers require an asynchronous in-memory consumer operation.");
        }

        operation.GetAwaiter().GetResult();
    }

    private void ApplySynchronousFaultIfMatching(KafkaFaultScope scope)
    {
        if (HasMatchingFault(scope))
        {
            ApplySynchronousFault(scope);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
