using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;

namespace Dekaf.Compression.Snappy;

/// <summary>
/// Snappy compression codec with xerial-snappy framing for writes and support for both
/// xerial-framed and raw Snappy payloads when reading. Kafka clients may emit either format.
/// Xerial-snappy wraps raw Snappy blocks with:
/// - Magic header (8 bytes): 0x82 SNAPPY 0x00
/// - Version (4 bytes BE): 1
/// - Min compatible version (4 bytes BE): 1
/// - Multiple blocks, each with: [compressed size (4 bytes BE)][snappy data]
/// </summary>
public sealed class SnappyCompressionCodec : ICompressionCodec
{
    // Allocation note (#2214): Snappier's static block helpers allocate a small internal
    // driver object per call (~48 B compress / ~80 B decompress as of 1.3.1); its reusable
    // compressor types are internal upstream, and reflection or vendoring is ruled out
    // (Native AOT + trimming), so instance reuse is blocked on #2352. These are per-block
    // (i.e. per-batch) costs, not per-message.

    // Xerial-snappy magic header
    private static ReadOnlySpan<byte> XerialMagic => [0x82, 0x53, 0x4e, 0x41, 0x50, 0x50, 0x59, 0x00];

    // Total header size: magic (8) + version (4) + compat version (4) = 16 bytes
    private const int HeaderSize = 16;

    // Larger xerial blocks avoid per-block decode overhead on batch-sized payloads.
    private const int DefaultBlockSize = 1024 * 1024;

    private readonly int _blockSize;

    // Thread-local fallback for multi-segment block compression.
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? s_threadCompressedBuffer;

    [ThreadStatic]
    private static ExceptionTrackingBufferWriter? s_threadDecompressionDestination;

