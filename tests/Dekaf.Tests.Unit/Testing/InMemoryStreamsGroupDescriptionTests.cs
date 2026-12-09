using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Streams;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// StreamsGroupMemberIntegrationTests checks the same results against a broker.
public sealed class InMemoryStreamsGroupDescriptionTests
{
    private const string GroupId = "app";

    [Test]
    public async Task Describe_MissingGroup_Throws()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await using InMemoryStreamsGroupMember joined = await JoinAsync(cluster, "existing");
        // Creating a member does not create its group; joining does.
        await using var notJoined = new InMemoryStreamsGroupMember(cluster, new StreamsGroupMemberOptions { GroupId = GroupId });

        foreach (string[] groupIds in new string[][] { [GroupId], ["existing", GroupId], [GroupId, "existing"] })
        {
            GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DescribeStreamsGroupsAsync(groupIds));
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            await Assert.That(exception.GroupId).IsEqualTo(GroupId);
        }

        await Assert.That((await admin.ListStreamsGroupsAsync()).Select(static group => group.GroupId)).IsEquivalentTo(["existing"]);
    }

    [Test]
    public async Task DescribeAndList_FollowMembersUntilTheLastLeaves()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        IAdminClient admin = new InMemoryAdminClient(cluster);
        InMemoryStreamsGroupMember first = await JoinAsync(cluster, GroupId);
        InMemoryStreamsGroupMember second = await JoinAsync(cluster, GroupId);

        StreamsGroupDescription active = await DescribeAsync(admin);
        await Assert.That(active.GroupState).IsEqualTo("Stable");
        await Assert.That(await ListedStateAsync(admin)).IsEqualTo("Stable");
        await Assert.That(active.Members.Select(static member => member.MemberId))
            .IsEquivalentTo([first.Snapshot.MemberId!, second.Snapshot.MemberId!]);
        await Assert.That(Partitions(active.Members[0])).IsEquivalentTo([0, 2]);
        await Assert.That(Partitions(active.Members[1])).IsEquivalentTo([1]);
        await Assert.That(active.Members[0].Assignment.ActiveTasks.Single().SubtopologyId).IsEqualTo("sub-0");
        await Assert.That(active.GroupEpoch).IsGreaterThanOrEqualTo(active.Members.Max(static member => member.MemberEpoch));

        await second.CloseAsync();
        StreamsGroupDescription remaining = await DescribeAsync(admin);
        await Assert.That(Partitions(remaining.Members.Single())).IsEquivalentTo([0, 1, 2]);

        await first.CloseAsync();
        StreamsGroupDescription empty = await DescribeAsync(admin);
        await Assert.That(empty.GroupState).IsEqualTo("Empty");
        await Assert.That(await ListedStateAsync(admin)).IsEqualTo("Empty");
        await Assert.That(empty.Members).IsEmpty();
        await Assert.That(empty.Topology!.Subtopologies!.Single().SourceTopics).IsEquivalentTo(["input"]);
        await Assert.That(empty.GroupEpoch).IsGreaterThan(remaining.GroupEpoch);
    }

    [Test]
    public async Task Describe_ReportsTheValuesTheMemberSent()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await using var member = new InMemoryStreamsGroupMember(cluster, new StreamsGroupMemberOptions
        {
            GroupId = GroupId,
            InstanceId = "instance",
            RackId = "rack"
        });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(),
            ProcessId = "process",
            UserEndpoint = new() { Host = "host", Port = 8080 },
            ClientTags = [new() { Key = "zone", Value = "a" }]
        });
        await member.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
        {
            TaskOffsets = [new() { SubtopologyId = "sub-0", Partition = 1, Offset = 5 }],
            TaskEndOffsets = [new() { SubtopologyId = "sub-0", Partition = 1, Offset = 6 }]
        });
        // An update without these values leaves them unchanged.
        await member.UpdateAsync(new StreamsGroupMemberUpdate());

        StreamsGroupDescription group = await DescribeAsync(admin);

        StreamsGroupMemberDescription described = group.Members.Single();
        await Assert.That(described.InstanceId).IsEqualTo("instance");
        await Assert.That(described.RackId).IsEqualTo("rack");
        await Assert.That(described.ProcessId).IsEqualTo("process");
        await Assert.That(described.MemberEpoch).IsEqualTo(member.Snapshot.MemberEpoch);
        await Assert.That(described.TopologyEpoch).IsEqualTo(3);
        await Assert.That((described.UserEndpoint!.Host, described.UserEndpoint.Port)).IsEqualTo(("host", 8080));
        await Assert.That((described.ClientTags.Single().Key, described.ClientTags.Single().Value)).IsEqualTo(("zone", "a"));
        await Assert.That((described.TaskOffsets.Single().Partition, described.TaskOffsets.Single().Offset)).IsEqualTo((1, 5L));
        await Assert.That(described.TaskEndOffsets.Single().Offset).IsEqualTo(6);
        await Assert.That(group.Topology!.Epoch).IsEqualTo(3);

        // A static member that closes keeps its place in the group.
        await member.CloseAsync();
        await Assert.That((await DescribeAsync(admin)).Members.Single().InstanceId).IsEqualTo("instance");
        await Assert.That(await ListedStateAsync(admin)).IsEqualTo("Stable");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Describe_IgnoresChangesToListsTheCallerReuses(bool reportOffsets)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        IAdminClient admin = new InMemoryAdminClient(cluster);
        List<Dekaf.Streams.StreamsGroupKeyValue> tags = [new() { Key = "zone", Value = "a" }];
        List<Dekaf.Streams.StreamsGroupTaskOffset> offsets = [new() { SubtopologyId = "sub-0", Partition = 1, Offset = 5 }];
        List<Dekaf.Streams.StreamsGroupTaskOffset> endOffsets = [new() { SubtopologyId = "sub-0", Partition = 1, Offset = 6 }];
        List<string> sourceTopics = ["input"];
        await using var member = new InMemoryStreamsGroupMember(cluster, new StreamsGroupMemberOptions { GroupId = GroupId });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate
        {
            Topology = CreateTopology(sourceTopics),
            ClientTags = tags,
            TaskOffsets = reportOffsets ? null : offsets,
            TaskEndOffsets = reportOffsets ? null : endOffsets
        });
        if (reportOffsets)
        {
            await member.ReportTaskOffsetsAsync(new StreamsGroupTaskOffsetReport
            {
                TaskOffsets = offsets,
                TaskEndOffsets = endOffsets
            });
        }

        tags.Clear();
        offsets.Clear();
        endOffsets.Clear();
        sourceTopics.Clear();

        StreamsGroupDescription group = await DescribeAsync(admin);
        StreamsGroupMemberDescription described = group.Members.Single();
        await Assert.That(described.ClientTags.Single().Value).IsEqualTo("a");
        await Assert.That(described.TaskOffsets.Single().Offset).IsEqualTo(5);
        await Assert.That(described.TaskEndOffsets.Single().Offset).IsEqualTo(6);
        await Assert.That(group.Topology!.Subtopologies!.Single().SourceTopics).IsEquivalentTo(["input"]);
    }

    [Test]
    public async Task GroupCreatedByAlteringOffsets_IsListedAndDescribed()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await admin.AlterStreamsGroupOffsetsAsync(GroupId, [new TopicPartitionOffset("input", 0, 1)]);

        StreamsGroupDescription described = await DescribeAsync(admin);

        await Assert.That(await ListedStateAsync(admin)).IsEqualTo("Empty");
        await Assert.That(described.GroupState).IsEqualTo("Empty");
        await Assert.That(described.Members).IsEmpty();
        await Assert.That(described.Topology).IsNull();
    }

    [Test]
    public async Task OffsetAndGroupChanges_AreRejectedWhileTheGroupHasMembers()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        cluster.CreateTopic("other");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("input", 0);
        var other = new TopicPartition("other", 0);
        InMemoryStreamsGroupMember member = await JoinAsync(cluster, GroupId);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered =
            await admin.AlterStreamsGroupOffsetsAsync(GroupId, [new TopicPartitionOffset("input", 0, 1)]);
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletedOffsets =
            await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [partition, other]);
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> deleted = await admin.DeleteStreamsGroupsAsync([GroupId]);

        await Assert.That(altered[partition].ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(deletedOffsets[partition].ErrorCode).IsEqualTo(ErrorCode.GroupSubscribedToTopic);
        await Assert.That(deletedOffsets[other].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(deleted[GroupId].ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);

        await member.CloseAsync();
        deletedOffsets = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [partition]);
        deleted = await admin.DeleteStreamsGroupsAsync([GroupId]);
        await Assert.That(deletedOffsets[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(deleted[GroupId].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(async () => await DescribeAsync(admin)).Throws<GroupException>();

        // A group created again does not keep the topology or epoch of the deleted one.
        await admin.AlterStreamsGroupOffsetsAsync(GroupId, [new TopicPartitionOffset("input", 0, 1)]);
        StreamsGroupDescription recreated = await DescribeAsync(admin);
        await Assert.That(recreated.Topology).IsNull();
        await Assert.That(recreated.GroupEpoch).IsEqualTo(0);
    }

    private static async Task<StreamsGroupDescription> DescribeAsync(IAdminClient admin)
    {
        return (await admin.DescribeStreamsGroupsAsync([GroupId]))[GroupId];
    }

    private static async Task<string?> ListedStateAsync(IAdminClient admin)
    {
        return (await admin.ListStreamsGroupsAsync()).Single(static group => group.GroupId == GroupId).State;
    }

    private static IEnumerable<int> Partitions(StreamsGroupMemberDescription member)
    {
        return member.Assignment.ActiveTasks.SelectMany(static task => task.Partitions);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input", partitionCount: 3);
        return cluster;
    }

    private static async Task<InMemoryStreamsGroupMember> JoinAsync(InMemoryKafkaCluster cluster, string groupId)
    {
        var member = new InMemoryStreamsGroupMember(cluster, new StreamsGroupMemberOptions { GroupId = groupId });
        await member.InitializeAsync();
        await member.JoinAsync(new StreamsGroupMemberUpdate { Topology = CreateTopology() });
        return member;
    }

    private static Dekaf.Streams.StreamsGroupTopology CreateTopology(IReadOnlyList<string>? sourceTopics = null)
    {
        return new()
        {
            Epoch = 3,
            Subtopologies =
            [
                new()
                {
                    SubtopologyId = "sub-0",
                    SourceTopics = sourceTopics ?? ["input"],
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
