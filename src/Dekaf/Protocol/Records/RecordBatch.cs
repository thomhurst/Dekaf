using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;
#endif
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Internal;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Protocol.Records;

/// <summary>
/// Reusable buffer writer backed by ArrayPool. Two memory management mechanisms:
/// 1. Hard cap: buffers exceeding the configured max retained size are returned to the pool
///    and replaced with a fresh initial-size buffer on every Clear().
/// 2. Adaptive shrink: every ShrinkCheckInterval (64) clears, if peak usage was below
///    half the buffer size, the buffer is downsized to 2x peak (minimum _initialCapacity).
/// </summary>
internal sealed class PooledReusableBufferWriter : IBufferWriter<byte>, IDisposable
{
    /// <summary>
    /// Default maximum buffer size to retain across reuses (1MB).
    /// </summary>
    private const int DefaultMaxRetainedBufferSize = 1 * 1024 * 1024;

    /// <summary>
    /// Number of Clear() calls between shrink checks. Must be a power of two for fast modulo.
    /// </summary>
    private const int ShrinkCheckInterval = 64;

    private byte[] _buffer;
    private int _written;
    private readonly int _initialCapacity;
    private readonly int _maxRetainedBufferSize;
    private int _highWaterMark;
    private int _clearCount;

    public PooledReusableBufferWriter(int initialCapacity, int maxRetainedBufferSize = DefaultMaxRetainedBufferSize)
    {
        _initialCapacity = initialCapacity;
        _maxRetainedBufferSize = maxRetainedBufferSize;
        _buffer = DekafPools.SerializationBuffers.Rent(initialCapacity);
        _written = 0;
    }

    public int WrittenCount => _written;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    public int Capacity => _buffer.Length;

