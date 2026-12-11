using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for RecordAccumulator.Ready() push-based notification system.
/// Verifies that Ready() drains only notified partitions (O(n_ready)) instead of
/// scanning all partitions (O(n_all)).
/// </summary>
public class RecordAccumulatorReadyTests
{
    private static ProducerOptions CreateTestOptions(
        int batchSize = 1000,
        int lingerMs = 10,
        CompressionType compressionType = CompressionType.None,
        bool enableIdempotence = true,
        int maxInFlight = 5)
    {
        return new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = batchSize,
            LingerMs = lingerMs,
            CompressionType = compressionType,
            EnableIdempotence = enableIdempotence,
            MaxInFlightRequestsPerConnection = maxInFlight
        };
    }

    /// <summary>
    /// Creates a MetadataManager with partition leader metadata populated.
    /// </summary>
    private static MetadataManager CreateMetadataManager(string topic, int partitionCount, int nodeId = 1)
    {
        var manager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);

        var partitions = new List<PartitionMetadata>();
        for (int i = 0; i < partitionCount; i++)
        {
            partitions.Add(new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = i,
                LeaderId = nodeId,
                ReplicaNodes = [nodeId],
                IsrNodes = [nodeId]
            });
        }

        var response = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = nodeId, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic,
                    Partitions = partitions
                }
            ]
        };

        manager.Metadata.Update(response);
        return manager;
    }

    [Test]
    public async Task Ready_AfterSealingBatch_ReturnsReadyNode()
    {
        // Arrange: Create an accumulator with a small batch size so we can seal by filling it
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill the first batch until seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Act: Call Ready()
            var readyNodes = new HashSet<int>();
            (int nextCheckDelayMs, bool unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);

            // Assert: Node 1 should be ready (partition 0's leader)
            await Assert.That(readyNodes).Contains(1);
            await Assert.That(unknownLeadersExist).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    [Arguments(CompressionType.None)]
    [Arguments(CompressionType.Gzip)]
    public async Task Seal_ChecksumsUncompressedRecordsOnlyWhenTheyAreSentUncompressed(CompressionType compressionType)
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0, compressionType: compressionType);
        var codec = new ContextRecordingCompressionCodec(compressionType);
        var compressionCodecs = new CompressionCodecRegistry();
        if (compressionType != CompressionType.None)
        {
            compressionCodecs.Register(codec);
        }

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        ReadyBatch? batch = null;

        try
        {
            // Background pre-serialization must not run in the appending caller's execution context.
            s_callerContext.Value = "caller";
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);
            s_callerContext.Value = null;
            await Assert.That(appended).IsTrue();

            var readyNodes = new HashSet<int>();
            await TestWait.UntilAsync(
                () =>
                {
                    readyNodes.Clear();
                    accumulator.Ready(metadataManager, readyNodes);
                    return readyNodes.Contains(1);
                },
                TimeSpan.FromSeconds(5));

            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);
            batch = drainResult[1][0];

            await Assert.That(batch.RecordBatch.HasPreEncodedRecordsCrc)
                .IsEqualTo(compressionType == CompressionType.None);
            if (compressionType != CompressionType.None)
            {
                await Assert.That(codec.CompressCount).IsEqualTo(1);
                await Assert.That(codec.ObservedCallerContext).IsFalse();
            }

            var wire = new ArrayBufferWriter<byte>();
            batch.RecordBatch.Write(wire, compressionType, compressionCodecs);
            var reader = new KafkaProtocolReader(wire.WrittenMemory);
            using var decoded = RecordBatch.Read(ref reader, compressionCodecs, wire.WrittenCount, checkCrcs: true);
            await Assert.That(decoded.Records.Count).IsEqualTo(1);
        }
        finally
        {
            s_callerContext.Value = null;
            CompleteAndReturnIfDrained(accumulator, batch);
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    private static readonly AsyncLocal<string?> s_callerContext = new();

    [Test]
    public async Task Ready_SealedCompressedBatch_DoesNotCompressOnSenderCoordinator()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0, compressionType: CompressionType.Gzip);

        var codec = new CountingCompressionCodec(CompressionType.Gzip);
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(codec);

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        ReadyBatch? batch = null;

        try
        {
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);
            await Assert.That(appended).IsTrue();

            await TestWait.UntilAsync(
                () => codec.CompressCount > 0,
                TimeSpan.FromSeconds(5));
            int compressCountBeforeReady = codec.CompressCount;

            var readyNodes = new HashSet<int>();
            bool unknownLeadersExist = false;
            await TestWait.UntilAsync(
                () =>
                {
                    readyNodes.Clear();
                    (_, unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);
                    return readyNodes.Contains(1);
                },
                TimeSpan.FromSeconds(5));

            await Assert.That(codec.CompressCount).IsEqualTo(compressCountBeforeReady);
            await Assert.That(readyNodes).Contains(1);
            await Assert.That(unknownLeadersExist).IsFalse();

            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);

            await Assert.That(drainResult).ContainsKey(1);
            await Assert.That(drainResult[1].Count).IsEqualTo(1);
            batch = drainResult[1][0];
            await Assert.That(codec.CompressCount).IsEqualTo(compressCountBeforeReady);
        }
        finally
        {
            CompleteAndReturnIfDrained(accumulator, batch);
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Append_SealedCompressedBatch_DoesNotWaitForCompressionWorker()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 50, compressionType: CompressionType.Gzip);
        var codec = new BlockingCompressionCodec(CompressionType.Gzip);
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(codec);

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            var fillTask = Task.Run(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    accumulator.TryAppendWithCompletion("test-topic", 0,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        pooledKey, pooledValue, null, 0, completion);
                }
            });

            await codec.CompressStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fillTask.WaitAsync(TimeSpan.FromSeconds(5));

            Task<bool> appendWhileCompressionBlocked = accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                ReadOnlySpan<byte>.Empty,
                valueIsNull: true,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None).AsTask();

            await appendWhileCompressionBlocked.WaitAsync(TimeSpan.FromSeconds(5));

            var readyNodesWhileBlocked = new HashSet<int>();
            var topicPartition = new TopicPartition("test-topic", 0);
            ConcurrentQueue<TopicPartition> readyQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_readyPartitions");
            readyQueue.Enqueue(topicPartition);

            accumulator.Ready(metadataManager, readyNodesWhileBlocked);
            await Assert.That(readyNodesWhileBlocked).IsEmpty();
            await Assert.That(readyQueue.Count).IsEqualTo(1);

            readyNodesWhileBlocked.Clear();
            accumulator.Ready(metadataManager, readyNodesWhileBlocked);
            await Assert.That(readyNodesWhileBlocked).IsEmpty();
            await Assert.That(readyQueue.Count).IsEqualTo(1);

            codec.AllowCompression.SetResult();

            await TestWait.UntilAsync(
                () =>
                {
                    var readyNodes = new HashSet<int>();
                    accumulator.Ready(metadataManager, readyNodes);
                    return readyNodes.Contains(1);
                },
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            codec.AllowCompression.TrySetResult();
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Drain_UnpreSerializedTrackedPartition_ReenqueuesNotification()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0, compressionType: CompressionType.Gzip);
        var codec = new BlockingCompressionCodec(CompressionType.Gzip);
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(codec);

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();
            await codec.CompressStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var topicPartition = new TopicPartition("test-topic", 0);
            Dictionary<int, List<TopicPartition>> trackedPartitions = GetPrivateField<Dictionary<int, List<TopicPartition>>>(
                accumulator,
                "_readyPartitionsPerNode");
            trackedPartitions[1] = [topicPartition];

            var readyNodes = new HashSet<int> { 1 };
            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            ConcurrentQueue<TopicPartition> readyQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_readyPartitions");

            accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);

            await Assert.That(drainResult).IsEmpty();
            await Assert.That(readyQueue.Count).IsEqualTo(1);
        }
        finally
        {
            codec.AllowCompression.TrySetResult();
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_NoSealedBatches_ReturnsEmpty()
    {
        // Arrange: Large batch size and long linger so appending one fire-and-forget record won't seal.
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            // Act: Call Ready()
            var readyNodes = new HashSet<int>();
            (int _, bool unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);

            // Assert: No nodes should be ready (batch not sealed yet)
            await Assert.That(readyNodes).IsEmpty();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_LingerMs0_AwaitedAppend_SealsInline()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();

            bool appended = accumulator.TryAppendWithCompletion("test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, completion);

            await Assert.That(appended).IsTrue();

            var readyNodes = new HashSet<int>();
            (int _, bool unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);

            await Assert.That(readyNodes).Contains(1);
            await Assert.That(unknownLeadersExist).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_CompressedBatch_UsesLearnedRatioForOutputCapacity()
    {
        const string Topic = "test-topic";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1024 * 1024,
            MaxRequestSize = 8 * 1024 * 1024,
            BufferMemory = 32 * 1024 * 1024,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var codecs = new CompressionCodecRegistry();
        await using var accumulator = new RecordAccumulator(options, codecs);
        await using MetadataManager metadataManager = CreateMetadataManager(Topic, 1, nodeId: 1);
        CompressionRatioEstimator estimator = GetPrivateField<CompressionRatioEstimator>(accumulator, "_compressionRatioEstimator");
        for (int i = 0; i < 200; i++)
        {
            estimator.Update(Topic, CompressionType.Gzip, observedRatio: 0.1);
        }

        ReadyBatch? batch = null;
        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                Topic, partition: 0, timestamp: 0, keyData: default, keyIsNull: true,
                valueData: new byte[5 * 1024 * 1024], valueIsNull: false,
                headers: null, headerCount: 0, callback: null,
                CancellationToken.None, partitionCount: 1);
            await Assert.That(appended).IsTrue();
            batch = await DrainSingleReadyBatchAsync(accumulator, metadataManager);
            await Assert.That(batch.RecordBatch.PreEncodedRecordsLength).IsGreaterThan(4 * 1024 * 1024);
            await Assert.That(batch.RecordBatch.PreCompressedRecords!.Length).IsLessThanOrEqualTo(1024 * 1024);
        }
        finally
        {
            CompleteAndReturnIfDrained(accumulator, batch);
        }
    }

    [Test]
    public async Task Ready_LingerMs0_CompressedAwaitedAppend_StartsPreSerialization()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0, compressionType: CompressionType.Gzip);
        var codec = new CountingCompressionCodec(CompressionType.Gzip);
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(codec);

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        ReadyBatch? batch = null;

        try
        {
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            batch = await DrainSingleReadyBatchAsync(accumulator, metadataManager);

            await Assert.That(batch.IsPreSerialized).IsTrue();
            await Assert.That(batch.RecordBatch.HasPreCompressedRecords).IsTrue();
            await Assert.That(codec.CompressCount).IsEqualTo(1);
        }
        finally
        {
            CompleteAndReturnIfDrained(accumulator, batch);
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_LingerMs0_FireAndForgetSpanAppend_SealsInline()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            var readyNodes = new HashSet<int>();
            (int _, bool unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);

            await Assert.That(readyNodes).Contains(1);
            await Assert.That(unknownLeadersExist).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_LingerMs0_CompressedSpanAppend_StartsPreSerialization()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0, compressionType: CompressionType.Gzip);
        var codec = new CountingCompressionCodec(CompressionType.Gzip);
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(codec);

        var accumulator = new RecordAccumulator(options, compressionCodecs);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        ReadyBatch? batch = null;

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            batch = await DrainSingleReadyBatchAsync(accumulator, metadataManager);

            await Assert.That(batch.IsPreSerialized).IsTrue();
            await Assert.That(batch.RecordBatch.HasPreCompressedRecords).IsTrue();
            await Assert.That(codec.CompressCount).IsEqualTo(1);
        }
        finally
        {
            CompleteAndReturnIfDrained(accumulator, batch);
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_MutedPartition_SkipsNotification()
    {
        // Arrange
        ProducerOptions options = CreateTestOptions(batchSize: 50, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Mute the partition before calling Ready
            accumulator.MutePartition(new TopicPartition("test-topic", 0));

            // Act
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);

            // Assert: No nodes should be ready (partition is muted)
            await Assert.That(readyNodes).IsEmpty();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_UnknownLeader_SetsUnknownLeadersExist()
    {
        // Arrange: Create metadata WITHOUT partition info so leader is unknown
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var metadataManager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Act: Ready() with no metadata
            var readyNodes = new HashSet<int>();
            (int _, bool unknownLeadersExist) = accumulator.Ready(metadataManager, readyNodes);

            // Assert: No nodes ready, but unknownLeadersExist should be true
            await Assert.That(readyNodes).IsEmpty();
            await Assert.That(unknownLeadersExist).IsTrue();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_CalledTwice_SecondCallReturnsEmpty()
    {
        // Verifies that draining the notification queue means subsequent Ready() calls
        // don't re-process already-drained partitions.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // First Ready() - drains the notification
            var readyNodes1 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes1);
            await Assert.That(readyNodes1).Contains(1);

            // Second Ready() - no new notifications, should be empty
            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes2);
            await Assert.That(readyNodes2).IsEmpty();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_UnmutePartition_ReNotifiesReadyPartition()
    {
        // Verifies that unmuting a partition with sealed batches triggers a new notification.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Mute the partition and drain the notification queue
            var tp = new TopicPartition("test-topic", 0);
            accumulator.MutePartition(tp);
            var readyNodes1 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes1);
            await Assert.That(readyNodes1).IsEmpty();

            // Unmute - this should re-enqueue the notification
            accumulator.UnmutePartition(tp);

            // Now Ready() should find the sealed batch
            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes2);
            await Assert.That(readyNodes2).Contains(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task MutePartition_IsReferenceCounted_ReadyResumesOnlyAfterLastUnmute()
    {
        // Overlapping mute holders (independent BrokerSenders, crash-recovery barriers) must
        // each release before Ready() may drain the partition again. Muting a partition that
        // has never been appended to must be honored once appends arrive.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        var tp = new TopicPartition("test-topic", 0);

        try
        {
            await Assert.That(accumulator.IsMuted(tp)).IsFalse();

            accumulator.MutePartition(tp);
            accumulator.MutePartition(tp);
            await Assert.That(accumulator.IsMuted(tp)).IsTrue();

            for (int i = 0; i < 10; i++)
            {
                AccumulatorTestHelpers.AppendAwaitedNullRecord(accumulator, pool, "test-topic");
            }

            // One holder releasing leaves the partition muted: Ready() drops the notification.
            accumulator.UnmutePartition(tp);
            await Assert.That(accumulator.IsMuted(tp)).IsTrue();
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).IsEmpty();

            // The last holder releasing re-notifies the sealed batches.
            accumulator.UnmutePartition(tp);
            await Assert.That(accumulator.IsMuted(tp)).IsFalse();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);

            // An unbalanced release is a no-op, not an underflow into a muted state.
            accumulator.UnmutePartition(tp);
            await Assert.That(accumulator.IsMuted(tp)).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_MultiplePartitions_OnlyReportsReadyOnes()
    {
        // Verifies that with many partitions, only the ones with sealed batches are reported.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 10, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Only fill partition 3 enough to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 3,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Append one record to partition 7 (not enough to seal)
            PooledValueTaskSource<RecordMetadata> completion2 = pool.Rent();
            accumulator.TryAppendWithCompletion("test-topic", 7,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, completion2);

            // Act
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);

            // Assert: Node 1 should be ready (partition 3 has sealed batch)
            await Assert.That(readyNodes).Count().IsEqualTo(1);
            await Assert.That(readyNodes).Contains(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_BackoffBatch_ActiveBackoff_DoesNotReport()
    {
        // Arrange: Create, seal, drain a batch, then reenqueue it with a far-future backoff.
        // Verify that Ready() does not report the node while backoff is active.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Drain the sealed batch via Ready() + Drain()
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);

            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);
            await Assert.That(drainResult).ContainsKey(1);

            ReadyBatch batch = drainResult[1][0];

            // Set backoff far in the future (10 seconds) and reenqueue
            batch.RetryNotBefore = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 10);
            accumulator.Reenqueue(batch, 0);

            // Act: Ready() during backoff - should NOT report the node as ready.
            var readyNodesDuringBackoff = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodesDuringBackoff);
            await Assert.That(readyNodesDuringBackoff).IsEmpty();

            // A second call should also be empty (no per-cycle churn).
            var readyNodesDuringBackoff2 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodesDuringBackoff2);
            await Assert.That(readyNodesDuringBackoff2).IsEmpty();
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Ready_BackoffBatch_ExpiredBackoff_ReportsReady()
    {
        // Arrange: Create, seal, drain a batch, then reenqueue it with an already-expired backoff.
        // Verify that Ready() reports the node immediately when backoff is in the past.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Fill to seal
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Drain the sealed batch via Ready() + Drain()
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);

            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);
            await Assert.That(drainResult).ContainsKey(1);

            ReadyBatch batch = drainResult[1][0];

            // Set backoff in the past (already expired) and reenqueue
            batch.RetryNotBefore = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
            accumulator.Reenqueue(batch, 0);

            // Act: Ready() should report the node immediately (backoff already expired).
            var readyNodesAfterBackoff = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodesAfterBackoff);
            await Assert.That(readyNodesAfterBackoff).Contains(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyPartitionsQueue_SealViaLinger_EnqueuesNotification()
    {
        // Tests that sealing via linger/flush also pushes to the notification queue.
        // Use large batch size so only linger (not size) triggers seal.
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            ConcurrentQueue<TopicPartition> lingerQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions");
            await Assert.That(lingerQueue.Count).IsEqualTo(1);

            object partitionDeque = GetPartitionDeque(accumulator, "test-topic", 0);
            object currentBatch = partitionDeque.GetType().GetField("CurrentBatch")!.GetValue(partitionDeque)!;
            long expiredCreatedTicks = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 20;
            SetInstanceField(currentBatch, "_createdStopwatchTimestamp", expiredCreatedTicks);
            SetPrivateField(accumulator, "_oldestBatchCreatedTicks", expiredCreatedTicks);

            // Seal via linger expiry (doesn't wait for delivery like FlushAsync does)
            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(lingerQueue.IsEmpty).IsTrue();

            // Act: Ready() should find the sealed batch
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);

            // Assert
            await Assert.That(readyNodes).Contains(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task ExpireLingerAsync_MutedPartition_KeepsBatchOpenUntilUnmuted()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);
        var topicPartition = new TopicPartition("test-topic", 0);
        accumulator.MutePartition(topicPartition);

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();
            await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue();
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue();
            await Assert.That(GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions").IsEmpty).IsTrue();
            await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(5_000)).IsEqualTo(5_000);

            Task<bool> lingerWakeup = accumulator.WaitForLingerWakeupAsync(5_000).AsTask();
            accumulator.UnmutePartition(topicPartition);
            await Assert.That(await lingerWakeup).IsTrue();
            await accumulator.ExpireLingerAsync(CancellationToken.None);
            await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsFalse();

            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);
        }
        finally
        {
            accumulator.UnmutePartition(topicPartition);
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task ZeroLinger_SerializedPartition_KeepsNextBatchOpenWhilePreviousQueued()
    {
        ProducerOptions options = CreateTestOptions(
            batchSize: 100_000,
            lingerMs: 0,
            enableIdempotence: false,
            maxInFlight: 1);
        await using var accumulator = new RecordAccumulator(options);

        bool firstAppended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "first"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(firstAppended).IsTrue();
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsFalse();
        await Assert.That(accumulator.GetPartitionQueueBytes("test-topic", 0)).IsGreaterThan(0);

        bool secondAppended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "second"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(secondAppended).IsTrue();
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue();

        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue();
    }

    [Test]
    public async Task ZeroLinger_NonIdempotentPipeline_FillsWhilePreviousBatchQueued()
    {
        ProducerOptions options = CreateTestOptions(
            batchSize: 100_000,
            lingerMs: 0,
            enableIdempotence: false,
            maxInFlight: 2);
        await using var accumulator = new RecordAccumulator(options);

        bool firstAppended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "first"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(firstAppended).IsTrue();
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? firstBatch)).IsTrue();

        bool secondAppended = await accumulator.AppendFromSpansAsync(
            "test-topic",
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            "second"u8,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            CancellationToken.None,
            partitionCount: 1);

        await Assert.That(secondAppended).IsTrue();
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue()
            .Because("an in-flight predecessor should keep the next partial batch open");

        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions").IsEmpty).IsTrue();
        await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(5_000)).IsEqualTo(5_000);

        while (await accumulator.WaitForLingerWakeupAsync(1))
        {
        }

        Task<bool> lingerWakeup = accumulator.WaitForLingerWakeupAsync(5_000).AsTask();

        firstBatch!.CompleteSend(baseOffset: 0, timestamp: DateTimeOffset.UtcNow);
        accumulator.OnBatchExitsPipeline(firstBatch);
        await Assert.That(await lingerWakeup).IsTrue();
        accumulator.ReturnReadyBatch(firstBatch);

        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? secondBatch)).IsTrue()
            .Because("the partial batch should seal after its predecessor exits");

        secondBatch!.CompleteSend(baseOffset: 1, timestamp: DateTimeOffset.UtcNow);
        accumulator.OnBatchExitsPipeline(secondBatch);
        accumulator.ReturnReadyBatch(secondBatch);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LingerPartitionsQueue_FullBatchRotations_KeepOneNotificationPerPartition(bool appendFromSpans)
    {
        var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 256, lingerMs: 60_000));
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        int drained = 0;
        try
        {
            // Full batches rotate independently of the linger sweep. Leaving their
            // notification queued must not enqueue another copy for each new batch.
            for (int i = 0; i < 512; i++)
            {
                if (appendFromSpans)
                {
                    bool appended = await accumulator.AppendFromSpansAsync("test-topic", 0,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        ReadOnlySpan<byte>.Empty, true, ReadOnlySpan<byte>.Empty, true,
                        null, 0, null, CancellationToken.None);
                    await Assert.That(appended).IsTrue();
                }
                else
                {
                    accumulator.TryAppendWithCompletion("test-topic", 0,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        PooledMemory.Null, PooledMemory.Null, null, 0, pool.Rent());
                }

                while (accumulator.TryDrainBatch(out ReadyBatch? batch))
                {
                    batch!.CompleteSend(baseOffset: drained++, timestamp: DateTimeOffset.UtcNow);
                    accumulator.OnBatchExitsPipeline(batch);
                    accumulator.ReturnReadyBatch(batch);
                }
            }

            await Assert.That(drained).IsGreaterThan(10);
            ConcurrentQueue<TopicPartition> queue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions");
            await Assert.That(queue.Count).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task LingerPartitionsQueue_SameCurrentBatch_QueuesOnce()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            ConcurrentQueue<TopicPartition> lingerQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions");
            await Assert.That(lingerQueue.Count).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task LingerPartitionsQueue_AwaitedAppendRequeuesWhenFlagCleared()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                "value"u8,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);

            await Assert.That(appended).IsTrue();

            ConcurrentQueue<TopicPartition> lingerQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions");
            await Assert.That(lingerQueue.TryDequeue(out _)).IsTrue();

            object partitionDeque = GetPartitionDeque(accumulator, "test-topic", 0);
            SetInstanceField(partitionDeque, "LingerQueued", 0);
            object currentBatch = partitionDeque.GetType().GetField("CurrentBatch")!.GetValue(partitionDeque)!;
            SetInstanceField(currentBatch, "_createdStopwatchTimestamp", Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20);

            PooledValueTaskSource<RecordMetadata> secondCompletion = pool.Rent();
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);
            accumulator.TryAppendWithCompletion("test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, secondCompletion);

            await Assert.That(lingerQueue.Count).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ExpireLingerAsync_RaisesStaleOldestBatchHintToSurvivingBatch()
    {
        ProducerOptions options = CreateTestOptions(batchSize: 100_000, lingerMs: 10_000);
        var accumulator = new RecordAccumulator(options);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            bool appended = await accumulator.AppendAsync(
                "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, null, null, CancellationToken.None);

            await Assert.That(appended).IsTrue();

            long createdTicks = GetPrivateField<long>(accumulator, "_oldestBatchCreatedTicks");
            long staleHint = Math.Max(0, createdTicks - Stopwatch.Frequency * 20);
            SetPrivateField(accumulator, "_oldestBatchCreatedTicks", staleHint);
            ConcurrentQueue<TopicPartition> lingerQueue = GetPrivateField<ConcurrentQueue<TopicPartition>>(accumulator, "_lingerPartitions");

            await accumulator.ExpireLingerAsync(CancellationToken.None);

            // The sweep visited every queued partition, so it raises the stale hint to the
            // surviving batch's creation time. Without the raise, the linger loop's deadline
            // wait would floor at 1 ms against the long-gone hint (issue #2114).
            await Assert.That(GetPrivateField<long>(accumulator, "_oldestBatchCreatedTicks"))
                .IsEqualTo(createdTicks);
            await Assert.That(lingerQueue.Count).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task Drain_MaxRequestSizeExceeded_ReenqueuesSkippedPartitions()
    {
        // Regression test: when DrainBatchesForOneNode hits maxRequestSize and breaks,
        // the skipped partitions' notifications were lost — their batches stayed in the deque
        // forever because Ready() had already consumed the notifications.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        await using var accumulator = new RecordAccumulator(options);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        // All 3 partitions on the same node
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", 3, nodeId: 1);

        var pooledKey = new PooledMemory(null, 0, isNull: true);
        var pooledValue = new PooledMemory(null, 0, isNull: true);

        // Seal batches on all 3 partitions
        for (int p = 0; p < 3; p++)
        {
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", p,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }
        }

        // Ready() consumes notifications for all 3 partitions
        var readyNodes = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes);
        await Assert.That(readyNodes).Contains(1);

        // Budget exactly one framed batch so the other 2 partitions are skipped.
        // This should re-enqueue notifications for both skipped partitions.
        ReadyBatch firstBatch = PeekFirstReadyBatch(accumulator, "test-topic", partition: 0);
        int maxRequestSize = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            "test-topic",
            firstBatch.EncodedSize);
        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        var batchListPool = new Stack<List<ReadyBatch>>();
        accumulator.Drain(metadataManager, readyNodes, maxRequestSize, drainResult, batchListPool);

        // Verify only 1 batch was drained (maxRequestSize too small for more)
        await Assert.That(drainResult).ContainsKey(1);
        await Assert.That(drainResult[1]).Count().IsEqualTo(1);

        // Key assertion: a subsequent Ready() call must find the remaining partitions
        // because Drain re-enqueued their notifications.
        var readyNodes2 = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes2);
        await Assert.That(readyNodes2).Contains(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task Drain_MaxRequestSizeBudgetIncludesProduceRequestFraming()
    {
        const string Topic = "test-topic";
        ProducerOptions options = CreateTestOptions(batchSize: 50, lingerMs: 10_000);
        await using var accumulator = new RecordAccumulator(options);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadataManager = CreateMetadataManager(Topic, partitionCount: 2, nodeId: 1);
        var nullMemory = new PooledMemory(null, 0, isNull: true);

        for (int partition = 0; partition < 2; partition++)
        {
            for (int record = 0; record < 2; record++)
            {
                bool appended = accumulator.TryAppendWithCompletion(
                    Topic,
                    partition,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    nullMemory,
                    nullMemory,
                    headers: null,
                    headerCount: 0,
                    pool.Rent());
                await Assert.That(appended).IsTrue();
            }
        }

        ReadyBatch firstBatch = PeekFirstReadyBatch(accumulator, Topic, partition: 0);
        ReadyBatch secondBatch = PeekFirstReadyBatch(accumulator, Topic, partition: 1);
        int encodedBatchesOnlyBudget = firstBatch.EncodedSize + secondBatch.EncodedSize;
        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            Topic,
            firstBatch.EncodedSize)).IsLessThanOrEqualTo(encodedBatchesOnlyBudget);

        var readyNodes = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes);
        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        var batchListPool = new Stack<List<ReadyBatch>>();
        accumulator.Drain(
            metadataManager,
            readyNodes,
            encodedBatchesOnlyBudget,
            drainResult,
            batchListPool);

        await Assert.That(drainResult[1]).Count().IsEqualTo(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task Drain_CompressedHeadExceedsMaxRequestSize_FailsLocally()
    {
        const string Topic = "test-topic";
        const int MaxRequestSize = 256;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            MaxRequestSize = MaxRequestSize,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ExpandingCompressionCodec(
            CompressionType.Gzip,
            compressedSize: MaxRequestSize));

        await using var accumulator = new RecordAccumulator(options, compressionCodecs);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadataManager = CreateMetadataManager(Topic, partitionCount: 1, nodeId: 1);
        var acknowledged = new List<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
        accumulator.OnRecordsFailed = (partition, offset, _, count, exception) =>
            acknowledged.Add((partition, offset, count, exception));
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        ValueTask<RecordMetadata> completionTask = completion.Task;

        bool appended = await accumulator.AppendAsync(
            Topic,
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completion,
            callback: null,
            CancellationToken.None);
        await Assert.That(appended).IsTrue();

        var readyNodes = new HashSet<int>();
        await TestWait.UntilAsync(
            () =>
            {
                readyNodes.Clear();
                accumulator.Ready(metadataManager, readyNodes);
                return readyNodes.Contains(1);
            },
            TimeSpan.FromSeconds(5));

        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        var batchListPool = new Stack<List<ReadyBatch>>();
        accumulator.Drain(
            metadataManager,
            readyNodes,
            MaxRequestSize,
            drainResult,
            batchListPool);

        await Assert.That(drainResult).DoesNotContainKey(1);
        ProduceException? exception = await Assert.ThrowsAsync<ProduceException>(async () => await completionTask);
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(Topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(acknowledged).IsEquivalentTo([(new TopicPartition(Topic, 0), -1L, 1, (Exception?)exception)]);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.HasPendingWork()).IsFalse();
    }

    /// <summary>
    /// A batch the accumulator fails itself never reaches a BrokerSender, so the accumulator must
    /// report it to the transaction (with the batch's stamp, before the records complete), or the
    /// transaction could commit without those records.
    /// </summary>
    [Test]
    public async Task Drain_TransactionalHeadExceedsMaxRequestSize_ReportsFailureBeforeCompleting()
    {
        const string Topic = "test-topic";
        const int MaxRequestSize = 256;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            TransactionalId = "test-txn-id",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            MaxRequestSize = MaxRequestSize,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ExpandingCompressionCodec(
            CompressionType.Gzip,
            compressedSize: MaxRequestSize));

        await using var accumulator = new RecordAccumulator(options, compressionCodecs);
        accumulator.ProducerId = 42;
        accumulator.ProducerEpoch = 5;
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadataManager = CreateMetadataManager(Topic, partitionCount: 1, nodeId: 1);
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        ValueTask<RecordMetadata> completionTask = completion.Task;
        var reports = new ConcurrentQueue<(long ProducerId, short Epoch, ErrorCode ErrorCode, bool Completed)>();
        accumulator.OnTransactionalBatchFailed = (producerId, epoch, errorCode, _) =>
        {
            reports.Enqueue((producerId, epoch, errorCode, completionTask.IsCompleted));
            return true;
        };

        bool appended = await accumulator.AppendAsync(
            Topic,
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completion,
            callback: null,
            CancellationToken.None);
        await Assert.That(appended).IsTrue();

        var readyNodes = new HashSet<int>();
        await TestWait.UntilAsync(
            () =>
            {
                readyNodes.Clear();
                accumulator.Ready(metadataManager, readyNodes);
                return readyNodes.Contains(1);
            },
            TimeSpan.FromSeconds(5));

        accumulator.Drain(
            metadataManager,
            readyNodes,
            MaxRequestSize,
            new Dictionary<int, List<ReadyBatch>>(),
            new Stack<List<ReadyBatch>>());

        ProduceException? exception = await Assert.ThrowsAsync<ProduceException>(async () => await completionTask);
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(reports.ToArray()).IsEquivalentTo(
            [(42L, (short)5, ErrorCode.MessageTooLarge, false)]);
    }

    [Test]
    public async Task PreSerialization_TransactionalBatchCompressionFails_ReportsFailureBeforeCompleting()
    {
        const string Topic = "test-topic";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            TransactionalId = "test-txn-id",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ThrowingCompressionCodec(CompressionType.Gzip));

        await using var accumulator = new RecordAccumulator(options, compressionCodecs);
        accumulator.ProducerId = 42;
        accumulator.ProducerEpoch = 5;
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        ValueTask<RecordMetadata> completionTask = completion.Task;
        var reports = new ConcurrentQueue<(long ProducerId, short Epoch, ErrorCode ErrorCode, bool Completed)>();
        accumulator.OnTransactionalBatchFailed = (producerId, epoch, errorCode, _) =>
        {
            reports.Enqueue((producerId, epoch, errorCode, completionTask.IsCompleted));
            return true;
        };

        bool appended = await accumulator.AppendAsync(
            Topic,
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completion,
            callback: null,
            CancellationToken.None);
        await Assert.That(appended).IsTrue();

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await completionTask.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.That(reports.ToArray()).IsEquivalentTo(
            [(42L, (short)5, ErrorCode.UnknownServerError, false)]);
    }

    /// <summary>
    /// The failed batch leaves its partition queue before it is reported, so the purge neither
    /// counts it nor waits for its pre-serialization worker.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task PreSerialization_CompressionFails_InterceptorCanPurgeQueue(CancellationToken cancellationToken)
    {
        const string Topic = "test-topic";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ThrowingCompressionCodec(CompressionType.Gzip));

        // Not disposed with await using: disposal would hang behind the deadlock this test detects.
        var accumulator = new RecordAccumulator(options, compressionCodecs);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        ValueTask<RecordMetadata> completionTask = completion.Task;
        var acknowledged = new ConcurrentQueue<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
        var purged = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.OnRecordsFailed = (partition, offset, _, count, exception) =>
        {
            acknowledged.Enqueue((partition, offset, count, exception));
            purged.TrySetResult(accumulator.Purge(
                PurgeOptions.Queue, new ProduceException(ProduceErrorKind.Purged, "purged")));
        };

        bool appended = await accumulator.AppendAsync(
            Topic,
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completion,
            callback: null,
            cancellationToken);
        await Assert.That(appended).IsTrue();

        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await completionTask);
        await Assert.That(await purged.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)).IsEqualTo(0);

        // The batch is cleaned up after the report returns.
        await accumulator.FlushAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await WaitForPipelineExitAsync(accumulator, cancellationToken);

        // The purge does not report the batch again.
        await Assert.That(acknowledged).IsEquivalentTo([(new TopicPartition(Topic, 0), -1L, 1, (Exception?)failure)]);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
        await accumulator.DisposeAsync();
    }

    [Test]
    [Arguments(PurgeOptions.Queue)]
    [Arguments(PurgeOptions.All)]
    [Timeout(60_000)]
    public async Task PreSerialization_CompressionFails_DeliveryHandlerCanPurge(
        PurgeOptions purgeOptions,
        CancellationToken cancellationToken)
    {
        // Not disposed with await using: disposal would hang behind the deadlock this test detects.
        RecordAccumulator accumulator = CreateAccumulatorWithFailingCompression();
        var failures = new ConcurrentQueue<Exception?>();
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await AppendWithHandlerAsync(
            accumulator,
            (_, exception) =>
            {
                failures.Enqueue(exception);
                accumulator.Purge(purgeOptions, new ProduceException(ProduceErrorKind.Purged, "purged"));
                purged.TrySetResult();
            },
            cancellationToken);
        await accumulator.ExpireLingerAsync(cancellationToken);

        await purged.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await accumulator.FlushAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await WaitForPipelineExitAsync(accumulator, cancellationToken);

        // The purge does not call the handler again.
        await Assert.That(failures).Count().IsEqualTo(1);
        await Assert.That(failures.Single()).IsTypeOf<InvalidOperationException>();
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
        await accumulator.DisposeAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task PreSerialization_CompressionFails_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        await using RecordAccumulator accumulator = CreateAccumulatorWithFailingCompression();

        // The pre-serialization worker fails the batch.
        await AssertFlushWaitsForDeliveryHandlerAsync(accumulator, handlerPurges, failBatch: null, cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task Purge_QueuedBatch_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () => accumulator.Purge(PurgeOptions.Queue, new ProduceException(ProduceErrorKind.Purged, "purged")),
            cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task Purge_OpenBatch_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 60_000));

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () => accumulator.Purge(PurgeOptions.Queue, new ProduceException(ProduceErrorKind.Purged, "purged")),
            cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task Purge_SentBatch_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", partitionCount: 1);

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () =>
            {
                DrainReady(accumulator, metadataManager, maxRequestSize: int.MaxValue);
                accumulator.Purge(PurgeOptions.InFlight, new ProduceException(ProduceErrorKind.Purged, "purged"));
            },
            cancellationToken);
    }

    /// <summary>The sender cleans up a purged batch when its response arrives, also while a handler runs.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task Purge_SentBatch_SenderCleanupDoesNotEndFlush(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", partitionCount: 1);
        ReadyBatch? batch = null;

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges: false,
            () =>
            {
                batch = DrainReady(accumulator, metadataManager, maxRequestSize: int.MaxValue)[1].Single();
                accumulator.Purge(PurgeOptions.InFlight, new ProduceException(ProduceErrorKind.Purged, "purged"));
            },
            cancellationToken,
            whileHandlerRuns: () =>
            {
                accumulator.ReleaseBatchMemory(batch!);
                accumulator.OnBatchExitsPipeline(batch!);
            });

        accumulator.ReturnReadyBatch(batch!);
        await Assert.That(batch!.IsReturnedToPool).IsTrue();
    }

    /// <summary>The sender calls the handlers of a delivered batch, so an in-flight purge must not take it.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task CompleteSend_HandlerPurges_FlushWaitsForDeliveryHandler(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", partitionCount: 1);

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges: true,
            () =>
            {
                ReadyBatch batch = DrainReady(accumulator, metadataManager, maxRequestSize: int.MaxValue)[1].Single();
                batch.CompleteSend(0, DateTimeOffset.UtcNow);
                accumulator.ReleaseBatchMemory(batch);
                accumulator.OnBatchExitsPipeline(batch);
                accumulator.ReturnReadyBatch(batch);
            },
            cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task SweepExpiredInFlightBatches_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            DeliveryTimeoutMs = 0
        };
        await using var accumulator = new RecordAccumulator(options);

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () =>
            {
                accumulator.TryDrainBatch(out _);
                accumulator.SweepExpiredInFlightBatches();
            },
            cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task Ready_UnknownLeaderBatchExpires_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            DeliveryTimeoutMs = 0
        };
        await using var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () => accumulator.Ready(metadataManager, new HashSet<int>()),
            cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task Drain_OversizedBatchFails_FlushWaitsForDeliveryHandler(
        bool handlerPurges,
        CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", partitionCount: 1);

        await AssertFlushWaitsForDeliveryHandlerAsync(
            accumulator,
            handlerPurges,
            () => DrainReady(accumulator, metadataManager, maxRequestSize: 1),
            cancellationToken);
    }

    [Test]
    [Timeout(60_000)]
    public async Task DisposeAsync_QueuedBatch_PurgeFromDeliveryHandlerLeavesItInPipeline(
        CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 0));
        var handlerCalls = new List<(int PurgedCount, long InFlightCount)>();
        await AppendWithHandlerAsync(
            accumulator,
            (_, _) =>
            {
                int purgedCount = accumulator.Purge(
                    PurgeOptions.InFlight, new ProduceException(ProduceErrorKind.Purged, "purged"));
                handlerCalls.Add((purgedCount, accumulator.InFlightBatchCount));
            },
            cancellationToken);
        await accumulator.ExpireLingerAsync(cancellationToken);

        // There is no sender, so the close cannot deliver the batch and disposal fails it.
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await accumulator.CloseAsync(new CancellationToken(canceled: true)));
        await accumulator.DisposeAsync();

        await Assert.That(handlerCalls).IsEquivalentTo([(0, 1L)]);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    /// <summary>The records of a split batch are not failing, so an in-flight purge must still take them.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task Drain_OversizedBatchSplits_InFlightPurgeFailsItsRecords(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateTestOptions(batchSize: 100_000, lingerMs: 10));
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", partitionCount: 1);
        var failures = new ConcurrentQueue<Exception?>();
        for (int i = 0; i < 2; i++)
        {
            await AppendWithHandlerAsync(accumulator, (_, exception) => failures.Enqueue(exception), cancellationToken);
        }

        // Nothing else seals the batch, so it holds both records.
        while (accumulator.InFlightBatchCount == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
            await accumulator.ExpireLingerAsync(cancellationToken);
        }

        await Assert.That(DrainReady(accumulator, metadataManager, maxRequestSize: 1)).IsEmpty();
        await Assert.That(failures).IsEmpty();

        Dictionary<int, List<ReadyBatch>> drained = DrainReady(accumulator, metadataManager, maxRequestSize: int.MaxValue);
        await Assert.That(drained[1].Single().RecordCount).IsEqualTo(2);

        var purged = new ProduceException(ProduceErrorKind.Purged, "purged");
        await Assert.That(accumulator.Purge(PurgeOptions.InFlight, purged)).IsEqualTo(1);
        await Assert.That(failures.ToArray()).IsEquivalentTo([(Exception?)purged, purged]);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
    }

    private static Dictionary<int, List<ReadyBatch>> DrainReady(
        RecordAccumulator accumulator,
        MetadataManager metadataManager,
        int maxRequestSize)
    {
        var readyNodes = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes);
        var drained = new Dictionary<int, List<ReadyBatch>>();
        accumulator.Drain(metadataManager, readyNodes, maxRequestSize, drained, new Stack<List<ReadyBatch>>());
        return drained;
    }

    /// <summary>
    /// Appends one record, seals its batch if linger has expired, completes the batch with
    /// <paramref name="failBatch"/> on another thread, and checks that a flush waits for the record's
    /// delivery handler. <paramref name="whileHandlerRuns"/> must not end that wait.
    /// </summary>
    private static async Task AssertFlushWaitsForDeliveryHandlerAsync(
        RecordAccumulator accumulator,
        bool handlerPurges,
        Action? failBatch,
        CancellationToken cancellationToken,
        Action? whileHandlerRuns = null)
    {
        using var releaseHandler = new ManualResetEventSlim();
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handlerCalls = 0;

        await AppendWithHandlerAsync(
            accumulator,
            (_, _) =>
            {
                Interlocked.Increment(ref handlerCalls);
                if (handlerPurges)
                {
                    // Must leave the batch in the pipeline until this handler returns.
                    accumulator.Purge(PurgeOptions.All, new ProduceException(ProduceErrorKind.Purged, "purged"));
                }

                handlerEntered.TrySetResult();
                releaseHandler.Wait(cancellationToken);
            },
            cancellationToken);
        await accumulator.ExpireLingerAsync(cancellationToken);

        Task failure = failBatch is null ? Task.CompletedTask : Task.Run(failBatch, cancellationToken);
        try
        {
            await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Task flush = accumulator.FlushAsync(cancellationToken).AsTask();
            await Assert.That(flush.IsCompleted).IsFalse();

            if (whileHandlerRuns is not null)
            {
                whileHandlerRuns();
                await Assert.That(accumulator.IsFlushCheckpointReached(accumulator.CaptureFlushCheckpointForTest())).IsFalse();
            }

            releaseHandler.Set();
            await flush.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            releaseHandler.Set();
            await failure.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        await WaitForPipelineExitAsync(accumulator, cancellationToken);
        await Assert.That(handlerCalls).IsEqualTo(1);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    [Timeout(60_000)]
    public async Task PreSerialization_CompressionFails_KeepsOtherQueuedBatchesInOrder(CancellationToken cancellationToken)
    {
        const byte FailingValue = 2;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 300,
            LingerMs = 60_000,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ThrowingCompressionCodec(CompressionType.Gzip, FailingValue));
        await using var accumulator = new RecordAccumulator(options, compressionCodecs);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // One record fits in a batch, so each append seals the batch before it.
        for (byte i = 1; i <= 5; i++)
        {
            byte[] value = ProducerDataPool.BytePool.Rent(200);
            value.AsSpan().Fill(i);
            bool appended = await accumulator.AppendAsync(
                "test-topic",
                partition: 0,
                timestamp: i,
                PooledMemory.Null,
                new PooledMemory(value, 200),
                headers: null,
                headerCount: 0,
                completionSource: null,
                i == FailingValue ? (_, _) => failed.TrySetResult() : null,
                cancellationToken);
            await Assert.That(appended).IsTrue();
        }

        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        var timestamps = new List<long>();
        while (accumulator.TryDrainBatch(out ReadyBatch? batch))
        {
            timestamps.Add(batch!.RecordBatch.BaseTimestamp);
            accumulator.ReleaseMemory(batch.DataSize);
            batch.TrySetMemoryReleased();
            batch.CompleteSend(0, DateTimeOffset.UtcNow);
            accumulator.OnBatchExitsPipeline(batch);
            accumulator.ReturnReadyBatch(batch);
        }

        await Assert.That(string.Join(",", timestamps)).IsEqualTo("1,3,4");
    }

    private static RecordAccumulator CreateAccumulatorWithFailingCompression()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100_000,
            LingerMs = 0,
            CompressionType = CompressionType.Gzip
        };
        var compressionCodecs = new CompressionCodecRegistry();
        compressionCodecs.Register(new ThrowingCompressionCodec(CompressionType.Gzip));
        return new RecordAccumulator(options, compressionCodecs);
    }

    /// <summary>
    /// Waits until no batch is counted in flight. A failed batch leaves the in-flight list, which lets
    /// a flush return, just before the count is decremented on the failing thread, so the count can
    /// still read 1 when the flush returns.
    /// </summary>
    private static Task WaitForPipelineExitAsync(RecordAccumulator accumulator, CancellationToken cancellationToken)
    {
        return accumulator.WaitForInFlightBatchesAsync(cancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    private static async Task AppendWithHandlerAsync(
        RecordAccumulator accumulator,
        Action<RecordMetadata, Exception?> handler,
        CancellationToken cancellationToken)
    {
        bool appended = await accumulator.AppendAsync(
            "test-topic",
            partition: 0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            handler,
            cancellationToken);
        await Assert.That(appended).IsTrue();
    }

    [Test]
    public async Task Drain_MultipleBatchesSamePartition_ReenqueuesRemaining()
    {
        // Regression test: when PollFirst drains one batch from a partition that has
        // multiple sealed batches, the remaining batches must get a re-notification.
        // Without this, the sender sleeps with batches stuck in the deque.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        await using var accumulator = new RecordAccumulator(options);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadataManager = CreateMetadataManager("test-topic", 1, nodeId: 1);

        var pooledKey = new PooledMemory(null, 0, isNull: true);
        var pooledValue = new PooledMemory(null, 0, isNull: true);

        // Seal multiple batches on partition 0 (each batch seals when full)
        for (int i = 0; i < 30; i++)
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            accumulator.TryAppendWithCompletion("test-topic", 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, completion);
        }

        // Ready() consumes all notifications for partition 0
        var readyNodes = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes);
        await Assert.That(readyNodes).Contains(1);

        // Drain takes ONE batch per partition
        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        var batchListPool = new Stack<List<ReadyBatch>>();
        accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);
        await Assert.That(drainResult[1]).Count().IsEqualTo(1);

        // Key assertion: remaining batches must have a notification so the next
        // Ready() call finds them. Without the PollFirst re-enqueue fix, this fails.
        var readyNodes2 = new HashSet<int>();
        accumulator.Ready(metadataManager, readyNodes2);
        await Assert.That(readyNodes2).Contains(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task Drain_LeaderMigration_ReenqueuesOnlyAffectedPartitions()
    {
        // Verifies that when GetPartitionsForNode returns empty (leader migrated between
        // Ready() and Drain()), only the specific partitions Ready() consumed for that node
        // are re-enqueued — not all partition deques (the O(n) scan from #577).
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        // Setup: 2 brokers, 4 partitions — partitions 0,1 on node 1; partitions 2,3 on node 2
        MetadataManager metadataManager = CreateMultiBrokerMetadataManager("test-topic",
            [(0, 1), (1, 1), (2, 2), (3, 2)]);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Seal batches on partition 0 (node 1) and partition 2 (node 2)
            for (int p = 0; p <= 2; p += 2) // partitions 0 and 2
            {
                for (int i = 0; i < 10; i++)
                {
                    PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                    accumulator.TryAppendWithCompletion("test-topic", p,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        pooledKey, pooledValue, null, 0, completion);
                }
            }

            // Ready() resolves partition 0 → node 1, partition 2 → node 2
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);
            await Assert.That(readyNodes).Contains(2);

            // Simulate leader migration: update metadata so node 1 owns no partitions.
            // Partition 0 moves to node 2. Node 1 now returns empty from GetPartitionsForNode.
            MetadataManager migratedManager = CreateMultiBrokerMetadataManager("test-topic",
                [(0, 2), (1, 2), (2, 2), (3, 2)]);

            // Drain with migrated metadata — node 1's partitions should be re-enqueued,
            // node 2's partitions should drain normally.
            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(migratedManager, readyNodes, int.MaxValue, drainResult, batchListPool);

            // Node 1 had leader migration — its batches should NOT be in drain result
            await Assert.That(drainResult.ContainsKey(1)).IsFalse();

            // Node 2 should have drained its partition 2 batch
            await Assert.That(drainResult).ContainsKey(2);

            // After migration, the next Ready() with updated metadata should find partition 0
            // re-enqueued and now resolving to node 2
            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(migratedManager, readyNodes2);
            await Assert.That(readyNodes2).Contains(2);

            await migratedManager.DisposeAsync();
        }
        finally
        {
            AccumulatorTestHelpers.PurgeUndelivered(accumulator);
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Drain_LeaderMigration_DoesNotReenqueueUnrelatedPartitions()
    {
        // Verifies that leader migration for node 1 does NOT cause partition 2 (on node 2)
        // to be re-enqueued — only partition 0 (which Ready() consumed for node 1) is affected.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        // Partition 0 on node 1, partition 1 on node 2
        MetadataManager metadataManager = CreateMultiBrokerMetadataManager("test-topic",
            [(0, 1), (1, 2)]);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Seal batch only on partition 0 (node 1)
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Also put an unsealed record on partition 1 (node 2)
            PooledValueTaskSource<RecordMetadata> comp2 = pool.Rent();
            accumulator.TryAppendWithCompletion("test-topic", 1,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                pooledKey, pooledValue, null, 0, comp2);

            // Ready() only sees partition 0 as ready (sealed)
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes.Count).IsEqualTo(1);
            await Assert.That(readyNodes).Contains(1);

            // Migrate node 1 away — all partitions now on node 2
            MetadataManager migratedManager = CreateMultiBrokerMetadataManager("test-topic",
                [(0, 2), (1, 2)]);

            // Drain — node 1 migration causes re-enqueue of partition 0 only
            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(migratedManager, readyNodes, int.MaxValue, drainResult, batchListPool);

            // Nothing should be drained for node 1 (migration)
            await Assert.That(drainResult.ContainsKey(1)).IsFalse();

            // Next Ready() should find partition 0 re-enqueued and resolving to node 2
            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(migratedManager, readyNodes2);
            await Assert.That(readyNodes2).Contains(2);

            // Drain node 2 — should get partition 0's batch
            var drainResult2 = new Dictionary<int, List<ReadyBatch>>();
            accumulator.Drain(migratedManager, readyNodes2, int.MaxValue, drainResult2, batchListPool);
            await Assert.That(drainResult2).ContainsKey(2);
            await Assert.That(drainResult2[2].Count).IsGreaterThanOrEqualTo(1);

            await migratedManager.DisposeAsync();
        }
        finally
        {
            AccumulatorTestHelpers.PurgeUndelivered(accumulator);
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Drain_PartialLeaderMigration_ReenqueuesTrackedPartition()
    {
        // Node 1 still owns another partition after migration, so the old full-node scan
        // would not take the empty-node re-enqueue path and would orphan partition 0.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        MetadataManager metadataManager = CreateMultiBrokerMetadataManager("test-topic",
            [(0, 1), (1, 1), (2, 2)]);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);

            MetadataManager migratedManager = CreateMultiBrokerMetadataManager("test-topic",
                [(0, 2), (1, 1), (2, 2)]);

            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(migratedManager, readyNodes, int.MaxValue, drainResult, batchListPool);

            await Assert.That(drainResult.ContainsKey(1)).IsFalse();

            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(migratedManager, readyNodes2);
            await Assert.That(readyNodes2).Contains(2);

            var drainResult2 = new Dictionary<int, List<ReadyBatch>>();
            accumulator.Drain(migratedManager, readyNodes2, int.MaxValue, drainResult2, batchListPool);
            await Assert.That(drainResult2).ContainsKey(2);
            await Assert.That(drainResult2[2].Count).IsEqualTo(1);

            await migratedManager.DisposeAsync();
        }
        finally
        {
            AccumulatorTestHelpers.PurgeUndelivered(accumulator);
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    [Test]
    public async Task Drain_LeaderMigration_MultipleCycles_NoPartitionLoss()
    {
        // Verifies that repeated leader migration cycles don't lose partition notifications.
        ProducerOptions options = CreateTestOptions(batchSize: 50);
        var accumulator = new RecordAccumulator(options);
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        MetadataManager metadataManager = CreateMultiBrokerMetadataManager("test-topic",
            [(0, 1)]);

        try
        {
            var pooledKey = new PooledMemory(null, 0, isNull: true);
            var pooledValue = new PooledMemory(null, 0, isNull: true);

            // Seal a batch on partition 0
            for (int i = 0; i < 10; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                accumulator.TryAppendWithCompletion("test-topic", 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    pooledKey, pooledValue, null, 0, completion);
            }

            // Ready() sees partition 0 on node 1
            var readyNodes = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes);
            await Assert.That(readyNodes).Contains(1);

            // First migration: node 1 → empty
            var emptyManager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);
            var drainResult = new Dictionary<int, List<ReadyBatch>>();
            var batchListPool = new Stack<List<ReadyBatch>>();
            accumulator.Drain(emptyManager, readyNodes, int.MaxValue, drainResult, batchListPool);
            await Assert.That(drainResult.ContainsKey(1)).IsFalse();

            // Partition 0 should be re-enqueued. Ready() with correct metadata should find it.
            var readyNodes2 = new HashSet<int>();
            accumulator.Ready(metadataManager, readyNodes2);
            await Assert.That(readyNodes2).Contains(1);

            // Drain successfully this time
            drainResult.Clear();
            accumulator.Drain(metadataManager, readyNodes2, int.MaxValue, drainResult, batchListPool);
            await Assert.That(drainResult).ContainsKey(1);
            await Assert.That(drainResult[1].Count).IsGreaterThanOrEqualTo(1);

            await emptyManager.DisposeAsync();
        }
        finally
        {
            AccumulatorTestHelpers.PurgeUndelivered(accumulator);
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    private static async Task<ReadyBatch> DrainSingleReadyBatchAsync(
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

        var drainResult = new Dictionary<int, List<ReadyBatch>>();
        var batchListPool = new Stack<List<ReadyBatch>>();
        accumulator.Drain(metadataManager, readyNodes, int.MaxValue, drainResult, batchListPool);

        return drainResult[1][0];
    }

    private static void CompleteAndReturnIfDrained(RecordAccumulator accumulator, ReadyBatch? batch)
    {
        if (batch is null)
        {
            return;
        }

        batch.CompleteSend(0, DateTimeOffset.UtcNow);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);
    }

    private sealed class CountingCompressionCodec(CompressionType type) : ICompressionCodec
    {
        private int _compressCount;

        public CompressionType Type
        {
            get;
        } = type;

        public int CompressCount => Volatile.Read(ref _compressCount);

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            Interlocked.Increment(ref _compressCount);
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    private sealed class ContextRecordingCompressionCodec(CompressionType type) : ICompressionCodec
    {
        private int _compressCount;
        private int _observedCallerContext;

        public CompressionType Type
        {
            get;
        } = type;

        public int CompressCount => Volatile.Read(ref _compressCount);

        public bool ObservedCallerContext => Volatile.Read(ref _observedCallerContext) != 0;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            if (s_callerContext.Value is not null)
            {
                Volatile.Write(ref _observedCallerContext, 1);
            }

            Interlocked.Increment(ref _compressCount);
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    private sealed class ThrowingCompressionCodec(CompressionType type, byte? failingValue = null) : ICompressionCodec
    {
        public CompressionType Type
        {
            get;
        } = type;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            if (failingValue is null || source.ToArray().Count(value => value == failingValue) >= 100)
            {
                throw new InvalidOperationException("Injected compression failure.");
            }

            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class ExpandingCompressionCodec(CompressionType type, int compressedSize)
        : ICompressionCodec
    {
        public CompressionType Type
        {
            get;
        } = type;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            Span<byte> output = destination.GetSpan(compressedSize)[..compressedSize];
            output.Clear();
            destination.Advance(compressedSize);
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    private sealed class BlockingCompressionCodec(CompressionType type) : ICompressionCodec
    {
        public CompressionType Type
        {
            get;
        } = type;

        public TaskCompletionSource CompressStarted
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowCompression
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            CompressStarted.TrySetResult();
            AllowCompression.Task.GetAwaiter().GetResult();
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    /// <summary>
    /// Creates a MetadataManager with multiple brokers and per-partition leader assignments.
    /// </summary>
    private static MetadataManager CreateMultiBrokerMetadataManager(
        string topic, (int PartitionIndex, int LeaderId)[] assignments)
    {
        var manager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);

        var brokerIds = new HashSet<int>();
        var partitions = new List<PartitionMetadata>();

        foreach ((int partitionIndex, int leaderId) in assignments)
        {
            brokerIds.Add(leaderId);
            partitions.Add(new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = partitionIndex,
                LeaderId = leaderId,
                ReplicaNodes = [leaderId],
                IsrNodes = [leaderId]
            });
        }

        var brokers = new List<BrokerMetadata>();
        foreach (int nodeId in brokerIds)
        {
            brokers.Add(new BrokerMetadata { NodeId = nodeId, Host = "localhost", Port = 9090 + nodeId });
        }

        var response = new MetadataResponse
        {
            Brokers = brokers,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic,
                    Partitions = partitions
                }
            ]
        };

        manager.Metadata.Update(response);
        return manager;
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        FieldInfo? field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        return (T)field!.GetValue(instance)!;
    }

    private static void SetPrivateField<T>(object instance, string fieldName, T value)
    {
        FieldInfo? field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        field!.SetValue(instance, value);
    }

    private static object GetPartitionDeque(RecordAccumulator accumulator, string topic, int partition)
    {
        MethodInfo? method = typeof(RecordAccumulator).GetMethod(
            "GetOrCreateDeque",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(string), typeof(int)]);
        return method!.Invoke(accumulator, [topic, partition])!;
    }

    private static ReadyBatch PeekFirstReadyBatch(
        RecordAccumulator accumulator,
        string topic,
        int partition)
    {
        object partitionDeque = GetPartitionDeque(accumulator, topic, partition);
        MethodInfo? method = partitionDeque.GetType().GetMethod(
            "PeekFirst",
            BindingFlags.Public | BindingFlags.Instance);
        return (ReadyBatch)method!.Invoke(partitionDeque, null)!;
    }

    private static void SetInstanceField<T>(object instance, string fieldName, T value)
    {
        FieldInfo? field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        field!.SetValue(instance, value);
    }
}
