using BenchmarkDotNet.Attributes;
using Dekaf.Internal;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Guards zero-copy single-batch Produce framing across legacy and flexible versions, and the
/// pooled pre-serialization buffer that requests without a size hint start from.
/// The ArrayPool-backed buffers are warmed and returned on every invocation.
/// </summary>
/// <remarks>
/// The pre-serialization cases rent the default initial capacity the connection uses and write a
/// request header and Fetch body into it, as the connection's generic request path does. The small
/// request fits the initial rental; the boundary request (200 partitions, about 4.8 KiB legacy and
/// 6.6 KiB flexible) is larger than 4 KiB and smaller than 8 KiB, so it shows any growth and copy
/// that a smaller initial rental adds.
/// </remarks>
[MemoryDiagnoser]
[ShortRunJob]
public class ProduceRequestSegmentationBenchmarks
{
    private readonly KafkaConnection _connection = new("localhost", 9092, "benchmark-client");
    private readonly RecordBatch _batch;
    private readonly ProduceRequest _request;
    private readonly FetchRequest _smallFetchRequest = CreateFetchRequest(partitionCount: 1);
    private readonly FetchRequest _boundaryFetchRequest = CreateFetchRequest(partitionCount: 200);

    public ProduceRequestSegmentationBenchmarks()
    {
        _batch = new RecordBatch
        {
            BaseOffset = 17,
            PartitionLeaderEpoch = 3,
            LastOffsetDelta = 0,
            BaseTimestamp = 1234,
            MaxTimestamp = 1234,
            ProducerId = 42,
            ProducerEpoch = 2,
            BaseSequence = 7,
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
        _batch.SetPreEncodedRecords("arena-backed-records"u8.ToArray());

        var partition = new ProduceRequestPartitionData
        {
            Index = 5,
            Records = [_batch]
        };
        var topic = new ProduceRequestTopicData
        {
            Name = "segment-topic",
            TopicId = new Guid("00112233-4455-6677-8899-aabbccddeeff")
        };
        topic.SetPartitionDataScratch([partition], 0, 1);
        _request = new ProduceRequest
        {
            TransactionalId = "tx-id",
            Acks = -1,
            TimeoutMs = 30_000
        };
        _request.SetTopicDataScratch([topic], 1);
    }

    [Params((short)7, (short)13)]
    public short Version
    {
        get; set;
    }

    [Benchmark]
    public int SerializeSingleBatch()
    {
        bool segmented = _connection.TryPreSerializeSingleBatchProduceRequest(
            _request,
            correlationId: 123,
            Version,
            ProduceRequest.GetRequestHeaderVersion(Version),
            out byte[] metadataArray,
            out int prefixLength,
            out System.Buffers.ReadOnlySequence<byte> encodedRecords,
            out _,
            out int suffixLength);

        if (!segmented)
        {
            throw new InvalidOperationException("Expected zero-copy Produce framing.");
        }

        DekafPools.SerializationBuffers.Return(metadataArray, clearArray: false);
        return checked(prefixLength + (int)encodedRecords.Length + suffixLength);
    }

    [Benchmark]
    public int PreSerializeSmallRequest()
    {
        return PreSerialize(_smallFetchRequest, minimumLength: 0, maximumLength: KafkaConnection.DefaultPreSerializeInitialCapacity);
    }

    [Benchmark]
    public int PreSerializeBoundaryRequest()
    {
        return PreSerialize(_boundaryFetchRequest, minimumLength: 4096, maximumLength: 8192 - 4);
    }

    private int PreSerialize(FetchRequest request, int minimumLength, int maximumLength)
    {
        // Legacy and flexible Fetch versions, matching the Produce Version split.
        short fetchVersion = Version < 9 ? (short)6 : (short)16;
        int totalLength;
        using (var buffer = RentedBufferWriter.Rent(KafkaConnection.DefaultPreSerializeInitialCapacity, 4))
        {
            var writer = new KafkaProtocolWriter(buffer);
            var header = new RequestHeader
            {
                ApiKey = ApiKey.Fetch,
                ApiVersion = fetchVersion,
                CorrelationId = 123,
                ClientId = "benchmark-client",
                HeaderVersion = FetchRequest.GetRequestHeaderVersion(fetchVersion)
            };
            header.Write(ref writer);
            request.Write(ref writer, fetchVersion);
            (byte[] array, totalLength) = buffer.DetachBuffer();
            DekafPools.SerializationBuffers.Return(array, clearArray: false);
        }

        if (totalLength < minimumLength || totalLength > maximumLength)
        {
            throw new InvalidOperationException($"Fetch request of {totalLength} bytes is outside its case's size range.");
        }

        return totalLength;
    }

    private static FetchRequest CreateFetchRequest(int partitionCount)
    {
        var partitions = new FetchRequestPartition[partitionCount];
        for (int i = 0; i < partitions.Length; i++)
        {
            partitions[i] = new FetchRequestPartition
            {
                Partition = i,
                CurrentLeaderEpoch = 7,
                FetchOffset = 42,
                LastFetchedEpoch = 7,
                PartitionMaxBytes = 1_048_576
            };
        }

        return new FetchRequest
        {
            MaxWaitMs = 500,
            MinBytes = 1,
            MaxBytes = 52_428_800,
            SessionId = 42,
            SessionEpoch = 1,
            Topics =
            [
                new FetchRequestTopic
                {
                    Topic = "benchmark-topic",
                    TopicId = new Guid("00112233-4455-6677-8899-aabbccddeeff"),
                    Partitions = partitions
                }
            ],
            RackId = string.Empty
        };
    }
}
