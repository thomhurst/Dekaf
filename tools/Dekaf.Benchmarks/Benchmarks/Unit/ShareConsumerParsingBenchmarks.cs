using System.Buffers;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures one complete partition batch, separately from traversal of retained results.
/// Fixture serialization and private-method delegate binding happen only during setup.
/// Parsing results include record/header creation and pooled storage cleanup, expressed
/// per batch. Network I/O, polling, acknowledgement tracking and end-to-end latency are excluded.
/// </summary>
[MemoryDiagnoser]
public class ShareConsumerParsingBenchmarks
{
    private const long BaseOffset = 1000;
    private const long BaseTimestamp = 1700000000000;
    private KafkaShareConsumer<int, int> _synchronousConsumer = null!;
    private KafkaShareConsumer<int, int> _preparedConsumer = null!;
    private KafkaShareConsumer<int, int> _coldConsumer = null!;
    private KafkaShareConsumer<int, int> _coldKeyConsumer = null!;
    private readonly ColdInt32Deserializer _coldDeserializer = new();
    private readonly ColdInt32Deserializer _coldKeyDeserializer = new();
    private Func<TopicInfo, ShareFetchResponsePartition, int, List<ShareConsumeResult<int, int>>> _parse = null!;
    private readonly TopicInfo _topic = new() { Name = "share-benchmark", Partitions = [] };
    private ShareFetchResponsePartition _partition = null!;
    private List<ShareConsumeResult<int, int>> _retained = null!;
    private Action _releaseSynchronous = null!;
    private Action _releasePrepared = null!;
    private Action _releaseCold = null!;

    [Params(64, 1024)]
    public int RecordCount
    {
        get; set;
    }

    [Params(0, 2)]
    public int HeaderCount
    {
        get; set;
    }

    // The separate context fixture exercises serializers that consume topic/key metadata.
    public bool ContextDependentDeserialization
    {
        get; set;
    }

    [GlobalSetup]
    public async ValueTask Setup()
    {
        var records = new Record[RecordCount];
        for (int index = 0; index < records.Length; index++)
        {
            var key = new ArrayBufferWriter<byte>();
            var value = new ArrayBufferWriter<byte>();
            Serializers.Int32.Serialize(index, ref key, default);
            Serializers.Int32.Serialize(index + 1, ref value, default);
            records[index] = new Record
            {
                OffsetDelta = index,
                TimestampDelta = index,
                Key = key.WrittenMemory,
                Value = value.WrittenMemory,
                Headers = HeaderCount == 0 ? null :
                [
                    new Header("kind", new byte[] { 42 }),
                    new Header("nullable", (byte[]?)null)
                ],
                HeaderCount = HeaderCount
            };
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var batch = new RecordBatch
        {
            BaseOffset = BaseOffset,
            BaseTimestamp = BaseTimestamp,
            Records = records
        })
        {
            batch.Write(buffer);
        }

        _partition = new ShareFetchResponsePartition
        {
            PartitionIndex = 0,
            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
            RecordBytes = buffer.WrittenMemory,
            AcquiredRecords = CreateAcquiredRanges(RecordCount)
        };
        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-parsing-benchmark"
        };
        IDeserializer<int> synchronous = ContextDependentDeserialization ? new ContextInt32Deserializer() : Serializers.Int32;
        _synchronousConsumer = new KafkaShareConsumer<int, int>(options, synchronous, synchronous);
        IDeserializer<int> prepared = ContextDependentDeserialization ? new ContextInt32Deserializer() : new WarmInt32Deserializer();
        _preparedConsumer = new KafkaShareConsumer<int, int>(options, prepared, prepared);
        _coldConsumer = new KafkaShareConsumer<int, int>(options, Serializers.Int32, _coldDeserializer);
        _coldKeyConsumer = new KafkaShareConsumer<int, int>(options, _coldKeyDeserializer, Serializers.Int32);
        _parse = typeof(KafkaShareConsumer<int, int>)
            .GetMethod("ParsePartitionRecords", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<TopicInfo, ShareFetchResponsePartition, int, List<ShareConsumeResult<int, int>>>>(
                _synchronousConsumer);
        _releaseSynchronous = BindPollRelease(_synchronousConsumer);
        _releasePrepared = BindPollRelease(_preparedConsumer);
        _releaseCold = BindPollRelease(_coldConsumer);

        List<ShareConsumeResult<int, int>> parsed = _parse(_topic, _partition, RecordCount);
        Validate(parsed);
        // Retained traversal intentionally outlives a poll. Copy header payloads,
        // just as callers must do, so it never reads arrays returned to the pool.
        _retained = new List<ShareConsumeResult<int, int>>(parsed.Count);
        foreach (ShareConsumeResult<int, int> record in parsed)
        {
            var headers = new Header[record.Headers.Count];
            for (int index = 0; index < headers.Length; index++)
            {
                Header header = record.Headers[index];
                headers[index] = new Header(header.Key, header.IsValueNull ? null : header.Value.ToArray());
            }

            _retained.Add(new ShareConsumeResult<int, int>
            {
                Topic = record.Topic,
                Partition = record.Partition,
                Offset = record.Offset,
                Key = record.Key,
                Value = record.Value,
                Headers = headers,
                TimestampMs = record.TimestampMs,
                DeliveryCount = record.DeliveryCount
            });
        }

        _releaseSynchronous();
        Validate(ParsePrepared());
        _releasePrepared();
        Validate(_retained);
        await ValidateBorrowedBatch(_synchronousConsumer);
        await ValidateBorrowedBatch(_preparedConsumer);
        _coldDeserializer.Reset();
        await ValidateBorrowedBatch(_coldConsumer);
        _coldKeyDeserializer.Reset();
        await ValidateBorrowedBatch(_coldKeyConsumer);
        await ValidateColdPreparedBatch();
    }

