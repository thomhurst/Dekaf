using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Tests.Unit.Networking;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Regression tests for adaptive connection scale-down and unexpected send-loop exit.
///
/// Covers the failure modes from stress run 28972770086:
/// - Scale-down previously shrank the per-connection arrays before fencing, crashing the
///   send loop with IndexOutOfRangeException whenever a known partition mapped to the
///   removed connection slot — the crash then permanently failed every queued and
///   in-flight batch with ObjectDisposedException (12,844 messages lost).
/// - Scale-down could silently drop a populated pending-response list, stranding batches
///   whose delivery tasks never completed (#1578).
/// - Batches surviving an unexpected send-loop exit are now redelivered to a replacement
///   sender instead of being permanently failed.
/// </summary>
public sealed class AdaptiveScaleDownTests
{
    private const string Topic = "test-topic";
    private const int PartitionCount = 8;
    private const int IdleConnectionMaxIdleMs = 120_000;

    private static ProducerOptions CreateOptions(
        bool idempotent,
        int deliveryTimeoutMs = 30_000,
        int maxInFlightRequests = 1,
        long? scaleCooldownMs = null,
        long? scaleDownSustainedMs = null,
        bool enableDeliveryDiagnostics = false,
        int connectionsPerBroker = 1,
        int connectionsMaxIdleMs = ConnectionOptions.DefaultConnectionsMaxIdleMs)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            MaxInFlightRequestsPerConnection = maxInFlightRequests,
            Acks = Acks.All,
            EnableIdempotence = idempotent,
            DeliveryTimeoutMs = deliveryTimeoutMs,
            RetryBackoffMs = 100,
            RetryBackoffMaxMs = 1000,
            RequestTimeoutMs = 30_000,
            LingerMs = 0,
            ConnectionsPerBroker = connectionsPerBroker,
            ConnectionsMaxIdleMs = connectionsMaxIdleMs,
            EnableAdaptiveConnections = true,
            MaxConnectionsPerBroker = Math.Max(4, connectionsPerBroker),
            EnableDeliveryDiagnostics = enableDeliveryDiagnostics,
            ScaleCooldownMsOverride = scaleCooldownMs,
            ScaleDownSustainedMsOverride = scaleDownSustainedMs
        };
    }

    [Test]
    public async Task PartitionLimitedPressure_RealSendLoopWiring_RecordsOncePerDelta()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");
            GetField<HashSet<TopicPartition>>(sender, "_knownPartitions")
                .Add(new TopicPartition(Topic, 0));

            MethodInfo recordPressure = typeof(BrokerSender).GetMethod(
                "RecordSendLoopPressureIfScaleUseful",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int i = 0; i < 100; i++)
            {
                recordPressure.Invoke(sender, null);
            }

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            ProducerConnectionScaleDiagnostic diagnostic = accumulator.GetDeliveryDiagnosticsSnapshot()
                .ConnectionScaleEvents.Single();
            await Assert.That(diagnostic.Direction).IsEqualTo("capped");
            await Assert.That(diagnostic.SendLoopPressureDelta).IsEqualTo(100);
            await Assert.That(diagnostic.ObservationCount).IsEqualTo(1);
            await Assert.That(diagnostic.ObservedDurationMs).IsEqualTo(0);
            await Assert.That(GetField<long>(sender, "_lastPartitionLimitedPressureSnapshot"))
                .IsEqualTo(100);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionLimitedPressure_CoalescesUntilDiagnosticInterval()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");
            GetField<HashSet<TopicPartition>>(sender, "_knownPartitions")
                .Add(new TopicPartition(Topic, 0));

            for (int observation = 0; observation < 3; observation++)
            {
                SetField(sender, "_partitionLimitedPressureEvents", (observation + 1L) * 100L);
                if (observation == 2)
                {
                    SetField(
                        sender,
                        "_lastPartitionLimitedDiagnosticMs",
                        Dekaf.MonotonicClock.GetMilliseconds() - 15_001L);
                }

                InvokeMaybeScaleConnections(sender);
            }

            List<ProducerConnectionScaleDiagnostic> diagnostics = accumulator.GetDeliveryDiagnosticsSnapshot().ConnectionScaleEvents;
            await Assert.That(diagnostics.Count).IsEqualTo(2);
            await Assert.That(diagnostics[0].ObservationCount).IsEqualTo(1);
            await Assert.That(diagnostics[1].ObservationCount).IsEqualTo(2);
            await Assert.That(diagnostics[1].SendLoopPressureDelta).IsEqualTo(100);
            await Assert.That(diagnostics[1].ObservedDurationMs).IsGreaterThanOrEqualTo(15_000);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionLimitedPressure_DisposeFlushesPartialWindow()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");

            MethodInfo observe = typeof(BrokerSender).GetMethod(
                "ObservePartitionLimitedPressure",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            long now = Dekaf.MonotonicClock.GetMilliseconds();
            observe.Invoke(sender, [now, 0.5, 10L, 20L]);
            observe.Invoke(sender, [now + 1, 0.6, 30L, 40L]);

            await sender.DisposeAsync();

            List<ProducerConnectionScaleDiagnostic> diagnostics = accumulator.GetDeliveryDiagnosticsSnapshot().ConnectionScaleEvents;
            await Assert.That(diagnostics.Count).IsEqualTo(2);
            await Assert.That(diagnostics[1].ObservationCount).IsEqualTo(1);
            await Assert.That(diagnostics[1].BufferPressureDelta).IsEqualTo(30);
            await Assert.That(diagnostics[1].SendLoopPressureDelta).IsEqualTo(40);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionLimitedPressure_DisposeTimeout_DoesNotFlushPartialWindow()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            disposalDrainTimeout: TimeSpan.FromMilliseconds(25));
        var incompleteSendLoop = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");

            MethodInfo observe = typeof(BrokerSender).GetMethod(
                "ObservePartitionLimitedPressure",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            long now = Dekaf.MonotonicClock.GetMilliseconds();
            observe.Invoke(sender, [now, 0.5, 10L, 20L]);
            observe.Invoke(sender, [now + 1, 0.6, 30L, 40L]);
            SetField(sender, "_sendLoopTask", incompleteSendLoop.Task);

            await sender.DisposeAsync();

            List<ProducerConnectionScaleDiagnostic> diagnostics = accumulator.GetDeliveryDiagnosticsSnapshot().ConnectionScaleEvents;
            await Assert.That(diagnostics).HasSingleItem();
            await Assert.That(diagnostics[0].ObservationCount).IsEqualTo(1);
        }
        finally
        {
            incompleteSendLoop.TrySetResult();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionLimitedBufferPressure_RecordsCappedEventOncePerDelta()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");
            GetField<HashSet<TopicPartition>>(sender, "_knownPartitions")
                .Add(new TopicPartition(Topic, 0));
            accumulator.SetBufferedBytesForTest((long)options.BufferMemory);
            SetField(accumulator, "_bufferPressureEvents", 100L);

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            ProducerConnectionScaleDiagnostic diagnostic = accumulator.GetDeliveryDiagnosticsSnapshot()
                .ConnectionScaleEvents.Single();
            await Assert.That(diagnostic.Direction).IsEqualTo("capped");
            await Assert.That(diagnostic.BufferPressureDelta).IsEqualTo(100);
            await Assert.That(GetField<long>(sender, "_lastPartitionLimitedBufferPressureSnapshot"))
                .IsEqualTo(100);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task PartitionLimitedAdmissionPressure_ScalesAfterAnotherPartitionAppears()
    {
        ProducerOptions options = CreateOptions(idempotent: false, scaleCooldownMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.ScaleConnectionGroupAsync(1, 2, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<int>(2));
        var budget = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 100,
            initialCapBytes: 100);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            unackedBudget: budget);

        try
        {
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");
            HashSet<TopicPartition> knownPartitions = GetField<HashSet<TopicPartition>>(sender, "_knownPartitions");
            knownPartitions.Add(new TopicPartition(Topic, 0));
            for (int i = 0; i < 100; i++)
            {
                budget.RecordAdmissionBlock();
            }

            InvokeMaybeScaleConnections(sender);
            await pool.DidNotReceive().ScaleConnectionGroupAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());

            knownPartitions.Add(new TopicPartition(Topic, 1));
            InvokeMaybeScaleConnections(sender);

            await pool.Received(1).ScaleConnectionGroupAsync(1, 2, Arg.Any<CancellationToken>());
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    private static (ConnectionPool Pool, ConnectionPoolTests.TestIdleConnection[] Connections) CreateIdleConnectionPool(int connectionCount)
    {
        var connections = new ConnectionPoolTests.TestIdleConnection[connectionCount];
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleConnectionMaxIdleMs },
            connectionsPerBroker: connectionCount,
            connectionFactory: (brokerId, host, port, index, _) =>
            {
                var connection = new ConnectionPoolTests.TestIdleConnection(brokerId, host, port)
                {
                    LastUsedTimestampMs = StaleIdleTimestamp()
                };
                connections[index] = connection;
                return new ValueTask<IKafkaConnection>(connection);
            });
        return (pool, connections);
    }

    private static long StaleIdleTimestamp()
    {
        return Environment.TickCount64 - IdleConnectionMaxIdleMs - 1;
    }

    [Test]
    public async Task FloorWidth_ReapsNeverRoutedSlots_ButKeepsRoutedSlot()
    {
        const int ConnectionCount = 3;
        (ConnectionPool pool, ConnectionPoolTests.TestIdleConnection[] connections) = CreateIdleConnectionPool(ConnectionCount);
        ProducerOptions options = CreateOptions(idempotent: false, connectionsPerBroker: ConnectionCount);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        await using (pool)
        {
            try
            {
                pool.RegisterBroker(1, "localhost", 9092);
                await pool.GetConnectionAsync(1);

                MethodInfo getConnection = typeof(BrokerSender).GetMethod(
                    "GetConnectionForPartition",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                int routedIndex = (int)getConnection.Invoke(
                    sender,
                    [new TopicPartition(Topic, 0)])!;
                int reaped = await pool.ReapIdleConnectionsAsync();

                await Assert.That(routedIndex).IsEqualTo(0);
                await Assert.That(reaped).IsEqualTo(2);
                await Assert.That(connections[0].DisposeCount).IsEqualTo(0);
                await Assert.That(connections[1].DisposeCount).IsEqualTo(1);
                await Assert.That(connections[2].DisposeCount).IsEqualTo(1);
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
    public async Task IdleRoute_RefreshesRepeatedlyWithoutTrafficAndStopsOnShutdown(CancellationToken cancellationToken)
    {
        (ConnectionPool pool, _) = CreateIdleConnectionPool(connectionCount: 2);
        await using ConnectionPool ownedPool = pool;
        ProducerOptions options = CreateOptions(idempotent: false, connectionsPerBroker: 2, connectionsMaxIdleMs: 1000);
        await using var accumulator = new RecordAccumulator(options);
        using var idle = new Dekaf.Internal.AsyncAutoResetSignal();
        await using BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null,
            onIdleWaitStarted: idle.Signal);
        idle.RegisterShutdownToken(cancellationToken);
        await idle.WaitAsync(Timeout.Infinite);
        pool.RegisterBroker(1, "localhost", 9092);
        await pool.GetConnectionAsync(1, cancellationToken);
        MetadataManager metadata = GetField<MetadataManager>(sender, "_metadataManager");
        metadata.Metadata.Update(CreateMetadata(leaderId: 1));
        typeof(BrokerSender).GetMethod("GetConnectionForPartition", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [new TopicPartition(Topic, 0)]);

        // Start a timed idle wait, then allow a refresh with leadership unchanged.
        GetField<Channel<BrokerSender.SendLoopEvent>>(sender, "_eventChannel").Writer
            .TryWrite(BrokerSender.SendLoopEvent.Unmute());
        await idle.WaitAsync(Timeout.Infinite);
        await idle.WaitAsync(Timeout.Infinite);
        await Assert.That(GetField<int>(sender, "_retainedConnectionIndexCount")).IsEqualTo(1);

        metadata.Metadata.Update(CreateMetadata(leaderId: 2));
        while (GetField<int>(sender, "_retainedConnectionIndexCount") != 0)
        {
            await idle.WaitAsync(Timeout.Infinite);
        }

        await Assert.That(GetField<int>(sender, "_retainedConnectionIndexCount")).IsEqualTo(0);

        sender.RequestCancellation();
        await GetField<Task>(sender, "_sendLoopTask").WaitAsync(cancellationToken);
    }

    [Test]
    [Timeout(30_000)]
    public async Task MetadataWithoutBrokerPartitions_ReleasesRoutedSlot(
        CancellationToken cancellationToken)
    {
        (ConnectionPool pool, ConnectionPoolTests.TestIdleConnection[] connections) = CreateIdleConnectionPool(connectionCount: 2);
        ProducerOptions options = CreateOptions(idempotent: false, connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        await using (pool)
        {
            try
            {
                pool.RegisterBroker(1, "localhost", 9092);
                await pool.GetConnectionAsync(1, cancellationToken);
                MetadataManager metadataManager = GetField<MetadataManager>(sender, "_metadataManager");
                metadataManager.Metadata.Update(CreateMetadata(leaderId: 1));

                typeof(BrokerSender).GetMethod(
                        "GetConnectionForPartition",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(sender, [new TopicPartition(Topic, 0)]);
                int reapedBeforeLeadershipLoss = await pool.ReapIdleConnectionsAsync();
                await Assert.That(reapedBeforeLeadershipLoss).IsEqualTo(1)
                    .Because("the routed slot remains retained while the broker still owns work");

                metadataManager.Metadata.Update(CreateMetadata(leaderId: 2));
                typeof(BrokerSender).GetMethod(
                        "UnmutePartition",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(sender, [new TopicPartition(Topic, 0)]);

                while (GetField<int>(sender, "_retainedConnectionIndexCount") > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Yield();
                }

                await Assert.That(metadataManager.GetPartitionsForNode(1)).IsEmpty();
                await Assert.That(GetField<int>(sender, "_retainedConnectionIndexCount")).IsEqualTo(0);
                foreach (ConnectionPoolTests.TestIdleConnection connection in connections)
                {
                    connection.LastUsedTimestampMs = StaleIdleTimestamp();
                }

                int reaped = await pool.ReapIdleConnectionsAsync();

                await Assert.That(reaped).IsEqualTo(1);
                await Assert.That(connections.Sum(static connection => connection.DisposeCount))
                    .IsEqualTo(2);
            }
            finally
            {
                await sender.DisposeAsync();
                await accumulator.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task HighIndexRetention_DoesNotAliasIndexZero()
    {
        const int ConnectionCount = 33;
        (ConnectionPool pool, ConnectionPoolTests.TestIdleConnection[] connections) = CreateIdleConnectionPool(ConnectionCount);
        ProducerOptions options = CreateOptions(idempotent: false, connectionsPerBroker: ConnectionCount);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        await using (pool)
        {
            try
            {
                pool.RegisterBroker(1, "localhost", 9092);
                await pool.GetConnectionAsync(1);
                GetField<MetadataManager>(sender, "_metadataManager")
                    .Metadata.Update(CreateMetadata(leaderId: 1));

                MethodInfo getConnection = typeof(BrokerSender).GetMethod(
                    "GetConnectionForPartition",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                getConnection.Invoke(sender, [new TopicPartition(Topic, 0)]);
                getConnection.Invoke(sender, [new TopicPartition(Topic, 32)]);

                int reaped = await pool.ReapIdleConnectionsAsync();

                await Assert.That(reaped).IsEqualTo(31);
                await Assert.That(connections[0].DisposeCount).IsEqualTo(0);
                await Assert.That(connections[32].DisposeCount).IsEqualTo(0);
            }
            finally
            {
                await sender.DisposeAsync();
                await accumulator.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task ScaleDown_ReleasesRemovedIndex_AndWidthOneRetainsGroupSlot()
    {
        const int InitialConnectionCount = 2;
        (ConnectionPool pool, ConnectionPoolTests.TestIdleConnection[] connections) = CreateIdleConnectionPool(InitialConnectionCount);
        ProducerOptions options = CreateOptions(idempotent: false, connectionsPerBroker: InitialConnectionCount);
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        await using (pool)
        {
            try
            {
                pool.RegisterBroker(1, "localhost", 9092);
                await pool.GetConnectionAsync(1);

                Type senderType = typeof(BrokerSender);
                GetField<MetadataManager>(sender, "_metadataManager")
                    .Metadata.Update(CreateMetadata(leaderId: 1));
                MethodInfo getConnection = senderType.GetMethod(
                    "GetConnectionForPartition",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                getConnection.Invoke(sender, [new TopicPartition(Topic, 1)]);

                IKafkaConnection? removedConnection = await pool.ShrinkConnectionGroupAsync(1, 1);
                senderType.GetField("_connectionCount", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(sender, 1);
                senderType.GetField("_hasScaledConnectionGroup", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(sender, true);
                senderType.GetMethod("ApplyScaleDown", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(sender, [removedConnection!]);

                using (await GetConnectionLeaseAtIndexAsync(sender, 0))
                {
                }

                await pool.ScaleConnectionGroupAsync(1, 2);
                senderType.GetMethod("ApplyScaleUp", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(sender, [2, false]);
                connections[0].LastUsedTimestampMs = StaleIdleTimestamp();
                connections[1].LastUsedTimestampMs = StaleIdleTimestamp();

                int reaped = await pool.ReapIdleConnectionsAsync();

                await Assert.That(reaped).IsEqualTo(1);
                await Assert.That(connections[0].DisposeCount).IsEqualTo(0);
                await Assert.That(connections[1].DisposeCount).IsEqualTo(1);
            }
            finally
            {
                await sender.DisposeAsync();
                await accumulator.DisposeAsync();
            }
        }
    }

    private static ReadyBatch CreateTestBatch(
        ValueTaskSourcePool<RecordMetadata> pool, int partition, int dataSize = 100)
    {
        var batch = new ReadyBatch();
        PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
        sources[0] = pool.Rent();

        batch.Initialize(
            new TopicPartition(Topic, partition),
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            completionSourcesCount: 1,
            recordCount: 1,
            dataSize: dataSize);

        batch.TrySetMemoryReleased(); // Skip accumulator memory tracking in tests
        return batch;
    }

    private static MetadataResponse CreateMetadata(int leaderId)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 },
                new BrokerMetadata { NodeId = 2, Host = "localhost", Port = 9093 }
            ],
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
                            LeaderId = leaderId,
                            ReplicaNodes = [leaderId],
                            IsrNodes = [leaderId]
                        }
                    ]
                }
            ]
        };
    }

    private static ProduceResponse CreateSuccessResponseForAllPartitions()
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = Topic,
                    PartitionCount = PartitionCount,
                    PartitionResponses = Enumerable.Range(0, PartitionCount)
                        .Select(partition => new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = ErrorCode.None,
                            BaseOffset = partition + 1
                        }).ToArray()
                }
            ]
        };
    }

    private static BrokerSender CreateSender(
        IConnectionPool pool,
        ProducerOptions options,
        RecordAccumulator accumulator,
        Action<TopicPartition, long, DateTimeOffset, int, Exception?>? onAcknowledgement,
        Action<ReadyBatch, int>? rerouteBatch = null,
        bool canPhysicallyShrinkConnections = true,
        TimeSpan? disposalDrainTimeout = null,
        BrokerUnackedByteBudget? unackedBudget = null,
        Func<long>? getTimestamp = null,
        Action? onIdleWaitStarted = null)
    {
        return new(
            brokerId: 1, pool,
            new MetadataManager(pool, options.BootstrapServers),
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
            logger: null,
            canPhysicallyShrinkConnections: canPhysicallyShrinkConnections,
            unackedBudget: unackedBudget,
            disposalDrainTimeout: disposalDrainTimeout,
            getTimestamp: getTimestamp,
            onIdleWaitStarted: onIdleWaitStarted);
    }

    private static IKafkaConnection?[] GetPinnedConnections(BrokerSender sender)
    {
        return (IKafkaConnection?[])typeof(BrokerSender).GetField(
            "_pinnedConnections",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
    }

    private static ValueTask<KafkaConnectionLease> GetConnectionLeaseAtIndexAsync(
        BrokerSender sender,
        int connectionIndex,
        SendTimeout? sendTimeout = null)
    {
        return sender.GetConnectionLeaseAtIndexAsync(
            connectionIndex,
            sendTimeout ?? new SendTimeout(1_500, CancellationToken.None));
    }

    private static async Task AssertDisposeWaitsForLeaseAsync(
        BrokerSender sender,
        TestKafkaConnection connection,
        IRetirableKafkaConnection retirableConnection,
        CancellationToken cancellationToken)
    {
        Task disposalTask = sender.DisposeAsync().AsTask();
        try
        {
            await connection.LeaseCountObserved.Task.WaitAsync(cancellationToken);

            await Assert.That(disposalTask.IsCompleted).IsFalse();
            await Assert.That(connection.DisposeStarted.Task.IsCompleted).IsFalse();
            await Assert.That(Volatile.Read(ref connection.DisposeCalls)).IsEqualTo(0);
        }
        finally
        {
            retirableConnection.ReleaseLease();
            await disposalTask.WaitAsync(cancellationToken);
        }

        await Assert.That(Volatile.Read(ref connection.CompleteRetirementCalls)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref connection.DisposeCalls)).IsEqualTo(1);
    }

    /// <summary>
    /// Drives a full scale-up → scale-down cycle through the live send loop with an
    /// idempotent producer whose partitions span every connection slot, then keeps
    /// producing. Under the pre-fix code the scale-down apply crashed the send loop
    /// (fencing indexed the already-removed slot) and every subsequent batch failed
    /// with ObjectDisposedException — so this test asserts zero failed acknowledgements
    /// and that the removed connection is disposed only after the cycle completes.
    /// </summary>
    [Test]
    [Timeout(120_000)]
    public async Task ScaleDown_UnderContinuousIdempotentTraffic_LosesNoBatches(CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: true, scaleCooldownMs: 0, scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var connection = new TestKafkaConnection();
        connection.SendProducePipelinedAfterWrite = () =>
            new ValueTask<Task<ProduceResponse>>(Task.FromResult(CreateSuccessResponseForAllPartitions()));

        var removedConnection = new TestKafkaConnection();

        var scaleUpApplied = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shrinkRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgements = Channel.CreateUnbounded<(TopicPartition TopicPartition, int Count, Exception? Error)>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        pool.ScaleConnectionGroupAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int targetCount = (int)callInfo[1]!;
                scaleUpApplied.TrySetResult(targetCount);
                return new ValueTask<int>(targetCount);
            });
        pool.ShrinkConnectionGroupAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                shrinkRequested.TrySetResult();
                return new ValueTask<IKafkaConnection?>(removedConnection);
            });

        BrokerSender sender = CreateSender(pool, options, accumulator, (topicPartition, _, _, count, error) =>
            acknowledgements.Writer.TryWrite((topicPartition, count, error)));
        try
        {
            // Wave 1: enough backlog across more partitions than connections to build
            // send-loop pressure and trigger a scale-up.
            for (int i = 0; i < 512; i++)
            {
                sender.Enqueue(CreateTestBatch(vtPool, i % PartitionCount));
            }

            int scaledConnectionCount = await scaleUpApplied.Task.WaitAsync(cancellationToken);
            await Assert.That(scaledConnectionCount).IsGreaterThan(options.ConnectionsPerBroker);
            await WaitForSuccessfulAcknowledgementsAsync(
                acknowledgements.Reader, expectedCount: 512, cancellationToken);

            // Keep traffic flowing one acknowledged batch at a time until scale-down starts.
            // Zero-duration test-only scale gates remove wall-clock sleeps while preserving
            // the send-loop iterations and an empty in-flight boundary required by shrink.
            for (int bridgeBatchCount = 0;
                 bridgeBatchCount < PartitionCount && !shrinkRequested.Task.IsCompleted;
                 bridgeBatchCount++)
            {
                sender.Enqueue(CreateTestBatch(vtPool, bridgeBatchCount % PartitionCount));
                await WaitForSuccessfulAcknowledgementsAsync(
                    acknowledgements.Reader, expectedCount: 1, cancellationToken);
            }

            await shrinkRequested.Task.WaitAsync(cancellationToken);

            // A successful batch after the shrink request proves the next send-loop
            // iteration completed ApplyScaleDown before the main post-shrink wave starts.
            sender.Enqueue(CreateTestBatch(vtPool, PartitionCount - 1));
            await WaitForSuccessfulAcknowledgementsAsync(
                acknowledgements.Reader, expectedCount: 1, cancellationToken);

            // Wave 2: continued traffic after the scale-down apply. Under the pre-fix code
            // the send loop is already dead at this point and every one of these fails with
            // ObjectDisposedException.
            for (int i = 0; i < 128; i++)
            {
                sender.Enqueue(CreateTestBatch(vtPool, i % PartitionCount));
            }

            await WaitForSuccessfulAcknowledgementsAsync(
                acknowledgements.Reader, expectedCount: 128, cancellationToken);

            await Assert.That(sender.IsAlive).IsTrue();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }

        // The removed connection must be disposed exactly once (drain path or sender disposal),
        // never leaked.
        await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(1);
    }

    private static async Task WaitForSuccessfulAcknowledgementsAsync(
        ChannelReader<(TopicPartition TopicPartition, int Count, Exception? Error)> acknowledgements,
        int expectedCount,
        CancellationToken cancellationToken)
    {
        int acknowledgedCount = 0;
        while (acknowledgedCount < expectedCount)
        {
            (TopicPartition TopicPartition, int Count, Exception? Error) acknowledgement = await acknowledgements.ReadAsync(cancellationToken);
            if (acknowledgement.Error is not null)
            {
                throw new InvalidOperationException(
                    $"Acknowledgement failed for {acknowledgement.TopicPartition}",
                    acknowledgement.Error);
            }

            acknowledgedCount += acknowledgement.Count;
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task RedeliverOrFailOnLoopExit_Shutdown_FailsWithObjectDisposed(CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        Exception? ackException = null;
        BrokerSender sender = CreateSender(pool, options, accumulator,
            (_, _, _, _, ex) => ackException = ex);

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, partition: 0);
            sender.RedeliverOrFailOnLoopExit(batch, redeliver: false,
                new ObjectDisposedException(nameof(BrokerSender)));

            await Assert.That(ackException).IsTypeOf<ObjectDisposedException>();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task RedeliverOrFailOnLoopExit_UnexpectedExit_ReroutesBatchForRedelivery(CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        Exception? ackException = null;
        ReadyBatch? rerouted = null;
        BrokerSender sender = CreateSender(pool, options, accumulator,
            (_, _, _, _, ex) => ackException = ex,
            rerouteBatch: (b, _) => rerouted = b);

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, partition: 0);
            TopicPartition topicPartition = batch.TopicPartition;
            const long RetryNotBefore = 123;
            batch.RetryNotBefore = RetryNotBefore;
            sender.RedeliverOrFailOnLoopExit(batch, redeliver: true,
                new ObjectDisposedException(nameof(BrokerSender)));

            await Assert.That(rerouted).IsSameReferenceAs(batch);
            await Assert.That(ackException).IsNull();
            await Assert.That(batch.IsRetry).IsTrue();
            await Assert.That(batch.RetryNotBefore).IsEqualTo(RetryNotBefore);
            await Assert.That(batch.DiagTrace).Contains("Y");
            await Assert.That(accumulator.IsMuted(topicPartition)).IsTrue();

            // The batch is still live — hand it back for cleanup so pooled sources
            // aren't leaked by the test.
            sender.RedeliverOrFailOnLoopExit(batch, redeliver: false,
                new ObjectDisposedException(nameof(BrokerSender)));
            await Assert.That(accumulator.IsMuted(topicPartition)).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    public async Task SharedInfrastructure_DoesNotShrinkConnectionGroup()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: false);

        try
        {
            // This test drives MaybeScaleConnections directly. Stop and join the live
            // loop first so it cannot remain a second writer after passing its scaling gate.
            sender.RequestCancellation();
            await GetField<Task>(sender, "_sendLoopTask");
            SetField(sender, "_connectionCount", 2);

            // First pass starts low-utilization tracking; zero sustained window makes
            // the second pass eligible to shrink if shared-pool protection is absent.
            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            int connectionCount = GetField<int>(sender, "_connectionCount");

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(connectionCount).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_SaturatedInFlightCapacity_DoesNotShrink()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            SetField(sender, "_connectionCount", 2);
            SetField(sender, "_totalMaxInFlight", 2);
            SetField(sender, "_totalPendingResponseCount", 1);

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_NonIdempotentPendingRequestOnRetainedConnection_DoesNotRemap()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            maxInFlightRequests: 100,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            SetField(sender, "_connectionCount", 2);
            SetField(sender, "_totalMaxInFlight", 200);
            SetField(sender, "_totalPendingResponseCount", 1);

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(2)
                .Because("retained connection slots also remap partitions when routing width shrinks");
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_MutedPartitionWithQueuedBatch_DoesNotShrink()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var topicPartition = new TopicPartition(Topic, 0);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();

        try
        {
            SetField(sender, "_connectionCount", 4);
            SetField(sender, "_totalMaxInFlight", 4);
            SetField(sender, "_totalPendingResponseCount", 1);

            accumulator.SetPartitionQueueBytesForTest(Topic, 0, 100);
            accumulator.Reenqueue(CreateTestBatch(valueTaskSourcePool, partition: 0), 0);

            typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [topicPartition]);

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(4);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_MutedPartitionWithOnlyInFlightBatch_DoesNotShrink()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var topicPartition = new TopicPartition(Topic, 0);

        try
        {
            SetField(sender, "_connectionCount", 4);
            SetField(sender, "_totalMaxInFlight", 4);
            SetField(sender, "_totalPendingResponseCount", 1);

            accumulator.SetPartitionQueueBytesForTest(Topic, 0, 100);

            typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [topicPartition]);

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(4);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task ScaleDown_MuteOnSend_ActiveLoadDoesNotShrink(int activePartitionCount)
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            maxInFlightRequests: 100,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            SetField(sender, "_connectionCount", 3);
            SetField(sender, "_totalMaxInFlight", 300);
            SetField(sender, "_totalPendingResponseCount", 1);
            MethodInfo mutePartition = typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int partition = 0; partition < activePartitionCount; partition++)
            {
                mutePartition.Invoke(sender, [new TopicPartition(Topic, partition)]);
            }

            InvokeMaybeScaleConnections(sender);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(3);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_LoadBearingMutedActivityBetweenChecks_SurvivesMomentaryClear()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            maxInFlightRequests: 100,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 60_000);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            await StopSendLoopAsync(sender);
            SetField(sender, "_connectionCount", 3);
            SetField(sender, "_totalMaxInFlight", 300);
            SetField(sender, "_totalPendingResponseCount", 1);
            SetField(sender, "_lowUtilizationStartTicks", 1L);
            MethodInfo mutePartition = typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int partition = 0; partition < 3; partition++)
            {
                mutePartition.Invoke(sender, [new TopicPartition(Topic, partition)]);
            }

            // Simulate all partitions clearing between scale checks without calling
            // UnmutePartition, whose wake event lets the live sender loop race this
            // test's direct MaybeScaleConnections invocation.
            GetField<ConcurrentDictionary<TopicPartition, byte>>(sender, "_mutedPartitions").Clear();
            SetField(sender, "_mutedPartitionCount", 0);
            SetField(sender, "_totalPendingResponseCount", 0);
            SetField(sender, "_lowUtilizationStartTicks", 1L);
            InvokeMaybeScaleConnections(sender);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(3);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_MutedPartitionWithCarryOverBatch_DoesNotShrink()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var topicPartition = new TopicPartition(Topic, 0);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        object carryOver = CreateCarryOver(CreateTestBatch(valueTaskSourcePool, partition: 0));

        try
        {
            SetField(sender, "_connectionCount", 4);
            SetField(sender, "_totalMaxInFlight", 4);
            SetField(sender, "_totalPendingResponseCount", 1);

            typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [topicPartition]);

            InvokeMaybeScaleConnections(sender, carryOver);
            InvokeMaybeScaleConnections(sender, carryOver);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(4);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task ScaleDown_MutedPartitionWithUnreadChannelTail_DoesNotShrink()
    {
        ProducerOptions options = CreateOptions(
            idempotent: false,
            scaleCooldownMs: 0,
            scaleDownSustainedMs: 0);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var topicPartition = new TopicPartition(Topic, 0);

        try
        {
            SetField(sender, "_connectionCount", 4);
            SetField(sender, "_totalMaxInFlight", 4);
            SetField(sender, "_totalPendingResponseCount", 1);

            typeof(BrokerSender).GetMethod(
                "MutePartition",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [topicPartition]);

            InvokeMaybeScaleConnections(sender, hasUnreadEvent: true);
            InvokeMaybeScaleConnections(sender, hasUnreadEvent: true);

            await pool.DidNotReceive().ShrinkConnectionGroupAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(4);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    private static object CreateCarryOver(ReadyBatch? batch = null)
    {
        Type carryOverType = typeof(BrokerSender).GetNestedType(
            "PartitionCarryOver",
            BindingFlags.NonPublic)!;
        object carryOver = Activator.CreateInstance(carryOverType)!;
        if (batch is null)
        {
            return carryOver;
        }

        Type batchReferenceType = typeof(BrokerSender).GetNestedType(
            "BatchReference",
            BindingFlags.NonPublic)!;
        object batchReference = Activator.CreateInstance(
            batchReferenceType,
            [batch, batch.Generation])!;
        carryOverType.GetMethod("Add")!.Invoke(carryOver, [batchReference]);
        return carryOver;
    }

    private static int InvokeMaybeScaleConnections(
        BrokerSender sender,
        object? carryOver = null,
        bool hasUnreadEvent = false)
    {
        return (int)typeof(BrokerSender).GetMethod(
            "MaybeScaleConnections",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [carryOver ?? CreateCarryOver(), hasUnreadEvent])!;
    }

    private static T GetField<T>(object instance, string fieldName)
    {
        return (T)instance.GetType().GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    }

    private static void SetField<T>(object instance, string fieldName, T value)
    {
        instance.GetType().GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    }

    private static async Task StopSendLoopAsync(BrokerSender sender)
    {
        GetField<CancellationTokenSource>(sender, "_cts").Cancel();
        await GetField<Task>(sender, "_sendLoopTask").WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task FirstScaleUp_InvalidatesEndpointPinnedSingleton()
    {
        ProducerOptions options = CreateOptions(idempotent: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection endpointConnection = Substitute.For<IKafkaConnection>();
        endpointConnection.IsConnected.Returns(true);
        IKafkaConnection indexedConnection = Substitute.For<IKafkaConnection>();
        indexedConnection.IsConnected.Returns(true);
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(endpointConnection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(indexedConnection);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        try
        {
            using (KafkaConnectionLease endpointLease = await GetConnectionLeaseAtIndexAsync(sender, 0))
            {
                await Assert.That(endpointLease.Connection).IsSameReferenceAs(endpointConnection);
            }

            typeof(BrokerSender).GetMethod(
                    "ApplyScaleUp",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(sender, [2, true]);

            using KafkaConnectionLease indexedLease = await GetConnectionLeaseAtIndexAsync(sender, 0);
            await Assert.That(indexedLease.Connection).IsSameReferenceAs(indexedConnection);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FirstScaleUp_WaitsForEndpointRequestsBeforeSwitchingSlotZero(bool idempotent)
    {
        ProducerOptions options = CreateOptions(idempotent);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection endpointConnection = Substitute.For<IKafkaConnection>();
        endpointConnection.IsConnected.Returns(true);
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        await StopSendLoopAsync(sender);

        try
        {
            GetPinnedConnections(sender)[0] = endpointConnection;
            SetField(sender, "_pendingScaleTask", Task.FromResult(2));
            SetField(sender, "_totalPendingResponseCount", 1);

            int draining = InvokeMaybeScaleConnections(sender);

            await Assert.That(draining).IsEqualTo(-1);
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(1);
            await Assert.That(GetField<Task<int>?>(sender, "_pendingScaleTask") is null).IsFalse();
            await Assert.That(GetPinnedConnections(sender)[0]).IsSameReferenceAs(endpointConnection);

            SetField(sender, "_totalPendingResponseCount", 0);
            int scaled = InvokeMaybeScaleConnections(sender);

            await Assert.That(scaled).IsEqualTo(2);
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(2);
            await Assert.That(GetField<Task<int>?>(sender, "_pendingScaleTask") is null).IsTrue();
            await Assert.That(GetPinnedConnections(sender)[0] is null).IsTrue();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FirstScaleUp_DrainExpiresCarryOverBeforeWaiting()
    {
        ProducerOptions options = CreateOptions(idempotent: true, deliveryTimeoutMs: 1);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        Exception? acknowledgementException = null;
        long testTimestamp = 0L;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledgementException = exception,
            getTimestamp: () => Volatile.Read(ref testTimestamp));
        await StopSendLoopAsync(sender);

        try
        {
            ReadyBatch batch = CreateTestBatch(valueTaskSourcePool, partition: 0);
            object carryOver = CreateCarryOver(batch);
            Volatile.Write(
                ref testTimestamp,
                batch.StopwatchCreatedTicks + options.DeliveryTimeoutTicks);
            SetField(sender, "_pendingScaleTask", Task.FromResult(2));
            SetField(sender, "_totalPendingResponseCount", 1);

            int draining = InvokeMaybeScaleConnections(sender, carryOver);
            int carryOverCount = (int)carryOver.GetType().GetProperty("Count")!.GetValue(carryOver)!;

            await Assert.That(draining).IsEqualTo(-1);
            await Assert.That(carryOverCount).IsEqualTo(0);
            await Assert.That(acknowledgementException).IsTypeOf<KafkaTimeoutException>();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task FirstScaleUp_SlotZeroReplacementAfterIdentityProofSkipsDrainAndKeepsPin()
    {
        ProducerOptions options = CreateOptions(idempotent: true);
        var accumulator = new RecordAccumulator(options);
        IKafkaConnection indexedConnection = Substitute.For<IKafkaConnection>();
        indexedConnection.IsConnected.Returns(true);
        var pool = new IdentityAwareConnectionPool(
            Substitute.For<IConnectionPool>(),
            brokerId: 1,
            index: 0,
            indexedConnection,
            replaceAfterFirstIdentityCheck: true);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: false);
        await StopSendLoopAsync(sender);

        try
        {
            GetPinnedConnections(sender)[0] = indexedConnection;
            SetField(sender, "_pendingScaleTask", Task.FromResult(2));
            SetField(sender, "_totalPendingResponseCount", 1);

            int scaled = InvokeMaybeScaleConnections(sender);

            await Assert.That(scaled).IsEqualTo(2);
            await Assert.That(GetField<int>(sender, "_connectionCount")).IsEqualTo(2);
            await Assert.That(GetField<Task<int>?>(sender, "_pendingScaleTask") is null).IsTrue();
            await Assert.That(GetPinnedConnections(sender)[0]).IsSameReferenceAs(indexedConnection);
            await Assert.That(pool.IdentityCheckCount).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Arguments(false, false, true)]
    [Arguments(true, true, true)]
    [Arguments(true, false, false)]
    public async Task SingleSlot_ReconnectsThroughExpectedPoolPath(
        bool canPhysicallyShrinkConnections,
        bool scaleBeforeReconnect,
        bool expectsIndexedConnection)
    {
        ProducerOptions options = CreateOptions(idempotent: true);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection disconnectedConnection = Substitute.For<IKafkaConnection>();
        disconnectedConnection.IsConnected.Returns(false);
        IKafkaConnection unindexedConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection indexedConnection = Substitute.For<IKafkaConnection>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(unindexedConnection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(indexedConnection);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: canPhysicallyShrinkConnections);

        try
        {
            if (scaleBeforeReconnect)
            {
                typeof(BrokerSender).GetMethod(
                    "ApplyScaleUp",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(sender, [2, true]);
                typeof(BrokerSender).GetField(
                    "_connectionCount",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(sender, 1);
            }

            IKafkaConnection?[] pinnedConnections = GetPinnedConnections(sender);
            pinnedConnections[0] = disconnectedConnection;

            using KafkaConnectionLease connectionLease = await GetConnectionLeaseAtIndexAsync(sender, 0);
            IKafkaConnection connection = connectionLease.Connection;

            await Assert.That(connection).IsSameReferenceAs(
                expectsIndexedConnection ? indexedConnection : unindexedConnection);

            if (expectsIndexedConnection)
            {
                await pool.DidNotReceive().GetConnectionAsync(
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>());
            }
            else
            {
                await pool.DidNotReceive().GetConnectionByIndexAsync(
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>());
            }
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task GetConnectionLeaseAtIndexAsync_PinnedConnection_HoldsLeaseUntilDisposed()
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var connection = new TestKafkaConnection();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: false);

        try
        {
            IKafkaConnection?[] pinnedConnections = GetPinnedConnections(sender);
            pinnedConnections[0] = connection;
            using var sendTimeout = new SendTimeout(1_500, CancellationToken.None);

            ValueTask<KafkaConnectionLease> pendingLease = GetConnectionLeaseAtIndexAsync(sender, 0, sendTimeout);

            // The steady-state lease completes synchronously and never starts the send budget.
            await Assert.That(pendingLease.IsCompletedSuccessfully).IsTrue();
            await Assert.That(sendTimeout.IsArmed).IsFalse();
            using (KafkaConnectionLease connectionLease = await pendingLease)
            {
                await Assert.That(connectionLease.Connection).IsSameReferenceAs(connection);
                await Assert.That(((IRetirableKafkaConnection)connection).LeaseCount).IsEqualTo(1);
            }

            await Assert.That(((IRetirableKafkaConnection)connection).LeaseCount).IsEqualTo(0);
            await pool.DidNotReceive().GetConnectionByIndexAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            await sender.DisposeAsync();
        }
    }

    [Test]
    public async Task GetConnectionLeaseAtIndexAsync_RetiredPinnedConnection_UsesCurrentPoolSlot()
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var retiredConnection = new TestKafkaConnection();
        var replacementConnection = new TestKafkaConnection();
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(replacementConnection);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: false);

        try
        {
            IKafkaConnection?[] pinnedConnections = GetPinnedConnections(sender);
            pinnedConnections[0] = retiredConnection;
            ((IRetirableKafkaConnection)retiredConnection).BeginRetirement();
            using var sendTimeout = new SendTimeout(1_500, CancellationToken.None);

            using (KafkaConnectionLease connectionLease = await GetConnectionLeaseAtIndexAsync(sender, 0, sendTimeout))
            {
                // Waiting for the pool slot is the only part of an acked send under the budget.
                await Assert.That(sendTimeout.IsArmed).IsTrue();
                await Assert.That(connectionLease.Connection).IsSameReferenceAs(replacementConnection);
                await Assert.That(((IRetirableKafkaConnection)replacementConnection).LeaseCount).IsEqualTo(1);
            }

            await Assert.That(pinnedConnections[0]).IsSameReferenceAs(replacementConnection);
            await Assert.That(((IRetirableKafkaConnection)retiredConnection).LeaseCount).IsEqualTo(0);
            await Assert.That(((IRetirableKafkaConnection)replacementConnection).LeaseCount).IsEqualTo(0);
        }
        finally
        {
            await sender.DisposeAsync();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_LateShrinkCompletion_DisposesRemovedConnection(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var shrinkCompletion = new TaskCompletionSource<IKafkaConnection?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var removedConnection = new TestKafkaConnection();

        typeof(BrokerSender).GetField(
            "_pendingShrinkTask",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, shrinkCompletion.Task);

        await sender.DisposeAsync();

        shrinkCompletion.SetResult(removedConnection);
        while (Volatile.Read(ref removedConnection.DisposeCalls) == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(1);
    }

    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_CompletedShrinkResult_WaitsForLeasedConnection(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        typeof(BrokerSender).GetField(
            "_pendingShrinkTask",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, Task.FromResult<IKafkaConnection?>(removedConnection));

        await AssertDisposeWaitsForLeaseAsync(
            sender,
            removedConnection,
            retirableConnection,
            cancellationToken);
    }

    [Test]
    [Arguments("_drainingConnection")]
    [Arguments("_retiringConnection")]
    [Timeout(10_000)]
    public async Task DisposeAsync_ParkedConnection_WaitsForLeasedConnection(
        string connectionFieldName,
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        typeof(BrokerSender).GetField(
            connectionFieldName,
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, removedConnection);

        await AssertDisposeWaitsForLeaseAsync(
            sender,
            removedConnection,
            retirableConnection,
            cancellationToken);
    }

    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_InFlightRetirementDrain_WaitsForLeasedConnection(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);

        // The send loop also calls MaybeDrainAndDisposeConnection. Stop it so that only this
        // test takes the parked connection; otherwise both callers can start a drain for it.
        await StopSendLoopAsync(sender);

        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        typeof(BrokerSender).GetField(
            "_drainingConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, removedConnection);

        typeof(BrokerSender).GetMethod(
            "MaybeDrainAndDisposeConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, null);

        await AssertDisposeWaitsForLeaseAsync(
            sender,
            removedConnection,
            retirableConnection,
            cancellationToken);
    }

    [Test]
    [Timeout(15_000)]
    public async Task DisposeAsync_SharedDrainTimeout_ContinuesWaitingForLease(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: null,
            canPhysicallyShrinkConnections: false,
            disposalDrainTimeout: TimeSpan.FromMilliseconds(25));
        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        typeof(BrokerSender).GetField(
            "_drainingConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, removedConnection);

        try
        {
            await sender.DisposeAsync().AsTask().WaitAsync(cancellationToken);

            await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(0);
            await Assert.That(Volatile.Read(ref removedConnection.CompleteRetirementCalls)).IsEqualTo(0);
        }
        finally
        {
            retirableConnection.ReleaseLease();
            await removedConnection.DisposeStarted.Task.WaitAsync(cancellationToken);
        }

        await Assert.That(Volatile.Read(ref removedConnection.CompleteRetirementCalls)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(1);
    }

    [Test]
    [Timeout(15_000)]
    public async Task DisposeAsync_OwnedDrain_WaitsForLeaseWithoutTimeout(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        await using var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        typeof(BrokerSender).GetField(
            "_drainingConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sender, removedConnection);

        Task dispose = sender.DisposeAsync().AsTask();
        try
        {
            await removedConnection.LeaseCountObserved.Task.WaitAsync(cancellationToken);
            await Assert.That(dispose.IsCompleted).IsFalse();
            await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(0);
        }
        finally
        {
            retirableConnection.ReleaseLease();
            await dispose.WaitAsync(cancellationToken);
        }

        await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(1);
    }

    [Test]
    [Timeout(10_000)]
    public async Task ApplyScaleDown_CancelledSender_KeepsRetirementDrainAlive(
        CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        var removedConnection = new TestKafkaConnection();
        var retirableConnection = (IRetirableKafkaConnection)removedConnection;
        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();

        // Cancel the sender and wait for its loop to exit, so it cannot also drain the connection.
        await StopSendLoopAsync(sender);

        typeof(BrokerSender).GetMethod(
            "ApplyScaleDown",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sender, [removedConnection]);

        try
        {
            await removedConnection.LeaseCountObserved.Task.WaitAsync(cancellationToken);
            await Assert.That(removedConnection.DisposeStarted.Task.IsCompleted).IsFalse();
            await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(0);
        }
        finally
        {
            retirableConnection.ReleaseLease();
            await removedConnection.DisposeStarted.Task.WaitAsync(cancellationToken);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }

        await Assert.That(Volatile.Read(ref removedConnection.CompleteRetirementCalls)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref removedConnection.DisposeCalls)).IsEqualTo(1);
    }

    [Test]
    public async Task ApplyScaleDown_EmptyRemovedSlot_DisposesConnectionImmediately()
    {
        ProducerOptions options = CreateOptions(idempotent: false);
        var accumulator = new RecordAccumulator(options);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        int disposeThreadId = 0;
        IKafkaConnection removedConnection = Substitute.For<IKafkaConnection>();
        removedConnection.DisposeAsync().Returns(_ =>
        {
            Interlocked.CompareExchange(
                ref disposeThreadId,
                Environment.CurrentManagedThreadId,
                comparand: 0);
            return ValueTask.CompletedTask;
        });
        BrokerSender sender = CreateSender(pool, options, accumulator, onAcknowledgement: null);
        sender.RequestCancellation();
        await GetField<Task>(sender, "_sendLoopTask");

        try
        {
            MethodInfo applyScaleDown = typeof(BrokerSender).GetMethod(
                "ApplyScaleDown",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            int applyThreadId = Environment.CurrentManagedThreadId;
            applyScaleDown.Invoke(sender, [removedConnection]);

            await Assert.That(Volatile.Read(ref disposeThreadId)).IsEqualTo(applyThreadId);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task RedeliverOrFailOnLoopExit_PastDeliveryDeadline_FailsWithTimeout(CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions(idempotent: false, deliveryTimeoutMs: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        Exception? ackException = null;
        int reroutedCount = 0;
        BrokerSender sender = CreateSender(pool, options, accumulator,
            (_, _, _, _, ex) => ackException = ex,
            rerouteBatch: (_, _) => reroutedCount++);

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, partition: 0);
            await Task.Delay(20, cancellationToken); // Let the 1ms delivery deadline pass

            sender.RedeliverOrFailOnLoopExit(batch, redeliver: true,
                new ObjectDisposedException(nameof(BrokerSender)));

            await Assert.That(reroutedCount).IsEqualTo(0);
            await Assert.That(ackException).IsTypeOf<KafkaTimeoutException>();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    private sealed class IdentityAwareConnectionPool(
        IConnectionPool inner,
        int brokerId,
        int index,
        IKafkaConnection connection,
        bool replaceAfterFirstIdentityCheck = false) : IConnectionPool, IConnectionGroupIdentitySource
    {
        private int _identityCheckCount;

        public int IdentityCheckCount => Volatile.Read(ref _identityCheckCount);

        public ValueTask<IKafkaConnection> GetConnectionAsync(
            int requestedBrokerId,
            CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(requestedBrokerId, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(
            int requestedBrokerId,
            int requestedIndex,
            CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionByIndexAsync(requestedBrokerId, requestedIndex, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionAsync(
            string host,
            int port,
            CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(host, port, cancellationToken);
        }

        public void RegisterBroker(int requestedBrokerId, string host, int port)
        {
            inner.RegisterBroker(requestedBrokerId, host, port);
        }

        public ValueTask<int> ScaleConnectionGroupAsync(
            int requestedBrokerId,
            int newCount,
            CancellationToken cancellationToken = default)
        {
            return inner.ScaleConnectionGroupAsync(requestedBrokerId, newCount, cancellationToken);
        }

        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(
            int requestedBrokerId,
            int newCount,
            CancellationToken cancellationToken = default)
        {
            return inner.ShrinkConnectionGroupAsync(requestedBrokerId, newCount, cancellationToken);
        }

        public ValueTask RemoveConnectionAsync(int requestedBrokerId)
        {
            return inner.RemoveConnectionAsync(requestedBrokerId);
        }

        public ValueTask CloseAllAsync()
        {
            return inner.CloseAllAsync();
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }

        public bool IsConnectionAtIndex(
            int requestedBrokerId,
            int requestedIndex,
            IKafkaConnection requestedConnection)
        {
            int identityCheckCount = Interlocked.Increment(ref _identityCheckCount);
            return requestedBrokerId == brokerId
            && requestedIndex == index
            && ReferenceEquals(requestedConnection, connection)
            && (!replaceAfterFirstIdentityCheck || identityCheckCount == 1);
        }
    }
}
