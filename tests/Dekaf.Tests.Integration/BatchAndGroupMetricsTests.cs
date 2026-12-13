using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("Telemetry")]
public sealed class BatchAndGroupMetricsTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Timeout(90_000)]
    public async Task CompressedBatch_ReportsWireSizeAndRecordCount(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string client = $"batch-{Guid.NewGuid():N}";
        var samples = new ConcurrentQueue<(string Name, long Value)>();
        using MeterListener listener = Listen(client, "messaging.destination.name", topic,
            (name, value) => samples.Enqueue((name, value)));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId(client)
            .WithLinger(TimeSpan.FromSeconds(30))
            .WithBatchSize(65536)
            .UseGzipCompression()
            .BuildAsync(cancellationToken);

        string payload = new('x', 4096);
        for (int i = 0; i < 3; i++)
        {
            await producer.FireAsync(new ProducerMessage<string, string> { Topic = topic, Key = "k", Value = payload });
        }

        await producer.FlushAsync(cancellationToken);
        await Assert.That(samples.Count).IsEqualTo(2);
        await Assert.That(samples).Contains(("dekaf.producer.batch.records", 3L));
        long size = samples.Single(sample => sample.Name == "dekaf.producer.batch.size").Value;
        await Assert.That(size).IsGreaterThan(0);
        await Assert.That(size).IsLessThan(payload.Length);
    }

    [Test]
    [Timeout(90_000)]
    public async Task GroupGauges_MatchStatusBeforeJoinAndAfterRebalance(CancellationToken cancellationToken)
    {
        string first = await KafkaContainer.CreateTestTopicAsync();
        string second = await KafkaContainer.CreateTestTopicAsync();
        string group = $"group-{Guid.NewGuid():N}";
        string client = $"client-{Guid.NewGuid():N}";
        var values = new Dictionary<string, long>();
        using MeterListener listener = Listen(client, "messaging.consumer.group.name", group, values.Add);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId(client)
            .WithGroupId(group)
            .BuildAsync(cancellationToken);

        listener.RecordObservableInstruments();
        await Assert.That(values["dekaf.consumer.group.coordinator.id"]).IsEqualTo(-1);
        await Assert.That(values["dekaf.consumer.group.state"]).IsEqualTo(0);

        foreach (string[] topics in new[] { new[] { first }, new[] { first, second } })
        {
            consumer.Subscribe(topics);
            ConsumerGroupStatus status;
            do
            {
                await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
                status = ((IKafkaClientStatusProvider)consumer).GetStatus().ConsumerGroup!;
            }
            while (status.State != CoordinatorState.Stable || status.Assignment.Count != topics.Length);

            values.Clear();
            listener.RecordObservableInstruments();
            await Assert.That(status.CoordinatorId).IsGreaterThanOrEqualTo(0);
            await Assert.That(values["dekaf.consumer.group.coordinator.id"]).IsEqualTo(status.CoordinatorId);
            await Assert.That(values["dekaf.consumer.group.state"]).IsEqualTo(2);
        }
    }

    private static MeterListener Listen(string client, string dimension, string expected, Action<string, long> record)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meter) =>
            {
                if (instrument.Meter.Name == "Dekaf" && instrument.Name is
                    "dekaf.producer.batch.size" or "dekaf.producer.batch.records" or
                    "dekaf.consumer.group.coordinator.id" or "dekaf.consumer.group.state")
                {
                    meter.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            bool clientMatches = false;
            bool dimensionMatches = false;
            foreach ((string key, object? tag) in tags)
            {
                clientMatches |= key == "messaging.client.id" && tag as string == client;
                dimensionMatches |= key == dimension && tag as string == expected;
            }

            if (clientMatches && dimensionMatches)
            {
                record(instrument.Name, value);
            }
        });
        listener.Start();
        return listener;
    }
}
