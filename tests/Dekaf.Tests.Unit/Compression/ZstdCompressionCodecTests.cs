using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Dekaf.Compression;
using Dekaf.Compression.Zstd;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Compression;

/// <summary>
/// Tests for Zstd compression codec.
/// </summary>
public class ZstdCompressionCodecTests
{
    #region Basic Functionality Tests

    [Test]
    public async Task ZstdCompressionCodec_Type_ReturnsZstd()
    {
        var codec = new ZstdCompressionCodec();

        await Assert.That(codec.Type).IsEqualTo(CompressionType.Zstd);
    }

    [Test]
    public async Task ZstdCompressionCodec_RoundTrip_PreservesData()
    {
        var codec = new ZstdCompressionCodec();
        byte[] originalData = "Hello, Kafka! This is a test message for Zstd compression."u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task ZstdCompressionCodec_RoundTrip_EmptyData()
    {
        var codec = new ZstdCompressionCodec();
        byte[] originalData = Array.Empty<byte>();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task ZstdCompressionCodec_Decompress_TruncatedFrame_ThrowsInvalidData()
    {
        var codec = new ZstdCompressionCodec();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>("truncated zstd frame"u8.ToArray()), compressedBuffer);
        ReadOnlyMemory<byte> truncated = compressedBuffer.WrittenMemory[..^1];
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        await Assert.That(() => codec.Decompress(new ReadOnlySequence<byte>(truncated), decompressedBuffer))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task ZstdCompressionCodec_RoundTrip_LargeData()
    {
        var codec = new ZstdCompressionCodec();
        byte[] originalData = new byte[100_000];
        Random.Shared.NextBytes(originalData);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task ZstdCompressionCodec_Compress_ProducesZstdMagic()
    {
        var codec = new ZstdCompressionCodec();
        byte[] data = "Test data for Zstd magic verification"u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        // Zstd magic bytes: 0x28 0xB5 0x2F 0xFD
        byte[] magic = compressedBuffer.WrittenSpan[..4].ToArray();
        await Assert.That(magic[0]).IsEqualTo((byte)0x28);
        await Assert.That(magic[1]).IsEqualTo((byte)0xB5);
        await Assert.That(magic[2]).IsEqualTo((byte)0x2F);
        await Assert.That(magic[3]).IsEqualTo((byte)0xFD);
    }

    #endregion

    #region Compression Level Tests

    [Test]
    public async Task ZstdCompressionCodec_WithHighCompression_ProducesSmallerOutput()
    {
        var fastCodec = new ZstdCompressionCodec(compressionLevel: 1);
        var highCodec = new ZstdCompressionCodec(compressionLevel: 19);

        // Create compressible data (repeated patterns compress well)
        byte[] originalData = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Kafka message ", 1000)));

        var fastBuffer = new ArrayBufferWriter<byte>();
        fastCodec.Compress(new ReadOnlySequence<byte>(originalData), fastBuffer);

        var highBuffer = new ArrayBufferWriter<byte>();
        highCodec.Compress(new ReadOnlySequence<byte>(originalData), highBuffer);

        // High compression should produce smaller or equal output
        await Assert.That(highBuffer.WrittenCount).IsLessThanOrEqualTo(fastBuffer.WrittenCount);

        // Verify both decompress correctly
        var fastDecompressed = new ArrayBufferWriter<byte>();
        fastCodec.Decompress(new ReadOnlySequence<byte>(fastBuffer.WrittenMemory), fastDecompressed);
        await Assert.That(fastDecompressed.WrittenSpan.ToArray()).IsEquivalentTo(originalData);

        var highDecompressed = new ArrayBufferWriter<byte>();
        highCodec.Decompress(new ReadOnlySequence<byte>(highBuffer.WrittenMemory), highDecompressed);
        await Assert.That(highDecompressed.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    #endregion

    #region Multi-Segment Tests

    [Test]
    public async Task ZstdCompressionCodec_RoundTrip_MultiSegmentSequence()
    {
        var codec = new ZstdCompressionCodec();

        // Create a multi-segment sequence
        byte[] segment1 = new byte[] { 1, 2, 3, 4, 5 };
        byte[] segment2 = new byte[] { 6, 7, 8, 9, 10 };
        byte[] segment3 = new byte[] { 11, 12, 13, 14, 15 };

        var firstSegment = new TestMemorySegment(segment1);
        TestMemorySegment secondSegment = firstSegment.Append(segment2);
        TestMemorySegment thirdSegment = secondSegment.Append(segment3);

        var sequence = new ReadOnlySequence<byte>(firstSegment, 0, thirdSegment, segment3.Length);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(sequence, compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        byte[] expectedData = segment1.Concat(segment2).Concat(segment3).ToArray();
        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(expectedData);
    }

    #endregion

    #region Single-Segment Tests

    [Test]
    public async Task ZstdCompressionCodec_Compress_SingleSegment_DeclaresContentSize()
    {
        var codec = new ZstdCompressionCodec();
        byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("single segment content size ", 200)));

        byte[] compressed = Compress(codec, data);

        await Assert.That(ZstdSharp.Decompressor.GetDecompressedSize(compressed)).IsEqualTo((ulong)data.Length);
    }

    [Test]
    public async Task ZstdCompressionCodec_Compress_SingleSegmentIntoSmallSpans_FallsBackToStreaming()
    {
        var codec = new ZstdCompressionCodec();
        byte[] data = new byte[64 * 1024];
        new Random(4959).NextBytes(data);
        var destination = new RecordingBufferWriter(maxSpanLength: 64);

        codec.Compress(new ReadOnlySequence<byte>(data), destination);

        await Assert.That(Decompress(codec, destination.Buffer.WrittenSpan.ToArray())).IsEquivalentTo(data);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ZstdCompressionCodec_Decompress_DeclaredContentSize_DecodesInOneCall(bool windowed)
    {
        var codec = new ZstdCompressionCodec();
        byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("decoded in one call ", 4000)));
        byte[] compressed;
        if (windowed)
        {
            // A window smaller than the content gives a frame with a window descriptor and a content size.
            using var compressor = new ZstdSharp.Compressor(3);
            compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_windowLog, 10);
            compressed = compressor.Wrap(data).ToArray();
            await Assert.That(compressed[4] & 0x20).IsEqualTo(0);
        }
        else
        {
            compressed = Compress(codec, data);
            await Assert.That(compressed[4] & 0x20).IsEqualTo(0x20);
        }

        var destination = new RecordingBufferWriter(maxSpanLength: int.MaxValue);
        codec.Decompress(new ReadOnlySequence<byte>(compressed), destination);

        await Assert.That(destination.SizeHints).IsEquivalentTo(new[] { data.Length });
        await Assert.That(destination.Buffer.WrittenSpan.SequenceEqual(data)).IsTrue();
    }

    [Test]
    public async Task ZstdCompressionCodec_Decompress_ConcatenatedFrames_DecodesEveryFrame()
    {
        // The first frame declares less than the whole output, so the one-call decode hands over to streaming.
        var codec = new ZstdCompressionCodec();
        byte[] first = "first frame"u8.ToArray();
        byte[] second = "second frame"u8.ToArray();
        byte[] compressed = [.. Compress(codec, first), .. Compress(codec, second)];

        await Assert.That(Decompress(codec, compressed)).IsEquivalentTo([.. first, .. second]);
    }

    [Test]
    public async Task ZstdCompressionCodec_Decompress_TrailingBytes_ThrowsInvalidData()
    {
        var codec = new ZstdCompressionCodec();
        byte[] compressed = [.. Compress(codec, "frame with trailing bytes"u8.ToArray()), 0x01, 0x02, 0x03, 0x04];

        await Assert.That(() => Decompress(codec, compressed)).ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task ZstdCompressionCodec_Decompress_CorruptFrameWithContentSize_ThrowsInvalidData()
    {
        var codec = new ZstdCompressionCodec();
        byte[] compressed = Compress(codec, Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("corrupt ", 500))));
        compressed[^4] ^= 0xFF;

        await Assert.That(() => Decompress(codec, compressed)).ThrowsExactly<InvalidDataException>();
    }

    [Test]
    [Arguments(16u, false)]
    [Arguments(16u, true)]
    [Arguments((uint)int.MaxValue, false)]
    [Arguments((uint)int.MaxValue, true)]
    [Arguments(0xB5284060u, false)]
    [Arguments(0xB5284060u, true)]
    [Arguments(uint.MaxValue, false)]
    [Arguments(uint.MaxValue, true)]
    public async Task ZstdCompressionCodec_Decompress_SkippableFramePastTheSource_ThrowsInvalidData(uint declaredSize, bool segmented)
    {
        byte[] payload = [0x5B, 0x2A, 0x4D, 0x18, 0, 0, 0, 0, 0x2F, 0xFD, 0x01, 0x82, 0x01, 0x00];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), declaredSize);
        var source = new ReadOnlySequence<byte>(payload);
        if (segmented)
        {
            // Split inside the declared size.
            var first = new TestMemorySegment(payload.AsMemory(0, 6));
            TestMemorySegment last = first.Append(payload.AsMemory(6));
            source = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        var codec = new ZstdCompressionCodec();

        await Assert.That(() => codec.Decompress(source, new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    private sealed class RecordingBufferWriter(int maxSpanLength) : IBufferWriter<byte>
    {
        public ArrayBufferWriter<byte> Buffer
        {
            get;
        } = new();

        public List<int> SizeHints
        {
            get;
        } = [];

        public void Advance(int count)
        {
            Buffer.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            SizeHints.Add(sizeHint);
            Memory<byte> memory = Buffer.GetMemory(sizeHint);
            return memory[..Math.Min(maxSpanLength, memory.Length)];
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            return GetMemory(sizeHint).Span;
        }
    }

    #endregion

    #region Context Reuse Tests

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ZstdCompressionCodec_LargeSegment_UsesBoundedOutputRequests(bool segmented)
    {
        byte[] data = new byte[5 * 1024 * 1024];
        new Random(3827).NextBytes(data);
        var source = new ReadOnlySequence<byte>(data);
        if (segmented)
        {
            var first = new TestMemorySegment(data.AsMemory(0, 2 * 1024 * 1024));
            TestMemorySegment last = first.Append(data.AsMemory(2 * 1024 * 1024));
            source = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        var codec = new ZstdCompressionCodec();
        var destination = new BoundedBufferWriter();

        codec.Compress(source, destination);

        var decoded = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(destination.Buffer.WrittenMemory), decoded);
        await Assert.That(decoded.WrittenSpan.SequenceEqual(data)).IsTrue();
    }

    private sealed class BoundedBufferWriter : IBufferWriter<byte>
    {
        public ArrayBufferWriter<byte> Buffer
        {
            get;
        } = new();
        public void Advance(int count)
        {
            Buffer.Advance(count);
        }
        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint > 256 * 1024)
            {
                throw new InvalidOperationException($"Unbounded output request: {sizeHint}");
            }

            Memory<byte> memory = Buffer.GetMemory(sizeHint);
            return memory[..Math.Min(256 * 1024, memory.Length)];
        }
        public Span<byte> GetSpan(int sizeHint = 0)
        {
            return GetMemory(sizeHint).Span;
        }
    }

    [Test]
    public async Task ZstdCompressionCodec_Compress_ReusesThreadStaticCompressorForSameLevel()
    {
        var codec = new ZstdCompressionCodec();
        var sameLevelCodec = new ZstdCompressionCodec();
        var otherLevelCodec = new ZstdCompressionCodec(compressionLevel: 5);
        byte[] data = "zstd thread-static compressor cache"u8.ToArray();

        Compress(codec, data);
        object firstCompressor = GetRequiredStaticField("s_compressor");

        Compress(sameLevelCodec, data);
        object secondCompressor = GetRequiredStaticField("s_compressor");

        Compress(otherLevelCodec, data);
        object thirdCompressor = GetRequiredStaticField("s_compressor");

        await Assert.That(ReferenceEquals(firstCompressor, secondCompressor)).IsTrue();
        await Assert.That(ReferenceEquals(firstCompressor, thirdCompressor)).IsFalse();
    }

    [Test]
    public async Task ZstdCompressionCodec_Decompress_ReusesThreadStaticDecompressor()
    {
        var codec = new ZstdCompressionCodec();
        byte[] data = "zstd thread-static decompressor cache"u8.ToArray();

        byte[] compressed = Compress(codec, data);

        Decompress(codec, compressed);
        object firstDecompressor = GetRequiredStaticField("s_decompressor");

        Decompress(codec, compressed);
        object secondDecompressor = GetRequiredStaticField("s_decompressor");

        await Assert.That(ReferenceEquals(firstDecompressor, secondDecompressor)).IsTrue();
    }

    [Test]
    public async Task ZstdCompressionCodec_GrowDestinationSizeHint_DoublesUntilIntMax()
    {
        MethodInfo growDestinationSizeHint = typeof(ZstdCompressionCodec).GetMethod(
            "GrowDestinationSizeHint",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(ZstdCompressionCodec), "GrowDestinationSizeHint");

        int doubled = (int)growDestinationSizeHint.Invoke(null, [64])!;
        int capped = (int)growDestinationSizeHint.Invoke(null, [int.MaxValue])!;

        await Assert.That(doubled).IsEqualTo(128);
        await Assert.That(capped).IsEqualTo(int.MaxValue);
    }

    #endregion

    #region Extension Methods Tests

    [Test]
    public async Task AddZstdExtension_RegistersCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddZstd();

        await Assert.That(registry.IsSupported(CompressionType.Zstd)).IsTrue();

        ICompressionCodec codec = registry.GetCodec(CompressionType.Zstd);
        await Assert.That(codec).IsTypeOf<ZstdCompressionCodec>();
    }

