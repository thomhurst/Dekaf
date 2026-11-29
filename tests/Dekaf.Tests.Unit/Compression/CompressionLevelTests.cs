using System.Buffers;
using System.IO.Compression;
using System.Text;
using Dekaf.Compression;
using Dekaf.Compression.Brotli;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Zstd;
using Dekaf.Protocol.Records;
using K4os.Compression.LZ4;

namespace Dekaf.Tests.Unit.Compression;

/// <summary>
/// Tests for per-codec compression level configuration.
/// </summary>
public sealed class CompressionLevelTests
{
    private static readonly byte[] s_testData =
        Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Kafka compression level test message. ", 500)));

    #region Gzip Compression Level Tests

    [Test]
    public async Task GzipCompressionCodec_IntLevel0_RoundTripPreservesData()
    {
        var codec = new GzipCompressionCodec(compressionLevel: 0);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task GzipCompressionCodec_IntLevel5_RoundTripPreservesData()
    {
        var codec = new GzipCompressionCodec(compressionLevel: 5);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task GzipCompressionCodec_IntLevel9_RoundTripPreservesData()
    {
        var codec = new GzipCompressionCodec(compressionLevel: 9);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task GzipCompressionCodec_IntLevel9_ProducesSmallerOutputThanLevel0()
    {
        var codec0 = new GzipCompressionCodec(compressionLevel: 0);
        var codec9 = new GzipCompressionCodec(compressionLevel: 9);

        byte[] compressed0 = Compress(codec0, s_testData);
        byte[] compressed9 = Compress(codec9, s_testData);

        await Assert.That(compressed9.Length).IsLessThan(compressed0.Length);
    }

    [Test]
    public async Task GzipCompressionCodec_IntLevelNegative_ThrowsArgumentOutOfRange()
    {
        Func<GzipCompressionCodec> act = () => new GzipCompressionCodec(compressionLevel: -1);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GzipCompressionCodec_IntLevel10_ThrowsArgumentOutOfRange()
    {
        Func<GzipCompressionCodec> act = () => new GzipCompressionCodec(compressionLevel: 10);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GzipCompressionCodec_DefaultConstructor_UsesDefaultLevel()
    {
        var codec = new GzipCompressionCodec();
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task GzipCompressionCodec_EnumCompressionLevel_StillWorks()
    {
        var codec = new GzipCompressionCodec(CompressionLevel.SmallestSize);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    #endregion

    #region Zstd Compression Level Tests

    [Test]
    public async Task ZstdCompressionCodec_Level1_RoundTripPreservesData()
    {
        var codec = new ZstdCompressionCodec(compressionLevel: 1);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task ZstdCompressionCodec_Level10_RoundTripPreservesData()
    {
        var codec = new ZstdCompressionCodec(compressionLevel: 10);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task ZstdCompressionCodec_Level22_RoundTripPreservesData()
    {
        var codec = new ZstdCompressionCodec(compressionLevel: 22);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task ZstdCompressionCodec_HighLevel_ProducesSmallerOutput()
    {
        var codecLow = new ZstdCompressionCodec(compressionLevel: 1);
        var codecHigh = new ZstdCompressionCodec(compressionLevel: 19);

        byte[] compressedLow = Compress(codecLow, s_testData);
        byte[] compressedHigh = Compress(codecHigh, s_testData);

        await Assert.That(compressedHigh.Length).IsLessThanOrEqualTo(compressedLow.Length);
    }

    [Test]
    public async Task ZstdCompressionCodec_Level0_ThrowsArgumentOutOfRange()
    {
        Func<ZstdCompressionCodec> act = () => new ZstdCompressionCodec(compressionLevel: 0);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ZstdCompressionCodec_Level23_ThrowsArgumentOutOfRange()
    {
        Func<ZstdCompressionCodec> act = () => new ZstdCompressionCodec(compressionLevel: 23);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ZstdCompressionCodec_DefaultConstructor_UsesLevel3()
    {
        var codec = new ZstdCompressionCodec();
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    #endregion

    #region LZ4 Compression Level Tests

    [Test]
    public async Task Lz4CompressionCodec_LevelFast_RoundTripPreservesData()
    {
        var codec = new Lz4CompressionCodec(LZ4Level.L00_FAST);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task Lz4CompressionCodec_LevelMax_RoundTripPreservesData()
    {
        var codec = new Lz4CompressionCodec(LZ4Level.L12_MAX);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task Lz4CompressionCodec_HighLevel_ProducesSmallerOutput()
    {
        var codecFast = new Lz4CompressionCodec(LZ4Level.L00_FAST);
        var codecMax = new Lz4CompressionCodec(LZ4Level.L12_MAX);

        byte[] compressedFast = Compress(codecFast, s_testData);
        byte[] compressedMax = Compress(codecMax, s_testData);

        await Assert.That(compressedMax.Length).IsLessThanOrEqualTo(compressedFast.Length);
    }

    [Test]
    public async Task Lz4CompressionCodec_DefaultConstructor_UsesDefaultLevel()
    {
        var codec = new Lz4CompressionCodec();
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    #endregion

    #region Brotli Compression Level Tests

    [Test]
    public async Task BrotliCompressionCodec_NoCompression_RoundTripPreservesData()
    {
        var codec = new BrotliCompressionCodec(CompressionLevel.NoCompression);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task BrotliCompressionCodec_Optimal_RoundTripPreservesData()
    {
        var codec = new BrotliCompressionCodec(CompressionLevel.Optimal);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task BrotliCompressionCodec_SmallestSize_RoundTripPreservesData()
    {
        var codec = new BrotliCompressionCodec(CompressionLevel.SmallestSize);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task BrotliCompressionCodec_HighLevel_ProducesSmallerOutput()
    {
        var codecLow = new BrotliCompressionCodec(CompressionLevel.NoCompression);
        var codecHigh = new BrotliCompressionCodec(CompressionLevel.SmallestSize);

        byte[] compressedLow = Compress(codecLow, s_testData);
        byte[] compressedHigh = Compress(codecHigh, s_testData);

        await Assert.That(compressedHigh.Length).IsLessThanOrEqualTo(compressedLow.Length);
    }

    [Test]
    public async Task BrotliCompressionCodec_DefaultConstructor_UsesDefaultLevel()
    {
        var codec = new BrotliCompressionCodec();
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task BrotliCompressionCodec_EnumCompressionLevel_Fastest()
    {
        var codec = new BrotliCompressionCodec(CompressionLevel.Fastest);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    #endregion

    #region Registry Extension Method Tests

    [Test]
    public async Task AddLz4_WithIntLevel0_RegistersWorkingCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddLz4(compressionLevel: (int?)0);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddLz4_WithIntLevel12_RegistersWorkingCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddLz4(compressionLevel: (int?)12);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddLz4_WithIntLevel13_ThrowsArgumentOutOfRange()
    {
        var registry = new CompressionCodecRegistry();
        Func<CompressionCodecRegistry> act = () => registry.AddLz4(compressionLevel: (int?)13);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddLz4_WithIntLevelNegative_ThrowsArgumentOutOfRange()
    {
        var registry = new CompressionCodecRegistry();
        Func<CompressionCodecRegistry> act = () => registry.AddLz4(compressionLevel: (int?)-1);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddLz4_WithNullLevel_UsesRegistryDefault()
    {
        var registry = new CompressionCodecRegistry();
        registry.DefaultCompressionLevel = 5;
        registry.AddLz4(compressionLevel: null);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddLz4_WithNullLevelAndNoDefault_UsesCodecDefault()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddLz4(compressionLevel: null);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddZstdWithLevel_WithLevel10_RegistersWorkingCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddZstdWithLevel(compressionLevel: 10);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Zstd);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddZstdWithLevel_WithLevel0_ThrowsArgumentOutOfRange()
    {
        var registry = new CompressionCodecRegistry();
        Func<CompressionCodecRegistry> act = () => registry.AddZstdWithLevel(compressionLevel: 0);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddZstdWithLevel_WithLevel23_ThrowsArgumentOutOfRange()
    {
        var registry = new CompressionCodecRegistry();
        Func<CompressionCodecRegistry> act = () => registry.AddZstdWithLevel(compressionLevel: 23);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddZstdWithLevel_WithNullLevel_UsesRegistryDefault()
    {
        var registry = new CompressionCodecRegistry();
        registry.DefaultCompressionLevel = 5;
        registry.AddZstdWithLevel(compressionLevel: null);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Zstd);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddZstdWithLevel_WithNullLevelAndNoDefault_UsesCodecDefault()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddZstdWithLevel();

        ICompressionCodec codec = registry.GetCodec(CompressionType.Zstd);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddBrotli_WithSmallestSize_RegistersWorkingCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddBrotli(compressionLevel: CompressionLevel.SmallestSize);

        ICompressionCodec codec = registry.GetCodec(CompressionType.Brotli);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task AddBrotli_WithDefaultLevel_RegistersWorkingCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddBrotli();

        ICompressionCodec codec = registry.GetCodec(CompressionType.Brotli);
        byte[] result = CompressAndDecompress(codec);
        await Assert.That(result).IsEquivalentTo(s_testData);
    }

    #endregion

    #region DefaultCompressionLevel Property Tests

    [Test]
    public async Task Registry_DefaultCompressionLevel_IsNullByDefault()
    {
        var registry = new CompressionCodecRegistry();
        await Assert.That(registry.DefaultCompressionLevel).IsNull();
    }

    [Test]
    public async Task Registry_DefaultCompressionLevel_CanBeSet()
    {
        var registry = new CompressionCodecRegistry();
        registry.DefaultCompressionLevel = 5;
        await Assert.That(registry.DefaultCompressionLevel).IsEqualTo(5);
    }

    [Test]
    public async Task Registry_DefaultCompressionLevel_CanBeCleared()
    {
        var registry = new CompressionCodecRegistry();
        registry.DefaultCompressionLevel = 5;
        registry.DefaultCompressionLevel = null;
        await Assert.That(registry.DefaultCompressionLevel).IsNull();
    }

    #endregion

    #region ProducerOptions Compression Level Tests

    [Test]
    public async Task ProducerOptions_CompressionLevel_IsNullByDefault()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };
        await Assert.That(options.CompressionLevel).IsNull();
    }

    [Test]
    public async Task ProducerOptions_CompressionLevel_CanBeSet()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            CompressionLevel = 5
        };
        await Assert.That(options.CompressionLevel).IsEqualTo(5);
    }

    #endregion

    #region Cross-Codec Decompression Tests

    [Test]
    public async Task GzipCompressionCodec_CompressWithLevel3_DecompressWithDefaultCodec()
    {
        var compressor = new GzipCompressionCodec(compressionLevel: 3);
        var decompressor = new GzipCompressionCodec(); // default level

        var compressedBuffer = new ArrayBufferWriter<byte>();
        compressor.Compress(new ReadOnlySequence<byte>(s_testData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        decompressor.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task ZstdCompressionCodec_CompressWithLevel15_DecompressWithDefaultCodec()
    {
        var compressor = new ZstdCompressionCodec(compressionLevel: 15);
        var decompressor = new ZstdCompressionCodec(); // default level (3)

        var compressedBuffer = new ArrayBufferWriter<byte>();
        compressor.Compress(new ReadOnlySequence<byte>(s_testData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        decompressor.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task Lz4CompressionCodec_CompressWithLevelMax_DecompressWithDefaultCodec()
    {
        var compressor = new Lz4CompressionCodec(LZ4Level.L12_MAX);
        var decompressor = new Lz4CompressionCodec(); // default level (L00_FAST)

        var compressedBuffer = new ArrayBufferWriter<byte>();
        compressor.Compress(new ReadOnlySequence<byte>(s_testData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        decompressor.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(s_testData);
    }

    [Test]
    public async Task BrotliCompressionCodec_CompressWithSmallestSize_DecompressWithDefaultCodec()
    {
        var compressor = new BrotliCompressionCodec(CompressionLevel.SmallestSize);
        var decompressor = new BrotliCompressionCodec(); // default level (Fastest)

        var compressedBuffer = new ArrayBufferWriter<byte>();
        compressor.Compress(new ReadOnlySequence<byte>(s_testData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        decompressor.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(s_testData);
    }

    #endregion

    #region Helper Methods

    private static byte[] CompressAndDecompress(ICompressionCodec codec)
    {
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(s_testData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        return decompressedBuffer.WrittenSpan.ToArray();
    }

    private static byte[] Compress(ICompressionCodec codec, byte[] data)
    {
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);
        return compressedBuffer.WrittenSpan.ToArray();
    }

    #endregion
}
