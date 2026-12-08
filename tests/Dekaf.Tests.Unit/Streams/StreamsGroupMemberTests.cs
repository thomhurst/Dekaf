using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Streams;
using Microsoft.Extensions.Logging;
using NSubstitute;
using StreamsGroupGlobalStore = Dekaf.Admin.StreamsGroupGlobalStore;
using StreamsGroupTopologyDescription = Dekaf.Admin.StreamsGroupTopologyDescription;
using StreamsGroupTopologyDescriptionSubtopology = Dekaf.Admin.StreamsGroupTopologyDescriptionSubtopology;
using StreamsGroupTopologyNode = Dekaf.Admin.StreamsGroupTopologyNode;
using StreamsGroupTopologyNodeType = Dekaf.Admin.StreamsGroupTopologyNodeType;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsGroupMemberTests
{
    [Test]
    public async Task JoinAsync_ReconcilesAllTaskRolesAndEpochs()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 7,
            HeartbeatIntervalMs = 60_000,
            AcceptableRecoveryLag = 10_000,
            TaskOffsetIntervalMs = 5_000,
            EndpointInformationEpoch = 4,
            ActiveTasks = [TaskIds("active", 1, 2)],
            StandbyTasks = [TaskIds("standby", 3)],
            WarmupTasks = [TaskIds("warmup", 4)],
            Status = [new StreamsGroupHeartbeatStatus { StatusCode = 1, StatusDetail = "ready" }]
        });
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 3));

        StreamsGroupHeartbeatRequest request = connection.HeartbeatRequests[0];
        await Assert.That(request.MemberEpoch).IsEqualTo(0);
        await Assert.That(request.Topology!.Epoch).IsEqualTo(3);
        await Assert.That(request.ActiveTasks).IsEmpty();
        await Assert.That(request.StandbyTasks).IsEmpty();
        await Assert.That(request.WarmupTasks).IsEmpty();
        await Assert.That(result.MemberEpoch).IsEqualTo(7);
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(7);
        await Assert.That(fixture.Member.Snapshot.Assignment.ActiveTasks[0].SubtopologyId)
            .IsEqualTo("active");
        await Assert.That(fixture.Member.Snapshot.Assignment.StandbyTasks[0].SubtopologyId)
            .IsEqualTo("standby");
        await Assert.That(fixture.Member.Snapshot.Assignment.WarmupTasks[0].SubtopologyId)
            .IsEqualTo("warmup");
        await Assert.That(fixture.Member.Snapshot.EndpointInformationEpoch).IsEqualTo(4);
    }

    [Test]
    public async Task JoinAsync_Kafka44Broker_NegotiatesV1AndExposesInt64LagAndMissingClientTags()
    {
        const long Lag = int.MaxValue + 10L;
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 1,
            HeartbeatIntervalMs = 60_000,
            AcceptableRecoveryLag = Lag,
            Status = [new StreamsGroupHeartbeatStatus { StatusCode = 6, StatusDetail = "zone missing" }]
        });
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatApiVersions).IsEquivalentTo([(short)1]);
        await Assert.That(result.AcceptableRecoveryLagOffsets).IsEqualTo(Lag);
        await Assert.That(fixture.Member.Snapshot.AcceptableRecoveryLagOffsets).IsEqualTo(Lag);
#pragma warning disable CS0618 // The obsolete int32 view saturates instead of overflowing.
        await Assert.That(result.AcceptableRecoveryLag).IsEqualTo(int.MaxValue);
