using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.Producer;

namespace Dekaf.Tests.Unit.Performance;

/// <summary>
/// Broker-free allocation regression gate for the transactional produce caller path (issue #2471).
/// </summary>
/// <remarks>
/// <para>The transactional EOS stress lane runs serial-awaited produces at ~1 message per batch,
/// so every per-batch cost lands per message. This gate drives the full caller-side cycle at that
/// exact shape — componentwise <c>ITransaction.ProduceAsync(topic, key, value)</c> → serialize →
/// arena append → linger seal → drain → sender-style retirement → pooled completion await — on a
/// single thread, and asserts the steady state allocates zero bytes per cycle after warmup.</para>
/// <para>Out of scope (needs a socket): BrokerSender's send loop, KafkaConnection write/receive,
/// and the EndTxn commit path. Those are pooled per-request paths measured by the stress lane's
/// Memory &amp; GC table and by <c>TransactionalProduceAllocationBenchmarks</c>.</para>
/// </remarks>
// Every cycle rents a batch arena from BatchArena's process-wide pool. A producer test running
// alongside can rent the warmed arena, return a smaller one, or release the pool when its producer
// is disposed. The next cycle then allocates a 1,179,672-byte arena (BatchSize + 12.5% + header).
// Every producer test uses the pool, so a NotInParallel key would not be enough.
[NotInParallel]
public class TransactionalProduceAllocationTests
{
    private const string Topic = "txn-allocation-gate";
    private const int WarmupIterations = 4_096;
    private const int MeasuredIterations = 1_024;

    /// <summary>
    /// The class runs alone, but background work that an earlier test left behind can still touch
    /// the process-wide pools and make one window refill them. Gating on the cleanest of several
    /// windows ignores such a one-off refill without weakening the gate: a real per-cycle
    /// allocation appears in every window, so the cleanest window still fails.
    /// </summary>
    private const int MeasurementWindows = 3;
    private const int PoolRefillIterations = 256;

    /// <summary>
    /// A produce cycle's steady state must allocate exactly zero bytes. The only tolerated
    /// nonzero cycles are the rare, bursty <see cref="System.Collections.Concurrent.ConcurrentQueue{T}"/>
    /// segment allocations from the accumulator's linger/ready partition queues — production
    /// enqueues those per sealed batch too, so the growth is a real amortized per-batch cost.
    /// Segment sizes double per allocation, so after the long warmup the measured window can
    /// see at most a segment boundary or two (one per queue), never a recurring cadence: a
    /// deterministic every-N-cycles allocation exceeds the burst cap, and any small per-cycle
    /// allocation (closures, boxing, message objects) fails both the burst cap and the
    /// per-burst minimum below — a real queue segment at post-warmup sizes is tens of KiB,
    /// so bursts smaller than <see cref="MinQueueSegmentAllocationBytes"/> cannot be segment
    /// growth and fail the gate outright.
    /// </summary>
    private const int MaxQueueSegmentGrowthBursts = 3;
    private const long MinQueueSegmentAllocationBytes = 1_024;
    private const long MaxTotalAllocatedBytes = 256 * 1024;

    [Test]
    public async Task TransactionalProduceAsync_ComponentwiseAwaitedCycle_AllocatesZeroBytes()
    {
        await using var producer = new KafkaProducer<string, string>(
            CreateTransactionalProducerOptions(),
            Serializers.String,
            Serializers.String);
        await producer.StopSenderLoopsForTestingAsync();
        SeedProducerMetadata(producer);
        InitializeTransactionalState(producer);

        ITransaction<string, string> transaction = producer.BeginTransaction();
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var topicPartition = new TopicPartition(Topic, 0);
        using var cts = new CancellationTokenSource();
        CancellationToken cancellationToken = cts.Token;
        long offset = 0L;

        // The closure display class is allocated once here, before the measured window.
        GateResult result = WarmAndMeasure(
            () => ProduceDrainAwaitOne(transaction, accumulator, topicPartition, offset++, cancellationToken),
            WarmupIterations,
            MeasuredIterations);

        // The transaction is never committed (there is no broker); return the producer to
        // Ready so DisposeAsync does not attempt a coordinator abort.
        producer._transactionState = TransactionState.Ready;

        // Every cycle must have produced, drained, retired and completed one message.
        await Assert.That(result.Checksum).IsEqualTo(result.Cycles);

        AllocationMeasurement measurement = result.Best;
        await Assert.That(measurement.NonZeroCycles).IsLessThanOrEqualTo(MaxQueueSegmentGrowthBursts);
        await Assert.That(measurement.AllocatedBytes).IsLessThanOrEqualTo(MaxTotalAllocatedBytes);
        if (measurement.NonZeroCycles > 0)
        {
            // Every tolerated burst must look like queue-segment growth, not a small
            // recurring hot-path allocation slipping under the burst cap.
            await Assert.That(measurement.MinNonZeroCycleBytes)
                .IsGreaterThanOrEqualTo(MinQueueSegmentAllocationBytes);
        }
    }

