using System.Buffers;
using System.Reflection;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using NSubstitute;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareConsumerRecordPoolingTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RawCapture_PreservesNullEmptyAndNonEmptyBytesAcrossBufferGrowth(bool preparationPath)
    {
        var buffer = new ArrayBufferWriter<byte>();
        byte[] largeValue = new byte[16_384];
        Array.Fill(largeValue, (byte)'x');
        using var source = new RecordBatch
        {
            BaseOffset = 17,
            LastOffsetDelta = 2,
            Records =
            [
                new Record { OffsetDelta = 0, IsKeyNull = true, IsValueNull = true },
                new Record { OffsetDelta = 1, Key = ReadOnlyMemory<byte>.Empty, Value = ReadOnlyMemory<byte>.Empty },
                new Record { OffsetDelta = 2, Key = "key"u8.ToArray(), Value = largeValue }
            ]
        };
        source.Write(buffer);
        var options = new ShareConsumerOptions { BootstrapServers = ["localhost:9092"], GroupId = "raw-share" };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadata = new MetadataManager(pool, options.BootstrapServers);
        await using var consumer = new KafkaShareConsumer<string, string>(options, Serializers.String, Serializers.String, pool, metadata);
        var raw = (IRawShareRecordAccessor)consumer;
        raw.EnableRawRecordTracking();
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory,
            AcquiredRecords = [new ShareFetchAcquiredRecords { FirstOffset = 17, LastOffset = 19, DeliveryCount = 1 }]
        };
        var topic = new TopicInfo { Name = "topic", Partitions = [] };
        if (preparationPath)
        {
            var state = new KafkaShareConsumer<string, string>.DeserializerPreparationParserState();
            try
            {
                KafkaShareConsumer<string, string>.PendingDeserializerPreparation? pending = consumer.ParsePartitionRecordsWithPreparation(topic, partition, 3, [], ref state, false, null);
                await Assert.That(pending).IsNull();
            }
            finally
            {
                state.DisposeCurrentBatch();
            }
        }
        else
        {
            MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod("ParsePartitionRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;
            _ = method.Invoke(consumer, [topic, partition, 3]);
        }

        await Assert.That(raw.TryGetRawRecord(new TopicPartitionOffset("topic", 0, 17), out byte[]? nullKey, out byte[]? nullValue)).IsTrue();
        await Assert.That(nullKey).IsNull();
        await Assert.That(nullValue).IsNull();
        await Assert.That(raw.TryGetRawRecord(new TopicPartitionOffset("topic", 0, 18), out byte[]? emptyKey, out byte[]? emptyValue)).IsTrue();
        await Assert.That(emptyKey).IsNotNull();
        await Assert.That(emptyKey!.Length).IsEqualTo(0);
        await Assert.That(emptyValue).IsNotNull();
        await Assert.That(emptyValue!.Length).IsEqualTo(0);
        await Assert.That(raw.TryGetRawRecord(new TopicPartitionOffset("topic", 0, 19), out byte[]? key, out byte[]? value)).IsTrue();
        await Assert.That(key!.AsSpan().SequenceEqual("key"u8)).IsTrue();
        await Assert.That(value!.AsSpan().SequenceEqual(largeValue)).IsTrue();
    }

    [Test]
    public async Task NextPoll_ReusedOwnerRejectsStaleRenewal()
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        ShareConsumeResult<string, ReadOnlyMemory<byte>> original;
        using (consumer.BeginRecordBatchScope())
        {
            original = ParseBorrowedRecords(consumer, "first")[0];
        }

        ShareRecordBatchOwner? owner = original.BatchOwner;
        using (consumer.BeginRecordBatchScope())
        {
            ShareConsumeResult<string, ReadOnlyMemory<byte>> current = ParseBorrowedRecords(consumer, "other")[0];
            await Assert.That(current.BatchOwner).IsSameReferenceAs(owner);
            await Assert.That(original.Topic).IsEqualTo("topic");
            await Assert.That(original.DeliveryCount).IsEqualTo(1);
            await Assert.That(() => consumer.Acknowledge(original, AcknowledgeType.Renew))
                .Throws<InvalidOperationException>();
            await Assert.That(original.AcknowledgeType).IsEqualTo(AcknowledgeType.Accept);
            await Assert.That(System.Text.Encoding.UTF8.GetString(current.Value.Span)).IsEqualTo("other");
            await Assert.That(() => consumer.Acknowledge(current, (AcknowledgeType)255))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(current.BatchOwner).IsSameReferenceAs(owner);
            await Assert.That(current.AcknowledgeType).IsEqualTo(AcknowledgeType.Accept);
            consumer.Acknowledge(current, AcknowledgeType.Renew);
        }
    }

    [Test]
    public async Task ParsePartitionRecords_TwoBatches_PreservesBorrowedValuesAndHeaders()
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> records = ParseBorrowedRecords(consumer, "first", "other");

        await Assert.That(records.Count).IsEqualTo(2);
        await Assert.That(System.Text.Encoding.UTF8.GetString(records[0].Value.Span)).IsEqualTo("first");
        await Assert.That(System.Text.Encoding.UTF8.GetString(records[0].Headers[0].Value.Span)).IsEqualTo("first");
        await Assert.That(System.Text.Encoding.UTF8.GetString(records[1].Value.Span)).IsEqualTo("other");
    }

    [Test]
    [Arguments(false, 3)]
    [Arguments(true, 3)]
    [Arguments(false, 70)]
    [Arguments(true, 70)]
    public async Task ParsePartitionRecords_FetchTruncatedLastBatch_DeliversCompleteBatches(
        bool prepared, int retainedTailBytes)
    {
        // A broker fills ShareFetch responses up to the byte limit and can cut the last batch
        // anywhere: inside its records or just after its header. Only complete batches are acquired.
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        var buffer = new ArrayBufferWriter<byte>();
        for (int offset = 0; offset < 2; offset++)
        {
            using var batch = new RecordBatch
            {
                BaseOffset = offset,
                Records = [new Record { IsKeyNull = true, Value = new byte[128] }]
            };
            batch.Write(buffer);
        }

        int completeBatchLength = buffer.WrittenCount / 2;
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory[..(completeBatchLength + retainedTailBytes)],
            AcquiredRecords = [new ShareFetchAcquiredRecords { FirstOffset = 0, LastOffset = 0, DeliveryCount = 1 }]
        };
        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> records = ParsePartition(consumer, partition, prepared);

        await Assert.That(records.Count).IsEqualTo(1);
        await Assert.That(records[0].Offset).IsEqualTo(0L);
        await Assert.That(records[0].Value.Length).IsEqualTo(128);
    }

    [Test]
    [Arguments(3)]
    [Arguments(70)]
    public async Task TryReadBatch_FetchTruncatedLastBatch_StopsAfterCompleteBatches(int retainedTailBytes)
    {
        // PollBatchesAsync reads whole batches from the same ShareFetch records, so the tail the
        // broker cut at the response byte limit must end the partition, not fail the poll.
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        var buffer = new ArrayBufferWriter<byte>();
        for (int offset = 0; offset < 2; offset++)
        {
            using var batch = new RecordBatch
            {
                BaseOffset = offset,
                Records = [new Record { IsKeyNull = true, Value = new byte[128] }]
            };
            batch.Write(buffer);
        }

        int completeBatchLength = buffer.WrittenCount / 2;
        ReadOnlyMemory<byte> bytes = buffer.WrittenMemory[..(completeBatchLength + retainedTailBytes)];
        MethodInfo tryReadBatch = typeof(KafkaShareConsumer<string, ReadOnlyMemory<byte>>).GetMethod(
            "TryReadBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;

        object?[] first = [bytes, 0, null, null];
        bool readFirst = (bool)tryReadBatch.Invoke(consumer, first)!;
        using var firstBatch = (RecordBatch?)first[2];
        object?[] tail = [bytes, first[1], null, null];
        bool readTail = (bool)tryReadBatch.Invoke(consumer, tail)!;

        await Assert.That(readFirst).IsTrue();
        await Assert.That(firstBatch!.BaseOffset).IsEqualTo(0L);
        await Assert.That((int)first[1]!).IsEqualTo(completeBatchLength);
        await Assert.That(readTail).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompletedParsing_ReleasesMaterializedRecordsButRetainsPayload(bool prepared)
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> records = ParseBorrowedRecords(consumer, prepared, "first", "other");

        for (int index = 0; index < records.Count; index++)
        {
            ShareRecordBatchOwner owner = records[index].BatchOwner!;
            object? batch = typeof(ShareRecordBatchOwner)
                .GetField("_batchStorage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);
            await Assert.That(batch).IsNull();
            string expected = index == 0 ? "first" : "other";
            await Assert.That(System.Text.Encoding.UTF8.GetString(records[index].Value.Span)).IsEqualTo(expected);
            await Assert.That(System.Text.Encoding.UTF8.GetString(records[index].Headers[0].Value.Span)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Dispose_ReturnsCachedPayloadsAfterResubscription()
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using (consumer.BeginRecordBatchScope())
        {
            _ = ParseBorrowedRecords(consumer, "first");
        }

        using (consumer.BeginRecordBatchScope())
        {
        }

        var pool = (ShareRecordBufferPool)consumer.GetType()
            .GetField("_recordBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        await Assert.That(pool.RetainedBytes).IsGreaterThan(0);
        consumer.Subscribe("topic");
        using (consumer.BeginRecordBatchScope())
        {
            _ = ParseBorrowedRecords(consumer, "other");
        }

        await consumer.DisposeAsync();
        await Assert.That(pool.RetainedBytes).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RenewedReplay_TerminalAcknowledgement_KeepsPayloadUntilNextPoll(bool exhaustGeneration)
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        ShareConsumeResult<string, ReadOnlyMemory<byte>> record;
        using (consumer.BeginRecordBatchScope())
        {
            record = ParseBorrowedRecords(consumer, "first")[0];
        }
        // Consuming a single record disposes its iterator before acknowledging it.
        consumer.Acknowledge(record, AcknowledgeType.Renew);
        ApplyPendingAcknowledgements(consumer);

        MethodInfo getActive = consumer.GetType().GetMethod("GetActiveRenewedRecords",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int round = 0; round < 4; round++)
        {
            if (exhaustGeneration && round == 1)
            {
                ShareRecordBatchOwner owner = record.BatchOwner!;
                typeof(ShareRecordBatchOwner).GetProperty("Generation",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(owner, ShareRecordBatchOwner.MaximumGeneration);
                record.AttachBatchOwner(owner);
            }

            using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope poll = consumer.BeginRecordBatchScope();
            await Assert.That(() => record.BatchOwner).Throws<InvalidOperationException>();
            var replay = (List<ShareConsumeResult<string, ReadOnlyMemory<byte>>>)getActive.Invoke(consumer,
                [new HashSet<TopicPartition> { new("topic", 0) }, 10])!;
            await Assert.That(replay[0]).IsSameReferenceAs(record);
            await Assert.That(record.BatchOwner).IsNotNull();
            await Assert.That(System.Text.Encoding.UTF8.GetString(record.Value.Span)).IsEqualTo("first");
            consumer.Acknowledge(record, AcknowledgeType.Renew);
            ApplyPendingAcknowledgements(consumer);
        }

        KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope replayScope = consumer.BeginRecordBatchScope();
        var buffers = (ShareRecordBufferPool)consumer.GetType()
            .GetField("_recordBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        int returnedBeforeScopeEnd;
        int returnedAtScopeEnd;
        string payload;
        try
        {
            var replay = (List<ShareConsumeResult<string, ReadOnlyMemory<byte>>>)getActive.Invoke(consumer,
                [new HashSet<TopicPartition> { new("topic", 0) }, 10])!;
            await Assert.That(replay[0]).IsSameReferenceAs(record);
            try
            {
                consumer.Acknowledge(replay[0], AcknowledgeType.Accept);
                ApplyPendingAcknowledgements(consumer);
                payload = System.Text.Encoding.UTF8.GetString(replay[0].Value.Span);
            }
            finally
            {
                returnedBeforeScopeEnd = buffers.RetainedBytes;
            }
        }
        finally
        {
            replayScope.Dispose();
            using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope nextPoll = consumer.BeginRecordBatchScope();
            returnedAtScopeEnd = buffers.RetainedBytes;
        }

        await Assert.That(payload).IsEqualTo("first");
        await Assert.That(returnedBeforeScopeEnd).IsEqualTo(0);
        await Assert.That(returnedAtScopeEnd).IsGreaterThan(0);
        await Assert.That(record.Topic).IsEqualTo("topic");
    }

    [Test]
    public async Task RenewAfterNextPollStarts_ThrowsWithoutQueueingAcknowledgement()
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        ShareConsumeResult<string, ReadOnlyMemory<byte>> record;
        using (consumer.BeginRecordBatchScope())
        {
            record = ParseBorrowedRecords(consumer, "first")[0];
        }

        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope nextPoll = consumer.BeginRecordBatchScope();

        await Assert.That(() => consumer.Acknowledge(record, AcknowledgeType.Renew))
            .Throws<InvalidOperationException>();
        var tracker = (AcknowledgementTracker)consumer.GetType()
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        await Assert.That(tracker.HasPending).IsFalse();
    }

    private static void ApplyPendingAcknowledgements(KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer)
    {
        MethodInfo method = consumer.GetType().GetMethod("ApplySuccessfulAcknowledgements",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tracker = (AcknowledgementTracker)consumer.GetType()
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        method.Invoke(consumer, [tracker.Flush(), 0L]);
    }

    private static KafkaShareConsumer<string, ReadOnlyMemory<byte>> CreateBorrowedConsumer(
        out MetadataManager metadata, IDeserializer<ReadOnlyMemory<byte>>? valueDeserializer = null)
    {
        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-borrowed-records",
            AcknowledgementMode = ShareAcknowledgementMode.Explicit
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        metadata = new MetadataManager(pool, options.BootstrapServers);
        return new KafkaShareConsumer<string, ReadOnlyMemory<byte>>(
            options, Serializers.String, valueDeserializer ?? Serializers.RawBytes, pool, metadata);
    }

    private static List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> ParseBorrowedRecords(
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer, params string[] values)
    {
        return ParseBorrowedRecords(consumer, false, values);
    }

    private static List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> ParseBorrowedRecords(
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer, bool prepared, params string[] values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        for (int offset = 0; offset < values.Length; offset++)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(values[offset]);
            using var batch = new RecordBatch
            {
                BaseOffset = offset,
                Records = [new Record
                {
                    IsKeyNull = true,
                    Value = payload,
                    Headers = [new Header("test", payload)],
                    HeaderCount = 1
                }]
            };
            batch.Write(buffer);
        }

        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory,
            AcquiredRecords = [new ShareFetchAcquiredRecords
            {
                FirstOffset = 0,
                LastOffset = values.Length - 1,
                DeliveryCount = 1
            }]
        };
        return ParsePartition(consumer, partition, prepared, values.Length);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParsePartitionRecords_CorruptRecordPastPollBudget_DeliversBudgetWithoutThrowing(bool prepared)
    {
        // Each poll parses only the records its budget can deliver, so corruption after them
        // surfaces when a poll reaches it, not earlier.
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        ShareFetchResponsePartition partition = CreateNullRecordPartition(4, corruptRecord: 2, acquiredOffsets: [0, 1, 2, 3]);

        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> records = ParsePartition(consumer, partition, prepared, maxRecords: 2);

        await Assert.That(records.Count).IsEqualTo(2);
        await Assert.That(records[0].Offset).IsEqualTo(0L);
        await Assert.That(records[1].Offset).IsEqualTo(1L);
        Exception? thrown = null;
        try
        {
            _ = ParsePartition(consumer, partition, prepared, maxRecords: 3);
        }
        catch (Exception exception)
        {
            thrown = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
        }

        await Assert.That(thrown).IsTypeOf<MalformedProtocolDataException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParsePartitionRecords_DeserializationFailureBeforeCorruptRecordInWindow_ReportsTheFailure(bool prepared)
    {
        // The window parse reads ahead of the deserializer. Corruption it finds there must not hide an
        // earlier deserialization failure, which the caller can reject or release.
        IDeserializer<ReadOnlyMemory<byte>> valueDeserializer = Substitute.For<IDeserializer<ReadOnlyMemory<byte>>>();
        valueDeserializer.Deserialize(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<SerializationContext>())
            .Returns(_ => throw new InvalidOperationException("Deserializer failure"));
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata, valueDeserializer);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();

        var buffer = new ArrayBufferWriter<byte>();
        using (var batch = new RecordBatch
        {
            BaseOffset = 0,
            Records =
            [
                new Record { IsKeyNull = true, IsValueNull = true },
                new Record { OffsetDelta = 1, IsKeyNull = true, Value = "failure"u8.ToArray() },
                new Record { OffsetDelta = 2, IsKeyNull = true, IsValueNull = true }
            ]
        })
        {
            batch.Write(buffer);
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        bytes[^1] = 0x01; // the last record's header count becomes -1
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = bytes,
            AcquiredRecords = [new ShareFetchAcquiredRecords { FirstOffset = 0, LastOffset = 2, DeliveryCount = 1 }]
        };

        Exception? thrown = null;
        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>>? records = null;
        try
        {
            records = ParsePartition(consumer, partition, prepared, maxRecords: 3);
        }
        catch (Exception exception)
        {
            thrown = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
        }

        if (prepared)
        {
            // The preparation-aware parser leaves the failure for the poll to throw after its records.
            await Assert.That(thrown).IsNull();
            await Assert.That(records!.Count).IsEqualTo(1);
            await Assert.That(records[0].Offset).IsEqualTo(0L);
            thrown = (Exception?)typeof(KafkaShareConsumer<string, ReadOnlyMemory<byte>>)
                .GetField("_deserializationFailure", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer);
        }

        await Assert.That(thrown).IsTypeOf<Dekaf.Errors.RecordDeserializationException>();
        await Assert.That(((Dekaf.Errors.RecordDeserializationException)thrown!).Offset).IsEqualTo(1L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParsePartitionRecords_UnacquiredRecordsExtendTheParseWindow(bool prepared)
    {
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        using KafkaShareConsumer<string, ReadOnlyMemory<byte>>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        ShareFetchResponsePartition partition = CreateNullRecordPartition(6, corruptRecord: -1, acquiredOffsets: [0, 4, 5]);

        List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> records = ParsePartition(consumer, partition, prepared, maxRecords: 2);

        await Assert.That(records.Count).IsEqualTo(2);
        await Assert.That(records[0].Offset).IsEqualTo(0L);
        await Assert.That(records[1].Offset).IsEqualTo(4L);
        await Assert.That(records[1].DeliveryCount).IsEqualTo(5);
    }

    // One batch of null-key, null-value records at offsets 0..count-1. corruptRecord gets an invalid
    // header count inside a complete body; each acquired offset is its own range with delivery count offset + 1.
    private static ShareFetchResponsePartition CreateNullRecordPartition(int count, int corruptRecord, long[] acquiredOffsets)
    {
        var records = new Record[count];
        for (int index = 0; index < count; index++)
        {
            records[index] = new Record { OffsetDelta = index, IsKeyNull = true, IsValueNull = true };
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var batch = new RecordBatch { BaseOffset = 0, Records = records })
        {
            batch.Write(buffer);
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        const int RecordSize = 7; // length varint + six body bytes
        if (bytes.Length != 61 + count * RecordSize)
        {
            throw new InvalidOperationException("Unexpected record encoding.");
        }

        if (corruptRecord >= 0)
        {
            bytes[61 + corruptRecord * RecordSize + RecordSize - 1] = 0x01; // header count -1
        }

        var acquired = new ShareFetchAcquiredRecords[acquiredOffsets.Length];
        for (int index = 0; index < acquired.Length; index++)
        {
            long offset = acquiredOffsets[index];
            acquired[index] = new ShareFetchAcquiredRecords { FirstOffset = offset, LastOffset = offset, DeliveryCount = (short)(offset + 1) };
        }

        return new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = bytes,
            AcquiredRecords = acquired
        };
    }

    private static List<ShareConsumeResult<string, ReadOnlyMemory<byte>>> ParsePartition(
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer, ShareFetchResponsePartition partition,
        bool prepared, int maxRecords = 2)
    {
        var topic = new TopicInfo { Name = "topic", Partitions = [] };
        if (prepared)
        {
            var records = new List<ShareConsumeResult<string, ReadOnlyMemory<byte>>>();
            var state = new KafkaShareConsumer<string, ReadOnlyMemory<byte>>.DeserializerPreparationParserState();
            try
            {
                if (consumer.ParsePartitionRecordsWithPreparation(topic, partition, maxRecords,
                    records, ref state, false, null) is not null)
                {
                    throw new InvalidOperationException("The raw deserializer must not require preparation.");
                }

                return records;
            }
            finally
            {
                state.DisposeCurrentBatch();
            }
        }

        MethodInfo parse = typeof(KafkaShareConsumer<string, ReadOnlyMemory<byte>>).GetMethod(
            "ParsePartitionRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (List<ShareConsumeResult<string, ReadOnlyMemory<byte>>>)parse.Invoke(consumer,
            [topic, partition, maxRecords])!;
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    // RecordBatch.Begin/EndTrackingPoolReturnsForCurrentThread is a process-wide single-owner tracker.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    public async Task ParsePartitionRecords_DeserializerThrows_ReturnsBatchToPool(int successfulRecords)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var source = new RecordBatch
        {
            BaseOffset = 17,
            Records =
            [
                new Record { IsKeyNull = true, Value = "first"u8.ToArray() },
                new Record { OffsetDelta = 1, IsKeyNull = true, Value = "second"u8.ToArray() }
            ]
        };
        source.Write(buffer);

        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-pooling-test"
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        IDeserializer<string> valueDeserializer = Substitute.For<IDeserializer<string>>();
        int calls = 0;
        valueDeserializer.Deserialize(
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<SerializationContext>())
            .Returns(_ => calls++ < successfulRecords ? "value"
                : throw new InvalidOperationException("Deserializer failure"));
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            Serializers.String,
            valueDeserializer,
            pool,
            metadataManager);

        MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod(
            "ParsePartitionRecords",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        TargetInvocationException? thrown = null;
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        int returnedBatchCount;
        try
        {
            method.Invoke(consumer,
            [
                new TopicInfo { Name = "topic", Partitions = [] },
                new ShareFetchResponsePartition
                {
                    PartitionIndex = 0,
                    CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                    RecordBytes = buffer.WrittenMemory,
                    AcquiredRecords =
                    [
                        new ShareFetchAcquiredRecords
                        {
                            FirstOffset = 17,
                            LastOffset = 18,
                            DeliveryCount = 1
                        }
                    ]
                },
                2
            ]);
        }
        catch (TargetInvocationException exception)
        {
            thrown = exception;
        }
        finally
        {
            returnedBatchCount = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(thrown?.InnerException).IsTypeOf<Dekaf.Errors.RecordDeserializationException>();
        await Assert.That(returnedBatchCount).IsEqualTo(1);
    }

    [Test]
    // RecordBatch.Begin/EndTrackingPoolReturnsForCurrentThread is a process-wide single-owner tracker.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    public async Task ParsePartitionRecords_LaterBatchFails_ReleasesUndisclosedOwnersOnly()
    {
        IDeserializer<ReadOnlyMemory<byte>> valueDeserializer = Substitute.For<IDeserializer<ReadOnlyMemory<byte>>>();
        valueDeserializer.Deserialize(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<SerializationContext>())
            .Returns(call => call.ArgAt<ReadOnlyMemory<byte>>(0).Span.SequenceEqual("failure"u8)
                ? throw new InvalidOperationException("Deserializer failure")
                : call.ArgAt<ReadOnlyMemory<byte>>(0));
        KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumer = CreateBorrowedConsumer(out MetadataManager metadata, valueDeserializer);
        await using MetadataManager metadataScope = metadata;
        await using KafkaShareConsumer<string, ReadOnlyMemory<byte>> consumerScope = consumer;
        ShareConsumeResult<string, ReadOnlyMemory<byte>> delivered = ParseBorrowedRecords(consumer, "retained")[0];

        TargetInvocationException? thrown = null;
        int failedCallReturns;
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        try
        {
            ParseBorrowedRecords(consumer, "first", "failure");
        }
        catch (TargetInvocationException exception)
        {
            thrown = exception;
        }
        finally
        {
            failedCallReturns = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(thrown?.InnerException).IsTypeOf<Dekaf.Errors.RecordDeserializationException>();
        await Assert.That(failedCallReturns).IsEqualTo(2);
        await Assert.That(System.Text.Encoding.UTF8.GetString(delivered.Value.Span)).IsEqualTo("retained");
        await Assert.That(System.Text.Encoding.UTF8.GetString(delivered.Headers[0].Value.Span)).IsEqualTo("retained");

        var buffers = (ShareRecordBufferPool)consumer.GetType()
            .GetField("_recordBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        int cachedBeforeNextPoll = buffers.RetainedBytes;
        using (consumer.BeginRecordBatchScope())
        {
        }

        await Assert.That(buffers.RetainedBytes).IsGreaterThan(cachedBeforeNextPoll);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParsePartitionRecords_RecordHeaderDecoratorsShareOneMaterialization(bool borrowed)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var source = new RecordBatch
        {
            BaseOffset = 17,
            Records =
            [
                new Record
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = [new Header("trace-id", "abc"u8.ToArray())],
                    HeaderCount = 1
                }
            ]
        };
        source.Write(buffer);

        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-header-materialization-test"
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        var keyDeserializer = new HeaderMutatingStringDeserializer(addMarker: true);
        var valueDeserializer = new HeaderMutatingStringDeserializer(addMarker: false);
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            keyDeserializer,
            valueDeserializer,
            pool,
            metadataManager);
        ShareFetchResponsePartition partition = CreatePartition(buffer.WrittenMemory);
        if (borrowed)
        {
            int position = 0;
            using ShareConsumeBatch<string, string> batch = await consumer.ParseRecordBatchAsync(
                new TopicPartition("topic", 0), ReadNextBatch(buffer.WrittenMemory, ref position),
                partition.AcquiredRecords, 1, default);
            ShareConsumeBatch<string, string>.Enumerator records = batch.GetEnumerator();
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(records.Current.Headers.Count).IsEqualTo(1);
        }
        else
        {
            MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod(
                "ParsePartitionRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;
            _ = method.Invoke(consumer, [new TopicInfo { Name = "topic", Partitions = [] }, partition, 1]);
        }

        await Assert.That(keyDeserializer.HeaderCount).IsEqualTo(1);
        await Assert.That(valueDeserializer.HeaderCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ParsePartitionRecords_ReentrantConsumerPreservesOuterRecordContext(bool outerPrepared, bool nestedPrepared)
    {
        var nestedBuffer = new ArrayBufferWriter<byte>();
        using var nestedBatch = new RecordBatch
        {
            BaseOffset = 17,
            Records =
            [
                new Record
                {
                    Key = "nested-key"u8.ToArray(),
                    Value = "nested-value"u8.ToArray(),
                    Headers = [new Header("record-id", "nested"u8.ToArray())],
                    HeaderCount = 1
                }
            ]
        };
        nestedBatch.Write(nestedBuffer);

        var outerBuffer = new ArrayBufferWriter<byte>();
        using var outerBatch = new RecordBatch
        {
            BaseOffset = 17,
            Records =
            [
                new Record
                {
                    Key = "outer-key"u8.ToArray(),
                    Value = "outer-value"u8.ToArray(),
                    Headers = [new Header("record-id", "outer"u8.ToArray())],
                    HeaderCount = 1
                }
            ]
        };
        outerBatch.Write(outerBuffer);

        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-header-reentrancy-test"
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        var nestedValueDeserializer = new HeaderValueCapturingStringDeserializer();
        await using var nestedConsumer = new KafkaShareConsumer<string, string>(
            options,
            Serializers.String,
            nestedValueDeserializer,
            pool,
            metadataManager);
        MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod(
            "ParsePartitionRecords",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var outerTopic = new TopicInfo { Name = "outer-topic", Partitions = [] };
        var nestedTopic = new TopicInfo { Name = "nested-topic", Partitions = [] };
        ShareFetchResponsePartition nestedPartition = CreatePartition(nestedBuffer.WrittenMemory);
        var outerValueDeserializer = new HeaderValueCapturingStringDeserializer();
        var outerKeyDeserializer = new CallbackStringDeserializer(() =>
            Parse(nestedConsumer, nestedTopic, nestedPartition, nestedPrepared));
        await using var outerConsumer = new KafkaShareConsumer<string, string>(
            options,
            outerKeyDeserializer,
            outerValueDeserializer,
            pool,
            metadataManager);

        Parse(outerConsumer, outerTopic, CreatePartition(outerBuffer.WrittenMemory), outerPrepared);

        await Assert.That(nestedValueDeserializer.HeaderValue).IsEqualTo("nested");
        await Assert.That(outerValueDeserializer.HeaderValue).IsEqualTo("outer");
        await Assert.That(nestedValueDeserializer.Topic).IsEqualTo("nested-topic");
        await Assert.That(outerValueDeserializer.Topic).IsEqualTo("outer-topic");

        void Parse(KafkaShareConsumer<string, string> consumer, TopicInfo topic,
            ShareFetchResponsePartition partition, bool prepared)
        {
            if (!prepared)
            {
                _ = method.Invoke(consumer, [topic, partition, 1]);
                return;
            }

            var state = new KafkaShareConsumer<string, string>.DeserializerPreparationParserState();
            try
            {
                if (consumer.ParsePartitionRecordsWithPreparation(topic, partition, 1, [], ref state, false, null) is not null)
                {
                    throw new InvalidOperationException("The test deserializers must complete synchronously.");
                }
            }
            finally
            {
                state.DisposeCurrentBatch();
            }
        }
    }

    [Test]
    // RecordBatch.Begin/EndTrackingPoolReturnsForCurrentThread is a process-wide single-owner tracker.
    [NotInParallel("RecordBatchPoolReturnTracking")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParsePartitionRecords_ColdHeaderPreparers_ParseEachBatchOnce(bool borrowed)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var warmBatch = new RecordBatch
        {
            BaseOffset = 17,
            Records =
            [
                new Record
                {
                    IsKeyNull = true,
                    Value = "warm"u8.ToArray()
                }
            ]
        };
        warmBatch.Write(buffer);

        using var coldBatch = new RecordBatch
        {
            BaseOffset = 18,
            Records =
            [
                new Record
                {
                    IsKeyNull = true,
                    Value = "first"u8.ToArray(),
                    Headers = [new Header("schema-guid", "identity-a"u8.ToArray())],
                    HeaderCount = 1
                },
                new Record
                {
                    OffsetDelta = 1,
                    IsKeyNull = true,
                    Value = "second"u8.ToArray(),
                    Headers = [new Header("schema-guid", "identity-b"u8.ToArray())],
                    HeaderCount = 1
                }
            ]
        };
        coldBatch.Write(buffer);

        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-header-preparer-test"
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        var valueDeserializer = new ColdHeaderPreparer();
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            Serializers.String,
            valueDeserializer,
            pool,
            metadataManager);
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory,
            AcquiredRecords =
            [
                new ShareFetchAcquiredRecords
                {
                    FirstOffset = 17,
                    LastOffset = 19,
                    DeliveryCount = 1
                }
            ]
        };
        var results = new List<ShareConsumeResult<string, string>>();
        var topicInfo = new TopicInfo { Name = "topic", Partitions = [] };
        var parserState = new KafkaShareConsumer<string, string>.DeserializerPreparationParserState();

        KafkaShareConsumer<string, string>.RecordBatchScope recordScope = consumer.BeginRecordBatchScope();
        RecordBatch.BeginTrackingPoolReturnsForCurrentThread();
        int returnedBatchCount;
        try
        {
            if (borrowed)
            {
                int position = 0;
                while (position < buffer.WrittenCount)
                {
                    using ShareConsumeBatch<string, string> batch = await consumer.ParseRecordBatchAsync(
                        new TopicPartition("topic", 0), ReadNextBatch(buffer.WrittenMemory, ref position),
                        partition.AcquiredRecords, 3, default);
                    foreach (ShareBatchRecord<string, string> record in batch)
                    {
                        results.Add(new ShareConsumeResult<string, string>
                        {
                            Topic = record.Topic,
                            Partition = record.Partition,
                            Offset = record.Offset,
                            Value = record.Value,
                            DeliveryCount = record.DeliveryCount
                        });
                    }
                }
            }
            else
            {
                KafkaShareConsumer<string, string>.PendingDeserializerPreparation? firstPreparation = consumer.ParsePartitionRecordsWithPreparation(
                    topicInfo, partition, 3, results, ref parserState, false, null);
                await consumer.PrepareDeserializerAsync(firstPreparation!, CancellationToken.None);

                KafkaShareConsumer<string, string>.PendingDeserializerPreparation? secondPreparation = consumer.ParsePartitionRecordsWithPreparation(
                    topicInfo, partition, 3, results, ref parserState, false, null);
                await consumer.PrepareDeserializerAsync(secondPreparation!, CancellationToken.None);

                KafkaShareConsumer<string, string>.PendingDeserializerPreparation? finalPreparation = consumer.ParsePartitionRecordsWithPreparation(
                    topicInfo, partition, 3, results, ref parserState, false, null);
                await Assert.That(finalPreparation).IsNull();
            }
        }
        finally
        {
            parserState.DisposeCurrentBatch();
            recordScope.Dispose();
            using KafkaShareConsumer<string, string>.RecordBatchScope nextPoll = consumer.BeginRecordBatchScope();
            returnedBatchCount = RecordBatch.EndTrackingPoolReturnsForCurrentThread();
        }

        await Assert.That(returnedBatchCount).IsEqualTo(2);
        await Assert.That(valueDeserializer.PrepareCalls).IsEqualTo(2);
        await Assert.That(valueDeserializer.WarmDeserializeCalls).IsEqualTo(1);
        await Assert.That(results.Count).IsEqualTo(3);
        await Assert.That(results[0].Value).IsEqualTo("warm");
        await Assert.That(results[1].Value).IsEqualTo("first");
        await Assert.That(results[2].Value).IsEqualTo("second");
    }

    private static RecordBatch ReadNextBatch(ReadOnlyMemory<byte> bytes, ref int position)
    {
        var reader = new KafkaProtocolReader(bytes[position..]);
        var batch = RecordBatch.Read(ref reader);
        position += (int)reader.Consumed;
        return batch;
    }

    private sealed class ColdHeaderPreparer :
        IDeserializer<string>,
        IAsyncDeserializerPreparer<string>,
        IRecordHeaderAsyncDeserializerPreparer<string>,
        IRecordHeaderRoutingProvider
    {
        private bool _firstPrepared;
        private bool _secondPrepared;

        internal int PrepareCalls
        {
            get; private set;
        }
        internal int WarmDeserializeCalls
        {
            get; private set;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            throw new InvalidOperationException("The header-aware path must be used.");
        }

        public bool TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            out string value)
        {
            throw new InvalidOperationException("The header-aware path must be used.");
        }

        public ValueTask PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The header-aware path must be used.");
        }

        bool IRecordHeaderAsyncDeserializerPreparer<string>.TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            in RecordHeaderRoutingLookup headers,
            out string value)
        {
            if (data.Span.SequenceEqual("warm"u8))
            {
                WarmDeserializeCalls++;
                value = "warm";
                return true;
            }

            bool prepared = data.Span.SequenceEqual("first"u8)
                ? _firstPrepared
                : _secondPrepared;
            if (!prepared)
            {
                value = string.Empty;
                return false;
            }

            value = System.Text.Encoding.UTF8.GetString(data.Span);
            return true;
        }

        ValueTask IRecordHeaderAsyncDeserializerPreparer<string>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            RecordHeaderRoutingLookup headers,
            CancellationToken cancellationToken)
        {
            if (!headers.TryGetLast("schema-guid", out Header header))
            {
                throw new InvalidOperationException("Durable identity header was not available.");
            }

            if (header.Value.Span.SequenceEqual("identity-a"u8))
            {
                _firstPrepared = true;
            }
            else if (header.Value.Span.SequenceEqual("identity-b"u8))
            {
                _secondPrepared = true;
            }
            else
            {
                throw new InvalidOperationException("Unexpected identity header.");
            }

            PrepareCalls++;
            return ValueTask.CompletedTask;
        }

        void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
        {
            names.Add("schema-guid");
        }
    }

    private sealed class HeaderMutatingStringDeserializer(bool addMarker) :
        IDeserializer<string>,
        IRecordHeaderDeserializer
    {
        public bool ConsumesRecordHeaders => true;

        internal int HeaderCount
        {
            get; private set;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            HeaderCount = context.Headers?.Count ?? 0;
            if (addMarker)
            {
                context.Headers!.Add("key-visited", Array.Empty<byte>());
            }

            return System.Text.Encoding.UTF8.GetString(data.Span);
        }
    }

    private static ShareFetchResponsePartition CreatePartition(ReadOnlyMemory<byte> recordBytes)
    {
        return new()
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = recordBytes,
            AcquiredRecords =
            [
                new ShareFetchAcquiredRecords
                {
                    FirstOffset = 17,
                    LastOffset = 17,
                    DeliveryCount = 1
                }
            ]
        };
    }

    private sealed class HeaderValueCapturingStringDeserializer :
        IDeserializer<string>,
        IRecordHeaderDeserializer
    {
        public bool ConsumesRecordHeaders => true;

        internal string? HeaderValue
        {
            get; private set;
        }
        internal string? Topic
        {
            get; private set;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            Topic = context.Topic;
            HeaderValue = context.Headers?[0].GetValueAsString();
            return System.Text.Encoding.UTF8.GetString(data.Span);
        }
    }

    private sealed class CallbackStringDeserializer(Action callback) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            callback();
            return System.Text.Encoding.UTF8.GetString(data.Span);
        }
    }

    [Test]
    [Arguments(false, 4 * 1024)]
    [Arguments(true, 4 * 1024)]
    [Arguments(false, 64 * 1024 * 1024)]
    [Arguments(true, 64 * 1024 * 1024)]
    public async Task Parse_WindowStopsReadingBatchesAtTheDecompressedLimit(bool preparationPath, int limit)
    {
        // Three gzip batches of one 3 KiB record: each fits a 4 KiB limit, and so does no pair.
        var buffer = new ArrayBufferWriter<byte>();
        for (int index = 0; index < 3; index++)
        {
            using var source = new RecordBatch
            {
                BaseOffset = 17 + index,
                LastOffsetDelta = 0,
                Records = [new Record { OffsetDelta = 0, IsKeyNull = true, Value = new byte[3 * 1024] }]
            };
            source.Write(buffer, CompressionType.Gzip);
        }

        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "window-share",
            MaxDecompressedBatchBytes = limit
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadata = new MetadataManager(pool, options.BootstrapServers);
        await using var consumer = new KafkaShareConsumer<string, string>(options, Serializers.String, Serializers.String, pool, metadata);
        var partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory,
            AcquiredRecords = [new ShareFetchAcquiredRecords { FirstOffset = 17, LastOffset = 19, DeliveryCount = 1 }]
        };
        var topic = new TopicInfo { Name = "topic", Partitions = [] };
        int parsed;
        if (preparationPath)
        {
            var state = new KafkaShareConsumer<string, string>.DeserializerPreparationParserState();
            List<ShareConsumeResult<string, string>> results = [];
            try
            {
                _ = consumer.ParsePartitionRecordsWithPreparation(topic, partition, 500, results, ref state, false, null);
                parsed = results.Count;
            }
            finally
            {
                state.DisposeCurrentBatch();
            }
        }
        else
        {
            MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod("ParsePartitionRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;
            parsed = ((List<ShareConsumeResult<string, string>>)method.Invoke(consumer, [topic, partition, 500])!).Count;
        }

        // A window holds at most a limit's worth of decompressed data past its first batch.
        if (limit == 4 * 1024)
        {
            await Assert.That(parsed).IsBetween(1, 2);
        }
        else
        {
            await Assert.That(parsed).IsEqualTo(3);
        }
    }
}
