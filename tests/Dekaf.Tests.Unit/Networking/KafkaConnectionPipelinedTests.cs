using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks.Sources;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// Tests for KafkaConnection.SendPipelinedAsync to verify the pipelined send
/// refactoring preserves behavior while enabling pipelining.
/// </summary>
public sealed class KafkaConnectionPipelinedTests
{
    [Test]
    [NotInParallel]
    [Timeout(10_000)]
    public async Task DisposeAsync_DelayedPendingAwait_DoesNotResetSourceEarly(
        CancellationToken cancellationToken)
    {
        var drainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        KafkaConnection.PendingRequestDrainStartedTestHook = () =>
        {
            drainStarted.TrySetResult();
            releaseDrain.Task.GetAwaiter().GetResult();
        };

        var connection = new KafkaConnection("localhost", 9092);
        const int CorrelationId = 42;
        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        ValueTask<PooledResponseBuffer> pendingTask = request.AsValueTask();
        AddPendingRequest(connection, CorrelationId, request);

        try
        {
            var disposeTask = Task.Run(async () => await connection.DisposeAsync(), CancellationToken.None);
            await drainStarted.Task.WaitAsync(cancellationToken);

            bool removed = false;
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            {
                try
                {
                    await pendingTask.ConfigureAwait(false);
                }
                finally
                {
                    removed = TryRemovePendingRequest(connection, CorrelationId);
                }
            });

            await Assert.That(removed).IsTrue();
            releaseDrain.TrySetResult();
            await disposeTask.WaitAsync(cancellationToken);
        }
        finally
        {
            releaseDrain.TrySetResult();
            KafkaConnection.PendingRequestDrainStartedTestHook = null;
            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task SendPipelinedAsync_DisposedConnection_ThrowsObjectDisposedException()
    {
        var connection = new KafkaConnection("localhost", 9092);
        await connection.DisposeAsync();

        Func<Task<MetadataResponse?>> act = async () => await connection.SendPipelinedAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12);

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task SendPipelinedAsync_NotConnected_ThrowsInvalidOperationException()
    {
        var connection = new KafkaConnection("localhost", 9092);

        Func<Task<MetadataResponse?>> act = async () => await connection.SendPipelinedAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12);

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SendAsync_AfterRefactor_NotConnected_ThrowsInvalidOperationException()
    {
        // Verify existing SendAsync still works after the refactor to use AwaitAndParseResponseAsync
        var connection = new KafkaConnection("localhost", 9092);

        Func<Task<MetadataResponse?>> act = async () => await connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12);

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SendAsync_AfterRefactor_Disposed_ThrowsObjectDisposedException()
    {
        var connection = new KafkaConnection("localhost", 9092);
        await connection.DisposeAsync();

        Func<Task<MetadataResponse?>> act = async () => await connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12);

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task PendingRequests_RemoveReleasesReservedSlot()
    {
        var connection = new KafkaConnection("localhost", 9092);
        int capacity = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 5).PendingRequests;

        for (int i = 0; i < capacity; i++)
        {
            await ReservePendingRequestSlotAsync(connection);
            var request = new PooledPendingRequest();
            request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
            AddPendingRequest(connection, i + 1, request);
        }

        Task waitingForSlot = ReservePendingRequestSlotAsync(connection).AsTask();
        await Task.Delay(50);
        await Assert.That(waitingForSlot.IsCompleted).IsFalse();

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await waitingForSlot.WaitAsync(TimeSpan.FromSeconds(1));
        ReleasePendingRequestSlot(connection);

        for (int correlationId = 2; correlationId <= capacity; correlationId++)
        {
            await Assert.That(TryRemovePendingRequest(connection, correlationId)).IsTrue();
        }

        await connection.DisposeAsync();
    }

    [Test]
    public async Task PendingRequests_AddSkipsCorrelationIdWhoseSlotIsTaken()
    {
        var connection = new KafkaConnection("localhost", 9092);
        int next = GetPrivateField<int>(connection, "_nextCorrelationId") + 1;

        // A long-lived request (a long-poll fetch, say) holds the slot of the next ID.
        await ReservePendingRequestSlotAsync(connection);
        var longLived = new PooledPendingRequest();
        longLived.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, next + PendingRequestTableSize(connection), longLived);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        int correlationId = AddPendingRequest(connection, request);

