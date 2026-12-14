using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Admin;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>Pending records, per-partition backlog and epoch metrics against real brokers (#4713).</summary>
[Category("Telemetry")]
[NotInParallel("RackAwareKafkaContainer")]
[ClassDataSource<RackAwareKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class ProducerPartitionMetricsTests(RackAwareKafkaContainer kafka)
{
    private const string Queued = "dekaf.producer.partition.record.queued";
    private const string QueuedBytes = "dekaf.producer.partition.queue.size";
    private const string InFlight = "dekaf.producer.partition.record.in_flight";
    private const string Leader = "dekaf.producer.partition.leader.id";
    private const string Pending = "dekaf.producer.record.pending";
    private const string EpochBumps = "dekaf.producer.epoch_bumps";
    private const string Epoch = "dekaf.producer.epoch";

    [Test]
    [Timeout(240_000)]
    public async Task UnavailableLeader_BacklogIsOnItsPartitionOnly(CancellationToken cancellationToken)
    {
        const int RecordsPerPartition = 20;
        const int StoppedBroker = 1;
        string topic = await CreateSingleReplicaTopicAsync(cancellationToken);
        string clientId = $"partition-metrics-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await BuildProducerAsync(
            clientId, TimeSpan.FromMinutes(3), cancellationToken);
        await using IKafkaProducer<string, string> expiring = await BuildProducerAsync(
            $"{clientId}-expiring", TimeSpan.FromSeconds(6), cancellationToken);
        for (int partition = 0; partition < 2; partition++)
        {
            await producer.ProduceAsync(Message(topic, partition), cancellationToken);
            await expiring.ProduceAsync(Message(topic, partition), cancellationToken);
        }

        using var metrics = new ProducerMetrics(clientId);
        await Assert.That(metrics.Collect()[Pending]).IsEqualTo(0);

        await kafka.StopBrokerAsync(StoppedBroker, cancellationToken);
        try
        {
            for (int i = 0; i < RecordsPerPartition; i++)
            {
                await producer.FireAsync(Message(topic, partition: 0));
                await producer.FireAsync(Message(topic, partition: 1));
            }

            // Partition 1 is led by another broker and drains. All records of partition 0 stay.
            await metrics.WaitForAsync(
                static samples => samples[Pending] == RecordsPerPartition
                    && samples[$"{Queued}/0"] == RecordsPerPartition
                    && samples[$"{Queued}/1"] == 0
                    && samples[$"{InFlight}/1"] == 0,
                cancellationToken);
            await Assert.That(metrics.Collect()[$"{QueuedBytes}/0"]).IsGreaterThan(0);
            await Assert.That(metrics.Collect()[$"{Leader}/1"]).IsEqualTo(2);
            await Assert.That(PendingInStatus(producer)).IsEqualTo(RecordsPerPartition);

            // Expired records are no longer pending once their caller knows.
            await Assert.That(async () => await expiring.ProduceAsync(Message(topic, partition: 0), cancellationToken))
                .Throws<KafkaException>();
            await Assert.That(PendingInStatus(expiring)).IsEqualTo(0);
        }
        finally
        {
            await kafka.StartBrokerAsync(StoppedBroker, CancellationToken.None);
        }

        await producer.FlushAsync(cancellationToken);
        Dictionary<string, long> drained = metrics.Collect();
        await Assert.That(drained[Pending]).IsEqualTo(0);
        await Assert.That(PendingInStatus(producer)).IsEqualTo(0);
    }

    [Test]
    [Timeout(120_000)]
    public async Task RejectedSequence_CountsOneEpochBump(CancellationToken cancellationToken)
    {
        string topic = await CreateSingleReplicaTopicAsync(cancellationToken);
        string clientId = $"epoch-metrics-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await BuildProducerAsync(
            clientId, TimeSpan.FromMinutes(1), cancellationToken);
        using var metrics = new ProducerMetrics(clientId);
        await producer.ProduceAsync(Message(topic, partition: 0), cancellationToken);
        long initialEpoch = metrics.Collect()[Epoch];
        await Assert.That(metrics.EpochBumpReasons).IsEmpty();

        // A skipped sequence makes the broker answer OUT_OF_ORDER_SEQUENCE_NUMBER.
        ((KafkaProducer<string, string>)producer).RecordAccumulator.GetAndIncrementSequence(new TopicPartition(topic, 0), 3);
        await producer.ProduceAsync(Message(topic, partition: 0), cancellationToken);

        await Assert.That(metrics.EpochBumpReasons).IsEquivalentTo(["out_of_order_sequence_number"], StringComparer.Ordinal);
        await Assert.That(metrics.Collect()[Epoch]).IsEqualTo(initialEpoch + 1);
    }

    /// <summary>Two partitions with one replica each, on brokers 1 and 2, so no other broker can take over.</summary>
    private async Task<string> CreateSingleReplicaTopicAsync(CancellationToken cancellationToken)
    {
        string topic = $"producer-partition-metrics-{Guid.NewGuid():N}";
        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateTopicsAsync(
            [
                new NewTopic
                {
                    Name = topic,
                    NumPartitions = -1,
                    ReplicationFactor = -1,
                    ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>> { [0] = [1], [1] = [2] },
                    Configs = new Dictionary<string, string> { ["min.insync.replicas"] = "1" }
                }
            ],
            cancellationToken: cancellationToken);
        return topic;
    }

    private async Task<IKafkaProducer<string, string>> BuildProducerAsync(
        string clientId, TimeSpan deliveryTimeout, CancellationToken cancellationToken)
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId(clientId)
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(deliveryTimeout)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
    }

    private static ProducerMessage<string, string> Message(string topic, int partition)
    {
        return new()
        {
            Topic = topic,
            Partition = partition,
            Key = "key",
            Value = "value"
        };
    }

    private static long PendingInStatus(IKafkaProducer<string, string> producer)
    {
        return ((IKafkaClientStatusProvider)producer).GetStatus().Producer!.Value.PendingRecordCount;
    }

    /// <summary>One producer's metrics. Per-partition samples have the key <c>instrument/partition</c>.</summary>
    private sealed class ProducerMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _samples = new();

        public ConcurrentQueue<string> EpochBumpReasons
        {
            get;
        } = new();

        public ProducerMetrics(string clientId)
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName
                    && instrument.Name is Queued or QueuedBytes or InFlight or Leader or Pending or EpochBumps or Epoch)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var byKey = new Dictionary<string, object?>(tags.ToArray());
                if (!Equals(byKey.GetValueOrDefault("messaging.client.id"), clientId))
                {
                    return;
                }

                if (instrument.Name == EpochBumps)
                {
                    EpochBumpReasons.Enqueue((string)byKey["dekaf.producer.epoch_bump.reason"]!);
                    return;
                }

                string key = byKey.TryGetValue("messaging.destination.partition.id", out object? partition)
                    ? $"{instrument.Name}/{partition}"
                    : instrument.Name;
                _samples[key] = value;
            });
            _listener.Start();
        }

        public Dictionary<string, long> Collect()
        {
            _samples.Clear();
            _listener.RecordObservableInstruments();
            return new Dictionary<string, long>(_samples);
        }

        public async Task WaitForAsync(Func<Dictionary<string, long>, bool> condition, CancellationToken cancellationToken)
        {
            while (!condition(Collect()))
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
