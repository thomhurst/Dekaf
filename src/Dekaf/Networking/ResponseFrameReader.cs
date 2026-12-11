using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dekaf.Protocol;

namespace Dekaf.Networking;

/// <summary>
/// Reads length-prefixed Kafka response frames directly from the connection's read source
/// (the raw <see cref="Socket"/> for plain TCP, the <c>SslStream</c> for TLS) into pooled
/// response storage.
/// <para/>
/// <b>Why not a Pipe?</b> The previous receive path pumped socket bytes into a
/// <c>System.IO.Pipelines.Pipe</c> and then copied every frame out of the pipe's segments
/// into a pooled response array — a second full-payload memcpy on top of the kernel→user
/// copy. At consumer throughput that copy was the single largest Dekaf-only per-byte cost
/// (issue #1757). This reader keeps exactly one user-space copy, matching librdkafka:
/// once a frame's 4-byte size prefix is known, the frame body is received straight into
/// the pooled response array.
/// <para/>
/// Small frames (producer acks, heartbeats) are still batched through an internal receive
/// buffer so one socket read can carry many frames; only the portion of a frame that
/// extends past the buffered bytes is received directly into the frame's array. The
/// internal buffer is fully drained before a direct fill starts, and direct fills never
/// request more than the frame's remaining bytes, so the source is never over-read.
/// <para/>
/// <b>Wakeups:</b> a large frame arrives in many small pieces, and each piece that wakes the
/// receive loop costs a thread-pool dispatch and keeps a pool worker spinning (issue #4729).
/// On Linux and macOS, plain sockets therefore raise <c>SO_RCVLOWAT</c> while a large frame
/// body is received, so the loop wakes once per chunk instead of once per piece. See
/// <see cref="AdjustLowWaterMark"/>.
/// <para/>
/// <b>Threading:</b> single consumer — only the connection's receive loop calls
/// <see cref="ReadFrameAsync"/>. Source reads are not cancellable; <see cref="Abort"/>
/// cancels admission waits and interrupts an in-flight source read.
/// </summary>
internal sealed class ResponseFrameReader : IDisposable
{
    /// <summary>
    /// Smallest remaining frame body that raises the low-water mark. Smaller bodies arrive in
    /// few reads, so the socket-option calls would cost more than the wakeups they save.
    /// </summary>
    private const int LowWaterMarkThresholdBytes = 64 * 1024;

    /// <summary>Upper bound of the low-water mark.</summary>
    internal const int MaxLowWaterMarkBytes = 256 * 1024;

    private const int DefaultLowWaterMarkBytes = 1;

    private readonly Socket? _socket;
    private readonly Stream? _stream;
    private readonly ResponseBufferPool _responseBufferPool;
    private readonly Action<int>? _onBytesReceived;
    private readonly Action<bool>? _onAdmissionWait;
    private readonly CancellationTokenSource _abortCts = new();

    private IMemoryOwner<byte>? _bufferOwner;
    private readonly Memory<byte> _buffer;
    // The array behind _buffer, when it has one, so ReadFrameAsync can return buffered frames
    // as views. Null when the memory pool hands out non-array memory.
    private readonly byte[]? _bufferArray;
    private readonly int _bufferArrayOffset;
    private int _start;
    private int _end;

    // In-progress frame assembly state. Kept in fields (not locals) so that an EOF or a
    // faulted read mid-frame can release pooled storage via AbandonInProgressFrame.
    private byte[]? _frameArray;
    private NativeResponseBuffer? _nativeFrame;
    private IResponseMemoryReservation? _frameReservation;
    private int _frameSize;
    private int _frameFilled;

    // Receive-loop only. Null when the source or platform does not use a low-water mark.
    private byte[]? _socketOptionBuffer;
    private int _lowWaterMark = DefaultLowWaterMarkBytes;
    private int _frameLowWaterMarkLimit;

    private int _aborted;
    private bool _readInFlight;