    /// <summary>
    /// Creates a new Snappy compression codec.
    /// </summary>
    /// <param name="blockSize">The block size for compression. Defaults to 1 MiB.</param>
    public SnappyCompressionCodec(int blockSize = DefaultBlockSize)
    {
        if (blockSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), "Block size must be positive.");
        }

        _blockSize = blockSize;
    }

    /// <inheritdoc />
    public CompressionType Type => CompressionType.Snappy;

    /// <inheritdoc />
    public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        // Write xerial header: magic (8 bytes) + version (4 bytes) + compat version (4 bytes)
        Span<byte> headerSpan = destination.GetSpan(HeaderSize);
        XerialMagic.CopyTo(headerSpan);
        BinaryPrimitives.WriteInt32BigEndian(headerSpan.Slice(XerialMagic.Length), 1); // version
        BinaryPrimitives.WriteInt32BigEndian(headerSpan.Slice(XerialMagic.Length + 4), 1); // min compat version
        destination.Advance(HeaderSize);

        // Process in blocks
        SequencePosition position = source.Start;
        long remaining = source.Length;

        while (remaining > 0)
        {
            int blockLength = (int)Math.Min(remaining, _blockSize);
            ReadOnlySequence<byte> blockSequence = source.Slice(position, blockLength);

            if (blockSequence.IsSingleSegment)
            {
                // Compress into the space the destination already has (the producer sizes it from the
                // topic's compression ratio); ask for the worst case only when the output does not fit.
                ReadOnlySpan<byte> block = blockSequence.FirstSpan;
                Span<byte> blockSpan = destination.GetSpan(4);
                if (!Snappier.Snappy.TryCompress(block, blockSpan[4..], out int compressedLength))
                {
                    blockSpan = destination.GetSpan(4 + Snappier.Snappy.GetMaxCompressedLength(blockLength));
                    compressedLength = Snappier.Snappy.Compress(block, blockSpan[4..]);
                }

                BinaryPrimitives.WriteInt32BigEndian(blockSpan, compressedLength);
                destination.Advance(4 + compressedLength);
            }
            else
            {
                ArrayBufferWriter<byte> compressedBuffer = s_threadCompressedBuffer ??= new ArrayBufferWriter<byte>();
                compressedBuffer.ResetWrittenCount();
                Snappier.Snappy.Compress(blockSequence, compressedBuffer);
                int compressedLength = compressedBuffer.WrittenCount;

                Span<byte> blockSpan = destination.GetSpan(4 + compressedLength);
                BinaryPrimitives.WriteInt32BigEndian(blockSpan, compressedLength);
                compressedBuffer.WrittenSpan.CopyTo(blockSpan[4..]);
                destination.Advance(4 + compressedLength);
            }

            position = source.GetPosition(blockLength, position);
            remaining -= blockLength;
        }
    }

    /// <inheritdoc />
    public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        if (source.IsSingleSegment)
        {
            Decompress(source.FirstSpan, destination);
            return;
        }

        if (!HasXerialMagic(source))
        {
            DecompressBlock(source, destination);
            return;
        }

        if (source.Length < HeaderSize)
        {
            throw new InvalidDataException("Snappy data too short for xerial header.");
        }

        // Skip xerial header (magic + version + compat version).
        SequencePosition position = source.GetPosition(HeaderSize);
        long remaining = source.Length - HeaderSize;

        // Process blocks
        Span<byte> blockHeader = stackalloc byte[4];

        while (remaining >= 4)
        {
            // Read block header: [compressed size (4 bytes BE)]
            source.Slice(position, 4).CopyTo(blockHeader);
            int compressedSize = BinaryPrimitives.ReadInt32BigEndian(blockHeader);

            position = source.GetPosition(4, position);
            remaining -= 4;

            if (compressedSize < 0)
            {
                throw new InvalidDataException("Invalid block size in xerial-snappy data.");
            }

            if (remaining < compressedSize)
            {
                throw new InvalidDataException("Truncated xerial-snappy block.");
            }

            ReadOnlySequence<byte> compressedSequence = source.Slice(position, compressedSize);
            DecompressBlock(compressedSequence, destination);

            position = source.GetPosition(compressedSize, position);
            remaining -= compressedSize;
        }

        if (remaining != 0)
        {
            throw new InvalidDataException("Trailing data after last xerial-snappy block.");
        }
    }

    // Fetched batches arrive as one contiguous segment: walk the blocks over the span and decode each
    // straight into a destination span of its declared length.
    private static void Decompress(ReadOnlySpan<byte> source, IBufferWriter<byte> destination)
    {
        if (!source.StartsWith(XerialMagic))
        {
            DecompressBlock(source, destination);
            return;
        }

        if (source.Length < HeaderSize)
        {
            throw new InvalidDataException("Snappy data too short for xerial header.");
        }

        source = source[HeaderSize..];

        while (source.Length >= 4)
        {
            int compressedSize = BinaryPrimitives.ReadInt32BigEndian(source);
            source = source[4..];

            if (compressedSize < 0)
            {
                throw new InvalidDataException("Invalid block size in xerial-snappy data.");
            }

            if (source.Length < compressedSize)
            {
                throw new InvalidDataException("Truncated xerial-snappy block.");
            }

            DecompressBlock(source[..compressedSize], destination);
            source = source[compressedSize..];
        }

        if (source.Length != 0)
        {
            throw new InvalidDataException("Trailing data after last xerial-snappy block.");
        }
    }

    private static void DecompressBlock(ReadOnlySpan<byte> block, IBufferWriter<byte> destination)
    {
        // Validated against what the block could decode to; throws InvalidDataException when corrupt.
        int uncompressedLength = Snappier.Snappy.GetUncompressedLength(block);
        if (destination is DetachableBufferWriter { MaxLength: < DetachableBufferWriter.Unlimited } limited
            && uncompressedLength > limited.MaxLength - limited.WrittenSpan.Length)
        {
            // Refuse a declared length past the limit before renting a buffer for it.
            limited.ThrowLimitExceeded();
        }

        Span<byte> output = destination.GetSpan(uncompressedLength)[..uncompressedLength];
        int written;
        try
        {
            written = Snappier.Snappy.Decompress(block, output);
        }
        catch (ArgumentException exception)
        {
            // The output is exactly the declared length, so a block that does not fit it is corrupt.
            throw new InvalidDataException("Invalid Snappy payload.", exception);
        }

        destination.Advance(written);
    }

    private static bool HasXerialMagic(ReadOnlySequence<byte> source)
    {
        if (source.Length < XerialMagic.Length)
        {
            return false;
        }

        Span<byte> magic = stackalloc byte[XerialMagic.Length];
        source.Slice(0, XerialMagic.Length).CopyTo(magic);
        return magic.SequenceEqual(XerialMagic);
    }

    private static void DecompressBlock(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
    {
        ExceptionTrackingBufferWriter trackedDestination = GetTrackedDestination(destination);
        try
        {
            Snappier.Snappy.Decompress(source, trackedDestination);
        }
        catch (InvalidOperationException exception) when (!trackedDestination.DestinationThrewInvalidOperationException)
        {
            throw new InvalidDataException("Invalid Snappy payload.", exception);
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

        internal bool DestinationThrewInvalidOperationException
        {
            get; private set;
        }

        internal void Initialize(IBufferWriter<byte> destination)
        {
            _destination = destination;
            DestinationThrewInvalidOperationException = false;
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
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            try
            {
                return _destination!.GetMemory(sizeHint);
            }
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            try
            {
                return _destination!.GetSpan(sizeHint);
            }
            catch (InvalidOperationException)
            {
                DestinationThrewInvalidOperationException = true;
                throw;
            }
        }
    }
}

internal static class SnappyModuleInit
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries")]
    internal static void Register()
    {
        CompressionCodecRegistry.Default.AddSnappy();
    }
}

/// <summary>
/// Extension methods for configuring Snappy compression on the producer builder.
/// </summary>
public static class SnappyProducerBuilderExtensions
{
    /// <summary>
    /// Configures the producer to use Snappy compression.
    /// </summary>
    public static ProducerBuilder<TKey, TValue> UseSnappyCompression<TKey, TValue>(this ProducerBuilder<TKey, TValue> builder)
    {
        return builder.UseCompression(CompressionType.Snappy);
    }
}

/// <summary>
/// Extension methods for registering Snappy compression.
/// </summary>
public static class SnappyCompressionExtensions
{
    /// <summary>
    /// Registers the Snappy compression codec.
    /// Snappy is a fixed-algorithm codec and does not support compression levels.
    /// The <see cref="CompressionCodecRegistry.DefaultCompressionLevel"/> property is ignored for Snappy.
    /// </summary>
    /// <param name="registry">The compression codec registry.</param>
    /// <param name="blockSize">The block size for compression. Defaults to 1 MiB.</param>
    /// <returns>The registry for fluent chaining.</returns>
    public static CompressionCodecRegistry AddSnappy(this CompressionCodecRegistry registry, int blockSize = 1024 * 1024)
    {
        registry.Register(new SnappyCompressionCodec(blockSize));
        return registry;
    }
}
