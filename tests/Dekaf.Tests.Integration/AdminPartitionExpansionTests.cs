using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
public class AdminPartitionExpansionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ValidateThenApply_PreservesExistingPartitions(bool explicitAssignments)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        TopicDescription before = (await admin.DescribeTopicsAsync([topic]))[topic];
        int broker = before.Partitions[0].ReplicaNodes[0];
        var expansion = new Dictionary<string, NewPartitions>
        {
            [topic] = new() { TotalCount = 3, ReplicaAssignments = explicitAssignments ? [[broker], [broker]] : null }
        };
        await admin.CreatePartitionsAsync(expansion, new CreatePartitionsOptions { ValidateOnly = true });
        TopicDescription validated = (await admin.DescribeTopicsAsync([topic]))[topic];
        await Assert.That(validated.Partitions.Count).IsEqualTo(1);
        await Assert.That(validated.Partitions[0].ReplicaNodes[0]).IsEqualTo(broker);

        await admin.CreatePartitionsAsync(expansion);
        // Controller acknowledgement can precede propagation to broker metadata.
        TopicDescription applied = await WaitForConditionAsync(
            async () => (await admin.DescribeTopicsAsync([topic]))[topic],
            description => description.Partitions.Count == 3,
            description: "expanded partition metadata");
        await Assert.That(applied.Partitions.Count).IsEqualTo(3);
        foreach (Metadata.PartitionInfo partition in applied.Partitions)
        {
            await Assert.That(partition.ReplicaNodes.Count).IsEqualTo(1);
            await Assert.That(partition.ReplicaNodes[0]).IsEqualTo(broker);
        }
    }

    [Test]
    public async Task IncorrectAdditionalAssignmentCount_IsRejectedByController()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        TopicDescription before = (await admin.DescribeTopicsAsync([topic]))[topic];
        int broker = before.Partitions[0].ReplicaNodes[0];
        // The assignment shape is valid locally; only the controller knows how many partitions already exist.
        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(async () => await admin.CreatePartitionsAsync(
            new Dictionary<string, NewPartitions> { [topic] = new() { TotalCount = 3, ReplicaAssignments = [[broker]] } },
            new CreatePartitionsOptions { ValidateOnly = true }));
        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidReplicaAssignment);
        await Assert.That((await admin.DescribeTopicsAsync([topic]))[topic].Partitions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CountOnlyExpansion_RejectedTopicDoesNotStopValidTopic()
    {
        string rejected = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string valid = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(async () => await admin.CreatePartitionsAsync(
            new Dictionary<string, int> { [rejected] = 2, [valid] = 2 }));

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidPartitions);
        TopicDescription expanded = await WaitForConditionAsync(
            async () => (await admin.DescribeTopicsAsync([valid]))[valid],
            description => description.Partitions.Count == 2);
        await Assert.That(expanded.Partitions.Count).IsEqualTo(2);
        await Assert.That((await admin.DescribeTopicsAsync([rejected]))[rejected].Partitions.Count).IsEqualTo(3);
    }
}
