using System.Buffers;
using System.IO.Compression;
using System.Text;
using Dekaf.Compression;
using Dekaf.Compression.Brotli;

namespace Dekaf.Tests.Unit.Compression;

/// <summary>
/// Gzip and Brotli codecs must stay interchangeable with <see cref="GZipStream"/> and <see cref="BrotliStream"/>:
/// each reads the other's output, at every level, from any segmentation of the input.
/// </summary>
public class StreamCompatibleCodecTests
{
    public enum Format
    {
        Gzip,
        Brotli
    }

    private static readonly byte[] s_payload = CreatePayload(200_000);

    [Test]
    [MatrixDataSource]
    public async Task Compress_OutputDecodesWithFrameworkStream(
        [Matrix(Format.Gzip, Format.Brotli)] Format format,
        [Matrix(CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize)] CompressionLevel level)
    {
        ICompressionCodec codec = CreateCodec(format, level);

        byte[] compressed = Compress(codec, new ReadOnlySequence<byte>(s_payload));

        await Assert.That(StreamDecompress(format, compressed)).IsEquivalentTo(s_payload);
    }

    [Test]
    [MatrixDataSource]
    public async Task Decompress_FrameworkStreamOutput_RoundTrips(
        [Matrix(Format.Gzip, Format.Brotli)] Format format,
        [Matrix(CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize)] CompressionLevel level)
    {
        byte[] compressed = StreamCompress(format, level, s_payload);

        byte[] decompressed = Decompress(CreateCodec(format, CompressionLevel.Fastest), new ReadOnlySequence<byte>(compressed));

        await Assert.That(decompressed).IsEquivalentTo(s_payload);
    }

    [Test]
    [Arguments(CompressionLevel.NoCompression)]
    [Arguments(CompressionLevel.Fastest)]
    [Arguments(CompressionLevel.Optimal)]
    [Arguments(CompressionLevel.SmallestSize)]
    public async Task Brotli_Compress_MatchesBrotliStreamOutput(CompressionLevel level)
    {
        byte[] compressed = Compress(new BrotliCompressionCodec(level), new ReadOnlySequence<byte>(s_payload));

        await Assert.That(compressed).IsEquivalentTo(StreamCompress(Format.Brotli, level, s_payload));
    }

    [Test]
    [Arguments(CompressionLevel.NoCompression)]
    [Arguments(CompressionLevel.Fastest)]
    [Arguments(CompressionLevel.Optimal)]
    [Arguments(CompressionLevel.SmallestSize)]
    public async Task Gzip_Compress_WritesGZipStreamHeader(CompressionLevel level)
    {
        // The header's extra-flags byte records the zlib level, so it pins the level mapping.
        byte[] compressed = Compress(new GzipCompressionCodec(level), new ReadOnlySequence<byte>(s_payload));
        byte[] expected = StreamCompress(Format.Gzip, level, s_payload);

        await Assert.That(compressed.AsSpan(0, 10).ToArray()).IsEquivalentTo(expected.AsSpan(0, 10).ToArray());
    }

    [Test]
    [Arguments(Format.Gzip)]
    [Arguments(Format.Brotli)]
    public async Task Decompress_OneByteSegments_RoundTrips(Format format)
    {
        ICompressionCodec codec = CreateCodec(format, CompressionLevel.Fastest);
        byte[] payload = s_payload.AsSpan(0, 20_000).ToArray();
        byte[] compressed = Compress(codec, new ReadOnlySequence<byte>(payload));

        byte[] decompressed = Decompress(codec, Split(compressed, segmentLength: 1));

        await Assert.That(decompressed).IsEquivalentTo(payload);
    }

    [Test]
    [Arguments(Format.Gzip)]
    [Arguments(Format.Brotli)]
    public async Task Compress_ManySegmentsWithEmptyOnes_RoundTrips(Format format)
    {
        ICompressionCodec codec = CreateCodec(format, CompressionLevel.Fastest);
        ReadOnlySequence<byte> source = Split(s_payload, segmentLength: 7_001, emptyEvery: 3);

        byte[] compressed = Compress(codec, source);

        await Assert.That(StreamDecompress(format, compressed)).IsEquivalentTo(s_payload);
    }

    [Test]
    [Arguments(Format.Gzip)]
    [Arguments(Format.Brotli)]
    public async Task Compress_IntoOneByteWriter_GrowsAndRoundTrips(Format format)
    {
        ICompressionCodec codec = CreateCodec(format, CompressionLevel.Fastest);
        var destination = new ArrayBufferWriter<byte>(1);

        codec.Compress(new ReadOnlySequence<byte>(s_payload), destination);

        await Assert.That(StreamDecompress(format, destination.WrittenSpan.ToArray())).IsEquivalentTo(s_payload);
    }

    [Test]
    [Arguments(Format.Gzip, 1)]
    [Arguments(Format.Gzip, 64)]
    [Arguments(Format.Brotli, 1)]
    [Arguments(Format.Brotli, 64)]
    public async Task Decompress_TruncatedInput_YieldsWhatTheFrameworkStreamYields(Format format, int truncatedBytes)
    {
        byte[] compressed = StreamCompress(format, CompressionLevel.Fastest, s_payload);
        byte[] truncated = compressed.AsSpan(0, compressed.Length - truncatedBytes).ToArray();

        byte[] decompressed = Decompress(CreateCodec(format, CompressionLevel.Fastest), new ReadOnlySequence<byte>(truncated));

        await Assert.That(decompressed).IsEquivalentTo(StreamDecompress(format, truncated));
    }

