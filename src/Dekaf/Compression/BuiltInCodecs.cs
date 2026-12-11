using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Dekaf.Protocol.Records;

namespace Dekaf.Compression;

/// <summary>
/// No compression codec (pass-through).
/// </summary>
public sealed class NoneCompressionCodec : ICompressionCodec
{
    public CompressionType Type => CompressionType.None;

    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        foreach (ReadOnlyMemory<byte> segment in source)
        {
            Span<byte> span = destination.GetSpan(segment.Length);
            segment.Span.CopyTo(span);
            destination.Advance(segment.Length);
        }
    }

    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        foreach (ReadOnlyMemory<byte> segment in source)
        {
            Span<byte> span = destination.GetSpan(segment.Length);
            segment.Span.CopyTo(span);
            destination.Advance(segment.Length);
        }
    }
}

/// <summary>
/// Gzip compression codec.
/// </summary>
public sealed class GzipCompressionCodec : ICompressionCodecWithLevel
{
    private const string InvalidDataMessage = "Invalid Gzip payload.";

    private readonly CompressionLevel _compressionLevel;
#if NET11_0_OR_GREATER
    // The zlib level GZipStream picks for _compressionLevel, so both paths emit the same format and ratio.
    private readonly int _zlibLevel;
#endif

    /// <summary>
    /// Creates a new Gzip compression codec with the specified .NET compression level.
    /// </summary>
    /// <param name="compressionLevel">The .NET CompressionLevel to use. Default is Fastest.</param>
    public GzipCompressionCodec(CompressionLevel compressionLevel = CompressionLevel.Fastest)
    {
        _compressionLevel = compressionLevel;
#if NET11_0_OR_GREATER
        _zlibLevel = ToZlibLevel(compressionLevel);
#endif
    }

    /// <summary>
    /// Creates a new Gzip compression codec with an integer compression level (0-9).
    /// Maps to .NET CompressionLevel: 0 = NoCompression, 1-3 = Fastest, 4-6 = Optimal, 7-9 = SmallestSize.
    /// </summary>
    /// <param name="compressionLevel">The compression level (0-9).</param>
    public GzipCompressionCodec(int compressionLevel)
    {
        if (compressionLevel < 0 || compressionLevel > 9)
        {
            throw new ArgumentOutOfRangeException(
                nameof(compressionLevel),
                $"Gzip compression level must be between 0 and 9, but was {compressionLevel}.");
        }

        _compressionLevel = compressionLevel switch
        {
            0 => CompressionLevel.NoCompression,
            >= 1 and <= 3 => CompressionLevel.Fastest,
            >= 4 and <= 6 => CompressionLevel.Optimal,
            _ =>
#if NETSTANDARD2_0
                CompressionLevel.Optimal
#else
                CompressionLevel.SmallestSize
#endif
        };
#if NET11_0_OR_GREATER
        _zlibLevel = ToZlibLevel(_compressionLevel);
#endif
    }

    public CompressionType Type => CompressionType.Gzip;

    /// <inheritdoc />
    public ICompressionCodec WithCompressionLevel(int compressionLevel)
    {
        return new GzipCompressionCodec(compressionLevel);
    }

#if NET11_0_OR_GREATER
    private static int ToZlibLevel(CompressionLevel compressionLevel)
    {
        return compressionLevel switch
        {
            CompressionLevel.NoCompression => 0,
            CompressionLevel.Fastest => 1,
            CompressionLevel.Optimal => 6,
            CompressionLevel.SmallestSize => 9,
            _ => throw new ArgumentOutOfRangeException(nameof(compressionLevel), compressionLevel, "Unknown compression level."),
        };
    }

    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        using var encoder = new GZipEncoder(_zlibLevel);
        var adapter = new GZipSpanEncoder(encoder);
        SpanCompression.Compress(ref adapter, source, destination);
    }

    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        using var decoder = new GZipDecoder();
        var adapter = new GZipSpanDecoder(decoder);
        SpanCompression.Decompress(ref adapter, source, destination, InvalidDataMessage);
    }

    private readonly struct GZipSpanEncoder(GZipEncoder encoder) : ISpanEncoder
    {
        public OperationStatus Compress(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            out int bytesConsumed,
            out int bytesWritten,
            bool isFinalBlock)
        {
            return encoder.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock);
        }
    }

    private readonly struct GZipSpanDecoder(GZipDecoder decoder) : ISpanDecoder
    {
        private const byte GzipMagic1 = 0x1F;
        private const byte GzipMagic2 = 0x8B;

        public OperationStatus Decompress(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            out int bytesConsumed,
            out int bytesWritten)
        {
            return decoder.Decompress(source, destination, out bytesConsumed, out bytesWritten);
        }

        // Like GZipStream: decode concatenated gzip members, and ignore trailing bytes that do not start one.
        public bool TryStartNextStream(ReadOnlySpan<byte> remaining)
        {
            if (remaining[0] != GzipMagic1 || (remaining.Length > 1 && remaining[1] != GzipMagic2))
            {
                return false;
            }

            decoder.Reset();
            return true;
        }
    }
