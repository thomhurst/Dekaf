using System.Buffers;
using System.Runtime.Intrinsics.X86;
using BenchmarkDotNet.Attributes;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Benchmarks CRC32C implementations across representative record-batch payload sizes.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class Crc32CBenchmarks
{
    private byte[] _data = null!;

    [Params(128, 512, 1024, 1536, 4096, 16384, 65536, 262_144, 524_288, 1_048_576)]
    public int Size
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _data = new byte[Size];
        for (int i = 0; i < _data.Length; i++)
        {
            _data[i] = (byte)((i * 251) + (Size * 17));
        }
    }

    [Benchmark(Baseline = true, Description = "CRC32C auto")]
    public uint Auto()
    {
        return Crc32C.Compute(_data);
    }

    [Benchmark(Description = "CRC32C x86 scalar")]
    public uint X86Scalar()
    {
        return Sse42.IsSupported ? Crc32C.ComputeHardwareX86Scalar(_data) : 0;
    }

    [Benchmark(Description = "CRC32C x86 optimized")]
    public uint X86Optimized()
    {
        return Sse42.X64.IsSupported ? Crc32C.ComputeHardwareX86Optimized(_data) : 0;
    }

    [Benchmark(Description = "CRC32C software")]
    public uint Software()
    {
        return Crc32C.ComputeSoftware(_data);
    }
}

/// <summary>
/// Benchmarks the CRC combination used to join a record-batch header checksum with its
/// precomputed encoded-record checksum.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class Crc32CCombineBenchmarks
{
    [Params(40, 512, 4_096, 65_536, 850_000, 1_048_576)]
    public int SuffixSize
    {
        get; set;
    }

    [Benchmark]
    public uint Combine()
    {
        return Crc32C.Combine(0xA1B2C3D4u, 0x10203040u, SuffixSize);
    }
}

/// <summary>
/// Benchmarks reading a record batch with CRC validation on, as the consumer does by default,
/// across batch sizes from one record to about 1 MB.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class RecordBatchCrcValidationBenchmarks
{
    private byte[] _batchBytes = null!;

    [Params(1, 16, 1_000)]
    public int RecordCount
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        byte[] value = new byte[1024];
        new Random(4923).NextBytes(value);
        var records = new List<Record>(RecordCount);
        for (int i = 0; i < RecordCount; i++)
        {
            records.Add(new Record
            {
                TimestampDelta = i,
                OffsetDelta = i,
                Key = System.Text.Encoding.UTF8.GetBytes($"key-{i}"),
                Value = value
            });
        }

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1_700_000_000_000,
            MaxTimestamp = 1_700_000_000_000 + RecordCount,
            LastOffsetDelta = RecordCount - 1,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        _batchBytes = buffer.WrittenSpan.ToArray();
    }

    [Benchmark(Description = "Read RecordBatch with CRC check")]
    public long ReadWithCrcCheck()
    {
        var reader = new KafkaProtocolReader(_batchBytes);
        var batch = RecordBatch.Read(ref reader, codecs: null, availableBytes: int.MaxValue, checkCrcs: true);
        long baseOffset = batch.BaseOffset;
        batch.DisposeAndReturnUnownedConsumerBatch();
        return baseOffset;
    }
}