    /// <param name="socket">The socket to receive from (plain TCP), or the socket underlying
    /// <paramref name="stream"/> (TLS) so <see cref="Abort"/> can close it without blocking.
    /// May be null in tests that read from a stream only.</param>
    /// <param name="stream">When non-null, reads go through this stream (TLS decryption
    /// requires the Stream abstraction). When null, reads go directly to the socket.</param>
    /// <param name="onAdmissionWait">Invoked with <see langword="true"/> before an asynchronous
    /// admission wait and <see langword="false"/> after every admission, including synchronous
    /// reservations. No source reads happen during the wait.</param>
    public ResponseFrameReader(
        Socket? socket,
        Stream? stream,
        int receiveBufferSize,
        ResponseBufferPool responseBufferPool,
        MemoryPool<byte> memoryPool,
        Action<int>? onBytesReceived = null,
        Action<bool>? onAdmissionWait = null)
    {
        if (socket is null && stream is null)
        {
            throw new ArgumentException("Either a socket or a stream is required.");
        }

        _socket = socket;
        _stream = stream;
        _responseBufferPool = responseBufferPool;
        _onBytesReceived = onBytesReceived;
        _onAdmissionWait = onAdmissionWait;
        _bufferOwner = memoryPool.Rent(receiveBufferSize);
        _buffer = _bufferOwner.Memory;
        if (MemoryMarshal.TryGetArray<byte>(_buffer, out ArraySegment<byte> bufferSegment))
        {
            _bufferArray = bufferSegment.Array;
            _bufferArrayOffset = bufferSegment.Offset;
        }

#if NET
        // Not for TLS: SslStream reads whole TLS records, whose boundaries do not match the
        // frame's, so a mark derived from the frame could wait for bytes that never arrive.
        if (stream is null && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            _socketOptionBuffer = new byte[sizeof(int)];
        }
#endif
    }

    private int BufferedByteCount => _end - _start;

    /// <summary>
    /// Moves an incomplete frame header to the start of the receive buffer before the next
    /// receive, so the receive gets the whole buffer instead of the few bytes left at its end.
    /// Only called while fewer than <see cref="ConnectionHelper.MinimumResponseFrameSize"/>
    /// bytes are buffered, so it copies a handful of bytes at most.
    /// </summary>
    private void CompactBufferedBytes()
    {
        if (_start == 0)
        {
            return;
        }

        _buffer.Span[_start.._end].CopyTo(_buffer.Span);
        _end -= _start;
        _start = 0;
    }

