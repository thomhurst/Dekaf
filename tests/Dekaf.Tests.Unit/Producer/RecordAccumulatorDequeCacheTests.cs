using System.Reflection;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

public class RecordAccumulatorDequeCacheTests
{
    private static readonly MethodInfo s_getOrCreateDequeMethod = typeof(RecordAccumulator).GetMethod(
        "GetOrCreateDeque",
        BindingFlags.NonPublic | BindingFlags.Instance,
        [typeof(string), typeof(int)])!;
    private static readonly FieldInfo s_threadCacheField = typeof(RecordAccumulator).GetField(
        "s_threadPartitionDequeCache",
        BindingFlags.NonPublic | BindingFlags.Static)!;

    [Test]
    [Timeout(30_000)]
    public async Task GetOrCreateDeque_ConcurrentCollidingPartitions_ReturnCorrectDeques(
        CancellationToken cancellationToken)
    {
        await using RecordAccumulator accumulator = CreateAccumulator();
        using var start = new ManualResetEventSlim();
        int collidingPartition = FindCollidingPartition("orders", 0, "orders");
        object? partition0Deque = null;
        object? collidingDeque = null;

        Thread partition0Thread = StartLookupThread(
            accumulator,
            partition: 0,
            start,
            deque => partition0Deque = deque);
        Thread collidingThread = StartLookupThread(
            accumulator,
            partition: collidingPartition,
            start,
            deque => collidingDeque = deque);

        start.Set();
        JoinThread(partition0Thread, cancellationToken);
        JoinThread(collidingThread, cancellationToken);

        await Assert.That(partition0Deque).IsNotNull();
        await Assert.That(collidingDeque).IsNotNull();
        await Assert.That(partition0Deque).IsNotSameReferenceAs(collidingDeque);
        await Assert.That(GetPartition(partition0Deque!)).IsEqualTo(0);
        await Assert.That(GetPartition(collidingDeque!)).IsEqualTo(collidingPartition);
    }

    [Test]
    [Timeout(30_000)]
    public async Task GetOrCreateDeque_ReusedWorkerCachesNewLiveOwner(CancellationToken cancellationToken)
    {
        await using RecordAccumulator firstAccumulator = CreateAccumulator();
        await using RecordAccumulator secondAccumulator = CreateAccumulator();
        bool firstCached = false;
        bool secondCached = false;

        var thread = new Thread(() =>
        {
            object first = GetOrCreateDeque(firstAccumulator, "orders", partition: 0);
            object second = GetOrCreateDeque(
                secondAccumulator,
                "orders",
                FindCollidingPartition("orders", 0, "orders"));
            firstCached = IsCachedForCurrentThread(first);
            secondCached = IsCachedForCurrentThread(second);
        })
        {
            IsBackground = true
        };
        thread.Start();
        JoinThread(thread, cancellationToken);

        await Assert.That(firstCached).IsTrue();
        await Assert.That(secondCached).IsTrue();
    }

    [Test]
    public async Task GetDequeCacheIndex_ConsecutivePartitionsOfOneTopic_UseDistinctSlots()
    {
        var slots = new HashSet<int>();
        for (int partition = 0; partition < 64; partition++)
        {
            slots.Add(RecordAccumulator.GetDequeCacheIndex("orders", partition));
        }

        await Assert.That(slots.Count).IsEqualTo(64);
    }

    [Test]
    public async Task GetDequeCacheIndex_SamePartitionOfDifferentTopics_UsesDifferentSlots()
    {
        // Every topic numbers its partitions from 0, so partition-only indexing made a
        // multi-topic producer evict its own entries on every message.
        string[] topics = ["orders", "payments", "shipments", "invoices"];
        var slots = new HashSet<int>();
        foreach (string topic in topics)
        {
            slots.Add(RecordAccumulator.GetDequeCacheIndex(topic, 0));
        }

        await Assert.That(slots.Count).IsEqualTo(topics.Length);
    }

    [Test]
    public async Task GetDequeCacheIndex_EqualTopicStringsThatAreDifferentInstances_ShareASlot()
    {
        string topic = "orders";
        string copy = new(topic.AsSpan());

        await Assert.That(copy).IsNotSameReferenceAs(topic);
        await Assert.That(RecordAccumulator.GetDequeCacheIndex(copy, 7))
            .IsEqualTo(RecordAccumulator.GetDequeCacheIndex(topic, 7));
    }

