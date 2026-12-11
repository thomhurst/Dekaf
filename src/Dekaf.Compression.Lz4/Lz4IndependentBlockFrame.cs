using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using K4os.Compression.LZ4;

namespace Dekaf.Compression.Lz4;

/// <summary>
/// Writes and reads LZ4 frames (LZ4F) made of independent blocks, the only block mode Kafka accepts,
/// straight over <see cref="LZ4Codec"/> without the per-call frame reader, writer and streaming
/// buffers of <c>LZ4Frame</c>.
/// </summary>
/// <remarks>
/// The writer emits the same bytes as <c>LZ4Frame.Encode</c> with 64 KB independent blocks and no
/// checksums or content size. The reader handles single-segment frames with independent blocks of
/// up to 64 KB, with or without block checksums and a content size, which covers what Kafka clients
/// write; <see cref="TryDecode"/> returns <see langword="false"/> before writing anything for every
/// other input so the caller can use the general decoder.
/// </remarks>
internal static class Lz4IndependentBlockFrame
{
    internal const int BlockSize = 64 * 1024;

    private const uint Magic = 0x184D2204;
    private const int MagicLength = 4;
    private const int BlockHeaderLength = 4;
    private const int ChecksumLength = 4;
    private const uint UncompressedBlockFlag = 0x80000000;

    // FLG: version 01, independent blocks, no block checksum, no content size, no content checksum, no dictionary.
    private const byte WriterFlags = 0x60;

    // BD: 64 KB maximum block size.
    private const byte WriterBlockDescriptor = 0x40;

    private const byte FlagVersionMask = 0xC0;
    private const byte FlagVersion = 0x40;
    private const byte FlagIndependentBlocks = 0x20;
    private const byte FlagBlockChecksum = 0x10;
    private const byte FlagContentSize = 0x08;
    private const byte FlagContentChecksum = 0x04;
    private const byte FlagReserved = 0x02;
    private const byte FlagDictionaryId = 0x01;

    private const int FrameHeaderLength = MagicLength + 3;
    private const int EndMarkLength = 4;

    // Header checksum: second byte of XXH32 (seed 0) over the frame descriptor (FLG and BD).
    private static readonly byte s_writerHeaderChecksum =
        (byte)(XxHash32.HashToUInt32([WriterFlags, WriterBlockDescriptor]) >> 8);

