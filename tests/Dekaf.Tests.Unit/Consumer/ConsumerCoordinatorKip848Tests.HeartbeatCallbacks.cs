using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Telemetry;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class ConsumerCoordinatorKip848Tests
{
    [Test]
    [Timeout(10_000)]
    public async Task ConsumerProtocol_HeartbeatRevocation_IsDeliveredByTheNextReadOnly(
        CancellationToken cancellationToken)
    {
        var script = new HeartbeatScript(this);
        (IRebalanceListener listener, List<string> calls) = CreateRecordingListener();
        await using ConsumerCoordinator coordinator = await JoinAsync(script, listener);
        calls.Clear();
        int queued = 0;
        SetQueuedNotification(coordinator, () => Interlocked.Increment(ref queued));

        // The heartbeat revokes p1 and asks the owner to wake its read; it runs no callback.
        script.Respond = (_, _) => Joined("member-1", 6, CreateAssignment(s_testTopicId, 0));
        await InvokeSteadyConsumerGroupHeartbeatOnlyAsync(coordinator);
        await Assert.That(calls).IsEmpty();
        await Assert.That(Volatile.Read(ref queued)).IsEqualTo(1);

        // Further heartbeats keep reporting the previous ownership until a read delivers it.
        await InvokeSteadyConsumerGroupHeartbeatOnlyAsync(coordinator);
        await Assert.That(calls).IsEmpty();
        ConsumerGroupHeartbeatRequest beforeRead;
        lock (script.Requests)
        {
            beforeRead = script.Requests[^1];
        }

        if (beforeRead.TopicPartitions is { } owned)
        {
            await Assert.That(owned.Single().Partitions).IsEquivalentTo([0, 1]);
        }

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await Assert.That(string.Join(" | ", calls)).IsEqualTo("revoked:test-topic-1");

        await InvokeSteadyConsumerGroupHeartbeatOnlyAsync(coordinator);
        ConsumerGroupHeartbeatRequest afterRead;
        lock (script.Requests)
        {
            afterRead = script.Requests[^1];
        }

        await Assert.That(afterRead.TopicPartitions!.Single().Partitions).IsEquivalentTo([0]);
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConsumerProtocol_ListenerCancellationInRead_SurfacesAndIsRetriedByTheNextRead(
        CancellationToken cancellationToken)
    {
        var script = new HeartbeatScript(this);
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        int failNextRevocation = 1;
        int revocations = 0;
        listener.OnPartitionsRevokedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref revocations);
                // Ordinary listener exceptions are logged and suppressed. Unexpected cancellation
                // escapes the listener wrapper and reaches the read that delivers the callback.
                return Interlocked.Exchange(ref failNextRevocation, 0) == 1
                    ? ValueTask.FromException(new OperationCanceledException("callback failed"))
                    : ValueTask.CompletedTask;
            });
        await using ConsumerCoordinator coordinator = await JoinAsync(script, listener);
        script.Respond = (_, _) => Joined("member-1", 6, CreateAssignment(s_testTopicId, 0));
        await InvokeSteadyConsumerGroupHeartbeatOnlyAsync(coordinator);

        await Assert.That(async () => await coordinator.EnsureActiveGroupAsync(
                new HashSet<string> { "test-topic" }, cancellationToken))
            .Throws<OperationCanceledException>();
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await Assert.That(Volatile.Read(ref revocations)).IsEqualTo(2);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", 0)]);
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConsumerProtocol_ReadCompletingAReconciliation_WakesTheHeartbeatToAcknowledgeIt(
        CancellationToken cancellationToken)
    {
        var script = new HeartbeatScript(this);
        (IRebalanceListener listener, List<string> calls) = CreateRecordingListener();
        await using ConsumerCoordinator coordinator = await JoinAsync(script, listener);
        calls.Clear();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stage = 0;
        script.Respond = (_, request) =>
        {
            if (Volatile.Read(ref stage) == 1 &&
                request.TopicPartitions is [{ Partitions: [0] }])
            {
                acknowledged.TrySetResult();
            }

            // The first heartbeat revokes p1; the broker sends the assignment only once.
            ConsumerGroupHeartbeatAssignment? assignment =
                Interlocked.CompareExchange(ref stage, 1, 0) == 0 ? CreateAssignment(s_testTopicId, 0) : null;
            return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 6,
                // Far longer than the test: only the read's wake can bring the next heartbeat.
                HeartbeatIntervalMs = 60_000,
                Assignment = assignment
            });
        };
        using var loopStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);
        Task loop = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, loopStop.Token);
        try
        {
            while (!HasQueuedCallbacks(coordinator))
            {
                await Task.Delay(1, cancellationToken);
            }

            await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
            await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(string.Join(" | ", calls)).IsEqualTo("revoked:test-topic-1");
        }
        finally
        {
            await loopStop.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static bool HasQueuedCallbacks(ConsumerCoordinator coordinator)
    {
        return (bool)typeof(ConsumerCoordinator)
            .GetMethod("HasQueuedRebalanceCallbacks", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(coordinator, null)!;
    }

    private static void SetQueuedNotification(ConsumerCoordinator coordinator, Action notification)
    {
        typeof(ConsumerCoordinator)
            .GetField("<RebalanceCallbacksQueued>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(coordinator, notification);
    }

    [Test]
    [Timeout(10_000)]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task ConsumerProtocol_BlockedRevocation_KeepsHeartbeatingWithPreviousOwnership(
        bool synchronous, bool newerTarget, CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var telemetry = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        string rebalancePrefix = StandardClientTelemetryMetrics.RebalancePrefix;
        telemetry.Subscribe([rebalancePrefix]);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var synchronousRelease = new ManualResetEventSlim();
        var duringCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Requests sent while the first revocation callback runs. Heartbeats are sequential and
        // the revocation starts only after its reconciliation is published, so each of these was
        // built against the blocked revocation's previous ownership.
        var duringRevocation = new ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        int count = 0;
        int revokedAtRequest = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsRevokedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.CompareExchange(ref revokedAtRequest, Volatile.Read(ref count), 0);
                revoked.TrySetResult();
                if (synchronous)
                {
                    synchronousRelease.Wait(cancellationToken);
                    return ValueTask.CompletedTask;
                }

                return new ValueTask(release.Task);
            });
        // Script each target on the state the requests show, not on request numbers: under load the
        // initial assignment's callbacks can still be running for several heartbeats, which then
        // report its previous (empty) ownership, and a target arriving meanwhile is deferred.
        int stage = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ConsumerGroupHeartbeatRequest request = call.Arg<ConsumerGroupHeartbeatRequest>();
                int current = Interlocked.Increment(ref count);
                int revokedAt = Volatile.Read(ref revokedAtRequest);
                if (revokedAt > 0 && current > revokedAt && !release.Task.IsCompleted)
                {
                    duringRevocation.Enqueue(request);
                    if (duringRevocation.Count >= 3)
                    {
                        duringCallback.TrySetResult();
                    }
                }

                if (release.Task.IsCompleted && request.TopicPartitions is [{ } topic] &&
                    topic.Partitions.Count == 1 && topic.Partitions[0] == (newerTarget ? 1 : 0))
                {
                    acknowledged.TrySetResult();
                }

                ConsumerGroupHeartbeatAssignment? assignment = null;
                if (stage == 0)
                {
                    stage = 1;
                    assignment = CreateAssignment(s_testTopicId, 0, 1);
                }
                else if (stage == 1 && request.TopicPartitions is [{ Partitions.Count: 2 }])
                {
                    // The initial assignment is acknowledged: revoke partition 1.
                    stage = 2;
                    assignment = CreateAssignment(s_testTopicId, 0);
                }
                else if (stage == 2 && newerTarget && revokedAt > 0 && !release.Task.IsCompleted)
                {
                    // A newer target arrives while the revocation is still blocked.
                    stage = 3;
                    assignment = CreateAssignment(s_testTopicId, 1);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = stage < 2 ? 1 : 2,
                    HeartbeatIntervalMs = 10,
                    // Only the first response carrying the change includes its assignment.
                    Assignment = assignment
                });
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(rebalanceListener: listener), _connectionPool, _metadataManager)
        {
            TelemetryMetricCollector = telemetry
        };
        var stopReading = new StrongBox<bool>();
        Task reader = Task.CompletedTask;
        try
        {
            await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
            // The application's consume loop: its reads deliver what the heartbeat queues, and a
            // blocked callback blocks only the read, never the heartbeat.
            reader = Task.Run(() => ReadUntilStoppedAsync(coordinator, stopReading, cancellationToken), cancellationToken);
            await revoked.Task.WaitAsync(cancellationToken);
            await duringCallback.Task.WaitAsync(cancellationToken);
            foreach (ConsumerGroupHeartbeatRequest request in duringRevocation.ToArray())
            {
                await Assert.That(request.MemberEpoch).IsEqualTo(2);
                // null also means unchanged: the last explicit set must still own both partitions.
                if (request.TopicPartitions is { } owned)
                {
                    await Assert.That(owned.Single().Partitions).IsEquivalentTo([0, 1]);
                }
            }

            release.TrySetResult();
            synchronousRelease.Set();
            await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(coordinator.Assignment).IsEquivalentTo([new TopicPartition("test-topic", newerTarget ? 1 : 0)]);
            // A heartbeat reports the new ownership as soon as the reconciliation completes, before
            // the read records the rebalance metric, so let the read finish first.
            stopReading.Value = true;
            await reader.WaitAsync(cancellationToken);
            IReadOnlyList<ClientTelemetryMetric> metrics = telemetry.Collect(new ClientTelemetrySubscription(
                Guid.NewGuid(), 1, 0, 1000, 10000, false, [rebalancePrefix])).Metrics;
            double average = metrics.Single(metric => metric.Name == rebalancePrefix + "avg").Value;
            double total = metrics.Single(metric => metric.Name == rebalancePrefix + "total").Value;
            await Assert.That(average).IsGreaterThan(0d);
            // Initial join, first revocation, and (when present) the deferred target each count once.
            await Assert.That(Math.Round(total / average)).IsEqualTo(newerTarget ? 3d : 2d);
            await listener.Received(newerTarget ? 2 : 1).OnPartitionsRevokedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            release.TrySetResult();
            synchronousRelease.Set();
            stopReading.Value = true;
            await reader.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Reads (delivers queued callbacks) the way a consume loop does, until stopped.</summary>
    private static async Task ReadUntilStoppedAsync(
        ConsumerCoordinator coordinator,
        StrongBox<bool> stop,
        CancellationToken cancellationToken)
    {
        var topics = new HashSet<string> { "test-topic" };
        while (!Volatile.Read(ref stop.Value))
        {
            await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
            await Task.Delay(1, cancellationToken);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConsumerProtocol_BlockedInitialAssignment_KeepsHeartbeating(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var assigned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeatDuringAssignment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsAssignedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                assigned.TrySetResult();
                return new ValueTask(release.Task);
            });
        int count = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref count) >= 4)
                {
                    heartbeatDuringAssignment.TrySetResult();
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 10,
                    Assignment = CreateAssignment(s_testTopicId, 0)
                });
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(rebalanceListener: listener), _connectionPool, _metadataManager);
        Task join = coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken).AsTask();
        try
        {
            await assigned.Task.WaitAsync(cancellationToken);
            await heartbeatDuringAssignment.Task.WaitAsync(cancellationToken);
            await Assert.That(join.IsCompleted).IsFalse();
        }
        finally
        {
            release.TrySetResult();
            await join;
        }
    }
}
