using System.Diagnostics;
using System.Runtime.CompilerServices;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Consumer;

/// <summary>
/// Tracks aggregate Fetch response memory across queued and in-flight requests: raw responses, and
/// the decompressed batches parsed from them (<see cref="IDecompressedMemoryBudget"/>).
/// Memory is reserved, not preallocated.
/// </summary>
internal sealed class FetchBufferMemoryPool : IResponseMemoryPool, IDecompressedMemoryBudget, IDisposable
{
    private readonly long _limitBytes;
    private readonly long _createdTimestamp = Stopwatch.GetTimestamp();
    private readonly SemaphoreSlim _memoryAvailable = new(0, 1);
    private long _usedBytes;
    private long _depletedStartTimestamp;
    private long _depletedTimestampTicks;
    private int _waiterCount;
    private int _pendingWakeCount;
    private int _disposed;

    public FetchBufferMemoryPool(long limitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limitBytes, 1);
        _limitBytes = limitBytes;
    }

    public long LimitBytes => _limitBytes;
    public long UsedBytes => Interlocked.Read(ref _usedBytes);
    public long FreeBytes => Math.Max(0, _limitBytes - UsedBytes);
    internal int PendingWakeCount => Volatile.Read(ref _pendingWakeCount);

    public double DepletedPercent
    {
        get
        {
            long elapsed = Stopwatch.GetTimestamp() - _createdTimestamp;
            return elapsed <= 0
                ? 0
                : Math.Min(100, GetDepletedTimestampTicks() * 100d / elapsed);
        }
    }

    public double DepletedDurationSeconds =>
        GetDepletedTimestampTicks() / (double)Stopwatch.Frequency;

    public bool TryReserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        while (true)
        {
            long used = Interlocked.Read(ref _usedBytes);
            // One response larger than the configured pool may proceed only when it is
            // the sole reservation. Kafka permits the first record batch to cross fetch
            // limits so consumers can always make progress.
            if (used != 0 && bytes > _limitBytes - used)
            {
                return false;
            }

            long updated = used + bytes;
            if (updated < used)
            {
                throw new OverflowException("Fetch buffer memory reservation overflowed");
            }

            if (Interlocked.CompareExchange(ref _usedBytes, updated, used) == used)
            {
                return true;
            }
        }
    }

    public ValueTask<IResponseMemoryReservation> ReserveAsync(
        int bytes,
        CancellationToken cancellationToken)
    {
        if (TryReserve(bytes))
        {
            return new ValueTask<IResponseMemoryReservation>(
                FetchBufferMemoryReservation.Create(this, bytes));
        }

        return ReserveSlowAsync(bytes, cancellationToken);
    }

    internal async ValueTask<IResponseMemoryReservation> ReserveSlowAsync(
        int bytes,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiterCount);
        try
        {
            // Capacity may have been released after ReserveAsync's fast-path check but
            // before this waiter became visible to Release. Recheck before sleeping so
            // that release cannot be lost in that registration gap.
            if (TryReserve(bytes))
            {
                return FetchBufferMemoryReservation.Create(this, bytes);
            }

            BeginDepletion();
            while (true)
            {
                await _memoryAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);

                ConsumePendingWake();
                bool reserved = TryReserve(bytes);
                SignalNextWaiter(currentWaiterIncluded: true);

                if (reserved)
                {
                    return FetchBufferMemoryReservation.Create(this, bytes);
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _waiterCount) == 0)
            {
                EndDepletion();
                if (Volatile.Read(ref _waiterCount) > 0)
                {
                    BeginDepletion();
                }
            }
            else
            {
                SignalNextWaiter(currentWaiterIncluded: false);
            }
        }
    }

    /// <summary>
    /// Counts a decompressed batch parsed from an admitted response. It never waits: the response is
    /// already in memory, and one batch must always be kept so the consumer makes progress. A full
    /// budget makes the parser leave the response's remaining batches for a later fetch, and holds
    /// back the next responses until the application consumes. One atomic add per compressed batch.
    /// </summary>
    public bool Charge(long bytes, long allowance)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        // At the limit still fits, as in TryReserve.
        return Interlocked.Add(ref _usedBytes, bytes) - allowance <= _limitBytes;
    }

    void IDecompressedMemoryBudget.Release(long bytes)
    {
        Release(bytes);
    }

    internal void Release(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);

        long used = Interlocked.Add(ref _usedBytes, -bytes);
        if (used < 0)
        {
            Interlocked.Add(ref _usedBytes, bytes);
            throw new InvalidOperationException("Fetch buffer memory released more bytes than were reserved");
        }

        if (Volatile.Read(ref _waiterCount) > 0)
        {
            WakeWaitersAfterCapacityChanged();
        }
    }

    private void BeginDepletion()
    {
        if (Volatile.Read(ref _depletedStartTimestamp) != 0)
        {
            return;
        }

        _ = Interlocked.CompareExchange(
            ref _depletedStartTimestamp,
            Stopwatch.GetTimestamp(),
            0);
    }

    private void EndDepletion()
    {
        long started = Interlocked.Exchange(ref _depletedStartTimestamp, 0);
        if (started != 0)
        {
            Interlocked.Add(ref _depletedTimestampTicks, Stopwatch.GetTimestamp() - started);
        }
    }

    private long GetDepletedTimestampTicks()
    {
        long ticks = Interlocked.Read(ref _depletedTimestampTicks);
        long started = Volatile.Read(ref _depletedStartTimestamp);
        return started == 0 ? ticks : ticks + Stopwatch.GetTimestamp() - started;
    }

    private void SignalMemoryAvailable()
    {
        if (_memoryAvailable.CurrentCount != 0)
        {
            return;
        }

        try
        {
            _memoryAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
            // Another release won the edge-triggered signal race.
        }
    }

    private void EnsurePendingWakes(int waiterCount)
    {
        // A capacity change grants at most one attempt per waiter. The final waiter
        // consumes the budget without re-signaling, so insufficient capacity sleeps
        // until another Release instead of bouncing the semaphore indefinitely.
        int pending = Volatile.Read(ref _pendingWakeCount);
        while (pending < waiterCount)
        {
            int observed = Interlocked.CompareExchange(
                ref _pendingWakeCount,
                waiterCount,
                pending);
            if (observed == pending)
            {
                return;
            }

            pending = observed;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WakeWaitersAfterCapacityChanged()
    {
        int waiterCount = Volatile.Read(ref _waiterCount);
        if (waiterCount <= 0)
        {
            return;
        }

        EnsurePendingWakes(waiterCount);
        SignalMemoryAvailable();
    }

    private void ConsumePendingWake()
    {
        int pending = Volatile.Read(ref _pendingWakeCount);
        while (pending > 0)
        {
            int observed = Interlocked.CompareExchange(
                ref _pendingWakeCount,
                pending - 1,
                pending);
            if (observed == pending)
            {
                return;
            }

            pending = observed;
        }
    }

    private void SignalNextWaiter(bool currentWaiterIncluded)
    {
        int minimumWaiterCount = currentWaiterIncluded ? 1 : 0;
        if (Volatile.Read(ref _pendingWakeCount) > 0
            && Volatile.Read(ref _waiterCount) > minimumWaiterCount)
        {
            SignalMemoryAvailable();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        EndDepletion();
        int waiterCount = Volatile.Read(ref _waiterCount);
        if (waiterCount > 0)
        {
            EnsurePendingWakes(waiterCount);
        }

        SignalMemoryAvailable();
    }
}

/// <summary>
/// Releases a fetch-buffer reservation with its raw response storage.
/// </summary>
internal sealed class FetchBufferMemoryReservation : IResponseMemoryReservation
{
    private static readonly FetchBufferMemoryReservationPool s_pool = new();

    private FetchBufferMemoryPool? _pool;
    private long _reservedBytes;
    private int _disposed;

    private FetchBufferMemoryReservation()
    {
    }

    internal static FetchBufferMemoryReservation Create(
        FetchBufferMemoryPool pool,
        long reservedBytes)
    {
        FetchBufferMemoryReservation owner = s_pool.Rent();
        owner._pool = pool;
        owner._reservedBytes = reservedBytes;
        owner._disposed = 0;
        return owner;
    }

    /// <summary>The pool that the response's decompressed batches are counted against while parsed.</summary>
    internal IDecompressedMemoryBudget? DecompressedBudget => _pool;

    /// <summary>The bytes this reservation holds for the raw response.</summary>
    internal long ReservedBytes => _reservedBytes;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _pool?.Release(_reservedBytes);
        s_pool.Return(this);
    }

    private sealed class FetchBufferMemoryReservationPool()
        : ObjectPool<FetchBufferMemoryReservation>(maxPoolSize: 128)
    {
        protected override FetchBufferMemoryReservation Create()
        {
            return new();
        }

        protected override void Reset(FetchBufferMemoryReservation item)
        {
            item._pool = null;
            item._reservedBytes = 0;
            item._disposed = 1;
        }
    }
}
