using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using Reservoir;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures warm Reservoir rent/return and Dekaf's diagnostic wrapper.
/// One operation is one rent/return pair. The cross-thread case rents on the benchmark thread
/// while a second thread returns each item as soon as it is published, the shape of the
/// producer and consumer pools, where any shared per-operation counter bounces between cores.
/// </summary>
[MemoryDiagnoser]
[OperationsPerSecond]
public class ObjectPoolMigrationBenchmarks
{
    private const int ItemsPerInvoke = 1024;

    private readonly PooledItem[] _ring = new PooledItem[ItemsPerInvoke];
    private ConcurrentStackPool _concurrentStack = null!;
    private ObjectPool<PooledItem, PooledItemPolicy> _reservoir = null!;
    private TrackedPool _tracked = null!;
    private Thread? _returner;
    private long _published;
    private long _consumed;
    private volatile bool _stop;

    [Params(32, 128, 256)]
    public int Capacity
    {
        get; set;
    }

    [GlobalSetup(Targets = [nameof(ConcurrentStack), nameof(Reservoir), nameof(DekafTrackedPool)])]
    public void Setup()
    {
        _concurrentStack = new ConcurrentStackPool(Capacity);
        _reservoir = new ObjectPool<PooledItem, PooledItemPolicy>(Capacity);
        _tracked = new TrackedPool(Capacity);

        PooledItem concurrentStackItem = _concurrentStack.Rent();
        _concurrentStack.Return(concurrentStackItem);
        PooledItem item = _reservoir.Rent();
        _reservoir.Return(item);
        _tracked.PreWarm(1);
    }

    [GlobalSetup(Target = nameof(DekafPoolCrossThread))]
    public void SetupCrossThread()
    {
        Setup();
        // BenchmarkDotNet can rerun cleanup and setup on the same instance (--memoryRandomization),
        // so start each returner from fresh state.
        _stop = false;
        _published = 0;
        _consumed = 0;
        _returner = new Thread(ReturnLoop) { IsBackground = true, Name = "object-pool-returner" };
        _returner.Start();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _returner?.Join();
    }

    [Benchmark(Baseline = true)]
    public PooledItem ConcurrentStack()
    {
        PooledItem item = _concurrentStack.Rent();
        _concurrentStack.Return(item);
        return item;
    }

    [Benchmark]
    public PooledItem Reservoir()
    {
        PooledItem item = _reservoir.Rent();
        _reservoir.Return(item);
        return item;
    }

    [Benchmark]
    public PooledItem DekafTrackedPool()
    {
        PooledItem item = _tracked.Rent();
        _tracked.Return(item);
        return item;
    }

    /// <summary>
    /// Rent on the benchmark thread while the returner thread returns each item as it is
    /// published: the production shape of the producer and consumer object pools.
    /// </summary>
    [Benchmark(OperationsPerInvoke = ItemsPerInvoke)]
    public void DekafPoolCrossThread()
    {
        long published = _published;
        int capacity = Capacity;
        var spinner = new SpinWait();
        for (int i = 0; i < ItemsPerInvoke; i++)
        {
            // Keep at most Capacity items outstanding so a warm pool never misses and the case
            // measures rent/return, not creation of replacement items.
            while (published - Volatile.Read(ref _consumed) >= capacity)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            _ring[i] = _tracked.Rent();
            Volatile.Write(ref _published, ++published);
        }

        spinner.Reset();
        while (Volatile.Read(ref _consumed) != published)
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    private void ReturnLoop()
    {
        var spinner = new SpinWait();
        long consumed = 0L;
        while (!_stop)
        {
            if (consumed == Volatile.Read(ref _published))
            {
                spinner.SpinOnce(sleep1Threshold: -1);
                continue;
            }

            spinner.Reset();
            _tracked.Return(_ring[consumed % ItemsPerInvoke]);
            Volatile.Write(ref _consumed, ++consumed);
        }
    }

    public sealed class PooledItem;

    private sealed class ConcurrentStackPool(int capacity)
    {
        private readonly ConcurrentStack<PooledItem> _items = new();
        private int _count;

        public PooledItem Rent()
        {
            if (!_items.TryPop(out PooledItem? item))
            {
                return new PooledItem();
            }

            Interlocked.Decrement(ref _count);
            return item;
        }

        public void Return(PooledItem item)
        {
            if (Interlocked.Increment(ref _count) <= capacity)
            {
                _items.Push(item);
                return;
            }

            Interlocked.Decrement(ref _count);
        }
    }

    private sealed class TrackedPool(int capacity)
        : Dekaf.Producer.ObjectPool<PooledItem>(capacity)
    {
        protected override PooledItem Create()
        {
            return new();
        }

        protected override void Reset(PooledItem item)
        {
        }
    }

    private readonly struct PooledItemPolicy : IPooledObjectPolicy<PooledItem>
    {
        public PooledItem Create()
        {
            return new();
        }

        public bool TryReset(PooledItem obj)
        {
            return true;
        }
    }
}

/// <summary>
/// Measures warm rent/return paths for pools changed by the Reservoir migration.
/// </summary>
[MemoryDiagnoser]
[OperationsPerSecond]
public class PoolHotPathBenchmarks
{
    private const int ArenaCapacity = 1024 * 1024;
    private static readonly IReadOnlyList<RecordBatch> s_emptyBatches = Array.Empty<RecordBatch>();
    private static readonly byte[] s_responseFrame = [0, 0, 0, 1, 10];
    private ValueTaskSourcePool<int> _valueTaskSources = null!;
    private PendingRequestPool _pendingRequests = null!;
    private CancellationTokenSource _requestTimeout = null!;
    private PipeMemoryPool _pipeMemory = null!;

