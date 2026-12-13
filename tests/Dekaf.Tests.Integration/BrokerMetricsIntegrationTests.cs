using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Real-broker coverage of the per-broker connection and request instruments.
/// Some tests pause or stop their broker, so each one owns its container.
/// </summary>
[Category("Telemetry")]
[ClassDataSource<BrokerMetricsKafkaContainer>(Shared = SharedType.None)]
public sealed class BrokerMetricsIntegrationTests(BrokerMetricsKafkaContainer kafka)
{
    [Test]
    [Timeout(180_000)]
    public async Task BrokerStopped_WhileClientsAreIdle_CountsDisconnectsAndFailedConnections(
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsRecorder();
        string topic = await kafka.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("idle-producer")
            .WithMetadataMaxAge(TimeSpan.FromSeconds(2))
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "value", cancellationToken);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("idle-consumer")
            .WithGroupId($"broker-metrics-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(consumed).IsNotNull();

        int brokerId = await GetBrokerIdAsync(cancellationToken);
        await kafka.StopBrokerAsync(cancellationToken);

        foreach (string clientId in new[] { "idle-producer", "idle-consumer" })
        {
            await metrics.WaitForAsync("dekaf.broker.disconnects", clientId, brokerId, detail: null, cancellationToken);
            await metrics.WaitForAsync("dekaf.broker.connection.attempts", clientId, brokerId, "transport", cancellationToken);
        }
    }

    [Test]
    [Timeout(180_000)]
    public async Task BrokerStopsAnswering_CountsRequestTimeout(CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsRecorder();
        string topic = await kafka.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("unanswered-producer")
            .WithRequestTimeout(TimeSpan.FromSeconds(2))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(60))
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "before", cancellationToken);
        int brokerId = await GetBrokerIdAsync(cancellationToken);

        Task<RecordMetadata> delivery;
        await kafka.SetPausedAsync(true, cancellationToken);
        try
        {
            delivery = producer.ProduceAsync(topic, "key", "unanswered", cancellationToken).AsTask();
            await metrics.WaitForAsync("dekaf.broker.request.failures", "unanswered-producer", brokerId, "timeout", cancellationToken);
        }
        finally
        {
            await kafka.SetPausedAsync(false, CancellationToken.None);
        }

        await delivery;
    }

    [Test]
    [Timeout(180_000)]
    public async Task AnsweredRequests_AreCountedAndTimedByApiForEveryClientType(CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsRecorder();
        string topic = $"broker-metrics-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("measured-admin")
            .Build();
        await admin.CreateTopicsAsync(
            [new NewTopic { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
            cancellationToken: cancellationToken);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("measured-producer")
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "value", cancellationToken);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("measured-consumer")
            .WithGroupId($"broker-metrics-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(consumed).IsNotNull();
        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 1)], cancellationToken);
        int brokerId = await GetBrokerIdAsync(cancellationToken);

        (string ClientId, string ApiKey)[] expected =
        [
            ("measured-admin", "CreateTopics"),
            ("measured-producer", "Produce"),
            ("measured-consumer", "Fetch"),
            ("measured-consumer", "ConsumerGroupHeartbeat"),
            ("measured-consumer", "OffsetCommit")
        ];
        foreach ((string clientId, string apiKey) in expected)
        {
            await metrics.WaitForAsync("dekaf.broker.requests", clientId, brokerId, apiKey, cancellationToken);
            await metrics.WaitForAsync("dekaf.broker.request.duration", clientId, brokerId, apiKey, cancellationToken);
        }
    }

    private async Task<int> GetBrokerIdAsync(CancellationToken cancellationToken)
    {
        await using IAdminClient admin = kafka.CreateAdminClient();
        ClusterDescription cluster = await admin.DescribeClusterAsync(cancellationToken);
        return cluster.Nodes.Single().NodeId;
    }

    private sealed class BrokerMetricsRecorder : IDisposable
    {
        private readonly ConcurrentDictionary<(string Instrument, string? ClientId, int BrokerId, string? Detail), TaskCompletionSource> _seen = new();
        private readonly MeterListener _listener;

        public BrokerMetricsRecorder()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == DekafDiagnostics.MeterName
                        && instrument.Name.StartsWith("dekaf.broker.", StringComparison.Ordinal))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
            _listener.Start();
        }

        /// <param name="detail">The expected error.type or dekaf.api.key tag, or null for neither.</param>
        public Task WaitForAsync(
            string instrument, string clientId, int brokerId, string? detail, CancellationToken cancellationToken)
        {
            return GetSignal(instrument, clientId, brokerId, detail).Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
            _listener.Dispose();
        }

        private void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? clientId = null;
            int brokerId = int.MinValue;
            string? detail = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "messaging.client.id")
                {
                    clientId = tag.Value as string;
                }
                else if (tag.Key == "dekaf.broker.id" && tag.Value is int id)
                {
                    brokerId = id;
                }
                else if (tag.Key is "error.type" or "dekaf.api.key")
                {
                    detail = tag.Value as string;
                }
            }

            GetSignal(instrument.Name, clientId, brokerId, detail).TrySetResult();
        }

        private TaskCompletionSource GetSignal(string instrument, string? clientId, int brokerId, string? detail)
        {
            return _seen.GetOrAdd(
                (instrument, clientId, brokerId, detail),
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }
}

public sealed class BrokerMetricsKafkaContainer : KafkaContainerDefault
{
    public async Task StopBrokerAsync(CancellationToken cancellationToken)
    {
        using DockerClient client = new DockerClientBuilder().Build();
        await client.Containers.StopContainerAsync(
            ContainerInstance!.Id, new ContainerStopParameters(), cancellationToken);
    }

    public async Task SetPausedAsync(bool paused, CancellationToken cancellationToken)
    {
        using DockerClient client = new DockerClientBuilder().Build();
        if (paused)
        {
            await client.Containers.PauseContainerAsync(ContainerInstance!.Id, cancellationToken);
            return;
        }

        await client.Containers.UnpauseContainerAsync(ContainerInstance!.Id, cancellationToken);
    }
}
