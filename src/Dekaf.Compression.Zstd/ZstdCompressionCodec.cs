using System.Buffers;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;
using ZstdSharp;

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

    [ThreadStatic]
    private static Decompressor? s_decompressor;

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
        Decompressor decompressor = GetDecompressor();

        SequencePosition position = source.Start;

        while (source.TryGet(ref position, out ReadOnlyMemory<byte> segment))
        {
            ReadOnlySpan<byte> sourceSpan = segment.Span;

            while (sourceSpan.Length > 0)
            {
                Span<byte> destSpan = destination.GetSpan(4096);

                OperationStatus status = decompressor.UnwrapStream(sourceSpan, destSpan, out int bytesConsumed, out int bytesWritten);
                destination.Advance(bytesWritten);
                sourceSpan = sourceSpan[bytesConsumed..];

                if (status == OperationStatus.Done)
                {
                    return;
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

    private static Decompressor GetDecompressor()
    {
        Decompressor? decompressor = s_decompressor;
        if (decompressor is null)
        {
            decompressor = new Decompressor();
            s_decompressor = decompressor;
            return decompressor;
        }

        decompressor.ResetStream();
        return decompressor;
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
