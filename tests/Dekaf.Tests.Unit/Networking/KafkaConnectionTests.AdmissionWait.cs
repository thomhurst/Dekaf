using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Tests.Unit.Admin;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    /// <summary>
    /// Longer than any admission-wait test may run, so a delay in the test cannot expire a request.
    /// The tests expire the timeouts themselves once the connection waits for buffer memory.
    /// </summary>
    private static readonly TimeSpan s_unreachableRequestTimeout = TimeSpan.FromMinutes(1);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(20_000)]
    public async Task FetchAdmissionWait_CancellationBeforeWaitCallback_KeepsReauthenticationDrainBlocked(
        bool synchronousAdmission, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(
            IPAddress.Loopback.ToString(), port, clientId: null,
            new ConnectionOptions { RequestTimeout = s_unreachableRequestTimeout }, logger: null,
            ResponseBufferPool.Default, responseMemoryAdmissionsEnabled: true);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient server = await accept;
        NetworkStream stream = server.GetStream();
        using var memoryPool = new FetchBufferMemoryPool(64);
        if (!synchronousAdmission)
        {
            await Assert.That(memoryPool.TryReserve(64)).IsTrue();
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var admissionStarted = new TaskCompletionSource<(Task Drain, bool CompletedBeforeReservation)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellingPool = new AdmissionCallbackMemoryPool(memoryPool, () =>
        {
            // ReserveAsync runs after admission selected the pool, before the reader's wait callback.
            caller.Cancel();
            var drain = (Task)typeof(KafkaConnection)
                .GetMethod("DrainResponsesBeforeReauthenticationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(connection, [cancellationToken])!;
            admissionStarted.TrySetResult((drain, drain.IsCompleted));
        });
        Task<FetchResponse> fetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = cancellingPool }, 16, caller.Token);
        byte[] request = await ReadRequestFrameAsync(stream, cancellationToken);
        await stream.WriteAsync(BuildEmptyFetchV16ResponseFrame(
            BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))), cancellationToken);

        (Task Drain, bool CompletedBeforeReservation) admission = await admissionStarted.Task.WaitAsync(cancellationToken);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await fetch);
        await Assert.That(admission.CompletedBeforeReservation).IsFalse();
        if (!synchronousAdmission)
        {
            while (!connection.IsResponseAdmissionWaiting)
            {
                await Task.Delay(1, cancellationToken);
            }

            await Assert.That(admission.Drain.IsCompleted).IsFalse();
        }

        if (!synchronousAdmission)
        {
            memoryPool.Release(64);
        }

        await admission.Drain.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    private sealed class AdmissionCallbackMemoryPool(IResponseMemoryPool inner, Action onReserve) : IResponseMemoryPool
    {
        public ValueTask<IResponseMemoryReservation> ReserveAsync(int bytes, CancellationToken cancellationToken)
        {
            onReserve();
            return inner.ReserveAsync(bytes, cancellationToken);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(20_000)]
    public async Task FetchAdmissionWait_CancelledLastFetch_KeepsReauthenticationDrainBlocked(
        bool cancelDrain, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(
            IPAddress.Loopback.ToString(), port, clientId: null,
            new ConnectionOptions { RequestTimeout = s_unreachableRequestTimeout }, logger: null,
            ResponseBufferPool.Default, responseMemoryAdmissionsEnabled: true);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient server = await accept;
        NetworkStream stream = server.GetStream();
        using var memoryPool = new FetchBufferMemoryPool(64);
        await Assert.That(memoryPool.TryReserve(64)).IsTrue();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<FetchResponse> fetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = memoryPool }, 16, caller.Token);
        byte[] request = await ReadRequestFrameAsync(stream, cancellationToken);
        await stream.WriteAsync(BuildEmptyFetchV16ResponseFrame(
            BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))), cancellationToken);
        await WaitForResponseAdmissionWaitAsync(connection, fetch, cancellationToken);

        Task drain = StartDrain(renewal.Token);
        await Assert.That(drain.IsCompleted).IsFalse();
        TaskCompletionSource drained = GetPrivateField<TaskCompletionSource>(connection, "_reauthenticationResponsesDrained");
        await caller.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await fetch);
        await Assert.That(drained.Task.IsCompleted).IsFalse();
        await Assert.That(connection.IsResponseAdmissionWaiting).IsTrue();
        if (cancelDrain)
        {
            await renewal.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await drain);
            await Assert.That(connection.IsConnected).IsTrue();
            // A later renewal must still wait even though no requests remain pending.
            drain = StartDrain(cancellationToken);
            await Assert.That(drain.IsCompleted).IsFalse();
        }

        memoryPool.Release(64);
        await drain.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await Assert.That(connection.IsResponseAdmissionWaiting).IsFalse();
        await Assert.That(connection.IsConnected).IsTrue();

        Task StartDrain(CancellationToken token)
        {
            return (Task)typeof(KafkaConnection)
                .GetMethod("DrainResponsesBeforeReauthenticationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(connection, [token])!;
        }
    }

    [Test]
    [Arguments(false, false, "complete")]
    [Arguments(false, true, "complete")]
    [Arguments(true, false, "complete")]
    [Arguments(true, true, "complete")]
    [Arguments(false, false, "cancel")]
    [Arguments(true, false, "cancel")]
    [Arguments(false, false, "silent")]
    [Arguments(true, false, "silent")]
    // The pipelined case rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(20_000)]
    public async Task FetchAdmissionWait_QueuedControlResponse_SurvivesRequestTimeout(
        bool pipelined, bool sendBeforeWait, string outcome, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(
            IPAddress.Loopback.ToString(), port, clientId: null,
            new ConnectionOptions { RequestTimeout = s_unreachableRequestTimeout }, logger: null,
            ResponseBufferPool.Default, responseMemoryAdmissionsEnabled: true);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient server = await accept;
        NetworkStream stream = server.GetStream();
        using var memoryPool = new FetchBufferMemoryPool(64);
        await Assert.That(memoryPool.TryReserve(64)).IsTrue();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task<FetchResponse> fetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = memoryPool }, 16, cancellationToken);
        byte[] fetchRequest = await ReadRequestFrameAsync(stream, cancellationToken);
        Task<ApiVersionsResponse>? control = null;
        if (sendBeforeWait)
        {
            control = SendControl();
        }

        int fetchCorrelationId = BinaryPrimitives.ReadInt32BigEndian(fetchRequest.AsSpan(4));
        await stream.WriteAsync(BuildEmptyFetchV16ResponseFrame(fetchCorrelationId), cancellationToken);
        await WaitForResponseAdmissionWaitAsync(connection, fetch, cancellationToken);

        control ??= SendControl();
        byte[] controlRequest = await ReadRequestFrameAsync(stream, cancellationToken);
        int controlCorrelationId = BinaryPrimitives.ReadInt32BigEndian(controlRequest.AsSpan(4));
        if (outcome != "silent")
        {
            await stream.WriteAsync(BuildApiVersionsV3ResponseFrame(controlCorrelationId), cancellationToken);
        }

        await ExpireRequestTimeoutDuringAdmissionWaitAsync(connection, fetchCorrelationId, fetch, cancellationToken);
        await ExpireRequestTimeoutDuringAdmissionWaitAsync(connection, controlCorrelationId, control, cancellationToken);
        if (outcome == "silent")
        {
            // Both requests are sent and their own timeouts are spent, so only the receive
            // timeout is left. The real timer must close the connection after the wait ends.
            UseShortReceiveTimeout(connection);
        }

        await ExpireReceiveTimeoutDuringAdmissionWaitAsync(connection);
        await Assert.That(fetch.IsCompleted).IsFalse();
        await Assert.That(control.IsCompleted).IsFalse();
        await Assert.That(connection.IsConnected).IsTrue();

        if (outcome == "cancel")
        {
            await caller.CancelAsync();
            OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await control);
            await Assert.That(exception!.CancellationToken).IsEqualTo(caller.Token);
        }

        memoryPool.Release(64);
        FetchResponse fetchResponse = await fetch.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        fetchResponse.PooledMemoryOwner?.Dispose();
        fetchResponse.ReturnToPool();
        if (outcome == "silent")
        {
            KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
                await control.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            await Assert.That(connection.IsConnected).IsFalse();
        }
        else
        {
            if (outcome == "complete")
            {
                await Assert.That((await control.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).ErrorCode)
                    .IsEqualTo(ErrorCode.None);
            }

            await Assert.That(connection.IsConnected).IsTrue();
        }

        Task<ApiVersionsResponse> SendControl()
        {
            var request = new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" };
            return pipelined
                ? connection.SendPipelinedAsync<ApiVersionsRequest, ApiVersionsResponse>(request, 3, caller.Token)
                : connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(request, 3, caller.Token).AsTask();
        }
    }

    /// <summary>
    /// Waits until the receive loop holds a response that waits for buffer memory. Reports the
    /// error of <paramref name="fetch"/> if it ends first, because the wait can then never start.
    /// </summary>
    private static async Task WaitForResponseAdmissionWaitAsync(
        KafkaConnection connection, Task fetch, CancellationToken cancellationToken)
    {
        while (!connection.IsResponseAdmissionWaiting)
        {
            await ThrowIfCompletedAsync(fetch);
            await Task.Delay(1, cancellationToken);
        }
    }

    /// <summary>
    /// Expires the timeout of one pending request and waits until the request has deferred it.
    /// </summary>
    private static async Task ExpireRequestTimeoutDuringAdmissionWaitAsync(
        KafkaConnection connection, int correlationId, Task response, CancellationToken cancellationToken)
    {
        const int AdmissionTimeoutDeferred = 2;
        PooledPendingRequest request = GetPendingRequest(connection, correlationId);

        // The broker can read a request before the sender arms its deadline. Until then the
        // connection's timeout timer has nothing to expire.
        while (request.DeadlineTimestamp == 0)
        {
            await ThrowIfCompletedAsync(response);
            await Task.Delay(1, cancellationToken);
        }

        // Move the deadline into the past and run the connection's deadline scan, as its
        // timeout timer would once the request timeout elapsed.
        typeof(PooledPendingRequest).GetField("_deadlineTimestamp", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(request, 1L);
        typeof(KafkaConnection).GetMethod("ExpireRequestDeadlines", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [Stopwatch.GetTimestamp()]);
        while ((GetPendingRequestField<int>(request, "_admissionState") & 0xffff) != AdmissionTimeoutDeferred)
        {
            await ThrowIfCompletedAsync(response);
            await Task.Delay(1, cancellationToken);
        }
    }

    /// <summary>
    /// Runs the receive-timeout callback with a deadline in the past. It must not expire the connection.
    /// </summary>
    private static async Task ExpireReceiveTimeoutDuringAdmissionWaitAsync(KafkaConnection connection)
    {
        SetPrivateField(connection, "_receiveTimeoutDeadlineTimestamp", 1L);
        InvokeReceiveTimeout(connection);
        await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);
    }

    private static async Task ThrowIfCompletedAsync(Task response)
    {
        if (response.IsCompleted)
        {
            await response;
            throw new InvalidOperationException("The request completed before the expected admission wait state.");
        }
    }

    private static void UseShortReceiveTimeout(KafkaConnection connection)
    {
        var timeout = TimeSpan.FromMilliseconds(300);
        typeof(ConnectionOptions).GetProperty(nameof(ConnectionOptions.RequestTimeout))!
            .SetValue(GetPrivateField<ConnectionOptions>(connection, "_options"), timeout);
        SetPrivateField(connection, "_receiveTimeoutStopwatchTicks", (long)(timeout.TotalSeconds * Stopwatch.Frequency));
    }

    private static PooledPendingRequest GetPendingRequest(KafkaConnection connection, int correlationId)
    {
        object?[] arguments = [correlationId, null];
        bool found = (bool)typeof(KafkaConnection)
            .GetMethod("TryGetPendingRequest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, arguments)!;
        if (!found)
        {
            throw new InvalidOperationException($"Request {correlationId} is not pending.");
        }

        object entry = arguments[1]!;
        return (PooledPendingRequest)entry.GetType().GetProperty("Request")!.GetValue(entry)!;
    }

    private static T GetPendingRequestField<T>(PooledPendingRequest request, string name)
    {
        FieldInfo field = typeof(PooledPendingRequest).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(PooledPendingRequest), name);
        return (T)field.GetValue(request)!;
    }
}
