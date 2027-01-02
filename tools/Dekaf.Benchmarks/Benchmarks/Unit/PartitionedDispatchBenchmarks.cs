using System.Buffers.Binary;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Compares production handlers over one bounded partition lifetime. Per-record results
/// include amortized lane construction and benchmark coordination; broker I/O and the
/// outer runtime loop are excluded. These are not end-to-end latency or CPU measurements.
/// </summary>
[MemoryDiagnoser]
public class PartitionedDispatchBenchmarks
{
    private const int RecordCount = 128;
    private readonly bool[] _seen = new bool[RecordCount];
    private readonly long[] _lastByKey = new long[RecordCount];
    private ConsumeResult<int, int>[] _records = null!;
    private PartitionProcessor<int, int> _processor = null!;
    private Action<PartitionBatchProcessorContext<int, int>, ConsumeResult<int, int>>? _markProcessed;
    private TaskCompletionSource? _release;
    private int _handled;

    [ParamsAllValues]
    public DispatchScenario Scenario
    {
        get; set;
    }

    [Params(false, true)]
    public bool SuspendFirstHandler
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        bool distinct = Scenario is DispatchScenario.KeyRecordsDistinct or DispatchScenario.KeyBatchesDistinct;
        _records = PartitionedBenchmarkInput.CreateRecords(RecordCount, distinct);
        var options = new PartitionedProcessingOptions
        {
            Ordering = Scenario is DispatchScenario.PartitionRecords or DispatchScenario.PartitionBatches
                ? PartitionedProcessingOrder.Partition : PartitionedProcessingOrder.Key,
            MaxBufferedRecordsPerPartition = RecordCount,
            MaxConcurrentHandlersPerPartition = 1,
            MaxHandlerBatchSize = 16
        };
        if (Scenario == DispatchScenario.KeyBatchesWithWait)
        {
            // Baselines without this option retain their immediate dispatch behavior.
            typeof(PartitionedProcessingOptions).GetProperty("MaxHandlerBatchWait")?.SetValue(options, TimeSpan.FromSeconds(1));
        }

        bool batches = Scenario is DispatchScenario.PartitionBatches
            or DispatchScenario.KeyBatchesRepeated or DispatchScenario.KeyBatchesDistinct or DispatchScenario.KeyBatchesWithWait
            or DispatchScenario.KeyBatchesMarked;
        if (Scenario == DispatchScenario.KeyBatchesMarked)
        {
            // Older revisions cannot run this case. Fail there instead of measuring different work.
            MethodInfo mark = typeof(PartitionBatchProcessorContext<int, int>).GetMethod("MarkProcessed")
                ?? throw new NotSupportedException("This revision cannot mark single records of a batch.");
            _markProcessed = mark.CreateDelegate<Action<PartitionBatchProcessorContext<int, int>, ConsumeResult<int, int>>>();
        }

        MethodInfo factory = typeof(PartitionedConsumerExtensions).GetMethod(
            batches ? "CreateBatchProcessor" : "CreateRecordProcessor", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(int), typeof(int));
        Delegate handler = batches
            ? (PartitionBatchProcessor<int, int>)HandleBatch
            : (PartitionRecordProcessor<int, int>)HandleRecord;
        // Older revisions have no optional key comparer. Resolve this only during setup
        // so both revisions execute the same processor workload when compared.
        object?[] arguments = factory.GetParameters().Length switch
        {
            2 => [handler, options],
            3 => [handler, options, null],
            _ => throw new InvalidOperationException("Unexpected partition processor factory signature.")
        };
        _processor = (PartitionProcessor<int, int>)factory.Invoke(null, arguments)!;
        await Dispatch();
    }

    [Benchmark(OperationsPerInvoke = RecordCount)]
    public async ValueTask<long> Dispatch()
    {
        Array.Clear(_seen);
        Array.Fill(_lastByKey, -1);
        _handled = 0;
        // Synchronous continuations resume the suspended dispatch inline inside TrySetResult on
        // the benchmark thread. An asynchronous resume races a thread-pool worker against the
        // wait below and makes the suspend cases bimodal on hosted runners (#3688).
        _release = SuspendFirstHandler ? new TaskCompletionSource() : null;
        PartitionLane<int, int> lane = PartitionedBenchmarkInput.CreateLane(RecordCount);
        PartitionedBenchmarkInput.EnqueueRecords(lane, _records);

        // Complete the input without starting PartitionLane's Task.Run wrapper. The actual
        // processor factories still own handler dispatch, storage release and commit tracking.
        if (Scenario != DispatchScenario.KeyBatchesWithWait)
        {
            await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        }

        ValueTask processing = _processor(new PartitionProcessorContext<int, int>(lane), CancellationToken.None);
        if (Scenario == DispatchScenario.KeyBatchesWithWait)
        {
            await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        }

        bool suspended = !processing.IsCompleted && _handled != 0;
        _release?.TrySetResult();
        // A timed drain or a mark can resume on its queued wake before the handler signals completion.
        if (SuspendFirstHandler && Scenario is not (DispatchScenario.KeyBatchesWithWait or DispatchScenario.KeyBatchesMarked)
            && !processing.IsCompleted)
        {
            throw new InvalidOperationException("The suspended dispatch did not resume inline.");
        }

        await processing.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        if (SuspendFirstHandler && !suspended)
        {
            throw new InvalidOperationException("The first handler did not suspend dispatch.");
        }

        TopicPartitionOffset? checkpoint = lane.GetCommitOffset();
        if (_handled != RecordCount || checkpoint is not { Offset: RecordCount, LeaderEpoch: 7 }
            || lane.TryReadMessage(out _))
        {
            throw new InvalidOperationException("Dispatch lost records or produced an incorrect checkpoint.");
        }

        return checkpoint.Value.Offset;
    }

    private ValueTask HandleRecord(PartitionRecordProcessorContext<int, int> context,
        ConsumeResult<int, int> record, CancellationToken cancellationToken)
    {
        bool first = _handled == 0;
        Observe(record);
        return first && _release is not null ? new ValueTask(_release.Task) : default;
    }

    private ValueTask HandleBatch(PartitionBatchProcessorContext<int, int> context,
        IReadOnlyList<ConsumeResult<int, int>> records, CancellationToken cancellationToken)
    {
        bool first = _handled == 0;
        for (int index = 0; index < records.Count; index++)
        {
            Observe(records[index]);
            _markProcessed?.Invoke(context, records[index]);
        }

        return first && _release is not null ? new ValueTask(_release.Task) : default;
    }

    private void Observe(ConsumeResult<int, int> record)
    {
        int offset = checked((int)record.Offset);
        if (_seen[offset] || record.Offset <= _lastByKey[record.Key])
        {
            throw new InvalidOperationException("A record was duplicated or its key was processed out of order.");
        }

        _seen[offset] = true;
        _lastByKey[record.Key] = record.Offset;
        _handled++;
    }

    public enum DispatchScenario
    {
        PartitionRecords,
        PartitionBatches,
        KeyRecordsRepeated,
        KeyRecordsDistinct,
        KeyBatchesRepeated,
        KeyBatchesDistinct,
        KeyBatchesWithWait,
        KeyBatchesMarked
    }
}

