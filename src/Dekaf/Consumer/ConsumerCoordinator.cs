using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Retry;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
#if !NET9_0_OR_GREATER
using StringSet = System.Collections.Generic.IReadOnlyCollection<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using StringSet = System.Collections.Generic.IReadOnlySet<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.Consumer;

/// <summary>
/// Handles consumer group coordination using the KIP-848 protocol (ConsumerGroupHeartbeat API).
/// State machine: Unjoined → Joining → Stable. There is no Syncing phase — the broker
/// performs partition assignment server-side and returns it directly in the heartbeat response.
/// </summary>
public sealed partial class ConsumerCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan s_heartbeatStopTimeout = TimeSpan.FromSeconds(5);

    private readonly ConsumerOptions _options;
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly IRebalanceListener? _rebalanceListener;
    private readonly IConsumerAwareRebalanceListener? _consumerAwareRebalanceListener;
    private readonly IRebalanceListener[]? _additionalRebalanceListeners;
    // Retained for the public six-parameter constructor and direct coordinator callers.
    // KafkaConsumer uses the pre-publication hook below to invalidate buffered fetches.
    private readonly Action<IReadOnlyList<TopicPartition>>? _onPartitionsRevoked;
    // Heartbeats can revoke and reassign a partition between poll-loop snapshots.
    // Signal before publication to defeat assignment ABA (A -> B -> A with the same final set).
    private readonly Action<IReadOnlyList<TopicPartition>>? _onPartitionsRevoking;
    // Receives the generation a revocation takes; the same generation is enqueued with it.
    private readonly Action<IReadOnlyList<TopicPartition>, long>? _onPartitionsRevokingAt;
    // Runs after assignment publication but before user revoke callbacks and the next heartbeat.
    // Assignment snapshots wait for this hook so KafkaConsumer cannot discard dirty revoked offsets first.
    private readonly Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>?
        _onPartitionsRevokedAsync;
    private readonly Func<
        IEnumerable<TopicPartition>,
        IEnumerable<TopicPartition>,
        long,
        IRebalanceConsumerScope>? _createRebalanceConsumerScope;
    // Each revocation with the generation NotifyRevoking took for it (see KafkaConsumer's
    // ownership invariants): a drain reports exactly the generations it removed.
    private readonly ConcurrentQueue<(TopicPartition Partition, long Generation)> _revokedPartitionsSinceLastSync = new();
    // Advances on every published revocation or loss. Each partition keeps the sequence of its
    // latest revocation, and each queued rebalance notification the sequence when it was
    // queued, so a callback delivered after its partitions were revoked is recognizably stale.
    // Entries no queued notification predates are pruned (PruneRevocationSequences). Updated once
    // per revocation, never per message.
    private long _revocationSequence;
    private readonly ConcurrentDictionary<TopicPartition, long> _partitionRevocationSequences = new();
    // The latest revocation sequence of each partition revoked or lost and not yet covered by one of
    // the owner's acknowledged syncs (PruneRevocationSequence drops it then). The owner compares it
    // with the sequences its acknowledged syncs covered.
    private readonly ConcurrentDictionary<TopicPartition, long> _lastPartitionRevocationSequences = new();
    // The revocation sequence each queued revocation was published with, until a drain hands it to
    // the owner. Guarded by _assignmentStateLock, like _revokedPartitionsSinceLastSync.
    private readonly Dictionary<TopicPartition, long> _enqueuedRevocationSequences = [];
    // Subscription generations tie each heartbeat response to the owner subscription it answers.
    // _subscriptionGeneration is incremented by every change of the owner's subscription or
    // assignment mode (every abandon, including the one a Subscribe performs); control plane only.
    // The subscription this coordinator sends (_subscriptionState) carries the generation the owner
    // read it at; it is replaced as one immutable snapshot and its generation never goes back. Each
    // heartbeat request reads that one snapshot, so its payload and its generation stamp always
    // match, and an assignment its response publishes stages callback work only if no change
    // happened since (stamp == current). The membership and heartbeat loop outlive an abandon, so
    // responses for the abandoned subscription (in flight or later) keep arriving; they never stage.
    private int _subscriptionGeneration;
    // SubscriptionGeneration of a notification whose assignment answered an outdated subscription.
    private const int OutdatedSubscriptionGeneration = -2;
    private Task _pendingRevocationCommit = Task.CompletedTask;
    // Completes once the callbacks of the latest published assignment change with newly assigned
    // partitions have been delivered. The consumer does not synchronize that assignment before
    // then, so an OnPartitionsAssigned that seeks is applied before fetching starts.
    private Task _pendingAssignmentCallbacks = Task.CompletedTask;
    // Assignment publication and revocation history form one snapshot. Rebalance callbacks
    // run only after this lock is released so user code cannot extend its critical section.
    private readonly Lock _assignmentStateLock = new();
    private IRebalanceListener? _runtimeRebalanceListener;
    private readonly ILogger _logger;

    private volatile int _coordinatorId = -1;
    private volatile string? _memberId;
    private volatile int _generationId = -1;
    private int _assignmentVersion;
    private int _assignmentProcessingCount;
    // Volatile ensures cross-thread visibility of the reference. Thread-safety relies on
    // all writes replacing the reference entirely (never in-place mutation) — verified at
    // every assignment site: ProcessConsumerGroupAssignment() and DisposeAsync().
    private volatile HashSet<TopicPartition> _assignedPartitions = [];
    // The latest broker assignment while it names topic IDs that metadata cannot resolve yet;
    // null otherwise, so a steady heartbeat pays one field read.
    private volatile ConsumerGroupHeartbeatAssignment? _unresolvedAssignment;
    // The subscription generation the request that delivered _unresolvedAssignment was stamped
    // with. A later heartbeat that publishes more of it publishes that request's answer, so it
    // stages callback work only if that subscription is still current. Written with it.
    private int _unresolvedAssignmentSubscriptionGeneration;
    // The metadata snapshot _unresolvedAssignment was last resolved against. Every metadata update
    // swaps the snapshot, so a heartbeat processes the assignment again only after metadata
    // changed, whichever topic IDs it resolved or lost.
    private ClusterMetadataSnapshot? _unresolvedSnapshot;
    // Names of _unresolvedAssignment's topics that resolved at least once, so a snapshot that
    // briefly leaves one out does not revoke its partitions; null while nothing is pending.
    private IReadOnlyDictionary<Guid, string>? _unresolvedResolvedNames;
    // How long _unresolvedAssignment has waited for its unknown topic IDs, for logging them.
    private readonly PendingAssignmentWait _pendingAssignmentWait = new();
    // Coalesces metadata recovery for unresolved assignments and deferred offset lookups.
    private readonly UnresolvedAssignmentMetadataRefresher _unresolvedRefresher;
    // Completed when a refresh ends while an assignment is unresolved, when a foreground
    // listener drain releases the listener lock while a heartbeat assignment waits for it (#4846),
    // or when a read completes the heartbeat's reconciliation, so the heartbeat loop applies the
    // assignment or acknowledges the new ownership instead of waiting a whole heartbeat interval.
    // The loop replaces it once it wakes.
    private TaskCompletionSource _pendingAssignmentWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HashSet<TopicPartition> _newlyExpandedPartitions = [];
    private readonly SemaphoreSlim _lock = new(1, 1);
    // Serializes user rebalance callbacks without holding the coordinator state lock. This
    // permits callbacks to re-enter consumer APIs while preserving assigned-before-lost order.
    private readonly SemaphoreSlim _rebalanceListenerLock = new(1, 1);
    private readonly object _heartbeatGuard = new();
    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;
    // Broker ownership remains at the pre-reconciliation snapshot until every callback completes.
    private PendingRebalanceCallback? _heartbeatReconciliation;
    // A target received while callbacks run must survive responses that omit the assignment.
    // Guarded by _lock; the subscription stamp belongs to the response that delivered it.
    private ConsumerGroupHeartbeatAssignment? _deferredHeartbeatAssignment;
    private int _deferredHeartbeatAssignmentSubscriptionGeneration;
    private long _deferredHeartbeatAssignmentStarted = -1;

    // Pooled dictionaries to avoid allocations in hot paths (protected by _lock or method-local usage)
    private readonly Dictionary<string, List<OffsetCommitRequestPartition>> _commitTopicGroups = new();
    private readonly SemaphoreSlim _commitLock = new(1, 1);
    private readonly Dictionary<string, List<int>> _fetchTopicGroups = new();
    private readonly SemaphoreSlim _fetchLock = new(1, 1);

    private volatile CoordinatorState _state = CoordinatorState.Unjoined;
    private KafkaException? _fatalHeartbeatException;
    // A heartbeat failure the member survives (TopicAuthorizationFailed): the next foreground poll
    // (TryRecordPollFast) throws it once, and the heartbeat that next succeeds clears it.
    private KafkaException? _heartbeatErrorToReport;
    // Consecutive joins refused with TopicAuthorizationFailed; sets the backoff before the next
    // report. Guarded by _lock.
    private int _joinTopicAuthorizationFailures;
    private long _lastSuccessfulHeartbeatTimestamp;
    private string? _lastHeartbeatFailure;
    private int _disposed;
    // Set by BeginClose; no join starts after it.
    private int _closing;
    // Set by RequestLeaveGroup (Unsubscribe or a switch to manual assignment) and cleared by
    // ResumeGroupMembership (Subscribe). While set, no join starts and no heartbeat loop is
    // installed, so a poll or prefetch that read the subscription before it was cleared cannot
    // rejoin the group.
    private int _leaveRequested;
    // Set once a join was ever attempted. Until then a leave request has nothing to leave, so a
    // consumer that only ever uses manual assignment never starts a leave task.
    private int _membershipRequested;
    // The leave started by the latest RequestLeaveGroup; a join waits for it, so a later
    // subscription always joins with a fresh membership.
    private Task _pendingLeave = Task.CompletedTask;
    // 1 from the start of a leave until it has finished; the stable poll path reads only this.
    private int _leaveInProgress;
    // _revocationSequence when a leave last ended the membership. Every notification published
    // before it belongs to that membership, so a seek its callback stages is stale (WasRevokedSince).
    private long _leaveRevocationSequence;
    // Completed by the owner (ReleaseLeaveRequest) once it has captured its departing state.
    private TaskCompletionSource? _leaveOwnerReady;
    private readonly object _leaveGate = new();
    // Cancelled by disposal: bounds a leave still running when the consumer is torn down.
    private readonly CancellationTokenSource _leaveCancellation = new();
    // Set when disposal has finished with rebalance callbacks. A drain that outlives it (a
    // listener that ignored the teardown token) invokes no further callbacks.
    private int _callbackDeliveryClosed;
    private readonly Func<int> _getCoordinationConnectionIndex;
    // Where the next coordinator lookup starts. It rests on the last broker that answered, so a
    // broker that refuses or black-holes connections is not tried first by every lookup.
    private int _coordinatorLookupCursor;
    private readonly Func<bool> _isDisposed;

    // KIP-848 consumer protocol state
    private volatile int _heartbeatIntervalMs;
    private readonly long _maxPollIntervalStopwatchTicks;
    private long _lastPollTimestamp;
    private long _pollVersion;
    private long _maxPollExpiredAtPollVersion = -1;
    private long _maxPollExpirationVersion;
    private int _maxPollLossNotificationPending;
    // Set when the coordinator fences this member (FENCED_MEMBER_EPOCH or UNKNOWN_MEMBER_ID).
    // Commits are rejected locally until the member has rejoined and the consumer has
    // synchronized the assignment (AcknowledgeAssignmentSync): its partitions are lost, and until
    // the consumer drops the offsets it stored for them, a commit under the new epoch could move
    // another member's committed offsets backwards.
    private int _membershipFenced;
    // Rebalance callbacks not yet delivered, in publication order: assignments a fence cleared,
    // waiting for OnPartitionsLost, and assignment changes, reserved under the state lock when
    // they are published. Drained under _rebalanceListenerLock so a rejoin can never publish
    // OnPartitionsAssigned first.
    private readonly ConcurrentQueue<PendingRebalanceCallback> _pendingRebalanceCallbacks = new();
    // Entries no publisher is delivering: fence losses, and reserved assignment changes whose
    // publisher's delivery ended without them (cancellation). The stable poll path checks it with
    // one volatile read; it leaves an assignment change its publisher is still delivering alone,
    // so steady-heartbeat callbacks do not suppress buffered polls.
    private int _pendingRebalanceCallbackCount;
    // Makes counting and enqueueing an entry one step for anyone who sees the count but not yet
    // the entry: publishers count and enqueue under it, and such a reader takes it to wait for the
    // publisher to finish. Never held while anything else is acquired.
    private readonly object _pendingPublishLock = new();
    // The drain the current async flow is running in. A listener that re-enters the coordinator
    // (a poll or join from inside its callback) must not wait for the drain it is running in: its
    // own entry stays queued until it returns. The scope is deactivated when the drain ends, so a
    // task the listener started, which inherits the value, drains normally afterwards.
    private static readonly AsyncLocal<DrainScope?> s_drainScope = new();
    // The OnPartitionsAssigned delivery the current flow runs in. Set per callback delivery and
    // deactivated for good when it returns, so work a callback leaves running never sees itself, or
    // a later callback of the same drain, as running inside an assigned callback.
    private static readonly AsyncLocal<AssignedCallbackContext?> s_assignedCallback = new();
    // Non-zero while an OnPartitionsAssigned delivery runs, so the owner's seek, pause and position
    // calls read s_assignedCallback only then.
    private int _assignedCallbacksRunning;
    // The OnPartitionsAssigned delivery in progress, so the owner can end its staging from any thread.
    private AssignedCallbackContext? _currentAssignedCallback;
    // Changes under _lock each time a join publishes a new membership and each time a fence ends
    // one. A commit must not send offsets taken under an earlier membership. A join that resumes
    // the membership it already had (a rejoin after a coordinator failover, which the broker
    // answers with the member id and epoch it was sent) does not change it, so a commit in flight
    // across the failover still goes out. A rejoin answered with a newer epoch may carry a changed
    // assignment, so it publishes a new membership.
    // Seqlock-style: odd while a join is publishing (from before the new member id and epoch are
    // written until the new assignment is published), even otherwise; a fence adds 2. A commit
    // captures only an even value (MembershipVersion waits out a publication), so its snapshot
    // is never taken half-way through one.
    private int _membershipVersion;
    // Changes under _lock with every join publication, resumed or new, and every fence and leave
    // (each change of _membershipVersion). A heartbeat response or a fence observed by a request
    // sent under an earlier value describes state that a later join has since replaced: it must
    // not publish an assignment or clear the assignment the join published.
    private int _joinStateVersion;
    // The coordinator whose join publication this thread is running (the odd-version section
    // is synchronous). A hook it calls that starts a commit must not wait for it.
    [ThreadStatic]
    private static ConsumerCoordinator? s_threadPublishingCoordinator;
    private static readonly long s_membershipPublicationWaitTicks = Stopwatch.Frequency / 10;
    // Foreground assignment initialization and fetch waits are application poll activity. Track
    // concurrent callers without allocating a scope object on each poll cycle.
    private int _foregroundPollActivityCount;
    private volatile SubscriptionState _subscriptionState = SubscriptionState.Empty;
    // The SubscriptionState.Version the broker last acknowledged: a heartbeat that carried it got a
    // successful response. A request sends the subscription when the current snapshot's version
    // differs (it changed since), so a change whose heartbeat fails is sent again.
    private int _lastSentSubscriptionVersion;

    /// <summary>
    /// The subscription this coordinator sends, replaced as a whole. <see cref="Version"/> changes
    /// only when the topics or regex change; <see cref="Generation"/> is the owner subscription
    /// generation they were read at.
    /// </summary>
    private sealed class SubscriptionState(StringSet? topics, string? regex, int generation, int version)
    {
        public static readonly SubscriptionState Empty = new(null, null, 0, 0);

        public StringSet? Topics
        {
            get;
        } = topics;

        public string? Regex
        {
            get;
        } = regex;

        public int Generation
        {
            get;
        } = generation;

        public int Version
        {
            get;
        } = version;
    }
    private IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? _cachedOwnedTopicPartitions;
    private int _cachedOwnedTopicPartitionsVersion = -1;
    private int _sentOwnedTopicPartitionsVersion = -1;
    // Nonzero after a steady heartbeat failed, or its assignment was not applied: the broker may
    // count an assignment as delivered that this client never applied. KIP-848 brokers resend
    // the assignment only on a full request (rebalance timeout, subscription and owned partitions
    // all set), so the next heartbeat sends one. Each mark increments it, and a successful
    // response clears it only if nothing marked it after its request was built.
    private int _heartbeatFullRequestPending;

    internal static int GetCoordinationConnectionIndex(int connectionsPerBroker)
    {
        return connectionsPerBroker - 1;
    }

    public ConsumerCoordinator(
        ConsumerOptions options,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILogger<ConsumerCoordinator>? logger = null,
        Func<int>? getConnectionCount = null,
        Action<IReadOnlyList<TopicPartition>>? onPartitionsRevoked = null)
        : this(
            options,
            connectionPool,
            metadataManager,
            logger,
            getConnectionCount,
            onPartitionsRevoked,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: null)
    {
    }

    internal ConsumerCoordinator(
        ConsumerOptions options,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILogger<ConsumerCoordinator>? logger,
        Func<int>? getConnectionCount,
        Action<IReadOnlyList<TopicPartition>>? onPartitionsRevoked,
        Action<IReadOnlyList<TopicPartition>>? onPartitionsRevoking,
        Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>? onPartitionsRevokedAsync = null,
        Func<IEnumerable<TopicPartition>, IEnumerable<TopicPartition>, long, IRebalanceConsumerScope>? createRebalanceConsumerScope = null,
        Action<IReadOnlyList<TopicPartition>, long>? onPartitionsRevokingAt = null)
    {
        _options = options;
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        _consumerAwareRebalanceListener = options.ConsumerAwareRebalanceListener;
        _rebalanceListener = _consumerAwareRebalanceListener is null
            ? options.RebalanceListener
            : null;
        _additionalRebalanceListeners = options.AdditionalRebalanceListeners;
        _onPartitionsRevoked = onPartitionsRevoked;
        _onPartitionsRevoking = onPartitionsRevoking;
        _onPartitionsRevokingAt = onPartitionsRevokingAt;
        _onPartitionsRevokedAsync = onPartitionsRevokedAsync;
        _createRebalanceConsumerScope = createRebalanceConsumerScope;
        if (_consumerAwareRebalanceListener is not null && _createRebalanceConsumerScope is null)
        {
            throw new ArgumentException(
                "Consumer-aware rebalance listeners require a KafkaConsumer-owned coordinator.",
                nameof(options));
        }

        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerCoordinator>.Instance;
        _getCoordinationConnectionIndex = getConnectionCount is not null
            ? () => GetCoordinationConnectionIndex(getConnectionCount())
            : () => GetCoordinationConnectionIndex(options.ConnectionsPerBroker);
        _isDisposed = () => Volatile.Read(ref _disposed) != 0;
        _heartbeatIntervalMs = options.HeartbeatIntervalMs;
        _unresolvedRefresher = new UnresolvedAssignmentMetadataRefresher(
            RefreshAssignmentMetadataAsync,
            _logger,
            options.RetryBackoffMs,
            options.RetryBackoffMaxMs,
            OnUnresolvedAssignmentRefreshed);
        _maxPollIntervalStopwatchTicks = options.MaxPollIntervalMs * Stopwatch.Frequency / 1000;
        _lastPollTimestamp = Stopwatch.GetTimestamp();
    }

    // A push samples membership without taking the coordination lock. Suppress identities
    // during joining, fencing, disposal, or an observed epoch/identity transition.
    internal string? CaptureTelemetryMemberId()
    {
        int epoch = _generationId;
        string? memberId = _memberId;
        return epoch > 0 && _state == CoordinatorState.Stable &&
            Volatile.Read(ref _disposed) == 0 && _generationId == epoch &&
            ReferenceEquals(memberId, _memberId)
                ? memberId
                : null;
    }

    public string? MemberId => _memberId;
    public int GenerationId => _generationId;
    public CoordinatorState State => _state;
    public TopicPartitionSet Assignment => _assignedPartitions;
    internal int AssignmentVersion => Volatile.Read(ref _assignmentVersion);

    internal ConsumerGroupLiveness CaptureGroupLiveness(bool isStopped, bool hasConsumerGroup)
    {
        long lastHeartbeatTimestamp = Volatile.Read(ref _lastSuccessfulHeartbeatTimestamp);
        return new ConsumerGroupLiveness(
            HasConsumerGroup: hasConsumerGroup,
            IsJoined: hasConsumerGroup && _state == CoordinatorState.Stable,
            IsStopped: isStopped || Volatile.Read(ref _disposed) != 0,
            TimeSinceLastHeartbeat: lastHeartbeatTimestamp == 0
                ? null
                : Stopwatch.GetElapsedTime(lastHeartbeatTimestamp),
            HeartbeatInterval: TimeSpan.FromMilliseconds(Math.Max(_heartbeatIntervalMs, 1)),
            LastHeartbeatFailure: Volatile.Read(ref _lastHeartbeatFailure));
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
            GenerationOrMemberEpoch = _generationId,
            HeartbeatInterval = TimeSpan.FromMilliseconds(Math.Max(_heartbeatIntervalMs, 1)),
            TimeSinceLastHeartbeat = lastHeartbeatTimestamp == 0
                ? null
                : Stopwatch.GetElapsedTime(lastHeartbeatTimestamp),
            LastHeartbeatFailure = Volatile.Read(ref _lastHeartbeatFailure),
            Assignment = KafkaClientStatusFactory.CopyAssignment(assignment, assignment.Count)
        };
    }

    internal ValueTask RecordPollAsync(CancellationToken cancellationToken)
    {
        return TryRecordPollFast()
            ? ValueTask.CompletedTask
            : ExpireAndRecordPollAsync(cancellationToken);
    }

    private void RecordPollIfLossNotificationComplete(long timestamp)
    {
        if (Volatile.Read(ref _maxPollLossNotificationPending) != 0)
        {
            return;
        }

        RecordPoll(timestamp);
    }

    private async ValueTask ExpireAndRecordPollAsync(CancellationToken cancellationToken)
    {
        (bool Expired, IReadOnlyList<TopicPartition>? Lost) expiration = await TryExpireMaxPollIntervalAsync(cancellationToken).ConfigureAwait(false);
        if (expiration.Expired)
        {
            await CompleteMaxPollExpirationAsync(expiration.Lost).ConfigureAwait(false);
        }

        // Another overdue foreground poll may have won _lock and started loss callbacks
        // after this call passed RecordPollAsync's initial guard. Its expired generation
        // must remain unchanged until those callbacks finish.
        if (Volatile.Read(ref _maxPollLossNotificationPending) != 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Advance only after loss callbacks so prefetch cannot rejoin during notification.
        RecordPoll(Stopwatch.GetTimestamp());
    }

    private void RecordPoll(long timestamp)
    {
        Volatile.Write(ref _lastPollTimestamp, timestamp);
        Interlocked.Increment(ref _pollVersion);
    }

    internal void BeginForegroundPollActivity()
    {
        Interlocked.Increment(ref _foregroundPollActivityCount);
        RefreshPollDeadline();
    }

    internal void EndForegroundPollActivity()
    {
        RefreshPollDeadline();
        Interlocked.Decrement(ref _foregroundPollActivityCount);
    }

    private void RefreshPollDeadline()
    {
        Volatile.Write(ref _lastPollTimestamp, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// True while this membership's partitions are lost (a fence or an expired poll interval), so
    /// its offsets can no longer be committed. Cleared by a synchronized rejoin, or by a leave,
    /// which changes the membership version first.
    /// </summary>
    internal bool IsMembershipLost =>
        Volatile.Read(ref _membershipFenced) != 0
        || Volatile.Read(ref _maxPollExpiredAtPollVersion) >= 0;

    private void ThrowIfMaxPollIntervalExpired()
    {
        if (Volatile.Read(ref _membershipFenced) != 0)
        {
            throw new GroupException(
                ErrorCode.FencedMemberEpoch,
                "Offset commit rejected because the group coordinator fenced this member; its partitions were lost and " +
                "the consumer has not rejoined the group yet; poll to rejoin before committing")
            {
                GroupId = _options.GroupId
            };
        }

        if (Volatile.Read(ref _maxPollExpiredAtPollVersion) < 0
            && !IsCurrentPollGenerationExpired())
        {
            return;
        }

        throw new GroupException(
            ErrorCode.FencedMemberEpoch,
            $"Offset commit rejected because maximum poll interval of {_options.MaxPollIntervalMs}ms was exceeded")
        {
            GroupId = _options.GroupId
        };
    }

    /// <summary>
    /// Rejects a commit whose offsets were taken under a membership that a fence or rejoin has
    /// since replaced. Its request would otherwise carry the new member id and epoch, and a
    /// fence lifted by the rejoin's assignment sync no longer stops it.
    /// </summary>
    /// <summary>
    /// Reads the member id and epoch as one consistent pair with the membership version, the
    /// read side of the seqlock. Every change of membership (join publication, fence, leave)
    /// makes the version odd before it touches the identity and even again afterwards, so an
    /// identity read between two reads of the unchanged, even version the commit captured
    /// belongs to that membership. Otherwise the commit is rejected. The epoch alone may still
    /// move within a membership (a steady heartbeat's refresh), as the StaleMemberEpoch retry
    /// expects.
    /// </summary>
    private void ReadCommitIdentity(int membershipVersion, out string? memberId, out int memberEpoch)
    {
        ThrowIfMembershipChangedSince(membershipVersion);
        memberId = _memberId;
        memberEpoch = _generationId;
        ThrowIfMembershipChangedSince(membershipVersion);
    }

    /// <summary>
    /// Opens a membership change: the version turns odd, and turns even again when the returned
    /// scope is disposed. The change is synchronous and runs under the state lock; the thread is
    /// marked so a hook it runs that starts a commit is rejected instead of waiting for it.
    /// </summary>
    private MembershipChangeScope BeginMembershipChange()
    {
        Interlocked.Increment(ref _joinStateVersion);
        Interlocked.Increment(ref _membershipVersion);
        ConsumerCoordinator? previous = s_threadPublishingCoordinator;
        s_threadPublishingCoordinator = this;
        return new MembershipChangeScope(this, previous);
    }

    private readonly struct MembershipChangeScope(
        ConsumerCoordinator coordinator,
        ConsumerCoordinator? previousPublisher) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.Increment(ref coordinator._membershipVersion);
            s_threadPublishingCoordinator = previousPublisher;
        }
    }

    private void ThrowIfMembershipChangedSince(int membershipVersion)
    {
        if (Volatile.Read(ref _membershipVersion) == membershipVersion)
        {
            return;
        }

        throw new GroupException(
            ErrorCode.FencedMemberEpoch,
            "Offset commit rejected because the group membership changed while the commit was in progress; its " +
            "offsets may belong to partitions this member no longer owns; poll before committing again")
        {
            GroupId = _options.GroupId
        };
    }

    private bool IsCurrentPollGenerationExpired()
    {
        return IsCurrentPollGenerationExpired(Stopwatch.GetTimestamp());
    }

    private bool IsCurrentPollGenerationExpired(long timestamp)
    {
        if (Volatile.Read(ref _maxPollExpiredAtPollVersion) == Volatile.Read(ref _pollVersion))
        {
            return true;
        }

        if (Volatile.Read(ref _foregroundPollActivityCount) != 0)
        {
            return false;
        }

        return _state == CoordinatorState.Stable
            && timestamp - Volatile.Read(ref _lastPollTimestamp) >= _maxPollIntervalStopwatchTicks;
    }

    internal async ValueTask<(TopicPartitionSet Assignment, int Version, HashSet<TopicPartition>? Revocations, HashSet<TopicPartition> NewlyExpandedPartitions, Dictionary<TopicPartition, long>? RevocationSequences)>
        GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (TryGetAssignmentSnapshotAndDrainRevocations(
                    out (TopicPartitionSet Assignment, int Version, HashSet<TopicPartition>? Revocations, HashSet<TopicPartition> NewlyExpandedPartitions, Dictionary<TopicPartition, long>? RevocationSequences) snapshot,
                    out Task pendingRevocationCommit))
            {
                return snapshot;
            }

            await pendingRevocationCommit.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="GetAssignmentSnapshotAndDrainRevocationsAsync"/> without the wait: false, with
    /// the commit to wait for, while a revocation commit is still pending. The read uses it, since
    /// only the read runs that commit and it cannot do so while it holds its assignment lock.
    /// </summary>
    internal bool TryGetAssignmentSnapshotAndDrainRevocations(
        out (TopicPartitionSet Assignment, int Version, HashSet<TopicPartition>? Revocations, HashSet<TopicPartition> NewlyExpandedPartitions, Dictionary<TopicPartition, long>? RevocationSequences) snapshot,
        out Task pendingRevocationCommit)
    {
        lock (_assignmentStateLock)
        {
            pendingRevocationCommit = _pendingRevocationCommit;
            if (!pendingRevocationCommit.IsCompleted)
            {
                snapshot = default;
                return false;
            }

            HashSet<TopicPartition>? revoked = null;
            Dictionary<TopicPartition, long>? sequences = null;
            Dictionary<TopicPartition, long>? generations = null;
            while (_revokedPartitionsSinceLastSync.TryDequeue(out (TopicPartition Partition, long Generation) entry))
            {
                TopicPartition partition = entry.Partition;
                (revoked ??= []).Add(partition);
                generations ??= [];
                generations[partition] = generations.TryGetValue(partition, out long drained)
                    ? Math.Max(drained, entry.Generation)
                    : entry.Generation;
                if (_enqueuedRevocationSequences.TryGetValue(partition, out long sequence))
                {
                    // Handed to the owner, which keeps it until an acknowledged sync covers it.
                    _enqueuedRevocationSequences.Remove(partition);
                    (sequences ??= [])[partition] = sequence;
                }
            }

            DrainedRevocationGenerations = generations;

            snapshot = (
                _assignedPartitions,
                Volatile.Read(ref _assignmentVersion),
                revoked,
                _newlyExpandedPartitions,
                sequences);
            return true;
        }
    }

    /// <summary>
    /// The latest generation of each partition the last
    /// <see cref="GetAssignmentSnapshotAndDrainRevocationsAsync"/> drained, or null when it drained
    /// none. Only those generations, never a later one, count as drained: a revocation whose
    /// generation was taken but which was not enqueued yet stays pending. Read by the single
    /// drainer (the owner's assignment sync, under its assignment lock) right after the drain.
    /// </summary>
    internal IReadOnlyDictionary<TopicPartition, long>? DrainedRevocationGenerations
    {
        get; private set;
    }

    internal void RestoreRevokedPartitionsSinceLastSync(HashSet<TopicPartition> revoked)
    {
        lock (_assignmentStateLock)
        {
            IReadOnlyDictionary<TopicPartition, long>? generations = DrainedRevocationGenerations;
            foreach (TopicPartition partition in revoked)
            {
                _revokedPartitionsSinceLastSync.Enqueue(
                    (partition, generations is not null && generations.TryGetValue(partition, out long generation) ? generation : 0));
            }
        }
    }

    internal void AcknowledgeInitializedPartitions(
        IReadOnlyCollection<TopicPartition> initializedPartitions,
        int assignmentVersion)
    {
        if (initializedPartitions.Count == 0)
        {
            return;
        }

        lock (_assignmentStateLock)
        {
            // Position initialization performs asynchronous OffsetFetch/ListOffsets I/O.
            // A newer assignment or classification must not be acknowledged by work that
            // used an older snapshot; the next assignment-sync pass will apply it instead.
            if (Volatile.Read(ref _assignmentVersion) != assignmentVersion)
            {
                return;
            }

            HashSet<TopicPartition>? remaining = null;
            foreach (TopicPartition partition in initializedPartitions)
            {
                if (!_newlyExpandedPartitions.Contains(partition))
                {
                    continue;
                }

                remaining ??= new HashSet<TopicPartition>(_newlyExpandedPartitions);
                remaining.Remove(partition);
            }

            if (remaining is not null)
            {
                _newlyExpandedPartitions = remaining;
            }
        }
    }

    /// <summary>
    /// The owner synchronized <paramref name="assignmentVersion"/>. Returns true when that version was
    /// still the published one at the acknowledgement, false when a newer version or a revocation superseded it: the owner then
    /// treats the pass as not acknowledged.
    /// </summary>
    internal bool AcknowledgeAssignmentSync(int assignmentVersion)
    {
        // Lock-free common case (the poll path). A publication increments the version before it
        // queues revocations, so reading the queue empty and then the version unchanged places this
        // acknowledgement before any later publication.
        if (Volatile.Read(ref _maxPollExpiredAtPollVersion) < 0
            && Volatile.Read(ref _membershipFenced) == 0
            && _revokedPartitionsSinceLastSync.IsEmpty)
        {
            return Volatile.Read(ref _assignmentVersion) == assignmentVersion;
        }

        lock (_assignmentStateLock)
        {
            if (Volatile.Read(ref _assignmentVersion) != assignmentVersion
                || !_revokedPartitionsSinceLastSync.IsEmpty)
            {
                return false;
            }

            // The member has rejoined and the consumer has synchronized its assignment, dropping
            // the positions and stored offsets of the partitions the fence took away. Lifting the
            // fence on the join alone would let a commit made before this sync send those stale
            // offsets under the new epoch.
            if (_state == CoordinatorState.Stable)
            {
                Volatile.Write(ref _membershipFenced, 0);
            }

            if (Volatile.Read(ref _maxPollExpiredAtPollVersion) != Volatile.Read(ref _pollVersion))
            {
                Volatile.Write(ref _maxPollExpiredAtPollVersion, -1);
            }

            return true;
        }
    }

    internal bool IsAssignmentSyncCurrent(int assignmentVersion)
    {
        return _state == CoordinatorState.Stable
        && Volatile.Read(ref _assignmentVersion) == assignmentVersion
        && Volatile.Read(ref _assignmentProcessingCount) == 0
        && _revokedPartitionsSinceLastSync.IsEmpty
        && Volatile.Read(ref _fatalHeartbeatException) is null
        && Volatile.Read(ref _maxPollExpiredAtPollVersion) < 0;
    }

    internal bool TryRecordPollFast()
    {
        return TryRecordPollFast(out _);
    }

    /// <summary>
    /// Records a poll without taking the coordinator lock. <paramref name="timestamp"/>
    /// is the <see cref="Stopwatch.GetTimestamp"/> value this call read, or 0 when an
    /// early-out branch never needed one — callers can reuse it to avoid a second read.
    /// </summary>
    internal bool TryRecordPollFast(out long timestamp)
    {
        bool recorded = TryRecordPollFastCore(out timestamp);

        // Thrown after the poll is recorded, so an application that keeps polling through a
        // reported failure is not evicted for max.poll.interval. One field read otherwise.
        if (recorded && Volatile.Read(ref _heartbeatErrorToReport) is not null)
        {
            ThrowIfHeartbeatErrorToReport();
        }

        return recorded;
    }

    private bool TryRecordPollFastCore(out long timestamp)
    {
        // The fatal can be published after the assignment-currency gate. Surface it here,
        // before either a buffered dequeue or the timeout-bound coordinator lock path.
        ThrowIfFatalHeartbeatException();

        timestamp = 0;

        // Heartbeat expiry invokes user callbacks outside _lock. Keep its poll generation
        // unchanged so EnsureActiveGroup cannot rejoin until notification completes.
        if (Volatile.Read(ref _maxPollLossNotificationPending) != 0)
        {
            return true;
        }

        if (Volatile.Read(ref _foregroundPollActivityCount) != 0)
        {
            RefreshPollDeadline();
            return true;
        }

        // One timestamp read serves the expiry check, the poll record, and the caller.
        timestamp = Stopwatch.GetTimestamp();
        if (IsCurrentPollGenerationExpired(timestamp))
        {
            return false;
        }

        RecordPollIfLossNotificationComplete(timestamp);
        return true;
    }

    /// <param name="generation">
    /// The fetch generation <see cref="NotifyRevoking"/> took for these revocations.
    /// </param>
    /// <param name="revocationSequence">
    /// The sequence <see cref="NotifyRevoking"/> recorded for these revocations; 0 when re-queueing
    /// revocations already published. Caller holds <c>_assignmentStateLock</c>.
    /// </param>
    private void EnqueueRevokedPartitions(IEnumerable<TopicPartition> revoked, long generation, long revocationSequence = 0)
    {
        foreach (TopicPartition partition in revoked)
        {
            if (revocationSequence > 0)
            {
                _enqueuedRevocationSequences[partition] =
                    _enqueuedRevocationSequences.TryGetValue(partition, out long current)
                        ? Math.Max(current, revocationSequence)
                        : revocationSequence;
            }

            _revokedPartitionsSinceLastSync.Enqueue((partition, generation));
        }
    }

    /// <summary>
    /// The owner acknowledged a sync covering <paramref name="partition"/>'s revocations up to
    /// <paramref name="coveredSequence"/>: unless it has been revoked again since, its entry is no
    /// longer needed (0, never revoked, answers the same). Runs per acknowledged revocation.
    /// </summary>
    internal void PruneRevocationSequence(TopicPartition partition, long coveredSequence)
    {
        if (_lastPartitionRevocationSequences.TryGetValue(partition, out long last) && last <= coveredSequence)
        {
            // Conditional on the value read, so a newer revocation recorded meanwhile is kept.
            ((ICollection<KeyValuePair<TopicPartition, long>>)_lastPartitionRevocationSequences).Remove(
                new KeyValuePair<TopicPartition, long>(partition, last));
        }
    }

    /// <summary>The latest revocation sequence of <paramref name="partition"/>, 0 if never revoked.</summary>
    internal long GetLastRevocationSequence(TopicPartition partition)
    {
        return _lastPartitionRevocationSequences.TryGetValue(partition, out long sequence) ? sequence : 0;
    }

    internal IDisposable RegisterRuntimeRebalanceListener(IRebalanceListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        if (Interlocked.CompareExchange(ref _runtimeRebalanceListener, listener, null) is not null)
        {
            throw new InvalidOperationException("A partitioned runtime rebalance listener is already registered.");
        }

        return new RuntimeRebalanceListenerRegistration(this, listener);
    }

    private void UnregisterRuntimeRebalanceListener(IRebalanceListener listener)
    {
        Interlocked.CompareExchange(ref _runtimeRebalanceListener, null, listener);
    }

    private sealed class RuntimeRebalanceListenerRegistration(
        ConsumerCoordinator coordinator,
        IRebalanceListener listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                coordinator.UnregisterRuntimeRebalanceListener(listener);
            }
        }
    }

    private static void RemoveEmptyTopicGroups<TItem>(Dictionary<string, List<TItem>> topicGroups)
    {
        string[]? emptyTopics = null;
        int emptyTopicCount = 0;

        foreach (KeyValuePair<string, List<TItem>> kvp in topicGroups)
        {
            if (kvp.Value.Count != 0)
            {
                continue;
            }

            emptyTopics ??= new string[topicGroups.Count];
            emptyTopics[emptyTopicCount++] = kvp.Key;
        }

        if (emptyTopics is null)
        {
            return;
        }

        for (int i = 0; i < emptyTopicCount; i++)
        {
            topicGroups.Remove(emptyTopics[i]);
        }
    }

    /// <summary>
    /// Forces the coordinator to rejoin the group on the next
    /// <see cref="EnsureActiveGroupAsync(StringSet, CancellationToken)"/> call by transitioning to <see cref="CoordinatorState.Unjoined"/>.
    /// </summary>
    /// <summary>
    /// True while the latest published assignment's OnPartitionsAssigned has not been delivered.
    /// A listener's own flow (a poll from inside its callback) is never held back by it.
    /// </summary>
    internal bool HasPendingAssignmentCallbacks()
    {
        return !Volatile.Read(ref _pendingAssignmentCallbacks).IsCompleted && !IsInsideOwnRebalanceCallback();
    }

    internal bool HasCallbacksForPoll => Volatile.Read(ref _pendingRebalanceCallbackCount) != 0;

    /// <summary>
    /// True while the group waits for the owner's next read: to join (or rejoin), or to deliver
    /// queued rebalance callbacks, including the revocation commit and OnPartitionsAssigned an
    /// assignment synchronization waits for. Background flows leave the assignment alone meanwhile.
    /// A few field reads.
    /// </summary>
    internal bool AwaitsRead =>
        _state != CoordinatorState.Stable ||
        Volatile.Read(ref _leaveInProgress) != 0 ||
        Volatile.Read(ref _pendingRebalanceCallbackCount) != 0 ||
        !_pendingRebalanceCallbacks.IsEmpty ||
        !Volatile.Read(ref _pendingAssignmentCallbacks).IsCompleted ||
        !Volatile.Read(ref _pendingRevocationCommit).IsCompleted;

    /// <summary>
    /// Waits until the latest published assignment's callbacks have been delivered, so the
    /// consumer synchronizes the assignment only after OnPartitionsAssigned (and any seek it
    /// staged) has run. Completes at once in the steady state and inside a listener's callback.
    /// </summary>
    internal ValueTask WaitForAssignmentCallbacksAsync(CancellationToken cancellationToken)
    {
        Task pending = Volatile.Read(ref _pendingAssignmentCallbacks);
        return pending.IsCompleted || IsInsideOwnRebalanceCallback()
            ? default
            : new ValueTask(pending.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// The read's counterpart of <see cref="WaitForAssignmentCallbacksAsync"/>: the read delivers
    /// the queued callbacks itself instead of waiting for them, because no other flow delivers
    /// them. Returns once the latest published assignment's OnPartitionsAssigned and revocation
    /// commit have run. Completes at once in the steady state and inside a listener's callback.
    /// </summary>
    internal async ValueTask DeliverAssignmentCallbacksAsync(CancellationToken cancellationToken)
    {
        while (!IsInsideOwnRebalanceCallback())
        {
            Task assignmentCallbacks = Volatile.Read(ref _pendingAssignmentCallbacks);
            Task revocationCommit = Volatile.Read(ref _pendingRevocationCommit);
            if (assignmentCallbacks.IsCompleted && revocationCommit.IsCompleted)
            {
                return;
            }

            if (HasQueuedRebalanceCallbacks())
            {
                // Entries leave the queue only once delivered, so this delivers the pending one or
                // waits for the flow delivering it (a close, an unsubscribe's leave).
                await InvokePendingRebalanceCallbacksAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Published, but its entry is not queued yet: the publisher queues it under the
                // state lock it still holds. Rare, and brief.
                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal void RequestRejoin()
    {
        _state = CoordinatorState.Unjoined;
    }

    /// <summary>
    /// Called when the owning consumer starts closing. From then on the coordinator never joins
    /// the group again, whichever path asks (a straggling prefetch, an offset-fetch recovery),
    /// so close cannot end with a new membership and a live heartbeat.
    /// </summary>
    internal void BeginClose()
    {
        Volatile.Write(ref _closing, 1);
    }

    /// <summary>
    /// The owner no longer wants group membership (Unsubscribe, or a switch to manual assignment).
    /// Synchronously, no join starts and no heartbeat is installed from here on, and a heartbeat
    /// response still in flight is discarded instead of publishing an assignment. A background
    /// leave then stops the heartbeat, runs the owner's revoked-offset commit (auto commit) and
    /// OnPartitionsRevoked for the partitions the member owns, sends the KIP-848 leave
    /// heartbeat (MemberEpoch -1, static members included: the member stops consuming rather than
    /// restarting) and resets the membership. A later subscription waits for that leave and joins
    /// with a fresh membership; close and disposal wait for it too. Never blocks the caller.
    /// </summary>
    /// <param name="holdUntilReleased">
    /// True when the owner still has state to hand over (its departing offsets): the leave delivers
    /// no revocation until <see cref="ReleaseLeaveRequest"/>. The owner releases it in a finally.
    /// </param>
    internal void RequestLeaveGroup(bool holdUntilReleased = false)
    {
        if (string.IsNullOrEmpty(_options.GroupId))
        {
            return;
        }

        // Before reading _membershipRequested: a join either sees this flag or is seen below.
        Interlocked.Exchange(ref _leaveRequested, 1);

        // A heartbeat failure not yet reported belongs to the subscription being left.
        ClearHeartbeatErrorToReport();

        // Before the owner drops its staged rebalance seeks: a callback whose notification
        // predates this (queued, or running now) can no longer stage one (WasRevokedSince).
        RecordLeaveRevocation();
        if (Volatile.Read(ref _membershipRequested) == 0
            || Volatile.Read(ref _closing) != 0
            || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Stops a heartbeat response in flight from publishing (it is validated under the state
        // lock); the leave sets it again under that lock, after any join in flight completes.
        if (_state == CoordinatorState.Stable)
        {
            _state = CoordinatorState.Unjoined;
        }

        lock (_leaveGate)
        {
            // A leave still running covers this request: no join can start a new membership
            // until it has completed (see WaitForPendingLeaveAsync).
            if (!_pendingLeave.IsCompleted)
            {
                return;
            }

            // A leave started from inside a rebalance callback must not inherit the callback's
            // drain scope, or it would skip the callbacks it has to deliver.
            bool restoreFlow = !ExecutionContext.IsFlowSuppressed();
            AsyncFlowControl flowControl = default;
            if (restoreFlow)
            {
                flowControl = ExecutionContext.SuppressFlow();
            }

            try
            {
                Volatile.Write(ref _leaveInProgress, 1);
                var ownerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!holdUntilReleased)
                {
                    ownerReady.TrySetResult();
                }

                Volatile.Write(ref _leaveOwnerReady, ownerReady);
                Volatile.Write(ref _pendingLeave, Task.Run(() => LeaveGroupForUnsubscribeAsync(ownerReady.Task)));
            }
            finally
            {
                if (restoreFlow)
                {
                    flowControl.Undo();
                }
            }
        }
    }

    /// <summary>
    /// True while a leave (Unsubscribe or a switch to manual assignment) is in progress, from the
    /// request until the membership is reset. Revocations delivered meanwhile end that membership.
    /// </summary>
    internal bool IsLeaveInProgress => Volatile.Read(ref _leaveInProgress) != 0;

    /// <summary>
    /// True when the calling flow is a rebalance callback delivered while a leave is in progress:
    /// a commit from it belongs to the departing membership.
    /// </summary>
    /// <remarks>
    /// Also true after the leave has completed for a callback it started and stopped waiting for
    /// (one that overran the rebalance timeout): such a callback still belongs to the membership
    /// that ended.
    /// </remarks>
    internal bool IsInsideLeaveRevocation =>
        IsInsideOwnRebalanceCallback()
        && (IsLeaveInProgress || s_drainScope.Value is { IsLeave: true });

    /// <summary>
    /// Waits for a leave in progress before a commit of the owner's own (manual or later) offsets:
    /// the departing member identity is about to be reset, so such a commit runs after the leave,
    /// as a non-member commit, like an offset fetch made while leaving. Commits made by the
    /// leave's own revocation (its revoked-offset commit and callbacks) run inside its delivery
    /// and do not wait. One volatile read when no leave is running.
    /// </summary>
    internal ValueTask WaitForLeaveBeforeCommitAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _leaveInProgress) == 0 || IsInsideOwnRebalanceCallback())
        {
            return default;
        }

        Task pendingLeave = Volatile.Read(ref _pendingLeave);
        return pendingLeave.IsCompleted
            ? default
            : new ValueTask(pendingLeave.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// The owner has handed over its state for a leave it requested with holdUntilReleased; the
    /// leave may deliver its revocations. Harmless when no leave waits for it.
    /// </summary>
    internal void ReleaseLeaveRequest()
    {
        Volatile.Read(ref _leaveOwnerReady)?.TrySetResult();
    }

    /// <summary>
    /// The owner subscribes again: joins are allowed once any leave in progress has completed.
    /// </summary>
    internal void ResumeGroupMembership()
    {
        Interlocked.Exchange(ref _leaveRequested, 0);
    }

    /// <summary>
    /// Waits for a leave in progress before a join. Returns false when the owner has asked to
    /// leave, so the caller must not join.
    /// </summary>
    private async ValueTask<bool> WaitForPendingLeaveAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _leaveRequested) != 0)
        {
            return false;
        }

        Task pendingLeave = Volatile.Read(ref _pendingLeave);
        if (pendingLeave.IsCompleted)
        {
            return true;
        }

        await pendingLeave.WaitAsync(cancellationToken).ConfigureAwait(false);

        // Unsubscribed again while waiting: RequestLeaveGroup saw this leave still running and
        // started none, so this must not join either.
        return Volatile.Read(ref _leaveRequested) == 0;
    }

    private async Task LeaveGroupForUnsubscribeAsync(Task ownerReady)
    {
        try
        {
            // Stopped first, without the state lock: the loop may be waiting for that lock, or
            // be delivering a callback. No heartbeat is installed again while the leave is
            // requested, and a join already in flight finishes before the lock is taken below.
            await StopHeartbeatAsyncCore(_leaveCancellation.Token).ConfigureAwait(false);

            // The owner is still capturing what the revocations below commit.
            await ownerReady.WaitAsync(_leaveCancellation.Token).ConfigureAwait(false);

            await _lock.WaitAsync(_leaveCancellation.Token).ConfigureAwait(false);
            try
            {
                _state = CoordinatorState.Unjoined;
                ReleaseAssignmentForLeave();
            }
            finally
            {
                _lock.Release();
            }

            // Callbacks queued for the membership (an earlier assignment's, a loss) are delivered
            // in order before the revocation, within the window the broker allows a rebalance.
            // Ones a listener does not finish in time stay queued for the next drain or disposal.
            using (var callbacks = CancellationTokenSource.CreateLinkedTokenSource(_leaveCancellation.Token))
            {
                callbacks.CancelAfter(_options.RebalanceTimeoutMs);
                await InvokePendingRebalanceCallbacksUnlessCancelledAsync(callbacks.Token).ConfigureAwait(false);
            }

            if (CanSendLeaveRequest)
            {
                using var leaveTimeout = CancellationTokenSource.CreateLinkedTokenSource(_leaveCancellation.Token);
                leaveTimeout.CancelAfter(_options.RequestTimeoutMs);
                await SendConsumerProtocolLeaveRequestAsync(
                    ConsumerGroupMembershipOperation.LeaveGroup,
                    leaveTimeout.Token).ConfigureAwait(false);
            }

            await _lock.WaitAsync(_leaveCancellation.Token).ConfigureAwait(false);
            try
            {
                ResetMemberState();
            }
            finally
            {
                _lock.Release();
            }
        }
        catch (OperationCanceledException) when (_leaveCancellation.IsCancellationRequested)
        {
            // Disposal: the consumer is going away and its own teardown ends the membership.
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
        catch (Exception ex)
        {
            LogLeaveGroupRequestFailed(ex);
        }
        finally
        {
            Volatile.Write(ref _leaveInProgress, 0);
        }
    }

    private void RecordLeaveRevocation()
    {
        Volatile.Write(ref _leaveRevocationSequence, Interlocked.Increment(ref _revocationSequence));
    }

    /// <summary>
    /// Releases the published assignment for a leave and queues its OnPartitionsRevoked. Caller
    /// holds <c>_lock</c>. Unlike a broker revocation it does not notify the consumer's revocation
    /// hooks: the consumer already dropped its state for these partitions (and may own some of
    /// them again through manual assignment), and the leave commits nothing.
    /// </summary>
    private void ReleaseAssignmentForLeave()
    {
        // A join that was in flight when the leave was requested published its assignment
        // after the request; its callbacks' seeks are stale too.
        RecordLeaveRevocation();

        lock (_assignmentStateLock)
        {
            HashSet<TopicPartition> owned = _assignedPartitions;
            _assignedPartitions = [];
            _newlyExpandedPartitions = [];
            _unresolvedAssignment = null;
            _unresolvedResolvedNames = null;
            if (owned.Count == 0)
            {
                return;
            }

            Interlocked.Increment(ref _assignmentVersion);
            EnqueuePendingRebalanceCallback(
                new PendingRebalanceCallback
                {
                    // The completion makes the drain run the owner's revoked-offset commit (auto
                    // commit) before OnPartitionsRevoked, as for a broker revocation. Nothing
                    // waits for it: no assignment sync follows a leave.
                    Deferred = new ConsumerHeartbeatResult(
                        AssignmentChanged: true,
                        Revoked: owned.ToList(),
                        Assigned: null,
                        RevocationCommitCompletion: new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously)),
                    Assignment = _assignedPartitions
                });
        }

        _unresolvedRefresher.Reset();
    }

    /// <summary>
    /// Ensures the consumer has joined the group.
    /// </summary>
    public ValueTask EnsureActiveGroupAsync(
        StringSet topics,
        CancellationToken cancellationToken)
    {
        return EnsureActiveGroupAsync(topics, null, cancellationToken);
    }

    public ValueTask EnsureActiveGroupAsync(
        StringSet topics,
        string? subscribedTopicRegex,
        CancellationToken cancellationToken)
    {
        return EnsureActiveGroupAsync(
            topics,
            subscribedTopicRegex,
            Volatile.Read(ref _subscriptionGeneration),
            cancellationToken);
    }

    /// <param name="subscriptionGeneration">
    /// <see cref="SubscriptionGeneration"/> read before the owner read <paramref name="topics"/>
    /// and <paramref name="subscribedTopicRegex"/>.
    /// </param>
    internal ValueTask EnsureActiveGroupAsync(
        StringSet topics,
        string? subscribedTopicRegex,
        int subscriptionGeneration,
        CancellationToken cancellationToken)
    {
        return EnsureActiveGroupAsync(
            topics,
            subscribedTopicRegex,
            subscriptionGeneration,
            deliverRebalanceCallbacks: true,
            cancellationToken);
    }

    /// <param name="deliverRebalanceCallbacks">
    /// False for a background flow (the owner's prefetch loop). It never runs a rebalance callback
    /// and never joins, because a join delivers callbacks: it leaves both to the application's next
    /// read, so a callback never overlaps the application's code between reads.
    /// </param>
    internal async ValueTask EnsureActiveGroupAsync(
        StringSet topics,
        string? subscribedTopicRegex,
        int subscriptionGeneration,
        bool deliverRebalanceCallbacks,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ConsumerCoordinator));
        }

        if (string.IsNullOrEmpty(_options.GroupId))
        {
            return;
        }

        ThrowIfFatalHeartbeatException();

        // A membership that is being left is not current: the join path waits for the leave.
        // One volatile int read, and only for a stable member.
        if (_state == CoordinatorState.Stable && Volatile.Read(ref _leaveInProgress) == 0)
        {
            // Callbacks queued while the member is Stable (a heartbeat's reconciliation, a loss, or
            // callbacks whose cancellation deferred them): no rejoin will deliver them, so the
            // read delivers them before returning.
            if (HasCallbacksForPoll)
            {
                if (!deliverRebalanceCallbacks)
                {
                    return;
                }

                await InvokePendingRebalanceCallbacksAsync(cancellationToken).ConfigureAwait(false);

                // A fence or expiry that queued one of those callbacks ended the membership: fall
                // through to recovery instead of carrying on as a member.
                if (_state != CoordinatorState.Stable)
                {
                    await EnsureActiveGroupConsumerProtocolAsync(
                            topics,
                            subscribedTopicRegex,
                            subscriptionGeneration,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            // The steady poll path: one snapshot read and, with the owner passing the same topics
            // set it sent, a reference comparison.
            SubscriptionState subscription = _subscriptionState;
            if (SubscriptionMatches(subscription, topics, subscribedTopicRegex))
            {
                // Same topics, possibly read at a newer generation: requests now answer it.
                if (subscriptionGeneration > subscription.Generation)
                {
                    UpdateSubscription(topics, subscribedTopicRegex, subscriptionGeneration);
                }

                return;
            }

            if (subscribedTopicRegex is not null)
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                    _coordinatorId, _getCoordinationConnectionIndex(), cancellationToken).ConfigureAwait(false);
                EnsureServerSideRegexSupported(connectionLease.Connection, subscribedTopicRegex);
            }
        }

        if (!deliverRebalanceCallbacks)
        {
            return;
        }

        await EnsureActiveGroupConsumerProtocolAsync(
                topics,
                subscribedTopicRegex,
                subscriptionGeneration,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the coordinator as unknown, forcing re-discovery on next operation.
    /// </summary>
    private void MarkCoordinatorUnknown()
    {
        _coordinatorId = -1;
        _state = CoordinatorState.Unjoined;
    }

    /// <summary>
    /// Returns true if the error code indicates a retriable coordinator error.
    /// </summary>
    private static bool IsRetriableCoordinatorError(ErrorCode? errorCode)
    {
        return errorCode is ErrorCode.NotCoordinator
            or ErrorCode.CoordinatorNotAvailable
            or ErrorCode.CoordinatorLoadInProgress;
    }

    /// <summary>
    /// Classifies a failed join attempt. Transport and connection-setup failures (a coordinator
    /// that refuses or resets connections, a socket that died mid-request, DNS, setup timeouts)
    /// are retried with backoff until the rebalance timeout, like the fetch path: the coordinator
    /// may be restarting or may have moved. Typed group errors have dedicated handlers, and
    /// broker-version and auth failures are fatal.
    /// </summary>
    /// <remarks>
    /// Does not look at the caller's token: a failure that lands after cancellation must still be
    /// caught so the loop reports <see cref="OperationCanceledException"/> rather than letting a
    /// raw socket exception escape a consumer that is shutting down during an outage. A
    /// connection retired by pool churn is retried only while this coordinator is alive, so the
    /// loop cannot spin under the state lock against a disposed pool.
    /// </remarks>
    private bool IsRetriableJoinFailure(Exception exception)
    {
        return TransportFailureClassifier.IsRetriable(
            exception,
            TransportRetryPolicy.GroupJoin,
            ownerDisposed: Volatile.Read(ref _disposed) != 0);
    }

    private async ValueTask StoreFatalHeartbeatExceptionAsync(KafkaException exception)
    {
        Interlocked.CompareExchange(ref _fatalHeartbeatException, exception, null);

        try
        {
            await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            _state = CoordinatorState.Unjoined;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void ThrowIfFatalHeartbeatException()
    {
        Errors.KafkaException? exception = Interlocked.Exchange(ref _fatalHeartbeatException, null);
        if (exception is not null)
        {
            throw exception;
        }
    }

    /// <summary>
    /// Whether the member survives a heartbeat failure that it still reports to the application.
    /// The broker answers TopicAuthorizationFailed when the member may not describe a subscribed
    /// topic. As in the Java client, the member keeps its epoch and assignment and keeps
    /// heartbeating, so it recovers once the missing ACL is granted. The exception is
    /// <see cref="KafkaException.IsRetriable"/>, so the prefetch loop does not end on it. Group and
    /// cluster authorization failures stay fatal.
    /// </summary>
    private static bool IsReportedHeartbeatError(Exception exception)
    {
        return exception is AuthorizationException { ErrorCode: ErrorCode.TopicAuthorizationFailed, IsRetriable: true };
    }

    /// <summary>
    /// Queues <paramref name="exception"/> for the next foreground poll. One still unreported is
    /// kept, so the application sees at most one per failed heartbeat.
    /// </summary>
    private void ReportHeartbeatError(KafkaException exception)
    {
        // A membership that is leaving reports nothing: the application has unsubscribed.
        if (Volatile.Read(ref _leaveRequested) != 0)
        {
            return;
        }

        Interlocked.CompareExchange(ref _heartbeatErrorToReport, exception, null);
    }

    /// <summary>A heartbeat succeeded: a failure not yet reported no longer holds.</summary>
    private void ClearHeartbeatErrorToReport()
    {
        if (Volatile.Read(ref _heartbeatErrorToReport) is not null)
        {
            Volatile.Write(ref _heartbeatErrorToReport, null);
        }
    }

    private void ThrowIfHeartbeatErrorToReport()
    {
        KafkaException? exception = Interlocked.Exchange(ref _heartbeatErrorToReport, null);
        if (exception is not null)
        {
            throw exception;
        }
    }

    private static bool SetEquals(StringSet? current, StringSet next)
    {
        if (ReferenceEquals(current, next))
        {
            return true;
        }

        if (current is null || current.Count != next.Count)
        {
            return false;
        }

        foreach (string topic in next)
        {
            if (!current.Contains(topic))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// What a heartbeat request carries: the generation stamp, whether the subscription changed
    /// since the broker last acknowledged it, the subscription itself, and the versions that
    /// <see cref="MarkSubscriptionSent"/> needs once the request succeeds. Reading does not consume
    /// the change: a request that fails leaves it pending for the next one.
    /// </summary>
    private (int Generation, bool Changed, string? Regex, StringSet? Topics, int Version, int LastSent)
        ReadSubscriptionForRequest()
    {
        int lastSent = Volatile.Read(ref _lastSentSubscriptionVersion);
        SubscriptionState state = _subscriptionState;
        return (state.Generation, lastSent != state.Version, state.Regex, state.Topics, state.Version, lastSent);
    }

    /// <summary>
    /// Records that a request carrying subscription <paramref name="version"/> got a successful
    /// response. Only advances from the value read when the request was built, so a newer change
    /// already acknowledged is never moved back; a lost race only resends the subscription.
    /// </summary>
    private void MarkSubscriptionSent(int version, int lastSent)
    {
        if (version != lastSent)
        {
            Interlocked.CompareExchange(ref _lastSentSubscriptionVersion, version, lastSent);
        }
    }

    // Runs inside UpdateSubscription once the new topics are visible to heartbeat requests.
    internal Action? AfterSubscriptionTopicsUpdatedForTest
    {
        get; set;
    }

    internal (int Generation, bool Changed, StringSet? Topics) ReadSubscriptionForRequestForTest()
    {
        (int generation, bool changed, _, StringSet? topics, _, _) = ReadSubscriptionForRequest();
        return (generation, changed, topics);
    }

    private bool SubscriptionMatches(StringSet topics, string? subscribedTopicRegex)
    {
        return SubscriptionMatches(_subscriptionState, topics, subscribedTopicRegex);
    }

    private static bool SubscriptionMatches(SubscriptionState state, StringSet topics, string? subscribedTopicRegex)
    {
        return string.Equals(state.Regex, subscribedTopicRegex, StringComparison.Ordinal) &&
        SetEquals(state.Topics, topics);
    }

    /// <summary>
    /// Requests built from here on send the owner subscription read at
    /// <paramref name="subscriptionGeneration"/>, as one snapshot replacing the current one. A call
    /// with an older generation than the snapshot's is stale and changes nothing.
    /// </summary>
    private void UpdateSubscription(StringSet topics, string? subscribedTopicRegex, int subscriptionGeneration)
    {
        while (true)
        {
            SubscriptionState current = _subscriptionState;
            if (subscriptionGeneration < current.Generation)
            {
                return;
            }

            bool matches = SubscriptionMatches(current, topics, subscribedTopicRegex);
            if (matches && subscriptionGeneration == current.Generation)
            {
                return;
            }

            SubscriptionState next = matches
                ? new SubscriptionState(current.Topics, current.Regex, subscriptionGeneration, current.Version)
                : new SubscriptionState(topics, subscribedTopicRegex, subscriptionGeneration, current.Version + 1);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _subscriptionState, next, current), current))
            {
                if (!matches)
                {
                    AfterSubscriptionTopicsUpdatedForTest?.Invoke();
                }

                return;
            }
        }
    }

    private ValueTask FindCoordinatorAsync(CancellationToken cancellationToken)
    {
        return FindCoordinatorCoreAsync(retryOnFailure: true, cancellationToken);
    }

    private async ValueTask FindCoordinatorCoreAsync(bool retryOnFailure, CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0 && retryOnFailure)
        {
            // A graceful broker shutdown can publish an empty broker list. Refresh from
            // bootstrap before discovery; a still-empty snapshot belongs to the caller's
            // existing coordinator retry/deadline policy, not a fatal consumer invariant.
            await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, cancellationToken)
                .ConfigureAwait(false);
            brokers = _metadataManager.Metadata.GetBrokers();
        }

        if (brokers.Count == 0)
        {
            throw new Errors.GroupException(ErrorCode.CoordinatorNotAvailable,
                "No brokers available for coordinator discovery")
            {
                GroupId = _options.GroupId
            };
        }

        var request = new FindCoordinatorRequest
        {
            Key = _options.GroupId!,
            KeyType = CoordinatorType.Group
        };

        // Retry loop for transient errors (CoordinatorNotAvailable, CoordinatorLoadInProgress)
        int maxRetries = retryOnFailure ? 5 : 1;
        int cursor = Volatile.Read(ref _coordinatorLookupCursor);
        int failedLookups = 0;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                // Cycle through brokers on retries to avoid wasting all attempts on one
                // unavailable broker. The cursor outlives this call, so the next lookup starts
                // at the broker that answered instead of at a dead first broker again.
                BrokerNode broker = brokers[(int)((uint)(cursor + attempt) % (uint)brokers.Count)];
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                    broker.NodeId,
                    _getCoordinationConnectionIndex(),
                    cancellationToken)
                    .ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;

                // Use negotiated API version
                short findCoordinatorVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.FindCoordinator,
                    FindCoordinatorRequest.LowestSupportedVersion,
                    FindCoordinatorRequest.HighestSupportedVersion);

                FindCoordinatorResponse response = await connection.SendWithClientTelemetryAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                    request,
                    findCoordinatorVersion, TelemetryMetricCollector,
                    cancellationToken).ConfigureAwait(false);

                if (response.Coordinators.Count == 0)
                {
                    throw new Errors.GroupException(ErrorCode.CoordinatorNotAvailable,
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

                // Retry on transient coordinator errors
                if (errorCode == ErrorCode.CoordinatorNotAvailable ||
                    errorCode == ErrorCode.CoordinatorLoadInProgress)
                {
                    if (attempt == maxRetries - 1)
                    {
                        break;
                    }

                    int retryDelayMs = CalculateRequestRetryBackoff(attempt + 1);
                    LogCoordinatorNotAvailableRetry(attempt + 1, maxRetries, retryDelayMs);

                    await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (errorCode != ErrorCode.None)
                {
                    if (errorCode == ErrorCode.GroupAuthorizationFailed)
                    {
                        throw KafkaException.FromErrorCode(errorCode, $"FindCoordinator failed: {errorCode}");
                    }

                    throw new Errors.GroupException(errorCode, $"FindCoordinator failed: {errorCode}")
                    {
                        GroupId = _options.GroupId
                    };
                }

                // Route first, then publish the ID: a concurrent reader of _coordinatorId must
                // never find the pool still considers the coordinator unknown.
                _connectionPool.RegisterBroker(nodeId, host, port);
                _coordinatorId = nodeId;
                Volatile.Write(ref _coordinatorLookupCursor, cursor + attempt);

                LogFoundCoordinator(nodeId, _options.GroupId!);
                return;
            }
            catch (Exception ex) when (IsRetriableLookupFailure(ex))
            {
                // A failure that lands after cancellation reports the cancellation, not a raw
                // socket exception.
                cancellationToken.ThrowIfCancellationRequested();

                if (attempt == maxRetries - 1)
                {
                    throw new Errors.GroupException(
                        ErrorCode.CoordinatorNotAvailable,
                        $"FindCoordinator failed after {maxRetries} retries: {ex.Message}",
                        ex)
                    {
                        GroupId = _options.GroupId
                    };
                }

                // Every known broker failed once: the broker list itself may be stale (a
                // broker that left still listed, a replacement not yet known).
                if (++failedLookups % brokers.Count == 0)
                {
                    await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, cancellationToken)
                        .ConfigureAwait(false);
                    IReadOnlyList<BrokerNode> refreshedBrokers = _metadataManager.Metadata.GetBrokers();
                    if (refreshedBrokers.Count > 0)
                    {
                        brokers = refreshedBrokers;
                    }
                }

                int retryDelayMs = CalculateRequestRetryBackoff(attempt + 1);
                LogCoordinatorNotAvailableRetry(attempt + 1, maxRetries, retryDelayMs);
                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new Errors.GroupException(ErrorCode.CoordinatorNotAvailable,
            $"FindCoordinator failed after {maxRetries} retries: CoordinatorNotAvailable")
        {
            GroupId = _options.GroupId
        };
    }

    private bool IsRetriableLookupFailure(Exception exception)
    {
        return TransportFailureClassifier.IsRetriable(
            exception,
            TransportRetryPolicy.Request,
            ownerDisposed: Volatile.Read(ref _disposed) != 0);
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
        TimeSpan rebalanceTimeout)
    {
        TimeSpan remaining = rebalanceTimeout - elapsed;
        return remaining <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Min(retryDelayMs, remaining.TotalMilliseconds));
    }

    private Task DelayForJoinRetryAsync(
        int failureCount,
        long startedAt,
        TimeSpan rebalanceTimeout,
        CancellationToken cancellationToken)
    {
        return Task.Delay(
            GetJoinRetryDelay(
                CalculateRequestRetryBackoff(failureCount),
                Stopwatch.GetElapsedTime(startedAt),
                rebalanceTimeout),
            cancellationToken);
    }

    /// <summary>
    /// Serializes heartbeat loop starts to prevent concurrent callers from orphaning a loop.
    /// Without this guard, two threads exiting EnsureActiveGroupAsync simultaneously could both
    /// snapshot the same old CTS/task, cancel it, and each assign new CTS/task fields — the first
    /// writer's heartbeat loop would be overwritten and its CTS never cancelled.
    /// </summary>
    private async ValueTask StartHeartbeatCoreAsync(Func<CancellationToken, Task> loopFactory, int intervalMs)
    {
        Task? oldTask;
        CancellationTokenSource? oldCts;

        lock (_heartbeatGuard)
        {
            // Once close or disposal has begun no heartbeat starts, whichever path asks: a join
            // that was already in flight (a listener that ignored cancellation kept it past close's
            // wait) completes as a member but is never kept alive. The stop in close or disposal
            // takes this lock after setting the flag, so a heartbeat installed just before is
            // stopped there.
            // Nor while the owner has asked to leave: a join that was already in flight completes,
            // but its membership is not kept alive, and the leave ends it.
            if (Volatile.Read(ref _closing) != 0
                || Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _leaveRequested) != 0)
            {
                return;
            }

            oldCts = _heartbeatCts;
            oldTask = _heartbeatTask;

            // Log inside the lock so only the thread that actually installs a new heartbeat emits the message.
            LogHeartbeatStarted(intervalMs);

            _heartbeatCts = new CancellationTokenSource();
            _heartbeatTask = loopFactory(_heartbeatCts.Token);
        }

        // Clean up old heartbeat outside the lock (awaiting is safe here since the new
        // heartbeat is already running and the fields have been atomically swapped).
        if (oldCts is not null)
        {
            await oldCts.CancelAsync().ConfigureAwait(false);

            if (oldTask is not null)
            {
                try
                {
                    await oldTask.WaitAsync(s_heartbeatStopTimeout).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cancellation/timeout exceptions from old heartbeat
                }
            }

            oldCts.Dispose();
        }
    }

    private async ValueTask InvokeRebalanceListenerAsync(
        string callbackName,
        IReadOnlyList<TopicPartition> partitions,
        IRebalanceListener listener,
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        CancellationToken cancellationToken)
    {
        ThrowIfCallbackDeliveryStopped(cancellationToken);
        try
        {
            LogRebalanceListenerCall(callbackName, partitions.Count);
            await callback(listener, partitions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!KeepsCallbackQueued(ex, cancellationToken))
        {
            LogRebalanceListenerCallbackError(callbackName, ex);
        }
    }

    /// <summary>
    /// True when a listener's exception leaves its callback queued for a later delivery instead of
    /// being logged. That is a cancellation, except one of the listener's own (the delivery's token
    /// is not cancelled) while the membership ends: no rejoin follows to deliver the callback
    /// again, and it must not stop the final commit or the leave. Runs only when a listener throws.
    /// </summary>
    private bool KeepsCallbackQueued(Exception exception, CancellationToken cancellationToken)
    {
        return exception is OperationCanceledException
            && (cancellationToken.IsCancellationRequested
                || (Volatile.Read(ref _closing) == 0
                    && Volatile.Read(ref _leaveInProgress) == 0
                    && Volatile.Read(ref _disposed) == 0));
    }

    private async ValueTask InvokeConsumerAwareRebalanceListenerAsync(
        string callbackName,
        IReadOnlyList<TopicPartition> partitions,
        IConsumerAwareRebalanceListener listener,
        Func<
            IConsumerAwareRebalanceListener,
            IRebalanceConsumer,
            IEnumerable<TopicPartition>,
            CancellationToken,
            ValueTask> consumerAwareCallback,
        IEnumerable<TopicPartition> newlyAssigned,
        HashSet<TopicPartition> assignment,
        long revocationSequence,
        CancellationToken cancellationToken)
    {
        ThrowIfCallbackDeliveryStopped(cancellationToken);
        IRebalanceConsumerScope? consumerScope = null;
        try
        {
            LogRebalanceListenerCall(callbackName, partitions.Count);
            consumerScope = _createRebalanceConsumerScope!(
                assignment,
                newlyAssigned,
                revocationSequence);
            await consumerAwareCallback(
                listener,
                consumerScope,
                partitions,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!KeepsCallbackQueued(ex, cancellationToken))
        {
            LogRebalanceListenerCallbackError(callbackName, ex);
        }
        finally
        {
            consumerScope?.Invalidate();
        }
    }

    private async ValueTask InvokeRebalanceListenersAsync(
        string callbackName,
        IReadOnlyList<TopicPartition> partitions,
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        Func<
            IConsumerAwareRebalanceListener,
            IRebalanceConsumer,
            IEnumerable<TopicPartition>,
            CancellationToken,
            ValueTask> consumerAwareCallback,
        IEnumerable<TopicPartition> newlyAssigned,
        PendingRebalanceCallback? progress,
        AssignedCallbackInfo? assignedCallback,
        CancellationToken cancellationToken)
    {
        // With progress, listeners that already completed this notification are skipped and each
        // one that completes is recorded, so a retry after cancellation resumes at the interrupted
        // listener. Configured listeners are fixed and the runtime listener is last, so a
        // listener's position is stable across retries.
        int completed = progress?.ListenersCompleted ?? 0;
        int position = 0;

        IRebalanceListener? configuredListener = _rebalanceListener;
        if (configuredListener is not null && position++ >= completed)
        {
            AssignedCallbackContext? context = BeginAssignedCallback(assignedCallback);
            try
            {
                await InvokeRebalanceListenerAsync(
                    callbackName,
                    partitions,
                    configuredListener,
                    callback,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndAssignedCallback(context);
            }

            progress?.ListenersCompleted = position;
        }

        IConsumerAwareRebalanceListener? consumerAwareListener = _consumerAwareRebalanceListener;
        if (consumerAwareListener is not null && position++ >= completed)
        {
            AssignedCallbackContext? context = BeginAssignedCallback(assignedCallback);
            try
            {
                await InvokeConsumerAwareRebalanceListenerAsync(
                    callbackName,
                    partitions,
                    consumerAwareListener,
                    consumerAwareCallback,
                    newlyAssigned,
                    // A queued callback's scope shows the assignment it was queued under, not one
                    // published since.
                    progress?.Assignment ?? _assignedPartitions,
                    // Likewise the revocations it predates: a seek it stages for a partition
                    // revoked since then is discarded.
                    progress?.RevocationSequence ?? Volatile.Read(ref _revocationSequence),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndAssignedCallback(context);
            }

            progress?.ListenersCompleted = position;
        }

        IRebalanceListener[]? additionalListeners = _additionalRebalanceListeners;
        if (additionalListeners is not null)
        {
            for (int index = 0; index < additionalListeners.Length; index++)
            {
                if (position++ < completed)
                {
                    continue;
                }

                AssignedCallbackContext? context = BeginAssignedCallback(assignedCallback);
                try
                {
                    await InvokeRebalanceListenerAsync(
                        callbackName,
                        partitions,
                        additionalListeners[index],
                        callback,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    EndAssignedCallback(context);
                }

                progress?.ListenersCompleted = position;
            }
        }

        IRebalanceListener? runtimeListener = Volatile.Read(ref _runtimeRebalanceListener);
        if (runtimeListener is not null && position++ >= completed)
        {
            AssignedCallbackContext? context = BeginAssignedCallback(assignedCallback);
            try
            {
                await InvokeRebalanceListenerAsync(
                    callbackName,
                    partitions,
                    runtimeListener,
                    callback,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndAssignedCallback(context);
            }

            progress?.ListenersCompleted = position;
        }
    }

    /// <summary>
    /// Starts one listener's OnPartitionsAssigned call: a context of its own, so work an earlier
    /// listener left running never sees a later listener's call as live. Allocated once per
    /// listener call, never per message. The caller's async flow carries it into the listener.
    /// </summary>
    private AssignedCallbackContext? BeginAssignedCallback(AssignedCallbackInfo? assignedCallback)
    {
        if (assignedCallback is null)
        {
            return null;
        }

        var context = new AssignedCallbackContext(
            this,
            assignedCallback.Partitions,
            assignedCallback.RevocationSequence);
        s_assignedCallback.Value = context;
        // Published before the generation is read, as an abandon bumps the generation before it
        // reads the context: an abandon either sees this context or is seen here. A subscription
        // change since the assignment was published starts the call with staging ended.
        Interlocked.Exchange(ref _currentAssignedCallback, context);
        if (assignedCallback.SubscriptionGeneration != Volatile.Read(ref _subscriptionGeneration))
        {
            context.Deactivate();
        }

        Interlocked.Increment(ref _assignedCallbacksRunning);
        return context;
    }

    private void EndAssignedCallback(AssignedCallbackContext? context)
    {
        if (context is null)
        {
            return;
        }

        context.Deactivate();
        Interlocked.CompareExchange(ref _currentAssignedCallback, null, context);
        Interlocked.Decrement(ref _assignedCallbacksRunning);
        s_assignedCallback.Value = null;
    }

    /// <summary>What every listener call of one OnPartitionsAssigned delivery shares.</summary>
    private sealed class AssignedCallbackInfo(
        HashSet<TopicPartition> partitions,
        long revocationSequence,
        int subscriptionGeneration)
    {
        public HashSet<TopicPartition> Partitions
        {
            get;
        } = partitions;

        public long RevocationSequence
        {
            get;
        } = revocationSequence;

        public int SubscriptionGeneration
        {
            get;
        } = subscriptionGeneration;
    }

    /// <summary>
    /// A rebalance notification not yet delivered: the partitions a fence cleared when
    /// <see cref="Lost"/> is set, otherwise a published assignment change, reserved when it was
    /// published. Only the drainer holding <c>_rebalanceListenerLock</c> reads or advances the
    /// progress fields, so a retry resumes where cancellation interrupted it.
    /// </summary>
    private sealed class PendingRebalanceCallback
    {
        public IReadOnlyList<TopicPartition>? Lost
        {
            get; init;
        }

        public ConsumerHeartbeatResult Deferred
        {
            get; init;
        }

        // The published assignment when this notification arose, for a consumer-aware
        // listener's scope. Assignment sets are replaced, never mutated, so the reference is a
        // stable snapshot.
        public required HashSet<TopicPartition> Assignment
        {
            get; init;
        }

        // _revocationSequence when this notification was queued, after its own revocations were
        // recorded, so only later revocations or losses make its seeks stale. Set under
        // _pendingPublishLock, which also orders it against PruneRevocationSequences.
        public long RevocationSequence;

        // The owner subscription generation the announced assignment answers, captured when it was
        // published (or when queued, if the publisher did not capture it); -1 until set;
        // OutdatedSubscriptionGeneration when it answered a subscription already changed. Its
        // assigned callback stages only while this is still the current generation.
        public int SubscriptionGeneration = -1;

        public bool RevokedDelivered;

        public IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? PreviousOwnedTopicPartitions
        {
            get; init;
        }
        public int ReconciliationCompleted;

        // Set by the heartbeat that published this reconciliation and left it for the owner's read:
        // the read that delivers it wakes the heartbeat loop to acknowledge the new ownership.
        public bool DeliveredByRead;

        // When that heartbeat saw the rebalance start, so the read that delivers it records the
        // rebalance as complete; -1 when not recorded.
        public long RebalanceStarted = -1;

        // Set when the internal revocation commit starts, so it runs once whichever drain
        // delivers this entry; cleared again if cancellation interrupts it, so it is retried.
        public bool RevocationCommitStarted;

        // 0: reserved, its publisher delivers it; 1: unowned, counted in
        // _pendingRebalanceCallbackCount; 2: dequeued. Transitions are interlocked, so an entry is
        // counted at most once and uncounted only if counted. The count always goes up before an
        // entry becomes unowned and down only after it has left the queue, so the stable poll
        // path never reads zero while an unowned entry is queued.
        public int PollVisibility;

        public int ListenersCompleted;
    }

    /// <summary>
    /// Checked before every listener call and every queued entry. Once the delivery's token is
    /// cancelled, or disposal has finished with callbacks, no further callback starts: the
    /// undelivered entries stay queued. A callback already running is not interrupted.
    /// </summary>
    private void ThrowIfCallbackDeliveryStopped(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _callbackDeliveryClosed) != 0)
        {
            throw new OperationCanceledException("The consumer coordinator has been disposed.");
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private void EnqueuePendingRebalanceCallback(PendingRebalanceCallback callback, bool reserved = false)
    {
        // Count first: the stable poll path reads only the count, so it must never see zero
        // while an unowned entry is queued. Both happen under the publish lock, so a reader that
        // sees the count but not yet the entry waits for it (HasQueuedRebalanceCallbacks).
        lock (_pendingPublishLock)
        {
            callback.RevocationSequence = Volatile.Read(ref _revocationSequence);
            // Kept when the publisher captured it with the assignment it published.
            if (callback.SubscriptionGeneration == -1)
            {
                callback.SubscriptionGeneration = CurrentPublicationSubscriptionGeneration();
            }

            if (!reserved)
            {
                Interlocked.Increment(ref _pendingRebalanceCallbackCount);
                callback.PollVisibility = 1;
            }

            _pendingRebalanceCallbacks.Enqueue(callback);
        }
    }

    /// <summary>
    /// Whether any rebalance callback is queued. A counted entry whose publisher has not finished
    /// enqueueing it is waited for, so a count the stable poll path saw is never mistaken for an
    /// empty queue.
    /// </summary>
    private bool HasQueuedRebalanceCallbacks()
    {
        if (!_pendingRebalanceCallbacks.IsEmpty)
        {
            return true;
        }

        if (Volatile.Read(ref _pendingRebalanceCallbackCount) == 0)
        {
            return false;
        }

        lock (_pendingPublishLock)
        {
            return !_pendingRebalanceCallbacks.IsEmpty;
        }
    }

    /// <summary>
    /// Called when a publisher's delivery ends. Reserved entries it did not deliver (cancellation
    /// interrupted it) become visible to the stable poll path, which delivers them next.
    /// Enumerates the queue only when it is not empty, which is rare.
    /// </summary>
    private void ReleaseReservedRebalanceCallbacks()
    {
        if (_pendingRebalanceCallbacks.IsEmpty)
        {
            return;
        }

        foreach (PendingRebalanceCallback pending in _pendingRebalanceCallbacks)
        {
            if (Volatile.Read(ref pending.PollVisibility) != 0)
            {
                continue;
            }

            // Count first, then make the entry unowned. If a drainer dequeued it (or another
            // release counted it) in between, take the count back.
            Interlocked.Increment(ref _pendingRebalanceCallbackCount);
            if (Interlocked.CompareExchange(ref pending.PollVisibility, 1, 0) != 0)
            {
                Interlocked.Decrement(ref _pendingRebalanceCallbackCount);
            }
        }
    }

    /// <summary>
    /// Commits offsets for the group.
    /// </summary>
    /// <remarks>
    /// The membership is captured when this is called, so the caller must take its offsets
    /// under the current membership. Internal callers that snapshot offsets read
    /// <see cref="MembershipVersion"/> before the snapshot and pass it to the versioned overload.
    /// </remarks>
    public ValueTask CommitOffsetsAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken)
    {
        return CommitOffsetsAsync(offsets, retryUntilApiTimeout: false, MembershipVersion, cancellationToken);
    }

    /// <summary>
    /// The current membership version. A caller that snapshots offsets reads it first and passes
    /// it to <see cref="CommitOffsetsAsync(IEnumerable{TopicPartitionOffset}, bool, int, CancellationToken, int?)"/>,
    /// so offsets taken under a membership that has since been replaced are never sent.
    /// </summary>
    internal int MembershipVersion
    {
        get
        {
            // A join publication is a short synchronous section under the state lock, so waiting
            // it out is brief. Nothing on the poll path reads this; a commit reads it once.
            int version = Volatile.Read(ref _membershipVersion);
            if ((version & 1) == 0)
            {
                return version;
            }

            // A commit started by a hook the publication itself runs, on this thread or on one
            // that hook waits for, cannot wait for the publication to end. It gets the version
            // from before the publication instead, so it is rejected as a commit from the
            // previous membership: never a deadlock, never offsets sent under the wrong one.
            if (ReferenceEquals(s_threadPublishingCoordinator, this))
            {
                return version - 1;
            }

            long waitStarted = Stopwatch.GetTimestamp();
            var spinner = new SpinWait();
            while (((version = Volatile.Read(ref _membershipVersion)) & 1) != 0)
            {
                if (Stopwatch.GetTimestamp() - waitStarted > s_membershipPublicationWaitTicks)
                {
                    return version - 1;
                }

                spinner.SpinOnce();
            }

            return version;
        }
    }

    /// <param name="retryUntilApiTimeout">
    /// True for an application-facing commit that runs under the consumer's aggregate API
    /// timeout: retriable failures, including a coordinator that refuses connections while
    /// cluster metadata still names it, are retried for that budget and the final error is always
    /// a typed <see cref="KafkaException"/>. Background, rebalance and close-path commits keep the
    /// short count-bounded retry: they swallow the failure, and must not hold the commit lock or
    /// delay a shutdown for the length of an outage.
    /// </param>
    /// <param name="membershipVersion">
    /// The membership version read before the offsets were taken. The commit is rejected if the
    /// membership changes after that, up to the send.
    /// </param>
    /// <param name="ownershipMemberEpoch">
    /// The member epoch read before the caller decided which partitions it owns, or null to send
    /// the current epoch. KIP-848 bumps the member epoch when its assignment changes, so the
    /// broker rejects the commit with StaleMemberEpoch if a partition was revoked (and possibly
    /// taken over) after that decision, instead of letting it rewind the new owner's progress.
    /// Such a rejection is not retried here: the caller decides ownership again.
    /// </param>
    internal async ValueTask CommitOffsetsAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        bool retryUntilApiTimeout,
        int membershipVersion,
        CancellationToken cancellationToken,
        int? ownershipMemberEpoch = null)
    {
        if (string.IsNullOrEmpty(_options.GroupId))
        {
            return;
        }

        // The version was read before the fence flag: FenceMembership sets the flag before it
        // advances the version, so a commit that passes the check below under a membership that
        // is being fenced still sees the version change before it sends.
        ThrowIfMaxPollIntervalExpired();
        ThrowIfMembershipChangedSince(membershipVersion);

        LogCommitOffsetsStarted(_options.GroupId!);
        // Lock is intentionally held across retries to protect the shared _commitTopicGroups dictionary,
        // which is reused across calls to avoid allocations. With up to 3 retries x ~600ms each,
        // the lock can be held for up to ~1.8 seconds — longer when a StaleMemberEpoch retry waits
        // up to one heartbeat interval for the refreshed epoch. Concurrent callers block for the
        // full retry duration. A retryUntilApiTimeout commit can hold it for the API timeout, but
        // only while the coordinator is unreachable, when every other commit would fail too; each
        // waiter is bounded by its own token, and the holder finishes within one backoff step of
        // the coordinator coming back.
        string[]? retainedTopics = null;
        await _commitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RetryHelper.WithRetryAsync(async () =>
            {
                // Expiration can happen while this call waits for the commit lock.
                ThrowIfMaxPollIntervalExpired();

                if (_coordinatorId < 0)
                {
                    await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                }

                int coordinatorId = _coordinatorId;
                if (coordinatorId < 0)
                {
                    throw new Errors.GroupException(
                        ErrorCode.CoordinatorNotAvailable,
                        "Coordinator was invalidated during offset commit discovery")
                    {
                        GroupId = _options.GroupId
                    };
                }

                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                    coordinatorId,
                    _getCoordinationConnectionIndex(),
                    cancellationToken)
                    .ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;

                short offsetCommitVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.OffsetCommit,
                    OffsetCommitRequest.LowestSupportedVersion,
                    OffsetCommitRequest.HighestSupportedVersion);

                // Group offsets by topic using pooled dictionary to avoid allocations
                // Clear existing Lists before clearing the dictionary to reuse List instances
                foreach (List<OffsetCommitRequestPartition> list in _commitTopicGroups.Values)
                {
                    list.Clear();
                }

                foreach (TopicPartitionOffset offset in offsets)
                {
                    if (!_commitTopicGroups.TryGetValue(offset.Topic, out List<OffsetCommitRequestPartition>? partitions))
                    {
                        partitions = [];
                        _commitTopicGroups[offset.Topic] = partitions;
                    }

                    partitions.Add(new OffsetCommitRequestPartition
                    {
                        PartitionIndex = offset.Partition,
                        CommittedOffset = offset.Offset,
                        CommittedLeaderEpoch = offset.LeaderEpoch,
                        CommittedMetadata = offset.Metadata
                    });
                }

                RemoveEmptyTopicGroups(_commitTopicGroups);

                OffsetTopicIdRequestMap? topicIdMap = offsetCommitVersion >= OffsetCommitRequest.TopicIdVersion
                    ? _metadataManager.CreateConsumerOffsetTopicIdMap(_commitTopicGroups.Keys, ref retainedTopics)
                    : null;
                var topicOffsets = new List<OffsetCommitRequestTopic>(_commitTopicGroups.Count);
                foreach (KeyValuePair<string, List<OffsetCommitRequestPartition>> kvp in _commitTopicGroups)
                {
                    topicOffsets.Add(new OffsetCommitRequestTopic
                    {
                        Name = kvp.Key,
                        TopicId = topicIdMap?.AddTopic(kvp.Key, "OffsetCommit", _commitTopicGroups.Keys) ?? Guid.Empty,
                        Partitions = kvp.Value
                    });
                }

                ReadCommitIdentity(membershipVersion, out string? commitMemberId, out int commitMemberEpoch);
                if (ownershipMemberEpoch is { } ownershipEpoch)
                {
                    commitMemberEpoch = ownershipEpoch;
                }

                var request = new OffsetCommitRequest
                {
                    GroupId = _options.GroupId!,
                    GenerationIdOrMemberEpoch = commitMemberEpoch,
                    MemberId = commitMemberId,
                    GroupInstanceId = _options.GroupInstanceId,
                    Topics = topicOffsets
                };

                ThrowIfMaxPollIntervalExpired();
                ThrowIfMembershipChangedSince(membershipVersion);
                OffsetCommitResponse response = await connection.SendWithClientTelemetryAsync<OffsetCommitRequest, OffsetCommitResponse>(
                    request, offsetCommitVersion, TelemetryMetricCollector, cancellationToken).ConfigureAwait(false);

                ClusterMetadataSnapshot? responseSnapshot = topicIdMap?.CaptureResponseSnapshot();

                // Check for errors
                foreach (OffsetCommitResponseTopic topic in response.Topics)
                {
                    string topicName = topicIdMap is null
                        ? topic.Name
                        : topicIdMap.MatchResponseTopic(
                            topic.TopicId,
                            responseSnapshot!,
                            "OffsetCommit",
                            responseMismatchIsRetriable: false);
                    foreach (OffsetCommitResponsePartition partition in topic.Partitions)
                    {
                        if (partition.ErrorCode != ErrorCode.None)
                        {
                            bool staleMemberEpoch = partition.ErrorCode == ErrorCode.StaleMemberEpoch;
                            if (staleMemberEpoch && ownershipMemberEpoch is not null)
                            {
                                // The assignment changed after the caller decided ownership: retrying
                                // with the same epoch is rejected again, and a newer epoch could send
                                // offsets of a partition this member no longer owns.
                                throw new Errors.GroupException(
                                    ErrorCode.StaleMemberEpoch,
                                    $"OffsetCommit failed for {topicName}-{partition.PartitionIndex}: the member's assignment changed after its owned offsets were taken",
                                    isRetriable: false)
                                {
                                    GroupId = _options.GroupId
                                };
                            }

                            if (staleMemberEpoch)
                            {
                                // KIP-848: the coordinator bumped the member epoch (e.g. a
                                // reassignment) after this request was built. While the member
                                // is active, wait for the background heartbeat to deliver the
                                // refreshed epoch, then retry the commit with it, matching the
                                // Java client's commit semantics. Once the heartbeat loop has
                                // stopped (session lost, fenced, rejoining) no refresh will
                                // come: fail now instead of retrying until the API timeout.
                                if (_state == CoordinatorState.Stable)
                                {
                                    await WaitForMemberEpochRefreshAsync(
                                        request.GenerationIdOrMemberEpoch,
                                        cancellationToken).ConfigureAwait(false);
                                }

                                // A fence that stopped the wait is the more precise verdict.
                                ThrowIfMaxPollIntervalExpired();
                                staleMemberEpoch = _state == CoordinatorState.Stable;
                            }

                            throw new Errors.GroupException(partition.ErrorCode,
                                $"OffsetCommit failed for {topicName}-{partition.PartitionIndex}: {partition.ErrorCode}" +
                                (partition.ErrorCode == ErrorCode.StaleMemberEpoch && !staleMemberEpoch
                                    ? "; the consumer is not an active group member, poll to rejoin the group before committing"
                                    : string.Empty),
                                isRetriable: staleMemberEpoch || partition.ErrorCode.IsRetriable())
                            {
                                GroupId = _options.GroupId,
                                OffsetRequestTopics = retainedTopics
                            };
                        }
                    }
                }
            }, _metadataManager, cancellationToken, _options.RetryBackoffMs, _options.RetryBackoffMaxMs,
                onRetry: FindCoordinatorAsync,
                shouldRefreshMetadata: ShouldRefreshMetadataForGroupRetry,
                deadline: retryUntilApiTimeout
                    ? new RetryDeadline(
                        $"OffsetCommit for group '{_options.GroupId}'",
                        TimeSpan.FromMilliseconds(_options.DefaultApiTimeoutMs),
                        _isDisposed,
                        RetryCoordinatorErrors: true)
                    : null).ConfigureAwait(false);
        }
        finally
        {
            if (retainedTopics is not null)
            {
                _metadataManager.Metadata.ReleaseOffsetTopics(retainedTopics);
            }

            _commitLock.Release();
        }
    }

    /// <summary>
    /// After a commit pinned to <paramref name="staleEpoch"/> was rejected: waits, while the member
    /// is active, for the heartbeat to deliver the epoch of its changed assignment.
    /// </summary>
    internal ValueTask WaitForCommitMemberEpochRefreshAsync(int staleEpoch, CancellationToken cancellationToken)
    {
        return _state == CoordinatorState.Stable
            ? WaitForMemberEpochRefreshAsync(staleEpoch, cancellationToken)
            : default;
    }

    /// <summary>
    /// Waits for the background heartbeat loop to advance the member epoch past the value a
    /// failed OffsetCommit was sent with. Bounded by one heartbeat interval plus slack: if the
    /// epoch has not refreshed by then, the retry proceeds anyway and surfaces the coordinator's
    /// verdict. Stops early when the member leaves the active state (the heartbeat loop stopped).
    /// </summary>
    private async ValueTask WaitForMemberEpochRefreshAsync(int staleEpoch, CancellationToken cancellationToken)
    {
        var maxWait = TimeSpan.FromMilliseconds(_heartbeatIntervalMs + 1_000);
        long startedAt = Stopwatch.GetTimestamp();
        while (_generationId == staleEpoch
               && _state == CoordinatorState.Stable
               && Stopwatch.GetElapsedTime(startedAt) < maxWait)
        {
            ThrowIfMaxPollIntervalExpired();
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches committed offsets for the group.
    /// </summary>
    public ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> FetchOffsetsAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        return FetchOffsetsAsync(partitions, rejoinOnMembershipLoss: true, unstablePartitions: null, retryOnFailure: true, cancellationToken);
    }

    /// <summary>
    /// Fetches committed offsets for the group. With <paramref name="rejoinOnMembershipLoss"/>
    /// false, a fetch that finds the member has left the group throws
    /// <see cref="GroupRejoinRequiredException"/> instead of rejoining: the caller holds a lock
    /// a rebalance callback may need, so it rejoins itself once that lock is released.
    /// With <paramref name="unstablePartitions"/> set, a partition whose offset a pending
    /// transaction committed (KIP-447 <c>UNSTABLE_OFFSET_COMMIT</c>) is added to it and left out of
    /// the result instead of being waited out, so the caller can retry it later.
    /// With <paramref name="retryOnFailure"/> false, discovery and offset fetch each make one
    /// attempt. The poll caller defers retriable failures until its next position retry, without
    /// holding the assignment lock across recovery or backoff.
    /// </summary>
    internal async ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> FetchOffsetsAsync(
        IEnumerable<TopicPartition> partitions,
        bool rejoinOnMembershipLoss,
        HashSet<TopicPartition>? unstablePartitions,
        bool retryOnFailure,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.GroupId))
        {
            return new Dictionary<TopicPartition, TopicPartitionOffset>();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.ScheduleOffsetTimeoutForTest is { } scheduleTimeout)
        {
            scheduleTimeout(timeout, _options.RequestTimeoutMs);
        }
        else
        {
            timeout.CancelAfter(_options.RequestTimeoutMs);
        }

        CancellationToken operationToken = timeout.Token;
        // The deadline can fire inside a later request pass rather than the unstable-offset wait,
        // so the timeout falls back to the unstable error the fetch was still waiting out.
        GroupException? unstableCause = null;

        try
        {
            // Lock is intentionally held across retries to protect the shared _fetchTopicGroups dictionary,
            // which is reused across calls to avoid allocations. The operation token bounds lock acquisition,
            // membership recovery, retry delay, and every network request to one aggregate deadline.
            await _fetchLock.WaitAsync(operationToken).ConfigureAwait(false);
            bool fetchLockHeld = true;
            string[]? retainedTopics = null;
            try
            {
                for (int unstableAttempts = 1; ; unstableAttempts++)
                {
                    try
                    {
                        return await RetryHelper.WithRetryAsync(async () =>
                        {
                            // A retried pass reports the partitions its own response found unstable.
                            unstablePartitions?.Clear();
                            if (_coordinatorId < 0)
                            {
                                await FindCoordinatorCoreAsync(retryOnFailure, operationToken).ConfigureAwait(false);
                            }

                            int coordinatorId = _coordinatorId;
                            if (coordinatorId < 0)
                            {
                                throw new Errors.GroupException(
                                    ErrorCode.CoordinatorNotAvailable,
                                    "Coordinator was invalidated during offset fetch discovery")
                                {
                                    GroupId = _options.GroupId
                                };
                            }

                            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                                coordinatorId,
                                _getCoordinationConnectionIndex(),
                                operationToken)
                                .ConfigureAwait(false);
                            IKafkaConnection connection = connectionLease.Connection;

                            short offsetFetchVersion = _metadataManager.GetNegotiatedApiVersion(
                                connection,
                                ApiKey.OffsetFetch,
                                OffsetFetchRequest.LowestSupportedVersion,
                                OffsetFetchRequest.HighestSupportedVersion);

                            // Group partitions by topic using pooled dictionary to avoid allocations
                            // Clear existing Lists before clearing the dictionary to reuse List instances
                            foreach (List<int> list in _fetchTopicGroups.Values)
                            {
                                list.Clear();
                            }

                            foreach (TopicPartition partition in partitions)
                            {
                                if (!_fetchTopicGroups.TryGetValue(partition.Topic, out List<int>? indexes))
                                {
                                    indexes = [];
                                    _fetchTopicGroups[partition.Topic] = indexes;
                                }

                                indexes.Add(partition.Partition);
                            }

                            RemoveEmptyTopicGroups(_fetchTopicGroups);

                            OffsetTopicIdRequestMap? topicIdMap = offsetFetchVersion >= OffsetFetchRequest.TopicIdVersion
                                ? _metadataManager.CreateConsumerOffsetTopicIdMap(_fetchTopicGroups.Keys, ref retainedTopics)
                                : null;
                            var topicPartitions = new List<OffsetFetchRequestTopic>(_fetchTopicGroups.Count);
                            foreach (KeyValuePair<string, List<int>> kvp in _fetchTopicGroups)
                            {
                                topicPartitions.Add(new OffsetFetchRequestTopic
                                {
                                    Name = kvp.Key,
                                    TopicId = topicIdMap?.AddTopic(kvp.Key, "OffsetFetch", _fetchTopicGroups.Keys) ?? Guid.Empty,
                                    PartitionIndexes = kvp.Value
                                });
                            }

                            // A fence or rejoin changes the member id, epoch and join state version
                            // together under the state lock; snapshot them the same way, so a fence this
                            // request reports is applied to the membership it was sent under.
                            string? memberId;
                            int memberEpoch;
                            int joinStateVersion;
                            await _lock.WaitAsync(operationToken).ConfigureAwait(false);
                            try
                            {
                                // A member that is leaving (the owner unsubscribed or switched to manual
                                // assignment) fetches as a non-member: the broker may already have
                                // removed it, and its manual partitions need no membership.
                                bool leaving = Volatile.Read(ref _leaveRequested) != 0;
                                memberId = leaving ? null : _memberId;
                                memberEpoch = leaving ? -1 : _generationId;
                                joinStateVersion = _joinStateVersion;
                            }
                            finally
                            {
                                _lock.Release();
                            }

                            var request = new OffsetFetchRequest
                            {
                                GroupId = _options.GroupId!,
                                Topics = topicPartitions,
                                // KIP-447: offsets that a pending transaction committed are answered
                                // with UNSTABLE_OFFSET_COMMIT instead of the last stable offset (v7+).
                                RequireStable = true,
                                Groups =
                                [
                                    new OffsetFetchRequestGroup
                                {
                                    GroupId = _options.GroupId!,
                                    MemberId = memberId,
                                    MemberEpoch = memberEpoch,
                                    Topics = topicPartitions
                                }
                                ]
                            };

                            OffsetFetchResponse response = await connection.SendWithClientTelemetryAsync<OffsetFetchRequest, OffsetFetchResponse>(
                                request,
                                offsetFetchVersion, TelemetryMetricCollector,
                                operationToken).ConfigureAwait(false);

                            ClusterMetadataSnapshot? responseSnapshot = topicIdMap?.CaptureResponseSnapshot();

                            // Check top-level error (v6-v7)
                            if (response.ErrorCode != ErrorCode.None)
                            {
                                throw new GroupException(response.ErrorCode,
                                    $"OffsetFetch failed: {response.ErrorCode}")
                                {
                                    GroupId = _options.GroupId
                                };
                            }

                            var result = new Dictionary<TopicPartition, TopicPartitionOffset>();

                            // v6-v7: Topics field
                            if (response.Topics is not null)
                            {
                                foreach (OffsetFetchResponseTopic topic in response.Topics)
                                {
                                    foreach (OffsetFetchResponsePartition partition in topic.Partitions)
                                    {
                                        if (partition.ErrorCode != ErrorCode.None)
                                        {
                                            if (TryDeferUnstablePartition(unstablePartitions, topic.Name, partition))
                                            {
                                                continue;
                                            }

                                            throw CreatePartitionFetchException(topic.Name, partition, null);
                                        }

                                        if (partition.CommittedOffset >= 0)
                                        {
                                            result[new TopicPartition(topic.Name, partition.PartitionIndex)] =
                                                new TopicPartitionOffset(
                                                    topic.Name,
                                                    partition.PartitionIndex,
                                                    partition.CommittedOffset,
                                                    partition.CommittedLeaderEpoch)
                                                {
                                                    Metadata = partition.Metadata
                                                };
                                        }
                                    }
                                }
                            }

                            // v8+: Groups field
                            if (response.Groups is not null)
                            {
                                foreach (OffsetFetchResponseGroup group in response.Groups)
                                {
                                    if (group.ErrorCode != ErrorCode.None)
                                    {
                                        bool isRetriable = await HandleOffsetFetchMembershipErrorAsync(
                                                group.ErrorCode,
                                                joinStateVersion).ConfigureAwait(false)
                                            || group.ErrorCode.IsRetriable();
                                        throw new GroupException(
                                            group.ErrorCode,
                                            $"OffsetFetch failed for group: {group.ErrorCode}",
                                            isRetriable)
                                        {
                                            GroupId = _options.GroupId,
                                            OffsetRequestTopics = retainedTopics
                                        };
                                    }

                                    foreach (OffsetFetchResponseTopic topic in group.Topics)
                                    {
                                        string topicName = topicIdMap is null
                                            ? topic.Name
                                            : topicIdMap.MatchResponseTopic(
                                                topic.TopicId,
                                                responseSnapshot!,
                                                "OffsetFetch",
                                                responseMismatchIsRetriable: true);
                                        foreach (OffsetFetchResponsePartition partition in topic.Partitions)
                                        {
                                            if (partition.ErrorCode != ErrorCode.None)
                                            {
                                                if (TryDeferUnstablePartition(unstablePartitions, topicName, partition))
                                                {
                                                    continue;
                                                }

                                                throw CreatePartitionFetchException(topicName, partition, retainedTopics);
                                            }

                                            if (partition.CommittedOffset >= 0)
                                            {
                                                result[new TopicPartition(topicName, partition.PartitionIndex)] =
                                                    new TopicPartitionOffset(
                                                        topicName,
                                                        partition.PartitionIndex,
                                                        partition.CommittedOffset,
                                                        partition.CommittedLeaderEpoch)
                                                    {
                                                        Metadata = partition.Metadata
                                                    };
                                            }
                                        }
                                    }
                                }
                            }

                            return result;
                        },
                        _metadataManager,
                        operationToken,
                        _options.RetryBackoffMs,
                        _options.RetryBackoffMaxMs,
                        onRetry: async retryToken =>
                        {
                            // Recovery can rejoin and deliver rebalance callbacks, and a listener may
                            // fetch committed offsets itself (GetCommittedOffsetAsync). The fetch lock
                            // only guards building a request, so it is not held across recovery. A
                            // recovery that failed is retried without the lock re-acquired, so release
                            // it only while this call holds it; the next request never runs without it.
                            if (fetchLockHeld)
                            {
                                fetchLockHeld = false;
                                _fetchLock.Release();
                            }

                            await RecoverOffsetFetchAsync(rejoinOnMembershipLoss, retryToken).ConfigureAwait(false);
                            await _fetchLock.WaitAsync(retryToken).ConfigureAwait(false);
                            fetchLockHeld = true;
                        },
                        maxRetries: retryOnFailure ? RetryHelper.MaxRetries : 0,
                        shouldRefreshMetadata: ShouldRefreshMetadataForGroupRetry,
                        // Public lookups keep their aggregate deadline for transport retries.
                        // Poll initialization leaves retries to its deferred-position backoff.
                        deadline: retryOnFailure ? new RetryDeadline(
                            "OffsetFetch",
                            Timeout.InfiniteTimeSpan,
                            _isDisposed,
                            RetryCoordinatorErrors: true) : null).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!retryOnFailure && IsRetriableLookupFailure(ex))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // Queue metadata recovery without waiting under the assignment lock. Share
                        // the assignment refresher's coalescing, backoff and disposal drain; a slow
                        // refresh must not block delivery from already positioned partitions.
                        if (ex is not KafkaException failure || ShouldRefreshMetadataForGroupRetry(failure))
                        {
                            _unresolvedRefresher.Request();
                        }

                        // No recovery callback runs in single-attempt mode. Preserve its rejoin
                        // signal, so membership recovery still happens outside the assignment lock.
                        if (_state == CoordinatorState.Unjoined
                            && _subscriptionState.Topics is not null
                            && Volatile.Read(ref _leaveRequested) == 0)
                        {
                            throw new GroupRejoinRequiredException(_options.GroupId);
                        }

                        // Rediscover on the next poll, without a network wait in this failure pass.
                        if (ex is KafkaException
                            {
                                ErrorCode: ErrorCode.NotCoordinator or ErrorCode.CoordinatorNotAvailable or ErrorCode.NetworkException
                            }
                            || TransportFailureClassifier.IsSocketLevelFailure(ex)
                            || TransportFailureClassifier.IsClientRoutingFailure(ex))
                        {
                            _coordinatorId = -1;
                        }

                        throw;
                    }
                    catch (GroupException ex) when (retryOnFailure && ex.ErrorCode == ErrorCode.UnstableOffsetCommit)
                    {
                        // A transaction that committed offsets has not written its markers yet
                        // (KIP-447). It can outlive the request retry count, so the fetch waits
                        // for stable offsets until the operation deadline, as Java's consumer does.
                        unstableCause = ex;
                        int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                            _options.RetryBackoffMs,
                            _options.RetryBackoffMaxMs,
                            unstableAttempts);
                        await Task.Delay(delayMs, operationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (retainedTopics is not null)
                {
                    _metadataManager.Metadata.ReleaseOffsetTopics(retainedTopics);
                }

                if (fetchLockHeld)
                {
                    _fetchLock.Release();
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested
            && timeout.IsCancellationRequested)
        {
            // A retried fetch reports the failure it was still hitting as the cancellation's cause.
            throw new KafkaTimeoutException(
                $"OffsetFetch for group '{_options.GroupId}' did not complete within request timeout " +
                $"({_options.RequestTimeoutMs}ms)",
                ex.InnerException ?? (Exception?)unstableCause ?? ex);
        }
    }

    private static bool TryDeferUnstablePartition(
        HashSet<TopicPartition>? unstablePartitions,
        string topic,
        OffsetFetchResponsePartition partition)
    {
        if (unstablePartitions is null || partition.ErrorCode != ErrorCode.UnstableOffsetCommit)
        {
            return false;
        }

        unstablePartitions.Add(new TopicPartition(topic, partition.PartitionIndex));
        return true;
    }

    // UNSTABLE_OFFSET_COMMIT is waited out by FetchOffsetsAsync until its deadline, so the
    // request retry (bounded, and rediscovering the coordinator) must not consume it.
    private GroupException CreatePartitionFetchException(string topic, OffsetFetchResponsePartition partition, string[]? requestedTopics)
    {
        return new(partition.ErrorCode,
            $"OffsetFetch failed for {topic}-{partition.PartitionIndex}: {partition.ErrorCode}",
            isRetriable: partition.ErrorCode != ErrorCode.UnstableOffsetCommit && partition.ErrorCode.IsRetriable())
        {
            GroupId = _options.GroupId,
            OffsetRequestTopics = requestedTopics
        };
    }

    private async ValueTask RecoverOffsetFetchAsync(bool rejoinOnMembershipLoss, CancellationToken cancellationToken)
    {
        SubscriptionState subscription = _subscriptionState;
        if (_state == CoordinatorState.Unjoined
            && subscription.Topics is { } subscribedTopics
            && Volatile.Read(ref _leaveRequested) == 0)
        {
            // A rejoin delivers rebalance callbacks; the caller cannot run them where it is.
            if (!rejoinOnMembershipLoss)
            {
                throw new GroupRejoinRequiredException(_options.GroupId);
            }

            // Under the generation that subscription was read at: if the owner has changed it
            // since, this rejoin answers the old one and its assignments do not stage.
            await EnsureActiveGroupAsync(
                subscribedTopics,
                subscription.Regex,
                subscription.Generation,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
    }

    // Membership errors are recovered by the group protocol (epoch refresh or rejoin),
    // so a cluster metadata refresh buys nothing for their retries.
    private static bool ShouldRefreshMetadataForGroupRetry(KafkaException exception)
    {
        return exception.ErrorCode is not ErrorCode.StaleMemberEpoch and not ErrorCode.UnknownMemberId;
    }

    private async ValueTask<bool> HandleOffsetFetchMembershipErrorAsync(
        ErrorCode errorCode,
        int joinStateVersion)
    {
        switch (errorCode)
        {
            case ErrorCode.StaleMemberEpoch:
                RequestRejoin();
                return true;

            case ErrorCode.UnknownMemberId:
                // Under the state lock, like the join and heartbeat fences, so it cannot clear an
                // assignment a concurrent rejoin is publishing. The retry's recovery rejoins and
                // reports the lost partitions before the new assignment. The coordinator has
                // already answered, so cancellation does not discard the fence: the lock is taken
                // without the operation token, and only the callback delivery stays cancellable.
                await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    FenceMembershipIfCurrent(joinStateVersion, forgetMember: true);
                }
                finally
                {
                    _lock.Release();
                }

                return true;

            default:
                return false;
        }
    }

    private readonly record struct ConsumerHeartbeatResult(
        bool AssignmentChanged,
        IReadOnlyList<TopicPartition>? Revoked,
        IReadOnlyList<TopicPartition>? Assigned,
        TaskCompletionSource<bool>? RevocationCommitCompletion = null,
        TaskCompletionSource<bool>? AssignmentCallbacksCompletion = null);

    /// <summary>
    /// Resets member identity and assignment to the pre-join state.
    /// Used during leave, fencing, and disposal.
    /// </summary>
    private void ResetMemberState()
    {
        using MembershipChangeScope change = BeginMembershipChange();
        _memberId = null;
        _generationId = -1;
        _state = CoordinatorState.Unjoined;
        Volatile.Write(ref _membershipFenced, 0);

        // The heartbeat loop has stopped, so nothing queues a report for the ended membership.
        ClearHeartbeatErrorToReport();
        if (Volatile.Read(ref _maxPollExpiredAtPollVersion) >= 0)
        {
            // The expired membership has ended, and the version change above rejects its commits
            // still in flight. A later membership starts with a full poll interval, so a
            // background join cannot expire again before the application's next poll.
            RefreshPollDeadline();
            Volatile.Write(ref _maxPollExpiredAtPollVersion, -1);
        }

        ClearAssignment();
    }

    /// <summary>
    /// The coordinator fenced this member: it no longer owns its partitions. Clears the
    /// assignment, queues it for OnPartitionsLost, and fences commits until the member rejoins.
    /// A member fenced by epoch keeps its member id and rejoins with epoch 0, static or not
    /// (epoch -2 is a temporary static leave); an unknown member rejoins from scratch. Matches
    /// the Java client, which treats both errors as partitions lost.
    /// </summary>
    private void FenceMembership(bool forgetMember)
    {
        // The version is odd from before the identity changes until the fence is complete, so a
        // commit can never pair the reset identity with the previous membership's version.
        using MembershipChangeScope change = BeginMembershipChange();
        Volatile.Write(ref _membershipFenced, 1);
        if (forgetMember)
        {
            _memberId = null;
            _generationId = -1;
        }
        else
        {
            _generationId = 0;
        }

        _state = CoordinatorState.Unjoined;
        IReadOnlyList<TopicPartition>? lost = ClearAssignment();
        if (lost is not null)
        {
            EnqueuePendingRebalanceCallback(new PendingRebalanceCallback
            {
                Lost = lost,
                Assignment = _assignedPartitions
            });
        }
    }

    private IReadOnlyList<TopicPartition>? ClearAssignment()
    {
        _deferredHeartbeatAssignment = null;
        _deferredHeartbeatAssignmentStarted = -1;
        Volatile.Write(ref _heartbeatReconciliation, null);
        List<TopicPartition>? revoked = _assignedPartitions.Count != 0 ? _assignedPartitions.ToList() : null;

        (long revocationSequence, long revocationGeneration) = NotifyRevoking(revoked);

        lock (_assignmentStateLock)
        {
            _assignedPartitions = [];
            _newlyExpandedPartitions = [];
            _unresolvedAssignment = null;
            _unresolvedResolvedNames = null;
            if (revoked is not null)
            {
                Interlocked.Increment(ref _assignmentVersion);
                EnqueueRevokedPartitions(revoked, revocationGeneration, revocationSequence);
            }
        }

        // A refresh still running for the dropped assignment must not start a follow-up.
        _unresolvedRefresher.Reset();

        if (revoked is not null)
        {
            _onPartitionsRevoked?.Invoke(revoked);
        }

        return revoked;
    }

    /// <summary>
    /// Fires rebalance listener callbacks for a ConsumerHeartbeatResult if assignment changed.
    /// </summary>
    private async ValueTask FireConsumerProtocolRebalanceListenersAsync(
        ConsumerHeartbeatResult result,
        CancellationToken cancellationToken)
    {
        bool rebalanceListenerLockHeld = false;
        try
        {
            await _rebalanceListenerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            rebalanceListenerLockHeld = true;

            // The result's callbacks were reserved in the pending queue when it was published,
            // behind anything queued earlier, so draining the queue delivers everything in
            // publication order. Cancellation leaves undelivered entries queued.
            await InvokePendingRebalanceCallbacksCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The revocation commit's completion belongs to the entry: whichever drain delivers
            // it runs the commit and completes it, so assignment sync waits for it.
            ReleaseReservedRebalanceCallbacks();
            if (rebalanceListenerLockHeld)
            {
                ReleaseForegroundRebalanceListenerLock();
            }
        }
    }

    /// <summary>
    /// Releases the listener lock a foreground drain held, and wakes the heartbeat loop when a
    /// heartbeat deferred an assignment behind it, so the assignment is published now rather than
    /// a heartbeat interval later (#4846). One field read when nothing waits.
    /// </summary>
    private void ReleaseForegroundRebalanceListenerLock()
    {
        _rebalanceListenerLock.Release();
        if (Volatile.Read(ref _deferredHeartbeatAssignment) is not null)
        {
            Volatile.Read(ref _pendingAssignmentWake).TrySetResult();
        }
    }

    /// <summary>
    /// Reserves the callbacks of an assignment change in the pending queue. Called under the state
    /// lock at the moment the change is published, so a later fence always queues its loss after
    /// it, and the entry carries the assignment it published. Allocated once per assignment
    /// change, never per message.
    /// </summary>
    private void ReserveRebalanceCallbacks(
        ConsumerHeartbeatResult result,
        HashSet<TopicPartition> published,
        HashSet<TopicPartition> previouslyOwned,
        int publishedSubscriptionGeneration)
    {
        if (result.Revoked is { Count: > 0 } || result.Assigned is { Count: > 0 })
        {
            var pending = new PendingRebalanceCallback
            {
                Deferred = result,
                Assignment = published,
                SubscriptionGeneration = publishedSubscriptionGeneration,
                PreviousOwnedTopicPartitions = BuildOwnedTopicPartitions(previouslyOwned) ?? []
            };
            Volatile.Write(ref _heartbeatReconciliation, pending);
            EnqueuePendingRebalanceCallback(pending, reserved: true);
        }
    }

    private ValueTask InvokePartitionsRevokedListenersAsync(
        IReadOnlyList<TopicPartition> revoked,
        PendingRebalanceCallback? progress,
        CancellationToken cancellationToken)
    {
        return InvokeRebalanceListenersAsync(
            "OnPartitionsRevoked",
            revoked,
            static (listener, partitions, token) => listener.OnPartitionsRevokedAsync(partitions, token),
            static (listener, consumer, partitions, token) =>
                listener.OnPartitionsRevokedAsync(consumer, partitions, token),
            [],
            progress,
            assignedCallback: null,
            cancellationToken);
    }

    private ValueTask InvokePartitionsAssignedListenersAsync(
        IReadOnlyList<TopicPartition> assigned,
        PendingRebalanceCallback? progress,
        AssignedCallbackInfo assignedCallback,
        CancellationToken cancellationToken)
    {
        return InvokeRebalanceListenersAsync(
            "OnPartitionsAssigned",
            assigned,
            static (listener, partitions, token) => listener.OnPartitionsAssignedAsync(partitions, token),
            static (listener, consumer, partitions, token) =>
                listener.OnPartitionsAssignedAsync(consumer, partitions, token),
            assigned,
            progress,
            assignedCallback,
            cancellationToken);
    }

    internal Telemetry.ClientTelemetryMetricCollector? TelemetryMetricCollector
    {
        get; init;
    }

    /// <summary>
    /// True when the owner (KafkaConsumer) keeps per-partition state for the assignment and
    /// acknowledges each synchronization through <see cref="AcknowledgeAssignmentSync"/>. A fence's
    /// commit block then lasts until that acknowledgement; otherwise a successful rejoin lifts it.
    /// </summary>
    internal bool SynchronizesAssignment
    {
        get; init;
    }

    /// <summary>
    /// Called when a background flow (the heartbeat loop) queued rebalance callbacks for the
    /// owner's next read to deliver, so a read that is waiting for records wakes and delivers
    /// them. Called once per queued notification, never per message.
    /// </summary>
    internal Action? RebalanceCallbacksQueued
    {
        get; init;
    }

    /// <summary>
    /// The partitions revoked or lost since the owner last synchronized its assignment, without
    /// consuming them. Used at close, when no further synchronization will run.
    /// </summary>
    internal HashSet<TopicPartition>? PeekPartitionsRevokedSinceLastSync()
    {
        if (_revokedPartitionsSinceLastSync.IsEmpty)
        {
            return null;
        }

        lock (_assignmentStateLock)
        {
            return _revokedPartitionsSinceLastSync.IsEmpty
                ? null
                : new HashSet<TopicPartition>(_revokedPartitionsSinceLastSync.Select(static entry => entry.Partition));
        }
    }
    private Telemetry.StandardClientTelemetryMetrics? StandardTelemetryMetrics => TelemetryMetricCollector?.StandardMetrics;

    private void EnsureServerSideRegexSupported(IKafkaConnection connection, string? subscribedTopicRegex)
    {
        if (subscribedTopicRegex is not null &&
            !_metadataManager.SupportsApiVersion(connection, ApiKey.ConsumerGroupHeartbeat, 1))
        {
            throw new BrokerVersionException(
                "Server-side regex subscriptions require ConsumerGroupHeartbeat v1 " +
                "(Kafka 4.1 or later). Use Subscribe(Func<string, bool>) for client-side filtering on older brokers.");
        }
    }

    /// <summary>
    /// Sends a ConsumerGroupHeartbeat request and processes the response.
    /// </summary>
    /// <param name="coordinatorId">
    /// The coordinator the caller discovered. Captured by the caller rather than read from
    /// <see cref="_coordinatorId"/> here: a heartbeat loop that fails concurrently invalidates
    /// that field, and leasing broker -1 would surface as an unknown-broker failure.
    /// </param>
    /// <param name="sentJoinStateVersion">
    /// Steady heartbeat only: receives the join state version the request was built under, so a
    /// fence the response reports is applied to exactly the membership state that sent it.
    /// </param>
    private async ValueTask<ConsumerHeartbeatResult> SendConsumerGroupHeartbeatAsync(
        int coordinatorId,
        bool isInitial,
        bool discardIfMembershipChanged,
        StrongBox<int>? sentJoinStateVersion,
        CancellationToken cancellationToken)
    {
        long maxPollExpirationVersion = discardIfMembershipChanged
            ? Volatile.Read(ref _maxPollExpirationVersion)
            : 0;
        int joinStateVersion;
        string? memberIdSnapshot;
        int memberEpochSnapshot;
        ConsumerGroupHeartbeatResponse response;
        int fullRequestPendingSnapshot;
        int assignmentVersion;
        IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? ownedTopicPartitions;
        string? subscribedTopicRegex;
        int requestSubscriptionGeneration;
        int sentSubscriptionVersion;
        int lastSentSubscriptionVersion;
        using (KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                   coordinatorId, _getCoordinationConnectionIndex(), cancellationToken)
                   .ConfigureAwait(false))
        {
            IKafkaConnection connection = connectionLease.Connection;

            if (discardIfMembershipChanged)
            {
                // A rejoin can replace the membership while this heartbeat discovers or leases a
                // connection. Snapshot the member id, epoch and join state version together under
                // the state lock, where every change to them is made, so the request and any fence
                // it reports describe the same membership.
                await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_state != CoordinatorState.Stable ||
                        Volatile.Read(ref _maxPollExpirationVersion) != maxPollExpirationVersion ||
                        IsCurrentPollGenerationExpired())
                    {
                        return default;
                    }

                    memberIdSnapshot = _memberId;
                    memberEpochSnapshot = _generationId;
                    joinStateVersion = _joinStateVersion;
                }
                finally
                {
                    _lock.Release();
                }

                sentJoinStateVersion!.Value = joinStateVersion;
            }
            else
            {
                // The join path holds the state lock.
                memberIdSnapshot = _memberId;
                memberEpochSnapshot = _generationId;
                joinStateVersion = Volatile.Read(ref _joinStateVersion);
            }

            if (!_metadataManager.HasApiKey(connection, ApiKey.ConsumerGroupHeartbeat))
            {
                throw new BrokerVersionException(
                    "The target Kafka broker does not support the ConsumerGroupHeartbeat API " +
                    "(KIP-848, introduced in Kafka 4.0). Dekaf's consumer requires Kafka 4.0 or later.");
            }

            EnsureServerSideRegexSupported(connection, _subscriptionState.Regex);

            short version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.ConsumerGroupHeartbeat,
                ConsumerGroupHeartbeatRequest.LowestSupportedVersion,
                ConsumerGroupHeartbeatRequest.HighestSupportedVersion);

            // KIP-1082: v1+ uses client-generated UUID v4 instead of empty string for new members.
            // Generate once when _memberId is null; subsequent heartbeats reuse the stored ID.
            // Thread-safety: _memberId is only null on the initial join path (protected by _lock)
            // or after ResetMemberState() which also transitions to Unjoined before any heartbeat loop restart.
            if (memberIdSnapshot is null && version >= 1 && !discardIfMembershipChanged)
            {
                _memberId = memberIdSnapshot = Guid.NewGuid().ToString();
            }

            string memberId = memberIdSnapshot ?? string.Empty;

            // MemberEpoch: 0 for every join and rejoin, static or dynamic (the broker matches a
            // static member by its instance id, and treats -2 as a temporary static leave), or
            // the current epoch for steady-state heartbeats.
            int memberEpoch = isInitial ? 0 : memberEpochSnapshot;
            fullRequestPendingSnapshot = Volatile.Read(ref _heartbeatFullRequestPending);
            bool fullRequest = isInitial || fullRequestPendingSnapshot != 0;

            // On initial join, send empty array (owns nothing). null means "unchanged" in KIP-848
            // which is invalid when there's no previous state.
            assignmentVersion = Volatile.Read(ref _assignmentVersion);
            PendingRebalanceCallback? reconciliation = Volatile.Read(ref _heartbeatReconciliation);
            if (!isInitial && reconciliation is not null &&
                Volatile.Read(ref reconciliation.ReconciliationCompleted) == 0)
            {
                ownedTopicPartitions = reconciliation.PreviousOwnedTopicPartitions;
                // Do not mark the published assignment sent: its ownership is still pending.
                assignmentVersion = -1;
            }
            else
            {
                ownedTopicPartitions = isInitial
                    ? []
                    : GetOwnedTopicPartitionsForHeartbeat(assignmentVersion, forceSend: fullRequest);
            }

            // Snapshot the subscription once, so the topics, regex, stamp and version this request
            // carries all describe the same subscription even if it changes concurrently. The
            // change is marked sent only after a successful response (below): a request that times
            // out or gets an error leaves it pending, and the next heartbeat sends it again instead
            // of null ("unchanged"), which would leave the broker on the old subscription.
            // Always send topics on initial/re-join — KIP-848 requires SubscribedTopicNames to be
            // non-null when joining.
            (int stamp, bool subscriptionChanged, string? currentSubscribedTopicRegex, StringSet? currentSubscribedTopics, int subscriptionVersion, int lastSentVersion) =
                ReadSubscriptionForRequest();
            requestSubscriptionGeneration = stamp;
            sentSubscriptionVersion = subscriptionVersion;
            lastSentSubscriptionVersion = lastSentVersion;
            bool subscriptionShouldBeSent = fullRequest || subscriptionChanged;
            List<string>? subscribedTopics = subscriptionShouldBeSent ? currentSubscribedTopics?.ToList() : null;
            subscribedTopicRegex = subscriptionShouldBeSent && version >= 1
                ? currentSubscribedTopicRegex ?? (isInitial ? null : string.Empty)
                : null;

            var request = new ConsumerGroupHeartbeatRequest
            {
                GroupId = _options.GroupId!,
                MemberId = memberId,
                MemberEpoch = memberEpoch,
                InstanceId = _options.GroupInstanceId,
                RebalanceTimeoutMs = fullRequest ? _options.RebalanceTimeoutMs : -1,
                RackId = fullRequest ? _options.ClientRack : null,
                SubscribedTopicNames = subscribedTopics,
                SubscribedTopicRegex = subscribedTopicRegex,
                ServerAssignor = fullRequest ? _options.GroupRemoteAssignor : null,
                TopicPartitions = ownedTopicPartitions
            };

            response = await connection.SendWithClientTelemetryAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                request, version, TelemetryMetricCollector, cancellationToken).ConfigureAwait(false);
        }

        // The broker accepted the subscription this request carried, even when the response is
        // discarded below because the local membership moved on.
        if (response.ErrorCode == ErrorCode.None)
        {
            MarkSubscriptionSent(sentSubscriptionVersion, lastSentSubscriptionVersion);
            // A steady heartbeat's assignment is not applied until the membership guard below
            // accepts it, and waiting for the locks can be cancelled, so it stays pending until
            // then (#4162).
            if (discardIfMembershipChanged && response.Assignment is not null)
            {
                fullRequestPendingSnapshot = Interlocked.Increment(ref _heartbeatFullRequestPending);
            }
            else
            {
                Interlocked.CompareExchange(ref _heartbeatFullRequestPending, 0, fullRequestPendingSnapshot);
            }
        }

        // The broker sends an assignment only when it changes. One that names a topic this
        // client's metadata does not know yet (created after the last refresh) is published
        // without that topic and stays pending; a background metadata refresh runs meanwhile, and
        // a later heartbeat processes it again once metadata resolves more of its topics.
        // Without a received or pending assignment this reads one field.
        if (response.Assignment is null &&
            _unresolvedAssignment is not null &&
            Volatile.Read(ref _deferredHeartbeatAssignment) is null &&
            response.ErrorCode == ErrorCode.None &&
            GetPendingAssignmentToRetry() is { } pendingAssignment)
        {
            response = WithAssignment(response, pendingAssignment);
        }

        // A successful initial join, or one the broker answers with a different member id or
        // member epoch than it was sent, replaces the membership. The version turns odd before
        // the response's member id and epoch are written and even again once the new assignment
        // is published (below), so a commit that started under the previous membership is
        // rejected, and one that starts during the publication waits for it before taking its
        // snapshot. A join error leaves the membership as it was, and commits under it stay valid.
        // A non-initial join the broker answers with the member id and epoch it was sent (a
        // rejoin after a coordinator failover that resumes the same membership) publishes like a
        // steady heartbeat, so a commit in flight across the failover is not rejected. A newer
        // epoch may carry a changed assignment, and an unpinned commit would otherwise be sent
        // under it with offsets taken for partitions the rejoin revoked. A resumed join still
        // advances the join state version, so a heartbeat response or fence for a request sent
        // before it is discarded.
        bool joinSucceeded = !discardIfMembershipChanged && response.ErrorCode == ErrorCode.None;
        bool publishingMembership = joinSucceeded &&
            (isInitial ||
             response.MemberEpoch != memberEpochSnapshot ||
             (response.MemberId is { } joinedMemberId && joinedMemberId != memberIdSnapshot));
        MembershipChangeScope membershipChange = publishingMembership ? BeginMembershipChange() : default;
        if (joinSucceeded && !publishingMembership)
        {
            Interlocked.Increment(ref _joinStateVersion);
        }

        // A steady heartbeat reports a fence without waiting for the locks, so stopping the loop
        // cannot discard it: the loop applies it under the state lock, checked against the
        // membership version this request was sent under.
        if (discardIfMembershipChanged &&
            response.ErrorCode is ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId)
        {
            HandleConsumerGroupHeartbeatError(response, subscribedTopicRegex);
        }

        AssignmentProcessingScope assignmentProcessing = BeginAssignmentProcessing(response.Assignment);

        if (!discardIfMembershipChanged)
        {
            try
            {
                using (assignmentProcessing)
                {
                    return ProcessConsumerGroupHeartbeatResponse(
                        response,
                        isInitial,
                        ownedTopicPartitions,
                        assignmentVersion,
                        subscribedTopicRegex,
                        requestSubscriptionGeneration);
                }
            }
            finally
            {
                // Identity and assignment are published (or processing failed): even again.
                if (publishingMembership)
                {
                    membershipChange.Dispose();
                }
            }
        }

        // Never wait for application callbacks on the heartbeat path. The listener lock still
        // serializes publication with callback delivery; targets arriving meanwhile are retained.
        bool rebalanceListenerLockHeld = false;
        bool callbacksQueued = false;
        long rebalanceStarted = response.Assignment is not null
            ? StandardTelemetryMetrics?.RebalanceStarted() ?? -1 : -1;
        ConsumerHeartbeatResult result = default;
        try
        {
            using (assignmentProcessing)
            {
                rebalanceListenerLockHeld = _rebalanceListenerLock.Wait(0, cancellationToken);
                await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_state != CoordinatorState.Stable ||
                        _joinStateVersion != joinStateVersion ||
                        Volatile.Read(ref _maxPollExpirationVersion) != maxPollExpirationVersion ||
                        IsCurrentPollGenerationExpired())
                    {
                        return default;
                    }

                    if (response.Assignment is not null)
                    {
                        Interlocked.CompareExchange(ref _heartbeatFullRequestPending, 0, fullRequestPendingSnapshot);
                        _deferredHeartbeatAssignment = response.Assignment;
                        _deferredHeartbeatAssignmentSubscriptionGeneration = requestSubscriptionGeneration;
                        _deferredHeartbeatAssignmentStarted = rebalanceStarted;
                    }

                    bool canPublish = rebalanceListenerLockHeld && !HasQueuedRebalanceCallbacks();
                    ConsumerGroupHeartbeatAssignment? assignment = canPublish ? _deferredHeartbeatAssignment : null;
                    if (assignment is not null)
                    {
                        requestSubscriptionGeneration = _deferredHeartbeatAssignmentSubscriptionGeneration;
                        rebalanceStarted = _deferredHeartbeatAssignmentStarted;
                    }

                    if (canPublish)
                    {
                        _deferredHeartbeatAssignment = null;
                    }

                    if (!ReferenceEquals(response.Assignment, assignment))
                    {
                        response = WithAssignment(response, assignment);
                    }

                    result = ProcessConsumerGroupHeartbeatResponse(
                        response,
                        isInitial,
                        ownedTopicPartitions,
                        assignmentVersion,
                        subscribedTopicRegex,
                        requestSubscriptionGeneration);
                }
                finally
                {
                    _lock.Release();
                }
            }

            // A foreground drain that released the listener lock after the Wait(0) above failed,
            // but before the deferral was stored, found nothing to wake. Both sides release a
            // semaphore before reading the other's state, so one of them sees the other (#4846).
            if (!rebalanceListenerLockHeld &&
                Volatile.Read(ref _deferredHeartbeatAssignment) is not null &&
                _rebalanceListenerLock.CurrentCount > 0)
            {
                Volatile.Read(ref _pendingAssignmentWake).TrySetResult();
            }

            if (rebalanceListenerLockHeld && HasQueuedRebalanceCallbacks())
            {
                // The heartbeat never runs application callbacks: the owner's next read delivers
                // them, as librdkafka and the Java client do, so a callback never overlaps the
                // application's code between reads. The member keeps heartbeating its previous
                // ownership until that read completes the reconciliation. No drainer runs while
                // this holds the listener lock, so the entry it reserved is still queued.
                callbacksQueued = true;
                if (Volatile.Read(ref _heartbeatReconciliation) is { } reconciliation)
                {
                    reconciliation.DeliveredByRead = true;
                    if (result.AssignmentChanged && rebalanceStarted >= 0)
                    {
                        reconciliation.RebalanceStarted = rebalanceStarted;
                    }
                }
            }
        }
        finally
        {
            if (rebalanceListenerLockHeld)
            {
                ReleaseReservedRebalanceCallbacks();
                _rebalanceListenerLock.Release();
            }
        }

        if (callbacksQueued)
        {
            RebalanceCallbacksQueued?.Invoke();
        }

        return default;
    }

    private AssignmentProcessingScope BeginAssignmentProcessing(
        ConsumerGroupHeartbeatAssignment? assignment)
    {
        if (assignment is null)
        {
            return default;
        }

        Interlocked.Increment(ref _assignmentProcessingCount);
        return new AssignmentProcessingScope(this);
    }

    private readonly struct AssignmentProcessingScope : IDisposable
    {
        private readonly ConsumerCoordinator? _coordinator;

        public AssignmentProcessingScope(ConsumerCoordinator coordinator)
        {
            _coordinator = coordinator;
        }

        public void Dispose()
        {
            if (_coordinator is { } coordinator)
            {
                Interlocked.Decrement(ref coordinator._assignmentProcessingCount);
            }
        }
    }

    private ConsumerHeartbeatResult ProcessConsumerGroupHeartbeatResponse(
        ConsumerGroupHeartbeatResponse response,
        bool isInitial,
        IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? ownedTopicPartitions,
        int assignmentVersion,
        string? subscribedTopicRegex,
        int requestSubscriptionGeneration)
    {

        if (response.ErrorCode != ErrorCode.None)
        {
            HandleConsumerGroupHeartbeatError(response, subscribedTopicRegex);
        }

        Volatile.Write(ref _lastSuccessfulHeartbeatTimestamp, Stopwatch.GetTimestamp());
        Volatile.Write(ref _lastHeartbeatFailure, null);

        if (!isInitial && ownedTopicPartitions is not null)
        {
            Volatile.Write(ref _sentOwnedTopicPartitionsVersion, assignmentVersion);
        }

        if (response.MemberId is not null)
        {
            _memberId = response.MemberId;
        }

        if (response.HeartbeatIntervalMs > 0)
        {
            _heartbeatIntervalMs = response.HeartbeatIntervalMs;
        }

        try
        {
            if (response.Assignment is not null)
            {
                return ProcessConsumerGroupAssignment(response.Assignment, requestSubscriptionGeneration);
            }

            return default;
        }
        finally
        {
            // Published after the assignment it comes with: the owner records a revocation in it
            // (NotifyRevoking) before this volatile write, so a stored-offset commit that reads
            // the new epoch (its ownership epoch) then also sees the revocation pending, and does
            // not send the revoked partition's offset with an epoch the broker accepts.
            if (response.MemberEpoch != _generationId)
            {
                LogMemberEpochUpdated(response.MemberEpoch);
                _generationId = response.MemberEpoch;
            }
        }
    }

    /// <summary>
    /// Throws an appropriate exception for ConsumerGroupHeartbeat error codes.
    /// Does NOT mutate coordinator state — callers own state transitions.
    /// </summary>
    private void HandleConsumerGroupHeartbeatError(
        ConsumerGroupHeartbeatResponse response,
        string? subscribedTopicRegex)
    {
        throw response.ErrorCode switch
        {
            ErrorCode.TopicAuthorizationFailed => new AuthorizationException(
                response.ErrorCode,
                CreateTopicAuthorizationFailedMessage(response.ErrorMessage, subscribedTopicRegex),
                isRetriable: true),

            ErrorCode.GroupAuthorizationFailed or ErrorCode.ClusterAuthorizationFailed
                => KafkaException.FromErrorCode(response.ErrorCode, string.IsNullOrEmpty(response.ErrorMessage)
                    ? $"ConsumerGroupHeartbeat failed: {response.ErrorCode}"
                    : $"ConsumerGroupHeartbeat failed: {response.ErrorCode} - {response.ErrorMessage}"),

            ErrorCode.UnknownMemberId => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat: unknown member ID (fenced): {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            ErrorCode.FencedMemberEpoch => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat: fenced member epoch: {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            ErrorCode.UnreleasedInstanceId => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat: another live member of group '{_options.GroupId}' holds group.instance.id '{_options.GroupInstanceId}' (UnreleasedInstanceId): {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            ErrorCode.UnsupportedAssignor => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat: unsupported assignor '{_options.GroupRemoteAssignor}': {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            ErrorCode.InvalidRegularExpression => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat: invalid subscription regex '{subscribedTopicRegex}': {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            },

            _ => new GroupException(response.ErrorCode,
                $"ConsumerGroupHeartbeat failed: {response.ErrorCode} - {response.ErrorMessage}")
            {
                GroupId = _options.GroupId
            }
        };
    }

    /// <summary>
    /// The broker names no topic in a TopicAuthorizationFailed heartbeat error, so the message
    /// names the subscription the member sent.
    /// </summary>
    private string CreateTopicAuthorizationFailedMessage(string? errorMessage, string? subscribedTopicRegex)
    {
        const int MaxNamedTopics = 10;
        // Heartbeat v1+ sends an empty regex for a named-topic subscription.
        string subscription = !string.IsNullOrEmpty(subscribedTopicRegex)
            ? $"topics matching '{subscribedTopicRegex}'"
            : _subscriptionState.Topics is { Count: > 0 } topics
                ? topics.Count <= MaxNamedTopics
                    ? $"topics [{string.Join(", ", topics)}]"
                    : $"topics [{string.Join(", ", topics.Take(MaxNamedTopics))}, and {topics.Count - MaxNamedTopics} more]"
                : "topics";
        string detail = string.IsNullOrEmpty(errorMessage) ? string.Empty : $" ({errorMessage})";
        return $"ConsumerGroupHeartbeat failed: TopicAuthorizationFailed - not authorized to describe one or more of the subscribed {subscription}{detail}. The consumer keeps its group membership and retries; it recovers once the topic ACLs are granted.";
    }

    /// <summary>
    /// Converts the current assignment to the topic-partition format used by ConsumerGroupHeartbeat requests,
    /// resolving topic names to UUIDs via cached metadata.
    /// </summary>
    private IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? BuildOwnedTopicPartitions(
        HashSet<TopicPartition> assignedPartitions)
    {
        if (assignedPartitions.Count == 0)
        {
            return null;
        }

        var byTopic = new Dictionary<string, List<int>>();
        foreach (TopicPartition tp in assignedPartitions)
        {
            if (!byTopic.TryGetValue(tp.Topic, out List<int>? partitions))
            {
                partitions = [];
                byTopic[tp.Topic] = partitions;
            }

            partitions.Add(tp.Partition);
        }

        var result = new List<ConsumerGroupHeartbeatTopicPartitions>(byTopic.Count);
        foreach ((string? topicName, List<int>? partitions) in byTopic)
        {
            TopicInfo? topicInfo = _metadataManager.Metadata.GetTopic(topicName);
            if (topicInfo is null || topicInfo.TopicId == Guid.Empty)
            {
                continue;
            }

            result.Add(new ConsumerGroupHeartbeatTopicPartitions
            {
                TopicId = topicInfo.TopicId,
                Partitions = partitions
            });
        }

        return result.Count > 0 ? result : null;
    }

    private IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? GetOwnedTopicPartitionsForHeartbeat(
        int assignmentVersion,
        bool forceSend)
    {
        if (!forceSend && Volatile.Read(ref _sentOwnedTopicPartitionsVersion) == assignmentVersion)
        {
            return null;
        }

        if (Volatile.Read(ref _cachedOwnedTopicPartitionsVersion) == assignmentVersion)
        {
            return _cachedOwnedTopicPartitions;
        }

        IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? ownedTopicPartitions = _assignedPartitions.Count == 0
            ? []
            : BuildOwnedTopicPartitions(_assignedPartitions);

        if (ownedTopicPartitions is not null)
        {
            _cachedOwnedTopicPartitions = ownedTopicPartitions;
            Volatile.Write(ref _cachedOwnedTopicPartitionsVersion, assignmentVersion);
        }

        return ownedTopicPartitions;
    }

    internal IEnumerable<string> GetRegexMetadataTopics()
    {
        HashSet<TopicPartition> assignment;
        ConsumerGroupHeartbeatAssignment? pending;
        lock (_assignmentStateLock)
        {
            assignment = _assignedPartitions;
            pending = _unresolvedAssignment;
        }

        IEnumerable<string> assignedTopics = MetadataManager.GetConsumerTopics([], assignment);
        return pending is null
            ? assignedTopics
            : PendingAssignmentTopics.IncludeResolvedNames(assignedTopics, _metadataManager.Metadata.CaptureSnapshot(),
                pending.AssignedTopicPartitions.Select(static topic => topic.TopicId));
    }

    private ValueTask RefreshAssignmentMetadataAsync(CancellationToken cancellationToken)
    {
        ConsumerGroupHeartbeatAssignment? pending = _unresolvedAssignment;
        if (pending is null)
        {
            // A deferred offset lookup needs fresh metadata for the current subscription and assignment.
            return _metadataManager.RefreshMetadataAsync(cancellationToken);
        }

        // A broker-side regex subscription learns names only after resolving the assigned IDs.
        Guid[] topicIds = pending.AssignedTopicPartitions.Select(static topic => topic.TopicId).ToArray();
        return _metadataManager.RefreshAssignmentMetadataAsync(topicIds, cancellationToken);
    }

    private void OnUnresolvedAssignmentRefreshed()
    {
        if (_unresolvedAssignment is not null)
        {
            Volatile.Read(ref _pendingAssignmentWake).TrySetResult();
        }
    }

    /// <summary>
    /// The pending unresolved assignment, once metadata has changed since it was last resolved
    /// or its unknown topics are due their Warning; null otherwise. While metadata is unchanged
    /// its unknown topics are still unknown, so this only asks for a background refresh
    /// (rate-limited) instead of waiting for one: the
    /// heartbeat publishes what it can (revocations included) and keeps its cadence. Runs only
    /// while an assignment is pending.
    /// </summary>
    private ConsumerGroupHeartbeatAssignment? GetPendingAssignmentToRetry()
    {
        ConsumerGroupHeartbeatAssignment? pending = _unresolvedAssignment;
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

    /// <summary>
    /// The names every resolvable topic of a still-pending assignment resolved to. Runs only while
    /// an assignment is unresolved.
    /// </summary>
    private static Dictionary<Guid, string> CollectResolvedNames(
        ClusterMetadataSnapshot snapshot,
        IReadOnlyDictionary<Guid, string>? resolvedNames,
        IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions> topics)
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

    private static ConsumerGroupHeartbeatResponse WithAssignment(
        ConsumerGroupHeartbeatResponse response,
        ConsumerGroupHeartbeatAssignment? assignment)
    {
        return new()
        {
            ThrottleTimeMs = response.ThrottleTimeMs,
            ErrorCode = response.ErrorCode,
            ErrorMessage = response.ErrorMessage,
            MemberId = response.MemberId,
            MemberEpoch = response.MemberEpoch,
            HeartbeatIntervalMs = response.HeartbeatIntervalMs,
            Assignment = assignment
        };
    }

    /// <summary>
    /// The latest background refresh for assignment or deferred-offset recovery. Lets tests wait for it.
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
    /// Whether a heartbeat assignment waits for the rebalance listener lock. Lets tests observe it.
    /// </summary>
    internal bool HasDeferredHeartbeatAssignment => Volatile.Read(ref _deferredHeartbeatAssignment) is not null;

    /// <summary>
    /// Processes a ConsumerGroupHeartbeat assignment response, resolving topic UUIDs to names
    /// and computing the partition diff (revoked/assigned) against the current assignment.
    /// </summary>
    /// <param name="requestSubscriptionGeneration">The subscription generation the request was stamped with.</param>
    private ConsumerHeartbeatResult ProcessConsumerGroupAssignment(
        ConsumerGroupHeartbeatAssignment assignment,
        int requestSubscriptionGeneration)
    {
        var newAssignment = new HashSet<TopicPartition>();
        var newlyExpandedPartitions = new HashSet<TopicPartition>();
        bool retry = ReferenceEquals(assignment, _unresolvedAssignment);
        // A pending assignment answers the request that delivered it, not the one now replaying it.
        if (retry)
        {
            requestSubscriptionGeneration = Volatile.Read(ref _unresolvedAssignmentSubscriptionGeneration);
        }
        // Resolve against one snapshot, recorded below: an update during processing makes the next
        // heartbeat process the assignment again.
        ClusterMetadataSnapshot snapshot = _metadataManager.Metadata.CaptureSnapshot();
        // A topic this pending assignment already resolved keeps its name if the snapshot drops it.
        IReadOnlyDictionary<Guid, string>? resolvedNames = retry ? _unresolvedResolvedNames : null;
        int unknownTopics = 0;
        // A topic created moments ago is routine: Debug when first seen, one Warning if it stays
        // unknown, and a note naming it once it resolves.
        bool warnUnresolved = retry && _pendingAssignmentWait.IsWarningDue();

        foreach (ConsumerGroupHeartbeatTopicPartitions tp in assignment.AssignedTopicPartitions)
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

            foreach (int partition in tp.NewPartitions)
            {
                newlyExpandedPartitions.Add(new TopicPartition(topicName, partition));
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

        // PendingTopicPartitions are NOT added — per KIP-848, these are still owned by
        // other members and must not be consumed until they appear in AssignedTopicPartitions.

        HashSet<TopicPartition> oldAssignment = _assignedPartitions;

        List<TopicPartition>? revoked = null;
        foreach (TopicPartition partition in oldAssignment)
        {
            if (!newAssignment.Contains(partition))
            {
                revoked ??= [];
                revoked.Add(partition);
            }
        }

        List<TopicPartition>? assigned = null;
        foreach (TopicPartition partition in newAssignment)
        {
            if (!oldAssignment.Contains(partition))
            {
                assigned ??= [];
                assigned.Add(partition);
            }
        }

        bool changed = revoked is { Count: > 0 } || assigned is { Count: > 0 };
        TaskCompletionSource<bool>? revocationCommitCompletion = null;
        if (revoked is { Count: > 0 }
            && _options.OffsetCommitMode == OffsetCommitMode.Auto
            && _onPartitionsRevokedAsync is not null)
        {
            revocationCommitCompletion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        TaskCompletionSource<bool>? assignmentCallbacksCompletion = assigned is { Count: > 0 }
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        (long revocationSequence, long revocationGeneration) = NotifyRevoking(revoked);

        bool classificationChanged = false;
        bool unresolvedCleared;
        int publishedSubscriptionGeneration = OutdatedSubscriptionGeneration;
        lock (_assignmentStateLock)
        {
            // Names and snapshot first: the volatile write of the assignment publishes them.
            _unresolvedResolvedNames = unknownTopics > 0
                ? CollectResolvedNames(snapshot, resolvedNames, assignment.AssignedTopicPartitions)
                : null;
            Volatile.Write(ref _unresolvedSnapshot, unknownTopics > 0 ? snapshot : null);
            if (unknownTopics > 0 && !retry)
            {
                Volatile.Write(ref _unresolvedAssignmentSubscriptionGeneration, requestSubscriptionGeneration);
            }

            unresolvedCleared = unknownTopics == 0 && _unresolvedAssignment is not null;
            _unresolvedAssignment = unknownTopics > 0 ? assignment : null;

            // The heartbeat loop can acknowledge ownership before the poll loop initializes
            // positions. Retain prior classifications until that initialization explicitly
            // acknowledges them, while dropping partitions that are no longer assigned.
            foreach (TopicPartition partition in _newlyExpandedPartitions)
            {
                if (newAssignment.Contains(partition))
                {
                    newlyExpandedPartitions.Add(partition);
                }
            }

            classificationChanged = !_newlyExpandedPartitions.SetEquals(newlyExpandedPartitions);
            if (changed || classificationChanged)
            {
                _assignedPartitions = newAssignment;
                _newlyExpandedPartitions = newlyExpandedPartitions;
                Interlocked.Increment(ref _assignmentVersion);

                // With the publication: this assignment stages callback work only while the owner
                // subscription the request answered is still current; any change from here on
                // (even before the callbacks are queued below) ends that.
                if (requestSubscriptionGeneration == Volatile.Read(ref _subscriptionGeneration))
                {
                    publishedSubscriptionGeneration = requestSubscriptionGeneration;
                }

                if (revoked is not null)
                {
                    EnqueueRevokedPartitions(revoked, revocationGeneration, revocationSequence);
                }

                if (revocationCommitCompletion is not null)
                {
                    _pendingRevocationCommit = revocationCommitCompletion.Task;
                }

                if (assignmentCallbacksCompletion is not null)
                {
                    _pendingAssignmentCallbacks = assignmentCallbacksCompletion.Task;
                }
            }
        }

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
            // slow refresh), so its backoff timer sends no Metadata request nobody needs. A
            // deferred offset lookup that still needs one asks again on its next poll.
            _unresolvedRefresher.Reset();
        }

        if (revoked is not null)
        {
            _onPartitionsRevoked?.Invoke(revoked);
        }

        if (changed)
        {
            LogConsumerProtocolAssignmentUpdate(assigned?.Count ?? 0, revoked?.Count ?? 0);
        }

        var result = new ConsumerHeartbeatResult(
            changed,
            revoked,
            assigned,
            revocationCommitCompletion,
            assignmentCallbacksCompletion);
        AfterAssignmentPublishedForTest?.Invoke();
        if (changed)
        {
            ReserveRebalanceCallbacks(result, newAssignment, oldAssignment, publishedSubscriptionGeneration);
        }

        return result;
    }

    /// <returns>
    /// The revocation sequence recorded (0 when nothing was revoked or it is not tracked), and the
    /// fetch generation this revocation took (0 when nothing was revoked), which the caller
    /// enqueues with the revoked partitions.
    /// </returns>
    private (long Sequence, long Generation) NotifyRevoking(IReadOnlyList<TopicPartition>? revoked)
    {
        if (revoked is null)
        {
            return (0, 0);
        }

        // While the owner's subscription has changed since the one this member answers (it
        // abandoned the group assignment), nothing it keeps can consult revocation sequences, and
        // nothing would ever acknowledge and prune them: they are not tracked.
        bool tracked = _subscriptionState.Generation == Volatile.Read(ref _subscriptionGeneration);

        // Recorded before the owner drops its pending seeks, so a callback that predates this
        // revocation can never stage a seek the owner keeps (see WasRevokedSince).
        long sequence = Interlocked.Increment(ref _revocationSequence);
        for (int i = 0; i < revoked.Count; i++)
        {
            _partitionRevocationSequences.AddOrUpdate(
                revoked[i],
                static (_, sequence) => sequence,
                static (_, current, sequence) => Math.Max(current, sequence),
                sequence);
            if (tracked)
            {
                _lastPartitionRevocationSequences.AddOrUpdate(
                    revoked[i],
                    static (_, sequence) => sequence,
                    static (_, current, sequence) => Math.Max(current, sequence),
                    sequence);
            }
        }

        PruneRevocationSequences();
        long generation = PendingFetchData.NextFetchGeneration();
        _onPartitionsRevokingAt?.Invoke(revoked, generation);
        _onPartitionsRevoking?.Invoke(revoked);
        return (tracked ? sequence : 0, generation);
    }

    /// <summary>
    /// Forgets every partition revocation that no queued notification predates. Only a queued
    /// notification's callback scope consults the history, and a notification queued later
    /// captures a sequence at least the current one, so the history stays bounded by the
    /// partitions revoked while callbacks are pending. Runs per revocation and per delivered
    /// notification, never per message; the queue holds a handful of entries.
    /// </summary>
    private void PruneRevocationSequences()
    {
        if (_partitionRevocationSequences.IsEmpty)
        {
            return;
        }

        lock (_pendingPublishLock)
        {
            long threshold = Volatile.Read(ref _revocationSequence);
            foreach (PendingRebalanceCallback pending in _pendingRebalanceCallbacks)
            {
                threshold = Math.Min(threshold, pending.RevocationSequence);
            }

            foreach (KeyValuePair<TopicPartition, long> entry in _partitionRevocationSequences)
            {
                // Conditional on the value, so a revocation recorded concurrently is kept.
                if (entry.Value <= threshold)
                {
                    ((ICollection<KeyValuePair<TopicPartition, long>>)_partitionRevocationSequences).Remove(entry);
                }
            }
        }
    }

    internal int RevocationSequenceCountForTest => _partitionRevocationSequences.Count;

    // Runs after a heartbeat publishes an assignment, before its callbacks are queued.
    internal Action? AfterAssignmentPublishedForTest
    {
        get; set;
    }

    internal int RevocationSequenceTrackingCountForTest
    {
        get
        {
            lock (_assignmentStateLock)
            {
                return _lastPartitionRevocationSequences.Count + _enqueuedRevocationSequences.Count;
            }
        }
    }

    /// <summary>Publishes a newer assignment version without changing the assignment.</summary>
    internal void BumpAssignmentVersionForTest()
    {
        Interlocked.Increment(ref _assignmentVersion);
    }

    /// <summary>Publishes a classification-only update marking <paramref name="partition"/> newly expanded.</summary>
    internal void MarkNewlyExpandedForTest(TopicPartition partition)
    {
        lock (_assignmentStateLock)
        {
            _newlyExpandedPartitions = new HashSet<TopicPartition>(_newlyExpandedPartitions) { partition };
            Interlocked.Increment(ref _assignmentVersion);
        }
    }

    /// <summary>
    /// Publishes <paramref name="partition"/> revoked and assigned straight back, without delivering
    /// callbacks (as if the notifications were still queued).
    /// </summary>
    internal void RevokeAndReassignForTest(TopicPartition partition)
    {
        (long revocationSequence, long revocationGeneration) = NotifyRevoking([partition]);
        lock (_assignmentStateLock)
        {
            Interlocked.Increment(ref _assignmentVersion);
            EnqueueRevokedPartitions([partition], revocationGeneration, revocationSequence);
        }
    }

    /// <summary>
    /// Queues one OnPartitionsAssigned notification per entry and delivers them all in one drain.
    /// </summary>
    internal async ValueTask DeliverAssignedCallbacksForTestAsync(params IReadOnlyList<TopicPartition>[] assignedSets)
    {
        QueueAssignedCallbacksForTest(assignedSets);
        await DeliverQueuedCallbacksForTestAsync().ConfigureAwait(false);
    }

    /// <summary>Queues one OnPartitionsAssigned notification per entry without delivering it.</summary>
    internal void QueueAssignedCallbacksForTest(params IReadOnlyList<TopicPartition>[] assignedSets)
    {
        foreach (IReadOnlyList<TopicPartition> assigned in assignedSets)
        {
            EnqueuePendingRebalanceCallback(new PendingRebalanceCallback
            {
                Deferred = new ConsumerHeartbeatResult(true, null, assigned),
                Assignment = _assignedPartitions,
                // As a heartbeat publishing this assignment now would capture it.
                SubscriptionGeneration = CurrentPublicationSubscriptionGeneration()
            });
        }
    }

    internal bool IsAssignmentAbandonedForTest =>
        _subscriptionState.Generation != Volatile.Read(ref _subscriptionGeneration);

    internal ValueTask DeliverQueuedCallbacksForTestAsync()
    {
        return InvokePendingRebalanceCallbacksAsync(CancellationToken.None);
    }

    /// <summary>
    /// True when <paramref name="partition"/> was revoked or lost after a rebalance notification
    /// captured <paramref name="revocationSequence"/>. A seek that notification's callback stages
    /// for the partition belongs to ownership that has already ended.
    /// </summary>
    /// <remarks>
    /// A leave (Unsubscribe or a switch to manual assignment) ends every partition's ownership: a
    /// notification published before it, or while it is requested or running, is stale for all.
    /// </remarks>
    internal bool WasRevokedSince(TopicPartition partition, long revocationSequence)
    {
        return Volatile.Read(ref _leaveRequested) != 0
        || Volatile.Read(ref _leaveInProgress) != 0
        || Volatile.Read(ref _leaveRevocationSequence) > revocationSequence
        || (_partitionRevocationSequences.TryGetValue(partition, out long revokedAt)
            && revokedAt > revocationSequence);
    }

    /// <summary>
    /// KIP-848 entry point: ensures the consumer has joined the group using the ConsumerGroupHeartbeat API.
    /// </summary>
    private async ValueTask EnsureActiveGroupConsumerProtocolAsync(
        StringSet topics,
        string? subscribedTopicRegex,
        int subscriptionGeneration,
        CancellationToken cancellationToken)
    {
        // A rebalance listener's callback cannot join the group: the join's own callbacks would
        // wait for the delivery the listener is running in. The consumer rejoins once the
        // callback has returned, on its next poll.
        if (IsInsideOwnRebalanceCallback())
        {
            throw new InvalidOperationException(
                "The consumer cannot rejoin its group from inside a rebalance listener callback. " +
                "Return from the callback; the consumer rejoins on its next poll.");
        }

        if (Volatile.Read(ref _closing) != 0)
        {
            throw new ObjectDisposedException(
                nameof(ConsumerCoordinator),
                "The consumer is closing; it does not rejoin its group.");
        }

        // Published before the leave flag is read (both interlocked): RequestLeaveGroup either
        // sees that a join may run and starts a leave, or this sees the request and returns.
        Interlocked.Exchange(ref _membershipRequested, 1);
        if (!await WaitForPendingLeaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        UpdateSubscription(topics, subscribedTopicRegex, subscriptionGeneration);

        ConsumerHeartbeatResult heartbeatResult = default;
        long rebalanceStarted = -1;
        var rebalanceTimeout = TimeSpan.FromMilliseconds(_options.RebalanceTimeoutMs);
        Exception? lastJoinFailure = null;
        bool joinFailed = false;

        // One attempt can outlast the rebalance timeout on its own: a coordinator lookup is five
        // connection attempts, each up to the connection-setup timeout against a broker that
        // black-holes packets. The deadline token bounds every attempt, not just the check
        // between attempts. Armed once the join actually starts.
        using var joinDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken joinToken = joinDeadline.Token;

        // Queued callbacks describe earlier assignments; deliver them while those are still
        // current, before the join publishes a newer one (a consumer-aware listener's scope is
        // built from the published assignment).
        // A max-poll expiry delivering its loss keeps the join from publishing until it
        // completes (the poll generation cannot advance), and its owner drains the queue.
        if (Volatile.Read(ref _maxPollLossNotificationPending) == 0)
        {
            await InvokePendingRebalanceCallbacksAsync(cancellationToken).ConfigureAwait(false);
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFatalHeartbeatException();

            if (_state == CoordinatorState.Stable)
            {
                return;
            }

            long expiredPollVersion = Volatile.Read(ref _maxPollExpiredAtPollVersion);
            if (expiredPollVersion >= 0)
            {
                // Background prefetch also calls EnsureActiveGroup. Do not let it rejoin a
                // member evicted for max.poll.interval until the application polls again.
                if (Volatile.Read(ref _pollVersion) == expiredPollVersion)
                {
                    return;
                }

                // Keep the marker until this join succeeds so commits stay locally fenced.
                // Reuse the member identity for this process. Static and dynamic members both
                // rejoin with epoch 0; -2 would be another temporary static leave.
                _generationId = 0;
            }

            LogEnsureActiveGroupStarted(_options.GroupId!, _state);
            long startedAt = Stopwatch.GetTimestamp();
            rebalanceStarted = startedAt;
            int retryFailureCount = 0;
            bool unreleasedInstanceIdLogged = false;
            joinDeadline.CancelAfter(rebalanceTimeout);

            while (_state != CoordinatorState.Stable)
            {
                // The owner unsubscribed while this join waited for the lock or retried: stop.
                if (Volatile.Read(ref _leaveRequested) != 0)
                {
                    return;
                }

                if (Stopwatch.GetElapsedTime(startedAt) >= rebalanceTimeout)
                {
                    throw CreateJoinTimeoutException(startedAt, rebalanceTimeout, lastJoinFailure);
                }

                try
                {
                    if (_coordinatorId < 0)
                    {
                        await FindCoordinatorAsync(joinToken).ConfigureAwait(false);
                    }

                    // A heartbeat loop from the previous membership can still fail and invalidate
                    // the field after the lookup; join against the coordinator that was found.
                    int coordinatorId = _coordinatorId;
                    if (coordinatorId < 0)
                    {
                        throw new Errors.GroupException(
                            ErrorCode.CoordinatorNotAvailable,
                            "Coordinator was invalidated during group join discovery")
                        {
                            GroupId = _options.GroupId
                        };
                    }

                    _state = CoordinatorState.Joining;
                    LogCoordinatorStateTransition(CoordinatorState.Joining);

                    try
                    {
                        heartbeatResult = await SendConsumerGroupHeartbeatAsync(
                            coordinatorId,
                            isInitial: _memberId is null || _generationId <= 0,
                            discardIfMembershipChanged: false,
                            sentJoinStateVersion: null,
                            joinToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !joinToken.IsCancellationRequested)
                    {
                        Volatile.Write(ref _lastHeartbeatFailure, ex.Message);
                        throw;
                    }

                    // The join state version (and, for a new membership, the membership version)
                    // was advanced before the response was processed.
                    _state = CoordinatorState.Stable;
                    _joinTopicAuthorizationFailures = 0;
                    ClearHeartbeatErrorToReport();
                    // With a consumer that synchronizes its assignment, _membershipFenced stays
                    // set until AcknowledgeAssignmentSync: the consumer has not yet dropped the
                    // offsets it stored for the lost partitions. A direct user of the coordinator
                    // keeps no such state, so the rejoin itself lifts the fence.
                    if (!SynchronizesAssignment)
                    {
                        Volatile.Write(ref _membershipFenced, 0);
                    }

                    if (Volatile.Read(ref _foregroundPollActivityCount) != 0)
                    {
                        RefreshPollDeadline();
                    }

                    Diagnostics.DekafMetrics.RebalanceDuration.Record(
                        Stopwatch.GetElapsedTime(startedAt).TotalSeconds,
                        new System.Diagnostics.TagList
                        { { Diagnostics.DekafDiagnostics.MessagingConsumerGroupName, _options.GroupId } });

                    LogJoinedGroup(_options.GroupId!, _memberId!, _generationId);
                }
                catch (Errors.GroupException ex) when (ex.ErrorCode == ErrorCode.FencedMemberEpoch)
                {
                    // Stale epoch: the partitions are lost; the next attempt sends MemberEpoch=0
                    // and owns nothing.
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    FenceMembership(forgetMember: false);
                }
                catch (Errors.GroupException ex) when (ex.ErrorCode == ErrorCode.UnreleasedInstanceId)
                {
                    // Static member's previous session not yet released — retry with backoff
                    // until the rebalance timeout fires (checked at top of loop). A live member
                    // holding the id is often a configuration error, such as one id shared by
                    // several consumers, so the first refusal of a join is a Warning.
                    if (unreleasedInstanceIdLogged)
                    {
                        LogRetriableCoordinatorError(ex.ErrorCode);
                    }
                    else
                    {
                        unreleasedInstanceIdLogged = true;
                        LogUnreleasedInstanceId(_options.GroupId!, _options.GroupInstanceId);
                    }

                    await DelayForJoinRetryAsync(
                        ++retryFailureCount, startedAt, rebalanceTimeout, joinToken).ConfigureAwait(false);
                }
                catch (AuthorizationException ex) when (IsReportedHeartbeatError(ex))
                {
                    // The member may not describe a subscribed topic. Report it to this caller
                    // after the retry backoff, keeping the member's identity: the next join
                    // retries, and succeeds once the ACL is granted. The prefetch loop absorbs
                    // the retriable exception; a foreground poll throws it.
                    int failures = ++_joinTopicAuthorizationFailures;
                    if (failures == 1)
                    {
                        LogJoinTopicAuthorizationFailed(_options.GroupId!, ex.Message);
                    }
                    else
                    {
                        LogRetriableCoordinatorError(ex.ErrorCode);
                    }

                    lastJoinFailure = ex;
                    await DelayForJoinRetryAsync(failures, startedAt, rebalanceTimeout, joinToken)
                        .ConfigureAwait(false);
                    throw;
                }
                catch (Errors.GroupException ex) when (ex.ErrorCode == ErrorCode.UnknownMemberId)
                {
                    // Broker forgot this member (e.g. its session expired during a coordinator
                    // outage): the partitions are lost; full reset and retry.
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    FenceMembership(forgetMember: true);
                }
                catch (Errors.GroupException ex) when (IsRetriableCoordinatorError(ex.ErrorCode))
                {
                    LogRetriableCoordinatorError(ex.ErrorCode);
                    lastJoinFailure = ex;
                    MarkCoordinatorUnknown();
                    await DelayForJoinRetryAsync(
                        ++retryFailureCount, startedAt, rebalanceTimeout, joinToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRetriableJoinFailure(ex))
                {
                    // A failure that lands after the caller cancelled reports the cancellation;
                    // one that lands after the join deadline reports the timeout at the loop top.
                    cancellationToken.ThrowIfCancellationRequested();

                    if (ex is ObjectDisposedException)
                    {
                        LogCoordinatorConnectionDisposed();
                    }
                    else if (lastJoinFailure is null)
                    {
                        LogCoordinatorUnreachableDuringJoin(ex, _coordinatorId, _options.GroupId!);
                    }
                    else
                    {
                        LogCoordinatorStillUnreachableDuringJoin(ex, _coordinatorId, _options.GroupId!, retryFailureCount + 1);
                    }

                    lastJoinFailure = ex;
                    MarkCoordinatorUnknown();

                    // The pool has no route for the coordinator it was told to use; only newer
                    // metadata can fix the next attempt.
                    if (TransportFailureClassifier.RequiresMetadataRefresh(ex))
                    {
                        await RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, joinToken)
                            .ConfigureAwait(false);
                    }

                    await DelayForJoinRetryAsync(
                        ++retryFailureCount, startedAt, rebalanceTimeout, joinToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && joinDeadline.IsCancellationRequested)
        {
            // The join deadline, not the caller, ended an attempt or a backoff still in flight.
            joinFailed = true;
            throw CreateJoinTimeoutException(rebalanceStarted, rebalanceTimeout, lastJoinFailure);
        }
        catch
        {
            joinFailed = true;
            throw;
        }
        finally
        {
            _lock.Release();

            // A fence can precede a failed attempt; the application still learns its partitions
            // are gone rather than waiting for the next successful join.
            if (joinFailed)
            {
                await InvokePendingRebalanceCallbacksUnlessCancelledAsync(cancellationToken).ConfigureAwait(false);
                ReleaseReservedRebalanceCallbacks();
            }
        }

        // Keep the joined member alive even when its initial assignment callback takes longer
        // than the session timeout. Publication remains serialized by the listener lock.
        // Initial ownership can be reported immediately: no previous ownership is being released.
        if (_state == CoordinatorState.Stable)
        {
            await StartConsumerProtocolHeartbeatAsync().ConfigureAwait(false);
        }

        await FireConsumerProtocolRebalanceListenersAsync(heartbeatResult, cancellationToken).ConfigureAwait(false);
        StandardTelemetryMetrics?.RebalanceCompleted(rebalanceStarted);
    }

    private KafkaTimeoutException CreateJoinTimeoutException(
        long startedAt,
        TimeSpan rebalanceTimeout,
        Exception? lastJoinFailure)
    {
        string message =
            $"Failed to join group '{_options.GroupId}' within rebalance timeout ({_options.RebalanceTimeoutMs}ms)";
        TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);
        return lastJoinFailure is null
            ? new KafkaTimeoutException(TimeoutKind.Rebalance, elapsed, rebalanceTimeout, message)
            : new KafkaTimeoutException(TimeoutKind.Rebalance, elapsed, rebalanceTimeout, message, lastJoinFailure);
    }

    private ValueTask StartConsumerProtocolHeartbeatAsync()
    {
        return StartHeartbeatCoreAsync(ConsumerProtocolHeartbeatLoopAsync, _heartbeatIntervalMs);
    }

    /// <summary>
    /// KIP-848 heartbeat loop: sends ConsumerGroupHeartbeat at the broker-specified interval,
    /// handles assignment changes and errors.
    /// </summary>
    private async Task ConsumerProtocolHeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        // Consecutive transient failures (coordinator unreachable or moving). While nonzero the
        // loop re-discovers the coordinator itself and beats on the retry backoff.
        int transientFailureCount = 0;
        // When the current run of failures began, and whether it has logged its Warning.
        long failingSince = 0;
        bool failureWarned = false;
        int heartbeatCoordinatorId = -1;
        // The join state version each request is built under; a fence it reports applies only
        // to that state. Allocated once per loop.
        var joinStateVersion = new StrongBox<int>(Volatile.Read(ref _joinStateVersion));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Task.Delay (not PeriodicTimer): the broker controls the interval via each response,
                // and PeriodicTimer cannot change its period after construction. Wake at the
                // max.poll deadline when it is sooner so eviction is not heartbeat-interval late.
                // While an assignment waits for metadata, a refresh that ends wakes the loop, and
                // this heartbeat applies what it resolved (#4791). While one waits for a foreground
                // listener drain, the drain's release wakes it (#4846). While a reconciliation
                // waits for the owner's read to deliver its callbacks, that delivery wakes it, so
                // the new ownership is acknowledged at once. A wake that arrived after the previous
                // heartbeat was built is already completed. A few field reads otherwise.
                Task wakeTask = Volatile.Read(ref _pendingAssignmentWake).Task;
                Task? assignmentRefreshed = wakeTask.IsCompleted ||
                                            _unresolvedAssignment is not null ||
                                            Volatile.Read(ref _deferredHeartbeatAssignment) is not null ||
                                            Volatile.Read(ref _heartbeatReconciliation) is { DeliveredByRead: true }
                    ? wakeTask
                    : null;
                if (assignmentRefreshed is null)
                {
                    await Task.Delay(GetConsumerProtocolHeartbeatDelay(transientFailureCount), cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (!assignmentRefreshed.IsCompleted)
                {
                    using var delayCancellation = new CancellationTokenSource();
                    try
                    {
                        var delay = Task.Delay(GetConsumerProtocolHeartbeatDelay(transientFailureCount),
                            delayCancellation.Token);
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
                    Volatile.Write(ref _pendingAssignmentWake,
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                (bool Expired, IReadOnlyList<TopicPartition>? Lost) expiration = await TryExpireMaxPollIntervalAsync(cancellationToken).ConfigureAwait(false);
                if (expiration.Expired)
                {
                    // The application is between reads: its next read delivers the loss, before
                    // it rejoins. The expired poll generation keeps any other flow from rejoining.
                    Volatile.Write(ref _maxPollLossNotificationPending, 0);
                    if (expiration.Lost is { Count: > 0 })
                    {
                        RebalanceCallbacksQueued?.Invoke();
                    }

                    break;
                }

                // A foreground poll may have expired the member while this loop waited for _lock.
                if (_state != CoordinatorState.Stable)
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
                        throw new Errors.GroupException(
                            ErrorCode.CoordinatorNotAvailable,
                            "Coordinator was invalidated during heartbeat discovery")
                        {
                            GroupId = _options.GroupId
                        };
                    }
                }

                await SendConsumerGroupHeartbeatAsync(
                    heartbeatCoordinatorId,
                    isInitial: false,
                    discardIfMembershipChanged: true,
                    joinStateVersion,
                    cancellationToken).ConfigureAwait(false);
                transientFailureCount = 0;
                ClearHeartbeatErrorToReport();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && !IsMembershipFence(ex))
            {
                // A fence the coordinator already returned is still applied below.
                break;
            }
            catch (Exception ex)
            {
                LogHeartbeatFailure(ex, transientFailureCount, ref failingSince, ref failureWarned);

                Volatile.Write(ref _lastHeartbeatFailure, ex.Message);

                if (IsReportedHeartbeatError(ex))
                {
                    // The member keeps its epoch and assignment and retries on the heartbeat
                    // backoff; the next poll reports the failure. The retry re-sends the full
                    // request, subscription included.
                    ReportHeartbeatError((KafkaException)ex);
                    Interlocked.Increment(ref _heartbeatFullRequestPending);
                    transientFailureCount++;
                    continue;
                }

                if (ex is BrokerVersionException or AuthorizationException or AuthenticationException { IsRetriable: false })
                {
                    await StoreFatalHeartbeatExceptionAsync((KafkaException)ex).ConfigureAwait(false);
                    break;
                }

                if (TryKeepHeartbeating(ex, heartbeatCoordinatorId))
                {
                    // The failed request may still have reached the broker (#4162).
                    Interlocked.Increment(ref _heartbeatFullRequestPending);
                    transientFailureCount++;
                    continue;
                }

                if (ex is Errors.GroupException ge)
                {
                    switch (ge.ErrorCode)
                    {
                        case ErrorCode.FencedMemberEpoch:
                        case ErrorCode.UnknownMemberId:
                            // The next EnsureActiveGroup rejoins with MemberEpoch=0.
                            if (!await TryFenceFromHeartbeatAsync(
                                    joinStateVersion.Value,
                                    forgetMember: ge.ErrorCode == ErrorCode.UnknownMemberId).ConfigureAwait(false))
                            {
                                return;
                            }

                            // The owner's next read reports the loss, then rejoins.
                            RebalanceCallbacksQueued?.Invoke();
                            break;

                        case ErrorCode.UnreleasedInstanceId:
                        case ErrorCode.UnsupportedAssignor:
                        case ErrorCode.InvalidRegularExpression:
                            _state = CoordinatorState.Unjoined;
                            break;

                        case var c when IsRetriableCoordinatorError(c):
                            MarkCoordinatorUnknown();
                            break;

                        default:
                            await StoreFatalHeartbeatExceptionAsync(ge).ConfigureAwait(false);
                            break;
                    }

                    break;
                }

                // The session is lost, or the failure is not one this loop understands. Force
                // FindCoordinator and a rejoin on the next foreground group operation.
                MarkCoordinatorUnknown();
                break;
            }
        }
    }

    /// <summary>
    /// Decides whether the heartbeat loop survives <paramref name="exception"/>. A coordinator
    /// that is unreachable or moving is transient: the loop invalidates the coordinator it used,
    /// re-discovers it on its next pass and keeps the membership alive. Handing the rejoin to the
    /// next foreground poll instead would fence a member whose application is busy in a handler
    /// longer than the session timeout while the prefetch loop is parked on a full buffer.
    /// Once the local retry window has passed without a successful heartbeat, the foreground
    /// rejoin path takes over.
    /// </summary>
    private bool TryKeepHeartbeating(Exception exception, int heartbeatCoordinatorId)
    {
        bool transient = exception is Errors.GroupException groupException
            ? IsRetriableCoordinatorError(groupException.ErrorCode)
            : IsRetriableJoinFailure(exception);
        if (!transient)
        {
            return false;
        }

        // A foreground rejoin owns coordinator discovery once the member left Stable.
        if (_state != CoordinatorState.Stable)
        {
            return false;
        }

        TimeSpan sinceLastSuccess = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSuccessfulHeartbeatTimestamp));
        if (sinceLastSuccess >= TimeSpan.FromMilliseconds(_options.SessionTimeoutMs))
        {
            return false;
        }

        // Invalidate only the coordinator this heartbeat used, never one a concurrent commit
        // or offset fetch just discovered. Membership state is untouched.
        if (_coordinatorId == heartbeatCoordinatorId)
        {
            _coordinatorId = -1;
        }

        return true;
    }

    private TimeSpan GetConsumerProtocolHeartbeatDelay(int transientFailureCount = 0)
    {
        var heartbeatDelay = TimeSpan.FromMilliseconds(Math.Max(_heartbeatIntervalMs, 1));
        if (transientFailureCount > 0)
        {
            var retryDelay = TimeSpan.FromMilliseconds(CalculateRequestRetryBackoff(transientFailureCount));
            if (retryDelay < heartbeatDelay)
            {
                heartbeatDelay = retryDelay;
            }
        }

        TimeSpan remaining = TimeSpan.FromMilliseconds(_options.MaxPollIntervalMs)
            - Stopwatch.GetElapsedTime(Volatile.Read(ref _lastPollTimestamp));

        if (remaining <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return remaining < heartbeatDelay ? remaining : heartbeatDelay;
    }

    private async ValueTask<(bool Expired, IReadOnlyList<TopicPartition>? Lost)> TryExpireMaxPollIntervalAsync(
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != CoordinatorState.Stable)
            {
                return default;
            }

            if (Volatile.Read(ref _foregroundPollActivityCount) != 0)
            {
                RefreshPollDeadline();
                return default;
            }

            long pollVersion = Volatile.Read(ref _pollVersion);
            long lastPollTimestamp = Volatile.Read(ref _lastPollTimestamp);
            if (Stopwatch.GetTimestamp() - lastPollTimestamp < _maxPollIntervalStopwatchTicks)
            {
                return default;
            }

            // Record the poll generation that expired. A prefetch loop may continue calling
            // EnsureActiveGroup, but only a new foreground poll increments this generation.
            Interlocked.Increment(ref _maxPollExpirationVersion);
            Volatile.Write(ref _maxPollExpiredAtPollVersion, pollVersion);
            IReadOnlyList<TopicPartition>? lost = ClearAssignment();
            // Queued under the state lock like a fence's loss, so it follows any callbacks
            // already queued and is delivered by the same ordered drain.
            if (lost is not null)
            {
                EnqueuePendingRebalanceCallback(new PendingRebalanceCallback
                {
                    Lost = lost,
                    Assignment = _assignedPartitions
                });
            }

            Volatile.Write(ref _maxPollLossNotificationPending, 1);
            _state = CoordinatorState.Unjoined;

            LogMaxPollIntervalExceeded(_options.MaxPollIntervalMs);
            await SendConsumerProtocolLeaveRequestAsync(
                ConsumerGroupMembershipOperation.Default,
                cancellationToken).ConfigureAwait(false);
            return (true, lost);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async ValueTask CompleteMaxPollExpirationAsync(IReadOnlyList<TopicPartition>? lost)
    {
        try
        {
            // The loss was queued behind earlier callbacks; the ordered drain delivers them all.
            if (lost is { Count: > 0 })
            {
                await InvokePendingRebalanceCallbacksAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _maxPollLossNotificationPending, 0);
        }
    }

    private ValueTask InvokePartitionsLostCoreAsync(
        IReadOnlyList<TopicPartition> lost,
        PendingRebalanceCallback progress,
        CancellationToken cancellationToken)
    {
        return InvokeRebalanceListenersAsync(
            "OnPartitionsLost",
            lost,
            static (listener, partitions, token) => listener.OnPartitionsLostAsync(partitions, token),
            static (listener, consumer, partitions, token) =>
                listener.OnPartitionsLostAsync(consumer, partitions, token),
            [],
            progress,
            assignedCallback: null,
            cancellationToken);
    }

    internal async ValueTask InvokePendingRebalanceCallbacksAsync(CancellationToken cancellationToken)
    {
        if (!HasQueuedRebalanceCallbacks() || IsInsideOwnRebalanceCallback())
        {
            return;
        }

        await _rebalanceListenerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await InvokePendingRebalanceCallbacksCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseForegroundRebalanceListenerLock();
        }
    }

    // Caller holds _rebalanceListenerLock, so it is the only drainer. An entry leaves the queue
    // only once every listener's callback has completed: a cancelled callback is delivered again
    // before the next assignment rather than dropped, and listeners that already completed it are
    // not called a second time.
    private async ValueTask InvokePendingRebalanceCallbacksCoreAsync(CancellationToken cancellationToken)
    {
        if (!HasQueuedRebalanceCallbacks())
        {
            return;
        }

        // The value reverts when this async method returns; tasks a listener starts inherit it,
        // so the scope is also deactivated. Allocated once per drain of a non-empty queue.
        var scope = new DrainScope(this);
        s_drainScope.Value = scope;
        try
        {
            while (_pendingRebalanceCallbacks.TryPeek(out PendingRebalanceCallback? pending))
            {
                ThrowIfCallbackDeliveryStopped(cancellationToken);
                if (Volatile.Read(ref _leaveInProgress) != 0)
                {
                    scope.MarkLeave();
                }

                if (pending.Lost is { } lost)
                {
                    await InvokePartitionsLostCoreAsync(lost, pending, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ConsumerHeartbeatResult deferred = pending.Deferred;
                    if (!pending.RevokedDelivered)
                    {
                        if (deferred.Revoked is { Count: > 0 } revoked)
                        {
                            // The internal revocation commit runs once, on whichever delivery reaches
                            // this entry first, before the public callback. Assignment sync waits for
                            // its completion, so the revoked partitions' stored offsets are still
                            // there to commit even when an earlier callback's cancellation delayed it.
                            if (deferred.RevocationCommitCompletion is { } commitCompletion &&
                                !pending.RevocationCommitStarted)
                            {
                                pending.RevocationCommitStarted = true;
                                try
                                {
                                    if (_onPartitionsRevokedAsync is not null)
                                    {
                                        await _onPartitionsRevokedAsync(revoked, cancellationToken).ConfigureAwait(false);
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    // Cancellation interrupted the commit: the next delivery runs it
                                    // again (the same offsets, so a commit that did reach the broker
                                    // is simply repeated), and sync keeps waiting until then.
                                    pending.RevocationCommitStarted = false;
                                    throw;
                                }
                                catch
                                {
                                    // Any other failure ends the attempt; the consumer's commit hook
                                    // logs its own failures, and retrying could repeat it forever.
                                    commitCompletion.TrySetResult(true);
                                    throw;
                                }

                                commitCompletion.TrySetResult(true);
                            }

                            await InvokePartitionsRevokedListenersAsync(revoked, pending, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        pending.RevokedDelivered = true;
                        pending.ListenersCompleted = 0;
                    }

                    if (deferred.Assigned is { Count: > 0 } assigned)
                    {
                        // The owner stages a seek or pause a listener makes on the consumer itself
                        // for these partitions, as the consumer-aware scope does, so the
                        // assignment sync that follows keeps it. Each listener call gets its own
                        // context (BeginAssignedCallback). Allocated once per delivery.
                        var assignedCallback = new AssignedCallbackInfo(
                            new HashSet<TopicPartition>(assigned),
                            pending.RevocationSequence,
                            pending.SubscriptionGeneration);
                        await InvokePartitionsAssignedListenersAsync(
                                assigned,
                                pending,
                                assignedCallback,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                // Only now may a heartbeat acknowledge the reconciled ownership; wake it to do so.
                Volatile.Write(ref pending.ReconciliationCompleted, 1);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _heartbeatReconciliation, null, pending), pending) &&
                    pending.DeliveredByRead)
                {
                    Volatile.Read(ref _pendingAssignmentWake).TrySetResult();
                }

                if (pending.RebalanceStarted >= 0)
                {
                    StandardTelemetryMetrics?.RebalanceCompleted(pending.RebalanceStarted);
                }
                // Delivered: the consumer may now synchronize this assignment.
                pending.Deferred.AssignmentCallbacksCompletion?.TrySetResult(true);

                // Count down only after the entry has left the queue.
                _pendingRebalanceCallbacks.TryDequeue(out _);
                if (Interlocked.Exchange(ref pending.PollVisibility, 2) == 1)
                {
                    Interlocked.Decrement(ref _pendingRebalanceCallbackCount);
                }

                // Its scope is invalidated, so revocations only it could predate are forgotten.
                PruneRevocationSequences();
            }
        }
        finally
        {
            scope.Deactivate();
        }
    }

    /// <summary>
    /// True when the calling flow is one of this coordinator's rebalance callbacks. Such a flow can
    /// run while the application reads, so it must not touch state that only the read owns.
    /// </summary>
    internal bool IsInsideRebalanceCallback => IsInsideOwnRebalanceCallback();

    private bool IsInsideOwnRebalanceCallback()
    {
        return s_drainScope.Value is { IsActive: true } scope && ReferenceEquals(scope.Coordinator, this);
    }

    /// <summary>
    /// True when the calling flow is inside this coordinator's OnPartitionsAssigned delivery and
    /// <paramref name="partition"/> is one of the partitions that callback announced, which the
    /// owner has not synchronized yet. <paramref name="revocationSequence"/> is the notification's
    /// revocation sequence (see <see cref="WasRevokedSince"/>). A volatile read when no assigned
    /// callback is running.
    /// </summary>
    internal bool TryGetAssignedCallbackRevocationSequence(TopicPartition partition, out long revocationSequence)
    {
        if (GetLiveAssignedCallback() is { } callback && callback.Partitions.Contains(partition))
        {
            revocationSequence = callback.RevocationSequence;
            return true;
        }

        revocationSequence = 0;
        return false;
    }

    /// <summary>
    /// The partitions announced by the OnPartitionsAssigned delivery the calling flow is inside, or
    /// null outside one and once its assignment was abandoned. The set is never mutated.
    /// </summary>
    internal HashSet<TopicPartition>? GetAssignedCallbackPartitions()
    {
        return GetLiveAssignedCallback()?.Partitions;
    }

    private AssignedCallbackContext? GetLiveAssignedCallback()
    {
        return Volatile.Read(ref _assignedCallbacksRunning) != 0
            && s_assignedCallback.Value is { IsActive: true } callback
            && ReferenceEquals(callback.Coordinator, this)
                ? callback
                : null;
    }

    /// <summary>
    /// The owner abandoned the assignment the running OnPartitionsAssigned callback announced (manual
    /// assignment or a subscription change, possibly from inside that callback): the callback's
    /// further seeks and pauses apply to the consumer directly instead of being staged for a sync
    /// that will not come.
    /// </summary>
    internal void EndAssignedCallbackStaging()
    {
        Interlocked.Increment(ref _subscriptionGeneration);
        Volatile.Read(ref _currentAssignedCallback)?.Deactivate();
    }

    /// <summary>
    /// Called by the owner once an abandon has made its decisions: revocations queued but not yet
    /// drained belong to the abandoned group assignment and will never be acknowledged, so their
    /// sequences are forgotten (pruned unless the partition was revoked again since). The
    /// revocations themselves stay queued for the sync that follows a later Subscribe. Per abandon,
    /// never per message.
    /// </summary>
    internal void ForgetQueuedRevocationSequences()
    {
        lock (_assignmentStateLock)
        {
            if (_enqueuedRevocationSequences.Count == 0)
            {
                return;
            }

            foreach (KeyValuePair<TopicPartition, long> queued in _enqueuedRevocationSequences)
            {
                PruneRevocationSequence(queued.Key, queued.Value);
            }

            _enqueuedRevocationSequences.Clear();
        }
    }

    /// <summary>
    /// The owner's current subscription generation, incremented by each subscription or
    /// assignment-mode change. Read it before reading the subscription and pass it to
    /// <see cref="EnsureActiveGroupAsync(StringSet, string?, int, CancellationToken)"/>.
    /// </summary>
    internal int SubscriptionGeneration => Volatile.Read(ref _subscriptionGeneration);

    /// <summary>The generation a notification published now would carry.</summary>
    private int CurrentPublicationSubscriptionGeneration()
    {
        int subscribed = _subscriptionState.Generation;
        return subscribed == Volatile.Read(ref _subscriptionGeneration)
            ? subscribed
            : OutdatedSubscriptionGeneration;
    }

    /// <summary>True while any OnPartitionsAssigned delivery runs; a cheap gate for the owner.</summary>
    internal bool IsDeliveringAssignedCallback => Volatile.Read(ref _assignedCallbacksRunning) != 0;

    private sealed class DrainScope(ConsumerCoordinator coordinator)
    {
        private int _active = 1;
        private int _leave;

        public ConsumerCoordinator Coordinator
        {
            get;
        } = coordinator;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        // Set once the drain delivers a callback while a leave is in progress; kept for the rest
        // of the drain, so a callback that outlives the leave is still known as the leave's.
        public bool IsLeave => Volatile.Read(ref _leave) != 0;

        public void MarkLeave()
        {
            Volatile.Write(ref _leave, 1);
        }

        public void Deactivate()
        {
            Volatile.Write(ref _active, 0);
        }
    }

    /// <summary>One OnPartitionsAssigned delivery; inactive for good once that callback returns.</summary>
    private sealed class AssignedCallbackContext(
        ConsumerCoordinator coordinator,
        HashSet<TopicPartition> partitions,
        long revocationSequence)
    {
        private int _active = 1;

        public ConsumerCoordinator Coordinator
        {
            get;
        } = coordinator;

        public HashSet<TopicPartition> Partitions
        {
            get;
        } = partitions;

        public long RevocationSequence
        {
            get;
        } = revocationSequence;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        public void Deactivate()
        {
            Volatile.Write(ref _active, 0);
        }
    }

    /// <summary>
    /// Reports a fence that preceded a failed join or a leave. The join's or leave's own outcome
    /// stays the caller's: once the caller cancels, anything still queued is reported before the
    /// next assignment instead.
    /// </summary>
    internal async ValueTask InvokePendingRebalanceCallbacksUnlessCancelledAsync(CancellationToken cancellationToken)
    {
        if (!HasQueuedRebalanceCallbacks())
        {
            return;
        }

        // The wait is bounded by the token even when a listener ignores it (close, disposal, a
        // failed join or a leave must not hang on one). An abandoned drain keeps its entry queued
        // and the listener lock until the running callback returns, then stops: its token is
        // cancelled. Its outcome is still observed.
        Task drain = InvokePendingRebalanceCallbacksAsync(cancellationToken).AsTask();
        try
        {
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!drain.IsCompleted)
            {
                _ = drain.ContinueWith(
                    static (task, state) =>
                        ((ConsumerCoordinator)state!).LogAbandonedRebalanceCallbacksFailed(task.Exception!),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Applies a fence observed by a request sent under join state
    /// <paramref name="joinStateVersion"/>. Caller holds <c>_lock</c>. Ignored when a foreground
    /// poll already expired or fenced the member, or when a later join (new or resumed) published
    /// since: the fence then answers a request that join's state has replaced.
    /// </summary>
    private void FenceMembershipIfCurrent(int joinStateVersion, bool forgetMember)
    {
        if (_state == CoordinatorState.Stable && _joinStateVersion == joinStateVersion)
        {
            FenceMembership(forgetMember);
        }
    }

    private static bool IsMembershipFence(Exception exception)
    {
        return exception is GroupException { ErrorCode: ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId };
    }

    /// <summary>
    /// Applies a fence the heartbeat loop observed, under the state lock so it cannot interleave
    /// with a foreground join or max-poll expiry. The coordinator has already answered, so a
    /// heartbeat stop does not discard it: the member stays fenced, its commits rejected and its
    /// partitions queued as lost, whatever the stop's owner does next. Nothing that holds the
    /// state lock waits for the heartbeat loop. Returns false only when the coordinator is disposed.
    /// </summary>
    private async ValueTask<bool> TryFenceFromHeartbeatAsync(int joinStateVersion, bool forgetMember)
    {
        try
        {
            await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            FenceMembershipIfCurrent(joinStateVersion, forgetMember);
        }
        finally
        {
            _lock.Release();
        }

        return true;
    }

    /// <summary>
    /// KIP-848 leave: sends ConsumerGroupHeartbeat with MemberEpoch=-1 for dynamic or permanently
    /// departing static members, or -2 for default static-member close so the broker keeps the
    /// assignment warm.
    /// </summary>
    private async ValueTask LeaveGroupConsumerProtocolAsync(
        ConsumerGroupMembershipOperation operation,
        CancellationToken cancellationToken,
        CancellationToken responseCancellationToken,
        CancellationToken callbackCancellationToken)
    {
        // Callbacks queued for the membership that is leaving (an assignment whose
        // OnPartitionsAssigned cancellation deferred, a loss) are delivered while it is still
        // current, in order, as they would have been without the cancellation. The heartbeat is
        // stopped first so it cannot publish a newer assignment behind them.
        await StopHeartbeatAsyncCore(cancellationToken).ConfigureAwait(false);
        await InvokePendingRebalanceCallbacksUnlessCancelledAsync(callbackCancellationToken).ConfigureAwait(false);

        await SendConsumerProtocolLeaveRequestAsync(operation, cancellationToken, responseCancellationToken)
            .ConfigureAwait(false);

        // The request is on the wire (or could not be sent), so the rest is local cleanup and no
        // longer gets the grace in cancellationToken: a foreground rejoin can hold the lock
        // across its network retries, and a close's leave stops waiting for it once close is
        // cancelled. Disposal then discards the member state. A free lock is still taken after
        // close was cancelled, so the usual case still resets the state.
        if (!_lock.Wait(0))
        {
            try
            {
                await _lock.WaitAsync(callbackCancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (responseCancellationToken.CanBeCanceled &&
                                                     callbackCancellationToken.IsCancellationRequested)
            {
                return;
            }
        }

        try
        {
            ResetMemberState();
        }
        finally
        {
            _lock.Release();
        }

        // A fence recorded while leaving is still reported.
        await InvokePendingRebalanceCallbacksUnlessCancelledAsync(callbackCancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SendConsumerProtocolLeaveRequestAsync(
        ConsumerGroupMembershipOperation operation,
        CancellationToken cancellationToken,
        CancellationToken responseCancellationToken = default)
    {
        KafkaRequestWriteContext? writeContext = null;
        try
        {
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
                _coordinatorId, _getCoordinationConnectionIndex(), cancellationToken)
                .ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new ConsumerGroupHeartbeatRequest
            {
                GroupId = _options.GroupId!,
                MemberId = _memberId!,
                MemberEpoch = operation == ConsumerGroupMembershipOperation.LeaveGroup ||
                              _options.GroupInstanceId is null
                    ? -1
                    : -2,
                InstanceId = _options.GroupInstanceId,
            };

            short version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.ConsumerGroupHeartbeat,
                ConsumerGroupHeartbeatRequest.LowestSupportedVersion,
                ConsumerGroupHeartbeatRequest.HighestSupportedVersion);

            ConsumerGroupHeartbeatResponse response;
            if (responseCancellationToken.CanBeCanceled && connection is KafkaConnection kafkaConnection)
            {
                // cancellationToken bounds getting the request onto the wire, to the end of the
                // frame write; after that only responseCancellationToken bounds the wait for the
                // answer, which the leave does not need to take effect.
                writeContext = new KafkaRequestWriteContext(responseCancellationToken);
                response = await kafkaConnection
                    .SendWithResponseCancellationAfterWriteAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                        request, version, TelemetryMetricCollector, writeContext, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // Only the pool's KafkaConnection can split the write and response tokens. Any
                // other IKafkaConnection (today only test doubles) bounds the whole send, write
                // included, by cancellationToken.
                response = await connection.SendWithClientTelemetryAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                    request, version, TelemetryMetricCollector, cancellationToken).ConfigureAwait(false);
            }

            if (response.ErrorCode == ErrorCode.GroupIdNotFound)
            {
                // A deleted group holds no membership to leave.
                LogLeftDeletedGroup(_options.GroupId!);
            }
            else if (response.ErrorCode != ErrorCode.None)
            {
                LogLeaveGroupFailed(response.ErrorCode);
            }
            else
            {
                LogSuccessfullyLeftGroup(_options.GroupId!);
            }
        }
        // The write is bounded by cancellationToken, so while it is still live a cancellation
        // here came from the response wait, after the leave was written.
        catch (OperationCanceledException) when (writeContext is { WriteStarted: true } &&
                                                 !cancellationToken.IsCancellationRequested &&
                                                 responseCancellationToken.IsCancellationRequested)
        {
            LogLeaveGroupSentWithoutResponse(_options.GroupId!);
        }
        catch (Exception ex)
        {
            LogLeaveGroupRequestFailed(ex);
        }
    }

    /// <summary>
    /// True when <see cref="LeaveGroupAsync(ConsumerGroupMembershipOperation, CancellationToken, CancellationToken)"/>
    /// would send a leave request: the member has joined and its coordinator is known.
    /// </summary>
    internal bool CanSendLeaveRequest =>
        Volatile.Read(ref _disposed) == 0
        && !string.IsNullOrEmpty(_options.GroupId)
        && !string.IsNullOrEmpty(_memberId)
        && _coordinatorId >= 0;

    /// <summary>
    /// Leaves the consumer group gracefully.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask LeaveGroupAsync(CancellationToken cancellationToken = default)
    {
        await LeaveGroupAsync(ConsumerGroupMembershipOperation.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="operation">How the member leaves.</param>
    /// <param name="cancellationToken">Bounds the whole leave, including getting the request onto the wire.</param>
    /// <param name="responseCancellationToken">
    /// When cancellable, also stops the wait for the response once the request has been written
    /// (the coordinator acts on a written leave whether or not its answer is awaited), and bounds
    /// delivering queued rebalance callbacks and the local state cleanup after the send.
    /// </param>
    internal async ValueTask LeaveGroupAsync(
        ConsumerGroupMembershipOperation operation,
        CancellationToken cancellationToken = default,
        CancellationToken responseCancellationToken = default)
    {
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "The group membership operation is invalid.");
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // An unsubscribe's leave still running finishes first, so the member is left once; it
        // usually leaves nothing for this one to do. Waited for only within this leave's budget.
        Task pendingLeave = Volatile.Read(ref _pendingLeave);
        if (!pendingLeave.IsCompleted)
        {
            try
            {
                await pendingLeave.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }

        // A close's leave (responseCancellationToken set) delivers queued rebalance callbacks
        // only until close is cancelled: after that, what is left of cancellationToken is the
        // grace for getting the leave onto the wire, and a callback delivered again would use it
        // up (or, when no leave can be sent, only delay close). They stay queued for disposal.
        CancellationToken callbackCancellationToken = responseCancellationToken.CanBeCanceled
            ? responseCancellationToken
            : cancellationToken;

        // Only leave if we're part of a group and the coordinator is known. A fence can have
        // taken the member id; its partitions are still reported lost.
        if (operation == ConsumerGroupMembershipOperation.RemainInGroup
            || string.IsNullOrEmpty(_options.GroupId)
            || string.IsNullOrEmpty(_memberId)
            || _coordinatorId < 0)
        {
            await InvokePendingRebalanceCallbacksUnlessCancelledAsync(callbackCancellationToken).ConfigureAwait(false);
            return;
        }

        await LeaveGroupConsumerProtocolAsync(
                operation,
                cancellationToken,
                responseCancellationToken,
                callbackCancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the heartbeat background task.
    /// </summary>
    public ValueTask StopHeartbeatAsync()
    {
        return StopHeartbeatAsyncCore(CancellationToken.None);
    }

    internal async ValueTask StopHeartbeatAsyncCore(CancellationToken cancellationToken)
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
                await task.WaitAsync(s_heartbeatStopTimeout, cancellationToken).ConfigureAwait(false);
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

        LogCoordinatorDisposing();

        // An unsubscribe's leave still running is cut short; it never throws.
        await _leaveCancellation.CancelAsync().ConfigureAwait(false);
        await Volatile.Read(ref _pendingLeave).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        await StopHeartbeatAsync().ConfigureAwait(false);

        // Rebalance callbacks the heartbeat stop interrupted (a fenced member's OnPartitionsLost,
        // say) are delivered before the locks go away. Entries leave the queue only once
        // delivered, so after a consumer close has drained there is nothing to repeat. Bounded
        // by the API timeout so a listener that never returns cannot hang disposal.
        if (HasQueuedRebalanceCallbacks())
        {
            using var drainTimeout = new CancellationTokenSource(_options.DefaultApiTimeoutMs);
            try
            {
                await InvokePendingRebalanceCallbacksUnlessCancelledAsync(drainTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A listener gave up its callback; disposal goes on.
            }
        }

        // A drain still running (its listener ignored the token) starts no further callback.
        // The listener lock it holds is never disposed.
        Volatile.Write(ref _callbackDeliveryClosed, 1);

        // Backstop: nothing starts a heartbeat once _disposed is set, but stop any that did.
        await StopHeartbeatAsync().ConfigureAwait(false);
        await _unresolvedRefresher.StopAsync().ConfigureAwait(false);

        // Revocation commits that will now never run must not hold up an assignment sync.
        foreach (PendingRebalanceCallback pending in _pendingRebalanceCallbacks)
        {
            pending.Deferred.RevocationCommitCompletion?.TrySetResult(true);
            pending.Deferred.AssignmentCallbacksCompletion?.TrySetResult(true);
        }

        _lock.Dispose();
        _commitLock.Dispose();
        _fetchLock.Dispose();
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Information, Message = "Joined group {GroupId} as member {MemberId} (generation {Generation})")]
    private partial void LogJoinedGroup(string groupId, string memberId, int generation);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Retriable coordinator error {ErrorCode}, will re-discover coordinator")]
    private partial void LogRetriableCoordinatorError(ErrorCode? errorCode);

    // The first refusal of a join is this Warning; its retries repeat at Debug, as above.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Another live member of group {GroupId} holds group.instance.id {GroupInstanceId}; retrying the join until the id is released or the rebalance timeout")]
    private partial void LogUnreleasedInstanceId(string groupId, string? groupInstanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator connection disposed, will re-discover coordinator")]
    private partial void LogCoordinatorConnectionDisposed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Coordinator {CoordinatorId} unreachable while joining group {GroupId}; re-discovering coordinator and retrying until the rebalance timeout")]
    private partial void LogCoordinatorUnreachableDuringJoin(Exception exception, int coordinatorId, string groupId);

    // The first failure of a join is the Warning above; an outage then repeats at Debug.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator {CoordinatorId} still unreachable while joining group {GroupId} (attempt {Attempt})")]
    private partial void LogCoordinatorStillUnreachableDuringJoin(Exception exception, int coordinatorId, string groupId, int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator not available (attempt {Attempt}/{MaxRetries}), retrying in {Delay}ms")]
    private partial void LogCoordinatorNotAvailableRetry(int attempt, int maxRetries, int delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Found coordinator {NodeId} for group {GroupId}")]
    private partial void LogFoundCoordinator(int nodeId, string groupId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rebalance callbacks abandoned at a timeout failed after the wait ended")]
    private partial void LogAbandonedRebalanceCallbacksFailed(Exception exception);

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Joining group {GroupId} failed: {Reason}")]
    private partial void LogJoinTopicAuthorizationFailed(string groupId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Heartbeat failed")]
    private partial void LogHeartbeatFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat failed with {ErrorCode} (attempt {Attempt}); re-discovering coordinator and retrying")]
    private partial void LogHeartbeatCoordinatorMoved(ErrorCode? errorCode, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Heartbeat still failing with {ErrorCode} after {Attempt} consecutive attempts over {ElapsedMs}ms; re-discovering coordinator and retrying")]
    private partial void LogHeartbeatCoordinatorStillMoving(ErrorCode? errorCode, int attempt, long elapsedMs);

    // A run of failures logs one Warning (above); its other failures repeat at Debug.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat still failing (attempt {Attempt}); re-discovering coordinator and retrying")]
    private partial void LogHeartbeatStillFailing(Exception exception, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maximum poll interval of {MaxPollIntervalMs}ms exceeded; leaving consumer group")]
    private partial void LogMaxPollIntervalExceeded(int maxPollIntervalMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LeaveGroup failed with error: {ErrorCode}")]
    private partial void LogLeaveGroupFailed(ErrorCode errorCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Group {GroupId} no longer exists; nothing to leave")]
    private partial void LogLeftDeletedGroup(string groupId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Successfully left group {GroupId}")]
    private partial void LogSuccessfullyLeftGroup(string groupId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sent the LeaveGroup request for group {GroupId}; stopped waiting for its response because close was cancelled")]
    private partial void LogLeaveGroupSentWithoutResponse(string groupId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send LeaveGroup request")]
    private partial void LogLeaveGroupRequestFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "EnsureActiveGroup: group={GroupId}, current state={State}")]
    private partial void LogEnsureActiveGroupStarted(string groupId, CoordinatorState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator state transition to {NewState}")]
    private partial void LogCoordinatorStateTransition(CoordinatorState newState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Rebalance listener {CallbackName}: {PartitionCount} partitions")]
    private partial void LogRebalanceListenerCall(string callbackName, int partitionCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat loop started with interval {IntervalMs}ms")]
    private partial void LogHeartbeatStarted(int intervalMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "CommitOffsets started for group {GroupId}")]
    private partial void LogCommitOffsetsStarted(string groupId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Coordinator disposing")]
    private partial void LogCoordinatorDisposing();

    [LoggerMessage(Level = LogLevel.Error, Message = "{CallbackName} rebalance listener callback threw an exception")]
    private partial void LogRebalanceListenerCallbackError(string callbackName, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ConsumerGroupHeartbeat: unknown topic ID {TopicId} in assignment, waiting for metadata to resolve it")]
    private partial void LogUnknownTopicIdInAssignment(Guid topicId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ConsumerGroupHeartbeat: topic ID {TopicId} in assignment is still unknown after {ElapsedMs}ms; its partitions are not consumed until metadata resolves it")]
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

    [LoggerMessage(Level = LogLevel.Information, Message = "ConsumerGroupHeartbeat: topic ID {TopicId} in assignment resolved to topic {TopicName} after {ElapsedMs}ms")]
    private partial void LogUnknownTopicIdResolvedAfterWarning(Guid topicId, string topicName, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ConsumerGroupHeartbeat: topic ID {TopicId} in assignment resolved to topic {TopicName} after {ElapsedMs}ms")]
    private partial void LogUnknownTopicIdResolvedQuickly(Guid topicId, string topicName, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ConsumerGroupHeartbeat: assignment updated, {AssignedCount} assigned, {RevokedCount} revoked")]
    private partial void LogConsumerProtocolAssignmentUpdate(int assignedCount, int revokedCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ConsumerGroupHeartbeat: member epoch updated to {MemberEpoch}")]
    private partial void LogMemberEpochUpdated(int memberEpoch);

    #endregion
}

/// <summary>
/// Consumer group coordinator state.
/// </summary>
public enum CoordinatorState
{
    Unjoined,
    Joining,
    Stable
}
