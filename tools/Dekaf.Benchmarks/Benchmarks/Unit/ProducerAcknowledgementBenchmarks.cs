using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Builds a batch of awaited records and completes it as a <c>BrokerSender</c> does for a successful
/// response, with and without the interceptor report. The private method is bound once through
/// reflection, so the fixture compiles against revisions that do not expose it.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class ProducerAcknowledgementBenchmarks
{
    private const int RecordsPerBatch = 256;

    private readonly TopicPartition _topicPartition = new("acknowledgement", 0);
    private readonly ValueTaskSourcePool<RecordMetadata> _sourcePool = new();
    private readonly ValueTask<RecordMetadata>[] _tasks = new ValueTask<RecordMetadata>[RecordsPerBatch];
    private readonly ReadyBatchPool _readyBatchPool = new();
    private PartitionBatchPool _batchPool = null!;
    private ConnectionPool _connectionPool = null!;
    private MetadataManager _metadata = null!;
    private RecordAccumulator _accumulator = null!;
    private BrokerSender _sender = null!;
    private Action<ReadyBatch, long, DateTimeOffset?> _complete = null!;
    private long _acknowledged;

    [Params(false, true)]
    public bool Interceptors
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 65_536,
            EnableAdaptiveConnections = false,
            EnableIdempotence = false
        };
        _batchPool = new PartitionBatchPool(options);
        _batchPool.SetReadyBatchPool(_readyBatchPool);
        _connectionPool = new ConnectionPool();
        _metadata = new MetadataManager(_connectionPool, options.BootstrapServers);
        _accumulator = new RecordAccumulator(options);
        _sender = new BrokerSender(
            brokerId: 1,
            _connectionPool,
            _metadata,
            _accumulator,
            options,
            new CompressionCodecRegistry(),
            new PartitionInflightTracker(),
            getProduceApiVersion: static () => 9,
            setProduceApiVersion: static _ =>
            {
            },
            isTransactional: static () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: Interceptors ? (_, _, _, count, _) => _acknowledged += count : null,
            logger: null);
        _complete = typeof(BrokerSender)
            .GetMethod("CompleteSendAndAcknowledge", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ReadyBatch, long, DateTimeOffset?>>(_sender);
    }

    [Benchmark(OperationsPerInvoke = RecordsPerBatch)]
    public long AppendAndAcknowledge()
    {
        PartitionBatch batch = _batchPool.Rent(_topicPartition, partitionCount: 1);
        for (int i = 0; i < RecordsPerBatch; i++)
        {
            PooledValueTaskSource<RecordMetadata> source = _sourcePool.Rent();
            _tasks[i] = source.Task;
            if (!batch.TryAppendFromSpans(
                    timestamp: 1_000 + (i / 16),
                    keyData: default,
                    keyIsNull: true,
                    "benchmark-value"u8,
                    valueIsNull: false,
                    headers: null,
                    headerCount: 0,
                    source,
                    callback: null,
                    estimatedSize: 64).Success)
            {
                throw new InvalidOperationException("Benchmark record did not fit.");
            }
        }

        ReadyBatch ready = batch.Complete()!;
        _batchPool.Return(batch);
        _complete(ready, 0, null);
        long offsets = 0;
        for (int i = 0; i < RecordsPerBatch; i++)
        {
            offsets += _tasks[i].GetAwaiter().GetResult().Offset;
        }

        _readyBatchPool.Return(ready);
        return offsets + _acknowledged;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _sender.DisposeAsync();
        await _accumulator.DisposeAsync();
        await _metadata.DisposeAsync();
        await _connectionPool.DisposeAsync();
        await _sourcePool.DisposeAsync();
    }
}
