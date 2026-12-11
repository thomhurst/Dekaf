using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Dekaf.Compression;
using Dekaf.Compression.Snappy;
using Dekaf.Protocol.Records;
using Dekaf.Tests.Unit.Protocol;

namespace Dekaf.Tests.Unit.Compression;

public class SnappyCompressionCodecTests
{
    [Test]
    public async Task Type_ReturnsSnappy()
    {
        var codec = new SnappyCompressionCodec();

        await Assert.That(codec.Type).IsEqualTo(CompressionType.Snappy);
    }

    [Test]
    public async Task CompressDecompress_RoundTrip_SmallData()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = "Hello, Kafka with Snappy compression!"u8.ToArray();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    public async Task CompressDecompress_RoundTrip_LargeData()
    {
        var codec = new SnappyCompressionCodec(blockSize: 1024);
        byte[] original = new byte[10000];
        Random.Shared.NextBytes(original);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    public async Task CompressDecompress_RoundTrip_RepetitiveData()
    {
        // Repetitive data compresses well
        var codec = new SnappyCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(new string('A', 10000));

        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
        // Compressed should be smaller for repetitive data
        await Assert.That(compressedBuffer.WrittenCount).IsLessThan(original.Length);
    }

    [Test]
    public async Task Compress_ProducesXerialMagicHeader()
    {
        var codec = new SnappyCompressionCodec();
        byte[] data = "test"u8.ToArray();
        var compressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        // Xerial magic header: 0x82 0x53 0x4e 0x41 0x50 0x50 0x59 0x00
        byte[] expectedMagic = new byte[] { 0x82, 0x53, 0x4e, 0x41, 0x50, 0x50, 0x59, 0x00 };
        await Assert.That(compressedBuffer.WrittenSpan.Slice(0, 8).ToArray()).IsEquivalentTo(expectedMagic);
    }

    [Test]
    public async Task Compress_DefaultBlockSize_UsesSingleBlockForOneMiB()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = Enumerable.Range(0, 1024 * 1024).Select(static i => (byte)i).ToArray();
        var compressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);

