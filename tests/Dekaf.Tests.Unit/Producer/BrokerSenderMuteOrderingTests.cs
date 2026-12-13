using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for the BrokerSender mute/coalesce/carry-over state machine.
/// Verifies per-partition ordering guarantees when retriable errors cause retries:
/// - Muted partitions block normal batches until retry completes
/// - Unmuted partitions proceed independently
/// - FinalizeCoalescedRetries clears mute state only when batch actually sends
/// - Carry-over ordering preserves retry-before-normal invariant
/// </summary>
public sealed class BrokerSenderMuteOrderingTests : ScriptedProduceResponseFixture
{
    // Well below the 30s TUnit timeout so a stalled wait fails with a state dump instead of
    // an opaque test-level timeout, while still generous for loaded CI runners.
    private static readonly TimeSpan s_diagnosticWaitTimeout = TimeSpan.FromSeconds(15);

    private static readonly MethodInfo s_coalesceBatchMethod = typeof(BrokerSender).GetMethod(
        "CoalesceBatch",
        BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly Type s_partitionCarryOverType = typeof(BrokerSender).GetNestedType(
        "PartitionCarryOver",
        BindingFlags.NonPublic)!;

    [Test]
    [Timeout(30_000)]
    public async Task RequestTimeout_RetiresConnectionFromPool(CancellationToken ct)
    {
        var timedOutResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // The wake batch enqueued below may dispatch a send after the timeout sweep.
        var wakeResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([timedOutResponse, wakeResponse]);
        (IConnectionPool innerPool, TestKafkaConnection connection) = CreateMockConnection(responseQueue);
        var pool = new RetirementRecordingPool(innerPool);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false,
            deliveryTimeoutMs: 1, requestTimeoutMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 1);
        long testTimestamp = Stopwatch.GetTimestamp();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            logger: sendLogger,
            getTimestamp: () => Volatile.Read(ref testTimestamp));
        ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", partition: 0);

        try
        {
            sender.Enqueue(batch);
            sendLogger.WaitForSend(0, ct);
            await WaitForDiagAsync(batch, 'W', TimeSpan.FromSeconds(5), ct);
            await Assert.That(pool.Retired).IsEmpty();

            // Requests are stamped with the real clock. The first was stamped before this
            // reading and the wake batch is stamped after it, so a sweep at this reading plus
            // the request timeout never sees the wake request as timed out, and the connection
            // is retired once.
            long betweenSends = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() == betweenSends)
            {
                Thread.SpinWait(1);
            }

            Volatile.Write(ref testTimestamp, betweenSends + (10 * Stopwatch.Frequency));

            // Wake the send loop so its own iteration runs the request-timeout sweep (see
            // MetadataRerank_RequestTimeoutClearsMigrationFence).
            sender.Enqueue(CreateTestBatch(vtPool, "wake-topic", partition: 0));

            await TestWait.UntilAsync(
                () => !pool.Retired.IsEmpty,
                s_diagnosticWaitTimeout,
                () => "The request-timeout sweep did not retire the connection",
                ct,
                pollInterval: TimeSpan.FromMilliseconds(1));

