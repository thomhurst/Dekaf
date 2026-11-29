using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Concurrency;

/// <summary>
/// Concurrency tests for producer-level components: ValueTaskSourcePool and
/// PartitionInflightTracker. Tests real race conditions using multiple
/// concurrent tasks hitting the same objects simultaneously.
/// </summary>
[Repeat(25)]
public class ProducerConcurrencyTests
{
    [Test]
    public async Task ValueTaskSourcePool_ConcurrentRent_EachInstanceUnique()
    {
        // Multiple threads renting from the pool concurrently must never
        // receive the same instance simultaneously. We rent a batch at once,
        // verify uniqueness, then return them all.

        const int BatchSize = 16;
        const int Iterations = 100;
        var pool = new ValueTaskSourcePool<int>();

        try
        {
            for (int iter = 0; iter < Iterations; iter++)
            {
                var sources = new PooledValueTaskSource<int>[BatchSize];

                // All threads rent concurrently — no Barrier needed since [Repeat(25)]
                // runs 25 instances in parallel, providing sufficient contention without
                // risking thread pool starvation from 25 × 16 = 400 blocking threads.
                Task[] rentTasks = Enumerable.Range(0, BatchSize).Select(i => Task.Run(() =>
                {
                    sources[i] = pool.Rent();
                })).ToArray();

                await Task.WhenAll(rentTasks);

                // Verify all are distinct instances
                int distinct = sources.Distinct().Count();
                await Assert.That(distinct).IsEqualTo(BatchSize);

                // Return all to pool (proper lifecycle: we haven't completed them,
                // so just set and return properly)
                foreach (PooledValueTaskSource<int> source in sources)
                {
                    source.SetResult(0);
                }
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ValueTaskSourcePool_ConcurrentRent_AllDistinctInstances()
    {
        // When multiple threads rent concurrently without returning,
        // each thread must get a distinct instance.

        const int ThreadCount = 16;
        var pool = new ValueTaskSourcePool<int>();

        try
        {
            var sources = new PooledValueTaskSource<int>[ThreadCount];

            Task[] tasks = Enumerable.Range(0, ThreadCount).Select(i => Task.Run(() =>
            {
                sources[i] = pool.Rent();
            })).ToArray();

            await Task.WhenAll(tasks);

            // All sources should be distinct objects
            int distinct = sources.Distinct().Count();
            await Assert.That(distinct).IsEqualTo(ThreadCount);

            // Clean up - complete each source (no pool return needed, they'll be GC'd)
            foreach (PooledValueTaskSource<int> source in sources)
            {
                source.SetResult(0);
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionInflightTracker_ConcurrentRegisterAndComplete_NoCorruption()
    {
        // Register and Complete from different threads (simulating send loop
        // and response handlers) must maintain list integrity.

        const int Iterations = 200;
        var tracker = new PartitionInflightTracker();
        var tp = new TopicPartition("test-topic", 0);

        for (int i = 0; i < Iterations; i++)
        {
            // Simulate send loop: register batches
            InflightEntry entry1 = tracker.Register(tp, baseSequence: i * 2, recordCount: 1);
            InflightEntry entry2 = tracker.Register(tp, baseSequence: i * 2 + 1, recordCount: 1);

            // Simulate response handler completing concurrently
            var t1 = Task.Run(() => tracker.Complete(entry1));
            var t2 = Task.Run(() => tracker.Complete(entry2));

            await Task.WhenAll(t1, t2);

            // After completing both, the list should be empty
            await Assert.That(tracker.GetInflightCount(tp)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task PartitionInflightTracker_ConcurrentRegisterOnDifferentPartitions_Independent()
    {
        // Registrations on different partitions should not interfere with each other.

        const int PartitionCount = 8;
        const int BatchesPerPartition = 50;
        var tracker = new PartitionInflightTracker();

        Task[] tasks = Enumerable.Range(0, PartitionCount).Select(p => Task.Run(() =>
        {
            var tp = new TopicPartition("test-topic", p);

            for (int i = 0; i < BatchesPerPartition; i++)
            {
                InflightEntry entry = tracker.Register(tp, baseSequence: i, recordCount: 1);
                tracker.Complete(entry);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // All partitions should have empty in-flight lists
        for (int p = 0; p < PartitionCount; p++)
        {
            var tp = new TopicPartition("test-topic", p);
            await Assert.That(tracker.GetInflightCount(tp)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task EnqueueAppend_ConcurrentWithDisposal_CompletesOrFails(
        CancellationToken cancellationToken)
    {
        // EnqueueAppend racing with DisposeAsync should either succeed
        // or throw ObjectDisposedException, never hang or silently lose messages.

        const int MessageCount = 400;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test",
            BufferMemory = ulong.MaxValue,
            BatchSize = 16384,
            LingerMs = 1000
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;
        int failedCount = 0;

        // Start append workers before enqueuing
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var firstAppendEnqueued = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var disposalRaceGate = new ManualResetEventSlim();

        try
        {
            Task enqueueTask = Task.Factory.StartNew(
                () =>
                {
                    for (int i = 0; i < MessageCount; i++)
                    {
                        try
                        {
                            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                            accumulator.EnqueueAppend(
                                "test-topic",
                                i % 8,
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                new PooledMemory(null, 0, isNull: true),
                                new PooledMemory(null, 0, isNull: true),
                                null,
                                0,
                                completion,
                                CancellationToken.None);

                            Interlocked.Increment(ref successCount);
                        }
                        catch (ObjectDisposedException)
                        {
                            Interlocked.Increment(ref failedCount);
                        }

                        if (i == 0)
                        {
                            firstAppendEnqueued.TrySetResult();
                            disposalRaceGate.Wait(cancellationToken);
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            await firstAppendEnqueued.Task.WaitAsync(cancellationToken);
            Task disposeTask = Task.Factory.StartNew(
                async () =>
                {
                    disposalRaceGate.Set();
                    workerCts.Cancel();
                    await accumulator.DisposeAsync();
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            await Task.WhenAll(enqueueTask, disposeTask).WaitAsync(cancellationToken);
            await Assert.That(successCount + failedCount).IsEqualTo(MessageCount);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task PooledValueTaskSource_ConcurrentTrySetResult_OnlyFirstWins()
    {
        // When two threads race to complete the same PooledValueTaskSource,
        // only one should succeed (TrySetResult returns true), the other
        // should safely fail (returns false).
        // Important: PooledValueTaskSource is NOT designed for concurrent completion
        // of the SAME instance from different threads. TrySetResult uses a CAS guard
        // for this purpose. We test that the CAS guard works correctly.

        const int Iterations = 200;

        for (int i = 0; i < Iterations; i++)
        {
            // Use a raw PooledValueTaskSource (not pooled) to avoid pool recycling
            var source = new PooledValueTaskSource<int>();
            int result0 = 0;
            int result1 = 0;

            var t1 = Task.Run(() => Volatile.Write(ref result0, source.TrySetResult(1) ? 1 : 0));
            var t2 = Task.Run(() => Volatile.Write(ref result1, source.TrySetResult(2) ? 1 : 0));

            await Task.WhenAll(t1, t2);

            // Exactly one should have succeeded
            int total = Volatile.Read(ref result0) + Volatile.Read(ref result1);
            await Assert.That(total).IsEqualTo(1);
        }
    }
}
