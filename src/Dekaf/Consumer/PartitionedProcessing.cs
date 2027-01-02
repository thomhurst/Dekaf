using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
#if !NET9_0_OR_GREATER
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.Consumer;

/// <summary>
/// Extension methods for high-level partitioned consumer processing.
/// </summary>
public static class PartitionedConsumerExtensions
{
    /// <summary>
    /// Runs one ordered asynchronous processor lane per assigned partition.
    /// </summary>
    public static async ValueTask RunPartitionedAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        PartitionProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);

        options ??= new PartitionedProcessingOptions();
        options.Validate();
        options.ValidatePartitionProcessor();
        ThrowIfAutoCommitUnderminesProcessedTracking(consumer, options);

        ILogger<PartitionedConsumerRuntime<TKey, TValue>>? logger = consumer is IConsumerLoggerFactorySource loggerSource
            ? loggerSource.LoggerFactory?.CreateLogger<PartitionedConsumerRuntime<TKey, TValue>>()
            : null;
        var runtime = new PartitionedConsumerRuntime<TKey, TValue>(
            consumer,
            processor,
            options,
            logger);
        await runtime.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a record handler for assigned partitions.
    /// </summary>
    /// <remarks>
    /// Key ordering compares byte arrays and byte memory slices by content. Other key types use
    /// <see cref="EqualityComparer{T}.Default"/>. Key contents must remain stable while their lane is active.
    /// </remarks>
    public static ValueTask RunPartitionedAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        PartitionRecordProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return RunRecordsCoreAsync(consumer, processor, options, null, cancellationToken);
    }

    /// <summary>
    /// Runs a record handler with a custom equality comparer for key-ordered processing.
    /// </summary>
    /// <remarks>
    /// The comparer operates on deserialized keys within each partition. Keys and their hash codes
    /// must remain stable until their processing lane is idle. Kafka null keys share a separate lane.
    /// A non-null Kafka key deserialized as null uses another lane without invoking the comparer.
    /// The comparer is ignored when ordering is by partition.
    /// </remarks>
    public static ValueTask RunPartitionedAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        PartitionRecordProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options,
        IEqualityComparer<TKey> keyComparer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyComparer);
        return RunRecordsCoreAsync(consumer, processor, options, keyComparer, cancellationToken);
    }

    private static async ValueTask RunRecordsCoreAsync<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        PartitionRecordProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options,
        IEqualityComparer<TKey>? keyComparer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);

        options ??= new PartitionedProcessingOptions();
        options.Validate();
        ThrowIfAutoCommitUnderminesProcessedTracking(consumer, options);

        ILogger<PartitionedConsumerRuntime<TKey, TValue>>? logger = consumer is IConsumerLoggerFactorySource loggerSource
            ? loggerSource.LoggerFactory?.CreateLogger<PartitionedConsumerRuntime<TKey, TValue>>()
            : null;
        var runtime = new PartitionedConsumerRuntime<TKey, TValue>(
            consumer,
            CreateRecordProcessor(processor, options, keyComparer),
            options,
            logger);
        await runtime.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a batch handler for assigned partitions.
    /// </summary>
    /// <remarks>
    /// Key ordering compares byte arrays and byte memory slices by content. Other key types use
    /// <see cref="EqualityComparer{T}.Default"/>. Key contents must remain stable while their lane is active.
    /// </remarks>
    public static ValueTask RunPartitionedBatchesAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return RunBatchesCoreAsync(consumer, processor, options, null, cancellationToken);
    }

    /// <summary>
    /// Runs a batch handler with a custom equality comparer for key-ordered processing.
    /// </summary>
    /// <remarks>
    /// The comparer operates on deserialized keys within each partition. Keys and their hash codes
    /// must remain stable until their processing lane is idle. Kafka null keys share a separate lane.
    /// A non-null Kafka key deserialized as null uses another lane without invoking the comparer.
    /// The comparer is ignored when ordering is by partition.
    /// </remarks>
    public static ValueTask RunPartitionedBatchesAsync<TKey, TValue>(
        this IKafkaConsumer<TKey, TValue> consumer,
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options,
        IEqualityComparer<TKey> keyComparer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyComparer);
        return RunBatchesCoreAsync(consumer, processor, options, keyComparer, cancellationToken);
    }

    private static async ValueTask RunBatchesCoreAsync<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions? options,
        IEqualityComparer<TKey>? keyComparer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);

        options ??= new PartitionedProcessingOptions();
        options.Validate();
        ThrowIfAutoCommitUnderminesProcessedTracking(consumer, options);

        ILogger<PartitionedConsumerRuntime<TKey, TValue>>? logger = consumer is IConsumerLoggerFactorySource loggerSource
            ? loggerSource.LoggerFactory?.CreateLogger<PartitionedConsumerRuntime<TKey, TValue>>()
            : null;
        var runtime = new PartitionedConsumerRuntime<TKey, TValue>(
            consumer,
            CreateBatchProcessor(processor, options, keyComparer),
            options,
            logger);
        await runtime.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static PartitionProcessor<TKey, TValue> CreateRecordProcessor<TKey, TValue>(
        PartitionRecordProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        IEqualityComparer<TKey>? keyComparer)
    {
        return options.Ordering == PartitionedProcessingOrder.Key
            ? (context, cancellationToken) => RunKeyOrderedRecordsAsync(context, processor, options, keyComparer, cancellationToken)
            : (context, cancellationToken) => RunPartitionOrderedRecordsAsync(context, processor, cancellationToken);
    }

    internal static PartitionProcessor<TKey, TValue> CreateBatchProcessor<TKey, TValue>(
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        IEqualityComparer<TKey>? keyComparer)
    {
        // One dispatcher lane preserves partition order while sharing the batch deadline logic.
        return options.Ordering == PartitionedProcessingOrder.Key
            || (options.MaxHandlerBatchWait > TimeSpan.Zero && options.MaxHandlerBatchSize > 1)
            ? (context, cancellationToken) => RunDispatchedBatchesAsync(context, processor, options, keyComparer, cancellationToken)
            : (context, cancellationToken) => RunPartitionOrderedBatchesAsync(context, processor, options, cancellationToken);
    }

    private static async ValueTask RunPartitionOrderedRecordsAsync<TKey, TValue>(
        PartitionProcessorContext<TKey, TValue> context,
        PartitionRecordProcessor<TKey, TValue> processor,
        CancellationToken cancellationToken)
    {
        var handlerContext = new PartitionRecordProcessorContext<TKey, TValue>(context);
        AutomaticPartitionProgress progress = context.EnableAutomaticCompletion();
        AsyncHandlerSlotWaiter? slot = context.CreateHandlerSlotWaiter();
        long completedRecords = 0L;

        while (await context.WaitToReadMessageAsync(cancellationToken).ConfigureAwait(false))
        {
            while (true)
            {
                // A consumer-wide handler slot is taken before the record leaves the lane queue,
                // so a record waiting for a handler still counts as buffered. Queue for a slot only
                // while a record is waiting: an empty lane must return to the channel wait so that a
                // drain completing its input ends the loop instead of waiting on another lane's handler.
                if (slot is not null && !slot.TryAcquire())
                {
                    if (!context.HasQueuedMessage)
                    {
                        break;
                    }

                    if (!await slot.WaitAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // A seek is discarding this lane: release its queued records without a slot.
                        context.TryReadMessage(out _);
                        break;
                    }
                }

                if (!context.TryReadMessage(out ConsumeResult<TKey, TValue> message))
                {
                    slot?.Release();
                    break;
                }

                try
                {
                    await processor(handlerContext, message, cancellationToken).ConfigureAwait(false);
                    if (!message.IsPartitionEof)
                    {
                        progress.MarkProcessed(message.Offset);
                        progress.Publish(message.Offset + 1, message.LeaderEpoch ?? -1, ++completedRecords);
                    }
                }
                finally
                {
                    message.ReleaseStorage();
                    slot?.Release();
                }
            }
        }
    }

    private static async ValueTask RunPartitionOrderedBatchesAsync<TKey, TValue>(
        PartitionProcessorContext<TKey, TValue> context,
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        CancellationToken cancellationToken)
    {
        var batch = new PartitionRecordBatch<TKey, TValue>(options.MaxHandlerBatchSize);
        AutomaticPartitionProgress progress = context.EnableAutomaticCompletion();
        var handlerContext = new PartitionBatchProcessorContext<TKey, TValue>(context, batch, progress);
        AsyncHandlerSlotWaiter? slot = context.CreateHandlerSlotWaiter();
        long completedRecords = 0L;

        while (await context.WaitToReadMessageAsync(cancellationToken).ConfigureAwait(false))
        {
            if (slot is not null && !await slot.AcquireAsync(cancellationToken).ConfigureAwait(false))
            {
                // A seek is discarding this lane: release its queued records without a slot.
                context.TryReadMessage(out _);
                continue;
            }

            PartitionRecordBatch<TKey, TValue> records = batch;
            bool succeeded = false;
            try
            {
                while (batch.Count < options.MaxHandlerBatchSize && context.TryReadMessage(out ConsumeResult<TKey, TValue> message))
                {
                    try
                    {
                        batch.Add(in message);
                    }
                    catch
                    {
                        message.ReleaseStorage();
                        throw;
                    }
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                handlerContext.Marks.Open(completedRecords);
                await processor(handlerContext, records, cancellationToken).ConfigureAwait(false);
                succeeded = true;

                long completedOffset = -1L;
                int leaderEpoch = -1;
                for (int i = 0; i < records.Count; i++)
                {
                    if (!records[i].IsPartitionEof)
                    {
                        progress.MarkProcessed(records[i].Offset);
                        completedOffset = records[i].Offset + 1;
                        leaderEpoch = records[i].LeaderEpoch ?? -1;
                        completedRecords++;
                    }
                }

                if (completedOffset >= 0)
                {
                    progress.Publish(completedOffset, leaderEpoch, completedRecords);
                }
            }
            finally
            {
                if (handlerContext.Marks.Close() && !succeeded)
                {
                    // Marks above a gap are completed records too, although no commit covers them.
                    progress.SetCompletedRecordTotal(completedRecords + handlerContext.Marks.Count);
                }

                handlerContext.Marks.Reset();
                for (int i = 0; i < records.Count; i++)
                {
                    records[i].ReleaseStorage();
                }

                batch.Clear();
                slot?.Release();
            }
        }
    }

    private static ValueTask RunKeyOrderedRecordsAsync<TKey, TValue>(
        PartitionProcessorContext<TKey, TValue> context,
        PartitionRecordProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        IEqualityComparer<TKey>? keyComparer,
        CancellationToken cancellationToken)
    {
        var handlerContext = new PartitionRecordProcessorContext<TKey, TValue>(context);
        var dispatcher = new KeyOrderedPartitionDispatcher<TKey, TValue>(
            context,
            maxBatchSize: 1,
            options.MaxConcurrentHandlersPerPartition,
            options.MaxBufferedRecordsPerPartition,
            (records, token) => processor(handlerContext, records[0], token),
            keyComparer, automaticCompletion: true,
            replayOnFailure: options.ErrorPolicy == PartitionWorkerErrorPolicy.Ignore);

        return dispatcher.RunAsync(cancellationToken);
    }

    private static ValueTask RunDispatchedBatchesAsync<TKey, TValue>(
        PartitionProcessorContext<TKey, TValue> context,
        PartitionBatchProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        IEqualityComparer<TKey>? keyComparer,
        CancellationToken cancellationToken)
    {
        var dispatcher = new KeyOrderedPartitionDispatcher<TKey, TValue>(
            context,
            options.MaxHandlerBatchSize,
            options.Ordering == PartitionedProcessingOrder.Key ? options.MaxConcurrentHandlersPerPartition : 1,
            options.MaxBufferedRecordsPerPartition,
            (records, token) =>
            {
                // Each worker reuses its batch storage, so its handler context is created once.
                var batch = (PartitionRecordBatch<TKey, TValue>)records;
                PartitionBatchProcessorContext<TKey, TValue> handlerContext = batch.Context ??= new PartitionBatchProcessorContext<TKey, TValue>(context, batch, context.AutomaticProgress!);
                handlerContext.Marks.Open();
                return processor(handlerContext, batch, token);
            },
            options.Ordering == PartitionedProcessingOrder.Key ? keyComparer : null,
            automaticCompletion: true,
            options.MaxHandlerBatchWait,
            partitionOrdered: options.Ordering == PartitionedProcessingOrder.Partition,
            replayOnFailure: options.ErrorPolicy == PartitionWorkerErrorPolicy.Ignore);

        return dispatcher.RunAsync(cancellationToken);
    }

    private static void ThrowIfAutoCommitUnderminesProcessedTracking<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        PartitionedProcessingOptions options)
    {
        if (!options.IsRuntimeManagedCommitPolicy)
        {
            return;
        }

        if (consumer is IConsumerCommitConfiguration
            {
                OffsetCommitMode: OffsetCommitMode.Auto,
                EnableAutoOffsetStore: true,
                HasConsumerGroup: true
            })
        {
            throw new InvalidOperationException(
                $"Partitioned processing with {nameof(PartitionCommitPolicy)}.{options.CommitPolicy} is incompatible " +
                $"with the consumer's {nameof(OffsetCommitMode)}.{nameof(OffsetCommitMode.Auto)} + automatic offset " +
                "store: consumed positions are staged and committed in the background regardless of MarkProcessed, " +
                "so a failed handler would not prevent its message from being committed. Configure the consumer with " +
                "WithOffsetCommitMode(OffsetCommitMode.Manual) or WithAutoOffsetStore(false), or use " +
                $"{nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.UserManaged)} if you accept " +
                "auto-commit semantics.");
        }
    }
}

internal interface IConsumerLoggerFactorySource
{
    ILoggerFactory? LoggerFactory
    {
        get;
    }
}

/// <summary>
/// Processes all messages for one assigned partition.
/// </summary>
public delegate ValueTask PartitionProcessor<TKey, TValue>(
    PartitionProcessorContext<TKey, TValue> context,
    CancellationToken cancellationToken);

/// <summary>
/// Processes one consumed record from a partitioned runtime lane.
/// </summary>
public delegate ValueTask PartitionRecordProcessor<TKey, TValue>(
    PartitionRecordProcessorContext<TKey, TValue> context,
    ConsumeResult<TKey, TValue> message,
    CancellationToken cancellationToken);

/// <summary>
/// Processes a batch of consumed records from a partitioned runtime lane.
/// </summary>
/// <remarks>
/// The batch view and borrowed record data remain valid until the handler completes.
/// Copy records and any borrowed data before retaining them beyond that boundary.
/// </remarks>
public delegate ValueTask PartitionBatchProcessor<TKey, TValue>(
    PartitionBatchProcessorContext<TKey, TValue> context,
    IReadOnlyList<ConsumeResult<TKey, TValue>> messages,
    CancellationToken cancellationToken);

/// <summary>
/// Partition-scoped processing context.
/// </summary>
public sealed class PartitionProcessorContext<TKey, TValue>
{
    private readonly PartitionLane<TKey, TValue> _lane;

    internal PartitionProcessorContext(PartitionLane<TKey, TValue> lane)
    {
        _lane = lane;
    }

    internal KeyOrderedReplay? Replay
    {
        get
        {
            return _lane.Replay;
        }
        set
        {
            _lane.Replay = value;
        }
    }

    /// <summary>
    /// Gets the partition owned by this processor.
    /// </summary>
    public TopicPartition TopicPartition => _lane.TopicPartition;

    /// <summary>
    /// Gets the ordered message stream for this partition.
    /// </summary>
    /// <remarks>
    /// Borrowed key/value data and lazy headers remain valid until the enumerator advances
    /// or is disposed. Copy borrowed data before retaining it beyond that boundary.
    /// </remarks>
    public IAsyncEnumerable<ConsumeResult<TKey, TValue>> Messages => _lane.Messages;

    /// <summary>
    /// Gets the token signaled when this partition processor should stop.
    /// </summary>
    public CancellationToken StoppingToken => _lane.StoppingToken;

    /// <summary>
    /// Gets the token signaled as soon as this partition starts stopping, for any reason
    /// (revoke, loss, seek, failure or shutdown) and under either <see cref="PartitionStopPolicy"/>.
    /// </summary>
    /// <remarks>
    /// Under <see cref="PartitionStopPolicy.Drain"/>, <see cref="StoppingToken"/> is signaled only once
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/> expires. A handler waiting on something
    /// outside Kafka can observe this token instead and throw <see cref="OperationCanceledException"/>
    /// to leave without completing its records; the stop then finishes without failing the run, and
    /// the records it did not complete are replayed from the committed offset.
    /// </remarks>
    public CancellationToken StopRequestedToken => _lane.StopRequestedToken;

    /// <summary>
    /// Marks a message as processed and eligible for commit.
    /// </summary>
    public void MarkProcessed(ConsumeResult<TKey, TValue> message)
    {
        _lane.MarkProcessed(message);
    }

    /// <summary>
    /// Commits the last offset marked as processed for this partition.
    /// </summary>
    public ValueTask CommitProcessedAsync(CancellationToken cancellationToken = default)
    {
        return _lane.CommitProcessedAsync(cancellationToken);
    }

    /// <summary>
    /// Gets the last message offset marked as processed for this partition.
    /// </summary>
    public long? LastProcessedOffset => _lane.LastProcessedOffset;

    internal ValueTask<bool> WaitToReadMessageAsync(CancellationToken cancellationToken)
    {
        return _lane.WaitToReadMessageAsync(cancellationToken);
    }

    internal bool TryReadMessage(out ConsumeResult<TKey, TValue> message)
    {
        return _lane.TryReadMessage(out message);
    }

    /// <summary>Gets whether a record is queued for this processor, without reading it.</summary>
    internal bool HasQueuedMessage => _lane.HasQueuedMessage;

    internal AutomaticPartitionProgress EnableAutomaticCompletion()
    {
        return _lane.EnableAutomaticCompletion();
    }

    /// <summary>Gets the progress of an automatic processor, or null before it starts.</summary>
    internal AutomaticPartitionProgress? AutomaticProgress => _lane.AutomaticProgress;

    /// <summary>Gets the consumer-wide handler limit, or null when handlers are not limited across lanes.</summary>
    internal HandlerSlotLimiter? HandlerSlots => _lane.HandlerSlots;

