using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for the app-limited linger bypass (#2510): a serially-awaited produce that is
/// provably the only demand in the producer seals and dispatches immediately instead of
/// waiting the awaited linger window (min(2ms, LingerMs/2)). Every guard condition gets a
/// negative test proving batching is untouched the moment any concurrent demand exists.
/// </summary>
public class AppLimitedLingerBypassTests
{
    private const string Topic = "bypass-topic";

    private static ProducerOptions CreateOptions(int lingerMs = 5_000)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_000_000,
            LingerMs = lingerMs,
            EnableIdempotence = false
        };
    }

    private static bool AppendAwaited(
        RecordAccumulator accumulator,
        ValueTaskSourcePool<RecordMetadata> pool,
        int partition = 0)
    {
        return AccumulatorTestHelpers.AppendAwaitedNullRecord(accumulator, pool, Topic, partition);
    }

    [Test]
    public async Task SoleAwaitedProduce_SealsImmediately_WithoutWaitingLinger()
    {
        // A huge linger makes the outcome unambiguous: only the bypass can seal this batch
        // within the lifetime of the test.
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 5_000));
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            bool appended = AppendAwaited(accumulator, pool);

            await Assert.That(appended).IsTrue();
            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FireAndForgetAppend_DoesNotSealImmediately()
    {
        var accumulator = new RecordAccumulator(CreateOptions());

        try
        {
            bool appended = await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic);

            await Assert.That(appended).IsTrue();
            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task BulkProduceScope_SuppressesImmediateSeal()
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            using (accumulator.EnterBulkProduceScope())
            {
                AppendAwaited(accumulator, pool);
                await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
            }

            // Once the bulk scope exits, a fresh sole awaited produce would bypass again,
            // but the batch left open by the bulk append keeps the unsealed count at 1,
            // so a second awaited append to the same partition coalesces instead.
            AppendAwaited(accumulator, pool);
            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentUnsealedAwaitedBatch_SuppressesImmediateSeal()
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            // Leave an unsealed awaited batch on partition 0 (bulk scope keeps it open).
            using (accumulator.EnterBulkProduceScope())
            {
                AppendAwaited(accumulator, pool, partition: 0);
            }

            // A second awaited produce on partition 1 is NOT app-limited: another awaited
            // batch exists that a produce request could carry alongside this one.
            AppendAwaited(accumulator, pool, partition: 1);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(2);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task InFlightBatch_SuppressesImmediateSeal()
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            // First sole awaited produce bypasses and enters the pipeline (in-flight = 1).
            AppendAwaited(accumulator, pool, partition: 0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(1);

            // With a batch still in flight the producer is not app-limited (nothing has
            // awaited that delivery yet), so the next awaited append must keep batching.
            AppendAwaited(accumulator, pool, partition: 1);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    /// <summary>
    /// End-to-end regression for the stress lane shape (#2510): serial awaited transactional
    /// produce at LingerMs=5 must seal at append on every cycle after the transaction's first
    /// record (#5071), including cycles where the previous batch was delivered and retired the
    /// way BrokerSender does. On failure the message dumps every gate input so the blocking
    /// condition is visible.
    /// </summary>
    [Test]
    public async Task TransactionalSerialProduce_AppLimited_SealsAtAppendAfterFirstRecord()
    {
        await using var producer = new KafkaProducer<string, string>(
            CreateTransactionalOptions(),
            Serializers.String,
            Serializers.String);
        await producer.StopSenderLoopsForTestingAsync();
        SeedProducerMetadata(producer);
        InitializeTransactionalState(producer);

        ITransaction<string, string> transaction = producer.BeginTransaction();
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var topicPartition = new TopicPartition(TxnTopic, 0);

        for (int cycle = 0; cycle < 4; cycle++)
        {
            ValueTask<RecordMetadata> produce = transaction.ProduceAsync(TxnTopic, "key", "value", CancellationToken.None);

            if (cycle == 0)
            {
                // The transaction's first record lingers: the caller may still be pipelining
                // the rest of the transaction (#5071). The linger loop is stopped, so seal it here.
                await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
                await AccumulatorTestHelpers.SealAllAsync(accumulator);
            }
            else if (accumulator.UnsealedBatchCount != 0)
            {
                int pendingAwaited = AccumulatorTestHelpers.GetPrivateField<int>(accumulator, "_pendingAwaitedProduceCount");
                int bulkScope = AccumulatorTestHelpers.GetPrivateField<int>(accumulator, "_bulkProduceScopeCount");
                int startDeferred = AccumulatorTestHelpers.GetPrivateField<int>(accumulator, "_transactionStartBypassDeferred");
                Assert.Fail(
                    $"cycle {cycle}: batch not sealed at append — unsealed={accumulator.UnsealedBatchCount}, " +
                    $"inFlight={accumulator.InFlightBatchCount}, pendingAwaited={pendingAwaited}, bulkScope={bulkScope}, " +
                    $"transactionStartDeferred={startDeferred}");
            }

            await Assert.That(accumulator.TryDrainBatch(topicPartition, out ReadyBatch? batch)).IsTrue();
            LeakGateHarness.RetireBatch(accumulator, batch!, offset: cycle * 10);
            RecordMetadata metadata = await produce;
            await Assert.That(metadata.Partition).IsEqualTo(0);
        }

        // Never committed (no broker); return to Ready so DisposeAsync skips the coordinator abort.
        producer._transactionState = TransactionState.Ready;
    }

    /// <summary>
    /// #5071: a transaction that registers every record before awaiting any of them must not
    /// have its first record sealed alone. The app-limited gate sees that record as the only
    /// demand, because the rest of the transaction is not appended yet; the deferral keeps it
    /// open so the whole burst ships in one batch.
    /// </summary>
    [Test]
    public async Task TransactionalPipelinedProduce_FirstRecordBatchesWithTheRest()
    {
        const int RecordCount = 5;

        await using var producer = new KafkaProducer<string, string>(
            CreateTransactionalOptions(),
            Serializers.String,
            Serializers.String);
        await producer.StopSenderLoopsForTestingAsync();
        SeedProducerMetadata(producer);
        InitializeTransactionalState(producer);

        ITransaction<string, string> transaction = producer.BeginTransaction();
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var topicPartition = new TopicPartition(TxnTopic, 0);

        var produces = new ValueTask<RecordMetadata>[RecordCount];
        for (int i = 0; i < RecordCount; i++)
        {
            produces[i] = transaction.ProduceAsync(TxnTopic, "key", "value", CancellationToken.None);
        }

        await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
        await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);

        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(topicPartition, out ReadyBatch? batch)).IsTrue();
        await Assert.That(batch!.RecordCount).IsEqualTo(RecordCount);
        await Assert.That(accumulator.TryDrainBatch(topicPartition, out _)).IsFalse();

        LeakGateHarness.RetireBatch(accumulator, batch, offset: 0);
        for (int i = 0; i < RecordCount; i++)
        {
            await produces[i];
        }

        // Never committed (no broker); return to Ready so DisposeAsync skips the coordinator abort.
        producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task TransactionStartDeferral_FirstSoleAwaitedAppendLingersAndConsumesIt()
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            accumulator.DeferAppLimitedBypassForTransactionStart();

            AppendAwaited(accumulator, pool, partition: 0);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(AccumulatorTestHelpers.GetPrivateField<int>(accumulator, "_transactionStartBypassDeferred"))
                .IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    private const string TxnTopic = "bypass-txn-topic";

    private static ProducerOptions CreateTransactionalOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "bypass-txn",
            TransactionalId = "bypass-txn",
            EnableIdempotence = true,
            Acks = Acks.All,
            BufferMemory = 32UL * 1024 * 1024,
            BatchSize = 1_048_576,
            LingerMs = 5,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1_000,
            CloseTimeoutMs = 1_000,
            // The test host installs a process-wide sample-everything ActivityListener; the stress
            // lane this mirrors runs without listeners — pin that branch.
            SkipProduceActivityListenerCheckForTesting = true,
        };
    }

    private static void InitializeTransactionalState(KafkaProducer<string, string> producer)
    {
        AccumulatorTestHelpers.SetPrivateField(producer, "_initialized", true);
        MetadataManager metadataManager = AccumulatorTestHelpers.GetPrivateField<MetadataManager>(producer, "_metadataManager");
        metadataManager.ObserveClusterCapabilities(
            "bypass-txn-cluster",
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
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 },
            ],
            ClusterId = "bypass-txn-cluster",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = TxnTopic,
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

    [Test]
    public async Task SecondRecordInBatch_DoesNotRetriggerSeal()
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        var pool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            // Fire-and-forget record opens a batch; the awaited record that lands second is
            // not the sole record, so sealing it early would ship the FnF record early too.
            await AccumulatorTestHelpers.AppendNullRecordAsync(accumulator, Topic);
            AppendAwaited(accumulator, pool);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }
}
