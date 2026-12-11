using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;
using Dekaf.Consumer;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Networking;

public class PooledPendingRequestTests
{
    [Test]
    public async Task TryGetResponseMemoryPool_RejectsCancelledVersion()
    {
        using var memoryPool = new FetchBufferMemoryPool(100);
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(
            responseHeaderVersion: 0,
            CancellationToken.None,
            responseMemoryPool: memoryPool);
        short version = request.Version;

        await Assert.That(request.TryGetResponseMemoryPool(version, out Dekaf.Protocol.IResponseMemoryPool? admittedPool)).IsTrue();
        await Assert.That(admittedPool).IsSameReferenceAs(memoryPool);

        request.TrySetCanceled();

        await Assert.That(request.TryGetResponseMemoryPool(version, out _)).IsFalse();
        pool.Return(request);
    }

    [Test]
    public async Task PoolReturn_ReleasesUntakenResponseMemoryReservation()
    {
        using var memoryPool = new FetchBufferMemoryPool(100);
        Dekaf.Protocol.IResponseMemoryReservation reservation = await memoryPool.ReserveAsync(40, CancellationToken.None);
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        var buffer = new PooledResponseBuffer(
            [0, 0, 0, 1, 10],
            length: 5,
            isPooled: false);

        await Assert.That(request.TryComplete(request.Version, buffer, reservation)).IsTrue();
        _ = await request.AsValueTask();
        await Assert.That(memoryPool.UsedBytes).IsEqualTo(40);

        pool.Return(request);

        await Assert.That(memoryPool.UsedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task TryComplete_ParseFailureReleasesResponseMemoryReservation()
    {
        using var memoryPool = new FetchBufferMemoryPool(100);
        Dekaf.Protocol.IResponseMemoryReservation reservation = await memoryPool.ReserveAsync(40, CancellationToken.None);
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        var invalidBuffer = new PooledResponseBuffer([0], length: 1, isPooled: false);

        await Assert.That(request.TryComplete(request.Version, invalidBuffer, reservation)).IsTrue();
        await Assert.That(async () => await request.AsValueTask()).Throws<Exception>();
        await Assert.That(memoryPool.UsedBytes).IsEqualTo(0);

        pool.Return(request);
    }

    [Test]
    public async Task Timeout_DuringAdmissionWait_IsDeferredAndResponseCompletes()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 1, CancellationToken.None);
        short version = request.Version;
        ValueTask<PooledResponseBuffer> response = request.AsValueTask();

        await Assert.That(request.TryBeginAdmissionWait(version)).IsTrue();
        await Assert.That(request.TryConsumeDeadline(1)).IsTrue();
        request.OnDeadlineExpired(version);
        await Assert.That(response.IsCompleted).IsFalse();
        await Assert.That(request.TimedOut).IsFalse();

        request.EndAdmissionWait(version);
        var buffer = new PooledResponseBuffer([0, 0, 0, 1, 10], length: 5, isPooled: false);
        await Assert.That(request.TryComplete(version, buffer)).IsTrue();
        PooledResponseBuffer result = await response;
        await Assert.That(result.Length).IsEqualTo(1);
        result.Dispose();

        request.DisposeRegistration();
        pool.Return(request);
    }

    [Test]
    public async Task CallerCancellation_AfterDeferredTimeout_CancelsAdmissionWait()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        using var caller = new CancellationTokenSource();
        request.Initialize(responseHeaderVersion: 0, caller.Token, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 1, caller.Token);
        ValueTask<PooledResponseBuffer> response = request.AsValueTask();

        await Assert.That(request.TryBeginAdmissionWait(request.Version)).IsTrue();
        request.OnDeadlineExpired(request.Version);
        await Assert.That(response.IsCompleted).IsFalse();

