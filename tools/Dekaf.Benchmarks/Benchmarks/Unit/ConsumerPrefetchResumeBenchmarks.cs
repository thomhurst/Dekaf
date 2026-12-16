using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
public class ConsumerPrefetchResumeBenchmarks
{
    private readonly TopicPartition[] _partitions = [new("prefetch-resume", 0)];
    private KafkaConsumer<byte[], byte[]> _consumer = null!;
    private Func<ValueTask<bool>>? _wait;

    [GlobalSetup]
    public void Setup()
    {
        _consumer = new KafkaConsumer<byte[], byte[]>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"]
        }, Serializers.ByteArray, Serializers.ByteArray);
        _consumer.Assign(_partitions);
        // The baseline has no wake to consume. Bind once so each candidate resume
        // starts with a clear signal, as it would after prefetch restarted.
        _wait = _consumer.GetType().GetMethod("WaitForPrefetchResumeAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.CreateDelegate<Func<ValueTask<bool>>>(_consumer);
    }

    [Benchmark]
    public ValueTask<bool> PauseAndResume()
    {
        _consumer.Pause(_partitions);
        _consumer.Resume(_partitions);
        return _wait?.Invoke() ?? new ValueTask<bool>(true);
    }

    [GlobalCleanup]
    public ValueTask Cleanup()
    {
        return _consumer.DisposeAsync();
    }
}
