using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Dekaf.Internal;

namespace Dekaf.Protocol;

/// <summary>
/// Zero-allocation binary decoder for Kafka protocol messages.
/// This is a ref struct to ensure stack-only allocation and no GC pressure.
///
/// Optimized for contiguous memory (99%+ of cases) by using direct span operations
/// with a simple position index, avoiding SequenceReader overhead entirely.
/// Falls back to SequenceReader only for multi-segment sequences.
/// </summary>
public ref struct KafkaProtocolReader
{
    // Fast path: Direct span access for contiguous memory (99%+ of cases)
    private readonly ReadOnlySpan<byte> _span;
    private int _position;

    // Backing memory for zero-allocation slicing (when available)
    // This allows ReadMemorySlice() and GetRemainingSequence() to return
    // slices without allocating when the reader was constructed from Memory/array
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly bool _hasMemory;

    // Slow path: SequenceReader for multi-segment sequences (rare)
    // This is only allocated/used when data spans multiple segments
    private SequenceReader<byte> _reader;
    private readonly bool _isContiguous;

    // ShareFetch exposes opaque record slices; ownership can wait until parsing
    // confirms that at least one slice borrows the response frame.
    internal bool HasBorrowedMemory
    {
        get; private set;
    }

    internal void MarkBorrowedMemoryUsed()
    {
        HasBorrowedMemory = true;
    }

    /// <summary>
    /// Creates a reader from a byte array. This is the most common case.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KafkaProtocolReader(byte[] buffer)
    {
        _span = buffer;
        _memory = buffer;
        _hasMemory = true;
        _position = 0;
        _isContiguous = true;
        _reader = default;
    }

    /// <summary>
    /// Creates a reader from contiguous memory. This is the fast path used for most protocol parsing.
    /// Note: ReadMemorySlice() and GetRemainingSequence() will allocate when using this constructor
    /// since spans cannot be converted to Memory without copying.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KafkaProtocolReader(ReadOnlySpan<byte> buffer)
    {
        _span = buffer;
        _memory = default;
        _hasMemory = false;
        _position = 0;
        _isContiguous = true;
        _reader = default;
    }

    /// <summary>
    /// Creates a reader from a ReadOnlySequence. Uses fast path if data is in a single segment.
    /// </summary>
    public KafkaProtocolReader(ReadOnlySequence<byte> buffer)
    {
        if (buffer.IsSingleSegment)
        {
            // Fast path: Single segment - use direct span access
            _span = buffer.First.Span;
            _memory = buffer.First;
            _hasMemory = true;
            _position = 0;
            _isContiguous = true;
            _reader = default;
        }
        else
        {
            // Slow path: Multi-segment - use SequenceReader
            _span = default;
            _memory = default;
            _hasMemory = false;
            _position = 0;
            _isContiguous = false;
            _reader = new SequenceReader<byte>(buffer);
        }
    }

    /// <summary>
    /// Creates a reader from ReadOnlyMemory. Always uses fast path since Memory is contiguous.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KafkaProtocolReader(ReadOnlyMemory<byte> buffer)
    {
        _span = buffer.Span;
        _memory = buffer;
        _hasMemory = true;
        _position = 0;
        _isContiguous = true;
        _reader = default;
    }

    public readonly long Consumed => _isContiguous ? _position : _reader.Consumed;
    public readonly long Remaining => _isContiguous ? _span.Length - _position : _reader.Remaining;
    public readonly bool End => _isContiguous ? _position >= _span.Length : _reader.End;

    /// <summary>
    /// Returns the last <paramref name="count"/> consumed bytes as one span when the reader is
    /// over contiguous memory, so a caller can checksum a run of fields it has already parsed.
    /// Returns false for multi-segment readers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool TryGetConsumedSpan(int count, out ReadOnlySpan<byte> consumed)
    {
        if (_isContiguous && (uint)count <= (uint)_position)
        {
            consumed = _span.Slice(_position - count, count);
            return true;
        }

        consumed = default;
        return false;
    }

    /// <summary>
    /// True when <see cref="ReadMemorySlice(int)"/> must copy: the reader was constructed
    /// over a <see cref="ReadOnlySpan{T}"/>, which has no backing memory to slice. Lets a
    /// caller that would otherwise slice many fields take one copy of the enclosing region
    /// and slice that instead.
    /// </summary>
    internal readonly bool SlicesCopy => _isContiguous && !_hasMemory;

    /// <summary>
    /// Reads the next <paramref name="count"/> bytes as one span when the reader is over contiguous
    /// memory and that many bytes remain, so a caller can decode a fixed-size structure with a
    /// single bounds check. Returns false, consuming nothing, otherwise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReadContiguousSpan(int count, out ReadOnlySpan<byte> span)
    {
        int position = _position;
        if (_isContiguous && (uint)count <= (uint)(_span.Length - position))
        {
            span = _span.Slice(position, count);
            _position = position + count;
            return true;
        }

        span = default;
        return false;
    }

    /// <summary>
    /// Checks that <paramref name="size"/> bytes remain in contiguous mode, advances past them and
    /// returns a reference to the first, so fixed-width reads pay one unsigned bounds check.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte AdvanceContiguous(int size)
    {
        int position = _position;
        if ((uint)(_span.Length - position) < (uint)size)
        {
            ThrowInsufficientData();
        }

        _position = position + size;
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(_span), (nint)(uint)position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public sbyte ReadInt8()
    {
        if (_isContiguous)
        {
            ReadOnlySpan<byte> span = _span;
            int position = _position;
            if ((uint)position >= (uint)span.Length)
            {
                ThrowInsufficientData();
            }

            _position = position + 1;
            return (sbyte)span[position];
        }

        return ReadInt8Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private sbyte ReadInt8Slow()
    {
        if (!_reader.TryRead(out byte value))
        {
            ThrowInsufficientData();
        }

        return (sbyte)value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadUInt8()
    {
        if (_isContiguous)
        {
            ReadOnlySpan<byte> span = _span;
            int position = _position;
            if ((uint)position >= (uint)span.Length)
            {
                ThrowInsufficientData();
            }

            _position = position + 1;
            return span[position];
        }

        return ReadUInt8Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte ReadUInt8Slow()
    {
        if (!_reader.TryRead(out byte value))
        {
            ThrowInsufficientData();
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadInt16()
    {
        if (_isContiguous)
        {
            short value = Unsafe.ReadUnaligned<short>(ref AdvanceContiguous(sizeof(short)));
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        return ReadInt16Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private short ReadInt16Slow()
    {
        if (_reader.UnreadSpan.Length >= 2)
        {
            short result = BinaryPrimitives.ReadInt16BigEndian(_reader.UnreadSpan);
            _reader.Advance(2);
            return result;
        }

        Span<byte> buffer = stackalloc byte[2];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(2);
        return BinaryPrimitives.ReadInt16BigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32()
    {
        if (_isContiguous)
        {
            int value = Unsafe.ReadUnaligned<int>(ref AdvanceContiguous(sizeof(int)));
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        return ReadInt32Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReadInt32Slow()
    {
        if (_reader.UnreadSpan.Length >= 4)
        {
            int result = BinaryPrimitives.ReadInt32BigEndian(_reader.UnreadSpan);
            _reader.Advance(4);
            return result;
        }

        Span<byte> buffer = stackalloc byte[4];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(4);
        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadInt64()
    {
        if (_isContiguous)
        {
            long value = Unsafe.ReadUnaligned<long>(ref AdvanceContiguous(sizeof(long)));
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        return ReadInt64Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ReadInt64Slow()
    {
        if (_reader.UnreadSpan.Length >= 8)
        {
            long result = BinaryPrimitives.ReadInt64BigEndian(_reader.UnreadSpan);
            _reader.Advance(8);
            return result;
        }

        Span<byte> buffer = stackalloc byte[8];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(8);
        return BinaryPrimitives.ReadInt64BigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUInt16()
    {
        if (_isContiguous)
        {
            ushort value = Unsafe.ReadUnaligned<ushort>(ref AdvanceContiguous(sizeof(ushort)));
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        return ReadUInt16Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort ReadUInt16Slow()
    {
        if (_reader.UnreadSpan.Length >= 2)
        {
            ushort result = BinaryPrimitives.ReadUInt16BigEndian(_reader.UnreadSpan);
            _reader.Advance(2);
            return result;
        }

        Span<byte> buffer = stackalloc byte[2];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(2);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32()
    {
        if (_isContiguous)
        {
            uint value = Unsafe.ReadUnaligned<uint>(ref AdvanceContiguous(sizeof(uint)));
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        return ReadUInt32Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint ReadUInt32Slow()
    {
        if (_reader.UnreadSpan.Length >= 4)
        {
            uint result = BinaryPrimitives.ReadUInt32BigEndian(_reader.UnreadSpan);
            _reader.Advance(4);
            return result;
        }

        Span<byte> buffer = stackalloc byte[4];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(4);
        return BinaryPrimitives.ReadUInt32BigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Guid ReadUuid()
    {
        if (_isContiguous)
        {
            if (_position + 16 > _span.Length)
            {
                ThrowInsufficientData();
            }

            Guid result = Dekaf.KafkaGuid.ReadBigEndian(_span.Slice(_position, 16));
            _position += 16;
            return result;
        }

        return ReadUuidSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Guid ReadUuidSlow()
    {
        if (_reader.UnreadSpan.Length >= 16)
        {
            Guid result = Dekaf.KafkaGuid.ReadBigEndian(_reader.UnreadSpan[..16]);
            _reader.Advance(16);
            return result;
        }

        Span<byte> buffer = stackalloc byte[16];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(16);
        return Dekaf.KafkaGuid.ReadBigEndian(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ReadFloat64()
    {
        if (_isContiguous)
        {
            long bits = Unsafe.ReadUnaligned<long>(ref AdvanceContiguous(sizeof(long)));
            return BitConverter.Int64BitsToDouble(BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(bits) : bits);
        }

        return ReadFloat64Slow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double ReadFloat64Slow()
    {
        if (_reader.UnreadSpan.Length >= 8)
        {
            double result = BinaryPrimitives.ReadDoubleBigEndian(_reader.UnreadSpan);
            _reader.Advance(8);
            return result;
        }

        Span<byte> buffer = stackalloc byte[8];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(8);
        return BinaryPrimitives.ReadDoubleBigEndian(buffer);
    }

    /// <summary>
    /// Reads a variable-length integer using ZigZag decoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVarInt()
    {
        uint value = ReadVarUInt();
        return ZigZagDecode(value);
    }

    /// <summary>
    /// Reads a variable-length long using ZigZag decoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadVarLong()
    {
        ulong value = ReadVarULong();
        return ZigZagDecode(value);
    }

    /// <summary>
    /// Reads an unsigned variable-length integer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadUnsignedVarInt()
    {
        uint value = ReadVarUInt();
        if (value > int.MaxValue)
        {
            ThrowInvalidProtocolData();
        }

        return (int)value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadVarUInt()
    {
        if (_isContiguous)
        {
            return ReadVarUIntFast();
        }

        return ReadVarUIntSlow();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadVarUIntFast()
    {
        ReadOnlySpan<byte> span = _span;
        int position = _position;
        if ((uint)position >= (uint)span.Length)
        {
            ThrowInsufficientData();
        }

        // Fast path: single byte (0-127) - most common case
        uint b0 = span[position];
        if (b0 < 0x80)
        {
            _position = position + 1;
            return b0;
        }

        // Two-byte path (128-16383) - second most common
        if ((uint)(position + 1) >= (uint)span.Length)
        {
            ThrowInsufficientData();
        }

        uint b1 = span[position + 1];
        if (b1 < 0x80)
        {
            _position = position + 2;
            return (b0 & 0x7F) | (b1 << 7);
        }

        // Three-byte path (16384-2097151). ZigZag doubles positive values, so record lengths
        // and value lengths from 8 KiB up to 1 MiB take three bytes.
        if ((uint)(position + 2) < (uint)span.Length)
        {
            uint b2 = span[position + 2];
            if (b2 < 0x80)
            {
                _position = position + 3;
                return (b0 & 0x7F) | ((b1 & 0x7F) << 7) | (b2 << 14);
            }
        }

        // Start slow path at byte 2 with partial result from the two bytes already peeked
        _position = position + 2;
        return ReadVarUIntSlowContiguous((b0 & 0x7F) | ((b1 & 0x7F) << 7), shift: 14);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint ReadVarUIntSlowContiguous(uint result, int shift)
    {
        int position = _position;
        int maxBytes = (35 - shift) / 7;
        if (_span.Length - position >= maxBytes)
        {
            // Every byte the encoding may still use is present: decode without per-byte bounds checks.
            ref byte next = ref Unsafe.Add(ref MemoryMarshal.GetReference(_span), (nint)(uint)position);
            for (int i = 0; i < maxBytes; i++)
            {
                byte b = Unsafe.Add(ref next, i);
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    ThrowIfVarUIntOverflows(b, shift);
                    _position = position + i + 1;
                    return result;
                }

                shift += 7;
            }

            ThrowMalformedVarInt();
        }

        while (shift < 35)
        {
            if (_position >= _span.Length)
            {
                ThrowInsufficientData();
            }

            byte b = _span[_position++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                ThrowIfVarUIntOverflows(b, shift);
                return result;
            }

            shift += 7;
        }

        ThrowMalformedVarInt();
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint ReadVarUIntSlow()
    {
        uint result = 0;
        int shift = 0;

        while (shift < 35)
        {
            if (!_reader.TryRead(out byte b))
            {
                ThrowInsufficientData();
            }

            result |= (uint)(b & 0x7F) << shift;

            if ((b & 0x80) == 0)
            {
                ThrowIfVarUIntOverflows(b, shift);
                return result;
            }

            shift += 7;
        }

        ThrowMalformedVarInt();
        return 0; // Unreachable
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadVarULong()
    {
        if (_isContiguous)
        {
            return ReadVarULongFast();
        }

        return ReadVarULongSlow();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadVarULongFast()
    {
        ReadOnlySpan<byte> span = _span;
        int position = _position;
        if ((uint)position >= (uint)span.Length)
        {
            ThrowInsufficientData();
        }

        // Fast path: single byte (0-127) - most common for small timestamp deltas
        uint b0 = span[position];
        if (b0 < 0x80)
        {
            _position = position + 1;
            return b0;
        }

        // Two-byte path (128-16383) - second most common
        if ((uint)(position + 1) >= (uint)span.Length)
        {
            ThrowInsufficientData();
        }

        uint b1 = span[position + 1];
        if (b1 < 0x80)
        {
            _position = position + 2;
            return (b0 & 0x7F) | (b1 << 7);
        }

        // Start slow path at byte 2 with partial result from the two bytes already peeked
        _position = position + 2;
        return ReadVarULongSlowContiguous((b0 & 0x7F) | ((b1 & 0x7F) << 7), shift: 14);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong ReadVarULongSlowContiguous(ulong result, int shift)
    {
        int position = _position;
        int maxBytes = (70 - shift) / 7;
        if (_span.Length - position >= maxBytes)
        {
            // Every byte the encoding may still use is present: decode without per-byte bounds checks.
            ref byte next = ref Unsafe.Add(ref MemoryMarshal.GetReference(_span), (nint)(uint)position);
            for (int i = 0; i < maxBytes; i++)
            {
                byte b = Unsafe.Add(ref next, i);
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    ThrowIfVarULongOverflows(b, shift);
                    _position = position + i + 1;
                    return result;
                }

                shift += 7;
            }

            ThrowMalformedVarInt();
        }

        while (shift < 70)
        {
            if (_position >= _span.Length)
            {
                ThrowInsufficientData();
            }

            byte b = _span[_position++];
            result |= (ulong)(b & 0x7F) << shift;

            if ((b & 0x80) == 0)
            {
                ThrowIfVarULongOverflows(b, shift);
                return result;
            }

            shift += 7;
        }

        ThrowMalformedVarInt();
        return 0; // Unreachable
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong ReadVarULongSlow()
    {
        ulong result = 0;
        int shift = 0;

        while (shift < 70)
        {
            if (!_reader.TryRead(out byte b))
            {
                ThrowInsufficientData();
            }

            result |= (ulong)(b & 0x7F) << shift;

            if ((b & 0x80) == 0)
            {
                ThrowIfVarULongOverflows(b, shift);
                return result;
            }

            shift += 7;
        }

        ThrowMalformedVarInt();
        return 0; // Unreachable
    }

    /// <summary>
    /// Reads a ZigZag varint from <paramref name="span"/> at <paramref name="position"/> and advances it,
    /// with the same errors as <see cref="ReadVarInt()"/>. Lets a caller walk an already-bounded span
    /// without constructing a reader over it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ReadVarInt(ReadOnlySpan<byte> span, ref int position)
    {
        if ((uint)position < (uint)span.Length)
        {
            byte b0 = span[position];
            if ((b0 & 0x80) == 0)
            {
                position++;
                return ZigZagDecode(b0);
            }
        }

        return ZigZagDecode(ReadVarUIntSlow(span, ref position));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadVarUIntSlow(ReadOnlySpan<byte> span, ref int position)
    {
        uint result = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            if ((uint)position >= (uint)span.Length)
            {
                ThrowInsufficientData();
            }

            byte b = span[position++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                ThrowIfVarUIntOverflows(b, shift);
                return result;
            }
        }

        ThrowMalformedVarInt();
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ZigZagDecode(uint value)
    {
        return (int)(value >> 1) ^ -(int)(value & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ZigZagDecode(ulong value)
    {
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    /// <summary>
    /// Reads a boolean as a single byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBoolean()
    {
        return ReadUInt8() != 0;
    }

    /// <summary>
    /// Reads a string with 2-byte length prefix (legacy format).
    /// </summary>
    public string? ReadString()
    {
        short length = ReadInt16();
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        return ReadStringContent(length);
    }

    internal string? ReadInternedString(Utf8StringInternCache cache)
    {
        short length = ReadInt16();
        return length < 0 ? null : ReadInternedStringContent(cache, length);
    }

    /// <summary>
    /// Reads a compact string with unsigned varint length prefix (flexible format).
    /// Length is encoded as length + 1 (0 means null).
    /// </summary>
    public string? ReadCompactString()
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        return ReadStringContent(length);
    }

    /// <summary>
    /// Reads a compact non-nullable string.
    /// </summary>
    public string ReadCompactNonNullableString()
    {
        return ReadCompactString() ?? string.Empty;
    }

    /// <summary>
    /// Reads compact string bytes without decoding them.
    /// Length is encoded as length + 1 (0 means null).
    /// </summary>
    public ReadOnlyMemory<byte>? ReadCompactStringBytes()
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        return ReadMemorySlice(length);
    }

    internal string? ReadCompactInternedString(Utf8StringInternCache cache)
    {
        int length = ReadUnsignedVarInt() - 1;
        return length < 0 ? null : ReadInternedStringContent(cache, length);
    }

    private string ReadInternedStringContent(Utf8StringInternCache cache, int length)
    {
        if (length == 0)
        {
            return string.Empty;
        }

        ValidateReadableLength(length);
        if (_isContiguous)
        {
            string result = cache.Intern(_span.Slice(_position, length));
            _position += length;
            return result;
        }

        return ReadInternedStringContentSlow(cache, length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ReadInternedStringContentSlow(Utf8StringInternCache cache, int length)
    {
        if (_reader.UnreadSpan.Length >= length)
        {
            string result = cache.Intern(_reader.UnreadSpan[..length]);
            _reader.Advance(length);
            return result;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!_reader.TryCopyTo(buffer.AsSpan(0, length)))
            {
                ThrowInsufficientData();
            }

            _reader.Advance(length);
            return cache.Intern(buffer.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads string content of the specified length without additional allocation for single-segment data.
    /// </summary>
    public string ReadStringContent(int length)
    {
        if (length == 0)
        {
            return string.Empty;
        }

        ValidateReadableLength(length);

        if (_isContiguous)
        {
            string result = Encoding.UTF8.GetString(_span.Slice(_position, length));
            _position += length;
            return result;
        }

        return ReadStringContentSlow(length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ReadStringContentSlow(int length)
    {
        if (_reader.UnreadSpan.Length >= length)
        {
            string result = Encoding.UTF8.GetString(_reader.UnreadSpan[..length]);
            _reader.Advance(length);
            return result;
        }

        // Slow path: data spans multiple segments
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!_reader.TryCopyTo(buffer.AsSpan(0, length)))
            {
                ThrowInsufficientData();
            }

            _reader.Advance(length);
            return Encoding.UTF8.GetString(buffer.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads bytes with 4-byte length prefix (legacy format).
    /// </summary>
    public byte[]? ReadBytes()
    {
        int length = ReadInt32();
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        return ReadBytesContent(length);
    }

    /// <summary>
    /// Reads compact bytes with unsigned varint length prefix.
    /// </summary>
    public byte[]? ReadCompactBytes()
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        return ReadBytesContent(length);
    }

    private byte[] ReadBytesContent(int length)
    {
        ValidateReadableLength(length);

        byte[] result = new byte[length];
        if (_isContiguous)
        {
            _span.Slice(_position, length).CopyTo(result);
            _position += length;
            return result;
        }

        if (!_reader.TryCopyTo(result))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(length);
        return result;
    }

    /// <summary>
    /// Reads raw bytes without a length prefix into the provided span.
    /// </summary>
    public void ReadRawBytes(Span<byte> destination)
    {
        if (_isContiguous)
        {
            if (_position > _span.Length - destination.Length)
            {
                ThrowInsufficientData();
            }

            _span.Slice(_position, destination.Length).CopyTo(destination);
            _position += destination.Length;
            return;
        }

        if (!_reader.TryCopyTo(destination))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(destination.Length);
    }

    /// <summary>
    /// Reads raw bytes and returns them as an array.
    /// </summary>
    public byte[] ReadRawBytes(int count)
    {
        if (count == 0)
        {
            return [];
        }

        ValidateReadableLength(count);

        byte[] result = new byte[count];
        ReadRawBytes(result);
        return result;
    }

    /// <summary>
    /// Reads a slice of the underlying buffer as ReadOnlyMemory without copying,
    /// if the data is in a single contiguous segment. Falls back to copying if data spans segments.
    /// This is optimized for the common case where protocol messages fit in a single buffer segment.
    /// </summary>
    public ReadOnlyMemory<byte> ReadMemorySlice(int count)
    {
        if (count == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        ValidateReadableLength(count);

        // Fast path: Return a slice of the backing memory (zero-allocation)
        if (_isContiguous && _hasMemory)
        {
            ReadOnlyMemory<byte> result = _memory.Slice(_position, count);
            _position += count;
            return result;
        }

        // Fallback for span-only mode: must allocate since spans can't become Memory
        if (_isContiguous)
        {
            byte[] result = _span.Slice(_position, count).ToArray();
            _position += count;
            return result;
        }

        // Multi-segment: try fast path first
        if (_reader.UnreadSpan.Length >= count)
        {
            // Get the underlying memory from the current position
            ReadOnlySequence<byte> sequence = _reader.UnreadSequence;
            ReadOnlyMemory<byte> first = sequence.First;
            ReadOnlyMemory<byte> result = first.Slice(0, count);
            _reader.Advance(count);
            return result;
        }

        // Slow path: data spans multiple segments, need to copy
        byte[] buffer = new byte[count];
        if (!_reader.TryCopyTo(buffer))
        {
            ThrowInsufficientData();
        }

        _reader.Advance(count);
        return buffer;
    }

    // Record and header readers construct contiguous-memory readers. Keep their
    // slicing path small enough to inline without expanding the general reader.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlyMemory<byte> ReadContiguousMemorySlice(int count)
    {
        if (!_isContiguous || !_hasMemory)
        {
            return ReadMemorySliceFallback(count);
        }

        if (count == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        ValidateReadableLength(count);
        ReadOnlyMemory<byte> result = _memory.Slice(_position, count);
        _position += count;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReadOnlyMemory<byte> ReadMemorySliceFallback(int count)
    {
        return ReadMemorySlice(count);
    }

    /// <summary>
    /// Reads a slice like <see cref="ReadMemorySlice(int)"/>, but fails with
    /// <see cref="InsufficientDataException"/> when the slice would extend past
    /// <paramref name="limit"/>, an absolute <see cref="Consumed"/> offset. Lets a
    /// length-prefixed body be parsed in place with the same bounds a reader sliced to
    /// that length would enforce, without constructing one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlyMemory<byte> ReadMemorySlice(int count, long limit)
    {
        if (count > limit - Consumed)
        {
            ThrowInsufficientData();
        }

        if (_isContiguous && _hasMemory)
        {
            // Record keys, values and header values arrive here. Slice the backing memory
            // directly rather than re-dispatching through the general ReadMemorySlice.
            int position = _position;
            int remaining = _span.Length - position;
            if ((uint)count > (uint)remaining)
            {
                ThrowInvalidLength(count, remaining);
            }

            _position = position + count;
            return count == 0 ? ReadOnlyMemory<byte>.Empty : _memory.Slice(position, count);
        }

        return ReadMemorySliceFallback(count);
    }

    /// <summary>
    /// Reads <paramref name="length"/> UTF-8 bytes bounded by <paramref name="limit"/> (an absolute
    /// <see cref="Consumed"/> offset) and interns them from the span, without materializing a
    /// <see cref="ReadOnlyMemory{T}"/> slice or, on span-backed readers, copying to an array.
    /// Fails exactly as <see cref="ReadMemorySlice(int, long)"/> would for the same length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string ReadInternedString(Utf8StringInternCache cache, int length, long limit)
    {
        if (length > limit - Consumed)
        {
            ThrowInsufficientData();
        }

        if (_isContiguous)
        {
            int position = _position;
            int remaining = _span.Length - position;
            if ((uint)length > (uint)remaining)
            {
                ThrowInvalidLength(length, remaining);
            }

            string result = cache.Intern(_span.Slice(position, length));
            _position = position + length;
            return result;
        }

        return ReadInternedStringSlow(cache, length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ReadInternedStringSlow(Utf8StringInternCache cache, int length)
    {
        return cache.Intern(ReadMemorySlice(length));
    }

    /// <summary>
    /// Reads an array with 4-byte length prefix (legacy format).
    /// </summary>
    public T[] ReadArray<T>(ReadFunc<T> readItem)
    {
        int length = ReadInt32();
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a legacy array whose elements have a known minimum encoded size, bounding
    /// hostile counts before the array allocation.
    /// </summary>
    public T[] ReadArray<T>(ReadFunc<T> readItem, int minElementSize, int maxCount)
    {
        int length = ReadInt32();
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a nullable array with 4-byte length prefix (legacy format).
    /// </summary>
    public T[]? ReadNullableArray<T>(ReadFunc<T> readItem)
    {
        int length = ReadInt32();
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact array with unsigned varint length prefix (flexible format).
    /// </summary>
    public T[] ReadCompactArray<T>(ReadFunc<T> readItem)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact array whose elements have a known minimum encoded size, bounding
    /// hostile counts against the remaining payload and an absolute cap before the
    /// array allocation.
    /// </summary>
    public T[] ReadCompactArray<T>(ReadFunc<T> readItem, int minElementSize, int maxCount)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact nullable array with unsigned varint length prefix (flexible format).
    /// </summary>
    public T[]? ReadCompactNullableArray<T>(ReadFunc<T> readItem)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact nullable array whose elements have a known minimum encoded size,
    /// bounding hostile counts before the array allocation.
    /// </summary>
    public T[]? ReadCompactNullableArray<T>(ReadFunc<T> readItem, int minElementSize, int maxCount)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this);
        }

        return result;
    }

    /// <summary>
    /// Skips tagged fields (for flexible versions).
    /// </summary>
    public void SkipTaggedFields()
    {
        int numFields = ReadUnsignedVarInt();
        for (int i = 0; i < numFields; i++)
        {
            _ = ReadUnsignedVarInt(); // tag
            int size = ReadUnsignedVarInt();
            Skip(size);
        }
    }

    /// <summary>
    /// Skips a specified number of bytes.
    /// </summary>
    public void Skip(int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (_isContiguous)
        {
            if (_position > _span.Length - count)
            {
                ThrowInsufficientData();
            }

            _position += count;
            return;
        }

        if (_reader.Remaining < count)
        {
            ThrowInsufficientData();
        }

        _reader.Advance(count);
    }

    /// <summary>
    /// Gets the remaining unread data as a sequence.
    /// </summary>
    public readonly ReadOnlySequence<byte> GetRemainingSequence()
    {
        // Fast path: Return a slice of the backing memory (zero-allocation)
        if (_isContiguous && _hasMemory)
        {
            return new ReadOnlySequence<byte>(_memory.Slice(_position));
        }

        // Fallback for span-only mode: must allocate since spans can't become Memory
        if (_isContiguous)
        {
            return new ReadOnlySequence<byte>(_span.Slice(_position).ToArray());
        }

        return _reader.UnreadSequence;
    }

    /// <summary>
    /// Reads an array with 4-byte length prefix (legacy format).
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public T[] ReadArray<T, TState>(ReadFunc<T, TState> readItem, TState state)
    {
        int length = ReadInt32();
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a legacy array whose elements have a known minimum encoded size, bounding
    /// hostile counts before the array allocation. State-passing overload avoids closures.
    /// </summary>
    public T[] ReadArray<T, TState>(
        ReadFunc<T, TState> readItem,
        TState state,
        int minElementSize,
        int maxCount)
    {
        int length = ReadInt32();
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a nullable array with 4-byte length prefix (legacy format).
    /// </summary>
    public T[]? ReadNullableArray<T, TState>(ReadFunc<T, TState> readItem, TState state)
    {
        int length = ReadInt32();
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a nullable legacy array whose elements have a known minimum encoded size,
    /// bounding hostile counts before the array allocation. State-passing overload to
    /// avoid closure allocations.
    /// </summary>
    public T[]? ReadNullableArray<T, TState>(
        ReadFunc<T, TState> readItem,
        TState state,
        int minElementSize,
        int maxCount)
    {
        int length = ReadInt32();
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact array with unsigned varint length prefix (flexible format).
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public T[] ReadCompactArray<T, TState>(ReadFunc<T, TState> readItem, TState state)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact array whose elements have a known minimum encoded size, bounding
    /// hostile counts against the remaining payload and an absolute cap before the
    /// array allocation. State-passing overload to avoid closure allocations.
    /// </summary>
    public T[] ReadCompactArray<T, TState>(ReadFunc<T, TState> readItem, TState state, int minElementSize, int maxCount)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length <= 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact nullable array with unsigned varint length prefix (flexible format).
    /// State-passing overload to avoid closure allocations.
    /// </summary>
    public T[]? ReadCompactNullableArray<T, TState>(ReadFunc<T, TState> readItem, TState state)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads a compact nullable array whose elements have a known minimum encoded size,
    /// bounding hostile counts before the array allocation. State-passing overload to
    /// avoid closure allocations.
    /// </summary>
    public T[]? ReadCompactNullableArray<T, TState>(
        ReadFunc<T, TState> readItem,
        TState state,
        int minElementSize,
        int maxCount)
    {
        int length = ReadUnsignedVarInt() - 1;
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return [];
        }

        ValidateReadableLength(length, minElementSize, maxCount);

        var result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = readItem(ref this, state);
        }

        return result;
    }

    /// <summary>
    /// Reads an array with 4-byte length prefix into a pre-existing list to avoid allocating a new array.
    /// The list is cleared before use. Returns the count of items read.
    /// </summary>
    public int ReadArrayInto<T, TState>(List<T> destination, ReadFunc<T, TState> readItem, TState state)
    {
        destination.Clear();
        int length = ReadInt32();
        if (length <= 0)
        {
            return 0;
        }

        ValidateReadableLength(length);

        for (int i = 0; i < length; i++)
        {
            destination.Add(readItem(ref this, state));
        }

        return length;
    }

    /// <summary>
    /// Reads a compact array with unsigned varint length prefix into a pre-existing list to avoid allocating a new array.
    /// The list is cleared before use. Returns the count of items read.
    /// </summary>
    public int ReadCompactArrayInto<T, TState>(List<T> destination, ReadFunc<T, TState> readItem, TState state)
    {
        destination.Clear();
        int length = ReadUnsignedVarInt() - 1;
        if (length <= 0)
        {
            return 0;
        }

        ValidateReadableLength(length);

        for (int i = 0; i < length; i++)
        {
            destination.Add(readItem(ref this, state));
        }

        return length;
    }

    /// <summary>
    /// Delegate for reading a single item in an array.
    /// </summary>
    public delegate T ReadFunc<out T>(ref KafkaProtocolReader reader);

    /// <summary>
    /// Delegate for reading a single item in an array with state to avoid closure allocations.
    /// </summary>
    public delegate T ReadFunc<out T, in TState>(ref KafkaProtocolReader reader, TState state);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void ValidateReadableLength(int length)
    {
        if (length < 0 || Remaining < length)
        {
            ThrowInvalidLength(length, Remaining);
        }
    }

    /// <summary>
    /// Validates that an element count is plausible given the minimum wire size of each element
    /// and an absolute per-array cap. Long multiplication keeps hostile counts near
    /// <see cref="int.MaxValue"/> from overflowing; the cap bounds the in-memory allocation,
    /// which can be an order of magnitude larger than the wire minimum.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void ValidateReadableLength(int count, int minElementSize, int maxCount)
    {
        if (count < 0 || Remaining < (long)count * minElementSize)
        {
            ThrowInvalidLength(count, Remaining);
        }

        if (count > maxCount)
        {
            ThrowCountExceedsMaximum(count, maxCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCountExceedsMaximum(int count, int maxCount)
    {
        throw new MalformedProtocolDataException(
            $"Invalid protocol data: claimed element count {count} exceeds maximum {maxCount}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowInsufficientData()
    {
        throw new InsufficientDataException();
    }

    // The fifth byte of a 32-bit varint carries only 4 payload bits and the tenth byte of a
    // 64-bit varint only 1. The shift would silently drop any higher bits, so an out-of-range
    // encoding must be rejected rather than decoded as a smaller value.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ThrowIfVarUIntOverflows(byte terminalByte, int shift)
    {
        if (shift == 28 && terminalByte > 0x0F)
        {
            ThrowMalformedVarInt();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ThrowIfVarULongOverflows(byte terminalByte, int shift)
    {
        if (shift == 63 && terminalByte > 0x01)
        {
            ThrowMalformedVarInt();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowMalformedVarInt()
    {
        throw new MalformedProtocolDataException("Malformed variable-length integer");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidProtocolData()
    {
        throw new MalformedProtocolDataException("Invalid protocol data: unsigned varint exceeds Int32 range");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidLength(int length, long remaining)
    {
        throw new MalformedProtocolDataException(
            $"Invalid protocol data: claimed length {length} exceeds remaining data {remaining}");
    }
}
