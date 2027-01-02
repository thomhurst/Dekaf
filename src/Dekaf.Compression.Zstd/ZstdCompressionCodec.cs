using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Dekaf.Compression.Zstd;

/// <summary>
/// Zstd compression codec: contiguous batches in one call, other input through the zero-allocation streaming APIs.
/// </summary>
public sealed class ZstdCompressionCodec : ICompressionCodecWithLevel
{
    // Zstd streams in 128 KiB blocks. Output requests must not scale with an arena segment.
    private const int CompressionBlockSize = 128 * 1024;

    // The output each streaming decode step asks for when a batch cannot be decoded in one call.
    private const int DecompressionChunkSize = 16 * 1024;

    [ThreadStatic]
    private static Compressor? s_compressor;

    [ThreadStatic]
    private static int s_compressorLevel;

    // The decoder allocates a frame's declared window and writes its output through it, so a window
    // holds as much native memory as the frame decoded, up to the window's size. zstd's own default
    // caps it at 2^27 (128 MiB), which every frame from a standard compressor fits. A batch limit past
    // 2^27 raises the cap to match; a smaller limit keeps the default, since output is capped by the
    // limit anyway.
    private const int DefaultWindowLogMax = 27;

    // The most a thread's cached decoder may have decoded in its last batch and still be kept. The
    // decoder touches only as much of its window as it writes, so after a batch it holds at most that
    // much memory whatever the window (levels 20 to 22 declare up to 128 MiB). 32 MiB keeps reuse for
    // large legitimate batches; after a larger batch, or one that failed at the limit, the decoder is
    // disposed rather than left holding up to the batch limit on the thread.
    private const long RetainedDecodedBytes = 1L << 25;
    private const int MaximumFrameHeaderSize = 18;
    private const uint FrameMagic = 0xFD2FB528;
    private const uint SkippableFrameMagic = 0x184D2A50;

    // zstd's largest window log for the process: 30 for a 32-bit one, 31 for a 64-bit one.
    private static readonly int s_platformWindowLogMax = IntPtr.Size == 4 ? 30 : 31;

    [ThreadStatic]
    private static Decompressor? s_decompressor;

    [ThreadStatic]
    private static int s_decompressorWindowLogMax;

    private readonly int _compressionLevel;

    /// <summary>
    /// Creates a new Zstd compression codec with the specified compression level.
    /// </summary>
    /// <param name="compressionLevel">The compression level (1-22). Default is 3.</param>
    public ZstdCompressionCodec(int compressionLevel = 3)
    {
        if (compressionLevel < 1 || compressionLevel > 22)
        {
            throw new ArgumentOutOfRangeException(
                nameof(compressionLevel),
                $"Zstd compression level must be between 1 and 22, but was {compressionLevel}.");
        }

        _compressionLevel = compressionLevel;
    }

    public CompressionType Type => CompressionType.Zstd;

    /// <inheritdoc />
    public ICompressionCodec WithCompressionLevel(int compressionLevel)
    {
        return new ZstdCompressionCodec(compressionLevel);
    }

    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        Compressor compressor = GetCompressor(_compressionLevel);
        if (source.IsSingleSegment && TryCompressSingleSegment(compressor, source.FirstSpan, destination))
        {
            return;
        }

        SequencePosition position = source.Start;
        long remaining = source.Length;
        ReadOnlySpan<byte> sourceSpan = default;
        bool isFinalBlock = remaining == 0;
        int outputSizeHint = 0;

