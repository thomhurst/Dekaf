namespace Dekaf.Outbox;

/// <summary>
/// Optional store capability for reporting whether a bucket still has rows behind the batch it
/// returned.
/// </summary>
/// <remarks>
/// Without it the relay treats a batch shorter than <see cref="OutboxRelayOptions.BatchSize"/>
/// as the end of the bucket and waits for a notification or the next poll before reading it
/// again. A store that returns short batches while more rows are pending (a page size limit,
/// an ordering check that cuts a batch short) implements this so the relay reads the bucket
/// again at once.
/// </remarks>
public interface IOutboxBatchStore
{
    /// <summary>
    /// Reads the oldest unpublished rows for a bucket, exactly as
    /// <see cref="IOutboxStore.GetNextBatchAsync"/> does, and reports whether rows remain
    /// behind them.
    /// </summary>
    /// <remarks>
    /// The relay calls this instead of <see cref="IOutboxStore.GetNextBatchAsync"/>, under the
    /// same lease and ordering rules, and passes the returned messages to
    /// <see cref="IOutboxStore.MarkPublishedAsync"/>. Set <see cref="OutboxBatch.HasMore"/>
    /// whenever the batch may not reach the end of the bucket, even when it is empty because
    /// the store has to read again before it can return anything in order.
    /// </remarks>
    ValueTask<OutboxBatch> GetNextBatchWithContinuationAsync(
        int bucket,
        int maxCount,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A batch read from one bucket, and whether more rows remain behind it.
/// </summary>
public readonly struct OutboxBatch
{
    private readonly IReadOnlyList<OutboxMessage>? _messages;

    /// <summary>
    /// Creates a batch.
    /// </summary>
    /// <param name="messages">The rows read, in enqueue order.</param>
    /// <param name="hasMore">Whether rows may remain in the bucket behind <paramref name="messages"/>.</param>
    public OutboxBatch(IReadOnlyList<OutboxMessage> messages, bool hasMore)
    {
        ArgumentNullException.ThrowIfNull(messages);
        _messages = messages;
        HasMore = hasMore;
    }

    /// <summary>
    /// The rows read, in enqueue order. Empty for a default instance.
    /// </summary>
    public IReadOnlyList<OutboxMessage> Messages => _messages ?? [];

    /// <summary>
    /// Whether rows may remain in the bucket behind <see cref="Messages"/>, so the relay reads
    /// the bucket again without waiting for a notification or the next poll.
    /// </summary>
    public bool HasMore
    {
        get;
    }
}
