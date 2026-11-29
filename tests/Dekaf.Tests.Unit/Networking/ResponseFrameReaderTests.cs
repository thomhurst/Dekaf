using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// Tests for <see cref="ResponseFrameReader"/>, which frames length-prefixed responses
/// directly from the read source into pooled arrays (one user-space copy, issue #1757).
/// </summary>
public sealed class ResponseFrameReaderTests
{
    [Test]
    public async Task ReadFrameAsync_SingleCompleteFrame_ReturnsCorrelationIdAndPayload()
    {
        byte[] frame = BuildFrame(correlationId: 42, payloadSize: 100);
        using ResponseFrameReader reader = CreateReader(out _, frame);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.IsEndOfStream).IsFalse();
        await Assert.That(result.CorrelationId).IsEqualTo(42);
        await AssertPayloadAsync(result, payloadSize: 100);
    }

    [Test]
    public async Task ReadFrameAsync_MultipleFramesInOneChunk_ReadsSequentially()
    {
        byte[] chunk = Concat(
            BuildFrame(correlationId: 1, payloadSize: 20),
            BuildFrame(correlationId: 2, payloadSize: 30),
            BuildFrame(correlationId: 3, payloadSize: 40));
        using ResponseFrameReader reader = CreateReader(out _, chunk);

        foreach ((int expectedId, int expectedSize) in new[] { (1, 20), (2, 30), (3, 40) })
        {
            ResponseFrame result = await reader.ReadFrameAsync();
            await Assert.That(result.IsEndOfStream).IsFalse();
            await Assert.That(result.CorrelationId).IsEqualTo(expectedId);
            await AssertPayloadAsync(result, expectedSize);
        }
    }

    [Test]
    public async Task ReadFrameAsync_FetchAdmissionsBoundExactAggregateFrameMemory()
    {
        using var pool = new FetchBufferMemoryPool(100);
        byte[] chunk = Concat(
            BuildFrame(correlationId: 1, payloadSize: 60),
            BuildFrame(correlationId: 2, payloadSize: 50));
        using var stream = new ScriptedReadStream([chunk]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        ResponseFrameAdmission GetAdmission(int _)
        {
            return new(pool, Discard: false);
        }

        BoundedResponseFrame first = await reader.ReadBoundedFrameAsync(GetAdmission);
        await Assert.That(pool.UsedBytes).IsEqualTo(60);

        Task<BoundedResponseFrame> secondRead = reader.ReadBoundedFrameAsync(GetAdmission).AsTask();
        await Assert.That(secondRead.IsCompleted).IsFalse();

        first.Buffer.Dispose();
        first.Reservation?.Dispose();
        BoundedResponseFrame second = await secondRead.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(pool.UsedBytes).IsEqualTo(50);

        second.Buffer.Dispose();
        second.Reservation?.Dispose();
        await Assert.That(pool.UsedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ReadBoundedFrameAsync_AbortCancelsMemoryAdmissionWait()
    {
        using var pool = new FetchBufferMemoryPool(100);
        using Dekaf.Protocol.IResponseMemoryReservation existing = await pool.ReserveAsync(100, CancellationToken.None);
        byte[] frame = BuildFrame(correlationId: 1, payloadSize: 60);
        using var stream = new ScriptedReadStream([frame]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        Task<BoundedResponseFrame> read = reader.ReadBoundedFrameAsync(
            _ => new ResponseFrameAdmission(pool, Discard: false)).AsTask();
        await Assert.That(read.IsCompleted).IsFalse();

        reader.Abort();

        await Assert.That(async () => await read).Throws<OperationCanceledException>();
        await Assert.That(pool.UsedBytes).IsEqualTo(100);
    }

    [Test]
    public async Task ReadBoundedFrameAsync_ReportsEveryAdmissionEndAndOnlyWaitsThatBlock()
    {
        using var pool = new FetchBufferMemoryPool(100);
        byte[] chunk = Concat(
            BuildFrame(correlationId: 1, payloadSize: 60),
            BuildFrame(correlationId: 2, payloadSize: 50));
        using var stream = new ScriptedReadStream([chunk]);
        var waits = new List<bool>();
        using ResponseFrameReader reader = CreateAdmissionReader(stream, waits);

        ResponseFrameAdmission GetAdmission(int _)
        {
            return new(pool, Discard: false);
        }

        BoundedResponseFrame first = await reader.ReadBoundedFrameAsync(GetAdmission);
        await Assert.That(string.Join(",", waits)).IsEqualTo("False");

        Task<BoundedResponseFrame> secondRead = reader.ReadBoundedFrameAsync(GetAdmission).AsTask();
        await Assert.That(secondRead.IsCompleted).IsFalse();
        await Assert.That(string.Join(",", waits)).IsEqualTo("False,True");

        first.Buffer.Dispose();
        first.Reservation?.Dispose();
        BoundedResponseFrame second = await secondRead.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join(",", waits)).IsEqualTo("False,True,False");

        second.Buffer.Dispose();
        second.Reservation?.Dispose();
    }

    [Test]
    public async Task ReadBoundedFrameAsync_AbortedAdmissionWaitReportsEnd()
    {
        using var pool = new FetchBufferMemoryPool(100);
        using Dekaf.Protocol.IResponseMemoryReservation existing = await pool.ReserveAsync(100, CancellationToken.None);
        using var stream = new ScriptedReadStream([BuildFrame(correlationId: 1, payloadSize: 60)]);
        var waits = new List<bool>();
        using ResponseFrameReader reader = CreateAdmissionReader(stream, waits);

        Task<BoundedResponseFrame> read = reader.ReadBoundedFrameAsync(
            _ => new ResponseFrameAdmission(pool, Discard: false)).AsTask();
        reader.Abort();

        await Assert.That(async () => await read).Throws<OperationCanceledException>();
        await Assert.That(string.Join(",", waits)).IsEqualTo("True,False");
    }

    private static ResponseFrameReader CreateAdmissionReader(Stream stream, List<bool> waits)
    {
        return new(
            socket: null,
            stream,
            receiveBufferSize: 4096,
            ResponseBufferPool.Default,
            new PipeMemoryPool(),
            onAdmissionWait: waits.Add);
    }

    [Test]
    public async Task ReadFrameAsync_OversizedFetchProgressesOnlyAsSoleReservation()
    {
        using var pool = new FetchBufferMemoryPool(100);
        byte[] frame = BuildFrame(correlationId: 1, payloadSize: 150);
        using var stream = new ScriptedReadStream([frame]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        BoundedResponseFrame result = await reader.ReadBoundedFrameAsync(
            _ => new ResponseFrameAdmission(pool, Discard: false));

        await Assert.That(pool.UsedBytes).IsEqualTo(150);
        result.Buffer.Dispose();
        result.Reservation?.Dispose();
        await Assert.That(pool.UsedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ReadFrameAsync_TransferredFetchBufferHoldsReservationUntilOwnerDisposal()
    {
        using var pool = new FetchBufferMemoryPool(100);
        byte[] frame = BuildFrame(correlationId: 1, payloadSize: 60);
        using var stream = new ScriptedReadStream([frame]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        BoundedResponseFrame result = await reader.ReadBoundedFrameAsync(
            _ => new ResponseFrameAdmission(pool, Discard: false));
        PooledResponseMemory owner = result.Buffer.TransferOwnership(result.Reservation);

        await Assert.That(pool.UsedBytes).IsEqualTo(60);
        owner.Dispose();
        await Assert.That(pool.UsedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ReadFrameAsync_DiscardedFrameUsesNoResponseBufferAndPreservesNextFrame()
    {
        byte[] chunk = Concat(
            BuildFrame(correlationId: 1, payloadSize: 100),
            BuildFrame(correlationId: 2, payloadSize: 20));
        using var stream = new ScriptedReadStream([chunk]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        ResponseFrameAdmission GetAdmission(int correlationId)
        {
            return correlationId == 1
                ? ResponseFrameAdmission.Discarded
                : ResponseFrameAdmission.Unrestricted;
        }

        BoundedResponseFrame discarded = await reader.ReadBoundedFrameAsync(GetAdmission);
        BoundedResponseFrame next = await reader.ReadBoundedFrameAsync(GetAdmission);

        await Assert.That(discarded.IsDiscarded).IsTrue();
        await Assert.That(discarded.CorrelationId).IsEqualTo(1);
        await Assert.That(next.CorrelationId).IsEqualTo(2);
        await AssertPayloadAsync(next, payloadSize: 20);
    }

    [Test]
    public async Task ReadFrameAsync_SizePrefixSplitAcrossReads_AssemblesFrame()
    {
        byte[] frame = BuildFrame(correlationId: 7, payloadSize: 50);
        using ResponseFrameReader reader = CreateReader(out _, frame[..2], frame[2..6], frame[6..]);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.CorrelationId).IsEqualTo(7);
        await AssertPayloadAsync(result, payloadSize: 50);
    }

    [Test]
    public async Task ReadFrameAsync_BodyDeliveredInManyChunks_AssemblesFrame()
    {
        byte[] frame = BuildFrame(correlationId: 9, payloadSize: 1000);
        var chunks = new List<byte[]>();
        for (int offset = 0; offset < frame.Length; offset += 100)
        {
            chunks.Add(frame[offset..Math.Min(offset + 100, frame.Length)]);
        }

        using ResponseFrameReader reader = CreateReader(out _, chunks.ToArray());

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.CorrelationId).IsEqualTo(9);
        await AssertPayloadAsync(result, payloadSize: 1000);
    }

    [Test]
    public async Task ReadFrameAsync_FrameLargerThanReceiveBuffer_DirectFillPreservesPayload()
    {
        // A 16-byte receive buffer forces the bulk of the payload through the
        // direct-into-pooled-array path.
        byte[] frame = BuildFrame(correlationId: 11, payloadSize: 5000);
        using ResponseFrameReader reader = CreateReader(out _, receiveBufferSize: 16, chunks: [frame]);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.CorrelationId).IsEqualTo(11);
        await AssertPayloadAsync(result, payloadSize: 5000);
    }

    [Test]
    public async Task ReadFrameAsync_LargeStreamFrame_UsesNativePooledMemory()
    {
        byte[] frame = BuildFrame(correlationId: 12, payloadSize: ResponseBufferPool.NativeMemoryThresholdBytes);
        using ResponseFrameReader reader = CreateReader(out _, receiveBufferSize: 4096, chunks: [frame]);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.Buffer.UsesNativeMemory).IsTrue();
        await Assert.That(result.CorrelationId).IsEqualTo(12);
        await AssertPayloadAsync(result, ResponseBufferPool.NativeMemoryThresholdBytes);
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReadFrameAsync_LargeSocketFrame_UsesNativePooledMemory(
        CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient();
        ValueTask<TcpClient> acceptTask = listener.AcceptTcpClientAsync(cancellationToken);
        await client.ConnectAsync(endpoint.Address, endpoint.Port, cancellationToken);
        using TcpClient server = await acceptTask;
        using var memoryPool = new PipeMemoryPool();
        using var reader = new ResponseFrameReader(
            client.Client,
            stream: null,
            receiveBufferSize: 4096,
            ResponseBufferPool.Default,
            memoryPool);
        byte[] frame = BuildFrame(correlationId: 13, payloadSize: ResponseBufferPool.NativeMemoryThresholdBytes);

        await server.GetStream().WriteAsync(frame, cancellationToken);
        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.Buffer.UsesNativeMemory).IsTrue();
        await Assert.That(result.CorrelationId).IsEqualTo(13);
        await AssertPayloadAsync(result, ResponseBufferPool.NativeMemoryThresholdBytes);
    }

    [Test]
    public async Task ReadFrameAsync_TrailingPartialFrame_CompletesOnNextChunk()
    {
        byte[] first = BuildFrame(correlationId: 1, payloadSize: 20);
        byte[] second = BuildFrame(correlationId: 2, payloadSize: 20);
        // First chunk: complete first frame + 2 bytes of the second frame's size prefix.
        using ResponseFrameReader reader = CreateReader(out _, Concat(first, second[..2]), second[2..]);

        ResponseFrame resultOne = await reader.ReadFrameAsync();
        ResponseFrame resultTwo = await reader.ReadFrameAsync();

        await Assert.That(resultOne.CorrelationId).IsEqualTo(1);
        await Assert.That(resultTwo.CorrelationId).IsEqualTo(2);
        await AssertPayloadAsync(resultTwo, payloadSize: 20);
    }

    [Test]
    public async Task ReadFrameAsync_EofBeforeAnyData_ReturnsEndOfStream()
    {
        using ResponseFrameReader reader = CreateReader(out _);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.IsEndOfStream).IsTrue();
    }

    [Test]
    public async Task ReadFrameAsync_EofWithPartialSizePrefix_ReturnsEndOfStream()
    {
        using ResponseFrameReader reader = CreateReader(out _, new byte[] { 0, 0 });

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.IsEndOfStream).IsTrue();
    }

    [Test]
    public async Task ReadFrameAsync_EofMidFrameBody_ReturnsEndOfStream()
    {
        byte[] frame = BuildFrame(correlationId: 5, payloadSize: 1000);
        using ResponseFrameReader reader = CreateReader(out _, frame[..200]);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.IsEndOfStream).IsTrue();
    }

    [Test]
    public async Task ReadFrameAsync_EofMidNativeFrame_ReturnsBufferToPool()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        NativeResponseBuffer seeded = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        nint address = seeded.Address;
        seeded.Return();
        byte[] frame = BuildFrame(correlationId: 5, payloadSize: ResponseBufferPool.NativeMemoryThresholdBytes);
        using var stream = new ScriptedReadStream([frame[..200]]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream, responseBufferPool: pool);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.IsEndOfStream).IsTrue();
        NativeResponseBuffer reused = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        await Assert.That(reused.Address).IsEqualTo(address);
        reused.Return();
    }

    [Test]
    public async Task ReadFrameAsync_NegativeFrameSize_ThrowsKafkaException()
    {
        byte[] invalid = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(invalid, -1);
        using ResponseFrameReader reader = CreateReader(out _, invalid);

        KafkaException? thrown = await Assert.ThrowsAsync<KafkaException>(async () => await reader.ReadFrameAsync());

        await Assert.That(thrown!.Message).Contains("Invalid response frame size -1");
    }

    [Test]
    public async Task ReadFrameAsync_FrameSizeAbovePoolLimit_ThrowsKafkaException()
    {
        byte[] frame = BuildFrame(correlationId: 1, payloadSize: 17);
        using var stream = new ScriptedReadStream([frame]);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(
            stream, responseBufferPool: new ResponseBufferPool(maxArrayLength: 16));

        KafkaException? thrown = await Assert.ThrowsAsync<KafkaException>(async () => await reader.ReadFrameAsync());

        await Assert.That(thrown!.Message).Contains("Invalid response frame size 17");
    }

    [Test]
    public async Task ReadFrameAsync_MaxCorrelationId_Preserved()
    {
        byte[] frame = BuildFrame(int.MaxValue, payloadSize: 10);
        using ResponseFrameReader reader = CreateReader(out _, frame);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.CorrelationId).IsEqualTo(int.MaxValue);
    }

    [Test]
    public async Task ReadFrameAsync_InvokesBytesReceivedCallbackPerRead()
    {
        byte[] frame = BuildFrame(correlationId: 3, payloadSize: 300);
        using var stream = new ScriptedReadStream([frame[..100], frame[100..]]);
        var observed = new List<int>();
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream, onBytesReceived: observed.Add);

        ResponseFrame result = await reader.ReadFrameAsync();

        await Assert.That(result.CorrelationId).IsEqualTo(3);
        await Assert.That(observed.Sum()).IsEqualTo(frame.Length);
    }

    [Test]
    public async Task Abort_WithPendingRead_FaultsTheRead()
    {
        using var stream = new ScriptedReadStream([], blockAfterChunks: true);
        using ResponseFrameReader reader = ResponseFrameTestHelpers.CreateReader(stream);

        Task<ResponseFrame> readTask = reader.ReadFrameAsync().AsTask();
        await stream.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        reader.Abort();

        await Assert.That(async () => await readTask.WaitAsync(TimeSpan.FromSeconds(5)))
            .ThrowsException();
    }

    [Test]
    public void Dispose_IsIdempotent()
    {
        ResponseFrameReader reader = CreateReader(out _, BuildFrame(1, 10));

        reader.Dispose();
        reader.Dispose();
    }

    [Test]
    public async Task ValidateResponseFrameSize_RejectsInvalidSizes()
    {
        foreach (int size in new[] { int.MinValue, -1, 0, 3, 17, int.MaxValue })
        {
            await Assert.That(() => ConnectionHelper.ValidateResponseFrameSize(size, maxFrameSize: 16))
                .Throws<KafkaException>();
        }
    }

    [Test]
    public void ValidateResponseFrameSize_AllowsMinimumAndMaximumSizes()
    {
        ConnectionHelper.ValidateResponseFrameSize(frameSize: 4, maxFrameSize: 16);
        ConnectionHelper.ValidateResponseFrameSize(frameSize: 16, maxFrameSize: 16);
    }

    private static ResponseFrameReader CreateReader(
        out ScriptedReadStream stream,
        params byte[][] chunks)
    {
        return CreateReader(out stream, receiveBufferSize: 4096, chunks);
    }

    private static ResponseFrameReader CreateReader(
        out ScriptedReadStream stream,
        int receiveBufferSize,
        byte[][] chunks)
    {
        stream = new ScriptedReadStream(chunks);
        return ResponseFrameTestHelpers.CreateReader(stream, receiveBufferSize);
    }

    private static byte[] BuildFrame(int correlationId, int payloadSize)
    {
        return ResponseFrameTestHelpers.BuildFrame(correlationId, payloadSize);
    }

    private static async Task AssertPayloadAsync(ResponseFrame result, int payloadSize)
    {
        await AssertPayloadAsync(result.Buffer, payloadSize);
    }

    private static async Task AssertPayloadAsync(BoundedResponseFrame result, int payloadSize)
    {
        await AssertPayloadAsync(result.Buffer, payloadSize);
        result.Reservation?.Dispose();
    }

    private static async Task AssertPayloadAsync(PooledResponseBuffer buffer, int payloadSize)
    {
        ReadOnlyMemory<byte> payload = buffer.Data;
        await Assert.That(payload.Length).IsEqualTo(payloadSize);

        // Skip the correlation id; the remaining bytes carry BuildFrame's pattern
        // (offset by the 4-byte size prefix that is not part of the payload).
        for (int i = 4; i < payloadSize; i++)
        {
            byte expected = (byte)((i + 4) % 251);
            byte actual = payload.Span[i];
            if (actual != expected)
            {
                throw new InvalidOperationException(
                    $"Payload mismatch at offset {i}: expected {expected}, actual {actual}");
            }
        }

        buffer.Dispose();
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        byte[] combined = new byte[chunks.Sum(static c => c.Length)];
        int offset = 0;
        foreach (byte[] chunk in chunks)
        {
            chunk.CopyTo(combined, offset);
            offset += chunk.Length;
        }

        return combined;
    }
}

