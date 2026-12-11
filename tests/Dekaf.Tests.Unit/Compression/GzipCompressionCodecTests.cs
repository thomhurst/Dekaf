using System.Buffers;
using System.IO.Compression;
using System.Text;
using Dekaf.Compression;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Compression;

public class GzipCompressionCodecTests
{
    #region Basic Functionality Tests

    [Test]
    public async Task GzipCompressionCodec_Type_ReturnsGzip()
    {
        var codec = new GzipCompressionCodec();
        await Assert.That(codec.Type).IsEqualTo(CompressionType.Gzip);
    }

    [Test]
    public async Task GzipCompressionCodec_RoundTrip_PreservesData()
    {
        var codec = new GzipCompressionCodec();
        byte[] originalData = "Hello, Kafka! This is a test message for Gzip compression."u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task GzipCompressionCodec_RoundTrip_EmptyData()
    {
        var codec = new GzipCompressionCodec();
        byte[] originalData = Array.Empty<byte>();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task GzipCompressionCodec_RoundTrip_LargeData()
    {
        var codec = new GzipCompressionCodec();
        byte[] originalData = new byte[100_000];
        Random.Shared.NextBytes(originalData);

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(originalData), compressedBuffer);

        var decompressedBuffer = new ArrayBufferWriter<byte>();
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressedBuffer);

        await Assert.That(decompressedBuffer.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    [Test]
    public async Task GzipCompressionCodec_Compress_ProducesGzipMagicBytes()
    {
        var codec = new GzipCompressionCodec();
        byte[] data = "Test data for Gzip magic bytes verification"u8.ToArray();

        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(data), compressedBuffer);

        // Gzip magic bytes: 0x1F 0x8B
        await Assert.That(compressedBuffer.WrittenSpan[0]).IsEqualTo((byte)0x1F);
        await Assert.That(compressedBuffer.WrittenSpan[1]).IsEqualTo((byte)0x8B);
    }

    #endregion

    #region Compression Level Tests

    [Test]
    public async Task GzipCompressionCodec_WithSmallestSize_ProducesSmallerOrEqualOutput()
    {
        var fastCodec = new GzipCompressionCodec(CompressionLevel.Fastest);
        var smallCodec = new GzipCompressionCodec(CompressionLevel.SmallestSize);

        byte[] originalData = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Kafka message ", 1000)));

        var fastBuffer = new ArrayBufferWriter<byte>();
        fastCodec.Compress(new ReadOnlySequence<byte>(originalData), fastBuffer);

        var smallBuffer = new ArrayBufferWriter<byte>();
        smallCodec.Compress(new ReadOnlySequence<byte>(originalData), smallBuffer);

        await Assert.That(smallBuffer.WrittenCount).IsLessThanOrEqualTo(fastBuffer.WrittenCount);

        // Verify both decompress correctly
        var fastDecompressed = new ArrayBufferWriter<byte>();
        fastCodec.Decompress(new ReadOnlySequence<byte>(fastBuffer.WrittenMemory), fastDecompressed);
        await Assert.That(fastDecompressed.WrittenSpan.ToArray()).IsEquivalentTo(originalData);

        var smallDecompressed = new ArrayBufferWriter<byte>();
        smallCodec.Decompress(new ReadOnlySequence<byte>(smallBuffer.WrittenMemory), smallDecompressed);
        await Assert.That(smallDecompressed.WrittenSpan.ToArray()).IsEquivalentTo(originalData);
    }

    #endregion

    #region Multi-Segment Tests

    [Test]
    public async Task GzipCompressionCodec_RoundTrip_MultiSegmentSequence()
    {
        var codec = new GzipCompressionCodec();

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

    [Test]
    public async Task GzipCompressionCodec_Decompress_MultiSegmentCompressedInput_RoundTrips()
    {
        var codec = new GzipCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("multi-segment gzip input ", 400)));
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);
        byte[] compressed = compressedBuffer.WrittenSpan.ToArray();

        int split = compressed.Length / 3;
        var first = new TestMemorySegment(compressed.AsMemory(0, split));
        TestMemorySegment second = first.Append(compressed.AsMemory(split, split));
        TestMemorySegment third = second.Append(compressed.AsMemory(2 * split));
        var sequence = new ReadOnlySequence<byte>(first, 0, third, third.Memory.Length);

        var decompressed = new ArrayBufferWriter<byte>();
        codec.Decompress(sequence, decompressed);

        await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    #endregion

    #region Buffer Growth Tests

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(8191)]
    [Arguments(100_000)]
    public async Task GzipCompressionCodec_Decompress_IntoExactlySizedWriter_DoesNotGrow(int length)
    {
        var codec = new GzipCompressionCodec();
        byte[] original = new byte[length];
        new Random(length).NextBytes(original.AsSpan(0, length / 2));
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);

        var decompressed = new ArrayBufferWriter<byte>(length);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressed);

        await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(original);
        await Assert.That(decompressed.Capacity).IsEqualTo(length);
    }

    [Test]
    public async Task GzipCompressionCodec_Decompress_IntoSmallWriter_GrowsAndRoundTrips()
    {
        var codec = new GzipCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("grow the destination ", 5000)));
        var compressedBuffer = new ArrayBufferWriter<byte>();
        codec.Compress(new ReadOnlySequence<byte>(original), compressedBuffer);

        var decompressed = new ArrayBufferWriter<byte>(16);
        codec.Decompress(new ReadOnlySequence<byte>(compressedBuffer.WrittenMemory), decompressed);

        await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(original);
    }

    #endregion

    #region Wrapper Reuse Tests

    [Test]
    public async Task GzipCompressionCodec_AfterFailedCompressAndDecompress_NextBatchesRoundTrip()
    {
        var codec = new GzipCompressionCodec();
        byte[] original = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("reused wrapper ", 300)));

        // A failure part-way through must not leave the per-thread wrappers pointing at the old buffers.
        Action failCompress = () => codec.Compress(new ReadOnlySequence<byte>(original), new ThrowingBufferWriter());
        Action failDecompress = () => codec.Decompress(new ReadOnlySequence<byte>([0x1f, 0x8b, 0x08, 0xff]), new ArrayBufferWriter<byte>());
        await Assert.That(failCompress).Throws<InvalidOperationException>();
        await Assert.That(failDecompress).Throws<Exception>();

        for (int i = 0; i < 3; i++)
        {
            var compressed = new ArrayBufferWriter<byte>();
            codec.Compress(new ReadOnlySequence<byte>(original), compressed);
            var decompressed = new ArrayBufferWriter<byte>();
            codec.Decompress(new ReadOnlySequence<byte>(compressed.WrittenMemory), decompressed);
            await Assert.That(decompressed.WrittenSpan.ToArray()).IsEquivalentTo(original);
        }
    }

    #endregion

    #region Helper Classes

    private sealed class ThrowingBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
            throw new InvalidOperationException("Destination refused the write.");
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            return new byte[Math.Max(sizeHint, 1)];
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            return new byte[Math.Max(sizeHint, 1)];
        }
    }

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
