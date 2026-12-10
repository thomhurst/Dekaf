using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// The broker sends an assignment only when it changes. One naming a topic created after the last
/// metadata refresh used to drop that topic for good: the partition was never fetched. The
/// coordinator now publishes what it can resolve, refreshes metadata off the heartbeat path
/// (one refresh at a time, backing off while the topic stays unknown), and resolves the rest on a
/// later heartbeat.
/// </summary>
public sealed partial class ConsumerCoordinatorKip848Tests
{
    private static readonly Guid s_lateTopicId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Test]
    public async Task ConsumerProtocol_AssignmentTopicUnknownToMetadata_IsResolvedOnLaterHeartbeat()
    {
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int> heartbeats = SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            // The refresh the join starts finds the new topic, once the test lets it answer.
            _ => new ValueTask<MetadataResponse>(refreshResponse.Task),
            out Func<int> metadataRequests);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        // The test sends every later heartbeat itself.
        await coordinator.StopHeartbeatAsync();

        // The resolvable part is usable immediately; the rest stays pending.
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: true));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(metadataRequests()).IsEqualTo(1);

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();

        MetadataRequest request = _connection.ReceivedCalls()
            .SelectMany(static call => call.GetArguments()).OfType<MetadataRequest>().Single();
        await Assert.That(request.Topics!.Select(static topic => topic.TopicId.GetValueOrDefault()))
            .IsEquivalentTo([s_testTopicId, s_lateTopicId]);
        await Assert.That(request.Topics!.All(static topic => topic.Name is null)).IsTrue();

        // Resolved: steady heartbeats no longer refresh metadata.
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(metadataRequests()).IsEqualTo(1);
        await Assert.That(heartbeats()).IsEqualTo(3);
    }

    // Right after a topic is created, a refresh can still miss it (#4791). The next refresh must
    // start once its short backoff ends, and the heartbeat loop must apply what it finds, without
    // either waiting for the next heartbeat interval (60 s here, far beyond the test's wait).
    [Test]
    public async Task ConsumerProtocol_TopicMissingFromFirstRefresh_IsAppliedAfterSecondWithoutWaitingForHeartbeatInterval()
    {
        var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            count => ValueTask.FromResult(CreateLateTopicMetadata(includeLateTopic: count >= 2)),
            out Func<int> metadataRequests);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 10, retryBackoffMaxMs: 10),
            _connectionPool, _metadataManager);
        coordinator.AfterAssignmentPublishedForTest = () =>
        {
            if (!coordinator.HasUnresolvedAssignment)
            {
                resolved.TrySetResult();
            }
        };

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await resolved.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
        await Assert.That(metadataRequests()).IsEqualTo(2);
    }

    // The join delivers its listener callbacks after the heartbeat loop starts. A heartbeat that
    // retries the pending assignment meanwhile cannot take the listener lock and defers it; the
    // drain's release must wake the loop rather than leave it for the next interval (#4846).
    [Test]
    public async Task ConsumerProtocol_AssignmentDeferredBehindJoinListener_IsAppliedWithoutWaitingForHeartbeatInterval()
    {
        var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumerCoordinator? coordinator = null;
        var assignedCalls = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        // Holds the join's listener lock until a heartbeat has deferred an assignment behind it.
        // Later callbacks (the late topic's) return at once: nothing defers behind them.
        listener.OnPartitionsAssignedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref assignedCalls) == 1
                ? new ValueTask(WaitUntilAsync(() => coordinator!.HasDeferredHeartbeatAssignment))
                : ValueTask.CompletedTask);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            count => ValueTask.FromResult(CreateLateTopicMetadata(includeLateTopic: count >= 2)),
            out Func<int> metadataRequests);
        await using var created = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 10, retryBackoffMaxMs: 10,
                rebalanceListener: listener),
            _connectionPool, _metadataManager);
        coordinator = created;
        coordinator.AfterAssignmentPublishedForTest = () =>
        {
            if (!created.HasUnresolvedAssignment)
            {
                resolved.TrySetResult();
            }
        };

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await resolved.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
        await Assert.That(coordinator.HasDeferredHeartbeatAssignment).IsFalse();
        await Assert.That(metadataRequests()).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_RegexRefreshBeforeNextHeartbeat_RetainsNewlyResolvedAssignedTopic()
    {
        // Held until the heartbeat loop stops: a refresh that ends wakes the loop, whose heartbeat
        // would publish the name before the test looks.
        var loopStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            AfterLoopStops(loopStopped.Task, _ => CreateLateTopicMetadata(includeLateTopic: true)),
            out _, heartbeatVersion: 1);
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        _metadataManager.SetConsumerTopicProvider(coordinator.GetRegexMetadataTopics);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), ".*-topic", CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        loopStopped.SetResult();
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        // The ID lookup resolved late-topic, but the heartbeat has not published its name yet.
        await _metadataManager.RefreshMetadataAsync();
        MetadataRequest request = _connection.ReceivedCalls()
            .SelectMany(static call => call.GetArguments()).OfType<MetadataRequest>().Last();
        await Assert.That(request.Topics!.Select(static topic => topic.Name!))
            .IsEquivalentTo(["test-topic", "late-topic"]);

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
    }

    // Metadata can resolve one assigned topic while losing another, leaving the number of unknown
    // topics unchanged. The pending assignment must still be processed again; the topic it had
    // already resolved keeps its partitions.
    [Test]
    public async Task ConsumerProtocol_UnknownTopicsSwappedAtSameCount_IsProcessedAgain()
    {
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => new ValueTask<MetadataResponse>(refreshResponse.Task),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);

        // The late topic resolves while test-topic disappears: still one unknown topic.
        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: true, includeTestTopic: false));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();
    }

    // A full refresh that briefly leaves out a topic the pending assignment already resolved must
    // not revoke partitions the broker still assigns.
    [Test]
    public async Task ConsumerProtocol_ResolvedTopicMissingFromLaterMetadata_KeepsItsPartitions()
    {
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => new ValueTask<MetadataResponse>(refreshResponse.Task),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);

        // Metadata changes and knows neither topic.
        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: false, includeTestTopic: false));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();
    }

    // A resolved topic deleted and recreated under the same name gets a new topic ID. The cached
    // name must not keep translating the old ID: fetches would use the replacement topic's ID, a
    // topic the broker never assigned to this member.
    [Test]
    public async Task ConsumerProtocol_ResolvedTopicRecreatedWithNewId_DropsItsPartitions()
    {
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => new ValueTask<MetadataResponse>(refreshResponse.Task),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);

        // "test-topic" now names a different topic ID; the late topic is still unknown.
        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: false, testTopicId: Guid.NewGuid()));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEmpty();
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();
    }

    // A refresh that fails for a resolved topic (UNKNOWN_TOPIC_OR_PARTITION) returns its name with
    // an empty topic ID. That is no evidence of a replacement topic: the partitions stay.
    [Test]
    public async Task ConsumerProtocol_ResolvedTopicReturnedWithEmptyId_KeepsItsPartitions()
    {
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => new ValueTask<MetadataResponse>(refreshResponse.Task),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);

        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: false, testTopicId: Guid.Empty));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();
    }

    // A slow refresh (busy refresh lock, a broker at its request timeout) must neither hold back
    // the assignment the heartbeat received, revocations included, nor the heartbeats after it.
    [Test]
    public async Task ConsumerProtocol_UnresolvedAssignment_SlowRefreshDoesNotDelayHeartbeats()
    {
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int> heartbeats = SetupUnresolvedTopicCluster(
            count => count switch
            {
                1 => LateTopicBeat(CreateAssignment(s_testTopicId, 0, 1)),
                // Revokes test-topic-1 and adds a partition of the new topic.
                2 => LateTopicBeat(CreateLateAssignment()),
                _ => LateTopicBeat(null)
            },
            _ =>
            {
                refreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(refreshResponse.Task);
            },
            out Func<int> metadataRequests);
        // A long backoff keeps the request the heartbeats queue from starting during the test.
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 60_000, retryBackoffMaxMs: 60_000),
            _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The revocation is published at once, while the refresh hangs.
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);

        // Heartbeats go on, and start no second refresh.
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await Assert.That(heartbeats()).IsEqualTo(4);
        await Assert.That(metadataRequests()).IsEqualTo(1);
        await Assert.That(coordinator.UnresolvedAssignmentRefreshTask.IsCompleted).IsFalse();
        await Assert.That(coordinator.HasQueuedUnresolvedRefresh).IsTrue();

        refreshResponse.SetResult(CreateLateTopicMetadata(includeLateTopic: true));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.Assignment).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), new TopicPartition("late-topic", 0)]);
        // Resolved: the request queued behind the slow refresh goes too, or its backoff timer
        // would send a Metadata request after recovery finished.
        await Assert.That(coordinator.HasQueuedUnresolvedRefresh).IsFalse();
        await Assert.That(metadataRequests()).IsEqualTo(1);
    }

    // A topic ID that never resolves (a deleted topic, say) must not cost a Metadata request per
    // heartbeat; a new assignment starts over without the backoff.
    [Test]
    public async Task ConsumerProtocol_UnresolvedAssignment_BacksOffRefreshesUntilAssignmentChanges()
    {
        var loopStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count is 1 or 4 ? CreateLateAssignment() : null),
            // Held until the heartbeat loop stops, so it cannot wake and take a scripted heartbeat.
            AfterLoopStops(loopStopped.Task, _ => CreateLateTopicMetadata(includeLateTopic: false)),
            out Func<int> metadataRequests);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 60_000, retryBackoffMaxMs: 60_000),
            _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        loopStopped.SetResult();
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(metadataRequests()).IsEqualTo(1);

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(metadataRequests()).IsEqualTo(1);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        // The broker sends a new assignment: its refreshes start without the previous backoff.
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(metadataRequests()).IsEqualTo(2);
    }

    // A new assignment that arrives while the previous one's refresh is still running must get a
    // refresh of its own as soon as that one ends, not inherit the backoff the old one applies.
    [Test]
    public async Task ConsumerProtocol_NewAssignmentDuringRefresh_RefreshesWithoutInheritedBackoff()
    {
        var firstRefresh = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count is 1 or 2 ? CreateLateAssignment() : null),
            count =>
            {
                if (count != 1)
                {
                    return ValueTask.FromResult(CreateLateTopicMetadata(includeLateTopic: false));
                }

                refreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(firstRefresh.Task);
            },
            out Func<int> metadataRequests);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 60_000, retryBackoffMaxMs: 60_000),
            _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // A new assignment arrives while the first refresh hangs.
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await Assert.That(metadataRequests()).IsEqualTo(1);

        firstRefresh.SetResult(CreateLateTopicMetadata(includeLateTopic: false));
        await WaitForRefreshesAsync(coordinator);

        await Assert.That(metadataRequests()).IsEqualTo(2);
    }

    // A fence ends the membership the pending assignment belonged to. A rejoin answered without
    // an assignment must not publish partitions the new membership was never given.
    [Test]
    [Arguments(ErrorCode.FencedMemberEpoch)]
    [Arguments(ErrorCode.UnknownMemberId)]
    public async Task ConsumerProtocol_FencedWhileUnresolved_RejoinDoesNotReuseStaleAssignment(ErrorCode errorCode)
    {
        var loopStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => count switch
            {
                1 => LateTopicBeat(CreateLateAssignment()),
                2 => Error(errorCode),
                _ => LateTopicBeat(null)
            },
            // Held until the heartbeat loop stops, so it cannot wake and take the scripted fence.
            AfterLoopStops(loopStopped.Task, _ => CreateLateTopicMetadata(includeLateTopic: false)),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        loopStopped.SetResult();
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        await RunHeartbeatLoopUntilItStopsAsync(coordinator);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();

        // Metadata now knows the late topic, which the stale assignment would resolve to.
        _metadataManager.Metadata.Update(CreateLateTopicMetadata(includeLateTopic: true));
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.Assignment.Count).IsEqualTo(0);
    }

    /// <summary>
    /// Answers each Metadata request once <paramref name="loopStopped"/> completes.
    /// </summary>
    private static Func<int, ValueTask<MetadataResponse>> AfterLoopStops(
        Task loopStopped, Func<int, MetadataResponse> response)
    {
        return async count =>
        {
            await loopStopped;
            return response(count);
        };
    }

    /// <summary>
    /// Waits until <paramref name="condition"/> holds; throws after 30 seconds.
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    /// <summary>
    /// Waits for the latest refresh and any follow-up it started as it ended.
    /// </summary>
    private static async Task WaitForRefreshesAsync(ConsumerCoordinator coordinator)
    {
        Task task;
        while (!(task = coordinator.UnresolvedAssignmentRefreshTask).IsCompleted)
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// Scripts heartbeat and metadata answers; returns a reader of the heartbeat count.
    /// </summary>
    private Func<int> SetupUnresolvedTopicCluster(
        Func<int, ValueTask<ConsumerGroupHeartbeatResponse>> heartbeat,
        Func<int, ValueTask<MetadataResponse>> metadata,
        out Func<int> metadataRequests,
        short heartbeatVersion = 0)
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        int metadataCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => heartbeat(Interlocked.Increment(ref heartbeatCount)));
        _connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => metadata(Interlocked.Increment(ref metadataCount)));
        _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(ApiKey.Metadata, 12, 12),
                    new ApiVersion(ApiKey.FindCoordinator, 4, 5),
                    new ApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, heartbeatVersion)
                ]
            }));
        metadataRequests = () => Volatile.Read(ref metadataCount);
        return () => Volatile.Read(ref heartbeatCount);
    }

    private static ValueTask<ConsumerGroupHeartbeatResponse> LateTopicBeat(ConsumerGroupHeartbeatAssignment? assignment)
    {
        return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 1,
            HeartbeatIntervalMs = 60_000,
            Assignment = assignment
        });
    }

    private static ConsumerGroupHeartbeatAssignment CreateLateAssignment()
    {
        return new()
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions { TopicId = s_testTopicId, Partitions = [0] },
                new ConsumerGroupHeartbeatTopicPartitions { TopicId = s_lateTopicId, Partitions = [0] }
            ],
            PendingTopicPartitions = []
        };
    }

    private static MetadataResponse CreateLateTopicMetadata(
        bool includeLateTopic, bool includeTestTopic = true, Guid? testTopicId = null)
    {
        List<TopicMetadata> topics = [];
        if (includeTestTopic)
        {
            topics.Add(CreateTopic("test-topic", testTopicId ?? s_testTopicId));
        }

        if (includeLateTopic)
        {
            topics.Add(CreateTopic("late-topic", s_lateTopicId));
        }

        return new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics = topics
        };

        static TopicMetadata CreateTopic(string name, Guid topicId)
        {
            return new()
            {
                Name = name,
                TopicId = topicId,
                ErrorCode = ErrorCode.None,
                Partitions =
                [
                    new PartitionMetadata
                    {
                        PartitionIndex = 0,
                        LeaderId = 0,
                        ErrorCode = ErrorCode.None,
                        ReplicaNodes = [0],
                        IsrNodes = [0]
                    },
                        new PartitionMetadata
                        {
                            PartitionIndex = 1,
                            LeaderId = 0,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        }
                ]
            };
        }
    }
}
