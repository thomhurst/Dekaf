using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[SupportsKafka(420)]
[NotInParallel("ShareConsumerKafka42")]
public class ShareGroupOffsetQueryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Query_MultipleGroupsMatchesSingleGroupOffsets()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string firstGroup = $"share-query-{Guid.NewGuid():N}";
        string secondGroup = $"share-query-{Guid.NewGuid():N}";
        await using Producer.IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        // Produce before any poll and read from the earliest offset. Priming with a cancelled
        // poll can strand the record in a ShareFetch the broker completes after cancellation,
        // which hides it for the 15 s acquisition lock and consumes most of the deadline.
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 1);
        await using IKafkaShareConsumer<string, string> first = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(firstGroup)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
        await using IKafkaShareConsumer<string, string> second = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(secondGroup)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
        first.Subscribe(topic);
        second.Subscribe(topic);
        // The deadline now also covers each consumer's group join, which priming used to absorb.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        foreach (IKafkaShareConsumer<string, string> consumer in new[] { first, second })
        {
            bool received = false;
            await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(deadline.Token))
            {
                consumer.Acknowledge(record, AcknowledgeType.Accept);
                received = true;
                break;
            }

            await Assert.That(received).IsTrue();
            await consumer.CommitAsync();
        }

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await Assert.That(await admin.ListShareGroupOffsetsAsync(
            new Dictionary<string, ListShareGroupOffsetsSpec>(), new()
            {
                TimeoutMs = 0
            }, deadline.Token)).IsEmpty();
        var partition = new TopicPartition(topic, 0);
        IReadOnlyDictionary<string, ShareGroupOffsetsResult> result = await admin.ListShareGroupOffsetsAsync(new Dictionary<string, ListShareGroupOffsetsSpec>
        {
            [firstGroup] = new(),
            [secondGroup] = new() { TopicPartitions = [partition] },
            ["empty-selection"] = new() { TopicPartitions = [] },
            [$"missing-{Guid.NewGuid():N}"] = new()
        }, cancellationToken: deadline.Token);
        foreach (string groupId in new[] { firstGroup, secondGroup })
        {
            IReadOnlyList<ShareGroupOffsetDescription> single = await admin.DescribeShareGroupOffsetsAsync(groupId, [partition], deadline.Token);
            await Assert.That(result[groupId].ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(result[groupId].Offsets[partition].StartOffset).IsEqualTo(single.Single().StartOffset);
            await Assert.That(result[groupId].Offsets[partition].LeaderEpoch).IsEqualTo(single.Single().LeaderEpoch);
            await Assert.That(result[groupId].Offsets[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        }

        await Assert.That(result["empty-selection"].Offsets).IsEmpty();
        ShareGroupOffsetsResult missing = result.Single(pair => pair.Key.StartsWith("missing-", StringComparison.Ordinal)).Value;
        await Assert.That(missing.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(missing.Offsets).IsEmpty();
    }
}