    /// <summary>
    /// Creates this processor's handler slot waiter. A seek that discards the lane's queued
    /// records interrupts its waits, so the processor never waits on another lane's handler to stop.
    /// </summary>
    internal AsyncHandlerSlotWaiter? CreateHandlerSlotWaiter()
    {
        if (_lane.HandlerSlots is not { } slots)
        {
            return null;
        }

        var waiter = new AsyncHandlerSlotWaiter(slots);
        _lane.InterruptOnDiscard(waiter);
        return waiter;
    }

    /// <summary>
    /// Keeps records counted against the consumer-wide buffer after this lane's processor reads them.
    /// The caller releases them through the returned budget when a handler takes them.
    /// </summary>
    internal PartitionedBufferBudget? DeferBufferRelease()
    {
        return _lane.DeferBufferRelease();
    }

    internal void DiscardUndispatchedReads(long previousOffset)
    {
        _lane.DiscardUndispatchedReads(previousOffset);
    }

    internal bool IsDiscardingQueuedRecords => _lane.IsDiscardingQueuedRecords;

    internal bool ShouldFlushBatches => _lane.ShouldFlushBatches;

    internal bool IsCancelling => _lane.IsCancelling;

    internal void RecordUndelivered(in ConsumeResult<TKey, TValue> record)
    {
        _lane.RecordUndelivered(in record);
    }

    internal void RegisterDispatcher(AsyncAutoResetSignal signal)
    {
        _lane.RegisterDispatcher(signal);
    }

    internal void RegisterBatchFlushWake(AsyncAutoResetSignal signal)
    {
        _lane.RegisterBatchFlushWake(signal);
    }

    /// <summary>Signals <see cref="StopRequestedToken"/> so parked handlers leave during failure cleanup.</summary>
    internal Task RequestStopAsync()
    {
        return _lane.RequestStopAsync();
    }
}

/// <summary>
/// Partition-scoped context for record handlers.
/// </summary>
public sealed class PartitionRecordProcessorContext<TKey, TValue>
{
    private readonly PartitionProcessorContext<TKey, TValue> _partition;

    internal PartitionRecordProcessorContext(PartitionProcessorContext<TKey, TValue> partition)
    {
        _partition = partition;
    }

    /// <summary>
    /// Gets the partition owned by this handler.
    /// </summary>
    public TopicPartition TopicPartition => _partition.TopicPartition;

    /// <summary>
    /// Gets the token signaled when this partition handler should stop.
    /// </summary>
    public CancellationToken StoppingToken => _partition.StoppingToken;

    /// <summary>
    /// Gets the token signaled as soon as this partition starts stopping, for any reason
    /// (revoke, loss, seek, failure or shutdown) and under either <see cref="PartitionStopPolicy"/>.
    /// </summary>
    /// <remarks>
    /// Under <see cref="PartitionStopPolicy.Drain"/>, <see cref="StoppingToken"/> is signaled only once
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/> expires. A handler waiting on something
    /// outside Kafka can observe this token instead and throw <see cref="OperationCanceledException"/>
    /// to leave without completing its records; the stop then finishes without failing the run, and
    /// the records it did not complete are replayed from the committed offset.
    /// </remarks>
    public CancellationToken StopRequestedToken => _partition.StopRequestedToken;

    /// <summary>
    /// Commits the last contiguous offset completed for this partition.
    /// </summary>
    public ValueTask CommitProcessedAsync(CancellationToken cancellationToken = default)
    {
        return _partition.CommitProcessedAsync(cancellationToken);
    }

    /// <summary>
    /// Gets the highest message offset marked as processed for this partition.
    /// </summary>
    public long? LastProcessedOffset => _partition.LastProcessedOffset;
}

/// <summary>
/// Partition-scoped context for batch handlers.
/// </summary>
public sealed class PartitionBatchProcessorContext<TKey, TValue>
{
    private readonly PartitionProcessorContext<TKey, TValue> _partition;

    internal PartitionBatchProcessorContext(
        PartitionProcessorContext<TKey, TValue> partition,
        PartitionRecordBatch<TKey, TValue> batch,
        AutomaticPartitionProgress progress)
    {
        _partition = partition;
        Marks = new PartitionBatchMarks<TKey, TValue>(partition.TopicPartition, batch, progress);
    }

    internal PartitionBatchMarks<TKey, TValue> Marks
    {
        get;
    }

    /// <summary>
    /// Gets the partition owned by this handler.
    /// </summary>
    public TopicPartition TopicPartition => _partition.TopicPartition;

    /// <summary>
    /// Gets the token signaled when this partition handler should stop.
    /// </summary>
    public CancellationToken StoppingToken => _partition.StoppingToken;

    /// <summary>
    /// Gets the token signaled as soon as this partition starts stopping, for any reason
    /// (revoke, loss, seek, failure or shutdown) and under either <see cref="PartitionStopPolicy"/>.
    /// </summary>
    /// <remarks>
    /// Under <see cref="PartitionStopPolicy.Drain"/>, <see cref="StoppingToken"/> is signaled only once
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/> expires. A handler waiting on something
    /// outside Kafka can observe this token instead and throw <see cref="OperationCanceledException"/>
    /// to leave without completing its records; the stop then finishes without failing the run, and
    /// the records it did not complete are replayed from the committed offset.
    /// </remarks>
    public CancellationToken StopRequestedToken => _partition.StopRequestedToken;

    /// <summary>
    /// Marks a message of the current batch as processed and eligible for commit before the handler returns.
    /// </summary>
    /// <remarks>
    /// Use it when a handler can finish part of its batch and then give up the rest. A commit still covers
    /// only offsets without a gap before them. If the handler throws, the messages it marked stay processed;
    /// if it returns, every remaining message of the batch is marked too. Finish all work for a message
    /// before marking it.
    /// <para>
    /// With <see cref="PartitionCommitPolicy.CommitCompletedInTransaction"/>, giving up any message aborts
    /// the open transaction, so the messages marked in it are processed again.
    /// </para>
    /// <para>
    /// This method is safe to call from several threads. Marking a message twice, marking a message outside
    /// the current batch, or calling this after the handler finished has no effect.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The message belongs to another partition or an earlier delivery of the partition.
    /// </exception>
    public void MarkProcessed(ConsumeResult<TKey, TValue> message)
    {
        Marks.MarkProcessed(in message);
    }

    /// <summary>
    /// Commits the last contiguous offset completed for this partition.
    /// </summary>
    public ValueTask CommitProcessedAsync(CancellationToken cancellationToken = default)
    {
        return _partition.CommitProcessedAsync(cancellationToken);
    }

    /// <summary>
    /// Gets the highest message offset marked as processed for this partition.
    /// </summary>
    public long? LastProcessedOffset => _partition.LastProcessedOffset;
}

/// <summary>
/// Options for partitioned consumer processing.
/// </summary>
public sealed class PartitionedProcessingOptions
{
    // The longest duration that CancellationTokenSource, Task.Delay and Task.WaitAsync accept.
#if NETSTANDARD2_0
    // .NET Framework, which can load this build, has the lower limit.
    private static readonly TimeSpan s_maxTimerDuration = TimeSpan.FromMilliseconds(int.MaxValue);
#else
    private static readonly TimeSpan s_maxTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
#endif

    /// <summary>
    /// Gets the maximum queued records per partition lane.
    /// </summary>
    public int MaxBufferedRecordsPerPartition
    {
        get; init;
    } = 256;

    /// <summary>
    /// Gets the ordering scope used by record and batch handler overloads.
    /// </summary>
    public PartitionedProcessingOrder Ordering
    {
        get; init;
    } = PartitionedProcessingOrder.Partition;

    /// <summary>
    /// Gets the maximum concurrent record or batch handlers per partition when <see cref="Ordering"/> is <see cref="PartitionedProcessingOrder.Key"/>.
    /// </summary>
    public int MaxConcurrentHandlersPerPartition
    {
        get; init;
    } = 1;

    /// <summary>
    /// Gets the maximum concurrent record or batch handlers across all partitions, or null for no
    /// consumer-wide limit.
    /// </summary>
    /// <remarks>
    /// Partitions waiting for a handler are served in arrival order, and each partition waits for
    /// at most one handler at a time, so a busy partition cannot starve the others. Records waiting
    /// for a handler stay buffered. Requires a record or batch handler overload.
    /// </remarks>
    public int? MaxConcurrentHandlers
    {
        get; init;
    }

    /// <summary>
    /// Gets the maximum records buffered across all partitions, or null for no consumer-wide limit.
    /// </summary>
    /// <remarks>
    /// A record counts from when the runtime queues it until a handler receives it, including
    /// records a key-ordered partition holds while their key or a handler is busy.
    /// When a record would exceed the limit, <see cref="BackpressureMode"/> applies to its
    /// partition: <see cref="PartitionBackpressureMode.PauseResume"/> pauses it until the
    /// consumer-wide buffer drains to half the limit, and
    /// <see cref="PartitionBackpressureMode.AwaitCapacity"/> waits for capacity.
    /// <see cref="MaxBufferedRecordsPerPartition"/> still applies to each partition.
    /// </remarks>
    public int? MaxBufferedRecords
    {
        get; init;
    }

    /// <summary>
    /// Gets the maximum number of records passed to a batch handler invocation.
    /// </summary>
    /// <remarks>
    /// In key-ordered mode, the buffered-record budget is divided across the configured
    /// workers. The effective worker count is the smaller of
    /// <see cref="MaxConcurrentHandlersPerPartition"/> and <see cref="MaxBufferedRecordsPerPartition"/>.
    /// Each batch is additionally capped at the buffered-record budget divided by that
    /// worker count, rounded down. For example, a buffer of 256 records and four workers
    /// cap batches at 64 records even when this property is 100. Increase the buffer to
    /// at least 400 to permit 100-record batches with four workers. Batches can be smaller
    /// when fewer records are available for their key.
    /// </remarks>
    public int MaxHandlerBatchSize
    {
        get; init;
    } = 1;

    /// <summary>
    /// Gets the maximum time to collect a batch from its first record, per key or partition.
    /// Zero dispatches available records immediately. A full batch or a drain ends the wait early.
    /// A transaction commit also ends the wait for records already read.
    /// Partition order uses one worker, so a positive wait caps batches at <see cref="MaxBufferedRecordsPerPartition"/>.
    /// The value must be nonnegative and at most 2,147,483,647 milliseconds.
    /// </summary>
    public TimeSpan MaxHandlerBatchWait
    {
        get; init;
    }

    /// <summary>
    /// Gets how the runtime applies backpressure when a partition lane is full.
    /// </summary>
    public PartitionBackpressureMode BackpressureMode
    {
        get; init;
    } = PartitionBackpressureMode.PauseResume;

    /// <summary>
    /// Gets how partition processors stop during revoke, lost assignment, or shutdown.
    /// </summary>
    public PartitionStopPolicy StopPolicy
    {
        get; init;
    } = PartitionStopPolicy.Drain;

    /// <summary>
    /// Gets the maximum time to wait for a partition processor to stop.
    /// </summary>
    /// <remarks>
    /// Must be between <see cref="TimeSpan.Zero"/> and 4,294,967,294 milliseconds (about 49.7 days), or
    /// <see cref="Timeout.InfiniteTimeSpan"/> for no limit. The .NET Standard 2.0 build allows at most
    /// 2,147,483,647 milliseconds (about 24.8 days).
    /// </remarks>
    public TimeSpan StopTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how processor failures affect the partitioned run.
    /// </summary>
    public PartitionWorkerErrorPolicy ErrorPolicy
    {
        get; init;
    } = PartitionWorkerErrorPolicy.StopConsumer;

    /// <summary>
    /// Gets the first delay before restarting a failed lane when <see cref="ErrorPolicy"/> is <see cref="PartitionWorkerErrorPolicy.Ignore"/>.
    /// The value must be greater than <see cref="TimeSpan.Zero"/> and at most 4,294,967,294 milliseconds
    /// (about 49.7 days). The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </summary>
    public TimeSpan IgnoreRestartBackoff
    {
        get; init;
    } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets the maximum exponential restart delay for failed lanes when <see cref="ErrorPolicy"/> is <see cref="PartitionWorkerErrorPolicy.Ignore"/>.
    /// The value must be at least <see cref="IgnoreRestartBackoff"/>. A value above the largest valid <see cref="IgnoreRestartBackoff"/>
    /// is accepted, but the delay never exceeds that limit.
    /// </summary>
    public TimeSpan IgnoreRestartBackoffMax
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets how completed partition offsets are committed.
    /// </summary>
    public PartitionCommitPolicy CommitPolicy
    {
        get; init;
    } = PartitionCommitPolicy.CommitCompletedOnRevoke;

    /// <summary>
    /// Gets the interval for periodic completed-offset commits.
    /// </summary>
    public TimeSpan CommitInterval
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the monitor that reports the run's in-flight work, or <see langword="null"/> to disable monitoring.
    /// </summary>
    /// <remarks>
    /// Read <see cref="PartitionedProcessingMonitor.OldestOutstandingRecordAt"/> from health checks while the run is active.
    /// A monitor observes one run at a time.
    /// </remarks>
    public PartitionedProcessingMonitor? Monitor
    {
        get; init;
    }

    /// <summary>
    /// Gets an optional control that seeks partitions while the run is active.
    /// </summary>
    /// <remarks>
    /// A control attaches to one active run at a time; starting a second run with the same control
    /// while the first is active throws <see cref="InvalidOperationException"/>.
    /// </remarks>
    public PartitionedProcessingControl? Control
    {
        get; init;
    }

    /// <summary>
    /// Gets an optional observer called before and after each commit the runtime sends under a
    /// runtime-managed <see cref="CommitPolicy"/>: periodic, revoke, partition stop and seek commits.
    /// </summary>
    /// <remarks>
    /// Commits a handler requests through <see cref="PartitionProcessorContext{TKey, TValue}.CommitProcessedAsync"/>
    /// are not observed; the handler can instrument that call itself.
    /// </remarks>
    public IOffsetCommitObserver? CommitObserver
    {
        get; init;
    }

    /// <summary>
    /// Gets the transactional producer whose transactions carry the run's commits under
    /// <see cref="PartitionCommitPolicy.CommitCompletedInTransaction"/>.
    /// </summary>
    /// <remarks>
    /// Required by that policy and rejected by the others. Create it with
    /// <see cref="PartitionedTransactionalProducer.Create{TKey, TValue}"/>.
    /// </remarks>
    public PartitionedTransactionalProducer? TransactionalProducer
    {
        get; init;
    }

    /// <summary>
    /// Gets an optional callback invoked once for each transaction the run owns under
    /// <see cref="PartitionCommitPolicy.CommitCompletedInTransaction"/>, including empty transactions
    /// and transactions aborted before an offset commit.
    /// </summary>
    /// <remarks>
    /// The callback runs inline before the next transaction begins or the run returns. Keep it
    /// short. Callback exceptions are logged and processing continues. Other commit policies
    /// own no transactions and never invoke the callback.
    /// </remarks>
    public Action<PartitionedTransactionOutcome>? OnTransactionCompleted
    {
        get; init;
    }

    // Runs on the runtime loop after a seek marks a lane to discard its queued records and before
    // the lane stops, so tests can release an in-flight handler at a deterministic point.
    internal Action<TopicPartition>? SeekDiscardingLaneForTest
    {
        get; init;
    }

    /// <summary>
    /// True when the runtime itself commits completed offsets based on MarkProcessed tracking.
    /// </summary>
    internal bool IsRuntimeManagedCommitPolicy => CommitPolicy
        is PartitionCommitPolicy.CommitCompletedOnRevoke
        or PartitionCommitPolicy.CommitCompletedPeriodically
        or PartitionCommitPolicy.CommitCompletedInTransaction;

    internal bool IsTransactionalCommitPolicy => CommitPolicy == PartitionCommitPolicy.CommitCompletedInTransaction;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBufferedRecordsPerPartition, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrentHandlersPerPartition, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHandlerBatchSize, 1);

        if (MaxHandlerBatchWait < TimeSpan.Zero || MaxHandlerBatchWait.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxHandlerBatchWait));
        }

        if (MaxConcurrentHandlers < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentHandlers));
        }

        if (MaxBufferedRecords < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBufferedRecords));
        }

        if ((StopTimeout < TimeSpan.Zero && StopTimeout != Timeout.InfiniteTimeSpan) || StopTimeout > s_maxTimerDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(StopTimeout));
        }

        if (IgnoreRestartBackoff <= TimeSpan.Zero || IgnoreRestartBackoff > s_maxTimerDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(IgnoreRestartBackoff));
        }

        if (IgnoreRestartBackoffMax <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IgnoreRestartBackoffMax));
        }

        if (IgnoreRestartBackoffMax < IgnoreRestartBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(IgnoreRestartBackoffMax));
        }

        if (CommitInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CommitInterval));
        }

        if (IsTransactionalCommitPolicy)
        {
            if (TransactionalProducer is null)
            {
                throw new InvalidOperationException(
                    $"{nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)} requires {nameof(TransactionalProducer)}.");
            }

            // A failed handler's partial output is in the open transaction. StopConsumer aborts it;
            // StopPartition and Ignore would commit it with offsets that replay or skip its records.
            if (ErrorPolicy != PartitionWorkerErrorPolicy.StopConsumer)
            {
                throw new InvalidOperationException(
                    $"{nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)} requires " +
                    $"{nameof(PartitionWorkerErrorPolicy)}.{nameof(PartitionWorkerErrorPolicy.StopConsumer)}.");
            }
        }
        else if (TransactionalProducer is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(TransactionalProducer)} requires {nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)}.");
        }
    }

    internal TimeSpan GetIgnoreRestartDelay(int attempt)
    {
        TimeSpan delay = IgnoreRestartBackoff;

        // A larger maximum means no cap, but Task.Delay still rejects a delay above the timer limit.
        TimeSpan max = IgnoreRestartBackoffMax < s_maxTimerDuration ? IgnoreRestartBackoffMax : s_maxTimerDuration;

        for (int i = 1; i < attempt && delay < max; i++)
        {
            long doubledTicks = delay.Ticks > max.Ticks / 2
                ? max.Ticks
                : delay.Ticks * 2;
            delay = TimeSpan.FromTicks(doubledTicks);
        }

        return delay;
    }

    internal void ValidatePartitionProcessor()
    {
        if (Ordering != PartitionedProcessingOrder.Partition)
        {
            throw new InvalidOperationException("Key-ordered partitioned processing requires a record or batch handler overload.");
        }

        if (MaxConcurrentHandlers.HasValue)
        {
            throw new InvalidOperationException($"{nameof(MaxConcurrentHandlers)} requires a record or batch handler overload.");
        }

        if (IsTransactionalCommitPolicy)
        {
            throw new InvalidOperationException(
                $"{nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)} requires a record or batch handler overload.");
        }
    }

    internal PartitionedProcessingLimits? CreateLimits(Action bufferCapacityAvailable, Action bufferResumeAvailable)
    {
        if (MaxConcurrentHandlers is null && MaxBufferedRecords is null)
        {
            return null;
        }

        return new PartitionedProcessingLimits(
            MaxBufferedRecords is { } maxBuffered
                ? new PartitionedBufferBudget(maxBuffered, bufferCapacityAvailable, bufferResumeAvailable)
                : null,
            MaxConcurrentHandlers is { } maxHandlers ? new HandlerSlotLimiter(maxHandlers) : null);
    }
}

