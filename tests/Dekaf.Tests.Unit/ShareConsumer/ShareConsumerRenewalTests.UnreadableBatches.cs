using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

// A batch the consumer cannot decode, between two readable ones: the record before it is delivered, then the
// error is thrown, and the record after it comes from the same fetch. Its acquired offsets are released, so the
// broker delivers them again without waiting for the acquisition lock to expire.
public sealed partial class ShareConsumerRenewalTests
{
    public enum UnreadableBatchKind
    {
        // Compressed with Zstd, which the consumer has not registered. Offsets 43 to 45; the broker acquired
        // 42, 43, 45 and 46, so 44 is not this consumer's to release.
        MissingCodec,

        // Decompresses to more than the consumer's limit. Offset 43 only.
        Oversized
    }

    [Test]
    [Arguments(UnreadableBatchKind.MissingCodec)]
    [Arguments(UnreadableBatchKind.Oversized)]
    public async Task Poll_UnreadableBatchBetweenRecords_DeliversRecordsAroundItAndReleasesIt(UnreadableBatchKind kind)
    {
        (CapturingConnection connection, long after, long[] released) = UnreadableBatchConnection(kind);
        await using Fixture fixture = CreateUnreadableBatchFixture(connection);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            await Assert.That(poll.Current.Offset).IsEqualTo(42L);
            fixture.Consumer.Acknowledge(poll.Current);
            ConsumeException? exception = await Assert.That(async () => await poll.MoveNextAsync()).Throws<ConsumeException>();
            await AssertUnreadableBatchMessageAsync(exception!, kind);
        }

        await Assert.That(AcknowledgementTypesByOffset(FlushPendingAcknowledgements(fixture.Consumer)[new("topic", 0)]))
            .IsEquivalentTo(ExpectedUnreadableBatchOutcomes(released));

