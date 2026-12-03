using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[SupportsKafka(420)]
public class ShareConsumerOffsetResetTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ConfiguredReset_ConsumesRecordsProducedBeforeJoin(bool byDuration, bool sharedConnections)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"share-reset-{Guid.NewGuid():N}";
        await using Producer.IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(timeout.Token);
        await producer.ProduceAsync(topic, "key", "before-join", timeout.Token);
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        ShareConsumerBuilder<string, string> builder = sharedConnections
            ? client.CreateShareConsumer<string, string>(group)
            : Kafka.CreateShareConsumer<string, string>().WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group);
        if (byDuration)
        {
            builder.WithAutoOffsetResetByDuration(TimeSpan.FromDays(1));
        }
        else
        {
            builder.WithAutoOffsetReset(AutoOffsetReset.Earliest);
        }

        await using IKafkaShareConsumer<string, string> consumer = await builder.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .SubscribeTo(topic).BuildAsync(timeout.Token);
        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
        {
            await Assert.That(record.Value).IsEqualTo("before-join");
            consumer.Acknowledge(record);
            break;
        }

        await consumer.CommitAsync(timeout.Token);
        await consumer.CloseAsync(timeout.Token);
        // The borrowed admin client must not dispose the root's shared infrastructure.
        if (sharedConnections)
        {
            await using Producer.IKafkaProducer<string, string> sharedProducer = await client.CreateProducer<string, string>().BuildAsync(timeout.Token);
            await sharedProducer.ProduceAsync(topic, "key", "after-close", timeout.Token);
        }
    }

    [Test]
    [Arguments(null, "by_duration:PT2H")]
    [Arguments(AutoOffsetReset.Earliest, "earliest")]
    [Arguments(AutoOffsetReset.Latest, "latest")]
    public async Task Initialization_ChangesOnlyExplicitGroupSetting(AutoOffsetReset? reset, string expectedReset)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string group = $"share-reset-config-{Guid.NewGuid():N}";
        var resource = new ConfigResource { Type = ConfigResourceType.Group, Name = group };
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [resource] = [ConfigAlter.Set("share.auto.offset.reset", "by_duration:PT2H")]
        }, cancellationToken: timeout.Token);
        await WaitForResetAsync("by_duration:PT2H");
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group);
        if (reset is { } policy)
        {
            builder.WithAutoOffsetReset(policy);
        }

        await using IKafkaShareConsumer<string, string> consumer = await builder.BuildAsync(timeout.Token);
        await WaitForResetAsync(expectedReset);

        // A repeated InitializeAsync must not overwrite later changes by an administrator.
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [resource] = [ConfigAlter.Set("share.auto.offset.reset", "by_duration:PT1H")]
        }, cancellationToken: timeout.Token);
        await WaitForResetAsync("by_duration:PT1H");
        await consumer.InitializeAsync(timeout.Token);
        await Assert.That(await ReadResetAsync()).IsEqualTo("by_duration:PT1H");

        Task WaitForResetAsync(string expected)
        {
            return WaitForConditionAsync(ReadResetAsync, value => value == expected,
                description: $"share.auto.offset.reset for {group} to become {expected}");
        }

        async Task<string?> ReadResetAsync()
        {
            IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs =
                await admin.DescribeConfigsAsync([resource], cancellationToken: timeout.Token);
            return configs[resource].Single(config => config.Name == "share.auto.offset.reset").Value;
        }
    }
}
