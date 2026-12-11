using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Compression;
using Dekaf.Compression.Lz4;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures per-message allocation in the RecordAccumulator's hot path (AppendFromSpansAsync).
/// No Kafka broker needed — this isolates the accumulator's append + seal logic.
///
/// A background drainer prevents buffer memory from filling, keeping messages on the hot path
/// (TryReserveMemory succeeds → synchronous append → zero async state machine).
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class AccumulatorAppendBenchmarks
{
    private RecordAccumulator _accumulator = null!;
    private RecordAccumulator _secondAccumulator = null!;
    private RecordAccumulator _rotationAccumulator = null!;
    private RecordAccumulator _recordLimitRotationAccumulator = null!;
    private RecordAccumulator _compressedRotationAccumulator = null!;
    private byte[] _keyBytes = null!;
    private byte[] _valueBytes = null!;
    private CancellationTokenSource _drainerCts = null!;
    private Task _drainerTask = null!;

    [Params(100, 1000)]
    public int MessageSize
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1_048_576, // 1 MB
            BufferMemory = 256L * 1024 * 1024,
            LingerMs = 0,
        };

        _accumulator = new RecordAccumulator(options);
        _secondAccumulator = new RecordAccumulator(options);
        _keyBytes = Encoding.UTF8.GetBytes("benchmark-key-0");
        _valueBytes = new byte[MessageSize];

        // Warmup: fill and drain multiple complete batches to warm all pools:
        // BatchArena static pool, PartitionBatchPool, ReadyBatchPool, and BatchArrayReuseQueue.
        // Each batch holds ~BatchSize/EstimatedRecordSize messages. We need to seal batches
        // (not just append) for arenas and arrays to cycle through the pool pipeline.
        int msgsPerBatch = options.BatchSize / (MessageSize + 20); // +20 for record overhead
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Warm single-partition pools by filling and draining 4 complete batches
        FillAndDrain(_accumulator, partition: 0, batchCount: 4, msgsPerBatch, ts);
        FillAndDrain(_secondAccumulator, partition: 0, batchCount: 4, msgsPerBatch, ts);

        // Warm multi-partition deques used by AppendMultiPartition
        for (int p = 0; p < 10; p++)
        {
            FillAndDrain(_accumulator, partition: p, batchCount: 1, msgsPerBatch, ts);
            FillAndDrain(_secondAccumulator, partition: p, batchCount: 1, msgsPerBatch, ts);
        }

        // Batches hold exactly one record, so every append rotates: it seals the previous batch
        // and rents a new one (arena included), and the inline drain recycles the sealed batch.
        _rotationAccumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = MessageSize + 128,
            BufferMemory = 256L * 1024 * 1024,
            LingerMs = 0,
        });
        // The same rotation with ProducerOptions.MaxBufferedRecords enabled: each append also
        // reserves a record slot and each recycled batch releases it. The limit is set by name so
        // the fixture compiles against revisions without the option; there it is a second
        // unlimited control.
        var recordLimitOptions = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = MessageSize + 128,
            BufferMemory = 256L * 1024 * 1024,
            LingerMs = 0,
        };
        typeof(ProducerOptions).GetProperty("MaxBufferedRecords")?.SetValue(recordLimitOptions, 1_000);
        _recordLimitRotationAccumulator = new RecordAccumulator(recordLimitOptions);
        // The same rotation with LZ4: every sealed batch is compressed on the thread pool before
        // it is published.
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.AddLz4();
        _compressedRotationAccumulator = new RecordAccumulator(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                BatchSize = MessageSize + 128,
                BufferMemory = 256L * 1024 * 1024,
                LingerMs = 0,
                CompressionType = CompressionType.Lz4,
            },
            compressionCodecs);
        for (int i = 0; i < 10_000; i++)
        {
            AppendAndRecycleOneBatch(_rotationAccumulator, ts);
            AppendAndRecycleOneBatch(_recordLimitRotationAccumulator, ts);
            AppendAndRecycleOneCompressedBatch(ts);
        }

        // Start background drainer to prevent buffer from filling
        _drainerCts = new CancellationTokenSource();
        _drainerTask = Task.Run(() => DrainLoop(_drainerCts.Token));
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _drainerCts.Cancel();
        try
        {
            await _drainerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        await _accumulator.DisposeAsync().ConfigureAwait(false);
        await _secondAccumulator.DisposeAsync().ConfigureAwait(false);
        await _rotationAccumulator.DisposeAsync().ConfigureAwait(false);
        await _recordLimitRotationAccumulator.DisposeAsync().ConfigureAwait(false);
        await _compressedRotationAccumulator.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Hot path: TryReserveMemory succeeds → synchronous append, no async state machine.
    /// Expected: zero allocation per call after warmup.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendHotPath()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            AwaitSync(_accumulator.AppendFromSpansAsync(
                "bench-topic", 0, ts,
                _keyBytes, false, _valueBytes, false,
                null, 0, null, CancellationToken.None));
        }
    }

    /// <summary>
    /// Same as AppendHotPath but spreads across multiple partitions.
    /// Tests whether partition-switching adds allocation (cache misses, new deques).
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendMultiPartition()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            AwaitSync(_accumulator.AppendFromSpansAsync(
                "bench-topic", i % 10, ts,
                _keyBytes, false, _valueBytes, false,
                null, 0, null, CancellationToken.None));
        }
    }

    /// <summary>
    /// Alternates between producer accumulators on one thread. Guards against cache
    /// invalidation work becoming an O(cache-size) per-message operation.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendAlternatingAccumulators()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            RecordAccumulator accumulator = (i & 1) == 0 ? _accumulator : _secondAccumulator;
            AwaitSync(accumulator.AppendFromSpansAsync(
                "bench-topic", i % 10, ts,
                _keyBytes, false, _valueBytes, false,
                null, 0, null, CancellationToken.None));
        }
    }

    /// <summary>
    /// One batch lifecycle per operation through the accumulator: the append seals the previous
    /// single-record batch and rents a new batch and arena (RentBatch), and the inline drain
    /// completes and recycles the sealed batch the way the sender does (memory release, ack,
    /// pipeline exit, pool return). Per-batch costs therefore show up at full weight.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendRotatingBatches()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            AppendAndRecycleOneBatch(_rotationAccumulator, ts);
        }
    }

    /// <summary>
    /// <see cref="AppendRotatingBatches"/> with <c>MaxBufferedRecords</c> enabled: adds one
    /// record-slot compare-and-swap per append and one release per recycled batch.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendRotatingBatchesWithRecordLimit()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            AppendAndRecycleOneBatch(_recordLimitRotationAccumulator, ts);
        }
    }

    /// <summary>
    /// <see cref="AppendRotatingBatches"/> with LZ4 compression. Each sealed batch is compressed on
    /// the thread pool before it is published, so an operation also covers sealing a batch that will
    /// be compressed and scheduling its compression. It waits for each sealed batch, so the
    /// thread-pool hop is part of the operation.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 100)]
    public void AppendRotatingCompressedBatches()
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 100; i++)
        {
            AppendAndRecycleOneCompressedBatch(ts);
        }
    }

    private void AppendAndRecycleOneCompressedBatch(long ts)
    {
        RecordAccumulator accumulator = _compressedRotationAccumulator;
        AwaitSync(accumulator.AppendFromSpansAsync(
            "bench-topic", 0, ts,
            _keyBytes, false, _valueBytes, false,
            null, 0, null, CancellationToken.None));

        // A sealed batch is published once its compression finishes on the thread pool.
        var spinner = new SpinWait();
        while (true)
        {
            while (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                accumulator.ReleaseBatchMemory(batch);
                batch.CompleteSend(0, DateTimeOffset.UnixEpoch);
                accumulator.OnBatchExitsPipeline(batch);
                accumulator.ReturnReadyBatch(batch);
            }

            if (accumulator.InFlightBatchCount == 0)
            {
                return;
            }

            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    private void AppendAndRecycleOneBatch(RecordAccumulator accumulator, long ts)
    {
        AwaitSync(accumulator.AppendFromSpansAsync(
            "bench-topic", 0, ts,
            _keyBytes, false, _valueBytes, false,
            null, 0, null, CancellationToken.None));

        // Consume publication notifications too: deque-only drains leave an unbounded
        // queue whose segment allocations depend on the diagnostic iteration boundary.
        while (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
        {
            accumulator.ReleaseBatchMemory(batch);
            batch.CompleteSend(0, DateTimeOffset.UnixEpoch);
            accumulator.OnBatchExitsPipeline(batch);
            accumulator.ReturnReadyBatch(batch);
        }
    }

    /// <summary>
    /// Blocks on an append ValueTask. On the hot path the task is already completed and this
    /// is allocation-free. On the cold path (buffer full → pooled PendingAppend source) the
    /// task is not yet completed — GetAwaiter().GetResult() on an incomplete IValueTaskSource
    /// throws InvalidOperationException, so convert to a Task and block on that instead.
    /// The cold path only engages when the drainer falls behind the append thread.
    /// </summary>
    private static void AwaitSync(ValueTask<bool> valueTask)
    {
        if (valueTask.IsCompleted)
        {
            valueTask.GetAwaiter().GetResult();
            return;
        }

        valueTask.AsTask().GetAwaiter().GetResult();
    }

    private void FillAndDrain(
        RecordAccumulator accumulator,
        int partition,
        int batchCount,
        int msgsPerBatch,
        long ts)
    {
        int totalMessages = msgsPerBatch * batchCount;
        for (int i = 0; i < totalMessages; i++)
        {
            AwaitSync(accumulator.AppendFromSpansAsync(
                "bench-topic", partition, ts,
                _keyBytes, false, _valueBytes, false,
                null, 0, null, CancellationToken.None));

            // Drain periodically to release memory and return arenas/arrays to pools
            if (i % msgsPerBatch == msgsPerBatch - 1)
            {
                DrainAll(accumulator);
            }
        }

        DrainAll(accumulator);
    }

    private static void DrainAll(RecordAccumulator accumulator)
    {
        while (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
        {
            accumulator.ReleaseMemory(batch.DataSize);
            accumulator.ReturnReadyBatch(batch);
        }
    }

    private void DrainLoop(CancellationToken ct)
    {
        // Spin-based drainer: must keep up with the append thread to avoid starving
        // the arena/array pools. Task.Delay(1ms) is too slow when batches seal every ~100μs.
        var sw = new SpinWait();
        while (!ct.IsCancellationRequested)
        {
            if (_accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                _accumulator.ReleaseMemory(batch.DataSize);
                _accumulator.ReturnReadyBatch(batch);
                sw.Reset();
            }
            else if (_secondAccumulator.TryDrainPublishedBatch(out batch))
            {
                _secondAccumulator.ReleaseMemory(batch.DataSize);
                _secondAccumulator.ReturnReadyBatch(batch);
                sw.Reset();
            }
            else
            {
                sw.SpinOnce();
            }
        }
    }
}
