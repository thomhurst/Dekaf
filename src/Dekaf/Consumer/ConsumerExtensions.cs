using System.Runtime.CompilerServices;

namespace Dekaf.Consumer;

/// <summary>
/// Extension methods for consuming messages with LINQ-like operators.
/// </summary>
public static class ConsumerExtensions
{
    /// <summary>
    /// Filters consumed messages based on a predicate.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="predicate">The filter predicate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of consume results that match the predicate.</returns>
    /// <remarks>
    /// Use this only to permanently ignore messages. Filtered messages are already consumed, so
    /// any commit that follows (including the default periodic auto-commit) advances past them
    /// and they are never redelivered to the consumer group. Skipped messages are dropped, not
    /// held back — do not use a stateful or time-based predicate to defer processing; pause
    /// consumption or park messages on a retry topic instead.
    /// </remarks>
    public static async IAsyncEnumerable<ConsumeResult<TKey, TValue>> Where<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        Func<ConsumeResult<TKey, TValue>, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);

        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (predicate(item))
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// Filters consumed messages and invokes an asynchronous callback for each filtered message.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="predicate">The filter predicate.</param>
    /// <param name="onFiltered">The callback invoked for messages that do not match the predicate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of consume results that match the predicate.</returns>
    /// <remarks>
    /// The callback completes before the next source message is requested. This allows manual-commit
    /// consumers to park a filtered message on a retry or dead-letter topic before processing and
    /// committing later offsets. This method does not suspend periodic auto-commit; use
    /// <see cref="OffsetCommitMode.Manual"/> when the callback must complete before any commit can
    /// advance past the filtered message. Callback failures stop enumeration.
    /// </remarks>
    public static async IAsyncEnumerable<ConsumeResult<TKey, TValue>> Where<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        Func<ConsumeResult<TKey, TValue>, bool> predicate,
        Func<ConsumeResult<TKey, TValue>, ValueTask> onFiltered,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(onFiltered);

        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (predicate(item))
            {
                yield return item;
                continue;
            }

            await onFiltered(item).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Projects each consume result into a new form.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="selector">The projection function.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of projected results.</returns>
    public static async IAsyncEnumerable<TResult> Select<TKey, TValue, TResult>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        Func<ConsumeResult<TKey, TValue>, TResult> selector,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return selector(item);
        }
    }

    /// <summary>
    /// Takes the first N consume results.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="count">The number of results to take.</param>
    /// <returns>An async enumerable of the first N consume results.</returns>
    /// <remarks>
    /// <inheritdoc cref="Take{TKey, TValue}(IAsyncEnumerable{ConsumeResult{TKey, TValue}}, int, CancellationToken)" path="/remarks/node()"/>
    /// </remarks>
    // C# prefers System.Linq.AsyncEnumerable.Take(source, count) to an overload that needs a default
    // argument, and that method cannot mark the last record as processed. Without a default argument,
    // the more specific source type selects this one.
    public static IAsyncEnumerable<ConsumeResult<TKey, TValue>> Take<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        int count)
    {
        return Take(source, count, CancellationToken.None);
    }

    /// <summary>
    /// Takes the first N consume results.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="count">The number of results to take.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of the first N consume results.</returns>
    /// <remarks>
    /// <para>
    /// When applied directly to <see cref="IKafkaConsumer{TKey, TValue}.ConsumeAsync(CancellationToken)"/>,
    /// a loop that finishes all <paramref name="count"/> records also marks the last one as processed,
    /// so automatic commits include it. No further record is fetched or waited for. Breaking or
    /// throwing on a record, including the last one, leaves that record uncommitted.
    /// </para>
    /// <para>
    /// With another operator in between, such as <c>Where</c>, the last record is not marked as
    /// processed and the next run of the consumer group reads it again. Call
    /// <see cref="IKafkaConsumer{TKey, TValue}.CommitAsync(CancellationToken)"/> after the loop to commit it.
    /// </para>
    /// </remarks>
    public static async IAsyncEnumerable<ConsumeResult<TKey, TValue>> Take<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        int count,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
        {
            yield break;
        }

        int taken = 0;
        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
            if (++taken >= count)
            {
                // The caller asked for another record, so it processed this one. A break or an
                // exception disposes the enumerator at the yield and does not get here.
                if (source is IProcessedRecordStream stream)
                {
                    await stream.MarkLastRecordProcessedAsync().ConfigureAwait(false);
                }

                yield break;
            }
        }
    }

    /// <summary>
    /// Batches consume results into groups of the specified size.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="batchSize">The size of each batch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of batches.</returns>
    /// <remarks>
    /// <para>
    /// A batch is returned only when it holds <paramref name="batchSize"/> records or the source
    /// ends. A live consumer stream does not normally end, so a partial batch waits for more records
    /// without a time limit. Cancellation is not a way to flush it: the partial batch is normally
    /// not returned. When records must not wait for a fixed count, use
    /// <see cref="IKafkaConsumer{TKey, TValue}.ConsumeBatchAsync(CancellationToken)"/>, which returns
    /// the records of one partition fetch.
    /// </para>
    /// <para>
    /// When applied directly to <see cref="KafkaConsumer{TKey, TValue}.ConsumeAsync(CancellationToken)"/>
    /// with <see cref="OffsetStoreTiming.AfterProcessing"/>, records in the batch become
    /// committable only when the next batch is requested. Breaking or throwing from the batch
    /// handler leaves the entire current batch unproven, including records from released fetches
    /// and multiple partitions. Explicit commits still vouch for every returned batch.
    /// </para>
    /// <para>
    /// When cancellation or an error ends that direct stream while a batch is still being filled, the
    /// batch is not returned. An explicit commit does not include its records, and the consumer
    /// moves back to the first of them, so the next read returns them again. This does not apply
    /// to <see cref="OffsetStoreTiming.OnDelivery"/>, which stores each record as it is read.
    /// </para>
    /// <para>
    /// Intervening operators or other source implementations may request records ahead of the
    /// batch handler and prove them early. After cancellation, an explicit commit without offsets
    /// can then include records of a batch that was not returned. For those sources, disable
    /// <see cref="ConsumerOptions.EnableAutoOffsetStore"/> and store offsets after success, or
    /// use <see cref="OffsetCommitMode.Manual"/> and commit after success.
    /// </para>
    /// <para>
    /// This method allocates a List and its backing array per batch. Deferred proof state is
    /// amortized per stream, fetch, and batch; record delivery adds no per-message allocation.
    /// </para>
    /// </remarks>
    public static async IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> Batch<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        if (source is KafkaConsumer<TKey, TValue>.ConsumeStream stream)
        {
            await foreach (IReadOnlyList<ConsumeResult<TKey, TValue>> buffered in stream.Batch(batchSize).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return buffered;
            }

            yield break;
        }

        var batch = new List<ConsumeResult<TKey, TValue>>(batchSize);

        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            batch.Add(item);
            if (batch.Count >= batchSize)
            {
                yield return batch;
                batch = new List<ConsumeResult<TKey, TValue>>(batchSize);
            }
        }

        // Yield any remaining items
        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    /// <summary>
    /// Skips consume results until a predicate is satisfied, then yields all remaining results.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="predicate">The predicate to check for each result.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of consume results after the predicate is satisfied.</returns>
    /// <remarks>
    /// The skipped prefix is consumed and dropped; once a commit advances past it the skip is
    /// permanent for the consumer group. To start from a known position without discarding
    /// messages, seek to the desired offset instead.
    /// </remarks>
    public static async IAsyncEnumerable<ConsumeResult<TKey, TValue>> SkipWhile<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        Func<ConsumeResult<TKey, TValue>, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);

        bool skipping = true;
        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (skipping && predicate(item))
            {
                continue;
            }

            skipping = false;
            yield return item;
        }
    }

    /// <summary>
    /// Takes consume results while a predicate is satisfied.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="source">The source async enumerable of consume results.</param>
    /// <param name="predicate">The predicate to check for each result.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of consume results while the predicate is satisfied.</returns>
    /// <remarks>
    /// <para>
    /// The first message that fails the predicate ends the sequence and is never yielded. With the
    /// default settings it is not committed, so the next run of the consumer group reads it first.
    /// </para>
    /// <para>
    /// To continue after that message, for example when it is an end marker, call
    /// <see cref="IKafkaConsumer{TKey, TValue}.CommitAsync(CancellationToken)"/> after the loop. This
    /// skips the message for the whole consumer group.
    /// </para>
    /// <para>
    /// With <see cref="ConsumerBuilder{TKey, TValue}.WithAtMostOnceProcessing"/>, the message is
    /// committed automatically and the next run starts after it.
    /// </para>
    /// </remarks>
    public static async IAsyncEnumerable<ConsumeResult<TKey, TValue>> TakeWhile<TKey, TValue>(
        this IAsyncEnumerable<ConsumeResult<TKey, TValue>> source,
        Func<ConsumeResult<TKey, TValue>, bool> predicate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);

        await foreach (ConsumeResult<TKey, TValue> item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!predicate(item))
            {
                yield break;
            }

            yield return item;
        }
    }

    /// <summary>
    /// Processes each consumed message with the specified async action.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="consumer">The consumer to read from.</param>
    /// <param name="processor">The async processor function.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when consumption is cancelled or the consumer is disposed.</returns>
    public static async Task ForEachAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        Func<ConsumeResult<TKey, TValue>, ValueTask> processor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);

        await foreach (ConsumeResult<TKey, TValue> result in consumer.ConsumeAsync(cancellationToken).ConfigureAwait(false))
        {
            await processor(result).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Processes each consumed message with the specified synchronous action.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="consumer">The consumer to read from.</param>
    /// <param name="processor">The processor action.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when consumption is cancelled or the consumer is disposed.</returns>
    public static async Task ForEachAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        Action<ConsumeResult<TKey, TValue>> processor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);

        await foreach (ConsumeResult<TKey, TValue> result in consumer.ConsumeAsync(cancellationToken).ConfigureAwait(false))
        {
            processor(result);
        }
    }
}
