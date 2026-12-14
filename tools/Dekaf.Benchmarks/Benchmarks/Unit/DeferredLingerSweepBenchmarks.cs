using BenchmarkDotNet.Attributes;
using Dekaf.Producer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures a linger wake after an expired partial batch has been deferred behind an
/// earlier in-flight batch. The steady state models small batches under sustained load.
/// </summary>
[MemoryDiagnoser]
public class DeferredLingerSweepBenchmarks
{
    private RecordAccumulator _accumulator = null!;
    private RecordAccumulator _reactivationAccumulator = null!;
    private RecordAccumulator _transactional = null!;
    private ReadyBatch _predecessor = null!;

    [GlobalSetup]
    public void Setup()
    {
        _transactional = CreateAccumulator();
        _transactional.IsTransactional = true;
        _accumulator = CreateAccumulator();
        _reactivationAccumulator = CreateAccumulator();

        Append(_accumulator, "first"u8);
        if (!_accumulator.TryDrainBatch(out _))
        {
            throw new InvalidOperationException("Expected the first batch to enter the pipeline.");
        }

        Append(_accumulator, "second"u8);
        ExpireLinger(_accumulator);

        Append(_reactivationAccumulator, "first"u8);
        if (!_reactivationAccumulator.TryDrainBatch(out ReadyBatch? predecessor))
        {
            throw new InvalidOperationException("Expected a reactivation predecessor.");
        }

        _predecessor = predecessor!;
        Append(_reactivationAccumulator, "second"u8);
        ExpireLinger(_reactivationAccumulator);
    }

    private static RecordAccumulator CreateAccumulator()
    {
        return new(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            EnableIdempotence = false,
            MaxInFlightRequestsPerConnection = 2
        });
    }

    [Benchmark]
    public void ExpiredBatchBlockedByPipelineBatch()
    {
        ExpireLinger(_accumulator);
    }

    [Benchmark]
    public void ReactivatedBatchSealsAfterPredecessorExit()
    {
        _predecessor.CompleteSend(baseOffset: 0, timestamp: DateTimeOffset.UtcNow);
        _reactivationAccumulator.ReleaseBatchMemory(_predecessor);
        _reactivationAccumulator.OnBatchExitsPipeline(_predecessor);
        _reactivationAccumulator.ReturnReadyBatch(_predecessor);
        ExpireLinger(_reactivationAccumulator);

        // Drain through the sender's ready queue. Polling the deque would leave one ready
        // notification per invocation, and the growing queue would allocate segments.
        if (!_reactivationAccumulator.TryDrainPublishedBatch(out ReadyBatch? successor))
        {
            throw new InvalidOperationException("Expected the reactivated batch to seal.");
        }

        _predecessor = successor!;

        // Restore the same deferred state for the next invocation without iteration setup.
        Append(_reactivationAccumulator, "next"u8);
        ExpireLinger(_reactivationAccumulator);
    }

    [Benchmark]
    public void TransactionalLingerSweep()
    {
        // Hold partial batches behind a mute so they expire together without a timer.
        const int Partitions = 6;
        for (int i = 0; i < Partitions; i++)
        {
            var partition = new TopicPartition("benchmark-topic", i);
            _transactional.MutePartition(partition);
            Append(_transactional, "record"u8, i);
            _transactional.UnmutePartition(partition);
        }

        _transactional.WaitForWakeupAsync(0).GetAwaiter().GetResult();
        ExpireLinger(_transactional);
        if (!_transactional.WaitForWakeupAsync(0).GetAwaiter().GetResult())
        {
            throw new InvalidOperationException("Expected a sender wake after sealing.");
        }

        for (int i = 0; i < Partitions; i++)
        {
            if (!_transactional.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                throw new InvalidOperationException("Expected a published transaction batch.");
            }

            _transactional.MarkBatchDeliveryComplete(batch);
            batch.CompleteSend(0, default);
            _transactional.ReleaseBatchMemory(batch);
            _transactional.OnBatchExitsPipeline(batch);
            _transactional.ReturnReadyBatch(batch);
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _transactional.DisposeAsync();
        await _accumulator.DisposeAsync();
        await _reactivationAccumulator.DisposeAsync();
    }

    private static void Append(RecordAccumulator accumulator, ReadOnlySpan<byte> value, int partition = 0)
    {
        ValueTask<bool> append = accumulator.AppendFromSpansAsync(
            "benchmark-topic",
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            value,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        if (!append.IsCompletedSuccessfully || !append.Result)
        {
            throw new InvalidOperationException("Expected synchronous append completion.");
        }
    }

    private static void ExpireLinger(RecordAccumulator accumulator)
    {
        ValueTask expire = accumulator.ExpireLingerAsync(CancellationToken.None);
        if (!expire.IsCompletedSuccessfully)
        {
            expire.GetAwaiter().GetResult();
        }
    }
}
