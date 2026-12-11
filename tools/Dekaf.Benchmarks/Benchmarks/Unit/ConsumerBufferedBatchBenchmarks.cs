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
/// The built-in cases drain multi-record fetches through ConsumeBatchAsync and
/// ConsumeRawBatchAsync with built-in string/int deserializers and on-delivery offset storage.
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
    private KafkaConsumer<Ignore, ReadOnlyMemory<byte>> _interceptedConsumer = null!;
    private KafkaConsumer<string, int> _builtInConsumer = null!;
    private Record[][] _builtInRecords = null!;
    private Record[][] _records = null!;
    private Record[] _singleRecord = null!;
    private Action<PendingFetchData> _enqueuePendingFetch = null!;

    [Params(65, 1025)]
    public int BatchSize
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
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

        _builtInRecords = [new Record[RecordsPerFetch]];
        byte[] key = "key-0001"u8.ToArray();
        byte[] value = [0, 0, 0, 42];
        for (int i = 0; i < RecordsPerFetch; i++)
        {
            _builtInRecords[0][i] = new Record { OffsetDelta = i, Key = key, Value = value };
        }

        _builtInConsumer = new KafkaConsumer<string, int>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            OffsetStoreTiming = OffsetStoreTiming.OnDelivery,
            QueuedMinMessages = 1
        }, Serializers.String, Serializers.Int32);
        BufferedConsumerHarness.InitializeForBufferedFastPath(_builtInConsumer, Topic, 0);

        var interceptor = new PassThroughInterceptor();
        _consumer = CreateConsumer();
        _interceptedConsumer = CreateConsumer(interceptor);

        _singleRecord = [_records[0][0]];
        _enqueuePendingFetch = _consumer.GetType()
            .GetMethod("EnqueuePendingFetch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<PendingFetchData>>(_consumer);

        if (await InterceptedBufferedBatches().ConfigureAwait(false) != MessageCount || interceptor.Calls != MessageCount)
        {
            throw new InvalidOperationException("The interceptor must run once per delivered record.");
        }

        if (await SingleRecordFetchBatches().ConfigureAwait(false) != SingleRecordFetchCount - 1
            || await SingleRecordFetchRawBatches().ConfigureAwait(false) != SingleRecordFetchCount - 1)
        {
            throw new InvalidOperationException("Batch delivery must reach the last single-record fetch.");
        }

        if (await BuiltInBatches().ConfigureAwait(false) != MessageCount
            || await BuiltInRawBatches().ConfigureAwait(false) != MessageCount)
        {
            throw new InvalidOperationException("Built-in batch delivery must drain every seeded fetch.");
        }
    }

    private static KafkaConsumer<Ignore, ReadOnlyMemory<byte>> CreateConsumer(params IConsumerInterceptor<Ignore, ReadOnlyMemory<byte>>[] interceptors)
    {
        var consumer = new KafkaConsumer<Ignore, ReadOnlyMemory<byte>>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            Interceptors = interceptors.Length == 0 ? null : interceptors,
            QueuedMinMessages = 1
        }, Serializers.Ignore, Serializers.RawBytes);
        BufferedConsumerHarness.InitializeForBufferedFastPath(consumer, Topic, 0);

        return consumer;
    }

    private void Seed(KafkaConsumer<Ignore, ReadOnlyMemory<byte>> consumer)
    {
        BufferedConsumerHarness.DrainPendingFetches(consumer);
        for (int i = 0; i < FetchCount; i++)
        {
            BufferedConsumerHarness.AppendPendingFetch(consumer, Topic, 0, _records, 1,
                RecordsPerFetch, (long)i * RecordsPerFetch);
        }
    }

    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task<int> Records()
    {
        Seed(_consumer);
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
    public Task<int> BufferedBatches()
    {
        return ConsumeBufferedBatches(_consumer);
    }

    /// <summary>An interceptor makes the consumer track where each fetch starts in a batch.</summary>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task<int> InterceptedBufferedBatches()
    {
        return ConsumeBufferedBatches(_interceptedConsumer);
    }

    private async Task<int> ConsumeBufferedBatches(KafkaConsumer<Ignore, ReadOnlyMemory<byte>> consumer)
    {
        Seed(consumer);
        using var cancellation = new CancellationTokenSource();
        int count = 0;
        // MessageCount is divisible by both batch sizes, so the final pull proves the
        // last batch and cancellation stops before another broker fetch.
        await foreach (IReadOnlyList<ConsumeResult<Ignore, ReadOnlyMemory<byte>>> batch in consumer.ConsumeAsync(cancellation.Token).Batch(BatchSize).ConfigureAwait(false))
        {
            count += batch.Count;
            if (count == MessageCount)
            {
                cancellation.Cancel();
            }
        }

        return count;
    }

    /// <summary>Multi-record fetches through ConsumeBatchAsync: the per-record cost with built-in deserializers.</summary>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task<long> BuiltInBatches()
    {
        SeedBuiltIn();
        long count = 0;
        long sum = 0;
        await foreach (ConsumeBatch<string, int> batch in _builtInConsumer.ConsumeBatchAsync().ConfigureAwait(false))
        {
            foreach (ConsumeResult<string, int> record in batch)
            {
                sum += record.Value;
                count++;
            }

            if (count == MessageCount)
            {
                break;
            }
        }

        return sum == count * 42 ? count : -1;
    }

    /// <summary>Multi-record fetches through ConsumeRawBatchAsync: the per-record cost without deserialization.</summary>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task<long> BuiltInRawBatches()
    {
        SeedBuiltIn();
        long count = 0;
        await foreach (ConsumeRawBatch batch in _builtInConsumer.ConsumeRawBatchAsync().ConfigureAwait(false))
        {
            foreach (ConsumeRawRecord record in batch)
            {
                count += record.Value.Length >> 2;
            }

            if (count == MessageCount)
            {
                break;
            }
        }

        return count;
    }

    private void SeedBuiltIn()
    {
        BufferedConsumerHarness.DrainPendingFetches(_builtInConsumer);
        for (int i = 0; i < FetchCount; i++)
        {
            BufferedConsumerHarness.AppendPendingFetch(_builtInConsumer, Topic, 0, _builtInRecords, 1,
                RecordsPerFetch, (long)i * RecordsPerFetch);
        }
    }

    /// <summary>One record per fetch, so the cost of queueing and releasing a fetch is not amortized.</summary>
    [Benchmark(OperationsPerInvoke = SingleRecordFetchCount)]
    public async Task<long> SingleRecordFetches()
    {
        SeedSingleRecordFetches();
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

    /// <summary>One record per fetch through ConsumeBatchAsync, so every operation builds a batch.</summary>
    [Benchmark(OperationsPerInvoke = SingleRecordFetchCount)]
    public async Task<long> SingleRecordFetchBatches()
    {
        SeedSingleRecordFetches();
        long lastOffset = -1;
        await foreach (ConsumeBatch<Ignore, ReadOnlyMemory<byte>> batch in _consumer.ConsumeBatchAsync().ConfigureAwait(false))
        {
            foreach (ConsumeResult<Ignore, ReadOnlyMemory<byte>> record in batch)
            {
                lastOffset = record.Offset;
            }

            if (lastOffset == SingleRecordFetchCount - 1)
            {
                break;
            }
        }

        return lastOffset;
    }

    /// <summary>One record per fetch through ConsumeRawBatchAsync, so every operation builds a batch.</summary>
    [Benchmark(OperationsPerInvoke = SingleRecordFetchCount)]
    public async Task<long> SingleRecordFetchRawBatches()
    {
        SeedSingleRecordFetches();
        long lastOffset = -1;
        await foreach (ConsumeRawBatch batch in _consumer.ConsumeRawBatchAsync().ConfigureAwait(false))
        {
            foreach (ConsumeRawRecord record in batch)
            {
                lastOffset = record.Offset;
            }

            if (lastOffset == SingleRecordFetchCount - 1)
            {
                break;
            }
        }

        return lastOffset;
    }

    private void SeedSingleRecordFetches()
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
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        BufferedConsumerHarness.DrainPendingFetches(_consumer);
        BufferedConsumerHarness.DrainPendingFetches(_interceptedConsumer);
        BufferedConsumerHarness.DrainPendingFetches(_builtInConsumer);
        await _consumer.DisposeAsync().ConfigureAwait(false);
        await _builtInConsumer.DisposeAsync().ConfigureAwait(false);
        await _interceptedConsumer.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class PassThroughInterceptor : IConsumerInterceptor<Ignore, ReadOnlyMemory<byte>>
    {
        public long Calls;

        public ConsumeResult<Ignore, ReadOnlyMemory<byte>> OnConsume(ConsumeResult<Ignore, ReadOnlyMemory<byte>> result)
        {
            Calls++;
            return result;
        }

        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }
}
