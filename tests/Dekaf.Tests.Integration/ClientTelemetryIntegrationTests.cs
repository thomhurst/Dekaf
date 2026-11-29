using System.Reflection;
using Dekaf.Producer;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Integration;

[Category("Telemetry")]
[SupportsKafka(420)]
public sealed class ClientTelemetryIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private static readonly FieldInfo s_producerTelemetryManagerField = typeof(KafkaProducer<string, string>)
        .GetField("_telemetryManager", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Test]
    public async Task Producer_NegotiatesBrokerTelemetryStartup()
    {
        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId($"telemetry-producer-{Guid.NewGuid():N}")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .RegisterMetricForSubscription(new ApplicationTelemetryMetric(
                "com.example.telemetry.integration.depth",
                ApplicationTelemetryMetricKind.Gauge,
                () => 1))
            .BuildAsync();

        var telemetryManager = (ClientTelemetryManager)s_producerTelemetryManagerField.GetValue(producer)!;

        if (telemetryManager.IsStarted)
        {
            await Assert.That(telemetryManager.IsDisabled).IsFalse();
            await Assert.That(telemetryManager.ClientInstanceId).IsNotEqualTo(Guid.Empty);
            await Assert.That(telemetryManager.SubscriptionId).IsGreaterThanOrEqualTo(0);
        }
        else
        {
            await Assert.That(telemetryManager.ClientInstanceId).IsNull();
            await Assert.That(telemetryManager.SubscriptionId).IsEqualTo(-1);
        }
    }
}