    [GlobalCleanup]
    public async ValueTask Cleanup()
    {
        await _synchronousConsumer.DisposeAsync();
        await _preparedConsumer.DisposeAsync();
        await _coldConsumer.DisposeAsync();
        await _coldKeyConsumer.DisposeAsync();
    }

    // Redelivered records arrive as separate acquired ranges with their own delivery counts,
    // so the parser crosses a range boundary every AcquiredRangeLength records.
    private const int AcquiredRangeLength = 16;

    private static ShareFetchAcquiredRecords[] CreateAcquiredRanges(int recordCount)
    {
        var ranges = new ShareFetchAcquiredRecords[(recordCount + AcquiredRangeLength - 1) / AcquiredRangeLength];
        for (int index = 0; index < ranges.Length; index++)
        {
            long first = BaseOffset + (long)index * AcquiredRangeLength;
            ranges[index] = new ShareFetchAcquiredRecords
            {
                FirstOffset = first,
                LastOffset = Math.Min(first + AcquiredRangeLength, BaseOffset + recordCount) - 1,
                DeliveryCount = (short)ExpectedDeliveryCount(index * AcquiredRangeLength)
            };
        }

        return ranges;
    }

    private static int ExpectedDeliveryCount(int recordIndex)
    {
        return 3 + ((recordIndex / AcquiredRangeLength) & 1);
    }

    [Benchmark]
    public long ParseSynchronousBatch()
    {
        try
        {
            return Traverse(_parse(_topic, _partition, RecordCount));
        }
        finally
        {
            _releaseSynchronous();
        }
    }

    [Benchmark]
    public long ParseWarmPreparedBatch()
    {
        try
        {
            return Traverse(ParsePrepared());
        }
        finally
        {
            _releasePrepared();
        }
    }

    [Benchmark]
    public long TraverseRetainedBatch()
    {
        return Traverse(_retained);
    }

    // Older products release batches inside parsing. Newer products release them
    // at the poll boundary after traversal. Bind once; both revisions measure the
    // same parse/traverse/release operation without reflection in the timed body.
    private static Action BindPollRelease(KafkaShareConsumer<int, int> consumer)
    {
        return typeof(KafkaShareConsumer<int, int>)
            .GetMethod("ReleasePolledBatchOwners", BindingFlags.Instance | BindingFlags.NonPublic)?
            .CreateDelegate<Action>(consumer) ?? (static () =>
        {
        });
    }
    public ValueTask<long> ParseBorrowedSynchronousBatch()
    {
        return ParseBorrowedBatch(_synchronousConsumer);
    }

    public ValueTask<long> ParseBorrowedWarmPreparedBatch()
    {
        return ParseBorrowedBatch(_preparedConsumer);
    }

