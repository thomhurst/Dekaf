using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// ShareConsumerSubscriptionTests and ShareGroupOffsetQueryTests check the same results against a broker.
public sealed class InMemoryShareGroupDescriptionTests
{
    [Test]
    public async Task Describe_MissingGroup_Throws()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster, "existing", "member");
        consumer.Subscribe("orders");
        await admin.AlterConsumerGroupOffsetsAsync("consumer-group", [new TopicPartitionOffset("orders", 0, 0)]);

        foreach (string missing in new[] { "missing", "consumer-group" })
        {
            foreach (string[] groupIds in new string[][] { [missing], ["existing", missing], [missing, "existing"] })
            {
                GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
                    await admin.DescribeShareGroupsAsync(groupIds));
                await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
                await Assert.That(exception.GroupId).IsEqualTo(missing);
            }
        }
    }

    [Test]
    public async Task Describe_ListsMembersUntilTheyLeave()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryShareConsumer<string, string> first = CreateConsumer(cluster, "workers", "first");
        await using InMemoryShareConsumer<string, string> second = CreateConsumer(cluster, "workers", "second");
        first.Subscribe("orders", "absent");
        second.Subscribe("payments");

        ShareGroupDescription active = (await admin.DescribeShareGroupsAsync(["workers"]))["workers"];

        await Assert.That(active.GroupState).IsEqualTo("Stable");
        await Assert.That(active.Members.Select(static member => member.MemberId)).IsEquivalentTo(["first", "second"]);
        ShareGroupMemberDescription described = active.Members.Single(static member => member.MemberId == "first");
        await Assert.That(described.SubscribedTopicNames).IsEquivalentTo(["orders", "absent"]);
        await Assert.That(described.Assignment!).IsEquivalentTo([new TopicPartition("orders", 0), new TopicPartition("orders", 1)]);
        await Assert.That(described.Assignment!).IsEquivalentTo(first.Assignment);
        await Assert.That(described.MemberEpoch).IsEqualTo(active.GroupEpoch);

        cluster.CreateTopic("absent");
        second.Unsubscribe();
        ShareGroupDescription changed = (await admin.DescribeShareGroupsAsync(["workers"]))["workers"];
        await Assert.That(changed.Members.Single().MemberId).IsEqualTo("first");
        await Assert.That(changed.Members.Single().Assignment!).Contains(new TopicPartition("absent", 0));
        await Assert.That(changed.GroupEpoch).IsGreaterThan(active.GroupEpoch);

        await first.CloseAsync();
        ShareGroupDescription closed = (await admin.DescribeShareGroupsAsync(["workers"]))["workers"];
        await Assert.That(closed.GroupState).IsEqualTo("Empty");
        await Assert.That(closed.Members).IsEmpty();

        await admin.DeleteShareGroupsAsync(["workers"]);
        await Assert.That(async () => await admin.DescribeShareGroupsAsync(["workers"])).Throws<GroupException>();
    }

    [Test]
    public async Task Describe_ConsumersWithTheSameMemberId_AreOneMember()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryShareConsumer<string, string> first = CreateConsumer(cluster, "workers", "member");
        await using InMemoryShareConsumer<string, string> second = CreateConsumer(cluster, "workers", "member");
        first.Subscribe("orders");
        second.Subscribe("payments");

        ShareGroupDescription both = (await admin.DescribeShareGroupsAsync(["workers"]))["workers"];
        await second.CloseAsync();
        ShareGroupDescription remaining = (await admin.DescribeShareGroupsAsync(["workers"]))["workers"];

        await Assert.That(both.Members.Single().SubscribedTopicNames).IsEquivalentTo(["payments"]);
        await Assert.That(remaining.GroupState).IsEqualTo("Stable");
        await Assert.That(remaining.Members.Single().SubscribedTopicNames).IsEquivalentTo(["orders"]);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        cluster.CreateTopic("payments");
        return cluster;
    }

    private static InMemoryShareConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster, string groupId, string memberId)
    {
        return new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { GroupId = groupId, MemberId = memberId });
    }
}
