using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dekaf.Serialization;

namespace Dekaf.Protocol.Records;

/// <summary>
/// A single record within a RecordBatch.
/// Uses variable-length encoding for efficiency.
/// Key and Value use ReadOnlyMemory to avoid copying data from the network buffer.
/// This is a struct to avoid heap allocations in the hot path.
/// </summary>
public readonly record struct Record
{
    // Length varint plus six mandatory one-byte body fields.
    internal const int MinimumEncodedSize = 7;

    // Even empty headers need two wire bytes. This limit already represents at least
    // 512 KiB of header metadata while bounding pooled-array amplification and parse work.
    internal const int MaxReasonableHeaderCount = 256 * 1024;

    public int Length
    {
        get; init;
    }
    public byte Attributes
    {
        get; init;
    }
    public long TimestampDelta
    {
        get; init;
    }
    public int OffsetDelta
    {
        get; init;
    }
    public ReadOnlyMemory<byte> Key
    {
        get; init;
    }
    public ReadOnlyMemory<byte> Value
    {
        get; init;
    }
    public Header[]? Headers
    {
        get; init;
    }

    /// <summary>
    /// The number of valid headers in the Headers array.
    /// Required because the array may be rented from ArrayPool and oversized.
    /// </summary>
    public int HeaderCount
    {
        get; init;
    }

    private int RoutedHeaderIndex0
    {
        get; init;
    }
    private int RoutedHeaderIndex1
    {
        get; init;
    }
    private int RoutedHeaderTailOffset
    {
        get; init;
    }

    /// <summary>
    /// Returns true if the key is null (empty memory with special flag).
    /// </summary>
    public bool IsKeyNull
    {
        get; init;
    }

    /// <summary>
    /// Returns true if the value is null (empty memory with special flag).
    /// </summary>
    public bool IsValueNull
    {
        get; init;
    }

    /// <summary>
    /// Pre-computed body size to avoid redundant calculation during Write().
    /// Set at record creation time; 0 means not pre-computed (use CalculateBodySize()).
    /// </summary>
    internal int CachedBodySize
    {
        get; init;
    }

    /// <summary>
    /// Gets the effective header count, handling both exact-sized and pooled arrays.
    /// </summary>
    /// <remarks>
    /// Invariant: HeaderCount always equals the actual number of valid headers.
    /// When Headers is a pooled array (from Record.Read), HeaderCount &lt; Headers.Length is expected.
    /// When Headers is an exact-sized array (from producer path), HeaderCount == Headers.Length.
    /// </remarks>
    internal int EffectiveHeaderCount => Headers is null ? 0 : HeaderCount;

    /// <summary>
    /// Writes the record to the protocol writer.
    /// </summary>
    public void Write(ref KafkaProtocolWriter writer)
    {
        int headerCount = EffectiveHeaderCount;
        int bodySize = CachedBodySize > 0
            ? CachedBodySize
            : ComputeBodySize(TimestampDelta, OffsetDelta, IsKeyNull, Key.Length, IsValueNull, Value.Length, Headers, headerCount);
        int encodedSize = checked(VarIntSize(bodySize) + bodySize);

        // One reservation and one Advance per record instead of one interface call pair per field.
        IBufferWriter<byte> output = writer.BufferWriter;
        Encode(
            output.GetSpan(encodedSize)[..encodedSize],
            bodySize,
            Attributes,
            TimestampDelta,
            OffsetDelta,
            Key.Span,
            IsKeyNull,
            Value.Span,
            IsValueNull,
            Headers is null ? ReadOnlySpan<Header>.Empty : Headers.AsSpan(0, headerCount));
        output.Advance(encodedSize);
        writer.AddBytesWritten(encodedSize);
    }

    /// <summary>
    /// Reads a record from the protocol reader.
    /// The returned Record's Key and Value reference memory from the reader's buffer.
    /// </summary>
    public static Record Read(ref KafkaProtocolReader reader)
    {
        return Read(ref reader, headerRoutingPlan: null);
    }

    internal static Record Read(
        ref KafkaProtocolReader reader,
        RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        ReadInto(ref reader, headerRoutingPlan, out Record record);
        return record;
    }

    /// <summary>
    /// Reads a record straight into <paramref name="record"/>, typically a slot of a parsed-record
    /// array, so the ~80-byte struct is not copied through intermediate return buffers.
    /// <paramref name="record"/> is written only when the record parses.
    /// </summary>
    internal static void ReadInto(
        ref KafkaProtocolReader reader,
        RecordHeaderRoutingPlan? headerRoutingPlan,
        out Record record)
    {
        int length = reader.ReadVarInt();
        if (length < 0)
        {
            throw new MalformedProtocolDataException($"Invalid record length {length}");
        }

        // The body is parsed in place with the caller's reader rather than through a
        // per-record sub-reader sliced to the declared length. Every variable-length field
        // is bounded by the declared body end before it is sliced, so a corrupt interior
        // field still cannot consume later records or masquerade as truncation (#2065).
        long availableBodyBytes = reader.Remaining;
        long bodyStart = reader.Consumed;

        try
        {
            if (reader.SlicesCopy && length <= availableBodyBytes)
            {
                // A span-backed reader copies on every ReadMemorySlice, so parsing in place
                // would cost one array per key, value, and header field. Copy the body once
                // and slice that array instead, as the former sub-reader path did.
                var bodyReader = new KafkaProtocolReader(reader.ReadMemorySlice(length));
                ReadBody(ref bodyReader, length, bodyStart: 0, headerRoutingPlan, out record);
                return;
            }

            ReadBody(ref reader, length, bodyStart, headerRoutingPlan, out record);
        }
        catch (RecordBodyLengthMismatchException ex)
        {
            throw new MalformedProtocolDataException(ex.Message, ex);
        }
        catch (InsufficientDataException ex) when (length <= availableBodyBytes)
        {
            throw new MalformedProtocolDataException("Record body cannot be parsed within its declared length", ex);
        }
        catch (MalformedProtocolDataException) when (length > availableBodyBytes)
        {
            throw new InsufficientDataException();
        }
    }

    private static void ReadBody(
        ref KafkaProtocolReader reader,
        int length,
        long bodyStart,
        RecordHeaderRoutingPlan? headerRoutingPlan,
        out Record record)
    {
        long bodyEnd = bodyStart + length;

        byte attributes = (byte)reader.ReadInt8();
        long timestampDelta = reader.ReadVarLong();
        int offsetDelta = reader.ReadVarInt();

        int keyLength = reader.ReadVarInt();
        bool isKeyNull = keyLength < 0;
        ReadOnlyMemory<byte> key = isKeyNull ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(keyLength, bodyEnd);

        int valueLength = reader.ReadVarInt();
        bool isValueNull = valueLength < 0;
        ReadOnlyMemory<byte> value = isValueNull ? ReadOnlyMemory<byte>.Empty : reader.ReadMemorySlice(valueLength, bodyEnd);

        int headerCount = reader.ReadVarInt();
        if (headerCount == 0)
        {
            // Most records carry no headers. The body-length check alone covers a zero count:
            // it reports a body read past its declared end as insufficient data, as the
            // header-count validation would.
            ValidateBodyLength(length, reader.Consumed - bodyStart);
            record = new Record
            {
                Length = length,
                Attributes = attributes,
                TimestampDelta = timestampDelta,
                OffsetDelta = offsetDelta,
                Key = key,
                IsKeyNull = isKeyNull,
                Value = value,
                IsValueNull = isValueNull,
                RoutedHeaderTailOffset = headerRoutingPlan is null
                    ? 0
                    : RecordHeaderRoutingPlan.FullyIndexedWithoutTail
            };
            return;
        }

        ValidateHeaderCount(headerCount, length, reader.Consumed - bodyStart, reader.Remaining);

        int routedHeaderIndex0 = 0;
        int routedHeaderIndex1 = 0;
        int routedHeaderTailOffset = headerRoutingPlan is null
            ? 0
            : RecordHeaderRoutingPlan.FullyIndexedWithoutTail;

        // Rent from ArrayPool to avoid per-record allocation.
        // The rented array may be oversized; HeaderCount tracks the valid count.
        // The array is returned to the pool when the owning LazyRecordList is disposed.
        int routedHeaderTailCount = headerRoutingPlan is { Count: > 2 }
            ? headerRoutingPlan.GetRoutingTailCapacity(headerCount)
            : 0;
        Header[] headers = ArrayPool<Header>.Shared.Rent(checked(headerCount + routedHeaderTailCount));
        if (routedHeaderTailCount > 0)
        {
            routedHeaderTailOffset = headerCount;
            headers.AsSpan(routedHeaderTailOffset, routedHeaderTailCount).Clear();
        }

        try
        {
            for (int i = 0; i < headerCount; i++)
            {
                Header header = HeaderProtocol.Read(ref reader, bodyEnd);
                headers[i] = header;
                if (headerRoutingPlan is not null
                    && headerRoutingPlan.TryGetSlot(header.Key, out int slot))
                {
                    int index = i + 1;
                    switch (slot)
                    {
                        case 0:
                            routedHeaderIndex0 = index;
                            break;
                        case 1:
                            routedHeaderIndex1 = index;
                            break;
                        default:
                            int mask = routedHeaderTailCount - 1;
                            int bucket = RecordHeaderRoutingPlan.GetRoutingTailBucket(slot, mask);
                            while (headers[routedHeaderTailOffset + bucket].Key is { } existingKey
                                   && !string.Equals(existingKey, header.Key, StringComparison.Ordinal))
                            {
                                bucket = (bucket + 1) & mask;
                            }

                            headers[routedHeaderTailOffset + bucket] = header;
                            break;
                    }
                }
            }

            ValidateBodyLength(length, reader.Consumed - bodyStart);
        }
        catch
        {
            ArrayPool<Header>.Shared.Return(headers, clearArray: true);
            throw;
        }

        record = new Record
        {
            Length = length,
            Attributes = attributes,
            TimestampDelta = timestampDelta,
            OffsetDelta = offsetDelta,
            Key = key,
            IsKeyNull = isKeyNull,
            Value = value,
            IsValueNull = isValueNull,
            Headers = headers,
            HeaderCount = headerCount,
            RoutedHeaderIndex0 = routedHeaderIndex0,
            RoutedHeaderIndex1 = routedHeaderIndex1,
            RoutedHeaderTailOffset = routedHeaderTailOffset
        };
    }

    internal RecordHeaderRoutingLookup CreateHeaderRoutingLookup(
        RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        return new(
            headerRoutingPlan,
            Headers,
            HeaderCount,
            RoutedHeaderIndex0,
            RoutedHeaderIndex1,
            RoutedHeaderTailOffset);
    }

    internal Record IndexHeaders(RecordHeaderRoutingPlan headerRoutingPlan)
    {
        if (Headers is null || HeaderCount == 0)
        {
            return this;
        }

        int firstIndex = 0;
        int secondIndex = 0;
        for (int index = 0; index < HeaderCount; index++)
        {
            if (!headerRoutingPlan.TryGetSlot(Headers[index].Key, out int slot))
            {
                continue;
            }

            int encodedIndex = index + 1;
            switch (slot)
            {
                case 0:
                    firstIndex = encodedIndex;
                    break;
                case 1:
                    secondIndex = encodedIndex;
                    break;
            }
        }

        return this with
        {
            RoutedHeaderIndex0 = firstIndex,
            RoutedHeaderIndex1 = secondIndex,
            RoutedHeaderTailOffset = headerRoutingPlan.Count > 2
                ? RecordHeaderRoutingPlan.InlineSlotsOnly
                : RecordHeaderRoutingPlan.FullyIndexedWithoutTail
        };
    }

    internal Record IndexPooledHeaders(RecordHeaderRoutingPlan headerRoutingPlan)
    {
        if (Headers is null || HeaderCount == 0)
        {
            return this with
            {
                RoutedHeaderIndex0 = 0,
                RoutedHeaderIndex1 = 0,
                RoutedHeaderTailOffset = RecordHeaderRoutingPlan.FullyIndexedWithoutTail
            };
        }

        Header[] headers = Headers;
        int routedHeaderTailCount = headerRoutingPlan.Count > 2
            ? headerRoutingPlan.GetRoutingTailCapacity(HeaderCount)
            : 0;
        if (routedHeaderTailCount > 0)
        {
            int requiredLength = checked(HeaderCount + routedHeaderTailCount);
            if (headers.Length < requiredLength)
            {
                Header[] resizedHeaders = ArrayPool<Header>.Shared.Rent(requiredLength);
                headers.AsSpan(0, HeaderCount).CopyTo(resizedHeaders);
                ArrayPool<Header>.Shared.Return(headers, clearArray: true);
                headers = resizedHeaders;
            }

            headers.AsSpan(HeaderCount, routedHeaderTailCount).Clear();
        }

        int firstIndex = 0;
        int secondIndex = 0;
        for (int index = 0; index < HeaderCount; index++)
        {
            Header header = headers[index];
            if (!headerRoutingPlan.TryGetSlot(header.Key, out int slot))
            {
                continue;
            }

            int encodedIndex = index + 1;
            switch (slot)
            {
                case 0:
                    firstIndex = encodedIndex;
                    break;
                case 1:
                    secondIndex = encodedIndex;
                    break;
                default:
                    int mask = routedHeaderTailCount - 1;
                    int bucket = RecordHeaderRoutingPlan.GetRoutingTailBucket(slot, mask);
                    while (headers[HeaderCount + bucket].Key is { } existingKey
                           && !string.Equals(existingKey, header.Key, StringComparison.Ordinal))
                    {
                        bucket = (bucket + 1) & mask;
                    }

                    headers[HeaderCount + bucket] = header;
                    break;
            }
        }

        return this with
        {
            Headers = headers,
            RoutedHeaderIndex0 = firstIndex,
            RoutedHeaderIndex1 = secondIndex,
            RoutedHeaderTailOffset = routedHeaderTailCount > 0
                ? HeaderCount
                : RecordHeaderRoutingPlan.FullyIndexedWithoutTail
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateBodyLength(int declaredLength, long consumedLength)
    {
        if (consumedLength != declaredLength)
        {
            ThrowBodyLengthMismatch(declaredLength, consumedLength);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowBodyLengthMismatch(int declaredLength, long consumedLength)
    {
        // Fixed-width fields and varints are not pre-bounded, so a corrupt body can run past
        // its declared end before the mismatch is observed. That is the same condition a
        // reader bounded to the declared length would have reported as exhausted.
        if (consumedLength > declaredLength)
        {
            KafkaProtocolReader.ThrowInsufficientData();
        }

        throw new RecordBodyLengthMismatchException(
            $"Record body length mismatch: declared {declaredLength}, consumed {consumedLength}");
    }

    private sealed class RecordBodyLengthMismatchException(string message) : Exception(message);

    private static void ValidateHeaderCount(int headerCount, int recordBodyLength, long bodyBytesRead, long readerRemaining)
    {
        long remainingInRecord = recordBodyLength - bodyBytesRead;
        if (remainingInRecord < 0)
        {
            KafkaProtocolReader.ThrowInsufficientData();
        }

        if (headerCount < 0 || headerCount > MaxReasonableHeaderCount)
        {
            throw new MalformedProtocolDataException($"Invalid record header count {headerCount}");
        }

        // A header needs at least one byte for key length and one byte for value length.
        // Bound the declared record body by the actual readable bytes so corrupt frames
        // cannot force a giant ArrayPool rent before the first header read fails.
        long readableRecordBytes = Math.Min(remainingInRecord, readerRemaining);
        if (headerCount > readableRecordBytes >> 1)
        {
            throw new MalformedProtocolDataException($"Invalid record header count {headerCount}");
        }
    }

    /// <summary>
    /// Copies headers from a (potentially pooled/oversized) array into an owned array
    /// that safely outlives the record batch. Returns null if no headers.
    /// </summary>
    internal static IReadOnlyList<Header>? CopyHeaders(Header[]? headers, int headerCount)
    {
        if (headers is null || headerCount == 0)
        {
            return null;
        }

        var result = new Header[headerCount];
        headers.AsSpan(0, headerCount).CopyTo(result);
        return result;
    }

    internal static int ComputeBodySize(long timestampDelta, int offsetDelta, bool isKeyNull, int keyLength, bool isValueNull, int valueLength, Header[]? headers, int headerCount)
    {
        int headersEncodedSize = headers is null ? 0 : CalculateHeadersSize(headers.AsSpan(0, headerCount));
        return ComputeBodySize(
            timestampDelta, offsetDelta, isKeyNull, keyLength, isValueNull, valueLength, headerCount, headersEncodedSize);
    }

    /// <summary>
    /// Sums the encoded size of <paramref name="headers"/>; <see cref="ComputeBodySize(long, int, bool, int, bool, int, int, int)"/>
    /// takes the result so callers that already estimated the record do not size each header again.
    /// </summary>
    internal static int CalculateHeadersSize(ReadOnlySpan<Header> headers)
    {
        int size = 0;
        for (int i = 0; i < headers.Length; i++)
        {
            size += HeaderProtocol.CalculateSize(in headers[i]);
        }

        return size;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeBodySize(
        long timestampDelta,
        int offsetDelta,
        bool isKeyNull,
        int keyLength,
        bool isValueNull,
        int valueLength,
        int headerCount,
        int headersEncodedSize)
    {
        int size = 1; // attributes

        size += VarLongSize(timestampDelta);
        size += VarIntSize(offsetDelta);

        if (isKeyNull)
        {
            size += NullLengthSize;
        }
        else
        {
            size += VarIntSize(keyLength);
            size += keyLength;
        }

        if (isValueNull)
        {
            size += NullLengthSize;
        }
        else
        {
            size += VarIntSize(valueLength);
            size += valueLength;
        }

        size += VarIntSize(headerCount);
        size += headersEncodedSize;

        return size;
    }

    /// <summary>
    /// Encodes a record directly into a fixed-size destination span using the Kafka record
    /// wire format (length varint + body). The destination length must equal
    /// <c>VarIntSize(bodySize) + bodySize</c> where <paramref name="bodySize"/> was computed by
    /// <see cref="ComputeBodySize(long, int, bool, int, bool, int, int, int)"/> with the same arguments. Every byte written here must be
    /// counted there — keep the two methods in sync.
    /// </summary>
    internal static void Encode(
        Span<byte> destination,
        int bodySize,
        long timestampDelta,
        int offsetDelta,
        ReadOnlySpan<byte> keyData,
        bool isKeyNull,
        ReadOnlySpan<byte> valueData,
        bool isValueNull,
        Header[]? headers,
        int headerCount)
    {
        Encode(
            destination,
            bodySize,
            timestampDelta,
            offsetDelta,
            keyData,
            isKeyNull,
            valueData,
            isValueNull,
            headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount));
    }

    /// <inheritdoc cref="Encode(Span{byte}, int, long, int, ReadOnlySpan{byte}, bool, ReadOnlySpan{byte}, bool, Header[], int)"/>
    internal static void Encode(
        Span<byte> destination,
        int bodySize,
        long timestampDelta,
        int offsetDelta,
        ReadOnlySpan<byte> keyData,
        bool isKeyNull,
        ReadOnlySpan<byte> valueData,
        bool isValueNull,
        ReadOnlySpan<Header> headers)
    {
        Encode(destination, bodySize, attributes: 0, timestampDelta, offsetDelta, keyData, isKeyNull, valueData, isValueNull, headers);
    }

    /// <inheritdoc cref="Encode(Span{byte}, int, long, int, ReadOnlySpan{byte}, bool, ReadOnlySpan{byte}, bool, Header[], int)"/>
    internal static void Encode(
        Span<byte> destination,
        int bodySize,
        byte attributes,
        long timestampDelta,
        int offsetDelta,
        ReadOnlySpan<byte> keyData,
        bool isKeyNull,
        ReadOnlySpan<byte> valueData,
        bool isValueNull,
        ReadOnlySpan<Header> headers)
    {
        int offset = 0;

        WriteVarInt(destination, ref offset, bodySize);
        destination[offset++] = attributes;
        WriteVarLong(destination, ref offset, timestampDelta);
        WriteVarInt(destination, ref offset, offsetDelta);

        if (isKeyNull)
        {
            destination[offset++] = NullLengthByte;
        }
        else
        {
            WriteVarInt(destination, ref offset, keyData.Length);
            keyData.CopyTo(destination[offset..]);
            offset += keyData.Length;
        }

        if (isValueNull)
        {
            destination[offset++] = NullLengthByte;
        }
        else
        {
            WriteVarInt(destination, ref offset, valueData.Length);
            valueData.CopyTo(destination[offset..]);
            offset += valueData.Length;
        }

        WriteVarInt(destination, ref offset, headers.Length);
        for (int i = 0; i < headers.Length; i++)
        {
            HeaderProtocol.Encode(in headers[i], destination, ref offset);
        }

        if (offset != destination.Length)
        {
            ThrowEncodedSizeMismatch(offset, destination.Length);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowEncodedSizeMismatch(int bytesWritten, int expectedBytes)
    {
        throw new InvalidOperationException(
            $"Record.Encode wrote {bytesWritten} bytes but destination length is {expectedBytes}. " +
            "Record.ComputeBodySize and Record.Encode are out of sync.");
    }

    /// <summary>Zigzag encoding of the -1 length that marks a null key, value or header value.</summary>
    internal const byte NullLengthByte = 0x01;

    /// <summary>Encoded size of the -1 null length.</summary>
    internal const int NullLengthSize = 1;

    private const int MaxVarIntBytes = 5;
    private const int MaxVarLongBytes = 10;

    /// <summary>
    /// Writes a zigzag varint at <paramref name="offset"/>. Values below 64 (one byte) take a
    /// single bounds-checked store; longer values check the remaining space once and then write
    /// without per-byte bounds checks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteVarInt(Span<byte> destination, ref int offset, int value)
    {
        uint zigzag = (uint)((value << 1) ^ (value >> 31));
        if (zigzag < 0x80)
        {
            destination[offset++] = (byte)zigzag;
            return;
        }

        WriteMultiByteVarUInt(destination, ref offset, zigzag);
    }

    /// <inheritdoc cref="WriteVarInt(Span{byte}, ref int, int)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteVarLong(Span<byte> destination, ref int offset, long value)
    {
        ulong zigzag = (ulong)((value << 1) ^ (value >> 63));
        if (zigzag < 0x80)
        {
            destination[offset++] = (byte)zigzag;
            return;
        }

        WriteMultiByteVarULong(destination, ref offset, zigzag);
    }

    private static void WriteMultiByteVarUInt(Span<byte> destination, ref int offset, uint value)
    {
        int position = offset;
        if (destination.Length - position < MaxVarIntBytes)
        {
            // Too close to the end for the unchecked loop: keep every store bounds-checked.
            while (value >= 0x80)
            {
                destination[position++] = (byte)(value | 0x80);
                value >>= 7;
            }

            destination[position++] = (byte)value;
            offset = position;
            return;
        }

        ref byte start = ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), position);
        int written = 0;
        while (value >= 0x80)
        {
            Unsafe.Add(ref start, written++) = (byte)(value | 0x80);
            value >>= 7;
        }

        Unsafe.Add(ref start, written++) = (byte)value;
        offset = position + written;
    }

    private static void WriteMultiByteVarULong(Span<byte> destination, ref int offset, ulong value)
    {
        int position = offset;
        if (destination.Length - position < MaxVarLongBytes)
        {
            while (value >= 0x80)
            {
                destination[position++] = (byte)(value | 0x80);
                value >>= 7;
            }

            destination[position++] = (byte)value;
            offset = position;
            return;
        }

        ref byte start = ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), position);
        int written = 0;
        while (value >= 0x80)
        {
            Unsafe.Add(ref start, written++) = (byte)(value | 0x80);
            value >>= 7;
        }

        Unsafe.Add(ref start, written++) = (byte)value;
        offset = position + written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int VarIntSize(int value)
    {
        uint zigzag = (uint)((value << 1) ^ (value >> 31));
        return VarUIntSize(zigzag);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int VarLongSize(long value)
    {
        ulong zigzag = (ulong)((value << 1) ^ (value >> 63));
        return VarULongSize(zigzag);
    }

    /// <summary>
    /// Bytes in the unsigned LEB128 encoding of <paramref name="value"/>: <c>ceil(bits / 7)</c>,
    /// computed as <c>(Log2 * 9 + 73) / 64</c> so the JIT emits a multiply and shift instead
    /// of a division by 7.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int VarUIntSize(uint value)
    {
        return ((BitOperations.Log2(value | 1u) * 9) + 73) >> 6;
    }

    /// <inheritdoc cref="VarUIntSize(uint)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int VarULongSize(ulong value)
    {
        return ((BitOperations.Log2(value | 1ul) * 9) + 73) >> 6;
    }
}
