using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Telemetry;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state batch/request/wait recording and per-response broker throttle observation, with a
/// subscription that requests every consumer metric and one that requests none.
/// </summary>
[MemoryDiagnoser]
public class StandardClientTelemetryBenchmarks
{
    private StandardClientTelemetryMetrics _producer = null!;
    private StandardClientTelemetryMetrics _consumer = null!;
    private ClientTelemetryMetricCollector _collector = null!;
    private ClientTelemetrySubscription _subscription = null!;
    private BrokerThrottleState _throttle = null!;
    private readonly List<ClientTelemetryMetric> _metrics = new(2);
    private long _created, _drained;

    [Params(false, true)]
    public bool Subscribed
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _producer = new(true);
        _collector = new(ClientTelemetryClientRole.Consumer);
        _consumer = _collector.StandardMetrics!;
        if (Subscribed)
        {
            _producer.Subscribe([StandardClientTelemetryMetrics.ProducerPrefix], 0);
            _collector.Subscribe([StandardClientTelemetryMetrics.ConsumerPrefix]);
        }
        else
        {
            // A broker without a metrics plugin answers with no requested metrics.
            _collector.Subscribe([]);
        }

        _throttle = new BrokerThrottleState(_collector);

        _created = Stopwatch.GetTimestamp();
        _drained = _created + Stopwatch.Frequency / 1000;
        // Warm the existing per-broker latency entry before measuring the request path.
        _collector.RecordRequestLatency(1, _created, ApiKey.Fetch);
        _subscription = new(Guid.Empty, 1, 0, 1000, 10000, false, [StandardClientTelemetryMetrics.QueuePrefix]);
        QueueBatch();
    }

    [Benchmark]
    public void QueueBatch()
    {
        StandardClientTelemetryMetrics.QueueTimeBatch samples = _producer.BeginQueueTimeBatch();
        samples.Record(_created, _drained);
        samples.Complete();
    }

    [Benchmark(OperationsPerInvoke = 8)]
    public void QueueCoalescedRequest()
    {
        StandardClientTelemetryMetrics.QueueTimeBatch samples = _producer.BeginQueueTimeBatch();
        for (int i = 0; i < 8; i++)
        {
            samples.Record(_created, _drained);
        }

        samples.Complete();
    }

    [Benchmark]
    public double CollectQueueSnapshot()
    {
        _metrics.Clear();
        _producer.Collect(_subscription, _metrics, 0);
        return _metrics.Count == 0 ? 0 : _metrics[0].Value;
    }

    [Benchmark]
    public void FetchRequest()
    {
        long started = Stopwatch.GetTimestamp();
        _collector.RecordRequestLatency(1, started, ApiKey.Fetch);
    }

    [Benchmark]
    public void UnknownBrokerFetchRequest()
    {
        long started = Stopwatch.GetTimestamp();
        _collector.RecordRequestLatency(-1, started, ApiKey.Fetch);
    }

    [Benchmark]
    public void UnthrottledResponse()
    {
        _throttle.Observe(0);
    }

    [Benchmark]
    public void ForegroundWait()
    {
        _consumer.BeginPollWait();
        _consumer.EndPollWait();
    }

    [Benchmark]
    public void Rebalance()
    {
        long started = _consumer.RebalanceStarted();
        _consumer.RebalanceCompleted(started);
    }
}