    /// <summary>
    /// Resets the write position without zeroing the buffer.
    /// If the buffer has grown beyond the configured max retained size, it is returned
    /// to the pool and replaced with a fresh initial-size buffer to prevent unbounded growth.
    /// Additionally, every <see cref="ShrinkCheckInterval"/> clears, if the high-water mark
    /// is less than half the buffer size, the buffer is shrunk to 2x the high-water mark
    /// to reclaim memory from transient spikes.
    /// </summary>
    public void Clear()
    {
        // Track peak usage since last shrink check
        if (_written > _highWaterMark)
        {
            _highWaterMark = _written;
        }

        _written = 0;

        if (_buffer.Length > _maxRetainedBufferSize)
        {
            DekafPools.SerializationBuffers.Return(_buffer, clearArray: false);
            _buffer = DekafPools.SerializationBuffers.Rent(_initialCapacity);
            _highWaterMark = 0;
            _clearCount = 0;
            return;
        }

        // Generation-based shrink: every 64 clears, check if buffer is oversized for actual usage
        if ((++_clearCount & (ShrinkCheckInterval - 1)) == 0)
        {
            int bufferLength = _buffer.Length;
            if (_highWaterMark < bufferLength / 2 && bufferLength > _initialCapacity)
            {
                // Target size floors at _initialCapacity when _highWaterMark is 0
                // (buffer had no writes in the last ShrinkCheckInterval clears).
                int targetSize = Math.Max(_initialCapacity, _highWaterMark * 2);
                DekafPools.SerializationBuffers.Return(_buffer, clearArray: false);
                _buffer = DekafPools.SerializationBuffers.Rent(targetSize);
            }

            // Always reset to start a fresh tracking window, regardless of whether shrink occurred.
            _highWaterMark = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        _written += count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        if (_buffer.Length - _written < sizeHint)
        {
            Grow(sizeHint);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int sizeHint)
    {
        long doubled = Math.Min((long)_buffer.Length * 2, Array.MaxLength);
        long required = Math.Min((long)_written + sizeHint, Array.MaxLength);
        int newSize = (int)Math.Max(doubled, required);

        if (newSize <= _buffer.Length)
        {
            throw new InvalidOperationException("Cannot grow buffer: maximum size reached.");
        }

        // Rent from pool - not zero-initialized, avoiding Buffer.ZeroMemoryInternal overhead.
        byte[] newBuffer = DekafPools.SerializationBuffers.Rent(newSize);
        _buffer.AsSpan(0, _written).CopyTo(newBuffer);

        // Return old buffer without clearing - avoids zero-fill overhead.
        // No security requirement: buffer holds serialized Kafka protocol bytes, not credentials.
        DekafPools.SerializationBuffers.Return(_buffer, clearArray: false);
        _buffer = newBuffer;
    }

    /// <summary>
    /// Resets the write position and ensures the buffer has at least the specified capacity.
    /// Discards any existing written data. Used when the existing buffer is too small
    /// for the next operation.
    /// </summary>
    public void ResetAndEnsureCapacity(int minimumCapacity)
    {
        _written = 0;

        if (_buffer.Length >= minimumCapacity)
        {
            return;
        }

        // Return the old buffer and rent a larger one
        DekafPools.SerializationBuffers.Return(_buffer, clearArray: false);
        _buffer = DekafPools.SerializationBuffers.Rent(minimumCapacity);
    }

    /// <summary>
    /// Returns the pooled buffer. After disposal, the writer must not be used.
    /// </summary>
    public void Dispose()
    {
        byte[] buf = _buffer;
        _buffer = [];
        _written = 0;
        if (buf.Length > 0)
        {
            DekafPools.SerializationBuffers.Return(buf, clearArray: false);
        }
    }
}

/// <summary>
/// Lightweight <see cref="IBufferWriter{T}"/> backed by a supplied array pool.
/// <see cref="DetachBuffer"/> transfers ownership of the underlying pooled array to
/// the caller, eliminating a second memcpy from reusable scratch storage.
/// </summary>
internal sealed class DetachableBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int MinimumInitialCapacity = 256;

    /// <summary>The <see cref="MaxLength"/> of a writer without a limit.</summary>
    internal const int Unlimited = 0x7FFFFFC7; // Array.MaxLength

    // A size hint may ask for more than the bytes left under a limit even when the data fits
    // (stream decoders ask for a fixed chunk). Up to this much is lent past the limit;
    // Advance still refuses any byte past it.
    private const int SizeHintSlack = 64 * 1024;

    // Single-slot cache: nested rents safely allocate another wrapper instead of sharing live state.
    [ThreadStatic]
    private static DetachableBufferWriter? s_threadCachedWriter;

    private ArrayPool<byte>? _arrayPool;
    private byte[] _buffer = [];
    private int _written;
    private int _maxLength = Array.MaxLength;
    private bool _returnedToCache;

    private DetachableBufferWriter()
    {
    }

    public static DetachableBufferWriter Rent(ArrayPool<byte> arrayPool, int initialCapacity)
    {
        return Rent(arrayPool, initialCapacity, Array.MaxLength);
    }

    /// <summary>
    /// Rents a writer that refuses to hold more than <paramref name="maxLength"/> bytes. A write past
    /// the limit throws <see cref="BufferLimitExceededException"/> and sets <see cref="LimitExceeded"/>,
    /// so a caller can recognise the failure even when a codec wraps the exception.
    /// </summary>
    public static DetachableBufferWriter Rent(ArrayPool<byte> arrayPool, int initialCapacity, int maxLength)
    {
        DetachableBufferWriter? writer = s_threadCachedWriter;
        if (writer is null)
        {
            writer = new DetachableBufferWriter();
        }
        else
        {
            s_threadCachedWriter = null;
        }

        writer._arrayPool = arrayPool;
        writer._maxLength = maxLength;
        writer._buffer = arrayPool.Rent(Math.Min(Math.Max(MinimumInitialCapacity, initialCapacity), maxLength));
        writer._written = 0;
        writer.LimitExceeded = false;
        writer._returnedToCache = false;
        return writer;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    /// <summary>
    /// The most bytes this writer holds, or <see cref="Array.MaxLength"/> when it has no limit.
    /// </summary>
    public int MaxLength => _maxLength;

    /// <summary>
    /// Whether a write was refused because it would pass the limit given to
    /// <see cref="Rent(ArrayPool{byte}, int, int)"/>.
    /// </summary>
    public bool LimitExceeded
    {
        get; private set;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        if ((uint)count > (uint)(_buffer.Length - _written))
        {
            throw new InvalidOperationException("Advance called with count exceeding available space.");
        }

        if (count > _maxLength - _written)
        {
            ThrowLimitExceeded();
        }

        _written += count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public byte[] DetachBuffer(out int length)
    {
        length = _written;
        byte[] buf = _buffer;
        _buffer = [];
        _written = 0;
        return buf;
    }

    public void Dispose()
    {
        if (_returnedToCache)
        {
            return;
        }

        byte[] buf = _buffer;
        ArrayPool<byte> arrayPool = _arrayPool!;
        _buffer = [];
        _written = 0;
        _arrayPool = null;
        _returnedToCache = true;
        if (buf.Length > 0)
        {
            arrayPool.Return(buf, clearArray: false);
        }

        s_threadCachedWriter ??= this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        if (_buffer.Length - _written < sizeHint)
        {
            Grow(sizeHint);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int sizeHint)
    {
        long required = (long)_written + sizeHint;
        if (_maxLength < Array.MaxLength && required > (long)_maxLength + SizeHintSlack)
        {
            ThrowLimitExceeded();
        }

        // Doubling stops at the limit, so a refused batch never costs more than the limit plus slack.
        long cap = Math.Min(Math.Max(_maxLength, required), Array.MaxLength);
        long doubled = Math.Min((long)_buffer.Length * 2, cap);
        required = Math.Min(required, Array.MaxLength);
        int newSize = (int)Math.Max(doubled, required);

        if (newSize <= _buffer.Length)
        {
            throw new InvalidOperationException("Cannot grow buffer: maximum size reached.");
        }

        ArrayPool<byte> arrayPool = _arrayPool!;
        byte[] newBuffer = arrayPool.Rent(newSize);
        _buffer.AsSpan(0, _written).CopyTo(newBuffer);
        arrayPool.Return(_buffer, clearArray: false);
        _buffer = newBuffer;
    }

    /// <summary>
    /// Refuses output that a codec knows in advance would pass the limit, such as a declared
    /// size or decoding window, as if it had been written.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void ThrowLimitExceeded()
    {
        LimitExceeded = true;
        throw new BufferLimitExceededException(_maxLength);
    }
}

/// <summary>
/// Thrown by a <see cref="DetachableBufferWriter"/> asked to hold more bytes than its limit.
/// Deliberately not an <see cref="ArgumentException"/> or <see cref="InvalidOperationException"/>:
/// codec wrappers relabel those as corrupt input. Record batch reads turn it into
/// <see cref="DecompressedBatchTooLargeException"/>.
/// </summary>
internal sealed class BufferLimitExceededException : Dekaf.Errors.KafkaException
{
    public BufferLimitExceededException(int maxLength)
        : base($"The output would exceed the limit of {maxLength} bytes.", isRetriable: false)
    {
        MaxLength = maxLength;
    }

    public int MaxLength
    {
        get;
    }
}

/// <summary>
/// Kafka RecordBatch v2 format (magic byte 2).
/// This is the modern record format used since Kafka 0.11.
/// Supports lazy record parsing - records are only parsed when enumerated.
/// </summary>
/// <remarks>
/// When created via Read() during FetchResponse parsing with pooled memory context,
/// the batch itself lazily parses records that reference the pooled network buffer.
/// Call DisposeRecords() to release the pooled memory when done consuming records.
/// </remarks>
public sealed class RecordBatch : IReadOnlyList<Record>, IDisposable
{
    /// <summary>
    /// Size of the batch header fields after batchLength: partitionLeaderEpoch(4) + magic(1) +
    /// crc(4) + attributes(2) + lastOffsetDelta(4) + baseTimestamp(8) + maxTimestamp(8) +
    /// producerId(8) + producerEpoch(2) + baseSequence(4) + recordCount(4) = 49 bytes.
    /// </summary>
    private static int s_maxRetainedBufferSize = 1 * 1024 * 1024; // default 1MB

    /// <summary>
    /// Ratchets up the max retained buffer size for thread-local buffers.
    /// Called by producer initialization when BatchSize exceeds the current value.
    /// Thread-local buffers created before this call retain their original (smaller) limit,
    /// which is acceptable since the ratchet only increases — existing buffers are more
    /// conservative, not less. New buffers on any thread pick up the updated value.
    /// Note: this is process-global — if multiple producers coexist with different batch sizes,
    /// the largest wins. Over-retention wastes some memory but under-retention would cause
    /// frequent ArrayPool churn on the large-batch producer.
    /// </summary>
    internal static void RatchetMaxRetainedBufferSize(int newSize)
    {
        InterlockedHelper.RatchetUp(ref s_maxRetainedBufferSize, newSize);
    }

    internal const int BatchLengthOffset = sizeof(long);
    internal const int BatchBodyOffset = BatchLengthOffset + sizeof(int);
    internal const int CrcOffset = BatchBodyOffset + sizeof(int) + sizeof(byte);
    internal const int CrcContentOffset = CrcOffset + sizeof(uint);
    internal const int CrcContentFixedSize = 40;
    internal const int BatchHeaderSize = sizeof(int) + sizeof(byte) + sizeof(uint) + sizeof(short) +
                                         sizeof(int) + sizeof(long) + sizeof(long) + sizeof(long) +
                                         sizeof(short) + sizeof(int) + sizeof(int);

    /// <summary>
    /// Total header size including baseOffset(8) + batchLength(4) + BatchHeaderSize(49) = 61 bytes.
    /// </summary>
    internal const int TotalBatchHeaderSize = BatchBodyOffset + BatchHeaderSize;

    private const int LastOffsetDeltaOffset = CrcContentOffset + sizeof(short);

    /// <summary>
    /// Reads the offsets a batch covers from its header: <paramref name="baseOffset"/> and the offset after its
    /// last record. A negative delta from a corrupt header counts as zero, so the range never ends before it starts.
    /// The caller has read the whole header. Error path only.
    /// </summary>
    internal static long ReadNextOffset(ReadOnlySpan<byte> batch, out long baseOffset)
    {
        baseOffset = BinaryPrimitives.ReadInt64BigEndian(batch);
        int lastOffsetDelta = BinaryPrimitives.ReadInt32BigEndian(batch[LastOffsetDeltaOffset..]);
        return baseOffset + Math.Max(lastOffsetDelta, 0) + 1;
    }

    /// <summary>
    /// Default limit on the decompressed size of one fetched record batch: 100 MiB, as librdkafka.
    /// </summary>
    internal const int DefaultMaxDecompressedBatchBytes = 100 * 1024 * 1024;

    // Strictly bounded pool of scratch buffer caches for RecordBatch serialization/deserialization.
    // Previously [ThreadStatic], but ConfigureAwait(false) in BrokerSender send loops causes
    // thread migration — each unique thread that handled serialization retained a permanent
    // ~1MB buffer rented from DekafPools.SerializationBuffers. With 3+ brokers, dozens of
    // threads accumulated caches over time, depleting the pool and driving Gen2 GC pressure.
    private const int MaxPooledCaches = 16;
    private static readonly Reservoir.ObjectPool<SerializationCache, SerializationCachePolicy>
        s_cachePool = new(default, MaxPooledCaches);

    /// <summary>
    /// Holds scratch buffer state for a single RecordBatch serialization/deserialization operation.
    /// Rented from <see cref="s_cachePool"/> at operation start, returned at operation end.
    /// Uses PooledReusableBufferWriter (ArrayPool-backed) instead of ArrayBufferWriter
    /// to avoid Buffer.ZeroMemoryInternal overhead from new byte[] allocations on growth.
    /// </summary>
    private sealed class SerializationCache : IDisposable
    {
        public PooledReusableBufferWriter? RecordsBuffer;
        public PooledReusableBufferWriter? CompressedBuffer;

        /// <summary>
        /// Disposes all buffers, returning their arrays to DekafPools.SerializationBuffers.
        /// Called when the cache is evicted from the pool (pool full) to prevent buffer leaks.
        /// </summary>
        public void Dispose()
        {
            RecordsBuffer?.Dispose();
            RecordsBuffer = null;
            CompressedBuffer?.Dispose();
            CompressedBuffer = null;
        }
    }

    private static SerializationCache RentSerializationCache()
    {
        return s_cachePool.Rent();
    }

    private static void ReturnSerializationCache(SerializationCache cache)
    {
        s_cachePool.Return(cache);
    }

    private readonly struct SerializationCachePolicy
        : Reservoir.IPooledObjectDestroyPolicy<SerializationCache>,
          Reservoir.INonThrowingResetPolicy
    {
        public SerializationCache Create()
        {
            return new();
        }

        public bool TryReset(SerializationCache cache)
        {
            return true;
        }

        public void Destroy(SerializationCache cache)
        {
            cache.Dispose();
        }
    }

    private static PooledReusableBufferWriter GetRecordsBuffer(SerializationCache cache)
    {
        PooledReusableBufferWriter? buffer = cache.RecordsBuffer;
        if (buffer is null)
        {
            buffer = new PooledReusableBufferWriter(4096, Volatile.Read(ref s_maxRetainedBufferSize));
            cache.RecordsBuffer = buffer;
        }
        else
        {
            buffer.Clear();
        }

        return buffer;
    }

    private static PooledReusableBufferWriter GetCompressedBuffer(SerializationCache cache)
    {
        PooledReusableBufferWriter? buffer = cache.CompressedBuffer;
        if (buffer is null)
        {
            buffer = new PooledReusableBufferWriter(4096, Volatile.Read(ref s_maxRetainedBufferSize));
            cache.CompressedBuffer = buffer;
        }
        else
        {
            buffer.Clear();
        }

        return buffer;
    }

    /// <summary>
    /// Guards against double-return to pool (e.g. multiple Dispose() calls).
    /// Uses int + Interlocked.Exchange for thread-safe atomic check-and-set.
    /// Reset to 0 when rented from pool.
    /// </summary>
    private int _returnedToPoolFlag;

    /// <summary>
    /// Tracks whether this batch has been disposed. Used to throw
    /// <see cref="ObjectDisposedException"/> on post-dispose access.
    /// </summary>
    private int _disposed;

    public long BaseOffset
    {
        get; internal set;
    }
    public int BatchLength
    {
        get; internal set;
    }
    public int PartitionLeaderEpoch
    {
        get; internal set;
    } = -1;
    public byte Magic
    {
        get; internal set;
    } = 2;
    public uint Crc
    {
        get; internal set;
    }
    public RecordBatchAttributes Attributes
    {
        get; internal set;
    }
    public int LastOffsetDelta
    {
        get; internal set;
    }
    public long BaseTimestamp
    {
        get; internal set;
    }
    public long MaxTimestamp
    {
        get; internal set;
    }

    /// <summary>
    /// Gets the timestamp of a record of this batch from its timestamp delta. Per KIP-32, every record
    /// of a LogAppendTime batch carries the batch's <see cref="MaxTimestamp"/> (the broker's append time).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long GetRecordTimestamp(long timestampDelta)
    {
        return (Attributes & RecordBatchAttributes.TimestampTypeLogAppendTime) != 0
            ? MaxTimestamp
            : BaseTimestamp + timestampDelta;
    }
    public long ProducerId
    {
        get; set;
    } = -1;
    public short ProducerEpoch
    {
        get; set;
    } = -1;
    public int BaseSequence
    {
        get; set;
    } = -1;

    /// <summary>
    /// The records in this batch. For batches created via Read(), records are parsed lazily
    /// on first enumeration to avoid allocations for unconsumed records.
    /// Throws <see cref="ObjectDisposedException"/> if the batch has been disposed.
    /// </summary>
    public IReadOnlyList<Record> Records
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RecordBatch));
            }

            return _records;
        }
        internal set
        {
            _records = value;
        }
    }

    private IReadOnlyList<Record> _records = null!;
    private ReadOnlyMemory<byte> _rawRecordData;
    private byte[]? _pooledRecordData;
    private ArrayPool<byte>? _recordDataPool;

    // The fetch budget charged for _pooledRecordData while this batch holds it (DecompressDeferredRecords).
    private IDecompressedMemoryBudget? _decompressedBudget;
    private long _decompressedBudgetBytes;

    // A compressed batch of a fetch response keeps its compressed bytes in the response buffer
    // (_rawRecordData) until its records are first read; this codec then decompresses them.
    private ICompressionCodec? _deferredCodec;
    private IDecompressedMemoryBudget? _deferredBudget;
    private int _deferredMaxDecompressedBytes;
    private Record[]? _parsedRecords;
    private int _parsedRecordsOffset;
    private bool _ownsParsedRecords;
    private int _recordCount;
    private int _parsedRecordCount;
    private int _nextRecordParseOffset;
    private bool _recordTailTruncated;

    // Whether any parsed record rented a Header[]; disposal skips the per-record scan otherwise.
    private bool _hasPooledHeaders;
    private RecordHeaderRoutingPlan? _headerRoutingPlan;

    int IReadOnlyCollection<Record>.Count =>
        ReferenceEquals(_records, this) ? GetLazyRecordCount() : Records.Count;

    Record IReadOnlyList<Record>.this[int index]
    {
        get
        {
            return ReferenceEquals(_records, this) ? GetLazyRecord(index) : Records[index];
        }
    }

    IEnumerator<Record> IEnumerable<Record>.GetEnumerator()
    {
        return ReferenceEquals(_records, this) ? EnumerateLazyRecords().GetEnumerator() : Records.GetEnumerator();
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
    {
        return ((IEnumerable<Record>)this).GetEnumerator();
    }

    private int GetLazyRecordCount()
    {
        ThrowIfNotLazyRecordList();
        return _recordCount;
    }

    private Record GetLazyRecord(int index)
    {
        ThrowIfNotLazyRecordList();
        if (index < 0 || index >= _recordCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        EnsureLazyRecordsParsedUpTo(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _recordCount);
        return _parsedRecords![_parsedRecordsOffset + index];
    }

    private IEnumerable<Record> EnumerateLazyRecords()
    {
        int initialRecordCount = _recordCount;
        for (int i = 0; i < initialRecordCount; i++)
        {
            ThrowIfNotLazyRecordList();
            EnsureLazyRecordsParsedUpTo(i);
            if (i >= _recordCount)
            {
                yield break;
            }

            yield return _parsedRecords![_parsedRecordsOffset + i];
        }
    }

    private void ThrowIfNotLazyRecordList()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(RecordBatch));
        }

        if (!ReferenceEquals(_records, this))
        {
            throw new InvalidOperationException("This batch does not own a lazy record list.");
        }
    }

    private void InitializeLazyRecords(ReadOnlyMemory<byte> rawData, byte[]? pooledArray, int count)
    {
        _rawRecordData = rawData;
        _pooledRecordData = pooledArray;
        _recordCount = count;
        _recordTailTruncated = false;
        _records = this;
    }

    internal ReadOnlyMemory<byte> GetUnparsedRecordData()
    {
        ThrowIfNotLazyRecordList();
        if (_parsedRecords is not null)
        {
            throw new InvalidOperationException("The batch records have already been materialized.");
        }

        EnsureRecordDataDecompressed();
        return _rawRecordData;
    }

    /// <summary>Whether the batch's records are still compressed in the fetch response buffer.</summary>
    internal bool HasDeferredRecordData => _deferredCodec is not null;

    /// <summary>
    /// Decompresses a fetched batch whose records were left compressed in the response buffer, and charges
    /// the decompressed buffer to the fetch budget until the batch is disposed. Once per compressed batch;
    /// a no-op for every other batch.
    /// </summary>
    /// <exception cref="DecompressedBatchTooLargeException">The batch decompresses past the consumer's limit.</exception>
    /// <exception cref="MalformedProtocolDataException">The codec cannot decompress the batch.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureRecordDataDecompressed()
    {
        if (_deferredCodec is not null)
        {
            DecompressDeferredRecords();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DecompressDeferredRecords()
    {
        byte[] pooledArray;
        int writtenLength;
        try
        {
            pooledArray = Decompress(
                _deferredCodec!,
                _rawRecordData,
                ArrayPool<byte>.Shared,
                _deferredMaxDecompressedBytes,
                BaseOffset,
                LastOffsetDelta,
                out writtenLength);
        }
        catch (Exception ex) when (ex is not (DecompressedBatchTooLargeException or OutOfMemoryException or OperationCanceledException))
        {
            // A failed pool rent or a cancellation says nothing about the batch: it propagates, and the
            // consumer rewinds to the fetch and reads it again instead of reporting the batch undecodable.
            DekafMetrics.BatchParseErrors.Add(1);
            throw new MalformedProtocolDataException(
                $"Failed to decompress the record batch at base offset {BaseOffset}", ex);
        }

        _deferredCodec = null;
        _rawRecordData = pooledArray.AsMemory(0, writtenLength);
        _pooledRecordData = pooledArray;
        _recordDataPool = null;

        // A full budget does not stop this batch: delivery has reached its fetch. The charge holds back the
        // consumer's next fetch responses until the application has consumed enough to release it.
        if (_deferredBudget is { } budget)
        {
            _deferredBudget = null;
            budget.Charge(pooledArray.Length);
            _decompressedBudget = budget;
            _decompressedBudgetBytes = pooledArray.Length;
        }
    }

    internal int UnparsedLazyRecordCount =>
        ReferenceEquals(_records, this) && _parsedRecords is null ? _recordCount : -1;

    // Each encoded record occupies at least MinimumEncodedSize bytes. A malformed declared count
    // must not turn a small frame into an unbounded completion reservation. A batch that is still
    // compressed is bounded by the most it may decompress to.
    internal int RecordCountUpperBound
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return ReferenceEquals(_records, this)
                ? Math.Min(
                    _recordCount,
                    (_deferredCodec is null ? _rawRecordData.Length : _deferredMaxDecompressedBytes) / Record.MinimumEncodedSize)
                : _records is Record[] records ? records.Length : _records.Count;
        }
    }

    /// <summary>
    /// Parses this lazy batch's records into <paramref name="records"/> starting at
    /// <paramref name="offset"/> instead of a batch-owned pooled array. The slice must cover the
    /// batch's full declared record count: parsing throws instead of growing a shared slab. The
    /// slab owner keeps the array alive for the batch's lifetime and clears the range it handed
    /// out before returning the slab to its pool; disposing the batch returns its pooled header
    /// arrays but does not scrub its slice.
    /// </summary>
    internal void UseParsedRecordSlab(Record[] records, int offset)
    {
        if (!ReferenceEquals(_records, this) || _parsedRecords is not null)
        {
            throw new InvalidOperationException("A parsed-record slab can only be attached to an unparsed lazy batch.");
        }

        if ((uint)offset > (uint)records.Length || _recordCount > records.Length - offset)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        _parsedRecords = records;
        _parsedRecordsOffset = offset;
        _ownsParsedRecords = false;
    }

    internal void ConfigureHeaderRouting(RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        if (ReferenceEquals(_headerRoutingPlan, headerRoutingPlan))
        {
            return;
        }

        _headerRoutingPlan = headerRoutingPlan;
        if (headerRoutingPlan is not null && _records is Record[] records)
        {
            for (int index = 0; index < records.Length; index++)
            {
                records[index] = records[index].IndexHeaders(headerRoutingPlan);
            }
        }

        if (headerRoutingPlan is not null
            && ReferenceEquals(_records, this)
            && _parsedRecords is { } parsedRecords)
        {
            for (int index = 0; index < _parsedRecordCount; index++)
            {
                int recordIndex = _parsedRecordsOffset + index;
                parsedRecords[recordIndex] = parsedRecords[recordIndex].IndexPooledHeaders(headerRoutingPlan);
            }
        }

        if (_records is LazyRecordList lazyRecords)
        {
            lazyRecords.ConfigureHeaderRouting(headerRoutingPlan);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureAllRecordsParsed()
    {
        if (ReferenceEquals(_records, this)
            && _recordCount > 0
            && (_parsedRecords is null || _parsedRecordCount < _recordCount))
        {
            EnsureLazyRecordsParsedUpTo(_recordCount - 1);
        }
    }

    /// <summary>
    /// Whether parsing found fewer records than the batch header declares, so the parsed
    /// records do not cover the batch's offset range.
    /// </summary>
    internal bool HasTruncatedRecordTail =>
        _recordTailTruncated || (_records is LazyRecordList lazyRecords && lazyRecords.HasTruncatedTail);

    /// <summary>
    /// Parses this lazy batch's records from <paramref name="firstIndex"/> up to <paramref name="lastIndex"/>,
    /// clamped to the record count, with one reader for the whole run, and returns how many records are parsed.
    /// A truncated tail shortens <see cref="LazyRecordCount"/>, so the result can stop short of
    /// <paramref name="lastIndex"/>. Corruption surfaces as the indexer would surface it: only when the caller
    /// reaches the corrupt record. A run that parses at least one record from <paramref name="firstIndex"/> on
    /// before it hits corruption returns that prefix, and the next call, which starts at the corrupt record,
    /// throws. The last index is a <see cref="long"/> so a window end computed from a large poll budget cannot overflow.
    /// </summary>
    internal int ParseLazyRecordsUpTo(int firstIndex, long lastIndex)
    {
        ThrowIfNotLazyRecordList();
        if (lastIndex >= _recordCount)
        {
            lastIndex = _recordCount - 1;
        }

        if (lastIndex >= _parsedRecordCount)
        {
            try
            {
                EnsureLazyRecordsParsedUpTo((int)lastIndex);
            }
            catch (Exception)
            {
                // Not an exception filter: a filter runs before the parse's finally commits its progress.
                if (_parsedRecordCount <= firstIndex)
                {
                    throw;
                }

                // Look-ahead corruption: the caller first handles the records before it, which can
                // stop the poll (a deserialization failure, for example) before it reaches the bad one.
                // Parsing is deterministic, so the call that resumes at the corrupt record throws again.
            }
        }

        return _parsedRecordCount;
    }

    /// <summary>The lazy batch's record count, shortened once parsing finds a truncated tail.</summary>
    internal int LazyRecordCount => _recordCount;

    /// <summary>
    /// Returns a parsed record without the indexer's disposal, bounds and parse checks. Only valid
    /// for an index below the count <see cref="ParseLazyRecordsUpTo"/> returned.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly Record GetParsedLazyRecord(int index)
    {
        return ref _parsedRecords![_parsedRecordsOffset + index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Record[]? GetParsedRecordsArray()
    {
        return ReferenceEquals(_records, this) ? _parsedRecords : null;
    }

    internal int GetParsedRecordsOffset()
    {
        return ReferenceEquals(_records, this) ? _parsedRecordsOffset : 0;
    }

    internal const int MaxReasonableLazyRecordCount = 1_000_000;

    /// <summary>
    /// Whether a record parse failure leaves the parsed prefix usable: the records section
    /// ended before the declared count. The batch then records the shortfall in
    /// <see cref="HasTruncatedRecordTail"/>, which the consumer treats as corruption because
    /// a complete batch frame cannot legitimately hold fewer records than it declares.
    /// </summary>
    internal static bool IsTruncatedRecordTail(Exception exception, int availableRecordBytes)
    {
        if (exception is InsufficientDataException)
        {
            // An incomplete record body has no trusted boundary: opaque key, value, or
            // header bytes can look like a valid record. Preserve tail-truncation behavior
            // rather than infer an interior record from payload contents.
            return true;
        }

        // Fewer bytes than the smallest record cannot encode another record. Any other
        // malformed record, including the final declared one (#4027), is corruption.
        return exception is MalformedProtocolDataException &&
               availableRecordBytes < Record.MinimumEncodedSize;
    }

    private void EnsureLazyRecordsParsedUpTo(int index)
    {
        EnsureRecordDataDecompressed();
        if (_parsedRecords is null)
        {
            int capacity = _recordCount > MaxReasonableLazyRecordCount ? 16 : _recordCount;
            _parsedRecords = ArrayPool<Record>.Shared.Rent(capacity);
            _ownsParsedRecords = true;
        }

        if (_parsedRecordCount > index || _parsedRecordCount >= _recordCount)
        {
            return;
        }

        // Parse with locals and commit the fields once on exit, rather than reloading and
        // storing them per record. The finally commits progress on every exit, including a
        // corruption exception, so disposal still returns the parsed records' header arrays.
        int parsedCount = _parsedRecordCount;
        int parseEnd = Math.Min(index + 1, _recordCount);
        int readerStartOffset = _nextRecordParseOffset;
        ReadOnlyMemory<byte> unparsed = _rawRecordData.Slice(readerStartOffset);
        int unparsedLength = unparsed.Length;
        var reader = new KafkaProtocolReader(unparsed);
        RecordHeaderRoutingPlan? headerRoutingPlan = _headerRoutingPlan;
        Record[] parsedRecords = _parsedRecords;
        int parsedRecordsOffset = _parsedRecordsOffset;
        int consumed = 0;
        bool hasPooledHeaders = false;
        try
        {
            while (parsedCount < parseEnd)
            {
                if (parsedCount >= parsedRecords.Length - parsedRecordsOffset)
                {
                    parsedRecords = GrowParsedRecords(parsedCount);
                    parsedRecordsOffset = 0;
                }

                ref Record slot = ref parsedRecords[parsedRecordsOffset + parsedCount];
                Record.ReadInto(ref reader, headerRoutingPlan, out slot);
                hasPooledHeaders |= slot.Headers is not null;
                parsedCount++;
                consumed = (int)reader.Consumed;
            }
        }
        catch (Exception ex) when (IsTruncatedRecordTail(ex, unparsedLength - consumed))
        {
            Trace.WriteLine($"Dekaf: Record parsing error ({ex.GetType().Name}) — {parsedCount} of {_recordCount} records parsed successfully.");
            _recordCount = parsedCount;
            _recordTailTruncated = true;
        }
        finally
        {
            _parsedRecordCount = parsedCount;
            _nextRecordParseOffset = readerStartOffset + consumed;
            _hasPooledHeaders |= hasPooledHeaders;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Record[] GrowParsedRecords(int parsedCount)
    {
        if (!_ownsParsedRecords)
        {
            throw new InvalidOperationException("The shared parsed-record slab is smaller than the declared record count.");
        }

        Record[] oldArray = _parsedRecords!;
        Record[] newArray = ArrayPool<Record>.Shared.Rent(oldArray.Length * 2);
        oldArray.AsSpan(_parsedRecordsOffset, parsedCount).CopyTo(newArray);
        ArrayPool<Record>.Shared.Return(oldArray, clearArray: true);
        _parsedRecords = newArray;
        _parsedRecordsOffset = 0;
        return newArray;
    }

    private void DisposeLazyRecords()
    {
        byte[]? pooledArray = _pooledRecordData;
        _pooledRecordData = null;
        if (pooledArray is not null)
        {
            (_recordDataPool ?? ArrayPool<byte>.Shared).Return(pooledArray, clearArray: false);
        }

        _recordDataPool = null;
        ReleaseDecompressedBudget();
        _deferredCodec = null;
        _deferredBudget = null;
        _deferredMaxDecompressedBytes = 0;

        Record[]? parsedRecords = _parsedRecords;
        _parsedRecords = null;
        if (parsedRecords is not null)
        {
            // Pooled header arrays go back regardless of who owns the Record array. A batch whose
            // parsed records carry no headers has none to return, so skip the scan.
            Span<Record> parsed = _hasPooledHeaders
                ? parsedRecords.AsSpan(_parsedRecordsOffset, _parsedRecordCount)
                : default;
            for (int i = 0; i < parsed.Length; i++)
            {
                if (parsed[i].Headers is { } headers)
                {
                    ArrayPool<Header>.Shared.Return(headers, clearArray: true);
                }
            }

            // A shared slab is cleared by its PendingFetchData owner (see UseParsedRecordSlab).
            if (_ownsParsedRecords)
            {
                ArrayPool<Record>.Shared.Return(parsedRecords, clearArray: true);
            }
        }

        _rawRecordData = default;
        _recordCount = 0;
        _parsedRecordCount = 0;
        _parsedRecordsOffset = 0;
        _ownsParsedRecords = false;
        _nextRecordParseOffset = 0;
        _recordTailTruncated = false;
        _hasPooledHeaders = false;
        _headerRoutingPlan = null;
    }

    /// <summary>The bytes of decompressed record data this batch holds; 0 for an uncompressed batch.</summary>
    internal int DecompressedRecordDataBytes =>
        ((int)Attributes & 0x07) != 0 ? _pooledRecordData?.Length ?? 0 : 0;

    /// <summary>Transfers copied/decompressed payload storage before returning the batch metadata.</summary>
    internal byte[]? DetachRecordData(out ArrayPool<byte> pool)
    {
        byte[]? data = _pooledRecordData;
        pool = _recordDataPool ?? ArrayPool<byte>.Shared;
        _pooledRecordData = null;
        _recordDataPool = null;
        // Share consumers read outside a fetch budget; nothing new owner-side would release one.
        ReleaseDecompressedBudget();
        return data;
    }

    private void ReleaseDecompressedBudget()
    {
        IDecompressedMemoryBudget? budget = _decompressedBudget;
        _decompressedBudget = null;
        budget?.Release(_decompressedBudgetBytes);
        _decompressedBudgetBytes = 0;
    }

    /// <summary>
    /// Pre-compressed records data. When set, <see cref="Write"/> skips compression
    /// and uses this data directly. The array is rented from <see cref="ProducerDataPool"/>
    /// and must be returned by the caller after Write() completes.
    /// Set by <see cref="PreCompress"/> before send so <see cref="Write"/> can emit
    /// the compressed payload directly.
    /// </summary>
    internal byte[]? PreCompressedRecords
    {
        get; private set;
    }

    /// <summary>
    /// The valid length within <see cref="PreCompressedRecords"/>.
    /// </summary>
    internal int PreCompressedLength
    {
        get; private set;
    }

    /// <summary>
    /// The compression type applied to <see cref="PreCompressedRecords"/>.
    /// </summary>
    internal CompressionType PreCompressedType
    {
        get; private set;
    }

    /// <summary>
    /// CRC32C of the bytes in <see cref="PreCompressedRecords"/>.
    /// Valid only while the pooled buffer remains retained for this batch and unmodified through Write().
    /// </summary>
    internal uint PreCompressedRecordsCrc
    {
        get; private set;
    }

    internal bool HasPreCompressedRecords => PreCompressedRecords is not null;

    private ReadOnlyMemory<byte> _preEncodedRecords;
    private ReadOnlySequence<byte> _segmentedPreEncodedRecords;
    private bool _hasSegmentedPreEncodedRecords;
    private bool _hasPreEncodedRecords;
    // Valid only while _preEncodedRecords remains retained for this batch and unmodified through Write(),
    // and only when _hasPreEncodedRecordsCrc is set. A batch that will be compressed skips it: the wire
    // carries the CRC of the compressed bytes, so an uncompressed write computes it on demand.
    private uint _preEncodedRecordsCrc;
    private bool _hasPreEncodedRecordsCrc;

    internal bool HasPreEncodedRecords => _hasPreEncodedRecords;

    internal bool HasPreEncodedRecordsCrc => _hasPreEncodedRecordsCrc;

    internal int PreEncodedRecordsLength => _hasPreEncodedRecords ? GetPreEncodedRecordsLength() : 0;

    internal IReadOnlyList<Record> GetRecordsForSplit()
    {
        if (_records is not ProducerRecordCountList countOnlyRecords)
        {
            return Records;
        }

        if (!_hasPreEncodedRecords)
        {
            throw new InvalidOperationException("Producer records cannot be split without encoded data.");
        }

        int encodedLength = GetPreEncodedRecordsLength();
        byte[] encodedRecords = ArrayPool<byte>.Shared.Rent(encodedLength);
        try
        {
            GetPreEncodedRecordsSequence().CopyTo(encodedRecords);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(encodedRecords, clearArray: false);
            throw;
        }

        LazyRecordList materializedRecords;
        try
        {
            materializedRecords = LazyRecordList.Create(
                new PooledRecordData(encodedRecords, encodedLength),
                countOnlyRecords.Count);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(encodedRecords, clearArray: false);
            throw;
        }

        countOnlyRecords.Dispose();
        _records = materializedRecords;
        return materializedRecords;
    }

    /// <summary>
    /// Copies the Kafka timestamps of the first records of a producer batch, one for each slot. Reads
    /// only the start of each encoded record. A batch without encoded records has its base timestamp.
    /// </summary>
    internal void CopyRecordTimestamps(Span<long> destination)
    {
        if (!_hasPreEncodedRecords)
        {
            destination.Fill(BaseTimestamp);
            return;
        }

        KafkaProtocolReader reader = _hasSegmentedPreEncodedRecords
            ? new KafkaProtocolReader(_segmentedPreEncodedRecords)
            : new KafkaProtocolReader(_preEncodedRecords);
        long baseTimestamp = BaseTimestamp;
        for (int i = 0; i < destination.Length; i++)
        {
            int bodyLength = reader.ReadVarInt();
            long bodyStart = reader.Consumed;
            reader.Skip(1); // record attributes
            destination[i] = baseTimestamp + reader.ReadVarLong();
            reader.Skip(bodyLength - (int)(reader.Consumed - bodyStart));
        }
    }

    /// <summary>
    /// Sets the encoded records of a producer batch.
    /// </summary>
    /// <param name="records">The encoded records.</param>
    /// <param name="computeCrc">
    /// False when <see cref="PreCompress"/> will compress the records: the wire CRC then covers the
    /// compressed bytes, so a CRC of these bytes would never be read. A write that still needs it
    /// computes it on demand.
    /// </param>
    internal void SetPreEncodedRecords(ReadOnlyMemory<byte> records, bool computeCrc = true)
    {
        _preEncodedRecords = records;
        _segmentedPreEncodedRecords = default;
        _hasPreEncodedRecords = true;
        _hasSegmentedPreEncodedRecords = false;
        _preEncodedRecordsCrc = computeCrc ? Crc32C.Compute(records.Span) : 0;
        _hasPreEncodedRecordsCrc = computeCrc;
    }

    /// <inheritdoc cref="SetPreEncodedRecords(ReadOnlyMemory{byte}, bool)"/>
    internal void SetPreEncodedRecords(ReadOnlySequence<byte> records, bool computeCrc = true)
    {
        if (records.IsSingleSegment)
        {
            SetPreEncodedRecords(records.First, computeCrc);
            return;
        }

        _preEncodedRecords = default;
        _segmentedPreEncodedRecords = records;
        _hasPreEncodedRecords = true;
        _hasSegmentedPreEncodedRecords = true;
        _preEncodedRecordsCrc = computeCrc ? Crc32C.Compute(records) : 0;
        _hasPreEncodedRecordsCrc = computeCrc;
    }

    /// <summary>
    /// The CRC32C of the encoded records. Computed here, without storing it, when
    /// <see cref="SetPreEncodedRecords(ReadOnlyMemory{byte}, bool)"/> skipped it, so
    /// <see cref="Write"/> stays free of batch mutation. Only a compressed batch whose compression
    /// never ran takes that path.
    /// </summary>
    private uint GetPreEncodedRecordsCrc()
    {
        if (_hasPreEncodedRecordsCrc)
        {
            return _preEncodedRecordsCrc;
        }

        return _hasSegmentedPreEncodedRecords
            ? Crc32C.Compute(_segmentedPreEncodedRecords)
            : Crc32C.Compute(_preEncodedRecords.Span);
    }

    /// <summary>
    /// Pre-serializes the records in this batch, compressing when a codec is configured.
    /// Producer send paths call this before request serialization so <see cref="Write"/>
    /// can emit the records with a single copy + CRC instead of re-encoding every record
    /// on the send-loop thread. The data is stored in a pooled array (a per-batch
    /// allocation, acceptable).
    /// </summary>
    /// <param name="compression">The compression type to apply.</param>
    /// <param name="codecs">The codec registry to use.</param>
    /// <param name="estimatedCompressionRatio">The topic's current compressed-to-uncompressed ratio estimate.</param>
    internal void PreCompress(CompressionType compression, CompressionCodecRegistry? codecs, double estimatedCompressionRatio = 1.0)
    {
        if (compression == CompressionType.None)
        {
            if (_hasPreEncodedRecords)
            {
                return;
            }

            IReadOnlyList<Record> uncompressedRecords = Records;
            using var encodedBuffer = DetachableBufferWriter.Rent(
                ProducerDataPool.BytePool, GetEncodedRecordsLength(uncompressedRecords));
            var writer = new KafkaProtocolWriter(encodedBuffer);
            WriteRecords(uncompressedRecords, ref writer);

            PreCompressedRecordsCrc = Crc32C.Compute(encodedBuffer.WrittenSpan);
            PreCompressedRecords = encodedBuffer.DetachBuffer(out int encodedLength);
            PreCompressedLength = encodedLength;
            PreCompressedType = CompressionType.None;
            return;
        }

        CompressionCodecRegistry registry = codecs ?? CompressionCodecRegistry.Default;
        ICompressionCodec codec = registry.GetCodec(compression);
        if (_hasPreEncodedRecords)
        {
            using var compressedBuffer = DetachableBufferWriter.Rent(
                ProducerDataPool.BytePool,
                GetCompressedBufferCapacity(GetPreEncodedRecordsLength(), estimatedCompressionRatio));
            codec.Compress(GetPreEncodedRecordsSequence(), compressedBuffer);
            PreCompressedRecordsCrc = Crc32C.Compute(compressedBuffer.WrittenSpan);
            PreCompressedRecords = compressedBuffer.DetachBuffer(out int compressedLength);
            PreCompressedLength = compressedLength;
            PreCompressedType = compression;
            return;
        }

        SerializationCache cache = RentSerializationCache();
        try
        {
            // Compress directly into a detachable producer-pool buffer.
            PooledReusableBufferWriter recordsBuffer = GetRecordsBuffer(cache);
            var recordsWriter = new KafkaProtocolWriter(recordsBuffer);
            IReadOnlyList<Record> records = Records;

            WriteRecords(records, ref recordsWriter);
            using var serializedCompressedBuffer = DetachableBufferWriter.Rent(
                ProducerDataPool.BytePool,
                GetCompressedBufferCapacity(recordsBuffer.WrittenCount, estimatedCompressionRatio));
            codec.Compress(new ReadOnlySequence<byte>(recordsBuffer.WrittenMemory), serializedCompressedBuffer);
            PreCompressedRecordsCrc = Crc32C.Compute(serializedCompressedBuffer.WrittenSpan);
            PreCompressedRecords = serializedCompressedBuffer.DetachBuffer(out int serializedCompressedLength);
            PreCompressedLength = serializedCompressedLength;
            PreCompressedType = compression;
        }
        finally
        {
            ReturnSerializationCache(cache);
        }
    }

    private static int GetCompressedBufferCapacity(int uncompressedLength, double estimatedCompressionRatio)
    {
        if (double.IsNaN(estimatedCompressionRatio) || double.IsInfinity(estimatedCompressionRatio)
            || estimatedCompressionRatio <= 0)
        {
            estimatedCompressionRatio = 1.0;
        }

        // Leave room for framing and estimation error, but do not preallocate for expansion.
        // The writer can grow when a batch compresses worse than the topic's recent history.
        return (int)Math.Min(uncompressedLength,
            Math.Ceiling(uncompressedLength * estimatedCompressionRatio * CompressionRatioEstimator.EstimationFactor) + 256);
    }

    /// <summary>
    /// Returns the pre-compressed pooled array to the dedicated producer pool.
    /// Must be called after the batch has been written to the network.
    /// </summary>
    internal void ReturnPreCompressedBuffer()
    {
        byte[]? array = PreCompressedRecords;
        if (array is not null)
        {
            PreCompressedRecords = null;
            PreCompressedLength = 0;
            PreCompressedType = CompressionType.None;
            PreCompressedRecordsCrc = 0;
            Producer.ProducerDataPool.BytePool.Return(array, clearArray: false);
        }
    }

    internal void DisposeRecordList()
    {
        if (ReferenceEquals(_records, this))
        {
            DisposeLazyRecords();
        }
        else if (_records is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _records = null!;
    }

    /// <summary>
    /// Disposes pooled memory associated with this batch's records without returning the
    /// batch object to its pool. Consumer paths must use the owner-aware return helpers;
    /// producer paths call <see cref="ReturnToPool"/> after their ownership ends.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ReturnPreCompressedBuffer();

        DisposeRecordList();
    }

    private PendingFetchData? _consumerPoolOwner;
    private int _consumerPoolOwnerGeneration;

    internal void AttachConsumerPoolOwner(PendingFetchData owner, int generation)
    {
        _consumerPoolOwner = owner;
        _consumerPoolOwnerGeneration = generation;
    }

    internal void DisposeAndReturnConsumerBatch(PendingFetchData owner, int generation)
    {
        if (!ReferenceEquals(_consumerPoolOwner, owner) || _consumerPoolOwnerGeneration != generation)
        {
            return;
        }

        Dispose();
        ReturnToPool();
    }

    /// <summary>
    /// Like <see cref="DisposeAndReturnConsumerBatch(PendingFetchData, int)"/>, but hands this batch's
    /// decompressed-memory charge to <paramref name="budgetRelease"/> instead of releasing it, so the
    /// owner releases the charges of all its batches together.
    /// </summary>
    internal void DisposeAndReturnConsumerBatch(
        PendingFetchData owner,
        int generation,
        ref DecompressedBudgetRelease budgetRelease)
    {
        if (!ReferenceEquals(_consumerPoolOwner, owner) || _consumerPoolOwnerGeneration != generation)
        {
            return;
        }

        // Detach the charge first; Dispose releases only a charge the batch still holds.
        budgetRelease.Add(_decompressedBudget, _decompressedBudgetBytes);
        _decompressedBudget = null;
        _decompressedBudgetBytes = 0;
        Dispose();
        ReturnToPool();
    }

    internal void DisposeAndReturnUnownedConsumerBatch()
    {
        if (_consumerPoolOwner is not null)
        {
            return;
        }

        Dispose();
        ReturnToPool();
    }

    // ── Pool for producer and consumer RecordBatch reuse ──
    // Eliminates per-batch class allocation (~120 bytes) that survives Gen0 due to
    // its lifetime spanning producer and consumer pipelines, contributing to Gen1 pressure.
    // Reuses ObjectPool<T> for zero-alloc CAS-based pooling with miss tracking and exception safety.
    private static readonly RecordBatchPool s_pool = new();
    private static int s_trackedReturnThreadId;
    private static int s_trackedReturnCount;

    internal static int MaxPoolSizeValue => s_pool.MaxPoolSize;

    internal static void RatchetPoolSize(int newSize)
    {
        s_pool.RatchetMaxPoolSize(newSize);
    }

    /// <summary>
    /// Starts an opt-in return counter scoped to the current thread. Intended for deterministic
    /// failure-path tests where global pool ordering is unobservable under concurrent returns.
    /// </summary>
    internal static void BeginTrackingPoolReturnsForCurrentThread()
    {
        if (Interlocked.CompareExchange(ref s_trackedReturnThreadId, -1, 0) != 0)
        {
            throw new InvalidOperationException("A RecordBatch pool return tracker is already active.");
        }

        Volatile.Write(ref s_trackedReturnCount, 0);
        Volatile.Write(ref s_trackedReturnThreadId, Environment.CurrentManagedThreadId);
    }

    /// <summary>Stops the current-thread return counter and returns its observed count.</summary>
    internal static int EndTrackingPoolReturnsForCurrentThread()
    {
        int currentThreadId = Environment.CurrentManagedThreadId;
        if (Interlocked.CompareExchange(ref s_trackedReturnThreadId, -1, currentThreadId) != currentThreadId)
        {
            throw new InvalidOperationException("RecordBatch pool return tracking must end on its starting thread.");
        }

        int count = Interlocked.Exchange(ref s_trackedReturnCount, 0);
        Volatile.Write(ref s_trackedReturnThreadId, 0);
        return count;
    }

    private sealed class RecordBatchPool : ObjectPool<RecordBatch>
    {
        public RecordBatchPool() : base(maxPoolSize: 2048) { }
        protected override RecordBatch Create()
        {
            return new();
        }
        protected override void Reset(RecordBatch item)
        {
            // Clear references to avoid holding onto GC-tracked objects
            item._records = null!;
            item._rawRecordData = default;
            item._pooledRecordData = null;
            item._recordDataPool = null;
            item._parsedRecords = null;
            item._parsedRecordsOffset = 0;
            item._ownsParsedRecords = false;
            item._recordCount = 0;
            item._parsedRecordCount = 0;
            item._nextRecordParseOffset = 0;
            item._recordTailTruncated = false;
            item._hasPooledHeaders = false;
            item._headerRoutingPlan = null;
            item.PreCompressedRecords = null;
            item.PreCompressedLength = 0;
            item.PreCompressedType = CompressionType.None;
            item.PreCompressedRecordsCrc = 0;
            item._preEncodedRecords = default;
            item._segmentedPreEncodedRecords = default;
            item._hasPreEncodedRecords = false;
            item._hasSegmentedPreEncodedRecords = false;
            item._preEncodedRecordsCrc = 0;
            item._hasPreEncodedRecordsCrc = false;
            item._consumerPoolOwner = null;
            item._consumerPoolOwnerGeneration = 0;
            // Disposal releases the charge; a batch returned without it must not keep the budget held.
            item.ReleaseDecompressedBudget();
            item._deferredCodec = null;
            item._deferredBudget = null;
            item._deferredMaxDecompressedBytes = 0;

            // Reset mutable state to defaults
            item.BaseOffset = 0;
            item.BatchLength = 0;
            item.PartitionLeaderEpoch = -1;
            item.Magic = 2;
            item.Crc = 0;
            item.Attributes = RecordBatchAttributes.None;
            item.LastOffsetDelta = 0;
            item.BaseTimestamp = 0;
            item.MaxTimestamp = 0;
            item.ProducerId = -1;
            item.ProducerEpoch = -1;
            item.BaseSequence = -1;
        }
    }

    /// <summary>
    /// Rents a RecordBatch from the pool or creates a new one.
    /// Caller must call <see cref="ReturnToPool"/> after the batch is fully processed.
    /// Consumer-read batches are returned by their owning <c>PendingFetchData</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static RecordBatch RentFromPool()
    {
        RecordBatch batch = s_pool.Rent();
        batch._returnedToPoolFlag = 0;
        Volatile.Write(ref batch._disposed, 0);
        return batch;
    }

    /// <summary>
    /// Returns this RecordBatch to the pool for reuse. Clears all references to avoid
    /// holding onto Records data. Producer callers must call
    /// <see cref="ReturnPreCompressedBuffer"/> first when applicable.
    /// </summary>
    internal void ReturnToPool()
    {
        // Guard against double-return (e.g. multiple Dispose() calls).
        // Interlocked.Exchange ensures exactly one thread passes this gate.
        if (Interlocked.Exchange(ref _returnedToPoolFlag, 1) != 0)
        {
            return;
        }

        s_pool.Return(this);
        int trackedThreadId = Volatile.Read(ref s_trackedReturnThreadId);
        if (trackedThreadId != 0 && trackedThreadId == Environment.CurrentManagedThreadId)
        {
            Interlocked.Increment(ref s_trackedReturnCount);
        }
    }

    /// <summary>
    /// Creates a new RecordBatch with updated producer state (PID, epoch, base sequence).
    /// All other fields are copied from this instance. Records reference is shared (immutable).
    /// CRC is recomputed automatically during Write().
    /// Used during epoch bump recovery to rewrite stale batches with new sequence numbers.
    /// </summary>
    /// <remarks>
    /// The caller must call <see cref="ReturnToPool"/> on the old batch (this instance)
    /// after calling this method, since ownership of pooled resources (e.g. PreCompressedRecords)
    /// is transferred to the new batch.
    /// </remarks>
    internal RecordBatch WithProducerState(long producerId, short producerEpoch, int baseSequence)
    {
        RecordBatch batch = RentFromPool();
        batch.BaseOffset = BaseOffset;
        batch.BatchLength = BatchLength;
        batch.PartitionLeaderEpoch = PartitionLeaderEpoch;
        batch.Magic = Magic;
        batch.Crc = 0; // Will be recomputed during Write()
        batch.Attributes = Attributes;
        batch.LastOffsetDelta = LastOffsetDelta;
        batch.BaseTimestamp = BaseTimestamp;
        batch.MaxTimestamp = MaxTimestamp;
        batch.ProducerId = producerId;
        batch.ProducerEpoch = producerEpoch;
        batch.BaseSequence = baseSequence;
        batch.Records = Records;
        batch._preEncodedRecords = _preEncodedRecords;
        batch._segmentedPreEncodedRecords = _segmentedPreEncodedRecords;
        batch._hasPreEncodedRecords = _hasPreEncodedRecords;
        batch._hasSegmentedPreEncodedRecords = _hasSegmentedPreEncodedRecords;
        batch._preEncodedRecordsCrc = _preEncodedRecordsCrc;
        batch._hasPreEncodedRecordsCrc = _hasPreEncodedRecordsCrc;

        // Transfer pre-compressed data — records content is unchanged,
        // only header fields differ (CRC is recomputed in Write()).
        if (PreCompressedRecords is not null)
        {
            batch.PreCompressedRecords = PreCompressedRecords;
            batch.PreCompressedLength = PreCompressedLength;
            batch.PreCompressedType = PreCompressedType;
            batch.PreCompressedRecordsCrc = PreCompressedRecordsCrc;

            // Clear from old batch to prevent double-return to ArrayPool
            PreCompressedRecords = null;
            PreCompressedLength = 0;
            PreCompressedType = CompressionType.None;
            PreCompressedRecordsCrc = 0;
        }

        return batch;
    }

    /// <summary>
    /// Writes the record batch to the output buffer.
    /// </summary>
    /// <remarks>
    /// <para>Current encoding requests one contiguous destination span for the CRC field plus
    /// the CRC-covered batch body. This keeps the array-backed writer path zero-copy and
    /// lets the CRC be backpatched in place, but it means segmented writers must be able
    /// to provide that full span. A streaming writer path would need incremental CRC32C
    /// calculation while emitting fields and records in smaller segments.</para>
    /// <para>Write does not mutate batch state — the CRC is computed into the output only —
    /// and may be invoked repeatedly on the same instance. The epoch-bump rewrite path
    /// (<see cref="WithProducerState"/>) and the benchmarks rely on this.</para>
    /// </remarks>
    /// <returns>
    /// The exact number of bytes written to <paramref name="output"/>. Callers that
    /// pre-compute an encoded size (e.g. the PRODUCE records length prefix) must verify it
    /// against this value: a mismatch means the batch changed between sizing and writing,
    /// and emitting the frame would desync the connection's outgoing byte stream.
    /// </returns>
    public int Write(IBufferWriter<byte> output, CompressionType compression = CompressionType.None, CompressionCodecRegistry? codecs = null)
    {
        var writer = new KafkaProtocolWriter(output);
        IReadOnlyList<Record> records = Records;

        // Determine the effective compression and records data to write.
        // If pre-compressed at seal time, use that data directly (skip CPU-bound compression
        // on the send loop thread). Otherwise, serialize and compress inline.
        ReadOnlySpan<byte> compressedRecords;
        ReadOnlySequence<byte> segmentedRecords = default;
        bool recordsAreSegmented = false;
        uint compressedRecordsCrc;
        CompressionType effectiveCompression;

        // Rent a scratch cache only when needed (no pre-compressed data available).
        // The cache is returned in the finally block to bound total retained buffers.
        SerializationCache? cache = null;
        try
        {
            if (PreCompressedRecords is not null)
            {
                // Pre-compressed at seal time — use the stored data directly
                compressedRecords = PreCompressedRecords.AsSpan(0, PreCompressedLength);
                compressedRecordsCrc = PreCompressedRecordsCrc;
                effectiveCompression = PreCompressedType;
            }
            else if (_hasSegmentedPreEncodedRecords)
            {
                compressedRecords = default;
                segmentedRecords = _segmentedPreEncodedRecords;
                recordsAreSegmented = true;
                compressedRecordsCrc = GetPreEncodedRecordsCrc();
                effectiveCompression = CompressionType.None;
            }
            else if (_hasPreEncodedRecords)
            {
                compressedRecords = _preEncodedRecords.Span;
                compressedRecordsCrc = GetPreEncodedRecordsCrc();
                effectiveCompression = CompressionType.None;
            }
            else
            {
                cache = RentSerializationCache();

                // Serialize records to pooled scratch buffer
                PooledReusableBufferWriter recordsBuffer = GetRecordsBuffer(cache);
                var recordsWriter = new KafkaProtocolWriter(recordsBuffer);

                WriteRecords(records, ref recordsWriter);

                // Apply compression if needed
                if (compression != CompressionType.None)
                {
                    CompressionCodecRegistry registry = codecs ?? CompressionCodecRegistry.Default;
                    ICompressionCodec codec = registry.GetCodec(compression);
                    PooledReusableBufferWriter compressedBuffer = GetCompressedBuffer(cache);
                    codec.Compress(new ReadOnlySequence<byte>(recordsBuffer.WrittenMemory), compressedBuffer);
                    compressedRecords = compressedBuffer.WrittenSpan;
                    compressedRecordsCrc = Crc32C.Compute(compressedBuffer.WrittenSpan);
                    effectiveCompression = compression;
                }
                else
                {
                    compressedRecords = recordsBuffer.WrittenSpan;
                    compressedRecordsCrc = Crc32C.Compute(recordsBuffer.WrittenSpan);
                    effectiveCompression = CompressionType.None;
                }
            }

            // Calculate batch length: from partition leader epoch to end
            // 4 (partition leader epoch) + 1 (magic) + 4 (crc) + 2 (attributes) +
            // 4 (last offset delta) + 8 (base timestamp) + 8 (max timestamp) +
            // 8 (producer id) + 2 (producer epoch) + 4 (base sequence) + 4 (records count) + records
            int recordsLength = recordsAreSegmented
                ? checked((int)segmentedRecords.Length)
                : compressedRecords.Length;
            int batchLength = BatchHeaderSize + recordsLength;

            writer.WriteInt64(BaseOffset);
            writer.WriteInt32(batchLength);
            writer.WriteInt32(PartitionLeaderEpoch);
            writer.WriteUInt8(Magic);

            // CRC content size: 2 (attributes) + 4 (lastOffsetDelta) + 8 (baseTimestamp) +
            // 8 (maxTimestamp) + 8 (producerId) + 2 (producerEpoch) + 4 (baseSequence) +
            // 4 (recordsCount) + compressedRecords = 40 + records
            int crcContentSize = CrcContentFixedSize + recordsLength;

            // Get one contiguous span for CRC (4 bytes) + content, write content directly,
            // calculate CRC, and backpatch. This avoids a crcBuffer intermediate copy, but
            // is the current contiguous-destination constraint documented on Write().
            Span<byte> crcAndContentSpan = output.GetSpan(4 + crcContentSize);
            Span<byte> contentSpan = crcAndContentSpan.Slice(4); // Content starts after CRC

            short attributes = (short)Attributes;
            if (effectiveCompression != CompressionType.None)
            {
                attributes = (short)((attributes & ~0x07) | (int)effectiveCompression);
            }

            int offset = 0;
            BinaryPrimitives.WriteInt16BigEndian(contentSpan[offset..], attributes);
            offset += 2;
            BinaryPrimitives.WriteInt32BigEndian(contentSpan[offset..], LastOffsetDelta);
            offset += 4;
            BinaryPrimitives.WriteInt64BigEndian(contentSpan[offset..], BaseTimestamp);
            offset += 8;
            BinaryPrimitives.WriteInt64BigEndian(contentSpan[offset..], MaxTimestamp);
            offset += 8;
            BinaryPrimitives.WriteInt64BigEndian(contentSpan[offset..], ProducerId);
            offset += 8;
            BinaryPrimitives.WriteInt16BigEndian(contentSpan[offset..], ProducerEpoch);
            offset += 2;
            BinaryPrimitives.WriteInt32BigEndian(contentSpan[offset..], BaseSequence);
            offset += 4;
            BinaryPrimitives.WriteInt32BigEndian(contentSpan[offset..], records.Count);
            offset += 4;
            uint headerCrc = Crc32C.Compute(contentSpan[..CrcContentFixedSize]);
            if (recordsAreSegmented)
            {
                segmentedRecords.CopyTo(contentSpan[offset..]);
            }
            else
            {
                compressedRecords.CopyTo(contentSpan[offset..]);
            }

            uint crc = Crc32C.Combine(headerCrc, compressedRecordsCrc, recordsLength);

            // Backpatch CRC at the beginning
            BinaryPrimitives.WriteInt32BigEndian(crcAndContentSpan, (int)crc);

            // Advance the output by the full amount written.
            // Must happen before ReturnSerializationCache in the finally block,
            // because compressedRecords may reference the cache's buffer writer.
            output.Advance(4 + crcContentSize);

            return TotalBatchHeaderSize + recordsLength;
        }
        finally
        {
            if (cache is not null)
            {
                ReturnSerializationCache(cache);
            }
        }
    }

    internal bool TryWriteSegmentedHeader(
        IBufferWriter<byte> output,
        CompressionType compression,
        out ReadOnlySequence<byte> encodedRecords)
    {
        uint encodedRecordsCrc;
        CompressionType effectiveCompression;
        if (PreCompressedRecords is { } preCompressedRecords)
        {
            encodedRecords = new ReadOnlySequence<byte>(
                preCompressedRecords.AsMemory(0, PreCompressedLength));
            encodedRecordsCrc = PreCompressedRecordsCrc;
            effectiveCompression = PreCompressedType;
        }
        else if (compression == CompressionType.None && _hasPreEncodedRecords)
        {
            encodedRecords = GetPreEncodedRecordsSequence();
            encodedRecordsCrc = GetPreEncodedRecordsCrc();
            effectiveCompression = CompressionType.None;
        }
        else
        {
            encodedRecords = default;
            return false;
        }

        var writer = new KafkaProtocolWriter(output);
        writer.WriteInt64(BaseOffset);
        int encodedRecordsLength = checked((int)encodedRecords.Length);
        writer.WriteInt32(BatchHeaderSize + encodedRecordsLength);
        writer.WriteInt32(PartitionLeaderEpoch);
        writer.WriteUInt8(Magic);

        Span<byte> crcAndContentSpan = output.GetSpan(sizeof(uint) + CrcContentFixedSize);
        Span<byte> contentSpan = crcAndContentSpan[sizeof(uint)..];
        short attributes = (short)Attributes;
        if (effectiveCompression != CompressionType.None)
        {
            attributes = (short)((attributes & ~0x07) | (int)effectiveCompression);
        }

        BinaryPrimitives.WriteInt16BigEndian(contentSpan, attributes);
        BinaryPrimitives.WriteInt32BigEndian(contentSpan[2..], LastOffsetDelta);
        BinaryPrimitives.WriteInt64BigEndian(contentSpan[6..], BaseTimestamp);
        BinaryPrimitives.WriteInt64BigEndian(contentSpan[14..], MaxTimestamp);
        BinaryPrimitives.WriteInt64BigEndian(contentSpan[22..], ProducerId);
        BinaryPrimitives.WriteInt16BigEndian(contentSpan[30..], ProducerEpoch);
        BinaryPrimitives.WriteInt32BigEndian(contentSpan[32..], BaseSequence);
        BinaryPrimitives.WriteInt32BigEndian(contentSpan[36..], Records.Count);

        uint headerCrc = Crc32C.Compute(contentSpan[..CrcContentFixedSize]);
        uint crc = Crc32C.Combine(headerCrc, encodedRecordsCrc, encodedRecordsLength);
        BinaryPrimitives.WriteInt32BigEndian(crcAndContentSpan, (int)crc);
        output.Advance(sizeof(uint) + CrcContentFixedSize);
        return true;
    }

    internal bool CanWriteSegmented(CompressionType compression)
    {
        return PreCompressedRecords is not null
            || (compression == CompressionType.None && _hasPreEncodedRecords);
    }

    internal int GetEncodedSize(CompressionType compression = CompressionType.None)
    {
        int recordsLength = GetEncodedRecordsLength(compression);
        return checked(TotalBatchHeaderSize + recordsLength);
    }

    private int GetEncodedRecordsLength(CompressionType compression)
    {
        if (PreCompressedRecords is not null)
        {
            return PreCompressedLength;
        }

        if (compression != CompressionType.None)
        {
            throw new InvalidOperationException("Compressed RecordBatch size requires pre-compressed records.");
        }

        if (_hasPreEncodedRecords)
        {
            return GetPreEncodedRecordsLength();
        }

        return GetEncodedRecordsLength(Records);
    }

    private ReadOnlySequence<byte> GetPreEncodedRecordsSequence()
    {
        return _hasSegmentedPreEncodedRecords
            ? _segmentedPreEncodedRecords
            : new ReadOnlySequence<byte>(_preEncodedRecords);
    }

    private int GetPreEncodedRecordsLength()
    {
        return _hasSegmentedPreEncodedRecords
            ? checked((int)_segmentedPreEncodedRecords.Length)
            : _preEncodedRecords.Length;
    }

    private static void WriteRecords(IReadOnlyList<Record> records, ref KafkaProtocolWriter writer)
    {
        switch (records)
        {
            case Record[] array:
                WriteRecordSpan(array, ref writer);
                return;
            case LazyRecordList lazyRecords:
                lazyRecords.EnsureAllParsed();
                Record[]? parsedRecords = lazyRecords.GetParsedArray();
                if (parsedRecords is not null)
                {
                    WriteRecordSpan(parsedRecords.AsSpan(0, lazyRecords.Count), ref writer);
                }

                return;
            default:
                WriteRecordList(records, ref writer);
                return;
        }
    }

    private static void WriteRecordSpan(ReadOnlySpan<Record> records, ref KafkaProtocolWriter writer)
    {
        foreach (ref readonly Record record in records)
        {
            record.Write(ref writer);
        }
    }

    private static void WriteRecordList(IReadOnlyList<Record> records, ref KafkaProtocolWriter writer)
    {
        int count = records.Count;
        for (int i = 0; i < count; i++)
        {
            Record record = records[i];
            record.Write(ref writer);
        }
    }

    private static int GetEncodedRecordsLength(IReadOnlyList<Record> records)
    {
        return records switch
        {
            Record[] array => GetEncodedRecordSpanLength(array),
            LazyRecordList lazyRecords => GetEncodedLazyRecordListLength(lazyRecords),
            _ => GetEncodedRecordListLength(records)
        };
    }

    private static int GetEncodedLazyRecordListLength(LazyRecordList lazyRecords)
    {
        lazyRecords.EnsureAllParsed();
        Record[]? parsedRecords = lazyRecords.GetParsedArray();
        return parsedRecords is null ? 0 : GetEncodedRecordSpanLength(parsedRecords.AsSpan(0, lazyRecords.Count));
    }

    private static int GetEncodedRecordSpanLength(ReadOnlySpan<Record> records)
    {
        int recordsLength = 0;
        foreach (ref readonly Record record in records)
        {
            checked
            {
                recordsLength += GetEncodedRecordLength(in record);
            }
        }

        return recordsLength;
    }

    private static int GetEncodedRecordListLength(IReadOnlyList<Record> records)
    {
        int recordsLength = 0;
        int count = records.Count;
        for (int i = 0; i < count; i++)
        {
            Record record = records[i];
            checked
            {
                recordsLength += GetEncodedRecordLength(in record);
            }
        }

        return recordsLength;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEncodedRecordLength(in Record record)
    {
        int bodySize = record.CachedBodySize > 0
            ? record.CachedBodySize
            : Record.ComputeBodySize(
                record.TimestampDelta,
                record.OffsetDelta,
                record.IsKeyNull,
                record.Key.Length,
                record.IsValueNull,
                record.Value.Length,
                record.Headers,
                record.EffectiveHeaderCount);

        return checked(Record.VarIntSize(bodySize) + bodySize);
    }

    /// <summary>
    /// Reads a RecordBatch from the protocol reader.
    /// Records are parsed lazily to avoid allocations for unconsumed records.
    /// </summary>
    /// <param name="reader">The protocol reader.</param>
    /// <param name="codecs">Optional compression codec registry.</param>
    /// <param name="availableBytes">
    /// Maximum bytes available for this batch in the partition records section.
    /// When a fetch response is truncated by max_bytes limits, the last batch's
    /// batchLength may exceed the actual data available. If so, the reader is
    /// advanced to the partition boundary and <see cref="InsufficientDataException"/>
    /// is thrown. Defaults to <see cref="int.MaxValue"/> (no boundary enforcement).
    /// </param>
    /// <remarks>
    /// If a ResponseParsingContext with pooled memory is active, the records will reference
    /// the pooled buffer directly (zero-copy). The first batch to be parsed will take ownership
    /// of the pooled memory, and subsequent batches will share it.
    /// Call Dispose() on the batch to release the pooled memory when done.
    /// </remarks>
    public static RecordBatch Read(
        ref KafkaProtocolReader reader,
        CompressionCodecRegistry? codecs = null,
        int availableBytes = int.MaxValue)
    {
        return Read(ref reader, codecs, availableBytes, checkCrcs: false);
    }

    /// <summary>
    /// Reads a RecordBatch and optionally verifies its CRC-32C before decompression.
    /// </summary>
    public static RecordBatch Read(
        ref KafkaProtocolReader reader,
        CompressionCodecRegistry? codecs,
        int availableBytes,
        bool checkCrcs)
    {
        // Bounded only while a consumer parses a Fetch response; other callers decode their own data.
        AbortedTransactionTracker none = default;
        return ReadCore(ref reader, codecs, availableBytes, checkCrcs, ArrayPool<byte>.Shared, borrowResponseMemory: true,
            ResponseParsingContext.MaxDecompressedBatchBytes, ref none);
    }

    internal static RecordBatch Read(
        ref KafkaProtocolReader reader,
        CompressionCodecRegistry? codecs,
        int availableBytes,
        int maxDecompressedBatchBytes)
    {
        AbortedTransactionTracker none = default;
        return ReadCore(ref reader, codecs, availableBytes, false, ArrayPool<byte>.Shared, borrowResponseMemory: true,
            maxDecompressedBatchBytes, ref none);
    }

    /// <summary>
    /// Fetch parsing. <paramref name="abortedTransactions"/> follows the partition's batches in order; under
    /// read_committed, a data batch of an aborted transaction is returned with its header and no records,
    /// without decompressing or copying them, as the consumer skips its records anyway.
    /// </summary>
    internal static RecordBatch Read(
        ref KafkaProtocolReader reader,
        int availableBytes,
        ref AbortedTransactionTracker abortedTransactions)
    {
        return ReadCore(ref reader, null, availableBytes, false, ArrayPool<byte>.Shared, borrowResponseMemory: true,
            ResponseParsingContext.MaxDecompressedBatchBytes, ref abortedTransactions);
    }

    // The reader spans the rest of one partition's ShareFetch records. A broker truncates the
    // last batch at the response byte limit; bounding the read by what remains reports that
    // tail as InsufficientDataException, which the parser skips, instead of malformed data.
    internal static RecordBatch ReadForShareConsumer(
        ref KafkaProtocolReader reader, CompressionCodecRegistry? codecs, ArrayPool<byte> recordDataPool,
        int maxDecompressedBatchBytes)
    {
        AbortedTransactionTracker none = default;
        return ReadCore(ref reader, codecs, (int)Math.Min(reader.Remaining, int.MaxValue), false, recordDataPool,
            borrowResponseMemory: false, maxDecompressedBatchBytes, ref none);
    }

    private const int MagicOffset = BatchBodyOffset + sizeof(int);

    // Header field readers for a span whose length was checked once for the whole header.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadInt64BigEndian(ref byte header, int offset)
    {
        long value = Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref header, offset));
        return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadInt32BigEndian(ref byte header, int offset)
    {
        int value = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref header, offset));
        return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short ReadInt16BigEndian(ref byte header, int offset)
    {
        short value = Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref header, offset));
        return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowUnsupportedMagic(byte magic)
    {
        throw new NotSupportedException($"Unsupported record batch magic byte: {magic}. Only v2 (magic=2) is supported.");
    }

    private static RecordBatch ReadCore(
        ref KafkaProtocolReader reader, CompressionCodecRegistry? codecs, int availableBytes,
        bool checkCrcs, ArrayPool<byte> recordDataPool, bool borrowResponseMemory, int maxDecompressedBatchBytes,
        ref AbortedTransactionTracker abortedTransactions)
    {
        if (availableBytes < TotalBatchHeaderSize)
        {
            if (availableBytes > 0)
            {
                reader.Skip(availableBytes);
            }

            throw new InsufficientDataException();
        }

        long baseOffset;
        int batchLength;
        int partitionLeaderEpoch;
        uint crc;
        RecordBatchAttributes attributes;
        int lastOffsetDelta;
        long baseTimestamp;
        long maxTimestamp;
        long producerId;
        short producerEpoch;
        int baseSequence;
        int recordCount;
        if (reader.TryReadContiguousSpan(TotalBatchHeaderSize, out ReadOnlySpan<byte> headerBytes))
        {
            // One bounds check for the whole fixed header instead of one per field.
            ref byte header = ref MemoryMarshal.GetReference(headerBytes);
            byte magic = Unsafe.Add(ref header, MagicOffset);
            if (magic != 2)
            {
                ThrowUnsupportedMagic(magic);
            }

            baseOffset = ReadInt64BigEndian(ref header, 0);
            batchLength = ReadInt32BigEndian(ref header, BatchLengthOffset);
            partitionLeaderEpoch = ReadInt32BigEndian(ref header, BatchBodyOffset);
            crc = (uint)ReadInt32BigEndian(ref header, CrcOffset);
            attributes = (RecordBatchAttributes)ReadInt16BigEndian(ref header, CrcContentOffset);
            lastOffsetDelta = ReadInt32BigEndian(ref header, LastOffsetDeltaOffset);
            baseTimestamp = ReadInt64BigEndian(ref header, LastOffsetDeltaOffset + sizeof(int));
            maxTimestamp = ReadInt64BigEndian(ref header, LastOffsetDeltaOffset + sizeof(int) + sizeof(long));
            producerId = ReadInt64BigEndian(ref header, LastOffsetDeltaOffset + sizeof(int) + (2 * sizeof(long)));
            producerEpoch = ReadInt16BigEndian(ref header, LastOffsetDeltaOffset + sizeof(int) + (3 * sizeof(long)));
            baseSequence = ReadInt32BigEndian(ref header, TotalBatchHeaderSize - (2 * sizeof(int)));
            recordCount = ReadInt32BigEndian(ref header, TotalBatchHeaderSize - sizeof(int));
        }
        else
        {
            baseOffset = reader.ReadInt64();
            batchLength = reader.ReadInt32();
            partitionLeaderEpoch = reader.ReadInt32();
            byte magic = reader.ReadUInt8();
            if (magic != 2)
            {
                ThrowUnsupportedMagic(magic);
            }

            crc = (uint)reader.ReadInt32();
            attributes = (RecordBatchAttributes)reader.ReadInt16();
            lastOffsetDelta = reader.ReadInt32();
            baseTimestamp = reader.ReadInt64();
            maxTimestamp = reader.ReadInt64();
            producerId = reader.ReadInt64();
            producerEpoch = reader.ReadInt16();
            baseSequence = reader.ReadInt32();
            recordCount = reader.ReadInt32();
        }

        int recordsLength = batchLength - BatchHeaderSize;

        // Batch truncated by fetch size limit — skip remaining data and signal to caller.
        int maxRecordsLength = Math.Max(0, availableBytes - TotalBatchHeaderSize);
        if (recordsLength > maxRecordsLength)
        {
            reader.Skip(maxRecordsLength);
            throw new InsufficientDataException();
        }

        // Check compression type from attributes
        var compression = (CompressionType)((int)attributes & 0x07);

        // Capture the raw record data
        ReadOnlyMemory<byte> rawRecordData = reader.ReadMemorySlice(recordsLength);

        if (checkCrcs || ResponseParsingContext.CheckCrcs)
        {
            // The CRC covers the 40 header bytes after it and the records. Over contiguous
            // memory they were just read as one run, so checksum them in place in one pass.
            uint actualCrc = reader.TryGetConsumedSpan(CrcContentFixedSize + recordsLength, out ReadOnlySpan<byte> crcContent)
                ? Crc32C.Compute(crcContent)
                : ComputeCrc(
                    attributes,
                    lastOffsetDelta,
                    baseTimestamp,
                    maxTimestamp,
                    producerId,
                    producerEpoch,
                    baseSequence,
                    recordCount,
                    rawRecordData.Span);

            if (actualCrc != crc)
            {
                ThrowCrcMismatch(crc, actualCrc);
            }
        }

        // Determine how to handle the record data based on compression and pooled memory availability
        ReadOnlyMemory<byte> lazyRecordData;
        byte[]? pooledRecordData;
        ICompressionCodec? deferredCodec = null;

        if (abortedTransactions.IsAbortedDataBatch(attributes, producerId, baseOffset))
        {
            // read_committed never delivers an aborted transaction's records. Keep the header, so offsets
            // and transaction tracking go on past it, without decompressing, copying or charging its records.
            // Its codec need not be registered either.
            lazyRecordData = ReadOnlyMemory<byte>.Empty;
            pooledRecordData = null;
            recordCount = 0;
        }
        else if (compression != CompressionType.None)
        {
            // Resolved here, so a missing codec fails the fetch parse as before.
            CompressionCodecRegistry registry = codecs ?? CompressionCodecRegistry.Default;
            ICompressionCodec codec = registry.GetCodecForBatch(compression, baseOffset);
            if (borrowResponseMemory && ResponseParsingContext.HasPooledMemory)
            {
                // A fetch response: keep the compressed bytes in the pooled response buffer, which the
                // consumer owns with the batches, and decompress them when the consumer first reads the
                // batch's records. A response then never holds all its batches decompressed at once.
                ResponseParsingContext.MarkMemoryUsed();
                lazyRecordData = rawRecordData;
                pooledRecordData = null;
                deferredCodec = codec;
            }
            else
            {
                pooledRecordData = Decompress(
                    codec,
                    rawRecordData,
                    recordDataPool,
                    maxDecompressedBatchBytes,
                    baseOffset,
                    lastOffsetDelta,
                    out int writtenLength);
                lazyRecordData = pooledRecordData.AsMemory(0, writtenLength);
            }
        }
        else if (borrowResponseMemory && ResponseParsingContext.HasPooledMemory)
        {
            // Zero-copy: use the raw data directly from the pooled buffer
            // Mark that at least one batch used the pooled memory, so ownership
            // will be transferred to PendingFetchData after parsing completes
            ResponseParsingContext.MarkMemoryUsed();
            lazyRecordData = rawRecordData;
            pooledRecordData = null;
        }
        else
        {
            // No pooled memory available (legacy path or not from network)
            // Use pooled array to avoid GC allocation from ToArray()
            int length = rawRecordData.Length;
            byte[] pooledArray = recordDataPool.Rent(length);
            rawRecordData.Span.CopyTo(pooledArray);
            lazyRecordData = pooledArray.AsMemory(0, length);
            pooledRecordData = pooledArray;
        }

        RecordBatch batch = RentFromPool();
        batch.BaseOffset = baseOffset;
        batch.BatchLength = batchLength;
        batch.PartitionLeaderEpoch = partitionLeaderEpoch;
        batch.Magic = 2; // ReadCore rejects every other magic byte above.
        batch.Crc = crc;
        batch.Attributes = attributes;
        batch.LastOffsetDelta = lastOffsetDelta;
        batch.BaseTimestamp = baseTimestamp;
        batch.MaxTimestamp = maxTimestamp;
        batch.ProducerId = producerId;
        batch.ProducerEpoch = producerEpoch;
        batch.BaseSequence = baseSequence;
        batch.InitializeLazyRecords(lazyRecordData, pooledRecordData, recordCount);
        batch._recordDataPool = ReferenceEquals(recordDataPool, ArrayPool<byte>.Shared) ? null : recordDataPool;
        if (deferredCodec is not null)
        {
            batch._deferredCodec = deferredCodec;
            batch._deferredBudget = ResponseParsingContext.DecompressedBudget;
            batch._deferredMaxDecompressedBytes = maxDecompressedBatchBytes;
        }

        return batch;
    }

    /// <summary>
    /// Decompresses a batch's records into an array rented from <paramref name="pool"/>, which the caller
    /// then owns. Decompresses straight into the array that the batch keeps, without a scratch copy.
    /// </summary>
    private static byte[] Decompress(
        ICompressionCodec codec,
        ReadOnlyMemory<byte> compressed,
        ArrayPool<byte> pool,
        int maxDecompressedBatchBytes,
        long baseOffset,
        int lastOffsetDelta,
        out int writtenLength)
    {
        // Estimate 4x expansion. The limit bounds what a small, highly compressed batch can cost.
        int estimatedSize = (int)Math.Min((long)compressed.Length * 4, maxDecompressedBatchBytes);
        using var decompressWriter = DetachableBufferWriter.Rent(pool, estimatedSize, maxDecompressedBatchBytes);
        try
        {
            codec.Decompress(new ReadOnlySequence<byte>(compressed), decompressWriter);
        }
        catch (Exception ex) when (decompressWriter.LimitExceeded)
        {
            // The flag, not the exception type: a codec may wrap what the writer threw.
            // A negative delta from a corrupt header must not send a seek back into the batch.
            throw new DecompressedBatchTooLargeException(
                baseOffset, baseOffset + Math.Max(lastOffsetDelta, 0) + 1, maxDecompressedBatchBytes, ex);
        }

        // Transfer ownership of the pooled array — Dispose is a no-op after DetachBuffer.
        return decompressWriter.DetachBuffer(out writtenLength);
    }

    // Multi-segment readers: rebuild the header bytes, then extend their checksum with the records.
    private static uint ComputeCrc(
        RecordBatchAttributes attributes,
        int lastOffsetDelta,
        long baseTimestamp,
        long maxTimestamp,
        long producerId,
        short producerEpoch,
        int baseSequence,
        int recordCount,
        ReadOnlySpan<byte> recordData)
    {
        Span<byte> header = stackalloc byte[CrcContentFixedSize];
        BinaryPrimitives.WriteInt16BigEndian(header, (short)attributes);
        BinaryPrimitives.WriteInt32BigEndian(header[2..], lastOffsetDelta);
        BinaryPrimitives.WriteInt64BigEndian(header[6..], baseTimestamp);
        BinaryPrimitives.WriteInt64BigEndian(header[14..], maxTimestamp);
        BinaryPrimitives.WriteInt64BigEndian(header[22..], producerId);
        BinaryPrimitives.WriteInt16BigEndian(header[30..], producerEpoch);
        BinaryPrimitives.WriteInt32BigEndian(header[32..], baseSequence);
        BinaryPrimitives.WriteInt32BigEndian(header[36..], recordCount);

        return Crc32C.Update(Crc32C.Compute(header), recordData);
    }

    [DoesNotReturn]
    private static void ThrowCrcMismatch(uint expectedCrc, uint actualCrc)
    {
        throw new InvalidDataException(
            $"Record batch CRC mismatch: expected 0x{expectedCrc:X8}, computed 0x{actualCrc:X8}.");
    }
}

/// <summary>
/// A lazy list that parses records on-demand from raw byte data.
/// Records are only parsed when accessed, avoiding allocations for unconsumed records.
/// Uses pooled lists to avoid per-batch allocations.
/// </summary>
/// <remarks>
/// When used with zero-copy parsing, the raw data references the pooled network buffer.
/// The memory ownership is managed at the PendingFetchData level, not here.
/// Dispose marks the list as disposed and returns the pooled list for reuse.
/// </remarks>
/// <summary>
/// Wraps a pooled byte array as ReadOnlyMemory with proper cleanup semantics.
/// When the owning LazyRecordList is disposed, the array is returned to the pool.
/// </summary>
internal readonly struct PooledRecordData
{
    private readonly byte[] _pooledArray;
    private readonly int _length;

    public PooledRecordData(byte[] pooledArray, int length)
    {
        _pooledArray = pooledArray;
        _length = length;
    }

    public ReadOnlyMemory<byte> Memory => _pooledArray.AsMemory(0, _length);

    public byte[]? PooledArray => _pooledArray;

    public static implicit operator ReadOnlyMemory<byte>(PooledRecordData data)
    {
        return data.Memory;
    }
}

/// <summary>
/// Count-only producer record view. Producer batches already contain encoded records, so send
/// paths need only the count and never materialize <see cref="Record"/> instances.
/// </summary>
internal sealed class ProducerRecordCountList : IReadOnlyList<Record>, IDisposable
{
    private static readonly ProducerRecordCountListPool s_pool = new();
    private int _count;
    private int _disposed;

    private sealed class ProducerRecordCountListPool()
        : ObjectPool<ProducerRecordCountList>(2048)
    {
        protected override ProducerRecordCountList Create()
        {
            return new();
        }
        protected override void Reset(ProducerRecordCountList item)
        {
            item._count = 0;
        }
    }

    private ProducerRecordCountList()
    {
    }

    internal static ProducerRecordCountList Rent(int count)
    {
        ProducerRecordCountList list = s_pool.Rent();
        list._count = count;
        Volatile.Write(ref list._disposed, 0);
        return list;
    }

    public int Count => Volatile.Read(ref _disposed) == 0
        ? _count
        : throw new ObjectDisposedException(nameof(ProducerRecordCountList));

    public Record this[int index]
    {
        get
        {
            throw new NotSupportedException(
                "Producer record data is retained in encoded form and cannot be indexed.");
        }
    }

    public IEnumerator<Record> GetEnumerator()
    {
        throw new NotSupportedException(
        "Producer record data is retained in encoded form and cannot be enumerated.");
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            s_pool.Return(this);
        }
    }
}

internal sealed class LazyRecordList : IReadOnlyList<Record>, IDisposable
{
    // Pool for reusing LazyRecordList instances to eliminate per-batch class allocation.
    private const int DefaultMaxPooledInstances = 256;
    private static readonly LazyRecordListPool s_instancePool = new();

    private sealed class LazyRecordListPool() : ObjectPool<LazyRecordList>(DefaultMaxPooledInstances)
    {
        protected override LazyRecordList Create()
        {
            return new();
        }
        protected override void Reset(LazyRecordList item)
        {
        }
    }

    internal static int MaxPoolSizeValue => s_instancePool.MaxPoolSize;

    internal static void RatchetPoolSize(int newSize)
    {
        s_instancePool.RatchetMaxPoolSize(newSize);
    }

    private ReadOnlyMemory<byte> _rawData;
    private byte[]? _pooledArray; // Track pooled array for cleanup (mutable for idempotent dispose)
    private int _count;
    private Record[]? _parsedRecords; // Rented from ArrayPool<Record>.Shared
    private int _parsedCount;         // Number of records parsed into _parsedRecords
    private int _nextParseOffset;
    private bool _truncatedTail;
    private bool _hasPooledHeaders; // Whether any parsed record rented a Header[]
    private int _disposed;
    private RecordHeaderRoutingPlan? _headerRoutingPlan;

    private LazyRecordList()
    {
    }

    /// <summary>
    /// Rents a LazyRecordList from the pool or creates a new one.
    /// </summary>
    internal static LazyRecordList Create(ReadOnlyMemory<byte> rawData, int count)
    {
        LazyRecordList instance = Rent();
        instance._rawData = rawData;
        instance._pooledArray = null;
        instance._count = count;
        instance._truncatedTail = false;
        return instance;
    }

    /// <summary>
    /// Rents a LazyRecordList from the pool or creates a new one, with pooled byte array ownership.
    /// </summary>
    internal static LazyRecordList Create(PooledRecordData pooledData, int count)
    {
        LazyRecordList instance = Rent();
        instance._rawData = pooledData.Memory;
        instance._pooledArray = pooledData.PooledArray;
        instance._count = count;
        instance._truncatedTail = false;
        return instance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static LazyRecordList Rent()
    {
        LazyRecordList instance = s_instancePool.Rent();
        Volatile.Write(ref instance._disposed, 0);
        return instance;
    }

    public int Count => _count;

    /// <summary>Whether parsing found fewer records than were declared.</summary>
    internal bool HasTruncatedTail => _truncatedTail;

    /// <summary>
    /// Eagerly parses all records in the batch at once.
    /// Call this before sequential access to avoid per-record lazy parse overhead
    /// (disposed check + bounds check + EnsureParsedUpTo per indexer access).
    /// After this call, indexer access is a simple array lookup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureAllParsed()
    {
        if (_count > 0 && (_parsedRecords is null || _parsedCount < _count))
        {
            EnsureParsedUpTo(_count - 1);
        }
    }

    /// <summary>
    /// Returns the underlying parsed records array for direct access,
    /// bypassing the IReadOnlyList indexer overhead (Volatile.Read + disposed check +
    /// EnsureParsedUpTo call per access). Only valid after <see cref="EnsureAllParsed"/>.
    /// The array may be oversized (rented from ArrayPool); use <see cref="Count"/> for bounds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Record[]? GetParsedArray()
    {
        return _parsedRecords;
    }

    internal void ConfigureHeaderRouting(RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        if (ReferenceEquals(_headerRoutingPlan, headerRoutingPlan))
        {
            return;
        }

        _headerRoutingPlan = headerRoutingPlan;
        if (headerRoutingPlan is not null && _parsedRecords is { } parsedRecords)
        {
            for (int index = 0; index < _parsedCount; index++)
            {
                parsedRecords[index] = parsedRecords[index].IndexPooledHeaders(headerRoutingPlan);
            }
        }
    }

    public Record this[int index]
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LazyRecordList));
            }

            if (index < 0 || index >= _count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            EnsureParsedUpTo(index);

            // Re-check after parsing — EnsureParsedUpTo may have reduced _count
            // due to truncated data, making this index out of range.
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);

            return _parsedRecords![index];
        }
    }

    public IEnumerator<Record> GetEnumerator()
    {
        for (int i = 0; i < _count; i++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LazyRecordList));
            }

            EnsureParsedUpTo(i);

            // Re-check _count — EnsureParsedUpTo may have reduced it due to truncation.
            if (i >= _count)
            {
                yield break;
            }

            yield return _parsedRecords![i];
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    // Maximum reasonable record count per batch to prevent OOM from malformed data.
    // Kafka's max.message.bytes default is 1MB, with typical records being 1KB+,
    // so 1M records per batch is extremely conservative.
    private const int MaxReasonableRecordCount = 1_000_000;

    private void EnsureParsedUpTo(int index)
    {
        if (_parsedRecords is null)
        {
            // Rent from ArrayPool instead of allocating a List<Record>.
            // Eliminates per-batch List object allocation (~32 bytes) and uses pooled arrays
            // that are returned to the shared pool on dispose.
            int capacityToAllocate = _count > MaxReasonableRecordCount ? 16 : _count;
            _parsedRecords = ArrayPool<Record>.Shared.Rent(capacityToAllocate);
            _parsedCount = 0;
        }

        if (_parsedCount > index || _parsedCount >= _count)
        {
            return;
        }

        // Parse with locals and commit the fields once on exit; the finally commits progress
        // on every exit so disposal still returns the parsed records' header arrays.
        int parsedCount = _parsedCount;
        int parseEnd = Math.Min(index + 1, _count);
        int readerStartOffset = _nextParseOffset;
        ReadOnlyMemory<byte> unparsed = _rawData.Slice(readerStartOffset);
        int unparsedLength = unparsed.Length;
        var reader = new KafkaProtocolReader(unparsed);
        RecordHeaderRoutingPlan? headerRoutingPlan = _headerRoutingPlan;
        Record[] parsedRecords = _parsedRecords;
        int consumed = 0;
        bool hasPooledHeaders = false;
        try
        {
            while (parsedCount < parseEnd)
            {
                // Grow the array if needed (rare: only when _count was capped by MaxReasonableRecordCount)
                if (parsedCount >= parsedRecords.Length)
                {
                    Record[] newArray = ArrayPool<Record>.Shared.Rent(parsedRecords.Length * 2);
                    parsedRecords.AsSpan(0, parsedCount).CopyTo(newArray);
                    ArrayPool<Record>.Shared.Return(parsedRecords, clearArray: true);
                    parsedRecords = newArray;
                    _parsedRecords = newArray;
                }

                ref Record slot = ref parsedRecords[parsedCount];
                Record.ReadInto(ref reader, headerRoutingPlan, out slot);
                hasPooledHeaders |= slot.Headers is not null;
                parsedCount++;
                consumed = (int)reader.Consumed;
            }
        }
        catch (Exception ex) when (RecordBatch.IsTruncatedRecordTail(ex, unparsedLength - consumed))
        {
            // The raw record data ended before the declared record count. Cap the count to
            // the successfully parsed records. Unambiguous corruption propagates.
            Trace.WriteLine($"Dekaf: Record parsing error ({ex.GetType().Name}) — {parsedCount} of {_count} records parsed successfully.");
            _count = parsedCount;
            _truncatedTail = true;
        }
        finally
        {
            _parsedCount = parsedCount;
            _nextParseOffset = readerStartOffset + consumed;
            _hasPooledHeaders |= hasPooledHeaders;
        }
    }

    /// <summary>
    /// Marks the list as disposed, returns the pooled Record[] array, and returns
    /// this instance to the instance pool for reuse.
    /// After disposal, accessing records will throw ObjectDisposedException.
    /// Note: Memory ownership is managed at PendingFetchData level for non-compressed data,
    /// but pooled decompression buffers are returned here.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Return pooled byte array if we own one, and null out to prevent double-return.
        // Double-return would allow ArrayPool to hand the same array to two different
        // renters simultaneously, causing data corruption.
        byte[]? pooledArray = _pooledArray;
        _pooledArray = null;
        if (pooledArray is not null)
        {
            ArrayPool<byte>.Shared.Return(pooledArray, clearArray: false);
        }

        // Return pooled Header[] arrays from parsed records before returning Record[] to pool.
        // Records with headers rent Header[] from ArrayPool<Header> in Record.Read().
        Record[]? parsedRecords = _parsedRecords;
        _parsedRecords = null;
        if (parsedRecords is not null)
        {
            // Skip the per-record scan when no parsed record rented a Header[].
            int pooledHeaderScanCount = _hasPooledHeaders ? _parsedCount : 0;
            for (int i = 0; i < pooledHeaderScanCount; i++)
            {
                Header[]? headers = parsedRecords[i].Headers;
                if (headers is not null)
                {
                    // clearArray: true is intentional — Header.Value is ReadOnlyMemory<byte>
                    // referencing the network buffer. Clearing releases those references back
                    // to the GC, preventing the pool from holding onto network buffer memory.
                    ArrayPool<Header>.Shared.Return(headers, clearArray: true);
                }
            }

            ArrayPool<Record>.Shared.Return(parsedRecords, clearArray: true);
        }

        // Reset state for reuse
        _rawData = default;
        _count = 0;
        _parsedCount = 0;
        _nextParseOffset = 0;
        _hasPooledHeaders = false;
        _headerRoutingPlan = null;

        // Return to pool. If full, let GC handle this instance.
        s_instancePool.Return(this);
    }
}

