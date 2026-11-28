using System.Runtime.CompilerServices;

namespace Dekaf.Retry;

/// <summary>
/// Calculates the overflow-safe exponential backoff shared by Kafka client requests.
/// </summary>
internal static class ExponentialRetryBackoff
{
    private const double MinimumJitterFactor = 0.8;
    private const double JitterFactorRange = 0.4;
    private const int MaximumExponent = 62;

    public static void Validate(int initialDelayMs, int maximumDelayMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialDelayMs);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumDelayMs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CalculateDelayMilliseconds(int initialDelayMs, int maximumDelayMs, int failureCount)
    {
        return (int)Math.Min(
            int.MaxValue,
            CalculateDelayMilliseconds(
                initialDelayMs,
                maximumDelayMs,
                failureCount,
                Random.Shared.NextDouble()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double CalculateDelayMilliseconds(
        double initialDelayMs,
        double maximumDelayMs,
        int failureCount,
        double randomValue)
    {
        if (initialDelayMs <= 0 || maximumDelayMs <= 0)
        {
            return 0;
        }

        double effectiveMaximumDelayMs = Math.Max(initialDelayMs, maximumDelayMs);
        int exponent = Math.Min(Math.Max(failureCount - 1, 0), MaximumExponent);
        double exponentialDelayMs = initialDelayMs * Math.Pow(2, exponent);
        double cappedDelayMs = Math.Min(effectiveMaximumDelayMs, exponentialDelayMs);
        double unitRandom = double.IsNaN(randomValue) ? 0.5 : Math.Clamp(randomValue, 0, 1);
        return cappedDelayMs * (MinimumJitterFactor + (unitRandom * JitterFactorRange));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double CalculateHardCappedDelayMilliseconds(
        double initialDelayMs,
        double maximumDelayMs,
        int exponent,
        double randomValue)
    {
        if (initialDelayMs <= 0 || maximumDelayMs <= 0)
        {
            return 0;
        }

        double effectiveMaximumDelayMs = Math.Max(initialDelayMs, maximumDelayMs);
        double maximumExponent = Math.Min(
            Math.Log(effectiveMaximumDelayMs / initialDelayMs, 2),
            MaximumExponent);
        double boundedExponent = Math.Min(Math.Max(exponent, 0), maximumExponent);
        double exponentialDelayMs = initialDelayMs * Math.Pow(2, boundedExponent);
        double unitRandom = double.IsNaN(randomValue) ? 0.5 : Math.Clamp(randomValue, 0, 1);
        double jitteredDelayMs = exponentialDelayMs
            * (MinimumJitterFactor + (unitRandom * JitterFactorRange));
        return Math.Min(effectiveMaximumDelayMs, jitteredDelayMs);
    }
}
