using Dekaf.Consumer;

namespace Dekaf.Testing;

/// <summary>
/// Runs one or more listeners in order. As in <c>KafkaConsumer</c>, an exception other than
/// cancellation does not prevent later listeners from running, and repeating a notification that
/// cancellation interrupted resumes at the interrupted listener. Each listener is told about a
/// revocation or loss only for partitions whose assignment it was told about.
/// </summary>
internal sealed class CompositeRebalanceListener : IRebalanceListener
{
    private readonly IReadOnlyList<IRebalanceListener> _listeners;

    // Guards the fields below: a callback can start work that leaves the group concurrently.
    private readonly Lock _gate = new();

    // Per listener, the partitions it was told it owns; true once its assigned callback completed.
    private readonly Dictionary<TopicPartition, bool>[] _assignments;

    // The assignment being delivered. A callback that closes or unsubscribes removes the
    // partitions it revokes, so later listeners are not told about them.
    private HashSet<TopicPartition>? _assigning;

    public CompositeRebalanceListener(IReadOnlyList<IRebalanceListener> listeners)
    {
        _listeners = listeners;
        _assignments = new Dictionary<TopicPartition, bool>[listeners.Count];
        for (int index = 0; index < _assignments.Length; index++)
        {
            _assignments[index] = [];
        }
    }

    public async ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        TopicPartition[] assigned = [.. partitions];
        var assigning = new HashSet<TopicPartition>(assigned);
        lock (_gate)
        {
            _assigning = assigning;
        }

        for (int index = 0; index < _listeners.Count; index++)
        {
            Dictionary<TopicPartition, bool> assignment = _assignments[index];
            var pending = new List<TopicPartition>(assigned.Length);
            lock (_gate)
            {
                foreach (TopicPartition partition in assigned)
                {
                    if (assigning.Contains(partition) && !assignment.GetValueOrDefault(partition))
                    {
                        assignment[partition] = false;
                        pending.Add(partition);
                    }
                }
            }

            await InvokeAsync(
                static (listener, values, token) => listener.OnPartitionsAssignedAsync(values, token),
                _listeners[index], pending, cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                foreach (TopicPartition partition in pending)
                {
                    // Absent when the callback itself left the group.
                    if (assignment.ContainsKey(partition))
                    {
                        assignment[partition] = true;
                    }
                }
            }
        }
    }

    public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return RemoveAsync(
            static (listener, values, token) => listener.OnPartitionsRevokedAsync(values, token),
            partitions, cancellationToken);
    }

    public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        return RemoveAsync(
            static (listener, values, token) => listener.OnPartitionsLostAsync(values, token),
            partitions, cancellationToken);
    }

    /// <summary>
    /// Reports a revocation or loss because the consumer is leaving its group. No retry follows, so
    /// as in <c>KafkaConsumer</c>, only a cancelled token stops it: a listener's own cancellation
    /// does not prevent later listeners from running.
    /// </summary>
    public ValueTask OnLeavingAsync(IEnumerable<TopicPartition> partitions, bool lost, CancellationToken cancellationToken)
    {
        return lost
            ? RemoveAsync(
                static (listener, values, token) => listener.OnPartitionsLostAsync(values, token),
                partitions, cancellationToken, leaving: true)
            : RemoveAsync(
                static (listener, values, token) => listener.OnPartitionsRevokedAsync(values, token),
                partitions, cancellationToken, leaving: true);
    }

    /// <summary>
    /// Whether any listener was told that the partition is assigned, even if its callback was
    /// interrupted, and has not been told since that the partition was revoked or lost.
    /// </summary>
    public bool IsKnownToAnyListener(TopicPartition partition)
    {
        lock (_gate)
        {
            foreach (Dictionary<TopicPartition, bool> assignment in _assignments)
            {
                if (assignment.ContainsKey(partition))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Makes the next assignment of the partition reach every listener, because it is a new
    /// assignment and does not repeat an interrupted one.
    /// </summary>
    public void Forget(TopicPartition partition)
    {
        lock (_gate)
        {
            foreach (Dictionary<TopicPartition, bool> assignment in _assignments)
            {
                assignment.Remove(partition);
            }
        }
    }

    private async ValueTask RemoveAsync(
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken,
        bool leaving = false)
    {
        TopicPartition[] removed = [.. partitions];
        lock (_gate)
        {
            _assigning?.ExceptWith(removed);
        }

        for (int index = 0; index < _listeners.Count; index++)
        {
            Dictionary<TopicPartition, bool> assignment = _assignments[index];
            var pending = new List<TopicPartition>(removed.Length);
            var completed = new List<bool>(removed.Length);
            lock (_gate)
            {
                foreach (TopicPartition partition in removed)
                {
                    if (assignment.Remove(partition, out bool assignedCompleted))
                    {
                        pending.Add(partition);
                        completed.Add(assignedCompleted);
                    }
                }
            }

            try
            {
                await InvokeAsync(callback, _listeners[index], pending, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leaving && !cancellationToken.IsCancellationRequested)
            {
                // The listener's own cancellation; continue with the next listener.
            }
            catch (OperationCanceledException)
            {
                // The retry repeats the callback for this listener.
                lock (_gate)
                {
                    for (int item = 0; item < pending.Count; item++)
                    {
                        assignment.TryAdd(pending[item], completed[item]);
                    }
                }

                throw;
            }
        }
    }

    private static async ValueTask InvokeAsync(
        Func<IRebalanceListener, IEnumerable<TopicPartition>, CancellationToken, ValueTask> callback,
        IRebalanceListener listener,
        List<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        if (partitions.Count == 0)
        {
            return;
        }

        try
        {
            await callback(listener, partitions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // KafkaConsumer logs the failure and continues with the next listener.
        }
    }
}
