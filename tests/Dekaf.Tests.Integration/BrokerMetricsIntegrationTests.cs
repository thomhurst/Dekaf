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
/// Real-broker coverage of the per-broker connection and request health counters.
/// The tests pause and stop their broker, so each one owns its container.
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
            await metrics.WaitForAsync("dekaf.broker.disconnects", clientId, brokerId, errorType: null, cancellationToken);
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

    private async Task<int> GetBrokerIdAsync(CancellationToken cancellationToken)
    {
        await using IAdminClient admin = kafka.CreateAdminClient();
        ClusterDescription cluster = await admin.DescribeClusterAsync(cancellationToken);
        return cluster.Nodes.Single().NodeId;
    }

    private sealed class BrokerMetricsRecorder : IDisposable
    {
        private readonly ConcurrentDictionary<(string Instrument, string? ClientId, int BrokerId, string? ErrorType), TaskCompletionSource> _seen = new();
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
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            {
                string? clientId = null;
                int brokerId = int.MinValue;
                string? errorType = null;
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
                    else if (tag.Key == "error.type")
                    {
                        errorType = tag.Value as string;
                    }
                }

                GetSignal(instrument.Name, clientId, brokerId, errorType).TrySetResult();
            });
            _listener.Start();
        }

        public Task WaitForAsync(
            string instrument, string clientId, int brokerId, string? errorType, CancellationToken cancellationToken)
        {
            return GetSignal(instrument, clientId, brokerId, errorType).Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
            _listener.Dispose();
        }

        private TaskCompletionSource GetSignal(string instrument, string? clientId, int brokerId, string? errorType)
        {
            return _seen.GetOrAdd(
                (instrument, clientId, brokerId, errorType),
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
