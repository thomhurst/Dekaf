using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Broker-side share-group dead-letter queues (KIP-1191). Kafka 4.4 clusters finalize share.version=2 by default.
/// </summary>
[Category("ShareConsumer")]
public class ShareConsumerDeadLetterQueueTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [SupportsKafka(440)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedRecord_IsWrittenToDeadLetterTopic(bool copyRecord)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        (string topic, string deadLetterTopic, string group) = await CreateTopicsAsync(timeout.Token);
        await ProduceSourceRecordAsync(topic, timeout.Token);

        await using IKafkaShareConsumer<string, string> consumer = await BuildConsumerAsync(group, deadLetterTopic, copyRecord, topic, timeout.Token);
        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync(timeout.Token);

        await AssertDeadLetterRecordAsync(deadLetterTopic, topic, group, copyRecord, expectedDeliveryCount: 1, timeout.Token);
    }

    [Test]
    [SupportsKafka(440)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordPastDeliveryLimit_IsWrittenToDeadLetterTopic(bool copyRecord)
    {
        const int DeliveryLimit = 2;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        (string topic, string deadLetterTopic, string group) = await CreateTopicsAsync(timeout.Token);
        await using (IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build())
        {
            await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
            {
                [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                    [ConfigAlter.Set("share.delivery.count.limit", DeliveryLimit.ToString(System.Globalization.CultureInfo.InvariantCulture))]
            }, cancellationToken: timeout.Token);
        }

        await ProduceSourceRecordAsync(topic, timeout.Token);

        await using IKafkaShareConsumer<string, string> consumer = await BuildConsumerAsync(group, deadLetterTopic, copyRecord, topic, timeout.Token);
        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
        {
            // Each release makes the record available again until the broker archives it at the limit.
            consumer.Acknowledge(record, AcknowledgeType.Release);
            await consumer.CommitAsync(timeout.Token);
            if (record.DeliveryCount >= DeliveryLimit)
            {
                break;
            }
        }

        await AssertDeadLetterRecordAsync(deadLetterTopic, topic, group, copyRecord, DeliveryLimit, timeout.Token);
    }

    [Test]
    [SupportsKafka(420)]
    public async Task DeadLetterConfig_IsRejectedBeforeKafka44AndAppliedAfter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string group = $"share-dlq-config-{Guid.NewGuid():N}";
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithDeadLetterQueue("dlq.config", copyRecord: true);

        if (KafkaContainer.Version < 440)
        {
            // Older brokers do not know the KIP-1191 group configs, so initialization fails before joining.
            KafkaException? exception = await Assert.That(async () => await builder.BuildAsync(timeout.Token)).Throws<KafkaException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
            return;
        }

        await using IKafkaShareConsumer<string, string> consumer = await builder.BuildAsync(timeout.Token);
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        var resource = new ConfigResource { Type = ConfigResourceType.Group, Name = group };
        // The broker applies group configs asynchronously, so a describe straight after the consumer
        // joins can still return the defaults. Poll until the configured value is visible.
        IReadOnlyList<ConfigEntry> configs;
        while (true)
        {
            configs = (await admin.DescribeConfigsAsync([resource], cancellationToken: timeout.Token))[resource];
            if (configs.Single(config => config.Name == "errors.deadletterqueue.topic.name").Value == "dlq.config")
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }

        await Assert.That(configs.Single(config => config.Name == "errors.deadletterqueue.topic.name").Value).IsEqualTo("dlq.config");
        await Assert.That(configs.Single(config => config.Name == "errors.deadletterqueue.copy.record.enable").Value).IsEqualTo("true");
    }

    private async Task<(string Topic, string DeadLetterTopic, string Group)> CreateTopicsAsync(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string deadLetterTopic = $"dlq.{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.CreateTopicsAsync(
        [
            new NewTopic
            {
                Name = deadLetterTopic,
                Configs = new Dictionary<string, string> { ["errors.deadletterqueue.group.enable"] = "true" }
            }
        ], cancellationToken: cancellationToken);
        return (topic, deadLetterTopic, $"share-dlq-{Guid.NewGuid():N}");
    }

    private async Task ProduceSourceRecordAsync(string topic, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            // A spoofed context header must not survive into the dead-letter record.
            Headers = new Headers { { "app", "kept" }, { ShareGroupDeadLetterHeaders.GroupKey, "spoofed" } }
        }, cancellationToken);
    }

    private async Task<IKafkaShareConsumer<string, string>> BuildConsumerAsync(
        string group, string deadLetterTopic, bool copyRecord, string topic, CancellationToken cancellationToken)
    {
        return await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithDeadLetterQueue(deadLetterTopic, copyRecord)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .WithMaxPollRecords(1)
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);
    }

    private async Task AssertDeadLetterRecordAsync(
        string deadLetterTopic, string topic, string group, bool copyRecord, int expectedDeliveryCount, CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string?, string?> reader = await Kafka.CreateConsumer<string?, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"dlq-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(Serializers.NullableString)
            .WithValueDeserializer(Serializers.NullableString)
            .BuildAsync(cancellationToken);
        reader.Subscribe(deadLetterTopic);
        ConsumeResult<string?, string?>? result = await reader.ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(result).IsNotNull();
        ConsumeResult<string?, string?> deadLetter = result!.Value;
        IReadOnlyList<Header> headers = deadLetter.Headers;

        await Assert.That(ShareGroupDeadLetterHeaders.TryParse(headers, out ShareGroupDeadLetterContext context)).IsTrue();
        await Assert.That(context.Topic).IsEqualTo(topic);
        await Assert.That(context.Partition).IsEqualTo(0);
        await Assert.That(context.Offset).IsEqualTo(0L);
        await Assert.That(context.Group).IsEqualTo(group);
        await Assert.That(context.DeliveryCount).IsEqualTo(expectedDeliveryCount);
        await Assert.That(context.Message).IsNotNull();
        // The broker's context header replaces the spoofed original. Kafka 4.4.0 copies only the key and value.
        await Assert.That(headers.Count(header => header.Key == ShareGroupDeadLetterHeaders.GroupKey)).IsEqualTo(1);
        await Assert.That(deadLetter.Value).IsEqualTo(copyRecord ? "value" : null);
        await Assert.That(deadLetter.Key).IsEqualTo(copyRecord ? "key" : null);
    }
}
