using System.Text.Json;
using System.Text.Json.Serialization;
using Dekaf.Producer;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.StressTests.Reporting;

internal sealed class StressTestResult
{
    internal const double SteadyStatePeakThreshold = 0.85;
    internal const double SlopePercentPerMinuteThreshold = -1.0;
    private const double IntraRunTrendWindowSeconds = 60.0;

    public required string Scenario
    {
        get; init;
    }
    public required string Client
    {
        get; set;
    }
    public required int DurationMinutes
    {
        get; init;
    }
    public required int MessageSizeBytes
    {
        get; init;
    }
    public int? DeliveryLatencyTargetMs
    {
        get; init;
    }
    public int? ConsumerSeedBatchSizeBytes
    {
        get; init;
    }

    /// <summary>
    /// Consumer connections per broker used by this performance profile. Null for
    /// non-consumer scenarios.
    /// </summary>
    public int? ConsumerConnectionsPerBroker
    {
        get; init;
    }
    public required DateTime StartedAtUtc
    {
        get; init;
    }
    public required DateTime CompletedAtUtc
    {
        get; init;
    }
    public required ThroughputSnapshot Throughput
    {
        get; init;
    }
    public LatencySnapshot? Latency
    {
        get; init;
    }
    public required GcSnapshot GcStats
    {
        get; init;
    }
    public int BrokerCount
    {
        get; init;
    } = 1;
    public ProducerDeliveryDiagnosticsSnapshot? ProducerDeliveryDiagnostics
    {
        get; init;
    }
    public ConsumerFetchDiagnosticsSnapshot? ConsumerFetchDiagnostics
    {
        get; init;
    }
    public FollowerRecoverySnapshot? FollowerRecovery
    {
        get; set;
    }
    public RoundTripValidationSnapshot? RoundTripValidation
    {
        get; init;
    }
    public RoundTripPhaseSnapshot? RoundTripPhases
    {
        get; init;
    }
    public int? RoundTripSteadySeconds
    {
        get; init;
    }
    /// <summary>
    /// True when the retention-free log budget, not the configured duration, ended the
    /// workload: the run is complete even though it is shorter than the duration.
    /// </summary>
    public bool EndedByLogBudget
    {
        get; init;
    }
    public OutboxWorkloadSnapshot? Outbox
    {
        get; init;
    }
    public KeyedConsumerSnapshot? KeyedConsumer
    {
        get; set;
    }
    public ShareTelemetrySnapshot? ShareTelemetry
    {
        get; set;
    }

    /// <summary>
    /// Whether the scenario's producer ran with idempotence enabled. Must mirror the
    /// producer configuration a few lines above where each scenario sets it. The failure
    /// policy in Program.CheckForFailures derives duplicate-delivery enforcement from
    /// this fact: idempotent runs fail when delivered exceeds accepted (broker-side
    /// retry deduplication broken); non-idempotent runs tolerate retry duplicates.
    /// </summary>
    public bool Idempotent
    {
        get; init;
    }
    public ResourceTrendSnapshot? ResourceTrend
    {
        get; init;
    }
    public long? ConsumedMessages
    {
        get; init;
    }

    public TransactionVerificationSnapshot? TransactionVerification
    {
        get; init;
    }

    /// <summary>
    /// Broker-confirmed message count, measured as the end-offset (high watermark)
    /// delta across all topic partitions between test start and end. Fire-and-forget
    /// scenarios count client-side appends in <see cref="Throughput"/>; when the client
    /// buffers faster than the broker accepts (or the broker degrades mid-run), accepted
    /// and delivered diverge — this is the honest throughput number.
    /// Non-transactional producer scenarios fail when delivered falls short of accepted
    /// minus recorded delivery errors. Transactional scenarios compare delivered records
    /// with committed records because aborted records are intentionally invisible.
    /// Null when the scenario doesn't measure it (consumers).
    /// </summary>
    public long? DeliveredMessages
    {
        get; init;
    }

    public double? DeliveredMessagesPerSecond =>
        DeliveredMessages is { } delivered && Throughput.ElapsedSeconds > 0
            ? delivered / Throughput.ElapsedSeconds
            : null;