            (int BrokerId, IKafkaConnection Connection)[] retired = pool.Retired.ToArray();
            await Assert.That(retired.Length).IsEqualTo(1);
            await Assert.That(retired[0].BrokerId).IsEqualTo(1);
            await Assert.That(retired[0].Connection).IsSameReferenceAs(connection);
        }
        finally
        {
            timedOutResponse.TrySetResult(CreateSuccessResponse("test-topic", 0, 100));
            wakeResponse.TrySetResult(CreateSuccessResponse("wake-topic", partition: 0, baseOffset: 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task RequestTimeout_SlotMovedToAnotherConnection_RetiresOnlyTheTimedOutConnection(
        CancellationToken ct)
    {
        var timedOutResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var laterResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var wakeResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [timedOutResponse, laterResponse, wakeResponse]);
        (IConnectionPool innerPool, TestKafkaConnection timedOutConnection) = CreateMockConnection(responseQueue);
        var replacement = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = timedOutConnection.SendProducePipelinedAfterWrite
        };
        var pool = new RetirementRecordingPool(innerPool);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false,
            deliveryTimeoutMs: 1, requestTimeoutMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 2);
        long testTimestamp = Stopwatch.GetTimestamp();
        int failedBatches = 0;
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
            {
                if (exception is not null)
                {
                    Interlocked.Increment(ref failedBatches);
                }
            },
            logger: sendLogger,
            getTimestamp: () => Volatile.Read(ref testTimestamp));
        ReadyBatch timedOutBatch = CreateTestBatch(vtPool, "test-topic", partition: 0);
        ReadyBatch laterBatch = CreateTestBatch(vtPool, "test-topic", partition: 1);

        try
        {
            sender.Enqueue(timedOutBatch);
            sendLogger.WaitForSend(0, ct);
            await WaitForDiagAsync(timedOutBatch, 'W', TimeSpan.FromSeconds(5), ct);

            // Requests are stamped with the real clock. The first was stamped before this
            // reading and the second is stamped after it, so a sweep at this reading plus the
            // request timeout sees only the first as timed out.
            long betweenSends = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() == betweenSends)
            {
                Thread.SpinWait(1);
            }

            // Another client of the shared pool retires the connection: this sender's next
            // send is refused a lease on it and pins the pool's replacement, while the first
            // response is still pending in the same slot.
            ((IRetirableKafkaConnection)timedOutConnection).BeginRetirement();
            innerPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(replacement);
            sender.Enqueue(laterBatch);
            sendLogger.WaitForSend(1, ct);
            await WaitForDiagAsync(laterBatch, 'W', TimeSpan.FromSeconds(5), ct);

            Volatile.Write(ref testTimestamp, betweenSends + (10 * Stopwatch.Frequency));
            sender.Enqueue(CreateTestBatch(vtPool, "wake-topic", partition: 0));

            // The sweep fails every request pending in the slot, so both failures mean it
            // has walked past the later request too.
            await TestWait.UntilAsync(
                () => Volatile.Read(ref failedBatches) >= 2,
                s_diagnosticWaitTimeout,
                () => "The request-timeout sweep did not fail both pending requests",
                ct,
                pollInterval: TimeSpan.FromMilliseconds(1));

            (int BrokerId, IKafkaConnection Connection)[] retired = pool.Retired.ToArray();
            await Assert.That(retired.Length).IsEqualTo(1);
            await Assert.That(retired[0].Connection).IsSameReferenceAs(timedOutConnection);
        }
        finally
        {
            timedOutResponse.TrySetResult(CreateSuccessResponse("test-topic", 0, 100));
            laterResponse.TrySetResult(CreateSuccessResponse("test-topic", 1, 100));
            wakeResponse.TrySetResult(CreateSuccessResponse("wake-topic", partition: 0, baseOffset: 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task RequestTimeout_IdleLoopWithSpareInFlightCapacity_StillTimesOutTheRequest(
        CancellationToken ct)
    {
        // The response never arrives, the connection never fails it (a shared client's
        // connection can have a longer timeout), and nothing else wakes the send loop.
        var unanswered = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>([unanswered]));
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false,
            deliveryTimeoutMs: 1, requestTimeoutMs: 200);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
        {
            if (exception is not null)
            {
                failure.TrySetResult(exception);
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", partition: 0));

            Exception exception = await failure.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Assert.That(exception).IsTypeOf<Dekaf.Errors.KafkaTimeoutException>();
        }
        finally
        {
            unanswered.TrySetResult(CreateSuccessResponse("test-topic", 0, 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    private sealed class RetirementRecordingPool(IConnectionPool inner) : IConnectionPool, IConnectionRetirementPool
    {
        public ConcurrentQueue<(int BrokerId, IKafkaConnection Connection)> Retired
        {
            get;
        } = new();

        public void RetireConnection(int brokerId, IKafkaConnection connection)
        {
            Retired.Enqueue((brokerId, connection));
        }

        public ValueTask<IKafkaConnection> GetConnectionAsync(
            int brokerId, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(brokerId, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(
            int brokerId, int index, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionByIndexAsync(brokerId, index, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionAsync(
            string host, int port, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(host, port, cancellationToken);
        }

        public void RegisterBroker(int brokerId, string host, int port)
        {
            inner.RegisterBroker(brokerId, host, port);
        }

        public ValueTask<int> ScaleConnectionGroupAsync(
            int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return inner.ScaleConnectionGroupAsync(brokerId, newCount, cancellationToken);
        }

        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(
            int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return inner.ShrinkConnectionGroupAsync(brokerId, newCount, cancellationToken);
        }

        public ValueTask RemoveConnectionAsync(int brokerId)
        {
            return inner.RemoveConnectionAsync(brokerId);
        }

        public ValueTask CloseAllAsync()
        {
            return inner.CloseAllAsync();
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }

    private static readonly Type s_batchReferenceType = typeof(BrokerSender).GetNestedType(
        "BatchReference",
        BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_mutedPartitionsField = typeof(BrokerSender).GetField(
        "_mutedPartitions",
        BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static ProducerOptions CreateOptions(Acks acks = Acks.All, int maxInFlight = 1,
        int retryBackoffMs = 0, int retryBackoffMaxMs = 0,
        int deliveryTimeoutMs = 30_000, int requestTimeoutMs = 30_000,
        int maxRequestSize = 1_048_576, bool enableIdempotence = true,
        int connectionsPerBroker = 1)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            MaxInFlightRequestsPerConnection = maxInFlight,
            EnableIdempotence = enableIdempotence,
            Acks = acks,
            DeliveryTimeoutMs = deliveryTimeoutMs,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMaxMs,
            RequestTimeoutMs = requestTimeoutMs,
            MaxRequestSize = maxRequestSize,
            ConnectionsPerBroker = connectionsPerBroker,
            LingerMs = 0
        };
    }

    private (IConnectionPool pool, TestKafkaConnection connection) CreateMockConnection(
        Queue<TaskCompletionSource<ProduceResponse>> responseQueue,
        Action? onSend = null)
    {
        var connection = new TestKafkaConnection { CaptureProduceRequests = true };
        ScriptedProduceResponses scripted = RegisterScript(responseQueue, onSend);

        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        return (pool, connection);
    }

    private static Task WaitForDiagAsync(
        ReadyBatch batch,
        char marker,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        return TestWait.UntilAsync(
            () => batch.DiagTrace.Contains(marker),
            timeout,
            () => $"Batch did not reach '{marker}': {batch.DiagTrace}",
            cancellationToken,
            pollInterval: TimeSpan.FromMilliseconds(1));
    }

    private static ProduceResponse CreateRetriableErrorResponse(
        string topic,
        int partition,
        ErrorCode errorCode = ErrorCode.NotLeaderOrFollower)
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = topic,
                    PartitionCount = 1,
                    PartitionResponses =
                    [
                        new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = errorCode,
                            BaseOffset = -1
                        }
                    ]
                }
            ]
        };
    }

    [Test]
    public async Task PartitionCarryOver_UnreadySplitPrefixBlocksLaterRetry()
    {
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        try
        {
            ReadyBatch firstSplit = CreateTestBatch(
                sourcePool,
                "test-topic",
                partition: 0,
                markPreSerialized: false);
            ReadyBatch secondSplit = CreateTestBatch(
                sourcePool,
                "test-topic",
                partition: 0,
                markPreSerialized: false);
            ReadyBatch newerRetry = CreateTestBatch(sourcePool, "test-topic", partition: 0);
            firstSplit.IsRetry = true;
            secondSplit.IsRetry = true;
            newerRetry.IsRetry = true;

            var carryOver = new BrokerSender.PartitionCarryOver();
            carryOver.AddAfterRetries(new BrokerSender.BatchReference(firstSplit, firstSplit.Generation));
            carryOver.AddAfterRetries(new BrokerSender.BatchReference(secondSplit, secondSplit.Generation));
            carryOver.AddAfterRetries(new BrokerSender.BatchReference(newerRetry, newerRetry.Generation));
            var drained = new List<BrokerSender.BatchReference>();

            carryOver.DrainTo(drained);
            await Assert.That(drained).IsEmpty();
            await Assert.That(carryOver.Count).IsEqualTo(3);

            firstSplit.MarkPreSerialized();
            carryOver.DrainTo(drained);
            await Assert.That(drained).Count().IsEqualTo(1);
            await Assert.That(ReferenceEquals(drained[0].Batch, firstSplit)).IsTrue();
            await Assert.That(carryOver.Count).IsEqualTo(2);

            drained.Clear();
            secondSplit.MarkPreSerialized();
            carryOver.DrainTo(drained);
            await Assert.That(drained).Count().IsEqualTo(2);
            await Assert.That(ReferenceEquals(drained[0].Batch, secondSplit)).IsTrue();
            await Assert.That(ReferenceEquals(drained[1].Batch, newerRetry)).IsTrue();
            await Assert.That(carryOver.Count).IsEqualTo(0);
        }
        finally
        {
            await sourcePool.DisposeAsync();
        }
    }

    private static ProduceResponse CreateInlineLeaderErrorResponse(
        string topic,
        int partition,
        int leaderId,
        int leaderEpoch)
    {
        return new()
        {
            TopicCount = 1,
            NodeEndpoints =
            [
                new NodeEndpoint { NodeId = leaderId, Host = $"broker-{leaderId}", Port = 9092 + leaderId }
            ],
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = topic,
                    PartitionCount = 1,
                    PartitionResponses =
                    [
                        new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = ErrorCode.NotLeaderOrFollower,
                            BaseOffset = -1,
                            CurrentLeader = new LeaderIdAndEpoch
                            {
                                LeaderId = leaderId,
                                LeaderEpoch = leaderEpoch
                            }
                        }
                    ]
                }
            ]
        };
    }

    private static ProduceResponse CreateMultiPartitionResponse(
        string topic, params (int partition, ErrorCode errorCode, long baseOffset)[] partitions)
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = topic,
                    PartitionCount = partitions.Length,
                    PartitionResponses = partitions
                        .Select(p => new ProduceResponsePartitionData
                        {
                            Index = p.partition,
                            ErrorCode = p.errorCode,
                            BaseOffset = p.baseOffset
                        }).ToArray()
                }
            ]
        };
    }

    private static BrokerSender CreateSender(
        IConnectionPool pool,
        ProducerOptions options,
        RecordAccumulator accumulator,
        Action<TopicPartition, long, DateTimeOffset, int, Exception?> onAcknowledgement,
        MetadataManager? metadataManager = null,
        Action<ReadyBatch, int>? rerouteBatch = null,
        ILogger? logger = null,
        int brokerId = 1,
        Func<long>? getTimestamp = null,
        Action<BrokerSender>? requestRerouteBarrier = null,
        Action? onWaveCoalesceStarted = null)
    {
        return new(
            brokerId, pool,
            metadataManager ?? new MetadataManager(pool, options.BootstrapServers),
            accumulator, options,
            new CompressionCodecRegistry(),
            inflightTracker: new PartitionInflightTracker(),
            getProduceApiVersion: () => 9,
            setProduceApiVersion: _ =>
            {
            },
            isTransactional: () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: rerouteBatch,
            onAcknowledgement: onAcknowledgement,
            logger: logger,
            getTimestamp: getTimestamp,
            requestRerouteBarrier: requestRerouteBarrier,
            onWaveCoalesceStarted: onWaveCoalesceStarted)
        {
            // Tests synchronize on the per-batch C/S/W markers.
            TraceBatchLifecycle = true,
        };
    }

    private static object CreateCarryOver()
    {
        return Activator.CreateInstance(s_partitionCarryOverType)!;
    }

    private static int GetCarryOverCount(object carryOver)
    {
        return (int)s_partitionCarryOverType.GetProperty("Count")!.GetValue(carryOver)!;
    }

    private static object CreateBatchReference(ReadyBatch batch, int generation)
    {
        return Activator.CreateInstance(s_batchReferenceType, batch, generation)!;
    }

    private static void InvokeCoalesceBatch(
        BrokerSender sender,
        ReadyBatch batch,
        ReadyBatch[] coalescedBatches,
        int[] coalescedGenerations,
        ref int coalescedCount,
        HashSet<TopicPartition> coalescedPartitions,
        object carryOver,
        int? capturedGeneration = null,
        bool fromCarryOver = false)
    {
        long coalescedRequestBudgetUsed = 0L;
        for (int i = 0; i < coalescedCount; i++)
        {
            ReadyBatch existingBatch = coalescedBatches[i];
            coalescedRequestBudgetUsed += ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
                transactionalId: null,
                existingBatch.TopicPartition.Topic,
                existingBatch.EncodedSize);
        }

        object?[] args = new object?[]
        {
            CreateBatchReference(batch, capturedGeneration ?? batch.Generation),
            coalescedBatches,
            coalescedGenerations,
            coalescedCount,
            coalescedRequestBudgetUsed,
            coalescedPartitions,
            carryOver,
            fromCarryOver
        };

        s_coalesceBatchMethod.Invoke(sender, args);
        coalescedCount = (int)args[3]!;
    }

    [Test]
    public async Task ConnectionRouting_UsesDenseBrokerPartitionOrdinal()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(connectionsPerBroker: 3);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094 },
                new BrokerMetadata { NodeId = 3, Host = "broker-3", Port = 9095 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions = Enumerable.Range(0, 6)
                        .Select(partition => new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = partition,
                            LeaderId = (partition % 3) + 1,
                            LeaderEpoch = 1,
                            ReplicaNodes = [(partition % 3) + 1],
                            IsrNodes = [(partition % 3) + 1]
                        })
                        .ToArray()
                }
            ]
        });

        MethodInfo getConnection = typeof(BrokerSender).GetMethod(
            "GetConnectionForPartition",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        for (int brokerId = 1; brokerId <= 3; brokerId++)
        {
            var accumulator = new RecordAccumulator(options);
            BrokerSender sender = CreateSender(
                pool,
                options,
                accumulator,
                onAcknowledgement: (_, _, _, _, _) =>
                {
                },
                metadataManager,
                brokerId: brokerId);

            try
            {
                int firstPartition = brokerId - 1;
                int firstRoute = (int)getConnection.Invoke(
                    sender,
                    [new TopicPartition("test-topic", firstPartition)])!;
                int secondRoute = (int)getConnection.Invoke(
                    sender,
                    [new TopicPartition("test-topic", firstPartition + 3)])!;

                await Assert.That(firstRoute).IsEqualTo(0);
                await Assert.That(secondRoute).IsEqualTo(1)
                    .Because("partitions led by one broker need dense ordinals instead of raw partition modulo");
            }
            finally
            {
                await sender.DisposeAsync();
                await accumulator.DisposeAsync();
            }
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task MetadataRerank_PinsPartitionUntilPendingRequestCompletes(CancellationToken ct)
    {
        var response = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(responseQueue);
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            enableIdempotence: false,
            connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 2));
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 1);
        var acknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, ex) =>
            {
                if (ex is null)
                {
                    acknowledged.TrySetResult();
                }
            },
            metadataManager,
            logger: sendLogger);
        MethodInfo getConnection = typeof(BrokerSender).GetMethod(
            "GetConnectionForPartition",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        try
        {
            var topicPartition = new TopicPartition("test-topic", 3);
            sender.Enqueue(CreateTestBatch(vtPool, topicPartition.Topic, topicPartition.Partition));
            sendLogger.WaitForSend(0, ct);

            metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 1));
            typeof(BrokerSender).GetMethod(
                    "RefreshPartitionRouting",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, null);

            await Assert.That((int)getConnection.Invoke(sender, [topicPartition])!).IsEqualTo(0)
                .Because("metadata reranking must not move a partition with an in-flight request");

            response.SetResult(CreateSuccessResponse(topicPartition.Topic, topicPartition.Partition, baseOffset: 100));
            await acknowledged.Task.WaitAsync(ct);

            long deadline = Stopwatch.GetTimestamp() + (5 * Stopwatch.Frequency);
            while ((int)getConnection.Invoke(sender, [topicPartition])! != 1
                   && Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Delay(1, ct);
            }

            await Assert.That((int)getConnection.Invoke(sender, [topicPartition])!).IsEqualTo(1)
                .Because("partition should adopt its dense ordinal after the old request completes");
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse("test-topic", partition: 3, baseOffset: 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task MetadataRerank_OmittedInflightPartitionStaysFencedWhenItReturns(CancellationToken ct)
    {
        var response = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>([response]));
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false, connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 2));
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 1);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        }, metadataManager,
            logger: sendLogger);
        MethodInfo getConnection = typeof(BrokerSender).GetMethod(
            "GetConnectionForPartition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo refreshRouting = typeof(BrokerSender).GetMethod(
            "RefreshPartitionRouting", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var topicPartition = new TopicPartition("test-topic", 3);

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, topicPartition.Topic, topicPartition.Partition));
            sendLogger.WaitForSend(0, ct);

            metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 2, partitionThreeLeader: 2));
            refreshRouting.Invoke(sender, null);
            metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 1));
            refreshRouting.Invoke(sender, null);

            await Assert.That((int)getConnection.Invoke(sender, [topicPartition])!).IsEqualTo(0)
                .Because("a temporarily omitted in-flight partition must keep its old TCP stream");
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse(topicPartition.Topic, topicPartition.Partition, 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task MetadataRerank_RequestTimeoutClearsMigrationFence(CancellationToken ct)
    {
        var timedOutResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // Second scripted response: the wake batch enqueued below may dispatch a send after
        // the timeout sweep; script its response so the send is not an unscripted extra.
        var wakeResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([timedOutResponse, wakeResponse]);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(responseQueue);
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false,
            deliveryTimeoutMs: 1, requestTimeoutMs: 10_000, connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 2));
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 1);
        long testTimestamp = Stopwatch.GetTimestamp();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        }, metadataManager,
            logger: sendLogger,
            getTimestamp: () => Volatile.Read(ref testTimestamp));
        MethodInfo getConnection = typeof(BrokerSender).GetMethod(
            "GetConnectionForPartition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var topicPartition = new TopicPartition("test-topic", 3);
        ReadyBatch batch = CreateTestBatch(vtPool, topicPartition.Topic, topicPartition.Partition);

        try
        {
            sender.Enqueue(batch);
            sendLogger.WaitForSend(0, ct);
            await WaitForDiagAsync(batch, 'W', TimeSpan.FromSeconds(5), ct);
            metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 1));
            typeof(BrokerSender).GetMethod(
                    "RefreshPartitionRouting", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, null);

            MethodInfo getMigratingCount = typeof(BrokerSender).GetMethod(
                "GetMigratingPartitionCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int migratingCount = (int)getMigratingCount.Invoke(sender, null)!;
            await Assert.That(migratingCount).IsEqualTo(1);

            await Task.Delay(20, ct);
            Volatile.Write(
                ref testTimestamp,
                Stopwatch.GetTimestamp() + (20 * Stopwatch.Frequency));

            // Wake the send loop with an unrelated-topic batch so the loop's OWN iteration runs
            // the request-timeout sweep. Never invoke HandleTimedOutRequests reflectively from
            // the test thread: it is send-loop-owned, and a concurrent test-thread invocation
            // races the live loop's walk of the same pending-response list, double-returning its
            // pooled arrays into the process-wide ArrayPool. Later tests then rent the same
            // array for two in-flight requests and complete the wrong batch (#2187).
            sender.Enqueue(CreateTestBatch(vtPool, "wake-topic", partition: 0));

            await TestWait.UntilAsync(
                () => (int)getMigratingCount.Invoke(sender, null)! == 0,
                s_diagnosticWaitTimeout,
                () => "The send loop's request-timeout sweep did not clear the migration fence",
                ct,
                pollInterval: TimeSpan.FromMilliseconds(1));

            await Assert.That((int)getConnection.Invoke(sender, [topicPartition])!).IsEqualTo(1)
                .Because("timeout removal leaves no old request that can justify a migration fence");
        }
        finally
        {
            timedOutResponse.TrySetResult(CreateSuccessResponse(topicPartition.Topic, topicPartition.Partition, 100));
            wakeResponse.TrySetResult(CreateSuccessResponse("wake-topic", partition: 0, baseOffset: 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    public async Task MetadataRerank_FireAndForgetKeepsExistingPartitionRoute()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            enableIdempotence: false,
            connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 2));
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            metadataManager);
        MethodInfo getConnection = typeof(BrokerSender).GetMethod(
            "GetConnectionForPartition",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        try
        {
            var existingPartition = new TopicPartition("test-topic", 3);
            await Assert.That((int)getConnection.Invoke(sender, [existingPartition])!).IsEqualTo(0);

            metadataManager.Metadata.Update(CreateRoutingMetadata(partitionZeroLeader: 1));
            typeof(BrokerSender).GetMethod(
                    "RefreshPartitionRouting",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, null);

            await Assert.That((int)getConnection.Invoke(sender, [existingPartition])!).IsEqualTo(0)
                .Because("Acks.None has no acknowledgement boundary for cross-connection rerouting");
            await Assert.That((int)getConnection.Invoke(
                    sender,
                    [new TopicPartition("test-topic", 0)])!)
                .IsEqualTo(1)
                .Because("new partitions should still distribute across the configured width");
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    private static MetadataResponse CreateRoutingMetadata(
        int partitionZeroLeader,
        int partitionThreeLeader = 1)
    {
        return new()
        {
            Brokers =
        [
            new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094 }
        ],
            Topics =
        [
            new TopicMetadata
            {
                ErrorCode = ErrorCode.None,
                Name = "test-topic",
                Partitions =
                [
                    new PartitionMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        PartitionIndex = 0,
                        LeaderId = partitionZeroLeader,
                        LeaderEpoch = partitionZeroLeader == 1 ? 2 : 1,
                        ReplicaNodes = [partitionZeroLeader],
                        IsrNodes = [partitionZeroLeader]
                    },
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 3,
                            LeaderId = partitionThreeLeader,
                            LeaderEpoch = partitionThreeLeader == 1 ? 1 : 2,
                            ReplicaNodes = [partitionThreeLeader],
                            IsrNodes = [partitionThreeLeader]
                        }
                ]
            }
        ]
        };
    }

    private static ReadyBatch CreateMinimalBatch(string topic, int partition)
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

    [Test]
    // Complete mock responses inline so this ordering test does not depend on ThreadPool
    // availability to publish the sender wakeup. Wait synchronously for the dedicated sender
    // thread to acknowledge both responses so full-suite ThreadPool starvation cannot delay the
    // test continuation past its timeout.
    [Timeout(30_000)]
    public async Task NonIdempotentProducer_MultipleInFlight_PipelinesSamePartitionBatches(
        CancellationToken ct)
    {
        TaskCompletionSource<ProduceResponse>[] responses = Enumerable.Range(0, 2)
            .Select(_ => new TaskCompletionSource<ProduceResponse>())
            .ToArray();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(responses);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(responseQueue);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 2);
        var acknowledgedOffsets = new List<long>();
        using var allAcknowledged = new ManualResetEventSlim();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, offset, _, _, ex) =>
            {
                if (ex is not null)
                {
                    return;
                }

                lock (acknowledgedOffsets)
                {
                    acknowledgedOffsets.Add(offset);
                    if (acknowledgedOffsets.Count == 2)
                    {
                        allAcknowledged.Set();
                    }
                }
            },
            logger: sendLogger);

        try
        {
            ReadyBatch firstBatch = CreateTestBatch(vtPool, "test-topic", partition: 0);
            ReadyBatch? secondBatch = null;

            string Diagnose()
            {
                string acks;
                lock (acknowledgedOffsets)
                {
                    acks = string.Join(',', acknowledgedOffsets);
                }

                string captured;
                lock (connection.CapturedProduceRequests)
                {
                    captured = string.Join(" ; ", connection.CapturedProduceRequests.Select((c, i) =>
                        $"send{i}: {c.Info}refs=[{string.Join(',', c.RecordBatches.Select(rb =>
                            ReferenceEquals(rb, firstBatch.RecordBatch) ? "first"
                            : ReferenceEquals(rb, secondBatch?.RecordBatch) ? "second"
                            : "OTHER"))}]"));
                }

                return $"sends={sendLogger.SendCount}, afterWriteCalls={Volatile.Read(ref connection.SendPipelinedAfterWriteCalls)}, " +
                    $"queuedResponses={responseQueue.Count}, acks=[{acks}], " +
                    $"muted={accumulator.IsMuted(firstBatch.TopicPartition)}, " +
                    $"first={firstBatch.DiagTrace}/pooled={firstBatch.IsReturnedToPool}/gen={firstBatch.Generation}, " +
                    $"second={secondBatch?.DiagTrace}/pooled={secondBatch?.IsReturnedToPool}/gen={secondBatch?.Generation}, " +
                    $"{captured}\n  " +
                    sendLogger.DumpEvents();
            }

            sender.Enqueue(firstBatch);
            if (!sendLogger.TryWaitForSend(0, s_diagnosticWaitTimeout, ct))
            {
                throw new TimeoutException($"Send 1 never happened: {Diagnose()}");
            }

            await Assert.That(accumulator.IsMuted(firstBatch.TopicPartition)).IsFalse();

            secondBatch = CreateTestBatch(vtPool, "test-topic", partition: 0);
            sender.Enqueue(secondBatch);

            if (!sendLogger.TryWaitForSend(1, s_diagnosticWaitTimeout, ct))
            {
                throw new TimeoutException($"Send 2 never happened: {Diagnose()}");
            }

            await Assert.That(sendLogger.SendCount).IsEqualTo(2);

            responses[0].SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 100));
            responses[1].SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 101));

            if (!allAcknowledged.Wait(s_diagnosticWaitTimeout, ct))
            {
                throw new TimeoutException($"Acknowledgements never arrived: {Diagnose()}");
            }

            await Assert.That(acknowledgedOffsets).IsEquivalentTo([100L, 101L]);
        }
        finally
        {
            responses[0].TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 100));
            responses[1].TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 101));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task NonIdempotentProducer_ScaleUp_PinsPartitionUntilPendingRequestCompletes(
        CancellationToken ct)
    {
        var response = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        using var sendLogger = new PipelinedSendLogger(expectedSends: 1);
        var acknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, ex) =>
            {
                if (ex is null)
                {
                    acknowledged.TrySetResult();
                }
            },
            logger: sendLogger);

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", partition: 1));
            sendLogger.WaitForSend(0, ct);

            var otherTopicPartition = new TopicPartition("other-topic", 1);
            var knownPartitions = (HashSet<TopicPartition>)typeof(BrokerSender).GetField(
                "_knownPartitions",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
            knownPartitions.Add(otherTopicPartition);

            typeof(BrokerSender).GetMethod(
                "ApplyScaleUp",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [2, true]);

            MethodInfo getConnection = typeof(BrokerSender).GetMethod(
                "GetConnectionForPartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var topicPartition = new TopicPartition("test-topic", 1);
            int routeWhilePending = (int)getConnection.Invoke(sender, [topicPartition])!;
            int otherTopicRoute = (int)getConnection.Invoke(sender, [otherTopicPartition])!;

            await Assert.That(routeWhilePending).IsEqualTo(0)
                .Because("scale-up must not move a non-idempotent partition before its old request is acknowledged");
            await Assert.That(otherTopicRoute).IsEqualTo(1)
                .Because("same-numbered partitions on other topics must not inherit the migration fence");

            response.SetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 100));
            await acknowledged.Task.WaitAsync(ct);

            long deadline = Stopwatch.GetTimestamp() + (5 * Stopwatch.Frequency);
            while ((int)getConnection.Invoke(sender, [topicPartition])! != 1
                   && Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Delay(1, ct);
            }

            await Assert.That((int)getConnection.Invoke(sender, [topicPartition])!).IsEqualTo(1)
                .Because("partition should migrate after its old request is acknowledged");
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 100));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    public async Task NonIdempotentFireAndForget_DisablesAdaptiveConnectionRemapping()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            maxInFlight: 2,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            bool adaptiveScalingEnabled = (bool)typeof(BrokerSender).GetField(
                "_adaptiveScalingEnabled",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;

            await Assert.That(adaptiveScalingEnabled).IsFalse()
                .Because("Acks.None has no broker acknowledgement that makes cross-connection remapping safe");
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task NonIdempotentFireAndForget_SerializesSamePartitionWrites(
        CancellationToken ct)
    {
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            maxInFlight: 2,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        int acknowledgedCount = 0;
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender? sender = null;
        ReadyBatch secondBatch = CreateTestBatch(vtPool, "test-topic", partition: 0);
        int sendCount = 0;

        connection.SendProduceFireAndForgetWithCallerTimeout = () =>
        {
            int current = Interlocked.Increment(ref sendCount);
            if (current == 1)
            {
                sender!.Enqueue(secondBatch);
                return new ValueTask(firstWrite.Task);
            }

            secondWriteStarted.TrySetResult();
            return new ValueTask(secondWrite.Task);
        };

        sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, ex) =>
            {
                if (ex is null && Interlocked.Increment(ref acknowledgedCount) == 2)
                {
                    allAcknowledged.TrySetResult();
                }
            });

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", partition: 0));

            await WaitForDiagAsync(secondBatch, 'O', TimeSpan.FromSeconds(5), ct);
            await Assert.That(secondWriteStarted.Task.IsCompleted).IsFalse();

            firstWrite.SetResult();
            await secondWriteStarted.Task.WaitAsync(ct);
            secondWrite.SetResult();
            await allAcknowledged.Task.WaitAsync(ct);
        }
        finally
        {
            firstWrite.TrySetResult();
            secondWrite.TrySetResult();
            if (sender is not null)
            {
                await sender.DisposeAsync();
            }

            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    public async Task CoalesceBatch_WhenFull_CarriesOverNormalBatch()
    {
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            ReadyBatch firstBatch = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch overflowBatch = CreateTestBatch(vtPool, "test-topic", 1);
            ReadyBatch[] coalescedBatches = new[] { firstBatch };
            int[] coalescedGenerations = new[] { firstBatch.Generation };
            int coalescedCount = 1;
            var coalescedPartitions = new HashSet<TopicPartition> { firstBatch.TopicPartition };
            object carryOver = CreateCarryOver();

            InvokeCoalesceBatch(
                sender,
                overflowBatch,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver);

            await Assert.That(coalescedCount).IsEqualTo(1);
            await Assert.That(coalescedBatches[0]).IsSameReferenceAs(firstBatch);
            await Assert.That(GetCarryOverCount(carryOver)).IsEqualTo(1);
            await Assert.That(coalescedPartitions.Contains(overflowBatch.TopicPartition)).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    public async Task CoalesceBatch_BackoffReadyPrefix_StaysAheadOfUnreadySuffix()
    {
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            ReadyBatch olderRetry = CreateTestBatch(sourcePool, "test-topic", partition: 0);
            ReadyBatch unreadySplit = CreateTestBatch(
                sourcePool,
                "test-topic",
                partition: 0,
                markPreSerialized: false);
            olderRetry.IsRetry = true;
            olderRetry.RetryNotBefore = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            unreadySplit.IsRetry = true;

            var carryOver = new BrokerSender.PartitionCarryOver();
            carryOver.AddAfterRetries(new BrokerSender.BatchReference(olderRetry, olderRetry.Generation));
            carryOver.AddAfterRetries(new BrokerSender.BatchReference(unreadySplit, unreadySplit.Generation));
            var drained = new List<BrokerSender.BatchReference>();
            carryOver.DrainTo(drained);
            var coalescedBatches = new ReadyBatch[4];
            int[] coalescedGenerations = new int[4];
            int coalescedCount = 0;
            var coalescedPartitions = new HashSet<TopicPartition>();

            InvokeCoalesceBatch(
                sender,
                olderRetry,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver,
                fromCarryOver: true);

            unreadySplit.MarkPreSerialized();
            drained.Clear();
            carryOver.DrainTo(drained);

            await Assert.That(coalescedCount).IsEqualTo(0);
            await Assert.That(drained).Count().IsEqualTo(2);
            await Assert.That(ReferenceEquals(drained[0].Batch, olderRetry)).IsTrue();
            await Assert.That(ReferenceEquals(drained[1].Batch, unreadySplit)).IsTrue();

            // Repeated all-ready drain/requeue cycles must reset the prefix insertion cursor.
            carryOver.Add(new BrokerSender.BatchReference(olderRetry, olderRetry.Generation));
            for (int i = 0; i < 2; i++)
            {
                drained.Clear();
                carryOver.DrainTo(drained);
                await Assert.That(drained).Count().IsEqualTo(1);
                InvokeCoalesceBatch(
                    sender,
                    drained[0].Batch,
                    coalescedBatches,
                    coalescedGenerations,
                    ref coalescedCount,
                    coalescedPartitions,
                    carryOver,
                    fromCarryOver: true);
            }

            await Assert.That(carryOver.Count).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await sourcePool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CoalesceBatch_OverBudgetHead_BlocksOnlyItsPartition(bool fromCarryOver)
    {
        const string Topic = "test-topic";
        int small = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(null, Topic, 100);
        ProducerOptions options = CreateOptions(maxRequestSize: 2 * small, connectionsPerBroker: 3);
        await using var accumulator = new RecordAccumulator(options);
        await using BrokerSender sender = CreateSender(Substitute.For<IConnectionPool>(), options, accumulator, static (_, _, _, _, _) =>
        {
        });
        var batches = new ReadyBatch[4];
        int[] generations = new int[4];
        int count = 0;
        var partitions = new HashSet<TopicPartition>();
        var carry = new BrokerSender.PartitionCarryOver();
        ReadyBatch first = CreateMinimalBatch(Topic, 0);
        ReadyBatch head = CreateMinimalBatch(Topic, 1);
        head.SetEncodedSize(150);
        ReadyBatch tail = CreateMinimalBatch(Topic, 1);
        ReadyBatch sibling = CreateMinimalBatch(Topic, 2);

        // The remaining space fits the tail or the sibling. The head fits only a fresh request.
        InvokeCoalesceBatch(sender, first, batches, generations, ref count, partitions, carry);
        InvokeCoalesceBatch(sender, head, batches, generations, ref count, partitions, carry, fromCarryOver: fromCarryOver);
        InvokeCoalesceBatch(sender, tail, batches, generations, ref count, partitions, carry);
        InvokeCoalesceBatch(sender, sibling, batches, generations, ref count, partitions, carry);

        await Assert.That(count).IsEqualTo(2);
        await Assert.That(batches[1]).IsSameReferenceAs(sibling);
        await Assert.That(carry.Count).IsEqualTo(2);
        List<BrokerSender.BatchReference> queued = carry.Partitions[head.TopicPartition];
        await Assert.That(queued[0].Batch).IsSameReferenceAs(head);
        await Assert.That(queued[1].Batch).IsSameReferenceAs(tail);
    }

    [Test]
    public async Task CoalesceBatch_SeparateDrainPasses_RespectsMaxRequestSizeBudget()
    {
        const string Topic = "test-topic";
        const int EncodedBatchSize = 100;
        int maxRequestSize = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            Topic,
            EncodedBatchSize);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions(maxRequestSize: maxRequestSize);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            ReadyBatch firstBatch = CreateMinimalBatch(Topic, partition: 0);
            ReadyBatch secondBatch = CreateMinimalBatch(Topic, partition: 1);
            var coalescedBatches = new ReadyBatch[4];
            int[] coalescedGenerations = new int[4];
            int coalescedCount = 0;
            var coalescedPartitions = new HashSet<TopicPartition>();
            object carryOver = CreateCarryOver();

            // Simulate batches arriving from separate accumulator drain passes. Each batch
            // exactly fills MaxRequestSize after ProduceRequest framing, so only one can be sent.
            InvokeCoalesceBatch(
                sender,
                firstBatch,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver);
            InvokeCoalesceBatch(
                sender,
                secondBatch,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver);

            await Assert.That(firstBatch.EncodedSize).IsEqualTo(EncodedBatchSize);
            await Assert.That(maxRequestSize).IsGreaterThan(EncodedBatchSize);
            await Assert.That(coalescedCount).IsEqualTo(1);
            await Assert.That(coalescedBatches[0]).IsSameReferenceAs(firstBatch);
            await Assert.That(GetCarryOverCount(carryOver)).IsEqualTo(1);
            await Assert.That(coalescedPartitions.Contains(secondBatch.TopicPartition)).IsTrue();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task CoalesceBatch_StaleGenerationSkipsReRentedBatch()
    {
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            ReadyBatch batch = CreateMinimalBatch("old-topic", 0);
            int staleGeneration = batch.Generation;
            Interlocked.Exchange(ref batch._returnedToPool, 1);
            batch.Initialize(
                new TopicPartition("new-topic", 1),
                new RecordBatch { Records = Array.Empty<Record>() },
                completionSourcesArray: null,
                completionSourcesCount: 0,
                recordCount: 0,
                dataSize: 100);

            var coalescedBatches = new ReadyBatch[4];
            int[] coalescedGenerations = new int[4];
            int coalescedCount = 0;
            var coalescedPartitions = new HashSet<TopicPartition>();
            object carryOver = CreateCarryOver();

            InvokeCoalesceBatch(
                sender,
                batch,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver,
                staleGeneration);

            await Assert.That(coalescedCount).IsEqualTo(0);
            await Assert.That(GetCarryOverCount(carryOver)).IsEqualTo(0);
            await Assert.That(coalescedPartitions.Contains(batch.TopicPartition)).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task CoalesceBatch_WhenFull_CarriesOverRetryBatchWithoutClearingRetryState()
    {
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            ReadyBatch firstBatch = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch overflowBatch = CreateTestBatch(vtPool, "test-topic", 1);
            overflowBatch.IsRetry = true;

            ReadyBatch[] coalescedBatches = new[] { firstBatch };
            int[] coalescedGenerations = new[] { firstBatch.Generation };
            int coalescedCount = 1;
            var coalescedPartitions = new HashSet<TopicPartition> { firstBatch.TopicPartition };
            object carryOver = CreateCarryOver();

            InvokeCoalesceBatch(
                sender,
                overflowBatch,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                coalescedPartitions,
                carryOver);

            await Assert.That(coalescedCount).IsEqualTo(1);
            await Assert.That(coalescedBatches[0]).IsSameReferenceAs(firstBatch);
            await Assert.That(GetCarryOverCount(carryOver)).IsEqualTo(1);
            await Assert.That(overflowBatch.IsRetry).IsTrue();
            await Assert.That(coalescedPartitions.Contains(overflowBatch.TopicPartition)).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task RetriableError_WithInlineLeader_ReroutesWithoutRetryBackoff(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs);

        var requestSent = new TaskCompletionSource();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () => requestSent.TrySetResult());
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(retryBackoffMs: 10_000, retryBackoffMaxMs: 10_000);
        var accumulator = new RecordAccumulator(options);
        var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var rerouted = new TaskCompletionSource<ReadyBatch>();

        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = 5,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        });

        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            metadataManager,
            rerouteBatch: (batch, _) => rerouted.TrySetResult(batch));

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            await requestSent.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcs.SetResult(CreateInlineLeaderErrorResponse("test-topic", 0, leaderId: 2, leaderEpoch: 6));

            ReadyBatch reroutedBatch = await rerouted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            BrokerNode? leader = metadataManager.Metadata.GetPartitionLeader("test-topic", 0);

            await Assert.That(reroutedBatch).IsSameReferenceAs(batch);
            await Assert.That(leader).IsNotNull();
            await Assert.That(leader!.NodeId).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await metadataManager.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(100, false)]
    [Arguments(2, true)]
    [Timeout(60_000)]
    public async Task RetriableError_WithInlineLeader_ReroutesQueuedBatchesBeforeUnmuting(
        int batchCount, bool deferBarrier, CancellationToken ct)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var requestSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>([response]),
            onSend: () => requestSent.TrySetResult());
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(enableIdempotence: false);
        await using var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = 5,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        });
        int totalBatches = batchCount + (deferBarrier ? 1 : 0);
        var batches = Enumerable.Range(0, totalBatches).Select(_ => CreateTestBatch(vtPool, "test-topic", 0)).ToList();
        var rerouted = new List<ReadyBatch>();
        var mutedDuringReroute = new List<bool>();
        var handoffComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierRequested = new TaskCompletionSource<BrokerSender>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iterationGate = new TwoIterationGateLogger();
        iterationGate.ReleaseSecond();
        await using BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            metadataManager, rerouteBatch: (batch, _) =>
            {
                rerouted.Add(batch);
                mutedDuringReroute.Add(accumulator.IsMuted(batch.TopicPartition));
                if (rerouted.Count == totalBatches)
                {
                    handoffComplete.TrySetResult();
                }
            }, logger: iterationGate,
            requestRerouteBarrier: deferBarrier ? source => barrierRequested.TrySetResult(source) : null);

        try
        {
            await iterationGate.FirstIteration.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
            sender.EnqueueBulk(batches.GetRange(0, batchCount));
            iterationGate.ReleaseFirst();
            await requestSent.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
            // The first coalesce pass must carry over its same-partition successor before sending.
            await WaitForDiagAsync(batches[1], 'O', s_diagnosticWaitTimeout, ct);
            response.SetResult(CreateInlineLeaderErrorResponse("test-topic", 0, leaderId: 2, leaderEpoch: 6));
            if (deferBarrier)
            {
                BrokerSender source = await barrierRequested.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
                // Model an accumulator drain already in progress when the retry reroutes.
                // Its last batch must publish before the producer acknowledges the barrier.
                sender.Enqueue(batches[^1]);
                source.PublishRerouteBarrier();
            }

            await handoffComplete.Task.WaitAsync(s_diagnosticWaitTimeout, ct);

            await Assert.That(rerouted).Count().IsEqualTo(totalBatches);
            for (int i = 0; i < totalBatches; i++)
            {
                await Assert.That(rerouted[i]).IsSameReferenceAs(batches[i]);
                await Assert.That(mutedDuringReroute[i]).IsTrue();
            }

            await Assert.That(connection.CapturedProduceRequestCount).IsEqualTo(1);
            await TestWait.UntilAsync(() => !accumulator.IsMuted(batches[0].TopicPartition),
                s_diagnosticWaitTimeout, () => "Partition stayed muted after reroute handoff", ct);
        }
        finally
        {
            iterationGate.ReleaseFirst();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task LeaderHandoff_SourceUnmutesDuringDestinationCoalesce_PreservesForwardedOrder(CancellationToken ct)
    {
        TaskCompletionSource<ProduceResponse>[] responses = Enumerable.Range(0, 2).Select(index =>
        {
            var response = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            response.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: index));
            return response;
        }).ToArray();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>(responses));
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(enableIdempotence: false);
        await using var accumulator = new RecordAccumulator(options);
        await using var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch first = CreateTestBatch(vtPool, "test-topic", 0, messageCount: 1);
        ReadyBatch second = CreateTestBatch(vtPool, "test-topic", 0, messageCount: 2);
        TopicPartition topicPartition = first.TopicPartition;
        accumulator.MutePartition(topicPartition);
        int muteReleased = 0;
        var iterationGate = new TwoIterationGateLogger(onPartitionMuted: () =>
        {
            // Model the source finishing its barrier after the destination observes A's
            // mute, but before the destination examines B in the same coalesce pass.
            if (Interlocked.Exchange(ref muteReleased, 1) == 0)
            {
                accumulator.UnmutePartition(topicPartition);
            }
        });
        iterationGate.ReleaseSecond();
        var acknowledgedCounts = new List<int>();
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BrokerSender destination = CreateSender(pool, options, accumulator, (_, _, _, count, exception) =>
        {
            if (exception is not null)
            {
                allAcknowledged.TrySetException(exception);
                return;
            }

            acknowledgedCounts.Add(count);
            if (acknowledgedCounts.Count == 2)
            {
                allAcknowledged.TrySetResult();
            }
        }, brokerId: 2, logger: iterationGate);

        try
        {
            await iterationGate.FirstIteration.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
            // Rerouting clears IsRetry before publishing to the actual destination sender.
            destination.EnqueueBulk([first, second]);
            iterationGate.ReleaseFirst();
            await allAcknowledged.Task.WaitAsync(s_diagnosticWaitTimeout, ct);

            await Assert.That(Volatile.Read(ref muteReleased)).IsEqualTo(1);
            await Assert.That(acknowledgedCounts).Count().IsEqualTo(2);
            await Assert.That(acknowledgedCounts[0]).IsEqualTo(1);
            await Assert.That(acknowledgedCounts[1]).IsEqualTo(2);
        }
        finally
        {
            iterationGate.ReleaseFirst();
        }
    }

    /// <summary>
    /// Core muting test: a retriable error on partition 0 should mute it, blocking
    /// subsequent normal batches for partition 0 until the retry succeeds.
    ///
    /// Flow: batch A (p0) → replica availability error → p0 muted → batch B (p0) enqueued
    /// but blocked → A retry succeeds → p0 unmuted → B proceeds.
    ///
    /// Verifies: batch A acknowledged before batch B (ordering preserved).
    /// </summary>
    [Test]
    [Arguments(ErrorCode.NotEnoughReplicas)]
    [Arguments(ErrorCode.NotEnoughReplicasAfterAppend)]
    [Timeout(60_000)]
    public async Task ReplicaAvailabilityError_MutesPartition_BlocksNormalBatchUntilRetrySucceeds(
        ErrorCode errorCode,
        CancellationToken ct)
    {
        // Send 1: batch A (p0) → retriable error
        // Send 2: batch A retry (p0) → success (batch B is blocked, not coalesced)
        // Send 3: batch B (p0) → success (unmuted after retry)
        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var tcs3 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);
        responseQueue.Enqueue(tcs3);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackOrder = new List<(int partition, long offset)>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackOrder)
                {
                    ackOrder.Add((tp.Partition, offset));
                    if (ackOrder.Count >= 2)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            // Enqueue batch A (p0)
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchA);

            // Wait for send 1
            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Return retriable error → triggers HandleRetriableBatch → mutes p0
            tcs1.SetResult(CreateRetriableErrorResponse("test-topic", 0, errorCode));

            // Wait for send 2 (retry of batch A) — do this BEFORE enqueuing B to ensure
            // the send loop has processed the retriable error and started the retry.
            // On slow CI runners, enqueuing B before the retry is processed can cause the
            // send loop to enter extra poll cycles (100ms each) while B sits muted in
            // carry-over, accumulating latency.
            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Now enqueue batch B (p0) — retry already in flight, p0 is muted by _muteOnSend
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchB);

            // Complete retry → FinalizeCoalescedRetries unmutes p0
            tcs2.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));

            // Wait for send 3 (batch B, now that p0 is unmuted)
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Complete batch B
            tcs3.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 101));

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Verify ordering: A acknowledged before B
            await Assert.That(ackOrder).Count().IsEqualTo(2);
            await Assert.That(ackOrder[0].offset).IsEqualTo(100); // batch A
            await Assert.That(ackOrder[1].offset).IsEqualTo(101); // batch B
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(3);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Partition independence test: a retriable error on partition 0 should NOT
    /// block batches for partition 1.
    ///
    /// Flow: batch A (p0) + batch B (p1) coalesced → p0 gets retriable error,
    /// p1 succeeds → batch C (p1) proceeds immediately, batch D (p0) blocked.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task RetriableError_OnOnePartition_DoesNotBlockOtherPartitions(CancellationToken ct)
    {
        int sendCount = 0;
        int[] partitionAttempts = new int[2];
        var firstSend = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var p0OnlyRetryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var p1FollowupStarted = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var p1FollowupResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection { CaptureProduceRequests = true };
        connection.SendProducePipelinedAfterWrite = () =>
        {
            int send = Interlocked.Increment(ref sendCount);
            IReadOnlyList<(string Name, Guid TopicId, int Partition)> requestedTopics;
            lock (connection.CapturedProduceRequests)
            {
                requestedTopics = connection.CapturedProduceRequests[^1].Topics;
            }

            var partitions = new List<(int partition, ErrorCode errorCode, long baseOffset)>(
                requestedTopics.Count);
            bool includesPartitionOne = false;
            for (int i = 0; i < requestedTopics.Count; i++)
            {
                int partition = requestedTopics[i].Partition;
                includesPartitionOne |= partition == 1;
                int attempt = Interlocked.Increment(ref partitionAttempts[partition]);
                partitions.Add(partition switch
                {
                    0 when attempt == 1 => (partition, ErrorCode.NotLeaderOrFollower, -1),
                    0 => (partition, ErrorCode.None, 100),
                    _ => (partition, ErrorCode.None, 199 + attempt)
                });
            }

            ProduceResponse response = CreateMultiPartitionResponse("test-topic", partitions.ToArray());
            if (send == 1)
            {
                firstSend.TrySetResult(response);
                return new ValueTask<Task<ProduceResponse>>(firstResponse.Task);
            }

            if (includesPartitionOne)
            {
                p1FollowupStarted.TrySetResult(response);
                return new ValueTask<Task<ProduceResponse>>(p1FollowupResponse.Task);
            }

            p0OnlyRetryStarted.TrySetResult();
            return new ValueTask<Task<ProduceResponse>>(Task.FromResult(response));
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            retryBackoffMs: int.MaxValue,
            retryBackoffMaxMs: int.MaxValue);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackPartitions = new List<(int partition, long offset)>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
        ReadyBatch? firstWaveSibling = CreateTestBatch(vtPool, "test-topic", 1);
        BrokerSender? sender = null;
        sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackPartitions)
                {
                    ackPartitions.Add((tp.Partition, offset));
                    // batch B (p1) + batch A retry (p0) + batch C (p1) = 3 acks
                    if (ackPartitions.Count >= 3)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        }, onWaveCoalesceStarted: () =>
        {
            // The send loop reads the channel once after this callback, before it checks the
            // coalescing deadline. Enqueueing B here always joins it to A's request; two
            // enqueues from the test thread can be split by preemption. C's wave also gets here.
            if (Interlocked.Exchange(ref firstWaveSibling, null) is { } batchB)
            {
                sender!.Enqueue(batchB);
            }
        });
        var mutedPartitions =
            (ConcurrentDictionary<TopicPartition, byte>)s_mutedPartitionsField.GetValue(sender)!;
        var partitionZero = new TopicPartition("test-topic", 0);

        try
        {
            SeedKnownPartitions(
                sender,
                new TopicPartition("test-topic", 0),
                new TopicPartition("test-topic", 1));

            sender.Enqueue(batchA);

            ProduceResponse firstResponsePayload = await firstSend.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            IReadOnlyList<(string Name, Guid TopicId, int Partition)> firstRequest;
            lock (connection.CapturedProduceRequests)
            {
                firstRequest = connection.CapturedProduceRequests[0].Topics;
            }

            await Assert.That(firstRequest.Select(static topic => topic.Partition))
                .IsEquivalentTo([0, 1]);

            firstResponse.SetResult(firstResponsePayload);

            // Observe p0's mute before making C visible. This prevents C from dispatching
            // against the still-in-flight first request and bypassing the state under test.
            await Assert.That(() => mutedPartitions.ContainsKey(partitionZero))
                .Eventually(isMuted => isMuted.IsTrue(), s_diagnosticWaitTimeout);
            await Assert.That(Volatile.Read(ref partitionAttempts[0])).IsEqualTo(1);

            ReadyBatch batchC = CreateTestBatch(vtPool, "test-topic", 1);
            sender.Enqueue(batchC);

            // p0 has a practically-unbounded retry backoff. C must dispatch while p0 cannot
            // become retry-ready, proving p0's mute does not stall p1.
            ProduceResponse p1FollowupPayload = await p1FollowupStarted.Task
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await Assert.That(p0OnlyRetryStarted.Task.IsCompleted).IsFalse();
            await Assert.That(Volatile.Read(ref partitionAttempts[0])).IsEqualTo(1);

            batchA.RetryNotBefore = 0;
            p1FollowupResponse.SetResult(p1FollowupPayload);

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // p1 succeeds on the first response; both the p0 retry and p1 C then complete.
            await Assert.That(ackPartitions).Count().IsEqualTo(3);
            await Assert.That(ackPartitions[0]).IsEqualTo((1, 200L));
            var remaining = ackPartitions.Skip(1).OrderBy(a => a.partition).ToList();
            await Assert.That(remaining[0]).IsEqualTo((0, 100L));
            await Assert.That(remaining[1]).IsEqualTo((1, 201L));
            await Assert.That(partitionAttempts).IsEquivalentTo([2, 2]);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(3);
        }
        finally
        {
            firstResponse.TrySetCanceled(CancellationToken.None);
            p1FollowupStarted.TrySetCanceled(CancellationToken.None);
            p1FollowupResponse.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Multiple partitions muted independently: retriable errors on p0 and p1
    /// should mute both, but p2 should still proceed.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task MultiplePartitionsMuted_IndependentlyBlocked_OtherPartitionsProceed(CancellationToken ct)
    {
        int sendCount = 0;
        int[] partitionAttempts = new int[3];
        var connection = new TestKafkaConnection { CaptureProduceRequests = true };
        connection.SendProducePipelinedAfterWrite = () =>
        {
            Interlocked.Increment(ref sendCount);

            IReadOnlyList<(string Name, Guid TopicId, int Partition)> requestedTopics;
            lock (connection.CapturedProduceRequests)
            {
                requestedTopics = connection.CapturedProduceRequests[^1].Topics;
            }

            var partitions = new List<(int partition, ErrorCode errorCode, long baseOffset)>(
                requestedTopics.Count);
            foreach ((string Name, Guid TopicId, int Partition) requestedTopic in requestedTopics)
            {
                int partition = requestedTopic.Partition;
                int attempt = Interlocked.Increment(ref partitionAttempts[partition]);
                ErrorCode errorCode = partition < 2 && attempt == 1
                    ? ErrorCode.NotLeaderOrFollower
                    : ErrorCode.None;
                partitions.Add((partition, errorCode, (partition + 1) * 100L));
            }

            return new ValueTask<Task<ProduceResponse>>(Task.FromResult(
                CreateMultiPartitionResponse("test-topic", partitions.ToArray())));
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var connectionAvailable = new TaskCompletionSource<IKafkaConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<IKafkaConnection>(connectionAvailable.Task));
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackPartitions = new List<(int partition, long offset)>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackPartitions)
                {
                    ackPartitions.Add((tp.Partition, offset));
                    if (ackPartitions.Count >= 3)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 1);
            ReadyBatch batchC = CreateTestBatch(vtPool, "test-topic", 2);
            sender.Enqueue(batchA);
            sender.Enqueue(batchB);
            sender.Enqueue(batchC);
            connectionAvailable.SetResult(connection);

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            await Assert.That(ackPartitions).IsEquivalentTo([
                (0, 100L),
                (1, 200L),
                (2, 300L),
            ]);
            await Assert.That(partitionAttempts).IsEquivalentTo([2, 2, 1]);
            await Assert.That(Volatile.Read(ref sendCount)).IsBetween(2, 5);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Connection failure (faulted response) triggers retry with muting, just like
    /// a retriable error code. Verifies that IOException-style failures also mute
    /// the partition and preserve ordering.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task FaultedConnection_MutesPartition_RetryPreservesOrdering(CancellationToken ct)
    {
        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var tcs3 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);
        responseQueue.Enqueue(tcs3);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackOffsets = new List<long>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackOffsets)
                {
                    ackOffsets.Add(offset);
                    if (ackOffsets.Count >= 2)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchA);
            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Connection fault → HandleRetriableBatch with NetworkException → mutes p0
            tcs1.SetException(new IOException("Connection reset by peer"));

            // Enqueue B (p0) — should be blocked
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchB);

            // Retry of A
            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcs2.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 10));

            // B proceeds
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcs3.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 11));

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            await Assert.That(ackOffsets[0]).IsEqualTo(10); // A retry
            await Assert.That(ackOffsets[1]).IsEqualTo(11); // B
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(3);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// A response that times out is retried, so the sender reports it at Warning rather than
    /// Error: the caller's delivery still succeeds and no error-level entry is written.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task TimedOutResponse_IsRetried_LogsWarningNotError(CancellationToken ct)
    {
        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var logger = new CapturingLogger();

        var acknowledgement = new TaskCompletionSource<(long Offset, Exception? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        BrokerSender sender = CreateSender(pool, options, accumulator,
            (_, offset, _, _, ex) => acknowledgement.TrySetResult((offset, ex)),
            logger: logger);

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 0));
            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            tcs1.SetException(new TimeoutException(
                "Request Produce (correlation 1) timed out after 30s waiting for response from broker:9092"));

            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcs2.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));

            (long offset, Exception? error) = await acknowledgement.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            await Assert.That(error).IsNull();
            await Assert.That(offset).IsEqualTo(42);
            await Assert.That(logger.Messages.Any(m =>
                m.Level == LogLevel.Warning && m.Message.Contains("retrying affected batches"))).IsTrue();
            await Assert.That(logger.Messages.Any(m => m.Level >= LogLevel.Error)).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Multiple consecutive retriable errors: the partition stays muted through
    /// successive retries, and the normal batch only proceeds after final success.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task MultipleConsecutiveRetries_PartitionStaysMuted_NormalBatchWaits(CancellationToken ct)
    {
        // Send 1: A (p0) → error
        // Send 2: A retry 1 → error again
        // Send 3: A retry 2 → success
        // Send 4: B (p0) → success (finally unmuted)
        var tcsList = new List<TaskCompletionSource<ProduceResponse>>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        for (int i = 0; i < 4; i++)
        {
            var tcs = new TaskCompletionSource<ProduceResponse>();
            tcsList.Add(tcs);
            responseQueue.Enqueue(tcs);
        }

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource()).ToArray();

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackOffsets = new List<long>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackOffsets)
                {
                    ackOffsets.Add(offset);
                    if (ackOffsets.Count >= 2)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchA);
            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // First error
            tcsList[0].SetResult(CreateRetriableErrorResponse("test-topic", 0));

            // Enqueue B while A is retrying
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchB);

            // Retry 1 → error again
            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcsList[1].SetResult(CreateRetriableErrorResponse("test-topic", 0));

            // Retry 2 → success
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcsList[2].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 70));

            // B proceeds
            await sendSignals[3].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            tcsList[3].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 71));

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            await Assert.That(ackOffsets[0]).IsEqualTo(70);
            await Assert.That(ackOffsets[1]).IsEqualTo(71);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(4);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// With maxInFlight=1, a retriable error on one partition in a coalesced request
    /// should not prevent the next request from including batches for unmuted partitions.
    /// The muted partition's normal batches are held back while other partitions proceed.
    ///
    /// Flow: A(p0)+B(p1) coalesced → p0 error, p1 success → enqueue C(p1) →
    /// next send includes A retry(p0) + C(p1) coalesced → both succeed.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task MutedPartitionHeldBack_UnmutedPartitionProceed(CancellationToken ct)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        firstResponse.SetResult(CreateMultiPartitionResponse("test-topic",
            (0, ErrorCode.NotLeaderOrFollower, -1),
            (1, ErrorCode.None, 200)));
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        secondResponse.SetResult(CreateMultiPartitionResponse("test-topic",
            (0, ErrorCode.None, 100),
            (1, ErrorCode.None, 201)));

        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]));
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackList = new List<(int partition, long offset)>();
        // The final acknowledgement runs on the sender thread. Do not resume the test
        // inline there: its finally block disposes and joins that same sender loop.
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var iterationGate = new TwoIterationGateLogger();
        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackList)
                {
                    ackList.Add((tp.Partition, offset));
                    if (ackList.Count >= 3)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        }, logger: iterationGate);

        try
        {
            // Publish both partitions before the first iteration can drain either one.
            await iterationGate.FirstIteration.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 1);
            sender.EnqueueBulk([batchA, batchB]);
            iterationGate.ReleaseFirst();

            // The loop polls the completed first response before coalescing this
            // iteration. Queue C now so it can travel with the partition 0 retry.
            await iterationGate.SecondIteration.Task.WaitAsync(s_diagnosticWaitTimeout, ct);
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 1));
            iterationGate.ReleaseSecond();

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // p1 from send 1 must be first ack
            await Assert.That(ackList[0]).IsEqualTo((1, 200L));
            // Remaining: A retry (p0) and C (p1) from send 2
            var remaining = ackList.Skip(1).OrderBy(a => a.partition).ToList();
            await Assert.That(remaining[0]).IsEqualTo((0, 100L));
            await Assert.That(remaining[1]).IsEqualTo((1, 201L));
            await Assert.That(connection.CapturedProduceRequestCount).IsEqualTo(2);
        }
        finally
        {
            iterationGate.ReleaseFirst();
            iterationGate.ReleaseSecond();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Verifies the actual unexpected-exit cleanup path publishes its partition barrier,
    /// preserves survivor FIFO, and reroutes a newer batch rejected by the dead sender
    /// behind both survivors.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task UnexpectedLoopExit_AfterRetiredSenderDisposal_RedeliveryPreemptsRejectedNewerBatch(CancellationToken ct)
    {
        TaskCompletionSource<ProduceResponse>[] responses = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<ProduceResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(responses);
        TaskCompletionSource[] sendSignals = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            if (index < sendSignals.Length)
            {
                sendSignals[index].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledgedMessageCounts = new List<int>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender replacement = CreateSender(pool, options, accumulator, (tp, _, _, count, ex) =>
        {
            if (tp.Partition != 0 || ex is not null)
            {
                return;
            }

            lock (acknowledgedMessageCounts)
            {
                acknowledgedMessageCounts.Add(count);
                if (acknowledgedMessageCounts.Count == 3)
                {
                    allAcknowledged.TrySetResult();
                }
            }
        });
        var crashLogger = new ThrowOnArmedIterationLogger();
        BrokerSender exited = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            rerouteBatch: replacement.Enqueue,
            logger: crashLogger);

        try
        {
            ReadyBatch recoveredA = CreateTestBatch(vtPool, "test-topic", partition: 0, messageCount: 1);
            ReadyBatch recoveredB = CreateTestBatch(vtPool, "test-topic", partition: 0, messageCount: 2);
            ReadyBatch newer = CreateTestBatch(vtPool, "test-topic", partition: 0, messageCount: 3);
            TopicPartition topicPartition = recoveredA.TopicPartition;

            // The logger holds the source at the first iteration boundary. Queue both batches
            // while it is blocked, then release it to throw before either event is drained.
            await crashLogger.FirstIteration.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            exited.EnqueueBulk([recoveredA, recoveredB]);
            crashLogger.Arm();

            while (exited.IsAlive)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            // Production disposes the crashed sender as soon as the first survivor creates
            // its replacement. A caller that already captured the old sender can still race
            // in afterward; its rejected batch must follow the replacement handoff, not fail.
            await exited.DisposeAsync();

            // Crash recovery references must keep this newer batch behind A and B.
            exited.Enqueue(newer);

            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await WaitForDiagAsync(recoveredA, 'W', TimeSpan.FromSeconds(5), ct);
            responses[0].SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 10));
            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await WaitForDiagAsync(recoveredB, 'W', TimeSpan.FromSeconds(5), ct);
            responses[1].SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 11));
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await WaitForDiagAsync(newer, 'W', TimeSpan.FromSeconds(5), ct);
            responses[2].SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 12));

            try
            {
                await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(
                    $"Acknowledgements=[{string.Join(',', acknowledgedMessageCounts)}], " +
                    $"sends={Volatile.Read(ref sendCount)}, queuedResponses={responseQueue.Count}, " +
                    $"A={recoveredA.DiagTrace}, B={recoveredB.DiagTrace}, newer={newer.DiagTrace}", ex);
            }

            await Assert.That(acknowledgedMessageCounts).Count().IsEqualTo(3);
            await Assert.That(acknowledgedMessageCounts[0]).IsEqualTo(1);
            await Assert.That(acknowledgedMessageCounts[1]).IsEqualTo(2);
            await Assert.That(acknowledgedMessageCounts[2]).IsEqualTo(3);

            long unmuteDeadline = Stopwatch.GetTimestamp() + (5 * Stopwatch.Frequency);
            while (accumulator.IsMuted(topicPartition) && Stopwatch.GetTimestamp() < unmuteDeadline)
            {
                await Task.Delay(1, ct);
            }

            await Assert.That(accumulator.IsMuted(topicPartition)).IsFalse();
        }
        finally
        {
            crashLogger.Arm();
            for (int i = 0; i < responses.Length; i++)
            {
                responses[i].TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 10 + i));
            }

            await exited.DisposeAsync();
            await replacement.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    /// <summary>
    /// Verifies that when the in-flight wait processes a response that mutes a partition,
    /// any already-coalesced normal batch for that partition is moved back to carry-over
    /// (the muted partition filter added in the fix). Without this filter, the normal batch
    /// would be sent alongside the retry, violating ordering.
    ///
    /// Flow: maxInFlight=1, send A(p0)+B(p1), in-flight wait blocks for response.
    /// Response: p0 error, p1 success. Meanwhile C(p0) was coalesced. The muted partition
    /// filter must move C back to carry-over.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task InFlightWait_MutedPartitionFilter_MovesCoalescedNormalBatchToCarryOver(CancellationToken ct)
    {
        // With maxInFlight=2:
        // Send 1: A(p0) + B(p1) coalesced
        // Send 2: X(p0) + Y(p1), while C(p0) + D(p1) enter carry-over
        // The immediate next iteration coalesces C + D, then waits at the in-flight limit
        // Response arrives: p0 error → p0 muted, p1 success
        // Muted partition filter removes C from coalesced (it's a normal p0 batch on muted partition)
        // Send 3: D(p1), then send 4: A retry(p0), then send 5: C(p0)
        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var tcs3 = new TaskCompletionSource<ProduceResponse>();
        var tcs4 = new TaskCompletionSource<ProduceResponse>();
        var tcs5 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);
        responseQueue.Enqueue(tcs3);
        responseQueue.Enqueue(tcs4);
        responseQueue.Enqueue(tcs5);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource()).ToArray();

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        ct = GuardUnscriptedSends(ct);
        ProducerOptions options = CreateOptions(maxInFlight: 2);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackList = new List<(int partition, long offset)>();
        var allAcknowledged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var iterationGate = new TwoIterationGateLogger();
        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackList)
                {
                    ackList.Add((tp.Partition, offset));
                    // B + X + Y + D + A retry + C = 6
                    if (ackList.Count >= 6)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        }, logger: iterationGate);

        try
        {
            await iterationGate.FirstIteration.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Phase 1: A/B coalesce into send 1.
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 1);
            // Predeclare the complete first wave before publishing its separate channel
            // events. Otherwise the live sender can dispatch A before B is available.
            SeedKnownPartitions(sender, batchA.TopicPartition, batchB.TopicPartition);
            sender.EnqueueBulk([batchA, batchB]);
            iterationGate.ReleaseFirst();

            await sendSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // Phase 2: X/Y coalesce into send 2. Their same-partition successors C/D
            // enter carry-over, forcing an immediate third iteration at full capacity.
            ReadyBatch batchX = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch batchY = CreateTestBatch(vtPool, "test-topic", 1);
            ReadyBatch batchC = CreateTestBatch(vtPool, "test-topic", 0);
            ReadyBatch batchD = CreateTestBatch(vtPool, "test-topic", 1);
            sender.EnqueueBulk([batchX, batchY, batchC, batchD]);
            await iterationGate.SecondIteration.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            iterationGate.ReleaseSecond();

            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            // C/D only receive 'C' in the third iteration; their first pass records 'O'.
            await WaitForDiagAsync(batchC, 'C', TimeSpan.FromSeconds(5), ct);
            await WaitForDiagAsync(batchD, 'C', TimeSpan.FromSeconds(5), ct);

            // Complete send 1: p0 fails, p1 succeeds
            // This triggers the muted partition filter on already-coalesced batches
            tcs1.SetResult(CreateMultiPartitionResponse("test-topic",
                (0, ErrorCode.NotLeaderOrFollower, -1),
                (1, ErrorCode.None, 200)));

            // Send 3 contains D only. C must have moved back to carry-over.
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Free capacity held by send 2 so the A retry can be sent next.
            tcs2.SetResult(CreateMultiPartitionResponse("test-topic",
                (0, ErrorCode.None, 110),
                (1, ErrorCode.None, 210)));

            await sendSignals[3].Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Free capacity held by D so C can follow the retry after it unmutes p0.
            tcs3.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 201));
            await sendSignals[4].Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            tcs4.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            tcs5.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 101));

            await allAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(5);

            // Verify ordering: A(p0, offset=100) must come before C(p0, offset=101)
            var p0Acks = ackList.Where(a => a.partition == 0).ToList();
            int retryIndex = p0Acks.FindIndex(a => a.offset == 100);
            int successorIndex = p0Acks.FindIndex(a => a.offset == 101);
            await Assert.That(retryIndex).IsGreaterThanOrEqualTo(0);
            await Assert.That(successorIndex).IsGreaterThan(retryIndex);
        }
        finally
        {
            iterationGate.ReleaseFirst();
            iterationGate.ReleaseSecond();
            tcs1.TrySetCanceled(CancellationToken.None);
            tcs2.TrySetCanceled(CancellationToken.None);
            tcs3.TrySetCanceled(CancellationToken.None);
            tcs4.TrySetCanceled(CancellationToken.None);
            tcs5.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    private sealed class TwoIterationGateLogger(Action? onPartitionMuted = null) : ILogger
    {
        private readonly TaskCompletionSource _firstRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _iteration;

        public TaskCompletionSource FirstIteration
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondIteration
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseFirst()
        {
            _firstRelease.TrySetResult();
        }

        public void ReleaseSecond()
        {
            _secondRelease.TrySetResult();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "LogPartitionMuted")
            {
                onPartitionMuted?.Invoke();
            }

            if (eventId.Name != "LogSendLoopIteration"
                && !formatter(state, exception).Contains("send loop iteration", StringComparison.Ordinal))
            {
                return;
            }

            switch (Interlocked.Increment(ref _iteration))
            {
                case 1:
                    FirstIteration.TrySetResult();
                    _firstRelease.Task.GetAwaiter().GetResult();
                    break;
                case 2:
                    SecondIteration.TrySetResult();
                    _secondRelease.Task.GetAwaiter().GetResult();
                    break;
            }
        }
    }

    private sealed class ThrowOnArmedIterationLogger : ILogger
    {
        private int _armed;
        private int _thrown;
        private readonly TaskCompletionSource _crashGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstIteration
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm()
        {
            Volatile.Write(ref _armed, 1);
            Release();
        }

        public void Release()
        {
            _crashGate.TrySetResult();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "LogSendLoopIteration"
                && !formatter(state, exception).Contains("send loop iteration", StringComparison.Ordinal))
            {
                return;
            }

            FirstIteration.TrySetResult();
            _crashGate.Task.GetAwaiter().GetResult();
            if (Volatile.Read(ref _armed) != 0 && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new InvalidOperationException("Injected send-loop crash");
            }
        }
    }

    private sealed class PipelinedSendLogger : ILogger, IDisposable
    {
        private readonly ManualResetEventSlim[] _sendSignals;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _events = new();
        private int _sendCount;
        private int _eventCount;

        public PipelinedSendLogger(int expectedSends)
        {
            _sendSignals = Enumerable.Range(0, expectedSends)
                .Select(_ => new ManualResetEventSlim())
                .ToArray();
        }

        public int SendCount => Volatile.Read(ref _sendCount);

        public string DumpEvents()
        {
            return string.Join("\n  ", _events);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public void Dispose()
        {
            foreach (ManualResetEventSlim signal in _sendSignals)
            {
                signal.Dispose();
            }
        }

        public void WaitForSend(int index, CancellationToken cancellationToken)
        {
            TryWaitForSend(index, Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public bool TryWaitForSend(int index, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return _sendSignals[index].Wait(timeout, cancellationToken);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Bounded capture: a runaway sender loop (the failure mode this diagnoses) must not
            // balloon the queue — or keep paying for message formatting — while the test waits
            // out its timeout.
            if (Interlocked.Increment(ref _eventCount) <= 200)
            {
                _events.Enqueue($"{eventId.Name}: {formatter(state, exception)}{(exception is null ? "" : $" [{exception.GetType().Name}: {exception.Message}]")}");
            }

            if (eventId.Name != "LogPipelinedSend")
            {
                return;
            }

            int index = Interlocked.Increment(ref _sendCount) - 1;
            if ((uint)index < (uint)_sendSignals.Length)
            {
                _sendSignals[index].Set();
            }
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task DeferredUnmute_KeepsMuteWhileRetryOfPartitionIsQueued(CancellationToken ct)
    {
        // SendCoalescedAsync's fatal-authentication and delivery-deadline catch blocks run off
        // the send loop. They defer the unmute to the loop, which keeps the mute while an older
        // retry of the partition waits in carry-over, so newer batches cannot overtake it (#4033).
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions(deliveryTimeoutMs: 120_000);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var iterationGate = new TwoIterationGateLogger();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            logger: iterationGate
        );
        MethodInfo mutePartition = typeof(BrokerSender).GetMethod(
            "MutePartition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo deferUnmute = typeof(BrokerSender).GetMethod(
            "DeferUnmuteUnlessRetryQueued", BindingFlags.Instance | BindingFlags.NonPublic)!;

        try
        {
            var retriedPartition = new TopicPartition("test-topic", 0);
            var wakePartition = new TopicPartition("test-topic", 1);
            var markerPartition = new TopicPartition("test-topic", 2);
            mutePartition.Invoke(sender, [retriedPartition]);
            mutePartition.Invoke(sender, [wakePartition]);
            mutePartition.Invoke(sender, [markerPartition]);

            ReadyBatch queuedRetry = CreateTestBatch(vtPool, "test-topic", partition: 0);
            queuedRetry.IsRetry = true;
            queuedRetry.RetryNotBefore = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
            sender.Enqueue(queuedRetry);

            // The first iteration takes the backing-off retry into carry-over and parks in the
            // timed carry-over wait. A deferred unmute of another partition wakes it.
            await iterationGate.FirstIteration.Task.WaitAsync(ct);
            iterationGate.ReleaseFirst();
            deferUnmute.Invoke(sender, [wakePartition]);

            // The second iteration is held before it drains deferred unmutes, with the retry in
            // carry-over, so both deferrals below are decided in the same drain.
            await iterationGate.SecondIteration.Task.WaitAsync(ct);
            deferUnmute.Invoke(sender, [retriedPartition]);
            deferUnmute.Invoke(sender, [markerPartition]);
            iterationGate.ReleaseSecond();

            // Deferred unmutes drain in order, so once the marker partition (no queued retry) is
            // unmuted, the loop has already decided the retried partition.
            await TestWait.UntilAsync(
                () => !accumulator.IsMuted(markerPartition),
                s_diagnosticWaitTimeout,
                () => "The send loop did not drain the deferred unmutes.",
                ct);

            await Assert.That(accumulator.IsMuted(retriedPartition)).IsTrue();
        }
        finally
        {
            // A cancelled gate wait skips the releases above; release both so the send loop
            // is not left blocked in the logger when the sender is disposed.
            iterationGate.ReleaseFirst();
            iterationGate.ReleaseSecond();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }
}