/// <summary>
/// Shared construction helpers for <see cref="ResponseFrameReader"/> tests, so the
/// frame-encoding convention and the reader wiring live in exactly one place.
/// </summary>
internal static class ResponseFrameTestHelpers
{
    private static readonly PipeMemoryPool s_sharedMemoryPool = new();

    public static ResponseFrameReader CreateReader(
        Stream stream,
        int receiveBufferSize = 4096,
        ResponseBufferPool? responseBufferPool = null,
        Action<int>? onBytesReceived = null)
    {
        return new(
            socket: null,
            stream,
            receiveBufferSize,
            responseBufferPool ?? ResponseBufferPool.Default,
            s_sharedMemoryPool,
            onBytesReceived);
    }

    /// <summary>
    /// Builds a length-prefixed response frame: 4-byte size, 4-byte correlation id, then a
    /// deterministic byte pattern.
    /// </summary>
    public static byte[] BuildFrame(int correlationId, int payloadSize)
    {
        byte[] frame = new byte[4 + payloadSize];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, payloadSize);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), correlationId);
        for (int i = 8; i < frame.Length; i++)
        {
            frame[i] = (byte)(i % 251);
        }

        return frame;
    }
}

/// <summary>
/// A read-only stream that serves queued chunks. Each read returns at most the
/// requested byte count (never discarding chunk remainders), mirroring socket
/// semantics. After the chunks are exhausted it either reports EOF or blocks
/// until disposed (to simulate an idle connection).
/// </summary>
internal sealed class ScriptedReadStream(
    byte[][] chunks,
    bool blockAfterChunks = false,
    bool runContinuationsAsynchronously = true) : Stream
{
    private readonly Queue<byte[]> _chunks = new(chunks);
    private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _disposed = new(
        runContinuationsAsynchronously
            ? TaskCreationOptions.RunContinuationsAsynchronously
            : TaskCreationOptions.None);
    private byte[]? _current;
    private int _currentOffset;

    public Task ReadStarted => _readStarted.Task;

    public bool IsDisposed => _disposed.Task.IsCompleted;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get
        {
            throw new NotSupportedException();
        }
        set
        {
            throw new NotSupportedException();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _readStarted.TrySetResult();

        if (_current is null || _currentOffset == _current.Length)
        {
            while (!_chunks.TryDequeue(out _current))
            {
                if (!blockAfterChunks)
                {
                    return 0; // EOF
                }

                await _disposed.Task.WaitAsync(cancellationToken);
                throw new ObjectDisposedException(nameof(ScriptedReadStream));
            }

            _currentOffset = 0;
        }

        int count = Math.Min(buffer.Length, _current.Length - _currentOffset);
        _current.AsMemory(_currentOffset, count).CopyTo(buffer);
        _currentOffset += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    }

    protected override void Dispose(bool disposing)
    {
        _disposed.TrySetResult();
        base.Dispose(disposing);
    }

    public override void Flush()
    {
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }
    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }
    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}
