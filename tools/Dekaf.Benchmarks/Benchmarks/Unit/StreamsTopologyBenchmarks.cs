using System.Buffers;
using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;
using Dekaf.Streams;
using Dekaf.Streams.Internal;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures the per-record cost of a Dekaf.Streams task and verifies zero steady-state allocation:
/// a stateless pipeline to a sink, a keyed count with its changelog write, and the same kinds of
/// topology with serdes that are prepared before use. Setup completes the preparation.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class StreamsTopologyBenchmarks
{
    private const int RecordCount = 64;
    private static readonly Payload s_payload = new(42);
    private readonly RawRecord[] _records = new RawRecord[RecordCount];
    private StreamTask _stateless = null!;
    private StreamTask _count = null!;
    private StreamTask _schemaRegistry = null!;
    private StreamTask _routedSchemaRegistry = null!;
    private StreamTask _preparedReduce = null!;
    private SchemaRegistrySerializer<Payload> _schemaRegistrySerializer = null!;
    private int _next;

    [GlobalSetup]
    public void Setup()
    {
        for (int i = 0; i < RecordCount; i++)
        {
            byte[] key = new byte[sizeof(long)];
            byte[] value = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(key, i % 8);
            BinaryPrimitives.WriteInt64BigEndian(value, i);
            _records[i] = new RawRecord(key, false, value, false, timestamp: i, offset: i, headers: null);
        }

        var stateless = new StreamsBuilder("bench");
        stateless.Stream("numbers", Serializers.Int64, Serializers.Int64)
            .Where(static (_, value) => value >= 0)
            .Select(static (_, value) => value * 2)
            .ToTopic("doubled", Serializers.Int64, Serializers.Int64);
        _stateless = new StreamTask(stateless.Build(), 0, 0, new DiscardingCollector());

        var count = new StreamsBuilder("bench");
        count.Stream("numbers", Serializers.Int64, Serializers.Int64)
            .GroupByKey()
            .Count("counts")
            .ToStream()
            .ToTopic("counts-out", Serializers.Int64, Serializers.Int64);
        _count = new StreamTask(count.Build(), 0, 0, new DiscardingCollector());

        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" };
        _schemaRegistrySerializer = new SchemaRegistrySerializer<Payload>(
            new AvroSchemaRegistrySerializerBenchmarks.BenchmarkSchemaRegistryClient(),
            static (value, destination) =>
            {
                BinaryPrimitives.WriteInt64BigEndian(destination.GetSpan(sizeof(long)), value.Number);
                destination.Advance(sizeof(long));
            },
            () => schema);
        _schemaRegistry = CreatePayloadTask(_schemaRegistrySerializer);
        _routedSchemaRegistry = CreatePayloadTask(
            new TopicRoutingSerializer<Payload>().Register("payloads", _schemaRegistrySerializer).Freeze());

        var serde = new PreparedNumberSerde();
        var reduce = new StreamsBuilder("bench");
        reduce.Stream("numbers", serde, serde)
            .GroupByKey()
            .Reduce("latest", static (_, value) => value, serde)
            .ToStream()
            .ToTopic("latest-out", serde, serde);
        _preparedReduce = new StreamTask(reduce.Build(), 0, 0, new DiscardingCollector());

        _schemaRegistry.Process("numbers", in _records[0]);
        _routedSchemaRegistry.Process("numbers", in _records[0]);
        _preparedReduce.Process("numbers", in _records[0]);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _stateless.Dispose();
        _count.Dispose();
        _schemaRegistry.Dispose();
        _routedSchemaRegistry.Dispose();
        _preparedReduce.Dispose();
        await _schemaRegistrySerializer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public void WhereSelectToTopic()
    {
        _stateless.Process("numbers", in _records[Next()]);
    }

    [Benchmark]
    public void GroupByKeyCount()
    {
        _count.Process("numbers", in _records[Next()]);
    }

    [Benchmark]
    public void SchemaRegistryToTopic()
    {
        _schemaRegistry.Process("numbers", in _records[Next()]);
    }

    [Benchmark]
    public void RoutedSchemaRegistryToTopic()
    {
        _routedSchemaRegistry.Process("numbers", in _records[Next()]);
    }

    [Benchmark]
    public void PreparedSerdeReduce()
    {
        _preparedReduce.Process("numbers", in _records[Next()]);
    }

    private static StreamTask CreatePayloadTask(ISerializer<Payload> serializer)
    {
        var builder = new StreamsBuilder("bench");
        builder.Stream("numbers", Serializers.Int64, Serializers.Int64)
            .Select(static (_, _) => s_payload)
            .ToTopic("payloads", Serializers.Int64, serializer);
        return new StreamTask(builder.Build(), 0, 0, new DiscardingCollector());
    }

    private int Next()
    {
        return _next = (_next + 1) % RecordCount;
    }

    private sealed record Payload(long Number);

    // Always prepared, so only the cost that the topology adds around a prepared serde is measured.
    private sealed class PreparedNumberSerde : ISerde<long>, IAsyncSerializerPreparer<long>, IAsyncDeserializerPreparer<long>
    {
        public ValueTask PrepareAsync(long value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public void Serialize<TWriter>(long value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Serializers.Int64.Serialize(value, ref destination, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out long value)
        {
            value = Serializers.Int64.Deserialize(data, context);
            return true;
        }

        public long Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.Int64.Deserialize(data, context);
        }
    }

    private sealed class DiscardingCollector : IRecordCollector
    {
        public void Send(
            string topic,
            int partition,
            ReadOnlySpan<byte> key,
            bool keyIsNull,
            ReadOnlySpan<byte> value,
            bool valueIsNull,
            long timestamp,
            Headers? headers)
        {
        }
    }
}