        while (true)
        {
            if (sourceSpan.IsEmpty && !isFinalBlock)
            {
                if (!source.TryGet(ref position, out ReadOnlyMemory<byte> segment))
                {
                    throw new InvalidOperationException("Zstd compression failed: source ended early");
                }

                remaining -= segment.Length;
                isFinalBlock = remaining == 0;
                sourceSpan = segment.Span;
                continue;
            }

            outputSizeHint = outputSizeHint == 0
                ? Compressor.GetCompressBound(Math.Min(sourceSpan.Length, CompressionBlockSize))
                : outputSizeHint;
            Span<byte> destSpan = destination.GetSpan(outputSizeHint);

            // The final segment ends the frame as it goes, so no separate empty flush follows it.
            OperationStatus status = compressor.WrapStream(sourceSpan, destSpan, out int bytesConsumed, out int bytesWritten, isFinalBlock);
            destination.Advance(bytesWritten);
            sourceSpan = sourceSpan[bytesConsumed..];

            if (status == OperationStatus.Done && isFinalBlock && sourceSpan.IsEmpty)
            {
                return;
            }

            if (status == OperationStatus.InvalidData)
            {
                throw new InvalidOperationException("Zstd compression failed: invalid data");
            }

            outputSizeHint = status == OperationStatus.DestinationTooSmall && bytesConsumed == 0 && bytesWritten == 0
                ? GrowDestinationSizeHint(outputSizeHint)
                : 0;
        }
    }

    // One call compresses a contiguous batch straight into the destination and records the content
    // size in the frame header. A batch up to a block asks for its bound, so it always fits; a larger
    // one compresses into the room the destination already has, which the producer sizes from the
    // topic's compression ratio. When that room runs out, the frame is compressed again by streaming.
    private static bool TryCompressSingleSegment(Compressor compressor, ReadOnlySpan<byte> source, IBufferWriter<byte> destination)
    {
        Span<byte> destSpan = destination.GetSpan(Compressor.GetCompressBound(Math.Min(source.Length, CompressionBlockSize)));
        if (!compressor.TryWrap(source, destSpan, out int written))
        {
            compressor.ResetStream();
            return false;
        }

        destination.Advance(written);
        return true;
    }

    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        int windowLogMax = DefaultWindowLogMax;

        // The most a declared content size may reserve up front for a one-call decode. Without a limit
        // on the destination, a small frame must not reserve more than a decoder may keep on its say-so.
        long singleCallLimit = RetainedDecodedBytes;
        bool hasHeader = TryReadFirstFrameHeader(source, out long contentSize, out int windowLog, out long windowSize);
        if (destination is DetachableBufferWriter { MaxLength: < DetachableBufferWriter.Unlimited } limited)
        {
            // Never below zstd's default: compressors at levels 20 to 22 use windows up to 2^27 even for
            // small batches, and declare no content size when they stream. A limit past 2^27 raises
            // the cap only as far as the platform allows.
            windowLogMax = Math.Min(
                s_platformWindowLogMax,
                Math.Max(DefaultWindowLogMax, CeilingLog2(limited.MaxLength)));
            if (hasHeader && FrameNeedsMoreThan(limited.MaxLength, windowLogMax, contentSize, windowLog, windowSize))
            {
                limited.ThrowLimitExceeded();
            }

            singleCallLimit = limited.MaxLength;
        }

        Decompressor decompressor = GetDecompressor(windowLogMax);
        if (source.IsSingleSegment
            && contentSize >= 0
            && contentSize <= singleCallLimit
            && TryDecompressSingleSegment(decompressor, source.FirstSpan, (int)contentSize, destination))
        {
            // One call decodes straight into the destination and reserves no window, so the decoder
            // holds no more memory than before and stays cached.
            return;
        }

        bool keep = false;
        try
        {
            keep = DecompressFrame(decompressor, source, destination) <= RetainedDecodedBytes;
        }
        finally
        {
            if (!keep)
            {
                s_decompressor = null;
                decompressor.Dispose();
            }
        }
    }

    // Decodes a contiguous batch whose first frame declares its content size in one call, into exactly
    // that many bytes. Anything else (output from later frames past that size, trailing bytes, or a
    // corrupt frame) falls back to the streaming decode, so results and errors stay the same.
    private static bool TryDecompressSingleSegment(Decompressor decompressor, ReadOnlySpan<byte> source, int contentSize, IBufferWriter<byte> destination)
    {
        Span<byte> destSpan = destination.GetSpan(contentSize)[..contentSize];
        bool decoded;
        int written;
        try
        {
            decoded = decompressor.TryUnwrap(source, destSpan, out written);
        }
        catch (ZstdException)
        {
            decoded = false;
            written = 0;
        }

        if (!decoded)
        {
            decompressor.ResetStream();
            return false;
        }

        destination.Advance(written);
        return true;
    }

    /// <summary>Decodes the frames in the source and returns the bytes it wrote.</summary>
    private static long DecompressFrame(Decompressor decompressor, ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        SequencePosition position = source.Start;
        long written = 0;

        while (source.TryGet(ref position, out ReadOnlyMemory<byte> segment))
        {
            ReadOnlySpan<byte> sourceSpan = segment.Span;

            while (sourceSpan.Length > 0)
            {
                Span<byte> destSpan = destination.GetSpan(DecompressionChunkSize);

                OperationStatus status = decompressor.UnwrapStream(sourceSpan, destSpan, out int bytesConsumed, out int bytesWritten);
                destination.Advance(bytesWritten);
                written += bytesWritten;
                sourceSpan = sourceSpan[bytesConsumed..];

                if (status == OperationStatus.Done)
                {
                    return written;
                }

                if (status == OperationStatus.InvalidData)
                {
                    throw new InvalidDataException("Zstd decompression failed: invalid data");
                }

                // NeedMoreData or DestinationTooSmall: continue with next iteration
            }
        }

        throw new InvalidDataException("Zstd decompression failed: incomplete frame");
    }

    private static Compressor GetCompressor(int compressionLevel)
    {
        Compressor? compressor = s_compressor;
        if (compressor is null || s_compressorLevel != compressionLevel)
        {
            compressor?.Dispose();
            compressor = new Compressor(compressionLevel);
            s_compressor = compressor;
            s_compressorLevel = compressionLevel;
            return compressor;
        }

        compressor.ResetStream();
        return compressor;
    }

    private static Decompressor GetDecompressor(int windowLogMax)
    {
        Decompressor? decompressor = s_decompressor;
        if (decompressor is null)
        {
            decompressor = new Decompressor();
            s_decompressor = decompressor;
            s_decompressorWindowLogMax = DefaultWindowLogMax;
        }
        else
        {
            decompressor.ResetStream();
        }

        // A session reset keeps parameters, so set the cap only when it changes.
        if (s_decompressorWindowLogMax != windowLogMax)
        {
            decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, windowLogMax);
            s_decompressorWindowLogMax = windowLogMax;
        }

        return decompressor;
    }

    private static int CeilingLog2(int value)
    {
        int log = 0;
        while (log < 31 && (1L << log) < value)
        {
            log++;
        }

        return log;
    }

    // A frame whose declared content size passes the limit, or whose window passes both the limit and
    // zstd's default, is refused before the decoder reserves its window, and reported as over the
    // limit rather than as corrupt data.
    private static bool FrameNeedsMoreThan(int maxLength, int windowLogMax, long contentSize, int windowLog, long windowSize)
    {
        if (windowLog == 0)
        {
            // A single-segment frame's window is its content.
            return contentSize > maxLength;
        }

        return windowLog > windowLogMax
            || windowSize > Math.Max(maxLength, 1L << DefaultWindowLogMax);
    }

    // Reads the first frame header (RFC 8878, 3.1.1.1), which sizes the decode and its limits. The
    // content size is -1 when the header declares none or is cut short, and saturates at long's range. A
    // single-segment frame has no window descriptor, so its window log and size are 0.
    private static bool TryReadFirstFrameHeader(ReadOnlySequence<byte> source, out long contentSize, out int windowLog, out long windowSize)
    {
        contentSize = -1;
        windowLog = 0;
        windowSize = 0;
        Span<byte> header = stackalloc byte[MaximumFrameHeaderSize];

        // Skippable frames (RFC 8878, 3.1.2) carry no data; the first real frame follows them. Each
        // step moves forward by at least 8 bytes, so the walk ends within the source.
        long frameStart = 0;
        while (true)
        {
            // A skippable frame can declare up to 4 GiB, so what is left can be below int's range.
            long remaining = source.Length - frameStart;
            if (remaining < 8)
            {
                break;
            }

            source.Slice(frameStart, 8).CopyTo(header);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(header) & 0xFFFFFFF0) != SkippableFrameMagic)
            {
                break;
            }

            frameStart += 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        }

        if (frameStart >= source.Length)
        {
            return false;
        }

        int length = (int)Math.Min(source.Length - frameStart, MaximumFrameHeaderSize);
        source.Slice(frameStart, length).CopyTo(header);
        if (length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(header) != FrameMagic)
        {
            return false;
        }

        byte descriptor = header[4];
        int contentSizeFlag = descriptor >> 6;
        bool singleSegment = (descriptor & 0x20) != 0;
        int position = 5;
        if (!singleSegment)
        {
            byte windowDescriptor = header[position++];
            windowLog = 10 + (windowDescriptor >> 3);
            long windowBase = 1L << windowLog;
            windowSize = windowBase + (windowBase >> 3) * (windowDescriptor & 0x07);
        }

        position += (descriptor & 0x03) switch
        {
            0 => 0,
            1 => 1,
            2 => 2,
            _ => 4
        };
        int contentSizeBytes = contentSizeFlag switch
        {
            0 => singleSegment ? 1 : 0,
            1 => 2,
            2 => 4,
            _ => 8
        };
        if (contentSizeBytes == 0 || position + contentSizeBytes > length)
        {
            return true;
        }

        ulong declared = 0;
        for (int index = contentSizeBytes - 1; index >= 0; index--)
        {
            declared = (declared << 8) | header[position + index];
        }

        if (contentSizeFlag == 1)
        {
            declared += 256;
        }

        contentSize = declared > long.MaxValue ? long.MaxValue : (long)declared;
        return true;
    }

    private static int GrowDestinationSizeHint(int sizeHint)
    {
        if (sizeHint <= 0)
        {
            return 256;
        }

        return sizeHint >= int.MaxValue / 2
            ? int.MaxValue
            : sizeHint * 2;
    }
}

