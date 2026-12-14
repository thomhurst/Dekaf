using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>The consumer offset reset counter against a real broker (#4714).</summary>
[Category("ConsumerLag")]
public sealed class ConsumerOffsetResetMetricsTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task NewGroup_CountsOneResetPerPartition()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await ProduceAsync(topic, partition: 0, count: 1, cts.Token);
        await ProduceAsync(topic, partition: 1, count: 1, cts.Token);
        var resets = new ConcurrentQueue<string>();
        using MeterListener listener = CreateListener(topic, resets);

        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(cts.Token);
        consumer.Subscribe(topic);
        await ConsumeAsync(consumer, cts.Token);
        await ConsumeAsync(consumer, cts.Token);

        await Assert.That(resets).IsEquivalentTo(["0:no_committed_offset:earliest", "1:no_committed_offset:earliest"], StringComparer.Ordinal);
    }

    [Test]
    public async Task PositionBelowTheLogStart_CountsAnOutOfRangeReset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await ProduceAsync(topic, partition: 0, count: 10, cts.Token);
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [new TopicPartition(topic, 0)] = 5 },
            cancellationToken: cts.Token);
        var resets = new ConcurrentQueue<string>();
        using MeterListener listener = CreateListener(topic, resets);

        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(cts.Token);
        consumer.IncrementalAssign([new TopicPartitionOffset(topic, 0, 0)]);
        ConsumeResult<string, string> first = await ConsumeAsync(consumer, cts.Token);

        await Assert.That(first.Offset).IsEqualTo(5);
        await Assert.That(resets).IsEquivalentTo(["0:out_of_range:earliest"], StringComparer.Ordinal);
    }

    private async Task ProduceAsync(string topic, int partition, int count, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = topic, Partition = partition, Key = "key", Value = "value" },
                cancellationToken);
        }
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(CancellationToken cancellationToken)
    {
        return await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"offset-resets-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
    }

    private static async Task<ConsumeResult<string, string>> ConsumeAsync(
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cancellationToken) is { } result)
            {
                return result;
            }
        }
    }

    private static MeterListener CreateListener(string topic, ConcurrentQueue<string> resets)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "Dekaf" && instrument.Name == "dekaf.consumer.offset_resets")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = new Dictionary<string, object?>();
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                values.Add(tag.Key, tag.Value);
            }

            if (Equals(values["messaging.destination.name"], topic))
            {
                resets.Enqueue(
                    $"{values["messaging.destination.partition.id"]}:{values["dekaf.consumer.offset_reset.reason"]}:{values["dekaf.consumer.offset_reset.policy"]}");
            }
        });
        listener.Start();
        return listener;
    }
}
