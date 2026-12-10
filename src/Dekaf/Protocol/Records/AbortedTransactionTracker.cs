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
/// Each batch costs one scan of the partition's aborted transactions, never of the batches before it.
/// The flags come from a shared pool once per partition that lists aborted transactions; a partition
/// without any uses <see langword="default"/> and costs one null check per batch.
/// </remarks>
internal struct AbortedTransactionTracker : IDisposable
{
    private IReadOnlyList<AbortedTransaction>? _abortedTransactions;

    // _ended[i]: the control batch that ends _abortedTransactions[i] has been read.
    private bool[]? _ended;

    internal static AbortedTransactionTracker Create(IReadOnlyList<AbortedTransaction>? abortedTransactions)
    {
        if (abortedTransactions is not { Count: > 0 } aborted)
        {
            return default;
        }

        bool[] ended = ArrayPool<bool>.Shared.Rent(aborted.Count);
        Array.Clear(ended, 0, aborted.Count);
        return new AbortedTransactionTracker { _abortedTransactions = aborted, _ended = ended };
    }

    /// <summary>
    /// Reads the next batch of the partition, in log order, and returns whether it is a data batch of an
    /// aborted transaction. A control batch is never aborted; it may end its producer's current transaction.
    /// </summary>
    internal bool IsAbortedDataBatch(RecordBatchAttributes attributes, long producerId, long baseOffset)
    {
        if (_abortedTransactions is not { } aborted)
        {
            return false;
        }

        bool control = (attributes & RecordBatchAttributes.IsControlBatch) != 0;
        if (!control && (attributes & RecordBatchAttributes.IsTransactional) == 0)
        {
            return false;
        }

        bool[] ended = _ended!;
        for (int index = 0; index < aborted.Count; index++)
        {
            if (ended[index] || aborted[index].ProducerId != producerId)
            {
                continue;
            }

            // The producer's current aborted transaction. Nothing before its first offset belongs to it.
            if (baseOffset < aborted[index].FirstOffset)
            {
                return false;
            }

            if (control)
            {
                ended[index] = true;
                return false;
            }

            return true;
        }

        return false;
    }

    public void Dispose()
    {
        bool[]? ended = _ended;
        _ended = null;
        _abortedTransactions = null;
        if (ended is not null)
        {
            ArrayPool<bool>.Shared.Return(ended);
        }
    }
}
