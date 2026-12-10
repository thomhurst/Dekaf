using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;
#if !NET9_0_OR_GREATER
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.ShareConsumer;

/// <summary>
/// Handles share group coordination using the ShareGroupHeartbeat API (KIP-932).
/// State machine: Unjoined → Joining → Stable. The broker performs partition assignment
/// server-side for share groups. Simpler than ConsumerCoordinator — no offset management,
/// no rebalance listener, no static member support.
/// </summary>
internal sealed partial class ShareConsumerCoordinator : IAsyncDisposable
{
    private readonly ShareConsumerOptions _options;
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly ILogger _logger;

    private volatile int _coordinatorId = -1;
    private volatile string? _memberId;
    private volatile int _memberEpoch;
    // Set when LeaveGroupAsync ended the membership and cleared by the next heartbeat, so a
    // second leave (CloseAsync after Unsubscribe) does not send another -1 heartbeat.
    private volatile bool _leftGroup;
    // Volatile ensures cross-thread visibility of the reference. Thread-safety relies on
    // all writes replacing the reference entirely (never in-place mutation).
    private volatile HashSet<TopicPartition> _assignedPartitions = [];
    // The latest broker assignment while it names topic IDs that metadata cannot resolve yet;
    // null otherwise, so a steady heartbeat pays one field read.
    private volatile ShareGroupHeartbeatAssignment? _unresolvedAssignment;
    // The metadata snapshot _unresolvedAssignment was last resolved against. Every metadata update
    // swaps the snapshot, so a heartbeat processes the assignment again only after metadata
    // changed, whichever topic IDs it resolved or lost.
    private ClusterMetadataSnapshot? _unresolvedSnapshot;
    // Names of _unresolvedAssignment's topics that resolved at least once, so a snapshot that
    // briefly leaves one out does not revoke its partitions; null while nothing is pending.
    private IReadOnlyDictionary<Guid, string>? _unresolvedResolvedNames;
    // How long _unresolvedAssignment has waited for its unknown topic IDs, for logging them.
    private readonly PendingAssignmentWait _pendingAssignmentWait = new();
    // Refreshes metadata for an unresolved assignment off the heartbeat path, rate-limited.
    private readonly UnresolvedAssignmentMetadataRefresher _unresolvedRefresher;
    // Completed when a refresh ends while an assignment is unresolved, so the heartbeat loop
    // applies what it resolved instead of waiting a whole heartbeat interval. The loop replaces
    // it once it wakes, which happens only while an assignment is unresolved.
    private TaskCompletionSource _unresolvedAssignmentRefreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _heartbeatGuard = new();
    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;

    private volatile CoordinatorState _state = CoordinatorState.Unjoined;
    private long _lastSuccessfulHeartbeatTimestamp;
    private string? _lastHeartbeatFailure;
    private int _disposed;
    // Whether the join in progress has counted its completed rebalance. The assignment path
    // counts one whose heartbeat carried partitions; a join that ends without any counts at
    // Stable instead. Written only under _lock or by that join's own heartbeats.
    private bool _joinRebalanceRecorded;
    // Whether the rebalance of the pending _unresolvedAssignment was counted already. Processing
    // it again once metadata resolves more of its topics is not another rebalance. A flag rather
    // than a reference, so nothing keeps a resolved assignment alive.
    private bool _unresolvedAssignmentCounted;
    private TaskCompletionSource<bool>? _assignmentChanged;
    private readonly Func<int> _getCoordinationConnectionIndex;
    // Where the next coordinator lookup starts. It rests on the last broker that answered, so a
    // broker that refuses or black-holes connections is not tried first by every lookup.
    private int _coordinatorLookupCursor;

    private volatile int _heartbeatIntervalMs;
    private volatile HashSet<string>? _subscribedTopics;
    private int _subscriptionVersion;
    private int _acknowledgedSubscriptionVersion;

    internal static int GetCoordinationConnectionIndex(int connectionsPerBroker)
    {
        return connectionsPerBroker - 1;
    }

    internal static int GetWaitForAssignmentDelayMs(int heartbeatIntervalMs)
    {
        return Math.Max(heartbeatIntervalMs, 1);
    }

    private readonly ShareConsumerTelemetryMetrics? _telemetryMetrics;

    public ShareConsumerCoordinator(
        ShareConsumerOptions options,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILogger? logger = null,
        Func<int>? getConnectionCount = null,
        ShareConsumerTelemetryMetrics? telemetryMetrics = null)
    {
        _telemetryMetrics = telemetryMetrics;
        _options = options;
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _getCoordinationConnectionIndex = getConnectionCount is not null
            ? () => GetCoordinationConnectionIndex(getConnectionCount())
            : () => GetCoordinationConnectionIndex(options.ConnectionsPerBroker);
        _heartbeatIntervalMs = options.HeartbeatIntervalMs;
        _unresolvedRefresher = new UnresolvedAssignmentMetadataRefresher(
            RefreshAssignmentMetadataAsync,
            _logger,
            options.RetryBackoffMs,
            options.RetryBackoffMaxMs,
            OnUnresolvedAssignmentRefreshed);
    }

    // A push samples membership without taking the coordination lock. Suppress identities
    // during joining, fencing, disposal, or an observed epoch/identity transition.
    internal string? CaptureTelemetryMemberId()
    {
        int epoch = _memberEpoch;
        string? memberId = _memberId;
        return epoch > 0 && _state == CoordinatorState.Stable &&
            Volatile.Read(ref _disposed) == 0 && _memberEpoch == epoch &&
            ReferenceEquals(memberId, _memberId)
                ? memberId
                : null;
    }

    public string? MemberId => _memberId;
    public int MemberEpoch => _memberEpoch;
    public CoordinatorState State => _state;
    public TopicPartitionSet Assignment => _assignedPartitions;

    // Allocate only when a poll waits for assignment or leader recovery. Subscribe to the
    // signal before rechecking state so updates racing waiter registration cannot be lost.
    internal Task GetAssignmentChangeTask()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource<bool>? pending = Volatile.Read(ref _assignmentChanged);
        if (pending is not null)
        {
            return pending.Task;
        }

        var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = Interlocked.CompareExchange(ref _assignmentChanged, created, null) ?? created;
        if (Volatile.Read(ref _disposed) != 0)
        {
            NotifyAssignmentChange();
        }

