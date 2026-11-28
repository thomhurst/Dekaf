using System.Collections.Concurrent;
using Dekaf.Protocol.Records;

namespace Dekaf.Producer;

/// <summary>
/// KIP-126 compression ratio estimates, isolated per producer, topic, and codec.
/// </summary>
internal sealed class CompressionRatioEstimator
{
    internal const double EstimationFactor = 1.05;
    internal const double ImprovingStep = 0.005;
    internal const double DeterioratingStep = 0.05;

    private readonly ConcurrentDictionary<(string Topic, CompressionType Type), Estimate> _estimates = new();

    internal double Get(string topic, CompressionType type)
    {
        return type == CompressionType.None
            ? 1.0
            : _estimates.GetOrAdd((topic, type), static _ => new Estimate()).Value;
    }

    internal double Update(string topic, CompressionType type, double observedRatio)
    {
        if (type == CompressionType.None
            || double.IsNaN(observedRatio)
            || double.IsInfinity(observedRatio)
            || observedRatio <= 0)
        {
            return 1.0;
        }

        return _estimates.GetOrAdd((topic, type), static _ => new Estimate())
            .Update(observedRatio);
    }

    internal void ResetAfterSplit(string topic, CompressionType type, double observedRatio)
    {
        if (type == CompressionType.None)
        {
            return;
        }

        _estimates.GetOrAdd((topic, type), static _ => new Estimate())
            .Reset(Math.Max(1.0, observedRatio));
    }

    private sealed class Estimate
    {
        private readonly object _lock = new();
        private double _value = 1.0;

        // Batch sizing and compression need only a snapshot; updates remain serialized.
        internal double Value => Volatile.Read(ref _value);

        internal double Update(double observedRatio)
        {
            lock (_lock)
            {
                double value = _value;
                if (observedRatio > value)
                {
                    value = Math.Max(value + DeterioratingStep, observedRatio);
                }
                else if (observedRatio < value)
                {
                    value = Math.Max(value - ImprovingStep, observedRatio);
                }

                Volatile.Write(ref _value, value);
                return value;
            }
        }

        internal void Reset(double value)
        {
            lock (_lock)
            {
                Volatile.Write(ref _value, value);
            }
        }
    }
}
