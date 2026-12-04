using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

/// <summary>
/// Tests that CreateTopicsAsync retries are idempotent: a retriable failure after the
/// broker accepted the create must not surface TopicAlreadyExists from the retry attempt.
/// </summary>
public sealed class AdminClientCreateTopicsRetryTests
{
    private const string TopicName = "retry-topic";

    [Test]
    public async Task CreateTopicsAsync_TopicAlreadyExistsOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager _) = CreateAdminWithMockConnection();

        int createCalls = 0;
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // First attempt: broker processed the create but the client saw a
                // retriable failure (e.g. response timeout). Retry hits AlreadyExists.
                if (Interlocked.Increment(ref createCalls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new CreateTopicsResponse
                {
                    Topics =
                    [
                        new CreateTopicsResponseTopic
                        {
                            Name = TopicName,
                            ErrorCode = ErrorCode.TopicAlreadyExists,
                            ErrorMessage = $"Topic '{TopicName}' already exists."
                        }
                    ]
                });
            });

        await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]);

        await Assert.That(createCalls).IsEqualTo(2);
    }

    [Test]
    public async Task CreateTopicsAsync_ValidateOnly_TopicAlreadyExistsOnRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager _) = CreateAdminWithMockConnection();

        int createCalls = 0;
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref createCalls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new CreateTopicsResponse
                {
                    Topics =
                    [
                        new CreateTopicsResponseTopic
                        {
                            Name = TopicName,
                            ErrorCode = ErrorCode.TopicAlreadyExists,
                            ErrorMessage = $"Topic '{TopicName}' already exists."
                        }
                    ]
                });
            });

        // Validate-only never mutates cluster state, so AlreadyExists on a retry is a
        // genuine conflict and must surface.
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.CreateTopicsAsync(
                [new NewTopic { Name = TopicName, NumPartitions = 1 }],
                new CreateTopicsOptions { ValidateOnly = true }));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
    }

    [Test]
    public async Task CreateTopicsAsync_TopicAlreadyExistsAfterNonAmbiguousRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager _) = CreateAdminWithMockConnection();
        int createCalls = 0;

        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new CreateTopicsResponse
            {
                Topics =
                [
                    new CreateTopicsResponseTopic
                    {
                        Name = TopicName,
                        ErrorCode = Interlocked.Increment(ref createCalls) == 1
                            ? ErrorCode.NotController
                            : ErrorCode.TopicAlreadyExists
                    }
                ]
            }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
        await Assert.That(createCalls).IsEqualTo(2);
    }

    [Test]
    public async Task CreateTopicsAsync_TopicAlreadyExistsOnFirstAttempt_Throws()
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager _) = CreateAdminWithMockConnection();

        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new CreateTopicsResponse
            {
                Topics =
                [
                    new CreateTopicsResponseTopic
                    {
                        Name = TopicName,
                        ErrorCode = ErrorCode.TopicAlreadyExists,
                        ErrorMessage = $"Topic '{TopicName}' already exists."
                    }
                ]
            }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateTopicsAsync_NoController_RefreshesUntilControllerIsElected(bool detailed)
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager metadata) = CreateAdminWithMockConnection();
        await using AdminClient ownedAdmin = admin;
        metadata.Metadata.Update(CreateMetadataResponse(controllerId: -1));
        int refreshes = 0;
        int refreshesWhenSent = 0;
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CreateMetadataResponse(
                controllerId: ++refreshes < 5 ? -1 : 1)));
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                refreshesWhenSent = refreshes;
                return ValueTask.FromResult(new CreateTopicsResponse
                {
                    Topics = [new CreateTopicsResponseTopic { Name = TopicName, ErrorCode = ErrorCode.None }]
                });
            });

        if (detailed)
        {
            IReadOnlyDictionary<string, AdminMutationResult> results = await admin.CreateTopicsDetailedAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]);
            await Assert.That(results[TopicName].IsSuccess).IsTrue();
        }
        else
        {
            await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]);
        }

        // A missing route must not exhaust the three retries for broker error responses.
        await Assert.That(refreshesWhenSent).IsEqualTo(5);
        await connection.Received(1).SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
            Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateTopicsAsync_NoControllerUntilDeadline_ThrowsKafkaTimeoutWithoutSending(bool detailed)
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager metadata) = CreateAdminWithMockConnection();
        await using AdminClient ownedAdmin = admin;
        metadata.Metadata.Update(CreateMetadataResponse(controllerId: -1));
        int refreshes = 0;
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ++refreshes < 5
                ? ValueTask.FromResult(CreateMetadataResponse(controllerId: -1))
                : WaitForCancellationAsync(call.ArgAt<CancellationToken>(2)));

        KafkaTimeoutException? exception;
        if (detailed)
        {
            IReadOnlyDictionary<string, AdminMutationResult> results = await admin.CreateTopicsDetailedAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }],
                new CreateTopicsOptions { TimeoutMs = 1000 });
            await Assert.That(results[TopicName].Outcome).IsEqualTo(AdminMutationOutcome.NotAttempted);
            exception = results[TopicName].Exception as KafkaTimeoutException;
            await Assert.That(exception).IsNotNull();
        }
        else
        {
            exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
                await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }],
                    new CreateTopicsOptions { TimeoutMs = 1000 }));
        }

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        var cause = exception.InnerException as KafkaException;
        await Assert.That(cause).IsNotNull();
        await Assert.That(cause!.ErrorCode).IsEqualTo(ErrorCode.BrokerNotAvailable);
        await Assert.That(cause.IsRetriable).IsTrue();
        await Assert.That(refreshes).IsEqualTo(5);
        await connection.DidNotReceive().SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
            Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateTopicsAsync_NoController_CallerCancellationStopsRecovery()
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager metadata) = CreateAdminWithMockConnection();
        await using AdminClient ownedAdmin = admin;
        using var cancellation = new CancellationTokenSource();
        metadata.Metadata.Update(CreateMetadataResponse(controllerId: -1));
        var recoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                recoveryStarted.TrySetResult();
                return WaitForCancellationAsync(call.ArgAt<CancellationToken>(2));
            });

        Task pending = admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }],
            cancellationToken: cancellation.Token).AsTask();
        try
        {
            await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cancellation.Cancel();
        }

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
        await Assert.That(exception!.CancellationToken).IsEqualTo(cancellation.Token);
        await connection.DidNotReceive().SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
            Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CreateTopicsAsync_AcknowledgedBeforeMetadataPropagates_UsesRemainingBudget(bool becomesReady)
    {
        (AdminClient admin, IKafkaConnection connection, MetadataManager _) = CreateAdminWithMockConnection();
        await using AdminClient ownedAdmin = admin;
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new CreateTopicsResponse
            {
                Topics = [new CreateTopicsResponseTopic { Name = TopicName, ErrorCode = ErrorCode.None }]
            }));

        // Keep metadata behind the controller beyond the old five polls per mutation attempt.
        const int UnknownResponses = 25;
        int topicRequests = 0;
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Is<MetadataRequest>(request => request.Topics != null && request.Topics.Count == 1),
                Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                topicRequests++;
                return ValueTask.FromResult(becomesReady && topicRequests > UnknownResponses
                    ? CreateMetadataResponse()
                    : CreateMetadataResponse(partitions: [], topicError: ErrorCode.UnknownTopicOrPartition));
            });

        if (becomesReady)
        {
            await admin.CreateTopicsAsync([new NewTopic { Name = TopicName }]);
            await Assert.That(topicRequests).IsEqualTo(UnknownResponses + 1);
        }
        else
        {
            KafkaTimeoutException? timeout = await Assert.ThrowsAsync<KafkaTimeoutException>(() =>
                admin.CreateTopicsAsync([new NewTopic { Name = TopicName }], new CreateTopicsOptions { TimeoutMs = 1000 }).AsTask());
            await Assert.That(timeout!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
            await Assert.That((timeout.InnerException as KafkaException)?.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        }

        await connection.Received(1).SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
            Arg.Any<CreateTopicsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(1)]
    [Arguments(-1)]
    public async Task CreateTopicsAsync_RefreshReportsLeaderlessAtCachedEpoch_KeepsWaitingForLeader(int leaderEpoch)
    {
        // The cache already holds the topic with leader 1 at epoch 1. Responses that report the
        // partition leaderless at that (or an unknown) epoch keep the cached leader for routing,
        // but the create must keep waiting until a response reports a leader.
        (AdminClient admin, IKafkaConnection connection, MetadataManager metadata) = CreateAdminWithMockConnection();
        int leaderlessResponses = 2;
        int metadataRequests = 0;
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref metadataRequests);
                MetadataResponse response = CreateMetadataResponse();
                if (Interlocked.Decrement(ref leaderlessResponses) >= 0)
                {
                    PartitionMetadata partition = response.Topics[0].Partitions[0];
                    response = CreateMetadataResponse(partitions: [
                        new PartitionMetadata
                        {
                            PartitionIndex = partition.PartitionIndex,
                            LeaderId = -1,
                            LeaderEpoch = leaderEpoch,
                            ReplicaNodes = partition.ReplicaNodes,
                            IsrNodes = partition.IsrNodes,
                            OfflineReplicas = [],
                            ErrorCode = ErrorCode.LeaderNotAvailable
                        }
                    ]);
                }

                return ValueTask.FromResult(response);
            });
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new CreateTopicsResponse
            {
                Topics = [new CreateTopicsResponseTopic { Name = TopicName, ErrorCode = ErrorCode.None }]
            }));

        await admin.CreateTopicsAsync([new NewTopic { Name = TopicName, NumPartitions = 1 }]);

        await Assert.That(metadataRequests).IsGreaterThanOrEqualTo(3);
        PartitionInfo? partitionInfo = metadata.Metadata.GetPartitionInfo(TopicName, 0);
        await Assert.That(partitionInfo!.LeaderId).IsEqualTo(1);
        await Assert.That(partitionInfo.LatestRefreshReportedNoLeader).IsFalse();
    }

    private static async ValueTask<MetadataResponse> WaitForCancellationAsync(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("Cancellation was expected.");
    }

    private static (AdminClient Admin, IKafkaConnection Connection, MetadataManager Metadata) CreateAdminWithMockConnection()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(CreateMetadataResponse());
        metadataManager.SetApiVersion(ApiKey.CreateTopics, 5, 7);
        metadataManager.SetApiVersion(ApiKey.Metadata, 9, 13);

        // Metadata refreshes (retry helper + WaitForTopicLeadersAsync) must observe the
        // topic with all partition leaders elected so the create completes.
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateMetadataResponse()));

        // Metadata refresh negotiates API versions on the connection first.
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(ApiKey.Metadata, 9, 13),
                    new ApiVersion(ApiKey.CreateTopics, 5, 7)
                ]
            }));

        var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"], RetryBackoffMs = 1, RetryBackoffMaxMs = 5 },
            pool,
            metadataManager);

        return (admin, connection, metadataManager);
    }

    private static MetadataResponse CreateMetadataResponse(int controllerId = 1, IReadOnlyList<PartitionMetadata>? partitions = null, ErrorCode topicError = ErrorCode.None)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata
                {
                    NodeId = 1,
                    Host = "localhost",
                    Port = 9092
                }
            ],
            ClusterId = "test-cluster",
            ControllerId = controllerId,
            Topics =
            [
                new TopicMetadata
                {
                    Name = TopicName,
                    ErrorCode = topicError,
                    Partitions = partitions ??
                    [
                        new PartitionMetadata
                        {
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1],
                            OfflineReplicas = [],
                            ErrorCode = ErrorCode.None
                        }
                    ]
                }
            ]
        };
    }
}
