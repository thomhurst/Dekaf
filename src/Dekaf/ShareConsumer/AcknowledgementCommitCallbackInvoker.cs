using System.Buffers;

namespace Dekaf.ShareConsumer;

internal static class AcknowledgementCommitCallbackInvoker
{
    internal static void Invoke(
        ShareAcknowledgementCommitCallback callback,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        Dictionary<TopicPartition, Exception>? errors)
    {
        List<ShareAcknowledgementCommitResult>? additional = (acknowledgements as MixedAcquisitionAcknowledgements)?.Outcomes;
        int count = acknowledgements.Count + (additional?.Count ?? 0);
        ShareAcknowledgementCommitResult[] results = ArrayPool<ShareAcknowledgementCommitResult>.Shared.Rent(count);
        try
        {
            int index = 0;
            foreach ((TopicPartition topicPartition, List<AcknowledgementBatchData>? batches) in acknowledgements)
            {
                Exception? exception = null;
                errors?.TryGetValue(topicPartition, out exception);
                results[index++] = ShareAcknowledgementCommitResult.FromBatches(topicPartition, batches, exception);
            }

            additional?.CopyTo(results, index);
            System.Array.Sort(results, 0, count, ResultComparer.Instance);
            callback(results.AsSpan(0, count));
        }
        finally
        {
            ArrayPool<ShareAcknowledgementCommitResult>.Shared.Return(results, clearArray: true);
        }
    }

    private sealed class ResultComparer : IComparer<ShareAcknowledgementCommitResult>
    {
        internal static readonly ResultComparer Instance = new();

        public int Compare(
            ShareAcknowledgementCommitResult left,
            ShareAcknowledgementCommitResult right)
        {
            int topicComparison = string.CompareOrdinal(
                left.TopicPartition.Topic,
                right.TopicPartition.Topic);
            if (topicComparison != 0)
            {
                return topicComparison;
            }

            int partitionComparison = left.TopicPartition.Partition.CompareTo(right.TopicPartition.Partition);
            return partitionComparison != 0 ? partitionComparison : left.TopicId.CompareTo(right.TopicId);
        }
    }
}
