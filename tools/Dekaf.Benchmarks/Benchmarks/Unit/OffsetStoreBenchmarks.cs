using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Compares allocation-free batch offset staging with the equivalent explicit single-offset loop.
/// Setup pre-populates every dictionary key so measurements cover steady-state updates only.
/// One operation stores <see cref="PartitionCount"/> offsets in one consumer. The time of the same
/// code depends on where a consumer's objects are in memory, by up to about 25%, and that does not
/// change during a process. Each invocation therefore stores in several consumers, so a process
/// measures their average and not one placement.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class OffsetStoreBenchmarks
{
    private const int ConsumerCount = 8;

    // Consecutive passes keep the data of the current consumer in the L1 cache, as with one consumer.
    private const int PassesPerConsumer = 16;
    private const int OperationsPerInvoke = ConsumerCount * PassesPerConsumer;

    private Target[] _targets = null!;

    [Params(1, 8, 64)]
    public int PartitionCount
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _targets = new Target[ConsumerCount];
        for (int index = 0; index < _targets.Length; index++)
        {
            _targets[index] = new Target(PartitionCount);
        }
    }

    [GlobalCleanup]
    public async ValueTask Cleanup()
    {
        foreach (Target target in _targets)
        {
            await target.Consumer.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = OperationsPerInvoke)]
    public void RepeatedSingle()
    {
        foreach (Target target in _targets)
        {
            for (int pass = 0; pass < PassesPerConsumer; pass++)
            {
                for (int index = 0; index < target.Offsets.Length; index++)
                {
                    target.Consumer.StoreOffset(target.Offsets[index]);
                }
            }
        }
    }

    [Benchmark(OperationsPerInvoke = OperationsPerInvoke)]
    public void SpanBatch()
    {
        foreach (Target target in _targets)
        {
            for (int pass = 0; pass < PassesPerConsumer; pass++)
            {
                target.Consumer.StoreOffsets(target.Offsets.AsSpan());
            }
        }
    }

    [Benchmark(OperationsPerInvoke = OperationsPerInvoke)]
    public void ArrayBatch()
    {
        foreach (Target target in _targets)
        {
            for (int pass = 0; pass < PassesPerConsumer; pass++)
            {
                target.Consumer.StoreOffsets(target.Offsets);
            }
        }
    }

    [Benchmark(OperationsPerInvoke = OperationsPerInvoke)]
    public void ListBatch()
    {
        foreach (Target target in _targets)
        {
            for (int pass = 0; pass < PassesPerConsumer; pass++)
            {
                target.Consumer.StoreOffsets(target.OffsetList);
            }
        }
    }

    [Benchmark(OperationsPerInvoke = OperationsPerInvoke)]
    public void StructListBatch()
    {
        foreach (Target target in _targets)
        {
            for (int pass = 0; pass < PassesPerConsumer; pass++)
            {
                target.Consumer.StoreOffsets(target.StructOffsets);
            }
        }
    }

    /// <summary>A consumer and its input, allocated separately from those of the other targets.</summary>
    private sealed class Target
    {
        public readonly IKafkaConsumer<byte[], byte[]> Consumer;
        public readonly TopicPartitionOffset[] Offsets;
        public readonly IReadOnlyList<TopicPartitionOffset> OffsetList;
        public readonly StructOffsetList StructOffsets;

        public Target(int partitionCount)
        {
            Consumer = Kafka.CreateConsumer<byte[], byte[]>()
                .WithBootstrapServers("localhost:9092")
                .Build();
            Offsets = new TopicPartitionOffset[partitionCount];
            for (int partition = 0; partition < Offsets.Length; partition++)
            {
                Offsets[partition] = new TopicPartitionOffset("offset-store-benchmark", partition, 42, leaderEpoch: 3);
            }

            OffsetList = Offsets.ToList();
            StructOffsets = new StructOffsetList(Offsets);
            Consumer.StoreOffsets(Offsets);
        }
    }

    private readonly struct StructOffsetList(TopicPartitionOffset[] offsets) : IReadOnlyList<TopicPartitionOffset>
    {
        public int Count => offsets.Length;

        public TopicPartitionOffset this[int index]
        {
            get
            {
                return offsets[index];
            }
        }

        public IEnumerator<TopicPartitionOffset> GetEnumerator()
        {
            return ((IEnumerable<TopicPartitionOffset>)offsets).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return offsets.GetEnumerator();
        }
    }
}