    /// <summary>
    /// One serial-awaited transactional produce cycle at the EOS stress shape (1 message per
    /// batch): produce, seal via the linger sweep, drain, retire the batch the way BrokerSender
    /// does, then await the caller's completion. Everything runs on the measuring thread so the
    /// awaited ValueTask is already completed when observed (no thread-pool dispatch).
    /// </summary>
    private static int ProduceDrainAwaitOne(
        ITransaction<string, string> transaction,
        RecordAccumulator accumulator,
        TopicPartition topicPartition,
        long offset,
        CancellationToken cancellationToken)
    {
        ValueTask<RecordMetadata> produce = transaction.ProduceAsync(Topic, "allocation-key", "allocation-value", cancellationToken);

        // LingerMs = 0: the sweep seals the just-appended batch immediately.
        ValueTask seal = accumulator.ExpireLingerAsync(CancellationToken.None);
        if (!seal.IsCompletedSuccessfully)
        {
            return 0;
        }

        seal.GetAwaiter().GetResult();

        if (!accumulator.TryDrainBatch(topicPartition, out ReadyBatch? batch))
        {
            return 0;
        }

        LeakGateHarness.RetireBatch(accumulator, batch, offset);

        RecordMetadata metadata = produce.GetAwaiter().GetResult();
        return metadata.Partition == topicPartition.Partition ? 1 : 0;
    }

    private static ProducerOptions CreateTransactionalProducerOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "txn-allocation-gate",
            TransactionalId = "txn-allocation-gate",
            EnableIdempotence = true,
            Acks = Acks.All,
            BufferMemory = 32UL * 1024 * 1024,
            BatchSize = 1_048_576,
            LingerMs = 0,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1_000,
            CloseTimeoutMs = 1_000,
            // The test host (TUnit) installs a process-wide sample-everything ActivityListener for
            // its OTel report, which would divert every produce onto the tracing path. The stress
            // lane this gate mirrors runs without listeners; pin that branch.
            SkipProduceActivityListenerCheckForTesting = true,
        };
    }

    /// <summary>
    /// Puts the producer in the state InitTransactionsAsync would leave it in against a
    /// TV2 (KIP-890) broker, without a coordinator round trip. BeginTransaction derives
    /// <c>_currentTransactionUsesTV2</c> from the published finalized feature.
    /// </summary>
    private static void InitializeTransactionalState(KafkaProducer<string, string> producer)
    {
        AccumulatorTestHelpers.SetPrivateField(producer, "_initialized", true);
        MetadataManager metadataManager = AccumulatorTestHelpers.GetPrivateField<MetadataManager>(producer, "_metadataManager");
        metadataManager.ObserveClusterCapabilities(
            "txn-allocation-gate-cluster",
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [],
                FinalizedFeaturesEpoch = 1,
                FinalizedFeatures =
                [
                    new FinalizedFeature("transaction.version", 2, 2)
                ]
            }));
        producer._transactionState = TransactionState.Ready;
    }

    private static void SeedProducerMetadata(KafkaProducer<string, string> producer)
    {
        MetadataManager metadataManager = AccumulatorTestHelpers.GetPrivateField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata
                {
                    NodeId = 0,
                    Host = "localhost",
                    Port = 9092,
                },
            ],
            ClusterId = "txn-allocation-gate-cluster",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 0,
                            ReplicaNodes = [0],
                            IsrNodes = [0],
                        },
                    ],
                },
            ],
        });
    }

    /// <summary>
    /// Warms the cycle, then measures <see cref="MeasurementWindows"/> independent windows and
    /// returns the cleanest one. See <see cref="MeasurementWindows"/> for why the best window,
    /// not the first, is the gate's subject.
    /// </summary>
    private static GateResult WarmAndMeasure(
        Func<int> operation,
        int warmupIterations,
        int measuredIterations)
    {
        int checksum = 0;
        int cycles = 0;
        for (int i = 0; i < warmupIterations; i++, cycles++)
        {
            checksum += operation();
        }

        var best = default(AllocationMeasurement);
        for (int window = 0; window < MeasurementWindows; window++)
        {
            // Collect garbage left by earlier tests before the window, then run unmeasured
            // cycles so the window starts with warm pools.
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            for (int i = 0; i < PoolRefillIterations; i++, cycles++)
            {
                checksum += operation();
            }

            long allocatedBytes = 0;
            int nonZeroCycles = 0;
            long minNonZeroCycleBytes = long.MaxValue;
            for (int i = 0; i < measuredIterations; i++, cycles++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                checksum += operation();
                long cycleBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                allocatedBytes += cycleBytes;
                if (cycleBytes != 0)
                {
                    nonZeroCycles++;
                    minNonZeroCycleBytes = Math.Min(minNonZeroCycleBytes, cycleBytes);
                }
            }

            var measurement = new AllocationMeasurement(
                allocatedBytes, nonZeroCycles, minNonZeroCycleBytes);
            if (window == 0 || measurement.AllocatedBytes < best.AllocatedBytes)
            {
                best = measurement;
            }
        }

        return new GateResult(best, checksum, cycles);
    }

    private readonly record struct AllocationMeasurement(
        long AllocatedBytes, int NonZeroCycles, long MinNonZeroCycleBytes);

    private readonly record struct GateResult(
        AllocationMeasurement Best, int Checksum, int Cycles);
}