    [Test]
    public async Task AddZstdExtension_ReturnsSameRegistry_ForFluentChaining()
    {
        var registry = new CompressionCodecRegistry();
        CompressionCodecRegistry result = registry.AddZstd();

        await Assert.That(result).IsSameReferenceAs(registry);
    }

    [Test]
    public async Task AddZstdExtension_WithCompressionLevel_RegistersCodecWithLevel()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddZstd(compressionLevel: 10);

        await Assert.That(registry.IsSupported(CompressionType.Zstd)).IsTrue();

        // Verify it works by compressing and decompressing
        ICompressionCodec codec = registry.GetCodec(CompressionType.Zstd);
        byte[] data = "test"u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(data);
    }

    #endregion

    #region Helper Classes

    private static byte[] Compress(ZstdCompressionCodec codec, byte[] data)
    {
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);
        return compressedBuffer.WrittenSpan.ToArray();
    }

    private static byte[] Decompress(ZstdCompressionCodec codec, byte[] data)
    {
        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(data), decompressedBuffer);
        return decompressedBuffer.WrittenSpan.ToArray();
    }

    private static object GetRequiredStaticField(string name)
    {
        FieldInfo field = typeof(ZstdCompressionCodec).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(typeof(ZstdCompressionCodec).FullName, name);

        return field.GetValue(null)
            ?? throw new InvalidOperationException($"{name} was not initialized.");
    }

    /// <summary>
    /// Helper class for creating multi-segment ReadOnlySequence for testing.
    /// </summary>
    private sealed class TestMemorySegment : ReadOnlySequenceSegment<byte>
    {
        public TestMemorySegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public TestMemorySegment Append(ReadOnlyMemory<byte> memory)
        {
            var segment = new TestMemorySegment(memory)
            {
                RunningIndex = RunningIndex + Memory.Length
            };
            Next = segment;
            return segment;
        }
    }

    #endregion
}
