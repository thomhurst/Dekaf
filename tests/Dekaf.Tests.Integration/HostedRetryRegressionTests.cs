using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Integration;

[Category("Messaging")]
public sealed class HostedRetryRegressionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(90_000)]
    public async Task FailureRouting_PreservesWireBytes(bool retry, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string target = topic + (retry ? "-retry-5m" : ".DLQ");
        await KafkaContainer.CreateTopicAsync(target, partitions: 1);
        await using Producer.IKafkaProducer<byte[]?, byte[]?> producer = await Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken);
        IKafkaConsumer<byte[]?, byte[]?> consumer = await Kafka.CreateConsumer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"routing-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
        await using var service = new RoutingService(consumer, topic, new DeadLetterOptions
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            RetryTopics = retry ? new RetryTopicOptions { Delays = [TimeSpan.FromMinutes(5)] } : null
        });
        byte[]?[] payloads = [null, [], [0, 128, 255]];
        await service.StartAsync(cancellationToken);
        try
        {
            foreach (byte[]? payload in payloads)
            {
                await producer.ProduceAsync(topic, payload, payload, cancellationToken);
            }

            await using IKafkaConsumer<byte[]?, byte[]?> verifier = await Kafka.CreateConsumer<byte[]?, byte[]?>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
            verifier.Assign(new TopicPartition(target, 0));
            foreach (byte[]? expected in payloads)
            {
                ConsumeResult<byte[]?, byte[]?>? record = await verifier.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
                await Assert.That(record).IsNotNull();
                if (expected is null)
                {
                    await Assert.That(record!.Value.Key).IsNull();
                    await Assert.That(record.Value.Value).IsNull();
                }
                else
                {
                    await Assert.That(record!.Value.Key).IsNotNull();
                    await Assert.That(record.Value.Value).IsNotNull();
                    await Assert.That(record.Value.Key!.AsSpan().SequenceEqual(expected)).IsTrue();
                    await Assert.That(record.Value.Value!.AsSpan().SequenceEqual(expected)).IsTrue();
                }
            }
        }
        finally
        {
            await service.StopAsync(cancellationToken);
        }
    }

    [Test]
    [Timeout(90_000)]
    public async Task ReplayedRetryHeadersOnSourceTopic_AreIgnored(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string retryTopic = topic + "-retry-5m";
        await KafkaContainer.CreateTopicAsync(retryTopic, partitions: 1);
        await using Producer.IKafkaProducer<byte[]?, byte[]?> producer = await Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken);
        IKafkaConsumer<byte[]?, byte[]?> consumer = await Kafka.CreateConsumer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"replay-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
        await using var service = new RoutingService(consumer, topic, new DeadLetterOptions
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromMinutes(5)] }
        });
        await service.StartAsync(cancellationToken);
        try
        {
            // A retry copy replayed to its source topic with its headers intact. Before the fix,
            // the future due time paused the source partition for a day, and the forged source
            // topic and failure count chose an unsubscribed destination.
            long dueAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
            await producer.ProduceAsync(new Dekaf.Producer.ProducerMessage<byte[]?, byte[]?>
            {
                Topic = topic,
                Key = [1],
                Value = [2],
                Headers = new Dekaf.Serialization.Headers()
                    .Add("app", "kept")
                    .Add(RetryTopicHeaders.SourceTopicKey, "unrelated")
                    .Add(RetryTopicHeaders.FailureCountKey, "9")
                    .Add(RetryTopicHeaders.DueTimestampMsKey, dueAt.ToString(System.Globalization.CultureInfo.InvariantCulture))
            }, cancellationToken);

            await using IKafkaConsumer<byte[]?, byte[]?> verifier = await Kafka.CreateConsumer<byte[]?, byte[]?>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
            verifier.Assign(new TopicPartition(retryTopic, 0));
            ConsumeResult<byte[]?, byte[]?>? record = await verifier.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);

            await Assert.That(record).IsNotNull();
            IReadOnlyList<Serialization.Header> headers = record!.Value.Headers;
            await Assert.That(headers.First(header => header.Key == "app").GetValueAsString()).IsEqualTo("kept");
            await Assert.That(RetryTopicHeaders.GetSourceTopic(headers)).IsEqualTo(topic);
            await Assert.That(RetryTopicHeaders.GetFailureCount(headers)).IsEqualTo(1);
            await Assert.That(service.ProcessedCount).IsEqualTo(1);
        }
        finally
        {
            await service.StopAsync(cancellationToken);
        }
    }

    [Test]
    [Timeout(90_000)]
    public async Task ReplayedDeadLetterRecord_FailsAgain_DescribesOnlyLatestFailure(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string deadLetterTopic = topic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(deadLetterTopic, partitions: 1);
        await using Producer.IKafkaProducer<byte[]?, byte[]?> producer = await Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken);
        IKafkaConsumer<byte[]?, byte[]?> consumer = await Kafka.CreateConsumer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"dlq-replay-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
        await using var service = new RoutingService(consumer, topic, new DeadLetterOptions
        {
            BootstrapServers = KafkaContainer.BootstrapServers
        });
        await service.StartAsync(cancellationToken);
        try
        {
            await using IKafkaConsumer<byte[]?, byte[]?> verifier = await Kafka.CreateConsumer<byte[]?, byte[]?>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
            verifier.Assign(new TopicPartition(deadLetterTopic, 0));

            Serialization.Headers replayHeaders = new Dekaf.Serialization.Headers().Add("app", "kept");
            for (int failure = 0; failure < 2; failure++)
            {
                Producer.RecordMetadata source = await producer.ProduceAsync(new Dekaf.Producer.ProducerMessage<byte[]?, byte[]?>
                {
                    Topic = topic,
                    Key = [1],
                    Value = [2],
                    Headers = replayHeaders
                }, cancellationToken);

                ConsumeResult<byte[]?, byte[]?>? record = await verifier.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);

                await Assert.That(record).IsNotNull();
                IReadOnlyList<Serialization.Header> headers = record!.Value.Headers;
                await Assert.That(headers.Count(header => header.Key.StartsWith("dlq.", StringComparison.Ordinal))).IsEqualTo(7);
                await Assert.That(headers.Single(header => header.Key == "app").GetValueAsString()).IsEqualTo("kept");
                await Assert.That(headers.Single(header => header.Key == DeadLetterHeaders.SourceOffsetKey).GetValueAsString())
                    .IsEqualTo(source.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture));

                replayHeaders = new Dekaf.Serialization.Headers();
                foreach (Serialization.Header header in headers)
                {
                    replayHeaders.Add(header.Key, header.GetValueAsString()!);
                }
            }
        }
        finally
        {
            await service.StopAsync(cancellationToken);
        }
    }

    private sealed class RoutingService(IKafkaConsumer<byte[]?, byte[]?> consumer, string topic, DeadLetterOptions options)
        : KafkaConsumerService<byte[]?, byte[]?>(consumer, NullLogger.Instance, options,
            serviceOptions: new KafkaConsumerServiceOptions { DrainOnShutdown = false })
    {
        private int _processedCount;

        public int ProcessedCount => Volatile.Read(ref _processedCount);

        protected override IEnumerable<string> Topics => [topic];
        protected override ValueTask ProcessAsync(ConsumeResult<byte[]?, byte[]?> result, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _processedCount);
            throw new InvalidOperationException("Route the original record bytes.");
        }
    }
}
