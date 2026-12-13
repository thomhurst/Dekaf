using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Streams;
using static Dekaf.Admin.AdminClientStreamsGroupDescriptionExtensions;
using static Dekaf.Admin.AdminClientStreamsGroupManagementExtensions;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
[SupportsKafka(420)]
public sealed class StreamsGroupMemberIntegrationTests(KafkaTestContainer kafka)
    : KafkaIntegrationTest(kafka)
{
    // Kafka 4.3.1 rejects task offsets and static membership as not yet supported.
    // Kafka 4.4 completes the KIP-1071 lifecycle used by these gated tests.
    private const int CompleteStreamsGroupSupport = 440;

    // StreamsGroupDescribe v1, which reports the group's task assignor (KIP-1357), ships in Kafka 4.4.
    private const int AssignorNameSupport = 440;

    // Kafka 4.4.0 still answers "Topology updates are not supported yet."
    private const int TopologyUpdateSupport = 450;

    [Test]
    public async Task MemberJoinsReceivesTasksLeavesAndRejoins()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();

        StreamsGroupHeartbeatResult join = await member.JoinAsync(CreateInitialState(topic, "process-a"));

        await Assert.That(join.MemberEpoch).IsGreaterThan(0);
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await ReceiveActiveTasksAsync(admin, member, [0, 1, 2]);
        StreamsGroupAssignment assignment = member.Snapshot.Assignment;
        StreamsGroupHeartbeatResult acknowledged = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = assignment.ActiveTasks,
            StandbyTasks = assignment.StandbyTasks,
            WarmupTasks = assignment.WarmupTasks
        });
        await Assert.That(acknowledged.MemberEpoch).IsGreaterThanOrEqualTo(join.MemberEpoch);

        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> described = await admin.DescribeStreamsGroupsAsync([groupId]);
        Admin.StreamsGroupMemberDescription brokerMember = described[groupId].Members.Single();
        await Assert.That(brokerMember.MemberId).IsEqualTo(member.Snapshot.MemberId);
        await Assert.That(brokerMember.Assignment.ActiveTasks
            .SelectMany(static taskSet => taskSet.Partitions)).IsEquivalentTo([0, 1, 2], EqualityComparer<int>.Default);
        // Older coordinators negotiate StreamsGroupDescribe v0, which carries no assignor name.
        await Assert.That(described[groupId].AssignorName)
            .IsEqualTo(KafkaContainer.Version >= AssignorNameSupport ? "sticky" : null);

        string? firstMemberId = member.Snapshot.MemberId;
        await member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
        await Assert.That(member.Snapshot.IsClosed).IsTrue();
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> afterLeave = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(afterLeave[groupId].Members
            .Any(brokerGroupMember => brokerGroupMember.MemberId == firstMemberId)).IsFalse();

        await using IStreamsGroupMember replacement = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await replacement.InitializeAsync();
        await replacement.JoinAsync(CreateInitialState(topic, "process-b"));
        await Assert.That(replacement.Snapshot.MemberId).IsNotEqualTo(firstMemberId);
        await replacement.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task MemberCommitsOffsetsUnderItsOwnIdentity()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions { GroupId = groupId });
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "process-commit"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await ReceiveActiveTasksAsync(admin, member, [0, 1]);
        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = member.Snapshot.Assignment.ActiveTasks,
            StandbyTasks = [],
            WarmupTasks = []
        });

        await member.CommitOffsetsAsync([new TopicPartitionOffset(topic, 0, 5), new TopicPartitionOffset(topic, 1, 9)]);

        Admin.StreamsGroupOffsetsResult committed = (await Dekaf.Admin.AdminClientStreamsGroupManagementExtensions.ListStreamsGroupOffsetsAsync(
            admin,
            new Dictionary<string, Dekaf.Admin.ListStreamsGroupOffsetsSpec> { [groupId] = new() }))[groupId];
        await Assert.That(committed.Offsets[new TopicPartition(topic, 0)].Offset).IsEqualTo(5);
        await Assert.That(committed.Offsets[new TopicPartition(topic, 1)].Offset).IsEqualTo(9);

        // Once the member has left, its identity commits nothing.
        await member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
        await Assert.That(async () => await member.CommitOffsetsAsync([new TopicPartitionOffset(topic, 0, 6)]))
            .ThrowsException();
    }

    [Test]
    [SupportsKafka(AssignorNameSupport)]
    public async Task Kafka44SelectsAndDescribesStreamsAssignor()
    {
        const string AssignorConfig = "streams.assignor.name";
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "process-assignor"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        var group = new Dekaf.Admin.ConfigResource { Type = Dekaf.Admin.ConfigResourceType.Group, Name = groupId };

        // The test broker registers only the built-in assignor, which is also the default.
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> unselected = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(unselected[groupId].AssignorName).IsEqualTo("sticky");

        await admin.IncrementalAlterConfigsAsync(new Dictionary<Dekaf.Admin.ConfigResource, IReadOnlyList<Dekaf.Admin.ConfigAlter>>
        {
            [group] = [Dekaf.Admin.ConfigAlter.Set(AssignorConfig, "sticky")]
        });
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> selected = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(selected[groupId].AssignorName).IsEqualTo("sticky");

        KafkaException? rejected = await Assert.That(async () => await admin.IncrementalAlterConfigsAsync(
                new Dictionary<Dekaf.Admin.ConfigResource, IReadOnlyList<Dekaf.Admin.ConfigAlter>>
                {
                    [group] = [Dekaf.Admin.ConfigAlter.Set(AssignorConfig, "unregistered-assignor")]
                }))
            .Throws<KafkaException>();
        await Assert.That(rejected!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> afterRejection = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(afterRejection[groupId].AssignorName).IsEqualTo("sticky");

        await member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task Kafka44DescribeReportsTopologyDescriptionStatus()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "process-description"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();

        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> withoutDescription = await admin.DescribeStreamsGroupsAsync([groupId]);
        // The test broker has no topology-description plugin, so no description is ever stored.
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> withDescription = await admin.DescribeStreamsGroupsAsync(
            [groupId],
            new Dekaf.Admin.DescribeStreamsGroupsOptions { IncludeTopologyDescription = true });

        await Assert.That(withoutDescription[groupId].TopologyDescriptionStatus)
            .IsEqualTo(Dekaf.Admin.StreamsGroupTopologyDescriptionStatus.NotRequested);
        await Assert.That(withDescription[groupId].TopologyDescriptionStatus)
            .IsEqualTo(Dekaf.Admin.StreamsGroupTopologyDescriptionStatus.NotStored);
        await Assert.That(withDescription[groupId].TopologyDescription).IsNull();
        await Assert.That(withDescription[groupId].Members.Single().MemberId).IsEqualTo(member.Snapshot.MemberId);
        await member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task Kafka44NegotiatesHeartbeatV1ForMembership()
    {
        await using var pool = new ConnectionPool(
            "streams-heartbeat-version",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) },
            loggerFactory: null);
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
        IKafkaConnection connection = await pool.GetConnectionAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        short negotiated = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
            ApiKey.StreamsGroupHeartbeat,
            StreamsGroupHeartbeatRequest.LowestSupportedVersion,
            StreamsGroupHeartbeatRequest.HighestSupportedVersion);
        await Assert.That(negotiated).IsEqualTo((short)1);

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = $"streams-group-{Guid.NewGuid():N}"
        });
        await member.InitializeAsync();

        StreamsGroupHeartbeatResult join = await member.JoinAsync(CreateInitialState(topic, "process-v1"));

        await Assert.That(join.MemberEpoch).IsGreaterThan(0);
        await Assert.That(member.Snapshot.AcceptableRecoveryLagOffsets).IsEqualTo(join.AcceptableRecoveryLagOffsets);
        await member.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task MemberReportsTaskOffsets()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "offset-process"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await ReceiveActiveTasksAsync(admin, member, [0]);
        StreamsGroupAssignment assignment = member.Snapshot.Assignment;
        await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ActiveTasks = assignment.ActiveTasks,
            StandbyTasks = assignment.StandbyTasks,
            WarmupTasks = assignment.WarmupTasks
        });

        await member.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
        {
            TaskOffsets =
            [
                new StreamsGroupTaskOffset { SubtopologyId = "0", Partition = 0, Offset = 12 }
            ],
            TaskEndOffsets =
            [
                new StreamsGroupTaskOffset { SubtopologyId = "0", Partition = 0, Offset = 20 }
            ]
        });

        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> described = await admin.DescribeStreamsGroupsAsync([groupId]);
        Admin.StreamsGroupMemberDescription brokerMember = described[groupId].Members.Single();
        await Assert.That(brokerMember.TaskOffsets.Single().Offset).IsEqualTo(12);
        await Assert.That(brokerMember.TaskEndOffsets.Single().Offset).IsEqualTo(20);
    }

    [Test]
    [SupportsKafka(TopologyUpdateSupport, "KIP-1071 topology updates for joined members did not ship in Kafka 4.4.0; tracked in #3625")]
    public async Task TopologyEpochMustAdvanceOneAtATime()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();
        StreamsGroupHeartbeatResult joined = await member.JoinAsync(CreateInitialState(topic, "topology-process"));

        ValueTask<StreamsGroupHeartbeatResult> invalidUpdate = member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(topic, epoch: 2)
        });
        GroupException? exception = await Assert.That(async () => await invalidUpdate)
            .Throws<GroupException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.StreamsInvalidTopologyEpoch);
        await Assert.That(member.Snapshot.IsJoined).IsTrue();

        StreamsGroupHeartbeatResult updated = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(topic, epoch: 1)
        });
        await Assert.That(updated.MemberEpoch).IsGreaterThan(joined.MemberEpoch);

        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> described = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(described[groupId].Topology!.Epoch).IsEqualTo(1);
        await Assert.That(described[groupId].GroupEpoch).IsGreaterThan(1);
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task StaticMemberRestartsAndCloseWithoutLeaveExpires()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        string instanceId = $"streams-instance-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();

        await using IStreamsGroupMember first = CreateStaticMember(client, groupId, instanceId);
        await first.InitializeAsync();
        await first.JoinAsync(CreateInitialState(topic, "static-process-a"));
        string? firstMemberId = first.Snapshot.MemberId;
        await first.CloseAsync();

        await using IStreamsGroupMember restarted = CreateStaticMember(client, groupId, instanceId);
        await restarted.InitializeAsync();
        await restarted.JoinAsync(CreateInitialState(topic, "static-process-b"));
        await Assert.That(restarted.Snapshot.IsJoined).IsTrue();

        // Member IDs are client-generated (KIP-1082), so the restarted process joins with a
        // new ID. Static identity is the instance ID: the broker replaces the old member.
        string? restartedMemberId = restarted.Snapshot.MemberId;
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> replaced = await admin.DescribeStreamsGroupsAsync([groupId]);
        var staticMembers = replaced[groupId].Members
            .Where(member => member.InstanceId == instanceId)
            .ToList();
        await Assert.That(staticMembers).Count().IsEqualTo(1);
        await Assert.That(staticMembers[0].MemberId).IsEqualTo(restartedMemberId);
        await Assert.That(replaced[groupId].Members
            .Any(member => member.MemberId == firstMemberId)).IsFalse();

        await restarted.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup
        });
        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> retained = await admin.DescribeStreamsGroupsAsync([groupId]);
        await Assert.That(retained[groupId].Members
            .Any(member => member.MemberId == restartedMemberId)).IsTrue();

        await TestWait.WaitForConditionAsync(
            async () => (await admin.DescribeStreamsGroupsAsync([groupId]))[groupId].Members,
            members => members.All(member => member.MemberId != restartedMemberId),
            initialDelayMs: 250,
            description: $"Streams member {restartedMemberId} to expire from group {groupId}");

        await using IStreamsGroupMember afterCrash = CreateStaticMember(client, groupId, instanceId);
        await afterCrash.InitializeAsync();
        await afterCrash.JoinAsync(CreateInitialState(topic, "static-process-c"));
        await Assert.That(afterCrash.Snapshot.IsJoined).IsTrue();
        await afterCrash.CloseAsync(new StreamsGroupCloseOptions
        {
            GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup
        });
    }

    [Test]
    public async Task MemberRecoversAfterBrokerFencesItsEpoch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId
        });
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "fenced-process"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await ReceiveActiveTasksAsync(admin, member, [0]);
        int staleEpoch = member.Snapshot.MemberEpoch;
        string memberId = member.Snapshot.MemberId!;

        await ((StreamsGroupMember)member).SuspendHeartbeatsForTestingAsync();

        await RemoveRejoinAndFenceRawMemberAsync(groupId, memberId, staleEpoch, topic);

        StreamsGroupHeartbeatResult recovered = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "recovered-process"
        });
        await Assert.That(recovered.MemberId).IsEqualTo(memberId);
        await Assert.That(recovered.MemberEpoch).IsGreaterThan(staleEpoch);
        await Assert.That(member.Snapshot.IsJoined).IsTrue();
    }

    [Test]
    [SupportsKafka(CompleteStreamsGroupSupport)]
    public async Task StaticMemberRecoversAfterBrokerFencesItsEpoch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        string instanceId = $"streams-instance-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = CreateStaticMember(client, groupId, instanceId);
        await member.InitializeAsync();
        await member.JoinAsync(CreateInitialState(topic, "static-fenced-process"));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await ReceiveActiveTasksAsync(admin, member, [0]);
        int staleEpoch = member.Snapshot.MemberEpoch;
        string memberId = member.Snapshot.MemberId!;

        await ((StreamsGroupMember)member).SuspendHeartbeatsForTestingAsync();

        await RemoveRejoinAndFenceRawMemberAsync(groupId, memberId, staleEpoch, topic, instanceId);

        // The recovery rejoin must use epoch 0: epoch -2 would make the broker treat it as a
        // temporary static leave, and the member would silently drop out of the group.
        StreamsGroupHeartbeatResult recovered = await member.UpdateAsync(new StreamsGroupMemberUpdate
        {
            ProcessId = "static-recovered-process"
        });
        await Assert.That(recovered.MemberId).IsEqualTo(memberId);
        await Assert.That(recovered.MemberEpoch).IsGreaterThan(staleEpoch);
        await Assert.That(member.Snapshot.IsJoined).IsTrue();

        IReadOnlyDictionary<string, Admin.StreamsGroupDescription> described = await admin.DescribeStreamsGroupsAsync([groupId]);
        Admin.StreamsGroupMemberDescription brokerMember = described[groupId].Members.Single(m => m.InstanceId == instanceId);
        await Assert.That(brokerMember.MemberId).IsEqualTo(memberId);
        await Assert.That(brokerMember.MemberEpoch).IsGreaterThan(0);
    }

    [Test]
    public async Task AssignmentListenerReleasesTasksToASecondMemberWithoutPolling()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4).ConfigureAwait(false);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        var firstListener = new OwnershipListener();
        var secondListener = new OwnershipListener();
        await using IStreamsGroupMember first = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId,
            AssignmentListener = firstListener
        });
        await using IStreamsGroupMember second = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId,
            AssignmentListener = secondListener
        });
        firstListener.Member = first;
        secondListener.Member = second;
        await first.InitializeAsync();
        await second.InitializeAsync();

        await first.JoinAsync(CreateInitialState(topic, "process-a"));
        await TestWait.WaitForConditionAsync(
            () => firstListener.Owned.Length == 4,
            TimeSpan.FromSeconds(60),
            description: "first member owns every task");

        // From here on only background heartbeats and the listeners act on the first member.
        await second.JoinAsync(CreateInitialState(topic, "process-b"));
        await TestWait.WaitForConditionAsync(
            () => firstListener.Owned.Length > 0
                && secondListener.Owned.Length > 0
                && firstListener.Owned.Length + secondListener.Owned.Length == 4,
            TimeSpan.FromSeconds(90),
            description: "tasks split across both members");

        await Assert.That(firstListener.Revoked).IsGreaterThan(0);
        await Assert.That(firstListener.Owned.Intersect(secondListener.Owned)).IsEmpty();
    }

    /// <summary>Reports owned tasks back to the coordinator as each change arrives.</summary>
    private sealed class OwnershipListener : IStreamsGroupAssignmentListener
    {
        private readonly object _gate = new();
        private readonly HashSet<int> _owned = [];
        private int _revoked;

        public IStreamsGroupMember Member
        {
            get; set;
        } = null!;

        public int[] Owned
        {
            get
            {
                lock (_gate)
                {
                    return _owned.ToArray();
                }
            }
        }

        public int Revoked => Volatile.Read(ref _revoked);

        public ValueTask OnTasksAssignedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            return ReportAsync(tasks, add: true, cancellationToken);
        }

        public ValueTask OnTasksRevokedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _revoked);
            return ReportAsync(tasks, add: false, cancellationToken);
        }

        public ValueTask OnTasksLostAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _owned.Clear();
            }

            return ValueTask.CompletedTask;
        }

        private async ValueTask ReportAsync(StreamsGroupAssignment tasks, bool add, CancellationToken cancellationToken)
        {
            int[] owned;
            lock (_gate)
            {
                foreach (int partition in tasks.ActiveTasks.SelectMany(static set => set.Partitions))
                {
                    if (add)
                    {
                        _owned.Add(partition);
                    }
                    else
                    {
                        _owned.Remove(partition);
                    }
                }

                owned = _owned.Order().ToArray();
            }

            await Member.UpdateAsync(
                new StreamsGroupMemberUpdate
                {
                    ActiveTasks = owned.Length == 0
                        ? []
                        : [new StreamsGroupTaskSet { SubtopologyId = "0", Partitions = owned }],
                    StandbyTasks = [],
                    WarmupTasks = []
                },
                cancellationToken);
        }
    }

    [Test]
    public async Task AdminOperations_FollowGroupMembership()
    {
        // InMemoryStreamsGroupDescriptionTests expects the same results from the in-memory admin client.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"streams-group-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers, builder =>
            builder.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions { GroupId = groupId });
        await member.InitializeAsync();
        GroupException? missing = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DescribeStreamsGroupsAsync([groupId]));
        await Assert.That(missing!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);

        await member.JoinAsync(CreateInitialState(topic, "process-a"));
        await ReceiveActiveTasksAsync(admin, member, [0, 1]);

        await Assert.That((await admin.ListStreamsGroupsAsync()).Select(static group => group.GroupId)).Contains(groupId);
        await Assert.That((await admin.AlterStreamsGroupOffsetsAsync(groupId, [new TopicPartitionOffset(topic, 0, 0)]))[partition].ErrorCode)
            .IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That((await admin.DeleteStreamsGroupOffsetsAsync(groupId, [partition]))[partition].ErrorCode)
            .IsEqualTo(ErrorCode.GroupSubscribedToTopic);
        await Assert.That((await admin.DeleteStreamsGroupsAsync([groupId]))[groupId].ErrorCode)
            .IsEqualTo(ErrorCode.NonEmptyGroup);

        await member.CloseAsync();

        Admin.StreamsGroupDescription empty = (await admin.DescribeStreamsGroupsAsync([groupId]))[groupId];
        await Assert.That(empty.GroupState).IsEqualTo("Empty");
        await Assert.That(empty.Members).IsEmpty();
        await Assert.That((await admin.ListStreamsGroupsAsync()).Single(group => group.GroupId == groupId).State).IsEqualTo("Empty");
        await Assert.That((await admin.DeleteStreamsGroupOffsetsAsync(groupId, [partition]))[partition].ErrorCode)
            .IsEqualTo(ErrorCode.None);
        await Assert.That((await admin.DeleteStreamsGroupsAsync([groupId]))[groupId].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    private static IStreamsGroupMember CreateStaticMember(
        KafkaClient client,
        string groupId,
        string instanceId)
    {
        return client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = groupId,
            InstanceId = instanceId,
            RebalanceTimeout = TimeSpan.FromSeconds(10)
        });
    }

    private static StreamsGroupMemberUpdate CreateInitialState(string topic, string processId)
    {
        return new()
        {
            Topology = CreateTopology(topic, epoch: 0),
            ActiveTasks = [],
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = processId,
            ClientTags = []
        };
    }

    private static StreamsGroupTopology CreateTopology(string topic, int epoch)
    {
        return new()
        {
            Epoch = epoch,
            Subtopologies =
            [
                new StreamsGroupSubtopology
                {
                    SubtopologyId = "0",
                    SourceTopics = [topic],
                    SourceTopicRegex = [],
                    StateChangelogTopics = [],
                    RepartitionSinkTopics = [],
                    RepartitionSourceTopics = [],
                    CopartitionGroups = []
                }
            ]
        };
    }

    private static async Task ReceiveActiveTasksAsync(
        Dekaf.Admin.IAdminClient admin,
        IStreamsGroupMember member,
        IReadOnlyCollection<int> expectedPartitions)
    {
        string? memberId = member.Snapshot.MemberId;
        var expected = expectedPartitions.ToHashSet();
        int[] targeted = await TestWait.WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<string, Admin.StreamsGroupDescription> descriptions = await admin.DescribeStreamsGroupsAsync([member.GroupId]);
                return descriptions[member.GroupId].Members
                    .SingleOrDefault(candidate => candidate.MemberId == memberId)?
                    .TargetAssignment.ActiveTasks
                    .SelectMany(static taskSet => taskSet.Partitions)
                    .ToArray() ?? [];
            },
            expected.SetEquals,
            description: $"Streams target assignment for member {memberId}",
            formatObserved: static partitions => $"[{string.Join(", ", partitions)}]");
        await Assert.That(targeted).IsEquivalentTo(expectedPartitions, EqualityComparer<int>.Default);

        StreamsGroupHeartbeatResult heartbeat = await member.UpdateAsync(new StreamsGroupMemberUpdate());
        IReadOnlyList<StreamsGroupTaskSet> activeTasks = heartbeat.ActiveTasks ?? member.Snapshot.Assignment.ActiveTasks;
        int[] assigned = activeTasks
            .SelectMany(static taskSet => taskSet.Partitions)
            .ToArray();
        await Assert.That(assigned).IsEquivalentTo(expectedPartitions, EqualityComparer<int>.Default);
    }

    private async Task RemoveRejoinAndFenceRawMemberAsync(
        string groupId,
        string memberId,
        int staleEpoch,
        string topic,
        string? instanceId = null)
    {
        await using var pool = new ConnectionPool(
            "streams-fencing-test",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(10) },
            loggerFactory: null);
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
        IKafkaConnection bootstrap = await pool.GetConnectionAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        short findVersion = ((IKafkaCapabilityProvider)bootstrap).Capabilities.NegotiateVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        FindCoordinatorResponse coordinatorResponse = await bootstrap.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            new FindCoordinatorRequest { Key = groupId, KeyType = CoordinatorType.Group },
            findVersion,
            CancellationToken.None);
        Coordinator coordinator = coordinatorResponse.Coordinators.Single();
        pool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);
        IKafkaConnection connection = await pool.GetConnectionAsync(coordinator.NodeId, CancellationToken.None);
        short heartbeatVersion = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
            ApiKey.StreamsGroupHeartbeat,
            StreamsGroupHeartbeatRequest.LowestSupportedVersion,
            StreamsGroupHeartbeatRequest.HighestSupportedVersion);

        StreamsGroupHeartbeatResponse leave = await connection.SendAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
            new StreamsGroupHeartbeatRequest
            {
                GroupId = groupId,
                MemberId = memberId,
                MemberEpoch = -1,
                InstanceId = instanceId
            },
            heartbeatVersion,
            CancellationToken.None);
        await Assert.That(leave.ErrorCode).IsEqualTo(ErrorCode.None);

        StreamsGroupHeartbeatResponse rejoin = await connection.SendAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
            new StreamsGroupHeartbeatRequest
            {
                GroupId = groupId,
                MemberId = memberId,
                MemberEpoch = 0,
                InstanceId = instanceId,
                RebalanceTimeoutMs = 30_000,
                Topology = CreateProtocolTopology(topic),
                ActiveTasks = [],
                StandbyTasks = [],
                WarmupTasks = [],
                ProcessId = "raw-process",
                ClientTags = []
            },
            heartbeatVersion,
            CancellationToken.None);
        await Assert.That(rejoin.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(rejoin.MemberEpoch).IsGreaterThan(staleEpoch);

        StreamsGroupHeartbeatResponse fenced = await connection.SendAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
            new StreamsGroupHeartbeatRequest
            {
                GroupId = groupId,
                MemberId = memberId,
                MemberEpoch = staleEpoch,
                InstanceId = instanceId,
                ProcessId = "stale-process"
            },
            heartbeatVersion,
            CancellationToken.None);
        await Assert.That(fenced.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
    }

    private static StreamsGroupHeartbeatTopology CreateProtocolTopology(string topic)
    {
        return new()
        {
            Epoch = 0,
            Subtopologies =
            [
                new StreamsGroupHeartbeatSubtopology
                {
                    SubtopologyId = "0",
                    SourceTopics = [topic],
                    SourceTopicRegex = [],
                    StateChangelogTopics = [],
                    RepartitionSinkTopics = [],
                    RepartitionSourceTopics = [],
                    CopartitionGroups = []
                }
            ]
        };
    }
}