/// <summary>
/// Record batch attributes bit flags.
/// </summary>
[Flags]
public enum RecordBatchAttributes : short
{
    None = 0,

    // Compression type (bits 0-2)
    CompressionNone = 0,
    CompressionGzip = 1,
    CompressionSnappy = 2,
    CompressionLz4 = 3,
    CompressionZstd = 4,

    // Timestamp type (bit 3)
    TimestampTypeCreateTime = 0,
    TimestampTypeLogAppendTime = 0x08,

    // Is transactional (bit 4)
    IsTransactional = 0x10,

    // Is control batch (bit 5)
    IsControlBatch = 0x20,

    // Has delete horizon (bit 6)
    HasDeleteHorizon = 0x40
}

/// <summary>
/// Compression types supported by Kafka.
/// </summary>
public enum CompressionType
{
    None = 0,
    Gzip = 1,
    Snappy = 2,
    Lz4 = 3,
    Zstd = 4,

    /// <summary>
    /// Brotli compression. This is a Dekaf-specific extension and is NOT part of the official
    /// Apache Kafka protocol specification. Value 5 is not assigned by the Kafka protocol;
    /// Kafka brokers will not understand this codec natively and will reject produce requests
    /// that use it unless a custom broker plugin is installed.
    /// The Dekaf producer builder rejects this type, even when both clients have the
    /// <c>Dekaf.Compression.Brotli</c> codec installed; use the codec directly for client-side storage.
    /// Standard Kafka clients (Java, librdkafka, Confluent.Kafka) cannot produce or consume
    /// messages compressed with this type.
    /// </summary>
    Brotli = 5
}

