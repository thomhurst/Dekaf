using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for consumer lag tracking via watermark offsets and position.
/// </summary>
[Category("ConsumerLag")]
public sealed class ConsumerLagTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ConsumerLag_PartiallyConsumed_ReportsCorrectLag()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int TotalMessages = 20;
        const int ConsumeCount = 10;

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < TotalMessages; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Consume only half
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= ConsumeCount)
            {
                break;
            }
        }

        // Check position (next offset to consume)
        long? position = consumer.GetPosition(tp);
        await Assert.That(position).IsNotNull();
        await Assert.That(position!.Value).IsEqualTo(ConsumeCount);

        // Check high watermark
        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(tp);
        await Assert.That(watermarks.High).IsEqualTo(TotalMessages);

        // Lag = high watermark - position
        long lag = watermarks.High - position.Value;
        await Assert.That(lag).IsEqualTo(TotalMessages - ConsumeCount);
    }

    [Test]
    public async Task ConsumerLag_FullyConsumed_LagIsZero()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int TotalMessages = 5;

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < TotalMessages; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Consume all messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= TotalMessages)
            {
                break;
            }
        }

        long? position = consumer.GetPosition(tp);
        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(tp);

        long lag = watermarks.High - position!.Value;
        await Assert.That(lag).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumerLag_MultiPartition_PerPartitionLag()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        // Produce different amounts to each partition
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // 5 messages to partition 0
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"p0-key-{i}",
                Value = $"p0-value-{i}",
                Partition = 0
            }, CancellationToken.None);
        }

        // 3 messages to partition 1
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"p1-key-{i}",
                Value = $"p1-value-{i}",
                Partition = 1
            }, CancellationToken.None);
        }

        // 2 messages to partition 2
        for (int i = 0; i < 2; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"p2-key-{i}",
                Value = $"p2-value-{i}",
                Partition = 2
            }, CancellationToken.None);
        }

        // Consume only from partitions 0 and 1, partially
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp0 = new TopicPartition(topic, 0);
        var tp1 = new TopicPartition(topic, 1);
        var tp2 = new TopicPartition(topic, 2);

        // Query watermarks from cluster for all partitions
        WatermarkOffsets wm0 = await consumer.QueryWatermarkOffsetsAsync(tp0);
        WatermarkOffsets wm1 = await consumer.QueryWatermarkOffsetsAsync(tp1);
        WatermarkOffsets wm2 = await consumer.QueryWatermarkOffsetsAsync(tp2);

        await Assert.That(wm0.High).IsEqualTo(5);
        await Assert.That(wm1.High).IsEqualTo(3);
        await Assert.That(wm2.High).IsEqualTo(2);

        // Total lag without consuming = sum of all watermarks
        long totalLag = wm0.High + wm1.High + wm2.High;
        await Assert.That(totalLag).IsEqualTo(10);
    }
}