/// <summary>
/// Protects the common per-message manual-store path from validation overhead intended for
/// caller-created <see cref="TopicPartitionOffset"/> values. The fetched-record cases run on a
/// group-managed (subscribed) consumer whose partition is owned and synchronized, as after a
/// rebalance, without a broker: <see cref="StoreFetchedOffset"/> takes the ownership fast path
/// (the record's fetch generation and the coordinator's assignment version, three volatile
/// reads), and <see cref="StoreConstructedOffsetGroupManaged"/> the ownership lookup a result
/// without a fetch needs.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class ConsumeResultOffsetStoreBenchmarks
{
    private const string Topic = "offset-store-benchmark";
    private IKafkaConsumer<byte[], byte[]> _consumer = null!;
    private KafkaConsumer<byte[], byte[]> _groupConsumer = null!;
    private ConsumeResult<byte[], byte[]> _result;
    private ConsumeResult<byte[], byte[]> _fetchedResult;
    private PendingFetchData _fetch = null!;

    [GlobalSetup]
    public void Setup()
    {
        _consumer = Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        _result = new ConsumeResult<byte[], byte[]>(
            topic: Topic,
            partition: 0,
            offset: 41,
            keyData: ReadOnlyMemory<byte>.Empty,
            isKeyNull: true,
            valueData: ReadOnlyMemory<byte>.Empty,
            isValueNull: true,
            headers: null,
            timestampMs: 0,
            timestampType: TimestampType.NotAvailable,
            leaderEpoch: 3,
            keyDeserializer: null,
            valueDeserializer: null);
        _consumer.StoreOffset(_result);

        _groupConsumer = (KafkaConsumer<byte[], byte[]>)Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("offset-store-benchmark")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .Build();
        _groupConsumer.Subscribe(Topic);
        OwnSynchronizedPartition(_groupConsumer, new TopicPartition(Topic, 0));

        // A record delivered from a fetch created after its partition's ownership began.
        // Created as the prefetch loop creates it: tagged with the partition's ownership start.
        var ownershipStarts = typeof(KafkaConsumer<byte[], byte[]>)
            .GetField("_ownershipStartGenerations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?
            .GetValue(_groupConsumer) as System.Collections.Concurrent.ConcurrentDictionary<TopicPartition, long>;
        // Reflection keeps the fixture compiling against revisions without ownership tags.
        _fetch = PendingFetchData.Create(Topic, 0, Array.Empty<Dekaf.Protocol.Records.RecordBatch>());
        typeof(PendingFetchData)
            .GetField("_ownershipStart", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?
            .SetValue(_fetch, ownershipStarts?.GetValueOrDefault(new TopicPartition(Topic, 0)) ?? 0L);
        _fetchedResult = new ConsumeResult<byte[], byte[]>(
            Topic,
            0,
            41,
            ReadOnlyMemory<byte>.Empty,
            isKeyNull: true,
            ReadOnlyMemory<byte>.Empty,
            isValueNull: true,
            pooledHeaders: null,
            pooledHeaderCount: 0,
            headerOwner: _fetch,
            timestampMs: 0,
            TimestampType.NotAvailable,
            leaderEpoch: 3,
            keyDeserializer: null,
            valueDeserializer: null);
        _groupConsumer.StoreOffset(_fetchedResult);
        _groupConsumer.StoreOffset(_result);
    }

    /// <summary>
    /// The state assignment sync leaves for an owned partition: the coordinator's assignment holds
    /// it, the consumer published and initialized it, and the sync is current.
    /// </summary>
    private static void OwnSynchronizedPartition(KafkaConsumer<byte[], byte[]> consumer, TopicPartition partition)
    {
        const System.Reflection.BindingFlags Instance =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        Type consumerType = typeof(KafkaConsumer<byte[], byte[]>);
        var coordinator = (ConsumerCoordinator)consumerType.GetField("_coordinator", Instance)!.GetValue(consumer)!;
        typeof(ConsumerCoordinator).GetField("_assignedPartitions", Instance)!
            .SetValue(coordinator, new HashSet<TopicPartition> { partition });
        ((HashSet<TopicPartition>)consumerType.GetField("_assignment", Instance)!.GetValue(consumer)!).Add(partition);
        consumerType.GetMethod("PublishAssignmentSnapshot", Instance)!.Invoke(consumer, null);
        consumerType.GetMethod("SetFetchPosition", Instance)!.Invoke(consumer, [partition, 0L]);
        consumerType.GetField("_lastCoordinatorAssignmentVersion", Instance)!
            .SetValue(consumer, coordinator.AssignmentVersion);
    }

    [GlobalCleanup]
    public async ValueTask Cleanup()
    {
        _fetch.Dispose();
        await _groupConsumer.DisposeAsync().ConfigureAwait(false);
        await _consumer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public void StoreOffset()
    {
        _consumer.StoreOffset(_result);
    }

    [Benchmark]
    public void StoreFetchedOffset()
    {
        _groupConsumer.StoreOffset(_fetchedResult);
    }

    [Benchmark]
    public void StoreConstructedOffsetGroupManaged()
    {
        _groupConsumer.StoreOffset(_result);
    }
}
