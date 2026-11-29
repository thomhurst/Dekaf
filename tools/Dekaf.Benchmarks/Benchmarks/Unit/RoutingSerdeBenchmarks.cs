using System.Buffers;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>Measures frozen routing overhead and verifies zero steady-state allocation.</summary>
[MemoryDiagnoser]
[ShortRunJob]
[Config(typeof(RoutingConfig))]
public class RoutingSerdeBenchmarks
{
    private static readonly Event s_payload = new();
    private static readonly ReadOnlyMemory<byte> s_data = new byte[] { 1, 2, 3 };
    private static readonly ReadOnlyMemory<byte> s_framedData = new byte[] { 0, 0, 0, 0, 42, 1, 2, 3 };
    private readonly EventDeserializer _deserializer = new();
    private readonly EventSerializer _serializer = new();
    private ArrayBufferWriter<byte> _buffer = new(16);
    private TopicRoutingDeserializer<Event> _topicDeserializer = null!;
    private IAsyncDeserializerPreparer<Event> _preparedTopicDeserializer = null!;
    private SchemaIdRoutingDeserializer<Event> _schemaIdDeserializer = null!;
    private IAsyncDeserializerPreparer<Event> _preparedSchemaIdDeserializer = null!;
    private HeaderRoutingDeserializer<Event> _headerDeserializer = null!;
    private IDeserializer<Event> _topicHeaderDeserializer = null!;
    private IDeserializer<Event> _schemaIdHeaderDeserializer = null!;
    private IDeserializer<Event> _decoratedHeaderDeserializer = null!;
    private TopicRoutingSerializer<Event> _topicSerializer = null!;
    private TypeRoutingSerializer<Event> _typeSerializer = null!;
    private IAsyncSerializerPreparationAdmission<Event> _topicSerializerAdmission = null!;
    private IAsyncSerializerPreparationAdmission<Event> _preparedTopicSerializer = null!;
    private SerializationContext _context;
    private SerializationContext _callerOwnedContext;
    private Header[] _headers = null!;
    private RecordHeaderRoutingLookup _headerLookup;

    private sealed class RoutingConfig : ManualConfig
    {
        public RoutingConfig()
        {
            AddColumn(
                StatisticColumn.OperationsPerSecond,
                StatisticColumn.P50,
                P99Column.Instance,
                StatisticColumn.Max);
        }
    }

