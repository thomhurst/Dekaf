using System.Buffers;
using System.Runtime.CompilerServices;

namespace Dekaf.Networking;

/// <summary>
/// A lightweight <see cref="IBufferWriter{T}"/> backed by a rented <see cref="ArrayPool{T}"/> buffer.
/// Serialization writes directly into the rented array, avoiding an intermediate copy.
/// The caller detaches the underlying array via <see cref="DetachBuffer"/> and is responsible
/// for returning it to <see cref="DekafPools.SerializationBuffers"/>.
/// <para/>
/// <b>Why a dedicated pool?</b> Request serialization buffers are rented on BrokerSender
/// <c>LongRunning</c> threads but those threads hop to thread pool threads after each
/// <c>await FlushAsync</c>. Using <c>ArrayPool&lt;byte&gt;.Shared</c> would cause each
/// visited thread to accumulate arrays in its TLS cache (8 arrays per size bucket per thread).
/// With multiple brokers exercising many size classes through the growth pattern (4KB → 1MB),
/// the retained working set grows linearly with the number of unique threads visited —
/// proportional to broker count and test duration. A dedicated <c>ConfigurableArrayPool</c>
/// uses a single lock-based pool with bounded bucket depth, eliminating TLS accumulation.
/// The writer object is pooled separately so request serialization does not allocate a wrapper.
/// </summary>
internal sealed class RentedBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int MaxPoolSize = 256;
    private static readonly Reservoir.ObjectPool<RentedBufferWriter, PoolPolicy> s_pool = new(MaxPoolSize);

    private ArrayPool<byte> _arrayPool = null!;
    private byte[] _buffer = null!;
    private int _written;
    private bool _detached;
    private bool _active;
    private bool _clearOnRelease;

    private RentedBufferWriter()
    {
    }

    /// <param name="initialCapacity">Bytes to reserve after <paramref name="offset"/>.</param>
    /// <param name="offset">Bytes reserved at the start of the array (for example a size prefix).</param>
    /// <param name="clearOnRelease">
    /// Clear every array this writer returns to the pool, including arrays replaced while growing.
    /// Use it for requests that carry credentials. A detached array is the caller's to clear.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RentedBufferWriter Rent(int initialCapacity, int offset, bool clearOnRelease = false)
    {
        return Rent(initialCapacity, offset, clearOnRelease, DekafPools.SerializationBuffers);
    }

    /// <param name="arrayPool">
    /// The pool every array is rented from and returned to. Only tests pass a pool other than
    /// <see cref="DekafPools.SerializationBuffers"/>, so they can inspect returned arrays that no
    /// parallel test can rent again.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static RentedBufferWriter Rent(
        int initialCapacity,
        int offset,
        bool clearOnRelease,
        ArrayPool<byte> arrayPool)
    {
        RentedBufferWriter writer = s_pool.Rent();
        writer._arrayPool = arrayPool;
        writer._written = offset;
        writer._buffer = arrayPool.Rent(initialCapacity + offset);
        writer._detached = false;
        writer._active = true;
        writer._clearOnRelease = clearOnRelease;
        return writer;
    }

    internal int WrittenCount => _written;

    /// <summary>
    /// Detaches the underlying rented array. The caller owns the array and must return it
    /// to <see cref="DekafPools.SerializationBuffers"/>. After this call, the writer must not be used.
    /// </summary>
    public (byte[] Array, int Length) DetachBuffer()
    {
        _detached = true;
        return (_buffer, _written);
    }

    /// <summary>
    /// Returns the rented buffer to the pool if ownership was not transferred via <see cref="DetachBuffer"/>.
    /// </summary>
    public void Dispose()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        byte[] buffer = _buffer;
        _buffer = null!;
        if (!_detached)
        {
            _arrayPool.Return(buffer, clearArray: _clearOnRelease);
        }

        _arrayPool = null!;
        s_pool.Return(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        if ((uint)count > (uint)(_buffer.Length - _written))
        {
            throw new ArgumentOutOfRangeException(nameof(count));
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

        byte[] newBuffer = _arrayPool.Rent(newSize);
        _buffer.AsSpan(0, _written).CopyTo(newBuffer);
        _arrayPool.Return(_buffer, clearArray: _clearOnRelease);
        _buffer = newBuffer;
    }

    private readonly struct PoolPolicy
        : Reservoir.IPooledObjectPolicy<RentedBufferWriter>, Reservoir.INonThrowingResetPolicy
    {
        public RentedBufferWriter Create()
        {
            return new();
        }

        // Dispose releases or transfers the byte array before returning this wrapper.
        public void Destroy(RentedBufferWriter writer)
        {
        }

        public bool TryReset(RentedBufferWriter writer)
        {
            writer._written = 0;
            writer._detached = false;
            writer._clearOnRelease = false;
            return true;
        }
    }
}
