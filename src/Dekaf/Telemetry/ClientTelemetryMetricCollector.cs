using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Dekaf.Protocol;

namespace Dekaf.Telemetry;

internal enum ClientTelemetryClientRole
{
    Producer,
    Consumer,
    Admin,
    ShareConsumer
}

internal enum ClientTelemetryMetricKind
{
    Counter,
    Gauge
}

internal enum ClientTelemetryMetricUnit : byte
{
    None,
    Milliseconds,
    PerSecond,
    Dimensionless
}

internal readonly record struct ClientTelemetryMetricAttribute(string Name, string Value);

internal sealed record ClientTelemetryMetric(
    string Name,
    ClientTelemetryMetricKind Kind,
    double Value,
    IReadOnlyList<ClientTelemetryMetricAttribute> Attributes)
{
    // A byte fits beside Kind without adding a reference field to every metric,
    // including existing metrics that do not emit an explicit unit.
    public ClientTelemetryMetricUnit UnitCode
    {
        get; init;
    }
    public string? Unit => UnitCode switch
    {
        ClientTelemetryMetricUnit.Milliseconds => "ms",
        ClientTelemetryMetricUnit.PerSecond => "1/s",
        ClientTelemetryMetricUnit.Dimensionless => "1",
        _ => null
    };
}

internal readonly record struct ClientTelemetryResourceAttributes(
    string? ClientRack = null,
    string? GroupId = null,
    string? GroupInstanceId = null,
    string? GroupMemberId = null,
    string? TransactionalId = null);

internal sealed record ClientTelemetryMetricSnapshot(
    bool DeltaTemporality,
    IReadOnlyList<ClientTelemetryMetric> Metrics)
{
    public ClientTelemetryResourceAttributes ResourceAttributes
    {
        get; init;
    }

    private static readonly IReadOnlyList<ClientTelemetryMetric> s_emptyMetrics = [];

    public static ClientTelemetryMetricSnapshot Empty(bool deltaTemporality)
    {
        return new(deltaTemporality, s_emptyMetrics);
    }
}

internal static class ClientTelemetryMetricNames
{
    public const string ProducerConnectionCreationTotal = "org.apache.kafka.producer.connection.creation.total";
    public const string ProducerNodeRequestLatencyAvg = "org.apache.kafka.producer.node.request.latency.avg";
    public const string ProducerNodeRequestLatencyMax = "org.apache.kafka.producer.node.request.latency.max";
    public const string ProducerProduceThrottleTimeAvg = "org.apache.kafka.producer.produce.throttle.time.avg";
    public const string ProducerProduceThrottleTimeMax = "org.apache.kafka.producer.produce.throttle.time.max";

    public const string ConsumerConnectionCreationTotal = "org.apache.kafka.consumer.connection.creation.total";
    public const string ConsumerNodeRequestLatencyAvg = "org.apache.kafka.consumer.node.request.latency.avg";
    public const string ConsumerNodeRequestLatencyMax = "org.apache.kafka.consumer.node.request.latency.max";
    public const string ConsumerFetchThrottleTimeAvg = "org.apache.kafka.consumer.fetch.manager.fetch.throttle.time.avg";
    public const string ConsumerFetchThrottleTimeMax = "org.apache.kafka.consumer.fetch.manager.fetch.throttle.time.max";
}

internal sealed class ClientTelemetryMetricCollector
{
    private static readonly IReadOnlyList<ClientTelemetryMetricAttribute> s_emptyAttributes = [];

    private readonly ConcurrentDictionary<int, NodeRequestLatency> _nodeRequestLatencies = new();
    private readonly ConcurrentDictionary<string, ApplicationTelemetryMetric> _applicationMetrics =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _applicationCounterPreviousValues =
        new(StringComparer.Ordinal);
    private readonly string? _connectionCreationTotalName;
    private readonly string? _nodeRequestLatencyAvgName;
    private readonly string? _nodeRequestLatencyMaxName;
    private readonly string? _brokerThrottleTimeAvgName;
    private readonly string? _brokerThrottleTimeMaxName;
    private readonly BrokerThrottleMeasurements _brokerThrottleMeasurements = new();

    private long _connectionCreationTotal;
    private long _connectionCreationDelta;
    // Terminal: once telemetry is off, no push reads connection or latency measurements.
    private int _disabled;
    private long _sharedConnectionCreationPrevious;