    [GlobalSetup]
    public void Setup()
    {
        _context = new SerializationContext
        {
            Topic = "events",
            Component = SerializationComponent.Value
        };
        _callerOwnedContext = _context;
        _callerOwnedContext.Headers = Headers.Create("event-type", new byte[] { 1 });
        _topicDeserializer = new TopicRoutingDeserializer<Event>()
            .Register("events", _deserializer)
            .Freeze();
        _preparedTopicDeserializer = new TopicRoutingDeserializer<Event>()
            .Register("events", new PreparedEventDeserializer())
            .Freeze();
        _schemaIdDeserializer = new SchemaIdRoutingDeserializer<Event>()
            .Register(42, _deserializer)
            .Freeze();
        _preparedSchemaIdDeserializer = new SchemaIdRoutingDeserializer<Event>()
            .Register(42, new PreparedEventDeserializer())
            .Freeze();
        _headerDeserializer = new HeaderRoutingDeserializer<Event>(
            "event-type",
            _deserializer,
            new HeaderDeserializerRoute<Event>(new byte[] { 1 }, _deserializer));
        _headers = [new Header("event-type", new byte[] { 1 })];
        _topicHeaderDeserializer = new TopicRoutingDeserializer<Event>()
            .Register("events", _headerDeserializer)
            .Freeze();
        _schemaIdHeaderDeserializer = new SchemaIdRoutingDeserializer<Event>()
            .Register(42, _headerDeserializer)
            .Freeze();
        _decoratedHeaderDeserializer = RecordHeaderDeserializer.WrapIfNeeded(
            new RecordHeaderDeserializerDecorator(_headerDeserializer));
        RecordHeaderRoutingPlan headerPlan = RecordHeaderRoutingPlan.Create(_deserializer, _topicHeaderDeserializer)!;
        _headerLookup = new RecordHeaderRoutingLookup(
            headerPlan,
            _headers,
            _headers.Length,
            firstIndex: 1,
            secondIndex: 0,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
        _topicSerializer = new TopicRoutingSerializer<Event>()
            .Register("events", _serializer)
            .Freeze();
        _typeSerializer = new TypeRoutingSerializer<Event>()
            .Register(_serializer)
            .Freeze();
        _topicSerializerAdmission = _topicSerializer;
        _preparedTopicSerializer = new TopicRoutingSerializer<Event>()
            .Register("events", new PreparedEventSerializer())
            .Freeze();

        SerializeDirect();
        PrepareAndSerializeByTopic();
        PrepareAndSerializePreparedByTopic();
    }

    [Benchmark(Baseline = true)]
    public Event DeserializeDirect()
    {
        return _deserializer.Deserialize(s_data, _context);
    }

    [Benchmark]
    public Event DeserializeByTopic()
    {
        return _topicDeserializer.Deserialize(s_data, _context);
    }

    [Benchmark]
    public Event DeserializePreparedByTopic()
    {
        if (!_preparedTopicDeserializer.TryDeserialize(s_data, _context, out Event value))
        {
            throw new InvalidOperationException("Prepared route did not deserialize synchronously.");
        }

        return value;
    }

    [Benchmark]
    public Event DeserializeBySchemaId()
    {
        return _schemaIdDeserializer.Deserialize(s_framedData, _context);
    }

    [Benchmark]
    public Event DeserializePreparedBySchemaId()
    {
        if (!_preparedSchemaIdDeserializer.TryDeserialize(s_framedData, _context, out Event value))
        {
            throw new InvalidOperationException("Prepared route did not deserialize synchronously.");
        }

        return value;
    }

    [Benchmark]
    public Event DeserializeByHeader()
    {
        return _headerDeserializer.DeserializeWithHeaders(s_data, _context, _headers);
    }

    [Benchmark]
    public Event DeserializeByTopicThenHeader()
    {
        return RecordHeaderDeserializer.Deserialize(
            _topicHeaderDeserializer,
            s_data,
            _context,
            in _headerLookup);
    }

    [Benchmark]
    public Event DeserializeBySchemaIdThenHeader()
    {
        return RecordHeaderDeserializer.Deserialize(
            _schemaIdHeaderDeserializer,
            s_framedData,
            _context,
            in _headerLookup);
    }

    [Benchmark]
    public Event DeserializeByPublicHeaderDecorator()
    {
        return RecordHeaderDeserializer.Deserialize(
            _decoratedHeaderDeserializer,
            s_data,
            _context,
            in _headerLookup);
    }

    [Benchmark]
    public Event DeserializeCallerOwnedByTopicThenHeader()
    {
        return RecordHeaderDeserializer.DeserializeCallerOwned(
            _topicHeaderDeserializer,
            s_data,
            _callerOwnedContext);
    }

    [Benchmark]
    public Event DeserializeCallerOwnedBySchemaIdThenHeader()
    {
        return RecordHeaderDeserializer.DeserializeCallerOwned(
            _schemaIdHeaderDeserializer,
            s_framedData,
            _callerOwnedContext);
    }

    [Benchmark]
    public int SerializeDirect()
    {
        _buffer.Clear();
        _serializer.Serialize(s_payload, ref _buffer, _context);
        return _buffer.WrittenCount;
    }

    [Benchmark]
    public int SerializeByTopic()
    {
        _buffer.Clear();
        _topicSerializer.Serialize(s_payload, ref _buffer, _context);
        return _buffer.WrittenCount;
    }

    [Benchmark]
    public int SerializeByRuntimeType()
    {
        _buffer.Clear();
        _typeSerializer.Serialize(s_payload, ref _buffer, _context);
        return _buffer.WrittenCount;
    }

    // Mirrors the producer's per-message sequence: prepare (completed synchronously), then serialize.
    [Benchmark]
    public int PrepareAndSerializeByTopic()
    {
        return PrepareAndSerialize(_topicSerializerAdmission);
    }

    [Benchmark]
    public int PrepareAndSerializePreparedByTopic()
    {
        return PrepareAndSerialize(_preparedTopicSerializer);
    }

    private int PrepareAndSerialize(IAsyncSerializerPreparationAdmission<Event> serializer)
    {
        ValueTask<SerializerPreparationAdmission> preparation = serializer.PrepareForSerializationAsync(s_payload, _context);
        if (!preparation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Warm preparation did not complete synchronously.");
        }

        SerializerPreparationAdmission admission = preparation.Result;
        _buffer.Clear();
        if (admission.IsPrepared)
        {
            serializer.SerializePrepared(s_payload, ref _buffer, _context, in admission);
        }
        else
        {
            ((ISerializer<Event>)serializer).Serialize(s_payload, ref _buffer, _context);
        }

        return _buffer.WrittenCount;
    }

    public sealed class Event;

    internal sealed class EventDeserializer : IDeserializer<Event>
    {
        public Event Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return s_payload;
        }
    }

