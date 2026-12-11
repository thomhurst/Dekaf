using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using Dekaf.Compression;
using Dekaf.Compression.Brotli;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// A fetched batch that is small on the wire but decompresses to far more than the consumer allows
/// must fail its partition without the consumer allocating the decompressed size.
/// </summary>
[NotInParallel]
public sealed class DecompressedBatchLimitTests
{
    private const int Limit = 1024 * 1024;

    // The writer lends up to 64 KiB past its limit to honour a codec's size hint.
    private const int SizeHintSlack = 64 * 1024;

    private const long BaseOffset = 42;

    [Test]
    [Arguments(CompressionType.Gzip)]
    [Arguments(CompressionType.Snappy)]
    [Arguments(CompressionType.Lz4)]
    [Arguments(CompressionType.Zstd)]
    [Arguments(CompressionType.Brotli)]
    public async Task Read_BatchDecompressingPastTheLimit_FailsWithoutAllocatingPastTheLimit(CompressionType type)
    {
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] batch = CreateBatch(Compress(codecs, type, new byte[8 * Limit]), type);
        var pool = new RecordingArrayPool();

        Exception? thrown = null;
        try
        {
            var reader = new KafkaProtocolReader(batch);
            using var read = RecordBatch.ReadForShareConsumer(ref reader, codecs, pool, Limit);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown).IsTypeOf<DecompressedBatchTooLargeException>();
        var tooLarge = (DecompressedBatchTooLargeException)thrown!;
        await Assert.That(tooLarge.BaseOffset).IsEqualTo(BaseOffset);
        await Assert.That(tooLarge.MaxDecompressedBatchBytes).IsEqualTo(Limit);
        await Assert.That(tooLarge.IsRetriable).IsFalse();
        await Assert.That(pool.LargestRent).IsLessThanOrEqualTo(Limit + SizeHintSlack);
        await Assert.That(pool.Outstanding).IsEqualTo(0);
    }

    [Test]
    public async Task Read_RawSnappyBlockDeclaringMoreThanTheLimit_FailsBeforeAllocatingIt()
    {
        // A raw Snappy block states its decompressed length up front; the decoder asks for all of it at once.
        byte[] original = new byte[8 * Limit];
        byte[] compressed = new byte[Snappier.Snappy.GetMaxCompressedLength(original.Length)];
        int compressedLength = Snappier.Snappy.Compress(original, compressed);
        byte[] batch = CreateBatch(compressed.AsSpan(0, compressedLength).ToArray(), CompressionType.Snappy);
        var pool = new RecordingArrayPool();

        Exception? thrown = null;
        try
        {
            var reader = new KafkaProtocolReader(batch);
            using var read = RecordBatch.ReadForShareConsumer(ref reader, CreateRegistry(), pool, Limit);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown).IsTypeOf<DecompressedBatchTooLargeException>();
        await Assert.That(pool.LargestRent).IsLessThanOrEqualTo(Limit + SizeHintSlack);
    }

    [Test]
    [Arguments(CompressionType.Gzip)]
    [Arguments(CompressionType.Snappy)]
    [Arguments(CompressionType.Lz4)]
    [Arguments(CompressionType.Zstd)]
    [Arguments(CompressionType.Brotli)]
    public async Task Read_BatchDecompressingToExactlyTheLimit_Succeeds(CompressionType type)
    {
        // A codec's size hints must not refuse a batch that fits: the writer lends at most SizeHintSlack.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] batch = CreateBatch(Compress(codecs, type, new byte[Limit]), type);

        var reader = new KafkaProtocolReader(batch);
        using var read = RecordBatch.Read(ref reader, codecs, batch.Length, Limit);

        await Assert.That(read.BaseOffset).IsEqualTo(BaseOffset);
        await Assert.That(() =>
        {
            var overReader = new KafkaProtocolReader(batch);
            using var over = RecordBatch.Read(ref overReader, codecs, batch.Length, Limit - 1);
        }).Throws<DecompressedBatchTooLargeException>();
    }

    [Test]
    public async Task PublicRead_OutsideAFetch_HasNoLimit()
    {
        // Callers that decode their own data keep the unbounded behaviour; consumers pass their limit.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] batch = CreateBatch(Compress(codecs, CompressionType.Gzip, new byte[2 * Limit]), CompressionType.Gzip);

        var reader = new KafkaProtocolReader(batch);
        using var read = RecordBatch.Read(ref reader, codecs);

        await Assert.That(read.BaseOffset).IsEqualTo(BaseOffset);
        await Assert.That(ResponseParsingContext.MaxDecompressedBatchBytes).IsEqualTo(DetachableBufferWriter.Unlimited);
        await Assert.That(new ConsumerOptions { BootstrapServers = ["localhost:9092"] }.MaxDecompressedBatchBytes)
            .IsEqualTo(RecordBatch.DefaultMaxDecompressedBatchBytes);
    }

    [Test]
    public async Task Zstd_FrameDeclaringAWindowPastTheCap_FailsBeforeDecoding()
    {
        // Window descriptor 0x90: 2^28 bytes, past the 2^27 cap that a 1 MiB limit gets.
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x90, 0x09, 0x00, 0x00, 0x41];

        await Assert.That(() => ReadZstd(frame, Limit)).Throws<DecompressedBatchTooLargeException>();
    }

    [Test]
    [Arguments(1024 * 1024)]          // cap 2^27, window 2^28
    [Arguments(600 * 1024 * 1024)]    // cap 2^30, window 2^30 past the limit
    public async Task Zstd_SkippableFrameBeforeAWindowPastTheLimit_FailsBeforeDecoding(int limit)
    {
        // A skippable frame (magic 0x184D2A50, 2 bytes of data) must not hide the real frame's header.
        byte windowDescriptor = limit == 1024 * 1024 ? (byte)0x90 : (byte)0xA0;
        byte[] frame =
        [
            0x50, 0x2A, 0x4D, 0x18, 0x02, 0x00, 0x00, 0x00, 0xAA, 0xBB,
            0x28, 0xB5, 0x2F, 0xFD, 0x00, windowDescriptor, 0x09, 0x00, 0x00, 0x41
        ];

        await Assert.That(() => ReadZstd(frame, limit)).Throws<DecompressedBatchTooLargeException>();
    }

    [Test]
    public async Task Zstd_FrameDeclaringAContentSizePastTheLimit_FailsBeforeDecoding()
    {
        // Single segment, 4-byte content size of 16 MiB.
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0xA0, 0x00, 0x00, 0x00, 0x01, 0x09, 0x00, 0x00, 0x41];

        await Assert.That(() => ReadZstd(frame, Limit)).Throws<DecompressedBatchTooLargeException>();
    }

    [Test]
    public async Task Zstd_FrameWithZstdsDefaultMaximumWindowUnderASmallLimit_Decodes()
    {
        // Window descriptor 0x88: 2^27 bytes, which compressors at levels 20 to 22 use for any batch.
        // One raw byte.
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x88, 0x09, 0x00, 0x00, 0x41];

        int decompressedLength = ReadZstd(frame, Limit);

        await Assert.That(decompressedLength).IsEqualTo(1);
    }

    [Test]
    public async Task Zstd_LowerLimitAfterAHigherOne_StillCapsTheWindow()
    {
        // The decoder is cached per thread; a cap set for one batch must not leak into the next.
        const int LargeLimit = 512 * 1024 * 1024; // cap 2^29
        byte[] wide = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x90, 0x09, 0x00, 0x00, 0x41]; // 2^28 window
        await Assert.That(ReadZstd(wide, LargeLimit)).IsEqualTo(1);

        await Assert.That(() => ReadZstd(wide, Limit)).Throws<DecompressedBatchTooLargeException>();
        await Assert.That(ReadZstd(wide, LargeLimit)).IsEqualTo(1);
    }

    [Test]
    public async Task Zstd_WindowPastARaisedLimit_FailsBeforeDecoding()
    {
        // A 300 MiB limit raises the cap to 2^29, but a 2^29 window is still past the limit.
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x98, 0x09, 0x00, 0x00, 0x41];

        await Assert.That(() => ReadZstd(frame, 300 * 1024 * 1024)).Throws<DecompressedBatchTooLargeException>();
    }

    [Test]
    [Arguments(512 * 1024 * 1024)]
    [Arguments(Limit)]
    public async Task Zstd_DecoderIsKeptAfterASmallBatchWhateverItsWindow(int limit)
    {
        // The decoder touches only what it writes, so a one-byte batch leaves it small even with a
        // large window, as zstd levels 20 to 22 declare.
        byte[] usual = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x68, 0x09, 0x00, 0x00, 0x41]; // 2^23 window
        byte[] large = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x88, 0x09, 0x00, 0x00, 0x41]; // 2^27 window

        await Assert.That(ReadZstdKeepsDecoder(usual, limit)).IsTrue();
        await Assert.That(ReadZstdKeepsDecoder(large, limit)).IsTrue();
        if (limit > 1 << 28)
        {
            byte[] wide = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x90, 0x09, 0x00, 0x00, 0x41]; // 2^28 window
            await Assert.That(ReadZstdKeepsDecoder(wide, limit)).IsTrue();
        }
    }

    [Test]
    [Arguments(248, true)]   // 31 MiB
    [Arguments(264, false)]  // 33 MiB
    public async Task Zstd_DecoderIsKeptOnlyAfterABatchOfAtMost32MiB(int blocks, bool kept)
    {
        // A 2^24 window and RLE blocks of 128 KiB.
        var frame = new List<byte> { 0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x70 };
        for (int block = 0; block < blocks; block++)
        {
            frame.AddRange(block == blocks - 1 ? [0x03, 0x00, 0x10, 0x41] : [0x02, 0x00, 0x10, 0x41]);
        }

        await Assert.That(ReadZstdKeepsDecoder([.. frame], 64 * 1024 * 1024)).IsEqualTo(kept);
    }

    [Test]
    public async Task Zstd_DecoderOfABatchOverTheLimit_IsNotKept()
    {
        // A 2^23 window, which is kept after a batch that fits, and 16 RLE blocks of 128 KiB: 2 MiB.
        var frame = new List<byte> { 0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x68 };
        for (int block = 0; block < 16; block++)
        {
            frame.AddRange(block == 15 ? [0x03, 0x00, 0x10, 0x41] : [0x02, 0x00, 0x10, 0x41]);
        }

        await Assert.That(ReadZstdKeepsDecoder([0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x68, 0x09, 0x00, 0x00, 0x41], Limit)).IsTrue();
        (bool threw, bool kept) = ReadZstdOverTheLimit([.. frame], Limit);
        await Assert.That(threw).IsTrue();
        await Assert.That(kept).IsFalse();
        await Assert.That(ReadZstd([.. frame], 4 * 1024 * 1024)).IsEqualTo(2 * 1024 * 1024);
    }

    [Test]
    public async Task Zstd_LimitNearIntMaxValue_StillDecodes()
    {
        // The cap is clamped to the largest window log the platform's zstd accepts.
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x88, 0x09, 0x00, 0x00, 0x41];

        await Assert.That(ReadZstd(frame, int.MaxValue - 64)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FetchResponse_CompressedBatches_AreDecompressedAndChargedOnlyWhenTheirRecordsAreRead(bool budgetFull)
    {
        // Three batches in partition 0 and one in partition 1, each 64 KiB once decompressed.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] payload = Compress(codecs, CompressionType.Gzip, new byte[64 * 1024]);
        byte[] firstPartition =
        [
            .. CreateBatch(payload, CompressionType.Gzip, baseOffset: 0),
            .. CreateBatch(payload, CompressionType.Gzip, baseOffset: 1),
            .. CreateBatch(payload, CompressionType.Gzip, baseOffset: 2)
        ];
        byte[] response = CreateFetchResponse(firstPartition, CreateBatch(payload, CompressionType.Gzip, baseOffset: 0));

        // A full budget has room for the response and nothing more; otherwise it has room for everything.
        using var pool = new FetchBufferMemoryPool(budgetFull ? response.Length : 64L * 1024 * 1024);
        await Assert.That(pool.TryReserve(response.Length)).IsTrue();
        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            reservation: FetchBufferMemoryReservation.Create(pool, response.Length),
            maxDecompressedBatchBytes: Limit);

        FetchResponsePartition first = parsed.Responses[0].Partitions[0];
        FetchResponsePartition second = parsed.Responses[0].Partitions[1];
        int firstBatches = first.Records?.Count ?? -1;
        int secondBatches = second.Records?.Count ?? -1;
        bool compressedAfterParse = first.Records!.All(static b => b.HasDeferredRecordData && b.DecompressedRecordDataBytes == 0)
            && second.Records!.All(static b => b.HasDeferredRecordData);
        long usedAfterParse = pool.UsedBytes;
        first.Records![0].EnsureRecordDataDecompressed();
        long usedAfterOneBatch = pool.UsedBytes;
        foreach (RecordBatch batch in first.Records)
        {
            batch.EnsureRecordDataDecompressed();
        }

        long usedAfterPartition = pool.UsedBytes;
        bool secondStillCompressed = second.Records![0].HasDeferredRecordData;
        Exception? firstParseError = first.RecordParseError;
        DisposeRecords(parsed);
        long usedAfterRecords = pool.UsedBytes;
        parsed.ReturnToPool();

        // Whatever the budget, every batch is kept: none is left for a later fetch.
        await Assert.That(firstParseError).IsNull();
        await Assert.That(firstBatches).IsEqualTo(3);
        await Assert.That(secondBatches).IsEqualTo(1);

        // Parsing decompresses nothing: the batches borrow the response, which stays charged. Each batch is
        // charged as it is decompressed, past a full budget too, and released when its records are disposed.
        await Assert.That(compressedAfterParse).IsTrue();
        await Assert.That(usedAfterParse).IsEqualTo((long)response.Length);
        // One batch: its 64 KiB, in the pooled array it was decompressed into.
        await Assert.That(usedAfterOneBatch).IsBetween(response.Length + 64L * 1024, response.Length + 128L * 1024);
        await Assert.That(usedAfterPartition).IsGreaterThanOrEqualTo(response.Length + 3 * 64L * 1024);
        await Assert.That(secondStillCompressed).IsTrue();
        await Assert.That(usedAfterRecords).IsEqualTo(0L);
    }

    [Test]
    public async Task PendingFetch_Disposal_ReleasesEveryChargedBatchToTheBudgetOnce()
    {
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] payload = Compress(codecs, CompressionType.Gzip, ValidRecord);
        var budget = new CountingBudget();
        var batches = new List<RecordBatch>();
        using var memory = PooledResponseMemory.Create(new byte[1], 1, isPooled: false, offset: 0);
        using (ResponseParsingContext.SetPooledMemory(memory, maxDecompressedBatchBytes: Limit, decompressedBudget: budget))
        {
            for (int i = 0; i < 3; i++)
            {
                byte[] batch = CreateBatch(payload, CompressionType.Gzip, baseOffset: i);
                var reader = new KafkaProtocolReader(batch);
                batches.Add(RecordBatch.Read(ref reader, codecs, batch.Length, Limit));
            }
        }

        var pending = PendingFetchData.Create("orders", 0, batches);
        foreach (RecordBatch batch in batches)
        {
            batch.EnsureRecordDataDecompressed();
        }

        int charges = budget.ChargeCount;
        long charged = budget.ChargedBytes;
        pending.Dispose();

        await Assert.That(charges).IsEqualTo(3);
        await Assert.That(budget.ReleaseCount).IsEqualTo(1);
        await Assert.That(budget.ReleasedBytes).IsEqualTo(charged);
    }

    [Test]
    public async Task DecompressedBudgetRelease_ReleasesEachBudgetItsOwnCharges()
    {
        var first = new CountingBudget();
        var second = new CountingBudget();
        var release = default(DecompressedBudgetRelease);

        release.Add(first, 10);
        release.Add(null, 99);
        release.Add(first, 20);
        release.Add(second, 5);
        release.Add(second, 6);
        release.Flush();
        release.Flush();

        await Assert.That(first.ReleaseCount).IsEqualTo(1);
        await Assert.That(first.ReleasedBytes).IsEqualTo(30L);
        await Assert.That(second.ReleaseCount).IsEqualTo(1);
        await Assert.That(second.ReleasedBytes).IsEqualTo(11L);
    }

    private sealed class CountingBudget : IDecompressedMemoryBudget
    {
        public int ChargeCount;
        public long ChargedBytes;
        public int ReleaseCount;
        public long ReleasedBytes;

        public void Charge(long bytes)
        {
            ChargeCount++;
            ChargedBytes += bytes;
        }

        public void Release(long bytes)
        {
            ReleaseCount++;
            ReleasedBytes += bytes;
        }
    }

    [Test]
    public async Task FetchResponse_ReturnedWithUndeliveredBatches_ReleasesTheirBudget()
    {
        // A response whose partitions the consumer dropped (stale, unresolved) still holds its batches.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] payload = Compress(codecs, CompressionType.Gzip, new byte[64 * 1024]);
        byte[] response = CreateFetchResponse(
            CreateBatch(payload, CompressionType.Gzip, baseOffset: 0),
            CreateBatch(payload, CompressionType.Gzip, baseOffset: 0));
        using var pool = new FetchBufferMemoryPool(64L * 1024 * 1024);
        await Assert.That(pool.TryReserve(response.Length)).IsTrue();
        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            reservation: FetchBufferMemoryReservation.Create(pool, response.Length),
            maxDecompressedBatchBytes: Limit);
        parsed.Responses[0].Partitions[0].Records![0].EnsureRecordDataDecompressed();
        long usedWhileHeld = pool.UsedBytes;

        // Returning the response disposes the batches nobody took, and with them their charges.
        parsed.PooledMemoryOwner?.Dispose();
        parsed.ReturnToPool();

        await Assert.That(usedWhileHeld).IsGreaterThanOrEqualTo(response.Length + 64L * 1024);
        await Assert.That(pool.UsedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task FetchResponse_OversizedBatch_FailsWhenItsRecordsAreReadWithoutCountingAParseError()
    {
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] oversized = CreateBatch(Compress(codecs, CompressionType.Gzip, new byte[8 * Limit]), CompressionType.Gzip);
        byte[] small = CreateBatch(Compress(codecs, CompressionType.Gzip, ValidRecord), CompressionType.Gzip);
        byte[] response = CreateFetchResponse(oversized, small);

        using var parseErrors = new ParseErrorCounter();
        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            maxDecompressedBatchBytes: Limit);

        FetchResponsePartition failed = parsed.Responses[0].Partitions[0];
        FetchResponsePartition healthy = parsed.Responses[0].Partitions[1];
        Exception? parseError = failed.RecordParseError;
        int failedBatches = failed.Records?.Count ?? 0;
        Exception? readError = null;
        try
        {
            _ = failed.Records![0].Records[0];
        }
        catch (Exception ex)
        {
            readError = ex;
        }

        long healthyOffsetDelta = healthy.Records![0].Records[0].OffsetDelta;
        DisposeRecords(parsed);
        parsed.ReturnToPool();

        // Parsing no longer decompresses, so the response itself parses whole.
        await Assert.That(parseError).IsNull();
        await Assert.That(failedBatches).IsEqualTo(1);
        await Assert.That(healthyOffsetDelta).IsEqualTo(0);
        await Assert.That(readError).IsTypeOf<DecompressedBatchTooLargeException>();
        await Assert.That(parseErrors.Count).IsEqualTo(0);

        var exception = ConsumeException.ForRecordBatchReadFailure("orders", 0, readError!);
        await Assert.That(exception.Message).IsEqualTo(
            $"The record batch at offsets {BaseOffset} to {BaseOffset} in orders-0 needs more than {Limit} bytes to "
            + "decompress, the consumer's MaxDecompressedBatchBytes. Raise the limit if its producer writes batches "
            + $"that large, or seek to offset {BaseOffset + 1} (SkipOffset) to skip the batch.");
        await Assert.That(exception.SkipOffset).IsEqualTo(new TopicPartitionOffset("orders", 0, BaseOffset + 1));
        await Assert.That(exception.InnerException).IsSameReferenceAs(readError);
        await Assert.That(exception.IsRetriable).IsFalse();

        var shareException = ConsumeException.ForRecordBatchReadFailure("orders", 0, readError!, canSeek: false);
        await Assert.That(shareException.SkipOffset).IsNull();
        await Assert.That(shareException.Message).EndsWith(
            "The records after it are delivered; the batch goes back to the broker, "
            + "which delivers it again and archives it at the share group's delivery count limit.");
    }

    [Test]
    public async Task PendingFetch_BatchesBeforeAnOversizedOne_AreDeliveredAndTheRestDropped()
    {
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] before = CreateBatch(Compress(codecs, CompressionType.Gzip, ValidRecord), CompressionType.Gzip, baseOffset: 30, lastOffsetDelta: 11);
        byte[] oversized = CreateBatch(Compress(codecs, CompressionType.Gzip, new byte[8 * Limit]), CompressionType.Gzip, lastOffsetDelta: 9);
        byte[] after = CreateBatch(Compress(codecs, CompressionType.Gzip, ValidRecord), CompressionType.Gzip, baseOffset: 52);
        byte[] small = CreateBatch(Compress(codecs, CompressionType.Gzip, ValidRecord), CompressionType.Gzip);
        byte[] response = CreateFetchResponse([.. before, .. oversized, .. after], small);

        using var pool = new FetchBufferMemoryPool(64L * 1024 * 1024);
        await Assert.That(pool.TryReserve(response.Length)).IsTrue();
        using PendingFetchData pending = CreatePendingFetch(pool, response, skipRecordsBelowOffset: -1);
        pending.EagerParseAll();

        Exception? error = pending.UndecodableBatchError;
        var offsets = new List<long>();
        while (pending.MoveNext())
        {
            offsets.Add(pending.CurrentBaseOffset + pending.CurrentRecord.OffsetDelta);
        }

        await Assert.That(error).IsTypeOf<DecompressedBatchTooLargeException>();
        await Assert.That(pending.GetBatches().Count).IsEqualTo(1);
        await Assert.That(string.Join(",", offsets)).IsEqualTo("30");
        await Assert.That(pending.FetchEndOffsetExclusive).IsEqualTo(42L);
        await Assert.That(pending.UndecodableBatchOffset).IsEqualTo(BaseOffset);

        var exception = ConsumeException.ForRecordBatchReadFailure("orders", 0, error!);
        await Assert.That(exception.SkipOffset).IsEqualTo(new TopicPartitionOffset("orders", 0, BaseOffset + 10));
    }

    [Test]
    [Arguments(-1L, BaseOffset)]
    [Arguments(BaseOffset + 3, BaseOffset + 3)]
    public async Task PendingFetch_FirstBatchUndecodable_EndsTheFetchAtItsFetchPosition(long fetchPosition, long rewindOffset)
    {
        // Not gzip data: a corrupt batch counts as a parse error, unlike one over the limit.
        byte[] corrupt = CreateBatch(new byte[64], CompressionType.Gzip, lastOffsetDelta: 9);
        byte[] response = CreateFetchResponse(corrupt, CreateBatch(ValidRecord, CompressionType.None));

        using var parseErrors = new ParseErrorCounter();
        using var pool = new FetchBufferMemoryPool(64L * 1024 * 1024);
        await Assert.That(pool.TryReserve(response.Length)).IsTrue();
        using PendingFetchData pending = CreatePendingFetch(pool, response, fetchPosition);
        pending.EagerParseAll();
        bool delivered = pending.MoveNext();

        await Assert.That(pending.UndecodableBatchError).IsTypeOf<MalformedProtocolDataException>();
        await Assert.That(parseErrors.Count).IsEqualTo(1);
        await Assert.That(delivered).IsFalse();
        await Assert.That(pending.GetBatches().Count).IsEqualTo(0);
        await Assert.That(pending.FetchEndOffsetExclusive).IsEqualTo(-1L);
        // Within the batch, the rewind stays at the fetch position, so delivered records are not repeated.
        await Assert.That(pending.UndecodableBatchOffset).IsEqualTo(rewindOffset);
        await Assert.That(ConsumeException.ForRecordBatchReadFailure("orders", 0, pending.UndecodableBatchError!).Message)
            .IsEqualTo("Failed to parse record batch for orders-0");
    }

    [Test]
    public async Task FetchResponse_OversizedBatchOfAnAbortedTransaction_IsKeptWithoutRecords()
    {
        // read_committed never delivers an aborted transaction's records, so its oversized batch must
        // not stop the partition. A committed transactional batch from another producer still fails.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] bomb = Compress(codecs, CompressionType.Gzip, new byte[8 * Limit]);
        byte[] aborted = CreateBatch(bomb, CompressionType.Gzip, baseOffset: 40, lastOffsetDelta: 1, producerId: 7, transactional: true);
        byte[] marker = CreateBatch([], CompressionType.None, baseOffset: 42, producerId: 7, transactional: true, control: true);
        byte[] committed = CreateBatch(bomb, CompressionType.Gzip, baseOffset: 43, producerId: 8, transactional: true);
        byte[] small = CreateBatch(Compress(codecs, CompressionType.Gzip, new byte[16]), CompressionType.Gzip);
        byte[] response = CreateFetchResponse([.. aborted, .. marker, .. committed], small, [(7, 40)]);

        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            maxDecompressedBatchBytes: Limit);

        FetchResponsePartition partition = parsed.Responses[0].Partitions[0];
        Exception? parseError = partition.RecordParseError;
        IReadOnlyList<RecordBatch> batches = partition.Records!;
        int batchCount = batches.Count;
        long skippedBaseOffset = batches[0].BaseOffset;
        bool skippedDeferred = batches[0].HasDeferredRecordData;
        int skippedRecords = batches[0].UnparsedLazyRecordCount;
        int skippedLength = batches[0].GetUnparsedRecordData().Length;
        Exception? committedError = null;
        try
        {
            batches[2].EnsureRecordDataDecompressed();
        }
        catch (Exception ex)
        {
            committedError = ex;
        }

        DisposeRecords(parsed);
        parsed.ReturnToPool();

        await Assert.That(parseError).IsNull();
        await Assert.That(batchCount).IsEqualTo(3);
        await Assert.That(skippedBaseOffset).IsEqualTo(40);
        await Assert.That(skippedDeferred).IsFalse();
        await Assert.That(skippedRecords).IsEqualTo(0);
        await Assert.That(skippedLength).IsEqualTo(0);
        await Assert.That(committedError).IsTypeOf<DecompressedBatchTooLargeException>();
        await Assert.That(((DecompressedBatchTooLargeException)committedError!).BaseOffset).IsEqualTo(43);
    }

    [Test]
    public async Task FetchResponse_AbortedBatches_AreNotDecompressedOrCharged()
    {
        // Producer 7's aborted batch is not valid gzip: decompressing it would fail the partition. Producer 8's
        // commit marker precedes its aborted range, so its batch at 41 is still committed and is delivered.
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] payload = Compress(codecs, CompressionType.Gzip, new byte[64 * 1024]);
        byte[] notGzip = new byte[64];
        byte[] firstPartition =
        [
            .. CreateBatch([], CompressionType.None, baseOffset: 38, producerId: 8, transactional: true, control: true),
            .. CreateBatch(notGzip, CompressionType.Gzip, baseOffset: 40, producerId: 7, transactional: true),
            .. CreateBatch(payload, CompressionType.Gzip, baseOffset: 41, producerId: 8, transactional: true),
            .. CreateBatch(notGzip, CompressionType.Gzip, baseOffset: 42, producerId: 7, transactional: true),
            .. CreateBatch([], CompressionType.None, baseOffset: 43, producerId: 7, transactional: true, control: true),
            .. CreateBatch(payload, CompressionType.Gzip, baseOffset: 44, producerId: 7, transactional: true)
        ];
        byte[] response = CreateFetchResponse(
            firstPartition,
            CreateBatch(payload, CompressionType.Gzip, baseOffset: 0),
            [(7, 40), (8, 50)]);

        using var pool = new FetchBufferMemoryPool(64L * 1024 * 1024);
        await Assert.That(pool.TryReserve(response.Length)).IsTrue();
        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            reservation: FetchBufferMemoryReservation.Create(pool, response.Length),
            maxDecompressedBatchBytes: Limit);

        FetchResponsePartition partition = parsed.Responses[0].Partitions[0];
        Exception? parseError = partition.RecordParseError;
        foreach (FetchResponsePartition p in parsed.Responses[0].Partitions)
        {
            foreach (RecordBatch batch in p.Records!)
            {
                batch.EnsureRecordDataDecompressed();
            }
        }

        (long BaseOffset, int Records, int Bytes)[] batches = partition.Records is { } records
            ? [.. records.Select(b => (b.BaseOffset, b.UnparsedLazyRecordCount, b.DecompressedRecordDataBytes))]
            : [];
        long used = pool.UsedBytes;
        DisposeRecords(parsed);
        parsed.ReturnToPool();

        await Assert.That(parseError).IsNull();
        await Assert.That(string.Join(",", batches.Select(b => b.BaseOffset))).IsEqualTo("38,40,41,42,43,44");
        await Assert.That(string.Join(",", batches.Select(b => b.Records))).IsEqualTo("1,0,1,0,1,1");
        await Assert.That(batches[1].Bytes).IsEqualTo(0);
        await Assert.That(batches[3].Bytes).IsEqualTo(0);

        // The committed batches (41, 44 and the second partition's) hold decompressed data against the budget,
        // with the response they were read from; the aborted ones hold none.
        await Assert.That(used).IsGreaterThanOrEqualTo(response.Length + 3 * 64L * 1024);
    }

    [Test]
    public async Task SkipOffset_WithANegativeLastOffsetDelta_StillPassesTheBatch()
    {
        CompressionCodecRegistry codecs = CreateRegistry();
        byte[] batch = CreateBatch(Compress(codecs, CompressionType.Gzip, new byte[8 * Limit]), CompressionType.Gzip, lastOffsetDelta: -1);
        var reader = new KafkaProtocolReader(batch);

        DecompressedBatchTooLargeException? exception = null;
        try
        {
            using var read = RecordBatch.Read(ref reader, codecs, batch.Length, Limit);
        }
        catch (DecompressedBatchTooLargeException ex)
        {
            exception = ex;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.NextOffset).IsEqualTo(BaseOffset + 1);
    }

    [Test]
    public async Task ParsingContext_CarriesTheLimitOnlyWhileItsScopeIsOpen()
    {
        using var memory = PooledResponseMemory.Create(new byte[1], 1, isPooled: false, offset: 0);
        using (ResponseParsingContext.SetPooledMemory(memory, checkCrcs: false, maxDecompressedBatchBytes: Limit))
        {
            await Assert.That(ResponseParsingContext.MaxDecompressedBatchBytes).IsEqualTo(Limit);
        }

        await Assert.That(ResponseParsingContext.MaxDecompressedBatchBytes).IsEqualTo(DetachableBufferWriter.Unlimited);
    }

    [Test]
    public async Task Options_RejectALimitBelowOneByte()
    {
        await Assert.That(() => Kafka.CreateConsumer<string, string>().WithMaxDecompressedBatchBytes(0))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithMaxDecompressedBatchBytes(0))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => KafkaConsumer<string, string>.ValidateFetchBufferMemory(
                new ConsumerOptions { BootstrapServers = ["localhost:9092"], MaxDecompressedBatchBytes = 0 }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ShareConsumerBuilder_PassesTheLimitToItsOptions()
    {
        ShareConsumerOptions options = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("share-group")
            .WithMaxDecompressedBatchBytes(Limit)
            .BuildOptions();

        await Assert.That(options.MaxDecompressedBatchBytes).IsEqualTo(Limit);
    }

    // Reads on this thread and reports whether its cached decoder survived, before any await can move on.
    private static bool ReadZstdKeepsDecoder(byte[] frame, int limit)
    {
        ReadZstd(frame, limit);
        return ZstdKeepsDecoder();
    }

    // Reads and inspects on one thread: the decoder is cached per thread.
    private static (bool Threw, bool Kept) ReadZstdOverTheLimit(byte[] frame, int limit)
    {
        bool threw = false;
        try
        {
            ReadZstd(frame, limit);
        }
        catch (DecompressedBatchTooLargeException)
        {
            threw = true;
        }

        return (threw, ZstdKeepsDecoder());
    }

    private static bool ZstdKeepsDecoder()
    {
        return typeof(ZstdCompressionCodec)
            .GetField("s_decompressor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null) is not null;
    }

    private static int ReadZstd(byte[] frame, int limit)
    {
        byte[] batch = CreateBatch(frame, CompressionType.Zstd);
        var reader = new KafkaProtocolReader(batch);
        using var read = RecordBatch.Read(ref reader, CreateRegistry(), batch.Length, limit);
        return read.GetUnparsedRecordData().Length;
    }

    // One record with a null key and an empty value: length 6, attributes, timestamp delta, offset delta,
    // key length -1, value length 0, no headers.
    internal static readonly byte[] ValidRecord = [12, 0, 0, 0, 1, 0, 0];

    /// <summary>Parses <paramref name="response"/> as the consumer does and wraps partition 0 for delivery.</summary>
    internal static PendingFetchData CreatePendingFetch(
        FetchBufferMemoryPool pool,
        byte[] response,
        long skipRecordsBelowOffset,
        string topic = "orders")
    {
        var buffer = new PooledResponseBuffer(response, response.Length, isPooled: false);
        FetchResponse parsed = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            buffer,
            16,
            reservation: FetchBufferMemoryReservation.Create(pool, response.Length),
            maxDecompressedBatchBytes: Limit);
        FetchResponsePartition partition = parsed.Responses[0].Partitions[0];
        var pending = PendingFetchData.Create(
            topic,
            0,
            partition.Records!,
            memoryOwner: parsed.PooledMemoryOwner,
            skipRecordsBelowOffset: skipRecordsBelowOffset);
        partition.Records = null;
        parsed.PooledMemoryOwner = null;
        DisposeRecords(parsed);
        parsed.ReturnToPool();
        return pending;
    }

    internal static CompressionCodecRegistry CreateRegistry()
    {
        var codecs = new CompressionCodecRegistry();
        codecs.AddSnappy().AddLz4().AddZstd().AddBrotli();
        return codecs;
    }

    internal static byte[] Compress(CompressionCodecRegistry codecs, CompressionType type, byte[] data)
    {
        if (type == CompressionType.Gzip)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gzip.Write(data);
            }

            return output.ToArray();
        }

        var compressed = new ArrayBufferWriter<byte>();
        codecs.GetCodec(type).Compress(new ReadOnlySequence<byte>(data), compressed);
        return compressed.WrittenSpan.ToArray();
    }

    // A v2 batch header that claims one record, followed by the compressed payload. Records are parsed
    // lazily, so the payload never has to hold valid records for the decompression limit to apply.
    internal static byte[] CreateBatch(
        byte[] payload,
        CompressionType type,
        long baseOffset = BaseOffset,
        int lastOffsetDelta = 0,
        long producerId = -1,
        bool transactional = false,
        bool control = false)
    {
        byte[] batch = new byte[RecordBatch.TotalBatchHeaderSize + payload.Length];
        Span<byte> s = batch;
        BinaryPrimitives.WriteInt64BigEndian(s, baseOffset);
        BinaryPrimitives.WriteInt32BigEndian(s[8..], RecordBatch.BatchHeaderSize + payload.Length);
        BinaryPrimitives.WriteInt32BigEndian(s[12..], 0);            // partition leader epoch
        s[16] = 2;                                                   // magic
        BinaryPrimitives.WriteInt16BigEndian(s[21..], (short)((int)type | (transactional ? 0x10 : 0) | (control ? 0x20 : 0))); // attributes, after the CRC
        BinaryPrimitives.WriteInt32BigEndian(s[23..], lastOffsetDelta);
        BinaryPrimitives.WriteInt64BigEndian(s[43..], producerId);
        BinaryPrimitives.WriteInt16BigEndian(s[51..], -1);           // producer epoch
        BinaryPrimitives.WriteInt32BigEndian(s[53..], -1);           // base sequence
        BinaryPrimitives.WriteInt32BigEndian(s[57..], 1);            // record count
        payload.CopyTo(s[RecordBatch.TotalBatchHeaderSize..]);
        return batch;
    }

    internal static byte[] CreateFetchResponse(
        byte[] firstPartitionBatch,
        byte[] secondPartitionBatch,
        (long ProducerId, long FirstOffset)[]? firstPartitionAborted = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteInt32(0);                     // throttle time
        writer.WriteInt16((short)ErrorCode.None); // error code
        writer.WriteInt32(0);                     // session id
        writer.WriteUnsignedVarInt(2);            // one topic
        writer.WriteUuid(Guid.NewGuid());
        writer.WriteUnsignedVarInt(3);            // two partitions
        WritePartition(ref writer, 0, firstPartitionBatch, firstPartitionAborted ?? []);
        WritePartition(ref writer, 1, secondPartitionBatch, []);
        writer.WriteUnsignedVarInt(0);            // topic tagged fields
        writer.WriteUnsignedVarInt(0);            // response tagged fields
        return buffer.WrittenSpan.ToArray();
    }

    private static void WritePartition(
        ref KafkaProtocolWriter writer,
        int partitionIndex,
        byte[] records,
        (long ProducerId, long FirstOffset)[] aborted)
    {
        writer.WriteInt32(partitionIndex);
        writer.WriteInt16((short)ErrorCode.None);
        writer.WriteInt64(100);                   // high watermark
        writer.WriteInt64(100);                   // last stable offset
        writer.WriteInt64(0);                     // log start offset
        writer.WriteUnsignedVarInt(aborted.Length + 1);
        foreach ((long producerId, long firstOffset) in aborted)
        {
            writer.WriteInt64(producerId);
            writer.WriteInt64(firstOffset);
            writer.WriteUnsignedVarInt(0);        // tagged fields
        }

        writer.WriteInt32(-1);                    // preferred read replica
        writer.WriteCompactNullableBytes(records, isNull: false);
        writer.WriteUnsignedVarInt(0);            // partition tagged fields
    }

    private static void DisposeRecords(FetchResponse response)
    {
        foreach (FetchResponseTopic topic in response.Responses)
        {
            foreach (FetchResponsePartition partition in topic.Partitions)
            {
                if (partition.Records is null)
                {
                    continue;
                }

                foreach (RecordBatch batch in partition.Records)
                {
                    batch.Dispose();
                }

                // Disposed here: the response must not dispose them again on its return.
                partition.Records = null;
            }
        }

        response.PooledMemoryOwner?.Dispose();
    }

    private sealed class ParseErrorCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _count;

        public ParseErrorCounter()
        {
            _listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName &&
                    instrument.Name == "dekaf.consumer.batch.parse.errors")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _count, value));
            _listener.Start();
        }

        public long Count => Interlocked.Read(ref _count);

        public void Dispose()
        {
            _listener.Dispose();
        }
    }

    private sealed class RecordingArrayPool : ArrayPool<byte>
    {
        public int LargestRent
        {
            get; private set;
        }

        public int Outstanding
        {
            get; private set;
        }

        public override byte[] Rent(int minimumLength)
        {
            LargestRent = Math.Max(LargestRent, minimumLength);
            Outstanding++;
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Outstanding--;
        }
    }
}
