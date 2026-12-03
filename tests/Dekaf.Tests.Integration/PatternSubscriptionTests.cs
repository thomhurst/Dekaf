using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for consumer pattern subscription (Subscribe with topic filter).
/// </summary>
[Category("ConsumerGroup")]
public class PatternSubscriptionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [SupportsKafka(410)]
    public async Task ServerPatternSubscription_ResolvesAssignedTopicAfterBootstrap(CancellationToken cancellationToken)
    {
        string prefix = $"server-pattern-{Guid.NewGuid():N}";
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(prefix)
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .SubscribeToPattern(prefix + "-.*")
            .BuildAsync(cancellationToken);

        string topic = prefix + "-orders";
        await KafkaContainer.CreateTopicAsync(topic);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "value", cancellationToken);

        Consumer.ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(record).IsNotNull();
        await Assert.That(record!.Value.Topic).IsEqualTo(topic);
    }

    [Test]
    public async Task PatternSubscription_MatchesExistingTopics()
    {
        string prefix = $"pattern-test-{Guid.NewGuid():N}";
        string topic1 = $"{prefix}-alpha";
        string topic2 = $"{prefix}-beta";
        string unrelatedTopic = $"other-{Guid.NewGuid():N}";

        await KafkaContainer.CreateTopicAsync(topic1);
        await KafkaContainer.CreateTopicAsync(topic2);
        await KafkaContainer.CreateTopicAsync(unrelatedTopic);

        // Produce a message to each matching topic
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic1,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic2,
            Key = "key2",
            Value = "value2"
        }, CancellationToken.None);

        await producer.FlushWithTimeoutAsync();

        // Subscribe with a filter matching the prefix
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"pattern-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic => topic.StartsWith(prefix, StringComparison.Ordinal));

        var messages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (Consumer.ConsumeResult<string, string> record in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(record.Value);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(2);
        await Assert.That(messages).Contains("value1");
        await Assert.That(messages).Contains("value2");
    }

    [Test]
    public async Task PatternSubscription_ExcludesNonMatchingTopics()
    {
        string prefix = $"include-{Guid.NewGuid():N}";
        string matchingTopic = $"{prefix}-match";
        string excludedTopic = $"exclude-{Guid.NewGuid():N}";

        await KafkaContainer.CreateTopicAsync(matchingTopic);
        await KafkaContainer.CreateTopicAsync(excludedTopic);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = matchingTopic,
            Key = "k1",
            Value = "included"
        }, CancellationToken.None);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = excludedTopic,
            Key = "k2",
            Value = "excluded"
        }, CancellationToken.None);

        await producer.FlushWithTimeoutAsync();

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"pattern-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic => topic.StartsWith(prefix, StringComparison.Ordinal));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("included");
    }

    [Test]
    public async Task PatternSubscription_SwitchToExplicitTopics_Works()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "explicit-value"
        }, CancellationToken.None);

        await producer.FlushWithTimeoutAsync();

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"pattern-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Start with pattern subscription
        consumer.Subscribe(t => t.Contains("nonexistent-pattern"));

        // Switch to explicit topic subscription
        consumer.Subscribe(topic);

        await Assert.That(consumer.Subscription).Contains(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("explicit-value");
    }

    [Test]
    public async Task PatternSubscription_Unsubscribe_StopsConsuming()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"pattern-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(t => t == topic);

        // Unsubscribe should clear the filter
        consumer.Unsubscribe();

        await Assert.That(consumer.Subscription.Count).IsEqualTo(0);
        await Assert.That(consumer.Assignment.Count).IsEqualTo(0);
    }
}