    [Test]
    public async Task GetOrCreateDeque_ManyPartitionsAcrossTopics_KeepsEveryEntryInTheDirectCache()
    {
        await using RecordAccumulator accumulator = CreateAccumulator();
        object first = GetOrCreateDeque(accumulator, "orders", 0);

        // Partition 0 of another topic used to share slot 0 with "orders"-0 and evict it.
        object other = GetOrCreateDeque(accumulator, "payments", 0);

        await Assert.That(GetDirectCacheEntry(accumulator, "orders", 0)).IsSameReferenceAs(first);
        await Assert.That(GetDirectCacheEntry(accumulator, "payments", 0)).IsSameReferenceAs(other);
    }

    [Test]
    public async Task GetOrCreateDeque_SamePartitionAcrossTopics_ReturnsTopicSpecificDeque()
    {
        await using RecordAccumulator accumulator = CreateAccumulator();

        object orders = GetOrCreateDeque(accumulator, "orders", partition: 3);
        object payments = GetOrCreateDeque(accumulator, "payments", partition: 3);
        object ordersAgain = GetOrCreateDeque(accumulator, "orders", partition: 3);

        await Assert.That(ordersAgain).IsSameReferenceAs(orders);
        await Assert.That(payments).IsNotSameReferenceAs(orders);
        await Assert.That(GetTopic(orders)).IsEqualTo("orders");
        await Assert.That(GetTopic(payments)).IsEqualTo("payments");
    }

    [Test]
    public async Task GetOrCreateDeque_AlternatingAccumulators_PreservesInstanceOwnership()
    {
        await using RecordAccumulator firstAccumulator = CreateAccumulator();
        await using RecordAccumulator secondAccumulator = CreateAccumulator();

        object first = GetOrCreateDeque(firstAccumulator, "orders", partition: 5);
        object second = GetOrCreateDeque(secondAccumulator, "orders", partition: 5);
        object firstAgain = GetOrCreateDeque(firstAccumulator, "orders", partition: 5);
        object secondAgain = GetOrCreateDeque(secondAccumulator, "orders", partition: 5);

        await Assert.That(firstAgain).IsSameReferenceAs(first);
        await Assert.That(secondAgain).IsSameReferenceAs(second);
        await Assert.That(first).IsNotSameReferenceAs(second);
    }

    [Test]
    public async Task IdleSweep_RetiresDrainedPartitionsAndInvalidatesBothCaches()
    {
        await using RecordAccumulator accumulator = CreateAccumulator();
        int collidingPartition = FindCollidingPartition("orders", 0, "payments");
        object first = GetOrCreateDeque(accumulator, "orders", 0);
        object colliding = GetOrCreateDeque(accumulator, "payments", collidingPartition);

        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await Assert.That(GetOrCreateDeque(accumulator, "orders", 0)).IsSameReferenceAs(first);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);

