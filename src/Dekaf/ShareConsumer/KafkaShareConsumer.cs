using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Dekaf.Compression;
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
#if !NET9_0_OR_GREATER
using StringSet = System.Collections.Generic.IReadOnlyCollection<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using StringSet = System.Collections.Generic.IReadOnlySet<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.ShareConsumer;

/// <summary>
/// KIP-932 share consumer implementation. Provides queue-semantics consumption with
/// record-level acknowledgement. Records are acquired with locks and must be acknowledged
/// (accepted, released, or rejected).
/// </summary>
internal sealed partial class KafkaShareConsumer<TKey, TValue> :
    IKafkaShareBatchConsumer<TKey, TValue>,
    IApplicationTelemetryShareConsumer,
    IShareConsumerConfiguration,
    IProcessingRetryPolicySource,
    IHostedShareConsumer,
    IRawShareRecordAccessor,
    IKafkaClientInstanceIdentity,
    IKafkaClientStatusProvider
{
    private const int MaxDeserializerPreparationAttempts = 2;
    private readonly ShareConsumerOptions _options;
    // Explicit group configs applied once before joining; null when the broker settings are preserved.
    private readonly IReadOnlyList<Admin.ConfigAlter>? _groupConfigAlters;
    private readonly IDeserializer<TKey> _keyDeserializer;
    private readonly IDeserializer<TValue> _valueDeserializer;
    private readonly IAsyncDeserializerPreparer<TKey>? _keyDeserializerPreparer;
    private readonly IAsyncDeserializerPreparer<TValue>? _valueDeserializerPreparer;
    private readonly bool _hasDeserializerPreparers;
    private readonly bool _inputIsolatedDeserializers;
    private readonly RecordHeaderRoutingPlan? _recordHeaderRoutingPlan;
    private readonly Headers? _recordHeaderDeserializationHeaders;
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly ShareConsumerCoordinator _coordinator;
    private readonly ShareSessionManager _sessionManager = new();
    private readonly AcknowledgementTracker _ackTracker = new();
    private readonly CompressionCodecRegistry _compressionCodecs;
    private readonly ClientTelemetryManager _telemetryManager;
    private readonly ClientTelemetryMetricCollector _telemetryMetricCollector;
    private readonly ILogger _logger;
    private ShareAcknowledgementCommitCallback? _acknowledgementCommitCallback;

    private volatile HashSet<string> _subscriptionSnapshot = new();
    private volatile TopicPartitionSet _assignmentSnapshot = new HashSet<TopicPartition>();

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;
    private int _closed;
    private int _disposed;
    private readonly bool _ownsInfrastructure;
    private readonly IDisposable? _sharedTopicRegistration;
    private volatile Task? _pendingReleaseTask;
    private Dictionary<RenewedRecordKey, RenewedRecordState>? _renewedRecords;
    // Acknowledgements a pre-v2 broker could not take because they include Renew. Request
    // tasks add them; the poll or commit that awaits those tasks settles them. Each entry keeps
    // the generation its request started in: abandoning an in-flight fetch advances it, because
    // the abandon already requeued that fetch's acknowledgements.
    private System.Collections.Concurrent.ConcurrentQueue<(int Generation, Dictionary<TopicPartition, List<AcknowledgementBatchData>> Acknowledgements)>? _unsupportedRenewals;
    private int _unsupportedRenewalGeneration;
    // Set when a settlement requeued acknowledgements, so close flushes them once more.
    private bool _settledUnsupportedRenewals;
    private readonly List<ShareRecordBatchOwner> _polledBatchOwners = [];
    private Dictionary<TopicPartition, ShareRecordBatchOwner.Pool>? _recordBatchOwnerPools;
    private int _recordBatchScopes;
    private ShareRecordBufferPool? _recordBuffers;
    private int _acquisitionLockTimeoutMs = -1;
    private long _renewalRequestCount;
    private long _renewedRecordReplayCount;

    internal KafkaShareConsumer(
        ShareConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILoggerFactory? loggerFactory = null)
        : this(options, keyDeserializer, valueDeserializer,
            (connectionPool, metadataManager),
            loggerFactory,
            ownsInfrastructure: false)
    {
    }

    private static (IConnectionPool, MetadataManager) CreateInfrastructure(
        ShareConsumerOptions options, ILoggerFactory? loggerFactory)
    {
        TimeSpan metadataMaxAge = ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs));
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
                RequestTimeout = TimeSpan.FromMilliseconds(options.RequestTimeoutMs),
                ReconnectBackoff = TimeSpan.FromMilliseconds(options.ReconnectBackoffMs),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(options.ReconnectBackoffMaxMs),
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
                ClientDnsLookup = options.ClientDnsLookup,
                Proxy = options.Proxy
            },
            loggerFactory,
            connectionsPerBroker: options.ConnectionsPerBroker);

        var metadataManager = new MetadataManager(
            connectionPool,
            options.BootstrapServers,
            new MetadataOptions
            {
                // A share subscription can join before its topics are provisioned.
                AllowAutoTopicCreation = false,
                MetadataRefreshInterval = metadataMaxAge,
                MetadataRecoveryStrategy = options.MetadataRecoveryStrategy,
                MetadataRecoveryRebootstrapTriggerMs = options.MetadataRecoveryRebootstrapTriggerMs,
                MetadataClusterCheckEnabled = options.MetadataClusterCheckEnabled,
                RetryBackoffMs = options.RetryBackoffMs,
                RetryBackoffMaxMs = options.RetryBackoffMaxMs,
                ClientDnsLookup = options.ClientDnsLookup,
                ResolveDnsThroughProxy = options.Proxy is not null,
                BootstrapResolveTimeoutMs = options.BootstrapResolveTimeoutMs
            },
            logger: loggerFactory?.CreateLogger<MetadataManager>());

        return (connectionPool, metadataManager);
    }

    internal KafkaShareConsumer(
        ShareConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        ILoggerFactory? loggerFactory = null)
        : this(options, keyDeserializer, valueDeserializer,
            CreateInfrastructure(options, loggerFactory),
            loggerFactory,
            ownsInfrastructure: true)
    {
    }

    private KafkaShareConsumer(
        ShareConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        (IConnectionPool Pool, MetadataManager Metadata) infrastructure,
        ILoggerFactory? loggerFactory,
        bool ownsInfrastructure)
    {
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDecompressedBatchBytes, 1);
        _groupConfigAlters = CreateGroupConfigAlters(options);
        _options = options;
        _acknowledgementCommitCallback = options.AcknowledgementCommitCallback;
        _keyDeserializer = RecordHeaderDeserializer.WrapIfNeeded(keyDeserializer);
        _valueDeserializer = RecordHeaderDeserializer.WrapIfNeeded(valueDeserializer);
        _inputIsolatedDeserializers = _keyDeserializer is IInputIsolatedDeserializer
            && _valueDeserializer is IInputIsolatedDeserializer;
        _recordHeaderRoutingPlan = RecordHeaderRoutingPlan.Create(
            _keyDeserializer,
            _valueDeserializer);
        _recordHeaderDeserializationHeaders = _recordHeaderRoutingPlan?.NeedsMaterializedHeaders is true
            ? new Headers(2)
            : null;
        _keyDeserializerPreparer = _keyDeserializer is IAsyncDeserializerPreparer<TKey> keyDeserializerPreparer &&
            _keyDeserializer is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false }
                ? keyDeserializerPreparer
                : null;
        _valueDeserializerPreparer = _valueDeserializer is IAsyncDeserializerPreparer<TValue> valueDeserializerPreparer &&
            _valueDeserializer is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false }
                ? valueDeserializerPreparer
                : null;
        _hasDeserializerPreparers = _keyDeserializerPreparer is not null ||
            _valueDeserializerPreparer is not null;
        _connectionPool = infrastructure.Pool;
        _metadataManager = infrastructure.Metadata;
        _ownsInfrastructure = ownsInfrastructure;
        if (ownsInfrastructure
            && options.ClientStateListener is { } clientStateListener
            && _connectionPool is ConnectionPool ownedPool)
        {
            // Share consumers report connectivity only: none of their errors is fatal.
            ownedPool.AttachClientStateListener(clientStateListener);
        }

        _logger = loggerFactory?.CreateLogger<KafkaShareConsumer<TKey, TValue>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<KafkaShareConsumer<TKey, TValue>>.Instance;

        _compressionCodecs = CompressionCodecRegistry.Default;
        _telemetryMetricCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.ShareConsumer);
        _telemetryMetricCollector.RegisterMetricsForSubscription(options.ApplicationMetrics);
        _telemetryMetricCollector.ResourceAttributesProvider = CaptureTelemetryResourceAttributes;
        _telemetryManager = new ClientTelemetryManager(
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ClientTelemetryManager>(),
            metricCollector: _telemetryMetricCollector,
            compressionCodecs: _compressionCodecs,
            enabled: options.EnableMetricsPush);

        _coordinator = new ShareConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ShareConsumerCoordinator>(),
            telemetryMetrics: _telemetryMetricCollector.ShareConsumerMetrics);

        if (ownsInfrastructure)
        {
            _metadataManager.SetConsumerTopicProvider(_coordinator.GetMetadataTopics);
        }
        else
        {
            _sharedTopicRegistration = _metadataManager.SharedTopics?.Register(_coordinator.GetMetadataTopics);
        }
    }

    private ShareConsumerTelemetryMetrics? ShareMetrics => _telemetryMetricCollector.ShareConsumerMetrics;
    private ShareConsumerTelemetryMetrics.FetchSample? _activeTelemetryFetch;

    public StringSet Subscription => _subscriptionSnapshot;
    public TopicPartitionSet Assignment => _assignmentSnapshot;
    public string? MemberId => _coordinator.MemberId;

    /// <inheritdoc />
    public string? ClusterId => _metadataManager.ClusterId;

    private ClientTelemetryResourceAttributes CaptureTelemetryResourceAttributes()
    {
        return new(
            ClientRack: _options.RackId,
            GroupId: _options.GroupId,
            GroupMemberId: _coordinator.CaptureTelemetryMemberId());
    }

    /// <inheritdoc />
    public Guid? ClientInstanceId => _telemetryManager.ClientInstanceId;

    /// <inheritdoc />
    public KafkaClientStatus GetStatus()
    {
        bool stopped = Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0;
        return KafkaClientStatusFactory.Capture(
            KafkaClientRole.ShareConsumer,
            _connectionPool,
            _metadataManager,
            stopped,
            clientInstanceId: ClientInstanceId,
            consumerGroup: _coordinator.CaptureGroupStatus());
    }

    public int? AcquisitionLockTimeoutMs
    {
        get
        {
            int timeoutMs = Volatile.Read(ref _acquisitionLockTimeoutMs);
            return timeoutMs >= 0 ? timeoutMs : null;
        }
    }

    internal long RenewalRequestCount => Interlocked.Read(ref _renewalRequestCount);
    internal long RenewedRecordReplayCount => Interlocked.Read(ref _renewedRecordReplayCount);

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await _metadataManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_groupConfigAlters is not null)
            {
                await ConfigureGroupAsync(cancellationToken).ConfigureAwait(false);
            }

            await _telemetryManager.StartAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public IKafkaShareConsumer<TKey, TValue> Subscribe(params string[] topics)
    {
        var subscription = new HashSet<string>(topics);
        if (_subscriptionSnapshot.SetEquals(subscription))
        {
            return this;
        }

        ClearBufferedRecords(releaseAcquisitions: true);
        // Cleared windows no longer participate in assignment-revocation cleanup.
        // Recheck their outcomes when the replacement assignment becomes available.
        _hasBufferedAcquisitionReleases |= _ackTracker.HasPending;
        if (_recordBatchOwnerPools is not null)
        {
            List<TopicPartition>? removed = null;
            foreach (TopicPartition partition in _recordBatchOwnerPools.Keys)
            {
                if (!subscription.Contains(partition.Topic))
                {
                    (removed ??= []).Add(partition);
                }
            }

            if (removed is not null)
            {
                foreach (TopicPartition partition in removed)
                {
                    _recordBatchOwnerPools.Remove(partition);
                }
            }
        }

        _subscriptionSnapshot = subscription;
        _coordinator.UpdateSubscription(subscription);
        return this;
    }

    public IKafkaShareConsumer<TKey, TValue> Unsubscribe()
    {
        // Its records were never delivered. The final release below closes the share sessions,
        // which releases this member's acquisitions.
        AbandonDetachedFetch();
        _batchAcknowledgements?.ReleaseActiveAcquisitions();
        ClearBufferedRecords(releaseAcquisitions: true);
        // Release implicit deliveries back to the group so other members can claim them,
        // rather than waiting for the broker's acquisition lock timeout to expire.
        // Explicit outcomes are sent unchanged, as on close.
        // Sessions can outlive the assignment, even with no local acknowledgements left.
        ReleasePendingAcks();

        _activeShareBatch?.Dispose();
        _activeShareBatch = null;
        _batchAcknowledgements?.Clear();
        var subscription = new HashSet<string>();
        _subscriptionSnapshot = subscription;
        _recordBatchOwnerPools?.Clear();
        _coordinator.UpdateSubscription(subscription);
        _sessionManager.ResetAll();
        ClearRenewedRecords();
        // Leave after the final acknowledgements close the share sessions, as the Java client does,
        // so the group can become empty. A later Subscribe rejoins at epoch 0.
        RunAfterPendingRelease(LeaveGroupAfterUnsubscribeAsync);
        return this;
    }

    private async Task LeaveGroupAfterUnsubscribeAsync()
    {
        try
        {
            await _coordinator.LeaveGroupAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogUnsubscribeLeaveFailed(ex);
        }
    }

    public async IAsyncEnumerable<ShareConsumeResult<TKey, TValue>> PollAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfNotInitialized();
        SelectConsumptionMode(batch: false);

        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _closed) == 0)
        {
            // Checked every round: an Unsubscribe while this iterator is suspended queues the final
            // acknowledgement and the group leave, which must finish before the next fetch.
            if (_pendingReleaseTask is not null)
            {
                await WaitForPendingReleaseAsync(cancellationToken).ConfigureAwait(false);
            }

            using RecordBatchScope recordScope = BeginRecordBatchScope();
            if (_subscriptionSnapshot.Count == 0 || Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                yield break;
            }

            ShareMetrics?.PollStarted();
            ShareMetrics?.BeginPollWait();
            try
            {
                await _coordinator.EnsureActiveGroupAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                ShareMetrics?.EndPollWait();
            }

            if (_subscriptionSnapshot.Count == 0)
            {
                yield break;
            }

            _assignmentSnapshot = _coordinator.Assignment;

            TopicPartitionSet assignment = _assignmentSnapshot;
            RemoveRenewedRecordsOutsideAssignment(assignment);
            if (!ReferenceEquals(_bufferedAssignment, assignment))
            {
                // A revoked partition whose records were all read leaves nothing buffered to
                // release, but its pending acknowledgements still cannot ride the next fetch.
                // Checked once per assignment change, not per poll.
                _hasBufferedAcquisitionReleases |= RemoveBufferedRecordsOutsideAssignment(assignment)
                    | _ackTracker.HasPendingOutsideAssignment(assignment);
            }

            if (_hasBufferedAcquisitionReleases)
            {
                // Removed partitions cannot acknowledge inline with the next fetch.
                // Keep the flag until acknowledgement outcomes are processed, including
                // inline failures that arrive after the assignment has changed.
                if (_ackTracker.HasPendingOutsideAssignment(assignment))
                {
                    ShareMetrics?.BeginPollWait();
                    try
                    {
                        await CommitCoreAsync(cancellationToken, holdWithoutSession: true).ConfigureAwait(false);
                    }
                    catch (KafkaException ex) when (ex is not BrokerVersionException
                                                    && !_ackTracker.HasPendingOutsideAssignment(assignment))
                    {
                        // Every failed removed-partition acknowledgement lost its acquisition, for
                        // example to a deleted topic, and was dropped. The commit callback reported
                        // it and there is nothing left to retry, so keep delivering the assignment.
                    }
                    finally
                    {
                        ShareMetrics?.EndPollWait();
                    }
                }
            }

            if (assignment.Count == 0)
            {
                ClearBufferedRecords();
                ShareMetrics?.BeginPollWait();
                try
                {
                    await WaitForAssignmentChangeAsync(assignment, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ShareMetrics?.EndPollWait();
                }

                continue;
            }

            if (_detachedFetch is not null
                || (_pendingFetches is null && _bufferedRecordCount == 0 && _deserializationFailure is null
                    && _skippedBatchFailure is null))
            {
                if (_detachedFetch is null)
                {
                    await RefreshMetadataForPartitionErrorsAsync(cancellationToken).ConfigureAwait(false);
                }

                ShareMetrics?.BeginPollWait();
                DetachedShareFetch? detached = TakeDetachedFetch();
                List<Task<ShareFetchBrokerResult>> fetchTasks;
                Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks;
                int sentAcknowledgementPartitionCount;
                if (detached is null)
                {
                    fetchTasks = StartPollFetch(assignment, cancellationToken,
                        out pendingAcks, out sentAcknowledgementPartitionCount);
                }
                else
                {
                    // Resume the fetch an earlier cancelled poll stopped waiting for.
                    fetchTasks = detached.Tasks;
                    pendingAcks = detached.PendingAcks;
                    sentAcknowledgementPartitionCount = detached.SentAcknowledgementPartitionCount;
                }

                using var responseScope = new PollFetchResponseScope(this, fetchTasks);
                ShareFetchBrokerResult[] fetchResults;
                try
                {
                    fetchResults = detached?.Results ?? await AwaitPollFetchAsync(fetchTasks, pendingAcks,
                        sentAcknowledgementPartitionCount, detached is not null, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsDetached(fetchTasks))
                {
                    RequeueAcknowledgements(pendingAcks);
                    InvokeAcknowledgementCommitCallback(pendingAcks, ex);
                    _ackTracker.ReturnPollBatches(pendingAcks);
                    throw;
                }
                finally
                {
                    if (!IsDetached(fetchTasks))
                    {
                        ReturnPollPartitionGroups();
                    }

                    ShareMetrics?.EndPollWait();
                }

                bool stopped = false;
                try
                {
                    // A fetch settled by a commit has already completed its bookkeeping.
                    if (detached?.Results is null)
                    {
                        CompletePollFetch(fetchResults, pendingAcks, sentAcknowledgementPartitionCount);
                    }
                }
                finally
                {
                    if (detached?.Results is null)
                    {
                        _ackTracker.ReturnPollBatches(pendingAcks);
                    }
                    // Keep successful acquisitions even when another broker's bookkeeping fails.
                    // A late response after close/disposal remains owned by the response scope.
                    stopped = Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _closed) != 0;
                    if (!stopped)
                    {
                        _pendingFetches = fetchTasks;
                        AdvancePendingFetchCursor();
                        // The assignment can change while a fetch is detached.
                        if (detached is not null && _pendingFetches is not null)
                        {
                            _hasBufferedAcquisitionReleases |= ReleasePendingFetchAcquisitions(assignment);
                        }
                    }
                }

                if (stopped)
                {
                    yield break;
                }

                if (fetchResults.Length == 0)
                {
                    // No broker request provided long-poll back-pressure. Refresh missing
                    // leaders and use the configured retry delay only if none is available.
                    ShareMetrics?.BeginPollWait();
                    try
                    {
                        await PrepareMissingLeaderRetryAsync(assignment, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        ShareMetrics?.EndPollWait();
                    }

                    continue;
                }
            }
            else if (_ackTracker.HasPending)
            {
                // Drain acknowledgements without acquiring another response while records remain.
                ShareMetrics?.BeginPollWait();
                try
                {
                    await CommitCoreAsync(cancellationToken, holdWithoutSession: true, reportPartitionErrors: true)
                        .ConfigureAwait(false);
                }
                finally
                {
                    ShareMetrics?.EndPollWait();
                }
            }

            // A hosted stop observes every in-flight reply without delivering fetched
            // records or replaying renewed work. Close releases remaining acquisitions.
            if (_hostedProcessing && cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            int recordCount = 0;
            bool reservedRenewalBudget = _renewedRecords is not null;
            if (reservedRenewalBudget)
            {
                // Reserve the fresh-record budget before choosing renewal replays. This remains
                // partition-lazy when renewal is inactive, preserving first-partition delivery.
                int firstUndisclosedOwner = _polledBatchOwners.Count;
                try
                {
                    while (_bufferedRecordCount < _options.MaxPollRecords &&
                        await BufferNextPartitionAsync(assignment, _options.MaxPollRecords - _bufferedRecordCount,
                            cancellationToken).ConfigureAwait(false))
                    {
                    }

                    RemoveBufferedRenewalDuplicates(_options.MaxPollRecords);
                    if (_bufferedRecordCount < _options.MaxPollRecords)
                    {
                        RemoveRenewedDeserializationFailure();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    ClearBufferedRecords();
                    ReleaseUndisclosedBatchOwners(firstUndisclosedOwner);
                    throw;
                }
            }

            if (_bufferedRecordCount < _options.MaxPollRecords && _renewedRecords is { Count: > 0 })
            {
                List<ShareConsumeResult<TKey, TValue>> renewedRecords = GetActiveRenewedRecords(
                    assignment,
                    _options.MaxPollRecords - Math.Min(_bufferedRecordCount, _options.MaxPollRecords));
                foreach (ShareConsumeResult<TKey, TValue> renewedRecord in renewedRecords)
                {
                    if (_hostedProcessing)
                    {
                        // A previous handler can finish another record from this replay snapshot.
                        if (_renewedRecords is null || !_renewedRecords.TryGetValue(
                                new RenewedRecordKey(renewedRecord.AcquiredPartition, renewedRecord.Offset),
                                out RenewedRecordState? state) || !state.Active)
                        {
                            continue;
                        }

                        _acquisitionStartedTimestamp = state.ReceiptTimestamp;
                    }

                    Interlocked.Increment(ref _renewedRecordReplayCount);
                    recordCount++;
                    yield return renewedRecord;
                }
            }

            ShareRecordBatchOwner? pinnedOwner = null;
            while (recordCount < _options.MaxPollRecords && !cancellationToken.IsCancellationRequested)
            {
                if (_bufferedRecordCount == 0 &&
                    !await BufferNextPartitionAsync(assignment, _options.MaxPollRecords - recordCount,
                        cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                if (!TryTakeBufferedRecord(ref pinnedOwner, out ShareConsumeResult<TKey, TValue> record,
                        out AcquiredPartition acquiredPartition))
                {
                    continue;
                }

                if (!reservedRenewalBudget && _renewedRecords is not null)
                {
                    RemoveRenewedRecord(acquiredPartition, record.Offset);
                }

                if (_options.AcknowledgementMode == ShareAcknowledgementMode.Implicit)
                {
                    _ackTracker.TrackDeliveredRecord(acquiredPartition, record.Offset);
                }

                recordCount++;
                yield return record;
            }

            // Independent of the record budget, which renewal replays can use up in every round.
            if (_deserializationFailure is not null && _bufferedRecordCount == 0 && !cancellationToken.IsCancellationRequested)
            {
                ThrowDeserializationFailure();
            }

            if (_skippedBatchFailure is { } skipped && _bufferedRecordCount == 0 && !cancellationToken.IsCancellationRequested)
            {
                _skippedBatchFailure = null;
                throw skipped;
            }

            // If this poll round returned nothing, the broker's MaxWaitMs already
            // provided back-pressure. No additional client-side delay needed.
        }
    }

    private List<Task<ShareFetchBrokerResult>> StartPollFetch(
        TopicPartitionSet assignment,
        CancellationToken cancellationToken,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        out int sentAcknowledgementPartitionCount)
    {
        _rawRecords?.Clear();
        // All readable slices belong to the new poll; overwrite payload bytes as needed.
        _rawBuffer?.ResetWrittenCount();

        // Flush pending acks from previous poll as inline acknowledgements with the fetch
        pendingAcks = null;
        if (HasPendingAcknowledgements)
        {
            pendingAcks = _batchAcknowledgements is null && _acknowledgementCommitCallback is null
                ? _ackTracker.FlushForPoll() : FlushAcknowledgements();
        }

        if (pendingAcks is MixedAcquisitionAcknowledgements mixed)
        {
            SelectCurrentAcquisitions(mixed, _metadataManager.Metadata.CaptureSnapshot(), mixed);
            // A fetch cannot route additional incarnations while its topic ID is missing.
            RequeueUnresolvedAcquisitions(mixed, null);
        }

        // Group assigned partitions by leader broker
        Dictionary<TopicPartition, PartitionFetchError>? fetchErrors = GetPartitionFetchErrors(assignment);
        // Grouping and deferral share one timestamp, so a partition whose backoff ends between
        // them is either fetched with its acknowledgements or skipped with them deferred.
        long now = fetchErrors is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        Dictionary<int, List<TopicPartition>> partitionsByBroker = GroupPartitionsByLeader(assignment,
            _batchAcknowledgements is null ? TakePollPartitionGroups(assignment.Count) : null,
            fetchErrors, now);
        if (fetchErrors is not null && pendingAcks is { Count: > 0 })
        {
            DeferSuspendedAcknowledgements(pendingAcks, fetchErrors, now);
        }

        // Send fetch requests to all brokers concurrently. Session epochs are per-broker
        // and independent, so parallelism is safe. This avoids waiting for each broker's
        // MaxWaitMs sequentially when partitions span multiple brokers.
        var fetchTasks = new List<Task<ShareFetchBrokerResult>>(
            partitionsByBroker.Count);
        sentAcknowledgementPartitionCount = 0;

        foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
        {
            Dictionary<TopicPartition, List<AcknowledgementBatchData>>? brokerAcks = SelectAcknowledgements(pendingAcks, partitions);
            if (brokerAcks is not null && _sessionManager.GetSessionEpoch(brokerId) == 0)
            {
                // The request that opens a share session cannot carry acknowledgements: the
                // broker rejects it with INVALID_REQUEST, and resending it would never open the
                // session. Keep them for the first request of the new session.
                DeferAcknowledgements(pendingAcks!, brokerAcks);
                brokerAcks = null;
            }

            sentAcknowledgementPartitionCount += brokerAcks?.Count ?? 0;
            fetchTasks.Add(SendShareFetchForBrokerAsync(
                brokerId,
                partitions,
                brokerAcks,
                cancellationToken));
        }

        return fetchTasks;
    }

    private void DeferAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcks,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> deferred)
    {
        // Deferred acknowledgements have no outcome yet; the commit callback reports them
        // when a later request carries them.
        RequeueAcknowledgements(deferred);
        if (ReferenceEquals(pendingAcks, deferred))
        {
            pendingAcks.Clear();
            return;
        }

        foreach (TopicPartition partition in deferred.Keys)
        {
            pendingAcks.Remove(partition);
        }
    }

    private void CompletePollFetch(
        ShareFetchBrokerResult[] fetchResults,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        int sentAcknowledgementPartitionCount)
    {
        // Process every response before yielding. Session epochs and inline
        // acknowledgements must advance even when an earlier broker fills the poll budget.
        Exception? firstFetchError = null;
        Dictionary<TopicPartition, Exception>? acknowledgementErrors = null;
        // The requests left these out, so they are neither sent nor unsent: settle them only once.
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? unsupportedRenewals = TakeUnsupportedRenewals();
        if (pendingAcks is not null && sentAcknowledgementPartitionCount != pendingAcks.Count)
        {
            Dictionary<TopicPartition, List<AcknowledgementBatchData>> unsentAcknowledgements = GetUnsentAcknowledgements(pendingAcks, fetchResults, unsupportedRenewals);
            RequeueAcknowledgements(unsentAcknowledgements);
            AddAcknowledgementErrors(
                ref acknowledgementErrors,
                unsentAcknowledgements,
                KafkaException.FromErrorCode(
                    ErrorCode.UnknownTopicOrPartition,
                    "Inline ShareFetch acknowledgement could not resolve a partition leader."));
        }

        foreach (ShareFetchBrokerResult fetchResult in fetchResults)
        {
            (int brokerId, short version, ShareFetchResponse? response, Dictionary<TopicPartition, List<AcknowledgementBatchData>>? sentAcks, Exception? error, Exception? acknowledgementError) = fetchResult;

            if (error is not null)
            {
                RequeueAcknowledgements(sentAcks);
                AddAcknowledgementErrors(ref acknowledgementErrors, sentAcks, acknowledgementError ?? error);
                firstFetchError ??= error;
                continue;
            }

            if (response is null)
            {
                RequeueAcknowledgements(sentAcks);
                if (acknowledgementError is not null)
                {
                    AddAcknowledgementErrors(ref acknowledgementErrors, sentAcks, acknowledgementError);
                }
                else if (sentAcks is not null)
                {
                    // Cancellation before the write is not an acknowledgement outcome.
                    // Retain these dispositions for final commit without reporting success.
                    if (ReferenceEquals(pendingAcks, sentAcks))
                    {
                        pendingAcks!.Clear();
                    }
                    else
                    {
                        foreach (TopicPartition partition in sentAcks.Keys)
                        {
                            pendingAcks!.Remove(partition);
                        }
                    }
                }

                continue;
            }

            // Handle top-level errors
            if (response.ErrorCode != ErrorCode.None)
            {
                if (response.ErrorCode is ErrorCode.ShareSessionNotFound or ErrorCode.InvalidShareSessionEpoch)
                {
                    // The broker expires idle sessions and drops them on restart, and the next
                    // request opens a new one. Warn only when that new session is rejected too.
                    int resets = _sessionManager.RecordSessionRejected(brokerId);
                    if (resets == 1)
                    {
                        LogFetchSessionReset(brokerId, response.ErrorCode, response.ErrorMessage);
                    }
                    else
                    {
                        LogFetchSessionResetRepeated(brokerId, response.ErrorCode, response.ErrorMessage, resets);
                    }

                    // Pending acks from the now-invalid session stay queued. The next poll opens
                    // a new session without them and the request after it carries them.
                    // Renewal records represent partition locks, not fetch-session membership.
                    // Keep active records available for replay and pending Renew records ready
                    // for activation after the new session accepts them.
                }
                else
                {
                    LogFetchTopLevelError(response.ErrorCode, response.ErrorMessage);
                }

                RequeueAcknowledgements(sentAcks);
                AddAcknowledgementErrors(
                    ref acknowledgementErrors,
                    sentAcks,
                    KafkaException.FromErrorCode(
                        response.ErrorCode,
                        $"Inline ShareFetch acknowledgement failed for broker {brokerId}: " +
                        $"{response.ErrorCode} - {response.ErrorMessage}"));
                continue;
            }

            // Advance the session epoch BEFORE yielding so that even if
            // the caller breaks from the async enumerable (disposing the iterator),
            // the epoch is already correct for a subsequent ShareAcknowledge/CommitAsync.
            _sessionManager.IncrementEpoch(brokerId);
            if (version >= 1)
            {
                Volatile.Write(ref _acquisitionLockTimeoutMs, response.AcquisitionLockTimeoutMs);
            }

            HandlePartitionFetchErrors(brokerId, response);

            AcknowledgementFailures? acknowledgementFailures = GetAcknowledgementFailures(response, sentAcks, fetchResult.SentTopics, fetchResult.OmittedAcks);
            if (acknowledgementFailures is not null)
            {
                SplitAcknowledgements(
                    sentAcks,
                    acknowledgementFailures,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? successfulAcknowledgements,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? failedAcknowledgements);
                RecordAcknowledgementFailureMetrics(failedAcknowledgements);
                ApplySuccessfulAcknowledgements(successfulAcknowledgements, fetchResult.ReceivedTimestamp);
                RequeueRecoverableAcknowledgements(failedAcknowledgements, acknowledgementFailures.Errors);
                AddAcknowledgementErrors(
                    ref acknowledgementErrors,
                    acknowledgementFailures.Errors);
                LogInlineAcknowledgeFailed(brokerId, acknowledgementFailures.FirstError);
            }
            else
            {
                ApplySuccessfulAcknowledgements(sentAcks, fetchResult.ReceivedTimestamp);
            }
        }

        // Like other inline acknowledgement failures, these reach the commit callback only, so
        // the poll keeps delivering records from the broker.
        SettleUnsupportedRenewals(unsupportedRenewals, ref acknowledgementErrors);

        if (_hasBufferedAcquisitionReleases && !_ackTracker.HasPending)
        {
            _hasBufferedAcquisitionReleases = false;
        }

        InvokeAcknowledgementCommitCallback(pendingAcks, acknowledgementErrors);

        if (firstFetchError is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFetchError).Throw();
        }
    }

    public void Acknowledge(ShareConsumeResult<TKey, TValue> record, AcknowledgeType type = AcknowledgeType.Accept)
    {
        ThrowIfDisposed();
        SelectConsumptionMode(batch: false);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((byte)type, (byte)AcknowledgeType.Renew);

        if (type == AcknowledgeType.Renew
            && _options.AcknowledgementMode != ShareAcknowledgementMode.Explicit)
        {
            throw new InvalidOperationException(
                "Renew acknowledgements require explicit acknowledgement mode.");
        }

        // Retain borrowed storage before queueing Renew; an expired record must
        // fail without leaving a renewal acknowledgement behind.
        TrackRenewalDisposition(record, type);
        record.AcknowledgeType = type;
        var tp = new TopicPartition(record.Topic, record.Partition);
        if (_ackTracker.Acknowledge(
                tp,
                record.Offset,
                type,
                requireTracked: _options.AcknowledgementMode == ShareAcknowledgementMode.Implicit, acquisitionTopic: record.AcquisitionTopic)
            && !_assignmentSnapshot.Contains(tp))
        {
            // A record held across its partition's revocation is acknowledged after the
            // assignment-change scan. It cannot ride a fetch, so drain it on the next poll.
            // Checked once per newly pending partition, not per record.
            _hasBufferedAcquisitionReleases = true;
        }
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfNotInitialized();

        await CommitCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    // A ShareAcknowledge cannot open a share session, so acknowledgements for a broker whose
    // session was reset always stay pending for the ShareFetch that reopens it. CommitAsync and
    // close report them as failed. holdWithoutSession: the poll loop's commits hold them without
    // an outcome instead, as the fetch does, so the poll keeps delivering buffered records and
    // reaches the ShareFetch that reopens the session. A later request reports their outcome.
    // reportPartitionErrors: like acknowledgements carried by a ShareFetch, the drain that runs while
    // records stay buffered reports partition-level failures through the commit callback only. One
    // failed partition, such as one of a deleted topic, must not stop delivery of the buffered records.
    private async ValueTask CommitCoreAsync(
        CancellationToken cancellationToken,
        bool releaseImplicit = false,
        bool holdWithoutSession = false,
        bool reportPartitionErrors = false)
    {
        // A detached fetch can still advance the session epochs these requests carry, and may
        // hold inline acknowledgements already taken from the tracker, so settle it first.
        await SettleDetachedFetchAsync(cancellationToken).ConfigureAwait(false);
        if (!HasPendingAcknowledgements)
        {
            return;
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcks = FlushAcknowledgements(releaseImplicit);
        if (pendingAcks.Count == 0)
        {
            return;
        }

        // Route and identify these acquisitions from the same snapshot, including on broker retries.
        ClusterMetadataSnapshot snapshot = _metadataManager.Metadata.CaptureSnapshot();
        if (pendingAcks is MixedAcquisitionAcknowledgements mixed)
        {
            SelectCurrentAcquisitions(mixed, snapshot, pendingAcks);
        }

        Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>> acksByBroker = GroupAcksByLeader(pendingAcks, snapshot, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? unresolvedAcknowledgements, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? stale);

        // Send to all brokers in parallel, collecting per-broker results
        var tasks = new List<Task<AcknowledgeBrokerResult>>(acksByBroker.Count);
        if (stale is not null)
        {
            tasks.Add(Task.FromResult(CreateStaleAcquisitionResult(stale)));
        }

        foreach ((int brokerId, Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements) in acksByBroker)
        {
            if (holdWithoutSession && HoldWithoutSession(brokerId, pendingAcks, acknowledgements))
            {
                continue;
            }

            tasks.Add(SendAcknowledgeForCommitAsync(
                brokerId,
                acknowledgements,
                snapshot,
                cancellationToken));
        }

        // Keep the healthy path's existing task collection and awaiter. Metadata
        // recovery allocates additional state only when a leader is unresolved.
        AcknowledgeBrokerResult[] results = await (unresolvedAcknowledgements is null
            ? Task.WhenAll(tasks)
            : RefreshUnresolvedAcknowledgementsAsync(tasks, pendingAcks, unresolvedAcknowledgements, holdWithoutSession, cancellationToken))
            .ConfigureAwait(false);

        // Re-queue failed partitions so they can be retried on the next commit
        Exception? firstError = null;
        Dictionary<TopicPartition, Exception>? acknowledgementErrors = null;
        if (unresolvedAcknowledgements is { Count: > 0 })
        {
            var exception = KafkaException.FromErrorCode(
                ErrorCode.UnknownTopicOrPartition,
                "ShareAcknowledge could not resolve a partition leader.");
            RequeueAcknowledgements(unresolvedAcknowledgements);
            AddAcknowledgementErrors(
                ref acknowledgementErrors,
                unresolvedAcknowledgements,
                exception);
            if (!reportPartitionErrors)
            {
                firstError = exception;
            }
        }

        foreach (AcknowledgeBrokerResult result in results)
        {
            ApplySuccessfulAcknowledgements(result.SuccessfulAcknowledgements);
            RequeueRecoverableAcknowledgements(result.FailedAcknowledgements, result.Errors);
            if (result.WasNotSent)
            {
                foreach (TopicPartition partition in result.FailedAcknowledgements!.Keys)
                {
                    pendingAcks.Remove(partition);
                }

                firstError ??= new OperationCanceledException(cancellationToken);
                continue;
            }

            AddAcknowledgementErrors(ref acknowledgementErrors, result.Errors);
            if (result.Error is not null)
            {
                AddAcknowledgementErrors(ref acknowledgementErrors, result.FailedAcknowledgements, result.Error);
            }

            if (reportPartitionErrors && !result.RequestFailed)
            {
                continue;
            }

            if (result.Error is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                firstError = result.Error;
            }
            else
            {
                firstError ??= result.Error;
            }
        }

        if (SettleUnsupportedRenewals(TakeUnsupportedRenewals(), ref acknowledgementErrors) is { } renewalError
            && !reportPartitionErrors)
        {
            firstError ??= renewalError;
        }

        if (_hasBufferedAcquisitionReleases && !_ackTracker.HasPending)
        {
            _hasBufferedAcquisitionReleases = false;
        }

        if (pendingAcks is MixedAcquisitionAcknowledgements completed)
        {
            RequeueUnresolvedAcquisitions(completed, acknowledgementErrors);
            if (!reportPartitionErrors)
            {
                firstError ??= completed.FirstError;
            }
        }

        InvokeAcknowledgementCommitCallback(pendingAcks, acknowledgementErrors);

        if (firstError is not null)
        {
            if (firstError is BrokerVersionException or OperationCanceledException or StaleShareTopicException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }

            throw new KafkaException(
                $"CommitAsync partially failed — failed partitions have been re-queued for retry",
                firstError);
        }
    }

    private async Task<AcknowledgeBrokerResult[]> RefreshUnresolvedAcknowledgementsAsync(
        List<Task<AcknowledgeBrokerResult>> tasks,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcks,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> unresolved,
        bool holdWithoutSession,
        CancellationToken cancellationToken)
    {
        // Observe every existing request before another acknowledgement can use the
        // same broker session. Successful outcomes remain in tasks for normal handling.
        await Task.WhenAll(tasks).ConfigureAwait(false);
        ClusterMetadataSnapshot snapshot;
        try
        {
            snapshot = await RecoverAcknowledgementRoutesAsync(unresolved, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A canceled refresh submitted no acknowledgement. Preserve its outcomes
            // without reporting a broker result, and still process earlier requests.
            var failed = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>(unresolved);
            unresolved.Clear();
            tasks.Add(Task.FromResult(error is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? AcknowledgeBrokerResult.NotSent(failed)
                : new AcknowledgeBrokerResult(null, failed, error, null, RequestFailed: true)));
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        if (pendingAcks is MixedAcquisitionAcknowledgements mixed)
        {
            SelectCurrentAcquisitions(mixed, snapshot, unresolved);
        }

        Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>> resolved = GroupAcksByLeader(unresolved, snapshot, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? remaining, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? stale);
        if (stale is not null)
        {
            tasks.Add(Task.FromResult(CreateStaleAcquisitionResult(stale)));
        }

        unresolved.Clear();
        if (remaining is not null)
        {
            foreach ((TopicPartition partition, List<AcknowledgementBatchData>? batches) in remaining)
            {
                unresolved.Add(partition, batches);
            }
        }

        foreach ((int brokerId, Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements) in resolved)
        {
            if (holdWithoutSession && HoldWithoutSession(brokerId, pendingAcks, acknowledgements))
            {
                continue;
            }

            tasks.Add(SendAcknowledgeForCommitAsync(brokerId, acknowledgements, snapshot, cancellationToken));
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private bool HoldWithoutSession(
        int brokerId,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcks,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
    {
        if (_sessionManager.GetSessionEpoch(brokerId) != 0 || !_sessionManager.HadSession(brokerId))
        {
            return false;
        }

        DeferAcknowledgements(pendingAcks, acknowledgements);
        return true;
    }

    private async Task<AcknowledgeBrokerResult> SendAcknowledgeForCommitAsync(
        int brokerId,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        ClusterMetadataSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendAcknowledgeAsync(
                    brokerId,
                    acknowledgements,
                    retryRetriableFailures: true,
                    topicsByName: snapshot.Topics,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new AcknowledgeBrokerResult(null, acknowledgements, ex, null, RequestFailed: true);
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        await WaitForPendingReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _coordinator.NotifyAssignmentChange();

        LogClosingShareConsumer();
        await CloseDetachedFetchAsync(cancellationToken).ConfigureAwait(false);
        ClearBufferedRecords();
        ClearRenewedRecords();
        _activeShareBatch?.Dispose();
        _activeShareBatch = null;

        // Step 1: Release delivered records that have not reached a poll/commit boundary.
        // Preserve explicit and previously submitted outcomes, including Renew. Closing
        // the share sessions below releases any remaining acquisition locks.
        // A leader that cannot renew leaves a partition's other dispositions out of the first
        // flush. They are requeued without the Renew, so send them before the sessions close.
        _settledUnsupportedRenewals = false;
        for (int flush = 0; flush < 2 && HasPendingAcknowledgements; flush++)
        {
            try
            {
                await CommitCoreAsync(cancellationToken, releaseImplicit: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFlushAcksFailed(ex);
            }

            if (!_settledUnsupportedRenewals)
            {
                break;
            }

            _settledUnsupportedRenewals = false;
        }

        // Step 2: Close share sessions (send ShareFetch with epoch = -1)
        // This is a best-effort operation
        try
        {
            await CloseShareSessionsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogCloseSessionsFailed(ex);
        }

        // Step 3: Leave the share group, then stop telemetry even if leaving fails.
        try
        {
            await _coordinator.LeaveGroupAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _batchAcknowledgements?.Dispose();
            await _telemetryManager.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using IDisposable? topicRegistration = _sharedTopicRegistration;
        _coordinator.NotifyAssignmentChange();

        _recordBatchOwnerPools?.Clear();
        ClearBufferedRecords();
        ClearRenewedRecords();
        // An active iterator releases its scope when disposed/unwound, just like
        // its response frames. This also cleans up direct internal parser callers.
        if (_recordBatchScopes == 0)
        {
            ReleasePolledBatchOwners();
            _recordBuffers?.Dispose();
        }

        // Ensure close is called
        if (Volatile.Read(ref _closed) == 0)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await CloseAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogDisposeCloseTimedOut();
            }
            catch
            {
                // Best-effort close during dispose
            }
        }

        // Await any pending release task from Unsubscribe before tearing down infrastructure
        if (_pendingReleaseTask is { } releaseTask)
        {
            try
            {
                await releaseTask.ConfigureAwait(false);
            }
            catch
            {
                // Best-effort — exceptions already logged inside the task
            }
        }

        await _coordinator.DisposeAsync().ConfigureAwait(false);
        await _telemetryManager.DisposeAsync().ConfigureAwait(false);

        if (_ownsInfrastructure)
        {
            await _metadataManager.DisposeAsync().ConfigureAwait(false);
            await _connectionPool.DisposeAsync().ConfigureAwait(false);
        }

        _rawRecords = null;
        _rawBuffer = null;
        _initLock.Dispose();
    }

    /// <summary>
    /// Sends pending acks via ShareAcknowledge, releasing implicit deliveries.
    /// Best-effort — errors are logged but not thrown.
    /// </summary>
    private void ReleasePendingAcks()
    {
        // Match close: release implicit deliveries so the broker redelivers them to other
        // members, and keep explicit and re-queued outcomes. Gaps stay gaps.
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> released = FlushAcknowledgements(releaseImplicit: true);

        // Best-effort send — fire and forget since Unsubscribe is synchronous
        ClusterMetadataSnapshot snapshot = _metadataManager.Metadata.CaptureSnapshot();
        var mixed = released as MixedAcquisitionAcknowledgements;
        mixed?.SelectCurrent(snapshot, released, LogStaleRelease);
        Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>> acksByBroker = GroupAcksByLeader(released, snapshot, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? unresolved, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? stale);
        if (stale is not null)
        {
            foreach (TopicPartition partition in stale.Keys)
            {
                LogUnresolvedReleasePartition(partition.Topic, partition.Partition);
            }
        }
        // A final acknowledgement closes the broker session and releases every
        // acquisition, including producer batches that have not been parsed yet.
        // Include assigned brokers even when no local acknowledgement was recorded.
        foreach (TopicPartition partition in _assignmentSnapshot)
        {
            BrokerNode? leader = ClusterMetadata.GetPartitionLeader(snapshot, partition.Topic, partition.Partition);
            if (leader is not null && !acksByBroker.ContainsKey(leader.NodeId))
            {
                acksByBroker.Add(leader.NodeId, new Dictionary<TopicPartition, List<AcknowledgementBatchData>>());
            }
        }
        // Snapshot before Unsubscribe resets the session manager. Brokers that lost all
        // their leaders still hold this member's session and acquisitions.
        foreach (int brokerId in _sessionManager.GetSessionBrokers())
        {
            if (!acksByBroker.ContainsKey(brokerId))
            {
                acksByBroker.Add(brokerId, new Dictionary<TopicPartition, List<AcknowledgementBatchData>>());
            }
        }

        if (acksByBroker.Count == 0 && unresolved is null)
        {
            return;
        }

        // Send in the background — best effort, don't block the synchronous caller.
        RunAfterPendingRelease(ReleaseAsync);

        async Task ReleaseAsync()
        {
            IReadOnlyDictionary<string, TopicInfo> topicsByName = snapshot.Topics;
            if (unresolved is not null)
            {
                try
                {
                    topicsByName = await RecoverReleaseRoutesAsync(acksByBroker, snapshot, unresolved, mixed).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogReleaseMetadataRefreshFailed(ex);
                }
            }

            foreach ((int brokerId, Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acks) in acksByBroker)
            {
                try
                {
                    AcknowledgeBrokerResult result = await SendAcknowledgeAsync(
                            brokerId,
                            acks,
                            retryRetriableFailures: false,
                            topicsByName: topicsByName,
                            cancellationToken: CancellationToken.None,
                            closeSession: true)
                        .ConfigureAwait(false);
                    if (result.Error is not null)
                    {
                        LogAcknowledgeRequestFailed(brokerId, result.Error);
                    }
                }
                catch (Exception ex)
                {
                    LogAcknowledgeRequestFailed(brokerId, ex);
                }
            }
        }
    }

    private void LogStaleRelease(TopicPartition partition, AcquisitionBatches batches)
    {
        LogUnresolvedReleasePartition(partition.Topic, partition.Partition);
    }

    private async Task<IReadOnlyDictionary<string, TopicInfo>> RecoverReleaseRoutesAsync(
        Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>> acksByBroker,
        ClusterMetadataSnapshot original,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> unresolved,
        MixedAcquisitionAcknowledgements? mixed)
    {
        ClusterMetadataSnapshot refreshed = await RecoverAcknowledgementRoutesAsync(unresolved, CancellationToken.None).ConfigureAwait(false);

        mixed?.SelectCurrent(refreshed, unresolved, LogStaleRelease);

        // The refresh can evict a previously routed topic. Keep its ID for the final request,
        // which must include all outcomes for a broker before closing its session.
        var topicsByName = new Dictionary<string, TopicInfo>(StringComparer.Ordinal);
        foreach (Dictionary<TopicPartition, List<AcknowledgementBatchData>> routed in acksByBroker.Values)
        {
            foreach (TopicPartition partition in routed.Keys)
            {
                topicsByName[partition.Topic] = original.Topics[partition.Topic];
            }
        }

        foreach ((TopicPartition partition, List<AcknowledgementBatchData> batches) in unresolved)
        {
            BrokerNode? leader = ClusterMetadata.GetPartitionLeader(refreshed, partition.Topic, partition.Partition);
            if (leader is null)
            {
                LogUnresolvedReleasePartition(partition.Topic, partition.Partition);
                continue;
            }

            TopicInfo topic = refreshed.Topics[partition.Topic];
            if (topic.TopicId == Guid.Empty
                || batches is not AcquisitionBatches { AcquisitionTopic: { } acquired }
                || acquired.TopicId != topic.TopicId
                || (topicsByName.TryGetValue(partition.Topic, out TopicInfo? routedTopic) && routedTopic.TopicId != topic.TopicId))
            {
                LogUnresolvedReleasePartition(partition.Topic, partition.Partition);
                continue;
            }

            if (!acksByBroker.TryGetValue(leader.NodeId, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? routed))
            {
                routed = [];
                acksByBroker.Add(leader.NodeId, routed);
            }

            routed.Add(partition, batches);
            topicsByName[partition.Topic] = topic;
        }

        return topicsByName;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in the background after any earlier pending release. Polls,
    /// CloseAsync and DisposeAsync await the latest task, so they wait for all of it.
    /// </summary>
    private void RunAfterPendingRelease(Func<Task> work)
    {
        Task? prior = _pendingReleaseTask;
        _pendingReleaseTask = RunAsync();

        async Task RunAsync()
        {
            if (prior is not null)
            {
                try
                {
                    await prior.ConfigureAwait(false);
                }
                catch { /* already logged inside the prior task */ }
            }

            await work().ConfigureAwait(false);
        }
    }

    private async ValueTask WaitForPendingReleaseAsync(CancellationToken cancellationToken)
    {
        if (_pendingReleaseTask is not { } pending)
        {
            return;
        }

        await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (ReferenceEquals(_pendingReleaseTask, pending))
        {
            _pendingReleaseTask = null;
        }
    }

    private async Task<ShareFetchBrokerResult> SendShareFetchForPartitionsAsync(
        int brokerId,
        List<TopicPartition> partitions,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        CancellationToken cancellationToken)
    {
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? brokerAcks = SelectAcknowledgements(pendingAcks, partitions);
        ShareFetchBrokerResult result = await SendShareFetchForBrokerAsync(
                brokerId,
                partitions,
                brokerAcks,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.Error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.Error).Throw();
        }

        return result;
    }

    private async Task<ShareFetchBrokerResult> SendShareFetchForBrokerAsync(
        int brokerId,
        List<TopicPartition> partitions,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? brokerAcks,
        CancellationToken cancellationToken)
    {
        KafkaRequestWriteContext? requestContext = GetHostedRequestContext(brokerId);
        // Without a hosted response budget, the poll may stop waiting while this request
        // continues; the context records whether its write started.
        KafkaRequestWriteContext fetchContext = requestContext ?? GetFetchWriteContext(brokerId);
        bool isRenewAck = ContainsRenewAcknowledgement(brokerAcks);
        int renewalGeneration = isRenewAck ? Volatile.Read(ref _unsupportedRenewalGeneration) : 0;

        for (int attempt = 0; ; attempt++)
        {
            requestContext?.Reset();
            fetchContext.Reset();
            try
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, cancellationToken)
                    .ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short version = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.ShareFetch,
                    ShareFetchRequest.LowestSupportedVersion,
                    ShareFetchRequest.HighestSupportedVersion);
                if (isRenewAck && version < 2)
                {
                    // Later attempts reuse the remaining acknowledgements.
                    brokerAcks = ExcludeUnsupportedRenewals(brokerAcks!, renewalGeneration);
                    isRenewAck = false;
                }
                // Capture the session's partitions before its epoch, so a reset between the two
                // leaves this request with the old, unreachable set rather than the new session's.
                Dictionary<TopicPartition, Guid> sessionPartitions = _sessionManager.GetSessionPartitions(brokerId);
                // Read the epoch once. The poll checked it before selecting acknowledgements, but
                // another request can reset the session while this one waits for its connection,
                // and the request that opens a session cannot carry acknowledgements.
                int sessionEpoch = _sessionManager.GetSessionEpoch(brokerId);
                if (sessionEpoch == 0 && brokerAcks is not null && _sessionManager.HadSession(brokerId))
                {
                    return new ShareFetchBrokerResult(brokerId, 0, null, brokerAcks, null, CreateNoShareSessionException(brokerId));
                }

                List<ShareFetchRequestTopic> topics = BuildShareFetchTopics(partitions, brokerAcks, version, out Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)> sentTopics, out bool omittedAcks);
                bool sendRenewAck = isRenewAck && (!omittedAcks || ContainsRequestedRenewal(brokerAcks!, sentTopics));
                int maxRecords = !sendRenewAck && version >= 1 ? _options.MaxPollRecords : 0;
                bool sessionChanged = PrepareSessionPartitionsUpdate(
                    brokerId, sessionEpoch, sessionPartitions, sentTopics, brokerAcks,
                    out List<ShareFetchForgottenTopic>? forgottenTopics, out List<TopicPartition>? forgottenPartitions);
                var request = new ShareFetchRequest
                {
                    GroupId = _options.GroupId,
                    MemberId = _coordinator.MemberId!,
                    ShareSessionEpoch = sessionEpoch,
                    MaxWaitMs = sendRenewAck ? 0 : _options.FetchMaxWaitMs,
                    MinBytes = sendRenewAck ? 0 : _options.FetchMinBytes,
                    MaxBytes = sendRenewAck ? 0 : _options.FetchMaxBytes,
                    MaxRecords = maxRecords,
                    BatchSize = maxRecords,
                    ShareAcquireMode = (sbyte)_options.ShareAcquireMode,
                    IsRenewAck = sendRenewAck,
                    Topics = topics,
                    ForgottenTopicsData = forgottenTopics
                };
                requestContext = PrepareFetchTelemetry(brokerId, request, requestContext);
                ShareFetchResponse response;
                try
                {
                    response = await SendShareFetchAsync(
                        connection, request, version, requestContext, fetchContext, cancellationToken)
                    .ConfigureAwait(false);
                }
                catch
                {
                    if (requestContext is null || requestContext.WriteStarted)
                    {
                        ShareMetrics?.FetchFailed(brokerId);
                    }

                    throw;
                }

                long receivedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                ShareMetrics?.FetchCompleted(brokerId, response.ThrottleTimeMs, response.ErrorCode != ErrorCode.None);

                if (attempt < RetryHelper.MaxRetries && response.ErrorCode.IsRetriable())
                {
                    response.Dispose();
                    Exception? retryError = await PrepareShareFetchRetryAsync(attempt, cancellationToken)
                        .ConfigureAwait(false);
                    if (retryError is not null)
                    {
                        return new ShareFetchBrokerResult(
                            brokerId,
                            version,
                            null,
                            brokerAcks,
                            retryError,
                            retryError);
                    }

                    continue;
                }

                // The broker applied the session changes only when it accepted the request.
                if (sessionChanged && response.ErrorCode == ErrorCode.None)
                {
                    ShareSessionManager.UpdateSessionPartitions(
                        sessionPartitions, sessionEpoch == 0, sentTopics, forgottenPartitions);
                }

                return new ShareFetchBrokerResult(brokerId, version, response, brokerAcks, null, null)
                {
                    ReceivedTimestamp = receivedTimestamp,
                    SentTopics = sentTopics,
                    OmittedAcks = omittedAcks
                };
            }
            catch (OperationCanceledException) when (_hostedRequestCancellationToken.CanBeCanceled
                && requestContext is { WriteStarted: false }
                && cancellationToken.IsCancellationRequested && !_hostedRequestCancellationToken.IsCancellationRequested)
            {
                return new ShareFetchBrokerResult(brokerId, 0, null, brokerAcks, null, null);
            }
            catch (Exception ex) when (ex is OperationCanceledException or BrokerVersionException)
            {
                // A request cancelled after its write can still advance the broker's session.
                bool unsent = ex is OperationCanceledException && !(requestContext ?? fetchContext).WriteStarted;
                if (ex is OperationCanceledException && !unsent)
                {
                    _sessionManager.ResetSession(brokerId);
                }
                // Only a submitted request has an acknowledgement outcome. A poll that resumes a
                // detached request ignores the cancellation and keeps unsent acknowledgements.
                return new ShareFetchBrokerResult(brokerId, 0, null, brokerAcks, ex, unsent ? null : ex);
            }
            catch (Exception ex)
            {
                // The broker drops a share session when its connection closes, and a request
                // whose response was lost may still have advanced the session epoch. Either way
                // the next request must open a new session, and that request cannot carry
                // acknowledgements, so only a fetch without them is retried here.
                _sessionManager.ResetSession(brokerId);
                if (brokerAcks is null
                    && attempt < RetryHelper.MaxRetries
                    && RetryHelper.IsRetriableRequestFailure(ex))
                {
                    Exception? retryError = await PrepareShareFetchRetryAsync(attempt, cancellationToken)
                        .ConfigureAwait(false);
                    if (retryError is not null)
                    {
                        return new ShareFetchBrokerResult(
                            brokerId,
                            0,
                            null,
                            brokerAcks,
                            retryError,
                            retryError);
                    }

                    continue;
                }

                LogFetchFailed(brokerId, ex);
                return new ShareFetchBrokerResult(brokerId, 0, null, brokerAcks, null, ex);
            }
        }
    }

    private static KafkaException CreateNoShareSessionException(int brokerId)
    {
        return new(
        ErrorCode.ShareSessionNotFound,
        $"No share session is open on broker {brokerId}; acknowledgements wait for the ShareFetch that opens one.",
        isRetriable: true);
    }

    private async ValueTask<Exception?> PrepareShareFetchRetryAsync(
        int zeroBasedAttempt,
        CancellationToken cancellationToken)
    {
        try
        {
            await PrepareRequestRetryAsync(zeroBasedAttempt, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async ValueTask CloseShareSessionsAsync(CancellationToken cancellationToken)
    {
        Dictionary<int, List<TopicPartition>> partitionsByBroker = GroupPartitionsByLeader(_assignmentSnapshot);
        // A broker can retain a session after every partition moved or was revoked.
        // An empty topic list closes that session without depending on current metadata.
        foreach (int brokerId in _sessionManager.GetSessionBrokers())
        {
            if (!partitionsByBroker.ContainsKey(brokerId))
            {
                partitionsByBroker.Add(brokerId, []);
            }
        }

        // Send close requests to all brokers in parallel — these are fire-and-forget
        // with MaxWaitMs=0, so there's no reason to wait for each sequentially.
        var closeTasks = new List<Task>(partitionsByBroker.Count);

        foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
        {
            closeTasks.Add(CloseSessionForBrokerAsync(brokerId, partitions, cancellationToken));
        }

        await Task.WhenAll(closeTasks).ConfigureAwait(false);
    }

    private async Task CloseSessionForBrokerAsync(
        int brokerId,
        List<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        bool telemetryPrepared = false;
        try
        {
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, cancellationToken)
                .ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            short version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.ShareFetch,
                ShareFetchRequest.LowestSupportedVersion,
                ShareFetchRequest.HighestSupportedVersion);
            var request = new ShareFetchRequest
            {
                GroupId = _options.GroupId,
                MemberId = _coordinator.MemberId!,
                ShareSessionEpoch = ShareSessionManager.CloseEpoch,
                MaxWaitMs = 0,
                MinBytes = 0,
                MaxBytes = 0,
                MaxRecords = version >= 1 ? 1 : 0,
                ShareAcquireMode = (sbyte)_options.ShareAcquireMode,
                Topics = BuildShareFetchTopics(partitions, pendingAcks: null, version, out _, out _)
            };
            KafkaRequestWriteContext? requestContext = PrepareSessionCloseTelemetry(brokerId);
            telemetryPrepared = requestContext is not null;
            ShareFetchResponse response = await SendObservedRequestAsync<ShareFetchRequest, ShareFetchResponse>(
                connection, request, version, requestContext, cancellationToken).ConfigureAwait(false);
            if (telemetryPrepared)
            {
                ShareMetrics?.FetchCompleted(brokerId, response.ThrottleTimeMs);
            }

            telemetryPrepared = false;
            response.Dispose();
        }
        catch
        {
            // The broker stream is serialized. Recover its cached marker only on failure;
            // no extra context reference needs to survive the response await.
            if (telemetryPrepared && ShareMetrics is { } metrics && metrics.RequestWriteStarted(brokerId))
            {
                metrics.FetchFailed(brokerId);
            }
            // Best-effort session close
        }
    }

    private async Task<AcknowledgeBrokerResult> SendAcknowledgeAsync(
        int brokerId,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> topicAcks,
        bool retryRetriableFailures,
        IReadOnlyDictionary<string, TopicInfo> topicsByName,
        CancellationToken cancellationToken,
        bool closeSession = false)
    {
        KafkaRequestWriteContext? requestContext = GetHostedRequestContext(brokerId);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? successfulAcknowledgements = null;
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? failedAcknowledgements = null;
        Dictionary<TopicPartition, Exception>? acknowledgementErrors = null;
        Exception? firstError = null;
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcknowledgements = topicAcks;
        int renewalGeneration = Volatile.Read(ref _unsupportedRenewalGeneration);

        for (int attempt = 0; ; attempt++)
        {
            requestContext?.Reset();
            bool responseReceived = false;
            try
            {
                List<ShareAcknowledgeTopic> topics = BuildShareAcknowledgeTopics(pendingAcknowledgements, topicsByName, out Dictionary<string, (Guid TopicId, List<ShareAcknowledgePartition> Partitions)> sentTopics);
                bool isRenewAck = ContainsRenewAcknowledgement(pendingAcknowledgements);
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, cancellationToken)
                    .ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short shareAckVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.ShareAcknowledge,
                    ShareAcknowledgeRequest.LowestSupportedVersion,
                    ShareAcknowledgeRequest.HighestSupportedVersion);
                if (isRenewAck && shareAckVersion < 2 && closeSession)
                {
                    // Closing the session releases every acquisition, so a Renew means Release
                    // here. Send it with the partition's other outcomes instead of leaving them
                    // out of the request that closes the session.
                    pendingAcknowledgements = ReplaceRenewalsWithRelease(pendingAcknowledgements);
                    isRenewAck = false;
                    topics = BuildShareAcknowledgeTopics(pendingAcknowledgements, topicsByName, out sentTopics);
                }
                else if (isRenewAck && shareAckVersion < 2)
                {
                    if (ExcludeUnsupportedRenewals(pendingAcknowledgements, renewalGeneration) is not { } remaining)
                    {
                        return new AcknowledgeBrokerResult(
                            successfulAcknowledgements,
                            failedAcknowledgements,
                            firstError,
                            acknowledgementErrors);
                    }

                    pendingAcknowledgements = remaining;
                    isRenewAck = false;
                    topics = BuildShareAcknowledgeTopics(pendingAcknowledgements, topicsByName, out sentTopics);
                }

                // Read the epoch once: another request can reset the session while this one waits.
                int sessionEpoch = closeSession ? ShareSessionManager.CloseEpoch : _sessionManager.GetSessionEpoch(brokerId);
                if (sessionEpoch == 0 && _sessionManager.HadSession(brokerId))
                {
                    // The session these acknowledgements were acquired in is gone, for example
                    // after a transport failure, an expired membership, or a session error on an
                    // earlier attempt. A ShareAcknowledge cannot open a new one: the broker rejects
                    // epoch 0. Keep them pending for the ShareFetch that opens the next session.
                    Errors.KafkaException noSession = CreateNoShareSessionException(brokerId);
                    MergeAcknowledgements(ref failedAcknowledgements, pendingAcknowledgements);
                    CollectAcknowledgementErrors(ref acknowledgementErrors, pendingAcknowledgements, noSession);
                    return new AcknowledgeBrokerResult(
                        successfulAcknowledgements,
                        failedAcknowledgements,
                        firstError ?? noSession,
                        acknowledgementErrors,
                        RequestFailed: true);
                }

                var request = new ShareAcknowledgeRequest
                {
                    GroupId = _options.GroupId,
                    MemberId = _coordinator.MemberId!,
                    ShareSessionEpoch = sessionEpoch,
                    IsRenewAck = isRenewAck,
                    Topics = topics
                };
                requestContext = PrepareAcknowledgementTelemetry(brokerId, request, requestContext);
                ShareAcknowledgeResponse response;
                try
                {
                    response = await SendHostedRequestAsync<ShareAcknowledgeRequest, ShareAcknowledgeResponse>(
                        connection, request, shareAckVersion, requestContext, cancellationToken)
                    .ConfigureAwait(false);
                }
                catch
                {
                    if (requestContext is null || requestContext.WriteStarted)
                    {
                        ShareMetrics?.AcknowledgementRequestCompleted(brokerId, failed: true);
                    }

                    throw;
                }

                responseReceived = true;
                long receivedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                ShareMetrics?.AcknowledgementRequestCompleted(brokerId, response.ErrorCode != ErrorCode.None);

                if (response.ErrorCode != ErrorCode.None)
                {
                    if (!closeSession && response.ErrorCode is (ErrorCode.ShareSessionNotFound
                        or ErrorCode.InvalidShareSessionEpoch))
                    {
                        // The thrown error reports this rejection. Counting it toward the ShareFetch
                        // streak would turn one expiry that rejects a fetch and an acknowledgement into a warning.
                        _sessionManager.ResetSession(brokerId);
                    }
                    else if (!closeSession)
                    {
                        _sessionManager.IncrementEpoch(brokerId);
                    }

                    throw KafkaException.FromErrorCode(response.ErrorCode,
                        $"ShareAcknowledge failed for broker {brokerId}: {response.ErrorCode} - {response.ErrorMessage}");
                }

                if (!closeSession)
                {
                    _sessionManager.IncrementEpoch(brokerId);
                }

                if (isRenewAck)
                {
                    Volatile.Write(ref _acquisitionLockTimeoutMs, response.AcquisitionLockTimeoutMs);
                }

                AcknowledgementFailures? acknowledgementFailures = GetAcknowledgementFailures(
                    response,
                    pendingAcknowledgements,
                    sentTopics);
                if (acknowledgementFailures is null)
                {
                    RecordRenewalReceipt(pendingAcknowledgements, receivedTimestamp);
                    MergeAcknowledgements(ref successfulAcknowledgements, pendingAcknowledgements);
                    return new AcknowledgeBrokerResult(
                        successfulAcknowledgements,
                        failedAcknowledgements,
                        firstError,
                        acknowledgementErrors);
                }

                ApplyAcknowledgeLeaderHints(response);
                SplitAcknowledgements(
                    pendingAcknowledgements,
                    acknowledgementFailures,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? successfulThisAttempt,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? failedThisAttempt);
                RecordAcknowledgementFailureMetrics(failedThisAttempt);
                RecordRenewalReceipt(successfulThisAttempt, receivedTimestamp);
                MergeAcknowledgements(ref successfulAcknowledgements, successfulThisAttempt);

                SplitRetriableAcknowledgements(
                    failedThisAttempt!,
                    acknowledgementFailures,
                    retryRetriableFailures,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? retriableAcknowledgements,
                    out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? terminalAcknowledgements);
                if (terminalAcknowledgements is not null)
                {
                    MergeAcknowledgements(ref failedAcknowledgements, terminalAcknowledgements);
                    CollectAcknowledgementErrors(
                        ref acknowledgementErrors,
                        acknowledgementFailures.Errors,
                        terminalAcknowledgements.Keys);
                    firstError ??= acknowledgementFailures.GetFirstError(terminalAcknowledgements.Keys);
                }

                if (retriableAcknowledgements is not null && attempt < RetryHelper.MaxRetries)
                {
                    pendingAcknowledgements = retriableAcknowledgements;
                    await PrepareRequestRetryAsync(attempt, cancellationToken, topicsToRefresh: GetAcknowledgementTopics(pendingAcknowledgements))
                        .ConfigureAwait(false);
                    continue;
                }

                if (retriableAcknowledgements is not null)
                {
                    MergeAcknowledgements(ref failedAcknowledgements, retriableAcknowledgements);
                    CollectAcknowledgementErrors(
                        ref acknowledgementErrors,
                        acknowledgementFailures.Errors,
                        retriableAcknowledgements.Keys);
                    firstError ??= acknowledgementFailures.GetFirstError(retriableAcknowledgements.Keys);
                }

                return new AcknowledgeBrokerResult(
                    successfulAcknowledgements,
                    failedAcknowledgements,
                    firstError,
                    acknowledgementErrors);
            }
            catch (BrokerVersionException)
            {
                throw;
            }
            catch (OperationCanceledException) when (attempt == 0 && _hostedRequestCancellationToken.CanBeCanceled
                && requestContext is { WriteStarted: false }
                && cancellationToken.IsCancellationRequested && !_hostedRequestCancellationToken.IsCancellationRequested)
            {
                return AcknowledgeBrokerResult.NotSent(pendingAcknowledgements);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // A request cancelled after its write can still advance the broker's session.
                if (!responseReceived && !closeSession && (requestContext is null || requestContext.WriteStarted))
                {
                    _sessionManager.ResetSession(brokerId);
                }

                MergeAcknowledgements(ref failedAcknowledgements, pendingAcknowledgements);
                return new AcknowledgeBrokerResult(
                    successfulAcknowledgements,
                    failedAcknowledgements,
                    ex,
                    acknowledgementErrors,
                    RequestFailed: true);
            }
            catch (Exception ex) when (!responseReceived && !closeSession)
            {
                // The broker drops a share session when its connection closes, and a request
                // whose response was lost may still have advanced the session epoch. The next
                // request must open a new session, which a ShareAcknowledge cannot do, so these
                // acknowledgements wait for a ShareFetch to open it instead of being retried here.
                _sessionManager.ResetSession(brokerId);
                MergeAcknowledgements(ref failedAcknowledgements, pendingAcknowledgements);
                CollectAcknowledgementErrors(
                    ref acknowledgementErrors,
                    pendingAcknowledgements,
                    ex);
                return new AcknowledgeBrokerResult(
                    successfulAcknowledgements,
                    failedAcknowledgements,
                    firstError ?? ex,
                    acknowledgementErrors,
                    RequestFailed: true);
            }
            catch (Exception ex) when (retryRetriableFailures
                                       && attempt < RetryHelper.MaxRetries
                                       && RetryHelper.IsRetriableRequestFailure(ex))
            {
                try
                {
                    await PrepareRequestRetryAsync(attempt, cancellationToken, topicsToRefresh: GetAcknowledgementTopics(pendingAcknowledgements))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException cancellationException) when (cancellationToken.IsCancellationRequested)
                {
                    MergeAcknowledgements(ref failedAcknowledgements, pendingAcknowledgements);
                    return new AcknowledgeBrokerResult(
                        successfulAcknowledgements,
                        failedAcknowledgements,
                        cancellationException,
                        acknowledgementErrors,
                        RequestFailed: true);
                }
            }
            catch (Exception ex)
            {
                MergeAcknowledgements(ref failedAcknowledgements, pendingAcknowledgements);
                CollectAcknowledgementErrors(
                    ref acknowledgementErrors,
                    pendingAcknowledgements,
                    ex);
                return new AcknowledgeBrokerResult(
                    successfulAcknowledgements,
                    failedAcknowledgements,
                    firstError ?? ex,
                    acknowledgementErrors,
                    RequestFailed: true);
            }
        }
    }

    private async ValueTask<ClusterMetadataSnapshot> RecoverAcknowledgementRoutesAsync(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> unresolved,
        CancellationToken cancellationToken)
    {
        HashSet<string> topics = GetAcknowledgementTopics(unresolved);
        // A sibling refresh can replace the cache as soon as the lookup completes.
        // Hold the recovered topics until routing has its own immutable snapshot.
        using IDisposable? interest = _metadataManager.SharedTopics?.Retain(topics);
        await PrepareRequestRetryAsync(0, cancellationToken, unresolved.Keys, topics).ConfigureAwait(false);
        return _metadataManager.Metadata.CaptureSnapshot();
    }

    private static HashSet<string> GetAcknowledgementTopics(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
    {
        // Acknowledgements can outlive the subscription that delivered them.
        var topics = new HashSet<string>(StringComparer.Ordinal);
        foreach (TopicPartition partition in acknowledgements.Keys)
        {
            topics.Add(partition.Topic);
        }

        return topics;
    }

    private async ValueTask PrepareRequestRetryAsync(
        int zeroBasedAttempt,
        CancellationToken cancellationToken,
        IReadOnlyCollection<TopicPartition>? partitionsAwaitingLeader = null,
        HashSet<string>? topicsToRefresh = null)
    {
        try
        {
            _partitionMetadataRefreshRequested = false;
            if (topicsToRefresh is null)
            {
                await _metadataManager.RefreshMetadataAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _metadataManager.RefreshTopicMetadataAsync(topicsToRefresh, allowAutoTopicCreation: false, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException
            && !cancellationToken.IsCancellationRequested)
        {
            // Best-effort: preserve the original request failure if retries exhaust.
        }
        catch (Exception ex) when (RetryHelper.IsRetriableRequestFailure(ex)
            && !cancellationToken.IsCancellationRequested)
        {
            // Same best-effort behavior for transient transport failures.
        }

        if (partitionsAwaitingLeader is not null)
        {
            foreach (TopicPartition partition in partitionsAwaitingLeader)
            {
                if (_metadataManager.Metadata.GetPartitionLeader(partition.Topic, partition.Partition) is not null)
                {
                    return;
                }
            }
        }

        int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
            _options.RetryBackoffMs,
            _options.RetryBackoffMaxMs,
            zeroBasedAttempt + 1);
        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Groups assigned partitions by their leader broker.
    /// </summary>
    private Dictionary<int, List<TopicPartition>> GroupPartitionsByLeader(
        TopicPartitionSet assignment, Dictionary<int, List<TopicPartition>>? reusable = null,
        Dictionary<TopicPartition, PartitionFetchError>? fetchErrors = null, long now = 0)
    {
        Dictionary<int, List<TopicPartition>> result = reusable ?? new Dictionary<int, List<TopicPartition>>();
        // Partitions backing off after a fetch error at `now` are skipped until their retry time.

        foreach (TopicPartition tp in assignment)
        {
            if (fetchErrors is not null && IsPartitionFetchSuspended(fetchErrors, tp, now))
            {
                continue;
            }

            BrokerNode? leaderNode = _metadataManager.Metadata.GetPartitionLeader(tp.Topic, tp.Partition);
            if (leaderNode is null)
            {
                continue;
            }

            if (!result.TryGetValue(leaderNode.NodeId, out List<TopicPartition>? list))
            {
                if (reusable is not null && _sparePartitionGroups.Count != 0)
                {
                    int last = _sparePartitionGroups.Count - 1;
                    list = _sparePartitionGroups[last];
                    _sparePartitionGroups.RemoveAt(last);
                }
                else
                {
                    list = [];
                }

                result[leaderNode.NodeId] = list;
            }

            list.Add(tp);
        }

        return result;
    }

    /// <summary>
    /// Parses records from a partition's raw record bytes eagerly. This is needed because
    /// KafkaProtocolReader is a ref struct and cannot cross yield boundaries.
    /// Keep this no-preparer path isolated from the preparation-aware parser below: it is the
    /// established hot path and is covered by before/after allocation and throughput benchmarks.
    /// ShareFetchResponse borrows frame bytes during response decoding. This later RecordBatch.Read
    /// runs outside that parsing scope and copies into independent pooled batch storage, so a renewed
    /// record retains its batch rather than the complete multi-partition response frame.
    /// Only tests and benchmarks call it. A deserialization failure or a batch it cannot decode
    /// fails the whole call, discarding the records parsed before it; the poll paths deliver
    /// those records first.
    /// </summary>
    private List<ShareConsumeResult<TKey, TValue>> ParsePartitionRecords(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        int maxRecords)
    {
        int firstUndisclosedOwner = _polledBatchOwners.Count;
        var parserState = new DeserializerPreparationParserState();
        List<ShareConsumeResult<TKey, TValue>> results = [];
        try
        {
            ParsePartitionRecordsCore(topicInfo, partition, maxRecords, results, ref parserState);
            if (_deserializationFailure is { } failure)
            {
                _deserializationFailure = null;
                throw failure;
            }

            if (_skippedBatchFailure is { } skipped)
            {
                _skippedBatchFailure = null;
                throw skipped;
            }

            return results;
        }
        catch
        {
            // This eager call never returned its results. Release only its owners;
            // earlier partition deliveries still borrow their storage until the next poll.
            ReleaseUndisclosedBatchOwners(firstUndisclosedOwner);
            throw;
        }
        finally
        {
            parserState.DisposeCurrentBatch();
        }
    }

    private void ParsePartitionRecordsCore(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        int maxRecords,
        List<ShareConsumeResult<TKey, TValue>> results,
        ref DeserializerPreparationParserState parserState)
    {
        if (_activeTelemetryFetch is null)
        {
            ParsePartitionRecordsCore<RecordTelemetryDisabled>(topicInfo, partition, maxRecords, results, ref parserState);
        }
        else
        {
            ParsePartitionRecordsCore<RecordTelemetryEnabled>(topicInfo, partition, maxRecords, results, ref parserState);
        }
    }

    private void ParsePartitionRecordsCore<TRecordTelemetry>(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        int maxRecords,
        List<ShareConsumeResult<TKey, TValue>> results,
        ref DeserializerPreparationParserState parserState)
        where TRecordTelemetry : struct
    {
        ShareConsumerTelemetryMetrics.FetchSample? telemetryFetch = _activeTelemetryFetch;
        int initialCount = results.Count;
        long parsedBytes = 0;
        long decompressedBytes = 0;
        // A parser call covers one partition; reuse its owner pool across source batches.
        ShareRecordBatchOwner.Pool? ownerPool = null;
        ActiveAcquiredRange acquiredRange = default;
        while (results.Count < maxRecords)
        {
            if (parserState.CurrentBatch is null)
            {
                if (parserState.NextBatchByteOffset >= partition.RecordBytes.Length)
                {
                    break;
                }

                // The window's records hold their batches until the next poll. Once it holds a limit's
                // worth of decompressed data, the next poll reads on, so one window of small, highly
                // compressed batches cannot hold far more memory than one batch may.
                if (decompressedBytes >= _options.MaxDecompressedBatchBytes && results.Count != initialCount)
                {
                    break;
                }

                var reader = new KafkaProtocolReader(partition.RecordBytes[parserState.NextBatchByteOffset..]);
                try
                {
                    parserState.CurrentBatch = RecordBatch.ReadForShareConsumer(ref reader, _compressionCodecs,
                        _recordBuffers ??= new ShareRecordBufferPool(_options.FetchMaxBytes), _options.MaxDecompressedBatchBytes);
                }
                catch (InsufficientDataException)
                {
                    TrackTruncatedTailGaps(topicInfo, partition, ref parserState);
                    parserState.NextBatchByteOffset = partition.RecordBytes.Length;
                    break;
                }
                catch (DecompressedBatchTooLargeException oversized)
                {
                    // The records parsed before it are delivered first; the poll throws once they are.
                    SkipUnreadableBatch(topicInfo, partition, ref parserState, checked((int)reader.Consumed),
                        oversized.BaseOffset, oversized.NextOffset, oversized);
                    break;
                }
                catch (CompressionCodecNotRegisteredException missingCodec)
                {
                    // The whole batch was read before its codec was looked up. Handled like an oversized batch.
                    long nextOffset = RecordBatch.ReadNextOffset(
                        partition.RecordBytes.Span[parserState.NextBatchByteOffset..], out long baseOffset);
                    SkipUnreadableBatch(topicInfo, partition, ref parserState, checked((int)reader.Consumed),
                        baseOffset, nextOffset, missingCodec);
                    break;
                }

                decompressedBytes += parserState.CurrentBatch.DecompressedRecordDataBytes;
                parserState.NextBatchByteOffset += checked((int)reader.Consumed);
                if (IsControlBatch(parserState.CurrentBatch))
                {
                    parserState.DisposeCurrentBatch();
                    continue;
                }

                parserState.CurrentBatch.ConfigureHeaderRouting(_recordHeaderRoutingPlan);
            }

            RecordBatch batch = parserState.CurrentBatch;
            // Parse the records this window can deliver in one pass rather than one reader per record.
            int parsedCount = batch.ParseLazyRecordsUpTo(parserState.RecordIndex, parserState.RecordIndex + (long)(maxRecords - results.Count) - 1);
            while (results.Count < maxRecords)
            {
                if (parserState.RecordIndex >= parsedCount)
                {
                    // Unacquired records used none of the budget: parse the next window, if any.
                    if (parserState.RecordIndex >= batch.LazyRecordCount)
                    {
                        break;
                    }

                    parsedCount = batch.ParseLazyRecordsUpTo(parserState.RecordIndex, parserState.RecordIndex + (long)(maxRecords - results.Count) - 1);
                    continue;
                }

                ref readonly Record record = ref batch.GetParsedLazyRecord(parserState.RecordIndex);
                long offset = batch.BaseOffset + record.OffsetDelta;
                AdvanceGapCursor(topicInfo, partition, offset, ref parserState);
                int deliveryCount = acquiredRange.GetDeliveryCount(
                    partition.AcquiredRecords, offset, ref parserState.AcquiredRecordIndex);
                if (deliveryCount < 0)
                {
                    parserState.RecordIndex++;
                    continue;
                }
                // A key deserializer can synchronously poll another consumer on this thread.
                var serializationContext = new SerializationContext { Topic = topicInfo.Name };
                serializationContext.Component = SerializationComponent.Key;
                serializationContext.KeyData = ReadOnlyMemory<byte>.Empty;
                serializationContext.IsNull = record.IsKeyNull;
                RecordHeaderRoutingLookup headerRouting = record.CreateHeaderRoutingLookup(
                    _recordHeaderRoutingPlan);
                Headers? materializedHeaders = _recordHeaderDeserializationHeaders;
                if (materializedHeaders is not null)
                {
                    headerRouting.CopyTo(materializedHeaders);
                }

                serializationContext.Headers = headerRouting.KeyRequiresMaterializedHeaders
                    ? materializedHeaders
                    : null;
                TKey? key;
                TValue? value;
                try
                {
                    key = record.IsKeyNull
                        ? default
                        : RecordHeaderDeserializer.Deserialize(
                            _keyDeserializer,
                            record.Key,
                            serializationContext,
                            in headerRouting);

                    serializationContext.Component = SerializationComponent.Value;
                    serializationContext.KeyData = SerializationContext.NormalizeKeyData(
                        record.Key,
                        record.IsKeyNull);
                    serializationContext.IsNull = record.IsValueNull;
                    serializationContext.Headers = headerRouting.ValueRequiresMaterializedHeaders
                        ? materializedHeaders
                        : null;
                    value = record.IsValueNull
                        ? default!
                        : RecordHeaderDeserializer.Deserialize(
                            _valueDeserializer,
                            record.Value,
                            serializationContext,
                            in headerRouting);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    CaptureDeserializationFailure(serializationContext.Component, topicInfo, partition,
                        batch, in record, deliveryCount, exception);
                    parserState.RecordIndex++;
                    break;
                }

                Header[] headers = Array.Empty<Header>();
                if (record.Headers is not null && record.HeaderCount > 0)
                {
                    headers = new Header[record.HeaderCount];
                    Array.Copy(record.Headers, headers, record.HeaderCount);
                }

                if (_rawRecords is not null)
                {
                    CaptureRawRecord(new TopicPartitionOffset(topicInfo.Name, partition.PartitionIndex, offset),
                        record.IsKeyNull ? (ReadOnlyMemory<byte>?)null : record.Key,
                        record.IsValueNull ? (ReadOnlyMemory<byte>?)null : record.Value);
                }

                if (!_inputIsolatedDeserializers || headers.Length != 0)
                {
                    parserState.CurrentOwner ??= RetainParsedBatch(
                        ownerPool ??= GetRecordBatchOwnerPool(new TopicPartition(topicInfo.Name, partition.PartitionIndex), topicInfo), batch);
                }

                var result = new ShareConsumeResult<TKey, TValue>
                {
                    Topic = topicInfo.Name,
                    AcquisitionTopic = topicInfo,
                    Partition = partition.PartitionIndex,
                    Offset = offset,
                    Key = key,
                    Value = value,
                    Headers = headers,
                    TimestampMs = batch.GetRecordTimestamp(record.TimestampDelta),
                    DeliveryCount = deliveryCount
                };
                if (parserState.CurrentOwner is { } owner)
                {
                    result.AttachBatchOwner(owner);
                }

                results.Add(result);
                if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
                {
                    parsedBytes += record.Length + Record.VarIntSize(record.Length);
                }

                parserState.RecordIndex++;
            }

            if (parserState.RecordIndex >= batch.LazyRecordCount)
            {
                CompleteParsedBatch(topicInfo, partition, ref parserState);
            }

            if (_deserializationFailure is not null)
            {
                break;
            }
        }

        TrackTrailingGaps(topicInfo, partition, ref parserState);
        if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
        {
            ShareMetrics!.Parsed(telemetryFetch!, parsedBytes, results.Count - initialCount);
        }
    }

    // The caller preserves parserState across preparation awaits so each record batch is
    // parsed and decompressed once even when several records require cold preparation.
    internal PendingDeserializerPreparation? ParsePartitionRecordsWithPreparation(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        int maxRecords,
        List<ShareConsumeResult<TKey, TValue>> results,
        ref DeserializerPreparationParserState parserState,
        bool hasRetainedKey,
        TKey? retainedKey)
    {
        ShareConsumerTelemetryMetrics.FetchSample? telemetryFetch = _activeTelemetryFetch;
        int initialCount = results.Count;
        try
        {
            PendingDeserializerPreparation? pending = telemetryFetch is null
                ? ParsePartitionRecordsWithPreparationCore<RecordTelemetryDisabled>(
                    topicInfo, partition, maxRecords, results, ref parserState, hasRetainedKey, retainedKey)
                : ParsePartitionRecordsWithPreparationCore<RecordTelemetryEnabled>(
                    topicInfo, partition, maxRecords, results, ref parserState, hasRetainedKey, retainedKey);
            if (telemetryFetch is not null)
            {
                telemetryFetch.PendingRecords += results.Count - initialCount;
                if (pending is null)
                {
                    // A preparation suspension keeps this window's accounting local
                    // until it completes. Earlier delivered windows stay committed.
                    ShareMetrics!.Parsed(telemetryFetch, telemetryFetch.PendingBytes, telemetryFetch.PendingRecords);
                    telemetryFetch.ResetPending();
                }
            }

            return pending;
        }
        catch
        {
            telemetryFetch?.ResetPending();
            throw;
        }
    }

    private PendingDeserializerPreparation? ParsePartitionRecordsWithPreparationCore<TRecordTelemetry>(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        int maxRecords,
        List<ShareConsumeResult<TKey, TValue>> results,
        ref DeserializerPreparationParserState parserState,
        bool hasRetainedKey,
        TKey? retainedKey)
        where TRecordTelemetry : struct
    {
        ShareConsumerTelemetryMetrics.FetchSample? telemetryFetch = _activeTelemetryFetch;
        long parsedBytes = 0;
        int initialCount = results.Count;
        long decompressedBytes = 0;
        try
        {
            ShareRecordBatchOwner.Pool? ownerPool = null;
            ActiveAcquiredRange acquiredRange = default;
            while (results.Count < maxRecords)
            {
                if (parserState.CurrentBatch is null)
                {
                    if (parserState.NextBatchByteOffset >= partition.RecordBytes.Length)
                    {
                        break;
                    }

                    // As in ParsePartitionRecordsCore: a window holds at most a limit's worth of
                    // decompressed data past its first batch.
                    if (decompressedBytes >= _options.MaxDecompressedBatchBytes && results.Count != initialCount)
                    {
                        break;
                    }

                    var reader = new KafkaProtocolReader(
                        partition.RecordBytes[parserState.NextBatchByteOffset..]);
                    try
                    {
                        parserState.CurrentBatch = RecordBatch.ReadForShareConsumer(ref reader, _compressionCodecs,
                            _recordBuffers ??= new ShareRecordBufferPool(_options.FetchMaxBytes), _options.MaxDecompressedBatchBytes);
                    }
                    catch (InsufficientDataException)
                    {
                        TrackTruncatedTailGaps(topicInfo, partition, ref parserState);
                        parserState.NextBatchByteOffset = partition.RecordBytes.Length;
                        break; // Partial batch
                    }
                    catch (DecompressedBatchTooLargeException oversized)
                    {
                        // As in ParsePartitionRecordsCore: the records before it are delivered first.
                        SkipUnreadableBatch(topicInfo, partition, ref parserState, checked((int)reader.Consumed),
                            oversized.BaseOffset, oversized.NextOffset, oversized);
                        break;
                    }
                    catch (CompressionCodecNotRegisteredException missingCodec)
                    {
                        long nextOffset = RecordBatch.ReadNextOffset(
                            partition.RecordBytes.Span[parserState.NextBatchByteOffset..], out long baseOffset);
                        SkipUnreadableBatch(topicInfo, partition, ref parserState, checked((int)reader.Consumed),
                            baseOffset, nextOffset, missingCodec);
                        break;
                    }

                    decompressedBytes += parserState.CurrentBatch.DecompressedRecordDataBytes;
                    parserState.NextBatchByteOffset += checked((int)reader.Consumed);
                    if (IsControlBatch(parserState.CurrentBatch))
                    {
                        parserState.DisposeCurrentBatch();
                        continue;
                    }

                    parserState.CurrentBatch.ConfigureHeaderRouting(_recordHeaderRoutingPlan);
                }

                RecordBatch batch = parserState.CurrentBatch;
                // As in ParsePartitionRecordsCore: one parse pass per window of deliverable records.
                int parsedCount = batch.ParseLazyRecordsUpTo(parserState.RecordIndex, parserState.RecordIndex + (long)(maxRecords - results.Count) - 1);
                while (results.Count < maxRecords)
                {
                    if (parserState.RecordIndex >= parsedCount)
                    {
                        if (parserState.RecordIndex >= batch.LazyRecordCount)
                        {
                            break;
                        }

                        parsedCount = batch.ParseLazyRecordsUpTo(parserState.RecordIndex, parserState.RecordIndex + (long)(maxRecords - results.Count) - 1);
                        continue;
                    }

                    ref readonly Record record = ref batch.GetParsedLazyRecord(parserState.RecordIndex);
                    long offset = batch.BaseOffset + record.OffsetDelta;
                    AdvanceGapCursor(topicInfo, partition, offset, ref parserState);

                    int deliveryCount = acquiredRange.GetDeliveryCount(
                        partition.AcquiredRecords,
                        offset,
                        ref parserState.AcquiredRecordIndex);
                    if (deliveryCount < 0)
                    {
                        parserState.RecordIndex++;
                        continue;
                    }

                    // Keep nested consumer calls from changing this record's context.
                    var serializationContext = new SerializationContext { Topic = topicInfo.Name };
                    serializationContext.Component = SerializationComponent.Key;
                    serializationContext.KeyData = ReadOnlyMemory<byte>.Empty;
                    serializationContext.IsNull = record.IsKeyNull;
                    RecordHeaderRoutingLookup headerRouting = record.CreateHeaderRoutingLookup(
                        _recordHeaderRoutingPlan);
                    Headers? materializedHeaders = _recordHeaderDeserializationHeaders;
                    if (materializedHeaders is not null)
                    {
                        headerRouting.CopyTo(materializedHeaders);
                    }

                    serializationContext.Headers = headerRouting.KeyRequiresMaterializedHeaders
                        ? materializedHeaders
                        : null;
                    TKey? key = default;
                    TValue value;
                    try
                    {
                        if (!record.IsKeyNull)
                        {
                            if (hasRetainedKey)
                            {
                                key = retainedKey;
                            }
                            else if (_keyDeserializerPreparer is { } keyPreparer)
                            {
                                if (!TryDeserializePrepared(
                                        keyPreparer,
                                        record.Key,
                                        serializationContext,
                                        in headerRouting,
                                        out key))
                                {
                                    return CreatePendingPreparation(
                                        SerializationComponent.Key,
                                        topicInfo.Name,
                                        offset,
                                        record,
                                        retainedKey: default,
                                        hasRetainedKey: false);
                                }
                            }
                            else
                            {
                                key = RecordHeaderDeserializer.Deserialize(
                                    _keyDeserializer,
                                    record.Key,
                                    serializationContext,
                                    in headerRouting);
                            }
                        }

                        serializationContext.Component = SerializationComponent.Value;
                        serializationContext.KeyData = SerializationContext.NormalizeKeyData(
                            record.Key,
                            record.IsKeyNull);
                        serializationContext.IsNull = record.IsValueNull;
                        serializationContext.Headers = headerRouting.ValueRequiresMaterializedHeaders
                            ? materializedHeaders
                            : null;
                        if (record.IsValueNull)
                        {
                            value = default!;
                        }
                        else if (_valueDeserializerPreparer is { } valuePreparer)
                        {
                            if (!TryDeserializePrepared(
                                    valuePreparer,
                                    record.Value,
                                    serializationContext,
                                    in headerRouting,
                                    out value))
                            {
                                return CreatePendingPreparation(
                                    SerializationComponent.Value,
                                    topicInfo.Name,
                                    offset,
                                    record,
                                    key,
                                    hasRetainedKey: !record.IsKeyNull);
                            }
                        }
                        else
                        {
                            value = RecordHeaderDeserializer.Deserialize(
                                _valueDeserializer,
                                record.Value,
                                serializationContext,
                                in headerRouting);
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        CaptureDeserializationFailure(serializationContext.Component, topicInfo, partition,
                            batch, in record, deliveryCount, exception);
                        parserState.RecordIndex++;
                        break;
                    }

                    Header[] headers = Array.Empty<Header>();
                    if (record.Headers is not null && record.HeaderCount > 0)
                    {
                        headers = new Header[record.HeaderCount];
                        Array.Copy(record.Headers, headers, record.HeaderCount);
                    }

                    if (_rawRecords is not null)
                    {
                        CaptureRawRecord(new TopicPartitionOffset(topicInfo.Name, partition.PartitionIndex, offset),
                            record.IsKeyNull ? (ReadOnlyMemory<byte>?)null : record.Key,
                            record.IsValueNull ? (ReadOnlyMemory<byte>?)null : record.Value);
                    }

                    if (!_inputIsolatedDeserializers || headers.Length != 0)
                    {
                        parserState.CurrentOwner ??= RetainParsedBatch(
                            ownerPool ??= GetRecordBatchOwnerPool(new TopicPartition(topicInfo.Name, partition.PartitionIndex), topicInfo), batch);
                    }

                    var result = new ShareConsumeResult<TKey, TValue>
                    {
                        Topic = topicInfo.Name,
                        AcquisitionTopic = topicInfo,
                        Partition = partition.PartitionIndex,
                        Offset = offset,
                        Key = key,
                        Value = value,
                        Headers = headers,
                        TimestampMs = batch.GetRecordTimestamp(record.TimestampDelta),
                        DeliveryCount = deliveryCount
                    };
                    if (parserState.CurrentOwner is { } owner)
                    {
                        result.AttachBatchOwner(owner);
                    }

                    results.Add(result);
                    if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
                    {
                        parsedBytes += record.Length + Record.VarIntSize(record.Length);
                    }

                    parserState.RecordIndex++;
                    hasRetainedKey = false;
                    retainedKey = default;
                }

                if (parserState.RecordIndex >= batch.LazyRecordCount)
                {
                    CompleteParsedBatch(topicInfo, partition, ref parserState);
                }

                if (_deserializationFailure is not null)
                {
                    break;
                }
            }

            TrackTrailingGaps(topicInfo, partition, ref parserState);
            return null;
        }
        finally
        {
            if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
            {
                telemetryFetch!.PendingBytes += parsedBytes;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDeserializePrepared<T>(
        IAsyncDeserializerPreparer<T> preparer,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers,
        out T value)
    {
        return preparer is IRecordHeaderAsyncDeserializerPreparer<T> headerPreparer
            ? headerPreparer.TryDeserialize(data, context, in headers, out value)
            : preparer.TryDeserialize(data, context, out value);
    }

    private PendingDeserializerPreparation CreatePendingPreparation(
        SerializationComponent component,
        string topic,
        long offset,
        in Record record,
        TKey? retainedKey,
        bool hasRetainedKey)
    {
        Memory<byte> keyData = record.IsKeyNull ? default : record.Key.ToArray().AsMemory();
        ReadOnlyMemory<byte> data = component == SerializationComponent.Key
            ? keyData
            : record.IsValueNull
                ? ReadOnlyMemory<byte>.Empty
                : record.Value.ToArray();
        Header[]? headers = null;
        if (record.Headers is not null && record.HeaderCount > 0)
        {
            headers = new Header[record.HeaderCount];
            for (int index = 0; index < record.HeaderCount; index++)
            {
                Header header = record.Headers[index];
                headers[index] = new Header(header.Key, header.GetValueAsArray());
            }
        }

        var durableRecord = new Record
        {
            Headers = headers,
            HeaderCount = headers?.Length ?? 0
        };
        if (_recordHeaderRoutingPlan is not null)
        {
            durableRecord = durableRecord.IndexHeaders(_recordHeaderRoutingPlan);
        }

        return new PendingDeserializerPreparation(
            component,
            offset,
            data,
            new SerializationContext
            {
                Topic = topic,
                Component = component,
                KeyData = component == SerializationComponent.Value ? keyData : ReadOnlyMemory<byte>.Empty,
                IsNull = component == SerializationComponent.Key ? record.IsKeyNull : record.IsValueNull
            },
            durableRecord.CreateHeaderRoutingLookup(_recordHeaderRoutingPlan),
            retainedKey,
            hasRetainedKey);
    }

    internal ValueTask PrepareDeserializerAsync(
        PendingDeserializerPreparation pending,
        CancellationToken cancellationToken)
    {
        return pending.Component == SerializationComponent.Key
            ? PrepareDeserializerAsync(
                _keyDeserializerPreparer ??
                    throw new InvalidOperationException("Key deserializer does not support preparation."),
                pending.Data,
                pending.Context,
                pending.HeaderRouting,
                cancellationToken)
            : PrepareDeserializerAsync(
                _valueDeserializerPreparer ??
                    throw new InvalidOperationException("Value deserializer does not support preparation."),
                pending.Data,
                pending.Context,
                pending.HeaderRouting,
                cancellationToken);
    }

    private static ValueTask PrepareDeserializerAsync<T>(
        IAsyncDeserializerPreparer<T> preparer,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headers,
        CancellationToken cancellationToken)
    {
        return preparer is IRecordHeaderAsyncDeserializerPreparer<T> headerPreparer
            ? headerPreparer.PrepareAsync(data, context, headers, cancellationToken)
            : preparer.PrepareAsync(data, context, cancellationToken);
    }

    internal sealed class PendingDeserializerPreparation(
        SerializationComponent component,
        long offset,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headerRouting,
        TKey? retainedKey,
        bool hasRetainedKey)
    {
        internal SerializationComponent Component
        {
            get;
        } = component;
        internal long Offset
        {
            get;
        } = offset;
        internal ReadOnlyMemory<byte> Data
        {
            get;
        } = data;
        internal SerializationContext Context
        {
            get;
        } = context;
        internal RecordHeaderRoutingLookup HeaderRouting
        {
            get;
        } = headerRouting;
        internal TKey? RetainedKey
        {
            get;
        } = retainedKey;
        internal bool HasRetainedKey
        {
            get;
        } = hasRetainedKey;
    }

    internal struct DeserializerPreparationParserState
    {
        internal RecordBatch? CurrentBatch;
        internal ShareRecordBatchOwner? CurrentOwner;
        internal int NextBatchByteOffset;
        internal int RecordIndex;
        internal int AcquiredRecordIndex;
        // Lowest offset the parser has not walked. Acquired offsets that it passes
        // without a data record are gaps.
        internal long NextGapOffset;
        internal int GapRangeIndex;

        internal void DisposeCurrentBatch()
        {
            if (CurrentOwner is null)
            {
                CurrentBatch?.DisposeAndReturnUnownedConsumerBatch();
            }
            else
            {
                CurrentOwner.CompleteParsing();
            }

            CurrentOwner = null;
            CurrentBatch = null;
            RecordIndex = 0;
        }
    }

    /// <summary>
    /// Builds ShareFetch request topics with optional inline acknowledgement batches.
    /// </summary>
    private List<ShareFetchRequestTopic> BuildShareFetchTopics(
        List<TopicPartition> partitions,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        short version,
        out Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)> topicMap,
        out bool omittedAcks)
    {
        topicMap = new Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)>();
        omittedAcks = false;
        ClusterMetadataSnapshot metadata = _metadataManager.Metadata.CaptureSnapshot();
        Guid currentTopicId = default;
        string? currentTopic = null;
        List<ShareFetchRequestPartition>? currentPartitions = null;

        foreach (TopicPartition tp in partitions)
        {
            // Assigned partitions commonly arrive in topic runs. Keep the current
            // request entry without hashing the same topic for every partition.
            if (currentPartitions is null || currentTopic != tp.Topic)
            {
                if (!topicMap.TryGetValue(tp.Topic, out (Guid TopicId, List<ShareFetchRequestPartition> Partitions) entry))
                {
                    if (!metadata.Topics.TryGetValue(tp.Topic, out TopicInfo? topicInfo) || topicInfo.TopicId == Guid.Empty)
                    {
                        if (pendingAcks?.ContainsKey(tp) == true)
                        {
                            omittedAcks = true;
                            _partitionMetadataRefreshRequested = true;
                        }

                        continue;
                    }

                    entry = (topicInfo.TopicId, []);
                    topicMap[tp.Topic] = entry;
                }

                currentTopicId = entry.TopicId;
                currentTopic = tp.Topic;
                currentPartitions = entry.Partitions;
            }

            List<AcknowledgementBatchData>? ackBatches = null;
            pendingAcks?.TryGetValue(tp, out ackBatches);
            if (AcquisitionBatches.IsStale(ackBatches, currentTopicId))
            {
                ackBatches = null;
                omittedAcks = true;
            }

            var fetchPartition = new ShareFetchRequestPartition
            {
                PartitionIndex = tp.Partition,
                PartitionMaxBytes = version == 0 ? _options.MaxPartitionFetchBytes : 0,
                AcknowledgementData = ackBatches
            };

            currentPartitions.Add(fetchPartition);
        }

        var topics = new List<ShareFetchRequestTopic>(topicMap.Count);
        foreach ((_, (Guid topicId, List<ShareFetchRequestPartition>? fetchPartitions)) in topicMap)
        {
            topics.Add(new ShareFetchRequestTopic
            {
                TopicId = topicId,
                Partitions = fetchPartitions
            });
        }

        return topics;
    }

    /// <summary>
    /// Finds the share-session partitions that an incremental ShareFetch must forget: partitions it
    /// no longer sends to this broker because they left the assignment, their leader moved, or their
    /// topic was deleted or recreated. A partition that is only backing off stays in the session.
    /// Returns whether the request changes the session. In the steady state it does not, and this
    /// costs one lookup per sent partition and allocates nothing.
    /// </summary>
    private bool PrepareSessionPartitionsUpdate(
        int brokerId,
        int sessionEpoch,
        Dictionary<TopicPartition, Guid> session,
        Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)> sentTopics,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        out List<ShareFetchForgottenTopic>? forgottenTopics,
        out List<TopicPartition>? forgottenPartitions)
    {
        forgottenTopics = null;
        forgottenPartitions = null;
        // A request that opens a session (epoch 0) starts it empty, so it has nothing to forget.
        if (sessionEpoch == 0)
        {
            return true;
        }

        int sentCount = 0;
        int matched = 0;
        foreach ((string? topic, (Guid topicId, List<ShareFetchRequestPartition>? partitions)) in sentTopics)
        {
            sentCount += partitions.Count;
            foreach (ShareFetchRequestPartition partition in partitions)
            {
                if (session.TryGetValue(new TopicPartition(topic, partition.PartitionIndex), out Guid sessionTopicId)
                    && sessionTopicId == topicId)
                {
                    matched++;
                }
            }
        }

        // Every session partition is sent again, so only new partitions can change the session.
        if (matched == session.Count)
        {
            return matched != sentCount;
        }

        ClusterMetadata metadata = _metadataManager.Metadata;
        Dictionary<Guid, List<int>>? forgottenByTopic = null;
        foreach ((TopicPartition topicPartition, Guid topicId) in session)
        {
            // Sent partitions and partitions skipped while they back off stay in the session.
            if (_assignmentSnapshot.Contains(topicPartition))
            {
                TopicInfo? current = metadata.GetTopic(topicPartition.Topic);
                // Forgetting releases acquisitions. Keep a partition with pending dispositions
                // through a temporary metadata gap until its identity can be checked.
                if ((current is null || current.TopicId == Guid.Empty) && pendingAcks?.ContainsKey(topicPartition) == true
                    || (current?.TopicId == topicId && metadata.GetPartitionLeader(topicPartition.Topic, topicPartition.Partition)?.NodeId == brokerId))
                {
                    continue;
                }
            }

            // Metadata can change while the request waits for its connection, so a partition
            // grouped for this broker can be sent even though it no longer qualifies above.
            if (IsSentPartition(sentTopics, topicPartition, topicId))
            {
                continue;
            }

            (forgottenPartitions ??= []).Add(topicPartition);
            forgottenByTopic ??= [];
            if (!forgottenByTopic.TryGetValue(topicId, out List<int>? forgotten))
            {
                forgottenByTopic[topicId] = forgotten = [];
            }

            forgotten.Add(topicPartition.Partition);
        }

        if (forgottenByTopic is not null)
        {
            forgottenTopics = new List<ShareFetchForgottenTopic>(forgottenByTopic.Count);
            foreach ((Guid topicId, List<int>? forgotten) in forgottenByTopic)
            {
                forgottenTopics.Add(new ShareFetchForgottenTopic { TopicId = topicId, Partitions = forgotten });
            }
        }

        return true;
    }

    private static bool IsSentPartition(
        Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)> sentTopics,
        TopicPartition topicPartition,
        Guid topicId)
    {
        if (!sentTopics.TryGetValue(topicPartition.Topic, out (Guid TopicId, List<ShareFetchRequestPartition> Partitions) sent) || sent.TopicId != topicId)
        {
            return false;
        }

        foreach (ShareFetchRequestPartition partition in sent.Partitions)
        {
            if (partition.PartitionIndex == topicPartition.Partition)
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>>? SelectAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks,
        List<TopicPartition> partitions)
    {
        if (pendingAcks is null)
        {
            return null;
        }

        // The common single-broker case already owns exactly this snapshot. Reuse it
        // only after checking membership, including missing leaders and revoked partitions.
        int matched = 0;
        foreach (TopicPartition partition in partitions)
        {
            if (pendingAcks.ContainsKey(partition))
            {
                matched++;
            }
        }

        if (matched == pendingAcks.Count)
        {
            return pendingAcks;
        }

        if (matched == 0)
        {
            return null;
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? selected = null;
        foreach (TopicPartition partition in partitions)
        {
            if (!pendingAcks.TryGetValue(partition, out List<AcknowledgementBatchData>? batches))
            {
                continue;
            }

            selected ??= new(matched);
            selected[partition] = batches;
        }

        return selected;
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> GetUnsentAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pendingAcknowledgements,
        ShareFetchBrokerResult[] fetchResults,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? unsupportedRenewals)
    {
        var unsentAcknowledgements = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>();
        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in pendingAcknowledgements)
        {
            bool sent = unsupportedRenewals?.ContainsKey(topicPartition) == true;
            foreach (ShareFetchBrokerResult fetchResult in fetchResults)
            {
                if (fetchResult.SentAcknowledgements?.ContainsKey(topicPartition) != true)
                {
                    continue;
                }

                sent = true;
                break;
            }

            if (!sent)
            {
                unsentAcknowledgements[topicPartition] = batches;
            }
        }

        return unsentAcknowledgements;
    }

    // A stale renewal is omitted from the wire. It must not turn a normal fetch for
    // the replacement topic into a renewal-only request with a zero record budget.
    private static bool ContainsRequestedRenewal(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)> sentTopics)
    {
        foreach ((TopicPartition partition, List<AcknowledgementBatchData> batches) in acknowledgements)
        {
            if (sentTopics.TryGetValue(partition.Topic, out (Guid TopicId, List<ShareFetchRequestPartition> Partitions) requested)
                && !AcquisitionBatches.IsStale(batches, requested.TopicId) && ContainsRenewAcknowledgement(batches))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsRenewAcknowledgement(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements)
    {
        if (acknowledgements is null)
        {
            return false;
        }

        foreach (List<AcknowledgementBatchData> batches in acknowledgements.Values)
        {
            if (ContainsRenewAcknowledgement(batches))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsRenewAcknowledgement(List<AcknowledgementBatchData> batches)
    {
        foreach (AcknowledgementBatchData batch in batches)
        {
            if (batch.AcknowledgeTypes.AsSpan().Contains((byte)AcknowledgeType.Renew))
            {
                return true;
            }
        }

        return false;
    }

    // A broker before ShareFetch/ShareAcknowledge v2 cannot renew, and the request it rejects
    // would carry the broker's other acknowledgements too. Leave out the partitions whose
    // acknowledgements include Renew and return the rest, or null when none remain. The poll or
    // commit that awaits this request settles the excluded ones (SettleUnsupportedRenewals).
    private Dictionary<TopicPartition, List<AcknowledgementBatchData>>? ExcludeUnsupportedRenewals(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        int generation)
    {
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? remaining = null;
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? excluded = null;
        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            if (ContainsRenewAcknowledgement(batches))
            {
                (excluded ??= [])[topicPartition] = batches;
            }
            else
            {
                (remaining ??= [])[topicPartition] = batches;
            }
        }

        if (excluded is not null)
        {
            LazyInitializer.EnsureInitialized(ref _unsupportedRenewals)!.Enqueue((generation, excluded));
        }

        return remaining;
    }

    private Dictionary<TopicPartition, List<AcknowledgementBatchData>> ReplaceRenewalsWithRelease(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
    {
        var released = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>(acknowledgements.Count);
        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            if (!ContainsRenewAcknowledgement(batches))
            {
                released[topicPartition] = batches;
                continue;
            }

            LogRenewalUnsupported(topicPartition.Topic, topicPartition.Partition);
            var releasedBatches = new AcquisitionBatches(batches.Count) { AcquisitionTopic = (batches as AcquisitionBatches)?.AcquisitionTopic };
            foreach (AcknowledgementBatchData batch in batches)
            {
                if (!batch.AcknowledgeTypes.AsSpan().Contains((byte)AcknowledgeType.Renew))
                {
                    releasedBatches.Add(batch);
                    continue;
                }

                if (batch.AcknowledgeTypes.Length == 1)
                {
                    releasedBatches.Add(new AcknowledgementBatchData(batch.FirstOffset, batch.LastOffset, AcknowledgementBatchData.ReleaseTypes));
                    continue;
                }

                byte[] types = (byte[])batch.AcknowledgeTypes.Clone();
                for (int i = 0; i < types.Length; i++)
                {
                    if (types[i] == (byte)AcknowledgeType.Renew)
                    {
                        types[i] = (byte)AcknowledgeType.Release;
                    }
                }

                releasedBatches.Add(new AcknowledgementBatchData(batch.FirstOffset, batch.LastOffset, types));
            }

            released[topicPartition] = releasedBatches;
        }

        return released;
    }

    // Runs on the consumer's thread after the requests that excluded these acknowledgements.
    // Entries from an abandoned fetch are dropped: the abandon already requeued them.
    private Dictionary<TopicPartition, List<AcknowledgementBatchData>>? TakeUnsupportedRenewals()
    {
        if (_unsupportedRenewals is not { IsEmpty: false } unsupportedRenewals)
        {
            return null;
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? taken = null;
        while (unsupportedRenewals.TryDequeue(out (int Generation, Dictionary<TopicPartition, List<AcknowledgementBatchData>> Acknowledgements) entry))
        {
            if (entry.Generation != _unsupportedRenewalGeneration)
            {
                continue;
            }

            if (taken is null)
            {
                taken = entry.Acknowledgements;
                continue;
            }

            // Each request excludes its broker's partitions once, so the entries do not overlap.
            foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in entry.Acknowledgements)
            {
                taken[topicPartition] = batches;
            }
        }

        return taken;
    }

    // Renew can never succeed on that broker, so drop it rather than queue it for every later
    // request; the record's acquisition lock then expires as if it had not been renewed.
    // The partitions' other acknowledgements go out with the next request.
    private BrokerVersionException? SettleUnsupportedRenewals(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        ref Dictionary<TopicPartition, Exception>? acknowledgementErrors)
    {
        if (acknowledgements is null)
        {
            return null;
        }

        if (_batchAcknowledgements is { } batchAcknowledgements)
        {
            batchAcknowledgements.RequeueAcknowledgements(acknowledgements, dropRenewals: true);
        }
        else
        {
            ReleaseRenewals(acknowledgements);
            _ackTracker.RequeueAcks(acknowledgements, dropRenewals: true);
        }

        _settledUnsupportedRenewals = true;
        var error = new BrokerVersionException(
            ErrorCode.UnsupportedVersion,
            "Broker does not support ShareFetch/ShareAcknowledge v2 required for Renew acknowledgements.");
        AddAcknowledgementErrors(ref acknowledgementErrors, acknowledgements, error);
        foreach (TopicPartition topicPartition in acknowledgements.Keys)
        {
            LogRenewalUnsupported(topicPartition.Topic, topicPartition.Partition);
        }

        return error;
    }

    private void ReleaseRenewals(Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
    {
        if (_renewedRecords is null)
        {
            return;
        }

        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            var acquired = new AcquiredPartition(topicPartition, (batches as AcquisitionBatches)?.AcquisitionTopic);
            foreach (AcknowledgementBatchData batch in batches)
            {
                if (batch.IsGapOnly)
                {
                    continue;
                }

                for (int i = 0; i < batch.OffsetCount; i++)
                {
                    if (batch.GetAcknowledgeType(i) == (byte)AcknowledgeType.Renew)
                    {
                        ReleaseRenewedRecord(new RenewedRecordKey(acquired, batch.FirstOffset + i));
                    }
                }
            }
        }

        if (_renewedRecords.Count == 0)
        {
            _renewedRecords = null;
        }
    }

    // INVALID_RECORD_STATE rejects a partition's acknowledgements because the broker no longer
    // holds those acquisitions for this member, for example after an acquisition lock expired.
    // A leadership move or a deleted topic loses them too (IsAcquisitionLostError).
    // Resending them can never succeed and would fail every later acknowledgement for the
    // partition, so drop them and let the broker redeliver the records. The failure is still reported.
    // Batch consumption tracks pending outcomes in its own index and keeps requeueing them.
    private void RequeueRecoverableAcknowledgements<TException>(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Dictionary<TopicPartition, TException>? errors)
        where TException : Exception
    {
        if (acknowledgements is null || errors is null)
        {
            RequeueAcknowledgements(acknowledgements);
            return;
        }

        foreach (TopicPartition partition in acknowledgements.Keys)
        {
            if (!Lost(partition))
            {
                continue;
            }

            Dictionary<TopicPartition, List<AcknowledgementBatchData>>? recoverable = null;
            foreach ((TopicPartition tp, List<AcknowledgementBatchData> batches) in acknowledgements)
            {
                if (!Lost(tp))
                {
                    (recoverable ??= [])[tp] = batches;
                }
                else if (_batchAcknowledgements is { } batchTracker)
                {
                    batchTracker.DiscardStale(tp, batches);
                }
                else
                {
                    ReleaseStaleRenewals(tp, batches);
                }
            }

            RequeueAcknowledgements(recoverable);
            return;
        }

        RequeueAcknowledgements(acknowledgements);

        bool Lost(TopicPartition partition)
        {
            return errors.TryGetValue(partition, out TException? error)
                && (error is StaleShareTopicException
                    || (_batchAcknowledgements is null && error is KafkaException { ErrorCode: { } code } && IsAcquisitionLostError(code)));
        }
    }

    // A dropped acknowledgement never reaches ApplySuccessfulAcknowledgements, which would
    // otherwise activate or release the renewal state and its retained batch owner.
    private void ReleaseStaleRenewals(TopicPartition topicPartition, List<AcknowledgementBatchData> batches)
    {
        if (_renewedRecords is null)
        {
            return;
        }

        var acquired = new AcquiredPartition(topicPartition, (batches as AcquisitionBatches)?.AcquisitionTopic);
        foreach (AcknowledgementBatchData batch in batches)
        {
            // A gap range can cover a large compacted hole and holds no delivered record.
            if (batch.IsGapOnly)
            {
                continue;
            }

            for (int i = 0; i < batch.OffsetCount; i++)
            {
                if (batch.GetAcknowledgeType(i) != (byte)AcknowledgeType.Gap)
                {
                    ReleaseRenewedRecord(new RenewedRecordKey(acquired, batch.FirstOffset + i));
                }
            }
        }

        if (_renewedRecords.Count == 0)
        {
            _renewedRecords = null;
        }
    }

    private void RequeueAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements)
    {
        if (_batchAcknowledgements is { } batchAcknowledgements)
        {
            batchAcknowledgements.RequeueAcknowledgements(acknowledgements);
        }
        else if (acknowledgements is not null && acknowledgements.Count > 0)
        {
            _ackTracker.RequeueAcks(acknowledgements);
        }
    }

    private static AcknowledgementFailures? GetAcknowledgementFailures(
        ShareFetchResponse response,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)>? sentTopics,
        bool omittedAcks)
    {
        if (acknowledgements is null || acknowledgements.Count == 0 || sentTopics is null)
        {
            return null;
        }

        Dictionary<TopicPartition, KafkaException>? errors = null;
        if (omittedAcks)
        {
            foreach ((TopicPartition partition, List<AcknowledgementBatchData> batches) in acknowledgements)
            {
                if (!sentTopics.TryGetValue(partition.Topic, out (Guid TopicId, List<ShareFetchRequestPartition> Partitions) requested))
                {
                    (errors ??= [])[partition] = KafkaException.FromErrorCode(ErrorCode.LeaderNotAvailable,
                        $"Inline ShareFetch acknowledgement could not resolve the topic ID for {partition}.");
                }
                else if (AcquisitionBatches.IsStale(batches, requested.TopicId))
                {
                    (errors ??= [])[partition] = new StaleShareTopicException(partition);
                }
            }
        }

        foreach (ShareFetchResponseTopic topic in response.Responses)
        {
            foreach (ShareFetchResponsePartition partition in topic.Partitions)
            {
                if (partition.AcknowledgeErrorCode == ErrorCode.None)
                {
                    continue;
                }

                var error = KafkaException.FromErrorCode(
                    partition.AcknowledgeErrorCode,
                    $"Inline ShareFetch acknowledgement failed for partition " +
                    $"{partition.PartitionIndex}: {partition.AcknowledgeErrorMessage}" +
                    LeaderChangeAcknowledgementHint(partition.AcknowledgeErrorCode));
                string? topicName = FindSentTopicName(sentTopics, topic.TopicId);
                if (topicName is null)
                {
                    continue;
                }

                var topicPartition = new TopicPartition(topicName, partition.PartitionIndex);
                if (!acknowledgements.ContainsKey(topicPartition) || (omittedAcks && errors?.ContainsKey(topicPartition) == true))
                {
                    continue;
                }

                errors ??= [];
                errors[topicPartition] = error;
            }
        }

        return errors is null ? null : new AcknowledgementFailures(errors);
    }

    private static AcknowledgementFailures? GetAcknowledgementFailures(
        ShareAcknowledgeResponse response,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        Dictionary<string, (Guid TopicId, List<ShareAcknowledgePartition> Partitions)> sentTopics)
    {
        Dictionary<TopicPartition, KafkaException>? errors = null;
        foreach (ShareAcknowledgeResponseTopic topic in response.Responses)
        {
            foreach (ShareAcknowledgeResponsePartition partition in topic.Partitions)
            {
                if (partition.ErrorCode == ErrorCode.None)
                {
                    continue;
                }

                var error = KafkaException.FromErrorCode(
                    partition.ErrorCode,
                    $"ShareAcknowledge failed for partition {partition.PartitionIndex}: " +
                    partition.ErrorMessage + LeaderChangeAcknowledgementHint(partition.ErrorCode));
                string? topicName = FindSentTopicName(sentTopics, topic.TopicId);
                if (topicName is null)
                {
                    continue;
                }

                var topicPartition = new TopicPartition(topicName, partition.PartitionIndex);
                if (!acknowledgements.ContainsKey(topicPartition))
                {
                    continue;
                }

                errors ??= [];
                errors[topicPartition] = error;
            }
        }

        return errors is null ? null : new AcknowledgementFailures(errors);
    }

    // Resolve a response topic against the ID the request carried, not current metadata. Metadata can
    // already name a recreated topic with a new ID, or have dropped a deleted one, while the response
    // still reports the old ID. A topic the request did not carry, such as one the share session keeps
    // reporting, has no acknowledgement in this request. Runs only for error partitions.
    private static string? FindSentTopicName<TPartition>(
        Dictionary<string, (Guid TopicId, List<TPartition> Partitions)> sentTopics,
        Guid topicId)
    {
        foreach ((string? topicName, (Guid sentTopicId, _)) in sentTopics)
        {
            if (sentTopicId == topicId)
            {
                return topicName;
            }
        }

        return null;
    }

    private static void SplitAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        AcknowledgementFailures failures,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? successful,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? failed)
    {
        successful = null;
        failed = null;
        if (acknowledgements is null)
        {
            return;
        }

        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            if (failures.Errors.ContainsKey(topicPartition))
            {
                failed ??= [];
                failed[topicPartition] = batches;
            }
            else
            {
                successful ??= [];
                successful[topicPartition] = batches;
            }
        }
    }

    private static void SplitRetriableAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        AcknowledgementFailures failures,
        bool retryRetriableFailures,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? retriable,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? terminal)
    {
        retriable = null;
        terminal = null;
        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            // A moved or deleted partition's acquisitions are gone; resending to any broker fails.
            bool canRetry = retryRetriableFailures
                           && failures.Errors[topicPartition].ErrorCode is { } errorCode
                           && errorCode.IsRetriable()
                           && !IsAcquisitionLostError(errorCode);
            if (canRetry)
            {
                retriable ??= [];
                retriable[topicPartition] = batches;
            }
            else
            {
                terminal ??= [];
                terminal[topicPartition] = batches;
            }
        }
    }

    private static void MergeAcknowledgements(
        ref Dictionary<TopicPartition, List<AcknowledgementBatchData>>? target,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? source)
    {
        if (source is null)
        {
            return;
        }

        target ??= [];
        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in source)
        {
            target[topicPartition] = batches;
        }
    }

    // Poll and commit outcomes only feed the commit callback, so they are not collected without one.
    // A ShareAcknowledge result collects its errors unconditionally (CollectAcknowledgementErrors),
    // because RequeueRecoverableAcknowledgements uses them to drop acknowledgements that lost the acquisition.
    private void AddAcknowledgementErrors(
        ref Dictionary<TopicPartition, Exception>? target,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Exception exception)
    {
        if (_acknowledgementCommitCallback is not null)
        {
            CollectAcknowledgementErrors(ref target, acknowledgements, exception);
        }
    }

    private static void CollectAcknowledgementErrors(
        ref Dictionary<TopicPartition, Exception>? target,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Exception exception)
    {
        if (acknowledgements is null)
        {
            return;
        }

        target ??= [];
        foreach (TopicPartition topicPartition in acknowledgements.Keys)
        {
            target.TryAdd(topicPartition, exception);
        }
    }

    private void AddAcknowledgementErrors<TException>(
        ref Dictionary<TopicPartition, Exception>? target,
        Dictionary<TopicPartition, TException>? source)
        where TException : Exception
    {
        if (_acknowledgementCommitCallback is null || source is null)
        {
            return;
        }

        target ??= [];
        foreach ((TopicPartition topicPartition, TException? exception) in source)
        {
            target[topicPartition] = exception;
        }
    }

    private static void CollectAcknowledgementErrors<TException>(
        ref Dictionary<TopicPartition, Exception>? target,
        Dictionary<TopicPartition, TException> source,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>.KeyCollection topicPartitions)
        where TException : Exception
    {
        target ??= [];
        foreach (TopicPartition topicPartition in topicPartitions)
        {
            if (source.TryGetValue(topicPartition, out TException? exception))
            {
                target[topicPartition] = exception;
            }
        }
    }

    private void InvokeAcknowledgementCommitCallback(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Exception exception)
    {
        Dictionary<TopicPartition, Exception>? errors = null;
        AddAcknowledgementErrors(ref errors, acknowledgements, exception);
        InvokeAcknowledgementCommitCallback(acknowledgements, errors);
    }

    private void InvokeAcknowledgementCommitCallback(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        Dictionary<TopicPartition, Exception>? errors)
    {
        ShareAcknowledgementCommitCallback? callback = _acknowledgementCommitCallback;
        if (callback is null || acknowledgements is null || (acknowledgements.Count == 0 && acknowledgements is not MixedAcquisitionAcknowledgements { Outcomes.Count: > 0 }))
        {
            return;
        }

        try
        {
            AcknowledgementCommitCallbackInvoker.Invoke(callback, acknowledgements, errors);
        }
        catch (Exception ex)
        {
            LogAcknowledgementCommitCallbackFailed(ex);
        }
    }

    private void TrackRenewalDisposition(
        ShareConsumeResult<TKey, TValue> record,
        AcknowledgeType type)
    {
        if (type != AcknowledgeType.Renew)
        {
            // Hosted handlers finish renewed work in place. A terminal disposition must
            // stop local replay immediately; the ack tracker still retains broker submission.
            if (_hostedProcessing)
            {
                RemoveRenewedRecord(record.AcquiredPartition, record.Offset);
            }

            return;
        }

        var key = new RenewedRecordKey(record.AcquiredPartition, record.Offset);
        if (_renewedRecords is not null && _renewedRecords.TryGetValue(key, out RenewedRecordState? state))
        {
            state.Record = record;
            state.Active = false;
        }
        else
        {
            var renewed = new RenewedRecordState(record);
            (_renewedRecords ??= [])[key] = renewed;
        }

        Interlocked.Increment(ref _renewalRequestCount);
        LogRenewalRequested(record.Topic, record.Partition, record.Offset);
    }

    private void ApplySuccessfulAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        long receivedTimestamp = 0)
    {
        if (_batchAcknowledgements is { } batchAcknowledgements)
        {
            batchAcknowledgements.ApplySuccessfulAcknowledgements(acknowledgements);
            return;
        }

        if (_renewedRecords is null || acknowledgements is null)
        {
            return;
        }

        foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            var acquired = new AcquiredPartition(topicPartition, (batches as AcquisitionBatches)?.AcquisitionTopic);
            foreach (AcknowledgementBatchData batch in batches)
            {
                // Gap offsets never had a delivered record, so they hold no renewal state.
                // Skipping the range keeps a large compacted hole from costing one lookup per offset.
                if (batch.IsGapOnly)
                {
                    continue;
                }

                for (int i = 0; i < batch.OffsetCount; i++)
                {
                    var key = new RenewedRecordKey(acquired, batch.FirstOffset + i);
                    var type = (AcknowledgeType)batch.GetAcknowledgeType(i);
                    if (type == AcknowledgeType.Renew)
                    {
                        if (_renewedRecords.TryGetValue(key, out RenewedRecordState? state))
                        {
                            if (receivedTimestamp != 0)
                            {
                                state.ReceiptTimestamp = receivedTimestamp;
                            }

                            state.Active = true;
                        }
                    }
                    else
                    {
                        ReleaseRenewedRecord(key);
                    }
                }
            }
        }

        if (_renewedRecords.Count == 0)
        {
            _renewedRecords = null;
        }
    }

    private void RecordRenewalReceipt(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements, long receivedTimestamp)
    {
        if (!_hostedProcessing || _renewedRecords is null || acknowledgements is null)
        {
            return;
        }

        // Broker tasks only read the dictionary and update their own records. Activation and
        // dictionary mutation remain after Task.WhenAll. Retried partitions keep distinct times.
        foreach ((TopicPartition partition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            var acquired = new AcquiredPartition(partition, (batches as AcquisitionBatches)?.AcquisitionTopic);
            foreach (AcknowledgementBatchData batch in batches)
            {
                // A compact batch carries one type for all its offsets. Only a Renew run can stamp
                // a renewed record; skipping the others also avoids walking a compacted gap, which
                // can be wider than int.MaxValue offsets.
                if (batch.AcknowledgeTypes.Length == 1 && batch.AcknowledgeTypes[0] != (byte)AcknowledgeType.Renew)
                {
                    continue;
                }

                int offsetCount = batch.OffsetCount;
                for (int index = 0; index < offsetCount; index++)
                {
                    if (batch.GetAcknowledgeType(index) == (byte)AcknowledgeType.Renew
                        && _renewedRecords.TryGetValue(new RenewedRecordKey(acquired, batch.FirstOffset + index), out RenewedRecordState? state))
                    {
                        state.ReceiptTimestamp = -receivedTimestamp;
                    }
                }
            }
        }
    }

    private List<ShareConsumeResult<TKey, TValue>> GetActiveRenewedRecords(
        TopicPartitionSet assignment,
        int maxRecords)
    {
        if (_renewedRecords is null || maxRecords <= 0)
        {
            return [];
        }

        var records = new List<ShareConsumeResult<TKey, TValue>>(
            Math.Min(_renewedRecords.Count, maxRecords));
        foreach ((RenewedRecordKey key, RenewedRecordState? state) in _renewedRecords)
        {
            if (!state.Active
                || !assignment.Contains(key.Acquisition.Partition))
            {
                continue;
            }

            // A terminal CommitAsync inside the replay handler can remove the
            // renewal state. Keep this delivery's payload alive until the next poll.
            ShareConsumeResult<TKey, TValue> record = state.Record;
            if (record.RefreshRetainedBatchOwner() is { } owner)
            {
                if (!owner.RenewalPinned)
                {
                    owner.Retain();
                    try
                    {
                        _polledBatchOwners.Add(owner);
                        owner.RenewalPinned = true;
                    }
                    catch
                    {
                        owner.Release();
                        throw;
                    }
                }
            }

            records.Add(record);
            if (records.Count == maxRecords)
            {
                break;
            }
        }

        return records;
    }

    private void RemoveRenewedRecord(AcquiredPartition acquired, long offset)
    {
        if (_renewedRecords is null)
        {
            return;
        }

        ReleaseRenewedRecord(new RenewedRecordKey(acquired, offset));
        if (_renewedRecords.Count == 0)
        {
            _renewedRecords = null;
        }
    }

    private void RemoveRenewedRecordsOutsideAssignment(TopicPartitionSet assignment)
    {
        if (_renewedRecords is null)
        {
            return;
        }

        // Topic recreation preserves the name-based assignment but ends the old
        // renewal. Check metadata once per run of records from the same acquisition.
        ClusterMetadataSnapshot snapshot = _metadataManager.Metadata.CaptureSnapshot();
        TopicInfo? previous = null;
        bool stale = false;
        List<RenewedRecordKey>? removed = null;
        foreach (RenewedRecordKey key in _renewedRecords.Keys)
        {
            TopicInfo? acquired = key.Acquisition.Topic;
            if (!ReferenceEquals(acquired, previous))
            {
                previous = acquired;
                stale = acquired is not null && snapshot.Topics.TryGetValue(acquired.Name, out TopicInfo? current)
                    && current.TopicId != Guid.Empty && current.TopicId != acquired.TopicId;
            }

            if (!stale && assignment.Contains(key.Acquisition.Partition))
            {
                continue;
            }

            removed ??= [];
            removed.Add(key);
        }

        if (removed is null)
        {
            return;
        }

        foreach (RenewedRecordKey key in removed)
        {
            ReleaseRenewedRecord(key);
        }

        if (_renewedRecords.Count == 0)
        {
            _renewedRecords = null;
        }
    }

    private void ReleaseRenewedRecord(RenewedRecordKey key)
    {
        if (_renewedRecords!.Remove(key, out RenewedRecordState? state))
        {
            state.Release();
        }
    }

    private void ClearRenewedRecords()
    {
        if (_renewedRecords is null)
        {
            return;
        }

        foreach (RenewedRecordState state in _renewedRecords.Values)
        {
            state.Release();
        }

        _renewedRecords = null;
    }

    private ShareRecordBatchOwner.Pool GetRecordBatchOwnerPool(TopicPartition partition, TopicInfo topic)
    {
        _recordBatchOwnerPools ??= new();
        if (!_recordBatchOwnerPools.TryGetValue(partition, out ShareRecordBatchOwner.Pool? pool) || pool.AcquisitionTopic?.TopicId != topic.TopicId)
        {
            pool = new ShareRecordBatchOwner.Pool(partition, topic);
            _recordBatchOwnerPools[partition] = pool;
        }

        return pool;
    }

    private ShareRecordBatchOwner RetainParsedBatch(ShareRecordBatchOwner.Pool pool, RecordBatch batch)
    {
        ShareRecordBatchOwner owner = pool.Rent(batch);
        _polledBatchOwners.Add(owner);
        return owner;
    }

    internal RecordBatchScope BeginRecordBatchScope()
    {
        // Keep the last delivery valid between iterator disposal and the next poll,
        // so callers can acknowledge Renew after consuming a single record.
        ReleasePolledBatchOwners();
        _recordBatchScopeId++;
        _recordBatchScopes++;
        return new RecordBatchScope(this);
    }

    private void ReleaseUndisclosedBatchOwners(int firstOwner)
    {
        for (int index = _polledBatchOwners.Count - 1; index >= firstOwner; index--)
        {
            ShareRecordBatchOwner owner = _polledBatchOwners[index];
            _polledBatchOwners.RemoveAt(index);
            owner.RenewalPinned = false;
            owner.Release();
        }
    }

    private void ReleasePolledBatchOwners()
    {
        foreach (ShareRecordBatchOwner owner in _polledBatchOwners)
        {
            owner.RenewalPinned = false;
            owner.ReleasePoll();
        }

        _polledBatchOwners.Clear();
    }

    internal readonly struct RecordBatchScope(KafkaShareConsumer<TKey, TValue> consumer) : IDisposable
    {
        public void Dispose()
        {
            consumer._recordBatchScopes--;
            if (consumer._recordBatchScopes == 0)
            {
                consumer.DisposeDeferredFetches();
                if (Volatile.Read(ref consumer._disposed) != 0)
                {
                    consumer.ReleasePolledBatchOwners();
                    consumer._recordBuffers?.Dispose();
                }
            }
        }
    }

    private void SelectCurrentAcquisitions(MixedAcquisitionAcknowledgements mixed, ClusterMetadataSnapshot snapshot,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> routes)
    {
        mixed.SelectCurrent(snapshot, routes, Discard);

        void Discard(TopicPartition partition, AcquisitionBatches batches)
        {
            var error = new StaleShareTopicException(partition);
            mixed.FirstError ??= error;
            if (_acknowledgementCommitCallback is not null)
            {
                mixed.Outcomes.Add(ShareAcknowledgementCommitResult.FromBatches(partition, batches, error));
            }

            if (_batchAcknowledgements is { } batchTracker)
            {
                batchTracker.DiscardStale(partition, batches);
            }
            else
            {
                ReleaseStaleRenewals(partition, batches);
            }
        }
    }

    private void RequeueUnresolvedAcquisitions(MixedAcquisitionAcknowledgements mixed,
        Dictionary<TopicPartition, Exception>? errors)
    {
        foreach ((TopicPartition partition, AcquisitionBatches batches) in mixed.Additional)
        {
            RequeueAcknowledgements(new Dictionary<TopicPartition, List<AcknowledgementBatchData>> { [partition] = batches });
            if (errors is not null && errors.TryGetValue(partition, out Exception? error))
            {
                mixed.Outcomes.Add(ShareAcknowledgementCommitResult.FromBatches(partition, batches, error));
            }
        }

        mixed.Additional.Clear();
    }

    private sealed class StaleShareTopicException(TopicPartition partition)
        : KafkaException(Protocol.ErrorCode.InvalidRecordState, $"The acquired topic ID for {partition} no longer matches the requested topic.");

    private static AcknowledgeBrokerResult CreateStaleAcquisitionResult(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> stale)
    {
        var errors = new Dictionary<TopicPartition, Exception>(stale.Count);
        StaleShareTopicException? first = null;
        foreach (TopicPartition partition in stale.Keys)
        {
            var error = new StaleShareTopicException(partition);
            first ??= error;
            errors.Add(partition, error);
        }

        return new AcknowledgeBrokerResult(null, stale, first, errors);
    }

    /// <summary>
    /// Groups acknowledgement data by leader broker.
    /// </summary>
    private static Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>> GroupAcksByLeader(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acks,
        ClusterMetadataSnapshot snapshot,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? unresolvedAcknowledgements,
        out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? stale)
    {
        var result = new Dictionary<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>>();
        unresolvedAcknowledgements = null;
        stale = null;

        string? topicName = null;
        TopicInfo? current = null;
        foreach ((TopicPartition tp, List<AcknowledgementBatchData>? batches) in acks)
        {
            if (batches is AcquisitionBatches { AcquisitionTopic: { } acquired })
            {
                if (!string.Equals(topicName, tp.Topic, StringComparison.Ordinal))
                {
                    topicName = tp.Topic;
                    snapshot.Topics.TryGetValue(topicName, out current);
                }

                if (!ReferenceEquals(current, acquired))
                {
                    if (current is null || current.TopicId == Guid.Empty)
                    {
                        (unresolvedAcknowledgements ??= [])[tp] = batches;
                        continue;
                    }

                    if (current.TopicId != acquired.TopicId)
                    {
                        (stale ??= [])[tp] = batches;
                        continue;
                    }
                }
            }

            BrokerNode? leaderNode = ClusterMetadata.GetPartitionLeader(snapshot, tp.Topic, tp.Partition);
            if (leaderNode is null)
            {
                unresolvedAcknowledgements ??= [];
                unresolvedAcknowledgements[tp] = batches;
                continue;
            }

            if (!result.TryGetValue(leaderNode.NodeId, out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? ackMap))
            {
                ackMap = [];
                result[leaderNode.NodeId] = ackMap;
            }

            ackMap[tp] = batches;
        }

        return result;
    }

    /// <summary>
    /// Builds ShareAcknowledge request topics from grouped acknowledgement data.
    /// </summary>
    private static List<ShareAcknowledgeTopic> BuildShareAcknowledgeTopics(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acks,
        IReadOnlyDictionary<string, TopicInfo> topicsByName,
        out Dictionary<string, (Guid TopicId, List<ShareAcknowledgePartition> Partitions)> topicMap)
    {
        topicMap = new Dictionary<string, (Guid TopicId, List<ShareAcknowledgePartition> Partitions)>();

        foreach ((TopicPartition tp, List<AcknowledgementBatchData>? batches) in acks)
        {
            if (!topicMap.TryGetValue(tp.Topic, out (Guid TopicId, List<ShareAcknowledgePartition> Partitions) entry))
            {
                entry = (topicsByName[tp.Topic].TopicId, []);
                topicMap[tp.Topic] = entry;
            }

            var ackBatches = new List<ShareAcknowledgeBatch>(batches.Count);
            foreach (AcknowledgementBatchData bd in batches)
            {
                ackBatches.Add(new ShareAcknowledgeBatch
                {
                    FirstOffset = bd.FirstOffset,
                    LastOffset = bd.LastOffset,
                    AcknowledgeTypes = bd.PublicAcknowledgeTypes
                });
            }

            entry.Partitions.Add(new ShareAcknowledgePartition
            {
                PartitionIndex = tp.Partition,
                AcknowledgementBatches = ackBatches
            });
        }

        var topics = new List<ShareAcknowledgeTopic>(topicMap.Count);
        foreach ((_, (Guid topicId, List<ShareAcknowledgePartition>? ackPartitions)) in topicMap)
        {
            topics.Add(new ShareAcknowledgeTopic
            {
                TopicId = topicId,
                Partitions = ackPartitions
            });
        }

        return topics;
    }

    /// <summary>
    /// The acquired range a parser call is inside. One range usually covers many consecutive records,
    /// so a record inside it costs one compare, and only an offset outside it searches the range list.
    /// The default value covers no offset.
    /// </summary>
    private struct ActiveAcquiredRange
    {
        private long _firstOffset;
        private ulong _offsetCount;
        private int _deliveryCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetDeliveryCount(
            IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
            long offset,
            ref int acquiredRecordIndex)
        {
            return unchecked((ulong)(offset - _firstOffset)) < _offsetCount
                ? _deliveryCount
                : Find(acquiredRecords, offset, ref acquiredRecordIndex);
        }

        // Searches the ranges from the cursor, which only moves forward because offsets increase,
        // and keeps the range it finds. Returns -1 for an offset in no range.
        private int Find(IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, long offset, ref int acquiredRecordIndex)
        {
            while (acquiredRecordIndex < acquiredRecords.Count)
            {
                ShareFetchAcquiredRecords range = acquiredRecords[acquiredRecordIndex];
                if (offset >= range.FirstOffset && offset <= range.LastOffset)
                {
                    _firstOffset = range.FirstOffset;
                    _offsetCount = unchecked((ulong)(range.LastOffset - range.FirstOffset) + 1);
                    _deliveryCount = range.DeliveryCount;
                    return range.DeliveryCount;
                }

                if (offset < range.FirstOffset)
                {
                    return -1;
                }

                acquiredRecordIndex++;
            }

            return -1;
        }
    }

    // Every record of the current batch is walked. A truncated tail keeps its complete prefix,
    // but offsets beyond the cut are never acknowledged as gaps.
    private void CompleteParsedBatch(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        ref DeserializerPreparationParserState parserState)
    {
        RecordBatch batch = parserState.CurrentBatch!;
        if (batch.HasTruncatedRecordTail)
        {
            if (parserState.RecordIndex == 0)
            {
                AdvanceGapCursor(topicInfo, partition, batch.BaseOffset, ref parserState);
            }

            parserState.NextGapOffset = long.MaxValue;
        }

        parserState.DisposeCurrentBatch();
    }

    // Control batches (transaction markers) are never delivered. Their acquired offsets
    // become gaps when the parser walks past them.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsControlBatch(RecordBatch batch)
    {
        return (batch.Attributes & RecordBatchAttributes.IsControlBatch) != 0;
    }

    /// <summary>
    /// Steps past a batch the consumer cannot decode: one over the decompression limit, so it is decompressed
    /// once, or one whose compression codec is not registered. Its acquired offsets are released, so the broker
    /// delivers them again and archives them at the delivery count limit. The poll delivers the records parsed
    /// before it, then throws <see cref="_skippedBatchFailure"/>; the batches after it stay acquired and are
    /// parsed by the next poll. Error path only.
    /// </summary>
    private void SkipUnreadableBatch(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        ref DeserializerPreparationParserState parserState,
        int batchBytes,
        long baseOffset,
        long nextOffset,
        Exception error)
    {
        parserState.NextBatchByteOffset += batchBytes;
        var topicPartition = new TopicPartition(topicInfo.Name, partition.PartitionIndex);
        long first = baseOffset;
        long last = nextOffset - 1;
        if (parserState.NextGapOffset < first)
        {
            TrackAcquiredGaps(topicPartition, topicInfo, partition.AcquiredRecords, ref parserState.GapRangeIndex,
                parserState.NextGapOffset, first - 1);
        }

        parserState.NextGapOffset = Math.Max(parserState.NextGapOffset, last + 1);
        foreach (ShareFetchAcquiredRecords range in partition.AcquiredRecords)
        {
            long releaseFirst = Math.Max(range.FirstOffset, first);
            long releaseLast = Math.Min(range.LastOffset, last);
            if (releaseFirst <= releaseLast)
            {
                _ackTracker.ReleaseUndeliveredRecords(topicPartition, releaseFirst, releaseLast, topicInfo);
            }
        }

        _skippedBatchFailure = ConsumeException.ForRecordBatchReadFailure(
            topicInfo.Name, partition.PartitionIndex, error, canSeek: false);
        _skippedBatchLastOffset = last;
        _skippedBatchPartition = topicPartition;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AdvanceGapCursor(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        long offset,
        ref DeserializerPreparationParserState parserState)
    {
        long next = parserState.NextGapOffset;
        if (offset < next)
        {
            return;
        }

        if (offset != next)
        {
            TrackAcquiredGaps(new TopicPartition(topicInfo.Name, partition.PartitionIndex), topicInfo,
                partition.AcquiredRecords, ref parserState.GapRangeIndex, next, offset - 1);
        }

        parserState.NextGapOffset = offset + 1;
    }

    // Once every batch is walked, the remaining acquired offsets have no data record.
    private void TrackTrailingGaps(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        ref DeserializerPreparationParserState parserState)
    {
        if (parserState.CurrentBatch is not null
            || parserState.NextBatchByteOffset < partition.RecordBytes.Length
            || partition.AcquiredRecords.Count == 0)
        {
            return;
        }

        long lastAcquired = partition.AcquiredRecords[partition.AcquiredRecords.Count - 1].LastOffset;
        if (parserState.NextGapOffset > lastAcquired)
        {
            return;
        }

        TrackAcquiredGaps(new TopicPartition(topicInfo.Name, partition.PartitionIndex), topicInfo,
            partition.AcquiredRecords, ref parserState.GapRangeIndex, parserState.NextGapOffset, lastAcquired);
        parserState.NextGapOffset = lastAcquired + 1;
    }

    // The broker cut the last batch at the response byte limit. That batch holds data
    // records, so only the acquired offsets below it are gaps.
    private void TrackTruncatedTailGaps(
        TopicInfo topicInfo,
        ShareFetchResponsePartition partition,
        ref DeserializerPreparationParserState parserState)
    {
        if (partition.AcquiredRecords.Count != 0)
        {
            long lastGap = LastTrailingGapOffset(partition.RecordBytes, parserState.NextBatchByteOffset,
                partition.AcquiredRecords[partition.AcquiredRecords.Count - 1].LastOffset);
            if (parserState.NextGapOffset <= lastGap)
            {
                TrackAcquiredGaps(new TopicPartition(topicInfo.Name, partition.PartitionIndex), topicInfo,
                    partition.AcquiredRecords, ref parserState.GapRangeIndex, parserState.NextGapOffset, lastGap);
            }
        }
        // Nothing past the cut is a gap; TrackTrailingGaps must not cover it.
        parserState.NextGapOffset = long.MaxValue;
    }

    /// <summary>
    /// Returns the last offset that trailing gap tracking may cover once a partition's
    /// complete batches are walked. When the broker cut the last batch at the response
    /// byte limit, that batch's base offset (its first field) bounds the gaps; when fewer
    /// than eight bytes of it survive, no trailing offset is a gap.
    /// </summary>
    private static long LastTrailingGapOffset(ReadOnlyMemory<byte> recordBytes, int byteOffset, long lastAcquired)
    {
        if (byteOffset >= recordBytes.Length)
        {
            return lastAcquired;
        }

        return recordBytes.Length - byteOffset >= sizeof(long)
            ? Math.Min(lastAcquired, BinaryPrimitives.ReadInt64BigEndian(recordBytes.Span[byteOffset..]) - 1)
            : long.MinValue;
    }

    /// <summary>
    /// Acknowledges acquired offsets in [<paramref name="firstOffset"/>, <paramref name="lastOffset"/>]
    /// as gaps. The broker acquires whole log slices, including control batches and compacted
    /// offsets, and leaves them acquired until the client acknowledges them (KIP-932).
    /// </summary>
    /// <remarks>
    /// Callers walk offsets upwards, so <paramref name="rangeIndex"/> only moves forward and
    /// every acquired range is visited a bounded number of times per partition.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TrackAcquiredGaps(
        TopicPartition partition,
        TopicInfo? acquisitionTopic,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        ref int rangeIndex,
        long firstOffset,
        long lastOffset)
    {
        while (rangeIndex < acquiredRecords.Count && acquiredRecords[rangeIndex].LastOffset < firstOffset)
        {
            rangeIndex++;
        }

        for (int index = rangeIndex; index < acquiredRecords.Count; index++)
        {
            ShareFetchAcquiredRecords range = acquiredRecords[index];
            if (range.FirstOffset > lastOffset)
            {
                break;
            }

            long first = Math.Max(range.FirstOffset, firstOffset);
            long last = Math.Min(range.LastOffset, lastOffset);
            if (first > last)
            {
                continue;
            }

            if (_batchAcknowledgements is { } batchAcknowledgements)
            {
                batchAcknowledgements.AddGap(partition, first, last, acquisitionTopic);
            }
            else
            {
                _ackTracker.TrackGapRecords(partition, first, last, acquisitionTopic);
            }
        }
    }

    private readonly record struct RenewedRecordKey(AcquiredPartition Acquisition, long Offset);

    private sealed class RenewedRecordState
    {
        private ShareConsumeResult<TKey, TValue> _record;

        internal RenewedRecordState(ShareConsumeResult<TKey, TValue> record)
        {
            record.BatchOwner?.Retain();
            _record = record;
        }

        internal ShareConsumeResult<TKey, TValue> Record
        {
            get
            {
                return _record;
            }
            set
            {
                if (ReferenceEquals(_record, value))
                {
                    return;
                }

                ShareRecordBatchOwner? previousOwner = _record.RetainedBatchOwner;
                ShareRecordBatchOwner? nextOwner = value.BatchOwner;
                if (!ReferenceEquals(previousOwner, nextOwner))
                {
                    nextOwner?.Retain();
                    previousOwner?.Release();
                }

                _record = value;
            }
        }

        internal void Release()
        {
            _record.RetainedBatchOwner?.Release();
        }
        // Preserve the receipt timestamp used by hosted handlers without adding
        // another field for pending/active state.
        internal long ReceiptTimestamp
        {
            get; set;
        }
        internal bool Active
        {
            get
            {
                return ReceiptTimestamp > 0;
            }
            set
            {
                ReceiptTimestamp = value ? Math.Max(1, Math.Abs(ReceiptTimestamp)) : 0;
            }
        }
    }

    private sealed class AcknowledgementFailures(
        Dictionary<TopicPartition, KafkaException> errors)
    {
        internal Dictionary<TopicPartition, KafkaException> Errors
        {
            get;
        } = errors;
        internal KafkaException FirstError => Errors.Values.First();

        internal KafkaException GetFirstError(IEnumerable<TopicPartition> topicPartitions)
        {
            foreach (TopicPartition topicPartition in topicPartitions)
            {
                if (Errors.TryGetValue(topicPartition, out Errors.KafkaException? error))
                {
                    return error;
                }
            }

            return FirstError;
        }
    }

    private readonly record struct AcknowledgeBrokerResult(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? SuccessfulAcknowledgements,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? FailedAcknowledgements,
        Exception? Error,
        Dictionary<TopicPartition, Exception>? Errors,
        // False when Error comes only from partition-level acknowledgement errors in a response.
        bool RequestFailed = false)
    {
        // Pending acknowledgements without a response or failure were never submitted.
        // Reuse the existing representation without enlarging every broker result.
        internal bool WasNotSent => FailedAcknowledgements is not null
            && SuccessfulAcknowledgements is null && Error is null && Errors is null;

        internal static AcknowledgeBrokerResult NotSent(
            Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
        {
            return new(null, acknowledgements, null, null);
        }
    }

    private readonly struct ShareFetchResponseScope(List<Task<ShareFetchBrokerResult>> tasks) : IDisposable
    {
        public void Dispose()
        {
            // Task.WhenAll has observed every task before the poll can leave this scope.
            foreach (Task<ShareFetchBrokerResult> task in tasks)
            {
                if (task.Status == TaskStatus.RanToCompletion)
                {
                    task.GetAwaiter().GetResult().Response?.Dispose();
                }
            }
        }
    }

    // Buffered responses and a fetch detached by cancellation outlive the poll that started them.
    private readonly struct PollFetchResponseScope(
        KafkaShareConsumer<TKey, TValue> consumer, List<Task<ShareFetchBrokerResult>> tasks) : IDisposable
    {
        public void Dispose()
        {
            if (!ReferenceEquals(consumer._pendingFetches, tasks) && !consumer.IsDetached(tasks))
            {
                new ShareFetchResponseScope(tasks).Dispose();
            }
        }
    }

    // Copied into every Task<T> box and result array per broker per poll, so keep it at 48 bytes:
    // Error and AcknowledgementError are never two different exceptions, so they share one
    // reference and two flags that fit in the padding after Version.
    private readonly struct ShareFetchBrokerResult
    {
        private readonly Exception? _failure;
        private readonly bool _failsRequest;
        private readonly bool _failsAcknowledgements;

        public ShareFetchBrokerResult(
            int brokerId,
            short version,
            ShareFetchResponse? response,
            Dictionary<TopicPartition, List<AcknowledgementBatchData>>? sentAcknowledgements,
            Exception? error,
            Exception? acknowledgementError)
        {
            System.Diagnostics.Debug.Assert(
                error is null || acknowledgementError is null || ReferenceEquals(error, acknowledgementError));
            BrokerId = brokerId;
            Version = version;
            Response = response;
            SentAcknowledgements = sentAcknowledgements;
            _failure = error ?? acknowledgementError;
            _failsRequest = error is not null;
            _failsAcknowledgements = acknowledgementError is not null;
        }

        public int BrokerId
        {
            get;
        }

        public short Version
        {
            get;
        }

        public ShareFetchResponse? Response
        {
            get;
        }

        public Dictionary<TopicPartition, List<AcknowledgementBatchData>>? SentAcknowledgements
        {
            get;
        }

        public Exception? Error => _failsRequest ? _failure : null;

        public Exception? AcknowledgementError => _failsAcknowledgements ? _failure : null;

        // Fits in the padding following Version. Only rejected dispositions need a second
        // walk of the immutable request map to report their errors to the caller.
        internal bool OmittedAcks
        {
            get; init;
        }

        // Capture before awaiting other brokers or preparing deserializers. Every record in
        // this response shares the same local receipt time, including records buffered for yield.
        public long ReceivedTimestamp
        {
            get; init;
        }

        // The request's topic name to ID map, so acknowledgement errors resolve against the sent IDs.
        public Dictionary<string, (Guid TopicId, List<ShareFetchRequestPartition> Partitions)>? SentTopics
        {
            get; init;
        }

        public ShareFetchBrokerResult WithoutRequestError()
        {
            return new(BrokerId, Version, Response, SentAcknowledgements, null, AcknowledgementError)
            {
                ReceivedTimestamp = ReceivedTimestamp,
                SentTopics = SentTopics,
                OmittedAcks = OmittedAcks
            };
        }

        public void Deconstruct(
            out int brokerId,
            out short version,
            out ShareFetchResponse? response,
            out Dictionary<TopicPartition, List<AcknowledgementBatchData>>? sentAcknowledgements,
            out Exception? error,
            out Exception? acknowledgementError)
        {
            brokerId = BrokerId;
            version = Version;
            response = Response;
            sentAcknowledgements = SentAcknowledgements;
            error = Error;
            acknowledgementError = AcknowledgementError;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfNotInitialized()
    {
        if (!_initialized)
        {
            ThrowNotInitialized();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotInitialized()
    {
        throw new InvalidOperationException(
            "Call InitializeAsync() or use BuildAsync() before consuming messages.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaShareConsumer<TKey, TValue>));
        }
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Warning, Message = "ShareFetch failed for broker {BrokerId}")]
    private partial void LogFetchFailed(int brokerId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ShareFetch top-level error: {ErrorCode} - {ErrorMessage}")]
    private partial void LogFetchTopLevelError(ErrorCode errorCode, string? errorMessage);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "ShareFetch session on broker {BrokerId} ended ({ErrorCode} - {ErrorMessage}); opening a new session")]
    private partial void LogFetchSessionReset(int brokerId, ErrorCode errorCode, string? errorMessage);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "ShareFetch session on broker {BrokerId} ended again ({ErrorCode} - {ErrorMessage}) before any request succeeded: {Resets} session resets in a row; opening a new session")]
    private partial void LogFetchSessionResetRepeated(int brokerId, ErrorCode errorCode, string? errorMessage, int resets);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Metadata refresh for final share acknowledgements failed")]
    private partial void LogReleaseMetadataRefreshFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve {Topic}-{Partition} for its final share acknowledgement")]
    private partial void LogUnresolvedReleasePartition(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ShareAcknowledge request failed for broker {BrokerId}")]
    private partial void LogAcknowledgeRequestFailed(int brokerId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Inline ShareFetch acknowledgement failed for broker {BrokerId}")]
    private partial void LogInlineAcknowledgeFailed(int brokerId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Share acknowledgement commit callback threw an exception")]
    private partial void LogAcknowledgementCommitCallbackFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Requested acquisition lock renewal for {Topic}-{Partition} at offset {Offset}")]
    private partial void LogRenewalRequested(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped Renew acknowledgements for {Topic}-{Partition}: the partition leader does not support ShareFetch/ShareAcknowledge v2")]
    private partial void LogRenewalUnsupported(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing share consumer")]
    private partial void LogClosingShareConsumer();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to flush acknowledgements during close")]
    private partial void LogFlushAcksFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to close share sessions")]
    private partial void LogCloseSessionsFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to leave the share group after unsubscribe")]
    private partial void LogUnsubscribeLeaveFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Graceful close timed out after 30s during dispose — broker may be unreachable")]
    private partial void LogDisposeCloseTimedOut();

    #endregion
}
