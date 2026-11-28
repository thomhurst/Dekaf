using System.Buffers;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Zero-allocation protocol benchmarks for Kafka wire protocol operations.
/// These benchmarks verify Dekaf's allocation-free design.
/// </summary>
/// <remarks>
/// The RecordBatch write benchmarks reuse a batch built in <c>[GlobalSetup]</c>
/// (<see cref="RecordBatch.Write"/> does not mutate the batch), and the read benchmarks
/// return the batch to its pool the way the consumer path does — so the Allocated column
/// measures the library, not the benchmark's own input construction.
/// </remarks>
[MemoryDiagnoser]
[ThroughputJob]
public class ProtocolBenchmarks
{
    private ArrayBufferWriter<byte> _buffer = null!;
    private byte[] _int32Data = null!;
    private byte[] _varIntData = null!;
    private byte[] _recordBatchBytes = null!;
    private byte[] _compressedRecordBatchBytes = null!;
    private byte[] _largeRecordBatchBytes = null!;
    private byte[] _largeRecordBatchWithHeadersBytes = null!;
    private byte[] _largeRecordsBytes = null!;
    private RecordBatch _writeBatch = null!;
    private string _testString = null!;
    private string _longString = null!;

    [GlobalSetup]
    public void Setup()
    {
        _buffer = new ArrayBufferWriter<byte>(65536);
        _testString = new string('a', 100);
        _longString = new string('a', 300);

        // Pre-create int32 data for reading
        var tempBuffer = new ArrayBufferWriter<byte>(4096);
        var writer = new KafkaProtocolWriter(tempBuffer);
        for (int i = 0; i < 1000; i++)
        {
            writer.WriteInt32(i);
        }

        _int32Data = tempBuffer.WrittenSpan.ToArray();

        // Pre-create varint data for reading
        tempBuffer.Clear();
        writer = new KafkaProtocolWriter(tempBuffer);
        for (int i = -500; i < 500; i++)
        {
            writer.WriteVarInt(i);
        }

        _varIntData = tempBuffer.WrittenSpan.ToArray();

        // Create a sample record batch
        tempBuffer.Clear();
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            MaxTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastOffsetDelta = 9,
            Records = Enumerable.Range(0, 10).Select(i => new Record
            {
                TimestampDelta = i,
                OffsetDelta = i,
                Key = System.Text.Encoding.UTF8.GetBytes($"key-{i}"),
                Value = System.Text.Encoding.UTF8.GetBytes($"value-{i}-{new string('x', 100)}")
            }).ToList()
        };
        batch.Write(tempBuffer);
        _recordBatchBytes = tempBuffer.WrittenSpan.ToArray();

        tempBuffer.Clear();
        batch.Write(tempBuffer, CompressionType.Gzip);
        _compressedRecordBatchBytes = tempBuffer.WrittenSpan.ToArray();

        // Consumer-shaped batches: 1000 records of 1 KB so per-record parse cost dominates
        // the fixed batch-header cost, with and without headers.
        _largeRecordBatchBytes = WriteBatch(tempBuffer, CreateThousandRecordBatch(headers: null));
        _largeRecordBatchWithHeadersBytes = WriteBatch(tempBuffer, CreateThousandRecordBatch(
        [
            new Header("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray()),
            new Header("content-type", "application/json"u8.ToArray())
        ]));

        // The same 1000 records without the batch envelope, for the direct Record.Read rows.
        _largeRecordsBytes = WriteRecords(tempBuffer, CreateThousandRecordBatch(headers: null).Records);

        _writeBatch = CreateTenRecordBatch();
    }

    private static byte[] WriteBatch(ArrayBufferWriter<byte> buffer, RecordBatch batch)
    {
        buffer.Clear();
        batch.Write(buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteRecords(ArrayBufferWriter<byte> buffer, IReadOnlyList<Record> records)
    {
        buffer.Clear();
        var writer = new KafkaProtocolWriter(buffer);
        for (int i = 0; i < records.Count; i++)
        {
            records[i].Write(ref writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static RecordBatch CreateThousandRecordBatch(Header[]? headers)
    {
        byte[] value = new byte[1024];
        Random.Shared.NextBytes(value);
        return new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            MaxTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastOffsetDelta = 999,
            Records = Enumerable.Range(0, 1000).Select(i => new Record
            {
                TimestampDelta = i,
                OffsetDelta = i,
                Key = System.Text.Encoding.UTF8.GetBytes($"key-{i}"),
                Value = value,
                Headers = headers,
                HeaderCount = headers?.Length ?? 0
            }).ToList()
        };
    }

    // No [IterationSetup]: its presence would force single-invocation iterations
    // (cold single-shot Tier-0 samples, meaningless statistics for microsecond ops).
    // Each write benchmark clears _buffer itself; read benchmarks don't use it.

    // ===== Write Operations =====

    [Benchmark(Description = "Write 1000 Int32s")]
    public void WriteInt32_Thousand()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = 0; i < 1000; i++)
        {
            writer.WriteInt32(i);
        }
    }

    [Benchmark(Description = "Write 100 Strings (100 chars)")]
    public void WriteString_Hundred()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = 0; i < 100; i++)
        {
            writer.WriteString(_testString);
        }
    }

