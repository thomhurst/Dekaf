using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Producer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state append and completion of records that report their own timestamp to the caller, for
/// awaited records and for records with a delivery handler. Every record has a different timestamp.
/// The benchmark thread seals, completes and recycles the batch as a sender does.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class DeliveryTimestampBenchmarks
{
    private const string Topic = "delivery-timestamp";
    private const int RecordsPerInvoke = 1_000;
    private const long FirstTimestampMs = 1_790_000_000_000;

    private readonly byte[] _value = new byte[100];
    private readonly ValueTask<RecordMetadata>[] _pending = new ValueTask<RecordMetadata>[RecordsPerInvoke];
    private readonly ValueTaskSourcePool<RecordMetadata> _sourcePool = new();
    private RecordAccumulator _accumulator = null!;
    private Action<RecordMetadata, Exception?> _handler = null!;
    private long _handledTicks;

    [GlobalSetup]
    public void Setup()
    {
        _accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_048_576,
            LingerMs = 0,
            EnableIdempotence = false
        });
        _handler = (metadata, _) => _handledTicks += metadata.Timestamp.Ticks;
        for (int i = 0; i < 20; i++)
        {
            Awaited();
            DeliveryHandler();
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _accumulator.DisposeAsync().ConfigureAwait(false);
        await _sourcePool.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark(OperationsPerInvoke = RecordsPerInvoke)]
    public long Awaited()
    {
        for (int i = 0; i < RecordsPerInvoke; i++)
        {
            PooledValueTaskSource<RecordMetadata> source = _sourcePool.Rent();
            _pending[i] = source.Task;
            if (!_accumulator.TryAppendFromSpansWithCompletion(
                    Topic, 0, FirstTimestampMs + i, default, keyIsNull: true, _value, valueIsNull: false,
                    headers: null, headerCount: 0, source))
            {
                throw new InvalidOperationException("Append failed.");
            }
        }

        CompleteBatches();
        long ticks = 0;
        for (int i = 0; i < RecordsPerInvoke; i++)
        {
            ticks += _pending[i].GetAwaiter().GetResult().Timestamp.Ticks;
        }

        return ticks;
    }

    [Benchmark(OperationsPerInvoke = RecordsPerInvoke)]
    public long DeliveryHandler()
    {
        for (int i = 0; i < RecordsPerInvoke; i++)
        {
            ValueTask<bool> append = _accumulator.AppendFromSpansAsync(
                Topic, 0, FirstTimestampMs + i, default, keyIsNull: true, _value, valueIsNull: false,
                headers: null, headerCount: 0, _handler, CancellationToken.None);
            if (!append.IsCompleted || !append.GetAwaiter().GetResult())
            {
                throw new InvalidOperationException("Append failed.");
            }
        }

        CompleteBatches();
        return _handledTicks;
    }

    private void CompleteBatches()
    {
        // The first append seals a batch at once, and the partial batch behind it stays open until
        // that batch leaves the pipeline, so one sweep does not complete every record.
        int remaining = RecordsPerInvoke;
        while (remaining > 0)
        {
            ValueTask expire = _accumulator.ExpireLingerAsync(CancellationToken.None);
            if (!expire.IsCompletedSuccessfully)
            {
                expire.AsTask().GetAwaiter().GetResult();
            }

            int before = remaining;
            while (_accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                remaining -= batch.RecordCount;
                _accumulator.MarkBatchDeliveryComplete(batch);
                // A literal default compiles for the older DateTimeOffset parameter too, so the gate can
                // build this fixture against a baseline that copies one timestamp to every record.
                batch.CompleteSend(0, default);
                _accumulator.ReleaseBatchMemory(batch);
                _accumulator.OnBatchExitsPipeline(batch);
                _accumulator.ReturnReadyBatch(batch);
            }

            if (remaining == before)
            {
                throw new InvalidOperationException($"{remaining} records did not complete.");
            }
        }
    }
}
