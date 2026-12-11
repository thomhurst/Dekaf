using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Dekaf.Networking;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    private const short CoalescingApiVersion = 12;

    [Test]
    [Timeout(30_000)]
    public async Task ConcurrentWrites_WhileWriteLockHeld_ShareOneGatheredSend(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            NetworkStream serverStream = serverClient.GetStream();

            using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(100, seed: 1), CompressionType.None)));
            await holder.WaitUntilHeldAsync(cancellationToken);

            // Mixed contiguous (short payload) and segmented (scatter/gather payload) frames.
            const int QueuedWriterCount = 6;
            var requests = new ProduceRequest[QueuedWriterCount];
            var writes = new Task[QueuedWriterCount];
            for (int i = 0; i < QueuedWriterCount; i++)
            {
                int payloadLength = i % 2 == 0 ? 200 + i : LargePayloadLength + i;
                requests[i] = CreateFireAndForgetRequest(
                    CreatePreparedBatch(CreatePayload(payloadLength, seed: 20 + i), CompressionType.None));
                writes[i] = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                    requests[i],
                    CoalescingApiVersion,
                    cancellationToken).AsTask();
            }

            await WaitForQueuedWritesAsync(connection, QueuedWriterCount, cancellationToken);
            await Assert.That(writes.Any(static write => write.IsCompleted)).IsFalse();

            holder.Release();
            await Task.WhenAll(writes).WaitAsync(cancellationToken);
            await holder.WriteCompleted.WaitAsync(cancellationToken);

            // The holder's frame, then every queued frame intact and unsplit.
            byte[] holderFrame = await ReadRequestFrameAsync(serverStream, cancellationToken);
            await Assert.That(holderFrame.Length).IsLessThan(LargePayloadLength);
            var received = new Dictionary<int, byte[]>();
            for (int i = 0; i < QueuedWriterCount; i++)
            {
                byte[] frame = await ReadRequestFrameAsync(serverStream, cancellationToken);
                received.Add(BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4)), frame);
            }

            var matched = new HashSet<int>();
            foreach ((int correlationId, byte[] frame) in received)
            {
                for (int i = 0; i < QueuedWriterCount; i++)
                {
                    byte[] expected = SerializeContiguous(requests[i], CoalescingApiVersion, correlationId, clientId: null);
                    if (expected.AsSpan(sizeof(int)).SequenceEqual(frame))
                    {
                        matched.Add(i);
                    }
                }
            }

            await Assert.That(matched.Count).IsEqualTo(QueuedWriterCount);

            // The holder hands the lock to one queued writer, which sends the other five with its own.
            await Assert.That(connection.CoalescedSendCount).IsEqualTo(1);
            await Assert.That(connection.CoalescedFrameCount).IsEqualTo(QueuedWriterCount - 1);
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);

            await connection.DisposeAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task QueuedWrite_CancelledBeforeSend_WithdrawsFrameWithoutWritingIt(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            NetworkStream serverStream = serverClient.GetStream();

            using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(100, seed: 2), CompressionType.None)));
            await holder.WaitUntilHeldAsync(cancellationToken);

            using var withdrawCancellation = new CancellationTokenSource();
            Task withdrawn = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(300, seed: 3), CompressionType.None)),
                CoalescingApiVersion,
                withdrawCancellation.Token).AsTask();
            Task kept = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(500, seed: 4), CompressionType.None)),
                CoalescingApiVersion,
                cancellationToken).AsTask();
            await WaitForQueuedWritesAsync(connection, 2, cancellationToken);

            await withdrawCancellation.CancelAsync();
            await Assert.That(async () => await withdrawn).Throws<OperationCanceledException>();

            holder.Release();
            await kept.WaitAsync(cancellationToken);
            await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(700, seed: 5), CompressionType.None)),
                CoalescingApiVersion,
                cancellationToken);

            // The holder's frame, the kept frame and the marker; never the withdrawn 300-byte payload.
            int[] frameLengths = new int[3];
            for (int i = 0; i < frameLengths.Length; i++)
            {
                frameLengths[i] = (await ReadRequestFrameAsync(serverStream, cancellationToken)).Length;
            }

            await Assert.That(frameLengths[1] - frameLengths[0]).IsEqualTo(400);
            await Assert.That(frameLengths[2] - frameLengths[0]).IsEqualTo(600);
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);

            await connection.DisposeAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task QueuedWrites_ConnectionDisposedWhileQueued_FailWithoutWriting(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 6), CompressionType.None)));
            await holder.WaitUntilHeldAsync(cancellationToken);

            var writes = new Task[3];
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                    CreateFireAndForgetRequest(CreatePreparedBatch(
                        CreatePayload(i == 0 ? LargePayloadLength : 100, seed: 30 + i),
                        CompressionType.None)),
                    CoalescingApiVersion,
                    cancellationToken).AsTask();
            }

            await WaitForQueuedWritesAsync(connection, writes.Length, cancellationToken);
            Task disposeTask = connection.DisposeAsync().AsTask();
            holder.Release();

            foreach (Task write in writes)
            {
                await Assert.That(async () => await write).ThrowsException();
            }

            await Assert.That(async () => await holder.WriteCompleted).ThrowsException();
            await disposeTask.WaitAsync(cancellationToken);
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);
            await Assert.That(connection.CoalescedFrameCount).IsEqualTo(0);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [NotInParallel]
    [Timeout(30_000)]
    public async Task ClaimedQueuedWrites_GatheredSendFails_FailEveryClaimedWriter(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(100, seed: 50), CompressionType.None)));
            await holder.WaitUntilHeldAsync(cancellationToken);

            // First in the queue, so the holder hands it the lock; it stalls in its write-started
            // callback after claiming the frames queued behind it and before sending them.
            using var coalescer = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(120, seed: 51), CompressionType.None)));
            await WaitForQueuedWritesAsync(connection, 1, cancellationToken);

            using var claimedCancellation = new CancellationTokenSource();
            Task contiguous = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(300, seed: 52), CompressionType.None)),
                CoalescingApiVersion,
                claimedCancellation.Token).AsTask();
            Task segmented = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 53), CompressionType.None)),
                CoalescingApiVersion,
                cancellationToken).AsTask();
            await WaitForQueuedWritesAsync(connection, 3, cancellationToken);

            holder.Release();
            await holder.WriteCompleted.WaitAsync(cancellationToken);
            await coalescer.WaitUntilHeldAsync(cancellationToken);
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);

            // A claimed frame is part of the send: cancelling its writer no longer withdraws it.
            await claimedCancellation.CancelAsync();
            await Assert.That(contiguous.IsCompleted).IsFalse();

            // Disposal closes the socket under the stalled send, then waits for the stalled
            // request to drain; the hook lets the send run into the closed socket at that point.
            KafkaConnection.PendingRequestDrainStartedTestHook = coalescer.Release;
            Task disposeTask = connection.DisposeAsync().AsTask();

            await Assert.That(async () => await coalescer.WriteCompleted).ThrowsException();
            Exception? contiguousFailure = await CaptureFailureAsync(contiguous);
            Exception? segmentedFailure = await CaptureFailureAsync(segmented);
            await Assert.That(contiguousFailure).IsNotNull();
            await Assert.That(contiguousFailure).IsNotTypeOf<OperationCanceledException>();
            await Assert.That(contiguousFailure).IsNotTypeOf<TaskCanceledException>();
            await Assert.That(segmentedFailure).IsNotNull();
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);
            await Assert.That(connection.CoalescedFrameCount).IsEqualTo(0);
            await disposeTask.WaitAsync(cancellationToken);
        }
        finally
        {
            KafkaConnection.PendingRequestDrainStartedTestHook = null;
            listener.Stop();
        }
    }

    [Test]
    [NotInParallel]
    [Timeout(30_000)]
    public async Task GatheredSend_FailsInLaterSendWindow_StartsFramesPerWindowAndKeepsWrittenFramesSuccessful(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            NetworkStream serverStream = serverClient.GetStream();

            using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(100, seed: 60), CompressionType.None)));
            await holder.WaitUntilHeldAsync(cancellationToken);

            // The first queued writer is handed the lock and sends its own contiguous frame
            // (segment 0) with the fillers (segments 1 to 15), which fill the first send window.
            const int WindowFrames = KafkaConnection.SocketScatterGatherSender.MaximumSegmentsPerSend;
            var written = new Task[WindowFrames];
            for (int i = 0; i < written.Length; i++)
            {
                written[i] = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                    CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(150 + i, seed: 61 + i), CompressionType.None)),
                    CoalescingApiVersion,
                    cancellationToken).AsTask();
                await WaitForQueuedWritesAsync(connection, i + 1, cancellationToken);
            }

            // Segment 16: only the second send window carries this frame.
            using var lateFrame = new WriteLockHolder(connection, CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(120, seed: 90), CompressionType.None)));
            await WaitForQueuedWritesAsync(connection, WindowFrames + 1, cancellationToken);

            holder.Release();
            await holder.WriteCompleted.WaitAsync(cancellationToken);
            await lateFrame.WaitUntilHeldAsync(cancellationToken);

            // The late frame's write-started callback runs only after the first window went out.
            for (int i = 0; i < WindowFrames + 1; i++)
            {
                await ReadRequestFrameAsync(serverStream, cancellationToken);
            }

            await Assert.That(written.Any(static write => write.IsCompleted)).IsFalse();

            // Disposal closes the socket under the stalled second window, so its send fails.
            KafkaConnection.PendingRequestDrainStartedTestHook = lateFrame.Release;
            Task disposeTask = connection.DisposeAsync().AsTask();

            await Assert.That(async () => await lateFrame.WriteCompleted).ThrowsException();
            foreach (Task write in written)
            {
                await write.WaitAsync(cancellationToken);
            }

            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);
            await disposeTask.WaitAsync(cancellationToken);
        }
        finally
        {
            KafkaConnection.PendingRequestDrainStartedTestHook = null;
            listener.Stop();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task ConcurrentWriters_ManyThreads_EveryFrameArrivesWhole(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            NetworkStream serverStream = serverClient.GetStream();

            // One contiguous and one segmented template; each frame must equal its template.
            ProduceRequest[] templates =
            [
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(150, seed: 40), CompressionType.None)),
                CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 41), CompressionType.None))
            ];
            byte[][] expectedBodies = new byte[templates.Length][];
            for (int i = 0; i < templates.Length; i++)
            {
                expectedBodies[i] = SerializeContiguous(templates[i], CoalescingApiVersion, correlationId: 0, clientId: null)
                    .AsSpan(sizeof(int)).ToArray();
            }

            const int WriterCount = 8;
            const int WritesPerWriter = 150;
            var readAll = Task.Run(async () =>
            {
                for (int i = 0; i < WriterCount * WritesPerWriter; i++)
                {
                    byte[] frame = await ReadRequestFrameAsync(serverStream, cancellationToken);
                    BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), 0);
                    bool matches = false;
                    foreach (byte[] expected in expectedBodies)
                    {
                        matches |= expected.AsSpan().SequenceEqual(frame);
                    }

                    if (!matches)
                    {
                        throw new InvalidOperationException($"Frame {i} of {frame.Length} bytes does not match a sent request.");
                    }
                }
            }, cancellationToken);

            using var start = new ManualResetEventSlim();
            var writers = new Task[WriterCount];
            for (int w = 0; w < WriterCount; w++)
            {
                int writer = w;
                writers[w] = Task.Factory.StartNew(() =>
                {
                    start.Wait(cancellationToken);
                    for (int i = 0; i < WritesPerWriter; i++)
                    {
                        connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                                templates[(writer + i) % templates.Length],
                                CoalescingApiVersion,
                                cancellationToken)
                            .AsTask()
                            .GetAwaiter()
                            .GetResult();
                    }
                }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            start.Set();
            await Task.WhenAll(writers).WaitAsync(cancellationToken);
            await readAll.WaitAsync(cancellationToken);
            await Assert.That(connection.QueuedFrameWriteCount).IsEqualTo(0);

            await connection.DisposeAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<Exception?> CaptureFailureAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task WaitForQueuedWritesAsync(
        KafkaConnection connection,
        int expected,
        CancellationToken cancellationToken)
    {
        while (connection.QueuedFrameWriteCount != expected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(5, cancellationToken);
        }
    }

    /// <summary>
    /// Holds the connection's write lock inside a write-started callback, so later writers queue
    /// behind it, until <see cref="Release"/>.
    /// </summary>
    private sealed class WriteLockHolder : IDisposable
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();

        public WriteLockHolder(KafkaConnection connection, ProduceRequest request)
        {
            WriteCompleted = Task.Run(() => ((IKafkaRequestWriteObserverConnection)connection)
                .SendPipelinedWithWriteObservationAfterWriteAsync<ProduceRequest, ProduceResponse>(
                    request,
                    CoalescingApiVersion,
                    () =>
                    {
                        _held.TrySetResult();
                        _release.Wait(TimeSpan.FromSeconds(20));
                    },
                    CancellationToken.None)
                .AsTask());
        }

        /// <summary>Completes once the holder's frame is on the wire, before any response.</summary>
        public Task WriteCompleted
        {
            get;
        }

        public Task WaitUntilHeldAsync(CancellationToken cancellationToken)
        {
            return _held.Task.WaitAsync(cancellationToken);
        }

        public void Release()
        {
            _release.Set();
        }

        // Only releases: a write-started callback may still be about to wait on the event, so it
        // is never disposed. It allocates no wait handle unless one is requested.
        public void Dispose()
        {
            _release.Set();
        }
    }
}
