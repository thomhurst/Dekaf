using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Networking;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Isolates pending-request tracking used by KafkaConnection for one request/response round trip.
/// <see cref="Connection_ReserveRegisterLookupRemove"/> drives the connection's own slot
/// reservation, correlation-ID allocation, registration, response lookup and removal, with
/// <see cref="InFlight"/> - 1 other requests outstanding.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class PendingRequestTableBenchmarks
{
    private const int Operations = 1_000;
    private const int ShardCount = 16;

    private ConcurrentDictionary<int, PendingEntry> _concurrentDictionary = null!;
    private PendingShard[] _stripedDictionary = null!;
    private PendingEntry[] _entries = null!;
    private KafkaConnection _connection = null!;
    private PooledPendingRequest _request = null!;
    private PooledPendingRequest[] _outstanding = null!;
    private int[] _outstandingIds = null!;
    private Func<CancellationToken, ValueTask> _reserve = null!;
    private Func<PooledPendingRequest, int> _register = null!;
    private Func<int, bool> _lookup = null!;
    private Func<PooledPendingRequest, int, bool> _remove = null!;

    [Params(5, 64)]
    public int InFlight
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _concurrentDictionary = new ConcurrentDictionary<int, PendingEntry>(concurrencyLevel: 1, capacity: InFlight * 4);
        _stripedDictionary = CreateShards(InFlight * 4);
        _entries = new PendingEntry[Operations];

        for (int i = 0; i < _entries.Length; i++)
        {
            _entries[i] = new PendingEntry(new object(), (short)i);
        }

        _connection = new KafkaConnection("localhost", 9092);
        BindConnectionTable();
        _request = CreateRequest();
        _outstanding = new PooledPendingRequest[InFlight - 1];
        _outstandingIds = new int[_outstanding.Length];
        for (int i = 0; i < _outstanding.Length; i++)
        {
            _outstanding[i] = CreateRequest();
            _reserve(CancellationToken.None).GetAwaiter().GetResult();
            _outstandingIds[i] = _register(_outstanding[i]);
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        for (int i = 0; i < _outstanding.Length; i++)
        {
            _remove(_outstanding[i], _outstandingIds[i]);
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Operations)]
    public void ConcurrentDictionary_AddGetRemove()
    {
        for (int i = 0; i < Operations; i++)
        {
            int correlationId = i + 1;
            _concurrentDictionary[correlationId] = _entries[i];
            _concurrentDictionary.TryGetValue(correlationId, out _);
            _concurrentDictionary.TryRemove(correlationId, out _);
        }
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void StripedDictionary_AddGetRemove()
    {
        for (int i = 0; i < Operations; i++)
        {
            int correlationId = i + 1;
            PendingShard shard = _stripedDictionary[(int)((uint)correlationId % (uint)_stripedDictionary.Length)];

            lock (shard.Gate)
            {
                shard.Requests.Add(correlationId, _entries[i]);
            }

            lock (shard.Gate)
            {
                shard.Requests.TryGetValue(correlationId, out _);
            }

            lock (shard.Gate)
            {
                shard.Requests.Remove(correlationId);
            }
        }
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Connection_ReserveRegisterLookupRemove()
    {
        for (int i = 0; i < Operations; i++)
        {
            _reserve(CancellationToken.None).GetAwaiter().GetResult();
            int correlationId = _register(_request);
            _lookup(correlationId);
            _remove(_request, correlationId);
        }
    }

    private static PooledPendingRequest CreateRequest()
    {
        var request = new PooledPendingRequest();
        request.Initialize(responseHeaderVersion: 0, CancellationToken.None, registerCancellation: false);
        return request;
    }

    /// <summary>
    /// Binds the connection's private table operations once, outside measurement, so the same
    /// fixture source builds against a baseline that allocates correlation IDs from a
    /// process-wide counter and registers them in lock-protected dictionary shards.
    /// </summary>
    private void BindConnectionTable()
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(KafkaConnection);
        _reserve = type.GetMethod("ReservePendingRequestSlotAsync", Instance)!
            .CreateDelegate<Func<CancellationToken, ValueTask>>(_connection);

        MethodInfo add = type.GetMethods(Instance).Single(static method => method.Name == "AddPendingRequest");
        if (add.ReturnType == typeof(int))
        {
            _register = add.CreateDelegate<Func<PooledPendingRequest, int>>(_connection);
        }
        else
        {
            // Baseline: SendAsync takes the ID from the process-wide counter, then registers it.
            FieldInfo counter = type.GetField("s_globalCorrelationId", BindingFlags.Static | BindingFlags.NonPublic)!;
            ParameterExpression request = Expression.Parameter(typeof(PooledPendingRequest));
            ParameterExpression correlationId = Expression.Variable(typeof(int));
            MethodInfo increment = typeof(Interlocked).GetMethod(nameof(Interlocked.Increment), [typeof(int).MakeByRefType()])!;
            _register = Expression.Lambda<Func<PooledPendingRequest, int>>(
                Expression.Block(
                    [correlationId],
                    Expression.Assign(correlationId, Expression.Call(increment, Expression.Field(null, counter))),
                    Expression.Call(Expression.Constant(_connection), add, correlationId, request),
                    correlationId),
                request).Compile();
        }

        _lookup = BindTryByCorrelationId(type.GetMethod("TryGetPendingRequest", Instance)!);

        // Production removes by request object where the revision can (pipelined completion,
        // send-failure cleanup); a baseline without that overload removes by correlation ID.
        MethodInfo? removeRequest = type.GetMethods(Instance).SingleOrDefault(static method =>
            method.Name == "TryRemovePendingRequest"
            && method.GetParameters()[0].ParameterType == typeof(PooledPendingRequest));
        if (removeRequest is not null)
        {
            _remove = removeRequest.CreateDelegate<Func<PooledPendingRequest, int, bool>>(_connection);
        }
        else
        {
            Func<int, bool> removeById = BindTryByCorrelationId(type.GetMethods(Instance).Single(static method =>
                method.Name == "TryRemovePendingRequest" && method.GetParameters()[0].ParameterType == typeof(int)));
            _remove = (_, correlationId) => removeById(correlationId);
        }
    }

    private Func<int, bool> BindTryByCorrelationId(MethodInfo method)
    {
        // (int correlationId, out PendingRequestEntry entry): the entry type is private.
        ParameterExpression correlationId = Expression.Parameter(typeof(int));
        ParameterExpression entry = Expression.Variable(method.GetParameters()[1].ParameterType.GetElementType()!);
        return Expression.Lambda<Func<int, bool>>(
            Expression.Block(
                [entry],
                Expression.Call(Expression.Constant(_connection), method, correlationId, entry)),
            correlationId).Compile();
    }

    private static PendingShard[] CreateShards(int capacity)
    {
        int shardCount = Math.Min(ShardCount, capacity);
        int capacityPerShard = Math.Max(1, (capacity + shardCount - 1) / shardCount);
        var shards = new PendingShard[shardCount];

        for (int i = 0; i < shards.Length; i++)
        {
            shards[i] = new PendingShard(capacityPerShard);
        }

        return shards;
    }

    private sealed class PendingShard
    {
        public PendingShard(int capacity)
        {
            Requests = new Dictionary<int, PendingEntry>(capacity);
        }

        public object Gate
        {
            get;
        } = new();
        public Dictionary<int, PendingEntry> Requests
        {
            get;
        }
    }

    private readonly record struct PendingEntry(object Request, short Version);
}
