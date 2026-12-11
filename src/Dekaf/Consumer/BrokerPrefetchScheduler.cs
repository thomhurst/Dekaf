#if NET9_0_OR_GREATER
using System.Runtime.InteropServices;
#endif

namespace Dekaf.Consumer;

internal sealed class BrokerPrefetchScheduler
{
    private readonly Dictionary<(int BrokerId, int ConnectionIndex), Task> _inFlight = [];
    private readonly List<KeyValuePair<(int BrokerId, int ConnectionIndex), Task>> _completed = [];
    // Reused by every multi-task wait; the prefetch loop is the only caller.
    private readonly List<Task> _waitTasks = [];
    // The in-flight task whenever exactly one is in flight; null otherwise.
    private Task? _singleInFlightTask;

    public int InFlightCount => _inFlight.Count;

    public bool HasInFlight => _inFlight.Count > 0;

    public bool IsInFlight((int BrokerId, int ConnectionIndex) key)
    {
        return _inFlight.ContainsKey(key);
    }

    public bool TryStart(
        (int BrokerId, int ConnectionIndex) key,
        Func<Task> taskFactory)
    {
        if (_inFlight.ContainsKey(key))
        {
            return false;
        }

        Start(key, taskFactory());
        return true;
    }

    /// <summary>
    /// Tracks a started task. The caller checked <see cref="IsInFlight"/> first, so it creates
    /// the task (and anything it captures) only when the key is free.
    /// </summary>
    public void Start((int BrokerId, int ConnectionIndex) key, Task task)
    {
        _inFlight.Add(key, task);
        _singleInFlightTask = _inFlight.Count == 1 ? task : null;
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

        if (_completed.Count == 0)
        {
            return 0;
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
            RefreshSingleInFlightTask();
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

        foreach (KeyValuePair<(int BrokerId, int ConnectionIndex), Task> entry in _inFlight)
        {
            _waitTasks.Add(entry.Value);
        }

        try
        {
#if NET9_0_OR_GREATER
            Task any = Task.WhenAny(CollectionsMarshal.AsSpan(_waitTasks));
#else
            Task any = Task.WhenAny(_waitTasks);
#endif
            await any.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _waitTasks.Clear();
        }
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

    /// <summary>
    /// After a drain leaves one task in flight, waits on it directly again instead of building a
    /// <see cref="Task.WhenAny(Task[])"/> over the dictionary.
    /// </summary>
    private void RefreshSingleInFlightTask()
    {
        if (_inFlight.Count != 1)
        {
            _singleInFlightTask = null;
            return;
        }

        foreach (KeyValuePair<(int BrokerId, int ConnectionIndex), Task> entry in _inFlight)
        {
            _singleInFlightTask = entry.Value;
        }
    }
}
