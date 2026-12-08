namespace Dekaf.Tests.Unit;

internal static class TestWait
{
    public static async Task UntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        TimeSpan? pollInterval = null)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        TimeSpan delay = pollInterval ?? TimeSpan.FromMilliseconds(10);

        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition was not reached before the timeout.");
            }

            await Task.Delay(delay);
        }
    }

    public static async Task UntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        Func<string> timeoutMessage,
        CancellationToken cancellationToken,
        TimeSpan? pollInterval = null)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        TimeSpan delay = pollInterval ?? TimeSpan.FromMilliseconds(10);

        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException(timeoutMessage());
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    public static async Task UntilAsync(
        Func<bool> condition,
        CancellationToken cancellationToken,
        TimeSpan? pollInterval = null)
    {
        TimeSpan delay = pollInterval ?? TimeSpan.FromMilliseconds(10);

        while (!condition())
        {
            await Task.Delay(delay, cancellationToken);
        }
    }

    /// <summary>
    /// Waits for <paramref name="signal"/>, which <paramref name="operation"/> sets on its way.
    /// When the operation ends without setting it, this fails at once with the operation's error
    /// instead of waiting for the test timeout.
    /// </summary>
    public static async Task ForSignalAsync(Task signal, Task operation, CancellationToken cancellationToken)
    {
        await Task.WhenAny(signal, operation).WaitAsync(cancellationToken);
        if (!signal.IsCompleted)
        {
            await operation;
            throw new InvalidOperationException("The operation completed without reaching the awaited signal.");
        }

        await signal;
    }
}
