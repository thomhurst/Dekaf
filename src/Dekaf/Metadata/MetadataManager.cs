using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Metadata;

/// <summary>
/// Manages cluster metadata with automatic refresh.
/// </summary>
public sealed partial class MetadataManager : IAsyncDisposable
{
    private readonly IConnectionPool _connectionPool;
    private IConnectionPool? _additionalBrokerRegistrationTarget;
    private readonly MetadataOptions _options;
    private readonly ILogger _logger;
    private Func<IEnumerable<string>?>? _getConsumerTopics;
    private readonly ClusterMetadata _metadata = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly List<(string Host, int Port)> _bootstrapEndpoints;
    private List<(int BrokerId, string Host, int Port)>? _cachedEndpoints;
    private int _cachedBrokerHash;
    private readonly object _endpointCacheLock = new();
    // The endpoint that answered the last successful refresh. Refreshes run under _refreshLock,
    // so only one writer; the reference is published whole.
    private volatile RespondingEndpoint? _lastRespondingEndpoint;

    private volatile short _metadataApiVersion = -1;
    private readonly ConcurrentDictionary<ApiKey, (short MinVersion, short MaxVersion)> _brokerApiVersions = new();
    private readonly ConcurrentDictionary<(ApiKey, short, short), short> _negotiatedVersionCache = new();
    private readonly object _finalizedFeatureLock = new();
    private FinalizedFeatureSnapshot? _finalizedFeatures;
    private string? _finalizedFeatureClusterId;
    private string? _trustedMetadataClusterId;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private volatile bool _initialized;
    private volatile bool _hasSuccessfulRefresh;
    private int _initializationAttempt;
    private int _disposed;
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly object _backgroundRefreshGate = new();
    private CancellationTokenSource? _backgroundRefreshCts;
    private Task? _backgroundRefreshTask;

    private readonly ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>> _pendingTopicFetches = new();

    // Async counterpart of _pendingTopicFetches: every GetTopicMetadataAsync caller waiting on the
    // same uncached topic shares one fetch. Unlike the sync path the fetch is reference counted,
    // so it stops when its last waiter gives up instead of probing an unreachable cluster or a
    // topic that does not exist until disposal.
    private readonly object _sharedTopicFetchLock = new();
    private readonly Dictionary<string, SharedTopicFetch> _sharedTopicFetches = new(StringComparer.Ordinal);

    /// <summary>
    /// What the last metadata attempt of a <see cref="SharedTopicFetch"/> found. Immutable except for
    /// <see cref="Superseded"/>, which completes when the next attempt's report replaces this one.
    /// </summary>
    private sealed class TopicFetchReport(Exception? failure, int attempt, long missingSinceMs, long reportedAtMs)
    {
        /// <summary>
        /// The failure being retried: a transport failure, or a <see cref="MissingTopicException"/>
        /// when a broker answered that the topic does not exist. Null for any other answer.
        /// </summary>
        public Exception? Failure
        {
            get;
        } = failure;

        /// <summary>The attempt this reports, as numbered by <see cref="SharedTopicFetch.AttemptsStarted"/>.</summary>
        public int Attempt
        {
            get;
        } = attempt;

        /// <summary>
        /// When the current unbroken run of missing answers began. Only meaningful while
        /// <see cref="Failure"/> is a <see cref="MissingTopicException"/>.
        /// </summary>
        public long MissingSinceMs
        {
            get;
        } = missingSinceMs;

        public long ReportedAtMs
        {
            get;
        } = reportedAtMs;

        public TaskCompletionSource Superseded
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class SharedTopicFetch(CancellationTokenSource cancellation)
    {
        private TopicFetchReport _lastReport = new(failure: null, attempt: 0, missingSinceMs: 0, reportedAtMs: 0);
        private int _attemptsStarted;
        private long _attemptStartedAtMs;

        public CancellationTokenSource Cancellation
        {
            get;
        } = cancellation;

        public TaskCompletionSource<TopicInfo?> Completion
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Guarded by _sharedTopicFetchLock.
        public int Waiters;

        // Guarded by _sharedTopicFetchLock. Dispose must not run while Cancel does, and the
        // fetch can finish while its last waiter is still inside Cancel. These hand the source
        // to whichever of the two is done last; see DisposeWhenUnused.
        public bool Abandoned;
        public bool CancelReturned;
        public bool Finished;

        /// <summary>What the fetch is currently retrying, for a waiter whose budget ends first.</summary>
        public TopicFetchReport LastReport => Volatile.Read(ref _lastReport);

        /// <summary>
        /// Number of attempts started so far. A waiter that joins at this count knows that only
        /// attempts with a higher number asked the brokers after it joined. A clock cannot decide
        /// that: events in the same tick are unordered, and an answer can be in flight.
        /// </summary>
        public int AttemptsStarted => Volatile.Read(ref _attemptsStarted);

        /// <summary>
        /// The failure that explains why a waiter's budget ended now, or null when the last answer
        /// no longer does (see <see cref="MetadataManager.ExplainExpiredWait"/>).
        /// </summary>
        public Exception? ExplainExpiredWait()
        {
            // The report is read first: an attempt that finishes in between still counts as pending,
            // never as answered by the older report.
            TopicFetchReport report = LastReport;
            return MetadataManager.ExplainExpiredWait(
                report.Failure,
                AttemptsStarted > report.Attempt ? Volatile.Read(ref _attemptStartedAtMs) : null);
        }

        /// <summary>Marks the start of an attempt, before its request is sent. Only the fetch itself calls this.</summary>
        public void BeginAttempt(long startedAtMs)
        {
            Volatile.Write(ref _attemptStartedAtMs, startedAtMs);
            Interlocked.Increment(ref _attemptsStarted);
        }

        /// <summary>Publishes an attempt's outcome. Only the fetch itself calls this.</summary>
        public void Report(Exception? failure)
        {
            TopicFetchReport previous = _lastReport;
            long now = MonotonicClock.GetMilliseconds();
            long missingSinceMs = previous.Failure is MissingTopicException ? previous.MissingSinceMs : now;
            Volatile.Write(ref _lastReport, new TopicFetchReport(failure, _attemptsStarted, missingSinceMs, now));
            previous.Superseded.TrySetResult();
        }
    }

    private const int BootstrapWarningAttempt = 6;
    private const int UnansweredRequestMs = 1_000;

    // Rebootstrap runs inside a metadata refresh that callers are waiting on, so each host's
    // lookup is capped independently of the initial BootstrapResolveTimeoutMs budget.
    private static readonly TimeSpan s_rebootstrapDnsTimeout = TimeSpan.FromSeconds(5);

    // Rebootstrap recovery state
    private readonly List<string> _originalBootstrapHostnames;
    private long _allBrokersUnavailableSince;

    /// <summary>
    /// Optional callbacks invoked after each successful metadata refresh with the discovered broker count.
    /// Used by producers to re-ratchet shared pool sizes once the real cluster size is known.
    /// </summary>
    private readonly object _brokerCountDiscoveredLock = new();
    private Action<int>? _brokerCountDiscoveredCallbacks;

    internal IDisposable AddBrokerCountDiscoveredCallback(Action<int> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        lock (_brokerCountDiscoveredLock)
        {
            _brokerCountDiscoveredCallbacks += callback;
        }

        return new BrokerCountDiscoveredCallbackRegistration(this, callback);
    }

    internal int BrokerCountDiscoveredCallbackCount
    {
        get
        {
            lock (_brokerCountDiscoveredLock)
            {
                return _brokerCountDiscoveredCallbacks?.GetInvocationList().Length ?? 0;
            }
        }
    }

    internal void NotifyBrokerCountDiscovered(int brokerCount)
    {
        Action<int>? callbacks;
        lock (_brokerCountDiscoveredLock)
        {
            callbacks = _brokerCountDiscoveredCallbacks;
        }

        callbacks?.Invoke(brokerCount);
    }

    private sealed class BrokerCountDiscoveredCallbackRegistration(
        MetadataManager metadataManager,
        Action<int> callback) : IDisposable
    {
        private Action<int>? _callback = callback;

        public void Dispose()
        {
            lock (metadataManager._brokerCountDiscoveredLock)
            {
                if (_callback is null)
                {
                    return;
                }

                metadataManager._brokerCountDiscoveredCallbacks -= _callback;
                _callback = null;
            }
        }
    }

    internal void SetConsumerTopicProvider(Func<IEnumerable<string>?> getTopics)
    {
        _getConsumerTopics = getTopics;
    }

    internal OffsetTopicIdRequestMap CreateConsumerOffsetTopicIdMap(IReadOnlyCollection<string> topics, ref string[]? retainedTopics)
    {
        if ((_getConsumerTopics is not null || SharedTopics is not null) && retainedTopics is null)
        {
            // Fetch recovery releases its lock and another operation can reuse the pooled groups.
            // Keep the names stable through backoff while each attempt captures fresh identities.
            retainedTopics = topics.ToArray();
            _metadata.RetainOffsetTopics(retainedTopics);
        }

        return new OffsetTopicIdRequestMap(_metadata, topics.Count);
    }

    internal static IEnumerable<string> GetConsumerTopics(
        IReadOnlyCollection<string> subscription, IReadOnlyCollection<TopicPartition> assignment)
    {
        if (assignment.Count == 0)
        {
            return subscription;
        }

        var topics = new HashSet<string>(subscription, StringComparer.Ordinal);
        foreach (TopicPartition partition in assignment)
        {
            topics.Add(partition.Topic);
        }

        return topics;
    }

    internal SharedTopicInterests? SharedTopics
    {
        get; init;
    }

    internal bool HasScopedAdminRouting => RefreshBrokersOnly || SharedTopics is not null;

    internal MetadataOptions Options => _options;

    // A standalone admin client looks up topic metadata in the operation that needs it.
    internal bool RefreshBrokersOnly
    {
        get; init;
    }

    internal int? ProducerTopicIdleMs
    {
        get
        {
            return _metadata.ProducerTopicIdleMs;
        }
        init
        {
            _metadata.ProducerTopicIdleMs = value;
        }
    }

    internal Func<string, TopicInfo?, bool>? HasPendingDelivery
    {
        get; set;
    }

    public MetadataManager(
        IConnectionPool connectionPool,
        IEnumerable<string> bootstrapServers,
        MetadataOptions? options = null,
        ILogger<MetadataManager>? logger = null)
    {
        options?.ValidateRefreshInterval();
        _connectionPool = connectionPool;
        _options = options ?? new MetadataOptions();
        if (connectionPool is IConnectionPoolDnsRouting { ResolveDnsThroughProxy: true })
        {
            _options = _options.WithProxyDnsResolution(true);
        }

        ConfigureMetadataClusterCheck(_connectionPool);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.BootstrapResolveTimeoutMs);
        ExponentialRetryBackoff.Validate(_options.RetryBackoffMs, _options.RetryBackoffMaxMs);
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MetadataManager>.Instance;
        if (connectionPool is IConnectionCapabilityObserverPool observerPool)
        {
            observerPool.SetConnectionCapabilityObserver(ObserveConnectionCapabilities);
        }

        // Pre-parse bootstrap servers to avoid allocation in hot path
        ArgumentNullException.ThrowIfNull(bootstrapServers);
        _bootstrapEndpoints = new List<(string Host, int Port)>();
        _originalBootstrapHostnames = new List<string>();
        foreach (string server in bootstrapServers)
        {
            BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(server);
            _bootstrapEndpoints.Add((endpoint.Host, endpoint.Port));
            _originalBootstrapHostnames.Add(endpoint.Normalized);
        }
    }

    internal void SetAdditionalBrokerRegistrationTarget(IConnectionPool connectionPool)
    {
        ArgumentNullException.ThrowIfNull(connectionPool);
        if (Interlocked.CompareExchange(
                ref _additionalBrokerRegistrationTarget,
                connectionPool,
                null) is not null)
        {
            throw new InvalidOperationException("An additional broker registration target is already configured");
        }

        if (connectionPool is IConnectionCapabilityObserverPool observerPool)
        {
            observerPool.SetConnectionCapabilityObserver(ObserveConnectionCapabilities);
        }

        ConfigureMetadataClusterCheck(connectionPool);
        UpdateMetadataClusterId(connectionPool, Volatile.Read(ref _trustedMetadataClusterId));
        ShareClusterApiVersionsHint(connectionPool);
    }

    private void ConfigureMetadataClusterCheck(IConnectionPool connectionPool)
    {
        if (connectionPool is IMetadataClusterIdentityPool identityPool)
        {
            identityPool.ConfigureMetadataClusterCheck(
                _options.MetadataClusterCheckEnabled
                && _options.MetadataRecoveryStrategy == MetadataRecoveryStrategy.Rebootstrap);
        }
    }

