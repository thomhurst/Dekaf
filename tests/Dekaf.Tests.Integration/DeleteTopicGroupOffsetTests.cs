using Dekaf.Admin;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

// InMemoryDeleteTopicOffsetsTests expects the same results from the in-memory cluster.
[Category("Transaction")]
public sealed class DeleteTopicGroupOffsetTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task DeleteTopic_RemovesCommittedOffsetsAndKeepsGroup(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"delete-topic-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 3)], cancellationToken);

        await admin.DeleteTopicsAsync([topic], cancellationToken: cancellationToken);
        await WaitForNoOffsetsAsync(admin, group, cancellationToken);

        GroupListing listing = (await admin.ListConsumerGroupsAsync(cancellationToken: cancellationToken))
            .Single(item => item.GroupId == group);
        await Assert.That(listing.State).IsEqualTo("Empty");
        GroupDescription description = (await admin.DescribeConsumerGroupsAsync([group], cancellationToken))[group];
        await Assert.That(description.State).IsEqualTo("Empty");
        await Assert.That(description.Members).IsEmpty();
    }

    [Test]
    public async Task DeleteTopic_RemovesOffsetsOfOpenTransaction(CancellationToken cancellationToken)
    {
        string deleted = await KafkaContainer.CreateTestTopicAsync();
        string kept = await KafkaContainer.CreateTestTopicAsync();
        string group = $"delete-topic-txn-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(deleted, 0, 2)], cancellationToken);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"delete-topic-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset(deleted, 0, 3), new TopicPartitionOffset(kept, 0, 4)], group, cancellationToken);

        // The coordinator removes the stored and the uncommitted offset of the topic together.
        await admin.DeleteTopicsAsync([deleted], cancellationToken: cancellationToken);
        await WaitForNoOffsetsAsync(admin, group, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // The coordinator can apply the commit after CommitAsync returns, so wait for stable offsets.
        var partitions = new Dictionary<string, ListConsumerGroupOffsetsSpec>
        {
            [group] = new() { TopicPartitions = [new(deleted, 0), new(kept, 0)] }
        };
        ConsumerGroupOffsetsResult result = (await admin.ListConsumerGroupOffsetsAsync(
            partitions, new ListConsumerGroupOffsetsOptions { RequireStable = true }, cancellationToken))[group];
        await Assert.That(result.Offsets[new(deleted, 0)].Offset).IsNull();
        await Assert.That(result.Offsets[new(kept, 0)].Offset!.Value.Offset).IsEqualTo(4);
    }

    // The broker removes the offsets shortly after it answers the topic deletion.
    private static async Task WaitForNoOffsetsAsync(IAdminClient admin, string group, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while ((await admin.ListConsumerGroupOffsetsAsync(group, timeout.Token)).Count != 0)
        {
            await Task.Delay(100, timeout.Token);
        }
    }
}
