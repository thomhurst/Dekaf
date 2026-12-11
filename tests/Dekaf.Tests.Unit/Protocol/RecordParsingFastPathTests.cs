using System.Buffers;
using Dekaf.Internal;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Covers the record parsing fast paths: the single-span batch header decode, three-byte
/// varints, bounded slices and interned header keys, and the return of pooled header arrays
/// when a batch is disposed, including after a parse failure and for batches mixing
/// headerless and headered records.
/// </summary>
public class RecordParsingFastPathTests
{
    [Test]
    public async Task BatchHeader_ContiguousAndSegmentedReaders_DecodeSameFields()
    {
        byte[] bytes = WriteBatch(new RecordBatch
        {
            BaseOffset = 0x0102030405060708,
            PartitionLeaderEpoch = 0x11223344,
            Attributes = RecordBatchAttributes.IsTransactional,
            LastOffsetDelta = 1,
            BaseTimestamp = 0x0A0B0C0D0E0F1011,
            MaxTimestamp = 0x0A0B0C0D0E0F1012,
            ProducerId = 0x2122232425262728,
            ProducerEpoch = 0x3132,
            BaseSequence = 0x41424344,
            Records =
            [
                new Record { OffsetDelta = 0, Value = "a"u8.ToArray() },
                new Record { OffsetDelta = 1, Value = "b"u8.ToArray() }
            ]
        });

        using RecordBatch expected = ReadBatch(new KafkaProtocolReader(bytes), out long contiguousConsumed);
        await Assert.That(contiguousConsumed).IsEqualTo(bytes.Length);

        for (int splitAt = 1; splitAt <= RecordBatch.TotalBatchHeaderSize; splitAt++)
        {
            using RecordBatch actual = ReadBatch(
                new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(bytes, splitAt)),
                out long segmentedConsumed);

            await Assert.That(actual.BaseOffset).IsEqualTo(expected.BaseOffset).Because($"split at {splitAt}");
            await Assert.That(actual.BatchLength).IsEqualTo(expected.BatchLength);
            await Assert.That(actual.PartitionLeaderEpoch).IsEqualTo(0x11223344);
            await Assert.That(actual.Magic).IsEqualTo((byte)2);
            await Assert.That(actual.Crc).IsEqualTo(expected.Crc);
            await Assert.That(actual.Attributes).IsEqualTo(expected.Attributes);
            await Assert.That(actual.LastOffsetDelta).IsEqualTo(1);
            await Assert.That(actual.BaseTimestamp).IsEqualTo(0x0A0B0C0D0E0F1011);
            await Assert.That(actual.MaxTimestamp).IsEqualTo(0x0A0B0C0D0E0F1012);
            await Assert.That(actual.ProducerId).IsEqualTo(0x2122232425262728);
            await Assert.That(actual.ProducerEpoch).IsEqualTo((short)0x3132);
            await Assert.That(actual.BaseSequence).IsEqualTo(0x41424344);
            await Assert.That(actual.Records.Count).IsEqualTo(2);
            await Assert.That(segmentedConsumed).IsEqualTo(bytes.Length);
        }

