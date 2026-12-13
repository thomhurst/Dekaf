using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[SupportsKafka(420)]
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

    [Test]
    public async Task DescribeAndQuery_WithoutStoredOffset_ReturnNoOffset(CancellationToken cancellationToken)
    {
        // InMemoryShareGroupOffsetQueryTests and InMemoryShareGroupDescriptionTests expect the same results from
        // the in-memory admin client. A missing partition of an existing topic is not queried here: Kafka 4.4.0
        // sometimes never answers that request.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string existing = $"share-existing-{Guid.NewGuid():N}";
        string missing = $"share-missing-{Guid.NewGuid():N}";
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, existing, cancellationToken);
        await WaitForGroupCoordinatorAsync(admin, missing, cancellationToken);
        await admin.AlterShareGroupOffsetsAsync(
            existing, [new() { TopicPartition = new(topic, 0), StartOffset = 0 }], cancellationToken);
        TopicPartition[] partitions = [new(topic, 1), new($"missing-topic-{Guid.NewGuid():N}", 0)];

        foreach (string groupId in new[] { existing, missing })
        {
            IReadOnlyList<ShareGroupOffsetDescription> described =
                await admin.DescribeShareGroupOffsetsAsync(groupId, partitions, cancellationToken);
            IReadOnlyDictionary<string, ShareGroupOffsetsResult> listed = await admin.ListShareGroupOffsetsAsync(
                new Dictionary<string, ListShareGroupOffsetsSpec> { [groupId] = new() { TopicPartitions = partitions } },
                cancellationToken: cancellationToken);

            await Assert.That(described.Select(static offset => offset.TopicPartition)).IsEquivalentTo(partitions, EqualityComparer<TopicPartition>.Default);
            await Assert.That(listed[groupId].Offsets.Keys).IsEquivalentTo(partitions, EqualityComparer<TopicPartition>.Default);
            foreach (ShareGroupOffsetDescription offset in described.Concat(listed[groupId].Offsets.Values))
            {
                await Assert.That((offset.StartOffset, offset.LeaderEpoch, offset.Lag, offset.ErrorCode))
                    .IsEqualTo((-1L, 0, -1L, ErrorCode.None));
            }
        }

        ShareGroupDescription group = (await admin.DescribeShareGroupsAsync([existing], cancellationToken))[existing];
        await Assert.That(group.GroupState).IsEqualTo("Empty");
        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DescribeShareGroupsAsync([existing, missing], cancellationToken));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo(missing);
    }
}
