using System.Runtime.Intrinsics.X86;
using BenchmarkDotNet.Attributes;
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
        for (var i = 0; i < _data.Length; i++)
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