        await Assert.That(expected.BaseOffset).IsEqualTo(0x0102030405060708);
        await Assert.That(expected.Attributes).IsEqualTo(RecordBatchAttributes.IsTransactional);
    }

    [Test]
    public async Task BatchHeader_UnsupportedMagic_ThrowsOnContiguousAndSegmentedReaders()
    {
        byte[] bytes = WriteBatch(new RecordBatch
        {
            Records = [new Record { OffsetDelta = 0, Value = "a"u8.ToArray() }]
        });
        bytes[RecordBatch.BatchBodyOffset + sizeof(int)] = 1;

        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(bytes);
            RecordBatch.Read(ref reader);
        }).Throws<NotSupportedException>();

        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(bytes, 7));
            RecordBatch.Read(ref reader);
        }).Throws<NotSupportedException>();
    }

    [Test]
    [Arguments(16383)]
    [Arguments(16384)]
    [Arguments(2097151)]
    [Arguments(2097152)]
    [Arguments(268435455)]
    [Arguments(268435456)]
    public async Task UnsignedVarInt_ThreeByteBoundaries_DecodeOnEveryReader(int value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteUnsignedVarInt(value);
        writer.WriteUnsignedVarInt(value);
        byte[] bytes = buffer.WrittenSpan.ToArray();

        // The second varint ends at the end of the buffer, so it decodes without trailing bytes.
        int[] expected = [value, value];
        await Assert.That(ReadTwoUnsignedVarInts(new KafkaProtocolReader(bytes))).IsEquivalentTo(expected);
        await Assert.That(ReadTwoUnsignedVarInts(new KafkaProtocolReader(bytes.AsSpan()))).IsEquivalentTo(expected);

        for (int splitAt = 1; splitAt < bytes.Length; splitAt++)
        {
            int[] actual = ReadTwoUnsignedVarInts(
                new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(bytes, splitAt)));
            await Assert.That(actual).IsEquivalentTo(expected).Because($"split at {splitAt}");
        }
    }

    [Test]
    public async Task VarInt_ThirdByteMissing_ThrowsInsufficientData()
    {
        byte[] bytes = [0x80, 0x80];

        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(bytes);
            reader.ReadVarInt();
        }).Throws<InsufficientDataException>();
    }

    [Test]
    public async Task BoundedMemorySlice_KeepsExceptionPrecedence()
    {
        byte[] bytes = [1, 2, 3, 4];

        // Past the limit: insufficient data, even when it is also past the end of the buffer.
        await Assert.That(() => ReadSlice(bytes, count: 3, limit: 2)).Throws<InsufficientDataException>();
        await Assert.That(() => ReadSlice(bytes, count: 8, limit: 2)).Throws<InsufficientDataException>();

        // Within the limit but past the buffer, or negative: malformed.
        await Assert.That(() => ReadSlice(bytes, count: 8, limit: 16)).Throws<MalformedProtocolDataException>();
        await Assert.That(() => ReadSlice(bytes, count: -2, limit: 16)).Throws<MalformedProtocolDataException>();

        await Assert.That(ReadSlice(bytes, count: 0, limit: 0).IsEmpty).IsTrue();
        await Assert.That(ReadSlice(bytes, count: 4, limit: 4).ToArray()).IsEquivalentTo(bytes);
    }

    [Test]
    public async Task BoundedInternedString_MatchesBoundedSliceOnEveryReader()
    {
        var cache = new Utf8StringInternCache(maxCachedEntries: 16, maxCachedBytes: 64);
        byte[] bytes = "trace-id"u8.ToArray();

        await Assert.That(ReadInterned(new KafkaProtocolReader(bytes), cache, bytes.Length, bytes.Length))
            .IsEqualTo("trace-id");
        await Assert.That(ReadInterned(new KafkaProtocolReader(bytes.AsSpan()), cache, 5, 5)).IsEqualTo("trace");
        await Assert.That(ReadInterned(
                new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(bytes, 3)),
                cache,
                bytes.Length,
                bytes.Length))
            .IsEqualTo("trace-id");
        await Assert.That(ReadInterned(new KafkaProtocolReader(bytes), cache, 0, 0)).IsEqualTo(string.Empty);

        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(bytes.AsSpan());
            reader.ReadInternedString(cache, 4, 2);
        }).Throws<InsufficientDataException>();
        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(bytes.AsSpan());
            reader.ReadInternedString(cache, 20, 40);
        }).Throws<MalformedProtocolDataException>();
        await Assert.That(() =>
        {
            var reader = new KafkaProtocolReader(bytes);
            reader.ReadInternedString(cache, -1, 40);
        }).Throws<MalformedProtocolDataException>();
    }

    [Test]
    public async Task LazyRecordList_Dispose_ReturnsHeaderArraysAfterHeaderlessRecords()
    {
        byte[] bytes = EncodeRecords(
            new Record { OffsetDelta = 0, Value = "plain"u8.ToArray() },
            RecordWithHeader(offsetDelta: 1));
        var lazyList = LazyRecordList.Create(bytes, count: 2);
        Record[] parsed = lazyList.ToArray();

        await Assert.That(parsed[0].Headers).IsNull();
        Header[] headers = parsed[1].Headers!;
        await Assert.That(headers[0].Key).IsEqualTo("h");

        lazyList.Dispose();

        // Returned with clearArray: true, so the parsed record's array no longer holds the header.
        await Assert.That(headers[0].Key).IsNull();
    }

    [Test]
    public async Task LazyRecordList_InteriorCorruption_StillReturnsParsedHeaderArrays()
    {
        var second = new Record { OffsetDelta = 1, Value = "second"u8.ToArray() };
        byte[] bytes = EncodeRecords(RecordWithHeader(offsetDelta: 0), second, second);
        int secondRecordStart = EncodeRecords(RecordWithHeader(offsetDelta: 0)).Length;
        bytes.AsSpan(secondRecordStart, 6).Fill(0x80);
        var lazyList = LazyRecordList.Create(bytes, count: 3);

        Header[] headers = lazyList[0].Headers!;
        await Assert.That(() => lazyList.ToArray()).Throws<MalformedProtocolDataException>();
        await Assert.That(headers[0].Key).IsEqualTo("h");

        lazyList.Dispose();

        await Assert.That(headers[0].Key).IsNull();
    }

    [Test]
    public async Task LazyRecordList_CorruptionInSameParseCall_StillReturnsParsedHeaderArrays()
    {
        var second = new Record { OffsetDelta = 1, Value = "second"u8.ToArray() };
        byte[] bytes = EncodeRecords(RecordWithHeader(offsetDelta: 0), second, second);
        int secondRecordStart = EncodeRecords(RecordWithHeader(offsetDelta: 0)).Length;
        bytes.AsSpan(secondRecordStart, 6).Fill(0x80);
        var lazyList = LazyRecordList.Create(bytes, count: 3);

        // One call parses the header-bearing record and then hits the corruption, so only
        // the progress committed in the parse loop's finally lets disposal see that record.
        await Assert.That(() => lazyList.EnsureAllParsed()).Throws<MalformedProtocolDataException>();
        Header[] headers = lazyList.GetParsedArray()![0].Headers!;
        await Assert.That(headers[0].Key).IsEqualTo("h");

        lazyList.Dispose();

        await Assert.That(headers[0].Key).IsNull();
    }

    [Test]
    public async Task RecordBatch_CorruptionInSameParseCall_StillReturnsParsedHeaderArrays()
    {
        var second = new Record { OffsetDelta = 1, Value = "second"u8.ToArray() };
        byte[] bytes = WriteBatch(new RecordBatch
        {
            LastOffsetDelta = 2,
            Records = [RecordWithHeader(offsetDelta: 0), second, second]
        });
        int secondRecordStart = RecordBatch.TotalBatchHeaderSize + EncodeRecords(RecordWithHeader(offsetDelta: 0)).Length;
        bytes.AsSpan(secondRecordStart, 6).Fill(0x80);
        var reader = new KafkaProtocolReader(bytes);
        var batch = RecordBatch.Read(ref reader, codecs: null, availableBytes: int.MaxValue, checkCrcs: false);

        // Read the slot directly rather than through the indexer, which would re-parse the
        // record if the failed call had not committed its progress.
        await Assert.That(() => batch.EnsureAllRecordsParsed()).Throws<MalformedProtocolDataException>();
        Header[] headers = batch.GetParsedRecordsArray()![batch.GetParsedRecordsOffset()].Headers!;
        await Assert.That(headers[0].Key).IsEqualTo("h");

        batch.Dispose();

        await Assert.That(headers[0].Key).IsNull();
    }

    [Test]
    public async Task RecordBatch_Dispose_ReturnsHeaderArraysAfterHeaderlessRecords()
    {
        byte[] bytes = WriteBatch(new RecordBatch
        {
            LastOffsetDelta = 1,
            Records =
            [
                new Record { OffsetDelta = 0, Value = "plain"u8.ToArray() },
                RecordWithHeader(offsetDelta: 1)
            ]
        });
        var reader = new KafkaProtocolReader(bytes);
        var batch = RecordBatch.Read(ref reader);

        await Assert.That(batch.Records[0].Headers).IsNull();
        Header[] headers = batch.Records[1].Headers!;
        await Assert.That(headers[0].Key).IsEqualTo("h");

        batch.Dispose();

        await Assert.That(headers[0].Key).IsNull();
    }

    [Test]
    public async Task RecordBatch_InteriorCorruption_StillReturnsParsedHeaderArrays()
    {
        var second = new Record { OffsetDelta = 1, Value = "second"u8.ToArray() };
        byte[] bytes = WriteBatch(new RecordBatch
        {
            LastOffsetDelta = 2,
            Records = [RecordWithHeader(offsetDelta: 0), second, second]
        });
        int secondRecordStart = RecordBatch.TotalBatchHeaderSize + EncodeRecords(RecordWithHeader(offsetDelta: 0)).Length;
        bytes.AsSpan(secondRecordStart, 6).Fill(0x80);
        var reader = new KafkaProtocolReader(bytes);
        var batch = RecordBatch.Read(ref reader, codecs: null, availableBytes: int.MaxValue, checkCrcs: false);

        Header[] headers = batch.Records[0].Headers!;
        await Assert.That(() => batch.Records[1]).Throws<MalformedProtocolDataException>();
        await Assert.That(headers[0].Key).IsEqualTo("h");

        batch.Dispose();

        await Assert.That(headers[0].Key).IsNull();
    }

    private static RecordBatch ReadBatch(KafkaProtocolReader reader, out long consumed)
    {
        var batch = RecordBatch.Read(ref reader);
        consumed = reader.Consumed;
        return batch;
    }

    private static int[] ReadTwoUnsignedVarInts(KafkaProtocolReader reader)
    {
        int first = reader.ReadUnsignedVarInt();
        int second = reader.ReadUnsignedVarInt();
        if (!reader.End)
        {
            throw new InvalidOperationException("Trailing bytes after two varints.");
        }

        return [first, second];
    }

    private static string ReadInterned(KafkaProtocolReader reader, Utf8StringInternCache cache, int length, long limit)
    {
        string result = reader.ReadInternedString(cache, length, limit);
        if (reader.Consumed != length)
        {
            throw new InvalidOperationException("The reader did not advance past the string.");
        }

        return result;
    }

    private static ReadOnlyMemory<byte> ReadSlice(byte[] bytes, int count, long limit)
    {
        var reader = new KafkaProtocolReader(bytes);
        return reader.ReadMemorySlice(count, limit);
    }

    private static Record RecordWithHeader(int offsetDelta)
    {
        Header[] headers = [new Header("h", "v"u8.ToArray())];
        return new Record
        {
            OffsetDelta = offsetDelta,
            Value = "with-header"u8.ToArray(),
            Headers = headers,
            HeaderCount = headers.Length
        };
    }

    private static byte[] EncodeRecords(params Record[] records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        foreach (Record record in records)
        {
            record.Write(ref writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteBatch(RecordBatch batch)
    {
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        return buffer.WrittenSpan.ToArray();
    }
}
