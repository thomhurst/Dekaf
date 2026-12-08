using Dekaf.Internal;

namespace Dekaf.Retry;

/// <summary>
/// Retry policy with a fixed delay between retries.
/// </summary>
public sealed class FixedDelayRetryPolicy : IRetryPolicy
{
    private readonly TimeSpan _delay;
    private readonly int _maxAttempts;

    /// <summary>
    /// The constant delay between retries. Zero disables the delay.
    /// </summary>
    /// <remarks>
    /// Must be between <see cref="TimeSpan.Zero"/> and 4,294,967,294 milliseconds (about 49.7 days).
    /// The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside the valid range.</exception>
    public required TimeSpan Delay
    {
        get
        {
            return _delay;
        }
        init
        {
            _delay = ConnectionOptionValidation.ValidateRetryDelay(value, nameof(Delay));
        }
    }

    /// <summary>
    /// The nonnegative maximum number of retry attempts. After this many failures, retrying stops.
    /// Zero disables retries.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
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

    /// <inheritdoc />
    public TimeSpan? GetNextDelay(int attemptNumber, Exception exception)
    {
        if (attemptNumber > MaxAttempts)
        {
            return null;
        }

        return Delay;
    }
}