    /// <summary>
    /// Writes <paramref name="source"/> as one LZ4 frame of independent 64 KB blocks. Like
    /// <c>LZ4Frame.Encode</c>, empty input writes nothing.
    /// </summary>
    public static void Encode(ReadOnlySequence<byte> source, IBufferWriter<byte> destination, LZ4Level level)
    {
        if (source.IsEmpty)
        {
            return;
        }

        Span<byte> header = destination.GetSpan(FrameHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        header[4] = WriterFlags;
        header[5] = WriterBlockDescriptor;
        header[6] = s_writerHeaderChecksum;
        destination.Advance(FrameHeaderLength);

        if (source.IsSingleSegment)
        {
            ReadOnlySpan<byte> remaining = source.FirstSpan;
            while (!remaining.IsEmpty)
            {
                int blockLength = Math.Min(remaining.Length, BlockSize);
                WriteBlock(remaining[..blockLength], destination, level);
                remaining = remaining[blockLength..];
            }
        }
        else
        {
            EncodeMultiSegment(source, destination, level);
        }

        Span<byte> endMark = destination.GetSpan(EndMarkLength);
        BinaryPrimitives.WriteUInt32LittleEndian(endMark, 0);
        destination.Advance(EndMarkLength);
    }

    /// <summary>
    /// Decodes single-segment input made of LZ4 frames of independent blocks of up to 64 KB into
    /// <paramref name="destination"/>. Returns <see langword="false"/>, having written nothing, when
    /// the input needs the general decoder: another block size or mode, a content checksum, a
    /// dictionary, a header that fails its checksum, a truncated frame, or data after an end mark that
    /// does not start another such frame.
    /// </summary>
    /// <exception cref="InvalidDataException">A block does not decode or fails its checksum.</exception>
    public static bool TryDecode(ReadOnlySpan<byte> source, IBufferWriter<byte> destination)
    {
        // Walking the block headers first costs one read per block and leaves every malformed or
        // unusual frame to the general decoder, before any output is written.
        if (!HasOnlySupportedFrames(source))
        {
            return false;
        }

        ReadOnlySpan<byte> remaining = source;
        do
        {
            TryReadHeader(remaining, out int headerLength, out bool blockChecksum);
            remaining = DecodeBlocks(remaining[headerLength..], blockChecksum ? ChecksumLength : 0, destination);
        }
        while (!remaining.IsEmpty);

        return true;
    }

    private static bool HasOnlySupportedFrames(ReadOnlySpan<byte> source)
    {
        do
        {
            if (!TryReadHeader(source, out int headerLength, out bool blockChecksum))
            {
                return false;
            }

            int trailerLength = blockChecksum ? ChecksumLength : 0;
            source = source[headerLength..];
            while (true)
            {
                if (source.Length < BlockHeaderLength)
                {
                    return false;
                }

                uint blockHeader = BinaryPrimitives.ReadUInt32LittleEndian(source);
                source = source[BlockHeaderLength..];
                if (blockHeader == 0)
                {
                    break;
                }

                int blockLength = (int)(blockHeader & ~UncompressedBlockFlag);
                if (blockLength > BlockSize || source.Length < blockLength + trailerLength)
                {
                    return false;
                }

                source = source[(blockLength + trailerLength)..];
            }
        }
        while (!source.IsEmpty);

        return true;
    }

    // Decodes the blocks of one frame that HasOnlySupportedFrames accepted; returns what follows its end mark.
    private static ReadOnlySpan<byte> DecodeBlocks(ReadOnlySpan<byte> blocks, int trailerLength, IBufferWriter<byte> destination)
    {
        while (true)
        {
            uint blockHeader = BinaryPrimitives.ReadUInt32LittleEndian(blocks);
            blocks = blocks[BlockHeaderLength..];
            if (blockHeader == 0)
            {
                return blocks;
            }

            int blockLength = (int)(blockHeader & ~UncompressedBlockFlag);
            ReadOnlySpan<byte> block = blocks[..blockLength];
            if (trailerLength != 0
                && XxHash32.HashToUInt32(block) != BinaryPrimitives.ReadUInt32LittleEndian(blocks[blockLength..]))
            {
                throw new InvalidDataException("Invalid LZ4 payload: a block checksum does not match.");
            }

            if ((blockHeader & UncompressedBlockFlag) != 0)
            {
                block.CopyTo(destination.GetSpan(blockLength));
                destination.Advance(blockLength);
            }
            else
            {
                int decoded = DecodeBlock(block, destination);
                if (decoded < 0)
                {
                    throw new InvalidDataException("Invalid LZ4 payload: a block does not decode.");
                }

                destination.Advance(decoded);
            }

            blocks = blocks[(blockLength + trailerLength)..];
        }
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> source, out int headerLength, out bool blockChecksum)
    {
        headerLength = 0;
        blockChecksum = false;
        if (source.Length < FrameHeaderLength || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
        {
            return false;
        }

        byte flags = source[4];
        byte blockDescriptor = source[5];
        if ((flags & (FlagVersionMask | FlagIndependentBlocks | FlagContentChecksum | FlagReserved | FlagDictionaryId))
                != (FlagVersion | FlagIndependentBlocks)
            || blockDescriptor != WriterBlockDescriptor)
        {
            return false;
        }

        int descriptorLength = (flags & FlagContentSize) != 0 ? 2 + sizeof(ulong) : 2;
        headerLength = MagicLength + descriptorLength + 1;
        if (source.Length < headerLength)
        {
            return false;
        }

        ReadOnlySpan<byte> descriptor = source.Slice(MagicLength, descriptorLength);
        if ((byte)(XxHash32.HashToUInt32(descriptor) >> 8) != source[MagicLength + descriptorLength])
        {
            return false;
        }

        blockChecksum = (flags & FlagBlockChecksum) != 0;
        return true;
    }

    private static int DecodeBlock(ReadOnlySpan<byte> block, IBufferWriter<byte> destination)
    {
        // A block's decoded length is unknown until it decodes. Try the room the destination already
        // has, so the last block of a batch does not grow a buffer it fits in; only when that is too
        // small ask for a whole block's worth.
        Span<byte> target = destination.GetSpan();
        if (target.Length >= BlockSize)
        {
            return LZ4Codec.Decode(block, target[..BlockSize]);
        }

        if (target.Length >= block.Length)
        {
            int decoded = LZ4Codec.Decode(block, target);
            if (decoded >= 0)
            {
                return decoded;
            }
        }

        return LZ4Codec.Decode(block, destination.GetSpan(BlockSize)[..BlockSize]);
    }

    private static void EncodeMultiSegment(ReadOnlySequence<byte> source, IBufferWriter<byte> destination, LZ4Level level)
    {
        // A block that crosses a segment boundary is gathered into scratch; others encode in place.
        byte[]? scratch = null;
        try
        {
            var reader = new SequenceReader<byte>(source);
            while (!reader.End)
            {
                int blockLength = (int)Math.Min(reader.Remaining, BlockSize);
                ReadOnlySpan<byte> unread = reader.UnreadSpan;
                if (unread.Length >= blockLength)
                {
                    WriteBlock(unread[..blockLength], destination, level);
                }
                else
                {
                    scratch ??= ArrayPool<byte>.Shared.Rent(BlockSize);
                    Span<byte> gathered = scratch.AsSpan(0, blockLength);
                    reader.TryCopyTo(gathered);
                    WriteBlock(gathered, destination, level);
                }

                reader.Advance(blockLength);
            }
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    private static void WriteBlock(ReadOnlySpan<byte> block, IBufferWriter<byte> destination, LZ4Level level)
    {
        // A block is stored compressed only when that is smaller; the most a block takes is its header
        // plus its raw bytes. Encode into the space the destination already has first, so a buffer sized
        // from the expected compression ratio is not grown for a bound the block never reaches.
        int maxCompressedLength = block.Length - 1;
        Span<byte> span = destination.GetSpan(BlockHeaderLength + 1);
        int encoded = TryEncode(block, span[BlockHeaderLength..], maxCompressedLength, level);
        if (encoded <= 0 && span.Length - BlockHeaderLength < maxCompressedLength)
        {
            span = destination.GetSpan(BlockHeaderLength + block.Length);
            encoded = TryEncode(block, span[BlockHeaderLength..], maxCompressedLength, level);
        }

        if (encoded > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)encoded);
            destination.Advance(BlockHeaderLength + encoded);
            return;
        }

        if (span.Length < BlockHeaderLength + block.Length)
        {
            span = destination.GetSpan(BlockHeaderLength + block.Length);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)block.Length | UncompressedBlockFlag);
        block.CopyTo(span[BlockHeaderLength..]);
        destination.Advance(BlockHeaderLength + block.Length);
    }

    private static int TryEncode(ReadOnlySpan<byte> block, Span<byte> target, int maxCompressedLength, LZ4Level level)
    {
        int capacity = Math.Min(target.Length, maxCompressedLength);
        return capacity > 0 ? LZ4Codec.Encode(block, target[..capacity], level) : -1;
    }
}