#else
    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        var outputStream = BufferWriterStream.Rent(destination);
        try
        {
            // Disposing the GZipStream writes the trailer, so it must finish before the wrapper is returned.
            using var gzipStream = new GZipStream(outputStream, _compressionLevel, leaveOpen: true);

            foreach (ReadOnlyMemory<byte> segment in source)
            {
#if NETSTANDARD2_0
                WriteSegment(gzipStream, segment);
#else
                gzipStream.Write(segment.Span);
#endif
            }
        }
        finally
        {
            BufferWriterStream.Return(outputStream);
        }
    }

    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        var inputStream = ReadOnlySequenceStream.Rent(source);
        try
        {
            using var gzipStream = new GZipStream(inputStream, CompressionMode.Decompress, leaveOpen: true);

            CompressionStreamCopy.CopyToBufferWriter(gzipStream, destination);
        }
        finally
        {
            ReadOnlySequenceStream.Return(inputStream);
        }
    }
#endif

#if NETSTANDARD2_0
    private static void WriteSegment(Stream stream, ReadOnlyMemory<byte> segment)
    {
        if (MemoryMarshal.TryGetArray(segment, out ArraySegment<byte> arraySegment) &&
            arraySegment.Array is not null)
        {
            stream.Write(arraySegment.Array, arraySegment.Offset, arraySegment.Count);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(segment.Length);
        try
        {
            segment.Span.CopyTo(rented);
            stream.Write(rented, 0, segment.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
#endif
}

#if !NET11_0_OR_GREATER
// The stream path that net10.0 and netstandard2.0 use for Gzip; net11.0 uses SpanCompression.
internal static class CompressionStreamCopy
{
    private const int BufferSize = 8192;

#if !NETSTANDARD2_0
    // Below this much free room, read into a stack probe instead of the writer.
    private const int MinimumReadSize = 256;
#endif

    internal static void CopyToBufferWriter(Stream source, IBufferWriter<byte> destination)
    {
#if NETSTANDARD2_0
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                int bytesRead = source.Read(buffer, 0, buffer.Length);
                if (bytesRead == 0)
                {
                    break;
                }

                buffer.AsSpan(0, bytesRead).CopyTo(destination.GetSpan(bytesRead));
                destination.Advance(bytesRead);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
#else
        // Fill the room the writer already has before asking it to grow. With little room left, read
        // into a small stack probe first: the stream's end then never forces a grow-and-copy of the
        // whole output just to learn that nothing more is coming, and a short tail that fits the room
        // left still lands without one.
        Span<byte> probe = stackalloc byte[MinimumReadSize];
        int room = destination.GetSpan().Length;
        while (true)
        {
            if (room >= MinimumReadSize)
            {
                Span<byte> span = destination.GetSpan();
                int bytesRead = source.Read(span);
                if (bytesRead == 0)
                {
                    break;
                }

                destination.Advance(bytesRead);
                room = span.Length - bytesRead;
                continue;
            }

            int probed = source.Read(probe);
            if (probed == 0)
            {
                break;
            }

            Span<byte> target = probed <= room ? destination.GetSpan() : destination.GetSpan(BufferSize);
            probe.Slice(0, probed).CopyTo(target);
            destination.Advance(probed);
            room = target.Length - probed;
        }
#endif
    }
}

/// <summary>
/// Stream wrapper for IBufferWriter.
/// </summary>
internal sealed class BufferWriterStream : Stream
{
    // Single-slot cache: a nested rent allocates another wrapper instead of sharing live state.
    [ThreadStatic]
    private static BufferWriterStream? s_threadCachedStream;

    private IBufferWriter<byte>? _writer;

    public BufferWriterStream(IBufferWriter<byte> writer)
    {
        _writer = writer;
    }

    /// <summary>Takes this thread's cached wrapper, or allocates one, writing to <paramref name="writer"/>.</summary>
    internal static BufferWriterStream Rent(IBufferWriter<byte> writer)
    {
        BufferWriterStream? stream = s_threadCachedStream;
        if (stream is null)
        {
            return new BufferWriterStream(writer);
        }

        s_threadCachedStream = null;
        stream._writer = writer;
        return stream;
    }

    /// <summary>Drops the writer reference and caches <paramref name="stream"/> for this thread's next batch.</summary>
    internal static void Return(BufferWriterStream stream)
    {
        stream._writer = null;
        s_threadCachedStream = stream;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get
        {
            throw new NotSupportedException();
        }
        set
        {
            throw new NotSupportedException();
        }
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        IBufferWriter<byte> writer = _writer!;
        Span<byte> span = writer.GetSpan(count);
        buffer.AsSpan(offset, count).CopyTo(span);
        writer.Advance(count);
    }

#if !NETSTANDARD2_0
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        IBufferWriter<byte> writer = _writer!;
        Span<byte> span = writer.GetSpan(buffer.Length);
        buffer.CopyTo(span);
        writer.Advance(buffer.Length);
    }
#endif
}

/// <summary>
/// Stream wrapper for ReadOnlySequence.
/// </summary>
internal sealed class ReadOnlySequenceStream : Stream
{
    // Single-slot cache: a nested rent allocates another wrapper instead of sharing live state.
    [ThreadStatic]
    private static ReadOnlySequenceStream? s_threadCachedStream;

    private ReadOnlySequence<byte> _sequence;
    private SequencePosition _position;

    // Fetched batches are almost always one segment: read it by offset, without slicing the sequence.
    private ReadOnlyMemory<byte> _singleSegment;
    private int _singleSegmentOffset;
    private bool _isSingleSegment;

    public ReadOnlySequenceStream(ReadOnlySequence<byte> sequence)
    {
        Reset(sequence);
    }

    /// <summary>Takes this thread's cached wrapper, or allocates one, reading <paramref name="sequence"/>.</summary>
    internal static ReadOnlySequenceStream Rent(ReadOnlySequence<byte> sequence)
    {
        ReadOnlySequenceStream? stream = s_threadCachedStream;
        if (stream is null)
        {
            return new ReadOnlySequenceStream(sequence);
        }

        s_threadCachedStream = null;
        stream.Reset(sequence);
        return stream;
    }

    /// <summary>Drops the sequence reference and caches <paramref name="stream"/> for this thread's next batch.</summary>
    internal static void Return(ReadOnlySequenceStream stream)
    {
        stream.Reset(default);
        s_threadCachedStream = stream;
    }

    private void Reset(ReadOnlySequence<byte> sequence)
    {
        _sequence = sequence;
        _position = sequence.Start;
        _isSingleSegment = sequence.IsSingleSegment;
        _singleSegment = _isSingleSegment ? sequence.First : default;
        _singleSegmentOffset = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _sequence.Length;
    public override long Position
    {
        get
        {
            return _isSingleSegment
                ? _singleSegmentOffset
                : _sequence.Slice(_sequence.Start, _position).Length;
        }
        set
        {
            throw new NotSupportedException();
        }
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadCore(buffer.AsSpan(offset, count));
    }

#if !NETSTANDARD2_0
    public override int Read(Span<byte> buffer)
    {
        return ReadCore(buffer);
    }
#endif

    private int ReadCore(Span<byte> buffer)
    {
        if (_isSingleSegment)
        {
            ReadOnlySpan<byte> remainingSpan = _singleSegment.Span.Slice(_singleSegmentOffset);
            int count = Math.Min(buffer.Length, remainingSpan.Length);
            remainingSpan.Slice(0, count).CopyTo(buffer);
            _singleSegmentOffset += count;
            return count;
        }

        ReadOnlySequence<byte> remaining = _sequence.Slice(_position);
        if (remaining.IsEmpty)
        {
            return 0;
        }

        int toRead = (int)Math.Min(buffer.Length, remaining.Length);
        remaining.Slice(0, toRead).CopyTo(buffer);
        _position = _sequence.GetPosition(toRead, _position);
        return toRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}
#endif
