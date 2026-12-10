using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// AdminDetailedConsumerGroupMutationTests.DeleteOffsets_* checks the mixed, subscribed and missing-group results against a broker.
public sealed class InMemoryDeleteConsumerGroupOffsetsTests
{
    private const string Group = "group";
    private static readonly TopicPartition s_subscribed = new("subscribed", 0);
    private static readonly TopicPartition s_other = new("other", 0);
    private static readonly TopicPartition s_missingPartition = new("other", 99);
    private static readonly TopicPartition s_missingTopic = new("missing", 0);

    [Test]
    public async Task SubscribedTopic_ThrowsAndKeepsOffsetUntilMemberLeaves()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = Group });
        consumer.Subscribe(s_subscribed.Topic);
        await consumer.CommitAsync([new TopicPartitionOffset(s_subscribed.Topic, s_subscribed.Partition, 1)]);

        await AssertDeleteFailsAsync(admin, Group, [s_subscribed], ErrorCode.GroupSubscribedToTopic);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(s_subscribed);

        consumer.Unsubscribe();
        await admin.DeleteConsumerGroupOffsetsAsync(Group, [s_subscribed]);

        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManuallyAssignedTopic_DeletesOffset(bool incremental)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = Group });

        // Manual assignment also ends an earlier subscription to the topic.
        consumer.Subscribe(s_subscribed.Topic);
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(s_subscribed.Topic, s_subscribed.Partition, 0)]);
        }
        else
        {
            consumer.Assign(s_subscribed);
        }

        await consumer.CommitAsync([new TopicPartitionOffset(s_subscribed.Topic, s_subscribed.Partition, 1)]);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(s_subscribed);

        await admin.DeleteConsumerGroupOffsetsAsync(Group, [s_subscribed]);

        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();

        // Subscribing again makes the consumer a group member, so the deletion is rejected.
        consumer.Subscribe(s_subscribed.Topic);
        await AssertDeleteFailsAsync(admin, Group, [s_subscribed], ErrorCode.GroupSubscribedToTopic);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnknownPartition_ThrowsAndDeletesValidPartition(bool missingTopic)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());
        await admin.AlterConsumerGroupOffsetsAsync(Group, [new(s_other.Topic, s_other.Partition, 2)]);
        TopicPartition unknown = missingTopic ? s_missingTopic : s_missingPartition;

        await AssertDeleteFailsAsync(admin, Group, [unknown], ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(s_other);

        await AssertDeleteFailsAsync(admin, Group, [unknown, s_other], ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();
    }

    [Test]
    public async Task MixedFailures_ReportUnknownPartitionFirstAndDeleteValidPartition()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(
            Group,
            [new(s_subscribed.Topic, s_subscribed.Partition, 1), new(s_other.Topic, s_other.Partition, 2)]);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = Group });
        consumer.Subscribe(s_subscribed.Topic);

        await AssertDeleteFailsAsync(admin, Group, [s_subscribed, s_missingPartition, s_other], ErrorCode.UnknownTopicOrPartition);

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets).ContainsKey(s_subscribed);
        await Assert.That(offsets).DoesNotContainKey(s_other);
    }

    [Test]
    public async Task MissingGroup_ThrowsGroupIdNotFoundForAnyPartitions()
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());

        await AssertDeleteFailsAsync(admin, "missing-group", [s_other], ErrorCode.GroupIdNotFound);
        await AssertDeleteFailsAsync(admin, "missing-group", [s_missingPartition], ErrorCode.GroupIdNotFound);
        await AssertDeleteFailsAsync(admin, "missing-group", [], ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task FaultOnLaterPartition_KeepsEveryOffset()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(
            Group,
            [new(s_subscribed.Topic, s_subscribed.Partition, 1), new(s_other.Topic, s_other.Partition, 2)]);
        var failure = new InvalidOperationException("scripted failure");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.Admin, topic: s_other.Topic, partition: s_other.Partition),
            failure);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await admin.DeleteConsumerGroupOffsetsAsync(Group, [s_subscribed, s_other]));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets).ContainsKey(s_subscribed);
        await Assert.That(offsets).ContainsKey(s_other);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_subscribed.Topic);
        cluster.CreateTopic(s_other.Topic);
        return cluster;
    }

    private static async Task AssertDeleteFailsAsync(
        InMemoryAdminClient admin,
        string groupId,
        TopicPartition[] partitions,
        ErrorCode expected)
    {
        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupOffsetsAsync(groupId, partitions));

        await Assert.That(exception!.ErrorCode).IsEqualTo(expected);
        await Assert.That(exception.GroupId).IsEqualTo(groupId);
    }
}
