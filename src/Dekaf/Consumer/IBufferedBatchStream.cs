namespace Dekaf.Consumer;

/// <summary>
/// A consume stream that can fill batches without treating the request for each further record as
/// proof that the previous one was processed.
/// </summary>
internal interface IBufferedBatchStream<TKey, TValue>
{
    /// <summary>
    /// Groups records into batches. Requesting the next batch proves the records of the previous one.
    /// </summary>
    IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> Batch(int batchSize);
}