        return pending.Task;
    }

    internal void NotifyAssignmentChange()
    {
        Interlocked.Exchange(ref _assignmentChanged, null)?.TrySetResult(true);
    }

    // Subscription snapshots are immutable after publication. The consumer compares
    // contents on Subscribe, keeping this work out of the stable per-poll path.
    internal void UpdateSubscription(HashSet<string> topics)
    {
        _subscribedTopics = topics;
        Interlocked.Increment(ref _subscriptionVersion);
        NotifyAssignmentChange();
    }

    internal ConsumerGroupStatus CaptureGroupStatus()
    {
        HashSet<TopicPartition> assignment = _assignedPartitions;
        long lastHeartbeatTimestamp = Volatile.Read(ref _lastSuccessfulHeartbeatTimestamp);
        return new ConsumerGroupStatus
        {
            HasConsumerGroup = true,
            State = _state,
            CoordinatorId = _coordinatorId,
            MemberId = _memberId,
            GenerationOrMemberEpoch = _memberEpoch,
            HeartbeatInterval = TimeSpan.FromMilliseconds(Math.Max(_heartbeatIntervalMs, 1)),
            TimeSinceLastHeartbeat = lastHeartbeatTimestamp == 0
                ? null
                : Stopwatch.GetElapsedTime(lastHeartbeatTimestamp),
            LastHeartbeatFailure = Volatile.Read(ref _lastHeartbeatFailure),
            Assignment = KafkaClientStatusFactory.CopyAssignment(assignment, assignment.Count)
        };
    }

    /// <summary>
    /// Forces the coordinator to rejoin the group on the next
    /// <see cref="EnsureActiveGroupAsync"/> call.
    /// </summary>
    internal void RequestRejoin()
    {
        _state = CoordinatorState.Unjoined;
        NotifyAssignmentChange();
    }

    /// <summary>
    /// Ensures the share consumer has joined the group.
    /// </summary>
    public async ValueTask EnsureActiveGroupAsync(
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ShareConsumerCoordinator));
        }

        if (_state == CoordinatorState.Stable)
        {
            return;
        }

        await EnsureActiveGroupCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the coordinator as unknown, forcing re-discovery on next operation.
    /// </summary>
    private void MarkCoordinatorUnknown()
    {
        _coordinatorId = -1;
        _state = CoordinatorState.Unjoined;
        NotifyAssignmentChange();
    }

    /// <summary>
    /// The coordinator answers GROUP_ID_NOT_FOUND to a heartbeat with a nonzero epoch when the
    /// group was deleted after the member's session expired. Only an epoch-0 join recreates it.
    /// </summary>
    private bool IsGroupDeletedUnderMember(ErrorCode? errorCode)
    {
        return errorCode == ErrorCode.GroupIdNotFound && _memberEpoch != 0;
    }

    private static bool IsRetriableCoordinatorError(ErrorCode? errorCode)
    {
        return errorCode is ErrorCode.NotCoordinator
            or ErrorCode.CoordinatorNotAvailable
            or ErrorCode.CoordinatorLoadInProgress;
    }

    /// <summary>
    /// Classifies a failed join attempt. Transport and connection-setup failures (a coordinator
    /// that refuses or resets connections, a socket that died mid-request, DNS, setup timeouts)
    /// are retried with backoff until the join timeout: the coordinator may be restarting or
    /// may have moved. Typed group errors have dedicated handlers; broker-version,
    /// authentication and authorization failures are fatal.
    /// </summary>
    /// <remarks>
    /// Does not look at the caller's token: a failure that lands after cancellation must still be
    /// caught so the loop reports <see cref="OperationCanceledException"/> rather than a raw
    /// socket exception. A connection retired by pool churn is retried only while this
    /// coordinator is alive, so the loop cannot spin under the state lock against a disposed pool.
    /// </remarks>
    private bool IsRetriableJoinFailure(Exception exception)
    {
        return TransportFailureClassifier.IsRetriable(
            exception,
            TransportRetryPolicy.GroupJoin,
            ownerDisposed: Volatile.Read(ref _disposed) != 0);
    }

    private async ValueTask FindCoordinatorAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0)
        {
            // A graceful broker shutdown can publish an empty broker list. Refresh from
            // bootstrap before discovery; a still-empty snapshot is a retriable coordinator
            // failure that the join deadline and heartbeat session window already bound.
            await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, cancellationToken)
                .ConfigureAwait(false);
            brokers = _metadataManager.Metadata.GetBrokers();
            if (brokers.Count == 0)
            {
                throw new GroupException(ErrorCode.CoordinatorNotAvailable,
                    "No brokers available for share coordinator discovery")
                {
                    GroupId = _options.GroupId
                };
            }
        }

        var request = new FindCoordinatorRequest
        {
            Key = _options.GroupId,
            KeyType = CoordinatorType.Group
        };

        const int MaxRetries = 5;
        int cursor = Volatile.Read(ref _coordinatorLookupCursor);

        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            // The cursor outlives this call: a lookup that fails against a dead broker advances
            // it, so the join loop's next lookup asks a different broker instead of the same one.
            BrokerNode broker = brokers[(int)((uint)(cursor + attempt) % (uint)brokers.Count)];
            Volatile.Write(ref _coordinatorLookupCursor, cursor + attempt + 1);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                broker.NodeId, _getCoordinationConnectionIndex(), cancellationToken)
                .ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            short findCoordinatorVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.FindCoordinator,
                FindCoordinatorRequest.LowestSupportedVersion,
                FindCoordinatorRequest.HighestSupportedVersion);

            FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                request,
                findCoordinatorVersion,
                cancellationToken).ConfigureAwait(false);

            if (response.Coordinators.Count == 0)
            {
                throw new GroupException(ErrorCode.CoordinatorNotAvailable,
                    "FindCoordinator returned an empty Coordinators array")
                {
                    GroupId = _options.GroupId
                };
            }

            Coordinator coordinator = response.Coordinators[0];
            ErrorCode errorCode = coordinator.ErrorCode;
            int nodeId = coordinator.NodeId;
            string host = coordinator.Host;
            int port = coordinator.Port;

            if (errorCode == ErrorCode.CoordinatorNotAvailable ||
                errorCode == ErrorCode.CoordinatorLoadInProgress)
            {
                if (attempt == MaxRetries - 1)
                {
                    break;
                }

                int retryDelayMs = CalculateRequestRetryBackoff(attempt + 1);
                LogCoordinatorNotAvailableRetry(attempt + 1, MaxRetries, retryDelayMs);

                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (errorCode != ErrorCode.None)
            {
                throw new GroupException(errorCode, $"FindCoordinator failed: {errorCode}")
                {
                    GroupId = _options.GroupId
                };
            }

            // Route first, then publish the ID: a concurrent reader of _coordinatorId must never
            // find the pool still considers the coordinator unknown.
            _connectionPool.RegisterBroker(nodeId, host, port);
            _coordinatorId = nodeId;
            // Rest on the broker that answered.
            Volatile.Write(ref _coordinatorLookupCursor, cursor + attempt);

            LogFoundCoordinator(nodeId, _options.GroupId);
            return;
        }

        throw new GroupException(ErrorCode.CoordinatorNotAvailable,
            $"FindCoordinator failed after {MaxRetries} retries: CoordinatorNotAvailable")
        {
            GroupId = _options.GroupId
        };
    }

    private int CalculateRequestRetryBackoff(int failureCount)
    {
        return ExponentialRetryBackoff.CalculateDelayMilliseconds(
            _options.RetryBackoffMs,
            _options.RetryBackoffMaxMs,
            failureCount);
    }

    internal static TimeSpan GetJoinRetryDelay(
        int retryDelayMs,
        TimeSpan elapsed,
        TimeSpan joinTimeout)
    {
        TimeSpan remaining = joinTimeout - elapsed;
        return remaining <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Min(retryDelayMs, remaining.TotalMilliseconds));
    }

    private Task DelayForJoinRetryAsync(
        int failureCount,
        long startedAt,
        TimeSpan joinTimeout,
        CancellationToken cancellationToken)
    {
        return Task.Delay(
            GetJoinRetryDelay(
                CalculateRequestRetryBackoff(failureCount),
                Stopwatch.GetElapsedTime(startedAt),
                joinTimeout),
            cancellationToken);
    }

    /// <summary>
    /// Serializes heartbeat loop starts to prevent concurrent callers from orphaning a loop.
    /// </summary>
    private async ValueTask StartHeartbeatCoreAsync(int intervalMs)
    {
        Task? oldTask;
        CancellationTokenSource? oldCts;

        lock (_heartbeatGuard)
        {
            // A leave that took the coordination lock after this join released it left Stable
            // before stopping the heartbeat loop. Starting one now would outlive the membership.
            if (_state != CoordinatorState.Stable)
            {
                return;
            }

            oldCts = _heartbeatCts;
            oldTask = _heartbeatTask;

            LogHeartbeatStarted(intervalMs);

            _heartbeatCts = new CancellationTokenSource();
            _heartbeatTask = HeartbeatLoopAsync(_heartbeatCts.Token);
        }

        if (oldCts is not null)
        {
            await oldCts.CancelAsync().ConfigureAwait(false);

            if (oldTask is not null)
            {
                try
                {
                    await oldTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cancellation/timeout exceptions from old heartbeat
                }
            }

            oldCts.Dispose();
        }
    }

    /// <summary>
    /// Resets the membership to the pre-join state. The member ID is kept, as in the Java client,
    /// so a later subscription rejoins at epoch 0 under the same client-generated ID.
    /// </summary>
    private void ResetMemberState()
    {
        _memberEpoch = 0;
        _assignedPartitions = [];
        DropUnresolvedAssignment();
        _state = CoordinatorState.Unjoined;
        NotifyAssignmentChange();
    }

    /// <summary>
    /// Sends a ShareGroupHeartbeat request and processes the response.
    /// </summary>
    /// <param name="coordinatorId">
    /// The coordinator the caller discovered, captured by the caller rather than read from
    /// <see cref="_coordinatorId"/> here: a heartbeat loop that fails concurrently invalidates
    /// that field, and leasing broker -1 would surface as an unknown-broker failure.
    /// </param>
    private async ValueTask SendShareGroupHeartbeatAsync(
        int coordinatorId,
        CancellationToken cancellationToken)
    {
        using KafkaConnectionLease connectionLease = await LeaseHeartbeatConnectionAsync(coordinatorId, cancellationToken)
            .ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;

        int memberEpoch = _memberEpoch;
        // Capture the version before the immutable snapshot. Replacements during this
        // request remain pending, and failures never acknowledge their version.
        int subscriptionVersion = Volatile.Read(ref _subscriptionVersion);
        HashSet<string>? subscription = _subscribedTopics;
        // Unsubscribe may race coordinator discovery or an in-flight join. Kafka rejects
        // an empty epoch-zero subscription, so let the polling loop observe unsubscribe.
        if (memberEpoch == 0 && subscription is not { Count: > 0 })
        {
            return;
        }

        // Share groups always use client-generated UUID v4 member IDs.
        // Generate once when _memberId is null; subsequent heartbeats reuse the stored ID.
        _memberId ??= Guid.NewGuid().ToString();
        _leftGroup = false;

        List<string>? subscribedTopics = (memberEpoch == 0 || subscriptionVersion != Volatile.Read(ref _acknowledgedSubscriptionVersion))
            ? subscription?.ToList() : null;

        var request = new ShareGroupHeartbeatRequest
        {
            GroupId = _options.GroupId,
            MemberId = _memberId,
            MemberEpoch = memberEpoch,
            RackId = memberEpoch == 0 ? _options.RackId : null,
            SubscribedTopicNames = subscribedTopics
        };

        ShareGroupHeartbeatResponse response;
        try
        {
            short version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.ShareGroupHeartbeat,
                ShareGroupHeartbeatRequest.LowestSupportedVersion,
                ShareGroupHeartbeatRequest.HighestSupportedVersion);
            long heartbeatStarted = _telemetryMetrics?.HeartbeatStarted() ?? -1;
            response = await connection.SendAsync<ShareGroupHeartbeatRequest, ShareGroupHeartbeatResponse>(
                request, version, cancellationToken).ConfigureAwait(false);
            _telemetryMetrics?.HeartbeatCompleted(heartbeatStarted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _lastHeartbeatFailure, ex.Message);
            throw;
        }

        if (response.ErrorCode != ErrorCode.None)
        {
            try
            {
                HandleShareGroupHeartbeatError(response);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastHeartbeatFailure, ex.Message);
                throw;
            }
        }

        Volatile.Write(ref _acknowledgedSubscriptionVersion, subscriptionVersion);

        Volatile.Write(ref _lastSuccessfulHeartbeatTimestamp, Stopwatch.GetTimestamp());
        Volatile.Write(ref _lastHeartbeatFailure, null);

        if (response.MemberId is not null)
        {
            _memberId = response.MemberId;
        }

        if (response.MemberEpoch != _memberEpoch)
        {
            LogMemberEpochUpdated(response.MemberEpoch);
            _memberEpoch = response.MemberEpoch;
        }

        if (response.HeartbeatIntervalMs > 0)
        {
            _heartbeatIntervalMs = response.HeartbeatIntervalMs;
        }

        // The broker sends an assignment only when it changes. One that names a topic this
        // client's metadata does not know yet (created after the last refresh) is published
        // without that topic and stays pending; a background metadata refresh runs meanwhile, and
        // a later heartbeat processes it again once metadata resolves more of its topics.
        // A heartbeat without an assignment, and nothing pending, reads one field more than before.
        ShareGroupHeartbeatAssignment? assignment = response.Assignment;
        if (assignment is null)
        {
            if (_unresolvedAssignment is null)
            {
                return;
            }

            assignment = GetPendingAssignmentToRetry();
            if (assignment is null)
            {
                return;
            }
        }

        ProcessShareGroupAssignment(assignment);
    }

    /// <summary>
    /// The pending unresolved assignment, once metadata has changed since it was last resolved
    /// or its unknown topics are due their Warning; null otherwise. While metadata is unchanged
    /// its unknown topics are still unknown, so this only asks for a background refresh
    /// (rate-limited) instead of waiting for one: the
    /// heartbeat keeps its cadence. Runs only while an assignment is pending.
    /// </summary>
    private ShareGroupHeartbeatAssignment? GetPendingAssignmentToRetry()
    {
        ShareGroupHeartbeatAssignment? pending = _unresolvedAssignment;
        if (pending is null)
        {
            return null;
        }

        if (ReferenceEquals(_metadataManager.Metadata.CaptureSnapshot(), Volatile.Read(ref _unresolvedSnapshot)))
        {
            _unresolvedRefresher.Request();
            // Once, when the wait becomes overdue: a pass over the same snapshot changes nothing
            // but logs the Warning, which a topic stuck behind failing refreshes still needs.
            return _pendingAssignmentWait.IsWarningDue() ? pending : null;
        }

        return pending;
    }

    internal IEnumerable<string> GetMetadataTopics()
    {
        IReadOnlyCollection<string>? subscription = _subscribedTopics;
        IEnumerable<string> topics = MetadataManager.GetConsumerTopics(subscription ?? [], _assignedPartitions);
        ShareGroupHeartbeatAssignment? pending = _unresolvedAssignment;
        return pending is null
            ? topics
            : PendingAssignmentTopics.IncludeResolvedNames(topics, _metadataManager.Metadata.CaptureSnapshot(),
                pending.TopicPartitions.Select(static topic => topic.TopicId));
    }

    private ValueTask RefreshAssignmentMetadataAsync(CancellationToken cancellationToken)
    {
        ShareGroupHeartbeatAssignment? pending = _unresolvedAssignment;
        if (pending is null)
        {
            return ValueTask.CompletedTask;
        }

        Guid[] topicIds = pending.TopicPartitions.Select(static topic => topic.TopicId).ToArray();
        return _metadataManager.RefreshAssignmentMetadataAsync(topicIds, cancellationToken);
    }

    private void OnUnresolvedAssignmentRefreshed()
    {
        if (_unresolvedAssignment is not null)
        {
            Volatile.Read(ref _unresolvedAssignmentRefreshed).TrySetResult();
        }
    }

    /// <summary>
    /// The names every resolvable topic of a still-pending assignment resolved to. Runs only while
    /// an assignment is unresolved.
    /// </summary>
    private static Dictionary<Guid, string> CollectResolvedNames(
        ClusterMetadataSnapshot snapshot,
        IReadOnlyDictionary<Guid, string>? resolvedNames,
        IReadOnlyList<ShareGroupHeartbeatTopicPartitions> topics)
    {
        var names = new Dictionary<Guid, string>(topics.Count);
        for (int i = 0; i < topics.Count; i++)
        {
            if (PendingAssignmentTopics.TryResolve(snapshot, resolvedNames, topics[i].TopicId, out string? name))
            {
                names[topics[i].TopicId] = name;
            }
        }

        return names;
    }

    /// <summary>
    /// The latest background refresh for an unresolved assignment. Lets tests wait for it.
    /// </summary>
    internal Task UnresolvedAssignmentRefreshTask => _unresolvedRefresher.Current;

    /// <summary>
    /// Whether an assignment-recovery refresh request waits to start. Lets tests observe it.
    /// </summary>
    internal bool HasQueuedUnresolvedRefresh => _unresolvedRefresher.HasPendingRequest;

    internal bool HasUnresolvedAssignment => _unresolvedAssignment is not null;

    /// <summary>
    /// How long an assignment's topic ID stays unknown before it is logged at Warning. Tests shorten it.
    /// </summary>
    internal TimeSpan UnresolvedTopicWarningDelay
    {
        get
        {
            return _pendingAssignmentWait.WarningDelay;
        }
        set
        {
            _pendingAssignmentWait.WarningDelay = value;
        }
    }

    /// <summary>
    /// A fenced epoch ends the membership the pending assignment belonged to. Dropping it keeps a
    /// rejoin that answers without an assignment from publishing partitions the new membership
    /// was never given.
    /// </summary>
    private void FenceMemberEpoch()
    {
        _memberEpoch = 0;
        // A fenced member owns nothing. The rejoin starts from epoch 0 and becomes Stable on
        // its first successful heartbeat even when that carries no assignment, so partitions
        // kept from the fenced membership would be exposed and fetched as its own.
        _assignedPartitions = [];
        DropUnresolvedAssignment();
        _state = CoordinatorState.Unjoined;
        NotifyAssignmentChange();
    }

    /// <summary>
    /// Forgets the pending assignment of a membership that ended. Resetting the refresher keeps a
    /// refresh still running for it from starting a follow-up for nothing.
    /// </summary>
    private void DropUnresolvedAssignment()
    {
        _unresolvedAssignment = null;
        _unresolvedResolvedNames = null;
        _unresolvedRefresher.Reset();
    }

    private async ValueTask<KafkaConnectionLease> LeaseHeartbeatConnectionAsync(
        int coordinatorId,
        CancellationToken cancellationToken)
    {
        var connectionLease = default(KafkaConnectionLease);
        try
        {
            connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                coordinatorId, _getCoordinationConnectionIndex(), cancellationToken)
                .ConfigureAwait(false);
            if (!_metadataManager.HasApiKey(connectionLease.Connection, ApiKey.ShareGroupHeartbeat))
            {
                throw new BrokerVersionException(
                    "The target Kafka broker does not support the ShareGroupHeartbeat API " +
                    "(KIP-932, introduced in Kafka 4.0). Share group consumption requires Kafka 4.0 or later.");
            }

            return connectionLease;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            connectionLease.Dispose();
            Volatile.Write(ref _lastHeartbeatFailure, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Throws an appropriate exception for ShareGroupHeartbeat error codes.
    /// Does NOT mutate coordinator state — callers own state transitions.
    /// </summary>
    private void HandleShareGroupHeartbeatError(ShareGroupHeartbeatResponse response)
    {
        throw response.ErrorCode switch
        {
            ErrorCode.UnknownMemberId => new GroupException(response.ErrorCode,
                $"ShareGroupHeartbeat: unknown member ID (fenced): {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            ErrorCode.FencedMemberEpoch => new GroupException(response.ErrorCode,
                $"ShareGroupHeartbeat: fenced member epoch: {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            _ => new GroupException(response.ErrorCode,
                $"ShareGroupHeartbeat failed: {response.ErrorCode} - {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            }
        };
    }

    /// <summary>
    /// Processes a ShareGroupHeartbeat assignment response, resolving topic UUIDs to names.
    /// </summary>
    private void ProcessShareGroupAssignment(ShareGroupHeartbeatAssignment assignment)
    {
        // An unchanged empty assignment (an idle member's steady state) stays a few field reads:
        // the resolution work lives in a separate method so this path pays none of its frame setup.
        if (assignment.TopicPartitions.Count == 0 && _assignedPartitions.Count == 0 && _unresolvedAssignment is null)
        {
            return;
        }

        ProcessShareGroupAssignmentCore(assignment);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ProcessShareGroupAssignmentCore(ShareGroupHeartbeatAssignment assignment)
    {
        var newAssignment = new HashSet<TopicPartition>();
        bool retry = ReferenceEquals(assignment, _unresolvedAssignment);
        bool counted = retry && _unresolvedAssignmentCounted;
        // Resolve against one snapshot, recorded below: an update during processing makes the next
        // heartbeat process the assignment again.
        ClusterMetadataSnapshot snapshot = _metadataManager.Metadata.CaptureSnapshot();
        // A topic this pending assignment already resolved keeps its name if the snapshot drops it.
        IReadOnlyDictionary<Guid, string>? resolvedNames = retry ? _unresolvedResolvedNames : null;
        int unknownTopics = 0;
        // A topic created moments ago is routine: Debug when first seen, one Warning if it stays
        // unknown, and a note naming it once it resolves.
        bool warnUnresolved = retry && _pendingAssignmentWait.IsWarningDue();

        foreach (ShareGroupHeartbeatTopicPartitions tp in assignment.TopicPartitions)
        {
            if (!PendingAssignmentTopics.TryResolve(snapshot, resolvedNames, tp.TopicId, out string? topicName))
            {
                if (!retry)
                {
                    LogUnknownTopicIdInAssignment(tp.TopicId);
                }
                else if (warnUnresolved)
                {
                    LogUnknownTopicIdStillUnresolved(tp.TopicId, _pendingAssignmentWait.ElapsedMs);
                }

                unknownTopics++;
                continue;
            }

            // The pending assignment's earlier passes resolved every name it kept, so a name not
            // among them was unknown until now.
            if (retry && resolvedNames?.ContainsKey(tp.TopicId) != true)
            {
                LogUnknownTopicIdResolved(tp.TopicId, topicName);
            }

            foreach (int partition in tp.Partitions)
            {
                newAssignment.Add(new TopicPartition(topicName, partition));
            }
        }

        if (unknownTopics > 0)
        {
            if (!retry)
            {
                _pendingAssignmentWait.Start();
            }
            else if (warnUnresolved)
            {
                _pendingAssignmentWait.MarkWarned();
            }
        }

        // Names and snapshot first: the volatile write of the assignment publishes them.
        _unresolvedResolvedNames = unknownTopics > 0
            ? CollectResolvedNames(snapshot, resolvedNames, assignment.TopicPartitions)
            : null;
        Volatile.Write(ref _unresolvedSnapshot, unknownTopics > 0 ? snapshot : null);
        bool unresolvedCleared = unknownTopics == 0 && _unresolvedAssignment is not null;
        _unresolvedAssignment = unknownTopics > 0 ? assignment : null;
        // Provisional: holds when no rebalance is recorded below. RecordRebalance overwrites it on
        // the paths that record one.
        _unresolvedAssignmentCounted = counted && unknownTopics > 0;
        if (unknownTopics > 0)
        {
            // A new assignment refreshes without the backoff an earlier unresolved one built up.
            if (!retry)
            {
                _unresolvedRefresher.Reset();
            }

            _unresolvedRefresher.Request();
        }
        else if (unresolvedCleared)
        {
            // Drop a request still queued for the resolved assignment (a heartbeat asked during a
            // slow refresh), so its backoff timer sends no Metadata request nobody needs.
            _unresolvedRefresher.Reset();
        }

        HashSet<TopicPartition> oldAssignment = _assignedPartitions;

        if (newAssignment.Count == oldAssignment.Count && newAssignment.SetEquals(oldAssignment))
        {
            // A rejoin can complete with the existing assignment. Repeated assignment
            // payloads while stable are not new rebalances and do not notify waiters.
            if (_state == CoordinatorState.Joining && newAssignment.Count > 0)
            {
                RecordRebalance(counted);
            }

            return;
        }

        RecordRebalance(counted);

        LogAssignmentUpdate(newAssignment.Count);
        _assignedPartitions = newAssignment;
        NotifyAssignmentChange();
    }

    /// <summary>
    /// Counts the rebalance the assignment just processed completed, once per broker assignment:
    /// <paramref name="counted"/> when it is the pending one, already counted. Only a count made
    /// here covers the join in progress; replaying an assignment an earlier membership counted
    /// leaves the join to <see cref="CompleteJoin"/>.
    /// </summary>
    private void RecordRebalance(bool counted)
    {
        _unresolvedAssignmentCounted = _unresolvedAssignment is not null;
        if (counted)
        {
            return;
        }

        _joinRebalanceRecorded = true;
        _telemetryMetrics?.Rebalanced();
    }

    /// <summary>
    /// Completes a join: a member with an epoch is live even without partitions. Counts the join
    /// as one rebalance unless its heartbeats already counted an assignment, and covers the
    /// assignment still pending resolution so resolving it later does not count again.
    /// </summary>
    private void CompleteJoin()
    {
        _state = CoordinatorState.Stable;
        if (_joinRebalanceRecorded)
        {
            return;
        }

        _joinRebalanceRecorded = true;
        _unresolvedAssignmentCounted = _unresolvedAssignment is not null;
        _telemetryMetrics?.Rebalanced();
    }

    /// <summary>
    /// Ensures the share consumer has joined the group using the ShareGroupHeartbeat API.
    /// </summary>
    private async ValueTask EnsureActiveGroupCoreAsync(
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == CoordinatorState.Stable)
            {
                return;
            }

            LogEnsureActiveGroupStarted(_options.GroupId, _state);
            long startedAt = Stopwatch.GetTimestamp();
            // Reuse SessionTimeoutMs as the client-side join deadline. This is the broker's
            // inactivity timeout (default 45s), not a dedicated join timeout — but it provides
            // a reasonable upper bound for how long a join may go without a successful heartbeat.
            var timeout = TimeSpan.FromMilliseconds(_options.SessionTimeoutMs);
            int retryFailureCount = 0;
            _joinRebalanceRecorded = false;
            Exception? lastJoinFailure = null;

            while (_state != CoordinatorState.Stable)
            {
                if (_subscribedTopics is not { Count: > 0 } && _memberEpoch <= 0)
                {
                    return;
                }

                if (Stopwatch.GetElapsedTime(startedAt) > timeout)
                {
                    string message =
                        $"Failed to join share group '{_options.GroupId}' within timeout ({_options.SessionTimeoutMs}ms)";
                    throw lastJoinFailure is null
                        ? new KafkaTimeoutException(
                            TimeoutKind.Rebalance, Stopwatch.GetElapsedTime(startedAt), timeout, message)
                        : new KafkaTimeoutException(
                            TimeoutKind.Rebalance, Stopwatch.GetElapsedTime(startedAt), timeout, message, lastJoinFailure);
                }

                try
                {
                    if (_coordinatorId < 0)
                    {
                        await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                    }

                    // A heartbeat loop from the previous membership can still fail and invalidate
                    // the field after the lookup; join against the coordinator that was found.
                    int coordinatorId = _coordinatorId;
                    if (coordinatorId < 0)
                    {
                        throw new GroupException(
                            ErrorCode.CoordinatorNotAvailable,
                            "Coordinator was invalidated during share group join discovery")
                        {
                            GroupId = _options.GroupId
                        };
                    }

                    _state = CoordinatorState.Joining;
                    LogCoordinatorStateTransition(CoordinatorState.Joining);

                    await SendShareGroupHeartbeatAsync(coordinatorId, cancellationToken)
                        .ConfigureAwait(false);

                    if (_subscribedTopics is not { Count: > 0 })
                    {
                        // A join accepted before unsubscribe must publish the empty snapshot
                        // before activation finishes. Failed publication uses the join retries.
                        if (_memberEpoch > 0 && Volatile.Read(ref _subscriptionVersion) ==
                            Volatile.Read(ref _acknowledgedSubscriptionVersion))
                        {
                            CompleteJoin();
                            break;
                        }

                        continue;
                    }

                    // A member epoch from a successful heartbeat makes this a live member, as in
                    // the KIP-848 consumer, even with no partitions: its subscribed topic may not
                    // exist yet, or the group has more members than partitions. The heartbeat
                    // loop keeps the membership alive and publishes the assignment once it
                    // arrives; polls wait on the assignment signal meanwhile.
                    if (_memberEpoch > 0)
                    {
                        CompleteJoin();
                        LogJoinedGroup(_options.GroupId, _memberId!, _memberEpoch, _assignedPartitions.Count);
                    }
                    else
                    {
                        // The broker answered without a member epoch. This is a successful
                        // heartbeat, so preserve the broker cadence.
                        LogWaitingForMemberEpoch();
                        retryFailureCount = 0;
                        await Task.Delay(
                            GetWaitForAssignmentDelayMs(_heartbeatIntervalMs),
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (GroupException ex) when (ex.ErrorCode == ErrorCode.FencedMemberEpoch)
                {
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    FenceMemberEpoch();
                }
                catch (GroupException ex) when (ex.ErrorCode == ErrorCode.UnknownMemberId)
                {
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    // The coordinator expired this member. Rejoin under the same client-generated
                    // ID: share sessions and acquisitions are keyed by it, and a new ID would leave
                    // the consumer's session epochs pointing at another member's sessions.
                    FenceMemberEpoch();
                }
                catch (GroupException ex) when (IsGroupDeletedUnderMember(ex.ErrorCode))
                {
                    LogShareGroupNotFound(_options.GroupId, _memberEpoch);
                    // The group was deleted while this member was gone. A rejoin at epoch 0
                    // recreates it; an epoch-0 GroupIdNotFound is not caught and surfaces.
                    FenceMemberEpoch();
                }
                catch (GroupException ex) when (IsRetriableCoordinatorError(ex.ErrorCode))
                {
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    lastJoinFailure = ex;
                    MarkCoordinatorUnknown();
                    await DelayForJoinRetryAsync(
                        ++retryFailureCount, startedAt, timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRetriableJoinFailure(ex))
                {
                    // A failure that lands after the caller cancelled reports the cancellation.
                    cancellationToken.ThrowIfCancellationRequested();

                    if (ex is ObjectDisposedException)
                    {
                        LogCoordinatorConnectionDisposed();
                    }
                    else if (lastJoinFailure is null)
                    {
                        LogCoordinatorUnreachableDuringJoin(ex, _coordinatorId, _options.GroupId);
                    }
                    else
                    {
                        LogCoordinatorStillUnreachableDuringJoin(ex, _coordinatorId, _options.GroupId, retryFailureCount + 1);
                    }

                    lastJoinFailure = ex;
                    MarkCoordinatorUnknown();

                    // The pool has no route for the coordinator it was told to use; only newer
                    // metadata can fix the next attempt.
                    if (TransportFailureClassifier.RequiresMetadataRefresh(ex))
                    {
                        await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await DelayForJoinRetryAsync(
                        ++retryFailureCount, startedAt, timeout, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        if (_state == CoordinatorState.Stable)
        {
            await StartHeartbeatCoreAsync(_heartbeatIntervalMs).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ShareGroupHeartbeat loop: sends heartbeats at the broker-specified interval.
    /// </summary>
    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        // Consecutive transient failures (coordinator unreachable or moving). While nonzero the
        // loop re-discovers the coordinator itself and beats on the retry backoff.
        int transientFailureCount = 0;
        // When the current run of failures began, and whether it has logged its Warning.
        long failingSince = 0;
        bool failureWarned = false;
        int heartbeatCoordinatorId = -1;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // While an assignment waits for metadata, a refresh that ends wakes the loop, and
                // this heartbeat applies what it resolved (#4793). One field read otherwise.
                Task? assignmentRefreshed = _unresolvedAssignment is not null
                    ? Volatile.Read(ref _unresolvedAssignmentRefreshed).Task
                    : null;
                if (assignmentRefreshed is null)
                {
                    await Task.Delay(GetHeartbeatDelayMs(transientFailureCount), cancellationToken).ConfigureAwait(false);
                }
                else if (!assignmentRefreshed.IsCompleted)
                {
                    using var delayCancellation = new CancellationTokenSource();
                    try
                    {
                        var delay = Task.Delay(GetHeartbeatDelayMs(transientFailureCount), delayCancellation.Token);
                        await Task.WhenAny(delay, assignmentRefreshed).WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        await delayCancellation.CancelAsync().ConfigureAwait(false);
                    }
                }

                // Replaced before the heartbeat is sent: a refresh that ends from here on wakes the
                // next wait, and one that ended before is seen by this heartbeat's response.
                if (assignmentRefreshed is { IsCompleted: true })
                {
                    Volatile.Write(ref _unresolvedAssignmentRefreshed,
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                // A foreground rejoin owns the membership once it left Stable.
                if (transientFailureCount > 0 && _state != CoordinatorState.Stable)
                {
                    break;
                }

                heartbeatCoordinatorId = _coordinatorId;
                if (heartbeatCoordinatorId < 0)
                {
                    await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                    heartbeatCoordinatorId = _coordinatorId;
                    if (heartbeatCoordinatorId < 0)
                    {
                        throw new GroupException(
                            ErrorCode.CoordinatorNotAvailable,
                            "Coordinator was invalidated during share heartbeat discovery")
                        {
                            GroupId = _options.GroupId
                        };
                    }
                }

                await SendShareGroupHeartbeatAsync(heartbeatCoordinatorId, cancellationToken).ConfigureAwait(false);
                transientFailureCount = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogHeartbeatFailure(ex, transientFailureCount, ref failingSince, ref failureWarned);

                if (TryKeepHeartbeating(ex, heartbeatCoordinatorId))
                {
                    transientFailureCount++;
                    continue;
                }

                if (ex is GroupException ge)
                {
                    switch (ge.ErrorCode)
                    {
                        case ErrorCode.FencedMemberEpoch:
                            // No lock needed: these writes are idempotent resets.
                            // The next EnsureActiveGroupAsync (which holds _lock) will
                            // see the Unjoined state and trigger a fresh join.
                            FenceMemberEpoch();
                            break;

                        case ErrorCode.UnknownMemberId:
                            // Rejoin under the same member ID; see the join loop.
                            FenceMemberEpoch();
                            break;

                        case var c when IsGroupDeletedUnderMember(c):
                            // Rejoin at epoch 0 to recreate the group; see the join loop.
                            FenceMemberEpoch();
                            break;

                        case var c when IsRetriableCoordinatorError(c):
                            MarkCoordinatorUnknown();
                            break;

                        default:
                            // Unknown or non-retriable group error — the broker may have
                            // invalidated our session. Mark coordinator unknown and break
                            // so EnsureActiveGroupAsync re-discovers on next poll.
                            MarkCoordinatorUnknown();
                            break;
                    }
                }
                else
                {
                    // The session is lost, or the failure is not one this loop understands —
                    // mark coordinator unknown so EnsureActiveGroupAsync re-discovers on next poll.
                    MarkCoordinatorUnknown();
                }

                break;
            }
        }
    }

    /// <summary>
    /// Decides whether the heartbeat loop survives <paramref name="exception"/>. A coordinator
    /// that is unreachable or moving is transient: the loop invalidates the coordinator it used,
    /// re-discovers it on its next pass and keeps the membership alive, instead of waiting for a
    /// poll that an application busy in a handler may not make before the session expires. Once
    /// a whole session timeout has passed without a successful heartbeat the broker has expired
    /// the member anyway, and the rejoin path takes over.
    /// </summary>
    private bool TryKeepHeartbeating(Exception exception, int heartbeatCoordinatorId)
    {
        bool transient = exception is GroupException groupException
            ? IsRetriableCoordinatorError(groupException.ErrorCode)
            : IsRetriableJoinFailure(exception);
        if (!transient || _state != CoordinatorState.Stable)
        {
            return false;
        }

        TimeSpan sinceLastSuccess = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSuccessfulHeartbeatTimestamp));
        if (sinceLastSuccess >= TimeSpan.FromMilliseconds(_options.SessionTimeoutMs))
        {
            return false;
        }

        // Invalidate only the coordinator this heartbeat used. Membership state is untouched.
        if (_coordinatorId == heartbeatCoordinatorId)
        {
            _coordinatorId = -1;
        }

        return true;
    }

    private int GetHeartbeatDelayMs(int transientFailureCount)
    {
        int heartbeatDelayMs = _heartbeatIntervalMs;
        return transientFailureCount > 0
            ? Math.Min(heartbeatDelayMs, CalculateRequestRetryBackoff(transientFailureCount))
            : heartbeatDelayMs;
    }

    /// <summary>
    /// Leaves the share group: stops the heartbeat loop, sends ShareGroupHeartbeat with
    /// MemberEpoch=-1 and resets the membership. Holds the coordination lock throughout, so a
    /// join in progress finishes first and cannot publish the membership again afterwards.
    /// </summary>
    public async ValueTask LeaveGroupAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // An uncontended lock is taken even with a cancelled token, so a cancelled close still
        // stops the heartbeat loop; the -1 heartbeat below is best effort.
        if (!_lock.Wait(0, CancellationToken.None))
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            string? memberId = _memberId;
            if (memberId is not { Length: > 0 } || _leftGroup)
            {
                return;
            }

            // Leave Stable before stopping the loop: a join that completed before this took the
            // lock starts its loop only while Stable, so no heartbeat follows the -1 heartbeat.
            _state = CoordinatorState.Unjoined;
            await StopHeartbeatAsync().ConfigureAwait(false);

            await SendLeaveGroupHeartbeatAsync(memberId, cancellationToken).ConfigureAwait(false);

            ResetMemberState();
            _leftGroup = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async ValueTask SendLeaveGroupHeartbeatAsync(
        string memberId,
        CancellationToken cancellationToken)
    {
        try
        {
            // A transient heartbeat failure can invalidate the coordinator while the broker
            // still holds this membership. Rediscover it before attempting the best-effort leave.
            if (_coordinatorId < 0)
            {
                await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
            }

            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                _coordinatorId, _getCoordinationConnectionIndex(), cancellationToken)
                .ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new ShareGroupHeartbeatRequest
            {
                GroupId = _options.GroupId,
                MemberId = memberId,
                MemberEpoch = -1
            };

            short version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.ShareGroupHeartbeat,
                ShareGroupHeartbeatRequest.LowestSupportedVersion,
                ShareGroupHeartbeatRequest.HighestSupportedVersion);

            long heartbeatStarted = _telemetryMetrics?.HeartbeatStarted() ?? -1;
            ShareGroupHeartbeatResponse response = await connection.SendAsync<ShareGroupHeartbeatRequest, ShareGroupHeartbeatResponse>(
                request, version, cancellationToken).ConfigureAwait(false);
            _telemetryMetrics?.HeartbeatCompleted(heartbeatStarted);

            if (response.ErrorCode == ErrorCode.GroupIdNotFound)
            {
                // A deleted group holds no membership to leave.
                LogLeftDeletedGroup(_options.GroupId);
            }
            else if (response.ErrorCode != ErrorCode.None)
            {
                LogLeaveGroupFailed(response.ErrorCode);
            }
            else
            {
                LogSuccessfullyLeftGroup(_options.GroupId);
            }
        }
        catch (Exception ex)
        {
            LogLeaveGroupRequestFailed(ex);
        }
    }

    /// <summary>
    /// Stops the heartbeat background task.
    /// </summary>
    public async ValueTask StopHeartbeatAsync()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_heartbeatGuard)
        {
            cts = _heartbeatCts;
            task = _heartbeatTask;
            _heartbeatCts = null;
            _heartbeatTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation exceptions
            }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        NotifyAssignmentChange();
        LogCoordinatorDisposing();

        await StopHeartbeatAsync().ConfigureAwait(false);
        await _unresolvedRefresher.StopAsync().ConfigureAwait(false);

        _lock.Dispose();
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Information, Message = "Joined share group {GroupId} as member {MemberId} (epoch {Epoch}, {PartitionCount} partitions assigned)")]
    private partial void LogJoinedGroup(string groupId, string memberId, int epoch, int partitionCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Retriable coordinator error {ErrorCode}, will re-discover coordinator")]
    private partial void LogRetriableCoordinatorError(ErrorCode? errorCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator connection disposed, will re-discover coordinator")]
    private partial void LogCoordinatorConnectionDisposed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Coordinator {CoordinatorId} unreachable while joining share group {GroupId}; re-discovering coordinator and retrying until the join timeout")]
    private partial void LogCoordinatorUnreachableDuringJoin(Exception exception, int coordinatorId, string groupId);

    // The first failure of a join is the Warning above; an outage then repeats at Debug.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator {CoordinatorId} still unreachable while joining share group {GroupId} (attempt {Attempt})")]
    private partial void LogCoordinatorStillUnreachableDuringJoin(Exception exception, int coordinatorId, string groupId, int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator not available (attempt {Attempt}/{MaxRetries}), retrying in {Delay}ms")]
    private partial void LogCoordinatorNotAvailableRetry(int attempt, int maxRetries, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Found coordinator {NodeId} for share group {GroupId}")]
    private partial void LogFoundCoordinator(int nodeId, string groupId);

    /// <summary>
    /// Logs a failed heartbeat per <see cref="GroupHeartbeatFailureLog"/>: coordinator movement at
    /// Debug until it persists, anything else at Warning, and one Warning per run of failures.
    /// </summary>
    private void LogHeartbeatFailure(Exception exception, int transientFailureCount, ref long failingSince, ref bool warned)
    {
        if (transientFailureCount == 0)
        {
            failingSince = Stopwatch.GetTimestamp();
            warned = false;
        }

        int attempt = transientFailureCount + 1;
        TimeSpan failingFor = Stopwatch.GetElapsedTime(failingSince);
        switch (GroupHeartbeatFailureLog.Classify(exception, failingFor, ref warned))
        {
            case GroupHeartbeatFailureLogLevel.Failed:
                LogHeartbeatFailed(exception);
                break;
            case GroupHeartbeatFailureLogLevel.CoordinatorMoved:
                LogHeartbeatCoordinatorMoved(((KafkaException)exception).ErrorCode, attempt);
                break;
            case GroupHeartbeatFailureLogLevel.CoordinatorStillMoving:
                LogHeartbeatCoordinatorStillMoving(
                    ((KafkaException)exception).ErrorCode, attempt, (long)failingFor.TotalMilliseconds);
                break;
            default:
                LogHeartbeatStillFailing(exception, attempt);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Share group heartbeat failed")]
    private partial void LogHeartbeatFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Share group heartbeat failed with {ErrorCode} (attempt {Attempt}); re-discovering coordinator and retrying")]
    private partial void LogHeartbeatCoordinatorMoved(ErrorCode? errorCode, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Share group heartbeat still failing with {ErrorCode} after {Attempt} consecutive attempts over {ElapsedMs}ms; re-discovering coordinator and retrying")]
    private partial void LogHeartbeatCoordinatorStillMoving(ErrorCode? errorCode, int attempt, long elapsedMs);

    // A run of failures logs one Warning (above); its other failures repeat at Debug.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Share group heartbeat still failing (attempt {Attempt}); re-discovering coordinator and retrying")]
    private partial void LogHeartbeatStillFailing(Exception exception, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LeaveGroup failed with error: {ErrorCode}")]
    private partial void LogLeaveGroupFailed(ErrorCode errorCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Share group {GroupId} no longer exists; nothing to leave")]
    private partial void LogLeftDeletedGroup(string groupId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Share group {GroupId} was not found at member epoch {MemberEpoch}; rejoining at epoch 0 to recreate it")]
    private partial void LogShareGroupNotFound(string groupId, int memberEpoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Successfully left share group {GroupId}")]
    private partial void LogSuccessfullyLeftGroup(string groupId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send ShareGroupHeartbeat leave request")]
    private partial void LogLeaveGroupRequestFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "EnsureActiveGroup: share group={GroupId}, current state={State}")]
    private partial void LogEnsureActiveGroupStarted(string groupId, CoordinatorState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator state transition to {NewState}")]
    private partial void LogCoordinatorStateTransition(CoordinatorState newState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat loop started with interval {IntervalMs}ms")]
    private partial void LogHeartbeatStarted(int intervalMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator disposing")]
    private partial void LogCoordinatorDisposing();

    [LoggerMessage(Level = LogLevel.Debug, Message = "ShareGroupHeartbeat: unknown topic ID {TopicId} in assignment, waiting for metadata to resolve it")]
    private partial void LogUnknownTopicIdInAssignment(Guid topicId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ShareGroupHeartbeat: topic ID {TopicId} in assignment is still unknown after {ElapsedMs}ms; its partitions are not consumed until metadata resolves it")]
    private partial void LogUnknownTopicIdStillUnresolved(Guid topicId, long elapsedMs);

    private void LogUnknownTopicIdResolved(Guid topicId, string topicName)
    {
        // Information answers an earlier Warning; a topic that resolved quickly stays at Debug.
        if (_pendingAssignmentWait.Warned)
        {
            LogUnknownTopicIdResolvedAfterWarning(topicId, topicName, _pendingAssignmentWait.ElapsedMs);
        }
        else
        {
            LogUnknownTopicIdResolvedQuickly(topicId, topicName, _pendingAssignmentWait.ElapsedMs);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ShareGroupHeartbeat: topic ID {TopicId} in assignment resolved to topic {TopicName} after {ElapsedMs}ms")]
    private partial void LogUnknownTopicIdResolvedAfterWarning(Guid topicId, string topicName, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ShareGroupHeartbeat: topic ID {TopicId} in assignment resolved to topic {TopicName} after {ElapsedMs}ms")]
    private partial void LogUnknownTopicIdResolvedQuickly(Guid topicId, string topicName, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ShareGroupHeartbeat: assignment updated to {PartitionCount} partitions")]
    private partial void LogAssignmentUpdate(int partitionCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ShareGroupHeartbeat: member epoch updated to {MemberEpoch}")]
    private partial void LogMemberEpochUpdated(int memberEpoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ShareGroupHeartbeat: accepted without a member epoch, retrying")]
    private partial void LogWaitingForMemberEpoch();

    #endregion
}
