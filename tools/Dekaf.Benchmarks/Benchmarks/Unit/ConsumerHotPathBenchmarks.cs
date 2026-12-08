using System.Collections;
using System.Runtime.CompilerServices;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Consumer hot-path allocation benchmarks over already-parsed fetch records.
/// The setup mirrors the consume loop after protocol parsing so serializer payload
/// allocation is measured separately from batch/record traversal overhead.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(HotPathConfig))]
public class ConsumerHotPathBenchmarks
{
    private const int MessageCount = 1_000;
    private const int StackPageSize = 4096;
    private const int StackAlignment = 16;

    private readonly SingleRecordBatchList _batchList = new();
    private readonly BatchIterationEpoch _batchIterationEpoch = new();
    private readonly BatchIterationContinuation _canContinueBatchIteration =
        static _ => BatchIterationStatus.Continue;
    private readonly CachingStringDeserializer _cachedRepeatedStringValueDeserializer =
        new(Serializers.String, maxCachedBytes: 4 * 1024, maxCachedEntries: 128);
    private CachingStringDeserializer _uniqueValuesCachedStringDeserializer = null!;
    private Record[] _records = null!;
    private Record[] _recordsWithHeaders = null!;
    private Record[] _repeated1KbValueRecords = null!;
    private string _topic = null!;
    private long _timestampMs;
    private int _stackOffset;