/// <summary>
/// Ordering behavior for partitioned record and batch handlers.
/// </summary>
public enum PartitionedProcessingOrder
{
    /// <summary>
    /// Process each partition in Kafka offset order with one active handler at a time.
    /// </summary>
    Partition,

    /// <summary>
    /// Process different keys from one partition concurrently while preserving order for each key.
    /// </summary>
    Key
}

/// <summary>
/// Backpressure behavior for a full partition lane.
/// </summary>
public enum PartitionBackpressureMode
{
    /// <summary>
    /// Pause the full partition and resume it when queue capacity returns.
    /// </summary>
    PauseResume,

    /// <summary>
    /// Await queue capacity without changing the consumer pause state.
    /// </summary>
    AwaitCapacity
}

/// <summary>
/// Stop behavior for partition processors.
/// </summary>
public enum PartitionStopPolicy
{
    /// <summary>
    /// Complete the message stream and let the processor drain queued records.
    /// </summary>
    Drain,

    /// <summary>
    /// Cancel the processor immediately.
    /// </summary>
    Cancel
}

/// <summary>
/// Failure behavior for partition processors.
/// </summary>
public enum PartitionWorkerErrorPolicy
{
    /// <summary>
    /// Stop the whole partitioned run and propagate the exception.
    /// </summary>
    StopConsumer,

    /// <summary>
    /// Stop the failed partition and pause it.
    /// </summary>
    StopPartition,

    /// <summary>
    /// Restart the failed partition lane and keep the rest of the run active. Records the failed
    /// processor received are skipped; the restarted lane receives the records it did not.
    /// </summary>
    Ignore
}

/// <summary>
/// Offset commit behavior for completed partition records.
/// </summary>
public enum PartitionCommitPolicy
{
    /// <summary>
    /// The application owns all offset commits.
    /// </summary>
    UserManaged,

    /// <summary>
    /// Commit completed offsets when partitions stop or are revoked.
    /// </summary>
    CommitCompletedOnRevoke,

    /// <summary>
    /// Commit completed offsets periodically and when partitions stop or are revoked.
    /// </summary>
    CommitCompletedPeriodically,

    /// <summary>
    /// Commit completed offsets through <see cref="PartitionedProcessingOptions.TransactionalProducer"/>'s
    /// transactions, so records handlers produce with that producer become visible with the offsets
    /// of the records that produced them: periodically, and when partitions stop, are revoked or seek.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One transaction is open at a time and covers every partition. At each commit, processors stop
    /// reading queued records, the runtime waits for the records they already read to complete, then
    /// sends their offsets to the transaction and commits it. A revoke waits at most
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/> for those records.
    /// </para>
    /// <para>
    /// When the transaction cannot commit, the runtime aborts it and rewinds the partitions it still
    /// owns to their committed offsets, so their records are processed again in a new transaction.
    /// A lost partition aborts the transaction the same way. When the abort itself fails, or a
    /// handler fails, the run ends and the open transaction is aborted.
    /// </para>
    /// <para>
    /// Requires a record or batch handler overload, <see cref="PartitionWorkerErrorPolicy.StopConsumer"/>
    /// and a consumer group. Handlers cannot call <c>CommitProcessedAsync</c>. Downstream consumers read
    /// only committed output with <c>IsolationLevel.ReadCommitted</c>.
    /// </para>
    /// </remarks>
    CommitCompletedInTransaction
}

/// <summary>The outcome of a transaction owned by a partitioned consumer run.</summary>
public enum PartitionedTransactionOutcome
{
    /// <summary>The producer could not confirm the outcome because the abort failed or timed out.</summary>
    Unknown,

    /// <summary>The producer committed the output and offsets.</summary>
    Committed,

    /// <summary>The producer aborted the transaction.</summary>
    Aborted
}

internal enum PartitionStopReason
{
    Revoke,
    Lost,
    Shutdown,
    Failure,
    Seek
}

internal sealed class PartitionedConsumerRuntime<TKey, TValue> : IPartitionedProcessingSeekTarget
{
    private const int MaximumCompletionReservation = 1024;
    private static readonly TimeSpan s_consumePollTimeout = TimeSpan.FromMilliseconds(100);

    private readonly IKafkaConsumer<TKey, TValue> _consumer;
    private readonly PartitionProcessor<TKey, TValue> _processor;
    private readonly PartitionedProcessingOptions _options;
    private readonly ILogger _logger;
    private readonly Dictionary<TopicPartition, PartitionLane<TKey, TValue>> _lanes = [];
    private readonly HashSet<TopicPartition> _pausedByRuntime = [];
    private readonly HashSet<TopicPartition> _stoppedByFailure = [];
    private readonly HashSet<TopicPartition> _pendingIgnoreRestarts = [];
    private readonly Dictionary<TopicPartition, int> _ignoreRestartFailures = [];
    // Completed records a failed lane never committed; its restarted lane's first commit covers them.
    private readonly Dictionary<TopicPartition, (long Records, KeyOrderedReplay? Replay)> _ignoreRestartRecords = [];
    private readonly ConcurrentDictionary<Task, byte> _ignoreRestartTasks = [];
    private readonly List<TopicPartition> _partitionsToStop = [];
    private readonly List<PartitionLane<TKey, TValue>> _lanesToResume = [];
    private readonly PartitionedProcessingLimits? _limits;
    private readonly PartitionedBufferBudget? _bufferBudget;
    // Rebalance callbacks run before the consumer publishes Partitions.Assignment, often tens of
    // milliseconds earlier. These hold callback transitions the published snapshot has not caught
    // up with, so a stale snapshot neither stops a newly assigned lane nor restarts a revoked one.
    private readonly HashSet<TopicPartition> _assignedAheadOfSnapshot = [];
    private readonly HashSet<TopicPartition> _revokedAheadOfSnapshot = [];
    private readonly List<TopicPartition> _reconciledTransitions = [];
    // Partitions seeked since the runtime last asked the consumer for a batch. A batch fetched
    // before a seek holds records from the old position, so the runtime leaves it unenumerated
    // and the consumer fetches the partition again from the new position.
    private HashSet<TopicPartition>? _seekedPartitions;
    private readonly Channel<RuntimeCommand<TKey, TValue>> _commands;
    private AsyncAutoResetSignal? _capacitySignal;
    private AsyncAutoResetSignal? _stopSignal;
    private Queue<RuntimeCommand<TKey, TValue>>? _deferredCommands;
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly CancellationTokenSource _restartCancellation = new();
    private readonly object _failureGate = new();
    private ExceptionDispatchInfo? _failure;
    private DateTimeOffset _nextPeriodicCommit;
    // A consumer without a group has nowhere to commit, so the runtime skips its own commits.
    // Consumers that do not report their configuration are assumed to have a group.
    private readonly bool _hasConsumerGroup;
    // Set under CommitCompletedInTransaction: the run's commits go through these transactions.
    private readonly PartitionedTransactionalProducer? _transactionalProducer;
    private readonly TransactionReadGate? _readGate;
    private IPartitionedTransaction? _transaction;
    // A transaction whose commit was sent but did not succeed; it still needs an abort.
    private IPartitionedTransaction? _uncommittedTransaction;
    // Recovery aborts while cancelled handlers wind down. Report the outcome after the lane
    // stops have been observed, before the next transaction begins or the run returns.
    private PartitionedTransactionOutcome? _transactionOutcome;
    private const int TransactionWaitPollMilliseconds = 100;

    public PartitionedConsumerRuntime(
        IKafkaConsumer<TKey, TValue> consumer,
        PartitionProcessor<TKey, TValue> processor,
        PartitionedProcessingOptions options,
        ILogger? logger)
    {
        _consumer = consumer;
        _processor = processor;
        _options = options;
        _logger = logger ?? NullLogger.Instance;
        _commands = Channel.CreateUnbounded<RuntimeCommand<TKey, TValue>>(new UnboundedChannelOptions
        {
            AllowSynchronousContinuations = false,
            SingleReader = true,
            SingleWriter = false
        });
        _nextPeriodicCommit = DateTimeOffset.UtcNow.Add(_options.CommitInterval);
        _hasConsumerGroup = consumer is not IConsumerCommitConfiguration { HasConsumerGroup: false };
        _limits = options.CreateLimits(
            () => Volatile.Read(ref _capacitySignal)?.Signal(),
            () => TryQueueCommand(RuntimeCommand<TKey, TValue>.ResumeBudgetPaused()));
        _bufferBudget = _limits?.Buffer;
        if (options.IsTransactionalCommitPolicy)
        {
            _transactionalProducer = options.TransactionalProducer;
            _readGate = new TransactionReadGate();
        }
    }

    private bool IsTransactional => _readGate is not null;

    /// <summary>True while a transactional commit has stopped reads to wait for in-flight records. For tests.</summary>
    internal bool IsTransactionReadGateClosed => _readGate is { IsOpen: false };

    public async ValueTask RunAsync(CancellationToken cancellationToken)
    {
        PartitionedProcessingMonitor? monitor = _options.Monitor;
        monitor?.Attach();
        try
        {
            PartitionedProcessingControl? control = _options.Control;
            control?.Attach(this);
            try
            {
                await RunAttachedAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                control?.Detach(this);
            }
        }
        finally
        {
            monitor?.Detach();
        }
    }

    private async ValueTask RunAttachedAsync(CancellationToken cancellationToken)
    {
        using IDisposable? rebalanceRegistration = RegisterRebalanceListener();
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdownCancellation.Token);
        using CancellationTokenRegistration shutdownRegistration = linkedCancellation.Token.UnsafeRegister(
            static state => ((PartitionedConsumerRuntime<TKey, TValue>)state!).StopHandlerCommits(), this);

        try
        {
            if (IsTransactional)
            {
                if (!_hasConsumerGroup)
                {
                    throw new InvalidOperationException(
                        $"{nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)} requires a consumer group.");
                }

                _transaction = _transactionalProducer!.BeginTransaction();
            }

            await SyncAssignmentAsync(linkedCancellation.Token).ConfigureAwait(false);
            IAsyncEnumerator<ConsumeBatch<TKey, TValue>> batchEnumerator = _consumer
                .ConsumeBatchAsync(linkedCancellation.Token)
                .GetAsyncEnumerator(linkedCancellation.Token);
            Task<bool>? pendingBatchMove = null;
            Task<bool>? pendingCommandWait = null;

            try
            {
                while (true)
                {
                    linkedCancellation.Token.ThrowIfCancellationRequested();

                    await DrainCommandsAsync(linkedCancellation.Token).ConfigureAwait(false);
                    ThrowIfFailed();
                    await CommitPeriodicallyAsync(linkedCancellation.Token).ConfigureAwait(false);

                    if (pendingBatchMove is null)
                    {
                        _seekedPartitions?.Clear();
                        ValueTask<bool> moveNext = batchEnumerator.MoveNextAsync();
                        if (moveNext.IsCompleted)
                        {
                            if (!await moveNext.ConfigureAwait(false))
                            {
                                break;
                            }

                            await DrainCommandsAsync(linkedCancellation.Token).ConfigureAwait(false);
                            ThrowIfFailed();
                            await RouteBatchAsync(batchEnumerator.Current, linkedCancellation.Token).ConfigureAwait(false);
                            continue;
                        }

                        pendingBatchMove = moveNext.AsTask();
                    }

                    if (pendingBatchMove.IsCompleted)
                    {
                        if (!await pendingBatchMove.ConfigureAwait(false))
                        {
                            break;
                        }

                        pendingBatchMove = null;
                        await DrainCommandsAsync(linkedCancellation.Token).ConfigureAwait(false);
                        ThrowIfFailed();
                        await RouteBatchAsync(batchEnumerator.Current, linkedCancellation.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (pendingCommandWait is null)
                    {
                        ValueTask<bool> waitToRead = _commands.Reader.WaitToReadAsync(linkedCancellation.Token);
                        if (waitToRead.IsCompleted)
                        {
                            if (!await waitToRead.ConfigureAwait(false))
                            {
                                break;
                            }

                            continue;
                        }

                        pendingCommandWait = waitToRead.AsTask();
                    }

                    if (pendingCommandWait.IsCompleted)
                    {
                        if (!await pendingCommandWait.ConfigureAwait(false))
                        {
                            break;
                        }

                        pendingCommandWait = null;
                        continue;
                    }

                    var delay = Task.Delay(s_consumePollTimeout, linkedCancellation.Token);
                    Task completed = await Task.WhenAny(
                        pendingBatchMove,
                        pendingCommandWait,
                        delay).ConfigureAwait(false);

                    if (completed == pendingBatchMove || completed == pendingCommandWait)
                    {
                        continue;
                    }

                    await SyncAssignmentAsync(linkedCancellation.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                linkedCancellation.Cancel();

                await ObserveAbandonedTaskAsync(pendingBatchMove).ConfigureAwait(false);
                if (pendingCommandWait is { IsCompleted: true })
                {
                    await ObserveAbandonedTaskAsync(pendingCommandWait).ConfigureAwait(false);
                }

                await batchEnumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_failure is not null)
        {
        }
        finally
        {
            try
            {
                linkedCancellation.Cancel();
                await StopAllBoundedAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_failure is not null)
            {
            }
            finally
            {
                // Abort any transaction left open when the run ends.
                await AbortOpenTransactionAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                NotifyTransactionCompleted();
                _readGate?.Dispose();
                await StopScheduledRestartsAsync().ConfigureAwait(false);
                _options.Control?.Detach(this);
                _commands.Writer.TryComplete();
                CompletePendingCommands();
                // Cancel releases the deadline timer while allowing a timed-out handler's
                // eventual failure callback to signal this source without a disposal race.
                _shutdownCancellation.Cancel();
                _capacitySignal?.Dispose();
            }
        }

        ThrowIfFailed();
    }

    private void StopHandlerCommits()
    {
        // Runtime cancellation stops input immediately. A commit already being serviced
        // keeps the same bounded grace period as draining the handler's queued input.
        if (_shutdownCancellation.IsCancellationRequested || _options.StopPolicy == PartitionStopPolicy.Cancel)
        {
            _shutdownCancellation.Cancel();
        }
        else if (_options.StopTimeout != Timeout.InfiniteTimeSpan)
        {
            _shutdownCancellation.CancelAfter(_options.StopTimeout);
        }
    }

    private static async ValueTask ObserveAbandonedTaskAsync(Task<bool>? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Cleanup only observes abandoned work; preserve the exception already leaving RunAsync.
        }
    }

    private IDisposable? RegisterRebalanceListener()
    {
        return _consumer is IConsumerRebalanceEventSource eventSource
            ? eventSource.RegisterRuntimeRebalanceListener(new RuntimeRebalanceListener(this))
            : null;
    }

    private void QueueAssignedPartitions(IEnumerable<TopicPartition> partitions)
    {
        TopicPartition[] partitionArray = partitions as TopicPartition[] ?? partitions.ToArray();
        if (partitionArray.Length > 0)
        {
            TryQueueCommand(RuntimeCommand<TKey, TValue>.AssignPartitions(partitionArray));
        }
    }

    private void QueueStoppedPartitions(
        IEnumerable<TopicPartition> partitions,
        PartitionStopReason stopReason)
    {
        TopicPartition[] partitionArray = partitions as TopicPartition[] ?? partitions.ToArray();
        if (partitionArray.Length > 0)
        {
            TryQueueCommand(RuntimeCommand<TKey, TValue>.StopPartitions(partitionArray, stopReason, completion: null));
        }
    }

    /// <summary>
    /// Completes once the runtime loop has stopped the revoked lanes under <see cref="PartitionedProcessingOptions.StopPolicy"/>
    /// and attempted the runtime-managed commit. The member releases a partition only after its
    /// revocation callback returns, so returning earlier would let another member start from the
    /// old committed offset while this lane still drains, and this lane's late commit could move
    /// the offset backwards. Allocated once per revocation, never per message.
    /// </summary>
    private ValueTask StopRevokedPartitionsAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        TopicPartition[] partitionArray = partitions as TopicPartition[] ?? partitions.ToArray();
        if (partitionArray.Length == 0)
        {
            return default;
        }

        // A leave's revocation ends the membership whatever the callback does, and the runtime's
        // commit waits for that leave to finish. Waiting here would hold the leave until its
        // rebalance timeout, so the leave keeps the stop asynchronous.
        if (_consumer is IConsumerRebalanceEventSource { IsLeavingGroup: true })
        {
            QueueStoppedPartitions(partitionArray, PartitionStopReason.Revoke);
            return default;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryQueueCommand(RuntimeCommand<TKey, TValue>.StopPartitions(partitionArray, PartitionStopReason.Revoke, completion)))
        {
            return default;
        }

        // The runtime loop never awaits a poll in progress, so a callback delivered from the
        // runtime's own poll cannot block the loop that completes it.
        return new ValueTask(completion.Task.WaitAsync(cancellationToken));
    }

    private sealed class RuntimeRebalanceListener(
        PartitionedConsumerRuntime<TKey, TValue> runtime) : IRebalanceListener
    {
        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runtime.QueueAssignedPartitions(partitions);
            return default;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return runtime.StopRevokedPartitionsAsync(partitions, cancellationToken);
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runtime.QueueStoppedPartitions(partitions, PartitionStopReason.Lost);
            return default;
        }
    }

    public ValueTask CommitProcessedAsync(
        PartitionLane<TKey, TValue> lane,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask(Task.FromCanceled(cancellationToken));
        }

        // A transaction commit waits for this handler's records, so it cannot wait for the commit.
        if (IsTransactional)
        {
            return new ValueTask(Task.FromException(new InvalidOperationException(
                $"CommitProcessedAsync is not supported under {nameof(PartitionCommitPolicy)}.{nameof(PartitionCommitPolicy.CommitCompletedInTransaction)}; " +
                "the runtime commits completed offsets through the transaction.")));
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = RuntimeCommand<TKey, TValue>.Commit(lane, completion, cancellationToken);

        if (!TryQueueCommand(command))
        {
            var exception = new InvalidOperationException("Partitioned processing runtime is not accepting commit requests.");
            return new ValueTask(Task.FromException(exception));
        }

        return new ValueTask(completion.Task.WaitAsync(cancellationToken));
    }

    public ValueTask SeekAsync(TopicPartitionOffset offset, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask(Task.FromCanceled(cancellationToken));
        }

        // Seeks are rare control operations, so each allocates its completion.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryQueueCommand(RuntimeCommand<TKey, TValue>.Seek(offset, completion, cancellationToken)))
        {
            return new ValueTask(Task.FromException(CreateSeekStoppedException(offset)));
        }

        return new ValueTask(completion.Task.WaitAsync(cancellationToken));
    }

