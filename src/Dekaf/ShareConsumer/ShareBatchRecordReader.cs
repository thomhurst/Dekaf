using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.ShareConsumer;

/// <summary>
/// Reads borrowed record fields without materializing header strings or renting one
/// header array per record. The enclosing batch owns every returned memory slice.
/// </summary>
internal static class ShareBatchRecordReader
{
    internal static ShareBatchRecordData Read(ref KafkaProtocolReader reader)
    {
        int length = reader.ReadVarInt();
        if (length < 0)
        {
            throw new MalformedProtocolDataException($"Invalid record length {length}");
        }

        // Bound the whole body before reading fields. An incomplete body is a truncated
        // tail; an invalid field inside a complete body is protocol corruption.
        if (length > reader.Remaining)
        {
            throw new InsufficientDataException();
        }

        // Parse in place: every slice is bounded by the body end, as a reader sliced to the
        // body would bound it, and the fixed fields are checked against it once they are read.
        long bodyEnd = reader.Consumed + length;
        try
        {
            _ = reader.ReadInt8();
            long timestampDelta = reader.ReadVarLong();
            int offsetDelta = reader.ReadVarInt();
            int keyLength = reader.ReadVarInt();
            ReadOnlyMemory<byte> key = keyLength < 0 ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(keyLength, bodyEnd);
            int valueLength = reader.ReadVarInt();
            ReadOnlyMemory<byte> value = valueLength < 0 ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(valueLength, bodyEnd);
            int headerCount = reader.ReadVarInt();
            long headerLength = bodyEnd - reader.Consumed;
            if (headerLength < 0)
            {
                KafkaProtocolReader.ThrowInsufficientData();
            }

            if (headerCount < 0 || headerCount > Record.MaxReasonableHeaderCount || headerCount > headerLength / 2)
            {
                throw new MalformedProtocolDataException($"Invalid record header count {headerCount}");
            }

            ReadOnlyMemory<byte> headerBytes = ReadOnlyMemory<byte>.Empty;
            if (headerCount != 0)
            {
                headerBytes = reader.ReadMemorySlice((int)headerLength, bodyEnd);
                ValidateHeaders(headerBytes.Span, headerCount);
            }
            else if (headerLength != 0)
            {
                ThrowTrailingBytes();
            }

            return new ShareBatchRecordData(
                offsetDelta, timestampDelta, key, value, keyLength < 0, valueLength < 0,
                headerBytes, headerCount);
        }
        catch (InsufficientDataException exception)
        {
            throw new MalformedProtocolDataException(
                "Record body cannot be parsed within its declared length", exception);
        }
    }

    // The header section must hold exactly headerCount non-null-key headers.
    private static void ValidateHeaders(ReadOnlySpan<byte> headers, int headerCount)
    {
        int position = 0;
        for (int index = 0; index < headerCount; index++)
        {
            int keyLength = KafkaProtocolReader.ReadVarInt(headers, ref position);
            if (keyLength < 0)
            {
                throw new MalformedProtocolDataException("Record header keys cannot be null");
            }

            Skip(headers, ref position, keyLength);
            int valueLength = KafkaProtocolReader.ReadVarInt(headers, ref position);
            if (valueLength > 0)
            {
                Skip(headers, ref position, valueLength);
            }
        }

        if (position != headers.Length)
        {
            ThrowTrailingBytes();
        }
    }

    private static void Skip(ReadOnlySpan<byte> span, ref int position, int count)
    {
        if (count > span.Length - position)
        {
            KafkaProtocolReader.ThrowInsufficientData();
        }

        position += count;
    }

    private static void ThrowTrailingBytes()
    {
        throw new MalformedProtocolDataException("Record body has trailing bytes");
    }
}

internal readonly record struct ShareBatchRecordData(
    int OffsetDelta,
    long TimestampDelta,
    ReadOnlyMemory<byte> Key,
    ReadOnlyMemory<byte> Value,
    bool IsKeyNull,
    bool IsValueNull,
    ReadOnlyMemory<byte> HeaderBytes,
    int HeaderCount);
