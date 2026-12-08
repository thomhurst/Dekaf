using Dekaf.Consumer;

namespace Dekaf.Testing;

/// <summary>
/// Runs several listeners in order. As in <c>KafkaConsumer</c>, an exception other than
/// cancellation does not prevent later listeners from running.
/// </summary>
internal sealed class CompositeRebalanceListener(IReadOnlyList<IRebalanceListener> listeners) : IRebalanceListener
{
    public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(partitions, static (listener, values, token) =>
            listener.OnPartitionsAssignedAsync(values, token), cancellationToken);
    }

    public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(partitions, static (listener, values, token) =>
            listener.OnPartitionsRevokedAsync(values, token), cancellationToken);
    }

    public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(partitions, static (listener, values, token) =>
            listener.OnPartitionsLostAsync(values, token), cancellationToken);
    }

    private async ValueTask InvokeAsync(
        IEnumerable<TopicPartition> partitions,
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        CancellationToken cancellationToken)
    {
        foreach (IRebalanceListener listener in listeners)
        {
            try
            {
                await callback(listener, partitions, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // KafkaConsumer logs the failure and continues with the next listener.
            }
        }
    }
}