    [GlobalSetup]
    public void Setup()
    {
        _valueTaskSources = new ValueTaskSourcePool<int>(4096);
        _pendingRequests = new PendingRequestPool();
        _requestTimeout = new CancellationTokenSource();
        _pipeMemory = new PipeMemoryPool();

        PooledValueTaskSource<int> source = _valueTaskSources.Rent();
        source.SetResult(0);
        _ = source.Task.GetAwaiter().GetResult();

        PooledPendingRequest pendingRequest = _pendingRequests.Rent();
        _pendingRequests.Return(pendingRequest);

        _pipeMemory.Rent(4096).Dispose();

        var arena = BatchArena.RentOrCreate(ArenaCapacity);
        BatchArena.ReturnToPool(arena);

        PendingFetchData.Create("benchmark", 0, s_emptyBatches).Dispose();
    }

    [Benchmark]
    public int ValueTaskSourceRentCompleteReturn()
    {
        PooledValueTaskSource<int> source = _valueTaskSources.Rent();
        source.SetResult(42);
        return source.Task.GetAwaiter().GetResult();
    }

    [Benchmark]
    public int PendingFetchDataRentReturn()
    {
        var data = PendingFetchData.Create("benchmark", 0, s_emptyBatches);
        int partitionIndex = data.PartitionIndex;
        data.Dispose();
        return partitionIndex;
    }

    [Benchmark]
    public int BatchArenaRentReturn()
    {
        var arena = BatchArena.RentOrCreate(ArenaCapacity);
        int capacity = arena.Capacity;
        BatchArena.ReturnToPool(arena);
        return capacity;
    }

    [Benchmark]
    public int PendingRequestRentReturn()
    {
        PooledPendingRequest request = _pendingRequests.Rent();
        _pendingRequests.Return(request);
        return _pendingRequests.ApproximateCount;
    }

    /// <summary>
    /// Per-request pending lifecycle with a connection-owned timeout registration, as on
    /// every send that does not own its timeout (issue #3816 added admission-wait state).
    /// </summary>
    [Benchmark]
    public int PendingRequestTimeoutLifecycle()
    {
        PooledPendingRequest request = _pendingRequests.Rent();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        request.RegisterCancellation(_requestTimeout.Token);
        request.TryComplete(new PooledResponseBuffer(s_responseFrame, s_responseFrame.Length, isPooled: false));
        int length = request.AsValueTask().GetAwaiter().GetResult().Length;
        request.DisposeRegistration();
        _pendingRequests.Return(request);
        return length;
    }

    [Benchmark]
    public int PipeMemoryOwnerRentReturn()
    {
        System.Buffers.IMemoryOwner<byte> owner = _pipeMemory.Rent(4096);
        int length = owner.Memory.Length;
        owner.Dispose();
        return length;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _requestTimeout.Dispose();
        _pipeMemory.Dispose();
    }
}
