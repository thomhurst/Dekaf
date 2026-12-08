using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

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

    [Test]
    public async Task ManuallyAssignedConsumer_CannotCommitWhileGroupHasMembers()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"manual-commit-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        await producer.ProduceAsync(topic, "key", "first");
        await producer.ProduceAsync(topic, "key", "second");
        await using IKafkaConsumer<string, string> manual = await BuildConsumerAsync(OffsetCommitMode.Manual);
        await using IKafkaConsumer<string, string> automatic = await BuildConsumerAsync(OffsetCommitMode.Auto);
        await using IKafkaConsumer<string, string> member = await BuildConsumerAsync(OffsetCommitMode.Manual);
        manual.Assign(partition);
        automatic.Assign(partition);

        // The group has no members yet, so the commit succeeds.
        await manual.CommitAsync([new TopicPartitionOffset(topic, 0, 0)]);

        member.Subscribe(topic);
        await Assert.That((await member.ConsumeOneAsync(TimeSpan.FromSeconds(60)))!.Value.Offset).IsEqualTo(0);
        await Assert.That((await manual.ConsumeOneAsync(TimeSpan.FromSeconds(30)))!.Value.Offset).IsEqualTo(0);

        GroupException? explicitFailure = await Assert.That(async () =>
            await manual.CommitAsync([new TopicPartitionOffset(topic, 0, 1)])).Throws<GroupException>();
        GroupException? storedFailure = await Assert.That(async () =>
            await manual.CommitAsync()).Throws<GroupException>();
        await Assert.That(explicitFailure!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(storedFailure!.ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);

        // The second record proves the first, so the close has an offset to commit. Close ignores the rejection.
        await Assert.That((await automatic.ConsumeOneAsync(TimeSpan.FromSeconds(30)))!.Value.Offset).IsEqualTo(0);
        await Assert.That((await automatic.ConsumeOneAsync(TimeSpan.FromSeconds(30)))!.Value.Offset).IsEqualTo(1);
        await automatic.CloseAsync();
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(group))[partition]).IsEqualTo(0);

        // The rejected offset stays stored and can be committed after the last member leaves.
        await member.CloseAsync();
        await manual.CommitAsync();
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(group))[partition]).IsEqualTo(1);

        ValueTask<IKafkaConsumer<string, string>> BuildConsumerAsync(OffsetCommitMode mode)
        {
            return Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(mode)
                .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100))
                .BuildAsync();
        }
    }
}