/// <summary>
/// CRC32C implementation for Kafka record batch checksums.
/// Uses the Castagnoli polynomial (0x1EDC6F41) with hardware acceleration (SSE4.2 or Arm CRC32), and
/// carry-less multiplication (PCLMULQDQ or Arm PMULL) to shift a checksum past bytes it did not see.
/// </summary>
internal static class Crc32C
{
    private const uint ReversedPolynomial = 0x82F63B78u;
    private const int TableSize = 256;
    private const int SliceCount = 8;
    private const int PositiveIntBitCount = 31;
#if !NETSTANDARD2_0
    // Short inputs need small chunks to minimize the scalar tail. Larger inputs use wider
    // chunks to amortize the shift that recombines the three independent CRC lanes.
    private const int HardwareParallelChunkSize = 512;
    private const int HardwareParallelBlockSize = HardwareParallelChunkSize * 3;
    private const int HardwareMediumParallelChunkSize = 4_096;
    private const int HardwareMediumParallelBlockSize = HardwareMediumParallelChunkSize * 3;
    private const int HardwareLargeParallelChunkSize = 16_384;
    private const int HardwareLargeInputThreshold = 256 * 1024;
#endif

    private static readonly uint[] s_table = GenerateTable();
    // Element n applies 2^n zero bytes to a CRC, so arbitrary lengths compose from set bits.
    private static readonly uint[][] s_byteShiftPowerOperators = CreateByteShiftPowerOperators();
#if !NETSTANDARD2_0
    // Element n is the multiplier that applies 2^n zero bytes with one carry-less multiply.
    private static readonly uint[] s_byteShiftPowerMultipliers = CreateByteShiftPowerMultipliers();
    private static readonly ParallelTier s_smallTier = new(HardwareParallelChunkSize);
    private static readonly ParallelTier s_mediumTier = new(HardwareMediumParallelChunkSize);
    private static readonly ParallelTier s_largeTier = new(HardwareLargeParallelChunkSize);
#endif

