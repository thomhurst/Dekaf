using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Integration;

public sealed partial class ClientTelemetryReceiverIntegrationTests
{
    [Test]
    [Timeout(120_000)]
    public async Task MetricsPushDisabled_ClientsWorkWithoutSendingTelemetry(CancellationToken cancellationToken)
    {
        const string applicationName = "com.example.telemetry.optout.depth";
        var clientId = $"telemetry-optout-{Guid.NewGuid():N}";
        var topic = await kafka.CreateTestTopicAsync(partitions: 1);
        await using (var configAdmin = kafka.CreateAdminClient())
        {
            await configAdmin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
            {
                [new ConfigResource { Type = ConfigResourceType.ClientMetrics, Name = clientId }] =
                [
                    ConfigAlter.Set("metrics", applicationName),
                    ConfigAlter.Set("interval.ms", "500"),
                    ConfigAlter.Set("match", $"client_id={clientId}")
                ]
            }, cancellationToken: cancellationToken);
        }

        await kafka.WaitForSubscriptionAsync(clientId, [applicationName], 500, cancellationToken);
        var metric = new ApplicationTelemetryMetric(applicationName, ApplicationTelemetryMetricKind.Gauge, () => 1);

        // Each opted-out client still runs its Kafka operations through initialization,
        // normal work and disposal. The share consumer's offset-reset setting also runs its
        // group configuration through an internal admin client.
        await using (var producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId(clientId)
            .WithMetricsPush(false)
            .RegisterMetricForSubscription(metric)
            .BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(topic, "key", "value", cancellationToken);
            await Assert.That(((IKafkaClientInstanceIdentity)producer).ClientInstanceId).IsNull();
        }

        await using (var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId(clientId)
            .WithMetricsPush(false)
            .Build())
        {
            var topics = await admin.ListTopicsAsync(cancellationToken: cancellationToken);
            await Assert.That(topics.Any(listed => listed.Name == topic)).IsTrue();
            await Assert.That(((IKafkaClientInstanceIdentity)admin).ClientInstanceId).IsNull();
        }

        await using (var shareConsumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId(clientId)
            .WithGroupId(clientId + "-group")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithMetricsPush(false)
            .RegisterMetricForSubscription(metric)
            .BuildAsync(cancellationToken))
        {
            shareConsumer.Subscribe(topic);
            await foreach (var record in shareConsumer.PollAsync(cancellationToken))
            {
                await Assert.That(record.Value).IsEqualTo("value");
                break;
            }

            await Assert.That(((IKafkaClientInstanceIdentity)shareConsumer).ClientInstanceId).IsNull();
        }

        // Every opted-out client is disposed, so any push it made (terminating pushes included)
        // has been answered. A sentinel with push on then proves the receiver is recording this
        // client id, and every payload recorded for it must come from the sentinel.
        Guid sentinelIdentity;
        await using (var sentinel = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId(clientId)
            .RegisterMetricForSubscription(metric)
            .BuildAsync(cancellationToken))
        {
            sentinelIdentity = ((IKafkaClientInstanceIdentity)sentinel).ClientInstanceId!.Value;
        }

        await kafka.WaitForPayloadAsync(clientId,
            payload => payload.IsTerminating && payload.ClientInstanceId == sentinelIdentity, cancellationToken);
        var payloads = await kafka.ReadPayloadsAsync(clientId, cancellationToken);
        await Assert.That(payloads.All(payload => payload.ClientInstanceId == sentinelIdentity)).IsTrue();
    }
}
