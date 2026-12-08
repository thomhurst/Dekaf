using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
public class ManualAssignmentGroupTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ManuallyAssignedConsumers_AreNotGroupMembers()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"manual-assign-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        await producer.ProduceAsync(topic, "key", "value");
        await using IKafkaConsumer<string, string> first = await BuildConsumerAsync();
        await using IKafkaConsumer<string, string> second = await BuildConsumerAsync();

        first.Assign(partition);
        second.Assign(partition);

        // Both consumers read the partition, so neither took it from the other.
        await Assert.That((await first.ConsumeOneAsync(TimeSpan.FromSeconds(30)))!.Value.Offset).IsEqualTo(0);
        await Assert.That((await second.ConsumeOneAsync(TimeSpan.FromSeconds(30)))!.Value.Offset).IsEqualTo(0);
        await Assert.That(first.Assignment.SetEquals([partition])).IsTrue();
        await first.CommitAsync([new TopicPartitionOffset(topic, 0, 1)]);

        GroupDescription description = (await admin.DescribeConsumerGroupsAsync([group]))[group];
        await Assert.That(description.Members).IsEmpty();
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 0)]);
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(group))[partition]).IsEqualTo(0);
        await admin.DeleteConsumerGroupsAsync([group]);
        IReadOnlyList<GroupListing> remaining = await admin.ListConsumerGroupsAsync();
        await Assert.That(remaining.Any(listing => listing.GroupId == group)).IsFalse();

        ValueTask<IKafkaConsumer<string, string>> BuildConsumerAsync()
        {
            return Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .BuildAsync();
        }
    }
}