        await Assert.That(GetOrCreateDeque(accumulator, "orders", 0)).IsNotSameReferenceAs(first);
        await Assert.That(GetOrCreateDeque(accumulator, "payments", collidingPartition))
            .IsNotSameReferenceAs(colliding);
    }

    [Test]
    public async Task IdleSweep_PreservesInFlightRetryMuteAndPendingAppendOwners()
    {
        await using RecordAccumulator accumulator = CreateAccumulator();
        const string Topic = "orders";
        var partition = new TopicPartition(Topic, 0);
        object original = GetOrCreateDeque(accumulator, Topic, 0);
        await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic);
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(partition, out ReadyBatch? batch)).IsTrue();

        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await Assert.That(GetOrCreateDeque(accumulator, Topic, 0)).IsSameReferenceAs(original);
        accumulator.Reenqueue(batch!, 0);
        await Assert.That(accumulator.TryDrainBatch(partition, out ReadyBatch? retry)).IsTrue();
        await Assert.That(retry).IsSameReferenceAs(batch);
        accumulator.MutePartition(partition);
        batch!.CompleteSend(0, DateTimeOffset.UtcNow);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReleaseBatchMemory(batch);
        accumulator.ReturnReadyBatch(batch);

        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await Assert.That(accumulator.IsMuted(partition)).IsTrue();
        accumulator.IncrementSlowPathAppendCount(Topic, 0);
        accumulator.UnmutePartition(partition);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await Assert.That(GetOrCreateDeque(accumulator, Topic, 0)).IsSameReferenceAs(original);
        accumulator.DecrementSlowPathAppendCount(Topic, 0);

        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await accumulator.SweepIdlePartitionDequesAsync(CancellationToken.None);
        await Assert.That(GetOrCreateDeque(accumulator, Topic, 0)).IsNotSameReferenceAs(original);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    public async Task IdleSweep_AppendHoldingRetiredDequePublishesToReplacement(
        bool fromSpans, CancellationToken cancellationToken)
    {
        await using RecordAccumulator accumulator = CreateAccumulator();
        const string Topic = "orders";
        var rented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        accumulator.AfterRentBatchForTest = () =>
        {
            rented.TrySetResult();
            resume.Wait(cancellationToken);
        };

        Task<bool> append = Task.Run(async () => fromSpans
            ? await accumulator.AppendFromSpansAsync(Topic, 0, 0, default, true, default, true,
                null, 0, null, cancellationToken)
            : await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic), cancellationToken);
        try
        {
            // With broker admission disabled the appender holds a rented batch and a deque
            // reference, but has not installed the batch or taken a partition admission slot.
            await rented.Task.WaitAsync(cancellationToken);
            await accumulator.SweepIdlePartitionDequesAsync(cancellationToken);
            await accumulator.SweepIdlePartitionDequesAsync(cancellationToken);
            await Assert.That(accumulator.PartitionDequeCountForTest).IsZero();
        }
        finally
        {
            resume.Set();
        }

        await Assert.That(await append).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch)).IsTrue();
        batch!.CompleteSend(0, DateTimeOffset.UtcNow);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReleaseBatchMemory(batch);
        accumulator.ReturnReadyBatch(batch);
    }

    private static RecordAccumulator CreateAccumulator()
    {
        return new(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_048_576,
            LingerMs = 0
        });
    }

    private static Thread StartLookupThread(
        RecordAccumulator accumulator,
        int partition,
        ManualResetEventSlim start,
        Action<object> setResult)
    {
        var thread = new Thread(() =>
        {
            start.Wait();
            object? deque = null;
            for (int i = 0; i < 1_000; i++)
            {
                deque = GetOrCreateDeque(accumulator, "orders", partition);
            }

            setResult(deque!);
        })
        {
            IsBackground = true
        };
        thread.Start();
        return thread;
    }

    private static int FindCollidingPartition(string topic, int partition, string collidingTopic)
    {
        int slot = RecordAccumulator.GetDequeCacheIndex(topic, partition);
        for (int candidate = 0; ; candidate++)
        {
            if ((candidate != partition || collidingTopic != topic)
                && RecordAccumulator.GetDequeCacheIndex(collidingTopic, candidate) == slot)
            {
                return candidate;
            }
        }
    }

    private static object? GetDirectCacheEntry(RecordAccumulator accumulator, string topic, int partition)
    {
        var cache = (Array)typeof(RecordAccumulator)
            .GetField("_partitionDequeCache", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(accumulator)!;
        return cache.GetValue(RecordAccumulator.GetDequeCacheIndex(topic, partition));
    }

    private static object GetOrCreateDeque(RecordAccumulator accumulator, string topic, int partition)
    {
        return s_getOrCreateDequeMethod.Invoke(accumulator, [topic, partition])!;
    }

    private static void JoinThread(Thread thread, CancellationToken cancellationToken)
    {
        while (!thread.Join(millisecondsTimeout: 50))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static int GetPartition(object deque)
    {
        return (int)deque.GetType().GetField("Partition")!.GetValue(deque)!;
    }

    private static string GetTopic(object deque)
    {
        return (string)deque.GetType().GetField("Topic")!.GetValue(deque)!;
    }

    private static bool IsCachedForCurrentThread(object deque)
    {
        var cache = (Array?)s_threadCacheField.GetValue(null);
        if (cache is null)
        {
            return false;
        }

        for (int i = 0; i < cache.Length; i++)
        {
            object? weakEntry = cache.GetValue(i);
            if (weakEntry is null)
            {
                continue;
            }

            object?[] arguments = [null];
            bool found = (bool)weakEntry.GetType().GetMethod("TryGetTarget")!.Invoke(weakEntry, arguments)!;
            if (found && ReferenceEquals(arguments[0], deque))
            {
                return true;
            }
        }

        return false;
    }
}
