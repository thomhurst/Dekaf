using Dekaf.Admin;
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
