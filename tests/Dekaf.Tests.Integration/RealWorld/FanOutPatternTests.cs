using Dekaf.Consumer;
using Dekaf.Producer;

#pragma warning disable CA2016 // Timeout cancellation token is a safety net; internal operations have their own timeouts

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for fan-out patterns where multiple independent consumer groups
/// each receive a full copy of all messages from the same topic.
/// Common in event-driven architectures where different services need the same data.
/// </summary>
[Category("MessagingPatterns")]
public sealed class FanOutPatternTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task FanOut_MultipleConsumerGroups_EachReceivesAllMessages(CancellationToken cancellationToken)
    {
        // Simulate: order-events consumed by billing, shipping, and notification services
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 10;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"order-{i}",
                Value = $"order-created-{i}"
            }, CancellationToken.None);
        }

        // Three independent consumer groups
        string billingGroup = $"billing-{Guid.NewGuid():N}";
        string shippingGroup = $"shipping-{Guid.NewGuid():N}";
        string notificationGroup = $"notification-{Guid.NewGuid():N}";

        List<ConsumeResult<string, string>> billingMessages = await ConsumeAllAsync(topic, billingGroup, MessageCount, cancellationToken);
        List<ConsumeResult<string, string>> shippingMessages = await ConsumeAllAsync(topic, shippingGroup, MessageCount, cancellationToken);
        List<ConsumeResult<string, string>> notificationMessages = await ConsumeAllAsync(topic, notificationGroup, MessageCount, cancellationToken);

        // Each group should get all messages independently
        await Assert.That(billingMessages).Count().IsEqualTo(MessageCount);
        await Assert.That(shippingMessages).Count().IsEqualTo(MessageCount);
        await Assert.That(notificationMessages).Count().IsEqualTo(MessageCount);

        // Verify message content is the same across groups
        var billingValues = billingMessages.Select(m => m.Value).OrderBy(v => v).ToList();
        var shippingValues = shippingMessages.Select(m => m.Value).OrderBy(v => v).ToList();
        var notificationValues = notificationMessages.Select(m => m.Value).OrderBy(v => v).ToList();

        await Assert.That(billingValues).IsEquivalentTo(shippingValues, StringComparer.Ordinal);
        await Assert.That(shippingValues).IsEquivalentTo(notificationValues, StringComparer.Ordinal);
    }

    [Test]
    public async Task FanOut_ConsumerGroupsAtDifferentSpeeds_IndependentProgress(CancellationToken cancellationToken)
    {
        // Fast consumer reads all, slow consumer reads partial - they don't affect each other
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 10;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Fast consumer reads all 10
        string fastGroup = $"fast-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> fastConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(fastGroup)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        fastConsumer.Subscribe(topic);

        var fastMessages = new List<ConsumeResult<string, string>>();
        using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts1.CancelAfter(TimeSpan.FromSeconds(15));
        await foreach (ConsumeResult<string, string> msg in fastConsumer.ConsumeAsync(cts1.Token))
        {
            fastMessages.Add(msg);
            if (fastMessages.Count >= MessageCount)
            {
                break;
            }
        }

        await fastConsumer.CommitAsync();

        // Slow consumer reads only 3 and commits
        string slowGroup = $"slow-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> slowConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(slowGroup)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        slowConsumer.Subscribe(topic);

        var slowMessages = new List<ConsumeResult<string, string>>();
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts2.CancelAfter(TimeSpan.FromSeconds(15));
        await foreach (ConsumeResult<string, string> msg in slowConsumer.ConsumeAsync(cts2.Token))
        {
            slowMessages.Add(msg);
            if (slowMessages.Count >= 3)
            {
                break;
            }
        }

        await slowConsumer.CommitAsync();

        await Assert.That(fastMessages).Count().IsEqualTo(MessageCount);
        await Assert.That(slowMessages).Count().IsEqualTo(3);

        // Verify fast consumer committed offset at 10
        long? fastOffset = await fastConsumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0));
        await Assert.That(fastOffset).IsEqualTo(MessageCount);

        // Verify slow consumer committed offset at 3
        long? slowOffset = await slowConsumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0));
        await Assert.That(slowOffset).IsEqualTo(3);
    }

    [Test]
    public async Task FanOut_NewConsumerGroupJoinsLate_GetsAllHistoricalMessages(CancellationToken cancellationToken)
    {
        // A new service joins after events have already been produced
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages before any consumer exists
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"historical-{i}"
            }, CancellationToken.None);
        }

        // Original consumer processes everything
        string originalGroup = $"original-{Guid.NewGuid():N}";
        List<ConsumeResult<string, string>> originalMessages = await ConsumeAllAsync(topic, originalGroup, 5, cancellationToken);
        await Assert.That(originalMessages).Count().IsEqualTo(5);

        // Produce more messages
        for (int i = 5; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"recent-{i}"
            }, CancellationToken.None);
        }

        // Late-joining consumer with Earliest offset reset gets ALL messages (0-9)
        string lateGroup = $"late-joiner-{Guid.NewGuid():N}";
        List<ConsumeResult<string, string>> lateMessages = await ConsumeAllAsync(topic, lateGroup, 10, cancellationToken);

        await Assert.That(lateMessages).Count().IsEqualTo(10);
        await Assert.That(lateMessages[0].Value).IsEqualTo("historical-0");
        await Assert.That(lateMessages[9].Value).IsEqualTo("recent-9");
    }

    [Test]
    public async Task FanOut_ConcurrentConsumerGroups_AllConsumeSimultaneously(CancellationToken cancellationToken)
    {
        // Multiple consumer groups consuming the same topic at the same time
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int MessageCount = 30;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"concurrent-value-{i}"
            }, CancellationToken.None);
        }

        // Launch 3 consumer groups consuming concurrently
        string[] groups = Enumerable.Range(0, 3)
            .Select(_ => $"concurrent-group-{Guid.NewGuid():N}")
            .ToArray();

        Task<List<ConsumeResult<string, string>>>[] consumeTasks = groups.Select(group => Task.Run(async () =>
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe(topic);

            var messages = new List<ConsumeResult<string, string>>();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                messages.Add(msg);
                if (messages.Count >= MessageCount)
                {
                    break;
                }
            }

            return messages;
        })).ToArray();

        List<ConsumeResult<string, string>>[] results = await Task.WhenAll(consumeTasks);

        // Each concurrent group should have received all messages
        foreach (List<ConsumeResult<string, string>> groupMessages in results)
        {
            await Assert.That(groupMessages).Count().IsEqualTo(MessageCount);
        }
    }

    private async Task<List<ConsumeResult<string, string>>> ConsumeAllAsync(
        string topic, string groupId, int expectedCount, CancellationToken testCancellationToken = default)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(testCancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= expectedCount)
            {
                break;
            }
        }

        return messages;
    }
}
