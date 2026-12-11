using System.Reflection;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Builds a batch of awaited records and completes it as a <c>BrokerSender</c> does for a successful
/// response, with and without the interceptor report. <see cref="RecordsPerTimestamp"/> adjacent
/// records share a millisecond timestamp: one for a slow producer, many for a busy one, whose records
/// complete with the same converted timestamp. <see cref="CoalesceBatches"/> adds ready batches to a
/// produce request as the send loop's coalescing step does, with delivery diagnostics off. The
/// private methods are bound once through reflection, so the fixture compiles against revisions that
/// do not expose them or that declare them static.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class ProducerAcknowledgementBenchmarks
{
    private const int RecordsPerBatch = 256;
    private const int CoalescedPerRequest = 16;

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
    private AddCoalescedBatchCall _addCoalescedBatch = null!;
    private readonly BrokerSender.BatchReference[] _coalesceInput = new BrokerSender.BatchReference[CoalescedPerRequest];
    private readonly ReadyBatch[] _coalescedBatches = new ReadyBatch[CoalescedPerRequest];
    private readonly int[] _coalescedGenerations = new int[CoalescedPerRequest];
    private long _acknowledged;

    [Params(false, true)]
    public bool Interceptors
    {
        get; set;
    }

    [Params(1, 16)]
    public int RecordsPerTimestamp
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
        MethodInfo addCoalescedBatch = typeof(BrokerSender)
            .GetMethod("AddCoalescedBatch", BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)!;
        _addCoalescedBatch = addCoalescedBatch.IsStatic
            ? addCoalescedBatch.CreateDelegate<AddCoalescedBatchCall>()
            : addCoalescedBatch.CreateDelegate<AddCoalescedBatchCall>(_sender);
        for (int i = 0; i < CoalescedPerRequest; i++)
        {
            ReadyBatch ready = _readyBatchPool.Rent();
            var recordBatch = RecordBatch.RentFromPool();
            recordBatch.Records = [];
            ready.Initialize(
                new TopicPartition("acknowledgement", i),
                recordBatch,
                completionSourcesArray: null,
                completionSourcesCount: 0,
                recordCount: 0,
                dataSize: 64);
            _coalesceInput[i] = new BrokerSender.BatchReference(ready, ready.Generation);
        }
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
                    timestamp: 1_000 + (i / RecordsPerTimestamp),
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

    [Benchmark(OperationsPerInvoke = CoalescedPerRequest)]
    public long CoalesceBatches()
    {
        int count = 0;
        long budgetUsed = 0;
        for (int i = 0; i < CoalescedPerRequest; i++)
        {
            // A batch is re-initialized before each send, which clears its lifecycle trace. Clear
            // it here too, so the trace counter cannot wrap however long the benchmark runs.
            DiagTraceLength(_coalesceInput[i].Batch) = 0;
            _addCoalescedBatch(_coalesceInput[i], _coalescedBatches, _coalescedGenerations, ref count, ref budgetUsed, 64);
        }

        return budgetUsed + count;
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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_diagTraceLen")]
    private static extern ref int DiagTraceLength(ReadyBatch batch);

    private delegate void AddCoalescedBatchCall(
        BrokerSender.BatchReference batchRef,
        ReadyBatch[] coalescedBatches,
        int[] coalescedGenerations,
        ref int coalescedCount,
        ref long coalescedRequestBudgetUsed,
        int batchRequestBodySize);
}