    /// <summary>
    /// Reads the next complete response frame. Returns an end-of-stream result when the
    /// remote peer closes the connection (a partial frame at EOF is discarded — its pooled
    /// array is returned and the caller fails all pending requests). Throws
    /// <see cref="Errors.KafkaException"/> for invalid frame sizes and propagates I/O
    /// failures (including reads faulted by <see cref="Abort"/>).
    /// <para/>
    /// A frame that is already complete in the receive buffer is returned as a view over that
    /// buffer (<see cref="ResponseFrame.IsBufferedView"/>), without renting or copying. The view
    /// is valid only until the next call; a caller that keeps the frame longer copies it first.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    public async ValueTask<ResponseFrame> ReadFrameAsync()
    {
        if (_frameArray is null && _nativeFrame is null)
        {
            // Accumulate the 4-byte size prefix through the internal buffer. Only ever
            // buffers ahead within the current receive.
            while (BufferedByteCount < 4)
            {
                CompactBufferedBytes();

                int read = await ReadSourceAsync(_buffer[_end..]).ConfigureAwait(false);
                if (read == 0)
                {
                    return ResponseFrame.EndOfStream;
                }

                _end += read;
            }

            int frameSize = BinaryPrimitives.ReadInt32BigEndian(_buffer.Span[_start..]);
            ConnectionHelper.ValidateResponseFrameSize(frameSize, _responseBufferPool.MaxArrayLength);
            _start += 4;

            if (frameSize <= BufferedByteCount
                && frameSize < ResponseBufferPool.NativeMemoryThresholdBytes
                && _bufferArray is not null)
            {
                return ReadBufferedFrameView(frameSize);
            }

            if (frameSize >= ResponseBufferPool.NativeMemoryThresholdBytes)
            {
                _nativeFrame = _responseBufferPool.RentNative(frameSize);
            }
            else
            {
                _frameArray = _responseBufferPool.Pool.Rent(frameSize);
            }

            _frameSize = frameSize;

            // Copy whatever part of the payload is already buffered.
            int buffered = Math.Min(frameSize, BufferedByteCount);
            _buffer.Span.Slice(_start, buffered).CopyTo(FrameMemory.Span);
            _start += buffered;
            _frameFilled = buffered;

            if (_start == _end)
            {
                _start = 0;
                _end = 0;
            }
        }

        // Receive the remainder directly into pooled storage. ReadSourceAsync handles
        // the netstandard2.0 TLS compatibility case without affecting plain sockets.
        while (_frameFilled < _frameSize)
        {
            AdjustLowWaterMark(_frameSize - _frameFilled);
            int read = await ReadSourceAsync(FrameMemory.Slice(_frameFilled, _frameSize - _frameFilled))
                .ConfigureAwait(false);
            if (read == 0)
            {
                // EOF mid-frame: discard the partial frame; the caller fails pending requests.
                AbandonInProgressFrame();
                return ResponseFrame.EndOfStream;
            }

            _frameFilled += read;
        }

        ResetLowWaterMark();

        int correlationId = BinaryPrimitives.ReadInt32BigEndian(FrameMemory.Span);
        PooledResponseBuffer response = _nativeFrame is not null
            ? new PooledResponseBuffer(_nativeFrame, _frameSize)
            : new PooledResponseBuffer(_frameArray!, _frameSize, isPooled: true, pool: _responseBufferPool);
        _nativeFrame = null;
        _frameArray = null;
        return ResponseFrame.ForResponse(correlationId, response);
    }

    /// <summary>
    /// Consumes a frame that is complete in the receive buffer and returns a view over it. The
    /// bytes stay in place until the next read: only a later receive or compaction, both of
    /// which run inside the next <see cref="ReadFrameAsync"/>, writes to the buffer.
    /// </summary>
    private ResponseFrame ReadBufferedFrameView(int frameSize)
    {
        int payloadStart = _start;
        _start += frameSize;
        if (_start == _end)
        {
            _start = 0;
            _end = 0;
        }

        int correlationId = BinaryPrimitives.ReadInt32BigEndian(_buffer.Span[payloadStart..]);
        return ResponseFrame.ForResponse(
            correlationId,
            new PooledResponseBuffer(_bufferArray!, frameSize, isPooled: false, _bufferArrayOffset + payloadStart));
    }

