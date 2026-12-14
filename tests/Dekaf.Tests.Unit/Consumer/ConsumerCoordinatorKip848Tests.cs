using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Unit tests for KIP-848 consumer group coordinator path.
/// Verifies the ConsumerGroupHeartbeat-based state machine, assignment handling,
/// error recovery, leave, and static membership.
/// </summary>
public sealed partial class ConsumerCoordinatorKip848Tests : IAsyncDisposable
{
    [Test]
    public async Task PublicConstructor_PreservesSixParameterBinarySignature()
    {
        ConstructorInfo? constructor = typeof(ConsumerCoordinator).GetConstructor(
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            [
                typeof(ConsumerOptions),
                typeof(IConnectionPool),
                typeof(MetadataManager),
                typeof(Microsoft.Extensions.Logging.ILogger<ConsumerCoordinator>),
                typeof(Func<int>),
                typeof(Action<IReadOnlyList<TopicPartition>>)
            ],
            modifiers: null);

        await Assert.That(constructor).IsNotNull();
    }

    [Test]
    public async Task TelemetryMemberId_OnlyReportsJoinedCurrentIdentity()
    {
        await using var coordinator = new ConsumerCoordinator(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"], GroupId = "telemetry" },
            _connectionPool, _metadataManager);
        BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(ConsumerCoordinator);
        type.GetField("_memberId", flags)!.SetValue(coordinator, "old-member");
        type.GetField("_generationId", flags)!.SetValue(coordinator, 1);
        await Assert.That(coordinator.CaptureTelemetryMemberId()).IsNull();
        type.GetField("_state", flags)!.SetValue(coordinator, CoordinatorState.Stable);
        await Assert.That(coordinator.CaptureTelemetryMemberId()).IsEqualTo("old-member");
        type.GetField("_generationId", flags)!.SetValue(coordinator, -2);
        await Assert.That(coordinator.CaptureTelemetryMemberId()).IsNull();
        type.GetField("_memberId", flags)!.SetValue(coordinator, "new-member");
        type.GetField("_generationId", flags)!.SetValue(coordinator, 2);
        await Assert.That(coordinator.CaptureTelemetryMemberId()).IsEqualTo("new-member");
        await coordinator.DisposeAsync();
        await Assert.That(coordinator.CaptureTelemetryMemberId()).IsNull();
    }

    private static readonly Guid s_testTopicId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly IConnectionPool _connectionPool;
    private readonly IKafkaConnection _connection;
    private readonly MetadataManager _metadataManager;

    public ConsumerCoordinatorKip848Tests()
    {
        _connectionPool = Substitute.For<IConnectionPool>();
        _connection = Substitute.For<IKafkaConnection>();

        _connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(_connection));

