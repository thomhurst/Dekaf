using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed partial class AdminClientRemoveMembersTests
{
    private const string GroupId = "orders";

    [Test]
    public async Task RemoveMembers_RejectsEmptyMemberCollection()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);

        await using (admin)
        {
            await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(GroupId, []))
                .Throws<ArgumentException>()
                .WithMessageContaining("At least one static member");
        }
    }

    [Test]
    public async Task RemoveMembers_RejectsDuplicateGroupInstanceIds()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);

        await using (admin)
        {
            await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(
                    GroupId,
                    [
                        new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" },
                        new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" }
                    ]))
                .Throws<ArgumentException>()
                .WithMessageContaining("must be unique");
        }
    }

    [Test]
    public async Task RemoveMembers_ValidatesEveryMemberBeforeCheckingDuplicates()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);
        await using (admin)
        {
            await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(GroupId,
                [
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" },
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" },
                    null!
                ]))
                .Throws<ArgumentNullException>();
        }
    }

    [Test]
    public async Task RemoveMembers_PreservesOrdinalIdentityAndUnexpectedResponseFallback()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 4);
        SetupCoordinator(connection);
        connection.SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
                Arg.Any<LeaveGroupRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new LeaveGroupResponse
            {
                ErrorCode = ErrorCode.None,
                Members =
                [
                    new LeaveGroupResponseMember { MemberId = "unexpected", GroupInstanceId = null },
                    new LeaveGroupResponseMember { MemberId = "first", GroupInstanceId = null },
                    new LeaveGroupResponseMember { MemberId = "second", GroupInstanceId = null }
                ]
            }));

        await using (admin)
        {
            RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(GroupId,
                [
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" },
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "WORKER-A" }
                ], new RemoveMembersFromConsumerGroupOptions { Reason = "not supported in v4" });
            await Assert.That(result.Members[0].GroupInstanceId).IsEqualTo("worker-a");
            await Assert.That(result.Members[0].MemberId).IsEqualTo("unexpected");
            await Assert.That(result.Members[1].GroupInstanceId).IsEqualTo("WORKER-A");
            await Assert.That(result.Members[1].MemberId).IsEqualTo("first");
            await Assert.That(result.Members[2].GroupInstanceId).IsEqualTo(string.Empty);
            await Assert.That(result.Members[2].MemberId).IsEqualTo("second");
        }

        await connection.Received(1).SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
            Arg.Is<LeaveGroupRequest>(request => request.Members.Count == 2
                && request.Members[0].GroupInstanceId == "worker-a"
                && request.Members[1].GroupInstanceId == "WORKER-A"
                && request.Members[0].Reason == null && request.Members[1].Reason == null),
            4, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RemoveMembers_SendsMultipleStaticMembersAndReturnsPartialFailure()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);
        SetupCoordinator(connection);
        connection.SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
                Arg.Any<LeaveGroupRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new LeaveGroupResponse
            {
                ErrorCode = ErrorCode.None,
                Members =
                [
                    new LeaveGroupResponseMember
                    {
                        MemberId = "",
                        GroupInstanceId = "worker-a",
                        ErrorCode = ErrorCode.None
                    },
                    new LeaveGroupResponseMember
                    {
                        MemberId = "",
                        GroupInstanceId = null,
                        ErrorCode = ErrorCode.UnknownMemberId
                    }
                ]
            }));

        await using (admin)
        {
            RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(
                GroupId,
                [
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" },
                    new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-b" }
                ],
                new RemoveMembersFromConsumerGroupOptions { Reason = "stale deployment" });

            await Assert.That(result.Succeeded).IsFalse();
            await Assert.That(result.Members[0].Succeeded).IsTrue();
            await Assert.That(result.Members[1].GroupInstanceId).IsEqualTo("worker-b");
            await Assert.That(result.Members[1].ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        }

        await connection.Received(1).SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
            Arg.Is<LeaveGroupRequest>(request =>
                request != null &&
                request.GroupId == GroupId &&
                request.Members.Count == 2 &&
                request.Members.All(member => member.Reason == "stale deployment")),
            5,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RemoveMembers_NotCoordinator_RediscoversAndRetries()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);
        int coordinatorAttempt = 0;
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CoordinatorResponse(++coordinatorAttempt)));
        connection.SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
                Arg.Any<LeaveGroupRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new LeaveGroupResponse
                {
                    ErrorCode = ErrorCode.NotCoordinator,
                    Members = []
                }),
                ValueTask.FromResult(new LeaveGroupResponse
                {
                    ErrorCode = ErrorCode.None,
                    Members =
                    [
                        new LeaveGroupResponseMember
                        {
                            MemberId = "",
                            GroupInstanceId = "worker-a",
                            ErrorCode = ErrorCode.None
                        }
                    ]
                }));

        await using (admin)
        {
            RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(
                GroupId,
                [new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" }]);
            await Assert.That(result.Succeeded).IsTrue();
        }

        await connection.Received(2).SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Any<FindCoordinatorRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await connection.Received(2).SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
            Arg.Any<LeaveGroupRequest>(),
            5,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RemoveMembers_GroupAuthorizationFailureIncludesGroupId()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);
        SetupCoordinator(connection);
        connection.SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
                Arg.Any<LeaveGroupRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new LeaveGroupResponse
            {
                ErrorCode = ErrorCode.GroupAuthorizationFailed,
                Members = []
            }));

        await using (admin)
        {
            GroupException? exception = await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(
                    GroupId,
                    [new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" }]))
                .Throws<GroupException>();

            await Assert.That(exception!.GroupId).IsEqualTo(GroupId);
            await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        }
    }

    [Test]
    public async Task RemoveMembers_PreV3BrokerThrowsUsefulVersionError()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(leaveGroupMinVersion: 0, leaveGroupMaxVersion: 2);
        SetupCoordinator(connection);

        await using (admin)
        {
            await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(
                    GroupId,
                    [new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" }]))
                .Throws<BrokerVersionException>();
        }

        await connection.DidNotReceive().SendAsync<LeaveGroupRequest, LeaveGroupResponse>(
            Arg.Any<LeaveGroupRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RemoveMembers_HonorsCancellation()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin(leaveGroupMinVersion: 3, leaveGroupMaxVersion: 5);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await using (admin)
        {
            await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(
                    GroupId,
                    [new ConsumerGroupMemberToRemove { GroupInstanceId = "worker-a" }],
                    cancellationToken: cancellation.Token))
                .Throws<OperationCanceledException>();
        }
    }

    private static void SetupCoordinator(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CoordinatorResponse(1)));
    }

    private static FindCoordinatorResponse CoordinatorResponse(int nodeId)
    {
        return new()
        {
            Coordinators =
            [
                new Coordinator
                {
                    Key = GroupId,
                    NodeId = nodeId,
                    Host = "localhost",
                    Port = 9091 + nodeId,
                    ErrorCode = ErrorCode.None
                }
            ]
        };
    }

    private static (AdminClient Admin, IKafkaConnection Connection) CreateAdmin(
        short leaveGroupMinVersion,
        short leaveGroupMaxVersion, bool modern = false)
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
        MetadataResponse metadata = CreateMetadata();
        metadataManager.Metadata.Update(metadata);
        metadataManager.SetApiVersion(ApiKey.Metadata, 9, 13);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.DescribeGroups, 5, 6);
        if (modern)
        {
            metadataManager.SetApiVersion(ApiKey.ConsumerGroupDescribe, 0, 1);
        }

        metadataManager.SetApiVersion(ApiKey.LeaveGroup, leaveGroupMinVersion, leaveGroupMaxVersion);

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(metadata));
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
                    new ApiVersion(ApiKey.FindCoordinator, 4, 5),
                    new ApiVersion(ApiKey.DescribeGroups, 5, 6),
                    .. (modern ? new[] { new ApiVersion(ApiKey.ConsumerGroupDescribe, 0, 1) } : []),
                    new ApiVersion(ApiKey.LeaveGroup, leaveGroupMinVersion, leaveGroupMaxVersion)
                ]
            }));

        return (
            new AdminClient(new AdminClientOptions { BootstrapServers = ["localhost:9092"] }, pool, metadataManager),
            connection);
    }

    private static MetadataResponse CreateMetadata()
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
            ControllerId = 1,
            Topics = []
        };
    }
}
