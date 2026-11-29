using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser(displayGenColumns: false)]
[ShortRunJob]
[Config(typeof(FramingConfig))]
public class SchemaIdentityFramingBenchmarks
{
    private static readonly Guid s_schemaGuid = Guid.Parse("89791762-2336-4186-9674-299b90a802e2");

    private readonly byte[] _idPrefix = [0, 0, 0, 0, 42, 7, 8];
    private byte[] _guidFrame = null!;
    private Header _identityHeader;
    private RecordHeaderRoutingLookup _routingLookup;
    private readonly Headers _ordinaryHeaders = new(1);
    private Headers _callerOwnedHeaders = null!;
    private Headers _callerOwnedAvroHeaders = null!;
    private Headers _restoredHeaders = null!;
    private Headers _truncatedHeaders = null!;

    [GlobalSetup]
    public void Setup()
    {
        _guidFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid);
        _identityHeader = new Header(SchemaIdentityHeaderNames.Value, _guidFrame);

        var multiHeaders = new Header[33];
        var noiseHeaders = new Header[32];
        for (int index = 0; index < 32; index++)
        {
            var noiseHeader = new Header($"noise-{index}", ReadOnlyMemory<byte>.Empty);
            multiHeaders[index] = noiseHeader;
            noiseHeaders[index] = noiseHeader;
        }

        multiHeaders[32] = new Header(
            SchemaIdentityHeaderNames.Value,
            [.. _guidFrame, 0]);
        _callerOwnedHeaders = new Headers(multiHeaders);
        var avroHeaders = new Header[33];
        avroHeaders[0] = _identityHeader;
        noiseHeaders.CopyTo(avroHeaders, 1);
        _callerOwnedAvroHeaders = new Headers(avroHeaders);
        _restoredHeaders = new Headers(noiseHeaders);
        _truncatedHeaders = new Headers(noiseHeaders);

        RecordHeaderRoutingPlan routingPlan = RecordHeaderRoutingPlan.Create<byte, byte>(
            null,
            IdentityRoutingDeserializer.Instance)!;
        _routingLookup = new RecordHeaderRoutingLookup(
            routingPlan,
            multiHeaders,
            multiHeaders.Length,
            firstIndex: 0,
            secondIndex: 33,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
    }

    [Benchmark(Baseline = true)]
    public SchemaIdentity ExistingValidatedInlinePrefixRead()
    {
        Span<byte> span = _idPrefix.AsSpan();
        if (span.Length < SchemaIdentityFraming.SchemaIdFrameSize)
        {
            throw new InvalidOperationException("Message too short to contain Schema Registry wire format");
        }

        if (span[0] != SchemaIdentityFraming.SchemaIdMagicByte)
        {
            throw new InvalidOperationException("Unknown Schema Registry magic byte");
        }

        return new SchemaIdentity(BinaryPrimitives.ReadInt32BigEndian(span[1..]));
    }

    [Benchmark]
    public SchemaIdentity SharedPrefixRead()
    {
        return SchemaIdentityFraming.ReadPrefix(_idPrefix, out _);
    }

    [Benchmark]
    public SchemaIdentity SelectedHeaderRead()
    {
        return SchemaIdentityFraming.ReadHeader(
            in _identityHeader,
            out _);
    }

    [Benchmark]
    public SchemaIdentity DualSelectedHeaderRead()
    {
        return SchemaIdentityFraming.Read(
            _idPrefix,
            _identityHeader,
            SchemaIdDeserializerStrategy.Dual,
            out _,
            out _);
    }

    [Benchmark]
    public SchemaIdentity RoutedProtobufHeaderReadWith32NoiseHeaders()
    {
        if (!_routingLookup.TryGetLast(SchemaIdentityHeaderNames.Value, out Header identityHeader))
        {
            throw new InvalidOperationException("The routed schema identity header was not found.");
        }

        SchemaIdentity identity = SchemaIdentityFraming.ReadHeader(in identityHeader, out ReadOnlyMemory<byte> messageIndexes);
        if (messageIndexes.Length != 1 || messageIndexes.Span[0] != 0)
        {
            throw new InvalidDataException("The Protobuf message-index vector is invalid.");
        }

        return identity;
    }

    [Benchmark]
    public SchemaIdentity CallerOwnedProtobufHeaderReadWith32NoiseHeaders()
    {
        if (!_callerOwnedHeaders.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header identityHeader))
        {
            throw new InvalidOperationException("The caller-owned schema identity header was not found.");
        }

        SchemaIdentity identity = SchemaIdentityFraming.ReadHeader(in identityHeader, out ReadOnlyMemory<byte> messageIndexes);
        if (messageIndexes.Length != 1 || messageIndexes.Span[0] != 0)
        {
            throw new InvalidDataException("The Protobuf message-index vector is invalid.");
        }

        return identity;
    }

    [Benchmark]
    public SchemaIdentity CallerOwnedAvroLinearScanWith32TrailingHeaders()
    {
        string headerName = SchemaIdentityHeaderNames.Value;
        for (int index = _callerOwnedAvroHeaders.Count - 1; index >= 0; index--)
        {
            Header header = _callerOwnedAvroHeaders[index];
            if (string.Equals(header.Key, headerName, StringComparison.Ordinal))
            {
                return SchemaIdentityFraming.ReadHeader(in header, out _);
            }
        }

        throw new InvalidOperationException("The caller-owned schema identity header was not found.");
    }

    [Benchmark]
    public SchemaIdentity CallerOwnedAvroIndexedReadWith32TrailingHeaders()
    {
        if (!_callerOwnedAvroHeaders.TryGetLastSchemaIdentity(
                SerializationComponent.Value,
                out Header identityHeader))
        {
            throw new InvalidOperationException("The caller-owned schema identity header was not found.");
        }

        return SchemaIdentityFraming.ReadHeader(in identityHeader, out _);
    }

    [Benchmark]
    public Header CreateHeader()
    {
        return SchemaIdentityFraming.CreateSchemaGuidHeader(
            SerializationComponent.Value,
            _guidFrame);
    }

    [Benchmark]
    public int AddAndClearOrdinaryHeader()
    {
        _ordinaryHeaders.Clear();
        _ordinaryHeaders.Add(new Header("ordinary", _guidFrame));
        return _ordinaryHeaders.Count;
    }

    [Benchmark]
    public int AddAndRestoreIdentityHeaderWith32NoiseHeaders()
    {
        Headers.Checkpoint checkpoint = _restoredHeaders.CaptureCheckpoint();
        _restoredHeaders.Add(_identityHeader);
        _restoredHeaders.Restore(in checkpoint);
        return _restoredHeaders.Count;
    }

    [Benchmark]
    public int AddAndTruncateIdentityHeaderWith32NoiseHeaders()
    {
        int count = _truncatedHeaders.CountWithoutDeferredTraceContext;
        _truncatedHeaders.Add(_identityHeader);
        _truncatedHeaders.Truncate(count);
        return _truncatedHeaders.Count;
    }

    private sealed class IdentityRoutingDeserializer : IDeserializer<byte>, IRecordHeaderRoutingProvider
    {
        internal static readonly IdentityRoutingDeserializer Instance = new();

        public byte Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return 0;
        }

        public void CollectHeaderNames(List<string> names)
        {
            names.Add(SchemaIdentityHeaderNames.Key);
            names.Add(SchemaIdentityHeaderNames.Value);
        }
    }

    private sealed class FramingConfig : ManualConfig
    {
        public FramingConfig()
        {
            AddColumn(
                StatisticColumn.OperationsPerSecond,
                StatisticColumn.P50,
                P99Column.Instance,
                StatisticColumn.Max);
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
