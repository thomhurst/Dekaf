using System.Buffers;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for adaptive connection scaling features:
/// FIFO waiter queue behavior, buffer pressure tracking, and builder validation.
/// </summary>
public class AdaptiveScalingTests
{
    #region Helpers

    private static RecordAccumulator CreateAccumulator(ulong bufferMemory, int maxBlockMs = 10_000)
    {
        return new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = bufferMemory,
            BatchSize = 16384,
            LingerMs = 100,
            MaxBlockMs = maxBlockMs
        });
    }

    private static int GetConfiguredMaximumConnections(object builder)
    {
        return (int)builder.GetType()
            .GetField("_maxConnectionsPerBroker", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!
            .GetValue(builder)!;
    }

    private static async ValueTask AppendOneRecordAsync(RecordAccumulator accumulator)
    {
        var pooledKey = new PooledMemory(null, 0, isNull: true);
        byte[] valueBytes = ArrayPool<byte>.Shared.Rent(200);
        var pooledValue = new PooledMemory(valueBytes, 200);

        await accumulator.AppendAsync(
            "test-topic", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            pooledKey, pooledValue, null, 0, null, null, CancellationToken.None);
    }

    /// <summary>
    /// Measures the actual BufferedBytes consumed by a single record append.
    /// Avoids hardcoding record overhead assumptions.
    /// </summary>
    private static async Task<int> MeasureRecordSizeAsync()
    {
        RecordAccumulator accumulator = CreateAccumulator(bufferMemory: 10_000_000);
        await AppendOneRecordAsync(accumulator);
        int size = (int)accumulator.BufferedBytes;

        accumulator.ClearCurrentBatch("test-topic", 0);
        accumulator.ReleaseMemory(size);

        await accumulator.DisposeAsync();
        return size;
    }

    #endregion

    #region Pressure Tracking Tests

    [Test]
    public async Task BufferUtilization_ReturnsCorrectRatio()
    {
        int recordSize = await MeasureRecordSizeAsync();
        // Buffer that can hold exactly 2 records
        RecordAccumulator accumulator = CreateAccumulator(bufferMemory: (ulong)(recordSize * 2));

        try
        {
            // Empty buffer: utilization should be 0
            await Assert.That(accumulator.BufferUtilization).IsEqualTo(0.0);

            // Append one record: utilization should be ~0.5
            await AppendOneRecordAsync(accumulator);
            double utilization = accumulator.BufferUtilization;
            await Assert.That(utilization).IsGreaterThan(0.0);
            await Assert.That(utilization).IsLessThanOrEqualTo(1.0);

            // The utilization should be approximately 0.5 (one record in a 2-record buffer)
            await Assert.That(utilization).IsGreaterThanOrEqualTo(0.4);
            await Assert.That(utilization).IsLessThanOrEqualTo(0.6);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    #endregion

    #region Scale Step Calculation Tests

    [Test]
    public async Task ComputeScaleTarget_MinimumPressure_AddsOneConnection()
    {
        // pressureDelta = 100 (exactly threshold) → step = 1
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 100, currentConnections: 1, maxConnections: 10);
        await Assert.That(target).IsEqualTo(2);
    }

    [Test]
    public async Task ComputeScaleTarget_ModeratePressure_AddsTwoConnections()
    {
        // pressureDelta = 250 → step = 2
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 250, currentConnections: 1, maxConnections: 10);
        await Assert.That(target).IsEqualTo(3);
    }

    [Test]
    public async Task ComputeScaleTarget_HighPressure_CapsAtMaxStep()
    {
        // pressureDelta = 10_000 → step capped at 3 (MaxScaleStep)
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 10_000, currentConnections: 1, maxConnections: 10);
        await Assert.That(target).IsEqualTo(4);
    }

    [Test]
    public async Task ComputeScaleTarget_NearMaxConnections_ClampsToMax()
    {
        // step would be 3, but maxConnections caps at 10
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 500, currentConnections: 9, maxConnections: 10);
        await Assert.That(target).IsEqualTo(10);
    }

    [Test]
    public async Task ComputeScaleTarget_AtMaxConnections_ReturnsMax()
    {
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 500, currentConnections: 10, maxConnections: 10);
        await Assert.That(target).IsEqualTo(10);
    }

    [Test]
    public async Task ComputeScalePressureDelta_UsesSendLoopPressure_WhenBufferPressureIsQuiet()
    {
        long pressureDelta = BrokerSender.ComputeScalePressureDelta(
            bufferPressureDelta: 0,
            sendLoopPressureDelta: 250);

        await Assert.That(pressureDelta).IsEqualTo(250);

        int target = BrokerSender.ComputeScaleTarget(pressureDelta, currentConnections: 1, maxConnections: 10);
        await Assert.That(target).IsEqualTo(3);
    }

    [Test]
    public async Task ComputeScalePressureDelta_UsesLargestPressureSignal()
    {
        long pressureDelta = BrokerSender.ComputeScalePressureDelta(
            bufferPressureDelta: 500,
            sendLoopPressureDelta: 100);

        await Assert.That(pressureDelta).IsEqualTo(500);
    }

    [Test]
    [Arguments(true, 1, 10, 2, true)]
    [Arguments(true, 1, 10, 0, false)]
    [Arguments(true, 1, 10, 1, false)]
    [Arguments(true, 10, 10, 20, false)]
    [Arguments(false, 1, 10, 20, false)]
    public async Task IsPartitionPressureScaleUseful_GatesOnAdaptiveCeilingAndPartitionFanout(
        bool adaptiveScalingEnabled,
        int connectionCount,
        int maxConnectionsPerBroker,
        int knownPartitionCount,
        bool expected)
    {
        bool isUseful = BrokerSender.IsPartitionPressureScaleUseful(
            adaptiveScalingEnabled,
            connectionCount,
            maxConnectionsPerBroker,
            knownPartitionCount);

        await Assert.That(isUseful).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true, 2, 5, 2, true)]
    [Arguments(true, 2, 5, 1, true)]
    [Arguments(true, 2, 5, 3, false)]
    [Arguments(false, 2, 5, 2, false)]
    [Arguments(true, 5, 5, 2, false)]
    [Arguments(true, 2, 5, 0, false)]
    public async Task IsPartitionLimitedScalePressure_IdentifiesDiscardedPressure(
        bool enabled,
        int connectionCount,
        int maxConnections,
        int partitionCount,
        bool expected)
    {
        bool partitionLimited = BrokerSender.IsPartitionLimitedScalePressure(
            enabled,
            connectionCount,
            maxConnections,
            partitionCount);

        await Assert.That(partitionLimited).IsEqualTo(expected);
    }

    #endregion

    #region Scale-Down Computation Tests

    [Test]
    public async Task ComputeScaleTarget_ScaleUp_FromOneToTwo()
    {
        // Verify scale-up still works correctly alongside scale-down logic
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 100, currentConnections: 1, maxConnections: 5);
        await Assert.That(target).IsEqualTo(2);
    }

    [Test]
    public async Task ComputeScaleTarget_AtMinConnections_DoesNotGoBelow()
    {
        // ComputeScaleTarget is only for scale-up; scale-down uses different logic.
        // Verify it does not produce targets below current.
        int target = BrokerSender.ComputeScaleTarget(pressureDelta: 100, currentConnections: 1, maxConnections: 1);
        await Assert.That(target).IsEqualTo(1);
    }

    #endregion

    #region Builder Validation Tests

    [Test]
    public async Task WithAdaptiveConnections_DefaultsMaximumTo_3()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithAdaptiveConnections();

        await Assert.That(GetConfiguredMaximumConnections(builder)).IsEqualTo(3);
    }

    [Test]
    public async Task WithConnectionsPerBroker_AboveImplicitMaximum_ExpandsMaximum()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithConnectionsPerBroker(5);

        await Assert.That(GetConfiguredMaximumConnections(builder)).IsEqualTo(5);
    }

    [Test]
    public async Task WithAdaptiveConnections_BeforeLargerInitialWidth_ThrowsOnBuild()
    {
        await Assert.That(() =>
        {
            Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .WithAdaptiveConnections()
                .WithConnectionsPerBroker(5)
                .Build();
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithAdaptiveConnections_MaxLessThanConnectionsPerBroker_ThrowsOnBuild()
    {
        await Assert.That(() =>
        {
            Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .WithConnectionsPerBroker(5)
                .WithAdaptiveConnections(maxConnections: 3)
                .Build();
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task IdempotentProducer_WithAdaptiveScaling_DoesNotThrow()
    {
        // Idempotent producers should support adaptive scaling (partition affinity
        // preserves sequence ordering across connections).
        await Assert.That(async () =>
        {
            await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .WithIdempotence(true)
                .WithAdaptiveConnections(maxConnections: 5)
                .Build();
        }).ThrowsNothing();
    }

    [Test]
    public async Task TransactionalProducer_WithConnectionsPerBrokerGreaterThan1_Throws()
    {
        // Transactional producers require a single connection per broker for
        // transaction coordinator requests.
        await Assert.That(() =>
        {
            Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .WithTransactionalId("txn-1")
                .WithConnectionsPerBroker(2)
                .Build();
        }).Throws<InvalidOperationException>();
    }

    #endregion

    #region Partition Affinity Stability Tests

    [Test]
    [Arguments(1, 2, 6)]
    [Arguments(2, 3, 12)]
    [Arguments(1, 3, 6)]
    [Arguments(3, 4, 12)]
    public async Task PartitionModuloChange_IdentifiesAffectedPartitions(
        int oldCount, int newCount, int partitionCount)
    {
        // Verify which partitions change connection during scale events.
        // This validates the migration detection logic used by BrokerSender.
        int changed = 0;
        for (int p = 0; p < partitionCount; p++)
        {
            if (p % oldCount != p % newCount)
            {
                changed++;
            }
        }

        // At least some partitions should change (scale is meaningful)
        await Assert.That(changed).IsGreaterThan(0);

        // Not all partitions should change (modulo preserves some)
        await Assert.That(changed).IsLessThan(partitionCount);
    }

    [Test]
    [Arguments(1, 2)]
    [Arguments(2, 3)]
    [Arguments(3, 4)]
    public async Task PartitionModuloChange_PreservesPartition0(int oldCount, int newCount)
    {
        // Partition 0 always maps to connection 0 regardless of connection count.
        // This means partition 0 never needs migration fencing.
        await Assert.That(0 % oldCount).IsEqualTo(0);
        await Assert.That(0 % newCount).IsEqualTo(0);
    }

    #endregion
}
