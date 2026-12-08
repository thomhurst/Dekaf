using System.Runtime.CompilerServices;

namespace Dekaf.Extensions.HealthChecks;

internal static class HealthCheckTimeout
{
    /// <summary>The longest delay that <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> accepts.</summary>
    private static readonly TimeSpan s_maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    internal static void Validate(
        TimeSpan timeout,
        [CallerArgumentExpression(nameof(timeout))] string? paramName = null)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        if (timeout <= TimeSpan.Zero || timeout > s_maximum)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                timeout,
                $"{paramName} must be greater than zero and at most {s_maximum}, or Timeout.InfiniteTimeSpan.");
        }
    }
}
