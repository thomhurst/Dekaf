using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Internal;

namespace Dekaf.Protocol;

/// <summary>
/// Zero-allocation binary encoder for Kafka protocol messages.
/// This is a ref struct to ensure stack-only allocation and no GC pressure.
/// </summary>
public ref struct KafkaProtocolWriter
{
    private const int MaxUnsignedVarIntByteCount = 5;

    // Compact string lengths (UTF-8 bytes + 1) below 0x80 encode as one varint byte.
    private const int OneByteCompactStringLimit = 0x7F;

    private readonly IBufferWriter<byte> _output;
    private int _bytesWritten;

    public KafkaProtocolWriter(IBufferWriter<byte> output)
    {
        _output = output;
        _bytesWritten = 0;
    }

    public readonly int BytesWritten => _bytesWritten;

    internal readonly IBufferWriter<byte> BufferWriter => _output;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddBytesWritten(int byteCount)
    {
        _bytesWritten = checked(_bytesWritten + byteCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt8(sbyte value)
    {
        Span<byte> span = _output.GetSpan(1);
        span[0] = (byte)value;
        _output.Advance(1);
        _bytesWritten += 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt8(byte value)
    {
        Span<byte> span = _output.GetSpan(1);
        span[0] = value;
        _output.Advance(1);
        _bytesWritten += 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt16(short value)
    {
        Span<byte> span = _output.GetSpan(2);
        BinaryPrimitives.WriteInt16BigEndian(span, value);
        _output.Advance(2);
        _bytesWritten += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt32(int value)
    {
        Span<byte> span = _output.GetSpan(4);
        BinaryPrimitives.WriteInt32BigEndian(span, value);
        _output.Advance(4);
        _bytesWritten += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteInt64(long value)
    {
        Span<byte> span = _output.GetSpan(8);
        BinaryPrimitives.WriteInt64BigEndian(span, value);
        _output.Advance(8);
        _bytesWritten += 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt16(ushort value)
    {
        Span<byte> span = _output.GetSpan(2);
        BinaryPrimitives.WriteUInt16BigEndian(span, value);
        _output.Advance(2);
        _bytesWritten += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt32(uint value)
    {
        Span<byte> span = _output.GetSpan(4);
        BinaryPrimitives.WriteUInt32BigEndian(span, value);
        _output.Advance(4);
        _bytesWritten += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUuid(Guid value)
    {
        Span<byte> span = _output.GetSpan(16);
        Dekaf.KafkaGuid.WriteBigEndian(value, span);
        _output.Advance(16);
        _bytesWritten += 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteFloat64(double value)
    {
        Span<byte> span = _output.GetSpan(8);
        BinaryPrimitives.WriteDoubleBigEndian(span, value);
        _output.Advance(8);
        _bytesWritten += 8;
    }

    /// <summary>
    /// Writes a variable-length integer using ZigZag encoding.
    /// Used in flexible (compact) protocol versions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteVarInt(int value)
    {
        WriteVarUInt(ZigZagEncode(value));
    }

    /// <summary>
    /// Writes a variable-length long using ZigZag encoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteVarLong(long value)
    {
        WriteVarULong(ZigZagEncode(value));
    }

    /// <summary>
    /// Writes an unsigned variable-length integer.
    /// Used for array lengths and string lengths in compact format.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUnsignedVarInt(int value)
    {
        WriteVarUInt((uint)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteVarUIntToSpan(uint value, Span<byte> span)
    {
        int pos = 0;
        while (value >= 0x80)
        {
            span[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[pos++] = (byte)value;
        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVarUInt(uint value)
    {
        // Fast path: single byte (0-127) - most common case
        if (value < 0x80)
        {
            Span<byte> span = _output.GetSpan(1);
            span[0] = (byte)value;
            _output.Advance(1);
            _bytesWritten += 1;
            return;
        }

        // Two-byte path (128-16383) - second most common
        if (value < 0x4000)
        {
            Span<byte> span = _output.GetSpan(2);
            span[0] = (byte)(value | 0x80);
            span[1] = (byte)(value >> 7);
            _output.Advance(2);
            _bytesWritten += 2;
            return;
        }

        WriteVarUIntSlow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteVarUIntSlow(uint value)
    {
        Span<byte> span = _output.GetSpan(5);
        int pos = 0;
        while (value >= 0x80)
        {
            span[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[pos++] = (byte)value;
        _output.Advance(pos);
        _bytesWritten += pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteVarULong(ulong value)
    {
        if (value < 0x80)
        {
            Span<byte> span = _output.GetSpan(1);
            span[0] = (byte)value;
            _output.Advance(1);
            _bytesWritten += 1;
            return;
        }

        if (value < 0x4000)
        {
            Span<byte> span = _output.GetSpan(2);
            span[0] = (byte)(value | 0x80);
            span[1] = (byte)(value >> 7);
            _output.Advance(2);
            _bytesWritten += 2;
            return;
        }

        WriteVarULongSlow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteVarULongSlow(ulong value)
    {
        // Maximum 10 bytes for a 64-bit varint
        // Write directly to output span to avoid stackalloc + copy overhead
        Span<byte> span = _output.GetSpan(10);
        int pos = 0;

        while (value >= 0x80)
        {
            span[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[pos++] = (byte)value;

        _output.Advance(pos);
        _bytesWritten += pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ZigZagEncode(int value)
    {
        return (uint)((value << 1) ^ (value >> 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ZigZagEncode(long value)
    {
        return (ulong)((value << 1) ^ (value >> 63));
    }

    /// <summary>
    /// Writes a boolean as a single byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolean(bool value)
    {
        WriteUInt8(value ? (byte)1 : (byte)0);
    }

    /// <summary>
    /// Writes a string with 2-byte length prefix (legacy format).
    /// </summary>
    // The public string writers no longer stackalloc, but they keep [SkipLocalsInit]: the released
    // package carries it, and package validation (CP0014) rejects removing an attribute.
    [SkipLocalsInit]
    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteInt16(-1);
            return;
        }

        WriteStringValue(value);
    }

    /// <summary>
    /// Writes a string's UTF-8 bytes without any length prefix.
    /// Use when length is written separately (e.g., with VarInt).
    /// </summary>
    [SkipLocalsInit]
    public void WriteStringContent(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        WriteStringContent(value.AsSpan());
    }

    /// <summary>
    /// Writes a string with 2-byte length prefix (legacy format) from a span.
    /// </summary>
    [SkipLocalsInit]
    public void WriteString(ReadOnlySpan<char> value)
    {
        WriteStringValue(value);
    }

    /// <summary>
    /// Writes a compact string with unsigned varint length prefix (flexible format).
    /// Length is encoded as length + 1 (0 means null).
    /// </summary>
    [SkipLocalsInit]
    public void WriteCompactString(string? value)
    {
        if (value is null)
        {
            WriteUnsignedVarInt(0);
            return;
        }

        WriteCompactStringValue(value);
    }

    /// <summary>
    /// Writes a compact string with unsigned varint length prefix (flexible format) from a span.
    /// </summary>
    [SkipLocalsInit]
    public void WriteCompactString(ReadOnlySpan<char> value)
    {
        WriteCompactStringValue(value);
    }

    // The string writers first reserve one byte per char and encode straight into the output.
    // That succeeds for ASCII (and whenever the writer hands back a larger span); only strings
    // that do not fit take the worst-case reservation. Nothing is staged in a scratch buffer.
    private void WriteStringValue(ReadOnlySpan<char> value)
    {
        if (value.Length > short.MaxValue)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value);
            throw new ArgumentException($"String exceeds maximum Kafka short-prefixed string length ({byteCount} bytes > {short.MaxValue}).", nameof(value));
        }

        Span<byte> span = _output.GetSpan(sizeof(short) + value.Length);
        if (!Encoding.UTF8.TryGetBytes(value, span[sizeof(short)..], out int actualBytes))
        {
            span = _output.GetSpan(sizeof(short) + Encoding.UTF8.GetMaxByteCount(value.Length));
            actualBytes = Encoding.UTF8.GetBytes(value, span[sizeof(short)..]);
        }

        if (actualBytes > short.MaxValue)
        {
            throw new ArgumentException($"String exceeds maximum Kafka short-prefixed string length ({actualBytes} bytes > {short.MaxValue}).", nameof(value));
        }

        BinaryPrimitives.WriteInt16BigEndian(span, (short)actualBytes);
        _output.Advance(sizeof(short) + actualBytes);
        _bytesWritten += sizeof(short) + actualBytes;
    }

    private void WriteStringContent(ReadOnlySpan<char> value)
    {
        Span<byte> span = _output.GetSpan(value.Length);
        if (!Encoding.UTF8.TryGetBytes(value, span, out int actualBytes))
        {
            span = _output.GetSpan(Encoding.UTF8.GetMaxByteCount(value.Length));
            actualBytes = Encoding.UTF8.GetBytes(value, span);
        }

        _output.Advance(actualBytes);
        _bytesWritten += actualBytes;
    }

    private void WriteCompactStringValue(ReadOnlySpan<char> value)
    {
        // Up to 126 UTF-8 bytes the length prefix (bytes + 1) is one varint byte, so the
        // string is encoded straight into place after it.
        if (value.Length < OneByteCompactStringLimit)
        {
            Span<byte> shortSpan = _output.GetSpan(1 + value.Length);
            if (Encoding.UTF8.TryGetBytes(value, shortSpan[1..], out int shortBytes)
                && shortBytes < OneByteCompactStringLimit)
            {
                shortSpan[0] = (byte)(shortBytes + 1);
                _output.Advance(1 + shortBytes);
                _bytesWritten += 1 + shortBytes;
                return;
            }
        }

        // Kafka caps every string field at short.MaxValue UTF-8 bytes, compact or not. A broker
        // cannot read a longer one and drops the connection, so reject it before sending.
        if (value.Length > short.MaxValue)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value);
            throw new ArgumentException($"String exceeds maximum Kafka string length ({byteCount} bytes > {short.MaxValue}).", nameof(value));
        }

        int maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
        Span<byte> span = _output.GetSpan(MaxUnsignedVarIntByteCount + maxByteCount);
        int actualBytes = Encoding.UTF8.GetBytes(value, span[MaxUnsignedVarIntByteCount..]);

        if (actualBytes > short.MaxValue)
        {
            throw new ArgumentException($"String exceeds maximum Kafka string length ({actualBytes} bytes > {short.MaxValue}).", nameof(value));
        }

        int lengthBytes = WriteVarUIntToSpan((uint)(actualBytes + 1), span);

        if (actualBytes > 0 && lengthBytes != MaxUnsignedVarIntByteCount)
        {
            span.Slice(MaxUnsignedVarIntByteCount, actualBytes).CopyTo(span[lengthBytes..]);
        }

        _output.Advance(lengthBytes + actualBytes);
        _bytesWritten += lengthBytes + actualBytes;
    }

    /// <summary>
    /// Writes a compact nullable string.
    /// </summary>
    public void WriteCompactNullableString(string? value)
    {
        WriteCompactString(value);
    }

    /// <summary>
    /// Writes raw bytes with 4-byte length prefix (legacy format).
    /// </summary>
    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteInt32(value.Length);
        WriteRawBytes(value);
    }

    /// <summary>
    /// Writes nullable bytes with 4-byte length prefix.
    /// </summary>
    public void WriteNullableBytes(ReadOnlySpan<byte> value, bool isNull)
    {
        if (isNull)
        {
            WriteInt32(-1);
            return;
        }

        WriteBytes(value);
    }

    /// <summary>
    /// Writes compact bytes with unsigned varint length prefix.
    /// </summary>
    public void WriteCompactBytes(ReadOnlySpan<byte> value)
    {
        WriteUnsignedVarInt(value.Length + 1);
        WriteRawBytes(value);
    }

    /// <summary>
    /// Writes compact nullable bytes.
    /// </summary>
    public void WriteCompactNullableBytes(ReadOnlySpan<byte> value, bool isNull)
    {
        if (isNull)
        {
            WriteUnsignedVarInt(0);
            return;
        }

        WriteCompactBytes(value);
    }

    /// <summary>
    /// Writes raw bytes without a length prefix.
    /// </summary>
    public void WriteRawBytes(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return;
        }

        Span<byte> span = _output.GetSpan(value.Length);
        value.CopyTo(span);
        _output.Advance(value.Length);
        _bytesWritten += value.Length;
    }

    /// <summary>
    /// Writes an array with 4-byte length prefix (legacy format).
    /// </summary>
    public void WriteArray<T>(ReadOnlySpan<T> items, WriteAction<T> writeItem)
    {
        WriteInt32(items.Length);
        foreach (ref readonly T item in items)
        {
            writeItem(ref this, item);
        }
    }

    /// <summary>
    /// Writes an array with 4-byte length prefix (legacy format).
    /// Zero-allocation overload for IReadOnlyList.
    /// </summary>
    public void WriteArray<T>(IReadOnlyList<T> items, WriteAction<T> writeItem)
    {
        WriteInt32(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            writeItem(ref this, items[i]);
        }
    }

    /// <summary>
    /// Writes an array with 4-byte length prefix (legacy format).
    /// Overload for collections that don't support indexed access (e.g., SortedDictionary).
    /// </summary>
    public void WriteArray<T>(IReadOnlyCollection<T> items, WriteAction<T> writeItem)
    {
        WriteInt32(items.Count);
        foreach (T item in items)
        {
            writeItem(ref this, item);
        }
    }

    /// <summary>
    /// Writes a nullable array with 4-byte length prefix.
    /// </summary>
    public void WriteNullableArray<T>(ReadOnlySpan<T> items, WriteAction<T> writeItem, bool isNull)
    {
        if (isNull)
        {
            WriteInt32(-1);
            return;
        }

        WriteArray(items, writeItem);
    }

    /// <summary>
    /// Writes a nullable array with 4-byte length prefix.
    /// Zero-allocation overload for IReadOnlyList.
    /// </summary>
    public void WriteNullableArray<T>(IReadOnlyList<T>? items, WriteAction<T> writeItem)
    {
        if (items is null)
        {
            WriteInt32(-1);
            return;
        }

        WriteArray(items, writeItem);
    }

    /// <summary>
    /// Writes a compact array with unsigned varint length prefix (flexible format).
    /// Length is encoded as length + 1 (0 means null).
    /// </summary>
    public void WriteCompactArray<T>(ReadOnlySpan<T> items, WriteAction<T> writeItem)
    {
        WriteUnsignedVarInt(items.Length + 1);
        foreach (ref readonly T item in items)
        {
            writeItem(ref this, item);
        }
    }

    /// <summary>
    /// Writes a compact array with unsigned varint length prefix (flexible format).
    /// Zero-allocation overload for IReadOnlyList.
    /// </summary>
    public void WriteCompactArray<T>(IReadOnlyList<T> items, WriteAction<T> writeItem)
    {
        WriteUnsignedVarInt(items.Count + 1);
        for (int i = 0; i < items.Count; i++)
        {
            writeItem(ref this, items[i]);
        }
    }

    /// <summary>
    /// Writes a compact nullable array.
    /// </summary>
    public void WriteCompactNullableArray<T>(ReadOnlySpan<T> items, WriteAction<T> writeItem, bool isNull)
    {
        if (isNull)
        {
            WriteUnsignedVarInt(0);
            return;
        }

        WriteCompactArray(items, writeItem);
    }

    /// <summary>
    /// Writes a compact nullable array.
    /// Zero-allocation overload for IReadOnlyList.
    /// </summary>
    public void WriteCompactNullableArray<T>(IReadOnlyList<T>? items, WriteAction<T> writeItem)
    {
        if (items is null)
        {
            WriteUnsignedVarInt(0);
            return;
        }

        WriteCompactArray(items, writeItem);
    }

    /// <summary>
    /// Writes an empty tagged fields section (for flexible versions).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEmptyTaggedFields()
    {
        WriteUnsignedVarInt(0);
    }

    /// <summary>
    /// Writes an array with 4-byte length prefix (legacy format).
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public void WriteArray<T, TState>(IReadOnlyList<T> items, WriteAction<T, TState> writeItem, TState state)
    {
        WriteInt32(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            writeItem(ref this, items[i], state);
        }
    }

    /// <summary>
    /// Writes a nullable array with 4-byte length prefix.
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public void WriteNullableArray<T, TState>(IReadOnlyList<T>? items, WriteAction<T, TState> writeItem, TState state)
    {
        if (items is null)
        {
            WriteInt32(-1);
            return;
        }

        WriteArray(items, writeItem, state);
    }

    /// <summary>
    /// Writes a compact array with unsigned varint length prefix (flexible format).
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public void WriteCompactArray<T, TState>(IReadOnlyList<T> items, WriteAction<T, TState> writeItem, TState state)
    {
        WriteUnsignedVarInt(items.Count + 1);
        for (int i = 0; i < items.Count; i++)
        {
            writeItem(ref this, items[i], state);
        }
    }

    /// <summary>
    /// Writes a compact array with unsigned varint length prefix (flexible format).
    /// State-passing span overload to avoid list wrappers on hot paths.
    /// </summary>
    public void WriteCompactArray<T, TState>(ReadOnlySpan<T> items, WriteAction<T, TState> writeItem, TState state)
    {
        WriteUnsignedVarInt(items.Length + 1);
        foreach (ref readonly T item in items)
        {
            writeItem(ref this, item, state);
        }
    }

    /// <summary>
    /// Writes a compact nullable array.
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public void WriteCompactNullableArray<T, TState>(IReadOnlyList<T>? items, WriteAction<T, TState> writeItem, TState state)
    {
        if (items is null)
        {
            WriteUnsignedVarInt(0);
            return;
        }

        WriteCompactArray(items, writeItem, state);
    }

    /// <summary>
    /// Delegate for writing a single item in an array.
    /// </summary>
    public delegate void WriteAction<T>(ref KafkaProtocolWriter writer, T item);

    /// <summary>
    /// Delegate for writing a single item in an array with state to avoid closure allocations.
    /// </summary>
    public delegate void WriteAction<T, TState>(ref KafkaProtocolWriter writer, T item, TState state);
}