        await foreach (ShareConsumeResult<string, string> record in fixture.Consumer.PollAsync(stop.Token))
        {
            await Assert.That(record.Offset).IsEqualTo(after);
            break;
        }

        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(UnreadableBatchKind.MissingCodec)]
    [Arguments(UnreadableBatchKind.Oversized)]
    public async Task PollBatches_UnreadableBatchBetweenRecords_DeliversRecordsAroundItAndReleasesIt(UnreadableBatchKind kind)
    {
        (CapturingConnection connection, long after, long[] released) = UnreadableBatchConnection(kind);
        await using Fixture fixture = CreateUnreadableBatchFixture(connection);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var delivered = new List<long>();
        ConsumeException? exception = await Assert.That(async () =>
        {
            await foreach (ShareConsumeBatch<string, string> batch in fixture.Consumer.PollBatchesAsync(stop.Token))
            {
                using (batch)
                {
                    foreach (ShareBatchRecord<string, string> record in batch)
                    {
                        delivered.Add(record.Offset);
                        batch.Acknowledge(record);
                    }
                }
            }
        }).Throws<ConsumeException>();

        await Assert.That(delivered).IsEquivalentTo([42L]);
        await AssertUnreadableBatchMessageAsync(exception!, kind);
        await Assert.That(AcknowledgementTypesByOffset(FlushBatchAcknowledgements(fixture.Consumer)[new("topic", 0)]))
            .IsEquivalentTo(ExpectedUnreadableBatchOutcomes(released));

        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(ReadBatchValues(next.Current).Select(static record => record.Offset)).IsEquivalentTo([after]);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    private static Dictionary<long, byte> ExpectedUnreadableBatchOutcomes(long[] released)
    {
        var expected = new Dictionary<long, byte> { [42L] = (byte)AcknowledgeType.Accept };
        foreach (long offset in released)
        {
            expected[offset] = (byte)AcknowledgeType.Release;
        }

        return expected;
    }

    private static Dictionary<long, byte> AcknowledgementTypesByOffset(List<AcknowledgementBatchData> batches)
    {
        var types = new Dictionary<long, byte>();
        foreach (AcknowledgementBatchData batch in batches)
        {
            for (long offset = batch.FirstOffset; offset <= batch.LastOffset; offset++)
            {
                types.Add(offset, batch.GetAcknowledgeType(checked((int)(offset - batch.FirstOffset))));
            }
        }

        return types;
    }

    private static async Task AssertUnreadableBatchMessageAsync(ConsumeException exception, UnreadableBatchKind kind)
    {
        await Assert.That(exception.Message).StartsWith(kind == UnreadableBatchKind.MissingCodec
            ? "Records in topic-0 are compressed with Zstd, but no Zstd codec is registered."
            : "The record batch at offsets 43 to 43 in topic-0 needs more than 1024 bytes to decompress");
        await Assert.That(exception.Message).EndsWith(
            " The records after it are delivered; the batch goes back to the broker, "
            + "which delivers it again and archives it at the share group's delivery count limit.");
        await Assert.That(exception.SkipOffset).IsNull();
    }

    private static (CapturingConnection Connection, long After, long[] Released) UnreadableBatchConnection(UnreadableBatchKind kind)
    {
        ShareFetchResponse template = CreateFetchResponse(0, 42, 1);
        ShareFetchResponsePartition readable = template.Responses[0].Partitions[0];
        byte[] unreadable;
        long after;
        long[] released;
        List<ShareFetchAcquiredRecords> acquired;
        if (kind == UnreadableBatchKind.MissingCodec)
        {
            unreadable = CreateZstdBatch(baseOffset: 43, lastOffsetDelta: 2);
            after = 46;
            released = [43L, 45L];
            acquired =
            [
                new ShareFetchAcquiredRecords { FirstOffset = 42, LastOffset = 43, DeliveryCount = 1 },
                new ShareFetchAcquiredRecords { FirstOffset = 45, LastOffset = 46, DeliveryCount = 1 }
            ];
        }
        else
        {
            unreadable = CreateGzipBatch(baseOffset: 43, uncompressedBytes: 64 * 1024);
            after = 44;
            released = [43L];
            acquired = [new ShareFetchAcquiredRecords { FirstOffset = 42, LastOffset = 44, DeliveryCount = 1 }];
        }

        ReadOnlyMemory<byte> afterBatch = CreateFetchResponse(0, after, 1).Responses[0].Partitions[0].RecordBytes;
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = (byte[])[.. readable.RecordBytes.Span, .. unreadable, .. afterBatch.Span],
            AcquiredRecords = acquired
        };
        var response = new ShareFetchResponse
        {
            ErrorCode = ErrorCode.None,
            Responses = [new ShareFetchResponseTopic { TopicId = template.Responses[0].TopicId, Partitions = [partition] }],
            NodeEndpoints = []
        };
        return (new CapturingConnection(ApiKey.ShareFetch, 2) { ShareFetchResponses = new([response]) }, after, released);
    }

    // The consumer reads with a registry of its own that has only the built-in codecs, so no other
    // test sees Zstd missing.
    private static Fixture CreateUnreadableBatchFixture(CapturingConnection connection)
    {
        Fixture fixture = CreateFixture(connection, valueDeserializer: Serializers.String, maxDecompressedBatchBytes: 1024);
        typeof(KafkaShareConsumer<string, string>)
            .GetField("_compressionCodecs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Consumer, new CompressionCodecRegistry());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        return fixture;
    }

    // The header of a Zstd batch; the consumer looks up the codec before it reads the compressed bytes.
    private static byte[] CreateZstdBatch(long baseOffset, int lastOffsetDelta)
    {
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] batch = new byte[RecordBatch.TotalBatchHeaderSize + payload.Length];
        Span<byte> span = batch;
        BinaryPrimitives.WriteInt64BigEndian(span, baseOffset);
        BinaryPrimitives.WriteInt32BigEndian(span[8..], RecordBatch.BatchHeaderSize + payload.Length);
        span[16] = 2;                                                     // magic
        BinaryPrimitives.WriteInt16BigEndian(span[21..], (short)CompressionType.Zstd);
        BinaryPrimitives.WriteInt32BigEndian(span[23..], lastOffsetDelta);
        BinaryPrimitives.WriteInt64BigEndian(span[43..], -1);            // producer id
        BinaryPrimitives.WriteInt16BigEndian(span[51..], -1);            // producer epoch
        BinaryPrimitives.WriteInt32BigEndian(span[53..], -1);            // base sequence
        BinaryPrimitives.WriteInt32BigEndian(span[57..], lastOffsetDelta + 1); // record count
        payload.CopyTo(span[RecordBatch.TotalBatchHeaderSize..]);
        BinaryPrimitives.WriteUInt32BigEndian(span[17..], Crc32C.Compute(span[21..]));
        return batch;
    }
}
