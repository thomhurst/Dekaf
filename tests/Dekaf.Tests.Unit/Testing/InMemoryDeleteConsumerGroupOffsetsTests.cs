using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// AdminDetailedConsumerGroupMutationTests.DeleteOffsets_* checks the mixed, subscribed and missing-group results against a broker.
public sealed class InMemoryDeleteConsumerGroupOffsetsTests
{
    private const string Group = "group";
    private static readonly TopicPartition Subscribed = new("subscribed", 0);
    private static readonly TopicPartition Other = new("other", 0);
    private static readonly TopicPartition MissingPartition = new("other", 99);
    private static readonly TopicPartition MissingTopic = new("missing", 0);

    [Test]
    public async Task SubscribedTopic_ThrowsAndKeepsOffsetUntilMemberLeaves()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = Group });
        consumer.Subscribe(Subscribed.Topic);
        await consumer.CommitAsync([new TopicPartitionOffset(Subscribed.Topic, Subscribed.Partition, 1)]);

        await AssertDeleteFailsAsync(admin, Group, [Subscribed], ErrorCode.GroupSubscribedToTopic);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(Subscribed);

        consumer.Unsubscribe();
        await admin.DeleteConsumerGroupOffsetsAsync(Group, [Subscribed]);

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
        consumer.Subscribe(Subscribed.Topic);
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(Subscribed.Topic, Subscribed.Partition, 0)]);
        }
        else
        {
            consumer.Assign(Subscribed);
        }

        await consumer.CommitAsync([new TopicPartitionOffset(Subscribed.Topic, Subscribed.Partition, 1)]);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(Subscribed);

        await admin.DeleteConsumerGroupOffsetsAsync(Group, [Subscribed]);

        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();

        // Subscribing again makes the consumer a group member, so the deletion is rejected.
        consumer.Subscribe(Subscribed.Topic);
        await AssertDeleteFailsAsync(admin, Group, [Subscribed], ErrorCode.GroupSubscribedToTopic);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnknownPartition_ThrowsAndDeletesValidPartition(bool missingTopic)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());
        await admin.AlterConsumerGroupOffsetsAsync(Group, [new(Other.Topic, Other.Partition, 2)]);
        TopicPartition unknown = missingTopic ? MissingTopic : MissingPartition;

        await AssertDeleteFailsAsync(admin, Group, [unknown], ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(Other);

        await AssertDeleteFailsAsync(admin, Group, [unknown, Other], ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).IsEmpty();
    }

    [Test]
    public async Task MixedFailures_ReportUnknownPartitionFirstAndDeleteValidPartition()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(
            Group,
            [new(Subscribed.Topic, Subscribed.Partition, 1), new(Other.Topic, Other.Partition, 2)]);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions { GroupId = Group });
        consumer.Subscribe(Subscribed.Topic);

        await AssertDeleteFailsAsync(admin, Group, [Subscribed, MissingPartition, Other], ErrorCode.UnknownTopicOrPartition);

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets).ContainsKey(Subscribed);
        await Assert.That(offsets).DoesNotContainKey(Other);
    }

    [Test]
    public async Task MissingGroup_ThrowsGroupIdNotFoundForAnyPartitions()
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());

        await AssertDeleteFailsAsync(admin, "missing-group", [Other], ErrorCode.GroupIdNotFound);
        await AssertDeleteFailsAsync(admin, "missing-group", [MissingPartition], ErrorCode.GroupIdNotFound);
        await AssertDeleteFailsAsync(admin, "missing-group", [], ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task FaultOnLaterPartition_KeepsEveryOffset()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(
            Group,
            [new(Subscribed.Topic, Subscribed.Partition, 1), new(Other.Topic, Other.Partition, 2)]);
        var failure = new InvalidOperationException("scripted failure");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.Admin, topic: Other.Topic, partition: Other.Partition),
            failure);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await admin.DeleteConsumerGroupOffsetsAsync(Group, [Subscribed, Other]));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets).ContainsKey(Subscribed);
        await Assert.That(offsets).ContainsKey(Other);
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Subscribed.Topic);
        cluster.CreateTopic(Other.Topic);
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
