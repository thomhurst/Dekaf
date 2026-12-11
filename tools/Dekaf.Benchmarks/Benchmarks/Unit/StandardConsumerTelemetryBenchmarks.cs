using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>Assignment checks reached by buffered consumption, including asynchronous deserializers.</summary>
[MemoryDiagnoser]
public class StandardConsumerTelemetryBenchmarks
{
    private static readonly string[] s_metricPrefixes = ["org.apache.kafka.consumer."];
    private KafkaConsumer<Ignore, ReadOnlyMemory<byte>> _consumer = null!;

    [Params(false, true)]
    public bool Subscribed
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _consumer = new(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Manual,
            QueuedMinMessages = 1
        }, Serializers.Ignore, Serializers.RawBytes);
        BufferedConsumerHarness.InitializeForBufferedFastPath(_consumer, "telemetry", 0);
        if (Subscribed)
        {
            object collector = BufferedConsumerHarness.GetPrivateField(_consumer, "_telemetryMetricCollector")!;
            // Enable the new subscription on the candidate; the baseline has no standard recorder.
            MethodInfo? subscribe = collector.GetType().GetMethod("Subscribe", BindingFlags.Instance | BindingFlags.NonPublic);
            if (subscribe is not null)
            {
                // Reflection does not fill optional parameters, and the signature differs between revisions.
                object?[] arguments = new object?[subscribe.GetParameters().Length];
                Array.Fill(arguments, Type.Missing);
                arguments[0] = s_metricPrefixes;
                subscribe.Invoke(collector, BindingFlags.OptionalParamBinding, null, arguments, null);
            }
        }
    }

    [Benchmark]
    public ValueTask BufferedAssignment()
    {
        return _consumer.EnsureAssignmentForPollAsync(default);
    }

    [GlobalCleanup]
    public ValueTask Cleanup()
    {
        return _consumer.DisposeAsync();
    }
}