    /// <summary>
    /// Reads a frame after exact-size admission. Kept separate from <see cref="ReadFrameAsync"/>
    /// so producer and coordinator-only connections retain their unchanged framing fast path.
    /// </summary>
#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    public async ValueTask<BoundedResponseFrame> ReadBoundedFrameAsync(
        Func<int, ResponseFrameAdmission> getAdmission)
    {
        if (_frameArray is null && _nativeFrame is null)
        {
            while (BufferedByteCount < 4)
            {
                CompactBufferedBytes();

                int read = await ReadSourceAsync(_buffer[_end..]).ConfigureAwait(false);
                if (read == 0)
                {
                    return BoundedResponseFrame.EndOfStream;
                }

                _end += read;
            }

            int frameSize = BinaryPrimitives.ReadInt32BigEndian(_buffer.Span[_start..]);
            ConnectionHelper.ValidateResponseFrameSize(frameSize, _responseBufferPool.MaxArrayLength);
            _start += 4;

            while (BufferedByteCount < ConnectionHelper.MinimumResponseFrameSize)
            {
                CompactBufferedBytes();

                int read = await ReadSourceAsync(_buffer[_end..]).ConfigureAwait(false);
                if (read == 0)
                {
                    return BoundedResponseFrame.EndOfStream;
                }

                _end += read;
            }

            int frameCorrelationId = BinaryPrimitives.ReadInt32BigEndian(_buffer.Span[_start..]);
            ResponseFrameAdmission admission = getAdmission(frameCorrelationId);
            if (admission.Discard)
            {
                if (!await DiscardFrameAsync(frameSize).ConfigureAwait(false))
                {
                    return BoundedResponseFrame.EndOfStream;
                }

                return BoundedResponseFrame.ForDiscarded(frameCorrelationId);
            }

            if (admission.MemoryPool is not null)
            {
                try
                {
                    ValueTask<IResponseMemoryReservation> reserveTask = admission.MemoryPool.ReserveAsync(frameSize, _abortCts.Token);
                    if (reserveTask.IsCompleted)
                    {
                        _frameReservation = reserveTask.GetAwaiter().GetResult();
                    }
                    else
                    {
                        _onAdmissionWait?.Invoke(true);
                        _frameReservation = await reserveTask.ConfigureAwait(false);
                    }
                }
                finally
                {
                    _onAdmissionWait?.Invoke(false);
                }
            }

            if (frameSize >= ResponseBufferPool.NativeMemoryThresholdBytes)
            {
                _nativeFrame = _responseBufferPool.RentNative(frameSize);
            }
            else
            {
                _frameArray = _responseBufferPool.Pool.Rent(frameSize);
            }

            _frameSize = frameSize;

            int buffered = Math.Min(frameSize, BufferedByteCount);
            _buffer.Span.Slice(_start, buffered).CopyTo(FrameMemory.Span);
            _start += buffered;
            _frameFilled = buffered;

            if (_start == _end)
            {
                _start = 0;
                _end = 0;
            }
        }

        while (_frameFilled < _frameSize)
        {
            AdjustLowWaterMark(_frameSize - _frameFilled);
            int read = await ReadSourceAsync(FrameMemory.Slice(_frameFilled, _frameSize - _frameFilled))
                .ConfigureAwait(false);
            if (read == 0)
            {
                AbandonInProgressFrame();
                return BoundedResponseFrame.EndOfStream;
            }

            _frameFilled += read;
        }

        ResetLowWaterMark();

        int correlationId = BinaryPrimitives.ReadInt32BigEndian(FrameMemory.Span);
        PooledResponseBuffer response = _nativeFrame is not null
            ? new PooledResponseBuffer(_nativeFrame, _frameSize)
            : new PooledResponseBuffer(_frameArray!, _frameSize, isPooled: true, pool: _responseBufferPool);
        IResponseMemoryReservation? reservation = _frameReservation;
        _nativeFrame = null;
        _frameArray = null;
        _frameReservation = null;
        return BoundedResponseFrame.ForResponse(correlationId, response, reservation);
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<bool> DiscardFrameAsync(int frameSize)
    {
        int buffered = Math.Min(frameSize, BufferedByteCount);
        _start += buffered;
        int remaining = frameSize - buffered;

        if (_start == _end)
        {
            _start = 0;
            _end = 0;
        }

        while (remaining > 0)
        {
            int read = await ReadSourceAsync(_buffer[..Math.Min(_buffer.Length, remaining)])
                .ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            remaining -= read;
        }

        return true;
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<int> ReadSourceAsync(Memory<byte> destination)
    {
        int read;
        Volatile.Write(ref _readInFlight, true);
        try
        {
#if NETSTANDARD2_0
            // Polyfill's Stream.ReadAsync(Memory<byte>) drops data when Memory is backed by
            // a MemoryManager instead of an array. TLS on the netstandard asset therefore
            // reads through the existing small receive buffer before copying into native
            // frame storage. Plain sockets and modern target frameworks remain direct-fill.
            if (_stream is not null && _nativeFrame is not null)
            {
                Debug.Assert(BufferedByteCount == 0);
                Memory<byte> intermediate = _buffer[..Math.Min(_buffer.Length, destination.Length)];
                read = await _stream.ReadAsync(intermediate).ConfigureAwait(false);
                intermediate.Span[..read].CopyTo(destination.Span);
            }
            else
#endif
            {
                read = _stream is not null
                    ? await _stream.ReadAsync(destination).ConfigureAwait(false)
                    : await _socket!.ReceiveAsync(destination, SocketFlags.None).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _readInFlight, false);
        }

        if (read > 0)
        {
            _onBytesReceived?.Invoke(read);
        }

        return read;
    }

    /// <summary>
    /// Sets how many bytes must be queued before the socket reports itself readable, for a
    /// frame body that still needs <paramref name="remaining"/> bytes. The mark is never above:
    /// <list type="bullet">
    /// <item>the remaining bytes, because the broker may send nothing after this frame;</item>
    /// <item>half the socket's receive buffer, because a buffer that fills up below the mark
    /// closes the TCP window and stalls the transfer.</item>
    /// </list>
    /// Once fewer than <see cref="LowWaterMarkThresholdBytes"/> remain, the mark goes straight
    /// back to the default instead of shrinking with the tail: like a small body, the tail
    /// arrives in few reads. Costs one option read and two or three option writes per large
    /// frame, and one comparison per read for every other frame.
    /// </summary>
    private void AdjustLowWaterMark(int remaining)
    {
        if (_lowWaterMark == DefaultLowWaterMarkBytes)
        {
            if (remaining < LowWaterMarkThresholdBytes || _socketOptionBuffer is null)
            {
                return;
            }

            // The kernel resizes the receive buffer as the transfer speeds up or slows down,
            // so read its size again for every frame.
            _frameLowWaterMarkLimit = Math.Min(GetReceiveBufferSize() / 2, MaxLowWaterMarkBytes);
        }

        int mark = GetFrameLowWaterMark(remaining, _frameLowWaterMarkLimit);
        if (mark != _lowWaterMark)
        {
            SetLowWaterMark(mark);
        }
    }

    /// <summary>
    /// The low-water mark for a frame body that still needs <paramref name="remaining"/> bytes,
    /// given the frame's <paramref name="limit"/>: the default below
    /// <see cref="LowWaterMarkThresholdBytes"/>, otherwise the smaller of the two.
    /// </summary>
    internal static int GetFrameLowWaterMark(int remaining, int limit)
    {
        return remaining < LowWaterMarkThresholdBytes
            ? DefaultLowWaterMarkBytes
            : Math.Max(DefaultLowWaterMarkBytes, Math.Min(remaining, limit));
    }

    /// <summary>
    /// Makes the socket readable on any byte again. Must run before the next size prefix is
    /// read: a small response would otherwise never wake the receive loop.
    /// </summary>
    private void ResetLowWaterMark()
    {
        if (_lowWaterMark != DefaultLowWaterMarkBytes)
        {
            SetLowWaterMark(DefaultLowWaterMarkBytes);
        }
    }

    private int GetReceiveBufferSize()
    {
        // The byte[] overload does not box the value, unlike Socket.ReceiveBufferSize.
        _socket!.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer, _socketOptionBuffer!);
        return MemoryMarshal.Read<int>(_socketOptionBuffer);
    }

    private void SetLowWaterMark(int mark)
    {
        try
        {
            _socket!.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveLowWater, mark);
            _lowWaterMark = mark;
        }
        catch (SocketException) when (_lowWaterMark == DefaultLowWaterMarkBytes)
        {
            // The option is an optimization, so a system that rejects it keeps the default mark.
            // A failure to lower a raised mark is not caught: the connection could stall.
            _socketOptionBuffer = null;
        }
    }

    /// <summary>
    /// Cancels any response-memory admission wait and faults any in-flight or future source
    /// read. Idempotent and thread-safe; called from the receive-timeout timer and from
    /// disposal. Source reads are deliberately not cancellable — closing the socket aborts
    /// a pending receive on all platforms without blocking the caller, the same wake-up
    /// mechanism the old read pump relied on for teardown. For stream-only readers (tests)
    /// the stream is disposed instead, the one case where this class touches the source's
    /// lifetime.
    /// </summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _aborted, 1) != 0)
        {
            return;
        }

        try
        {
            _abortCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Dispose completed before a concurrent late abort.
        }

        try
        {
            if (_socket is not null)
            {
                _socket.Close(0);
            }
            else
            {
                _stream!.Dispose();
            }
        }
        catch
        {
            // Already closed/disposed — nothing left to wake.
        }
    }

    /// <summary>
    /// Returns pooled buffers. Safe to call after the receive loop has exited. If a source
    /// read is somehow still in flight (hung teardown), buffers are deliberately leaked to
    /// the GC instead of being recycled while the read could still write into them.
    /// Does not dispose the socket/stream — the connection owns those (see <see cref="Abort"/>
    /// for the stream-only exception).
    /// </summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _readInFlight))
        {
            return;
        }

        AbandonInProgressFrame();
        _bufferOwner?.Dispose();
        _bufferOwner = null;
        _abortCts.Dispose();
    }

    private void AbandonInProgressFrame()
    {
        byte[]? frameArray = _frameArray;
        NativeResponseBuffer? nativeFrame = _nativeFrame;
        IResponseMemoryReservation? frameReservation = _frameReservation;
        _frameArray = null;
        _nativeFrame = null;
        _frameReservation = null;
        try
        {
            if (frameArray is not null)
            {
                _responseBufferPool.Pool.Return(frameArray);
            }

            nativeFrame?.Return();
        }
        finally
        {
            frameReservation?.Dispose();
        }
    }

    private Memory<byte> FrameMemory => _nativeFrame is not null
        ? _nativeFrame.Memory
        : _frameArray.AsMemory();
}

