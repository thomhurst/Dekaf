namespace Dekaf.Internal;

internal static class ConnectionOptionValidation
{
    // The longest delay Task.Delay accepts. .NET Framework runs the .NET Standard build and has the lower limit.
#if NETSTANDARD2_0
    private const long MaxTaskDelayMilliseconds = int.MaxValue;
#else
    private const long MaxTaskDelayMilliseconds = uint.MaxValue - 1L;
#endif

    /// <summary>
    /// Validates the interval that the background metadata refresh passes to <see cref="Task.Delay(TimeSpan)"/>,
    /// which truncates it to whole milliseconds.
    /// </summary>
    public static TimeSpan ValidateMetadataMaxAge(TimeSpan interval, string paramName)
    {
        if (interval < TimeSpan.FromMilliseconds(1)
            || interval.Ticks > MaxTaskDelayMilliseconds * TimeSpan.TicksPerMillisecond)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                interval,
                $"Metadata max age must be between 1 and {MaxTaskDelayMilliseconds} milliseconds");
        }

        return interval;
    }

    /// <summary>
    /// Validates a fixed retry delay that is passed to <see cref="Task.Delay(TimeSpan)"/>. Zero means no delay.
    /// </summary>
    public static TimeSpan ValidateRetryDelay(TimeSpan delay, string paramName)
    {
        if (delay < TimeSpan.Zero
            || delay.Ticks > MaxTaskDelayMilliseconds * TimeSpan.TicksPerMillisecond)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                delay,
                $"Retry delay must be between 0 and {MaxTaskDelayMilliseconds} milliseconds");
        }

        return delay;
    }

    public static TimeSpan ValidatePositiveTimeout(TimeSpan timeout, string paramName, string message)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, message);
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, paramName);
        return timeout;
    }

    public static int ToNonNegativeMilliseconds(TimeSpan timeout, string paramName, string message)
    {
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, message);
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, paramName);
        return (int)timeout.TotalMilliseconds;
    }

    public static void ValidateTcpKeepAlive(TimeSpan time, TimeSpan interval, int retryCount)
    {
        ValidatePositiveTimeout(time, nameof(time), "TCP keepalive time must be positive");
        ValidatePositiveTimeout(interval, nameof(interval), "TCP keepalive interval must be positive");
        ArgumentOutOfRangeException.ThrowIfLessThan(retryCount, 1);
    }
}
