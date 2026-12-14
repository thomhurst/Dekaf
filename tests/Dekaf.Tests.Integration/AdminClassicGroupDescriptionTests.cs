using Dekaf.Admin;
using Dekaf.Protocol;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class AdminClassicGroupDescriptionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [SkipWhenNativeAot("Confluent.Kafka native delegate binding requires runtime reflection.")]
    public async Task ConsumerProtocolGroup_IsListedButNotDescribedAsClassic()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"consumer-description-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using IAdminClient admin = client.CreateAdminClient().Build();
        await using Producer.IKafkaProducer<string, string> producer = await client.CreateProducer<string, string>().BuildAsync();
        await producer.ProduceAsync(topic, "key", "value");
        using ConfluentKafka.IConsumer<string, string> consumer = new ConfluentKafka.ConsumerBuilder<string, string>(new ConfluentKafka.ConsumerConfig
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            GroupId = group,
            GroupProtocol = ConfluentKafka.GroupProtocol.Consumer,
            AutoOffsetReset = ConfluentKafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        consumer.Subscribe(topic);
        try
        {
            ConfluentKafka.ConsumeResult<string, string> consumed = consumer.Consume(timeout.Token);
            consumer.Commit(consumed);
            GroupListing listing = (await admin.ListGroupsAsync(cancellationToken: timeout.Token))
                .Single(item => item.GroupId == group);
            await Assert.That(listing.GroupType).IsEqualTo("consumer");
            ClassicGroupDescriptionResult result = (await admin.DescribeClassicGroupsAsync([group], cancellationToken: timeout.Token))[group];
            await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            await Assert.That(result.Description).IsNull();
            GroupDescription description = (await admin.DescribeConsumerGroupsAsync([group], timeout.Token))[group];
            await Assert.That(description.Members.Any(member => member.MemberId == consumer.MemberId)).IsTrue();
        }
        finally
        {
            consumer.Close();
        }
    }

    [Test]
    [SkipWhenNativeAot("Confluent.Kafka native delegate binding requires runtime reflection.")]
    public async Task ClassicConsumer_PreservesMemberAssignmentAndEmptyStateAfterLeave()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"classic-description-{Guid.NewGuid():N}";
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using IAdminClient admin = client.CreateAdminClient().Build();
        await using Producer.IKafkaProducer<string, string> producer = await client.CreateProducer<string, string>().BuildAsync();
        await producer.ProduceAsync(topic, "key", "value");
        using ConfluentKafka.IConsumer<string, string> consumer = new ConfluentKafka.ConsumerBuilder<string, string>(new ConfluentKafka.ConsumerConfig
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            GroupId = group,
            GroupProtocol = ConfluentKafka.GroupProtocol.Classic,
            PartitionAssignmentStrategy = ConfluentKafka.PartitionAssignmentStrategy.Range,
            AutoOffsetReset = ConfluentKafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        consumer.Subscribe(topic);
        ConfluentKafka.ConsumeResult<string, string> consumed = consumer.Consume(timeout.Token);
        consumer.Commit(consumed);
        IReadOnlyDictionary<string, ClassicGroupDescriptionResult> results = await admin.DescribeClassicGroupsAsync([group, group + "-missing"],
            new()
            {
                IncludeAuthorizedOperations = true
            }, timeout.Token);
        await Assert.That(results[group].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[group + "-missing"].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(results[group + "-missing"].Description).IsNull();
        ClassicGroupDescription description = results[group].Description!;
        await Assert.That(description.ProtocolType).IsEqualTo("consumer");
        await Assert.That(description.ProtocolData).IsEqualTo("range");
        await Assert.That(description.State).IsEqualTo("Stable");
        ClassicGroupMemberDescription member = description.Members.Single();
        await Assert.That(member.MemberId).IsEqualTo(consumer.MemberId);
        await Assert.That(member.Assignment!.Any(p => p.Topic == topic && p.Partition == consumed.Partition.Value)).IsTrue();
        await Assert.That(member.AssignmentData.IsEmpty).IsFalse();
        await Assert.That(member.Metadata.IsEmpty).IsFalse();
        // The existing consumer-description surface still uses its KIP-848/classic fallback.
        IReadOnlyDictionary<string, GroupDescription> legacy = await admin.DescribeConsumerGroupsAsync([group], timeout.Token);
        await Assert.That(legacy[group].Members.Single().Assignment!).IsEquivalentTo(member.Assignment!, EqualityComparer<TopicPartition>.Default);
        consumer.Close();
        IReadOnlyDictionary<string, ClassicGroupDescriptionResult> empty = await admin.DescribeClassicGroupsAsync([group], cancellationToken: timeout.Token);
        await Assert.That(empty[group].Description!.State).IsEqualTo("Empty");
        await Assert.That(empty[group].Description!.Members).IsEmpty();
    }
}
