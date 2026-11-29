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
        object? partition0Deque = null;
        object? partition16Deque = null;

        Thread partition0Thread = StartLookupThread(
            accumulator,
            partition: 0,
            start,
            deque => partition0Deque = deque);
        Thread partition16Thread = StartLookupThread(
            accumulator,
            partition: 16,
            start,
            deque => partition16Deque = deque);

        start.Set();
        JoinThread(partition0Thread, cancellationToken);
        JoinThread(partition16Thread, cancellationToken);

        await Assert.That(partition0Deque).IsNotNull();
        await Assert.That(partition16Deque).IsNotNull();
        await Assert.That(partition0Deque).IsNotSameReferenceAs(partition16Deque);
        await Assert.That(GetPartition(partition0Deque!)).IsEqualTo(0);
        await Assert.That(GetPartition(partition16Deque!)).IsEqualTo(16);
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
            object second = GetOrCreateDeque(secondAccumulator, "orders", partition: 16);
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
