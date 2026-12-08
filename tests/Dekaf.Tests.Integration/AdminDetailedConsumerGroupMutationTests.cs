using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
public class AdminDetailedConsumerGroupMutationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingTopic_DoesNotPreventValidOffsetMutation(bool missingFirst)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string missingTopic = $"missing-{Guid.NewGuid():N}";
        string group = $"detailed-partial-{Guid.NewGuid():N}";
        var good = new TopicPartitionOffset(topic, 0, 42);
        var missing = new TopicPartitionOffset(missingTopic, 0, 24);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        try
        {
            IReadOnlyDictionary<TopicPartition, AdminMutationResult> results = await admin.AlterConsumerGroupOffsetsDetailedAsync(group,
                missingFirst ? [missing, good] : [good, missing]);
            await Assert.That(results[new(topic, 0)].IsSuccess).IsTrue();
            AdminMutationResult missingResult = results[new(missingTopic, 0)];
            // Name-based versions report the broker error; topic-ID versions fail
            // local mapping before send. Both must preserve the valid sibling.
            if (missingResult.Outcome == AdminMutationOutcome.NotAttempted)
            {
                await Assert.That(missingResult.Exception).IsTypeOf<Dekaf.Errors.KafkaException>();
            }
            else
            {
                await Assert.That(missingResult.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            }

            IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(group);
            await Assert.That(offsets[new(topic, 0)]).IsEqualTo(42);
        }
        finally
        {
            await admin.DeleteConsumerGroupsDetailedAsync([group]);
        }
    }

    [Test]
    public async Task OffsetAndGroupMutations_RetainMixedBrokerResults()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"detailed-{Guid.NewGuid():N}";
        string missingGroup = $"missing-{Guid.NewGuid():N}";
        var good = new TopicPartition(topic, 0);
        var bad = new TopicPartition(topic, 99);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        try
        {
            IReadOnlyDictionary<TopicPartition, AdminMutationResult> altered = await admin.AlterConsumerGroupOffsetsDetailedAsync(group, [new(topic, 0, 12) { Metadata = "retained" }, new(topic, 99, 24)]);
            await Assert.That(altered[good].IsSuccess).IsTrue();
            await Assert.That(altered[bad].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(group);
            await Assert.That(offsets[good]).IsEqualTo(12);
            IReadOnlyDictionary<TopicPartition, AdminMutationResult> deleted = await admin.DeleteConsumerGroupOffsetsDetailedAsync(group, [good, bad]);
            await Assert.That(deleted[good].IsSuccess).IsTrue();
            await Assert.That(deleted[bad].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            IReadOnlyDictionary<string, AdminMutationResult> groups = await admin.DeleteConsumerGroupsDetailedAsync([group, missingGroup]);
            await Assert.That(groups[group].IsSuccess).IsTrue();
            await Assert.That(groups[missingGroup].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            IReadOnlyDictionary<TopicPartition, AdminMutationResult> missing = await admin.DeleteConsumerGroupOffsetsDetailedAsync(missingGroup, [good, bad]);
            await Assert.That(missing.Values.All(static result => result.ErrorCode == ErrorCode.GroupIdNotFound)).IsTrue();
        }
        finally
        {
            await admin.DeleteConsumerGroupsDetailedAsync([group]);
        }
    }

    [Test]
    public async Task DeleteOffsets_RejectedPartitionsKeepOffsetsAndValidPartitionsAreDeleted()
    {
        // InMemoryDeleteConsumerGroupOffsetsTests expects the same results from the in-memory admin client.
        string subscribed = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string other = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"delete-offsets-{Guid.NewGuid():N}";
        var subscribedPartition = new TopicPartition(subscribed, 0);
        var otherPartition = new TopicPartition(other, 0);
        var missingPartition = new TopicPartition(other, 99);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.AlterConsumerGroupOffsetsAsync(group, [new(subscribed, 0, 1), new(other, 0, 2)]);

        // An unknown partition is reported before a subscribed topic, whatever the request order.
        await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync())
        {
            consumer.Subscribe(subscribed);
            await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10));
            await Assert.That(consumer.Assignment).Contains(subscribedPartition);

            GroupException? mixed = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DeleteConsumerGroupOffsetsAsync(group, [subscribedPartition, missingPartition, otherPartition]));
            await Assert.That(mixed!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);

            GroupException? rejected = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DeleteConsumerGroupOffsetsAsync(group, [subscribedPartition]));
            await Assert.That(rejected!.ErrorCode).IsEqualTo(ErrorCode.GroupSubscribedToTopic);

            IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(group);
            await Assert.That(offsets).ContainsKey(subscribedPartition);
            await Assert.That(offsets).DoesNotContainKey(otherPartition);

            // Manual assignment ends the group membership, so the topic no longer counts as subscribed.
            consumer.Assign(subscribedPartition);
            await consumer.CommitAsync([new TopicPartitionOffset(subscribed, 0, 1)]);
            await admin.DeleteConsumerGroupOffsetsAsync(group, [subscribedPartition]);
            await Assert.That(await admin.ListConsumerGroupOffsetsAsync(group)).DoesNotContainKey(subscribedPartition);
        }

        // A missing group is reported before an unknown partition, also when no partition is named.
        foreach (TopicPartition[] partitions in new TopicPartition[][] { [subscribedPartition], [missingPartition], [] })
        {
            GroupException? missingGroup = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DeleteConsumerGroupOffsetsAsync($"missing-{Guid.NewGuid():N}", partitions));
            await Assert.That(missingGroup!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        }
    }

    [Test]
    [SupportsKafka(440)]
    public async Task DeleteGroups_V3_DeletesGroupsAndReportsPerGroupErrors()
    {
        // Kafka 4.4 negotiates DeleteGroups v3, whose results carry a per-group ErrorMessage (KIP-1331).
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string detailedGroup = $"delete-v3-{Guid.NewGuid():N}";
        string simpleGroup = $"delete-v3-{Guid.NewGuid():N}";
        string missingGroup = $"missing-{Guid.NewGuid():N}";
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.AlterConsumerGroupOffsetsDetailedAsync(detailedGroup, [new(topic, 0, 7)]);
        await admin.AlterConsumerGroupOffsetsDetailedAsync(simpleGroup, [new(topic, 0, 7)]);

        IReadOnlyDictionary<string, AdminMutationResult> results = await admin.DeleteConsumerGroupsDetailedAsync([detailedGroup, missingGroup]);
        await admin.DeleteConsumerGroupsAsync([simpleGroup]);

        await Assert.That(results[detailedGroup].IsSuccess).IsTrue();
        await Assert.That(results[detailedGroup].ErrorMessage).IsNull();
        await Assert.That(results[missingGroup].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        IReadOnlyList<GroupListing> remaining = await admin.ListConsumerGroupsAsync();
        await Assert.That(remaining.Any(group => group.GroupId == detailedGroup || group.GroupId == simpleGroup)).IsFalse();
    }
}