    private sealed class RecordHeaderDeserializerDecorator(IDeserializer<Event> inner) :
        IDeserializer<Event>,
        IRecordHeaderDeserializer
    {
        public bool ConsumesRecordHeaders => true;

        public Event Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return inner.Deserialize(data, context);
        }
    }

    private sealed class PreparedEventDeserializer :
        IDeserializer<Event>,
        IAsyncDeserializerPreparer<Event>,
        IAsyncDeserializerPreparationRequirement
    {
        public bool RequiresPreparation => true;

        public Event Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return s_payload;
        }

        public bool TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            out Event value)
        {
            value = s_payload;
            return true;
        }

        public ValueTask PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    // Returns a non-default admission, so the router takes the SerializePrepared path that a
    // Schema Registry serializer uses.
    private sealed class PreparedEventSerializer :
        ISerializer<Event>,
        IAsyncSerializerPreparationAdmission<Event>
    {
        private static readonly SerializerPreparationAdmission s_admission =
            new("events-value", schemaId: 1, schema: new object());

        public ValueTask PrepareAsync(
            Event value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            Event value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return new(s_admission);
        }

        public void SerializePrepared<TWriter>(
            Event value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            destination.GetSpan(1)[0] = (byte)admission.SchemaId;
            destination.Advance(1);
        }

        public void Serialize<TWriter>(Event value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            throw new InvalidOperationException("Prepared route serialized without its admission.");
        }
    }

    private sealed class EventSerializer : ISerializer<Event>
    {
        public void Serialize<TWriter>(Event value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            destination.GetSpan(1)[0] = 1;
            destination.Advance(1);
        }
    }

    private sealed class P99Column : IColumn
    {
        internal static readonly P99Column Instance = new();

        public string Id => nameof(P99Column);
        public string ColumnName => "P99 (ns)";
        public string Legend => "99th percentile of iteration time per operation in nanoseconds";
        public UnitType UnitType => UnitType.Time;
        public bool IsNumeric => true;
        public ColumnCategory Category => ColumnCategory.Statistics;
        public int PriorityInCategory => 0;
        public bool AlwaysShow => true;

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase)
        {
            return GetValue(summary, benchmarkCase, summary.Style);
        }

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
        {
            return summary[benchmarkCase]?.ResultStatistics?.Percentiles.Percentile(99)
                .ToString("N3", style.CultureInfo) ?? "NA";
        }

        public bool IsAvailable(Summary summary)
        {
            return true;
        }
        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase)
        {
            return false;
        }
    }
}

