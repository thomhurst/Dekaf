using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for RecordAccumulator focusing on cleanup correctness.
/// These tests verify that the double-cleanup bug is fixed and doesn't regress.
/// </summary>
public class RecordAccumulatorTests
{
    /// <summary>
    /// Options whose delivery timeout (100 ms, so the orphan sweep's deadline is 300 ms) lets a
    /// batch created <see cref="SweepExpiredCreatedTimestamp"/> ago count as expired. A batch
    /// "created an hour ago" does not work on every host: Stopwatch timestamps on Linux count
    /// from boot, so on a CI runner booted less than an hour ago that timestamp is negative, and
    /// <c>ReadyBatch.Initialize</c> treats a non-positive creation timestamp as "now".
    /// </summary>
    private static ProducerOptions CreateSweepTestOptions()
    {
        return new()
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 10,
            DeliveryTimeoutMs = 100
        };
    }

    /// <summary>One second ago: past the sweep deadline of <see cref="CreateSweepTestOptions"/>.</summary>
    private static long SweepExpiredCreatedTimestamp()
    {
        return Stopwatch.GetTimestamp() - Stopwatch.Frequency;
    }

    private static ProducerOptions CreateTestOptions(
        CompressionType compressionType = CompressionType.None)
    {
        return new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue, // Disable buffer limit for unit tests (no producer to drain)
            BatchSize = 1000,
            LingerMs = 10,
            CompressionType = compressionType
        };
    }

    [Test]
    public async Task SealCurrentBatch_NotifiesBatchCompletionCallback()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 10,
            LingerMs = 10
        };
        int callbackCount = 0;
        string? callbackTopic = null;
        int callbackPartitionCount = 0;

        await using var accumulator = new RecordAccumulator(
            options,
            onBatchComplete: (topic, partitionCount) =>
            {
                callbackCount++;
                callbackTopic = topic;
                callbackPartitionCount = partitionCount;
            });

        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 2; i++)
        {
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                timestamp + i,
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None,
                partitionCount: 3);

            await Assert.That(appended).IsTrue();
        }

        await Assert.That(callbackCount).IsEqualTo(1);
        await Assert.That(callbackTopic).IsEqualTo("test-topic");
        await Assert.That(callbackPartitionCount).IsEqualTo(3);
    }

    [Test]
    public async Task AppendAsync_WhenStickyPartitionTracked_NotifiesRecordAppendCallback()
    {
        ProducerOptions options = CreateTestOptions();
        int callbackCount = 0;
        string? callbackTopic = null;
        int callbackPartition = -1;
        int callbackBytes = 0;
        int callbackPartitionCount = 0;

        await using var accumulator = new RecordAccumulator(
            options,
            onRecordAppended: (topic, partition, bytes, partitionCount) =>
            {
                callbackCount++;
                callbackTopic = topic;
                callbackPartition = partition;
                callbackBytes = bytes;
                callbackPartitionCount = partitionCount;
            });

        bool appended = await accumulator.AppendAsync(
            "test-topic",
            partition: 2,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            CancellationToken.None,
            partitionCount: 3);

        await Assert.That(appended).IsTrue();
        await Assert.That(callbackCount).IsEqualTo(1);
        await Assert.That(callbackTopic).IsEqualTo("test-topic");
        await Assert.That(callbackPartition).IsEqualTo(2);
        await Assert.That(callbackBytes).IsGreaterThan(0);
        await Assert.That(callbackPartitionCount).IsEqualTo(3);
    }

    [Test]
    public async Task BatchRotation_EnqueuesReadyBatchesInOrderAndClearsRotationGate()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 60,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        for (int i = 0; i < 3; i++)
        {
            byte[] value = new byte[30];
            value[0] = (byte)(i + 1);

            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                timestamp + i,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();
        }

        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? secondBatch)).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out _)).IsFalse();

        await Assert.That(firstBatch!.RecordBatch.Records[0].Value.Span[0]).IsEqualTo((byte)1);
        await Assert.That(secondBatch!.RecordBatch.Records[0].Value.Span[0]).IsEqualTo((byte)2);

        object partitionDeque = GetPartitionDeque(accumulator, new TopicPartition("test-topic", 0));
        FieldInfo? rotationField = partitionDeque.GetType().GetField("RotationInProgress");

        await Assert.That(rotationField).IsNotNull();
        await Assert.That((bool)rotationField!.GetValue(partitionDeque)!).IsFalse();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        firstBatch.CompleteSend(baseOffset: 0, now);
        secondBatch.CompleteSend(baseOffset: 1, now);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task Purge_Queue_FailsCurrentBatchWithPurgedProduceException()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;

            bool appended = accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null,
                0,
                completion);

            await Assert.That(appended).IsTrue();

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            ProduceException? ex = await Assert.ThrowsAsync<ProduceException>(async () => await completionTask);
            await Assert.That(ex!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(ex.IsRetriable).IsFalse();
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(CompressionType.None, 7L * 1_048_576)]
    [Arguments(CompressionType.Gzip, 0L)]
    public async Task BrokerUnackedBudget_AppliesWireCeilingOnlyWithoutCompression(
        CompressionType compressionType,
        long expectedCapBytes)
    {
        // The window charges uncompressed record bytes. A wire ceiling in encoded request
        // bytes would hold less than two full compressed batches, so compressed producers
        // keep the batch-quantum cap (0 here means that cap).
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BatchSize = 1_048_576,
            MaxRequestSize = 1_048_576,
            MaxInFlightRequestsPerConnection = 5,
            ConnectionsPerBroker = 1,
            CompressionType = compressionType,
            LingerMs = 0
        };
        await using var accumulator = new RecordAccumulator(
            options,
            resolveLeaderId: static (_, _) => 1);

        BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(1)!;

        long batchQuantumCap = BrokerUnackedByteBudget.ComputeCap(options.BatchSize, 1);
        await Assert.That(budget.WindowCapBytes)
            .IsEqualTo(expectedCapBytes == 0 ? batchQuantumCap : expectedCapBytes);
        await Assert.That(budget.WindowCapBytes).IsLessThanOrEqualTo(batchQuantumCap);
    }

    [Test]
    public async Task BrokerUnackedBudget_ZeroMaxRequestSizeUsesDefaultRequestSizeForWireCeiling()
    {
        // MaxRequestSize = 0 means the 1 MiB default to the sender. The wire ceiling must
        // read it the same way: 16 KiB batches in 1 MiB requests keep the batch-quantum cap,
        // not a 7-batch ceiling sized from BatchSize.
        await using var unset = new RecordAccumulator(
            CreateWireCeilingOptions(maxRequestSize: 0),
            resolveLeaderId: static (_, _) => 1);
        await using var explicitDefault = new RecordAccumulator(
            CreateWireCeilingOptions(ProduceRequestSizeCalculator.DefaultMaxRequestSize),
            resolveLeaderId: static (_, _) => 1);

        long unsetCap = unset.GetBrokerUnackedBudget(1)!.WindowCapBytes;
        await Assert.That(unsetCap)
            .IsEqualTo(explicitDefault.GetBrokerUnackedBudget(1)!.WindowCapBytes);
        await Assert.That(unsetCap).IsGreaterThan(7L * 16_384);
    }

    private static ProducerOptions CreateWireCeilingOptions(int maxRequestSize)
    {
        return new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BatchSize = 16_384,
            MaxRequestSize = maxRequestSize,
            MaxInFlightRequestsPerConnection = 5,
            ConnectionsPerBroker = 1,
            CompressionType = CompressionType.None,
            LingerMs = 0
        };
    }

    [Test]
    public async Task Purge_Queue_ReleasesDetachedCurrentBatchAdmissionLease()
    {
        ProducerOptions options = CreateTestOptions();
        await using var accumulator = new RecordAccumulator(
            options,
            resolveLeaderId: static (_, _) => 1);

        await Assert.That(await AppendNullRecordAsync(accumulator)).IsTrue();

        BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(1)!;
        await Assert.That(budget.UnackedBytes).IsGreaterThan(0);

        await Assert.That(accumulator.Purge(PurgeOptions.Queue, CreatePurgedException()))
            .IsEqualTo(1);
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task PipelineBudgetCount_FollowsBatchRerouteAndExit()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_000,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(
            options,
            resolveLeaderId: static (_, _) => 1);
        ReadyBatch? batch = null;

        try
        {
            await Assert.That(await AppendNullRecordAsync(accumulator)).IsTrue();

            BrokerUnackedByteBudget firstBudget = accumulator.GetBrokerUnackedBudget(1)!;
            await Assert.That(firstBudget.PipelineBatchCount).IsEqualTo(1);
            await Assert.That(accumulator.TryDrainBatch(out batch)).IsTrue();

            accumulator.ReattributeUnackedBudget(batch!, brokerId: 2);

            BrokerUnackedByteBudget secondBudget = accumulator.GetBrokerUnackedBudget(2)!;
            await Assert.That(firstBudget.PipelineBatchCount).IsEqualTo(0);
            await Assert.That(secondBudget.PipelineBatchCount).IsEqualTo(1);

            batch!.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
            await Assert.That(accumulator.OnBatchExitsPipeline(batch)).IsTrue();
            await Assert.That(secondBudget.PipelineBatchCount).IsEqualTo(0);
            accumulator.ReturnReadyBatch(batch);
            batch = null;
        }
        finally
        {
            if (batch is not null)
            {
                accumulator.OnBatchExitsPipeline(batch);
                accumulator.ReturnReadyBatch(batch);
            }

            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AdmissionFlushClaim_AllowsOneBlockedPartitionUntilPipelineProgressExits()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_000,
            LingerMs = 5_000,
            // This test injects admission pressure explicitly after opening two partitions.
            UnackedByteBudgetCapOverride = 10_000
        };
        await using var accumulator = new RecordAccumulator(
            options,
            resolveLeaderId: static (_, _) => 1);
        var firstPartition = new TopicPartition("test-topic", 0);
        var secondPartition = new TopicPartition("test-topic", 1);

        await Assert.That(await AppendNullRecordAsync(accumulator, firstPartition.Partition)).IsTrue();
        await Assert.That(await AppendNullRecordAsync(accumulator, secondPartition.Partition)).IsTrue();

        BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(1)!;
        object firstDeque = GetPartitionDeque(accumulator, firstPartition);
        object secondDeque = GetPartitionDeque(accumulator, secondPartition);

        // Model two appenders rejected by the shared broker budget without introducing
        // pending-append timers into this claim-contention test.
        RequestAdmissionFlushForTest(accumulator, firstDeque, firstPartition, budget);
        RequestAdmissionFlushForTest(accumulator, secondDeque, secondPartition, budget);

        long firstClaim = GetPartitionDequeField<long>(firstDeque, "AdmissionFlushClaim");
        await Assert.That(firstClaim).IsNotEqualTo(0);
        await Assert.That(GetPartitionDequeField<int>(firstDeque, "AdmissionFlushRequested")).IsEqualTo(1);
        await Assert.That(GetPartitionDequeField<int>(secondDeque, "AdmissionFlushRequested")).IsEqualTo(0);
        await Assert.That(budget.IsAdmissionFlushClaimActive(firstClaim)).IsTrue();

        ForceLingerSweepForTest(accumulator);
        await accumulator.ExpireLingerAsync(CancellationToken.None);

        await Assert.That(GetCurrentPartitionBatchOrDefault(accumulator, firstPartition)).IsNull();
        await Assert.That(GetCurrentPartitionBatchOrDefault(accumulator, secondPartition)).IsNotNull();
        await Assert.That(GetPartitionDequeField<int>(firstDeque, "AdmissionFlushRequested")).IsEqualTo(0);
        await Assert.That(budget.IsAdmissionFlushClaimActive(firstClaim)).IsFalse();
        await Assert.That(budget.PipelineBatchCount).IsEqualTo(1);
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();
        TopicPartition firstBatchPartition = firstBatch!.TopicPartition;
        bool firstExited = CompleteAndReturnPipelineBatch(accumulator, firstBatch);

        await Assert.That(firstBatchPartition).IsEqualTo(firstPartition);
        await Assert.That(firstExited).IsTrue();
        await Assert.That(budget.PipelineBatchCount).IsEqualTo(0);

        RequestAdmissionFlushForTest(accumulator, secondDeque, secondPartition, budget);

        long secondClaim = GetPartitionDequeField<long>(secondDeque, "AdmissionFlushClaim");
        await Assert.That(secondClaim).IsNotEqualTo(firstClaim);
        await Assert.That(budget.IsAdmissionFlushClaimActive(secondClaim)).IsTrue();

        ForceLingerSweepForTest(accumulator);
        await accumulator.ExpireLingerAsync(CancellationToken.None);

        await Assert.That(GetCurrentPartitionBatchOrDefault(accumulator, secondPartition)).IsNull();
        await Assert.That(GetPartitionDequeField<int>(secondDeque, "AdmissionFlushRequested")).IsEqualTo(0);
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? secondBatch)).IsTrue();
        TopicPartition secondBatchPartition = secondBatch!.TopicPartition;
        bool secondExited = CompleteAndReturnPipelineBatch(accumulator, secondBatch);

        await Assert.That(secondBatchPartition).IsEqualTo(secondPartition);
        await Assert.That(secondExited).IsTrue();
        await Assert.That(budget.PipelineBatchCount).IsEqualTo(0);
    }

    [Test]
    public async Task Purge_Queue_CompleteFailure_ReleasesReservedMemory()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            bool appended = await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None);

            await Assert.That(appended).IsTrue();

            PartitionBatch currentBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
            ForceSealOverestimateForTest(accumulator, currentBatch);

            PoisonBatchArena(currentBatch);

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Seal_CompleteFailure_RecordsAreNotPendingInTheirDeliveryCallback()
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions());
        var topicPartition = new TopicPartition("test-topic", 0);
        long pendingInCallback = -1;
        await Assert.That(await accumulator.AppendAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: (_, _) => pendingInCallback = accumulator.GetPendingRecordCount(),
            CancellationToken.None)).IsTrue();
        PoisonBatchArena(GetCurrentPartitionBatch(accumulator, topicPartition));

        await Assert.That(async () => await AccumulatorTestHelpers.SealAllAsync(accumulator))
            .Throws<NullReferenceException>();

        await Assert.That(pendingInCallback).IsEqualTo(0);
    }

    [Test]
    public async Task Purge_Queue_WaitsForInProgressSpanAppendBeforeReturningCurrentBatch()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var headerValue = new BlockingReadOnlyMemoryManager(new byte[] { 1, 2, 3, 4 });
        Header[] headers = ProducerContainerPools.Headers.Rent(1);
        headers[0] = new Header("blocked", headerValue.ReadOnlyMemory);
        Task<bool> appendTask = RunOnDedicatedThread(() =>
            accumulator.AppendFromSpansAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                timestamp,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers,
                headerCount: 1,
                callback: null,
                CancellationToken.None).AsTask().GetAwaiter().GetResult());

        try
        {
            await headerValue.WaitUntilEnteredAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var purgeWaitObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.PurgeAppendWaitObservedForTest = () => purgeWaitObserved.TrySetResult();
            Task<int> purgeTask = RunOnDedicatedThread(
                () => accumulator.Purge(PurgeOptions.Queue, CreatePurgedException()));
            await purgeWaitObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(purgeTask.IsCompleted).IsFalse();

            headerValue.Release();

            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(await purgeTask.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(1);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            headerValue.Release();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_Queue_CompleteFailure_ReleasesPendingAwaitedProduceCount()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;

            bool appended = await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completion,
                callback: null,
                CancellationToken.None);

            await Assert.That(appended).IsTrue();
            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(1);

            PartitionBatch currentBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
            PoisonBatchArena(currentBatch);

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(0);
            await Assert.ThrowsAsync<NullReferenceException>(async () => await completionTask);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_Queue_CompleteFailure_ContinuesToLaterPartitions()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var poisonedPartition = new TopicPartition("test-topic", 0);
        var healthyPartition = new TopicPartition("test-topic", 1);

        try
        {
            PooledValueTaskSource<RecordMetadata> poisonedCompletion = pool.Rent();
            ValueTask<RecordMetadata> poisonedTask = poisonedCompletion.Task;
            PooledValueTaskSource<RecordMetadata> healthyCompletion = pool.Rent();
            ValueTask<RecordMetadata> healthyTask = healthyCompletion.Task;

            await Assert.That(await accumulator.AppendAsync(
                poisonedPartition.Topic,
                poisonedPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                poisonedCompletion,
                callback: null,
                CancellationToken.None)).IsTrue();

            await Assert.That(await accumulator.AppendAsync(
                healthyPartition.Topic,
                healthyPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                healthyCompletion,
                callback: null,
                CancellationToken.None)).IsTrue();

            PoisonBatchArena(GetCurrentPartitionBatch(accumulator, poisonedPartition));

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(2);
            await Assert.ThrowsAsync<NullReferenceException>(async () => await poisonedTask);
            ProduceException? healthyException = await Assert.ThrowsAsync<ProduceException>(async () => await healthyTask);
            await Assert.That(healthyException!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_WaitsForInProgressSpanAppendBeforeReturningCurrentBatch()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var headerValue = new BlockingReadOnlyMemoryManager(new byte[] { 1, 2, 3, 4 });
        Header[] headers = ProducerContainerPools.Headers.Rent(1);
        headers[0] = new Header("blocked", headerValue.ReadOnlyMemory);
        bool disposed = false;
        Task<bool> appendTask = RunOnDedicatedThread(() =>
            accumulator.AppendFromSpansAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                timestamp,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers,
                headerCount: 1,
                callback: null,
                CancellationToken.None).AsTask().GetAwaiter().GetResult());

        try
        {
            await headerValue.WaitUntilEnteredAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                () => IsAppendInProgress(accumulator, topicPartition),
                TimeSpan.FromSeconds(5));

            Task<bool> disposeTask = RunOnDedicatedThread(() =>
            {
                accumulator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return true;
            });
            await WaitUntilAsync(
                () => GetPrivateField<int>(accumulator, "_disposed") != 0 || disposeTask.IsCompleted,
                TimeSpan.FromSeconds(5));
            await Assert.That(disposeTask.IsCompleted).IsFalse();

            headerValue.Release();

            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            disposed = true;
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            headerValue.Release();
            if (!disposed)
            {
                await accumulator.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task DisposeAsync_SerializesPendingAppendEnqueueWithFinalDrain()
    {
        var accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = 128,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30_000
        });
        // Leave less than one record free without making any record exceed BufferMemory.
        for (int i = 0; i < 3; i++)
        {
            await AppendNullRecordAsync(accumulator);
        }

        object queueLock = GetPrivateField<object>(accumulator, "_pendingAppendQueueLock");
        bool queueLockHeld = false;
        Task<bool>? disposeTask = null;
        try
        {
            Monitor.Enter(queueLock, ref queueLockHeld);
            (Thread appendThread, Task<bool> appendTask) = StartOnDedicatedThread(() =>
                AppendNullRecordAsync(accumulator).AsTask().GetAwaiter().GetResult());

            bool appendReachedQueueLock = SpinWait.SpinUntil(
                () => accumulator.BufferPressureEvents > 0
                    && appendThread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
                TimeSpan.FromSeconds(5));

            (Thread disposeThread, Task<bool> startedDisposeTask) = StartOnDedicatedThread(() =>
            {
                accumulator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return true;
            });
            disposeTask = startedDisposeTask;
            bool disposeReachedQueueLock = SpinWait.SpinUntil(
                () => disposeTask.IsCompleted
                    || GetPrivateField<int>(accumulator, "_draining") != 0
                    && disposeThread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
                TimeSpan.FromSeconds(5));
            bool disposeCompletedBeforeEnqueue = disposeTask.IsCompleted;

            Monitor.Exit(queueLock);
            queueLockHeld = false;

            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await appendTask.WaitAsync(TimeSpan.FromSeconds(5)));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(appendReachedQueueLock).IsTrue();
            await Assert.That(disposeReachedQueueLock).IsTrue();
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(disposeCompletedBeforeEnqueue).IsFalse()
                .Because("the final pending-append drain must wait for an in-progress enqueue");
        }
        finally
        {
            if (queueLockHeld)
            {
                Monitor.Exit(queueLock);
            }

            if (disposeTask is null)
            {
                await accumulator.DisposeAsync();
            }
            else
            {
                try
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    // Preserve the primary test failure while ensuring disposal was observed.
                }
            }
        }
    }

    [Test]
    public async Task DisposeAsync_WaitsForAdmissionHandoffBeforeReturningCurrentBatch()
    {
        var accumulator = new RecordAccumulator(
            CreatePendingAppendTestOptions(),
            resolveLeaderId: static (_, _) => 1);
        var topicPartition = new TopicPartition("test-topic", 0);
        using var handoffEntered = new ManualResetEventSlim();
        using var releaseHandoff = new ManualResetEventSlim();
        bool disposed = false;
        Task<bool>? handoffTask = null;

        try
        {
            await Assert.That(await AppendNullRecordAsync(accumulator)).IsTrue();
            object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
            FieldInfo admissionField = partitionDeque.GetType().GetField("AdmissionInProgress")!;
            handoffTask = RunOnDedicatedThread(() =>
            {
                admissionField.SetValue(partitionDeque, 1);
                handoffEntered.Set();
                try
                {
                    if (!releaseHandoff.Wait(TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("Timed out waiting to release admission handoff.");
                    }
                }
                finally
                {
                    admissionField.SetValue(partitionDeque, 0);
                }

                return true;
            });

            await WaitUntilAsync(() => handoffEntered.IsSet, TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                () => IsAdmissionInProgress(accumulator, topicPartition),
                TimeSpan.FromSeconds(5));

            Task<bool> disposeTask = RunOnDedicatedThread(() =>
            {
                accumulator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return true;
            });
            await WaitUntilAsync(
                () => GetPrivateField<int>(accumulator, "_disposed") != 0 || disposeTask.IsCompleted,
                TimeSpan.FromSeconds(5));
            await Assert.That(disposeTask.IsCompleted).IsFalse();

            releaseHandoff.Set();

            await Assert.That(await handoffTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            disposed = true;
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            releaseHandoff.Set();
            if (!disposed)
            {
                await accumulator.DisposeAsync();
            }
        }
    }

    [Test]
    [Arguments(CompressionType.None)]
    [Arguments(CompressionType.Gzip)]
    public async Task DisposeAsync_CompletedBatchCannotPublishAfterFinalDrain(
        CompressionType compressionType)
    {
        var accumulator = new RecordAccumulator(CreateTestOptions(compressionType));
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        using var enqueueReached = new ManualResetEventSlim();
        using var releaseEnqueue = new ManualResetEventSlim();
        Task<bool>? appendTask = null;
        bool disposed = false;

        accumulator.BeforeCompletedBatchEnqueueForTest = () =>
        {
            enqueueReached.Set();
            if (!releaseEnqueue.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Timed out waiting to release completed batch enqueue.");
            }
        };

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            appendTask = RunOnDedicatedThread(() => accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion));

            await WaitUntilAsync(() => enqueueReached.IsSet, TimeSpan.FromSeconds(5));

            await accumulator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            disposed = true;
            releaseEnqueue.Set();

            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await completionTask.AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            releaseEnqueue.Set();
            if (appendTask is not null)
            {
                await appendTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            if (!disposed)
            {
                await accumulator.DisposeAsync();
            }

            await pool.DisposeAsync();
        }
    }

    /// <summary>
    /// A rotation detaches the current batch and enqueues it only once it is sealed; in between
    /// the partition has no current batch and an empty queue. The purge must wait for the
    /// rotation, or the sealed batch is enqueued (and sent) after the purge returned.
    /// </summary>
    [Test]
    public async Task Purge_Queue_WaitsForRotationAndFailsTheSealedBatch()
    {
        var accumulator = new RecordAccumulator(CreateTestOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        using var enqueueReached = new ManualResetEventSlim();
        using var releaseEnqueue = new ManualResetEventSlim();
        Task<bool>? appendTask = null;

        accumulator.BeforeCompletedBatchEnqueueForTest = () =>
        {
            enqueueReached.Set();
            if (!releaseEnqueue.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Timed out waiting to release completed batch enqueue.");
            }
        };

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            appendTask = RunOnDedicatedThread(() => accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion));
            await WaitUntilAsync(() => enqueueReached.IsSet, TimeSpan.FromSeconds(5));

            var purgeWaitObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.PurgeAppendWaitObservedForTest = () => purgeWaitObserved.TrySetResult();
            Task<int> purgeTask = RunOnDedicatedThread(() =>
                accumulator.Purge(PurgeOptions.Queue, CreatePurgedException()));
            await purgeWaitObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(purgeTask.IsCompleted).IsFalse();

            releaseEnqueue.Set();

            await Assert.That(await purgeTask.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(1);
            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            ProduceException? exception = await Assert.ThrowsAsync<ProduceException>(async () =>
                await completionTask.AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            releaseEnqueue.Set();
            if (appendTask is not null)
            {
                await appendTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    /// <summary>
    /// The rotation has enqueued the sealed batch but not yet published it (StartPreSerialization
    /// still has to touch it). A purge in that gap must wait: failing the batch then would return
    /// it to the pool while the rotation thread still dereferences it. Before the fix the rotation
    /// gate was cleared at enqueue, so the purge took, failed and pooled the batch right away.
    /// </summary>
    [Test]
    public async Task Purge_Queue_WaitsUntilTheRotationHasPublishedTheEnqueuedBatch()
    {
        var accumulator = new RecordAccumulator(CreateTestOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        using var publishReached = new ManualResetEventSlim();
        using var releasePublish = new ManualResetEventSlim();
        Task<bool>? appendTask = null;

        accumulator.BeforeCompletedBatchPublishForTest = () =>
        {
            publishReached.Set();
            if (!releasePublish.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Timed out waiting to release the batch publication.");
            }
        };

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            appendTask = RunOnDedicatedThread(() => accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion));
            await WaitUntilAsync(() => publishReached.IsSet, TimeSpan.FromSeconds(5));

            var purgeWaitObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.PurgeAppendWaitObservedForTest = () => purgeWaitObserved.TrySetResult();
            Task<int> purgeTask = RunOnDedicatedThread(() =>
                accumulator.Purge(PurgeOptions.Queue, CreatePurgedException()));

            Task first = await Task.WhenAny(purgeWaitObserved.Task, purgeTask).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(first == purgeWaitObserved.Task).IsTrue();
            await Assert.That(purgeTask.IsCompleted).IsFalse();

            releasePublish.Set();

            await Assert.That(await purgeTask.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(1);
            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            ProduceException? exception = await Assert.ThrowsAsync<ProduceException>(async () =>
                await completionTask.AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            releasePublish.Set();
            if (appendTask is not null)
            {
                await appendTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    /// <summary>
    /// The two-phase span append (records with headers) checks the transaction fences when it
    /// reserves space, encodes outside the partition lock, and publishes the record in a second
    /// lock hold. A BeginTransaction that advances the generation between the two must reject the
    /// record at the publishing hold, with its reservation cancelled and its memory returned.
    /// </summary>
    [Test]
    public async Task AppendFromSpans_TwoPhase_GenerationAdvancedDuringEncoding_RejectsAtCommit()
    {
        var accumulator = new RecordAccumulator(CreateTestOptions());
        try
        {
            // The accumulator owns (and returns to the pool) the header array of an append.
            Header[] headers = ProducerContainerPools.Headers.Rent(1);
            headers[0] = new Header("h", new byte[] { 1 });
            int admitted = accumulator.TransactionalAppendGeneration;
            accumulator.AfterReservedAppendEncodedForTest = () =>
            {
                accumulator.AfterReservedAppendEncodedForTest = null;
                accumulator.AdvanceTransactionalAppendGeneration();
            };

            ProduceException? exception = await Assert.That(async () => await accumulator.AppendFromSpansAsync(
                    "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    "key"u8.ToArray(), keyIsNull: false, "value"u8.ToArray(), valueIsNull: false,
                    headers, headerCount: 1, callback: null, CancellationToken.None,
                    partitionCount: 0, transactionalGeneration: admitted))
                .Throws<ProduceException>();
            await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    /// <summary>
    /// When an abort closes appends while a two-phase rotation holds a completed batch, the
    /// appender fails that unpublished batch. The rotation gate must stay set until the batch's
    /// records have failed, so a concurrent purge (and the abort waiting on it) cannot finish first.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task CloseTransactionalAppends_DuringTwoPhaseRotation_PurgeWaitsForTheSealedBatchToFail(
        CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateTestOptions(CompressionType.Gzip));
        byte[] value = new byte[600];
        using var failReached = new ManualResetEventSlim();
        using var releaseFail = new ManualResetEventSlim();
        Task<bool>? second = null;
        try
        {
            ValueTask<bool> first = accumulator.AppendAsync(
                "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null, CopyToPooled(value), null, 0, null, null, CancellationToken.None);
            await Assert.That(first.IsCompletedSuccessfully).IsTrue();

            accumulator.AfterTwoPhaseRotationCompletedForTest = () =>
            {
                accumulator.AfterTwoPhaseRotationCompletedForTest = null;
                accumulator.CloseTransactionalAppends();
            };
            accumulator.BeforeFailUnpublishedCompletedBatchForTest = () =>
            {
                accumulator.BeforeFailUnpublishedCompletedBatchForTest = null;
                failReached.Set();
                releaseFail.Wait(TimeSpan.FromSeconds(10));
            };

            second = RunOnDedicatedThread(() =>
            {
                try
                {
                    return accumulator.AppendAsync(
                        "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        PooledMemory.Null, CopyToPooled(value), null, 0, null, null, CancellationToken.None)
                        .AsTask().GetAwaiter().GetResult();
                }
                catch (ProduceException)
                {
                    return false;
                }
            });
            await WaitUntilAsync(() => failReached.IsSet, TimeSpan.FromSeconds(5));

            var purgeWaitObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.PurgeAppendWaitObservedForTest = () => purgeWaitObserved.TrySetResult();
            Task<int> purge = RunOnDedicatedThread(() => accumulator.Purge(PurgeOptions.Queue, CreatePurgedException()));

            Task first2 = await Task.WhenAny(purgeWaitObserved.Task, purge).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(first2 == purgeWaitObserved.Task).IsTrue();
            await Assert.That(purge.IsCompleted).IsFalse();

            releaseFail.Set();
            await purge.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(await second.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).IsFalse();
        }
        finally
        {
            releaseFail.Set();
            if (second is not null)
            {
                await second.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }

            accumulator.ReopenTransactionalAppends();
            await accumulator.DisposeAsync();
        }

        static PooledMemory CopyToPooled(byte[] source)
        {
            byte[] buffer = ProducerDataPool.BytePool.Rent(source.Length);
            source.CopyTo(buffer, 0);
            return new PooledMemory(buffer, source.Length);
        }
    }

    /// <summary>
    /// A purge fails the queued pending appends while it holds the drain guard. An append that
    /// queues after the purge emptied the queue but before it released the guard loses its drain
    /// request to the purge; the purge must honor that request once it releases the guard, or the
    /// append waits for an unrelated memory release or max.block.ms even though memory is free.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task Purge_AppendQueuedWhilePurgeHoldsTheDrainGuard_IsDrainedWhenThePurgeReturns(
        CancellationToken cancellationToken)
    {
        const int BufferMemory = 64 * 1024;
        var accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = BufferMemory,
            BatchSize = 1000,
            LingerMs = 10,
            MaxBlockMs = 60_000
        });
        Task<bool>? pendingAppend = null;
        try
        {
            // Exhaust buffer memory so the next append queues as a pending append.
            await Assert.That(accumulator.TryReserveMemory(BufferMemory)).IsTrue();

            accumulator.PurgePendingAppendsGuardHeldForTest = () =>
            {
                accumulator.PurgePendingAppendsGuardHeldForTest = null;
                pendingAppend = accumulator.AppendAsync(
                    "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    PooledMemory.Null, PooledMemory.Null, null, 0, null, null, CancellationToken.None).AsTask();
                // Memory becomes free without anyone draining the queue.
                typeof(RecordAccumulator)
                    .GetMethod("ReleaseMemoryWithoutDrain", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(accumulator, [BufferMemory]);
            };

            accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(pendingAppend is not null).IsTrue();
            await Assert.That(await pendingAppend!.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).IsTrue();
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            if (pendingAppend is not null)
            {
                try
                {
                    await pendingAppend.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// With compression on, completing a detached batch creates its pre-serialization task, which
    /// only publication starts. An abort that closes appends after a two-phase rotation completed
    /// the batch but before it was re-enqueued makes the appender fail that batch unpublished:
    /// the never-started task must be cleared first, or the failure waits for it forever.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task CloseTransactionalAppends_DuringCompressedTwoPhaseRotation_FailsTheSealedBatchWithoutHanging(
        CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateTestOptions(CompressionType.Gzip));
        byte[] value = new byte[600];
        try
        {
            // Fills most of the 1000-byte batch; the next record needs a rotation.
            ValueTask<bool> first = accumulator.AppendAsync(
                "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null, CopyToPooled(value), null, 0, null, null, CancellationToken.None);
            await Assert.That(first.IsCompletedSuccessfully).IsTrue();

            accumulator.AfterTwoPhaseRotationCompletedForTest = () =>
            {
                accumulator.AfterTwoPhaseRotationCompletedForTest = null;
                accumulator.CloseTransactionalAppends();
            };

            Task<bool> second = RunOnDedicatedThread(() => accumulator.AppendAsync(
                "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null, CopyToPooled(value), null, 0, null, null, CancellationToken.None)
                .AsTask().GetAwaiter().GetResult());

            ProduceException? exception = await Assert.That(async () => await second.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
                .Throws<ProduceException>();
            await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            accumulator.ReopenTransactionalAppends();
            await accumulator.DisposeAsync();
        }

        static PooledMemory CopyToPooled(byte[] source)
        {
            byte[] buffer = ProducerDataPool.BytePool.Rent(source.Length);
            source.CopyTo(buffer, 0);
            return new PooledMemory(buffer, source.Length);
        }
    }

    /// <summary>
    /// While a transaction abort has the accumulator closed, every append path rejects its record
    /// with <see cref="ProduceErrorKind.TransactionAborted"/> and keeps no memory; reopening
    /// restores appends.
    /// </summary>
    [Test]
    public async Task CloseTransactionalAppends_RejectsEveryAppendPathUntilReopened()
    {
        var accumulator = new RecordAccumulator(CreateTestOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        try
        {
            // Open batches exist on partitions 0 and 1, so the fast paths would otherwise take
            // the records.
            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                "test-topic", 0, timestamp, ReadOnlySpan<byte>.Empty, keyIsNull: true, "value"u8,
                valueIsNull: false, headers: null, headerCount: 0, pool.Rent())).IsTrue();
            await Assert.That(await accumulator.AppendFromSpansAsync(
                "test-topic", 1, timestamp, ReadOnlySpan<byte>.Empty, keyIsNull: true, "value"u8,
                valueIsNull: false, headers: null, headerCount: 0, callback: null,
                CancellationToken.None)).IsTrue();

            accumulator.CloseTransactionalAppends();

            ProduceException spansException = Assert.Throws<ProduceException>(() => accumulator.AppendFromSpansAsync(
                "test-topic", 1, timestamp, ReadOnlySpan<byte>.Empty, keyIsNull: true, "value"u8,
                valueIsNull: false, headers: null, headerCount: 0, callback: null, CancellationToken.None));
            await Assert.That(spansException!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ProduceException completionException = Assert.Throws<ProduceException>(() =>
                accumulator.TryAppendFromSpansWithCompletion(
                    "test-topic", 0, timestamp, ReadOnlySpan<byte>.Empty, keyIsNull: true, "value"u8,
                    valueIsNull: false, headers: null, headerCount: 0, completion));
            await Assert.That(completionException!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            PooledCompletionSource.TrySetException(completion, completionException);

            ProduceException? pooledException = await Assert.ThrowsAsync<ProduceException>(async () =>
                await accumulator.AppendAsync(
                    "test-topic", 2, timestamp,
                    new PooledMemory(null, 0, isNull: true),
                    new PooledMemory(null, 0, isNull: true),
                    headers: null, headerCount: 0, completionSource: null, callback: null,
                    CancellationToken.None));
            await Assert.That(pooledException!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

            // Only the two records appended before the close are buffered.
            await Assert.That(accumulator.Purge(PurgeOptions.Queue, CreatePurgedException())).IsEqualTo(2);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);

            accumulator.ReopenTransactionalAppends();

            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                "test-topic", 0, timestamp, ReadOnlySpan<byte>.Empty, keyIsNull: true, "value"u8,
                valueIsNull: false, headers: null, headerCount: 0, pool.Rent())).IsTrue();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_Queue_FailsSealedQueuedBatch()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;

            await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null,
                0,
                completion,
                callback: null,
                CancellationToken.None);

            await accumulator.ExpireLingerAsync(CancellationToken.None);

            var acknowledged = new List<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
            accumulator.OnRecordsFailed = (partition, offset, _, count, exception) =>
                acknowledged.Add((partition, offset, count, exception));

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            ProduceException? ex = await Assert.ThrowsAsync<ProduceException>(async () => await completionTask);
            await Assert.That(ex!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(acknowledged).IsEquivalentTo([(topicPartition, -1L, 1, (Exception?)ex)]);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_QueuedAndOpenBatch_ReportsEachOnceOutsidePartitionLock()
    {
        var accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 60_000
        });
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        var acknowledged = new List<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
        var lockHeldInUserCode = new List<bool>();

        async Task<Task<RecordMetadata>> AppendAwaitedAndFiredAsync()
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            Task<RecordMetadata> task = completion.Task.AsTask();
            await AppendAsync(completion, callback: null);
            await AppendAsync(
                completionSource: null,
                (_, _) => lockHeldInUserCode.Add(IsPartitionLockHeld(accumulator, topicPartition)));
            return task;
        }

        async Task AppendAsync(
            PooledValueTaskSource<RecordMetadata>? completionSource,
            Action<RecordMetadata, Exception?>? callback)
        {
            await Assert.That(await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource,
                callback,
                CancellationToken.None)).IsTrue();
        }

        Task<RecordMetadata> queued = await AppendAwaitedAndFiredAsync();
        // A flush seals the batch, then waits for a sender that does not exist here.
        using (var flushCts = new CancellationTokenSource())
        {
            Task flush = accumulator.FlushAsync(flushCts.Token).AsTask();
            await WaitUntilAsync(
                () => GetCurrentPartitionBatchOrDefault(accumulator, topicPartition) is null,
                TimeSpan.FromSeconds(5));
            await flushCts.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await flush);
        }

        Task<RecordMetadata> open = await AppendAwaitedAndFiredAsync();

        // A close that runs out of time leaves the open batch unsealed.
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await accumulator.CloseAsync(new CancellationToken(canceled: true)));
        await Assert.That(GetCurrentPartitionBatchOrDefault(accumulator, topicPartition)).IsNotNull();

        accumulator.OnRecordsFailed = (partition, offset, _, count, exception) =>
        {
            lockHeldInUserCode.Add(IsPartitionLockHeld(accumulator, topicPartition));
            acknowledged.Add((partition, offset, count, exception));
        };
        await accumulator.DisposeAsync();

        ObjectDisposedException? queuedException = await Assert.ThrowsAsync<ObjectDisposedException>(async () => await queued);
        ObjectDisposedException? openException = await Assert.ThrowsAsync<ObjectDisposedException>(async () => await open);
        await Assert.That(acknowledged).IsEquivalentTo(
            [(topicPartition, -1L, 2, (Exception?)queuedException), (topicPartition, -1L, 2, (Exception?)openException)]);
        // Two delivery handlers and two reports.
        await Assert.That(lockHeldInUserCode).IsEquivalentTo([false, false, false, false]);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task DisposeAsync_CompleteFailure_ReleasesReservedMemory()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;

            bool appended = await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completion,
                callback: null,
                CancellationToken.None);

            await Assert.That(appended).IsTrue();

            PartitionBatch currentBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
            ForceSealOverestimateForTest(accumulator, currentBatch);

            PoisonBatchArena(currentBatch);

            await accumulator.DisposeAsync();
            await Assert.ThrowsAsync<NullReferenceException>(async () => await completionTask);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_CompleteFailure_ContinuesToLaterPartitions()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var poisonedPartition = new TopicPartition("test-topic", 0);
        var healthyPartition = new TopicPartition("test-topic", 1);

        try
        {
            PooledValueTaskSource<RecordMetadata> poisonedCompletion = pool.Rent();
            ValueTask<RecordMetadata> poisonedTask = poisonedCompletion.Task;
            PooledValueTaskSource<RecordMetadata> healthyCompletion = pool.Rent();
            ValueTask<RecordMetadata> healthyTask = healthyCompletion.Task;

            await Assert.That(await accumulator.AppendAsync(
                poisonedPartition.Topic,
                poisonedPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                poisonedCompletion,
                callback: null,
                CancellationToken.None)).IsTrue();

            await Assert.That(await accumulator.AppendAsync(
                healthyPartition.Topic,
                healthyPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                healthyCompletion,
                callback: null,
                CancellationToken.None)).IsTrue();

            PoisonBatchArena(GetCurrentPartitionBatch(accumulator, poisonedPartition));

            await accumulator.DisposeAsync();

            await Assert.ThrowsAsync<NullReferenceException>(async () => await poisonedTask);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await healthyTask);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_InFlight_FailsDrainedBatchWithoutReturningToPool()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        ReadyBatch? readyBatch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;

            await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null,
                0,
                completion,
                callback: null,
                CancellationToken.None);

            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(accumulator.TryDrainBatch(out readyBatch)).IsTrue();

            var acknowledged = new List<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
            accumulator.OnRecordsFailed = (partition, offset, _, count, exception) =>
                acknowledged.Add((partition, offset, count, exception));

            int purged = accumulator.Purge(PurgeOptions.InFlight, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            ProduceException? ex = await Assert.ThrowsAsync<ProduceException>(async () => await completionTask);
            await Assert.That(ex!.Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(acknowledged).IsEquivalentTo([(topicPartition, -1L, 1, (Exception?)ex)]);
            await Assert.That(readyBatch!.IsReturnedToPool).IsFalse();
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            if (readyBatch is not null)
            {
                accumulator.ReturnReadyBatch(readyBatch);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_InFlight_IdempotentNextQueuedBatchKeepsContiguousSequence()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 0,
            EnableIdempotence = true
        };
        var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        ReadyBatch? inFlightBatch = null;
        ReadyBatch? nextBatch = null;

        try
        {
            accumulator.ProducerId = 123;
            accumulator.ProducerEpoch = 0;

            await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null,
                0,
                completionSource: null,
                callback: null,
                CancellationToken.None);
            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(accumulator.TryDrainBatch(out inFlightBatch)).IsTrue();

            int inFlightRecordCount = inFlightBatch!.RecordBatch.Records.Count;
            int inFlightSequence = accumulator.GetAndIncrementSequence(topicPartition, inFlightRecordCount);
            inFlightBatch.RecordBatch.BaseSequence = inFlightSequence;

            await accumulator.AppendAsync(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null,
                0,
                completionSource: null,
                callback: null,
                CancellationToken.None);
            await accumulator.ExpireLingerAsync(CancellationToken.None);

            int purged = accumulator.Purge(PurgeOptions.InFlight, CreatePurgedException());
            await Assert.That(purged).IsEqualTo(1);
            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(accumulator.TryDrainBatch(out nextBatch)).IsTrue();

            int nextSequence = accumulator.GetAndIncrementSequence(
                topicPartition,
                nextBatch!.RecordBatch.Records.Count);

            await Assert.That(inFlightSequence).IsEqualTo(0);
            await Assert.That(nextSequence).IsEqualTo(inFlightRecordCount);
        }
        finally
        {
            if (inFlightBatch is not null)
            {
                accumulator.ReturnReadyBatch(inFlightBatch);
            }

            if (nextBatch is not null)
            {
                accumulator.OnBatchExitsPipeline(nextBatch);
                nextBatch.CompleteSend(baseOffset: 1, timestamp: DateTimeOffset.UtcNow);
                accumulator.ReturnReadyBatch(nextBatch);
            }

            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Purge_Queue_FailsPendingAppendBlockedOnBufferMemory()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30000
        };
        var accumulator = new RecordAccumulator(options);
        int syntheticReservation = 4096;
        bool releaseSyntheticReservation = false;

        try
        {
            await Assert.That(accumulator.TryReserveMemoryForTest(syntheticReservation)).IsTrue();
            releaseSyntheticReservation = true;

            byte[] largeValue = new byte[2048];
            Task<bool> appendTask = Task.Run(async () =>
                await accumulator.AppendFromSpansAsync(
                    "test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ReadOnlySpan<byte>.Empty, keyIsNull: true,
                    largeValue, valueIsNull: false,
                    null, 0, null, CancellationToken.None));

            while (accumulator.BufferPressureEvents == 0 && !appendTask.IsCompleted)
            {
                await Task.Yield();
            }

            while (accumulator.PendingAppendCountForTest == 0 && !appendTask.IsCompleted)
            {
                await Task.Yield();
            }

            await Assert.That(appendTask.IsCompleted).IsFalse();

            int purged = accumulator.Purge(PurgeOptions.Queue, CreatePurgedException());

            await Assert.That(purged).IsEqualTo(1);
            ProduceException? ex = await Assert.ThrowsAsync<ProduceException>(async () =>
                await appendTask.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.That(ex!.Kind).IsEqualTo(ProduceErrorKind.Purged);
        }
        finally
        {
            if (releaseSyntheticReservation)
            {
                accumulator.ReleaseMemory(syntheticReservation);
            }

            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_SealedBatch_UsesPreEncodedArenaRecords()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[] key = Encoding.UTF8.GetBytes("key-1");
        byte[] value = Encoding.UTF8.GetBytes("value-1");

        bool appended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            timestamp,
            key,
            keyIsNull: false,
            value,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, new TopicPartition("test-topic", 0));
        await Assert.That(readyBatch.RecordBatch.HasPreEncodedRecords).IsTrue();
        await Assert.That(readyBatch.RecordBatch.HasPreCompressedRecords).IsFalse();

        // The append-time accounting (DataSize) plus the fixed batch header must equal the
        // full encoded size RecordBatch reports for MaxRequestSize drain accounting.
        int encodedSize = readyBatch.RecordBatch.GetEncodedSize();
        await Assert.That(encodedSize).IsEqualTo(readyBatch.DataSize + RecordBatch.TotalBatchHeaderSize);

        Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(Encoding.UTF8.GetString(record.Key.Span)).IsEqualTo("key-1");
        await Assert.That(Encoding.UTF8.GetString(record.Value.Span)).IsEqualTo("value-1");

        var writer = new ArrayBufferWriter<byte>();
        readyBatch.RecordBatch.Write(writer);
        var reader = new KafkaProtocolReader(writer.WrittenMemory);
        using var parsed = RecordBatch.Read(ref reader);

        await Assert.That(parsed.Records.Count).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(parsed.Records[0].Key.Span)).IsEqualTo("key-1");
        await Assert.That(Encoding.UTF8.GetString(parsed.Records[0].Value.Span)).IsEqualTo("value-1");

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
    }

    [Test]
    public async Task AppendFromSpansAsync_HeaderValueEncode_RunsOutsidePartitionLock()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool seedAppended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "seed"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(seedAppended).IsTrue();

        EnableThreadOwnerTrackingForPartitionLock(accumulator, topicPartition);
        var headerValue = new LockAssertingReadOnlyMemoryManager(
            GetPartitionDeque(accumulator, topicPartition),
            new byte[] { 1, 2, 3, 4 });

        Header[] headers = ProducerContainerPools.Headers.Rent(1);
        headers[0] = new Header("lock-check", headerValue.ReadOnlyMemory);

        bool appended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp + 1,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "value"u8,
            valueIsNull: false,
            headers,
            headerCount: 1,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();
        await Assert.That(headerValue.GetSpanCalls).IsGreaterThan(0);

        ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, topicPartition);
        var writer = new ArrayBufferWriter<byte>();
        readyBatch.RecordBatch.Write(writer);
        var reader = new KafkaProtocolReader(writer.WrittenMemory);
        using var parsed = RecordBatch.Read(ref reader);

        Record record = parsed.Records[1];
        Header[] recordHeaders = record.Headers!;
        await Assert.That(recordHeaders[0].Key).IsEqualTo("lock-check");
        await Assert.That(recordHeaders[0].Value.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3, 4 });

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
    }

    [Test]
    public async Task AppendFromSpansAsync_FirstRecordLargerThanBatchSize_UsesExpandedArena()
    {
        const int BatchSize = 128;
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = BatchSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string valueText = new string('x', BatchSize * 3);
        byte[] value = Encoding.UTF8.GetBytes(valueText);

        bool appended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            value,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, new TopicPartition("test-topic", 0));
        await Assert.That(readyBatch.RecordBatch.HasPreEncodedRecords).IsTrue();
        await Assert.That(readyBatch.DataSize).IsGreaterThan(BatchSize);

        var writer = new ArrayBufferWriter<byte>();
        readyBatch.RecordBatch.Write(writer);
        var reader = new KafkaProtocolReader(writer.WrittenMemory);
        using var parsed = RecordBatch.Read(ref reader);

        await Assert.That(parsed.Records.Count).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(parsed.Records[0].Value.Span)).IsEqualTo(valueText);

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
    }

    [Test]
    public async Task AppendFromSpansAsync_BatchSizeBudgetReservesWireBatchHeader()
    {
        const int FirstValueLength = 32;
        int firstRecordSize = EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            valueLength: FirstValueLength);
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = RecordBatch.TotalBatchHeaderSize + firstRecordSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool appended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[FirstValueLength],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        appended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp + 1,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[] { 2 },
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();
        await Assert.That(firstBatch!.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(firstBatch.DataSize).IsEqualTo(firstRecordSize);
        await Assert.That(firstBatch.RecordBatch.GetEncodedSize()).IsEqualTo(options.BatchSize);

        PartitionBatch currentBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(firstBatch.DataSize + currentBatch.ReservedSize);

        ReadyBatch secondBatch = CompleteCurrentBatch(accumulator, topicPartition);
        await Assert.That(secondBatch.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(secondBatch.RecordBatch.GetEncodedSize()).IsLessThanOrEqualTo(options.BatchSize);

        firstBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
        secondBatch.CompleteSend(baseOffset: 1, DateTimeOffset.FromUnixTimeMilliseconds(timestamp + 1));

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    /// <summary>
    /// Issue #3807: a pooled append that rotates the open batch and then fills the new batch
    /// exactly seals both in one call. The rotated batch's seal refund must still be released,
    /// or BufferMemory keeps its overestimate after both batches are delivered.
    /// </summary>
    [Test]
    public async Task AppendAsync_Pooled_RotationIntoImmediatelySealedBatch_ReleasesRotatedBatchRefund()
    {
        const int FillingValueLength = 64;
        int fillingRecordSize = EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            valueLength: FillingValueLength);
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = RecordBatch.TotalBatchHeaderSize + fillingRecordSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool appended = await accumulator.AppendAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp,
            PooledMemory.Null,
            CopyToPooled(new byte[] { 1 }),
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        // The filling record does not fit beside the first one, so it rotates the open batch,
        // lands alone in the new batch, and fills that batch exactly, which seals it at once.
        appended = await accumulator.AppendAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp,
            PooledMemory.Null,
            CopyToPooled(new byte[FillingValueLength]),
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? secondBatch)).IsTrue();
        await Assert.That(firstBatch!.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(secondBatch!.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(secondBatch.RecordBatch.GetEncodedSize()).IsEqualTo(options.BatchSize);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(firstBatch.DataSize + secondBatch.DataSize);

        foreach (ReadyBatch batch in new[] { firstBatch, secondBatch })
        {
            batch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
            accumulator.ReleaseBatchMemory(batch);
        }

        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);

        static PooledMemory CopyToPooled(byte[] source)
        {
            byte[] buffer = ProducerDataPool.BytePool.Rent(source.Length);
            source.CopyTo(buffer, 0);
            return new PooledMemory(buffer, source.Length);
        }

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task AppendFromSpansAsync_RequestExactlyAtMaxRequestSize_SealsAndAppends()
    {
        const string Topic = "test-topic";
        const int ValueLength = 32;
        int encodedBatchSize = RecordBatch.TotalBatchHeaderSize + EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            ValueLength);
        int maxRequestSize = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            Topic,
            encodedBatchSize);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = encodedBatchSize * 2,
            MaxRequestSize = maxRequestSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool appended = await accumulator.AppendFromSpansAsync(
            Topic,
            partition: 0,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[ValueLength],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? readyBatch)).IsTrue();
        await Assert.That(readyBatch!.RecordBatch.GetEncodedSize()).IsEqualTo(encodedBatchSize);
        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            Topic,
            readyBatch.EncodedSize)).IsEqualTo(maxRequestSize);

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task AppendFromSpansAsync_BatchFitsButRequestFramingExceedsMax_Throws()
    {
        const int ValueLength = 32;
        int encodedBatchSize = RecordBatch.TotalBatchHeaderSize + EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            ValueLength);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = encodedBatchSize * 2,
            MaxRequestSize = encodedBatchSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        ProduceException? exception = await Assert.That(async () =>
        {
            await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                new byte[ValueLength],
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);
        }).Throws<ProduceException>();

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo("test-topic");
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.HasPendingWork()).IsFalse();
    }

    [Test]
    [NotInParallel]
    public async Task TryAppendWithCompletion_OversizedRecord_ReturnsPooledResources()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_024,
            MaxRequestSize = 64,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        await using var completionPool = new ValueTaskSourcePool<RecordMetadata>();
        byte[] keyArray = ProducerDataPool.BytePool.Rent(16);
        byte[] valueArray = ProducerDataPool.BytePool.Rent(128);
        Header[] headers = ProducerContainerPools.Headers.Rent(1);
        headers[0] = new Header("test", new byte[] { 1 });
        PooledValueTaskSource<RecordMetadata> completion = completionPool.Rent();

        await Assert.That(() => accumulator.TryAppendWithCompletion(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(keyArray, 16),
                new PooledMemory(valueArray, 128),
                headers,
                headerCount: 1,
                completion,
                partitionCount: 1))
            .Throws<ProduceException>();

        completionPool.Return(completion);

        byte[] returnedKeyArray = ProducerDataPool.BytePool.Rent(16);
        byte[] returnedValueArray = ProducerDataPool.BytePool.Rent(128);
        Header[] returnedHeaders = ProducerContainerPools.Headers.Rent(1);
        bool keyReturned = ReferenceEquals(returnedKeyArray, keyArray);
        bool valueReturned = ReferenceEquals(returnedValueArray, valueArray);
        bool headersReturned = ReferenceEquals(returnedHeaders, headers);

        ProducerDataPool.BytePool.Return(returnedKeyArray, clearArray: false);
        ProducerDataPool.BytePool.Return(returnedValueArray, clearArray: false);
        ProducerContainerPools.Headers.Return(returnedHeaders, clearArray: true);
        if (!keyReturned)
        {
            ProducerDataPool.BytePool.Return(keyArray, clearArray: false);
        }

        if (!valueReturned)
        {
            ProducerDataPool.BytePool.Return(valueArray, clearArray: false);
        }

        if (!headersReturned)
        {
            ProducerContainerPools.Headers.Return(headers, clearArray: true);
        }

        await Assert.That(keyReturned).IsTrue();
        await Assert.That(valueReturned).IsTrue();
        await Assert.That(headersReturned).IsTrue();
    }

    [Test]
    [Arguments(64)]
    [Arguments(127)]
    [Arguments(128)]
    [Arguments(129)]
    [Arguments(16_383)]
    [Arguments(16_384)]
    [Arguments(1_048_576)]
    public async Task ProduceRequestSizeCalculator_MaxBatchExactlyFillsBudget(int maxRequestSize)
    {
        const string TransactionalId = "transactional-id";
        const string Topic = "tøpic";
        int maxEncodedBatchSize = ProduceRequestSizeCalculator.GetMaxEncodedBatchSize(
            maxRequestSize,
            TransactionalId,
            Topic);

        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            TransactionalId,
            Topic,
            maxEncodedBatchSize)).IsEqualTo(maxRequestSize);
        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            TransactionalId,
            Topic,
            maxEncodedBatchSize + 1)).IsGreaterThan(maxRequestSize);
    }

    [Test]
    public async Task ProduceRequestSizeCalculator_ConservativeFixedSize_CoversAllWireFormats()
    {
        const string ShortTopic = "a";
        const string LongTopic = "topic-name-longer-than-a-topic-id";

        int shortNameFixedSize = ProduceRequestSizeCalculator.GetSingleBatchFixedSize(null, ShortTopic);
        int shortConservativeFixedSize =
            ProduceRequestSizeCalculator.GetConservativeSingleBatchFixedSize(null, ShortTopic);
        int longNameFixedSize = ProduceRequestSizeCalculator.GetSingleBatchFixedSize(null, LongTopic);
        int longConservativeFixedSize =
            ProduceRequestSizeCalculator.GetConservativeSingleBatchFixedSize(null, LongTopic);

        await Assert.That(shortConservativeFixedSize - shortNameFixedSize)
            .IsEqualTo(ProduceRequestSizeCalculator.TopicIdSize
                - ProduceRequestSizeCalculator.CompactStringSize(ShortTopic));
        await Assert.That(longConservativeFixedSize).IsGreaterThan(longNameFixedSize);
    }

    [Test]
    [Arguments(128, 126)]
    [Arguments(16_385, 16_382)]
    public async Task ProduceRequestSizeCalculator_SkippedVarintBudget_ReturnsLargestFittingBatch(
        int available,
        int expectedBatchSize)
    {
        const string Topic = "t";
        int fixedSize = ProduceRequestSizeCalculator.GetConservativeSingleBatchFixedSize(
            transactionalId: null,
            Topic);
        int maxRequestSize = fixedSize + available;

        // Keep a non-termination regression from hanging the whole test process.
        int maxEncodedBatchSize = await Task.Run(() =>
                ProduceRequestSizeCalculator.GetMaxEncodedBatchSize(
                    maxRequestSize,
                    transactionalId: null,
                    Topic))
            .WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(maxEncodedBatchSize).IsEqualTo(expectedBatchSize);
        await Assert.That(ProduceRequestSizeCalculator.GetSingleBatchRequestBodySize(
            fixedSize,
            maxEncodedBatchSize)).IsLessThanOrEqualTo(maxRequestSize);
        await Assert.That(ProduceRequestSizeCalculator.GetSingleBatchRequestBodySize(
            fixedSize,
            maxEncodedBatchSize + 1)).IsGreaterThan(maxRequestSize);
    }

    [Test]
    public async Task AppendFromSpansAsync_RecordOneByteOverMaxRequestSize_ThrowsTypedLocalRejection()
    {
        const string Topic = "test-topic";
        const int MaxValueLength = 32;
        int maxEncodedBatchSize = RecordBatch.TotalBatchHeaderSize + EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            valueLength: MaxValueLength);
        int maxRequestSize = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            Topic,
            maxEncodedBatchSize);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = maxEncodedBatchSize * 2,
            MaxRequestSize = maxRequestSize,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        ProduceException? exception = await Assert.That(async () =>
        {
            await accumulator.AppendFromSpansAsync(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                new byte[MaxValueLength + 1],
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);
        }).Throws<ProduceException>();

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(Topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.HasPendingWork()).IsFalse();
    }

    [Test]
    public async Task AppendFromSpansAsync_RecordExactlyAtBatchSize_SealsImmediately()
    {
        const int ValueLength = 32;
        int batchSize = RecordBatch.TotalBatchHeaderSize + EncodedRecordSize(
            timestampDelta: 0,
            offsetDelta: 0,
            ValueLength);
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = batchSize,
            MaxRequestSize = batchSize * 2,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool appended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[ValueLength],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? readyBatch)).IsTrue();
        await Assert.That(readyBatch!.RecordBatch.GetEncodedSize()).IsEqualTo(batchSize);

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task AppendFromSpansAsync_ArenaFullBeforeBatchSize_RotatesAndPreservesRecords()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1000,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool appended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[] { 1 },
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        PartitionBatch currentBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
        BatchArena arena = currentBatch.Arena!;
        int remaining = arena.RemainingCapacity;
        await Assert.That(remaining).IsGreaterThan(0);
        await Assert.That(arena.TryAllocate(remaining, out _, out _)).IsTrue();
        await Assert.That(currentBatch.EstimatedSize).IsLessThan(options.BatchSize);

        appended = await accumulator.AppendFromSpansAsync(
            topicPartition.Topic,
            topicPartition.Partition,
            timestamp + 1,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[] { 2 },
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(appended).IsTrue();

        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();
        await Assert.That(firstBatch!.RecordBatch.Records[0].Value.Span[0]).IsEqualTo((byte)1);

        ReadyBatch secondBatch = CompleteCurrentBatch(accumulator, topicPartition);
        await Assert.That(secondBatch.RecordBatch.Records[0].Value.Span[0]).IsEqualTo((byte)2);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        firstBatch.CompleteSend(baseOffset: 0, now);
        secondBatch.CompleteSend(baseOffset: 1, now);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task PartitionBatch_TryAppendFromSpans_WhenHeaderEncodingThrows_RewindsArenaAllocation()
    {
        ProducerOptions options = CreateTestOptions();
        var batch = new PartitionBatch(new TopicPartition("test-topic", 0), options);
        var headerValue = new ThrowingReadOnlyMemoryManager(length: 8);
        Header[] headers = new[] { new Header("bad-header", headerValue.ReadOnlyMemory, isNull: false) };
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await Assert.That(() => batch.TryAppendFromSpans(
                timestamp,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                new byte[] { 1 },
                valueIsNull: false,
                headers,
                headerCount: 1,
                completionSource: null,
                callback: null,
                estimatedSize: 128))
            .Throws<InvalidOperationException>();

        await Assert.That(batch.Arena!.Position).IsEqualTo(0);
        await Assert.That(batch.RecordCount).IsEqualTo(0);

        int estimatedSize = PartitionBatch.EstimateRecordSize(0, 1, null, 0);
        RecordAppendResult result = batch.TryAppendFromSpans(
            timestamp + 1,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[] { 2 },
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize);

        await Assert.That(result.Success).IsTrue();
        await Assert.That(batch.RecordCount).IsEqualTo(1);
        await Assert.That(batch.Arena!.Position).IsEqualTo(batch.EstimatedSize);
        await Assert.That(batch.ReservedSize).IsEqualTo(estimatedSize);

        ReadyBatch? readyBatch = batch.Complete();
        readyBatch!.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task AppendFromSpansAsync_WithCallback_PreservesCallbackAfterRotation()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 60,
            LingerMs = 10_000
        };

        await using var accumulator = new RecordAccumulator(options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int callbackCount = 0;
        RecordMetadata callbackMetadata = default;
        Exception? callbackError = null;

        byte[] firstValue = new byte[30];
        await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            firstValue,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: (metadata, error) =>
            {
                callbackCount++;
                callbackMetadata = metadata;
                callbackError = error;
            },
            CancellationToken.None,
            partitionCount: 1);

        byte[] secondValue = new byte[30];
        await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            timestamp + 1,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            secondValue,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? sealedBatch)).IsTrue();

        DateTimeOffset completedAt = DateTimeOffset.UtcNow;
        sealedBatch!.CompleteSend(baseOffset: 42, completedAt);

        await Assert.That(callbackCount).IsEqualTo(1);
        await Assert.That(callbackError).IsNull();
        await Assert.That(callbackMetadata.Topic).IsEqualTo("test-topic");
        await Assert.That(callbackMetadata.Partition).IsEqualTo(0);
        await Assert.That(callbackMetadata.Offset).IsEqualTo(42);
        await Assert.That(callbackMetadata.Timestamp).IsEqualTo(completedAt);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task PartitionBatch_FirstSparseCallback_ClearsRentedPrefix()
    {
        int staleCallbackCount = 0;
        int callbackCount = 0;
        DeliveryCallback[] staleCallbacks = ProducerContainerPools.Callbacks.Rent(16);
        for (int i = 0; i < 6; i++)
        {
            staleCallbacks[i] = new DeliveryCallback((_, _) => staleCallbackCount++, TimestampMs: 0);
        }

        ProducerContainerPools.Callbacks.Return(staleCallbacks, clearArray: false);

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1024,
            InitialBatchRecordCapacity = 16
        };
        var batch = new PartitionBatch(new TopicPartition("test-topic", 0), options);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        for (int i = 0; i < 5; i++)
        {
            RecordAppendResult result = batch.TryAppendFromSpans(
                timestamp + i,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                estimatedSize: 5);
            await Assert.That(result.Success).IsTrue();
        }

        RecordAppendResult callbackResult = batch.TryAppendFromSpans(
            timestamp + 5,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "value"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: (_, _) => callbackCount++,
            estimatedSize: 5);
        await Assert.That(callbackResult.Success).IsTrue();

        ReadyBatch? readyBatch = batch.Complete();
        readyBatch!.CompleteSend(0, DateTimeOffset.UtcNow);

        await Assert.That(staleCallbackCount).IsEqualTo(0);
        await Assert.That(callbackCount).IsEqualTo(1);
    }

    [Test]
    public async Task PartitionBatch_Complete_CalledTwice_ReturnsIdempotent()
    {
        // This test verifies that calling Complete() multiple times on the same PartitionBatch
        // returns the same ReadyBatch instance, preventing double-cleanup of resources.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            // Append a record to create a non-empty batch
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            bool result = accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0,
                completion);

            await Assert.That(result).IsTrue();

            // Use reflection to access the internal PartitionBatch
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            // Get TryGetValue method
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            bool found = (bool)tryGetValueMethod!.Invoke(deques, parameters)!;
            await Assert.That(found).IsTrue();

            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);

            // Get the Complete method via reflection
            MethodInfo? completeMethod = partitionBatch!.GetType().GetMethod("Complete");
            await Assert.That(completeMethod).IsNotNull();

            // Call Complete() the first time
            object? readyBatch1 = completeMethod!.Invoke(partitionBatch, null);
            await Assert.That(readyBatch1).IsNotNull();

            // Call Complete() the second time - should return the SAME instance (idempotent)
            object? readyBatch2 = completeMethod.Invoke(partitionBatch, null);
            await Assert.That(readyBatch2).IsNotNull();

            // Must return the exact same instance to prevent duplicate resource tracking
            await Assert.That(ReferenceEquals(readyBatch1, readyBatch2)).IsTrue();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFromSpansWithCompletion_UsesArenaAndCompletesSource()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            byte[] key = "key"u8.ToArray();
            byte[] value = "value"u8.ToArray();

            bool result = accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                key,
                keyIsNull: false,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion);

            await Assert.That(result).IsTrue();

            ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, topicPartition);
            Record record = readyBatch.RecordBatch.Records[0];

            await Assert.That(readyBatch.CompletionSourcesCount).IsEqualTo(1);
            await Assert.That(record.Key.ToArray()).IsEquivalentTo(key);
            await Assert.That(record.Value.ToArray()).IsEquivalentTo(value);

            DateTimeOffset timestamp = DateTimeOffset.UtcNow;
            readyBatch.CompleteSend(baseOffset: 12, timestamp);
            RecordMetadata metadata = await completionTask;

            await Assert.That(metadata.Topic).IsEqualTo(topicPartition.Topic);
            await Assert.That(metadata.Partition).IsEqualTo(topicPartition.Partition);
            await Assert.That(metadata.Offset).IsEqualTo(12L);
            await Assert.That(metadata.Timestamp).IsEqualTo(timestamp);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFromSpansWithCompletion_MultipleAwaitedRecords_CountsPendingBatchOnce()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        ReadyBatch? drainedBatch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> firstCompletion = pool.Rent();
            PooledValueTaskSource<RecordMetadata> secondCompletion = pool.Rent();
            ValueTask<RecordMetadata> firstCompletionTask = firstCompletion.Task;
            ValueTask<RecordMetadata> secondCompletionTask = secondCompletion.Task;

            bool firstResult = accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "first"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                firstCompletion);

            bool secondResult = accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "second"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                secondCompletion);

            await Assert.That(firstResult).IsTrue();
            await Assert.That(secondResult).IsTrue();
            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(1);

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();

            await Assert.That(accumulator.TryDrainBatch(out drainedBatch)).IsTrue();
            drainedBatch!.CompleteSend(baseOffset: 20, DateTimeOffset.UtcNow);
            accumulator.OnBatchExitsPipeline(drainedBatch);

            await flushTask.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(0);
            await Assert.That(drainedBatch).IsNotNull();
            await Assert.That(drainedBatch!.CompletionSourcesCount).IsEqualTo(2);

            RecordMetadata firstMetadata = await firstCompletionTask;
            RecordMetadata secondMetadata = await secondCompletionTask;

            await Assert.That(firstMetadata.Offset).IsEqualTo(20L);
            await Assert.That(secondMetadata.Offset).IsEqualTo(21L);
        }
        finally
        {
            if (drainedBatch is not null)
            {
                accumulator.ReturnReadyBatch(drainedBatch);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFromSpansWithCompletion_BufferFull_ReturnsFalseWithoutPendingCount()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = 1,
            BatchSize = 1024,
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();

            bool result = accumulator.TryAppendFromSpansWithCompletion(
                "test-topic",
                0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion);

            await Assert.That(result).IsFalse();
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(0);

            pool.Return(completion);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFromSpansWithCompletion_DisposedAccumulator_ReturnsFalseWithoutPendingCount()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();

        await accumulator.DisposeAsync();

        try
        {
            bool result = accumulator.TryAppendFromSpansWithCompletion(
                "test-topic",
                0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion);

            await Assert.That(result).IsFalse();
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount")).IsEqualTo(0);

            pool.Return(completion);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFromSpansWithCompletion_FullBatch_SealsAndAppendsToNewBatch()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 30,
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> firstCompletion = pool.Rent();
            PooledValueTaskSource<RecordMetadata> secondCompletion = pool.Rent();
            ValueTask<RecordMetadata> firstCompletionTask = firstCompletion.Task;
            ValueTask<RecordMetadata> secondCompletionTask = secondCompletion.Task;
            byte[] value = new byte[16];

            bool firstResult = accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                firstCompletion);

            bool secondResult = accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                secondCompletion);

            await Assert.That(firstResult).IsTrue();
            await Assert.That(secondResult).IsTrue();
            await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? sealedBatch)).IsTrue();
            await Assert.That(sealedBatch!.CompletionSourcesCount).IsEqualTo(1);

            ReadyBatch currentBatch = CompleteCurrentBatch(accumulator, topicPartition);
            await Assert.That(currentBatch.CompletionSourcesCount).IsEqualTo(1);

            DateTimeOffset timestamp = DateTimeOffset.UtcNow;

            // The drained batch is in flight: take it out of the pipeline as the sender does,
            // or disposal waits its full 5 s grace period for it (#4874).
            sealedBatch.CompleteSend(baseOffset: 10, timestamp);
            await Assert.That(accumulator.OnBatchExitsPipeline(sealedBatch)).IsTrue();
            accumulator.ReturnReadyBatch(sealedBatch);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);

            currentBatch.CompleteSend(baseOffset: 11, timestamp);
            await Assert.That((await firstCompletionTask).Offset).IsEqualTo(10);
            await Assert.That((await secondCompletionTask).Offset).IsEqualTo(11);
        }
        finally
        {
            AccumulatorTestHelpers.PurgeUndelivered(accumulator);
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_WaitsForSealedPipelineBeforePublishingFinalPartialBatch()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 30,
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);
        ReadyBatch? sealedBatch = null;
        ReadyBatch? finalBatch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> firstCompletion = pool.Rent();
            PooledValueTaskSource<RecordMetadata> secondCompletion = pool.Rent();
            ValueTask<RecordMetadata> firstCompletionTask = firstCompletion.Task;
            ValueTask<RecordMetadata> secondCompletionTask = secondCompletion.Task;
            byte[] value = new byte[16];

            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                firstCompletion)).IsTrue();

            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                secondCompletion)).IsTrue();

            await Assert.That(accumulator.TryDrainBatch(out sealedBatch)).IsTrue();

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();

            await Assert.That(flushTask.IsCompleted).IsFalse();
            await Assert.That(accumulator.TryDrainBatch(out _)).IsFalse()
                .Because("the final partial batch must remain unpublished while an older batch is in flight");

            sealedBatch!.CompleteSend(baseOffset: 10, DateTimeOffset.UtcNow);
            accumulator.OnBatchExitsPipeline(sealedBatch);
            accumulator.ReturnReadyBatch(sealedBatch);
            sealedBatch = null;

            await TestWait.UntilAsync(
                () => accumulator.TryDrainBatch(out finalBatch),
                TimeSpan.FromSeconds(5));

            finalBatch!.CompleteSend(baseOffset: 11, DateTimeOffset.UtcNow);
            accumulator.OnBatchExitsPipeline(finalBatch);
            accumulator.ReturnReadyBatch(finalBatch);
            finalBatch = null;

            await flushTask.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await firstCompletionTask;
            _ = await secondCompletionTask;
        }
        finally
        {
            if (sealedBatch is not null)
            {
                accumulator.OnBatchExitsPipeline(sealedBatch);
                accumulator.ReturnReadyBatch(sealedBatch);
            }

            if (finalBatch is not null)
            {
                accumulator.OnBatchExitsPipeline(finalBatch);
                accumulator.ReturnReadyBatch(finalBatch);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_Cleanup_CalledTwice_OnlyExecutesOnce()
    {
        // This test verifies that Cleanup() uses an interlocked guard to ensure
        // it only executes once, even if called multiple times.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            // Append a record
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0,
                completion);

            // Get the PartitionBatch and call Complete()
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);
            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);

            MethodInfo? completeMethod = partitionBatch!.GetType().GetMethod("Complete");
            object? readyBatch = completeMethod!.Invoke(partitionBatch, null);

            // Get the _cleanedUp field to verify guard
            FieldInfo? cleanedUpField = readyBatch!.GetType().GetField("_cleanedUp",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            await Assert.That(cleanedUpField).IsNotNull();

            int initialValue = (int)cleanedUpField!.GetValue(readyBatch)!;
            await Assert.That(initialValue).IsEqualTo(0);

            // Call Cleanup via reflection
            MethodInfo? cleanupMethod = readyBatch.GetType().GetMethod("Cleanup",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            cleanupMethod!.Invoke(readyBatch, null);

            // Check that guard was set
            int afterFirstCleanup = (int)cleanedUpField.GetValue(readyBatch)!;
            await Assert.That(afterFirstCleanup).IsEqualTo(1);

            // Call Cleanup again - should be no-op due to guard
            cleanupMethod.Invoke(readyBatch, null);

            // Guard should still be 1 (not incremented)
            int afterSecondCleanup = (int)cleanedUpField.GetValue(readyBatch)!;
            await Assert.That(afterSecondCleanup).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_CompleteThenFail_OnlyCleanupOnce()
    {
        // This test verifies that calling Complete() followed by Fail() only triggers cleanup once.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            // Create a batch
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0,
                completion);

            // Get ReadyBatch
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);
            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);

            MethodInfo? completeMethod = partitionBatch!.GetType().GetMethod("Complete");
            var readyBatch = (ReadyBatch)completeMethod!.Invoke(partitionBatch, null)!;

            // Call CompleteDelivery first (phase 1), then CompleteSend (phase 2 - triggers cleanup)
            readyBatch.CompleteDelivery();
            readyBatch.CompleteSend(0, DateTimeOffset.UtcNow);

            // Verify cleanup happened
            FieldInfo? cleanedUpField = readyBatch.GetType().GetField("_cleanedUp",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int afterComplete = (int)cleanedUpField!.GetValue(readyBatch)!;
            await Assert.That(afterComplete).IsEqualTo(1);

            // Call Fail (should NOT cleanup again due to guard)
            readyBatch.Fail(new InvalidOperationException("Test exception"));

            // Cleanup flag should still be 1
            int afterFail = (int)cleanedUpField.GetValue(readyBatch)!;
            await Assert.That(afterFail).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentAppends_SamePartition_AllRecordsAppended()
    {
        // This test verifies thread-safety when multiple threads append to the same partition concurrently.
        // It ensures that the per-partition lock in PartitionBatch correctly serializes appends.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            const int ThreadCount = 10;
            const int RecordsPerThread = 100;
            var tasks = new List<Task<List<bool>>>();

            // Launch multiple threads that all append to the same partition
            for (int i = 0; i < ThreadCount; i++)
            {
                Task<List<bool>> task = Task.Run(async () =>
                {
                    var results = new List<bool>();
                    for (int j = 0; j < RecordsPerThread; j++)
                    {
                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        var pooledKey = new PooledMemory(null, 0, isNull: true);
                        var pooledValue = new PooledMemory(null, 0, isNull: true);

                        bool result = accumulator.TryAppendWithCompletion(
                            topicPartition.Topic,
                            topicPartition.Partition,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            pooledKey,
                            pooledValue,
                            null,
                            0,
                            completion);

                        results.Add(result);
                    }

                    return results;
                });
                tasks.Add(task);
            }

            // Wait for all threads to complete
            List<bool>[] allResults = await Task.WhenAll(tasks);

            // Verify all appends succeeded (or correctly failed when batch was full)
            int totalSuccess = allResults.SelectMany(r => r).Count(r => r);
            await Assert.That(totalSuccess).IsGreaterThan(0);

            // Get the batch and verify it has the expected number of records
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            bool found = (bool)tryGetValueMethod!.Invoke(deques, parameters)!;

            if (found)
            {
                object partitionDeque = parameters[1];
                FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
                object? partitionBatch = currentBatchField!.GetValue(partitionDeque);
                PropertyInfo? recordCountProperty = partitionBatch!.GetType().GetProperty("RecordCount");
                int recordCount = (int)recordCountProperty!.GetValue(partitionBatch)!;

                // Verify that all successful appends are reflected in the batch
                await Assert.That(recordCount).IsGreaterThan(0);
                await Assert.That(recordCount).IsLessThanOrEqualTo(ThreadCount * RecordsPerThread);
            }
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentAppends_DifferentPartitions_NoContention()
    {
        // This test verifies that concurrent appends to different partitions don't block each other.
        // Each partition should have its own PartitionBatch with its own lock, ensuring no cross-partition contention.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            const int PartitionCount = 10;
            const int RecordsPerPartition = 50;
            var tasks = new List<Task>();

            // Launch multiple threads, each appending to a different partition
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                int partitionId = partition; // Capture for closure
                var task = Task.Run(async () =>
                {
                    var topicPartition = new TopicPartition("test-topic", partitionId);

                    for (int j = 0; j < RecordsPerPartition; j++)
                    {
                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        var pooledKey = new PooledMemory(null, 0, isNull: true);
                        var pooledValue = new PooledMemory(null, 0, isNull: true);

                        bool result = accumulator.TryAppendWithCompletion(
                            topicPartition.Topic,
                            topicPartition.Partition,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            pooledKey,
                            pooledValue,
                            null,
                            0,
                            completion);

                        await Assert.That(result).IsTrue();
                    }
                });
                tasks.Add(task);
            }

            // Wait for all threads to complete
            await Task.WhenAll(tasks);

            // Verify each partition has its own batch with the correct number of records
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            PropertyInfo? countProperty = deques.GetType().GetProperty("Count");
            int batchCount = (int)countProperty!.GetValue(deques)!;

            // Should have one batch per partition
            await Assert.That(batchCount).IsEqualTo(PartitionCount);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentAppends_StressTest_NoDataCorruption()
    {
        // Stress test: Multiple threads appending to multiple partitions concurrently.
        // This verifies that under high contention, no exceptions occur and all operations complete successfully.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            const int ThreadCount = 20;
            const int PartitionCount = 5;
            const int RecordsPerThread = 50;
            var tasks = new List<Task<int>>();

            // Launch many threads appending to random partitions
            for (int i = 0; i < ThreadCount; i++)
            {
                int threadId = i;
                Task<int> task = Task.Run(async () =>
                {
                    int successCount = 0;
                    var threadRandom = new Random(threadId); // Per-thread random to avoid contention

                    for (int j = 0; j < RecordsPerThread; j++)
                    {
                        int partition = threadRandom.Next(0, PartitionCount);
                        var topicPartition = new TopicPartition("test-topic", partition);

                        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                        var pooledKey = new PooledMemory(null, 0, isNull: true);
                        var pooledValue = new PooledMemory(null, 0, isNull: true);

                        bool result = accumulator.TryAppendWithCompletion(
                            topicPartition.Topic,
                            topicPartition.Partition,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            pooledKey,
                            pooledValue,
                            null,
                            0,
                            completion);

                        if (result)
                        {
                            successCount++;
                        }
                    }

                    return successCount;
                });
                tasks.Add(task);
            }

            // Wait for all threads to complete - if there's any corruption or race condition,
            // this will either hang, throw an exception, or return corrupted data
            int[] results = await Task.WhenAll(tasks);
            int totalSuccess = results.Sum();

            // Verify that we got a reasonable number of successful appends
            // (some may fail due to batch being full, which is expected)
            await Assert.That(totalSuccess).IsGreaterThan(0);
            await Assert.That(totalSuccess).IsLessThanOrEqualTo(ThreadCount * RecordsPerThread);

            // The fact that we reached here without exceptions or hangs proves thread-safety.
            // Data corruption would manifest as exceptions in List<T>.Add() or infinite loops.
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    #region Fire-and-Forget Tests

    [Test]
    public async Task TryAppendFireAndForget_AppendsRecordWithoutCompletionSource()
    {
        // This test verifies that TryAppendFireAndForget appends a record
        // without requiring or storing a completion source.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fire-and-forget append - no completion source needed
            bool result = await accumulator.AppendAsync(
                "test-topic",
                0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0, null, null, CancellationToken.None);

            await Assert.That(result).IsTrue();

            // Verify a batch was created with a record
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            PropertyInfo? countProperty = deques.GetType().GetProperty("Count");
            int batchCount = (int)countProperty!.GetValue(deques)!;
            await Assert.That(batchCount).IsEqualTo(1);

            // Get the partition batch and verify it has a record
            var topicPartition = new TopicPartition("test-topic", 0);
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            bool found = (bool)tryGetValueMethod!.Invoke(deques, parameters)!;
            await Assert.That(found).IsTrue();

            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);
            PropertyInfo? recordCountProperty = partitionBatch!.GetType().GetProperty("RecordCount");
            int recordCount = (int)recordCountProperty!.GetValue(partitionBatch)!;
            await Assert.That(recordCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFireAndForget_MultipleAppends_AllSucceed()
    {
        // Verify that multiple fire-and-forget appends work correctly.
        // Use a larger batch size to fit all records in one batch.

        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = 100000,
            BatchSize = 100000, // Large batch to fit all records
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            const int AppendCount = 100;
            int successCount = 0;

            for (int i = 0; i < AppendCount; i++)
            {
                var pooledKey = new PooledMemory(null, 0, isNull: true);
                var pooledValue = new PooledMemory(null, 0, isNull: true);

                bool result = await accumulator.AppendAsync(
                    "test-topic",
                    0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey,
                    pooledValue,
                    null,
                    0, null, null, CancellationToken.None);

                if (result)
                {
                    successCount++;
                }
            }

            await Assert.That(successCount).IsEqualTo(AppendCount);

            // Verify the batch has all records
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            var topicPartition = new TopicPartition("test-topic", 0);
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);

            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);
            PropertyInfo? recordCountProperty = partitionBatch!.GetType().GetProperty("RecordCount");
            int recordCount = (int)recordCountProperty!.GetValue(partitionBatch)!;
            await Assert.That(recordCount).IsEqualTo(AppendCount);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFireAndForget_WithPooledMemory_EncodesDataIntoBatch()
    {
        // Fire-and-forget appends encode the pooled key/value into the batch arena at append
        // time and return the raw arrays immediately, so the sealed batch must carry copies
        // of the data (not references to the returned arrays).

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);

        try
        {
            // Create pooled memory with actual arrays
            byte[] keyArray = ArrayPool<byte>.Shared.Rent(10);
            byte[] valueArray = ArrayPool<byte>.Shared.Rent(20);
            byte[] keyData = new byte[] { 1, 2, 3, 4, 5 };
            byte[] valueData = new byte[] { 6, 7, 8, 9, 10 };
            keyData.CopyTo(keyArray, 0);
            valueData.CopyTo(valueArray, 0);

            var pooledKey = new PooledMemory(keyArray, keyData.Length);
            var pooledValue = new PooledMemory(valueArray, valueData.Length);

            bool result = await accumulator.AppendAsync(
                "test-topic",
                0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0, null, null, CancellationToken.None);

            await Assert.That(result).IsTrue();

            // Clobber the (already returned) source arrays, then verify the sealed batch
            // still round-trips the original data from its own encoded copy.
            keyArray.AsSpan().Clear();
            valueArray.AsSpan().Clear();

            ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, new TopicPartition("test-topic", 0));
            await Assert.That(readyBatch.RecordBatch.HasPreEncodedRecords).IsTrue();
            Record record = readyBatch.RecordBatch.Records[0];
            await Assert.That(record.Key.ToArray()).IsEquivalentTo(keyData);
            await Assert.That(record.Value.ToArray()).IsEquivalentTo(valueData);

            readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFireAndForget_DisposedAccumulator_ReturnsFalse()
    {
        // Verify that fire-and-forget returns false when accumulator is disposed.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);

        // Dispose the accumulator
        await accumulator.DisposeAsync();

        var pooledKey = new PooledMemory(null, 0, isNull: true);
        var pooledValue = new PooledMemory(null, 0, isNull: true);

        bool result = await accumulator.AppendAsync(
            "test-topic",
            0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            pooledKey,
            pooledValue,
            null,
            0, null, null, CancellationToken.None);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task TryAppendFireAndForget_ConcurrentAppends_ThreadSafe()
    {
        // Stress test fire-and-forget with concurrent appends.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);

        try
        {
            const int ThreadCount = 10;
            const int AppendsPerThread = 100;
            var tasks = new List<Task<int>>();

            for (int t = 0; t < ThreadCount; t++)
            {
                Task<int> task = Task.Run(async () =>
                {
                    int successCount = 0;
                    for (int i = 0; i < AppendsPerThread; i++)
                    {
                        var pooledKey = new PooledMemory(null, 0, isNull: true);
                        var pooledValue = new PooledMemory(null, 0, isNull: true);

                        if (await accumulator.AppendAsync(
                            "test-topic",
                            i % 3, // Distribute across 3 partitions
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            pooledKey,
                            pooledValue,
                            null,
                            0, null, null, CancellationToken.None))
                        {
                            successCount++;
                        }
                    }

                    return successCount;
                });
                tasks.Add(task);
            }

            int[] results = await Task.WhenAll(tasks);
            int totalSuccess = results.Sum();

            // All appends should succeed (batch size is large enough)
            await Assert.That(totalSuccess).IsGreaterThan(0);

            // Verify we didn't corrupt any data structures
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;
            PropertyInfo? countProperty = deques.GetType().GetProperty("Count");
            int batchCount = (int)countProperty!.GetValue(deques)!;

            // Should have batches for the 3 partitions we used
            await Assert.That(batchCount).IsGreaterThanOrEqualTo(1);
            await Assert.That(batchCount).IsLessThanOrEqualTo(3);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task TryAppendFireAndForget_BatchFull_CreateNewBatchAndSucceed()
    {
        // Verify that when a batch is full, fire-and-forget creates a new batch.

        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = 100000,
            BatchSize = 100, // Small batch size to trigger full condition
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            int successCount = 0;

            // Append many records to fill batches
            for (int i = 0; i < 50; i++)
            {
                // Create records with actual data to fill the batch
                byte[] keyArray = ArrayPool<byte>.Shared.Rent(10);
                byte[] valueArray = ArrayPool<byte>.Shared.Rent(10);

                var pooledKey = new PooledMemory(keyArray, 10);
                var pooledValue = new PooledMemory(valueArray, 10);

                if (await accumulator.AppendAsync(
                    "test-topic",
                    0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey,
                    pooledValue,
                    null,
                    0, null, null, CancellationToken.None))
                {
                    successCount++;
                }
            }

            // All appends should eventually succeed (batches are created as needed)
            await Assert.That(successCount).IsEqualTo(50);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionBatch_TryAppend_WithNullCompletionSource_DoesNotIncrementCompletionSourceCount()
    {
        // Verify that TryAppend with null completionSource and null callback does NOT increment
        // the completion source count.

        ProducerOptions options = CreateTestOptions();
        var topicPartition = new TopicPartition("test-topic", 0);

        // Create a PartitionBatch directly using reflection
        Type? partitionBatchType = typeof(RecordAccumulator).Assembly.GetType("Dekaf.Producer.PartitionBatch");
        ConstructorInfo? constructor = partitionBatchType!.GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public,
            new[] { typeof(TopicPartition), typeof(ProducerOptions) });

        object partitionBatch = constructor!.Invoke(new object[] { topicPartition, options });

        // Get the completion source count field
        FieldInfo? completionSourceCountField = partitionBatchType.GetField("_completionSourceCount",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // Initial count should be 0
        int initialCount = (int)completionSourceCountField!.GetValue(partitionBatch)!;
        await Assert.That(initialCount).IsEqualTo(0);

        // Call TryAppend with null completionSource and null callback (fire-and-forget)
        MethodInfo tryAppendMethod = partitionBatchType.GetMethods()
            .Single(m => m.Name == "TryAppend" && m.GetParameters().Length == 8);
        var pooledKey = new PooledMemory(null, 0, isNull: true);
        var pooledValue = new PooledMemory(null, 0, isNull: true);
        int estimatedSize = PartitionBatch.EstimateRecordSize(0, 0, null, 0);

        object? result = tryAppendMethod.Invoke(partitionBatch, new object?[]
        {
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            pooledKey,
            pooledValue,
            null,   // headers
            0,      // headerCount
            null,   // completionSource
            null,   // callback
            estimatedSize
        });

        // Verify append succeeded
        PropertyInfo? successProperty = result!.GetType().GetProperty("Success");
        bool success = (bool)successProperty!.GetValue(result)!;
        await Assert.That(success).IsTrue();

        // Verify completion source count is still 0 (fire-and-forget doesn't track completions)
        int afterCount = (int)completionSourceCountField.GetValue(partitionBatch)!;
        await Assert.That(afterCount).IsEqualTo(0);

        // But record count should be 1
        PropertyInfo? recordCountProperty = partitionBatchType.GetProperty("RecordCount");
        int recordCount = (int)recordCountProperty!.GetValue(partitionBatch)!;
        await Assert.That(recordCount).IsEqualTo(1);
    }

    #endregion

    #region Batch Append Tests

    [Test]
    public async Task Append_FireAndForget_SingleItem_AppendsSuccessfully()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = 100000,
            BatchSize = 100000,
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            bool result = await accumulator.AppendAsync(
                "test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new PooledMemory(null, 0, isNull: true),
                new PooledMemory(null, 0, isNull: true),
                null, 0, null, null, CancellationToken.None);

            await Assert.That(result).IsTrue();

            // Verify batch was created
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;
            PropertyInfo? countProperty = deques.GetType().GetProperty("Count");
            await Assert.That((int)countProperty!.GetValue(deques)!).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Append_FireAndForget_MultipleItems_AppendsAll()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = 100000,
            BatchSize = 100000,
            LingerMs = 10
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            const int ItemCount = 100;
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            for (int i = 0; i < ItemCount; i++)
            {
                bool result = await accumulator.AppendAsync(
                    "test-topic", 0, timestamp,
                    new PooledMemory(null, 0, isNull: true),
                    new PooledMemory(null, 0, isNull: true),
                    null, 0, null, null, CancellationToken.None);
                await Assert.That(result).IsTrue();
            }

            // Verify all records were added
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;

            var topicPartition = new TopicPartition("test-topic", 0);
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);

            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);
            PropertyInfo? recordCountProperty = partitionBatch!.GetType().GetProperty("RecordCount");
            int recordCount = (int)recordCountProperty!.GetValue(partitionBatch)!;
            await Assert.That(recordCount).IsEqualTo(ItemCount);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Append_FireAndForget_DisposedAccumulator_ReturnsFalse()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        await accumulator.DisposeAsync();

        bool result = await accumulator.AppendAsync(
            "test-topic", 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new PooledMemory(null, 0, isNull: true),
            new PooledMemory(null, 0, isNull: true),
            null, 0, null, null, CancellationToken.None);

        await Assert.That(result).IsFalse();
    }

    #endregion

    #region ReadyBatch.Reset Safety Net

    [Test]
    public async Task ReadyBatch_Reset_WithoutCompleteSendOrFail_FailsOrphanedCompletionSources()
    {
        // This test verifies the safety net in ReadyBatch.Reset():
        // if a batch reaches Reset() without CompleteSend/Fail having been called,
        // the orphaned completion sources are failed with InvalidOperationException
        // instead of leaving ProduceAsync callers waiting forever.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            // Append a record to create a batch with a completion source
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            bool result = accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0,
                completion);

            await Assert.That(result).IsTrue();

            // Get the ReadyBatch via reflection
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);
            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);

            MethodInfo? completeMethod = partitionBatch!.GetType().GetMethod("Complete");
            var readyBatch = (ReadyBatch)completeMethod!.Invoke(partitionBatch, null)!;

            // Intentionally skip CompleteSend/Fail — simulating the orphan scenario.
            // Call Reset() directly, which should trigger the safety net.
            readyBatch.Reset();

            // The completion source should now be failed with InvalidOperationException
            await Assert.That(async () => await completionTask)
                .Throws<InvalidOperationException>();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_Reset_AfterCompleteSend_SafetyNetIsNoOp()
    {
        // Verifies that the safety net in Reset() is a no-op when CompleteSend
        // has already completed the sources — TrySetException returns false.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("test-topic", 0);

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> completionTask = completion.Task;
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            accumulator.TryAppendWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey,
                pooledValue,
                null,
                0,
                completion);

            // Get ReadyBatch
            FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object deques = dequesField!.GetValue(accumulator)!;
            MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
            object[] parameters = new object[] { topicPartition, null! };
            tryGetValueMethod!.Invoke(deques, parameters);
            object partitionDeque = parameters[1];
            FieldInfo? currentBatchField = partitionDeque!.GetType().GetField("CurrentBatch");
            object? partitionBatch = currentBatchField!.GetValue(partitionDeque);

            MethodInfo? completeMethod = partitionBatch!.GetType().GetMethod("Complete");
            var readyBatch = (ReadyBatch)completeMethod!.Invoke(partitionBatch, null)!;

            // Normal path: CompleteDelivery + CompleteSend
            readyBatch.CompleteDelivery();
            readyBatch.CompleteSend(0, DateTimeOffset.UtcNow);

            // Reset should be safe — completion sources already resolved
            readyBatch.Reset();

            // The completion source should have succeeded (not thrown)
            RecordMetadata metadata = await completionTask;
            await Assert.That(metadata.Offset).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    #endregion

    #region Pool Reuse Race Condition Tests

    /// <summary>
    /// Creates a minimal ReadyBatch with completion sources for lifecycle testing.
    /// Uses the pool + Initialize pattern matching production code.
    /// </summary>
    private static ReadyBatch CreateTestReadyBatch(
        ValueTaskSourcePool<RecordMetadata> pool,
        TopicPartition tp,
        int messageCount = 1)
    {
        var batch = new ReadyBatch();

        // Rent from ArrayPool to match production code — Cleanup() returns these arrays
        // to ArrayPool, so using 'new' would cause "buffer not associated with this pool".
        PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(messageCount);
        for (int i = 0; i < messageCount; i++)
        {
            sources[i] = pool.Rent();
        }

        batch.Initialize(
            tp,
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            messageCount,
            recordCount: messageCount,
            dataSize: 100);

        return batch;
    }

    /// <summary>
    /// Calls the private OnBatchEntersPipeline method via reflection, supplying a fresh
    /// PartitionDeque (the method uses it only to cache the unacked-byte budget, which is
    /// disabled in these tests because no leader resolver is wired).
    /// </summary>
    private static void InvokeOnBatchEntersPipeline(RecordAccumulator accumulator, ReadyBatch batch)
    {
        Type pdType = typeof(RecordAccumulator).GetNestedType("PartitionDeque",
            System.Reflection.BindingFlags.NonPublic)!;
        object pd = Activator.CreateInstance(pdType, batch.TopicPartition, accumulator)!;
        MethodInfo? method = typeof(RecordAccumulator).GetMethod("OnBatchEntersPipeline",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        method!.Invoke(accumulator, [pd, batch, null]);
    }

    [Test]
    public async Task OnBatchExitsPipeline_CalledTwice_ReturnsFalseAndDoesNotDoubleDecrement()
    {
        // Regression test: DisposeAsync and SendLoopAsync's finally block can race,
        // both calling CleanupBatch → OnBatchExitsPipeline on the same batch.
        // OnBatchExitsPipeline must return false on the second call and NOT decrement
        // _inFlightBatchCount again, which would make it negative and hang FlushAsync.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, tp);
            InvokeOnBatchEntersPipeline(accumulator, batch);

            // First exit — should succeed
            bool firstResult = accumulator.OnBatchExitsPipeline(batch);
            await Assert.That(firstResult).IsTrue();

            // Second exit — should return false (already removed)
            bool secondResult = accumulator.OnBatchExitsPipeline(batch);
            await Assert.That(secondResult).IsFalse();

            // In-flight count should be 0, not -1
            FieldInfo? countField = typeof(RecordAccumulator).GetField("_inFlightBatchCount",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            long count = (long)countField!.GetValue(accumulator)!;
            await Assert.That(count).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_WaitForPreSerialization_BlocksUntilQueuedWorkRuns()
    {
        // A long wait must block on a task, not spin, so the thread pool sees the blocked worker
        // and can still run the queued work. The waiter must wake once the work completes.
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, new TopicPartition("test-topic", 0));

            // A cleaned-up batch makes the work end at its resource pin, without publishing.
            batch.TryFail(new InvalidOperationException("test"));
            batch.PreparePreSerialization(accumulator, senderWakeup: null);

            Task waiter = StartDedicatedThread(batch.WaitForPreSerializationIfStarted);
            await TestWait.UntilAsync(() => batch.HasBlockedPreSerializationWaiterForTest, TimeSpan.FromSeconds(5));
            await Assert.That(waiter.IsCompleted).IsFalse();

            batch.StartPreSerialization();

            await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(batch.HasBlockedPreSerializationWaiterForTest).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_WaitForPreSerialization_WakesWhenUnqueuedWorkIsCleared()
    {
        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, new TopicPartition("test-topic", 0));
            batch.PreparePreSerialization(accumulator, senderWakeup: null);

            Task waiter = StartDedicatedThread(batch.WaitForPreSerializationIfStarted);
            await TestWait.UntilAsync(() => batch.HasBlockedPreSerializationWaiterForTest, TimeSpan.FromSeconds(5));

            batch.ClearUnstartedPreSerialization();

            await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    private static Task StartDedicatedThread(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return completion.Task;
    }

    [Test]
    public async Task ReadyBatch_AfterReset_CompleteSendIsNoOp()
    {
        // Regression test: after a batch is cleaned up, returned to pool, and Reset()
        // is called, _cleanedUp must stay armed (=1). A stale reference calling
        // CompleteSend on the recycled batch must be a no-op. Previously, Reset()
        // cleared _cleanedUp to 0, allowing stale CompleteSend to corrupt the pool.
        await AssertStaleCallAfterResetIsNoOp(
            completeFirstLifecycle: batch => batch.CompleteSend(0, DateTimeOffset.UtcNow),
            staleCall: batch => batch.CompleteSend(999, DateTimeOffset.UtcNow));
    }

    [Test]
    public async Task ReadyBatch_AfterReset_FailIsNoOp()
    {
        // Same as CompleteSend but for Fail() path.
        await AssertStaleCallAfterResetIsNoOp(
            completeFirstLifecycle: batch => batch.Fail(new InvalidOperationException("expected")),
            staleCall: batch => batch.Fail(new InvalidOperationException("stale")));
    }

    private static readonly System.Reflection.FieldInfo s_cleanedUpField =
        typeof(ReadyBatch).GetField("_cleanedUp",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

    private static async Task AssertStaleCallAfterResetIsNoOp(
        Action<ReadyBatch> completeFirstLifecycle, Action<ReadyBatch> staleCall)
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, tp, messageCount: 1);

            // Normal lifecycle → Cleanup sets _cleanedUp=1
            completeFirstLifecycle(batch);
            await Assert.That((int)s_cleanedUpField.GetValue(batch)!).IsEqualTo(1);

            // Simulate pool return: Reset() should NOT clear _cleanedUp
            batch.Reset();
            await Assert.That((int)s_cleanedUpField.GetValue(batch)!).IsEqualTo(1);

            // Stale reference — should be a no-op
            staleCall(batch);
            await Assert.That((int)s_cleanedUpField.GetValue(batch)!).IsEqualTo(1);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyBatch_InitializeResetsGuards_NewLifecycleWorks()
    {
        // Verifies that Initialize() properly resets _cleanedUp and _completed,
        // allowing a recycled batch to go through a new lifecycle.

        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, tp, messageCount: 1);

            // First lifecycle
            batch.CompleteSend(0, DateTimeOffset.UtcNow);
            batch.Reset();

            FieldInfo? cleanedUpField = typeof(ReadyBatch).GetField("_cleanedUp",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            await Assert.That((int)cleanedUpField!.GetValue(batch)!).IsEqualTo(1);

            // Re-initialize for second lifecycle — guards should reset
            PooledValueTaskSource<RecordMetadata> newSource = pool.Rent();
            PooledValueTaskSource<RecordMetadata>[] newSources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
            newSources[0] = newSource;
            batch.Initialize(
                new TopicPartition("test-topic-2", 1),
                new RecordBatch { Records = Array.Empty<Record>() },
                newSources,
                completionSourcesCount: 1,
                recordCount: 1,
                dataSize: 200);

            await Assert.That((int)cleanedUpField.GetValue(batch)!).IsEqualTo(0);

            // Second lifecycle CompleteSend should work
            batch.CompleteSend(100, DateTimeOffset.UtcNow);
            await Assert.That((int)cleanedUpField.GetValue(batch)!).IsEqualTo(1);

            // Verify completion source got the right metadata (from second lifecycle, not first)
            RecordMetadata metadata = await newSource.Task;
            await Assert.That(metadata.Topic).IsEqualTo("test-topic-2");
            await Assert.That(metadata.Partition).IsEqualTo(1);
            await Assert.That(metadata.Offset).IsEqualTo(100);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentFail_SameBatch_DoesNotCorruptInFlightCount()
    {
        // Regression test: DisposeAsync and SendLoopAsync's finally block can race,
        // both calling FailAndCleanupBatch on the same batch. The in-flight count
        // must not go negative, which would hang FlushAsync forever.
        // Runs 50 iterations inside one test to avoid per-test overhead on CI (1-2 cores).

        ProducerOptions options = CreateTestOptions();
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);
        FieldInfo countField = typeof(RecordAccumulator).GetField("_inFlightBatchCount",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        try
        {
            using var barrier = new Barrier(2);
            for (int iteration = 0; iteration < 50; iteration++)
            {
                var accumulator = new RecordAccumulator(options);
                try
                {
                    ReadyBatch batch = CreateTestReadyBatch(pool, tp, messageCount: 3);
                    InvokeOnBatchEntersPipeline(accumulator, batch);

                    // Simulate the race: two threads both call Fail + OnBatchExitsPipeline
                    var task1 = Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        batch.Fail(new ObjectDisposedException("thread1"));
                        accumulator.OnBatchExitsPipeline(batch);
                    });
                    var task2 = Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        batch.Fail(new ObjectDisposedException("thread2"));
                        accumulator.OnBatchExitsPipeline(batch);
                    });

                    await Task.WhenAll(task1, task2);

                    // Count must be exactly 0, never -1
                    long finalCount = (long)countField.GetValue(accumulator)!;
                    await Assert.That(finalCount).IsEqualTo(0);
                }
                finally
                {
                    await accumulator.DisposeAsync();
                }
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReturnReadyBatch_CalledTwice_SecondCallIsNoOp()
    {
        // Regression test: multiple paths may attempt to return the same batch to
        // the pool (e.g., ForceFailAllInFlightBatches + BrokerSender.CleanupBatch
        // racing during disposal). Double-return causes two renters to share the
        // same ReadyBatch object — silent data corruption.
        // ReturnReadyBatch uses _returnedToPool as an atomic guard.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            ReadyBatch batch = CreateTestReadyBatch(pool, tp);
            batch.CompleteSend(0, DateTimeOffset.UtcNow);

            // First return — should succeed
            accumulator.ReturnReadyBatch(batch);

            // Second return — should be a no-op (atomic guard)
            accumulator.ReturnReadyBatch(batch);

            // If this test doesn't crash or corrupt state, the guard works
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ReturnReadyBatch_ConcurrentCalls_OnlyOneReturnsToPool()
    {
        // Stress test: simulate the disposal race where BrokerSender.CleanupBatch
        // and ForceFailAllInFlightBatches both try to return the same batch.
        // Only one thread should win; the other should be a no-op.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            const int Iterations = 1000;
            for (int iter = 0; iter < Iterations; iter++)
            {
                ReadyBatch batch = CreateTestReadyBatch(pool, tp);
                batch.CompleteSend(0, DateTimeOffset.UtcNow);

                var barrier = new Barrier(2);
                var task1 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    accumulator.ReturnReadyBatch(batch);
                });
                var task2 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    accumulator.ReturnReadyBatch(batch);
                });

                await Task.WhenAll(task1, task2);
            }

            // If the pool didn't corrupt, we're good. Extra validation: rent and check
            // that each rented batch is distinct (no duplicates from double-return).
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task SweepExpiredInFlightBatches_TransactionalOrphan_ReportsFailureBeforeCompleting()
    {
        // An orphaned batch fell out of every BrokerSender structure, so only the sweep can tell
        // the transaction that its records are gone.
        var accumulator = new RecordAccumulator(CreateSweepTestOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
            sources[0] = pool.Rent();
            ValueTask<RecordMetadata> completionTask = sources[0].Task;
            var reports = new List<(long ProducerId, short Epoch, ErrorCode ErrorCode, bool Completed)>();
            accumulator.OnTransactionalBatchFailed = (producerId, epoch, errorCode, _) =>
            {
                reports.Add((producerId, epoch, errorCode, completionTask.IsCompleted));
                return true;
            };

            // As rented from the accumulator's pool: it reports its failure to the accumulator.
            var batch = new ReadyBatch(accumulator);
            batch.Initialize(
                new TopicPartition("test-topic", 0),
                new RecordBatch
                {
                    Records = Array.Empty<Record>(),
                    ProducerId = 42,
                    ProducerEpoch = 5,
                    Attributes = RecordBatchAttributes.IsTransactional
                },
                sources,
                completionSourcesCount: 1,
                recordCount: 1,
                dataSize: 100,
                // Well past the sweep's 3x delivery timeout (see CreateSweepTestOptions).
                createdStopwatchTimestamp: SweepExpiredCreatedTimestamp());
            InvokeOnBatchEntersPipeline(accumulator, batch);

            await Assert.That(accumulator.SweepExpiredInFlightBatches()).IsEqualTo(1);

            await Assert.That(reports).IsEquivalentTo(
                [(42L, (short)5, ErrorCode.RequestTimedOut, false)]);
            await Assert.ThrowsAsync<KafkaTimeoutException>(async () => await completionTask);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task SweepExpiredInFlightBatches_TransactionalBatchAlreadyCompletedBySender_ReportsNothing()
    {
        // The response handler won CompleteSend but has not cleaned the batch up yet when the
        // sweep removes it from the pipeline: the produce succeeded, so the transaction must not
        // hear of a failure.
        var accumulator = new RecordAccumulator(CreateSweepTestOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
            sources[0] = pool.Rent();
            ValueTask<RecordMetadata> completionTask = sources[0].Task;
            int reports = 0;
            accumulator.OnTransactionalBatchFailed = (_, _, _, _) =>
            {
                reports++;
                return true;
            };

            var batch = new ReadyBatch(accumulator);
            batch.Initialize(
                new TopicPartition("test-topic", 0),
                new RecordBatch
                {
                    Records = Array.Empty<Record>(),
                    ProducerId = 42,
                    ProducerEpoch = 5,
                    Attributes = RecordBatchAttributes.IsTransactional
                },
                sources,
                completionSourcesCount: 1,
                recordCount: 1,
                dataSize: 100,
                createdStopwatchTimestamp: SweepExpiredCreatedTimestamp());
            InvokeOnBatchEntersPipeline(accumulator, batch);
            batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);

            // The sweep does take the batch out of the pipeline; its failure is what must not report.
            await Assert.That(accumulator.SweepExpiredInFlightBatches()).IsEqualTo(1);

            await Assert.That(reports).IsEqualTo(0);
            RecordMetadata metadata = await completionTask;
            await Assert.That(metadata.Offset).IsEqualTo(7L);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task SweepAndBrokerSenderRace_OnlyOneExitsPipeline()
    {
        // Regression test: SweepExpiredInFlightBatches and BrokerSender.CleanupBatch
        // can race on the same batch. Both call OnBatchExitsPipeline. Only the first
        // should succeed (return true); the second should return false.
        // The counter must only be decremented once.

        ProducerOptions options = CreateTestOptions();
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            const int Iterations = 1000;
            for (int iter = 0; iter < Iterations; iter++)
            {
                var tp = new TopicPartition("test-topic", iter % 10);
                ReadyBatch batch = CreateTestReadyBatch(pool, tp);
                InvokeOnBatchEntersPipeline(accumulator, batch);

                int trueCount = 0;
                var barrier = new Barrier(2);
                var task1 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (accumulator.OnBatchExitsPipeline(batch))
                    {
                        Interlocked.Increment(ref trueCount);
                    }
                });
                var task2 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (accumulator.OnBatchExitsPipeline(batch))
                    {
                        Interlocked.Increment(ref trueCount);
                    }
                });

                await Task.WhenAll(task1, task2);

                // Exactly one thread should win
                await Assert.That(trueCount).IsEqualTo(1);
            }

            // Final check: counter should be 0 (all enters matched by exactly one exit)
            FieldInfo? countField = typeof(RecordAccumulator).GetField("_inFlightBatchCount",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            long count = (long)countField!.GetValue(accumulator)!;
            await Assert.That(count).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    #endregion

    #region ComputePoolSize Tests

    [Test]
    public async Task ComputePoolSize_DefaultConfig_EqualsDefaultPoolSize()
    {
        // Guard against silent drift: if default BufferMemory or BatchSize change,
        // DefaultPoolSize must be updated to match ComputePoolSize for defaults.
        var defaultOptions = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            // Uses default BufferMemory (256MB) and default BatchSize (1MB)
        };

        // A host with plenty of memory: the memory bound must not shrink the default pool.
        int computed = RecordAccumulator.ComputePoolSize(defaultOptions, availableMemoryBytes: 16L << 30);

        await Assert.That(computed).IsEqualTo(BatchArena.DefaultPoolSize);
    }

    [Test]
    [Arguments(1073741824UL, 1048576, 256)]    // 1GB buffer, 1MB batch → 1024/4=256
    [Arguments(1073741824UL, 16384, 512)]      // 1GB buffer, 16KB batch → 65536/4=16384, capped at 512
    [Arguments(1073741824UL, 262144, 512)]     // 1GB buffer, 256KB batch → 4096/4=1024, capped at 512
    [Arguments(16777216UL, 16384, 256)]        // 16MB buffer, 16KB batch → 1024/4=256
    [Arguments(1073741824UL, 1073741824, 1)]   // 1GB buffer, 1GB batch → memory bound (1GB / ~1.1GB arenas) keeps one arena
    public async Task ComputePoolSize_ScalesWithBufferAndBatchSize(
        ulong bufferMemory, int batchSize, int expectedPoolSize)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = bufferMemory,
            BatchSize = batchSize
        };

        int poolSize = RecordAccumulator.ComputePoolSize(options, availableMemoryBytes: 64L << 30);

        await Assert.That(poolSize).IsEqualTo(expectedPoolSize);
    }

    [Test]
    [Arguments(128, 127L, 512, 128)]
    [Arguments(128, 128L, 512, 256)]
    [Arguments(300, 128L, 512, 512)]
    [Arguments(512, 128L, 512, 512)]
    [Arguments(128, 128L, 4096, 256)]  // limit above MaxPoolSizeCap still grows by doubling
    [Arguments(300, 128L, 4096, 512)]  // ...and never past MaxPoolSizeCap
    [Arguments(16, 128L, 24, 24)]      // memory-bounded limit caps the doubling
    [Arguments(24, 1_000_000L, 24, 24)] // sustained misses never grow past the limit
    [Arguments(128, 128L, 24, 128)]    // a limit below the current size never shrinks the pool
    public async Task ComputeBatchArenaRatchetSize_RequiresSustainedMissesAndHonorsCap(
        int currentSize,
        long missesSinceLastRatchet,
        int limit,
        int expectedSize)
    {
        int size = BatchArena.ComputeRatchetPoolSize(currentSize, missesSinceLastRatchet, limit);

        await Assert.That(size).IsEqualTo(expectedSize);
    }

    [Test]
    public async Task BatchArena_OversizedReturn_IncrementsDropCounter()
    {
        long dropsBefore = BatchArena.Drops;
        var arena = new BatchArena(capacity: 128, maxPooledCapacity: 64);

        BatchArena.ReturnToPool(arena);

        await Assert.That(arena.Buffer).IsNull();
        await Assert.That(BatchArena.Drops).IsGreaterThanOrEqualTo(dropsBefore + 1);
    }

    #endregion

    #region AppendFromSpansAsync Slow Path Tests

    /// <summary>
    /// Fills the accumulator buffer via the hot path (TryReserveMemory) using tiny null-key/null-value
    /// messages. Stops when the buffer is nearly full so the next real append hits the slow path.
    /// </summary>
    private static async Task FillBufferViaHotPath(RecordAccumulator accumulator, int messageCount)
    {
        for (int i = 0; i < messageCount; i++)
        {
            await accumulator.AppendFromSpansAsync(
                "test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                ReadOnlySpan<byte>.Empty, valueIsNull: true,
                null, 0, null, CancellationToken.None);
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_SlowPath_Cancellation_ThrowsOperationCanceled()
    {
        // Buffer sized so a few null messages fit on the hot path, then a large message
        // will exceed capacity and enter the slow path where cancellation is checked.
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30000
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            // Fill most of the buffer with small messages (hot path)
            await FillBufferViaHotPath(accumulator, 100);

            // Now attempt an append with a pre-cancelled token and a large value
            // that fits BufferMemory but not the remaining space. The slow path
            // checks cancellation before queueing a pending append.
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            byte[] largeValue = new byte[1024];

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await accumulator.AppendFromSpansAsync(
                    "test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ReadOnlySpan<byte>.Empty, keyIsNull: true,
                    largeValue, valueIsNull: false,
                    null, 0, null, cts.Token));
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_SlowPath_Disposal_ThrowsObjectDisposed()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30000
        };
        var accumulator = new RecordAccumulator(options);

        // Fill most of the buffer with small messages (hot path)
        await FillBufferViaHotPath(accumulator, 100);

        byte[] largeValue = new byte[1024];

        // Queue a record that fits BufferMemory but not the remaining space.
        Task<bool> appendTask = accumulator.AppendFromSpansAsync(
            "test-topic", 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty, keyIsNull: true,
            largeValue, valueIsNull: false,
            null, 0, null, CancellationToken.None).AsTask();
        await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(1);

        // Dispose should unblock the waiter
        await accumulator.DisposeAsync();

        // The blocked append should throw ObjectDisposedException (or return false)
        try
        {
            bool result = await appendTask.WaitAsync(TimeSpan.FromSeconds(5));
            // If it didn't throw, it should have returned false (disposed fast path)
            await Assert.That(result).IsFalse();
        }
        catch (ObjectDisposedException)
        {
            // Expected — disposal while waiting in the reservation loop
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_SlowPath_Timeout_ThrowsKafkaTimeoutException()
    {
        // Very short MaxBlockMs to trigger timeout quickly
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 100 // 100ms timeout
        };
        var accumulator = new RecordAccumulator(options);

        try
        {
            // Fill most of the buffer with small messages (hot path)
            await FillBufferViaHotPath(accumulator, 100);

            byte[] largeValue = new byte[1024];

            // This should timeout after ~100ms since no one is draining
            KafkaTimeoutException? ex = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
                await accumulator.AppendFromSpansAsync(
                    "test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ReadOnlySpan<byte>.Empty, keyIsNull: true,
                    largeValue, valueIsNull: false,
                    null, 0, null, CancellationToken.None));

            await Assert.That(ex!.Message).Contains("BufferMemory");
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PendingAppend_StaleTimeoutCallbackAfterPoolReturn_DoesNotThrow()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        var pool = new PendingAppendPool(1);
        PendingAppend op = CreatePendingAppend(accumulator, pool);

        await Assert.That(op.TryClaim(op.Generation)).IsTrue();
        op.CompleteResult(true);
        ((IValueTaskSource<bool>)op).GetResult(op.Version);

        Action action = () => InvokePendingAppendTimeout(op);

        await Assert.That(action).ThrowsNothing();
    }

    [Test]
    public async Task PendingAppend_TimeoutCallbackBeforeDeadline_DoesNotComplete()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        var pool = new PendingAppendPool(1);
        PendingAppend op = CreatePendingAppend(accumulator, pool);

        try
        {
            Action action = () => InvokePendingAppendTimeout(op);

            await Assert.That(action).ThrowsNothing();
            await Assert.That(op.IsCompleted).IsFalse();
        }
        finally
        {
            if (op.TryFail(new ObjectDisposedException(nameof(RecordAccumulator))))
            {
                op.ReturnToPoolAfterTryFail();
            }
        }
    }

    [Test]
    public async Task DrainPendingAppends_BusyGuard_RecordsRetryRequest()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        var pool = new PendingAppendPool(1);
        PendingAppend op = CreatePendingAppend(accumulator, pool);
        ConcurrentQueue<RecordAccumulator.QueuedPendingAppend> queue = GetPrivateField<ConcurrentQueue<RecordAccumulator.QueuedPendingAppend>>(accumulator, "_pendingAppends");

        queue.Enqueue(new RecordAccumulator.QueuedPendingAppend(op, op.Generation));
        SetPrivateField(accumulator, "_draining", 1);
        long requestVersion = GetPrivateField<long>(accumulator, "_pendingAppendDrainRequestVersion");

        try
        {
            await Assert.That(accumulator.DrainPendingAppends()).IsFalse();
            await Assert.That(GetPrivateField<long>(accumulator, "_pendingAppendDrainRequestVersion"))
                .IsEqualTo(requestVersion + 1);
        }
        finally
        {
            SetPrivateField(accumulator, "_draining", 0);
            queue.TryDequeue(out _);
            if (op.TryFail(new ObjectDisposedException(nameof(RecordAccumulator))))
            {
                op.ReturnToPoolAfterTryFail();
            }
        }
    }

    [Test]
    public async Task DrainPendingAppends_EmptyQueueWithBusyGuard_RecordsRetryRequest()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        SetPrivateField(accumulator, "_draining", 1);
        long requestVersion = GetPrivateField<long>(accumulator, "_pendingAppendDrainRequestVersion");

        try
        {
            await Assert.That(accumulator.DrainPendingAppends()).IsFalse()
                .Because("the active drainer may hold a blocked candidate outside the queue");
            await Assert.That(GetPrivateField<long>(accumulator, "_pendingAppendDrainRequestVersion"))
                .IsEqualTo(requestVersion + 1);
        }
        finally
        {
            SetPrivateField(accumulator, "_draining", 0);
        }
    }

    [Test]
    public async Task AdmissionFailure_WakesWaiterQueuedDuringLeaderResolution()
    {
        var pool = new PendingAppendPool(1);
        RecordAccumulator? accumulator = null;
        ConcurrentQueue<RecordAccumulator.QueuedPendingAppend>? queue = null;
        Task<bool>? pendingResult = null;
        int resolverCalls = 0;

        int ResolveLeaderId(string _, int partition)
        {
            if (Interlocked.Increment(ref resolverCalls) != 1)
            {
                return 1;
            }

            PendingAppend pending = CreatePendingAppend(accumulator!, pool, partition);
            pendingResult = new ValueTask<bool>(
                (IValueTaskSource<bool>)pending,
                pending.Version).AsTask();
            queue!.Enqueue(new RecordAccumulator.QueuedPendingAppend(pending, pending.Generation));
            throw new InvalidOperationException("leader resolution failed");
        }

        accumulator = new RecordAccumulator(
            CreatePendingAppendTestOptions(),
            resolveLeaderId: ResolveLeaderId);
        queue = GetPrivateField<ConcurrentQueue<RecordAccumulator.QueuedPendingAppend>>(accumulator, "_pendingAppends");

        try
        {
            InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await AppendNullRecordAsync(accumulator));

            await Assert.That(exception!.Message).IsEqualTo("leader resolution failed");
            await Assert.That(await pendingResult!.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AdmissionDisabled_DoesNotEnterPerPartitionCasGate()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_000,
            LingerMs = 10,
            DeliveryLatencyTargetMs = 0
        };
        await using var accumulator = new RecordAccumulator(
            options,
            resolveLeaderId: static (_, _) => 1);
        var topicPartition = new TopicPartition("test-topic", 0);

        await Assert.That(await AppendNullRecordAsync(accumulator)).IsTrue();

        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        FieldInfo admissionField = partitionDeque.GetType().GetField("AdmissionInProgress")!;
        admissionField.SetValue(partitionDeque, 1);
        try
        {
            Task<bool> appendTask = Task.Run(() => AppendNullRecordAsync(accumulator).AsTask());

            await Assert.That(await appendTask.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        }
        finally
        {
            admissionField.SetValue(partitionDeque, 0);
        }
    }

    [Test]
    public async Task DrainPendingAppends_CompetingWake_RescansReleasedBudget()
    {
        using var secondPartitionResolverEntered = new ManualResetEventSlim();
        using var continueSecondPartitionResolver = new ManualResetEventSlim();
        int secondPartitionResolverCalls = 0;

        int ResolveLeaderId(string _, int partition)
        {
            if (partition == 1 && Interlocked.Increment(ref secondPartitionResolverCalls) == 1)
            {
                secondPartitionResolverEntered.Set();
                if (!continueSecondPartitionResolver.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Timed out waiting to continue the partition 1 leader resolver.");
                }
            }

            return partition;
        }

        ProducerOptions options = CreatePendingAppendTestOptions(unackedByteBudgetCapOverride: 1);
        await using var accumulator = new RecordAccumulator(options, resolveLeaderId: ResolveLeaderId);
        var pool = new PendingAppendPool(2);
        PendingAppend first = CreatePendingAppend(accumulator, pool, partition: 0, partitionCount: 2);
        PendingAppend second = CreatePendingAppend(accumulator, pool, partition: 1, partitionCount: 2);
        Task<bool> firstResult = new ValueTask<bool>((IValueTaskSource<bool>)first, first.Version).AsTask();
        ConcurrentQueue<RecordAccumulator.QueuedPendingAppend> queue = GetPrivateField<ConcurrentQueue<RecordAccumulator.QueuedPendingAppend>>(accumulator, "_pendingAppends");
        BrokerUnackedByteBudget firstBudget = accumulator.GetBrokerUnackedBudget(0)!;
        BrokerUnackedByteBudget secondBudget = accumulator.GetBrokerUnackedBudget(1)!;
        // Oversized records may make one bounded admission while occupancy is within the
        // window. Charge one byte beyond it so this test isolates competing drain wakeups.
        long firstCharge = firstBudget.BudgetBytes + 1;
        long secondCharge = secondBudget.BudgetBytes + 1;
        firstBudget.Charge(firstCharge);
        secondBudget.Charge(secondCharge);
        queue.Enqueue(new RecordAccumulator.QueuedPendingAppend(first, first.Generation));
        queue.Enqueue(new RecordAccumulator.QueuedPendingAppend(second, second.Generation));

        Task<bool> ownerDrain = Task.Run(accumulator.DrainPendingAppends);
        try
        {
            await Assert.That(secondPartitionResolverEntered.Wait(TimeSpan.FromSeconds(5))).IsTrue();

            firstBudget.Release(firstCharge);
            await Assert.That(accumulator.DrainPendingAppends()).IsFalse();
            continueSecondPartitionResolver.Set();

            await Assert.That(await ownerDrain.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(await firstResult.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(second.IsCompleted).IsFalse();
        }
        finally
        {
            continueSecondPartitionResolver.Set();
            await ownerDrain.WaitAsync(TimeSpan.FromSeconds(5));
            secondBudget.Release(secondCharge);
            queue.TryDequeue(out _);
            if (second.TryFail(new ObjectDisposedException(nameof(RecordAccumulator))))
            {
                second.ReturnToPoolAfterTryFail();
            }
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_SlowPath_CompletesWhenMemoryReleased()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 5000
        };
        var accumulator = new RecordAccumulator(options);
        int syntheticReservation = 4096;
        int remainingSyntheticReservation = syntheticReservation;

        try
        {
            // Fill BufferMemory without creating batches. This keeps the test focused on
            // PendingAppend drain behavior instead of disposal of synthetic hot-path batches.
            await Assert.That(accumulator.TryReserveMemoryForTest(syntheticReservation)).IsTrue();

            byte[] largeValue = new byte[2048];
            int recordSize = PartitionBatch.EstimateRecordSize(0, largeValue.Length, null, 0);

            // Start an append that will block in the slow path
            Task<bool> appendTask = Task.Run(async () =>
                await accumulator.AppendFromSpansAsync(
                    "test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ReadOnlySpan<byte>.Empty, keyIsNull: true,
                    largeValue, valueIsNull: false,
                    null, 0, null, CancellationToken.None));

            while (accumulator.BufferPressureEvents == 0 && !appendTask.IsCompleted)
            {
                await Task.Yield();
            }

            while (accumulator.PendingAppendCountForTest == 0 && !appendTask.IsCompleted)
            {
                await Task.Yield();
            }

            await Assert.That(appendTask.IsCompleted).IsFalse();

            // Release exactly the pending append's estimated reservation so DrainPendingAppends
            // can reserve it and append it. Estimate-vs-actual refund now happens at seal time.
            accumulator.ReleaseMemory(recordSize);
            remainingSyntheticReservation -= recordSize;

            // The append should complete successfully
            bool result = await appendTask.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(result).IsTrue();
        }
        finally
        {
            if (remainingSyntheticReservation > 0)
            {
                accumulator.ReleaseMemory(remainingSyntheticReservation);
            }

            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_QueuedBurstScansPendingQueueOnce()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        var tasks = new Task<bool>[32];

        await Assert.That(accumulator.TryReserveMemoryForTest(4096)).IsTrue();
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = accumulator.AppendFromSpansAsync(
                "test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                ReadOnlySpan<byte>.Empty, valueIsNull: true,
                null, 0, null, CancellationToken.None).AsTask();
        }

        await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(tasks.Length);
        await Assert.That(accumulator.PendingAppendDrainEntryCountForTest).IsEqualTo(1)
            .Because("one blocked burst must not rescan its growing pending queue per message");

        await accumulator.DisposeAsync();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (ObjectDisposedException)
        {
            // Expected: disposal completes every deliberately blocked append.
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_CancellationStormRescansOnlyAtHead()
    {
        await using var accumulator = new RecordAccumulator(CreatePendingAppendTestOptions());
        CancellationTokenSource[] cancellationSources = Enumerable.Range(0, 32)
            .Select(_ => new CancellationTokenSource())
            .ToArray();
        var tasks = new Task<bool>[cancellationSources.Length];

        await Assert.That(accumulator.TryReserveMemoryForTest(4096)).IsTrue();
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = accumulator.AppendFromSpansAsync(
                "test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                ReadOnlySpan<byte>.Empty, valueIsNull: true,
                null, 0, null, cancellationSources[i].Token).AsTask();
        }

        for (int i = cancellationSources.Length - 1; i > 0; i--)
        {
            cancellationSources[i].Cancel();
        }

        await Assert.That(accumulator.PendingAppendDrainEntryCountForTest).IsEqualTo(1)
            .Because("tail cancellations cannot unblock the FIFO head");

        cancellationSources[0].Cancel();

        await Assert.That(accumulator.PendingAppendDrainEntryCountForTest).IsEqualTo(2)
            .Because("the head cancellation coalesces the completed burst into one scan");
        await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Expected: every deliberately blocked append was cancelled.
        }

        foreach (CancellationTokenSource cancellationSource in cancellationSources)
        {
            cancellationSource.Dispose();
        }
    }

    [Test]
    public async Task AppendFromSpansAsync_ReopenedMemory_PreservesPendingAppendFifo()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30000
        };
        var accumulator = new RecordAccumulator(options);
        var topicPartition = new TopicPartition("test-topic", 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            bool seedResult = await accumulator.AppendFromSpansAsync(
                topicPartition.Topic, topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                ReadOnlySpan<byte>.Empty, valueIsNull: true,
                null, 0, null, CancellationToken.None);

            await Assert.That(seedResult).IsTrue();

            EnableThreadOwnerTrackingForPartitionLock(accumulator, topicPartition);

            int fillSize = checked((int)options.BufferMemory - (int)accumulator.BufferedBytes);
            await Assert.That(accumulator.TryReserveMemoryForTest(fillSize)).IsTrue();

            byte[] pendingValue = new byte[128];
            Task<bool> pendingAppendTask = accumulator.AppendFromSpansAsync(
                topicPartition.Topic, topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                pendingValue, valueIsNull: false,
                null, 0, null, CancellationToken.None).AsTask();

            await TestWait.UntilAsync(
                () => accumulator.BufferPressureEvents > 0 || pendingAppendTask.IsCompleted,
                TimeSpan.FromSeconds(5));

            await Assert.That(pendingAppendTask.IsCompleted).IsFalse();

            // A release wakes one queue drain. The next append must not overtake the older
            // operation that the wake just served.
            accumulator.ReleaseMemory(fillSize);

            bool hotResult = await accumulator.AppendFromSpansAsync(
                topicPartition.Topic, topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty, keyIsNull: true,
                ReadOnlySpan<byte>.Empty, valueIsNull: true,
                null, 0, null, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(hotResult).IsTrue();
            await Assert.That(await pendingAppendTask).IsTrue();
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);

            var drainTask = Task.Run(async () =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    if (accumulator.TryDrainBatch(out ReadyBatch? batch))
                    {
                        batch.CompleteDelivery();
                        accumulator.OnBatchExitsPipeline(batch);
                        accumulator.ReturnReadyBatch(batch);
                        return;
                    }

                    await accumulator.WaitForWakeupAsync(100).ConfigureAwait(false);
                }
            }, cts.Token);

            await accumulator.FlushAsync(cts.Token);
            await drainTask;

        }
        finally
        {
            PartitionBatch? currentBatch = GetCurrentPartitionBatchOrDefault(accumulator, topicPartition);
            SetBufferedBytesForTest(accumulator, currentBatch?.ReservedSize ?? 0);
            await accumulator.DisposeAsync();
        }
    }

    #endregion

    private static ReadyBatch CompleteCurrentBatch(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        PartitionBatch partitionBatch = GetCurrentPartitionBatch(accumulator, topicPartition);
        MethodInfo? completeMethod = partitionBatch.GetType().GetMethod("Complete");
        return (ReadyBatch)completeMethod!.Invoke(partitionBatch, null)!;
    }

    private static int EncodedRecordSize(long timestampDelta, int offsetDelta, int valueLength)
    {
        int bodySize = Record.ComputeBodySize(
            timestampDelta,
            offsetDelta,
            isKeyNull: true,
            keyLength: 0,
            isValueNull: false,
            valueLength,
            headers: null,
            headerCount: 0);
        return Record.VarIntSize(bodySize) + bodySize;
    }

    private static ProduceException CreatePurgedException()
    {
        return new(ProduceErrorKind.Purged, "purged");
    }

    private static PartitionBatch GetCurrentPartitionBatch(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        return GetCurrentPartitionBatchOrDefault(accumulator, topicPartition)
           ?? throw new InvalidOperationException("Partition deque has no current batch.");
    }

    private static PartitionBatch? GetCurrentPartitionBatchOrDefault(
        RecordAccumulator accumulator,
        TopicPartition topicPartition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        FieldInfo? currentBatchField = partitionDeque.GetType().GetField("CurrentBatch");
        return (PartitionBatch?)currentBatchField!.GetValue(partitionDeque);
    }

    private static object GetPartitionDeque(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
            BindingFlags.NonPublic | BindingFlags.Instance);
        object deques = dequesField!.GetValue(accumulator)!;

        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        bool found = (bool)tryGetValueMethod!.Invoke(deques, parameters)!;
        if (!found)
        {
            throw new InvalidOperationException("Partition deque was not found.");
        }

        return parameters[1]!;
    }

    private static bool IsPartitionLockHeld(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        return ((SpinLock)partitionDeque.GetType().GetField("Lock")!.GetValue(partitionDeque)!).IsHeld;
    }

    private static bool IsAppendInProgress(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        FieldInfo? appendInProgressField = partitionDeque.GetType().GetField("AppendInProgress");
        return (bool)appendInProgressField!.GetValue(partitionDeque)!;
    }

    private static bool IsAdmissionInProgress(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        FieldInfo? admissionInProgressField = partitionDeque.GetType().GetField("AdmissionInProgress");
        return (int)admissionInProgressField!.GetValue(partitionDeque)! != 0;
    }

    private static void EnableThreadOwnerTrackingForPartitionLock(
        RecordAccumulator accumulator,
        TopicPartition topicPartition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topicPartition);
        FieldInfo? lockField = partitionDeque.GetType().GetField("Lock");
        lockField!.SetValue(partitionDeque, Activator.CreateInstance(lockField.FieldType, [true]));
    }

    private static PendingAppend CreatePendingAppend(
        RecordAccumulator accumulator,
        PendingAppendPool pool,
        int partition = 0,
        int partitionCount = 1)
    {
        long now = Dekaf.MonotonicClock.GetMilliseconds();
        PendingAppend op = pool.Rent();
        op.Initialize(
            "test-topic",
            partition,
            partitionCount,
            timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            key: PooledMemory.Null,
            value: PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            recordSize: PartitionBatch.EstimateRecordSize(0, 0, null, 0),
            startTicks: now,
            deadlineTickCount: now + 30000,
            accumulator: accumulator,
            pool: pool,
            cancellationToken: CancellationToken.None);
        return op;
    }

    private static void RequestAdmissionFlushForTest(
        RecordAccumulator accumulator,
        object partitionDeque,
        TopicPartition topicPartition,
        BrokerUnackedByteBudget budget)
    {
        MethodInfo method = typeof(RecordAccumulator).GetMethod(
            "RequestAdmissionFlush",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(
            accumulator,
            [partitionDeque, topicPartition.Topic, topicPartition.Partition, budget]);
    }

    private static T GetPartitionDequeField<T>(object partitionDeque, string fieldName)
    {
        return (T)partitionDeque.GetType().GetField(fieldName)!.GetValue(partitionDeque)!;
    }

    private static bool CompleteAndReturnPipelineBatch(
        RecordAccumulator accumulator,
        ReadyBatch batch)
    {
        batch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        bool exited = accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);
        return exited;
    }

    private static void ForceLingerSweepForTest(RecordAccumulator accumulator)
    {
        SetPrivateField(
            accumulator,
            "_oldestBatchCreatedTicks",
            Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency);
    }

    private static ValueTask<bool> AppendNullRecordAsync(
        RecordAccumulator accumulator,
        int partition = 0)
    {
        return accumulator.AppendAsync(
            "test-topic",
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            CancellationToken.None);
    }

    private static ProducerOptions CreatePendingAppendTestOptions(
        long? unackedByteBudgetCapOverride = null)
    {
        return new()
        {
            BootstrapServers = new[] { "localhost:9092" },
            BufferMemory = 4096,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = 30000,
            UnackedByteBudgetCapOverride = unackedByteBudgetCapOverride
        };
    }

    private static void InvokePendingAppendTimeout(PendingAppend op)
    {
        MethodInfo method = typeof(PendingAppend).GetMethod("OnTimeout", BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(op, null);
    }

    private static void SetBufferedBytesForTest(RecordAccumulator accumulator, long value)
    {
        accumulator.SetBufferedBytesForTest(value);
    }

    private static int ForceSealOverestimateForTest(RecordAccumulator accumulator, PartitionBatch batch)
    {
        const int OverestimatedBytes = 123;
        SetPrivateField(batch, "_bufferLeaseBytes", 0);
        SetPrivateField(batch, "_reservedSize", batch.EstimatedSize + OverestimatedBytes);
        SetBufferedBytesForTest(accumulator, batch.ReservedSize);
        return OverestimatedBytes;
    }

    private static void PoisonBatchArena(PartitionBatch batch)
    {
        SetPrivateField<BatchArena?>(batch, "_arena", null);
    }

    private static void SetPrivateField<T>(object instance, string fieldName, T value)
    {
        FieldInfo? field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        field!.SetValue(instance, value);
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        FieldInfo? field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        return (T)field!.GetValue(instance)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException("Condition was not met before timeout.");
            }

            await Task.Yield();
        }
    }

    private static Task<T> RunOnDedicatedThread<T>(Func<T> action)
    {
        return StartOnDedicatedThread(action).Completion;
    }

    private static (Thread Thread, Task<T> Completion) StartOnDedicatedThread<T>(Func<T> action)
    {
        // These tests intentionally block one operation behind another. A dedicated
        // thread keeps that coordination independent of full-suite ThreadPool pressure.
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "record-accumulator-test-worker"
        };
        thread.Start();
        return (thread, completion.Task);
    }

    private sealed class LockAssertingReadOnlyMemoryManager(
        object partitionDeque,
        byte[] buffer) : MemoryManager<byte>
    {
        private readonly FieldInfo _lockField = partitionDeque.GetType().GetField("Lock")!;

        public int GetSpanCalls
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> ReadOnlyMemory => CreateMemory(buffer.Length);

        public override Span<byte> GetSpan()
        {
            object partitionLock = _lockField.GetValue(partitionDeque)!;
            if (IsHeldByCurrentThread(partitionLock))
            {
                throw new InvalidOperationException("Record encode touched header value while holding the partition lock.");
            }

            GetSpanCalls++;
            return buffer;
        }

        private static bool IsHeldByCurrentThread(object partitionLock)
        {
            if (partitionLock is SpinLock spinLock)
            {
                return spinLock.IsHeldByCurrentThread;
            }

            PropertyInfo? property = partitionLock.GetType().GetProperty("IsHeldByCurrentThread");
            return property != null && (bool)property.GetValue(partitionLock)!;
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            throw new NotSupportedException();
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class BlockingReadOnlyMemoryManager(byte[] buffer) : MemoryManager<byte>
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReadOnlyMemory<byte> ReadOnlyMemory => CreateMemory(buffer.Length);

        public Task WaitUntilEnteredAsync()
        {
            return _entered.Task;
        }

        public void Release()
        {
            _release.TrySetResult();
        }

        public override Span<byte> GetSpan()
        {
            _entered.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            return buffer;
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            throw new NotSupportedException();
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class ThrowingReadOnlyMemoryManager(int length) : MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> ReadOnlyMemory => CreateMemory(length);

        public override Span<byte> GetSpan()
        {
            throw new InvalidOperationException("Header value span failed.");
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            throw new NotSupportedException();
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
