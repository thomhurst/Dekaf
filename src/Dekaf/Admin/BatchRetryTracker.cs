using Dekaf.Retry;

namespace Dekaf.Admin;

/// <summary>
/// Tracks the entities (groups or partitions) of one admin call that still need a retry. The retry
/// loop sees one failure per attempt, but the entities can fail for different reasons: a coordinator
/// that is not ready is retried until the deadline, any other broker answer only
/// <see cref="RetryHelper.MaxRetries"/> times. Each entity therefore has its own count, so neither
/// failure decides how long the other is retried. The loop must get <see cref="IsCounted"/>, so that
/// it does not count the same failures for the whole call.
/// </summary>
/// <param name="results">
/// The call's final results. An entity in it is finished and is not sent again.
/// </param>
/// <param name="deadline">The policy of the retry loop the attempts run in.</param>
/// <param name="failCallWhenExhausted">
/// True when an entity that used up its retries fails the whole call instead of becoming a result.
/// The caller then calls <see cref="ThrowIfExhausted"/> after the retry loop.
/// </param>
internal sealed class BatchRetryTracker<TKey, TResult>(
    Dictionary<TKey, TResult> results,
    RetryDeadline deadline,
    bool failCallWhenExhausted = false)
    where TKey : notnull
{
    private readonly Dictionary<TKey, (Exception Failure, TResult Result)> _lastFailures = [];
    private readonly Dictionary<TKey, int> _boundedFailures = [];
    private readonly HashSet<TKey> _failedInAttempt = [];
    private Exception? _retryFailure;
    private Exception? _exhaustedFailure;

    internal bool AnyFailedInAttempt => _failedInAttempt.Count > 0;

    /// <summary>
    /// True for the failure <see cref="ThrowIfRetryNeeded"/> threw. It is already counted per entity.
    /// </summary>
    internal bool IsCounted(Exception failure)
    {
        return ReferenceEquals(failure, _retryFailure);
    }

    /// <summary>
    /// True when the retry loop would start another attempt after this failure.
    /// </summary>
    internal bool IsRetriable(Exception failure)
    {
        return RetryHelper.IsRetriableUntilDeadline(failure, deadline);
    }

    /// <summary>
    /// True when the entity has neither a result nor a failure from the current attempt.
    /// </summary>
    internal bool IsUnanswered(TKey key)
    {
        return !results.ContainsKey(key) && !_failedInAttempt.Contains(key);
    }

    /// <summary>
    /// Records a retriable failure, with the result to report if the entity is not retried again.
    /// </summary>
    internal void Fail(TKey key, Exception failure, TResult result)
    {
        _lastFailures[key] = (failure, result);
        _failedInAttempt.Add(key);
    }

    /// <summary>
    /// Forgets earlier failures before a mutation is sent. Until the response arrives its outcome is
    /// unknown, so an earlier rejection must not be reported for it.
    /// </summary>
    internal void Sending(IEnumerable<TKey> keys)
    {
        foreach (TKey key in keys)
        {
            _lastFailures.Remove(key);
        }
    }

    /// <summary>
    /// Ends an attempt. Entities that used up their retries become results, or end the call. If others
    /// failed, throws the failure that makes the retry loop start another attempt.
    /// </summary>
    internal void ThrowIfRetryNeeded()
    {
        Exception? retry = null;
        bool retryIsBounded = false;
        foreach (TKey key in _failedInAttempt)
        {
            // An attempt that stopped early leaves its entries here; the entity may be finished now.
            if (results.ContainsKey(key) || !_lastFailures.TryGetValue(key, out (Exception Failure, TResult Result) last))
            {
                continue;
            }

            (Exception failure, TResult result) = last;
            bool bounded = RetryHelper.IsBoundedByRetryCount(failure, deadline);
            if (bounded)
            {
                _boundedFailures.TryGetValue(key, out int count);
                _boundedFailures[key] = ++count;
                if (count > RetryHelper.MaxRetries)
                {
                    if (failCallWhenExhausted)
                    {
                        _exhaustedFailure = failure;
                        return;
                    }

                    results[key] = result;
                    continue;
                }
            }

            // At the deadline a coordinator error can still become a result, but any other failure
            // ends the call, so that one is the cause to report.
            if (retry is null || (bounded && !retryIsBounded))
            {
                retry = failure;
                retryIsBounded = bounded;
            }
        }

        _failedInAttempt.Clear();
        _retryFailure = retry;
        if (retry is not null)
        {
            throw retry;
        }
    }

    /// <summary>
    /// Throws the failure of an entity that used up its retries, when that fails the whole call.
    /// </summary>
    internal void ThrowIfExhausted()
    {
        if (_exhaustedFailure is not null)
        {
            throw _exhaustedFailure;
        }
    }

    /// <summary>
    /// True when the call's own deadline ended the retries, not its caller, and all that is missing
    /// is groups whose coordinator last answered that it is not ready. The call then returns the
    /// finished results and those errors instead of a timeout.
    /// </summary>
    internal bool CanCompleteAtDeadline(
        Exception exception,
        IEnumerable<TKey> keys,
        CancellationToken deadlineToken,
        CancellationToken callerToken)
    {
        if (!deadlineToken.IsCancellationRequested
            || callerToken.IsCancellationRequested
            || !(exception is OperationCanceledException || RetryHelper.IsRetriableRequestFailure(exception)))
        {
            return false;
        }

        return HasOnlyCoordinatorFailures(keys);
    }

    /// <summary>
    /// True when every entity without a result last failed because its coordinator is not ready.
    /// </summary>
    internal bool HasOnlyCoordinatorFailures(IEnumerable<TKey> keys)
    {
        foreach (TKey key in keys)
        {
            if (!results.ContainsKey(key)
                && !(_lastFailures.TryGetValue(key, out (Exception Failure, TResult Result) last)
                    && RetryHelper.IsCoordinatorUnavailable(last.Failure)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reports the last failure of every entity that has no result.
    /// </summary>
    internal void CompleteWithLastFailures()
    {
        foreach (KeyValuePair<TKey, (Exception Failure, TResult Result)> last in _lastFailures)
        {
            results.TryAdd(last.Key, last.Value.Result);
        }
    }
}
