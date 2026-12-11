using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    // Offsets 0-6 are acquired. Offset 1 was removed by compaction, offset 3 is a COMMIT
    // marker, and offsets 5-6 have no record bytes in the response.
    private static readonly long[] s_gapResponseDataOffsets = [0, 2, 4];
    private static readonly (long First, long Last)[] s_gapResponseGaps = [(1, 1), (3, 3), (5, 6)];
    // With a truncated tail, offsets 5-6 hold records the response did not carry whole,
    // so they must not be acknowledged as gaps.
    private static readonly (long First, long Last)[] s_truncatedResponseGaps = [(1, 1), (3, 3)];

    public enum GapResponseTail
    {
        // Offsets 5-6 have no record bytes.
        None,
        // The broker cut the batch holding offsets 5-6 at the response byte limit.
        TruncatedBatch,
        // The batch at offset 4 is complete, but its second record (offset 5) is cut short.
        TruncatedRecord,
        // The batch at offset 4 is complete, but its only record is cut short, so the batch
        // delivers nothing. The marker at offset 3 below it is still a gap.
        TruncatedFirstRecord
    }

    // Offset 4 is cut short with TruncatedFirstRecord, so only offsets 0 and 2 are delivered.
    private static long[] DeliveredOffsets(GapResponseTail tail)
    {
        return tail == GapResponseTail.TruncatedFirstRecord ? [0, 2] : s_gapResponseDataOffsets;
    }

    [Test]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.None, 500)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.None, 500)]
    [Arguments(false, ShareAcknowledgementMode.Explicit, GapResponseTail.None, 500)]
    [Arguments(true, ShareAcknowledgementMode.Explicit, GapResponseTail.None, 500)]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedBatch, 500)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedBatch, 500)]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedRecord, 500)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedRecord, 500)]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedFirstRecord, 500)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedFirstRecord, 500)]
    [Arguments(false, ShareAcknowledgementMode.Explicit, GapResponseTail.TruncatedRecord, 500)]
    [Arguments(true, ShareAcknowledgementMode.Explicit, GapResponseTail.TruncatedRecord, 500)]
    [Arguments(false, ShareAcknowledgementMode.Explicit, GapResponseTail.TruncatedFirstRecord, 500)]
    [Arguments(true, ShareAcknowledgementMode.Explicit, GapResponseTail.TruncatedFirstRecord, 500)]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedRecord, 1)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedRecord, 1)]
    [Arguments(false, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedFirstRecord, 1)]
    [Arguments(true, ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedFirstRecord, 1)]
    public async Task Poll_ControlRecordsAndAcquiredGaps_AreNotDeliveredAndAcknowledgedAsGaps(
        bool prepared, ShareAcknowledgementMode mode, GapResponseTail tail, int maxPollRecords)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateGapFetchResponse(tail), CreateFetchResponse(0, 100)]),
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
        IDeserializer<string> deserializer = prepared
            ? new PreparedWindowCountingDeserializer(int.MaxValue)
            : Serializers.String;
        await using Fixture fixture = CreateFixture(connection, mode, maxPollRecords: maxPollRecords,
            valueDeserializer: deserializer);
        PrepareForPoll(fixture.Consumer);
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        long[] expectedDelivered = DeliveredOffsets(tail);
        var delivered = new List<long>();
        for (int index = 0; index < expectedDelivered.Length; index++)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            await Assert.That(poll.Current.Value).IsEqualTo("new-value");
            delivered.Add(poll.Current.Offset);
        }

        // Continue through the cut record, including when the complete prefix ended a
        // poll window. The next fetch must carry only the safe dispositions.
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        await Assert.That(poll.Current.Offset).IsEqualTo(100L);
        await Assert.That(delivered).IsEquivalentTo(expectedDelivered);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
        var sent = new List<AcknowledgementBatchData>();
        foreach (ShareAcknowledgeRequest request in connection.ShareAcknowledgeRequests)
        {
            foreach (ShareAcknowledgeBatch batch in request.Topics[0].Partitions[0].AcknowledgementBatches)
            {
                sent.Add(new(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray()));
            }
        }

        if (connection.ShareFetchRequests[1].Topics[0].Partitions[0].AcknowledgementBatches is { } inline)
        {
            foreach (ShareFetchAcknowledgementBatch batch in inline)
            {
                sent.Add(new(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray()));
            }
        }

        Dictionary<long, byte> types = ExpandFlushedTypes(sent);
        await AssertGapTypes(types, mode == ShareAcknowledgementMode.Implicit ? AcknowledgeType.Accept : null,
            tail == GapResponseTail.None ? s_gapResponseGaps : s_truncatedResponseGaps, expectedDelivered);
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit, GapResponseTail.None)]
    [Arguments(ShareAcknowledgementMode.Explicit, GapResponseTail.None)]
    [Arguments(ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedBatch)]
    [Arguments(ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedRecord)]
    [Arguments(ShareAcknowledgementMode.Implicit, GapResponseTail.TruncatedFirstRecord)]
    public async Task PollBatches_ControlRecordsAndAcquiredGaps_AreNotDeliveredAndAcknowledgedAsGaps(
        ShareAcknowledgementMode mode, GapResponseTail tail)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponses = new([CreateGapFetchResponse(tail), CreateFetchResponse(0, 100)])
        };
        await using Fixture fixture = CreateFixture(connection, mode, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        long[] expectedDelivered = DeliveredOffsets(tail);
        var delivered = new List<long>();
        while (delivered.Count < expectedDelivered.Length)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            foreach (ShareBatchRecord<string, string> record in poll.Current)
            {
                await Assert.That(record.Value).IsEqualTo("new-value");
                delivered.Add(record.Offset);
            }
        }

        // The next fetch carries the dispositions inline, including the trailing gaps found
        // once the partition's last batch has been consumed.
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        ShareConsumeBatch<string, string>.Enumerator next = poll.Current.GetEnumerator();
        await Assert.That(next.MoveNext()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(100L);

        await Assert.That(delivered).IsEquivalentTo(expectedDelivered);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
        IReadOnlyList<ShareFetchAcknowledgementBatch> sent = connection.ShareFetchRequests[1].Topics[0].Partitions[0].AcknowledgementBatches!;
        Dictionary<long, byte> types = ExpandFlushedTypes(sent.Select(static batch =>
            new AcknowledgementBatchData(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray())).ToList());
        await AssertGapTypes(types, mode == ShareAcknowledgementMode.Implicit ? AcknowledgeType.Accept : null,
            tail == GapResponseTail.None ? s_gapResponseGaps : s_truncatedResponseGaps, expectedDelivered);
    }

    // The poll window parses the batch at offset 4 up front, which finds the cut record at offset 5
    // before offset 4 fails preparation. Offsets 5-6 still hold data, so they are not gaps.
    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task Poll_FailedPreparationBeforeTruncatedTail_DoesNotAcknowledgeTailAsGaps(
        ShareAcknowledgementMode mode)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateGapFetchResponse(GapResponseTail.TruncatedRecord), CreateFetchResponse(0, 100)]),
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
        await using Fixture fixture = CreateFixture(connection, mode,
            valueDeserializer: new FailedPreparationOnCallDeserializer(failOnCall: 3));
        PrepareForPoll(fixture.Consumer);
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        (List<long> delivered, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);
        await Assert.That(delivered).IsEquivalentTo([0L, 2L]);
        await Assert.That(failure.Offset).IsEqualTo(4L);
        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        await Assert.That(poll.Current.Offset).IsEqualTo(100L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
        var types = new Dictionary<long, byte>();
        foreach (ShareAcknowledgeRequest request in connection.ShareAcknowledgeRequests)
        {
            foreach (ShareAcknowledgeBatch batch in request.Topics[0].Partitions[0].AcknowledgementBatches)
            {
                AddExpandedTypes(types, batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray());
            }
        }

        if (connection.ShareFetchRequests[1].Topics[0].Partitions[0].AcknowledgementBatches is { } inline)
        {
            foreach (ShareFetchAcknowledgementBatch batch in inline)
            {
                AddExpandedTypes(types, batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray());
            }
        }

        await Assert.That(types[1]).IsEqualTo((byte)AcknowledgeType.Gap);
        await Assert.That(types[3]).IsEqualTo((byte)AcknowledgeType.Gap);
        await Assert.That(types[4]).IsEqualTo((byte)AcknowledgeType.Reject);
        await Assert.That(types.ContainsKey(5)).IsFalse();
        await Assert.That(types.ContainsKey(6)).IsFalse();
    }

    private static void AddExpandedTypes(Dictionary<long, byte> types, long firstOffset, long lastOffset, byte[] acknowledgeTypes)
    {
        byte[] expanded = ExpandAcknowledgementTypes(firstOffset, lastOffset, acknowledgeTypes).ToArray();
        for (int index = 0; index < expanded.Length; index++)
        {
            types[firstOffset + index] = expanded[index];
        }
    }

    private sealed class FailedPreparationOnCallDeserializer(int failOnCall) : IDeserializer<string>, IAsyncDeserializerPreparer<string>
    {
        private int _calls;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.String.Deserialize(data, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            if (++_calls == failOnCall)
            {
                value = string.Empty;
                return false;
            }

            value = Deserialize(data, context);
            return true;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new FormatException("preparation failed");
        }
    }

    [Test]
    public async Task Unsubscribe_PendingGaps_AreNotReleased()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateGapFetchResponse()]),
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
        await using Fixture fixture = CreateFixture(connection, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator())
        {
            for (int index = 0; index < s_gapResponseDataOffsets.Length; index++)
            {
                await Assert.That(await poll.MoveNextAsync()).IsTrue();
            }

            fixture.Consumer.Unsubscribe();
        }

        await fixture.Consumer.DisposeAsync();

        IReadOnlyList<ShareAcknowledgeBatch> sent = connection.ShareAcknowledgeRequest!.Topics[0].Partitions[0].AcknowledgementBatches!;
        Dictionary<long, byte> types = ExpandFlushedTypes(sent.Select(static batch =>
            new AcknowledgementBatchData(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes.ToArray())).ToList());
        // Releasing a gap would only make the broker acquire it again. The final epoch
        // releases the delivered records without listing them.
        foreach ((long first, long last) in s_gapResponseGaps)
        {
            for (long offset = first; offset <= last; offset++)
            {
                await Assert.That(types[offset]).IsEqualTo((byte)AcknowledgeType.Gap);
            }
        }

        foreach (long offset in s_gapResponseDataOffsets)
        {
            if (types.TryGetValue(offset, out byte type))
            {
                await Assert.That(type).IsEqualTo((byte)AcknowledgeType.Release);
            }
        }
    }

    [Test]
    public async Task RenewalCompletion_GapRange_DoesNotWalkMissingOffsets()
    {
        await using Fixture fixture = CreateFixture(new CapturingConnection(ApiKey.ShareFetch, 2));
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        await Assert.That(RenewedRecordStateCount(fixture.Consumer)).IsEqualTo(1);

        // A compacted hole wider than int.MaxValue offsets: walking it per offset would
        // overflow OffsetCount, and a smaller one would still cost a lookup per offset.
        var partition = new TopicPartition("topic", 0);
        var gaps = new List<AcknowledgementBatchData>
        {
            new(1_000, 1_000 + 3_000_000_000L, AcknowledgementBatchData.GapTypes)
        };
        InvokePrivate(fixture.Consumer, "ApplySuccessfulAcknowledgements",
            new Dictionary<TopicPartition, List<AcknowledgementBatchData>> { [partition] = gaps }, 0L);
        InvokePrivate(fixture.Consumer, "ReleaseStaleRenewals", partition, gaps);

        await Assert.That(RenewedRecordStateCount(fixture.Consumer)).IsEqualTo(1);
    }

    [Test]
    public async Task RenewalReceipt_GapRange_DoesNotWalkMissingOffsets()
    {
        await using Fixture fixture = CreateFixture(new CapturingConnection(ApiKey.ShareFetch, 2));
        ((IHostedShareConsumer)fixture.Consumer).ObserveAcknowledgements(static _ =>
        {
        });
        fixture.Consumer.Acknowledge(CreateRecord(offset: 42), AcknowledgeType.Renew);

        // The hosted receipt runs after the broker accepted the request. A compacted hole wider
        // than int.MaxValue offsets must not overflow OffsetCount there, and the compact Renew
        // run in the same partition must still stamp the renewed record.
        var partition = new TopicPartition("topic", 0);
        var batches = new List<AcknowledgementBatchData>
        {
            new(0, 41, AcknowledgementBatchData.AcceptTypes),
            new(42, 42, AcknowledgementBatchData.RenewTypes),
            new(1_000, 1_000 + 3_000_000_000L, AcknowledgementBatchData.GapTypes)
        };
        InvokePrivate(fixture.Consumer, "RecordRenewalReceipt",
            new Dictionary<TopicPartition, List<AcknowledgementBatchData>> { [partition] = batches }, 123L);

        await Assert.That(RenewedRecordReceiptTimestamps(fixture.Consumer)).IsEquivalentTo([-123L]);
    }

    private static List<long> RenewedRecordReceiptTimestamps(KafkaShareConsumer<string, string> consumer)
    {
        var renewed = (System.Collections.IDictionary)typeof(KafkaShareConsumer<string, string>)
            .GetField("_renewedRecords", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        var timestamps = new List<long>();
        foreach (object? state in renewed.Values)
        {
            timestamps.Add((long)state!.GetType()
                .GetProperty("ReceiptTimestamp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state)!);
        }

        return timestamps;
    }

    [Test]
    public async Task PollBatches_ExplicitAcknowledgements_DoNotSendUnacknowledgedRecordsAsGaps()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3)])
        };
        await using Fixture fixture = CreateFixture(connection, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = fixture.Consumer.PollBatchesAsync().GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        var records = new List<ShareBatchRecord<string, string>>();
        foreach (ShareBatchRecord<string, string> record in poll.Current)
        {
            records.Add(record);
        }

        poll.Current.Acknowledge(records[0]);
        poll.Current.Acknowledge(records[2], AcknowledgeType.Reject);

        Dictionary<long, byte> types = ExpandFlushedTypes(FlushBatchAcknowledgements(fixture.Consumer)[new("topic", 0)]);

        // Offset 101 has no disposition yet; a zero type would archive it as a gap.
        await Assert.That(types.Keys.Order()).IsEquivalentTo(new long[] { 100, 102 });
        await Assert.That(types[100]).IsEqualTo((byte)AcknowledgeType.Accept);
        await Assert.That(types[102]).IsEqualTo((byte)AcknowledgeType.Reject);
    }

    private static async Task AssertGapTypes(Dictionary<long, byte> types, AcknowledgeType? deliveredType,
        (long First, long Last)[] gaps, long[]? deliveredOffsets = null)
    {
        var expected = new Dictionary<long, byte>();
        foreach ((long first, long last) in gaps)
        {
            for (long offset = first; offset <= last; offset++)
            {
                expected[offset] = (byte)AcknowledgeType.Gap;
            }
        }

        if (deliveredType is { } type)
        {
            foreach (long offset in deliveredOffsets ?? s_gapResponseDataOffsets)
            {
                expected[offset] = (byte)type;
            }
        }

        await Assert.That(types).IsEquivalentTo(expected);
    }

    private static Dictionary<long, byte> ExpandFlushedTypes(List<AcknowledgementBatchData> batches)
    {
        var types = new Dictionary<long, byte>();
        long previousLast = long.MinValue;
        foreach (AcknowledgementBatchData batch in batches)
        {
            // The broker rejects unordered or overlapping acknowledgement batches.
            if (batch.FirstOffset <= previousLast)
            {
                throw new InvalidOperationException($"Batch at {batch.FirstOffset} overlaps or is unordered.");
            }

            previousLast = batch.LastOffset;
            byte[] expanded = ExpandAcknowledgementTypes(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes).ToArray();
            for (int index = 0; index < expanded.Length; index++)
            {
                types.Add(batch.FirstOffset + index, expanded[index]);
            }
        }

        return types;
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> FlushBatchAcknowledgements(
        KafkaShareConsumer<string, string> consumer)
    {
        return (Dictionary<TopicPartition, List<AcknowledgementBatchData>>)typeof(KafkaShareConsumer<string, string>)
            .GetMethod("FlushAcknowledgements", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [false])!;
    }

    private static ShareFetchResponse CreateGapFetchResponse(GapResponseTail tail = GapResponseTail.None)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var compacted = new RecordBatch
        {
            BaseOffset = 0,
            LastOffsetDelta = 2,
            Records =
            [
                new Record { OffsetDelta = 0, IsKeyNull = true, Value = "new-value"u8.ToArray() },
                new Record { OffsetDelta = 2, IsKeyNull = true, Value = "new-value"u8.ToArray() }
            ]
        })
        {
            compacted.Write(buffer);
        }

        using (var marker = new RecordBatch
        {
            BaseOffset = 3,
            LastOffsetDelta = 0,
            ProducerId = 7,
            ProducerEpoch = 0,
            Attributes = RecordBatchAttributes.IsTransactional | RecordBatchAttributes.IsControlBatch,
            Records =
            [
                // EndTransactionMarker: control key version 0, type 1 (COMMIT).
                new Record { OffsetDelta = 0, Key = new byte[] { 0, 0, 0, 1 }, Value = new byte[] { 0, 0, 0, 0, 0, 0 } }
            ]
        })
        {
            marker.Write(buffer);
        }

        int dataStart = buffer.WrittenCount;
        using (var data = new RecordBatch
        {
            BaseOffset = 4,
            LastOffsetDelta = tail == GapResponseTail.TruncatedRecord ? 1 : 0,
            Records = tail == GapResponseTail.TruncatedRecord
                ?
                [
                    new Record { OffsetDelta = 0, IsKeyNull = true, Value = "new-value"u8.ToArray() },
                    new Record { OffsetDelta = 1, IsKeyNull = true, Value = "new-value"u8.ToArray() }
                ]
                : [new Record { OffsetDelta = 0, IsKeyNull = true, Value = "new-value"u8.ToArray() }]
        })
        {
            data.Write(buffer);
        }

        ReadOnlyMemory<byte> recordBytes = buffer.WrittenMemory;
        if (tail is GapResponseTail.TruncatedRecord or GapResponseTail.TruncatedFirstRecord)
        {
            // Cut the last record's value short and shrink the batch length to match, so the
            // envelope is complete but the declared last record is not.
            const int Cut = 3;
            byte[] bytes = buffer.WrittenSpan[..^Cut].ToArray();
            Span<byte> lengthField = bytes.AsSpan(dataStart + sizeof(long), sizeof(int));
            BinaryPrimitives.WriteInt32BigEndian(lengthField,
                BinaryPrimitives.ReadInt32BigEndian(lengthField) - Cut);
            recordBytes = bytes;
        }
        else if (tail == GapResponseTail.TruncatedBatch)
        {
            int tailStart = buffer.WrittenCount;
            using (var cutBatch = new RecordBatch
            {
                BaseOffset = 5,
                LastOffsetDelta = 1,
                Records =
                [
                    new Record { OffsetDelta = 0, IsKeyNull = true, Value = "new-value"u8.ToArray() },
                    new Record { OffsetDelta = 1, IsKeyNull = true, Value = "new-value"u8.ToArray() }
                ]
            })
            {
                cutBatch.Write(buffer);
            }
            // Keep the base offset and length but cut the body, as the broker does at
            // the response byte limit.
            recordBytes = buffer.WrittenMemory[..(tailStart + (buffer.WrittenCount - tailStart) / 2)];
        }

        return new ShareFetchResponse
        {
            ErrorCode = ErrorCode.None,
            Responses =
            [
                new ShareFetchResponseTopic
                {
                    TopicId = s_topicId,
                    Partitions =
                    [
                        new ShareFetchResponsePartition
                        {
                            PartitionIndex = 0,
                            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                            RecordBytes = recordBytes,
                            AcquiredRecords = [new ShareFetchAcquiredRecords { FirstOffset = 0, LastOffset = 6, DeliveryCount = 1 }]
                        }
                    ]
                }
            ],
            NodeEndpoints = []
        };
    }
}
