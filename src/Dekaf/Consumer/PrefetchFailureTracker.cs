using Dekaf.Retry;

namespace Dekaf.Consumer;

internal readonly record struct PrefetchFailureKey(int BrokerId, int ConnectionIndex);

internal readonly record struct PrefetchPosition(TopicPartition Partition, long Offset);

/// <param name="DelayMs">Backoff before the next attempt.</param>
/// <param name="IsTerminal">Whether the same deterministic failure repeated too often to retry.</param>
/// <param name="Count">Consecutive failures of the same kind at the same positions; drives the backoff.</param>
/// <param name="ConsecutiveFailures">Failures of any kind since the connection last fetched successfully.</param>
internal readonly record struct PrefetchFailureDecision(int DelayMs, bool IsTerminal, int Count, int ConsecutiveFailures);

internal sealed class PrefetchFailureTracker
{
    private readonly Dictionary<PrefetchFailureKey, FailureState> _failures = [];
    private readonly object _lock = new();
    private readonly int _terminalThreshold;
    private readonly int _initialDelayMs;
    private readonly int _maxDelayMs;
    private readonly Func<double>? _randomDouble;

    public PrefetchFailureTracker(
        int terminalThreshold,
        int initialDelayMs,
        int maxDelayMs,
        Func<double>? randomDouble = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(terminalThreshold, 1);
        ExponentialRetryBackoff.Validate(initialDelayMs, maxDelayMs);

        _terminalThreshold = terminalThreshold;
        _initialDelayMs = initialDelayMs;
        _maxDelayMs = maxDelayMs;
        _randomDouble = randomDouble;
    }

    public PrefetchFailureDecision Observe(
        PrefetchFailureKey key,
        PrefetchPosition[] positions,
        bool deterministic)
    {
        lock (_lock)
        {
            int count;
            PrefetchPosition[] storedPositions;
            bool hasCurrent = _failures.TryGetValue(key, out FailureState current);
            int consecutiveFailures = hasCurrent ? current.ConsecutiveFailures + 1 : 1;
            if (hasCurrent
                && current.Deterministic == deterministic
                && PositionsEqual(current.Positions, positions))
            {
                count = current.Count + 1;
                storedPositions = current.Positions;
            }
            else
            {
                count = 1;
                storedPositions = (PrefetchPosition[])positions.Clone();
            }

            _failures[key] = new FailureState(deterministic, storedPositions, count, consecutiveFailures);

            int delayMs = _randomDouble is null
                ? ExponentialRetryBackoff.CalculateDelayMilliseconds(_initialDelayMs, _maxDelayMs, count)
                : (int)ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _initialDelayMs,
                    _maxDelayMs,
                    count,
                    _randomDouble());
            return new PrefetchFailureDecision(
                delayMs,
                IsTerminal: deterministic && count >= _terminalThreshold,
                count,
                consecutiveFailures);
        }
    }

    public void Reset(PrefetchFailureKey key)
    {
        lock (_lock)
        {
            _failures.Remove(key);
        }
    }

    private static bool PositionsEqual(PrefetchPosition[] left, PrefetchPosition[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct FailureState(
        bool Deterministic,
        PrefetchPosition[] Positions,
        int Count,
        int ConsecutiveFailures);
}
