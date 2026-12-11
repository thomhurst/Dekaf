using System.Buffers;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;

namespace Dekaf.Compression.Lz4;

/// <summary>
/// LZ4 compression codec using LZ4 frame format (LZ4F).
/// Kafka requires LZ4 frame format (magic: 0x04 0x22 0x4D 0x18), not raw block format.
/// </summary>
public sealed class Lz4CompressionCodec : ICompressionCodecWithLevel
{
    [ThreadStatic]
    private static ExceptionTrackingBufferWriter? s_threadDecompressionDestination;

    private readonly LZ4Level _compressionLevel;

    /// <summary>
    /// Creates a new LZ4 compression codec with the specified compression level.
    /// </summary>
    /// <param name="compressionLevel">The compression level to use. Default is LZ4Level.L00_FAST.</param>
    public Lz4CompressionCodec(LZ4Level compressionLevel = LZ4Level.L00_FAST)
    {
        // Kafka does not support dependent-block compression (block linking), so every frame this
        // codec writes uses independent blocks.
        _compressionLevel = compressionLevel;
    }

    /// <inheritdoc />
    public CompressionType Type => CompressionType.Lz4;

    /// <inheritdoc />
    public ICompressionCodec WithCompressionLevel(int compressionLevel)
    {
        return CreateWithLevel(compressionLevel);
    }

    internal static Lz4CompressionCodec CreateWithLevel(int compressionLevel)
    {
        if (compressionLevel < 0 || compressionLevel > 12)
        {
            throw new ArgumentOutOfRangeException(
                nameof(compressionLevel),
                $"LZ4 compression level must be between 0 and 12, but was {compressionLevel}.");
        }

        LZ4Level level = compressionLevel switch
        {
            0 => LZ4Level.L00_FAST,
            1 => LZ4Level.L03_HC,
            2 => LZ4Level.L04_HC,
            3 => LZ4Level.L05_HC,
            4 => LZ4Level.L06_HC,
            5 => LZ4Level.L07_HC,
            6 => LZ4Level.L08_HC,
            7 => LZ4Level.L09_HC,
            8 => LZ4Level.L10_OPT,
            9 => LZ4Level.L11_OPT,
            _ => LZ4Level.L12_MAX
        };
        return new Lz4CompressionCodec(level);
    }

