using Dekaf.Internal;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Internal;

[NotInParallel]
public class PoolSizingTests
{
    // --- ForProducer tests ---

    [Test]
    public async Task ForProducer_DefaultConfig_ReturnsReasonableSizes()
    {
        // Default: 256MB buffer, 1MB batch
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 1024 * 1024);

        await Assert.That(sizes.MaxRetainedBufferSize).IsEqualTo(1024 * 1024);
        await Assert.That(sizes.InflightEntries).IsGreaterThanOrEqualTo(128);
    }

    [Test]
    public async Task ForProducer_SmallBuffer_ClampsToMinimum()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(bufferMemory: 1UL * 1024 * 1024, batchSize: 1024 * 1024);

        await Assert.That(sizes.MaxRetainedBufferSize).IsEqualTo(1024 * 1024);
        // bufferDerived = 1*32 = 32, peak (default maxConns=10, maxInFlight=5) = 1600.
        // max(32, 1600) = 1600, well above the 128 floor.
        await Assert.That(sizes.InflightEntries).IsEqualTo(1600);
    }

    [Test]
    public async Task ForProducer_SmallBufferTinyConcurrency_ClampsToMinimum()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(
            bufferMemory: 1UL * 1024 * 1024,
            batchSize: 1024 * 1024,
            maxInFlightRequestsPerConnection: 1,
            maxConnectionsPerBroker: 1);

        // peak = 1*1*32 = 32, bufferDerived = 32, max = 32, clamped up to floor 128.
        await Assert.That(sizes.InflightEntries).IsEqualTo(128);
    }

    [Test]
    public async Task ForProducer_SmallBatch_ClampsToMinRetainedBufferSize()
    {
        // batchSize (128KB) < floor (256KB), so MaxRetainedBufferSize should be clamped to 256KB
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 128 * 1024);

        await Assert.That(sizes.MaxRetainedBufferSize).IsEqualTo(256 * 1024);
    }

    [Test]
    public async Task ForProducer_LargeBatch_ScalesRetainedBufferUp()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 4 * 1024 * 1024);

        await Assert.That(sizes.MaxRetainedBufferSize).IsEqualTo(4 * 1024 * 1024);
    }

    [Test]
    public async Task ForProducer_ZeroBatchSize_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Task.FromResult(PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 0)));
    }

    [Test]
    public async Task ForProducer_ValueTaskSources_MatchesExistingCalculation()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 1024 * 1024);

        // Original: (256MB / 1MB) * 1024 = 262144, clamped to [256, 65536] = 65536
        await Assert.That(sizes.ValueTaskSources).IsEqualTo(65536);
    }

    [Test]
    public async Task ForProducer_InflightEntries_ScalesWithBatches()
    {
        // Default maxConns=10, maxInFlight=5 → peak = 10*5*32 = 1600.
        // bufferDerived (256MB / 16KB clamped at 64 batches) * 32 = 2048. max(1600,2048) = 2048.
        PoolSizing.ProducerPoolSizes smallBatch = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 16 * 1024);
        await Assert.That(smallBatch.InflightEntries).IsEqualTo(2048);

        PoolSizing.ProducerPoolSizes largeBatch = PoolSizing.ForProducer(bufferMemory: 256UL * 1024 * 1024, batchSize: 1024 * 1024);
        await Assert.That(largeBatch.InflightEntries).IsGreaterThanOrEqualTo(128);
    }

    [Test]
    public async Task ForProducer_InflightEntries_ScalesWithMaxConnections()
    {
        // High maxConnectionsPerBroker → larger peak working set must be reflected in pool size.
        // Single-broker idempotent stress concentrates all in-flight on one BrokerSender,
        // so the cap must cover maxConns * maxInFlight * partitionsPerBatch even at high values.
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(
            bufferMemory: 256UL * 1024 * 1024,
            batchSize: 1024 * 1024,
            maxInFlightRequestsPerConnection: 5,
            maxConnectionsPerBroker: 32);

        // peak = 32 * 5 * 32 = 5120, well above the legacy 2048 cap.
        await Assert.That(sizes.InflightEntries).IsGreaterThanOrEqualTo(5120);
    }

    [Test]
    public async Task ForProducer_InflightEntries_RespectsHardCeiling()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(
            bufferMemory: 256UL * 1024 * 1024,
            batchSize: 1024 * 1024,
            maxInFlightRequestsPerConnection: 1000,
            maxConnectionsPerBroker: 1000);

        // Even pathological inputs should clamp to the hard ceiling (16384).
        await Assert.That(sizes.InflightEntries).IsLessThanOrEqualTo(16384);
    }

    [Test]
    public async Task ForProducer_PathologicalMaxInFlight_ClampsPendingAppendsWithoutOverflow()
    {
        PoolSizing.ProducerPoolSizes sizes = PoolSizing.ForProducer(
            bufferMemory: 256UL * 1024 * 1024,
            batchSize: 1024 * 1024,
            maxInFlightRequestsPerConnection: int.MaxValue);

        await Assert.That(sizes.PendingAppends).IsEqualTo(1024);
    }

    // --- ForConnection tests ---

    [Test]
    public async Task ForConnection_DefaultMaxInFlight_ReturnsReasonableSize()
    {
        PoolSizing.ConnectionPoolSizes sizes = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 5);

        await Assert.That(sizes.PendingRequests).IsGreaterThanOrEqualTo(64);
    }

    [Test]
    public async Task ForConnection_HighMaxInFlight_ScalesUp()
    {
        PoolSizing.ConnectionPoolSizes sizes = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 100);

        await Assert.That(sizes.PendingRequests).IsEqualTo(400);
    }

    [Test]
    public async Task ForConnection_VeryHighMaxInFlight_ClampsToMax()
    {
        PoolSizing.ConnectionPoolSizes sizes = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 500);

        await Assert.That(sizes.PendingRequests).IsLessThanOrEqualTo(1024);
    }

    [Test]
    public async Task ForConnection_PathologicalMaxInFlight_ClampsWithoutOverflow()
    {
        PoolSizing.ConnectionPoolSizes sizes = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: int.MaxValue);

        await Assert.That(sizes.PendingRequests).IsEqualTo(1024);
        await Assert.That(sizes.CancellationTokenSources).IsEqualTo(2048);
    }

    [Test]
    public async Task ForConnection_CtsPool_ScalesWithInFlight()
    {
        PoolSizing.ConnectionPoolSizes small = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 5);
        PoolSizing.ConnectionPoolSizes large = PoolSizing.ForConnection(maxInFlightRequestsPerConnection: 100);

        await Assert.That(large.CancellationTokenSources)
            .IsGreaterThanOrEqualTo(small.CancellationTokenSources);
    }

    // --- ForConsumer tests ---

    [Test]
    public async Task ForConsumer_SmallPartitionCount_ClampsToMinimum()
    {
        PoolSizing.ConsumerPoolSizes sizes = PoolSizing.ForConsumer(maxPartitionCount: 4);

        await Assert.That(sizes.FetchDataPool).IsGreaterThanOrEqualTo(32);
    }

    [Test]
    public async Task ForConsumer_LargePartitionCount_ScalesUp()
    {
        PoolSizing.ConsumerPoolSizes sizes = PoolSizing.ForConsumer(maxPartitionCount: 200);

        await Assert.That(sizes.FetchDataPool).IsGreaterThan(128);
    }

    [Test]
    public async Task ForConsumer_VeryLargePartitionCount_ClampsToMax()
    {
        PoolSizing.ConsumerPoolSizes sizes = PoolSizing.ForConsumer(maxPartitionCount: 10000);

        await Assert.That(sizes.FetchDataPool).IsEqualTo(512);
        await Assert.That(sizes.ParsedRecordSlabsPerBucket).IsEqualTo(64);
        await Assert.That(sizes.CancellationTokenSources).IsEqualTo(2048);
    }

    [Test]
    public async Task ForConsumer_PathologicalPartitionCount_ClampsWithoutOverflow()
    {
        PoolSizing.ConsumerPoolSizes sizes = PoolSizing.ForConsumer(maxPartitionCount: int.MaxValue);

        await Assert.That(sizes.FetchDataPool).IsEqualTo(512);
        await Assert.That(sizes.ParsedRecordSlabsPerBucket).IsEqualTo(64);
        await Assert.That(sizes.CancellationTokenSources).IsEqualTo(2048);
    }

    [Test]
    [Arguments(32, 16)]
    [Arguments(128, 16)]
    [Arguments(400, 50)]
    [Arguments(512, 64)]
    public async Task ForConsumerParsedRecordSlabs_ScalesWithinRetentionBounds(
        int fetchDataPool,
        int expected)
    {
        await Assert.That(PoolSizing.ForConsumerParsedRecordSlabs(fetchDataPool))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(16L * 1024 * 1024, 2048)]
    [Arguments(64L * 1024 * 1024, 4096)]
    [Arguments(2L * 1024 * 1024 * 1024, 65536)]
    public async Task ForConsumerRecordWrappers_ScalesWithPrefetchBytes(long bytes, int expected)
    {
        await Assert.That(PoolSizing.ForConsumerRecordWrappers(bytes)).IsEqualTo(expected);
    }

    [Test]
    public async Task ForConsumerPrefetchBuffer_PathologicalPipelineInputs_ClampsToMax()
    {
        int capacity = PoolSizing.ForConsumerPrefetchBuffer(
            queuedMaxMessagesKbytes: 1,
            maxPartitionFetchBytes: 1,
            fetchMaxBytes: int.MaxValue,
            prefetchPipelineDepth: int.MaxValue,
            connectionsPerBroker: int.MaxValue);

        await Assert.That(capacity).IsEqualTo(1024);
    }

    [Test]
    [Arguments(1, 3, 1, 16)]
    [Arguments(3, 3, 1, 16)]
    [Arguments(3, 5, 2, 42)]
    [Arguments(100, 100, 100, 256)]
    [Arguments(int.MaxValue, int.MaxValue, int.MaxValue, 256)]
    public async Task ForConsumerResponseBuffers_CoversPipelineWorkingSet(
        int brokerCount,
        int prefetchPipelineDepth,
        int connectionsPerBroker,
        int expected)
    {
        int capacity = PoolSizing.ForConsumerResponseBuffers(
            brokerCount,
            prefetchPipelineDepth,
            connectionsPerBroker);

        await Assert.That(capacity).IsEqualTo(expected);
    }

    // --- ForSharedPools tests ---

    [Test]
    public async Task ForSharedPools_SingleBroker_DefaultBatch_ReturnsDepthForAdaptiveScaling()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 1);

        // Default: 1MB batch, maxConnections=10
        // estimatedMessagesPerBatch = clamp(1048576/256, 8, 512) = 512
        // peakInFlightBatches = 1 * 10 * 5 = 50
        // producerDataArrays = clamp(512 * 50, 64, 4096) = 4096 (capped)
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsGreaterThanOrEqualTo(64);
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsLessThanOrEqualTo(4096);
        await Assert.That(sizes.HeaderArraysPerBucket).IsEqualTo(sizes.ProducerDataArraysPerBucket);
        // 1 broker * max 10 conns * 32 = 320
        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(320);
        // SerializationBuffers: 1 * 10 * 8 = 80
        await Assert.That(sizes.SerializationArraysPerBucket).IsEqualTo(80);
        // 1 * 1 * 5 * 2 = 10, clamped to min 64
        await Assert.That(sizes.ProduceResponsePoolSize).IsEqualTo(64);
    }

    [Test]
    public async Task ForSharedPools_SingleBroker_SmallBatch_ScalesForHighBatchChurn()
    {
        // 16KB batch with adaptive scaling to 10 connections
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 1, batchSize: 16384, maxConnectionsPerBroker: 10);

        // estimatedMessagesPerBatch = clamp(16384/256, 8, 512) = 64
        // peakInFlightBatches = 1 * 10 * 5 = 50
        // producerDataArrays = clamp(64 * 50, 64, 4096) = 3200
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsGreaterThanOrEqualTo(64);
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsLessThanOrEqualTo(4096);
    }

    [Test]
    public async Task ForSharedPools_SingleBroker_NoAdaptiveScaling_SmallerPool()
    {
        // Single connection, no adaptive scaling
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 1, batchSize: 16384, maxConnectionsPerBroker: 1);

        // estimatedMessagesPerBatch = 64, peakInFlightBatches = 1 * 1 * 5 = 5
        // producerDataArrays = clamp(64 * 5, 64, 4096) = 320
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsGreaterThanOrEqualTo(64);
        await Assert.That(sizes.ProducerDataArraysPerBucket).IsLessThanOrEqualTo(512);
        await Assert.That(sizes.HeaderArraysPerBucket).IsLessThanOrEqualTo(512);
    }

    [Test]
    public async Task ForSharedPools_ThreeBrokers_ScalesUp()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 3);

        // More brokers = deeper pool
        PoolSizing.SharedPoolSizes singleBroker = PoolSizing.ForSharedPools(brokerCount: 1);
        await Assert.That(sizes.ProducerDataArraysPerBucket)
            .IsGreaterThanOrEqualTo(singleBroker.ProducerDataArraysPerBucket);
        // 3 brokers * max 10 conns * 32 = 960
        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(960);
        // 3 * 1 * 5 * 2 = 30, clamped to min 64
        await Assert.That(sizes.ProduceResponsePoolSize).IsEqualTo(64);
    }

    [Test]
    public async Task ForSharedPools_ThreeBrokers_MultipleConnections_ScalesFurther()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 3, connectionsPerBroker: 3);

        // 3 brokers * max 10 conns * 32 = 960
        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(960);
        // 3 * 3 * 5 * 2 = 90
        await Assert.That(sizes.ProduceResponsePoolSize).IsEqualTo(90);
    }

    [Test]
    public async Task ForSharedPools_ManyBrokers_ScalesSharedDepthsAndClampsBoundedPools()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 20, connectionsPerBroker: 10);

        await Assert.That(sizes.ProducerDataArraysPerBucket).IsEqualTo(4096);
        await Assert.That(sizes.HeaderArraysPerBucket).IsEqualTo(4096);
        // 16 brokers * max 10 conns * 32 = 5120, capped at 4096
        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(4096);
        // 16 brokers * max 10 conns * 8 = 1280
        await Assert.That(sizes.SerializationArraysPerBucket).IsEqualTo(1280);
        // 16 * 10 * 5 * 2 = 1600, capped at 512
        await Assert.That(sizes.ProduceResponsePoolSize).IsEqualTo(512);
    }

    [Test]
    public async Task ForSharedPools_ZeroBrokerCount_ClampsToOne()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(brokerCount: 0);

        await Assert.That(sizes.ProducerDataArraysPerBucket).IsGreaterThanOrEqualTo(64);
        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(320);
    }

    [Test]
    public async Task ForSharedPools_SerializationBuffers_ScalesWithMaxConnections()
    {
        PoolSizing.SharedPoolSizes smallConns = PoolSizing.ForSharedPools(brokerCount: 1, maxConnectionsPerBroker: 1);
        PoolSizing.SharedPoolSizes largeConns = PoolSizing.ForSharedPools(brokerCount: 1, maxConnectionsPerBroker: 10);

        await Assert.That(largeConns.SerializationArraysPerBucket)
            .IsGreaterThan(smallConns.SerializationArraysPerBucket);
    }

    [Test]
    public async Task ForSharedPools_SingleBrokerHighMaxConnections_ExceedsLegacySharedPoolCap()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(
            brokerCount: 1,
            connectionsPerBroker: 1,
            maxConnectionsPerBroker: 40);

        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(1280);
        await Assert.That(sizes.SerializationArraysPerBucket).IsEqualTo(320);
    }

    [Test]
    public async Task ForSharedPools_PathologicalMaxConnections_ClampsSharedArrayPools()
    {
        PoolSizing.SharedPoolSizes sizes = PoolSizing.ForSharedPools(
            brokerCount: 16,
            connectionsPerBroker: 1,
            maxConnectionsPerBroker: 100_000);

        await Assert.That(sizes.PipeMemoryArraysPerBucket).IsEqualTo(4096);
        await Assert.That(sizes.SerializationArraysPerBucket).IsEqualTo(4096);
    }

    [Test]
    public async Task ForSharedPools_HeaderArrays_ScalesWithInFlightMessages()
    {
        PoolSizing.SharedPoolSizes smallConns = PoolSizing.ForSharedPools(
            brokerCount: 1,
            batchSize: 16 * 1024,
            maxConnectionsPerBroker: 1);
        PoolSizing.SharedPoolSizes largeConns = PoolSizing.ForSharedPools(
            brokerCount: 1,
            batchSize: 16 * 1024,
            maxConnectionsPerBroker: 10);

        await Assert.That(largeConns.HeaderArraysPerBucket)
            .IsGreaterThan(smallConns.HeaderArraysPerBucket);
    }

    [Test]
    [NotInParallel("ProducerContainerPools")]
    public async Task HeaderPool_RatchetBucketCapacity_GrowsMonotonically()
    {
        int target = ProducerContainerPools.CurrentHeaderArraysPerBucket + 16;

        ProducerContainerPools.RatchetHeaderBucketCapacity(target);

        await Assert.That(ProducerContainerPools.CurrentHeaderArraysPerBucket)
            .IsGreaterThanOrEqualTo(target);

        ProducerContainerPools.RatchetHeaderBucketCapacity(target - 1);

        await Assert.That(ProducerContainerPools.CurrentHeaderArraysPerBucket)
            .IsGreaterThanOrEqualTo(target);
    }

    [Test]
    [NotInParallel("ProducerDataPool")]
    public async Task RatchetBucketCapacity_SameOrSmallerSize_DoesNotReplacePool()
    {
        // Ratchet up to 48 (3 brokers)
        ProducerDataPool.RatchetBucketCapacity(48);
        System.Buffers.ArrayPool<byte> poolAfterFirst = ProducerDataPool.BytePool;

        // Same size — should be a no-op
        ProducerDataPool.RatchetBucketCapacity(48);
        System.Buffers.ArrayPool<byte> poolAfterSame = ProducerDataPool.BytePool;

        await Assert.That(poolAfterSame).IsSameReferenceAs(poolAfterFirst);

        // Smaller size — should also be a no-op (ratchet only goes up)
        ProducerDataPool.RatchetBucketCapacity(16);
        System.Buffers.ArrayPool<byte> poolAfterSmaller = ProducerDataPool.BytePool;

        await Assert.That(poolAfterSmaller).IsSameReferenceAs(poolAfterFirst);
    }

    [Test]
    [NotInParallel("DekafPools")]
    public async Task SerializationBuffers_AboveLegacyFourMbCap_ReusesReturnedArray()
    {
        const int SizeAboveLegacyCap = 5 * 1024 * 1024;

        byte[] first = DekafPools.SerializationBuffers.Rent(SizeAboveLegacyCap);
        DekafPools.SerializationBuffers.Return(first, clearArray: false);

        byte[] second = DekafPools.SerializationBuffers.Rent(SizeAboveLegacyCap);
        try
        {
            await Assert.That(second).IsSameReferenceAs(first);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(second, clearArray: false);
        }
    }

    [Test]
    [NotInParallel("DekafPools")]
    public async Task SerializationBuffers_RatchetUp_ReplacesPool()
    {
        // This test must use the HIGHEST values across all DekafPools tests
        // to guarantee replacement regardless of execution order (ratchet is monotonic).
        DekafPools.RatchetSerializationBucketCapacity(8192);
        System.Buffers.ArrayPool<byte> poolBefore = DekafPools.SerializationBuffers;

        DekafPools.RatchetSerializationBucketCapacity(16384);
        System.Buffers.ArrayPool<byte> poolAfter = DekafPools.SerializationBuffers;
        await Assert.That(poolAfter).IsNotSameReferenceAs(poolBefore);

        // Same value — should be a no-op (pool reference unchanged)
        DekafPools.RatchetSerializationBucketCapacity(16384);
        System.Buffers.ArrayPool<byte> afterSame = DekafPools.SerializationBuffers;
        await Assert.That(afterSame).IsSameReferenceAs(poolAfter);
    }

    [Test]
    [NotInParallel("DekafPools")]
    public async Task SerializationBuffers_RatchetDown_DoesNotShrink()
    {
        // Uses values BELOW RatchetUp's range so this test works in any order.
        // If RatchetUp already ran (pool at 16384), ratchet(4096) is a no-op — fine,
        // we capture the current pool and verify ratchet(16) doesn't change it.
        DekafPools.RatchetSerializationBucketCapacity(4096);
        System.Buffers.ArrayPool<byte> afterHigh = DekafPools.SerializationBuffers;

        DekafPools.RatchetSerializationBucketCapacity(16);
        System.Buffers.ArrayPool<byte> afterSmaller = DekafPools.SerializationBuffers;

        await Assert.That(afterSmaller).IsSameReferenceAs(afterHigh);
    }
}
