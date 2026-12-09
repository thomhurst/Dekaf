using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;
using Dekaf.Tests.Unit.Admin;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryConsumerGroupAdminTests
{
    [Test]
    public async Task DescribeGroups_ReportsOffsetOnlyAndDepartedGroupsAsEmpty()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("offsets", [new("topic", 0, 12)]);
        cluster.RegisterConsumerGroupMember("departed", "member", [new("topic", 0)], out long registration);
        cluster.UnregisterConsumerGroupMember("departed", "member", registration);

        IReadOnlyDictionary<string, Dekaf.Admin.GroupDescription> groups = await admin.DescribeConsumerGroupsAsync(["offsets", "departed"]);

        await Assert.That(groups["offsets"].State).IsEqualTo("Empty");
        await Assert.That(groups["departed"].State).IsEqualTo("Empty");
        foreach ((string id, Dekaf.Admin.GroupDescription description) in groups)
        {
            await Assert.That(description.GroupId).IsEqualTo(id);
            await Assert.That(description.Members).IsEmpty();
        }
    }

    [Test]
    [Arguments("missing", null)]
    [Arguments("missing", "offsets")]
    [Arguments("offsets", "missing")]
    public async Task DescribeGroups_MissingGroup_ThrowsWithoutCreatingIt(string first, string? second)
    {
        // AdminControlPlaneVersionTests expects the same results from a broker.
        string[] groupIds = second is null ? [first] : [first, second];
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("offsets", [new("topic", 0, 12)]);

        // The second call fails too, so the first one did not create the group.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DescribeConsumerGroupsAsync(groupIds));

            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            await Assert.That(exception.GroupId).IsEqualTo("missing");
        }

        await Assert.That(cluster.ListGroups()).DoesNotContain("missing");
    }

    [Test]
    public async Task DescribeGroups_DeletedGroup_Throws()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("offsets", [new("topic", 0, 12)]);
        cluster.RegisterConsumerGroupMember("departed", "member", [new("topic", 0)], out long registration);
        cluster.UnregisterConsumerGroupMember("departed", "member", registration);
        await admin.DeleteConsumerGroupsAsync(["offsets", "departed"]);

        foreach (string groupId in new[] { "offsets", "departed" })
        {
            GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DescribeConsumerGroupsAsync([groupId]));

            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            await Assert.That(exception.GroupId).IsEqualTo(groupId);
        }
    }

    [Test]
    public async Task DescribeActiveGroup_ReportsIdentitiesAssignmentsAndIndependentSnapshots()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 3);
        TopicPartition[] partitions = [new("topic", 0), new("topic", 1), new("topic", 2)];
        cluster.RegisterConsumerGroupMember("group", "dynamic", partitions, out long dynamicRegistration);
        int generation = cluster.RegisterConsumerGroupMember("group", "static", partitions, out long staticRegistration, "instance");
        await using var admin = new InMemoryAdminClient(cluster);

        Dekaf.Admin.GroupDescription description = (await admin.DescribeConsumerGroupsAsync(["group"]))["group"];

        await Assert.That(description.State).IsEqualTo("Stable");
        await Assert.That(description.ProtocolType).IsEqualTo("consumer");
        await Assert.That(description.GroupEpoch).IsEqualTo(generation);
        await Assert.That(description.AssignmentEpoch).IsEqualTo(generation);
        await Assert.That(description.Members.Count).IsEqualTo(2);
        foreach (Dekaf.Admin.MemberDescription member in description.Members)
        {
            long registration = member.MemberId == "dynamic" ? dynamicRegistration : staticRegistration;
            IReadOnlySet<TopicPartition> assignment = cluster.GetConsumerGroupAssignment("group", member.MemberId, registration, out _);
            await Assert.That(member.GroupInstanceId).IsEqualTo(member.MemberId == "static" ? "instance" : null);
            await Assert.That(member.MemberEpoch).IsEqualTo(generation);
            await Assert.That(member.Assignment!).IsEquivalentTo(assignment);
        }

        await Assert.That(description.Members.SelectMany(static member => member.Assignment!).ToArray())
            .IsEquivalentTo(partitions);

        cluster.UnregisterConsumerGroupMember("group", "static", staticRegistration);
        Dekaf.Admin.GroupDescription updated = (await admin.DescribeConsumerGroupsAsync(["group"]))["group"];
        await Assert.That(updated.Members.Count).IsEqualTo(1);
        await Assert.That(updated.Members[0].Assignment!).IsEquivalentTo(partitions);
        await Assert.That(updated.GroupEpoch).IsNotEqualTo(description.GroupEpoch);
        await Assert.That(description.Members.Count).IsEqualTo(2);
        await Assert.That(description.Members.SelectMany(static member => member.Assignment!).ToArray())
            .IsEquivalentTo(partitions);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescribeSeededClassicGroup_PreservesSnapshotAndOverridesLiveMembership(bool liveMembership)
    {
        var cluster = new InMemoryKafkaCluster();
        if (liveMembership)
        {
            cluster.RegisterConsumerGroupMember("group", "live", [], out _);
        }

        cluster.SetClassicGroupDescription(new()
        {
            GroupId = "group",
            ProtocolType = "consumer",
            ProtocolData = "range",
            State = "Stable",
            CoordinatorId = 12,
            AuthorizedOperations = 123,
            Members = [new()
            {
                MemberId = "seeded",
                GroupInstanceId = "instance",
                ClientId = "client",
                ClientHost = "host",
                AssignmentData = AdminClientClassicGroupDescriptionTests.AssignmentBytes()
            }]
        });
        await using var admin = new InMemoryAdminClient(cluster);

        Dekaf.Admin.GroupDescription description = (await admin.DescribeConsumerGroupsAsync(["group"]))["group"];

        await Assert.That(description.State).IsEqualTo("Stable");
        await Assert.That(description.GroupId).IsEqualTo("group");
        await Assert.That(description.ProtocolType).IsEqualTo("consumer");
        await Assert.That(description.ProtocolData).IsEqualTo("range");
        await Assert.That(description.CoordinatorId).IsEqualTo(12);
        await Assert.That(description.AuthorizedOperations).IsEqualTo(123);
        await Assert.That(description.GroupEpoch).IsNull();
        await Assert.That(description.AssignmentEpoch).IsNull();
        await Assert.That(description.Members.Count).IsEqualTo(1);
        Dekaf.Admin.MemberDescription member = description.Members[0];
        await Assert.That(member.MemberId).IsEqualTo("seeded");
        await Assert.That(member.GroupInstanceId).IsEqualTo("instance");
        await Assert.That(member.ClientId).IsEqualTo("client");
        await Assert.That(member.ClientHost).IsEqualTo("host");
        await Assert.That(member.MemberEpoch).IsNull();
        await Assert.That(member.Assignment!).IsEquivalentTo(new TopicPartition[] { new("topic", 2) });

        // Mutating a returned assignment must not change the seeded snapshot.
        ((TopicPartition[])member.Assignment!)[0] = new("changed", 0);
        Dekaf.Admin.GroupDescription next = (await admin.DescribeConsumerGroupsAsync(["group"]))["group"];
        await Assert.That(next.Members[0].Assignment!).IsEquivalentTo(new TopicPartition[] { new("topic", 2) });
        cluster.SetClassicGroupDescription(new()
        {
            GroupId = "group",
            State = "Empty",
            Members = []
        });
        Dekaf.Admin.GroupDescription empty = (await admin.DescribeConsumerGroupsAsync(["group"]))["group"];
        await Assert.That(empty.State).IsEqualTo("Empty");
        await Assert.That(empty.Members).IsEmpty();
        await Assert.That(description.State).IsEqualTo("Stable");
        await Assert.That(description.Members.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AlterActiveGroup_ThrowsAndPreservesOffsetsUntilMembersLeave()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("topic", 0, 12)]);
        cluster.RegisterConsumerGroupMember("group", "member", [new("topic", 0)], out long registration);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() =>
            admin.AlterConsumerGroupOffsetsAsync("group", [new("topic", 0, 99)]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(exception.GroupId).IsEqualTo("group");
        await Assert.That(cluster.GetCommittedOffset("group", new("topic", 0))).IsEqualTo(12);
        cluster.UnregisterConsumerGroupMember("group", "member", registration);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("topic", 0, 99)]);
        await Assert.That(cluster.GetCommittedOffset("group", new("topic", 0))).IsEqualTo(99);
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments("topic", 2)]
    public async Task AlterUnknownPartition_ThrowsWithoutCreatingOffsets(string topic, int partition)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() =>
            admin.AlterConsumerGroupOffsetsAsync("group", [new(topic, partition, 99)]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync("group")).IsEmpty();
        await Assert.That(cluster.ListGroups()).DoesNotContain("group");
    }

    [Test]
    public async Task AlterMixedPartitions_AppliesValidOffsetsAndThrowsFirstError()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic");
        await using var admin = new InMemoryAdminClient(cluster);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() => admin.AlterConsumerGroupOffsetsAsync("group",
            [new("missing", 0, 1), new("topic", 0, 12), new("topic", 2, 3)]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.Message).Contains("missing-0");
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("group");
        await Assert.That(offsets.Count).IsEqualTo(1);
        await Assert.That(offsets[new("topic", 0)]).IsEqualTo(12);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AlterNegativeOffset_ThrowsWithoutChangingOffsets(bool detailed, bool mixed)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 2);
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("topic", 0, 2), new("topic", 1, 3)]);
        TopicPartitionOffset[] offsets = mixed
            ? [new("topic", 0, 12), new("topic", 1, -1)]
            : [new("topic", 1, -1)];

        ArgumentOutOfRangeException? exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (detailed)
            {
                await admin.AlterConsumerGroupOffsetsDetailedAsync("group", offsets);
            }
            else
            {
                await admin.AlterConsumerGroupOffsetsAsync("group", offsets);
            }
        });

        await Assert.That(exception!.ParamName).IsEqualTo("offsets");
        await Assert.That(cluster.GetCommittedOffset("group", new("topic", 0))).IsEqualTo(2);
        await Assert.That(cluster.GetCommittedOffset("group", new("topic", 1))).IsEqualTo(3);
    }
}
