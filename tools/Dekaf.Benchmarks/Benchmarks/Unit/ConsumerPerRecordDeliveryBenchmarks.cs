using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state per-record delivery through the public <c>ConsumeAsync</c> stream and
/// <c>ConsumeOneAsync</c> over buffered fetches, without Docker or network I/O. Each invocation
/// queues one fetch and drains it, so per-fetch setup is amortized over
/// <see cref="RecordsPerFetch"/> records. The stream stays open across invocations, as in a
/// long-running consume loop. Auto commit mode publishes the active consumed position per record;
/// the serde parameter covers the raw-bytes, string and integer built-in deserializers. The
/// raw-bytes case ignores keys, as <c>ConsumeAsync&lt;Ignore, ReadOnlyMemory&lt;byte&gt;&gt;</c> in
/// the consumer-raw stress lane does.
/// </summary>
[MemoryDiagnoser]
public class ConsumerPerRecordDeliveryBenchmarks
{
    private const int RecordsPerFetch = 1_000;
    private const string Topic = "per-record-delivery";
    private const int Partition = 0;
    private static readonly TimeSpan s_pollTimeout = TimeSpan.FromSeconds(10);

    public enum SerdeKind
    {
        RawBytes,
        String,
        Int64,
    }

    private Record[] _records = null!;
    private CancellationTokenSource _streamCancellation = null!;
    private ConsumerFixture<Ignore, ReadOnlyMemory<byte>>? _rawBytes;
    private ConsumerFixture<string, string>? _strings;
    private ConsumerFixture<long, long>? _integers;

    [Params(SerdeKind.RawBytes, SerdeKind.String, SerdeKind.Int64)]
    public SerdeKind Serde
    {
        get; set;
    }

    [Params(false, true)]
    public bool AdaptiveFetchSizing
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _records = new Record[RecordsPerFetch];
        for (int index = 0; index < RecordsPerFetch; index++)
        {
            // Eight-byte payloads decode as Int64 and as short UTF-8 strings.
            byte[] key = new byte[sizeof(long)];
            byte[] value = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(key, 0x3030_3030_3030_3030L + index);
            BinaryPrimitives.WriteInt64BigEndian(value, 0x6161_6161_6161_6161L + index);
            _records[index] = new Record
            {
                OffsetDelta = index,
                TimestampDelta = index,
                Key = key,
                IsKeyNull = false,
                Value = value,
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0,
            };
        }

