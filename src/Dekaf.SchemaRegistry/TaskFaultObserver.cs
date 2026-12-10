namespace Dekaf.SchemaRegistry;

/// <summary>
/// Marks a shared cached task's fault as observed, so a failure that no waiter sees
/// (every waiter cancelled or timed out first) does not reach
/// <see cref="TaskScheduler.UnobservedTaskException"/>. Waiters still receive the exception.
/// </summary>
internal static class TaskFaultObserver
{
    private static readonly Action<Task> s_observe = static completed => _ = completed.Exception;

    internal static Task<T> Observe<T>(Task<T> task)
    {
        Observe((Task)task);
        return task;
    }

    internal static void Observe(Task task)
    {
        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = task.ContinueWith(
            s_observe,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }
}
