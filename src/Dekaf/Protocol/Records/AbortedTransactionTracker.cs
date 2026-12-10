using System.Buffers;
using Dekaf.Protocol.Messages;

namespace Dekaf.Protocol.Records;

/// <summary>
/// Follows one fetched partition's aborted transactions through its batches in log order, so the fetch
/// parser can drop an aborted transaction's records before decompressing them. It applies the consumer's
/// rule (<c>PendingFetchData.ShouldSkipBatch</c>) in the same order: a producer's aborted transactions are
/// taken in list order, its transactional data batch at or past the current one's first offset belongs to
/// that transaction, and its control batch at or past that offset ends it.
/// </summary>
/// <remarks>
/// Create indexes the aborted transactions by producer once per partition (one sort). Each transactional
/// batch then costs a binary search for its producer and a cursor step, never a scan of the list or of the
/// batches before it. The index comes from a shared pool; a partition without aborted transactions uses
/// <see langword="default"/> and costs one null check per batch. Do not copy a created tracker: pass it by
/// <see langword="ref"/>, because its cursors live in the pooled index and <see cref="Dispose"/> returns it.
/// </remarks>
internal struct AbortedTransactionTracker : IDisposable
{
    // Sorted by producer, then list order. A producer's entries are contiguous; the first one holds the
    // producer's cursor: the position of its current aborted transaction, or -1 once all of them ended.
    private Entry[]? _entries;
    private int _count;

    internal static AbortedTransactionTracker Create(IReadOnlyList<AbortedTransaction>? abortedTransactions)
    {
        if (abortedTransactions is not { Count: > 0 } aborted)
        {
            return default;
        }

        int count = aborted.Count;
        Entry[] entries = ArrayPool<Entry>.Shared.Rent(count);
        for (int index = 0; index < count; index++)
        {
            AbortedTransaction transaction = aborted[index];
            entries[index] = new Entry(transaction.ProducerId, transaction.FirstOffset, index);
        }

        Span<Entry> sorted = entries.AsSpan(0, count);
        sorted.Sort();
        for (int index = 0; index < count; index++)
        {
            if (index == 0 || sorted[index - 1].ProducerId != sorted[index].ProducerId)
            {
                sorted[index].Cursor = index;
            }
        }

        return new AbortedTransactionTracker { _entries = entries, _count = count };
    }

    /// <summary>
    /// Reads the next batch of the partition, in log order, and returns whether it is a data batch of an
    /// aborted transaction. A control batch is never aborted; it may end its producer's current transaction.
    /// </summary>
    internal bool IsAbortedDataBatch(RecordBatchAttributes attributes, long producerId, long baseOffset)
    {
        if (_entries is not { } entries)
        {
            return false;
        }

        bool control = (attributes & RecordBatchAttributes.IsControlBatch) != 0;
        if (!control && (attributes & RecordBatchAttributes.IsTransactional) == 0)
        {
            return false;
        }

        int first = FindProducer(entries, _count, producerId);
        if (first < 0)
        {
            return false;
        }

        int current = entries[first].Cursor;

        // The producer's current aborted transaction. Nothing before its first offset belongs to it.
        if (current < 0 || baseOffset < entries[current].FirstOffset)
        {
            return false;
        }

        if (control)
        {
            int next = current + 1;
            entries[first].Cursor = next < _count && entries[next].ProducerId == producerId ? next : -1;
            return false;
        }

        return true;
    }

    // The first entry of the producer, or -1 when it has no aborted transaction here.
    private static int FindProducer(Entry[] entries, int count, long producerId)
    {
        int low = 0;
        int high = count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (entries[middle].ProducerId < producerId)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < count && entries[low].ProducerId == producerId ? low : -1;
    }

    public void Dispose()
    {
        Entry[]? entries = _entries;
        _entries = null;
        _count = 0;
        if (entries is not null)
        {
            ArrayPool<Entry>.Shared.Return(entries);
        }
    }

    private struct Entry(long producerId, long firstOffset, int listIndex) : IComparable<Entry>
    {
        public readonly long ProducerId = producerId;
        public readonly long FirstOffset = firstOffset;
        public readonly int ListIndex = listIndex;
        public int Cursor;

        public readonly int CompareTo(Entry other)
        {
            int byProducer = ProducerId.CompareTo(other.ProducerId);
            return byProducer != 0 ? byProducer : ListIndex.CompareTo(other.ListIndex);
        }
    }
}
