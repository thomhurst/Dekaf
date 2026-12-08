using System.Reflection;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientTransactionIntrospectionTests
{
    [Test]
    public async Task ListTransactionsAsync_FansOutToAllBrokersAndMergesResults()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<ListTransactionsRequest, ListTransactionsResponse>(
                Arg.Any<ListTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ListTransactionsResponse
            {
                ErrorCode = ErrorCode.None,
                UnknownStateFilters = ["UnknownState"],
                TransactionStates =
                [
                    new ListTransactionsResponseState
                    {
                        TransactionalId = "tx-a",
                        ProducerId = 101,
                        TransactionState = "Ongoing"
                    }
                ]
            }));

        connections[2].SendAsync<ListTransactionsRequest, ListTransactionsResponse>(
                Arg.Any<ListTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ListTransactionsResponse
            {
                ErrorCode = ErrorCode.None,
                UnknownStateFilters = [],
                TransactionStates =
                [
                    new ListTransactionsResponseState
                    {
                        TransactionalId = "tx-b",
                        ProducerId = 202,
                        TransactionState = "PrepareCommit"
                    },
                    new ListTransactionsResponseState
                    {
                        TransactionalId = "tx-a",
                        ProducerId = 999,
                        TransactionState = "Ongoing"
                    }
                ]
            }));

        ListTransactionsResult result = await admin.ListTransactionsAsync(new ListTransactionsOptions
        {
            StateFilters = ["Ongoing"],
            ProducerIdFilters = [101],
            DurationFilterMs = 1000,
            TransactionalIdPattern = "tx-.*"
        });

        await Assert.That(result.UnknownStateFilters).IsEquivalentTo(["UnknownState"]);
        await Assert.That(result.Transactions.Select(t => t.TransactionalId)).IsEquivalentTo(["tx-a", "tx-b"]);
        await Assert.That(result.Transactions.Count(t => t.TransactionalId == "tx-a")).IsEqualTo(1);
        await Assert.That(result.Transactions.Single(t => t.TransactionalId == "tx-a").CoordinatorId).IsEqualTo(1);
        await Assert.That(result.Transactions.Single(t => t.TransactionalId == "tx-b").CoordinatorId).IsEqualTo(2);

        await connections[1].Received(1).SendAsync<ListTransactionsRequest, ListTransactionsResponse>(
            Arg.Is<ListTransactionsRequest>(r =>
                r != null && r.StateFilters!.Count == 1 &&
                r.StateFilters[0] == "Ongoing" &&
                r.ProducerIdFilters!.Count == 1 &&
                r.ProducerIdFilters[0] == 101 &&
                r.DurationFilterMs == 1000 &&
                r.TransactionalIdPattern == "tx-.*"),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListTransactionsAsync_DurationFilterOnV0Broker_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections(listTransactionsMaxVersion: 0);

        await Assert.That(async () =>
        {
            await admin.ListTransactionsAsync(new ListTransactionsOptions { DurationFilterMs = 1000 });
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task ListTransactionsAsync_TransactionalIdPatternOnV1Broker_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections(listTransactionsMaxVersion: 1);

        await Assert.That(async () =>
        {
            await admin.ListTransactionsAsync(new ListTransactionsOptions { TransactionalIdPattern = "tx-.*" });
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task ListTransactionsAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections(includeListTransactionsApi: false);

        await Assert.That(async () =>
        {
            await admin.ListTransactionsAsync();
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task DescribeTransactionsAsync_UsesTransactionCoordinatorsAndMapsDescriptions()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                FindCoordinatorRequest request = callInfo.Arg<FindCoordinatorRequest>()!;
                int coordinatorId = request.Key == "tx-b" ? 2 : 1;

                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = coordinatorId,
                            Host = $"broker-{coordinatorId}",
                            Port = 9090 + coordinatorId,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        connections[1].SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                Arg.Any<DescribeTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeTransactionsResponse(callInfo.Arg<DescribeTransactionsRequest>()!, 101)));

        connections[2].SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                Arg.Any<DescribeTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeTransactionsResponse(callInfo.Arg<DescribeTransactionsRequest>()!, 202)));

        IReadOnlyDictionary<string, TransactionDescription> descriptions = await admin.DescribeTransactionsAsync(["tx-a", "tx-b"]);

        await Assert.That(descriptions.Keys).IsEquivalentTo(["tx-a", "tx-b"]);
        await Assert.That(descriptions["tx-a"].CoordinatorId).IsEqualTo(1);
        await Assert.That(descriptions["tx-b"].CoordinatorId).IsEqualTo(2);
        await Assert.That(descriptions["tx-a"].TransactionLastUpdateTimeMs).IsEqualTo(1700000004321);
        await Assert.That(descriptions["tx-a"].TopicPartitions).IsEquivalentTo(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)]);

        await connections[1].Received(1).SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Is<FindCoordinatorRequest>(r => r != null && r.Key == "tx-a" && r.KeyType == CoordinatorType.Transaction),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DescribeTransactionsAsync_V0Coordinator_UsesFallbackAndSurfacesUnknownLastUpdate()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(describeTransactionsMaxVersion: 0);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        connections[1].SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                Arg.Any<DescribeTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeTransactionsResponse(
                callInfo.Arg<DescribeTransactionsRequest>()!,
                producerId: 101,
                lastUpdateTimeMs: null)));

        IReadOnlyDictionary<string, TransactionDescription> descriptions = await admin.DescribeTransactionsAsync(["tx-a"]);

        await Assert.That(descriptions["tx-a"].TransactionLastUpdateTimeMs).IsNull();
        await connections[1].Received(1).SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
            Arg.Any<DescribeTransactionsRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DescribeTransactionsAsync_CoordinatorAdvertisesUnreleasedV1_NegotiatesReleasedV0()
    {
        MetadataResponse metadata = CreateMetadataResponse();
        var connections = new Dictionary<int, VersionedTransactionConnection>
        {
            [1] = new VersionedTransactionConnection(1, describeTransactionsMaxVersion: 0, metadata),
            [2] = new VersionedTransactionConnection(2, describeTransactionsMaxVersion: 1, metadata)
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult<IKafkaConnection>(connections[call.ArgAt<int>(0)]));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IKafkaConnection>(connections[1]));
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(metadata);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        IReadOnlyDictionary<string, TransactionDescription> descriptions = await admin.DescribeTransactionsAsync(["tx-a", "tx-b"]);

        await Assert.That(connections[1].DescribeTransactionsVersions).IsEquivalentTo([(short)0]);
        // Kafka 4.4.0 ships DescribeTransactions v0 only; KIP-994 v1 stays unnegotiated until a release ships it.
        await Assert.That(connections[2].DescribeTransactionsVersions).IsEquivalentTo([(short)0]);
        await Assert.That(descriptions["tx-a"].TransactionLastUpdateTimeMs).IsNull();
        await Assert.That(descriptions["tx-b"].TransactionLastUpdateTimeMs).IsNull();
    }

    [Test]
    public async Task DescribeTransactionsAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(includeDescribeTransactionsApi: false);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);

        await Assert.That(async () =>
        {
            await admin.DescribeTransactionsAsync(["tx-a"]);
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task DescribeTransactionsAsync_EmptyInput_ReturnsEmptyResult()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections();

        IReadOnlyDictionary<string, TransactionDescription> result = await admin.DescribeTransactionsAsync([]);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task DescribeTransactionsAsync_MetadataRefreshItemError_ThrowsKafkaException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        connections[1].SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                Arg.Any<DescribeTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateDescribeTransactionsResponse(
                new DescribeTransactionsRequest { TransactionalIds = ["tx-a"] },
                producerId: 101,
                errorCode: ErrorCode.BrokerNotAvailable)));

        await Assert.That(async () =>
        {
            await admin.DescribeTransactionsAsync(["tx-a"]);
        }).Throws<KafkaException>();
    }

    [Test]
    public async Task DescribeTransactionsAsync_NonRetriableItemError_ReturnsResultError()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        connections[1].SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                Arg.Any<DescribeTransactionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateDescribeTransactionsResponse(
                new DescribeTransactionsRequest { TransactionalIds = ["tx-a"] },
                producerId: 101,
                errorCode: ErrorCode.TransactionalIdAuthorizationFailed)));

        IReadOnlyDictionary<string, TransactionDescription> result = await admin.DescribeTransactionsAsync(["tx-a"]);

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.TransactionalIdAuthorizationFailed);
    }

    [Test]
    public async Task DescribeProducersAsync_GroupsPartitionsByLeaderAndMapsActiveProducers()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
                Arg.Any<DescribeProducersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeProducersResponse(callInfo.Arg<DescribeProducersRequest>()!, 101)));

        connections[2].SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
                Arg.Any<DescribeProducersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeProducersResponse(callInfo.Arg<DescribeProducersRequest>()!, 202)));

        IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> result = await admin.DescribeProducersAsync(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)]);

        await Assert.That(result[new TopicPartition("orders", 0)].ActiveProducers[0].ProducerId).IsEqualTo(101);
        await Assert.That(result[new TopicPartition("orders", 1)].ActiveProducers[0].ProducerId).IsEqualTo(202);

        await connections[1].Received(1).SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
            Arg.Is<DescribeProducersRequest>(r =>
                r != null && r.Topics.Count == 1 &&
                r.Topics[0].Name == "orders" &&
                r.Topics[0].PartitionIndexes.Count == 1 &&
                r.Topics[0].PartitionIndexes[0] == 0),
            0,
            Arg.Any<CancellationToken>());

        await connections[2].Received(1).SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
            Arg.Is<DescribeProducersRequest>(r =>
                r != null && r.Topics.Count == 1 &&
                r.Topics[0].Name == "orders" &&
                r.Topics[0].PartitionIndexes.Count == 1 &&
                r.Topics[0].PartitionIndexes[0] == 1),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DescribeProducersAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections(includeDescribeProducersApi: false);

        await Assert.That(async () =>
        {
            await admin.DescribeProducersAsync([new TopicPartition("orders", 0)]);
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task DescribeProducersAsync_EmptyInput_ReturnsEmptyResult()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections();

        IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> result = await admin.DescribeProducersAsync([]);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task DescribeProducersAsync_MetadataRefreshPartitionError_ThrowsKafkaException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        connections[1].SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
                Arg.Any<DescribeProducersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeProducersResponse(
                callInfo.Arg<DescribeProducersRequest>()!,
                producerId: 101,
                errorCode: ErrorCode.BrokerNotAvailable)));

        await Assert.That(async () =>
        {
            await admin.DescribeProducersAsync([new TopicPartition("orders", 0)]);
        }).Throws<KafkaException>();
    }

    [Test]
    public async Task DescribeProducersAsync_NonRetriablePartitionError_ReturnsResultError()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        connections[1].SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
                Arg.Any<DescribeProducersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateDescribeProducersResponse(
                callInfo.Arg<DescribeProducersRequest>()!,
                producerId: 101,
                errorCode: ErrorCode.TopicAuthorizationFailed,
                errorMessage: "denied")));

        IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> result = await admin.DescribeProducersAsync([new TopicPartition("orders", 0)]);

        await Assert.That(result[new TopicPartition("orders", 0)].ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(result[new TopicPartition("orders", 0)].ErrorMessage).IsEqualTo("denied");
        await Assert.That(result[new TopicPartition("orders", 0)].ActiveProducers).IsEmpty();
    }

    [Test]
    public async Task DescribeProducersAsync_LeaderNotAvailable_ThrowsKafkaException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections();

        await Assert.That(async () =>
        {
            await admin.DescribeProducersAsync([new TopicPartition("orders", 9)]);
        }).Throws<KafkaException>();
    }

    [Test]
    public async Task FenceProducersAsync_UsesTransactionCoordinatorsAndMapsProducerIds()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                FindCoordinatorRequest request = callInfo.Arg<FindCoordinatorRequest>()!;
                int coordinatorId = request.Key == "tx-b" ? 2 : 1;

                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = coordinatorId,
                            Host = $"broker-{coordinatorId}",
                            Port = 9090 + coordinatorId,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = 101,
                ProducerEpoch = 3
            }));

        connections[2].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = 202,
                ProducerEpoch = 4
            }));

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(
            ["tx-a", "tx-b"],
            new FenceProducersOptions { TimeoutMs = 12345 });

        await Assert.That(result["tx-a"].ProducerId).IsEqualTo(101);
        await Assert.That(result["tx-a"].ProducerEpoch).IsEqualTo((short)3);
        await Assert.That(result["tx-b"].ProducerId).IsEqualTo(202);
        await Assert.That(result["tx-b"].ProducerEpoch).IsEqualTo((short)4);

        await connections[1].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Is<InitProducerIdRequest>(r =>
                r != null && r.TransactionalId == "tx-a" &&
                r.TransactionTimeoutMs == 12345 &&
                r.ProducerId == -1 &&
                r.ProducerEpoch == -1),
            5,
            Arg.Any<CancellationToken>());

        await connections[2].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Is<InitProducerIdRequest>(r =>
                r != null && r.TransactionalId == "tx-b" &&
                r.TransactionTimeoutMs == 12345 &&
                r.ProducerId == -1 &&
                r.ProducerEpoch == -1),
            5,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FenceProducersAsync_LaterCoordinatorTransportFailure_DoesNotFenceConfirmedIdAgain()
    {
        // tx-a's fence is confirmed by coordinator 1; tx-b's coordinator then fails at the
        // transport. The retry must not send InitProducerId for tx-a again: every call bumps the
        // epoch and could fence a producer that restarted after the first fence.
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                FindCoordinatorRequest request = callInfo.Arg<FindCoordinatorRequest>()!;
                int coordinatorId = request.Key == "tx-b" ? 2 : 1;
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = coordinatorId,
                            Host = $"broker-{coordinatorId}",
                            Port = 9090 + coordinatorId,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = 101,
                ProducerEpoch = 3
            }));

        int txBAttempts = 0;
        connections[2].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref txBAttempts) == 1
                ? ValueTask.FromException<InitProducerIdResponse>(new IOException("coordinator 2 connection reset"))
                : ValueTask.FromResult(new InitProducerIdResponse
                {
                    ErrorCode = ErrorCode.None,
                    ProducerId = 202,
                    ProducerEpoch = 4
                }));

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(["tx-a", "tx-b"]);

        // The mocked connection cannot report the write start, so tx-b's lost response is an
        // unknown outcome that is reported, not sent again.
        await Assert.That(result["tx-a"].ProducerEpoch).IsEqualTo((short)3);
        await Assert.That(result["tx-b"].ErrorCode).IsEqualTo(ErrorCode.NetworkException);
        await Assert.That(result["tx-b"].ProducerEpoch).IsEqualTo((short)-1);
        await Assert.That(txBAttempts).IsEqualTo(1);
        await connections[1].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Any<InitProducerIdRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FenceProducersAsync_RequestTimedOut_ReportsUnknownOutcomeWithoutReplay()
    {
        // REQUEST_TIMED_OUT means the coordinator stopped waiting, not that it dropped the fence.
        // A replay would bump the epoch again, so the ID's outcome is reported as unknown.
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        int attempts = 0;
        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref attempts);
                return ValueTask.FromResult(new InitProducerIdResponse
                {
                    ErrorCode = ErrorCode.RequestTimedOut,
                    ProducerId = -1,
                    ProducerEpoch = -1
                });
            });

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(["tx-a"]);

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task FenceProducersAsync_LostResponse_ReportsUnknownOutcomeWithoutReplay()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        int attempts = 0;
        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref attempts);
                return ValueTask.FromException<InitProducerIdResponse>(new IOException("response lost"));
            });

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(["tx-a"]);

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.NetworkException);
        await Assert.That(result["tx-a"].ProducerId).IsEqualTo(-1L);
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task FenceProducersAsync_DeadlineAfterSomeResults_ReturnsPerIdOutcomes()
    {
        // tx-a is fenced by coordinator 1. Coordinator 2 never answers tx-b, so the deadline ends
        // the call before tx-c is sent. Throwing would discard tx-a's fence, and a caller
        // retrying the whole call would fence it again; the per-ID results are returned instead.
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[1].SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                FindCoordinatorRequest request = callInfo.Arg<FindCoordinatorRequest>()!;
                int coordinatorId = request.Key == "tx-a" ? 1 : 2;
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = coordinatorId,
                            Host = $"broker-{coordinatorId}",
                            Port = 9090 + coordinatorId,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = 101,
                ProducerEpoch = 3
            }));

        connections[2].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                Task<InitProducerIdResponse> blocked = WaitForCancellationAsync(token);
                AdminDeadline.Expire(token);
                return new ValueTask<InitProducerIdResponse>(blocked);
            });

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(
            ["tx-a", "tx-b", "tx-c"],
            new FenceProducersOptions { TimeoutMs = 30_000 });

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result["tx-a"].ProducerEpoch).IsEqualTo((short)3);
        await Assert.That(result["tx-b"].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(result["tx-b"].ProducerEpoch).IsEqualTo((short)-1);
        await Assert.That(result["tx-c"].ErrorCode).IsEqualTo(ErrorCode.OperationNotAttempted);
        await connections[2].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Any<InitProducerIdRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());

        static async Task<InitProducerIdResponse> WaitForCancellationAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Cancellation did not end the blocked fence.");
        }
    }

    [Test]
    public async Task FenceProducersAsync_ConcurrentTransactions_Retries()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        int attempts = 0;

        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempts++;
                return ValueTask.FromResult(new InitProducerIdResponse
                {
                    ErrorCode = attempts == 1 ? ErrorCode.ConcurrentTransactions : ErrorCode.None,
                    ProducerId = attempts == 1 ? -1 : 101,
                    ProducerEpoch = attempts == 1 ? (short)-1 : (short)3
                });
            });

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(["tx-a"]);

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result["tx-a"].ProducerId).IsEqualTo(101);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task FenceProducersAsync_NonRetriableItemError_ReturnsResultError()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.TransactionalIdAuthorizationFailed
            }));

        IReadOnlyDictionary<string, FenceProducersResultInfo> result = await admin.FenceProducersAsync(["tx-a"]);

        await Assert.That(result["tx-a"].ErrorCode).IsEqualTo(ErrorCode.TransactionalIdAuthorizationFailed);
    }

    [Test]
    public async Task FenceProducersAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(includeInitProducerIdApi: false);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);

        await Assert.That(async () =>
        {
            await admin.FenceProducersAsync(["tx-a"]);
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_UsesTransactionCoordinatorAndFencesProducer()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(initProducerIdMaxVersion: 6);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 2);
        connections[2].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = 202,
                ProducerEpoch = 4
            }));

        ForceTerminateTransactionResultInfo result = await admin.ForceTerminateTransactionAsync(
            "tx-force",
            new ForceTerminateTransactionOptions { TimeoutMs = 12345 });

        await Assert.That(result.TransactionalId).IsEqualTo("tx-force");
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.IsRetriable).IsFalse();
        await Assert.That(result.ProducerId).IsEqualTo(202);
        await Assert.That(result.ProducerEpoch).IsEqualTo((short)4);
        await connections[1].Received(1).SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Is<FindCoordinatorRequest>(request =>
                request != null &&
                request.Key == "tx-force" &&
                request.KeyType == CoordinatorType.Transaction),
            5,
            Arg.Any<CancellationToken>());
        await connections[2].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Is<InitProducerIdRequest>(request =>
                request != null &&
                request.TransactionalId == "tx-force" &&
                request.TransactionTimeoutMs == 12345 &&
                request.ProducerId == -1 &&
                request.ProducerEpoch == -1 &&
                !request.EnableTwoPhaseCommit &&
                !request.KeepPreparedTransaction),
            6,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_WithoutTimeout_UsesRequestTimeout()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(requestTimeoutMs: 4321);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 2);
        connections[2].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = ErrorCode.None }));

        _ = await admin.ForceTerminateTransactionAsync("tx-default-timeout");

        await connections[2].Received(1).SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
            Arg.Is<InitProducerIdRequest>(request =>
                request != null &&
                request.TransactionTimeoutMs == 4321),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_PreservesNonRetriableBrokerError()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);
        connections[1].SendAsync<InitProducerIdRequest, InitProducerIdResponse>(
                Arg.Any<InitProducerIdRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new InitProducerIdResponse
            {
                ErrorCode = ErrorCode.TransactionalIdAuthorizationFailed
            }));

        ForceTerminateTransactionResultInfo result = await admin.ForceTerminateTransactionAsync("tx-denied");

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.TransactionalIdAuthorizationFailed);
        await Assert.That(result.IsRetriable).IsFalse();
        await Assert.That(result.ProducerId).IsEqualTo(-1);
        await Assert.That(result.ProducerEpoch).IsEqualTo((short)-1);
    }

    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Test]
    public async Task ForceTerminateTransactionAsync_RejectsInvalidTransactionalId(string? transactionalId)
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections();

        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            admin.ForceTerminateTransactionAsync(transactionalId!).AsTask());
    }

    [Arguments(0)]
    [Arguments(-1)]
    [Test]
    public async Task ForceTerminateTransactionAsync_RejectsInvalidTimeout(int timeoutMs)
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections();

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            admin.ForceTerminateTransactionAsync(
                "tx-timeout",
                new ForceTerminateTransactionOptions { TimeoutMs = timeoutMs }).AsTask());
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_HonorsCancellation()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            admin.ForceTerminateTransactionAsync("tx-cancelled", cancellationToken: cancellation.Token).AsTask());

        await connections[1].DidNotReceive().SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Any<FindCoordinatorRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections(includeInitProducerIdApi: false);
        SetupTransactionCoordinatorLookup(connections[1], coordinatorId: 1);

        _ = await Assert.ThrowsAsync<BrokerVersionException>(() =>
            admin.ForceTerminateTransactionAsync("tx-unsupported").AsTask());
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_UnsupportedAdminClient_ThrowsNotSupportedException()
    {
        IAdminClient admin = Substitute.For<IAdminClient>();

        async Task Act()
        {
            await admin.ForceTerminateTransactionAsync("tx-unsupported-client");
        }

        await Assert.That(Act).Throws<NotSupportedException>();
    }

    [Test]
    public async Task AbortTransactionAsync_SendsAbortMarkerToPartitionLeader()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();

        connections[2].SendAsync<WriteTxnMarkersRequest, WriteTxnMarkersResponse>(
                Arg.Any<WriteTxnMarkersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateWriteTxnMarkersResponse(callInfo.Arg<WriteTxnMarkersRequest>()!)));

        AbortTransactionResultInfo result = await admin.AbortTransactionAsync(new AbortTransactionSpec
        {
            TopicPartition = new TopicPartition("orders", 1),
            ProducerId = 202,
            ProducerEpoch = 4,
            CoordinatorEpoch = 5
        });

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);

        await connections[2].Received(1).SendAsync<WriteTxnMarkersRequest, WriteTxnMarkersResponse>(
            Arg.Is<WriteTxnMarkersRequest>(r =>
                r != null && r.Markers.Count == 1 &&
                r.Markers[0].ProducerId == 202 &&
                r.Markers[0].ProducerEpoch == 4 &&
                !r.Markers[0].TransactionResult &&
                r.Markers[0].CoordinatorEpoch == 5 &&
                r.Markers[0].Topics.Count == 1 &&
                r.Markers[0].Topics[0].Name == "orders" &&
                r.Markers[0].Topics[0].PartitionIndexes.Count == 1 &&
                r.Markers[0].Topics[0].PartitionIndexes[0] == 1),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AbortTransactionAsync_NonRetriablePartitionError_ReturnsResultError()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> connections) = CreateAdminWithMockConnections();
        connections[1].SendAsync<WriteTxnMarkersRequest, WriteTxnMarkersResponse>(
                Arg.Any<WriteTxnMarkersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(CreateWriteTxnMarkersResponse(
                callInfo.Arg<WriteTxnMarkersRequest>()!,
                ErrorCode.InvalidProducerEpoch)));

        AbortTransactionResultInfo result = await admin.AbortTransactionAsync(new AbortTransactionSpec
        {
            TopicPartition = new TopicPartition("orders", 0),
            ProducerId = 101,
            ProducerEpoch = 3,
            CoordinatorEpoch = 5
        });

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
    }

    [Test]
    public async Task AbortTransactionAsync_WhenApiKeyMissing_ThrowsBrokerVersionException()
    {
        (AdminClient admin, IReadOnlyDictionary<int, IKafkaConnection> _) = CreateAdminWithMockConnections(includeWriteTxnMarkersApi: false);

        await Assert.That(async () =>
        {
            await admin.AbortTransactionAsync(new AbortTransactionSpec
            {
                TopicPartition = new TopicPartition("orders", 0),
                ProducerId = 101,
                ProducerEpoch = 3,
                CoordinatorEpoch = 5
            });
        }).Throws<BrokerVersionException>();
    }

    private static DescribeTransactionsResponse CreateDescribeTransactionsResponse(
        DescribeTransactionsRequest request,
        long producerId,
        ErrorCode errorCode = ErrorCode.None,
        long? lastUpdateTimeMs = 1700000004321)
    {
        return new DescribeTransactionsResponse
        {
            TransactionStates = request.TransactionalIds.Select(transactionalId => new DescribeTransactionsResponseState
            {
                ErrorCode = errorCode,
                TransactionalId = transactionalId,
                TransactionState = "Ongoing",
                TransactionTimeoutMs = 60000,
                TransactionStartTimeMs = 1700000000000,
                TransactionLastUpdateTimeMs = lastUpdateTimeMs,
                ProducerId = producerId,
                ProducerEpoch = 3,
                Topics =
                [
                    new DescribeTransactionsResponseTopic
                    {
                        Topic = "orders",
                        Partitions = [0, 1]
                    }
                ]
            }).ToList()
        };
    }

    private static DescribeProducersResponse CreateDescribeProducersResponse(
        DescribeProducersRequest request,
        long producerId,
        ErrorCode errorCode = ErrorCode.None,
        string? errorMessage = null)
    {
        return new DescribeProducersResponse
        {
            Topics = request.Topics.Select(topic => new DescribeProducersResponseTopic
            {
                Name = topic.Name,
                Partitions = topic.PartitionIndexes.Select(partition => new DescribeProducersResponsePartition
                {
                    PartitionIndex = partition,
                    ErrorCode = errorCode,
                    ErrorMessage = errorMessage,
                    ActiveProducers = CreateActiveProducers(errorCode, producerId)
                }).ToList()
            }).ToList()
        };
    }

    private static IReadOnlyList<DescribeProducersResponseProducer> CreateActiveProducers(
        ErrorCode errorCode,
        long producerId)
    {
        if (errorCode != ErrorCode.None)
        {
            return [];
        }

        return
        [
            new DescribeProducersResponseProducer
            {
                ProducerId = producerId,
                ProducerEpoch = 4,
                LastSequence = 10,
                LastTimestamp = 1700000000000,
                CoordinatorEpoch = 5,
                CurrentTxnStartOffset = 99
            }
        ];
    }

    private static WriteTxnMarkersResponse CreateWriteTxnMarkersResponse(
        WriteTxnMarkersRequest request,
        ErrorCode errorCode = ErrorCode.None)
    {
        return new WriteTxnMarkersResponse
        {
            Markers = request.Markers.Select(marker => new WriteTxnMarkersResponseMarker
            {
                ProducerId = marker.ProducerId,
                Topics = marker.Topics.Select(topic => new WriteTxnMarkersResponseTopic
                {
                    Name = topic.Name,
                    Partitions = topic.PartitionIndexes.Select(partition => new WriteTxnMarkersResponsePartition
                    {
                        PartitionIndex = partition,
                        ErrorCode = errorCode
                    }).ToList()
                }).ToList()
            }).ToList()
        };
    }

    private static (AdminClient Admin, IReadOnlyDictionary<int, IKafkaConnection> Connections) CreateAdminWithMockConnections(
        bool includeListTransactionsApi = true,
        bool includeDescribeTransactionsApi = true,
        bool includeDescribeProducersApi = true,
        bool includeInitProducerIdApi = true,
        bool includeWriteTxnMarkersApi = true,
        short listTransactionsMaxVersion = 2,
        short describeTransactionsMaxVersion = 1,
        short initProducerIdMaxVersion = 5,
        int requestTimeoutMs = 30000)
    {
        var connections = new Dictionary<int, IKafkaConnection>
        {
            [1] = CreateConnection(1),
            [2] = CreateConnection(2)
        };

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(connections[callInfo.ArgAt<int>(0)]));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connections[1]));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(CreateMetadataResponse());
        SetInstanceField(metadataManager, "_metadataApiVersion", MetadataRequest.HighestSupportedVersion);

        connections[1].SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateMetadataResponse()));

        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.Metadata, MetadataRequest.LowestSupportedVersion, MetadataRequest.HighestSupportedVersion);
        if (includeListTransactionsApi)
        {
            metadataManager.SetApiVersion(ApiKey.ListTransactions, 0, listTransactionsMaxVersion);
        }

        if (includeDescribeTransactionsApi)
        {
            metadataManager.SetApiVersion(ApiKey.DescribeTransactions, 0, describeTransactionsMaxVersion);
        }

        if (includeDescribeProducersApi)
        {
            metadataManager.SetApiVersion(ApiKey.DescribeProducers, 0, 0);
        }

        if (includeInitProducerIdApi)
        {
            metadataManager.SetApiVersion(ApiKey.InitProducerId, 2, initProducerIdMaxVersion);
        }

        if (includeWriteTxnMarkersApi)
        {
            metadataManager.SetApiVersion(ApiKey.WriteTxnMarkers, 1, 2);
        }

        var admin = new AdminClient(
            new AdminClientOptions
            {
                BootstrapServers = ["localhost:9092"],
                RequestTimeoutMs = requestTimeoutMs
            },
            pool,
            metadataManager);

        return (admin, connections);
    }

    private static void SetupTransactionCoordinatorLookup(IKafkaConnection connection, int coordinatorId)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                FindCoordinatorRequest request = callInfo.Arg<FindCoordinatorRequest>()!;

                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = coordinatorId,
                            Host = $"broker-{coordinatorId}",
                            Port = 9090 + coordinatorId,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
    }

    private static MetadataResponse CreateMetadataResponse()
    {
        return new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9091 },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9092 }
            ],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "orders",
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        },
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 1,
                            LeaderId = 2,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        }
                    ]
                }
            ]
        };
    }

    private static IKafkaConnection CreateConnection(int brokerId)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(brokerId);
        connection.Host.Returns($"broker-{brokerId}");
        connection.Port.Returns(9090 + brokerId);
        connection.IsConnected.Returns(true);
        return connection;
    }

    private sealed class VersionedTransactionConnection(
        int brokerId,
        short describeTransactionsMaxVersion,
        MetadataResponse metadata) : IKafkaConnection, IKafkaCapabilityProvider
    {
        public int BrokerId => brokerId;
        public string Host => $"broker-{brokerId}";
        public int Port => 9090 + brokerId;
        public bool IsConnected => true;
        public KafkaConnectionCapabilities Capabilities
        {
            get;
        } =
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(ApiKey.Metadata, 9, MetadataRequest.HighestSupportedVersion),
                    new ApiVersion(ApiKey.FindCoordinator, 4, 5),
                    new ApiVersion(ApiKey.DescribeTransactions, 0, describeTransactionsMaxVersion)
                ]
            });
        internal List<short> DescribeTransactionsVersions
        {
            get;
        } = [];

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            IKafkaResponse response = request switch
            {
                MetadataRequest => metadata,
                FindCoordinatorRequest findCoordinator => CreateFindCoordinatorResponse(findCoordinator),
                DescribeTransactionsRequest describeTransactions => CreateDescribeResponse(
                    describeTransactions,
                    apiVersion),
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };
            return ValueTask.FromResult((TResponse)response);
        }

        private static FindCoordinatorResponse CreateFindCoordinatorResponse(FindCoordinatorRequest request)
        {
            int coordinatorId = request.Key == "tx-b" ? 2 : 1;
            return new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = request.Key,
                        NodeId = coordinatorId,
                        Host = $"broker-{coordinatorId}",
                        Port = 9090 + coordinatorId,
                        ErrorCode = ErrorCode.None
                    }
                ]
            };
        }

        private DescribeTransactionsResponse CreateDescribeResponse(
            DescribeTransactionsRequest request,
            short apiVersion)
        {
            DescribeTransactionsVersions.Add(apiVersion);
            return CreateDescribeTransactionsResponse(
                request,
                producerId: 100 + brokerId,
                lastUpdateTimeMs: apiVersion >= 1 ? 1700000004321 : null);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
    }

    private static void SetInstanceField<T>(object target, string name, T value)
    {
        const BindingFlags InstanceFieldFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? field = target.GetType().GetField(name, InstanceFieldFlags);
        field!.SetValue(target, value);
    }
}
