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
    private static readonly Utf8StringInternCache s_keyCache = new(MaxCachedKeys, MaxCachedKeyBytes);

    internal static bool TryGetCachedKey(ReadOnlyMemory<byte> bytes, out string name, out ulong hash)
    {
        return s_keyCache.TryGetCached(bytes.Span, out name, out hash);
    }

    internal static string InternUncachedKey(ReadOnlyMemory<byte> bytes, ulong hash)
    {
        return s_keyCache.InternUncached(bytes.Span, hash);
    }

    [SkipLocalsInit]
    internal static void Write(in Header header, ref KafkaProtocolWriter writer)
    {
        WriteKey(ref writer, header.Key);

        if (header.IsValueNull)
        {
            writer.WriteVarInt(-1);
            return;
        }

        switch (header.DeferredValue)
        {
            case null:
                writer.WriteVarInt(header.RawValue.Length);
                writer.WriteRawBytes(header.RawValue.Span);
                break;
            case Activity activity:
                writer.WriteVarInt(Header.TraceparentLength);
                Span<byte> traceparentDestination = writer.BufferWriter.GetSpan(Header.TraceparentLength);
                Diagnostics.TraceContextPropagator.WriteTraceparentUnchecked(activity, traceparentDestination);
                writer.BufferWriter.Advance(Header.TraceparentLength);
                writer.AddBytesWritten(Header.TraceparentLength);
                break;
            case string traceState:
                int traceStateLength = Encoding.UTF8.GetByteCount(traceState);
                writer.WriteVarInt(traceStateLength);
                Span<byte> traceStateDestination = writer.BufferWriter.GetSpan(traceStateLength);
                Encoding.UTF8.GetBytes(traceState, traceStateDestination);
                writer.BufferWriter.Advance(traceStateLength);
                writer.AddBytesWritten(traceStateLength);
                break;
            default:
                throw new InvalidOperationException("Unsupported deferred header value.");
        }
    }

    private static void WriteKey(ref KafkaProtocolWriter writer, string key)
    {
        if (key.Length <= 128)
        {
            Span<byte> buffer = stackalloc byte[512];
            int actualBytes = Encoding.UTF8.GetBytes(key, buffer);
            writer.WriteVarInt(actualBytes);
            if (actualBytes > 0)
            {
                Span<byte> outputSpan = writer.BufferWriter.GetSpan(actualBytes);
                buffer[..actualBytes].CopyTo(outputSpan);
                writer.BufferWriter.Advance(actualBytes);
                writer.AddBytesWritten(actualBytes);
            }

            return;
        }

        int keyByteCount = Encoding.UTF8.GetByteCount(key);
        writer.WriteVarInt(keyByteCount);
        if (keyByteCount == 0)
        {
            return;
        }

        Span<byte> span = writer.BufferWriter.GetSpan(keyByteCount);
        Encoding.UTF8.GetBytes(key, span);
        writer.BufferWriter.Advance(keyByteCount);
        writer.AddBytesWritten(keyByteCount);
    }

    /// <summary>
    /// Reads a header whose key and value must lie within the enclosing record body ending at
    /// <paramref name="bodyEnd"/> (a reader offset). Bounding the slices here keeps a corrupt
    /// header length from interning or exposing bytes that belong to later records.
    /// </summary>
    internal static Header Read(ref KafkaProtocolReader reader, long bodyEnd)
    {
        int keyLength = reader.ReadVarInt();
        string key = s_keyCache.Intern(reader.ReadMemorySlice(keyLength, bodyEnd));

        int valueLength = reader.ReadVarInt();
        bool isValueNull = valueLength < 0;
        ReadOnlyMemory<byte> value = isValueNull ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(valueLength, bodyEnd);

        return new Header(key, value, isNull: isValueNull);
    }

    [SkipLocalsInit]
    internal static void Encode(in Header header, Span<byte> destination, ref int offset)
    {
        string key = header.Key;
        if (key.Length <= 128)
        {
            Span<byte> buffer = stackalloc byte[512];
            int keyByteCount = Encoding.UTF8.GetBytes(key, buffer);
            Record.WriteVarInt(destination, ref offset, keyByteCount);
            buffer[..keyByteCount].CopyTo(destination[offset..]);
            offset += keyByteCount;
        }
        else
        {
            int keyByteCount = Encoding.UTF8.GetByteCount(key);
            Record.WriteVarInt(destination, ref offset, keyByteCount);
            Encoding.UTF8.GetBytes(key, destination[offset..]);
            offset += keyByteCount;
        }

        if (header.IsValueNull)
        {
            Record.WriteVarInt(destination, ref offset, -1);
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

    internal static int CalculateSize(in Header header)
    {
        int keyBytes = Ascii.IsValid(header.Key)
            ? header.Key.Length
            : Encoding.UTF8.GetByteCount(header.Key);
        int size = Record.VarIntSize(keyBytes) + keyBytes;

        if (header.IsValueNull)
        {
            return size + Record.VarIntSize(-1);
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
