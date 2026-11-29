using System.Collections.Concurrent;
using System.Threading.Channels;
using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Concurrency;

/// <summary>
/// Concurrency tests for consumer subsystem components: ConsumerCoordinator
/// state machine, assignment locking, and position tracking. Tests that
/// concurrent operations on shared consumer state do not corrupt data or
/// deadlock.
/// </summary>
[Repeat(25)]
public class ConsumerConcurrencyTests
{
    [Test]
    public async Task ConcurrentPositionUpdates_NoLostWrites()
    {
        // ConcurrentDictionary position updates from prefetch thread
        // and main thread must not lose writes.

        const int ThreadCount = 4;
        const int UpdatesPerThread = 500;
        var positions = new ConcurrentDictionary<TopicPartition, long>();
        // Use only 2 partitions so threads 0,2 share partition 0 and threads 1,3
        // share partition 1, creating real contention on the same keys.
        TopicPartition[] partitions = Enumerable.Range(0, 2)
            .Select(p => new TopicPartition("test-topic", p))
            .ToArray();

        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(threadIndex => Task.Run(() =>
        {
            TopicPartition tp = partitions[threadIndex % partitions.Length];
            for (int i = 0; i < UpdatesPerThread; i++)
            {
                // Simulate monotonically increasing offset updates
                positions.AddOrUpdate(tp, i, (_, existing) => Math.Max(existing, i));
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // Each partition should have the maximum offset written by any thread sharing it
        foreach (TopicPartition tp in partitions)
        {
            await Assert.That(positions.TryGetValue(tp, out long pos)).IsTrue();
            await Assert.That(pos).IsEqualTo(UpdatesPerThread - 1);
        }
    }

    [Test]
    public async Task ConcurrentAssignAndUnassign_NoCorruption()
    {
        // Verifies the lock-protected assignment pattern used by KafkaConsumer
        // (pattern test, not integration test). Tests that concurrent assign/unassign
        // operations on a shared HashSet<TopicPartition> (protected by lock) do not
        // corrupt state.

        const int Iterations = 200;
        var assignment = new HashSet<TopicPartition>();
        object lockObj = new object();
        TopicPartition[] partitions = Enumerable.Range(0, 8)
            .Select(p => new TopicPartition("test-topic", p))
            .ToArray();

        for (int i = 0; i < Iterations; i++)
        {
            // One thread adds partitions
            var addTask = Task.Run(() =>
            {
                lock (lockObj)
                {
                    foreach (TopicPartition tp in partitions)
                    {
                        assignment.Add(tp);
                    }
                }
            });

            // Another thread removes them
            var removeTask = Task.Run(() =>
            {
                lock (lockObj)
                {
                    foreach (TopicPartition tp in partitions)
                    {
                        assignment.Remove(tp);
                    }
                }
            });

            await Task.WhenAll(addTask, removeTask);

            // After both complete, assignment should be either empty or full
            // depending on which ran last
            int count;
            lock (lockObj)
            {
                count = assignment.Count;
            }

            await Assert.That(count == 0 || count == partitions.Length).IsTrue();
        }
    }

    [Test]
    public async Task PrefetchChannel_ConcurrentWritersAndSingleReader_NoDataLoss()
    {
        // Multiple broker prefetch threads write to a bounded channel;
        // a single consumer poll loop reads from it. No data should be lost.

        const int WriterCount = 4;
        const int ItemsPerWriter = 100;
        var channel = Channel.CreateBounded<int>(new BoundedChannelOptions(10)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        int writtenCount = 0;
        int readCount = 0;

        // Multiple concurrent writers
        Task[] writerTasks = Enumerable.Range(0, WriterCount).Select(async w =>
        {
            for (int i = 0; i < ItemsPerWriter; i++)
            {
                await channel.Writer.WriteAsync(w * ItemsPerWriter + i);
                Interlocked.Increment(ref writtenCount);
            }
        }).ToArray();

        // Single reader runs concurrently with writers — must start before
        // awaiting writers, otherwise the bounded channel fills up and writers
        // block forever (deadlock).
        var readerTask = Task.Run(async () =>
        {
            await foreach (int _ in channel.Reader.ReadAllAsync())
            {
                Interlocked.Increment(ref readCount);
            }
        });

        // Wait for all writers to finish, then signal completion so reader exits
        await Task.WhenAll(writerTasks);
        channel.Writer.Complete();

        await readerTask;

        // Assert against the actual writtenCount for a stronger guarantee
        await Assert.That(readCount).IsEqualTo(Volatile.Read(ref writtenCount));
    }

    [Test]
    public async Task CoordinatorStateMachine_ConcurrentStateTransitions_ProtectedByLock()
    {
        // Verifies the SemaphoreSlim-guarded state machine pattern used by
        // ConsumerCoordinator (pattern test, not integration test). Simulates
        // the coordinator's state machine transitions under concurrent access.
        // The SemaphoreSlim(1,1) must prevent concurrent state transitions.

        const int ThreadCount = 4;
        const int TransitionsPerThread = 100;
        CoordinatorState state = CoordinatorState.Unjoined;
        var stateGuard = new SemaphoreSlim(1, 1);
        int invalidTransitionCount = 0;

        var validTransitions = new Dictionary<CoordinatorState, CoordinatorState[]>
        {
            [CoordinatorState.Unjoined] = [CoordinatorState.Joining],
            [CoordinatorState.Joining] = [CoordinatorState.Stable, CoordinatorState.Unjoined],
            [CoordinatorState.Stable] = [CoordinatorState.Unjoined]
        };

        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(t => Task.Run(async () =>
        {
            for (int i = 0; i < TransitionsPerThread; i++)
            {
                await stateGuard.WaitAsync();
                try
                {
                    CoordinatorState currentState = state;
                    if (validTransitions.TryGetValue(currentState, out CoordinatorState[]? nextStates) && nextStates.Length > 0)
                    {
                        CoordinatorState nextState = nextStates[i % nextStates.Length];
                        state = nextState;
                    }
                    else
                    {
                        Interlocked.Increment(ref invalidTransitionCount);
                    }
                }
                finally
                {
                    stateGuard.Release();
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // No invalid transitions should have occurred
        await Assert.That(invalidTransitionCount).IsEqualTo(0);
        // Final state should be valid
        await Assert.That(Enum.IsDefined(state)).IsTrue();
    }

    [Test]
    public async Task ConcurrentOffsetCommitTracking_ConsistentState()
    {
        // Verifies the SemaphoreSlim-guarded offset commit pattern used by
        // KafkaConsumer's auto-commit and manual CommitAsync paths (pattern test,
        // not integration test). Simulates concurrent offset tracking between
        // auto-commit background task and manual CommitAsync calls. The _committed
        // dictionary must remain consistent.

        const int ThreadCount = 4;
        const int CommitsPerThread = 200;
        var committed = new Dictionary<TopicPartition, long>();
        var commitLock = new SemaphoreSlim(1, 1);
        TopicPartition[] partitions = Enumerable.Range(0, 4)
            .Select(p => new TopicPartition("test-topic", p))
            .ToArray();

        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(threadIndex => Task.Run(async () =>
        {
            TopicPartition tp = partitions[threadIndex];
            for (int i = 0; i < CommitsPerThread; i++)
            {
                await commitLock.WaitAsync();
                try
                {
                    // Simulate: only advance offset, never go backwards
                    if (!committed.TryGetValue(tp, out long current) || i > current)
                    {
                        committed[tp] = i;
                    }
                }
                finally
                {
                    commitLock.Release();
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // Each partition should have committed to its maximum offset
        for (int p = 0; p < partitions.Length; p++)
        {
            await Assert.That(committed.ContainsKey(partitions[p])).IsTrue();
            await Assert.That(committed[partitions[p]]).IsEqualTo(CommitsPerThread - 1);
        }
    }

    [Test]
    public async Task ConcurrentSeekAndPosition_ThreadSafe()
    {
        // Seek updates _positions and _fetchPositions via ConcurrentDictionary.
        // Concurrent seeks from different threads must not corrupt the dictionaries.

        const int ThreadCount = 8;
        const int SeeksPerThread = 200;
        var positions = new ConcurrentDictionary<TopicPartition, long>();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long>();
        TopicPartition[] partitions = Enumerable.Range(0, 4)
            .Select(p => new TopicPartition("test-topic", p))
            .ToArray();

        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(threadIndex => Task.Run(() =>
        {
            for (int i = 0; i < SeeksPerThread; i++)
            {
                TopicPartition tp = partitions[threadIndex % partitions.Length];
                long offset = (long)(threadIndex * SeeksPerThread + i);

                // Simulate Seek() operation
                positions[tp] = offset;
                fetchPositions[tp] = offset;
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // All partitions should have valid positions
        foreach (TopicPartition tp in partitions)
        {
            await Assert.That(positions.ContainsKey(tp)).IsTrue();
            await Assert.That(fetchPositions.ContainsKey(tp)).IsTrue();
            // positions[tp] and fetchPositions[tp] may differ due to an intentional benign race:
            // KafkaConsumer writes to _positions and _fetchPositions in sequence, not atomically,
            // so concurrent reads can observe different values (documented in KafkaConsumer.cs)
            await Assert.That(positions[tp]).IsGreaterThanOrEqualTo(0);
            await Assert.That(fetchPositions[tp]).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task DisposeWhileConsuming_NoDeadlock()
    {
        // Simulates the pattern where DisposeAsync races with an active
        // ConsumeAsync loop (via channel drain). Must not deadlock.

        var channel = Channel.CreateBounded<int>(new BoundedChannelOptions(100)
        {
            SingleReader = true,
            SingleWriter = false
        });

        bool disposed = false;
        int consumedCount = 0;
        var consumedAtLeastOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        // Pre-fill the channel so the reader has data immediately, regardless of
        // whether the writer task has been scheduled yet. This eliminates the
        // dependency on thread pool scheduling order that caused timeouts on CI.
        channel.Writer.TryWrite(0);

        var writerTask = Task.Run(async () =>
        {
            int i = 1;
            while (!Volatile.Read(ref disposed))
            {
                try
                {
                    await channel.Writer.WriteAsync(i++, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }
            }
        });

        // Reader task uses TryRead + ReadAsync matching the real consumer pattern
        // (not ReadAllAsync, whose inner TryRead loop doesn't check cancellation)
        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    if (channel.Reader.TryRead(out _))
                    {
                        Interlocked.Increment(ref consumedCount);
                        consumedAtLeastOne.TrySetResult();
                    }
                    else
                    {
                        await channel.Reader.ReadAsync(cts.Token);
                        Interlocked.Increment(ref consumedCount);
                        consumedAtLeastOne.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected during disposal
            }
            catch (ChannelClosedException)
            {
                // Expected when channel is completed during disposal
            }
        });

        // Wait for the consumer to process at least one message, then "dispose".
        // try/finally ensures cleanup always runs — without it, a WaitAsync timeout
        // leaves zombie writer/reader tasks that leak thread pool threads.
        try
        {
            await consumedAtLeastOne.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Volatile.Write(ref disposed, true);
            cts.Cancel();
            channel.Writer.TryComplete();
        }

        // Must complete within timeout (no deadlock)
        await Task.WhenAll(writerTask, readerTask).WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(consumedCount).IsGreaterThan(0);
    }
}
