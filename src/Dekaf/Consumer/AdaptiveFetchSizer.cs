using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Dekaf.Consumer;

/// <summary>
/// Dynamically grows fetch sizes based on the ratio of processing time to fetch wait time
/// and shrinks them only when the prefetch pipeline reports memory pressure.
/// When the consumer is keeping up (processing finishes before the next fetch returns),
/// fetch sizes grow to reduce round-trip overhead. Memory pressure shrinks fetch sizes.
/// </summary>
/// <remarks>
/// <para>Size adjustments are not thread-safe and must be called from the consumer processing thread.
/// Fetch timing may be recorded by the prefetch loop.</para>
/// <para>The feedback signal is the ratio of processing time to fetch latency:</para>
/// <list type="bullet">
/// <item><description>Ratio below <see cref="AdaptiveFetchSizingOptions.GrowThreshold"/>: consumer is keeping up — grow fetch size</description></item>
/// <item><description>Any other ratio: fetch size stays the same</description></item>
/// </list>
/// <para>Only sustained memory pressure shrinks fetch sizes, whatever the ratio is.</para>
/// <para>Growth is multiplicative (×1.5) and memory-pressure shrinkage is
/// multiplicative (×0.75).</para>
/// </remarks>
internal sealed class AdaptiveFetchSizer
{
    private readonly int _minPartitionFetchBytes;
    private readonly int _maxPartitionFetchBytes;
    private readonly int _minFetchMaxBytes;
    private readonly int _maxFetchMaxBytes;
    private readonly double _growthFactor;
    private readonly double _shrinkFactor;
    private readonly double _growThreshold;
    private readonly int _stableWindowCount;

    private int _currentPartitionFetchBytes;
    private int _currentFetchMaxBytes;
    private int _consecutiveGrowSignals;
    private int _consecutiveShrinkSignals;
    private long _lastFetchStartTimestamp;
    private long _lastFetchEndTimestamp;

    /// <summary>
    /// The current adaptive MaxPartitionFetchBytes value.
    /// </summary>
    internal int CurrentPartitionFetchBytes => _currentPartitionFetchBytes;

    /// <summary>
    /// The current adaptive FetchMaxBytes value.
    /// </summary>
    internal int CurrentFetchMaxBytes => _currentFetchMaxBytes;

    /// <summary>
    /// Number of consecutive grow signals observed. Exposed for testing.
    /// </summary>
    internal int ConsecutiveGrowSignals => _consecutiveGrowSignals;

    /// <summary>
    /// Number of consecutive shrink signals observed. Exposed for testing.
    /// </summary>
    internal int ConsecutiveShrinkSignals => _consecutiveShrinkSignals;

    public AdaptiveFetchSizer(AdaptiveFetchSizingOptions options)
    {
        _minPartitionFetchBytes = options.MinPartitionFetchBytes;
        _maxPartitionFetchBytes = options.MaxPartitionFetchBytes;
        _minFetchMaxBytes = options.MinFetchMaxBytes;
        _maxFetchMaxBytes = options.MaxFetchMaxBytes;
        _growthFactor = options.GrowthFactor;
        _shrinkFactor = options.ShrinkFactor;
        _growThreshold = options.GrowThreshold;
        _stableWindowCount = options.StableWindowCount;

        _currentPartitionFetchBytes = options.InitialPartitionFetchBytes;
        _currentFetchMaxBytes = options.InitialFetchMaxBytes;

        if (options.MinPartitionFetchBytes > options.InitialPartitionFetchBytes)
        {
            throw new ArgumentException($"MinPartitionFetchBytes ({options.MinPartitionFetchBytes}) must be <= InitialPartitionFetchBytes ({options.InitialPartitionFetchBytes}).", nameof(options));
        }

        if (options.InitialPartitionFetchBytes > options.MaxPartitionFetchBytes)
        {
            throw new ArgumentException($"InitialPartitionFetchBytes ({options.InitialPartitionFetchBytes}) must be <= MaxPartitionFetchBytes ({options.MaxPartitionFetchBytes}).", nameof(options));
        }

        if (options.MinFetchMaxBytes > options.InitialFetchMaxBytes)
        {
            throw new ArgumentException($"MinFetchMaxBytes ({options.MinFetchMaxBytes}) must be <= InitialFetchMaxBytes ({options.InitialFetchMaxBytes}).", nameof(options));
        }

        if (options.InitialFetchMaxBytes > options.MaxFetchMaxBytes)
        {
            throw new ArgumentException($"InitialFetchMaxBytes ({options.InitialFetchMaxBytes}) must be <= MaxFetchMaxBytes ({options.MaxFetchMaxBytes}).", nameof(options));
        }

        if (options.GrowthFactor <= 1.0)
        {
            throw new ArgumentException($"GrowthFactor ({options.GrowthFactor}) must be greater than 1.0.", nameof(options));
        }

        if (options.ShrinkFactor is <= 0.0 or >= 1.0)
        {
            throw new ArgumentException($"ShrinkFactor ({options.ShrinkFactor}) must be in the range (0.0, 1.0) exclusive.", nameof(options));
        }

        if (options.StableWindowCount < 1)
        {
            throw new ArgumentException($"StableWindowCount ({options.StableWindowCount}) must be >= 1.", nameof(options));
        }
    }

