using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Pins the record, header and protocol string encoders to a field-by-field reference encoding
/// at every varint and UTF-8 length boundary, including writers that return spans of exactly
/// the requested size.
/// </summary>
public class RecordEncodingTests
{
    [Test]
    public async Task VarUIntSize_MatchesReferenceAtEveryBitBoundary()
    {
        for (int bits = 0; bits < 32; bits++)
        {
            uint low = 1u << bits;
            foreach (uint value in new[] { low - 1, low, low + 1 })
            {
                await Assert.That(Record.VarUIntSize(value)).IsEqualTo(ReferenceVarULong(value).Length);
            }
        }

        await Assert.That(Record.VarUIntSize(uint.MaxValue)).IsEqualTo(5);
    }

    [Test]
    public async Task VarULongSize_MatchesReferenceAtEveryBitBoundary()
    {
        for (int bits = 0; bits < 64; bits++)
        {
            ulong low = 1ul << bits;
            foreach (ulong value in new[] { low - 1, low, low + 1 })
            {
                await Assert.That(Record.VarULongSize(value)).IsEqualTo(ReferenceVarULong(value).Length);
            }
        }

        await Assert.That(Record.VarULongSize(ulong.MaxValue)).IsEqualTo(10);
    }

    [Test]
    public async Task SpanVarIntWriters_MatchReference_WithRoomAndAtTheEnd()
    {
        foreach (long value in SignedBoundaryValues())
        {
            byte[] expectedLong = ReferenceVarULong(ZigZag(value));
            await AssertSpanVarLong(value, expectedLong);

            if (value is >= int.MinValue and <= int.MaxValue)
            {
                byte[] expectedInt = ReferenceVarULong(ZigZag((int)value));
                await Assert.That(Record.VarIntSize((int)value)).IsEqualTo(expectedInt.Length);
                await AssertSpanVarInt((int)value, expectedInt);
            }

            await Assert.That(Record.VarLongSize(value)).IsEqualTo(expectedLong.Length);
        }
    }

    [Test]
    public async Task Write_MatchesReferenceEncoding_ForEveryFieldShape()
    {
        foreach (Record record in RecordShapes())
        {
            byte[] expected = ReferenceEncode(record);

            byte[] arrayWriterBytes = WriteRecord(record, new ArrayBufferWriter<byte>(), out int arrayWriterCount);
            byte[] exactWriterBytes = WriteRecord(record, new ExactSpanBufferWriter(), out int exactWriterCount);

            await Assert.That(arrayWriterBytes).IsEquivalentTo(expected, CollectionOrdering.Matching);
            await Assert.That(exactWriterBytes).IsEquivalentTo(expected, CollectionOrdering.Matching);
            await Assert.That(arrayWriterCount).IsEqualTo(expected.Length);
            await Assert.That(exactWriterCount).IsEqualTo(expected.Length);

            var reader = new KafkaProtocolReader(expected);
            var decoded = Record.Read(ref reader);
            await Assert.That(decoded.Attributes).IsEqualTo(record.Attributes);
            await Assert.That(decoded.TimestampDelta).IsEqualTo(record.TimestampDelta);
            await Assert.That(decoded.OffsetDelta).IsEqualTo(record.OffsetDelta);
            await Assert.That(decoded.IsKeyNull).IsEqualTo(record.IsKeyNull);
            await Assert.That(decoded.IsValueNull).IsEqualTo(record.IsValueNull);
            await Assert.That(decoded.EffectiveHeaderCount).IsEqualTo(record.EffectiveHeaderCount);
        }
    }