internal static class ZstdModuleInit
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries")]
    internal static void Register()
    {
        CompressionCodecRegistry.Default.AddZstd();
    }
}

/// <summary>
/// Extension methods for configuring Zstd compression on the producer builder.
/// </summary>
public static class ZstdProducerBuilderExtensions
{
    /// <summary>
    /// Configures the producer to use Zstd compression.
    /// </summary>
    public static ProducerBuilder<TKey, TValue> UseZstdCompression<TKey, TValue>(this ProducerBuilder<TKey, TValue> builder)
    {
        return builder.UseCompression(CompressionType.Zstd);
    }
}

/// <summary>
/// Extension methods for registering Zstd compression.
/// </summary>
public static class ZstdCompressionExtensions
{
    /// <summary>
    /// Registers the Zstd compression codec with the specified compression level.
    /// </summary>
    /// <param name="registry">The compression codec registry.</param>
    /// <param name="compressionLevel">The compression level to use (1-22). Default is 3.</param>
    /// <returns>The registry for fluent chaining.</returns>
    public static CompressionCodecRegistry AddZstd(this CompressionCodecRegistry registry, int compressionLevel = 3)
    {
        registry.Register(new ZstdCompressionCodec(compressionLevel));
        return registry;
    }

    /// <summary>
    /// Registers the Zstd compression codec, using the registry's default compression level if available.
    /// If no explicit level is provided, falls back to <see cref="CompressionCodecRegistry.DefaultCompressionLevel"/>,
    /// then to Zstd's default (3).
    /// </summary>
    /// <param name="registry">The compression codec registry.</param>
    /// <param name="compressionLevel">The compression level (1-22). Null uses the registry default or codec default (3).</param>
    /// <returns>The registry for fluent chaining.</returns>
    public static CompressionCodecRegistry AddZstdWithLevel(this CompressionCodecRegistry registry, int? compressionLevel = null)
    {
        int? level = compressionLevel ?? registry.DefaultCompressionLevel;

        if (level.HasValue)
        {
            if (level.Value < 1 || level.Value > 22)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(compressionLevel),
                    $"Zstd compression level must be between 1 and 22, but was {level.Value}.");
            }

            registry.Register(new ZstdCompressionCodec(level.Value));
        }
        else
        {
            registry.Register(new ZstdCompressionCodec());
        }

        return registry;
    }
}
