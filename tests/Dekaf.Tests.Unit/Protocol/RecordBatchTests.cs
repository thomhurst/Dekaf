using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Tests for Kafka RecordBatch v2 format encoding/decoding.
/// Reference: https://kafka.apache.org/documentation/#recordbatch
/// </summary>
public class RecordBatchTests
{
    #region RecordBatch Structure Tests

    [Test]
    // Asserts on the slab after it re-enters the shared static pool; a parallel renter would overwrite it.
    [NotInParallel]
    public async Task PendingFetchData_MultipleBatchesShareParsedRecordSlab()
    {
        Header[] headers = [new Header("route", "value"u8.ToArray())];
        RecordBatch first = ReadWrittenBatch(CreateTwoRecordBatch(headers));
        RecordBatch second = ReadWrittenBatch(new RecordBatch
        {
            BaseOffset = 2,
            BaseTimestamp = 1002,
            MaxTimestamp = 1002,
            Records = [new Record { OffsetDelta = 0, Value = "value-2"u8.ToArray(), Headers = headers, HeaderCount = 1 }]
        });
        // Disposed explicitly mid-test to observe the slab scrub. No using: Dispose is idempotent
        // only until the pooled instance is rented again, so a second scope-exit Dispose could
        // recycle another renter's live instance (#3661).
        var pending = PendingFetchData.Create("topic", 0, [first, second]);

        await Assert.That(first.GetParsedRecordsArray()).IsNull();
        await Assert.That(second.GetParsedRecordsArray()).IsNull();

        pending.EagerParseAll();

        Record[]? slab = first.GetParsedRecordsArray();
        await Assert.That(slab).IsNotNull();
        await Assert.That(second.GetParsedRecordsArray()).IsSameReferenceAs(slab);
        await Assert.That(first.GetParsedRecordsOffset()).IsEqualTo(0);
        await Assert.That(second.GetParsedRecordsOffset()).IsEqualTo(2);
        await Assert.That(slab![0].Value.ToArray()).IsEquivalentTo("value-0"u8.ToArray());
        await Assert.That(slab[2].Value.ToArray()).IsEquivalentTo("value-2"u8.ToArray());
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(slab[i].Headers).IsNotNull();
        }

        await Assert.That(pending.MoveNext()).IsTrue();
        await Assert.That(pending.CurrentRecord.Value.ToArray()).IsEquivalentTo("value-0"u8.ToArray());
        await Assert.That(pending.MoveNext()).IsTrue();
        await Assert.That(pending.CurrentRecord.Value.ToArray()).IsEquivalentTo("value-1"u8.ToArray());
        await Assert.That(pending.MoveNext()).IsTrue();
        await Assert.That(pending.CurrentRecord.Value.ToArray()).IsEquivalentTo("value-2"u8.ToArray());

        first.Dispose();

        // Disposing one batch does not touch its neighbour's slice.
        await Assert.That(slab[2].Value.ToArray()).IsEquivalentTo("value-2"u8.ToArray());

        pending.Dispose();

