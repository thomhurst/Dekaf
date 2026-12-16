using System.Buffers;
using Dekaf.Protocol;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Tests for Kafka protocol array encoding.
/// Reference: https://kafka.apache.org/protocol#protocol_types
///
/// ARRAY: INT32 length prefix + elements
/// NULLABLE_ARRAY: -1 length = null, 0 = empty
/// COMPACT_ARRAY: UNSIGNED_VARINT (length + 1) prefix + elements
/// COMPACT_NULLABLE_ARRAY: 0 = null, otherwise length + 1
/// </summary>
public class ArrayEncodingTests
{
    #region ARRAY (Legacy) Tests

    [Test]
    public async Task Array_Empty_EncodedWithZeroLength()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteArray<int>([], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        // INT32 length = 0
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 0x00, 0x00, 0x00, 0x00 });
    }

    [Test]
    public async Task Array_EmptyQueue_WritesZeroCountWithoutCallingWriter()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        IReadOnlyCollection<int> items = new Queue<int>();
        int calls = 0;

        writer.WriteArray(items, (ref KafkaProtocolWriter w, int value) => calls++);

        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(buffer.WrittenSpan.ToArray())
            .IsEquivalentTo(new byte[] { 0x00, 0x00, 0x00, 0x00 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Array_QueueWithDuplicates_WritesEachItemInFifoOrder()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        IReadOnlyCollection<int> items = new Queue<int>([42, -1, 42, 7]);
        var calls = new List<int>();

        writer.WriteArray(items, (ref KafkaProtocolWriter w, int value) =>
        {
            calls.Add(value);
            w.WriteInt32(value);
        });

        byte[] expected =
        [
            0x00, 0x00, 0x00, 0x04, // count
            0x00, 0x00, 0x00, 0x2A,
            0xFF, 0xFF, 0xFF, 0xFF,
            0x00, 0x00, 0x00, 0x2A,
            0x00, 0x00, 0x00, 0x07
        ];

        await Assert.That(calls).IsEquivalentTo(new[] { 42, -1, 42, 7 }, CollectionOrdering.Matching);
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Array_SingleElement_EncodedCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteArray([42], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        // INT32 length = 1, then INT32 42
        await Assert.That(buffer.WrittenSpan.ToArray())
            .IsEquivalentTo(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x2A });
    }

    [Test]
    public async Task Array_MultipleElements_EncodedCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteArray([1, 2, 3], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        byte[] expected = new byte[]
        {
            0x00, 0x00, 0x00, 0x03, // length = 3
            0x00, 0x00, 0x00, 0x01, // element 1
            0x00, 0x00, 0x00, 0x02, // element 2
            0x00, 0x00, 0x00, 0x03  // element 3
        };
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Array_RoundTrip_Strings()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        string[] input = new[] { "foo", "bar", "baz" };
        writer.WriteArray(
            input.AsSpan(),
            (ref KafkaProtocolWriter w, string v) => w.WriteString(v));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        string[] result = reader.ReadArray((ref KafkaProtocolReader r) => r.ReadString()!);

        await Assert.That(result).IsEquivalentTo(input);
    }

    [Test]
    public async Task NullableArray_Null_EncodedAsMinusOne()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteNullableArray<int>([], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v), isNull: true);

        // INT32 length = -1
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
    }

    [Test]
    public async Task NullableArray_Null_RoundTrip()
    {
        byte[] data = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF };
        var reader = new KafkaProtocolReader(data);
        int[]? result = reader.ReadNullableArray(static (ref KafkaProtocolReader r) => r.ReadInt32());

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task NullableArray_NonNull_RoundTrip()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteNullableArray<int>([1, 2, 3], static (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[]? result = reader.ReadNullableArray(static (ref KafkaProtocolReader r) => r.ReadInt32());

        await Assert.That(result).IsEquivalentTo([1, 2, 3]);
    }

    #endregion

    #region COMPACT_ARRAY Tests

    [Test]
    public async Task CompactArray_Empty_EncodedWithLengthPlusOne()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactArray<int>([], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        // length + 1 = 1
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 0x01 });
    }

    [Test]
    public async Task CompactArray_SingleElement_EncodedCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactArray([42], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        // length + 1 = 2, then INT32 42
        await Assert.That(buffer.WrittenSpan.ToArray())
            .IsEquivalentTo(new byte[] { 0x02, 0x00, 0x00, 0x00, 0x2A });
    }

    [Test]
    public async Task CompactArray_MultipleElements_EncodedCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactArray([1, 2, 3], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        byte[] expected = new byte[]
        {
            0x04,                   // length + 1 = 4
            0x00, 0x00, 0x00, 0x01, // element 1
            0x00, 0x00, 0x00, 0x02, // element 2
            0x00, 0x00, 0x00, 0x03  // element 3
        };
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected);
    }

    [Test]
    public async Task WriteCompactArray_WithState_EmptySliceSkipsCallback()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        int[] items = [11, 22];
        ReadOnlySpan<int> slice = items.AsSpan(1, 0);

        writer.WriteCompactArray(slice,
            static (ref KafkaProtocolWriter w, int item, int offset) => throw new InvalidOperationException("Empty slices have no items to write."),
            7);

        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 0x01 });
    }

    [Test]
    [Arguments(126)]
    [Arguments(127)]
    public async Task WriteCompactArray_WithState_WritesSliceAtVarIntBoundary(int count)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        int[] items = Enumerable.Range(0, count + 2).ToArray();
        ReadOnlySpan<int> slice = items.AsSpan(1, count);

        writer.WriteCompactArray(slice,
            static (ref KafkaProtocolWriter w, int item, int offset) => w.WriteUInt8((byte)(item + offset)),
            7);

        byte[] prefix = count == 126 ? [0x7F] : [0x80, 0x01];
        byte[] expected = [.. prefix, .. Enumerable.Range(8, count).Select(static value => (byte)value)];
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CompactArray_RoundTrip_Strings()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        string[] input = new[] { "foo", "bar", "baz" };
        writer.WriteCompactArray(
            input.AsSpan(),
            (ref KafkaProtocolWriter w, string v) => w.WriteCompactString(v));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        string[] result = reader.ReadCompactArray((ref KafkaProtocolReader r) => r.ReadCompactString()!);

        await Assert.That(result).IsEquivalentTo(input);
    }

    [Test]
    public async Task CompactNullableArray_Null_EncodedAsZero()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactNullableArray<int>([], (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v), isNull: true);

        // 0 = null
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 0x00 });
    }

    [Test]
    public async Task CompactNullableArray_Null_RoundTrip()
    {
        byte[] data = new byte[] { 0x00 };
        var reader = new KafkaProtocolReader(data);
        int[]? result = reader.ReadCompactNullableArray((ref KafkaProtocolReader r) => r.ReadInt32());

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task CompactNullableArray_NonNull_RoundTrip()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactNullableArray<int>([1, 2, 3], static (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[]? result = reader.ReadCompactNullableArray(static (ref KafkaProtocolReader r) => r.ReadInt32());

        await Assert.That(result).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task CompactNullableArray_Bounded_NullAndEmptyPreserveWireSemantics(
        byte encodedLength,
        bool expectNull)
    {
        var reader = new KafkaProtocolReader([encodedLength]);
        int[]? result = reader.ReadCompactNullableArray(
            static (ref KafkaProtocolReader r) => r.ReadInt32(),
            minElementSize: 4,
            maxCount: 10);

        if (expectNull)
        {
            await Assert.That(result).IsNull();
        }
        else
        {
            await Assert.That(result).IsEmpty();
        }
    }

    [Test]
    public async Task CompactNullableArray_Bounded_NonNull_RoundTrip()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactNullableArray<int>([1, 2, 3], static (ref KafkaProtocolWriter w, int value) => w.WriteInt32(value));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[]? result = reader.ReadCompactNullableArray(
            static (ref KafkaProtocolReader r) => r.ReadInt32(),
            minElementSize: 4,
            maxCount: 10);

        await Assert.That(result).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BoundedNullableArray_WithState_Null_PreservesNull(bool compact)
    {
        byte[] data = compact
            ? new byte[] { 0 }
            : new byte[] { 0xff, 0xff, 0xff, 0xff };
        var reader = new KafkaProtocolReader(data);

        int[]? result = compact
            ? reader.ReadCompactNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10)
            : reader.ReadNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10);

        await Assert.That(result).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BoundedNullableArray_WithState_Empty_PreservesEmpty(bool compact)
    {
        byte[] data = compact
            ? new byte[] { 1 }
            : new byte[] { 0, 0, 0, 0 };
        var reader = new KafkaProtocolReader(data);

        int[]? result = compact
            ? reader.ReadCompactNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10)
            : reader.ReadNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    [Arguments(false, true, -1)]
    [Arguments(false, false, 0)]
    [Arguments(true, true, 0)]
    [Arguments(true, false, 1)]
    public async Task WriteNullableArray_WithState_NullOrEmptySkipsCallback(bool compact, bool isNull, int expectedPrefix)
    {
        static void UnexpectedItem(ref KafkaProtocolWriter writer, int item, int state)
        {
            throw new InvalidOperationException("Null and empty arrays have no items to write.");
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        int[]? items = isNull ? null : [];
        if (compact)
        {
            writer.WriteCompactNullableArray(items, UnexpectedItem, 7);
        }
        else
        {
            writer.WriteNullableArray(items, UnexpectedItem, 7);
        }

        writer.WriteInt8(42);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int prefix = compact ? reader.ReadUnsignedVarInt() : reader.ReadInt32();
        sbyte marker = reader.ReadInt8();
        bool end = reader.End;

        await Assert.That(prefix).IsEqualTo(expectedPrefix);
        await Assert.That(marker).IsEqualTo((sbyte)42);
        await Assert.That(end).IsTrue();
    }

    [Test]
    [Arguments(false, 2)]
    [Arguments(true, 3)]
    public async Task WriteNullableArray_WithState_WritesTransformedItemsInOrder(bool compact, int expectedPrefix)
    {
        static void WriteItem(ref KafkaProtocolWriter writer, int item, int offset)
        {
            writer.WriteInt32(item + offset);
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        int[] items = [11, 3];
        if (compact)
        {
            writer.WriteCompactNullableArray(items, WriteItem, 7);
        }
        else
        {
            writer.WriteNullableArray(items, WriteItem, 7);
        }

        writer.WriteInt8(42);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int prefix = compact ? reader.ReadUnsignedVarInt() : reader.ReadInt32();
        int first = reader.ReadInt32();
        int second = reader.ReadInt32();
        sbyte marker = reader.ReadInt8();
        bool end = reader.End;

        await Assert.That(prefix).IsEqualTo(expectedPrefix);
        await Assert.That(first).IsEqualTo(18);
        await Assert.That(second).IsEqualTo(10);
        await Assert.That(marker).IsEqualTo((sbyte)42);
        await Assert.That(end).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BoundedNullableArray_WithState_NonNull_PreservesValues(bool compact)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        if (compact)
        {
            writer.WriteCompactNullableArray<int>(
                [1, 2],
                static (ref KafkaProtocolWriter w, int value) => w.WriteInt32(value));
        }
        else
        {
            writer.WriteNullableArray<int>(
                [1, 2],
                static (ref KafkaProtocolWriter w, int value) => w.WriteInt32(value));
        }

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[]? result = compact
            ? reader.ReadCompactNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10)
            : reader.ReadNullableArray(
                static (ref KafkaProtocolReader r, int state) => r.ReadInt32() + state,
                1,
                minElementSize: 4,
                maxCount: 10);

        await Assert.That(result).IsEquivalentTo([2, 3]);
    }

    #endregion

    [Test]
    [Arguments(false, true, 2, -1)]
    [Arguments(false, false, 0, 0)]
    [Arguments(false, false, 2, 2)]
    [Arguments(true, true, 2, 0)]
    [Arguments(true, false, 0, 1)]
    [Arguments(true, false, 2, 3)]
    public async Task NullableArray_Span_UsesExplicitNullFlag(bool compact, bool isNull, int length, int expectedPrefix)
    {
        const int Marker = 0x12345678;
        ReadOnlySpan<int> values = [11, 22];
        ReadOnlySpan<int> items = values[..length];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        int calls = 0;

        void WriteItem(ref KafkaProtocolWriter output, int value)
        {
            calls++;
            output.WriteInt32(value);
        }

        if (compact)
        {
            writer.WriteCompactNullableArray(items, WriteItem, isNull);
        }
        else
        {
            writer.WriteNullableArray(items, WriteItem, isNull);
        }

        writer.WriteInt32(Marker);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int prefix = compact ? reader.ReadUnsignedVarInt() : reader.ReadInt32();
        int[] expected = isNull ? [] : items.ToArray();
        int[] actual = new int[expected.Length];
        for (int i = 0; i < actual.Length; i++)
        {
            actual[i] = reader.ReadInt32();
        }

        int next = reader.ReadInt32();
        long remaining = reader.Remaining;

        await Assert.That(prefix).IsEqualTo(expectedPrefix);
        await Assert.That(calls).IsEqualTo(expected.Length);
        await Assert.That(actual).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(next).IsEqualTo(Marker);
        await Assert.That(remaining).IsEqualTo(0L);
    }

    #region Nested Array Tests

    [Test]
    public async Task Array_NestedArrays_RoundTrip()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        // Write array of arrays
        int[][] data = new[] { new[] { 1, 2 }, new[] { 3, 4, 5 } };
        writer.WriteArray(
            data.AsSpan(),
            (ref KafkaProtocolWriter w, int[] arr) =>
                w.WriteArray(arr.AsSpan(), (ref KafkaProtocolWriter w2, int v) => w2.WriteInt32(v)));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[][] result = reader.ReadArray((ref KafkaProtocolReader r) =>
            r.ReadArray((ref KafkaProtocolReader r2) => r2.ReadInt32()));

        int[] expected0 = new[] { 1, 2 };
        int[] expected1 = new[] { 3, 4, 5 };
        await Assert.That(result.Length).IsEqualTo(2);
        await Assert.That(result[0]).IsEquivalentTo(expected0);
        await Assert.That(result[1]).IsEquivalentTo(expected1);
    }

    #endregion

    #region Large Array Tests

    [Test]
    public async Task CompactArray_LargeArray_MultiByteLength()
    {
        // Array with more than 126 elements requires multi-byte length
        int[] items = Enumerable.Range(0, 200).ToArray();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactArray(
            items.AsSpan(),
            (ref KafkaProtocolWriter w, int v) => w.WriteInt32(v));

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int[] result = reader.ReadCompactArray((ref KafkaProtocolReader r) => r.ReadInt32());

        await Assert.That(result).IsEquivalentTo(items);
    }

    #endregion
}
