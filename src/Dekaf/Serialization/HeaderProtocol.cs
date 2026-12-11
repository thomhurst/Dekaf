using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Internal;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Serialization;

internal static class HeaderProtocol
{
    private const int MaxCachedKeys = 128;
    internal const int MaxCachedKeyBytes = 256;

    // Lengths below this zigzag-encode to a single varint byte.
    private const int MaxOneByteLength = 64;
    private static readonly Utf8StringInternCache s_keyCache = new(MaxCachedKeys, MaxCachedKeyBytes);

    internal static bool TryGetCachedKey(ReadOnlyMemory<byte> bytes, out string name, out ulong hash)
    {
        return s_keyCache.TryGetCached(bytes.Span, out name, out hash);
    }

    internal static string InternUncachedKey(ReadOnlyMemory<byte> bytes, ulong hash)
    {
        return s_keyCache.InternUncached(bytes.Span, hash);
    }

    /// <summary>
    /// Writes the header through one GetSpan/Advance pair; <see cref="Encode"/> does the encoding.
    /// </summary>
    internal static void Write(in Header header, ref KafkaProtocolWriter writer)
    {
        int size = CalculateSize(in header);
        IBufferWriter<byte> output = writer.BufferWriter;
        int offset = 0;
        Encode(in header, output.GetSpan(size)[..size], ref offset);
        output.Advance(size);
        writer.AddBytesWritten(size);
    }

    /// <summary>
    /// Reads a header whose key and value must lie within the enclosing record body ending at
    /// <paramref name="bodyEnd"/> (a reader offset). Bounding the slices here keeps a corrupt
    /// header length from interning or exposing bytes that belong to later records.
    /// </summary>
    internal static Header Read(ref KafkaProtocolReader reader, long bodyEnd)
    {
        int keyLength = reader.ReadVarInt();
        string key = reader.ReadInternedString(s_keyCache, keyLength, bodyEnd);

        int valueLength = reader.ReadVarInt();
        bool isValueNull = valueLength < 0;
        ReadOnlyMemory<byte> value = isValueNull ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(valueLength, bodyEnd);

        return new Header(key, value, isNull: isValueNull);
    }

    internal static void Encode(in Header header, Span<byte> destination, ref int offset)
    {
        EncodeKey(header.Key, destination, ref offset);

        if (header.IsValueNull)
        {
            destination[offset++] = Record.NullLengthByte;
            return;
        }

        int valueLength = header.DeferredValue switch
        {
            null => header.RawValue.Length,
            Activity => Header.TraceparentLength,
            string traceState => Encoding.UTF8.GetByteCount(traceState),
            _ => throw new InvalidOperationException("Unsupported deferred header value.")
        };
        Record.WriteVarInt(destination, ref offset, valueLength);
        switch (header.DeferredValue)
        {
            case null:
                header.RawValue.Span.CopyTo(destination[offset..]);
                break;
            case Activity activity:
                Diagnostics.TraceContextPropagator.WriteTraceparentUnchecked(
                    activity,
                    destination.Slice(offset, valueLength));
                break;
            case string traceState:
                Encoding.UTF8.GetBytes(traceState, destination[offset..]);
                break;
        }

        offset += valueLength;
    }

    /// <summary>
    /// Writes the key length and UTF-8 key bytes. A key that encodes to fewer than 64 bytes has a
    /// one-byte length, so it is encoded straight into place after that byte; longer keys count
    /// their bytes first. Neither path stages the key in a scratch buffer.
    /// </summary>
    private static void EncodeKey(string key, Span<byte> destination, ref int offset)
    {
        if (key.Length < MaxOneByteLength
            && Encoding.UTF8.TryGetBytes(key, destination[(offset + 1)..], out int shortKeyBytes)
            && shortKeyBytes < MaxOneByteLength)
        {
            destination[offset] = (byte)(shortKeyBytes << 1);
            offset += 1 + shortKeyBytes;
            return;
        }

        int keyByteCount = Encoding.UTF8.GetByteCount(key);
        Record.WriteVarInt(destination, ref offset, keyByteCount);
        offset += Encoding.UTF8.GetBytes(key, destination[offset..]);
    }

    internal static int CalculateSize(in Header header)
    {
        int keyBytes = Ascii.IsValid(header.Key)
            ? header.Key.Length
            : Encoding.UTF8.GetByteCount(header.Key);
        int size = Record.VarIntSize(keyBytes) + keyBytes;

        if (header.IsValueNull)
        {
            return size + Record.NullLengthSize;
        }

        int valueLength = header.DeferredValue switch
        {
            null => header.RawValue.Length,
            Activity => Header.TraceparentLength,
            string traceState => Encoding.UTF8.GetByteCount(traceState),
            _ => throw new InvalidOperationException("Unsupported deferred header value.")
        };
        return size + Record.VarIntSize(valueLength) + valueLength;
    }
}