    public async ValueTask SeekAsync(TopicPartitionTimestamp timestamp, CancellationToken cancellationToken)
    {
        TopicPartition partition = timestamp.TopicPartition;
        IReadOnlyDictionary<TopicPartition, long> offsets = await _consumer.Offsets
            .GetOffsetsForTimesAsync([timestamp], cancellationToken)
            .ConfigureAwait(false);

        // A lookup without an entry for the partition is a failure, not "no record at or after the
        // timestamp": seeking to the end for it would skip records.
        bool found = offsets.TryGetValue(partition, out long offset);
        if (found && offset < 0)
        {
            // No record at or after the timestamp: there is nothing to replay, so start at the end.
            IReadOnlyDictionary<TopicPartition, long> end = await _consumer.Offsets
                .GetOffsetsForTimesAsync(
                    [new TopicPartitionTimestamp(partition, TopicPartitionTimestamp.Latest)],
                    cancellationToken)
                .ConfigureAwait(false);

            found = end.TryGetValue(partition, out offset);
        }

        if (!found || offset < 0)
        {
            throw new InvalidOperationException(
                $"Cannot seek {partition.Topic}-{partition.Partition} to timestamp {timestamp.Timestamp}: the broker returned no offset for the partition.");
        }

        await SeekAsync(
            new TopicPartitionOffset(partition.Topic, partition.Partition, offset),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs on the runtime loop. Stops the partition's lane without dispatching its buffered
    /// records, commits the seek position under a runtime-managed policy, seeks the consumer,
    /// and starts a new lane at the target.
    /// </summary>
    private async ValueTask SeekPartitionAsync(
        RuntimeCommand<TKey, TValue> command,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource completion = command.Completion!;
        if (command.CancellationToken.IsCancellationRequested)
        {
            completion.TrySetCanceled(command.CancellationToken);
            return;
        }

        TopicPartitionOffset target = command.SeekOffset;
        var partition = new TopicPartition(target.Topic, target.Partition);
        if (!IsAssigned(partition, ReadAssignment()))
        {
            completion.TrySetException(new InvalidOperationException(
                $"Cannot seek {partition.Topic}-{partition.Partition}: the partition is not assigned to this consumer."));
            return;
        }

        try
        {
            _lanes.Remove(partition, out PartitionLane<TKey, TValue>? lane);
            _stoppedByFailure.Remove(partition);
            _pendingIgnoreRestarts.Remove(partition);
            _ignoreRestartFailures.Remove(partition);
            _ignoreRestartRecords.Remove(partition);

            if (lane is not null)
            {
                lane.DiscardQueuedRecords();
                _options.SeekDiscardingLaneForTest?.Invoke(partition);
                Exception? exception = await WaitLaneStopAsync(
                    PartitionStopReason.Seek,
                    BeginLaneStop(lane, PartitionStopReason.Seek, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                FailOnLaneStopException(exception);
            }

            if (cancellationToken.IsCancellationRequested || _shutdownCancellation.IsCancellationRequested)
            {
                completion.TrySetException(CreateSeekStoppedException(target));
                return;
            }

            if (ShouldCommitOnPartitionStop())
            {
                await CommitSeekPositionAsync(lane, target, cancellationToken).ConfigureAwait(false);
            }
            else if (IsTransactional)
            {
                TopicPartitionOffset? seekCommit = await GetTransactionalSeekCommitAsync(lane, target, cancellationToken).ConfigureAwait(false);
                if ((lane is not null || seekCommit is not null)
                    && await CommitTransactionAsync(
                        OffsetCommitReason.Seek,
                        lane is null ? null : [lane],
                        seekCommit,
                        cancellationToken).ConfigureAwait(false) is { } abortedCommit)
                {
                    // The abort discarded this lane's output with the others', so it rewinds like
                    // them instead of moving to the target, and the seek fails.
                    if (lane is not null)
                    {
                        RestartRewoundLane(lane);
                    }

                    completion.TrySetException(abortedCommit);
                    return;
                }
            }

            _consumer.Seek(target);
            (_seekedPartitions ??= []).Add(partition);
            if (_pausedByRuntime.Remove(partition))
            {
                _consumer.Partitions.Resume(partition);
            }

            StartLane(partition);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
            throw;
        }
    }

    /// <summary>
    /// Returns the seek target when a transactional seek must commit it in place of the stopped
    /// lane's progress: the target is behind the lane's completed offset, or, when no record
    /// finished, behind the group's committed offset. Like <see cref="CommitSeekPositionAsync"/>, a
    /// failed lookup skips the seek commit, and the new lane commits its own progress.
    /// </summary>
    private async ValueTask<TopicPartitionOffset?> GetTransactionalSeekCommitAsync(
        PartitionLane<TKey, TValue>? lane,
        TopicPartitionOffset target,
        CancellationToken cancellationToken)
    {
        if (lane?.GetCommitOffset() is { } completed)
        {
            return target.Offset < completed.Offset ? target : null;
        }

        using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.StopTimeout != Timeout.InfiniteTimeSpan)
        {
            lookupCancellation.CancelAfter(_options.StopTimeout);
        }

        try
        {
            // Transactional commits go through the producer. The lookup asks the coordinator, so it
            // sees them.
            long? committed = await _consumer.GetCommittedOffsetAsync(
                new TopicPartition(target.Topic, target.Partition),
                lookupCancellation.Token).ConfigureAwait(false);

            return committed is { } committedOffset && committedOffset > target.Offset ? target : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSeekCommitFailed(target, exception);
            return null;
        }
    }

    /// <summary>
    /// Commits the lower of the stopped lane's completed offset and the seek target, so a restart
    /// resumes from the seek position. When no record finished, the lower bound is the group's
    /// committed offset, so a forward seek never commits past records nobody processed. A failed
    /// commit does not fail the seek: the new lane commits its own progress, and until then the
    /// group keeps its previous committed offset.
    /// </summary>
    private async ValueTask CommitSeekPositionAsync(
        PartitionLane<TKey, TValue>? lane,
        TopicPartitionOffset target,
        CancellationToken cancellationToken)
    {
        TopicPartitionOffset offset = target;
        long completedRecords = 0L;
        TopicPartitionOffset? completed = lane?.GetCommitOffset(out completedRecords);
        if (completed is { } value && value.Offset < target.Offset)
        {
            if (lane!.GetUncommittedOffset() is null)
            {
                return;
            }

            offset = value;
        }

        // Only a commit at the completed frontier has a tracked record count. Committing any other
        // seek target reports zero: completed records below an arbitrary offset are not counted.
        long newlyCompleted = completed is { } frontier && frontier.Offset == offset.Offset
            ? GetNewlyCompletedRecords(lane!, completedRecords)
            : 0L;

        using var commitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.StopTimeout != Timeout.InfiniteTimeSpan)
        {
            commitCancellation.CancelAfter(_options.StopTimeout);
        }

        try
        {
            if (completed is null)
            {
                // Without completed progress, only a seek behind the committed offset moves the
                // restart position without skipping unprocessed records.
                long? committed = await _consumer.GetCommittedOffsetAsync(
                    new TopicPartition(target.Topic, target.Partition),
                    commitCancellation.Token).ConfigureAwait(false);
                if (committed is not { } committedOffset || committedOffset <= target.Offset)
                {
                    return;
                }
            }

            await CommitRuntimeOffsetsAsync([offset], newlyCompleted, OffsetCommitReason.Seek, commitCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (GroupException exception) when (IsMembershipLoss(exception))
        {
            LogRuntimeCommitRejected(exception);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSeekCommitFailed(offset, exception);
        }
    }

    private static InvalidOperationException CreateSeekStoppedException(TopicPartitionOffset offset)
    {
        return new($"Partitioned processing stopped before the seek of {offset.Topic}-{offset.Partition} to offset {offset.Offset} completed.");
    }

    private async ValueTask SyncAssignmentAsync(CancellationToken cancellationToken)
    {
        TopicPartitionSet assignment = ReadAssignment();

        RemoveUnassigned(_stoppedByFailure, assignment, removePause: true);
        RemoveUnassigned(_pendingIgnoreRestarts, assignment, removePause: true);

        _partitionsToStop.Clear();
        foreach (TopicPartition partition in _lanes.Keys)
        {
            if (!IsAssigned(partition, assignment))
            {
                _partitionsToStop.Add(partition);
            }
        }

        for (int i = 0; i < _partitionsToStop.Count; i++)
        {
            await StopPartitionAsync(
                _partitionsToStop[i],
                PartitionStopReason.Revoke,
                cancellationToken).ConfigureAwait(false);
        }

        _partitionsToStop.Clear();

        StartAssignedPartitions(assignment);
    }

    /// <summary>
    /// Reads the consumer's published assignment and forgets callback transitions it now reflects.
    /// Use <see cref="IsAssigned"/> to combine the result with transitions it does not reflect yet.
    /// </summary>
    private TopicPartitionSet ReadAssignment()
    {
        TopicPartitionSet assignment = _consumer.Partitions.Assignment;
        ForgetReconciledTransitions(_assignedAheadOfSnapshot, assignment, reconciledWhenAssigned: true);
        ForgetReconciledTransitions(_revokedAheadOfSnapshot, assignment, reconciledWhenAssigned: false);
        return assignment;
    }

    private void ForgetReconciledTransitions(
        HashSet<TopicPartition> transitions,
        TopicPartitionSet assignment,
        bool reconciledWhenAssigned)
    {
        if (transitions.Count == 0)
        {
            return;
        }

        _reconciledTransitions.Clear();
        foreach (TopicPartition partition in transitions)
        {
            if (assignment.Contains(partition) == reconciledWhenAssigned)
            {
                _reconciledTransitions.Add(partition);
            }
        }

        for (int i = 0; i < _reconciledTransitions.Count; i++)
        {
            transitions.Remove(_reconciledTransitions[i]);
        }

        _reconciledTransitions.Clear();
    }

    private bool IsAssigned(TopicPartition partition, TopicPartitionSet assignment)
    {
        return _assignedAheadOfSnapshot.Contains(partition)
            || (assignment.Contains(partition) && !_revokedAheadOfSnapshot.Contains(partition));
    }

    private void RecordCallbackAssignment(TopicPartition[] partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            _revokedAheadOfSnapshot.Remove(partition);
            _assignedAheadOfSnapshot.Add(partition);
        }
    }

    private void RecordCallbackRevocation(TopicPartition[] partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            _assignedAheadOfSnapshot.Remove(partition);
            _revokedAheadOfSnapshot.Add(partition);
        }
    }

    private void RemoveUnassigned(
        HashSet<TopicPartition> partitions,
        TopicPartitionSet assignment,
        bool removePause)
    {
        _partitionsToStop.Clear();
        foreach (TopicPartition partition in partitions)
        {
            if (!IsAssigned(partition, assignment))
            {
                _partitionsToStop.Add(partition);
            }
        }

        for (int i = 0; i < _partitionsToStop.Count; i++)
        {
            TopicPartition partition = _partitionsToStop[i];
            partitions.Remove(partition);
            if (removePause)
            {
                _pausedByRuntime.Remove(partition);
            }

            _ignoreRestartFailures.Remove(partition);
            _ignoreRestartRecords.Remove(partition);
        }

        _partitionsToStop.Clear();
    }

    private ValueTask RouteBatchAsync(
        ConsumeBatch<TKey, TValue> batch,
        CancellationToken cancellationToken)
    {
        // EOF batches enumerate no records, so they need no completion reservation.
        if (batch.IsPartitionEof)
        {
            return default;
        }

        TopicPartition partition = batch.TopicPartition;
        if (_seekedPartitions is { Count: > 0 } seeked && seeked.Contains(partition))
        {
            return default;
        }

        if (!_lanes.TryGetValue(partition, out PartitionLane<TKey, TValue>? lane) && !TryStartLaneForUnroutedBatch(partition, out lane))
        {
            return default;
        }

        ConsumeBatch<TKey, TValue>.Enumerator records = batch.GetEnumerator();
        // Filters and assignment changes can leave a non-EOF batch without a
        // deliverable record. Reserve storage only after the first record exists.
        if (!records.MoveNext())
        {
            return default;
        }

        if (!records.Current.IsPartitionEof)
        {
            lane.RecordArrival();
        }

        OffsetCompletionBatch? completionBatch = lane.CreateCompletionBatch(Math.Min(batch.MaximumRecordCount, MaximumCompletionReservation));
        int published = 0;
        bool publicationContinuesAsync = false;
        try
        {
            do
            {
                EnsureCompletionCapacity(lane, ref completionBatch, ref published);
                if (!lane.TryEnqueue(records.Current, completionBatch))
                {
                    ValueTask continuation = RouteBackpressuredBatchAsync(
                        records, lane, completionBatch, published, cancellationToken);
                    publicationContinuesAsync = true;
                    return continuation;
                }

                if (!records.Current.IsPartitionEof)
                {
                    published++;
                }

                PauseIfNeeded(lane);
            }
            while (records.MoveNext());

            return default;
        }
        finally
        {
            if (!publicationContinuesAsync)
            {
                lane.EndBatch(completionBatch, published);
            }
        }
    }

    /// <summary>
    /// The consumer releases a batch the runtime leaves unenumerated and refetches it from the
    /// partition position. A batch for an assigned partition without a lane therefore starts
    /// its lane here rather than paying a refetch per skip. Partitions the runtime holds back
    /// are paused, so their batches stay parked instead of being fetched again and again.
    /// </summary>
    private bool TryStartLaneForUnroutedBatch(
        TopicPartition partition,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PartitionLane<TKey, TValue>? lane)
    {
        lane = null;
        if (_shutdownCancellation.IsCancellationRequested
            || _stoppedByFailure.Contains(partition)
            || _pendingIgnoreRestarts.Contains(partition)
            || !IsAssigned(partition, ReadAssignment()))
        {
            return false;
        }

        LogStartingLaneForUnroutedBatch(partition);
        lane = StartLane(partition);
        return true;
    }

    private async ValueTask RouteBackpressuredBatchAsync(
        ConsumeBatch<TKey, TValue>.Enumerator records,
        PartitionLane<TKey, TValue> lane,
        OffsetCompletionBatch? completionBatch,
        int published,
        CancellationToken cancellationToken)
    {
        try
        {
            AsyncAutoResetSignal? signal = _capacitySignal;
            if (signal is null)
            {
                signal = new AsyncAutoResetSignal();
                signal.RegisterShutdownToken(cancellationToken);
                Volatile.Write(ref _capacitySignal, signal);
            }

            // Continue from the rejected record in one async state machine per batch.
            // Publishing the signal before retrying closes the capacity/command race.
            do
            {
                EnsureCompletionCapacity(lane, ref completionBatch, ref published);
                while (!lane.TryEnqueue(records.Current, completionBatch))
                {
                    PauseIfNeeded(lane);
                    // The consumer position already counts the held record. A lane that fails
                    // before the record is queued must rewind to it unless it rewinds further
                    // back. The lane keeps the offset after this route returns, because the
                    // failure can reach the command channel after the drain below ends.
                    if (!records.Current.IsPartitionEof)
                    {
                        lane.HeldRecordOffset = new TopicPartitionOffset(
                            lane.TopicPartition.Topic,
                            lane.TopicPartition.Partition,
                            records.Current.Offset,
                            records.Current.LeaderEpoch ?? -1);
                    }

                    await DrainCommandsAsync(cancellationToken).ConfigureAwait(false);
                    ThrowIfFailed();

                    if (lane.IsCompleted
                        || !_lanes.TryGetValue(lane.TopicPartition, out PartitionLane<TKey, TValue>? currentLane)
                        || !ReferenceEquals(currentLane, lane))
                    {
                        return;
                    }

                    if (lane.TryEnqueue(records.Current, completionBatch))
                    {
                        break;
                    }

                    await signal.WaitAsync(Timeout.Infinite).ConfigureAwait(false);
                }

                // Clear the hold once the record is queued: the lane's queue covers it now.
                if (lane.HeldRecordOffset is not null)
                {
                    lane.HeldRecordOffset = null;
                }

                if (!records.Current.IsPartitionEof)
                {
                    published++;
                }

                PauseIfNeeded(lane);
            }
            while (records.MoveNext());
        }
        finally
        {
            lane.EndBatch(completionBatch, published);
        }
    }

    private static void EnsureCompletionCapacity(PartitionLane<TKey, TValue> lane,
        ref OffsetCompletionBatch? batch, ref int published)
    {
        if (batch is null || published < batch.Capacity)
        {
            return;
        }
        // Reserve only the next bounded slab as publication reaches it. Allocate
        // before finishing the old slab so the caller still owns it if allocation fails.
        OffsetCompletionBatch? next = lane.CreateCompletionBatch(MaximumCompletionReservation);
        lane.EndBatch(batch, published);
        batch = next;
        published = 0;
    }

    private PartitionLane<TKey, TValue> StartLane(TopicPartition partition, long inheritedRecords = 0, KeyOrderedReplay? replay = null)
    {
        var lane = new PartitionLane<TKey, TValue>(
            partition,
            _options.MaxBufferedRecordsPerPartition,
            CommitProcessedAsync,
            OnLaneCapacityAvailable,
            OnLaneFailed,
            _limits,
            _options.Monitor,
            _readGate);

        lane.InheritUncommittedRecords(inheritedRecords);
        lane.Replay = replay;
        _lanes.Add(partition, lane);
        lane.Start(_processor);
        return lane;
    }

    private void StartAssignedPartitions(TopicPartitionSet assignment)
    {
        foreach (TopicPartition partition in assignment)
        {
            if (!_revokedAheadOfSnapshot.Contains(partition))
            {
                StartLaneIfIdle(partition);
            }
        }

        foreach (TopicPartition partition in _assignedAheadOfSnapshot)
        {
            StartLaneIfIdle(partition);
        }
    }

    private void StartAssignedPartitions(TopicPartition[] partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            StartLaneIfIdle(partition);
        }
    }

    private void StartLaneIfIdle(TopicPartition partition)
    {
        if (_lanes.ContainsKey(partition)
            || _stoppedByFailure.Contains(partition)
            || _pendingIgnoreRestarts.Contains(partition))
        {
            return;
        }

        StartLane(partition);
    }

    private void PauseIfNeeded(PartitionLane<TKey, TValue> lane)
    {
        if (_options.BackpressureMode != PartitionBackpressureMode.PauseResume)
        {
            return;
        }

        PartitionedBufferBudget? budget = _bufferBudget;
        if (!lane.IsFull && (budget is null || !budget.IsFull))
        {
            return;
        }

        if (_pausedByRuntime.Add(lane.TopicPartition))
        {
            _consumer.Partitions.Pause(lane.TopicPartition);
            // A lane paused only for the consumer-wide buffer resumes when that buffer drains.
            budget?.RequestResume();
        }
    }

    private void ResumeIfNeeded(PartitionLane<TKey, TValue> lane)
    {
        if (_options.BackpressureMode != PartitionBackpressureMode.PauseResume || !lane.HasCapacity)
        {
            return;
        }

        if (_bufferBudget is { IsFull: true } budget)
        {
            if (_pausedByRuntime.Contains(lane.TopicPartition))
            {
                budget.RequestResume();
            }

            return;
        }

        if (_pausedByRuntime.Remove(lane.TopicPartition))
        {
            _consumer.Partitions.Resume(lane.TopicPartition);
        }
    }

    /// <summary>
    /// Resumes lanes paused while the consumer-wide buffer was full. Runs once each time the
    /// buffer drains to half its limit after a pause, not once per released record.
    /// </summary>
    private void ResumeBudgetPausedLanes()
    {
        foreach (TopicPartition partition in _pausedByRuntime)
        {
            // A paused partition without a lane is held for a failure or a restart backoff.
            if (_lanes.TryGetValue(partition, out PartitionLane<TKey, TValue>? lane))
            {
                _lanesToResume.Add(lane);
            }
        }

        try
        {
            for (int i = 0; i < _lanesToResume.Count; i++)
            {
                ResumeIfNeeded(_lanesToResume[i]);
            }
        }
        finally
        {
            _lanesToResume.Clear();
        }
    }

    private void OnLaneCapacityAvailable(PartitionLane<TKey, TValue> lane)
    {
        if (_options.BackpressureMode != PartitionBackpressureMode.PauseResume)
        {
            Volatile.Read(ref _capacitySignal)?.Signal();
            return;
        }

        TryQueueCommand(RuntimeCommand<TKey, TValue>.Resume(lane));
    }

    private bool TryQueueCommand(RuntimeCommand<TKey, TValue> command)
    {
        if (!_commands.Writer.TryWrite(command))
        {
            return false;
        }

        Volatile.Read(ref _capacitySignal)?.Signal();
        Volatile.Read(ref _stopSignal)?.Signal();
        return true;
    }

    private void OnLaneFailed(PartitionLane<TKey, TValue> lane, Exception exception)
    {
        if (_options.ErrorPolicy == PartitionWorkerErrorPolicy.StopConsumer)
        {
            LogPartitionProcessorFailureStoppingConsumer(
                lane.TopicPartition,
                exception);
            CaptureFailure(exception);
            _shutdownCancellation.Cancel();
            _readGate?.NotifyProgress();
            return;
        }

        TryQueueCommand(RuntimeCommand<TKey, TValue>.StopFailed(lane, exception));
    }

    private async ValueTask DrainCommandsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (TryReadCommand(out RuntimeCommand<TKey, TValue> command))
        {
            switch (command.Kind)
            {
                case RuntimeCommandKind.Resume:
                    if (_lanes.TryGetValue(command.Lane!.TopicPartition, out PartitionLane<TKey, TValue>? lane))
                    {
                        ResumeIfNeeded(lane);
                    }

                    break;

                case RuntimeCommandKind.ResumeBudgetPaused:
                    ResumeBudgetPausedLanes();
                    break;

                case RuntimeCommandKind.Commit:
                    await CompleteCommitCommandAsync(command, _shutdownCancellation.Token).ConfigureAwait(false);
                    // A cooperative commit may finish after input cancellation.
                    // Leave later commands queued for the dedicated shutdown drain.
                    cancellationToken.ThrowIfCancellationRequested();
                    break;

                case RuntimeCommandKind.StopFailed:
                    await StopFailedLaneAsync(command.Lane!, command.Exception!, cancellationToken).ConfigureAwait(false);
                    break;

                case RuntimeCommandKind.RestartLane:
                    RestartLaneIfStillAssigned(command.Partition);
                    break;

                case RuntimeCommandKind.AssignPartitions:
                    RecordCallbackAssignment(command.Partitions!);
                    StartAssignedPartitions(command.Partitions!);
                    break;

                case RuntimeCommandKind.Seek:
                    await SeekPartitionAsync(command, cancellationToken).ConfigureAwait(false);
                    break;

                case RuntimeCommandKind.StopPartitions:
                    try
                    {
                        await StopPartitionsAsync(
                            command.Partitions!,
                            command.StopReason,
                            cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // A failed or cancelled stop still releases the revocation callback.
                        // StopPartitionsAsync has stopped every revoked lane before it throws,
                        // and the run is ending.
                        command.Completion?.TrySetResult();
                    }

                    break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private bool TryReadCommand(out RuntimeCommand<TKey, TValue> command)
    {
        if (_deferredCommands is { Count: > 0 })
        {
            command = _deferredCommands.Dequeue();
            return true;
        }

        return _commands.Reader.TryRead(out command);
    }

    private async ValueTask CompleteCommitCommandAsync(
        RuntimeCommand<TKey, TValue> command,
        CancellationToken cancellationToken)
    {
        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                command.CancellationToken);

            await CommitLaneAsync(command.Lane!, linkedCancellation.Token).ConfigureAwait(false);
            command.Completion!.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            command.Completion!.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            command.Completion!.TrySetException(ex);
        }
    }

    private async ValueTask StopFailedLaneAsync(
        PartitionLane<TKey, TValue> lane,
        Exception exception,
        CancellationToken cancellationToken)
    {
        // A seek, or a revoke followed by an assignment, can replace the lane before its failure
        // arrives. The failure belongs to the lane that reported it, not to its replacement.
        if (!_lanes.TryGetValue(lane.TopicPartition, out PartitionLane<TKey, TValue>? current) || !ReferenceEquals(current, lane))
        {
            return;
        }

        _lanes.Remove(lane.TopicPartition);
        if (_options.ErrorPolicy == PartitionWorkerErrorPolicy.StopPartition)
        {
            _stoppedByFailure.Add(lane.TopicPartition);
            if (_pausedByRuntime.Add(lane.TopicPartition))
            {
                _consumer.Partitions.Pause(lane.TopicPartition);
            }

            LogPartitionProcessorFailureStoppingPartition(
                lane.TopicPartition,
                exception);
        }

        await StopLaneAsync(
            lane,
            PartitionStopReason.Failure,
            commitProcessed: false,
            cancellationToken).ConfigureAwait(false);

        if (_options.ErrorPolicy != PartitionWorkerErrorPolicy.Ignore)
        {
            return;
        }

        if (!_shutdownCancellation.IsCancellationRequested
            && IsAssigned(lane.TopicPartition, ReadAssignment())
            && !_lanes.ContainsKey(lane.TopicPartition))
        {
            if (lane.LastProcessedOffset.HasValue)
            {
                _ignoreRestartFailures.Remove(lane.TopicPartition);
            }

            int restartAttempt = RecordIgnoreRestartFailure(lane.TopicPartition);
            TimeSpan restartDelay = _options.GetIgnoreRestartDelay(restartAttempt);
            LogPartitionProcessorFailureIgnored(
                lane.TopicPartition,
                restartAttempt,
                restartDelay,
                exception);

            // Without a lane the runtime cannot enumerate this partition's batches, and the
            // consumer would refetch every unenumerated batch. Hold the partition paused until
            // its lane restarts so the backoff keeps its fetched data and does no extra I/O.
            if (_pausedByRuntime.Add(lane.TopicPartition))
            {
                _consumer.Partitions.Pause(lane.TopicPartition);
            }

            // The consumer position is past every record routed to the failed lane. Rewind to
            // the first record its processor never received, so the restarted lane processes
            // those records instead of committing past them.
            if (GetFirstUndeliveredOffset(lane) is { } rewindOffset)
            {
                _consumer.Seek(rewindOffset);
            }

            _pendingIgnoreRestarts.Add(lane.TopicPartition);
            _ignoreRestartRecords[lane.TopicPartition] = (lane.UncommittedRecords, lane.Replay);
            ScheduleIgnoreRestart(lane.TopicPartition, restartDelay);
        }
        else if (!_lanes.ContainsKey(lane.TopicPartition) && _pausedByRuntime.Remove(lane.TopicPartition))
        {
            _consumer.Partitions.Resume(lane.TopicPartition);
        }
    }

    // Dispatcher gaps precede the channel, which precedes a backpressured route.
    private static TopicPartitionOffset? GetFirstUndeliveredOffset(PartitionLane<TKey, TValue> lane)
    {
        if (lane.Replay is { Gaps.Count: > 0 } replay)
        {
            return replay.Gaps.Peek().Start;
        }

        return lane.FirstUndeliveredOffset ?? lane.HeldRecordOffset;
    }

    private void RestartLaneIfStillAssigned(TopicPartition partition)
    {
        _ignoreRestartRecords.Remove(partition, out (long Records, KeyOrderedReplay? Replay) inherited);
        if (!_pendingIgnoreRestarts.Remove(partition)
            || _shutdownCancellation.IsCancellationRequested
            || !IsAssigned(partition, ReadAssignment())
            || _stoppedByFailure.Contains(partition)
            || _lanes.ContainsKey(partition))
        {
            return;
        }

        if (_pausedByRuntime.Remove(partition))
        {
            _consumer.Partitions.Resume(partition);
        }

        StartLane(partition, inherited.Records, inherited.Replay);
    }

    private void ScheduleIgnoreRestart(TopicPartition partition, TimeSpan delay)
    {
        Task task = ScheduleIgnoreRestartAsync(partition, delay);
        _ignoreRestartTasks.TryAdd(task, 0);

        _ = task.ContinueWith(
            static (completedTask, state) =>
            {
                var runtime = (PartitionedConsumerRuntime<TKey, TValue>)state!;
                runtime.CompleteIgnoreRestartTask(completedTask);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ScheduleIgnoreRestartAsync(
        TopicPartition partition,
        TimeSpan delay)
    {
        await Task.Delay(delay, _restartCancellation.Token).ConfigureAwait(false);
        TryQueueCommand(RuntimeCommand<TKey, TValue>.RestartLane(partition));
    }

    private void CompleteIgnoreRestartTask(Task task)
    {
        _ignoreRestartTasks.TryRemove(task, out _);

        if (!task.IsFaulted || task.Exception is null)
        {
            return;
        }

        Exception exception = task.Exception.InnerExceptions.Count == 1
            ? task.Exception.InnerException!
            : task.Exception;
        CaptureFailure(exception);
        _shutdownCancellation.Cancel();
    }

    private async ValueTask StopLaneAsync(
        PartitionLane<TKey, TValue> lane,
        PartitionStopReason reason,
        bool commitProcessed,
        CancellationToken cancellationToken)
    {
        Exception? exception = await WaitLaneStopAsync(
            reason,
            BeginLaneStop(lane, reason, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        try
        {
            if (commitProcessed)
            {
                await CommitStoppedLaneAsync(
                    lane,
                    reason == PartitionStopReason.Revoke ? OffsetCommitReason.Revoke : OffsetCommitReason.Stop,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            FailOnLaneStopException(exception);
        }
    }

    private PartitionStopPolicy GetStopPolicy(PartitionStopReason reason)
    {
        return reason is PartitionStopReason.Failure or PartitionStopReason.Lost
            ? PartitionStopPolicy.Cancel
            : _options.StopPolicy;
    }

    private ValueTask<Exception?> BeginLaneStop(
        PartitionLane<TKey, TValue> lane,
        PartitionStopReason reason,
        CancellationToken cancellationToken)
    {
        return lane.StopAsync(GetStopPolicy(reason), _options.StopTimeout,
            reason == PartitionStopReason.Shutdown ? cancellationToken : CancellationToken.None);
    }

    private async ValueTask<Exception?> WaitLaneStopAsync(
        PartitionStopReason reason,
        ValueTask<Exception?> stopping,
        CancellationToken cancellationToken)
    {
        return GetStopPolicy(reason) == PartitionStopPolicy.Drain && !stopping.IsCompleted
            ? await DrainHandlerCommitsAsync(stopping.AsTask(), cancellationToken).ConfigureAwait(false)
            : await stopping.ConfigureAwait(false);
    }

    private void FailOnLaneStopException(Exception? exception)
    {
        if (exception is not null
            && (_options.ErrorPolicy == PartitionWorkerErrorPolicy.StopConsumer || exception is TimeoutException))
        {
            CaptureFailure(exception);
            _shutdownCancellation.Cancel();
        }
    }

    private async ValueTask<Exception?> DrainHandlerCommitsAsync(
        Task<Exception?> stopping,
        CancellationToken cancellationToken)
    {
        using var signal = new AsyncAutoResetSignal();
        using var commitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.StopTimeout != Timeout.InfiniteTimeSpan)
        {
            commitCancellation.CancelAfter(_options.StopTimeout);
        }

        Volatile.Write(ref _stopSignal, signal);
        _ = stopping.ContinueWith(static (_, state) => ((AsyncAutoResetSignal)state!).Signal(),
            signal, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            while (!stopping.IsCompleted)
            {
                while (!stopping.IsCompleted && _commands.Reader.TryRead(out RuntimeCommand<TKey, TValue> command))
                {
                    if (command.Kind == RuntimeCommandKind.Commit)
                    {
                        await CompleteCommitCommandAsync(command, commitCancellation.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // Preserve control-command order without starting replacement
                        // lanes or recursively stopping partitions during this drain.
                        (_deferredCommands ??= new Queue<RuntimeCommand<TKey, TValue>>()).Enqueue(command);
                    }
                }

                if (!stopping.IsCompleted)
                {
                    await signal.WaitAsync(Timeout.Infinite).ConfigureAwait(false);
                }
            }

            return await stopping.ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _stopSignal, null);
        }
    }

    private async ValueTask StopPartitionsAsync(
        TopicPartition[] partitions,
        PartitionStopReason reason,
        CancellationToken cancellationToken)
    {
        RecordCallbackRevocation(partitions);

        // Every lane starts stopping before any is awaited, so the lanes stop in parallel. A
        // revocation callback blocks the coordinator's heartbeats until it returns, so it must
        // wait about one StopTimeout, not one per revoked lane. Allocated once per stop command.
        var lanes = new PartitionLane<TKey, TValue>?[partitions.Length];
        var stopping = new ValueTask<Exception?>[partitions.Length];
        for (int i = 0; i < partitions.Length; i++)
        {
            TopicPartition partition = partitions[i];
            _stoppedByFailure.Remove(partition);
            if (DetachLane(partition) is { } lane)
            {
                lanes[i] = lane;
                stopping[i] = BeginLaneStop(lane, reason, cancellationToken);
            }
        }

        // Every lane is waited for even when an earlier one fails: the revocation callback
        // releases every revoked partition when this returns, so none may still run. The
        // runtime commit comes after the last lane, because the runtime serves a draining
        // lane's handler commits only while it waits for a lane, not while it commits.
        var laneExceptions = new Exception?[partitions.Length];
        Exception? failure = null;
        for (int i = 0; i < lanes.Length; i++)
        {
            if (lanes[i] is null)
            {
                continue;
            }

            try
            {
                laneExceptions[i] = await WaitLaneStopAsync(reason, stopping[i], cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        try
        {
            if (reason == PartitionStopReason.Revoke && ShouldCommitOnPartitionStop())
            {
                await CommitRevokedLanesAsync(lanes, cancellationToken).ConfigureAwait(false);
            }
            else if (IsTransactional && failure is null)
            {
                await FinishStoppedLanesTransactionAsync(lanes, reason, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            failure ??= exception;
        }

        for (int i = 0; i < laneExceptions.Length; i++)
        {
            FailOnLaneStopException(laneExceptions[i]);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        StartAssignedPartitions(ReadAssignment());
    }

    private async ValueTask StopPartitionAsync(
        TopicPartition partition,
        PartitionStopReason reason,
        CancellationToken cancellationToken)
    {
        if (DetachLane(partition) is not { } lane)
        {
            return;
        }

        await StopLaneAsync(
            lane,
            reason,
            commitProcessed: reason == PartitionStopReason.Revoke && ShouldCommitOnPartitionStop(),
            cancellationToken).ConfigureAwait(false);

        if (IsTransactional)
        {
            await FinishStoppedLanesTransactionAsync([lane], reason, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes <paramref name="partition"/>'s lane and its runtime pause and restart state.</summary>
    private PartitionLane<TKey, TValue>? DetachLane(TopicPartition partition)
    {
        _lanes.Remove(partition, out PartitionLane<TKey, TValue>? lane);
        _pausedByRuntime.Remove(partition);
        _pendingIgnoreRestarts.Remove(partition);
        _ignoreRestartFailures.Remove(partition);
        _ignoreRestartRecords.Remove(partition);
        return lane;
    }

    private async ValueTask StopAllAsync(CancellationToken cancellationToken)
    {
        try
        {
            PartitionLane<TKey, TValue>[] lanes = _lanes.Values.ToArray();
            foreach (PartitionLane<TKey, TValue> lane in lanes)
            {
                _lanes.Remove(lane.TopicPartition);
                try
                {
                    await StopLaneAsync(
                        lane,
                        PartitionStopReason.Shutdown,
                        commitProcessed: ShouldCommitOnPartitionStop(),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
                {
                    // A canceled final commit must not leave the remaining lanes running.
                    CaptureFailure(exception);
                }
            }

            // A failed run aborts instead: a failed handler's partial output is in the transaction.
            if (IsTransactional && _failure is null)
            {
                try
                {
                    await CommitTransactionAsync(OffsetCommitReason.Stop, lanes, seekCommit: null, cancellationToken, beginNext: false)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
                {
                    CaptureFailure(exception);
                }
            }
        }
        finally
        {
            if (_pausedByRuntime.Count > 0)
            {
                _consumer.Partitions.Resume(_pausedByRuntime.ToArray());
                _pausedByRuntime.Clear();
            }

            _pendingIgnoreRestarts.Clear();
            _ignoreRestartRecords.Clear();
        }
    }

    private ValueTask StopAllBoundedAsync()
    {
        // Share the shutdown deadline with a handler commit already in flight.
        if (_options.StopPolicy == PartitionStopPolicy.Drain)
        {
            return StopAllAsync(_shutdownCancellation.Token);
        }

        if (_options.StopTimeout == Timeout.InfiniteTimeSpan)
        {
            return StopAllAsync(CancellationToken.None);
        }

        return StopAllWithTimeoutAsync();
    }

    private async ValueTask StopAllWithTimeoutAsync()
    {
        using var stopCancellation = new CancellationTokenSource(_options.StopTimeout);
        await StopAllAsync(stopCancellation.Token).ConfigureAwait(false);
    }

    private async ValueTask StopScheduledRestartsAsync()
    {
        await _restartCancellation.CancelAsync().ConfigureAwait(false);

        Task[] tasks = _ignoreRestartTasks.Keys.ToArray();

        if (tasks.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_restartCancellation.IsCancellationRequested)
        {
        }
    }

    private async ValueTask CommitPeriodicallyAsync(CancellationToken cancellationToken)
    {
        if (_options.CommitPolicy is not (PartitionCommitPolicy.CommitCompletedPeriodically or PartitionCommitPolicy.CommitCompletedInTransaction)
            || !_hasConsumerGroup)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now < _nextPeriodicCommit)
        {
            return;
        }

        _nextPeriodicCommit = now.Add(_options.CommitInterval);

        if (IsTransactional)
        {
            await CommitTransactionAsync(OffsetCommitReason.Periodic, stoppedLanes: null, seekCommit: null, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        List<(PartitionLane<TKey, TValue> Lane, TopicPartitionOffset Offset, long CompletedRecords)>? pending = null;
        foreach (PartitionLane<TKey, TValue> lane in _lanes.Values)
        {
            if (lane.GetUncommittedOffset(out long completedRecords) is { } offset)
            {
                (pending ??= []).Add((lane, offset, completedRecords));
            }
        }

        if (pending is not null)
        {
            await CommitPendingOffsetsAsync(pending, OffsetCommitReason.Periodic, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits the revoked lanes' completed offsets in one request. The coordinator sends no
    /// heartbeat until the revocation callback returns, so the commit is bounded by
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/>, not by the consumer's API timeout.
    /// </summary>
    private async ValueTask CommitRevokedLanesAsync(
        PartitionLane<TKey, TValue>?[] lanes,
        CancellationToken cancellationToken)
    {
        List<(PartitionLane<TKey, TValue> Lane, TopicPartitionOffset Offset, long CompletedRecords)>? pending = null;
        foreach (PartitionLane<TKey, TValue>? lane in lanes)
        {
            if (lane is not null && lane.GetUncommittedOffset(out long completedRecords) is { } offset)
            {
                (pending ??= []).Add((lane, offset, completedRecords));
            }
        }

        if (pending is null)
        {
            return;
        }

        if (_options.StopTimeout == Timeout.InfiniteTimeSpan)
        {
            await CommitPendingOffsetsAsync(pending, OffsetCommitReason.Revoke, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var commitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        commitCancellation.CancelAfter(_options.StopTimeout);
        try
        {
            await CommitPendingOffsetsAsync(pending, OffsetCommitReason.Revoke, commitCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Holding the callback longer risks the member's session. The next owner starts
            // from the last committed offset and processes these records again.
            LogRevokeCommitTimedOut(pending.Count);
        }
    }

    private async ValueTask CommitPendingOffsetsAsync(
        List<(PartitionLane<TKey, TValue> Lane, TopicPartitionOffset Offset, long CompletedRecords)> pending,
        OffsetCommitReason reason,
        CancellationToken cancellationToken)
    {
        var offsets = new TopicPartitionOffset[pending.Count];
        long newlyCompleted = 0L;
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = pending[i].Offset;
            newlyCompleted += GetNewlyCompletedRecords(pending[i].Lane, pending[i].CompletedRecords);
        }

        try
        {
            await CommitRuntimeOffsetsAsync(offsets, newlyCompleted, reason, cancellationToken).ConfigureAwait(false);
        }
        catch (GroupException exception) when (IsMembershipLoss(exception))
        {
            // The heartbeat path reports the lost partitions and rejoins; a fenced commit
            // changed nothing, so the run continues instead of faulting.
            LogRuntimeCommitRejected(exception);
            return;
        }

        foreach ((PartitionLane<TKey, TValue> lane, TopicPartitionOffset offset, long completedRecords) in pending)
        {
            lane.MarkCommitted(offset.Offset, completedRecords);
        }
    }

    // skipUnchanged applies only to runtime-managed commits. A handler's CommitProcessedAsync always
    // reaches the consumer, so it reports a fenced membership even when the offset is unchanged.
    private async ValueTask CommitLaneAsync(
        PartitionLane<TKey, TValue> lane,
        CancellationToken cancellationToken,
        bool skipUnchanged = false,
        OffsetCommitReason reason = OffsetCommitReason.Stop)
    {
        long completedRecords = 0L;
        if ((skipUnchanged ? lane.GetUncommittedOffset(out completedRecords) : lane.GetCommitOffset(out completedRecords)) is not { } offset)
        {
            return;
        }

        if (skipUnchanged)
        {
            await CommitRuntimeOffsetsAsync(
                [offset],
                GetNewlyCompletedRecords(lane, completedRecords),
                reason,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _consumer.CommitAsync([offset], cancellationToken).ConfigureAwait(false);
        }

        lane.MarkCommitted(offset.Offset, completedRecords);
    }

    // A commit that finished meanwhile may already cover more than this snapshot; report no negative count.
    private static long GetNewlyCompletedRecords(PartitionLane<TKey, TValue> lane, long completedRecords)
    {
        return Math.Max(0, completedRecords - lane.CommittedRecords);
    }

    /// <summary>
    /// Sends a commit the runtime decided on, wrapped in the configured observer's callbacks.
    /// Observer failures are logged and never change the commit or its outcome.
    /// </summary>
    private async ValueTask CommitRuntimeOffsetsAsync(
        TopicPartitionOffset[] offsets,
        long completedRecords,
        OffsetCommitReason reason,
        CancellationToken cancellationToken)
    {
        IOffsetCommitObserver? observer = _options.CommitObserver;
        if (observer is null)
        {
            await SendRuntimeCommitAsync(offsets, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Read-only view: the observer must not be able to change what gets committed.
        var observation = new OffsetCommitObservation(
            reason,
            new System.Collections.ObjectModel.ReadOnlyCollection<TopicPartitionOffset>(offsets),
            completedRecords);
        object? state = null;
        try
        {
            state = observer.OnCommitStarting(observation);
        }
        catch (Exception exception)
        {
            LogCommitObserverFailed(exception);
        }

        try
        {
            await SendRuntimeCommitAsync(offsets, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            NotifyCommitCompleted(observer, observation, state, exception);
            throw;
        }

        NotifyCommitCompleted(observer, observation, state, null);
    }

    private void NotifyCommitCompleted(
        IOffsetCommitObserver observer,
        OffsetCommitObservation observation,
        object? state,
        Exception? exception)
    {
        try
        {
            observer.OnCommitCompleted(observation, state, exception);
        }
        catch (Exception observerException)
        {
            LogCommitObserverFailed(observerException);
        }
    }

    private async ValueTask CommitStoppedLaneAsync(
        PartitionLane<TKey, TValue> lane,
        OffsetCommitReason reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await CommitLaneAsync(lane, cancellationToken, skipUnchanged: true, reason).ConfigureAwait(false);
        }
        catch (GroupException exception) when (IsMembershipLoss(exception))
        {
            LogRuntimeCommitRejected(exception);
        }
    }

    private ValueTask SendRuntimeCommitAsync(TopicPartitionOffset[] offsets, CancellationToken cancellationToken)
    {
        if (!IsTransactional)
        {
            return _consumer.CommitAsync(offsets, cancellationToken);
        }

        ConsumerGroupMetadata metadata = _consumer.ConsumerGroupMetadata
            ?? throw new InvalidOperationException("The consumer has no group membership to send offsets to the transaction with.");
        IPartitionedTransaction transaction = _transaction
            ?? throw new InvalidOperationException("No transaction is open.");

        // The transaction ends here whatever the outcome: a failed commit is aborted by the caller.
        _transaction = null;
        _uncommittedTransaction = transaction;
        return transaction.CommitAsync(offsets, metadata, cancellationToken);
    }

    /// <summary>
    /// Commits the open transaction after revoked or lost lanes stopped. A revoke commits it with
    /// their completed offsets. A lost partition's output cannot commit without its offsets, so a
    /// loss aborts the transaction when a lost lane read records no commit covers.
    /// </summary>
    private async ValueTask FinishStoppedLanesTransactionAsync(
        PartitionLane<TKey, TValue>?[] lanes,
        PartitionStopReason reason,
        CancellationToken cancellationToken)
    {
        if (reason == PartitionStopReason.Revoke)
        {
            await CommitTransactionAsync(OffsetCommitReason.Revoke, lanes, seekCommit: null, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (reason != PartitionStopReason.Lost)
        {
            return;
        }

        foreach (PartitionLane<TKey, TValue>? lane in lanes)
        {
            if (lane is not null && lane.HasUncommittedReads)
            {
                _readGate!.Close();
                try
                {
                    // Let the remaining lanes' handlers finish what they read, so none produces
                    // after the abort. A lane that does not finish in time stops cancelled.
                    await WaitForCompletedReadsAsync(bounded: true, cancellationToken).ConfigureAwait(false);
                    await AbortAndRewindAsync(
                        new InvalidOperationException(
                            $"Partition {lane.TopicPartition.Topic}-{lane.TopicPartition.Partition} was lost with output in the open transaction."),
                        beginNext: true,
                        cancellationToken,
                        bounded: true).ConfigureAwait(false);
                }
                finally
                {
                    _readGate.Open();
                }

                return;
            }
        }
    }

    /// <summary>
    /// Commits the open transaction with the completed offsets of every active lane and of
    /// <paramref name="stoppedLanes"/>. Processors stop reading first, and the commit waits until
    /// every record they read has completed, so the transaction holds the output of exactly the
    /// records its offsets cover. A commit that cannot finish aborts the transaction and rewinds the
    /// active lanes to their committed offsets. Runs on the runtime loop, once per commit.
    /// A revoke's wait and commit share one <see cref="PartitionedProcessingOptions.StopTimeout"/>,
    /// because the member holds the revocation callback until they finish.
    /// </summary>
    /// <param name="seekCommit">For a seek, the offset to commit for the seeked partition in place
    /// of its stopped lane's progress, so a restart resumes from the seek target.</param>
    /// <returns>The commit's failure when the transaction was aborted and the active lanes rewound;
    /// otherwise null.</returns>
    private async ValueTask<Exception?> CommitTransactionAsync(
        OffsetCommitReason reason,
        PartitionLane<TKey, TValue>?[]? stoppedLanes,
        TopicPartitionOffset? seekCommit,
        CancellationToken cancellationToken,
        bool beginNext = true)
    {
        if (_transaction is null)
        {
            return null;
        }

        bool bounded = reason == OffsetCommitReason.Revoke;
        using CancellationTokenSource? revokeCancellation = bounded && _options.StopTimeout != Timeout.InfiniteTimeSpan
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        revokeCancellation?.CancelAfter(_options.StopTimeout);
        CancellationToken commitToken = revokeCancellation?.Token ?? cancellationToken;

        TransactionReadGate gate = _readGate!;
        bool commitSent = false;
        gate.Close();
        try
        {
            if (!await WaitForCompletedReadsAsync(bounded, commitToken).ConfigureAwait(false))
            {
                throw new TimeoutException(
                    $"Partition processors did not complete the records they read within {_options.StopTimeout}.");
            }

            List<(PartitionLane<TKey, TValue>? Lane, TopicPartitionOffset Offset, long CompletedRecords)>? pending = null;
            if (stoppedLanes is null && seekCommit is { } partitionOnly)
            {
                (pending ??= []).Add((null, partitionOnly, 0));
            }

            if (stoppedLanes is not null)
            {
                foreach (PartitionLane<TKey, TValue>? lane in stoppedLanes)
                {
                    if (lane is null)
                    {
                        continue;
                    }

                    // A handler the stop cancelled may have produced part of its output.
                    if (lane.HasUncompletedReads)
                    {
                        throw new InvalidOperationException(
                            $"Partition processor for {lane.TopicPartition.Topic}-{lane.TopicPartition.Partition} stopped before completing the records it read.");
                    }

                    TopicPartitionOffset? offset = lane.GetUncommittedOffset(out long completedRecords);
                    if (seekCommit is { } target)
                    {
                        // Like a non-transactional seek commit, a position behind the frontier counts no records.
                        offset = target;
                        completedRecords = 0;
                    }

                    if (offset is { } value)
                    {
                        (pending ??= []).Add((lane, value, completedRecords));
                    }
                }
            }

            foreach (PartitionLane<TKey, TValue> lane in _lanes.Values)
            {
                if (lane.GetUncommittedOffset(out long completedRecords) is { } offset)
                {
                    (pending ??= []).Add((lane, offset, completedRecords));
                }
            }

            if (pending is null)
            {
                // Every record read so far is committed, so the transaction holds no output.
                if (!beginNext)
                {
                    await AbortOpenTransactionAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
                }

                return null;
            }

            var offsets = new TopicPartitionOffset[pending.Count];
            long newlyCompleted = 0L;
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = pending[i].Offset;
                if (pending[i].Lane is { } lane)
                {
                    newlyCompleted += GetNewlyCompletedRecords(lane, pending[i].CompletedRecords);
                }
            }

            commitSent = true;
            await CommitRuntimeOffsetsAsync(offsets, newlyCompleted, reason, commitToken).ConfigureAwait(false);
            _uncommittedTransaction = null;
            _transactionOutcome = PartitionedTransactionOutcome.Committed;

            foreach ((PartitionLane<TKey, TValue>? lane, TopicPartitionOffset offset, long completedRecords) in pending)
            {
                lane?.MarkCommitted(offset.Offset, completedRecords);
            }

            if (beginNext)
            {
                BeginNextTransaction();
            }

            return null;
        }
        catch (OperationCanceledException) when (!commitSent && stoppedLanes is null && seekCommit is null && IsDrainingStop(cancellationToken))
        {
            // A graceful stop interrupted the wait before anything was sent. The transaction holds
            // only active lanes' output, and shutdown drains those lanes and commits it.
            throw;
        }
        catch (Exception exception) when (_transaction is not null || _uncommittedTransaction is not null)
        {
            await AbortAndRewindAsync(exception, beginNext, cancellationToken, bounded).ConfigureAwait(false);
            return exception;
        }
        finally
        {
            gate.Open();
        }
    }

    /// <summary>
    /// True when <paramref name="cancellationToken"/> was cancelled by the run stopping under
    /// <see cref="PartitionStopPolicy.Drain"/>, before a failure or the shutdown deadline.
    /// </summary>
    private bool IsDrainingStop(CancellationToken cancellationToken)
    {
        return cancellationToken.IsCancellationRequested
            && _options.StopPolicy == PartitionStopPolicy.Drain
            && _failure is null
            && !_shutdownCancellation.IsCancellationRequested;
    }

    /// <summary>
    /// Waits until every active lane's processor completed the records it read. Completions signal
    /// the gate; the wait also wakes periodically to observe a failure or cancellation.
    /// </summary>
    private async ValueTask<bool> WaitForCompletedReadsAsync(bool bounded, CancellationToken cancellationToken)
    {
        TransactionReadGate gate = _readGate!;
        // The closed gate prevents partial batches from filling. Wake retained partitions
        // once per barrier, including dispatchers with a read already pending.
        if (_options.MaxHandlerBatchWait > TimeSpan.Zero)
        {
            foreach (PartitionLane<TKey, TValue> lane in _lanes.Values)
            {
                lane.WakeDispatcher();
            }
        }

        TimeSpan timeout = bounded ? _options.StopTimeout : Timeout.InfiniteTimeSpan;
        DateTimeOffset deadline = timeout == Timeout.InfiniteTimeSpan
            ? DateTimeOffset.MaxValue
            : DateTimeOffset.UtcNow.Add(timeout);

        while (true)
        {
            bool pending = false;
            foreach (PartitionLane<TKey, TValue> lane in _lanes.Values)
            {
                if (lane.HasUncompletedReads)
                {
                    pending = true;
                    break;
                }
            }

            if (!pending)
            {
                return true;
            }

            ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();
            _shutdownCancellation.Token.ThrowIfCancellationRequested();

            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            await gate.WaitForProgressAsync((int)Math.Min(remaining.TotalMilliseconds, TransactionWaitPollMilliseconds))
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Aborts the transaction and, unless the run is ending, rewinds every active lane to its
    /// committed offset under a new transaction, so the aborted output is produced again. The gate
    /// is closed on entry: the active lanes discard their queued records before it opens, and they
    /// stop before the new transaction begins, so a cancelled handler's output cannot join it.
    /// A <paramref name="bounded"/> abort runs inside a revocation callback, so it gets one
    /// <see cref="PartitionedProcessingOptions.StopTimeout"/>; one that does not finish ends the run.
    /// </summary>
    private async ValueTask AbortAndRewindAsync(
        Exception exception,
        bool beginNext,
        CancellationToken cancellationToken,
        bool bounded = false)
    {
        TimeSpan abortTimeout = bounded ? _options.StopTimeout : Timeout.InfiniteTimeSpan;
        if (!beginNext
            || _failure is not null
            || cancellationToken.IsCancellationRequested
            || _shutdownCancellation.IsCancellationRequested)
        {
            await AbortOpenTransactionAsync(abortTimeout).ConfigureAwait(false);
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        LogTransactionAborted(exception);

        // Allocated once per abort, never per message.
        PartitionLane<TKey, TValue>[] lanes = _lanes.Values.ToArray();
        foreach (PartitionLane<TKey, TValue> lane in lanes)
        {
            lane.DiscardQueuedRecords();
            _lanes.Remove(lane.TopicPartition);
        }

        _readGate!.Open();
        var stopping = new ValueTask<Exception?>[lanes.Length];
        for (int i = 0; i < lanes.Length; i++)
        {
            stopping[i] = lanes[i].StopAsync(PartitionStopPolicy.Cancel, _options.StopTimeout, CancellationToken.None);
        }

        try
        {
            await AbortOpenTransactionAsync(abortTimeout, throwOnFailure: true).ConfigureAwait(false);
        }
        catch (Exception abortException)
        {
            CaptureFailure(abortException);
            _shutdownCancellation.Cancel();
        }

        for (int i = 0; i < stopping.Length; i++)
        {
            FailOnLaneStopException(await stopping[i].ConfigureAwait(false));
        }

        ThrowIfFailed();
        BeginNextTransaction();

        foreach (PartitionLane<TKey, TValue> lane in lanes)
        {
            RestartRewoundLane(lane);
        }
    }

    /// <summary>Starts a stopped lane's partition again from where an aborted transaction rewinds it.</summary>
    private void RestartRewoundLane(PartitionLane<TKey, TValue> lane)
    {
        TopicPartition partition = lane.TopicPartition;
        if (lane.GetRewindOffset() is { } offset)
        {
            _consumer.Seek(offset);
            (_seekedPartitions ??= []).Add(partition);
        }

        if (_pausedByRuntime.Remove(partition))
        {
            _consumer.Partitions.Resume(partition);
        }

        StartLane(partition);
    }

    private void NotifyTransactionCompleted()
    {
        if (_transactionOutcome is not { } outcome)
        {
            return;
        }

        _transactionOutcome = null;
        try
        {
            _options.OnTransactionCompleted?.Invoke(outcome);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Partitioned consumer transaction completion callback threw.");
        }
    }

    private void BeginNextTransaction()
    {
        NotifyTransactionCompleted();
        _transaction = _transactionalProducer!.BeginTransaction();
    }

    /// <summary>
    /// Aborts the open transaction, or one whose commit failed, giving up after
    /// <paramref name="timeout"/>. Logs a failure unless asked to throw it.
    /// </summary>
    private async ValueTask AbortOpenTransactionAsync(TimeSpan timeout, bool throwOnFailure = false)
    {
        IPartitionedTransaction? transaction = _transaction ?? _uncommittedTransaction;
        _transaction = null;
        _uncommittedTransaction = null;
        if (transaction is null)
        {
            return;
        }

        _transactionOutcome = PartitionedTransactionOutcome.Unknown;
        using CancellationTokenSource? abortCancellation = timeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(timeout);
        try
        {
            await transaction.AbortAsync(abortCancellation?.Token ?? CancellationToken.None).ConfigureAwait(false);
            _transactionOutcome = PartitionedTransactionOutcome.Aborted;
        }
        catch (OperationCanceledException) when (abortCancellation?.IsCancellationRequested == true)
        {
            var timeoutException = new TimeoutException($"The transaction abort did not finish within {timeout}.");
            if (throwOnFailure)
            {
                throw timeoutException;
            }

            LogTransactionAbortFailed(timeoutException);
        }
        catch (Exception exception) when (!throwOnFailure)
        {
            LogTransactionAbortFailed(exception);
        }
    }

    // CommitAsync reports a commit attempted outside an active membership with these codes.
    // The coordinator rejected it before anything changed, and polling rejoins the group.
    private static bool IsMembershipLoss(GroupException exception)
    {
        return exception.ErrorCode is ErrorCode.FencedMemberEpoch
            or ErrorCode.UnknownMemberId
            or ErrorCode.StaleMemberEpoch;
    }

    private bool ShouldCommitOnPartitionStop()
    {
        return _options.IsRuntimeManagedCommitPolicy && !IsTransactional && _hasConsumerGroup;
    }

    private int RecordIgnoreRestartFailure(TopicPartition partition)
    {
        int nextAttempt = _ignoreRestartFailures.TryGetValue(partition, out int current)
            && current < int.MaxValue
                ? current + 1
                : 1;

        _ignoreRestartFailures[partition] = nextAttempt;
        return nextAttempt;
    }

    private void ThrowIfFailed()
    {
        _failure?.Throw();
    }

    private void CaptureFailure(Exception exception)
    {
        lock (_failureGate)
        {
            _failure ??= ExceptionDispatchInfo.Capture(exception);
        }
    }

    private void CompletePendingCommands()
    {
        while (TryReadCommand(out RuntimeCommand<TKey, TValue> command))
        {
            // Shutdown has already stopped and committed every lane, so a revocation waiting
            // for a stop command is released; a commit request that never ran is cancelled.
            if (command.Kind == RuntimeCommandKind.Commit)
            {
                command.Completion!.TrySetCanceled();
            }
            else if (command.Kind == RuntimeCommandKind.Seek)
            {
                command.Completion!.TrySetException(CreateSeekStoppedException(command.SeekOffset));
            }
            else
            {
                command.Completion?.TrySetResult();
            }
        }
    }

    private void LogPartitionProcessorFailureStoppingConsumer(
        TopicPartition partition,
        Exception exception)
    {
        _logger.LogError(
            exception,
            "Partition processor for {Topic}-{Partition} failed; stopping partitioned consumer.",
            partition.Topic,
            partition.Partition);
    }

    private void LogPartitionProcessorFailureStoppingPartition(
        TopicPartition partition,
        Exception exception)
    {
        _logger.LogWarning(
            exception,
            "Partition processor for {Topic}-{Partition} failed under StopPartition; pausing partition.",
            partition.Topic,
            partition.Partition);
    }

    private void LogRevokeCommitTimedOut(int partitionCount)
    {
        _logger.LogWarning(
            "Partitioned consumer commit for {PartitionCount} revoked partitions did not finish within StopTimeout; releasing them uncommitted, so their next owner processes the completed records again.",
            partitionCount);
    }

    private void LogSeekCommitFailed(TopicPartitionOffset offset, Exception exception)
    {
        _logger.LogWarning(
            exception,
            "Partitioned consumer commit of seek position {Offset} for {Topic}-{Partition} failed; the partition seeks anyway and its processor commits its own progress.",
            offset.Offset,
            offset.Topic,
            offset.Partition);
    }

    private void LogTransactionAborted(Exception exception)
    {
        _logger.LogWarning(
            exception,
            "Partitioned consumer aborted its transaction; partitions it still owns rewind to their committed offsets and process those records again.");
    }

    private void LogTransactionAbortFailed(Exception exception)
    {
        _logger.LogWarning(exception, "Partitioned consumer failed to abort its open transaction.");
    }

    private void LogCommitObserverFailed(Exception exception)
    {
        _logger.LogWarning(
            exception,
            "Partitioned consumer commit observer threw; the commit proceeds unchanged.");
    }

    private void LogRuntimeCommitRejected(GroupException exception)
    {
        _logger.LogWarning(
            exception,
            "Partitioned consumer commit rejected with {ErrorCode} because the consumer is not an active group member; continuing so the consumer can rejoin.",
            exception.ErrorCode);
    }

    private void LogStartingLaneForUnroutedBatch(TopicPartition partition)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        _logger.LogDebug(
            "Starting partition processor for {Topic}-{Partition} on its first batch; no rebalance callback or assignment sync started it.",
            partition.Topic,
            partition.Partition);
    }

    private void LogPartitionProcessorFailureIgnored(
        TopicPartition partition,
        int restartAttempt,
        TimeSpan restartDelay,
        Exception exception)
    {
        _logger.LogWarning(
            exception,
            "Partition processor for {Topic}-{Partition} failed under Ignore; restarting after {RestartDelayMs}ms (attempt {RestartAttempt}).",
            partition.Topic,
            partition.Partition,
            restartDelay.TotalMilliseconds,
            restartAttempt);
    }
}

internal sealed class PartitionLane<TKey, TValue> : IOutstandingRecordSource
{
    private readonly Channel<ConsumeResult<TKey, TValue>> _channel;
    private readonly Func<PartitionLane<TKey, TValue>, CancellationToken, ValueTask> _commitProcessed;
    private readonly Action<PartitionLane<TKey, TValue>> _capacityAvailable;
    private readonly Action<PartitionLane<TKey, TValue>, Exception> _failed;
    private readonly CancellationTokenSource _stopping = new();
    // Signaled when StopAsync begins, before any drain wait, so handlers can leave early.
    // A key-ordered dispatcher also signals it when a handler fails, before waiting for the others.
    private readonly CancellationTokenSource _stopRequested = new();
    // The first CancelAsync of _stopRequested; only that task tracks its callbacks.
    private Task? _stopRequest;
    // Set when StopAsync begins. Only a stop makes a handler's cancellation a clean exit.
    private const int Draining = 1;
    private const int Cancelling = 2;
    private int _stopState;
    private readonly PartitionProcessorContext<TKey, TValue> _context;
    private readonly int _capacity;
    private readonly PartitionedProcessingLimits? _limits;
    private readonly PartitionedBufferBudget? _budget;
    // The budget released when the processor reads a record, or null when the processor
    // releases records itself (key ordering holds read records until a handler takes them).
    private PartitionedBufferBudget? _readBudget;
    private Task? _processorTask;
    private int _bufferedCount;
    private int _completed;
    private readonly CompletedOffsetRanges _completedRanges = new();
    private long _lastEnqueuedOffset = -1;
    private long _lastCompletedOffset = -1;
    private long? _completedOffset;
    private long? _lastProcessedOffset;
    private int _lastCommittedLeaderEpoch = -1;
    private long _committedOffset = -1;
    // Completed-record counts: records the lane delivered below the frontier, all of them completed.
    // _enqueuedRecords is written only by the runtime loop; _completedRecords under _completedRanges.
    private long _enqueuedRecords;
    private long _completedRecords;
    // Manual completions in any order, including those above the frontier; under _completedRanges.
    private long _markedRecords;
    private long _committedRecords;
    private AutomaticPartitionProgress? _automaticProgress;
    private TopicPartitionOffset? _firstUndeliveredOffset;
    private readonly PartitionedProcessingMonitor? _monitor;
    private readonly OutstandingRecordTimeline? _timeline;
    private int _discardQueuedRecords;
    private AsyncAutoResetSignal? _dispatcherWake;
    private AsyncAutoResetSignal? _batchFlushWake;
    private AsyncHandlerSlotWaiter? _discardSlotWaiter;
    // Transactional commits only: the gate the processor reads through, the last record it read,
    // and the first record queued to the lane, where an aborted transaction rewinds it.
    private readonly TransactionReadGate? _readGate;
    private long _lastReadOffset = -1;
    private long _firstEnqueuedOffset = -1;

    public PartitionLane(
        TopicPartition topicPartition,
        int capacity,
        Func<PartitionLane<TKey, TValue>, CancellationToken, ValueTask> commitProcessed,
        Action<PartitionLane<TKey, TValue>> capacityAvailable,
        Action<PartitionLane<TKey, TValue>, Exception> failed,
        PartitionedProcessingLimits? limits = null,
        PartitionedProcessingMonitor? monitor = null,
        TransactionReadGate? readGate = null)
    {
        TopicPartition = topicPartition;
        _readGate = readGate;
        if (monitor is not null)
        {
            _monitor = monitor;
            _timeline = new OutstandingRecordTimeline();
            monitor.Register(this);
        }

        _capacity = capacity;
        _limits = limits;
        _budget = limits?.Buffer;
        _readBudget = _budget;
        _commitProcessed = commitProcessed;
        _capacityAvailable = capacityAvailable;
        _failed = failed;
        _context = new PartitionProcessorContext<TKey, TValue>(this);
        _channel = Channel.CreateBounded<ConsumeResult<TKey, TValue>>(new BoundedChannelOptions(capacity)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    }

    public TopicPartition TopicPartition
    {
        get;
    }

    public CancellationToken StoppingToken => _stopping.Token;

    public CancellationToken StopRequestedToken => _stopRequested.Token;

    /// <summary>
    /// Signals <see cref="StopRequestedToken"/> without stopping the lane. Every caller gets the
    /// same task, which completes when the token's callbacks have run, so <see cref="StopAsync"/>
    /// bounds them by its stop budget even when a dispatcher signalled the token first.
    /// </summary>
    public Task RequestStopAsync()
    {
        // A later CancelAsync returns an already completed task, so keep the first one.
        lock (_stopRequested)
        {
            return _stopRequest ??= _stopRequested.CancelAsync();
        }
    }

    public bool IsCompleted => Volatile.Read(ref _completed) != 0;

    public IAsyncEnumerable<ConsumeResult<TKey, TValue>> Messages => ReadMessagesAsync(_stopping.Token);

    public long? LastProcessedOffset
    {
        get
        {
            AutomaticPartitionProgress? automaticProgress = Volatile.Read(ref _automaticProgress);
            if (automaticProgress is not null)
            {
                return automaticProgress.LastProcessedOffset;
            }

            lock (_completedRanges)
            {
                return _lastProcessedOffset;
            }
        }
    }

    /// <summary>
    /// The first record queued to this lane that its processor never received, or null when
    /// the processor received every queued record. Read only after the processor task completes.
    /// </summary>
    public TopicPartitionOffset? FirstUndeliveredOffset => _firstUndeliveredOffset;

    internal void RecordUndelivered(in ConsumeResult<TKey, TValue> record)
    {
        if (!record.IsPartitionEof)
        {
            _firstUndeliveredOffset ??= new TopicPartitionOffset(
                TopicPartition.Topic, TopicPartition.Partition, record.Offset, record.LeaderEpoch ?? -1);
        }
    }

    internal bool IsCancelling => Volatile.Read(ref _stopState) == Cancelling;

    internal bool ShouldFlushBatches => Volatile.Read(ref _stopState) == Draining || _readGate is { IsOpen: false };

    internal void WakeDispatcher()
    {
        // Signal resumes the dispatcher inline. A synchronous handler must never block
        // the caller before it starts the drain or transaction barrier timeout.
        if (Volatile.Read(ref _batchFlushWake) is { } signal)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((AsyncAutoResetSignal)state!).Signal(), signal);
        }
    }

    internal KeyOrderedReplay? Replay
    {
        get; set;
    }

    /// <summary>
    /// The record a backpressured route has enumerated for this lane but not yet queued, or null.
    /// Only the runtime loop reads or writes it. It stays set when the route abandons the record
    /// because the lane completed, so a failure handled later still rewinds to it.
    /// </summary>
    public TopicPartitionOffset? HeldRecordOffset
    {
        get; set;
    }

    public bool IsFull => Volatile.Read(ref _bufferedCount) >= _capacity;

    // The dispatcher has finished all handlers and is discarding the remaining queue.
    internal void DiscardUndispatchedReads(long previousOffset)
    {
        if (_readGate is not null)
        {
            Volatile.Write(ref _lastReadOffset, previousOffset);
        }
    }

    /// <summary>
    /// True once a seek stops this lane: its processor receives no further queued records.
    /// </summary>
    public bool IsDiscardingQueuedRecords => Volatile.Read(ref _discardQueuedRecords) != 0;

    /// <summary>
    /// Stops delivering queued records before the lane stops for a seek. Records the processor
    /// already received finish under the stop policy; the rest are released unprocessed.
    /// </summary>
    public void DiscardQueuedRecords()
    {
        // Full fence: a key-ordered dispatcher registers its wake signal and then reads this flag
        // before it waits, so either it sees the flag or this call sees and wakes its signal.
        Interlocked.Exchange(ref _discardQueuedRecords, 1);
        Volatile.Read(ref _dispatcherWake)?.Signal();
        Volatile.Read(ref _discardSlotWaiter)?.Interrupt();
    }

    /// <summary>
    /// Interrupts <paramref name="waiter"/> when a seek marks this lane to discard its queued
    /// records, so a partition-ordered loop waiting for another lane's handler slot stops waiting.
    /// </summary>
    public void InterruptOnDiscard(AsyncHandlerSlotWaiter waiter)
    {
        // Full fence on both sides: either DiscardQueuedRecords sees the waiter or this sees the flag.
        Interlocked.Exchange(ref _discardSlotWaiter, waiter);
        if (Volatile.Read(ref _discardQueuedRecords) != 0)
        {
            waiter.Interrupt();
        }
    }

    /// <summary>
    /// Registers <paramref name="signal"/> for seeks,
    /// so a dispatcher can react even without a pending channel read.
    /// </summary>
    public void RegisterDispatcher(AsyncAutoResetSignal signal)
    {
        Interlocked.Exchange(ref _dispatcherWake, signal);
    }

    public void RegisterBatchFlushWake(AsyncAutoResetSignal signal)
    {
        Interlocked.Exchange(ref _batchFlushWake, signal);
    }

    public bool HasCapacity => Volatile.Read(ref _bufferedCount) < _capacity;

    public HandlerSlotLimiter? HandlerSlots => _limits?.Handlers;

    /// <summary>Called by the processor before it reads its first record.</summary>
    public PartitionedBufferBudget? DeferBufferRelease()
    {
        _readBudget = null;
        return _budget;
    }

    public void Start(PartitionProcessor<TKey, TValue> processor)
    {
        _processorTask = Task.Run(async () =>
        {
            try
            {
                await processor(_context, _stopping.Token).ConfigureAwait(false);
                // A seek publishes the discard flag before it stops the lane, and a key-ordered
                // dispatcher returns as soon as it sees the flag. That exit is part of the stop.
                if (Volatile.Read(ref _completed) == 0 && Volatile.Read(ref _discardQueuedRecords) == 0)
                {
                    _failed(
                        this,
                        new InvalidOperationException(
                            $"Partition processor for {TopicPartition.Topic}:{TopicPartition.Partition} completed before the partition stopped."));
                }
            }
            // StopAsync sets the flag before it signals either stop token.
            catch (OperationCanceledException) when (Volatile.Read(ref _stopState) != 0)
            {
            }
            catch (Exception ex)
            {
                _failed(this, ex);
                throw;
            }
            finally
            {
                // A timed-out handler still owns its active records until it actually exits.
                // StopAsync must not release these buffers while user code is running.
                CompleteWriter();
                int abandonedCount = 0;
                while (_channel.Reader.TryRead(out ConsumeResult<TKey, TValue> abandoned))
                {
                    abandonedCount++;
                    RecordUndelivered(in abandoned);

                    abandoned.ReleaseStorage();
                }

                _budget?.Release(abandonedCount);
                lock (_completedRanges)
                {
                    _completedRanges.Retire();
                }

                _monitor?.Unregister(this);
            }
        });
    }

    /// <summary>
    /// Records the arrival of a routed batch. Called by the runtime loop once per batch before the
    /// batch's first record is queued.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void RecordArrival()
    {
        if (_timeline is { } timeline)
        {
            RecordArrival(timeline);
        }
    }

    private void RecordArrival(OutstandingRecordTimeline timeline)
    {
        if (timeline.IsFull)
        {
            timeline.Prune(GetNextUnprocessedOffset(), _lastEnqueuedOffset);
        }

        timeline.Append(_lastEnqueuedOffset, DateTime.UtcNow.Ticks);
    }

    public bool TryGetOldestOutstandingUtcTicks(out long utcTicks)
    {
        utcTicks = 0;
        OutstandingRecordTimeline? timeline = _timeline;
        if (timeline is null)
        {
            return false;
        }

        // Read progress before the enqueue position: a record counted complete is never
        // reported, and a record queued after the progress read is newer than its predecessors.
        long nextUnprocessed = GetNextUnprocessedOffset();
        long lastEnqueued = Volatile.Read(ref _lastEnqueuedOffset);
        return lastEnqueued >= 0
            && nextUnprocessed <= lastEnqueued
            && timeline.TryGetArrivalUtcTicks(nextUnprocessed, out utcTicks);
    }

    /// <summary>The first offset not yet marked processed, or -1 when no record completed.</summary>
    private long GetNextUnprocessedOffset()
    {
        AutomaticPartitionProgress? automaticProgress = Volatile.Read(ref _automaticProgress);
        if (automaticProgress is not null)
        {
            return automaticProgress.CompletedOffset;
        }

        lock (_completedRanges)
        {
            return _completedOffset ?? -1;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool TryEnqueue(in ConsumeResult<TKey, TValue> result, OffsetCompletionBatch? completionBatch)
    {
        if (Volatile.Read(ref _completed) != 0)
        {
            return false;
        }

        // A full lane is rejected before reserving, so a reservation never fails only because
        // this queue is full and never wakes the route for capacity it cannot use.
        PartitionedBufferBudget? budget = _budget;
        if (budget is not null && (IsFull || !budget.TryReserve()))
        {
            return false;
        }

        result.RetainStorage();
        // An automatic processor may start while the writer still owns its first
        // manual batch. Stop filling that reservation once progress changes hands.
        if (completionBatch is not null && Volatile.Read(ref _automaticProgress) is not null)
        {
            completionBatch = null;
        }

        bool isEof = result.IsPartitionEof;
        int index = isEof || completionBatch is null ? 0 : completionBatch.PrepareRecord(_lastEnqueuedOffset, _enqueuedRecords + 1);
        ConsumeResult<TKey, TValue> queued = result with
        {
            ProcessingIndex = index,
            ProcessingBatch = completionBatch
        };
        long previousEnqueuedOffset = _lastEnqueuedOffset;
        if (!isEof)
        {
            // Publish before the write: the processor can receive the record before TryWrite returns,
            // and the monitor must already report it. Monitor reads race this write; the volatile
            // store keeps it atomic on 32-bit runtimes.
            Volatile.Write(ref _lastEnqueuedOffset, result.Offset);
        }

        if (!_channel.Writer.TryWrite(queued))
        {
            Volatile.Write(ref _lastEnqueuedOffset, previousEnqueuedOffset);
            result.ReleaseStorage();
            budget?.Release();
            return false;
        }

        if (!isEof)
        {
            completionBatch?.PublishRecord();
            if (_enqueuedRecords++ == 0)
            {
                _firstEnqueuedOffset = result.Offset;
            }
        }

        Interlocked.Increment(ref _bufferedCount);
        return true;
    }

    public OffsetCompletionBatch? CreateCompletionBatch(int capacity)
    {
        if (Volatile.Read(ref _automaticProgress) is not null)
        {
            return null;
        }

        lock (_completedRanges)
        {
            if (_automaticProgress is not null)
            {
                return null;
            }

            var batch = new OffsetCompletionBatch(capacity, _completedRanges);
            _completedRanges.AddReservation(batch);
            return batch;
        }
    }

    public void EndBatch(OffsetCompletionBatch? batch, int published)
    {
        if (batch is null)
        {
            return;
        }

        lock (_completedRanges)
        {
            batch.Finish(published);
        }
    }

    public ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken)
    {
        return _channel.Writer.WaitToWriteAsync(cancellationToken);
    }

    public ValueTask<bool> WaitToReadMessageAsync(CancellationToken cancellationToken)
    {
        if (_readGate is { IsOpen: false } gate)
        {
            return WaitToReadAfterGateAsync(gate, cancellationToken);
        }

        return _channel.Reader.WaitToReadAsync(cancellationToken);
    }

    // Once per lane per transaction commit, while the gate is closed.
    private async ValueTask<bool> WaitToReadAfterGateAsync(TransactionReadGate gate, CancellationToken cancellationToken)
    {
        await gate.WaitOpenAsync(cancellationToken).ConfigureAwait(false);
        return await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public bool HasQueuedMessage => _channel.Reader.TryPeek(out _);

    public bool TryReadMessage(out ConsumeResult<TKey, TValue> message)
    {
        TransactionReadGate? gate = _readGate;
        if (gate is null)
        {
            return TryReadQueuedMessage(out message);
        }

        if (!gate.TryEnter())
        {
            message = default!;
            return false;
        }

        try
        {
            if (!TryReadQueuedMessage(out message))
            {
                return false;
            }

            if (!message.IsPartitionEof)
            {
                Volatile.Write(ref _lastReadOffset, message.Offset);
            }

            return true;
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// True when the processor read a record it has not completed. Transactional commits only.
    /// </summary>
    public bool HasUncompletedReads
    {
        get
        {
            long lastRead = Volatile.Read(ref _lastReadOffset);
            return lastRead >= 0 && GetNextUnprocessedOffset() <= lastRead;
        }
    }

    /// <summary>
    /// True when the processor read a record no commit of this lane covers. Transactional commits only.
    /// </summary>
    public bool HasUncommittedReads
    {
        get
        {
            long lastRead = Volatile.Read(ref _lastReadOffset);
            return lastRead >= 0 && Volatile.Read(ref _committedOffset) <= lastRead;
        }
    }

    /// <summary>
    /// Where a restarted lane resumes after an aborted transaction: this lane's committed offset,
    /// else its first queued record, else the record a backpressured route holds, or null when the
    /// lane queued nothing. Read only after the processor stops.
    /// </summary>
    public TopicPartitionOffset? GetRewindOffset()
    {
        long committed = Volatile.Read(ref _committedOffset);
        long offset = committed >= 0 ? committed : _firstEnqueuedOffset;
        if (offset >= 0)
        {
            return new TopicPartitionOffset(TopicPartition.Topic, TopicPartition.Partition, offset);
        }

        return HeldRecordOffset;
    }

    private bool TryReadQueuedMessage(out ConsumeResult<TKey, TValue> message)
    {
        if (!_channel.Reader.TryRead(out message))
        {
            return false;
        }

        if (Volatile.Read(ref _discardQueuedRecords) != 0)
        {
            // The processor is the channel's only reader, so it releases what the seek discards.
            // Discarded records never reach the processor, so they leave the consumer-wide
            // buffer here even when the processor defers its releases.
            int discardedCount = 1;
            message.ReleaseStorage();
            while (_channel.Reader.TryRead(out ConsumeResult<TKey, TValue> discarded))
            {
                discarded.ReleaseStorage();
                discardedCount++;
            }

            _budget?.Release(discardedCount);
            message = default!;
            return false;
        }

        _readBudget?.Release();
        int bufferedCount = Interlocked.Decrement(ref _bufferedCount);
        if (bufferedCount == _capacity - 1)
        {
            _capacityAvailable(this);
        }

        return true;
    }

    public void MarkProcessed(ConsumeResult<TKey, TValue> message)
    {
        OffsetCompletionBatch? completionBatch = message.ProcessingBatch;
        if (completionBatch is null)
        {
            throw new InvalidOperationException("Cannot mark a message that was not delivered through manual partition completion tracking as processed.");
        }

        if (!ReferenceEquals(completionBatch.LaneIdentity, _completedRanges))
        {
            throw new InvalidOperationException("Cannot mark a message from another partition or processing epoch as processed.");
        }

        if (message.IsPartitionEof)
        {
            return;
        }

        lock (_completedRanges)
        {
            if (_completedRanges.IsRetired)
            {
                return;
            }

            if (!_lastProcessedOffset.HasValue || message.Offset > _lastProcessedOffset.Value)
            {
                _lastProcessedOffset = message.Offset;
            }

            // Duplicate completions and records retained after lane retirement are benign;
            // their storage may already be returned, unlike a foreign lane identity above.
            if (message.Offset <= _lastCompletedOffset || completionBatch.Nodes is null)
            {
                return;
            }

            CompletedOffsetNode node = completionBatch.GetCompletionNode(message.ProcessingIndex);
            if (node.Height != -1)
            {
                return;
            }

            _markedRecords++;
            if (_completedRanges.Complete(completionBatch, node, message.Offset,
                    message.LeaderEpoch ?? -1, _lastCompletedOffset, out long completed, out int epoch, out long completedRecords))
            {
                _lastCompletedOffset = completed;
                _completedOffset = completed + 1;
                _lastCommittedLeaderEpoch = epoch;
                _completedRecords = completedRecords;
            }
        }
    }

    /// <summary>
    /// Returns the commit offset when it is ahead of the last offset this lane committed.
    /// </summary>
    public TopicPartitionOffset? GetUncommittedOffset()
    {
        return GetUncommittedOffset(out _);
    }

    /// <summary>
    /// Returns the commit offset when it is ahead of the last offset this lane committed, with the
    /// number of completed records the frontier covers since the start of this lane.
    /// </summary>
    public TopicPartitionOffset? GetUncommittedOffset(out long completedRecords)
    {
        TopicPartitionOffset? offset = GetCommitOffset(out completedRecords);
        return offset is { } value && value.Offset > Volatile.Read(ref _committedOffset)
            ? offset
            : null;
    }

    /// <summary>
    /// Completed records the last successful commit of this lane covered.
    /// </summary>
    public long CommittedRecords => Volatile.Read(ref _committedRecords);

    /// <summary>
    /// Completed records that no successful commit of this lane covered, including completions
    /// above the frontier. Read only after the processor task completes.
    /// </summary>
    public long UncommittedRecords
    {
        get
        {
            long completedRecords;
            AutomaticPartitionProgress? automaticProgress = Volatile.Read(ref _automaticProgress);
            if (automaticProgress is not null)
            {
                // In-order handlers complete exactly the records below the frontier.
                automaticProgress.GetCommitOffset(out completedRecords);
                completedRecords = Math.Max(completedRecords, automaticProgress.CompletedRecordTotal);
            }
            else
            {
                lock (_completedRanges)
                {
                    completedRecords = _markedRecords;
                }
            }

            return Math.Max(0, completedRecords - CommittedRecords);
        }
    }

    /// <summary>
    /// Adds a failed predecessor lane's uncommitted completed records to this lane's first commit:
    /// the restarted lane's commit covers them. Call before the lane starts.
    /// </summary>
    public void InheritUncommittedRecords(long records)
    {
        _committedRecords = -records;
    }

    /// <summary>
    /// Records a successful commit. Commits may finish out of order, so only advance. The offset and
    /// the record count both grow with the frontier, so advancing each to its maximum keeps them paired.
    /// </summary>
    public void MarkCommitted(long offset, long completedRecords)
    {
        AdvanceTo(ref _committedOffset, offset);
        AdvanceTo(ref _committedRecords, completedRecords);
    }

    private static void AdvanceTo(ref long location, long value)
    {
        long current = Volatile.Read(ref location);
        while (value > current)
        {
            long observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    public TopicPartitionOffset? GetCommitOffset()
    {
        return GetCommitOffset(out _);
    }

    /// <summary>
    /// Returns the commit offset and the number of completed records it covers since the start of
    /// this lane. Offset gaps and partition EOF markers are not records, so they add nothing.
    /// </summary>
    public TopicPartitionOffset? GetCommitOffset(out long completedRecords)
    {
        AutomaticPartitionProgress? automaticProgress = Volatile.Read(ref _automaticProgress);
        if (automaticProgress is not null)
        {
            return automaticProgress.GetCommitOffset(out completedRecords);
        }

        lock (_completedRanges)
        {
            completedRecords = _completedRecords;
            return _completedOffset.HasValue
                ? new TopicPartitionOffset(
                    TopicPartition.Topic,
                    TopicPartition.Partition,
                    _completedOffset.Value,
                    _lastCommittedLeaderEpoch)
                : null;
        }
    }

    internal AutomaticPartitionProgress? AutomaticProgress => Volatile.Read(ref _automaticProgress);

    internal AutomaticPartitionProgress EnableAutomaticCompletion()
    {
        var progress = new AutomaticPartitionProgress(TopicPartition, _readGate);
        lock (_completedRanges)
        {
            // Startup may race the first queued batch. Abandon its manual reservations;
            // a publishing batch keeps its arrays until EndBatch, and future batches
            // need no completion storage because the coordinator owns progress.
            _completedRanges.Retire();
            Volatile.Write(ref _automaticProgress, progress);
        }

        return progress;
    }

    public ValueTask CommitProcessedAsync(CancellationToken cancellationToken)
    {
        return _commitProcessed(this, cancellationToken);
    }

    public async ValueTask<Exception?> StopAsync(
        PartitionStopPolicy stopPolicy,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        // Publish the policy before completing the channel can wake a timed batch.
        if (stopPolicy == PartitionStopPolicy.Cancel)
        {
            Volatile.Write(ref _stopState, Cancelling);
        }
        else
        {
            Interlocked.CompareExchange(ref _stopState, Draining, 0);
        }

        CompleteWriter();
        if (stopPolicy == PartitionStopPolicy.Drain)
        {
            WakeDispatcher();
        }

        // Callback completion and processor completion share one stop budget.
        // CancelAsync signals the token synchronously but runs callbacks asynchronously.
        var stopping = Task.WhenAll(_processorTask ?? Task.CompletedTask, RequestStopAsync());
        if (stopPolicy == PartitionStopPolicy.Cancel)
        {
            stopping = Task.WhenAll(stopping, _stopping.CancelAsync());
        }

        try
        {
            await stopping.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

            return null;
        }
        catch (Exception exception) when (exception is TimeoutException
            || exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // The budget is exhausted. Signal cancellation without waiting for user
            // callbacks, and observe both operations when their owners eventually exit.
            TaskFaultObserver.ObserveFault(stopping);
            TaskFaultObserver.ObserveFault(_stopping.CancelAsync());

            return new TimeoutException(
                $"Partition processor for {TopicPartition.Topic}:{TopicPartition.Partition} did not stop within {timeout}.");
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
        finally
        {
            // A stopped lane no longer owns its partition, even when its processor outlives the stop.
            _monitor?.Unregister(this);
        }
    }

    private async IAsyncEnumerable<ConsumeResult<TKey, TValue>> ReadMessagesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await WaitToReadMessageAsync(cancellationToken).ConfigureAwait(false))
        {
            while (TryReadMessage(out ConsumeResult<TKey, TValue> item))
            {
                try
                {
                    yield return item;
                }
                finally
                {
                    item.ReleaseStorage();
                }
            }
        }
    }

    private void CompleteWriter()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            _channel.Writer.TryComplete();
        }
    }
}

internal enum RuntimeCommandKind
{
    Resume,
    Commit,
    StopFailed,
    RestartLane,
    AssignPartitions,
    StopPartitions,
    ResumeBudgetPaused,
    Seek
}

internal readonly record struct RuntimeCommand<TKey, TValue>(
    RuntimeCommandKind Kind,
    PartitionLane<TKey, TValue>? Lane,
    TopicPartition[]? Partitions,
    TopicPartition Partition,
    PartitionStopReason StopReason,
    TaskCompletionSource? Completion,
    Exception? Exception,
    CancellationToken CancellationToken,
    TopicPartitionOffset SeekOffset = default)
{
    public static RuntimeCommand<TKey, TValue> Resume(PartitionLane<TKey, TValue> lane)
    {
        return new(RuntimeCommandKind.Resume, lane, null, default, default, null, null, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> Commit(
        PartitionLane<TKey, TValue> lane,
        TaskCompletionSource completion,
        CancellationToken cancellationToken)
    {
        return new(RuntimeCommandKind.Commit, lane, null, default, default, completion, null, cancellationToken);
    }

    public static RuntimeCommand<TKey, TValue> StopFailed(
        PartitionLane<TKey, TValue> lane,
        Exception exception)
    {
        return new(RuntimeCommandKind.StopFailed, lane, null, default, default, null, exception, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> RestartLane(TopicPartition partition)
    {
        return new(RuntimeCommandKind.RestartLane, null, null, partition, default, null, null, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> ResumeBudgetPaused()
    {
        return new(RuntimeCommandKind.ResumeBudgetPaused, null, null, default, default, null, null, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> AssignPartitions(TopicPartition[] partitions)
    {
        return new(RuntimeCommandKind.AssignPartitions, null, partitions, default, default, null, null, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> StopPartitions(
        TopicPartition[] partitions,
        PartitionStopReason stopReason,
        TaskCompletionSource? completion)
    {
        return new(RuntimeCommandKind.StopPartitions, null, partitions, default, stopReason, completion, null, CancellationToken.None);
    }

    public static RuntimeCommand<TKey, TValue> Seek(
        TopicPartitionOffset offset,
        TaskCompletionSource completion,
        CancellationToken cancellationToken)
    {
        return new(RuntimeCommandKind.Seek, null, null, default, default, completion, null, cancellationToken, offset);
    }
}
