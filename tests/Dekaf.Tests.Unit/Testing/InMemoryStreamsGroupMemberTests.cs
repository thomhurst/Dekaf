using Dekaf.Streams;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryStreamsGroupMemberTests
{
    [Test]
    [Arguments(1L)]
    [Arguments(21_474_836_480_000L)]
    public async Task Constructor_RejectsUnrepresentableRebalanceTimeout(long ticks)
    {
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new InMemoryStreamsGroupMember(new StreamsGroupMemberOptions
            {
                GroupId = "streams-group",
                RebalanceTimeout = TimeSpan.FromTicks(ticks)
            }));

        await Assert.That(exception.ParamName).IsEqualTo("options");
    }

    [Test]
    public async Task JoinAsync_WithoutTopologyThrowsArgumentException()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();

        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            member.JoinAsync(new StreamsGroupMemberUpdate()));

        await Assert.That(exception.ParamName).IsEqualTo("initialState");
        await Assert.That(member.Snapshot.IsJoined).IsFalse();
    }

    [Test]
    public async Task JoinAsync_IgnoresCallerAssignment()
    {
        await using var member = new InMemoryStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = "streams-group",
            InstanceId = "instance-a",
            RackId = "rack-a"
        });
        await member.InitializeAsync();
        StreamsGroupTaskSet[] activeTasks = new[]
        {
            new StreamsGroupTaskSet { SubtopologyId = "sub-0", Partitions = [0, 1] }
        };
        var update = new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 7,
            Topology = CreateTopology(),
            ActiveTasks = activeTasks,
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = "process-a",
            UserEndpoint = new StreamsGroupEndpoint { Host = "localhost", Port = 8080 },
            ClientTags = [new StreamsGroupKeyValue { Key = "zone", Value = "a" }],
            TaskOffsets = [new StreamsGroupTaskOffset { SubtopologyId = "sub-0", Partition = 0, Offset = 10 }],
            TaskEndOffsets = [new StreamsGroupTaskOffset { SubtopologyId = "sub-0", Partition = 0, Offset = 20 }]
        };

        StreamsGroupHeartbeatResult result = await member.JoinAsync(update);

        await Assert.That(member.GroupId).IsEqualTo("streams-group");
        await Assert.That(member.InstanceId).IsEqualTo("instance-a");
        await Assert.That(member.LastUpdate).IsSameReferenceAs(update);
        await Assert.That(result.MemberEpoch).IsEqualTo(1);
        await Assert.That(result.ActiveTasks).IsNull();
        await Assert.That(result.StandbyTasks).IsNull();
        await Assert.That(result.WarmupTasks).IsNull();
        await Assert.That(member.Snapshot.IsJoined).IsTrue();
        await Assert.That(member.Snapshot.IsClosed).IsFalse();
        await Assert.That(member.Snapshot.EndpointInformationEpoch).IsEqualTo(7);
        await Assert.That(member.Snapshot.Assignment.ActiveTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task UpdateAndReportOffsets_PreserveUnchangedAssignment()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology()
        });
        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub-0", Partitions = [2] }],
            StandbyTasks = [],
            WarmupTasks = []
        });

        StreamsGroupHeartbeatResult updateResult = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            EndpointInformationEpoch = 3,
            ClientTags = [new StreamsGroupKeyValue { Key = "build", Value = "42" }]
        });
        var report = new StreamsGroupTaskOffsetReport
        {
            TaskOffsets = [new StreamsGroupTaskOffset { SubtopologyId = "sub-0", Partition = 2, Offset = 5 }],
            TaskEndOffsets = [new StreamsGroupTaskOffset { SubtopologyId = "sub-0", Partition = 2, Offset = 8 }]
        };
        StreamsGroupHeartbeatResult reportResult = await member.ReportTaskOffsetsAsync(report);

        await Assert.That(updateResult.ActiveTasks).IsNull();
        await Assert.That(member.Snapshot.Assignment.ActiveTasks[0].Partitions).IsEquivalentTo([2]);
        await Assert.That(member.Snapshot.EndpointInformationEpoch).IsEqualTo(3);
        await Assert.That(member.LastTaskOffsetReport).IsSameReferenceAs(report);
        await Assert.That(reportResult.ActiveTasks).IsNull();
    }

    [Test]
    public async Task UpdateAsync_TopologyRejoinClearsOmittedAssignment()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology()
        });
        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "active", Partitions = [0] }],
            StandbyTasks = [new StreamsGroupTaskSet { SubtopologyId = "standby", Partitions = [1] }],
            WarmupTasks = [new StreamsGroupTaskSet { SubtopologyId = "warmup", Partitions = [2] }]
        });
        await Assert.That(member.Snapshot.Assignment.ActiveTasks).IsNotEmpty();

        StreamsGroupHeartbeatResult result = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology()
        });

        await Assert.That(result.ActiveTasks).IsNull();
        await Assert.That(result.StandbyTasks).IsNull();
        await Assert.That(result.WarmupTasks).IsNull();
        await Assert.That(member.Snapshot.Assignment.ActiveTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task UpdateAsync_TopologyRejoinIgnoresSuppliedAssignment()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(),
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "initial", Partitions = [0] }]
        });

        StreamsGroupHeartbeatResult result = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(),
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "active", Partitions = [1] }],
            StandbyTasks = [new StreamsGroupTaskSet { SubtopologyId = "standby", Partitions = [2] }],
            WarmupTasks = [new StreamsGroupTaskSet { SubtopologyId = "warmup", Partitions = [3] }]
        });

        await Assert.That(result.ActiveTasks).IsNull();
        await Assert.That(result.StandbyTasks).IsNull();
        await Assert.That(result.WarmupTasks).IsNull();
        await Assert.That(member.Snapshot.Assignment.ActiveTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(member.Snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task UpdateAsync_DeepCopiesPublishedTaskSets()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        var activePartitions = new List<int> { 0, 1 };
        var activeTasks = new List<StreamsGroupTaskSet>
        {
            new() { SubtopologyId = "active", Partitions = activePartitions }
        };
        var standbyPartitions = new List<int> { 2, 3 };
        var standbyTasks = new List<StreamsGroupTaskSet>
        {
            new() { SubtopologyId = "standby", Partitions = standbyPartitions }
        };

        StreamsGroupHeartbeatResult updateResult = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = activeTasks,
            StandbyTasks = standbyTasks
        });

        activePartitions[0] = 99;
        activeTasks.Clear();
        standbyPartitions.Add(4);
        standbyTasks[0] = new StreamsGroupTaskSet { SubtopologyId = "replacement", Partitions = [9] };
        await Assert.That(updateResult.ActiveTasks![0].Partitions).IsEquivalentTo([0, 1]);
        await Assert.That(member.Snapshot.Assignment.ActiveTasks[0].Partitions).IsEquivalentTo([0, 1]);
        await Assert.That(updateResult.StandbyTasks![0].Partitions).IsEquivalentTo([2, 3]);
        await Assert.That(member.Snapshot.Assignment.StandbyTasks[0].Partitions).IsEquivalentTo([2, 3]);
    }

    [Test]
    [Arguments(null, StreamsGroupMembershipOperation.Default, false)]
    [Arguments("static-a", StreamsGroupMembershipOperation.Default, true)]
    [Arguments(null, StreamsGroupMembershipOperation.RemainInGroup, true)]
    [Arguments("static-a", StreamsGroupMembershipOperation.LeaveGroup, false)]
    public async Task CloseAsync_AppliesExplicitMembershipBehavior(
        string? instanceId,
        StreamsGroupMembershipOperation operation,
        bool remainsJoined)
    {
        var member = new InMemoryStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = "streams-group",
            InstanceId = instanceId
        });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        var closeOptions = new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = operation,
            ShutdownApplication = true
        };

        await member.CloseAsync(closeOptions);

        await Assert.That(member.Snapshot.IsClosed).IsTrue();
        await Assert.That(member.Snapshot.IsJoined).IsEqualTo(remainsJoined);
        await Assert.That(member.LastCloseOptions).IsSameReferenceAs(closeOptions);
        await member.DisposeAsync();
    }

    [Test]
    public async Task UpdateAsync_BeforeJoin_Throws()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        await member.InitializeAsync();

        Func<Task<StreamsGroupHeartbeatResult?>> action = async () => await member.UpdateAsync(new StreamsGroupMemberUpdate());

        await Assert.That(action).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Operations_BeforeInitialize_Throw()
    {
        await using InMemoryStreamsGroupMember member = CreateMember();
        var update = new StreamsGroupMemberUpdate { Topology = CreateTopology() };

        InvalidOperationException joinException = Assert.Throws<InvalidOperationException>(() => member.JoinAsync(update));
        InvalidOperationException updateException = Assert.Throws<InvalidOperationException>(() =>
            member.UpdateAsync(new StreamsGroupMemberUpdate()));
        InvalidOperationException reportException = Assert.Throws<InvalidOperationException>(() =>
            member.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
            {
                TaskOffsets = [],
                TaskEndOffsets = []
            }));

        const string message =
            "The Streams group member is not initialized. Call InitializeAsync() before joining.";
        await Assert.That(joinException.Message).IsEqualTo(message);
        await Assert.That(updateException.Message).IsEqualTo(message);
        await Assert.That(reportException.Message).IsEqualTo(message);
    }

    private static InMemoryStreamsGroupMember CreateMember()
    {
        return new(new StreamsGroupMemberOptions { GroupId = "streams-group" });
    }

    private static StreamsGroupTopology CreateTopology()
    {
        return new()
        {
            Epoch = 4,
            Subtopologies =
            [
                new StreamsGroupSubtopology
                {
                    SubtopologyId = "sub-0",
                    SourceTopics = ["input"],
                    SourceTopicRegex = ["input-.*"],
                    StateChangelogTopics =
                    [
                        new StreamsGroupTopicInfo
                        {
                            Name = "store-changelog",
                            Partitions = 2,
                            ReplicationFactor = 3,
                            TopicConfigs = [new StreamsGroupKeyValue { Key = "cleanup.policy", Value = "compact" }]
                        }
                    ],
                    RepartitionSinkTopics = ["sink"],
                    RepartitionSourceTopics = [],
                    CopartitionGroups =
                    [
                        new StreamsGroupCopartitionGroup
                        {
                            SourceTopics = [0],
                            SourceTopicRegex = [0],
                            RepartitionSourceTopics = []
                        }
                    ]
                }
            ]
        };
    }

    [Test]
    public async Task CommitOffsetsAsync_RecordsOffsetsOnlyWhileJoined()
    {
        await using var member = new InMemoryStreamsGroupMember(new StreamsGroupMemberOptions { GroupId = "streams-group" });
        await member.InitializeAsync();
        await Assert.That(async () => await member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 1)]))
            .Throws<Dekaf.Errors.GroupException>();

        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = new StreamsGroupTopology { Subtopologies = [] },
            ActiveTasks = [],
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = "process",
            ClientTags = []
        });
        await member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 5), new TopicPartitionOffset("orders", 1, 9)]);
        await member.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 6)]);

        await Assert.That(async () => await member.CommitOffsetsAsync(
                [new TopicPartitionOffset("orders", 0, 99)], member.Snapshot.MembershipGeneration + 1))
            .Throws<Dekaf.Errors.GroupException>();

        await Assert.That(member.CommittedOffsets[new TopicPartition("orders", 0)]).IsEqualTo(6);
        await Assert.That(member.CommittedOffsets[new TopicPartition("orders", 1)]).IsEqualTo(9);
    }
}
