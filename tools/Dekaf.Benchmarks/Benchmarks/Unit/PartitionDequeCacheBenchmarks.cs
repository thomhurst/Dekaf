using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Producer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures one partition-deque cache resolution per produced message. The dictionary is warmed
/// before measurement, isolating direct-cache hits, collision misses, and thread contention.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class PartitionDequeCacheBenchmarks
{
    private const int SequentialResolutionsPerInvoke = 100;
    private const int ConcurrentResolutionsPerWorker = 100_000;
    private const int PreviousShardReuseDistance = 64;
    private const int MultiTopicPartitions = 16;

    // Every topic numbers its partitions from 0, so partition-only slot indexing evicted these
    // topics' entries from each other on every message.
    private static readonly string[] s_multiTopicNames = ["orders", "payments", "shipments", "invoices"];

    private RecordAccumulator _accumulator = null!;
    private AutoResetEvent _partition0Start = null!;
    private AutoResetEvent _partition16Start = null!;
    private AutoResetEvent _partition0Done = null!;
    private AutoResetEvent _partition16Done = null!;
    private Thread _partition0Worker = null!;
    private Thread _partition16Worker = null!;
    private volatile bool _stopWorkers;
    private Exception? _workerException;
    private int _partition0Checksum;
    private int _partition16Checksum;

    [GlobalSetup]
    public void Setup()
    {
        _accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_048_576,
            LingerMs = 0
        });

        // Create the multi-topic deques first, on another thread. A thread-cache hit never
        // rewrites the direct cache, so topics resolved after the bench-topic partitions could
        // take their direct-cache slots; resolved on this thread, they would also take its
        // thread-cache ways. Either would change what the other cases measure.
        var multiTopicWarmup = new Thread(static state => ((PartitionDequeCacheBenchmarks)state!).ResolveFourTopicsRoundRobin());
        multiTopicWarmup.Start(this);
        multiTopicWarmup.Join();

        _accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 0);
        _accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 16);

        _partition0Start = new AutoResetEvent(false);
        _partition16Start = new AutoResetEvent(false);
        _partition0Done = new AutoResetEvent(false);
        _partition16Done = new AutoResetEvent(false);
        _partition0Worker = StartWorker(partition: 0, _partition0Start, _partition0Done);
        RunWorker(_partition0Start, _partition0Done);

        // The previous modulo-64 assignment reused partition 0's live shard after this churn.
        for (int i = 1; i < PreviousShardReuseDistance; i++)
        {
            var churnThread = new Thread(static state =>
            {
                var accumulator = (RecordAccumulator)state!;
                _ = accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 32);
            });
            churnThread.Start(_accumulator);
            churnThread.Join();
        }

        _partition16Worker = StartWorker(partition: 16, _partition16Start, _partition16Done);
        RunWorker(_partition16Start, _partition16Done);

        RunWorkers();
        _accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 1);
        _accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 48);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _stopWorkers = true;
        _partition0Start.Set();
        _partition16Start.Set();
        _partition0Worker.Join();
        _partition16Worker.Join();
        _partition0Start.Dispose();
        _partition16Start.Dispose();
        _partition0Done.Dispose();
        _partition16Done.Dispose();
        await _accumulator.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public int ResolveLiveDirectCacheHit()
    {
        return _accumulator.ResolvePartitionDequeForTest("bench-topic", partition: 1);
    }

    // Four partitions that shared one slot under partition-modulo-16 indexing, which overflowed
    // both thread-cache ways and fell through to the dictionary, without allocating new
    // partition queues.
    [Benchmark(OperationsPerInvoke = 4)]
    public int ResolveBeyondThreadCacheCapacity()
    {
        return _accumulator.ResolvePartitionDequeForTest("bench-topic", 0)
            + _accumulator.ResolvePartitionDequeForTest("bench-topic", 16)
            + _accumulator.ResolvePartitionDequeForTest("bench-topic", 32)
            + _accumulator.ResolvePartitionDequeForTest("bench-topic", 48);
    }

    /// <summary>
    /// Alternates warmed partitions 0 and 16, which shared a direct-cache slot while the slot was
    /// the partition modulo 16, making every resolution a miss. Allocation must remain 0 B/message.
    /// </summary>
    [Benchmark(OperationsPerInvoke = SequentialResolutionsPerInvoke)]
    public int ResolveColdCacheCollision()
    {
        int checksum = 0;
        for (int i = 0; i < SequentialResolutionsPerInvoke; i++)
        {
            checksum += _accumulator.ResolvePartitionDequeForTest("bench-topic", (i & 1) << 4);
        }

        return checksum;
    }

    /// <summary>
    /// Resolves warmed colliding slots concurrently after forcing the prior modulo-64 shard reuse.
    /// Worker creation is outside measurement; synchronization is amortized over 100,000 resolutions.
    /// </summary>
    [Benchmark(OperationsPerInvoke = ConcurrentResolutionsPerWorker * 2)]
    public int ResolveWarmedConcurrentLookupsAfterThreadChurn()
    {
        RunWorkers();

        if (_workerException is { } exception)
        {
            throw new InvalidOperationException("Partition-deque cache worker failed.", exception);
        }

        return _partition0Checksum + _partition16Checksum;
    }

    /// <summary>
    /// Round-robins partitions 0 to 15 of four topics: a producer writing to several topics.
    /// Allocation must remain 0 B/message.
    /// </summary>
    [Benchmark(OperationsPerInvoke = MultiTopicPartitions * 4)]
    public int ResolveFourTopicsRoundRobin()
    {
        int checksum = 0;
        string[] topics = s_multiTopicNames;
        for (int partition = 0; partition < MultiTopicPartitions; partition++)
        {
            for (int topic = 0; topic < topics.Length; topic++)
            {
                checksum += _accumulator.ResolvePartitionDequeForTest(topics[topic], partition);
            }
        }

        return checksum;
    }

    private Thread StartWorker(int partition, AutoResetEvent start, AutoResetEvent done)
    {
        var thread = new Thread(() => WorkerLoop(partition, start, done))
        {
            IsBackground = true,
            Name = $"PartitionDequeCacheBenchmark-p{partition}"
        };
        thread.Start();
        return thread;
    }

    private void WorkerLoop(int partition, AutoResetEvent start, AutoResetEvent done)
    {
        while (true)
        {
            start.WaitOne();
            if (_stopWorkers)
            {
                return;
            }

            try
            {
                int checksum = 0;
                for (int i = 0; i < ConcurrentResolutionsPerWorker; i++)
                {
                    checksum += _accumulator.ResolvePartitionDequeForTest("bench-topic", partition);
                }

                if (partition == 0)
                {
                    _partition0Checksum = checksum;
                }
                else
                {
                    _partition16Checksum = checksum;
                }
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref _workerException, exception, null);
            }
            finally
            {
                done.Set();
            }
        }
    }

    private void RunWorkers()
    {
        _partition0Start.Set();
        _partition16Start.Set();
        _partition0Done.WaitOne();
        _partition16Done.WaitOne();
    }

    private static void RunWorker(AutoResetEvent start, AutoResetEvent done)
    {
        start.Set();
        done.WaitOne();
    }
}