        await Assert.That(correlationId).IsEqualTo(next + 1);
        await Assert.That(GetPendingRequest(connection, correlationId)).IsSameReferenceAs(request);
        await Assert.That(GetPendingRequest(connection, next + PendingRequestTableSize(connection))).IsSameReferenceAs(longLived);
        await Assert.That(GetPendingRequest(connection, next)).IsNull();

        await Assert.That(TryRemovePendingRequest(connection, correlationId)).IsTrue();
        await Assert.That(TryRemovePendingRequest(connection, next + PendingRequestTableSize(connection))).IsTrue();
        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
        await connection.DisposeAsync();
    }

    [Test]
    public async Task PendingRequests_StaleRemoval_DoesNotRemoveReusedRequestInSameSlot()
    {
        var connection = new KafkaConnection("localhost", 9092);
        int tableSize = PendingRequestTableSize(connection);
        var request = new PooledPendingRequest();

        await ReservePendingRequestSlotAsync(connection);
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, 7, request);
        await Assert.That(TryRemovePendingRequest(connection, 7)).IsTrue();

        // The pooled instance is reused for a request whose ID maps to the same slot.
        request.Reset();
        await ReservePendingRequestSlotAsync(connection);
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, 7 + tableSize, request);

        // A late owner of the first registration must neither find nor remove the second.
        await Assert.That(TryRemovePendingRequest(connection, 7)).IsFalse();
        await Assert.That(GetPendingRequest(connection, 7)).IsNull();
        await Assert.That(GetPendingRequest(connection, 7 + tableSize)).IsSameReferenceAs(request);
        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(1);

        await Assert.That(TryRemovePendingRequest(connection, 7 + tableSize)).IsTrue();
        await Assert.That(TryRemovePendingRequest(connection, 7 + tableSize)).IsFalse();
        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
        await connection.DisposeAsync();
    }

    [Test]
    public async Task CorrelationIds_AreSeededPerConnectionFromSeparateEpochs()
    {
        var first = new KafkaConnection("localhost", 9092);
        var second = new KafkaConnection("localhost", 9092);

        int firstSeed = GetPrivateField<int>(first, "_nextCorrelationId");
        int secondSeed = GetPrivateField<int>(second, "_nextCorrelationId");

        // Other tests create connections concurrently, so only the spacing is fixed.
        await Assert.That(unchecked(secondSeed - firstSeed) % (1 << 20)).IsEqualTo(0);
        await Assert.That(secondSeed).IsNotEqualTo(firstSeed);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Test]
    [Timeout(30_000)]
    public async Task PendingRequests_ConcurrentReserveAndRelease_NeverExceedsCapacityOrLosesWakeups(
        CancellationToken cancellationToken)
    {
        var connection = new KafkaConnection("localhost", 9092);
        int capacity = GetPrivateField<int>(connection, "_maxPendingRequests");
        int workers = capacity * 3;
        const int Iterations = 200;
        int maxObserved = 0;

        try
        {
            var tasks = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                tasks[w] = Task.Run(async () =>
                {
                    var request = new PooledPendingRequest();
                    for (int i = 0; i < Iterations; i++)
                    {
                        await ReserveCancellablePendingRequestSlotAsync(connection, cancellationToken);
                        int correlationId = 0;
                        bool registered = false;
                        bool removed;
                        try
                        {
                            int count = GetPrivateField<int>(connection, "_pendingRequestCount");
                            InterlockedMax(ref maxObserved, count);

                            request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
                            correlationId = AddPendingRequest(connection, request);
                            registered = true;
                            if (GetPendingRequest(connection, correlationId) != request)
                            {
                                throw new InvalidOperationException($"Request {correlationId} is not registered.");
                            }

                            if (i % 7 == 0)
                            {
                                await Task.Yield();
                            }
                        }
                        finally
                        {
                            // Release this iteration's reservation even when a check fails, so
                            // disposal cannot wait on a slot that no other worker can free.
                            if (registered)
                            {
                                removed = TryRemovePendingRequest(connection, correlationId);
                            }
                            else
                            {
                                ReleasePendingRequestSlot(connection);
                                removed = true;
                            }
                        }

                        if (!removed)
                        {
                            throw new InvalidOperationException($"Request {correlationId} was removed by another owner.");
                        }

                        request.Reset();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(tasks).WaitAsync(cancellationToken);

            await Assert.That(maxObserved).IsLessThanOrEqualTo(capacity);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(0);
            PooledPendingRequest?[] table = GetPrivateField<PooledPendingRequest?[]>(connection, "_pendingRequestTable");
            await Assert.That(table.All(static slot => slot is null)).IsTrue();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task PendingRequests_BurstOfReleases_QueuesNoMoreWakeupsThanWaiters(
        CancellationToken cancellationToken)
    {
        var connection = new KafkaConnection("localhost", 9092);
        int capacity = GetPrivateField<int>(connection, "_maxPendingRequests");
        SemaphoreSlim waiterSemaphore = GetPrivateField<SemaphoreSlim>(connection, "_pendingRequestSlotWaiters");

        using var waiterCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int held = 0;
        Task? waiter = null;
        try
        {
            for (int i = 0; i < capacity; i++)
            {
                await ReservePendingRequestSlotAsync(connection);
                held++;
            }

            waiter = ReserveCancellablePendingRequestSlotAsync(connection, waiterCts.Token).AsTask();
            await Assert.That(waiter.IsCompleted).IsFalse();
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(1);

            // Every reservation completes while the one waiter is still registered.
            for (int i = 0; i < capacity; i++)
            {
                ReleasePendingRequestSlot(connection);
                held--;
            }

            await waiter.WaitAsync(cancellationToken);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(1);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(0);
            await Assert.That(waiterSemaphore.CurrentCount).IsLessThanOrEqualTo(1);
        }
        finally
        {
            // No registered request owns these reservations, so disposal cannot drain them.
            held += await CancelAndObserveReservationAsync(waiterCts, waiter);
            for (int i = 0; i < held; i++)
            {
                ReleasePendingRequestSlot(connection);
            }

            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task PendingRequests_SlowReservationWithCancelledToken_TakesNoFreeSlot()
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        bool reserved = true;
        try
        {
            // The caller cancelled after its fast-path check and a slot opened before the
            // slow path's first attempt: the reservation must observe the cancellation.
            try
            {
                await ReservePendingRequestSlotSlowAsync(connection, cancelled.Token);
            }
            catch (OperationCanceledException)
            {
                reserved = false;
            }

            int pending = GetPrivateField<int>(connection, "_pendingRequestCount");
            if (reserved)
            {
                // Release before asserting, so disposal never waits on the reservation.
                ReleasePendingRequestSlot(connection);
            }

            await Assert.That(reserved).IsFalse();
            await Assert.That(pending).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(0);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task PendingRequests_WaiterCancelledAtWakeup_LeavesTheSlotToAnotherWaiter(
        CancellationToken cancellationToken)
    {
        var connection = new KafkaConnection("localhost", 9092);
        int capacity = GetPrivateField<int>(connection, "_maxPendingRequests");
        const int Iterations = 100;
        int held = 0;
        Task? cancelledWaiter = null;
        Task? otherWaiter = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            for (int iteration = 0; iteration < Iterations; iteration++)
            {
                while (held < capacity)
                {
                    await ReservePendingRequestSlotAsync(connection);
                    held++;
                }

                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cancelledWaiter = ReserveCancellablePendingRequestSlotAsync(connection, cancel.Token).AsTask();
                otherWaiter = ReserveCancellablePendingRequestSlotAsync(connection, stop.Token).AsTask();
                await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(2);

                // The release wakes one waiter. Cancelling right behind it often lands after the
                // first waiter has consumed the wake-up but before it retries; that waiter must
                // pass the wake-up on rather than leave the other asleep beside the free slot.
                ReleasePendingRequestSlot(connection);
                held--;
                await cancel.CancelAsync();

                held += await CancelAndObserveReservationAsync(cancel, cancelledWaiter);
                cancelledWaiter = null;
                if (held == capacity)
                {
                    // The cancellable waiter took the slot first; free it for the other one.
                    ReleasePendingRequestSlot(connection);
                    held--;
                }

                await otherWaiter.WaitAsync(cancellationToken);
                otherWaiter = null;
                held++;
            }

            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(capacity);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount")).IsEqualTo(0);
        }
        finally
        {
            await stop.CancelAsync();
            held += await CancelAndObserveReservationAsync(stop, cancelledWaiter);
            held += await CancelAndObserveReservationAsync(stop, otherWaiter);
            for (int i = 0; i < held; i++)
            {
                ReleasePendingRequestSlot(connection);
            }

            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task PendingRequests_DisposeCancelsBlockedSlotWaiters()
    {
        var connection = new KafkaConnection("localhost", 9092);
        int capacity = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 5).PendingRequests;
        var pendingTasks = new Task<PooledResponseBuffer>[capacity];

        for (int i = 0; i < capacity; i++)
        {
            await ReservePendingRequestSlotAsync(connection);
            var request = new PooledPendingRequest();
            request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
            pendingTasks[i] = request.AsValueTask().AsTask();
            AddPendingRequest(connection, i + 1, request);
        }

        var waiters = new Task[capacity + 2];
        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i] = ReservePendingRequestSlotAsync(connection).AsTask();
        }

        await Assert.That(waiters.Any(static waiter => !waiter.IsCompleted)).IsTrue();

        var disposeTask = Task.Run(async () => await connection.DisposeAsync(), CancellationToken.None);

        foreach (Task waiter in waiters)
        {
            await Assert.That(async () => await waiter.WaitAsync(TimeSpan.FromSeconds(1)))
                .Throws<ObjectDisposedException>();
        }

        for (int i = 0; i < pendingTasks.Length; i++)
        {
            await Assert.That(async () => await pendingTasks[i].WaitAsync(TimeSpan.FromSeconds(1)))
                .Throws<ObjectDisposedException>();
            await Assert.That(TryRemovePendingRequest(connection, i + 1)).IsTrue();
        }

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task PendingRequests_ZeroOneTransitions_DoNotAbortReadSource()
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var stream = new ScriptedReadStream([], blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);

        AddPendingRequest(connection, correlationId: 1, request);
        await Assert.That(stream.IsDisposed).IsFalse();

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await Assert.That(stream.IsDisposed).IsFalse();

        await connection.DisposeAsync();
    }

    [Test]
    public async Task PendingRequests_OutstandingPastRequestTimeout_AbortsReadSource()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromHours(1) });
        using var stream = new ScriptedReadStream([], blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);

        AddPendingRequest(connection, correlationId: 1, request);
        SetPrivateField(connection, "_receiveTimeoutDeadlineTimestamp", 1L);
        InvokeReceiveTimeout(connection);

        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(1);
        await Assert.That(stream.IsDisposed).IsTrue();

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task ReceiveTimeout_StaleCallbackAfterRemoveAddCycle_DoesNotExpireLivePendingRequest()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromHours(1) });

        await ReservePendingRequestSlotAsync(connection);
        var first = new PooledPendingRequest();
        first.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, correlationId: 1, first);

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();

        await ReservePendingRequestSlotAsync(connection);
        var second = new PooledPendingRequest();
        second.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, correlationId: 2, second);
        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(1);

        // A timer callback racing the remove/add cycle must re-evaluate the stamped
        // deadline (an hour out), stay armed, and leave the live request untouched.
        InvokeReceiveTimeout(connection);

        await Assert.That(GetPrivateField<long>(connection, "_receiveTimeoutDeadlineTimestamp")).IsNotEqualTo(0);
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutArmed")).IsEqualTo(1);
        await Assert.That(TryRemovePendingRequest(connection, correlationId: 2)).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task ReceiveTimeout_ExpiresOnlyRequestsPastTheirDeadline()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromHours(1) });

        await ReservePendingRequestSlotAsync(connection);
        var expired = new PooledPendingRequest();
        expired.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> expiredTask = expired.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, expired);
        expired.ArmDeadline(deadlineTimestamp: 1, CancellationToken.None);

        await ReservePendingRequestSlotAsync(connection);
        var live = new PooledPendingRequest();
        live.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        AddPendingRequest(connection, correlationId: 2, live);
        long liveDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3600;
        live.ArmDeadline(liveDeadline, CancellationToken.None);

        InvokeReceiveTimeout(connection);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await expiredTask);
        await Assert.That(expired.TimedOut).IsTrue();
        await Assert.That(expired.DeadlineTimestamp).IsEqualTo(0);
        await Assert.That(live.TimedOut).IsFalse();
        await Assert.That(live.DeadlineTimestamp).IsEqualTo(liveDeadline);
        // A request timeout is not broker silence: the connection stays up and armed.
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutArmed")).IsEqualTo(1);

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await Assert.That(TryRemovePendingRequest(connection, correlationId: 2)).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReceiveTimeout_RearmsForEarliestRequestDeadline(CancellationToken cancellationToken)
    {
        // The receive deadline is an hour out; the timer must still wake for a request
        // deadline that falls before it.
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromHours(1) });

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);
        request.ArmDeadline(Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20, CancellationToken.None);

        InvokeReceiveTimeout(connection);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await requestTask.WaitAsync(cancellationToken));
        await Assert.That(request.TimedOut).IsTrue();
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task ReceiveTimeout_CallerCancellation_CancelsRequestWithConnectionDeadline()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromHours(1) });
        using var caller = new CancellationTokenSource();

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, caller.Token, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);
        request.ArmDeadline(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3600, caller.Token);

        await caller.CancelAsync();

        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await requestTask);
        await Assert.That(thrown!.CancellationToken).IsEqualTo(caller.Token);
        await Assert.That(request.TimedOut).IsFalse();

        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task GetRequestDeadlineTimestamp_InfiniteRequestTimeout_ArmsNoDeadline()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = Timeout.InfiniteTimeSpan });
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "GetRequestDeadlineTimestamp",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await Assert.That((long)method.Invoke(connection, [])!).IsEqualTo(0);
        await connection.DisposeAsync();
    }

    [Test]
    public async Task ReceiveLoop_TimeoutAbortedRead_FailsPendingRequestWithReceiveTimeout()
    {
        var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromMilliseconds(50) });
        using var stream = new ScriptedReadStream(
            [],
            blockAfterChunks: true,
            runContinuationsAsynchronously: false);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);
        await stream.ReadStarted.WaitAsync(TimeSpan.FromSeconds(1));
        SetPrivateField(connection, "_receiveTimeoutDeadlineTimestamp", 1L);
        InvokeReceiveTimeout(connection);

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await requestTask.WaitAsync(TimeSpan.FromSeconds(1)));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(exception.Message).Contains("Receive timeout");
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ReceiveLoop_ReceiveTimeout_LogsOnceAtWarning(
        bool responseMemoryAdmissionsEnabled,
        bool hasReceivedResponse)
    {
        var logger = new CapturingLogger<KafkaConnection>();
        var connection = new KafkaConnection(
            "localhost",
            9092,
            clientId: null,
            new ConnectionOptions { RequestTimeout = TimeSpan.FromMilliseconds(50) },
            logger,
            ResponseBufferPool.Default,
            responseMemoryAdmissionsEnabled: responseMemoryAdmissionsEnabled);
        using var stream = new ScriptedReadStream(
            [],
            blockAfterChunks: true,
            runContinuationsAsynchronously: false);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        // Before the first response the receive loop's generic handler logs at Debug, after it
        // at Error; the timeout must be logged once in both states.
        SetPrivateField(connection, "_hasReceivedResponse", hasReceivedResponse);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);
        await stream.ReadStarted.WaitAsync(TimeSpan.FromSeconds(1));
        SetPrivateField(connection, "_receiveTimeoutDeadlineTimestamp", 1L);
        InvokeReceiveTimeout(connection);

        await Assert.That(async () => await requestTask.WaitAsync(TimeSpan.FromSeconds(1)))
            .Throws<KafkaException>()
            .WithMessageContaining("Receive timeout");
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));

        // One receive timeout is one event: a single Warning, not a second Error from the
        // receive loop's generic failure handler.
        (LogLevel Level, string Message)[] failures = logger.Messages
            .Where(static entry => entry.Level >= LogLevel.Warning)
            .ToArray();
        await Assert.That(failures).Count().IsEqualTo(1);
        await Assert.That(failures[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(failures[0].Message).Contains("Receive timeout");
    }

    [Test]
    public async Task ReceiveLoop_DisposalAbortedRead_IgnoresStaleReceiveTimeout()
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var stream = new ScriptedReadStream([], blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);
        SetPrivateField(connection, "_receiveTimeoutExpired", 1);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);
        await stream.ReadStarted.WaitAsync(TimeSpan.FromSeconds(1));
        await receiveCts.CancelAsync();
        frameReader.Abort();

        await Assert.That(async () => await requestTask.WaitAsync(TimeSpan.FromSeconds(1)))
            .Throws<OperationCanceledException>()
            .WithMessageContaining("Connection closing");
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task ReceiveLoop_RemotePeerEof_FailsPendingRequestAndMarksDisposed()
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var stream = new ScriptedReadStream([]);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId: 1, request);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);

        KafkaException? exception = await Assert.That(async () => await requestTask.WaitAsync(TimeSpan.FromSeconds(1)))
            .Throws<KafkaException>()
            .WithMessageContaining("Connection closed by remote peer (EOF)");
        // A closed connection is a transport failure: every retry loop keys on IsRetriable.
        await Assert.That(exception!.IsRetriable).IsTrue();
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.NetworkException);
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(TryRemovePendingRequest(connection, correlationId: 1)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task PendingRequests_ConnectionTeardown_LetsInlineOwnersRemoveTheirEntries(
        bool dispose, CancellationToken cancellationToken)
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var stream = new ScriptedReadStream([]);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        SetPrivateField(connection, "_frameReader", frameReader);
        var inlineCompletions = new Task<(Exception Error, bool Removed)>[32];
        var ordinaryRequests = new Task<PooledResponseBuffer>[16];

        try
        {
            // Inline completions interleaved with ordinary waiters. Inline owners remove their
            // entries while the teardown scan is still running, as PooledPipelinedResponse does
            // on connection failure.
            for (int i = 0; i < inlineCompletions.Length + ordinaryRequests.Length; i++)
            {
                int correlationId = i;
                await ReservePendingRequestSlotAsync(connection);
                var request = new PooledPendingRequest();
                request.Initialize(responseHeaderVersion: 0, CancellationToken.None,
                    registerCancellation: false, runContinuationsAsynchronously: i >= inlineCompletions.Length);
                AddPendingRequest(connection, correlationId, request);

                if (i >= inlineCompletions.Length)
                {
                    ordinaryRequests[i - inlineCompletions.Length] = request.AsValueTask().AsTask();
                    continue;
                }

                var completion = new TaskCompletionSource<(Exception, bool)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                inlineCompletions[i] = completion.Task;
                System.Runtime.CompilerServices.ValueTaskAwaiter<PooledResponseBuffer> awaiter = request.AsValueTask().GetAwaiter();
                awaiter.UnsafeOnCompleted(() =>
                {
                    try
                    {
                        awaiter.GetResult().Dispose();
                        completion.TrySetException(new InvalidOperationException("Expected connection failure."));
                    }
                    catch (Exception error)
                    {
                        bool removed = TryRemovePendingRequest(connection, correlationId);
                        completion.TrySetResult((error, removed));
                    }
                });
            }

            Task teardown = dispose
                ? connection.DisposeAsync().AsTask()
                : StartReceiveLoop(connection, cancellationToken);

            foreach (Task<(Exception Error, bool Removed)> completion in inlineCompletions)
            {
                (Exception Error, bool Removed) result = await completion.WaitAsync(cancellationToken);
                await Assert.That(result.Removed).IsTrue();
                if (dispose)
                {
                    await Assert.That(result.Error).IsTypeOf<ObjectDisposedException>();
                }
                else
                {
                    await Assert.That(result.Error).IsTypeOf<KafkaException>();
                }
            }

            for (int i = 0; i < ordinaryRequests.Length; i++)
            {
                if (dispose)
                {
                    await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                        await ordinaryRequests[i].WaitAsync(cancellationToken));
                }
                else
                {
                    await Assert.ThrowsAsync<KafkaException>(async () =>
                        await ordinaryRequests[i].WaitAsync(cancellationToken));
                }

                await Assert.That(TryRemovePendingRequest(connection, i + inlineCompletions.Length)).IsTrue();
            }

            await teardown.WaitAsync(cancellationToken);
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
        }
        finally
        {
            for (int i = 0; i < inlineCompletions.Length + ordinaryRequests.Length; i++)
            {
                TryRemovePendingRequest(connection, i);
            }

            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task ReceiveLoop_DispatchesFrameToPendingRequest()
    {
        var connection = new KafkaConnection("localhost", 9092);
        int correlationId = 123;
        const int PayloadSize = 8; // correlation id + a v0 header-only body
        byte[] frame = ResponseFrameTestHelpers.BuildFrame(correlationId, PayloadSize);

        using var stream = new ScriptedReadStream([frame], blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        Task<PooledResponseBuffer> requestTask = request.AsValueTask().AsTask();
        AddPendingRequest(connection, correlationId, request);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);

        PooledResponseBuffer response = await requestTask.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(response.Length).IsEqualTo(PayloadSize - 4); // header (correlation id) sliced off
        response.Dispose();

        await receiveCts.CancelAsync();
        frameReader.Abort();
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(TryRemovePendingRequest(connection, correlationId)).IsTrue();
    }

    [Test]
    public async Task ReceiveLoop_InPlaceContinuation_ParsesBufferedFrameWithoutCopy()
    {
        var connection = new KafkaConnection("localhost", 9092);
        const int CorrelationId = 321;
        const int PayloadSize = 24;
        using var stream = new ScriptedReadStream(
            [ResponseFrameTestHelpers.BuildFrame(CorrelationId, PayloadSize)],
            blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        PooledPendingRequest request = CreateInlineRequest();
        var observed = new TaskCompletionSource<(bool IsPooled, byte[] Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisterObservingContinuation(request, parsesResponseInPlace: true, observed);
        AddPendingRequest(connection, CorrelationId, request);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);

        (bool isPooled, byte[] payload) = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(isPooled).IsFalse();
        await Assert.That(payload).IsEquivalentTo(ResponseFrameTestHelpers.BuildFrame(CorrelationId, PayloadSize)[8..]);

        await StopReceiveLoopAsync(receiveCts, frameReader, receiveTask);
        await Assert.That(TryRemovePendingRequest(connection, CorrelationId)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReceiveLoop_ResponseThatOutlivesDispatch_IsCopiedBeforeTheBufferIsReused(bool registerRetainingContinuation)
    {
        // The first response completes a request whose continuation is either not registered yet
        // (the response arrived before the sender awaited it) or keeps the buffer (Fetch). The
        // second response is received into the same receive-buffer bytes, so the first must
        // have been copied.
        var connection = new KafkaConnection("localhost", 9092);
        const int PayloadSize = 24;
        byte[] first = ResponseFrameTestHelpers.BuildFrame(correlationId: 1, PayloadSize);
        byte[] second = ResponseFrameTestHelpers.BuildFrame(correlationId: 2, PayloadSize);
        second.AsSpan(8).Fill(0xEE);
        using var stream = new ScriptedReadStream([first, second], blockAfterChunks: true);
        using ResponseFrameReader frameReader = CreateFrameReader(stream);
        using var receiveCts = new CancellationTokenSource();
        SetPrivateField(connection, "_frameReader", frameReader);

        await ReservePendingRequestSlotAsync(connection);
        PooledPendingRequest early = CreateInlineRequest();
        var earlyObserved = new TaskCompletionSource<(bool IsPooled, byte[] Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (registerRetainingContinuation)
        {
            RegisterObservingContinuation(early, parsesResponseInPlace: false, earlyObserved, consumeImmediately: false);
        }

        AddPendingRequest(connection, correlationId: 1, early);

        await ReservePendingRequestSlotAsync(connection);
        PooledPendingRequest next = CreateInlineRequest();
        var nextObserved = new TaskCompletionSource<(bool IsPooled, byte[] Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisterObservingContinuation(next, parsesResponseInPlace: true, nextObserved);
        AddPendingRequest(connection, correlationId: 2, next);

        Task receiveTask = StartReceiveLoop(connection, receiveCts.Token);
        (bool nextPooled, _) = await nextObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(nextPooled).IsFalse();

        PooledResponseBuffer earlyResponse = await early.AsValueTask();
        await Assert.That(earlyResponse.IsPooled).IsTrue();
        await Assert.That(earlyResponse.Data.ToArray()).IsEquivalentTo(first[8..]);
        earlyResponse.Dispose();

        await StopReceiveLoopAsync(receiveCts, frameReader, receiveTask);
    }

    private static PooledPendingRequest CreateInlineRequest()
    {
        var request = new PooledPendingRequest();
        request.Initialize(
            responseHeaderVersion: 0,
            CancellationToken.None,
            registerCancellation: false,
            runContinuationsAsynchronously: false);
        return request;
    }

    /// <summary>
    /// Registers a continuation the way the pipelined response does. When
    /// <paramref name="consumeImmediately"/> is false the continuation leaves the result for a
    /// later await, as a response that keeps its buffer would.
    /// </summary>
    private static void RegisterObservingContinuation(
        PooledPendingRequest request,
        bool parsesResponseInPlace,
        TaskCompletionSource<(bool IsPooled, byte[] Payload)> observed,
        bool consumeImmediately = true)
    {
        short version = request.Version;
        request.OnCompletedInline(
            _ =>
            {
                if (!consumeImmediately)
                {
                    return;
                }

                PooledResponseBuffer response = ((IValueTaskSource<PooledResponseBuffer>)request).GetResult(version);
                observed.SetResult((response.IsPooled, response.Data.ToArray()));
                response.Dispose();
            },
            request,
            parsesResponseInPlace);
    }

    private static async Task StopReceiveLoopAsync(
        CancellationTokenSource receiveCts,
        ResponseFrameReader frameReader,
        Task receiveTask)
    {
        await receiveCts.CancelAsync();
        frameReader.Abort();
        await receiveTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task SendPipelinedAsync_Cancellation_Throws()
    {
        var connection = new KafkaConnection("localhost", 9092);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Should throw either OperationCanceledException or InvalidOperationException
        // depending on which check runs first.
        Func<Task<MetadataResponse?>> act = async () => await connection.SendPipelinedAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12,
            cts.Token);

        await Assert.That(act).ThrowsException();
    }

    [Test]
    public async Task SendFireAndForgetAsync_StillWorks_AfterRefactor()
    {
        var connection = new KafkaConnection("localhost", 9092);

        Func<Task> act = async () => await connection.SendFireAndForgetAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = null },
            12);

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    private static ValueTask ReservePendingRequestSlotAsync(KafkaConnection connection)
    {
        return ReserveCancellablePendingRequestSlotAsync(connection, CancellationToken.None);
    }

    private static async ValueTask ReserveCancellablePendingRequestSlotAsync(
        KafkaConnection connection,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "ReservePendingRequestSlotAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var valueTask = (ValueTask)method.Invoke(connection, [cancellationToken])!;
        await valueTask;
    }

    private static async ValueTask ReservePendingRequestSlotSlowAsync(
        KafkaConnection connection,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "ReservePendingRequestSlotSlowAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var valueTask = (ValueTask)method.Invoke(connection, [cancellationToken])!;
        await valueTask;
    }

    /// <summary>
    /// Cancels a reservation that may still be waiting and returns 1 when it reserved a slot
    /// that the caller must release, 0 when it was cancelled or never started.
    /// </summary>
    private static async Task<int> CancelAndObserveReservationAsync(CancellationTokenSource cancel, Task? reservation)
    {
        if (reservation is null)
        {
            return 0;
        }

        await cancel.CancelAsync();
        try
        {
            await reservation;
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    private static void ReleasePendingRequestSlot(KafkaConnection connection)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "ReleasePendingRequestSlot",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(connection, []);
    }

    private static void AddPendingRequest(KafkaConnection connection, int correlationId, PooledPendingRequest request)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "TryAddPendingRequest",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        if (!(bool)method.Invoke(connection, [correlationId, request])!)
        {
            throw new InvalidOperationException($"The pending-request slot for correlation id {correlationId} is taken.");
        }
    }

    private static int AddPendingRequest(KafkaConnection connection, PooledPendingRequest request)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "AddPendingRequest",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (int)method.Invoke(connection, [request])!;
    }

    private static bool TryRemovePendingRequest(KafkaConnection connection, int correlationId)
    {
        MethodInfo method = typeof(KafkaConnection)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(static method => method.Name == "TryRemovePendingRequest"
                && method.GetParameters()[0].ParameterType == typeof(int));
        object?[] args = [correlationId, null];
        return (bool)method.Invoke(connection, args)!;
    }

    private static PooledPendingRequest? GetPendingRequest(KafkaConnection connection, int correlationId)
    {
        object?[] arguments = [correlationId, null];
        bool found = (bool)typeof(KafkaConnection)
            .GetMethod("TryGetPendingRequest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, arguments)!;
        if (!found)
        {
            return null;
        }

        object entry = arguments[1]!;
        return (PooledPendingRequest)entry.GetType().GetProperty("Request")!.GetValue(entry)!;
    }

    private static int PendingRequestTableSize(KafkaConnection connection)
    {
        return GetPrivateField<PooledPendingRequest?[]>(connection, "_pendingRequestTable").Length;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    private static Task StartReceiveLoop(KafkaConnection connection, CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "ReceiveLoopAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(connection, [cancellationToken])!;
    }

    private static void InvokeReceiveTimeout(KafkaConnection connection)
    {
        MethodInfo method = typeof(KafkaConnection).GetMethod(
            "OnReceiveTimeout",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(connection, []);
    }

    private static ResponseFrameReader CreateFrameReader(Stream stream)
    {
        return ResponseFrameTestHelpers.CreateReader(stream);
    }

    private static void SetPrivateField<T>(KafkaConnection connection, string name, T value)
    {
        FieldInfo field = typeof(KafkaConnection).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        field.SetValue(connection, value);
    }

    private static T GetPrivateField<T>(KafkaConnection connection, string name)
    {
        FieldInfo field = typeof(KafkaConnection).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (T)field.GetValue(connection)!;
    }
}