    [Test]
    public async Task Encode_MatchesWrite_ForProducerRecordsWithZeroAttributes()
    {
        foreach (Record shape in RecordShapes())
        {
            Record record = shape with
            {
                Attributes = 0
            };
            byte[] expected = ReferenceEncode(record);
            int bodySize = Record.ComputeBodySize(
                record.TimestampDelta,
                record.OffsetDelta,
                record.IsKeyNull,
                record.Key.Length,
                record.IsValueNull,
                record.Value.Length,
                record.Headers,
                record.EffectiveHeaderCount);
            byte[] encoded = new byte[Record.VarIntSize(bodySize) + bodySize];

            Record.Encode(
                encoded,
                bodySize,
                record.TimestampDelta,
                record.OffsetDelta,
                record.Key.Span,
                record.IsKeyNull,
                record.Value.Span,
                record.IsValueNull,
                record.Headers,
                record.EffectiveHeaderCount);

            await Assert.That(encoded).IsEquivalentTo(expected, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task HeaderWrite_MatchesReferenceEncoding_AtKeyLengthBoundaries()
    {
        foreach (Header header in HeaderShapes())
        {
            byte[] expected = ReferenceEncodeHeader(header);

            byte[] written = WriteHeader(header, out int bytesWritten);

            await Assert.That(written).IsEquivalentTo(expected, CollectionOrdering.Matching);
            await Assert.That(bytesWritten).IsEqualTo(expected.Length);
            await Assert.That(HeaderProtocol.CalculateSize(in header)).IsEqualTo(expected.Length);
        }
    }

    [Test]
    public async Task ProtocolStringWriters_MatchReference_WithExactAndLargeSpans()
    {
        foreach (string value in StringShapes())
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);

            byte[] expectedString = new byte[2 + utf8.Length];
            BinaryPrimitives.WriteInt16BigEndian(expectedString, (short)utf8.Length);
            utf8.CopyTo(expectedString, 2);
            byte[] expectedCompact = [.. ReferenceVarULong((ulong)utf8.Length + 1), .. utf8];

            foreach (bool exact in new[] { false, true })
            {
                await Assert.That(WriteWith(exact, (ref KafkaProtocolWriter w) => w.WriteString(value))).IsEquivalentTo(expectedString, CollectionOrdering.Matching);
                await Assert.That(WriteWith(exact, (ref KafkaProtocolWriter w) => w.WriteString(value.AsSpan()))).IsEquivalentTo(expectedString, CollectionOrdering.Matching);
                await Assert.That(WriteWith(exact, (ref KafkaProtocolWriter w) => w.WriteCompactString(value))).IsEquivalentTo(expectedCompact, CollectionOrdering.Matching);
                await Assert.That(WriteWith(exact, (ref KafkaProtocolWriter w) => w.WriteCompactString(value.AsSpan()))).IsEquivalentTo(expectedCompact, CollectionOrdering.Matching);
                await Assert.That(WriteWith(exact, (ref KafkaProtocolWriter w) => w.WriteStringContent(value))).IsEquivalentTo(utf8, CollectionOrdering.Matching);
            }
        }
    }

    [Test]
    public async Task ProtocolStringWriters_AsciiShortString_ReserveOnlyTheEncodedBytes()
    {
        var output = new ExactSpanBufferWriter();
        var writer = new KafkaProtocolWriter(output);

        writer.WriteCompactString("client-id");
        writer.WriteString("client-id");
        writer.WriteStringContent("client-id");

        await Assert.That(output.SizeHints).IsEquivalentTo(new[] { 1 + 9, 2 + 9, 9 }, CollectionOrdering.Matching);
    }

    private delegate void WriterAction(ref KafkaProtocolWriter writer);

    private static byte[] WriteWith(bool exactSpans, WriterAction action)
    {
        IBufferWriter<byte> output = exactSpans ? new ExactSpanBufferWriter() : new ArrayBufferWriter<byte>(16);
        var writer = new KafkaProtocolWriter(output);
        action(ref writer);
        byte[] written = exactSpans
            ? ((ExactSpanBufferWriter)output).WrittenSpan.ToArray()
            : ((ArrayBufferWriter<byte>)output).WrittenSpan.ToArray();
        return writer.BytesWritten == written.Length ? written : [];
    }

    private static byte[] WriteHeader(Header header, out int bytesWritten)
    {
        var output = new ExactSpanBufferWriter();
        var writer = new KafkaProtocolWriter(output);
        HeaderProtocol.Write(in header, ref writer);
        bytesWritten = writer.BytesWritten;
        return output.WrittenSpan.ToArray();
    }

    private static byte[] WriteRecord(Record record, IBufferWriter<byte> output, out int bytesWritten)
    {
        var writer = new KafkaProtocolWriter(output);
        record.Write(ref writer);
        bytesWritten = writer.BytesWritten;
        return output switch
        {
            ArrayBufferWriter<byte> array => array.WrittenSpan.ToArray(),
            ExactSpanBufferWriter exact => exact.WrittenSpan.ToArray(),
            _ => throw new InvalidOperationException()
        };
    }

    private static async Task AssertSpanVarInt(int value, byte[] expected)
    {
        byte[] roomy = new byte[16];
        int offset = 1;
        Record.WriteVarInt(roomy, ref offset, value);
        await Assert.That(roomy.AsSpan(1, offset - 1).ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);

        byte[] exact = new byte[expected.Length];
        offset = 0;
        Record.WriteVarInt(exact, ref offset, value);
        await Assert.That(exact).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(offset).IsEqualTo(expected.Length);
    }

    private static async Task AssertSpanVarLong(long value, byte[] expected)
    {
        byte[] roomy = new byte[16];
        int offset = 1;
        Record.WriteVarLong(roomy, ref offset, value);
        await Assert.That(roomy.AsSpan(1, offset - 1).ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);

        byte[] exact = new byte[expected.Length];
        offset = 0;
        Record.WriteVarLong(exact, ref offset, value);
        await Assert.That(exact).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(offset).IsEqualTo(expected.Length);
    }

    private static IEnumerable<long> SignedBoundaryValues()
    {
        yield return 0;
        yield return long.MaxValue;
        yield return long.MinValue;
        for (int bits = 0; bits < 63; bits++)
        {
            long magnitude = 1L << bits;
            yield return magnitude - 1;
            yield return magnitude;
            yield return -magnitude;
            yield return -magnitude - 1;
        }
    }

    private static IEnumerable<Record> RecordShapes()
    {
        Header[] headers = [.. HeaderShapes()];
        foreach (long timestampDelta in new[] { 0L, 63L, 64L, -1L, 1L << 40, long.MaxValue, long.MinValue })
        {
            foreach (int offsetDelta in new[] { 0, 64, 8192, int.MaxValue })
            {
                yield return new Record
                {
                    Attributes = 0,
                    TimestampDelta = timestampDelta,
                    OffsetDelta = offsetDelta,
                    Key = Bytes(5),
                    Value = Bytes(10)
                };
            }
        }

        foreach (int keyLength in new[] { -1, 0, 63, 64, 8191, 8192 })
        {
            foreach (int valueLength in new[] { -1, 0, 1, 64, 1_048_576 })
            {
                yield return new Record
                {
                    Attributes = 0x05,
                    TimestampDelta = 3,
                    OffsetDelta = 7,
                    Key = keyLength < 0 ? ReadOnlyMemory<byte>.Empty : Bytes(keyLength),
                    IsKeyNull = keyLength < 0,
                    Value = valueLength < 0 ? ReadOnlyMemory<byte>.Empty : Bytes(valueLength),
                    IsValueNull = valueLength < 0
                };
            }
        }

        yield return new Record
        {
            TimestampDelta = 1,
            OffsetDelta = 1,
            Key = Bytes(3),
            Value = Bytes(3),
            Headers = headers,
            HeaderCount = headers.Length
        };

        // A pooled header array longer than the header count encodes only the counted headers.
        yield return new Record
        {
            TimestampDelta = 1,
            OffsetDelta = 1,
            Key = Bytes(3),
            Value = Bytes(3),
            Headers = headers,
            HeaderCount = 2
        };
    }

    private static IEnumerable<Header> HeaderShapes()
    {
        yield return new Header("", Bytes(1));
        yield return new Header("k", Bytes(0));
        yield return new Header("null-value", ReadOnlyMemory<byte>.Empty, isNull: true);
        yield return new Header(new string('a', 63), Bytes(4));
        yield return new Header(new string('a', 64), Bytes(4));
        yield return new Header(new string('a', 200), Bytes(70));
        yield return new Header(new string('é', 31), Bytes(2));
        yield return new Header(new string('é', 32), Bytes(2));
        yield return new Header(new string('ࠀ', 21), Bytes(2));
        yield return new Header(string.Concat(Enumerable.Repeat("🚀", 15)), Bytes(2));
        yield return new Header(string.Concat(Enumerable.Repeat("🚀", 16)), Bytes(2));
    }

    private static IEnumerable<string> StringShapes()
    {
        foreach (int length in new[] { 0, 1, 63, 64, 125, 126, 127, 128, 129, 300 })
        {
            yield return new string('a', length);
        }

        foreach (int length in new[] { 1, 62, 63, 64, 200 })
        {
            yield return new string('é', length);
        }

        yield return "client-ࠀ";
        yield return string.Concat(Enumerable.Repeat("🚀", 31));
        yield return string.Concat(Enumerable.Repeat("🚀", 32));
    }

    private static byte[] ReferenceEncode(Record record)
    {
        var body = new List<byte> { record.Attributes };
        body.AddRange(ReferenceVarULong(ZigZag(record.TimestampDelta)));
        body.AddRange(ReferenceVarULong(ZigZag(record.OffsetDelta)));
        AddNullableBytes(body, record.IsKeyNull, record.Key.Span);
        AddNullableBytes(body, record.IsValueNull, record.Value.Span);
        int headerCount = record.EffectiveHeaderCount;
        body.AddRange(ReferenceVarULong(ZigZag(headerCount)));
        for (int i = 0; i < headerCount; i++)
        {
            body.AddRange(ReferenceEncodeHeader(record.Headers![i]));
        }

        return [.. ReferenceVarULong(ZigZag(body.Count)), .. body];
    }

    private static byte[] ReferenceEncodeHeader(Header header)
    {
        byte[] key = Encoding.UTF8.GetBytes(header.Key);
        var bytes = new List<byte>();
        bytes.AddRange(ReferenceVarULong(ZigZag(key.Length)));
        bytes.AddRange(key);
        AddNullableBytes(bytes, header.IsValueNull, header.RawValue.Span);
        return [.. bytes];
    }

    private static void AddNullableBytes(List<byte> destination, bool isNull, ReadOnlySpan<byte> value)
    {
        if (isNull)
        {
            destination.AddRange(ReferenceVarULong(ZigZag(-1)));
            return;
        }

        destination.AddRange(ReferenceVarULong(ZigZag(value.Length)));
        destination.AddRange(value.ToArray());
    }

    private static ulong ZigZag(int value)
    {
        return (uint)((value << 1) ^ (value >> 31));
    }

    private static ulong ZigZag(long value)
    {
        return (ulong)((value << 1) ^ (value >> 63));
    }

    private static byte[] ReferenceVarULong(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            byte next = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add(value == 0 ? next : (byte)(next | 0x80));
        }
        while (value != 0);

        return [.. bytes];
    }

    private static ReadOnlyMemory<byte> Bytes(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 31);
        }

        return bytes;
    }

    /// <summary>Returns spans of exactly the requested size, so no encoder can rely on slack.</summary>
    private sealed class ExactSpanBufferWriter : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[16];
        private int _written;

        public List<int> SizeHints
        {
            get;
        } = [];

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count)
        {
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Reserve(sizeHint);
            return _buffer.AsMemory(_written, Math.Max(sizeHint, 1));
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Reserve(sizeHint);
            return _buffer.AsSpan(_written, Math.Max(sizeHint, 1));
        }

        private void Reserve(int sizeHint)
        {
            SizeHints.Add(sizeHint);
            int required = _written + Math.Max(sizeHint, 1);
            if (required > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(required, _buffer.Length * 2));
            }
        }
    }
}