    private static void UpdateMetadataClusterId(IConnectionPool connectionPool, string? clusterId)
    {
        if (connectionPool is IMetadataClusterIdentityPool identityPool)
        {
            identityPool.UpdateMetadataClusterId(clusterId);
        }
    }

    private void UpdateMetadataClusterId(string? clusterId)
    {
        Volatile.Write(ref _trustedMetadataClusterId, clusterId);
        UpdateMetadataClusterId(_connectionPool, clusterId);
        IConnectionPool? additionalPool = Volatile.Read(ref _additionalBrokerRegistrationTarget);
        if (additionalPool is not null)
        {
            UpdateMetadataClusterId(additionalPool, clusterId);
            ShareClusterApiVersionsHint(additionalPool);
        }
    }

    // The additional pool opens broker connections only, so it never hears a bootstrap
    // connection's ApiVersions report. Pass on the primary pool's hint before it uses the
    // cluster ID; otherwise its first connection sends v5, which some servers drop.
    private void ShareClusterApiVersionsHint(IConnectionPool additionalPool)
    {
        if (_connectionPool is IMetadataClusterIdentityPool identityPool
            && additionalPool is IMetadataClusterIdentityPool additionalIdentityPool
            && identityPool.TryGetClusterApiVersionsMaxVersion(out short maxVersion))
        {
            additionalIdentityPool.SeedClusterApiVersionsMaxVersion(maxVersion);
        }
    }

    private bool TryConsumeMetadataRebootstrapRequest()
    {
        bool requested = _connectionPool is IMetadataClusterIdentityPool identityPool
                        && identityPool.TryConsumeMetadataRebootstrapRequest();
        IConnectionPool? additionalPool = Volatile.Read(ref _additionalBrokerRegistrationTarget);
        if (additionalPool is IMetadataClusterIdentityPool additionalIdentityPool)
        {
            requested |= additionalIdentityPool.TryConsumeMetadataRebootstrapRequest();
        }

        return requested;
    }

    private void RequestMetadataRebootstrap()
    {
        if (_connectionPool is IMetadataClusterIdentityPool identityPool)
        {
            identityPool.RequestMetadataRebootstrap();
        }

        if (Volatile.Read(ref _additionalBrokerRegistrationTarget) is IMetadataClusterIdentityPool additionalIdentityPool)
        {
            additionalIdentityPool.RequestMetadataRebootstrap();
        }
    }

    /// <summary>
    /// Gets the current cluster metadata.
    /// </summary>
    public ClusterMetadata Metadata => _metadata;

    internal string? ClusterId => Volatile.Read(ref _trustedMetadataClusterId);

    /// <summary>
    /// Returns true if the broker reported support for the given API key during version negotiation.
    /// </summary>
    public bool HasApiKey(ApiKey apiKey)
    {
        return _brokerApiVersions.ContainsKey(apiKey);
    }

    internal bool HasApiKey(IKafkaConnection connection, ApiKey apiKey)
    {
        return connection is IKafkaCapabilityProvider provider
            ? provider.Capabilities.HasApi(apiKey)
            : HasApiKey(apiKey);
    }

    internal bool SupportsApiVersion(ApiKey apiKey, short version)
    {
        return _brokerApiVersions.TryGetValue(apiKey, out (short MinVersion, short MaxVersion) versions) &&
        versions.MinVersion <= version &&
        versions.MaxVersion >= version;
    }

    internal bool SupportsApiVersion(IKafkaConnection connection, ApiKey apiKey, short version)
    {
        return connection is IKafkaCapabilityProvider provider
            ? provider.Capabilities.SupportsVersion(apiKey, version)
            : SupportsApiVersion(apiKey, version);
    }

    /// <summary>
    /// Seeds a broker API version entry. Internal — used by unit tests to bypass negotiation.
    /// </summary>
    internal void SetApiVersion(ApiKey apiKey, short minVersion, short maxVersion)
    {
        _brokerApiVersions[apiKey] = (minVersion, maxVersion);
        _negotiatedVersionCache.Clear();
    }

