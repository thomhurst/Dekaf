using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state stream and Batch(n) delivery across released fetches. Reseeding is
/// amortized per fetch; no iteration setup or broker is required. Existing adjacent
/// stream fixtures use iteration setup, and the checkpoint fixture already has 12 cases.
/// </summary>
[MemoryDiagnoser]
public class ConsumerBufferedBatchBenchmarks
{
    private const string Topic = "buffered-batch-proof";
    private const int RecordsPerFetch = 1025;
    private const int FetchCount = 65;
    private const int MessageCount = RecordsPerFetch * FetchCount;
    private const int SingleRecordFetchCount = 1024;
    private KafkaConsumer<Ignore, ReadOnlyMemory<byte>> _consumer = null!;
    private Record[][] _records = null!;
    private Record[] _singleRecord = null!;
    private Action<PendingFetchData> _enqueuePendingFetch = null!;

    [Params(65, 1025)]
    public int BatchSize
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        if (MessageCount % KafkaConsumer<Ignore, ReadOnlyMemory<byte>>.PollRefreshRecordInterval == 0
            || MessageCount % BatchSize != 0)
        {
            throw new InvalidOperationException("End after a complete batch and off the poll-refresh boundary.");
        }

        _records = [new Record[RecordsPerFetch]];
        byte[] payload = new byte[16];
        for (int i = 0; i < RecordsPerFetch; i++)
        {
            _records[0][i] = new Record { OffsetDelta = i, IsKeyNull = true, Value = payload };
        }

        _consumer = new KafkaConsumer<Ignore, ReadOnlyMemory<byte>>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            QueuedMinMessages = 1
        }, Serializers.Ignore, Serializers.RawBytes);
        BufferedConsumerHarness.InitializeForBufferedFastPath(_consumer, Topic, 0);

        _singleRecord = [_records[0][0]];
        _enqueuePendingFetch = _consumer.GetType()
            .GetMethod("EnqueuePendingFetch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<PendingFetchData>>(_consumer);
    }

    private void Seed()
    {
        BufferedConsumerHarness.DrainPendingFetches(_consumer);
        for (int i = 0; i < FetchCount; i++)
        {
            BufferedConsumerHarness.AppendPendingFetch(_consumer, Topic, 0, _records, 1,
                RecordsPerFetch, (long)i * RecordsPerFetch);
        }
    }

    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task<int> Records()
    {
        Seed();
        using var cancellation = new CancellationTokenSource();
        int count = 0;
        await foreach (ConsumeResult<Ignore, ReadOnlyMemory<byte>> record in _consumer.ConsumeAsync(cancellation.Token).ConfigureAwait(false))
        {
            if (++count == MessageCount)
            {
                cancellation.Cancel();
            }
        }

        return count;
    }

    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task<int> BufferedBatches()
    {
        Seed();
        using var cancellation = new CancellationTokenSource();
        int count = 0;
        // MessageCount is divisible by both batch sizes, so the final pull proves the
        // last batch and cancellation stops before another broker fetch.
        await foreach (IReadOnlyList<ConsumeResult<Ignore, ReadOnlyMemory<byte>>> batch in _consumer.ConsumeAsync(cancellation.Token).Batch(BatchSize).ConfigureAwait(false))
        {
            count += batch.Count;
            if (count == MessageCount)
            {
                cancellation.Cancel();
            }
        }

        return count;
    }

    /// <summary>One record per fetch, so the cost of queueing and releasing a fetch is not amortized.</summary>
    [Benchmark(OperationsPerInvoke = SingleRecordFetchCount)]
    public async Task<long> SingleRecordFetches()
    {
        BufferedConsumerHarness.DrainPendingFetches(_consumer);
        for (int i = 0; i < SingleRecordFetchCount; i++)
        {
            var batch = RecordBatch.RentFromPool();
            batch.BaseOffset = i;
            batch.LastOffsetDelta = 0;
            batch.Records = _singleRecord;
            _enqueuePendingFetch(PendingFetchData.Create(Topic, 0, [batch]));
        }

        long lastOffset = -1;
        for (int i = 0; i < SingleRecordFetchCount; i++)
        {
            ConsumeResult<Ignore, ReadOnlyMemory<byte>>? record = await _consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            lastOffset = record!.Value.Offset;
        }

        if (lastOffset != SingleRecordFetchCount - 1)
        {
            throw new InvalidOperationException("The queued fetches were not fully consumed.");
        }

        return lastOffset;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        BufferedConsumerHarness.DrainPendingFetches(_consumer);
        await _consumer.DisposeAsync().ConfigureAwait(false);
    }
}
