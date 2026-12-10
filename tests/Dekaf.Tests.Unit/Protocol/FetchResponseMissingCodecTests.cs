using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Compression.Zstd;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// A fetched batch that uses a codec whose package is not registered. Fetch parsing reads the
/// process-wide <see cref="CompressionCodecRegistry.Default"/>, so these tests remove a codec from it
/// and run alone: no other test may observe the registry while the codec is missing.
/// </summary>
[NotInParallel]
public sealed class FetchResponseMissingCodecTests
{
    [Test]
    public async Task Read_BatchWithUnregisteredCodec_ReportsTheMissingCodecWithoutCountingAParseError()
    {
        ReadOnlyMemory<byte> buffer = CreateResponseWithZstdBatch();
        long parseErrors = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName &&
                    instrument.Name == "dekaf.consumer.batch.parse.errors")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => parseErrors += value);
        listener.Start();

        FetchResponse response;
        using (DefaultRegistryWithout(CompressionType.Zstd))
        {
            response = ReadResponse(buffer);
        }

        FetchResponsePartition partition = response.Responses[0].Partitions[0];
        await Assert.That(partition.RecordParseError).IsTypeOf<CompressionCodecNotRegisteredException>();
        await Assert.That(((CompressionCodecNotRegisteredException)partition.RecordParseError!).BaseOffset).IsEqualTo(0);
        await Assert.That(partition.Records).IsNull();
        await Assert.That(parseErrors).IsEqualTo(0);

        var exception = ConsumeException.ForRecordBatchReadFailure("zstd-topic", 0, partition.RecordParseError!);
        await Assert.That(exception.Message).IsEqualTo(
            "Records in zstd-topic-0 are compressed with Zstd, but no Zstd codec is registered. "
            + "Add the Dekaf.Compression.Zstd package and call CompressionCodecRegistry.Default.AddZstd() before creating clients.");
        await Assert.That(exception.InnerException).IsSameReferenceAs(partition.RecordParseError);
        await Assert.That(exception.IsRetriable).IsFalse();

        response.ReturnToPool();
    }

    [Test]
    public async Task Read_BatchesBeforeOneWithUnregisteredCodec_StayReadable()
    {
        // The gzip batch at offset 0 is readable; the Zstd batch at offset 1 is not. The consumer delivers
        // the gzip batch, then raises the missing codec at offset 1.
        ReadOnlyMemory<byte> buffer = CreateResponseWithZstdBatch(gzipBatchFirst: true);

        FetchResponse response;
        using (DefaultRegistryWithout(CompressionType.Zstd))
        {
            response = ReadResponse(buffer);
        }

        FetchResponsePartition partition = response.Responses[0].Partitions[0];
        Exception? parseError = partition.RecordParseError;
        int batches = partition.Records?.Count ?? -1;
        long readableBaseOffset = partition.Records?[0].BaseOffset ?? -1;
        foreach (RecordBatch batch in partition.Records ?? [])
        {
            batch.Dispose();
        }

        partition.Records = null;
        response.ReturnToPool();

        await Assert.That(parseError).IsTypeOf<CompressionCodecNotRegisteredException>();
        await Assert.That(((CompressionCodecNotRegisteredException)parseError!).BaseOffset).IsEqualTo(1);
        await Assert.That(batches).IsEqualTo(1);
        await Assert.That(readableBaseOffset).IsEqualTo(0);
    }

    [Test]
    public async Task Read_AbortedBatchWithUnregisteredCodec_IsKeptWithoutRecords()
    {
        // read_committed never delivers an aborted transaction's records, so they are never decompressed.
        ReadOnlyMemory<byte> buffer = CreateResponseWithZstdBatch(abortedProducerId: 7);

        FetchResponse response;
        using (DefaultRegistryWithout(CompressionType.Zstd))
        {
            response = ReadResponse(buffer);
        }

        FetchResponsePartition partition = response.Responses[0].Partitions[0];
        Exception? parseError = partition.RecordParseError;
        int batches = partition.Records?.Count ?? -1;
        int records = partition.Records?[0].UnparsedLazyRecordCount ?? -1;
        foreach (RecordBatch batch in partition.Records ?? [])
        {
            batch.Dispose();
        }

        partition.Records = null;
        response.ReturnToPool();

        await Assert.That(parseError).IsNull();
        await Assert.That(batches).IsEqualTo(1);
        await Assert.That(records).IsEqualTo(0);
    }

    [Test]
    public async Task ForRecordBatchReadFailure_MalformedData_KeepsTheParseMessage()
    {
        var malformed = new MalformedProtocolDataException("Failed to parse record batch for partition 3", new InvalidDataException());

        var exception = ConsumeException.ForRecordBatchReadFailure("topic", 3, malformed);

        await Assert.That(exception.Message).IsEqualTo("Failed to parse record batch for topic-3");
        await Assert.That(exception.InnerException).IsSameReferenceAs(malformed);
    }

    private static RegistryRestore DefaultRegistryWithout(CompressionType type)
    {
        var codecs = (ConcurrentDictionary<CompressionType, ICompressionCodec>)typeof(CompressionCodecRegistry)
            .GetField("_codecs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(CompressionCodecRegistry.Default)!;
        codecs.TryRemove(type, out ICompressionCodec? removed);
        return new RegistryRestore(codecs, removed);
    }

    private static FetchResponse ReadResponse(ReadOnlyMemory<byte> buffer)
    {
        using var memory = PooledResponseMemory.Create(buffer.ToArray(), buffer.Length, isPooled: false, offset: 0);
        using ResponseParsingContext.ParsingScope scope = ResponseParsingContext.SetPooledMemory(memory);
        var reader = new KafkaProtocolReader(memory.Memory);
        return (FetchResponse)FetchResponse.Read(ref reader, version: 16);
    }

    // With an aborted producer id, the batch is that producer's transactional batch and the partition lists
    // its transaction as aborted from offset 0.
    // With gzipBatchFirst, a gzip batch at offset 0 comes before the Zstd batch, which is then at offset 1.
    private static ReadOnlyMemory<byte> CreateResponseWithZstdBatch(long abortedProducerId = -1, bool gzipBatchFirst = false)
    {
        var batchBuffer = new ArrayBufferWriter<byte>();
        if (gzipBatchFirst)
        {
            using var gzipBatch = new RecordBatch
            {
                BaseOffset = 0,
                PartitionLeaderEpoch = -1,
                BaseTimestamp = 1_000,
                MaxTimestamp = 1_000,
                ProducerId = -1,
                Attributes = RecordBatchAttributes.None,
                Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "gzip"u8.ToArray() }]
            };
            gzipBatch.Write(batchBuffer, CompressionType.Gzip, new CompressionCodecRegistry());
        }

        using (var batch = new RecordBatch
        {
            BaseOffset = gzipBatchFirst ? 1 : 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 1_000,
            MaxTimestamp = 1_000,
            ProducerId = abortedProducerId,
            Attributes = abortedProducerId >= 0 ? RecordBatchAttributes.IsTransactional : RecordBatchAttributes.None,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Value = "value"u8.ToArray() }]
        })
        {
            batch.Write(batchBuffer, CompressionType.Zstd, new CompressionCodecRegistry().AddZstd());
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteInt32(0);
        writer.WriteInt16((short)ErrorCode.None);
        writer.WriteInt32(0);
        writer.WriteUnsignedVarInt(2);
        writer.WriteUuid(Guid.NewGuid());
        writer.WriteUnsignedVarInt(2);
        writer.WriteInt32(0);
        writer.WriteInt16((short)ErrorCode.None);
        long highWatermark = gzipBatchFirst ? 2 : 1;
        writer.WriteInt64(highWatermark);
        writer.WriteInt64(highWatermark);
        writer.WriteInt64(0);
        if (abortedProducerId >= 0)
        {
            writer.WriteUnsignedVarInt(2);
            writer.WriteInt64(abortedProducerId);
            writer.WriteInt64(0);
            writer.WriteUnsignedVarInt(0);
        }
        else
        {
            writer.WriteUnsignedVarInt(1);
        }

        writer.WriteInt32(-1);
        writer.WriteCompactNullableBytes(batchBuffer.WrittenSpan, isNull: false);
        writer.WriteUnsignedVarInt(0);
        writer.WriteUnsignedVarInt(0);
        writer.WriteUnsignedVarInt(0);

        return buffer.WrittenMemory;
    }

    private readonly struct RegistryRestore(
        ConcurrentDictionary<CompressionType, ICompressionCodec> codecs,
        ICompressionCodec? removed) : IDisposable
    {
        public void Dispose()
        {
            if (removed is not null)
            {
                codecs[removed.Type] = removed;
            }
        }
    }
}