    // Shared clients observe their physical pool; each collector owns its delta cursor.
    internal Func<long>? ConnectionCreationTotalProvider
    {
        get; set;
    }

    private long GetConnectionCreationTotal()
    {
        return ConnectionCreationTotalProvider?.Invoke() ?? Volatile.Read(ref _connectionCreationTotal);
    }

    // Assigned during construction; evaluated only for a nonempty telemetry push.
    internal Func<ClientTelemetryResourceAttributes>? ResourceAttributesProvider
    {
        get; set;
    }

    internal ShareConsumerTelemetryMetrics? ShareConsumerMetrics
    {
        get;
    }
    internal StandardClientTelemetryMetrics? StandardMetrics
    {
        get;
    }

    internal void Subscribe(IReadOnlyList<string> prefixes)
    {
        ShareConsumerMetrics?.Subscribe(prefixes);
        StandardMetrics?.Subscribe(prefixes, GetConnectionCreationTotal());
    }

    internal void Disable()
    {
        Volatile.Write(ref _disabled, 1);
        ShareConsumerMetrics?.Disable();
        StandardMetrics?.Disable();
    }

    public ClientTelemetryMetricCollector(ClientTelemetryClientRole role)
    {
        StandardMetrics = role is ClientTelemetryClientRole.Producer or ClientTelemetryClientRole.Consumer
            ? new StandardClientTelemetryMetrics(role == ClientTelemetryClientRole.Producer) : null;
        ShareConsumerMetrics = role == ClientTelemetryClientRole.ShareConsumer
            ? new ShareConsumerTelemetryMetrics() : null;
        (_connectionCreationTotalName,
            _nodeRequestLatencyAvgName,
            _nodeRequestLatencyMaxName,
            _brokerThrottleTimeAvgName,
            _brokerThrottleTimeMaxName) = role switch
            {
                ClientTelemetryClientRole.Producer => (
                    ClientTelemetryMetricNames.ProducerConnectionCreationTotal,
                    ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg,
                    ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax,
                    ClientTelemetryMetricNames.ProducerProduceThrottleTimeAvg,
                    ClientTelemetryMetricNames.ProducerProduceThrottleTimeMax),
                ClientTelemetryClientRole.Consumer => (
                    ClientTelemetryMetricNames.ConsumerConnectionCreationTotal,
                    ClientTelemetryMetricNames.ConsumerNodeRequestLatencyAvg,
                    ClientTelemetryMetricNames.ConsumerNodeRequestLatencyMax,
                    ClientTelemetryMetricNames.ConsumerFetchThrottleTimeAvg,
                    ClientTelemetryMetricNames.ConsumerFetchThrottleTimeMax),
                ClientTelemetryClientRole.Admin or ClientTelemetryClientRole.ShareConsumer => (null, null, null, null, null),
                _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported telemetry client role")
            };
    }

    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        _applicationMetrics[metric.Name] = metric;
        _applicationCounterPreviousValues.TryRemove(metric.Name, out _);
    }

    public void RegisterMetricsForSubscription(IEnumerable<ApplicationTelemetryMetric> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        foreach (ApplicationTelemetryMetric metric in metrics)
        {
            RegisterMetricForSubscription(metric);
        }
    }

    public void UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _applicationMetrics.TryRemove(name, out _);
        _applicationCounterPreviousValues.TryRemove(name, out _);
    }

    internal bool IsDisabled => Volatile.Read(ref _disabled) != 0;

    public void RecordConnectionCreated()
    {
        if (IsDisabled)
        {
            return;
        }

        Interlocked.Increment(ref _connectionCreationTotal);
        Interlocked.Increment(ref _connectionCreationDelta);
    }

    public void RecordRequestLatency(int brokerId, long startTimestamp, ApiKey? apiKey = null)
    {
        if (IsDisabled)
        {
            return;
        }

        if (brokerId < 0)
        {
            if (apiKey is { } requestApiKey)
            {
                StandardMetrics?.RecordRequest(requestApiKey, startTimestamp);
            }

            return;
        }

        long elapsedTimestampTicks = Math.Max(0, Stopwatch.GetTimestamp() - startTimestamp);
        RecordRequestLatencyTicks(brokerId, elapsedTimestampTicks);
        if (apiKey is { } key)
        {
            StandardMetrics?.RecordRequest(key, startTimestamp, elapsedTimestampTicks);
        }
    }

    public void RecordBrokerThrottle(int throttleTimeMs)
    {
        if (throttleTimeMs < 0)
        {
            return;
        }

        _brokerThrottleMeasurements.Record(throttleTimeMs);
    }

    internal int MaxObservedBrokerThrottleTimeMs =>
        (int)Math.Min(_brokerThrottleMeasurements.MaxObserved, int.MaxValue);

    internal void RecordRequestLatency(int brokerId, TimeSpan elapsed)
    {
        if (brokerId < 0 || IsDisabled)
        {
            return;
        }

        long elapsedTimestampTicks = Math.Max(0, (long)(elapsed.TotalSeconds * Stopwatch.Frequency));
        RecordRequestLatencyTicks(brokerId, elapsedTimestampTicks);
    }

    public ClientTelemetryMetricSnapshot Collect(ClientTelemetrySubscription subscription)
    {
        IReadOnlyList<string> requestedMetrics = subscription.RequestedMetrics;
        if (requestedMetrics.Count == 0)
        {
            return ClientTelemetryMetricSnapshot.Empty(subscription.DeltaTemporality);
        }

        bool includeConnectionCreationTotal = _connectionCreationTotalName is not null &&
            IsRequested(_connectionCreationTotalName, requestedMetrics);
        bool includeRequestLatencyAvg = _nodeRequestLatencyAvgName is not null &&
            IsRequested(_nodeRequestLatencyAvgName, requestedMetrics);
        bool includeRequestLatencyMax = _nodeRequestLatencyMaxName is not null &&
            IsRequested(_nodeRequestLatencyMaxName, requestedMetrics);
        bool includeBrokerThrottleTimeAvg = _brokerThrottleTimeAvgName is not null &&
            IsRequested(_brokerThrottleTimeAvgName, requestedMetrics);
        bool includeBrokerThrottleTimeMax = _brokerThrottleTimeMaxName is not null &&
            IsRequested(_brokerThrottleTimeMaxName, requestedMetrics);

        int capacity = (includeConnectionCreationTotal ? 1 : 0) +
            ((includeRequestLatencyAvg ? 1 : 0) + (includeRequestLatencyMax ? 1 : 0)) *
            Math.Max(1, _nodeRequestLatencies.Count) +
            (includeBrokerThrottleTimeAvg ? 1 : 0) +
            (includeBrokerThrottleTimeMax ? 1 : 0) +
            _applicationMetrics.Count;
        var metrics = new List<ClientTelemetryMetric>(capacity);
        long connectionCreationTotal = GetConnectionCreationTotal();

        if (includeConnectionCreationTotal)
        {
            long value = connectionCreationTotal;
            if (subscription.DeltaTemporality)
            {
                value = ConnectionCreationTotalProvider is null
                    ? Interlocked.Exchange(ref _connectionCreationDelta, 0)
                    : connectionCreationTotal - Interlocked.Exchange(ref _sharedConnectionCreationPrevious, connectionCreationTotal);
            }

            if (value != 0)
            {
                metrics.Add(new ClientTelemetryMetric(
                    _connectionCreationTotalName!,
                    ClientTelemetryMetricKind.Counter,
                    value,
                    s_emptyAttributes)
                {
                    UnitCode = ClientTelemetryMetricUnit.Dimensionless
                });
            }
        }

        if (includeRequestLatencyAvg || includeRequestLatencyMax)
        {
            foreach ((int nodeId, NodeRequestLatency? latency) in _nodeRequestLatencies)
            {
                LatencySnapshot snapshot = subscription.DeltaTemporality
                    ? latency.CollectDelta()
                    : latency.CollectCumulative();

                if (snapshot.Count == 0)
                {
                    continue;
                }

                ClientTelemetryMetricAttribute[] attributes = new[]
                {
                    new ClientTelemetryMetricAttribute("node_id", nodeId.ToString(CultureInfo.InvariantCulture))
                };

                if (includeRequestLatencyAvg)
                {
                    metrics.Add(new ClientTelemetryMetric(
                        _nodeRequestLatencyAvgName!,
                        ClientTelemetryMetricKind.Gauge,
                        StopwatchTicksToMilliseconds(snapshot.TotalTimestampTicks) / snapshot.Count,
                        attributes)
                    {
                        UnitCode = ClientTelemetryMetricUnit.Milliseconds
                    });
                }

                if (includeRequestLatencyMax)
                {
                    metrics.Add(new ClientTelemetryMetric(
                        _nodeRequestLatencyMaxName!,
                        ClientTelemetryMetricKind.Gauge,
                        StopwatchTicksToMilliseconds(snapshot.MaxTimestampTicks),
                        attributes)
                    {
                        UnitCode = ClientTelemetryMetricUnit.Milliseconds
                    });
                }
            }
        }

        if (includeBrokerThrottleTimeAvg || includeBrokerThrottleTimeMax)
        {
            BrokerThrottleSnapshot snapshot = subscription.DeltaTemporality
                ? _brokerThrottleMeasurements.CollectDelta()
                : _brokerThrottleMeasurements.CollectCumulative();

            if (snapshot.Count != 0)
            {
                if (includeBrokerThrottleTimeAvg)
                {
                    metrics.Add(new ClientTelemetryMetric(
                        _brokerThrottleTimeAvgName!,
                        ClientTelemetryMetricKind.Gauge,
                        snapshot.Total / (double)snapshot.Count,
                        s_emptyAttributes)
                    {
                        UnitCode = ClientTelemetryMetricUnit.Milliseconds
                    });
                }

                if (includeBrokerThrottleTimeMax)
                {
                    metrics.Add(new ClientTelemetryMetric(
                        _brokerThrottleTimeMaxName!,
                        ClientTelemetryMetricKind.Gauge,
                        snapshot.Max,
                        s_emptyAttributes)
                    {
                        UnitCode = ClientTelemetryMetricUnit.Milliseconds
                    });
                }
            }
        }

        ShareConsumerMetrics?.Collect(subscription, metrics);
        StandardMetrics?.Collect(subscription, metrics, connectionCreationTotal);
        AddApplicationMetrics(subscription, requestedMetrics, metrics);

        return metrics.Count == 0
            ? ClientTelemetryMetricSnapshot.Empty(subscription.DeltaTemporality)
            : new ClientTelemetryMetricSnapshot(subscription.DeltaTemporality, metrics)
            {
                ResourceAttributes = ResourceAttributesProvider?.Invoke() ?? default
            };
    }

    private void RecordRequestLatencyTicks(int brokerId, long elapsedTimestampTicks)
    {
        NodeRequestLatency latency = _nodeRequestLatencies.GetOrAdd(
            brokerId,
            static _ => new NodeRequestLatency());

        latency.Record(elapsedTimestampTicks);
    }

    private static bool IsRequested(string metricName, IReadOnlyList<string> requestedMetrics)
    {
        for (int i = 0; i < requestedMetrics.Count; i++)
        {
            string prefix = requestedMetrics[i];
            if (prefix.Length == 0 ||
                metricName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static double StopwatchTicksToMilliseconds(long stopwatchTicks)
    {
        return stopwatchTicks * 1000.0 / Stopwatch.Frequency;
    }

    private void AddApplicationMetrics(
        ClientTelemetrySubscription subscription,
        IReadOnlyList<string> requestedMetrics,
        List<ClientTelemetryMetric> metrics)
    {
        foreach ((_, ApplicationTelemetryMetric? metric) in _applicationMetrics)
        {
            if (!IsRequested(metric.Name, requestedMetrics))
            {
                continue;
            }

            double value;
            try
            {
                value = metric.Observe();
            }
            catch
            {
                continue;
            }

            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                continue;
            }

            metrics.Add(new ClientTelemetryMetric(
                metric.Name,
                ToClientMetricKind(metric.Kind),
                ToClientMetricValue(metric, value, subscription.DeltaTemporality),
                ToClientMetricAttributes(metric.Attributes)));
        }
    }

    private double ToClientMetricValue(
        ApplicationTelemetryMetric metric,
        double value,
        bool deltaTemporality)
    {
        return metric.Kind == ApplicationTelemetryMetricKind.Counter && deltaTemporality
            ? GetApplicationCounterDelta(metric.Name, value)
            : value;
    }

    private double GetApplicationCounterDelta(string name, double value)
    {
        while (true)
        {
            if (!_applicationCounterPreviousValues.TryGetValue(name, out double previous))
            {
                if (_applicationCounterPreviousValues.TryAdd(name, value))
                {
                    return value;
                }

                continue;
            }

            if (_applicationCounterPreviousValues.TryUpdate(name, value, previous))
            {
                return value >= previous ? value - previous : value;
            }
        }
    }

    private static ClientTelemetryMetricKind ToClientMetricKind(ApplicationTelemetryMetricKind kind)
    {
        return kind switch
        {
            ApplicationTelemetryMetricKind.Counter => ClientTelemetryMetricKind.Counter,
            ApplicationTelemetryMetricKind.Gauge => ClientTelemetryMetricKind.Gauge,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported application metric kind")
        };
    }

    private static IReadOnlyList<ClientTelemetryMetricAttribute> ToClientMetricAttributes(
        IReadOnlyDictionary<string, string> attributes)
    {
        if (attributes.Count == 0)
        {
            return s_emptyAttributes;
        }

        var result = new ClientTelemetryMetricAttribute[attributes.Count];
        int i = 0;
        foreach ((string? name, string? value) in attributes)
        {
            result[i++] = new ClientTelemetryMetricAttribute(name, value);
        }

        return result;
    }

    private readonly record struct LatencySnapshot(
        long Count,
        long TotalTimestampTicks,
        long MaxTimestampTicks);

    private readonly record struct BrokerThrottleSnapshot(long Count, long Total, long Max);

    private sealed class BrokerThrottleMeasurements
    {
        private long _count;
        private long _total;
        private long _max;
        private long _deltaCount;
        private long _deltaTotal;
        private long _deltaMax;

        public long MaxObserved => Volatile.Read(ref _max);

        public void Record(int throttleTimeMs)
        {
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _total, throttleTimeMs);
            AtomicMax(ref _max, throttleTimeMs);

            Interlocked.Increment(ref _deltaCount);
            Interlocked.Add(ref _deltaTotal, throttleTimeMs);
            AtomicMax(ref _deltaMax, throttleTimeMs);
        }

        public BrokerThrottleSnapshot CollectCumulative()
        {
            return new(
                Volatile.Read(ref _count),
                Volatile.Read(ref _total),
                Volatile.Read(ref _max));
        }

        public BrokerThrottleSnapshot CollectDelta()
        {
            return new(
                Interlocked.Exchange(ref _deltaCount, 0),
                Interlocked.Exchange(ref _deltaTotal, 0),
                Interlocked.Exchange(ref _deltaMax, 0));
        }

        private static void AtomicMax(ref long target, long value)
        {
            long current = Volatile.Read(ref target);
            while (value > current)
            {
                long original = Interlocked.CompareExchange(ref target, value, current);
                if (original == current)
                {
                    return;
                }

                current = original;
            }
        }
    }

    private sealed class NodeRequestLatency
    {
        private long _count;
        private long _totalTimestampTicks;
        private long _maxTimestampTicks;
        private long _deltaCount;
        private long _deltaTotalTimestampTicks;
        private long _deltaMaxTimestampTicks;

        public void Record(long elapsedTimestampTicks)
        {
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _totalTimestampTicks, elapsedTimestampTicks);
            AtomicMax(ref _maxTimestampTicks, elapsedTimestampTicks);

            Interlocked.Increment(ref _deltaCount);
            Interlocked.Add(ref _deltaTotalTimestampTicks, elapsedTimestampTicks);
            AtomicMax(ref _deltaMaxTimestampTicks, elapsedTimestampTicks);
        }

        public LatencySnapshot CollectCumulative()
        {
            return new(
                Volatile.Read(ref _count),
                Volatile.Read(ref _totalTimestampTicks),
                Volatile.Read(ref _maxTimestampTicks));
        }

        public LatencySnapshot CollectDelta()
        {
            return new(
                Interlocked.Exchange(ref _deltaCount, 0),
                Interlocked.Exchange(ref _deltaTotalTimestampTicks, 0),
                Interlocked.Exchange(ref _deltaMaxTimestampTicks, 0));
        }

        private static void AtomicMax(ref long target, long value)
        {
            long current = Volatile.Read(ref target);
            while (value > current)
            {
                long original = Interlocked.CompareExchange(ref target, value, current);
                if (original == current)
                {
                    return;
                }

                current = original;
            }
        }
    }
}