    public ValueTask<long> ParseBorrowedColdPreparedBatch()
    {
        _coldDeserializer.Reset();
        return ParseBorrowedBatch(_coldConsumer);
    }

    public ValueTask<long> ParseBorrowedColdKeyPreparedBatch()
    {
        _coldKeyDeserializer.Reset();
        return ParseBorrowedBatch(_coldKeyConsumer);
    }

    [Benchmark]
    public async ValueTask<long> ParseColdPreparedBatch()
    {
        _coldDeserializer.Reset();
        var records = new List<ShareConsumeResult<int, int>>();
        var state = new KafkaShareConsumer<int, int>.DeserializerPreparationParserState();
        bool hasRetainedKey = false;
        int retainedKey = 0;
        try
        {
            while (true)
            {
                KafkaShareConsumer<int, int>.PendingDeserializerPreparation? pending = _coldConsumer.ParsePartitionRecordsWithPreparation(
                    _topic, _partition, RecordCount, records, ref state, hasRetainedKey, retainedKey);
                if (pending is null)
                {
                    break;
                }

                await _coldConsumer.PrepareDeserializerAsync(pending, CancellationToken.None);
                hasRetainedKey = pending.HasRetainedKey;
                retainedKey = pending.RetainedKey;
            }

            return Traverse(records);
        }
        finally
        {
            state.DisposeCurrentBatch();
            _releaseCold();
        }
    }

