using BenchmarkDotNet.Attributes;
using Dekaf.ShareConsumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>Measures callback offset views separately from protocol-vector allocation.</summary>
[MemoryDiagnoser]
public class ShareAcknowledgedOffsetsBenchmarks
{
    private List<AcknowledgementBatchData> _batches = null!;

    [Params(64, 1024)]
    public int RecordCount
    {
        get; set;
    }
    [Params(false, true)]
    public bool Sparse
    {
        get; set;
    }
    [Params(1, 4)]
    public int BatchCount
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _batches = CreateBatches(RecordCount, Sparse, BatchCount);
        var offsets = new ShareAcknowledgedOffsets(_batches);
        if (offsets.Length != (Sparse ? (RecordCount + 1) / 2 : RecordCount))
        {
            throw new InvalidOperationException("The callback included an unacknowledged offset.");
        }

        long[] copy = new long[offsets.Length];
        offsets.CopyTo(copy);
        ShareAcknowledgedOffsets.Enumerator enumerator = offsets.GetEnumerator();
        for (int index = 0; index < copy.Length; index++)
        {
            if (!enumerator.MoveNext() || enumerator.Current != copy[index] || offsets[index] != copy[index])
            {
                throw new InvalidOperationException("Every access path must preserve batch boundaries.");
            }
        }

        if (enumerator.MoveNext() || enumerator.MoveNext())
        {
            throw new InvalidOperationException("An exhausted enumerator must remain exhausted.");
        }

        long expectedSum = 0;
        foreach (AcknowledgementBatchData batch in _batches)
        {
            for (int index = 0; index < batch.AcknowledgeTypes.Length; index++)
            {
                if (batch.AcknowledgeTypes[index] != (byte)AcknowledgeType.Gap)
                {
                    expectedSum += batch.FirstOffset + index;
                }
            }
        }

        if (CreateAndEnumerate() != expectedSum || CreateAndIndex() != expectedSum)
        {
            throw new InvalidOperationException("Indexed and enumerated offsets must cover the same acknowledged records.");
        }
    }

    internal static List<AcknowledgementBatchData> CreateBatches(int recordCount, bool sparse, int batchCount)
    {
        var batches = new List<AcknowledgementBatchData>(batchCount);
        int recordsPerBatch = recordCount / batchCount;
        for (int batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            byte[] types = new byte[recordsPerBatch];
            for (int index = 0; index < types.Length; index++)
            {
                types[index] = sparse && index % 2 != 0 ? (byte)AcknowledgeType.Gap : (byte)AcknowledgeType.Accept;
            }

            long firstOffset = batchIndex * (recordsPerBatch + 10L);
            batches.Add(new AcknowledgementBatchData(firstOffset, firstOffset + recordsPerBatch - 1, types));
        }

        return batches;
    }

    [Benchmark]
    public long CreateAndEnumerate()
    {
        var offsets = new ShareAcknowledgedOffsets(_batches);
        long sum = 0;
        foreach (long offset in offsets)
        {
            sum += offset;
        }

        return sum;
    }

    [Benchmark]
    public long CreateAndIndex()
    {
        var offsets = new ShareAcknowledgedOffsets(_batches);
        long sum = 0;
        for (int index = 0; index < offsets.Length; index++)
        {
            sum += offsets[index];
        }

        return sum;
    }
}
