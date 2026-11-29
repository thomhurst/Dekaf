using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.Protocol;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A fetched batch whose parsed records stop short of its declared offset range must not let
/// the consumer stage the fetch end: offset 2 below was never delivered, so staging offset 3
/// would let a commit skip it permanently (#4027).
/// </summary>
public sealed class MalformedRecordTailConsumeTests
{
    private static readonly TopicPartition s_partition = new("malformed-tail", 0);

    public enum ConsumeApi
    {
        Record,
        Batch,
        RawBatch
    }

    [Test]
    [MatrixDataSource]
    public async Task MalformedFinalRecord_SurfacesWithoutStagingUnreadOffsets(
        [Matrix(ConsumeApi.Record, ConsumeApi.Batch, ConsumeApi.RawBatch)] ConsumeApi api,
        [Matrix(false, true)] bool checkCrcs)
    {
        RecordBatch batch = RecordBatchTests.ReadBatchWithMalformedFinalRecord(checkCrcs);

        await AssertCorruptionSurfacesWithoutStagingOffsets(batch, api);
    }

    [Test]
    [Arguments(ConsumeApi.Record)]
    [Arguments(ConsumeApi.Batch)]
    [Arguments(ConsumeApi.RawBatch)]
    public async Task DeclaredRecordCountShortfall_SurfacesWithoutStagingUnreadOffsets(ConsumeApi api)
    {
        // A complete frame holding two records but declaring three (offsets 0..2).
        RecordBatch batch = ReadBatchDeclaringExtraRecord();

        await AssertCorruptionSurfacesWithoutStagingOffsets(batch, api);
    }

    private static async Task AssertCorruptionSurfacesWithoutStagingOffsets(RecordBatch batch, ConsumeApi api)
    {
        var pending = PendingFetchData.Create(s_partition.Topic, s_partition.Partition, [batch]);
        await Assert.That(pending.FetchEndOffsetExclusive).IsEqualTo(3L);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pending);

        var delivered = new List<long>();
        ConsumeException? exception = null;
        try
        {
            await ConsumeAsync(consumer, api, delivered);
        }
        catch (ConsumeException caught)
        {
            exception = caught;
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(delivered).IsEmpty();
        await Assert.That(consumer.DirtyStoredOffsetsForTest.ContainsKey(s_partition)).IsFalse();
        await Assert.That(GetDictionary(consumer, "_positions")[s_partition]).IsEqualTo(0L);
    }

    private static async Task ConsumeAsync(KafkaConsumer<string, string> consumer, ConsumeApi api, List<long> delivered)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        switch (api)
        {
            case ConsumeApi.Record:
                await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
                {
                    delivered.Add(result.Offset);
                    break;
                }

                break;
            case ConsumeApi.Batch:
                await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(cts.Token))
                {
                    foreach (ConsumeResult<string, string> result in batch)
                    {
                        delivered.Add(result.Offset);
                    }

                    break;
                }

                break;
            case ConsumeApi.RawBatch:
                await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(cts.Token))
                {
                    foreach (ConsumeRawRecord result in batch)
                    {
                        delivered.Add(result.Offset);
                    }

                    break;
                }

                break;
        }
    }

    private static RecordBatch ReadBatchDeclaringExtraRecord()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var source = new RecordBatch
        {
            Records =
            [
                new Record { OffsetDelta = 0, Value = "value-0"u8.ToArray() },
                       new Record { OffsetDelta = 1, Value = "value-1"u8.ToArray() }
            ]
        })
        {
            source.Write(buffer);
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        // baseOffset(8) + batchLength(4) + partitionLeaderEpoch(4) + magic(1) + crc(4) + attributes(2).
        const int LastOffsetDeltaPosition = 23;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(LastOffsetDeltaPosition), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(
            bytes.AsSpan(RecordBatch.TotalBatchHeaderSize - sizeof(int)),
            3);
        var reader = new Dekaf.Protocol.KafkaProtocolReader(bytes);
        return RecordBatch.Read(ref reader);
    }

    private static KafkaConsumer<string, string> CreateConsumer(PendingFetchData fetch)
    {
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                QueuedMinMessages = 1,
                FetchMaxWaitMs = 50
            },
            Serializers.String,
            Serializers.String);
        consumer.Assign([s_partition]);

        GetField("_initialized").SetValue(consumer, true);
        GetDictionary(consumer, "_fetchPositions").TryAdd(s_partition, 0);
        GetDictionary(consumer, "_positions").TryAdd(s_partition, 0);
        ((Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!).Enqueue(fetch);
        GetField("_pendingFetchDepth").SetValue(consumer, 1);
        return consumer;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetDictionary(
        KafkaConsumer<string, string> consumer,
        string name)
    {
        return (ConcurrentDictionary<TopicPartition, long>)GetField(name).GetValue(consumer)!;
    }

    private static FieldInfo GetField(string name)
    {
        return typeof(KafkaConsumer<string, string>).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"{name} field not found");
    }
}