    [GlobalSetup]
    public void Setup()
    {
        _topic = "consumer-hot-path";
        _timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _records = new Record[MessageCount];
        _recordsWithHeaders = new Record[MessageCount];
        Header[] headers =
        [
            new("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"u8.ToArray()),
            new("tracestate", "vendor=value"u8.ToArray()),
            new("correlation-id", "order-123456"u8.ToArray()),
            new("content-type", "application/json"u8.ToArray()),
            new("tenant-id", "tenant-a"u8.ToArray()),
            new("source", "benchmark"u8.ToArray()),
            new("attempt", "1"u8.ToArray()),
            new("nullable", value: null)
        ];

        for (int i = 0; i < MessageCount; i++)
        {
            byte[] key = Encoding.UTF8.GetBytes($"key-{i}");
            byte[] value = Encoding.UTF8.GetBytes($"value-{i}");

            _records[i] = new Record
            {
                OffsetDelta = i,
                TimestampDelta = i,
                Key = key,
                Value = value,
                IsKeyNull = false,
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0,
            };

            _recordsWithHeaders[i] = new Record
            {
                OffsetDelta = i,
                TimestampDelta = i,
                Key = key,
                Value = value,
                IsKeyNull = false,
                IsValueNull = false,
                Headers = headers,
                HeaderCount = headers.Length,
            };
        }

        // Unique per-record values keep this wrapper in observe (plain-decode) mode,
        // measuring the cache's steady-state overhead on high-cardinality traffic.
        _uniqueValuesCachedStringDeserializer =
            new CachingStringDeserializer(Serializers.String, maxCachedBytes: 4 * 1024, maxCachedEntries: 128);

        byte[] repeatedValue = Encoding.UTF8.GetBytes(new string('x', 1000));
        var context = new SerializationContext { Topic = _topic, Component = SerializationComponent.Value };
        CachingDeserializerWarmup.PromoteOrThrow(
            _cachedRepeatedStringValueDeserializer, context, [repeatedValue]);
        _repeated1KbValueRecords = new Record[MessageCount];
        for (int i = 0; i < MessageCount; i++)
        {
            byte[] key = Encoding.UTF8.GetBytes($"key-{i}");
            _repeated1KbValueRecords[i] = new Record
            {
                OffsetDelta = i,
                TimestampDelta = i,
                Key = key,
                Value = repeatedValue,
                IsKeyNull = false,
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0,
            };
        }

        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeRawBatch(pending);
        foreach (ConsumeRawRecord _ in batch)
        {
        }
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = MessageCount, Description = "Raw batch enumerate")]
    public int ConsumeRawBatch_Enumerate()
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeRawBatch(pending);
        int bytes = 0;

        foreach (ConsumeRawRecord record in batch)
        {
            bytes += record.Value.Length;
        }

        return bytes;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Raw batch enumerate (8 headers)")]
    public int ConsumeRawBatch_EnumerateWithHeaders()
    {
        using PendingFetchData pending = CreatePendingFetchData(_recordsWithHeaders);
        var batch = new ConsumeRawBatch(pending);
        int bytes = 0;

        foreach (ConsumeRawRecord record in batch)
        {
            bytes += record.Value.Length;
        }

        return bytes;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Raw batch guarded enumerate")]
    public int ConsumeRawBatch_GuardedEnumerate()
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeRawBatch(
            pending,
            new BatchIterationGuard(
                _batchIterationEpoch,
                _batchIterationEpoch.Version,
                _canContinueBatchIteration));
        int bytes = 0;

        foreach (ConsumeRawRecord record in batch)
        {
            bytes += record.Value.Length;
        }

        return bytes;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch raw bytes enumerate")]
    public int ConsumeBatch_RawBytes_Enumerate()
    {
        Span<byte> stackPadding = stackalloc byte[NextStackOffset()];

        return EnumerateRawBytes(stackPadding);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int EnumerateRawBytes(ReadOnlySpan<byte> _)
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeBatch<Ignore, ReadOnlyMemory<byte>>(
            pending,
            Serializers.Ignore,
            Serializers.RawBytes);
        int bytes = 0;

        foreach (ConsumeResult<Ignore, ReadOnlyMemory<byte>> result in batch)
        {
            bytes += result.Value.Length;
        }

        return bytes;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch raw bytes guarded enumerate")]
    public int ConsumeBatch_RawBytes_GuardedEnumerate()
    {
        Span<byte> stackPadding = stackalloc byte[NextStackOffset()];

        return EnumerateRawBytesGuarded(stackPadding);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int EnumerateRawBytesGuarded(ReadOnlySpan<byte> _)
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeBatch<Ignore, ReadOnlyMemory<byte>>(
            pending,
            Serializers.Ignore,
            Serializers.RawBytes,
            new BatchIterationGuard(
                _batchIterationEpoch,
                _batchIterationEpoch.Version,
                _canContinueBatchIteration));
        int bytes = 0;

        foreach (ConsumeResult<Ignore, ReadOnlyMemory<byte>> result in batch)
        {
            bytes += result.Value.Length;
        }

        return bytes;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch string deserialize")]
    public int ConsumeBatch_String_Deserialize()
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeBatch<string, string>(
            pending,
            Serializers.String,
            Serializers.String);
        int chars = 0;

        foreach (ConsumeResult<string, string> result in batch)
        {
            chars += result.Value.Length;
        }

        return chars;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch string cached deserialize (unique values, observe mode)")]
    public int ConsumeBatch_String_CachedDeserializeUniqueValues()
    {
        using PendingFetchData pending = CreatePendingFetchData();
        var batch = new ConsumeBatch<string, string>(
            pending,
            Serializers.String,
            _uniqueValuesCachedStringDeserializer);
        int chars = 0;

        foreach (ConsumeResult<string, string> result in batch)
        {
            chars += result.Value.Length;
        }

        return chars;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch repeated 1KB string deserialize")]
    public int ConsumeBatch_Repeated1KbString_Deserialize()
    {
        using PendingFetchData pending = CreatePendingFetchData(_repeated1KbValueRecords);
        var batch = new ConsumeBatch<string, string>(
            pending,
            Serializers.String,
            Serializers.String);
        int chars = 0;

        foreach (ConsumeResult<string, string> result in batch)
        {
            chars += result.Value.Length;
        }

        return chars;
    }

    [Benchmark(OperationsPerInvoke = MessageCount, Description = "Typed batch repeated 1KB string cached deserialize")]
    public int ConsumeBatch_Repeated1KbString_CachedDeserialize()
    {
        Span<byte> stackPadding = stackalloc byte[NextStackOffset()];

        return ConsumeRepeated1KbStringCached(stackPadding);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ConsumeRepeated1KbStringCached(ReadOnlySpan<byte> _)
    {
        using PendingFetchData pending = CreatePendingFetchData(_repeated1KbValueRecords);
        var batch = new ConsumeBatch<string, string>(
            pending,
            Serializers.String,
            _cachedRepeatedStringValueDeserializer);
        int chars = 0;

        foreach (ConsumeResult<string, string> result in batch)
        {
            chars += result.Value.Length;
        }

        return chars;
    }

    [Benchmark(Description = "Snapshot bound skips post-bound batch")]
    public bool SnapshotBound_SkipPostBoundBatch()
    {
        using PendingFetchData pending = CreatePendingFetchData(
            baseOffset: MessageCount,
            stopAtOffsetExclusive: 0);
        return pending.MoveNext();
    }

    // The time of some cases depends on the position of the stack within a page, which the OS randomizes for
    // each process: an unlucky position is 25% to 60% slower with the same compiled code. Those cases reserve
    // this many bytes of stack before they call their body, so every iteration averages over all positions.
    // The body takes the padding as an unused parameter to keep it alive, and must not be inlined, because
    // that would move its frame above the padding.
    private int NextStackOffset()
    {
        _stackOffset = (_stackOffset + StackAlignment) % StackPageSize;
        return _stackOffset;
    }

    private PendingFetchData CreatePendingFetchData(
        Record[]? records = null,
        long baseOffset = 0,
        long stopAtOffsetExclusive = -1)
    {
        var recordBatch = RecordBatch.RentFromPool();
        recordBatch.BaseOffset = baseOffset;
        recordBatch.BaseTimestamp = _timestampMs;
        recordBatch.MaxTimestamp = _timestampMs + MessageCount - 1;
        recordBatch.LastOffsetDelta = MessageCount - 1;
        recordBatch.Attributes = RecordBatchAttributes.None;
        recordBatch.Records = records ?? _records;

        _batchList.Batch = recordBatch;
        var pending = PendingFetchData.Create(
            _topic,
            partitionIndex: 0,
            _batchList,
            stopAtOffsetExclusive: stopAtOffsetExclusive);
        pending.EagerParseAll();
        return pending;
    }

    private sealed class HotPathConfig : ManualConfig
    {
        // The default gen0 budget follows the L3 size (16 MB to 80 MB on hosted runners), so the string cases
        // keep writing to memory outside the L2 cache and their time differs between processes running the same
        // code. 4 MB removes most of that difference; a smaller budget spends too much of the time in GC pauses.
        // The runtime reads the value as hexadecimal.
        private const string Gen0Size = "0x400000";

        public HotPathConfig()
        {
            AddJob(Job.ShortRun.WithEnvironmentVariable("DOTNET_GCgen0size", Gen0Size));
        }
    }

    private sealed class SingleRecordBatchList : IReadOnlyList<RecordBatch>
    {
        public RecordBatch Batch
        {
            get; set;
        } = null!;

        public int Count => 1;

        public RecordBatch this[int index]
        {
            get
            {
                return index == 0
                    ? Batch
                    : throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IEnumerator<RecordBatch> GetEnumerator()
        {
            yield return Batch;
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
