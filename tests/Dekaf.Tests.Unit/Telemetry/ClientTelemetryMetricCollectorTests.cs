using System.Diagnostics;
using Dekaf.Protocol;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Telemetry;

public sealed class ClientTelemetryMetricCollectorTests
{
    [Test]
    public async Task UnknownBroker_RecordsStandardRequestTimingWithoutNodeMetrics()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        collector.Subscribe([StandardClientTelemetryMetrics.ConsumerPrefix]);
        long started = Stopwatch.GetTimestamp();
        collector.RecordRequestLatency(-1, started, ApiKey.Fetch);
        collector.RecordRequestLatency(-1, started, ApiKey.OffsetCommit);

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(false, StandardClientTelemetryMetrics.ConsumerPrefix));
        foreach (string prefix in new[] { StandardClientTelemetryMetrics.FetchPrefix, StandardClientTelemetryMetrics.CommitPrefix })
        {
            await Assert.That(Metric(snapshot, prefix + "avg").Value).IsGreaterThanOrEqualTo(0d);
            await Assert.That(Metric(snapshot, prefix + "max").Unit).IsEqualTo("ms");
        }

        await Assert.That(snapshot.Metrics.Any(m => m.Name.Contains(".node.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Disabled_StopsRecordingConnectionAndLatencyMeasurements()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.Subscribe([string.Empty]);
        collector.Disable();
        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordRequestLatency(1, Stopwatch.GetTimestamp(), ApiKey.Produce);
        collector.RecordRequestLatency(-1, Stopwatch.GetTimestamp(), ApiKey.Produce);

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(deltaTemporality: false, string.Empty));
        await Assert.That(collector.IsDisabled).IsTrue();
        // Connection creation, node latency and request-rate metrics all share the producer prefix.
        await Assert.That(snapshot.Metrics.Any(m =>
            m.Name.StartsWith(StandardClientTelemetryMetrics.ProducerPrefix, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task SharedConnectionTotals_KeepIndependentDeltaCursors()
    {
        long total = 3;
        var first = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer)
        {
            ConnectionCreationTotalProvider = () => total
        };
        var second = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer)
        {
            ConnectionCreationTotalProvider = () => total
        };
        string name = ClientTelemetryMetricNames.ProducerConnectionCreationTotal;
        ClientTelemetrySubscription delta = Subscription(true, name);
        ClientTelemetrySubscription cumulative = Subscription(false, name);
        await Assert.That(Metric(first.Collect(delta), name).Value).IsEqualTo(3d);
        await Assert.That(Metric(second.Collect(delta), name).Value).IsEqualTo(3d);
        total = 5;
        await Assert.That(Metric(first.Collect(cumulative), name).Value).IsEqualTo(5d);
        await Assert.That(Metric(first.Collect(delta), name).Value).IsEqualTo(2d);
        await Assert.That(first.Collect(delta).Metrics.Count).IsEqualTo(0);
        await Assert.That(Metric(second.Collect(delta), name).Value).IsEqualTo(2d);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Collect_StandardBuiltIns_EmitDocumentedUnits(bool producer)
    {
        var collector = new ClientTelemetryMetricCollector(producer
            ? ClientTelemetryClientRole.Producer : ClientTelemetryClientRole.Consumer);
        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordBrokerThrottle(5);

        IReadOnlyList<ClientTelemetryMetric> metrics = collector.Collect(Subscription(deltaTemporality: false, string.Empty)).Metrics;

        await Assert.That(metrics.Count).IsEqualTo(5);
        foreach (ClientTelemetryMetric metric in metrics)
        {
            string expected = metric.Kind == ClientTelemetryMetricKind.Counter ? "1" : "ms";
            await Assert.That(metric.Unit).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Collect_CumulativeProducerMetrics_ReturnsRequiredMetrics()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(30));
        collector.RecordRequestLatency(2, TimeSpan.FromMilliseconds(20));

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(
            deltaTemporality: false,
            "org.apache.kafka.producer."));

        await Assert.That(snapshot.DeltaTemporality).IsFalse();
        await Assert.That(snapshot.Metrics.Count).IsEqualTo(5);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerConnectionCreationTotal).Value)
            .IsEqualTo(2.0);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg, "1").Value)
            .IsEqualTo(20.0);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "1").Value)
            .IsEqualTo(30.0);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg, "2").Value)
            .IsEqualTo(20.0);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "2").Value)
            .IsEqualTo(20.0);
    }

    [Test]
    public async Task Collect_FiltersByBrokerRequestedMetricPrefixes()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(3, TimeSpan.FromMilliseconds(12));

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(
            deltaTemporality: false,
            "org.apache.kafka.consumer.node.request.latency."));

        await Assert.That(snapshot.Metrics.Count).IsEqualTo(2);
        await Assert.That(snapshot.Metrics.Any(m => m.Name == ClientTelemetryMetricNames.ConsumerConnectionCreationTotal))
            .IsFalse();
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ConsumerNodeRequestLatencyAvg, "3").Value)
            .IsEqualTo(12.0);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ConsumerNodeRequestLatencyMax, "3").Value)
            .IsEqualTo(12.0);
    }

    [Test]
    public async Task Collect_DeltaTemporality_ResetsCollectedMetrics()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(5));
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(15));

        ClientTelemetryMetricSnapshot first = collector.Collect(Subscription(deltaTemporality: true, string.Empty));
        ClientTelemetryMetricSnapshot second = collector.Collect(Subscription(deltaTemporality: true, string.Empty));

        collector.RecordConnectionCreated();
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(25));
        ClientTelemetryMetricSnapshot third = collector.Collect(Subscription(deltaTemporality: true, string.Empty));

        await Assert.That(first.DeltaTemporality).IsTrue();
        await Assert.That(Metric(first, ClientTelemetryMetricNames.ProducerConnectionCreationTotal).Value)
            .IsEqualTo(2.0);
        await Assert.That(Metric(first, ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg, "1").Value)
            .IsEqualTo(10.0);
        await Assert.That(Metric(first, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "1").Value)
            .IsEqualTo(15.0);

        await Assert.That(second.Metrics.Count).IsEqualTo(0);

        await Assert.That(Metric(third, ClientTelemetryMetricNames.ProducerConnectionCreationTotal).Value)
            .IsEqualTo(1.0);
        await Assert.That(Metric(third, ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg, "1").Value)
            .IsEqualTo(25.0);
        await Assert.That(Metric(third, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "1").Value)
            .IsEqualTo(25.0);
    }

    [Test]
    public async Task Collect_ApplicationMetric_ReturnsOnlyWhenRequested()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.queue.depth",
            ApplicationTelemetryMetricKind.Gauge,
            () => 42.5,
            new Dictionary<string, string> { ["queue"] = "orders" }));

        ClientTelemetryMetricSnapshot included = collector.Collect(Subscription(deltaTemporality: false, "com.example."));
        ClientTelemetryMetricSnapshot excluded = collector.Collect(Subscription(deltaTemporality: false, "org.apache.kafka."));

        await Assert.That(included.Metrics.Count).IsEqualTo(1);
        await Assert.That(excluded.Metrics.Count).IsEqualTo(0);

        ClientTelemetryMetric metric = included.Metrics[0];
        await Assert.That(metric.Name).IsEqualTo("com.example.queue.depth");
        await Assert.That(metric.Kind).IsEqualTo(ClientTelemetryMetricKind.Gauge);
        await Assert.That(metric.Value).IsEqualTo(42.5);
        await Assert.That(metric.Attributes.Single(a => a.Name == "queue").Value).IsEqualTo("orders");
    }

    [Test]
    public async Task RegisterMetricForSubscription_DuplicateName_ReplacesMetric()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.total",
            ApplicationTelemetryMetricKind.Gauge,
            () => 1));
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.total",
            ApplicationTelemetryMetricKind.Counter,
            () => 2));

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        await Assert.That(snapshot.Metrics.Count).IsEqualTo(1);
        await Assert.That(snapshot.Metrics[0].Name).IsEqualTo("com.example.total");
        await Assert.That(snapshot.Metrics[0].Kind).IsEqualTo(ClientTelemetryMetricKind.Counter);
        await Assert.That(snapshot.Metrics[0].Value).IsEqualTo(2.0);
    }

    [Test]
    public async Task RegisterMetricForSubscription_CounterReplacement_ResetsDeltaBaseline()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.total",
            ApplicationTelemetryMetricKind.Counter,
            () => 100));
        ClientTelemetryMetricSnapshot first = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.total",
            ApplicationTelemetryMetricKind.Counter,
            () => 150));
        ClientTelemetryMetricSnapshot second = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        await Assert.That(first.Metrics[0].Value).IsEqualTo(100.0);
        await Assert.That(second.Metrics[0].Value).IsEqualTo(150.0);
    }

    [Test]
    public async Task Collect_ApplicationCounterDeltaTemporality_ReturnsDelta()
    {
        double total = 5;
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.processed.total",
            ApplicationTelemetryMetricKind.Counter,
            () => total));

        ClientTelemetryMetricSnapshot first = collector.Collect(Subscription(deltaTemporality: true, "com.example."));
        total = 8;
        ClientTelemetryMetricSnapshot second = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        await Assert.That(first.Metrics[0].Value).IsEqualTo(5.0);
        await Assert.That(second.Metrics[0].Value).IsEqualTo(3.0);
    }

    [Test]
    public async Task UnregisterMetricFromSubscription_RemovesMetricAndIgnoresMissingName()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.depth",
            ApplicationTelemetryMetricKind.Gauge,
            () => 3));

        await Assert.That(() => collector.UnregisterMetricFromSubscription("com.example.missing"))
            .ThrowsNothing();
        collector.UnregisterMetricFromSubscription("com.example.depth");

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        await Assert.That(snapshot.Metrics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Collect_ApplicationMetricObserverFails_SkipsMetric()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.bad",
            ApplicationTelemetryMetricKind.Gauge,
            () => throw new InvalidOperationException("boom")));
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.nan",
            ApplicationTelemetryMetricKind.Gauge,
            () => double.NaN));

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(deltaTemporality: true, "com.example."));

        await Assert.That(snapshot.Metrics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EmptySubscription_SkipsRequestLatencyAndBrokerThrottle(bool producer)
    {
        var collector = new ClientTelemetryMetricCollector(producer
            ? ClientTelemetryClientRole.Producer : ClientTelemetryClientRole.Consumer);
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Fetch)).IsTrue();

        collector.Subscribe([], deltaTemporality: true);
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Produce)).IsFalse();
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Fetch)).IsFalse();
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.OffsetCommit)).IsFalse();
        collector.RecordRequestLatency(1, Stopwatch.GetTimestamp(), ApiKey.Fetch);
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordBrokerThrottle(0);
        collector.RecordBrokerThrottle(7);

        // A later subscription reads only what was recorded after it.
        collector.Subscribe([string.Empty], deltaTemporality: true);
        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(true, string.Empty));
        await Assert.That(snapshot.Metrics.Any(m =>
            m.Name.Contains(".node.request.latency.", StringComparison.Ordinal) ||
            m.Name.Contains(".throttle.time.", StringComparison.Ordinal))).IsFalse();
        // Delivery diagnostics keep the maximum throttle observed while unsubscribed.
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(7);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RolesWithoutBuiltInRequestMetrics_NeverRecordRequestLatencyOrThrottle(bool admin)
    {
        var collector = new ClientTelemetryMetricCollector(admin
            ? ClientTelemetryClientRole.Admin : ClientTelemetryClientRole.ShareConsumer);
        collector.Subscribe([string.Empty]);

        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Fetch)).IsFalse();
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.ShareFetch)).IsFalse();
        collector.RecordBrokerThrottle(0);
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(0);
        collector.RecordBrokerThrottle(9);
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(9);
    }

    [Test]
    public async Task StandardLatencyOnlySubscription_TimesOnlyMeasuredRequests()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        collector.Subscribe([StandardClientTelemetryMetrics.FetchPrefix], deltaTemporality: false);

        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Fetch)).IsTrue();
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.OffsetCommit)).IsFalse();
        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Metadata)).IsFalse();
        collector.RecordRequestLatency(1, Stopwatch.GetTimestamp(), ApiKey.Fetch);

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(false, string.Empty));
        await Assert.That(Metric(snapshot, StandardClientTelemetryMetrics.FetchPrefix + "avg").Value).IsGreaterThanOrEqualTo(0d);
        await Assert.That(snapshot.Metrics.Any(m => m.Name.Contains(".node.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Disabled_SkipsRequestTimingAndKeepsMaxObservedThrottle()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.Disable();
        collector.Subscribe([string.Empty], deltaTemporality: false);

        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Produce)).IsFalse();
        collector.RecordBrokerThrottle(0);
        collector.RecordBrokerThrottle(12);
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(12);
        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(false, string.Empty));
        await Assert.That(snapshot.Metrics.Any(m => m.Name.Contains(".throttle.time.", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SubscribedTemporality_RecordsOnlyTheHalfThePushReads(bool deltaTemporality)
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.Subscribe([string.Empty], deltaTemporality);
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordBrokerThrottle(0);
        collector.RecordBrokerThrottle(0);
        collector.RecordBrokerThrottle(30);

        ClientTelemetryMetricSnapshot read = collector.Collect(Subscription(deltaTemporality, string.Empty));
        // Unthrottled responses still count toward the average.
        await Assert.That(Metric(read, ClientTelemetryMetricNames.ProducerProduceThrottleTimeAvg).Value).IsEqualTo(10d);
        await Assert.That(Metric(read, ClientTelemetryMetricNames.ProducerProduceThrottleTimeMax).Value).IsEqualTo(30d);
        await Assert.That(Metric(read, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "1").Value)
            .IsEqualTo(10d).Within(0.001d);

        ClientTelemetryMetricSnapshot unread = collector.Collect(Subscription(!deltaTemporality, string.Empty));
        await Assert.That(unread.Metrics.Any(m =>
            m.Name.Contains(".node.request.latency.", StringComparison.Ordinal) ||
            m.Name == ClientTelemetryMetricNames.ProducerProduceThrottleTimeAvg)).IsFalse();
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(30);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TemporalityChange_NewlyReadHalfCoversOnlySamplesFromTheChange(bool toDelta)
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(100));
        collector.RecordBrokerThrottle(100);
        collector.Subscribe([string.Empty], deltaTemporality: !toDelta);
        collector.Subscribe([string.Empty], deltaTemporality: toDelta);
        collector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(10));
        collector.RecordBrokerThrottle(10);

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(toDelta, string.Empty));
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg, "1").Value)
            .IsEqualTo(10d).Within(0.001d);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax, "1").Value)
            .IsEqualTo(10d).Within(0.001d);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerProduceThrottleTimeAvg).Value).IsEqualTo(10d);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerProduceThrottleTimeMax).Value).IsEqualTo(10d);
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(100);
    }

    [Test]
    public async Task ThrottleObservedWhileUnrequested_StaysOutOfTheTelemetryMaximum()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.Subscribe([], deltaTemporality: false);
        collector.RecordBrokerThrottle(100);
        collector.Subscribe([string.Empty], deltaTemporality: false);
        collector.RecordBrokerThrottle(0);

        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(false, string.Empty));
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerProduceThrottleTimeAvg).Value).IsEqualTo(0d);
        await Assert.That(Metric(snapshot, ClientTelemetryMetricNames.ProducerProduceThrottleTimeMax).Value).IsEqualTo(0d);
        await Assert.That(collector.MaxObservedBrokerThrottleTimeMs).IsEqualTo(100);
    }

    [Test]
    public async Task DisabledConsumer_IgnoresALaterStandardLatencySubscription()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        collector.Disable();
        collector.Subscribe([StandardClientTelemetryMetrics.FetchPrefix], deltaTemporality: false);

        await Assert.That(collector.ShouldRecordRequestLatency(ApiKey.Fetch)).IsFalse();
        collector.RecordRequestLatency(1, Stopwatch.GetTimestamp(), ApiKey.Fetch);
        ClientTelemetryMetricSnapshot snapshot = collector.Collect(Subscription(false, string.Empty));
        await Assert.That(snapshot.Metrics.Any(m =>
            m.Name.StartsWith(StandardClientTelemetryMetrics.FetchPrefix, StringComparison.Ordinal))).IsFalse();
    }

    private static ClientTelemetrySubscription Subscription(
        bool deltaTemporality,
        params string[] requestedMetrics)
    {
        return new(
            ClientInstanceId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            SubscriptionId: 1,
            CompressionType: 0,
            PushIntervalMs: 60000,
            TelemetryMaxBytes: 1024,
            DeltaTemporality: deltaTemporality,
            RequestedMetrics: requestedMetrics);
    }

    private static ClientTelemetryMetric Metric(
        ClientTelemetryMetricSnapshot snapshot,
        string name,
        string? nodeId = null)
    {
        return snapshot.Metrics.Single(m =>
            m.Name == name &&
            (nodeId is null || m.Attributes.Any(a => a.Name == "node_id" && a.Value == nodeId)));
    }
}
