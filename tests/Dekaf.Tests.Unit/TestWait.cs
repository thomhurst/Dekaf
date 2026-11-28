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
}
