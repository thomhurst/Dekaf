using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>Per-partition consumer gauges against a real broker (#4402).</summary>
[Category("ConsumerLag")]
public sealed class ConsumerPartitionMetricsTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const string Prefix = "dekaf.consumer.partition.";

    [Test]
    public async Task StalledConsumer_ReportsAFullBufferAndTheCommittedOffset()
    {
        const int TotalMessages = 4_000;
        const int MaxPartitionFetchBytes = 64 * 1024;
        string topic = await KafkaContainer.CreateTestTopicAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithBatchSize(16 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cts.Token);
        string value = new('x', 1_000);
        for (int i = 0; i < TotalMessages; i++)
        {
            await producer.FireAsync(new ProducerMessage<string, string> { Topic = topic, Key = "key", Value = value });
        }

        await producer.FlushAsync(cts.Token);

        // The topic holds about 4 MB, several times what this consumer may buffer.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partition-metrics-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMaxMessagesKbytes(256)
            .WithMaxPartitionFetchBytes(MaxPartitionFetchBytes)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cts.Token);
        consumer.Subscribe(topic);

        ConsumeResult<string, string>? first = null;
        while (first is null)
        {
            first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts.Token);
        }

        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 1)], cts.Token);

        // The consumer is no longer polled: prefetch fills the buffer, then stops. More than two
        // fetches' worth of bytes shows that it kept fetching after the first response.
        var samples = new ConcurrentDictionary<string, double>();
        using MeterListener listener = CreateListener(topic, samples);
        double bufferedRecords = -1;
        int unchanged = 0;
        while (unchanged < 5)
        {
            await Task.Delay(200, cts.Token);
            listener.RecordObservableInstruments();
            double current = samples[Prefix + "buffered_records"];
            bool filled = samples[Prefix + "buffered_bytes"] > 2 * MaxPartitionFetchBytes;
            unchanged = filled && current == bufferedRecords ? unchanged + 1 : 0;
            bufferedRecords = current;
        }

        await Assert.That(bufferedRecords).IsLessThan(TotalMessages);
        await Assert.That(samples[Prefix + "fetch_state"]).IsEqualTo(1);
        await Assert.That(samples[Prefix + "committed_offset"]).IsEqualTo(1);
        await Assert.That(samples[Prefix + "leader_id"]).IsGreaterThanOrEqualTo(0);
        await Assert.That(samples[Prefix + "time_since_last_fetch"]).IsGreaterThan(0);
    }

    private static MeterListener CreateListener(string topic, ConcurrentDictionary<string, double> samples)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "Dekaf" && instrument.Name.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        return listener;

        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "messaging.destination.name" && Equals(tag.Value, topic))
                {
                    samples[instrument.Name] = value;
                }
            }
        }
    }
}
