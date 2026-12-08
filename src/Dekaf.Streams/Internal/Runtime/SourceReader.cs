using Dekaf.Consumer;

namespace Dekaf.Streams.Internal.Runtime;

/// <summary>
/// Reads the source topics of a stream thread. The thread does not wait for a read to end, so one can still
/// run while the thread commits or reconciles. A consumer is not safe for concurrent use: a read that takes
/// fetched records while the assignment changes can touch records that the change has released. So a pending
/// read is ended before each change. Records it fetched but did not hand out stay in the consumer, and the next
/// read returns those of the partitions that are still assigned.
/// </summary>
internal sealed class SourceReader(IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> consumer) : IAsyncDisposable
{
    private CancellationTokenSource? _stop;
    private IAsyncEnumerator<ConsumeRawBatch>? _batches;
    private Task<bool>? _pending;

    /// <summary>The batch of the last read that returned true, valid until the next read.</summary>
    public ConsumeRawBatch Current => _batches!.Current;

    /// <summary>Returns the pending read, or starts one. A completed read stays pending until <see cref="Take"/>.</summary>
    public Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (_pending is not null)
        {
            return _pending;
        }

        if (_batches is null)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _batches = consumer.ConsumeRawBatchAsync(_stop.Token).GetAsyncEnumerator(CancellationToken.None);
        }

        // A fetched batch usually is ready, which completes synchronously with a cached task.
        return _pending = _batches.MoveNextAsync().AsTask();
    }

    /// <summary>Hands a completed read over to the caller, so that the next <see cref="ReadAsync"/> starts another.</summary>
    public void Take()
    {
        _pending = null;
    }

    public async ValueTask AssignAsync(List<TopicPartitionOffset> partitions)
    {
        await StopReadAsync().ConfigureAwait(false);
        consumer.Partitions.IncrementalAssign(partitions);
    }

    public async ValueTask UnassignAsync(List<TopicPartition> partitions)
    {
        await StopReadAsync().ConfigureAwait(false);
        consumer.Partitions.IncrementalUnassign(partitions);
    }

    /// <summary>
    /// Ends the pending read. Without one the consumer does nothing, and a batch that the thread is still
    /// processing stays valid if its partition stays assigned.
    /// </summary>
    private ValueTask StopReadAsync()
    {
        return _pending is null ? default : DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_batches is not { } batches)
        {
            return;
        }

        Task<bool>? pending = _pending;
        using CancellationTokenSource stop = _stop!;
        _pending = null;
        _batches = null;
        _stop = null;
        stop.Cancel();
        try
        {
            if (pending is not null)
            {
                await pending.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await batches.DisposeAsync().ConfigureAwait(false);
        }
    }
}
