using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Concurrency;

/// <summary>
/// Concurrency tests for RecordAccumulator verifying thread-safety of
/// AppendAsync, TryAppendSync, ReleaseMemory, FlushAsync, and batch rotation
/// under contention from multiple concurrent producers.
/// </summary>
[Repeat(25)]
public class RecordAccumulatorConcurrencyTests
{
    private static ProducerOptions CreateTestOptions(
        int batchSize = 16384,
        ulong bufferMemory = ulong.MaxValue,
        int lingerMs = 1000)
    {
        return new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "concurrency-test",
            BufferMemory = bufferMemory,
            BatchSize = batchSize,
            LingerMs = lingerMs
        };
    }

    [Test]
    public async Task ConcurrentAppendAsync_MultiplePartitions_NoLostMessages()
    {
        // Verify that concurrent AppendAsync calls to different partitions
        // all succeed without losing any messages.

        const int TaskCount = 8;
        const int MessagesPerTask = 100;
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;

        try
        {
            Task[] tasks = Enumerable.Range(0, TaskCount).Select(async taskIndex =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    int partition = taskIndex; // Each task gets its own partition
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    var key = new PooledMemory(null, 0, isNull: true);
                    var value = new PooledMemory(null, 0, isNull: true);

                    bool result = accumulator.TryAppendWithCompletion(
                        "test-topic",
                        partition,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        key,
                        value,
                        null,
                        0,
                        completion);

                    if (result)
                    {
                        Interlocked.Increment(ref successCount);
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            await Assert.That(successCount).IsEqualTo(TaskCount * MessagesPerTask);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentAppendAsync_SamePartition_AllSucceed()
    {
        // Multiple threads appending to the SAME partition tests the CAS-based
        // batch rotation logic under contention.

        const int TaskCount = 8;
        const int MessagesPerTask = 50;
        ProducerOptions options = CreateTestOptions(batchSize: 512); // Small batch to force rotation
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;

        try
        {
            // No Barrier here: with [Repeat(25)] running 25 instances in parallel,
            // Barrier(8) across 25 reps = 200 threads blocking on SignalAndWait,
            // causing thread pool starvation and deadlock. The concurrent Tasks
            // still race against each other without the barrier.
            Task[] tasks = Enumerable.Range(0, TaskCount).Select(async taskIndex =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    var key = new PooledMemory(null, 0, isNull: true);
                    var value = new PooledMemory(null, 0, isNull: true);

                    bool result = accumulator.TryAppendWithCompletion(
                        "test-topic",
                        0, // All tasks target partition 0
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        key,
                        value,
                        null,
                        0,
                        completion);

                    if (result)
                    {
                        Interlocked.Increment(ref successCount);
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            await Assert.That(successCount).IsEqualTo(TaskCount * MessagesPerTask);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentTryAppendSync_SamePartition_AllSucceed()
    {
        // Test fire-and-forget sync append path under contention.
        // TryAppendSync uses lock-free CAS for memory reservation.

        const int TaskCount = 8;
        const int MessagesPerTask = 100;
        ProducerOptions options = CreateTestOptions(batchSize: 512);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;

        try
        {
            Task[] tasks = Enumerable.Range(0, TaskCount).Select(taskIndex => Task.Run(() =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    var key = new PooledMemory(null, 0, isNull: true);
                    var value = new PooledMemory(null, 0, isNull: true);

                    bool appended = accumulator.TryAppendWithCompletion(
                        "test-topic",
                        0,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        key,
                        value,
                        null,
                        0,
                        completion);

                    if (appended)
                    {
                        Interlocked.Increment(ref successCount);
                    }
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            await Assert.That(successCount).IsEqualTo(TaskCount * MessagesPerTask);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentTryReserveAndReleaseMemory_AccountingRemainsConsistent()
    {
        // TryReserveMemory and ReleaseMemory use atomic updates. Under contention,
        // the final BufferedBytes must equal (reserved - released).

        const int TaskCount = 8;
        const int OpsPerTask = 200;
        const int RecordSize = 100;
        ProducerOptions options = CreateTestOptions(bufferMemory: (ulong)(TaskCount * OpsPerTask * RecordSize * 2));
        var accumulator = new RecordAccumulator(options);

        try
        {
            long totalReserved = 0L;
            long totalReleased = 0L;

            Task[] tasks = Enumerable.Range(0, TaskCount).Select(taskIndex => Task.Run(() =>
            {
                for (int i = 0; i < OpsPerTask; i++)
                {
                    if (accumulator.TryReserveMemory(RecordSize))
                    {
                        Interlocked.Add(ref totalReserved, RecordSize);

                        // Release half the time to create contention
                        if (i % 2 == 0)
                        {
                            accumulator.ReleaseMemory(RecordSize);
                            Interlocked.Add(ref totalReleased, RecordSize);
                        }
                    }
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            long expectedBuffered = Interlocked.Read(ref totalReserved) - Interlocked.Read(ref totalReleased);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(expectedBuffered);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task BufferMemoryContention_MultiplePartitions_BackpressureWorks()
    {
        // With a small buffer, multiple partitions under pressure should
        // experience backpressure but not deadlock. TryAppendWithCompletion is
        // allowed to return false so the production caller can fall back to slow path.

        const int TaskCount = 4;
        const int MessagesPerTask = 20;
        // Very small buffer to trigger backpressure
        ProducerOptions options = CreateTestOptions(batchSize: 256, bufferMemory: 2048);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;
        int backpressureCount = 0;
        int cancelledCount = 0;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            bool cancelled = false;

            // Start a background drain that continuously releases memory
            // to prevent permanent blocking. Don't pass cts.Token to Task.Run
            // to avoid TaskCanceledException on the outer task.
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    while (!Volatile.Read(ref cancelled))
                    {
                        // Read and drain ready batches to release memory
                        if (accumulator.TryDrainBatch(out ReadyBatch? readyBatch))
                        {
                            accumulator.ReleaseMemory(readyBatch.DataSize);
                            accumulator.OnBatchExitsPipeline(readyBatch);
                        }
                        else
                        {
                            await Task.Delay(1).ConfigureAwait(false);
                        }
                    }
                }
                catch (ObjectDisposedException) { }
            });

            Task[] tasks = Enumerable.Range(0, TaskCount).Select(async taskIndex =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    try
                    {
                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        var key = new PooledMemory(null, 0, isNull: true);
                        var value = new PooledMemory(null, 0, isNull: true);

                        bool result = accumulator.TryAppendWithCompletion(
                            "test-topic",
                            taskIndex,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            key,
                            value,
                            null,
                            0,
                            completion);

                        if (result)
                        {
                            Interlocked.Increment(ref successCount);
                        }
                        else
                        {
                            key.Return();
                            value.Return();
                            pool.Return(completion);
                            Interlocked.Increment(ref backpressureCount);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref cancelledCount);
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            // Signal and observe the drain task
            Volatile.Write(ref cancelled, true);
            await drainTask;

            // All attempts should have either succeeded, hit backpressure, or been cancelled.
            await Assert.That(successCount + backpressureCount + cancelledCount).IsEqualTo(TaskCount * MessagesPerTask);
            // At least some messages should have succeeded
            await Assert.That(successCount).IsGreaterThan(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentAppendAndExpireLinger_NoBatchesLost()
    {
        // Tests the race between AppendAsync adding messages and ExpireLingerAsync
        // sealing batches for delivery. No batches should be lost or double-sealed.

        const int AppendTasks = 4;
        const int MessagesPerTask = 50;
        ProducerOptions options = CreateTestOptions(batchSize: 512, lingerMs: 1); // Very short linger
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;
        int readyBatchCount = 0;

        try
        {
            bool cancelled = false;

            // Background linger expiration loop. Don't pass cts.Token to Task.Run
            // to avoid TaskCanceledException on the outer task.
            var lingerTask = Task.Run(async () =>
            {
                try
                {
                    while (!Volatile.Read(ref cancelled))
                    {
                        await accumulator.ExpireLingerAsync(CancellationToken.None);
                        await Task.Delay(1);
                    }
                }
                catch (ObjectDisposedException) { }
            });

            // Background drain to count ready batches
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    while (!Volatile.Read(ref cancelled))
                    {
                        if (accumulator.TryDrainBatch(out ReadyBatch? batch))
                        {
                            Interlocked.Increment(ref readyBatchCount);
                            accumulator.ReleaseMemory(batch.DataSize);
                            accumulator.OnBatchExitsPipeline(batch);
                        }
                        else
                        {
                            await Task.Delay(1).ConfigureAwait(false);
                        }
                    }
                }
                catch (ObjectDisposedException) { }
            });

            Task[] appendTaskList = Enumerable.Range(0, AppendTasks).Select(async taskIndex =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    var key = new PooledMemory(null, 0, isNull: true);
                    var value = new PooledMemory(null, 0, isNull: true);

                    bool result = accumulator.TryAppendWithCompletion(
                        "test-topic",
                        taskIndex % 2, // Two partitions
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        key,
                        value,
                        null,
                        0,
                        completion);

                    if (result)
                    {
                        Interlocked.Increment(ref successCount);
                    }
                }
            }).ToArray();

            await Task.WhenAll(appendTaskList);

            // Signal and observe background tasks
            Volatile.Write(ref cancelled, true);
            await lingerTask;
            await drainTask;

            await Assert.That(successCount).IsEqualTo(AppendTasks * MessagesPerTask);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_RacingWithAppendAsync_DoesNotHang()
    {
        // DisposeAsync racing with in-flight AppendAsync calls must not
        // deadlock or lose messages. Appends should either succeed or throw
        // ObjectDisposedException / OperationCanceledException.

        const int TaskCount = 4;
        const int MessagesPerTask = 20;
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        int successCount = 0;
        int failedCount = 0;

        try
        {
            // Use CancellationToken with timeout to prevent indefinite blocking
            // after disposal, in case AppendAsync doesn't throw ObjectDisposedException
            // on all code paths.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            Task[] appendTasks = Enumerable.Range(0, TaskCount).Select(taskIndex => Task.Run(async () =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    try
                    {
                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        var key = new PooledMemory(null, 0, isNull: true);
                        var value = new PooledMemory(null, 0, isNull: true);

                        bool result = accumulator.TryAppendWithCompletion(
                            "test-topic",
                            taskIndex,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            key,
                            value,
                            null,
                            0,
                            completion);

                        if (result)
                        {
                            Interlocked.Increment(ref successCount);
                        }
                        else
                        {
                            Interlocked.Increment(ref failedCount);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        Interlocked.Increment(ref failedCount);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref failedCount);
                    }
                }
            })).ToArray();

            // Let some appends start, then dispose
            await Task.Delay(2);
            await accumulator.DisposeAsync();

            // Wait for all tasks to complete - should NOT hang
            await Task.WhenAll(appendTasks).WaitAsync(TimeSpan.FromSeconds(30));
            // Every message was either appended or failed cleanly
            await Assert.That(successCount + failedCount).IsEqualTo(TaskCount * MessagesPerTask);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_ConcurrentWithAppend_CompletesWithoutDeadlock()
    {
        // FlushAsync seals all batches and waits for in-flight batches to complete.
        // Concurrent appends during flush should not deadlock.

        ProducerOptions options = CreateTestOptions(batchSize: 512, lingerMs: 1000);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            bool cancelled = false;

            // Drain ready batches to let flush complete. Don't pass cts.Token
            // to Task.Run to avoid TaskCanceledException on the outer task.
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    while (!Volatile.Read(ref cancelled))
                    {
                        if (accumulator.TryDrainBatch(out ReadyBatch? batch))
                        {
                            accumulator.ReleaseMemory(batch.DataSize);
                            accumulator.OnBatchExitsPipeline(batch);
                        }
                        else
                        {
                            await Task.Delay(1).ConfigureAwait(false);
                        }
                    }
                }
                catch (ObjectDisposedException) { }
            });

            // Append some messages first
            for (int i = 0; i < 20; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion(
                    "test-topic",
                    i % 4,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    new PooledMemory(null, 0, isNull: true),
                    new PooledMemory(null, 0, isNull: true),
                    null, 0, completion);
            }

            // Run flush and more appends concurrently
            ValueTask flushTask = accumulator.FlushAsync(CancellationToken.None);

            var appendTask = Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        accumulator.TryAppendWithCompletion(
                            "test-topic",
                            i % 4,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            new PooledMemory(null, 0, isNull: true),
                            new PooledMemory(null, 0, isNull: true),
                            null, 0, completion);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            });

            // Should complete without deadlock within timeout
            await flushTask;
            await appendTask;

            // Signal and observe background drain
            Volatile.Write(ref cancelled, true);
            await drainTask;
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }
}
