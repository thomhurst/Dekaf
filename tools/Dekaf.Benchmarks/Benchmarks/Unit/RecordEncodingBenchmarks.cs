using System.Buffers;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Per-record encoding costs on the produce path: sizing and encoding a record into an
/// exact-sized span (the accumulator append), writing a record through
/// <see cref="KafkaProtocolWriter"/> (the batch serializer), writing a pre-encoded batch's
/// header, and the short UTF-8 string writes of protocol fields, header keys and the
/// built-in string serializer. Every case reports nanoseconds per record or per string, except
/// the <c>RecordBatch.Write</c> case, which reports per 100-record batch because the batch header
/// is a per-batch cost.
/// </summary>
[MemoryDiagnoser]
[ThroughputJob]
public class RecordEncodingBenchmarks
{
    private const int Count = 100;

    private static readonly ISerde<string> s_stringSerde = Serializers.String;

    private readonly byte[] _key = "order-000042"u8.ToArray();
    private readonly byte[] _value = new byte[100];
    private readonly Header[] _headers =
    [
        new Header("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray()),
        new Header("content-type", "application/json"u8.ToArray())
    ];

    private Record[] _records = null!;
    private Record[] _recordsWithHeaders = null!;
    private byte[] _encodeDestination = null!;
    private ArrayBufferWriter<byte> _output = null!;
    private RecordBatch _preEncodedBatch = null!;
    private string[] _shortStrings = null!;

    [GlobalSetup]
    public void Setup()
    {
        _records = CreateRecords(headers: null);
        _recordsWithHeaders = CreateRecords(_headers);
        _encodeDestination = new byte[4096];
        _output = new ArrayBufferWriter<byte>(256 * 1024);
        _shortStrings = new string[Count];
        for (int i = 0; i < Count; i++)
        {
            _shortStrings[i] = $"orders-topic-partition-{i:D3}";
        }

        _preEncodedBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1_700_000_000_000,
            MaxTimestamp = 1_700_000_000_099,
            LastOffsetDelta = Count - 1,
            Records = CreateRecords(headers: null)
        };
        _preEncodedBatch.PreCompress(CompressionType.None, codecs: null);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _preEncodedBatch.ReturnPreCompressedBuffer();
    }

    [Benchmark(Description = "Size + Encode record (100 B value)", OperationsPerInvoke = Count)]
    public int EncodeRecords()
    {
        return EncodeAll(_records);
    }

    [Benchmark(Description = "Size + Encode record (100 B value, 2 headers)", OperationsPerInvoke = Count)]
    public int EncodeRecordsWithHeaders()
    {
        return EncodeAll(_recordsWithHeaders);
    }

    [Benchmark(Description = "Record.Write (100 B value)", OperationsPerInvoke = Count)]
    public int WriteRecords()
    {
        return WriteAll(_records);
    }

    [Benchmark(Description = "Record.Write (100 B value, 2 headers)", OperationsPerInvoke = Count)]
    public int WriteRecordsWithHeaders()
    {
        return WriteAll(_recordsWithHeaders);
    }

    [Benchmark(Description = "RecordBatch.Write pre-encoded (100 records)")]
    public int WritePreEncodedBatch()
    {
        _output.ResetWrittenCount();
        return _preEncodedBatch.Write(_output);
    }

    [Benchmark(Description = "WriteCompactString (27 ASCII chars)", OperationsPerInvoke = Count)]
    public int WriteCompactStrings()
    {
        _output.ResetWrittenCount();
        var writer = new KafkaProtocolWriter(_output);
        string[] strings = _shortStrings;
        for (int i = 0; i < strings.Length; i++)
        {
            writer.WriteCompactString(strings[i]);
        }

        return writer.BytesWritten;
    }

    [Benchmark(Description = "WriteString (27 ASCII chars)", OperationsPerInvoke = Count)]
    public int WriteStrings()
    {
        _output.ResetWrittenCount();
        var writer = new KafkaProtocolWriter(_output);
        string[] strings = _shortStrings;
        for (int i = 0; i < strings.Length; i++)
        {
            writer.WriteString(strings[i]);
        }

        return writer.BytesWritten;
    }

    [Benchmark(Description = "StringSerde.Serialize (27 ASCII chars)", OperationsPerInvoke = Count)]
    public int SerializeStrings()
    {
        _output.ResetWrittenCount();
        ArrayBufferWriter<byte> output = _output;
        string[] strings = _shortStrings;
        var context = default(SerializationContext);
        for (int i = 0; i < strings.Length; i++)
        {
            s_stringSerde.Serialize(strings[i], ref output, context);
        }

        return output.WrittenCount;
    }

    private int EncodeAll(Record[] records)
    {
        Span<byte> destination = _encodeDestination;
        int total = 0;
        for (int i = 0; i < records.Length; i++)
        {
            ref readonly Record record = ref records[i];
            int headerCount = record.EffectiveHeaderCount;
            int headersSize = record.Headers is null ? 0 : Record.CalculateHeadersSize(record.Headers.AsSpan(0, headerCount));
            int bodySize = Record.ComputeBodySize(
                record.TimestampDelta,
                record.OffsetDelta,
                record.IsKeyNull,
                record.Key.Length,
                record.IsValueNull,
                record.Value.Length,
                headerCount,
                headersSize);
            int encodedSize = Record.VarIntSize(bodySize) + bodySize;
            Record.Encode(
                destination[..encodedSize],
                bodySize,
                record.TimestampDelta,
                record.OffsetDelta,
                record.Key.Span,
                record.IsKeyNull,
                record.Value.Span,
                record.IsValueNull,
                record.Headers,
                headerCount);
            total += encodedSize;
        }

        return total;
    }

    private int WriteAll(Record[] records)
    {
        _output.ResetWrittenCount();
        var writer = new KafkaProtocolWriter(_output);
        for (int i = 0; i < records.Length; i++)
        {
            records[i].Write(ref writer);
        }

        return writer.BytesWritten;
    }

    private Record[] CreateRecords(Header[]? headers)
    {
        var records = new Record[Count];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new Record
            {
                TimestampDelta = i,
                OffsetDelta = i,
                Key = _key,
                Value = _value,
                Headers = headers,
                HeaderCount = headers?.Length ?? 0
            };
        }

        return records;
    }
}
