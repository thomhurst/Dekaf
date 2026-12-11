using System.Reflection;
using System.Runtime.Loader;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for <see cref="ObjectPool{T}"/> base class verifying rent/return, overflow,
/// pre-warming, and miss tracking behavior.
/// </summary>
public class ObjectPoolTests
{
    private sealed class TestItem
    {
        public int Id
        {
            get; set;
        }
        public bool WasReset
        {
            get; set;
        }
        public bool WasDestroyed
        {
            get; set;
        }
    }

    private sealed class TestPool(int maxPoolSize) : ObjectPool<TestItem>(maxPoolSize)
    {
        private int _nextId;

        public int CreatedCount => Volatile.Read(ref _nextId);

        protected override TestItem Create()
        {
            return new()
            {
                Id = Interlocked.Increment(ref _nextId)
            };
        }
        protected override void Reset(TestItem item)
        {
            item.WasReset = true;
            item.WasDestroyed = false;
        }

        protected override void Destroy(TestItem item)
        {
            item.WasDestroyed = true;
        }
    }

    [Test]
    public async Task Rent_WhenPoolEmpty_CreatesNewItem()
    {
        var pool = new TestPool(10);

        TestItem item = pool.Rent();

        await Assert.That(item).IsNotNull();
        await Assert.That(item.Id).IsEqualTo(1);
    }

    [Test]
    public async Task Rent_WhenPoolEmpty_IncrementsMissCounter()
    {
        var pool = new TestPool(10);

        _ = pool.Rent();
        _ = pool.Rent();

        await Assert.That(pool.Misses).IsEqualTo(2);
    }

    [Test]
    public async Task Rent_AfterReturn_ReusesItem()
    {
        var pool = new TestPool(10);
        TestItem item = pool.Rent();
        pool.Return(item);

        TestItem reused = pool.Rent();

        await Assert.That(reused).IsSameReferenceAs(item);
    }

    [Test]
    public async Task Rent_AfterReturn_DoesNotIncrementMissCounter()
    {
        var pool = new TestPool(10);
        TestItem item = pool.Rent();
        long missesBeforeReturn = pool.Misses;
        pool.Return(item);

        _ = pool.Rent(); // Should hit pool, not miss

        await Assert.That(pool.Misses).IsEqualTo(missesBeforeReturn);
    }

    [Test]
    public async Task Return_CallsReset()
    {
        var pool = new TestPool(10);
        TestItem item = pool.Rent();

        await Assert.That(item.WasReset).IsFalse();

        pool.Return(item);

        await Assert.That(item.WasReset).IsTrue();
    }

    [Test]
    public async Task Return_WhenPoolFull_DiscardsResetItem()
    {
        var pool = new TestPool(2);
        TestItem item1 = pool.Rent();
        TestItem item2 = pool.Rent();
        TestItem item3 = pool.Rent();
        pool.Return(item1);
        pool.Return(item2);
        pool.Return(item3);

        await Assert.That(item3.WasReset).IsTrue();
        await Assert.That(item3.WasDestroyed).IsTrue();
        long missesBeforeRent = pool.Misses;
        TestItem rented1 = pool.Rent();
        TestItem rented2 = pool.Rent();
        await Assert.That(pool.Misses).IsEqualTo(missesBeforeRent);
        await Assert.That(rented1).IsNotSameReferenceAs(item3);
        await Assert.That(rented2).IsNotSameReferenceAs(item3);
        await Assert.That(CountRetained(pool)).IsEqualTo(0);
    }

    [Test]
    public async Task PreWarm_FillsPoolWithItems()
    {
        var pool = new TestPool(10);

        pool.PreWarm(5);

        await Assert.That(pool.CreatedCount).IsEqualTo(5);
        await Assert.That(CountRetained(pool)).IsEqualTo(5);
    }

    [Test]
    public async Task PreWarm_Repeated_DoesNotCreateMoreItems()
    {
        var pool = new TestPool(10);

        pool.PreWarm(3);
        pool.PreWarm(3);
        pool.PreWarm(2);

        await Assert.That(pool.CreatedCount).IsEqualTo(3);
        await Assert.That(CountRetained(pool)).IsEqualTo(3);
    }

    [Test]
    public async Task PreWarm_LargerCount_TopsUpToTheNewCount()
    {
        var pool = new TestPool(10);

        pool.PreWarm(2);
        pool.PreWarm(5);

        await Assert.That(pool.CreatedCount).IsEqualTo(5);
        await Assert.That(CountRetained(pool)).IsEqualTo(5);
    }

    [Test]
    public async Task PreWarm_AfterClear_RefillsPool()
    {
        var pool = new TestPool(10);
        pool.PreWarm(3);
        pool.Clear();

        pool.PreWarm(3);

        await Assert.That(CountRetained(pool)).IsEqualTo(3);
    }