/// <summary>Separates partition construction, publication and completion from handler scheduling.</summary>
[MemoryDiagnoser]
public class PartitionedOffsetTrackingBenchmarks
{
    private const int RecordCount = 128;
    private ConsumeResult<int, int>[] _records = null!;
    private readonly ConsumeResult<int, int>[] _delivered = new ConsumeResult<int, int>[RecordCount];

    [GlobalSetup]
    public void Setup()
    {
        _records = PartitionedBenchmarkInput.CreateRecords(RecordCount, distinct: false);
    }

    // All three rows use the same denominator: one partition lifetime / 128 records.
    [Benchmark(OperationsPerInvoke = RecordCount)]
    public object CreatePartition()
    {
        return PartitionedBenchmarkInput.CreateLane(RecordCount);
    }

    [Benchmark(OperationsPerInvoke = RecordCount)]
    public long CompleteInOrder()
    {
        PartitionLane<int, int> lane = CreateDeliveredLane();
        foreach (ConsumeResult<int, int> record in _delivered)
        {
            lane.MarkProcessed(record);
        }

        return CheckCheckpoint(lane);
    }

    [Benchmark(OperationsPerInvoke = RecordCount)]
    public long CompleteOutOfOrder()
    {
        PartitionLane<int, int> lane = CreateDeliveredLane();
        // Establish the low watermark, then leave offset 1 outstanding until all later
        // completions have accumulated. This exercises the real gap-tracking collections.
        lane.MarkProcessed(_delivered[0]);
        for (int index = RecordCount - 1; index >= 1; index--)
        {
            lane.MarkProcessed(_delivered[index]);
        }

        return CheckCheckpoint(lane);
    }

    private PartitionLane<int, int> CreateDeliveredLane()
    {
        PartitionLane<int, int> lane = PartitionedBenchmarkInput.CreateLane(RecordCount);
        // Completion requires the owner and predecessor index stamped by publication.
        // Include reservation and queue delivery in both tracking rows; the reusable
        // output array is fixture storage and does not add a per-invocation allocation.
        PartitionedBenchmarkInput.EnqueueRecords(lane, _records);
        for (int index = 0; index < RecordCount; index++)
        {
            if (!lane.TryReadMessage(out _delivered[index]))
            {
                throw new InvalidOperationException("Missing published record.");
            }
        }

        return lane;
    }

    private static long CheckCheckpoint(PartitionLane<int, int> lane)
    {
        TopicPartitionOffset? checkpoint = lane.GetCommitOffset();
        if (checkpoint is not { Offset: RecordCount, LeaderEpoch: 7 })
        {
            throw new InvalidOperationException("Completion tracking produced an incorrect checkpoint.");
        }

        return checkpoint.Value.Offset;
    }
}

internal static class PartitionedBenchmarkInput
{
    internal static PartitionLane<int, int> CreateLane(int capacity)
    {
        return new(
            new TopicPartition("dispatch", 0), capacity,
            static (_, _) => default, static _ =>
            {
            }, static (_, _) =>
            {
            });
    }

    internal static void EnqueueRecords(PartitionLane<int, int> lane, ConsumeResult<int, int>[] records)
    {
        OffsetCompletionBatch? batch = lane.CreateCompletionBatch(records.Length);
        int published = 0;
        try
        {
            foreach (ConsumeResult<int, int> record in records)
            {
                if (!lane.TryEnqueue(record, batch))
                {
                    throw new InvalidOperationException("The bounded input did not fit in the partition queue.");
                }

                published++;
            }
        }
        finally
        {
            lane.EndBatch(batch, published);
        }
    }

    internal static ConsumeResult<int, int>[] CreateRecords(int count, bool distinct)
    {
        var records = new ConsumeResult<int, int>[count];
        for (int index = 0; index < count; index++)
        {
            byte[] key = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(key, distinct ? index : 0);
            records[index] = new ConsumeResult<int, int>("dispatch", 0, index,
                key, false, key, false, null, 0, TimestampType.CreateTime, 7,
                Serializers.Int32, Serializers.Int32);
        }

        return records;
    }
}