    [Benchmark(Description = "Write 100 Strings (300 chars)")]
    public void WriteString_Long()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = 0; i < 100; i++)
        {
            writer.WriteString(_longString);
        }
    }

    [Benchmark(Description = "Write 100 String spans (300 chars)")]
    public void WriteStringSpan_Long()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        ReadOnlySpan<char> value = _longString.AsSpan();
        for (int i = 0; i < 100; i++)
        {
            writer.WriteString(value);
        }
    }

    [Benchmark(Description = "Write 100 CompactStrings")]
    public void WriteCompactString_Hundred()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = 0; i < 100; i++)
        {
            writer.WriteCompactString(_testString);
        }
    }

    [Benchmark(Description = "Write 100 CompactStrings (300 chars)")]
    public void WriteCompactString_Long()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = 0; i < 100; i++)
        {
            writer.WriteCompactString(_longString);
        }
    }

    [Benchmark(Description = "Write 100 CompactString spans (300 chars)")]
    public void WriteCompactStringSpan_Long()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        ReadOnlySpan<char> value = _longString.AsSpan();
        for (int i = 0; i < 100; i++)
        {
            writer.WriteCompactString(value);
        }
    }

    [Benchmark(Description = "Write 1000 VarInts")]
    public void WriteVarInt_Thousand()
    {
        _buffer.Clear();
        var writer = new KafkaProtocolWriter(_buffer);
        for (int i = -500; i < 500; i++)
        {
            writer.WriteVarInt(i);
        }
    }

    // ===== Read Operations =====

    [Benchmark(Description = "Read 1000 Int32s")]
    public int ReadInt32_Thousand()
    {
        var reader = new KafkaProtocolReader(_int32Data);
        int sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            sum += reader.ReadInt32();
        }

        return sum;
    }

    [Benchmark(Description = "Read 1000 VarInts")]
    public int ReadVarInt_Thousand()
    {
        var reader = new KafkaProtocolReader(_varIntData);
        int sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            sum += reader.ReadVarInt();
        }

        return sum;
    }

    // ===== RecordBatch Operations =====

    [Benchmark(Description = "Write RecordBatch (10 records)")]
    public void WriteRecordBatch()
    {
        _buffer.Clear();
        _writeBatch.Write(_buffer);
    }

    [Benchmark(Description = "Write RecordBatch pre-serialized (10 records)")]
    public void WriteRecordBatchPreSerialized()
    {
        _buffer.Clear();
        _writeBatch.PreCompress(CompressionType.None, null);
        _writeBatch.Write(_buffer);
        _writeBatch.ReturnPreCompressedBuffer();
    }

    private static RecordBatch CreateTenRecordBatch()
    {
        return new()
        {
            BaseOffset = 0,
            BaseTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            MaxTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastOffsetDelta = 9,
            Records = Enumerable.Range(0, 10).Select(i => new Record
            {
                TimestampDelta = i,
                OffsetDelta = i,
                Key = System.Text.Encoding.UTF8.GetBytes($"key-{i}"),
                Value = System.Text.Encoding.UTF8.GetBytes($"value-{i}")
            }).ToList()
        };
    }

    [Benchmark(Description = "Read RecordBatch (10 records)")]
    public long ReadRecordBatch()
    {
        var reader = new KafkaProtocolReader(_recordBatchBytes);
        var batch = RecordBatch.Read(ref reader);
        long baseOffset = batch.BaseOffset;
        batch.DisposeAndReturnUnownedConsumerBatch();
        return baseOffset;
    }

    [Benchmark(Description = "Read Gzip RecordBatch (10 records)")]
    public long ReadCompressedRecordBatch()
    {
        var reader = new KafkaProtocolReader(_compressedRecordBatchBytes);
        var batch = RecordBatch.Read(ref reader);
        long baseOffset = batch.BaseOffset;
        batch.DisposeAndReturnUnownedConsumerBatch();
        return baseOffset;
    }

    [Benchmark(Description = "Read + Iterate RecordBatch (10 records)")]
    public int ReadAndIterateRecordBatch()
    {
        return ReadAndIterate(_recordBatchBytes);
    }

    [Benchmark(Description = "Read + Iterate RecordBatch (1000 records, 1 KB)")]
    public int ReadAndIterateLargeRecordBatch()
    {
        return ReadAndIterate(_largeRecordBatchBytes);
    }

    [Benchmark(Description = "Read + Iterate RecordBatch (1000 records, 1 KB, 2 headers)")]
    public int ReadAndIterateLargeRecordBatchWithHeaders()
    {
        return ReadAndIterate(_largeRecordBatchWithHeadersBytes);
    }

    /// <summary>
    /// Direct <see cref="Record.Read(ref KafkaProtocolReader)"/> over a memory-backed reader:
    /// key and value are zero-copy slices of the buffer.
    /// </summary>
    [Benchmark(Description = "Read Records, memory-backed reader (1000 records, 1 KB)")]
    public int ReadRecordsFromMemoryReader()
    {
        var reader = new KafkaProtocolReader(_largeRecordsBytes);
        return ReadRecords(ref reader);
    }

    /// <summary>
    /// Same records over a span-backed reader, which cannot hand out memory slices: expected
    /// cost is one body copy per record, never one array per field.
    /// </summary>
    [Benchmark(Description = "Read Records, span-backed reader (1000 records, 1 KB)")]
    public int ReadRecordsFromSpanReader()
    {
        var reader = new KafkaProtocolReader(_largeRecordsBytes.AsSpan());
        return ReadRecords(ref reader);
    }

    private static int ReadRecords(ref KafkaProtocolReader reader)
    {
        int sum = 0;
        while (!reader.End)
        {
            sum += Record.Read(ref reader).OffsetDelta;
        }

        return sum;
    }

    private static int ReadAndIterate(byte[] batchBytes)
    {
        var reader = new KafkaProtocolReader(batchBytes);
        var batch = RecordBatch.Read(ref reader);
        int sum = 0;
        for (int i = 0; i < batch.Records.Count; i++)
        {
            sum += batch.Records[i].OffsetDelta;
        }

        batch.DisposeAndReturnUnownedConsumerBatch();
        return sum;
    }
}
