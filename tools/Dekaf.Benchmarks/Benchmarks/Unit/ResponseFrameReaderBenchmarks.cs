using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Networking;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures <see cref="ResponseFrameReader"/> — the direct-read receive path introduced for
/// issue #1757 that frames responses straight into pooled arrays with exactly one user-space
/// copy (the old path additionally copied every payload from the pipe into the pooled array;
/// see <see cref="ReceiveLoopCopyBenchmark"/> for the isolated cost of that second copy).
///
/// The source stream serves pre-built frames in 64KB slices, mimicking socket receive sizes.
/// Steady-state reads should be allocation-free: frames that complete synchronously never
/// box the async state machine, and payload arrays come from the response buffer pool.
/// Small frames that are complete in the receive buffer are returned as views over it, with
/// no rental or copy; only frames that straddle a receive boundary use the pool.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class ResponseFrameReaderBenchmarks
{
    private const int ReceiveChunkSize = 65_536;

    private PipeMemoryPool _memoryPool = null!;
    private ChunkedReadStream _smallFramesStream = null!;
    private ResponseFrameReader _smallFramesReader = null!;
    private int _smallFrameCount;
    private ChunkedReadStream _splitHeaderFramesStream = null!;
    private ResponseFrameReader _splitHeaderFramesReader = null!;
    private int _splitHeaderFrameCount;
    private ChunkedReadStream _largeFramesStream = null!;
    private ResponseFrameReader _largeFramesReader = null!;
    private int _largeFrameCount;
    private ChunkedReadStream _admittedFramesStream = null!;
    private ResponseFrameReader _admittedFramesReader = null!;
    private FetchBufferMemoryPool _fetchBufferMemory = null!;
    private Func<int, ResponseFrameAdmission> _fetchAdmission = null!;
    private KafkaConnection _admissionConnection = null!;
    private ChunkedReadStream _admittedSmallFramesStream = null!;
    private ResponseFrameReader _admittedSmallFramesReader = null!;
    private byte[] _socketBlob = null!;
    private Socket _sendSocket = null!;
    private Socket _receiveSocket = null!;
    private ResponseFrameReader _socketFramesReader = null!;

    [GlobalSetup]
    public void Setup()
    {
        _memoryPool = new PipeMemoryPool();

        // Producer-ack-like traffic: many small frames per receive chunk.
        (byte[] smallBlob, _smallFrameCount) = BuildFrames(frameCount: 10_000, payloadSize: 100);
        _smallFramesStream = new ChunkedReadStream(smallBlob, ReceiveChunkSize);
        _smallFramesReader = CreateReader(_smallFramesStream);

        // 255-byte wire frames do not divide the 64KB receive chunk, so frame headers keep
        // landing split across the buffer's tail and the reader compacts them before receiving.
        (byte[] splitHeaderBlob, _splitHeaderFrameCount) = BuildFrames(frameCount: 10_000, payloadSize: 251);
        _splitHeaderFramesStream = new ChunkedReadStream(splitHeaderBlob, ReceiveChunkSize);
        _splitHeaderFramesReader = CreateReader(_splitHeaderFramesStream);

        // Fetch-like traffic: 1MB payloads that flow through the direct-fill path.
        (byte[] largeBlob, _largeFrameCount) = BuildFrames(frameCount: 64, payloadSize: 1_048_576);
        _largeFramesStream = new ChunkedReadStream(largeBlob, ReceiveChunkSize);
        _largeFramesReader = CreateReader(_largeFramesStream);

        // Consumer fetch traffic under KIP-81 admission: each frame reserves fetch-buffer
        // memory synchronously, so the measured path never waits. Bind the real connection
        // callback once to include admission completion bookkeeping without reflection per frame.
        _admissionConnection = new KafkaConnection("localhost", 9092);
        Action<bool> admissionWait = typeof(KafkaConnection)
            .GetMethod("OnResponseAdmissionWait", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<bool>>(_admissionConnection);
        _admittedFramesStream = new ChunkedReadStream(largeBlob, ReceiveChunkSize);
        _admittedFramesReader = CreateReader(_admittedFramesStream, admissionWait);
        _admittedSmallFramesStream = new ChunkedReadStream(smallBlob, ReceiveChunkSize);
        _admittedSmallFramesReader = CreateReader(_admittedSmallFramesStream, admissionWait);
        _fetchBufferMemory = new FetchBufferMemoryPool(100L * 1024 * 1024);
        var admission = new ResponseFrameAdmission(_fetchBufferMemory, Discard: false);
        _fetchAdmission = _ => admission;

        // Fetch-like traffic over a real socket, where the number of wakeups per frame matters.
        _socketBlob = largeBlob;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        _receiveSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _receiveSocket.Connect(listener.LocalEndPoint!);
        _sendSocket = listener.Accept();
        _socketFramesReader = new ResponseFrameReader(
            _receiveSocket,
            stream: null,
            receiveBufferSize: ReceiveChunkSize,
            ResponseBufferPool.Default,
            _memoryPool);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _smallFramesReader.Dispose();
        _splitHeaderFramesReader.Dispose();
        _largeFramesReader.Dispose();
        _admittedFramesReader.Dispose();
        _admittedSmallFramesReader.Dispose();
        _socketFramesReader.Dispose();
        _receiveSocket.Dispose();
        _sendSocket.Dispose();
        await _admissionConnection.DisposeAsync();
        _fetchBufferMemory.Dispose();
        _memoryPool.Dispose();
    }

    /// <summary>
    /// Producer-ack-like frames, reported per frame.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 10_000)]
    public async Task<long> SmallFrames_100B()
    {
        return await ReadAllFramesAsync(_smallFramesStream, _smallFramesReader, _smallFrameCount);
    }

    [Benchmark]
    public async Task<long> SplitHeaderFrames_251B()
    {
        return await ReadAllFramesAsync(_splitHeaderFramesStream, _splitHeaderFramesReader, _splitHeaderFrameCount);
    }

    [Benchmark]
    public async Task<long> LargeFrames_1MB()
    {
        return await ReadAllFramesAsync(_largeFramesStream, _largeFramesReader, _largeFrameCount);
    }

    [Benchmark]
    public Task<long> AdmittedFetchFrames_1MB()
    {
        return ReadAdmittedFramesAsync(_admittedFramesStream, _admittedFramesReader, _largeFrameCount);
    }

    [Benchmark(OperationsPerInvoke = 10_000)]
    public Task<long> AdmittedFetchFrames_100B()
    {
        return ReadAdmittedFramesAsync(_admittedSmallFramesStream, _admittedSmallFramesReader, _smallFrameCount);
    }

    /// <summary>
    /// Receives 1 MB frames from a loopback socket. The allocations include the sender's.
    /// </summary>
    [Benchmark]
    public async Task<long> SocketFrames_1MB()
    {
        Task send = SendBlobAsync();
        long totalBytes = await ReadFramesAsync(_socketFramesReader, _largeFrameCount);
        await send;
        return totalBytes;
    }

    private async Task SendBlobAsync()
    {
        ReadOnlyMemory<byte> remaining = _socketBlob;
        while (!remaining.IsEmpty)
        {
            remaining = remaining[await _sendSocket.SendAsync(remaining, SocketFlags.None)..];
        }
    }

    private async Task<long> ReadAdmittedFramesAsync(ChunkedReadStream stream, ResponseFrameReader reader, int count)
    {
        stream.Reset();

        long totalBytes = 0;
        for (int i = 0; i < count; i++)
        {
            BoundedResponseFrame frame = await reader.ReadBoundedFrameAsync(_fetchAdmission);
            if (frame.IsEndOfStream)
            {
                throw new InvalidOperationException("Unexpected EOF");
            }

            totalBytes += frame.Buffer.Length;
            frame.Buffer.Dispose();
            frame.Reservation?.Dispose();
        }

        return totalBytes;
    }

    private ResponseFrameReader CreateReader(ChunkedReadStream stream, Action<bool>? onAdmissionWait = null)
    {
        return new(
            socket: null,
            stream,
            receiveBufferSize: ReceiveChunkSize,
            ResponseBufferPool.Default,
            _memoryPool,
            onAdmissionWait: onAdmissionWait);
    }

    /// <summary>
    /// Reads every frame in the blob. The reader and stream live in <see cref="Setup"/> so
    /// the measured op (and its <c>[MemoryDiagnoser]</c> Allocated column) reflects
    /// steady-state framing only, not pool/reader construction.
    /// </summary>
    private static async Task<long> ReadAllFramesAsync(ChunkedReadStream stream, ResponseFrameReader reader, int expectedFrames)
    {
        stream.Reset();
        return await ReadFramesAsync(reader, expectedFrames);
    }

    private static async Task<long> ReadFramesAsync(ResponseFrameReader reader, int expectedFrames)
    {
        long totalBytes = 0;
        for (int i = 0; i < expectedFrames; i++)
        {
            ResponseFrame frame = await reader.ReadFrameAsync();
            if (frame.IsEndOfStream)
            {
                throw new InvalidOperationException("Unexpected EOF");
            }

            totalBytes += frame.Buffer.Length;
            frame.Buffer.Dispose();
        }

        return totalBytes;
    }

    private static (byte[] Blob, int FrameCount) BuildFrames(int frameCount, int payloadSize)
    {
        int frameLength = 4 + payloadSize;
        byte[] blob = new byte[(long)frameCount * frameLength];
        for (int i = 0; i < frameCount; i++)
        {
            Span<byte> frame = blob.AsSpan(i * frameLength, frameLength);
            BinaryPrimitives.WriteInt32BigEndian(frame, payloadSize);
            BinaryPrimitives.WriteInt32BigEndian(frame[4..], i); // correlation id
            for (int j = 8; j < frameLength; j++)
            {
                frame[j] = (byte)j;
            }
        }

        return (blob, frameCount);
    }

    /// <summary>
    /// Serves a fixed blob in bounded slices, mimicking per-recv sizes from a socket.
    /// Reads complete synchronously so the benchmark isolates framing + copy costs.
    /// </summary>
    private sealed class ChunkedReadStream(byte[] blob, int chunkSize) : Stream
    {
        private int _position;

        public void Reset()
        {
            _position = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => blob.Length;
        public override long Position
        {
            get
            {
                return _position;
            }
            set
            {
                throw new NotSupportedException();
            }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer.AsSpan(offset, count)));
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> destination)
        {
            int count = Math.Min(Math.Min(destination.Length, chunkSize), blob.Length - _position);
            blob.AsSpan(_position, count).CopyTo(destination);
            _position += count;
            return count;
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
}