        // Records hold pooled header arrays and frame slices; the owner scrubs the whole used
        // range once when the slab returns to its pool, so none of them ride back in.
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(slab[i]).IsEqualTo(default(Record));
        }
    }

    [Test]
    public async Task PendingFetchData_LogAppendTimeBatchGivesEveryRecordMaxTimestamp()
    {
        // KIP-32: the broker stamps a LogAppendTime batch's max timestamp with the append time and
        // leaves the producer's base timestamp and deltas in place; every record takes the max (#4209).
        RecordBatch logAppend = ReadWrittenBatch(new RecordBatch
        {
            BaseOffset = 0,
            Attributes = RecordBatchAttributes.TimestampTypeLogAppendTime,
            BaseTimestamp = 1000,
            MaxTimestamp = 1_795_880_559_800,
            Records =
            [
                new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "a"u8.ToArray() },
                new Record { OffsetDelta = 1, TimestampDelta = 5, Value = "b"u8.ToArray() }
            ]
        });
        RecordBatch createTime = ReadWrittenBatch(new RecordBatch
        {
            BaseOffset = 2,
            BaseTimestamp = 2000,
            MaxTimestamp = 2007,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 7, Value = "c"u8.ToArray() }]
        });
        using var pending = PendingFetchData.Create("topic", 0, [logAppend, createTime]);

        await Assert.That(logAppend.GetRecordTimestamp(5)).IsEqualTo(1_795_880_559_800L);
        await Assert.That(createTime.GetRecordTimestamp(7)).IsEqualTo(2007L);

        long[] expectedTimestamps = [1_795_880_559_800L, 1_795_880_559_800L, 2007L];
        TimestampType[] expectedTypes = [TimestampType.LogAppendTime, TimestampType.LogAppendTime, TimestampType.CreateTime];
        for (int i = 0; i < expectedTimestamps.Length; i++)
        {
            await Assert.That(pending.MoveNext()).IsTrue();
            await Assert.That(pending.GetRecordTimestamp(pending.CurrentRecord.TimestampDelta)).IsEqualTo(expectedTimestamps[i]);
            await Assert.That(pending.CurrentTimestampType).IsEqualTo(expectedTypes[i]);
        }
    }

    [Test]
    public async Task PendingFetchData_TruncatedBatchDoesNotOverwriteNextSlabSlice()
    {
        RecordBatch truncated = ReadWrittenBatchWithDeclaredRecordCount(new RecordBatch
        {
            Records = [new Record { Value = "first"u8.ToArray() }]
        }, declaredRecordCount: 3);
        RecordBatch next = ReadWrittenBatch(new RecordBatch
        {
            BaseOffset = 3,
            Records = [new Record { Value = "next"u8.ToArray() }]
        });
        using var pending = PendingFetchData.Create("topic", 0, [truncated, next]);

        // A complete frame with fewer records than declared is corruption (#4027).
        await AssertEagerParseRejectsCorruption(pending, "topic-0");

        // Parsing the batches directly still honours each batch's own slab slice.
        next.EnsureAllRecordsParsed();
        Record[]? slab = truncated.GetParsedRecordsArray();
        await Assert.That(truncated.HasTruncatedRecordTail).IsTrue();
        await Assert.That(truncated.Records.Count).IsEqualTo(1);
        await Assert.That(next.GetParsedRecordsArray()).IsSameReferenceAs(slab);
        await Assert.That(next.GetParsedRecordsOffset()).IsEqualTo(3);
        await Assert.That(slab![0].Value.ToArray()).IsEquivalentTo("first"u8.ToArray());
        await Assert.That(slab[1]).IsEqualTo(default(Record));
        await Assert.That(slab[2]).IsEqualTo(default(Record));
        await Assert.That(slab[3].Value.ToArray()).IsEquivalentTo("next"u8.ToArray());
    }

    [Test]
    public async Task PendingFetchData_DeclaredRecordCountIsBoundedByAvailableBytes()
    {
        RecordBatch batch = ReadWrittenBatchWithDeclaredRecordCount(new RecordBatch
        {
            Records = [new Record { Value = "first"u8.ToArray() }]
        }, declaredRecordCount: int.MaxValue);
        using var pending = PendingFetchData.Create("topic", 0, [batch]);

        // Bound the reservation before parsing an untrusted count. This frame
        // contains fewer than two minimum-size records, regardless of its header.
        await Assert.That(pending.GetMaximumRecordCount(int.MaxValue)).IsEqualTo(1);
        await AssertEagerParseRejectsCorruption(pending, "topic-0");
        await Assert.That(batch.Records.Count).IsEqualTo(1);
        await Assert.That(batch.Records[0].Value.ToArray()).IsEquivalentTo("first"u8.ToArray());
    }

    [Test]
    public async Task PendingFetchData_MixedBatchKindsFallBackToOwnedParsedArray()
    {
        RecordBatch lazy = ReadWrittenBatch(CreateTwoRecordBatch());
        var assigned = new RecordBatch
        {
            Records = [new Record { Value = "assigned"u8.ToArray() }]
        };
        using var pending = PendingFetchData.Create("topic", 0, [lazy, assigned]);

        pending.EagerParseAll();

        await Assert.That(lazy.GetParsedRecordsArray()).IsNotNull();
        await Assert.That(lazy.GetParsedRecordsOffset()).IsEqualTo(0);
        await Assert.That(assigned.GetParsedRecordsArray()).IsNull();
        await Assert.That(pending.GetMaximumRecordCount(int.MaxValue)).IsEqualTo(3);
        await Assert.That(assigned.Records[0].Value.ToArray()).IsEquivalentTo("assigned"u8.ToArray());
    }

    [Test]
    public async Task PendingFetchData_InteriorRecordCorruption_ThrowsConsumeException()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
            new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() },
            new Record { OffsetDelta = 2, Value = "value-2"u8.ToArray() }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstRecordBuffer = new ArrayBufferWriter<byte>();
        var firstRecordWriter = new KafkaProtocolWriter(firstRecordBuffer);
        records[0].Write(ref firstRecordWriter);

        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes.AsSpan(RecordBatch.TotalBatchHeaderSize + firstRecordBuffer.WrittenCount, 6).Fill(0x80);
        RecordBatch corrupt = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [corrupt]);

        ConsumeException? exception = null;
        try
        {
            pending.EagerParseAll();
        }
        catch (ConsumeException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).Contains("topic-7");
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsTypeOf<MalformedProtocolDataException>();
    }

    [Test]
    public async Task PendingFetchData_InteriorOversizedRecordLength_ThrowsConsumeException()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
            new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() },
            new Record { OffsetDelta = 2, Value = "value-2"u8.ToArray() }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstRecordBuffer = new ArrayBufferWriter<byte>();
        var firstRecordWriter = new KafkaProtocolWriter(firstRecordBuffer);
        records[0].Write(ref firstRecordWriter);

        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes[RecordBatch.TotalBatchHeaderSize + firstRecordBuffer.WrittenCount] = 0x7E;
        RecordBatch corrupt = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [corrupt]);

        ConsumeException? exception = null;
        try
        {
            pending.EagerParseAll();
        }
        catch (ConsumeException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsTypeOf<MalformedProtocolDataException>();
    }

    [Test]
    public async Task PendingFetchData_InteriorValueLengthCannotConsumeFollowingRecord()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = new byte[] { 0x01 } },
            new Record { OffsetDelta = 1, Value = new byte[] { 0x02 } },
            new Record { OffsetDelta = 2, Value = new byte[] { 0x03 } }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstRecordBuffer = new ArrayBufferWriter<byte>();
        var firstRecordWriter = new KafkaProtocolWriter(firstRecordBuffer);
        records[0].Write(ref firstRecordWriter);

        byte[] bytes = buffer.WrittenSpan.ToArray();
        // One-byte length, attributes, timestamp delta, offset delta, then key length.
        int secondValueLengthOffset = RecordBatch.TotalBatchHeaderSize + firstRecordBuffer.WrittenCount + 5;
        bytes[secondValueLengthOffset] = 0x0E; // Zig-zag encoded length 7.
        RecordBatch corrupt = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [corrupt]);

        ConsumeException? exception = null;
        try
        {
            pending.EagerParseAll();
        }
        catch (ConsumeException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsTypeOf<MalformedProtocolDataException>();
    }

    [Test]
    public async Task PendingFetchData_TruncatedPayloadEndingInRecordLikeBytes_ThrowsConsumeException()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = new byte[] { 0x01 } },
            new Record { OffsetDelta = 1, Value = new byte[] { 0x02 } },
            new Record { OffsetDelta = 2, Value = new byte[] { 0x03 } }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstRecordBuffer = new ArrayBufferWriter<byte>();
        var firstRecordWriter = new KafkaProtocolWriter(firstRecordBuffer);
        records[0].Write(ref firstRecordWriter);

        byte[] bytes = buffer.WrittenSpan.ToArray();
        int secondRecordOffset = RecordBatch.TotalBatchHeaderSize + firstRecordBuffer.WrittenCount;
        // The oversized lengths make every remaining byte part of the truncated second
        // record. Its payload ends with bytes that also encode a complete third record.
        bytes[secondRecordOffset] = 0x7E;
        bytes[secondRecordOffset + 5] = 0x7E;
        RecordBatch corrupt = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [corrupt]);

        await AssertEagerParseRejectsCorruption(pending, "topic-7");

        // The batch itself keeps the parseable prefix and reports the shortfall.
        await Assert.That(corrupt.HasTruncatedRecordTail).IsTrue();
        await Assert.That(corrupt.Records.Count).IsEqualTo(1);
    }

    [Test]
    public async Task PendingFetchData_LongTruncatedTail_ThrowsConsumeException()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
            new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() },
            new Record { OffsetDelta = 2, Value = new byte[100] }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstTwoBuffer = new ArrayBufferWriter<byte>();
        var firstTwoWriter = new KafkaProtocolWriter(firstTwoBuffer);
        records[0].Write(ref firstTwoWriter);
        records[1].Write(ref firstTwoWriter);

        int truncatedLength = RecordBatch.TotalBatchHeaderSize + firstTwoBuffer.WrittenCount + 40;
        byte[] bytes = buffer.WrittenSpan[..truncatedLength].ToArray();
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(sizeof(long)),
            bytes.Length - sizeof(long) - sizeof(int));
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(RecordBatch.TotalBatchHeaderSize - sizeof(int)),
            5);
        RecordBatch truncated = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [truncated]);

        await AssertEagerParseRejectsCorruption(pending, "topic-7");

        // The batch itself keeps the parseable prefix and reports the shortfall.
        await Assert.That(truncated.HasTruncatedRecordTail).IsTrue();
        await Assert.That(truncated.Records.Count).IsEqualTo(2);
    }

    [Test]
    public async Task PendingFetchData_ShortMalformedTail_ThrowsConsumeException()
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
            new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() },
            new Record { OffsetDelta = 2, Value = "value-2"u8.ToArray() }
        };
        using var original = new RecordBatch { Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstTwoBuffer = new ArrayBufferWriter<byte>();
        var firstTwoWriter = new KafkaProtocolWriter(firstTwoBuffer);
        records[0].Write(ref firstTwoWriter);
        records[1].Write(ref firstTwoWriter);

        int malformedOffset = RecordBatch.TotalBatchHeaderSize + firstTwoBuffer.WrittenCount;
        byte[] bytes = buffer.WrittenSpan[..(malformedOffset + 6)].ToArray();
        bytes.AsSpan(malformedOffset, 5).Fill(0x80);
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(sizeof(long)),
            bytes.Length - sizeof(long) - sizeof(int));
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(RecordBatch.TotalBatchHeaderSize - sizeof(int)),
            5);
        RecordBatch truncated = ReadBatch(bytes, checkCrcs: false);
        using var pending = PendingFetchData.Create("topic", 7, [truncated]);

        await AssertEagerParseRejectsCorruption(pending, "topic-7");

        // The batch itself keeps the parseable prefix and reports the shortfall.
        await Assert.That(truncated.HasTruncatedRecordTail).IsTrue();
        await Assert.That(truncated.Records.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingFetchData_FinalRecordCorruption_ThrowsConsumeException(bool checkCrcs)
    {
        RecordBatch corrupt = ReadBatchWithMalformedFinalRecord(checkCrcs);
        using var pending = PendingFetchData.Create("topic", 7, [corrupt]);

        ConsumeException exception = await AssertEagerParseRejectsCorruption(pending, "topic-7");

        // The malformed record itself surfaces, not a truncation diagnostic.
        await Assert.That(exception.InnerException!.Message).DoesNotContain("declares more");
        await Assert.That(corrupt.HasTruncatedRecordTail).IsFalse();
    }

    [Test]
    public async Task LazyRecords_FinalRecordCorruption_ThrowsMalformedProtocolData()
    {
        using RecordBatch corrupt = ReadBatchWithMalformedFinalRecord(checkCrcs: false);

        var yielded = new List<long>();
        MalformedProtocolDataException? exception = null;
        try
        {
            foreach (Record record in corrupt.Records)
            {
                yielded.Add(record.OffsetDelta);
            }
        }
        catch (MalformedProtocolDataException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(yielded).IsEquivalentTo(new long[] { 0, 1 });
    }

    // Three records at offsets 0..2 whose final record starts with a malformed varint. With
    // checkCrcs the CRC is recomputed, modelling structurally invalid data with a valid checksum.
    internal static RecordBatch ReadBatchWithMalformedFinalRecord(bool checkCrcs)
    {
        Record[] records = new[]
        {
            new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
            new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() },
            new Record { OffsetDelta = 2, Value = "value-2"u8.ToArray() }
        };
        using var original = new RecordBatch { LastOffsetDelta = 2, Records = records };
        var buffer = new ArrayBufferWriter<byte>();
        original.Write(buffer);

        var firstTwoBuffer = new ArrayBufferWriter<byte>();
        var firstTwoWriter = new KafkaProtocolWriter(firstTwoBuffer);
        records[0].Write(ref firstTwoWriter);
        records[1].Write(ref firstTwoWriter);

        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes.AsSpan(RecordBatch.TotalBatchHeaderSize + firstTwoBuffer.WrittenCount, 6).Fill(0x80);
        if (checkCrcs)
        {
            // CRC-32C covers everything after the CRC field (attributes onward).
            const int CrcOffset = 17;
            BinaryPrimitives.WriteUInt32BigEndian(
                bytes.AsSpan(CrcOffset),
                Crc32C.Compute(bytes.AsSpan(CrcOffset + sizeof(uint))));
        }

        return ReadBatch(bytes, checkCrcs);
    }

    internal static async Task<ConsumeException> AssertEagerParseRejectsCorruption(
        PendingFetchData pending,
        string topicPartition)
    {
        ConsumeException? exception = null;
        try
        {
            pending.EagerParseAll();
        }
        catch (ConsumeException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).Contains(topicPartition);
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsTypeOf<MalformedProtocolDataException>();
        return exception;
    }

    private static RecordBatch ReadWrittenBatch(RecordBatch batch)
    {
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        return RecordBatch.Read(ref reader);
    }

    private static RecordBatch ReadWrittenBatchWithDeclaredRecordCount(RecordBatch batch, int declaredRecordCount)
    {
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(RecordBatch.TotalBatchHeaderSize - sizeof(int)),
            declaredRecordCount);
        var reader = new KafkaProtocolReader(bytes);
        return RecordBatch.Read(ref reader);
    }

    [Test]
    public async Task RecordBatch_MagicByte_IsTwo()
    {
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            Records = []
        };

        await Assert.That(batch.Magic).IsEqualTo((byte)2);
    }

    [Test]
    public async Task RecordBatch_DefaultProducerIdAndEpoch()
    {
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            Records = []
        };

        await Assert.That(batch.ProducerId).IsEqualTo(-1L);
        await Assert.That(batch.ProducerEpoch).IsEqualTo((short)-1);
        await Assert.That(batch.BaseSequence).IsEqualTo(-1);
    }

    #endregion

    #region RecordBatch Write Tests

    [Test]
    public async Task RecordBatch_Write_CorrectStructure()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    IsKeyNull = true,
                    Value = "test"u8.ToArray()
                }
            ]
        };

        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        // Read and verify header fields (no awaits between reader operations)
        long baseOffset = reader.ReadInt64();
        int batchLength = reader.ReadInt32();
        int partitionLeaderEpoch = reader.ReadInt32();
        byte magic = reader.ReadUInt8();
        int crc = reader.ReadInt32();
        short attributes = reader.ReadInt16();
        int lastOffsetDelta = reader.ReadInt32();
        long baseTimestamp = reader.ReadInt64();
        long maxTimestamp = reader.ReadInt64();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        int baseSequence = reader.ReadInt32();
        int recordCount = reader.ReadInt32();

        await Assert.That(baseOffset).IsEqualTo(0L);
        await Assert.That(batchLength).IsGreaterThan(0);
        await Assert.That(partitionLeaderEpoch).IsEqualTo(-1);
        await Assert.That(magic).IsEqualTo((byte)2);
        await Assert.That(baseTimestamp).IsEqualTo(1000L);
        await Assert.That(producerId).IsEqualTo(-1L);
        await Assert.That(producerEpoch).IsEqualTo((short)-1);
        await Assert.That(baseSequence).IsEqualTo(-1);
        await Assert.That(recordCount).IsEqualTo(1);
    }

    #endregion

    #region RecordBatch RoundTrip Tests

    [Test]
    public async Task RecordBatch_RoundTrip_SingleRecord()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 42,
            PartitionLeaderEpoch = 1,
            BaseTimestamp = 1234567890000,
            MaxTimestamp = 1234567890000,
            ProducerId = 123,
            ProducerEpoch = 0,
            BaseSequence = 0,
            LastOffsetDelta = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray()
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        await Assert.That(parsedBatch.BaseOffset).IsEqualTo(42L);
        await Assert.That(parsedBatch.PartitionLeaderEpoch).IsEqualTo(1);
        await Assert.That(parsedBatch.Magic).IsEqualTo((byte)2);
        await Assert.That(parsedBatch.BaseTimestamp).IsEqualTo(1234567890000L);
        await Assert.That(parsedBatch.ProducerId).IsEqualTo(123L);
        await Assert.That(parsedBatch.ProducerEpoch).IsEqualTo((short)0);
        await Assert.That(parsedBatch.BaseSequence).IsEqualTo(0);
        await Assert.That(ReferenceEquals(parsedBatch.Records, parsedBatch)).IsTrue();
        await Assert.That(parsedBatch.Records.Count).IsEqualTo(1);

        Record record = parsedBatch.Records[0];
        await Assert.That(record.IsKeyNull).IsFalse();
        await Assert.That(record.Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(record.IsValueNull).IsFalse();
        await Assert.That(record.Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task RecordBatch_RoundTrip_MultipleRecords()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 100,
            PartitionLeaderEpoch = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1002,
            LastOffsetDelta = 2,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "k1"u8.ToArray(),
                    Value = "v1"u8.ToArray()
                },
                new Record
                {
                    OffsetDelta = 1,
                    TimestampDelta = 1,
                    Key = "k2"u8.ToArray(),
                    Value = "v2"u8.ToArray()
                },
                new Record
                {
                    OffsetDelta = 2,
                    TimestampDelta = 2,
                    Key = "k3"u8.ToArray(),
                    Value = "v3"u8.ToArray()
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        await Assert.That(parsedBatch.Records.Count).IsEqualTo(3);
        await Assert.That(parsedBatch.Records[0].Key.ToArray()).IsEquivalentTo("k1"u8.ToArray());
        await Assert.That(parsedBatch.Records[1].Key.ToArray()).IsEquivalentTo("k2"u8.ToArray());
        await Assert.That(parsedBatch.Records[2].Key.ToArray()).IsEquivalentTo("k3"u8.ToArray());
    }

    [Test]
    public async Task RecordBatch_RoundTrip_NullKey()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    IsKeyNull = true,
                    Value = "value"u8.ToArray()
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        await Assert.That(parsedBatch.Records[0].IsKeyNull).IsTrue();
        await Assert.That(parsedBatch.Records[0].IsValueNull).IsFalse();
        await Assert.That(parsedBatch.Records[0].Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task RecordBatch_RoundTrip_PreservesNullEmptyAndHeaderBoundaries()
    {
        const int HighHeaderCount = 1024;
        // Reuse one key so this count boundary does not fill the process-global header-key cache.
        const string RepeatedHeaderKey = "high";
        Header[] highHeaders = Enumerable.Range(0, HighHeaderCount)
            .Select(i => new Header(RepeatedHeaderKey, [(byte)(i % 251)]))
            .ToArray();
        var buffer = new ArrayBufferWriter<byte>();
        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 3,
            LastOffsetDelta = 3,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    IsKeyNull = true,
                    IsValueNull = true
                },
                new Record
                {
                    OffsetDelta = 1,
                    TimestampDelta = 1,
                    Headers = [new Header("single", Array.Empty<byte>())],
                    HeaderCount = 1
                },
                new Record
                {
                    OffsetDelta = 2,
                    TimestampDelta = 2,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers =
                    [
                        new Header("duplicate", (byte[]?)null),
                        new Header("duplicate", Array.Empty<byte>()),
                        new Header("duplicate", "present"u8.ToArray())
                    ],
                    HeaderCount = 3
                },
                new Record
                {
                    OffsetDelta = 3,
                    TimestampDelta = 3,
                    Key = "many"u8.ToArray(),
                    Value = "headers"u8.ToArray(),
                    Headers = highHeaders,
                    HeaderCount = HighHeaderCount
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        using var parsedBatch = RecordBatch.Read(ref reader);
        Record nullRecord = parsedBatch.Records[0];
        Record emptyRecord = parsedBatch.Records[1];
        Record duplicateHeaderRecord = parsedBatch.Records[2];
        Record highHeaderRecord = parsedBatch.Records[3];

        await Assert.That(nullRecord.IsKeyNull).IsTrue();
        await Assert.That(nullRecord.IsValueNull).IsTrue();
        await Assert.That(nullRecord.HeaderCount).IsEqualTo(0);

        await Assert.That(emptyRecord.IsKeyNull).IsFalse();
        await Assert.That(emptyRecord.Key.Length).IsEqualTo(0);
        await Assert.That(emptyRecord.IsValueNull).IsFalse();
        await Assert.That(emptyRecord.Value.Length).IsEqualTo(0);
        await Assert.That(emptyRecord.HeaderCount).IsEqualTo(1);
        await Assert.That(emptyRecord.Headers![0].IsValueNull).IsFalse();
        await Assert.That(emptyRecord.Headers[0].Value.Length).IsEqualTo(0);

        await Assert.That(duplicateHeaderRecord.HeaderCount).IsEqualTo(3);
        await Assert.That(duplicateHeaderRecord.Headers![0].Key).IsEqualTo("duplicate");
        await Assert.That(duplicateHeaderRecord.Headers[0].IsValueNull).IsTrue();
        await Assert.That(duplicateHeaderRecord.Headers[1].Key).IsEqualTo("duplicate");
        await Assert.That(duplicateHeaderRecord.Headers[1].IsValueNull).IsFalse();
        await Assert.That(duplicateHeaderRecord.Headers[1].Value.Length).IsEqualTo(0);
        await Assert.That(duplicateHeaderRecord.Headers[2].GetValueAsString()).IsEqualTo("present");

        await Assert.That(highHeaderRecord.HeaderCount).IsEqualTo(HighHeaderCount);
        Header[] roundTrippedHighHeaders = highHeaderRecord.Headers!;
        await Assert.That(roundTrippedHighHeaders
            .Take(highHeaderRecord.HeaderCount)
            .All(header => header.Key == RepeatedHeaderKey)).IsTrue();
        IEnumerable<byte> actualValues = roundTrippedHighHeaders
            .Take(highHeaderRecord.HeaderCount)
            .Select(header => header.Value.Span[0]);
        IEnumerable<byte> expectedValues = Enumerable.Range(0, HighHeaderCount).Select(i => (byte)(i % 251));
        await Assert.That(actualValues.SequenceEqual(expectedValues)).IsTrue();
    }

    #endregion

    #region Attributes Tests

    [Test]
    public async Task RecordBatchAttributes_CompressionBits()
    {
        // Compression is stored in bits 0-2
        int compressionNone = (int)RecordBatchAttributes.CompressionNone & 0x07;
        int compressionGzip = (int)RecordBatchAttributes.CompressionGzip & 0x07;
        int compressionSnappy = (int)RecordBatchAttributes.CompressionSnappy & 0x07;
        int compressionLz4 = (int)RecordBatchAttributes.CompressionLz4 & 0x07;
        int compressionZstd = (int)RecordBatchAttributes.CompressionZstd & 0x07;

        await Assert.That(compressionNone).IsEqualTo(0);
        await Assert.That(compressionGzip).IsEqualTo(1);
        await Assert.That(compressionSnappy).IsEqualTo(2);
        await Assert.That(compressionLz4).IsEqualTo(3);
        await Assert.That(compressionZstd).IsEqualTo(4);
    }

    [Test]
    public async Task RecordBatchAttributes_TimestampTypeBit()
    {
        // Timestamp type is bit 3
        int timestampType = (int)RecordBatchAttributes.TimestampTypeLogAppendTime;
        await Assert.That(timestampType).IsEqualTo(0x08);
    }

    [Test]
    public async Task RecordBatchAttributes_TransactionalBit()
    {
        // Transactional is bit 4
        int transactional = (int)RecordBatchAttributes.IsTransactional;
        await Assert.That(transactional).IsEqualTo(0x10);
    }

    #endregion

    #region Zero-Copy Memory Management Tests

    [Test]
    public async Task RecordBatch_Dispose_DisposesRecordList()
    {
        // Observe ownership through a non-pooled spy. Accessing the batch after Dispose
        // races with legitimate pool reuse and cannot reliably prove disposal.
        var records = new TrackingRecordList
        {
            new() { OffsetDelta = 0, TimestampDelta = 0, Value = "value"u8.ToArray() }
        };
        var batch = new RecordBatch { Records = records };

        batch.Dispose();

        await Assert.That(records.WasDisposed).IsTrue();
    }

    private sealed class TrackingRecordList : List<Record>, IDisposable
    {
        public bool WasDisposed
        {
            get; private set;
        }

        public void Dispose()
        {
            WasDisposed = true;
        }
    }

    [Test]
    [NotInParallel]
    public async Task RecordBatch_Records_AfterDispose_ThrowsObjectDisposedException()
    {
        // Dispose returns the batch to a shared pool. Suite-wide isolation prevents
        // another test from re-renting it before the disposed-state assertion.
        var batch = new RecordBatch { Records = [] };

        batch.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
        {
            _ = batch.Records;
            return Task.CompletedTask;
        });
    }

    [Test]
    [NotInParallel]
    public async Task RecordBatch_DisposedDuringEnumeration_ThrowsOnNextRecord()
    {
        using RecordBatch originalBatch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        originalBatch.Write(buffer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        using var parsedBatch = RecordBatch.Read(ref reader);
        using IEnumerator<Record> enumerator = parsedBatch.Records.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        parsedBatch.Dispose();

        await Assert.That(() => enumerator.MoveNext()).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task RecordBatch_Dispose_IsIdempotent()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, IsKeyNull = true, Value = "v"u8.ToArray() }]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        // Multiple disposes should not throw
        parsedBatch.Dispose();
        parsedBatch.Dispose();
        parsedBatch.Dispose();

        // If we get here without exception, the test passed
        await Task.CompletedTask;
    }

    [Test]
    public async Task RecordBatch_WithPooledMemoryContext_MarksMemoryAsUsed()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, IsKeyNull = true, Value = "test"u8.ToArray() }]
        };

        originalBatch.Write(buffer);

        // Create a mock pooled memory
        var mockMemory = new MockPooledMemory(buffer.WrittenMemory.ToArray());

        // Set up the parsing context
        ResponseParsingContext.SetPooledMemory(mockMemory);
        try
        {
            var reader = new KafkaProtocolReader(buffer.WrittenMemory);
            var parsedBatch = RecordBatch.Read(ref reader);

            // Memory should be marked as used (not taken - ownership transferred later)
            await Assert.That(ResponseParsingContext.WasMemoryUsed).IsTrue();

            // Taking the memory should return it
            IPooledMemory? takenMemory = ResponseParsingContext.TakePooledMemory();
            await Assert.That(takenMemory).IsEqualTo(mockMemory);

            // Disposing the taken memory disposes the mock
            takenMemory!.Dispose();
            await Assert.That(mockMemory.IsDisposed).IsTrue();

            // Disposing the batch should not throw (it no longer owns the memory)
            parsedBatch.Dispose();
        }
        finally
        {
            ResponseParsingContext.Reset();
        }
    }

    [Test]
    public async Task RecordBatch_WithoutPooledMemoryContext_CopiesData()
    {
        // Ensure no stale thread-local state from a prior test on the same thread
        ResponseParsingContext.Reset();

        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, IsKeyNull = true, Value = "test"u8.ToArray() }]
        };

        originalBatch.Write(buffer);

        // Parse without any context - should copy data
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        // Access records to trigger lazy parsing
        Record record = parsedBatch.Records[0];
        await Assert.That(record.Value.ToArray()).IsEquivalentTo("test"u8.ToArray());

        // Dispose should not throw even without memory owner
        parsedBatch.Dispose();

        // If we get here without exception, the test passed
        await Task.CompletedTask;
    }

    [Test]
    public async Task ResponseParsingContext_TakePooledMemory_RequiresMemoryUsed()
    {
        var mockMemory = new MockPooledMemory(new byte[100]);

        ResponseParsingContext.SetPooledMemory(mockMemory);
        try
        {
            // Without marking as used, take should return null
            IPooledMemory? taken1 = ResponseParsingContext.TakePooledMemory();
            await Assert.That(taken1).IsNull();

            // Mark as used
            ResponseParsingContext.MarkMemoryUsed();
            await Assert.That(ResponseParsingContext.WasMemoryUsed).IsTrue();

            // Now take should succeed
            IPooledMemory? taken2 = ResponseParsingContext.TakePooledMemory();
            await Assert.That(taken2).IsNotNull();
        }
        finally
        {
            ResponseParsingContext.Reset();
        }
    }

    [Test]
    public async Task ResponseParsingContext_Reset_ClearsState()
    {
        var mockMemory = new MockPooledMemory(new byte[100]);

        ResponseParsingContext.SetPooledMemory(mockMemory);
        ResponseParsingContext.MarkMemoryUsed();
        await Assert.That(ResponseParsingContext.WasMemoryUsed).IsTrue();

        ResponseParsingContext.Reset();

        await Assert.That(ResponseParsingContext.WasMemoryUsed).IsFalse();
        await Assert.That(ResponseParsingContext.HasPooledMemory).IsFalse();
    }

    /// <summary>
    /// Mock implementation of IPooledMemory for testing.
    /// </summary>
    private sealed class MockPooledMemory : IPooledMemory
    {
        private readonly byte[] _data;

        public MockPooledMemory(byte[] data)
        {
            _data = data;
        }

        public ReadOnlyMemory<byte> Memory => _data;
        public bool IsDisposed
        {
            get; private set;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    #endregion

    #region PreCompress Tests

    [Test]
    public async Task PreCompress_ThenWithProducerState_TransfersDataToNewBatch()
    {
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            ProducerId = 1,
            ProducerEpoch = 0,
            BaseSequence = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray()
                }
            ]
        };

        // Pre-compress with Gzip (built-in codec)
        batch.PreCompress(CompressionType.Gzip, null);

        await Assert.That(batch.PreCompressedRecords).IsNotNull();
        await Assert.That(batch.PreCompressedLength).IsGreaterThan(0);
        await Assert.That(batch.PreCompressedType).IsEqualTo(CompressionType.Gzip);
        uint batchCrc = batch.PreCompressedRecordsCrc;
        await Assert.That(batchCrc)
            .IsEqualTo(Crc32C.Compute(batch.PreCompressedRecords!.AsSpan(0, batch.PreCompressedLength)));

        // Transfer to new batch via WithProducerState
        RecordBatch newBatch = batch.WithProducerState(42, 1, 10);

        // New batch should have the pre-compressed data
        await Assert.That(newBatch.PreCompressedRecords).IsNotNull();
        await Assert.That(newBatch.PreCompressedLength).IsGreaterThan(0);
        await Assert.That(newBatch.PreCompressedType).IsEqualTo(CompressionType.Gzip);
        await Assert.That(newBatch.PreCompressedRecordsCrc).IsEqualTo(batchCrc);
        await Assert.That(newBatch.ProducerId).IsEqualTo(42L);
        await Assert.That(newBatch.ProducerEpoch).IsEqualTo((short)1);
        await Assert.That(newBatch.BaseSequence).IsEqualTo(10);

        // Old batch should have cleared pre-compressed data
        await Assert.That(batch.PreCompressedRecords).IsNull();
        await Assert.That(batch.PreCompressedLength).IsEqualTo(0);
        await Assert.That(batch.PreCompressedType).IsEqualTo(CompressionType.None);
        await Assert.That(batch.PreCompressedRecordsCrc).IsEqualTo(0u);

        // Clean up
        newBatch.Dispose();
    }

    [Test]
    public async Task PreCompress_None_PreSerializesRecords()
    {
        using RecordBatch batch = CreateTwoRecordBatch();

        batch.PreCompress(CompressionType.None, null);

        await Assert.That(batch.PreCompressedRecords).IsNotNull();
        await Assert.That(batch.PreCompressedLength).IsGreaterThan(0);
        await Assert.That(batch.PreCompressedType).IsEqualTo(CompressionType.None);
        await Assert.That(batch.PreCompressedRecordsCrc)
            .IsEqualTo(Crc32C.Compute(batch.PreCompressedRecords!.AsSpan(0, batch.PreCompressedLength)));
    }

    [Test]
    public async Task PreCompress_None_WriteOutputMatchesInlineSerialization()
    {
        using RecordBatch inlineBatch = CreateTwoRecordBatch();
        var inlineBuffer = new ArrayBufferWriter<byte>();
        inlineBatch.Write(inlineBuffer);

        using RecordBatch preSerializedBatch = CreateTwoRecordBatch();
        preSerializedBatch.PreCompress(CompressionType.None, null);
        var preSerializedBuffer = new ArrayBufferWriter<byte>();
        preSerializedBatch.Write(preSerializedBuffer);

        await Assert.That(preSerializedBuffer.WrittenSpan.SequenceEqual(inlineBuffer.WrittenSpan)).IsTrue();
    }

    [Test]
    public async Task Write_WithPreCompressedRecords_WritesMatchingCrc()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        batch.PreCompress(CompressionType.Gzip, null);

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        (uint storedCrc, uint computedCrc) = ReadRecordBatchCrcs(buffer.WrittenSpan);
        await Assert.That(storedCrc).IsEqualTo(computedCrc);
    }

    [Test]
    public async Task Write_WithPreEncodedRecords_WritesMatchingCrc()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        batch.SetPreEncodedRecords(EncodeRecords(batch.Records));

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        (uint storedCrc, uint computedCrc) = ReadRecordBatchCrcs(buffer.WrittenSpan);
        await Assert.That(storedCrc).IsEqualTo(computedCrc);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Write_WithPreEncodedRecordsWithoutCrc_WritesSameBatchAsWithCrc(bool segmented)
    {
        using RecordBatch withCrc = CreateTwoRecordBatch();
        byte[] encoded = EncodeRecords(withCrc.Records);
        SetPreEncodedRecords(withCrc, encoded, segmented, computeCrc: true);
        using RecordBatch withoutCrc = CreateTwoRecordBatch();
        SetPreEncodedRecords(withoutCrc, encoded, segmented, computeCrc: false);

        var expected = new ArrayBufferWriter<byte>();
        withCrc.Write(expected);
        var actual = new ArrayBufferWriter<byte>();
        withoutCrc.Write(actual);

        (uint storedCrc, uint computedCrc) = ReadRecordBatchCrcs(actual.WrittenSpan);
        await Assert.That(storedCrc).IsEqualTo(computedCrc);
        await Assert.That(actual.WrittenSpan.SequenceEqual(expected.WrittenSpan)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TryWriteSegmentedHeader_WithPreEncodedRecordsWithoutCrc_WritesSameHeaderAsWithCrc(bool segmented)
    {
        using RecordBatch withCrc = CreateTwoRecordBatch();
        byte[] encoded = EncodeRecords(withCrc.Records);
        SetPreEncodedRecords(withCrc, encoded, segmented, computeCrc: true);
        using RecordBatch withoutCrc = CreateTwoRecordBatch();
        SetPreEncodedRecords(withoutCrc, encoded, segmented, computeCrc: false);

        var expected = new ArrayBufferWriter<byte>();
        bool expectedWritten = withCrc.TryWriteSegmentedHeader(expected, CompressionType.None, out _);
        var actual = new ArrayBufferWriter<byte>();
        bool actualWritten = withoutCrc.TryWriteSegmentedHeader(actual, CompressionType.None, out _);

        await Assert.That(expectedWritten).IsTrue();
        await Assert.That(actualWritten).IsTrue();
        await Assert.That(actual.WrittenSpan.SequenceEqual(expected.WrittenSpan)).IsTrue();
    }

    [Test]
    public async Task WithProducerState_PreEncodedRecordsWithoutCrc_WritesMatchingCrc()
    {
        using RecordBatch original = CreateTwoRecordBatch();
        SetPreEncodedRecords(original, EncodeRecords(original.Records), segmented: true, computeCrc: false);

        RecordBatch rewritten = original.WithProducerState(producerId: 7, producerEpoch: 1, baseSequence: 0);
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            rewritten.Write(buffer);

            (uint storedCrc, uint computedCrc) = ReadRecordBatchCrcs(buffer.WrittenSpan);
            await Assert.That(storedCrc).IsEqualTo(computedCrc);
        }
        finally
        {
            rewritten.ReturnToPool();
        }
    }

    private static void SetPreEncodedRecords(RecordBatch batch, byte[] encoded, bool segmented, bool computeCrc)
    {
        if (segmented)
        {
            batch.SetPreEncodedRecords(
                SequenceTestHelpers.CreateMultiSegmentSequence(encoded, encoded.Length / 2),
                computeCrc);
        }
        else
        {
            batch.SetPreEncodedRecords(encoded, computeCrc);
        }
    }

    [Test]
    public async Task PreCompress_None_RoundTripsThroughRead()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        batch.PreCompress(CompressionType.None, null);

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBatch = RecordBatch.Read(ref reader);

        await Assert.That(readBatch.Records.Count).IsEqualTo(2);
        await Assert.That(readBatch.Records[0].Key.ToArray()).IsEquivalentTo("key-0"u8.ToArray());
        await Assert.That(readBatch.Records[0].Value.ToArray()).IsEquivalentTo("value-0"u8.ToArray());
        await Assert.That(readBatch.Records[1].Key.ToArray()).IsEquivalentTo("key-1"u8.ToArray());
        await Assert.That(readBatch.Records[1].Value.ToArray()).IsEquivalentTo("value-1"u8.ToArray());
    }

    [Test]
    public async Task Read_CheckCrcs_ValidBatchSucceeds()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        using RecordBatch parsed = ReadBatch(buffer.WrittenSpan.ToArray(), checkCrcs: true);

        await Assert.That(parsed.Records.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Read_CheckCrcs_CorruptHeaderThrows()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes[RecordBatch.CrcContentOffset + 6] ^= 0x01;

        await Assert.That(() => ReadBatch(bytes, checkCrcs: true))
            .Throws<InvalidDataException>()
            .WithMessageContaining("CRC mismatch");
    }

    [Test]
    public async Task Read_CheckCrcsDisabled_CorruptHeaderSucceeds()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes[RecordBatch.CrcContentOffset + 6] ^= 0x01;

        using RecordBatch parsed = ReadBatch(bytes, checkCrcs: false);

        await Assert.That(parsed.Records.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Read_CheckCrcs_CorruptRecordThrows()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes[^1] ^= 0x01;

        await Assert.That(() => ReadBatch(bytes, checkCrcs: true))
            .Throws<InvalidDataException>()
            .WithMessageContaining("CRC mismatch");
    }

    [Test]
    public async Task Read_CheckCrcs_SpanReaderValidatesBatch()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();

        using (RecordBatch parsed = ReadSpanBatch(bytes))
        {
            await Assert.That(parsed.Records.Count).IsEqualTo(2);
        }

        bytes[^1] ^= 0x01;
        await Assert.That(() => ReadSpanBatch(bytes))
            .Throws<InvalidDataException>()
            .WithMessageContaining("CRC mismatch");
    }

    [Test]
    [Arguments(RecordBatch.CrcContentOffset + 3)]
    [Arguments(RecordBatch.CrcContentOffset + RecordBatch.CrcContentFixedSize + 5)]
    public async Task Read_CheckCrcs_MultiSegmentBatchValidates(int splitAt)
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();

        using (RecordBatch parsed = ReadSegmentedBatch(bytes, splitAt))
        {
            await Assert.That(parsed.Records.Count).IsEqualTo(2);
        }

        bytes[^1] ^= 0x01;
        await Assert.That(() => ReadSegmentedBatch(bytes, splitAt))
            .Throws<InvalidDataException>()
            .WithMessageContaining("CRC mismatch");
    }

    [Test]
    public async Task IReadOnlyList_ProducerBatch_ForwardsToAssignedRecords()
    {
        using RecordBatch batch = CreateTwoRecordBatch();
        var records = (IReadOnlyList<Record>)batch;

        await Assert.That(records.Count).IsEqualTo(2);
        await Assert.That(records[1].OffsetDelta).IsEqualTo(1);
        await Assert.That(records.Select(record => record.OffsetDelta)).IsEquivalentTo([0, 1]);
    }

    [Test]
    public async Task LazyRecords_TruncatedAfterValidRecords_DoesNotExposeDefaultRecord()
    {
        using RecordBatch originalBatch = CreateTwoRecordBatch();
        var buffer = new ArrayBufferWriter<byte>();
        originalBatch.Write(buffer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(RecordBatch.TotalBatchHeaderSize - sizeof(int)),
            3);

        using RecordBatch parsed = ReadBatch(bytes, checkCrcs: false);
        Record[] records = parsed.Records.ToArray();

        await Assert.That(records.Length).IsEqualTo(2);
        await Assert.That(records.Select(record => record.OffsetDelta)).IsEquivalentTo([0, 1]);
    }

    [Test]
    public async Task Read_ThreeParameterOverload_RemainsAvailable()
    {
        System.Reflection.MethodInfo? method = typeof(RecordBatch).GetMethod(
            nameof(RecordBatch.Read),
            [
                typeof(KafkaProtocolReader).MakeByRefType(),
                typeof(CompressionCodecRegistry),
                typeof(int)
            ]);

        await Assert.That(method).IsNotNull();
    }

    private static RecordBatch ReadBatch(byte[] bytes, bool checkCrcs)
    {
        var reader = new KafkaProtocolReader(bytes);
        return RecordBatch.Read(
            ref reader,
            codecs: null,
            availableBytes: int.MaxValue,
            checkCrcs);
    }

    private static RecordBatch ReadSpanBatch(byte[] bytes)
    {
        var reader = new KafkaProtocolReader(bytes.AsSpan());
        return RecordBatch.Read(ref reader, codecs: null, availableBytes: int.MaxValue, checkCrcs: true);
    }

    private static RecordBatch ReadSegmentedBatch(byte[] bytes, int splitAt)
    {
        var reader = new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(bytes, splitAt));
        return RecordBatch.Read(ref reader, codecs: null, availableBytes: int.MaxValue, checkCrcs: true);
    }

    private static RecordBatch CreateTwoRecordBatch(Header[]? headers = null)
    {
        return new()
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1001,
            LastOffsetDelta = 1,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key-0"u8.ToArray(),
                    Value = "value-0"u8.ToArray(),
                    Headers = headers,
                    HeaderCount = headers?.Length ?? 0
                },
                new Record
                {
                    OffsetDelta = 1,
                    TimestampDelta = 1,
                    Key = "key-1"u8.ToArray(),
                    Value = "value-1"u8.ToArray(),
                    Headers = headers,
                    HeaderCount = headers?.Length ?? 0
                }
            ]
        };
    }

    private static byte[] EncodeRecords(IReadOnlyList<Record> records)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        foreach (Record record in records)
        {
            record.Write(ref writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static (uint Stored, uint Computed) ReadRecordBatchCrcs(ReadOnlySpan<byte> batch)
    {
        const int CrcOffset = 8 + 4 + 4 + 1;
        const int CrcContentOffset = CrcOffset + 4;

        uint stored = BinaryPrimitives.ReadUInt32BigEndian(batch.Slice(CrcOffset, 4));
        uint computed = Crc32C.Compute(batch[CrcContentOffset..]);
        return (stored, computed);
    }

    [Test]
    public async Task ReturnPreCompressedBuffer_CalledTwice_IsIdempotent()
    {
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray()
                }
            ]
        };

        // Pre-compress to populate the buffer
        batch.PreCompress(CompressionType.Gzip, null);
        await Assert.That(batch.PreCompressedRecords).IsNotNull();

        // First call should clear it
        batch.ReturnPreCompressedBuffer();
        await Assert.That(batch.PreCompressedRecords).IsNull();
        await Assert.That(batch.PreCompressedLength).IsEqualTo(0);

        // Second call should be safe (no-op, no double-return to ArrayPool)
        batch.ReturnPreCompressedBuffer();
        await Assert.That(batch.PreCompressedRecords).IsNull();

        // Dispose should also be safe after explicit return
        batch.Dispose();
    }

    [Test]
    public async Task PreCompress_StoresCodecOutputBufferWithoutCopy()
    {
        var codec = new CapturingCompressionCodec(CompressionType.Gzip);
        var registry = new CompressionCodecRegistry();
        registry.Register(codec);

        using var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = new byte[512]
                }
            ]
        };

        batch.PreCompress(CompressionType.Gzip, registry);

        await Assert.That(codec.OutputArray).IsNotNull();
        await Assert.That(batch.PreCompressedRecords).IsSameReferenceAs(codec.OutputArray!);
        await Assert.That(batch.PreCompressedLength).IsEqualTo(codec.BytesWritten);
        await Assert.That(batch.PreCompressedRecords.AsSpan(0, batch.PreCompressedLength).ToArray())
            .IsEquivalentTo(CapturingCompressionCodec.Payload);
    }

    [Test]
    public async Task PreCompress_UsesSerializedRecordSizeAsInitialOutputCapacity()
    {
        var codec = new CapturingCompressionCodec(CompressionType.Gzip);
        var registry = new CompressionCodecRegistry();
        registry.Register(codec);

        using var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = new byte[64 * 1024]
                }
            ]
        };

        batch.PreCompress(CompressionType.Gzip, registry);

        await Assert.That(codec.SourceLength).IsGreaterThan(4096);
        await Assert.That(codec.InitialArrayLength).IsGreaterThanOrEqualTo(codec.SourceLength);
    }

    [Test]
    public async Task Write_WithPreCompressedData_ProducesSameOutputAsInlineCompression()
    {
        var records = new Record[]
        {
            new()
            {
                OffsetDelta = 0,
                TimestampDelta = 0,
                Key = "key1"u8.ToArray(),
                Value = "value1"u8.ToArray()
            },
            new()
            {
                OffsetDelta = 1,
                TimestampDelta = 1,
                Key = "key2"u8.ToArray(),
                Value = "value2"u8.ToArray()
            }
        };

        // Batch 1: Write with inline compression (no pre-compress)
        var batch1 = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1001,
            LastOffsetDelta = 1,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records = records
        };

        var inlineBuffer = new ArrayBufferWriter<byte>();
        batch1.Write(inlineBuffer, CompressionType.Gzip);

        // Batch 2: Write with pre-compressed data
        var batch2 = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1001,
            LastOffsetDelta = 1,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records = records
        };

        batch2.PreCompress(CompressionType.Gzip, null);
        var preCompressedBuffer = new ArrayBufferWriter<byte>();
        batch2.Write(preCompressedBuffer);

        // Both should produce identical output (same compression, same data)
        await Assert.That(preCompressedBuffer.WrittenSpan.ToArray())
            .IsEquivalentTo(inlineBuffer.WrittenSpan.ToArray());

        // Clean up
        batch2.Dispose();
    }

    #endregion

    private sealed class CapturingCompressionCodec(CompressionType type) : ICompressionCodec
    {
        public static readonly byte[] Payload = [0x44, 0x45, 0x4b, 0x41, 0x46];

        public CompressionType Type
        {
            get;
        } = type;
        public byte[]? OutputArray
        {
            get; private set;
        }
        public int BytesWritten
        {
            get; private set;
        }
        public int InitialArrayLength
        {
            get; private set;
        }
        public int SourceLength
        {
            get; private set;
        }

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            SourceLength = checked((int)source.Length);
            Memory<byte> memory = destination.GetMemory(Payload.Length);
            if (!MemoryMarshal.TryGetArray<byte>(memory, out ArraySegment<byte> segment) || segment.Array is null)
            {
                throw new InvalidOperationException("Expected array-backed compression destination.");
            }

            OutputArray = segment.Array;
            InitialArrayLength = segment.Array.Length;
            Payload.CopyTo(memory.Span);
            BytesWritten = Payload.Length;
            destination.Advance(Payload.Length);
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }

    #region Consumer Read Ownership and Producer Pool Tests

    [Test]
    public async Task RecordBatch_Read_CreatesIndependentDisposableBatches()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 10,
            BaseTimestamp = 5000,
            MaxTimestamp = 5000,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "k"u8.ToArray(),
                    Value = "v"u8.ToArray()
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        await Assert.That(parsedBatch.BaseOffset).IsEqualTo(10L);
        await Assert.That(parsedBatch.BaseTimestamp).IsEqualTo(5000L);
        await Assert.That(parsedBatch.Records.Count).IsEqualTo(1);
        await Assert.That(parsedBatch.Records[0].Key.ToArray()).IsEquivalentTo("k"u8.ToArray());

        parsedBatch.Dispose();

        var reader2 = new KafkaProtocolReader(buffer.WrittenMemory);
        using var secondBatch = RecordBatch.Read(ref reader2);

        await Assert.That(ReferenceEquals(parsedBatch, secondBatch)).IsFalse();

        // A stale second dispose must not affect the next read batch.
        parsedBatch.Dispose();
        await Assert.That(secondBatch.BaseOffset).IsEqualTo(10L);
        await Assert.That(secondBatch.Records.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RecordBatch_ProducerPool_ReturnsResetBatch()
    {
        var returnedBatch = RecordBatch.RentFromPool();
        returnedBatch.BaseOffset = 99;
        returnedBatch.ProducerId = 42;
        returnedBatch.ReturnToPool();

        var rentedBatch = RecordBatch.RentFromPool();

        await Assert.That(rentedBatch.BaseOffset).IsEqualTo(0L);
        await Assert.That(rentedBatch.BatchLength).IsEqualTo(0);
        await Assert.That(rentedBatch.PartitionLeaderEpoch).IsEqualTo(-1);
        await Assert.That(rentedBatch.Magic).IsEqualTo((byte)2);
        await Assert.That(rentedBatch.ProducerId).IsEqualTo(-1L);
        await Assert.That(rentedBatch.ProducerEpoch).IsEqualTo((short)-1);
        await Assert.That(rentedBatch.BaseSequence).IsEqualTo(-1);

        rentedBatch.ReturnToPool();
    }

    [Test]
    // RecordBatch's pool-return tracker is a single static slot; concurrent trackers throw.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    public async Task RecordBatch_Read_PendingFetchDisposal_ReturnsBatchAndStaleOwnerIsHarmless()
    {
        var buffer = new ArrayBufferWriter<byte>();
        new RecordBatch
        {
            BaseOffset = 17,
            Records = [new Record { IsKeyNull = true, Value = "pooled"u8.ToArray() }]
        }.Write(buffer);

        var firstReader = new KafkaProtocolReader(buffer.WrittenMemory);
        var first = RecordBatch.Read(ref firstReader);
        var pending = PendingFetchData.Create("topic", 0, [first]);
        int pendingGeneration = pending.HeaderGeneration;

        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        int initialReturnCount;
        try
        {
            pending.Dispose();
        }
        finally
        {
            initialReturnCount = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        var secondReader = new KafkaProtocolReader(buffer.WrittenMemory);
        var second = RecordBatch.Read(ref secondReader);

        await Assert.That(initialReturnCount).IsEqualTo(1);
        await Assert.That(second.BaseOffset).IsEqualTo(17L);

        // Stale owner disposal remains harmless after the batch gets a new lease.
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        int staleReturnCount;
        try
        {
            first.DisposeAndReturnConsumerBatch(pending, pendingGeneration);
        }
        finally
        {
            staleReturnCount = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(staleReturnCount).IsEqualTo(0);
        await Assert.That(second.Records.Count).IsEqualTo(1);

        using var secondOwner = PendingFetchData.Create("topic", 0, [second]);
    }

    [Test]
    public async Task RecordBatch_RatchetPoolSize_GrowsAndDoesNotShrink()
    {
        int target = RecordBatch.MaxPoolSizeValue + 1;

        RecordBatch.RatchetPoolSize(target);
        RecordBatch.RatchetPoolSize(1);

        await Assert.That(RecordBatch.MaxPoolSizeValue).IsGreaterThanOrEqualTo(target);
    }

    [Test]
    public async Task RecordBatch_PooledBatch_ClearsStaleRecordsOnReturn()
    {
        var parsedBatch = RecordBatch.RentFromPool();
        parsedBatch.BaseOffset = 99;
        parsedBatch.BaseTimestamp = 9999;
        parsedBatch.MaxTimestamp = 9999;
        parsedBatch.ProducerId = 42;
        parsedBatch.ProducerEpoch = 7;
        parsedBatch.BaseSequence = 100;
        parsedBatch.Attributes = RecordBatchAttributes.IsTransactional;

        await Assert.That(parsedBatch.BaseOffset).IsEqualTo(99L);
        await Assert.That(parsedBatch.ProducerId).IsEqualTo(42L);

        parsedBatch.ReturnToPool();

        var freshBatch = RecordBatch.RentFromPool();
        await Assert.That(freshBatch.BaseOffset).IsEqualTo(0L);
        await Assert.That(freshBatch.BatchLength).IsEqualTo(0);
        await Assert.That(freshBatch.ProducerId).IsEqualTo(-1L);
        await Assert.That(freshBatch.ProducerEpoch).IsEqualTo((short)-1);
        await Assert.That(freshBatch.BaseSequence).IsEqualTo(-1);
        await Assert.That(freshBatch.Attributes).IsEqualTo(RecordBatchAttributes.None);
        await Assert.That(freshBatch.BaseTimestamp).IsEqualTo(0L);
        await Assert.That(freshBatch.MaxTimestamp).IsEqualTo(0L);

        freshBatch.ReturnToPool();
    }

    [Test]
    public async Task RecordBatch_MultipleReadDisposeCycles_RemainValid()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, IsKeyNull = true, Value = "test"u8.ToArray() }]
        };

        originalBatch.Write(buffer);

        for (int i = 0; i < 10; i++)
        {
            var reader = new KafkaProtocolReader(buffer.WrittenMemory);
            var batch = RecordBatch.Read(ref reader);

            await Assert.That(batch.Records.Count).IsEqualTo(1);
            await Assert.That(batch.Records[0].Value.ToArray()).IsEquivalentTo("test"u8.ToArray());

            batch.Dispose();
        }
    }

    #endregion

    #region Truncated Batch Boundary Enforcement Tests

    [Test]
    public async Task RecordBatch_Read_TruncatedBatch_ThrowsInsufficientDataAndStaysWithinBoundary()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 10,
            PartitionLeaderEpoch = 5,
            BaseTimestamp = 2000,
            MaxTimestamp = 2000,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Value = new byte[200]
                }
            ]
        };

        originalBatch.Write(buffer);
        byte[] fullBatchBytes = buffer.WrittenSpan.ToArray();

        int truncatedLength = RecordBatch.TotalBatchHeaderSize + 10;
        await Assert.That(fullBatchBytes.Length).IsGreaterThan(truncatedLength);

        byte[] combinedBuffer = new byte[fullBatchBytes.Length];
        Array.Copy(fullBatchBytes, combinedBuffer, truncatedLength);
        Array.Fill(combinedBuffer, (byte)0xFF, truncatedLength, combinedBuffer.Length - truncatedLength);

        // Truncated batches throw InsufficientDataException so the caller (FetchResponse)
        // can skip them, while the reader stays within the partition boundary.
        var reader = new KafkaProtocolReader(combinedBuffer.AsMemory());

        try
        {
            RecordBatch.Read(ref reader, availableBytes: truncatedLength);
            throw new InvalidOperationException("Expected InsufficientDataException was not thrown");
        }
        catch (InsufficientDataException)
        {
            // Expected — truncated batch signals truncation
        }

        await Assert.That(reader.Consumed).IsEqualTo(truncatedLength);
    }

    [Test]
    public async Task RecordBatch_Read_WithExactAvailableBytes_ParsesAllRecords()
    {
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray()
                }
            ]
        };

        originalBatch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        using var parsedBatch = RecordBatch.Read(ref reader, availableBytes: (int)buffer.WrittenCount);

        await Assert.That(parsedBatch.Records.Count).IsEqualTo(1);
        await Assert.That(parsedBatch.Records[0].Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(parsedBatch.Records[0].Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task RecordBatch_Read_AvailableBytesLessThanHeader_ThrowsInsufficientData()
    {
        // availableBytes too small to even contain the batch header
        var buffer = new ArrayBufferWriter<byte>();
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "v"u8.ToArray() }]
        };
        batch.Write(buffer);

        // availableBytes covers the header we've already read but leaves 0 for records
        int availableBytes = RecordBatch.TotalBatchHeaderSize;
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        try
        {
            RecordBatch.Read(ref reader, availableBytes: availableBytes);
            throw new InvalidOperationException("Expected InsufficientDataException was not thrown");
        }
        catch (InsufficientDataException)
        {
            // Expected — no room for records
        }

        await Assert.That(reader.Consumed).IsEqualTo(availableBytes);
    }

    [Test]
    public async Task RecordBatch_Read_TruncatedByOneByte_ThrowsInsufficientData()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "value"u8.ToArray() }]
        };
        batch.Write(buffer);

        // One byte short of the full batch
        int availableBytes = (int)buffer.WrittenCount - 1;
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        try
        {
            RecordBatch.Read(ref reader, availableBytes: availableBytes);
            throw new InvalidOperationException("Expected InsufficientDataException was not thrown");
        }
        catch (InsufficientDataException)
        {
            // Expected — batch is 1 byte short
        }

        await Assert.That(reader.Consumed).IsEqualTo(availableBytes);
    }

    [Test]
    public async Task RecordBatch_Read_AvailableBytesLargerThanBatch_ParsesNormally()
    {
        // Simulates a batch that's the first of many — availableBytes includes space for subsequent batches
        var buffer = new ArrayBufferWriter<byte>();
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "value"u8.ToArray() }]
        };
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        using var parsedBatch = RecordBatch.Read(ref reader, availableBytes: (int)buffer.WrittenCount + 500);

        await Assert.That(parsedBatch.Records.Count).IsEqualTo(1);
        await Assert.That(parsedBatch.Records[0].Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task Record_Read_HeaderCountExceedsRemainingRecordBody_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        bodyWriter.WriteVarInt(1024); // impossible: no bytes remain for headers

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(FrameRecordBody(body.WrittenSpan));

        await Assert.That(exception.Message).Contains("header count");
    }

    [Test]
    public async Task Record_Read_HeaderCountAboveSafetyLimit_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        int headerCount = Record.MaxReasonableHeaderCount + 1;
        bodyWriter.WriteVarInt(headerCount);
        bodyWriter.WriteRawBytes(new byte[headerCount * 2]); // minimal empty key/value headers

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(FrameRecordBody(body.WrittenSpan));

        await Assert.That(exception.Message).Contains("header count");
    }

    [Test]
    public async Task Record_Read_TruncatedHeaderAfterRent_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        bodyWriter.WriteVarInt(2); // header count
        bodyWriter.WriteRawBytes(new byte[] { 0, 0, 0x80, 0x80 });

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(FrameRecordBody(body.WrittenSpan));

        // Expected: the rented Header[] is returned before the exception escapes.
        await Assert.That(exception.InnerException).IsTypeOf<InsufficientDataException>();
    }

    [Test]
    public async Task Record_Read_KeyLengthOverrunsDeclaredBody_ThrowsMalformedProtocolData()
    {
        // The key claims more bytes than the declared body holds, but the buffer continues
        // (as it would with a following record). The body is parsed in place with the outer
        // reader, so the overrun must be caught against the declared length, not the buffer.
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(40); // key length: only 4 body bytes follow
        bodyWriter.WriteRawBytes(new byte[] { 1, 2, 3, 4 });

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(
            FrameRecordBody(body.WrittenSpan, trailingBytes: 128));

        await Assert.That(exception.Message).Contains("declared length");
        await Assert.That(exception.InnerException).IsTypeOf<InsufficientDataException>();
    }

    [Test]
    public async Task Record_Read_HeaderValueLengthOverrunsDeclaredBody_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        bodyWriter.WriteVarInt(1); // header count
        bodyWriter.WriteVarInt(1); // header key length
        bodyWriter.WriteRawBytes("k"u8);
        bodyWriter.WriteVarInt(64); // header value length: no body bytes remain

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(
            FrameRecordBody(body.WrittenSpan, trailingBytes: 128));

        await Assert.That(exception.Message).Contains("declared length");
        await Assert.That(exception.InnerException).IsTypeOf<InsufficientDataException>();
    }

    [Test]
    public async Task Record_Read_VarIntFieldsOverrunDeclaredBody_ThrowsMalformedProtocolData()
    {
        // A non-canonical three-byte varlong makes the body longer than its declared length
        // without any slice exceeding the bound; the overrun is observed after the fact.
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteRawBytes(new byte[] { 0x80, 0x80, 0x00 }); // timestamp delta 0, 3 bytes
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        bodyWriter.WriteVarInt(0); // header count

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(
            FrameRecordBody(body.WrittenSpan, declaredLength: body.WrittenCount - 2, trailingBytes: 128));

        await Assert.That(exception.Message).Contains("declared length");
        await Assert.That(exception.InnerException).IsTypeOf<InsufficientDataException>();
    }

    [Test]
    public async Task Record_Read_DeclaredLengthExceedsEncodedBody_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(-1); // null key
        bodyWriter.WriteVarInt(-1); // null value
        bodyWriter.WriteVarInt(0); // header count

        MalformedProtocolDataException exception = ReadRecordExpectingMalformedData(
            FrameRecordBody(body.WrittenSpan, declaredLength: body.WrittenCount + 3, trailingBytes: 128));

        await Assert.That(exception.Message).Contains("length mismatch");
    }

    [Test]
    public async Task Record_Read_ValidRecordFollowedByMoreData_ConsumesExactlyDeclaredLength()
    {
        var first = new Record { Key = "key"u8.ToArray(), Value = "value"u8.ToArray() };
        var second = new Record { OffsetDelta = 1, IsKeyNull = true, Value = "second"u8.ToArray() };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        first.Write(ref writer);
        second.Write(ref writer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        var parsedFirst = Record.Read(ref reader);
        var parsedSecond = Record.Read(ref reader);
        bool readerAtEnd = reader.End;

        await Assert.That(parsedFirst.Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(parsedFirst.Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
        await Assert.That(parsedSecond.OffsetDelta).IsEqualTo(1);
        await Assert.That(parsedSecond.IsKeyNull).IsTrue();
        await Assert.That(parsedSecond.Value.ToArray()).IsEquivalentTo("second"u8.ToArray());
        await Assert.That(readerAtEnd).IsTrue();
    }

    [Test]
    public async Task Record_Read_SpanBackedReader_ParsesFieldsAndConsumesExactlyDeclaredLength()
    {
        // A span-backed reader has no memory to slice, so Record.Read copies the body once and
        // parses that copy; the fields must still come back intact and the outer reader must
        // land exactly on the next record.
        var first = new Record
        {
            Key = "key"u8.ToArray(),
            Value = "value"u8.ToArray(),
            Headers = [new Header("h", "hv"u8.ToArray())],
            HeaderCount = 1
        };
        var second = new Record { OffsetDelta = 1, IsKeyNull = true, Value = "second"u8.ToArray() };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        first.Write(ref writer);
        second.Write(ref writer);
        var reader = new KafkaProtocolReader(buffer.WrittenSpan);

        var parsedFirst = Record.Read(ref reader);
        var parsedSecond = Record.Read(ref reader);
        bool readerAtEnd = reader.End;

        await Assert.That(parsedFirst.Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(parsedFirst.Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
        await Assert.That(parsedFirst.HeaderCount).IsEqualTo(1);
        await Assert.That(parsedFirst.Headers![0].Key).IsEqualTo("h");
        await Assert.That(parsedFirst.Headers[0].Value.ToArray()).IsEquivalentTo("hv"u8.ToArray());
        await Assert.That(parsedSecond.OffsetDelta).IsEqualTo(1);
        await Assert.That(parsedSecond.IsKeyNull).IsTrue();
        await Assert.That(parsedSecond.Value.ToArray()).IsEquivalentTo("second"u8.ToArray());
        await Assert.That(readerAtEnd).IsTrue();
    }

    [Test]
    public async Task Record_Read_SpanBackedReader_KeyLengthOverrunsDeclaredBody_ThrowsMalformedProtocolData()
    {
        var body = new ArrayBufferWriter<byte>();
        var bodyWriter = new KafkaProtocolWriter(body);
        bodyWriter.WriteInt8(0); // attributes
        bodyWriter.WriteVarLong(0); // timestamp delta
        bodyWriter.WriteVarInt(0); // offset delta
        bodyWriter.WriteVarInt(40); // key length: only 4 body bytes follow
        bodyWriter.WriteRawBytes(new byte[] { 1, 2, 3, 4 });
        ReadOnlyMemory<byte> framed = FrameRecordBody(body.WrittenSpan, trailingBytes: 128);

        MalformedProtocolDataException? exception = null;
        try
        {
            var reader = new KafkaProtocolReader(framed.Span);
            Record.Read(ref reader);
        }
        catch (MalformedProtocolDataException ex)
        {
            exception = ex;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).Contains("declared length");
        await Assert.That(exception.InnerException).IsTypeOf<InsufficientDataException>();
    }

    /// <summary>
    /// Frames a hand-encoded record body as it appears on the wire: the length varint, the
    /// body, and optionally trailing bytes standing in for the records that follow it.
    /// </summary>
    private static ReadOnlyMemory<byte> FrameRecordBody(
        ReadOnlySpan<byte> body,
        int? declaredLength = null,
        int trailingBytes = 0)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteVarInt(declaredLength ?? body.Length);
        writer.WriteRawBytes(body);
        if (trailingBytes > 0)
        {
            writer.WriteRawBytes(new byte[trailingBytes]);
        }

        return buffer.WrittenMemory;
    }

    private static MalformedProtocolDataException ReadRecordExpectingMalformedData(ReadOnlyMemory<byte> bytes)
    {
        var reader = new KafkaProtocolReader(bytes);
        try
        {
            Record.Read(ref reader);
        }
        catch (MalformedProtocolDataException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Expected MalformedProtocolDataException was not thrown");
    }

    #endregion

    #region Header Copy Correctness Tests

    [Test]
    public async Task RecordBatch_Dispose_DoesNotCorruptPreviouslyCopiedHeaders()
    {
        // Arrange: create a batch with records that have headers
        var buffer = new ArrayBufferWriter<byte>();

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Records =
            [
                new Record
                {
                    OffsetDelta = 0,
                    TimestampDelta = 0,
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers =
                    [
                        new Header("h1", "header-value-1"u8.ToArray()),
                        new Header("h2", "header-value-2"u8.ToArray())
                    ],
                    HeaderCount = 2
                }
            ]
        };

        originalBatch.Write(buffer);

        // Act: read the batch back (uses pooled Header[] arrays)
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsedBatch = RecordBatch.Read(ref reader);

        Record record = parsedBatch.Records[0];

        // Copy headers using the same helper that KafkaConsumer.GetHeaders() delegates to
        IReadOnlyList<Header>? copiedHeaders = Record.CopyHeaders(record.Headers, record.HeaderCount);

        // Dispose the batch — this returns pooled Header[] arrays to ArrayPool
        parsedBatch.Dispose();

        // Assert: copied headers are still valid after dispose
        await Assert.That(copiedHeaders).IsNotNull();
        await Assert.That(copiedHeaders!.Count).IsEqualTo(2);
        await Assert.That(copiedHeaders[0].Key).IsEqualTo("h1");
        await Assert.That(copiedHeaders[0].GetValueAsString()).IsEqualTo("header-value-1");
        await Assert.That(copiedHeaders[1].Key).IsEqualTo("h2");
        await Assert.That(copiedHeaders[1].GetValueAsString()).IsEqualTo("header-value-2");
    }

    #endregion
}