#pragma warning restore CS0618
        await Assert.That(result.Status![0].Code).IsEqualTo(StreamsGroupStatusCode.MissingClientTags);
        await Assert.That(fixture.Member.Snapshot.Status[0].Code)
            .IsEqualTo(StreamsGroupStatusCode.MissingClientTags);
    }

    [Test]
    public async Task JoinAsync_V0OnlyBroker_FallsBackToHeartbeatV0()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 1,
            HeartbeatIntervalMs = 60_000,
            AcceptableRecoveryLag = 10_000
        });
        await using Fixture fixture = CreateFixture(connection, brokerHeartbeatMaxVersion: 0);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatApiVersions).IsEquivalentTo([(short)0]);
        await Assert.That(result.AcceptableRecoveryLagOffsets).IsEqualTo(10_000L);
    }

    [Test]
    public async Task UpdateAsync_SendsAssignmentAcknowledgementAndOnlyChangedMetadata()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("topology", 0)]));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 2,
            ActiveTasks =
            [
                new StreamsGroupTaskSet { SubtopologyId = "topology", Partitions = [0] }
            ],
            ClientTags = [new StreamsGroupKeyValue { Key = "zone", Value = "a" }]
        });

        StreamsGroupHeartbeatRequest request = connection.HeartbeatRequests[1];
        await Assert.That(request.MemberEpoch).IsEqualTo(1);
        await Assert.That(request.Topology).IsNull();
        await Assert.That(request.ProcessId).IsNull();
        await Assert.That(request.ClientTags).Count().IsEqualTo(1);
        await Assert.That(request.ActiveTasks![0].Partitions).IsEquivalentTo([0]);
        await Assert.That(request.StandbyTasks).IsNull();
        await Assert.That(request.WarmupTasks).IsNull();
    }

    [Test]
    public async Task UpdateAsync_WhenMemberFenced_RejoinsWithCompleteState()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("topology", 0)]));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            ErrorMessage = "lost response",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 5));

        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 6,
            ProcessId = "process-2",
            ActiveTasks =
            [
                new StreamsGroupTaskSet { SubtopologyId = "topology", Partitions = [0] }
            ]
        });

        StreamsGroupHeartbeatRequest rejoin = connection.HeartbeatRequests[2];
        await Assert.That(rejoin.MemberEpoch).IsEqualTo(0);
        await Assert.That(rejoin.Topology!.Epoch).IsEqualTo(5);
        await Assert.That(rejoin.ProcessId).IsEqualTo("process-2");
        await Assert.That(rejoin.ActiveTasks).IsEmpty();
        await Assert.That(rejoin.StandbyTasks).IsEmpty();
        await Assert.That(rejoin.WarmupTasks).IsEmpty();
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.Assignment.ActiveTasks).IsEmpty();
        await Assert.That(fixture.Member.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(fixture.Member.Snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task Snapshot_MembershipGenerationIncreasesWhenTheMemberIsFenced()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("topology", 0)]));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            ErrorMessage = "fenced",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 5));
        int joined = fixture.Member.Snapshot.MembershipGeneration;

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate());

        // The member is joined again with a valid epoch; only the generation says its tasks were lost.
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.MembershipGeneration).IsEqualTo(joined + 1);
    }

    [Test]
    public async Task CommitOffsetsAsync_SendsTheMemberIdentityAndGroupsPartitionsByTopic()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 7));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0));

        await fixture.Member.CommitOffsetsAsync(
        [
            new TopicPartitionOffset("orders", 0, 10),
            new TopicPartitionOffset("orders", 1, 20) { Metadata = "note" },
            new TopicPartitionOffset("payments", 0, 30, leaderEpoch: 4)
        ]);

        OffsetCommitRequest request = connection.OffsetCommitRequests.Single();
        await Assert.That(request.GroupId).IsEqualTo(fixture.Member.GroupId);
        await Assert.That(request.MemberId).IsEqualTo(fixture.Member.Snapshot.MemberId);
        await Assert.That(request.GenerationIdOrMemberEpoch).IsEqualTo(7);
        await Assert.That(request.Topics.Select(static topic => topic.Name)).IsEquivalentTo(["orders", "payments"]);
        IReadOnlyList<OffsetCommitRequestPartition> orders = request.Topics.Single(static topic => topic.Name == "orders").Partitions;
        await Assert.That(orders.Select(static p => (p.PartitionIndex, p.CommittedOffset, p.CommittedMetadata)))
            .IsEquivalentTo([(0, 10L, (string?)null), (1, 20L, "note")]);
        await Assert.That(request.Topics.Single(static topic => topic.Name == "payments").Partitions.Single().CommittedLeaderEpoch)
            .IsEqualTo(4);

        // Name-addressed versions only: the member does not resolve topic ids.
        await Assert.That(connection.OffsetCommitApiVersions.Single()).IsLessThan(OffsetCommitRequest.TopicIdVersion);

        await fixture.Member.CommitOffsetsAsync([]);
        await Assert.That(connection.OffsetCommitRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CommitOffsetsAsync_RetriesACoordinatorMoveAndRejectsAStaleEpoch()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 3));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0));
        int lookups = connection.FindCoordinatorRequestCount;

        connection.EnqueueOffsetCommitError(ErrorCode.NotCoordinator);
        await fixture.Member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 10)]);
        await Assert.That(connection.OffsetCommitRequests.Count).IsEqualTo(2);
        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(lookups + 1);

        // A stale epoch means the assignment changed, so the offsets must not be retried.
        connection.EnqueueOffsetCommitError(ErrorCode.StaleMemberEpoch);
        GroupException? stale = await Assert.That(async () =>
                await fixture.Member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 11)]))
            .Throws<GroupException>();
        await Assert.That(stale!.ErrorCode).IsEqualTo(ErrorCode.StaleMemberEpoch);
        await Assert.That(connection.OffsetCommitRequests.Count).IsEqualTo(3);
    }

    [Test]
    public async Task CommitOffsetsAsync_AfterTheMembershipWasLost_SendsNothing()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("topology", 0)]));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            ErrorMessage = "fenced",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 5));
        int ownedUnder = fixture.Member.Snapshot.MembershipGeneration;

        // Fenced, then rejoined by itself: joined again, with an epoch the coordinator would accept.
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate());
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();

        GroupException? lost = await Assert.That(async () => await fixture.Member.CommitOffsetsAsync(
                [new TopicPartitionOffset("orders", 0, 10)], ownedUnder))
            .Throws<GroupException>();
        await Assert.That(lost!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(connection.OffsetCommitRequests).IsEmpty();

        // Offsets consumed under the new membership commit with it.
        await fixture.Member.CommitOffsetsAsync(
            [new TopicPartitionOffset("orders", 0, 10)], fixture.Member.Snapshot.MembershipGeneration);
        await Assert.That(connection.OffsetCommitRequests.Single().GenerationIdOrMemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task CommitOffsetsAsync_BeforeJoining_Throws()
    {
        var connection = new ScriptedConnection();
        await using Fixture fixture = CreateFixture(connection);

        GroupException? notJoined = await Assert.That(async () =>
                await fixture.Member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 10)]))
            .Throws<GroupException>();
        await Assert.That(notJoined!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(connection.OffsetCommitRequests).IsEmpty();
    }

    [Test]
    public async Task UpdateAsync_WhenStaticMemberFenced_RejoinsWithEpochZero()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" });

        StreamsGroupHeartbeatRequest rejoin = connection.HeartbeatRequests[2];
        await Assert.That(rejoin.MemberEpoch).IsEqualTo(0);
        await Assert.That(rejoin.MemberId).IsEqualTo("member-1");
        await Assert.That(rejoin.InstanceId).IsEqualTo("instance-1");
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    public async Task BackgroundHeartbeat_WhenStaticMemberFenced_RejoinsWithEpochZero()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);

        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        StreamsGroupHeartbeatRequest rejoin = connection.HeartbeatRequests[2];
        await Assert.That(rejoin.MemberEpoch).IsEqualTo(0);
        await Assert.That(rejoin.InstanceId).IsEqualTo("instance-1");
        await Assert.That(rejoin.Topology).IsNotNull();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    [Arguments(null)]
    [Arguments("instance-1")]
    public async Task JoinAsync_SuccessWithoutPositiveEpochFails(string? instanceId)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: -2));
        await using Fixture fixture = CreateFixture(connection, instanceId);

        await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.JoinAsync(CreateInitialUpdate()));

        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(0);
    }

    [Test]
    public async Task BackgroundHeartbeat_FencedRecoveryWithoutPositiveEpochSurfacesFailure()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: -2));
        connection.EnqueueHeartbeat(Success(epoch: 3));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);

        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
        await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" }));

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatRequests[3].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(3);
    }

    [Test]
    public async Task UpdateAsync_StaticTopologyChangeRejoinsWithEpochZero()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(CreateInitialUpdate(topologyEpoch: 2));

        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(0);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    public async Task UpdateAsync_FencedOnFinalOrdinaryAttemptStillSendsRecoveryJoin()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        for (int attempt = 0; attempt < 4; attempt++)
        {
            connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.CoordinatorNotAvailable,
                MemberId = "member-1"
            });
        }

        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "process-2"
        });

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(7);
        await Assert.That(connection.HeartbeatRequests[6].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task ReportTaskOffsetsAsync_SendsCurrentAndEndOffsets()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
        {
            TaskOffsets =
            [
                new StreamsGroupTaskOffset { SubtopologyId = "0", Partition = 1, Offset = 42 }
            ],
            TaskEndOffsets =
            [
                new StreamsGroupTaskOffset { SubtopologyId = "0", Partition = 1, Offset = 50 }
            ]
        });

        StreamsGroupHeartbeatRequest request = connection.HeartbeatRequests[1];
        await Assert.That(request.TaskOffsets![0].Offset).IsEqualTo(42);
        await Assert.That(request.TaskEndOffsets![0].Offset).IsEqualTo(50);
    }

    [Test]
    public async Task UpdateAsync_NotCoordinatorRediscoversAndRetriesCompleteMetadata()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.NotCoordinator,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 1,
            ProcessId = "process-2"
        });

        StreamsGroupHeartbeatRequest retry = connection.HeartbeatRequests[2];
        await Assert.That(retry.ProcessId).IsEqualTo("process-2");
        await Assert.That(retry.ClientTags).IsNotNull();
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task JoinAsync_CoordinatorErrorAfterRebalanceTimeoutPreservesBrokerResponse()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(CoordinatorError(ErrorCode.CoordinatorLoadInProgress));
        connection.EnqueueHeartbeat(async () =>
        {
            // Longer than the rebalance timeout, which starts at the first coordinator error.
            await Task.Delay(400);
            return new StreamsGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.NotCoordinator,
                ErrorMessage = "final coordinator response",
                MemberId = "member-1"
            };
        });
        await using Fixture fixture = CreateFixture(connection, rebalanceTimeout: TimeSpan.FromMilliseconds(200));

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(
            async () => await fixture.Member.JoinAsync(CreateInitialUpdate()));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(exception.Message).Contains("final coordinator response");
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Arguments(ErrorCode.NotCoordinator)]
    [Arguments(ErrorCode.CoordinatorNotAvailable)]
    [Arguments(ErrorCode.CoordinatorLoadInProgress)]
    [Test]
    public async Task JoinAsync_CoordinatorNotReadyForLongerThanTheAttemptLimit_Joins(ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        for (int attempt = 0; attempt < 12; attempt++)
        {
            connection.EnqueueHeartbeat(CoordinatorError(errorCode));
        }

        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(result.MemberEpoch).IsEqualTo(1);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(13);
        // The other two errors look the coordinator up again.
        await Assert.That(connection.FindCoordinatorRequestCount)
            .IsEqualTo(errorCode == ErrorCode.CoordinatorLoadInProgress ? 1 : 13);
    }

    [Test]
    public async Task JoinAsync_CoordinatorLookupNotReadyForLongerThanTheAttemptLimit_Joins()
    {
        var connection = new ScriptedConnection();
        for (int attempt = 0; attempt < 12; attempt++)
        {
            connection.EnqueueFindCoordinator(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "streams-group",
                        NodeId = -1,
                        Host = "",
                        Port = -1,
                        ErrorCode = ErrorCode.CoordinatorNotAvailable
                    }
                ]
            });
        }

        connection.EnqueueFindCoordinator(ScriptedConnection.SuccessfulCoordinator());
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(result.MemberEpoch).IsEqualTo(1);
        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(13);
    }

    [Test]
    public async Task CloseAsync_CoordinatorNotReady_StopsAtTheAttemptLimit()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        for (int attempt = 0; attempt < 6; attempt++)
        {
            connection.EnqueueHeartbeat(CoordinatorError(ErrorCode.NotCoordinator));
        }

        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(
            async () => await fixture.Member.CloseAsync());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(6);
    }

    [Test]
    public async Task JoinAsync_WhenCoordinatorDiscoveryTransportFails_RetriesDiscovery()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueFindCoordinator(Task.FromException<FindCoordinatorResponse>(
            new IOException("transient discovery failure")));
        connection.EnqueueFindCoordinator(ScriptedConnection.SuccessfulCoordinator());
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(2);
        await Assert.That(result.MemberEpoch).IsEqualTo(1);
    }

    [Arguments(ErrorCode.StreamsInvalidTopology)]
    [Arguments(ErrorCode.StreamsInvalidTopologyEpoch)]
    [Arguments(ErrorCode.StreamsTopologyFenced)]
    [Test]
    public async Task JoinAsync_TopologyErrorPreservesKafkaErrorCode(ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = errorCode,
            ErrorMessage = "topology rejected",
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(
            async () => await fixture.Member.JoinAsync(CreateInitialUpdate()));

        await Assert.That(exception!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
    }

    [Test]
    public async Task JoinAsync_UnsupportedVersionExplainsBrokerFeatureGate()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.UnsupportedVersion,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection);

        BrokerVersionException? exception = await Assert.ThrowsAsync<BrokerVersionException>(
            async () => await fixture.Member.JoinAsync(CreateInitialUpdate()));

        await Assert.That(exception!.Message).Contains("streams.version >= 1");
        await Assert.That(exception.Message).Contains("group.coordinator.rebalance.protocols");
    }

    [Test]
    public async Task JoinAsync_StaticMemberRetriesUnreleasedInstanceId()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.UnreleasedInstanceId,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(result.MemberEpoch).IsEqualTo(1);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Arguments(null, StreamsGroupMembershipOperation.Default, -1, false)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.Default, -2, true)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, -1, false)]
    [Test]
    public async Task CloseAsync_UsesMembershipSpecificTerminalEpoch(
        string? instanceId,
        StreamsGroupMembershipOperation operation,
        int expectedEpoch,
        bool expectedJoined)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: expectedEpoch));
        await using Fixture fixture = CreateFixture(connection, instanceId);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = operation
        });

        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(expectedEpoch);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsEqualTo(expectedJoined);
        await Assert.That(fixture.Member.Snapshot.MemberId)
            .IsEqualTo(expectedJoined ? "member-1" : null);
        await Assert.That(fixture.Member.Snapshot.MemberEpoch)
            .IsEqualTo(expectedJoined ? 1 : 0);
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task CloseAsync_RetryPreservesTerminalEpoch(bool transportFailure)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        if (transportFailure)
        {
            connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
                new IOException("connection lost")));
        }
        else
        {
            connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.NotCoordinator,
                MemberId = "member-1"
            });
        }

        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync();

        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(-1);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(-1);
    }

    [Arguments(null, StreamsGroupMembershipOperation.Default, -1)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.Default, -2)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, -1)]
    [Test]
    public async Task CloseAsync_AmbiguousMembershipStillSendsTerminalHeartbeat(
        string? instanceId,
        StreamsGroupMembershipOperation operation,
        int expectedEpoch)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var pendingUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: expectedEpoch));
        await using Fixture fixture = CreateFixture(connection, instanceId);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        using var cancellation = new CancellationTokenSource();

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(
            new StreamsGroupMemberUpdate { ProcessId = "process-2" },
            cancellation.Token).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => update);

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = operation
        });

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(expectedEpoch);
    }

    [Test]
    public async Task CloseAsync_AmbiguousJoinStillSendsTerminalHeartbeat()
    {
        var connection = new ScriptedConnection();
        var pendingJoin = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingJoin.Task);
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        using var cancellation = new CancellationTokenSource();

        Task<StreamsGroupHeartbeatResult> join = fixture.Member.JoinAsync(CreateInitialUpdate(), cancellation.Token).AsTask();
        await connection.FirstHeartbeatStarted.Task;
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => join);

        await fixture.Member.CloseAsync();

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(-1);
    }

    [Arguments(null, StreamsGroupMembershipOperation.Default, ErrorCode.UnknownMemberId)]
    [Arguments(null, StreamsGroupMembershipOperation.Default, ErrorCode.FencedMemberEpoch)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, ErrorCode.UnknownMemberId)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, ErrorCode.FencedMemberEpoch)]
    [Test]
    public async Task CloseAsync_AmbiguousLeaveMembershipLossCompletesSuccessfully(
        string? instanceId,
        StreamsGroupMembershipOperation operation,
        ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new IOException("response lost")));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = errorCode,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection, instanceId);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = operation
        });

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
    }

    [Arguments(null, StreamsGroupMembershipOperation.Default, true, ErrorCode.UnknownMemberId)]
    [Arguments(null, StreamsGroupMembershipOperation.Default, true, ErrorCode.FencedMemberEpoch)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, false, ErrorCode.UnknownMemberId)]
    [Arguments("instance-1", StreamsGroupMembershipOperation.LeaveGroup, false, ErrorCode.FencedMemberEpoch)]
    [Test]
    public async Task CloseAsync_PreexistingAmbiguousMembershipLossCompletesSuccessfully(
        string? instanceId,
        StreamsGroupMembershipOperation operation,
        bool ambiguousJoin,
        ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!ambiguousJoin)
        {
            connection.EnqueueHeartbeat(Success(epoch: 1));
        }

        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = errorCode,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection, instanceId);
        using var cancellation = new CancellationTokenSource();

        Task ambiguousOperation;
        if (ambiguousJoin)
        {
            ambiguousOperation = fixture.Member.JoinAsync(CreateInitialUpdate(), cancellation.Token).AsTask();
        }
        else
        {
            await fixture.Member.JoinAsync(CreateInitialUpdate());
            ambiguousOperation = fixture.Member.UpdateAsync(
                new StreamsGroupMemberUpdate { ProcessId = "process-2" },
                cancellation.Token).AsTask();
        }

        await (ambiguousJoin
                ? connection.FirstHeartbeatStarted.Task
                : connection.SecondHeartbeatStarted.Task);
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => ambiguousOperation);

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = operation
        });

        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
    }

    [Arguments(StreamsGroupMembershipOperation.Default, false, -2, ErrorCode.FencedMemberEpoch)]
    [Arguments(StreamsGroupMembershipOperation.RemainInGroup, true, 1, ErrorCode.UnknownMemberId)]
    [Test]
    public async Task CloseAsync_RetainedMembershipLossStillThrowsAfterRetry(
        StreamsGroupMembershipOperation operation,
        bool shutdownApplication,
        int expectedEpoch,
        ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new IOException("response lost")));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = errorCode,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
            {
                GroupMembershipOperation = operation,
                ShutdownApplication = shutdownApplication
            }));

        await Assert.That(failure!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(expectedEpoch);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(expectedEpoch);
    }

    [Test]
    public async Task CloseAsync_RetiredConnectionRediscoversAndRetries()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new ObjectDisposedException("KafkaConnection")));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync();

        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(2);
        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(-1);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(-1);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Test]
    public async Task CloseAsync_RemainInGroupSendsNoTerminalHeartbeat()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup
        });

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(1);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    public async Task CloseAsync_RemainInGroupWithShutdownSendsCurrentEpochHeartbeat()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 1));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup,
            ShutdownApplication = true
        });

        StreamsGroupHeartbeatRequest shutdown = connection.HeartbeatRequests[1];
        await Assert.That(shutdown.MemberEpoch).IsEqualTo(1);
        await Assert.That(shutdown.ShutdownApplication).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(fixture.Member.Snapshot.MemberId).IsEqualTo("member-1");
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(1);
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task CloseAsync_RemainInGroupWithShutdownRejectsAmbiguousMembership(bool ambiguousUpdate)
    {
        var connection = new ScriptedConnection();
        if (ambiguousUpdate)
        {
            connection.EnqueueHeartbeat(Success(epoch: 1));
        }

        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        using var cancellation = new CancellationTokenSource();

        Task operation;
        if (ambiguousUpdate)
        {
            await fixture.Member.JoinAsync(CreateInitialUpdate());
            operation = fixture.Member.UpdateAsync(
                new StreamsGroupMemberUpdate { ProcessId = "process-2" },
                cancellation.Token).AsTask();
        }
        else
        {
            operation = fixture.Member.JoinAsync(CreateInitialUpdate(), cancellation.Token).AsTask();
        }

        await (ambiguousUpdate ? connection.SecondHeartbeatStarted.Task : connection.FirstHeartbeatStarted.Task);
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => operation);

        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
            {
                GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup,
                ShutdownApplication = true
            }));

        await Assert.That(failure!.Message).Contains("member epoch is unknown");
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(ambiguousUpdate ? 2 : 1);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Arguments(StreamsGroupMembershipOperation.Default, false, ErrorCode.FencedMemberEpoch)]
    [Arguments(StreamsGroupMembershipOperation.Default, false, ErrorCode.UnknownMemberId)]
    [Arguments(StreamsGroupMembershipOperation.RemainInGroup, true, ErrorCode.FencedMemberEpoch)]
    [Arguments(StreamsGroupMembershipOperation.RemainInGroup, true, ErrorCode.UnknownMemberId)]
    [Test]
    public async Task CloseAsync_MembershipLossClearsRetainedIdentity(
        StreamsGroupMembershipOperation operation,
        bool shutdownApplication,
        ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = errorCode,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
            {
                GroupMembershipOperation = operation,
                ShutdownApplication = shutdownApplication
            }));

        await Assert.That(failure!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
        await Assert.That(fixture.Member.Snapshot.MemberId).IsNull();
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(0);
    }

    [Test]
    public async Task CloseAsync_InvalidMembershipOperationDoesNotLeaveOrClose()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await fixture.Member.CloseAsync(new StreamsGroupCloseOptions
            {
                GroupMembershipOperation = (StreamsGroupMembershipOperation)int.MaxValue
            }));

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(1);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsFalse();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    public async Task CloseAsync_PreCanceledTokenDoesNotClaimClose()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await fixture.Member.CloseAsync(cancellation.Token));

        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(1);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsFalse();
        await fixture.Member.CloseAsync();
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task CloseAsync_WhenWriterClosesBeforeWorkerStopsDoesNotHang()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var pendingUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);
        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "blocked"
        }).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        await Assert.That(CompleteCommandWriter(fixture.Member)).IsTrue();
        await Assert.That(QueueHeartbeat(fixture.Member)).IsFalse();

        Task close = fixture.Member.CloseAsync().AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => update);
        await close;
    }

    [Test]
    public async Task CloseAsync_FaultedWorkerCompletesSharedCloseCommand()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var workerFailure = new InvalidOperationException("unexpected worker failure");
        Fixture fixture = CreateFixture(connection);
        try
        {
            await fixture.Member.JoinAsync(CreateInitialUpdate());
            await Assert.That(CompleteCommandWriter(fixture.Member)).IsTrue();
            await GetWorkerTask(fixture.Member);
            s_workerTaskField.SetValue(fixture.Member, Task.FromException(workerFailure));

            InvalidOperationException? initialFailure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Member.CloseAsync().AsTask());
            _ = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                fixture.Member.CloseAsync().AsTask());

            await Assert.That(initialFailure).IsSameReferenceAs(workerFailure);
        }
        finally
        {
            await fixture.DisposeMemberAndMetadataAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_WaitsForInFlightHeartbeatWithoutDeadlock()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        connection.EnqueueHeartbeat(Success(epoch: -2));
        Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await connection.SecondHeartbeatStarted.Task;

        Task dispose = fixture.Member.DisposeAsync().AsTask();
        await Assert.That(dispose.IsCompleted).IsFalse();
        pendingHeartbeat.SetResult(Success(epoch: 1));
        await dispose;

        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await fixture.DisposeAsync();
    }

    [Test]
    public async Task DisposeAsync_WhenTerminalHeartbeatFailsStillCompletes()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new NotSupportedException("terminal heartbeat failed")));
        Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.DisposeAsync();

        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await fixture.DisposeAsync();
    }

    [Test]
    public async Task BackgroundHeartbeat_AppliesIntervalChangeWithoutRace()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StreamsGroupMemberSnapshot joinedSnapshot = fixture.Member.Snapshot;

        await connection.SecondHeartbeatStarted.Task;
        pendingHeartbeat.SetResult(Success(epoch: 1, heartbeatIntervalMs: 60_000));
        await TestWait.UntilAsync(() => fixture.Member.Snapshot.HeartbeatInterval == TimeSpan.FromSeconds(60), CancellationToken.None);

        StreamsGroupMemberSnapshot heartbeatSnapshot = fixture.Member.Snapshot;
        await Assert.That(heartbeatSnapshot).IsNotSameReferenceAs(joinedSnapshot);
    }

    [Test]
    public async Task BackgroundHeartbeat_WhenCommandQueueIsFullRetriesAfterCapacityReturns()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var blockedUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(blockedUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);
        SetHeartbeatIntervalMs(fixture.Member, 1);
        Task<StreamsGroupHeartbeatResult> activeUpdate = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "active"
        }).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        using var cancellation = new CancellationTokenSource();
        // Matches StreamsGroupMember.CommandCapacity so the bounded queue is exactly full.
        var queued = new Task[64];
        for (int index = 0; index < queued.Length; index++)
        {
            queued[index] = fixture.Member.UpdateAsync(
                new StreamsGroupMemberUpdate { ProcessId = $"queued-{index}" },
                cancellation.Token).AsTask();
        }

        await Assert.That(QueueHeartbeat(fixture.Member)).IsFalse();
        cancellation.Cancel();
        blockedUpdate.SetException(new NotSupportedException("update failed"));

        _ = await Assert.ThrowsAsync<NotSupportedException>(() => activeUpdate);
        for (int index = 0; index < queued.Length; index++)
        {
            _ = await Assert.ThrowsAsync<OperationCanceledException>(() => queued[index]);
        }

        await connection.ThirdHeartbeatStarted.Task;
    }

    [Test]
    public async Task BackgroundHeartbeat_DoesNotAcknowledgeUnreconciledTargetAssignment()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(
            epoch: 1,
            heartbeatIntervalMs: 1,
            active: [TaskIds("topology", 0)]));
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 60_000));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await connection.SecondHeartbeatCompleted.Task;

        await Assert.That(connection.HeartbeatRequests[1].ActiveTasks).IsNull();
    }

    [Test]
    public async Task SuspendHeartbeatsForTestingAsync_DropsAlreadyQueuedHeartbeat()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var blockedUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(blockedUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: 3));
        connection.EnqueueHeartbeat(Success(epoch: 4));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "blocked"
        }).AsTask();
        await connection.SecondHeartbeatStarted.Task;

        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();
        Task<StreamsGroupHeartbeatResult> suspension = fixture.Member.SuspendHeartbeatsForTestingAsync().AsTask();
        blockedUpdate.SetResult(Success(epoch: 2));

        await update;
        await suspension;
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
    }

    [Test]
    public async Task BackgroundHeartbeat_TransientFailureDoesNotBlockForegroundOperation()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.UnknownServerError,
            MemberId = "member-1"
        });
        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await connection.ThirdHeartbeatStarted.Task;

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 1
        }).AsTask();
        pendingHeartbeat.SetResult(Success(epoch: 1, heartbeatIntervalMs: 60_000));
        StreamsGroupHeartbeatResult result = await update;

        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task BackgroundHeartbeat_PermanentProtocolFailureBlocksForegroundOperation()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        var pendingHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingHeartbeat.Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await connection.SecondHeartbeatStarted.Task;

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "process-2"
        }).AsTask();
        pendingHeartbeat.SetResult(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.GroupAuthorizationFailed,
            MemberId = "member-1"
        });

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () => await update);
        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BackgroundHeartbeat_SecurityFailureBlocksForegroundOperation(bool authentication)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        Exception securityFailure = authentication
            ? new AuthenticationException("authentication failed")
            : new AuthorizationException("authorization failed");
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(securityFailure));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await TestWait.UntilAsync(() => !fixture.Member.Snapshot.IsJoined, CancellationToken.None);

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" }));

        await Assert.That(failure!.InnerException).IsSameReferenceAs(securityFailure);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task BackgroundHeartbeat_TemporaryTokenEndpointFailureKeepsTheMemberJoined()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        // More failures than one heartbeat retries, so the failure reaches the background handler.
        for (int i = 0; i < 20; i++)
        {
            connection.EnqueueHeartbeatFailure(
                AuthenticationException.FromTemporaryTokenEndpointFailure("status ServiceUnavailable"));
        }

        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);

        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(connection.HeartbeatRequests.Count).IsGreaterThan(1);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(GetWorkerTask(fixture.Member).IsCompleted).IsFalse();
    }

    [Test]
    public async Task BackgroundHeartbeat_UnexpectedFailureIsPreservedAfterWorkerStops()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        var unexpectedFailure = new InvalidOperationException("unexpected heartbeat failure");
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(unexpectedFailure));
        Fixture fixture = CreateFixture(connection);
        try
        {
            await fixture.Member.JoinAsync(CreateInitialUpdate());
            await GetWorkerTask(fixture.Member);

            GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
                await fixture.Member.JoinAsync(CreateInitialUpdate()));

            await Assert.That(failure!.InnerException).IsSameReferenceAs(unexpectedFailure);
            await Assert.That(failure.GroupId).IsEqualTo("streams-group");
            await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
            await Assert.That(fixture.Member.Snapshot.Assignment.ActiveTasks).IsEmpty();
        }
        finally
        {
            await fixture.DisposeMemberAndMetadataAsync();
        }
    }

    [Test]
    public async Task BackgroundHeartbeat_NoBrokerMetadataRemainsRecoverable()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);
        s_coordinatorIdField.SetValue(fixture.Member, -1);
        fixture.SetBrokers(available: false);

        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(GetWorkerTask(fixture.Member).IsCompleted).IsFalse();

        fixture.SetBrokers(available: true);
        StopHeartbeatTimer(fixture.Member);
        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task BackgroundHeartbeat_PermanentProtocolFailureAllowsExplicitRejoin()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await TestWait.UntilAsync(() => !fixture.Member.Snapshot.IsJoined, CancellationToken.None);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    [Arguments(null)]
    [Arguments("instance-1")]
    public async Task UpdateAsync_AmbiguousCancellationRejoinsWithEpochZero(string? instanceId)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var pendingUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection, instanceId);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        using var cancellation = new CancellationTokenSource();

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(
            new StreamsGroupMemberUpdate { ProcessId = "process-2" },
            cancellation.Token).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => update);

        await TestWait.UntilAsync(() => !fixture.Member.Snapshot.IsJoined, CancellationToken.None);
        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateInitialUpdate().Topology
        });

        StreamsGroupHeartbeatRequest recovery = connection.HeartbeatRequests[2];
        await Assert.That(recovery.MemberEpoch).IsEqualTo(0);
        await Assert.That(recovery.ProcessId).IsEqualTo("process-2");
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task JoinAsync_StaticAmbiguousInitialJoinReclaimsInstance()
    {
        var connection = new ScriptedConnection();
        var pendingJoin = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(pendingJoin.Task);
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: -2));
        await using Fixture fixture = CreateFixture(connection, instanceId: "instance-1");
        using var cancellation = new CancellationTokenSource();

        Task<StreamsGroupHeartbeatResult> join = fixture.Member.JoinAsync(CreateInitialUpdate(), cancellation.Token).AsTask();
        await connection.FirstHeartbeatStarted.Task;
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => join);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(1);
    }

    [Test]
    public async Task UpdateAsync_AmbiguousTransportThenRejectionRetainsStateForExplicitRejoin()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new IOException("response lost")));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" }));

        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.StreamsInvalidTopology);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsFalse();
        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateInitialUpdate().Topology
        });

        StreamsGroupHeartbeatRequest recovery = connection.HeartbeatRequests[3];
        await Assert.That(recovery.MemberEpoch).IsEqualTo(0);
        await Assert.That(recovery.ProcessId).IsEqualTo("process-2");
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task UpdateAsync_PreWriteTransportFailureThenRejectionRestoresState()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            MemberId = "member-1"
        });
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        connection.EnqueuePreWriteHeartbeatFailure(new ObjectDisposedException("KafkaConnection"));

        GroupException? failure = await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" }));

        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.StreamsInvalidTopology);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(1);
    }

    [Test]
    public async Task UpdateAsync_FailedTopologyChangePreservesJoinedEpoch()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            ErrorMessage = "topology rejected",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(CreateInitialUpdate(topologyEpoch: 2)));

        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(1);
        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "process-2"
        });
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(1);
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task UpdateAsync_TopologyChangeRetryRemainsJoinShaped()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.NotCoordinator,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(CreateInitialUpdate(topologyEpoch: 2));

        StreamsGroupHeartbeatRequest retry = connection.HeartbeatRequests[2];
        await Assert.That(retry.MemberEpoch).IsEqualTo(0);
        await Assert.That(retry.Topology!.Epoch).IsEqualTo(2);
    }

    [Test]
    public async Task UpdateAsync_TopologyChangeClearsTaskAcknowledgementsForRecovery()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        connection.EnqueueHeartbeat(Success(epoch: 3));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.NotCoordinator,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 4));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "active", Partitions = [0] }],
            StandbyTasks = [new StreamsGroupTaskSet { SubtopologyId = "standby", Partitions = [1] }],
            WarmupTasks = [new StreamsGroupTaskSet { SubtopologyId = "warmup", Partitions = [2] }]
        });
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateInitialUpdate(topologyEpoch: 2).Topology
        });

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" });

        StreamsGroupHeartbeatRequest recovery = connection.HeartbeatRequests[4];
        await Assert.That(recovery.ActiveTasks).IsEmpty();
        await Assert.That(recovery.StandbyTasks).IsEmpty();
        await Assert.That(recovery.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task UpdateAsync_TopologyRejoinClearsOmittedResponseAssignment()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("old-active", 0)]));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateInitialUpdate(topologyEpoch: 2).Topology
        });

        StreamsGroupMemberSnapshot snapshot = fixture.Member.Snapshot;
        await Assert.That(snapshot.Assignment.ActiveTasks).IsEmpty();
        await Assert.That(snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task UpdateAsync_WhenFencedRejoinFailsMarksMemberUnjoined()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            ErrorMessage = "topology rejected",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" }));
        StreamsGroupMemberSnapshot snapshot = fixture.Member.Snapshot;
        await Assert.That(snapshot.IsJoined).IsFalse();
        await Assert.That(snapshot.MemberEpoch).IsEqualTo(0);
        await Assert.That(snapshot.Assignment.ActiveTasks).IsEmpty();

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatRequests[3].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task BackgroundHeartbeat_FencedRecoveryFailureAllowsExplicitRejoin()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            ErrorMessage = "topology rejected",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await connection.ThirdHeartbeatStarted.Task;
        await TestWait.UntilAsync(() => !fixture.Member.Snapshot.IsJoined, CancellationToken.None);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(connection.HeartbeatRequests[3].MemberEpoch).IsEqualTo(0);
        await Assert.That(result.MemberEpoch).IsEqualTo(2);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    public async Task BackgroundHeartbeat_RetiredConnectionRediscoversAndRetries()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new ObjectDisposedException("KafkaConnection")));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        connection.EnqueueHeartbeat(Success(epoch: 3));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await connection.ThirdHeartbeatStarted.Task;
        await TestWait.UntilAsync(() => fixture.Member.Snapshot.MemberEpoch == 2, CancellationToken.None);
        StreamsGroupHeartbeatResult result = await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "process-2"
        });

        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(2);
        await Assert.That(result.MemberEpoch).IsEqualTo(3);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BackgroundHeartbeat_FinalRetriableFailureRemainsRecoverable(bool wrappedTransportFailure)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Exception failure = wrappedTransportFailure
                ? new InvalidOperationException("wrapped transport failure", new IOException("connection failed"))
                : new ObjectDisposedException("KafkaConnection");
            connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(failure));
        }

        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        StopHeartbeatTimer(fixture.Member);

        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(GetWorkerTask(fixture.Member).IsCompleted).IsFalse();
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        StopHeartbeatTimer(fixture.Member);
        await InvokeBackgroundHeartbeatAsync(fixture.Member);
        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(2);
    }

    [Test]
    public async Task UpdateAsync_RejectedTopologyIsNotUsedForLaterFencedRecovery()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.StreamsInvalidTopology,
            ErrorMessage = "topology rejected",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 1));

        await Assert.ThrowsAsync<GroupException>(async () =>
            await fixture.Member.UpdateAsync(CreateInitialUpdate(topologyEpoch: 2)));
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate { ProcessId = "process-2" });

        await Assert.That(connection.HeartbeatRequests[3].Topology!.Epoch).IsEqualTo(1);
    }

    [Test]
    public async Task UpdateAsync_TopologyChangePreservesShutdownApplication()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateInitialUpdate(topologyEpoch: 2).Topology,
            ShutdownApplication = true
        });

        await Assert.That(connection.HeartbeatRequests[1].ShutdownApplication).IsTrue();
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task UpdateAsync_RetryPreservesShutdownApplication(bool transportFailure)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        if (transportFailure)
        {
            connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
                new IOException("connection lost")));
        }
        else
        {
            connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.NotCoordinator,
                MemberId = "member-1"
            });
        }

        connection.EnqueueHeartbeat(Success(epoch: 2));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "process-2",
            ShutdownApplication = true
        });

        await Assert.That(connection.HeartbeatRequests[1].ShutdownApplication).IsTrue();
        await Assert.That(connection.HeartbeatRequests[2].ShutdownApplication).IsTrue();
    }

    [Test]
    public async Task SteadyRequestCache_RebuildsWhenIdentityChanges()
    {
        var cache = new StreamsGroupHeartbeatRequestCache();
        StreamsGroupHeartbeatRequest initial = cache.Get("group", "member-1", 1, 2, "instance-1");

        StreamsGroupHeartbeatRequest unchanged = cache.Get("group", "member-1", 1, 2, "instance-1");
        StreamsGroupHeartbeatRequest changed = cache.Get("group", "member-2", 2, 3, "instance-2");

        await Assert.That(unchanged).IsSameReferenceAs(initial);
        await Assert.That(changed).IsNotSameReferenceAs(initial);
        await Assert.That(changed.MemberId).IsEqualTo("member-2");
        await Assert.That(changed.MemberEpoch).IsEqualTo(2);
        await Assert.That(changed.EndpointInformationEpoch).IsEqualTo(3);
        await Assert.That(changed.InstanceId).IsEqualTo("instance-2");
    }

    [Test]
    public async Task CloseAsync_WhenTerminalHeartbeatFailsStillStopsWorker()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new NotSupportedException("terminal heartbeat failed")));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.ThrowsAsync<NotSupportedException>(
            async () => await fixture.Member.CloseAsync());
        await fixture.Member.DisposeAsync();

        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Test]
    public async Task CloseAsync_ConcurrentCallersObserveTerminalHeartbeatFailure()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var terminalHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(terminalHeartbeat.Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        Task firstClose = fixture.Member.CloseAsync().AsTask();
        await connection.SecondHeartbeatStarted.Task;
        Task secondClose = fixture.Member.CloseAsync().AsTask();
        terminalHeartbeat.SetException(new NotSupportedException("terminal heartbeat failed"));

        _ = await Assert.ThrowsAsync<NotSupportedException>(() => firstClose);
        _ = await Assert.ThrowsAsync<NotSupportedException>(() => secondClose);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Test]
    public async Task CloseAsync_AfterDisposeObservesCompletedClose()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        await fixture.Member.DisposeAsync();
        await fixture.Member.CloseAsync();

        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task CloseAsync_WhenCallerCancelsObservesLaterTerminalFailure()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var terminalHeartbeat = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(terminalHeartbeat.Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        using var cancellation = new CancellationTokenSource();

        Task close = fixture.Member.CloseAsync(cancellation.Token).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        cancellation.Cancel();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => close);
        terminalHeartbeat.SetException(new NotSupportedException("terminal heartbeat failed"));

        await fixture.Member.DisposeAsync();
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CloseAsync_DuringInitializationWaitsAndInitializationFailsClosed(bool dispose)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<MetadataResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                refreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(releaseRefresh.Task);
            });
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        var member = new StreamsGroupMember(
            new StreamsGroupMemberOptions { GroupId = "streams-group" },
            pool,
            metadataManager);
        var metadataResponse = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = []
        };

        try
        {
            Task initialize = member.InitializeAsync().AsTask();
            await refreshStarted.Task;
            Task close = dispose
                ? member.DisposeAsync().AsTask()
                : member.CloseAsync().AsTask();

            await Assert.That(close.IsCompleted).IsFalse();
            releaseRefresh.SetResult(metadataResponse);
            _ = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                initialize);
            await close;
        }
        finally
        {
            releaseRefresh.TrySetResult(metadataResponse);
            await metadataManager.DisposeAsync();
            await member.DisposeAsync();
        }
    }

    [Test]
    public async Task CloseAsync_BypassesCanceledForegroundBacklog()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var blockedUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(blockedUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: 0));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        Task<StreamsGroupHeartbeatResult> activeUpdate = fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "active"
        }).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        using var cancellation = new CancellationTokenSource();
        var queued = new Task[128];
        for (int index = 0; index < queued.Length; index++)
        {
            queued[index] = fixture.Member.UpdateAsync(
                new StreamsGroupMemberUpdate { ProcessId = $"queued-{index}" },
                cancellation.Token).AsTask();
        }

        cancellation.Cancel();
        for (int index = 0; index < queued.Length; index++)
        {
            _ = await Assert.ThrowsAsync<OperationCanceledException>(() => queued[index]);
        }

        Task close = fixture.Member.CloseAsync().AsTask();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => activeUpdate);
        await close;
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
    }

    [Test]
    public async Task UpdateAsync_CancellationStopsInFlightHeartbeatAndUnblocksClose()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var blockedUpdate = new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(blockedUpdate.Task);
        connection.EnqueueHeartbeat(Success(epoch: 0));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        using var cancellation = new CancellationTokenSource();

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(
            new StreamsGroupMemberUpdate { ProcessId = "cancelled" },
            cancellation.Token).AsTask();
        await connection.SecondHeartbeatStarted.Task;
        cancellation.Cancel();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => update);
        await fixture.Member.CloseAsync();
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(-1);
        await Assert.That(fixture.Member.Snapshot.IsClosed).IsTrue();
    }

    [Test]
    public async Task CloseAsync_CancelsInFlightForegroundHeartbeat()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(new TaskCompletionSource<StreamsGroupHeartbeatResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously).Task);
        connection.EnqueueHeartbeat(Success(epoch: -1));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate());

        Task<StreamsGroupHeartbeatResult> update = fixture.Member.UpdateAsync(
            new StreamsGroupMemberUpdate { ProcessId = "blocked" }).AsTask();
        await connection.SecondHeartbeatStarted.Task;

        await fixture.Member.CloseAsync();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => update);
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(-1);
    }

    [Test]
    public async Task TopologyDescriptionRequired_WithDescription_PublishesForCurrentTopologyEpoch()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.None));
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 4, CreateDescription()));
        ScriptedConnection.PublicationAttempt attempt = await connection.PublicationAttempts.Reader.ReadAsync();
        await GetPublicationTask(fixture.Member)!;

        await Assert.That(result.TopologyDescriptionRequired).IsTrue();
        await Assert.That(attempt.Version).IsEqualTo((short)0);
        await Assert.That(attempt.Request.GroupId).IsEqualTo("streams-group");
        await Assert.That(attempt.Request.MemberId).IsEqualTo("member-1");
        await Assert.That(attempt.Request.TopologyEpoch).IsEqualTo(4);
        StreamsTopologyDescriptionSubtopologyData subtopology = attempt.Request.TopologyDescription.Subtopologies.Single();
        await Assert.That(subtopology.SubtopologyId).IsEqualTo("0");
        await Assert.That(subtopology.Nodes.Select(static node => node.NodeType)).IsEquivalentTo([(sbyte)1, (sbyte)3]);
        await Assert.That(subtopology.Nodes[0].SourceTopics).IsEquivalentTo(["input"]);
        await Assert.That(subtopology.Nodes[0].Successors).IsEquivalentTo(["sink"]);
        await Assert.That(subtopology.Nodes[1].SinkTopic).IsEqualTo("output");
        StreamsTopologyDescriptionGlobalStoreData globalStore = attempt.Request.TopologyDescription.GlobalStores.Single();
        await Assert.That(globalStore.Processor.Stores).IsEquivalentTo(["global-store"]);
        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(1);
    }

    [Test]
    public async Task TopologyDescriptionRequired_WithoutDescription_DoesNotPublish()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        await using Fixture fixture = CreateFixture(connection);

        StreamsGroupHeartbeatResult result = await fixture.Member.JoinAsync(CreateInitialUpdate());

        await Assert.That(result.TopologyDescriptionRequired).IsTrue();
        await Assert.That(GetPublicationTask(fixture.Member) is null).IsTrue();
        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(0);
    }

    [Test]
    public async Task TopologyDescriptionPublication_DoesNotBlockHeartbeats()
    {
        var connection = new ScriptedConnection();
        var pendingPublication = new TaskCompletionSource<StreamsGroupTopologyDescriptionUpdateResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        connection.EnqueuePublication(_ => pendingPublication.Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));
        ScriptedConnection.PublicationAttempt attempt = await connection.PublicationAttempts.Reader.ReadAsync();

        // Await response application, not only the fake connection returning the response.
        await InvokeBackgroundHeartbeatAsync(fixture.Member);

        await Assert.That(fixture.Member.Snapshot.MemberEpoch).IsEqualTo(2);
        await Assert.That(attempt.CancellationToken.IsCancellationRequested).IsFalse();
        await Assert.That(attempt.Completed.Task.IsCompleted).IsFalse();
        pendingPublication.SetResult(PublicationResponse(ErrorCode.None));
        await GetPublicationTask(fixture.Member)!;
    }

    [Test]
    public async Task TopologyEpochChange_CancelsInFlightPublicationAndPublishesNewEpoch()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 2)));
        connection.EnqueuePublication(static _ => new TaskCompletionSource<StreamsGroupTopologyDescriptionUpdateResponse>().Task);
        connection.EnqueuePublication(PublicationResponse(ErrorCode.None));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription("first-input")));
        ScriptedConnection.PublicationAttempt first = await connection.PublicationAttempts.Reader.ReadAsync();

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(epoch: 1, CreateDescription("second-input"))
        });
        ScriptedConnection.PublicationAttempt second = await connection.PublicationAttempts.Reader.ReadAsync();
        await GetPublicationTask(fixture.Member)!;

        await Assert.That(first.CancellationToken.IsCancellationRequested).IsTrue();
        await Assert.That(first.Completed.Task.IsCompleted).IsTrue();
        await Assert.That(first.Request.TopologyEpoch).IsEqualTo(0);
        await Assert.That(second.Request.TopologyEpoch).IsEqualTo(1);
        await Assert.That(second.Request.TopologyDescription.Subtopologies[0].Nodes[0].SourceTopics)
            .IsEquivalentTo(["second-input"]);
        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(2);
    }

    [Test]
    public async Task TopologyDescriptionPublication_CoordinatorMoved_RediscoversAndRetries()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.NotCoordinator));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.CoordinatorLoadInProgress));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.None));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));

        await GetPublicationTask(fixture.Member)!;

        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(3);
        // One lookup for the join and one after NotCoordinator; CoordinatorLoadInProgress keeps the coordinator.
        await Assert.That(connection.FindCoordinatorRequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task TopologyDescriptionPublication_RetriesRetriableTransportFailure()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueuePublication(static _ => Task.FromException<StreamsGroupTopologyDescriptionUpdateResponse>(
            new IOException("connection reset")));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.None));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));

        await GetPublicationTask(fixture.Member)!;

        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(ErrorCode.StreamsTopologyDescriptionUpdateFailed)]
    [Arguments(ErrorCode.GroupAuthorizationFailed)]
    [Arguments(ErrorCode.InvalidRequest)]
    public async Task TopologyDescriptionPublication_NonRetriableError_StopsUntilRequestedAgain(ErrorCode errorCode)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueuePublication(new StreamsGroupTopologyDescriptionUpdateResponse
        {
            ErrorCode = errorCode,
            ErrorMessage = "description rejected"
        });
        connection.EnqueuePublication(PublicationResponse(ErrorCode.None));
        var logger = new CapturingLogger();
        await using Fixture fixture = CreateFixture(connection, logger: logger);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));

        await GetPublicationTask(fixture.Member)!;

        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(1);
        await Assert.That(fixture.Member.Snapshot.IsJoined).IsTrue();
        string warning = logger.Messages.Single(entry => entry.Level == LogLevel.Warning).Message;
        await Assert.That(warning).Contains(errorCode.ToString());
        await Assert.That(warning).Contains("description rejected");

        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();
        await connection.SecondHeartbeatCompleted.Task;
        _ = await connection.PublicationAttempts.Reader.ReadAsync();
        _ = await connection.PublicationAttempts.Reader.ReadAsync();
        await GetPublicationTask(fixture.Member)!;

        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(2);
    }

    [Test]
    public async Task TopologyDescriptionPublication_UnknownMember_HeartbeatsAndRejoins()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.UnknownMemberId,
            MemberId = string.Empty
        });
        connection.EnqueueHeartbeat(Success(epoch: 3));
        connection.EnqueuePublication(PublicationResponse(ErrorCode.UnknownMemberId));
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));

        await GetPublicationTask(fixture.Member)!;
        await connection.ThirdHeartbeatStarted.Task;

        await Assert.That(connection.HeartbeatRequests[1].MemberEpoch).IsEqualTo(1);
        await Assert.That(connection.HeartbeatRequests[2].MemberEpoch).IsEqualTo(0);
        await Assert.That(connection.HeartbeatRequests[2].Topology!.Epoch).IsEqualTo(0);
        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(StreamsGroupMembershipOperation.LeaveGroup)]
    [Arguments(StreamsGroupMembershipOperation.RemainInGroup)]
    public async Task Close_CancelsAndAwaitsInFlightPublication(StreamsGroupMembershipOperation operation)
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        connection.EnqueuePublication(static _ => new TaskCompletionSource<StreamsGroupTopologyDescriptionUpdateResponse>().Task);
        await using Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));
        ScriptedConnection.PublicationAttempt attempt = await connection.PublicationAttempts.Reader.ReadAsync();

        await fixture.Member.CloseAsync(new StreamsGroupCloseOptions { GroupMembershipOperation = operation });

        await Assert.That(attempt.CancellationToken.IsCancellationRequested).IsTrue();
        await Assert.That(attempt.Completed.Task.IsCompleted).IsTrue();
        await Assert.That(GetPublicationTask(fixture.Member) is null).IsTrue();
        await Assert.That(connection.PublicationAttemptCount).IsEqualTo(1);
    }

    [Test]
    public async Task DisposeAsync_CancelsAndAwaitsInFlightPublication()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(RequiresDescription(Success(epoch: 1)));
        connection.EnqueueHeartbeat(Success(epoch: -1));
        connection.EnqueuePublication(static _ => new TaskCompletionSource<StreamsGroupTopologyDescriptionUpdateResponse>().Task);
        Fixture fixture = CreateFixture(connection);
        await fixture.Member.JoinAsync(CreateInitialUpdate(topologyEpoch: 0, CreateDescription()));
        ScriptedConnection.PublicationAttempt attempt = await connection.PublicationAttempts.Reader.ReadAsync();

        await fixture.DisposeMemberAndMetadataAsync();

        await Assert.That(attempt.CancellationToken.IsCancellationRequested).IsTrue();
        await Assert.That(attempt.Completed.Task.IsCompleted).IsTrue();
    }

    [Test]
    public async Task AssignmentListener_SeesBackgroundHeartbeatChangesRevokedBeforeAssigned()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0, 1)]));
        connection.EnqueueHeartbeat(Success(epoch: 2, active: [TaskIds("sub", 1, 2)]));
        var listener = new RecordingAssignmentListener();
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);

        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:0,1");

        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();

        await Assert.That(await listener.NextAsync()).IsEqualTo("revoked sub:0");
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:2");
    }

    [Test]
    public async Task AssignmentListener_RevokeCallbackAcknowledgesThroughUpdateAsync()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0, 1)]));
        connection.EnqueueHeartbeat(Success(epoch: 2, active: [TaskIds("sub", 1)]));
        connection.EnqueueHeartbeat(Success(epoch: 2));
        StreamsGroupMember? member = null;
        var listener = new RecordingAssignmentListener
        {
            OnRevoked = async (_, cancellationToken) =>
            {
                await member!.UpdateAsync(
                    new StreamsGroupMemberUpdate
                    {
                        ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub", Partitions = [1] }]
                    },
                    cancellationToken);
            }
        };
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        member = fixture.Member;
        await member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();
        await listener.CallbackCompletedAsync();

        await Assert.That(member.QueueHeartbeatForTesting()).IsTrue();
        await Assert.That(await listener.NextAsync()).IsEqualTo("revoked sub:0");
        await listener.CallbackCompletedAsync();

        // The steady heartbeat leaves owned tasks unchanged; only the callback's update reports the reduced set.
        await Assert.That(connection.HeartbeatRequests).Count().IsEqualTo(3);
        await Assert.That(connection.HeartbeatRequests[1].ActiveTasks).IsNull();
        await Assert.That(connection.HeartbeatRequests[2].ActiveTasks!.Single().Partitions).IsEquivalentTo([1]);
    }

    [Test]
    public async Task AssignmentListener_FencingReportsEveryTaskLostThenTheRejoinAssignment()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0, 1)]));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            ErrorMessage = "fenced",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 2, active: [TaskIds("sub", 1)]));
        var listener = new RecordingAssignmentListener();
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();

        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();

        await Assert.That(await listener.NextAsync()).IsEqualTo("lost sub:0,1");
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:1");
    }

    [Test]
    public async Task AssignmentListener_FencingReportsUnacknowledgedRevokedTasksAsLost()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0, 1)]));
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 2, active: [TaskIds("sub", 1)]));
        connection.EnqueueHeartbeat(new StreamsGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.FencedMemberEpoch,
            ErrorMessage = "fenced",
            MemberId = "member-1"
        });
        connection.EnqueueHeartbeat(Success(epoch: 3, active: [TaskIds("sub", 1)]));
        var listener = new RecordingAssignmentListener();
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub", Partitions = [0, 1] }]
        });

        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();
        await Assert.That(await listener.NextAsync()).IsEqualTo("revoked sub:0");

        // Task 0 is revoked but not yet reported as released, so the member still holds it when fenced.
        await Assert.That(fixture.Member.QueueHeartbeatForTesting()).IsTrue();
        await Assert.That(await listener.NextAsync()).IsEqualTo("lost sub:1,0");
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:1");
    }

    [Test]
    public async Task AssignmentListener_WorkerFailureStillDeliversTheLostTasks()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, heartbeatIntervalMs: 1, active: [TaskIds("sub", 0)]));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new InvalidOperationException("unexpected heartbeat failure")));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Holding the first callback until the worker has stopped proves the lost change outlives the worker.
        var listener = new RecordingAssignmentListener { OnAssigned = (_, _) => release.Task };
        Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        try
        {
            await fixture.Member.JoinAsync(CreateInitialUpdate());
            await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:0");

            await GetWorkerTask(fixture.Member).WaitAsync(TimeSpan.FromSeconds(30));
            release.SetResult();

            await Assert.That(await listener.NextAsync()).IsEqualTo("lost sub:0");
        }
        finally
        {
            release.TrySetResult();
            await fixture.DisposeMemberAndMetadataAsync();
        }
    }

    [Test]
    public async Task AssignmentListener_SteadyHeartbeatDeliversNothing()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0)]));
        connection.EnqueueHeartbeat(Success(epoch: 1));
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0, 1)]));
        var listener = new RecordingAssignmentListener();
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();

        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate());
        await fixture.Member.UpdateAsync(new StreamsGroupMemberUpdate());

        // Delivery is in order, so the next event is the second update's, not one for the steady heartbeat.
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub:1");
    }

    [Test]
    public async Task AssignmentListener_CloseCancelsTheRunningCallbackAndWaitsForIt()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0)]));
        connection.EnqueueHeartbeat(Success(epoch: 1));
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new RecordingAssignmentListener
        {
            OnAssigned = async (_, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    returned.SetResult();
                }
            }
        };
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();

        await fixture.Member.CloseAsync();

        await Assert.That(returned.Task.IsCompleted).IsTrue();
    }

    [Test]
    public async Task AssignmentListener_FailedCloseStillWaitsForTheRunningCallback()
    {
        var connection = new ScriptedConnection();
        connection.EnqueueHeartbeat(Success(epoch: 1, active: [TaskIds("sub", 0)]));
        connection.EnqueueHeartbeat(Task.FromException<StreamsGroupHeartbeatResponse>(
            new NotSupportedException("terminal heartbeat failed")));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new RecordingAssignmentListener
        {
            OnAssigned = async (_, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancelled.SetResult();
                    await release.Task;
                    throw;
                }
            }
        };
        await using Fixture fixture = CreateFixture(connection, assignmentListener: listener);
        await fixture.Member.JoinAsync(CreateInitialUpdate());
        await listener.NextAsync();

        Task close = fixture.Member.CloseAsync().AsTask();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(close.IsCompleted).IsFalse();
        release.SetResult();
        await Assert.ThrowsAsync<NotSupportedException>(() => close);
    }

    private sealed class RecordingAssignmentListener : IStreamsGroupAssignmentListener
    {
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        private readonly Channel<bool> _completed = Channel.CreateUnbounded<bool>();

        public Func<StreamsGroupAssignment, CancellationToken, Task>? OnAssigned
        {
            get; init;
        }
        public Func<StreamsGroupAssignment, CancellationToken, Task>? OnRevoked
        {
            get; init;
        }

        public ValueTask OnTasksAssignedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return RecordAsync("assigned", tasks, OnAssigned, cancellationToken);
        }

        public ValueTask OnTasksRevokedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return RecordAsync("revoked", tasks, OnRevoked, cancellationToken);
        }

        public ValueTask OnTasksLostAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return RecordAsync("lost", tasks, null, cancellationToken);
        }

        public async Task<string> NextAsync()
        {
            return await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }

        public async Task CallbackCompletedAsync()
        {
            await _completed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }

        private async ValueTask RecordAsync(
            string kind,
            StreamsGroupAssignment tasks,
            Func<StreamsGroupAssignment, CancellationToken, Task>? callback,
            CancellationToken cancellationToken)
        {
            IEnumerable<string> parts = tasks.ActiveTasks.Concat(tasks.StandbyTasks).Concat(tasks.WarmupTasks)
                .Select(static set => $"{set.SubtopologyId}:{string.Join(',', set.Partitions)}");
            _events.Writer.TryWrite($"{kind} {string.Join(' ', parts)}");
            if (callback is not null)
            {
                await callback(tasks, cancellationToken);
            }

            _completed.Writer.TryWrite(true);
        }
    }

    private static StreamsGroupHeartbeatResponse CoordinatorError(ErrorCode errorCode)
    {
        return new StreamsGroupHeartbeatResponse { ErrorCode = errorCode, MemberId = "member-1" };
    }

    private static Fixture CreateFixture(
        ScriptedConnection connection,
        string? instanceId = null,
        short? brokerHeartbeatMaxVersion = null,
        ILogger? logger = null,
        IStreamsGroupAssignmentListener? assignmentListener = null,
        TimeSpan? rebalanceTimeout = null)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.SetApiVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.StreamsGroupHeartbeat,
            StreamsGroupHeartbeatRequest.LowestSupportedVersion,
            brokerHeartbeatMaxVersion ?? StreamsGroupHeartbeatRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            OffsetCommitRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.StreamsGroupTopologyDescriptionUpdate,
            StreamsGroupTopologyDescriptionUpdateRequest.LowestSupportedVersion,
            StreamsGroupTopologyDescriptionUpdateRequest.HighestSupportedVersion);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = []
        });
        var member = new StreamsGroupMember(
            new StreamsGroupMemberOptions
            {
                GroupId = "streams-group",
                InstanceId = instanceId,
                RackId = "rack-a",
                RebalanceTimeout = rebalanceTimeout ?? TimeSpan.FromSeconds(30),
                AssignmentListener = assignmentListener
            },
            pool,
            metadataManager,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            logger: logger);
        member.MarkInitializedForTesting();
        return new Fixture(member, metadataManager);
    }

    private static StreamsGroupMemberUpdate CreateInitialUpdate(
        int topologyEpoch = 0,
        StreamsGroupTopologyDescription? description = null)
    {
        return new()
        {
            EndpointInformationEpoch = 0,
            Topology = CreateTopology(topologyEpoch, description),
            ActiveTasks = [],
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = "process-1",
            ClientTags = [],
            TaskOffsets = [],
            TaskEndOffsets = []
        };
    }

    private static StreamsGroupTopology CreateTopology(
        int epoch,
        StreamsGroupTopologyDescription? description = null)
    {
        return new()
        {
            Epoch = epoch,
            Subtopologies = [],
            Description = description
        };
    }

    private static StreamsGroupTopologyDescription CreateDescription(string sourceTopic = "input")
    {
        return new()
        {
            Subtopologies =
            [
                new StreamsGroupTopologyDescriptionSubtopology
                {
                    SubtopologyId = "0",
                    Nodes =
                    [
                        new StreamsGroupTopologyNode
                        {
                            Name = "source",
                            NodeType = StreamsGroupTopologyNodeType.Source,
                            SourceTopics = [sourceTopic],
                            Stores = [],
                            Successors = ["sink"]
                        },
                        new StreamsGroupTopologyNode
                        {
                            Name = "sink",
                            NodeType = StreamsGroupTopologyNodeType.Sink,
                            SourceTopics = [],
                            SinkTopic = "output",
                            Stores = [],
                            Successors = []
                        }
                    ]
                }
            ],
            GlobalStores =
            [
                new StreamsGroupGlobalStore
                {
                    Source = new StreamsGroupTopologyNode
                    {
                        Name = "global-source",
                        NodeType = StreamsGroupTopologyNodeType.Source,
                        SourceTopics = ["global-input"],
                        Stores = [],
                        Successors = ["global-processor"]
                    },
                    Processor = new StreamsGroupTopologyNode
                    {
                        Name = "global-processor",
                        NodeType = StreamsGroupTopologyNodeType.Processor,
                        SourceTopics = [],
                        Stores = ["global-store"],
                        Successors = []
                    }
                }
            ]
        };
    }

    private static StreamsGroupHeartbeatResponse RequiresDescription(StreamsGroupHeartbeatResponse response)
    {
        return new()
        {
            ErrorCode = response.ErrorCode,
            MemberId = response.MemberId,
            MemberEpoch = response.MemberEpoch,
            HeartbeatIntervalMs = response.HeartbeatIntervalMs,
            ActiveTasks = response.ActiveTasks,
            TopologyDescriptionRequired = true
        };
    }

    private static StreamsGroupTopologyDescriptionUpdateResponse PublicationResponse(ErrorCode errorCode)
    {
        return new()
        {
            ErrorCode = errorCode
        };
    }

    private static Task? GetPublicationTask(StreamsGroupMember member)
    {
        object? publication = s_topologyDescriptionPublicationField.GetValue(member);
        return publication is null
            ? null
            : (Task)publication.GetType().GetProperty("Task")!.GetValue(publication)!;
    }

    private static StreamsGroupHeartbeatTaskIds TaskIds(string id, params int[] partitions)
    {
        return new()
        {
            SubtopologyId = id,
            Partitions = partitions
        };
    }

    private static StreamsGroupHeartbeatResponse Success(
        int epoch,
        int heartbeatIntervalMs = 60_000,
        IReadOnlyList<StreamsGroupHeartbeatTaskIds>? active = null)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = epoch,
            HeartbeatIntervalMs = heartbeatIntervalMs,
            ActiveTasks = active
        };
    }

    private static readonly FieldInfo s_heartbeatTimerField = GetMemberField("_heartbeatTimer");
    private static readonly FieldInfo s_heartbeatIntervalMsField = GetMemberField("_heartbeatIntervalMs");
    private static readonly FieldInfo s_coordinatorIdField = GetMemberField("_coordinatorId");
    private static readonly FieldInfo s_commandsField = GetMemberField("_commands");
    private static readonly FieldInfo s_workerTaskField = GetMemberField("_workerTask");
    private static readonly FieldInfo s_topologyDescriptionPublicationField =
        GetMemberField("_topologyDescriptionPublication");
    private static readonly MethodInfo s_processBackgroundHeartbeatMethod = typeof(StreamsGroupMember).GetMethod(
        "ProcessBackgroundHeartbeatAsync",
        BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_queueHeartbeatMethod = typeof(StreamsGroupMember).GetMethod(
        "QueueHeartbeat",
        BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void StopHeartbeatTimer(StreamsGroupMember member)
    {
        ((Timer)s_heartbeatTimerField.GetValue(member)!).Change(Timeout.Infinite, Timeout.Infinite);
    }

    private static void SetHeartbeatIntervalMs(StreamsGroupMember member, int value)
    {
        s_heartbeatIntervalMsField.SetValue(member, value);
    }

    private static bool QueueHeartbeat(StreamsGroupMember member)
    {
        return (bool)s_queueHeartbeatMethod.Invoke(member, null)!;
    }

    private static Task GetWorkerTask(StreamsGroupMember member)
    {
        return (Task)s_workerTaskField.GetValue(member)!;
    }

    private static ValueTask InvokeBackgroundHeartbeatAsync(StreamsGroupMember member)
    {
        return (ValueTask)s_processBackgroundHeartbeatMethod.Invoke(member, null)!;
    }

    private static bool CompleteCommandWriter(StreamsGroupMember member)
    {
        object channel = s_commandsField.GetValue(member)!;
        PropertyInfo writerProperty = s_commandsField.FieldType.GetProperty("Writer")!;
        object writer = writerProperty.GetValue(channel)!;
        MethodInfo tryComplete = writerProperty.PropertyType.GetMethod("TryComplete")!;
        return (bool)tryComplete.Invoke(writer, [null])!;
    }

    private static FieldInfo GetMemberField(string name)
    {
        return typeof(StreamsGroupMember).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic)!;
    }

    private sealed class Fixture(
        StreamsGroupMember member,
        MetadataManager metadataManager) : IAsyncDisposable
    {
        public StreamsGroupMember Member
        {
            get;
        } = member;

        public void SetBrokers(bool available)
        {
            metadataManager.Metadata.Update(new MetadataResponse
            {
                Brokers = available
                    ? [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }]
                    : [],
                Topics = []
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (!Member.Snapshot.IsClosed)
            {
                await Member.CloseAsync(new StreamsGroupCloseOptions
                {
                    GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup
                });
            }

            await Member.DisposeAsync();
            await metadataManager.DisposeAsync();
        }

        public async ValueTask DisposeMemberAndMetadataAsync()
        {
            await Member.DisposeAsync();
            await metadataManager.DisposeAsync();
        }
    }

    private sealed class ScriptedConnection : IKafkaConnection, IKafkaRequestWriteObserverConnection
    {
        private readonly Queue<Task<FindCoordinatorResponse>> _findCoordinatorResponses = new();
        private readonly Queue<Func<Task<StreamsGroupHeartbeatResponse>>> _heartbeatResponses = new();
        private readonly Queue<Exception> _preWriteHeartbeatFailures = new();
        private readonly ConcurrentQueue<Func<CancellationToken, Task<StreamsGroupTopologyDescriptionUpdateResponse>>>
            _publicationResponses = new();
        private int _publicationAttemptCount;

        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public int FindCoordinatorRequestCount
        {
            get; private set;
        }
        public List<StreamsGroupHeartbeatRequest> HeartbeatRequests
        {
            get;
        } = [];
        public List<short> HeartbeatApiVersions
        {
            get;
        } = [];
        public TaskCompletionSource FirstHeartbeatStarted
        {
            get;
        } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondHeartbeatStarted
        {
            get;
        } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondHeartbeatCompleted
        {
            get;
        } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ThirdHeartbeatStarted
        {
            get;
        } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<PublicationAttempt> PublicationAttempts
        {
            get;
        } =
            Channel.CreateUnbounded<PublicationAttempt>();
        public int PublicationAttemptCount => Volatile.Read(ref _publicationAttemptCount);

        public void EnqueuePublication(StreamsGroupTopologyDescriptionUpdateResponse response)
        {
            _publicationResponses.Enqueue(_ => Task.FromResult(response));
        }

        public void EnqueuePublication(
            Func<CancellationToken, Task<StreamsGroupTopologyDescriptionUpdateResponse>> response)
        {
            _publicationResponses.Enqueue(response);
        }

        public List<OffsetCommitRequest> OffsetCommitRequests
        {
            get;
        } = [];
        public List<short> OffsetCommitApiVersions
        {
            get;
        } = [];
        private readonly Queue<ErrorCode> _offsetCommitErrors = new();

        public void EnqueueOffsetCommitError(ErrorCode error)
        {
            _offsetCommitErrors.Enqueue(error);
        }

        public void EnqueueFindCoordinator(FindCoordinatorResponse response)
        {
            _findCoordinatorResponses.Enqueue(Task.FromResult(response));
        }

        public void EnqueueFindCoordinator(Task<FindCoordinatorResponse> response)
        {
            _findCoordinatorResponses.Enqueue(response);
        }

        public void EnqueueHeartbeat(StreamsGroupHeartbeatResponse response)
        {
            _heartbeatResponses.Enqueue(() => Task.FromResult(response));
        }

        public void EnqueueHeartbeat(Task<StreamsGroupHeartbeatResponse> response)
        {
            _heartbeatResponses.Enqueue(() => response);
        }

        public void EnqueueHeartbeat(Func<Task<StreamsGroupHeartbeatResponse>> response)
        {
            _heartbeatResponses.Enqueue(response);
        }

        // Creates the faulted task only when a heartbeat uses it: one that stays in the queue
        // would be reported as an unobserved task exception.
        public void EnqueueHeartbeatFailure(Exception exception)
        {
            _heartbeatResponses.Enqueue(() => Task.FromException<StreamsGroupHeartbeatResponse>(exception));
        }

        public void EnqueuePreWriteHeartbeatFailure(Exception exception)
        {
            _preWriteHeartbeatFailures.Enqueue(exception);
        }

        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is StreamsGroupHeartbeatRequest && _preWriteHeartbeatFailures.TryDequeue(out Exception? exception))
            {
                return ValueTask.FromException<TResponse>(exception);
            }

            requestWriteStarted();
            return SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public async ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is FindCoordinatorRequest)
            {
                FindCoordinatorRequestCount++;
                FindCoordinatorResponse response = _findCoordinatorResponses.Count == 0
                    ? SuccessfulCoordinator()
                    : await _findCoordinatorResponses.Dequeue().WaitAsync(cancellationToken);
                return (TResponse)(IKafkaResponse)response;
            }

            if (request is StreamsGroupTopologyDescriptionUpdateRequest publication)
            {
                Interlocked.Increment(ref _publicationAttemptCount);
                var attempt = new PublicationAttempt(publication, apiVersion, cancellationToken);
                PublicationAttempts.Writer.TryWrite(attempt);
                try
                {
                    if (!_publicationResponses.TryDequeue(out Func<CancellationToken, Task<StreamsGroupTopologyDescriptionUpdateResponse>>? respond))
                    {
                        throw new InvalidOperationException("No scripted topology description response.");
                    }

                    StreamsGroupTopologyDescriptionUpdateResponse response = await respond(cancellationToken).WaitAsync(cancellationToken);
                    return (TResponse)(IKafkaResponse)response;
                }
                finally
                {
                    attempt.Completed.TrySetResult();
                }
            }

            if (request is OffsetCommitRequest offsetCommit)
            {
                OffsetCommitRequests.Add(offsetCommit);
                OffsetCommitApiVersions.Add(apiVersion);
                ErrorCode error = _offsetCommitErrors.Count == 0 ? ErrorCode.None : _offsetCommitErrors.Dequeue();
                return (TResponse)(IKafkaResponse)new OffsetCommitResponse
                {
                    Topics = offsetCommit.Topics.Select(topic => new OffsetCommitResponseTopic
                    {
                        Name = topic.Name,
                        Partitions = topic.Partitions.Select(partition => new OffsetCommitResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = error
                        }).ToArray()
                    }).ToArray()
                };
            }

            if (request is StreamsGroupHeartbeatRequest heartbeat)
            {
                HeartbeatRequests.Add(heartbeat);
                HeartbeatApiVersions.Add(apiVersion);
                if (HeartbeatRequests.Count == 1)
                {
                    FirstHeartbeatStarted.TrySetResult();
                }

                if (HeartbeatRequests.Count == 2)
                {
                    SecondHeartbeatStarted.TrySetResult();
                }

                if (HeartbeatRequests.Count == 3)
                {
                    ThirdHeartbeatStarted.TrySetResult();
                }

                try
                {
                    StreamsGroupHeartbeatResponse response = await _heartbeatResponses.Dequeue()().WaitAsync(cancellationToken);
                    return (TResponse)(IKafkaResponse)response;
                }
                finally
                {
                    if (HeartbeatRequests.Count == 2)
                    {
                        SecondHeartbeatCompleted.TrySetResult();
                    }
                }
            }

            throw new NotSupportedException(typeof(TRequest).Name);
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(TRequest request, short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(TRequest request, short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request,
            short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request,
            short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        internal sealed record PublicationAttempt(
            StreamsGroupTopologyDescriptionUpdateRequest Request,
            short Version,
            CancellationToken CancellationToken)
        {
            public TaskCompletionSource Completed
            {
                get;
            } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal static FindCoordinatorResponse SuccessfulCoordinator()
        {
            return new()
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "streams-group",
                        NodeId = 1,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            };
        }
    }
}
