using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state cost of client telemetry while a metrics listener is subscribed: awaiting one
/// produce completion with and without a sampled send span, the producer's per-batch delivered
/// counters with and without batch histograms, and the consumer's per-fetch received counters and fetch
/// duration. The completion is signalled after the await suspends, so the async state machine
/// is exercised as in a real send.
/// </summary>
[MemoryDiagnoser]
public class ClientTelemetryMetricsBenchmarks
{
    private const string Topic = "benchmark-topic";
    private readonly RecordMetadata _metadata = new()
    {
        Topic = Topic,
        Partition = 3,
        Offset = 42,
        Timestamp = DateTimeOffset.UnixEpoch
    };
    private KafkaProducer<string, string> _producer = null!;
    private KafkaConsumer<string, string> _consumer = null!;
    private PendingFetchData _fetch = null!;
    private Action<PendingFetchData> _emitFetchMetrics = null!;
    private Action<long, int> _recordFetchDuration = null!;
    private ValueTaskSourcePool<RecordMetadata> _pool = null!;
    private MeterListener _meterListener = null!;
    private ActivityListener? _activityListener;
    private AwaitWithMetricsDelegate _awaitWithMetrics = null!;
    private AwaitWithActivityDelegate _awaitWithActivity = null!;

    [Params(false, true)]
    public bool Tracing
    {
        get; set;
    }

    [Params(false, true)]
    public bool BatchHistograms
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName &&
                    (BatchHistograms || instrument.Name is not ("dekaf.producer.batch.size" or "dekaf.producer.batch.records")))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        _meterListener.SetMeasurementEventCallback<double>(static (_, _, _, _) =>
        {
        });
        _meterListener.SetMeasurementEventCallback<long>(static (_, _, _, _) =>
        {
        });
        _meterListener.Start();

        if (Tracing)
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == DekafDiagnostics.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
            };
            ActivitySource.AddActivityListener(_activityListener);
        }

        _producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "producer-telemetry-await"
            },
            Serializers.String,
            Serializers.String);
        _pool = new ValueTaskSourcePool<RecordMetadata>();
        // Earlier revisions declare these helpers as instance methods, later ones as static.
        _awaitWithMetrics = CreateDelegate<AwaitWithMetricsDelegate>(_producer, "AwaitWithMetrics");
        _awaitWithActivity = CreateDelegate<AwaitWithActivityDelegate>(_producer, "AwaitWithActivity");

        _consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "consumer-telemetry-metrics",
                GroupId = "consumer-telemetry-metrics"
            },
            Serializers.String,
            Serializers.String);
        _fetch = PendingFetchData.Create(Topic, 3, Array.Empty<RecordBatch>());
        _emitFetchMetrics = CreateDelegate<Action<PendingFetchData>>(_consumer, "EmitFetchMetrics");
        _recordFetchDuration = CreateDelegate<Action<long, int>>(_consumer, "RecordFetchDuration");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _activityListener?.Dispose();
        _meterListener.Dispose();
        _fetch.Dispose();
        await _pool.DisposeAsync().ConfigureAwait(false);
        await _producer.DisposeAsync().ConfigureAwait(false);
        await _consumer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public long AwaitProduceCompletion()
    {
        PooledValueTaskSource<RecordMetadata> completion = _pool.Rent();
        completion.SetRunContinuationsAsynchronously(false);
        ValueTask<RecordMetadata> pending;
        if (Tracing)
        {
            // Like the producer, take the span back out of Current: AwaitWithActivity disposes it
            // inside its own async context, so otherwise each span would parent the next one.
            Activity? callerActivity = Activity.Current;
            Activity activity = DekafDiagnostics.Source.StartActivity("send " + Topic, ActivityKind.Producer)!;
            Activity.Current = callerActivity;
            pending = _awaitWithActivity(completion, activity, Topic, CancellationToken.None);
        }
        else
        {
            pending = _awaitWithMetrics(completion, Topic, CancellationToken.None);
        }

        completion.TrySetResult(_metadata);
        return pending.GetAwaiter().GetResult().Offset;
    }

    [Benchmark]
    public void RecordBatchDelivered()
    {
        DekafMetrics.RecordBatchDelivered(Topic, recordCount: 8, encodedBytes: 1024);
    }

    /// <summary>
    /// One fetched batch's metrics: the received message and byte counters, then the fetch duration.
    /// </summary>
    [Benchmark]
    public void EmitConsumerFetchMetrics()
    {
        _fetch.TrackConsumed(offset: 42, messageBytes: 128);
        _emitFetchMetrics(_fetch);
        _recordFetchDuration(Stopwatch.GetTimestamp(), 1);
    }

    private static T CreateDelegate<T>(object client, string name)
        where T : Delegate
    {
        MethodInfo method = client.GetType().GetMethod(
            name,
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!;
        return method.IsStatic ? method.CreateDelegate<T>() : method.CreateDelegate<T>(client);
    }

    private delegate ValueTask<RecordMetadata> AwaitWithMetricsDelegate(
        PooledValueTaskSource<RecordMetadata> completion,
        string topic,
        CancellationToken cancellationToken);

    private delegate ValueTask<RecordMetadata> AwaitWithActivityDelegate(
        PooledValueTaskSource<RecordMetadata> completion,
        Activity activity,
        string topic,
        CancellationToken cancellationToken);
}
