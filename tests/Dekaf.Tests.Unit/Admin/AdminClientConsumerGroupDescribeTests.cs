using System.Net.Sockets;
using Dekaf.Admin;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientConsumerGroupDescribeTests
{
    [Test]
    public async Task DescribeConsumerGroupsAsync_FindCoordinatorTransportFailureTriesNextBroker()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(2);
        connection.Host.Returns("broker-2");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Is(1), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(
                new SocketException((int)SocketError.ConnectionRefused)));
        pool.GetConnectionAsync(Arg.Is(2), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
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
                        Key = "consumer-group",
                        NodeId = 2,
                        Host = "broker-2",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
        connection.SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
                Arg.Any<ConsumerGroupDescribeRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ConsumerGroupDescribeResponse
            {
                Groups =
                [
                    new ConsumerGroupDescribeGroup
                    {
                        ErrorCode = ErrorCode.None,
                        GroupId = "consumer-group",
                        GroupState = "Stable",
                        GroupEpoch = 1,
                        AssignmentEpoch = 1,
                        AssignorName = "uniform",
                        Members = []
                    }
                ]
            }));
        var metadataManager = new MetadataManager(pool, ["broker-1:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9092 },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9092 }
            ],
            ClusterId = "test-cluster",
            ControllerId = 2,
            Topics = []
        });
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupDescribe, 0, 1);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["broker-1:9092"] },
            pool,
            metadataManager);

        IReadOnlyDictionary<string, GroupDescription> descriptions = await admin.DescribeConsumerGroupsAsync(["consumer-group"]);

        await Assert.That(descriptions["consumer-group"].CoordinatorId).IsEqualTo(2);
        await pool.Received().GetConnectionAsync(Arg.Is(2), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DescribeConsumerGroupsAsync_FallsBackPerGroupWhenApi69ReportsClassicGroup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection();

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
                            NodeId = 1,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });

        connection.SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
                Arg.Any<ConsumerGroupDescribeRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ConsumerGroupDescribeRequest request = callInfo.Arg<ConsumerGroupDescribeRequest>()!;
                return ValueTask.FromResult(new ConsumerGroupDescribeResponse
                {
                    Groups = request.GroupIds.Select(groupId => groupId == "classic-group"
                        ? new ConsumerGroupDescribeGroup
                        {
                            ErrorCode = ErrorCode.GroupIdNotFound,
                            ErrorMessage = "Group is not a consumer protocol group.",
                            GroupId = groupId,
                            GroupState = "",
                            GroupEpoch = -1,
                            AssignmentEpoch = -1,
                            AssignorName = "",
                            Members = []
                        }
                        : new ConsumerGroupDescribeGroup
                        {
                            ErrorCode = ErrorCode.None,
                            GroupId = groupId,
                            GroupState = "Stable",
                            GroupEpoch = 3,
                            AssignmentEpoch = 4,
                            AssignorName = "range",
                            AuthorizedOperations = 123,
                            Members = []
                        }).ToList()
                });
            });

        connection.SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
                Arg.Any<DescribeGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                DescribeGroupsRequest request = callInfo.Arg<DescribeGroupsRequest>()!;
                return ValueTask.FromResult(new DescribeGroupsResponse
                {
                    Groups = request.Groups.Select(groupId => new DescribeGroupsResponseGroup
                    {
                        ErrorCode = ErrorCode.None,
                        GroupId = groupId,
                        GroupState = "Stable",
                        ProtocolType = "consumer",
                        ProtocolData = "cooperative-sticky",
                        AuthorizedOperations = 456,
                        Members = []
                    }).ToList()
                });
            });

        IReadOnlyDictionary<string, GroupDescription> descriptions = await admin.DescribeConsumerGroupsAsync(["consumer-group", "classic-group"]);

        await Assert.That(descriptions).ContainsKey("consumer-group");
        await Assert.That(descriptions).ContainsKey("classic-group");
        await Assert.That(descriptions["consumer-group"].GroupEpoch).IsEqualTo(3);
        await Assert.That(descriptions["consumer-group"].AssignorName).IsEqualTo("range");
        await Assert.That(descriptions["classic-group"].GroupEpoch).IsNull();
        await Assert.That(descriptions["classic-group"].ProtocolData).IsEqualTo("cooperative-sticky");

        await connection.Received(1).SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
            Arg.Is<DescribeGroupsRequest>(r => r != null && r.Groups.Count == 1 && r.Groups[0] == "classic-group"),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false, (short)0, (short)0)]
    [Arguments(true, (short)0, (short)0)]
    [Arguments(true, (short)-1, (short)0)]
    [Arguments(true, (short)-2, (short)0)]
    [Arguments(true, short.MinValue, (short)0)]
    [Arguments(true, (short)0, (short)-1)]
    [Arguments(true, (short)0, (short)-2)]
    [Arguments(true, (short)0, short.MinValue)]
    [Arguments(true, (short)0, (short)1)]
    [Arguments(true, (short)0, short.MaxValue)]
    public async Task ClassicFallback_RequiresCompleteAssignmentFields(bool complete, short topicLength, short version)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection();
        await using AdminClient disposal = admin;
        byte[] assignment = AdminClientClassicGroupDescriptionTests.AssignmentBytes(version);
        if (topicLength < 0)
        {
            assignment = AdminClientClassicGroupDescriptionTests.NegativeTopicNameAssignmentBytes(topicLength);
        }

        if (!complete)
        {
            assignment = assignment[..^4];
        }

        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators = [new Coordinator { Key = "classic-group", NodeId = 1, Host = "localhost", Port = 9092 }]
            }));
        connection.SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
                Arg.Any<ConsumerGroupDescribeRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ConsumerGroupDescribeResponse
            {
                Groups = [new ConsumerGroupDescribeGroup
                {
                    GroupId = "classic-group",
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    GroupState = "",
                    GroupEpoch = -1,
                    AssignmentEpoch = -1,
                    AssignorName = "",
                    Members = []
                }]
            }));
        connection.SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
                Arg.Any<DescribeGroupsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DescribeGroupsResponse
            {
                Groups = [new DescribeGroupsResponseGroup
                {
                    GroupId = "classic-group",
                    GroupState = "Stable",
                    ProtocolType = "consumer",
                    Members = [new DescribeGroupsResponseMember { MemberId = "member", MemberAssignment = assignment }]
                }]
            }));

        GroupDescription description = (await admin.DescribeConsumerGroupsAsync(["classic-group"]))["classic-group"];
        MemberDescription member = description.Members.Single();
        if (complete && topicLength >= 0 && version >= 0)
        {
            await Assert.That(member.Assignment!).IsEquivalentTo([new TopicPartition("topic", 2)]);
        }
        else
        {
            await Assert.That(member.Assignment).IsNull();
        }

        await connection.Received(1).SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
            Arg.Any<ConsumerGroupDescribeRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
        await connection.Received(1).SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
            Arg.Any<DescribeGroupsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    private static (AdminClient Admin, IKafkaConnection Connection) CreateAdminWithMockConnection()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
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
            ControllerId = 1,
            Topics = []
        });
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupDescribe, 0, 1);
        metadataManager.SetApiVersion(ApiKey.DescribeGroups, 5, 5);

        var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        return (admin, connection);
    }
}
