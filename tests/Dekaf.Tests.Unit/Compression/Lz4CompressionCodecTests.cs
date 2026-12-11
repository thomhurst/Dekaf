using System.Buffers;
using System.Text;
using Dekaf.Compression;
using Dekaf.Compression.Lz4;
using Dekaf.Protocol.Records;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;

namespace Dekaf.Tests.Unit.Compression;

/// <summary>
/// Tests for LZ4 compression codec.
/// </summary>
public class Lz4CompressionCodecTests
{
    #region Basic Functionality Tests

    [Test]
    public async Task Lz4CompressionCodec_Type_ReturnsLz4()
    {
        var codec = new Lz4CompressionCodec();

        await Assert.That(codec.Type).IsEqualTo(CompressionType.Lz4);
    }

    [Test]
    public async Task Lz4CompressionCodec_RoundTrip_PreservesData()
    {
        var codec = new Lz4CompressionCodec();
        byte[] originalData = "Hello, Kafka! This is a test message for LZ4 compression."u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task Lz4CompressionCodec_RoundTrip_EmptyData()
    {
        var codec = new Lz4CompressionCodec();
        byte[] originalData = Array.Empty<byte>();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task Lz4CompressionCodec_RoundTrip_LargeData()
    {
        var codec = new Lz4CompressionCodec();
        byte[] originalData = new byte[100_000];
        Random.Shared.NextBytes(originalData);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task Lz4CompressionCodec_Compress_ProducesFrameFormat()
    {
        var codec = new Lz4CompressionCodec();
        byte[] data = "Test data for LZ4 frame format verification"u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        // LZ4 frame magic bytes: 0x04 0x22 0x4D 0x18
        byte[] magic = compressedBuffer.WrittenSpan[..4].ToArray();
        await Assert.That(magic[0]).IsEqualTo((byte)0x04);
        await Assert.That(magic[1]).IsEqualTo((byte)0x22);
        await Assert.That(magic[2]).IsEqualTo((byte)0x4D);
        await Assert.That(magic[3]).IsEqualTo((byte)0x18);
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_TruncatedFrame_Throws()
    {
        var codec = new Lz4CompressionCodec();
        byte[] originalData = Enumerable.Range(0, 200).Select(static i => (byte)i).ToArray();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);
        byte[] truncatedFrame = compressedBuffer.WrittenSpan[..^5].ToArray();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        await Assert.That(() => codec.Decompress(new ReadOnlySequence<byte>(truncatedFrame), decompressedBuffer))
            .Throws<EndOfStreamException>();
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_MalformedBlock_ThrowsInvalidDataException()
    {
        var codec = new Lz4CompressionCodec();
        byte[] malformedFrame = Convert.FromBase64String(
            "BCJNGGBAghwAAAAAAAAAAAB5YmF0Y2gtY29kZWMtZnV6ei1zZWVkAAAAAA==");

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(malformedFrame),
                new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_DictionaryFrame_ThrowsInvalidDataException()
    {
        var codec = new Lz4CompressionCodec();
        // Crash input from scheduled protocol-fuzz run 30059467365: the frame FLG
        // requests a predefined dictionary, which K4os rejects with
        // NotImplementedException rather than a data error.
        byte[] dictionaryFrame =
        [
            0x04, 0x22, 0x4D, 0x18, 0xC1, 0x60, 0x40, 0x82, 0x1C, 0x00, 0x00,
            0x80, 0x72, 0x65, 0x63, 0x6F, 0x72, 0x64, 0x2D, 0x62, 0x61, 0x2E
        ];

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(dictionaryFrame),
                new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_DestinationFailure_IsPreserved()
    {
        var codec = new Lz4CompressionCodec();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>("test"u8.ToArray()), compressedBuffer);

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory),
                new InvalidOperationBufferWriter()))
            .ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_DestinationNotImplemented_IsPreserved()
    {
        var codec = new Lz4CompressionCodec();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>("test"u8.ToArray()), compressedBuffer);

        // A NotImplementedException thrown by the caller-provided destination must not be
        // misreported as an unsupported LZ4 frame feature.
        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory),
                new NotImplementedBufferWriter()))
            .ThrowsExactly<NotImplementedException>();
    }

    [Test]
    public async Task Lz4CompressionCodec_Decompress_DestinationArgumentException_IsPreserved()
    {
        var codec = new Lz4CompressionCodec();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>("test"u8.ToArray()), compressedBuffer);

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory),
                new ArgumentExceptionBufferWriter()))
            .ThrowsExactly<ArgumentException>();
    }

    #endregion

    #region Compression Level Tests

    [Test]
    public async Task Lz4CompressionCodec_WithHighCompression_ProducesSmallerOutput()
    {
        var fastCodec = new Lz4CompressionCodec(LZ4Level.L00_FAST);
        var highCodec = new Lz4CompressionCodec(LZ4Level.L12_MAX);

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
    public async Task Lz4CompressionCodec_RoundTrip_MultiSegmentSequence()
    {
        var codec = new Lz4CompressionCodec();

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

    #region Extension Methods Tests

    [Test]
    public async Task AddLz4Extension_RegistersCodec()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddLz4();

        await Assert.That(registry.IsSupported(CompressionType.Lz4)).IsTrue();

        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        await Assert.That(codec).IsTypeOf<Lz4CompressionCodec>();
    }

    [Test]
    public async Task AddLz4Extension_ReturnsSameRegistry_ForFluentChaining()
    {
        var registry = new CompressionCodecRegistry();
        CompressionCodecRegistry result = registry.AddLz4();

        await Assert.That(result).IsSameReferenceAs(registry);
    }

    [Test]
    public async Task AddLz4Extension_WithCompressionLevel_RegistersCodecWithLevel()
    {
        var registry = new CompressionCodecRegistry();
        registry.AddLz4(LZ4Level.L09_HC);

        await Assert.That(registry.IsSupported(CompressionType.Lz4)).IsTrue();

        // Verify it works by compressing and decompressing
        ICompressionCodec codec = registry.GetCodec(CompressionType.Lz4);
        byte[] data = "test"u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(data);
    }

    #endregion

    #region Independent Block Frame Tests

    public static IEnumerable<Func<(int Length, bool Compressible, LZ4Level Level)>> FrameCases()
    {
        int[] lengths = [0, 1, 13, 100, 65_535, 65_536, 65_537, 200_000];
        foreach (int length in lengths)
        {
            yield return () => (length, true, LZ4Level.L00_FAST);
            yield return () => (length, false, LZ4Level.L00_FAST);
        }

        yield return () => (200_000, true, LZ4Level.L09_HC);
        yield return () => (200_000, true, LZ4Level.L12_MAX);
        yield return () => (70_000, false, LZ4Level.L12_MAX);
    }

    [Test]
    [MethodDataSource(nameof(FrameCases))]
    public async Task Compress_WritesTheSameFrameAsLz4Frame((int Length, bool Compressible, LZ4Level Level) testCase)
    {
        byte[] data = CreateData(testCase.Length, testCase.Compressible);
        var codec = new Lz4CompressionCodec(testCase.Level);

        var expected = new ArrayBufferWriter<byte>();
        LZ4Frame.Encode(new ReadOnlySequence<byte>(data), expected, new LZ4EncoderSettings
        {
            CompressionLevel = testCase.Level,
            ChainBlocks = false,
        });

        var single = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), single);
        var multi = new ArrayBufferWriter<byte>();
        codec.Compress(CreateMultiSegment(data, 7_919), multi);
        var exact = new ExactSizeBufferWriter();
        codec.Compress(new ReadOnlySequence<byte>(data), exact);

        await Assert.That(single.WrittenSpan.ToArray()).IsEquivalentTo(expected.WrittenSpan.ToArray());
        await Assert.That(multi.WrittenSpan.ToArray()).IsEquivalentTo(expected.WrittenSpan.ToArray());
        await Assert.That(exact.WrittenSpan.ToArray()).IsEquivalentTo(expected.WrittenSpan.ToArray());
    }

    [Test]
    [MethodDataSource(nameof(FrameCases))]
    public async Task Decompress_ReadsFramesFromLz4Frame((int Length, bool Compressible, LZ4Level Level) testCase)
    {
        byte[] data = CreateData(testCase.Length, testCase.Compressible);
        var codec = new Lz4CompressionCodec();

        foreach (byte[] frame in ForeignFrames(data, testCase.Level))
        {
            var single = new ArrayBufferWriter<byte>();
            codec.Decompress(new ReadOnlySequence<byte>(frame), single);
            var multi = new ArrayBufferWriter<byte>();
            codec.Decompress(CreateMultiSegment(frame, 4_099), multi);
            var exact = new ExactSizeBufferWriter();
            codec.Decompress(new ReadOnlySequence<byte>(frame), exact);
            var partial = new ExactSizeBufferWriter(minimumSpan: 3_000);
            codec.Decompress(new ReadOnlySequence<byte>(frame), partial);

            await Assert.That(single.WrittenSpan.ToArray()).IsEquivalentTo(data);
            await Assert.That(multi.WrittenSpan.ToArray()).IsEquivalentTo(data);
            await Assert.That(exact.WrittenSpan.ToArray()).IsEquivalentTo(data);
            await Assert.That(partial.WrittenSpan.ToArray()).IsEquivalentTo(data);
        }
    }

    [Test]
    public async Task Decompress_BlockChecksumMismatch_ThrowsInvalidDataException()
    {
        byte[] data = CreateData(1_000, compressible: true);
        var frame = new ArrayBufferWriter<byte>();
        LZ4Frame.Encode(new ReadOnlySequence<byte>(data), frame, new LZ4EncoderSettings
        {
            ChainBlocks = false,
            BlockChecksum = true,
        });
        byte[] corrupted = frame.WrittenSpan.ToArray();

        // The last block's checksum sits right before the 4-byte end mark.
        corrupted[^5] ^= 0xFF;

        await Assert.That(() => new Lz4CompressionCodec().Decompress(
                new ReadOnlySequence<byte>(corrupted),
                new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task Decompress_CorruptCompressedBlock_ThrowsInvalidDataException()
    {
        var codec = new Lz4CompressionCodec();
        var frame = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(CreateData(1_000, compressible: true)), frame);
        ReadOnlySpan<byte> valid = frame.WrittenSpan;
        int blockLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(valid[7..]);

        // Drop the block's closing literals: the frame stays well formed, the block does not decode.
        byte[] corrupted = new byte[valid.Length - 3];
        valid[..7].CopyTo(corrupted);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(corrupted.AsSpan(7), blockLength - 3);
        valid.Slice(11, blockLength - 3).CopyTo(corrupted.AsSpan(11));

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(corrupted),
                new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task Decompress_BlockLongerThanTheFrame_ThrowsEndOfStreamException()
    {
        var codec = new Lz4CompressionCodec();
        var frame = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(CreateData(1_000, compressible: false)), frame);
        byte[] corrupted = frame.WrittenSpan.ToArray();
        // A malformed frame goes to the general reader, which keeps reporting it as truncated.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(corrupted.AsSpan(7), 0x80000000 | (64 * 1024 + 1));

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(corrupted),
                new ArrayBufferWriter<byte>()))
            .Throws<EndOfStreamException>();
    }

    [Test]
    public async Task Decompress_ConcatenatedFrames_DecodesEveryFrame()
    {
        var codec = new Lz4CompressionCodec();
        byte[] first = CreateData(70_000, compressible: true);
        byte[] second = CreateData(1_000, compressible: false);
        var frames = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(first), frames);
        LZ4Frame.Encode(new ReadOnlySequence<byte>(second), frames, new LZ4EncoderSettings { ChainBlocks = false, BlockChecksum = true });

        var decompressed = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(frames.WrittenMemory), decompressed);

        await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(first.Concat(second).ToArray());
    }

    [Test]
    public async Task Decompress_DataAfterTheEndMark_ThrowsEndOfStreamException()
    {
        var codec = new Lz4CompressionCodec();
        var frame = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(CreateData(1_000, compressible: true)), frame);
        byte[] trailing = [.. frame.WrittenSpan.ToArray(), 1, 2, 3];

        await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(trailing),
                new ArrayBufferWriter<byte>()))
            .Throws<EndOfStreamException>();
    }

    [Test]
    public async Task CompressAndDecompress_SteadyState_DoNotAllocate()
    {
        var codec = new Lz4CompressionCodec();
        byte[] data = CreateData(200_000, compressible: true);
        var compressed = new ArrayBufferWriter<byte>(data.Length);
        var decompressed = new ArrayBufferWriter<byte>(data.Length);

        codec.Compress(new ReadOnlySequence<byte>(data), compressed);
        codec.Decompress(new ReadOnlySequence<byte>(compressed.WrittenMemory), decompressed);

        compressed.ResetWrittenCount();
        decompressed.ResetWrittenCount();
        long before = GC.GetAllocatedBytesForCurrentThread();
        codec.Compress(new ReadOnlySequence<byte>(data), compressed);
        codec.Decompress(new ReadOnlySequence<byte>(compressed.WrittenMemory), decompressed);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(data);
    }

    private static IEnumerable<byte[]> ForeignFrames(byte[] data, LZ4Level level)
    {
        // Independent 64 KB blocks with optional block checksums and content size take the direct
        // reader; chained blocks, larger blocks and content checksums take the general reader.
        LZ4EncoderSettings[] settings =
        [
            new() { CompressionLevel = level, ChainBlocks = false },
            new() { CompressionLevel = level, ChainBlocks = false, BlockChecksum = true },
            new() { CompressionLevel = level, ChainBlocks = false, ContentChecksum = true },
            new() { CompressionLevel = level, ChainBlocks = true },
            new() { CompressionLevel = level, ChainBlocks = false, BlockSize = K4os.Compression.LZ4.Internal.Mem.K256 },
        ];

        foreach (LZ4EncoderSettings setting in settings)
        {
            var frame = new ArrayBufferWriter<byte>();
            LZ4Frame.Encode(new ReadOnlySequence<byte>(data), frame, setting);
            yield return frame.WrittenSpan.ToArray();
        }

        if (data.Length > 0)
        {
            var frame = new ArrayBufferWriter<byte>();
            LZ4Frame.Encode(new ReadOnlySequence<byte>(data), frame, settings[0]);
            yield return WithContentSize(frame.WrittenSpan, data.Length);
        }
    }

    // K4os cannot write the optional content size (FLG bit 3), which other LZ4F writers may emit.
    private static byte[] WithContentSize(ReadOnlySpan<byte> frame, long contentSize)
    {
        byte[] result = new byte[frame.Length + sizeof(long)];
        frame[..4].CopyTo(result);
        result[4] = (byte)(frame[4] | 0x08);
        result[5] = frame[5];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(6), contentSize);
        result[14] = (byte)(System.IO.Hashing.XxHash32.HashToUInt32(result.AsSpan(4, 10)) >> 8);
        frame[7..].CopyTo(result.AsSpan(15));
        return result;
    }

    private static byte[] CreateData(int length, bool compressible)
    {
        byte[] data = new byte[length];
        if (compressible)
        {
            byte[] pattern = "Kafka record payload with a repeating body, "u8.ToArray();
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(pattern[i % pattern.Length] + (i / 4_096 % 3));
            }
        }
        else
        {
            new Random(length).NextBytes(data);
        }

        return data;
    }

    private static ReadOnlySequence<byte> CreateMultiSegment(byte[] data, int segmentLength)
    {
        if (data.Length <= segmentLength)
        {
            var only = new TestMemorySegment(data);
            TestMemorySegment empty = only.Append(ReadOnlyMemory<byte>.Empty);
            return new ReadOnlySequence<byte>(only, 0, empty, 0);
        }

        var first = new TestMemorySegment(data.AsMemory(0, segmentLength));
        TestMemorySegment last = first;
        for (int offset = segmentLength; offset < data.Length; offset += segmentLength)
        {
            last = last.Append(data.AsMemory(offset, Math.Min(segmentLength, data.Length - offset)));
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    #endregion

    #region Helper Classes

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

    /// <summary>
    /// Hands out spans exactly as large as requested (at least <c>minimumSpan</c>), like a buffer
    /// sized from an expected compression ratio that has little room left.
    /// </summary>
    private sealed class ExactSizeBufferWriter(int minimumSpan = 1) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[16];
        private int _written;
        private int _lent;

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count)
        {
            if ((uint)count > (uint)_lent)
            {
                throw new InvalidOperationException("Advanced past the lent span.");
            }

            _written += count;
            _lent = 0;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Reserve(sizeHint);
            return _buffer.AsMemory(_written, _lent);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Reserve(sizeHint);
            return _buffer.AsSpan(_written, _lent);
        }

        private void Reserve(int sizeHint)
        {
            _lent = Math.Max(sizeHint, minimumSpan);
            if (_buffer.Length - _written < _lent)
            {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _written + _lent));
            }
        }
    }

    private sealed class InvalidOperationBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
            throw new InvalidOperationException();
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            throw new InvalidOperationException();
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            throw new InvalidOperationException();
        }
    }

    private sealed class NotImplementedBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
            throw new NotImplementedException();
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            throw new NotImplementedException();
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            throw new NotImplementedException();
        }
    }

    private sealed class ArgumentExceptionBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
            throw new ArgumentException("Destination failed.");
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            throw new ArgumentException("Destination failed.");
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            throw new ArgumentException("Destination failed.");
        }
    }

    #endregion
}
