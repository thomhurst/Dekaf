using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state cost of awaiting one produce completion while a metrics listener is subscribed,
/// with and without a sampled send span, plus the per-batch delivered counters. The completion
/// is signalled after the await suspends, so the async state machine is exercised as in a real send.
/// </summary>
[MemoryDiagnoser]
public class ProducerTelemetryAwaitBenchmarks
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

    [GlobalSetup]
    public void Setup()
    {
        _meterListener = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName)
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
        _awaitWithMetrics = CreateDelegate<AwaitWithMetricsDelegate>("AwaitWithMetrics");
        _awaitWithActivity = CreateDelegate<AwaitWithActivityDelegate>("AwaitWithActivity");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _activityListener?.Dispose();
        _meterListener.Dispose();
        await _pool.DisposeAsync().ConfigureAwait(false);
        await _producer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public long AwaitProduceCompletion()
    {
        PooledValueTaskSource<RecordMetadata> completion = _pool.Rent();
        completion.SetRunContinuationsAsynchronously(false);
        ValueTask<RecordMetadata> pending;
        if (Tracing)
        {
            Activity activity = DekafDiagnostics.Source.StartActivity("send " + Topic, ActivityKind.Producer)!;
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

    private T CreateDelegate<T>(string name)
        where T : Delegate
    {
        MethodInfo method = typeof(KafkaProducer<string, string>).GetMethod(
            name,
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!;
        return method.IsStatic ? method.CreateDelegate<T>() : method.CreateDelegate<T>(_producer);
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
