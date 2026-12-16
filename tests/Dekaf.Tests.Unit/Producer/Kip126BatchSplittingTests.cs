using System.Buffers;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

public sealed class Kip126BatchSplittingTests
{
    [Test]
    public async Task FireOnlyBatch_DoesNotTransferCompletionSourceStorage()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 4096 };
        var batch = new PartitionBatch(new TopicPartition("fire-only", 0), options);
        FieldInfo partitionStorage = typeof(PartitionBatch).GetField(
            "_completionSources",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo readyStorage = typeof(ReadyBatch).GetField(
            "_completionSourcesArray",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        object? storage = partitionStorage.GetValue(batch);
        await Assert.That(storage).IsNotNull();
        Append(batch, 0, completionSource: null, callback: null);
        await Assert.That(partitionStorage.GetValue(batch)).IsSameReferenceAs(storage);

        ReadyBatch ready = batch.Complete()!;
        await Assert.That(readyStorage.GetValue(ready)).IsNull();
        await Assert.That(partitionStorage.GetValue(batch)).IsSameReferenceAs(storage);

        batch.PrepareForPooling(options);
        batch.Reset(new TopicPartition("fire-only-reused", 1), partitionCount: 2);
        await Assert.That(partitionStorage.GetValue(batch)).IsSameReferenceAs(storage);

        ready.CompleteSend(0, DateTimeOffset.UnixEpoch);
        batch.Complete();
    }

    [Test]
    public async Task MixedBatch_SplitLookupIgnoresStaleFireOnlySlot()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 4096 };
        var batch = new PartitionBatch(new TopicPartition("mixed-stale", 0), options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> stale = sourcePool.Rent();
        PooledValueTaskSource<RecordMetadata> awaited = sourcePool.Rent();
        ValueTask<RecordMetadata> staleTask = stale.Task;
        ValueTask<RecordMetadata> awaitedTask = awaited.Task;
        FieldInfo completionStorage = typeof(PartitionBatch).GetField(
            "_completionSources",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var storage = (PooledValueTaskSource<RecordMetadata>[])completionStorage.GetValue(batch)!;

        // Simulate retained, uncleared storage from an earlier awaited batch.
        storage[0] = stale;
        Append(batch, 0, completionSource: null, callback: null);
        Append(batch, 1, awaited, callback: null);

        ReadyBatch ready = batch.Complete()!;
        await Assert.That(ready.GetCompletionSource(0)).IsNull();
        await Assert.That(ready.GetCompletionSource(1)).IsSameReferenceAs(awaited);

        ready.TrySetMemoryReleased();
        await using var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        List<ReadyBatch> children = accumulator.SplitForSenderRetry(
            ready,
            ready.Generation,
            static () =>
            {
            })!;
        await Assert.That(children.Sum(static child => child.CompletionSourcesCount)).IsEqualTo(1);

        long baseOffset = 100L;
        foreach (ReadyBatch child in children)
        {
            CompleteAndReturn(accumulator, child, baseOffset);
            baseOffset += child.RecordCount;
        }

        await Assert.That((await awaitedTask).Offset).IsEqualTo(101);
        await Assert.That(staleTask.IsCompleted).IsFalse();
        await Assert.That(stale.TrySetException(new InvalidOperationException("Test cleanup."))).IsTrue();
        await Assert.That(async () => await staleTask)
            .ThrowsExactly<InvalidOperationException>();
        await sourcePool.DisposeAsync();
    }

    [Test]
    public async Task FirstLateCompletion_PreservesOriginalRecordIndex()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 64 * 1024,
            InitialBatchRecordCapacity = 16
        };
        var batch = new PartitionBatch(new TopicPartition("late-completion", 0), options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();

        for (int i = 0; i < 100; i++)
        {
            Append(batch, i, completionSource: null, callback: null);
        }

        PooledValueTaskSource<RecordMetadata> source = sourcePool.Rent();
        ValueTask<RecordMetadata> task = source.Task;
        Append(batch, 100, source, callback: null);

        ReadyBatch ready = batch.Complete()!;
        ready.TrySetMemoryReleased();
        ready.CompleteSend(500, DateTimeOffset.UnixEpoch);

        await Assert.That((await task).Offset).IsEqualTo(600);
        await sourcePool.DisposeAsync();
    }

    [Test]
    public async Task CompressedBatch_ZeroBufferMemory_UsesMinimumSizeLimit()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1024,
            BufferMemory = 0,
            CompressionType = CompressionType.Gzip
        };

        var batch = new PartitionBatch(new TopicPartition("zero-buffer", 0), options);

        await Assert.That(batch.EffectiveBatchSizeLimit)
            .IsEqualTo(RecordBatch.TotalBatchHeaderSize + 1);
        batch.Complete();
    }

    [Test]
    public async Task CompressionEstimate_IsPerTopic_AndResetIsConservative()
    {
        var estimator = new CompressionRatioEstimator();

        for (int i = 0; i < 100; i++)
        {
            estimator.Update("compressible", CompressionType.Gzip, 0.1);
        }

        await Assert.That(estimator.Get("compressible", CompressionType.Gzip)).IsLessThan(1.0);
        await Assert.That(estimator.Get("other", CompressionType.Gzip)).IsEqualTo(1.0);

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1024,
            CompressionType = CompressionType.Gzip
        };
        var trainedTopicBatch = new PartitionBatch(
            new TopicPartition("compressible", 0), options, estimator);
        var untrainedTopicBatch = new PartitionBatch(
            new TopicPartition("other", 0), options, estimator);
        await Assert.That(trainedTopicBatch.EffectiveBatchSizeLimit)
            .IsGreaterThan(untrainedTopicBatch.EffectiveBatchSizeLimit);
        int normalArenaCapacity = ProducerOptions.GetEffectiveArenaCapacity(
            options.BatchSize,
            options.ArenaCapacity);
        await Assert.That(trainedTopicBatch.Arena!.Capacity).IsEqualTo(normalArenaCapacity);

        for (int i = 0; i < 10; i++)
        {
            Append(trainedTopicBatch, i, completionSource: null, callback: null);
        }

        await Assert.That(trainedTopicBatch.Arena!.Capacity).IsGreaterThan(normalArenaCapacity);

        trainedTopicBatch.Complete();
        untrainedTopicBatch.Complete();

        estimator.ResetAfterSplit("compressible", CompressionType.Gzip, 0.2);

        await Assert.That(estimator.Get("compressible", CompressionType.Gzip)).IsEqualTo(1.0);
    }

    [Test]
    public async Task CompletionAndCallbackOffsets_FollowOriginalRecordIndexes()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 4096 };
        var batch = new PartitionBatch(new TopicPartition("offsets", 0), options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> first = sourcePool.Rent();
        PooledValueTaskSource<RecordMetadata> third = sourcePool.Rent();
        ValueTask<RecordMetadata> firstTask = first.Task;
        ValueTask<RecordMetadata> thirdTask = third.Task;
        RecordMetadata callbackMetadata = default;

        Append(batch, 0, first, null);
        Append(batch, 1, null, (metadata, error) => callbackMetadata = metadata);
        Append(batch, 2, third, null);

        ReadyBatch ready = batch.Complete()!;
        ready.TrySetMemoryReleased();
        ready.CompleteSend(100, DateTimeOffset.UnixEpoch);

        await Assert.That((await firstTask).Offset).IsEqualTo(100);
        await Assert.That(callbackMetadata.Offset).IsEqualTo(101);
        await Assert.That((await thirdTask).Offset).IsEqualTo(102);
        await sourcePool.DisposeAsync();
    }

    [Test]
    public async Task FirstLateCallback_GrowsArrayToRecordIndex()
    {
        int staleCallbackCount = 0;
        DeliveryCallback[] staleCallbacks = ProducerContainerPools.Callbacks.Rent(128);
        for (int i = 0; i <= 100; i++)
        {
            staleCallbacks[i] = new DeliveryCallback((_, _) => staleCallbackCount++, TimestampMs: 0);
        }

        ProducerContainerPools.Callbacks.Return(staleCallbacks, clearArray: false);

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 64 * 1024,
            InitialBatchRecordCapacity = 16
        };
        var batch = new PartitionBatch(new TopicPartition("late-callback", 0), options);
        RecordMetadata callbackMetadata = default;

        for (int i = 0; i < 100; i++)
        {
            Append(batch, i, completionSource: null, callback: null);
        }

        Append(batch, 100, completionSource: null, (metadata, _) => callbackMetadata = metadata);

        ReadyBatch ready = batch.Complete()!;
        ready.TrySetMemoryReleased();
        ready.CompleteSend(500, DateTimeOffset.UnixEpoch);

        await Assert.That(callbackMetadata.Offset).IsEqualTo(600);
        await Assert.That(staleCallbackCount).IsEqualTo(0);
    }

    [Test]
    public async Task SplitAndReenqueue_ReplacesSourceBufferMemoryReservation()
    {
        const string Topic = "kip-126-accounting";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.None,
            LingerMs = 60_000
        };
        var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        MetadataManager metadataManager = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1);
        try
        {
            for (int i = 0; i < 4; i++)
            {
                await Assert.That(await accumulator.AppendAsync(
                    Topic,
                    partition: 0,
                    timestamp: 1_000 + i,
                    PooledMemory.Null,
                    PooledMemory.Null,
                    headers: null,
                    headerCount: 0,
                    completionSource: null,
                    callback: null,
                    CancellationToken.None)).IsTrue();
            }

            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            ReadyBatch source = await DrainOneAsync(accumulator, metadataManager);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(source.DataSize);
            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();

            await Assert.That(accumulator.SplitAndReenqueue(source, source.Generation)).IsTrue();
            await Assert.That(flushTask.IsCompleted).IsFalse();
            ReadyBatch child = await DrainOneAsync(accumulator, metadataManager);

            await Assert.That(child.RecordCount).IsEqualTo(4);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(child.DataSize);

            CompleteAndReturn(accumulator, child, baseOffset: 0);
            await flushTask;
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task SplitAndReenqueue_ChildStaysCoveredByFlushCheckpointOfSource()
    {
        const string Topic = "kip-126-flush-checkpoint";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.None,
            LingerMs = 60_000
        };
        var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        MetadataManager metadataManager = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1);
        try
        {
            for (int i = 0; i < 4; i++)
            {
                await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic)).IsTrue();
            }

            // The flush seals the source, so its checkpoint covers the source (#3386).
            var checkpointCaptured = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.AfterFlushCheckpointCapturedForTest = checkpoint => checkpointCaptured.TrySetResult(checkpoint);
            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            long flushCheckpoint = await checkpointCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));

            ReadyBatch source = await DrainOneAsync(accumulator, metadataManager);
            await Assert.That(accumulator.SplitAndReenqueue(source, source.Generation)).IsTrue();

            // The source has left the pipeline; its replacement must still hold the flush.
            await Assert.That(accumulator.IsFlushCheckpointReached(flushCheckpoint)).IsFalse();
            await Assert.That(flushTask.IsCompleted).IsFalse();

            ReadyBatch child = await DrainOneAsync(accumulator, metadataManager);
            CompleteAndReturn(accumulator, child, baseOffset: 0);
            await flushTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(accumulator.IsFlushCheckpointReached(flushCheckpoint)).IsTrue();
        }
        finally
        {
            accumulator.AfterFlushCheckpointCapturedForTest = null;
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    [Arguments(BufferMemoryAllocationStrategy.Full)]
    [Arguments(BufferMemoryAllocationStrategy.Incremental)]
    public async Task SplitAndReenqueue_PreservesOrderSequencesAndDeliveryOwnership(
        BufferMemoryAllocationStrategy allocationStrategy)
    {
        const string Topic = "kip-126";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.Gzip,
            BufferMemoryAllocationStrategy = allocationStrategy,
            LingerMs = 0
        };
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var sourceBuilder = new PartitionBatch(new TopicPartition(Topic, 0), options);
        sourceBuilder.SetSplitBatchSizeLimit(4096);
        var tasks = new ValueTask<RecordMetadata>[4];
        var callbacks = new RecordMetadata[4];

        for (int i = 0; i < tasks.Length; i++)
        {
            PooledValueTaskSource<RecordMetadata> source = sourcePool.Rent();
            tasks[i] = source.Task;
            int callbackIndex = i;
            Append(sourceBuilder, i, source, (metadata, error) => callbacks[callbackIndex] = metadata);
        }

        ReadyBatch sourceBatch = sourceBuilder.Complete()!;
        sourceBatch.RecordBatch.BaseSequence = 50;
        sourceBatch.RecordBatch.PreCompress(options.CompressionType, new CompressionCodecRegistry());
        await Assert.That(sourceBatch.RecordBatch.PreEncodedRecordsLength).IsGreaterThan(0);
        sourceBatch.ObservedCompressionRatio = (double)sourceBatch.RecordBatch.PreCompressedLength
            / sourceBatch.RecordBatch.PreEncodedRecordsLength;
        sourceBatch.SetEncodedSize(sourceBatch.RecordBatch.GetEncodedSize(options.CompressionType));
        sourceBatch.MarkPreSerialized();
        sourceBatch.TrySetMemoryReleased();
        long originalCreatedTicks = sourceBatch.StopwatchCreatedTicks;
        sourceBatch.CountedRetries = 1;
        sourceBatch.BrokerRejectionGeneration = sourceBatch.Generation;

        var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        MetadataManager metadataManager = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1);
        var drained = new List<ReadyBatch>();
        try
        {
            accumulator.MutePartition(new TopicPartition(Topic, 0));
            await Assert.That(accumulator.SplitAndReenqueue(sourceBatch, sourceBatch.Generation)).IsTrue();
            accumulator.UnmutePartition(new TopicPartition(Topic, 0));

            ReadyBatch rejectedSplit = await DrainOneAsync(accumulator, metadataManager);
            await Assert.That(rejectedSplit.RecordCount).IsEqualTo(4);
            accumulator.ReleaseBatchMemory(rejectedSplit);
            await Assert.That(accumulator.SplitAndReenqueue(rejectedSplit, rejectedSplit.Generation)).IsTrue();

            while (drained.Sum(static batch => batch.RecordCount) < tasks.Length)
            {
                drained.Add(await DrainOneAsync(accumulator, metadataManager));
            }

            await Assert.That(drained.Count).IsGreaterThan(1);
            await Assert.That(drained.Select(static batch => batch.RecordBatch.BaseSequence))
                .IsEquivalentTo([50, 52]);
            await Assert.That(drained.All(batch => batch.StopwatchCreatedTicks == originalCreatedTicks)).IsTrue();
            // A split does not hand the records a fresh ProducerOptions.Retries allowance.
            await Assert.That(drained.All(static batch => batch.CountedRetries == 1)).IsTrue();
            await Assert.That(drained.All(static batch => batch.BrokerRejectionGeneration == batch.Generation)).IsTrue();

            long baseOffset = 100L;
            foreach (ReadyBatch batch in drained)
            {
                CompleteAndReturn(accumulator, batch, baseOffset);
                baseOffset += batch.RecordCount;
            }

            for (int i = 0; i < tasks.Length; i++)
            {
                RecordMetadata awaited = await tasks[i];
                await Assert.That(awaited.Offset).IsEqualTo(100 + i);
                await Assert.That(callbacks[i].Offset).IsEqualTo(100 + i);
                // Append gives record i the timestamp 1000 + i; a split keeps it.
                await Assert.That(awaited.Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(1_000 + i);
                await Assert.That(callbacks[i].Timestamp).IsEqualTo(awaited.Timestamp);
            }

            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
            await sourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task SplitForSenderRetry_SignalsSenderWhenCompressedChildrenAreReady()
    {
        const string Topic = "sender-retry-split";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.Gzip,
            LingerMs = 0
        };
        var sourceBuilder = new PartitionBatch(new TopicPartition(Topic, 0), options);
        sourceBuilder.SetSplitBatchSizeLimit(4096);
        for (int i = 0; i < 8; i++)
        {
            Append(sourceBuilder, i, completionSource: null, callback: null);
        }

        ReadyBatch source = sourceBuilder.Complete()!;
        source.RecordBatch.BaseSequence = 40;
        source.MarkAsSplitBatch(maxRecordSize: 128, isRetry: true);
        source.MarkPreSerialized();
        source.TrySetMemoryReleased();

        await using var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        await using MetadataManager metadataManager = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1);
        int senderWakeups = 0;
        List<ReadyBatch> children = accumulator.SplitForSenderRetry(
            source,
            source.Generation,
            () => Interlocked.Increment(ref senderWakeups))!;
        try
        {
            foreach (ReadyBatch child in children)
            {
                child.WaitForPreSerializationIfStarted();
            }

            await Assert.That(children).Count().IsGreaterThan(1);
            await Assert.That(children.All(static child => child.IsPreSerialized)).IsTrue();
            await Assert.That(children.Sum(static child => child.RecordCount)).IsEqualTo(8);
            await Assert.That(senderWakeups).IsEqualTo(children.Count);

            int expectedSequence = 40;
            foreach (ReadyBatch child in children)
            {
                await Assert.That(child.RecordBatch.BaseSequence).IsEqualTo(expectedSequence);
                expectedSequence += child.RecordCount;
            }

            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).IsEmpty();
        }
        finally
        {
            long baseOffset = 0L;
            foreach (ReadyBatch child in children)
            {
                CompleteAndReturn(accumulator, child, baseOffset);
                baseOffset += child.RecordCount;
            }
        }
    }

    [Test]
    public async Task SplitForSenderRetry_LaterChildBuildFails_DiscardsUnstartedPreSerializationTasks()
    {
        const string Topic = "sender-retry-split-failure";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.Gzip,
            LingerMs = 0
        };
        var sourceBuilder = new PartitionBatch(new TopicPartition(Topic, 0), options);
        sourceBuilder.SetSplitBatchSizeLimit(4096);
        for (int i = 0; i < 8; i++)
        {
            Append(sourceBuilder, i, completionSource: null, callback: null);
        }

        ReadyBatch source = sourceBuilder.Complete()!;
        // The split reads its records from this list: the first child is built from readable
        // records, a later one hits the unreadable record and fails the build.
        (source.RecordBatch.Records as IDisposable)?.Dispose();
        source.RecordBatch.Records = new RecordsFailingFrom(readableCount: 5, count: 8);
        source.RecordBatch.BaseSequence = 0;
        source.MarkAsSplitBatch(maxRecordSize: 1, isRetry: true);
        source.MarkPreSerialized();
        source.TrySetMemoryReleased();

        await using var accumulator = new RecordAccumulator(options, new CompressionCodecRegistry());
        try
        {
            Task<List<ReadyBatch>?> splitTask = Task.Run(() => accumulator.SplitForSenderRetry(
                source,
                source.Generation,
                static () =>
                {
                }));

            await Assert.That(async () => await splitTask.WaitAsync(TimeSpan.FromSeconds(5)))
                .ThrowsExactly<InvalidOperationException>();
        }
        finally
        {
            source.Fail(new InvalidOperationException("Test cleanup."));
            accumulator.ReturnReadyBatch(source);
        }
    }

    [Test]
    public async Task Drain_AdaptiveBatchExpandsLocally_SplitsAndReenqueues()
    {
        const string Topic = "adaptive-local-split";
        const int RecordCount = 100;
        const int MaxRequestSize = 512;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 256,
            MaxRequestSize = MaxRequestSize,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.Gzip,
            LingerMs = 60_000
        };
        var codecs = new CompressionCodecRegistry();
        codecs.Register(new SizeSensitiveCompressionCodec(MaxRequestSize, options.BatchSize));
        await using var accumulator = new RecordAccumulator(options, codecs);
        await using MetadataManager metadataManager = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1);

        // Model a topic that has learned a strong ratio, allowing the adaptive parent
        // to grow well beyond BatchSize before its actual compression ratio is known.
        CompressionRatioEstimator estimator = AccumulatorTestHelpers.GetPrivateField<CompressionRatioEstimator>(
            accumulator,
            "_compressionRatioEstimator");
        for (int i = 0; i < 200; i++)
        {
            estimator.Update(Topic, CompressionType.Gzip, observedRatio: 0.1);
        }

        for (int i = 0; i < RecordCount; i++)
        {
            await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic)).IsTrue();
        }

        await AccumulatorTestHelpers.SealAllAsync(accumulator);

        HashSet<int> readyNodes = await WaitForReadyNodeAsync(accumulator, metadataManager);
        var firstDrain = new Dictionary<int, List<ReadyBatch>>();
        accumulator.Drain(
            metadataManager,
            readyNodes,
            MaxRequestSize,
            firstDrain,
            new Stack<List<ReadyBatch>>());

        await Assert.That(firstDrain).DoesNotContainKey(1);
        await Assert.That(accumulator.HasPendingWork()).IsTrue();

        int drainedRecords = 0;
        int childCount = 0;
        while (drainedRecords < RecordCount)
        {
            ReadyBatch child = await DrainOneAsync(accumulator, metadataManager);
            await Assert.That(child.IsRetry).IsFalse();
            drainedRecords += child.RecordCount;
            childCount++;
            CompleteAndReturn(accumulator, child, drainedRecords - child.RecordCount);
        }

        await Assert.That(childCount).IsGreaterThan(1);
        await Assert.That(drainedRecords).IsEqualTo(RecordCount);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.HasPendingWork()).IsFalse();
    }

    private static void Append(
        PartitionBatch batch,
        int index,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback)
    {
        byte[] value = new byte[120];
        value.AsSpan().Fill((byte)index);
        RecordAppendResult result = batch.TryAppendFromSpans(
            timestamp: 1_000 + index,
            keyData: default,
            keyIsNull: true,
            valueData: value,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource,
            callback,
            estimatedSize: PartitionBatch.EstimateRecordSize(0, value.Length, null, 0));
        if (!result.Success)
        {
            throw new InvalidOperationException("Test record did not fit.");
        }
    }

    private static async Task<ReadyBatch> DrainOneAsync(
        RecordAccumulator accumulator,
        MetadataManager metadataManager)
    {
        HashSet<int> readyNodes = await WaitForReadyNodeAsync(accumulator, metadataManager);

        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        accumulator.Drain(
            metadataManager,
            readyNodes,
            int.MaxValue,
            drainResult,
            new Stack<List<ReadyBatch>>());
        return drainResult[1][0];
    }

    private static async Task<HashSet<int>> WaitForReadyNodeAsync(
        RecordAccumulator accumulator,
        MetadataManager metadataManager)
    {
        var readyNodes = new HashSet<int>();
        await TestWait.UntilAsync(
            () =>
            {
                readyNodes.Clear();
                accumulator.Ready(metadataManager, readyNodes);
                return readyNodes.Contains(1);
            },
            TimeSpan.FromSeconds(5));
        return readyNodes;
    }

    private static void CompleteAndReturn(
        RecordAccumulator accumulator,
        ReadyBatch batch,
        long baseOffset)
    {
        batch.CompleteSend(baseOffset, timestamp: null);
        accumulator.ReleaseBatchMemory(batch);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);
    }

    private sealed class SizeSensitiveCompressionCodec(int expandedSize, int expandAboveBytes)
        : ICompressionCodec
    {
        public CompressionType Type => CompressionType.Gzip;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            int size = source.Length > expandAboveBytes ? expandedSize : 1;
            destination.GetSpan(size)[..size].Clear();
            destination.Advance(size);
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    /// <summary>Records that can be read up to <paramref name="readableCount"/>, then throw.</summary>
    private sealed class RecordsFailingFrom(int readableCount, int count) : IReadOnlyList<Record>
    {
        private static readonly byte[] s_value = new byte[120];

        public int Count => count;

        public Record this[int index]
        {
            get
            {
                return index < readableCount
                    ? new Record { Value = s_value, OffsetDelta = index }
                    : throw new InvalidOperationException("Injected record read failure.");
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            throw new NotSupportedException();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
