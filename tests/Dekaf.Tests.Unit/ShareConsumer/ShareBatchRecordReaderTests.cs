using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareBatchRecordReaderTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Read_PreservesRawFieldsAndHeaderNullability(bool nullPayloads)
    {
        ReadOnlyMemory<byte> data = Encode(new Record
        {
            OffsetDelta = 7,
            TimestampDelta = 13,
            Key = "key"u8.ToArray(),
            Value = "value"u8.ToArray(),
            IsKeyNull = nullPayloads,
            IsValueNull = nullPayloads,
            Headers = [new Header("first", new byte[] { 42 }), new Header("second", (byte[]?)null)],
            HeaderCount = 2
        });
        ShareBatchRecordData parsed = Parse(data);
        await Assert.That(parsed.OffsetDelta).IsEqualTo(7);
        await Assert.That(parsed.TimestampDelta).IsEqualTo(13);
        await Assert.That(parsed.IsKeyNull).IsEqualTo(nullPayloads);
        await Assert.That(parsed.IsValueNull).IsEqualTo(nullPayloads);
        await Assert.That(parsed.Key.Span.SequenceEqual(nullPayloads ? [] : "key"u8)).IsTrue();
        await Assert.That(parsed.Value.Span.SequenceEqual(nullPayloads ? [] : "value"u8)).IsTrue();
        await Assert.That(parsed.HeaderCount).IsEqualTo(2);
        var reader = new KafkaProtocolReader(parsed.HeaderBytes);
        ReadOnlyMemory<byte> firstKey = reader.ReadMemorySlice(reader.ReadVarInt());
        ReadOnlyMemory<byte> firstValue = reader.ReadMemorySlice(reader.ReadVarInt());
        ReadOnlyMemory<byte> secondKey = reader.ReadMemorySlice(reader.ReadVarInt());
        int secondLength = reader.ReadVarInt();
        bool consumedAllHeaders = reader.End;
        await Assert.That(firstKey.Span.SequenceEqual("first"u8)).IsTrue();
        await Assert.That(firstValue.Span.SequenceEqual(new byte[] { 42 })).IsTrue();
        await Assert.That(secondKey.Span.SequenceEqual("second"u8)).IsTrue();
        await Assert.That(secondLength).IsEqualTo(-1);
        await Assert.That(consumedAllHeaders).IsTrue();
    }

    [Test]
    public async Task Read_DistinctHeaderKeys_DoNotAllocateOrInternStrings()
    {
        var inputs = new ReadOnlyMemory<byte>[256];
        for (int index = 0; index < inputs.Length; index++)
        {
            inputs[index] = Encode(new Record
            {
                OffsetDelta = index,
                IsKeyNull = true,
                Value = new byte[] { 42 },
                Headers = [new Header($"header-{index}", new byte[] { 1 })],
                HeaderCount = 1
            });
        }

        _ = Parse(inputs[0]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long checksum = 0;
        for (int index = 0; index < inputs.Length; index++)
        {
            checksum += Parse(inputs[index]).OffsetDelta;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(checksum).IsEqualTo(32640);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Read_TruncatedBody_ThrowsInsufficientData()
    {
        ReadOnlyMemory<byte> input = Encode(new Record { IsKeyNull = true, Value = "payload"u8.ToArray() });
        await Assert.That(() => Parse(input[..^1])).Throws<InsufficientDataException>();
    }

    [Test]
    public async Task Read_Headerless_ReturnsEmptyHeaderBytesAndConsumesOneRecord()
    {
        ReadOnlyMemory<byte> first = Encode(new Record { OffsetDelta = 1, IsKeyNull = true, Value = "a"u8.ToArray() });
        ReadOnlyMemory<byte> second = Encode(new Record { OffsetDelta = 2, IsKeyNull = true, Value = "b"u8.ToArray() });
        byte[] data = [.. first.Span, .. second.Span];
        (ShareBatchRecordData parsed, long firstEnd, ShareBatchRecordData next, bool end) = ReadTwo(data);

        await Assert.That(parsed.HeaderCount).IsEqualTo(0);
        await Assert.That(parsed.HeaderBytes.IsEmpty).IsTrue();
        await Assert.That(firstEnd).IsEqualTo(first.Length);
        await Assert.That(next.OffsetDelta).IsEqualTo(2);
        await Assert.That(next.Value.Span.SequenceEqual("b"u8)).IsTrue();
        await Assert.That(end).IsTrue();
    }

    private static (ShareBatchRecordData First, long FirstEnd, ShareBatchRecordData Second, bool End) ReadTwo(byte[] data)
    {
        var reader = new KafkaProtocolReader(data);
        ShareBatchRecordData first = ShareBatchRecordReader.Read(ref reader);
        long firstEnd = reader.Consumed;
        ShareBatchRecordData second = ShareBatchRecordReader.Read(ref reader);
        return (first, firstEnd, second, reader.End);
    }

    [Test]
    [Arguments(0)]
    [Arguments(2)]
    public async Task Read_BodyWithTrailingBytes_ThrowsMalformed(int headerCount)
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0);
        bodyWriter.WriteVarLong(0);
        bodyWriter.WriteVarInt(0);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(headerCount);
        for (int index = 0; index < headerCount; index++)
        {
            bodyWriter.WriteVarInt(1);
            bodyWriter.WriteInt8((sbyte)'k');
            bodyWriter.WriteVarInt(-1);
        }

        bodyWriter.WriteInt8(0); // One byte past the last field.
        bodyWriter.WriteInt8(0);
        ReadOnlyMemory<byte> input = Frame(body.WrittenSpan);

        await Assert.That(() => Parse(input)).Throws<MalformedProtocolDataException>();
    }

    [Test]
    public async Task Read_FieldPastDeclaredBody_ThrowsMalformedWithoutConsumingTheNextRecord()
    {
        // The value length claims more bytes than the body holds; the next record's bytes follow.
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0);
        bodyWriter.WriteVarLong(0);
        bodyWriter.WriteVarInt(0);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(4);
        byte[] data = [.. Frame(body.WrittenSpan).Span, .. Encode(new Record { IsKeyNull = true, IsValueNull = true }).Span];

        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(data);
            _ = ShareBatchRecordReader.Read(ref reader);
        }).Throws<MalformedProtocolDataException>();
    }

    [Test]
    public async Task Read_NullHeaderKey_ThrowsMalformed()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0);
        bodyWriter.WriteVarLong(0);
        bodyWriter.WriteVarInt(0);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(1);
        bodyWriter.WriteVarInt(-1);
        bodyWriter.WriteVarInt(-1);

        await Assert.That(() => Parse(Frame(body.WrittenSpan))).Throws<MalformedProtocolDataException>();
    }

    private static ReadOnlyMemory<byte> Frame(ReadOnlySpan<byte> body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteVarInt(body.Length);
        writer.WriteRawBytes(body);
        return buffer.WrittenMemory;
    }

    private static ShareBatchRecordData Parse(ReadOnlyMemory<byte> data)
    {
        var reader = new KafkaProtocolReader(data);
        ShareBatchRecordData record = ShareBatchRecordReader.Read(ref reader);
        if (!reader.End)
        {
            throw new InvalidOperationException("The record reader left trailing bytes.");
        }

        return record;
    }

    private static ReadOnlyMemory<byte> Encode(Record record)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        record.Write(ref writer);
        return buffer.WrittenMemory;
    }
}