        int blockCount = CountXerialBlocks(compressedBuffer.WrittenSpan);
        await Assert.That(blockCount).IsEqualTo(1);
    }

    [Test]
    public async Task Decompress_MalformedRawPayload_Throws()
    {
        var codec = new SnappyCompressionCodec();
        byte[] invalidData = new byte[] { 0x80 }; // Truncated raw Snappy uncompressed-length varint.
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        await Assert.That(() => codec.Decompress(new ReadOnlySequence<byte>(invalidData), decompressedBuffer))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task Decompress_UnterminatedRawLength_ThrowsInvalidData()
    {
        var codec = new SnappyCompressionCodec();
        byte[] invalidData = new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80 };
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        await Assert.That(() => codec.Decompress(new ReadOnlySequence<byte>(invalidData), decompressedBuffer))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task Decompress_DestinationThrowsInvalidOperation_PreservesException()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = "destination failure"u8.ToArray();
        byte[] compressed = new byte[Snappier.Snappy.GetMaxCompressedLength(original.Length)];
        int compressedLength = Snappier.Snappy.Compress(original, compressed);
        var expected = new InvalidOperationException("Cannot grow buffer: maximum size reached.");

        InvalidOperationException? exception = await Assert.That(() => codec.Decompress(
                new ReadOnlySequence<byte>(compressed.AsMemory(0, compressedLength)),
                new InvalidOperationBufferWriter(expected)))
            .ThrowsExactly<InvalidOperationException>();

        await Assert.That(exception).IsSameReferenceAs(expected);
    }

    [Test]
    public async Task Decompress_TruncatedXerialHeader_Throws()
    {
        var codec = new SnappyCompressionCodec();
        // Complete xerial magic, but no version or minimum-compatible-version fields.
        byte[] truncatedData = new byte[] { 0x82, 0x53, 0x4e, 0x41, 0x50, 0x50, 0x59, 0x00 };
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        await Assert.That(() => codec.Decompress(new ReadOnlySequence<byte>(truncatedData), decompressedBuffer))
            .Throws<InvalidDataException>()
            .WithMessage("Snappy data too short for xerial header.");
    }

    [Test]
    public async Task CompressDecompress_EmptyData()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = Array.Empty<byte>();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task CompressDecompress_MultipleBlocks()
    {
        // Use small block size to force multiple blocks
        var codec = new SnappyCompressionCodec(blockSize: 100);
        byte[] original = new byte[500];
        Random.Shared.NextBytes(original);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    public async Task Decompress_RawSnappyPayload_PreservesData()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(new string('R', 10_000));
        byte[] compressed = new byte[Snappier.Snappy.GetMaxCompressedLength(original.Length)];
        int compressedLength = Snappier.Snappy.Compress(original, compressed);
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Decompress(
            new ReadOnlySequence<byte>(compressed.AsMemory(0, compressedLength)),
            decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    public async Task Constructor_InvalidBlockSize_Throws()
    {
        await Assert.That(() => new SnappyCompressionCodec(blockSize: 0))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => new SnappyCompressionCodec(blockSize: -1))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddSnappy_RegistersCodec()
    {
        var registry = new CompressionCodecRegistry();

        registry.AddSnappy();

        await Assert.That(registry.IsSupported(CompressionType.Snappy)).IsTrue();
        await Assert.That(registry.GetCodec(CompressionType.Snappy)).IsTypeOf<SnappyCompressionCodec>();
    }

    [Test]
    public async Task AddSnappy_WithCustomBlockSize_RegistersCodec()
    {
        var registry = new CompressionCodecRegistry();

        registry.AddSnappy(blockSize: 32768);

        await Assert.That(registry.IsSupported(CompressionType.Snappy)).IsTrue();
    }

    [Test]
    public async Task CompressDecompress_MultiSegmentSequence()
    {
        var codec = new SnappyCompressionCodec();

        // Create a multi-segment ReadOnlySequence
        byte[] segment1 = new byte[] { 1, 2, 3, 4, 5 };
        byte[] segment2 = new byte[] { 6, 7, 8, 9, 10 };
        var firstSegment = new TestMemorySegment<byte>(segment1);
        TestMemorySegment<byte> lastSegment = firstSegment.Append(segment2);
        var multiSegmentSequence = new ReadOnlySequence<byte>(firstSegment, 0, lastSegment, segment2.Length);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        var decompressedBuffer = new ArrayBufferWriter<byte>();

        codec.Compress(multiSegmentSequence, compressedBuffer);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        byte[] expected = segment1.Concat(segment2).ToArray();
        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Decompress_MultiSegmentCompressedInput_RoundTrips()
    {
        var codec = new SnappyCompressionCodec(blockSize: 1024);
        byte[] original = Enumerable.Range(0, 10_000).Select(static i => (byte)i).ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        ReadOnlyMemory<byte> compressed = compressedBuffer.WrittenMemory;

        var firstSegment = new TestMemorySegment<byte>(compressed[..5]);
        TestMemorySegment<byte> secondSegment = firstSegment.Append(compressed.Slice(5, 20));
        TestMemorySegment<byte> thirdSegment = secondSegment.Append(compressed[25..]);
        var compressedSequence = new ReadOnlySequence<byte>(
            firstSegment,
            0,
            thirdSegment,
            thirdSegment.Memory.Length);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(compressedSequence, decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    public async Task Compress_ReusedCodec_ProducesIdenticalOutputToFreshInstance()
    {
        // Pins that the codec's thread-cached scratch state (multi-segment compression
        // buffer, decompression destination tracker) never leaks between operations.
        // Guards the reuse contract that #2352 (pooled Snappier instances) must preserve.
        byte[] payload = new byte[8192];
        new Random(42).NextBytes(payload);
        var reused = new SnappyCompressionCodec(blockSize: 1024);

        // Split deliberately off a block boundary: 8192 bytes in 1024-byte blocks means an
        // aligned split (4096) leaves every block inside one segment, so Compress would take
        // the IsSingleSegment fast path and never touch the thread-cached scratch buffer this
        // test exists to pin. 4097 straddles the fifth block across both segments.
        int straddlingSplit = (payload.Length / 2) + 1;

        ArrayBufferWriter<byte> reusedOutput = null!;
        for (int cycle = 0; cycle < 3; cycle++)
        {
            reusedOutput = new ArrayBufferWriter<byte>(payload.Length + 128);
            reused.Compress(CreateMultiSegmentSequence(payload, straddlingSplit), reusedOutput);
            var warmDecompressed = new ArrayBufferWriter<byte>(payload.Length);
            reused.Decompress(new ReadOnlySequence<byte>(reusedOutput.WrittenMemory), warmDecompressed);

            await Assert.That(warmDecompressed.WrittenSpan.SequenceEqual(payload)).IsTrue();
        }

        var freshOutput = new ArrayBufferWriter<byte>(payload.Length + 128);
        new SnappyCompressionCodec(blockSize: 1024)
            .Compress(CreateMultiSegmentSequence(payload, straddlingSplit), freshOutput);

        await Assert.That(reusedOutput.WrittenSpan.SequenceEqual(freshOutput.WrittenSpan)).IsTrue();
    }

    [Test]
    public async Task CompressDecompress_ParallelWorkers_DoNotCorruptEachOther()
    {
        // Pins thread-safety of the codec's [ThreadStatic] scratch state: concurrent
        // batches compressed and decompressed through one shared codec instance must
        // round-trip independently. Catches cross-thread corruption if the thread-local
        // caches are ever replaced with a shared pool without proper ownership handoff.
        var codec = new SnappyCompressionCodec(blockSize: 4096);
        int failures = 0;

        Parallel.For(0, 8, worker =>
        {
            var random = new Random(worker);
            for (int iteration = 0; iteration < 50; iteration++)
            {
                byte[] payload = new byte[random.Next(1, 16384)];
                random.NextBytes(payload);
                ReadOnlySequence<byte> source = iteration % 2 == 0
                    ? new ReadOnlySequence<byte>(payload)
                    : CreateMultiSegmentSequence(payload);

                var compressed = new ArrayBufferWriter<byte>(payload.Length + 128);
                codec.Compress(source, compressed);
                var decompressed = new ArrayBufferWriter<byte>(payload.Length);
                codec.Decompress(new ReadOnlySequence<byte>(compressed.WrittenMemory), decompressed);

                if (!decompressed.WrittenSpan.SequenceEqual(payload))
                {
                    Interlocked.Increment(ref failures);
                }
            }
        });

        await Assert.That(failures).IsEqualTo(0);
    }

    [Test]
    public async Task Compress_DestinationWithRoomForTheOutput_DoesNotAskForTheWorstCase()
    {
        var codec = new SnappyCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(new string('C', 64 * 1024));
        var destination = new RecordingBufferWriter(capacity: 8192);

        codec.Compress(new ReadOnlySequence<byte>(original), destination);

        await Assert.That(destination.LargestSizeHint).IsLessThan(Snappier.Snappy.GetMaxCompressedLength(original.Length));
        await Assert.That(destination.Grows).IsEqualTo(0);
        await Assert.That(Decompress(codec, destination.WrittenMemory)).IsEquivalentTo(original);
    }

    [Test]
    public async Task Compress_DestinationTooSmallForTheOutput_FallsBackToTheWorstCase()
    {
        var codec = new SnappyCompressionCodec(blockSize: 4096);
        byte[] original = new byte[3 * 4096];
        new Random(4960).NextBytes(original);
        var roomy = new ArrayBufferWriter<byte>(64 * 1024);
        var destination = new RecordingBufferWriter(capacity: 32);

        codec.Compress(new ReadOnlySequence<byte>(original), roomy);
        codec.Compress(new ReadOnlySequence<byte>(original), destination);

        int worstCase = 4 + Snappier.Snappy.GetMaxCompressedLength(4096);
        await Assert.That(destination.LargestSizeHint).IsEqualTo(worstCase);
        await Assert.That(destination.WrittenMemory.ToArray()).IsEquivalentTo(roomy.WrittenSpan.ToArray());
        await Assert.That(Decompress(codec, destination.WrittenMemory)).IsEquivalentTo(original);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Decompress_SingleSegment_AsksForEachBlocksDeclaredLength(bool xerial)
    {
        byte[] original = Encoding.UTF8.GetBytes(new string('D', 10_000));
        byte[] compressed;
        if (xerial)
        {
            var compressedBuffer = new ArrayBufferWriter<byte>();
            new SnappyCompressionCodec(blockSize: 4000).Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
            compressed = compressedBuffer.WrittenSpan.ToArray();
        }
        else
        {
            compressed = new byte[Snappier.Snappy.GetMaxCompressedLength(original.Length)];
            compressed = compressed.AsSpan(0, Snappier.Snappy.Compress(original, compressed)).ToArray();
        }

        var destination = new RecordingBufferWriter(capacity: 1);

        new SnappyCompressionCodec().Decompress(new ReadOnlySequence<byte>(compressed), destination);

        int[] expectedHints = xerial ? [4000, 4000, 2000] : [10_000];
        await Assert.That(destination.SizeHints).IsEquivalentTo(expectedHints);
        await Assert.That(destination.WrittenMemory.ToArray()).IsEquivalentTo(original);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Decompress_BlockPastTheWriterLimit_FailsBeforeAskingForIt(bool multiSegment)
    {
        const int Limit = 6000;
        byte[] original = new byte[3 * 4000];
        var compressedBuffer = new ArrayBufferWriter<byte>();
        var codec = new SnappyCompressionCodec(blockSize: 4000);
        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        byte[] compressed = compressedBuffer.WrittenSpan.ToArray();
        var pool = new RecordingArrayPool();
        using var destination = DetachableBufferWriter.Rent(pool, 16, Limit);

        await Assert.That(() => codec.Decompress(Sequence(compressed, multiSegment), destination))
            .Throws<BufferLimitExceededException>();

        await Assert.That(destination.LimitExceeded).IsTrue();
        await Assert.That(destination.WrittenSpan.Length).IsEqualTo(4000);
        if (!multiSegment)
        {
            await Assert.That(pool.LargestRent).IsLessThanOrEqualTo(Limit);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Decompress_MalformedXerialFraming_ThrowsTheSameErrorForBothLayouts(bool multiSegment)
    {
        var codec = new SnappyCompressionCodec();
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(new string('M', 1000))), compressedBuffer);
        byte[] valid = compressedBuffer.WrittenSpan.ToArray();

        byte[] negativeSize = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(negativeSize.AsSpan(16), -1);
        byte[] truncated = valid.AsSpan(0, valid.Length - 1).ToArray();
        byte[] trailing = [.. valid, 0, 0];
        byte[] corrupt = valid.ToArray();
        corrupt[20] = 0xFF; // First byte of the block's uncompressed-length varint, now unterminated.
        corrupt[21] = 0xFF;
        corrupt[22] = 0xFF;
        corrupt[23] = 0xFF;
        corrupt[24] = 0xFF;

        await AssertInvalid(negativeSize, "Invalid block size in xerial-snappy data.");
        await AssertInvalid(truncated, "Truncated xerial-snappy block.");
        await AssertInvalid(trailing, "Trailing data after last xerial-snappy block.");
        await Assert.That(() => codec.Decompress(Sequence(corrupt, multiSegment), new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();

        async Task AssertInvalid(byte[] payload, string message)
        {
            await Assert.That(() => codec.Decompress(Sequence(payload, multiSegment), new ArrayBufferWriter<byte>()))
                .ThrowsExactly<InvalidDataException>()
                .WithMessage(message);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Decompress_BlockWithBrokenCommands_ThrowsInvalidDataForBothLayouts(bool truncatedLiteral, bool multiSegment)
    {
        // Both blocks declare a valid 10-byte uncompressed length, so the failure comes from decoding the commands.
        byte[] block = truncatedLiteral
            ? [0x0A, (10 - 1) << 2, (byte)'a', (byte)'b', (byte)'c'] // 10-byte literal with only 3 bytes present.
            : [0x0A, 0x01, 0x05]; // 4-byte copy at offset 5 before anything was written.
        var codec = new SnappyCompressionCodec();
        var header = new ArrayBufferWriter<byte>();
        codec.Compress(ReadOnlySequence<byte>.Empty, header);
        byte[] xerial = new byte[header.WrittenCount + 4 + block.Length];
        header.WrittenSpan.CopyTo(xerial);
        BinaryPrimitives.WriteInt32BigEndian(xerial.AsSpan(header.WrittenCount), block.Length);
        block.CopyTo(xerial.AsSpan(header.WrittenCount + 4));

        await Assert.That(() => codec.Decompress(Sequence(xerial, multiSegment), new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
        ReadOnlySequence<byte> raw = multiSegment ? CreateMultiSegmentSequence(block) : new ReadOnlySequence<byte>(block);
        await Assert.That(() => codec.Decompress(raw, new ArrayBufferWriter<byte>()))
            .ThrowsExactly<InvalidDataException>();
    }

    private static byte[] Decompress(SnappyCompressionCodec codec, ReadOnlyMemory<byte> compressed)
    {
        var decompressed = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressed), decompressed);
        return decompressed.WrittenSpan.ToArray();
    }

    private static ReadOnlySequence<byte> Sequence(byte[] payload, bool multiSegment)
    {
        return multiSegment ? CreateMultiSegmentSequence(payload, 3) : new ReadOnlySequence<byte>(payload);
    }

    private static ReadOnlySequence<byte> CreateMultiSegmentSequence(byte[] payload, int splitAt = -1)
    {
        return payload.Length < 2
            ? new ReadOnlySequence<byte>(payload)
            : SequenceTestHelpers.CreateMultiSegmentSequence(payload, splitAt < 0 ? payload.Length / 2 : splitAt);
    }

    private static int CountXerialBlocks(ReadOnlySpan<byte> compressed)
    {
        const int HeaderSize = 16;
        int offset = HeaderSize;
        int blocks = 0;

        while (offset < compressed.Length)
        {
            int blockLength = BinaryPrimitives.ReadInt32BigEndian(compressed.Slice(offset, 4));
            offset += 4 + blockLength;
            blocks++;
        }

        return blocks;
    }

    private sealed class RecordingArrayPool : ArrayPool<byte>
    {
        public int LargestRent
        {
            get; private set;
        }

        public override byte[] Rent(int minimumLength)
        {
            LargestRent = Math.Max(LargestRent, minimumLength);
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
        }
    }

    // Hands out exactly the free space it has, growing only to the size hint, and records each hint.
    private sealed class RecordingBufferWriter(int capacity) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[capacity];
        private int _written;

        public List<int> SizeHints
        {
            get;
        } = [];

        public int LargestSizeHint => SizeHints.Count == 0 ? 0 : SizeHints.Max();

        public int Grows
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

        public void Advance(int count)
        {
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(_written);
        }

        private void Ensure(int sizeHint)
        {
            SizeHints.Add(sizeHint);
            if (_buffer.Length - _written < Math.Max(sizeHint, 1))
            {
                Grows++;
                Array.Resize(ref _buffer, _written + Math.Max(sizeHint, 1));
            }
        }
    }

    private sealed class InvalidOperationBufferWriter(InvalidOperationException exception) : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
            throw exception;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            throw exception;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            throw exception;
        }
    }
}

/// <summary>
/// Helper class for creating multi-segment ReadOnlySequence for testing.
/// </summary>
internal sealed class TestMemorySegment<T> : ReadOnlySequenceSegment<T>
{
    public TestMemorySegment(ReadOnlyMemory<T> memory)
    {
        Memory = memory;
    }

    public TestMemorySegment<T> Append(ReadOnlyMemory<T> memory)
    {
        var segment = new TestMemorySegment<T>(memory)
        {
            RunningIndex = RunningIndex + Memory.Length
        };
        Next = segment;
        return segment;
    }
}
