using System.Numerics;
using Dekaf.Internal;

namespace Dekaf.Retry;

/// <summary>
/// Retry policy with exponential backoff.
/// Delay formula: <c>min(baseDelay * 2^(attempt-1), maxDelay)</c> with optional random jitter.
/// </summary>
/// <remarks>
/// A returned delay is never longer than 4,294,967,294 milliseconds (about 49.7 days), the longest delay that
/// <see cref="Task.Delay(TimeSpan)"/> accepts. In the .NET Standard 2.0 build the limit is
/// 2,147,483,647 milliseconds (about 24.8 days).
/// </remarks>
public sealed class ExponentialBackoffRetryPolicy : IRetryPolicy
{
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly int _maxAttempts;
    private long _delayCapTicks;
    private int _saturationExponent;

    /// <summary>
    /// The nonnegative base delay before the first retry. Zero disables the delay.
    /// </summary>
    /// <remarks>
    /// Larger values than the limit on returned delays are accepted, but the returned delay stays within the limit.
    /// </remarks>
    public required TimeSpan BaseDelay
    {
        get
        {
            return _baseDelay;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value.Ticks, nameof(BaseDelay));
            _baseDelay = value;
            UpdateSaturation();
        }
    }

    /// <summary>
    /// The nonnegative maximum delay between retries. Zero disables the delay.
    /// </summary>
    /// <remarks>
    /// Larger values than the limit on returned delays are accepted, for example <see cref="TimeSpan.MaxValue"/>
    /// for no cap of your own. The returned delay stays within the limit.
    /// </remarks>
    public required TimeSpan MaxDelay
    {
        get
        {
            return _maxDelay;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value.Ticks, nameof(MaxDelay));
            _maxDelay = value;
            _delayCapTicks = Math.Min(
                value.Ticks,
                ConnectionOptionValidation.MaxTaskDelayMilliseconds * TimeSpan.TicksPerMillisecond);
            UpdateSaturation();
        }
    }

    /// <summary>
    /// The nonnegative maximum number of retry attempts. Zero disables retries.
    /// </summary>
    public required int MaxAttempts
    {
        get
        {
            return _maxAttempts;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(MaxAttempts));
            _maxAttempts = value;
        }
    }

    /// <summary>
    /// Whether to add random jitter (0.5x to 1.5x) to the computed delay. Default is <c>true</c>.
    /// The final delay is always clamped to <see cref="MaxDelay"/>, so jitter cannot exceed it.
    /// </summary>
    public bool Jitter
    {
        get; init;
    } = true;

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="attemptNumber"/> is less than one.</exception>
    public TimeSpan? GetNextDelay(int attemptNumber, Exception exception)
    {
        // One unsigned range check handles both exhausted and nonpositive attempts.
        int exponent = unchecked(attemptNumber - 1);
        if ((uint)exponent >= (uint)MaxAttempts)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);
            return null;
        }

        // Below the threshold, positive ticks cannot overflow; shifting zero is always safe.
        long maxTicks = _delayCapTicks;
        long delayTicks = exponent >= _saturationExponent ? maxTicks : BaseDelay.Ticks << exponent;

        if (Jitter)
        {
            // Jitter range: 0.5x to 1.5x of computed delay
            double jitterMultiplier = 0.5 + Random.Shared.NextDouble();
            // The cap is far below long.MaxValue, so the product always fits in long.
            delayTicks = Math.Min((long)(delayTicks * jitterMultiplier), maxTicks);
        }

        return TimeSpan.FromTicks(delayTicks);
    }

    private void UpdateSaturation()
    {
        long baseTicks = BaseDelay.Ticks;
        long maxTicks = _delayCapTicks;
        // Recompute from either init setter so property assignment order is irrelevant.
        // For positive delays below the cap, this is the first exponent whose product
        // reaches the cap. The division and logarithm happen only during initialization.
        if (baseTicks == 0)
        {
            _saturationExponent = int.MaxValue;
        }
        else if (baseTicks >= maxTicks)
        {
            _saturationExponent = 0;
        }
        else
        {
            _saturationExponent = BitOperations.Log2((ulong)((maxTicks - 1) / baseTicks)) + 1;
        }
    }
}
