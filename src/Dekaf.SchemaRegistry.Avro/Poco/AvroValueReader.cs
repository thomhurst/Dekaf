using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;

namespace Dekaf.SchemaRegistry.Avro.Poco;

/// <summary>Allocation-safe Avro binary reader used by generated codecs.</summary>
public ref struct AvroValueReader
{
    internal const int MaxCollectionItemCount = 1_048_576;
    private const int MaxCollectionAllocationBytes = 8 * 1024 * 1024;
    private const int MinimumReferenceObjectSize = 24;
    private const int PrechargedReferencePayloadSize = 16;
    private const int MaxSkipDepth = 256;

    // DateTime.UnixEpoch.Ticks; DateTime.UnixEpoch is not a constant.
    private const long UnixEpochTicks = 621_355_968_000_000_000L;
    private const long MinTimestampTicks = 0L - UnixEpochTicks;
    private const long MaxTimestampTicks = 3_155_378_975_999_999_999L - UnixEpochTicks;

    // DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber and DateOnly.MaxValue.DayNumber.
    private const int UnixEpochDayNumber = 719_162;
    private const int MaxDateDayNumber = 3_652_058;

    private static readonly UTF8Encoding s_strictUtf8 = new(false, true);
    private readonly ReadOnlySpan<byte> _source;
    private int _position;
    private int _skipDepth;
    private int _remainingCollectionAllocationBytes;
    private bool _hasReservedRemainingDecodedPayload;

    internal AvroValueReader(ReadOnlySpan<byte> source)
    {
        _source = source;
        _remainingCollectionAllocationBytes = MaxCollectionAllocationBytes;
    }

    /// <summary>Reads Avro null.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ReadNull()
    {
    }

    /// <summary>Reads an Avro boolean.</summary>
    public bool ReadBoolean()
    {
        Ensure(1);
        return _source[_position++] switch
        {
            0 => false,
            1 => true,
            var value => throw new InvalidDataException($"Invalid Avro boolean byte {value}.")
        };
    }

    /// <summary>Reads an Avro int.</summary>
    public int ReadInt32()
    {
        long value = ReadInt64();
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidDataException("Avro integer exceeds Int32 range.");
        }

        return (int)value;
    }

    /// <summary>Reads an Avro long.</summary>
    public long ReadInt64()
    {
        ulong encoded = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            Ensure(1);
            byte current = _source[_position++];
            if (shift == 63 && (current & 0xFE) != 0)
            {
                throw new InvalidDataException("Avro variable-length integer exceeds Int64 range.");
            }

            encoded |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return (long)(encoded >> 1) ^ -((long)encoded & 1);
            }
        }

        throw new InvalidDataException("Invalid Avro variable-length integer.");
    }

    /// <summary>Reads and validates an Avro time-micros logical value as ticks since midnight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadTimeMicrosecondsTicks()
    {
        long microseconds = ReadInt64();
        if ((ulong)microseconds >= TimeSpan.TicksPerDay / 10)
        {
            throw new InvalidDataException("Avro time-micros value must be from zero through less than 24 hours.");
        }

        return microseconds * 10;
    }

    /// <summary>
    /// Reads an Avro <c>time-millis</c> or <c>time-micros</c> value, in the writer's unit, as ticks since midnight.
    /// </summary>
    public long ReadTimeTicks(AvroPocoTypeKind writerKind)
    {
        if (writerKind != AvroPocoTypeKind.TimeMilliseconds)
        {
            return ReadTimeMicrosecondsTicks();
        }

        int milliseconds = ReadInt32();
        if ((uint)milliseconds >= TimeSpan.TicksPerDay / TimeSpan.TicksPerMillisecond)
        {
            throw new InvalidDataException("Avro time-millis value must be from zero through less than 24 hours.");
        }

        return milliseconds * TimeSpan.TicksPerMillisecond;
    }

    /// <summary>
    /// Reads an Avro timestamp or local-timestamp value, in the writer's unit, as ticks since the Unix epoch.
    /// Nanosecond values are floored to whole 100 ns ticks.
    /// </summary>
    /// <exception cref="InvalidDataException">The value is outside the range of <see cref="DateTime"/>.</exception>
    public long ReadTimestampTicks(AvroPocoTypeKind writerKind)
    {
        long value = ReadInt64();
        switch (writerKind)
        {
            case AvroPocoTypeKind.TimestampMilliseconds:
            case AvroPocoTypeKind.LocalTimestampMilliseconds:
                if (value < MinTimestampTicks / TimeSpan.TicksPerMillisecond ||
                    value > MaxTimestampTicks / TimeSpan.TicksPerMillisecond)
                {
                    ThrowTimestampOutOfRange();
                }

                return value * TimeSpan.TicksPerMillisecond;
            case AvroPocoTypeKind.TimestampNanoseconds:
            case AvroPocoTypeKind.LocalTimestampNanoseconds:
                // Every Int64 nanosecond count is within the DateTime range.
                long ticks = Math.DivRem(value, 100L, out long remainder);
                return remainder < 0 ? ticks - 1 : ticks;
            default:
                if (value < MinTimestampTicks / 10L || value > MaxTimestampTicks / 10L)
                {
                    ThrowTimestampOutOfRange();
                }

                return value * 10L;
        }
    }

    /// <summary>Reads an Avro <c>date</c> value (days since the Unix epoch).</summary>
    /// <exception cref="InvalidDataException">The value is outside the range of <see cref="DateOnly"/>.</exception>
    public DateOnly ReadDate()
    {
        long dayNumber = (long)UnixEpochDayNumber + ReadInt32();
        if ((ulong)dayNumber > (ulong)MaxDateDayNumber)
        {
            ThrowDateOutOfRange();
        }

        return DateOnly.FromDayNumber((int)dayNumber);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTimestampOutOfRange()
    {
        throw new InvalidDataException("Avro timestamp value is outside the range of DateTime (years 1 through 9999).");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDateOutOfRange()
    {
        throw new InvalidDataException("Avro date value is outside the range of DateOnly (years 1 through 9999).");
    }

    /// <summary>Reads an Avro float.</summary>
    public float ReadSingle()
    {
        Ensure(sizeof(float));
        float value = BinaryPrimitives.ReadSingleLittleEndian(_source.Slice(_position, sizeof(float)));
        _position += sizeof(float);
        return value;
    }

    /// <summary>Reads an Avro double.</summary>
    public double ReadDouble()
    {
        Ensure(sizeof(double));
        double value = BinaryPrimitives.ReadDoubleLittleEndian(_source.Slice(_position, sizeof(double)));
        _position += sizeof(double);
        return value;
    }

    /// <summary>Reads Avro bytes into the returned object graph.</summary>
    public byte[] ReadBytes()
    {
        return ReadBytesSpan().ToArray();
    }

    /// <summary>Reads Avro bytes while consuming generated decode-allocation budget.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public byte[] ReadBytesWithAllocationBudget(int prechargedPayloadBytes)
    {
        ReadOnlySpan<byte> value = ReadBytesSpan();
        ConsumeDecodedAllocation(GetUnchargedPayloadBytes(value.Length, sizeof(byte), prechargedPayloadBytes));
        return value.ToArray();
    }

    /// <summary>Reads validated Avro string bytes into the returned object graph.</summary>
    public byte[] ReadStringBytes()
    {
        ReadOnlySpan<byte> value = ReadBytesSpan();
        ValidateUtf8(value);
        return value.ToArray();
    }

    /// <summary>Reads validated Avro string bytes while consuming generated decode-allocation budget.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public byte[] ReadStringBytesWithAllocationBudget(int prechargedPayloadBytes)
    {
        ReadOnlySpan<byte> value = ReadBytesSpan();
        ConsumeDecodedAllocation(GetUnchargedPayloadBytes(value.Length, sizeof(byte), prechargedPayloadBytes));
        ValidateUtf8(value);
        return value.ToArray();
    }

    /// <summary>Reads Avro bytes as a view over the input payload.</summary>
    public ReadOnlySpan<byte> ReadBytesSpan()
    {
        int length = ReadLength();
        Ensure(length);
        ReadOnlySpan<byte> value = _source.Slice(_position, length);
        _position += length;
        return value;
    }

    /// <summary>Reads an Avro UTF-8 string into the returned object graph.</summary>
    public string ReadString()
    {
        int length = ReadLength();
        Ensure(length);
        try
        {
            string value = s_strictUtf8.GetString(_source.Slice(_position, length));
            _position += length;
            return value;
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Invalid Avro UTF-8 string.", exception);
        }
    }

    /// <summary>Reads an Avro UUID logical value directly from UTF-8.</summary>
    public Guid ReadUuid()
    {
        ReadOnlySpan<byte> value = ReadBytesSpan();
        if (!Utf8Parser.TryParse(value, out Guid result, out int consumed, 'D') || consumed != value.Length)
        {
            throw new InvalidDataException("Invalid Avro UUID value.");
        }

        return result;
    }

    /// <summary>Reads an enum, union, array, or map block index/count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadIndex()
    {
        return ReadLength();
    }

    /// <summary>Reads and validates an enum, union, array, or map block index/count.</summary>
    public int ReadIndex(int exclusiveUpperBound)
    {
        int value = ReadLength();
        if (exclusiveUpperBound <= 0 || (uint)value >= (uint)exclusiveUpperBound)
        {
            throw new InvalidDataException("Avro index is out of range.");
        }

        return value;
    }

    /// <summary>Reads the next array or map block count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBlockCount()
    {
        long count = ReadInt64();
        int result;
        if (count >= 0)
        {
            result = CheckedLength(count);
        }
        else
        {
            long blockSize = ReadInt64();
            if (blockSize < 0)
            {
                throw new InvalidDataException("Avro collection block byte size cannot be negative.");
            }

            result = CheckedLength(-count);
        }

        if (result > MaxCollectionItemCount)
        {
            ThrowCollectionLimit();
        }

        return result;
    }

    /// <summary>Gets a collection capacity bounded by the remaining encoded payload.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetCollectionCapacity(int count)
    {
        return Math.Min(count, _source.Length - _position);
    }

    /// <summary>Gets a geometrically expanded generated-array capacity bounded by the item-count limit.</summary>
    /// <exception cref="InvalidDataException">The required capacity exceeds the collection item limit.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetExpandedCollectionCapacity(int currentCapacity, int requiredCapacity)
    {
        if (requiredCapacity > MaxCollectionItemCount)
        {
            ThrowCollectionLimit();
        }

        int expanded = Math.Max(4, currentCapacity * 2);
        return Math.Max(requiredCapacity, Math.Min(MaxCollectionItemCount, expanded));
    }

    /// <summary>Reads an Avro UTF-8 string while consuming generated decode-allocation budget.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public string ReadStringWithAllocationBudget(int prechargedPayloadBytes)
    {
        int length = ReadLength();
        Ensure(length);
        ConsumeDecodedAllocation(GetUnchargedPayloadBytes(length, sizeof(char), prechargedPayloadBytes));
        try
        {
            string value = s_strictUtf8.GetString(_source.Slice(_position, length));
            _position += length;
            return value;
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Invalid Avro UTF-8 string.", exception);
        }
    }

    /// <summary>Validates and accumulates collection block counts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AddCollectionCount(int currentCount, int blockCount)
    {
        long total = (long)currentCount + blockCount;
        if ((ulong)total > MaxCollectionItemCount)
        {
            ThrowCollectionLimit();
        }

        return (int)total;
    }

    /// <summary>Consumes generated decode-allocation budget.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ConsumeDecodedAllocation(ulong bytes)
    {
        if (_hasReservedRemainingDecodedPayload)
        {
            return;
        }

        if (bytes > (uint)_remainingCollectionAllocationBytes)
        {
            ThrowCollectionAllocationLimit();
        }

        _remainingCollectionAllocationBytes -= (int)bytes;
    }

    /// <summary>Reserves a conservative decoded-payload bound for the remaining generated read.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReserveRemainingDecodedPayload(int maximumExpansionFactor)
    {
        if (_hasReservedRemainingDecodedPayload)
        {
            return true;
        }

        ulong maximumPayloadBytes = (ulong)(uint)(_source.Length - _position) * (uint)maximumExpansionFactor;
        if (maximumPayloadBytes > (uint)_remainingCollectionAllocationBytes)
        {
            return false;
        }

        _remainingCollectionAllocationBytes -= (int)maximumPayloadBytes;
        _hasReservedRemainingDecodedPayload = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetUnchargedPayloadBytes(int length, int elementSize, int prechargedPayloadBytes)
    {
        ulong payloadBytes = ((ulong)(uint)length * (uint)elementSize + 7UL) & ~7UL;
        uint prechargedBytes = (uint)Math.Max(0, prechargedPayloadBytes);
        return payloadBytes > prechargedBytes ? payloadBytes - prechargedBytes : 0;
    }

    /// <summary>Validates that a generated collection's backing storage stays within its byte limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateCollectionAllocation<T>(int count)
    {
        ValidateCollectionAllocation<T>(count, 0);
    }

    /// <summary>Validates that a generated collection's backing storage and decoded items stay within their byte limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateCollectionAllocation<T>(int count, int decodedItemAllocationSize)
    {
        ulong itemSize = (ulong)(uint)Unsafe.SizeOf<T>() + (uint)Math.Max(decodedItemAllocationSize, 0);
        if ((ulong)(uint)count * itemSize > MaxCollectionAllocationBytes)
        {
            ThrowCollectionAllocationLimit();
        }
    }

    /// <summary>Validates a generated collection and consumes its incremental decode-allocation budget.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ValidateCollectionAllocation<T>(
        int totalCount,
        int addedCount,
        int decodedItemAllocationSize)
    {
        ulong itemSize = (ulong)(uint)Unsafe.SizeOf<T>() + (uint)Math.Max(decodedItemAllocationSize, 0);
        ValidateAndConsumeCollectionAllocation(totalCount, addedCount, itemSize);
    }

    /// <summary>Validates that a generated map's backing storage stays within its byte limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateMapAllocation<T>(int count)
    {
        ValidateMapAllocation<T>(count, 0);
    }

    /// <summary>Validates that a generated map's backing storage and decoded values stay within their byte limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateMapAllocation<T>(int count, int decodedItemAllocationSize)
    {
        const int DictionaryEntryAndBucketMetadataSize = sizeof(int) * 3;
        ulong entrySize = (ulong)(DictionaryEntryAndBucketMetadataSize + IntPtr.Size + MinimumReferenceObjectSize +
                                PrechargedReferencePayloadSize) +
                        (uint)Unsafe.SizeOf<T>() + (uint)Math.Max(decodedItemAllocationSize, 0);
        if ((ulong)(uint)count * entrySize > MaxCollectionAllocationBytes)
        {
            ThrowCollectionAllocationLimit();
        }
    }

    /// <summary>Validates a generated map and consumes its incremental decode-allocation budget.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ValidateMapAllocation<T>(
        int totalCount,
        int addedCount,
        int decodedItemAllocationSize)
    {
        const int DictionaryEntryAndBucketMetadataSize = sizeof(int) * 3;
        ulong entrySize = (ulong)(DictionaryEntryAndBucketMetadataSize + IntPtr.Size + MinimumReferenceObjectSize +
                                PrechargedReferencePayloadSize) +
                        (uint)Unsafe.SizeOf<T>() + (uint)Math.Max(decodedItemAllocationSize, 0);
        ValidateAndConsumeCollectionAllocation(totalCount, addedCount, entrySize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateAndConsumeCollectionAllocation(int totalCount, int addedCount, ulong itemSize)
    {
        if ((ulong)(uint)totalCount * itemSize > MaxCollectionAllocationBytes)
        {
            ThrowCollectionAllocationLimit();
        }

        ulong addedBytes = (ulong)(uint)addedCount * itemSize;
        if (addedBytes > (uint)_remainingCollectionAllocationBytes)
        {
            ThrowCollectionAllocationLimit();
        }

        _remainingCollectionAllocationBytes -= (int)addedBytes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowCollectionLimit()
    {
        throw new InvalidDataException(
            $"Avro collection exceeds the supported limit of {MaxCollectionItemCount} items.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCollectionAllocationLimit()
    {
        throw new InvalidDataException(
            $"Avro collection allocation exceeds the supported limit of {MaxCollectionAllocationBytes} bytes.");
    }

    /// <summary>Skips a value described by a cached writer-schema node.</summary>
    public void Skip(AvroPocoReadNode node)
    {
        switch (node.Kind)
        {
            case AvroPocoTypeKind.Null:
                return;
            case AvroPocoTypeKind.Boolean:
                _ = ReadBoolean();
                return;
            case AvroPocoTypeKind.Int:
            case AvroPocoTypeKind.Date:
            case AvroPocoTypeKind.TimeMilliseconds:
                _ = ReadInt32();
                return;
            case AvroPocoTypeKind.Long:
            case AvroPocoTypeKind.TimeMicroseconds:
            case AvroPocoTypeKind.TimestampMilliseconds:
            case AvroPocoTypeKind.TimestampMicroseconds:
            case AvroPocoTypeKind.TimestampNanoseconds:
            case AvroPocoTypeKind.LocalTimestampMilliseconds:
            case AvroPocoTypeKind.LocalTimestampMicroseconds:
            case AvroPocoTypeKind.LocalTimestampNanoseconds:
                _ = ReadInt64();
                return;
            case AvroPocoTypeKind.Enum:
                _ = ReadIndex(node.EnumSymbolCount);
                return;
            case AvroPocoTypeKind.Float:
                Ensure(sizeof(float));
                _position += sizeof(float);
                return;
            case AvroPocoTypeKind.Double:
                Ensure(sizeof(double));
                _position += sizeof(double);
                return;
            case AvroPocoTypeKind.Bytes:
            case AvroPocoTypeKind.Decimal:
                if (node.FixedSize > 0)
                {
                    SkipFixed(node.FixedSize);
                }
                else
                {
                    SkipBytes();
                }

                return;
            case AvroPocoTypeKind.String:
            case AvroPocoTypeKind.Uuid:
                SkipString();
                return;
            case AvroPocoTypeKind.Record:
                SkipNestedRecord(node);
                return;
            case AvroPocoTypeKind.Array:
                SkipNestedCollection(node.Item!);
                return;
            case AvroPocoTypeKind.ZeroWidthArray:
                SkipNestedZeroWidthCollection();
                return;
            case AvroPocoTypeKind.Map:
                SkipNestedMap(node.Item!);
                return;
            case AvroPocoTypeKind.Union:
                SkipNestedUnion(node.Branches.Span);
                return;
            default:
                throw new InvalidDataException($"Unsupported Avro writer type {node.Kind}.");
        }
    }

    private void SkipNestedRecord(AvroPocoReadNode node)
    {
        EnterSkipNode();
        try
        {
            foreach (AvroPocoReadNode field in node.Fields.Span)
            {
                Skip(field);
            }
        }
        finally
        {
            _skipDepth--;
        }
    }

    private void SkipNestedCollection(AvroPocoReadNode item)
    {
        EnterSkipNode();
        try
        {
            SkipCollection(item);
        }
        finally
        {
            _skipDepth--;
        }
    }

    private void SkipNestedZeroWidthCollection()
    {
        EnterSkipNode();
        try
        {
            SkipZeroWidthCollection();
        }
        finally
        {
            _skipDepth--;
        }
    }

    private void SkipNestedMap(AvroPocoReadNode item)
    {
        EnterSkipNode();
        try
        {
            SkipMap(item);
        }
        finally
        {
            _skipDepth--;
        }
    }

    private void SkipNestedUnion(ReadOnlySpan<AvroPocoReadNode> branches)
    {
        EnterSkipNode();
        try
        {
            int branch = ReadIndex(branches.Length);
            Skip(branches[branch]);
        }
        finally
        {
            _skipDepth--;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnterSkipNode()
    {
        if (_skipDepth >= MaxSkipDepth)
        {
            throw new InvalidDataException($"Avro value nesting exceeds the supported limit of {MaxSkipDepth}.");
        }

        _skipDepth++;
    }

    private void SkipBytes()
    {
        int length = ReadLength();
        Ensure(length);
        _position += length;
    }

    private void SkipString()
    {
        int length = ReadLength();
        Ensure(length);
        ValidateUtf8(_source.Slice(_position, length));
        _position += length;
    }

    private void SkipFixed(int length)
    {
        Ensure(length);
        _position += length;
    }

    private void SkipCollection(AvroPocoReadNode item)
    {
        int count = ReadBlockCount();
        int total = count;
        while (count != 0)
        {
            for (int index = 0; index < count; index++)
            {
                Skip(item);
            }

            count = ReadBlockCount();
            if (count != 0)
            {
                total = AddCollectionCount(total, count);
            }
        }
    }

    private void SkipMap(AvroPocoReadNode item)
    {
        int count = ReadBlockCount();
        int total = count;
        while (count != 0)
        {
            for (int index = 0; index < count; index++)
            {
                SkipString();
                Skip(item);
            }

            count = ReadBlockCount();
            if (count != 0)
            {
                total = AddCollectionCount(total, count);
            }
        }
    }

    private static void ValidateUtf8(ReadOnlySpan<byte> value)
    {
        try
        {
            _ = s_strictUtf8.GetCharCount(value);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Invalid Avro UTF-8 string.", exception);
        }
    }

    private void SkipZeroWidthCollection()
    {
        int count = ReadBlockCount();
        int total = count;
        while (count != 0)
        {
            count = ReadBlockCount();
            if (count != 0)
            {
                total = AddCollectionCount(total, count);
            }
        }
    }

    internal ReadOnlySpan<byte> ReadFixed(int length)
    {
        Ensure(length);
        ReadOnlySpan<byte> value = _source.Slice(_position, length);
        _position += length;
        return value;
    }

    private int ReadLength()
    {
        long value = ReadInt64();
        if (value < 0)
        {
            throw new InvalidDataException("Invalid Avro length.");
        }

        return CheckedLength(value);
    }

    private static int CheckedLength(long value)
    {
        if ((ulong)value > int.MaxValue)
        {
            throw new InvalidDataException("Avro length exceeds supported range.");
        }

        return (int)value;
    }

    private readonly void Ensure(int required)
    {
        if (required < 0 || required > _source.Length - _position)
        {
            throw new EndOfStreamException("Avro payload ended before the value was complete.");
        }
    }
}
