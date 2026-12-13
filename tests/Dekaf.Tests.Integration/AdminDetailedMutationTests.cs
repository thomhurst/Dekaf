using Dekaf.Admin;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
public class AdminDetailedMutationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateTopics_ManualAssignmentsWithDefaultCounts_CreateAssignedPartitions(bool detailed)
    {
        string name = $"assigned-create-{Guid.NewGuid():N}";
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        int brokerId = (await admin.DescribeClusterAsync()).Nodes[0].NodeId;
        NewTopic[] topics = [new()
        {
            Name = name,
            ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>> { [0] = [brokerId], [1] = [brokerId] }
        }];
        try
        {
            if (detailed)
            {
                await Assert.That((await admin.CreateTopicsDetailedAsync(topics))[name].IsSuccess).IsTrue();
            }
            else
            {
                await admin.CreateTopicsAsync(topics);
            }

            TopicDescription description = await WaitForConditionAsync(async () => (await admin.DescribeTopicsAsync([name]))[name],
                topic => topic.Partitions.Count == 2, description: "manually assigned topic metadata");
            foreach (Metadata.PartitionInfo partition in description.Partitions)
            {
                await Assert.That(partition.ReplicaNodes).IsEquivalentTo([brokerId], EqualityComparer<int>.Default);
            }
        }
        finally
        {
            await admin.DeleteTopicsDetailedAsync([name]);
        }
    }

    [Test]
    public async Task TopicMutations_PreserveMixedBrokerOutcomesAndTopicIds()
    {
        string existing = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string createdName = $"detailed-create-{Guid.NewGuid():N}";
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        Guid topicId = (await admin.DescribeTopicsAsync([existing]))[existing].TopicId;
        try
        {
            IReadOnlyDictionary<string, AdminMutationResult> created = await admin.CreateTopicsDetailedAsync([new() { Name = createdName }, new() { Name = existing }]);
            await Assert.That(created[createdName].IsSuccess).IsTrue();
            await Assert.That(created[existing].ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
            string missingName = $"missing-{Guid.NewGuid():N}";
            IReadOnlyDictionary<string, AdminMutationResult> deleted = await admin.DeleteTopicsDetailedAsync([createdName, missingName]);
            await Assert.That(deleted[createdName].IsSuccess).IsTrue();
            await Assert.That(deleted[missingName].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            var missingId = Guid.NewGuid();
            IReadOnlyDictionary<Guid, AdminMutationResult> ids = await admin.DeleteTopicsDetailedAsync([topicId, missingId]);
            await Assert.That(ids[topicId].IsSuccess).IsTrue();
            await Assert.That(ids[missingId].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        }
        finally
        {
            await admin.DeleteTopicsDetailedAsync([createdName]);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateTopics_CollidingNames_AreComparedOnlyWithTopicsThatExistedBeforeTheRequest(bool validateOnly)
    {
        string suffix = Guid.NewGuid().ToString("N");
        string existing = $"collision.existing.{suffix}";
        string colliding = $"collision_existing.{suffix}";
        string first = $"collision.request.{suffix}";
        string second = $"collision_request.{suffix}";
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        try
        {
            await admin.CreateTopicsAsync([new() { Name = existing }]);

            IReadOnlyDictionary<string, AdminMutationResult> results = await admin.CreateTopicsDetailedAsync(
                [new() { Name = existing }, new() { Name = colliding }, new() { Name = first }, new() { Name = second }],
                new()
                {
                    ValidateOnly = validateOnly
                });

            await Assert.That(results[existing].ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
            await Assert.That(results[colliding].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
            await Assert.That(results[first].ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(results[second].ErrorCode).IsEqualTo(ErrorCode.None);
        }
        finally
        {
            await admin.DeleteTopicsDetailedAsync([existing, colliding, first, second]);
        }
    }

    [Test]
    public async Task PartitionMutations_PreserveSuccessfulPartitionsAndMissingTopicErrors()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string missing = $"missing-{Guid.NewGuid():N}";
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        TopicDescription before = (await admin.DescribeTopicsAsync([topic]))[topic];
        int broker = before.Partitions[0].ReplicaNodes[0];
        var expansion = new Dictionary<string, NewPartitions>
        {
            [topic] = new() { TotalCount = 2, ReplicaAssignments = [[broker]] },
            [missing] = new() { TotalCount = 2 }
        };
        IReadOnlyDictionary<string, AdminMutationResult> validated = await admin.CreatePartitionsDetailedAsync(expansion, new()
        {
            ValidateOnly = true
        });
        await Assert.That(validated[topic].IsSuccess).IsTrue();
        await Assert.That(validated[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That((await admin.DescribeTopicsAsync([topic]))[topic].Partitions.Count).IsEqualTo(1);
        IReadOnlyDictionary<string, AdminMutationResult> applied = await admin.CreatePartitionsDetailedAsync(expansion);
        await Assert.That(applied[topic].IsSuccess).IsTrue();
        await Assert.That(applied[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await WaitForConditionAsync(async () => (await admin.DescribeTopicsAsync([topic]))[topic],
            description => description.Partitions.Count == 2, description: "detailed partition expansion metadata");

        var good = new TopicPartition(topic, 0);
        var bad = new TopicPartition(missing, 0);
        IReadOnlyDictionary<TopicPartition, AdminMutationResult> reassignments = await admin.AlterPartitionReassignmentsDetailedAsync(new Dictionary<TopicPartition, Optional<NewPartitionReassignment>>
        {
            [good] = NewPartitionReassignment.ToReplicas(broker),
            [bad] = NewPartitionReassignment.ToReplicas(broker)
        });
        await Assert.That(reassignments[good].IsSuccess).IsTrue();
        await Assert.That(reassignments[bad].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }
}
