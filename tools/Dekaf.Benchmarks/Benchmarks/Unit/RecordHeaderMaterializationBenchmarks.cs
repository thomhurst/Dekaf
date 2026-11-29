using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Jobs;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
[ShortRunJob]
public class RecordHeaderMaterializationBenchmarks
{
    private static readonly ReadOnlyMemory<byte> s_data = "value"u8.ToArray();
    private PendingFetchData _headerOwner = null!;
    private IDeserializer<string> _keyDeserializer = null!;
    private IDeserializer<string> _valueDeserializer = null!;
    private Headers _materializedHeaders = null!;
    private RecordHeaderRoutingLookup _headerLookup;
    private Header[] _pooledHeaders = null!;

    [GlobalSetup]
    public void Setup()
    {
        _headerOwner = PendingFetchData.Create(
            "benchmark-topic",
            partitionIndex: 0,
            Array.Empty<RecordBatch>());
        _keyDeserializer = RecordHeaderDeserializer.WrapIfNeeded(new HeaderDeserializer());
        _valueDeserializer = RecordHeaderDeserializer.WrapIfNeeded(new HeaderDeserializer());
        _materializedHeaders = new Headers(32);
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(_keyDeserializer, _valueDeserializer)!;
        var headers = new Header[32];
        for (int index = 0; index < headers.Length; index++)
        {
            headers[index] = new Header($"header-{index}", s_data);
        }

        _pooledHeaders = headers;
        _headerLookup = new RecordHeaderRoutingLookup(
            plan,
            headers,
            headers.Length,
            firstIndex: 0,
            secondIndex: 0,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);

        _ = TwoDecoratorsWith32Headers();
        _ = LazyHeadersFirstAccessWith32Headers();
        _ = TryGetHeaderWith32Headers();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _headerOwner.Dispose();
    }

    [Benchmark]
    public ConsumeResult<string, string> TwoDecoratorsWith32Headers()
    {
        return ConsumeResult<string, string>.CreateWithHeaderRouting(
            topic: "benchmark-topic",
            partition: 0,
            offset: 1,
            keyData: s_data,
            isKeyNull: false,
            valueData: s_data,
            isValueNull: false,
            pooledHeaders: null,
            pooledHeaderCount: 0,
            in _headerLookup,
            _headerOwner,
            timestampMs: 0,
            timestampType: TimestampType.CreateTime,
            leaderEpoch: null,
            _materializedHeaders,
            _keyDeserializer,
            _valueDeserializer);
    }

    [Benchmark]
    public Header LazyHeadersFirstAccessWith32Headers()
    {
        return LazyConsumeHeaders.Create(
            _pooledHeaders,
            _pooledHeaders.Length,
            _headerOwner,
            _headerOwner.HeaderGeneration)[0];
    }

    [Benchmark]
    public bool TryGetHeaderWith32Headers()
    {
        return new ConsumeResult<string, string>(
            topic: "benchmark-topic",
            partition: 0,
            offset: 1,
            keyData: default,
            isKeyNull: true,
            valueData: default,
            isValueNull: true,
            _pooledHeaders,
            _pooledHeaders.Length,
            _headerOwner,
            timestampMs: 0,
            timestampType: TimestampType.CreateTime,
            leaderEpoch: null,
            keyDeserializer: null,
            valueDeserializer: null).TryGetHeader("header-31", out _);
    }

    private sealed class HeaderDeserializer : IDeserializer<string>, IRecordHeaderDeserializer
    {
        public bool ConsumesRecordHeaders => true;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return context.Headers is null ? string.Empty : "value";
        }
    }
}