        _streamCancellation = new CancellationTokenSource();
        switch (Serde)
        {
            case SerdeKind.RawBytes:
                _rawBytes = new ConsumerFixture<Ignore, ReadOnlyMemory<byte>>(
                    Serializers.Ignore, Serializers.RawBytes, AdaptiveFetchSizing, _streamCancellation.Token);
                break;
            case SerdeKind.String:
                _strings = new ConsumerFixture<string, string>(
                    Serializers.String, Serializers.String, AdaptiveFetchSizing, _streamCancellation.Token);
                break;
            default:
                _integers = new ConsumerFixture<long, long>(
                    Serializers.Int64, Serializers.Int64, AdaptiveFetchSizing, _streamCancellation.Token);
                break;
        }
    }

    [Benchmark(OperationsPerInvoke = RecordsPerFetch)]
    public ValueTask<long> ConsumeAsyncStream()
    {
        return Serde switch
        {
            SerdeKind.RawBytes => _rawBytes!.DrainStreamAsync(_records),
            SerdeKind.String => _strings!.DrainStreamAsync(_records),
            _ => _integers!.DrainStreamAsync(_records),
        };
    }

    [Benchmark(OperationsPerInvoke = RecordsPerFetch)]
    public ValueTask<long> ConsumeOne()
    {
        return Serde switch
        {
            SerdeKind.RawBytes => _rawBytes!.DrainConsumeOneAsync(_records),
            SerdeKind.String => _strings!.DrainConsumeOneAsync(_records),
            _ => _integers!.DrainConsumeOneAsync(_records),
        };
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _streamCancellation.Cancel();
        if (_rawBytes is not null)
        {
            await _rawBytes.DisposeAsync().ConfigureAwait(false);
        }

        if (_strings is not null)
        {
            await _strings.DisposeAsync().ConfigureAwait(false);
        }

        if (_integers is not null)
        {
            await _integers.DisposeAsync().ConfigureAwait(false);
        }

        _streamCancellation.Dispose();
    }

    private sealed class ConsumerFixture<TKey, TValue> : IAsyncDisposable
    {
        private readonly KafkaConsumer<TKey, TValue> _consumer;
        private readonly Queue<PendingFetchData> _pendingFetches;
        private readonly CancellationToken _streamToken;
        private IAsyncEnumerator<ConsumeResult<TKey, TValue>>? _stream;
        private long _nextOffset;

        public ConsumerFixture(
            IDeserializer<TKey> keyDeserializer,
            IDeserializer<TValue> valueDeserializer,
            bool adaptiveFetchSizing,
            CancellationToken streamToken)
        {
            _consumer = new KafkaConsumer<TKey, TValue>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    OffsetCommitMode = OffsetCommitMode.Auto,
                    QueuedMinMessages = 1,
                    FetchMaxWaitMs = 200,
                    EnableAdaptiveFetchSizing = adaptiveFetchSizing,
                },
                keyDeserializer,
                valueDeserializer);
            BufferedConsumerHarness.InitializeForBufferedFastPath(_consumer, Topic, Partition);
            _pendingFetches = (Queue<PendingFetchData>)BufferedConsumerHarness.GetPrivateField(
                _consumer, "_pendingFetches")!;
            _streamToken = streamToken;
        }

        public async ValueTask<long> DrainStreamAsync(Record[] records)
        {
            long firstOffset = EnqueueFetch(records);
            // Queue the fetch before the first MoveNextAsync: the stream fetches from the
            // network only when nothing is buffered.
            _stream ??= _consumer.ConsumeAsync(_streamToken).GetAsyncEnumerator(_streamToken);
            long lastOffset = -1;
            for (int index = 0; index < records.Length; index++)
            {
                if (!await _stream.MoveNextAsync().ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The consume stream ended.");
                }

                lastOffset = _stream.Current.Offset;
            }

            return Verify(firstOffset, lastOffset, records.Length);
        }

        public async ValueTask<long> DrainConsumeOneAsync(Record[] records)
        {
            long firstOffset = EnqueueFetch(records);
            long lastOffset = -1;
            for (int index = 0; index < records.Length; index++)
            {
                ConsumeResult<TKey, TValue>? result = await _consumer.ConsumeOneAsync(s_pollTimeout)
                    .ConfigureAwait(false);
                lastOffset = result!.Value.Offset;
            }

            return Verify(firstOffset, lastOffset, records.Length);
        }

        public async ValueTask DisposeAsync()
        {
            if (_stream is not null)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }

            BufferedConsumerHarness.DrainPendingFetches(_consumer);
            await _consumer.DisposeAsync().ConfigureAwait(false);
        }

        private long EnqueueFetch(Record[] records)
        {
            var batch = RecordBatch.RentFromPool();
            batch.BaseOffset = _nextOffset;
            batch.BaseTimestamp = 1_700_000_000_000L;
            batch.MaxTimestamp = 1_700_000_000_000L + records.Length - 1;
            batch.LastOffsetDelta = records.Length - 1;
            batch.Attributes = RecordBatchAttributes.None;
            batch.Records = records;
            _pendingFetches.Enqueue(PendingFetchData.Create(Topic, Partition, [batch]));
            long firstOffset = _nextOffset;
            _nextOffset += records.Length;
            return firstOffset;
        }

        private static long Verify(long firstOffset, long lastOffset, int count)
        {
            if (lastOffset != firstOffset + count - 1)
            {
                throw new InvalidOperationException("The buffered fetch was not fully consumed.");
            }

            return lastOffset;
        }
    }
}
