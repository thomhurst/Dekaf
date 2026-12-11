using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Cached-connection acquisition from <see cref="ConnectionPool"/>: consumer fetches,
/// coordinator requests and share-consumer requests lease a connection this way once per
/// request. In steady state the connection is cached, connected and unthrottled, so each
/// acquisition must complete synchronously and allocate nothing.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class ConnectionPoolLeaseBenchmarks
{
    private ConnectionPool _pool = null!;

    [Params(1, 2)]
    public int ConnectionsPerBroker
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _pool = new ConnectionPool(
            clientId: "lease-benchmark",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: ConnectionsPerBroker,
            connectionFactory: static (brokerId, host, port, _, _) =>
                ValueTask.FromResult<IKafkaConnection>(new Connection(brokerId, host, port)));
        _pool.RegisterBroker(1, "localhost", 9092);

        // Create the cached connections once so every measured call takes the steady-state path.
        _ = await _pool.GetConnectionAsync(1);
        _ = await _pool.GetConnectionByIndexAsync(1, 0);
    }

    [Benchmark(Baseline = true)]
    public IKafkaConnection LeaseByIndex()
    {
        using KafkaConnectionLease lease = Complete(_pool.LeaseConnectionByIndexAsync(1, 0, CancellationToken.None));
        return lease.Connection;
    }

    [Benchmark]
    public IKafkaConnection LeaseByBroker()
    {
        using KafkaConnectionLease lease = Complete(_pool.LeaseConnectionAsync(1, CancellationToken.None));
        return lease.Connection;
    }

    [Benchmark]
    public IKafkaConnection GetByIndex()
    {
        ValueTask<IKafkaConnection> pending = _pool.GetConnectionByIndexAsync(1, 0);
        return pending.IsCompletedSuccessfully
            ? pending.Result
            : throw new InvalidOperationException("A cached connection must complete synchronously.");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _pool.DisposeAsync();
    }

    private static KafkaConnectionLease Complete(ValueTask<KafkaConnectionLease> pending)
    {
        return pending.IsCompletedSuccessfully
            ? pending.Result
            : throw new InvalidOperationException("A cached connection lease must complete synchronously.");
    }

    private sealed class Connection(int brokerId, string host, int port) : IKafkaConnection, IRetirableKafkaConnection
    {
        private int _leaseCount;

        public int BrokerId => brokerId;
        public string Host => host;
        public int Port => port;
        public bool IsConnected => true;
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        public int ActiveOperationCount => 0;

        public bool TryAcquireLease()
        {
            Interlocked.Increment(ref _leaseCount);
            return true;
        }

        public void ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }

        public void BeginRetirement()
        {
        }

        public void CompleteRetirement()
        {
        }

        public ValueTask ConnectAsync(CancellationToken token = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
    }
}
