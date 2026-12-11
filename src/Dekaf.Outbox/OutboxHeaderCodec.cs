using System.Buffers.Binary;
using System.Text;
using Dekaf.Serialization;

namespace Dekaf.Outbox;

/// <summary>
/// Serializes record headers into a single binary column so any store can persist them
/// without a child table.
/// </summary>
/// <remarks>
/// Format version 1 (all integers little-endian):
/// <c>[byte version=1] [int32 count] { [int32 keyByteLength] [key utf8] [int32 valueLength or -1 for null] [value] }*</c>.
/// Rows outlive deployments, so the leading version byte is what allows the encoding to
/// evolve without misparsing in-flight rows during an upgrade.
/// </remarks>
public static class OutboxHeaderCodec
{
    private const byte FormatVersion = 1;

    /// <summary>
    /// Encodes headers to a binary blob. Returns null for null or empty headers.
    /// </summary>
    public static byte[]? Encode(Headers? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        int size = 5;
        for (int i = 0; i < headers.Count; i++)
        {
            Header header = headers[i];
            size += 8 + Encoding.UTF8.GetByteCount(header.Key) + (header.IsValueNull ? 0 : header.Value.Length);
        }

        byte[] buffer = new byte[size];
        Span<byte> span = buffer.AsSpan();
        span[0] = FormatVersion;
        BinaryPrimitives.WriteInt32LittleEndian(span[1..], headers.Count);
        int offset = 5;

        for (int i = 0; i < headers.Count; i++)
        {
            Header header = headers[i];
            int keyLength = Encoding.UTF8.GetBytes(header.Key, span[(offset + 4)..]);
            BinaryPrimitives.WriteInt32LittleEndian(span[offset..], keyLength);
            offset += 4 + keyLength;

            if (header.IsValueNull)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span[offset..], -1);
                offset += 4;
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(span[offset..], header.Value.Length);
                offset += 4;
                header.Value.Span.CopyTo(span[offset..]);
                offset += header.Value.Length;
            }
        }

        return buffer;
    }

    /// <summary>
    /// Decodes a blob produced by <see cref="Encode"/>. Returns null for a null blob.
    /// </summary>
    /// <exception cref="FormatException">The blob is truncated, corrupt, or has an unknown format version.</exception>
    public static Headers? Decode(byte[]? data)
    {
        if (data is null)
        {
            return null;
        }

        ReadOnlySpan<byte> span = data.AsSpan();
        if (span.Length < 5)
        {
            throw new FormatException("Outbox header blob is shorter than its version and count preamble.");
        }

        if (span[0] != FormatVersion)
        {
            throw new FormatException($"Unknown outbox header blob version {span[0]}; expected {FormatVersion}.");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(span[1..]);
        if (count < 0)
        {
            throw new FormatException("Outbox header blob has a negative header count.");
        }

        // Every header occupies at least 8 bytes (two length prefixes), so a count the
        // remaining bytes cannot possibly hold is corruption - reject it before sizing any
        // allocation from it, or a malformed row could drive an enormous allocation.
        if (count > (span.Length - 5) / 8)
        {
            throw new FormatException("Outbox header blob header count exceeds the remaining bytes.");
        }

        var headers = new Headers(count);
        int offset = 5;

        for (int i = 0; i < count; i++)
        {
            int keyLength = ReadLength(span, ref offset);
            if (keyLength < 0 || keyLength > span.Length - offset)
            {
                throw new FormatException("Outbox header blob has an invalid or truncated header key.");
            }

            string key = Encoding.UTF8.GetString(span.Slice(offset, keyLength));
            offset += keyLength;

            int valueLength = ReadLength(span, ref offset);
            if (valueLength == -1)
            {
                headers.Add(key, (byte[]?)null);
            }
            else if (valueLength < 0 || valueLength > span.Length - offset)
            {
                throw new FormatException("Outbox header blob has an invalid or truncated header value.");
            }
            else
            {
                headers.Add(key, span.Slice(offset, valueLength).ToArray());
                offset += valueLength;
            }
        }

        return headers;
    }

    private static int ReadLength(ReadOnlySpan<byte> span, ref int offset)
    {
        if (span.Length - offset < 4)
        {
            throw new FormatException("Outbox header blob is truncated inside a length prefix.");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
        offset += 4;
        return length;
    }
}