        _connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(_connection));

        _metadataManager = new MetadataManager(_connectionPool, ["localhost:9092"]);

        // Seed broker API versions so the ConsumerGroupHeartbeat version guard passes
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        _metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);

        // Seed cluster metadata with a broker and topic (including TopicId for UUID resolution)
        _metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "test-topic",
                    TopicId = s_testTopicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            PartitionIndex = 0,
                            LeaderId = 0,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        },
                        new PartitionMetadata
                        {
                            PartitionIndex = 1,
                            LeaderId = 0,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        }
                    ]
                }
            ]
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _metadataManager.DisposeAsync();
    }

    private static ConsumerOptions CreateConsumerProtocolOptions(
        string groupId = "test-group",
        IRebalanceListener? rebalanceListener = null,
        string? groupInstanceId = null,
        string? groupRemoteAssignor = null,
        string? clientRack = null,
        int heartbeatIntervalMs = 3000,
        int rebalanceTimeoutMs = 30000,
        int maxPollIntervalMs = 300000,
        int retryBackoffMs = 100,
        int retryBackoffMaxMs = 1000,
        IConsumerAwareRebalanceListener? consumerAwareRebalanceListener = null,
        IRebalanceListener[]? additionalRebalanceListeners = null,
        int sessionTimeoutMs = 45000,
        int defaultApiTimeoutMs = 60000,
        int requestTimeoutMs = 30000)
    {
        return new()
        {
            SessionTimeoutMs = sessionTimeoutMs,
            DefaultApiTimeoutMs = defaultApiTimeoutMs,
            RequestTimeoutMs = requestTimeoutMs,
            BootstrapServers = ["localhost:9092"],
            GroupId = groupId,
            GroupRemoteAssignor = groupRemoteAssignor,
            GroupInstanceId = groupInstanceId,
            ClientRack = clientRack,
            RebalanceListener = rebalanceListener,
            ConsumerAwareRebalanceListener = consumerAwareRebalanceListener,
            AdditionalRebalanceListeners = additionalRebalanceListeners,
            HeartbeatIntervalMs = heartbeatIntervalMs,
            RebalanceTimeoutMs = rebalanceTimeoutMs,
            MaxPollIntervalMs = maxPollIntervalMs,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMaxMs
        };
    }

    [Test]
    public async Task FindCoordinator_GroupAuthorizationFailureIsTypedAndNeverRetried()
    {
        _connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators = [new Coordinator
                {
                    Key = "test-group",
                    NodeId = -1,
                    Host = string.Empty,
                    Port = -1,
                    ErrorCode = ErrorCode.GroupAuthorizationFailed
                }]
            }));
        await using var coordinator = new ConsumerCoordinator(CreateConsumerProtocolOptions(), _connectionPool, _metadataManager);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        AuthorizationException? exception = await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, timeout.Token))
            .Throws<AuthorizationException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await _connection.Received(1).SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Any<FindCoordinatorRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    private void SetupFindCoordinator()
    {
        _connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "test-group",
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
    }

    private void SetupConsumerGroupHeartbeat(
        string memberId = "member-1",
        int memberEpoch = 1,
        int heartbeatIntervalMs = 5000,
        ConsumerGroupHeartbeatAssignment? assignment = null,
        ErrorCode errorCode = ErrorCode.None)
    {
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = errorCode,
                MemberId = memberId,
                MemberEpoch = memberEpoch,
                HeartbeatIntervalMs = heartbeatIntervalMs,
                Assignment = assignment
            }));
    }

    private void SetupSuccessfulConsumerProtocolJoin(
        string memberId = "member-1",
        int memberEpoch = 1,
        ConsumerGroupHeartbeatAssignment? assignment = null)
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(memberId, memberEpoch, assignment: assignment);
    }

    /// <summary>
    /// Runs one steady heartbeat, then delivers the callbacks it queued as the owner's next read
    /// does. Use <see cref="InvokeSteadyConsumerGroupHeartbeatOnlyAsync"/> for the heartbeat alone.
    /// </summary>
    private static async ValueTask InvokeSteadyConsumerGroupHeartbeatAsync(ConsumerCoordinator coordinator)
    {
        await InvokeSteadyConsumerGroupHeartbeatOnlyAsync(coordinator);
        await coordinator.DeliverQueuedCallbacksForTestAsync();
    }

    /// <summary>Runs one steady heartbeat; the callbacks it queues stay queued for a read.</summary>
    private static async ValueTask InvokeSteadyConsumerGroupHeartbeatOnlyAsync(ConsumerCoordinator coordinator)
    {
        MethodInfo? method = typeof(ConsumerCoordinator).GetMethod(
            "SendConsumerGroupHeartbeatAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);

        int coordinatorId = GetPrivateField<int>(coordinator, "_coordinatorId");
        object result = method!.Invoke(
            coordinator,
            [coordinatorId, false, true, new System.Runtime.CompilerServices.StrongBox<int>(), CancellationToken.None])!;
        var task = (Task)result.GetType().GetMethod("AsTask")!.Invoke(result, null)!;
        await task;
    }

    /// <summary>
    /// Reports <paramref name="partitions"/> lost the way the coordinator does: a fence queues
    /// them, and the ordered drain delivers them.
    /// </summary>
    private static ValueTask InvokePartitionsLostAsync(
        ConsumerCoordinator coordinator,
        IReadOnlyList<TopicPartition> partitions)
    {
        SetPrivateField(coordinator, "_assignedPartitions", new HashSet<TopicPartition>(partitions));
        typeof(ConsumerCoordinator)
            .GetMethod("FenceMembership", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(coordinator, [false]);

        MethodInfo drain = typeof(ConsumerCoordinator).GetMethod(
            "InvokePendingRebalanceCallbacksAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("InvokePendingRebalanceCallbacksAsync method not found.");

        return (ValueTask)(drain.Invoke(coordinator, [CancellationToken.None])
            ?? throw new InvalidOperationException("InvokePendingRebalanceCallbacksAsync returned null."));
    }

    private static Task InvokeConsumerProtocolHeartbeatLoopAsync(
        ConsumerCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        MethodInfo? method = typeof(ConsumerCoordinator).GetMethod(
            "ConsumerProtocolHeartbeatLoopAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);

        return (Task)method!.Invoke(coordinator, [cancellationToken])!;
    }

    private static ValueTask InvokeFindCoordinatorAsync(
        ConsumerCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        MethodInfo? method = typeof(ConsumerCoordinator).GetMethod(
            "FindCoordinatorAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);

        return (ValueTask)method!.Invoke(coordinator, [cancellationToken])!;
    }

    private static ConsumerGroupHeartbeatAssignment CreateAssignment(
        Guid topicId, params int[] partitions)
    {
        return new ConsumerGroupHeartbeatAssignment
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId,
                    Partitions = partitions
                }
            ],
            PendingTopicPartitions = []
        };
    }

    private static ConsumerGroupHeartbeatAssignment CreateAssignmentWithNewPartitions(
        Guid topicId,
        IReadOnlyList<int> partitions,
        IReadOnlyList<int> newPartitions)
    {
        return new()
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId,
                    Partitions = partitions,
                    NewPartitions = newPartitions
                }
            ],
            PendingTopicPartitions = []
        };
    }

    private static long GetCoordinatorLongField(ConsumerCoordinator coordinator, string fieldName)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found.");

        return (long)field.GetValue(coordinator)!;
    }

    private static void SetCoordinatorLongField(
        ConsumerCoordinator coordinator,
        string fieldName,
        long value)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found.");

        field.SetValue(coordinator, value);
    }

    private static async Task AssertOwnedTopicPartitionsAsync(
        IReadOnlyList<ConsumerGroupHeartbeatTopicPartitions>? topicPartitions,
        Guid topicId,
        params int[] partitions)
    {
        await Assert.That(topicPartitions).IsNotNull();
        await Assert.That(topicPartitions!).Count().IsEqualTo(1);
        await Assert.That(topicPartitions![0].TopicId).IsEqualTo(topicId);
        await Assert.That(topicPartitions![0].Partitions).Count().IsEqualTo(partitions.Length);

        for (int i = 0; i < partitions.Length; i++)
        {
            await Assert.That(topicPartitions![0].Partitions[i]).IsEqualTo(partitions[i]);
        }
    }

    #region Broker Version Guard

    [Test]
    public async Task ConsumerProtocol_BrokerWithoutConsumerGroupHeartbeat_ThrowsBrokerVersionException()
    {
        // Create a MetadataManager without ConsumerGroupHeartbeat API seeded
        var noHeartbeatManager = new MetadataManager(_connectionPool, ["localhost:9092"]);
        noHeartbeatManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        // Deliberately NOT setting ConsumerGroupHeartbeat

        noHeartbeatManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics = []
        });
        SetupFindCoordinator();

        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(), _connectionPool, noHeartbeatManager);

        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None))
            .Throws<BrokerVersionException>()
            .WithMessageContaining("Kafka 4.0");
        await Assert.That(coordinator.CaptureGroupStatus().LastHeartbeatFailure)
            .Contains("Kafka 4.0");

        await noHeartbeatManager.DisposeAsync();
    }

    #endregion

    #region Initial Join Tests

    [Test]
    public async Task ConsumerProtocol_SuccessfulJoin_TransitionsToStable()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
    }

    [Test]
    public async Task ConsumerProtocol_BrokerAdvertisesUnreleasedV2_UsesReleasedV1()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 2);
        SetupSuccessfulConsumerProtocolJoin();
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(), _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Any<ConsumerGroupHeartbeatRequest>(),
            Arg.Is<short>(version => version == 1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_SuccessfulJoin_SetsMemberId()
    {
        SetupSuccessfulConsumerProtocolJoin(memberId: "kip848-member-42");
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.MemberId).IsEqualTo("kip848-member-42");
    }

    [Test]
    public async Task ConsumerProtocol_SuccessfulJoin_SetsMemberEpochAsGenerationId()
    {
        SetupSuccessfulConsumerProtocolJoin(memberEpoch: 5);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        // MemberEpoch is stored in GenerationId for offset commit compatibility
        await Assert.That(coordinator.GenerationId).IsEqualTo(5);
    }

    [Test]
    public async Task ConsumerProtocol_SuccessfulSlowJoin_RefreshesPollDeadline()
    {
        SetupFindCoordinator();
        ConsumerOptions options = CreateConsumerProtocolOptions(maxPollIntervalMs: 50);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        long staleTimestamp = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SetCoordinatorLongField(coordinator, "_lastPollTimestamp", staleTimestamp);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 60_000
                });
            });

        coordinator.BeginForegroundPollActivity();
        try
        {
            await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        }
        finally
        {
            coordinator.EndForegroundPollActivity();
        }

        await Assert.That(GetCoordinatorLongField(coordinator, "_lastPollTimestamp"))
            .IsGreaterThan(staleTimestamp);
    }

    [Test]
    public async Task ConsumerProtocol_BackgroundRejoin_DoesNotRefreshPollDeadline()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };
        coordinator.BeginForegroundPollActivity();
        try
        {
            await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        }
        finally
        {
            coordinator.EndForegroundPollActivity();
        }

        await coordinator.StopHeartbeatAsync();

        coordinator.RequestRejoin();
        long staleTimestamp = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        SetCoordinatorLongField(coordinator, "_lastPollTimestamp", staleTimestamp);

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await Assert.That(GetCoordinatorLongField(coordinator, "_lastPollTimestamp"))
            .IsEqualTo(staleTimestamp);
    }

    [Test]
    public async Task ConsumerProtocol_InitialJoin_SendsConfiguredRebalanceTimeout()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceTimeoutMs: 30_000,
            maxPollIntervalMs: 12_345);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(request => request != null && request.RebalanceTimeoutMs == 30_000),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RecordPollAsync_OverdueStableMember_ExpiresAssignmentBeforeReturning()
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(
            heartbeatIntervalMs: 60_000,
            assignment: CreateAssignment(s_testTopicId, 0, 1));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        long overdueTimestamp = Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L);
        SetCoordinatorLongField(coordinator, "_lastPollTimestamp", overdueTimestamp);
        long pollVersion = GetCoordinatorLongField(coordinator, "_pollVersion");

        await coordinator.RecordPollAsync(CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.Assignment).IsEmpty();
        await Assert.That(GetCoordinatorLongField(coordinator, "_lastPollTimestamp"))
            .IsGreaterThan(overdueTimestamp);
        await Assert.That(GetCoordinatorLongField(coordinator, "_pollVersion"))
            .IsEqualTo(pollVersion + 1);
        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(request => request != null && request.MemberEpoch == -1),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RecordPollAsync_OverdueUnjoinedMember_RefreshesDeadline()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions(maxPollIntervalMs: 50);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        long overdueTimestamp = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        SetCoordinatorLongField(coordinator, "_lastPollTimestamp", overdueTimestamp);
        long pollVersion = GetCoordinatorLongField(coordinator, "_pollVersion");

        await coordinator.RecordPollAsync(CancellationToken.None);

        await Assert.That(GetCoordinatorLongField(coordinator, "_lastPollTimestamp"))
            .IsGreaterThan(overdueTimestamp);
        await Assert.That(GetCoordinatorLongField(coordinator, "_pollVersion"))
            .IsEqualTo(pollVersion + 1);
    }

    [Test]
    public async Task RecordPollAsync_ActiveForegroundPollActivity_DoesNotExpireMember()
    {
        SetupSuccessfulConsumerProtocolJoin();
        // Only the rewound timestamp below may exceed the interval. With a short interval, a delay in the
        // test expires the member for real.
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        coordinator.BeginForegroundPollActivity();
        try
        {
            SetCoordinatorLongField(
                coordinator,
                "_lastPollTimestamp",
                Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

            await coordinator.RecordPollAsync(CancellationToken.None);

            await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
            await _connection.DidNotReceive().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Is<ConsumerGroupHeartbeatRequest>(request => request != null && request.MemberEpoch == -1),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            coordinator.EndForegroundPollActivity();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task ConsumerProtocol_SteadyHeartbeat_CrossesMaxPollWhileAcquiringConnection_DoesNotSend(
        CancellationToken cancellationToken)
    {
        SetupSuccessfulConsumerProtocolJoin();
        // Only the rewound timestamp below may exceed the interval. With a short interval, a delay in the
        // test expires the member for real.
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();
        // Isolate the explicit heartbeat below from calls completed before the background loop stopped.
        _connection.ClearReceivedCalls();

        var connectionRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionAvailable = new TaskCompletionSource<IKafkaConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionPool.GetConnectionByIndexAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectionRequested.TrySetResult();
                return new ValueTask<IKafkaConnection>(connectionAvailable.Task);
            });

        Task heartbeat = InvokeSteadyConsumerGroupHeartbeatAsync(coordinator).AsTask();
        await TestWait.ForSignalAsync(connectionRequested.Task, heartbeat, cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
        connectionAvailable.SetResult(_connection);

        await heartbeat.WaitAsync(cancellationToken);

        await _connection.DidNotReceive().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(request => request != null && request.MemberEpoch > 0),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Timeout(30_000)]
    public async Task ConsumerProtocol_SteadyHeartbeat_CrossesMaxPollWhileAwaitingResponse_DiscardsResponse(
        CancellationToken cancellationToken)
    {
        SetupSuccessfulConsumerProtocolJoin();
        // Only the rewound timestamp below may exceed the interval. With a short interval, a delay in the
        // test expires the member for real.
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        var heartbeatSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeatResponse = new TaskCompletionSource<ConsumerGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                heartbeatSent.TrySetResult();
                return new ValueTask<ConsumerGroupHeartbeatResponse>(heartbeatResponse.Task);
            });

        Task heartbeat = InvokeSteadyConsumerGroupHeartbeatAsync(coordinator).AsTask();
        await TestWait.ForSignalAsync(heartbeatSent.Task, heartbeat, cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
        heartbeatResponse.SetResult(new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 99,
            HeartbeatIntervalMs = 60_000
        });

        await heartbeat.WaitAsync(cancellationToken);

        await Assert.That(coordinator.GenerationId).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_RejoinCommitFence_DoesNotSuppressSteadyHeartbeat()
    {
        SetupFindCoordinator();
        int steadyHeartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch > 0)
                {
                    Interlocked.Increment(ref steadyHeartbeatCount);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = request.MemberEpoch > 0 ? request.MemberEpoch : 1,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, 0)
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.RecordPollAsync(CancellationToken.None);
        SetCoordinatorLongField(coordinator, "_maxPollExpiredAtPollVersion", 0);
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(steadyHeartbeatCount).IsEqualTo(1);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_MaxPollIntervalExceeded_LeavesDynamicMember(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var leaveRequest = new TaskCompletionSource<ConsumerGroupHeartbeatRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == -1)
                {
                    leaveRequest.TrySetResult(request);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = request.MemberEpoch == -1 ? -1 : 1,
                    HeartbeatIntervalMs = 10
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 10,
            maxPollIntervalMs: 50);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);

        ConsumerGroupHeartbeatRequest request = await leaveRequest.Task.WaitAsync(cancellationToken);
        await Assert.That(request.MemberEpoch).IsEqualTo(-1);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_StaticMaxPollExpiry_RejoinsWithEpochZeroAndSameMemberId(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var leaveRequest = new TaskCompletionSource<ConsumerGroupHeartbeatRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rejoinRequest = new TaskCompletionSource<ConsumerGroupHeartbeatRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int rejoining = 0;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (Volatile.Read(ref rejoining) == 1)
                {
                    rejoinRequest.TrySetResult(request);
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = 2,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                if (request.MemberEpoch == -2)
                {
                    leaveRequest.TrySetResult(request);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = request.MemberEpoch == -2 ? -2 : 1,
                    HeartbeatIntervalMs = 10
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            groupInstanceId: "static-1",
            heartbeatIntervalMs: 10,
            maxPollIntervalMs: 50);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        ConsumerGroupHeartbeatRequest leave = await leaveRequest.Task.WaitAsync(cancellationToken);

        await Assert.That(leave.MemberId).IsEqualTo("member-1");
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);

        Volatile.Write(ref rejoining, 1);
        // Prefetch calls EnsureActiveGroupAsync without recording foreground poll progress.
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);

        await Assert.That(rejoinRequest.Task.IsCompleted).IsFalse();
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);

        await coordinator.RecordPollAsync(cancellationToken);
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);

        ConsumerGroupHeartbeatRequest rejoin = await rejoinRequest.Task.WaitAsync(cancellationToken);
        await Assert.That(rejoin.MemberId).IsEqualTo("member-1");
        // Epoch -2 would be another temporary static leave; a static member rejoins with 0.
        await Assert.That(rejoin.MemberEpoch).IsEqualTo(0);
        await Assert.That(rejoin.InstanceId).IsEqualTo("static-1");
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_MaxPollIntervalExceeded_RejectsCommitWhenLeaveFails(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var leaveAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == -1)
                {
                    leaveAttempted.TrySetResult();
                    return ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                        new InvalidOperationException("leave failed"));
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 10
                });
            });

        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);
        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, cancellationToken);
        await Assert.That(leaveAttempted.Task.IsCompleted).IsTrue();

        GroupException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    cancellationToken))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_ForegroundExpiry_StopsConcurrentStaleHeartbeat(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var leaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaveResponse = new TaskCompletionSource<ConsumerGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int steadyHeartbeatCount = 0;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == 0)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = 1,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                if (request.MemberEpoch == -1)
                {
                    leaveStarted.TrySetResult();
                    return new ValueTask<ConsumerGroupHeartbeatResponse>(leaveResponse.Task);
                }

                Interlocked.Increment(ref steadyHeartbeatCount);
                return ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                    new GroupException(ErrorCode.FencedMemberEpoch, "stale heartbeat"));
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        Task foregroundPoll = coordinator.RecordPollAsync(cancellationToken).AsTask();
        await leaveStarted.Task.WaitAsync(cancellationToken);
        Task competingHeartbeat = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, cancellationToken);

        leaveResponse.TrySetException(new InvalidOperationException("leave failed"));
        await foregroundPoll;
        await competingHeartbeat.WaitAsync(cancellationToken);

        await Assert.That(steadyHeartbeatCount).IsEqualTo(0);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_ForegroundExpiry_DropsInFlightHeartbeatResponseAfterRejoin(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var steadyHeartbeatStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var steadyHeartbeatResponse = new TaskCompletionSource<ConsumerGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int joinCount = 0;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == 0)
                {
                    int memberEpoch = Interlocked.Increment(ref joinCount) == 1 ? 1 : 3;
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = memberEpoch,
                        HeartbeatIntervalMs = 60_000,
                        Assignment = CreateAssignment(s_testTopicId, 0)
                    });
                }

                if (request.MemberEpoch == -1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = -1,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                steadyHeartbeatStarted.TrySetResult();
                return new ValueTask<ConsumerGroupHeartbeatResponse>(steadyHeartbeatResponse.Task);
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);

        Task inFlightHeartbeat = InvokeSteadyConsumerGroupHeartbeatAsync(coordinator).AsTask();
        await steadyHeartbeatStarted.Task.WaitAsync(cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        await coordinator.RecordPollAsync(cancellationToken);
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        steadyHeartbeatResponse.TrySetResult(new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 2,
            HeartbeatIntervalMs = 60_000,
            Assignment = CreateAssignment(s_testTopicId, 1)
        });
        await inFlightHeartbeat;

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(3);
        await Assert.That(coordinator.Assignment).Count().IsEqualTo(1);
        await Assert.That(coordinator.Assignment).Contains(new TopicPartition("test-topic", 0));
        await Assert.That(coordinator.Assignment).DoesNotContain(new TopicPartition("test-topic", 1));
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_ExpiryWaitsForPublishedHeartbeatCallbacks(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var revocationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int assignedCallbackCount = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsRevokedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                revocationStarted.TrySetResult();
                return new ValueTask(releaseRevocation.Task);
            });
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref assignedCallbackCount);
                return ValueTask.CompletedTask;
            });

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == -1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = -1,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                bool isInitial = request.MemberEpoch == 0;
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = isInitial ? 1 : 2,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, isInitial ? 0 : 1)
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        Task steadyHeartbeat = InvokeSteadyConsumerGroupHeartbeatAsync(coordinator).AsTask();
        await revocationStarted.Task.WaitAsync(cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        Task expiration = coordinator.RecordPollAsync(cancellationToken).AsTask();
        await Assert.That(expiration.IsCompleted).IsFalse();

        releaseRevocation.TrySetResult();
        await steadyHeartbeat.WaitAsync(cancellationToken);
        await expiration.WaitAsync(cancellationToken);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.Assignment).IsEmpty();
        await Assert.That(assignedCallbackCount).IsEqualTo(2);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_SteadyHeartbeatListener_ReentersCoordinatorWithoutDeadlock(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, count - 1)
                });
            });

        var topics = new HashSet<string> { "test-topic" };
        ConsumerCoordinator? coordinator = null;
        int assignmentCallbackCount = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref assignmentCallbackCount) == 1
                ? ValueTask.CompletedTask
                : coordinator!.EnsureActiveGroupAsync(topics, cancellationToken));

        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000);
        await using var ownedCoordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        coordinator = ownedCoordinator;
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator).AsTask().WaitAsync(cancellationToken);

        await Assert.That(assignmentCallbackCount).IsEqualTo(2);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
    }

    [Test]
    public async Task ConsumerProtocol_SteadyHeartbeat_ReleasesConnectionLeaseBeforeCallbacks()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var retirableConnection = new RetirableTestConnection(connection);
        _connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IKafkaConnection>(retirableConnection));
        _connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IKafkaConnection>(retirableConnection));
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "test-group",
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
        int heartbeatCount = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, count - 1)
                });
            });

        var leaseStatesDuringCallbacks = new List<int>();
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                leaseStatesDuringCallbacks.Add(retirableConnection.LeaseCount);
                return ValueTask.CompletedTask;
            });
        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(leaseStatesDuringCallbacks).IsEquivalentTo([0, 0]);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_HeartbeatExpiry_NextReadDeliversTheLossBeforeRejoining(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var lossStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int assignmentCount = 0;
        int joinRequestCount = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref assignmentCount);
                return ValueTask.CompletedTask;
            });
        listener.OnPartitionsLostAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lossStarted.TrySetResult();
                return new ValueTask(releaseLoss.Task);
            });

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == -1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = -1,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                int join = Interlocked.Increment(ref joinRequestCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = join,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, join - 1)
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        // The heartbeat expires the member while the application is between reads: it queues the
        // loss and stops, without running the callback.
        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, cancellationToken).WaitAsync(cancellationToken);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(lossStarted.Task.IsCompleted).IsFalse();

        // A background flow (the prefetch loop) neither delivers the loss nor rejoins.
        await coordinator.EnsureActiveGroupAsync(topics, null, coordinator.SubscriptionGeneration, deliverRebalanceCallbacks: false, cancellationToken);
        await Assert.That(lossStarted.Task.IsCompleted).IsFalse();
        await Assert.That(Volatile.Read(ref joinRequestCount)).IsEqualTo(1);

        // The next read delivers the loss, and rejoins only once it has completed.
        await coordinator.RecordPollAsync(cancellationToken);
        Task read = coordinator.EnsureActiveGroupAsync(topics, cancellationToken).AsTask();
        await lossStarted.Task.WaitAsync(cancellationToken);
        int joinsWhileLossPending = Volatile.Read(ref joinRequestCount);
        int assignmentsWhileLossPending = Volatile.Read(ref assignmentCount);

        releaseLoss.TrySetResult();
        await read.WaitAsync(cancellationToken);

        await Assert.That(joinsWhileLossPending).IsEqualTo(1);
        await Assert.That(assignmentsWhileLossPending).IsEqualTo(1);
        await Assert.That(joinRequestCount).IsEqualTo(2);
        await Assert.That(assignmentCount).IsEqualTo(2);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_ConcurrentForegroundExpiry_DoesNotRecordPollDuringPartitionsLost(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var lossStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsLostAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lossStarted.TrySetResult();
                return new ValueTask(releaseLoss.Task);
            });

        int joinRequestCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupHeartbeatRequest request = callInfo.Arg<ConsumerGroupHeartbeatRequest>()!;
                if (request.MemberEpoch == -1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = -1,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                int join = Interlocked.Increment(ref joinRequestCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = join,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = CreateAssignment(s_testTopicId, join - 1)
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000,
            maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
        long pollVersion = GetCoordinatorLongField(coordinator, "_pollVersion");
        var coordinatorLock = (SemaphoreSlim)typeof(ConsumerCoordinator).GetField(
            "_lock",
            BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(coordinator)!;

        await coordinatorLock.WaitAsync(cancellationToken);
        Task firstPoll;
        Task secondPoll;
        try
        {
            firstPoll = coordinator.RecordPollAsync(cancellationToken).AsTask();
            secondPoll = coordinator.RecordPollAsync(cancellationToken).AsTask();
        }
        finally
        {
            coordinatorLock.Release();
        }

        try
        {
            await lossStarted.Task.WaitAsync(cancellationToken);
            Task nonExpiringPoll = await Task.WhenAny(firstPoll, secondPoll).WaitAsync(cancellationToken);
            await nonExpiringPoll;
            await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);

            await Assert.That(GetCoordinatorLongField(coordinator, "_pollVersion"))
                .IsEqualTo(pollVersion);
            await Assert.That(joinRequestCount).IsEqualTo(1);

            releaseLoss.TrySetResult();
            await Task.WhenAll(firstPoll, secondPoll).WaitAsync(cancellationToken);
            await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);

            await Assert.That(GetCoordinatorLongField(coordinator, "_pollVersion"))
                .IsEqualTo(pollVersion + 1);
            await Assert.That(joinRequestCount).IsEqualTo(2);
        }
        finally
        {
            releaseLoss.TrySetResult();
        }
    }

    [Test]
    public async Task RecordPollIfLossNotificationComplete_PendingLoss_DoesNotAdvancePollVersion()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        long pollVersion = GetCoordinatorLongField(coordinator, "_pollVersion");
        typeof(ConsumerCoordinator).GetField(
            "_maxPollLossNotificationPending",
            BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(coordinator, 1);
        MethodInfo method = typeof(ConsumerCoordinator).GetMethod(
            "RecordPollIfLossNotificationComplete",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        method.Invoke(coordinator, [Stopwatch.GetTimestamp()]);

        await Assert.That(GetCoordinatorLongField(coordinator, "_pollVersion"))
            .IsEqualTo(pollVersion);
    }

    [Test]
    public async Task CommitOffsetsAsync_UnknownCoordinator_RediscoversBeforeCommit()
    {
        int findCoordinatorCount = 0;
        _connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref findCoordinatorCount);
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = "test-group",
                            NodeId = 0,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
        SetupConsumerGroupHeartbeat();
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetPrivateField(coordinator, "_coordinatorId", -1);
        _connectionPool.GetConnectionByIndexAsync(
                Arg.Is<int>(brokerId => brokerId < 0),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                throw new InvalidOperationException("Unknown broker ID: -1"));

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            CancellationToken.None);

        await Assert.That(findCoordinatorCount).IsEqualTo(2);
        await Assert.That(commitRequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task CommitOffsetsAsync_StaleMemberEpoch_RetriesWithRefreshedEpoch()
    {
        SetupFindCoordinator();
        // Long heartbeat interval keeps the background loop quiet so the epoch transition
        // below is driven solely by the commit stub.
        SetupConsumerGroupHeartbeat(memberEpoch: 7, heartbeatIntervalMs: 60_000);
        _metadataManager.SetApiVersion(ApiKey.OffsetCommit, 9, 9);

        ConsumerOptions options = CreateConsumerProtocolOptions(retryBackoffMs: 0, retryBackoffMaxMs: 0);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        var capturedEpochs = new List<int>();
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                OffsetCommitRequest request = callInfo.Arg<OffsetCommitRequest>()!;
                capturedEpochs.Add(request.GenerationIdOrMemberEpoch);
                if (capturedEpochs.Count == 1)
                {
                    // The coordinator bumped the member epoch (reassignment) after this
                    // request was built; the client learns the new epoch from a heartbeat
                    // while the commit retry waits for the refresh.
                    SetPrivateField(coordinator, "_generationId", 8);
                    return ValueTask.FromResult(new OffsetCommitResponse
                    {
                        Topics =
                        [
                            new OffsetCommitResponseTopic
                            {
                                Name = "test-topic",
                                Partitions =
                                [
                                    new OffsetCommitResponsePartition
                                    {
                                        PartitionIndex = 0,
                                        ErrorCode = ErrorCode.StaleMemberEpoch
                                    }
                                ]
                            }
                        ]
                    });
                }

                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            CancellationToken.None);

        await Assert.That(capturedEpochs).IsEquivalentTo([7, 8]);
    }

    [Test]
    public async Task CommitOffsetsAsync_OverdueBeforeHeartbeatExpiry_RejectsCommit()
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(heartbeatIntervalMs: 60_000);
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));

        GroupException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    [Timeout(5_000)]
    public async Task CommitOffsetsAsync_PollExpiresDuringConnectionWait_RejectsCommit(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(heartbeatIntervalMs: 60_000);
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);

        ConsumerOptions options = CreateConsumerProtocolOptions(maxPollIntervalMs: 300_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);

        var connectionRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnection = new TaskCompletionSource<IKafkaConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionPool.GetConnectionByIndexAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectionRequested.TrySetResult();
                return new ValueTask<IKafkaConnection>(releaseConnection.Task);
            });

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        Task commit = coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            cancellationToken).AsTask();
        await connectionRequested.Task.WaitAsync(cancellationToken);
        SetCoordinatorLongField(
            coordinator,
            "_lastPollTimestamp",
            Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
        releaseConnection.TrySetResult(_connection);

        GroupException? exception = await Assert.That(async () => await commit).Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    public async Task CommitOffsetsAsync_EstablishedMaxPollFence_RejectsDuringForegroundPollActivity()
    {
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);
        SetupSuccessfulConsumerProtocolJoin();
        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetCoordinatorLongField(
            coordinator,
            "_maxPollExpiredAtPollVersion",
            GetCoordinatorLongField(coordinator, "_pollVersion"));

        coordinator.BeginForegroundPollActivity();
        GroupException? exception;
        try
        {
            exception = await Assert.That(async () =>
                    await coordinator.CommitOffsetsAsync(
                        [new TopicPartitionOffset("test-topic", 0, 1)],
                        CancellationToken.None))
                .Throws<GroupException>();
        }
        finally
        {
            coordinator.EndForegroundPollActivity();
        }

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    public async Task CommitOffsetsAsync_RejoinPreservesFenceUntilAssignmentSync()
    {
        SetupSuccessfulConsumerProtocolJoin(assignment: CreateAssignment(s_testTopicId, 0));
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.RecordPollAsync(CancellationToken.None);
        SetCoordinatorLongField(coordinator, "_maxPollExpiredAtPollVersion", 0);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        GroupException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);

        (IReadOnlySet<TopicPartition> _, int assignmentVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> _, Dictionary<TopicPartition, long>? _) = await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(
            CancellationToken.None);
        coordinator.AcknowledgeAssignmentSync(assignmentVersion);
        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            CancellationToken.None);

        await Assert.That(commitRequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task EnsureActiveGroupAsync_StableWithRetainedFence_PreservesMemberEpoch()
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(memberEpoch: 7, heartbeatIntervalMs: 60_000);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.RecordPollAsync(CancellationToken.None);
        SetCoordinatorLongField(coordinator, "_maxPollExpiredAtPollVersion", 0);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(7);
    }

    [Test]
    public async Task CommitOffsetsAsync_BackgroundAssignmentSyncPreservesFenceUntilForegroundPoll()
    {
        SetupSuccessfulConsumerProtocolJoin(assignment: CreateAssignment(s_testTopicId, 0));
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetCoordinatorLongField(
            coordinator,
            "_maxPollExpiredAtPollVersion",
            GetCoordinatorLongField(coordinator, "_pollVersion"));

        (IReadOnlySet<TopicPartition> _, int assignmentVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> _, Dictionary<TopicPartition, long>? _) = await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(
            CancellationToken.None);
        coordinator.AcknowledgeAssignmentSync(assignmentVersion);

        GroupException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerProtocol_SuccessfulJoin_WithAssignment_SetsPartitions()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(s_testTopicId, 0, 1);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.Assignment).Count().IsEqualTo(2);
        await Assert.That(coordinator.Assignment).Contains(new TopicPartition("test-topic", 0));
        await Assert.That(coordinator.Assignment).Contains(new TopicPartition("test-topic", 1));
    }

    [Test]
    public async Task ConsumerProtocol_Assignment_PublishesNewPartitionClassification()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignmentWithNewPartitions(s_testTopicId, [0, 1], [1]);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> newlyExpandedPartitions, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(newlyExpandedPartitions).IsEquivalentTo(
            [new TopicPartition("test-topic", 1)]);
    }

    [Test]
    public async Task ConsumerProtocol_NewPartitionClassification_PersistsUntilInitializationAcknowledged()
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = count == 1
                        ? CreateAssignmentWithNewPartitions(s_testTopicId, [0, 1], [1])
                        : CreateAssignment(s_testTopicId, 0, 1)
                });
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000),
            _connectionPool,
            _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        (IReadOnlySet<TopicPartition> _, int firstVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> _, Dictionary<TopicPartition, long>? _) = await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(
            CancellationToken.None);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        (IReadOnlySet<TopicPartition> _, int secondVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> classifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        var expandedPartition = new TopicPartition("test-topic", 1);
        await Assert.That(secondVersion).IsEqualTo(firstVersion);
        await Assert.That(classifications).IsEquivalentTo([expandedPartition]);

        coordinator.AcknowledgeInitializedPartitions([expandedPartition], secondVersion);
        (IReadOnlySet<TopicPartition> _, int acknowledgedVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> acknowledgedClassifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(acknowledgedVersion).IsEqualTo(firstVersion);
        await Assert.That(acknowledgedClassifications).IsEmpty();
    }

    [Test]
    public async Task ConsumerProtocol_StaleInitializationCannotAcknowledgeNewerClassification()
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = count == 1
                        ? CreateAssignmentWithNewPartitions(s_testTopicId, [0, 1], [1])
                        : CreateAssignmentWithNewPartitions(s_testTopicId, [0, 1], [0, 1])
                });
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000),
            _connectionPool,
            _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        (IReadOnlySet<TopicPartition> _, int staleVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> _, Dictionary<TopicPartition, long>? _) = await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(
            CancellationToken.None);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        (IReadOnlySet<TopicPartition> _, int currentVersion, HashSet<TopicPartition>? _, HashSet<TopicPartition> currentClassifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 1);
        coordinator.AcknowledgeInitializedPartitions([partition], staleVersion);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> afterStaleAcknowledgement, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(currentVersion).IsGreaterThan(staleVersion);
        await Assert.That(currentClassifications).IsEquivalentTo(
            [new TopicPartition("test-topic", 0), partition]);
        await Assert.That(afterStaleAcknowledgement).IsEquivalentTo(currentClassifications);

        coordinator.AcknowledgeInitializedPartitions([partition], currentVersion);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> afterCurrentAcknowledgement, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(afterCurrentAcknowledgement).IsEquivalentTo(
            [new TopicPartition("test-topic", 0)]);
    }

    [Test]
    public async Task ConsumerProtocol_AssignmentVersion_ChangesOnlyWhenAssignmentChanges()
    {
        SetupFindCoordinator();

        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                ConsumerGroupHeartbeatAssignment assignment = count switch
                {
                    1 => CreateAssignment(s_testTopicId, 0),
                    2 => CreateAssignment(s_testTopicId, 0),
                    _ => CreateAssignment(s_testTopicId, 0, 1)
                };

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = assignment
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int versionAfterInitialAssignment = coordinator.AssignmentVersion;
        await Assert.That(versionAfterInitialAssignment).IsEqualTo(1);

        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.AssignmentVersion).IsEqualTo(versionAfterInitialAssignment);

        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.AssignmentVersion).IsEqualTo(versionAfterInitialAssignment + 1);
    }

    [Test]
    public async Task ConsumerProtocol_RevocationCallback_ObservesPublishedAssignment()
    {
        SetupFindCoordinator();

        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = count == 1
                        ? CreateAssignment(s_testTopicId, 0, 1)
                        : CreateAssignment(s_testTopicId, 1)
                });
            });

        ConsumerCoordinator? coordinator = null;
        HashSet<TopicPartition>? assignmentObservedByRevokingCallback = null;
        int versionObservedByRevokingCallback = -1;
        bool assignmentSyncObservedByRevokingCallback = true;
        HashSet<TopicPartition>? assignmentObservedByCallback = null;
        int versionObservedByCallback = -1;

        void OnPartitionsRevoking(IReadOnlyList<TopicPartition> _)
        {
            assignmentObservedByRevokingCallback = coordinator!.Assignment.ToHashSet();
            versionObservedByRevokingCallback = coordinator.AssignmentVersion;
            assignmentSyncObservedByRevokingCallback =
                coordinator.IsAssignmentSyncCurrent(versionObservedByRevokingCallback);
        }

        void OnPartitionsRevoked(IReadOnlyList<TopicPartition> _)
        {
            assignmentObservedByCallback = coordinator!.Assignment.ToHashSet();
            versionObservedByCallback = coordinator.AssignmentVersion;
        }

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60000);
        coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: OnPartitionsRevoked,
            onPartitionsRevoking: OnPartitionsRevoking);
        await using ConsumerCoordinator coordinatorLifetime = coordinator;
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int versionAfterInitialAssignment = coordinator.AssignmentVersion;

        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await Assert.That(assignmentObservedByRevokingCallback).IsNotNull();
        await Assert.That(assignmentObservedByRevokingCallback!).Contains(new TopicPartition("test-topic", 0));
        await Assert.That(assignmentObservedByRevokingCallback).Contains(new TopicPartition("test-topic", 1));
        await Assert.That(versionObservedByRevokingCallback).IsEqualTo(versionAfterInitialAssignment);
        await Assert.That(assignmentSyncObservedByRevokingCallback).IsFalse();
        await Assert.That(assignmentObservedByCallback).IsNotNull();
        await Assert.That(assignmentObservedByCallback!).Contains(new TopicPartition("test-topic", 1));
        await Assert.That(assignmentObservedByCallback).DoesNotContain(new TopicPartition("test-topic", 0));
        await Assert.That(versionObservedByCallback).IsEqualTo(versionAfterInitialAssignment + 1);
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConsumerProtocol_RevocationHook_CompletesBeforeUserListener(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();

        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = count == 1
                        ? CreateAssignment(s_testTopicId, 0, 1)
                        : CreateAssignment(s_testTopicId, 1)
                });
            });

        var hookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int listenerCallCount = 0;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsRevokedAsync(
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref listenerCallCount);
                return ValueTask.CompletedTask;
            });

        async ValueTask OnPartitionsRevokedAsync(
            IReadOnlyList<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            hookStarted.TrySetResult();
            await releaseHook.Task;
        }

        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: listener,
            heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: null,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: OnPartitionsRevokedAsync);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        coordinator.RequestRejoin();
        Task rejoin = coordinator.EnsureActiveGroupAsync(topics, cancellationToken).AsTask();
        await hookStarted.Task.WaitAsync(cancellationToken);

        await Assert.That(Volatile.Read(ref listenerCallCount)).IsEqualTo(0);

        releaseHook.TrySetResult();
        await rejoin;
        await coordinator.StopHeartbeatAsync();

        await Assert.That(Volatile.Read(ref listenerCallCount)).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_AssignmentVersion_IncrementsWhenResetClearsAssignment()
    {
        SetupFindCoordinator();

        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                if (count == 2)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.UnknownMemberId,
                        ErrorMessage = "Unknown member",
                        HeartbeatIntervalMs = 60000
                    });
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = $"member-{count}",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = count == 1 ? CreateAssignment(s_testTopicId, 0) : null
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await Assert.That(coordinator.AssignmentVersion).IsEqualTo(1);

        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await Assert.That(coordinator.AssignmentVersion).IsEqualTo(2);
        await Assert.That(coordinator.Assignment).IsEmpty();
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
    }

    [Test]
    public async Task ConsumerProtocol_WhenAlreadyStable_ReturnsImmediately()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        _connection.ClearReceivedCalls();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        await _connection.DidNotReceive().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Any<ConsumerGroupHeartbeatRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_WhenStableAndTopicsChange_NextHeartbeatSendsUpdatedTopics()
    {
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = request.MemberId.Length == 0 ? "member-1" : request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        requests.Clear();

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "orders" },
            CancellationToken.None);

        await Assert.That(requests).IsEmpty();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(requests).Count().IsEqualTo(1);
        await Assert.That(requests[0].SubscribedTopicNames).IsNotNull();
        await Assert.That(requests[0].SubscribedTopicNames!).Contains("test-topic");
        await Assert.That(requests[0].SubscribedTopicNames!).Contains("orders");
        await Assert.That(requests[0].SubscribedTopicRegex).IsNull();
    }

    /// <summary>
    /// A subscription change whose first steady heartbeat fails (an error response or a transport
    /// failure the heartbeat loop rides out) is sent again on the next heartbeat instead of being
    /// reported as unchanged, and is no longer sent once the broker acknowledged it.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumerProtocol_WhenStableAndTopicsChange_FailedHeartbeatResendsUpdatedTopics(
        bool transportFailure)
    {
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        bool failNext = false;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                bool fail = failNext;
                failNext = false;
                if (fail && transportFailure)
                {
                    throw new TimeoutException("Heartbeat request timed out");
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = fail ? ErrorCode.NotCoordinator : ErrorCode.None,
                    ErrorMessage = fail ? "Coordinator moved" : null,
                    MemberId = request.MemberId.Length == 0 ? "member-1" : request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        requests.Clear();

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "orders" },
            CancellationToken.None);

        failNext = true;
        Exception? caught = null;
        try
        {
            await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(caught).IsNotNull();
        await Assert.That(requests).Count().IsEqualTo(3);
        await Assert.That(requests[0].SubscribedTopicNames).IsNotNull();
        await Assert.That(requests[0].SubscribedTopicNames!).Contains("orders");
        await Assert.That(requests[1].SubscribedTopicNames).IsNotNull();
        await Assert.That(requests[1].SubscribedTopicNames!).Contains("test-topic");
        await Assert.That(requests[1].SubscribedTopicNames!).Contains("orders");
        await Assert.That(requests[2].SubscribedTopicNames).IsNull();
        await Assert.That(requests[2].SubscribedTopicRegex).IsNull();
    }

    [Test]
    public async Task ConsumerProtocol_SteadyHeartbeat_SendsOwnedPartitionsOnlyWhenAssignmentChanged()
    {
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                int call = requests.Count;

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = request.MemberId.Length == 0 ? "member-1" : request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000,
                    Assignment = call == 1 ? CreateAssignment(s_testTopicId, 0, 1) : null
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(requests).Count().IsEqualTo(3);
        await Assert.That(requests[0].TopicPartitions).IsNotNull();
        await Assert.That(requests[0].TopicPartitions!).IsEmpty();

        await AssertOwnedTopicPartitionsAsync(requests[1].TopicPartitions, s_testTopicId, 0, 1);

        await Assert.That(requests[2].TopicPartitions).IsNull();
    }

    [Test]
    public async Task ConsumerProtocol_SteadyHeartbeat_RetriesOwnedPartitionsAfterFailedHeartbeat()
    {
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                int call = requests.Count;

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = call == 2 ? ErrorCode.NotCoordinator : ErrorCode.None,
                    ErrorMessage = call == 2 ? "Coordinator moved" : null,
                    MemberId = request.MemberId.Length == 0 ? "member-1" : request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000,
                    Assignment = call == 1 ? CreateAssignment(s_testTopicId, 0, 1) : null
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        GroupException? caught = null;
        try
        {
            await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        }
        catch (GroupException ex)
        {
            caught = ex;
        }

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(requests).Count().IsEqualTo(3);
        await AssertOwnedTopicPartitionsAsync(requests[1].TopicPartitions, s_testTopicId, 0, 1);
        await AssertOwnedTopicPartitionsAsync(requests[2].TopicPartitions, s_testTopicId, 0, 1);
    }

    [Test]
    public async Task ConsumerProtocol_InitialJoin_SendsMemberEpochZero()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r => r != null && r.MemberEpoch == 0),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_InitialJoin_SendsSubscribedTopics()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r =>
                r != null && r.SubscribedTopicNames != null && r.SubscribedTopicNames.Contains("test-topic")),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    #endregion

    #region Assignment Tests

    [Test]
    public async Task ConsumerProtocol_UnknownTopicId_SkipsPartitions()
    {
        var unknownTopicId = Guid.Parse("00000000-0000-0000-0000-999999999999");
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(unknownTopicId, 0, 1);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        // Unknown topic ID partitions are skipped
        await Assert.That(coordinator.Assignment).Count().IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerProtocol_AssignmentWithRebalanceListener_FiresOnPartitionsAssigned()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(s_testTopicId, 0, 1);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);

        var assignedPartitions = new List<TopicPartition>();
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsAssignedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                assignedPartitions.AddRange(ci.Arg<IEnumerable<TopicPartition>>()!);
                return ValueTask.CompletedTask;
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(rebalanceListener: listener);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(assignedPartitions).Count().IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_Assignment_InvokesAdditiveListenersInOrderAndIsolatesFailure()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(s_testTopicId, 0);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        var calls = new List<string>();
        IRebalanceListener configured = CreateListener("configured");
        IRebalanceListener failing = CreateListener("failing", fail: true);
        IRebalanceListener additional = CreateListener("additional");
        IRebalanceListener runtime = CreateListener("runtime");
        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: configured,
            additionalRebalanceListeners: [failing, additional]);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        using IDisposable runtimeRegistration = coordinator.RegisterRuntimeRebalanceListener(runtime);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);

        await Assert.That(calls).Count().IsEqualTo(4);
        await Assert.That(calls[0]).IsEqualTo("configured");
        await Assert.That(calls[1]).IsEqualTo("failing");
        await Assert.That(calls[2]).IsEqualTo("additional");
        await Assert.That(calls[3]).IsEqualTo("runtime");

        IRebalanceListener CreateListener(string name, bool fail = false)
        {
            IRebalanceListener listener = Substitute.For<IRebalanceListener>();
            listener.OnPartitionsAssignedAsync(
                    Arg.Any<IEnumerable<TopicPartition>>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    calls.Add(name);
                    return fail
                        ? ValueTask.FromException(new InvalidOperationException("listener failed"))
                        : ValueTask.CompletedTask;
                });
            return listener;
        }
    }

    [Test]
    public async Task ConsumerProtocol_Revocation_InvokesAllAdditiveListenersInOrder()
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = count == 1
                        ? CreateAssignment(s_testTopicId, 0, 1)
                        : CreateAssignment(s_testTopicId, 1)
                });
            });
        var calls = new List<string>();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            rebalanceListener: CreateListener("configured"),
            additionalRebalanceListeners: [
                CreateListener("first"),
                CreateListener("second")
            ]);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(calls).Count().IsEqualTo(3);
        await Assert.That(calls[0]).IsEqualTo("configured");
        await Assert.That(calls[1]).IsEqualTo("first");
        await Assert.That(calls[2]).IsEqualTo("second");

        IRebalanceListener CreateListener(string name)
        {
            IRebalanceListener listener = Substitute.For<IRebalanceListener>();
            listener.OnPartitionsRevokedAsync(
                    Arg.Any<IEnumerable<TopicPartition>>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    calls.Add(name);
                    return ValueTask.CompletedTask;
                });
            return listener;
        }
    }

    [Test]
    public async Task ConsumerProtocol_Lost_InvokesAllAdditiveListenersInOrder()
    {
        var calls = new List<string>();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            rebalanceListener: CreateListener("configured"),
            additionalRebalanceListeners: [
                CreateListener("first"),
                CreateListener("second")
            ]);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await InvokePartitionsLostAsync(
            coordinator,
            [new TopicPartition("test-topic", 0)]);

        await Assert.That(calls).Count().IsEqualTo(3);
        await Assert.That(calls[0]).IsEqualTo("configured");
        await Assert.That(calls[1]).IsEqualTo("first");
        await Assert.That(calls[2]).IsEqualTo("second");

        IRebalanceListener CreateListener(string name)
        {
            IRebalanceListener listener = Substitute.For<IRebalanceListener>();
            listener.OnPartitionsLostAsync(
                    Arg.Any<IEnumerable<TopicPartition>>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    calls.Add(name);
                    return ValueTask.CompletedTask;
                });
            return listener;
        }
    }

    [Test]
    public async Task ConsumerProtocol_ConsumerAwareAssignment_UsesAndInvalidatesScopedView()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(s_testTopicId, 0, 1);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        IRebalanceConsumer? capturedView = null;
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedView = callInfo.Arg<IRebalanceConsumer>();
                return ValueTask.CompletedTask;
            });
        IKafkaConsumer<byte[], byte[]> consumer = Substitute.For<IKafkaConsumer<byte[], byte[]>>();
        consumer.Positions.Returns(Substitute.For<IConsumerPositions>());
        RebalanceConsumerScope<byte[], byte[]>? scope = null;
        TopicPartition[]? callbackAssignment = null;
        TopicPartition[]? newlyAssigned = null;
        ConsumerOptions options = CreateConsumerProtocolOptions(
            consumerAwareRebalanceListener: listener);
        await using var coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: null,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: null,
            createRebalanceConsumerScope: (current, added, _) =>
            {
                callbackAssignment = current.ToArray();
                newlyAssigned = added.ToArray();
                return scope = new RebalanceConsumerScope<byte[], byte[]>(
                    consumer,
                    current,
                    added);
            });

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);

        await Assert.That(capturedView).IsSameReferenceAs(scope);
        await Assert.That(callbackAssignment).Count().IsEqualTo(2);
        await Assert.That(newlyAssigned).Count().IsEqualTo(2);
        Assert.Throws<InvalidOperationException>(() => _ = scope!.Assignment);
    }

    [Test]
    public async Task ConsumerProtocol_ConsumerAwareFailure_StillInvalidatesScopedView()
    {
        ConsumerGroupHeartbeatAssignment assignment = CreateAssignment(s_testTopicId, 0);
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException(new InvalidOperationException("callback failed")));
        IKafkaConsumer<byte[], byte[]> consumer = Substitute.For<IKafkaConsumer<byte[], byte[]>>();
        consumer.Positions.Returns(Substitute.For<IConsumerPositions>());
        RebalanceConsumerScope<byte[], byte[]>? scope = null;
        ConsumerOptions options = CreateConsumerProtocolOptions(
            consumerAwareRebalanceListener: listener);
        await using var coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: null,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: null,
            createRebalanceConsumerScope: (current, added, _) =>
                scope = new RebalanceConsumerScope<byte[], byte[]>(consumer, current, added));

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);

        Assert.Throws<InvalidOperationException>(() => _ = scope!.Assignment);
    }

    [Test]
    public async Task ConsumerProtocol_ConsumerAwareRevocation_ReceivesScopedView()
    {
        SetupFindCoordinator();
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref heartbeatCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = count == 1
                        ? CreateAssignment(s_testTopicId, 0, 1)
                        : CreateAssignment(s_testTopicId, 1)
                });
            });
        IRebalanceConsumer? revokedView = null;
        TopicPartition[]? revokedPartitions = null;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsRevokedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                revokedView = callInfo.Arg<IRebalanceConsumer>();
                revokedPartitions = callInfo.Arg<IEnumerable<TopicPartition>>()!.ToArray();
                return ValueTask.CompletedTask;
            });
        IKafkaConsumer<byte[], byte[]> consumer = Substitute.For<IKafkaConsumer<byte[], byte[]>>();
        consumer.Positions.Returns(Substitute.For<IConsumerPositions>());
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            consumerAwareRebalanceListener: listener);
        await using var coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: null,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: null,
            createRebalanceConsumerScope: (current, added, _) =>
                new RebalanceConsumerScope<byte[], byte[]>(consumer, current, added));

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(revokedPartitions).IsEquivalentTo(
            [new TopicPartition("test-topic", 0)]);
        Assert.Throws<InvalidOperationException>(() => _ = revokedView!.Assignment);
    }

    [Test]
    public async Task ConsumerProtocol_ConsumerAwareLostCancellation_InvalidatesScopedView()
    {
        IRebalanceConsumer? lostView = null;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsLostAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                lostView = callInfo.Arg<IRebalanceConsumer>();
                return ValueTask.FromException(new OperationCanceledException("cancelled"));
            });
        IKafkaConsumer<byte[], byte[]> consumer = Substitute.For<IKafkaConsumer<byte[], byte[]>>();
        consumer.Positions.Returns(Substitute.For<IConsumerPositions>());
        ConsumerOptions options = CreateConsumerProtocolOptions(
            consumerAwareRebalanceListener: listener);
        await using var coordinator = new ConsumerCoordinator(
            options,
            _connectionPool,
            _metadataManager,
            logger: null,
            getConnectionCount: null,
            onPartitionsRevoked: null,
            onPartitionsRevoking: null,
            onPartitionsRevokedAsync: null,
            createRebalanceConsumerScope: (current, added, _) =>
                new RebalanceConsumerScope<byte[], byte[]>(consumer, current, added));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await InvokePartitionsLostAsync(
                coordinator,
                [new TopicPartition("test-topic", 0)]));

        Assert.Throws<InvalidOperationException>(() => _ = lostView!.Assignment);
    }

    [Test]
    public async Task ConsumerProtocol_PendingPartitions_NotAddedToAssignment()
    {
        // Assignment with partitions in pending only (not yet released by other member)
        var assignment = new ConsumerGroupHeartbeatAssignment
        {
            AssignedTopicPartitions = [],
            PendingTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = s_testTopicId,
                    Partitions = [0, 1]
                }
            ]
        };
        SetupSuccessfulConsumerProtocolJoin(assignment: assignment);
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        // Pending partitions must NOT be consumed
        await Assert.That(coordinator.Assignment).Count().IsEqualTo(0);
    }

    #endregion

    #region Offset Request Grouping Tests

    [Test]
    public async Task CommitOffsetsAsync_RemovesEmptyPooledTopicGroups()
    {
        SetupFindCoordinator();
        _metadataManager.SetApiVersion(ApiKey.OffsetCommit, 9, 9);

        var topicSnapshots = new List<(string Name, int PartitionCount)[]>();
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                OffsetCommitRequest request = ci.Arg<OffsetCommitRequest>()!;
                topicSnapshots.Add(request.Topics
                    .Select(static topic => (topic.Name, topic.Partitions.Count))
                    .ToArray());

                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics = []
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.CommitOffsetsAsync([new TopicPartitionOffset("alpha", 0, 42)], CancellationToken.None);
        await coordinator.CommitOffsetsAsync([new TopicPartitionOffset("beta", 1, 43)], CancellationToken.None);

        await Assert.That(topicSnapshots.Count).IsEqualTo(2);
        await Assert.That(topicSnapshots[1].Length).IsEqualTo(1);
        await Assert.That(topicSnapshots[1][0].Name).IsEqualTo("beta");
        await Assert.That(topicSnapshots[1][0].PartitionCount).IsEqualTo(1);
    }

    [Test]
    public async Task FetchOffsetsAsync_RemovesEmptyPooledTopicGroups()
    {
        _metadataManager.SetApiVersion(ApiKey.OffsetFetch, 9, 9);
        SetupSuccessfulConsumerProtocolJoin();

        var topicSnapshots = new List<(string Name, int PartitionCount)[]>();
        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                OffsetFetchRequest request = ci.Arg<OffsetFetchRequest>()!;
                topicSnapshots.Add(request.Topics!
                    .Select(static topic => (topic.Name, topic.PartitionIndexes.Count))
                    .ToArray());

                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Topics = [],
                    ErrorCode = ErrorCode.None
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await coordinator.FetchOffsetsAsync([new TopicPartition("alpha", 0)], CancellationToken.None);
        await coordinator.FetchOffsetsAsync([new TopicPartition("beta", 1)], CancellationToken.None);

        await Assert.That(topicSnapshots.Count).IsEqualTo(2);
        await Assert.That(topicSnapshots[1].Length).IsEqualTo(1);
        await Assert.That(topicSnapshots[1][0].Name).IsEqualTo("beta");
        await Assert.That(topicSnapshots[1][0].PartitionCount).IsEqualTo(1);
    }

    [Test]
    public async Task CommitOffsetsAsync_V10_UsesTopicIdFromRequestSnapshot()
    {
        SetupFindCoordinator();
        _metadataManager.SetApiVersion(ApiKey.OffsetCommit, 10, 10);

        OffsetCommitRequest? capturedRequest = null;
        short capturedVersion = -1;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.ArgAt<OffsetCommitRequest>(0);
                capturedVersion = callInfo.ArgAt<short>(1);
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics =
                    [
                        new OffsetCommitResponseTopic
                        {
                            TopicId = s_testTopicId,
                            Partitions =
                            [
                                new OffsetCommitResponsePartition
                                {
                                    PartitionIndex = 0,
                                    ErrorCode = ErrorCode.None
                                }
                            ]
                        }
                    ]
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 42)],
            CancellationToken.None);

        await Assert.That(capturedVersion).IsEqualTo((short)10);
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Topics[0].TopicId).IsEqualTo(s_testTopicId);
    }

    [Test]
    public async Task CommitOffsetsAsync_V10_UnsubscribedTopic_SurvivesRefreshDuringCommit()
    {
        // Explicit commits can name a topic outside a consumer's current subscription.
        _metadataManager.SetConsumerTopicProvider(static () => ["other-topic"]);
        SetupFindCoordinator();
        _metadataManager.SetApiVersion(ApiKey.OffsetCommit, 10, 10);
        _metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "test-topic",
                    TopicId = Guid.Empty,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            PartitionIndex = 0,
                            LeaderId = 0,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        }
                    ]
                }
            ]
        });

        var metadataRequests = new List<MetadataRequest>();
        SetupScopedOffsetMetadata(metadataRequests);

        OffsetCommitRequest? capturedRequest = null;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call => RespondAfterRefreshAsync(call.Arg<OffsetCommitRequest>()));

        async ValueTask<OffsetCommitResponse> RespondAfterRefreshAsync(OffsetCommitRequest request)
        {
            capturedRequest = request;
            await _metadataManager.RefreshMetadataAsync();
            return new OffsetCommitResponse
            {
                Topics = [new OffsetCommitResponseTopic { TopicId = s_testTopicId, Partitions = [] }]
            };
        }

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 42)],
            CancellationToken.None);

        await Assert.That(metadataRequests.Count).IsEqualTo(2);
        await Assert.That(metadataRequests[0].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["test-topic"]);
        await Assert.That(metadataRequests[0].AllowAutoTopicCreation).IsFalse();
        await Assert.That(metadataRequests[1].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["other-topic"]);

        await _metadataManager.RefreshMetadataAsync();
        await Assert.That(_metadataManager.Metadata.GetTopic("test-topic")).IsNull();
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Topics[0].TopicId).IsEqualTo(s_testTopicId);
    }

    private void SetupScopedOffsetMetadata(List<MetadataRequest> metadataRequests, Guid? currentId = null)
    {
        _connectionPool.GetConnectionAsync(
                "localhost",
                9092,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(_connection));
        _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));

        _connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                string name = request.Topics!.Single().Name!;
                metadataRequests.Add(request);
                return ValueTask.FromResult(new MetadataResponse
                {
                    Brokers =
                    [
                        new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }
                    ],
                    Topics = [new TopicMetadata
                    {
                        Name = name,
                        ErrorCode = ErrorCode.None,
                        TopicId = name == "test-topic" ? currentId ?? s_testTopicId : Guid.Empty,
                        Partitions = []
                    }]
                });
            });
    }

    [Test]
    [Arguments(ApiKey.OffsetCommit, ErrorCode.RequestTimedOut)]
    [Arguments(ApiKey.OffsetCommit, ErrorCode.UnknownTopicId)]
    [Arguments(ApiKey.OffsetFetch, ErrorCode.RequestTimedOut)]
    [Arguments(ApiKey.OffsetFetch, ErrorCode.UnknownTopicId)]
    [Arguments(ApiKey.OffsetFetch, ErrorCode.InconsistentTopicId)]
    public async Task OffsetRetries_UnsubscribedTopic_SendsCurrentIdAfterRecovery(ApiKey api, ErrorCode failure)
    {
        _metadataManager.SetConsumerTopicProvider(static () => ["other-topic"]);
        _metadataManager.SetApiVersion(api, 10, 10);
        SetupFindCoordinator();
        var metadataRequests = new List<MetadataRequest>();
        Guid currentId = failure == ErrorCode.RequestTimedOut ? s_testTopicId : Guid.NewGuid();
        SetupScopedOffsetMetadata(metadataRequests, currentId);
        var sentIds = new List<Guid>();

        ErrorCode Respond(Guid id)
        {
            sentIds.Add(id);
            if (failure == ErrorCode.RequestTimedOut)
            {
                return sentIds.Count < 3 ? failure : ErrorCode.None;
            }

            return id == currentId ? ErrorCode.None : failure;
        }

        ConsumerOptions options = CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        if (api == ApiKey.OffsetCommit)
        {
            _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                    Arg.Any<OffsetCommitRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Guid id = call.Arg<OffsetCommitRequest>().Topics[0].TopicId;
                    return ValueTask.FromResult(new OffsetCommitResponse
                    {
                        Topics = [new OffsetCommitResponseTopic
                        {
                            TopicId = id,
                            Partitions = [new OffsetCommitResponsePartition
                            {
                                PartitionIndex = 0,
                                ErrorCode = Respond(id)
                            }]
                        }]
                    });
                });
            await coordinator.CommitOffsetsAsync([new TopicPartitionOffset("test-topic", 0, 42)], CancellationToken.None);
        }
        else
        {
            _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                    Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Guid id = call.Arg<OffsetFetchRequest>().Groups![0].Topics![0].TopicId;
                    ErrorCode error = Respond(id);
                    return ValueTask.FromResult(new OffsetFetchResponse
                    {
                        Groups = [new OffsetFetchResponseGroup
                        {
                            GroupId = "test-group",
                            ErrorCode = error == ErrorCode.UnknownTopicId ? ErrorCode.None : error,
                            Topics = [new OffsetFetchResponseTopic
                            {
                                TopicId = id,
                                Partitions = [new OffsetFetchResponsePartition
                                {
                                    PartitionIndex = 0,
                                    CommittedOffset = -1,
                                    ErrorCode = error == ErrorCode.UnknownTopicId ? error : ErrorCode.None
                                }]
                            }]
                        }]
                    });
                });
            await coordinator.FetchOffsetsAsync([new TopicPartition("test-topic", 0)], CancellationToken.None);
        }

        if (failure != ErrorCode.RequestTimedOut)
        {
            await Assert.That(sentIds.SequenceEqual([s_testTopicId, currentId])).IsTrue();
            MetadataRequest refresh = metadataRequests.Single();
            await Assert.That(refresh.Topics!.Single().Name).IsEqualTo("test-topic");
            await Assert.That(refresh.AllowAutoTopicCreation).IsFalse();
        }
        else
        {
            await Assert.That(sentIds.SequenceEqual([s_testTopicId, s_testTopicId, s_testTopicId])).IsTrue();
            await Assert.That(metadataRequests.SelectMany(static request => request.Topics!).Select(static topic => topic.Name!))
                .IsEquivalentTo(["other-topic", "other-topic"]);
        }

        await _metadataManager.RefreshMetadataAsync();
        await Assert.That(_metadataManager.Metadata.GetTopic("test-topic")).IsNull();
    }

    [Test]
    public async Task FetchOffsetsAsync_V10_MapsResponseTopicIdToName()
    {
        _metadataManager.SetApiVersion(ApiKey.OffsetFetch, 10, 10);
        SetupSuccessfulConsumerProtocolJoin();

        OffsetFetchRequest? capturedRequest = null;
        short capturedVersion = -1;
        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.ArgAt<OffsetFetchRequest>(0);
                capturedVersion = callInfo.ArgAt<short>(1);
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = "test-group",
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = s_testTopicId,
                                    Partitions =
                                    [
                                        new OffsetFetchResponsePartition
                                        {
                                            PartitionIndex = 0,
                                            CommittedOffset = 42,
                                            CommittedLeaderEpoch = 3,
                                            ErrorCode = ErrorCode.None
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> result = await coordinator.FetchOffsetsAsync(
            [new TopicPartition("test-topic", 0)],
            CancellationToken.None);

        await Assert.That(capturedVersion).IsEqualTo((short)10);
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Groups![0].Topics![0].TopicId).IsEqualTo(s_testTopicId);
        await Assert.That(result[new TopicPartition("test-topic", 0)].Offset).IsEqualTo(42);
    }

    [Test]
    public async Task FetchOffsetsAsync_UnknownCoordinator_RediscoversBeforeFetch()
    {
        int findCoordinatorCount = 0;
        _connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref findCoordinatorCount);
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = "test-group",
                            NodeId = 0,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
        SetupConsumerGroupHeartbeat();
        _metadataManager.SetApiVersion(
            ApiKey.OffsetFetch,
            OffsetFetchRequest.LowestSupportedVersion,
            OffsetFetchRequest.HighestSupportedVersion);

        int fetchRequestCount = 0;
        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref fetchRequestCount);
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Topics = [],
                    ErrorCode = ErrorCode.None
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetPrivateField(coordinator, "_coordinatorId", -1);
        _connectionPool.GetConnectionByIndexAsync(
                Arg.Is<int>(brokerId => brokerId < 0),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                throw new InvalidOperationException("Unknown broker ID: -1"));

        await coordinator.FetchOffsetsAsync(
            [new TopicPartition("test-topic", 0)],
            CancellationToken.None);

        await Assert.That(findCoordinatorCount).IsEqualTo(2);
        await Assert.That(fetchRequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task FetchOffsetsAsync_Kip848Member_SendsMemberIdentity()
    {
        _metadataManager.SetApiVersion(ApiKey.OffsetFetch, 9, 9);
        SetupSuccessfulConsumerProtocolJoin(memberId: "member-42", memberEpoch: 7);

        OffsetFetchRequest? capturedRequest = null;
        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.Arg<OffsetFetchRequest>()!;
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = "test-group",
                            Topics = [],
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await coordinator.FetchOffsetsAsync([new TopicPartition("test-topic", 0)], CancellationToken.None);

        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Groups).IsNotNull();
        await Assert.That(capturedRequest.Groups!).Count().IsEqualTo(1);
        await Assert.That(capturedRequest.Groups![0].MemberId).IsEqualTo("member-42");
        await Assert.That(capturedRequest.Groups[0].MemberEpoch).IsEqualTo(7);
    }

    [Test]
    public async Task FetchOffsetsAsync_UnknownMemberAfterMaxPollExpiry_PreservesCommitFence()
    {
        _metadataManager.SetApiVersion(ApiKey.OffsetFetch, 9, 9);
        _metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);
        SetupSuccessfulConsumerProtocolJoin();

        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = "test-group",
                        Topics = [],
                        ErrorCode = ErrorCode.UnknownMemberId
                    }
                ]
            }));

        int commitRequestCount = 0;
        _connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequestCount);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetCoordinatorLongField(
            coordinator,
            "_maxPollExpiredAtPollVersion",
            GetCoordinatorLongField(coordinator, "_pollVersion"));

        await Assert.That(async () =>
                await coordinator.FetchOffsetsAsync(
                    [new TopicPartition("test-topic", 0)],
                    CancellationToken.None))
            .Throws<GroupException>();

        GroupException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(commitRequestCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(ErrorCode.StaleMemberEpoch)]
    [Arguments(ErrorCode.UnknownMemberId)]
    [Arguments(ErrorCode.CoordinatorLoadInProgress)]
    [Arguments(ErrorCode.CoordinatorNotAvailable)]
    [Arguments(ErrorCode.NotCoordinator)]
    public async Task FetchOffsetsAsync_RetriableGroupError_RecoversAndRetries(ErrorCode errorCode)
    {
        _metadataManager.SetApiVersion(ApiKey.OffsetFetch, 9, 9);
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(heartbeatIntervalMs: 60_000);

        int requestCount = 0;
        _connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(Interlocked.Increment(ref requestCount) == 1
                ? new OffsetFetchResponse
                {
                    Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = "test-group",
                        Topics = [],
                        ErrorCode = errorCode
                    }
                ]
                }
                : new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = "test-group",
                            Topics = [],
                            ErrorCode = ErrorCode.None
                        }
                    ]
                }));

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> result = await coordinator.FetchOffsetsAsync(
            [new TopicPartition("test-topic", 0)],
            CancellationToken.None);

        await Assert.That(result).IsEmpty();
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.MemberId).IsEqualTo("member-1");
        await Assert.That(requestCount).IsEqualTo(2);
    }

    #endregion

    #region Error Handling Tests

    [Test]
    public async Task ConsumerProtocol_FencedMemberEpoch_RetriesJoin()
    {
        SetupFindCoordinator();

        // First call: FencedMemberEpoch, second call: success
        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.FencedMemberEpoch,
                        ErrorMessage = "Fenced",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    });
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 2,
                    HeartbeatIntervalMs = 5000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_UnreleasedInstanceId_ThrowsAfterRetriesAndWarnsOnce()
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(errorCode: ErrorCode.UnreleasedInstanceId);

        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-1", rebalanceTimeoutMs: 1000);
        var logger = new CapturingLogger<ConsumerCoordinator>();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager, logger);

        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        // Another member holding the id is usually a configuration error: the join's first
        // refusal says so at Warning, and its retries stay at Debug.
        string[] warnings = [.. logger.Messages
            .Where(static m => m.Level == Microsoft.Extensions.Logging.LogLevel.Warning)
            .Select(static m => m.Message)];
        await Assert.That(warnings).IsEquivalentTo(
        [
            "Another live member of group test-group holds group.instance.id static-1; retrying the join until the id is released or the rebalance timeout"
        ]);
        await Assert.That(logger.Messages.Count(static m =>
                m.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                && m.Message == "Retriable coordinator error UnreleasedInstanceId, will re-discover coordinator"))
            .IsGreaterThan(0);
    }

    [Test]
    public async Task ConsumerProtocol_HeartbeatUnreleasedInstanceId_NamesTheGroupAndInstanceId()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-1");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        MethodInfo handleError = typeof(ConsumerCoordinator)
            .GetMethod("HandleConsumerGroupHeartbeatError", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // The heartbeat loop's "Heartbeat failed" Warning carries this exception.
        Exception? thrown = null;
        try
        {
            handleError.Invoke(coordinator, [new ConsumerGroupHeartbeatResponse { ErrorCode = ErrorCode.UnreleasedInstanceId }, null]);
        }
        catch (TargetInvocationException ex)
        {
            thrown = ex.InnerException;
        }

        await Assert.That(thrown).IsTypeOf<GroupException>();
        await Assert.That(thrown!.Message).StartsWith(
            "ConsumerGroupHeartbeat: another live member of group 'test-group' holds group.instance.id 'static-1' (UnreleasedInstanceId)");
    }

    [Test]
    public async Task ConsumerProtocol_UnsupportedAssignor_Throws()
    {
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(errorCode: ErrorCode.UnsupportedAssignor);

        ConsumerOptions options = CreateConsumerProtocolOptions(groupRemoteAssignor: "invalid-assignor");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        GroupException? caught = null;
        try
        {
            await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        }
        catch (GroupException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedAssignor);
    }

    #endregion

    #region Leave Group Tests

    [Test]
    public async Task ConsumerProtocol_LeaveGroup_SendsMemberEpochNegativeOne()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        _connection.ClearReceivedCalls();

        // Re-setup for the leave heartbeat
        SetupConsumerGroupHeartbeat();

        await coordinator.LeaveGroupAsync(cancellationToken: CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r => r != null && r.MemberEpoch == -1),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_StaticMemberLeaveGroup_SendsMemberEpochNegativeTwo()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-instance-1");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        _connection.ClearReceivedCalls();

        // Re-setup for the leave heartbeat
        SetupConsumerGroupHeartbeat();

        await coordinator.LeaveGroupAsync(cancellationToken: CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r =>
                r != null && r.MemberEpoch == -2 && r.InstanceId == "static-instance-1"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_StaticMemberPermanentLeave_SendsMemberEpochNegativeOne()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-instance-1");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        _connection.ClearReceivedCalls();
        SetupConsumerGroupHeartbeat();

        await coordinator.LeaveGroupAsync(
            ConsumerGroupMembershipOperation.LeaveGroup,
            CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r =>
                r != null && r.MemberEpoch == -1 && r.InstanceId == "static-instance-1"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_RemainInGroup_SendsNoTerminalHeartbeat()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        _connection.ClearReceivedCalls();

        await coordinator.LeaveGroupAsync(
            ConsumerGroupMembershipOperation.RemainInGroup,
            CancellationToken.None);

        await _connection.DidNotReceive().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Any<ConsumerGroupHeartbeatRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
    }

    [Test]
    public async Task ConsumerProtocol_EmptyStaticMemberLeaveGroup_SendsMemberEpochNegativeTwo()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: string.Empty);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        _connection.ClearReceivedCalls();
        SetupConsumerGroupHeartbeat();

        await coordinator.LeaveGroupAsync(cancellationToken: CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r =>
                r != null && r.MemberEpoch == -2 && r.InstanceId == string.Empty),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_LeaveGroup_ResetsState()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        SetupConsumerGroupHeartbeat();
        await coordinator.LeaveGroupAsync(cancellationToken: CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.MemberId).IsNull();
        await Assert.That(coordinator.GenerationId).IsEqualTo(-1);
    }

    [Test]
    public async Task ConsumerProtocol_LeaveGroup_ObservesCancellationWhileWaitingForStateLock()
    {
        SetupSuccessfulConsumerProtocolJoin();
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(), _connectionPool, _metadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        SetupConsumerGroupHeartbeat();
        var coordinatorLock = (SemaphoreSlim)typeof(ConsumerCoordinator).GetField(
            "_lock",
            BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(coordinator)!;

        await coordinatorLock.WaitAsync(CancellationToken.None);
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.That(async () => await coordinator.LeaveGroupAsync(cancellation.Token))
                .Throws<OperationCanceledException>();
        }
        finally
        {
            coordinatorLock.Release();
        }
    }

    #endregion

    #region Remote Assignor Tests

    [Test]
    public async Task ConsumerProtocol_WithRemoteAssignor_SendsServerAssignor()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(groupRemoteAssignor: "uniform");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r => r != null && r.ServerAssignor == "uniform"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_FencedDuringHeartbeat_RejoinsWithEpochZero()
    {
        SetupFindCoordinator();

        int callCount = 0;
        var fencingProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumerGroupHeartbeatRequest? lastRequest = null;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                int count = Interlocked.Increment(ref callCount);
                Volatile.Write(ref lastRequest, ci.Arg<ConsumerGroupHeartbeatRequest>()!);

                if (count == 1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = 5,
                        HeartbeatIntervalMs = 100
                    });
                }

                if (count == 2)
                {
                    fencingProcessed.TrySetResult();
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.FencedMemberEpoch,
                        ErrorMessage = "Fenced",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    });
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 6,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 100);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        // Initial join succeeds (epoch=5)
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await Assert.That(coordinator.GenerationId).IsEqualTo(5);

        // The mock signals fencingProcessed as it returns the fenced response, i.e. BEFORE the
        // heartbeat loop processes it. Wait for that signal, then poll for the actual state
        // transition. Both waits complete deterministically once the loop reaches the 2nd
        // (fenced) heartbeat, so there is no arbitrary wall-clock cap to race the CI thread-pool
        // scheduler; TUnit's test-level timeout remains the backstop for a genuine regression.
        // The loop breaks on FencedMemberEpoch (no auto-rejoin), so the transition is stable
        // until the explicit rejoin below.
        await fencingProcessed.Task;
        await TestWait.UntilAsync(
            () => coordinator.State == CoordinatorState.Unjoined && coordinator.GenerationId == 0,
            CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        // With fix: _generationId reset to 0 by fencing handler (not stale 5)
        await Assert.That(coordinator.GenerationId).IsEqualTo(0);
        // _memberId preserved (member is known, just epoch-stale)
        await Assert.That(coordinator.MemberId).IsEqualTo("member-1");

        // Rejoin — should send MemberEpoch=0, not the stale 5
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        ConsumerGroupHeartbeatRequest? rejoinReq = Volatile.Read(ref lastRequest);
        await Assert.That(rejoinReq).IsNotNull();
        await Assert.That(rejoinReq!.MemberEpoch).IsEqualTo(0);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(6);
    }

    [Test]
    public async Task ConsumerProtocol_StaticMember_FencedDuringHeartbeat_RejoinsWithEpochZero()
    {
        SetupFindCoordinator();

        int callCount = 0;
        var fencingProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumerGroupHeartbeatRequest? lastRequest = null;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                int count = Interlocked.Increment(ref callCount);
                Volatile.Write(ref lastRequest, ci.Arg<ConsumerGroupHeartbeatRequest>()!);

                if (count == 1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = 3,
                        HeartbeatIntervalMs = 100
                    });
                }

                if (count == 2)
                {
                    fencingProcessed.TrySetResult();
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.FencedMemberEpoch,
                        ErrorMessage = "Fenced",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    });
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 4,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-1", heartbeatIntervalMs: 100);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        // Initial join succeeds (epoch=3)
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await Assert.That(coordinator.GenerationId).IsEqualTo(3);

        // The mock signals fencingProcessed as it returns the fenced response, i.e. BEFORE the
        // heartbeat loop processes it. Wait for that signal, then poll for the actual state
        // transition. Both waits complete deterministically once the loop reaches the 2nd
        // (fenced) heartbeat, so there is no arbitrary wall-clock cap to race the CI thread-pool
        // scheduler; TUnit's test-level timeout remains the backstop for a genuine regression.
        // The loop breaks on FencedMemberEpoch (no auto-rejoin), so the transition is stable
        // until the explicit rejoin below.
        await fencingProcessed.Task;
        await TestWait.UntilAsync(
            () => coordinator.State == CoordinatorState.Unjoined && coordinator.GenerationId == 0,
            CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.GenerationId).IsEqualTo(0);

        // Rejoin: a static member sends MemberEpoch=0 like a dynamic one, keeping its member id
        // and instance id. Epoch -2 would make the broker treat it as a temporary static leave.
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        ConsumerGroupHeartbeatRequest? rejoinReq = Volatile.Read(ref lastRequest);
        await Assert.That(rejoinReq).IsNotNull();
        await Assert.That(rejoinReq!.MemberEpoch).IsEqualTo(0);
        await Assert.That(rejoinReq.MemberId).IsEqualTo("member-1");
        await Assert.That(rejoinReq.InstanceId).IsEqualTo("static-1");
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumerProtocol_TransportFailureDuringHeartbeat_RediscoversAndKeepsBeating(
        bool tokenEndpointFailure,
        CancellationToken cancellationToken)
    {
        // The coordinator connection drops once. Nothing polls (the application is busy in a
        // handler), so only the heartbeat loop can keep the membership alive: it must re-discover
        // the coordinator and send the next heartbeat itself instead of waiting for a foreground
        // EnsureActiveGroup to restart it.
        int findCoordinatorCount = 0;
        _connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref findCoordinatorCount);
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = "test-group",
                            NodeId = 0,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
        SetupConsumerGroupHeartbeat();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();
        int findCoordinatorCountAfterJoin = Volatile.Read(ref findCoordinatorCount);

        int heartbeatCount = 0;
        var recovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref heartbeatCount) == 1)
                {
                    return ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                        tokenEndpointFailure
                            ? AuthenticationException.FromTemporaryTokenEndpointFailure("status ServiceUnavailable")
                            : new IOException("coordinator connection closed"));
                }

                recovered.TrySetResult(true);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 60_000
                });
            });
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task loop = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, loopCts.Token);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await loopCts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(Volatile.Read(ref findCoordinatorCount)).IsEqualTo(findCoordinatorCountAfterJoin + 1);
        await Assert.That(GetPrivateField<int>(coordinator, "_coordinatorId")).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerProtocol_HeartbeatAfterTransportFailure_SendsFullRequest(
        CancellationToken cancellationToken)
    {
        // The broker may have processed a heartbeat whose response was lost, and it resends an
        // assignment only on a full request. Without one a revocation sent in the lost response is
        // never seen again and the member keeps its partitions (#4162).
        SetupSuccessfulConsumerProtocolJoin(assignment: CreateAssignment(s_testTopicId, 0));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        // 1 reports the owned partition and succeeds, 2 fails, 3 must resend it, 4 is incremental.
        var requests = new System.Collections.Concurrent.ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        var fourthSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.Arg<ConsumerGroupHeartbeatRequest>());
                if (requests.Count == 2)
                {
                    return ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                        new IOException("coordinator connection closed"));
                }

                if (requests.Count == 4)
                {
                    fourthSent.TrySetResult(true);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 1
                });
            });
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task loop = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, loopCts.Token);
        await fourthSent.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await loopCts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        ConsumerGroupHeartbeatRequest[] sent = requests.ToArray();
        await Assert.That(sent[0].TopicPartitions).IsNotNull();
        await Assert.That(sent[0].TopicPartitions!.Count).IsEqualTo(1);

        await Assert.That(sent[1].RebalanceTimeoutMs).IsEqualTo(-1);
        await Assert.That(sent[1].SubscribedTopicNames).IsNull();
        await Assert.That(sent[1].TopicPartitions).IsNull();

        await Assert.That(sent[2].MemberEpoch).IsEqualTo(1);
        await Assert.That(sent[2].RebalanceTimeoutMs).IsEqualTo(options.RebalanceTimeoutMs);
        await Assert.That(sent[2].SubscribedTopicNames).IsNotNull();
        await Assert.That(sent[2].SubscribedTopicNames!).Contains("test-topic");
        await Assert.That(sent[2].TopicPartitions).IsNotNull();
        await Assert.That(sent[2].TopicPartitions!.Count).IsEqualTo(1);
        await Assert.That(sent[2].TopicPartitions![0].TopicId).IsEqualTo(s_testTopicId);
        await Assert.That(sent[2].TopicPartitions![0].Partitions).Contains(0);

        // A successful response ends it: the next heartbeat is incremental again.
        await Assert.That(sent[3].RebalanceTimeoutMs).IsEqualTo(-1);
        await Assert.That(sent[3].SubscribedTopicNames).IsNull();
        await Assert.That(sent[3].TopicPartitions).IsNull();
    }

    [Test]
    public async Task ConsumerProtocol_DiscardedHeartbeatAssignment_RejoinSendsFullRequest(
        CancellationToken cancellationToken)
    {
        // A rejoin requested while a heartbeat is in flight discards the assignment its response
        // carries. The broker counts it as delivered, so the rejoin, which resumes the same epoch,
        // must be a full request or the assignment is never sent again.
        SetupSuccessfulConsumerProtocolJoin(assignment: CreateAssignment(s_testTopicId, 0));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        // 1 fails, 2 is the full retry and is discarded by a rejoin, 3 is the resumed join.
        var requests = new System.Collections.Concurrent.ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.Arg<ConsumerGroupHeartbeatRequest>());
                if (requests.Count == 1)
                {
                    return ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                        new IOException("coordinator connection closed"));
                }

                if (requests.Count == 2)
                {
                    coordinator.RequestRejoin();
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 60_000,
                    Assignment = requests.Count == 2 ? CreateAssignment(s_testTopicId) : null
                });
            });
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        // The loop stops once the rejoin is requested.
        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, cancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        ConsumerGroupHeartbeatRequest[] sent = requests.ToArray();
        await Assert.That(sent.Length).IsGreaterThanOrEqualTo(3);
        await Assert.That(sent[1].RebalanceTimeoutMs).IsEqualTo(options.RebalanceTimeoutMs);
        await Assert.That(sent[2].MemberEpoch).IsEqualTo(1);
        await Assert.That(sent[2].RebalanceTimeoutMs).IsEqualTo(options.RebalanceTimeoutMs);
        await Assert.That(sent[2].SubscribedTopicNames).IsNotNull();
        await Assert.That(sent[2].TopicPartitions).IsNotNull();
        await Assert.That(sent[2].TopicPartitions!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_HeartbeatCancelledBeforeApplyingAssignment_NextHeartbeatSendsFullRequest(
        CancellationToken cancellationToken)
    {
        // A steady heartbeat that is cancelled while it waits to apply the assignment its response
        // carried drops it. The broker counts it as delivered, so the next heartbeat must be a full
        // request or the assignment is never sent again.
        SetupSuccessfulConsumerProtocolJoin(assignment: CreateAssignment(s_testTopicId, 0));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken);
        await coordinator.StopHeartbeatAsync();

        // 1 reports the owned partition, 2 carries an assignment the loop never applies, 3 must
        // be a full request.
        var requests = new System.Collections.Concurrent.ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        var secondSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SemaphoreSlim stateLock = GetPrivateField<SemaphoreSlim>(coordinator, "_lock");
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.Arg<ConsumerGroupHeartbeatRequest>());
                int count = requests.Count;
                if (count == 2)
                {
                    // Hold the state lock so the loop waits to apply this response.
                    stateLock.Wait(CancellationToken.None);
                    secondSent.TrySetResult(true);
                }

                if (count == 3)
                {
                    thirdSent.TrySetResult(true);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 1,
                    Assignment = count == 2 ? CreateAssignment(s_testTopicId) : null
                });
            });
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        using (var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            Task loop = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, loopCts.Token);
            await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await loopCts.CancelAsync();
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            finally
            {
                stateLock.Release();
            }
        }

        using (var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            Task loop = InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, loopCts.Token);
            await thirdSent.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await loopCts.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        ConsumerGroupHeartbeatRequest[] sent = requests.ToArray();
        await Assert.That(sent[1].RebalanceTimeoutMs).IsEqualTo(-1);
        await Assert.That(sent[2].MemberEpoch).IsEqualTo(1);
        await Assert.That(sent[2].RebalanceTimeoutMs).IsEqualTo(options.RebalanceTimeoutMs);
        await Assert.That(sent[2].SubscribedTopicNames).IsNotNull();
        await Assert.That(sent[2].TopicPartitions).IsNotNull();
        await Assert.That(sent[2].TopicPartitions!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_PersistentTransportFailureDuringHeartbeat_HandsBackAfterSessionTimeout()
    {
        // Once a whole session timeout passes without a successful heartbeat the broker has
        // expired the member anyway: the loop stops and the foreground rejoin path takes over.
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1,
            sessionTimeoutMs: 100);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                new IOException("coordinator connection closed")));
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(GetPrivateField<int>(coordinator, "_coordinatorId")).IsEqualTo(-1);
    }

    [Test]
    public async Task ConsumerProtocol_CancelledHeartbeatTransportFailure_DoesNotInvalidateRejoin()
    {
        SetupFindCoordinator();
        var oldHeartbeatStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldHeartbeatCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldHeartbeatResponse = new TaskCompletionSource<ConsumerGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int heartbeatCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int call = Interlocked.Increment(ref heartbeatCount);
                if (call == 2)
                {
                    CancellationToken heartbeatToken = callInfo.ArgAt<CancellationToken>(2);
                    heartbeatToken.Register(
                        static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                        oldHeartbeatCancelled);
                    oldHeartbeatStarted.TrySetResult(true);
                    return new ValueTask<ConsumerGroupHeartbeatResponse>(oldHeartbeatResponse.Task);
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = call == 1 ? 1 : 2,
                    HeartbeatIntervalMs = call == 1 ? 1 : 60_000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await oldHeartbeatStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.RequestRejoin();
        Task rejoin = coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None).AsTask();
        await oldHeartbeatCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        oldHeartbeatResponse.TrySetException(new IOException("retired coordinator connection closed"));
        await rejoin.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_FindCoordinator_TransportFailureTriesNextBroker()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection availableConnection = Substitute.For<IKafkaConnection>();
        connectionPool.GetConnectionByIndexAsync(
                Arg.Is(0),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(
                new SocketException((int)SocketError.ConnectionRefused)));
        connectionPool.GetConnectionByIndexAsync(
                Arg.Is(1),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(availableConnection));
        availableConnection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "test-group",
                        NodeId = 1,
                        Host = "broker-1",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
        availableConnection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 1,
                HeartbeatIntervalMs = 60_000
            }));

        await using var metadataManager = new MetadataManager(connectionPool, ["broker-0:9092"]);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "broker-0", Port = 9092 },
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9092 }
            ],
            Topics = []
        });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000),
            connectionPool,
            metadataManager);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(GetPrivateField<int>(coordinator, "_coordinatorId")).IsEqualTo(1);
        await connectionPool.Received().GetConnectionByIndexAsync(
            Arg.Is(1),
            Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_FindCoordinator_TransportFailureExhaustionThrowsGroupException()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionByIndexAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(
                new SocketException((int)SocketError.ConnectionRefused)));

        await using var metadataManager = new MetadataManager(connectionPool, ["broker-0:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "broker-0", Port = 9092 },
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9092 }
            ],
            Topics = []
        });
        ConsumerOptions options = CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, connectionPool, metadataManager);

        GroupException? exception = await Assert.That(async () =>
                await InvokeFindCoordinatorAsync(coordinator, CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.CoordinatorNotAvailable);
        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
        await connectionPool.Received(5).GetConnectionByIndexAsync(
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    public enum CoordinatorTransportFailure
    {
        ConnectionResetDuringTlsHandshake,
        ConnectionRefused,
        DnsResolutionFailed,
        ConnectionSetupTimedOut,
        TokenEndpointUnavailable
    }

    private static Exception CreateCoordinatorTransportFailure(CoordinatorTransportFailure failure)
    {
        return failure switch
        {
            CoordinatorTransportFailure.ConnectionResetDuringTlsHandshake => new IOException(
                "Received an unexpected EOF or 0 bytes from the transport stream.",
                new SocketException((int)SocketError.ConnectionReset)),
            CoordinatorTransportFailure.ConnectionRefused => new SocketException((int)SocketError.ConnectionRefused),
            CoordinatorTransportFailure.DnsResolutionFailed => new DnsResolutionException(
                "broker-1",
                9092,
                new SocketException((int)SocketError.HostNotFound)),
            CoordinatorTransportFailure.ConnectionSetupTimedOut => new TimeoutException("Connection setup timed out."),
            CoordinatorTransportFailure.TokenEndpointUnavailable =>
                AuthenticationException.FromTemporaryTokenEndpointFailure("status ServiceUnavailable"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };
    }

    // Regression tests for #3339: a broker that resets or refuses connections while the consumer
    // joins must not fail the poll. FindCoordinator succeeds on a healthy broker and names a
    // coordinator whose connection cannot be set up; the join loop must re-discover and retry
    // instead of propagating the raw transport exception to the caller.
    [Test]
    [Arguments(CoordinatorTransportFailure.ConnectionResetDuringTlsHandshake)]
    [Arguments(CoordinatorTransportFailure.ConnectionRefused)]
    [Arguments(CoordinatorTransportFailure.DnsResolutionFailed)]
    [Arguments(CoordinatorTransportFailure.ConnectionSetupTimedOut)]
    [Arguments(CoordinatorTransportFailure.TokenEndpointUnavailable)]
    public async Task ConsumerProtocol_Join_CoordinatorConnectionFailure_RediscoversAndRetries(
        CoordinatorTransportFailure failure)
    {
        await using var topology = new SplitCoordinatorTopology();
        Exception transportFailure = CreateCoordinatorTransportFailure(failure);
        topology.FailCoordinatorLease(attempt => attempt == 1 ? transportFailure : null);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(GetPrivateField<int>(coordinator, "_coordinatorId"))
            .IsEqualTo(SplitCoordinatorTopology.CoordinatorBrokerId);
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(2);
        // The coordinator may have moved while it was unreachable, so the retry re-discovers it.
        await Assert.That(topology.FindCoordinatorCount).IsEqualTo(2);
        await Assert.That(GetPrivateField<string?>(coordinator, "_lastHeartbeatFailure")).IsNull();
    }

    [Test]
    public async Task ConsumerProtocol_Join_HeartbeatTransportFailure_RediscoversAndRetries()
    {
        await using var topology = new SplitCoordinatorTopology();
        int heartbeatCount = 0;
        topology.CoordinatorConnection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref heartbeatCount) == 1
                ? ValueTask.FromException<ConsumerGroupHeartbeatResponse>(
                    new IOException("Socket closed while writing a Kafka request frame."))
                : ValueTask.FromResult(SplitCoordinatorTopology.CreateJoinResponse()));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(heartbeatCount).IsEqualTo(2);
        await Assert.That(topology.FindCoordinatorCount).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_Join_PersistentCoordinatorConnectionFailure_FailsAfterRebalanceTimeout()
    {
        await using var topology = new SplitCoordinatorTopology();
        var transportFailure = new IOException(
            "Received an unexpected EOF or 0 bytes from the transport stream.",
            new SocketException((int)SocketError.ConnectionReset));
        topology.FailCoordinatorLease(_ => transportFailure);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            rebalanceTimeoutMs: 300,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 5);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        KafkaTimeoutException? exception = await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Rebalance);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(topology.CoordinatorLeaseAttempts).IsGreaterThan(1);
        await Assert.That(GetPrivateField<string?>(coordinator, "_lastHeartbeatFailure"))
            .IsEqualTo(transportFailure.Message);
    }

    [Test]
    public async Task ConsumerProtocol_Join_PersistentCoordinatorConnectionFailure_TimeoutCarriesTheTransportCause()
    {
        await using var topology = new SplitCoordinatorTopology();
        var transportFailure = new SocketException((int)SocketError.ConnectionRefused);
        topology.FailCoordinatorLease(_ => transportFailure);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            rebalanceTimeoutMs: 300,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 5);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        KafkaTimeoutException? exception = await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.InnerException).IsSameReferenceAs(transportFailure);
    }

    [Test]
    public async Task ConsumerProtocol_Join_AttemptBlockedPastRebalanceTimeout_IsBoundedByTheJoinDeadline(
        CancellationToken cancellationToken)
    {
        // A coordinator that black-holes packets: the lease never completes on its own. The
        // deadline must end the attempt; the check between attempts never runs.
        await using var topology = new SplitCoordinatorTopology();
        topology.Pool.GetConnectionByIndexAsync(
                Arg.Is(SplitCoordinatorTopology.CoordinatorBrokerId),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                CancellationToken leaseToken = callInfo.ArgAt<CancellationToken>(2);
                var blocked = new TaskCompletionSource<IKafkaConnection>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                leaseToken.Register(() => blocked.TrySetCanceled(leaseToken));
                return new ValueTask<IKafkaConnection>(blocked.Task);
            });
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            rebalanceTimeoutMs: 200,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        Task join = coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken).AsTask();
        KafkaTimeoutException? exception = await Assert.That(async () => await join.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Rebalance);
    }

    [Test]
    public async Task ConsumerProtocol_Join_TransportFailureAfterCallerCancellation_ReportsCancellation()
    {
        // A hosted service shutting down during an outage: the socket failure lands after the
        // caller's token fired. The caller must see its cancellation, not a raw IOException.
        await using var topology = new SplitCoordinatorTopology();
        using var callerCancellation = new CancellationTokenSource();
        topology.FailCoordinatorLease(_ =>
        {
            callerCancellation.Cancel();
            return new IOException("connection reset");
        });
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, callerCancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_Join_PoolDisposedAfterCoordinatorDisposal_ExitsPromptly(
        CancellationToken cancellationToken)
    {
        // A disposed pool keeps throwing ObjectDisposedException. While the coordinator is alive
        // that is a connection retired by pool churn and is retried; once the coordinator itself
        // is disposed the join must stop instead of spinning under the state lock until the
        // rebalance timeout.
        await using var topology = new SplitCoordinatorTopology();
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            rebalanceTimeoutMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        var retried = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        topology.FailCoordinatorLease(attempt =>
        {
            if (attempt >= 3)
            {
                retried.TrySetResult(true);
            }

            return new ObjectDisposedException(nameof(ConnectionPool));
        });

        Task join = coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, cancellationToken).AsTask();
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        SetPrivateField(coordinator, "_disposed", 1);

        await Assert.That(async () => await join.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
            .Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task ConsumerProtocol_Join_UnknownBroker_RefreshesMetadataAndRetries()
    {
        // FindCoordinator named a broker the pool has no route for yet. The typed routing
        // failure is retried; a plain InvalidOperationException would have escaped the join.
        await using var topology = new SplitCoordinatorTopology();
        topology.FailCoordinatorLease(attempt =>
            attempt == 1 ? new UnknownBrokerException(SplitCoordinatorTopology.CoordinatorBrokerId) : null);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_Join_WrappedTransportFailure_RediscoversAndRetries()
    {
        await using var topology = new SplitCoordinatorTopology();
        topology.FailCoordinatorLease(attempt => attempt == 1
            ? new MetadataRefreshFailedException(new SocketException((int)SocketError.ConnectionRefused))
            : null);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(topology.FindCoordinatorCount).IsEqualTo(2);
    }

    [Test]
    public async Task CommitOffsetsAsync_RetryUntilApiTimeout_RidesOutTheStaleMetadataWindow()
    {
        // The coordinator was killed; FindCoordinator keeps naming it and its connection is
        // refused far more often than the count-bounded retry allows for.
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetCommit, 8, 8);
        int commitRequests = 0;
        topology.CoordinatorConnection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref commitRequests);
                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int leasesAfterJoin = topology.CoordinatorLeaseAttempts;
        topology.FailCoordinatorLease(attempt => attempt <= leasesAfterJoin + 10
            ? new SocketException((int)SocketError.ConnectionRefused)
            : null);

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            retryUntilApiTimeout: true,
            coordinator.MembershipVersion,
            CancellationToken.None);

        await Assert.That(commitRequests).IsEqualTo(1);
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(leasesAfterJoin + 11);
    }

    [Test]
    public async Task CommitOffsetsAsync_RetryUntilApiTimeout_CoordinatorStillLoading_RediscoversAndRetries()
    {
        // #4037: a fresh broker's coordinator answered NOT_COORDINATOR while loading its offsets
        // partition for longer than the broker-answered retry count, failing a manual commit.
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetCommit, 8, 8);
        const int NotCoordinatorAnswers = RetryHelper.MaxRetries + 3;
        int commitRequests = 0;
        topology.CoordinatorConnection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new OffsetCommitResponseTopic
                    {
                        Name = "test-topic",
                        Partitions =
                        [
                            new OffsetCommitResponsePartition
                            {
                                PartitionIndex = 0,
                                ErrorCode = Interlocked.Increment(ref commitRequests) <= NotCoordinatorAnswers
                                    ? ErrorCode.NotCoordinator
                                    : ErrorCode.None
                            }
                        ]
                    }
                ]
            }));
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int lookupsAfterJoin = topology.FindCoordinatorCount;

        await coordinator.CommitOffsetsAsync(
            [new TopicPartitionOffset("test-topic", 0, 1)],
            retryUntilApiTimeout: true,
            coordinator.MembershipVersion,
            CancellationToken.None);

        await Assert.That(commitRequests).IsEqualTo(NotCoordinatorAnswers + 1);
        await Assert.That(topology.FindCoordinatorCount).IsEqualTo(lookupsAfterJoin + NotCoordinatorAnswers);
    }

    [Test]
    public async Task CommitOffsetsAsync_RetryUntilApiTimeout_PersistentFailure_ThrowsTypedTimeoutWithTheCause()
    {
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetCommit, 8, 8);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 5,
            defaultApiTimeoutMs: 300);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        var transportFailure = new SocketException((int)SocketError.ConnectionRefused);
        topology.FailCoordinatorLease(_ => transportFailure);

        KafkaTimeoutException? exception = await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    retryUntilApiTimeout: true,
                    coordinator.MembershipVersion,
                    CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.InnerException).IsSameReferenceAs(transportFailure);
    }

    [Test]
    public async Task CommitOffsetsAsync_BackgroundCommit_KeepsTheCountBoundedRetry()
    {
        // Auto-commit, rebalance and close-path commits swallow the failure; they must not hold
        // the commit lock or delay a shutdown for the length of an outage.
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetCommit, 8, 8);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int leasesAfterJoin = topology.CoordinatorLeaseAttempts;
        topology.FailCoordinatorLease(_ => new SocketException((int)SocketError.ConnectionRefused));

        await Assert.That(async () =>
                await coordinator.CommitOffsetsAsync(
                    [new TopicPartitionOffset("test-topic", 0, 1)],
                    CancellationToken.None))
            .Throws<SocketException>();
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(leasesAfterJoin + RetryHelper.MaxRetries + 1);
    }

    [Test]
    public async Task FetchOffsetsAsync_CoordinatorRefusesConnections_RidesOutTheStaleMetadataWindow()
    {
        // Position initialization on the application's poll: the crash in #3339's sibling path.
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetFetch, 7, 7);
        int fetchRequests = 0;
        topology.CoordinatorConnection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref fetchRequests);
                return ValueTask.FromResult(new OffsetFetchResponse { Topics = [], ErrorCode = ErrorCode.None });
            });
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        int leasesAfterJoin = topology.CoordinatorLeaseAttempts;
        topology.FailCoordinatorLease(attempt => attempt <= leasesAfterJoin + 6
            ? new SocketException((int)SocketError.ConnectionRefused)
            : null);

        await coordinator.FetchOffsetsAsync([new TopicPartition("test-topic", 0)], CancellationToken.None);

        await Assert.That(fetchRequests).IsEqualTo(1);
    }

    [Test]
    public async Task FetchOffsetsAsync_PersistentCoordinatorConnectionFailure_ThrowsTypedTimeoutWithTheCause()
    {
        await using var topology = new SplitCoordinatorTopology();
        topology.MetadataManager.SetApiVersion(ApiKey.OffsetFetch, 7, 7);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 5,
            requestTimeoutMs: 300);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        var transportFailure = new IOException(
            "connection reset",
            new SocketException((int)SocketError.ConnectionReset));
        topology.FailCoordinatorLease(_ => transportFailure);

        KafkaTimeoutException? exception = await Assert.That(async () =>
                await coordinator.FetchOffsetsAsync([new TopicPartition("test-topic", 0)], CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.InnerException).IsSameReferenceAs(transportFailure);
    }

    [Test]
    public async Task ConsumerProtocol_FindCoordinator_NextLookupStartsAtTheBrokerThatAnswered()
    {
        // Broker 0 refuses connections. The first lookup pays for that once; the second must
        // not try the dead broker first again.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection availableConnection = Substitute.For<IKafkaConnection>();
        int deadBrokerAttempts = 0;
        connectionPool.GetConnectionByIndexAsync(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref deadBrokerAttempts);
                return ValueTask.FromException<IKafkaConnection>(
                    new SocketException((int)SocketError.ConnectionRefused));
            });
        connectionPool.GetConnectionByIndexAsync(Arg.Is(1), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(availableConnection));
        availableConnection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "test-group",
                        NodeId = 1,
                        Host = "broker-1",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
        await using var metadataManager = new MetadataManager(connectionPool, ["broker-0:9092"]);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "broker-0", Port = 9092 },
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9092 }
            ],
            Topics = []
        });
        ConsumerOptions options = CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, connectionPool, metadataManager);

        await InvokeFindCoordinatorAsync(coordinator, CancellationToken.None);
        await InvokeFindCoordinatorAsync(coordinator, CancellationToken.None);

        await Assert.That(deadBrokerAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_Join_TlsHandshakeFailure_PropagatesWithoutRetry()
    {
        await using var topology = new SplitCoordinatorTopology();
        var handshakeFailure = AuthenticationException.FromTlsHandshake(
            "TLS handshake failed: The remote certificate is invalid according to the validation procedure.",
            new System.Security.Authentication.AuthenticationException("The remote certificate is invalid."));
        topology.FailCoordinatorLease(_ => handshakeFailure);
        ConsumerOptions options = CreateConsumerProtocolOptions(
            heartbeatIntervalMs: 60_000,
            retryBackoffMs: 1,
            retryBackoffMaxMs: 1);
        await using var coordinator = new ConsumerCoordinator(options, topology.Pool, topology.MetadataManager);

        AuthenticationException? exception = await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None))
            .Throws<AuthenticationException>();

        await Assert.That(exception!.Message).IsEqualTo(handshakeFailure.Message);
        await Assert.That(topology.CoordinatorLeaseAttempts).IsEqualTo(1);
        await Assert.That(topology.FindCoordinatorCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(ErrorCode.GroupAuthorizationFailed)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.InvalidGroupId)]
    public async Task ConsumerProtocol_FatalGroupErrorDuringHeartbeat_PropagatesOnNextEnsureActiveGroup(
        ErrorCode errorCode)
    {
        SetupFindCoordinator();

        int callCount = 0;

        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);

                if (count == 1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-1",
                        MemberEpoch = 5,
                        HeartbeatIntervalMs = 60_000
                    });
                }

                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = errorCode,
                    ErrorMessage = "fatal group error",
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);

        await coordinator.StopHeartbeatAsync();
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);
        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, CancellationToken.None);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);

        KafkaException? caught = null;
        try
        {
            await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        }
        catch (KafkaException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.ErrorCode).IsEqualTo(errorCode);
        if (errorCode == ErrorCode.InvalidGroupId)
        {
            await Assert.That(caught).IsTypeOf<GroupException>();
            await Assert.That(((GroupException)caught).GroupId).IsEqualTo("test-group");
        }
        else
        {
            await Assert.That(caught.GetType()).IsEqualTo(typeof(AuthorizationException));
        }

        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerProtocol_UnknownMemberId_InJoinPath_ResetsAndRetries()
    {
        SetupFindCoordinator();

        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount switch
                {
                    // First: UnknownMemberId (broker forgot this member)
                    1 => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.UnknownMemberId,
                        ErrorMessage = "Unknown member",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    }),
                    // Second: successful fresh join
                    _ => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = "member-2",
                        MemberEpoch = 1,
                        HeartbeatIntervalMs = 5000
                    })
                };
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.MemberId).IsEqualTo("member-2");
        await Assert.That(callCount).IsEqualTo(2);
    }

    #endregion

    #region Static Membership Tests

    [Test]
    public async Task ConsumerProtocol_StaticMembership_SendsInstanceId()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(groupInstanceId: "static-instance-1");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r => r != null && r.InstanceId == "static-instance-1"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_InitialJoin_SendsClientRack()
    {
        SetupSuccessfulConsumerProtocolJoin();
        ConsumerOptions options = CreateConsumerProtocolOptions(clientRack: "rack-a");
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await _connection.Received().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Is<ConsumerGroupHeartbeatRequest>(r => r != null && r.RackId == "rack-a"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    #endregion

    #region Server-side Regex Subscription Tests

    [Test]
    public async Task ConsumerProtocol_ServerSideRegex_SendsRegexInsteadOfTopicNames()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        ConsumerGroupHeartbeatRequest? capturedRequest = null;
        short capturedVersion = -1;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedRequest = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                capturedVersion = ci.ArgAt<short>(1);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = capturedRequest.MemberId,
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 5000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), "orders-.*", CancellationToken.None);

        await Assert.That(capturedVersion).IsEqualTo((short)1);
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.SubscribedTopicNames).IsNotNull();
        await Assert.That(capturedRequest.SubscribedTopicNames!).IsEmpty();
        await Assert.That(capturedRequest.SubscribedTopicRegex).IsEqualTo("orders-.*");
    }

    [Test]
    public async Task ConsumerProtocol_SwitchFromRegexToTopics_ClearsRegex()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), "orders-.*", CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        requests.Clear();

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, null, CancellationToken.None);
        await Assert.That(requests).IsEmpty();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(requests).Count().IsEqualTo(1);
        await Assert.That(requests[0].SubscribedTopicNames).IsNotNull();
        await Assert.That(requests[0].SubscribedTopicNames!).Contains("test-topic");
        await Assert.That(requests[0].SubscribedTopicRegex).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task ConsumerProtocol_SwitchFromTopicsToRegex_ClearsTopics()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest request = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(request);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = request.MemberId,
                    MemberEpoch = request.MemberEpoch == 0 ? 1 : request.MemberEpoch,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        requests.Clear();

        await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), "orders-.*", CancellationToken.None);
        await Assert.That(requests).IsEmpty();

        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(requests).Count().IsEqualTo(1);
        await Assert.That(requests[0].SubscribedTopicNames).IsNotNull();
        await Assert.That(requests[0].SubscribedTopicNames!).IsEmpty();
        await Assert.That(requests[0].SubscribedTopicRegex).IsEqualTo("orders-.*");
    }

    [Test]
    public async Task ConsumerProtocol_ServerSideRegex_BrokerWithoutV1_ThrowsBrokerVersionException()
    {
        SetupFindCoordinator();
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), "orders-.*", CancellationToken.None))
            .Throws<BrokerVersionException>()
            .WithMessageContaining("Kafka 4.1");
    }

    [Test]
    public async Task ConsumerProtocol_StableSubscription_RejectsRegexBeforeAcceptingItOnV0Broker()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(heartbeatIntervalMs: 60_000);

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        _connection.ClearReceivedCalls();
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);

        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(
                    new HashSet<string>(),
                    "orders-.*",
                    CancellationToken.None))
            .Throws<BrokerVersionException>()
            .WithMessageContaining("Kafka 4.1");

        await _connection.DidNotReceive().SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
            Arg.Any<ConsumerGroupHeartbeatRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ConsumerProtocol_StableRegex_CapabilityLossDuringHeartbeat_PropagatesToPoll()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(heartbeatIntervalMs: 60_000);

        ConsumerOptions options = CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000);
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string>();

        await coordinator.EnsureActiveGroupAsync(topics, "orders-.*", CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        SetPrivateField(coordinator, "_heartbeatIntervalMs", 1);

        await InvokeConsumerProtocolHeartbeatLoopAsync(coordinator, CancellationToken.None);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(async () =>
                await coordinator.EnsureActiveGroupAsync(topics, "orders-.*", CancellationToken.None))
            .Throws<BrokerVersionException>()
            .WithMessageContaining("Kafka 4.1");
    }

    [Test]
    public async Task ConsumerProtocol_InvalidRegularExpression_ThrowsGroupException()
    {
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();
        SetupConsumerGroupHeartbeat(errorCode: ErrorCode.InvalidRegularExpression);

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        GroupException? caught = null;
        try
        {
            await coordinator.EnsureActiveGroupAsync(new HashSet<string>(), "orders-(", CancellationToken.None);
        }
        catch (GroupException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.ErrorCode).IsEqualTo(ErrorCode.InvalidRegularExpression);
        await Assert.That(caught.Message).Contains("orders-(");
    }

    #endregion

    #region KIP-1082 Client-Generated Member ID Tests

    [Test]
    public async Task ConsumerProtocol_V1_InitialJoin_SendsClientGeneratedUuid()
    {
        // Broker supports v1 — client should generate a UUID, not send empty string
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        ConsumerGroupHeartbeatRequest? capturedRequest = null;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedRequest = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = capturedRequest.MemberId, // v1: broker echoes client-generated ID
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 5000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.MemberId).IsNotEmpty();
        // Must be a valid UUID v4
        await Assert.That(Guid.TryParse(capturedRequest.MemberId, out _)).IsTrue();
    }

    [Test]
    public async Task ConsumerProtocol_V0_InitialJoin_SendsEmptyMemberId()
    {
        // Broker supports only v0 — client must send empty string (server-assigned ID)
        // _metadataManager already seeded with v0 in constructor
        SetupFindCoordinator();

        ConsumerGroupHeartbeatRequest? capturedRequest = null;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedRequest = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "server-assigned-id",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 5000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.MemberId).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task ConsumerProtocol_V1_AfterUnknownMemberId_GeneratesNewUuid()
    {
        // After UnknownMemberId reset, a fresh UUID should be generated (not reuse old one)
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest req = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(req);
                callCount++;

                return callCount switch
                {
                    // First: success
                    1 => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = req.MemberId,
                        MemberEpoch = 1,
                        HeartbeatIntervalMs = 60000
                    }),
                    // Second: UnknownMemberId (broker forgot this member)
                    2 => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.UnknownMemberId,
                        ErrorMessage = "Unknown member",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    }),
                    // Third: fresh join with new UUID
                    _ => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = req.MemberId,
                        MemberEpoch = 2,
                        HeartbeatIntervalMs = 60000
                    })
                };
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        // First join succeeds
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        string firstUuid = requests[0].MemberId;

        // Force Unjoined so EnsureActiveGroupAsync re-enters the join path.
        // The join path will hit UnknownMemberId, which calls ResetMemberState(),
        // then retries with a fresh UUID.
        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        // The third request (after reset) should have a different UUID
        await Assert.That(requests).Count().IsGreaterThanOrEqualTo(3);
        string thirdUuid = requests[2].MemberId;

        await Assert.That(firstUuid).IsNotEmpty();
        await Assert.That(thirdUuid).IsNotEmpty();
        await Assert.That(thirdUuid).IsNotEqualTo(firstUuid);
        await Assert.That(Guid.TryParse(thirdUuid, out _)).IsTrue();
    }

    [Test]
    public async Task ConsumerProtocol_V1_AfterFencedMemberEpoch_ReusesSameMemberId()
    {
        // After FencedMemberEpoch, the member ID should be preserved (same member, just stale epoch)
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        var requests = new List<ConsumerGroupHeartbeatRequest>();
        int callCount = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ConsumerGroupHeartbeatRequest req = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                requests.Add(req);
                callCount++;

                if (callCount == 1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.None,
                        MemberId = req.MemberId,
                        MemberEpoch = 5,
                        HeartbeatIntervalMs = 60000
                    });
                }

                if (callCount == 2)
                {
                    // FencedMemberEpoch — member exists but epoch is stale
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.FencedMemberEpoch,
                        ErrorMessage = "Fenced",
                        MemberEpoch = 0,
                        HeartbeatIntervalMs = 5000
                    });
                }

                // Rejoin succeeds
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = req.MemberId,
                    MemberEpoch = 6,
                    HeartbeatIntervalMs = 60000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        var topics = new HashSet<string> { "test-topic" };

        // First join
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        string firstUuid = requests[0].MemberId;

        // Force Unjoined so EnsureActiveGroupAsync re-enters the join path
        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);

        // After fencing, the rejoin should use the SAME member ID
        string rejoinUuid = requests[^1].MemberId;
        await Assert.That(rejoinUuid).IsEqualTo(firstUuid);
    }

    [Test]
    public async Task ConsumerProtocol_V1_MemberIdStoredOnCoordinator()
    {
        // The client-generated UUID should be exposed as the coordinator's MemberId
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();

        ConsumerGroupHeartbeatRequest? capturedRequest = null;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedRequest = ci.Arg<ConsumerGroupHeartbeatRequest>()!;
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = capturedRequest.MemberId,
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 5000
                });
            });

        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await Assert.That(coordinator.MemberId).IsEqualTo(capturedRequest!.MemberId);
        await Assert.That(Guid.TryParse(coordinator.MemberId, out _)).IsTrue();
    }

    [Test]
    public async Task JoinRetryDelay_DoesNotExceedRemainingRebalanceTimeout()
    {
        TimeSpan delay = ConsumerCoordinator.GetJoinRetryDelay(
            retryDelayMs: 10_000,
            elapsed: TimeSpan.FromMilliseconds(900),
            rebalanceTimeout: TimeSpan.FromSeconds(1));

        await Assert.That(delay).IsEqualTo(TimeSpan.FromMilliseconds(100));
    }

    [Test]
    public async Task JoinRetryDelay_WhenDeadlinePassed_ReturnsZero()
    {
        TimeSpan delay = ConsumerCoordinator.GetJoinRetryDelay(
            retryDelayMs: 10_000,
            elapsed: TimeSpan.FromSeconds(1),
            rebalanceTimeout: TimeSpan.FromSeconds(1));

        await Assert.That(delay).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task IsAssignmentSyncCurrent_PendingFatalHeartbeat_ReturnsFalse()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        const int AssignmentVersion = 7;
        SetPrivateField(coordinator, "_state", CoordinatorState.Stable);
        SetPrivateField(coordinator, "_assignmentVersion", AssignmentVersion);

        await Assert.That(coordinator.IsAssignmentSyncCurrent(AssignmentVersion)).IsTrue();

        SetPrivateField(
            coordinator,
            "_fatalHeartbeatException",
            new GroupException(ErrorCode.GroupAuthorizationFailed, "fatal heartbeat"));

        await Assert.That(coordinator.IsAssignmentSyncCurrent(AssignmentVersion)).IsFalse();
    }

    [Test]
    public async Task TryRecordPollFast_PendingFatalHeartbeat_ThrowsBeforeLockPath()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);

        await Assert.That(coordinator.TryRecordPollFast()).IsTrue();

        SetPrivateField(
            coordinator,
            "_fatalHeartbeatException",
            new GroupException(ErrorCode.GroupAuthorizationFailed, "fatal heartbeat"));

        await Assert.That(() => coordinator.TryRecordPollFast())
            .Throws<GroupException>();
    }

    [Test]
    public async Task IsAssignmentSyncCurrent_HeartbeatAssignmentProcessing_ReturnsFalse()
    {
        ConsumerOptions options = CreateConsumerProtocolOptions();
        await using var coordinator = new ConsumerCoordinator(options, _connectionPool, _metadataManager);
        const int AssignmentVersion = 7;
        SetPrivateField(coordinator, "_state", CoordinatorState.Stable);
        SetPrivateField(coordinator, "_assignmentVersion", AssignmentVersion);

        await Assert.That(coordinator.IsAssignmentSyncCurrent(AssignmentVersion)).IsTrue();

        SetPrivateField(coordinator, "_assignmentProcessingCount", 1);

        await Assert.That(coordinator.IsAssignmentSyncCurrent(AssignmentVersion)).IsFalse();
    }

    #endregion

    private static T GetPrivateField<T>(ConsumerCoordinator coordinator, string fieldName)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found.");
        return (T)field.GetValue(coordinator)!;
    }

    private static void SetPrivateField<T>(ConsumerCoordinator coordinator, string fieldName, T value)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found.");
        field.SetValue(coordinator, value);
    }

    /// <summary>
    /// Two-broker topology for join transport tests. Broker 0 is always reachable and answers
    /// FindCoordinator with broker 1; the caller controls whether broker 1's connection lease
    /// succeeds, mirroring a healthy cluster whose group coordinator is restarting.
    /// </summary>
    private sealed class SplitCoordinatorTopology : IAsyncDisposable
    {
        public const int MetadataBrokerId = 0;
        public const int CoordinatorBrokerId = 1;

        private int _findCoordinatorCount;
        private int _coordinatorLeaseAttempts;

        public IConnectionPool Pool
        {
            get;
        } = Substitute.For<IConnectionPool>();
        public IKafkaConnection CoordinatorConnection
        {
            get;
        } = Substitute.For<IKafkaConnection>();
        public MetadataManager MetadataManager
        {
            get;
        }
        public int FindCoordinatorCount => Volatile.Read(ref _findCoordinatorCount);
        public int CoordinatorLeaseAttempts => Volatile.Read(ref _coordinatorLeaseAttempts);

        public SplitCoordinatorTopology()
        {
            IKafkaConnection metadataConnection = Substitute.For<IKafkaConnection>();
            metadataConnection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                    Arg.Any<FindCoordinatorRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    Interlocked.Increment(ref _findCoordinatorCount);
                    return ValueTask.FromResult(new FindCoordinatorResponse
                    {
                        Coordinators =
                        [
                            new Coordinator
                            {
                                Key = "test-group",
                                NodeId = CoordinatorBrokerId,
                                Host = "broker-1",
                                Port = 9092,
                                ErrorCode = ErrorCode.None
                            }
                        ]
                    });
                });
            CoordinatorConnection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                    Arg.Any<ConsumerGroupHeartbeatRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(CreateJoinResponse()));

            Pool.GetConnectionByIndexAsync(
                    Arg.Is(MetadataBrokerId),
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(metadataConnection));
            FailCoordinatorLease(static _ => null);

            MetadataManager = new MetadataManager(Pool, ["broker-0:9092"]);
            MetadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
            MetadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
            // Broker 0 is registered first so FindCoordinator's broker cycling starts on the
            // reachable broker and every coordinator lease attempt belongs to the heartbeat.
            MetadataManager.Metadata.Update(new MetadataResponse
            {
                Brokers =
                [
                    new BrokerMetadata { NodeId = MetadataBrokerId, Host = "broker-0", Port = 9092 },
                    new BrokerMetadata { NodeId = CoordinatorBrokerId, Host = "broker-1", Port = 9092 }
                ],
                Topics = []
            });
        }

        public static ConsumerGroupHeartbeatResponse CreateJoinResponse()
        {
            return new()
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 1,
                HeartbeatIntervalMs = 60_000
            };
        }

        /// <summary>
        /// Controls the coordinator's connection lease: <paramref name="failureForAttempt"/>
        /// receives the 1-based attempt number and returns the exception to fault with, or
        /// null to hand out the coordinator connection.
        /// </summary>
        public void FailCoordinatorLease(Func<int, Exception?> failureForAttempt)
        {
            Pool.GetConnectionByIndexAsync(
                    Arg.Is(CoordinatorBrokerId),
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    Exception? failure = failureForAttempt(Interlocked.Increment(ref _coordinatorLeaseAttempts));
                    return failure is null
                        ? ValueTask.FromResult(CoordinatorConnection)
                        : ValueTask.FromException<IKafkaConnection>(failure);
                });
        }

        public ValueTask DisposeAsync()
        {
            return MetadataManager.DisposeAsync();
        }
    }

    private sealed class RetirableTestConnection(IKafkaConnection inner) :
        IKafkaConnection,
        IRetirableKafkaConnection
    {
        private int _leaseCount;

        public int BrokerId => inner.BrokerId;
        public string Host => inner.Host;
        public int Port => inner.Port;
        public bool IsConnected => inner.IsConnected;
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        public int ActiveOperationCount => 0;

        public bool TryAcquireLease()
        {
            return Interlocked.CompareExchange(ref _leaseCount, 1, 0) == 0;
        }

        public void ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }

        public void BeginRetirement()
        {
        }

        public void CompleteRetirement()
        {
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendFireAndForgetAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendPipelinedAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
                request,
                apiVersion,
                cancellationToken);
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
                request,
                apiVersion,
                cancellationToken);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return inner.ConnectAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }
}
