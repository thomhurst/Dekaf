using System.Buffers;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

public class BatchArrayReuseQueueTests
{
    private static PooledValueTaskSource<RecordMetadata>[] CreateTestArray()
    {
        return ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(16);
    }

    [Test]
    public async Task Enqueue_BelowCapacity_ThenDequeue_ReturnsArray()
    {
        var queue = new BatchArrayReuseQueue(maxSize: 4);
        PooledValueTaskSource<RecordMetadata>[] array = CreateTestArray();

        queue.EnqueueOrReturn(array);

        bool success = queue.TryDequeue(out PooledValueTaskSource<RecordMetadata>[]? reusable);

        await Assert.That(success).IsTrue();
        await Assert.That(reusable).IsSameReferenceAs(array);
    }

    [Test]
    public async Task Enqueue_AtCapacity_FallsBackToArrayPool()
    {
        var queue = new BatchArrayReuseQueue(maxSize: 2);

        // Fill the queue to capacity.
        queue.EnqueueOrReturn(CreateTestArray());
        queue.EnqueueOrReturn(CreateTestArray());

        // This one should be returned to ArrayPool because the queue is full.
        queue.EnqueueOrReturn(CreateTestArray());

        bool success1 = queue.TryDequeue(out _);
        bool success2 = queue.TryDequeue(out _);
        bool success3 = queue.TryDequeue(out _);

        await Assert.That(success1).IsTrue();
        await Assert.That(success2).IsTrue();
        await Assert.That(success3).IsFalse();
    }

    [Test]
    public async Task Dequeue_OnEmptyQueue_ReturnsFalse()
    {
        var queue = new BatchArrayReuseQueue(maxSize: 4);

        bool success = queue.TryDequeue(out _);

        await Assert.That(success).IsFalse();
    }

    [Test]
    public async Task ConcurrentEnqueueDequeue_NoDataLoss()
    {
        const int MaxSize = 64;
        const int OperationsPerThread = 1000;
        const int ThreadCount = 4;
        var queue = new BatchArrayReuseQueue(maxSize: MaxSize);
        int enqueueCount = 0;
        int dequeueCount = 0;

        var tasks = new Task[ThreadCount * 2];

        // Producer threads
        for (int i = 0; i < ThreadCount; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                for (int j = 0; j < OperationsPerThread; j++)
                {
                    queue.EnqueueOrReturn(CreateTestArray());
                    Interlocked.Increment(ref enqueueCount);
                }
            });
        }

        // Consumer threads
        for (int i = 0; i < ThreadCount; i++)
        {
            tasks[ThreadCount + i] = Task.Run(() =>
            {
                for (int j = 0; j < OperationsPerThread; j++)
                {
                    if (queue.TryDequeue(out _))
                    {
                        Interlocked.Increment(ref dequeueCount);
                    }
                }
            });
        }

        await Task.WhenAll(tasks);

        // Drain any remaining items
        while (queue.TryDequeue(out _))
        {
            Interlocked.Increment(ref dequeueCount);
        }

        // Total enqueued items should equal dequeued + those that went to ArrayPool fallback
        // We can't know the exact split, but dequeueCount should be <= enqueueCount
        // and the queue should be empty at the end
        await Assert.That(dequeueCount).IsGreaterThan(0);
        await Assert.That(dequeueCount).IsLessThanOrEqualTo(enqueueCount);
        await Assert.That(queue.TryDequeue(out _)).IsFalse();
    }

    [Test]
    public async Task Enqueue_ThenDequeue_MultipleTimes_WorksCorrectly()
    {
        var queue = new BatchArrayReuseQueue(maxSize: 2);

        // First cycle
        PooledValueTaskSource<RecordMetadata>[] array1 = CreateTestArray();
        queue.EnqueueOrReturn(array1);
        bool success1 = queue.TryDequeue(out PooledValueTaskSource<RecordMetadata>[]? reusable1);

        await Assert.That(success1).IsTrue();
        await Assert.That(reusable1).IsSameReferenceAs(array1);

        // Second cycle - queue should accept new items after draining
        PooledValueTaskSource<RecordMetadata>[] array2 = CreateTestArray();
        queue.EnqueueOrReturn(array2);
        bool success2 = queue.TryDequeue(out PooledValueTaskSource<RecordMetadata>[]? reusable2);

        await Assert.That(success2).IsTrue();
        await Assert.That(reusable2).IsSameReferenceAs(array2);
    }

    [Test]
    public async Task Clear_EmptiesQueue()
    {
        var queue = new BatchArrayReuseQueue(maxSize: 2);
        queue.EnqueueOrReturn(CreateTestArray());
        queue.EnqueueOrReturn(CreateTestArray());

        queue.Clear();

        await Assert.That(queue.TryDequeue(out _)).IsFalse();
    }
}
