using System.Buffers;
using Dekaf.Internal;

namespace Dekaf.Producer;

/// <summary>
/// Pooled, append-only batch storage that rents data in small chunks. Individual records
/// remain contiguous while the completed batch is exposed as a zero-copy sequence.
/// </summary>
internal sealed class IncrementalBatchBuffer
{
    internal const int MinimumChunkSize = 128;
    internal const int MaximumChunkSize = 16 * 1024;

    private const int BufferPoolSize = 1024;
    private const int InitialSegmentPoolSize = 8192;
    private static readonly BufferPool s_buffers = new();
    private static readonly SegmentPool s_segments = new(InitialSegmentPoolSize);
    private static readonly RatchetableArrayPool<byte> s_chunkArrays = new(
        maxArrayLength: 4 * 1024 * 1024,
        initialArraysPerBucket: BatchArena.DefaultPoolSize);

    private ChunkSegment? _head;
    private ChunkSegment? _tail;
    private int _chunkSize;
    private int _length;
    private ChunkSegment? _lastAllocationSegment;
    private int _lastAllocationOffset;
    private int _lastAllocationLength;

    private IncrementalBatchBuffer(int batchSize)
    {
        Reset(batchSize);
    }

    internal int Length => _length;

    internal static void RatchetPoolSize(int liveBatchCount, int batchSize)
    {
        int chunkPoolSize = ComputeChunkPoolSize(liveBatchCount, batchSize);
        s_chunkArrays.RatchetBucketCapacity(chunkPoolSize);
        RatchetSegmentPoolSize(chunkPoolSize);
    }

    internal static int ComputeChunkPoolSize(int liveBatchCount, int batchSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(liveBatchCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        int chunkSize = GetChunkSize(batchSize);
        long chunksPerBatch = Math.Max(1, ((long)batchSize + chunkSize - 1) / chunkSize);
        return checked((int)Math.Min((long)liveBatchCount * chunksPerBatch, int.MaxValue));
    }

    internal static void PreWarm(int count, int batchSize)
    {
        count = Math.Min(BufferPoolSize, count);
        int chunkSize = GetChunkSize(batchSize);
        byte[][] arrays = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            arrays[i] = s_chunkArrays.Pool.Rent(chunkSize);
        }

        for (int i = 0; i < count; i++)
        {
            s_chunkArrays.Pool.Return(arrays[i], clearArray: false);
        }

        s_segments.PreWarm(count);
        s_buffers.PreWarm(count);
    }

    internal int RetainedCapacity
    {
        get
        {
            int capacity = 0;
            for (ChunkSegment? segment = _head; segment is not null; segment = segment.NextSegment)
            {
                capacity = checked(capacity + segment.Buffer.Length);
            }

            return capacity;
        }
    }

    internal static IncrementalBatchBuffer Rent(int batchSize)
    {
        IncrementalBatchBuffer buffer = s_buffers.Rent();
        buffer.Reset(batchSize);
        return buffer;
    }

    internal static void ReturnToPool(IncrementalBatchBuffer buffer)
    {
        buffer.ReturnChunks();
        s_buffers.Return(buffer);
    }

    internal void Allocate(
        int length,
        out byte[] buffer,
        out int bufferOffset,
        out int logicalOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        ChunkSegment? segment = _tail;
        if (segment is null || segment.Capacity - segment.Used < length)
        {
            segment = RentSegment(Math.Max(_chunkSize, length));
            if (_tail is null)
            {
                _head = segment;
            }
            else
            {
                _tail.AttachNext(segment);
                segment.Previous = _tail;
            }

            _tail = segment;
        }

        logicalOffset = _length;
        bufferOffset = segment.Used;
        buffer = segment.Buffer;
        segment.SetUsed(checked(segment.Used + length));
        _length = checked(_length + length);
        _lastAllocationSegment = segment;
        _lastAllocationOffset = bufferOffset;
        _lastAllocationLength = length;
    }