    private async ValueTask<long> ParseBorrowedBatch(KafkaShareConsumer<int, int> consumer)
    {
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition(_topic.Name, 0), ReadSource(), _partition.AcquiredRecords,
            RecordCount, CancellationToken.None);
        long checksum = 0;
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            checksum += record.Offset + record.Key + record.Value + record.DeliveryCount + record.TimestampMs;
            foreach (ShareBatchHeader header in record.Headers)
            {
                checksum += header.KeyUtf8.Length;
                if (!header.IsValueNull)
                {
                    checksum += header.Value.Span[0];
                }
            }
        }

        return checksum;
    }

    private async ValueTask ValidateBorrowedBatch(KafkaShareConsumer<int, int> consumer)
    {
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(
            new TopicPartition(_topic.Name, 0), ReadSource(), _partition.AcquiredRecords,
            RecordCount, CancellationToken.None);
        int index = 0;
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            if (index >= RecordCount || record.Topic != _topic.Name || record.Partition != 0
                || record.Offset != BaseOffset + index || record.Key != index || record.Value != index + 1
                || record.DeliveryCount != ExpectedDeliveryCount(index) || record.TimestampMs != BaseTimestamp + index
                || record.Headers.Count != HeaderCount)
            {
                throw new InvalidOperationException("Borrowed parsing changed record data, metadata or order.");
            }

            int headerIndex = 0;
            foreach (ShareBatchHeader header in record.Headers)
            {
                bool valid = headerIndex switch
                {
                    0 => header.KeyUtf8.Span.SequenceEqual("kind"u8) && !header.IsValueNull
                        && header.Value.Length == 1 && header.Value.Span[0] == 42,
                    1 => header.KeyUtf8.Span.SequenceEqual("nullable"u8) && header.IsValueNull,
                    _ => false
                };
                if (!valid)
                {
                    throw new InvalidOperationException("Borrowed parsing changed header bytes, nullability or order.");
                }

                headerIndex++;
            }

            if (headerIndex != HeaderCount)
            {
                throw new InvalidOperationException("Borrowed parsing changed header cardinality.");
            }

            index++;
        }

        if (index != RecordCount)
        {
            throw new InvalidOperationException("Borrowed parsing changed acquisition cardinality.");
        }
    }

    private async ValueTask ValidateColdPreparedBatch()
    {
        _coldDeserializer.Reset();
        var records = new List<ShareConsumeResult<int, int>>();
        var state = new KafkaShareConsumer<int, int>.DeserializerPreparationParserState();
        bool hasRetainedKey = false;
        int retainedKey = 0;
        try
        {
            while (true)
            {
                KafkaShareConsumer<int, int>.PendingDeserializerPreparation? pending = _coldConsumer.ParsePartitionRecordsWithPreparation(
                    _topic, _partition, RecordCount, records, ref state, hasRetainedKey, retainedKey);
                if (pending is null)
                {
                    break;
                }

                await _coldConsumer.PrepareDeserializerAsync(pending, CancellationToken.None);
                hasRetainedKey = pending.HasRetainedKey;
                retainedKey = pending.RetainedKey;
            }

            Validate(records);
        }
        finally
        {
            state.DisposeCurrentBatch();
            _releaseCold();
        }
    }

    private RecordBatch ReadSource()
    {
        var reader = new KafkaProtocolReader(_partition.RecordBytes);
        return RecordBatch.Read(ref reader);
    }

    private List<ShareConsumeResult<int, int>> ParsePrepared()
    {
        // PollAsync starts each partition with an empty list and a fresh parser cursor.
        var records = new List<ShareConsumeResult<int, int>>();
        var state = new KafkaShareConsumer<int, int>.DeserializerPreparationParserState();
        try
        {
            KafkaShareConsumer<int, int>.PendingDeserializerPreparation? pending = _preparedConsumer.ParsePartitionRecordsWithPreparation(
                _topic, _partition, RecordCount, records, ref state, false, default);
            if (pending is not null)
            {
                throw new InvalidOperationException("The warm deserializer unexpectedly requested preparation.");
            }

            return records;
        }
        finally
        {
            state.DisposeCurrentBatch();
        }
    }

    private static long Traverse(List<ShareConsumeResult<int, int>> records)
    {
        long checksum = 0;
        foreach (ShareConsumeResult<int, int> record in records)
        {
            checksum += record.Partition + record.Offset + record.Key + record.Value + record.DeliveryCount + record.TimestampMs;
            for (int index = 0; index < record.Headers.Count; index++)
            {
                Header header = record.Headers[index];
                checksum += header.Key.Length;
                if (!header.IsValueNull)
                {
                    checksum += header.Value.Span[0];
                }
            }
        }

        return checksum;
    }

    private void Validate(List<ShareConsumeResult<int, int>> records)
    {
        if (records.Count != RecordCount)
        {
            throw new InvalidOperationException("The parser did not return the full acquired batch.");
        }

        for (int index = 0; index < records.Count; index++)
        {
            ShareConsumeResult<int, int> record = records[index];
            if (record.Topic != _topic.Name || record.Partition != 0 || record.Offset != BaseOffset + index
                || record.Key != index || record.Value != index + 1 || record.DeliveryCount != ExpectedDeliveryCount(index)
                || record.TimestampMs != BaseTimestamp + index || record.Headers.Count != HeaderCount)
            {
                throw new InvalidOperationException("The parser changed record data or metadata.");
            }

            if (HeaderCount != 0
                && (record.Headers[0].Key != "kind" || record.Headers[0].IsValueNull
                    || (record.Headers[0].Value.Length != 1 || record.Headers[0].Value.Span[0] != 42)
                    || record.Headers[1].Key != "nullable" || !record.Headers[1].IsValueNull))
            {
                throw new InvalidOperationException("The parser changed header data or nullability.");
            }
        }
    }

    private sealed class ContextInt32Deserializer : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            int value = Serializers.Int32.Deserialize(data, context);
            // Models topic-aware decoding and key/value correlation without external I/O.
            if (context.Topic != "share-benchmark" || context.IsNull || context.Headers is not null
                || (context.Component == SerializationComponent.Key
                    ? !context.KeyData.IsEmpty
                    : context.KeyData.Length != 4 || Serializers.Int32.Deserialize(context.KeyData, default) + 1 != value))
            {
                throw new InvalidOperationException("Deserializer context does not match its record.");
            }

            return value;
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = Deserialize(data, context);
            return true;
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The context deserializer is warm.");
        }
    }

    private sealed class WarmInt32Deserializer : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.Int32.Deserialize(data, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = Deserialize(data, context);
            return true;
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("This benchmark models a warm deserializer.");
        }
    }

    // Models one schema/cache miss per batch. The deserializer's asynchronous preparation
    // cost is included equally in both APIs; no network service or per-record miss is assumed.
    private sealed class ColdInt32Deserializer : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        private bool _prepared;
        internal void Reset()
        {
            _prepared = false;
        }
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.Int32.Deserialize(data, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = _prepared ? Deserialize(data, context) : default;
            return _prepared;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            _prepared = true;
        }
    }
}
