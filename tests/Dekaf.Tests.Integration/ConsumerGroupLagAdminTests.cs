using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>Consumer-group lag computed by the admin client from committed and end offsets.</summary>
[Category("ConsumerLag")]
public sealed class ConsumerGroupLagAdminTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Lag_ForConsumingGroupAndSecondGroup_JoinsCommittedAndEndOffsets(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string consumingGroup = $"lag-consumer-{Guid.NewGuid():N}";
        string adminGroup = $"lag-admin-{Guid.NewGuid():N}";
        var p0 = new TopicPartition(topic, 0);
        var p1 = new TopicPartition(topic, 1);
        var missing = new TopicPartition(topic, 5);

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken))
        {
            for (int i = 0; i < 10; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = topic, Partition = 0, Key = "k", Value = $"p0-{i}" }, cancellationToken);
            }

            for (int i = 0; i < 3; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = topic, Partition = 1, Key = "k", Value = $"p1-{i}" }, cancellationToken);
            }
        }

        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, consumingGroup, cancellationToken);
        await WaitForGroupCoordinatorAsync(admin, adminGroup, cancellationToken);

        await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumingGroup)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken))
        {
            consumer.Assign(p0);
            List<ConsumeResult<string, string>> consumed = await ConsumeMessagesAsync(consumer, 4);
            await CommitAndVerifyOffsetsAsync(consumer, consumed);
        }

        await admin.AlterConsumerGroupOffsetsAsync(adminGroup, [new TopicPartitionOffset(topic, 1, 1)], cancellationToken);

        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await admin.ListConsumerGroupLagAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec>
            {
                [consumingGroup] = new() { TopicPartitions = [p0, p1, missing] },
                [adminGroup] = new()
            },
            new ListConsumerGroupLagOptions { IsolationLevel = IsolationLevel.ReadCommitted },
            cancellationToken);

        ConsumerGroupLagResult consuming = results[consumingGroup];
        await Assert.That(consuming.ErrorCode).IsEqualTo(ErrorCode.None);
        ConsumerGroupPartitionLag consumed0 = consuming.Partitions[p0];
        await Assert.That(consumed0.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(consumed0.CommittedOffset).IsEqualTo(4);
        await Assert.That(consumed0.EndOffset).IsEqualTo(10);
        await Assert.That(consumed0.Lag).IsEqualTo(6);

        ConsumerGroupPartitionLag uncommitted = consuming.Partitions[p1];
        await Assert.That(uncommitted.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(uncommitted.CommittedOffset).IsNull();
        await Assert.That(uncommitted.EndOffset).IsEqualTo(3);
        await Assert.That(uncommitted.Lag).IsNull();

        ConsumerGroupPartitionLag nonexistent = consuming.Partitions[missing];
        await Assert.That(nonexistent.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(nonexistent.EndOffset).IsNull();
        await Assert.That(nonexistent.Lag).IsNull();

        ConsumerGroupLagResult second = await admin.ListConsumerGroupLagAsync(adminGroup, cancellationToken: cancellationToken);
        await Assert.That(second.Partitions.Keys).IsEquivalentTo([p1], EqualityComparer<TopicPartition>.Default);
        await Assert.That(second.Partitions[p1].Lag).IsEqualTo(2);
        await Assert.That(results[adminGroup].Partitions[p1].Lag).IsEqualTo(2);
    }
}
