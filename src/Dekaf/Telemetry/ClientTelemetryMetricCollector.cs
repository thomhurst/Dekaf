using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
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
    // Which built-in per-request measurements a push can still read. Every request and
    // response reads it once, so unrequested metrics cost no timestamp and no atomic.
    private int _activeMetrics;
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

    /// <summary>
    /// Narrows recording to the metrics a broker subscription requests. <paramref name="deltaTemporality"/>
    /// selects the half (delta or cumulative) the push reads; <see langword="null"/> keeps both.
    /// </summary>
    internal void Subscribe(IReadOnlyList<string> prefixes, bool? deltaTemporality = null)
    {
        // Disable is terminal: a later subscription must not recreate measurements.
        if (IsDisabled)
        {
            return;
        }

        ShareConsumerMetrics?.Subscribe(prefixes);
        StandardMetrics?.Subscribe(prefixes, GetConnectionCreationTotal());

        ActiveMetrics active = ActiveMetrics.None;
        if (IsRequested(_nodeRequestLatencyAvgName, prefixes) || IsRequested(_nodeRequestLatencyMaxName, prefixes))
        {
            active |= ActiveMetrics.NodeRequestLatency;
        }

        if (IsRequested(_brokerThrottleTimeAvgName, prefixes) || IsRequested(_brokerThrottleTimeMaxName, prefixes))
        {
            active |= ActiveMetrics.BrokerThrottle;
        }

        if (active != ActiveMetrics.None)
        {
            active |= deltaTemporality switch
            {
                true => ActiveMetrics.Delta,
                false => ActiveMetrics.Cumulative,
                null => ActiveMetrics.Delta | ActiveMetrics.Cumulative
            };
        }

        // A half that the previous mask did not update holds samples from before it stopped
        // (or none). Clear it before recording into it again, so the push reads only samples
        // taken from this subscription on. Recorders still on the previous mask do not touch it.
        int previous = Volatile.Read(ref _activeMetrics);
        ActiveMetrics staleLatency = StaleHalves(previous, (int)active, ActiveMetrics.NodeRequestLatency);
        if (staleLatency != ActiveMetrics.None)
        {
            foreach (KeyValuePair<int, NodeRequestLatency> latency in _nodeRequestLatencies)
            {
                latency.Value.Reset(staleLatency);
            }
        }

        ActiveMetrics staleThrottle = StaleHalves(previous, (int)active, ActiveMetrics.BrokerThrottle);
        if (staleThrottle != ActiveMetrics.None)
        {
            _brokerThrottleMeasurements.Reset(staleThrottle);
        }

        // Disable is terminal. The exchange fences the store before the flag read, so a
        // subscription that races Disable cannot leave recording enabled.
        Interlocked.Exchange(ref _activeMetrics, (int)active);
        if (IsDisabled)
        {
            Volatile.Write(ref _activeMetrics, (int)ActiveMetrics.None);
            ShareConsumerMetrics?.Disable();
            StandardMetrics?.Disable();
        }
    }

    private static ActiveMetrics StaleHalves(int previous, int next, ActiveMetrics metric)
    {
        const ActiveMetrics Halves = ActiveMetrics.Cumulative | ActiveMetrics.Delta;
        ActiveMetrics read = ((ActiveMetrics)next & metric) != 0 ? (ActiveMetrics)next & Halves : ActiveMetrics.None;
        ActiveMetrics updated = ((ActiveMetrics)previous & metric) != 0
            ? (ActiveMetrics)previous & Halves
            : ActiveMetrics.None;
        return read & ~updated;
    }

    internal void Disable()
    {
        Volatile.Write(ref _disabled, 1);
        Volatile.Write(ref _activeMetrics, (int)ActiveMetrics.None);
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

        // Producer and consumer record their built-in metrics until a subscription narrows them;
        // admin and share consumer clients export neither node latency nor broker throttle.
        _activeMetrics = StandardMetrics is null
            ? (int)ActiveMetrics.None
            : (int)(ActiveMetrics.NodeRequestLatency | ActiveMetrics.BrokerThrottle |
                ActiveMetrics.Cumulative | ActiveMetrics.Delta);
    }

    /// <summary>
    /// Whether a request with <paramref name="apiKey"/> feeds a metric a push can read, so the
    /// connection should take a start timestamp for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ShouldRecordRequestLatency(ApiKey apiKey)
    {
        return (Volatile.Read(ref _activeMetrics) & (int)ActiveMetrics.NodeRequestLatency) != 0 ||
            (StandardMetrics is { } standard && standard.IsRequestMeasured(apiKey));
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

        int active = Volatile.Read(ref _activeMetrics);
        if ((active & (int)ActiveMetrics.NodeRequestLatency) == 0)
        {
            if (apiKey is { } standardApiKey)
            {
                StandardMetrics?.RecordRequest(standardApiKey, startTimestamp);
            }

            return;
        }

        long elapsedTimestampTicks = Math.Max(0, Stopwatch.GetTimestamp() - startTimestamp);
        RecordRequestLatencyTicks(brokerId, elapsedTimestampTicks, active);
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

        int active = Volatile.Read(ref _activeMetrics);
        if ((active & (int)ActiveMetrics.BrokerThrottle) != 0)
        {
            _brokerThrottleMeasurements.Record(throttleTimeMs, active);
        }
        else if (throttleTimeMs > 0)
        {
            // Delivery diagnostics read the maximum even when no push does.
            _brokerThrottleMeasurements.RecordMaxObserved(throttleTimeMs);
        }
    }

    internal int MaxObservedBrokerThrottleTimeMs =>
        (int)Math.Min(_brokerThrottleMeasurements.MaxObserved, int.MaxValue);

    internal void RecordRequestLatency(int brokerId, TimeSpan elapsed)
    {
        if (brokerId < 0 || IsDisabled)
        {
            return;
        }

        int active = Volatile.Read(ref _activeMetrics);
        if ((active & (int)ActiveMetrics.NodeRequestLatency) == 0)
        {
            return;
        }

        long elapsedTimestampTicks = Math.Max(0, (long)(elapsed.TotalSeconds * Stopwatch.Frequency));
        RecordRequestLatencyTicks(brokerId, elapsedTimestampTicks, active);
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

    private void RecordRequestLatencyTicks(int brokerId, long elapsedTimestampTicks, int active)
    {
        NodeRequestLatency latency = _nodeRequestLatencies.GetOrAdd(
            brokerId,
            static _ => new NodeRequestLatency());

        latency.Record(elapsedTimestampTicks, active);
    }

    private static bool IsRequested(string? metricName, IReadOnlyList<string> requestedMetrics)
    {
        if (metricName is null)
        {
            return false;
        }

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

    /// <summary>
    /// Built-in measurements a push can read. A subscription selects one temporality half; the
    /// unread half is not updated. <see cref="Subscribe"/> clears a half before it is read again,
    /// so after a temporality change the newly read average and maximum gauges cover samples
    /// from that change on.
    /// </summary>
    [Flags]
    private enum ActiveMetrics
    {
        None = 0,
        NodeRequestLatency = 1,
        BrokerThrottle = 2,
        Cumulative = 4,
        Delta = 8
    }

    private sealed class BrokerThrottleMeasurements
    {
        private long _count;
        private long _total;
        private long _max;
        private long _deltaCount;
        private long _deltaTotal;
        private long _deltaMax;
        // Lifetime maximum for delivery diagnostics, independent of which samples a push reads.
        private long _maxObserved;

        public long MaxObserved => Volatile.Read(ref _maxObserved);

        public void Record(int throttleTimeMs, int active)
        {
            // Unthrottled responses only count: adding zero or comparing a zero maximum
            // cannot change the total or maximum.
            if ((active & (int)ActiveMetrics.Cumulative) != 0)
            {
                Interlocked.Increment(ref _count);
                if (throttleTimeMs > 0)
                {
                    Interlocked.Add(ref _total, throttleTimeMs);
                }
            }

            if (throttleTimeMs > 0)
            {
                AtomicMax(ref _maxObserved, throttleTimeMs);
                if ((active & (int)ActiveMetrics.Cumulative) != 0)
                {
                    AtomicMax(ref _max, throttleTimeMs);
                }
            }

            if ((active & (int)ActiveMetrics.Delta) != 0)
            {
                Interlocked.Increment(ref _deltaCount);
                if (throttleTimeMs > 0)
                {
                    Interlocked.Add(ref _deltaTotal, throttleTimeMs);
                    AtomicMax(ref _deltaMax, throttleTimeMs);
                }
            }
        }

        public void RecordMaxObserved(int throttleTimeMs)
        {
            AtomicMax(ref _maxObserved, throttleTimeMs);
        }

        public void Reset(ActiveMetrics halves)
        {
            if ((halves & ActiveMetrics.Cumulative) != 0)
            {
                Volatile.Write(ref _count, 0);
                Volatile.Write(ref _total, 0);
                Volatile.Write(ref _max, 0);
            }

            if ((halves & ActiveMetrics.Delta) != 0)
            {
                Volatile.Write(ref _deltaCount, 0);
                Volatile.Write(ref _deltaTotal, 0);
                Volatile.Write(ref _deltaMax, 0);
            }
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

        public void Record(long elapsedTimestampTicks, int active)
        {
            if ((active & (int)ActiveMetrics.Cumulative) != 0)
            {
                Interlocked.Increment(ref _count);
                Interlocked.Add(ref _totalTimestampTicks, elapsedTimestampTicks);
                AtomicMax(ref _maxTimestampTicks, elapsedTimestampTicks);
            }

            if ((active & (int)ActiveMetrics.Delta) != 0)
            {
                Interlocked.Increment(ref _deltaCount);
                Interlocked.Add(ref _deltaTotalTimestampTicks, elapsedTimestampTicks);
                AtomicMax(ref _deltaMaxTimestampTicks, elapsedTimestampTicks);
            }
        }

        public void Reset(ActiveMetrics halves)
        {
            if ((halves & ActiveMetrics.Cumulative) != 0)
            {
                Volatile.Write(ref _count, 0);
                Volatile.Write(ref _totalTimestampTicks, 0);
                Volatile.Write(ref _maxTimestampTicks, 0);
            }

            if ((halves & ActiveMetrics.Delta) != 0)
            {
                Volatile.Write(ref _deltaCount, 0);
                Volatile.Write(ref _deltaTotalTimestampTicks, 0);
                Volatile.Write(ref _deltaMaxTimestampTicks, 0);
            }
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