/// <summary>Verifies parsed header routing remains O(1) and allocation-free as headers grow.</summary>
[MemoryDiagnoser]
[ShortRunJob]
public class HeaderRoutingLookupBenchmarks
{
    private static readonly ReadOnlyMemory<byte> s_data = new byte[] { 1, 2, 3 };
    private readonly RoutingSerdeBenchmarks.EventDeserializer _deserializer = new();
    private HeaderRoutingDeserializer<RoutingSerdeBenchmarks.Event> _router = null!;
    private RecordHeaderRoutingLookup _matched;
    private RecordHeaderRoutingLookup _fallback;
    private RecordHeaderRoutingLookup _null;
    private RecordHeaderRoutingLookup _lateAttachedNested;
    private RecordHeaderRoutingLookup _recordBatchLateAttachedNested;
    private Header[] _matchedHeaders = null!;
    private LazyRecordList _lateAttachedRecords = null!;
    private RecordBatch _lateAttachedBatch = null!;
    private SerializationContext _context;

    [Params(1, 8, 64, 1_024)]
    public int HeaderCount
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _context = new SerializationContext
        {
            Topic = "events",
            Component = SerializationComponent.Value
        };
        _router = new HeaderRoutingDeserializer<RoutingSerdeBenchmarks.Event>(
            "event-type",
            _deserializer,
            new HeaderDeserializerRoute<RoutingSerdeBenchmarks.Event>(
                new byte[] { 1 },
                _deserializer));
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(_deserializer, _router)!;
        _matchedHeaders = CreateHeaders(new Header("event-type", new byte[] { 1 }));
        _matched = CreateLookup(plan, _matchedHeaders);
        _fallback = CreateLookup(plan, new Header("event-type", new byte[] { 2 }));
        _null = CreateLookup(plan, new Header("event-type", (byte[]?)null));

        IDeserializer<RoutingSerdeBenchmarks.Event> nested = _deserializer;
        for (int route = 4; route >= 1; route--)
        {
            nested = new HeaderRoutingDeserializer<RoutingSerdeBenchmarks.Event>(
                $"route-{route}",
                nested);
        }

        RecordHeaderRoutingPlan nestedPlan = RecordHeaderRoutingPlan.Create(_deserializer, nested)!;
        var nestedRecord = new Record
        {
            Headers = CreateHeaders(new Header("route-4", new byte[] { 1 })),
            HeaderCount = HeaderCount
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        nestedRecord.Write(ref writer);
        _lateAttachedRecords = LazyRecordList.Create(buffer.WrittenMemory, count: 1);
        _lateAttachedRecords.EnsureAllParsed();
        _lateAttachedRecords.ConfigureHeaderRouting(nestedPlan);
        _lateAttachedNested = _lateAttachedRecords[0].CreateHeaderRoutingLookup(nestedPlan);

        using var sourceBatch = new RecordBatch { Records = [nestedRecord] };
        var batchBuffer = new ArrayBufferWriter<byte>();
        sourceBatch.Write(batchBuffer);
        var reader = new KafkaProtocolReader(batchBuffer.WrittenMemory);
        _lateAttachedBatch = RecordBatch.Read(ref reader);
        _ = _lateAttachedBatch.Records[0];
        _lateAttachedBatch.ConfigureHeaderRouting(nestedPlan);
        _recordBatchLateAttachedNested =
            _lateAttachedBatch.Records[0].CreateHeaderRoutingLookup(nestedPlan);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _lateAttachedRecords.Dispose();
        _lateAttachedBatch.Dispose();
    }

    [Benchmark(Baseline = true)]
    public RoutingSerdeBenchmarks.Event LinearMatched()
    {
        return _router.DeserializeWithHeaders(s_data, _context, _matchedHeaders);
    }

    [Benchmark]
    public RoutingSerdeBenchmarks.Event Matched()
    {
        return Deserialize(in _matched);
    }

    [Benchmark]
    public RoutingSerdeBenchmarks.Event Fallback()
    {
        return Deserialize(in _fallback);
    }

    [Benchmark]
    public RoutingSerdeBenchmarks.Event Null()
    {
        return Deserialize(in _null);
    }

    [Benchmark]
    public bool LateAttachedNested()
    {
        return _lateAttachedNested.TryGetLast("route-4", out _);
    }

    [Benchmark]
    public bool RecordBatchLateAttachedNested()
    {
        return _recordBatchLateAttachedNested.TryGetLast("route-4", out _);
    }