    internal bool TryRewindLastAllocation(int logicalOffset, int length)
    {
        ChunkSegment? segment = _lastAllocationSegment;
        if (segment is null
            || logicalOffset != _length - length
            || length != _lastAllocationLength
            || _lastAllocationOffset + length != segment.Used)
        {
            return false;
        }

        segment.SetUsed(_lastAllocationOffset);
        _length -= length;
        _lastAllocationSegment = null;
        _lastAllocationLength = 0;
        _lastAllocationOffset = 0;

        if (segment.Used == 0)
        {
            ChunkSegment? previous = segment.Previous;
            if (previous is null)
            {
                _head = null;
            }
            else
            {
                previous.DetachNext();
            }

            _tail = previous;
            ReturnSegment(segment);
        }

        return true;
    }

    internal ReadOnlySequence<byte> AsReadOnlySequence()
    {
        if (_head is null || _tail is null || _length == 0)
        {
            return ReadOnlySequence<byte>.Empty;
        }

        for (ChunkSegment? segment = _head; segment is not null; segment = segment.NextSegment)
        {
            segment.CommitMemory();
        }

        return new ReadOnlySequence<byte>(_head, 0, _tail, _tail.Used);
    }

    private void Reset(int batchSize)
    {
        _chunkSize = GetChunkSize(batchSize);
        _length = 0;
        _lastAllocationSegment = null;
        _lastAllocationOffset = 0;
        _lastAllocationLength = 0;
    }

    private static int GetChunkSize(int batchSize)
    {
        return Math.Clamp(Math.Min(MaximumChunkSize, batchSize), MinimumChunkSize, MaximumChunkSize);
    }

    private static void RatchetSegmentPoolSize(int capacity)
    {
        s_segments.RatchetMaxPoolSize(capacity);
    }

    private static ChunkSegment RentSegment(int capacity)
    {
        ChunkSegment segment = s_segments.Rent();
        segment.Initialize(s_chunkArrays.Pool.Rent(capacity));
        return segment;
    }

    private static void ReturnSegment(ChunkSegment segment)
    {
        byte[] buffer = segment.Release();
        s_chunkArrays.Pool.Return(buffer, clearArray: false);
        s_segments.Return(segment);
    }

    private void ReturnChunks()
    {
        ChunkSegment? segment = _head;
        while (segment is not null)
        {
            ChunkSegment? next = segment.NextSegment;
            ReturnSegment(segment);
            segment = next;
        }

        _head = null;
        _tail = null;
        _length = 0;
        _lastAllocationSegment = null;
        _lastAllocationOffset = 0;
        _lastAllocationLength = 0;
    }

    private sealed class ChunkSegment : ReadOnlySequenceSegment<byte>
    {
        internal byte[] Buffer
        {
            get; private set;
        } = [];
        internal int Capacity => Buffer.Length;
        internal int Used
        {
            get; private set;
        }
        internal ChunkSegment? Previous
        {
            get; set;
        }
        internal ChunkSegment? NextSegment => (ChunkSegment?)Next;

        internal void Initialize(byte[] buffer)
        {
            Buffer = buffer;
            Used = 0;
            Previous = null;
            Next = null;
            RunningIndex = 0;
            Memory = buffer.AsMemory(0, 0);
        }

        internal void SetUsed(int used)
        {
            Used = used;
        }

        internal void CommitMemory()
        {
            Memory = Buffer.AsMemory(0, Used);
        }

        internal void AttachNext(ChunkSegment next)
        {
            next.RunningIndex = RunningIndex + Used;
            Next = next;
        }

        internal void DetachNext()
        {
            Next = null;
        }

        internal byte[] Release()
        {
            byte[] buffer = Buffer;
            Buffer = [];
            Used = 0;
            Previous = null;
            Next = null;
            RunningIndex = 0;
            Memory = default;
            return buffer;
        }
    }

    private sealed class BufferPool() : ObjectPool<IncrementalBatchBuffer>(BufferPoolSize)
    {
        protected override IncrementalBatchBuffer Create()
        {
            return new(MinimumChunkSize);
        }

        protected override void Reset(IncrementalBatchBuffer item)
        {
        }
    }

    private sealed class SegmentPool(int maxPoolSize) : ObjectPool<ChunkSegment>(maxPoolSize)
    {
        protected override ChunkSegment Create()
        {
            return new();
        }

        protected override void Reset(ChunkSegment item)
        {
        }
    }
}