    public double? DeliveredMegabytesPerSecond =>
        DeliveredMessagesPerSecond is { } rate
            ? rate * MessageSizeBytes / (1024.0 * 1024.0)
            : null;

    /// <summary>
    /// Headline throughput: the broker-confirmed delivered rate when the scenario
    /// measured it (producers), falling back to the client-side tracker average.
    /// Producer scenarios fail outright when the delivered count is unavailable
    /// (see StressTestHelpers.ComputeDelivered), so the fallback only ever applies
    /// to consumers. Serialized so both reporters (including the Python CI summary)
    /// read one field instead of re-deriving the selection policy.
    /// </summary>
    public double EffectiveMessagesPerSecond =>
        DeliveredMessagesPerSecond ?? Throughput.AverageMessagesPerSecond;

    public double EffectiveMegabytesPerSecond =>
        DeliveredMegabytesPerSecond ?? Throughput.AverageMegabytesPerSecond;

    /// <summary>
    /// Median of sampled client-side throughput intervals. Round-trip scenarios sample
    /// only their producer phase, while the headline rate includes validation, so
    /// exposing that partial-window median would make comparisons invalid.
    /// </summary>
    public double? MedianIntervalMessagesPerSecond =>
        RoundTripPhases is not null ? null : GetMedian(Throughput.MessagesPerSecondSamples);

    /// <summary>Last-third average divided by p95 sampled throughput.</summary>
    public double? SteadyStatePeakRatio =>
        TryGetIntraRunThroughput(out IntraRunThroughputMetrics metrics) ? metrics.SteadyStatePeakRatio : null;

    /// <summary>Percentage change from first-third to last-third average throughput.</summary>
    public double? IntraRunDriftPercent =>
        TryGetIntraRunThroughput(out IntraRunThroughputMetrics metrics) ? metrics.DriftPercent : null;

    /// <summary>Least-squares sample trend normalized against first-third throughput.</summary>
    public double? ThroughputSlopePercentPerMinute =>
        TryGetIntraRunThroughput(out IntraRunThroughputMetrics metrics) ? metrics.SlopePercentPerMinute : null;

    public double SteadyStatePeakRatioThreshold => SteadyStatePeakThreshold;

    public double ThroughputSlopePercentPerMinuteThreshold => SlopePercentPerMinuteThreshold;

    public bool SteadyStatePeakThresholdBreached =>
        SteadyStatePeakRatio is { } ratio && ratio < SteadyStatePeakThreshold;

    public bool ThroughputSlopeThresholdBreached =>
        ThroughputSlopePercentPerMinute is { } slope && slope < SlopePercentPerMinuteThreshold;

    public bool IntraRunThroughputThresholdBreached =>
        SteadyStatePeakThresholdBreached || ThroughputSlopeThresholdBreached;

    /// <summary>
    /// Client-side append rate, reported only when it is distinct from the headline
    /// number (i.e. when delivered throughput was measured). Null means the headline
    /// already is the client-side rate.
    /// </summary>
    public double? AcceptedMessagesPerSecond =>
        DeliveredMessages is not null ? Throughput.AverageMessagesPerSecond : null;

    /// <summary>
    /// Process CPU time consumed during the measurement window. CPU cost per message
    /// differentiates client efficiency even when the broker caps throughput.
    /// The derived values below are serialized so downstream reports (including the
    /// Python CI summary) format them without re-deriving the math.
    /// </summary>
    public double? CpuTimeSeconds
    {
        get; init;
    }

    public double? CpuMicrosPerMessage =>
        CpuTimeSeconds is { } cpu && Throughput.TotalMessages > 0
            ? cpu * 1_000_000.0 / Throughput.TotalMessages
            : null;

    public long? ProduceRequestCount =>
        ProducerDeliveryDiagnostics is { ProduceRequestCount: > 0 } diagnostics
            ? diagnostics.ProduceRequestCount
            : null;

    public double? CpuMicrosPerRequest =>
        CpuTimeSeconds is { } cpu && ProduceRequestCount is { } requestCount
            ? cpu * 1_000_000.0 / requestCount
            : null;