    [Test]
    public async Task PreWarm_ConcurrentCalls_CreateCountItemsInTotal()
    {
        const int Callers = 8;
        var pool = new TestPool(64);
        using var barrier = new Barrier(Callers);

        await Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => Task.Factory.StartNew(
            () =>
            {
                barrier.SignalAndWait();
                pool.PreWarm(16);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        await Assert.That(pool.CreatedCount).IsEqualTo(16);
        await Assert.That(CountRetained(pool)).IsEqualTo(16);
    }

    [Test]
    public async Task PreWarm_DoesNotResetFreshItems()
    {
        var pool = new TestPool(2);

        pool.PreWarm(1);
        TestItem item = pool.Rent();

        await Assert.That(item.WasReset).IsFalse();
    }

    [Test]
    public async Task PreWarm_RentDoesNotIncrementMissCounter()
    {
        var pool = new TestPool(10);
        pool.PreWarm(5);

        _ = pool.Rent();
        _ = pool.Rent();

        await Assert.That(pool.Misses).IsEqualTo(0);
    }

    [Test]
    public async Task PreWarm_CapsAtMaxPoolSize()
    {
        var pool = new TestPool(3);

        pool.PreWarm(100);

        await Assert.That(pool.CreatedCount).IsEqualTo(3);
        await Assert.That(CountRetained(pool)).IsEqualTo(3);
    }

    [Test]
    public async Task Clear_EmptiesPool()
    {
        var pool = new TestPool(10);
        pool.PreWarm(5);

        pool.Clear();

        await Assert.That(CountRetained(pool)).IsEqualTo(0);
    }

    [Test]
    public async Task MaxPoolSize_ReturnsConfiguredValue()
    {
        var pool = new TestPool(42);

        await Assert.That(pool.MaxPoolSize).IsEqualTo(42);
    }

    [Test]
    public async Task RatchetMaxPoolSize_GrowsAndPreservesRetainedItems()
    {
        var pool = new TestPool(1);
        TestItem item = pool.Rent();
        pool.Return(item);
        long missesBeforeRatchet = pool.Misses;

        pool.RatchetMaxPoolSize(4);
        TestItem retained = pool.Rent();

        await Assert.That(pool.MaxPoolSize).IsEqualTo(4);
        await Assert.That(item.WasDestroyed).IsFalse();
        await Assert.That(retained).IsSameReferenceAs(item);
        await Assert.That(pool.Misses).IsEqualTo(missesBeforeRatchet);
    }

    [Test]
    public async Task RatchetMaxPoolSize_DoesNotShrink()
    {
        var pool = new TestPool(4);

        pool.RatchetMaxPoolSize(2);

        await Assert.That(pool.MaxPoolSize).IsEqualTo(4);
    }

    [Test]
    public async Task Clear_AfterRatchet_DestroysMigratedItems()
    {
        var pool = new TestPool(1);
        TestItem item = pool.Rent();
        pool.Return(item);
        pool.RatchetMaxPoolSize(2);

        pool.Clear();

        await Assert.That(item.WasDestroyed).IsTrue();
        await Assert.That(pool.Rent()).IsNotSameReferenceAs(item);
    }

    [Test]
    [Repeat(10)]
    public async Task ConcurrentRentReturn_MaintainsBounds()
    {
        const int MaxPool = 32;
        const int ThreadCount = 8;
        const int OpsPerThread = 500;
        var pool = new TestPool(MaxPool);
        pool.PreWarm(MaxPool);

        IEnumerable<Task> tasks = Enumerable.Range(0, ThreadCount).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < OpsPerThread; i++)
            {
                TestItem item = pool.Rent();
                pool.Return(item);
            }
        }));

        await Task.WhenAll(tasks);

        await Assert.That(CountRetained(pool)).IsLessThanOrEqualTo(MaxPool);
    }

    [Test]
    [Repeat(10)]
    public async Task ConcurrentOverflow_NeverRentsDestroyedItem()
    {
        const int ThreadCount = 8;
        const int OpsPerThread = 1_000;
        var pool = new TestPool(1);
        pool.PreWarm(1);
        int corruptedRents = 0;

        IEnumerable<Task> tasks = Enumerable.Range(0, ThreadCount).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < OpsPerThread; i++)
            {
                TestItem item = pool.Rent();
                if (item.WasDestroyed)
                {
                    Interlocked.Increment(ref corruptedRents);
                }

                pool.Return(item);
            }
        }));

        await Task.WhenAll(tasks);

        await Assert.That(corruptedRents).IsEqualTo(0);
        await Assert.That(CountRetained(pool)).IsLessThanOrEqualTo(1);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Rent_RacingRepeatedRatchets_NeverRentsFromADisposedGeneration(CancellationToken cancellationToken)
    {
        // Each ratchet disposes the generation before the retired one. A rent that read the pool
        // before two ratchets must still get an item instead of ObjectDisposedException.
        const int Renters = 4;
        const int FinalSize = 4_000;
        var pool = new TestPool(1);
        int stop = 0;
        int failures = 0;
        Exception? firstFailure = null;

        Task[] renters = Enumerable.Range(0, Renters).Select(_ => Task.Factory.StartNew(
            () =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    try
                    {
                        TestItem item = pool.Rent();
                        pool.Return(item);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstFailure, ex, null);
                        Interlocked.Increment(ref failures);
                        return;
                    }
                }
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        try
        {
            for (int size = 2; size <= FinalSize && Volatile.Read(ref failures) == 0; size++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pool.RatchetMaxPoolSize(size);
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await Task.WhenAll(renters);
        }

        await Assert.That(firstFailure).IsNull();
        await Assert.That(pool.MaxPoolSize).IsEqualTo(FinalSize);
    }

    [Test]
    public async Task ApproximateCount_ReturnsZero_WhenTrackingIsNotEnabled()
    {
        await Assert.That(ObjectPoolDiagnostics.TrackRetainedCount).IsFalse();
        var pool = new TestPool(10);
        pool.PreWarm(2);
        TestItem item = pool.Rent();
        TestItem created = pool.Rent();
        TestItem extra = pool.Rent();
        pool.Return(item);
        pool.Return(created);
        pool.Return(extra);

        await Assert.That(pool.ApproximateCount).IsEqualTo(0);
        await Assert.That(CountRetained(pool)).IsEqualTo(3);
    }

    [Test]
    public async Task ApproximateCount_TracksRetainedItems_WhenTrackingIsEnabledBeforeLoad()
    {
        // Lock the normal test assembly into the default-off mode before changing the process-wide
        // switch. A separately loaded Dekaf assembly then models an application opting in before
        // its first pool use.
        await Assert.That(ObjectPoolDiagnostics.TrackRetainedCount).IsFalse();

        AppContext.SetSwitch(ObjectPoolDiagnostics.TrackRetainedCountSwitchName, true);
        try
        {
            (int afterPreWarm, int afterRent, int afterReturn, int afterRepeatPreWarm) = RunTrackingScenarioInIsolatedContext();

            await Assert.That(afterPreWarm).IsEqualTo(3);
            await Assert.That(afterRent).IsEqualTo(1);
            await Assert.That(afterReturn).IsEqualTo(3);
            await Assert.That(afterRepeatPreWarm).IsEqualTo(4);
        }
        finally
        {
            AppContext.SetSwitch(ObjectPoolDiagnostics.TrackRetainedCountSwitchName, false);
        }
    }

    /// <summary>
    /// Counts the items the pool holds by renting until one is created, then returns them.
    /// Reservoir does not expose a count, and <see cref="ObjectPool{T}.ApproximateCount"/> is off by default.
    /// </summary>
    private static int CountRetained(TestPool pool)
    {
        var rented = new List<TestItem>();
        long misses = pool.Misses;
        while (true)
        {
            TestItem item = pool.Rent();
            if (pool.Misses != misses)
            {
                break;
            }

            rented.Add(item);
        }

        foreach (TestItem item in rented)
        {
            pool.Return(item);
        }

        return rented.Count;
    }

    private static (int AfterPreWarm, int AfterRent, int AfterReturn, int AfterRepeatPreWarm) RunTrackingScenarioInIsolatedContext()
    {
        string assemblyPath = typeof(ObjectPoolDiagnostics).Assembly.Location;
        var loadContext = new IsolatedLoadContext(assemblyPath);
        try
        {
            Assembly assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            Type poolType = assembly.GetType("Dekaf.Producer.PendingAppendPool", throwOnError: true)!;
            object pool = Activator.CreateInstance(
                poolType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [10],
                culture: null)!;
            MethodInfo preWarm = poolType.GetMethod(nameof(TestPool.PreWarm))!;
            MethodInfo rent = poolType.GetMethod(nameof(TestPool.Rent))!;
            MethodInfo @return = poolType.GetMethod(nameof(TestPool.Return))!;
            PropertyInfo count = poolType.GetProperty(nameof(TestPool.ApproximateCount))!;

            preWarm.Invoke(pool, [3]);
            int afterPreWarm = (int)count.GetValue(pool)!;
            object first = rent.Invoke(pool, null)!;
            object second = rent.Invoke(pool, null)!;
            int afterRent = (int)count.GetValue(pool)!;
            @return.Invoke(pool, [first]);
            @return.Invoke(pool, [second]);
            int afterReturn = (int)count.GetValue(pool)!;
            preWarm.Invoke(pool, [4]);
            int afterRepeatPreWarm = (int)count.GetValue(pool)!;
            return (afterPreWarm, afterRent, afterReturn, afterRepeatPreWarm);
        }
        finally
        {
            loadContext.Unload();
        }
    }

    private sealed class IsolatedLoadContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }
}
