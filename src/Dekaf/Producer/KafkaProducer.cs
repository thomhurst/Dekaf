using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Serialization;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Producer;

/// <summary>
/// Kafka producer implementation.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed partial class KafkaProducer<TKey, TValue> :
    IKafkaProducer<TKey, TValue>,
    IProducerConfigurationInfo,
    IProducerMetadata,
    IKafkaClientInstanceIdentity,
    IKafkaClientStatusProvider,
    IProducerDiagnostics,
    IProducerFastPath<TKey, TValue>,
    IBudgetedInstance
{
    internal ValueTask CloseConnectionsForTestingAsync()
    {
        return _connectionPool.CloseAllAsync();
    }

    internal async ValueTask StopSenderLoopsForTestingAsync()
    {
        await _senderCts.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_senderTask, _lingerTask)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Test seam: when set, receives the max.block.ms budget source of an idempotent
    /// InitProducerId instead of arming its timer, so a test expires the budget at a point it
    /// observed rather than racing a wall-clock timer against scheduling stalls.
    /// </summary>
    internal Action<CancellationTokenSource>? ArmIdempotentInitializationBudgetForTesting
    {
        get; set;
    }

    private readonly ProducerOptions _options;
    private readonly ISerializer<TKey> _keySerializer;
    private readonly ISerializer<TValue> _valueSerializer;
    // Non-null when a serializer needs a one-time async setup (e.g. a Schema Registry fetch) before the
    // synchronous Serialize can run without blocking. Null for the common case (built-in serializers).
    private readonly IAsyncSerializerPreparer<TKey>? _keyPreparer;
    private readonly IAsyncSerializerPreparer<TValue>? _valuePreparer;
    private readonly IAsyncSerializerPreparationAdmission<TKey>? _keyPreparationAdmission;
    private readonly IAsyncSerializerPreparationAdmission<TValue>? _valuePreparationAdmission;
    // Non-null when the user configured an IAsyncSerializer for that component (issue #2309:
    // serializers that perform per-message I/O, e.g. envelope encryption with short-lived keys).
    // When either is set, every produce entry point routes to the asynchronous serialization path
    // before the synchronous fast path is reached; the corresponding sync slot holds a throwing
    // AsyncOnlySerializerPlaceholder. Null for the common case, costing the fast path one
    // readonly-bool branch (same shape as the _keyPreparer check above).
    private readonly IAsyncSerializer<TKey>? _asyncKeySerializer;
    private readonly IAsyncSerializer<TValue>? _asyncValueSerializer;
    private readonly bool _hasAsyncSerializers;
    private readonly bool _producesRecordHeaders;

    /// <summary>
    /// Built-in key and value serdes whose output is exactly their input, so the produce paths can
    /// copy the caller's bytes once, straight into the batch, instead of through the thread-local
    /// serialization buffer first (issue #4913).
    /// </summary>
    private readonly DirectBytesSerde _keyDirectBytes;
    private readonly DirectBytesSerde _valueDirectBytes;

    private readonly IPartitioner _partitioner;
    private readonly bool _usesCustomPartitioner;
    private readonly IUniformStickyPartitioner? _uniformStickyPartitioner;
    private readonly ConnectionPool _connectionPool;
    private readonly ClientStateNotifier? _clientStateNotifier;
    private readonly MetadataManager _metadataManager;
    private readonly IDisposable _brokerCountDiscoveredRegistration;
    private readonly ClientTelemetryMetricCollector _telemetryMetricCollector;
    private readonly ClientTelemetryManager _telemetryManager;
    private readonly RecordAccumulator _accumulator;
    internal RecordAccumulator RecordAccumulator => _accumulator;
    private readonly CompressionCodecRegistry _compressionCodecs;
    private readonly ILogger _logger;
    private readonly IDekafMemoryBudget _memoryBudget;
    private readonly bool _ownsInfrastructure;
    private readonly SharedProducerTopics? _sharedTopics;
    private readonly IDisposable? _sharedTopicRegistration;
    // An identity token keeps a thread cache from retaining this producer after disposal.
    private readonly object _topicCacheIdentity = new();

    private readonly CancellationTokenSource _senderCts;
    private readonly CancellationTokenSource _appendWorkerCts;
    private readonly Task _senderTask;
    private readonly Task _lingerTask;
    private readonly ConcurrentDictionary<Task, byte> _partitionEnrollmentTasks = new();

    // Overlapping ProduceAsync calls for a cold topic must reach the accumulator in submission
    // order, including calls made after discovery publishes metadata but before earlier sends append.
    private readonly ConcurrentDictionary<string, LinkedList<TaskCompletionSource>> _metadataAdmissions =
        new(concurrencyLevel: 1, capacity: 1, StringComparer.Ordinal);
    private readonly System.Threading.Lock _metadataAdmissionLock = new();
    private volatile bool _hasMetadataAdmissions;

    // Per-broker sender threads: each broker gets a dedicated BrokerSender with its own
    // channel and send loop. The per-broker in-flight semaphore enables pipelining across
    // different partitions. Ordering relies on broker idempotent producer support.
    private readonly ConcurrentDictionary<int, BrokerSender> _brokerSenders = new();

    // Cold-path handoffs. The sender loop acknowledges each request only after every
    // batch from its preceding accumulator drain has been published to broker senders.
    private readonly ConcurrentQueue<BrokerSender> _rerouteBarriers = new();
    private int _hasRerouteBarriers;

    // Bridges internal controller state (buffer memory, broker budgets, connection
    // scaling) to the "Dekaf" meter's observable gauges. Pull-based: costs nothing
    // unless a metrics listener polls.
    private readonly ProducerStateSource _stateSource;

    // Explicit initialization: users must call InitializeAsync() or use BuildAsync() before producing.
    private volatile bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private volatile int _produceApiVersion = -1;
    private int _disposed;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public string? ClusterId => _metadataManager.ClusterId;

    private ClientTelemetryResourceAttributes CaptureTelemetryResourceAttributes()
    {
        return new(
            ClientRack: _options.ClientRack,
            TransactionalId: _options.TransactionalId);
    }

    IReadOnlyList<string> IProducerConfigurationInfo.BootstrapServers => _options.BootstrapServers;

    string? IProducerConfigurationInfo.ClientId => _connectionPool.ClientId;

    /// <inheritdoc />
    public Guid? ClientInstanceId => _telemetryManager.ClientInstanceId;

    /// <inheritdoc />
    public KafkaClientStatus GetStatus()
    {
        return KafkaClientStatusFactory.Capture(
        KafkaClientRole.Producer,
        _connectionPool,
        _metadataManager,
        Volatile.Read(ref _disposed) != 0,
        clientInstanceId: ClientInstanceId,
        producer: new ProducerBacklogStatus(
            _accumulator.BufferedBytes,
            _accumulator.MaxBufferMemory,
            _accumulator.UnsealedBatchCount,
            _accumulator.DispatchQueuedBatchCount,
            _accumulator.InFlightBatchCount,
            _accumulator.BufferPressureEvents)
        {
            PendingRecordCount = _accumulator.GetPendingRecordCount()
        });
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ProducerPartitionMetadata>> GetPartitionsForAsync(
        string topic,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();
        cancellationToken.ThrowIfCancellationRequested();

        return _metadataManager.TryGetCachedTopicMetadata(topic, out TopicInfo? topicInfo)
            ? new ValueTask<IReadOnlyList<ProducerPartitionMetadata>>(ProjectPartitionMetadata(topicInfo!))
            : GetPartitionsForSlowAsync(topic, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<ProducerPartitionMetadata>> GetPartitionsForSlowAsync(
        string topic,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.MaxBlockMs);

        TopicInfo? topicInfo;
        try
        {
            topicInfo = await _metadataManager.GetTopicMetadataForInspectionAsync(topic, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateMetadataTimeoutException(topic, ex);
        }

        if (topicInfo is null)
        {
            throw KafkaException.FromErrorCode(
                ErrorCode.UnknownTopicOrPartition,
                $"Topic '{topic}' was not present in broker metadata.");
        }

        if (topicInfo.ErrorCode != ErrorCode.None)
        {
            throw KafkaException.FromErrorCode(
                topicInfo.ErrorCode,
                $"Failed to fetch metadata for topic '{topic}': {topicInfo.ErrorCode}.");
        }

        return ProjectPartitionMetadata(topicInfo);
    }

    private static IReadOnlyList<ProducerPartitionMetadata> ProjectPartitionMetadata(TopicInfo topicInfo)
    {
        IReadOnlyList<PartitionInfo> source = topicInfo.Partitions;
        var result = new ProducerPartitionMetadata[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            PartitionInfo partition = source[i];
            result[i] = new ProducerPartitionMetadata
            {
                TopicPartition = new TopicPartition(topicInfo.Name, partition.PartitionIndex),
                LeaderId = partition.LeaderId,
                LeaderEpoch = partition.LeaderEpoch,
                ReplicaIds = CopyNodeIds(partition.ReplicaNodes),
                InSyncReplicaIds = CopyNodeIds(partition.IsrNodes),
                OfflineReplicaIds = CopyNodeIds(partition.OfflineReplicas)
            };
        }

        return new ReadOnlyCollection<ProducerPartitionMetadata>(result);
    }

    private static IReadOnlyList<int> CopyNodeIds(IReadOnlyList<int>? source)
    {
        if (source is not { Count: > 0 })
        {
            return Array.Empty<int>();
        }

        int[] result = new int[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            result[i] = source[i];
        }

        return new ReadOnlyCollection<int>(result);
    }

    // Idempotent / transaction state
    // Memory ordering: _idempotentInitialized is volatile (acquire/release semantics).
    // InitIdempotentProducerAsync sets _producerId, _producerEpoch, _accumulator.ProducerId/Epoch
    // BEFORE writing _idempotentInitialized = true (volatile write = release fence).
    // The fast path reads _idempotentInitialized (volatile read = acquire fence) BEFORE
    // any dependent reads, guaranteeing visibility of all prior writes.
    private long _producerId = -1;
    private short _producerEpoch = -1;

    // Combined producer ID/epoch snapshot for the send loops of idempotent (non-transactional)
    // producers. Replaced as one reference by PublishIdempotentProducerId so a send loop never
    // pairs a new producer ID with the exhausted epoch of the previous one.
    private volatile ProducerIdAndEpoch _idempotentProducerState = ProducerIdAndEpoch.None;
    private volatile bool _idempotentInitialized;
    private int _transactionCoordinatorId = -1;
    // Position in the broker list where the next coordinator lookup starts. Kept across lookups
    // so a broker that refuses or black-holes connections is not the first target of every
    // re-discovery; it rests on the last broker that answered.
    private int _coordinatorLookupCursor;
    internal volatile TransactionState _transactionState = TransactionState.Uninitialized;
    internal PreparedTransactionState _preparedTransactionState = PreparedTransactionState.Empty;
    // Written under _partitionsInTransactionLock; see TransactionOwnerToken.
    private volatile int _transactionOwnerToken;
    // The error code that drove the transaction into AbortableError/FatalError, surfaced by
    // the fail-fast produce guard for context. ErrorCode is short-backed, so volatile is valid.
    internal volatile ErrorCode _lastTransactionError = ErrorCode.None;
    private readonly SemaphoreSlim _transactionLock = new(1, 1);
    private readonly Func<long>? _transactionTimestampProvider;
    private readonly System.Threading.Lock _epochBumpLock = new();
    internal readonly System.Threading.Lock _partitionsInTransactionLock = new();

    // The identity an abort is replacing (see SetAbortReplacingProducerIdentity); -1 when no abort
    // is replacing one. Written and read under _partitionsInTransactionLock.
    private long _abortReplacedProducerId = -1;
    private short _abortReplacedProducerEpoch = -1;
    internal readonly HashSet<TopicPartition> _partitionsInTransaction = [];
    private readonly HashSet<TopicPartition> _pendingTransactionPartitions = [];
    private readonly HashSet<TopicPartition> _transactionPartitionsBeingEnrolled = [];
    private readonly HashSet<Action<Exception?>> _partitionEnrollmentWaiters = [];
    private readonly Dictionary<TopicPartition, Exception> _partitionEnrollmentErrors = [];
    // The failure of the first batch that made the current transaction abortable, reported as the
    // InnerException of the AbortableTransactionException that refuses produce, commit and
    // SendOffsets. Written under _partitionsInTransactionLock; cleared when the state returns to
    // Ready.
    private Exception? _transactionBatchFailure;
    // True while the broker cannot know the current transaction: set by BeginTransaction, cleared
    // before the first request that may enroll a partition or group offsets, by InitProducerId, which
    // may return a prepared transaction, and when a prepared transaction is finalized. Never set again before
    // the next BeginTransaction, so a repeated abort still sends EndTxn. See EndTransactionAsync.
    internal volatile bool _transactionHasNoBrokerState;
    // The append generation BeginTransaction gave the current transaction. A produce admitted in this
    // transaction holds exactly this value.
    private int _transactionBeginGeneration;
    // The newest append generation in which a produce was admitted or offsets were sent, whether or
    // not it succeeded. Equal to _transactionBeginGeneration once the current transaction has
    // attempted work. Only moves forward, so a produce that stalled in an earlier transaction cannot
    // mark this one or erase its mark. See MarkTransactionWorkAttempted.
    private int _transactionWorkAttemptedGeneration;
    private bool _partitionEnrollmentActive;
    private long _partitionEnrollmentGeneration;
    private readonly Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask> _addPartitionsToTransaction;
    // True from a TV2 EndTxn until the coordinator reports that transaction complete. Until then the
    // coordinator answers CONCURRENT_TRANSACTIONS to the next transaction's implicit enrollment, and
    // the partition leader only retries that after add.partitions.to.txn.retry.backoff.ms (20 ms by
    // default), so the first produce of the next transaction waits here instead (#5072). Written and
    // read under _partitionsInTransactionLock.
    private bool _awaitingPreviousTransactionCompletion;
    // Identifies the newest completion wait; an older poll that a later EndTxn superseded stops.
    private long _previousTransactionCompletionGeneration;
    // Set once the coordinator refuses DescribeTransactions (an ACL without Describe on the
    // transactional ID, or no support for the API): later transactions skip the wait.
    private volatile bool _previousTransactionCompletionPollingDisabled;
    // The transaction ID is fixed for this producer, including across overlapping poll generations.
    private readonly DescribeTransactionsRequest? _completionPollRequest;
    // Returns true once the coordinator no longer reports the ended transaction as completing.
    private readonly Func<CancellationToken, ValueTask<bool>> _isPreviousTransactionComplete;
    // The partition leader whose produce is implicitly enrolling new partitions of the current TV2
    // transaction, or NoImplicitEnrollmentLeader. The coordinator adds one leader's partitions at
    // a time and answers every other leader CONCURRENT_TRANSACTIONS, which the leader retries only
    // after add.partitions.to.txn.retry.backoff.ms (20 ms by default). Other leaders therefore hold
    // their new partitions until this one's produce is answered (#5075). Written and read under
    // _partitionsInTransactionLock.
    private int _implicitEnrollmentLeader = NoImplicitEnrollmentLeader;
    private const int NoImplicitEnrollmentLeader = int.MinValue;
    internal volatile bool _currentTransactionUsesTV2;
    private short _currentTransactionFeatureVersion;

    // In-flight batch tracker for coordinated retry with multiple in-flight batches per partition.
    // Always initialized but only actively used for idempotent producers. Non-idempotent producers
    // skip sequence assignment and inflight tracking in BrokerSender.SendCoalescedAsync, so the
    // tracker exists but Register/Complete are never called.
    private readonly PartitionInflightTracker _inflightTracker;

    // Pool for PooledValueTaskSource to avoid per-message allocations
    // Unlike TaskCompletionSource, these can be reset and reused
    private readonly ValueTaskSourcePool<RecordMetadata> _valueTaskSourcePool;

    // Interceptors - stored as typed array for zero-allocation iteration
    private readonly IProducerInterceptor<TKey, TValue>[]? _interceptors;

    // Application-level retry policy (null = no retries, zero overhead on fast path)
    private readonly IRetryPolicy? _retryPolicy;

    private readonly ConcurrentDictionary<string, string> _activityNameCache = new(StringComparer.Ordinal);

    // Single thread-local cache consolidating all per-thread producer state.
    // Reduces 9 separate [ThreadStatic] lookups (each hitting GetGCThreadStaticsByIndexSlow)
    // to a single lookup per method entry point.
    [ThreadStatic]
    private static ProducerThreadCache? s_threadCache;

    private readonly SerializationHeadersPool? _asyncSerializationHeadersPool;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ProducerThreadCache GetOrCreateCache()
    {
        return s_threadCache ??= new ProducerThreadCache();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Headers? PrepareSerializationHeaders(
        Headers? headers,
        ProducerThreadCache cache,
        out Headers.Checkpoint checkpoint,
        out bool usesWorkspace)
    {
        usesWorkspace = false;
        if (!_producesRecordHeaders)
        {
            checkpoint = headers?.CaptureCheckpoint() ?? default;
            return headers;
        }

        int depth = cache.SerializationHeaderWorkspaceDepth;
        Headers?[]? workspaces = cache.SerializationHeaderWorkspaces;
        if (workspaces is null)
        {
            workspaces = new Headers?[2];
            cache.SerializationHeaderWorkspaces = workspaces;
        }
        else if (depth == workspaces.Length)
        {
            Array.Resize(ref workspaces, depth * 2);
            cache.SerializationHeaderWorkspaces = workspaces;
        }

        Headers workspace = workspaces[depth] ??= new Headers(2);
        workspace.Clear();
        workspace.BeginRecordHeaderStaging(headers);
        cache.SerializationHeaderWorkspaceDepth = depth + 1;
        usesWorkspace = true;
        checkpoint = workspace.CaptureCheckpoint();
        return workspace;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Headers? PrepareAsyncSerializationHeaders(
        Headers? headers,
        ProducerThreadCache cache,
        out Headers.Checkpoint checkpoint,
        out bool rentedWorkspace)
    {
        rentedWorkspace = false;
        if (!_producesRecordHeaders)
        {
            checkpoint = headers?.CaptureCheckpoint() ?? default;
            return headers;
        }

        Headers? workspace = Interlocked.Exchange(ref cache.AsyncSerializationHeaders, null);
        if (workspace is null)
        {
            rentedWorkspace = true;
            workspace = _asyncSerializationHeadersPool!.Rent();
        }

        workspace.BeginRecordHeaderStaging(headers);
        checkpoint = default;
        return workspace;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RestoreAsyncSerializationHeaders(
        Headers? headers,
        in Headers.Checkpoint checkpoint,
        ProducerThreadCache cache,
        bool rentedWorkspace)
    {
        if (_producesRecordHeaders)
        {
            if (rentedWorkspace)
            {
                _asyncSerializationHeadersPool!.Return(headers!);
            }
            else
            {
                headers!.ResetSerializationWorkspace();
                Volatile.Write(ref cache.AsyncSerializationHeaders, headers);
            }

            return;
        }

        headers?.Restore(in checkpoint);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RestoreSerializationHeaders(
        Headers? headers,
        in Headers.Checkpoint checkpoint,
        ProducerThreadCache cache,
        bool usesWorkspace)
    {
        if (usesWorkspace)
        {
            headers!.ResetSerializationWorkspace();
            cache.SerializationHeaderWorkspaceDepth--;
            return;
        }

        headers?.Restore(in checkpoint);
    }

    /// <summary>
    /// Holds all per-thread cached state for the producer hot path.
    /// Consolidating into a single class reduces thread-static lookup overhead from 9 to 1.
    /// </summary>
    private sealed class ProducerThreadCache
    {
        // Reusable SerializationContext to avoid per-message allocations.
        // Since SerializationContext contains reference types (Topic, Headers), copying it
        // involves copying those references. Using ThreadStatic avoids repeated struct creation.
        // Default struct initialization (all fields = null/default) is safe.
        // The struct is updated via property setters before each use.
        public SerializationContext SerializationContext;

        // Cached timestamp for fire-and-forget produces.
        // DateTimeOffset.UtcNow is expensive (~15-30ns). By caching the timestamp and refreshing
        // it approximately every millisecond, we can reduce overhead in high-throughput scenarios.
        // For fire-and-forget, precise per-message timestamps aren't critical since:
        // 1. Records store timestamp deltas from batch base timestamp
        // 2. Batches are sent within LingerMs (typically 0-5ms)
        public long CachedTimestampMs;
        public long CachedTimestampTicks;

        // Cached topic metadata for fire-and-forget produces.
        // Avoids MetadataManager dictionary lookups for consecutive messages to the same topic.
        // Cache validity is time-bounded (~1 second) to pick up background metadata refreshes.
        public string? CachedTopicName;
        public TopicInfo? CachedTopicInfo;
        public long CachedTopicValidUntilTicks;
        public object? TopicCacheIdentity;
        public ProducerTopicActivity? TopicActivity;

        // Reusable serialization buffers to avoid PooledBufferWriter creation per message.
        // These buffers grow as needed and are reused across messages on the same thread.
        // After serialization, data is copied to a right-sized pooled buffer for the batch.
        // This trades a small copy for eliminating buffer allocation overhead.
        public byte[]? KeySerializationBuffer;
        // Retains one key buffer per custom-partitioner recursion depth. Recursive partitioners
        // grow this stack only when reaching a new high-water depth, then reuse every buffer.
        public Stack<byte[]>? SpareKeySerializationBuffers;
        public byte[]? ValueSerializationBuffer;
        public Headers?[]? SerializationHeaderWorkspaces;
        public int SerializationHeaderWorkspaceDepth;
        public Headers? AsyncSerializationHeaders = new(2);
    }

    private sealed class SerializationHeadersPool : ObjectPool<Headers>
    {
        internal SerializationHeadersPool(int maxPoolSize) : base(maxPoolSize)
        {
            PreWarm(maxPoolSize);
        }

        protected override Headers Create()
        {
            return new(2);
        }

        protected override void Reset(Headers item)
        {
            item.ResetSerializationWorkspace();
        }
    }

    private readonly struct SerializerPreparationLease(
        SerializerPreparationAdmission key,
        SerializerPreparationAdmission value)
    {
        internal SerializerPreparationAdmission Key
        {
            get;
        } = key;
        internal SerializerPreparationAdmission Value
        {
            get;
        } = value;
    }

    private const string TransactionVersionFeature = "transaction.version";

    // Default sizes match typical key/value sizes to avoid growth in common cases
    private const int DefaultKeyBufferSize = 512;
    private const int DefaultValueBufferSize = 2048;

    public KafkaProducer(
        ProducerOptions options,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        ILoggerFactory? loggerFactory = null,
        MetadataOptions? metadataOptions = null,
        IAsyncSerializer<TKey>? asyncKeySerializer = null,
        IAsyncSerializer<TValue>? asyncValueSerializer = null)
        : this(
            options,
            keySerializer,
            valueSerializer,
            CreateCompressionCodecRegistry(options),
            CreateInfrastructure(options, loggerFactory, metadataOptions),
            loggerFactory,
            ownsInfrastructure: true,
            DekafMemoryBudget.Global,
            asyncKeySerializer: asyncKeySerializer,
            asyncValueSerializer: asyncValueSerializer)
    {
    }

    internal KafkaProducer(
        ProducerOptions options,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        ConnectionPool connectionPool,
        MetadataManager metadataManager,
        IDekafMemoryBudget memoryBudget,
        ILoggerFactory? loggerFactory = null,
        Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>? addPartitionsToTransaction = null,
        IAsyncSerializer<TKey>? asyncKeySerializer = null,
        IAsyncSerializer<TValue>? asyncValueSerializer = null,
        Func<long>? transactionTimestampProvider = null,
        Func<CancellationToken, ValueTask<bool>>? isPreviousTransactionComplete = null)
        : this(
            options,
            keySerializer,
            valueSerializer,
            CreateCompressionCodecRegistry(options),
            (connectionPool, metadataManager, new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer)),
            loggerFactory,
            ownsInfrastructure: false,
            memoryBudget,
            addPartitionsToTransaction,
            asyncKeySerializer,
            asyncValueSerializer,
            transactionTimestampProvider,
            isPreviousTransactionComplete)
    {
    }

    private static (ConnectionPool Pool, MetadataManager Metadata, ClientTelemetryMetricCollector TelemetryMetricCollector) CreateInfrastructure(
        ProducerOptions options,
        ILoggerFactory? loggerFactory,
        MetadataOptions? metadataOptions)
    {
        // Reject invalid options before the pool exists: a constructor that throws afterwards
        // hands the caller nothing to dispose.
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        ProducerOptions.ValidateRetries(options.EnableIdempotence, options.Retries);
        ProducerOptions.ValidateResponseTimeout(options.ResponseTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MetadataMaxIdleMs);
        TimeSpan metadataMaxAge = ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs));

        if (options.TransactionalId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(options.TransactionalId);
        }

        metadataOptions?.ValidateRefreshInterval();
        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            options.ReconnectBackoffMs,
            options.ReconnectBackoffMaxMs,
            options.IsReconnectBackoffMsConfigured,
            options.IsReconnectBackoffMaxMsConfigured);
        PoolSizing.SharedPoolSizes sharedPoolSizes = PoolSizing.ForSharedPools(
            brokerCount: options.BootstrapServers.Count,
            connectionsPerBroker: options.ConnectionsPerBroker,
            maxInFlightRequestsPerConnection: options.MaxInFlightRequestsPerConnection,
            batchSize: options.BatchSize,
            maxConnectionsPerBroker: options.MaxConnectionsPerBroker);
        var telemetryMetricCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        var connectionPool = new ConnectionPool(
            options.ClientId,
            new ConnectionOptions
            {
                UseTls = options.UseTls,
                TlsConfig = options.TlsConfig,
                RemoteCertificateValidationCallback = options.RemoteCertificateValidationCallback,
                ConnectionTimeout = options.ConnectionTimeout,
                ConnectionTimeoutMax = options.ConnectionTimeoutMax,
                EnableTcpKeepAlive = options.EnableTcpKeepAlive,
                TcpKeepAliveTime = options.TcpKeepAliveTime,
                TcpKeepAliveInterval = options.TcpKeepAliveInterval,
                TcpKeepAliveRetryCount = options.TcpKeepAliveRetryCount,
                RequestTimeout = TimeSpan.FromMilliseconds(options.EffectiveResponseTimeoutMs),
                ReconnectBackoff = TimeSpan.FromMilliseconds(options.ReconnectBackoffMs),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(reconnectBackoffMaxMs),
                ConnectionsMaxIdleMs = options.ConnectionsMaxIdleMs,
                SaslMechanism = options.SaslMechanism,
                SaslUsername = options.SaslUsername,
                SaslPassword = options.SaslPassword,
                SaslCredentialProvider = options.SaslCredentialProvider,
                SaslScramTokenAuth = options.SaslScramTokenAuth,
                SaslScramMaxIterations = options.SaslScramMaxIterations,
                GssapiConfig = options.GssapiConfig,
                OAuthBearerConfig = options.OAuthBearerConfig,
                OAuthBearerTokenProvider = options.OAuthBearerTokenProvider,
                AwsMskIamConfig = options.AwsMskIamConfig,
                SendBufferSize = options.SocketSendBufferBytes,
                ReceiveBufferSize = options.SocketReceiveBufferBytes,
                MaxInFlightRequestsPerConnection = options.MaxInFlightRequestsPerConnection,
                ClientDnsLookup = options.ClientDnsLookup,
                Proxy = options.Proxy,
                DnsResolver = options.DnsResolver
            },
            loggerFactory,
            options.ConnectionsPerBroker,
            ResponseBufferPool.Default,
            pipeMemoryBucketCapacity: sharedPoolSizes.PipeMemoryArraysPerBucket,
            telemetryMetricCollector: telemetryMetricCollector);

        metadataOptions ??= new MetadataOptions
        {
            MetadataRefreshInterval = metadataMaxAge,
            MetadataRecoveryStrategy = options.MetadataRecoveryStrategy,
            MetadataClusterCheckEnabled = options.MetadataClusterCheckEnabled,
            AllowAutoTopicCreation = options.AllowAutoCreateTopics,
            RetryBackoffMs = options.RetryBackoffMs,
            RetryBackoffMaxMs = options.RetryBackoffMaxMs,
            MetadataRecoveryRebootstrapTriggerMs = options.MetadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = options.ClientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = options.BootstrapResolveTimeoutMs,
            DnsResolver = options.DnsResolver,
            InitTimeoutMs = options.MaxBlockMs
        };
        metadataOptions = metadataOptions.WithProxyDnsResolution(options.Proxy is not null);
        var metadataManager = new MetadataManager(
            connectionPool,
            options.BootstrapServers,
            options: metadataOptions,
            logger: loggerFactory?.CreateLogger<MetadataManager>())
        {
            ProducerTopicIdleMs = options.MetadataMaxIdleMs
        };

        return (connectionPool, metadataManager, telemetryMetricCollector);
    }

    private KafkaProducer(
        ProducerOptions options,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        CompressionCodecRegistry compressionCodecs,
        (ConnectionPool Pool, MetadataManager Metadata, ClientTelemetryMetricCollector TelemetryMetricCollector) infrastructure,
        ILoggerFactory? loggerFactory,
        bool ownsInfrastructure,
        IDekafMemoryBudget memoryBudget,
        Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>? addPartitionsToTransaction = null,
        IAsyncSerializer<TKey>? asyncKeySerializer = null,
        IAsyncSerializer<TValue>? asyncValueSerializer = null,
        Func<long>? transactionTimestampProvider = null,
        Func<CancellationToken, ValueTask<bool>>? isPreviousTransactionComplete = null)
    {
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        ProducerOptions.ValidateRetries(options.EnableIdempotence, options.Retries);
        ProducerOptions.ValidateResponseTimeout(options.ResponseTimeoutMs);
        _options = options;
        _compressionCodecs = compressionCodecs;
        _addPartitionsToTransaction = addPartitionsToTransaction ?? AddPartitionsToTransactionAsync;
        _isPreviousTransactionComplete = isPreviousTransactionComplete ?? IsPreviousTransactionCompleteAsync;
        if (options.TransactionalId is { } transactionalId)
        {
            _completionPollRequest = new DescribeTransactionsRequest { TransactionalIds = [transactionalId] };
        }

        _transactionTimestampProvider = transactionTimestampProvider;
        // When an async serializer is configured for a component, its sync slot is forced to the
        // throwing placeholder here — by construction, not by builder convention — so a direct
        // constructor caller can never pair an async serializer with a live sync one that would
        // silently serialize on the sync path.
        _keySerializer = asyncKeySerializer is null ? keySerializer : AsyncOnlySerializerPlaceholder<TKey>.Instance;
        _valueSerializer = asyncValueSerializer is null ? valueSerializer : AsyncOnlySerializerPlaceholder<TValue>.Instance;
        _keyPreparer = _keySerializer as IAsyncSerializerPreparer<TKey>;
        _valuePreparer = _valueSerializer as IAsyncSerializerPreparer<TValue>;
        _keyPreparationAdmission = _keySerializer as IAsyncSerializerPreparationAdmission<TKey>;
        _valuePreparationAdmission = _valueSerializer as IAsyncSerializerPreparationAdmission<TValue>;
        _keyDirectBytes = GetDirectBytesSerde(_keySerializer);
        _valueDirectBytes = GetDirectBytesSerde(_valueSerializer);
        _asyncKeySerializer = asyncKeySerializer;
        _asyncValueSerializer = asyncValueSerializer;
        _hasAsyncSerializers = asyncKeySerializer is not null || asyncValueSerializer is not null;
        _producesRecordHeaders =
            _keySerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true }
            || _valueSerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true }
            || _asyncKeySerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true }
            || _asyncValueSerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true };
        _memoryBudget = memoryBudget;
        _ownsInfrastructure = ownsInfrastructure;
        _logger = loggerFactory?.CreateLogger<KafkaProducer<TKey, TValue>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<KafkaProducer<TKey, TValue>>.Instance;

        // Initialize interceptors from options
        if (options.Interceptors is { Count: > 0 })
        {
            var interceptors = new IProducerInterceptor<TKey, TValue>[options.Interceptors.Count];
            for (int i = 0; i < options.Interceptors.Count; i++)
            {
                interceptors[i] = (IProducerInterceptor<TKey, TValue>)options.Interceptors[i];
            }

            _interceptors = interceptors;
        }

        _retryPolicy = options.RetryPolicy;

        PoolSizing.ProducerPoolSizes producerPoolSizes = PoolSizing.ForProducer(
            options.BufferMemory,
            options.BatchSize,
            options.MaxInFlightRequestsPerConnection,
            options.MaxConnectionsPerBroker);

        // Scale shared pools based on bootstrap server count (minimum broker estimate).
        // This prevents pool contention when multiple brokers concurrently rent/return arrays.
        // Uses MaxConnectionsPerBroker (not ConnectionsPerBroker) so pools are pre-sized for
        // adaptive scaling peak concurrency, avoiding pool misses when connections ramp up.
        PoolSizing.SharedPoolSizes sharedPoolSizes = PoolSizing.ForSharedPools(
            brokerCount: options.BootstrapServers.Count,
            connectionsPerBroker: options.ConnectionsPerBroker,
            maxInFlightRequestsPerConnection: options.MaxInFlightRequestsPerConnection,
            batchSize: options.BatchSize,
            maxConnectionsPerBroker: options.MaxConnectionsPerBroker);
        ProducerDataPool.RatchetBucketCapacity(sharedPoolSizes.ProducerDataArraysPerBucket);
        ProducerContainerPools.RatchetHeaderBucketCapacity(sharedPoolSizes.HeaderArraysPerBucket);
        DekafPools.RatchetSerializationBucketCapacity(sharedPoolSizes.SerializationArraysPerBucket);
        ProduceResponse.RatchetPoolSize(sharedPoolSizes.ProduceResponsePoolSize);
        ProduceResponse.RatchetMaxEntryCaps(options.MaxRequestSize);

        int poolSize = options.ValueTaskSourcePoolSize > 0
            ? options.ValueTaskSourcePoolSize
            : producerPoolSizes.ValueTaskSources;
        _valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>(poolSize);
        _asyncSerializationHeadersPool = _producesRecordHeaders
            && (_hasAsyncSerializers || _keyPreparer is not null || _valuePreparer is not null)
            ? new SerializationHeadersPool(poolSize)
            : null;

        RecordBatch.RatchetMaxRetainedBufferSize(producerPoolSizes.MaxRetainedBufferSize);

        _usesCustomPartitioner = options.CustomPartitioner is not null;
        _partitioner = options.CustomPartitioner ?? options.Partitioner switch
        {
            PartitionerType.Sticky => new StickyPartitioner(
                options.BatchSize,
                options.EnableAdaptivePartitioning,
                options.PartitionerAvailabilityTimeoutMs,
                options.IgnorePartitionerKeys,
                options.EnableRackAwarePartitioning,
                options.ClientRack),
            PartitionerType.RoundRobin => new RoundRobinPartitioner(),
            PartitionerType.Random => new RandomPartitioner(),
            PartitionerType.Consistent => new ConsistentPartitioner(),
            PartitionerType.ConsistentRandom => new ConsistentRandomPartitioner(),
            PartitionerType.Murmur2 => new Murmur2Partitioner(),
            PartitionerType.Murmur2Random => new Murmur2RandomPartitioner(),
            PartitionerType.Fnv1A => new Fnv1APartitioner(),
            PartitionerType.Fnv1ARandom => new Fnv1ARandomPartitioner(),
            _ => new DefaultPartitioner(
                options.BatchSize,
                options.EnableAdaptivePartitioning,
                options.PartitionerAvailabilityTimeoutMs,
                options.IgnorePartitionerKeys,
                options.EnableRackAwarePartitioning,
                options.ClientRack)
            {
                HashEmptyKeysForTopic = options.HashEmptyKeysForTopic
            }
        };
        _uniformStickyPartitioner = _usesCustomPartitioner ? null : _partitioner as IUniformStickyPartitioner;

        _connectionPool = infrastructure.Pool;
        _metadataManager = infrastructure.Metadata;
        _telemetryMetricCollector = infrastructure.TelemetryMetricCollector;
        // Builders reject a listener on a producer that shares a KafkaClient's connections.
        if (options.ClientStateListener is { } clientStateListener)
        {
            _clientStateNotifier = _connectionPool.AttachClientStateListener(clientStateListener);
        }

        if (!ownsInfrastructure)
        {
            _telemetryMetricCollector.ConnectionCreationTotalProvider = _connectionPool.GetConnectionCreationTotal;
        }

        _telemetryMetricCollector.RegisterMetricsForSubscription(options.ApplicationMetrics);
        _telemetryMetricCollector.ResourceAttributesProvider = CaptureTelemetryResourceAttributes;

        _telemetryManager = new ClientTelemetryManager(
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ClientTelemetryManager>(),
            _telemetryMetricCollector,
            enabled: options.EnableMetricsPush);

        // Re-ratchet shared pool sizes after metadata refresh discovers the real broker count.
        // Bootstrap servers are seed nodes — the actual cluster may have more brokers.
        // The ratchet pattern ensures pools only grow, never shrink.
        int connectionsPerBroker = options.ConnectionsPerBroker;
        int maxInFlight = options.MaxInFlightRequestsPerConnection;
        int batchSize = options.BatchSize;
        int maxConns = options.MaxConnectionsPerBroker;
        ConnectionPool connectionPool = _connectionPool;
        _brokerCountDiscoveredRegistration = _metadataManager.AddBrokerCountDiscoveredCallback(brokerCount =>
        {
            PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount, connectionsPerBroker, maxInFlight, batchSize, maxConns);
            ProducerDataPool.RatchetBucketCapacity(sizes.ProducerDataArraysPerBucket);
            ProducerContainerPools.RatchetHeaderBucketCapacity(sizes.HeaderArraysPerBucket);
            DekafPools.RatchetSerializationBucketCapacity(sizes.SerializationArraysPerBucket);
            ProduceResponse.RatchetPoolSize(sizes.ProduceResponsePoolSize);
            connectionPool.RatchetPipeMemoryBucketCapacity(sizes.PipeMemoryArraysPerBucket);
        });

        Action<string, int>? batchCompletionCallback = _uniformStickyPartitioner is null
            && _partitioner is IBatchCompletionAwarePartitioner batchCompletionAware
            ? batchCompletionAware.OnBatchComplete
            : null;
        Action<string, int, int, int>? recordAppendedCallback = _uniformStickyPartitioner is not null
            ? _uniformStickyPartitioner.OnRecordAppended
            : null;
        _accumulator = new RecordAccumulator(
            options,
            _compressionCodecs,
            loggerFactory?.CreateLogger<RecordAccumulator>(),
            batchCompletionCallback,
            recordAppendedCallback,
            ResolveLeaderIdForUnackedBudget);
        try
        {
            if (_metadataManager.ProducerTopicIdleMs.HasValue)
            {
                _metadataManager.HasPendingDelivery = _accumulator.HasPendingDelivery;
            }

            if (_metadataManager.SharedTopics is { } shared)
            {
                _sharedTopics = new SharedProducerTopics(options.MetadataMaxIdleMs, _metadataManager.Metadata, _accumulator.HasPendingDelivery);
                _sharedTopicRegistration = shared.Register(_sharedTopics.GetActiveTopics);
            }

            if (options.TransactionalId is not null)
            {
                _accumulator.OnTransactionalBatchFailed = OnTransactionalBatchFailed;
                _accumulator.OnTransactionalAppendFailed = OnAwaitedProduceFailedBeforeAppend;
            }

            if (_interceptors is not null)
            {
                _accumulator.OnRecordsFailed = InvokeOnAcknowledgementForBatch;
            }

            _uniformStickyPartitioner?.SetPartitionQueueByteProvider(_accumulator.GetPartitionQueueBytes);
            _uniformStickyPartitioner?.SetRackLocalPartitionsProvider(
                _metadataManager.Metadata.GetPartitionsForRack);
            _uniformStickyPartitioner?.SetAvailablePartitionsProvider(
                _metadataManager.Metadata.GetAvailablePartitions);

            // Inflight tracker enables coordinated retry with multiple in-flight batches per partition.
            // The broker uses sequence numbers to guarantee ordering, so multiple batches can be
            // in-flight simultaneously. The tracker enables coordinated retry on
            // OutOfOrderSequenceNumber instead of blind backoff.
            // Only pre-warm for idempotent producers — non-idempotent producers skip sequence
            // assignment and inflight tracking entirely (no producer ID or sequence numbers).
            var inflightPool = new InflightEntryPool(options.EnableIdempotence
                ? producerPoolSizes.InflightEntries
                : 1); // Minimum valid size; entries never rented for non-idempotent
            if (options.EnableIdempotence)
            {
                inflightPool.PreWarm(Math.Min(options.MaxInFlightRequestsPerConnection * PoolSizing.InflightEntriesPerBatch, inflightPool.MaxPoolSize));
            }

            _inflightTracker = new PartitionInflightTracker(inflightPool);

            _senderCts = new CancellationTokenSource();
            _senderTask = Task.Factory.StartNew(
                () => SenderLoopAsync(_senderCts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            _lingerTask = Task.Factory.StartNew(
                () => LingerLoopAsync(_senderCts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            // Sender-loop cancellation is also a test seam. Keep append admission alive until
            // accumulator disposal completes its channels and owns draining any unread work.
            _appendWorkerCts = CancellationTokenSource.CreateLinkedTokenSource(_accumulator.DisposalToken);
            _accumulator.StartAppendWorkers(_appendWorkerCts.Token);

            _stateSource = new ProducerStateSource(options.ClientId, _accumulator, _brokerSenders, _metadataManager);
            DekafMetrics.RegisterProducerState(_stateSource);
        }
        catch
        {
            // The caller never receives this producer, so nothing will dispose the accumulator;
            // release its process-wide arena pool registration so the failed producer's limits
            // do not outlive it.
            _sharedTopicRegistration?.Dispose();
            _accumulator.ReleaseArenaPoolRegistration();
            throw;
        }
    }

    private static CompressionCodecRegistry CreateCompressionCodecRegistry(ProducerOptions options)
    {
        // Preserve optional and custom codecs from the global registry. Applying a
        // level creates a producer-local snapshot and never mutates global defaults.
        CompressionCodecRegistry registry = CompressionCodecRegistry.Default;
        return options.CompressionLevel.HasValue
            ? registry.WithCompressionLevel(options.CompressionType, options.CompressionLevel.Value)
            : registry;
    }

    /// <summary>
    /// Asynchronously produces a message to the specified topic.
    /// </summary>
    /// <param name="message">The message to produce.</param>
    /// <param name="cancellationToken">
    /// Cancellation token that can cancel the wait at any point.
    /// <para>
    /// <b>Before message is appended:</b> Cancellation prevents the message from being sent.<br/>
    /// <b>After message is appended:</b> Cancellation stops the caller's wait, but the message
    /// WILL still be delivered to Kafka. This allows callers to implement timeouts without
    /// blocking indefinitely, while ensuring no data loss.
    /// </para>
    /// </param>
    /// <returns>
    /// A <see cref="ValueTask{RecordMetadata}"/> representing the produce operation.
    /// The result contains metadata about the produced message (topic, partition, offset).
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// Thrown if the cancellation token is cancelled (either before append or while waiting for delivery).
    /// If thrown after append, the message will still be delivered to Kafka.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// Thrown if the producer has been disposed.
    /// </exception>
    public ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default)
    {
        return ProduceAsync(
            message, ProduceContinuationMode.Async, ReadAdmissionTransactionalGeneration(), cancellationToken);
    }

    /// <summary>Continuation policy shared by every transactional produce overload.</summary>
    private ProduceContinuationMode TransactionContinuationMode
        => _options.InlineTransactionCompletions ? ProduceContinuationMode.Inline : ProduceContinuationMode.Async;

    /// <summary>
    /// The transactional append generation a new <see cref="Transaction{TKey, TValue}"/> handle is
    /// bound to. Only ending the transaction (an abort, or a commit after its first flush) advances
    /// it while the handle's transaction runs, so every produce through the handle carries this
    /// value to the append commit point and is rejected once that transaction has started ending,
    /// however the produce raced it.
    /// </summary>
    internal int TransactionHandleGeneration => _accumulator.TransactionalAppendGeneration;

    /// <summary>
    /// The token of the <see cref="Transaction{TKey, TValue}"/> handle that owns the current
    /// transaction. <see cref="BeginTransaction"/> issues a new one, and
    /// <see cref="CompletePreparedTransactionAsync"/> retires it, so a handle whose transaction
    /// ended through the producer can no longer commit, abort, prepare, or enroll offsets in a
    /// later transaction. A completion that leaves the transaction abortable gives the token back,
    /// so the handle can still abort it. Unlike <see cref="TransactionHandleGeneration"/>, it does
    /// not change when the handle itself commits or aborts, so the handle can retry a failed abort.
    /// </summary>
    internal int TransactionOwnerToken => _transactionOwnerToken;

    internal bool IsTransactionOwner(int ownerToken)
    {
        return _transactionOwnerToken == ownerToken;
    }

    internal void ThrowIfNotTransactionOwner(int ownerToken)
    {
        if (!IsTransactionOwner(ownerToken))
        {
            throw new InvalidOperationException(
                "Transaction is already completed: it ended through the producer or a newer transaction has begun.");
        }
    }

    internal ValueTask<RecordMetadata> ProduceTransactionAsync(
        ProducerMessage<TKey, TValue> message,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        return ProduceAsync(message, TransactionContinuationMode, transactionalGeneration, cancellationToken);
    }

    /// <summary>
    /// Componentwise transactional produce: routes through the message-free fast path so the
    /// serial-awaited EOS shape (1 message per request) does not pay a per-message
    /// <see cref="ProducerMessage{TKey, TValue}"/> allocation (issue #2471). Falls back to the
    /// message-based path only when interceptors or a retry policy require the object.
    /// </summary>
    internal ValueTask<RecordMetadata> ProduceTransactionAsync(
        string topic,
        TKey? key,
        TValue value,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        return ProduceAsync(
            topic,
            key,
            value,
            headers: null,
            partition: null,
            timestamp: null,
            TransactionContinuationMode,
            transactionalGeneration,
            cancellationToken);
    }

    private ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        ThrowIfInvalidTopic(message.Topic, transactionalGeneration);

        // The retry wrapper's continuation runs retry-policy code (classification, delay
        // computation); ProduceAllAsync's bounded-harvest inline request must not run it on the
        // broker ack thread. The InlineTransactionCompletions opt-in keeps its documented
        // inline behavior.
        if (_retryPolicy is not null)
        {
            if (continuationMode == ProduceContinuationMode.InlineWhenDirect)
            {
                continuationMode = ProduceContinuationMode.Async;
            }

            return ProduceAsyncWithRetry(message, continuationMode, transactionalGeneration, cancellationToken);
        }

        return ProduceAsyncCore(message, continuationMode, transactionalGeneration, cancellationToken);
    }

    /// <param name="transactionalGeneration">
    /// The generation the produce was admitted in, read by the caller before this method's state
    /// check. The retry wrapper passes the one it read for the first attempt, so a retry that runs
    /// after an abort is rejected at the append commit point instead of joining the next
    /// transaction.
    /// </param>
    private ValueTask<RecordMetadata> ProduceAsyncCore(
        ProducerMessage<TKey, TValue> message,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        ThrowIfProduceCannotStart(transactionalGeneration);

        // Check cancellation upfront before any work
        cancellationToken.ThrowIfCancellationRequested();

        // Apply OnSend interceptors before serialization
        message = ApplyOnSendInterceptors(message);

        if (message.Partition is < 0)
        {
            return NegativePartitionResult(message.Partition.Value);
        }

        Activity? activity = StartPublishActivity(message, out Headers? headers);

        // Async serializers (per-message I/O, issue #2309) cannot run on the synchronous fast
        // path — divert to the dedicated async-serialization path before any sync serialize.
        if (_hasAsyncSerializers)
        {
            return ProduceWithAsyncSerializationAsync(
                message, headers, activity, continuationMode, transactionalGeneration, cancellationToken);
        }

        // If a serializer needs async setup (e.g. a one-time Schema Registry fetch), do it here on the
        // async path so the synchronous serialize never blocks on it. After the first message for a
        // subject this completes synchronously and falls straight through to the fast path below.
        if (_keyPreparer is not null || _valuePreparer is not null)
        {
            ValueTask<SerializerPreparationLease> prepare;
            try
            {
                prepare = PrepareSerializersAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    headers,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                // A preparer that throws synchronously must still stop and tag the started span,
                // matching the invariant AwaitWithActivity enforces on every other completion path.
                OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
                RecordActivityFault(activity, headers, ex);
                throw;
            }

            if (!prepare.IsCompletedSuccessfully)
            {
                return AwaitPrepareThenProduce(
                    prepare,
                    message,
                    headers,
                    activity,
                    continuationMode,
                    transactionalGeneration,
                    cancellationToken);
            }

            return ProduceAfterPrepare(
                message,
                headers,
                activity,
                continuationMode,
                prepare.Result,
                transactionalGeneration,
                cancellationToken);
        }

        return ProduceAfterPrepare(
            message,
            headers,
            activity,
            continuationMode,
            default,
            transactionalGeneration,
            cancellationToken);
    }

    // Stops and error-tags a started span when async serializer preparation fails before the
    // message is appended. ProduceAfterPrepare owns the activity on all post-preparation paths,
    // so this only runs when preparation itself throws or faults. No-op when tracing is disabled.
    private static void RecordActivityFault(Activity? activity, Headers? headers, Exception ex)
    {
        headers?.RemoveDeferredTraceContext(activity);
        if (activity is null)
        {
            return;
        }

        Diagnostics.DekafDiagnostics.RecordException(activity, ex);
        activity.Dispose();
    }

    private ValueTask<RecordMetadata> ProduceAfterPrepare(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        in SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        // AwaitWithActivity/AwaitWithMetrics interpose an async state machine whose continuation
        // (metric emission, activity export/dispose) runs on the completing thread; ProduceAllAsync's
        // inline request is only safe for the bare and cancellation awaits, whose continuations are
        // bounded. Hoisted so the mode and the wrapper choice below can never disagree if a metrics
        // listener starts mid-call.
        bool metricsEnabled = OperationScopedMetricsEnabled();
        if (continuationMode == ProduceContinuationMode.InlineWhenDirect && (activity is not null || metricsEnabled))
        {
            continuationMode = ProduceContinuationMode.Async;
        }

        bool runContinuationsAsynchronously = continuationMode == ProduceContinuationMode.Async;

        // Fast path: Try synchronous produce if metadata is initialized and cached.
        // This bypasses channel overhead for 99%+ of calls after warmup.
        if (TryProduceSyncForAsync(
                message,
                headers,
                runContinuationsAsynchronously,
                preparationLease,
                transactionalGeneration,
                cancellationToken,
                out PooledValueTaskSource<RecordMetadata>? completion))
        {
            // POST-QUEUE: Message appended to a batch (committed to being sent, cancellation
            // only stops the wait) or handed to the slow-path append worker under
            // backpressure (pre-append timeout/cancellation still surfaces via the completion).
            if (activity is not null)
            {
                return AwaitWithActivity(completion!, activity, message.Topic, cancellationToken);
            }

            if (metricsEnabled)
            {
                return AwaitWithMetrics(completion!, message.Topic, cancellationToken);
            }

            if (cancellationToken.CanBeCanceled)
            {
                return AwaitWithCancellation(completion!, cancellationToken);
            }

            return completion!.Task;
        }

        // Slow path: Fall back to channel-based async processing.
        // This handles first-time metadata initialization or cache misses.
        return ProduceAsyncSlow(
            message,
            headers,
            activity,
            continuationMode,
            preparationLease,
            transactionalGeneration,
            cancellationToken);
    }

    private async ValueTask<RecordMetadata> AwaitPrepareThenProduce(
        ValueTask<SerializerPreparationLease> prepare,
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        SerializerPreparationLease preparationLease;
        try
        {
            preparationLease = await prepare.ConfigureAwait(false);
            ThrowIfTransactionAbortedSince(transactionalGeneration);
            // The synchronous fast path that follows relies on the entry point's disposal check,
            // and the producer may have been disposed while preparation was pending.
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (Exception ex)
        {
            // Preparation faulted (e.g. Schema Registry unreachable or cancelled mid-fetch) before the
            // message was appended. Stop and error-tag the span here; ProduceAfterPrepare never runs.
            OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
            RecordActivityFault(activity, headers, ex);
            throw;
        }

        return await ProduceAfterPrepare(
            message,
            headers,
            activity,
            continuationMode,
            preparationLease,
            transactionalGeneration,
            cancellationToken).ConfigureAwait(false);
    }

    // Ensures any serializer that implements IAsyncSerializerPreparer<T> has fetched its schema (or
    // other async prerequisite) for this topic before the synchronous serialize runs. Returns a
    // synchronously-completed ValueTask in the steady state (already prepared), keeping the fast path sync.
    private ValueTask<SerializerPreparationLease> PrepareSerializersAsync(
        string topic,
        TKey? key,
        TValue? value,
        Headers? headers,
        CancellationToken cancellationToken)
    {
        var keyPrepare = default(ValueTask<SerializerPreparationAdmission>);
        if (_keyPreparer is not null && key is not null)
        {
            var context = new SerializationContext
            {
                Topic = topic,
                Component = SerializationComponent.Key,
                Headers = headers
            };
            keyPrepare = _keyPreparationAdmission is { } admission
                ? admission.PrepareForSerializationAsync(key, context, cancellationToken)
                : AwaitPreparationAsync(_keyPreparer.PrepareAsync(key, context, cancellationToken));
        }

        var valuePrepare = default(ValueTask<SerializerPreparationAdmission>);
        if (_valuePreparer is not null && value is not null)
        {
            var context = new SerializationContext
            {
                Topic = topic,
                Component = SerializationComponent.Value,
                Headers = headers
            };
            try
            {
                valuePrepare = _valuePreparationAdmission is { } admission
                    ? admission.PrepareForSerializationAsync(value, context, cancellationToken)
                    : AwaitPreparationAsync(_valuePreparer.PrepareAsync(value, context, cancellationToken));
            }
            catch (Exception ex) when (!keyPrepare.IsCompletedSuccessfully)
            {
                // Key preparation is already in flight (or faulted). Rethrowing here would abandon it
                // and leave its failure unobserved, so carry the value fault into AwaitBothAsync.
                valuePrepare = new ValueTask<SerializerPreparationAdmission>(
                    Task.FromException<SerializerPreparationAdmission>(ex));
            }
        }

        if (keyPrepare.IsCompletedSuccessfully && valuePrepare.IsCompletedSuccessfully)
        {
            return new ValueTask<SerializerPreparationLease>(
                new SerializerPreparationLease(keyPrepare.Result, valuePrepare.Result));
        }

        return AwaitBothAsync(keyPrepare, valuePrepare);

        static ValueTask<SerializerPreparationAdmission> AwaitPreparationAsync(ValueTask preparation)
        {
            if (preparation.IsCompletedSuccessfully)
            {
                // A custom preparer may return a pooled IValueTaskSource that is released in
                // GetResult, so consume it exactly once. The status check proves completion.
                preparation.GetAwaiter().GetResult();
                return default;
            }

            return AwaitAsync(preparation);

            static async ValueTask<SerializerPreparationAdmission> AwaitAsync(ValueTask pending)
            {
                await pending.ConfigureAwait(false);
                return default;
            }
        }

        static async ValueTask<SerializerPreparationLease> AwaitBothAsync(
            ValueTask<SerializerPreparationAdmission> keyPrepare,
            ValueTask<SerializerPreparationAdmission> valuePrepare)
        {
            // Await both even when one faults first, so a later fault on the other side is always
            // observed rather than left as an unobserved task exception. This is the cold path
            // (first message per subject); the steady state returns synchronously above.
            Task<SerializerPreparationAdmission> keyTask = keyPrepare.AsTask();
            Task<SerializerPreparationAdmission> valueTask = valuePrepare.AsTask();
            await Task.WhenAll(keyTask, valueTask).ConfigureAwait(false);
            return new SerializerPreparationLease(keyTask.Result, valueTask.Result);
        }
    }

    private ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken,
        bool preserveTraceHeaders = false)
    {
        ThrowIfInvalidTopic(topic, transactionalGeneration);

        if (_retryPolicy is not null || _interceptors is not null)
        {
            return ProduceAsync(new ProducerMessage<TKey, TValue>
            {
                Topic = topic,
                Key = key,
                Value = value,
                Headers = headers,
                Partition = partition,
                Timestamp = timestamp,
                PreserveTraceHeaders = preserveTraceHeaders
            }, continuationMode, transactionalGeneration, cancellationToken);
        }

        ThrowIfProduceCannotStart(transactionalGeneration);

        // Check cancellation upfront before any work
        cancellationToken.ThrowIfCancellationRequested();

        if (partition is < 0)
        {
            return NegativePartitionResult(partition.Value);
        }

        Activity? activity = Diagnostics.DekafDiagnostics.Source.HasListeners() && !_options.SkipProduceActivityListenerCheckForTesting
            ? StartPublishActivityForFields(topic, key, value, preserveTraceHeaders, ref headers)
            : null;

        if (_hasAsyncSerializers)
        {
            return ProduceWithAsyncSerializationAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = topic,
                    Key = key,
                    Value = value,
                    Headers = headers,
                    Partition = partition,
                    Timestamp = timestamp
                },
                headers,
                activity,
                continuationMode,
                transactionalGeneration,
                cancellationToken);
        }

        // See ProduceAsyncCore(ProducerMessage): resolve any async serializer prerequisite before the
        // synchronous serialize so it never blocks. Steady state completes synchronously and falls through.
        if (_keyPreparer is not null || _valuePreparer is not null)
        {
            ValueTask<SerializerPreparationLease> prepare;
            try
            {
                prepare = PrepareSerializersAsync(topic, key, value, headers, cancellationToken);
            }
            catch (Exception ex)
            {
                OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
                RecordActivityFault(activity, headers, ex);
                throw;
            }

            if (!prepare.IsCompletedSuccessfully)
            {
                return AwaitPrepareThenProduce(
                    prepare,
                    topic,
                    key,
                    value,
                    headers,
                    partition,
                    timestamp,
                    activity,
                    continuationMode,
                    transactionalGeneration,
                    cancellationToken);
            }

            return ProduceAfterPrepare(
                topic,
                key,
                value,
                headers,
                partition,
                timestamp,
                activity,
                continuationMode,
                prepare.Result,
                transactionalGeneration,
                cancellationToken);
        }

        return ProduceAfterPrepare(
            topic,
            key,
            value,
            headers,
            partition,
            timestamp,
            activity,
            continuationMode,
            default,
            transactionalGeneration,
            cancellationToken);
    }

    private ValueTask<RecordMetadata> ProduceAfterPrepare(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        in SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        // See the message-based ProduceAfterPrepare: the metrics wrapper's continuation must not
        // run inline on the broker ack thread, and the hoisted check keeps mode and wrapper in sync.
        bool metricsEnabled = OperationScopedMetricsEnabled();
        if (continuationMode == ProduceContinuationMode.InlineWhenDirect && (activity is not null || metricsEnabled))
        {
            continuationMode = ProduceContinuationMode.Async;
        }

        bool runContinuationsAsynchronously = continuationMode == ProduceContinuationMode.Async;

        if (TryProduceSyncForAsync(
            topic,
            key,
            value,
            headers,
            partition,
            timestamp,
            runContinuationsAsynchronously,
            preparationLease,
            transactionalGeneration,
            cancellationToken,
            out PooledValueTaskSource<RecordMetadata>? completion))
        {
            // POST-QUEUE: Message appended to a batch (committed to being sent, cancellation
            // only stops the wait) or handed to the slow-path append worker under
            // backpressure (pre-append timeout/cancellation still surfaces via the completion).
            return AwaitProduceCompletionAsync(completion!, activity, metricsEnabled, topic, cancellationToken);
        }

        // Cold path: metadata miss only — allocate the full message for the async metadata fetch.
        return ProduceAsyncSlow(
            new ProducerMessage<TKey, TValue>
            {
                Topic = topic,
                Key = key,
                Value = value,
                Headers = headers,
                Partition = partition,
                Timestamp = timestamp
            },
            headers,
            activity,
            continuationMode,
            preparationLease,
            transactionalGeneration,
            cancellationToken);
    }

    private async ValueTask<RecordMetadata> AwaitPrepareThenProduce(
        ValueTask<SerializerPreparationLease> prepare,
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        SerializerPreparationLease preparationLease;
        try
        {
            preparationLease = await prepare.ConfigureAwait(false);
            ThrowIfTransactionAbortedSince(transactionalGeneration);
            // The synchronous fast path that follows relies on the entry point's disposal check,
            // and the producer may have been disposed while preparation was pending.
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (Exception ex)
        {
            OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
            RecordActivityFault(activity, headers, ex);
            throw;
        }

        return await ProduceAfterPrepare(
            topic,
            key,
            value,
            headers,
            partition,
            timestamp,
            activity,
            continuationMode,
            preparationLease,
            transactionalGeneration,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Test hook: runs before each retry attempt, after the retry's own generation check.</summary>
    internal Action? BeforeProduceRetryAttemptForTest;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask<RecordMetadata> ProduceAsyncWithRetry(
        ProducerMessage<TKey, TValue> message,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        // transactionalGeneration was read once, before ProduceAsyncCore's state check admits the
        // first attempt (or bound to the transaction handle), and is passed to every attempt: a
        // retry after an abort started would otherwise be admitted again in the next
        // transaction's state and read that transaction's generation.
        //
        // An attempt can also fail after its record was appended. Reporting that failure below
        // changes nothing: its batch reported it before the record completed, so the transaction is
        // already abortable or fatal, or it has ended and the generation is stale (an abort advances
        // the generation before it replaces the producer identity).
        int attempt = 0;
        while (true)
        {
            try
            {
                if (attempt > 0)
                {
                    ThrowIfTransactionAbortedSince(transactionalGeneration);
                    BeforeProduceRetryAttemptForTest?.Invoke();
                }

                return await ProduceAsyncCore(
                    message,
                    continuationMode,
                    transactionalGeneration,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (KafkaException ex) when (ex.IsRetriable)
            {
                attempt++;
                TimeSpan? delay = _retryPolicy!.GetNextDelay(attempt, ex);
                if (delay is null)
                {
                    OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                    throw;
                }

                await Task.Delay(delay.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                throw;
            }
        }
    }

    /// <summary>
    /// Awaits a completion source with cancellation support.
    /// If cancellation fires, completes the caller's wait as cancelled. The batch still holds the
    /// completion source, so GetResult() abandons it instead of returning it to the pool.
    /// The message delivery continues in background regardless.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask<RecordMetadata> AwaitWithCancellation(
        PooledValueTaskSource<RecordMetadata> completion,
        CancellationToken cancellationToken)
    {
        completion.RegisterCancellation(cancellationToken);
        return completion.Task;
    }

    /// <summary>
    /// Awaits a completion source with metrics and optional cancellation support.
    /// The pooling builder reuses the state machine box instead of allocating one per message.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private static async ValueTask<RecordMetadata> AwaitWithMetrics(
        PooledValueTaskSource<RecordMetadata> completion,
        string topic,
        CancellationToken cancellationToken)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        completion.RegisterCancellation(cancellationToken);

        try
        {
            RecordMetadata metadata = await completion.Task.ConfigureAwait(false);
            EmitProduceSuccessMetrics(topic, startTimestamp);
            return metadata;
        }
        catch (Exception ex)
        {
            EmitProduceErrorMetrics(topic, startTimestamp, ex);
            throw;
        }
    }

    /// <summary>
    /// Awaits a completion source with Activity lifecycle and optional cancellation support.
    /// Records OTel metrics and sets span status/tags on completion.
    /// The pooling builder reuses the state machine box instead of allocating one per message.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private static async ValueTask<RecordMetadata> AwaitWithActivity(
        PooledValueTaskSource<RecordMetadata> completion,
        Activity activity,
        string topic,
        CancellationToken cancellationToken)
    {
        // 0 when no operation-scoped metric is enabled: tracing alone takes no timestamps.
        long startTimestamp = OperationScopedMetricsEnabled() ? Stopwatch.GetTimestamp() : 0;
        completion.RegisterCancellation(cancellationToken);

        try
        {
            RecordMetadata metadata = await completion.Task.ConfigureAwait(false);

            // Success: record metrics and set activity tags. Span status stays unset —
            // OTel says instrumentation should not set Ok on successful spans.
            // No body-size tag: RecordMetadata carries no per-record sizes.
            // Propagation-only spans export no tags, so skip the offset box.
            if (activity.IsAllDataRequested)
            {
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingDestinationPartitionId, Diagnostics.DekafDiagnostics.PartitionIdTagValue(metadata.Partition));
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaOffset, metadata.Offset);
            }

            if (startTimestamp != 0)
            {
                EmitProduceSuccessMetrics(topic, startTimestamp);
            }

            return metadata;
        }
        catch (Exception ex)
        {
            Diagnostics.DekafDiagnostics.RecordException(activity, ex);
            if (startTimestamp != 0)
            {
                EmitProduceErrorMetrics(topic, startTimestamp, ex);
            }

            throw;
        }
        finally
        {
            activity.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OperationScopedMetricsEnabled()
    {
        return Diagnostics.DekafMetrics.OperationDuration.Enabled
           || Diagnostics.DekafMetrics.ProduceErrors.Enabled;
    }

    private static void EmitProduceSuccessMetrics(string topic, long startTimestamp)
    {
        // Sent counters are per-batch (DekafMetrics.RecordBatchDelivered); only the
        // operation-scoped duration belongs here. The three-tag overload keeps the tags in
        // an inline struct, with no TagList copy and no per-topic cache.
        if (!Diagnostics.DekafMetrics.OperationDuration.Enabled)
        {
            return;
        }

        Diagnostics.DekafMetrics.OperationDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
            Diagnostics.DekafDiagnostics.MessagingSystemTag,
            Diagnostics.DekafDiagnostics.SendOperationTag,
            Diagnostics.DekafDiagnostics.DestinationTag(topic));
    }

    /// <summary>
    /// Error path only. Failed operations record duration with error.type per the
    /// messaging semconv; the TagList is a stack struct, so no heap allocation.
    /// </summary>
    private static void EmitProduceErrorMetrics(string topic, long startTimestamp, Exception ex)
    {
        TagList tagList = Diagnostics.DekafDiagnostics.ClientMetricTags(
            Diagnostics.DekafDiagnostics.OperationNameSend, topic);
        tagList.Add(Diagnostics.DekafDiagnostics.ErrorType, ex.GetType().FullName);
        Diagnostics.DekafMetrics.ProduceErrors.Add(1, tagList);
        Diagnostics.DekafMetrics.OperationDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds, tagList);
    }

    /// <summary>
    /// Attempts synchronous produce for awaited ProduceAsync when metadata is cached.
    /// Returns true if successful with the completion source to await.
    /// Throws exceptions for awaited callers (unlike fire-and-forget which captures them).
    /// Uses thread-local metadata cache for maximum performance on hot path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryProduceSyncForAsync(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        bool runContinuationsAsynchronously,
        int transactionalGeneration,
        CancellationToken cancellationToken,
        out PooledValueTaskSource<RecordMetadata>? completion)
    {
        return TryProduceSyncForAsync(
            message,
            headers,
            runContinuationsAsynchronously,
            default,
            transactionalGeneration,
            cancellationToken,
            out completion);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryProduceSyncForAsync(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        bool runContinuationsAsynchronously,
        in SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken,
        out PooledValueTaskSource<RecordMetadata>? completion)
    {
        return TryProduceSyncForAsync(
            message.Topic,
            message.Key,
            message.Value,
            headers,
            message.Partition,
            message.Timestamp,
            runContinuationsAsynchronously,
            preparationLease,
            transactionalGeneration,
            cancellationToken,
            out completion);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryProduceSyncForAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        bool runContinuationsAsynchronously,
        in SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken,
        out PooledValueTaskSource<RecordMetadata>? completion)
    {
        completion = null;

        // A published snapshot can precede the appends of callers that waited for it.
        // Join those callers even if the topic is already visible in the cache.
        if (_hasMetadataAdmissions && _metadataAdmissions.ContainsKey(topic))
        {
            return false;
        }

        // FAST PATH: Check thread-local cached topic metadata first.
        // Avoids MetadataManager dictionary lookup for consecutive messages to the same topic.
        // One thread-cache read and one clock read serve the topic cache and the record timestamp.
        ProducerThreadCache cache = GetOrCreateCache();
        long nowMs = MonotonicClock.GetMilliseconds();
        TopicInfo? topicInfo;
        if (!TryGetCachedTopicInfo(topic, cache, nowMs, out topicInfo))
        {
            // Cache miss - try MetadataManager. A thread-local hit implies a completed refresh,
            // so only a miss needs to wait out the initial one.
            if (_metadataManager.Metadata.LastRefreshed == default
                || !_metadataManager.TryGetCachedTopicMetadata(topic, out topicInfo)
                || topicInfo is null)
            {
                return false; // Cache miss, need async refresh
            }

            // Update thread-local cache for next call
            UpdateCachedTopicInfo(topic, topicInfo, cache, nowMs);
        }

        if (topicInfo!.PartitionCount == 0)
        {
            return false; // Invalid topic state, let async path handle error
        }

        // All checks passed - we can proceed synchronously
        completion = RentCompletion(runContinuationsAsynchronously);
        try
        {
            TryProduceSyncCore(
                topic,
                key,
                value,
                headers,
                partition,
                timestamp,
                topicInfo,
                completion,
                preparationLease,
                transactionalGeneration,
                cache,
                nowMs,
                cancellationToken);
        }
        catch (Exception ex)
        {
            headers?.RemoveDeferredTraceContext();
            // If TryProduceSyncCore throws before setting result/exception on completion,
            // the rented completion would be leaked (never awaited = never returned to pool).
            // Set the exception on the completion so the caller can await it and it gets
            // properly returned to the pool.
            // Note: TryProduceSyncCore may have already called TrySetException, so use Try variant.
            // Don't re-throw here - let the caller await the ValueTask and get the exception.
            completion.TrySetException(ex);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask<RecordMetadata> ProduceAsyncSlow(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        // See ProduceAfterPrepare: instrumented awaits interpose a state machine that must not
        // run inline on the broker ack thread. Callers may have gated already, but the slow path
        // re-checks because a metrics listener can start between their check and this one.
        bool metricsEnabled = OperationScopedMetricsEnabled();
        if (continuationMode == ProduceContinuationMode.InlineWhenDirect && (activity is not null || metricsEnabled))
        {
            continuationMode = ProduceContinuationMode.Async;
        }

        bool runContinuationsAsynchronously = continuationMode == ProduceContinuationMode.Async;

        // Retry fast path - metadata should already be initialized via InitializeAsync()
        if (TryProduceSyncForAsync(
                message,
                headers,
                runContinuationsAsynchronously,
                preparationLease,
                transactionalGeneration,
                cancellationToken,
                out PooledValueTaskSource<RecordMetadata>? fastCompletion))
        {
            return await AwaitProduceCompletionAsync(
                fastCompletion!, activity, metricsEnabled, message.Topic, cancellationToken).ConfigureAwait(false);
        }

        // Topic cache miss — fetch topic metadata inline and produce
        PooledValueTaskSource<RecordMetadata> completion = RentCompletion(runContinuationsAsynchronously);
        LinkedListNode<TaskCompletionSource> admission = RegisterMetadataAdmission(message.Topic);
        try
        {
            TopicInfo topicInfo = await GetTopicForProduceAsync(
                message.Topic, cancellationToken, admission.Value.Task).ConfigureAwait(false);
            UpdateCachedTopicInfo(message.Topic, topicInfo);
            TryProduceSyncCore(
                message.Topic, message.Key, message.Value, headers, message.Partition, message.Timestamp,
                topicInfo, completion, preparationLease, transactionalGeneration,
                GetOrCreateCache(), MonotonicClock.GetMilliseconds(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            headers?.RemoveDeferredTraceContext(activity);
            completion.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
            headers?.RemoveDeferredTraceContext(activity);
            completion.TrySetException(ex);
        }
        finally
        {
            ReleaseMetadataAdmission(message.Topic, admission);
        }

        return await AwaitProduceCompletionAsync(
            completion, activity, metricsEnabled, message.Topic, cancellationToken).ConfigureAwait(false);
    }

    private LinkedListNode<TaskCompletionSource> RegisterMetadataAdmission(string topic)
    {
        lock (_metadataAdmissionLock)
        {
            LinkedList<TaskCompletionSource> queue = _metadataAdmissions.GetOrAdd(topic, static _ => new());
            LinkedListNode<TaskCompletionSource> entry = queue.AddLast(
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (entry.Previous is null)
            {
                entry.Value.SetResult();
            }

            _hasMetadataAdmissions = true;
            return entry;
        }
    }

    private void ReleaseMetadataAdmission(string topic, LinkedListNode<TaskCompletionSource> entry)
    {
        lock (_metadataAdmissionLock)
        {
            LinkedList<TaskCompletionSource> queue = entry.List!;
            bool first = entry.Previous is null;
            queue.Remove(entry);
            if (queue.First is null)
            {
                _metadataAdmissions.TryRemove(topic, out _);
                _hasMetadataAdmissions = !_metadataAdmissions.IsEmpty;
            }
            else if (first)
            {
                queue.First.Value.SetResult();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PooledValueTaskSource<RecordMetadata> RentCompletion(bool runContinuationsAsynchronously)
    {
        PooledValueTaskSource<RecordMetadata> completion = _valueTaskSourcePool.Rent();
        if (!runContinuationsAsynchronously)
        {
            completion.SetRunContinuationsAsynchronously(false);
        }

        return completion;
    }

    /// <inheritdoc />
    public ValueTask FireAsync(ProducerMessage<TKey, TValue> message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();
        // Read before the state check and serialization: the append commit point rejects the
        // record if a transaction abort or commit starts while serializers or interceptors run
        // (non-transactional: a constant).
        int transactionalGeneration = CaptureTransactionalAppendGeneration();
        ThrowIfTransactionCannotProduce(transactionalGeneration);
        ThrowIfInvalidTopic(message.Topic);
        return FireMessageAsync(message, transactionalGeneration);
    }

    /// <summary>
    /// FireAsync for a message with the generation its public entry point read at admission;
    /// the componentwise overload's interceptor fallback forwards its own instead of reading again.
    /// </summary>
    private ValueTask FireMessageAsync(ProducerMessage<TKey, TValue> message, int transactionalGeneration)
    {
        // Apply OnSend interceptors before serialization
        message = ApplyOnSendInterceptors(message);

        if (message.Partition is < 0)
        {
            ArgumentOutOfRangeException negativePartition = NegativePartitionException(message.Partition.Value);
            LogFireAndForgetProduceFailed(negativePartition, message.Topic);
            return default;
        }

        Activity? activity = StartPublishActivity(message, out Headers? headers);

        var preparationLease = default(SerializerPreparationLease);
        if (_keyPreparer is not null || _valuePreparer is not null)
        {
            ValueTask<SerializerPreparationLease> preparation;
            try
            {
                preparation = PrepareSerializersAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    headers,
                    CancellationToken.None);
            }
            catch (KafkaTimeoutException ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                headers?.RemoveDeferredTraceContext(activity);
                activity?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                LogFireAndForgetProduceFailed(ex, message.Topic);
                headers?.RemoveDeferredTraceContext(activity);
                activity?.Dispose();
                return default;
            }

            if (_hasAsyncSerializers || !preparation.IsCompletedSuccessfully)
            {
                return FireWithAsyncSerializationAsync(
                    message,
                    headers,
                    activity,
                    message.Timestamp?.ToUnixTimeMilliseconds(),
                    deliveryHandler: null,
                    preparation,
                    transactionalGeneration);
            }

            preparationLease = preparation.Result;
        }
        else if (_hasAsyncSerializers)
        {
            return FireWithAsyncSerializationAsync(
                message,
                headers,
                activity,
                message.Timestamp?.ToUnixTimeMilliseconds(),
                deliveryHandler: null,
                default,
                transactionalGeneration);
        }

        // Fast path: try thread-local cached topic metadata first
        // One thread-cache read and one clock read serve the topic cache and the record timestamp.
        ProducerThreadCache cache = GetOrCreateCache();
        long nowMs = MonotonicClock.GetMilliseconds();
        bool inThreadLocalCache = TryGetCachedTopicInfo(message.Topic, cache, nowMs, out TopicInfo? topicInfo);
        if (inThreadLocalCache ||
            (_metadataManager.TryGetCachedTopicMetadata(message.Topic, out topicInfo) && topicInfo is not null && topicInfo.PartitionCount > 0))
        {
            if (!inThreadLocalCache)
            {
                UpdateCachedTopicInfo(message.Topic, topicInfo!, cache, nowMs);
            }

            try
            {
                ValueTask<bool> appendResult = _keyPreparer is null && _valuePreparer is null
                    ? SerializeAndAppendFromSpansAsync(
                        message.Topic,
                        message.Key,
                        message.Value,
                        headers,
                        message.Partition,
                        message.Timestamp?.ToUnixTimeMilliseconds(),
                        topicInfo!,
                        null,
                        transactionalGeneration,
                        cache,
                        nowMs)
                    : SerializePreparedAndAppendFromSpansAsync(
                        message.Topic,
                        message.Key,
                        message.Value,
                        headers,
                        message.Partition,
                        message.Timestamp?.ToUnixTimeMilliseconds(),
                        topicInfo!,
                        null,
                        transactionalGeneration,
                        cache,
                        nowMs,
                        in preparationLease);

                if (appendResult.IsCompleted)
                {
                    // Hot path complete — fully synchronous, zero allocation
                    if (!appendResult.Result)
                    {
                        throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
                    }

                    activity?.Dispose();
                    return default;
                }

                // Buffer was full — appendResult is a real async ValueTask
                return FinishProduceAsync(appendResult, activity, message.Topic, transactionalGeneration);
            }
            catch (KafkaTimeoutException ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                // BufferMemory backpressure timeout must propagate
                if (activity is not null)
                {
                    Diagnostics.DekafDiagnostics.RecordException(activity, ex);
                }

                headers?.RemoveDeferredTraceContext(activity);
                activity?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                // Fire-and-forget: swallow exception but log
                LogFireAndForgetProduceFailed(ex, message.Topic);
                headers?.RemoveDeferredTraceContext(activity);
                activity?.Dispose();
                return default;
            }
        }

        // Metadata miss — full async path
        return FireAsyncSlow(message, headers, activity, preparationLease, transactionalGeneration);
    }

    /// <inheritdoc />
    public ValueTask FireAsync(string topic, TKey? key, TValue value)
    {
        return FireFieldsAsync(topic, key, value, headers: null, partition: null, timestamp: null);
    }

    ValueTask IProducerFastPath<TKey, TValue>.FireAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        Action<RecordMetadata, Exception?>? deliveryHandler)
    {
        return deliveryHandler is null
            ? FireFieldsAsync(topic, key, value, headers, partition, timestamp)
            : FireFieldsAsync(topic, key, value, headers, partition, timestamp, deliveryHandler);
    }

    /// <summary>
    /// Fire-and-forget without a delivery handler for a record given as fields: allocates a
    /// <see cref="ProducerMessage{TKey, TValue}"/> only for interceptors, async serialization
    /// or a metadata miss.
    /// </summary>
    private ValueTask FireFieldsAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();
        // Read before the state check and serialization: the append commit point rejects the
        // record if a transaction abort or commit starts while serializers or interceptors run
        // (non-transactional: a constant).
        int transactionalGeneration = CaptureTransactionalAppendGeneration();
        ThrowIfTransactionCannotProduce(transactionalGeneration);
        ThrowIfInvalidTopic(topic);

        // When interceptors are configured, fall back to ProducerMessage overload
        // so interceptors can inspect/modify the message before serialization.
        if (_interceptors is not null)
        {
            return FireMessageAsync(
                new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition, Timestamp = timestamp },
                transactionalGeneration);
        }

        if (partition is < 0)
        {
            ArgumentOutOfRangeException negativePartition = NegativePartitionException(partition.Value);
            LogFireAndForgetProduceFailed(negativePartition, topic);
            return default;
        }

        var preparationLease = default(SerializerPreparationLease);
        if (_keyPreparer is not null || _valuePreparer is not null)
        {
            ValueTask<SerializerPreparationLease> preparation;
            try
            {
                preparation = PrepareSerializersAsync(
                    topic,
                    key,
                    value,
                    headers,
                    CancellationToken.None);
            }
            catch (KafkaTimeoutException ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                throw;
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                LogFireAndForgetProduceFailed(ex, topic);
                return default;
            }

            if (_hasAsyncSerializers || !preparation.IsCompletedSuccessfully)
            {
                return FireWithAsyncSerializationAsync(
                    new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition, Timestamp = timestamp },
                    headers,
                    activity: null,
                    timestamp?.ToUnixTimeMilliseconds(),
                    deliveryHandler: null,
                    preparation,
                    transactionalGeneration);
            }

            preparationLease = preparation.Result;
        }
        else if (_hasAsyncSerializers)
        {
            return FireWithAsyncSerializationAsync(
                new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition, Timestamp = timestamp },
                headers,
                activity: null,
                timestamp?.ToUnixTimeMilliseconds(),
                deliveryHandler: null,
                default,
                transactionalGeneration);
        }

        // Fast path: no ProducerMessage allocation, no interceptors, no activity tracing
        // One thread-cache read and one clock read serve the topic cache and the record timestamp.
        ProducerThreadCache cache = GetOrCreateCache();
        long nowMs = MonotonicClock.GetMilliseconds();
        bool inThreadLocalCache = TryGetCachedTopicInfo(topic, cache, nowMs, out TopicInfo? topicInfo);
        if (inThreadLocalCache ||
            (_metadataManager.TryGetCachedTopicMetadata(topic, out topicInfo) && topicInfo is not null && topicInfo.PartitionCount > 0))
        {
            if (!inThreadLocalCache)
            {
                UpdateCachedTopicInfo(topic, topicInfo!, cache, nowMs);
            }

            try
            {
                ValueTask<bool> appendResult = _keyPreparer is null && _valuePreparer is null
                    ? SerializeAndAppendFromSpansAsync(
                        topic,
                        key,
                        value,
                        headers,
                        partition,
                        timestamp?.ToUnixTimeMilliseconds(),
                        topicInfo!,
                        callback: null,
                        transactionalGeneration,
                        cache,
                        nowMs)
                    : SerializePreparedAndAppendFromSpansAsync(
                        topic,
                        key,
                        value,
                        headers,
                        partition,
                        timestamp?.ToUnixTimeMilliseconds(),
                        topicInfo!,
                        callback: null,
                        transactionalGeneration,
                        cache,
                        nowMs,
                        in preparationLease);

                if (appendResult.IsCompleted)
                {
                    if (!appendResult.Result)
                    {
                        throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
                    }

                    return default;
                }

                return FinishProduceAsync(appendResult, activity: null, topic, transactionalGeneration);
            }
            catch (KafkaTimeoutException ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                throw;
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                LogFireAndForgetProduceFailed(ex, topic);
                return default;
            }
        }

        // Metadata miss — allocate ProducerMessage only on cold path
        return FireAsyncSlow(
            new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition, Timestamp = timestamp },
            headers,
            activity: null,
            preparationLease,
            transactionalGeneration);
    }

    /// <summary>
    /// Tries to get cached topic info from thread-local cache.
    /// Returns true if valid cached metadata exists, false if cache miss or expired.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCachedTopicInfo(string topic, out TopicInfo? topicInfo)
    {
        return TryGetCachedTopicInfo(topic, GetOrCreateCache(), out topicInfo);
    }

    /// <summary>
    /// <see cref="TryGetCachedTopicInfo(string, ProducerThreadCache, long, out TopicInfo?)"/> for
    /// callers that resumed after an await, so the producer may have been disposed since its
    /// public entry point checked.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCachedTopicInfo(
        string topic,
        ProducerThreadCache cache,
        out TopicInfo? topicInfo)
    {
        // Early exit if disposed - prevents using stale cache from disposed producer
        if (Volatile.Read(ref _disposed) != 0)
        {
            topicInfo = null;
            return false;
        }

        return TryGetCachedTopicInfo(topic, cache, MonotonicClock.GetMilliseconds(), out topicInfo);
    }

    /// <summary>
    /// Thread-local topic lookup for the synchronous produce paths, whose public entry point has
    /// already rejected a disposed producer; the accumulator rejects appends after disposal.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCachedTopicInfo(
        string topic,
        ProducerThreadCache cache,
        long currentTicks,
        out TopicInfo? topicInfo)
    {
        topicInfo = null;

        // Check if cache is for this metadata manager, topic, and still valid
        // Use signed comparison to handle TickCount64 wraparound (every ~292 million years)
        if (cache.TopicCacheIdentity == _topicCacheIdentity &&
            cache.CachedTopicName == topic &&
            cache.CachedTopicInfo is not null &&
            (cache.CachedTopicValidUntilTicks - currentTicks) > 0 &&
            (cache.TopicActivity is null || cache.TopicActivity.TryUse(currentTicks)))
        {
            topicInfo = cache.CachedTopicInfo;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Updates the thread-local topic metadata cache.
    /// Cache validity is ~1 second, which is acceptable since metadata is typically
    /// valid for minutes and the async path handles refresh if truly stale.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateCachedTopicInfo(string topic, TopicInfo topicInfo)
    {
        UpdateCachedTopicInfo(topic, topicInfo, GetOrCreateCache());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateCachedTopicInfo(
        string topic,
        TopicInfo topicInfo,
        ProducerThreadCache cache)
    {
        UpdateCachedTopicInfo(topic, topicInfo, cache, MonotonicClock.GetMilliseconds());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateCachedTopicInfo(
        string topic,
        TopicInfo topicInfo,
        ProducerThreadCache cache,
        long now)
    {
        cache.TopicActivity = _sharedTopics?.RecordUse(topic, now) ?? topicInfo.ProducerActivity;
        cache.TopicCacheIdentity = _topicCacheIdentity;
        cache.CachedTopicName = topic;
        cache.CachedTopicInfo = topicInfo;
        // Cache valid for ~1 second (1000 ticks) - enough for high-throughput bursts
        // while still detecting stale metadata reasonably quickly
        cache.CachedTopicValidUntilTicks = now + 1000;
    }

    /// <summary>
    /// Core synchronous produce logic for the ProduceAsync fast path (called from TryProduceSyncForAsync).
    /// Handles serialization, partitioning, and accumulator append with proper resource cleanup.
    /// Under BufferMemory or admission-window backpressure it hands the already-serialized
    /// record to the slow-path append worker with the same completion source instead of
    /// signalling the caller to restart on the allocating async path (issue #2444).
    /// </summary>
    private void TryProduceSyncCore(
        ProducerMessage<TKey, TValue> message,
        TopicInfo topicInfo,
        PooledValueTaskSource<RecordMetadata> completion,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        TryProduceSyncCore(
            message.Topic,
            message.Key,
            message.Value,
            message.Headers,
            message.Partition,
            message.Timestamp,
            topicInfo,
            completion,
            default,
            transactionalGeneration,
            GetOrCreateCache(),
            MonotonicClock.GetMilliseconds(),
            cancellationToken);
    }

    // Resolves the record's partition and the partition count the accumulator passes to the
    // partitioner after the append (0 when no sticky tracking applies), with one sticky decision.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ResolvePartition(
        string topic,
        int? explicitPartition,
        ReadOnlySpan<byte> key,
        bool keyIsNull,
        int partitionCount,
        out int batchCompletionPartitionCount)
    {
        if (explicitPartition is { } partition)
        {
            batchCompletionPartitionCount = 0;
            return partition;
        }

        IUniformStickyPartitioner? uniformStickyPartitioner = _uniformStickyPartitioner;
        if (uniformStickyPartitioner is not null)
        {
            int resolved = uniformStickyPartitioner.Partition(
                topic, key, keyIsNull, partitionCount, out bool usesStickyPartition);
            batchCompletionPartitionCount = usesStickyPartition ? partitionCount : 0;
            return resolved;
        }

        IPartitioner partitioner = _partitioner;
        batchCompletionPartitionCount = keyIsNull && partitioner is IBatchCompletionAwarePartitioner ? partitionCount : 0;
        return partitioner.Partition(topic, key, keyIsNull, partitionCount);
    }

    private void TryProduceSyncCore(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        TopicInfo topicInfo,
        PooledValueTaskSource<RecordMetadata> completion,
        in SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs,
        CancellationToken cancellationToken,
        bool recordHeadersPrepared = false)
    {
        if (_producesRecordHeaders && !recordHeadersPrepared)
        {
            Headers? serializationHeaders = PrepareSerializationHeaders(
                headers, cache, out Headers.Checkpoint headerCheckpoint, out bool usesHeaderWorkspace);
            try
            {
                TryProduceSyncCore(
                    topic, key, value, serializationHeaders, partition, timestamp, topicInfo,
                    completion, in preparationLease, transactionalGeneration, cache, nowMs, cancellationToken,
                    recordHeadersPrepared: true);
            }
            finally
            {
                RestoreSerializationHeaders(
                    serializationHeaders, in headerCheckpoint, cache, usesHeaderWorkspace);
            }

            return;
        }

        byte[]? customPartitionerKeyBuffer = null;

        try
        {
            SerializerPreparationAdmission keyPreparationAdmission = preparationLease.Key;
            SerializerPreparationAdmission valuePreparationAdmission = preparationLease.Value;
            bool keyIsNull = key is null;
            ReadOnlySpan<byte> keySpan = ReadOnlySpan<byte>.Empty;
            if (!keyIsNull)
            {
                if (partition is null && _usesCustomPartitioner)
                {
                    SerializeCustomPartitionerKey(
                        topic, key!, headers, cache, in keyPreparationAdmission,
                        out byte[] keyBuffer, out customPartitionerKeyBuffer, out int keyLength);
                    keySpan = keyBuffer.AsSpan(0, keyLength);
                }
                else
                {
                    keySpan = SerializeKeyToSpan(key!, topic, headers, cache, in keyPreparationAdmission);
                }
            }

            int resolvedPartition = ResolvePartition(
                topic, partition, keySpan, keyIsNull, topicInfo.PartitionCount, out int batchCompletionPartitionCount);

            bool valueIsNull = value is null;
            ReadOnlySpan<byte> valueSpan = ReadOnlySpan<byte>.Empty;
            if (!valueIsNull)
            {
                valueSpan = SerializeValueToSpan(value!, topic, headers, cache, in valuePreparationAdmission);
            }

            // Get timestamp - use fast cached timestamp when no override provided
            long timestampMs = timestamp?.ToUnixTimeMilliseconds() ?? GetFastTimestampMs(cache, nowMs);

            cancellationToken.ThrowIfCancellationRequested();

            if (headers is null || headers.SerializationCount == 0)
            {
                // Append to accumulator synchronously (non-blocking memory reservation).
                // Returns false when buffer is full OR accumulator is disposed.
                if (!_accumulator.TryAppendFromSpansWithCompletion(
                    topic,
                    resolvedPartition,
                    timestampMs,
                    keySpan,
                    keyIsNull,
                    valueSpan,
                    valueIsNull,
                    headers: null,
                    headerCount: 0,
                    completion,
                    batchCompletionPartitionCount,
                    transactionalGeneration))
                {
                    EnqueueSerializedAppend(
                        topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                        pooledHeaders: null, headerCount: 0, completion, batchCompletionPartitionCount,
                        transactionalGeneration, cancellationToken);
                }
            }
            else
            {
                AppendOrEnqueueWithHeaders(
                    topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                    headers, completion, batchCompletionPartitionCount, transactionalGeneration, cancellationToken);
            }

            RestoreCustomPartitionerKeyBuffer(cache, ref customPartitionerKeyBuffer);
        }
        catch (Exception ex)
        {
            RestoreCustomPartitionerKeyBuffer(cache, ref customPartitionerKeyBuffer);
            OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
            if (ex is not ObjectDisposedException)
            {
                completion.TrySetException(ex);
            }

            throw;
        }
    }

    /// <summary>
    /// Applies OnSend interceptors to the message before serialization.
    /// Interceptor exceptions are caught and logged - the original message is used on failure.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ProducerMessage<TKey, TValue> ApplyOnSendInterceptors(ProducerMessage<TKey, TValue> message)
    {
        if (_interceptors is null)
        {
            return message;
        }

        return ApplyOnSendInterceptorsSlow(message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ProducerMessage<TKey, TValue> ApplyOnSendInterceptorsSlow(ProducerMessage<TKey, TValue> message)
    {
        foreach (IProducerInterceptor<TKey, TValue> interceptor in _interceptors!)
        {
            try
            {
                message = interceptor.OnSend(message);
            }
            catch (Exception ex)
            {
                LogInterceptorOnSendFailed(ex, interceptor.GetType().Name);
            }
        }

        // An interceptor may replace the record; reject a topic it emptied before serializers
        // derive anything (a Schema Registry subject, for example) from it.
        ThrowIfInvalidTopic(message.Topic);
        return message;
    }

    /// <summary>
    /// Rejects a null, empty or whitespace topic at every produce entry point, before interceptors,
    /// tracing or serializers (a Schema Registry serializer would otherwise derive a subject such
    /// as <c>-value</c> from it). Callers check after the produce is admitted, so a rejected record
    /// still marks its transaction as not empty and the transaction cannot commit as if nothing
    /// had been attempted (<see cref="ThrowIfAllWorkFailedBeforeSend"/>). A valid topic costs a
    /// length and first-character check.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ThrowIfInvalidTopic(string? topic)
    {
        if (topic is null || topic.Length == 0 || char.IsWhiteSpace(topic[0]))
        {
            ThrowIfInvalidTopicSlow(topic);
        }
    }

    /// <summary>
    /// <see cref="ThrowIfInvalidTopic(string?)"/> for an entry point that has not yet admitted the
    /// produce: an invalid topic first runs the admission checks
    /// (<see cref="ThrowIfProduceCannotStart"/>), so it reports the same disposed, initialization or
    /// transaction-state failure the produce would and marks an open transaction as not empty.
    /// A valid topic costs a length and first-character check.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfInvalidTopic(string? topic, int transactionalGeneration)
    {
        if (topic is null || topic.Length == 0 || char.IsWhiteSpace(topic[0]))
        {
            ThrowIfInvalidTopicBeforeAdmission(topic, transactionalGeneration);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowIfInvalidTopicBeforeAdmission(string? topic, int transactionalGeneration)
    {
        if (!string.IsNullOrWhiteSpace(topic))
        {
            return;
        }

        ThrowIfProduceCannotStart(transactionalGeneration);
        ThrowIfInvalidTopicSlow(topic);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowIfInvalidTopicSlow(string? topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic, nameof(topic));
    }

    /// <summary>
    /// Invokes OnAcknowledgement on all interceptors.
    /// Interceptor exceptions are caught and logged.
    /// </summary>
    internal void InvokeOnAcknowledgement(RecordMetadata metadata, Exception? exception)
    {
        if (_interceptors is null)
        {
            return;
        }

        foreach (IProducerInterceptor<TKey, TValue> interceptor in _interceptors)
        {
            try
            {
                interceptor.OnAcknowledgement(metadata, exception);
            }
            catch (Exception ex)
            {
                LogInterceptorOnAcknowledgementFailed(ex, interceptor.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Starts a publish activity for tracing, guarded by HasListeners() to avoid
    /// string interpolation allocation when no diagnostic listener is attached.
    /// Sets standard OTel messaging tags and injects trace context into headers.
    /// Returns the effective headers separately to avoid cloning the immutable message.
    /// </summary>
    private Activity? StartPublishActivity(
        ProducerMessage<TKey, TValue> message,
        out Headers? headers)
    {
        headers = message.Headers;
        if (!Diagnostics.DekafDiagnostics.Source.HasListeners())
        {
            return null;
        }

        return StartPublishActivityForFields(message.Topic, message.Key, message.Value, message.PreserveTraceHeaders, ref headers);
    }

    private Activity? StartPublishActivityForFields(
        string topic, TKey? key, TValue value, bool preserveTraceHeaders, ref Headers? headers)
    {
        // StartActivity makes the send span Activity.Current. The produce entry points are
        // synchronous methods, so that change flows back into the caller's ExecutionContext,
        // and the span ends later on the completion path, not on the caller's context. Left
        // in place, every later send from the same caller would parent to the previous send
        // span, chaining one unbounded trace that keeps every span reachable.
        // Restore the caller's Current: the span still parents to the caller's span.
        Activity? callerActivity = Activity.Current;
        ActivityContext parentContext = Diagnostics.DekafDiagnostics.SendParentContext.Value;
        bool hasParentContext = parentContext != default;
        Activity? activity = !hasParentContext
            ? Diagnostics.DekafDiagnostics.Source.StartActivity(
                GetPublishActivityName(topic), ActivityKind.Producer)
            : Diagnostics.DekafDiagnostics.Source.StartActivity(
                GetPublishActivityName(topic), ActivityKind.Producer, parentContext);
        if (activity is not null)
        {
            Activity.Current = callerActivity;
            if (activity.IsAllDataRequested)
            {
                SetPublishActivityTags(activity, topic, key, value);
            }

            if (preserveTraceHeaders)
            {
                return activity;
            }

            // The outbox keeps its stored headers as a fallback when sampling declines
            // this send, or its listener disappears. Only remove them once a replacement
            // activity exists. Ordinary caller headers retain their existing append behavior.
            if (hasParentContext)
            {
                headers?.Remove(Diagnostics.TraceContextPropagator.TraceparentHeader);
                headers?.Remove(Diagnostics.TraceContextPropagator.TracestateHeader);
            }

            headers = Diagnostics.TraceContextPropagator.InjectTraceContext(headers, activity);
        }

        return activity;
    }

    /// <summary>
    /// Sets the send span's attributes. Only recorded spans get them: a propagation-only span
    /// (head sampling declined) exports nothing, so it skips the key formatting and lookups.
    /// </summary>
    private void SetPublishActivityTags(Activity activity, string topic, TKey? key, TValue value)
    {
        activity.SetTag(Diagnostics.DekafDiagnostics.MessagingSystem, Diagnostics.DekafDiagnostics.MessagingSystemValue);
        activity.SetTag(Diagnostics.DekafDiagnostics.MessagingDestinationName, topic);
        activity.SetTag(Diagnostics.DekafDiagnostics.MessagingOperationName, Diagnostics.DekafDiagnostics.OperationNameSend);
        activity.SetTag(Diagnostics.DekafDiagnostics.MessagingOperationType, Diagnostics.DekafDiagnostics.OperationTypeSend);
        string? clusterId = _metadataManager.ClusterId;
        if (clusterId is not null)
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaClusterId, clusterId);
        }

        if (_options.ClientId is not null)
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingClientId, _options.ClientId);
        }

        if (key is string stringKey)
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingMessageKey, stringKey);
        }
        else if (key is not null and not byte[])
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingMessageKey, key.ToString());
        }

        if (value is null)
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaTombstone, Diagnostics.DekafDiagnostics.BoxedTrue);
        }
    }

    private string GetPublishActivityName(string topic)
    {
        return _activityNameCache.GetOrAdd(topic, static t => Diagnostics.DekafDiagnostics.SendSpanName(t));
    }

    /// <summary>
    /// Invokes OnAcknowledgement interceptors for all messages in a batch.
    /// </summary>
    private void InvokeOnAcknowledgementForBatch(
        TopicPartition topicPartition,
        long baseOffset,
        DateTimeOffset timestamp,
        int messageCount,
        Exception? exception)
    {
        if (_interceptors is null)
        {
            return;
        }

        for (int i = 0; i < messageCount; i++)
        {
            var metadata = new RecordMetadata
            {
                Topic = topicPartition.Topic,
                Partition = topicPartition.Partition,
                Offset = baseOffset >= 0 ? baseOffset + i : -1,
                Timestamp = timestamp
            };
            InvokeOnAcknowledgement(metadata, exception);
        }
    }

    /// <inheritdoc />
    public ValueTask FireAsync(ProducerMessage<TKey, TValue> message, Action<RecordMetadata, Exception?> deliveryHandler)
    {
        if (!TryAdmitCallbackFire(deliveryHandler, out int transactionalGeneration))
        {
            return default;
        }

        ThrowIfInvalidTopic(message.Topic);

        // Apply OnSend interceptors before serialization
        message = ApplyOnSendInterceptors(message);
        return FireWithCallbackAsync(
            message.Topic,
            message.Key,
            message.Value,
            message.Headers,
            message.Partition,
            message.Timestamp?.ToUnixTimeMilliseconds(),
            message,
            deliveryHandler,
            transactionalGeneration);
    }

    private ValueTask FireFieldsAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        Action<RecordMetadata, Exception?> deliveryHandler)
    {
        if (!TryAdmitCallbackFire(deliveryHandler, out int transactionalGeneration))
        {
            return default;
        }

        ThrowIfInvalidTopic(topic);

        if (_interceptors is not null)
        {
            ProducerMessage<TKey, TValue> message = ApplyOnSendInterceptors(new ProducerMessage<TKey, TValue>
            {
                Topic = topic,
                Key = key,
                Value = value,
                Headers = headers,
                Partition = partition,
                Timestamp = timestamp
            });
            return FireWithCallbackAsync(
                message.Topic,
                message.Key,
                message.Value,
                message.Headers,
                message.Partition,
                message.Timestamp?.ToUnixTimeMilliseconds(),
                message,
                deliveryHandler,
                transactionalGeneration);
        }

        return FireWithCallbackAsync(
            topic, key, value, headers, partition, timestamp?.ToUnixTimeMilliseconds(), message: null,
            deliveryHandler, transactionalGeneration);
    }

    /// <summary>
    /// <see cref="FireAsync(ProducerMessage{TKey, TValue}, Action{RecordMetadata, Exception})"/> for a
    /// record given as fields, with a Kafka timestamp. A <see cref="DateTimeOffset"/> ends at the year
    /// 9999 and a Kafka timestamp does not. Interceptors receive a <see cref="DateTimeOffset"/>, so with
    /// interceptors configured a later timestamp throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    internal ValueTask FireWithTimestampMsAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        long timestampMs,
        Action<RecordMetadata, Exception?> deliveryHandler)
    {
        if (_interceptors is not null)
        {
            return FireFieldsAsync(
                topic, key, value, headers, partition, DateTimeOffset.FromUnixTimeMilliseconds(timestampMs), deliveryHandler);
        }

        return TryAdmitCallbackFire(deliveryHandler, out int transactionalGeneration)
            ? FireWithCallbackAsync(
                topic, key, value, headers, partition, timestampMs, message: null, deliveryHandler, transactionalGeneration)
            : default;
    }

    /// <summary>
    /// Admission for the delivery-handler fire overloads. Returns false when a transactional
    /// producer cannot produce; the refusal has been reported through the handler.
    /// </summary>
    private bool TryAdmitCallbackFire(Action<RecordMetadata, Exception?> deliveryHandler, out int transactionalGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();
        // Read before the state check and serialization: the append commit point rejects the
        // record if a transaction abort or commit starts while serializers or interceptors run
        // (non-transactional: a constant).
        transactionalGeneration = CaptureTransactionalAppendGeneration();

        ArgumentNullException.ThrowIfNull(deliveryHandler);

        // A refused produce is reported through the handler, like the other synchronous failures.
        if (_options.TransactionalId is not null)
        {
            TransactionState txnState = _transactionState;
            if (txnState != TransactionState.InTransaction)
            {
                Exception refused = CreateTransactionCannotProduceException(txnState);
                try
                {
                    deliveryHandler(default, refused);
                }
                catch (Exception cbEx)
                {
                    LogBatchCleanupStepFailed(cbEx);
                }

                return false;
            }

            MarkTransactionWorkAttempted(transactionalGeneration);
        }

        return true;
    }

    /// <summary>
    /// Delivery-handler fire after admission and interceptors. <paramref name="message"/> is the
    /// record as a message when the caller has one; otherwise one is allocated only for async
    /// serialization or a metadata miss.
    /// </summary>
    private ValueTask FireWithCallbackAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        long? explicitTimestampMs,
        ProducerMessage<TKey, TValue>? message,
        Action<RecordMetadata, Exception?> deliveryHandler,
        int transactionalGeneration)
    {
        if (partition is < 0)
        {
            try
            {
                deliveryHandler(default, NegativePartitionException(partition.Value));
            }
            catch (Exception cbEx)
            {
                LogBatchCleanupStepFailed(cbEx);
            }

            return default;
        }

        var preparationLease = default(SerializerPreparationLease);
        if (_keyPreparer is not null || _valuePreparer is not null)
        {
            ValueTask<SerializerPreparationLease> preparation;
            try
            {
                preparation = PrepareSerializersAsync(
                    topic,
                    key,
                    value,
                    headers,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                try
                {
                    deliveryHandler(default, ex);
                }
                catch (Exception cbEx)
                {
                    LogBatchCleanupStepFailed(cbEx);
                }

                return default;
            }

            if (_hasAsyncSerializers || !preparation.IsCompletedSuccessfully)
            {
                return FireWithAsyncSerializationAsync(
                    message ?? new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition },
                    headers,
                    activity: null,
                    explicitTimestampMs,
                    deliveryHandler,
                    preparation,
                    transactionalGeneration);
            }

            preparationLease = preparation.Result;
        }
        else if (_hasAsyncSerializers)
        {
            return FireWithAsyncSerializationAsync(
                message ?? new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition },
                headers,
                activity: null,
                explicitTimestampMs,
                deliveryHandler,
                default,
                transactionalGeneration);
        }

        // Fast path: try thread-local cached topic metadata first
        // One thread-cache read and one clock read serve the topic cache and the record timestamp.
        ProducerThreadCache cache = GetOrCreateCache();
        long nowMs = MonotonicClock.GetMilliseconds();
        bool inThreadLocalCache = TryGetCachedTopicInfo(topic, cache, nowMs, out TopicInfo? topicInfo);
        if (inThreadLocalCache ||
            (_metadataManager.TryGetCachedTopicMetadata(topic, out topicInfo) && topicInfo is not null && topicInfo.PartitionCount > 0))
        {
            if (!inThreadLocalCache)
            {
                UpdateCachedTopicInfo(topic, topicInfo!, cache, nowMs);
            }

            try
            {
                ValueTask<bool> appendResult = _keyPreparer is null && _valuePreparer is null
                    ? SerializeAndAppendFromSpansAsync(
                        topic,
                        key,
                        value,
                        headers,
                        partition,
                        explicitTimestampMs,
                        topicInfo!,
                        deliveryHandler,
                        transactionalGeneration,
                        cache,
                        nowMs)
                    : SerializePreparedAndAppendFromSpansAsync(
                        topic,
                        key,
                        value,
                        headers,
                        partition,
                        explicitTimestampMs,
                        topicInfo!,
                        deliveryHandler,
                        transactionalGeneration,
                        cache,
                        nowMs,
                        in preparationLease);

                if (appendResult.IsCompleted)
                {
                    // Hot path complete — fully synchronous, zero allocation
                    if (!appendResult.Result)
                    {
                        throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
                    }

                    return default;
                }

                // Buffer was full — appendResult is a real async ValueTask
                // Use callback-aware finish so exceptions route to deliveryHandler, not thrown
                return FinishProduceAsyncWithCallback(appendResult, deliveryHandler, transactionalGeneration);
            }
            catch (Exception ex)
            {
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                // Deliver exception to callback - don't throw for fire-and-forget style
                try
                {
                    deliveryHandler(default, ex);
                }
                catch (Exception cbEx)
                {
                    LogBatchCleanupStepFailed(cbEx);
                }

                return default;
            }
        }

        // Metadata miss — full async path
        return ProduceAsyncWithCallbackSlow(
            message ?? new ProducerMessage<TKey, TValue> { Topic = topic, Key = key, Value = value, Headers = headers, Partition = partition },
            explicitTimestampMs, deliveryHandler, preparationLease, transactionalGeneration);
    }

    private async ValueTask<TopicInfo> GetTopicForProduceAsync(
        string topic, CancellationToken cancellationToken, Task? metadataAdmission = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.MaxBlockMs);
        try
        {
            TopicInfo? topicInfo = await _metadataManager.GetTopicMetadataAsync(
                topic, _options.TopicMetadataPropagationTimeoutMs, timeoutCts.Token).ConfigureAwait(false);
            if (topicInfo is null)
            {
                throw new ProduceException($"Topic '{topic}' not found") { Topic = topic };
            }

            if (topicInfo.PartitionCount == 0)
            {
                throw NoUsablePartitionsException(topic, topicInfo);
            }

            if (metadataAdmission is { IsCompleted: false })
            {
                await metadataAdmission.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }

            return topicInfo;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateMetadataTimeoutProduceException(topic, ex);
        }
        catch (MissingTopicException)
        {
            throw new ProduceException(
                ErrorCode.UnknownTopicOrPartition,
                TopicPropagationTimeoutMessage(topic),
                isRetriable: false)
            {
                Topic = topic
            };
        }
    }

    /// <summary>
    /// Metadata-miss lookup of the fire-and-forget paths, bounded by max.block.ms and the topic
    /// metadata propagation timeout. Both expiries surface as <see cref="KafkaTimeoutException"/>,
    /// the type those paths propagate to the caller instead of logging.
    /// </summary>
    private async ValueTask<TopicInfo?> GetTopicForFireAsync(string topic)
    {
        using var timeoutCts = new CancellationTokenSource(_options.MaxBlockMs);
        try
        {
            return await _metadataManager.GetTopicMetadataAsync(
                topic, _options.TopicMetadataPropagationTimeoutMs, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw CreateMetadataTimeoutException(topic, ex);
        }
        catch (MissingTopicException)
        {
            // Only thrown when the option is set.
            var configured = TimeSpan.FromMilliseconds(_options.TopicMetadataPropagationTimeoutMs.GetValueOrDefault());
            throw new KafkaTimeoutException(
                TimeoutKind.Metadata,
                configured,
                configured,
                ErrorCode.UnknownTopicOrPartition,
                TopicPropagationTimeoutMessage(topic),
                isRetriable: false);
        }
    }

    private async ValueTask ProduceInternalAsync(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        PooledValueTaskSource<RecordMetadata> completion,
        SerializerPreparationLease preparationLease,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        TopicInfo topicInfo = TryGetCachedTopicInfo(message.Topic, out TopicInfo? cached) ||
            _metadataManager.TryGetCachedTopicMetadata(message.Topic, out cached)
            ? cached!
            : await GetTopicForProduceAsync(message.Topic, cancellationToken).ConfigureAwait(false);
        UpdateCachedTopicInfo(message.Topic, topicInfo);

        // Serialize key and value to pooled memory (returned to pool when batch completes).
        // Async serializers (issue #2309) are awaited per component; a mixed configuration uses
        // the thread-local sync path for the other component. Key then value sequentially — a
        // both-async configuration pays two serde round trips per message (accepted; the common
        // mixed configuration is unaffected).
        bool keyIsNull = message.Key is null;
        bool valueIsNull = message.Value is null;
        PooledMemory key = PooledMemory.Null;
        PooledMemory value = PooledMemory.Null;
        Header[]? pooledHeaderArray = null;
        int headerCount = 0;
        ProducerThreadCache cache = GetOrCreateCache();
        Headers? serializationHeaders = PrepareAsyncSerializationHeaders(
            headers, cache, out Headers.Checkpoint headerCheckpoint, out bool rentedHeaderWorkspace);
        try
        {
            if (!keyIsNull)
            {
                key = _asyncKeySerializer is not null
                    ? await SerializeToPooledAsync(
                        _asyncKeySerializer, message.Key!, message.Topic,
                        SerializationComponent.Key, serializationHeaders, cancellationToken).ConfigureAwait(false)
                    : SerializeKeyToPooled(
                        message.Key!,
                        message.Topic,
                        serializationHeaders,
                        preparationLease.Key);
            }

            if (!valueIsNull)
            {
                value = _asyncValueSerializer is not null
                    ? await SerializeToPooledAsync(
                        _asyncValueSerializer, message.Value!, message.Topic,
                        SerializationComponent.Value, serializationHeaders, cancellationToken).ConfigureAwait(false)
                    : SerializeValueToPooled(
                        message.Value!,
                        message.Topic,
                        serializationHeaders,
                        preparationLease.Value);
            }

            // Determine partition
            int partition = ResolvePartition(
                message.Topic,
                message.Partition,
                key.Span,
                keyIsNull,
                topicInfo.PartitionCount,
                out int batchCompletionPartitionCount);

            // Get timestamp
            DateTimeOffset timestamp = message.Timestamp ?? DateTimeOffset.UtcNow;
            long timestampMs = timestamp.ToUnixTimeMilliseconds();

            // Convert headers with minimal allocations
            if (serializationHeaders is not null && serializationHeaders.SerializationCount > 0)
            {
                RentAndFillHeaders(serializationHeaders, out pooledHeaderArray, out headerCount);
            }

            // Enqueue to per-partition-affine worker instead of calling AppendAsync inline.
            // The worker will call AppendAsync and set the completion source on success/failure.
            _accumulator.EnqueueAppend(
                message.Topic,
                partition,
                timestampMs,
                key,
                value,
                pooledHeaderArray,
                headerCount,
                completion,
                cancellationToken,
                batchCompletionPartitionCount,
                transactionalGeneration);
        }
        catch
        {
            // EnqueueAppend transfers ownership of the pooled arrays; any failure before that
            // must return them here.
            key.Return();
            value.Return();
            RecordAccumulator.ReturnPooledHeaders(pooledHeaderArray, headerCount);
            throw;
        }
        finally
        {
            RestoreAsyncSerializationHeaders(
                serializationHeaders, in headerCheckpoint, cache, rentedHeaderWorkspace);
        }
    }

    public ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
    {
        return ProduceAsync(
            topic, key, value, headers: null, partition: null, timestamp: null, ProduceContinuationMode.Async,
            ReadAdmissionTransactionalGeneration(), cancellationToken);
    }

    ValueTask<RecordMetadata> IProducerFastPath<TKey, TValue>.ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        CancellationToken cancellationToken)
    {
        return ProduceFieldsAsync(topic, key, value, headers, partition, timestamp, preserveTraceHeaders: false, cancellationToken);
    }

    internal ValueTask<RecordMetadata> ProduceFieldsAsync(
        string topic,
        TKey? key,
        TValue value,
        Headers? headers,
        int? partition,
        DateTimeOffset? timestamp,
        bool preserveTraceHeaders,
        CancellationToken cancellationToken)
    {
        return ProduceAsync(
            topic, key, value, headers, partition, timestamp, ProduceContinuationMode.Async,
            ReadAdmissionTransactionalGeneration(), cancellationToken, preserveTraceHeaders);
    }

    /// <inheritdoc />
    public async Task<RecordMetadata[]> ProduceAllAsync(
        IEnumerable<ProducerMessage<TKey, TValue>> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Read once for the whole call, before any record's state check: every record of this call
        // carries it to the append commit point.
        int transactionalGeneration = ReadAdmissionTransactionalGeneration();

        // Convert to list to get count and allow multiple enumeration
        IList<ProducerMessage<TKey, TValue>> messageList = MaterializeMessages(messages, transactionalGeneration);
        if (messageList.Count == 0)
        {
            return [];
        }

        var completion = ProduceAllCompletion.Rent(messageList.Count);
        // Bulk scope: these registrations are awaited as an aggregate, so the accumulator's
        // app-limited immediate-seal gate must stay off while their appends land (#2510).
        // Held through the aggregate await, not just the loop: metadata-miss and
        // backpressure appends run after registration returns.
        using RecordAccumulator.BulkProduceScope bulkScope = _accumulator.EnterBulkProduceScope();
        for (int i = 0; i < messageList.Count; i++)
        {
            try
            {
                // InlineWhenDirect: safe because the sole direct continuation is the bounded
                // harvest; instrumented/retry paths upgrade to Async — see ProduceAllCompletion remarks.
                completion.Register(i, ProduceAsync(
                    messageList[i], ProduceContinuationMode.InlineWhenDirect, transactionalGeneration, cancellationToken));
            }
            catch (Exception ex)
            {
                // Synchronous produce failure (disposed, cancelled, interceptor throw) stops
                // registration; already-registered operations still complete before the
                // aggregate faults, so no pooled completion is abandoned.
                completion.RecordFailure(i, ex);
                completion.AbortRegistration(messageList.Count - i);
                break;
            }
        }

        return await completion.WaitAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RecordMetadata[]> ProduceAllAsync(
        string topic,
        IEnumerable<(TKey? Key, TValue Value)> messages,
        CancellationToken cancellationToken = default)
    {
        return ProduceAllAsync(topic, messages, preserveTraceHeaders: false, cancellationToken);
    }

    internal Task<RecordMetadata[]> ProduceAllAsync(
        string topic,
        IEnumerable<(TKey? Key, TValue Value)> messages,
        bool preserveTraceHeaders,
        CancellationToken cancellationToken)
    {
        return ProduceAllFieldsAsync(topic, messages, default(KeyValueFields),
            preserveTraceHeaders, cancellationToken);
    }

    internal Task<RecordMetadata[]> ProduceAllAsync(
        string topic,
        IEnumerable<(TKey? Key, TValue Value, Headers? Headers)> messages,
        bool preserveTraceHeaders,
        CancellationToken cancellationToken)
    {
        return ProduceAllFieldsAsync(topic, messages, default(HeaderFields), preserveTraceHeaders, cancellationToken);
    }

    private async Task<RecordMetadata[]> ProduceAllFieldsAsync<TMessage, TFields>(
        string topic,
        IEnumerable<TMessage> messages,
        TFields fields,
        bool preserveTraceHeaders,
        CancellationToken cancellationToken)
        where TFields : struct, IBatchFields<TMessage>
    {
        // Read once for the whole call, before any record's state check: every record of this call
        // carries it to the append commit point.
        int transactionalGeneration = ReadAdmissionTransactionalGeneration();
        ThrowIfInvalidTopic(topic, transactionalGeneration);
        ArgumentNullException.ThrowIfNull(messages);

        IList<TMessage> list = MaterializeMessages(messages, transactionalGeneration);
        int count = list.Count;
        if (count == 0)
        {
            return [];
        }

        var completion = ProduceAllCompletion.Rent(count);
        // Bulk scope held through the aggregate await: see the message-list overload (#2510).
        using RecordAccumulator.BulkProduceScope bulkScope = _accumulator.EnterBulkProduceScope();
        for (int i = 0; i < count; i++)
        {
            try
            {
                // InlineWhenDirect: safe because the sole direct continuation is the bounded
                // harvest; instrumented/retry paths upgrade to Async — see ProduceAllCompletion remarks.
                (TKey? key, TValue value, Headers? headers) = fields.Read(list[i]);
                completion.Register(i, ProduceAsync(
                    topic, key, value, headers, partition: null, timestamp: null,
                    ProduceContinuationMode.InlineWhenDirect, transactionalGeneration, cancellationToken, preserveTraceHeaders));
            }
            catch (Exception ex)
            {
                // See the message-list overload: stop registration, let in-flight operations
                // finish, then surface the failure from the aggregate await.
                completion.RecordFailure(i, ex);
                completion.AbortRegistration(count - i);
                break;
            }
        }

        return await completion.WaitAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The messages of a bulk produce as a list. If the caller's enumerable fails, its records are lost
    /// before any of them is admitted, so the failure itself records that the transaction is not empty.
    /// </summary>
    private IList<TMessage> MaterializeMessages<TMessage>(IEnumerable<TMessage> messages, int transactionalGeneration)
    {
        if (messages is IList<TMessage> list)
        {
            return list;
        }

        try
        {
            return messages.ToList();
        }
        catch
        {
            MarkTransactionWorkAttempted(transactionalGeneration);
            throw;
        }
    }

    // The constrained struct call lets the JIT inline tuple access for each batch shape.
    private interface IBatchFields<TMessage>
    {
        (TKey? Key, TValue Value, Headers? Headers) Read(TMessage message);
    }

    private readonly struct KeyValueFields : IBatchFields<(TKey? Key, TValue Value)>
    {
        public (TKey? Key, TValue Value, Headers? Headers) Read((TKey? Key, TValue Value) message)
        {
            return (message.Key, message.Value, null);
        }
    }

    private readonly struct HeaderFields : IBatchFields<(TKey? Key, TValue Value, Headers? Headers)>
    {
        public (TKey? Key, TValue Value, Headers? Headers) Read((TKey? Key, TValue Value, Headers? Headers) message)
        {
            return message;
        }
    }

    async Task<RecordMetadata[]> IProducerFastPath<TKey, TValue>.ProduceAllAsync(
        string topic,
        IEnumerable<TopicProducerMessage<TKey, TValue>> messages,
        CancellationToken cancellationToken)
    {
        // Read once for the whole call, before any record's state check: every record of this call
        // carries it to the append commit point.
        int transactionalGeneration = ReadAdmissionTransactionalGeneration();
        ThrowIfInvalidTopic(topic, transactionalGeneration);
        ArgumentNullException.ThrowIfNull(messages);

        if (messages is IList<TopicProducerMessage<TKey, TValue>> messageList)
        {
            int messageCount = messageList.Count;
            if (messageCount == 0)
            {
                return [];
            }

            var listCompletion = ProduceAllCompletion.Rent(messageCount);
            using RecordAccumulator.BulkProduceScope listBulkScope = _accumulator.EnterBulkProduceScope();
            for (int i = 0; i < messageCount; i++)
            {
                try
                {
                    TopicProducerMessage<TKey, TValue> message = messageList[i];
                    listCompletion.Register(i, ProduceAsync(
                        topic,
                        message.Key,
                        message.Value,
                        message.Headers,
                        message.Partition,
                        message.Timestamp,
                        ProduceContinuationMode.InlineWhenDirect,
                        transactionalGeneration,
                        cancellationToken,
                        message.PreserveTraceHeaders));
                }
                catch (Exception ex)
                {
                    listCompletion.RecordFailure(i, ex);
                    listCompletion.AbortRegistration(messageCount - i);
                    break;
                }
            }

            return await listCompletion.WaitAsync().ConfigureAwait(false);
        }

        // Materialize before entering the bulk scope so arbitrary caller enumeration cannot
        // suppress the accumulator's app-limited seal gate for an unbounded duration.
        PooledReadOnlyList<TopicProducerMessage<TKey, TValue>> messageBuffer;
        try
        {
            messageBuffer = PooledReadOnlyList<TopicProducerMessage<TKey, TValue>>.Rent(messages);
        }
        catch
        {
            // See MaterializeMessages.
            MarkTransactionWorkAttempted(transactionalGeneration);
            throw;
        }

        if (messageBuffer.Count == 0)
        {
            messageBuffer.Dispose();
            return [];
        }

        ProduceAllCompletion completion;
        RecordAccumulator.BulkProduceScope bulkScope;
        try
        {
            completion = ProduceAllCompletion.Rent(messageBuffer.Count);
            bulkScope = _accumulator.EnterBulkProduceScope();
        }
        catch
        {
            messageBuffer.Dispose();
            throw;
        }

        try
        {
            try
            {
                for (int i = 0; i < messageBuffer.Count; i++)
                {
                    try
                    {
                        TopicProducerMessage<TKey, TValue> message = messageBuffer[i];
                        completion.Register(i, ProduceAsync(
                            topic,
                            message.Key,
                            message.Value,
                            message.Headers,
                            message.Partition,
                            message.Timestamp,
                            ProduceContinuationMode.InlineWhenDirect,
                            transactionalGeneration,
                            cancellationToken,
                            message.PreserveTraceHeaders));
                    }
                    catch (Exception ex)
                    {
                        completion.RecordFailure(i, ex);
                        completion.AbortRegistration(messageBuffer.Count - i);
                        break;
                    }
                }
            }
            finally
            {
                messageBuffer.Dispose();
            }

            return await completion.WaitAsync().ConfigureAwait(false);
        }
        finally
        {
            bulkScope.Dispose();
        }
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (ProducerCallbackContext.IsInDeliveryCallback)
        {
            throw new InvalidOperationException(
                "FlushAsync cannot be called from a delivery callback because it can deadlock the producer sender thread. Move the flush call outside the callback.");
        }

        ThrowIfNotInitialized();

        // No channel to drain — all produce paths append directly to the accumulator.
        return _accumulator.FlushAsync(cancellationToken);
    }

    public ValueTask PurgeAsync(PurgeOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();

        if ((options & PurgeOptions.All) == PurgeOptions.None)
        {
            return default;
        }

        ThrowIfPurgeCannotRun();

        var exception = new ProduceException(
            ProduceErrorKind.Purged,
            "Produce operation was purged before delivery completed.");

        _accumulator.Purge(options, exception, CompleteInflightEntry);
        return default;
    }

    private void ThrowIfPurgeCannotRun()
    {
        if (_options.TransactionalId is null)
        {
            return;
        }

        TransactionState transactionState = _transactionState;
        if (transactionState is TransactionState.InTransaction
            or TransactionState.PreparedTransaction
            or TransactionState.CommittingTransaction
            or TransactionState.AbortingTransaction
            or TransactionState.AbortableError)
        {
            throw new InvalidOperationException(
                "PurgeAsync cannot be called while a transaction is active. Commit or abort the transaction before purging buffered records.");
        }
    }

    /// <inheritdoc />
    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        _telemetryMetricCollector.RegisterMetricForSubscription(metric);
    }

    /// <inheritdoc />
    public void UnregisterMetricFromSubscription(string name)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        _telemetryMetricCollector.UnregisterMetricFromSubscription(name);
    }

    public ITransaction<TKey, TValue> BeginTransaction()
    {
        if (_options.TransactionalId is null)
        {
            throw new InvalidOperationException("Producer is not transactional. Set TransactionalId in options.");
        }

        ThrowIfFatalTransactionError("Cannot begin transaction");

        if (_transactionState == TransactionState.Uninitialized)
        {
            throw new InvalidOperationException(
                "Transactions not initialized. Call InitTransactionsAsync() before BeginTransaction().");
        }

        if (_transactionState == TransactionState.AbortableError)
        {
            throw new InvalidOperationException(
                "The current transaction has an abortable error. Call AbortAsync() before beginning a new transaction.");
        }

        if (_transactionState == TransactionState.InTransaction)
        {
            throw new InvalidOperationException(
                "A transaction is already in progress. Commit or abort it before starting a new one.");
        }

        if (_transactionState == TransactionState.PreparedTransaction)
        {
            throw new InvalidOperationException(
                "A prepared transaction is waiting for completion. Complete, commit, or abort it before starting a new one.");
        }

        if (_transactionState != TransactionState.Ready)
        {
            throw new InvalidOperationException(
                $"Cannot begin transaction in state: {_transactionState}");
        }

        RefreshTransactionFeaturesAtBoundary();

        lock (_partitionsInTransactionLock)
        {
            // Every transaction gets a generation of its own, advanced before the state becomes
            // InTransaction. A produce reads the generation before its state check, so a value
            // it read before this point (while Ready, or during an abort, which advances it too)
            // can never equal this transaction's: it is rejected at the append commit point
            // even if its state check runs after this transaction began.
            _accumulator.AdvanceTransactionalAppendGeneration();
            _transactionBeginGeneration = _accumulator.TransactionalAppendGeneration;
            _accumulator.DeferAppLimitedBypassForTransactionStart();

            // A send loop may have fenced the producer since the checks above.
            EnterTransactionState(TransactionState.InTransaction, "Cannot begin transaction", refuseAbortable: false);
            _transactionOwnerToken = unchecked(_transactionOwnerToken + 1);
            _lastTransactionError = ErrorCode.None;
            Volatile.Write(ref _transactionBatchFailure, null);
            _transactionHasNoBrokerState = true;
        }

        _preparedTransactionState = PreparedTransactionState.Empty;
        NotifyPartitionEnrollmentResetWaiters(ResetPartitionEnrollmentState());

        return new Transaction<TKey, TValue>(this);
    }

    public ValueTask InitTransactionsAsync(CancellationToken cancellationToken = default)
    {
        return InitTransactionsAsync(keepPreparedTransaction: false, cancellationToken);
    }

    public async ValueTask InitTransactionsAsync(
        bool keepPreparedTransaction,
        CancellationToken cancellationToken = default)
    {
        if (_options.TransactionalId is null)
        {
            throw new InvalidOperationException(
                "Cannot initialize transactions: TransactionalId is not set in producer options.");
        }

        ThrowIfNotInitialized();
        ThrowIfFatalTransactionError("Cannot initialize transactions");
        TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();
        using (CancellationTokenSource timeoutCts = CreateTransactionRetryCancellationSource(retryBudget, cancellationToken))
        {
            try
            {
                await SemaphoreHelper.AcquireOrThrowDisposedAsync(
                        _transactionLock,
                        nameof(KafkaProducer<TKey, TValue>),
                        timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateTransactionTimeoutException(
                    "InitTransactions lock acquisition",
                    retryBudget,
                    attempts: 0);
            }
        }

        try
        {
            // Step 1: Find the transaction coordinator
            await FindTransactionCoordinatorAsync(retryBudget, cancellationToken).ConfigureAwait(false);

            // Step 2: Initialize the producer ID via the coordinator
            await ReinitializeProducerIdAsync(keepPreparedTransaction, retryBudget, cancellationToken)
                .ConfigureAwait(false);

            // Under the transition lock like every other state change: a producer-wide failure
            // reported by a batch while InitProducerId ran (for example ClusterAuthorizationFailed
            // from an earlier transaction's batch) made the producer fatal and must not be
            // overwritten by Ready.
            EnterTransactionState(
                _preparedTransactionState.HasTransaction
                    ? TransactionState.PreparedTransaction
                    : TransactionState.Ready,
                "Cannot initialize transactions",
                refuseAbortable: false);
        }
        catch (Exception ex) when (MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_transactionLock);
        }
    }

    public async ValueTask CompletePreparedTransactionAsync(
        PreparedTransactionState preparedState,
        bool committed,
        CancellationToken cancellationToken = default)
    {
        if (_options.TransactionalId is null)
        {
            throw new InvalidOperationException(
                "Cannot complete a prepared transaction: TransactionalId is not set in producer options.");
        }

        if (!preparedState.HasTransaction)
        {
            throw new ArgumentException("Prepared transaction state must identify a transaction.", nameof(preparedState));
        }

        ThrowIfNotInitialized();
        ThrowIfFatalTransactionError("Cannot complete prepared transaction");

        if (_transactionState != TransactionState.PreparedTransaction)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                $"Cannot complete prepared transaction in state: {_transactionState}")
            {
                TransactionalId = _options.TransactionalId
            };
        }

        PreparedTransactionState transactionToComplete = _preparedTransactionState;
        if (preparedState != transactionToComplete)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                "Prepared transaction state does not match the pending prepared transaction.")
            {
                TransactionalId = _options.TransactionalId
            };
        }

        int retiredOwnerToken = EnterTransactionState(
            committed ? TransactionState.CommittingTransaction : TransactionState.AbortingTransaction,
            "Cannot complete prepared transaction",
            refuseAbortable: false,
            retireOwner: true);

        try
        {
            TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();
            bool applyResponseProducerState =
                transactionToComplete.ProducerId == _producerId
                && transactionToComplete.ProducerEpoch == _producerEpoch;

            await EndTransactionAsync(
                    committed,
                    transactionToComplete.ProducerId,
                    transactionToComplete.ProducerEpoch,
                    applyResponseProducerState,
                    afterRequestWrittenAsync: null,
                    retryBudget,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!committed && !_currentTransactionUsesTV2 && !_transactionHasNoBrokerState)
            {
                await ReinitializeProducerIdAfterAbortAsync(
                        keepPreparedTransaction: false,
                        retryBudget,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
        finally
        {
            // A completion that failed without reaching the coordinator leaves the transaction
            // open and abortable; only the handle can abort it, so it gets its ownership back.
            FinalizeCompletedTransactionState(restoreOwnerToken: retiredOwnerToken);
        }
    }

    private void ThrowIfTwoPhaseCommitUnsupported(bool keepPreparedTransaction)
    {
        if (!_options.EnableTwoPhaseCommit && !keepPreparedTransaction)
        {
            return;
        }

        if (_currentTransactionFeatureVersion < 3)
        {
            throw new BrokerVersionException(
                "Broker does not support KIP-939 two-phase commit (transaction.version >= 3 required).");
        }
    }

    internal PreparedTransactionState PrepareCurrentTransaction(int? ownerToken = null)
    {
        ThrowIfFatalTransactionError("Cannot prepare transaction");

        if (!_options.EnableTwoPhaseCommit)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                "Cannot prepare a transaction when two-phase commit is not enabled.")
            {
                TransactionalId = _options.TransactionalId
            };
        }

        ThrowIfTwoPhaseCommitUnsupported(keepPreparedTransaction: false);

        if (_transactionState != TransactionState.InTransaction)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                $"Cannot prepare transaction in state: {_transactionState}")
            {
                TransactionalId = _options.TransactionalId
            };
        }

        var preparedState = new PreparedTransactionState(_producerId, _producerEpoch);
        if (!preparedState.HasTransaction)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                "Cannot prepare transaction before InitTransactionsAsync has assigned a producer ID.")
            {
                TransactionalId = _options.TransactionalId
            };
        }

        // A batch failed during the prepare flush after ThrowIfTransactionFailedDuringFlush ran
        // must still stop the prepare.
        EnterTransactionState(
            TransactionState.PreparedTransaction,
            "Cannot prepare transaction",
            refuseAbortable: true,
            ownerToken);

        // The state write refuses every produce that starts from here on. A produce admitted
        // before it can still be awaiting topic metadata or a serializer, or append while the
        // first flush sealed; appended after the prepare, its record would join a transaction
        // whose contents are already fixed and race the EndTxn that completes it. Advancing the
        // generation after the state write rejects every such append (TransactionAborted), as
        // the commit does; FlushPreparedTransactionAsync sends what appended before that.
        // Prepare path only.
        FenceTransactionalAppends();
        return preparedState;
    }

    /// <summary>
    /// The second flush of a prepare, run in <see cref="TransactionState.PreparedTransaction"/>
    /// after <see cref="PrepareCurrentTransaction"/> fenced late appends: it sends the records
    /// that appended between the first flush and the fence, so they are in the prepared
    /// transaction. Usually the fast path: nothing appended since the first flush. A batch that
    /// fails, or a flush that is cancelled or fails, makes the transaction abortable, so the
    /// prepare fails and the caller must abort; only a completed flush publishes the prepared
    /// state that <see cref="CompletePreparedTransactionAsync"/> and a re-initialization act on.
    /// Both outcomes apply only while <paramref name="ownerToken"/> still owns the transaction: a
    /// prepare whose continuation resumes after its transaction was aborted and another one was
    /// prepared must not overwrite that transaction's state. Prepare path only.
    /// </summary>
    internal async ValueTask FlushPreparedTransactionAsync(
        PreparedTransactionState preparedState,
        int ownerToken,
        CancellationToken cancellationToken)
    {
        try
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Records may still be unsent, so the transaction cannot stay prepared. Only this
            // prepare's state is replaced: a concurrent abort, a fatal error or a later
            // transaction is left alone.
            lock (_partitionsInTransactionLock)
            {
                if (_transactionState == TransactionState.PreparedTransaction && IsTransactionOwner(ownerToken))
                {
                    _lastTransactionError = exception is OperationCanceledException
                        ? ErrorCode.RequestTimedOut
                        : ErrorCode.UnknownServerError;
                    _transactionState = TransactionState.AbortableError;
                }
            }

            throw;
        }

        ThrowIfTransactionFailedDuringFlush("Cannot prepare transaction");

        TransactionState state;
        lock (_partitionsInTransactionLock)
        {
            // A send loop may have failed a batch or fenced the producer, or the handle may have
            // ended the transaction, since the check above. Owner check: once the transaction
            // ended, a later one may be prepared, and its state is not this prepare's to publish.
            ThrowIfNotTransactionOwner(ownerToken);
            state = _transactionState;
            if (state == TransactionState.PreparedTransaction)
            {
                ThrowIfAllWorkFailedBeforeSend("Cannot prepare transaction");
                _preparedTransactionState = preparedState;
                return;
            }
        }

        ThrowIfTransactionFailedDuringFlush("Cannot prepare transaction");
        throw new TransactionException(ErrorCode.InvalidTxnState,
            $"Cannot prepare transaction: it moved to {state} while the prepare flushed.")
        {
            TransactionalId = _options.TransactionalId
        };
    }

    internal void ThrowIfInPreparedTransaction()
    {
        if (_transactionState == TransactionState.PreparedTransaction)
        {
            throw new InvalidOperationException(
                "Cannot perform this operation while the transaction is prepared. Only commit, abort, dispose, or complete are permitted.");
        }
    }

    /// <summary>
    /// Ends the transaction's bookkeeping and returns the producer to
    /// <see cref="TransactionState.Ready"/>, unless it is fatal or, with
    /// <paramref name="preserveAbortableError"/>, abortable. A preserved abortable error with
    /// <paramref name="restoreOwnerToken"/> hands the transaction back to the handle that owned it.
    /// </summary>
    internal void FinalizeCompletedTransactionState(
        bool preserveAbortableError = true,
        int? restoreOwnerToken = null)
    {
        NotifyPartitionEnrollmentResetWaiters(ResetPartitionEnrollmentState());

        if (_preparedTransactionState.HasTransaction)
        {
            // A completion that failed before its EndTxn leaves the transaction abortable. The caller
            // may have saved this state, so the abort that follows must send EndTxn to bump the epoch
            // even if the transaction is empty (see EndTransactionAsync).
            _transactionHasNoBrokerState = false;
            _preparedTransactionState = PreparedTransactionState.Empty;
        }

        // Atomic with the batch-failure report and every other error transition: a fatal report
        // either lands first and is preserved here, or lands after Ready is written.
        lock (_partitionsInTransactionLock)
        {
            TransactionState state = _transactionState;
            bool preserveError = state == TransactionState.FatalError
                || preserveAbortableError && state == TransactionState.AbortableError;
            if (!preserveError)
            {
                Volatile.Write(ref _transactionBatchFailure, null);
                _transactionState = TransactionState.Ready;
            }
            else if (restoreOwnerToken is { } ownerToken && state == TransactionState.AbortableError)
            {
                // No transaction can begin while the state is abortable, so the token is unchanged.
                _transactionOwnerToken = ownerToken;
            }
        }
    }

    /// <summary>
    /// Re-initializes the producer ID/epoch via the transaction coordinator.
    /// Called after abort to get the bumped epoch (KIP-360), and during initial setup.
    /// </summary>
    /// <summary>
    /// Builds the transaction exception whose type reflects the KIP-1050 classification. Changes
    /// neither the transaction state nor the recorded error code: <see cref="MarkTransactionFatal"/>
    /// and <see cref="MarkTransactionAbortable"/> record both under the transition lock.
    /// </summary>
    private TransactionException NewTransactionException(
        ErrorCode errorCode, TransactionErrorClassification classification, string message)
    {
        return classification switch
        {
            TransactionErrorClassification.Fatal =>
                new FatalTransactionException(errorCode, message) { TransactionalId = _options.TransactionalId },
            TransactionErrorClassification.Abortable =>
                new AbortableTransactionException(errorCode, message) { TransactionalId = _options.TransactionalId },
            _ =>
                new TransactionException(errorCode, message) { TransactionalId = _options.TransactionalId },
        };
    }

    /// <summary>
    /// Handles a non-<see cref="ErrorCode.None"/> transactional error. Returns normally when the error
    /// is retriable (the caller should back off and retry). For fatal errors it transitions to
    /// <see cref="TransactionState.FatalError"/> and for abortable errors to
    /// <see cref="TransactionState.AbortableError"/>, then throws the matching typed exception.
    /// </summary>
    private void ThrowIfNonRetriableTransactionError(ErrorCode errorCode, string operation, bool tv2)
    {
        ThrowIfNonRetriableTransactionError(
            errorCode,
            TransactionErrorClassifier.Classify(errorCode, tv2),
            operation,
            $"{operation} failed: {errorCode}");
    }

    private void ThrowIfNonRetriableTransactionError(
        ErrorCode errorCode,
        TransactionErrorClassification classification,
        string operation,
        string message)
    {
        if (classification == TransactionErrorClassification.Retriable)
        {
            return;
        }

        if (classification == TransactionErrorClassification.Fatal)
        {
            MarkTransactionFatal(errorCode);
        }
        else if (!MarkTransactionAbortable(errorCode))
        {
            // A send loop fenced the producer concurrently: fatal wins and keeps its error code.
            ThrowFatalTransactionError(operation);
        }

        throw NewTransactionException(errorCode, classification, message);
    }

    /// <summary>
    /// Classifies a failed transaction control-plane attempt (coordinator lookup, InitProducerId,
    /// AddPartitionsToTxn, AddOffsetsToTxn, EndTxn, group coordinator lookup). Transport and
    /// connection-setup failures (a broker that resets or refuses connections, a DNS miss, a
    /// connection retired by pool churn) are retried within the max.block.ms budget exactly like
    /// the retriable broker error codes already are. Typed transaction, timeout, broker-version,
    /// authentication and authorization failures propagate. The transport rule itself is the
    /// shared <see cref="TransportFailureClassifier"/>; the consumer join loops differ only in
    /// their typed exclusions, so a client-side routing failure (an unknown broker ID, a metadata
    /// refresh that failed on every broker) is retried here as it is there.
    /// <para>
    /// Deliberately blind to the retry token: a socket can report its failure after the budget
    /// (or the caller) already cancelled, and a filter that then declines lets the raw transport
    /// exception escape instead of the timeout that carries it. The catch always takes the
    /// failure; <see cref="TryPrepareTransportRetryAsync"/> reports a spent budget and rethrows a
    /// cancellation, which the loops already map to the timeout or to the caller's cancellation.
    /// </para>
    /// </summary>
    private bool IsRetriableTransactionTransportFailure(Exception exception)
    {
        return TransportFailureClassifier.IsRetriable(
            exception,
            TransportRetryPolicy.ProducerTransaction,
            ownerDisposed: Volatile.Read(ref _disposed) != 0);
    }

    /// <summary>
    /// A connection retired by pool churn between lease and send throws
    /// <see cref="ObjectDisposedException"/>; only this producer's own disposal makes that terminal.
    /// </summary>
    private bool IsRetiredConnectionFailure(Exception exception)
    {
        return exception is ObjectDisposedException && Volatile.Read(ref _disposed) == 0;
    }

    private enum TransportRetryRecovery
    {
        /// <summary>Back off only; the next attempt repeats its own lookup.</summary>
        None,

        /// <summary>Back off, then re-discover the transaction coordinator.</summary>
        RediscoverCoordinator,

        /// <summary>Back off, then refresh cluster metadata so a broker that left drops out of the candidates.</summary>
        RefreshMetadata
    }

    /// <summary>
    /// The shared recipe for a control-plane transport failure: consume one attempt of the
    /// max.block.ms budget, log, back off, then run the recovery step. Returns false when the
    /// budget is spent; the caller then reports the timeout with the failure as its cause.
    /// </summary>
    private async ValueTask<bool> TryPrepareTransportRetryAsync(
        Exception exception,
        string operation,
        int attempt,
        TransactionRetryBudget retryBudget,
        TransportRetryRecovery recovery,
        CancellationToken retryCancellationToken)
    {
        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
        {
            return false;
        }

        // The failure may have arrived after the budget token or the caller already cancelled;
        // there is no retry to announce then, and the caller's handlers map the cancellation.
        retryCancellationToken.ThrowIfCancellationRequested();

        LogControlPlaneTransportRetry(exception, operation, _options.TransactionalId, attempt + 1, retryDelayMs);
        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
        switch (recovery)
        {
            case TransportRetryRecovery.RediscoverCoordinator:
                await FindTransactionCoordinatorAsync(retryBudget, retryCancellationToken).ConfigureAwait(false);
                break;
            case TransportRetryRecovery.RefreshMetadata:
                await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, retryCancellationToken)
                    .ConfigureAwait(false);
                break;
        }

        return true;
    }

    private async ValueTask<TResponse> SendWithConnectionLeaseAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        int brokerId,
        TRequest request,
        CancellationToken cancellationToken,
        short minimumRequiredVersion = short.MinValue,
        bool captureTransactionFeatures = false,
        bool requireTransactionFeatureMatch = false,
        bool keepPreparedTransaction = false,
        Action? requestWriteStarted = null)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(
            brokerId,
            cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;
        if (captureTransactionFeatures)
        {
            CaptureTransactionFeatures(keepPreparedTransaction);
        }
        else if (requireTransactionFeatureMatch)
        {
            EnsureTransactionFeatureMatch();
        }

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
            KafkaMessageMetadata<TRequest, TResponse>.LowestSupportedVersion,
            KafkaMessageMetadata<TRequest, TResponse>.HighestSupportedVersion);
        if (apiVersion < minimumRequiredVersion)
        {
            throw new BrokerVersionException(
                $"Broker {brokerId} does not support {KafkaMessageMetadata<TRequest, TResponse>.ApiKey} " +
                $"v{minimumRequiredVersion} required by this operation; negotiated v{apiVersion}.");
        }

        if (requestWriteStarted is null)
        {
            // Only this internal poll can resume on the receive loop. It signals senders without
            // resuming application code. Owned connections already carry our telemetry collector.
            if (typeof(TRequest) == typeof(DescribeTransactionsRequest)
                && _ownsInfrastructure
                && connection is IKafkaPipelinedWriteCompletionConnection pipeline)
            {
                PipelinedResponse<TResponse> poll = await pipeline.SendPipelinedAfterWriteAsync<TRequest, TResponse>(
                    request, apiVersion, cancellationToken).ConfigureAwait(false);
                return await poll.AsValueTask().ConfigureAwait(false);
            }

            return await connection.SendWithClientTelemetryAsync<TRequest, TResponse>(
                request,
                apiVersion, _telemetryMetricCollector,
                cancellationToken).ConfigureAwait(false);
        }

        if (connection is not IKafkaRequestWriteObserverConnection writeObserverConnection)
        {
            throw new InvalidOperationException(
                "The transaction coordinator connection cannot report request write start.");
        }

        return await writeObserverConnection.SendWithClientTelemetryAsync<TRequest, TResponse>(
                request,
                apiVersion,
                requestWriteStarted, _telemetryMetricCollector,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void CaptureTransactionFeatures(bool keepPreparedTransaction)
    {
        FinalizedFeatureStatus status = _metadataManager.GetFinalizedFeatureStatus(
            TransactionVersionFeature,
            out short featureVersion);
        if (status != FinalizedFeatureStatus.Present)
        {
            featureVersion = 0;
        }

        _currentTransactionFeatureVersion = featureVersion;
        _currentTransactionUsesTV2 = featureVersion >= 2;
        ThrowIfTwoPhaseCommitUnsupported(keepPreparedTransaction);
    }

    private void RefreshTransactionFeaturesAtBoundary()
    {
        FinalizedFeatureStatus status = _metadataManager.GetFinalizedFeatureStatus(
            TransactionVersionFeature,
            out short featureVersion);
        if (status == FinalizedFeatureStatus.Unavailable)
        {
            return;
        }

        if (status == FinalizedFeatureStatus.Absent)
        {
            featureVersion = 0;
        }

        _currentTransactionFeatureVersion = featureVersion;
        _currentTransactionUsesTV2 = featureVersion >= 2;
        ThrowIfTwoPhaseCommitUnsupported(keepPreparedTransaction: false);
    }

    private void EnsureTransactionFeatureMatch()
    {
        FinalizedFeatureStatus status = _metadataManager.GetFinalizedFeatureStatus(
            TransactionVersionFeature,
            out short featureVersion);
        if (status == FinalizedFeatureStatus.Unavailable)
        {
            return;
        }

        if (status == FinalizedFeatureStatus.Absent)
        {
            featureVersion = 0;
        }

        if (featureVersion != _currentTransactionFeatureVersion)
        {
            MarkTransactionFatal(ErrorCode.UnsupportedVersion);
            throw NewTransactionException(
                ErrorCode.UnsupportedVersion,
                TransactionErrorClassification.Fatal,
                "The coordinator transaction.version changed after producer initialization. " +
                "Close the producer and initialize a new instance before beginning another transaction.");
        }
    }

    private int CalculateRequestRetryBackoff(int zeroBasedAttempt)
    {
        return ExponentialRetryBackoff.CalculateDelayMilliseconds(
            _options.RetryBackoffMs,
            _options.RetryBackoffMaxMs,
            zeroBasedAttempt + 1);
    }

    private TransactionRetryBudget CreateTransactionRetryBudget()
    {
        long startedAtMs = GetTransactionTimestampMilliseconds();
        long deadlineMs = long.MaxValue - startedAtMs > _options.MaxBlockMs
            ? startedAtMs + _options.MaxBlockMs
            : long.MaxValue;
        return new TransactionRetryBudget(startedAtMs, deadlineMs);
    }

    private bool TryGetTransactionRetryDelay(
        int zeroBasedAttempt,
        TransactionRetryBudget retryBudget,
        out int retryDelayMs)
    {
        if (!TryGetTransactionRemainingMilliseconds(retryBudget, out int remainingMs))
        {
            retryDelayMs = 0;
            return false;
        }

        retryDelayMs = (int)Math.Min(CalculateRequestRetryBackoff(zeroBasedAttempt), remainingMs);
        return true;
    }

    private bool TryGetTransactionRemainingMilliseconds(
        TransactionRetryBudget retryBudget,
        out int remainingMs)
    {
        long remaining = retryBudget.DeadlineMs - GetTransactionTimestampMilliseconds();
        if (remaining <= 0)
        {
            remainingMs = 0;
            return false;
        }

        remainingMs = (int)Math.Min(remaining, int.MaxValue);
        return true;
    }

    private CancellationTokenSource CreateTransactionRetryCancellationSource(
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Linked to the shutdown token as well: once disposal stops the send loops there is
        // nothing left to retry for, and a loop bound only by max.block.ms would keep retrying
        // against a producer that is gone for the rest of the budget.
        CancellationToken shutdownToken;
        try
        {
            shutdownToken = _senderCts.Token;
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdownToken);
        long remainingMs = Math.Max(0, retryBudget.DeadlineMs - GetTransactionTimestampMilliseconds());
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));
        return timeoutCts;
    }

    /// <summary>
    /// <see cref="CreateTransactionRetryCancellationSource"/> for a step that ends a transaction and has
    /// not written EndTxn. A token that is already cancelled leaves the transaction abortable, like a
    /// cancellation during the step: the broker may still have it open, so a new one must not begin.
    /// </summary>
    private CancellationTokenSource CreateEndTransactionCancellationSource(
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        try
        {
            return CreateTransactionRetryCancellationSource(retryBudget, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            PreserveEndTransactionTimeoutState(requestInFlight: false);
            throw;
        }
    }

    private Exception CreateTransactionTimeoutException(
        string operation,
        TransactionRetryBudget retryBudget,
        int attempts,
        Exception? innerException = null)
    {
        // The retry token also fires on disposal, which is not a max.block.ms expiry.
        if (Volatile.Read(ref _disposed) != 0 && TryGetTransactionRemainingMilliseconds(retryBudget, out _))
        {
            return new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        long elapsedMs = Math.Max(0, GetTransactionTimestampMilliseconds() - retryBudget.StartedAtMs);
        var configured = TimeSpan.FromMilliseconds(_options.MaxBlockMs);
        string message =
            $"{operation} did not complete within max.block.ms ({_options.MaxBlockMs}ms) after {attempts} attempts.";
        return innerException is null
            ? new KafkaTimeoutException(
                TimeoutKind.Transaction,
                TimeSpan.FromMilliseconds(elapsedMs),
                configured,
                message)
            : new KafkaTimeoutException(
                TimeoutKind.Transaction,
                TimeSpan.FromMilliseconds(elapsedMs),
                configured,
                message,
                innerException);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long GetTransactionTimestampMilliseconds()
    {
        return _transactionTimestampProvider is null
            ? MonotonicClock.GetMilliseconds()
            : _transactionTimestampProvider();
    }

    internal async ValueTask ReinitializeProducerIdAsync(
        CancellationToken cancellationToken,
        bool keepPreparedTransaction = false)
    {
        await ReinitializeProducerIdAsync(
                keepPreparedTransaction,
                CreateTransactionRetryBudget(),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask ReinitializeProducerIdAsync(
        bool keepPreparedTransaction,
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
        {
            throw CreateTransactionTimeoutException("InitProducerId", retryBudget, attempt);
        }

        using CancellationTokenSource timeoutCts = CreateTransactionRetryCancellationSource(retryBudget, cancellationToken);
        CancellationToken retryCancellationToken = timeoutCts.Token;
        bool initProducerIdRequestInFlight = false;
        // An earlier attempt was written and never answered. Sticky across later retriable
        // answers, which say nothing about whether that attempt bumped the epoch.
        bool initProducerIdOutcomeUnknown = false;
        Exception? lastTransportException = null;
        try
        {
            while (true)
            {
                if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
                {
                    break;
                }

                var request = new InitProducerIdRequest
                {
                    TransactionalId = _options.TransactionalId,
                    TransactionTimeoutMs = _options.TransactionTimeoutMs,
                    ProducerId = _producerId,
                    ProducerEpoch = _producerEpoch,
                    EnableTwoPhaseCommit = _options.EnableTwoPhaseCommit,
                    KeepPreparedTransaction = keepPreparedTransaction
                };

                InitProducerIdResponse response;
                try
                {
                    response = await SendWithConnectionLeaseAsync<InitProducerIdRequest, InitProducerIdResponse>(
                            _transactionCoordinatorId,
                            request,
                            retryCancellationToken,
                            minimumRequiredVersion: (_options.EnableTwoPhaseCommit || keepPreparedTransaction)
                                ? (short)6
                                : short.MinValue,
                            captureTransactionFeatures: true,
                            keepPreparedTransaction: keepPreparedTransaction,
                            requestWriteStarted: () => initProducerIdRequestInFlight = true)
                        .ConfigureAwait(false);
                    initProducerIdRequestInFlight = false;
                }
                catch (Exception ex) when (IsRetriableTransactionTransportFailure(ex))
                {
                    // The coordinator reset, refused or dropped the connection. Retrying is safe:
                    // the coordinator accepts InitProducerId from the previous epoch (KIP-360), so a
                    // request that was already written is simply answered again. A written request
                    // stays recorded as unanswered: if the budget runs out before a final answer
                    // arrives, its outcome is ambiguous and is reported as fatal below.
                    initProducerIdOutcomeUnknown |= initProducerIdRequestInFlight;
                    lastTransportException = ex;
                    if (!await TryPrepareTransportRetryAsync(
                            ex,
                            $"InitProducerId on coordinator {_transactionCoordinatorId}",
                            attempt,
                            retryBudget,
                            TransportRetryRecovery.RediscoverCoordinator,
                            retryCancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    attempt++;
                    continue;
                }

                if (response.ErrorCode != ErrorCode.None)
                {
                    TransactionErrorClassification classification = TransactionErrorClassifier.Classify(response.ErrorCode, _currentTransactionUsesTV2);

                    if (classification == TransactionErrorClassification.Retriable)
                    {
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        if (response.ErrorCode == ErrorCode.NotCoordinator)
                        {
                            LogInitProducerIdNotCoordinator(attempt + 1);

                            await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                            await FindTransactionCoordinatorAsync(retryBudget, retryCancellationToken)
                                .ConfigureAwait(false);
                            attempt++;
                            continue;
                        }

                        LogInitProducerIdRetriableError(response.ErrorCode, attempt + 1, retryDelayMs);

                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    // InitProducerId runs before a transaction is active, so abortable errors do not
                    // transition to AbortableError; only fatal errors mark the producer unusable.
                    if (classification == TransactionErrorClassification.Fatal)
                    {
                        MarkTransactionFatal(response.ErrorCode);
                    }

                    // A final answer also settles an earlier unanswered attempt.
                    initProducerIdOutcomeUnknown = false;
                    throw NewTransactionException(response.ErrorCode, classification,
                        $"InitProducerId failed: {response.ErrorCode}");
                }

                initProducerIdOutcomeUnknown = false;
                _transactionHasNoBrokerState = false;
                ApplyTransactionalProducerIdentity(response.ProducerId, response.ProducerEpoch);
                _accumulator.IsTransactional = true;

                _accumulator.ResetSequenceNumbers();
                _preparedTransactionState = response.OngoingTransactionProducerId >= 0
                    && response.OngoingTransactionProducerEpoch >= 0
                        ? new PreparedTransactionState(
                            response.OngoingTransactionProducerId,
                            response.OngoingTransactionProducerEpoch)
                        : PreparedTransactionState.Empty;

                LogTransactionsInitialized(_producerId, _producerEpoch);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested || !timeoutCts.IsCancellationRequested)
            {
                throw;
            }

            throw CreateTransactionTimeoutException(
                "InitProducerId", retryBudget, attempt + 1, lastTransportException);
        }
        finally
        {
            // An InitProducerId request that was written but never answered may have bumped the
            // epoch on the coordinator, so the cached identity is no longer trustworthy. Only a
            // final answer (success or a non-retriable error) clears that; it is still set when
            // the loop ends (timeout, cancellation, or a failed re-discovery) with the outcome unknown.
            if (initProducerIdRequestInFlight || initProducerIdOutcomeUnknown)
            {
                MarkTransactionFatal(ErrorCode.InvalidProducerEpoch);
            }
        }

        throw CreateTransactionTimeoutException(
            "InitProducerId", retryBudget, attempt + 1, lastTransportException);
    }

    private BrokerNode GetCoordinatorLookupBroker(IReadOnlyList<BrokerNode> brokers)
    {
        return brokers[(int)((uint)Volatile.Read(ref _coordinatorLookupCursor) % (uint)brokers.Count)];
    }

    private void AdvanceCoordinatorLookupCursor()
    {
        Interlocked.Increment(ref _coordinatorLookupCursor);
    }

    private async ValueTask FindTransactionCoordinatorAsync(
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
        {
            throw CreateTransactionTimeoutException(
                "FindCoordinator for transaction",
                retryBudget,
                attempt);
        }

        using CancellationTokenSource timeoutCts = CreateTransactionRetryCancellationSource(retryBudget, cancellationToken);
        CancellationToken retryCancellationToken = timeoutCts.Token;
        var request = new FindCoordinatorRequest
        {
            Key = _options.TransactionalId!,
            KeyType = CoordinatorType.Transaction
        };
        Exception? lastTransportException = null;

        try
        {
            while (true)
            {
                if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
                {
                    break;
                }

                IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
                if (brokers.Count == 0)
                {
                    if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                    {
                        break;
                    }

                    await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, retryCancellationToken)
                        .ConfigureAwait(false);
                    await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                // Rotate through the known brokers so one that resets or refuses connections
                // does not receive every attempt while the rest of the cluster is healthy. The
                // rotation continues where the previous lookup left off (see the cursor).
                int brokerId = GetCoordinatorLookupBroker(brokers).NodeId;
                FindCoordinatorResponse response;
                try
                {
                    response = await SendWithConnectionLeaseAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                        brokerId,
                        request,
                        retryCancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRetriableTransactionTransportFailure(ex))
                {
                    lastTransportException = ex;
                    AdvanceCoordinatorLookupCursor();
                    // The rotation already moves the next attempt to another broker; refresh
                    // metadata once per full rotation so a broker that left the cluster drops out.
                    TransportRetryRecovery recovery = (attempt + 1) % brokers.Count == 0
                        ? TransportRetryRecovery.RefreshMetadata
                        : TransportRetryRecovery.None;
                    if (!await TryPrepareTransportRetryAsync(
                            ex,
                            $"FindCoordinator for transaction on broker {brokerId}",
                            attempt,
                            retryBudget,
                            recovery,
                            retryCancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    attempt++;
                    continue;
                }

                if (response.Coordinators.Count == 0)
                {
                    if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                    {
                        break;
                    }

                    AdvanceCoordinatorLookupCursor();
                    await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                Coordinator coordinator = response.Coordinators[0];
                ErrorCode errorCode = coordinator.ErrorCode;

                if (errorCode is ErrorCode.CoordinatorNotAvailable or ErrorCode.NotCoordinator)
                {
                    if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                    {
                        break;
                    }

                    AdvanceCoordinatorLookupCursor();
                    LogTransactionCoordinatorNotAvailable(errorCode, attempt + 1, retryDelayMs);

                    await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                if (errorCode != ErrorCode.None)
                {
                    throw new TransactionException(errorCode,
                        $"FindCoordinator for transaction failed: {errorCode}")
                    {
                        TransactionalId = _options.TransactionalId
                    };
                }

                _transactionCoordinatorId = coordinator.NodeId;
                _connectionPool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);

                LogTransactionCoordinatorFound(_transactionCoordinatorId, _options.TransactionalId);
                return;
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateTransactionTimeoutException(
                "FindCoordinator for transaction",
                retryBudget,
                attempt + 1,
                lastTransportException);
        }

        throw CreateTransactionTimeoutException(
            "FindCoordinator for transaction",
            retryBudget,
            attempt + 1,
            lastTransportException);
    }

    internal async ValueTask AddPartitionsToTransactionAsync(
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        // Group partitions by topic
        var topicPartitions = new Dictionary<string, List<int>>();
        foreach (TopicPartition tp in partitions)
        {
            if (!topicPartitions.TryGetValue(tp.Topic, out List<int>? list))
            {
                list = [];
                topicPartitions[tp.Topic] = list;
            }

            list.Add(tp.Partition);
        }

        var topics = new List<AddPartitionsToTxnTopic>(topicPartitions.Count);
        foreach (KeyValuePair<string, List<int>> kvp in topicPartitions)
        {
            topics.Add(new AddPartitionsToTxnTopic
            {
                Name = kvp.Key,
                Partitions = kvp.Value
            });
        }

        var request = new AddPartitionsToTxnRequest
        {
            TransactionalId = _options.TransactionalId!,
            ProducerId = _producerId,
            ProducerEpoch = _producerEpoch,
            Topics = topics
        };

        TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();
        int attempt = 0;
        using CancellationTokenSource timeoutCts = CreateTransactionRetryCancellationSource(retryBudget, cancellationToken);
        CancellationToken retryCancellationToken = timeoutCts.Token;
        Exception? lastTransportException = null;

        try
        {
            while (true)
            {
                if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
                {
                    break;
                }

                AddPartitionsToTxnResponse response;
                try
                {
                    response = await SendWithConnectionLeaseAsync<AddPartitionsToTxnRequest, AddPartitionsToTxnResponse>(
                            _transactionCoordinatorId,
                            request,
                            retryCancellationToken,
                            requireTransactionFeatureMatch: true)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRetriableTransactionTransportFailure(ex))
                {
                    lastTransportException = ex;
                    if (!await TryPrepareTransportRetryAsync(
                            ex,
                            $"AddPartitionsToTxn on coordinator {_transactionCoordinatorId}",
                            attempt,
                            retryBudget,
                            TransportRetryRecovery.RediscoverCoordinator,
                            retryCancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    attempt++;
                    continue;
                }

                // Act on the most severe partition error. Every code the classifier treats as
                // retriable (including UnknownTopicOrPartition while the coordinator's metadata
                // catches up with a new topic or partition) is retried, never taken as enrollment.
                // OperationNotAttempted only reports that a sibling partition failed, so it names
                // the cause only when no other partition carries one.
                bool tv2 = _currentTransactionUsesTV2;
                bool needsCoordinatorRediscovery = false;
                ErrorCode? partitionError = null;
                TransactionErrorClassification partitionClassification = TransactionErrorClassification.Retriable;
                string? errorContext = null;

                foreach (AddPartitionsToTxnTopicResult topicResult in response.Results)
                {
                    foreach (AddPartitionsToTxnPartitionResult partitionResult in topicResult.Partitions)
                    {
                        ErrorCode errorCode = partitionResult.ErrorCode;
                        if (errorCode == ErrorCode.None)
                        {
                            continue;
                        }

                        needsCoordinatorRediscovery |= errorCode == ErrorCode.NotCoordinator;
                        TransactionErrorClassification classification = TransactionErrorClassifier.Classify(errorCode, tv2);
                        if (partitionError is { } current
                            && (errorCode == ErrorCode.OperationNotAttempted
                                || (current != ErrorCode.OperationNotAttempted
                                    && classification <= partitionClassification)))
                        {
                            continue;
                        }

                        partitionError = errorCode;
                        partitionClassification = classification;
                        errorContext = $"{topicResult.Name}-{partitionResult.PartitionIndex}";
                    }
                }

                // A top-level error (v4+ shape) arrives with no per-partition results, so it must
                // fail enrollment on its own rather than read as an empty, successful result list.
                if (response.ErrorCode != ErrorCode.None)
                {
                    partitionError = response.ErrorCode;
                    needsCoordinatorRediscovery |= response.ErrorCode == ErrorCode.NotCoordinator;
                    partitionClassification = TransactionErrorClassifier.Classify(response.ErrorCode, tv2);
                    errorContext = $"transaction {request.TransactionalId}";
                }

                if (partitionError is not { } failedPartitionError)
                {
                    return; // Success
                }

                // Runs on the BrokerSender background path: transitioning to AbortableError/FatalError
                // here is what makes subsequent ProduceAsync calls fail fast. Returns only for a
                // retriable error.
                string operation = $"AddPartitionsToTxn for {errorContext}";
                ThrowIfNonRetriableTransactionError(
                    failedPartitionError,
                    partitionClassification,
                    operation,
                    $"{operation} failed: {failedPartitionError}");

                if (needsCoordinatorRediscovery)
                {
                    await FindTransactionCoordinatorAsync(retryBudget, retryCancellationToken)
                        .ConfigureAwait(false);
                }

                if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                {
                    break;
                }

                LogAddPartitionsToTxnRetriableError(attempt + 1, retryDelayMs);

                await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                attempt++;
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateTransactionTimeoutException(
                "AddPartitionsToTxn", retryBudget, attempt + 1, lastTransportException);
        }

        throw CreateTransactionTimeoutException(
            "AddPartitionsToTxn", retryBudget, attempt + 1, lastTransportException);
    }

    internal ValueTask EndTransactionAsync(bool committed, CancellationToken cancellationToken)
    {
        return EndTransactionAsync(
            committed,
            _producerId,
            _producerEpoch,
            applyResponseProducerState: true,
            afterRequestWrittenAsync: null,
            CreateTransactionRetryBudget(),
            cancellationToken);
    }

    internal async ValueTask CommitTransactionAsync(
        Func<ValueTask>? afterRequestWrittenAsync,
        CancellationToken cancellationToken)
    {
        TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();
        using (CancellationTokenSource timeoutCts = CreateEndTransactionCancellationSource(retryBudget, cancellationToken))
        {
            try
            {
                await FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                // A produce admitted before the commit began can still be awaiting topic metadata
                // or a serializer, or append while the flush seals. Sent after EndTxn, its record
                // would open a broker transaction the producer does not track. Advancing the
                // generation rejects every such append from here on (TransactionAborted); the
                // second flush sends what appended before that, so it joins this commit. Usually
                // the fast path: nothing appended since the first flush. Commit path only.
                FenceTransactionalAppends();
                await FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                MarkTransactionAbortable(ErrorCode.RequestTimedOut);

                if (cancellationToken.IsCancellationRequested || !timeoutCts.IsCancellationRequested)
                {
                    throw;
                }

                throw CreateTransactionTimeoutException(
                    "Flush before EndTxn (commit)",
                    retryBudget,
                    attempts: 0);
            }
        }

        ThrowIfTransactionFailedDuringFlush("Cannot commit transaction");
        ThrowIfAllWorkFailedBeforeSend("Cannot commit transaction");

        await EndTransactionAsync(
                committed: true,
                _producerId,
                _producerEpoch,
                applyResponseProducerState: true,
                afterRequestWrittenAsync,
                retryBudget,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask AbortTransactionAsync(CancellationToken cancellationToken)
    {
        TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();

        // Until the abort ends, no record commits to the accumulator (produce also refuses in
        // AbortingTransaction), so nothing appended by a produce that raced the abort is sent
        // after EndTxn or joins the next transaction.
        _accumulator.CloseTransactionalAppends();
        try
        {
            await DrainBatchesBeforeAbortAsync(retryBudget, cancellationToken).ConfigureAwait(false);

            // After the drain: until EndTxn is sent the broker cannot have bumped the epoch, so a
            // fence answered while draining is real.
            SetAbortReplacingProducerIdentity(true);
            try
            {
                await EndTransactionAsync(
                        committed: false,
                        _producerId,
                        _producerEpoch,
                        applyResponseProducerState: true,
                        afterRequestWrittenAsync: null,
                        retryBudget,
                        cancellationToken)
                    .ConfigureAwait(false);

                // TV1: broker doesn't return bumped epoch in EndTxn, so fetch it with the
                // same max.block.ms budget. TV2 already returned the bumped identity. An abort that
                // sent no EndTxn keeps the identity: nothing was written with it.
                if (!_currentTransactionUsesTV2 && !_transactionHasNoBrokerState)
                {
                    await ReinitializeProducerIdAfterAbortAsync(
                            keepPreparedTransaction: false,
                            retryBudget,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                SetAbortReplacingProducerIdentity(false);
            }
        }
        finally
        {
            _accumulator.ReopenTransactionalAppends();
        }
    }

    /// <summary>
    /// Marks the window in which an abort replaces the producer identity: the broker bumps the
    /// epoch (TV2 at EndTxn, TV1 at the follow-up InitProducerId) before the producer installs the
    /// new pair, so a produce of the aborted transaction can be fenced under the identity the
    /// producer still holds. The identity being replaced is captured here, and
    /// <see cref="OnTransactionalBatchFailed"/> treats an epoch-scoped rejection of a batch stamped
    /// with exactly that identity as stale while it is set. A batch stamped with the identity the
    /// abort installs is judged normally, so a real fence of it stays fatal; a real fence by
    /// another instance during the abort fails the abort's own EndTxn or InitProducerId, which
    /// makes the producer fatal. Abort path only.
    /// </summary>
    private void SetAbortReplacingProducerIdentity(bool replacing)
    {
        lock (_partitionsInTransactionLock)
        {
            _abortReplacedProducerId = replacing ? Volatile.Read(ref _producerId) : -1;
            _abortReplacedProducerEpoch = replacing ? _producerEpoch : (short)-1;
        }
    }

    /// <summary>
    /// Settles every batch of the aborting transaction before EndTxn(abort), as Java's sender does
    /// (<c>RecordAccumulator.abortUndrainedBatches</c>, then EndTxn only once no batch is
    /// incomplete). Records still in the accumulator (open batches, sealed batches no sender has
    /// drained, appends waiting for buffer memory) fail with
    /// <see cref="ProduceErrorKind.TransactionAborted"/> and are never sent. Left behind, an open
    /// batch keeps the aborted epoch's stamp and takes the next transaction's records with it, and
    /// any leftover batch draws sequence numbers from the counters the new epoch restarts at 0.
    /// Batches already handed to a sender belong to the aborted transaction too; the abort waits
    /// for their answers within the same max.block.ms budget, so the abort marker and the TV2
    /// sequence reset follow them. Nothing has been written to the coordinator if the budget runs
    /// out here, so the transaction stays abortable and the caller aborts again.
    /// The caller has closed the accumulator to appends
    /// (<see cref="RecordAccumulator.CloseTransactionalAppends"/>), so the purge is a barrier: a
    /// produce that passed its state check before the abort began either committed its record
    /// before the purge, which fails it, or has it rejected with the same error.
    /// Abort path only: no per-message cost.
    /// </summary>
    private async ValueTask DrainBatchesBeforeAbortAsync(
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        ProduceException aborted = RecordAccumulator.CreateTransactionAbortedException(
            "The transaction was aborted before this record's batch was sent.");
        _accumulator.Purge(PurgeOptions.Queue, aborted, CompleteInflightEntry);

        if (_accumulator.InFlightBatchCount > 0)
        {
            // Batches a sender holds for a resend (retries, carry-over) have no request
            // outstanding; each sender fails them on its own loop once it sees the accumulator
            // closed. Wake them so a sender waiting out a retry backoff does so now. The wait
            // below then covers only requests genuinely in flight.
            foreach ((_, BrokerSender? sender) in _brokerSenders)
            {
                sender.WakeForTransactionAbort();
            }

            using CancellationTokenSource timeoutCts = CreateEndTransactionCancellationSource(retryBudget, cancellationToken);
            try
            {
                await _accumulator.WaitForInFlightBatchesAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Keeps a fatal state that a batch answered while waiting reported.
                PreserveEndTransactionTimeoutState(requestInFlight: false);
                ThrowIfFatalTransactionError("Cannot abort transaction");

                if (cancellationToken.IsCancellationRequested || !timeoutCts.IsCancellationRequested)
                {
                    throw;
                }

                throw CreateTransactionTimeoutException(
                    "Wait for in-flight batches before EndTxn (abort)",
                    retryBudget,
                    attempts: 0);
            }
        }

        // A batch answered while draining may have fenced the producer.
        ThrowIfFatalTransactionError("Cannot abort transaction");
    }

    private async ValueTask ReinitializeProducerIdAfterAbortAsync(
        bool keepPreparedTransaction,
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReinitializeProducerIdAsync(
                    keepPreparedTransaction,
                    retryBudget,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // EndTxn has already succeeded before this required TV1 epoch refresh starts.
            // Caller cancellation cannot make the cached producer identity safe to reuse.
            MarkTransactionFatal(ErrorCode.InvalidProducerEpoch);

            throw;
        }
    }

    private async ValueTask EndTransactionAsync(
        bool committed,
        long producerId,
        short producerEpoch,
        bool applyResponseProducerState,
        Func<ValueTask>? afterRequestWrittenAsync,
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        int attempt = 0;
        if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
        {
            PreserveEndTransactionTimeoutState(requestInFlight: false);
            throw CreateTransactionTimeoutException(
                $"EndTxn ({(committed ? "commit" : "abort")})",
                retryBudget,
                attempt);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // Cancelled before any EndTxn was written, like a cancellation inside the loop: the
            // transaction stays open on the broker, so the caller must abort it, not reuse it.
            PreserveEndTransactionTimeoutState(requestInFlight: false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (_transactionHasNoBrokerState)
        {
            // No partition or group offsets joined the transaction, so the coordinator has nothing
            // to end and would answer InvalidTxnState to a commit. Java skips the request too
            // (TransactionManager.transactionStarted). Callers flush or drain first, so no batch
            // can still enroll.
            if (!_preparedTransactionState.HasTransaction)
            {
                LogEndTxnSkippedForEmptyTransaction(committed, _options.TransactionalId);
                return;
            }

            // The caller may have saved the prepared state, which is only the producer ID and epoch.
            // Keeping that identity would give the next prepared transaction an equal state, and a
            // replayed decision for this one would end that one. An abort is the one EndTxn the
            // coordinator accepts without a transaction, and it bumps the epoch (two-phase commit
            // implies TV2). Nothing was written, so abort and commit have the same outcome.
            // FinalizeCompletedTransactionState makes a repeated abort after a failure do the same.
            committed = false;
        }

        using CancellationTokenSource timeoutCts = CreateEndTransactionCancellationSource(retryBudget, cancellationToken);
        CancellationToken retryCancellationToken = timeoutCts.Token;
        bool endTxnRequestInFlight = false;
        // An earlier attempt was written and its connection dropped before the answer. Sticky:
        // a later retriable answer says nothing about that attempt, which the coordinator may
        // have applied. Only a final answer (success or a non-retriable error) settles it.
        bool endTxnOutcomeUnknown = false;
        bool afterRequestWrittenCallbackFaulted = false;
        Exception? lastTransportException = null;
        try
        {
            while (true)
            {
                if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
                {
                    break;
                }

                var request = new EndTxnRequest
                {
                    TransactionalId = _options.TransactionalId!,
                    ProducerId = producerId,
                    ProducerEpoch = producerEpoch,
                    Committed = committed
                };

                EndTxnResponse response;
                try
                {
                    using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(
                        _transactionCoordinatorId,
                        retryCancellationToken).ConfigureAwait(false);
                    IKafkaConnection connection = connectionLease.Connection;
                    EnsureTransactionFeatureMatch();
                    short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                        connection,
                        ApiKey.EndTxn,
                        EndTxnRequest.LowestSupportedVersion,
                        EndTxnRequest.HighestSupportedVersion);
                    if (connection is not IKafkaRequestWriteObserverConnection writeObserverConnection)
                    {
                        throw new InvalidOperationException(
                            "The transaction coordinator connection cannot report request write start.");
                    }

                    if (afterRequestWrittenAsync is null)
                    {
                        response = await writeObserverConnection
                            .SendWithClientTelemetryAsync<EndTxnRequest, EndTxnResponse>(
                                request,
                                apiVersion,
                                () => endTxnRequestInFlight = true, _telemetryMetricCollector,
                                retryCancellationToken)
                            .ConfigureAwait(false);
                        endTxnRequestInFlight = false;
                    }
                    else
                    {
                        PipelinedResponse<EndTxnResponse> responseTask = await writeObserverConnection
                            .SendPipelinedWithClientTelemetryAsync<EndTxnRequest, EndTxnResponse>(
                                request,
                                apiVersion,
                                () => endTxnRequestInFlight = true, _telemetryMetricCollector,
                                retryCancellationToken)
                            .ConfigureAwait(false);
                        bool responseConsumptionStarted = false;
                        try
                        {
                            Func<ValueTask> requestWrittenCallback = afterRequestWrittenAsync;
                            afterRequestWrittenAsync = null;
                            try
                            {
                                await requestWrittenCallback().ConfigureAwait(false);
                            }
                            catch
                            {
                                // A caller callback failure is never a transport failure to retry.
                                afterRequestWrittenCallbackFaulted = true;
                                throw;
                            }

                            ValueTask<EndTxnResponse> responseValueTask = responseTask.AsValueTask();
                            responseConsumptionStarted = true;
                            response = await responseValueTask.ConfigureAwait(false);
                            endTxnRequestInFlight = false;
                        }
                        finally
                        {
                            if (!responseConsumptionStarted)
                            {
                                responseTask.Abandon();
                            }
                        }
                    }
                }
                catch (Exception ex) when (!afterRequestWrittenCallbackFaulted
                    && IsRetriableTransactionTransportFailure(ex))
                {
                    // The coordinator reset, refused or dropped the connection. Retrying EndTxn is
                    // safe: a coordinator that already completed the transaction answers a repeat
                    // with the same result (and the bumped identity under TV2). A request that was
                    // written stays recorded as unanswered so an exhausted budget is reported as
                    // fatal, matching the timeout path.
                    endTxnOutcomeUnknown |= endTxnRequestInFlight;
                    lastTransportException = ex;
                    if (!await TryPrepareTransportRetryAsync(
                            ex,
                            $"EndTxn ({(committed ? "commit" : "abort")}) on coordinator {_transactionCoordinatorId}",
                            attempt,
                            retryBudget,
                            TransportRetryRecovery.RediscoverCoordinator,
                            retryCancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    attempt++;
                    continue;
                }

                if (response.ErrorCode == ErrorCode.None)
                {
                    // TV2 (v5+): broker returns bumped ProducerId/Epoch in EndTxn response.
                    // Apply them so the next transaction uses the new identity without
                    // a separate InitProducerId round-trip.
                    // Safe without _epochBumpLock, and restarting every partition at sequence 0
                    // is correct: EndTxn(commit) runs after FlushAsync and EndTxn(abort) after
                    // DrainBatchesBeforeAbortAsync, so no batch of the ended transaction is left
                    // to draw a sequence or carry the old epoch. A prepared transaction was
                    // flushed by PrepareAsync and refuses produce.
                    if (applyResponseProducerState && _currentTransactionUsesTV2 && response.ProducerId >= 0)
                    {
                        ApplyTransactionalProducerIdentity(response.ProducerId, response.ProducerEpoch);
                        _accumulator.ResetSequenceNumbers();
                    }

                    if (_currentTransactionUsesTV2)
                    {
                        StartPreviousTransactionCompletionWait();
                    }

                    return;
                }

                // A final answer from the coordinator also settles an earlier unanswered attempt;
                // a retriable one does not.
                if (TransactionErrorClassifier.Classify(response.ErrorCode, _currentTransactionUsesTV2)
                    != TransactionErrorClassification.Retriable)
                {
                    endTxnOutcomeUnknown = false;
                }

                // Fatal or abortable errors transition state and throw the matching typed exception;
                // this returns only for retriable errors, which are handled with backoff below.
                ThrowIfNonRetriableTransactionError(response.ErrorCode,
                    $"EndTxn ({(committed ? "commit" : "abort")})", _currentTransactionUsesTV2);

                if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                {
                    break;
                }

                if (response.ErrorCode == ErrorCode.NotCoordinator)
                {
                    LogEndTxnNotCoordinator(attempt + 1);
                    await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                    await FindTransactionCoordinatorAsync(retryBudget, retryCancellationToken)
                        .ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                LogEndTxnRetriableError(response.ErrorCode, attempt + 1, retryDelayMs);
                await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                attempt++;
                continue;
            }
        }
        catch (OperationCanceledException)
        {
            PreserveEndTransactionTimeoutState(endTxnRequestInFlight || endTxnOutcomeUnknown);

            if (cancellationToken.IsCancellationRequested || !timeoutCts.IsCancellationRequested)
            {
                throw;
            }

            throw CreateTransactionTimeoutException(
                $"EndTxn ({(committed ? "commit" : "abort")})",
                retryBudget,
                attempt + 1,
                lastTransportException);
        }
        catch (KafkaTimeoutException)
        {
            // Coordinator re-discovery inside the loop exhausted the shared budget.
            PreserveEndTransactionTimeoutState(endTxnRequestInFlight || endTxnOutcomeUnknown);
            throw;
        }
        catch (Exception) when ((endTxnRequestInFlight || endTxnOutcomeUnknown)
            && _transactionState != TransactionState.FatalError)
        {
            // Any other exit with a written request still unanswered (a re-discovery that failed
            // for a non-retriable reason, an authentication failure on the new coordinator, the
            // caller's after-write callback) leaves the outcome just as unknown as a timeout
            // does. Without this the callers' finally blocks return the producer to Ready and a
            // new transaction could begin while the broker may still complete this one.
            PreserveEndTransactionTimeoutState(requestInFlight: true);
            throw;
        }

        // A retriable response answers only its own attempt; an earlier request that was
        // written and never answered keeps the ambiguous outcome, which is preserved as fatal.
        PreserveEndTransactionTimeoutState(endTxnRequestInFlight || endTxnOutcomeUnknown);
        throw CreateTransactionTimeoutException(
            $"EndTxn ({(committed ? "commit" : "abort")})",
            retryBudget,
            attempt + 1,
            lastTransportException);
    }

    private void PreserveEndTransactionTimeoutState(bool requestInFlight)
    {
        if (!requestInFlight)
        {
            MarkTransactionAbortable(ErrorCode.RequestTimedOut);
            return;
        }

        MarkTransactionFatal(ErrorCode.RequestTimedOut);
    }

    internal ValueTask SendOffsetsToTransactionInternalAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        string consumerGroupId,
        CancellationToken cancellationToken)
    {
        return SendOffsetsToTransactionInternalAsync(
            offsets,
            consumerGroupId,
            generationIdOrMemberEpoch: -1,
            memberId: string.Empty,
            groupInstanceId: null,
            cancellationToken);
    }

    internal ValueTask SendOffsetsToTransactionInternalAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        ConsumerGroupMetadata consumerGroupMetadata,
        CancellationToken cancellationToken)
    {
        return SendOffsetsToTransactionInternalAsync(
            offsets,
            consumerGroupMetadata.GroupId,
            consumerGroupMetadata.GenerationId,
            consumerGroupMetadata.MemberId,
            consumerGroupMetadata.GroupInstanceId,
            cancellationToken);
    }

    private async ValueTask SendOffsetsToTransactionInternalAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        string consumerGroupId,
        int generationIdOrMemberEpoch,
        string memberId,
        string? groupInstanceId,
        CancellationToken cancellationToken)
    {
        // Each path is retried as a unit. TV1 uses AddOffsetsToTxn -> FindCoordinator ->
        // TxnOffsetCommit v4. TV2 discovers the group coordinator first, then uses v5 or v6
        // to enroll offsets implicitly when that exact connection supports it. V6 uses
        // request-local topic IDs; a connection capped at v4 retains explicit enrollment.
        TransactionRetryBudget retryBudget = CreateTransactionRetryBudget();
        int transactionalGeneration = ReadAdmissionTransactionalGeneration();
        bool tv2 = _currentTransactionUsesTV2;
        int attempt = 0;
        Exception? lastTransportException = null;

        // Before the cancellation check: offsets refused by a token that is already cancelled are lost,
        // so they count as attempted work, like a cancelled produce.
        Dictionary<string, List<TxnOffsetCommitRequestPartition>> topicOffsets =
            MaterializeTransactionOffsets(offsets, transactionalGeneration);

        using CancellationTokenSource timeoutCts = CreateTransactionRetryCancellationSource(retryBudget, cancellationToken);
        CancellationToken retryCancellationToken = timeoutCts.Token;

        // Nothing to enroll, as in Java. A broker does not add the group to the transaction for
        // an empty TxnOffsetCommit, so sending one would leave EndTxn without a transaction.
        if (topicOffsets.Count == 0)
        {
            return;
        }

        try
        {
            while (true)
            {
                if (!TryGetTransactionRemainingMilliseconds(retryBudget, out _))
                {
                    break;
                }

                bool lookupInProgress = false;
                try
                {
                    // TV1 always performs explicit offset enrollment before coordinator discovery.
                    if (!tv2)
                    {
                        ErrorCode addOffsetsError = await SendAddOffsetsToTransactionAsync(
                                consumerGroupId,
                                retryBudget,
                                retryCancellationToken)
                            .ConfigureAwait(false);
                        if (addOffsetsError != ErrorCode.None)
                        {
                            if (await PrepareAddOffsetsRetryAsync(
                                    addOffsetsError,
                                    attempt,
                                    retryBudget,
                                    tv2,
                                    retryCancellationToken)
                                .ConfigureAwait(false))
                            {
                                attempt++;
                                continue;
                            }

                            break;
                        }
                    }

                    // Find the group coordinator. This remains uncached so NotCoordinator retries
                    // refresh only the affected group coordinator information.
                    IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
                    if (brokers.Count == 0)
                    {
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, retryCancellationToken)
                            .ConfigureAwait(false);
                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    var findCoordRequest = new FindCoordinatorRequest
                    {
                        Key = consumerGroupId,
                        KeyType = CoordinatorType.Group
                    };

                    // Rotate through the known brokers so a transport failure on one does not
                    // pin every attempt to it; the cursor is shared with the transaction
                    // coordinator lookup and advanced by the attempt-level catch below.
                    lookupInProgress = true;
                    FindCoordinatorResponse findCoordResponse = await SendWithConnectionLeaseAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                            GetCoordinatorLookupBroker(brokers).NodeId,
                            findCoordRequest,
                            retryCancellationToken)
                        .ConfigureAwait(false);
                    lookupInProgress = false;

                    if (findCoordResponse.Coordinators.Count == 0)
                    {
                        // Treat an empty coordinator set as transiently unavailable and retry.
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        AdvanceCoordinatorLookupCursor();
                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    Coordinator coord = findCoordResponse.Coordinators[0];
                    if (coord.ErrorCode != ErrorCode.None)
                    {
                        ThrowIfNonRetriableTransactionError(coord.ErrorCode,
                            $"FindCoordinator for consumer group '{consumerGroupId}'", tv2);
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        AdvanceCoordinatorLookupCursor();
                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    // After the error check: an error response names node -1 with an empty host.
                    _connectionPool.RegisterBroker(coord.NodeId, coord.Host, coord.Port);

                    using KafkaConnectionLease coordinatorLease = await _connectionPool.LeaseConnectionAsync(
                        coord.NodeId,
                        retryCancellationToken).ConfigureAwait(false);
                    EnsureTransactionFeatureMatch();
                    IKafkaConnection coordinatorConnection = coordinatorLease.Connection;
                    short highestAllowedVersion = tv2
                        ? TxnOffsetCommitRequest.HighestSupportedVersion
                        : (short)4;
                    short txnOffsetCommitVersion = _metadataManager.GetNegotiatedApiVersion(
                        coordinatorConnection,
                        ApiKey.TxnOffsetCommit,
                        TxnOffsetCommitRequest.LowestSupportedVersion,
                        highestAllowedVersion);

                    if (tv2 && txnOffsetCommitVersion < 5)
                    {
                        ErrorCode addOffsetsError = await SendAddOffsetsToTransactionAsync(
                                consumerGroupId,
                                retryBudget,
                                retryCancellationToken)
                            .ConfigureAwait(false);
                        if (addOffsetsError != ErrorCode.None)
                        {
                            if (await PrepareAddOffsetsRetryAsync(
                                    addOffsetsError,
                                    attempt,
                                    retryBudget,
                                    tv2,
                                    retryCancellationToken)
                                .ConfigureAwait(false))
                            {
                                attempt++;
                                continue;
                            }

                            break;
                        }
                    }

                    OffsetTopicIdRequestMap? topicIdMap = null;
                    List<TxnOffsetCommitRequestTopic> txnTopics;
                    if (txnOffsetCommitVersion >= TxnOffsetCommitRequest.TopicIdVersion)
                    {
                        (txnTopics, topicIdMap) = await BuildTxnOffsetCommitTopicsAsync(
                                topicOffsets,
                                retryCancellationToken)
                            .ConfigureAwait(false);
                        if (topicIdMap is null)
                        {
                            txnOffsetCommitVersion = TxnOffsetCommitRequest.TopicIdVersion - 1;
                        }
                    }
                    else
                    {
                        txnTopics = BuildTxnOffsetCommitTopics(topicOffsets, topicIdMap: null);
                    }

                    var txnOffsetCommitRequest = new TxnOffsetCommitRequest
                    {
                        TransactionalId = _options.TransactionalId!,
                        GroupId = consumerGroupId,
                        ProducerId = _producerId,
                        ProducerEpoch = _producerEpoch,
                        GenerationIdOrMemberEpoch = generationIdOrMemberEpoch,
                        MemberId = memberId,
                        GroupInstanceId = groupInstanceId,
                        Topics = txnTopics
                    };

                    _transactionHasNoBrokerState = false;

                    // A transport failure here is handled by the attempt-level catch below.
                    TxnOffsetCommitResponse txnOffsetCommitResponse = await coordinatorConnection
                        .SendWithClientTelemetryAsync<TxnOffsetCommitRequest, TxnOffsetCommitResponse>(
                            txnOffsetCommitRequest,
                            txnOffsetCommitVersion, _telemetryMetricCollector,
                            retryCancellationToken)
                        .ConfigureAwait(false);
                    lastTransportException = null;

                    // Every partition is examined and the most severe error wins, so a retriable
                    // error on one partition cannot hide an abortable or fatal one on another.
                    // A topic ID that no longer maps is retriable in the same way: it is recorded
                    // and retried only when no partition reports an abortable or fatal error.
                    ErrorCode? commitError = null;
                    TransactionErrorClassification commitClassification = TransactionErrorClassification.Retriable;
                    bool commitRequiresMetadataRefresh = false;
                    string? commitContext = null;
                    Exception? topicMismatch = null;
                    ClusterMetadataSnapshot? responseSnapshot = topicIdMap?.CaptureResponseSnapshot();
                    foreach (TxnOffsetCommitResponseTopic topicResult in txnOffsetCommitResponse.Topics)
                    {
                        string topicName;
                        if (topicIdMap is null)
                        {
                            topicName = topicResult.Name;
                        }
                        else
                        {
                            try
                            {
                                topicName = topicIdMap.MatchResponseTopic(
                                    topicResult.TopicId,
                                    responseSnapshot!,
                                    "TxnOffsetCommit",
                                    responseMismatchIsRetriable: true);
                            }
                            catch (Exception ex) when (!retryCancellationToken.IsCancellationRequested
                                && RetryHelper.IsRetriableRequestFailure(ex))
                            {
                                topicMismatch ??= ex;
                                topicName = topicResult.TopicId.ToString();
                            }
                        }

                        foreach (TxnOffsetCommitResponsePartition partitionResult in topicResult.Partitions)
                        {
                            ErrorCode partitionError = partitionResult.ErrorCode;
                            if (partitionError == ErrorCode.None)
                            {
                                continue;
                            }

                            commitRequiresMetadataRefresh |= partitionError.RequiresMetadataRefresh();
                            TransactionErrorClassification classification = TransactionErrorClassifier.ClassifyTxnOffsetCommit(partitionError, tv2);
                            if (commitError.HasValue && classification <= commitClassification)
                            {
                                continue;
                            }

                            commitError = partitionError;
                            commitClassification = classification;
                            commitContext = $"TxnOffsetCommit for {topicName}-{partitionResult.PartitionIndex}";
                        }
                    }

                    if (topicMismatch is not null
                        && commitClassification == TransactionErrorClassification.Retriable)
                    {
                        lastTransportException = topicMismatch;
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        await RefreshTopicMetadataForRetryAsync(topicOffsets.Keys, retryCancellationToken)
                            .ConfigureAwait(false);
                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    if (commitError.HasValue)
                    {
                        ErrorCode errorCode = commitError.Value;
                        ThrowIfNonRetriableTransactionError(
                            errorCode,
                            commitClassification,
                            commitContext!,
                            TransactionErrorClassifier.IsConsumerGroupMismatch(errorCode)
                                ? $"{commitContext} failed: {errorCode}. The consumer group metadata the offsets " +
                                  "were sent with is no longer current, typically after a rebalance. Abort the " +
                                  "transaction and continue with the consumer's current group metadata."
                                : $"{commitContext} failed: {errorCode}");
                        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
                        {
                            break;
                        }

                        if (commitRequiresMetadataRefresh)
                        {
                            await RefreshTopicMetadataForRetryAsync(topicOffsets.Keys, retryCancellationToken)
                                .ConfigureAwait(false);
                        }

                        await Task.Delay(retryDelayMs, retryCancellationToken).ConfigureAwait(false);
                        attempt++;
                        continue;
                    }

                    return;
                }
                catch (Exception ex) when (IsRetriableTransactionTransportFailure(ex))
                {
                    // The group coordinator lookup, its connection lease, or a request write failed
                    // at the transport level. The next attempt looks the group coordinator up again;
                    // a failed AddOffsetsToTxn already re-discovered the transaction coordinator.
                    lastTransportException = ex;
                    if (lookupInProgress)
                    {
                        AdvanceCoordinatorLookupCursor();
                    }

                    if (!await TryPrepareTransportRetryAsync(
                            ex,
                            $"SendOffsetsToTransaction for group '{consumerGroupId}'",
                            attempt,
                            retryBudget,
                            TransportRetryRecovery.None,
                            retryCancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    attempt++;
                }
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateTransactionTimeoutException(
                "SendOffsetsToTransaction",
                retryBudget,
                attempt + 1,
                lastTransportException);
        }

        throw CreateTransactionTimeoutException(
            "SendOffsetsToTransaction",
            retryBudget,
            attempt + 1,
            lastTransportException);
    }

    /// <summary>
    /// Groups the offsets by topic, once, so a lost response can retry safely even when the caller
    /// supplied a single-use enumerable. Records the attempt unless the enumerable is empty.
    /// </summary>
    private Dictionary<string, List<TxnOffsetCommitRequestPartition>> MaterializeTransactionOffsets(
        IEnumerable<TopicPartitionOffset> offsets,
        int transactionalGeneration)
    {
        var topicOffsets = new Dictionary<string, List<TxnOffsetCommitRequestPartition>>();
        try
        {
            foreach (TopicPartitionOffset offset in offsets)
            {
                // A broker accepts a negative offset, and the commit then removes the group's committed offset.
                TopicPartitionOffsetValidator.Validate(offset, nameof(offsets));
                if (!topicOffsets.TryGetValue(offset.Topic, out List<TxnOffsetCommitRequestPartition>? list))
                {
                    list = [];
                    topicOffsets[offset.Topic] = list;
                }

                list.Add(new TxnOffsetCommitRequestPartition
                {
                    PartitionIndex = offset.Partition,
                    CommittedOffset = offset.Offset,
                    CommittedLeaderEpoch = offset.LeaderEpoch,
                    CommittedMetadata = offset.Metadata
                });
            }
        }
        catch
        {
            // The enumerable failed or had an invalid offset, so its offsets are lost: the transaction is not empty.
            MarkTransactionWorkAttempted(transactionalGeneration);
            throw;
        }

        if (topicOffsets.Count > 0)
        {
            MarkTransactionWorkAttempted(transactionalGeneration);
        }

        return topicOffsets;
    }

    /// <summary>
    /// Topic-scoped counterpart of <see cref="RetryHelper.RefreshMetadataForRetryAsync"/>: the
    /// refresh between TxnOffsetCommit retries is best-effort, so a refresh that fails on every
    /// broker leaves the commit's own typed outcome (or the max.block.ms timeout) as the result
    /// instead of surfacing the metadata manager's unclassified InvalidOperationException.
    /// Cancellation and fatal failures (authentication, authorization, broker version) propagate.
    /// </summary>
    private async ValueTask RefreshTopicMetadataForRetryAsync(
        IEnumerable<string> topics,
        CancellationToken cancellationToken)
    {
        try
        {
            await _metadataManager.RefreshMetadataAsync(topics, forceRefresh: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogTransactionMetadataRefreshFailed(ex, _options.TransactionalId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && RetryHelper.IsRetriableRequestFailure(ex))
        {
            LogTransactionMetadataRefreshFailed(ex, _options.TransactionalId);
        }
    }

    private async ValueTask<(List<TxnOffsetCommitRequestTopic> Topics, OffsetTopicIdRequestMap? TopicIdMap)>
        BuildTxnOffsetCommitTopicsAsync(
            Dictionary<string, List<TxnOffsetCommitRequestPartition>> topicOffsets,
            CancellationToken cancellationToken)
    {
        bool requiresRefresh = topicOffsets.Keys.Any(topicName =>
        {
            TopicInfo? topic = _metadataManager.Metadata.GetTopic(topicName);
            return topic is null || topic.TopicId == Guid.Empty;
        });

        if (requiresRefresh)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.MaxBlockMs);
            try
            {
                await _metadataManager.RefreshMetadataAsync(
                        topicOffsets.Keys,
                        forceRefresh: true,
                        timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (BuildTxnOffsetCommitTopics(topicOffsets, topicIdMap: null), null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && RetryHelper.IsRetriableRequestFailure(ex))
            {
                return (BuildTxnOffsetCommitTopics(topicOffsets, topicIdMap: null), null);
            }
        }

        var topicIdMap = new OffsetTopicIdRequestMap(_metadataManager.Metadata, topicOffsets.Count);
        try
        {
            return (BuildTxnOffsetCommitTopics(topicOffsets, topicIdMap), topicIdMap);
        }
        catch (KafkaException exception) when (exception.ErrorCode == ErrorCode.UnknownTopicId)
        {
            return (BuildTxnOffsetCommitTopics(topicOffsets, topicIdMap: null), null);
        }
    }

    private static List<TxnOffsetCommitRequestTopic> BuildTxnOffsetCommitTopics(
        Dictionary<string, List<TxnOffsetCommitRequestPartition>> topicOffsets,
        OffsetTopicIdRequestMap? topicIdMap)
    {
        var topics = new List<TxnOffsetCommitRequestTopic>(topicOffsets.Count);
        foreach ((string? topicName, List<TxnOffsetCommitRequestPartition>? partitions) in topicOffsets)
        {
            topics.Add(new TxnOffsetCommitRequestTopic
            {
                Name = topicName,
                TopicId = topicIdMap?.AddTopic(topicName, "TxnOffsetCommit") ?? Guid.Empty,
                Partitions = partitions
            });
        }

        return topics;
    }

    private async ValueTask<ErrorCode> SendAddOffsetsToTransactionAsync(
        string consumerGroupId,
        TransactionRetryBudget retryBudget,
        CancellationToken cancellationToken)
    {
        var request = new AddOffsetsToTxnRequest
        {
            TransactionalId = _options.TransactionalId!,
            ProducerId = _producerId,
            ProducerEpoch = _producerEpoch,
            GroupId = consumerGroupId
        };

        _transactionHasNoBrokerState = false;
        try
        {
            AddOffsetsToTxnResponse response = await SendWithConnectionLeaseAsync<AddOffsetsToTxnRequest, AddOffsetsToTxnResponse>(
                    _transactionCoordinatorId,
                    request,
                    cancellationToken,
                    requireTransactionFeatureMatch: true)
                .ConfigureAwait(false);
            return response.ErrorCode;
        }
        catch (Exception ex) when (IsRetriableTransactionTransportFailure(ex))
        {
            // Re-discover the transaction coordinator here, where the failed target is known;
            // the caller's loop owns the backoff and the deadline and retries the whole path.
            // Once the token has fired there is nothing to re-discover for: the rethrown failure
            // reaches the caller's loop, which reports the timeout (or the cancellation) with it.
            LogAddOffsetsToTxnCoordinatorUnreachable(ex, _transactionCoordinatorId, _options.TransactionalId);
            if (!cancellationToken.IsCancellationRequested)
            {
                await FindTransactionCoordinatorAsync(retryBudget, cancellationToken).ConfigureAwait(false);
            }

            throw;
        }
    }

    private async ValueTask<bool> PrepareAddOffsetsRetryAsync(
        ErrorCode errorCode,
        int attempt,
        TransactionRetryBudget retryBudget,
        bool tv2,
        CancellationToken cancellationToken)
    {
        ThrowIfNonRetriableTransactionError(errorCode, "AddOffsetsToTxn", tv2);
        if (!TryGetTransactionRetryDelay(attempt, retryBudget, out int retryDelayMs))
        {
            return false;
        }

        if (errorCode == ErrorCode.NotCoordinator)
        {
            await FindTransactionCoordinatorAsync(retryBudget, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private readonly record struct TransactionRetryBudget(long StartedAtMs, long DeadlineMs);

    /// <inheritdoc />
    public ITopicProducer<TKey, TValue> ForTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        return new TopicProducer<TKey, TValue>(this, topic, ownsProducer: false);
    }

    ProducerDeliveryDiagnosticsSnapshot IProducerDiagnostics.GetDeliveryDiagnosticsSnapshot()
    {
        ProducerDeliveryDiagnosticsSnapshot snapshot = _accumulator.GetDeliveryDiagnosticsSnapshot();
        if (snapshot.DiagnosticsEnabled)
        {
            snapshot.ConnectionReapEvents.AddRange(
                ((IConnectionPoolDiagnostics)_connectionPool).GetConnectionReapDiagnosticsSnapshot());
        }

        return snapshot;
    }

    void IProducerDiagnostics.ResetProduceRequestDiagnostics()
    {
        _accumulator.ResetProduceRequestDiagnostics();
    }

    int IProducerDiagnostics.MaxObservedBrokerThrottleTimeMs =>
        _connectionPool is IConnectionPoolDiagnostics diagnostics
            ? diagnostics.GetMaxObservedBrokerThrottleTimeMs()
            : _telemetryMetricCollector.MaxObservedBrokerThrottleTimeMs;

    private async Task SenderLoopAsync(CancellationToken cancellationToken)
    {
        // PER-BROKER SENDER ARCHITECTURE: Each broker gets a dedicated BrokerSender with its own
        // channel and single-threaded send loop. This guarantees wire-order for same-partition
        // requests. Retry-safe record ordering requires idempotence (sequence numbers + epoch);
        // non-idempotent pipelining accepts Kafka's documented retry-reordering trade-off.
        //
        // Ready → Drain → Distribute loop:
        // 1. Ready() checks which brokers have sendable data (sealed batches in partition deques)
        // 2. Drain() pulls one batch per partition for each ready broker
        // 3. Distribute routes pre-drained batch lists to BrokerSenders
        // 4. WaitForWakeupAsync() sleeps until a new batch is sealed or a response arrives

        using var refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task unknownLeaderRefresh = Task.CompletedTask;

        try
        {
            // Register shutdown token once — persists for the lifetime of the sender loop.
            // The wakeup signal uses this for zero-allocation cancellation detection.
            _accumulator.RegisterWakeupShutdownToken(cancellationToken);

            // Allocate collections once and reuse across iterations to avoid per-iteration allocations
            var readyNodes = new HashSet<int>();
            HashSet<string>? missingLeaderTopics = _metadataManager.ProducerTopicIdleMs.HasValue || _sharedTopics is not null
                ? new(StringComparer.Ordinal)
                : null;
            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();

            while (!cancellationToken.IsCancellationRequested)
            {
                if (Volatile.Read(ref _hasRerouteBarriers) != 0)
                {
                    Volatile.Write(ref _hasRerouteBarriers, 0);
                    while (_rerouteBarriers.TryDequeue(out BrokerSender? sender))
                    {
                        sender.PublishRerouteBarrier();
                    }
                }

                // 1. Check which brokers have sendable data
                readyNodes.Clear();
                (int nextCheckDelayMs, bool unknownLeadersExist) = _accumulator.Ready(
                    _metadataManager, readyNodes, missingLeaderTopics);

                if (readyNodes.Count > 0)
                {
                    try
                    {
                        // 2. Drain one batch per partition for each ready broker
                        _accumulator.Drain(
                            _metadataManager,
                            readyNodes,
                            _options.MaxRequestSize > 0 ? _options.MaxRequestSize : 1048576,
                            drainResult,
                            batchListPool);

                        // 3. Distribute pre-drained batch lists to broker senders.
                        // Use bulk enqueue so all batches for a broker are written to the
                        // event channel in a tight loop without yielding. This ensures the
                        // BrokerSender's send loop sees all batches when it coalesces,
                        // reducing per-request overhead in multi-broker setups.
                        foreach ((int brokerId, List<ReadyBatch>? batchList) in drainResult)
                        {
                            if (batchList.Count == 0)
                            {
                                continue;
                            }

                            // Complete delivery task for each batch
                            for (int i = 0; i < batchList.Count; i++)
                            {
                                batchList[i].CompleteDelivery();
                                if (_options.EnableDeliveryDiagnostics)
                                {
                                    batchList[i].AppendDiag('Q');
                                }
                            }

                            try
                            {
                                BrokerSender brokerSender = GetOrCreateBrokerSender(brokerId);
                                brokerSender.EnqueueBulk(batchList);
                            }
                            catch (Exception ex)
                            {
                                // Fail all batches in this batch list.
                                // Note: if EnqueueBulk hit a completed channel, it already failed
                                // remaining batches via FailEnqueuedBatch — but batch.Fail() is
                                // idempotent (guarded by Interlocked.Exchange), so double-fail is safe.
                                for (int i = 0; i < batchList.Count; i++)
                                {
                                    FailAndCleanupBatch(batchList[i], ex);
                                }
                            }
                        }
                    }
                    finally
                    {
                        // Return batch lists to pool for reuse (including on cancellation paths)
                        foreach ((_, List<ReadyBatch>? batchList) in drainResult)
                        {
                            batchList.Clear();
                            batchListPool.Push(batchList);
                        }

                        drainResult.Clear();
                    }
                }

                // 4. If batches exist for partitions with unknown leaders, trigger metadata refresh.
                // This handles partition expansion: producer cached 2-partition metadata but
                // topic now has 4 partitions. Without refresh, those batches sit in deque forever.
                // Matches Java's RecordAccumulator.ready() unknownLeadersExist behavior.
                // The loop does not wait for the refresh: an unresponsive broker must not delay the
                // delivery timeout that Ready() enforces. At most one refresh runs at a time.
                if (unknownLeadersExist)
                {
                    if (unknownLeaderRefresh.IsCompleted)
                    {
                        // A long-running serializer can append after its topic expired. Include
                        // the batch's actual topic even if it left the metadata snapshot.
                        string[]? topics = missingLeaderTopics is { Count: > 0 } ? [.. missingLeaderTopics] : null;
                        unknownLeaderRefresh = RefreshUnknownLeadersAsync(topics, refreshCancellation.Token);
                    }

                    missingLeaderTopics?.Clear();
                }

                // 5. Exit after close when all work is done.
                // Closed is set at the start of CloseAsync, but FlushAsync (called within
                // CloseAsync) waits for its in-flight batches to leave the pipeline. We must
                // keep the sender alive until FlushAsync completes by checking in-flight batches too.
                if (_accumulator.Closed && readyNodes.Count == 0 && !_accumulator.HasPendingWork())
                {
                    break;
                }

                // 6. Wait for wakeup signal (new batch sealed, response complete, or timeout)
                try
                {
                    await _accumulator.WaitForWakeupAsync(
                        readyNodes.Count > 0 ? 0 : nextCheckDelayMs).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            LogSenderLoopFailed(ex);
        }
        finally
        {
            refreshCancellation.Cancel();
            await unknownLeaderRefresh.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refreshes metadata for queued batches without a known leader. Never throws: the sender loop
    /// starts another refresh while such a batch remains.
    /// </summary>
    private async Task RefreshUnknownLeadersAsync(string[]? missingTopics, CancellationToken cancellationToken)
    {
        try
        {
            if (missingTopics is not null)
            {
                await _metadataManager.RefreshTopicMetadataAsync(
                    missingTopics, allowAutoTopicCreation: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _metadataManager.RefreshMetadataAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Retried by the sender loop, or the producer is shutting down.
        }
    }

    /// <summary>
    /// Completes the inflight tracker entry for a batch, if registered.
    /// Signals any successors waiting via WaitForPredecessorAsync and returns entry to pool.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteInflightEntry(ReadyBatch batch)
    {
        if (batch.InflightEntry is { } entry)
        {
            _inflightTracker.Complete(entry);
            batch.InflightEntry = null;
        }
    }

    /// <summary>
    /// Fails a batch and cleans up all associated resources (inflight entry, memory, pool).
    /// Every operation is wrapped in try/catch to guarantee cleanup completes even if
    /// earlier steps throw — preventing orphaned completion sources that cause producer hangs.
    /// Unlike BrokerSender.FailAndCleanupBatch, this handles pre-send failures (e.g., metadata
    /// lookup timeout) where the batch never reached a BrokerSender, so the accumulator reports
    /// the failure to the interceptors.
    /// </summary>
    private void FailAndCleanupBatch(ReadyBatch batch, Exception ex)
    {
        FailBatch(batch, ex, sendCompletionClaimed: false);
        try
        {
            _accumulator.ReturnReadyBatch(batch);
        }
        catch (Exception returnEx)
        {
            LogBatchCleanupStepFailed(returnEx);
        }
    }

    private void FailAndCleanupBatch(ReadyBatch batch, int expectedGeneration, Exception ex)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return;
        }

        bool sendCompletionClaimed = false;
        try
        {
            sendCompletionClaimed = batch.TryClaimSendCompletion(expectedGeneration);
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        if (!sendCompletionClaimed)
        {
            return;
        }

        try
        {
            FailBatch(batch, ex, sendCompletionClaimed: true);
        }
        finally
        {
            try
            {
                _accumulator.CompleteTerminalBookkeepingAndReturnReadyBatch(batch);
            }
            catch (Exception returnEx)
            {
                LogBatchCleanupStepFailed(returnEx);
            }
        }
    }

    private void FailBatch(ReadyBatch batch, Exception ex, bool sendCompletionClaimed)
    {
        try
        {
            CompleteInflightEntry(batch);
        }
        catch (Exception cleanupEx)
        {
            LogBatchCleanupStepFailed(cleanupEx);
        }

        _accumulator.FailBatchAndReport(batch, ex, sendCompletionClaimed);

        try
        {
            _accumulator.ReleaseBatchMemory(batch);
        }
        catch (Exception memEx)
        {
            LogBatchCleanupStepFailed(memEx);
        }
        // Remove from tracking BEFORE returning to pool. ReturnReadyBatch is idempotent
        // (atomic _returnedToPool flag), so this is safe even if another path races.
        try
        {
            _accumulator.OnBatchExitsPipeline(batch);
        }
        catch (Exception exitEx)
        {
            LogBatchCleanupStepFailed(exitEx);
        }
    }

    /// <summary>
    /// Gets or creates a BrokerSender for the given broker ID.
    /// Each broker gets a dedicated sender with its own channel and single-threaded send loop.
    /// If the existing BrokerSender's send loop has exited, replaces it with a fresh one.
    /// </summary>
    private BrokerSender GetOrCreateBrokerSender(int brokerId)
    {
        BrokerSender sender = GetExistingOrCreateBrokerSender(brokerId);

        if (sender.IsAlive)
        {
            return sender;
        }

        // Send loop exited — replace with a fresh BrokerSender.
        // This handles transient connection errors that killed the send loop.
        LogBrokerSenderReplaced(brokerId);
        BrokerSender replacement = CreateBrokerSenderCore(brokerId);
        if (_brokerSenders.TryUpdate(brokerId, replacement, sender))
        {
            // Dispose old sender asynchronously (its finally block already cleaned up).
            _ = sender.DisposeAsync().AsTask().ContinueWith(static (t, _) =>
            {
                // Observe any disposal exceptions to prevent UnobservedTaskException
                _ = t.Exception;
            }, null, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return replacement;
        }

        // Another thread replaced it concurrently — dispose ours, use theirs
        _ = replacement.DisposeAsync();
        return GetExistingOrCreateBrokerSender(brokerId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BrokerSender GetExistingOrCreateBrokerSender(int brokerId)
    {
        if (_brokerSenders.TryGetValue(brokerId, out BrokerSender? sender))
        {
            return sender;
        }

        return _brokerSenders.GetOrAdd(
            brokerId,
            static (id, producer) => producer.CreateBrokerSender(id),
            this);
    }

    private BrokerSender CreateBrokerSender(int brokerId)
    {
        // ConcurrentDictionary may invoke a GetOrAdd value factory multiple times. A
        // BrokerSender starts a send loop during construction, so publish the value while
        // serializing factory calls. Later factories then return the published sender.
        lock (_brokerSenders)
        {
            if (_brokerSenders.TryGetValue(brokerId, out BrokerSender? sender))
            {
                return sender;
            }

            sender = CreateBrokerSenderCore(brokerId);
            _brokerSenders.TryAdd(brokerId, sender);
            return sender;
        }
    }

    private BrokerSender CreateBrokerSenderCore(int brokerId)
    {
        BeforeBrokerSenderCreationForTest?.Invoke();

        // Epoch bump recovery is only for non-transactional idempotent producers.
        // Transactional producers manage epochs via InitTransactionsAsync.
        // Non-idempotent producers don't have producer IDs or epochs at all.
        bool useEpochRecovery = _options.TransactionalId is null && _options.EnableIdempotence;

        return new BrokerSender(
            brokerId,
            _connectionPool,
            _metadataManager,
            _accumulator,
            _options,
            _compressionCodecs,
            _inflightTracker,
            () => _produceApiVersion,
            version => Interlocked.CompareExchange(ref _produceApiVersion, version, -1),
            () => _accumulator.IsTransactional,
            (batches, count, enrollmentCompleted, enrollmentPendingPartitions, enrollmentFailedPartitions) =>
                TryEnsurePartitionsInTransaction(
                    batches,
                    count,
                    enrollmentCompleted,
                    enrollmentPendingPartitions,
                    enrollmentFailedPartitions,
                    brokerId),
            bumpEpoch: useEpochRecovery ? BumpEpochForRecoveryAsync : null,
            getProducerState: useEpochRecovery ? () => _idempotentProducerState : null,
            RerouteBatchToCurrentLeader,
            _interceptors is not null ? InvokeOnAcknowledgementForBatch : null,
            _logger,
            canPhysicallyShrinkConnections: _ownsInfrastructure,
            onBrokerThrottle: _options.EnableDeliveryDiagnostics
                ? _telemetryMetricCollector.RecordBrokerThrottle
                : null,
            unackedBudget: _accumulator.GetBrokerUnackedBudget(brokerId),
            usesTransactionV2: () => _currentTransactionUsesTV2,
            requestRerouteBarrier: RequestRerouteBarrier,
            releaseTransactionEnrollmentLease: ReleaseImplicitEnrollmentLease)
        {
            TelemetryMetricCollector = _telemetryMetricCollector
        };
    }

    /// <summary>
    /// Resolves the current leader broker id for the unacked-byte admission budget.
    /// Returns -1 when the leader is not cached yet (the budget then skips the batch).
    /// </summary>
    private int ResolveLeaderIdForUnackedBudget(string topic, int partition)
    {
        return _metadataManager.TryGetCachedPartitionLeader(topic, partition)?.NodeId ?? -1;
    }

    private void RequestRerouteBarrier(BrokerSender sender)
    {
        _rerouteBarriers.Enqueue(sender);
        Volatile.Write(ref _hasRerouteBarriers, 1);
        _accumulator.SignalWakeup();
    }

    /// <summary>
    /// Routes a batch to the current leader's BrokerSender.
    /// Used as a callback by BrokerSender when a retry discovers the leader has moved to a different broker.
    /// </summary>
    private void RerouteBatchToCurrentLeader(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return;
        }

        TopicPartition topicPartition;
        try
        {
            if (!batch.IsCurrentIncarnation(expectedGeneration))
            {
                return;
            }

            topicPartition = batch.TopicPartition;
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        try
        {
            if (!batch.IsCurrentIncarnation(expectedGeneration))
            {
                return;
            }

            // During disposal, don't create new BrokerSenders — fail the batch instead.
            // Without this guard, retries that discover leader changes create new senders
            // via GetOrCreateBrokerSender after the disposal loop has already snapshotted
            // _brokerSenders, leaving orphaned send loops that prevent process exit.
            if (Volatile.Read(ref _disposed) != 0)
            {
                LogRerouteBlockedByDisposal(topicPartition.Topic, topicPartition.Partition);
                FailAndCleanupBatch(batch, expectedGeneration,
                    new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>)));
                return;
            }

            BrokerNode? leader = _metadataManager.Metadata.GetPartitionLeader(
                topicPartition.Topic, topicPartition.Partition);

            if (leader is null)
            {
                FailAndCleanupBatch(batch, expectedGeneration,
                    new KafkaException(ErrorCode.LeaderNotAvailable,
                        $"No leader available for {topicPartition.Topic}-{topicPartition.Partition}"));
                return;
            }

            LogReroutedBatch(topicPartition.Topic, topicPartition.Partition, leader.NodeId);
            _accumulator.ReattributeUnackedBudget(batch, leader.NodeId);
            GetOrCreateBrokerSender(leader.NodeId).Enqueue(batch, expectedGeneration);
        }
        catch (Exception ex)
        {
            FailAndCleanupBatch(batch, expectedGeneration, ex);
        }
    }

    /// <summary>
    /// Queues every new partition in a coalesced broker pass for one background TV1
    /// AddPartitionsToTxn request. Returns false while any requested partition is pending.
    /// Under TV2 the produce enrolls its partitions itself; new partitions are held while another
    /// leader's enrolling produce is unanswered (see <see cref="_implicitEnrollmentLeader"/>).
    /// </summary>
    internal TransactionPartitionEnrollmentResult TryEnsurePartitionsInTransaction(
        ReadyBatch[] batches,
        int count,
        Action<Exception?> enrollmentCompleted,
        HashSet<TopicPartition> enrollmentPendingPartitions,
        HashSet<TopicPartition> enrollmentFailedPartitions,
        int brokerId = -1)
    {
        bool startEnrollment = false;
        long enrollmentGeneration = 0;

        lock (_partitionsInTransactionLock)
        {
            bool usesImplicitEnrollment = _currentTransactionUsesTV2;
            if (usesImplicitEnrollment && _awaitingPreviousTransactionCompletion)
            {
                // The previous transaction's markers are still being written. Hold these batches
                // until the completion poll reports it complete (one field read per coalesced send).
                // Nothing is written, so the transaction still has no broker state.
                for (int i = 0; i < count; i++)
                {
                    enrollmentPendingPartitions.Add(batches[i].TopicPartition);
                }

                _partitionEnrollmentWaiters.Add(enrollmentCompleted);
                return TransactionPartitionEnrollmentResult.Pending;
            }

            if (usesImplicitEnrollment)
            {
                return TryEnrollImplicitly(
                    batches,
                    count,
                    enrollmentCompleted,
                    enrollmentPendingPartitions,
                    brokerId);
            }

            // Before any request is written, so an unanswered one still counts. Per coalesced send.
            _transactionHasNoBrokerState = false;

            Exception? enrollmentError = null;
            for (int i = 0; i < count; i++)
            {
                TopicPartition topicPartition = batches[i].TopicPartition;
                if (!_partitionEnrollmentErrors.TryGetValue(topicPartition, out Exception? partitionError))
                {
                    continue;
                }

                enrollmentFailedPartitions.Add(topicPartition);
                enrollmentError ??= partitionError;
            }

            if (enrollmentError is not null)
            {
                return TransactionPartitionEnrollmentResult.Failed(enrollmentError);
            }

            bool allEnrolled = true;
            for (int i = 0; i < count; i++)
            {
                TopicPartition topicPartition = batches[i].TopicPartition;
                if (_partitionsInTransaction.Contains(topicPartition))
                {
                    continue;
                }

                allEnrolled = false;
                enrollmentPendingPartitions.Add(topicPartition);
                if (!_transactionPartitionsBeingEnrolled.Contains(topicPartition))
                {
                    _pendingTransactionPartitions.Add(topicPartition);
                }
            }

            if (allEnrolled)
            {
                return TransactionPartitionEnrollmentResult.Enrolled;
            }

            _partitionEnrollmentWaiters.Add(enrollmentCompleted);
            if (!_partitionEnrollmentActive)
            {
                _partitionEnrollmentActive = true;
                startEnrollment = true;
                enrollmentGeneration = _partitionEnrollmentGeneration;
            }
        }

        if (startEnrollment)
        {
            TrackPartitionEnrollmentTask(EnrollPendingTransactionPartitionsAsync(enrollmentGeneration));
        }

        return TransactionPartitionEnrollmentResult.Pending;
    }

    /// <summary>
    /// TV2 enrollment of one coalesced pass. Caller holds <see cref="_partitionsInTransactionLock"/>.
    /// Partitions already in the transaction are always sent. New partitions are sent, and the
    /// leader takes the enrollment lease, unless another leader holds it; then they wait in the
    /// sender's carry-over until that leader's enrolling produce is answered. One set lookup per
    /// batch per coalesced send, 0 B.
    /// </summary>
    private TransactionPartitionEnrollmentResult TryEnrollImplicitly(
        ReadyBatch[] batches,
        int count,
        Action<Exception?> enrollmentCompleted,
        HashSet<TopicPartition> enrollmentPendingPartitions,
        int brokerId)
    {
        int leader = _implicitEnrollmentLeader;
        if (leader == NoImplicitEnrollmentLeader || leader == brokerId)
        {
            // Before any request is written, so an unanswered one still counts.
            _transactionHasNoBrokerState = false;
            bool enrollsNewPartition = false;
            for (int i = 0; i < count; i++)
            {
                enrollsNewPartition |= _partitionsInTransaction.Add(batches[i].TopicPartition);
            }

            if (!enrollsNewPartition)
            {
                return TransactionPartitionEnrollmentResult.Enrolled;
            }

            _implicitEnrollmentLeader = brokerId;
            return TransactionPartitionEnrollmentResult.EnrolledWithLease;
        }

        bool sendsEnrolledPartition = false;
        bool holdsNewPartition = false;
        for (int i = 0; i < count; i++)
        {
            TopicPartition topicPartition = batches[i].TopicPartition;
            if (_partitionsInTransaction.Contains(topicPartition))
            {
                sendsEnrolledPartition = true;
            }
            else
            {
                enrollmentPendingPartitions.Add(topicPartition);
                holdsNewPartition = true;
            }
        }

        if (!holdsNewPartition)
        {
            _transactionHasNoBrokerState = false;
            return TransactionPartitionEnrollmentResult.Enrolled;
        }

        if (sendsEnrolledPartition)
        {
            _transactionHasNoBrokerState = false;
        }

        _partitionEnrollmentWaiters.Add(enrollmentCompleted);
        return TransactionPartitionEnrollmentResult.Pending;
    }

    /// <summary>
    /// Called by a broker sender once every request that enrolled new partitions for it has been
    /// answered, failed, timed out or dropped with its connection. Wakes the leaders holding new
    /// partitions; the first to send takes the lease. A release for a leader that no longer holds
    /// it (a request of an earlier transaction) is ignored.
    /// </summary>
    internal void ReleaseImplicitEnrollmentLease(int brokerId)
    {
        Action<Exception?>[] waiters;
        lock (_partitionsInTransactionLock)
        {
            if (_implicitEnrollmentLeader != brokerId)
            {
                return;
            }

            _implicitEnrollmentLeader = NoImplicitEnrollmentLeader;
            if (_awaitingPreviousTransactionCompletion || _partitionEnrollmentWaiters.Count == 0)
            {
                return;
            }

            waiters = [.. _partitionEnrollmentWaiters];
            _partitionEnrollmentWaiters.Clear();
        }

        NotifyPartitionEnrollmentWaiters(waiters, null);
    }

    /// <summary>
    /// Holds the next transaction's first produce until the coordinator has finished the transaction
    /// that EndTxn just ended. Under TV2, EndTxn returns once the coordinator has logged
    /// PrepareCommit or PrepareAbort; it then writes the markers and logs the completion. A partition
    /// leader that verifies the next transaction's partitions before then gets
    /// CONCURRENT_TRANSACTIONS and retries only after add.partitions.to.txn.retry.backoff.ms. The
    /// coordinator also logs that completion from its marker thread, which leaves the replication
    /// wakeup queued until another request reaches the broker, so without traffic it can take tens of
    /// milliseconds. Each DescribeTransactions poll is such a request, so polling both observes and
    /// speeds up the completion. Costs one to a few small coordinator requests per transaction.
    /// </summary>
    internal void StartPreviousTransactionCompletionWait()
    {
        if (_previousTransactionCompletionPollingDisabled)
        {
            return;
        }

        long generation;
        lock (_partitionsInTransactionLock)
        {
            generation = ++_previousTransactionCompletionGeneration;
            _awaitingPreviousTransactionCompletion = true;
        }

        TrackPartitionEnrollmentTask(WaitForPreviousTransactionCompletionAsync(generation));
    }

    private async Task WaitForPreviousTransactionCompletionAsync(long generation)
    {
        // Wait at most one request timeout, polls included: a produce sent after that meets the same
        // broker-side retry it would have met without the wait.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_senderCts.Token);
        deadline.CancelAfter(_options.RequestTimeoutMs);
        CancellationToken cancellationToken = deadline.Token;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                if (Volatile.Read(ref _previousTransactionCompletionGeneration) != generation
                    || await _isPreviousTransactionComplete(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                int delayMs = PreviousTransactionCompletionPollDelayMs(attempt);
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The budget ran out or the producer is closing; either way, release the hold.
        }
        catch (Exception exception)
        {
            // The wait only saves time; the produce it releases still gets the broker's own retry.
            if (exception is BrokerVersionException)
            {
                _previousTransactionCompletionPollingDisabled = true;
            }

            LogPreviousTransactionCompletionPollFailed(exception, _options.TransactionalId);
        }

        Action<Exception?>[] waiters;
        lock (_partitionsInTransactionLock)
        {
            if (generation != _previousTransactionCompletionGeneration)
            {
                return;
            }

            _awaitingPreviousTransactionCompletion = false;
            waiters = [.. _partitionEnrollmentWaiters];
            _partitionEnrollmentWaiters.Clear();
        }

        NotifyPartitionEnrollmentWaiters(waiters, null);
    }

    /// <summary>
    /// The coordinator usually finishes within a millisecond or two, so the first polls follow each
    /// other directly; later ones back off to 8 ms, under the broker's 20 ms retry interval.
    /// </summary>
    internal static int PreviousTransactionCompletionPollDelayMs(int attempt)
    {
        const int ImmediatePolls = 2;
        const int MaxDelayMs = 8;
        return attempt < ImmediatePolls
            ? 0
            : Math.Min(MaxDelayMs, 1 << Math.Min(attempt - ImmediatePolls, 3));
    }

    private async ValueTask<bool> IsPreviousTransactionCompleteAsync(CancellationToken cancellationToken)
    {
        DescribeTransactionsResponse response = await SendWithConnectionLeaseAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                _transactionCoordinatorId,
                _completionPollRequest!,
                cancellationToken)
            .ConfigureAwait(false);
        if (response.TransactionStates.Count != 1)
        {
            return true;
        }

        DescribeTransactionsResponseState state = response.TransactionStates[0];
        if (state.ErrorCode != ErrorCode.None)
        {
            if (state.ErrorCode == ErrorCode.TransactionalIdAuthorizationFailed)
            {
                _previousTransactionCompletionPollingDisabled = true;
            }

            return true;
        }

        return !IsCompletingTransactionState(state.TransactionState);
    }

    /// <summary>The coordinator's names for the states between EndTxn and the completion record.</summary>
    internal static bool IsCompletingTransactionState(string transactionState)
    {
        return transactionState is "PrepareCommit" or "PrepareAbort";
    }

    private async Task EnrollPendingTransactionPartitionsAsync(long enrollmentGeneration)
    {
        while (true)
        {
            TopicPartition[] partitions;
            lock (_partitionsInTransactionLock)
            {
                if (enrollmentGeneration != _partitionEnrollmentGeneration)
                {
                    return;
                }

                if (_pendingTransactionPartitions.Count == 0)
                {
                    _partitionEnrollmentActive = false;
                    return;
                }

                partitions = [.. _pendingTransactionPartitions];
                _pendingTransactionPartitions.Clear();
                foreach (TopicPartition partition in partitions)
                {
                    _transactionPartitionsBeingEnrolled.Add(partition);
                }
            }

            try
            {
                await EnrollTransactionPartitionsWithRetryAsync(partitions, _senderCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Action<Exception?>[] waiters;
                bool transactionAbandoned;
                lock (_partitionsInTransactionLock)
                {
                    if (enrollmentGeneration != _partitionEnrollmentGeneration)
                    {
                        return;
                    }

                    transactionAbandoned = MarkTransactionAbortableAfterEnrollmentFailure(exception);
                    foreach (TopicPartition partition in partitions)
                    {
                        _transactionPartitionsBeingEnrolled.Remove(partition);
                        _partitionEnrollmentErrors[partition] = exception;
                    }

                    waiters = [.. _partitionEnrollmentWaiters];
                    _partitionEnrollmentWaiters.Clear();
                }

                if (transactionAbandoned)
                {
                    LogTransactionPartitionEnrollmentAbandoned(exception, _options.TransactionalId);
                }

                NotifyPartitionEnrollmentWaiters(waiters, null);
                continue;
            }

            Action<Exception?>[] completedWaiters;
            lock (_partitionsInTransactionLock)
            {
                if (enrollmentGeneration != _partitionEnrollmentGeneration)
                {
                    return;
                }

                foreach (TopicPartition partition in partitions)
                {
                    _transactionPartitionsBeingEnrolled.Remove(partition);
                    _partitionsInTransaction.Add(partition);
                }

                completedWaiters = [.. _partitionEnrollmentWaiters];
                _partitionEnrollmentWaiters.Clear();
            }

            NotifyPartitionEnrollmentWaiters(completedWaiters, null);
        }
    }

    private static void NotifyPartitionEnrollmentWaiters(
        Action<Exception?>[] waiters,
        Exception? error)
    {
        foreach (Action<Exception?> waiter in waiters)
        {
            waiter(error);
        }
    }

    private static void NotifyPartitionEnrollmentResetWaiters(Action<Exception?>[] waiters)
    {
        if (waiters.Length == 0)
        {
            return;
        }

        NotifyPartitionEnrollmentWaiters(
            waiters,
            new TransactionException("Transaction partition enrollment was reset before completion."));
    }

    private async ValueTask EnrollTransactionPartitionsWithRetryAsync(
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        const int MaxRetries = 5;
        long retryDeadline = Stopwatch.GetTimestamp() + _options.DeliveryTimeoutTicks;

        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                await _addPartitionsToTransaction(partitions, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (attempt < MaxRetries - 1
                && IsRetriablePartitionEnrollmentException(exception)
                && Stopwatch.GetTimestamp() < retryDeadline)
            {
                int retryDelayMs = CalculateRequestRetryBackoff(attempt);
                LogAddPartitionsToTxnTransportRetry(attempt + 1, retryDelayMs);
                long remainingTicks = retryDeadline - Stopwatch.GetTimestamp();
                double remainingMs = Math.Max(1, remainingTicks * 1000d / Stopwatch.Frequency);
                await Task.Delay((int)Math.Min(retryDelayMs, remainingMs), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetriablePartitionEnrollmentException(Exception exception)
    {
        return RetryHelper.IsRetriableRequestFailure(exception);
    }

    /// <summary>
    /// The max.block.ms metadata wait expired. The metadata manager reports the last transport
    /// failure it retried through as the cancellation's inner exception, so the caller can see
    /// why the cluster was unreachable rather than only that the wait timed out. A topic that
    /// brokers still reported missing is reported by error code instead. That failure is not
    /// retriable, so a configured retry policy does not repeat a wait that already used its budget.
    /// </summary>
    private ProduceException CreateMetadataTimeoutProduceException(string topic, OperationCanceledException timeout)
    {
        if (timeout.InnerException is MissingTopicException)
        {
            return new ProduceException(
                ErrorCode.UnknownTopicOrPartition,
                MissingTopicMetadataTimeoutMessage(topic),
                isRetriable: false)
            {
                Topic = topic
            };
        }

        string message = MetadataTimeoutMessage(topic) + " Ensure the topic exists and the Kafka cluster is reachable.";
        return timeout.InnerException is { } cause
            ? new ProduceException(message, cause) { Topic = topic }
            : new ProduceException(message) { Topic = topic };
    }

    private KafkaTimeoutException CreateMetadataTimeoutException(string topic, OperationCanceledException timeout)
    {
        var configured = TimeSpan.FromMilliseconds(_options.MaxBlockMs);
        if (timeout.InnerException is MissingTopicException)
        {
            return new KafkaTimeoutException(
                TimeoutKind.Metadata,
                configured,
                configured,
                ErrorCode.UnknownTopicOrPartition,
                MissingTopicMetadataTimeoutMessage(topic),
                isRetriable: false);
        }

        string message = MetadataTimeoutMessage(topic);
        return timeout.InnerException is { } cause
            ? new KafkaTimeoutException(TimeoutKind.Metadata, configured, configured, message, cause)
            : new KafkaTimeoutException(TimeoutKind.Metadata, configured, configured, message);
    }

    private string MetadataTimeoutMessage(string topic)
    {
        return $"Failed to fetch metadata for topic '{topic}' within max.block.ms ({_options.MaxBlockMs}ms).";
    }

    private string MissingTopicMetadataTimeoutMessage(string topic)
    {
        return MetadataTimeoutMessage(topic) + " Brokers still reported that the topic does not exist.";
    }

    private string TopicPropagationTimeoutMessage(string topic)
    {
        return $"Brokers still reported that topic '{topic}' does not exist after the topic metadata propagation timeout " +
            $"({_options.TopicMetadataPropagationTimeoutMs}ms).";
    }

    /// <summary>
    /// The batches of a partition that could not be enrolled are failed, so their records never
    /// join the transaction. The transaction must not commit as though they had: it moves to
    /// AbortableError so produce and commit fail fast until the caller aborts, the same
    /// transition a typed AddPartitionsToTxn error makes. Java's sender does the same when a
    /// transactional batch expires. Caller holds <see cref="_partitionsInTransactionLock"/> and
    /// logs when this returns true.
    /// </summary>
    private bool MarkTransactionAbortableAfterEnrollmentFailure(Exception exception)
    {
        if (exception is OperationCanceledException || _transactionState != TransactionState.InTransaction)
        {
            return false;
        }

        MarkTransactionAbortable(GetEnrollmentFailureErrorCode(exception));
        return true;
    }

    private static ErrorCode GetEnrollmentFailureErrorCode(Exception exception)
    {
        return exception is KafkaException { ErrorCode: { } errorCode }
            ? errorCode
            : ErrorCode.NetworkException;
    }

    /// <summary>
    /// The flush that precedes EndTxn(commit) and prepare completes the batches of unawaited
    /// produces, and can fail them after the state already left InTransaction: a partition whose
    /// enrollment fails permanently has its batches failed without moving the state (see
    /// <see cref="MarkTransactionAbortableAfterEnrollmentFailure"/>), and a typed
    /// AddPartitionsToTxn error moves it on the background path. Completing the transaction
    /// then would commit it without those records. The enrollment errors are per transaction:
    /// <see cref="ResetPartitionEnrollmentState"/> clears them when it ends and when the next begins.
    /// </summary>
    internal void ThrowIfTransactionFailedDuringFlush(string operation)
    {
        ThrowIfFatalTransactionError(operation);

        Exception? enrollmentError = null;
        lock (_partitionsInTransactionLock)
        {
            foreach (Exception error in _partitionEnrollmentErrors.Values)
            {
                enrollmentError = error;
                break;
            }
        }

        if (enrollmentError is null)
        {
            ThrowIfAbortableTransactionError(operation);
            return;
        }

        if (_transactionState != TransactionState.AbortableError)
        {
            MarkTransactionAbortable(GetEnrollmentFailureErrorCode(enrollmentError));
        }

        // A send loop may have fenced the producer since the first check; fatal wins.
        ThrowIfFatalTransactionError(operation);

        throw new AbortableTransactionException(
            $"{operation}: partition enrollment failed ({_lastTransactionError}), so the affected records are not " +
            "part of the transaction and it must be aborted.",
            enrollmentError)
        {
            TransactionalId = _options.TransactionalId
        };
    }

    /// <summary>
    /// Refuses to complete a transaction in which a produce or SendOffsets was attempted but no
    /// enrolling request was sent. After the flush, that means every produce failed before its record
    /// was appended, in a way that leaves the transaction open (serialization, invalid argument,
    /// cancellation; <see cref="OnProduceFailedBeforeAppend"/> reports the others), and every
    /// SendOffsets failed before its commit (group coordinator lookup), so this is not an empty
    /// transaction and completing it would hide the loss. Runs after the flush that follows the
    /// append fence.
    /// Once per commit or prepare.
    /// </summary>
    private void ThrowIfAllWorkFailedBeforeSend(string operation)
    {
        // A prepared transaction passed this check when its prepare published the state, and its
        // contents are fixed: a produce that is refused after that must not fail its commit.
        if (!_transactionHasNoBrokerState
            || Volatile.Read(ref _transactionWorkAttemptedGeneration) != _transactionBeginGeneration
            || _preparedTransactionState.HasTransaction)
        {
            return;
        }

        // A send loop may have fenced the producer since the flush; fatal wins.
        if (!MarkTransactionAbortable(ErrorCode.InvalidTxnState))
        {
            ThrowFatalTransactionError(operation);
        }

        throw new AbortableTransactionException(
            ErrorCode.InvalidTxnState,
            $"{operation}: every record and offset of the transaction failed before it was sent, so the " +
            "transaction must be aborted.")
        {
            TransactionalId = _options.TransactionalId
        };
    }

    /// <summary>
    /// A batch of this transactional producer failed, on any path (Java
    /// <c>TransactionManager.handleFailedBatch</c>); the accumulator's batch-failure observer
    /// reports it before the batch's records complete. A fence or an authorization failure makes
    /// the producer fatal. Any other failure means records are missing from the open transaction,
    /// so it becomes abortable and produce, prepare, commit and SendOffsets refuse until the caller
    /// aborts; this also covers the flush that runs in
    /// <see cref="TransactionState.CommittingTransaction"/> before EndTxn. Outside an open
    /// transaction there is nothing to abort (an abort fails the batches it leaves behind itself).
    /// A batch stamped with an earlier producer ID or epoch belongs to a transaction that already
    /// ended with an abort (which bumps the epoch; a commit flushes every batch first), so it is
    /// ignored and false is returned: that decision is taken under the lock an abort replaces the
    /// identity under, so the batch's records use it to avoid telling the caller to close a usable
    /// producer (<see cref="RecordAccumulator.ReportBatchFailure"/>). Error paths only.
    /// </summary>
    internal bool OnTransactionalBatchFailed(
        long producerId,
        short producerEpoch,
        ErrorCode errorCode,
        Exception? failure = null)
    {
        // Serialized with the enrollment-failure transition (and other senders' reports) so a
        // concurrent abortable report cannot overwrite a fatal one.
        bool fatal = TransactionErrorClassifier.ClassifyFailedBatch(errorCode) == TransactionErrorClassification.Fatal;
        bool epochScoped = TransactionErrorClassifier.IsScopedToProducerEpoch(errorCode);
        lock (_partitionsInTransactionLock)
        {
            // An authorization or producer-ID-mapping failure is producer-wide: it makes the
            // producer fatal even from a batch of an earlier identity. Anything else from such a
            // batch (a fence of its old epoch, an abortable error) belongs to an ended transaction.
            // While an abort replaces the identity, the broker may already have bumped the epoch
            // the producer still holds, so an epoch-scoped rejection of a batch stamped with the
            // identity being replaced is stale too.
            bool stampIsBeingReplaced = _abortReplacedProducerId >= 0
                && producerId == _abortReplacedProducerId
                && producerEpoch == _abortReplacedProducerEpoch;
            bool earlierIdentity = producerId != Volatile.Read(ref _producerId)
                || producerEpoch != _producerEpoch
                || (stampIsBeingReplaced && epochScoped);
            if (earlierIdentity && (!fatal || epochScoped))
            {
                LogTransactionalBatchFailureFromEarlierEpochIgnored(
                    errorCode, producerId, producerEpoch, _options.TransactionalId);
                return false;
            }

            TransactionState state = _transactionState;
            if (state == TransactionState.FatalError)
            {
                // The producer is unusable, so the records fail with a fatal error.
                (failure as KafkaException)?.MarkFatal();
                return true;
            }

            if (fatal)
            {
                _lastTransactionError = errorCode;
                _transactionState = TransactionState.FatalError;
                (failure as KafkaException)?.MarkFatal();
                ReportTransactionFatal(failure as KafkaException);
                LogTransactionalBatchFailedFatal(errorCode, _options.TransactionalId);
                return true;
            }

            // PreparedTransaction: the prepare's second flush runs in it
            // (FlushPreparedTransactionAsync); once the prepare returns no batch of it remains.
            if (state is not (TransactionState.InTransaction
                or TransactionState.CommittingTransaction
                or TransactionState.PreparedTransaction))
            {
                return true;
            }

            _transactionBatchFailure ??= failure;
            MarkTransactionAbortable(errorCode);
            LogTransactionalBatchFailedAbortable(errorCode, _options.TransactionalId);
            return true;
        }
    }

    /// <summary>
    /// A record of this transactional producer failed before it was appended, so no batch can report
    /// the loss (Java <c>KafkaProducer.doSend</c> calls <c>maybeTransitionToErrorState</c>). Called
    /// before the caller sees the failure. The record belongs to the open transaction only while
    /// <paramref name="transactionalGeneration"/>, read at its admission, is current: an ended or
    /// sealed transaction is left alone. Failures that do not count:
    /// <see cref="TransactionErrorClassifier.IsUnappendedRecordLoss"/>. Error paths only.
    /// </summary>
    internal void OnProduceFailedBeforeAppend(Exception exception, int transactionalGeneration)
    {
        if (_options.TransactionalId is null || !TransactionErrorClassifier.IsUnappendedRecordLoss(exception))
        {
            return;
        }

        ErrorCode errorCode = TransactionErrorClassifier.GetFailedBatchErrorCode(exception);
        lock (_partitionsInTransactionLock)
        {
            if (transactionalGeneration != _accumulator.TransactionalAppendGeneration
                || _transactionState == TransactionState.FatalError)
            {
                return;
            }

            // Before the state filter, as in OnTransactionalBatchFailed: a fatal failure also
            // replaces an abortable one that another produce of the transaction reported first.
            if (TransactionErrorClassifier.ClassifyFailedBatch(errorCode) == TransactionErrorClassification.Fatal)
            {
                // The caller rethrows this exception, and the producer can no longer be used.
                var kafkaException = exception as KafkaException;
                kafkaException?.MarkFatal();
                MarkTransactionFatal(errorCode, kafkaException);
            }
            else
            {
                if (_transactionState is not (TransactionState.InTransaction
                    or TransactionState.CommittingTransaction
                    or TransactionState.PreparedTransaction))
                {
                    return;
                }

                _transactionBatchFailure ??= exception;
                MarkTransactionAbortable(errorCode);
            }
        }

        LogTransactionalProduceFailedBeforeAppend(errorCode, _options.TransactionalId);
    }

    /// <summary>
    /// <see cref="OnProduceFailedBeforeAppend"/> for one attempt of an awaited produce. With a retry
    /// policy a later attempt can still append the record, so <see cref="ProduceAsyncWithRetry"/>
    /// reports the failure once it gives up. Error paths only.
    /// </summary>
    private void OnAwaitedProduceFailedBeforeAppend(Exception exception, int transactionalGeneration)
    {
        if (_retryPolicy is null)
        {
            OnProduceFailedBeforeAppend(exception, transactionalGeneration);
        }
    }

    /// <summary>
    /// Rejects every append admitted so far that has not committed. Under the lock of
    /// <see cref="OnProduceFailedBeforeAppend"/>, so a failed produce is reported either before the
    /// flush and error check that follow, or not at all; it never makes a transaction abortable
    /// while its EndTxn is in flight. Once per commit or prepare.
    /// </summary>
    private void FenceTransactionalAppends()
    {
        lock (_partitionsInTransactionLock)
        {
            _accumulator.AdvanceTransactionalAppendGeneration();
        }
    }

    /// <summary>
    /// Installs the producer ID and epoch a transactional InitProducerId or a TV2 EndTxn returned,
    /// on the producer and then on the accumulator, under <see cref="_partitionsInTransactionLock"/>.
    /// <see cref="OnTransactionalBatchFailed"/> compares a failed batch's stamp with this identity
    /// under the same lock, so it sees the old pair or the new one, never a mix, and the decision
    /// it returns (current fence, fatal; earlier identity, ignored) is the one the batch's records
    /// fail with. Transaction control path only.
    /// </summary>
    private void ApplyTransactionalProducerIdentity(long producerId, short producerEpoch)
    {
        lock (_partitionsInTransactionLock)
        {
            Volatile.Write(ref _producerId, producerId);
            _producerEpoch = producerEpoch;
            _accumulator.ProducerId = producerId;
            _accumulator.ProducerEpoch = producerEpoch;
        }
    }

    /// <summary>
    /// Moves the transaction to AbortableError unless the producer is already fatal. A send loop
    /// can report a fenced batch (<see cref="OnTransactionalBatchFailed"/>) while the caller's thread
    /// makes the transaction abortable, so the check and the write share
    /// <see cref="_partitionsInTransactionLock"/> with that report: an abortable transition never
    /// downgrades FatalError, which would let the caller abort and reuse a fenced producer. Returns
    /// false when the producer is fatal. Error paths only.
    /// </summary>
    internal bool MarkTransactionAbortable(ErrorCode errorCode)
    {
        lock (_partitionsInTransactionLock)
        {
            if (_transactionState == TransactionState.FatalError)
            {
                return false;
            }

            _lastTransactionError = errorCode;
            _transactionState = TransactionState.AbortableError;
            return true;
        }
    }

    /// <summary>
    /// Moves the producer to FatalError. Written under <see cref="_partitionsInTransactionLock"/>
    /// like every other transition out of an open transaction, so a concurrent abortable transition
    /// (<see cref="MarkTransactionAbortable"/>) or a finalizing commit or abort
    /// (<see cref="FinalizeCompletedTransactionState"/>) cannot read a nonfatal state and then
    /// overwrite this one. The first fatal error code is kept: it is the cause the caller sees
    /// from every later operation. The first transition is reported to the client state listener,
    /// with <paramref name="cause"/> when the caller has the exception. Error paths only.
    /// </summary>
    private void MarkTransactionFatal(ErrorCode errorCode, KafkaException? cause = null)
    {
        lock (_partitionsInTransactionLock)
        {
            if (_transactionState == TransactionState.FatalError)
            {
                return;
            }

            _lastTransactionError = errorCode;
            _transactionState = TransactionState.FatalError;
            ReportTransactionFatal(cause);
        }
    }

    /// <summary>
    /// Tells the client state listener that the producer became fatal, with the error that made
    /// it so, or the error every later operation reports. Once per producer; error paths only.
    /// </summary>
    private void ReportTransactionFatal(KafkaException? cause)
    {
        if (_clientStateNotifier is { } notifier)
        {
            notifier.ReportFatal(cause ?? CreateFatalTransactionError("Transaction failed"));
        }
    }

    /// <summary>
    /// Moves the transaction to <paramref name="next"/> (begin, commit, prepare, abort) unless a
    /// send loop made the producer fatal, or, with <paramref name="refuseAbortable"/>, the
    /// transaction abortable, since the caller checked. The check and the write share
    /// <see cref="_partitionsInTransactionLock"/> with the batch-failure report, so the report is
    /// either seen here or lands after the write; it is never overwritten. Once per transaction
    /// operation. With <paramref name="ownerToken"/>, also refuses a handle that no longer owns the
    /// transaction (<see cref="TransactionOwnerToken"/>); <paramref name="retireOwner"/> revokes the
    /// current handle's ownership with the write. Returns the owner token held before the write.
    /// </summary>
    internal int EnterTransactionState(
        TransactionState next,
        string operation,
        bool refuseAbortable,
        int? ownerToken = null,
        bool retireOwner = false)
    {
        lock (_partitionsInTransactionLock)
        {
            if (ownerToken is { } token)
            {
                ThrowIfNotTransactionOwner(token);
            }

            TransactionState state = _transactionState;
            if (state == TransactionState.FatalError)
            {
                ThrowFatalTransactionError(operation);
            }

            if (refuseAbortable && state == TransactionState.AbortableError)
            {
                throw CreateAbortableTransactionError(operation);
            }

            _transactionState = next;
            int ownerTokenBefore = _transactionOwnerToken;
            if (retireOwner)
            {
                _transactionOwnerToken = unchecked(ownerTokenBefore + 1);
            }

            return ownerTokenBefore;
        }
    }

    /// <summary>
    /// The best-effort abort that <see cref="Transaction{TKey, TValue}.DisposeAsync"/> runs failed
    /// for a reason the retry loop does not classify (for example a connection pool disposed
    /// underneath the producer). AbortAsync's finally block has already returned the state to
    /// Ready, but the broker-side transaction may still be open, so the producer stays unusable
    /// for a new transaction until the caller aborts explicitly.
    /// </summary>
    internal void HandleDisposeAbortFailure(Exception exception)
    {
        LogTransactionDisposeAbortFailed(exception, _options.TransactionalId);
        if (_transactionState is TransactionState.InTransaction or TransactionState.Ready)
        {
            MarkTransactionAbortable(ErrorCode.UnknownServerError);
        }
    }

    private Action<Exception?>[] ResetPartitionEnrollmentState()
    {
        lock (_partitionsInTransactionLock)
        {
            _partitionEnrollmentGeneration++;
            _partitionsInTransaction.Clear();
            _pendingTransactionPartitions.Clear();
            _transactionPartitionsBeingEnrolled.Clear();
            Action<Exception?>[] waiters = [.. _partitionEnrollmentWaiters];
            _partitionEnrollmentWaiters.Clear();
            _partitionEnrollmentErrors.Clear();
            _partitionEnrollmentActive = false;
            _implicitEnrollmentLeader = NoImplicitEnrollmentLeader;
            return waiters;
        }
    }

    private void TrackPartitionEnrollmentTask(Task task)
    {
        _partitionEnrollmentTasks.TryAdd(task, 0);
        if (task.IsCompleted)
        {
            _partitionEnrollmentTasks.TryRemove(task, out _);
            return;
        }

        _ = task.ContinueWith(static (completedTask, state) =>
        {
            var tasks = (ConcurrentDictionary<Task, byte>)state!;
            tasks.TryRemove(completedTask, out _);
        }, _partitionEnrollmentTasks,
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
    }

    private async Task LingerLoopAsync(CancellationToken cancellationToken)
    {
        // Orphan sweep interval: check for expired in-flight batches every ~5 seconds.
        // This catches batches whose references were lost from BrokerSender data structures
        // (root cause under investigation) — without this sweep, ProduceAsync hangs indefinitely.
        long orphanSweepIntervalTicks = (long)(5.0 * Stopwatch.Frequency);
        long lastOrphanSweepTicks = Stopwatch.GetTimestamp();

        long dequeSweepIntervalTicks = 60 * Stopwatch.Frequency;
        long lastDequeSweepTicks = lastOrphanSweepTicks;

        _accumulator.RegisterLingerWakeupShutdownToken(cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                long now = Stopwatch.GetTimestamp();
                long ticksUntilOrphanSweep = orphanSweepIntervalTicks - (now - lastOrphanSweepTicks);
                int orphanWaitMs = ticksUntilOrphanSweep <= 0
                    ? 0
                    : Math.Max(1, (int)Math.Ceiling(ticksUntilOrphanSweep * 1000.0 / Stopwatch.Frequency));

                if (_accumulator.HasPendingLingerBatches)
                {
                    // Deadline wait: sleep until the earliest pending batch can reach its
                    // linger deadline instead of polling a fixed 1 ms tick (~1,000 threadpool
                    // wakes/s under any active workload). A batch with an earlier deadline or
                    // a first awaited produce signals the wakeup so the wait re-arms.
                    int lingerWaitMs = _accumulator.GetMillisUntilEarliestLingerDeadline(orphanWaitMs);
                    BeforeActiveLingerWaitForTest?.Invoke();
                    await _accumulator.WaitForLingerWakeupAsync(lingerWaitMs).ConfigureAwait(false);
                }
                else
                {
                    await _accumulator.WaitForLingerWakeupAsync(orphanWaitMs).ConfigureAwait(false);
                }

                await _accumulator.ExpireLingerAsync(cancellationToken).ConfigureAwait(false);

                // Periodic orphan sweep: fail in-flight batches that exceeded delivery timeout.
                now = Stopwatch.GetTimestamp();
                if (now - lastOrphanSweepTicks >= orphanSweepIntervalTicks)
                {
                    lastOrphanSweepTicks = now;
                    _accumulator.SweepExpiredInFlightBatches();
                    if (now - lastDequeSweepTicks >= dequeSweepIntervalTicks)
                    {
                        lastDequeSweepTicks = now;
                        await _accumulator.SweepIdlePartitionDequesAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogLingerLoopError(ex);
            }
        }
    }

    internal Action? BeforeActiveLingerWaitForTest;
    internal Action? BeforeBrokerSenderCreationForTest;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        // Fast path: already initialized (volatile read provides acquire semantics)
        if (_initialized)
        {
            return;
        }

        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_initLock, nameof(KafkaProducer<TKey, TValue>), cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            if (_initialized)
            {
                return;
            }

            // The metadata manager time-bounds initialization itself (InitTimeoutMs, mapped
            // from MaxBlockMs by the builder) and throws KafkaTimeoutException on expiry.
            await _metadataManager.InitializeAsync(cancellationToken).ConfigureAwait(false);

            if (_options.EnableIdempotence && _options.TransactionalId is null && !_idempotentInitialized)
            {
                await InitIdempotentProducerAsync(cancellationToken).ConfigureAwait(false);
            }

            await _telemetryManager.StartAsync(cancellationToken).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_initLock);
        }
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> if the producer has not been initialized.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfNotInitialized()
    {
        if (!_initialized)
        {
            ThrowNotInitialized();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfProduceCannotStart(int transactionalGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }

        ThrowIfNotInitialized();

        ThrowIfTransactionCannotProduce(transactionalGeneration);
    }

    /// <summary>
    /// A transactional producer produces only inside an open transaction, as in Java
    /// (<c>TransactionManager.failIfNotReadyForSend</c>) and librdkafka. Outside one the broker
    /// would open a transaction the producer does not track: it would join the next transaction
    /// or be aborted at <c>transaction.timeout.ms</c> after its produce reported success. This
    /// also covers KIP-1050 fail-fast, so the caller must abort (abortable) or close the producer
    /// (fatal) before continuing. An admitted produce also marks the transaction as not empty
    /// (<see cref="MarkTransactionWorkAttempted"/>). Two volatile reads on the hot path, for
    /// transactional producers only.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfTransactionCannotProduce(int transactionalGeneration)
    {
        if (_options.TransactionalId is null)
        {
            return;
        }

        TransactionState txnState = _transactionState;
        if (txnState != TransactionState.InTransaction)
        {
            ThrowTransactionCannotProduce(txnState);
        }

        MarkTransactionWorkAttempted(transactionalGeneration);
    }

    /// <summary>
    /// Records that the transaction <paramref name="transactionalGeneration"/> was admitted in is not
    /// empty from the caller's side (<see cref="ThrowIfAllWorkFailedBeforeSend"/>). One volatile read
    /// per message and one write per transaction, so the field's cache line stays shared between
    /// produce threads.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkTransactionWorkAttempted(int transactionalGeneration)
    {
        if (Volatile.Read(ref _transactionWorkAttemptedGeneration) != transactionalGeneration)
        {
            AdvanceTransactionWorkAttemptedGeneration(transactionalGeneration);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AdvanceTransactionWorkAttemptedGeneration(int transactionalGeneration)
    {
        int observed = Volatile.Read(ref _transactionWorkAttemptedGeneration);

        // Wrap-safe "newer than": a stale generation never replaces a later transaction's mark.
        while (unchecked(transactionalGeneration - observed) > 0)
        {
            int previous = Interlocked.CompareExchange(
                ref _transactionWorkAttemptedGeneration,
                transactionalGeneration,
                observed);
            if (previous == observed)
            {
                return;
            }

            observed = previous;
        }
    }

    /// <summary>
    /// Captures the transactional append generation for a produce that is about to leave the
    /// synchronous path (to await serializer preparation, topic metadata, an async serializer or a
    /// retry delay, or to queue for an append worker). When the produce resumes,
    /// <see cref="ThrowIfTransactionAbortedSince"/> (or the append worker) rejects it with
    /// <see cref="ProduceErrorKind.TransactionAborted"/> if an abort started in between, so a record
    /// of the aborted transaction never lands outside it or in the next one after the abort
    /// reopens appends. The generation is read before the state: an abort writes
    /// AbortingTransaction before it advances the generation, so a produce that sees any other
    /// state holds the pre-abort value, and one that sees AbortingTransaction (admitted just before
    /// the abort began) gets a value that no generation will ever match again. A non-transactional
    /// producer gets <see cref="RecordAccumulator.NoTransactionalGeneration"/>, which every check
    /// skips. Slow paths only.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CaptureTransactionalAppendGeneration()
    {
        if (_options.TransactionalId is null)
        {
            return RecordAccumulator.NoTransactionalGeneration;
        }

        int generation = _accumulator.TransactionalAppendGeneration;
        return _transactionState == TransactionState.AbortingTransaction ? generation - 1 : generation;
    }

    /// <summary>
    /// The transactional append generation a produce is admitted in, read before its state check
    /// (<see cref="ThrowIfProduceCannotStart"/>): an abort writes AbortingTransaction before it
    /// advances the generation, so a produce the check admits holds the pre-abort value. It is
    /// carried to the accumulator's append commit point, which rejects the record under the
    /// partition lock if an abort has started since, however long serialization, interceptors
    /// or a queue held it. A non-transactional producer gets
    /// <see cref="RecordAccumulator.NoTransactionalGeneration"/>, which the commit point skips
    /// with one constant comparison.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadAdmissionTransactionalGeneration()
    {
        return _options.TransactionalId is null
            ? RecordAccumulator.NoTransactionalGeneration
            : _accumulator.TransactionalAppendGeneration;
    }

    private void ThrowIfTransactionAbortedSince(int generation)
    {
        if (generation != RecordAccumulator.NoTransactionalGeneration
            && generation != _accumulator.TransactionalAppendGeneration)
        {
            throw RecordAccumulator.CreateStaleTransactionalAppendException();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowTransactionCannotProduce(TransactionState txnState)
    {
        throw CreateTransactionCannotProduceException(txnState);
    }

    /// <summary>The error that refuses a produce in <paramref name="txnState"/> (anything but InTransaction).</summary>
    private Exception CreateTransactionCannotProduceException(TransactionState txnState)
    {
        if (txnState == TransactionState.AbortableError)
        {
            return CreateAbortableTransactionError("Cannot produce");
        }

        if (txnState == TransactionState.FatalError)
        {
            return CreateFatalTransactionError("Cannot produce");
        }

        string message = txnState switch
        {
            TransactionState.Uninitialized =>
                "Cannot produce: transactions are not initialized. Call InitTransactionsAsync(), then BeginTransaction(), before producing.",
            TransactionState.Ready =>
                "Cannot produce: no transaction is open. Call BeginTransaction() before producing.",
            // The prepare also fences produces admitted before it that have not appended yet
            // (KafkaProducer.PrepareCurrentTransaction).
            TransactionState.PreparedTransaction =>
                "Cannot produce: the current transaction is prepared. Only commit, abort, or complete are permitted.",
            // The commit also fences produces admitted before it that have not appended yet
            // (KafkaProducer.CommitTransactionAsync).
            TransactionState.CommittingTransaction =>
                "Cannot produce: the current transaction is being committed.",
            // The accumulator also rejects an append that passed this check before the abort
            // began (RecordAccumulator.CloseTransactionalAppends).
            TransactionState.AbortingTransaction =>
                "Cannot produce: the current transaction is being aborted.",
            _ => $"Cannot produce in transaction state {txnState}."
        };

        return new TransactionException(ErrorCode.InvalidTxnState, message)
        {
            TransactionalId = _options.TransactionalId
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfFatalTransactionError(string operation)
    {
        if (_transactionState == TransactionState.FatalError)
        {
            ThrowFatalTransactionError(operation);
        }
    }

    /// <summary>
    /// Exception filter for the transactional operations: an operation that leaves the producer
    /// fatal (an EndTxn or InitProducerId request written and never answered, for example)
    /// surfaces an error that must report <see cref="KafkaException.IsFatal"/>. Always returns
    /// <see langword="false"/>, so the exception propagates unchanged. Error paths only.
    /// </summary>
    internal bool MarkFatalIfTransactionFatal(Exception exception)
    {
        if (exception is KafkaException kafkaException
            && _transactionState == TransactionState.FatalError)
        {
            kafkaException.MarkFatal();
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowFatalTransactionError(string operation)
    {
        throw CreateFatalTransactionError(operation);
    }

    private FatalTransactionException CreateFatalTransactionError(string operation)
    {
        return new(_lastTransactionError, $"{operation}: the producer is in a fatal error state and must be closed.")
        {
            TransactionalId = _options.TransactionalId
        };
    }

    /// <summary>
    /// Commit and prepare must refuse an abortable transaction exactly as produce does: records
    /// that failed are not part of it, so completing it would commit a partial transaction
    /// (Java's <c>maybeFailWithError</c>). Only an abort clears the state.
    /// </summary>
    internal void ThrowIfAbortableTransactionError(string operation)
    {
        if (_transactionState != TransactionState.AbortableError)
        {
            return;
        }

        throw CreateAbortableTransactionError(operation);
    }

    /// <summary>
    /// The error that refuses an operation of an abortable transaction. When a failed batch made it
    /// abortable, that batch's failure is the inner exception, so the caller sees which records
    /// were lost and why, and the error code is that failure's (a later abortable transition may
    /// have recorded another code in <see cref="_lastTransactionError"/>).
    /// </summary>
    private AbortableTransactionException CreateAbortableTransactionError(string operation)
    {
        string message = $"{operation}: the current transaction has an abortable error and must be aborted.";
        Exception? batchFailure = Volatile.Read(ref _transactionBatchFailure);
        return batchFailure is null
            ? new AbortableTransactionException(_lastTransactionError, message)
            {
                TransactionalId = _options.TransactionalId
            }
            : new AbortableTransactionException(
                TransactionErrorClassifier.GetFailedBatchErrorCode(batchFailure), message, batchFailure)
            {
                TransactionalId = _options.TransactionalId
            };
    }

    private static ArgumentOutOfRangeException NegativePartitionException(int partition)
    {
        return new ArgumentOutOfRangeException(
            nameof(partition), partition, "The partition must not be negative. Leave it unset to use the partitioner.");
    }

    /// <summary>
    /// A faulted result, not a throw, like the other failures of one record: ProduceAllAsync
    /// still sends the remaining records.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ValueTask<RecordMetadata> NegativePartitionResult(int partition)
    {
        return new ValueTask<RecordMetadata>(
            Task.FromException<RecordMetadata>(NegativePartitionException(partition)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotInitialized()
    {
        throw new InvalidOperationException(
            "Call InitializeAsync() or use BuildAsync() before producing messages.");
    }

    /// <summary>
    /// Async slow path for fire-and-forget produce when topic metadata is not cached.
    /// Fetches metadata asynchronously, serializes, and appends to the accumulator.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask FireAsyncSlow(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        SerializerPreparationLease preparationLease,
        int transactionalGeneration)
    {
        // transactionalGeneration was read at admission: an abort that starts while the metadata
        // fetch is pending rejects this record at the append commit point.
        try
        {
            TopicInfo? topicInfo = await GetTopicForFireAsync(message.Topic).ConfigureAwait(false);
            if (topicInfo is null || topicInfo.PartitionCount == 0)
            {
                Exception ex = NoUsablePartitionsException(message.Topic, topicInfo);
                OnProduceFailedBeforeAppend(ex, transactionalGeneration);
                LogFireAndForgetMetadataFetchFailed(ex, message.Topic);
                return;
            }

            ProducerThreadCache cache = GetOrCreateCache();
            long nowMs = MonotonicClock.GetMilliseconds();
            UpdateCachedTopicInfo(message.Topic, topicInfo, cache, nowMs);
            ThrowIfTransactionAbortedSince(transactionalGeneration);

            bool appendResult = await (_keyPreparer is null && _valuePreparer is null
                ? SerializeAndAppendFromSpansAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    headers,
                    message.Partition,
                    message.Timestamp?.ToUnixTimeMilliseconds(),
                    topicInfo,
                    callback: null,
                    transactionalGeneration,
                    cache,
                    nowMs)
                : SerializePreparedAndAppendFromSpansAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    headers,
                    message.Partition,
                    message.Timestamp?.ToUnixTimeMilliseconds(),
                    topicInfo,
                    callback: null,
                    transactionalGeneration,
                    cache,
                    nowMs,
                    in preparationLease)).ConfigureAwait(false);

            if (!appendResult)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (KafkaTimeoutException ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            if (activity is not null)
            {
                Diagnostics.DekafDiagnostics.RecordException(activity, ex);
            }

            throw;
        }
        catch (Exception ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            LogFireAndForgetProduceFailed(ex, message.Topic);
        }
        finally
        {
            headers?.RemoveDeferredTraceContext(activity);
            activity?.Dispose();
        }
    }

    /// <summary>
    /// Builds the exception to throw when a topic has no usable partition metadata. When the cause
    /// is an authorization error, returns an <see cref="AuthorizationException"/> (via
    /// <see cref="KafkaException.FromErrorCode"/>) so callers can catch it specifically; otherwise a
    /// <see cref="ProduceException"/> with the topic's error code, if the broker reported one.
    /// </summary>
    private static Exception NoUsablePartitionsException(string topic, TopicInfo? topicInfo)
    {
        if (topicInfo is not null &&
            topicInfo.ErrorCode is ErrorCode.TopicAuthorizationFailed or ErrorCode.ClusterAuthorizationFailed)
        {
            return KafkaException.FromErrorCode(topicInfo.ErrorCode,
                $"Cannot produce to topic '{topic}': {topicInfo.ErrorCode}");
        }

        if (topicInfo is not null && topicInfo.ErrorCode != ErrorCode.None)
        {
            return new ProduceException(
                topicInfo.ErrorCode,
                $"Cannot produce to topic '{topic}': {topicInfo.ErrorCode}",
                isRetriable: false)
            {
                Topic = topic
            };
        }

        return new ProduceException($"Topic '{topic}' not found or has no partitions") { Topic = topic };
    }

    /// <summary>
    /// Async slow path for fire-and-forget produce with delivery callback when metadata is not cached.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask ProduceAsyncWithCallbackSlow(
        ProducerMessage<TKey, TValue> message,
        long? explicitTimestampMs,
        Action<RecordMetadata, Exception?> deliveryHandler,
        SerializerPreparationLease preparationLease,
        int transactionalGeneration)
    {
        // transactionalGeneration was read at admission: an abort that starts while the metadata
        // fetch is pending rejects this record at the append commit point.
        try
        {
            TopicInfo? topicInfo = await GetTopicForFireAsync(message.Topic).ConfigureAwait(false);
            if (topicInfo is null || topicInfo.PartitionCount == 0)
            {
                throw NoUsablePartitionsException(message.Topic, topicInfo);
            }

            ProducerThreadCache cache = GetOrCreateCache();
            long nowMs = MonotonicClock.GetMilliseconds();
            UpdateCachedTopicInfo(message.Topic, topicInfo, cache, nowMs);
            ThrowIfTransactionAbortedSince(transactionalGeneration);

            bool appendResult = await (_keyPreparer is null && _valuePreparer is null
                ? SerializeAndAppendFromSpansAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    message.Headers,
                    message.Partition,
                    explicitTimestampMs,
                    topicInfo,
                    deliveryHandler,
                    transactionalGeneration,
                    cache,
                    nowMs)
                : SerializePreparedAndAppendFromSpansAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    message.Headers,
                    message.Partition,
                    explicitTimestampMs,
                    topicInfo,
                    deliveryHandler,
                    transactionalGeneration,
                    cache,
                    nowMs,
                    in preparationLease)).ConfigureAwait(false);

            if (!appendResult)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (Exception ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            // Deliver exception to callback
            try
            {
                deliveryHandler(default, ex);
            }
            catch (Exception cbEx)
            {
                LogBatchCleanupStepFailed(cbEx);
            }
        }
    }

    /// <summary>
    /// Serializes key/value to thread-local buffers and appends to the accumulator.
    /// Non-async to allow ReadOnlySpan usage — returns ValueTask for hot/cold path split.
    /// </summary>
    private ValueTask<bool> SerializeAndAppendFromSpansAsync(
        string topic, TKey? key, TValue value, Headers? headers, int? partition, long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs)
    {
        if (_producesRecordHeaders)
        {
            return SerializeAndAppendWithRecordHeadersAsync(
                topic, key, value, headers, partition, explicitTimestampMs, topicInfo, callback, transactionalGeneration,
                cache, nowMs);
        }

        bool keyIsNull = key is null;
        ReadOnlySpan<byte> keySpan = ReadOnlySpan<byte>.Empty;

        if (!keyIsNull)
        {
            keySpan = SerializeKeyToSpan(key!, topic, headers, cache, default);
        }

        bool valueIsNull = value is null;
        ReadOnlySpan<byte> valueSpan = ReadOnlySpan<byte>.Empty;

        if (!valueIsNull)
        {
            valueSpan = SerializeValueToSpan(value!, topic, headers, cache, default);
        }

        int resolvedPartition = ResolvePartition(
            topic, partition, keySpan, keyIsNull, topicInfo.PartitionCount, out int batchCompletionPartitionCount);

        long timestampMs = explicitTimestampMs ?? GetFastTimestampMs(cache, nowMs);

        return AppendSerializedAsync(
            topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
            headers, callback, batchCompletionPartitionCount, transactionalGeneration);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> SerializeAndAppendWithRecordHeadersAsync(
        string topic, TKey? key, TValue value, Headers? headers, int? partition, long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs)
    {
        Headers? serializationHeaders = PrepareSerializationHeaders(
            headers, cache, out Headers.Checkpoint headerCheckpoint, out bool usesHeaderWorkspace);
        try
        {
            if (partition is null && _usesCustomPartitioner)
            {
                return SerializeAndAppendWithCustomPartitionerAsync(
                    topic, key, value, serializationHeaders, explicitTimestampMs, topicInfo, callback, transactionalGeneration,
                    cache, nowMs);
            }

            bool keyIsNull = key is null;
            ReadOnlySpan<byte> keySpan = ReadOnlySpan<byte>.Empty;

            if (!keyIsNull)
            {
                keySpan = SerializeKeyToSpan(key!, topic, serializationHeaders, cache, default);
            }

            bool valueIsNull = value is null;
            ReadOnlySpan<byte> valueSpan = ReadOnlySpan<byte>.Empty;

            if (!valueIsNull)
            {
                valueSpan = SerializeValueToSpan(value!, topic, serializationHeaders, cache, default);
            }

            int resolvedPartition = ResolvePartition(
                topic, partition, keySpan, keyIsNull, topicInfo.PartitionCount, out int batchCompletionPartitionCount);

            long timestampMs = explicitTimestampMs ?? GetFastTimestampMs(cache, nowMs);

            return AppendSerializedAsync(
                topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                serializationHeaders, callback, batchCompletionPartitionCount, transactionalGeneration);
        }
        finally
        {
            RestoreSerializationHeaders(
                serializationHeaders, in headerCheckpoint, cache, usesHeaderWorkspace);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<bool> SerializeAndAppendWithCustomPartitionerAsync(
        string topic, TKey? key, TValue value, Headers? headers, long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs)
    {
        var preparationLease = default(SerializerPreparationLease);
        return SerializeAndAppendWithCustomPartitionerCoreAsync(
            topic, key, value, headers, explicitTimestampMs, topicInfo, callback, transactionalGeneration,
            cache, nowMs, in preparationLease);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<bool> SerializeAndAppendWithCustomPartitionerCoreAsync(
        string topic, TKey? key, TValue value, Headers? headers, long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs,
        in SerializerPreparationLease preparationLease)
    {
        SerializerPreparationAdmission keyPreparationAdmission = preparationLease.Key;
        SerializerPreparationAdmission valuePreparationAdmission = preparationLease.Value;
        bool keyIsNull = key is null;
        byte[]? retainedKeyBuffer = null;
        byte[]? keyBuffer = null;
        int keyLength = 0;
        if (!keyIsNull)
        {
            SerializeCustomPartitionerKey(
                topic, key!, headers, cache, in keyPreparationAdmission,
                out keyBuffer, out retainedKeyBuffer, out keyLength);
        }

        try
        {
            ReadOnlySpan<byte> keySpan = keyIsNull
                ? ReadOnlySpan<byte>.Empty
                : keyBuffer.AsSpan(0, keyLength);
            int resolvedPartition = ResolvePartition(
                topic,
                explicitPartition: null,
                keySpan,
                keyIsNull,
                topicInfo.PartitionCount,
                out int batchCompletionPartitionCount);

            // Serialize after the user partitioner returns: it may reenter produce and overwrite
            // this thread's reusable value buffer.
            bool valueIsNull = value is null;
            ReadOnlySpan<byte> valueSpan = ReadOnlySpan<byte>.Empty;
            if (!valueIsNull)
            {
                valueSpan = SerializeValueToSpan(value!, topic, headers, cache, in valuePreparationAdmission);
            }

            long timestampMs = explicitTimestampMs ?? GetFastTimestampMs(cache, nowMs);
            // AppendFromSpansAsync copies both spans before returning, including its slow path.
            return AppendSerializedAsync(
                topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                headers, callback, batchCompletionPartitionCount, transactionalGeneration);
        }
        finally
        {
            RestoreCustomPartitionerKeyBuffer(cache, ref retainedKeyBuffer);
        }
    }

    private ValueTask<bool> SerializePreparedAndAppendFromSpansAsync(
        string topic, TKey? key, TValue value, Headers? headers, int? partition, long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration,
        ProducerThreadCache cache,
        long nowMs,
        in SerializerPreparationLease preparationLease,
        bool recordHeadersPrepared = false)
    {
        if (_producesRecordHeaders && !recordHeadersPrepared)
        {
            Headers? serializationHeaders = PrepareSerializationHeaders(
                headers, cache, out Headers.Checkpoint headerCheckpoint, out bool usesHeaderWorkspace);
            try
            {
                return SerializePreparedAndAppendFromSpansAsync(
                    topic,
                    key,
                    value,
                    serializationHeaders,
                    partition,
                    explicitTimestampMs,
                    topicInfo,
                    callback,
                    transactionalGeneration,
                    cache,
                    nowMs,
                    in preparationLease,
                    recordHeadersPrepared: true);
            }
            finally
            {
                RestoreSerializationHeaders(
                    serializationHeaders, in headerCheckpoint, cache, usesHeaderWorkspace);
            }
        }

        if (partition is null && _usesCustomPartitioner)
        {
            return SerializeAndAppendWithCustomPartitionerCoreAsync(
                topic,
                key,
                value,
                headers,
                explicitTimestampMs,
                topicInfo,
                callback,
                transactionalGeneration,
                cache,
                nowMs,
                in preparationLease);
        }

        SerializerPreparationAdmission keyPreparationAdmission = preparationLease.Key;
        SerializerPreparationAdmission valuePreparationAdmission = preparationLease.Value;
        bool keyIsNull = key is null;
        ReadOnlySpan<byte> keySpan = ReadOnlySpan<byte>.Empty;

        if (!keyIsNull)
        {
            keySpan = SerializeKeyToSpan(key!, topic, headers, cache, in keyPreparationAdmission);
        }

        bool valueIsNull = value is null;
        ReadOnlySpan<byte> valueSpan = ReadOnlySpan<byte>.Empty;

        if (!valueIsNull)
        {
            valueSpan = SerializeValueToSpan(value!, topic, headers, cache, in valuePreparationAdmission);
        }

        int resolvedPartition = ResolvePartition(
            topic, partition, keySpan, keyIsNull, topicInfo.PartitionCount, out int batchCompletionPartitionCount);

        long timestampMs = explicitTimestampMs ?? GetFastTimestampMs(cache, nowMs);

        return AppendSerializedAsync(
            topic, resolvedPartition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
            headers, callback, batchCompletionPartitionCount, transactionalGeneration);
    }

    /// <summary>
    /// Awaits an in-flight append and disposes the activity on completion.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask FinishProduceAsync(
        ValueTask<bool> appendResult,
        Activity? activity,
        string topic,
        int transactionalGeneration)
    {
        try
        {
            bool result = await appendResult.ConfigureAwait(false);
            if (!result)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (KafkaTimeoutException ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            if (activity is not null)
            {
                Diagnostics.DekafDiagnostics.RecordException(activity, ex);
            }

            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            LogFireAndForgetProduceFailed(ex, topic);
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>
    /// Cold-path finish for the callback fire-and-forget overload.
    /// All exceptions are delivered to the callback rather than thrown.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask FinishProduceAsyncWithCallback(
        ValueTask<bool> appendResult,
        Action<RecordMetadata, Exception?> deliveryHandler,
        int transactionalGeneration)
    {
        try
        {
            bool result = await appendResult.ConfigureAwait(false);
            if (!result)
            {
                throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
            }
        }
        catch (Exception ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            try
            {
                deliveryHandler(default, ex);
            }
            catch (Exception cbEx)
            {
                LogBatchCleanupStepFailed(cbEx);
            }
        }
    }

    /// <summary>
    /// Initializes the idempotent producer by obtaining a producer ID from any broker.
    /// This enables sequence number assignment for duplicate detection without full transactions.
    /// </summary>
    private async ValueTask InitIdempotentProducerAsync(CancellationToken cancellationToken)
    {
        // Double-check under lock to prevent concurrent initialization
        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_transactionLock, nameof(KafkaProducer<TKey, TValue>), cancellationToken).ConfigureAwait(false);
        try
        {
            if (_idempotentInitialized)
            {
                return;
            }

            await RequestIdempotentProducerIdAsync(cancellationToken).ConfigureAwait(false);
            LogIdempotentProducerInitialized(_producerId, _producerEpoch);
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_transactionLock);
        }
    }

    /// <summary>
    /// Obtains a brand-new producer ID (epoch 0) from any broker and wires it into the accumulator.
    /// Shared by initial idempotent initialization and by <see cref="ResetIdempotentProducerIdAsync"/>,
    /// which replaces an ID whose epoch space is exhausted. The request never names the current
    /// producer ID/epoch: the broker allocates a fresh ID for every non-transactional
    /// <c>InitProducerId</c>, and Java's idempotent producer sends the same shape.
    /// Bounded by <c>MaxBlockMs</c>. Caller holds <see cref="_transactionLock"/>.
    /// </summary>
    private async ValueTask RequestIdempotentProducerIdAsync(CancellationToken cancellationToken)
    {
        long startedAt = Stopwatch.GetTimestamp();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (ArmIdempotentInitializationBudgetForTesting is { } armBudget)
        {
            armBudget(timeoutCts);
        }
        else
        {
            timeoutCts.CancelAfter(_options.MaxBlockMs);
        }

        CancellationToken initializationToken = timeoutCts.Token;
        Exception? lastFailure = null;
        KafkaException? noBrokers = null;
        int consecutiveFailures = 0;

        try
        {
            while (true)
            {
                initializationToken.ThrowIfCancellationRequested();

                // Non-transactional IDs can come from any broker. Try every known broker
                // before backing off, and pick up metadata changes on the next round.
                IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
                if (brokers.Count == 0)
                {
                    // Metadata can transiently name no broker (for example while every broker
                    // restarts). Refresh and re-read; a still-empty list falls through to the
                    // backoff below with nothing to try this round. The cause is recorded
                    // before the refresh: max.block.ms can expire inside it, and the timeout
                    // must then still name the missing brokers rather than the cancellation.
                    LogIdempotentInitializationNoBrokers();
                    if (lastFailure is null)
                    {
                        lastFailure = noBrokers ??= new KafkaException(
                            ErrorCode.BrokerNotAvailable,
                            "No brokers available for idempotent producer initialization");
                    }

                    await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, initializationToken)
                        .ConfigureAwait(false);
                    brokers = _metadataManager.Metadata.GetBrokers();
                }

                // Brokers are known again, whether this round's refresh or a background one
                // found them: withdraw the no-brokers cause, so a later stall against those
                // brokers does not blame brokers that existed. A real failure is kept.
                if (brokers.Count > 0 && ReferenceEquals(lastFailure, noBrokers))
                {
                    lastFailure = null;
                }

                bool refreshMetadata = false;
                for (int brokerIndex = 0; brokerIndex < brokers.Count; brokerIndex++)
                {
                    initializationToken.ThrowIfCancellationRequested();
                    int brokerId = brokers[brokerIndex].NodeId;
                    try
                    {
                        var request = new InitProducerIdRequest
                        {
                            TransactionalId = null,
                            TransactionTimeoutMs = -1,
                            ProducerId = -1,
                            ProducerEpoch = -1
                        };

                        InitProducerIdResponse response = await SendWithConnectionLeaseAsync<InitProducerIdRequest, InitProducerIdResponse>(
                                brokerId,
                                request,
                                initializationToken)
                            .ConfigureAwait(false);
                        initializationToken.ThrowIfCancellationRequested();

                        if (response.ErrorCode != ErrorCode.None)
                        {
                            throw KafkaException.FromErrorCode(response.ErrorCode,
                                $"Failed to initialize idempotent producer: {response.ErrorCode}");
                        }

                        PublishIdempotentProducerId(response.ProducerId, response.ProducerEpoch);
                        _idempotentInitialized = true;
                        return;
                    }
                    catch (Exception ex) when (RetryHelper.IsRetriableBrokerFailure(ex)
                        || TransportFailureClassifier.IsClientRoutingFailure(ex)
                        || IsRetiredConnectionFailure(ex))
                    {
                        // Not filtered on the token: a socket can report its failure after
                        // max.block.ms (or the caller) already cancelled, and the raw transport
                        // exception would then escape instead of the timeout that carries it. The
                        // checks at the top of both loops observe the cancellation.
                        // A routing failure is the pool's report on this one broker (no endpoint
                        // for it yet, or a broker that drops every connection while it restarts),
                        // so the next broker is still worth trying.
                        lastFailure = ex;
                        refreshMetadata |= TransportFailureClassifier.RequiresMetadataRefresh(ex);
                        LogIdempotentInitializationBrokerFailed(ex, brokerId);
                    }
                }

                // The pool had no endpoint for a broker the metadata names: only newer metadata
                // changes what the next round finds.
                if (refreshMetadata)
                {
                    await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, initializationToken)
                        .ConfigureAwait(false);
                }

                int retryDelayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    ++consecutiveFailures);
                await Task.Delay(retryDelayMs, initializationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new KafkaTimeoutException(
                TimeoutKind.Api,
                Stopwatch.GetElapsedTime(startedAt),
                TimeSpan.FromMilliseconds(_options.MaxBlockMs),
                $"InitProducerId failed to initialize the idempotent producer within MaxBlockMs ({_options.MaxBlockMs}ms).",
                lastFailure ?? ex);
        }
    }

    /// <summary>
    /// Publishes a producer ID/epoch pair to every reader of the idempotent producer state. The
    /// accumulator learns the new state first, since only the state it holds as current may
    /// restart a partition's sequence counter: for a new ID and for an epoch bump alike the
    /// counters are left alone and every partition restarts at 0 lazily, in the send loop, on its
    /// first send under the new state, once nothing it sent under the old state is unresolved
    /// (a retry with an unknown outcome keeps the old stamp the broker can still deduplicate).
    /// Then the per-field copies the
    /// accumulator stamps onto sealed batches are updated, and finally the combined snapshot the
    /// send loops key their stale-batch re-stamping and sequence restarts on. A sealed batch that
    /// tore across the per-field writes carries either the old ID or the old epoch, so the send
    /// loop's comparison against the snapshot catches and re-stamps it. Serialized by
    /// <see cref="_epochBumpLock"/> (re-entrant for the local bump, which already holds it) so a
    /// local bump can never interleave with a producer ID reset's publication.
    /// </summary>
    private void PublishIdempotentProducerId(long producerId, short producerEpoch)
    {
        lock (_epochBumpLock)
        {
            var state = new ProducerIdAndEpoch(producerId, producerEpoch);
            if (producerId != _producerId)
            {
                _accumulator.ResetSequenceNumbers(state);
            }
            else
            {
                _accumulator.PublishProducerState(state);
            }

            _producerId = producerId;
            _producerEpoch = producerEpoch;
            _accumulator.ProducerId = producerId;
            _accumulator.ProducerEpoch = producerEpoch;
            _idempotentProducerState = state;
        }
    }

    /// <summary>
    /// <para>
    /// Epoch recovery for idempotent (non-transactional) producers (Java-style, KIP-360), called by
    /// the send loops when the broker rejects a batch with <c>OutOfOrderSequenceNumber</c>,
    /// <c>InvalidProducerEpoch</c> or <c>UnknownProducerId</c>. Below <see cref="short.MaxValue"/> the
    /// epoch is bumped locally, without a network call, and the result completes synchronously.
    /// The broker accepts a new epoch for a partition only with sequence 0, from every partition
    /// it holds state for, so no counter is touched here: each partition restarts at 0 in the send
    /// loop on its next send under the new state, once nothing it sent under the old epoch is still
    /// on the wire (Java's <c>maybeUpdateProducerIdAndEpoch</c>). Restarting the other partitions
    /// here would put sequence 0 of the new epoch behind their old-epoch batches still in flight
    /// and reorder any that is retried. At <see cref="short.MaxValue"/> the epoch space of the
    /// producer ID is exhausted, and the ID is replaced through
    /// <see cref="ResetIdempotentProducerIdAsync"/> (Java's <c>resetIdempotentProducerId</c>)
    /// instead of failing the producer.
    /// </para>
    /// <para>
    /// Several send loops can report the same stale epoch for different partitions, and successors
    /// of a rejected batch report it after their head already triggered the bump. Only the first
    /// call bumps; the others receive the state it produced and re-stamp their batches from it.
    /// </para>
    /// </summary>
    internal ValueTask<ProducerIdAndEpoch> BumpEpochForRecoveryAsync(
        short expectedEpoch,
        ErrorCode reason,
        CancellationToken cancellationToken)
    {
        ProducerIdAndEpoch? bumped = null;

        // Multiple BrokerSenders can call this concurrently when different brokers
        // return OutOfOrderSequenceNumber simultaneously. Use lock to make the
        // check-and-increment atomic and prevent double epoch bumps.
        lock (_epochBumpLock)
        {
            // Already bumped (or the ID replaced) by another BrokerSender.
            if (_producerEpoch != expectedEpoch)
            {
                LogEpochAlreadyBumped(expectedEpoch, _producerEpoch);
                return new ValueTask<ProducerIdAndEpoch>(_idempotentProducerState);
            }

            if (_producerEpoch != short.MaxValue)
            {
                PublishIdempotentProducerId(_producerId, (short)(_producerEpoch + 1));
                LogProducerEpochBumped(_producerId, _producerEpoch);
                bumped = _idempotentProducerState;
            }
        } // lock (_epochBumpLock)

        if (bumped is null)
        {
            return ResetIdempotentProducerIdAsync(expectedEpoch, cancellationToken);
        }

        // Outside the lock: a metrics listener runs inline.
        DekafMetrics.RecordEpochBump(_options.ClientId, reason);
        return new ValueTask<ProducerIdAndEpoch>(bumped);
    }

    /// <summary>
    /// Replaces a producer ID whose epoch reached <see cref="short.MaxValue"/> with a brand-new ID
    /// (epoch 0) from <c>InitProducerId</c>. Every partition's sequence restarts at 0 because the
    /// broker holds no state for the new ID; batches already sealed under the old ID are re-stamped
    /// by the send loop's stale-state check before they are sent. Serialized by
    /// <see cref="_transactionLock"/>; <paramref name="exhaustedEpoch"/> lets a send loop that lost
    /// the race detect that another one already completed the reset.
    /// </summary>
    private async ValueTask<ProducerIdAndEpoch> ResetIdempotentProducerIdAsync(
        short exhaustedEpoch, CancellationToken cancellationToken)
    {
        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_transactionLock, nameof(KafkaProducer<TKey, TValue>), cancellationToken).ConfigureAwait(false);
        try
        {
            // Another BrokerSender completed the reset while this one waited for the lock.
            if (_producerEpoch != exhaustedEpoch)
            {
                LogEpochAlreadyBumped(exhaustedEpoch, _producerEpoch);
                return _idempotentProducerState;
            }

            long exhaustedProducerId = _producerId;
            LogIdempotentProducerEpochExhausted(exhaustedProducerId);
            await RequestIdempotentProducerIdAsync(cancellationToken).ConfigureAwait(false);
            LogIdempotentProducerIdReset(exhaustedProducerId, _producerId, _producerEpoch);
            DekafMetrics.RecordProducerIdReset(_options.ClientId);
            return _idempotentProducerState;
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_transactionLock);
        }
    }

    /// <summary>
    /// Serializes the key using a thread-local reusable buffer.
    /// Avoids PooledBufferWriter creation per message by reusing the same buffer.
    /// Data is copied to a right-sized pooled buffer for the batch.
    /// </summary>
    private PooledMemory SerializeKeyToPooled(TKey key, string topic, Headers? headers)
    {
        var preparationAdmission = default(SerializerPreparationAdmission);
        return SerializeKeyToPooled(key, topic, headers, in preparationAdmission);
    }

    private PooledMemory SerializeKeyToPooled(
        TKey key,
        string topic,
        Headers? headers,
        in SerializerPreparationAdmission preparationAdmission)
    {
        ReadOnlySpan<byte> serialized = SerializeKeyToSpan(
            key, topic, headers, GetOrCreateCache(), in preparationAdmission);

        // Copy to right-sized pooled buffer for batch storage
        return ReusableBufferWriter.CopyToPooledMemory(serialized);
    }

    /// <summary>
    /// Serializes the value using a thread-local reusable buffer.
    /// Avoids PooledBufferWriter creation per message by reusing the same buffer.
    /// Data is copied to a right-sized pooled buffer for the batch.
    /// </summary>
    private PooledMemory SerializeValueToPooled(TValue value, string topic, Headers? headers)
    {
        var preparationAdmission = default(SerializerPreparationAdmission);
        return SerializeValueToPooled(value, topic, headers, in preparationAdmission);
    }

    private PooledMemory SerializeValueToPooled(
        TValue value,
        string topic,
        Headers? headers,
        in SerializerPreparationAdmission preparationAdmission)
    {
        ReadOnlySpan<byte> serialized = SerializeValueToSpan(
            value, topic, headers, GetOrCreateCache(), in preparationAdmission);

        // Copy to right-sized pooled buffer for batch storage
        return ReusableBufferWriter.CopyToPooledMemory(serialized);
    }

    /// <summary>
    /// Serializes a key into this thread's reusable key buffer and returns the written bytes, or
    /// returns the caller's bytes directly for the built-in <c>byte[]</c> and
    /// <see cref="ReadOnlyMemory{T}"/> serdes, whose output is their input. Either span is valid
    /// only until the next produce on this thread or until the caller changes its buffer, so every
    /// caller copies it (into the batch arena or pooled memory) before the produce call returns.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> SerializeKeyToSpan(
        TKey key,
        string topic,
        Headers? headers,
        ProducerThreadCache cache,
        scoped in SerializerPreparationAdmission preparationAdmission)
    {
        if (_keyDirectBytes != DirectBytesSerde.None)
        {
            return GetDirectBytes(_keyDirectBytes, key);
        }

        var writer = new ReusableBufferWriter(ref cache.KeySerializationBuffer, DefaultKeyBufferSize);
        cache.SerializationContext.Topic = topic;
        cache.SerializationContext.Component = SerializationComponent.Key;
        cache.SerializationContext.Headers = headers;
        if (preparationAdmission.IsPrepared)
        {
            _keyPreparationAdmission!.SerializePrepared(
                key,
                ref writer,
                cache.SerializationContext,
                in preparationAdmission);
        }
        else
        {
            _keySerializer.Serialize(key, ref writer, cache.SerializationContext);
        }

        writer.UpdateBufferRef(ref cache.KeySerializationBuffer);
        return writer.WrittenSpan;
    }

    /// <summary>
    /// Value counterpart of <see cref="SerializeKeyToSpan"/>, with the same lifetime rules.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> SerializeValueToSpan(
        TValue value,
        string topic,
        Headers? headers,
        ProducerThreadCache cache,
        scoped in SerializerPreparationAdmission preparationAdmission)
    {
        if (_valueDirectBytes != DirectBytesSerde.None)
        {
            return GetDirectBytes(_valueDirectBytes, value);
        }

        var writer = new ReusableBufferWriter(ref cache.ValueSerializationBuffer, DefaultValueBufferSize);
        cache.SerializationContext.Topic = topic;
        cache.SerializationContext.Component = SerializationComponent.Value;
        cache.SerializationContext.Headers = headers;
        if (preparationAdmission.IsPrepared)
        {
            _valuePreparationAdmission!.SerializePrepared(
                value,
                ref writer,
                cache.SerializationContext,
                in preparationAdmission);
        }
        else
        {
            _valueSerializer.Serialize(value, ref writer, cache.SerializationContext);
        }

        writer.UpdateBufferRef(ref cache.ValueSerializationBuffer);
        return writer.WrittenSpan;
    }

    /// <summary>
    /// Returns the bytes a built-in pass-through serde would write for <paramref name="value"/>,
    /// without copying them. <paramref name="kind"/> was derived from the exact serializer type in
    /// the constructor, so <typeparamref name="T"/> is <c>byte[]</c> or
    /// <see cref="ReadOnlyMemory{T}"/> of <see cref="byte"/> respectively. Callers pass non-null values only.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> GetDirectBytes<T>(DirectBytesSerde kind, T value)
    {
        return kind == DirectBytesSerde.ByteArray
            ? Unsafe.As<T, byte[]>(ref value)
            : Unsafe.As<T, ReadOnlyMemory<byte>>(ref value).Span;
    }

    private static DirectBytesSerde GetDirectBytesSerde(object serializer)
    {
        return serializer switch
        {
            ByteArraySerde => DirectBytesSerde.ByteArray,
            RawBytesSerde => DirectBytesSerde.RawBytes,
            _ => DirectBytesSerde.None,
        };
    }

    /// <summary>
    /// Produce path used when an <see cref="IAsyncSerializer{T}"/> is configured (issue #2309).
    /// Reuses <see cref="ProduceInternalAsync"/> (which awaits async serializers per component)
    /// and ProduceAsyncSlow's completion/instrumentation handling.
    /// </summary>
    private async ValueTask<RecordMetadata> ProduceWithAsyncSerializationAsync(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        ProduceContinuationMode continuationMode,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        // See ProduceAfterPrepare: instrumented awaits interpose a state machine that must not
        // run inline on the broker ack thread.
        bool metricsEnabled = OperationScopedMetricsEnabled();
        if (continuationMode == ProduceContinuationMode.InlineWhenDirect && (activity is not null || metricsEnabled))
        {
            continuationMode = ProduceContinuationMode.Async;
        }

        bool runContinuationsAsynchronously = continuationMode == ProduceContinuationMode.Async;

        PooledValueTaskSource<RecordMetadata> completion = RentCompletion(runContinuationsAsynchronously);
        try
        {
            SerializerPreparationLease preparationLease = _keyPreparer is null && _valuePreparer is null
                ? default
                : await PrepareSerializersAsync(
                    message.Topic,
                    message.Key,
                    message.Value,
                    headers,
                    cancellationToken).ConfigureAwait(false);
            await ProduceInternalAsync(
                message,
                headers,
                completion,
                preparationLease,
                transactionalGeneration,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            headers?.RemoveDeferredTraceContext(activity);
            completion.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            OnAwaitedProduceFailedBeforeAppend(ex, transactionalGeneration);
            headers?.RemoveDeferredTraceContext(activity);
            completion.TrySetException(ex);
        }

        return await AwaitProduceCompletionAsync(
            completion, activity, metricsEnabled, message.Topic, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared cold-path tail for awaiting a produce completion with the correct instrumentation
    /// wrapper. Branch order is load-bearing: activity, then metrics, then bare cancellation.
    /// </summary>
    private static ValueTask<RecordMetadata> AwaitProduceCompletionAsync(
        PooledValueTaskSource<RecordMetadata> completion,
        Activity? activity,
        bool metricsEnabled,
        string topic,
        CancellationToken cancellationToken)
    {
        if (activity is not null)
        {
            return AwaitWithActivity(completion, activity, topic, cancellationToken);
        }

        if (metricsEnabled)
        {
            return AwaitWithMetrics(completion, topic, cancellationToken);
        }

        if (cancellationToken.CanBeCanceled)
        {
            return AwaitWithCancellation(completion, cancellationToken);
        }

        return completion.Task;
    }

    /// <summary>
    /// Runs an async serializer against a pooled, heap-safe buffer writer and detaches the result
    /// as <see cref="PooledMemory"/> (returned to the pool when the batch completes).
    /// </summary>
    private static async ValueTask<PooledMemory> SerializeToPooledAsync<T>(
        IAsyncSerializer<T> serializer,
        T value,
        string topic,
        SerializationComponent component,
        Headers? headers,
        CancellationToken cancellationToken)
    {
        var writer = AsyncSerializationBufferWriter.Rent();
        try
        {
            var context = new SerializationContext
            {
                Topic = topic,
                Component = component,
                Headers = headers
            };
            await serializer.SerializeAsync(value, writer, context, cancellationToken).ConfigureAwait(false);
            return writer.DetachWrittenMemory();
        }
        finally
        {
            AsyncSerializationBufferWriter.Return(writer);
        }
    }

    /// <summary>
    /// Fire-and-forget path with async serializers. Serializes on the async path, then appends
    /// through the accumulator's span/callback machinery — the same delivery-callback mechanism
    /// the synchronous fire-and-forget path uses, so handler dispatch, backpressure, and
    /// delivery-error accounting stay unified. The returned ValueTask completes when the message
    /// is appended (parity with FireAsync's append semantics).
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
#endif
    private async ValueTask FireWithAsyncSerializationAsync(
        ProducerMessage<TKey, TValue> message,
        Headers? headers,
        Activity? activity,
        long? explicitTimestampMs,
        Action<RecordMetadata, Exception?>? deliveryHandler,
        ValueTask<SerializerPreparationLease> preparation,
        int transactionalGeneration)
    {
        // transactionalGeneration was read at admission: an abort that starts while serializer
        // preparation, the metadata fetch or an async serializer is pending rejects this record
        // at the append commit point.
        using Activity? activityScope = activity;
        // This method awaits, so it can continue on another thread while the caller's thread keeps
        // producing. Only the header workspace, which is claimed and returned atomically, may use
        // the caller's cache after that. Everything else reads the current thread's cache.
        ProducerThreadCache headerWorkspaceCache = GetOrCreateCache();
        Headers? serializationHeaders = PrepareAsyncSerializationHeaders(
            headers, headerWorkspaceCache, out Headers.Checkpoint headerCheckpoint, out bool rentedHeaderWorkspace);
        try
        {
            SerializerPreparationLease preparationLease = preparation.IsCompletedSuccessfully
                ? preparation.Result
                : await preparation.ConfigureAwait(false);
            SerializerPreparationAdmission keyPreparationAdmission = preparationLease.Key;
            SerializerPreparationAdmission valuePreparationAdmission = preparationLease.Value;

            // Metadata: thread-local cache, then manager cache, then bounded fetch
            // (mirrors FireAsyncSlow).
            TopicInfo? topicInfo;
            if (!TryGetCachedTopicInfo(message.Topic, out topicInfo) &&
                !_metadataManager.TryGetCachedTopicMetadata(message.Topic, out topicInfo))
            {
                topicInfo = await GetTopicForFireAsync(message.Topic).ConfigureAwait(false);
            }

            if (topicInfo is null || topicInfo.PartitionCount == 0)
            {
                Exception metadataException = NoUsablePartitionsException(message.Topic, topicInfo);
                if (deliveryHandler is null)
                {
                    // Parity with FireAsyncSlow: log and drop rather than throw.
                    OnProduceFailedBeforeAppend(metadataException, transactionalGeneration);
                    LogFireAndForgetMetadataFetchFailed(metadataException, message.Topic);
                    return;
                }

                throw metadataException;
            }

            UpdateCachedTopicInfo(message.Topic, topicInfo);

            bool keyIsNull = message.Key is null;
            bool valueIsNull = message.Value is null;
            PooledMemory key = PooledMemory.Null;
            PooledMemory value = PooledMemory.Null;
            try
            {
                if (!keyIsNull)
                {
                    key = _asyncKeySerializer is not null
                        ? await SerializeToPooledAsync(
                            _asyncKeySerializer, message.Key!, message.Topic,
                            SerializationComponent.Key, serializationHeaders, CancellationToken.None).ConfigureAwait(false)
                        : SerializeKeyToPooled(
                            message.Key!,
                            message.Topic,
                            serializationHeaders,
                            in keyPreparationAdmission);
                }

                if (!valueIsNull)
                {
                    value = _asyncValueSerializer is not null
                        ? await SerializeToPooledAsync(
                            _asyncValueSerializer, message.Value!, message.Topic,
                            SerializationComponent.Value, serializationHeaders, CancellationToken.None).ConfigureAwait(false)
                        : SerializeValueToPooled(
                            message.Value!,
                            message.Topic,
                            serializationHeaders,
                            in valuePreparationAdmission);
                }

                ThrowIfTransactionAbortedSince(transactionalGeneration);
                bool appendResult = await AppendSerializedToAccumulatorAsync(
                    message.Topic, key, keyIsNull, value, valueIsNull,
                    serializationHeaders, message.Partition, explicitTimestampMs,
                    topicInfo, deliveryHandler, transactionalGeneration).ConfigureAwait(false);

                if (!appendResult)
                {
                    throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
                }
            }
            finally
            {
                // AppendFromSpansAsync copies the record data before any await, so the pooled
                // serialization arrays are no longer referenced once the append completes.
                key.Return();
                value.Return();
            }
        }
        catch (KafkaTimeoutException ex) when (deliveryHandler is null)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            // Metadata/BufferMemory backpressure timeout must propagate (parity with FireAsync).
            if (activity is not null)
            {
                Diagnostics.DekafDiagnostics.RecordException(activity, ex);
            }

            throw;
        }
        catch (Exception ex)
        {
            OnProduceFailedBeforeAppend(ex, transactionalGeneration);
            if (activity is not null)
            {
                Diagnostics.DekafDiagnostics.RecordException(activity, ex);
            }

            if (deliveryHandler is not null)
            {
                // Pre-append failure: deliver to the callback (parity with ProduceAsyncWithCallbackSlow).
                try
                {
                    deliveryHandler(default, ex);
                }
                catch (Exception cbEx)
                {
                    LogBatchCleanupStepFailed(cbEx);
                }
            }
            else
            {
                LogFireAndForgetProduceFailed(ex, message.Topic);
            }
        }
        finally
        {
            RestoreAsyncSerializationHeaders(
                serializationHeaders, in headerCheckpoint, headerWorkspaceCache, rentedHeaderWorkspace);
            headers?.RemoveDeferredTraceContext(activity);
        }
    }

    /// <summary>
    /// Appends already-serialized key/value bytes to the accumulator with an optional delivery
    /// callback. Non-async so the spans never enter an async frame; AppendFromSpansAsync copies
    /// the data before any await, so the caller may return the pooled arrays once the returned
    /// ValueTask completes.
    /// </summary>
    private ValueTask<bool> AppendSerializedToAccumulatorAsync(
        string topic,
        in PooledMemory key,
        bool keyIsNull,
        in PooledMemory value,
        bool valueIsNull,
        Headers? headers,
        int? explicitPartition,
        long? explicitTimestampMs,
        TopicInfo topicInfo,
        Action<RecordMetadata, Exception?>? callback,
        int transactionalGeneration)
    {
        ReadOnlySpan<byte> keySpan = key.Span;
        int partition = ResolvePartition(
            topic, explicitPartition, keySpan, keyIsNull, topicInfo.PartitionCount, out int batchCompletionPartitionCount);
        long timestampMs = explicitTimestampMs ?? GetFastTimestampMs(GetOrCreateCache());

        return AppendSerializedAsync(
            topic, partition, timestampMs, keySpan, keyIsNull, value.Span, valueIsNull,
            headers, callback, batchCompletionPartitionCount, transactionalGeneration);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeCustomPartitionerKey(
        string topic,
        TKey key,
        Headers? headers,
        ProducerThreadCache cache,
        in SerializerPreparationAdmission preparationAdmission,
        out byte[] keyBuffer,
        out byte[]? retainedBuffer,
        out int keyLength)
    {
        retainedBuffer = cache.KeySerializationBuffer;
        cache.KeySerializationBuffer = null;
        if (retainedBuffer is null && cache.SpareKeySerializationBuffers is { Count: > 0 } reentrantBuffers)
        {
            retainedBuffer = reentrantBuffers.Pop();
        }

        var writer = new ReusableBufferWriter(ref retainedBuffer, DefaultKeyBufferSize);
        try
        {
            var context = new SerializationContext
            {
                Topic = topic,
                Component = SerializationComponent.Key,
                Headers = headers,
            };
            if (preparationAdmission.IsPrepared)
            {
                _keyPreparationAdmission!.SerializePrepared(
                    key,
                    ref writer,
                    context,
                    in preparationAdmission);
            }
            else
            {
                _keySerializer.Serialize(key, ref writer, context);
            }

            keyLength = writer.WrittenCount;
            keyBuffer = writer.WrittenBuffer;
            writer.UpdateBufferRef(ref retainedBuffer);
        }
        catch
        {
            RestoreCustomPartitionerKeyBuffer(cache, ref retainedBuffer);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RestoreCustomPartitionerKeyBuffer(
        ProducerThreadCache cache,
        ref byte[]? retainedBuffer)
    {
        if (retainedBuffer is null)
        {
            return;
        }

        if (cache.KeySerializationBuffer is { } reentrantBuffer)
        {
            (cache.SpareKeySerializationBuffers ??= new Stack<byte[]>()).Push(reentrantBuffer);
        }

        cache.KeySerializationBuffer = retainedBuffer;
        retainedBuffer = null;
    }

    /// <summary>
    /// Gets a fast cached timestamp in milliseconds for fire-and-forget operations.
    /// Refreshes the cache approximately every millisecond to balance accuracy and performance.
    /// This is ~10x faster than DateTimeOffset.UtcNow for high-throughput scenarios.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetFastTimestampMs(ProducerThreadCache cache)
    {
        return GetFastTimestampMs(cache, MonotonicClock.GetMilliseconds());
    }

    /// <param name="cache">This thread's producer cache.</param>
    /// <param name="currentTicks">
    /// A <see cref="MonotonicClock"/> reading the caller already took for this record.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetFastTimestampMs(ProducerThreadCache cache, long currentTicks)
    {
        // Use a cheap monotonic counter to determine if we need to refresh.
        // TickCount64 increments every ~15.6ms on Windows, ~1ms on Linux, but checking
        // the difference is still much cheaper than calling DateTimeOffset.UtcNow.

        // Refresh if more than ~1ms has passed (or on first call when CachedTimestampTicks is 0)
        if (currentTicks - cache.CachedTimestampTicks > 1 || cache.CachedTimestampTicks == 0)
        {
            cache.CachedTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cache.CachedTimestampTicks = currentTicks;
        }

        return cache.CachedTimestampMs;
    }

    /// <summary>
    /// Rents a Header array from the pool and fills it from the Headers collection.
    /// Always uses ArrayPool to avoid per-message heap allocations.
    /// Returns the raw array and count to avoid boxing a wrapper struct to IReadOnlyList.
    /// </summary>
    /// <remarks>
    /// Assumes headers is non-null and non-empty; callers must guard before invoking.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RentAndFillHeaders(Headers headers, out Header[] pooledArray, out int headerCount)
    {
        int count = headers.SerializationCount;
        headerCount = count;

        // Use dedicated pool to prevent TLS accumulation from cross-thread return
        // (rented on producer thread, returned on BrokerSender thread in ReadyBatch.Cleanup)
        Header[] result = ProducerContainerPools.Headers.Rent(count);
        pooledArray = result;

        FillHeaders(headers, result);
    }

    /// <summary>
    /// Copies the record's serialization headers into <paramref name="destination"/> and detaches
    /// the deferred trace context from <paramref name="headers"/>, which the copy now carries.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillHeaders(Headers headers, Span<Header> destination)
    {
        headers.CopySerializationHeadersTo(destination);
        headers.RemoveDeferredTraceContext();
    }

    /// <summary>
    /// Appends a serialized record on the fire-and-forget path. CancellationToken.None is
    /// intentional: fire-and-forget callers have no per-call token, and MaxBlockMs inside
    /// ReserveMemoryAsync bounds backpressure with its own deadline.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<bool> AppendSerializedAsync(
        string topic,
        int partition,
        long timestampMs,
        ReadOnlySpan<byte> keySpan,
        bool keyIsNull,
        ReadOnlySpan<byte> valueSpan,
        bool valueIsNull,
        Headers? headers,
        Action<RecordMetadata, Exception?>? callback,
        int batchCompletionPartitionCount,
        int transactionalGeneration)
    {
        if (headers is null || headers.SerializationCount == 0)
        {
            return _accumulator.AppendFromSpansAsync(
                topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                headers: null, headerCount: 0, callback, CancellationToken.None,
                batchCompletionPartitionCount, transactionalGeneration);
        }

        return AppendSerializedWithHeadersAsync(
            topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
            headers, callback, batchCompletionPartitionCount, transactionalGeneration);
    }

    /// <summary>
    /// Header-bearing half of <see cref="AppendSerializedAsync"/>. Separate so that the stack
    /// header buffer, which the JIT zeroes on entry, costs nothing on headerless records.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> AppendSerializedWithHeadersAsync(
        string topic,
        int partition,
        long timestampMs,
        ReadOnlySpan<byte> keySpan,
        bool keyIsNull,
        ReadOnlySpan<byte> valueSpan,
        bool valueIsNull,
        Headers headers,
        Action<RecordMetadata, Exception?>? callback,
        int batchCompletionPartitionCount,
        int transactionalGeneration)
    {
#if NET
        int stackHeaderCount = headers.SerializationCount;
        if (stackHeaderCount <= HeaderStackBuffer.Capacity)
        {
            // The accumulator encodes these on its single-lock path and copies them into a
            // pooled array only when the record has to wait.
            HeaderStackBuffer buffer = default;
            Span<Header> borrowedHeaders = ((Span<Header>)buffer)[..stackHeaderCount];
            FillHeaders(headers, borrowedHeaders);
            return _accumulator.AppendFromSpansAsync(
                topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                borrowedHeaders, callback, batchCompletionPartitionCount, transactionalGeneration,
                CancellationToken.None);
        }
#endif

        RentAndFillHeaders(headers, out Header[] pooledHeaders, out int headerCount);
        return _accumulator.AppendFromSpansAsync(
            topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
            pooledHeaders, headerCount, callback, CancellationToken.None,
            batchCompletionPartitionCount, transactionalGeneration);
    }

    /// <summary>
    /// ProduceAsync fast path for a serialized record with headers: appends it synchronously, or
    /// under BufferMemory or admission-window backpressure hands it to the slow-path append worker.
    /// Separate so that the stack header buffer costs nothing on headerless records.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AppendOrEnqueueWithHeaders(
        string topic,
        int partition,
        long timestampMs,
        ReadOnlySpan<byte> keySpan,
        bool keyIsNull,
        ReadOnlySpan<byte> valueSpan,
        bool valueIsNull,
        Headers headers,
        PooledValueTaskSource<RecordMetadata> completion,
        int batchCompletionPartitionCount,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
#if NET
        int stackHeaderCount = headers.SerializationCount;
        if (stackHeaderCount <= HeaderStackBuffer.Capacity)
        {
            HeaderStackBuffer buffer = default;
            Span<Header> borrowedHeaders = ((Span<Header>)buffer)[..stackHeaderCount];
            FillHeaders(headers, borrowedHeaders);
            if (!_accumulator.TryAppendFromSpansWithCompletion(
                topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                borrowedHeaders, completion, batchCompletionPartitionCount, transactionalGeneration))
            {
                EnqueueSerializedAppend(
                    topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                    RecordAccumulator.RentPooledHeaders(borrowedHeaders), stackHeaderCount, completion,
                    batchCompletionPartitionCount, transactionalGeneration, cancellationToken);
            }

            return;
        }
#endif

        RentAndFillHeaders(headers, out Header[] pooledHeaders, out int headerCount);
        bool appended;
        try
        {
            appended = _accumulator.TryAppendFromSpansWithCompletion(
                topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                pooledHeaders, headerCount, completion, batchCompletionPartitionCount, transactionalGeneration);
        }
        catch
        {
            RecordAccumulator.ReturnPooledHeaders(pooledHeaders, headerCount);
            throw;
        }

        if (!appended)
        {
            EnqueueSerializedAppend(
                topic, partition, timestampMs, keySpan, keyIsNull, valueSpan, valueIsNull,
                pooledHeaders, headerCount, completion, batchCompletionPartitionCount,
                transactionalGeneration, cancellationToken);
        }
    }

    /// <summary>
    /// BufferMemory or admission-window backpressure on the ProduceAsync fast path: hands the
    /// already-serialized record to the slow-path append worker with the same rented completion
    /// instead of restarting on the async path, which allocated a ProducerMessage plus async state
    /// machines per message and re-serialized the record (issue #2444). The accumulator owns
    /// <paramref name="pooledHeaders"/> from this call on, including when it throws synchronously.
    /// </summary>
    private void EnqueueSerializedAppend(
        string topic,
        int partition,
        long timestampMs,
        ReadOnlySpan<byte> keySpan,
        bool keyIsNull,
        ReadOnlySpan<byte> valueSpan,
        bool valueIsNull,
        Header[]? pooledHeaders,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completion,
        int batchCompletionPartitionCount,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        _accumulator.EnqueueAppendFromSpans(
            topic,
            partition,
            timestampMs,
            keySpan,
            keyIsNull,
            valueSpan,
            valueIsNull,
            pooledHeaders,
            headerCount,
            completion,
            cancellationToken,
            batchCompletionPartitionCount,
            transactionalGeneration);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Keep routes through the final drain and release them even if teardown fails.
        using IDisposable? topicRegistration = _sharedTopicRegistration;
        DekafMetrics.UnregisterProducerState(_stateSource);

        if (_options.IsAutoTuned)
        {
            _memoryBudget.UnregisterProducer(this);
        }
        else
        {
            _memoryBudget.ReleaseExplicit(_options.BufferMemory);
        }

        long disposeStart = Stopwatch.GetTimestamp();
        LogProducerDisposing();
        _brokerCountDiscoveredRegistration.Dispose();

        // Time budget allocation within CloseTimeoutMs:
        //   40% → graceful flush (accumulator close + sender drain)
        //   ~48% → BrokerSender disposal (remaining minus cleanup reservation)
        //   ~12% → post-disposal cleanup (statistics, accumulator, pool, network)
        //
        // Previously the split was 50/50 and post-disposal cleanup had NO time budget,
        // so internal timeouts in the accumulator (10s) and connection pool (30s) could
        // cause DisposeAsync to far exceed CloseTimeoutMs.
        bool hasTimeout = _options.CloseTimeoutMs > 0;
        DateTimeOffset totalDeadline = hasTimeout
            ? DateTimeOffset.UtcNow.AddMilliseconds(_options.CloseTimeoutMs)
            : DateTimeOffset.MaxValue;
        int gracefulMs = hasTimeout ? (int)(_options.CloseTimeoutMs * 2L / 5) : 0;

        // Clamp before converting to int so large deadlines cannot overflow on older runtimes.
        // No deadline arithmetic is needed when the shutdown budgets are disabled.
        int RemainingMs()
        {
            return hasTimeout
                ? (int)Math.Clamp((totalDeadline - DateTimeOffset.UtcNow).TotalMilliseconds, 0, int.MaxValue)
                : 0;
        }

        using CancellationTokenSource shutdownCts = hasTimeout
            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(gracefulMs))
            : new CancellationTokenSource();
        bool gracefulShutdown = true;

        try
        {
            // 1. Flush accumulator and complete its channel - sender will process remaining batches
            await _accumulator.CloseAsync(shutdownCts.Token).ConfigureAwait(false);

            // 2. Wait for sender to drain remaining batches
            // CRITICAL: Don't cancel _senderCts yet - sender needs to process flushed batches
            // The sender exits naturally when Closed is set and all deques are drained
            if (hasTimeout)
            {
                await _senderTask.WaitAsync(shutdownCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _senderTask.ConfigureAwait(false);
            }

            // 3. Now safe to cancel linger loop (it's already exited or will exit soon)
            _senderCts.Cancel();
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown timed out - fall back to forceful shutdown
            gracefulShutdown = false;
            TimeSpan gracefulElapsed = Stopwatch.GetElapsedTime(disposeStart);
            double gracefulElapsedMs = gracefulElapsed.TotalMilliseconds;
            LogGracefulShutdownTimedOut(gracefulMs, gracefulElapsedMs);
        }
        catch
        {
            gracefulShutdown = false;
        }

        if (!gracefulShutdown)
        {
            // Forceful shutdown: cancel everything and fail pending batches.
            // Cancel BrokerSender loops FIRST so they start exiting immediately
            // while we wait for the main sender task — otherwise the sender task
            // can exit quickly but BrokerSender disposal still takes 5s each.
            //
            // Note: senders created by RerouteBatchToCurrentLeader between this
            // iteration and the disposal loop below won't have RequestCancellation
            // called. This is benign — they proceed directly to DisposeAsync which
            // performs the same cancellation internally. The do/while disposal loop
            // below will also discover senders added during earlier iterations,
            // since it re-checks _brokerSenders.Count after each round.
            foreach ((_, BrokerSender? sender) in _brokerSenders)
            {
                sender.RequestCancellation();
            }

            _senderCts.Cancel();

            // Force-fail all in-flight batches IMMEDIATELY after cancelling senders.
            // This unblocks any FlushAsync waiter (which waits for in-flight batches to exit)
            // and lets the sender loop's HasPendingWork() return false promptly,
            // so _senderTask exits without waiting for broker responses that will
            // never arrive. Previously this was done only after BrokerSender disposal,
            // meaning the sender task could hang for 5s waiting for in-flight work
            // that was already doomed.
            //
            // returnToPool: false — BrokerSender send loops are still running and hold
            // references to these batches (in carry-over, pending responses, etc.).
            // Returning to pool calls Reset() which nulls TopicPartition/RecordBatch,
            // causing NullReferenceException in the send loop. Pool return is deferred
            // to the second sweep at line ~2983 after BrokerSenders are disposed.
            _accumulator.ForceFailAllInFlightBatches(returnToPool: false);

            // Derive sender wait timeout from remaining time budget rather than hardcoding,
            // so the total dispose time never exceeds CloseTimeoutMs.
            int senderWaitMs = Math.Max(500, RemainingMs() / 3);

            try
            {
                if (hasTimeout)
                {
                    await _senderTask.WaitAsync(TimeSpan.FromMilliseconds(senderWaitMs)).ConfigureAwait(false);
                }
                else
                {
                    await _senderTask.ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore timeout or cancellation - we tried our best to complete gracefully
            }
        }

        // Wait for linger task to exit (it should be quick after cancellation).
        // Use a small slice of the remaining budget (capped at 1s).
        {
            int lingerWaitMs = Math.Min(1000, Math.Max(250, RemainingMs() / 4));
            try
            {
                if (hasTimeout)
                {
                    await _lingerTask.WaitAsync(TimeSpan.FromMilliseconds(lingerWaitMs)).ConfigureAwait(false);
                }
                else
                {
                    await _lingerTask.ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore
            }
        }

        // Dispose all per-broker senders in parallel to avoid O(N * timeout) sequential waits.
        // Each BrokerSender.DisposeAsync waits up to 5s for its send loop — with multiple brokers,
        // sequential disposal can exceed the caller's overall dispose budget.
        // Loop until no new senders were created during the iteration — a retry's
        // RerouteBatchToCurrentLeader callback could race with the _disposed guard and
        // create a new sender after we've started iterating.
        LogDisposingBrokerSenders(_brokerSenders.Count);
        int previousCount;
        do
        {
            previousCount = _brokerSenders.Count;
            var disposeTasks = new List<Task>(_brokerSenders.Count);
            foreach ((_, BrokerSender? sender) in _brokerSenders)
            {
                disposeTasks.Add(DisposeOneSenderAsync(sender));
            }

            // Derive broker disposal timeout from remaining time budget, reserving 20%
            // (min 2s) for post-disposal resource cleanup (accumulator, connection pool).
            int remaining = RemainingMs();
            int reservedForCleanup = Math.Max(2000, remaining / 5);
            int brokerDisposeMs = Math.Max(500, remaining - reservedForCleanup);

            try
            {
                // Wall-clock safety net derived from the remaining time budget.
                // Each BrokerSender.DisposeAsync has its own internal per-sender timeout,
                // so under normal parallel disposal the aggregate completes quickly.
                // This outer deadline only fires if something beyond the per-sender
                // timeout hangs (e.g., CancelAsync blocking on a slow callback).
                var disposeSendersTask = Task.WhenAll(disposeTasks);
                if (_ownsInfrastructure || !hasTimeout)
                {
                    await disposeSendersTask.ConfigureAwait(false);
                }
                else
                {
                    await disposeSendersTask
                        .WaitAsync(TimeSpan.FromMilliseconds(brokerDisposeMs))
                        .ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Per-sender exceptions are already swallowed and logged inside
                // DisposeOneSenderAsync, so this catch only fires when the aggregate
                // WaitAsync deadline expires. Senders may still be disposing in the
                // background — _brokerSenders.Clear() below drops our references,
                // accepting that their cleanup will finish asynchronously.
                LogBrokerSenderParallelDisposeTimedOut(_brokerSenders.Count);
            }
        } while (_brokerSenders.Count > previousCount);
        _brokerSenders.Clear();

        // Final orphan sweep: fail any batches still tracked as in-flight after all
        // BrokerSenders have been disposed. The earlier ForceFailAllInFlightBatches call
        // (in the forceful path) handles the common case; this second sweep catches batches
        // that entered the pipeline between the first sweep and BrokerSender disposal.
        _accumulator.ForceFailAllInFlightBatches();

        Task[] partitionEnrollmentTasks = _partitionEnrollmentTasks.Keys.ToArray();
        if (partitionEnrollmentTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(partitionEnrollmentTasks).ConfigureAwait(false);
            }
            catch
            {
                // Enrollment failures are surfaced to their parked batches.
            }
        }

        _senderCts.Dispose();
        _transactionLock.Dispose();
        _initLock.Dispose();

        // Post-disposal cleanup: apply budgets only when CloseTimeoutMs is positive.
        // Previously these disposals had no time budget, so their internal timeouts
        // (e.g., accumulator's 10s worker+batch wait, connection pool's 30s connection
        // timeout) could cause DisposeAsync to far exceed CloseTimeoutMs. With a positive
        // CloseTimeoutMs, each step is capped by the remaining time budget.

        // Dispose accumulator — fails any remaining batches if graceful shutdown failed.
        // Has internal 5s+5s timeouts for workers and in-flight batches, but at this point
        // BrokerSenders are already disposed so it should complete quickly.
        // Reserve half the remaining budget for subsequent disposals (pool, network).
        _appendWorkerCts.Cancel();
        await DisposeWithBudgetAsync(
            _accumulator.DisposeAsync(), Math.Max(500, RemainingMs() / 2), "accumulator").ConfigureAwait(false);
        _appendWorkerCts.Dispose();

        // Stop the inflight tracker's pruning timer to prevent callbacks after disposal.
        _inflightTracker.Dispose();

        // Dispose ValueTaskSource pool — prevents resource leaks (usually fast).
        await DisposeWithBudgetAsync(
            _valueTaskSourcePool.DisposeAsync(), Math.Max(200, RemainingMs() / 10), "valueTaskSourcePool").ConfigureAwait(false);

        int telemetryStopMs = Math.Max(200, Math.Min(5000, RemainingMs()));
        await DisposeWithBudgetAsync(
            _telemetryManager.StopAsync(hasTimeout
                ? TimeSpan.FromMilliseconds(telemetryStopMs)
                : Timeout.InfiniteTimeSpan),
            telemetryStopMs,
            "telemetry").ConfigureAwait(false);

        await DisposeWithBudgetAsync(
            _telemetryManager.DisposeAsync(), Math.Max(100, RemainingMs() / 10), "telemetryManager").ConfigureAwait(false);

        if (_ownsInfrastructure)
        {
            // Dispose metadata manager and connection pool in parallel.
            // Connection pool disposal waits up to ConnectionTimeout (30s default) per connection,
            // which can single-handedly exceed CloseTimeoutMs. Cap with remaining budget.
            await DisposeWithBudgetAsync(
                new ValueTask(Task.WhenAll(
                    _metadataManager.DisposeAsync().AsTask(),
                    _connectionPool.DisposeAsync().AsTask())),
                Math.Max(500, RemainingMs()),
                "network").ConfigureAwait(false);
        }

        double disposeElapsedMs = Stopwatch.GetElapsedTime(disposeStart).TotalMilliseconds;
        LogProducerDisposed(disposeElapsedMs, gracefulShutdown);
    }

    /// <summary>
    /// Disposes a single BrokerSender, swallowing and logging all exceptions by design.
    /// Individual sender failures must not prevent disposal of remaining senders or the
    /// producer itself — the caller runs these in parallel via Task.WhenAll.
    /// </summary>
    private async Task DisposeOneSenderAsync(BrokerSender sender)
    {
        try
        {
            await sender.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogDisposeBrokerSenderFailed(ex);
        }
    }

    /// <summary>
    /// Awaits a disposal ValueTask with a wall-clock timeout when CloseTimeoutMs is positive.
    /// Used during producer shutdown to prevent any single resource disposal from exceeding
    /// the remaining time budget.
    /// </summary>
    private async ValueTask DisposeWithBudgetAsync(ValueTask disposeTask, int budgetMs, string step)
    {
        try
        {
            if (_options.CloseTimeoutMs > 0)
            {
                await disposeTask.AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(budgetMs))
                    .ConfigureAwait(false);
            }
            else
            {
                await disposeTask.ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            LogPostDisposalStepTimedOut(step);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TimeoutException)
        {
            LogDisposalStepFailed(ex, step);
        }
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fire-and-forget produce failed for topic {Topic} (topic metadata fetch)")]
    private partial void LogFireAndForgetMetadataFetchFailed(Exception ex, string topic);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fire-and-forget produce failed for topic {Topic}")]
    private partial void LogFireAndForgetProduceFailed(Exception ex, string topic);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Producer interceptor {Interceptor} OnSend threw an exception")]
    private partial void LogInterceptorOnSendFailed(Exception ex, string interceptor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Producer interceptor {Interceptor} OnAcknowledgement threw an exception")]
    private partial void LogInterceptorOnAcknowledgementFailed(Exception ex, string interceptor);

    [LoggerMessage(Level = LogLevel.Debug, Message = "InitProducerId retriable error ({ErrorCode}, attempt {Attempt}), retrying in {Delay}ms")]
    private partial void LogInitProducerIdRetriableError(ErrorCode errorCode, int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "InitProducerId got NotCoordinator (attempt {Attempt}), re-discovering coordinator")]
    private partial void LogInitProducerIdNotCoordinator(int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Initialized transactions: ProducerId={ProducerId}, Epoch={Epoch}")]
    private partial void LogTransactionsInitialized(long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Transaction coordinator not available ({ErrorCode}, attempt {Attempt}), retrying in {Delay}ms")]
    private partial void LogTransactionCoordinatorNotAvailable(ErrorCode errorCode, int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Found transaction coordinator {NodeId} for {TransactionalId}")]
    private partial void LogTransactionCoordinatorFound(int nodeId, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "AddPartitionsToTxn retriable error (attempt {Attempt}), retrying in {Delay}ms")]
    private partial void LogAddPartitionsToTxnRetriableError(int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "AddPartitionsToTxn transport failure (attempt {Attempt}), retrying in {Delay}ms")]
    private partial void LogAddPartitionsToTxnTransportRetry(int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Polling the coordinator for the previous transaction's completion failed for {TransactionalId}; the next produce proceeds without waiting")]
    private partial void LogPreviousTransactionCompletionPollFailed(Exception exception, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "EndTxn retriable error ({ErrorCode}, attempt {Attempt}), retrying in {Delay}ms")]
    private partial void LogEndTxnRetriableError(ErrorCode errorCode, int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "EndTxn got NotCoordinator (attempt {Attempt}), re-discovering coordinator")]
    private partial void LogEndTxnNotCoordinator(int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Not sending EndTxn (committed: {Committed}) for transactional id {TransactionalId}: no partitions or offsets joined the transaction")]
    private partial void LogEndTxnSkippedForEmptyTransaction(bool committed, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error in linger loop")]
    private partial void LogLingerLoopError(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Initialized idempotent producer: ProducerId={ProducerId}, Epoch={Epoch}")]
    private partial void LogIdempotentProducerInitialized(long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Idempotent InitProducerId failed on broker {BrokerId}; trying remaining brokers before retrying")]
    private partial void LogIdempotentInitializationBrokerFailed(Exception exception, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Idempotent InitProducerId found no brokers in metadata; refreshing metadata before retrying")]
    private partial void LogIdempotentInitializationNoBrokers();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transport failure during {Operation} for transactional id {TransactionalId} (attempt {Attempt}); retrying in {Delay}ms")]
    private partial void LogControlPlaneTransportRetry(Exception exception, string operation, string? transactionalId, int attempt, int delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transaction coordinator {CoordinatorId} for {TransactionalId} is unreachable during AddOffsetsToTxn; re-discovering the coordinator before SendOffsetsToTransaction retries")]
    private partial void LogAddOffsetsToTxnCoordinatorUnreachable(Exception exception, int coordinatorId, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Best-effort metadata refresh between TxnOffsetCommit retries failed for transactional id {TransactionalId}; retrying the commit with the cached metadata")]
    private partial void LogTransactionMetadataRefreshFailed(Exception exception, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Transactional producer {TransactionalId} moved to FatalError: a produce batch failed with {ErrorCode}")]
    private partial void LogTransactionalBatchFailedFatal(ErrorCode errorCode, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transaction {TransactionalId} moved to AbortableError: a produce batch failed with {ErrorCode}, so its records are not part of the transaction")]
    private partial void LogTransactionalBatchFailedAbortable(ErrorCode errorCode, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A record failed before it was queued ({ErrorCode}) for transactional id {TransactionalId}; the transaction cannot be committed")]
    private partial void LogTransactionalProduceFailedBeforeAppend(ErrorCode errorCode, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignoring failed batch ({ErrorCode}) of transactional producer {TransactionalId} stamped with producer ID {ProducerId} epoch {ProducerEpoch}: it belongs to an earlier, aborted transaction")]
    private partial void LogTransactionalBatchFailureFromEarlierEpochIgnored(
        ErrorCode errorCode, long producerId, short producerEpoch, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transaction {TransactionalId} moved to AbortableError: partition enrollment failed permanently and the affected records were not added to the transaction")]
    private partial void LogTransactionPartitionEnrollmentAbandoned(Exception exception, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort abort of transaction {TransactionalId} during disposal failed; the producer must abort explicitly before beginning another transaction")]
    private partial void LogTransactionDisposeAbortFailed(Exception exception, string? transactionalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Bumped producer epoch: ProducerId={ProducerId}, Epoch={Epoch}")]
    private partial void LogProducerEpochBumped(long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Information, Message = "Producer epoch space exhausted for ProducerId={ProducerId}; requesting a new producer ID")]
    private partial void LogIdempotentProducerEpochExhausted(long producerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replaced exhausted producer ID {OldProducerId} with ProducerId={ProducerId}, Epoch={Epoch}; all partition sequences restart at 0")]
    private partial void LogIdempotentProducerIdReset(long oldProducerId, long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Graceful shutdown timed out after {ElapsedMs:F0}ms (budget={Timeout}ms), forcing disposal")]
    private partial void LogGracefulShutdownTimedOut(int timeout, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to dispose broker sender")]
    private partial void LogDisposeBrokerSenderFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Parallel BrokerSender disposal timed out for {Count} senders")]
    private partial void LogBrokerSenderParallelDisposeTimedOut(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Post-disposal {Step} cleanup timed out, proceeding with remaining cleanup")]
    private partial void LogPostDisposalStepTimedOut(string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender for broker {BrokerId} send loop exited — replacing with fresh sender")]
    private partial void LogBrokerSenderReplaced(int brokerId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Batch routed: {Topic}-{Partition} -> broker {BrokerId}")]
    private partial void LogBatchRouted(string topic, int partition, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No leader cached for {Topic}-{Partition}, triggering metadata lookup")]
    private partial void LogNoLeaderCached(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Leader still unavailable for {Topic}-{Partition} after metadata lookup")]
    private partial void LogLeaderStillUnavailable(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Rerouted batch {Topic}-{Partition} to broker {BrokerId}")]
    private partial void LogReroutedBatch(string topic, int partition, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reroute blocked by disposal for {Topic}-{Partition}")]
    private partial void LogRerouteBlockedByDisposal(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Epoch already bumped by another thread: expected={ExpectedEpoch}, current={CurrentEpoch}")]
    private partial void LogEpochAlreadyBumped(short expectedEpoch, short currentEpoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Producer disposing: beginning graceful shutdown")]
    private partial void LogProducerDisposing();

    [LoggerMessage(Level = LogLevel.Information, Message = "Producer disposed in {ElapsedMs:F0}ms (graceful={Graceful})")]
    private partial void LogProducerDisposed(double elapsedMs, bool graceful);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing {Count} broker senders")]
    private partial void LogDisposingBrokerSenders(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Non-fatal exception during batch cleanup step (suppressed)")]
    private partial void LogBatchCleanupStepFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Non-fatal exception during {Step} disposal (suppressed)")]
    private partial void LogDisposalStepFailed(Exception exception, string step);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sender loop failed with unexpected exception")]
    private partial void LogSenderLoopFailed(Exception ex);

    #endregion

    void IBudgetedInstance.OnBudgetChanged(ulong newLimit)
    {
        _accumulator.SetMaxBufferMemory(newLimit);
    }
}

/// <summary>
/// Transaction implementation.
/// </summary>
/// <remarks>
/// Transactions are designed for single-threaded sequential use: only one transaction
/// can be active at a time per producer. State transitions use volatile semantics
/// rather than locks because the Kafka transaction API guarantees sequential access
/// (BeginTransaction → Produce/Commit/Abort → BeginTransaction).
/// </remarks>
internal sealed class Transaction<TKey, TValue> : ITransaction<TKey, TValue>
{
    private readonly KafkaProducer<TKey, TValue> _producer;

    // The transactional append generation this handle's transaction runs in, read when the
    // handle is created (BeginTransaction). Every produce through the handle carries it to the
    // append commit point, so a produce that passes this handle's checks while an abort starts is
    // rejected there instead of reading the post-abort generation at the producer's admission.
    private readonly int _transactionalGeneration;

    // The producer's owner token for this handle's transaction (see
    // KafkaProducer.TransactionOwnerToken). CompletePreparedTransactionAsync and the next
    // BeginTransaction retire it, so this handle cannot end or extend a transaction it does not own.
    private readonly int _ownerToken;
    private bool _committed;
    private bool _aborted;

    public Transaction(KafkaProducer<TKey, TValue> producer)
    {
        _producer = producer;
        _transactionalGeneration = producer.TransactionHandleGeneration;
        _ownerToken = producer.TransactionOwnerToken;
    }

    private void ThrowIfProducerDisposed()
    {
        if (_producer.IsDisposed)
        {
            throw new ObjectDisposedException(nameof(KafkaProducer<TKey, TValue>));
        }
    }

    public ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfCannotProduce();

            // Partition registration with AddPartitionsToTxn is handled automatically
            // by BrokerSender before the ProduceRequest is sent to the broker.
            return _producer.ProduceTransactionAsync(message, _transactionalGeneration, cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            return CanceledProduce(exception, cancellationToken);
        }
        catch (Exception exception)
        {
            return FaultedProduce(exception);
        }
    }

    public ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ThrowIfCannotProduce();

            // Componentwise fast path: no ProducerMessage allocation per message (issue #2471).
            // Partition registration with AddPartitionsToTxn is handled automatically
            // by BrokerSender before the ProduceRequest is sent to the broker.
            return _producer.ProduceTransactionAsync(topic, key, value, _transactionalGeneration, cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            return CanceledProduce(exception, cancellationToken);
        }
        catch (Exception exception)
        {
            return FaultedProduce(exception);
        }
    }

    private void ThrowIfCannotProduce()
    {
        ThrowIfTransactionUnusable("Cannot produce");
    }

    private void ThrowIfCannotSendOffsets()
    {
        const string Operation = "Cannot send offsets to transaction";
        ThrowIfTransactionUnusable(Operation);
        _producer.ThrowIfNotTransactionOwner(_ownerToken);
        // Offsets sent into an abortable transaction would be lost with it; Java refuses too.
        _producer.ThrowIfAbortableTransactionError(Operation);
    }

    private void ThrowIfTransactionUnusable(string operation)
    {
        ThrowIfProducerDisposed();
        _producer.ThrowIfFatalTransactionError(operation);

        if (_committed || _aborted)
        {
            throw new InvalidOperationException("Transaction is already completed");
        }

        _producer.ThrowIfInPreparedTransaction();
    }

    private static ValueTask<RecordMetadata> CanceledProduce(
        OperationCanceledException exception,
        CancellationToken cancellationToken)
    {
        CancellationToken canceledToken = exception.CancellationToken.IsCancellationRequested
            ? exception.CancellationToken
            : cancellationToken.IsCancellationRequested
                ? cancellationToken
                : new CancellationToken(canceled: true);
        return new ValueTask<RecordMetadata>(Task.FromCanceled<RecordMetadata>(canceledToken));
    }

    /// <summary>
    /// Preserves async-method exception timing: validation failures fault the returned
    /// ValueTask instead of escaping synchronously from ProduceAsync.
    /// </summary>
    private static ValueTask<RecordMetadata> FaultedProduce(Exception exception)
    {
        return new(Task.FromException<RecordMetadata>(exception));
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        return CommitCoreAsync(afterRequestWrittenAsync: null, cancellationToken);
    }

    internal ValueTask CommitAfterRequestWrittenAsync(
        Func<ValueTask> afterRequestWrittenAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(afterRequestWrittenAsync);
        return CommitCoreAsync(afterRequestWrittenAsync, cancellationToken);
    }

    private async ValueTask CommitCoreAsync(
        Func<ValueTask>? afterRequestWrittenAsync,
        CancellationToken cancellationToken)
    {
        ThrowIfProducerDisposed();
        _producer.ThrowIfFatalTransactionError("Cannot commit transaction");

        if (_committed || _aborted)
        {
            throw new InvalidOperationException("Transaction is already completed");
        }

        // Refuses an abortable transaction in the same step as the write: CommittingTransaction
        // would erase the error, including one a send loop reports while the commit starts.
        _producer.EnterTransactionState(
            TransactionState.CommittingTransaction,
            "Cannot commit transaction",
            refuseAbortable: true,
            _ownerToken);

        try
        {
            await _producer.CommitTransactionAsync(
                    afterRequestWrittenAsync,
                    cancellationToken)
                .ConfigureAwait(false);
            _committed = true;
        }
        catch (Exception ex) when (_producer.MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
        finally
        {
            FinalizeTransactionState();
        }
    }

    public async ValueTask<PreparedTransactionState> PrepareAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfProducerDisposed();
        _producer.ThrowIfFatalTransactionError("Cannot prepare transaction");

        if (_committed || _aborted)
        {
            throw new InvalidOperationException("Transaction is already completed");
        }

        _producer.ThrowIfNotTransactionOwner(_ownerToken);
        _producer.ThrowIfAbortableTransactionError("Cannot prepare transaction");

        try
        {
            await _producer.FlushAsync(cancellationToken).ConfigureAwait(false);
            _producer.ThrowIfTransactionFailedDuringFlush("Cannot prepare transaction");
            // Checks ownership again with the state write: the transaction may have ended during the flush.
            PreparedTransactionState preparedState = _producer.PrepareCurrentTransaction(_ownerToken);
            await _producer.FlushPreparedTransactionAsync(preparedState, _ownerToken, cancellationToken).ConfigureAwait(false);
            return preparedState;
        }
        catch (Exception ex) when (_producer.MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
    }

    /// <summary>
    /// Clears the transaction's partition set and returns the producer to
    /// <see cref="TransactionState.Ready"/> for the next transaction — unless ending the transaction
    /// left it in an error state, which the fail-fast produce guard relies on being preserved.
    /// </summary>
    private void FinalizeTransactionState()
    {
        _producer.FinalizeCompletedTransactionState();
    }

    public async ValueTask AbortAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfProducerDisposed();
        _producer.ThrowIfFatalTransactionError("Cannot abort transaction");

        if (_committed || _aborted)
        {
            throw new InvalidOperationException("Transaction is already completed");
        }

        _producer.EnterTransactionState(
            TransactionState.AbortingTransaction,
            "Cannot abort transaction",
            refuseAbortable: false,
            _ownerToken);

        try
        {
            await _producer.AbortTransactionAsync(cancellationToken).ConfigureAwait(false);

            _aborted = true;
        }
        catch (Exception ex) when (_producer.MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
        finally
        {
            // A completed abort resolves every abortable error of this transaction, including a
            // failed batch reported by a send loop while the abort was starting. A failed abort
            // keeps the error so the caller must abort again.
            _producer.FinalizeCompletedTransactionState(preserveAbortableError: !_aborted);
        }
    }

    public async ValueTask SendOffsetsToTransactionAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        string consumerGroupId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCannotSendOffsets();

        try
        {
            await _producer.SendOffsetsToTransactionInternalAsync(offsets, consumerGroupId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (_producer.MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
    }

    public async ValueTask SendOffsetsToTransactionAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        ConsumerGroupMetadata consumerGroupMetadata,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCannotSendOffsets();
        ArgumentNullException.ThrowIfNull(consumerGroupMetadata);

        try
        {
            await _producer.SendOffsetsToTransactionInternalAsync(
                    offsets,
                    consumerGroupMetadata,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (_producer.MarkFatalIfTransactionFatal(ex))
        {
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // A handle whose transaction ended through the producer must leave a newer transaction alone.
        if (!_committed && !_aborted && !_producer.IsDisposed
            && _producer.IsTransactionOwner(_ownerToken)
            && _producer._transactionState is TransactionState.InTransaction or TransactionState.AbortableError)
        {
            // Abort on dispose if not completed and a transaction is in progress or abortable
            try
            {
                await AbortAsync().ConfigureAwait(false);
            }
            catch (KafkaTimeoutException)
            {
                // Best-effort abort timed out. AbortAsync already preserved AbortableError
                // for a pre-write timeout or FatalError for an ambiguous in-flight outcome.
                // Keep that state so a new transaction cannot reuse the still-open broker transaction.
            }
            catch (TransactionException)
            {
                // Best-effort abort during disposal — if the broker rejects it, clean up state
                // and move on. Fatal responses remain sticky.
                _producer.FinalizeCompletedTransactionState(preserveAbortableError: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Disposal runs at the end of the caller's await-using block, usually while
                // another exception is already propagating; an unclassified abort failure must
                // not replace that exception.
                _producer.HandleDisposeAbortFailure(ex);
            }
        }
    }
}

/// <summary>
/// A buffer writer that writes to a provided reusable buffer.
/// Used with thread-local buffers to avoid per-message ArrayPool rentals.
/// After serialization, ToPooledMemory() copies data to a right-sized pooled buffer.
/// </summary>
#if !NET9_0_OR_GREATER
internal struct ReusableBufferWriter : IBufferWriter<byte>
#else
internal ref struct ReusableBufferWriter : IBufferWriter<byte>
#endif
{
    private byte[] _buffer;
    private int _written;

    public ReusableBufferWriter(ref byte[]? buffer, int initialCapacity)
    {
        _buffer = buffer ??= new byte[initialCapacity];
        _written = 0;
    }

    public readonly int WrittenCount => _written;

    public readonly ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    internal readonly byte[] WrittenBuffer => _buffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        _written += count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    /// <summary>
    /// Copies written data to a right-sized pooled buffer and returns it as PooledMemory.
    /// The reusable buffer remains available for the next serialization.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly PooledMemory ToPooledMemory()
    {
        return CopyToPooledMemory(WrittenSpan);
    }

    /// <summary>
    /// Copies <paramref name="data"/> to a right-sized pooled buffer (empty data is an empty,
    /// non-null value).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PooledMemory CopyToPooledMemory(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return new PooledMemory(null, 0, isNull: false);
        }

        // Rent exact-size buffer from ProducerDataPool to prevent cross-thread
        // TLS accumulation in ArrayPool<byte>.Shared (see ProducerDataPool docs).
        byte[] pooledArray = ProducerDataPool.BytePool.Rent(data.Length);
        data.CopyTo(pooledArray);
        return new PooledMemory(pooledArray, data.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        int remaining = _buffer.Length - _written;
        if (remaining < sizeHint)
        {
            Grow(sizeHint);
        }
    }

    // Maximum buffer size to prevent unbounded growth (1MB)
    private const int MaxBufferSize = 1024 * 1024;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int sizeHint)
    {
        int requiredSize = _written + sizeHint;

        // Cap growth at MaxBufferSize to prevent unbounded memory usage.
        // If a message exceeds 1MB, we still allocate enough for it but won't
        // persist that large buffer for reuse (it will be replaced on next message).
        int newSize = Math.Min(MaxBufferSize, Math.Max(_buffer.Length * 2, requiredSize));

        // If required size exceeds our cap, allocate exactly what's needed
        if (requiredSize > newSize)
        {
            newSize = requiredSize;
        }

        byte[] newBuffer = new byte[newSize];
        _buffer.AsSpan(0, _written).CopyTo(newBuffer);
        _buffer = newBuffer;
    }

    /// <summary>
    /// Updates the caller's buffer reference if growth occurred.
    /// Call this after serialization to preserve the grown buffer for reuse.
    /// If the buffer grew beyond MaxBufferSize, it's discarded to prevent
    /// permanent memory bloat from occasional large messages.
    /// </summary>
    public void UpdateBufferRef(ref byte[]? buffer)
    {
        // Don't persist oversized buffers - let them be GC'd
        // This prevents a single large message from permanently increasing memory
        if (_buffer.Length <= MaxBufferSize)
        {
            buffer = _buffer;
        }
        // else: buffer keeps its previous (smaller) value, oversized _buffer will be GC'd
    }
}

/// <summary>
/// A buffer writer that writes directly to an ArrayPool-rented array.
/// Eliminates the double-copy overhead of using ArrayBufferWriter followed by pool rental.
/// </summary>
/// <remarks>
/// <para>
/// This ref struct implements IBufferWriter&lt;byte&gt; and manages its own pooled array.
/// When serialization is complete, call ToPooledMemory() to get ownership of the array.
/// The caller is responsible for returning the array to the pool (via PooledMemory.Return()).
/// </para>
/// <para>
/// Being a ref struct provides compile-time safety: the buffer cannot be copied, stored in
/// fields, or escape the current scope, preventing resource management issues like double-return
/// to the pool or use-after-disposal.
/// </para>
/// </remarks>
internal ref struct PooledBufferWriter : IBufferWriter<byte>
{
    private byte[]? _buffer;
    private int _written;

    /// <summary>
    /// Creates a new PooledBufferWriter with the specified initial capacity.
    /// </summary>
    /// <param name="initialCapacity">Initial buffer size. Defaults to 256 bytes.</param>
    public PooledBufferWriter(int initialCapacity = 256)
    {
        _buffer = ProducerDataPool.BytePool.Rent(initialCapacity);
        _written = 0;
    }

    /// <summary>
    /// Gets the number of bytes written to the buffer.
    /// </summary>
    public readonly int WrittenCount => _written;

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (_buffer is null)
        {
            throw new ObjectDisposedException(nameof(PooledBufferWriter));
        }

        if (_written + count > _buffer.Length)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer");
        }

        _written += count;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (_buffer is null)
        {
            throw new ObjectDisposedException(nameof(PooledBufferWriter));
        }

        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        if (_buffer is null)
        {
            throw new ObjectDisposedException(nameof(PooledBufferWriter));
        }

        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    /// <summary>
    /// Converts the written data to a PooledMemory and transfers ownership of the buffer.
    /// After calling this method, this PooledBufferWriter instance should not be used.
    /// </summary>
    /// <returns>A PooledMemory containing the serialized data.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if ownership has already been transferred or disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PooledMemory ToPooledMemory()
    {
        if (_buffer is null)
        {
            throw new ObjectDisposedException(nameof(PooledBufferWriter));
        }

        var result = new PooledMemory(_buffer, _written);
        // Clear reference - ownership transferred to caller
        _buffer = null;
        _written = 0;
        return result;
    }

    /// <summary>
    /// Returns the buffer to the pool without creating a PooledMemory.
    /// Use this in error paths to prevent leaks.
    /// </summary>
    public void Dispose()
    {
        if (_buffer is not null)
        {
            // clearArray: false for performance — avoids unnecessary zero-fill overhead.
            // No security requirement: buffer holds serialized Kafka protocol bytes, not credentials.
            // Consistent with Grow() which also uses clearArray: false.
            ProducerDataPool.BytePool.Return(_buffer, clearArray: false);
            _buffer = null;
            _written = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        int remaining = _buffer!.Length - _written;
        if (remaining < sizeHint)
        {
            Grow(sizeHint);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int sizeHint)
    {
        // Calculate new size: at least double, but ensure it fits the requested size
        // Use checked arithmetic to detect overflow and cap at Array.MaxLength
        int currentLength = _buffer!.Length;
        int newSize;
        try
        {
            int doubled = checked(currentLength * 2);
            int required = checked(_written + sizeHint);
            newSize = Math.Max(doubled, required);
        }
        catch (OverflowException)
        {
            // On overflow, use the maximum array size
            newSize = Array.MaxLength;
        }

        // Ensure we don't exceed the maximum array size
        if (newSize > Array.MaxLength)
        {
            newSize = Array.MaxLength;
        }

        // If we can't grow anymore and current capacity isn't enough, throw
        if (newSize <= currentLength)
        {
            throw new InvalidOperationException("Cannot grow buffer: maximum size reached.");
        }

        byte[] newBuffer = ProducerDataPool.BytePool.Rent(newSize);

        // Copy existing data
        _buffer.AsSpan(0, _written).CopyTo(newBuffer);

        // Return old buffer - use clearArray: false for performance (avoids zero-fill overhead).
        // No security requirement: the buffer holds serialized protocol bytes, not credentials.
        byte[] oldBuffer = _buffer;
        _buffer = newBuffer;
        ProducerDataPool.BytePool.Return(oldBuffer, clearArray: false);
    }
}

/// <summary>
/// A built-in serde whose serialized form is exactly its input bytes.
/// </summary>
internal enum DirectBytesSerde : byte
{
    None,
    ByteArray,
    RawBytes,
}