/// <summary>
/// Result of <see cref="ResponseFrameReader.ReadFrameAsync"/>: either a complete response
/// frame (correlation id + payload) or an end-of-stream marker. The payload is pooled storage
/// the caller owns, or a view over the reader's receive buffer (<see cref="IsBufferedView"/>)
/// that is valid only until the next read.
/// </summary>
internal readonly record struct ResponseFrame(
    bool IsEndOfStream,
    int CorrelationId,
    PooledResponseBuffer Buffer)
{
    public static ResponseFrame EndOfStream => new(IsEndOfStream: true, 0, default);

    /// <summary>
    /// True when <see cref="Buffer"/> is a view over the reader's receive buffer rather than
    /// pooled storage. Disposing a view is a no-op.
    /// </summary>
    public bool IsBufferedView => !IsEndOfStream && !Buffer.IsPooled;

    public static ResponseFrame ForResponse(int correlationId, PooledResponseBuffer buffer)
    {
        return new(IsEndOfStream: false, correlationId, buffer);
    }
}

internal readonly record struct BoundedResponseFrame(
    bool IsEndOfStream,
    bool IsDiscarded,
    int CorrelationId,
    PooledResponseBuffer Buffer,
    IResponseMemoryReservation? Reservation)
{
    public static BoundedResponseFrame EndOfStream => new(
        IsEndOfStream: true,
        IsDiscarded: false,
        0,
        default,
        null);

    public static BoundedResponseFrame ForResponse(
        int correlationId,
        PooledResponseBuffer buffer,
        IResponseMemoryReservation? reservation)
    {
        return new(IsEndOfStream: false, IsDiscarded: false, correlationId, buffer, reservation);
    }

    public static BoundedResponseFrame ForDiscarded(int correlationId)
    {
        return new(IsEndOfStream: false, IsDiscarded: true, correlationId, default, null);
    }
}

internal readonly record struct ResponseFrameAdmission(
    IResponseMemoryPool? MemoryPool,
    bool Discard)
{
    public static ResponseFrameAdmission Unrestricted => new(null, false);
    public static ResponseFrameAdmission Discarded => new(null, true);
}
