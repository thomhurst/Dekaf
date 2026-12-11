using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Dekaf.Diagnostics;
using Dekaf.Internal;
using Dekaf.Protocol;
using Dekaf.Retry;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Networking;

/// <summary>
/// Connection pool for managing connections to Kafka brokers.
/// Supports multiple connections per broker for parallel request handling.
/// </summary>
public sealed partial class ConnectionPool :
    IConnectionPool,
    IConnectionPoolDnsRouting,
    IConnectionPoolDiagnostics,
    IConnectionGroupIdentitySource,
    IConnectionRetirementPool,
    IConnectionPoolStatusSource,
    IBrokerThrottleProvider,
    IConnectionCapabilityObserverPool,
    IMetadataClusterIdentityPool
{
    private const int MaxConnectionReapDiagnosticEvents = 256;
    private static readonly TimeSpan s_defaultIdleReapDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly Func<double> s_sharedRandomDouble = static () => Random.Shared.NextDouble();
    private readonly string? _clientId;
    private readonly ConnectionOptions _connectionOptions;

    // The client id every connection in this pool sends; clients sharing the pool report it.
    internal string? ClientId => _clientId;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger _logger;
    private readonly int _connectionsPerBroker;
    private readonly ResponseBufferPool _responseBufferPool;
    private readonly bool _responseMemoryAdmissionsEnabled;
    private readonly ClientTelemetryMetricCollector? _telemetryMetricCollector;
    private long _connectionCreationTotal;
    private readonly TimeSpan _idleReapDrainTimeout;
    private readonly OAuthBearerTokenProvider? _sharedOAuthBearerTokenProvider;
    private readonly bool _idleReaperEnabled;
    private readonly Lock _idleReaperLock = new();
    private CancellationTokenSource? _idleReaperCts;
    private Task? _idleReaperTask;
    private readonly object _connectionReapDiagnosticsLock = new();
    private readonly ConnectionReapDiagnostic?[] _connectionReapEvents =
        new ConnectionReapDiagnostic?[MaxConnectionReapDiagnosticEvents];
    private int _connectionReapEventCount;
    private int _nextConnectionReapEventIndex;

    /// <summary>
    /// Process-shared memory pool for all clients with this size configuration. Bounds total
    /// retained memory to one set of array buckets, preventing per-client cold starts and
    /// multi-GB WorkingSet growth in multi-broker scenarios. See <see cref="PipeMemoryPool"/>.
    /// Bucket capacity is either provided by broker-aware producer sizing or falls back to
    /// scaling by <c>_connectionsPerBroker</c> for direct ConnectionPool use.
    /// </summary>
    private PipeMemoryPool? _sharedPipeMemoryPool;
    private int _currentPipeMemoryBucketCapacity;
    private readonly Lock _pipeMemoryRatchetLock = new();

    /// <summary>
    /// Optional factory for creating connections, used by tests to inject fakes.
    /// When null, the default KafkaConnection constructor is used.
    /// Parameters: brokerId, host, port, index, cancellationToken.
    /// </summary>
    private readonly Func<int, string, int, int, CancellationToken, ValueTask<IKafkaConnection>>? _connectionFactory;
    private readonly Func<double> _randomDouble;
    private Action<KafkaConnectionCapabilities>? _capabilityObserver;
    private readonly MetadataClusterIdentity _metadataClusterIdentity = new();
    private readonly Action? _brokerEndpointUpdated;
    private readonly Action<TimeSpan>? _connectionSetupTimeoutObserver;
    private readonly Func<TimeSpan, CancellationToken, ValueTask>? _reconnectBackoffDelay;
    private readonly Func<long>? _timestampProvider;
    private readonly Func<long> _statusTimestampProvider;
    private ClientStateNotifier? _clientStateNotifier;

    private readonly ConcurrentDictionary<int, BrokerInfo> _brokers = new();
    private int[]? _brokerStatusSnapshot;
    private readonly ConcurrentDictionary<int, BrokerConnectionRuntimeState> _brokerConnectionRuntimeStates = new();
    private readonly ConcurrentDictionary<EndpointKey, BrokerConnectionRuntimeState> _endpointConnectionRuntimeStates = new();
    private long _connectionFailureSequence;
    private readonly ConcurrentDictionary<EndpointKey, IKafkaConnection> _connectionsByEndpoint = new();
    private readonly ConcurrentDictionary<int, IKafkaConnection> _connectionsById = new();
    // Per-endpoint semaphores to deduplicate concurrent single-connection creation
    private readonly ConcurrentDictionary<EndpointKey, SemaphoreSlim> _connectionCreationLocks = new();
    // Reconnect backoff and setup-timeout progression share the same logical identity.
    private readonly ConcurrentDictionary<ConnectionSetupKey, ReconnectBackoffState> _reconnectBackoffs = new();
    private readonly ConcurrentDictionary<int, BrokerThrottleState> _brokerThrottleStates = new();
    private readonly ConcurrentDictionary<EndpointKey, BrokerThrottleState> _bootstrapThrottleStates = new();
    // Logical broker + host:port identity is deliberate: DNS IP rotation keeps failure
    // progression, while brokers and changed advertised endpoints remain isolated.
    private readonly ConcurrentDictionary<ConnectionSetupKey, ConnectionSetupTimeoutState> _connectionSetupTimeouts = new();

    // Multi-connection support: connection groups and round-robin index
    private readonly ConcurrentDictionary<int, IKafkaConnection[]> _connectionGroupsById = new();
    private readonly ConcurrentDictionary<(int BrokerId, int Index), SemaphoreSlim> _connectionReplacementLocks = new();
    private readonly ConcurrentDictionary<Task, byte> _retiredConnectionDisposalTasks = new();
    private readonly Lock _connectionGroupRetentionLock = new();
    private readonly Dictionary<(int BrokerId, int Index), int> _connectionGroupRetainers = [];

    // Per-broker semaphores to deduplicate concurrent group creation
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _groupCreationLocks = new();

    // Thread-local round-robin counter to eliminate atomic contention on hot path
    // Each thread maintains its own counter, avoiding Interlocked contention
    // Inspired by librdkafka's per-thread state to minimize cross-thread synchronization
    [ThreadStatic]
    private static int s_threadNextConnectionIndex;

    private readonly SemaphoreSlim _disposeLock = new(1, 1);
    private readonly SemaphoreSlim _scaleLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public ConnectionPool(
        string? clientId = null,
        ConnectionOptions? connectionOptions = null,
        ILoggerFactory? loggerFactory = null,
        int connectionsPerBroker = 1)
        : this(clientId, connectionOptions, loggerFactory, connectionsPerBroker, ResponseBufferPool.Default)
    {
    }

    internal ConnectionPool(
        string? clientId,
        ConnectionOptions? connectionOptions,
        ILoggerFactory? loggerFactory,
        int connectionsPerBroker,
        ResponseBufferPool responseBufferPool,
        int? pipeMemoryBucketCapacity = null,
        ClientTelemetryMetricCollector? telemetryMetricCollector = null,
        TimeSpan? idleReapDrainTimeout = null,
        Func<double>? randomDouble = null,
        bool responseMemoryAdmissionsEnabled = false,
        bool startIdleConnectionReaper = true)
    {
        _clientId = clientId;
        _connectionOptions = ConfigureSharedOAuthBearerProvider(
            connectionOptions ?? new ConnectionOptions(),
            out _sharedOAuthBearerTokenProvider);
        ValidateReconnectBackoff(_connectionOptions);
        ValidateConnectionSetupTimeouts(_connectionOptions);
        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<ConnectionPool>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ConnectionPool>.Instance;
        _connectionsPerBroker = Math.Max(1, connectionsPerBroker);
        _responseBufferPool = responseBufferPool;
        _responseMemoryAdmissionsEnabled = responseMemoryAdmissionsEnabled;
        _telemetryMetricCollector = telemetryMetricCollector;
        _idleReapDrainTimeout = idleReapDrainTimeout ?? s_defaultIdleReapDrainTimeout;
        _randomDouble = randomDouble ?? s_sharedRandomDouble;
        _statusTimestampProvider = static () => Dekaf.MonotonicClock.GetMilliseconds();
        int bucketCapacity = pipeMemoryBucketCapacity ?? ScaledBucketCapacity(_connectionsPerBroker);
        _sharedPipeMemoryPool = PipeMemoryPool.Create(maxArraysPerBucket: bucketCapacity);
        _currentPipeMemoryBucketCapacity = bucketCapacity;
        // Tests that drive reap passes explicitly must not race the background timer.
        _idleReaperEnabled = startIdleConnectionReaper && _connectionOptions.ConnectionsMaxIdleMs >= 0;
    }

    /// <summary>
    /// Test-only constructor that accepts a connection factory delegate,
    /// allowing tests to inject fake connections without real TCP I/O.
    /// </summary>
    internal ConnectionPool(
        string? clientId,
        ConnectionOptions? connectionOptions,
        int connectionsPerBroker,
        Func<int, string, int, int, CancellationToken, ValueTask<IKafkaConnection>> connectionFactory,
        TimeSpan? idleReapDrainTimeout = null,
        Func<double>? randomDouble = null,
        Action? brokerEndpointUpdated = null,
        Action<TimeSpan>? connectionSetupTimeoutObserver = null,
        Func<TimeSpan, CancellationToken, ValueTask>? reconnectBackoffDelay = null,
        Func<long>? timestampProvider = null,
        Func<long>? statusTimestampProvider = null)
    {
        _clientId = clientId;
        _connectionOptions = ConfigureSharedOAuthBearerProvider(
            connectionOptions ?? new ConnectionOptions(),
            out _sharedOAuthBearerTokenProvider);
        ValidateReconnectBackoff(_connectionOptions);
        ValidateConnectionSetupTimeouts(_connectionOptions);
        _loggerFactory = null;
        _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<ConnectionPool>.Instance;
        _connectionsPerBroker = Math.Max(1, connectionsPerBroker);
        _responseBufferPool = ResponseBufferPool.Default;
        _connectionFactory = connectionFactory;
        _idleReapDrainTimeout = idleReapDrainTimeout ?? s_defaultIdleReapDrainTimeout;
        _randomDouble = randomDouble ?? s_sharedRandomDouble;
        _brokerEndpointUpdated = brokerEndpointUpdated;
        _connectionSetupTimeoutObserver = connectionSetupTimeoutObserver;
        _reconnectBackoffDelay = reconnectBackoffDelay;
        _timestampProvider = timestampProvider;
        _statusTimestampProvider = statusTimestampProvider ??
            (static () => Dekaf.MonotonicClock.GetMilliseconds());
        // No shared pool needed: factory-created connections manage their own pools.
        _idleReaperEnabled = _connectionOptions.ConnectionsMaxIdleMs >= 0;
    }

    /// <summary>
    /// Fallback bucket capacity when broker-aware sizing is not provided.
    /// Scales by <paramref name="connectionsPerBroker"/> only — callers that know the broker
    /// count should use <see cref="Internal.PoolSizing.ForSharedPools"/> instead and pass the
    /// result via the <c>pipeMemoryBucketCapacity</c> constructor parameter.
    /// </summary>
    private static int ScaledBucketCapacity(int connectionsPerBroker)
    {
        return Math.Min(connectionsPerBroker * 32, 256);
    }

    internal ConnectionOptions EffectiveConnectionOptions => _connectionOptions;

    bool IConnectionPoolDnsRouting.ResolveDnsThroughProxy => _connectionOptions.Proxy is not null;

    internal long GetConnectionCreationTotal()
    {
        return Volatile.Read(ref _connectionCreationTotal);
    }

    internal bool HasSharedOAuthBearerTokenProvider => _sharedOAuthBearerTokenProvider is not null;

    int IBrokerThrottleProvider.GetRemainingBrokerThrottleMilliseconds(int brokerId)
    {
        return _brokerThrottleStates.TryGetValue(brokerId, out BrokerThrottleState? state)
            ? state.GetRemainingMilliseconds()
            : 0;
    }

    private BrokerThrottleState GetBrokerThrottleState(int brokerId, EndpointKey endpoint)
    {
        BrokerThrottleState endpointState = _bootstrapThrottleStates.GetOrAdd(
            endpoint,
            static (_, collector) => new BrokerThrottleState(collector),
            _telemetryMetricCollector);
        if (brokerId < 0)
        {
            return endpointState;
        }

        BrokerThrottleState brokerState = _brokerThrottleStates.GetOrAdd(brokerId, endpointState);
        if (!ReferenceEquals(brokerState, endpointState))
        {
            brokerState.MergeFrom(endpointState);
            _bootstrapThrottleStates[endpoint] = brokerState;
        }

        return brokerState;
    }

    internal BrokerThrottleState GetBrokerThrottleStateForTest(int brokerId, string host, int port)
    {
        return GetBrokerThrottleState(brokerId, new EndpointKey(host, port));
    }

    void IConnectionCapabilityObserverPool.SetConnectionCapabilityObserver(
        Action<KafkaConnectionCapabilities> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        Volatile.Write(ref _capabilityObserver, observer);
    }

    void IMetadataClusterIdentityPool.ConfigureMetadataClusterCheck(bool enabled)
    {
        _metadataClusterIdentity.Configure(enabled);
    }

    void IMetadataClusterIdentityPool.UpdateMetadataClusterId(string? clusterId)
    {
        _metadataClusterIdentity.UpdateClusterId(clusterId);
    }

    void IMetadataClusterIdentityPool.RequestMetadataRebootstrap()
    {
        _metadataClusterIdentity.RequestRebootstrap();
    }

    bool IMetadataClusterIdentityPool.TryConsumeMetadataRebootstrapRequest()
    {
        return _metadataClusterIdentity.TryConsumeRebootstrapRequest();
    }

    bool IMetadataClusterIdentityPool.TryGetClusterApiVersionsMaxVersion(out short maxVersion)
    {
        return _metadataClusterIdentity.TryGetClusterApiVersionsMaxVersion(out maxVersion);
    }

    void IMetadataClusterIdentityPool.SeedClusterApiVersionsMaxVersion(short maxVersion)
    {
        _metadataClusterIdentity.SeedClusterApiVersionsMaxVersion(maxVersion);
    }

    void IMetadataClusterIdentityPool.RetireRebootstrapConnection(string host, int port, IKafkaConnection connection)
    {
        // Exact removal: a sibling that already replaced the slot keeps its connection.
        var endpoint = new EndpointKey(host, port);
        if (!TryRemoveExact(_connectionsByEndpoint, endpoint, connection))
        {
            return;
        }

        // A broker that advertises the bootstrap hostname shares this connection; broker-ID
        // callers must not keep leasing it while it drains.
        int brokerId = connection.BrokerId;
        if (brokerId >= 0)
        {
            TryRemoveExact(_connectionsById, brokerId, connection);
        }

        PreserveRemovedConnectionState(connection, brokerId, endpoint);
        RetireConnection(connection);
    }

    private static ConnectionOptions ConfigureSharedOAuthBearerProvider(
        ConnectionOptions options,
        out OAuthBearerTokenProvider? sharedProvider)
    {
        if (options.OAuthBearerConfig is null ||
            options.OAuthBearerTokenProvider is not null ||
            options.OAuthBearerToken is not null)
        {
            sharedProvider = null;
            return options;
        }

        sharedProvider = new OAuthBearerTokenProvider(options.OAuthBearerConfig);

        return new ConnectionOptions
        {
            UseTls = options.UseTls,
            TlsConfig = options.TlsConfig,
            RemoteCertificateValidationCallback = options.RemoteCertificateValidationCallback,
            SaslMechanism = options.SaslMechanism,
            SaslUsername = options.SaslUsername,
            SaslPassword = options.SaslPassword,
            SaslCredentialProvider = options.SaslCredentialProvider,
            SaslScramTokenAuth = options.SaslScramTokenAuth,
            SaslScramMaxIterations = options.SaslScramMaxIterations,
            GssapiConfig = options.GssapiConfig,
            OAuthBearerTokenProvider = sharedProvider.GetTokenAsync,
            OAuthBearerToken = options.OAuthBearerToken,
            AwsMskIamConfig = options.AwsMskIamConfig,
            SaslReauthenticationConfig = options.SaslReauthenticationConfig,
            SendBufferSize = options.SendBufferSize,
            ReceiveBufferSize = options.ReceiveBufferSize,
            EnableTcpKeepAlive = options.EnableTcpKeepAlive,
            TcpKeepAliveTime = options.TcpKeepAliveTime,
            TcpKeepAliveInterval = options.TcpKeepAliveInterval,
            TcpKeepAliveRetryCount = options.TcpKeepAliveRetryCount,
            ConnectionTimeout = options.ConnectionTimeout,
            ConnectionTimeoutMax = options.ConnectionTimeoutMax,
            RequestTimeout = options.RequestTimeout,
            ReconnectBackoff = options.ReconnectBackoff,
            ReconnectBackoffMax = options.ReconnectBackoffMax,
            ConnectionsMaxIdleMs = options.ConnectionsMaxIdleMs,
            MaxInFlightRequestsPerConnection = options.MaxInFlightRequestsPerConnection,
            ClientDnsLookup = options.ClientDnsLookup,
            Proxy = options.Proxy,
            DnsResolver = options.DnsResolver
        };
    }

    private static void ValidateReconnectBackoff(ConnectionOptions options)
    {
        int reconnectBackoffMs = ReconnectBackoffValidation.ToMilliseconds(
            options.ReconnectBackoff,
            nameof(options),
            "Reconnect backoff cannot be negative");
        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ToMilliseconds(
            options.ReconnectBackoffMax,
            nameof(options),
            "Maximum reconnect backoff cannot be negative");

        ReconnectBackoffValidation.ValidateMilliseconds(reconnectBackoffMs, reconnectBackoffMaxMs);
    }

    private static void ValidateConnectionSetupTimeouts(ConnectionOptions options)
    {
        ConnectionOptionValidation.ValidatePositiveTimeout(
            options.ConnectionTimeout,
            nameof(options),
            "Connection setup timeout must be positive");
        ConnectionOptionValidation.ValidatePositiveTimeout(
            options.ConnectionTimeoutMax,
            nameof(options),
            "Maximum connection setup timeout must be positive");

        if (options.ConnectionTimeoutMax < options.ConnectionTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Maximum connection setup timeout must be greater than or equal to the initial timeout");
        }
    }

    /// <summary>
    /// Increases the shared PipeMemoryPool bucket capacity if <paramref name="bucketCapacity"/>
    /// exceeds the current value. New connections will use the larger pool; existing connections
    /// continue using the previous pool until they are recycled.
    /// <para/>
    /// Pools remain process-wide so active pipes and later client sessions can reuse returned
    /// segments without disposal races or cold-start allocations.
    /// </summary>
    internal void RatchetPipeMemoryBucketCapacity(int bucketCapacity)
    {
        if (bucketCapacity <= Volatile.Read(ref _currentPipeMemoryBucketCapacity))
        {
            return;
        }

        lock (_pipeMemoryRatchetLock)
        {
            if (bucketCapacity <= _currentPipeMemoryBucketCapacity)
            {
                return;
            }

            Volatile.Write(
                ref _sharedPipeMemoryPool,
                PipeMemoryPool.Create(maxArraysPerBucket: bucketCapacity));
            Volatile.Write(ref _currentPipeMemoryBucketCapacity, bucketCapacity);
        }
    }

    public void RegisterBroker(int brokerId, string host, int port)
    {
        var brokerInfo = new BrokerInfo(brokerId, host, port);
        bool endpointChanged = false;
        while (true)
        {
            if (!_brokers.TryGetValue(brokerId, out BrokerInfo previous))
            {
                if (_brokers.TryAdd(brokerId, brokerInfo))
                {
                    break;
                }

                continue;
            }

            if (BrokerEndpointsEqual(previous, brokerInfo))
            {
                break;
            }

            if (!_brokers.TryUpdate(brokerId, brokerInfo, previous))
            {
                continue;
            }

            endpointChanged = true;
            var previousKey = new ConnectionSetupKey(brokerId, previous.Host, previous.Port);
            _connectionSetupTimeouts.TryRemove(previousKey, out _);
            RemoveReconnectBackoff(previousKey);
            _brokerEndpointUpdated?.Invoke();
            RetireBrokerConnections(brokerId, previous);
            break;
        }

        BrokerConnectionRuntimeState runtimeState = GetBrokerConnectionRuntimeState(brokerId);
        if (endpointChanged)
        {
            runtimeState.RecordStateChange();
        }

        GetBrokerThrottleState(brokerId, new EndpointKey(host, port));
        LogRegisteredBroker(brokerId, host, port);
    }

    public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken cancellationToken = default)
    {
        // A cached, connected connection to an unthrottled broker completes synchronously.
        // Everything else (throttle wait, creation, disposal) takes the asynchronous path.
        if (Volatile.Read(ref _disposed) == 0 && !IsBrokerThrottled(brokerId))
        {
            if (_connectionsPerBroker > 1)
            {
                if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? connections))
                {
                    return SelectGroupConnection(brokerId, connections, cancellationToken);
                }
            }
            else if (_connectionsById.TryGetValue(brokerId, out IKafkaConnection? existing) && existing.IsConnected)
            {
                LogConnectionAcquired(brokerId);
                return new ValueTask<IKafkaConnection>(MarkConnectionAcquired(existing));
            }
        }

        return GetConnectionSlowAsync(brokerId, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsBrokerThrottled(int brokerId)
    {
        return _brokerThrottleStates.TryGetValue(brokerId, out BrokerThrottleState? throttleState)
            && throttleState.GetRemainingMilliseconds() != 0;
    }

    private async ValueTask<IKafkaConnection> GetConnectionSlowAsync(int brokerId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        if (_brokerThrottleStates.TryGetValue(brokerId, out BrokerThrottleState? throttleState))
        {
            await throttleState.WaitAsync(cancellationToken, _disposeCts.Token)
                .ConfigureAwait(false);
        }

        // Multi-connection path: use connection groups with round-robin selection
        if (_connectionsPerBroker > 1)
        {
            return await GetConnectionFromGroupAsync(brokerId, cancellationToken).ConfigureAwait(false);
        }

        // Single-connection path (original behavior)
        // Try to get existing connection
        if (_connectionsById.TryGetValue(brokerId, out IKafkaConnection? existing) && existing.IsConnected)
        {
            LogConnectionAcquired(brokerId);
            return MarkConnectionAcquired(existing);
        }

        // Get broker info
        if (!_brokers.TryGetValue(brokerId, out BrokerInfo brokerInfo))
        {
            throw new UnknownBrokerException(brokerId);
        }

        IKafkaConnection connection = await GetOrCreateConnectionAsync(brokerId, brokerInfo.Host, brokerInfo.Port, cancellationToken)
            .ConfigureAwait(false);
        return MarkConnectionAcquired(connection);
    }

    private ValueTask<IKafkaConnection> SelectGroupConnection(
        int brokerId,
        IKafkaConnection[] connections,
        CancellationToken cancellationToken)
    {
        // Round-robin selection using thread-local counter (no atomic contention)
        uint index = (uint)(++s_threadNextConnectionIndex) % (uint)connections.Length;
        IKafkaConnection connection = connections[index];

        if (connection is not null && connection.IsConnected)
        {
            return new ValueTask<IKafkaConnection>(MarkConnectionAcquired(connection));
        }

        // Replace the selected slot itself, so round-robin never skips a broken connection.
        return ReplaceGroupConnectionAsync(brokerId, (int)index, cancellationToken);
    }

    private async ValueTask<IKafkaConnection> ReplaceGroupConnectionAsync(
        int brokerId,
        int index,
        CancellationToken cancellationToken)
    {
        if (!_brokers.TryGetValue(brokerId, out BrokerInfo brokerInfo))
        {
            throw new UnknownBrokerException(brokerId);
        }

        LogConnectionReplacement(brokerId, index);
        IKafkaConnection replacement = await ReplaceConnectionInGroupAsync(brokerId, brokerInfo, index, cancellationToken)
            .ConfigureAwait(false);
        return MarkConnectionAcquired(replacement);
    }

    private async ValueTask<IKafkaConnection> GetConnectionFromGroupAsync(
        int brokerId,
        CancellationToken cancellationToken)
    {
        // Try to get existing connection group
        if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? connections))
        {
            return await SelectGroupConnection(brokerId, connections, cancellationToken).ConfigureAwait(false);
        }

        // Get broker info
        if (!_brokers.TryGetValue(brokerId, out BrokerInfo brokerInfo))
        {
            throw new UnknownBrokerException(brokerId);
        }

        // Need to create new connection group
        IKafkaConnection created = await CreateConnectionGroupAsync(
                brokerId,
                brokerInfo,
                _connectionsPerBroker,
                cancellationToken)
            .ConfigureAwait(false);
        return MarkConnectionAcquired(created);
    }

    bool IConnectionGroupIdentitySource.IsConnectionAtIndex(
        int brokerId,
        int index,
        IKafkaConnection connection)
    {
        return _connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? group)
        && (uint)index < (uint)group.Length
        && ReferenceEquals(Volatile.Read(ref group[index]), connection);
    }

    void IConnectionRetirementPool.RetireConnection(int brokerId, IKafkaConnection connection)
    {
        // Exact removal throughout: a sibling that already replaced the connection keeps its own.
        bool removed = TryRemoveExact(_connectionsById, brokerId, connection);
        removed |= TryRemoveExact(
            _connectionsByEndpoint,
            new EndpointKey(connection.Host, connection.Port),
            connection);

        // An emptied slot is rebuilt by the next acquisition for that index.
        if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? group)
            && TryClearGroupSlots(group, connection))
        {
            removed = true;

            // A scale-up or shrink that copied the group before the slot was cleared publishes
            // the connection again. Both copy and publish under _scaleLock, so clearing once
            // more under it removes the connection from whichever group ends up published.
            TrackConnectionDisposal(ClearPublishedGroupSlotsAsync(brokerId, connection));
        }

        if (!removed)
        {
            return;
        }

        PreserveSuccessfulRequest(connection, brokerId);
        RecordBrokerConnectionStateChange(brokerId);
        RetireConnection(connection);
    }

    private static bool TryClearGroupSlots(IKafkaConnection[] group, IKafkaConnection connection)
    {
        bool cleared = false;
        for (int i = 0; i < group.Length; i++)
        {
            cleared |= Interlocked.CompareExchange(ref group[i], null!, connection) == connection;
        }

        return cleared;
    }

    private async Task ClearPublishedGroupSlotsAsync(int brokerId, IKafkaConnection connection)
    {
        try
        {
            await _scaleLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The pool is closing and disposes every routed connection itself.
            return;
        }

        try
        {
            if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? group))
            {
                TryClearGroupSlots(group, connection);
            }
        }
        finally
        {
            _scaleLock.Release();
        }
    }

    public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken cancellationToken = default)
    {
        // A cached, connected slot of an unthrottled broker completes synchronously. The
        // unsigned bounds check also rejects negative indexes, which the slow path reports.
        if (Volatile.Read(ref _disposed) == 0 && !IsBrokerThrottled(brokerId))
        {
            if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? connections))
            {
                if ((uint)index < (uint)connections.Length)
                {
                    IKafkaConnection connection = connections[index];
                    if (connection is not null && connection.IsConnected)
                    {
                        return new ValueTask<IKafkaConnection>(MarkConnectionAcquired(connection));
                    }

                    return ReplaceGroupConnectionAsync(brokerId, index, cancellationToken);
                }
            }
            else if (_connectionsPerBroker <= 1
                && index == 0
                && _connectionsById.TryGetValue(brokerId, out IKafkaConnection? existing)
                && existing.IsConnected)
            {
                LogConnectionAcquired(brokerId);
                return new ValueTask<IKafkaConnection>(MarkConnectionAcquired(existing));
            }
        }

        return GetConnectionByIndexSlowAsync(brokerId, index, cancellationToken);
    }

    private async ValueTask<IKafkaConnection> GetConnectionByIndexSlowAsync(int brokerId, int index, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        if (_brokerThrottleStates.TryGetValue(brokerId, out BrokerThrottleState? throttleState))
        {
            await throttleState.WaitAsync(cancellationToken, _disposeCts.Token)
                .ConfigureAwait(false);
        }

        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfEqual(index, int.MaxValue);

        if (!_brokers.TryGetValue(brokerId, out BrokerInfo brokerInfo))
        {
            throw new UnknownBrokerException(brokerId);
        }

        // Adaptive scaling can grow a connection group beyond the configured
        // ConnectionsPerBroker (ScaleConnectionGroupAsync creates the group on demand),
        // so an existing group is authoritative for index routing regardless of the
        // configured count. Without this, a producer configured with 1 connection that
        // adaptively scaled up would have every index silently resolve to the same
        // single connection — serializing all sends on one socket.
        if (!_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? connections))
        {
            if (_connectionsPerBroker <= 1 && index == 0)
            {
                // Graceful degradation: single-connection configuration with no scaled
                // group yet — fall back to the single-connection path.
                return await GetConnectionAsync(brokerId, cancellationToken).ConfigureAwait(false);
            }

            // Indexed routing creates only the slots it can currently use. Additional
            // partition-affined slots are added lazily when their index is first requested.
            await CreateConnectionGroupAsync(
                    brokerId,
                    brokerInfo,
                    index + 1,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!_connectionGroupsById.TryGetValue(brokerId, out connections))
            {
                throw new InvalidOperationException($"Connection group for broker {brokerId} was not created");
            }
        }

        if (connections.Length <= index)
        {
            await ScaleConnectionGroupAsync(brokerId, index + 1, cancellationToken).ConfigureAwait(false);
            if (!_connectionGroupsById.TryGetValue(brokerId, out connections))
            {
                throw new InvalidOperationException($"Connection group for broker {brokerId} was not scaled");
            }
        }

        IKafkaConnection connection = connections[index];

        if (connection is not null && connection.IsConnected)
        {
            return MarkConnectionAcquired(connection);
        }

        IKafkaConnection replacement = await ReplaceConnectionInGroupAsync(brokerId, brokerInfo, index, cancellationToken).ConfigureAwait(false);
        return MarkConnectionAcquired(replacement);
    }

    private async ValueTask<IKafkaConnection> CreateConnectionGroupAsync(
        int brokerId,
        BrokerInfo brokerInfo,
        int initialCount,
        CancellationToken cancellationToken)
    {
        // Use a per-broker semaphore to ensure only one caller creates the group.
        // Without this, concurrent callers can create duplicate groups and leak connections.
        SemaphoreSlim groupLock = _groupCreationLocks.GetOrAdd(brokerId, static _ => new SemaphoreSlim(1, 1));

        await groupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring lock: another caller may have already created the group.
            // No need to validate individual connections — GetConnectionFromGroupAsync handles
            // per-slot reconnection via ReplaceConnectionInGroupAsync.
            if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? existingGroup))
            {
                return existingGroup[0];
            }

            return await CreateConnectionGroupCoreAsync(brokerId, brokerInfo, initialCount, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            groupLock.Release();
        }
    }

    private async ValueTask<IKafkaConnection> CreateConnectionGroupCoreAsync(
        int brokerId,
        BrokerInfo brokerInfo,
        int initialCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCount);

        var connections = new IKafkaConnection[initialCount];
        var tasks = new Task<IKafkaConnection>[initialCount];
        var setupKey = new ConnectionSetupKey(brokerId, brokerInfo.Host, brokerInfo.Port);
        // KIP-601 progression is per broker setup round, not per physical connection.
        // Every sibling uses one jittered snapshot; the outer catch advances it once.
        TimeSpan setupTimeout = GetConnectionSetupTimeout(setupKey);
        using CancellationTokenSource setupRoundCts = CreateSetupTokenSource(cancellationToken);
        CancellationToken setupRoundToken = setupRoundCts.Token;

        bool success = false;
        try
        {
            for (int i = 0; i < initialCount; i++)
            {
                int index = i;
                tasks[i] = CreateConnectionForGroupAsync(
                    brokerId,
                    brokerInfo.Host,
                    brokerInfo.Port,
                    index,
                    setupRoundToken,
                    cancellationToken,
                    setupTimeout,
                    recordFailure: false).AsTask();
            }

            await WaitForConnectionGroupSetupAsync(
                    tasks,
                    _connectionOptions.ConnectionTimeoutMax,
                    setupRoundCts,
                    brokerId,
                    brokerInfo.Host,
                    brokerInfo.Port,
                    cancellationToken)
                .ConfigureAwait(false);

            for (int i = 0; i < initialCount; i++)
            {
                connections[i] = await tasks[i].ConfigureAwait(false);
                ThrowIfGroupConnectionDisconnected(connections[i], brokerId);
            }

            // Publish conditionally so a stale setup can never replace a sibling's group for the
            // current endpoint. From here the pool owns the connections: a broker that moved
            // meanwhile retires them instead of the finally block.
            if (!_connectionGroupsById.TryAdd(brokerId, connections))
            {
                throw CreateGroupPublishLostException(brokerId, brokerInfo.Host, brokerInfo.Port);
            }

            success = true;
            await ThrowIfDisposedAfterGroupPublishAsync(brokerId, connections, previousGroup: null, tasks).ConfigureAwait(false);
            ThrowIfBrokerMovedAfterPublish(brokerId, brokerInfo.Host, brokerInfo.Port);

            ResetReconnectBackoff(setupKey, brokerId, brokerInfo.Host, brokerInfo.Port);
            ResetConnectionSetupTimeout(setupKey);

            LogCreatedConnectionGroup(initialCount, brokerId);
            return connections[0];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && ex is not (BrokerEndpointChangedException or ObjectDisposedException))
        {
            RecordConnectionAttemptFailure(
                setupKey, brokerId, brokerInfo.Host, brokerInfo.Port, ex.Message);
            throw;
        }
        finally
        {
            // On any failure, dispose successfully-created connections to avoid leaking TCP handles.
            if (!success)
            {
                await DisposeCompletedTaskConnectionsAsync(tasks).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Disposes connections from any successfully completed tasks in the array.
    /// Used for cleanup during partial failure of parallel connection creation.
    /// </summary>
    private static async ValueTask DisposeCompletedTaskConnectionsAsync(Task<IKafkaConnection>[] tasks)
    {
        foreach (Task<IKafkaConnection> task in tasks)
        {
            if (task is not null && task.Status == TaskStatus.RanToCompletion)
            {
                try
                {
                    await task.Result.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>
    /// Runs right after a group publish. <see cref="DisposeAsync"/> sets <c>_disposed</c> before
    /// <see cref="CloseAllAsync"/> walks the published groups, so a publish that still reads zero
    /// here is closed by that walk, and one that reads the flag may have landed after it: the
    /// connections this setup created are disposed, and the group it replaced is put back (or,
    /// for a new group, the group is removed). Restoring rather than removing keeps the slots a
    /// scale-up copied from <paramref name="previousGroup"/> reachable for a walk that has not run
    /// yet; a walk that already ran saw one of the two arrays, and both hold those slots.
    /// </summary>
    private async ValueTask ThrowIfDisposedAfterGroupPublishAsync(
        int brokerId,
        IKafkaConnection[] publishedGroup,
        IKafkaConnection[]? previousGroup,
        Task<IKafkaConnection>[] createdSetups)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            return;
        }

        if (previousGroup is null)
        {
            TryRemoveExact(_connectionGroupsById, brokerId, publishedGroup);
        }
        else
        {
            _connectionGroupsById.TryUpdate(brokerId, previousGroup, publishedGroup);
        }

        await DisposeCompletedTaskConnectionsAsync(createdSetups).ConfigureAwait(false);
        throw new ObjectDisposedException(nameof(ConnectionPool));
    }

    private async ValueTask WaitForConnectionGroupSetupAsync(
        Task<IKafkaConnection>[] tasks,
        TimeSpan operationTimeout,
        CancellationTokenSource setupRoundCts,
        int brokerId,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        Task<IKafkaConnection[]> setups = Task.WhenAll(tasks);
        try
        {
            // The round token carries pool disposal as well as the caller's cancellation, so
            // disposal ends the wait instead of leaving the caller parked until the timeout.
            await setups
                .WaitAsync(operationTimeout, setupRoundCts.Token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The abandoned setups fail once the round is cancelled; nothing else awaits them.
            TaskFaultObserver.ObserveFault(setups);
            setupRoundCts.Cancel();
            throw CreateConnectionSetupTimeoutException(operationTimeout, brokerId, host, port);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
        {
            TaskFaultObserver.ObserveFault(setups);
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }
        catch (OperationCanceledException)
        {
            TaskFaultObserver.ObserveFault(setups);
            throw;
        }
    }

    private static void ThrowIfGroupConnectionDisconnected(
        IKafkaConnection connection,
        int brokerId)
    {
        if (!connection.IsConnected)
        {
            throw CreateDisconnectedGroupConnectionException(brokerId);
        }
    }

    private static KafkaException CreateDisconnectedGroupConnectionException(int brokerId)
    {
        return new(
            ErrorCode.NetworkException,
            $"Broker {brokerId} disconnected during connection group setup.");
    }

    public async ValueTask<int> ScaleConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        if (!_brokers.TryGetValue(brokerId, out BrokerInfo brokerInfo))
        {
            throw new UnknownBrokerException(brokerId);
        }

        // Check current group size without locking
        if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? currentGroup) && currentGroup.Length >= newCount)
        {
            return currentGroup.Length;
        }

        // Serialize scaling operations per pool (not per broker, to keep implementation simple)
        await _scaleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring lock
            if (_connectionGroupsById.TryGetValue(brokerId, out currentGroup) && currentGroup.Length >= newCount)
            {
                return currentGroup.Length;
            }

            int existingCount = currentGroup?.Length ?? 0;
            int additionalCount = newCount - existingCount;
            var setupKey = new ConnectionSetupKey(brokerId, brokerInfo.Host, brokerInfo.Port);
            // Scale-up is one logical setup round even when it creates several siblings.
            TimeSpan setupTimeout = GetConnectionSetupTimeout(setupKey);
            using CancellationTokenSource setupRoundCts = CreateSetupTokenSource(cancellationToken);
            CancellationToken setupRoundToken = setupRoundCts.Token;

            var tasks = new Task<IKafkaConnection>[additionalCount];

            for (int i = 0; i < additionalCount; i++)
            {
                int index = existingCount + i;
                tasks[i] = CreateConnectionForGroupAsync(
                    brokerId,
                    brokerInfo.Host,
                    brokerInfo.Port,
                    index,
                    setupRoundToken,
                    cancellationToken,
                    setupTimeout,
                    recordFailure: false).AsTask();
            }

            try
            {
                await WaitForConnectionGroupSetupAsync(
                        tasks,
                        _connectionOptions.ConnectionTimeoutMax,
                        setupRoundCts,
                        brokerId,
                        brokerInfo.Host,
                        brokerInfo.Port,
                        cancellationToken)
                    .ConfigureAwait(false);
                for (int i = 0; i < additionalCount; i++)
                {
                    IKafkaConnection connection = await tasks[i].ConfigureAwait(false);
                    ThrowIfGroupConnectionDisconnected(connection, brokerId);
                }
            }
            catch (Exception ex)
            {
                // Close any successfully created connections to avoid leaking TCP handles.
                await DisposeCompletedTaskConnectionsAsync(tasks).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested && ex is not ObjectDisposedException)
                {
                    RecordConnectionAttemptFailure(
                        setupKey, brokerId, brokerInfo.Host, brokerInfo.Port, ex.Message);
                }

                throw;
            }

            // Build new array: copy existing + write completed tasks directly
            var newGroup = new IKafkaConnection[newCount];
            if (currentGroup is not null)
            {
                Array.Copy(currentGroup, newGroup, existingCount);
            }

            for (int i = 0; i < additionalCount; i++)
            {
                newGroup[existingCount + i] = tasks[i].Result;
            }

            // Swap the group only against the array this scale-up extended: a group created
            // for another endpoint meanwhile must survive. A broker that moved retires the
            // published group.
            bool published = currentGroup is null
                ? _connectionGroupsById.TryAdd(brokerId, newGroup)
                : _connectionGroupsById.TryUpdate(brokerId, newGroup, currentGroup);
            if (!published)
            {
                await DisposeCompletedTaskConnectionsAsync(tasks).ConfigureAwait(false);
                throw CreateGroupPublishLostException(brokerId, brokerInfo.Host, brokerInfo.Port);
            }

            await ThrowIfDisposedAfterGroupPublishAsync(brokerId, newGroup, currentGroup, tasks).ConfigureAwait(false);
            ThrowIfBrokerMovedAfterPublish(brokerId, brokerInfo.Host, brokerInfo.Port);

            ResetReconnectBackoff(setupKey, brokerId, brokerInfo.Host, brokerInfo.Port);
            ResetConnectionSetupTimeout(setupKey);

            LogScaledConnectionGroup(existingCount, newCount, brokerId);
            return newCount;
        }
        finally
        {
            _scaleLock.Release();
        }
    }

    public async ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(newCount, 1);

        // Check current group size without locking
        if (!_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? currentGroup) || currentGroup.Length <= newCount)
        {
            return null;
        }

        // Serialize scaling operations per pool
        await _scaleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring lock
            if (!_connectionGroupsById.TryGetValue(brokerId, out currentGroup) || currentGroup.Length <= newCount)
            {
                return null;
            }

            // Remove the last connection from the group
            IKafkaConnection removedConnection = currentGroup[^1];
            if (removedConnection is IRetirableKafkaConnection retirableConnection)
            {
                retirableConnection.BeginRetirement();
            }

            var shrunkGroup = new IKafkaConnection[currentGroup.Length - 1];
            Array.Copy(currentGroup, shrunkGroup, shrunkGroup.Length);

            // Atomically swap the connection group
            PreserveSuccessfulRequest(removedConnection, brokerId);
            _connectionGroupsById[brokerId] = shrunkGroup;
            RecordBrokerConnectionStateChange(brokerId);

            // Clean up creation task slot for the removed index.
            // The semaphore is intentionally NOT disposed here: a concurrent
            // ReplaceConnectionInGroupAsync may still be holding or waiting on it.
            // Disposing would cause ObjectDisposedException in that concurrent caller.
            // The semaphore will be disposed later during CloseAllAsync/DisposeAsync cleanup.
            _connectionReplacementLocks.TryRemove((brokerId, currentGroup.Length - 1), out _);

            LogShrunkConnectionGroup(currentGroup.Length, shrunkGroup.Length, brokerId);

            // Return the removed connection for caller-managed draining and disposal
            return removedConnection;
        }
        finally
        {
            _scaleLock.Release();
        }
    }

    /// <summary>
    /// Prevents idle reaping from changing one routed group slot while a sender uses it.
    /// Multiple senders sharing the same broker/index are ref-counted.
    /// </summary>
    internal bool TryRetainConnectionGroupIndex(int brokerId, int connectionIndex)
    {
        lock (_connectionGroupRetentionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            (int brokerId, int connectionIndex) key = (brokerId, connectionIndex);
            _connectionGroupRetainers.TryGetValue(key, out int retainers);
            _connectionGroupRetainers[key] = retainers + 1;
            return true;
        }
    }

    internal void ReleaseConnectionGroupIndex(int brokerId, int connectionIndex)
    {
        lock (_connectionGroupRetentionLock)
        {
            (int brokerId, int connectionIndex) key = (brokerId, connectionIndex);
            if (!_connectionGroupRetainers.TryGetValue(key, out int retainers))
            {
                return;
            }

            if (retainers == 1)
            {
                _connectionGroupRetainers.Remove(key);
            }
            else
            {
                _connectionGroupRetainers[key] = retainers - 1;
            }
        }
    }

    private async ValueTask<IKafkaConnection> ReplaceConnectionInGroupAsync(int brokerId, BrokerInfo brokerInfo, int index, CancellationToken cancellationToken)
    {
        TimeSpan timeout = _connectionOptions.ConnectionTimeoutMax;
        using var timeoutCts = new CancellationTokenSource(timeout);
        // Pool disposal ends the replacement like a caller cancel (see GetOrCreateConnectionAsync).
        using CancellationTokenSource linkedCts = CreateSetupTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await ReplaceConnectionInGroupCoreAsync(
                    brokerId,
                    brokerInfo,
                    index,
                    linkedCts.Token,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateConnectionOperationTimeoutException(timeout, brokerId, brokerInfo.Host, brokerInfo.Port);
        }
    }

    private async ValueTask<IKafkaConnection> ReplaceConnectionInGroupCoreAsync(
        int brokerId,
        BrokerInfo brokerInfo,
        int index,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        // Use a per-(broker,index) SemaphoreSlim instead of Lazy<ValueTask> to avoid
        // capturing a caller-scoped CancellationToken that gets disposed in the caller's finally block.
        // The adaptive setup attempt creates its timeout CTS only after this lock is acquired,
        // so lock contention does not consume the socket setup deadline.
        SemaphoreSlim replacementLock = _connectionReplacementLocks.GetOrAdd(
            (brokerId, index),
            static _ => new SemaphoreSlim(1, 1));

        await WaitForConnectionLockAsync(replacementLock, cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check: another caller may have already replaced this connection
            if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? currentConnections)
                && index < currentConnections.Length
                && currentConnections[index] is not null
                && currentConnections[index].IsConnected)
            {
                return currentConnections[index];
            }

            IKafkaConnection connection = await CreateConnectionForGroupAsync(
                brokerId,
                brokerInfo.Host,
                brokerInfo.Port,
                index,
                cancellationToken,
                callerCancellationToken).ConfigureAwait(false);

            if (!connection.IsConnected)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup of a disconnected replacement */ }

                Errors.KafkaException exception = CreateDisconnectedGroupConnectionException(brokerId);
                RecordReconnectFailure(
                    new ConnectionSetupKey(brokerId, brokerInfo.Host, brokerInfo.Port),
                    brokerId,
                    brokerInfo.Host,
                    brokerInfo.Port,
                    exception.Message);
                throw exception;
            }

            // Acquire _scaleLock to protect the array write against concurrent
            // ShrinkConnectionGroupAsync, which may have swapped the array reference.
            bool stored = false;
            IKafkaConnection? oldConnection = null;
            try
            {
                await WaitForConnectionLockAsync(_scaleLock, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup of an unpublished replacement */ }

                throw;
            }

            bool endpointChanged = false;
            BrokerInfo currentBroker = default;
            IKafkaConnection[]? storedGroup = null;
            try
            {
                // A broker that moved during this setup had its group removed; a sibling may
                // already have created the new endpoint's group under the same ID, so the
                // registration is checked before this socket can land in it.
                endpointChanged = HasBrokerEndpointChanged(
                    brokerId, brokerInfo.Host, brokerInfo.Port, out currentBroker);
                if (!endpointChanged
                    && _connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? connections)
                    && index < connections.Length)
                {
                    // Capture old connection for disposal — it still holds pooled receive
                    // buffers and socket resources that leak without disposal.
                    oldConnection = connections[index];
                    if (oldConnection is not null)
                    {
                        BeginConnectionRetirement(oldConnection);
                    }

                    connections[index] = connection;
                    storedGroup = connections;
                    stored = true;
                }
            }
            finally
            {
                _scaleLock.Release();
            }

            // Drain the old connection outside the lock and track it for coordinated disposal.
            if (oldConnection is not null)
            {
                RetireConnection(oldConnection);
            }

            // If the broker moved or the index is now out of bounds (shrink happened
            // concurrently), dispose the orphaned connection to avoid leaking TCP handles.
            if (!stored)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                if (endpointChanged)
                {
                    throw new BrokerEndpointChangedException(
                        brokerId, brokerInfo.Host, brokerInfo.Port, currentBroker.Host, currentBroker.Port);
                }

                throw new KafkaException(
                    $"Connection slot {index} for broker {brokerId} was removed by a concurrent shrink");
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                // Read after the store: CloseAllAsync may have walked this group before the slot
                // was written, so the replacement is disposed here. Disposal is idempotent.
                await connection.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(ConnectionPool));
            }

            // The move's retirement scan may have run between the check above and the store.
            // A group still published under the ID is retired here (exact removal, so the scan
            // and this call may both run); an array the scan already removed is unreachable
            // for retirement, so the slot written into it is disposed directly. Disposal is
            // idempotent, which covers a scan that ran after the store and retired it already.
            if (HasBrokerEndpointChanged(brokerId, brokerInfo.Host, brokerInfo.Port, out currentBroker))
            {
                if (_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? publishedGroup)
                    && ReferenceEquals(publishedGroup, storedGroup))
                {
                    RetireBrokerConnections(brokerId, brokerInfo);
                }
                else
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                throw new BrokerEndpointChangedException(
                    brokerId, brokerInfo.Host, brokerInfo.Port, currentBroker.Host, currentBroker.Port);
            }

            var setupKey = new ConnectionSetupKey(brokerId, brokerInfo.Host, brokerInfo.Port);
            ResetReconnectBackoff(setupKey, brokerId, brokerInfo.Host, brokerInfo.Port);
            ResetConnectionSetupTimeout(setupKey);

            return connection;
        }
        finally
        {
            replacementLock.Release();
        }
    }

    private async ValueTask<IKafkaConnection> CreateConnectionForGroupAsync(
        int brokerId,
        string host,
        int port,
        int index,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken,
        TimeSpan? setupTimeoutOverride = null,
        bool recordFailure = true)
    {
        var setupKey = new ConnectionSetupKey(brokerId, host, port);
        return await RunWithReconnectBackoffAsync(
            setupKey,
            brokerId,
            host,
            port,
            () => RunConnectionSetupAttemptAsync(
                brokerId,
                host,
                port,
                (setupTimeout, setupCancellationToken) => CreateConnectionForGroupCoreAsync(
                    brokerId,
                    host,
                    port,
                    index,
                    setupTimeout,
                    setupCancellationToken),
                cancellationToken,
                callerCancellationToken,
                setupTimeoutOverride,
                recordFailure),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IKafkaConnection> CreateConnectionForGroupCoreAsync(
        int brokerId,
        string host,
        int port,
        int index,
        TimeSpan connectionSetupTimeout,
        CancellationToken cancellationToken)
    {
        KafkaConnection? connection = null;

        try
        {
            if (_connectionFactory is not null)
            {
                IKafkaConnection factoryConnection = await _connectionFactory(brokerId, host, port, index, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _connectionCreationTotal);
                LogCreatedConnectionForGroup(index, brokerId, host, port);
                return factoryConnection;
            }

            connection = new KafkaConnection(
                brokerId, host, port,
                _clientId, _connectionOptions,
                _loggerFactory?.CreateLogger<KafkaConnection>(),
                _responseBufferPool,
                _sharedPipeMemoryPool,
                _telemetryMetricCollector,
                _responseMemoryAdmissionsEnabled,
                GetBrokerThrottleState(brokerId, new EndpointKey(host, port)),
                Volatile.Read(ref _capabilityObserver),
                _metadataClusterIdentity,
                ResolveMetricBrokerId);
            connection.SetStateObserver(Volatile.Read(ref _clientStateNotifier));

            await connection.ConnectAsync(connectionSetupTimeout, cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _connectionCreationTotal);

            LogCreatedConnectionForGroup(index, brokerId, host, port);

            return connection;
        }
        catch (Exception)
        {
            if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup of a failed connection attempt */ }
            }

            throw;
        }
    }

    public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        // A cached, connected connection to an unthrottled endpoint completes synchronously.
        if (Volatile.Read(ref _disposed) == 0)
        {
            var endpoint = new EndpointKey(host, port);
            if ((!_bootstrapThrottleStates.TryGetValue(endpoint, out BrokerThrottleState? throttleState)
                    || throttleState.GetRemainingMilliseconds() == 0)
                && _connectionsByEndpoint.TryGetValue(endpoint, out IKafkaConnection? existing)
                && existing.IsConnected)
            {
                return new ValueTask<IKafkaConnection>(MarkConnectionAcquired(existing));
            }
        }

        return GetEndpointConnectionSlowAsync(host, port, cancellationToken);
    }

    private async ValueTask<IKafkaConnection> GetEndpointConnectionSlowAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        var endpoint = new EndpointKey(host, port);
        if (_bootstrapThrottleStates.TryGetValue(endpoint, out BrokerThrottleState? throttleState))
        {
            await throttleState.WaitAsync(cancellationToken, _disposeCts.Token)
                .ConfigureAwait(false);
        }

        // Try to get existing connection
        if (_connectionsByEndpoint.TryGetValue(endpoint, out IKafkaConnection? existing) && existing.IsConnected)
        {
            return MarkConnectionAcquired(existing);
        }

        IKafkaConnection connection = await GetOrCreateConnectionAsync(-1, host, port, cancellationToken).ConfigureAwait(false);
        return MarkConnectionAcquired(connection);
    }

    private async ValueTask<IKafkaConnection> GetOrCreateConnectionAsync(
        int brokerId,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        TimeSpan timeout = _connectionOptions.ConnectionTimeoutMax;
        using var timeoutCts = new CancellationTokenSource(timeout);
        // Pool disposal ends the setup as if the caller had cancelled it. Admin and metadata
        // callers pass CancellationToken.None and would otherwise stay parked in a setup the
        // disposed pool no longer tracks. Setup attempts treat disposal as caller cancellation
        // (IsSetupCallerGone), so they neither record a failure nor make disposal wait for them.
        using CancellationTokenSource linkedCts = CreateSetupTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await GetOrCreateConnectionCoreAsync(
                    brokerId,
                    host,
                    port,
                    linkedCts.Token,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateConnectionOperationTimeoutException(timeout, brokerId, host, port);
        }
    }

    private CancellationTokenSource CreateSetupTokenSource(CancellationToken cancellationToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync finished (and disposed _disposeCts) after the caller's _disposed check.
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }
    }

    private CancellationTokenSource CreateSetupTokenSource(
        CancellationToken cancellationToken,
        CancellationToken timeoutToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutToken,
                _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync finished (and disposed _disposeCts) after the caller's _disposed check.
            throw new ObjectDisposedException(nameof(ConnectionPool));
        }
    }

    /// <summary>
    /// True when nobody waits for the setup any more: the caller cancelled, or the pool was
    /// disposed (which cancels single-connection setups through their linked token).
    /// </summary>
    private bool IsSetupCallerGone(CancellationToken callerCancellationToken)
    {
        return callerCancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
    }

    private async ValueTask<IKafkaConnection> GetOrCreateConnectionCoreAsync(
        int brokerId,
        string host,
        int port,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        const int MaxRetries = 3;

        var endpoint = new EndpointKey(host, port);
        var setupKey = new ConnectionSetupKey(brokerId, host, port);

        // Use a per-endpoint semaphore to deduplicate concurrent connection creation.
        // The adaptive setup attempt creates its timeout CTS only after this lock is acquired,
        // so lock contention does not consume the socket setup deadline.
        // This replaces the previous Lazy<ValueTask> pattern which violated the ValueTask
        // contract (multiple awaiters) and captured a caller-scoped CTS that could be disposed.
        SemaphoreSlim creationLock = _connectionCreationLocks.GetOrAdd(endpoint, static _ => new SemaphoreSlim(1, 1));

        await WaitForConnectionLockAsync(creationLock, cancellationToken).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; attempt < MaxRetries; attempt++)
            {
                // Re-check after acquiring lock: another caller may have already created the connection.
                // The endpoint was resolved before the lock wait; a broker that moved meanwhile
                // must not be served its previous endpoint (a bootstrap socket may still be cached
                // there), so the caller retries against the current registration instead.
                if (_connectionsByEndpoint.TryGetValue(endpoint, out IKafkaConnection? existing) && existing.IsConnected)
                {
                    if (HasBrokerEndpointChanged(brokerId, host, port, out BrokerInfo current))
                    {
                        throw new BrokerEndpointChangedException(brokerId, host, port, current.Host, current.Port);
                    }

                    if (!SkipsExpectedBrokerIdentity(existing, brokerId))
                    {
                        return existing;
                    }

                    // A bootstrap socket at this endpoint never sent the KIP-1242 identity, so a
                    // misrouted endpoint would go undetected on it. Retire it (disposal waits for
                    // its leases and in-flight requests) and open a broker connection instead.
                    if (TryRemoveExact(_connectionsByEndpoint, endpoint, existing))
                    {
                        RetireConnection(existing);
                    }

                    existing = null;
                }

                // Dispose disconnected connection before creating a new one to avoid socket/pipe leaks.
                if (existing is not null)
                {
                    PreserveRemovedConnectionState(existing, brokerId, endpoint);
                    _connectionsByEndpoint.TryRemove(endpoint, out _);
                    if (brokerId >= 0)
                    {
                        _connectionsById.TryRemove(brokerId, out _);
                    }

                    try
                    {
                        await existing.DisposeAsync().ConfigureAwait(false);
                    }
                    catch { /* best-effort cleanup */ }
                }

                IKafkaConnection connection = await CreateConnectionAsync(
                        brokerId,
                        host,
                        port,
                        cancellationToken,
                        callerCancellationToken)
                    .ConfigureAwait(false);

                // Verify connection is still valid
                if (connection.IsConnected)
                {
                    ResetReconnectBackoff(setupKey, brokerId, host, port);
                    ResetConnectionSetupTimeout(setupKey);
                    return connection;
                }

                // Connection failed immediately after creation — clean up and retry
                _connectionsByEndpoint.TryRemove(endpoint, out _);
                if (brokerId >= 0)
                {
                    _connectionsById.TryRemove(brokerId, out _);
                }

                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup */ }

                RecordReconnectFailure(
                    setupKey,
                    brokerId,
                    host,
                    port,
                    "Connection closed during setup.");
            }

            throw new ConnectionSetupExhaustedException(MaxRetries);
        }
        finally
        {
            creationLock.Release();
        }
    }

    private async ValueTask<IKafkaConnection> CreateConnectionAsync(
        int brokerId,
        string host,
        int port,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        var endpoint = new EndpointKey(host, port);
        var setupKey = new ConnectionSetupKey(brokerId, host, port);
        IKafkaConnection connection = await RunWithReconnectBackoffAsync(
            setupKey,
            brokerId,
            host,
            port,
            () => RunConnectionSetupAttemptAsync(
                brokerId,
                host,
                port,
                (setupTimeout, setupCancellationToken) => CreateConnectionCoreAsync(
                    brokerId,
                    host,
                    port,
                    setupTimeout,
                    setupCancellationToken),
                cancellationToken,
                callerCancellationToken),
            cancellationToken).ConfigureAwait(false);

        // Publish only after the hard setup deadline has accepted the result. A factory
        // that ignores cancellation may finish late, but that connection is never visible.
        _connectionsByEndpoint[endpoint] = connection;
        if (brokerId >= 0)
        {
            PublishConnectionById(brokerId, connection);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            // CloseAllAsync's snapshot may have run before this publish landed. Publishing
            // before reading the flag guarantees that one side sees the other.
            TryRemoveExact(_connectionsByEndpoint, endpoint, connection);
            if (brokerId >= 0)
            {
                TryRemoveExact(_connectionsById, brokerId, connection);
            }

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch { /* best-effort cleanup of a connection the disposed pool never handed out */ }

            throw new ObjectDisposedException(nameof(ConnectionPool));
        }

        if (HasBrokerEndpointChanged(brokerId, host, port, out BrokerInfo current))
        {
            // RegisterBroker's retirement scan may have run before this publish landed.
            // Exact removal keeps a sibling's connection for the current endpoint intact.
            RetirePublishedConnection(brokerId, endpoint, connection);
            throw new BrokerEndpointChangedException(brokerId, host, port, current.Host, current.Port);
        }

        return connection;
    }

    private async ValueTask<IKafkaConnection> CreateConnectionCoreAsync(
        int brokerId,
        string host,
        int port,
        TimeSpan connectionSetupTimeout,
        CancellationToken cancellationToken)
    {
        KafkaConnection? connection = null;

        // Note: Stale connection cleanup is handled by the caller (GetOrCreateConnectionAsync)
        // within the creation semaphore, so no duplicate cleanup is needed here.

        try
        {
            if (_connectionFactory is not null)
            {
                IKafkaConnection factoryConnection = await _connectionFactory(brokerId, host, port, 0, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _connectionCreationTotal);
                LogCreatedConnection(brokerId, host, port);
                return factoryConnection;
            }

            connection = new KafkaConnection(
                brokerId, host, port,
                _clientId, _connectionOptions,
                _loggerFactory?.CreateLogger<KafkaConnection>(),
                _responseBufferPool,
                _sharedPipeMemoryPool,
                _telemetryMetricCollector,
                _responseMemoryAdmissionsEnabled,
                GetBrokerThrottleState(brokerId, new EndpointKey(host, port)),
                Volatile.Read(ref _capabilityObserver),
                _metadataClusterIdentity,
                ResolveMetricBrokerId);
            connection.SetStateObserver(Volatile.Read(ref _clientStateNotifier));

            await connection.ConnectAsync(connectionSetupTimeout, cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _connectionCreationTotal);

            LogCreatedConnection(brokerId, host, port);

            return connection;
        }
        catch (Exception)
        {
            if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best-effort cleanup of a failed connection attempt */ }
            }

            throw;
        }
    }

    private async ValueTask<IKafkaConnection> RunConnectionSetupAttemptAsync(
        int brokerId,
        string host,
        int port,
        Func<TimeSpan, CancellationToken, ValueTask<IKafkaConnection>> createConnection,
        CancellationToken operationCancellationToken,
        CancellationToken callerCancellationToken,
        TimeSpan? setupTimeoutOverride = null,
        bool recordFailure = true)
    {
        EnsureIdleConnectionReaperStarted();
        var setupKey = new ConnectionSetupKey(brokerId, host, port);
        TimeSpan timeout = setupTimeoutOverride ?? GetConnectionSetupTimeout(setupKey);
        _connectionSetupTimeoutObserver?.Invoke(timeout);
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            operationCancellationToken,
            timeoutCts.Token);
        Task<IKafkaConnection>? connectionTask = null;

        try
        {
            connectionTask = createConnection(timeout, linkedCts.Token).AsTask();
            IKafkaConnection connection = await connectionTask
                .WaitAsync(timeout, operationCancellationToken)
                .ConfigureAwait(false);
            if (!connection.IsConnected && recordFailure)
            {
                RecordConnectionSetupFailure(setupKey);
            }

            BrokerMetrics.RecordConnectionSuccess(GetMetricBrokerId(brokerId, host, port), _clientId);
            return connection;
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            ObserveLateConnectionSetup(connectionTask);
            Errors.KafkaException exception = CreateConnectionSetupTimeoutException(timeout, brokerId, host, port);
            RecordConnectionFailureMetric(brokerId, host, port, exception);
            if (recordFailure)
            {
                RecordConnectionAttemptFailure(setupKey, brokerId, host, port, exception.Message);
            }

            throw exception;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !IsSetupCallerGone(callerCancellationToken))
        {
            ObserveLateConnectionSetup(connectionTask);
            Errors.KafkaException exception = CreateConnectionSetupTimeoutException(timeout, brokerId, host, port);
            RecordConnectionFailureMetric(brokerId, host, port, exception);
            if (recordFailure)
            {
                RecordConnectionAttemptFailure(setupKey, brokerId, host, port, exception.Message);
            }

            throw exception;
        }
        catch (OperationCanceledException ex) when (operationCancellationToken.IsCancellationRequested && !IsSetupCallerGone(callerCancellationToken))
        {
            ObserveLateConnectionSetup(connectionTask);
            RecordConnectionFailureMetric(brokerId, host, port, ex);
            if (recordFailure)
            {
                RecordConnectionAttemptFailure(setupKey, brokerId, host, port, ex.Message);
            }

            throw;
        }
        catch (OperationCanceledException) when (IsSetupCallerGone(callerCancellationToken))
        {
            // A caller-scoped factory may ignore cancellation indefinitely. Observe and
            // clean up any eventual result without making pool disposal depend on it.
            ObserveLateConnectionSetup(connectionTask, trackDisposal: false);
            throw;
        }
        catch (Exception ex)
        {
            ObserveLateConnectionSetup(connectionTask);
            RecordConnectionFailureMetric(brokerId, host, port, ex);
            if (recordFailure)
            {
                RecordConnectionAttemptFailure(setupKey, brokerId, host, port, ex.Message);
            }

            throw;
        }
        finally
        {
            // An abandoned setup must see its cancellation. The parent token's callbacks run
            // newest first, so WaitAsync can fault and this method can dispose linkedCts (which
            // unregisters it from the parent) before the parent's cancellation reaches it. The
            // setup would then run on uncancelled, and pool disposal waits for it.
            if (connectionTask is { IsCompleted: false })
            {
                linkedCts.Cancel();
            }
        }
    }

    private async ValueTask WaitForConnectionLockAsync(
        SemaphoreSlim connectionLock,
        CancellationToken cancellationToken)
    {
        TimeSpan lockTimeout = _connectionOptions.ConnectionTimeoutMax;
        using var timeoutCts = new CancellationTokenSource(lockTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);
        try
        {
            await connectionLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new KafkaException(
                ErrorCode.RequestTimedOut,
                $"Timed out after {(int)lockTimeout.TotalMilliseconds}ms waiting for a connection lock");
        }
    }

    private static KafkaException CreateConnectionSetupTimeoutException(
        TimeSpan timeout,
        int brokerId,
        string host,
        int port)
    {
        return new(
            ErrorCode.RequestTimedOut,
            $"Connection setup timeout after {(int)timeout.TotalMilliseconds}ms to broker {brokerId} ({host}:{port})");
    }

    private static KafkaException CreateConnectionOperationTimeoutException(
        TimeSpan timeout,
        int brokerId,
        string host,
        int port)
    {
        return new(
            ErrorCode.RequestTimedOut,
            $"Connection operation timeout after {(int)timeout.TotalMilliseconds}ms to broker {brokerId} ({host}:{port})");
    }

    private void ObserveLateConnectionSetup(
        Task<IKafkaConnection>? connectionTask,
        bool trackDisposal = true)
    {
        if (connectionTask is null)
        {
            return;
        }

        Task disposalTask = DisposeLateConnectionSetupAsync(connectionTask);
        if (trackDisposal)
        {
            TrackConnectionDisposal(disposalTask);
        }
    }

    private static async Task DisposeLateConnectionSetupAsync(Task<IKafkaConnection> connectionTask)
    {
        try
        {
            IKafkaConnection connection = await connectionTask.ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // The caller already received cancellation/timeout; only observe late failure.
        }
    }

    private TimeSpan GetConnectionSetupTimeout(ConnectionSetupKey setupKey)
    {
        if (!_connectionSetupTimeouts.TryGetValue(setupKey, out ConnectionSetupTimeoutState? state))
        {
            return CalculateConnectionSetupTimeout(failureCount: 0);
        }

        lock (state.Sync)
        {
            return CalculateConnectionSetupTimeout(state.FailureCount);
        }
    }

    private void RecordConnectionSetupFailure(ConnectionSetupKey setupKey)
    {
        ConnectionSetupTimeoutState state = _connectionSetupTimeouts.GetOrAdd(setupKey, static _ => new ConnectionSetupTimeoutState());
        lock (state.Sync)
        {
            state.FailureCount = Math.Min(state.FailureCount + 1, 30);
        }
    }

    private void RecordConnectionAttemptFailure(
        ConnectionSetupKey setupKey,
        int brokerId,
        string host,
        int port,
        string error)
    {
        RecordConnectionSetupFailure(setupKey);
        RecordReconnectFailure(setupKey, brokerId, host, port, error);
    }

    /// <summary>
    /// Counts one failed physical attempt. Group setups retry and back off once per round
    /// (recordFailure: false), but each of their sockets is an attempt of its own.
    /// </summary>
    private void RecordConnectionFailureMetric(int brokerId, string host, int port, Exception exception)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            int metricBrokerId = GetMetricBrokerId(brokerId, host, port);
            BrokerMetrics.RecordConnectionFailure(metricBrokerId, _clientId, exception);
            Volatile.Read(ref _clientStateNotifier)?.OnConnectionFailed(metricBrokerId, host, port, exception);
        }
    }

    private int GetMetricBrokerId(int brokerId, string host, int port)
    {
        return brokerId >= 0 ? brokerId : ResolveMetricBrokerId(host, port);
    }

    /// <summary>
    /// The broker registered at an endpoint, so a bootstrap connection counts for its broker once
    /// metadata names it. Several brokers behind one endpoint (a proxy) cannot be told apart and
    /// stay unknown. Linear in the broker count, and only reached when a metric is recorded for a
    /// bootstrap connection.
    /// </summary>
    private int ResolveMetricBrokerId(string host, int port)
    {
        int resolved = BrokerMetrics.UnknownBrokerId;
        foreach ((int brokerId, BrokerInfo broker) in _brokers)
        {
            if (broker.Port != port || !StringComparer.OrdinalIgnoreCase.Equals(broker.Host, host))
            {
                continue;
            }

            if (resolved != BrokerMetrics.UnknownBrokerId)
            {
                return BrokerMetrics.UnknownBrokerId;
            }

            resolved = brokerId;
        }

        return resolved;
    }

    private void ResetConnectionSetupTimeout(ConnectionSetupKey setupKey)
    {
        _connectionSetupTimeouts.TryRemove(setupKey, out _);
    }

    internal TimeSpan CalculateConnectionSetupTimeout(int failureCount)
    {
        double initialMs = _connectionOptions.ConnectionTimeout.TotalMilliseconds;
        double maxMs = _connectionOptions.ConnectionTimeoutMax.TotalMilliseconds;
        if (maxMs <= initialMs)
        {
            return TimeSpan.FromMilliseconds(initialMs);
        }

        // KIP-601 applies jitter from attempt zero and hard-caps the final timeout.
        double timeoutMs = ExponentialRetryBackoff.CalculateHardCappedDelayMilliseconds(
            initialMs,
            maxMs,
            failureCount,
            _randomDouble());
        return TimeSpan.FromMilliseconds(timeoutMs);
    }

    private async ValueTask<IKafkaConnection> RunWithReconnectBackoffAsync(
        ConnectionSetupKey setupKey,
        int brokerId,
        string host,
        int port,
        Func<ValueTask<IKafkaConnection>> createConnection,
        CancellationToken cancellationToken)
    {
        if (_reconnectBackoffs.TryGetValue(setupKey, out ReconnectBackoffState? state) && state.TryAddRef())
        {
            try
            {
                await state.AttemptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await WaitForReconnectBackoffAsync(setupKey, state, brokerId, host, port, cancellationToken).ConfigureAwait(false);
                    return await createConnection().ConfigureAwait(false);
                }
                finally
                {
                    state.AttemptGate.Release();
                }
            }
            finally
            {
                state.ReleaseRef();
            }
        }

        return await createConnection().ConfigureAwait(false);
    }

    private async ValueTask WaitForReconnectBackoffAsync(
        ConnectionSetupKey setupKey,
        ReconnectBackoffState state,
        int brokerId,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        while (_reconnectBackoffs.TryGetValue(setupKey, out ReconnectBackoffState? currentState)
               && ReferenceEquals(currentState, state))
        {
            TimeSpan delay;
            int failureCount;
            lock (state.Sync)
            {
                long retryAfterTicks = state.NextAttemptTimestamp - GetTimestamp();
                if (state.FailureCount == 0 || retryAfterTicks <= 0)
                {
                    return;
                }

                delay = TimeSpan.FromSeconds((double)retryAfterTicks / Stopwatch.Frequency);
                failureCount = state.FailureCount;
            }

            LogReconnectBackoffDelay(delay.TotalMilliseconds, brokerId, host, port, failureCount);
            if (_reconnectBackoffDelay is null)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _reconnectBackoffDelay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void RecordReconnectFailure(
        ConnectionSetupKey setupKey,
        int brokerId,
        string host,
        int port,
        string error)
    {
        long failureSequence = Interlocked.Increment(ref _connectionFailureSequence);
        if (brokerId >= 0)
        {
            GetBrokerConnectionRuntimeState(brokerId).RecordFailure(error, failureSequence);
        }
        else
        {
            GetEndpointConnectionRuntimeState(new EndpointKey(host, port)).RecordFailure(error, failureSequence);
        }

        ReconnectBackoffState state = _reconnectBackoffs.GetOrAdd(setupKey, static _ => new ReconnectBackoffState());

        TimeSpan delay;
        int failureCount;
        lock (state.Sync)
        {
            state.FailureCount = Math.Min(state.FailureCount + 1, 30);
            failureCount = state.FailureCount;
            delay = CalculateReconnectBackoffDelay(failureCount);
            state.NextAttemptTimestamp = GetTimestamp() + ToStopwatchTicks(delay);
        }

        LogReconnectBackoffScheduled(delay.TotalMilliseconds, brokerId, host, port, failureCount);
    }

    private void ResetReconnectBackoff(ConnectionSetupKey setupKey, int brokerId, string host, int port)
    {
        if (RemoveReconnectBackoff(setupKey))
        {
            LogReconnectBackoffReset(brokerId, host, port);
        }
    }

    private bool RemoveReconnectBackoff(ConnectionSetupKey setupKey)
    {
        if (!_reconnectBackoffs.TryRemove(setupKey, out ReconnectBackoffState? state))
        {
            return false;
        }

        lock (state.Sync)
        {
            state.FailureCount = 0;
            state.NextAttemptTimestamp = 0;
        }

        state.MarkRemoved();
        return true;
    }

    internal TimeSpan CalculateReconnectBackoffDelay(int failureCount)
    {
        double minMs = _connectionOptions.ReconnectBackoff.TotalMilliseconds;
        double maxMs = _connectionOptions.ReconnectBackoffMax.TotalMilliseconds;
        double delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
            minMs,
            maxMs,
            failureCount,
            _randomDouble());
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private static long ToStopwatchTicks(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return 0;
        }

        return (long)(delay.TotalSeconds * Stopwatch.Frequency);
    }

    private long GetTimestamp()
    {
        return _timestampProvider?.Invoke() ?? Stopwatch.GetTimestamp();
    }

    internal async ValueTask<int> ReapIdleConnectionsAsync()
    {
        if (_connectionOptions.ConnectionsMaxIdleMs < 0 || Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        await _disposeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            long now = Dekaf.MonotonicClock.GetMilliseconds();
            int reaped = 0;

            foreach ((EndpointKey endpoint, IKafkaConnection? connection) in _connectionsByEndpoint.ToArray())
            {
                if (await TryReapEndpointConnectionAsync(endpoint, connection, now).ConfigureAwait(false))
                {
                    reaped++;
                }
            }

            foreach ((int brokerId, IKafkaConnection[]? group) in _connectionGroupsById.ToArray())
            {
                int connectedCount = CountConnected(group);
                for (int i = 0; i < group.Length; i++)
                {
                    IKafkaConnection connection = group[i];
                    if (connection is not null
                        && await TryReapGroupConnectionAsync(
                            brokerId, group, i, connection, connectedCount, now).ConfigureAwait(false))
                    {
                        connectedCount--;
                        reaped++;
                    }
                }
            }

            return reaped;
        }
        finally
        {
            _disposeLock.Release();
        }
    }

    private async ValueTask<bool> TryReapEndpointConnectionAsync(EndpointKey endpoint, IKafkaConnection connection, long now)
    {
        if (!IsIdleReapable(connection, now))
        {
            return false;
        }

        if (!TryRemoveExact(_connectionsByEndpoint, endpoint, connection))
        {
            return false;
        }

        bool removedByBrokerId = connection.BrokerId >= 0
            && TryRemoveExact(_connectionsById, connection.BrokerId, connection);

        IdleConnectionDisposalResult result = await DisposeIdleConnectionAsync(connection, connectionIndex: 0, now).ConfigureAwait(false);
        if (!result.Reaped)
        {
            if (result.CanRestore && connection.IsConnected)
            {
                _connectionsByEndpoint.TryAdd(endpoint, connection);
                if (removedByBrokerId)
                {
                    _connectionsById.TryAdd(connection.BrokerId, connection);
                }
            }

            return false;
        }

        PreserveRemovedConnectionState(connection, connection.BrokerId, endpoint);
        return true;
    }

    private async ValueTask<bool> TryReapGroupConnectionAsync(
        int brokerId,
        IKafkaConnection[] group,
        int index,
        IKafkaConnection connection,
        int connectedCount,
        long now)
    {
        if (!IsIdleReapable(connection, now))
        {
            return false;
        }

        if (connectedCount <= 1 && HasPendingRequests(group))
        {
            return false;
        }

        lock (_connectionGroupRetentionLock)
        {
            if (_connectionGroupRetainers.ContainsKey((brokerId, index))
                || Interlocked.CompareExchange(ref group[index], null!, connection) != connection)
            {
                return false;
            }
        }

        IdleConnectionDisposalResult result = await DisposeIdleConnectionAsync(connection, index, now).ConfigureAwait(false);
        if (!result.Reaped && result.CanRestore && connection.IsConnected)
        {
            Interlocked.CompareExchange(ref group[index], connection, null!);
        }
        else if (result.Reaped)
        {
            PreserveSuccessfulRequest(connection, brokerId);
            RecordBrokerConnectionStateChange(brokerId);
        }

        return result.Reaped;
    }

    private void RecordBrokerConnectionStateChange(int brokerId)
    {
        GetBrokerConnectionRuntimeState(brokerId).RecordStateChange();
    }

    private void PreserveRemovedConnectionState(
        IKafkaConnection connection,
        int brokerId,
        EndpointKey endpoint)
    {
        BrokerConnectionRuntimeState runtimeState = brokerId >= 0
            ? GetBrokerConnectionRuntimeState(brokerId)
            : GetEndpointConnectionRuntimeState(endpoint);
        if (connection is IKafkaConnectionStatusSource statusSource)
        {
            runtimeState.RecordSuccessfulRequest(statusSource.LastSuccessfulRequestTimestampMs);
            long timestampMs = statusSource.LastConnectionStateChangeTimestampMs;
            if (timestampMs > 0)
            {
                runtimeState.RecordStateChange(timestampMs);
                return;
            }
        }

        runtimeState.RecordStateChange();
    }

    private BrokerConnectionRuntimeState GetBrokerConnectionRuntimeState(int brokerId)
    {
        if (_brokerConnectionRuntimeStates.TryGetValue(brokerId, out BrokerConnectionRuntimeState? runtimeState))
        {
            return runtimeState;
        }

        return _brokerConnectionRuntimeStates.GetOrAdd(
            brokerId,
            static (_, timestampProvider) => new BrokerConnectionRuntimeState(
                timestampProvider,
                recordInitialState: true),
            _statusTimestampProvider);
    }

    private BrokerConnectionRuntimeState GetEndpointConnectionRuntimeState(EndpointKey endpoint)
    {
        if (_endpointConnectionRuntimeStates.TryGetValue(endpoint, out BrokerConnectionRuntimeState? runtimeState))
        {
            return runtimeState;
        }

        return _endpointConnectionRuntimeStates.GetOrAdd(
            endpoint,
            static (_, timestampProvider) => new BrokerConnectionRuntimeState(
                timestampProvider,
                recordInitialState: false),
            _statusTimestampProvider);
    }

    private bool IsIdleReapable(IKafkaConnection connection, long now)
    {
        if (!connection.IsConnected || connection is not IIdleTrackedKafkaConnection idleState)
        {
            return false;
        }

        if (idleState.PendingRequestCount != 0)
        {
            return false;
        }

        return now - idleState.LastUsedTimestampMs >= _connectionOptions.ConnectionsMaxIdleMs;
    }

    private async ValueTask<IdleConnectionDisposalResult> DisposeIdleConnectionAsync(
        IKafkaConnection connection,
        int connectionIndex,
        long now)
    {
        if (!IsIdleReapable(connection, now))
        {
            return new IdleConnectionDisposalResult(Reaped: false, CanRestore: true);
        }

        bool retirementBegun = false;
        try
        {
            if (connection is IRetirableKafkaConnection retirableConnection)
            {
                retirableConnection.BeginRetirement();
                retirementBegun = true;
            }

            (connection as KafkaConnection)?.MarkIdleClose();

            Task drainTask = DrainAndRecordIdleConnectionAsync(connection, connectionIndex, now);
            try
            {
                await drainTask.WaitAsync(_idleReapDrainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!drainTask.IsCompleted)
            {
                _ = ObserveDetachedIdleDrainAsync(drainTask, connection);
            }

            return new IdleConnectionDisposalResult(Reaped: true, CanRestore: false);
        }
        catch (Exception ex)
        {
            LogIdleConnectionDisposalFailed(ex, connection.BrokerId, connection.Host, connection.Port);
            return retirementBegun
                ? new IdleConnectionDisposalResult(Reaped: true, CanRestore: false)
                : new IdleConnectionDisposalResult(Reaped: false, CanRestore: true);
        }
    }

    private async Task DrainAndRecordIdleConnectionAsync(
        IKafkaConnection connection,
        int connectionIndex,
        long now)
    {
        await RetiredConnectionDisposer
            .DrainAndDisposeAsync(connection, CancellationToken.None)
            .ConfigureAwait(false);

        if (connection is IIdleTrackedKafkaConnection idleState)
        {
            long idleDurationMs = now - idleState.LastUsedTimestampMs;
            LogReapedIdleConnection(
                connection.BrokerId,
                connection.Host,
                connection.Port,
                idleDurationMs);
            RecordConnectionReapDiagnostic(connection.BrokerId, connectionIndex, idleDurationMs);
        }
    }

    private async Task ObserveDetachedIdleDrainAsync(Task drainTask, IKafkaConnection connection)
    {
        try
        {
            await drainTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogIdleConnectionDisposalFailed(ex, connection.BrokerId, connection.Host, connection.Port);
        }
    }

    internal List<ConnectionReapDiagnostic> GetConnectionReapDiagnosticsSnapshot()
    {
        lock (_connectionReapDiagnosticsLock)
        {
            var snapshot = new List<ConnectionReapDiagnostic>(_connectionReapEventCount);
            int startIndex = _connectionReapEventCount == MaxConnectionReapDiagnosticEvents
                ? _nextConnectionReapEventIndex
                : 0;

            for (int i = 0; i < _connectionReapEventCount; i++)
            {
                int index = (startIndex + i) % MaxConnectionReapDiagnosticEvents;
                snapshot.Add(_connectionReapEvents[index]!);
            }

            return snapshot;
        }
    }

    IReadOnlyList<ConnectionReapDiagnostic> IConnectionPoolDiagnostics.GetConnectionReapDiagnosticsSnapshot()
    {
        return GetConnectionReapDiagnosticsSnapshot();
    }

    int IConnectionPoolDiagnostics.GetMaxObservedBrokerThrottleTimeMs()
    {
        int maximum = 0;
        foreach (BrokerThrottleState state in _brokerThrottleStates.Values)
        {
            maximum = Math.Max(maximum, state.MaxObservedThrottleTimeMs);
        }

        foreach (BrokerThrottleState state in _bootstrapThrottleStates.Values)
        {
            maximum = Math.Max(maximum, state.MaxObservedThrottleTimeMs);
        }

        return maximum;
    }

    IReadOnlyList<BrokerConnectionStatus> IConnectionPoolStatusSource.GetBrokerConnectionStatus()
    {
        DateTimeOffset capturedAtUtc = DateTimeOffset.UtcNow;
        long capturedAtTimestampMs = _statusTimestampProvider();
        int[]? brokerIds = Volatile.Read(ref _brokerStatusSnapshot);
        var result = new List<BrokerConnectionStatus>(brokerIds?.Length ?? _brokers.Count);

        if (brokerIds is null)
        {
            foreach (BrokerInfo broker in _brokers.Values)
            {
                result.Add(CaptureBrokerConnectionStatus(
                    broker, capturedAtTimestampMs, capturedAtUtc));
            }
        }
        else
        {
            for (int i = 0; i < brokerIds.Length; i++)
            {
                if (_brokers.TryGetValue(brokerIds[i], out BrokerInfo broker))
                {
                    result.Add(CaptureBrokerConnectionStatus(
                        broker, capturedAtTimestampMs, capturedAtUtc));
                }
            }
        }

        result.Sort(static (left, right) => left.BrokerId.CompareTo(right.BrokerId));
        return result.AsReadOnly();
    }

    IReadOnlyList<BrokerConnectionStatus> IConnectionPoolStatusSource.GetEndpointConnectionStatus(
        IReadOnlyList<ConnectionStatusEndpoint> endpoints)
    {
        DateTimeOffset capturedAtUtc = DateTimeOffset.UtcNow;
        long capturedAtTimestampMs = _statusTimestampProvider();
        var result = new List<BrokerConnectionStatus>(endpoints.Count);
        for (int i = 0; i < endpoints.Count; i++)
        {
            ConnectionStatusEndpoint endpoint = endpoints[i];
            var endpointKey = new EndpointKey(endpoint.Host, endpoint.Port);
            var connections = default(ConnectionStatusAccumulator);
            if (_connectionsByEndpoint.TryGetValue(endpointKey, out IKafkaConnection? connection))
            {
                AccumulateConnectionStatus(connection, ref connections);
            }

            _endpointConnectionRuntimeStates.TryGetValue(endpointKey, out BrokerConnectionRuntimeState? runtimeState);
            AccumulateRuntimeState(runtimeState, ref connections);
            FailureInfo? lastFailure = runtimeState?.LastFailure;
            IReadOnlyList<ConnectionStatusEndpointAlias>? aliases = endpoint.ConnectionAliases;
            if (aliases is not null)
            {
                for (int aliasIndex = 0; aliasIndex < aliases.Count; aliasIndex++)
                {
                    ConnectionStatusEndpointAlias alias = aliases[aliasIndex];
                    var aliasKey = new EndpointKey(alias.Host, alias.Port);
                    if (aliasKey == endpointKey || AliasAlreadyVisited(aliases, aliasIndex, aliasKey))
                    {
                        continue;
                    }

                    if (_connectionsByEndpoint.TryGetValue(aliasKey, out connection))
                    {
                        AccumulateConnectionStatus(connection, ref connections);
                    }

                    _endpointConnectionRuntimeStates.TryGetValue(aliasKey, out BrokerConnectionRuntimeState? aliasRuntimeState);
                    AccumulateRuntimeState(aliasRuntimeState, ref connections);
                    lastFailure = GetLaterFailure(aliasRuntimeState?.LastFailure, lastFailure);
                }
            }

            result.Add(CreateBrokerConnectionStatus(
                new BrokerInfo(endpoint.NodeId, endpoint.Host, endpoint.Port),
                ref connections,
                capturedAtTimestampMs,
                capturedAtUtc,
                runtimeState,
                lastFailure));
        }

        result.Sort(static (left, right) => left.BrokerId.CompareTo(right.BrokerId));
        return result.AsReadOnly();
    }

    bool IConnectionPoolStatusSource.ContainsEndpointConnection(string host, int port)
    {
        return _connectionsByEndpoint.ContainsKey(new EndpointKey(host, port));
    }

    private static bool AliasAlreadyVisited(
        IReadOnlyList<ConnectionStatusEndpointAlias> aliases,
        int currentIndex,
        EndpointKey endpoint)
    {
        for (int i = 0; i < currentIndex; i++)
        {
            ConnectionStatusEndpointAlias alias = aliases[i];
            if (new EndpointKey(alias.Host, alias.Port) == endpoint)
            {
                return true;
            }
        }

        return false;
    }

    private static FailureInfo? GetLaterFailure(FailureInfo? candidate, FailureInfo? current)
    {
        if (candidate is null)
        {
            return current;
        }

        if (current is null)
        {
            return candidate;
        }

        return candidate.TimestampMs > current.TimestampMs ||
               (candidate.TimestampMs == current.TimestampMs && candidate.Sequence > current.Sequence)
            ? candidate
            : current;
    }

    void IConnectionPoolStatusSource.UpdateBrokerStatusSnapshot(int[] brokerIds)
    {
        Volatile.Write(ref _brokerStatusSnapshot, brokerIds);
    }

    private BrokerConnectionStatus CaptureBrokerConnectionStatus(
        BrokerInfo broker,
        long capturedAtTimestampMs,
        DateTimeOffset capturedAtUtc)
    {
        var connections = default(ConnectionStatusAccumulator);

        _connectionGroupsById.TryGetValue(broker.BrokerId, out IKafkaConnection[]? group);
        if (group is not null)
        {
            for (int i = 0; i < group.Length; i++)
            {
                IKafkaConnection groupedConnection = Volatile.Read(ref group[i]);
                if (groupedConnection is not null)
                {
                    AccumulateConnectionStatus(groupedConnection, ref connections);
                }
            }
        }

        if (_connectionsById.TryGetValue(broker.BrokerId, out IKafkaConnection? connection)
            && !ContainsReference(group, connection))
        {
            AccumulateConnectionStatus(connection, ref connections);
        }

        return CreateBrokerConnectionStatus(
            broker,
            ref connections,
            capturedAtTimestampMs,
            capturedAtUtc);
    }

    private BrokerConnectionStatus CreateBrokerConnectionStatus(
        BrokerInfo broker,
        ref ConnectionStatusAccumulator connections,
        long capturedAtTimestampMs,
        DateTimeOffset capturedAtUtc,
        BrokerConnectionRuntimeState? runtimeState = null,
        FailureInfo? lastFailure = null)
    {
        runtimeState ??= _brokerConnectionRuntimeStates.TryGetValue(broker.BrokerId, out BrokerConnectionRuntimeState? brokerRuntimeState)
            ? brokerRuntimeState
            : null;
        lastFailure ??= runtimeState?.LastFailure;
        AccumulateRuntimeState(runtimeState, ref connections);

        return new BrokerConnectionStatus
        {
            BrokerId = broker.BrokerId,
            Host = broker.Host,
            Port = broker.Port,
            State = connections.ConnectedCount == 0
                ? BrokerConnectionState.Disconnected
                : connections.ConnectedCount == connections.ConnectionCount
                    ? BrokerConnectionState.Connected
                    : BrokerConnectionState.PartiallyConnected,
            ConnectionCount = connections.ConnectionCount,
            ConnectedConnectionCount = connections.ConnectedCount,
            PendingRequestCount = connections.PendingRequestCount,
            LastSuccessfulRequestAtUtc = ToUtcTimestamp(
                connections.LastSuccessfulRequestTimestampMs, capturedAtTimestampMs, capturedAtUtc),
            LastConnectionStateChangeAtUtc = ToUtcTimestamp(
                connections.LastStateChangeTimestampMs, capturedAtTimestampMs, capturedAtUtc),
            LastErrorAtUtc = ToUtcTimestamp(
                lastFailure?.TimestampMs ?? 0, capturedAtTimestampMs, capturedAtUtc),
            LastError = lastFailure?.Error
        };
    }

    private static void AccumulateConnectionStatus(
        IKafkaConnection connection,
        ref ConnectionStatusAccumulator status)
    {
        status.ConnectionCount++;
        if (connection.IsConnected)
        {
            status.ConnectedCount++;
        }

        if (connection is IIdleTrackedKafkaConnection idleTracked)
        {
            status.PendingRequestCount += idleTracked.PendingRequestCount;
        }

        if (connection is not IKafkaConnectionStatusSource statusSource)
        {
            return;
        }

        status.LastSuccessfulRequestTimestampMs = Math.Max(
            status.LastSuccessfulRequestTimestampMs,
            statusSource.LastSuccessfulRequestTimestampMs);
        status.LastStateChangeTimestampMs = Math.Max(
            status.LastStateChangeTimestampMs,
            statusSource.LastConnectionStateChangeTimestampMs);
    }

    private static void AccumulateRuntimeState(
        BrokerConnectionRuntimeState? runtimeState,
        ref ConnectionStatusAccumulator status)
    {
        if (runtimeState is not null)
        {
            status.LastSuccessfulRequestTimestampMs = Math.Max(
                status.LastSuccessfulRequestTimestampMs,
                runtimeState.LastSuccessfulRequestTimestampMs);
            status.LastStateChangeTimestampMs = Math.Max(
                status.LastStateChangeTimestampMs,
                runtimeState.LastStateChangeTimestampMs);
        }
    }

    private struct ConnectionStatusAccumulator
    {
        public int ConnectionCount;
        public int ConnectedCount;
        public int PendingRequestCount;
        public long LastSuccessfulRequestTimestampMs;
        public long LastStateChangeTimestampMs;
    }

    private static bool ContainsReference(IKafkaConnection[]? connections, IKafkaConnection candidate)
    {
        if (connections is null)
        {
            return false;
        }

        for (int i = 0; i < connections.Length; i++)
        {
            if (ReferenceEquals(connections[i], candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset? ToUtcTimestamp(
        long timestampMs,
        long capturedAtTimestampMs,
        DateTimeOffset capturedAtUtc)
    {
        if (timestampMs <= 0)
        {
            return null;
        }

        long elapsedMs = Math.Max(capturedAtTimestampMs - timestampMs, 0);
        return capturedAtUtc - TimeSpan.FromMilliseconds(elapsedMs);
    }

    private void RecordConnectionReapDiagnostic(int brokerId, int connectionIndex, long idleDurationMs)
    {
        lock (_connectionReapDiagnosticsLock)
        {
            _connectionReapEvents[_nextConnectionReapEventIndex] = new ConnectionReapDiagnostic
            {
                OccurredAtUtc = DateTimeOffset.UtcNow,
                BrokerId = brokerId,
                ConnectionIndex = connectionIndex,
                IdleDurationMs = idleDurationMs,
                IsBootstrapConnection = brokerId < 0
            };
            _nextConnectionReapEventIndex =
                (_nextConnectionReapEventIndex + 1) % MaxConnectionReapDiagnosticEvents;
            if (_connectionReapEventCount < MaxConnectionReapDiagnosticEvents)
            {
                _connectionReapEventCount++;
            }
        }
    }

    private static int CountConnected(IKafkaConnection[] group)
    {
        int count = 0;
        foreach (IKafkaConnection connection in group)
        {
            if (connection is not null && connection.IsConnected)
            {
                count++;
            }
        }

        return count;
    }

    private static bool HasPendingRequests(IKafkaConnection[] group)
    {
        foreach (IKafkaConnection connection in group)
        {
            if (connection is IIdleTrackedKafkaConnection { PendingRequestCount: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRemoveExact<TKey, TValue>(
        ConcurrentDictionary<TKey, TValue> dictionary,
        TKey key,
        TValue value)
        where TKey : notnull
    {
        return ((ICollection<KeyValuePair<TKey, TValue>>)dictionary).Remove(new KeyValuePair<TKey, TValue>(key, value));
    }

    private void RetireBrokerConnections(int brokerId, BrokerInfo previous)
    {
        if (_connectionsById.TryGetValue(brokerId, out IKafkaConnection? connection)
            && ConnectionMatchesBroker(connection, previous)
            && TryRemoveExact(_connectionsById, brokerId, connection))
        {
            TryRemoveExact(
                _connectionsByEndpoint,
                new EndpointKey(connection.Host, connection.Port),
                connection);
            PreserveSuccessfulRequest(connection, brokerId);
            RetireConnection(connection);
        }

        if (!_connectionGroupsById.TryGetValue(brokerId, out IKafkaConnection[]? group)
            || !ConnectionGroupMatchesBroker(group, previous)
            || !TryRemoveExact(_connectionGroupsById, brokerId, group))
        {
            return;
        }

        for (int i = 0; i < group.Length; i++)
        {
            _connectionReplacementLocks.TryRemove((brokerId, i), out _);
        }

        _groupCreationLocks.TryRemove(brokerId, out _);

        foreach (IKafkaConnection groupedConnection in group)
        {
            if (groupedConnection is not null)
            {
                PreserveSuccessfulRequest(groupedConnection, brokerId);
                RetireConnection(groupedConnection);
            }
        }
    }

    private void PreserveSuccessfulRequest(IKafkaConnection connection, int brokerId)
    {
        PreserveSuccessfulRequest(connection, GetBrokerConnectionRuntimeState(brokerId));
    }

    private static void PreserveSuccessfulRequest(
        IKafkaConnection connection,
        BrokerConnectionRuntimeState runtimeState)
    {
        if (connection is IKafkaConnectionStatusSource statusSource)
        {
            runtimeState.RecordSuccessfulRequest(statusSource.LastSuccessfulRequestTimestampMs);
        }
    }

    private static bool BrokerEndpointsEqual(BrokerInfo left, BrokerInfo right)
    {
        return left.Port == right.Port
        && StringComparer.OrdinalIgnoreCase.Equals(left.Host, right.Host);
    }

    /// <summary>
    /// Publishes a finished singleton setup by broker ID. Setups for one endpoint are serialized
    /// by the creation lock, so another entry can only be a sibling that set up a different
    /// endpoint after the broker moved; the one matching the current registration wins and the
    /// other retires itself from its own post-publish check.
    /// </summary>
    private void PublishConnectionById(int brokerId, IKafkaConnection connection)
    {
        while (!_connectionsById.TryAdd(brokerId, connection))
        {
            if (!_connectionsById.TryGetValue(brokerId, out IKafkaConnection? existing))
            {
                continue;
            }

            if (existing.IsConnected
                && _brokers.TryGetValue(brokerId, out BrokerInfo registered)
                && ConnectionMatchesBroker(existing, registered))
            {
                return;
            }

            if (_connectionsById.TryUpdate(brokerId, connection, existing))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Retires exactly <paramref name="connection"/> after its own post-publish check found the
    /// broker moved. Removal is exact, so a <see cref="RegisterBroker"/> scan that already took
    /// it leaves nothing to do here, and a sibling's entry for the current endpoint is untouched.
    /// </summary>
    private void RetirePublishedConnection(int brokerId, EndpointKey endpoint, IKafkaConnection connection)
    {
        bool removedById = brokerId >= 0 && TryRemoveExact(_connectionsById, brokerId, connection);
        bool removedByEndpoint = TryRemoveExact(_connectionsByEndpoint, endpoint, connection);
        if (removedById || removedByEndpoint)
        {
            RetireConnection(connection);
        }
    }

    /// <summary>
    /// Runs after a finished group setup has been published. <see cref="RegisterBroker"/>
    /// updates the registration and then retires what is published; a publish that lands after
    /// that scan is found only here. Publishing before reading the registration on this side,
    /// and updating it before scanning on that side, guarantees that at least one side sees the
    /// other; group publishes are conditional and retirement removes exact entries, so the scan
    /// and this check never retire different groups.
    /// </summary>
    private void ThrowIfBrokerMovedAfterPublish(int brokerId, string host, int port)
    {
        if (!HasBrokerEndpointChanged(brokerId, host, port, out BrokerInfo current))
        {
            return;
        }

        RetireBrokerConnections(brokerId, new BrokerInfo(brokerId, host, port));
        throw new BrokerEndpointChangedException(brokerId, host, port, current.Host, current.Port);
    }

    /// <summary>
    /// A conditional group publish lost to a sibling. Setups for one endpoint are serialized by
    /// the group lock, so the sibling set up another endpoint after the broker moved.
    /// </summary>
    private KafkaException CreateGroupPublishLostException(int brokerId, string host, int port)
    {
        if (HasBrokerEndpointChanged(brokerId, host, port, out BrokerInfo current))
        {
            return new BrokerEndpointChangedException(brokerId, host, port, current.Host, current.Port);
        }

        return new KafkaException(
            ErrorCode.NetworkException,
            $"Connection group for broker {brokerId} was replaced while it was being set up");
    }

    /// <summary>
    /// True when <paramref name="connection"/> is a bootstrap connection while the handshake for
    /// <paramref name="brokerId"/> would carry the KIP-1242 identity. Without a known identity,
    /// reuse is unchanged. Broker connections stay shared when several broker IDs advertise one
    /// endpoint (a proxy or load balancer); retiring them would churn sockets on every lookup.
    /// </summary>
    private bool SkipsExpectedBrokerIdentity(IKafkaConnection connection, int brokerId)
    {
        return brokerId >= 0
        && connection.BrokerId < 0
        && _metadataClusterIdentity.GetExpectedBrokerIdentity(brokerId) is not null;
    }

    private bool HasBrokerEndpointChanged(int brokerId, string host, int port, out BrokerInfo current)
    {
        current = default;
        if (brokerId < 0 || !_brokers.TryGetValue(brokerId, out current))
        {
            return false;
        }

        return current.Port != port || !StringComparer.OrdinalIgnoreCase.Equals(current.Host, host);
    }

    private static bool ConnectionMatchesBroker(IKafkaConnection connection, BrokerInfo brokerInfo)
    {
        return connection.Port == brokerInfo.Port
        && StringComparer.OrdinalIgnoreCase.Equals(connection.Host, brokerInfo.Host);
    }

    private static bool ConnectionGroupMatchesBroker(IKafkaConnection[] group, BrokerInfo brokerInfo)
    {
        foreach (IKafkaConnection connection in group)
        {
            if (connection is not null && ConnectionMatchesBroker(connection, brokerInfo))
            {
                return true;
            }
        }

        return false;
    }

    private void RetireConnection(IKafkaConnection connection)
    {
        BeginConnectionRetirement(connection);
        TrackConnectionDisposal(DrainRetiredConnectionAsync(connection));
    }

    private void TrackConnectionDisposal(Task disposalTask)
    {
        _retiredConnectionDisposalTasks.TryAdd(disposalTask, 0);
        _ = disposalTask.ContinueWith(
            static (task, state) => ((ConnectionPool)state!).ObserveRetiredConnectionDisposal(task),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task DrainRetiredConnectionAsync(IKafkaConnection connection)
    {
        try
        {
            await RetiredConnectionDisposer
                .DrainAndDisposeAsync(connection, _disposeCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogIdleConnectionDisposalFailed(ex, connection.BrokerId, connection.Host, connection.Port);
            }
        }
        catch (Exception ex)
        {
            LogIdleConnectionDisposalFailed(ex, connection.BrokerId, connection.Host, connection.Port);
        }
    }

    private void ObserveRetiredConnectionDisposal(Task task)
    {
        _retiredConnectionDisposalTasks.TryRemove(task, out _);
        _ = task.Exception;
    }

    private static void BeginConnectionRetirement(IKafkaConnection connection)
    {
        if (connection is IRetirableKafkaConnection retirableConnection)
        {
            retirableConnection.BeginRetirement();
        }
    }

    private static IKafkaConnection MarkConnectionAcquired(IKafkaConnection connection)
    {
        if (connection is IIdleTrackedKafkaConnection idleState)
        {
            idleState.Touch();
        }

        return connection;
    }

    /// <summary>
    /// Starts the idle reaper on the first connection attempt, not in the constructor. A client
    /// constructor can throw after it creates its pool, and then nothing disposes the pool. The
    /// running timer would keep the pool alive.
    /// </summary>
    private void EnsureIdleConnectionReaperStarted()
    {
        if (!_idleReaperEnabled || Volatile.Read(ref _idleReaperTask) is not null)
        {
            return;
        }

        lock (_idleReaperLock)
        {
            // DisposeAsync sets _disposed before it takes this lock, so a reaper is either
            // visible to DisposeAsync or never started.
            if (_idleReaperTask is not null || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // The reaper outlives the request that opens the first connection. Do not retain
            // that request's AsyncLocal values, such as its Activity.
            AsyncFlowControl? flowControl = ExecutionContext.IsFlowSuppressed()
                ? null
                : ExecutionContext.SuppressFlow();
            try
            {
                _idleReaperCts = new CancellationTokenSource();
                Volatile.Write(ref _idleReaperTask, RunIdleConnectionReaperAsync(_idleReaperCts.Token));
            }
            finally
            {
                flowControl?.Undo();
            }
        }
    }

    private async Task RunIdleConnectionReaperAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(GetIdleReaperInterval(_connectionOptions.ConnectionsMaxIdleMs));
            using CancellationTokenRegistration cancellationRegistration = cancellationToken.UnsafeRegister(
                static state => ((PeriodicTimer)state!).Dispose(),
                timer);

            while (await timer.WaitForNextTickAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await ReapIdleConnectionsAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogIdleConnectionReaperFailed(ex);
        }
    }

    private static TimeSpan GetIdleReaperInterval(int connectionsMaxIdleMs)
    {
        return TimeSpan.FromMilliseconds(Math.Clamp(connectionsMaxIdleMs / 2, 1000, 60000));
    }

    public async ValueTask RemoveConnectionAsync(int brokerId)
    {
        if (_connectionsById.TryRemove(brokerId, out IKafkaConnection? connection))
        {
            BrokerConnectionRuntimeState runtimeState = GetBrokerConnectionRuntimeState(brokerId);
            PreserveSuccessfulRequest(connection, runtimeState);
            runtimeState.RecordStateChange();
            var endpoint = new EndpointKey(connection.Host, connection.Port);
            if (_connectionsByEndpoint.TryRemove(endpoint, out IKafkaConnection? endpointConnection))
            {
                BrokerConnectionRuntimeState endpointRuntimeState = GetEndpointConnectionRuntimeState(endpoint);
                PreserveSuccessfulRequest(endpointConnection, endpointRuntimeState);
                endpointRuntimeState.RecordStateChange();
            }
            // Not disposed: a concurrent setup may still hold it (see CloseAllAsync).
            _connectionCreationLocks.TryRemove(endpoint, out _);
            await connection.DisposeAsync().ConfigureAwait(false);
            LogRemovedConnection(brokerId);
        }

        if (_connectionGroupsById.TryRemove(brokerId, out IKafkaConnection[]? group))
        {
            BrokerConnectionRuntimeState runtimeState = GetBrokerConnectionRuntimeState(brokerId);
            for (int i = 0; i < group.Length; i++)
            {
                if (group[i] is not null)
                {
                    PreserveSuccessfulRequest(group[i], runtimeState);
                }
            }

            runtimeState.RecordStateChange();

            // Iterate the group's actual size: adaptive scaling can grow a group beyond
            // the configured ConnectionsPerBroker.
            for (int i = 0; i < group.Length; i++)
            {
                // Intentionally not disposed: a concurrent ReplaceConnectionInGroupAsync
                // may be holding or waiting on it (see CloseAllAsync).
                _connectionReplacementLocks.TryRemove((brokerId, i), out _);
            }

            // Same reasoning: a concurrent CreateConnectionGroupAsync may hold a reference.
            _groupCreationLocks.TryRemove(brokerId, out _);

            foreach (IKafkaConnection conn in group)
            {
                if (conn is not null)
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                }
            }

            LogRemovedConnection(brokerId);
        }
    }

    public async ValueTask CloseAllAsync()
    {
        await _disposeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            LogClosingAllConnections();

            foreach ((int brokerId, IKafkaConnection? connection) in _connectionsById)
            {
                BrokerConnectionRuntimeState runtimeState = GetBrokerConnectionRuntimeState(brokerId);
                PreserveSuccessfulRequest(connection, runtimeState);
                runtimeState.RecordStateChange();
            }

            var tasks = new List<ValueTask>();

            // Close single connections (the GetConnectionAsync path when
            // _connectionsPerBroker == 1). A pool configured for one connection can hold
            // BOTH a single connection and a connection group for the same broker once
            // adaptive scaling creates a group — both collections are disposed below.
            foreach ((EndpointKey endpoint, IKafkaConnection? connection) in _connectionsByEndpoint)
            {
                BrokerConnectionRuntimeState runtimeState = GetEndpointConnectionRuntimeState(endpoint);
                PreserveSuccessfulRequest(connection, runtimeState);
                runtimeState.RecordStateChange();
                tasks.Add(connection.DisposeAsync());
            }

            // Close connection groups (used when _connectionsPerBroker > 1)
            foreach ((int brokerId, IKafkaConnection[]? connectionGroup) in _connectionGroupsById)
            {
                BrokerConnectionRuntimeState runtimeState = GetBrokerConnectionRuntimeState(brokerId);
                bool recordStateChange = !_connectionsById.ContainsKey(brokerId);

                foreach (IKafkaConnection connection in connectionGroup)
                {
                    if (connection is not null)
                    {
                        PreserveSuccessfulRequest(connection, runtimeState);
                        tasks.Add(connection.DisposeAsync());
                    }
                }

                if (recordStateChange)
                {
                    runtimeState.RecordStateChange();
                }
            }

            LogDisposingConnections(tasks.Count);

            // Dispose all connections concurrently with a single overall timeout.
            // Connection.DisposeAsync() was already kicked off above; this just awaits completion.
            // Using Task.WhenAll with one timeout prevents chaining: N connections complete in
            // max(individual) time rather than sum(individual) time.
            if (tasks.Count > 0)
            {
                Task? disposals = null;
                try
                {
                    var allTasks = new Task[tasks.Count];
                    for (int i = 0; i < tasks.Count; i++)
                    {
                        allTasks[i] = tasks[i].AsTask();
                    }

                    disposals = Task.WhenAll(allTasks);
                    await disposals
                        .WaitAsync(_connectionOptions.ConnectionTimeout)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Late disposal failures have no other observer once the wait gives up.
                    TaskFaultObserver.ObserveFault(disposals!);
                    LogConnectionDisposalExceededTimeout(_connectionOptions.ConnectionTimeout.TotalMilliseconds);
                }
                catch (Exception ex)
                {
                    LogErrorDuringConnectionDisposal(ex);
                }
            }

            foreach (ReconnectBackoffState state in _reconnectBackoffs.Values)
            {
                state.MarkRemoved();
            }

            // The setup locks are dropped, not disposed: a setup already in flight still holds its
            // lock and releases it on the way out, and disposing it underneath would turn that
            // release into an ObjectDisposedException over the setup's own outcome. A
            // SemaphoreSlim only owns a wait handle when AvailableWaitHandle was read, which the
            // pool never does.
            _connectionsByEndpoint.Clear();
            _connectionsById.Clear();
            _connectionGroupsById.Clear();
            _reconnectBackoffs.Clear();
            _connectionSetupTimeouts.Clear();
            _connectionCreationLocks.Clear();
            _connectionReplacementLocks.Clear();
            _groupCreationLocks.Clear();

            LogAllConnectionsClosed();
        }
        finally
        {
            _disposeLock.Release();
        }
    }

    /// <summary>
    /// Reports this pool's broker connectivity to <paramref name="listener"/>. Called once by the
    /// client that owns the pool, before it opens any connection; the pool disposes the returned
    /// notifier, which the client also uses to report fatal errors.
    /// </summary>
    internal ClientStateNotifier AttachClientStateListener(IClientStateListener listener)
    {
        if (Volatile.Read(ref _clientStateNotifier) is not null)
        {
            throw new InvalidOperationException("A client state listener is already attached to this connection pool.");
        }

        var notifier = new ClientStateNotifier(
            listener,
            _loggerFactory?.CreateLogger<ClientStateNotifier>(),
            isCurrentAddress: IsCurrentBrokerAddress);
        Volatile.Write(ref _clientStateNotifier, notifier);
        return notifier;
    }

    /// <summary>
    /// Whether <paramref name="host"/>:<paramref name="port"/> is the address registered for the
    /// broker, or the broker is not registered. A connection or attempt at any other address belongs
    /// to an address the broker moved away from.
    /// </summary>
    private bool IsCurrentBrokerAddress(int brokerId, string host, int port)
    {
        return !_brokers.TryGetValue(brokerId, out BrokerInfo broker)
            || (broker.Port == port && StringComparer.OrdinalIgnoreCase.Equals(broker.Host, host));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Connections this disposal closes are not state changes the listener should see.
        ClientStateNotifier? clientStateNotifier = Volatile.Read(ref _clientStateNotifier);
        clientStateNotifier?.Stop();
        _disposeCts.Cancel();
        CancellationTokenSource? idleReaperCts;
        Task? idleReaperTask;
        lock (_idleReaperLock)
        {
            idleReaperCts = _idleReaperCts;
            idleReaperTask = _idleReaperTask;
        }

        idleReaperCts?.Cancel();
        if (idleReaperTask is not null)
        {
            await idleReaperTask.ConfigureAwait(false);
        }

        idleReaperCts?.Dispose();

        await CloseAllAsync().ConfigureAwait(false);

        Task[] retiredConnectionDisposals = _retiredConnectionDisposalTasks.Keys.ToArray();
        if (retiredConnectionDisposals.Length > 0)
        {
            await Task.WhenAll(retiredConnectionDisposals).ConfigureAwait(false);
        }

        _sharedOAuthBearerTokenProvider?.Dispose();
        if (clientStateNotifier is not null)
        {
            await clientStateNotifier.DisposeAsync().ConfigureAwait(false);
        }

        _disposeCts.Dispose();
        _disposeLock.Dispose();
        // _scaleLock is not disposed, for the same reason as the setup locks in CloseAllAsync: a
        // scale-up or slot replacement still in flight holds it and releases it on the way out.
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Debug, Message = "Registered broker {BrokerId} at {Host}:{Port}")]
    private partial void LogRegisteredBroker(int brokerId, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Created connection group with {Count} connections to broker {BrokerId}")]
    private partial void LogCreatedConnectionGroup(int count, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Created connection {Index} to broker {BrokerId} at {Host}:{Port}")]
    private partial void LogCreatedConnectionForGroup(int index, int brokerId, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Created connection to broker {BrokerId} at {Host}:{Port}")]
    private partial void LogCreatedConnection(int brokerId, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Removed connection to broker {BrokerId}")]
    private partial void LogRemovedConnection(int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing all connections")]
    private partial void LogClosingAllConnections();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing {Count} connections with graceful timeout")]
    private partial void LogDisposingConnections(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connection disposal exceeded timeout ({Timeout}ms), forcing shutdown")]
    private partial void LogConnectionDisposalExceededTimeout(double timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connection disposal timed out ({Timeout}ms), forcing shutdown")]
    private partial void LogConnectionDisposalTimedOut(double timeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error during connection disposal")]
    private partial void LogErrorDuringConnectionDisposal(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "All connections closed")]
    private partial void LogAllConnectionsClosed();

    [LoggerMessage(Level = LogLevel.Trace, Message = "Connection acquired for broker {BrokerId}")]
    private partial void LogConnectionAcquired(int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replacing connection {Index} for broker {BrokerId}")]
    private partial void LogConnectionReplacement(int brokerId, int index);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Scaled connection group from {OldCount} to {NewCount} connections for broker {BrokerId}")]
    private partial void LogScaledConnectionGroup(int oldCount, int newCount, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Shrunk connection group from {OldCount} to {NewCount} connections for broker {BrokerId}")]
    private partial void LogShrunkConnectionGroup(int oldCount, int newCount, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Waiting {DelayMs}ms before reconnecting to broker {BrokerId} at {Host}:{Port} after {FailureCount} failed attempt(s)")]
    private partial void LogReconnectBackoffDelay(double delayMs, int brokerId, string host, int port, int failureCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Scheduled reconnect backoff of {DelayMs}ms for broker {BrokerId} at {Host}:{Port} after {FailureCount} failed attempt(s)")]
    private partial void LogReconnectBackoffScheduled(double delayMs, int brokerId, string host, int port, int failureCount);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Reset reconnect backoff for broker {BrokerId} at {Host}:{Port}")]
    private partial void LogReconnectBackoffReset(int brokerId, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reaped idle connection to broker {BrokerId} at {Host}:{Port} after {IdleMs}ms")]
    private partial void LogReapedIdleConnection(int brokerId, string host, int port, long idleMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idle connection reaper failed")]
    private partial void LogIdleConnectionReaperFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to dispose idle connection to broker {BrokerId} at {Host}:{Port}")]
    private partial void LogIdleConnectionDisposalFailed(Exception ex, int brokerId, string host, int port);

    #endregion

    private sealed class ReconnectBackoffState
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim AttemptGate = new(1, 1);
        public int FailureCount;
        public long NextAttemptTimestamp;
        private int _activeUsers;
        private int _removed;
        private int _disposed;

        public bool TryAddRef()
        {
            while (true)
            {
                if (Volatile.Read(ref _removed) != 0)
                {
                    return false;
                }

                int activeUsers = Volatile.Read(ref _activeUsers);
                if (Interlocked.CompareExchange(ref _activeUsers, activeUsers + 1, activeUsers) != activeUsers)
                {
                    continue;
                }

                if (Volatile.Read(ref _removed) == 0)
                {
                    return true;
                }

                ReleaseRef();
                return false;
            }
        }

        public void ReleaseRef()
        {
            Interlocked.Decrement(ref _activeUsers);
            TryDispose();
        }

        public void MarkRemoved()
        {
            Volatile.Write(ref _removed, 1);
            TryDispose();
        }

        private void TryDispose()
        {
            if (Volatile.Read(ref _removed) == 0 || Volatile.Read(ref _activeUsers) != 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                AttemptGate.Dispose();
            }
        }
    }

    private sealed class ConnectionSetupTimeoutState
    {
        public readonly object Sync = new();
        public int FailureCount;
    }

    private sealed class BrokerConnectionRuntimeState(
        Func<long> timestampProvider,
        bool recordInitialState)
    {
        private readonly Func<long> _timestampProvider = timestampProvider;
        private long _lastStateChangeTimestampMs = recordInitialState ? timestampProvider() : 0;
        private long _lastSuccessfulRequestTimestampMs;
        private FailureInfo? _lastFailure;

        public long LastStateChangeTimestampMs => Volatile.Read(ref _lastStateChangeTimestampMs);
        public long LastSuccessfulRequestTimestampMs => Volatile.Read(ref _lastSuccessfulRequestTimestampMs);
        public FailureInfo? LastFailure => Volatile.Read(ref _lastFailure);

        public void RecordStateChange()
        {
            RecordStateChange(_timestampProvider());
        }

        public void RecordSuccessfulRequest(long timestampMs)
        {
            long current = Volatile.Read(ref _lastSuccessfulRequestTimestampMs);
            while (timestampMs > current)
            {
                long observed = Interlocked.CompareExchange(
                    ref _lastSuccessfulRequestTimestampMs,
                    timestampMs,
                    current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }

        public void RecordStateChange(long timestampMs)
        {
            long current = Volatile.Read(ref _lastStateChangeTimestampMs);
            while (timestampMs > current)
            {
                long observed = Interlocked.CompareExchange(
                    ref _lastStateChangeTimestampMs,
                    timestampMs,
                    current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }

        public void RecordFailure(string error, long sequence)
        {
            var failure = new FailureInfo(error, _timestampProvider(), sequence);
            FailureInfo? current = Volatile.Read(ref _lastFailure);
            while (current is null || sequence > current.Sequence)
            {
                FailureInfo? observed = Interlocked.CompareExchange(ref _lastFailure, failure, current);
                if (ReferenceEquals(observed, current))
                {
                    return;
                }

                current = observed;
            }
        }
    }

    private sealed record FailureInfo(string Error, long TimestampMs, long Sequence);

    private readonly record struct EndpointKey(string Host, int Port);

    private readonly record struct ConnectionSetupKey(int BrokerId, string Host, int Port);

    private readonly record struct BrokerInfo(int BrokerId, string Host, int Port);

    private readonly record struct IdleConnectionDisposalResult(bool Reaped, bool CanRestore);
}