    private static uint[] GenerateTable()
    {
        uint[] table = new uint[SliceCount * TableSize];

        for (int i = 0; i < TableSize; i++)
        {
            uint crc = (uint)i;
            for (int j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ ReversedPolynomial : crc >> 1;
            }

            table[i] = crc;
        }

        for (int slice = 1; slice < SliceCount; slice++)
        {
            int previousOffset = (slice - 1) * TableSize;
            int currentOffset = slice * TableSize;

            for (int i = 0; i < TableSize; i++)
            {
                uint crc = table[previousOffset + i];
                table[currentOffset + i] = table[(int)(crc & 0xFF)] ^ (crc >> 8);
            }
        }

        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        return UpdateState(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }

    public static uint Compute(ReadOnlySequence<byte> data)
    {
        if (data.IsSingleSegment)
        {
            return Compute(data.First.Span);
        }

        // Carry the running state across segments instead of combining per-segment checksums.
        uint state = 0xFFFFFFFFu;
        foreach (ReadOnlyMemory<byte> segment in data)
        {
            state = UpdateState(state, segment.Span);
        }

        return state ^ 0xFFFFFFFFu;
    }

    /// <summary>
    /// Extends the checksum <paramref name="crc"/> of earlier bytes (0 for none) with
    /// <paramref name="data"/>: <c>Update(Compute(a), b) == Compute(a + b)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        return UpdateState(crc ^ 0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Combine(uint prefixCrc, uint suffixCrc, int suffixByteCount)
    {
        return ShiftCrc32C(prefixCrc, suffixByteCount) ^ suffixCrc;
    }

    // Updates a raw (pre-inverted) CRC register.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateState(uint state, ReadOnlySpan<byte> data)
    {
#if !NETSTANDARD2_0
        if (Sse42.IsSupported)
        {
            return UpdateHardware<X86Crc>(state, data);
        }

        if (ArmCrc32.IsSupported)
        {
            return UpdateHardware<ArmCrc>(state, data);
        }
#endif

        return UpdateSoftware(state, data);
    }

#if !NETSTANDARD2_0
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ComputeHardwareX86(ReadOnlySpan<byte> data)
    {
        return UpdateHardware<X86Crc>(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ComputeHardwareX86Scalar(ReadOnlySpan<byte> data)
    {
        return UpdateHardwareSerial<X86Crc>(0xFFFFFFFFu, ref MemoryMarshal.GetReference(data), data.Length)
            ^ 0xFFFFFFFFu;
    }

    internal static uint ComputeHardwareX86Optimized(ReadOnlySpan<byte> data)
    {
        return ComputeHardwareX86(data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ComputeHardwareArm(ReadOnlySpan<byte> data)
    {
        return UpdateHardware<ArmCrc>(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ComputeHardwareArmScalar(ReadOnlySpan<byte> data)
    {
        return UpdateHardwareSerial<ArmCrc>(0xFFFFFFFFu, ref MemoryMarshal.GetReference(data), data.Length)
            ^ 0xFFFFFFFFu;
    }

    internal static uint ComputeHardwareArmOptimized(ReadOnlySpan<byte> data)
    {
        return ComputeHardwareArm(data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateHardware<T>(uint state, ReadOnlySpan<byte> data)
        where T : struct, ICrcHardware
    {
        if (T.Supports64Bit && data.Length >= HardwareParallelBlockSize)
        {
            return UpdateHardwareParallel<T>(state, data);
        }

        return UpdateHardwareSerial<T>(state, ref MemoryMarshal.GetReference(data), data.Length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint UpdateHardwareParallel<T>(uint state, ReadOnlySpan<byte> data)
        where T : struct, ICrcHardware
    {
        ref byte start = ref MemoryMarshal.GetReference(data);
        int length = data.Length;
        int offset = 0;

        // Each tier runs while whole blocks remain, so a large input's tail still runs three lanes.
        if (length >= HardwareLargeInputThreshold)
        {
            state = UpdateParallelBlocks<T>(state, ref start, length, ref offset, s_largeTier);
        }

        if (length - offset >= HardwareMediumParallelBlockSize)
        {
            state = UpdateParallelBlocks<T>(state, ref start, length, ref offset, s_mediumTier);
        }

        state = UpdateParallelBlocks<T>(state, ref start, length, ref offset, s_smallTier);
        return UpdateHardwareSerial<T>(state, ref Unsafe.Add(ref start, offset), length - offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateParallelBlocks<T>(
        uint state, ref byte start, int length, ref int offset, ParallelTier tier)
        where T : struct, ICrcHardware
    {
        int chunkSize = tier.ChunkSize;
        int blockSize = chunkSize * 3;

        while (length - offset >= blockSize)
        {
            // The loop condition proves all three chunks are in range, so read them unchecked.
            ref byte lane0 = ref Unsafe.Add(ref start, offset);
            ref byte lane1 = ref Unsafe.Add(ref lane0, chunkSize);
            ref byte lane2 = ref Unsafe.Add(ref lane1, chunkSize);
            uint crc0 = state;
            uint crc1 = 0u;
            uint crc2 = 0u;

            for (nint i = 0; i < chunkSize; i += sizeof(ulong))
            {
                crc0 = T.Update(crc0, ReadUInt64LittleEndian(ref lane0, i));
                crc1 = T.Update(crc1, ReadUInt64LittleEndian(ref lane1, i));
                crc2 = T.Update(crc2, ReadUInt64LittleEndian(ref lane2, i));
            }

            // crc1/crc2 start from zero, so combine the three independent chains by
            // shifting each raw CRC state as though its following chunks were zero bytes.
            state = ShiftFixed<T>(crc0, tier.TwoChunksMultiplier, tier.TwoChunksOperator)
                ^ ShiftFixed<T>(crc1, tier.ChunkMultiplier, tier.ChunkOperator)
                ^ crc2;
            offset += blockSize;
        }

        return state;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateHardwareSerial<T>(uint crc, ref byte data, int length)
        where T : struct, ICrcHardware
    {
        nint i = 0;

        if (T.Supports64Bit)
        {
            for (; i <= length - sizeof(ulong); i += sizeof(ulong))
            {
                crc = T.Update(crc, ReadUInt64LittleEndian(ref data, i));
            }
        }

        for (; i <= length - sizeof(uint); i += sizeof(uint))
        {
            uint value = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref data, i));
            crc = T.Update(crc, BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value));
        }

        for (; i < length; i++)
        {
            crc = T.Update(crc, Unsafe.Add(ref data, i));
        }

        return crc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUInt64LittleEndian(ref byte source, nint offset)
    {
        ulong value = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, offset));
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShiftFixed<T>(uint crc, uint multiplier, uint[] shiftOperator)
        where T : struct, ICrcHardware
    {
        return T.SupportsMultiply ? T.MultiplyAndReduce(crc, multiplier) : ShiftWithOperator(crc, shiftOperator);
    }

    private static uint ShiftByMultiplying<T>(uint crc, int byteCount)
        where T : struct, ICrcHardware
    {
        uint[] multipliers = s_byteShiftPowerMultipliers;

        while (byteCount > 0)
        {
            crc = T.MultiplyAndReduce(crc, multipliers[BitOperations.TrailingZeroCount(byteCount)]);
            byteCount &= byteCount - 1;
        }

        return crc;
    }

    private static uint[] CreateByteShiftPowerMultipliers()
    {
        uint[] multipliers = new uint[PositiveIntBitCount];
        for (int bit = 0; bit < multipliers.Length; bit++)
        {
            multipliers[bit] = CreateShiftMultiplier(1 << bit);
        }

        return multipliers;
    }

    // Shifting a CRC by n zero bytes multiplies it by x^(8n) mod P. A carry-less multiply of two
    // bit-reflected values followed by the CRC instruction on the 64-bit product computes
    // a * b * x^33 mod P, so the multiplier for n bytes is x^(8n - 33) mod P. The power may be
    // negative, so start from x^-33 (33 inverse one-bit CRC steps from x^0) and shift that.
    private static uint CreateShiftMultiplier(int byteCount)
    {
        uint value = 0x80000000u;
        for (int i = 0; i < 33; i++)
        {
            uint lowBit = value >> 31;
            value = ((value ^ (ReversedPolynomial & (0u - lowBit))) << 1) | lowBit;
        }

        return ShiftCrc32CSlow(value, byteCount);
    }

    private sealed class ParallelTier(int chunkSize)
    {
        public readonly int ChunkSize = chunkSize;
        public readonly uint ChunkMultiplier = CreateShiftMultiplier(chunkSize);
        public readonly uint TwoChunksMultiplier = CreateShiftMultiplier(chunkSize * 2);
        public readonly uint[] ChunkOperator = CreateShiftOperator(chunkSize);
        public readonly uint[] TwoChunksOperator = CreateShiftOperator(chunkSize * 2);
    }

    // Static abstract members let one generic loop serve both instruction sets; the JIT
    // specializes each struct instantiation, so the calls compile to the bare instructions.
    private interface ICrcHardware
    {
        // The 64-bit CRC instruction is available.
        static abstract bool Supports64Bit
        {
            get;
        }

        // Carry-less multiplication and the 64-bit CRC instruction are available.
        static abstract bool SupportsMultiply
        {
            get;
        }

        static abstract uint Update(uint crc, ulong value);

        static abstract uint Update(uint crc, uint value);

        static abstract uint Update(uint crc, byte value);

        // Returns crc * multiplier * x^33 mod P.
        static abstract uint MultiplyAndReduce(uint crc, uint multiplier);
    }

    private readonly struct X86Crc : ICrcHardware
    {
        public static bool Supports64Bit => Sse42.X64.IsSupported;

        public static bool SupportsMultiply => Sse42.X64.IsSupported && Pclmulqdq.IsSupported;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, ulong value)
        {
            return (uint)Sse42.X64.Crc32(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, uint value)
        {
            return Sse42.Crc32(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, byte value)
        {
            return Sse42.Crc32(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint MultiplyAndReduce(uint crc, uint multiplier)
        {
            ulong product = Pclmulqdq.CarrylessMultiply(
                Vector128.CreateScalarUnsafe((ulong)crc),
                Vector128.CreateScalarUnsafe((ulong)multiplier),
                0x00).ToScalar();
            return (uint)Sse42.X64.Crc32(0u, product);
        }
    }

    private readonly struct ArmCrc : ICrcHardware
    {
        public static bool Supports64Bit => ArmCrc32.Arm64.IsSupported;

        public static bool SupportsMultiply => ArmCrc32.Arm64.IsSupported && ArmAes.IsSupported;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, ulong value)
        {
            return ArmCrc32.Arm64.ComputeCrc32C(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, uint value)
        {
            return ArmCrc32.ComputeCrc32C(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Update(uint crc, byte value)
        {
            return ArmCrc32.ComputeCrc32C(crc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint MultiplyAndReduce(uint crc, uint multiplier)
        {
            ulong product = ArmAes.PolynomialMultiplyWideningLower(
                Vector64.CreateScalar((ulong)crc),
                Vector64.CreateScalar((ulong)multiplier)).ToScalar();
            return ArmCrc32.Arm64.ComputeCrc32C(0u, product);
        }
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ComputeSoftware(ReadOnlySpan<byte> data)
    {
        return UpdateSoftware(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint UpdateSoftware(uint crc, ReadOnlySpan<byte> data)
    {
        int i = 0;

        while (i + 8 <= data.Length)
        {
            crc ^= BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));

            crc =
                s_table[(7 * TableSize) + (int)(crc & 0xFF)] ^
                s_table[(6 * TableSize) + (int)((crc >> 8) & 0xFF)] ^
                s_table[(5 * TableSize) + (int)((crc >> 16) & 0xFF)] ^
                s_table[(4 * TableSize) + (int)(crc >> 24)] ^
                s_table[(3 * TableSize) + (int)(next & 0xFF)] ^
                s_table[(2 * TableSize) + (int)((next >> 8) & 0xFF)] ^
                s_table[TableSize + (int)((next >> 16) & 0xFF)] ^
                s_table[(int)(next >> 24)];

            i += 8;
        }

        while (i < data.Length)
        {
            crc = s_table[(int)((crc ^ data[i]) & 0xFF)] ^ (crc >> 8);
            i++;
        }

        return crc;
    }

    private static uint ShiftCrc32C(uint crc, int byteCount)
    {
#if !NETSTANDARD2_0
        if (X86Crc.SupportsMultiply)
        {
            return ShiftByMultiplying<X86Crc>(crc, byteCount);
        }

        if (ArmCrc.SupportsMultiply)
        {
            return ShiftByMultiplying<ArmCrc>(crc, byteCount);
        }
#endif

        return ShiftCrc32CSoftware(crc, byteCount);
    }

    // Applies byteCount zero bytes without carry-less multiplication.
    internal static uint ShiftCrc32CSoftware(uint crc, int byteCount)
    {
        int bit = 0;
        while (byteCount > 0)
        {
            if ((byteCount & 1) != 0)
            {
                crc = ShiftWithOperator(crc, s_byteShiftPowerOperators[bit]);
            }

            byteCount >>= 1;
            bit++;
        }

        return crc;
    }

    private static uint[] CreateShiftOperator(int byteCount)
    {
        uint[] shift = new uint[32];

        for (int bit = 0; bit < 32; bit++)
        {
            shift[bit] = ShiftCrc32CSlow(1u << bit, byteCount);
        }

        return shift;
    }

    private static uint[][] CreateByteShiftPowerOperators()
    {
        uint[][] operators = new uint[PositiveIntBitCount][];
        operators[0] = CreateShiftOperator(1);
        for (int bit = 1; bit < operators.Length; bit++)
        {
            uint[] next = new uint[32];
            SquareMatrix(next, operators[bit - 1]);
            operators[bit] = next;
        }

        return operators;
    }

    // Branchless: a set CRC bit selects its operator row through an all-ones mask.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShiftWithOperator(uint crc, uint[] shiftOperator)
    {
        uint shifted = 0u;

        for (int bit = 0; bit < shiftOperator.Length; bit++)
        {
            shifted ^= shiftOperator[bit] & (0u - (crc & 1u));
            crc >>= 1;
        }

        return shifted;
    }

    private static uint ShiftCrc32CSlow(uint crc, int byteCount)
    {
        if (byteCount <= 0)
        {
            return crc;
        }

        Span<uint> odd = stackalloc uint[32];
        Span<uint> even = stackalloc uint[32];

        odd[0] = 0x82F63B78u;
        uint row = 1u;
        for (int i = 1; i < 32; i++)
        {
            odd[i] = row;
            row <<= 1;
        }

        SquareMatrix(even, odd);
        SquareMatrix(odd, even);

        int length = byteCount;
        do
        {
            SquareMatrix(even, odd);
            if ((length & 1) != 0)
            {
                crc = MatrixTimes(even, crc);
            }

            length >>= 1;
            if (length == 0)
            {
                break;
            }

            SquareMatrix(odd, even);
            if ((length & 1) != 0)
            {
                crc = MatrixTimes(odd, crc);
            }

            length >>= 1;
        }
        while (length != 0);

        return crc;
    }

    private static void SquareMatrix(Span<uint> square, ReadOnlySpan<uint> matrix)
    {
        for (int i = 0; i < 32; i++)
        {
            square[i] = MatrixTimes(matrix, matrix[i]);
        }
    }

    private static uint MatrixTimes(ReadOnlySpan<uint> matrix, uint vector)
    {
        uint sum = 0u;
        int index = 0;

        while (vector != 0)
        {
            if ((vector & 1) != 0)
            {
                sum ^= matrix[index];
            }

            vector >>= 1;
            index++;
        }

        return sum;
    }
}
