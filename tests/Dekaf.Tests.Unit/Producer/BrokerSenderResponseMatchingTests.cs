using System.Buffers;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Pairing of produce response partitions with the batches of the request (#4980), and the
/// storage of a pending request's batches (#4981). The send loop is stopped so each test owns
/// the pending list and drives response processing itself.
/// </summary>
public sealed class BrokerSenderResponseMatchingTests
{
    private const string TopicA = "topic-a";
    private const string TopicB = "topic-b";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task MatchesRequestOrder_PartitionsInBatchOrder_IsTrue()
    {
        BrokerSender.PendingResponse pending = CreatePending(
            [Batch(TopicA, 0), Batch(TopicA, 1), Batch(TopicB, 0)]);
        ProduceResponse response = Response(
            (TopicA, [Partition(0), Partition(1, ErrorCode.NotLeaderOrFollower)]),
            (TopicB, [Partition(0)]));

        bool inOrder = BrokerSender.MatchesRequestOrder(
            in pending, response, out bool allSucceeded, out bool anySucceeded);

        await Assert.That(inOrder).IsTrue();
        await Assert.That(allSucceeded).IsFalse();
        await Assert.That(anySucceeded).IsTrue();
        pending.TryReturnArrays();
    }

    [Test]
    public async Task MatchesRequestOrder_SwappedPartitions_IsFalse()
    {
        BrokerSender.PendingResponse pending = CreatePending([Batch(TopicA, 0), Batch(TopicA, 1)]);
        ProduceResponse response = Response((TopicA, [Partition(1), Partition(0)]));

        bool inOrder = BrokerSender.MatchesRequestOrder(
            in pending, response, out bool allSucceeded, out bool anySucceeded);

        await Assert.That(inOrder).IsFalse();
        await Assert.That(allSucceeded).IsTrue();
        await Assert.That(anySucceeded).IsTrue();
        pending.TryReturnArrays();
    }

    [Test]
    public async Task MatchesRequestOrder_MissingOrExtraPartition_IsFalse()
    {
        BrokerSender.PendingResponse pending = CreatePending([Batch(TopicA, 0), Batch(TopicA, 1)]);

        bool missing = BrokerSender.MatchesRequestOrder(
            in pending, Response((TopicA, [Partition(0)])), out _, out _);
        bool extra = BrokerSender.MatchesRequestOrder(
            in pending, Response((TopicA, [Partition(0), Partition(1), Partition(2)])), out _, out _);
        bool otherTopic = BrokerSender.MatchesRequestOrder(
            in pending, Response((TopicA, [Partition(0)]), (TopicB, [Partition(1)])), out _, out _);

        await Assert.That(missing).IsFalse();
        await Assert.That(extra).IsFalse();
        await Assert.That(otherTopic).IsFalse();
        pending.TryReturnArrays();
    }

    [Test]
    public async Task MatchesRequestOrder_TopicIdVersion_MatchesByTopicId()
    {
        var topicId = Guid.NewGuid();
        BrokerSender.PendingResponse pending = CreatePending(
            [Batch(TopicA, 0), Batch(TopicA, 1)],
            topicIds: [topicId, topicId],
            apiVersion: ProduceRequest.TopicIdVersion);
        ProduceResponse byId = Response((string.Empty, [Partition(0), Partition(1)]));
        byId.Responses[0].TopicId = topicId;
        ProduceResponse otherId = Response((TopicA, [Partition(0), Partition(1)]));
        otherId.Responses[0].TopicId = Guid.NewGuid();

        await Assert.That(BrokerSender.MatchesRequestOrder(in pending, byId, out _, out _)).IsTrue();
        await Assert.That(BrokerSender.MatchesRequestOrder(in pending, otherId, out _, out _)).IsFalse();
        pending.TryReturnArrays();
    }

    [Test]
    public async Task PendingResponse_SingleBatch_IsHeldInline()
    {
        ReadyBatch batch = Batch(TopicA, 3);
        var topicId = Guid.NewGuid();
        BrokerSender.PendingResponse pending = CreatePending([batch], topicIds: [topicId]);

        await Assert.That(pending.HasPooledBatches).IsFalse();
        await Assert.That(pending.GetBatch(0)).IsSameReferenceAs(batch);
        await Assert.That(pending.GetGeneration(0)).IsEqualTo(batch.Generation);
        await Assert.That(pending.GetTopicId(0)).IsEqualTo(topicId);
        await Assert.That(pending.IsSameIncarnation(0)).IsTrue();

        // A processed inline batch is cleared in the copy that processed it.
        BrokerSender.PendingResponse processed = pending;
        processed.ClearBatch(0);
        await Assert.That(processed.GetBatch(0)).IsNull();
        await Assert.That(processed.IsSameIncarnation(0)).IsFalse();
        await Assert.That(processed.TryReturnArrays()).IsTrue();
        await Assert.That(pending.TryReturnArrays()).IsFalse();
    }

    [Test]
    public async Task PendingResponse_MultipleBatches_CopiesIntoOnePooledArray()
    {
        ReadyBatch first = Batch(TopicA, 0);
        ReadyBatch second = Batch(TopicB, 1);
        ReadyBatch[] batches = [first, second];
        int[] generations = [first.Generation, second.Generation];
        Guid[] topicIds = [Guid.NewGuid(), Guid.NewGuid()];
        var pending = BrokerSender.PendingResponse.Create(
            new PipelinedResponse<ProduceResponse>(Task.FromResult(new ProduceResponse())),
            batches,
            generations,
            topicIds,
            ProduceRequest.TopicIdVersion,
            count: 2,
            encodedBytes: 0,
            dataBytes: 0,
            requestStartTime: 0,
            default);

        // The caller keeps its arrays: clearing them does not reach the pending copy.
        Array.Clear(batches);
        Array.Clear(generations);
        Array.Clear(topicIds);

        await Assert.That(pending.HasPooledBatches).IsTrue();
        await Assert.That(pending.GetBatch(0)).IsSameReferenceAs(first);
        await Assert.That(pending.GetBatch(1)).IsSameReferenceAs(second);
        await Assert.That(pending.GetGeneration(1)).IsEqualTo(second.Generation);
        await Assert.That(pending.GetTopicId(1)).IsNotEqualTo(Guid.Empty);

        // The pooled array is shared by every copy, so a cleared slot is visible to all.
        BrokerSender.PendingResponse copy = pending;
        copy.ClearBatch(1);
        await Assert.That(pending.GetBatch(1)).IsNull();
        await Assert.That(pending.TryReturnArrays()).IsTrue();
        await Assert.That(copy.TryReturnArrays()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProcessCompletedResponses_DeliversEachBatchItsOwnPartition(bool reversed)
    {
        await using StoppedSender harness = await StoppedSender.CreateAsync();
        (ReadyBatch Batch, Task<RecordMetadata> Delivery)[] produced =
        [
            harness.Produce(TopicA, 0),
            harness.Produce(TopicA, 1),
            harness.Produce(TopicB, 0),
        ];
        (string, ProduceResponsePartitionData[])[] topics =
        [
            (TopicA, [Partition(0, baseOffset: 10), Partition(1, baseOffset: 20)]),
            (TopicB, [Partition(0, baseOffset: 30)]),
        ];
        if (reversed)
        {
            // Out of request order: the keyed fallback still pairs each partition.
            Array.Reverse(topics);
            Array.Reverse(topics[1].Item2);
        }

        harness.AddPending(Response(topics), produced.Select(static p => p.Batch).ToArray());
        harness.ProcessCompletedResponses();

        await Assert.That((await produced[0].Delivery).Offset).IsEqualTo(10);
        await Assert.That((await produced[1].Delivery).Offset).IsEqualTo(20);
        await Assert.That((await produced[2].Delivery).Offset).IsEqualTo(30);
        await Assert.That(harness.CarryOver.Count).IsEqualTo(0);
        await Assert.That(harness.ResponseLookup.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProcessCompletedResponses_MissingPartition_RetriesOnlyThatBatch()
    {
        await using StoppedSender harness = await StoppedSender.CreateAsync();
        (ReadyBatch Batch, Task<RecordMetadata> Delivery) answered = harness.Produce(TopicA, 0);
        (ReadyBatch Batch, Task<RecordMetadata> Delivery) unanswered = harness.Produce(TopicA, 1);

        harness.AddPending(
            Response((TopicA, [Partition(0, baseOffset: 7)])),
            [answered.Batch, unanswered.Batch]);
        harness.ProcessCompletedResponses();

        await Assert.That((await answered.Delivery).Offset).IsEqualTo(7);
        await Assert.That(unanswered.Delivery.IsCompleted).IsFalse();
        await Assert.That(harness.CarryOver.Count).IsEqualTo(1);
        await Assert.That(harness.ResponseLookup.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TryCompleteSend_MixedTimestamps_EachRecordKeepsItsOwnTimestamp()
    {
        const long MaxTimestampMs = 253_402_300_799_999;
        const long MinTimestampMs = -62_135_596_800_000;
        long[] timestamps = [1_000, 1_000, 2_000, 2_000, 1_000, long.MaxValue, long.MaxValue, long.MinValue, 1_000];
        long[] expected = [1_000, 1_000, 2_000, 2_000, 1_000, MaxTimestampMs, MaxTimestampMs, MinTimestampMs, 1_000];
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 65_536 };
        var batchPool = new PartitionBatchPool(options);
        batchPool.SetReadyBatchPool(new ReadyBatchPool());
        await using var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PartitionBatch batch = batchPool.Rent(new TopicPartition(TopicA, 0), partitionCount: 1);
        var deliveries = new ValueTask<RecordMetadata>[timestamps.Length];
        var callbacks = new RecordMetadata[timestamps.Length];
        for (int i = 0; i < timestamps.Length; i++)
        {
            // Alternate awaited records and callback records, so both completion loops run.
            PooledValueTaskSource<RecordMetadata>? source = null;
            Action<RecordMetadata, Exception?>? callback = null;
            if (i % 2 == 0)
            {
                source = sourcePool.Rent();
                deliveries[i] = source.Task;
            }
            else
            {
                int index = i;
                callback = (metadata, _) => callbacks[index] = metadata;
            }

            await Assert.That(batch.TryAppendFromSpans(
                timestamps[i], default, keyIsNull: true, "value"u8, valueIsNull: false,
                headers: null, headerCount: 0, source, callback, estimatedSize: 64).Success).IsTrue();
        }

        ReadyBatch ready = batch.Complete()!;
        ready.CompleteSend(baseOffset: 100, timestamp: null);

        for (int i = 0; i < timestamps.Length; i++)
        {
            RecordMetadata metadata = i % 2 == 0 ? await deliveries[i] : callbacks[i];
            await Assert.That(metadata.Offset).IsEqualTo(100 + i);
            await Assert.That(metadata.Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(expected[i]);
        }
    }

    [Test]
    public async Task TryCompleteSend_LogAppendTime_ReplacesEveryRecordTimestamp()
    {
        var logAppendTime = DateTimeOffset.FromUnixTimeMilliseconds(5_000);
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 65_536 };
        var batchPool = new PartitionBatchPool(options);
        batchPool.SetReadyBatchPool(new ReadyBatchPool());
        await using var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PartitionBatch batch = batchPool.Rent(new TopicPartition(TopicA, 0), partitionCount: 1);
        var deliveries = new ValueTask<RecordMetadata>[3];
        for (int i = 0; i < deliveries.Length; i++)
        {
            PooledValueTaskSource<RecordMetadata> source = sourcePool.Rent();
            deliveries[i] = source.Task;
            await Assert.That(batch.TryAppendFromSpans(
                1_000 + i, default, keyIsNull: true, "value"u8, valueIsNull: false,
                headers: null, headerCount: 0, source, callback: null, estimatedSize: 64).Success).IsTrue();
        }

        batch.Complete()!.CompleteSend(baseOffset: 0, logAppendTime);

        foreach (ValueTask<RecordMetadata> delivery in deliveries)
        {
            await Assert.That((await delivery).Timestamp).IsEqualTo(logAppendTime);
        }
    }

    private static BrokerSender.PendingResponse CreatePending(
        ReadyBatch[] batches,
        Guid[]? topicIds = null,
        short apiVersion = 9)
    {
        int[] generations = batches.Select(static batch => batch.Generation).ToArray();
        return BrokerSender.PendingResponse.Create(
            new PipelinedResponse<ProduceResponse>(Task.FromResult(new ProduceResponse())),
            batches,
            generations,
            topicIds,
            apiVersion,
            batches.Length,
            encodedBytes: 0,
            dataBytes: 0,
            requestStartTime: 0,
            default);
    }

    private static ReadyBatch Batch(string topic, int partition)
    {
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition(topic, partition),
            new RecordBatch { Records = Array.Empty<Record>() },
            completionSourcesArray: null,
            completionSourcesCount: 0,
            recordCount: 0,
            dataSize: 100);
        return batch;
    }

    private static ProduceResponsePartitionData Partition(
        int index,
        ErrorCode errorCode = ErrorCode.None,
        long baseOffset = 0)
    {
        return new ProduceResponsePartitionData { Index = index, ErrorCode = errorCode, BaseOffset = baseOffset };
    }

    private static ProduceResponse Response(params (string Topic, ProduceResponsePartitionData[] Partitions)[] topics)
    {
        var responses = new ProduceResponseTopicData[topics.Length];
        for (int t = 0; t < topics.Length; t++)
        {
            responses[t] = new ProduceResponseTopicData
            {
                Name = topics[t].Topic,
                PartitionCount = topics[t].Partitions.Length,
                PartitionResponses = topics[t].Partitions
            };
        }

        return new ProduceResponse { TopicCount = topics.Length, Responses = responses };
    }

    /// <summary>A sender whose send loop has exited, so the test thread owns its pending lists.</summary>
    private sealed class StoppedSender : IAsyncDisposable
    {
        private readonly RecordAccumulator _accumulator;
        private readonly ValueTaskSourcePool<RecordMetadata> _sourcePool = new();
        private readonly List<BrokerSender.PendingResponse> _pending;
        private readonly Action<BrokerSender.PartitionCarryOver, CancellationToken,
            Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?> _process;

        private StoppedSender(BrokerSender sender, RecordAccumulator accumulator)
        {
            Sender = sender;
            _accumulator = accumulator;
            _pending = ((List<BrokerSender.PendingResponse>[])typeof(BrokerSender)
                .GetField("_pendingResponsesByConnection", Instance)!
                .GetValue(sender)!)[0];
            _process = typeof(BrokerSender)
                .GetMethod("ProcessCompletedResponses", Instance)!
                .CreateDelegate<Action<BrokerSender.PartitionCarryOver, CancellationToken,
                    Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?>>(sender);
        }

        public BrokerSender Sender
        {
            get;
        }

        public BrokerSender.PartitionCarryOver CarryOver
        {
            get;
        } = new();

        public Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData> ResponseLookup
        {
            get;
        } = new();

        public static async Task<StoppedSender> CreateAsync()
        {
            var options = new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                EnableAdaptiveConnections = false,
                EnableIdempotence = false,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0,
            };
            IConnectionPool pool = Substitute.For<IConnectionPool>();
            var accumulator = new RecordAccumulator(options);
            var sender = new BrokerSender(
                brokerId: 1,
                pool,
                new MetadataManager(pool, options.BootstrapServers),
                accumulator,
                options,
                new CompressionCodecRegistry(),
                new PartitionInflightTracker(),
                getProduceApiVersion: static () => 9,
                setProduceApiVersion: static _ =>
                {
                },
                isTransactional: static () => false,
                tryEnsurePartitionsInTransaction: null,
                bumpEpoch: null,
                getProducerState: null,
                rerouteBatch: null,
                onAcknowledgement: null,
                logger: null);

            ((CancellationTokenSource)typeof(BrokerSender).GetField("_cts", Instance)!.GetValue(sender)!).Cancel();
            try
            {
                await ((Task)typeof(BrokerSender).GetField("_sendLoopTask", Instance)!.GetValue(sender)!);
            }
            catch (OperationCanceledException)
            {
            }

            return new StoppedSender(sender, accumulator);
        }

        public (ReadyBatch Batch, Task<RecordMetadata> Delivery) Produce(string topic, int partition)
        {
            var batch = new ReadyBatch();
            PooledValueTaskSource<RecordMetadata> source = _sourcePool.Rent();
            Task<RecordMetadata> delivery = source.Task.AsTask();
            PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
            sources[0] = source;
            batch.Initialize(
                new TopicPartition(topic, partition),
                new RecordBatch { Records = Array.Empty<Record>() },
                sources,
                completionSourcesCount: 1,
                recordCount: 1,
                dataSize: 100);
            batch.TrySetMemoryReleased();
            return (batch, delivery);
        }

        public void AddPending(ProduceResponse response, ReadyBatch[] batches)
        {
            int[] generations = batches.Select(static batch => batch.Generation).ToArray();
            _pending.Add(BrokerSender.PendingResponse.Create(
                new PipelinedResponse<ProduceResponse>(Task.FromResult(response)),
                batches,
                generations,
                topicIds: null,
                apiVersion: 9,
                batches.Length,
                encodedBytes: 0,
                dataBytes: 0,
                requestStartTime: 0,
                default));

            // As the send path does, so claiming the entry balances the in-flight count.
            FieldInfo pendingCount = typeof(BrokerSender).GetField("_totalPendingResponseCount", Instance)!;
            pendingCount.SetValue(Sender, (int)pendingCount.GetValue(Sender)! + 1);
        }

        public void ProcessCompletedResponses()
        {
            _process(CarryOver, CancellationToken.None, ResponseLookup);
        }

        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync();
            await _accumulator.DisposeAsync();
            await _sourcePool.DisposeAsync();
        }
    }
}
