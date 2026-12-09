using System.Diagnostics.Metrics;
using Dekaf.Compression;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>Pending record count, per-partition backlog and producer ID metrics (#4713).</summary>
[Timeout(30_000)]
public sealed class ProducerPendingRecordsTests : ScriptedProduceResponseFixture
{
    private const string Topic = "pending-records";
    private static readonly TopicPartition s_partition0 = new(Topic, 0);
    private static readonly TopicPartition s_partition1 = new(Topic, 1);

    [Test]
    public async Task OpenSealingAndSealedRecords_AreAllPending(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions());
        await AppendAsync(accumulator, partition: 0, count: 3);
        await AppendAsync(accumulator, partition: 1, count: 2);
        ProducerPartitionBacklog open = accumulator.GetPartitionBacklogs()[s_partition0];
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(5);
        await Assert.That(open.QueuedRecords).IsEqualTo(3);
        await Assert.That(open.QueuedBytes).IsGreaterThan(0);

        // A batch that is detached but not enqueued yet is in neither the open nor the sealed batches.
        var whileSealing = new List<long>();
        accumulator.BeforeCompletedBatchEnqueueForTest = () => whileSealing.Add(accumulator.GetPendingRecordCount());
        await AccumulatorTestHelpers.SealAllAsync(accumulator);

        await Assert.That(whileSealing).IsEquivalentTo([5L, 5L]);
        await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(0);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(5);
        Dictionary<TopicPartition, ProducerPartitionBacklog> backlogs = accumulator.GetPartitionBacklogs();
        await Assert.That(backlogs[s_partition0]).IsEqualTo(open);
        await Assert.That(backlogs[s_partition1].QueuedRecords).IsEqualTo(2);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(0);
        await Assert.That(accumulator.GetPartitionBacklogs()[s_partition0]).IsEqualTo(default(ProducerPartitionBacklog));
    }

    [Test]
    public async Task FailedRecords_AreNotPendingInTheirDeliveryCallback(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions());
        long pendingInCallback = -1;
        await AppendAsync(accumulator, partition: 0, count: 1,
            (_, _) => pendingInCallback = accumulator.GetPendingRecordCount());
        await AccumulatorTestHelpers.SealAllAsync(accumulator);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);

        await Assert.That(pendingInCallback).IsEqualTo(0);
    }

    [Test]
    public async Task RecordsThatFailToCompress_AreNotPendingInTheirDeliveryCallback(CancellationToken cancellationToken)
    {
        // No Zstd codec is registered, so the compression worker fails the sealed batch.
        await using var accumulator = new RecordAccumulator(
            CreateOptions(compressionType: CompressionType.Zstd), new CompressionCodecRegistry());
        var failed = new TaskCompletionSource<(long Pending, ProducerPartitionBacklog Backlog, Exception? Exception)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await AppendAsync(accumulator, partition: 0, count: 2,
            (_, exception) => failed.TrySetResult(
                (accumulator.GetPendingRecordCount(), accumulator.GetPartitionBacklogs()[s_partition0], exception)));
        await AccumulatorTestHelpers.SealAllAsync(accumulator);

        (long pending, ProducerPartitionBacklog backlog, Exception? exception) = await failed.Task.WaitAsync(cancellationToken);

        await Assert.That(exception).IsNotNull();
        await Assert.That(pending).IsEqualTo(0);
        await Assert.That(backlog).IsEqualTo(default(ProducerPartitionBacklog));

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_LeavesNothingPending(CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        await AppendAsync(accumulator, partition: 0, count: 2);
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await AppendAsync(accumulator, partition: 1, count: 2);

        await accumulator.DisposeAsync();

        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(0);
    }

    /// <summary>
    /// Disposal runs delivery callbacks inline, so it must not hold the partition lock that the
    /// pending count takes: that lock is not reentrant.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Dispose_DeliveryCallbackCanReadThePendingCount(bool sealBatch, CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateOptions());
        long pendingInCallback = -1;
        await AppendAsync(accumulator, partition: 0, count: 1,
            (_, _) => pendingInCallback = accumulator.GetPendingRecordCount());
        if (sealBatch)
        {
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
        }

        // Skip the graceful flush, as if it had timed out.
        AccumulatorTestHelpers.SetPrivateField(accumulator, "_closed", 1);

        // On its own thread, so that a deadlock fails the test instead of blocking it.
        await Task.Factory.StartNew(
                () => accumulator.DisposeAsync().AsTask(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            .Unwrap()
            .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

        await Assert.That(pendingInCallback).IsEqualTo(0);
    }

    [Test]
    public async Task RejectedSealedBatch_IsNotPendingInItsDeliveryCallback(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(batchSize: 100));
        long pendingInCallback = -1;
        await AppendAsync(accumulator, partition: 0, count: 1,
            (_, _) => pendingInCallback = accumulator.GetPendingRecordCount());

        // The abort starts after the rotation sealed the first batch and before it is enqueued.
        accumulator.AfterTwoPhaseRotationCompletedForTest = accumulator.CloseTransactionalAppends;
        await Assert.That(async () => await AppendAsync(accumulator, partition: 0, count: 100))
            .Throws<ProduceException>();

        await Assert.That(pendingInCallback).IsEqualTo(0);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(0);
    }

    [Test]
    public async Task SplitBatch_KeepsThePendingCount(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions());
        await AppendAsync(accumulator, partition: 0, count: 8);
        ReadyBatch batch = await SealAndDrainAsync(accumulator);

        await Assert.That(accumulator.SplitAndReenqueue(batch, batch.Generation)).IsTrue();

        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(8);
        await Assert.That(accumulator.GetPartitionBacklogs()[s_partition0].QueuedRecords).IsEqualTo(8);
        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(0);
    }

    [Test]
    public async Task SentBatch_IsInFlightUntilAnswered_AndQueuedAgainWhileItWaitsForARetry(CancellationToken cancellationToken)
    {
        var rejected = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedProduceResponses script = RegisterScript(new Queue<TaskCompletionSource<ProduceResponse>>([rejected, accepted]));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(script.Dequeue())
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);

        ProducerOptions options = CreateOptions(retryBackoffMs: 500);
        await using var accumulator = new RecordAccumulator(options);
        var delivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        await AppendAsync(accumulator, partition: 0, count: 3,
            (_, _) => delivered.TrySetResult(accumulator.GetPendingRecordCount()));
        ReadyBatch batch = await SealAndDrainAsync(accumulator);
        await Assert.That(Backlog()).IsEqualTo((3, 0));

        await using BrokerSender sender = CreateSender(pool, options, accumulator, static (_, _, _, _, _) =>
        {
        });
        sender.Enqueue(batch);
        await WaitForAsync(() => Backlog() == (0, 3), cancellationToken);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(3);

        rejected.SetResult(CreateResponse(ErrorCode.NotEnoughReplicas));
        await WaitForAsync(() => Backlog() == (3, 0), cancellationToken);
        await Assert.That(accumulator.GetPendingRecordCount()).IsEqualTo(3);

        await WaitForAsync(() => Backlog() == (0, 3), cancellationToken);
        accepted.SetResult(CreateResponse(ErrorCode.None));
        await Assert.That(await delivered.Task.WaitAsync(cancellationToken)).IsEqualTo(0);
        await Assert.That(Backlog()).IsEqualTo((0, 0));

        (long Queued, long InFlight) Backlog()
        {
            ProducerPartitionBacklog backlog = accumulator.GetPartitionBacklogs()[s_partition0];
            return (backlog.QueuedRecords, backlog.InFlightRecords);
        }
    }

    [Test]
    public async Task PartitionGauges_CarryClientTopicAndPartition(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions());
        await AppendAsync(accumulator, partition: 1, count: 4);
        // The metadata knows one partition, so the other one has no leader.
        await AppendAsync(accumulator, partition: 0, count: 1);
        var source = new ProducerStateSource(
            "client", accumulator, [], AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 1, nodeId: 7));

        Measurement<long> queued = source.PartitionBacklogValues(static backlog => backlog.QueuedRecords)
            .Single(static measurement => PartitionOf(measurement) == "1");
        Measurement<long>[] leaders = source.PartitionLeaderIds().ToArray();

        await Assert.That(queued.Value).IsEqualTo(4);
        await Assert.That(AccumulatorTestHelpers.GetTag(queued.Tags, DekafDiagnostics.MessagingClientId)).IsEqualTo("client");
        await Assert.That(AccumulatorTestHelpers.GetTag(queued.Tags, DekafDiagnostics.MessagingDestinationName)).IsEqualTo(Topic);
        await Assert.That(leaders.Single(static leader => PartitionOf(leader) == "0").Value).IsEqualTo(7);
        await Assert.That(leaders.Single(static leader => PartitionOf(leader) == "1").Value).IsEqualTo(-1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task EpochRecovery_CountsEachBumpOnce_AndMovesTheGauges(CancellationToken cancellationToken)
    {
        string clientId = $"epoch-metrics-{Guid.NewGuid():N}";
        var bumps = new List<string>();
        var gauges = new Dictionary<string, long>();
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            ["dekaf.producer.epoch_bumps", "dekaf.producer.id", "dekaf.producer.epoch"],
            (instrument, value, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingClientId) != clientId)
                {
                    return;
                }

                if (instrument.Name == "dekaf.producer.epoch_bumps")
                {
                    bumps.Add(AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.DekafEpochBumpReason)!);
                }
                else
                {
                    gauges[instrument.Name] = value;
                }
            });
        await using var harness = new ProducerInitializationHarness(clientId: clientId);
        listener.RecordObservableInstruments();
        await Assert.That(gauges).IsEmpty();

        // The first producer ID is not a recovery.
        await harness.Producer.InitializeAsync(cancellationToken);
        listener.RecordObservableInstruments();
        await Assert.That(bumps).IsEmpty();
        await Assert.That(gauges["dekaf.producer.id"]).IsEqualTo(1234);
        await Assert.That(gauges["dekaf.producer.epoch"]).IsEqualTo(7);

        // Two brokers report the same stale epoch.
        await harness.Producer.BumpEpochForRecoveryAsync(7, ErrorCode.UnknownProducerId, cancellationToken);
        await harness.Producer.BumpEpochForRecoveryAsync(7, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);
        listener.RecordObservableInstruments();
        await Assert.That(bumps).IsEquivalentTo(["unknown_producer_id"]);
        await Assert.That(gauges["dekaf.producer.epoch"]).IsEqualTo(8);

        while (harness.Producer.RecordAccumulator.ProducerEpoch < short.MaxValue)
        {
            await harness.Producer.BumpEpochForRecoveryAsync(
                harness.Producer.RecordAccumulator.ProducerEpoch, ErrorCode.InvalidProducerEpoch, cancellationToken);
        }

        bumps.Clear();
        harness.Send = static (_, _) => ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = ErrorCode.None, ProducerId = 5678, ProducerEpoch = 0 });
        await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.InvalidProducerEpoch, cancellationToken);
        await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.InvalidProducerEpoch, cancellationToken);
        listener.RecordObservableInstruments();
        await Assert.That(bumps).IsEquivalentTo(["epoch_exhausted"]);
        await Assert.That(gauges["dekaf.producer.id"]).IsEqualTo(5678);
        await Assert.That(gauges["dekaf.producer.epoch"]).IsEqualTo(0);
    }

    private static string? PartitionOf(Measurement<long> measurement)
    {
        return AccumulatorTestHelpers.GetTag(measurement.Tags, DekafDiagnostics.MessagingDestinationPartitionId);
    }

    private static ProducerOptions CreateOptions(
        int retryBackoffMs = 1,
        int batchSize = 1_048_576,
        CompressionType compressionType = CompressionType.None)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionsPerBroker = 1,
            EnableAdaptiveConnections = false,
            EnableIdempotence = false,
            BatchSize = batchSize,
            CompressionType = compressionType,
            LingerMs = 60_000,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMs,
            DeliveryTimeoutMs = 120_000
        };
    }

    private static async Task AppendAsync(
        RecordAccumulator accumulator, int partition, int count, Action<RecordMetadata, Exception?>? callback = null)
    {
        for (int i = 0; i < count; i++)
        {
            bool appended = await accumulator.AppendAsync(
                Topic, partition, 1_000 + i, PooledMemory.Null, PooledMemory.Null,
                headers: null, headerCount: 0, completionSource: null, callback, CancellationToken.None, partitionCount: 2);
            await Assert.That(appended).IsTrue();
        }
    }

    private static async Task<ReadyBatch> SealAndDrainAsync(RecordAccumulator accumulator)
    {
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        MetadataManager metadata = AccumulatorTestHelpers.CreateMetadataManager(Topic, partitionCount: 2);
        var readyNodes = new HashSet<int>();
        accumulator.Ready(metadata, readyNodes);
        var drained = new Dictionary<int, List<ReadyBatch>>();
        accumulator.Drain(metadata, readyNodes, int.MaxValue, drained, new Stack<List<ReadyBatch>>());
        return drained.Values.Single().Single();
    }

    private static ProduceResponse CreateResponse(ErrorCode errorCode)
    {
        ProduceResponse response = CreateSuccessResponse(Topic, 0, baseOffset: 0);
        response.Responses[0].PartitionResponses[0] = new ProduceResponsePartitionData { Index = 0, ErrorCode = errorCode, BaseOffset = 0 };
        return response;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(1, cancellationToken);
        }
    }
}