    [Test]
    [Arguments(Format.Gzip)]
    [Arguments(Format.Brotli)]
    public async Task Decompress_TrailingBytesAfterStream_AreIgnored(Format format)
    {
        byte[] compressed = StreamCompress(format, CompressionLevel.Fastest, "trailing"u8.ToArray());
        byte[] withTrailer = [.. compressed, 0x00, 0x01, 0x02];

        byte[] decompressed = Decompress(CreateCodec(format, CompressionLevel.Fastest), new ReadOnlySequence<byte>(withTrailer));

        await Assert.That(Encoding.UTF8.GetString(decompressed)).IsEqualTo("trailing");
    }

    [Test]
    [Arguments(1, 0)]
    [Arguments(1, 1)]
    [Arguments(2, 0)]
    public async Task Gzip_Decompress_TrailerStartingWithFirstMagicByte_IsIgnoredAcrossSegments(
        int segmentLength,
        int emptyEvery)
    {
        // 0x1F alone does not start a gzip member: the next byte decides, even in another segment.
        byte[] compressed = StreamCompress(Format.Gzip, CompressionLevel.Fastest, "trailing"u8.ToArray());
        byte[] withTrailer = [.. compressed, 0x1F, 0x00];

        byte[] decompressed = Decompress(new GzipCompressionCodec(), Split(withTrailer, segmentLength, emptyEvery));

        await Assert.That(Encoding.UTF8.GetString(decompressed)).IsEqualTo("trailing");
    }

    [Test]
    [Arguments(1)]
    [Arguments(5)]
    public async Task Gzip_Decompress_ConcatenatedMembers_DecodesEveryMember(int segmentLength)
    {
        byte[] first = StreamCompress(Format.Gzip, CompressionLevel.Fastest, "first member, "u8.ToArray());
        byte[] second = StreamCompress(Format.Gzip, CompressionLevel.Optimal, "second member"u8.ToArray());
        byte[] concatenated = [.. first, .. second];

        byte[] decompressed = Decompress(new GzipCompressionCodec(), Split(concatenated, segmentLength));

        await Assert.That(Encoding.UTF8.GetString(decompressed)).IsEqualTo("first member, second member");
    }

    [Test]
    [Arguments(Format.Gzip)]
    [Arguments(Format.Brotli)]
    public async Task Decompress_CorruptPayload_ThrowsInvalidData(Format format)
    {
        byte[] corrupt = StreamCompress(format, CompressionLevel.Fastest, s_payload);
        corrupt.AsSpan(12, 32).Fill(0xFF);

        await Assert.That(() => Decompress(CreateCodec(format, CompressionLevel.Fastest), new ReadOnlySequence<byte>(corrupt)))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task Brotli_UnknownCompressionLevel_Throws()
    {
        await Assert.That(() => new BrotliCompressionCodec((CompressionLevel)42))
            .Throws<ArgumentOutOfRangeException>();
    }

    private static ICompressionCodec CreateCodec(Format format, CompressionLevel level)
    {
        return format == Format.Gzip ? new GzipCompressionCodec(level) : new BrotliCompressionCodec(level);
    }

    private static byte[] Compress(ICompressionCodec codec, ReadOnlySequence<byte> source)
    {
        var destination = new ArrayBufferWriter<byte>();
        codec.Compress(source, destination);
        return destination.WrittenSpan.ToArray();
    }

    private static byte[] Decompress(ICompressionCodec codec, ReadOnlySequence<byte> source)
    {
        var destination = new ArrayBufferWriter<byte>();
        codec.Decompress(source, destination);
        return destination.WrittenSpan.ToArray();
    }

    private static byte[] StreamCompress(Format format, CompressionLevel level, byte[] data)
    {
        using var output = new MemoryStream();
        using (Stream stream = format == Format.Gzip
                   ? new GZipStream(output, level, leaveOpen: true)
                   : new BrotliStream(output, level, leaveOpen: true))
        {
            stream.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] StreamDecompress(Format format, byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using Stream stream = format == Format.Gzip
            ? new GZipStream(input, CompressionMode.Decompress)
            : new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static ReadOnlySequence<byte> Split(byte[] data, int segmentLength, int emptyEvery = 0)
    {
        var first = new Segment(ReadOnlyMemory<byte>.Empty, 0);
        Segment last = first;
        int count = 0;
        for (int offset = 0; offset < data.Length; offset += segmentLength)
        {
            if (emptyEvery > 0 && ++count % emptyEvery == 0)
            {
                last = last.Append(ReadOnlyMemory<byte>.Empty);
            }

            last = last.Append(data.AsMemory(offset, Math.Min(segmentLength, data.Length - offset)));
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private static byte[] CreatePayload(int length)
    {
        // Text with some random runs: compressible, but not trivially.
        byte[] data = new byte[length];
        var random = new Random(4962);
        byte[] text = Encoding.UTF8.GetBytes("""{"id":12345,"name":"stream-compatible","payload":"lorem ipsum dolor sit amet"}""");
        for (int i = 0; i < length; i++)
        {
            data[i] = i % 1024 < 128 ? (byte)random.Next(256) : text[i % text.Length];
        }

        return data;
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
