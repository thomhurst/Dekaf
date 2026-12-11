using System.Diagnostics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class KafkaConsumerPrefetchMemorySignalTests
{
    [Test]
    public async Task BudgetGrowth_RatchetsRecordWrapperPools()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            QueuedMinMessages = 2
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        ((IBudgetedInstance)consumer).OnBudgetChanged(512UL * 1024 * 1024);
        int expected = PoolSizing.ForConsumerRecordWrappers(512L * 1024 * 1024);

        await Assert.That(RecordBatch.MaxPoolSizeValue).IsGreaterThanOrEqualTo(expected);
        await Assert.That(LazyRecordList.MaxPoolSizeValue).IsGreaterThanOrEqualTo(expected);
    }

    [Test]
    public async Task ProcessingComplete_DrainsMemoryPressureOnConsumerThread()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableAdaptiveFetchSizing = true,
            AdaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
            {
                InitialPartitionFetchBytes = 4_000_000,
                InitialFetchMaxBytes = 100_000_000,
                StableWindowCount = 1
            }
        };
        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        AdaptiveFetchSizer sizer = GetPrivateField<AdaptiveFetchSizer>(consumer, "_adaptiveFetchSizer");
        SetPrivateField(consumer, "_adaptiveFetchMemoryPressureSignals", 1);

        GetReportAdaptiveProcessingComplete().Invoke(consumer, [TimeSpan.Zero]);

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsLessThan(4_000_000);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsLessThan(100_000_000);
        await Assert.That(GetPrivateField<int>(consumer, "_adaptiveFetchMemoryPressureSignals")).IsEqualTo(0);
    }

    [Test]
    public async Task FastProcessing_DoesNotEraseSustainedMemoryPressure()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableAdaptiveFetchSizing = true,
            AdaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
            {
                InitialPartitionFetchBytes = 4_000_000,
                InitialFetchMaxBytes = 100_000_000,
                StableWindowCount = 3
            }
        };
        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        AdaptiveFetchSizer sizer = GetPrivateField<AdaptiveFetchSizer>(consumer, "_adaptiveFetchSizer");

        for (int i = 0; i < 3; i++)
        {
            SetFetchTiming(sizer, TimeSpan.FromSeconds(1));
            SetPrivateField(consumer, "_adaptiveFetchMemoryPressureSignals", 1);
            GetReportAdaptiveProcessingComplete().Invoke(consumer, [TimeSpan.FromMilliseconds(1)]);
        }

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsLessThan(4_000_000);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsLessThan(100_000_000);
    }

    [Test]
    public async Task FastProcessing_WithMemoryPressure_DoesNotGrowFetches()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableAdaptiveFetchSizing = true,
            AdaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
            {
                InitialPartitionFetchBytes = 4_000_000,
                InitialFetchMaxBytes = 100_000_000,
                StableWindowCount = 1
            }
        };
        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        AdaptiveFetchSizer sizer = GetPrivateField<AdaptiveFetchSizer>(consumer, "_adaptiveFetchSizer");
        SetFetchTiming(sizer, TimeSpan.FromSeconds(1));
        SetPrivateField(consumer, "_adaptiveFetchMemoryPressureSignals", 1);

        GetReportAdaptiveProcessingComplete().Invoke(consumer, [TimeSpan.FromMilliseconds(1)]);

        await Assert.That(sizer.CurrentPartitionFetchBytes).IsLessThan(4_000_000);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsLessThan(100_000_000);
    }

    [Test]
    public async Task AdaptiveFetchGrowth_RatchetsRecordWrapperPools()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            QueuedMinMessages = 2,
            EnableAdaptiveFetchSizing = true,
            AdaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
            {
                MinPartitionFetchBytes = 1024 * 1024,
                InitialPartitionFetchBytes = 1024 * 1024,
                MaxPartitionFetchBytes = 256 * 1024 * 1024,
                MinFetchMaxBytes = 1024 * 1024,
                InitialFetchMaxBytes = 16 * 1024 * 1024,
                MaxFetchMaxBytes = 512 * 1024 * 1024,
                GrowthFactor = 2,
                StableWindowCount = 1
            }
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        AdaptiveFetchSizer sizer = GetAdaptiveFetchSizer(consumer);
        SetFetchTiming(sizer, TimeSpan.FromSeconds(1));

        GetReportAdaptiveProcessingComplete().Invoke(consumer, [TimeSpan.FromMilliseconds(1)]);

        long expectedBytes = Math.Min(
            (long)sizer.CurrentFetchMaxBytes,
            64L * sizer.CurrentPartitionFetchBytes);
        int expected = PoolSizing.ForConsumerRecordWrappers(expectedBytes);
        await Assert.That(sizer.CurrentFetchMaxBytes).IsEqualTo(32 * 1024 * 1024);
        await Assert.That(RecordBatch.MaxPoolSizeValue).IsGreaterThanOrEqualTo(expected);
        await Assert.That(LazyRecordList.MaxPoolSizeValue).IsGreaterThanOrEqualTo(expected);
    }

    [Test]
    public async Task ReleasePrefetchedBytes_RepeatedRelease_DoesNotAccumulateMemorySignals()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            QueuedMinMessages = 2
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        SemaphoreSlim semaphore = GetPrefetchMemoryAvailable(consumer);
        MethodInfo releasePrefetchedBytes = GetConsumerMethod("ReleasePrefetchedBytes");
        // Take the initial permit so the releases have to signal for the final count to be 1.
        bool permitTaken = semaphore.Wait(0);

        for (int i = 0; i < 3; i++)
        {
            releasePrefetchedBytes.Invoke(consumer, [178L]);
        }

        await Assert.That(permitTaken).IsTrue();
        await Assert.That(semaphore.CurrentCount).IsEqualTo(1);
    }

    [Test]
    public async Task PublishThenDrain_CountsEachFetchOnceAndReleasesItExactly()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"] },
            Serializers.String,
            Serializers.String);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset("test-topic", 0, 0),
            new TopicPartitionOffset("test-topic", 1, 0)
        ]);
        int epoch = (int)GetConsumerField("_fetchBufferEpoch").GetValue(consumer)!;
        FieldInfo prefetchedBytes = GetConsumerField("_prefetchedBytes");
        var pendingFetches = (Queue<PendingFetchData>)GetConsumerField("_pendingFetches").GetValue(consumer)!;
        PendingFetchData[] items =
        [
            PendingFetchData.Create("test-topic", 0, [new RecordBatch { BatchLength = 100, Records = [] }, new RecordBatch { BatchLength = 50, Records = [] }]),
            PendingFetchData.Create("test-topic", 1, [new RecordBatch { BatchLength = 200, Records = [] }]),
            // Not assigned: dropped at publication, and its bytes are returned at once.
            PendingFetchData.Create("test-topic", 2, [new RecordBatch { BatchLength = 400, Records = [] }])
        ];
        // 38 bytes of partition header, plus each batch and its 12-byte length prefix.
        long first = 38 + (100 + 12) + (50 + 12);
        long second = 38 + (200 + 12);

        await (ValueTask)GetConsumerMethod("WritePrefetchedItemsAsync").Invoke(
            consumer,
            [items, epoch, CancellationToken.None])!;
        long afterPublish = (long)prefetchedBytes.GetValue(consumer)!;
        long firstTracked = items[0].PrefetchedBytes;
        long secondTracked = items[1].PrefetchedBytes;
        // Take the initial permit so the drain has to signal for the final count to be 1.
        SemaphoreSlim memoryAvailable = GetPrefetchMemoryAvailable(consumer);
        bool permitTaken = memoryAvailable.Wait(0);

        bool drained = (bool)GetConsumerMethod("DrainPrefetchBuffer").Invoke(consumer, [])!;
        long afterDrain = (long)prefetchedBytes.GetValue(consumer)!;
        int queued = pendingFetches.Count;
        MethodInfo dequeue = GetConsumerMethod("DequeuePendingFetch");
        while (pendingFetches.Count > 0)
        {
            ((PendingFetchData)dequeue.Invoke(consumer, [])!).Dispose();
        }

        await Assert.That(firstTracked).IsEqualTo(first);
        await Assert.That(secondTracked).IsEqualTo(second);
        await Assert.That(afterPublish).IsEqualTo(first + second);
        await Assert.That(drained).IsTrue();
        await Assert.That(queued).IsEqualTo(2);
        await Assert.That(afterDrain).IsEqualTo(0L);
        await Assert.That(permitTaken).IsTrue();
        await Assert.That(memoryAvailable.CurrentCount).IsEqualTo(1);
    }

    private static SemaphoreSlim GetPrefetchMemoryAvailable(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_prefetchMemoryAvailable", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchMemoryAvailable field not found - was it renamed?");

        return (SemaphoreSlim)field.GetValue(consumer)!;
    }

    private static MethodInfo GetConsumerMethod(string name)
    {
        return typeof(KafkaConsumer<string, string>)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} method not found - was it renamed?");
    }

    private static FieldInfo GetConsumerField(string name)
    {
        return typeof(KafkaConsumer<string, string>)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found - was it renamed?");
    }

    private static AdaptiveFetchSizer GetAdaptiveFetchSizer(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_adaptiveFetchSizer", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_adaptiveFetchSizer field not found - was it renamed?");

        return (AdaptiveFetchSizer)field.GetValue(consumer)!;
    }

    private static void SetFetchTiming(AdaptiveFetchSizer sizer, TimeSpan duration)
    {
        FieldInfo startField = typeof(AdaptiveFetchSizer)
            .GetField("_lastFetchStartTimestamp", BindingFlags.NonPublic | BindingFlags.Instance)!;
        FieldInfo endField = typeof(AdaptiveFetchSizer)
            .GetField("_lastFetchEndTimestamp", BindingFlags.NonPublic | BindingFlags.Instance)!;
        long end = Stopwatch.GetTimestamp();
        long start = end - (long)(duration.TotalSeconds * Stopwatch.Frequency);
        startField.SetValue(sizer, start);
        endField.SetValue(sizer, end);
    }

    private static MethodInfo GetReportAdaptiveProcessingComplete()
    {
        return typeof(KafkaConsumer<string, string>)
            .GetMethod("ReportAdaptiveProcessingComplete", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ReportAdaptiveProcessingComplete method not found - was it renamed?");
    }

    private static T GetPrivateField<T>(KafkaConsumer<string, string> consumer, string fieldName)
    {
        return (T)(typeof(KafkaConsumer<string, string>)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(consumer)
        ?? throw new InvalidOperationException($"{fieldName} field not found - was it renamed?"));
    }

    private static void SetPrivateField<T>(
        KafkaConsumer<string, string> consumer,
        string fieldName,
        T value)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found - was it renamed?");
        field.SetValue(consumer, value);
    }
}