    /// <inheritdoc />
    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        Lz4IndependentBlockFrame.Encode(source, destination, _compressionLevel);
    }

    /// <inheritdoc />
    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        if (source.IsSingleSegment && Lz4IndependentBlockFrame.TryDecode(source.FirstSpan, destination))
        {
            return;
        }

        DecompressGeneral(source, destination);
    }

    // Frames the independent-block reader does not handle: multi-segment input, chained blocks,
    // larger blocks, content checksums, dictionaries and malformed headers.
    private static void DecompressGeneral(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        ExceptionTrackingBufferWriter trackedDestination = GetTrackedDestination(destination);
        try
        {
            using K4os.Compression.LZ4.Streams.Frames.ByteSequenceLZ4FrameReader reader = LZ4Frame.Decode(source);
            reader.CopyTo(trackedDestination);
        }
        catch (ArgumentException exception) when (!trackedDestination.DestinationThrewArgumentException)
        {
            throw new InvalidDataException("Invalid LZ4 payload.", exception);
        }
        catch (InvalidOperationException exception) when (!trackedDestination.DestinationThrewInvalidOperationException)
        {
            throw new InvalidDataException("Invalid LZ4 payload.", exception);
        }
        catch (NotImplementedException exception) when (!trackedDestination.DestinationThrewNotImplementedException)
        {
            // K4os throws NotImplementedException for valid-but-unsupported frame
            // features (e.g. the DictID flag); surface those as corrupt-payload
            // errors so hostile data cannot escape the codec with an unexpected type.
            throw new InvalidDataException("LZ4 frame uses an unsupported feature.", exception);
        }
        finally
        {
            trackedDestination.Release();
        }
    }

    private static ExceptionTrackingBufferWriter GetTrackedDestination(IBufferWriter<byte> destination)
    {
        ExceptionTrackingBufferWriter? trackedDestination = s_threadDecompressionDestination;
        if (trackedDestination is null)
        {
            trackedDestination = new ExceptionTrackingBufferWriter();
            s_threadDecompressionDestination = trackedDestination;
        }
        else if (trackedDestination.IsInUse)
        {
            trackedDestination = new ExceptionTrackingBufferWriter();
        }

        trackedDestination.Initialize(destination);
        return trackedDestination;
    }

    private sealed class ExceptionTrackingBufferWriter : IBufferWriter<byte>
    {
        private IBufferWriter<byte>? _destination;

        internal bool IsInUse => _destination is not null;

        internal bool DestinationThrewArgumentException
        {
            get; private set;
        }

        internal bool DestinationThrewInvalidOperationException
        {
            get; private set;
        }

        internal bool DestinationThrewNotImplementedException
        {
            get; private set;
        }

        internal void Initialize(IBufferWriter<byte> destination)
        {
            _destination = destination;
            DestinationThrewArgumentException = false;
            DestinationThrewInvalidOperationException = false;
            DestinationThrewNotImplementedException = false;
        }

        internal void Release()
        {
            _destination = null;
        }

        public void Advance(int count)
        {
            try
            {
                _destination!.Advance(count);
            }
            catch (ArgumentException)
            {
                DestinationThrewArgumentException = true;
                throw;
            }
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
            catch (NotImplementedException)
            {
                DestinationThrewNotImplementedException = true;
                throw;
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            try
            {
                return _destination!.GetMemory(sizeHint);
            }
            catch (ArgumentException)
            {
                DestinationThrewArgumentException = true;
                throw;
            }
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
            catch (NotImplementedException)
            {
                DestinationThrewNotImplementedException = true;
                throw;
            }
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            try
            {
                return _destination!.GetSpan(sizeHint);
            }
            catch (ArgumentException)
            {
                DestinationThrewArgumentException = true;
                throw;
            }
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
            catch (NotImplementedException)
            {
                DestinationThrewNotImplementedException = true;
                throw;
            }
        }
    }
}

internal static class Lz4ModuleInit
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries")]
    internal static void Register()
    {
        CompressionCodecRegistry.Default.AddLz4();
    }
}

/// <summary>
/// Extension methods for configuring LZ4 compression on the producer builder.
/// </summary>
public static class Lz4ProducerBuilderExtensions
{
    /// <summary>
    /// Configures the producer to use LZ4 compression.
    /// </summary>
    public static ProducerBuilder<TKey, TValue> UseLz4Compression<TKey, TValue>(this ProducerBuilder<TKey, TValue> builder)
    {
        return builder.UseCompression(CompressionType.Lz4);
    }
}

/// <summary>
/// Extension methods for registering LZ4 compression.
/// </summary>
public static class Lz4CompressionExtensions
{
    /// <summary>
    /// Registers the LZ4 compression codec with the specified compression level.
    /// </summary>
    /// <param name="registry">The compression codec registry.</param>
    /// <param name="compressionLevel">The compression level to use. Default is LZ4Level.L00_FAST.</param>
    /// <returns>The registry for fluent chaining.</returns>
    public static CompressionCodecRegistry AddLz4(this CompressionCodecRegistry registry, LZ4Level compressionLevel = LZ4Level.L00_FAST)
    {
        registry.Register(new Lz4CompressionCodec(compressionLevel));
        return registry;
    }

    /// <summary>
    /// Registers the LZ4 compression codec with an integer compression level (0-12).
    /// If no explicit level is provided, falls back to <see cref="CompressionCodecRegistry.DefaultCompressionLevel"/>,
    /// then to LZ4's default (L00_FAST).
    /// </summary>
    /// <param name="registry">The compression codec registry.</param>
    /// <param name="compressionLevel">The compression level (0-12). Null uses the registry default or codec default.</param>
    /// <returns>The registry for fluent chaining.</returns>
    public static CompressionCodecRegistry AddLz4(this CompressionCodecRegistry registry, int? compressionLevel)
    {
        int? level = compressionLevel ?? registry.DefaultCompressionLevel;

        registry.Register(level.HasValue
            ? Lz4CompressionCodec.CreateWithLevel(level.Value)
            : new Lz4CompressionCodec());

        return registry;
    }
}