        await caller.CancelAsync();

        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await response);
        await Assert.That(thrown!.CancellationToken).IsEqualTo(caller.Token);
        await Assert.That(request.TimedOut).IsFalse();
        request.DisposeRegistration();
        pool.Return(request);
    }

    [Test]
    public async Task CallerCancellation_DuringAdmissionWait_IsNotDeferred()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        using var caller = new CancellationTokenSource();
        request.Initialize(responseHeaderVersion: 0, caller.Token, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 1, caller.Token);
        ValueTask<PooledResponseBuffer> response = request.AsValueTask();

        await Assert.That(request.TryBeginAdmissionWait(request.Version)).IsTrue();
        await caller.CancelAsync();

        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await response);
        await Assert.That(thrown!.CancellationToken).IsEqualTo(caller.Token);
        request.DisposeRegistration();
        pool.Return(request);
    }

    [Test]
    public async Task Timeout_AfterAdmissionWaitEnds_CancelsRequest()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 1, CancellationToken.None);
        short version = request.Version;
        ValueTask<PooledResponseBuffer> response = request.AsValueTask();

        await Assert.That(request.TryBeginAdmissionWait(version)).IsTrue();
        request.EndAdmissionWait(version);
        request.OnDeadlineExpired(version);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await response);
        await Assert.That(request.TimedOut).IsTrue();
        request.DisposeRegistration();
        pool.Return(request);
    }

    [Test]
    public async Task TryBeginAdmissionWait_RejectsReusedRequestVersion()
    {
        var pool = new PendingRequestPool(maxPoolSize: 1);
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        short staleVersion = request.Version;
        request.TrySetCanceled();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask());
        pool.Return(request);

        PooledPendingRequest reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(request);
        reused.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        reused.ArmDeadline(deadlineTimestamp: 1, CancellationToken.None);
        ValueTask<PooledResponseBuffer> response = reused.AsValueTask();

        await Assert.That(reused.TryBeginAdmissionWait(staleVersion)).IsFalse();
        reused.OnDeadlineExpired(reused.Version);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await response);
        reused.DisposeRegistration();
        pool.Return(reused);
    }

    [Test]
    public async Task OnDeadlineExpired_StaleVersion_DoesNotExpireReusedRequest()
    {
        var pool = new PendingRequestPool(maxPoolSize: 1);
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        short staleVersion = request.Version;
        request.TrySetCanceled();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask());
        pool.Return(request);

        PooledPendingRequest reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(request);
        reused.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        reused.ArmDeadline(deadlineTimestamp: 42, CancellationToken.None);
        ValueTask<PooledResponseBuffer> response = reused.AsValueTask();

        reused.OnDeadlineExpired(staleVersion);

        await Assert.That(response.IsCompleted).IsFalse();
        await Assert.That(reused.TimedOut).IsFalse();
        await Assert.That(reused.DeadlineTimestamp).IsEqualTo(42);
        reused.TrySetCanceled();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await response);
        reused.DisposeRegistration();
        pool.Return(reused);
    }

    [Test]
    public async Task PoolReturn_ResetsDeadlineAndTimedOut()
    {
        var pool = new PendingRequestPool(maxPoolSize: 1);
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 42, CancellationToken.None);
        request.OnDeadlineExpired(request.Version);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask());
        await Assert.That(request.TimedOut).IsTrue();
        pool.Return(request);

        PooledPendingRequest reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(request);
        await Assert.That(reused.TimedOut).IsFalse();
        await Assert.That(reused.DeadlineTimestamp).IsEqualTo(0);
        pool.Return(reused);
    }

    [Test]
    public async Task DisposeRegistration_ClearsDeadline()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 42, CancellationToken.None);

        request.DisposeRegistration();

        await Assert.That(request.DeadlineTimestamp).IsEqualTo(0);
        request.TrySetCanceled();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask());
        pool.Return(request);
    }

    [Test]
    public async Task PoolReturn_ResetsCheckCrcs()
    {
        var pool = new PendingRequestPool(maxPoolSize: 1);
        PooledPendingRequest request = pool.Rent();
        request.Initialize(
            responseHeaderVersion: 0,
            CancellationToken.None,
            checkCrcs: true);
        await Assert.That(request.CheckCrcs).IsTrue();

        pool.Return(request);
        PooledPendingRequest reused = pool.Rent();

        await Assert.That(reused.CheckCrcs).IsFalse();
        pool.Return(reused);
    }

    [Test]
    public async Task TryComplete_WithValidBuffer_CompletesWithSlicedResult()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        // Create a test buffer with correlation ID (4 bytes) + payload
        byte[] testData = new byte[] { 0, 0, 0, 1, 10, 20, 30, 40 }; // correlation ID = 1, payload = [10, 20, 30, 40]
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);

        bool completed = request.TryComplete(buffer);

        await Assert.That(completed).IsTrue();

        PooledResponseBuffer result = await request.AsValueTask().ConfigureAwait(false);
        // Result should be sliced to skip the 4-byte correlation ID
        await Assert.That(result.Length).IsEqualTo(4);
        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)10);

        pool.Return(request);
    }

    [Test]
    public async Task TryComplete_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        // First completion
        byte[] testData1 = new byte[] { 0, 0, 0, 1, 10, 20 };
        var buffer1 = new PooledResponseBuffer(testData1, testData1.Length, isPooled: false);
        bool completed1 = request.TryComplete(buffer1);

        // Second completion should fail
        byte[] testData2 = new byte[] { 0, 0, 0, 2, 30, 40 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        bool completed2 = request.TryComplete(buffer2);

        await Assert.That(completed1).IsTrue();
        await Assert.That(completed2).IsFalse();

        pool.Return(request);
    }

    [Test]
    public async Task TrySetException_CompletesWithException()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var expectedException = new InvalidOperationException("Test error");
        bool result = request.TrySetException(expectedException);

        await Assert.That(result).IsTrue();

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await request.AsValueTask().ConfigureAwait(false));

        await Assert.That(thrown!.Message).IsEqualTo("Test error");

        pool.Return(request);
    }

    [Test]
    public async Task TrySetException_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        // Complete with result first
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);

        // Exception should fail
        bool result = request.TrySetException(new InvalidOperationException("Test"));

        await Assert.That(result).IsFalse();

        pool.Return(request);
    }

    [Test]
    public async Task TrySetCanceled_CompletesWithCancellation()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        bool result = request.TrySetCanceled();

        await Assert.That(result).IsTrue();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask().ConfigureAwait(false));

        pool.Return(request);
    }

    [Test]
    public async Task TrySetCanceled_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        // Complete with result first
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);

        // Cancellation should fail
        bool result = request.TrySetCanceled();

        await Assert.That(result).IsFalse();

        pool.Return(request);
    }

    [Test]
    public async Task CancellationToken_CancelsRequest()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        var cts = new CancellationTokenSource();

        request.Initialize(responseHeaderVersion: 0, cts.Token);

        // Cancel before completion — callback fires synchronously
        cts.Cancel();

        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask().ConfigureAwait(false));
        await Assert.That(thrown!.CancellationToken).IsEqualTo(cts.Token);

        pool.Return(request);
    }

    [Test]
    public async Task Initialize_CanSkipCancellationRegistration()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        var cts = new CancellationTokenSource();

        request.Initialize(responseHeaderVersion: 0, cts.Token, registerCancellation: false);

        cts.Cancel();

        byte[] testData = new byte[] { 0, 0, 0, 1, 42 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        bool completed = request.TryComplete(buffer);

        await Assert.That(completed).IsTrue();

        PooledResponseBuffer result = await request.AsValueTask().ConfigureAwait(false);
        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)42);

        pool.Return(request);
    }

    [Test]
    public async Task Pool_ReusesInstances()
    {
        var pool = new PendingRequestPool();

        // Rent and return first instance
        PooledPendingRequest request1 = pool.Rent();
        request1.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request1.TryComplete(buffer);
        await request1.AsValueTask().ConfigureAwait(false);
        pool.Return(request1);

        // Rent again - should get same instance
        PooledPendingRequest request2 = pool.Rent();

        await Assert.That(request1).IsSameReferenceAs(request2);

        // Should be usable again
        request2.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        byte[] testData2 = new byte[] { 0, 0, 0, 2, 20 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        request2.TryComplete(buffer2);
        PooledResponseBuffer result = await request2.AsValueTask().ConfigureAwait(false);

        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)20);

        pool.Return(request2);
    }

    [Test]
    public async Task TryConsumeDeadline_ConsumesOnlyTheObservedDeadline()
    {
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.ArmDeadline(deadlineTimestamp: 100, CancellationToken.None);

        // A deadline read from an earlier registration of this instance must not clear the
        // deadline the current registration armed.
        await Assert.That(request.TryConsumeDeadline(99)).IsFalse();
        await Assert.That(request.DeadlineTimestamp).IsEqualTo(100L);
        await Assert.That(request.TryConsumeDeadline(100)).IsTrue();
        await Assert.That(request.DeadlineTimestamp).IsEqualTo(0L);
        await Assert.That(request.TryConsumeDeadline(100)).IsFalse();
        request.DisposeRegistration();
    }

    [Test]
    public async Task PendingKey_ReleasesOncePerRegistration()
    {
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        short version = request.Version;
        request.SetPendingKey(-5);

        await Assert.That(request.IsPendingAs(-5)).IsTrue();
        await Assert.That(request.IsPendingAs(5)).IsFalse();
        await Assert.That(request.TryGetPendingVersion(-5, out short registeredVersion)).IsTrue();
        await Assert.That(registeredVersion).IsEqualTo(version);
        await Assert.That(request.TryReleasePendingKey(5, out _)).IsFalse();
        await Assert.That(request.TryReleasePendingKey(-5, out short releasedVersion)).IsTrue();
        await Assert.That(releasedVersion).IsEqualTo(version);
        await Assert.That(request.TryReleasePendingKey(-5, out _)).IsFalse();
        await Assert.That(request.IsPendingAs(-5)).IsFalse();
        await Assert.That(request.TryGetPendingVersion(out _)).IsFalse();
    }

    [Test]
    public async Task FlexibleHeader_SkipsTaggedFields()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        // Header version >= 1 means flexible header with tagged fields
        request.Initialize(responseHeaderVersion: 1, CancellationToken.None);

        // Create buffer with:
        // - 4 bytes correlation ID
        // - 1 byte tag count (0 = no tags)
        // - payload
        byte[] testData = new byte[] { 0, 0, 0, 1, 0, 99 }; // correlation ID = 1, tag count = 0, payload = [99]
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);

        request.TryComplete(buffer);

        PooledResponseBuffer result = await request.AsValueTask().ConfigureAwait(false);
        // Should skip correlation ID (4) + tag count (1) = 5 bytes
        await Assert.That(result.Length).IsEqualTo(1);
        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)99);

        pool.Return(request);
    }

    [Test]
    public async Task ConcurrentTryComplete_OnlyOneSucceeds()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        int threadCount = Math.Max(2, Environment.ProcessorCount);
        int successCount = 0;
        var barrier = new Barrier(threadCount);
        var tasks = new List<Task>();

        for (int i = 0; i < threadCount; i++)
        {
            byte value = (byte)(i % 256);
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                byte[] testData = new byte[] { 0, 0, 0, 1, value };
                var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
                if (request.TryComplete(buffer))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        await Assert.That(successCount).IsEqualTo(1);

        pool.Return(request);
    }

    [Test]
    public async Task ConcurrentMixedCompletion_OnlyOneSucceeds()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        int halfThreads = Math.Max(1, Environment.ProcessorCount / 2);
        int threadCount = halfThreads * 2; // Ensure even split
        int successCount = 0;
        var barrier = new Barrier(threadCount);
        var tasks = new List<Task>();

        // Half the threads try TryComplete
        for (int i = 0; i < halfThreads; i++)
        {
            byte value = (byte)(i % 256);
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                byte[] testData = new byte[] { 0, 0, 0, 1, value };
                var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
                if (request.TryComplete(buffer))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        // Half the threads try TrySetException
        for (int i = 0; i < halfThreads; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                if (request.TrySetException(new InvalidOperationException("test")))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        await Assert.That(successCount).IsEqualTo(1);

        pool.Return(request);
    }

    [Test]
    public async Task GetStatus_ReturnsPending_BeforeCompletion()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        ValueTask<PooledResponseBuffer> valueTask = request.AsValueTask();
        ValueTaskSourceStatus status = ((IValueTaskSource<PooledResponseBuffer>)request).GetStatus(request.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Pending);

        // Complete the request to avoid hanging test
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);

        pool.Return(request);
    }

    [Test]
    public async Task GetStatus_ReturnsSucceeded_AfterComplete()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        ValueTask<PooledResponseBuffer> valueTask = request.AsValueTask();

        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);

        ValueTaskSourceStatus status = ((IValueTaskSource<PooledResponseBuffer>)request).GetStatus(request.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Succeeded);

        pool.Return(request);
    }

    [Test]
    public async Task GetStatus_ReturnsFaulted_AfterSetException()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        ValueTask<PooledResponseBuffer> valueTask = request.AsValueTask();

        request.TrySetException(new InvalidOperationException("test"));

        ValueTaskSourceStatus status = ((IValueTaskSource<PooledResponseBuffer>)request).GetStatus(request.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Faulted);

        pool.Return(request);
    }

    [Test]
    public async Task GetStatus_ReturnsCanceled_AfterSetCanceled()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        ValueTask<PooledResponseBuffer> valueTask = request.AsValueTask();

        request.TrySetCanceled();

        ValueTaskSourceStatus status = ((IValueTaskSource<PooledResponseBuffer>)request).GetStatus(request.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Canceled);

        pool.Return(request);
    }

    [Test]
    public async Task RegisterCancellation_CancelsRequest()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var cts = new CancellationTokenSource();
        request.RegisterCancellation(cts.Token);

        // Cancel via registered token — callback fires synchronously
        cts.Cancel();

        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask().ConfigureAwait(false));
        await Assert.That(thrown!.CancellationToken).IsEqualTo(cts.Token);

        pool.Return(request);
    }

    [Test]
    public async Task RegisterCancellation_WithNonCancelableToken_ReplacesExistingRegistration()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        var cts = new CancellationTokenSource();
        request.Initialize(responseHeaderVersion: 0, cts.Token);

        request.RegisterCancellation(CancellationToken.None);
        cts.Cancel();

        byte[] testData = new byte[] { 0, 0, 0, 1, 99 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        bool completed = request.TryComplete(buffer);

        await Assert.That(completed).IsTrue();

        PooledResponseBuffer result = await request.AsValueTask().ConfigureAwait(false);
        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)99);

        pool.Return(request);
    }

    [Test]
    public async Task RegisterCancellation_WakesUpAwaitingTask()
    {
        // This test verifies that cancellation properly wakes up a task that's already awaiting
        // (more closely matches the integration test scenario where await happens before timeout)
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var cts = new CancellationTokenSource();
        request.RegisterCancellation(cts.Token);

        // Start awaiting BEFORE cancellation
        var awaiterStarted = new TaskCompletionSource<bool>();
        var task = Task.Run(async () =>
        {
            awaiterStarted.SetResult(true);
            await request.AsValueTask().ConfigureAwait(false);
        });

        // Wait for the task to actually start, then yield to let it reach the await point
        await awaiterStarted.Task.ConfigureAwait(false);
        await Task.Yield();

        // Cancel while awaiting - this should wake up the task
        cts.Cancel();

        // Task should now throw OperationCanceledException
        await Assert.ThrowsAsync<OperationCanceledException>(() => task);

        pool.Return(request);
    }

    [Test]
    public async Task CancelAfter_WakesUpAwaitingTask()
    {
        // This test simulates the exact pattern used in KafkaConnection.SendAsync:
        // CancelAfter schedules a timer, then we await, and timeout fires later
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(100)); // Short timeout for test
        request.RegisterCancellation(cts.Token);

        // Await - should be woken up when the timer fires
        OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask().ConfigureAwait(false));

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.CancellationToken).IsEqualTo(cts.Token);

        pool.Return(request);
    }

    [Test]
    public async Task RapidReuseAfterCompletion_WorksCorrectly()
    {
        // This test verifies the fix for the race condition where:
        // 1. Request completes
        // 2. Continuation runs synchronously, returns request to pool
        // 3. New request reuses the same instance
        // 4. Old completion's state update must not interfere
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();

        // First request
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        byte[] testData1 = new byte[] { 0, 0, 0, 1, 10 };
        var buffer1 = new PooledResponseBuffer(testData1, testData1.Length, isPooled: false);
        request.TryComplete(buffer1);
        await request.AsValueTask().ConfigureAwait(false);
        pool.Return(request);

        // Immediately reuse for second request
        PooledPendingRequest request2 = pool.Rent();
        await Assert.That(request2).IsSameReferenceAs(request);

        request2.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        byte[] testData2 = new byte[] { 0, 0, 0, 2, 20 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        request2.TryComplete(buffer2);
        PooledResponseBuffer result = await request2.AsValueTask().ConfigureAwait(false);

        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)20);

        pool.Return(request2);
    }

    [Test]
    public async Task StateIsCompletedBeforeContinuationRuns()
    {
        // This test verifies that state is set to completed (2) before
        // the continuation is invoked, not after
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        int stateWhenContinuationRan = -1;
        var continuationRan = new TaskCompletionSource<bool>();

        // Start a task that will await and capture the state
        var task = Task.Run(async () =>
        {
            await request.AsValueTask().ConfigureAwait(false);
            // When we get here, the state should already be 2
            stateWhenContinuationRan = ((IValueTaskSource<PooledResponseBuffer>)request).GetStatus(request.Version) == ValueTaskSourceStatus.Succeeded ? 2 : -1;
            continuationRan.SetResult(true);
        });

        // Yield to let the task reach its await point
        await Task.Yield();

        // Complete the request
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);

        await continuationRan.Task.ConfigureAwait(false);

        // State should have been 2 (completed) when continuation ran
        await Assert.That(stateWhenContinuationRan).IsEqualTo(2);

        pool.Return(request);
    }

    [Test]
    public async Task HighVolumeRapidReuse_NoStateCorruption()
    {
        // Stress test: rapidly reuse the same request many times
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();

        for (int i = 0; i < 100; i++)
        {
            request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
            byte[] testData = new byte[] { 0, 0, 0, (byte)i, (byte)(i + 1) };
            var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);

            bool completed = request.TryComplete(buffer);
            await Assert.That(completed).IsTrue();

            PooledResponseBuffer result = await request.AsValueTask().ConfigureAwait(false);
            await Assert.That(result.Data.Span[0]).IsEqualTo((byte)(i + 1));

            pool.Return(request);
            request = pool.Rent();
        }

        pool.Return(request);
    }

    [Test]
    public async Task ConcurrentCompleteAndReuse_OnlyOneSucceeds()
    {
        // Test that concurrent completion attempts are properly serialized
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var barrier = new Barrier(3);
        int successCount = 0;

        var tasks = new List<Task>();

        // Two threads try TryComplete
        for (int i = 0; i < 2; i++)
        {
            byte value = (byte)(i + 10);
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                byte[] testData = new byte[] { 0, 0, 0, 1, value };
                var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
                if (request.TryComplete(buffer))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        // One thread tries TrySetCanceled
        tasks.Add(Task.Run(() =>
        {
            barrier.SignalAndWait();
            if (request.TrySetCanceled())
            {
                Interlocked.Increment(ref successCount);
            }
        }));

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Exactly one should succeed
        await Assert.That(successCount).IsEqualTo(1);

        pool.Return(request);
    }

    [Test]
    public async Task CompletionAfterTimeoutRegistration_ClearsRegistration()
    {
        // Test that completion properly clears cancellation registration
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        var cts = new CancellationTokenSource();
        request.RegisterCancellation(cts.Token);

        // Complete before timeout
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);
        await request.AsValueTask().ConfigureAwait(false);

        // Dispose registration (as SendAsync does)
        request.DisposeRegistration();

        // Cancel after completion - should not affect anything
        cts.Cancel();

        // Should still be able to return to pool
        pool.Return(request);

        // Reuse should work
        PooledPendingRequest request2 = pool.Rent();
        request2.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        byte[] testData2 = new byte[] { 0, 0, 0, 2, 20 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        request2.TryComplete(buffer2);
        PooledResponseBuffer result = await request2.AsValueTask().ConfigureAwait(false);

        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)20);

        pool.Return(request2);
    }

    [Test]
    [Category("Unit")]
    public async Task FailAllPattern_RequestReturnedToPool_WhenAwaiterFinallyCleans()
    {
        // Regression test: FailAllPendingRequests must NOT remove from dictionary,
        // so the awaiter's finally block can find the request and return it to pool.
        (PendingRequestPool pool, PooledPendingRequest _, ConcurrentDictionary<int, PooledPendingRequest> pendingRequests, Task awaiterTask) = await SetupFailAllScenarioAsync();

        // Simulate fixed FailAllPendingRequests — don't remove from dictionary
        foreach (KeyValuePair<int, PooledPendingRequest> kvp in pendingRequests)
        {
            kvp.Value.TrySetException(new InvalidOperationException("Connection failed"));
        }

        await awaiterTask;

        // The awaiter's finally returned the request. Check retention without depending on
        // which instance Rent selects when the return and rent happen on different threads.
        await Assert.That(pool.ApproximateCount).IsEqualTo(1);
    }

    [Test]
    [Category("Unit")]
    public async Task FailAllPattern_OldBehavior_WouldLeakRequest()
    {
        // Demonstrates the leak: removing from dictionary before setting exception
        // prevents the awaiter's finally from returning the request to pool.
        (PendingRequestPool pool, PooledPendingRequest request, ConcurrentDictionary<int, PooledPendingRequest> pendingRequests, Task awaiterTask) = await SetupFailAllScenarioAsync();

        // OLD (buggy) behavior: remove THEN set exception
        pendingRequests.TryRemove(42, out _);
        request.TrySetException(new InvalidOperationException("Connection failed"));

        await awaiterTask;

        await Assert.That(pool.ApproximateCount).IsEqualTo(0);
    }

    /// <summary>
    /// Sets up a pending request with an active awaiter that mirrors
    /// the AwaitAndParseResponseAsync finally-block cleanup pattern.
    /// </summary>
    private static async Task<(PendingRequestPool Pool, PooledPendingRequest Request, ConcurrentDictionary<int, PooledPendingRequest> Dict, Task AwaiterTask)>
        SetupFailAllScenarioAsync()
    {
        var pool = new PendingRequestPool();
        var pendingRequests = new ConcurrentDictionary<int, PooledPendingRequest>();

        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        pendingRequests[42] = request;

        var awaiterStarted = new TaskCompletionSource<bool>();
        var awaiterTask = Task.Run(async () =>
        {
            awaiterStarted.SetResult(true);
            try
            {
                await request.AsValueTask().ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Expected — connection error
            }
            finally
            {
                if (pendingRequests.TryRemove(42, out PooledPendingRequest? removed))
                {
                    pool.Return(removed);
                }
            }
        });

        await awaiterStarted.Task;
        // Yield to let the Task.Run lambda reach its await point.
        // The test is correct regardless — if the exception is set before the
        // continuation registers, the await completes synchronously with the error.
        await Task.Yield();

        return (pool, request, pendingRequests, awaiterTask);
    }

    [Test]
    public async Task VersionIncrements_OnReset()
    {
        // Test that version increments on reset, preventing stale awaiters
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        short version1 = request.Version;

        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);
        await request.AsValueTask().ConfigureAwait(false);

        pool.Return(request);

        PooledPendingRequest request2 = pool.Rent();
        short version2 = request2.Version;

        // Version should have incremented
        await Assert.That(version2).IsNotEqualTo(version1);

        // Initialize for next use
        request2.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        byte[] testData2 = new byte[] { 0, 0, 0, 2, 20 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        request2.TryComplete(buffer2);
        await request2.AsValueTask().ConfigureAwait(false);

        pool.Return(request2);
    }

    [Test]
    public async Task TryComplete_WithStaleVersion_DoesNotCompleteReusedRequest()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        short staleVersion = request.Version;

        bool canceled = request.TrySetCanceled();
        await Assert.That(canceled).IsTrue();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request.AsValueTask().ConfigureAwait(false));
        pool.Return(request);

        PooledPendingRequest reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(request);

        reused.Initialize(responseHeaderVersion: 0, CancellationToken.None);
        short currentVersion = reused.Version;

        byte[] staleData = new byte[] { 0, 0, 0, 1, 10 };
        var staleBuffer = new PooledResponseBuffer(staleData, staleData.Length, isPooled: false);

        bool staleCompleted = reused.TryComplete(staleVersion, staleBuffer);

        await Assert.That(staleCompleted).IsFalse();
        staleBuffer.Dispose();

        byte[] currentData = new byte[] { 0, 0, 0, 2, 20 };
        var currentBuffer = new PooledResponseBuffer(currentData, currentData.Length, isPooled: false);
        bool currentCompleted = reused.TryComplete(currentVersion, currentBuffer);
        PooledResponseBuffer result = await reused.AsValueTask().ConfigureAwait(false);

        await Assert.That(currentCompleted).IsTrue();
        await Assert.That(result.Data.Span[0]).IsEqualTo((byte)20);

        pool.Return(reused);
    }

    [Test]
    public async Task RunContinuationsAsynchronously_IsRestoredAfterInlineUse()
    {
        // Pipelined requests opt into inline internal continuations. A later direct request
        // reusing the source must restore asynchronous application continuations.
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(
            responseHeaderVersion: 0,
            CancellationToken.None,
            runContinuationsAsynchronously: false);

        // Complete, reset, reuse — simulates pool lifecycle
        byte[] testData = new byte[] { 0, 0, 0, 1, 10 };
        var buffer = new PooledResponseBuffer(testData, testData.Length, isPooled: false);
        request.TryComplete(buffer);
        await request.AsValueTask().ConfigureAwait(false);
        pool.Return(request);

        // Reuse the same instance
        PooledPendingRequest reused = pool.Rent();
        reused.Initialize(responseHeaderVersion: 0, CancellationToken.None);

        // Verify the continuation does not run inline on the completing thread.
        // A queued continuation may legitimately run on another thread before
        // TryComplete returns, or later on this same thread after it returns.
        int completingThreadId = Environment.CurrentManagedThreadId;
        int insideTryComplete = 1;
        int continuationRanInline = 0;
        var continuationRan = new TaskCompletionSource();

        ValueTask<PooledResponseBuffer> vt = reused.AsValueTask();
        vt.GetAwaiter().UnsafeOnCompleted(() =>
        {
            if (Environment.CurrentManagedThreadId == completingThreadId
                && Volatile.Read(ref insideTryComplete) != 0)
            {
                Volatile.Write(ref continuationRanInline, 1);
            }

            continuationRan.SetResult();
        });

        byte[] testData2 = new byte[] { 0, 0, 0, 2, 20 };
        var buffer2 = new PooledResponseBuffer(testData2, testData2.Length, isPooled: false);
        reused.TryComplete(buffer2);
        Volatile.Write(ref insideTryComplete, 0);

        await continuationRan.Task.ConfigureAwait(false);

        await Assert.That(Volatile.Read(ref continuationRanInline)).IsEqualTo(0);

        pool.Return(reused);
    }

    [Test]
    public async Task CanParseResponseInPlace_OnlyAfterInlineInPlaceRegistration()
    {
        var pool = new PendingRequestPool();
        PooledPendingRequest request = pool.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, runContinuationsAsynchronously: false);
        short version = request.Version;

        await Assert.That(request.CanParseResponseInPlace(version)).IsFalse();

        request.OnCompletedInline(
            static _ =>
            {
            },
            new object(),
            parsesResponseInPlace: true
        );

        await Assert.That(request.CanParseResponseInPlace(version)).IsTrue();
        await Assert.That(request.CanParseResponseInPlace((short)(version + 1))).IsFalse();

        request.TrySetCanceled();
        pool.Return(request);

        PooledPendingRequest reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(request);
        await Assert.That(reused.CanParseResponseInPlace(version)).IsFalse();
        await Assert.That(reused.CanParseResponseInPlace(reused.Version)).IsFalse();
        pool.Return(reused);
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task CanParseResponseInPlace_FalseForRetainingOrAsynchronousContinuations(
        bool runContinuationsAsynchronously,
        bool parsesResponseInPlace)
    {
        var request = new PooledPendingRequest();
        request.Initialize(
            responseHeaderVersion: 0,
            CancellationToken.None,
            runContinuationsAsynchronously: runContinuationsAsynchronously);

        request.OnCompletedInline(
            static _ =>
            {
            },
            new object(),
            parsesResponseInPlace
        );

        await Assert.That(request.CanParseResponseInPlace(request.Version)).IsFalse();
        request.TrySetCanceled();
    }

    [Test]
    public async Task OnCompletedInline_CompletionRunsContinuationInsideTryComplete()
    {
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, runContinuationsAsynchronously: false);
        short version = request.Version;
        byte[] receiveBuffer = [0, 0, 0, 1, 10, 11];
        byte[]? observed = null;
        bool observedPooled = true;

        request.OnCompletedInline(
            state =>
            {
                PooledResponseBuffer response = ((IValueTaskSource<PooledResponseBuffer>)state!).GetResult(version);
                observed = response.Data.ToArray();
                observedPooled = response.IsPooled;
                response.Dispose();
            },
            request,
            parsesResponseInPlace: true);

        var view = new PooledResponseBuffer(receiveBuffer, receiveBuffer.Length, isPooled: false);
        await Assert.That(request.TryComplete(version, view)).IsTrue();

        // Overwrite the "receive buffer" as the next socket read would.
        Array.Clear(receiveBuffer);

        await Assert.That(observed).IsNotNull();
        await Assert.That(observed!).IsEquivalentTo(new byte[] { 10, 11 });
        await Assert.That(observedPooled).IsFalse();
    }

    [Test]
    public async Task OnCompletedInline_RacingCompletion_NeverExposesAReusedReceiveBuffer()
    {
        // The sender registers its continuation while the receive loop completes the request.
        // The receive loop passes a view only when it observes the registration; otherwise it
        // copies. Either way the continuation must see the original bytes, even after the
        // receive loop overwrites its buffer the moment TryComplete returns.
        const int Iterations = 2_000;
        var pool = new PendingRequestPool();
        byte[] expected = [1, 2, 3, 4];

        for (int i = 0; i < Iterations; i++)
        {
            PooledPendingRequest request = pool.Rent();
            request.Initialize(responseHeaderVersion: 0, CancellationToken.None, runContinuationsAsynchronously: false);
            short version = request.Version;
            byte[] receiveBuffer = [0, 0, 0, 7, 1, 2, 3, 4];
            byte[]? observed = null;
            using var continuationRan = new ManualResetEventSlim();
            using var start = new Barrier(2);

            var register = Task.Run(() =>
            {
                start.SignalAndWait();
                request.OnCompletedInline(
                    state =>
                    {
                        PooledResponseBuffer response = ((IValueTaskSource<PooledResponseBuffer>)state!).GetResult(version);
                        observed = response.Data.ToArray();
                        response.Dispose();
                        continuationRan.Set();
                    },
                    request,
                    parsesResponseInPlace: true);
            });

            start.SignalAndWait();
            bool inPlace = request.CanParseResponseInPlace(version);
            PooledResponseBuffer response = inPlace
                ? new PooledResponseBuffer(receiveBuffer, receiveBuffer.Length, isPooled: false)
                : new PooledResponseBuffer(receiveBuffer.ToArray(), receiveBuffer.Length, isPooled: false);
            await Assert.That(request.TryComplete(version, response)).IsTrue();
            Array.Clear(receiveBuffer);

            await register;
            await Assert.That(continuationRan.Wait(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(observed).IsNotNull();
            await Assert.That(observed!).IsEquivalentTo(expected);
            pool.Return(request);
        }
    }
}
