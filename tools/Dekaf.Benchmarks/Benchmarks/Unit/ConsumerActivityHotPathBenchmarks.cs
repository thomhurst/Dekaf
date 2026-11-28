using System.Diagnostics;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Broker-free cost benchmark for sampled consumer activities with and without producer context.
/// The span tags the partition id through the same cached tag value the traced producer send uses.
/// Activity sampling intentionally creates a diagnostic span; the zero-listener consume path
/// remains the zero-allocation hot-path gate.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 10)]
public class ConsumerActivityHotPathBenchmarks
{
    private KafkaConsumer<string, string> _consumer = null!;
    private PendingFetchData _pending = null!;
    private ActivityListener _listener = null!;
    private StartConsumeActivity _startActivity = null!;
    private Header[]? _headers;

    [Params(false, true)]
    public bool WithProducerContext
    {
        get; set;
    }

    // Partition ids other than the first; 2048 is past the cached partition id table, so the span
    // tags it from the overflow cache.
    [Params(3, 2048)]
    public int Partition
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _headers = WithProducerContext
            ? [new Header("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"u8.ToArray())]
            : null;
        _listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                source.Name == Diagnostics.DekafDiagnostics.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(_listener);

        _consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "consumer-activity-hot-path",
                GroupId = "consumer-activity-hot-path"
            },
            Serializers.String,
            Serializers.String);
        _pending = PendingFetchData.Create("orders", Partition, Array.Empty<RecordBatch>());

        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "StartConsumeActivity",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        _startActivity = method.CreateDelegate<StartConsumeActivity>();

        MetadataManager metadataManager = GetInstanceField<MetadataManager>(_consumer, "_metadataManager");
        typeof(MetadataManager)
            .GetMethod(
                "UpdateMetadataClusterId",
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                [typeof(string)],
                modifiers: null)?
            .Invoke(metadataManager, ["consumer-activity-hot-path"]);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _pending.Dispose();
        _listener.Dispose();
        await _consumer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public void StartAndStop()
    {
        using Activity? activity = _startActivity(
            _consumer,
            _pending,
            headers: _headers,
            offset: 42,
            isTombstone: false,
            isProcessSpan: false);
    }

    private static T GetInstanceField<T>(object target, string name)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        return (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;
    }

    private delegate Activity? StartConsumeActivity(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending,
        IReadOnlyList<Header>? headers,
        long offset,
        bool isTombstone,
        bool isProcessSpan);
}
