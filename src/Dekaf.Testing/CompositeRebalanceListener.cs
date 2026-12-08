using Dekaf.Consumer;

namespace Dekaf.Testing;

/// <summary>
/// Runs several listeners in order. As in <c>KafkaConsumer</c>, an exception other than
/// cancellation does not prevent later listeners from running, and repeating a notification that
/// cancellation interrupted resumes at the interrupted listener.
/// </summary>
internal sealed class CompositeRebalanceListener(IReadOnlyList<IRebalanceListener> listeners) : IRebalanceListener
{
    // The notification that started last. A callback that closes or unsubscribes starts another
    // one, so the notification it interrupts is replaced here and can no longer be resumed.
    private Notification? _latest;

    public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(nameof(OnPartitionsAssignedAsync), partitions, static (listener, values, token) =>
            listener.OnPartitionsAssignedAsync(values, token), cancellationToken);
    }

    public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(nameof(OnPartitionsRevokedAsync), partitions, static (listener, values, token) =>
            listener.OnPartitionsRevokedAsync(values, token), cancellationToken);
    }

    public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return InvokeAsync(nameof(OnPartitionsLostAsync), partitions, static (listener, values, token) =>
            listener.OnPartitionsLostAsync(values, token), cancellationToken);
    }

    /// <summary>
    /// Makes the next notification start at the first listener, because it does not repeat the
    /// interrupted one even if it names the same partitions.
    /// </summary>
    public void ForgetInterruptedNotification()
    {
        Volatile.Write(ref _latest, null);
    }

    private async ValueTask InvokeAsync(
        string callbackName,
        IEnumerable<TopicPartition> partitions,
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        CancellationToken cancellationToken)
    {
        Notification? notification = Volatile.Read(ref _latest);
        if (notification is not { Interrupted: true } ||
            notification.CallbackName != callbackName ||
            !notification.Partitions.SetEquals(partitions))
        {
            notification = new Notification(callbackName, [.. partitions]);
            Volatile.Write(ref _latest, notification);
        }

        notification.Interrupted = false;
        while (notification.ListenersCompleted < listeners.Count)
        {
            try
            {
                await callback(listeners[notification.ListenersCompleted], partitions, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                notification.Interrupted = true;
                throw;
            }
            catch (Exception)
            {
                // KafkaConsumer logs the failure and continues with the next listener.
            }

            notification.ListenersCompleted++;
        }
    }

    private sealed class Notification(string callbackName, HashSet<TopicPartition> partitions)
    {
        public string CallbackName
        {
            get;
        } = callbackName;

        public HashSet<TopicPartition> Partitions
        {
            get;
        } = partitions;

        public int ListenersCompleted;

        public bool Interrupted;
    }
}
