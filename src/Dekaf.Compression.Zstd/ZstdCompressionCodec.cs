using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Dekaf.Compression.Zstd;

/// <summary>
/// Zstd compression codec using zero-allocation streaming APIs.
/// </summary>
public sealed class ZstdCompressionCodec : ICompressionCodecWithLevel
{
    // Zstd streams in 128 KiB blocks. Output requests must not scale with an arena segment.
    private const int CompressionBlockSize = 128 * 1024;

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

        SequencePosition position = source.Start;
        long remaining = source.Length;

        while (source.TryGet(ref position, out ReadOnlyMemory<byte> segment))
        {
            remaining -= segment.Length;
            bool isFinalBlock = remaining == 0;
            ReadOnlySpan<byte> sourceSpan = segment.Span;

            // Process this segment
            int outputSizeHint = 0;
            while (sourceSpan.Length > 0)
            {
                outputSizeHint = outputSizeHint == 0
                    ? Compressor.GetCompressBound(Math.Min(sourceSpan.Length, CompressionBlockSize))
                    : outputSizeHint;
                Span<byte> destSpan = destination.GetSpan(outputSizeHint);

                OperationStatus status = compressor.WrapStream(sourceSpan, destSpan, out int bytesConsumed, out int bytesWritten, isFinalBlock: false);
                destination.Advance(bytesWritten);
                sourceSpan = sourceSpan[bytesConsumed..];

                if (status == OperationStatus.InvalidData)
                {
                    throw new InvalidOperationException("Zstd compression failed: invalid data");
                }

                if (status == OperationStatus.DestinationTooSmall && bytesConsumed == 0 && bytesWritten == 0)
                {
                    outputSizeHint = GrowDestinationSizeHint(outputSizeHint);
                    continue;
                }

                outputSizeHint = 0;
            }

            // On final segment, finalize the frame
            if (isFinalBlock)
            {
                int flushSizeHint = 64;
                while (true)
                {
                    Span<byte> destSpan = destination.GetSpan(flushSizeHint);
                    OperationStatus status = compressor.WrapStream(ReadOnlySpan<byte>.Empty, destSpan, out _, out int bytesWritten, isFinalBlock: true);
                    destination.Advance(bytesWritten);

                    if (status == OperationStatus.Done)
                    {
                        return;
                    }

                    if (status == OperationStatus.InvalidData)
                    {
                        throw new InvalidOperationException("Zstd compression failed: invalid data");
                    }

                    if (status == OperationStatus.DestinationTooSmall && bytesWritten == 0)
                    {
                        flushSizeHint = GrowDestinationSizeHint(flushSizeHint);
                    }
                }
            }
        }
    }

    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        int windowLogMax = DefaultWindowLogMax;
        if (destination is DetachableBufferWriter { MaxLength: < DetachableBufferWriter.Unlimited } limited)
        {
            // Never below zstd's default: compressors at levels 20 to 22 use windows up to 2^27 even for
            // small batches, and declare no content size when they stream. A limit past 2^27 raises
            // the cap only as far as the platform allows.
            windowLogMax = Math.Min(
                s_platformWindowLogMax,
                Math.Max(DefaultWindowLogMax, CeilingLog2(limited.MaxLength)));
            if (FirstFrameNeedsMoreThan(source, limited.MaxLength, windowLogMax))
            {
                limited.ThrowLimitExceeded();
            }
        }

        Decompressor decompressor = GetDecompressor(windowLogMax);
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

    /// <summary>Decodes the first frame and returns the bytes it wrote.</summary>
    private static long DecompressFrame(Decompressor decompressor, ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        SequencePosition position = source.Start;
        long written = 0;

        while (source.TryGet(ref position, out ReadOnlyMemory<byte> segment))
        {
            ReadOnlySpan<byte> sourceSpan = segment.Span;

            while (sourceSpan.Length > 0)
            {
                Span<byte> destSpan = destination.GetSpan(4096);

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

    // Reads the first frame header (RFC 8878, 3.1.1.1), the only frame a batch is decoded from. A frame
    // whose declared content size passes the limit, or whose window passes both the limit and zstd's
    // default, is refused before the decoder reserves its window, and reported as over the limit rather
    // than as corrupt data.
    private static bool FirstFrameNeedsMoreThan(ReadOnlySequence<byte> source, int maxLength, int windowLogMax)
    {
        Span<byte> header = stackalloc byte[MaximumFrameHeaderSize];

        // Skippable frames (RFC 8878, 3.1.2) carry no data; the first real frame follows them. Each
        // step moves forward by at least 8 bytes, so the walk ends within the source.
        long frameStart = 0;
        while (true)
        {
            int available = (int)Math.Min(source.Length - frameStart, MaximumFrameHeaderSize);
            if (available < 8)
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
            byte windowDescriptor = header[position];
            int windowLog = 10 + (windowDescriptor >> 3);
            long windowBase = 1L << windowLog;
            long windowSize = windowBase + (windowBase >> 3) * (windowDescriptor & 0x07);
            return windowLog > windowLogMax
                || windowSize > Math.Max(maxLength, 1L << DefaultWindowLogMax);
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
            0 => 1,
            1 => 2,
            2 => 4,
            _ => 8
        };
        if (position + contentSizeBytes > length)
        {
            return false;
        }

        ulong contentSize = 0;
        for (int index = contentSizeBytes - 1; index >= 0; index--)
        {
            contentSize = (contentSize << 8) | header[position + index];
        }

        if (contentSizeFlag == 1)
        {
            contentSize += 256;
        }

        // A single-segment frame's window is its content.
        return contentSize > (ulong)maxLength;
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