    public double? AverageCoresUsed =>
        CpuTimeSeconds is { } cpu && Throughput.ElapsedSeconds > 0
            ? cpu / Throughput.ElapsedSeconds
            : null;

    /// <summary>
    /// Average process CPU demand across the full wall-clock measurement window.
    /// This is the standing core count for latency-bound scenarios.
    /// </summary>
    public double? StandingCores => AverageCoresUsed;

    public double? AllocatedBytesPerMessage =>
        GcStats.AllocatedBytes is { } allocated && Throughput.TotalMessages > 0
            ? (double)allocated / Throughput.TotalMessages
            : null;

    private static double? GetMedian(List<double> samples)
    {
        double[] sorted = samples
            .Where(double.IsFinite)
            .Order()
            .ToArray();

        return sorted.Length switch
        {
            0 => null,
            var count when count % 2 == 1 => sorted[count / 2],
            var count => (sorted[(count / 2) - 1] + sorted[count / 2]) / 2.0
        };
    }

    private bool TryGetIntraRunThroughput(out IntraRunThroughputMetrics metrics)
    {
        metrics = default;
        // Round-trip scenarios sample only their producer phase, which the log budget can
        // end after a few seconds. Drift and slope over that window extrapolate warm-up
        // into multi-hundred-percent per-minute trends, so suppress them like the median.
        if (RoundTripPhases is not null || Throughput.ElapsedSeconds <= 0)
        {
            return false;
        }

        double[] rawSamples = Throughput.MessagesPerSecondSamples
            .Where(sample => double.IsFinite(sample) && sample >= 0)
            .ToArray();
        if (rawSamples.Length < 3)
        {
            return false;
        }

        double sampledElapsedSeconds = Throughput.SampledElapsedSeconds > 0
            ? Throughput.SampledElapsedSeconds
            : Throughput.ElapsedSeconds;
        double[] samples = AggregateTrendWindows(rawSamples, sampledElapsedSeconds);

        int thirdCount = Math.Max(1, samples.Length / 3);
        double firstThirdTotal = 0.0;
        double lastThirdTotal = 0.0;
        for (int index = 0; index < thirdCount; index++)
        {
            firstThirdTotal += samples[index];
            lastThirdTotal += samples[samples.Length - thirdCount + index];
        }

        double firstThirdAverage = firstThirdTotal / thirdCount;
        double lastThirdAverage = lastThirdTotal / thirdCount;
        double peak = GetPercentile(samples, 0.95);
        if (peak <= 0)
        {
            peak = samples.Max();
        }

        if (firstThirdAverage <= 0 || peak <= 0)
        {
            return false;
        }

        double mean = samples.Average();
        double midpoint = (samples.Length - 1) / 2.0;
        double numerator = 0.0;
        double denominator = 0.0;
        for (int index = 0; index < samples.Length; index++)
        {
            double centeredIndex = index - midpoint;
            numerator += centeredIndex * (samples[index] - mean);
            denominator += centeredIndex * centeredIndex;
        }

        double sampleMinutes = sampledElapsedSeconds / samples.Length / 60.0;
        double slopePerSample = numerator / denominator;
        metrics = new IntraRunThroughputMetrics(
            Math.Min(lastThirdAverage / peak, 1.0),
            (lastThirdAverage - firstThirdAverage) / firstThirdAverage * 100.0,
            slopePerSample / sampleMinutes / firstThirdAverage * 100.0);
        return true;
    }

    private static double[] AggregateTrendWindows(double[] samples, double sampledElapsedSeconds)
    {
        int windowCount = (int)Math.Floor(sampledElapsedSeconds / IntraRunTrendWindowSeconds);
        if (windowCount < 3 || samples.Length < windowCount)
        {
            return samples;
        }

        double[] windows = new double[windowCount];
        for (int window = 0; window < windowCount; window++)
        {
            int start = window * samples.Length / windowCount;
            int end = (window + 1) * samples.Length / windowCount;
            double total = 0.0;
            for (int sample = start; sample < end; sample++)
            {
                total += samples[sample];
            }

            windows[window] = total / (end - start);
        }

        return windows;
    }