    /// <summary>
    /// Attempts to get the highest API version supported by both the broker and client.
    /// Negotiated versions are cached for performance.
    /// </summary>
    public bool TryGetNegotiatedApiVersion(
        ApiKey apiKey,
        short ourMinVersion,
        short ourMaxVersion,
        out short negotiatedVersion)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ourMinVersion, ourMaxVersion);

        (ApiKey apiKey, short ourMinVersion, short ourMaxVersion) cacheKey = (apiKey, ourMinVersion, ourMaxVersion);

        // Check cache first (fast path)
        if (_negotiatedVersionCache.TryGetValue(cacheKey, out short cached))
        {
            negotiatedVersion = cached;
            return true;
        }

        if (!_brokerApiVersions.TryGetValue(apiKey, out (short MinVersion, short MaxVersion) brokerVersions))
        {
            negotiatedVersion = default;
            return false;
        }

        if (!ApiVersionNegotiator.TryNegotiate(
                brokerVersions.MinVersion,
                brokerVersions.MaxVersion,
                ourMinVersion,
                ourMaxVersion,
                out short highestUsableVersion))
        {
            negotiatedVersion = default;
            return false;
        }

        // Benign race: concurrent callers calculate the same intersection.
        _negotiatedVersionCache.TryAdd(cacheKey, highestUsableVersion);
        negotiatedVersion = highestUsableVersion;
        return true;
    }

    internal short GetNegotiatedApiVersion(
        IKafkaConnection connection,
        ApiKey apiKey,
        short ourMinVersion,
        short ourMaxVersion)
    {
        return connection is IKafkaCapabilityProvider provider
            ? provider.Capabilities.NegotiateVersion(apiKey, ourMinVersion, ourMaxVersion)
            : GetNegotiatedApiVersion(apiKey, ourMinVersion, ourMaxVersion);
    }

    internal bool TryGetNegotiatedApiVersion(
        IKafkaConnection connection,
        ApiKey apiKey,
        short ourMinVersion,
        short ourMaxVersion,
        out short negotiatedVersion)
    {
        return connection is IKafkaCapabilityProvider provider
            ? provider.Capabilities.TryNegotiateVersion(
                apiKey,
                ourMinVersion,
                ourMaxVersion,
                out negotiatedVersion)
            : TryGetNegotiatedApiVersion(
                apiKey,
                ourMinVersion,
                ourMaxVersion,
                out negotiatedVersion);
    }

    /// <summary>
    /// Gets the highest API version supported by both the broker and client.
    /// </summary>
    /// <exception cref="BrokerVersionException">
    /// The broker omitted the API key or its supported range does not overlap the client range.
    /// </exception>
    public short GetNegotiatedApiVersion(ApiKey apiKey, short ourMinVersion, short ourMaxVersion)
    {
        // Keep this cache-hit path direct. Delegating to TryGetNegotiatedApiVersion measurably
        // regresses request-path throughput even though both methods use the same negotiation rules.
        (ApiKey apiKey, short ourMinVersion, short ourMaxVersion) cacheKey = (apiKey, ourMinVersion, ourMaxVersion);
        if (_negotiatedVersionCache.TryGetValue(cacheKey, out short negotiatedVersion))
        {
            return negotiatedVersion;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(ourMinVersion, ourMaxVersion);

        if (!_brokerApiVersions.TryGetValue(apiKey, out (short MinVersion, short MaxVersion) brokerVersions))
        {
            ApiVersionNegotiator.ThrowApiAbsent(apiKey, ourMinVersion, ourMaxVersion);
        }

        if (!ApiVersionNegotiator.TryNegotiate(
                brokerVersions.MinVersion,
                brokerVersions.MaxVersion,
                ourMinVersion,
                ourMaxVersion,
                out short highestUsableVersion))
        {
            ApiVersionNegotiator.ThrowDisjointRange(
                apiKey,
                brokerVersions.MinVersion,
                brokerVersions.MaxVersion,
                ourMinVersion,
                ourMaxVersion);
        }

        _negotiatedVersionCache.TryAdd(cacheKey, highestUsableVersion);
        return highestUsableVersion;
    }

    /// <summary>
    /// Returns whether finalized cluster state is unavailable, the feature is absent, or it is present.
    /// </summary>
    internal FinalizedFeatureStatus GetFinalizedFeatureStatus(
        string featureName,
        out short maxVersionLevel)
    {
        FinalizedFeatureSnapshot? snapshot = Volatile.Read(ref _finalizedFeatures);
        if (snapshot is null)
        {
            maxVersionLevel = default;
            return FinalizedFeatureStatus.Unavailable;
        }

        return snapshot.GetFeatureStatus(featureName, out maxVersionLevel);
    }

    internal bool TryGetFinalizedFeatureVersion(string featureName, out short maxVersionLevel)
    {
        return GetFinalizedFeatureStatus(featureName, out maxVersionLevel) == FinalizedFeatureStatus.Present;
    }

    internal void GetClusterFinalizedFeatureMetadata(
        out long finalizedFeaturesEpoch,
        out IReadOnlyDictionary<string, (short MinVersion, short MaxVersion)> finalizedFeatures)
    {
        lock (_finalizedFeatureLock)
        {
            FinalizedFeatureSnapshot? finalizedSnapshot = Volatile.Read(ref _finalizedFeatures);
            finalizedFeaturesEpoch = finalizedSnapshot?.Epoch ?? -1;
            finalizedFeatures = finalizedSnapshot?.CopyFeatures()
                ?? new Dictionary<string, (short MinVersion, short MaxVersion)>(StringComparer.Ordinal);
        }
    }

    private void ObserveConnectionCapabilities(KafkaConnectionCapabilities capabilities)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_finalizedFeatureLock)
        {
            if (_finalizedFeatureClusterId is null)
            {
                return;
            }

            PublishClusterCapabilities(capabilities);
        }
    }

    private void ObserveClusterCapabilities(string? clusterId, IKafkaConnection connection)
    {
        if (connection is not IKafkaCapabilityProvider provider)
        {
            return;
        }

        ObserveClusterCapabilities(clusterId, provider.Capabilities);
    }

    internal void ObserveClusterCapabilities(
        string? clusterId,
        KafkaConnectionCapabilities capabilities)
    {
        lock (_finalizedFeatureLock)
        {
            if (!string.Equals(_finalizedFeatureClusterId, clusterId, StringComparison.Ordinal))
            {
                _finalizedFeatureClusterId = clusterId;
                Volatile.Write(ref _finalizedFeatures, null);
            }

            if (clusterId is null)
            {
                return;
            }

            PublishClusterCapabilities(capabilities);
        }
    }

    private void PublishClusterCapabilities(KafkaConnectionCapabilities capabilities)
    {
        FinalizedFeatureSnapshot? candidate = capabilities.FinalizedFeatureSnapshot;
        if (candidate is not null)
        {
            PublishFinalizedFeatures(candidate);
        }
    }

    private void PublishFinalizedFeatures(FinalizedFeatureSnapshot candidate)
    {
        FinalizedFeatureSnapshot? current = Volatile.Read(ref _finalizedFeatures);
        if (current is not null)
        {
            if (candidate.Epoch < current.Epoch)
            {
                return;
            }

            if (candidate.Epoch == current.Epoch)
            {
                if (current.HasSameContent(candidate))
                {
                    return;
                }

                LogConflictingFinalizedFeatures(candidate.Epoch);
                throw new KafkaException(
                    ErrorCode.FeatureUpdateFailed,
                    $"Brokers returned conflicting finalized feature state for epoch {candidate.Epoch}");
            }
        }

        Volatile.Write(ref _finalizedFeatures, candidate);
    }

    private void ResetFinalizedFeaturesForRebootstrap()
    {
        lock (_finalizedFeatureLock)
        {
            _finalizedFeatureClusterId = null;
            Volatile.Write(ref _finalizedFeatures, null);
        }
    }

    /// <summary>
    /// Initializes the metadata manager by fetching initial metadata.
    /// Retries with exponential backoff matching Java client's reconnect.backoff behavior.
    /// </summary>
    /// <summary>
    /// Errors that no other broker (or retry) can resolve: the same broker-version mismatch,
    /// credentials, or authorization decision applies everywhere, so fail fast and surface the
    /// real cause instead of masking it as a generic metadata-refresh failure.
    /// </summary>
    private bool IsFatalMetadataError(Exception ex)
    {
        if (ex is BrokerVersionException
            or AuthenticationException { IsRetriable: false }
            or AuthorizationException
            or BootstrapResolutionException)
        {
            return true;
        }

        // KafkaConnection instances can be disposed independently during pool churn. Only the
        // manager's own disposal is fatal; recycled connections should fall through to retry.
        return ex is ObjectDisposedException && Volatile.Read(ref _disposed) != 0;
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(MetadataManager));
        }

        if (_initialized)
        {
            return;
        }

        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_initializeLock, nameof(MetadataManager), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(MetadataManager));
            }

            if (_initialized)
            {
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposalCts.Token);
            CancellationToken initializationToken = linkedCts.Token;
            long bootstrapStartedAt = Stopwatch.GetTimestamp();
            long metadataStartedAt = 0L;
            bool bootstrapResolutionCompleted = false;
            BootstrapResolutionPendingException? lastBootstrapResolutionFailure = null;
            int metadataFailureCount = 0;
            int bootstrapFailureCount = 0;

            try
            {
                while (true)
                {
                    Volatile.Write(
                        ref _initializationAttempt,
                        metadataFailureCount + bootstrapFailureCount + 1);
                    try
                    {
                        if (bootstrapResolutionCompleted)
                        {
                            await RefreshRoutineMetadataAsync(BootstrapResolutionFailureMode.MetadataFailure, initializationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            double bootstrapRemainingMs = _options.BootstrapResolveTimeoutMs
                                - Stopwatch.GetElapsedTime(bootstrapStartedAt).TotalMilliseconds;
                            await RefreshMetadataWithinBootstrapDeadlineAsync(
                                    Math.Max(0, bootstrapRemainingMs),
                                    lastBootstrapResolutionFailure,
                                    initializationToken)
                                .ConfigureAwait(false);
                        }

                        break;
                    }
                    catch (BootstrapResolutionPendingException ex) when (!initializationToken.IsCancellationRequested)
                    {
                        lastBootstrapResolutionFailure = ex;
                        TimeSpan bootstrapElapsed = Stopwatch.GetElapsedTime(bootstrapStartedAt);
                        double bootstrapRemainingMs = _options.BootstrapResolveTimeoutMs - bootstrapElapsed.TotalMilliseconds;
                        if (bootstrapRemainingMs <= 0)
                        {
                            throw CreateBootstrapDeadlineException(
                                ex.UnresolvedBootstrapServers,
                                ex,
                                bootstrapElapsed);
                        }

                        int backoffMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                            _options.RetryBackoffMs,
                            _options.RetryBackoffMaxMs,
                            ++bootstrapFailureCount);
                        LogBootstrapResolutionRetry(ex, bootstrapFailureCount, backoffMs);
                        await Task.Delay(
                                (int)Math.Min(backoffMs, bootstrapRemainingMs),
                                initializationToken)
                            .ConfigureAwait(false);

                        // DNS failures do not consume the normal retry count or its independent
                        // metadata initialization budget.
                        metadataFailureCount = 0;
                    }
                    catch (OperationCanceledException ex) when (!initializationToken.IsCancellationRequested
                        && !bootstrapResolutionCompleted
                        && IsDnsResolutionFailure(ex))
                    {
                        TimeSpan bootstrapElapsed = Stopwatch.GetElapsedTime(bootstrapStartedAt);
                        throw CreateBootstrapDeadlineException(
                            _originalBootstrapHostnames,
                            ex,
                            bootstrapElapsed);
                    }
                    catch (Exception ex) when (!IsFatalMetadataError(ex) && !initializationToken.IsCancellationRequested)
                    {
                        // Any non-DNS failure proves resolution completed. Stop applying the
                        // bootstrap DNS deadline to connection, authentication, and metadata work.
                        if (!bootstrapResolutionCompleted)
                        {
                            bootstrapResolutionCompleted = true;
                            metadataStartedAt = Stopwatch.GetTimestamp();
                        }

                        if (metadataFailureCount >= _options.MaxInitRetries)
                        {
                            LogMetadataInitializationAbandoned(ex, metadataFailureCount + 1);
                            throw;
                        }

                        TimeSpan elapsed = Stopwatch.GetElapsedTime(metadataStartedAt);
                        double remainingMs = _options.InitTimeoutMs - elapsed.TotalMilliseconds;
                        if (remainingMs <= 0)
                        {
                            LogMetadataInitializationAbandoned(ex, metadataFailureCount + 1);
                            throw new KafkaTimeoutException(
                                TimeoutKind.Metadata,
                                elapsed,
                                TimeSpan.FromMilliseconds(_options.InitTimeoutMs),
                                $"Failed to fetch initial metadata within {_options.InitTimeoutMs}ms. " +
                                "Ensure the Kafka cluster is reachable and the bootstrap servers are correct.",
                                ex);
                        }

                        int backoffMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                            _options.RetryBackoffMs,
                            _options.RetryBackoffMaxMs,
                            ++metadataFailureCount);
                        LogMetadataInitializationFailed(ex, metadataFailureCount, backoffMs);
                        await Task.Delay((int)Math.Min(backoffMs, remainingMs), initializationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (_disposalCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(MetadataManager));
            }
            finally
            {
                Volatile.Write(ref _initializationAttempt, 0);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(MetadataManager));
            }

            if (_options.EnableBackgroundRefresh)
            {
                StartBackgroundRefresh();
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(MetadataManager));
            }

            _initialized = true;
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_initializeLock);
        }
    }

    /// <summary>
    /// Attempts to get topic metadata from cache synchronously.
    /// Returns true if valid cached metadata exists, false if topic is unknown.
    /// This is the fast path - no async overhead, no allocations.
    /// </summary>
    /// <remarks>
    /// Does NOT check metadata staleness. Background refresh keeps metadata fresh,
    /// and the producer should use cached metadata optimistically. This avoids
    /// falling back to the slow path (with allocations) just because an arbitrary
    /// time threshold was exceeded. If metadata is truly stale (e.g., leader changed),
    /// the actual send will fail and trigger an on-demand refresh.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetCachedTopicMetadata(string topicName, out TopicInfo? topic)
    {
        topic = _metadata.GetTopic(topicName);
        return topic is not null
            && topic.PartitionCount > 0
            && topic.ErrorCode == ErrorCode.None
            && (topic.ProducerActivity is null || topic.ProducerActivity.TryUse(MonotonicClock.GetMilliseconds()));
    }

    /// <summary>
    /// Gets topic metadata, fetching if necessary.
    /// Retries if the topic is being created (has no partitions or transient error), and keeps
    /// retrying while no broker is reachable.
    /// </summary>
    /// <remarks>
    /// When <paramref name="cancellationToken"/> is cancelled while the cluster is still
    /// unreachable, the <see cref="OperationCanceledException"/> carries the last transport
    /// failure as its <see cref="Exception.InnerException"/> so the caller can report why its
    /// wait timed out. When brokers were still answering that the topic does not exist, the inner
    /// exception is a <see cref="KafkaException"/> with <see cref="ErrorCode.UnknownTopicOrPartition"/>.
    /// </remarks>
    public ValueTask<TopicInfo?> GetTopicMetadataAsync(string topicName, CancellationToken cancellationToken = default)
    {
        return GetTopicMetadataAsync(topicName, missingTopicTimeoutMs: null, cancellationToken);
    }

    /// <summary>
    /// Gets topic metadata like <see cref="GetTopicMetadataAsync(string, CancellationToken)"/>, but
    /// gives up once brokers have kept answering that the topic does not exist for
    /// <paramref name="missingTopicTimeoutMs"/> of this call. Time during which no broker answers
    /// does not count; only <paramref name="cancellationToken"/> bounds that.
    /// </summary>
    /// <exception cref="MissingTopicException">The topic was still missing after that time.</exception>
    internal async ValueTask<TopicInfo?> GetTopicMetadataAsync(
        string topicName,
        int? missingTopicTimeoutMs,
        CancellationToken cancellationToken)
    {
        // Fast path: check cache synchronously first
        if (TryGetCachedTopicMetadata(topicName, out TopicInfo? topic))
        {
            return topic;
        }

        // Slow path: need to refresh metadata
        return await GetSharedTopicMetadataAsync(topicName, missingTopicTimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cache-miss path of <see cref="GetTopicMetadataAsync(string, int?, CancellationToken)"/>: joins the fetch already running for
    /// <paramref name="topicName"/> or starts one. N producers hitting an uncached topic during an
    /// outage would otherwise queue on the refresh lock and run N back-to-back endpoint sweeps,
    /// each with its own Warning, and a caller whose budget ended while it was still queued had
    /// no failure to report. The fetch runs under its own token and stops when its last waiter
    /// leaves; each waiter is bounded by its own <paramref name="cancellationToken"/>.
    /// </summary>
    private async ValueTask<TopicInfo?> GetSharedTopicMetadataAsync(
        string topicName,
        int? missingTopicTimeoutMs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(MetadataManager));
        }

        long joinedAtMs = MonotonicClock.GetMilliseconds();
        int attemptsBeforeJoin;
        SharedTopicFetch? fetch;
        bool started = false;
        lock (_sharedTopicFetchLock)
        {
            if (!_sharedTopicFetches.TryGetValue(topicName, out fetch))
            {
                fetch = new SharedTopicFetch(CancellationTokenSource.CreateLinkedTokenSource(_disposalCts.Token));
                _sharedTopicFetches[topicName] = fetch;
                started = true;
            }

            fetch.Waiters++;
            // Read before a new fetch can start, so that its first answer counts for this call.
            attemptsBeforeJoin = fetch.AttemptsStarted;
        }

        // Started outside the lock: the fetch runs synchronously up to its first real await.
        if (started)
        {
            _ = RunSharedTopicFetchAsync(topicName, fetch);
        }

        try
        {
            if (missingTopicTimeoutMs is { } timeoutMs)
            {
                await WaitWhileTopicMayAppearAsync(
                    topicName, fetch, attemptsBeforeJoin, joinedAtMs, timeoutMs, cancellationToken).ConfigureAwait(false);
            }

            return await fetch.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested
            && ex.InnerException is null
            && fetch.ExplainExpiredWait() is { } lastRefreshFailure)
        {
            // The caller's budget expired while the cluster was still unreachable or the topic
            // still missing; report which as the cause (see GetTopicMetadataAsync).
            throw new OperationCanceledException(
                $"Metadata for topic '{topicName}' was still unavailable when the wait was cancelled.",
                lastRefreshFailure,
                cancellationToken);
        }
        finally
        {
            bool abandoned = false;
            lock (_sharedTopicFetchLock)
            {
                // The last waiter to leave an unfinished fetch ends it, and unpublishes it in the
                // same step so a caller arriving next starts a fresh one instead of joining a
                // cancelled fetch.
                if (--fetch.Waiters == 0 && !fetch.Completion.Task.IsCompleted)
                {
                    RemoveSharedTopicFetch(topicName, fetch);
                    fetch.Abandoned = true;
                    abandoned = true;
                }
            }

            if (abandoned)
            {
                // Outside the lock: cancellation can run the fetch's continuation inline.
                try
                {
                    fetch.Cancellation.Cancel();
                }
                finally
                {
                    DisposeWhenUnused(fetch, cancelReturned: true);
                }
            }
        }
    }

    /// <summary>
    /// Returns when the fetch completes, or throws <see cref="MissingTopicException"/> once this
    /// waiter has seen the topic reported missing for <paramref name="timeoutMs"/>. The clock
    /// starts at the later of the waiter joining and the first missing answer, and a failed
    /// attempt or any other answer restarts it. A waiter never gives up on the answer to a request
    /// sent before it joined: the topic may have been created since. Nor does it give up while a
    /// request is unanswered: the cluster may have become unreachable, so that request's outcome
    /// decides.
    /// </summary>
    private static async Task WaitWhileTopicMayAppearAsync(
        string topicName,
        SharedTopicFetch fetch,
        int attemptsBeforeJoin,
        long joinedAtMs,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        while (!fetch.Completion.Task.IsCompleted)
        {
            TopicFetchReport report = fetch.LastReport;
            TimeSpan wait = Timeout.InfiniteTimeSpan;
            if (report.Failure is MissingTopicException && report.Attempt > attemptsBeforeJoin)
            {
                long deadlineMs = Math.Max(report.MissingSinceMs, joinedAtMs) + timeoutMs;
                long remainingMs = deadlineMs - MonotonicClock.GetMilliseconds();
                if (remainingMs > 0)
                {
                    wait = TimeSpan.FromMilliseconds(remainingMs);
                }
                else if (report.ReportedAtMs >= deadlineMs || fetch.AttemptsStarted == report.Attempt)
                {
                    throw new MissingTopicException(topicName);
                }
            }

            try
            {
                await Task.WhenAny(fetch.Completion.Task, report.Superseded.Task)
                    .WaitAsync(wait, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // WhenAny never faults, so this is the deadline above. Loop to judge the latest report.
            }
        }
    }

    /// <summary>
    /// Picks the failure to report when a wait for topic metadata runs out of time. A missing-topic
    /// answer stops explaining the wait once the request after it has gone unanswered for
    /// <see cref="UnansweredRequestMs"/>: the cluster may be unreachable. A shorter time is an
    /// ordinary round trip that the deadline happened to interrupt.
    /// </summary>
    private static Exception? ExplainExpiredWait(Exception? lastFailure, long? pendingSinceMs)
    {
        return lastFailure is MissingTopicException
            && pendingSinceMs is { } sinceMs
            && MonotonicClock.GetMilliseconds() - sinceMs >= UnansweredRequestMs
                ? null
                : lastFailure;
    }

    /// <summary>
    /// Disposes the fetch's cancellation source once the fetch has finished and no waiter is
    /// inside <see cref="CancellationTokenSource.Cancel()"/>. The fetch and the waiter that
    /// abandoned it each report here once; the second report disposes. A fetch nobody
    /// abandoned is disposed by its own report.
    /// </summary>
    private void DisposeWhenUnused(SharedTopicFetch fetch, bool cancelReturned)
    {
        bool dispose;
        lock (_sharedTopicFetchLock)
        {
            if (cancelReturned)
            {
                fetch.CancelReturned = true;
            }
            else
            {
                fetch.Finished = true;
            }

            dispose = fetch.Finished && (!fetch.Abandoned || fetch.CancelReturned);
        }

        if (dispose)
        {
            fetch.Cancellation.Dispose();
        }
    }

    private async Task RunSharedTopicFetchAsync(string topicName, SharedTopicFetch fetch)
    {
        try
        {
            TopicInfo? topic = await GetTopicMetadataSlowAsync(
                topicName,
                allowAutoTopicCreation: _options.AllowAutoTopicCreation,
                fetch,
                fetch.Cancellation.Token).ConfigureAwait(false);
            fetch.Completion.TrySetResult(topic);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            fetch.Completion.TrySetException(new ObjectDisposedException(nameof(MetadataManager)));
            _ = fetch.Completion.Task.Exception;
        }
        catch (OperationCanceledException)
        {
            // Only the last waiter leaving cancels the fetch; nobody is left to observe this.
            fetch.Completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            fetch.Completion.TrySetException(ex);
            // A last waiter can leave just as the fetch faults; keep the fault observed.
            _ = fetch.Completion.Task.Exception;
        }
        finally
        {
            lock (_sharedTopicFetchLock)
            {
                RemoveSharedTopicFetch(topicName, fetch);
            }

            DisposeWhenUnused(fetch, cancelReturned: false);
        }
    }

    // Caller holds _sharedTopicFetchLock.
    private void RemoveSharedTopicFetch(string topicName, SharedTopicFetch fetch)
    {
        if (_sharedTopicFetches.TryGetValue(topicName, out SharedTopicFetch? current) && ReferenceEquals(current, fetch))
        {
            _sharedTopicFetches.Remove(topicName);
        }
    }

    /// <summary>
    /// Gets topic metadata without permitting the metadata request to create the topic.
    /// </summary>
    internal ValueTask<TopicInfo?> GetTopicMetadataForInspectionAsync(
        string topicName,
        CancellationToken cancellationToken)
    {
        if (TryGetCachedTopicMetadata(topicName, out TopicInfo? topic))
        {
            return new ValueTask<TopicInfo?>(topic);
        }

        return GetTopicMetadataSlowAsync(
            topicName,
            allowAutoTopicCreation: false,
            sharedFetch: null,
            cancellationToken);
    }

    /// <summary>
    /// Synchronously blocks until topic metadata is available, coalescing concurrent requests
    /// for the same topic into a single metadata fetch. This prevents the thundering herd problem
    /// when Send() (fire-and-forget) encounters a topic not yet in the metadata cache.
    /// </summary>
    /// <remarks>
    /// Analogous to Java client's waitOnMetadata. Uses Lazy&lt;Task&gt; via GetOrAdd to ensure
    /// only one metadata fetch is in-flight per topic, regardless of how many threads call this
    /// concurrently. The Lazy wrapper ensures the Task factory runs exactly once even under
    /// concurrent GetOrAdd calls (ConcurrentDictionary may invoke the factory speculatively,
    /// but Lazy defers execution until .Value is accessed).
    /// </remarks>
    internal TopicInfo? WaitForTopicMetadataSync(string topicName, int timeoutMs)
    {
        if (TryGetCachedTopicMetadata(topicName, out TopicInfo? topic))
        {
            return topic;
        }

        // Coalesce: all callers for the same topic share one fetch task.
        // The inner task uses _disposalCts so it is cancelled promptly on disposal,
        // regardless of the caller's timeout. This is intentional — the underlying
        // network operation should continue running even if one waiter times out,
        // so that other waiters (or retry callers) can benefit from the result.
        Lazy<Task<TopicInfo?>> sharedTask = _pendingTopicFetches.GetOrAdd(topicName,
            static (t, self) => new Lazy<Task<TopicInfo?>>(
                () => self.GetTopicMetadataSlowAsync(
                    t,
                    allowAutoTopicCreation: self._options.AllowAutoTopicCreation,
                    sharedFetch: null,
                    self._disposalCts.Token).AsTask()),
            this);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_disposalCts.Token);
            timeoutCts.CancelAfter(timeoutMs);
            return sharedTask.Value.WaitAsync(timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_disposalCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(MetadataManager));
        }
        catch (OperationCanceledException)
        {
            throw new KafkaTimeoutException(
                TimeoutKind.Metadata,
                TimeSpan.FromMilliseconds(timeoutMs),
                TimeSpan.FromMilliseconds(timeoutMs),
                $"Failed to fetch metadata for topic '{topicName}' within max.block.ms ({timeoutMs}ms). " +
                $"Ensure the topic exists and the Kafka cluster is reachable.");
        }
        finally
        {
            if (sharedTask.IsValueCreated && sharedTask.Value.IsCompleted)
            {
                // A fetch that failed just after this caller timed out has no awaiter left;
                // observe its fault so it does not reach TaskScheduler.UnobservedTaskException.
                _ = sharedTask.Value.Exception;
                _pendingTopicFetches.TryRemove(new KeyValuePair<string, Lazy<Task<TopicInfo?>>>(topicName, sharedTask));
            }
            else if (sharedTask.IsValueCreated)
            {
                // We timed out but the inner task is still running.
                // Remove unconditionally on completion so callers always get a fresh
                // fetch — a successful-but-late result would otherwise leave a stale
                // entry permanently in the dictionary. Nothing may await the fetch by then,
                // so observe its fault to keep it from reaching UnobservedTaskException.
                // Removing only this entry leaves a newer caller's fetch in place.
                sharedTask.Value.ContinueWith(static (t, state) =>
                {
                    _ = t.Exception;
                    (ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>> dict, KeyValuePair<string, Lazy<Task<TopicInfo?>>> entry) = ((ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>>, KeyValuePair<string, Lazy<Task<TopicInfo?>>>))state!;
                    dict.TryRemove(entry);
                }, (_pendingTopicFetches, new KeyValuePair<string, Lazy<Task<TopicInfo?>>>(topicName, sharedTask)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Slow path for topic metadata retrieval when cache miss occurs.
    /// Separated from GetTopicMetadataAsync to keep the fast path inlined.
    /// </summary>
    /// <remarks>
    /// Retries with exponential backoff until the cancellation token fires (typically
    /// bounded by the caller's max.block.ms timeout). This matches the Java client's
    /// waitOnMetadata behavior: loop until metadata is available or timeout expires,
    /// rather than giving up after a fixed number of attempts.
    /// </remarks>
    /// <param name="sharedFetch">
    /// Set when this runs as the fetch shared by <see cref="GetSharedTopicMetadataAsync"/> waiters:
    /// the outcome of each attempt is published there, because those waiters, not this method's
    /// token, own the budgets that report it.
    /// </param>
    private async ValueTask<TopicInfo?> GetTopicMetadataSlowAsync(
        string topicName,
        bool allowAutoTopicCreation,
        SharedTopicFetch? sharedFetch,
        CancellationToken cancellationToken)
    {
        TopicInfo? topic = null;
        int failureCount = 0;
        Exception? lastRefreshFailure = null;
        long? pendingSinceMs = null;

        int NextRetryDelayMs()
        {
            return ExponentialRetryBackoff.CalculateDelayMilliseconds(
                _options.RetryBackoffMs,
                _options.RetryBackoffMaxMs,
                ++failureCount);
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                long startedAtMs = MonotonicClock.GetMilliseconds();
                pendingSinceMs = startedAtMs;
                sharedFetch?.BeginAttempt(startedAtMs);

                // Refresh metadata for this topic. A broker that resets or refuses connections,
                // a DNS miss (including bootstrap hostnames that have not resolved yet, which
                // MetadataFailure reports as a retriable refresh failure rather than the fatal
                // public BootstrapResolutionException), or a cluster with no reachable broker is
                // retried within the caller's max.block.ms budget, the same way Java's
                // waitOnMetadata keeps waiting; only cancellation and fatal (auth, version,
                // disposal) errors end it. A budget that expires during a failing attempt
                // surfaces on the delay below.
                try
                {
                    await RefreshMetadataAsyncCore(
                        [topicName],
                        forceRefresh: false,
                        BootstrapResolutionFailureMode.MetadataFailure,
                        allowAutoTopicCreation,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsFatalMetadataError(ex))
                {
                    int retryDelayMs = NextRetryDelayMs();
                    // Every endpoint already logged its own failure; keep the per-attempt noise
                    // of a long outage at Debug after the first Warning.
                    if (lastRefreshFailure is null or MissingTopicException)
                    {
                        LogTopicMetadataRefreshFailed(ex, topicName, retryDelayMs);
                    }
                    else
                    {
                        LogTopicMetadataRefreshRetry(ex, topicName, retryDelayMs, failureCount);
                    }

                    // "Failed to refresh metadata from any broker" wraps the last endpoint's
                    // transport failure; that failure is the cause worth reporting to the caller.
                    lastRefreshFailure = ex is InvalidOperationException { InnerException: { } cause } ? cause : ex;
                    pendingSinceMs = null;
                    sharedFetch?.Report(lastRefreshFailure);

                    await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (TryGetCachedTopicMetadata(topicName, out topic))
                {
                    return topic;
                }

                // Retry for transient states: topic not yet in response (null), being created,
                // or leader election in progress. These are all expected during topic creation.
                if (topic is null || topic.ProducerActivity?.IsExpired == true
                    || topic.ErrorCode is ErrorCode.LeaderNotAvailable or ErrorCode.UnknownTopicOrPartition)
                {
                    // A broker answered, so an earlier transport failure no longer explains the wait.
                    lastRefreshFailure = topic?.ErrorCode == ErrorCode.UnknownTopicOrPartition
                        ? lastRefreshFailure as MissingTopicException ?? new MissingTopicException(topicName)
                        : null;
                    pendingSinceMs = null;
                    sharedFetch?.Report(lastRefreshFailure);

                    await Task.Delay(NextRetryDelayMs(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Non-transient error — no point retrying
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return topic;
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested
            && ex.InnerException is null
            && ExplainExpiredWait(lastRefreshFailure, pendingSinceMs) is { } expiredWaitFailure)
        {
            // The caller's budget expired while the cluster was still unreachable or the topic
            // still missing; report which as the cause (see GetTopicMetadataAsync).
            throw new OperationCanceledException(
                $"Metadata for topic '{topicName}' was still unavailable when the wait was cancelled.",
                expiredWaitFailure,
                cancellationToken);
        }
    }

    /// <summary>
    /// Gets the cached leader for a partition without triggering a metadata refresh.
    /// Thread-safe and allocation-free — reads from an immutable snapshot.
    /// Returns null if the partition leader is unknown (metadata not yet fetched or stale).
    /// </summary>
    public BrokerNode? TryGetCachedPartitionLeader(string topicName, int partition)
    {
        return _metadata.GetPartitionLeader(topicName, partition);
    }

    /// <summary>
    /// Applies inline leader information from Produce/Fetch responses when it advances the cached epoch.
    /// </summary>
    internal bool TryUpdatePartitionLeader(
        string topicName,
        int partition,
        int leaderId,
        int leaderEpoch,
        NodeEndpoint? leaderEndpoint = null)
    {
        if (leaderId < 0 || leaderEpoch < 0)
        {
            return false;
        }

        BrokerNode? broker = null;
        if (leaderEndpoint is not null)
        {
            if (leaderEndpoint.NodeId != leaderId)
            {
                return false;
            }

            broker = new BrokerNode
            {
                NodeId = leaderEndpoint.NodeId,
                Host = leaderEndpoint.Host,
                Port = leaderEndpoint.Port,
                Rack = leaderEndpoint.Rack
            };

            // Publish the route before the metadata snapshot can expose this broker as
            // leader. Otherwise a concurrent fetch can observe the new leader ID while
            // the connection pool still considers it unknown.
            RegisterBroker(leaderEndpoint.NodeId, leaderEndpoint.Host, leaderEndpoint.Port);
        }

        return _metadata.TryUpdatePartitionLeader(topicName, partition, leaderId, leaderEpoch, broker);
    }

    /// <summary>
    /// Gets the leader for a partition.
    /// </summary>
    public ValueTask<BrokerNode?> GetPartitionLeaderAsync(
        string topicName,
        int partition,
        CancellationToken cancellationToken = default)
    {
        return GetPartitionLeaderAsync(topicName, partition, _options.AllowAutoTopicCreation, cancellationToken);
    }

    internal async ValueTask<BrokerNode?> GetPartitionLeaderAsync(
        string topicName,
        int partition,
        bool allowAutoTopicCreation,
        CancellationToken cancellationToken)
    {
        BrokerNode? leader = _metadata.GetPartitionLeader(topicName, partition);
        if (leader is not null)
        {
            LogMetadataCacheHit(topicName, partition);
            return leader;
        }

        LogMetadataCacheMiss(topicName, partition);
        // Force refresh: the topic may be cached but with LeaderId=-1 for this partition
        // (leader election in progress). Without forceRefresh, AllTopicsCached returns true
        // and the stale metadata persists — the partition is permanently unreachable.
        await RefreshTopicMetadataAsync([topicName], allowAutoTopicCreation, cancellationToken).ConfigureAwait(false);
        return _metadata.GetPartitionLeader(topicName, partition);
    }

    /// <summary>
    /// Returns all TopicPartitions currently led by the given broker node.
    /// Uses the pre-built reverse index in the metadata snapshot for O(1) lookup
    /// instead of scanning all topics × partitions.
    /// </summary>
    /// <remarks>
    /// Thin pass-through to <see cref="ClusterMetadata.GetPartitionsForBroker"/>.
    /// Kept as a facade so callers (RecordAccumulator) depend on MetadataManager
    /// rather than reaching into ClusterMetadata directly.
    /// </remarks>
    internal IReadOnlyList<TopicPartition> GetPartitionsForNode(int nodeId)
    {
        return _metadata.GetPartitionsForBroker(nodeId);
    }

    /// <summary>
    /// Forces a metadata refresh.
    /// </summary>
    public ValueTask RefreshMetadataAsync(CancellationToken cancellationToken = default)
    {
        return RefreshRoutineMetadataAsync(BootstrapResolutionFailureMode.PublicException, cancellationToken);
    }

    /// <summary>
    /// Refreshes metadata for specific topics.
    /// </summary>
    public ValueTask RefreshMetadataAsync(
        IEnumerable<string>? topics,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        return RefreshMetadataAsyncCore(
            topics,
            forceRefresh,
            BootstrapResolutionFailureMode.PublicException,
            allowAutoTopicCreation: _options.AllowAutoTopicCreation,
            cancellationToken,
            topics is null ? MetadataRequest.ForAllTopics() : null);
    }

    /// <summary>
    /// Forces a metadata refresh for specific topics, overriding whether the request may
    /// auto-create missing topics.
    /// </summary>
    internal ValueTask RefreshTopicMetadataAsync(
        IEnumerable<string> topics,
        bool allowAutoTopicCreation,
        CancellationToken cancellationToken)
    {
        return RefreshMetadataAsyncCore(
            topics,
            forceRefresh: true,
            BootstrapResolutionFailureMode.PublicException,
            allowAutoTopicCreation,
            cancellationToken);
    }

    internal ValueTask RefreshAssignmentMetadataAsync(Guid[] topicIds, CancellationToken cancellationToken)
    {
        return RefreshMetadataAsyncCore(
            topics: null,
            forceRefresh: true,
            BootstrapResolutionFailureMode.PublicException,
            allowAutoTopicCreation: false,
            cancellationToken,
            MetadataRequest.ForTopicIds(topicIds));
    }

    private ValueTask RefreshRoutineMetadataAsync(
        BootstrapResolutionFailureMode bootstrapResolutionFailureMode,
        CancellationToken cancellationToken)
    {
        return RefreshMetadataAsyncCore(
            topics: RefreshBrokersOnly ? Array.Empty<string>() : null,
            forceRefresh: true,
            bootstrapResolutionFailureMode,
            allowAutoTopicCreation: false,
            cancellationToken);
    }

    private async ValueTask RefreshMetadataAsyncCore(
        IEnumerable<string>? topics,
        bool forceRefresh,
        BootstrapResolutionFailureMode bootstrapResolutionFailureMode,
        bool allowAutoTopicCreation,
        CancellationToken cancellationToken,
        MetadataRequest? explicitLookup = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(MetadataManager));
        }

        LogMetadataRefreshRequested();
        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_refreshLock, nameof(MetadataManager), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            // Re-check cache after acquiring lock — another thread may have refreshed
            // the metadata we need while we were waiting for the lock, avoiding a
            // redundant network request. Routine refreshes always fetch current broker metadata.
            if (!forceRefresh && topics is not null && AllTopicsCached(topics))
            {
                LogMetadataRefreshSkippedCacheHit();
                return;
            }

            try
            {
                MetadataRequest? lookup = topics is null
                    ? explicitLookup
                    : MetadataRequest.ForTopics(topics, allowAutoTopicCreation);
                await RefreshMetadataInternalAsync(lookup, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (BootstrapResolutionPendingException ex) when (bootstrapResolutionFailureMode != BootstrapResolutionFailureMode.Pending)
            {
                if (bootstrapResolutionFailureMode == BootstrapResolutionFailureMode.PublicException)
                {
                    throw CreateBootstrapResolutionException(ex.UnresolvedBootstrapServers, ex);
                }

                throw new MetadataRefreshFailedException(ex.InnerException ?? ex);
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_refreshLock);
        }
    }

    /// <summary>
    /// Returns true if all requested topics already have valid cached metadata
    /// (non-null, with partitions, no error code).
    /// </summary>
    private bool AllTopicsCached(IEnumerable<string> topics)
    {
        foreach (string topicName in topics)
        {
            if (!TryGetCachedTopicMetadata(topicName, out _))
            {
                return false;
            }
        }

        return true;
    }

    private MetadataRequest CreateRefreshRequest(MetadataRequest? lookup, short version)
    {
        // Metadata v10 and v11 carry the ID field, but brokers first support lookup by ID in v12.
        // During a rolling upgrade, an older broker can still resolve subscribed names.
        if (lookup is not null &&
            (version >= MetadataRequest.MinTopicIdLookupVersion || lookup.Topics is not [{ TopicId: not null }, ..]))
        {
            return lookup;
        }

        if (ProducerTopicIdleMs.HasValue)
        {
            return MetadataRequest.ForTopics(GetActiveProducerTopics(), allowAutoTopicCreation: false);
        }

        if (SharedTopics is { } shared)
        {
            HashSet<string>? names = shared.GetTopics();
            return names is null
                ? MetadataRequest.ForAllTopics()
                : MetadataRequest.ForTopics(names, allowAutoTopicCreation: false);
        }

        IEnumerable<string>? topics = _getConsumerTopics?.Invoke();
        return topics is null
            ? MetadataRequest.ForAllTopics()
            : MetadataRequest.ForTopics(topics, allowAutoTopicCreation: lookup is null && _options.AllowAutoTopicCreation);
    }

    private IEnumerable<string> GetActiveProducerTopics()
    {
        long now = MonotonicClock.GetMilliseconds();
        foreach (TopicInfo topic in _metadata.CaptureSnapshot().Topics.Values)
        {
            if (topic.ProducerActivity?.TryExpire(now, HasPendingDelivery, topic.Name, topic) != true)
            {
                yield return topic.Name;
            }
        }
    }

    private void ApplyMetadataResponse(MetadataResponse response, MetadataRequest request, MetadataRequest? lookup)
    {
        // A child can adopt a cached route while a routine request is on the wire. Keep
        // those newly wanted routes until a broker answers a request that includes them.
        IEnumerable<string>? retained = null;
        if (lookup is null && request.Topics is not null && SharedTopics is { } shared)
        {
            HashSet<string> current = shared.GetTopics() ?? _metadata.CaptureSnapshot().Topics.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (MetadataRequestTopic requested in request.Topics)
            {
                current.Remove(requested.Name!);
            }

            retained = current;
        }

        _metadata.Update(response, mergeTopics: lookup?.Topics is not null, scope: request.Topics, retainedTopics: retained);
    }

    private async ValueTask RefreshMetadataInternalAsync(
        MetadataRequest? lookup,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        bool retryRequestedRebootstrap = false;
        List<string>? unresolvedBootstrapServers = null;
        bool sawNonDnsFailure = false;
        // Failures against single endpoints stay at Debug while another endpoint or a
        // rebootstrap can still answer; they reach Warning only when the whole refresh fails.
        List<(string Host, int Port, Exception Failure)>? endpointFailures = null;

        if (_options.MetadataRecoveryStrategy == MetadataRecoveryStrategy.Rebootstrap
            && TryConsumeMetadataRebootstrapRequest())
        {
            if (await ExecuteRebootstrapAsync(lookup, cancellationToken).ConfigureAwait(false))
            {
                _hasSuccessfulRefresh = true;
                return;
            }

            retryRequestedRebootstrap = true;
        }

        // Try each bootstrap server or known broker
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints = GetEndpointsToTry();

        // The endpoint that answered last goes first. Otherwise a broker that accepts TCP and
        // then stays silent at the head of the fixed order costs a full connection setup timeout
        // on every refresh, although another broker is known to answer (Java's least-loaded
        // node selection avoids the same trap).
        int preferredIndex = FindLastRespondingEndpointIndex(endpoints);
        for (int attempt = 0; attempt < endpoints.Count; attempt++)
        {
            int index = preferredIndex <= 0 ? attempt
                : attempt == 0 ? preferredIndex
                : attempt <= preferredIndex ? attempt - 1
                : attempt;
            (int brokerId, string host, int port) = endpoints[index];
            try
            {
                using KafkaConnectionLease connectionLease = brokerId >= 0
                    ? await _connectionPool.LeaseConnectionAsync(brokerId, cancellationToken).ConfigureAwait(false)
                    : await _connectionPool.LeaseConnectionAsync(host, port, cancellationToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;

                // Production connections negotiate before becoming ready. Keep explicit
                // negotiation only for injected test connections without a capability snapshot.
                KafkaConnectionCapabilities? negotiatedCapabilities = null;
                if (connection is not IKafkaCapabilityProvider && _metadataApiVersion < 0)
                {
                    negotiatedCapabilities = await NegotiateApiVersionsAsync(
                        connection,
                        cancellationToken).ConfigureAwait(false);
                }

                short metadataApiVersion = connection is IKafkaCapabilityProvider
                    ? GetNegotiatedApiVersion(
                        connection,
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                    : _metadataApiVersion;

                MetadataRequest request = CreateRefreshRequest(lookup, metadataApiVersion);

                MetadataResponse response = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                    request,
                    metadataApiVersion,
                    cancellationToken).ConfigureAwait(false);

                UpdateVersionlessCapabilities(connection, metadataApiVersion);

                // KIP-1102: the broker flagged its own response as untrusted. Like Java's
                // NetworkClient, never apply its topology: stale broker endpoints would retire
                // healthy connections and misroute partitions. Rebootstrap when configured;
                // otherwise treat this endpoint as failed and keep the previous snapshot.
                if (response.ErrorCode == ErrorCode.RebootstrapRequired)
                {
                    // A rebootstrap re-resolves and re-dials every bootstrap server, so run it once
                    // per refresh: retryRequestedRebootstrap is set once one has failed here.
                    if (_options.MetadataRecoveryStrategy == MetadataRecoveryStrategy.Rebootstrap
                        && !retryRequestedRebootstrap)
                    {
                        bool rebootstrapped = await TryRebootstrapImmediateAsync(
                            lookup,
                            cancellationToken).ConfigureAwait(false);
                        if (rebootstrapped)
                        {
                            ResetAllBrokersUnavailableTimestamp();
                            _hasSuccessfulRefresh = true;
                            return;
                        }

                        // Retry the rebootstrap on the next refresh unless another endpoint answers.
                        retryRequestedRebootstrap = true;
                    }

                    var rejected = new KafkaException(
                        ErrorCode.RebootstrapRequired,
                        $"Broker {host}:{port} returned REBOOTSTRAP_REQUIRED; its metadata was not applied",
                        isRetriable: true);
                    RecordEndpointFailure(ref endpointFailures, rejected, host, port);
                    lastException = rejected;
                    sawNonDnsFailure = true;
                    continue;
                }

                if (negotiatedCapabilities is not null)
                {
                    ObserveClusterCapabilities(response.ClusterId, negotiatedCapabilities);
                }
                else
                {
                    ObserveClusterCapabilities(response.ClusterId, connection);
                }

                // Publish the routes before the snapshot can expose these brokers (see
                // TryUpdatePartitionLeader): a reader that picks a broker from the new snapshot
                // would otherwise find the connection pool still considers it unknown.
                foreach (BrokerMetadata broker in response.Brokers)
                {
                    RegisterBroker(broker.NodeId, broker.Host, broker.Port);
                }

                ApplyMetadataResponse(response, request, lookup);

                UpdateMetadataClusterId(response.ClusterId);
                PublishBrokerStatusSnapshot(response.Brokers);

                LogMetadataRefreshed(response.Brokers.Count, response.Topics.Count);

                NotifyBrokerCountDiscovered(response.Brokers.Count);
                RecordRespondingEndpoint(host, port);

                // Success - reset the rebootstrap timer
                ResetAllBrokersUnavailableTimestamp();
                _hasSuccessfulRefresh = true;

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsFatalMetadataError(ex))
            {
                throw; // No other broker will resolve this — surface the real cause.
            }
            catch (Exception ex)
            {
                RecordEndpointFailure(ref endpointFailures, ex, host, port);
                lastException = ex;
                if (!_hasSuccessfulRefresh && IsDnsResolutionFailure(ex))
                {
                    (unresolvedBootstrapServers ??= []).Add($"{host}:{port}");
                }
                else
                {
                    sawNonDnsFailure = true;
                }
            }
        }

        if (!_hasSuccessfulRefresh
            && unresolvedBootstrapServers is not null
            && !sawNonDnsFailure)
        {
            LogRefreshFailedOnEveryEndpoint(endpointFailures);
            throw new BootstrapResolutionPendingException(unresolvedBootstrapServers, lastException!);
        }

        // All known endpoints failed - try rebootstrap if configured. A refresh that already
        // ran a rebootstrap and failed does not run the timer-gated one as well; it only starts
        // the timer, so recovery continues if later refreshes stop requesting a rebootstrap.
        if (_options.MetadataRecoveryStrategy == MetadataRecoveryStrategy.Rebootstrap)
        {
            if (retryRequestedRebootstrap)
            {
                StartAllBrokersUnavailableTimer(Dekaf.MonotonicClock.GetMilliseconds());
            }
            else
            {
                bool rebootstrapped = await TryRebootstrapAsync(
                    lookup,
                    cancellationToken).ConfigureAwait(false);
                if (rebootstrapped)
                {
                    _hasSuccessfulRefresh = true;
                    return;
                }
            }
        }

        if (retryRequestedRebootstrap)
        {
            RequestMetadataRebootstrap();
        }

        LogRefreshFailedOnEveryEndpoint(endpointFailures);
        throw new MetadataRefreshFailedException(lastException);
    }

    private async ValueTask RefreshMetadataWithinBootstrapDeadlineAsync(
        double remainingMs,
        BootstrapResolutionPendingException? previousDnsFailure,
        CancellationToken cancellationToken)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ValueTask refresh = RefreshRoutineMetadataAsync(BootstrapResolutionFailureMode.Pending, deadlineCts.Token);
        // Java parity: zero (bootstrap.resolve.timeout.ms default) resolves once with no
        // artificial deadline, so only a real DNS failure fails initialization. A positive
        // budget that is spent still gets one bounded probe, so an immediate DNS failure keeps
        // its endpoint details instead of racing a pre-cancelled refresh lock.
        if (_options.BootstrapResolveTimeoutMs > 0)
        {
            deadlineCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, remainingMs)));
        }

        try
        {
            await refresh.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested
            && !IsDnsResolutionFailure(ex))
        {
            if (previousDnsFailure is not null)
            {
                throw previousDnsFailure;
            }

            // The DNS lookup completed and the shared deadline expired in a later connection
            // phase. Translate this into a normal retriable initialization failure so future
            // attempts use only the metadata initialization deadline.
            throw new TimeoutException("Bootstrap connection attempt exceeded the DNS deadline after resolution.", ex);
        }
    }

    private BootstrapResolutionException CreateBootstrapDeadlineException(
        IReadOnlyList<string> unresolvedBootstrapServers,
        Exception innerException,
        TimeSpan bootstrapElapsed)
    {
        LogBootstrapResolutionExpired(bootstrapElapsed.TotalMilliseconds);
        return CreateBootstrapResolutionException(unresolvedBootstrapServers, innerException);
    }

    private BootstrapResolutionException CreateBootstrapResolutionException(
        IReadOnlyList<string> unresolvedBootstrapServers,
        Exception innerException)
    {
        return new BootstrapResolutionException(
            unresolvedBootstrapServers,
            TimeSpan.FromMilliseconds(_options.BootstrapResolveTimeoutMs),
            innerException is BootstrapResolutionPendingException { InnerException: not null } pending
                ? pending.InnerException!
                : innerException);
    }

    private static bool IsDnsResolutionFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DnsResolutionException)
            {
                return true;
            }

            if (current is AggregateException aggregateException)
            {
                foreach (Exception innerException in aggregateException.InnerExceptions)
                {
                    if (IsDnsResolutionFailure(innerException))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private sealed class BootstrapResolutionPendingException(
        IReadOnlyList<string> unresolvedBootstrapServers,
        Exception innerException)
        : Exception("No bootstrap server DNS name could be resolved.", innerException)
    {
        public IReadOnlyList<string> UnresolvedBootstrapServers
        {
            get;
        } = unresolvedBootstrapServers;
    }

    private enum BootstrapResolutionFailureMode
    {
        Pending,
        PublicException,
        MetadataFailure
    }

    /// <summary>
    /// Timer-gated rebootstrap: attempts recovery by re-resolving bootstrap server DNS to discover new broker IPs.
    /// Only triggers after the configured delay has elapsed since all brokers became unavailable.
    /// </summary>
    internal async ValueTask<bool> TryRebootstrapAsync(
        MetadataRequest? lookup,
        CancellationToken cancellationToken)
    {
        long now = Dekaf.MonotonicClock.GetMilliseconds();

        // First time all brokers are unavailable - record the timestamp and wait for the delay.
        if (StartAllBrokersUnavailableTimer(now))
        {
            return false;
        }

        long elapsedMs = now - Interlocked.Read(ref _allBrokersUnavailableSince);
        if (elapsedMs < _options.MetadataRecoveryRebootstrapTriggerMs)
        {
            LogRebootstrapNotYetTriggered(elapsedMs, _options.MetadataRecoveryRebootstrapTriggerMs);
            return false;
        }

        LogRebootstrapTriggered(elapsedMs);
        return await ExecuteRebootstrapAsync(lookup, cancellationToken).ConfigureAwait(false);
    }

    // Atomically set the timestamp only if it hasn't been set yet (compare-and-set from 0).
    private bool StartAllBrokersUnavailableTimer(long now)
    {
        if (Interlocked.CompareExchange(ref _allBrokersUnavailableSince, now, 0) != 0)
        {
            return false;
        }

        LogAllBrokersUnavailable(_options.MetadataRecoveryRebootstrapTriggerMs);
        return true;
    }

    /// <summary>
    /// Broker-directed immediate rebootstrap (KIP-1102): skips the timer delay and re-resolves DNS immediately.
    /// Called when a broker returns <see cref="ErrorCode.RebootstrapRequired"/> in a MetadataResponse.
    /// </summary>
    internal async ValueTask<bool> TryRebootstrapImmediateAsync(
        MetadataRequest? lookup,
        CancellationToken cancellationToken)
    {
        LogBrokerInitiatedRebootstrap();
        return await ExecuteRebootstrapAsync(lookup, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared rebootstrap execution: re-resolves bootstrap DNS and attempts metadata fetch from new endpoints.
    /// Re-checks newly resolved endpoints for <see cref="ErrorCode.RebootstrapRequired"/> and
    /// advances to the next endpoint without recursively triggering another rebootstrap.
    /// </summary>
    private async ValueTask<bool> ExecuteRebootstrapAsync(
        MetadataRequest? lookup,
        CancellationToken cancellationToken)
    {
        // Re-resolve DNS for each original bootstrap server
        List<(string Host, int Port, IPAddress? Address)> newEndpoints = await ResolveBootstrapEndpointsAsync(cancellationToken).ConfigureAwait(false);

        if (newEndpoints.Count == 0)
        {
            LogRebootstrapDnsNoEndpoints();
            return false;
        }

        // Try the newly resolved endpoints
        Exception? lastException = null;
        List<IKafkaConnection>? attemptedConnections = null;
        foreach ((string host, int port, IPAddress? address) in newEndpoints)
        {
            IKafkaConnection? connection = null;
            try
            {
                // Always connect by bootstrap hostname: TLS and SASL (GSSAPI) must target the name
                // the broker certificate and service principal use, never a raw IP. Each resolved
                // address, the first included, is made to lead the connection's own DNS order, so
                // addresses that accept TCP but fail the handshake are tried in turn even when
                // round-robin DNS gives the connection's lookup a different order.
                if (address is not null)
                {
                    _options.DnsResolver.MarkSuccessful(host, port, _options.ClientDnsLookup, address);
                }

                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(host, port, cancellationToken)
                    .ConfigureAwait(false);
                connection = connectionLease.Connection;

                // A connection that failed this rebootstrap is retired (see RetireRebootstrapConnection),
                // so the next address leases a fresh one. A pool that cannot retire it returns the
                // same connection, and asking it again would only repeat the previous outcome.
                attemptedConnections ??= [];
                if (attemptedConnections.Contains(connection))
                {
                    connection = null;
                    continue;
                }

                attemptedConnections.Add(connection);

                KafkaConnectionCapabilities? negotiatedCapabilities = null;
                if (connection is not IKafkaCapabilityProvider)
                {
                    negotiatedCapabilities = await NegotiateApiVersionsAsync(
                        connection,
                        cancellationToken).ConfigureAwait(false);
                }

                short metadataApiVersion = connection is IKafkaCapabilityProvider
                    ? GetNegotiatedApiVersion(
                        connection,
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                    : _metadataApiVersion;

                MetadataRequest request = CreateRefreshRequest(lookup, metadataApiVersion);

                MetadataResponse response = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                    request,
                    metadataApiVersion,
                    cancellationToken).ConfigureAwait(false);

                // A freshly resolved endpoint that still reports misrouting is not trusted.
                // Try another endpoint without adopting its capabilities, metadata, or brokers.
                if (response.ErrorCode == ErrorCode.RebootstrapRequired)
                {
                    LogRebootstrapChainSuppressed();
                    RetireRebootstrapConnection(host, port, connection);
                    continue;
                }

                ResetFinalizedFeaturesForRebootstrap();

                UpdateVersionlessCapabilities(
                    connection,
                    metadataApiVersion,
                    replaceExisting: true);

                if (negotiatedCapabilities is not null)
                {
                    ObserveClusterCapabilities(response.ClusterId, negotiatedCapabilities);
                }
                else
                {
                    ObserveClusterCapabilities(response.ClusterId, connection);
                }

                // Routes first, then the snapshot that names these brokers (see RefreshMetadataInternalAsync).
                foreach (BrokerMetadata broker in response.Brokers)
                {
                    RegisterBroker(broker.NodeId, broker.Host, broker.Port);
                }

                ApplyMetadataResponse(response, request, lookup);
                UpdateMetadataClusterId(response.ClusterId);
                PublishBrokerStatusSnapshot(response.Brokers);

                LogRebootstrapSuccessful(response.Brokers.Count, host, port);

                NotifyBrokerCountDiscovered(response.Brokers.Count);

                // The endpoint that answered the rebootstrap replaces the one that failed or
                // asked for it; otherwise the next refresh would try the stale endpoint first.
                // The connection already made the address it reached this server's DNS
                // preference, so the next connection to it starts there.
                RecordRespondingEndpoint(host, port);

                // Success - reset the rebootstrap timer
                ResetAllBrokersUnavailableTimestamp();

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsFatalMetadataError(ex))
            {
                throw; // No other broker will resolve this — surface the real cause.
            }
            catch (Exception ex)
            {
                LogRebootstrapEndpointFailed(ex, host, port);
                lastException = ex;
                if (connection is not null)
                {
                    RetireRebootstrapConnection(host, port, connection);
                }
            }
        }

        LogRebootstrapFailed(lastException);
        return false;
    }

    /// <summary>
    /// Leasing connects by bootstrap hostname, and the pool keeps one connection per hostname.
    /// Retiring the one that failed lets the next resolved address of that server get a fresh
    /// connection, which starts at the address made the DNS preference, instead of the same socket.
    /// </summary>
    private void RetireRebootstrapConnection(string host, int port, IKafkaConnection connection)
    {
        if (_connectionPool is IMetadataClusterIdentityPool identityPool)
        {
            identityPool.RetireRebootstrapConnection(host, port, connection);
        }
    }

    private void RegisterBroker(int brokerId, string host, int port)
    {
        _connectionPool.RegisterBroker(brokerId, host, port);
        Volatile.Read(ref _additionalBrokerRegistrationTarget)?.RegisterBroker(brokerId, host, port);
    }

    private void PublishBrokerStatusSnapshot(IReadOnlyList<BrokerMetadata> brokers)
    {
        int[] brokerIds = new int[brokers.Count];
        for (int i = 0; i < brokers.Count; i++)
        {
            brokerIds[i] = brokers[i].NodeId;
        }

        UpdateBrokerStatusSnapshot(_connectionPool, brokerIds);
        IConnectionPool? additionalPool = Volatile.Read(ref _additionalBrokerRegistrationTarget);
        if (additionalPool is not null)
        {
            UpdateBrokerStatusSnapshot(additionalPool, brokerIds);
        }
    }

    private static void UpdateBrokerStatusSnapshot(IConnectionPool connectionPool, int[] brokerIds)
    {
        if (connectionPool is IConnectionPoolStatusSource statusSource)
        {
            statusSource.UpdateBrokerStatusSnapshot(brokerIds);
        }
    }

    /// <summary>
    /// Re-resolves DNS for the original bootstrap servers to discover new broker IPs.
    /// Each entry keeps the bootstrap hostname to connect to; <c>Address</c> is the resolved
    /// address that connection should try first, or null when resolution found none.
    /// </summary>
    internal async ValueTask<List<(string Host, int Port, IPAddress? Address)>> ResolveBootstrapEndpointsAsync(
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<(string Host, int Port, IPAddress? Address)>();
        var resolved = new List<(string Host, int Port, IPAddress? Address)>();

        // Through a proxy, the proxy resolves broker names, so a local lookup would only
        // delay recovery on names this host may not resolve. Keep the hostnames as they are.
        if (_options.ResolveDnsThroughProxy)
        {
            foreach ((string host, int port) in _bootstrapEndpoints)
            {
                if (seen.Add((host, port, null)))
                {
                    resolved.Add((host, port, null));
                }
            }

            return resolved;
        }

        foreach ((string host, int port) in _bootstrapEndpoints)
        {
            bool resolvedAddress = false;
            try
            {
                // Apply a per-host timeout to prevent DNS hangs from blocking rebootstrap
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dnsCts.CancelAfter(s_rebootstrapDnsTimeout);
                IReadOnlyList<ClientDnsEndpoint> endpoints = await _options.DnsResolver
                    .ResolveAsync(host, port, _options.ClientDnsLookup, dnsCts.Token)
                    .ConfigureAwait(false);
                foreach (ClientDnsEndpoint endpoint in endpoints)
                {
                    resolvedAddress = true;
                    if (seen.Add((host, port, endpoint.Address)))
                    {
                        resolved.Add((host, port, endpoint.Address));
                    }
                }

                LogRebootstrapDnsResolved(host, port, endpoints.Count);
            }
            catch (Exception ex)
            {
                LogRebootstrapDnsResolutionFailed(ex, host, port);
            }

            // Without a resolved address, still try the hostname: the connection resolves it again.
            if (!resolvedAddress && seen.Add((host, port, null)))
            {
                resolved.Add((host, port, null));
            }
        }

        return resolved;
    }

    private void ResetAllBrokersUnavailableTimestamp()
    {
        Interlocked.Exchange(ref _allBrokersUnavailableSince, 0);
    }

    private async ValueTask<KafkaConnectionCapabilities> NegotiateApiVersionsAsync(
        IKafkaConnection connection,
        CancellationToken cancellationToken)
    {
        const short VersionlessConnectionApiVersionsVersion = 3;

        // Production connections negotiate during physical connection setup (v5 with the
        // expected cluster identity when one is known, otherwise v3, falling back on
        // UNSUPPORTED_VERSION). Injected connections have no capability snapshot or
        // physical-connection retry path, so keep the broadly-compatible v3 probe.
        var request = new ApiVersionsRequest
        {
            ClientSoftwareName = "dekaf",
            ClientSoftwareVersion = typeof(MetadataManager).Assembly.GetName().Version?.ToString() ?? "0.0.0"
        };

        ApiVersionsResponse response = await connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            request,
            VersionlessConnectionApiVersionsVersion,
            cancellationToken).ConfigureAwait(false);

        if (response.ErrorCode != ErrorCode.None)
        {
            throw new InvalidOperationException($"ApiVersions failed: {response.ErrorCode}");
        }

        // IMPORTANT: Build new values locally first, then update shared state atomically.
        // This prevents a race condition where GetNegotiatedApiVersion could read
        // partially-cleared state during concurrent refreshes.

        // Build local map of API versions first
        short newMetadataVersion = MetadataRequest.LowestSupportedVersion;
        var newApiVersions = new Dictionary<ApiKey, (short MinVersion, short MaxVersion)>();

        foreach (ApiVersion apiKey in response.ApiKeys)
        {
            newApiVersions[apiKey.ApiKey] = (apiKey.MinVersion, apiKey.MaxVersion);

            if (apiKey.ApiKey == ApiKey.Metadata)
            {
                newMetadataVersion = Math.Min(apiKey.MaxVersion, MetadataRequest.HighestSupportedVersion);
                if (newMetadataVersion < MetadataRequest.LowestSupportedVersion)
                {
                    newMetadataVersion = MetadataRequest.LowestSupportedVersion;
                }
            }
        }

        // Now update shared state: first add new values, then clear cache, then set version
        // The order matters: GetNegotiatedApiVersion checks cache first, then _brokerApiVersions.
        // By updating _brokerApiVersions before clearing cache, we ensure any cache miss
        // will find valid data in _brokerApiVersions.
        foreach (KeyValuePair<ApiKey, (short MinVersion, short MaxVersion)> kvp in newApiVersions)
        {
            _brokerApiVersions[kvp.Key] = kvp.Value;
        }

        // Clear negotiated cache since broker versions may have changed
        _negotiatedVersionCache.Clear();

        // Set metadata version last (acts as a signal that negotiation is complete)
        _metadataApiVersion = newMetadataVersion;

        LogNegotiatedApiVersion(_metadataApiVersion);
        return KafkaConnectionCapabilities.Create(response);
    }

    private void UpdateVersionlessCapabilities(
        IKafkaConnection connection,
        short metadataApiVersion,
        bool replaceExisting = false)
    {
        if ((!replaceExisting && _metadataApiVersion >= 0)
            || connection is not IKafkaCapabilityProvider provider)
        {
            return;
        }

        KafkaConnectionCapabilities capabilities = provider.Capabilities;
        if (replaceExisting)
        {
            _brokerApiVersions.Clear();
        }

        for (int key = 0; key < capabilities.ApiRangeCount; key++)
        {
            var apiKey = (ApiKey)key;
            if (capabilities.TryGetApiRange(apiKey, out short minVersion, out short maxVersion))
            {
                _brokerApiVersions[apiKey] = (minVersion, maxVersion);
            }
        }

        _negotiatedVersionCache.Clear();
        _metadataApiVersion = metadataApiVersion;
    }

    private void RecordRespondingEndpoint(string host, int port)
    {
        RespondingEndpoint? current = _lastRespondingEndpoint;
        if (current is null || current.Port != port || !string.Equals(current.Host, host, StringComparison.Ordinal))
        {
            _lastRespondingEndpoint = new RespondingEndpoint(host, port);
        }
    }

    private int FindLastRespondingEndpointIndex(IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints)
    {
        RespondingEndpoint? preferred = _lastRespondingEndpoint;
        if (preferred is null)
        {
            return -1;
        }

        for (int i = 0; i < endpoints.Count; i++)
        {
            (_, string host, int port) = endpoints[i];
            if (port == preferred.Port && string.Equals(host, preferred.Host, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private sealed record RespondingEndpoint(string Host, int Port);

    internal IReadOnlyList<(int BrokerId, string Host, int Port)> GetEndpointsToTry()
    {
        // Thread-safe cache check - avoid rebuilding if brokers haven't changed
        lock (_endpointCacheLock)
        {
            // Get current brokers inside lock to prevent race with _metadata.Update()
            IReadOnlyList<BrokerNode> currentBrokers = _metadata.GetBrokers();
            // Compute hash of broker data (NodeId, Host, Port) to detect any changes
            // This detects count changes, membership changes, AND host/port changes
            var hash = new HashCode();
            foreach (BrokerNode broker in currentBrokers)
            {
                hash.Add(broker.NodeId);
                hash.Add(broker.Host);
                hash.Add(broker.Port);
            }

            int currentBrokerHash = hash.ToHashCode();

            // Cache is valid if broker hash hasn't changed
            if (_cachedEndpoints is not null && _cachedBrokerHash == currentBrokerHash)
            {
                // Return cached list directly - callers only iterate, no modification
                return _cachedEndpoints;
            }

            // Build new endpoint list (allocation only when metadata changes)
            var endpoints = new List<(int BrokerId, string Host, int Port)>(
                currentBrokers.Count + _bootstrapEndpoints.Count);

            // First try known brokers, tracking seen endpoints for O(1) dedup
            var seen = new HashSet<(string Host, int Port)>();

            foreach (BrokerNode broker in currentBrokers)
            {
                (string Host, int Port) ep = (broker.Host, broker.Port);
                seen.Add(ep);
                endpoints.Add((broker.NodeId, broker.Host, broker.Port));
            }

            // Keep bootstrap servers as immediate fallback when known brokers are down.
            // KIP-1242 identity validation still rejects a bootstrap address that resolves
            // to the wrong cluster before that connection becomes usable.
            foreach ((string Host, int Port) endpoint in _bootstrapEndpoints)
            {
                if (seen.Add(endpoint))
                {
                    endpoints.Add((-1, endpoint.Host, endpoint.Port));
                }
            }

            // Update cache with new hash and endpoints
            _cachedBrokerHash = currentBrokerHash;
            _cachedEndpoints = endpoints;

            // Return cached list directly - callers only iterate, no modification
            return endpoints;
        }
    }

    private void StartBackgroundRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_backgroundRefreshGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_backgroundRefreshTask is { IsCompleted: false })
            {
                return;
            }

            _backgroundRefreshCts?.Dispose();
            _backgroundRefreshCts = new CancellationTokenSource();
            _backgroundRefreshTask = BackgroundRefreshLoopAsync(_backgroundRefreshCts.Token);
        }
    }

    private async Task BackgroundRefreshLoopAsync(CancellationToken cancellationToken)
    {
        int consecutiveFailures = 0;
        LogBackgroundRefreshStarted((long)_options.MetadataRefreshInterval.TotalMilliseconds);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.MetadataRefreshInterval, cancellationToken).ConfigureAwait(false);
                await RefreshMetadataAsync(cancellationToken).ConfigureAwait(false);
                consecutiveFailures = 0; // Reset on success
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
                break;
            }
            catch (Exception ex) when (IsFatalMetadataError(ex))
            {
                // Credentials or authorization changed mid-session: retrying forever would mask the
                // failure. Stop the background loop and require a later InitializeAsync call to
                // re-establish refresh after the caller handles the fatal error.
                _initialized = false;
                LogBackgroundMetadataRefreshFatal(ex);
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                LogBackgroundMetadataRefreshFailed(ex, consecutiveFailures);

                // Background refresh has a deliberately slower policy than individual request
                // retries: preserve the existing 5-second step and 60-second outage cap.
                int backoffMs = (int)Math.Min(consecutiveFailures * 5_000L, 60_000L);
                try
                {
                    await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposalCts.Cancel();
        _backgroundRefreshCts?.Cancel();

        await WaitForInitializationToDrainAsync().ConfigureAwait(false);
        // An InitializeAsync racing disposal can create the background CTS while we drain it.
        _backgroundRefreshCts?.Cancel();

        if (_backgroundRefreshTask is not null)
        {
            try
            {
                await _backgroundRefreshTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore errors during shutdown
            }
        }

        HasPendingDelivery = null;
        _backgroundRefreshCts?.Dispose();
        _disposalCts.Dispose();
        _initializeLock.Dispose();
        _refreshLock.Dispose();
    }

    private async ValueTask WaitForInitializationToDrainAsync()
    {
        try
        {
            await _initializeLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        SemaphoreHelper.ReleaseSafely(_initializeLock);
    }

    #region Logging

    private bool ShouldWarnAboutMetadataFailure()
    {
        return _hasSuccessfulRefresh || Volatile.Read(ref _initializationAttempt) >= BootstrapWarningAttempt;
    }

    private void LogMetadataInitializationFailed(Exception ex, int attempt, int backoffMs)
    {
        if (ShouldWarnAboutMetadataFailure())
        {
            LogMetadataInitializationFailedWarning(ex, attempt, backoffMs);
        }
        else
        {
            LogMetadataInitializationFailedDebug(ex, attempt, backoffMs);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Metadata initialization attempt {Attempt} failed, retrying in {BackoffMs}ms")]
    private partial void LogMetadataInitializationFailedDebug(Exception ex, int attempt, int backoffMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Metadata initialization attempt {Attempt} failed, retrying in {BackoffMs}ms")]
    private partial void LogMetadataInitializationFailedWarning(Exception ex, int attempt, int backoffMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Metadata initialization failed after {AttemptCount} attempts")]
    private partial void LogMetadataInitializationAbandoned(Exception ex, int attemptCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Bootstrap DNS resolution attempt {Attempt} failed; retrying in {BackoffMs}ms")]
    private partial void LogBootstrapResolutionRetry(Exception ex, int attempt, long backoffMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unable to resolve any bootstrap server after {ElapsedMs}ms")]
    private partial void LogBootstrapResolutionExpired(double elapsedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Refreshed metadata: {BrokerCount} brokers, {TopicCount} topics")]
    private partial void LogMetadataRefreshed(int brokerCount, int topicCount);

    private void RecordEndpointFailure(
        ref List<(string Host, int Port, Exception Failure)>? endpointFailures,
        Exception ex,
        string host,
        int port)
    {
        LogMetadataRefreshFailedDebug(ex, host, port);
        (endpointFailures ??= []).Add((host, port, ex));
    }

    private void LogRefreshFailedOnEveryEndpoint(List<(string Host, int Port, Exception Failure)>? endpointFailures)
    {
        if (endpointFailures is null || !ShouldWarnAboutMetadataFailure())
        {
            return;
        }

        foreach ((string host, int port, Exception failure) in endpointFailures)
        {
            LogMetadataRefreshFailedWarning(failure, host, port);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to refresh metadata from {Host}:{Port}")]
    private partial void LogMetadataRefreshFailedDebug(Exception ex, string host, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to refresh metadata from {Host}:{Port}")]
    private partial void LogMetadataRefreshFailedWarning(Exception ex, string host, int port);

    private void LogAllBrokersUnavailable(int triggerMs)
    {
        // This signal is emitted once per outage episode, so an initialization-attempt
        // threshold cannot escalate it later. A terminal initialization warning covers a
        // persistent bootstrap outage; after successful operation, a new outage is warning.
        if (_hasSuccessfulRefresh)
        {
            LogAllBrokersUnavailableWarning(triggerMs);
        }
        else
        {
            LogAllBrokersUnavailableDebug(triggerMs);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "All known brokers are unavailable. Rebootstrap will trigger after {TriggerMs}ms")]
    private partial void LogAllBrokersUnavailableDebug(int triggerMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "All known brokers are unavailable. Rebootstrap will trigger after {TriggerMs}ms")]
    private partial void LogAllBrokersUnavailableWarning(int triggerMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Rebootstrap not yet triggered. Elapsed: {ElapsedMs}ms, Trigger: {TriggerMs}ms")]
    private partial void LogRebootstrapNotYetTriggered(long elapsedMs, int triggerMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Triggering rebootstrap: re-resolving bootstrap server DNS after {ElapsedMs}ms of broker unavailability")]
    private partial void LogRebootstrapTriggered(long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broker signaled REBOOTSTRAP_REQUIRED (KIP-1102): triggering immediate rebootstrap")]
    private partial void LogBrokerInitiatedRebootstrap();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebootstrap: new broker also returned REBOOTSTRAP_REQUIRED — suppressing chained rebootstrap to prevent infinite loop")]
    private partial void LogRebootstrapChainSuppressed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebootstrap DNS resolution returned no endpoints")]
    private partial void LogRebootstrapDnsNoEndpoints();

    [LoggerMessage(Level = LogLevel.Information, Message = "Rebootstrap successful: discovered {BrokerCount} brokers via {Host}:{Port}")]
    private partial void LogRebootstrapSuccessful(int brokerCount, string host, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebootstrap: failed to connect to resolved endpoint {Host}:{Port}")]
    private partial void LogRebootstrapEndpointFailed(Exception ex, string host, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebootstrap failed: could not connect to any resolved endpoint")]
    private partial void LogRebootstrapFailed(Exception? ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Rebootstrap DNS resolution for {Host}:{Port} returned {Count} addresses")]
    private partial void LogRebootstrapDnsResolved(string host, int port, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebootstrap DNS resolution failed for {Host}:{Port}")]
    private partial void LogRebootstrapDnsResolutionFailed(Exception ex, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Negotiated Metadata API version: {Version}")]
    private partial void LogNegotiatedApiVersion(short version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Brokers returned conflicting finalized feature state for epoch {Epoch}")]
    private partial void LogConflictingFinalizedFeatures(long epoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background metadata refresh failed (attempt {Attempt}), continuing with existing metadata")]
    private partial void LogBackgroundMetadataRefreshFailed(Exception exception, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Background metadata refresh hit a fatal authentication/authorization error; stopping background refresh (foreground operations will surface it)")]
    private partial void LogBackgroundMetadataRefreshFatal(Exception exception);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Metadata cache hit for {Topic}-{Partition}")]
    private partial void LogMetadataCacheHit(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Metadata cache miss for {Topic}-{Partition}, triggering refresh")]
    private partial void LogMetadataCacheMiss(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Metadata refresh requested")]
    private partial void LogMetadataRefreshRequested();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Metadata refresh for topic {Topic} failed; retrying in {Delay}ms while the caller's max.block.ms budget lasts")]
    private partial void LogTopicMetadataRefreshFailed(Exception exception, string topic, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Metadata refresh for topic {Topic} still failing (attempt {Attempt}); retrying in {Delay}ms")]
    private partial void LogTopicMetadataRefreshRetry(Exception exception, string topic, int delay, int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Metadata refresh skipped — all requested topics already cached")]
    private partial void LogMetadataRefreshSkippedCacheHit();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Background metadata refresh loop started with interval {IntervalMs}ms")]
    private partial void LogBackgroundRefreshStarted(long intervalMs);

    #endregion
}

/// <summary>
/// Options for metadata management.
/// </summary>
public sealed class MetadataOptions
{
    private bool _resolveDnsThroughProxy;

    /// <summary>
    /// Maximum time in milliseconds spent retrying initial bootstrap DNS resolution.
    /// This KIP-909 budget is independent of metadata initialization and request timeouts.
    /// Default is 120000 (2 minutes); Kafka 4.4 defaults to 0. Zero resolves once with no deadline.
    /// </summary>
    public int BootstrapResolveTimeoutMs
    {
        get; init;
    } = 120000;

    /// <summary>
    /// Interval for background metadata refresh.
    /// Metadata is never considered stale - it refreshes periodically and swaps in silently.
    /// Default matches Confluent's metadata.max.age.ms (15 minutes).
    /// </summary>
    /// <remarks>
    /// When <see cref="EnableBackgroundRefresh"/> is true, must be at least one millisecond and at most
    /// 4,294,967,294 milliseconds (about 49.7 days). The .NET Standard 2.0 build allows at most
    /// 2,147,483,647 milliseconds (about 24.8 days). Client constructors throw
    /// <see cref="ArgumentOutOfRangeException"/> for a value outside this range.
    /// </remarks>
    public TimeSpan MetadataRefreshInterval
    {
        get; init;
    } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether to enable background metadata refresh.
    /// </summary>
    public bool EnableBackgroundRefresh
    {
        get; init;
    } = true;

    /// <summary>
    /// Client constructors call this before they create a connection pool, which starts a background timer.
    /// </summary>
    internal void ValidateRefreshInterval()
    {
        if (EnableBackgroundRefresh)
        {
            ConnectionOptionValidation.ValidateMetadataMaxAge(MetadataRefreshInterval, nameof(MetadataRefreshInterval));
        }
    }

    /// <summary>
    /// Whether topic metadata lookups ask the broker to auto-create missing topics.
    /// The broker creates a topic only when its <c>auto.create.topics.enable</c> is also true.
    /// Defaults to true for producer lookups. Consumers and admin topic descriptions default to false.
    /// </summary>
    public bool AllowAutoTopicCreation
    {
        get
        {
            return ConfiguredAllowAutoTopicCreation ?? true;
        }
        init
        {
            ConfiguredAllowAutoTopicCreation = value;
        }
    }

    internal bool? ConfiguredAllowAutoTopicCreation
    {
        get; init;
    }

    /// <summary>
    /// Strategy for recovering cluster metadata when all known brokers become unavailable.
    /// Default is <see cref="MetadataRecoveryStrategy.Rebootstrap"/>.
    /// </summary>
    public MetadataRecoveryStrategy MetadataRecoveryStrategy
    {
        get; init;
    } = MetadataRecoveryStrategy.Rebootstrap;

    /// <summary>
    /// Whether new broker connections include the expected cluster and node identity (KIP-1242).
    /// Disabled when <see cref="MetadataRecoveryStrategy"/> is <see cref="MetadataRecoveryStrategy.None"/>.
    /// </summary>
    public bool MetadataClusterCheckEnabled
    {
        get; init;
    } = true;

    /// <summary>
    /// How long in milliseconds to wait before triggering a rebootstrap when all known brokers
    /// are unavailable. Only applies when <see cref="MetadataRecoveryStrategy"/> is
    /// <see cref="MetadataRecoveryStrategy.Rebootstrap"/>.
    /// Default is 300000 (5 minutes).
    /// </summary>
    public int MetadataRecoveryRebootstrapTriggerMs
    {
        get; init;
    } = 300000;

    /// <summary>
    /// Controls how bootstrap and broker hostnames are resolved before connecting.
    /// </summary>
    public ClientDnsLookup ClientDnsLookup
    {
        get; init;
    } = ClientDnsLookup.UseAllDnsIps;

    /// <summary>
    /// Whether the connection transport resolves broker hostnames through a proxy.
    /// </summary>
    internal bool ResolveDnsThroughProxy
    {
        get
        {
            return _resolveDnsThroughProxy;
        }
        init
        {
            _resolveDnsThroughProxy = value;
        }
    }

    /// <summary>
    /// DNS resolver used when re-resolving bootstrap endpoints. Internal for deterministic tests.
    /// </summary>
    internal ClientDnsEndpointResolver DnsResolver
    {
        get; init;
    } = ClientDnsEndpointResolver.Default;

    /// <summary>
    /// Initial retry backoff in milliseconds for metadata initialization.
    /// Matches Java client's retry.backoff.ms. Default is 100ms.
    /// </summary>
    public int RetryBackoffMs
    {
        get; init;
    } = 100;

    /// <summary>
    /// Maximum retry backoff in milliseconds for metadata initialization.
    /// Matches Java client's retry.backoff.max.ms. Default is 1000ms.
    /// </summary>
    public int RetryBackoffMaxMs
    {
        get; init;
    } = 1000;

    /// <summary>
    /// Total time budget in milliseconds for the initial metadata fetch. Initialization
    /// keeps retrying retriable failures with exponential backoff until this deadline,
    /// then throws <see cref="Errors.KafkaTimeoutException"/>. Matches the Java client,
    /// where the first send blocks up to max.block.ms (60s) while metadata is fetched.
    /// Default is 60000 (60 seconds). The producer maps its MaxBlockMs setting here.
    /// </summary>
    public int InitTimeoutMs
    {
        get; init;
    } = 60000;

    /// <summary>
    /// Optional cap on the number of retries for the initial metadata fetch. By default
    /// initialization is bounded by <see cref="InitTimeoutMs"/> alone; set this to make
    /// it give up after a fixed number of attempts instead, rethrowing the last failure.
    /// </summary>
    public int MaxInitRetries
    {
        get; init;
    } = int.MaxValue;

    /// <summary>Applies transport DNS routing without mutating caller-owned metadata options.</summary>
    internal MetadataOptions WithProxyDnsResolution(bool resolveDnsThroughProxy)
    {
        if (_resolveDnsThroughProxy == resolveDnsThroughProxy)
        {
            return this;
        }

        var copy = (MetadataOptions)MemberwiseClone();
        copy._resolveDnsThroughProxy = resolveDnsThroughProxy;
        return copy;
    }
}
