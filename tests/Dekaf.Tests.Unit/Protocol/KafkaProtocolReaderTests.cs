using System.Buffers;
using System.Text;
using Dekaf.Protocol;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Protocol;

public class KafkaProtocolReaderTests
{
    [Test]
    [MatrixDataSource]
    public async Task ReadArrayInto_ReplacesItemsThenClearsDestination(
        [Matrix(false, true)] bool compact,
        [Matrix(false, true)] bool segmented,
        [Matrix(false, true)] bool nullArray)
    {
        static void WriteItem(ref KafkaProtocolWriter writer, int item)
        {
            writer.WriteInt32(item);
        }

        static int ReadItem(ref KafkaProtocolReader reader, List<int> calls)
        {
            int item = reader.ReadInt32();
            calls.Add(item);
            return item + 1;
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        IReadOnlyList<int> items = [42, 7];
        IReadOnlyList<int>? next = nullArray ? null : [];
        if (compact)
        {
            writer.WriteCompactNullableArray(items, WriteItem);
            writer.WriteUInt8(91);
            writer.WriteCompactNullableArray(next, WriteItem);
        }
        else
        {
            writer.WriteNullableArray(items, WriteItem);
            writer.WriteUInt8(91);
            writer.WriteNullableArray(next, WriteItem);
        }

        writer.WriteUInt8(92);

        // Split inside the first Int32 after the array length.
        KafkaProtocolReader reader = segmented
            ? new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(buffer.WrittenSpan.ToArray(), compact ? 2 : 5))
            : new KafkaProtocolReader(buffer.WrittenMemory);
        List<int> destination = [-1];
        List<int> calls = [];
        int count = compact
            ? reader.ReadCompactArrayInto(destination, ReadItem, calls)
            : reader.ReadArrayInto(destination, ReadItem, calls);
        int marker = reader.ReadUInt8();
        int[] first = destination.ToArray();
        int firstCalls = calls.Count;

        int nextCount = compact
            ? reader.ReadCompactArrayInto(destination, ReadItem, calls)
            : reader.ReadArrayInto(destination, ReadItem, calls);
        int nextMarker = reader.ReadUInt8();

        await Assert.That(count).IsEqualTo(2);
        await Assert.That(first).IsEquivalentTo([43, 8], CollectionOrdering.Matching);
        await Assert.That(firstCalls).IsEqualTo(2);
        await Assert.That(marker).IsEqualTo(91);
        await Assert.That(nextCount).IsEqualTo(0);
        await Assert.That(destination).IsEmpty();
        await Assert.That(calls).IsEquivalentTo(items, CollectionOrdering.Matching);
        await Assert.That(nextMarker).IsEqualTo(92);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadCompactStringBytes_DistinguishesNullEmptyAndUtf8(bool segmented)
    {
        const string Value = "雪🌍";
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteCompactNullableString(Value);
        writer.WriteUInt8(91);
        writer.WriteCompactNullableString(string.Empty);
        writer.WriteUInt8(92);
        writer.WriteCompactNullableString(null);
        writer.WriteUInt8(93);

        KafkaProtocolReader reader = segmented
            ? new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(buffer.WrittenSpan.ToArray(), splitAt: 2))
            : new KafkaProtocolReader(buffer.WrittenMemory);
        ReadOnlyMemory<byte>? bytes = reader.ReadCompactStringBytes();
        int valueMarker = reader.ReadUInt8();
        ReadOnlyMemory<byte>? empty = reader.ReadCompactStringBytes();
        int emptyMarker = reader.ReadUInt8();
        ReadOnlyMemory<byte>? missing = reader.ReadCompactStringBytes();
        int nullMarker = reader.ReadUInt8();

        await Assert.That(bytes?.ToArray()).IsEquivalentTo(Encoding.UTF8.GetBytes(Value), CollectionOrdering.Matching);
        await Assert.That(valueMarker).IsEqualTo(91);
        await Assert.That(empty?.Length).IsEqualTo(0);
        await Assert.That(emptyMarker).IsEqualTo(92);
        await Assert.That(missing).IsNull();
        await Assert.That(nullMarker).IsEqualTo(93);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(5)]
    public async Task ReadContiguousMemorySlice_InvalidLength_PreservesCursor(int length)
    {
        var reader = new KafkaProtocolReader(new byte[] { 1, 2, 3, 4, 5 });
        _ = reader.ReadInt8();
        bool rejected = false;
        try
        {
            _ = reader.ReadContiguousMemorySlice(length);
        }
        catch (MalformedProtocolDataException)
        {
            rejected = true;
        }

        long consumed = reader.Consumed;
        sbyte next = reader.ReadInt8();

        await Assert.That(rejected).IsTrue();
        await Assert.That(consumed).IsEqualTo(1);
        await Assert.That(next).IsEqualTo((sbyte)2);
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(4, false)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    [Arguments(4, true)]
    public async Task ReadMemorySlice_PreservesBorrowingAndCursor(int inputKind, bool contiguous)
    {
        byte[] data = [1, 2, 3, 4, 5];
        KafkaProtocolReader reader = inputKind switch
        {
            0 => new KafkaProtocolReader(data.AsMemory()),
            1 => new KafkaProtocolReader(data.AsSpan()),
            2 => new KafkaProtocolReader(new ReadOnlySequence<byte>(data)),
            3 => new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 2)),
            _ => new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 4))
        };
        _ = reader.ReadInt8();
        ReadOnlyMemory<byte> empty = contiguous ? reader.ReadContiguousMemorySlice(0) : reader.ReadMemorySlice(0);
        long afterEmpty = reader.Consumed;
        ReadOnlyMemory<byte> slice = contiguous ? reader.ReadContiguousMemorySlice(3) : reader.ReadMemorySlice(3);
        long afterSlice = reader.Consumed;
        sbyte remainingByte = reader.ReadInt8();
        data[1] = 9;

        await Assert.That(empty.IsEmpty).IsTrue();
        await Assert.That(afterEmpty).IsEqualTo(1);
        await Assert.That(afterSlice).IsEqualTo(4);
        await Assert.That(remainingByte).IsEqualTo((sbyte)5);
        await Assert.That(slice.Length).IsEqualTo(3);
        await Assert.That(slice.Span[0]).IsEqualTo((byte)(inputKind is 0 or 2 or 4 ? 9 : 2));
        await Assert.That(slice.Span[2]).IsEqualTo((byte)4);
    }

    public enum ReaderInput
    {
        Memory,
        Span,
        SingleSegment,
        MultiSegment
    }

    [Test]
    [MatrixDataSource]
    public async Task GetRemainingSequence_RepeatedCallsPreserveCursorAndStorage(
        [Matrix(ReaderInput.Memory, ReaderInput.Span, ReaderInput.SingleSegment, ReaderInput.MultiSegment)] ReaderInput input,
        [Matrix(0, 1, 2, 3, 4)] int consumed)
    {
        byte[] data = [99, 1, 2, 3, 4, 98];
        ReadOnlyMemory<byte> frame = data.AsMemory(1, 4);
        KafkaProtocolReader reader = input switch
        {
            ReaderInput.Memory => new KafkaProtocolReader(frame),
            ReaderInput.Span => new KafkaProtocolReader(frame.Span),
            ReaderInput.SingleSegment => new KafkaProtocolReader(new ReadOnlySequence<byte>(frame)),
            ReaderInput.MultiSegment => new KafkaProtocolReader(
                SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 3).Slice(1, 4)),
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        reader.Skip(consumed);

        ReadOnlySequence<byte> first = reader.GetRemainingSequence();
        (long Consumed, long Remaining, bool End) afterFirst = (reader.Consumed, reader.Remaining, reader.End);
        ReadOnlySequence<byte> second = reader.GetRemainingSequence();
        (long Consumed, long Remaining, bool End) afterSecond = (reader.Consumed, reader.Remaining, reader.End);
        sbyte? next = consumed < frame.Length ? reader.ReadInt8() : null;

        (long Consumed, long Remaining, bool End) expectedCursor = (consumed, frame.Length - consumed, consumed == frame.Length);
        await Assert.That(afterFirst).IsEqualTo(expectedCursor);
        await Assert.That(afterSecond).IsEqualTo(expectedCursor);
        await Assert.That(next).IsEqualTo(consumed < frame.Length ? (sbyte?)(consumed + 1) : null);

        byte[] unread = frame[consumed..].ToArray();
        await Assert.That(first.ToArray().SequenceEqual(unread)).IsTrue();
        await Assert.That(second.ToArray().SequenceEqual(unread)).IsTrue();

        data.AsSpan(1, frame.Length).Fill(42);
        byte[] expected = input == ReaderInput.Span ? unread : frame[consumed..].ToArray();
        await Assert.That(first.ToArray().SequenceEqual(expected)).IsTrue();
        await Assert.That(second.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task ReadInt16_ReadsBigEndian()
    {
        byte[] data = new byte[] { 0x01, 0x02 };
        var reader = new KafkaProtocolReader(data);

        short result = reader.ReadInt16();

        await Assert.That(result).IsEqualTo((short)0x0102);
    }

    [Test]
    public async Task ReadInt32_ReadsBigEndian()
    {
        byte[] data = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var reader = new KafkaProtocolReader(data);

        int result = reader.ReadInt32();

        await Assert.That(result).IsEqualTo(0x01020304);
    }

    [Test]
    public async Task ReadInt64_ReadsBigEndian()
    {
        byte[] data = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };
        var reader = new KafkaProtocolReader(data);

        long result = reader.ReadInt64();

        await Assert.That(result).IsEqualTo(0x0102030405060708);
    }

    [Test]
    public async Task ReadVarInt_ReadsZero()
    {
        byte[] data = new byte[] { 0x00 };
        var reader = new KafkaProtocolReader(data);

        int result = reader.ReadVarInt();

        await Assert.That(result).IsEqualTo(0);
    }

    [Test]
    public async Task ReadVarInt_ReadsPositiveNumber()
    {
        byte[] data = new byte[] { 0x02 }; // ZigZag encoded 1
        var reader = new KafkaProtocolReader(data);

        int result = reader.ReadVarInt();

        await Assert.That(result).IsEqualTo(1);
    }

    [Test]
    public async Task ReadVarInt_ReadsNegativeNumber()
    {
        byte[] data = new byte[] { 0x01 }; // ZigZag encoded -1
        var reader = new KafkaProtocolReader(data);

        int result = reader.ReadVarInt();

        await Assert.That(result).IsEqualTo(-1);
    }

    [Test]
    public async Task ReadVarInt_ReadsLargeNumber()
    {
        byte[] data = new byte[] { 0x80, 0x01 }; // ZigZag encoded 64
        var reader = new KafkaProtocolReader(data);

        int result = reader.ReadVarInt();

        await Assert.That(result).IsEqualTo(64);
    }

    [Test]
    public async Task ReadString_ReadsNullString()
    {
        byte[] data = new byte[] { 0xFF, 0xFF }; // -1 length
        var reader = new KafkaProtocolReader(data);

        string? result = reader.ReadString();

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ReadString_ReadsEmptyString()
    {
        byte[] data = new byte[] { 0x00, 0x00 }; // 0 length
        var reader = new KafkaProtocolReader(data);

        string? result = reader.ReadString();

        await Assert.That(result).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task ReadString_ReadsUtf8String()
    {
        byte[] data = new byte[] { 0x00, 0x04, (byte)'t', (byte)'e', (byte)'s', (byte)'t' };
        var reader = new KafkaProtocolReader(data);

        string? result = reader.ReadString();

        await Assert.That(result).IsEqualTo("test");
    }

    [Test]
    [MatrixDataSource]
    public async Task ReadStringContent_ConsumesExactlyUtf8ByteCount([Matrix(false, true)] bool segmented)
    {
        KafkaProtocolReader reader = CreateStringContentReader(segmented);

        string empty = reader.ReadStringContent(0);
        long afterEmpty = reader.Consumed;
        string text = reader.ReadStringContent("A€"u8.Length);
        long afterText = reader.Consumed;
        sbyte next = reader.ReadInt8();

        await Assert.That(empty).IsEqualTo(string.Empty);
        await Assert.That(afterEmpty).IsEqualTo(1);
        await Assert.That(text).IsEqualTo("A€");
        await Assert.That(afterText).IsEqualTo(5);
        await Assert.That(next).IsEqualTo((sbyte)'!');
    }

    [Test]
    [MatrixDataSource]
    public async Task ReadStringContent_InvalidLength_PreservesCursor(
        [Matrix(false, true)] bool segmented,
        [Matrix(-1, 6)] int length)
    {
        KafkaProtocolReader reader = CreateStringContentReader(segmented);

        bool rejected = false;
        try
        {
            _ = reader.ReadStringContent(length);
        }
        catch (MalformedProtocolDataException)
        {
            rejected = true;
        }

        long consumed = reader.Consumed;
        sbyte next = reader.ReadInt8();

        await Assert.That(rejected).IsTrue();
        await Assert.That(consumed).IsEqualTo(1);
        await Assert.That(next).IsEqualTo((sbyte)'A');
    }

    [Test]
    public async Task ReadCompactString_ReadsUtf8String()
    {
        byte[] data = new byte[] { 0x05, (byte)'t', (byte)'e', (byte)'s', (byte)'t' }; // length + 1 = 5
        var reader = new KafkaProtocolReader(data);

        string? result = reader.ReadCompactString();

        await Assert.That(result).IsEqualTo("test");
    }

    [Test]
    public async Task ReadBytes_ClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = new byte[] { 0x7F, 0xFF, 0xFF, 0xFF };

        MalformedProtocolDataException exception = ReadThrowsMalformed(data, static (ref KafkaProtocolReader reader) => reader.ReadBytes());

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadBytes_MultiSegmentClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = new byte[] { 0x00, 0x00, 0x00, 0x05, 0x01, 0x02 };
        ReadOnlySequence<byte> sequence = SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 2);

        MalformedProtocolDataException exception = ReadThrowsMalformed(sequence, static (ref KafkaProtocolReader reader) => reader.ReadBytes());

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    [MatrixDataSource]
    public async Task ReadRawBytes_ShortRead_PreservesUnreadBytesForRetry([Matrix(false, true)] bool segmented)
    {
        byte[] data = [0xFF, 0x12, 0x34, 0x56];
        KafkaProtocolReader reader = segmented
            ? new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 2))
            : new KafkaProtocolReader(data);
        reader.ReadInt8();

        bool rejected = false;
        try
        {
            reader.ReadRawBytes(new byte[4].AsSpan());
        }
        catch (InsufficientDataException)
        {
            rejected = true;
        }

        long afterFailure = reader.Remaining;
        byte[] payload = new byte[3];
        reader.ReadRawBytes(payload.AsSpan());
        long afterRetry = reader.Remaining;

        await Assert.That(rejected).IsTrue();
        await Assert.That(afterFailure).IsEqualTo(3);
        await Assert.That(payload).IsEquivalentTo(data[1..], CollectionOrdering.Matching);
        await Assert.That(afterRetry).IsEqualTo(0);
    }

    [Test]
    public async Task ReadRawBytes_ClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = Array.Empty<byte>();

        MalformedProtocolDataException exception = ReadThrowsMalformed(data, static (ref KafkaProtocolReader reader) => reader.ReadRawBytes(int.MaxValue));

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadMemorySlice_MultiSegmentClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        ReadOnlySequence<byte> sequence = SequenceTestHelpers.CreateMultiSegmentSequence(new byte[] { 0x01, 0x02 }, splitAt: 1);

        MalformedProtocolDataException exception = ReadThrowsMalformed(sequence, static (ref KafkaProtocolReader reader) => reader.ReadMemorySlice(3));

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadCompactArray_ClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = new byte[] { 0x04 };

        MalformedProtocolDataException exception = ReadThrowsMalformed(
            data,
            static (ref KafkaProtocolReader reader) => reader.ReadCompactArray(static (ref KafkaProtocolReader r) => r.ReadInt8()));

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadNullableArray_ClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = new byte[] { 0x7F, 0xFF, 0xFF, 0xFF };

        MalformedProtocolDataException exception = ReadThrowsMalformed(
            data,
            static (ref KafkaProtocolReader reader) =>
                reader.ReadNullableArray(static (ref KafkaProtocolReader r) => r.ReadInt8()));

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadString_ClaimedLengthExceedsRemaining_ThrowsMalformedProtocolDataException()
    {
        byte[] data = new byte[] { 0x00, 0x05, (byte)'a', (byte)'b' };

        MalformedProtocolDataException exception = ReadThrowsMalformed(data, static (ref KafkaProtocolReader reader) => reader.ReadString());

        await Assert.That(exception.Message).Contains("claimed length");
    }

    [Test]
    public async Task ReadBoolean_ReadsTrue()
    {
        byte[] data = new byte[] { 0x01 };
        var reader = new KafkaProtocolReader(data);

        bool result = reader.ReadBoolean();

        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task ReadBoolean_ReadsFalse()
    {
        byte[] data = new byte[] { 0x00 };
        var reader = new KafkaProtocolReader(data);

        bool result = reader.ReadBoolean();

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task Consumed_TracksConsumedBytes()
    {
        byte[] data = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };
        var reader = new KafkaProtocolReader(data);

        _ = reader.ReadInt32();

        await Assert.That(reader.Consumed).IsEqualTo(4);
    }

    [Test]
    public async Task Remaining_TracksRemainingBytes()
    {
        byte[] data = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };
        var reader = new KafkaProtocolReader(data);

        _ = reader.ReadInt32();

        await Assert.That(reader.Remaining).IsEqualTo(2);
    }

    private static KafkaProtocolReader CreateStringContentReader(bool segmented)
    {
        // Split after the first byte of the three-byte euro sign.
        byte[] data = "xA€!"u8.ToArray();
        KafkaProtocolReader reader = segmented
            ? new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt: 3))
            : new KafkaProtocolReader(data);
        _ = reader.ReadInt8();
        return reader;
    }

    private static MalformedProtocolDataException ReadThrowsMalformed(
        byte[] data,
        ReadAction read)
    {
        try
        {
            var reader = new KafkaProtocolReader(data);
            read(ref reader);
        }
        catch (MalformedProtocolDataException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("Expected MalformedProtocolDataException");
    }

    private static MalformedProtocolDataException ReadThrowsMalformed(
        ReadOnlySequence<byte> data,
        ReadAction read)
    {
        try
        {
            var reader = new KafkaProtocolReader(data);
            read(ref reader);
        }
        catch (MalformedProtocolDataException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("Expected MalformedProtocolDataException");
    }

    private delegate void ReadAction(ref KafkaProtocolReader reader);
}
