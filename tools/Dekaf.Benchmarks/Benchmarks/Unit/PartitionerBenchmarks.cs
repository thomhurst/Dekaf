using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Producer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 10)]
public class PartitionerBenchmarks
{
    private const string Topic = "partitioner-hot-path";
    private const uint PositiveMask = 0x7fff_ffff;
    private static readonly string[] s_topics =
    [
        "partitioner-hot-path-0",
        "partitioner-hot-path-1",
        "partitioner-hot-path-2",
        "partitioner-hot-path-3",
        "partitioner-hot-path-4",
        "partitioner-hot-path-5",
        "partitioner-hot-path-6",
        "partitioner-hot-path-7",
        "partitioner-hot-path-8",
        "partitioner-hot-path-9",
        "partitioner-hot-path-10",
        "partitioner-hot-path-11"
    ];
    // Equal topic names from separate string instances, as when callers build topic names at
    // runtime instead of passing one interned literal.
    private static readonly string[] s_topicCopies =
    [
        new(Topic.AsSpan()),
        new(Topic.AsSpan()),
        new(Topic.AsSpan()),
        new(Topic.AsSpan())
    ];
    private readonly IPartitioner _baselinePartitioner = new HashingDefaultPartitioner();
    private readonly IPartitioner _partitioner = new DefaultPartitioner();
    private readonly DefaultPartitioner _repartitioner = new();
    private readonly IUniformStickyPartitioner _uniformPartitioner;
    // Every rotation makes a weighted choice because partition 0 carries a 32 MiB backlog.
    private readonly IPartitioner _adaptivePartitioner = new DefaultPartitioner(
        stickyBatchSize: 16_384,
        adaptivePartitioning: true);
    private readonly IUniformStickyPartitioner _uniformAdaptivePartitioner;
    private readonly byte[] _key = "benchmark-partition-key"u8.ToArray();
    // Keys of 1 to 16 bytes cover every tail length and short word counts; the buffer offset
    // makes most of them unaligned.
    private readonly byte[] _mixedLengthKeys = "orders-tenant-42/customer-0001"u8.ToArray();

    public PartitionerBenchmarks()
    {
        _uniformPartitioner = (IUniformStickyPartitioner)_partitioner;
        _uniformAdaptivePartitioner = (IUniformStickyPartitioner)_adaptivePartitioner;
        _uniformAdaptivePartitioner.SetPartitionQueueByteProvider(
            static (_, partition) => partition == 0 ? 32L * 1024 * 1024 : 0);
    }

    [GlobalSetup]
    public void ConfigureRepartitionTopic()
    {
        var topics = new HashSet<string>(StringComparer.Ordinal) { Topic };
        // The gate also builds this fixture against revisions where empty keys always used sticky routing.
        typeof(DefaultPartitioner).GetProperty("HashEmptyKeysForTopic",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(_repartitioner, (Func<string, bool>)topics.Contains);
    }

    [Benchmark]
    public int PartitionEmptyRepartitionKey()
    {
        return _repartitioner.Partition(Topic, [], keyIsNull: false, PartitionCount);
    }

    [Params(1, 12)]
    public int PartitionCount
    {
        get; set;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = 1_000)]
    public int HashThenPartitionKeyedRecords()
    {
        return PartitionKeyedRecords(_baselinePartitioner);
    }

    [Benchmark(OperationsPerInvoke = 1_000)]
    public int PartitionKeyedRecords()
    {
        return PartitionKeyedRecords(_partitioner);
    }

    [Benchmark(OperationsPerInvoke = 1_024)]
    public int PartitionMixedLengthKeys()
    {
        ReadOnlySpan<byte> keys = _mixedLengthKeys;
        int result = 0;
        for (int i = 0; i < 1_024; i++)
        {
            int length = (i & 15) + 1;
            result ^= _partitioner.Partition(Topic, keys.Slice(i & 7, length), keyIsNull: false, PartitionCount);
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = 1_000)]
    public int PartitionAndRecordNullKeys()
    {
        int result = 0;
        for (int i = 0; i < 1_000; i++)
        {
            int partition = _partitioner.Partition(
                Topic,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                PartitionCount);
            _uniformPartitioner.OnRecordAppended(
                Topic,
                partition,
                bytes: 1_000,
                PartitionCount);
            result ^= partition;
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = 1_000)]
    public int PartitionAndRecordNullKeysAcrossTopics()
    {
        int result = 0;
        for (int i = 0; i < 1_000; i++)
        {
            string topic = s_topics[i % s_topics.Length];
            int partition = _partitioner.Partition(
                topic,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                PartitionCount);
            _uniformPartitioner.OnRecordAppended(
                topic,
                partition,
                bytes: 1_000,
                PartitionCount);
            result ^= partition;
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = 1_000)]
    public int PartitionAndRecordNullKeysWithCopiedTopicNames()
    {
        int result = 0;
        for (int i = 0; i < 1_000; i++)
        {
            string topic = s_topicCopies[i & 3];
            int partition = _partitioner.Partition(
                topic,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                PartitionCount);
            _uniformPartitioner.OnRecordAppended(
                topic,
                partition,
                bytes: 1_000,
                PartitionCount);
            result ^= partition;
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = 1_000)]
    public int PartitionAndRecordNullKeysWithAdaptiveBacklog()
    {
        int result = 0;
        for (int i = 0; i < 1_000; i++)
        {
            int partition = _adaptivePartitioner.Partition(
                Topic,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                PartitionCount);
            _uniformAdaptivePartitioner.OnRecordAppended(
                Topic,
                partition,
                bytes: 1_000,
                PartitionCount);
            result ^= partition;
        }

        return result;
    }

    private int PartitionKeyedRecords(IPartitioner partitioner)
    {
        int result = 0;
        for (int i = 0; i < 1_000; i++)
        {
            result ^= partitioner.Partition(Topic, _key, keyIsNull: false, PartitionCount);
        }

        return result;
    }

    private sealed class HashingDefaultPartitioner : IPartitioner
    {
        public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
        {
            return (int)((Murmur2.Hash(key) & PositiveMask) % (uint)partitionCount);
        }
    }
}
