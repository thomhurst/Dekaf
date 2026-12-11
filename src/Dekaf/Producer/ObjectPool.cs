using System.Runtime.CompilerServices;
using Dekaf.Internal;

namespace Dekaf.Producer;

/// <summary>
/// Non-generic companion holding the diagnostics switch for <see cref="ObjectPool{T}"/>.
/// </summary>
internal static class ObjectPoolDiagnostics
{
    /// <summary>
    /// <see cref="AppContext"/> switch that enables <see cref="ObjectPool{T}.ApproximateCount"/>
    /// tracking; see that property for why it is off by default.
    /// </summary>
    internal const string TrackRetainedCountSwitchName = "Dekaf.Producer.ObjectPool.TrackRetainedCount";

    /// <summary>
    /// Read once at type initialization so the JIT folds the checks in
    /// <see cref="ObjectPool{T}.Rent"/> and <see cref="ObjectPool{T}.Return"/> away when tracking is off.
    /// </summary>
    internal static readonly bool TrackRetainedCount =
        AppContext.TryGetSwitch(TrackRetainedCountSwitchName, out bool enabled) && enabled;
}

/// <summary>
/// Thread-safe object pool backed by Reservoir.
/// Provides pre-warming, retained-count diagnostics, dynamic shared-capacity ratcheting,
/// and miss tracking for Dekaf's pooled producer and protocol objects.
/// </summary>
/// <remarks>
/// Subclasses implement <see cref="Create"/> to produce new items and <see cref="Reset"/>
/// to prepare returned items for reuse. Reservoir supplies fixed-capacity, zero-allocation
/// shared storage specialized for small and large pools.
/// </remarks>
/// <typeparam name="T">Pooled reference type.</typeparam>
internal abstract class ObjectPool<T> where T : class
{
    private Reservoir.ObjectPool<T, PoolPolicy> _pool;
    private PoolState _poolState;
    private PoolState? _retiredPool;
    private readonly Lock _resizeLock = new();
    private int _maxPoolSize;
    private int _retainedCount;
    private int _preWarmed;
    private long _misses;

    /// <summary>Maximum number of items retained by the shared tier.</summary>
    public int MaxPoolSize => Volatile.Read(ref _maxPoolSize);

    /// <summary>
    /// Best-effort retained count for diagnostics. Reservoir remains the sole authority for
    /// retention decisions.
    /// </summary>
    /// <remarks>
    /// Tracking is off by default and the property returns 0: Reservoir does not expose a
    /// retained count, and keeping one costs an interlocked operation on a shared field in every
    /// <see cref="Rent"/> and <see cref="Return"/>. Enable the
    /// <c>Dekaf.Producer.ObjectPool.TrackRetainedCount</c> <see cref="AppContext"/> switch before
    /// the first pool is created to maintain it. Concurrent rents, returns, and pool replacement
    /// can make the value transiently inaccurate, so never use it as a correctness gate.
    /// </remarks>
    public int ApproximateCount => Volatile.Read(ref _retainedCount);

    /// <summary>Number of empty-pool rents that created an item.</summary>
    public long Misses => Volatile.Read(ref _misses);

