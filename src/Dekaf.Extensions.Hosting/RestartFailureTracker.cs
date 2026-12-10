using Dekaf.Errors;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Extensions.Hosting;

/// <summary>How a hosted service reports one restartable failure.</summary>
internal enum RestartFailureReportKind
{
    /// <summary>The first failure, or a failure with a different cause: log it with its stack trace.</summary>
    NewCause,

    /// <summary>The same cause keeps failing and a summary is due: log the count, without the stack trace.</summary>
    Summary,

    /// <summary>A repeat between summaries: log at Debug only.</summary>
    Repeat
}

/// <summary>What a hosted service logs for one restartable failure.</summary>
/// <param name="Kind">Which message to log.</param>
/// <param name="Level">The level to log <see cref="RestartFailureReportKind.NewCause"/> and summaries at.</param>
/// <param name="FailureCount">Consecutive failures with the current cause, including this one.</param>
/// <param name="Elapsed">Time since the first failure with the current cause.</param>
internal readonly record struct RestartFailureReport(
    RestartFailureReportKind Kind,
    LogLevel Level,
    int FailureCount,
    TimeSpan Elapsed);

/// <summary>
/// Tracks the consecutive restartable failures of a hosted service, so that a failure that repeats
/// for hours (an ACL that is never granted, for example) is logged once with its stack trace, then
/// summarised every <see cref="SummaryInterval"/>, and its recovery once. A cause is the exception
/// type and Kafka error code. The service's execute loop owns the tracker; the shutdown drain reads
/// it only after that loop has ended, so it needs no synchronisation.
/// </summary>
internal sealed class RestartFailureTracker
{
    /// <summary>How often a failure that keeps repeating with the same cause is summarised.</summary>
    public static readonly TimeSpan SummaryInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _timeProvider;
    private Type? _causeType;
    private ErrorCode? _causeErrorCode;
    private int _failureCount;
    private int _causeFailureCount;
    private long _firstFailureTimestamp;
    private long _causeFirstFailureTimestamp;
    private long _lastReportTimestamp;

    public RestartFailureTracker(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>Records a failure and decides how to report it.</summary>
    public RestartFailureReport Observe(Exception exception)
    {
        long now = _timeProvider.GetTimestamp();
        if (_failureCount == 0)
        {
            _firstFailureTimestamp = now;
        }

        _failureCount = SaturatingIncrement(_failureCount);
        (Type type, ErrorCode? errorCode) = GetCause(exception);
        if (_causeFailureCount == 0 || type != _causeType || errorCode != _causeErrorCode)
        {
            _causeType = type;
            _causeErrorCode = errorCode;
            _causeFailureCount = 1;
            _causeFirstFailureTimestamp = now;
            _lastReportTimestamp = now;
            return new RestartFailureReport(
                RestartFailureReportKind.NewCause,
                IsAuthorizationFailure(exception) ? LogLevel.Error : LogLevel.Warning,
                1,
                TimeSpan.Zero);
        }

        _causeFailureCount = SaturatingIncrement(_causeFailureCount);
        TimeSpan elapsed = _timeProvider.GetElapsedTime(_causeFirstFailureTimestamp, now);
        if (_timeProvider.GetElapsedTime(_lastReportTimestamp, now) < SummaryInterval)
        {
            return new RestartFailureReport(RestartFailureReportKind.Repeat, LogLevel.Debug, _causeFailureCount, elapsed);
        }

        // Still failing after a full interval: the service cannot consume and needs attention.
        _lastReportTimestamp = now;
        return new RestartFailureReport(RestartFailureReportKind.Summary, LogLevel.Error, _causeFailureCount, elapsed);
    }

    /// <summary>Whether <paramref name="exception"/> has the cause of the failure being tracked.</summary>
    public bool IsCurrentCause(Exception exception)
    {
        if (_causeFailureCount == 0)
        {
            return false;
        }

        (Type type, ErrorCode? errorCode) = GetCause(exception);
        return type == _causeType && errorCode == _causeErrorCode;
    }

    /// <summary>
    /// Ends the failure episode. Returns false when nothing failed since the last recovery.
    /// </summary>
    public bool TryRecover(out int failureCount, out TimeSpan elapsed)
    {
        if (_failureCount == 0)
        {
            failureCount = 0;
            elapsed = TimeSpan.Zero;
            return false;
        }

        failureCount = _failureCount;
        elapsed = _timeProvider.GetElapsedTime(_firstFailureTimestamp);
        _failureCount = 0;
        _causeFailureCount = 0;
        _causeType = null;
        _causeErrorCode = null;
        return true;
    }

    private static (Type Type, ErrorCode? ErrorCode) GetCause(Exception exception)
    {
        // Concurrent initialization failures arrive as an aggregate; its first failure names the cause.
        while (exception is AggregateException { InnerExceptions.Count: > 0 } aggregate)
        {
            exception = aggregate.InnerExceptions[0];
        }

        return (exception.GetType(), (exception as KafkaException)?.ErrorCode);
    }

    private static bool IsAuthorizationFailure(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                if (IsAuthorizationFailure(inner))
                {
                    return true;
                }
            }

            return false;
        }

        return exception is AuthorizationException
            || exception is KafkaException { ErrorCode: ErrorCode.TopicAuthorizationFailed or ErrorCode.GroupAuthorizationFailed };
    }

    private static int SaturatingIncrement(int value)
    {
        return value == int.MaxValue ? value : value + 1;
    }
}
