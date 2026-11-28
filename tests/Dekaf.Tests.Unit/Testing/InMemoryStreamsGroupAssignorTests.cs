using Dekaf.Streams;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryStreamsGroupAssignorTests
{
    [Test]
    public async Task Join_SingleMemberGetsEveryTaskAndDistinctMemberIds()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        await using InMemoryStreamsGroupMember other = await JoinAsync(cluster, "other-group");

        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:1", "sub-0:2", "sub-0:3"]);
        await Assert.That(Tasks(other)).IsEquivalentTo(["sub-0:0", "sub-0:1", "sub-0:2", "sub-0:3"]);
        await Assert.That(first.Snapshot.MemberId).IsNotNull();
    }

    [Test]
    public async Task Join_SecondMemberSplitsActiveTasks()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        int firstEpoch = first.Snapshot.MemberEpoch;

        await using var second = new InMemoryStreamsGroupMember(cluster, Options("streams-group"));
        await second.InitializeAsync();
        StreamsGroupHeartbeatResult joinResult = await second.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });

        await Assert.That(second.Snapshot.MemberId).IsNotEqualTo(first.Snapshot.MemberId);
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2"]);
        await Assert.That(Tasks(second)).IsEquivalentTo(["sub-0:1", "sub-0:3"]);
        await Assert.That(joinResult.ActiveTasks![0].Partitions).IsEquivalentTo([1, 3]);
        await Assert.That(first.Snapshot.MemberEpoch).IsGreaterThan(firstEpoch);

        StreamsGroupHeartbeatResult firstHeartbeat = await first.UpdateAsync(new StreamsGroupMemberUpdate());
        StreamsGroupHeartbeatResult repeatHeartbeat = await first.UpdateAsync(new StreamsGroupMemberUpdate());
        await Assert.That(firstHeartbeat.ActiveTasks![0].Partitions).IsEquivalentTo([0, 2]);
        await Assert.That(repeatHeartbeat.ActiveTasks).IsNull();
    }

    [Test]
    public async Task Leave_MovesTasksToRemainingMembers()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        InMemoryStreamsGroupMember second = await JoinAsync(cluster, "streams-group");
        await using InMemoryStreamsGroupMember third = await JoinAsync(cluster, "streams-group");
        await Assert.That(Tasks(second)).IsEquivalentTo(["sub-0:1"]);

        await second.CloseAsync();

        await Assert.That(second.Snapshot.IsJoined).IsFalse();
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2"]);
        await Assert.That(Tasks(third)).IsEquivalentTo(["sub-0:1", "sub-0:3"]);
        StreamsGroupHeartbeatResult heartbeat = await third.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
        {
            TaskOffsets = [],
            TaskEndOffsets = []
        });
        await Assert.That(heartbeat.ActiveTasks![0].Partitions).IsEquivalentTo([1, 3]);
    }

    [Test]
    public async Task StaticMember_KeepsTasksWhileAwayAndReclaimsThemOnRejoin()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        InMemoryStreamsGroupMember staticMember = await JoinAsync(cluster, "streams-group", instanceId: "static-a");
        string? memberId = staticMember.Snapshot.MemberId;

        await staticMember.CloseAsync();
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2"]);

        await using InMemoryStreamsGroupMember replacement = await JoinAsync(cluster, "streams-group", instanceId: "static-a");
        await Assert.That(replacement.Snapshot.MemberId).IsEqualTo(memberId);
        await Assert.That(Tasks(replacement)).IsEquivalentTo(["sub-0:1", "sub-0:3"]);
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2"]);
    }

    [Test]
    public async Task StaticMember_ClosedMemberKeepsItsPlaceWhenAnotherMemberLeaves()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        InMemoryStreamsGroupMember staticMember = await JoinAsync(cluster, "streams-group", instanceId: "static-a");
        InMemoryStreamsGroupMember third = await JoinAsync(cluster, "streams-group");
        await Assert.That(Tasks(staticMember)).IsEquivalentTo(["sub-0:1"]);

        await staticMember.CloseAsync();
        await third.CloseAsync();

        await Assert.That(Tasks(staticMember)).IsEquivalentTo(["sub-0:1", "sub-0:3"]);
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2"]);
    }

    [Test]
    public async Task StaticMember_ReplacementMovesNoTasksAfterMembershipChangedWhileAway()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        InMemoryStreamsGroupMember staticMember = await JoinAsync(cluster, "streams-group", instanceId: "static-a");
        await staticMember.CloseAsync();
        await using InMemoryStreamsGroupMember third = await JoinAsync(cluster, "streams-group");
        await Assert.That(Tasks(staticMember)).IsEquivalentTo(["sub-0:1"]);

        await using InMemoryStreamsGroupMember replacement = await JoinAsync(cluster, "streams-group", instanceId: "static-a");
        await replacement.UpdateAsync(new StreamsGroupMemberUpdate());

        await Assert.That(Tasks(replacement)).IsEquivalentTo(["sub-0:1"]);
        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:3"]);
        await Assert.That(Tasks(third)).IsEquivalentTo(["sub-0:2"]);
    }

    [Test]
    public async Task DynamicMember_RemainInGroupCloseReleasesItsTasks()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember first = await JoinAsync(cluster, "streams-group");
        InMemoryStreamsGroupMember second = await JoinAsync(cluster, "streams-group");

        await second.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup
        });

        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:1", "sub-0:2", "sub-0:3"]);
        await Assert.That(second.Snapshot.IsJoined).IsFalse();
        await Assert.That(second.Snapshot.MemberId).IsNull();
        await Assert.That(async () => await second.CommitOffsetsAsync([new TopicPartitionOffset("orders", 0, 1)]))
            .Throws<Dekaf.Errors.GroupException>();
    }

    [Test]
    public async Task Join_RoundRobinContinuesAcrossSubtopologiesAndUsesLargestSourcePartitionCount()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        cluster.CreateTopic("wide", partitionCount: 3);
        var topology = new StreamsGroupTopology
        {
            Epoch = 1,
            Subtopologies =
            [
                Subtopology("sub-0", sourceTopics: ["input", "wide"]),
                Subtopology("sub-1", sourceTopics: [], repartitionSourceTopics: [
                    new StreamsGroupTopicInfo { Name = "absent-repartition", Partitions = 3, TopicConfigs = [] }
                ])
            ]
        };

        await using var first = new InMemoryStreamsGroupMember(cluster, Options("streams-group"));
        await first.InitializeAsync();
        await first.JoinAsync(new StreamsGroupMemberUpdate { Topology = topology });
        await using var second = new InMemoryStreamsGroupMember(cluster, Options("streams-group"));
        await second.InitializeAsync();
        await second.JoinAsync(new StreamsGroupMemberUpdate { Topology = topology });

        await Assert.That(Tasks(first)).IsEquivalentTo(["sub-0:0", "sub-0:2", "sub-1:0", "sub-1:2"]);
        await Assert.That(Tasks(second)).IsEquivalentTo(["sub-0:1", "sub-0:3", "sub-1:1"]);
        await Assert.That(first.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(first.Snapshot.Assignment.WarmupTasks).IsEmpty();
        await Assert.That(second.Snapshot.Assignment.StandbyTasks).IsEmpty();
        await Assert.That(second.Snapshot.Assignment.WarmupTasks).IsEmpty();
    }

    [Test]
    public async Task Heartbeat_ReassignsAfterSourcePartitionsGrow()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryStreamsGroupMember member = await JoinAsync(cluster, "streams-group");

        cluster.CreatePartitions("input", 5);
        StreamsGroupHeartbeatResult heartbeat = await member.UpdateAsync(new StreamsGroupMemberUpdate());

        await Assert.That(heartbeat.ActiveTasks![0].Partitions).IsEquivalentTo([0, 1, 2, 3, 4]);
    }

    [Test]
    public async Task Join_IgnoresCallerReportedTasks()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var member = new InMemoryStreamsGroupMember(cluster, Options("streams-group"));
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(),
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub-0", Partitions = [9] }]
        });

        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "other", Partitions = [7] }]
        });

        await Assert.That(Tasks(member)).IsEquivalentTo(["sub-0:0", "sub-0:1", "sub-0:2", "sub-0:3"]);
    }

    [Test]
    public async Task AssignmentListener_SeesTasksMovedByAnotherMembersJoinAndLeave()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        var listener = new RecordingListener();
        var first = new InMemoryStreamsGroupMember(
            cluster,
            new StreamsGroupMemberOptions { GroupId = "streams-group", AssignmentListener = listener });
        await using InMemoryStreamsGroupMember _ = first;
        await first.InitializeAsync();
        await first.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub-0:0,1,2,3");

        InMemoryStreamsGroupMember second = await JoinAsync(cluster, "streams-group");
        await Assert.That(await listener.NextAsync()).IsEqualTo("revoked sub-0:1,3");

        await second.CloseAsync();
        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub-0:1,3");
    }

    [Test]
    public async Task AssignmentListener_WithoutClusterSeesCallerReportedTasks()
    {
        var listener = new RecordingListener();
        await using var member = new InMemoryStreamsGroupMember(
            new StreamsGroupMemberOptions { GroupId = "streams-group", AssignmentListener = listener });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });

        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub-0", Partitions = [2] }]
        });

        await Assert.That(await listener.NextAsync()).IsEqualTo("assigned sub-0:2");
    }

    [Test]
    public async Task AssignmentListener_CloseCancellationStopsWaitingForTheRunningCallback()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new BlockingListener(started, release.Task);
        await using var member = new InMemoryStreamsGroupMember(
            new StreamsGroupMemberOptions { GroupId = "streams-group", AssignmentListener = listener });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = [new StreamsGroupTaskSet { SubtopologyId = "sub-0", Partitions = [2] }]
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var cts = new CancellationTokenSource();
        try
        {
            Task close = member.CloseAsync(cts.Token).AsTask();
            await Assert.That(close.IsCompleted).IsFalse();

            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => close.WaitAsync(TimeSpan.FromSeconds(30)));

            // A repeated close still waits for the callback, and finishes once it returns.
            Task secondClose = member.CloseAsync().AsTask();
            await Assert.That(secondClose.IsCompleted).IsFalse();
            release.SetResult();
            await secondClose.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            // A failed assertion must not leave disposal waiting on the blocked callback.
            release.TrySetResult();
        }
    }

    private sealed class BlockingListener(TaskCompletionSource started, Task release) : IStreamsGroupAssignmentListener
    {
        public async ValueTask OnTasksAssignedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release;
        }

        public ValueTask OnTasksRevokedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnTasksLostAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingListener : IStreamsGroupAssignmentListener
    {
        private readonly System.Threading.Channels.Channel<string> _events =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        public ValueTask OnTasksAssignedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return Record("assigned", tasks);
        }

        public ValueTask OnTasksRevokedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return Record("revoked", tasks);
        }

        public ValueTask OnTasksLostAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return Record("lost", tasks);
        }

        public async Task<string> NextAsync()
        {
            return await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }

        private ValueTask Record(string kind, StreamsGroupAssignment tasks)
        {
            IEnumerable<string> parts = tasks.ActiveTasks.Select(static set => $"{set.SubtopologyId}:{string.Join(',', set.Partitions)}");
            _events.Writer.TryWrite($"{kind} {string.Join(' ', parts)}");
            return ValueTask.CompletedTask;
        }
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input", partitionCount: 4);
        return cluster;
    }

    private static async Task<InMemoryStreamsGroupMember> JoinAsync(
        InMemoryKafkaCluster cluster,
        string groupId,
        string? instanceId = null)
    {
        var member = new InMemoryStreamsGroupMember(cluster, Options(groupId, instanceId));
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        return member;
    }

    private static StreamsGroupMemberOptions Options(string groupId, string? instanceId = null)
    {
        return new()
        {
            GroupId = groupId,
            InstanceId = instanceId
        };
    }

    private static string[] Tasks(InMemoryStreamsGroupMember member)
    {
        var tasks = new List<string>();
        foreach (StreamsGroupTaskSet taskSet in member.Snapshot.Assignment.ActiveTasks)
        {
            foreach (int partition in taskSet.Partitions)
            {
                tasks.Add($"{taskSet.SubtopologyId}:{partition}");
            }
        }

        return tasks.ToArray();
    }

    private static StreamsGroupTopology CreateTopology()
    {
        return new()
        {
            Epoch = 1,
            Subtopologies = [Subtopology("sub-0", sourceTopics: ["input"])]
        };
    }

    private static StreamsGroupSubtopology Subtopology(
        string id,
        string[] sourceTopics,
        StreamsGroupTopicInfo[]? repartitionSourceTopics = null)
    {
        return new()
        {
            SubtopologyId = id,
            SourceTopics = sourceTopics,
            SourceTopicRegex = [],
            StateChangelogTopics = [],
            RepartitionSinkTopics = [],
            RepartitionSourceTopics = repartitionSourceTopics ?? [],
            CopartitionGroups = []
        };
    }
}