    protected ObjectPool(int maxPoolSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPoolSize);
        _maxPoolSize = maxPoolSize;
        _poolState = CreatePool(maxPoolSize);
        _pool = _poolState.Pool;
    }

    /// <summary>Creates a new instance when no retained item is available.</summary>
    protected abstract T Create();

    /// <summary>Resets an item before retention or discard.</summary>
    protected abstract void Reset(T item);

    /// <summary>Releases resources owned by an item discarded by Reservoir.</summary>
    protected virtual void Destroy(T item)
    {
    }

    /// <summary>Rents an item, creating one on a miss.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Rent()
    {
        return RentFrom(Volatile.Read(ref _pool));
    }

    /// <summary>Test seam: the pool generation that <see cref="Rent"/> would read now.</summary>
    internal object CurrentGeneration => Volatile.Read(ref _pool);

    /// <summary>
    /// Test seam: completes a <see cref="Rent"/> that read <paramref name="generation"/> earlier, so a
    /// test can replace the generation between the read and the rent deterministically.
    /// </summary>
    internal T RentFromGeneration(object generation)
    {
        return RentFrom((Reservoir.ObjectPool<T, PoolPolicy>)generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T RentFrom(Reservoir.ObjectPool<T, PoolPolicy> pool)
    {
        T item;
        try
        {
            item = pool.Rent();
        }
        catch (ObjectDisposedException) when (!ReferenceEquals(pool, Volatile.Read(ref _pool)))
        {
            // Two ratchets between reading the pool and renting disposed that generation
            // (RatchetMaxPoolSize keeps only one retired generation open for late returns).
            item = RentFromReplacedPool();
        }

        TrackRetained(-1);
        return item;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T RentFromReplacedPool()
    {
        while (true)
        {
            Reservoir.ObjectPool<T, PoolPolicy> pool = Volatile.Read(ref _pool);
            try
            {
                return pool.Rent();
            }
            catch (ObjectDisposedException) when (!ReferenceEquals(pool, Volatile.Read(ref _pool)))
            {
                // Replaced again while renting; retry on the newer generation.
            }
        }
    }

    /// <summary>Returns an item, discarding it when the pool is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(T item)
    {
        Reset(item);
        Volatile.Read(ref _pool).Return(item);
        // Destroy runs synchronously on rejection, so this balances both retained and discarded items.
        TrackRetained(1);
    }

    /// <summary>
    /// Diagnostics-only count maintenance. <see cref="ObjectPoolDiagnostics.TrackRetainedCount"/> is
    /// a static readonly the JIT folds, so with tracking off this inlines to nothing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TrackRetained(int delta)
    {
        if (ObjectPoolDiagnostics.TrackRetainedCount)
        {
            Interlocked.Add(ref _retainedCount, delta);
        }
    }

    /// <summary>Increases shared retained capacity.</summary>
    public void RatchetMaxPoolSize(int newSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newSize);
        InterlockedHelper.RatchetUp(ref _maxPoolSize, newSize);

        Reservoir.ObjectPool<T, PoolPolicy> currentPool = Volatile.Read(ref _pool);
        if (currentPool.MaximumRetained >= newSize)
        {
            return;
        }

        lock (_resizeLock)
        {
            currentPool = Volatile.Read(ref _pool);
            if (currentPool.MaximumRetained >= newSize)
            {
                return;
            }

            PoolState currentState = _poolState;
            PoolState replacementState = CreatePool(newSize);
            Volatile.Write(ref currentState.MigrationTarget, replacementState);
            _poolState = replacementState;
            Volatile.Write(ref _pool, replacementState.Pool);

            // Clear invokes the old policy's Destroy callback for every retained item. During
            // a ratchet that callback forwards the item to the replacement pool, preserving
            // warm objects without relying on an approximate count or a creating Rent call.
            if (_retiredPool is { } retiredPool)
            {
                retiredPool.Pool.Clear();
                retiredPool.Pool.Dispose();
            }

            currentPool.Clear();
            // A return may have captured the old pool before publication. Keep that one generation
            // reachable so the next ratchet can forward late returns before releasing its storage.
            _retiredPool = currentState;
        }
    }

    /// <summary>
    /// Creates and retains fresh items up to <paramref name="count"/> without applying the
    /// return-time reset intended for previously used objects.
    /// </summary>
    /// <remarks>
    /// Without retained-count tracking, the target is a high-water mark of items pre-warmed since
    /// the last <see cref="Clear"/>, not the number currently pooled: a later call creates nothing
    /// while earlier pre-warmed items are rented out. A call that stops early gives back the count
    /// it did not create, so a later call retries it.
    /// </remarks>
    public void PreWarm(int count)
    {
        int missing = TakePreWarmDeficit(count);
        int created = 0;
        try
        {
            for (; created < missing; created++)
            {
                Volatile.Read(ref _pool).Return(Create());
                TrackRetained(1);
            }
        }
        finally
        {
            ReturnPreWarmDeficit(missing - created);
        }
    }

    /// <summary>
    /// Returns how many fresh items a pre-warm to <paramref name="count"/> (capped at
    /// <see cref="MaxPoolSize"/>) should create. With retained-count tracking on, that is the gap to
    /// <see cref="ApproximateCount"/>. Otherwise it is the gap to the highest count already
    /// pre-warmed since the last <see cref="Clear"/>, which the call raises, so repeated or
    /// concurrent pre-warms never create more than <paramref name="count"/> items between them.
    /// </summary>
    internal int TakePreWarmDeficit(int count)
    {
        count = Math.Min(count, MaxPoolSize);
        if (ObjectPoolDiagnostics.TrackRetainedCount)
        {
            return Math.Max(0, count - ApproximateCount);
        }

        int preWarmed = Volatile.Read(ref _preWarmed);
        while (preWarmed < count)
        {
            int observed = Interlocked.CompareExchange(ref _preWarmed, count, preWarmed);
            if (observed == preWarmed)
            {
                return count - preWarmed;
            }

            preWarmed = observed;
        }

        return 0;
    }

    /// <summary>
    /// Gives back <paramref name="unused"/> items of a <see cref="TakePreWarmDeficit"/> result that a
    /// pre-warm did not create, so a later pre-warm creates them. Never lowers the mark below zero,
    /// which a concurrent <see cref="Clear"/> may already have reset.
    /// </summary>
    internal void ReturnPreWarmDeficit(int unused)
    {
        if (unused <= 0 || ObjectPoolDiagnostics.TrackRetainedCount)
        {
            return;
        }

        int preWarmed = Volatile.Read(ref _preWarmed);
        while (true)
        {
            int observed = Interlocked.CompareExchange(ref _preWarmed, Math.Max(0, preWarmed - unused), preWarmed);
            if (observed == preWarmed)
            {
                return;
            }

            preWarmed = observed;
        }
    }

    /// <summary>Clears retained items while leaving pool usable.</summary>
    public virtual void Clear()
    {
        lock (_resizeLock)
        {
            PoolState? retiredPool = _retiredPool;
            if (retiredPool is not null)
            {
                Volatile.Write(ref retiredPool.MigrationTarget, null);
            }

            Volatile.Read(ref _pool).Clear();
            Volatile.Write(ref _preWarmed, 0);

            if (retiredPool is null)
            {
                return;
            }

            retiredPool.Pool.Clear();
            retiredPool.Pool.Dispose();
            _retiredPool = null;
        }
    }

    private PoolState CreatePool(int capacity)
    {
        var state = new PoolState(this);
        state.Pool = new Reservoir.ObjectPool<T, PoolPolicy>(
            new PoolPolicy(state),
            capacity);
        return state;
    }

    private sealed class PoolState(ObjectPool<T> owner)
    {
        public readonly ObjectPool<T> Owner = owner;
        public Reservoir.ObjectPool<T, PoolPolicy> Pool = null!;
        public PoolState? MigrationTarget;
    }

    private readonly struct PoolPolicy(PoolState state)
        : Reservoir.IPooledObjectDestroyPolicy<T>, Reservoir.INonThrowingResetPolicy
    {
        public T Create()
        {
            ObjectPool<T> owner = state.Owner;
            Interlocked.Increment(ref owner._misses);
            T item = owner.Create();
            owner.TrackRetained(1);
            return item;
        }

        public bool TryReset(T item)
        {
            return true;
        }

        public void Destroy(T item)
        {
            ObjectPool<T> owner = state.Owner;
            owner.TrackRetained(-1);
            PoolState? target = Volatile.Read(ref state.MigrationTarget);
            if (target is null)
            {
                owner.Destroy(item);
                return;
            }

            while (Volatile.Read(ref target.MigrationTarget) is { } next)
            {
                target = next;
            }

            target.Pool.Return(item);
            owner.TrackRetained(1);
        }
    }
}
