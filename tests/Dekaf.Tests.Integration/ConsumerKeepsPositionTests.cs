using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// A second Assign or Subscribe keeps the position of the partitions the consumer still has: no
/// record is skipped or returned again.
/// </summary>
[Category("ConsumerGroup")]
public sealed class ConsumerKeepsPositionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private static readonly TimeSpan s_readTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_quietTimeout = TimeSpan.FromSeconds(5);

    [Test]
    [MatrixDataSource]
    public async Task Assign_PartitionStaysAssigned_ContinuesAfterTheLastReturnedRecord(
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix("Same", "Added", "FromSubscribe")] string transition)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        await ProduceAsync(topic, partition: 0, count: 5);
        var first = new TopicPartition(topic, 0);
        var second = new TopicPartition(topic, 1);
        string groupId = $"keep-assign-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(
            groupId, AutoOffsetReset.Earliest, commitMode);
        if (transition == "FromSubscribe")
        {
            consumer.Subscribe(topic);
        }
        else
        {
            consumer.Partitions.Assign(first);
        }

        await AssertReadsAsync(consumer, topic, 0);

        if (transition == "Added")
        {
            consumer.Partitions.Assign(first, second);
        }
        else
        {
            consumer.Partitions.Assign(first);
        }

        await AssertReadsAsync(consumer, topic, 1, 2, 3, 4);
        await consumer.CommitAsync();
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(groupId))[first]).IsEqualTo(5);

        if (transition == "Added")
        {
            await ProduceAsync(topic, partition: 1, count: 1);
            ConsumeResult<string, string>? added = await consumer.ConsumeOneAsync(s_readTimeout);
            await Assert.That(added!.Value.Partition).IsEqualTo(1);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task Subscribe_TopicStaysSubscribed_ContinuesAfterTheLastReturnedRecord(
        [Matrix(AutoOffsetReset.Earliest, AutoOffsetReset.Latest)] AutoOffsetReset reset,
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix("Same", "Added", "Filter")] string second)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string otherTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(
            $"keep-subscribe-{Guid.NewGuid():N}", reset, commitMode);
        consumer.Subscribe(topic);
        await WaitForPositionAsync(consumer, new TopicPartition(topic, 0));
        await ProduceAsync(topic, partition: 0, count: 5);
        await AssertReadsAsync(consumer, topic, 0, 1);

        switch (second)
        {
            case "Same":
                consumer.Subscribe(topic);
                break;
            case "Added":
                consumer.Subscribe(topic, otherTopic);
                break;
            default:
                consumer.Subscribe(name => name == topic || name == otherTopic);
                break;
        }

        await AssertReadsAsync(consumer, topic, 2, 3, 4);
        if (second != "Same")
        {
            await WaitForPositionAsync(consumer, new TopicPartition(otherTopic, 0));
            await ProduceAsync(otherTopic, partition: 0, count: 1);
            await AssertReadsAsync(consumer, otherTopic, 0);
        }
    }

    [Test]
    [Arguments(OffsetCommitMode.Manual)]
    [Arguments(OffsetCommitMode.Auto)]
    public async Task Subscribe_TopicRemoved_ReturnsNoMoreOfItsRecords(OffsetCommitMode commitMode)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string otherTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await ProduceAsync(topic, partition: 0, count: 5);
        await ProduceAsync(otherTopic, partition: 0, count: 1);
        var removed = new TopicPartition(topic, 0);
        string groupId = $"keep-remove-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(
            groupId, AutoOffsetReset.Earliest, commitMode);
        consumer.Subscribe(topic);
        await AssertReadsAsync(consumer, topic, 0, 1);

        consumer.Subscribe(otherTopic);

        await AssertReadsAsync(consumer, otherTopic, 0);
        await Assert.That(await consumer.ConsumeOneAsync(s_quietTimeout)).IsNull();
        await Assert.That(() => consumer.Assignment.Contains(removed))
            .Eventually(assigned => assigned.IsFalse(), s_readTimeout);

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        if (commitMode == OffsetCommitMode.Auto)
        {
            // Offset 0 is proven processed. Offset 1 is too once the consumer reads again, unless
            // the group revoked the partition first.
            await Assert.That(async () => (await admin.ListConsumerGroupOffsetsAsync(groupId)).GetValueOrDefault(removed, -1))
                .Eventually(offset => offset.IsBetween(1, 2), s_readTimeout);
        }
        else
        {
            await Assert.That((await admin.ListConsumerGroupOffsetsAsync(groupId)).ContainsKey(removed)).IsFalse();
        }
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(
        string groupId,
        AutoOffsetReset reset,
        OffsetCommitMode commitMode)
    {
        // No periodic commit in the test: only the revocation and explicit commits count.
        return await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(reset)
            .WithOffsetCommitMode(commitMode)
            .WithAutoCommitInterval(TimeSpan.FromMinutes(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
    }

    private async Task ProduceAsync(string topic, int partition, int count)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = "key",
                Value = $"value-{i}"
            });
        }
    }

    private static async Task WaitForPositionAsync(IKafkaConsumer<string, string> consumer, TopicPartition partition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (consumer.Positions.GetPosition(partition) is null)
        {
            await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), timeout.Token)).IsNull();
        }
    }

    private static async Task AssertReadsAsync(IKafkaConsumer<string, string> consumer, string topic, params long[] offsets)
    {
        foreach (long offset in offsets)
        {
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(s_readTimeout);
            await Assert.That(record).IsNotNull();
            await Assert.That((record!.Value.Topic, record.Value.Offset)).IsEqualTo((topic, offset));
        }
    }
}
