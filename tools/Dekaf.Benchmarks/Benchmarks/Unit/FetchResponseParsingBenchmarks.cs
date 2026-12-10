using System.Buffers;
using BenchmarkDotNet.Attributes;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
[ShortRunJob]
public class FetchResponseParsingBenchmarks
{
    // read_committed responses: one partition of gzip batches from a transactional producer, then its marker.
    private const int TransactionalBatches = 8;
    private const int RecordsPerBatch = 16;
    private const long TransactionalProducerId = 7;

    private readonly byte[] _response = Convert.FromHexString(
        "00000000" + // ThrottleTimeMs
        "00000001" + // Topics
        "0005746F706963" + // Topic
        "00000001" + // Partitions
        "00000000" + // PartitionIndex
        "0000" + // ErrorCode
        "000000000000002A" + // HighWatermark
        "000000000000002A" + // LastStableOffset
        "0000000000000000" + // LogStartOffset
        "FFFFFFFF" + // AbortedTransactions
        "00000000"); // Records

    private byte[] _abortedTransactionResponse = null!;
    private byte[] _committedTransactionResponse = null!;

    [GlobalSetup]
    public void WarmPoolsAndTopicCache()
    {
        byte[] records = CreateTransactionalRecords();
        _abortedTransactionResponse = CreateResponse(records, abortedProducerId: TransactionalProducerId);

        // The partition lists an aborted transaction of another producer, so every batch is read as committed.
        _committedTransactionResponse = CreateResponse(records, abortedProducerId: TransactionalProducerId + 1);

        ParseAndReturn();
        ParseAndReturn(_abortedTransactionResponse);
        ParseAndReturn(_committedTransactionResponse);
        ConsumeCommittedGzipBatches();
    }

    [Benchmark]
    public int ParseLegacyV6()
    {
        return ParseAndReturn();
    }

    [Benchmark]
    public int ParseLegacyV6FromSpan()
    {
        return ParseAndReturnFromSpan();
    }

    /// <summary>Every gzip batch belongs to an aborted transaction: the consumer never delivers its records.</summary>
    [Benchmark]
    public int ParseReadCommittedAbortedGzipBatches()
    {
        return ParseAndReturn(_abortedTransactionResponse);
    }

    /// <summary>The same gzip batches in a committed transaction: each is decompressed.</summary>
    [Benchmark]
    public int ParseReadCommittedCommittedGzipBatches()
    {
        return ParseAndReturn(_committedTransactionResponse);
    }

    /// <summary>
    /// The consumer's whole path for the committed gzip batches: the fetch parse, then decompressing and reading
    /// every record as delivery reaches the partition's fetch, then releasing it. Per fetch of 8 batches.
    /// </summary>
    [Benchmark]
    public long ConsumeCommittedGzipBatches()
    {
        var response = KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(
            new PooledResponseBuffer(_committedTransactionResponse, _committedTransactionResponse.Length, isPooled: false),
            apiVersion: 6);
        FetchResponsePartition partition = response.Responses[0].Partitions[0];
        PendingFetchData pending = PendingFetchData.Create(
            "topic",
            0,
            partition.Records!,
            memoryOwner: response.PooledMemoryOwner);
        partition.Records = null;
        response.PooledMemoryOwner = null;
        response.ReturnToPool();

        pending.EagerParseAll();
        long offsets = 0;
        while (pending.MoveNext())
        {
            offsets += pending.CurrentBaseOffset + pending.CurrentRecord.OffsetDelta;
        }

        pending.Dispose();
        return offsets;
    }

    private int ParseAndReturn()
    {
        var reader = new KafkaProtocolReader(_response.AsMemory());
        var response = (FetchResponse)FetchResponse.Read(ref reader, version: 6);
        int topicCount = response.Responses.Count;
        response.ReturnToPool();
        return topicCount;
    }

    private int ParseAndReturnFromSpan()
    {
        var reader = new KafkaProtocolReader(_response.AsSpan());
        var response = (FetchResponse)FetchResponse.Read(ref reader, version: 6);
        int topicCount = response.Responses.Count;
        response.ReturnToPool();
        return topicCount;
    }

    // Returning the response disposes the batches it still holds, with their decompressed arrays.
    private static int ParseAndReturn(byte[] responseBytes)
    {
        var reader = new KafkaProtocolReader(responseBytes.AsMemory());
        var response = (FetchResponse)FetchResponse.Read(ref reader, version: 6);
        int batchCount = response.Responses[0].Partitions[0].Records?.Count ?? 0;
        response.ReturnToPool();
        return batchCount;
    }

    private static byte[] CreateTransactionalRecords()
    {
        var output = new ArrayBufferWriter<byte>();
        byte[] value = new byte[256];
        long offset = 0;
        for (int batchIndex = 0; batchIndex < TransactionalBatches; batchIndex++)
        {
            var records = new Record[RecordsPerBatch];
            for (int recordIndex = 0; recordIndex < records.Length; recordIndex++)
            {
                records[recordIndex] = new Record { OffsetDelta = recordIndex, TimestampDelta = 0, Value = value };
            }

            using var batch = new RecordBatch
            {
                BaseOffset = offset,
                PartitionLeaderEpoch = 0,
                LastOffsetDelta = RecordsPerBatch - 1,
                BaseTimestamp = 1_000,
                MaxTimestamp = 1_000,
                ProducerId = TransactionalProducerId,
                ProducerEpoch = 0,
                BaseSequence = (int)offset,
                Attributes = RecordBatchAttributes.IsTransactional,
                Records = records
            };
            batch.Write(output, CompressionType.Gzip, CompressionCodecRegistry.Default);
            offset += RecordsPerBatch;
        }

        using var marker = new RecordBatch
        {
            BaseOffset = offset,
            PartitionLeaderEpoch = 0,
            BaseTimestamp = 1_000,
            MaxTimestamp = 1_000,
            ProducerId = TransactionalProducerId,
            ProducerEpoch = 0,
            Attributes = RecordBatchAttributes.IsTransactional | RecordBatchAttributes.IsControlBatch,
            Records = [new Record { OffsetDelta = 0, TimestampDelta = 0, Key = new byte[4] }]
        };
        marker.Write(output, CompressionType.None, CompressionCodecRegistry.Default);
        return output.WrittenSpan.ToArray();
    }

    private static byte[] CreateResponse(byte[] records, long abortedProducerId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteInt32(0);                        // ThrottleTimeMs
        writer.WriteInt32(1);                        // Topics
        writer.WriteString("topic");
        writer.WriteInt32(1);                        // Partitions
        writer.WriteInt32(0);                        // PartitionIndex
        writer.WriteInt16(0);                        // ErrorCode
        writer.WriteInt64(1_000);                    // HighWatermark
        writer.WriteInt64(1_000);                    // LastStableOffset
        writer.WriteInt64(0);                        // LogStartOffset
        writer.WriteInt32(1);                        // AbortedTransactions
        writer.WriteInt64(abortedProducerId);
        writer.WriteInt64(0);                        // FirstOffset
        writer.WriteBytes(records);
        return buffer.WrittenSpan.ToArray();
    }
}