    private RoutingSerdeBenchmarks.Event Deserialize(in RecordHeaderRoutingLookup lookup)
    {
        return RecordHeaderDeserializer.Deserialize(
            _router,
            s_data,
            _context,
            in lookup);
    }

    private RecordHeaderRoutingLookup CreateLookup(
        RecordHeaderRoutingPlan plan,
        Header routedHeader)
    {
        return CreateLookup(plan, CreateHeaders(routedHeader));
    }

    private static RecordHeaderRoutingLookup CreateLookup(
        RecordHeaderRoutingPlan plan,
        Header[] headers)
    {
        Record record = new Record
        {
            Headers = headers,
            HeaderCount = headers.Length
        }.IndexHeaders(plan);
        return record.CreateHeaderRoutingLookup(plan);
    }

    private Header[] CreateHeaders(Header routedHeader)
    {
        var headers = new Header[HeaderCount];
        for (int index = 0; index < headers.Length; index++)
        {
            headers[index] = new Header($"noise-{index}", Array.Empty<byte>());
        }

        headers[0] = routedHeader;
        return headers;
    }
}

/// <summary>Measures full record parsing with nested header-routing index construction.</summary>
[MemoryDiagnoser]
[ShortRunJob]
public class HeaderRoutingParseBenchmarks
{
    private readonly RoutingSerdeBenchmarks.EventDeserializer _deserializer = new();
    private byte[] _encodedRecord = null!;
    private RecordHeaderRoutingPlan _nestedPlan = null!;
    private RecordHeaderRoutingPlan? _prefixSchemaPlan;
    private SchemaRegistryClient _schemaRegistry = null!;

    [GlobalSetup]
    public void Setup()
    {
        IDeserializer<RoutingSerdeBenchmarks.Event> nested = _deserializer;
        for (int route = 4; route >= 1; route--)
        {
            nested = new HeaderRoutingDeserializer<RoutingSerdeBenchmarks.Event>(
                $"route-{route}",
                nested);
        }

        _nestedPlan = RecordHeaderRoutingPlan.Create(_deserializer, nested)!;
        _schemaRegistry = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://localhost:8081"
        });
        var prefixSchemaDeserializer = new JsonSchemaRegistryDeserializer<int>(
            _schemaRegistry,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });
        _prefixSchemaPlan = RecordHeaderRoutingPlan.Create<string, int>(
            null,
            prefixSchemaDeserializer);
        var record = new Record
        {
            Key = new byte[] { 1 },
            Value = new byte[] { 2 },
            Headers =
            [
                new Header("route-1", new byte[] { 1 }),
                new Header("route-2", new byte[] { 2 }),
                new Header("route-3", new byte[] { 3 }),
                new Header("route-4", new byte[] { 4 })
            ],
            HeaderCount = 4
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        record.Write(ref writer);
        _encodedRecord = buffer.WrittenSpan.ToArray();

        _ = Parse(headerRoutingPlan: null);
        _ = Parse(_nestedPlan);
        _ = Parse(_prefixSchemaPlan);
        _ = ParseThenAttachRouting();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _schemaRegistry.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int ParseWithoutRouting()
    {
        return Parse(headerRoutingPlan: null);
    }

    [Benchmark]
    public int ParseNestedRouting()
    {
        return Parse(_nestedPlan);
    }

    [Benchmark]
    public int ParsePrefixSchemaRouting()
    {
        return Parse(_prefixSchemaPlan);
    }

    [Benchmark]
    public int ParseThenAttachNestedRouting()
    {
        return ParseThenAttachRouting();
    }

    private int Parse(RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        var reader = new KafkaProtocolReader(_encodedRecord);
        var record = Record.Read(ref reader, headerRoutingPlan);
        int count = record.HeaderCount;
        ArrayPool<Header>.Shared.Return(record.Headers!, clearArray: true);
        return count;
    }

    private int ParseThenAttachRouting()
    {
        using var records = LazyRecordList.Create(_encodedRecord, count: 1);
        records.EnsureAllParsed();
        records.ConfigureHeaderRouting(_nestedPlan);
        return records.Count;
    }
}