    /// <summary>
    /// Records the start of a fetch operation. Call before sending the fetch request.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordFetchStart()
    {
        _lastFetchStartTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Records the completion of a fetch operation. Call after the fetch response is received.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordFetchEnd()
    {
        _lastFetchEndTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Reports the processing duration for the most recent batch and evaluates
    /// whether fetch sizes should be adjusted. Call after the consumer finishes
    /// processing a batch of records.
    /// </summary>
    /// <param name="processingDuration">Time spent processing the fetched records.</param>
    public void ReportProcessingComplete(TimeSpan processingDuration)
    {
        if (_lastFetchStartTimestamp == 0 || _lastFetchEndTimestamp == 0)
        {
            return;
        }

        TimeSpan fetchDuration = Stopwatch.GetElapsedTime(_lastFetchStartTimestamp, _lastFetchEndTimestamp);

        if (fetchDuration <= TimeSpan.Zero)
        {
            return;
        }

        double ratio = processingDuration.TotalSeconds / fetchDuration.TotalSeconds;
        EvaluateAndAdjust(ratio);
    }

    /// <summary>
    /// Reports that prefetched bytes reached the configured memory limit.
    /// Sustained pressure shrinks fetch sizes after the stable window.
    /// </summary>
    internal void ReportMemoryPressure()
    {
        _consecutiveShrinkSignals++;
        _consecutiveGrowSignals = 0;

        if (_consecutiveShrinkSignals < _stableWindowCount)
        {
            return;
        }

        Shrink();
        _consecutiveShrinkSignals = 0;
    }

    /// <summary>
    /// Evaluates the processing-to-fetch ratio and grows fetch sizes if it stays below the
    /// grow threshold for the required window count. The ratio never shrinks fetch sizes.
    /// </summary>
    /// <param name="processingToFetchRatio">
    /// Ratio of processing time to fetch time.
    /// Values &lt; <see cref="_growThreshold"/> indicate the consumer is keeping up.
    /// </param>
    internal void EvaluateAndAdjust(double processingToFetchRatio)
    {
        if (processingToFetchRatio < _growThreshold)
        {
            _consecutiveGrowSignals++;

            if (_consecutiveGrowSignals >= _stableWindowCount)
            {
                Grow();
                _consecutiveGrowSignals = 0;
            }

            return;
        }

        // Reset ratio-driven growth only. Memory-pressure signals accumulate
        // independently until they trigger a shrink.
        _consecutiveGrowSignals = 0;
    }

    private void Grow()
    {
        _currentPartitionFetchBytes = QuantizeGrowth(
            _currentPartitionFetchBytes,
            _growthFactor,
            _maxPartitionFetchBytes);

        _currentFetchMaxBytes = QuantizeGrowth(
            _currentFetchMaxBytes,
            _growthFactor,
            _maxFetchMaxBytes);
    }

    private void Shrink()
    {
        _currentPartitionFetchBytes = QuantizeShrink(
            _currentPartitionFetchBytes,
            _shrinkFactor,
            _minPartitionFetchBytes);

        _currentFetchMaxBytes = QuantizeShrink(
            _currentFetchMaxBytes,
            _shrinkFactor,
            _minFetchMaxBytes);
    }

    private static int QuantizeGrowth(int current, double factor, int maximum)
    {
        long candidate = Math.Min((long)(current * factor), maximum);
        return Math.Min(RoundUpToPowerOfTwo(candidate), maximum);
    }

    private static int QuantizeShrink(int current, double factor, int minimum)
    {
        long candidate = Math.Max((long)(current * factor), minimum);
        return Math.Max(RoundDownToPowerOfTwo(candidate), minimum);
    }

    private static int RoundUpToPowerOfTwo(long value)
    {
        long result = 1L;
        while (result < value && result <= int.MaxValue)
        {
            result <<= 1;
        }

        return result > int.MaxValue ? int.MaxValue : (int)result;
    }

    private static int RoundDownToPowerOfTwo(long value)
    {
        long result = 1L;
        while ((result << 1) <= value && result <= int.MaxValue / 2L)
        {
            result <<= 1;
        }

        return (int)result;
    }
}

/// <summary>
/// Configuration options for adaptive fetch sizing.
/// </summary>
public sealed class AdaptiveFetchSizingOptions
{
    /// <summary>
    /// Minimum MaxPartitionFetchBytes. Fetch size will not shrink below this.
    /// Default is 1 MB (1048576 bytes).
    /// </summary>
    public int MinPartitionFetchBytes
    {
        get; init;
    } = 1048576;

    /// <summary>
    /// Maximum MaxPartitionFetchBytes. Fetch size will not grow above this.
    /// Default is 16 MB (16777216 bytes).
    /// </summary>
    public int MaxPartitionFetchBytes
    {
        get; init;
    } = 16 * 1024 * 1024;

    /// <summary>
    /// Initial MaxPartitionFetchBytes to start with before adaptation begins.
    /// Default is 1 MB (1048576 bytes), matching the Kafka default.
    /// </summary>
    public int InitialPartitionFetchBytes
    {
        get; init;
    } = 1048576;

    /// <summary>
    /// Minimum FetchMaxBytes. Total fetch response size will not shrink below this.
    /// Default is 1 MB (1048576 bytes).
    /// </summary>
    public int MinFetchMaxBytes
    {
        get; init;
    } = 1048576;

    /// <summary>
    /// Maximum FetchMaxBytes. Total fetch response size will not grow above this.
    /// Default is 100 MB (104857600 bytes).
    /// </summary>
    public int MaxFetchMaxBytes
    {
        get; init;
    } = 100 * 1024 * 1024;

    /// <summary>
    /// Initial FetchMaxBytes to start with before adaptation begins.
    /// Default is 52428800 (50 MB), matching the Kafka default.
    /// </summary>
    public int InitialFetchMaxBytes
    {
        get; init;
    } = 52428800;

    /// <summary>
    /// Multiplicative factor for growing fetch sizes. Applied when the consumer is keeping up.
    /// Default is 1.5 (50% growth per step).
    /// </summary>
    public double GrowthFactor
    {
        get; init;
    } = 1.5;

    /// <summary>
    /// Multiplicative factor for shrinking fetch sizes. Applied under sustained prefetch memory pressure.
    /// Default is 0.75 (25% reduction per step).
    /// </summary>
    public double ShrinkFactor
    {
        get; init;
    } = 0.75;

    /// <summary>
    /// Processing-to-fetch ratio below which the consumer is considered "keeping up"
    /// and fetch sizes should grow. Default is 0.5 (processing takes less than half the fetch time).
    /// </summary>
    public double GrowThreshold
    {
        get; init;
    } = 0.5;

    /// <summary>
    /// Has no effect. Only sustained prefetch memory pressure shrinks fetch sizes, whatever the
    /// processing-to-fetch ratio is. Default is 2.0.
    /// </summary>
    [Obsolete("This option has no effect. Only sustained prefetch memory pressure shrinks fetch sizes.")]
    public double ShrinkThreshold
    {
        get; init;
    } = 2.0;

    /// <summary>
    /// Number of consecutive signals in the same direction required before adjusting fetch sizes.
    /// Prevents oscillation from transient spikes. Default is 3.
    /// </summary>
    public int StableWindowCount
    {
        get; init;
    } = 3;
}