    private static double GetPercentile(double[] samples, double percentile)
    {
        double[] sorted = samples.ToArray();
        Array.Sort(sorted);
        int rank = Math.Max(0, (int)Math.Ceiling(percentile * sorted.Length) - 1);
        return sorted[rank];
    }

    private readonly record struct IntraRunThroughputMetrics(
        double SteadyStatePeakRatio,
        double DriftPercent,
        double SlopePercentPerMinute);

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public string ToJson()
    {
        return JsonSerializer.Serialize(this, s_jsonOptions);
    }

    public static StressTestResult? FromJson(string json)
    {
        return JsonSerializer.Deserialize<StressTestResult>(json, s_jsonOptions);
    }
}

internal sealed class RoundTripPhaseSnapshot
{
    public required long ProducedMessages
    {
        get; init;
    }
    public required double ProduceElapsedSeconds
    {
        get; init;
    }
    public required long ConsumedMessages
    {
        get; init;
    }
    public required double ConsumeElapsedSeconds
    {
        get; init;
    }

    public double ProduceMessagesPerSecond =>
        ProduceElapsedSeconds > 0 ? ProducedMessages / ProduceElapsedSeconds : 0;

    public double ConsumeMessagesPerSecond =>
        ConsumeElapsedSeconds > 0 ? ConsumedMessages / ConsumeElapsedSeconds : 0;
}

internal sealed class TransactionVerificationSnapshot
{
    public required long AcceptedMessages
    {
        get; init;
    }
    public required long CommittedMessages
    {
        get; init;
    }
    public required long AbortedMessages
    {
        get; init;
    }
    public required long DeliveredMessages
    {
        get; init;
    }
    public required long DuplicateMessages
    {
        get; init;
    }
    public required long ShortfallMessages
    {
        get; init;
    }
    public required long LeakedAbortedMessages
    {
        get; init;
    }
    public required long UnexpectedMessages
    {
        get; init;
    }
    public required int MissingSentinelPartitions
    {
        get; init;
    }
    public bool SentinelCommitFailed
    {
        get; init;
    }
    public required List<string> FailureSamples
    {
        get; init;
    }

    public bool IsSuccessful =>
        DuplicateMessages == 0 &&
        ShortfallMessages == 0 &&
        LeakedAbortedMessages == 0 &&
        UnexpectedMessages == 0 &&
        MissingSentinelPartitions == 0 &&
        !SentinelCommitFailed;
}

internal sealed class StressTestResults
{
    public required DateTime RunStartedAtUtc
    {
        get; init;
    }
    public required DateTime RunCompletedAtUtc
    {
        get; init;
    }
    public required string MachineName
    {
        get; init;
    }
    public required int ProcessorCount
    {
        get; init;
    }
    public string? HostCpuModel
    {
        get; init;
    }
    public string? HostL3CacheSize
    {
        get; init;
    }
    public string? PairedClientOrder
    {
        get; init;
    }
    public int? PairedSampleIndex
    {
        get; init;
    }
    public int? PairedSampleCount
    {
        get; init;
    }
    /// <summary>
    /// The CI job within a lane that produced these results when it is not the lane's
    /// main job (for example "variants"); separate jobs run on separate VMs.
    /// </summary>
    public string? LaneJob
    {
        get; init;
    }
    public required List<StressTestResult> Results
    {
        get; init;
    }

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public string ToJson()
    {
        return JsonSerializer.Serialize(this, s_jsonOptions);
    }

    public static StressTestResults? FromJson(string json)
    {
        return JsonSerializer.Deserialize<StressTestResults>(json, s_jsonOptions);
    }

    public async Task SaveAsync(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(filePath, ToJson()).ConfigureAwait(false);
    }

    public static async Task<StressTestResults?> LoadAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            string json = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);
            return FromJson(json);
        }
        catch (JsonException ex)
        {
            Console.WriteLine($"Failed to deserialize results from {filePath}: {ex.Message}");
            return null;
        }
    }
}
