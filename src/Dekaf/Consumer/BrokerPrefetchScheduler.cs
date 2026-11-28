namespace Dekaf.Consumer;

internal sealed class BrokerPrefetchScheduler
{
    private readonly Dictionary<(int BrokerId, int ConnectionIndex), Task> _inFlight = [];
    private readonly List<KeyValuePair<(int BrokerId, int ConnectionIndex), Task>> _completed = [];
    // Populated only while the scheduler has remained single-task since becoming non-empty.
    private Task? _singleInFlightTask;

    public int InFlightCount => _inFlight.Count;

    public bool HasInFlight => _inFlight.Count > 0;

    public bool TryStart(
        (int BrokerId, int ConnectionIndex) key,
        Func<Task> taskFactory)
    {
        if (_inFlight.ContainsKey(key))
        {
            return false;
        }

        Task task = taskFactory();
        _inFlight.Add(key, task);
        _singleInFlightTask = _inFlight.Count == 1 ? task : null;
        return true;
    }

    public async ValueTask<int> DrainCompletedAsync()
    {
        foreach (KeyValuePair<(int BrokerId, int ConnectionIndex), Task> entry in _inFlight)
        {
            if (entry.Value.IsCompleted)
            {
                _completed.Add(entry);
            }
        }

        try
        {
            for (int i = 0; i < _completed.Count; i++)
            {
                ((int BrokerId, int ConnectionIndex) key, Task? task) = _completed[i];
                if (_inFlight.Remove(key))
                {
                    await task.ConfigureAwait(false);
                }
            }

            return _completed.Count;
        }
        finally
        {
            _completed.Clear();
        }
    }

    public async ValueTask WaitForAnyAsync(CancellationToken cancellationToken)
    {
        if (_inFlight.Count == 0)
        {
            return;
        }

        if (_inFlight.Count == 1 && _singleInFlightTask is { } task)
        {
            if (!task.IsCompleted)
            {
                Task waitTask = task.WaitAsync(cancellationToken);
                await waitTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                if (waitTask.IsCanceled && cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            return;
        }

        Task[] tasks = _inFlight.Values.ToArray();
        await Task.WhenAny(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<Exception?> DrainAllSafelyAsync(
        Action<Exception> logError,
        Func<Exception, bool> shouldReturn)
    {
        if (_inFlight.Count == 0)
        {
            return null;
        }

        Task[] tasks = _inFlight.Values.ToArray();
        _inFlight.Clear();
        _singleInFlightTask = null;
        Exception? firstFailure = null;

        for (int i = 0; i < tasks.Length; i++)
        {
            try
            {
                await tasks[i].ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError(ex);
                if (firstFailure is null && shouldReturn(ex))
                {
                    firstFailure = ex;
                }
            }
        }

        return firstFailure;
    }
}
