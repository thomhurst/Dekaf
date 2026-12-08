using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;
using Dekaf.OpenTelemetry;
using Dekaf.Outbox;
using Dekaf.Streams.Internal.Runtime;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Dekaf.Tests.Unit.Diagnostics;

[NotInParallel("MeterListener")]
public sealed class OpenTelemetryExtensionTests
{
    private const string TestTag = "dekaf.test.id";

    [Test]
    public async Task AddDekafInstrumentation_Tracing_RegistersCorrectSource()
    {
        // Verify the extension method can be called and uses the correct source name
        // Building the provider would fail if the source name were wrong
        using TracerProvider provider = global::OpenTelemetry.Sdk.CreateTracerProviderBuilder()
            .AddDekafInstrumentation()
            .Build();

        await Assert.That(provider).IsNotNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInstrumentation_Metrics_ExportsEveryMeterOnce(bool alsoAddMeters)
    {
        // The product's own instruments, so renaming a meter without updating the extension fails here.
        Counter<long>[] counters = [DekafMetrics.MessagesSent, StreamsMetrics.Commits, OutboxMetrics.Failures];
        MeterProviderBuilder builder = global::OpenTelemetry.Sdk.CreateMeterProviderBuilder()
            .AddDekafInstrumentation();

        if (alsoAddMeters)
        {
            builder.AddMeter([.. counters.Select(static counter => counter.Meter.Name)]);
        }

        // Other tests can record on these process-wide instruments, so only tagged points count.
        string testId = Guid.NewGuid().ToString();
        var exporter = new TaggedSumExporter(testId);
        using MeterProvider provider = builder
            .AddReader(new BaseExportingMetricReader(exporter))
            .Build();

        foreach (Counter<long> counter in counters)
        {
            counter.Add(1, new KeyValuePair<string, object?>(TestTag, testId));
        }

        await Assert.That(provider.ForceFlush()).IsTrue();
        await Assert.That(exporter.Sums).IsEquivalentTo([
            ("Dekaf", "messaging.client.sent.messages", 1L),
            ("Dekaf.Streams", "dekaf.streams.commits", 1L),
            ("Dekaf.Outbox", "dekaf.outbox.publish.failures", 1L)
        ]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInstrumentation_OutboxBacklogQueries_CanBeTurnedOffWithView(bool dropPending)
    {
        MeterProviderBuilder builder = global::OpenTelemetry.Sdk.CreateMeterProviderBuilder()
            .AddDekafInstrumentation();

        if (dropPending)
        {
            builder.AddView("dekaf.outbox.pending.*", MetricStreamConfiguration.Drop);
        }

        using MeterProvider provider = builder
            .AddReader(new BaseExportingMetricReader(new TaggedSumExporter(testId: "")))
            .Build();

        await Assert.That(OutboxMetrics.PendingEnabled).IsEqualTo(!dropPending);
        await Assert.That(OutboxMetrics.PublishEnabled).IsTrue();
    }

    [Test]
    public async Task TracerExtension_UsesCorrectActivitySourceName()
    {
        // The extension method should use the same name as DekafDiagnostics
        string expectedName = DekafDiagnostics.ActivitySourceName;
        await Assert.That(expectedName).IsEqualTo("Dekaf");
    }

    [Test]
    public async Task MeterExtension_UsesCorrectMeterName()
    {
        string expectedName = DekafDiagnostics.MeterName;
        await Assert.That(expectedName).IsEqualTo("Dekaf");
    }

    private sealed class TaggedSumExporter(string testId) : BaseExporter<Metric>
    {
        public List<(string Meter, string Instrument, long Sum)> Sums
        {
            get;
        } = [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (Metric metric in batch)
            {
                if (metric.MetricType != MetricType.LongSum)
                {
                    continue;
                }

                foreach (ref readonly MetricPoint point in metric.GetMetricPoints())
                {
                    foreach (KeyValuePair<string, object?> tag in point.Tags)
                    {
                        if (tag.Key == TestTag && Equals(tag.Value, testId))
                        {
                            Sums.Add((metric.MeterName, metric.Name, point.GetSumLong()));
                        }
                    }
                }
            }

            return ExportResult.Success;
        }
    }
}
