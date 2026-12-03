using System.Text;
using Dekaf.Producer;
using Dekaf.StressTests.Metrics;

namespace Dekaf.StressTests.Reporting;

internal static class MarkdownReporter
{
    private const int MaxTimelineRows = 100;

    public static string Generate(StressTestResults results)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Dekaf Stress Test Results");
        sb.AppendLine();
        sb.AppendLine($"**Run Date:** {results.RunStartedAtUtc:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"**Machine:** {results.MachineName} ({results.ProcessorCount} processors)");
        if (results.HostCpuModel is not null)
        {
            sb.AppendLine($"**Host CPU:** {results.HostCpuModel} (L3 {results.HostL3CacheSize ?? "unknown"})");
        }

        sb.AppendLine($"**Total Duration:** {(results.RunCompletedAtUtc - results.RunStartedAtUtc).TotalMinutes:F1} minutes");
        sb.AppendLine();

        // Group by scenario and broker count, then output throughput + latency + GC
        // together per scenario so related data is easy to compare side-by-side.
        var scenarioGroups = GroupByScenarioAndBrokers(results.Results).ToList();

        foreach (IGrouping<(string Scenario, int BrokerCount), StressTestResult> group in scenarioGroups)
        {
            var groupResults = group.ToList();
            string title = FormatGroupTitle(FormatScenarioTitle(group.Key.Scenario), group.Key.BrokerCount);
            string label = FormatGroupTitle(FormatScenarioLabel(group.Key.Scenario), group.Key.BrokerCount);

            GenerateThroughputTable(sb, title, groupResults);
            foreach (StressTestResult result in groupResults)
            {
                if (result.Outbox is not { } outbox)
                {
                    continue;
                }

                sb.AppendLine($"### EF Outbox Idle - {result.Client}");
                sb.AppendLine();
                sb.AppendLine("| Elapsed | CPU (ms/s) | Allocation (B/s) | Empty probes | Published | Errors |");
                sb.AppendLine("|---------|------------|------------------|--------------|-----------|--------|");
                sb.AppendLine($"| {outbox.Idle.ElapsedSeconds:F2}s | {outbox.Idle.CpuMillisecondsPerSecond:F3} | {outbox.Idle.AllocatedBytesPerSecond:F1} | {outbox.Idle.Operations.Probes} | {outbox.Idle.Operations.Published} | {outbox.Idle.Operations.Errors} |");
                sb.AppendLine();
                sb.AppendLine($"Active phase committed and consumed {outbox.UniqueConsumedMessages:N0} unique records; {outbox.DuplicatePublications:N0} additional at-least-once publications. Idle samples and runtime boundaries are retained in JSON.");
                sb.AppendLine();
            }

            GenerateConnectionScaleTimeline(sb, groupResults, label);
            GenerateProducerRequestDiagnostics(sb, groupResults, label);
            GenerateProducerBudgetTimeline(sb, groupResults, label);
            GenerateConsumerFetchTimeline(sb, groupResults, label);
            GenerateLatencyOutlierTimeline(sb, groupResults, label);

            var transactionalResults = groupResults
                .Where(r => r.TransactionVerification is not null)
                .ToList();
            if (transactionalResults.Count > 0)
            {
                GenerateTransactionVerificationTable(sb, transactionalResults, $"Transaction Verification - {label}");
            }

            var resultsWithLatency = groupResults.Where(r => r.Latency is not null).ToList();
            if (resultsWithLatency.Count > 0)
            {
                GenerateLatencyTable(sb, resultsWithLatency, $"Latency - {label}");
            }

            GenerateGcTable(sb, groupResults, $"GC Statistics - {label}");

            var resultsWithResourceTrends = groupResults.Where(r => r.ResourceTrend is not null).ToList();
            if (resultsWithResourceTrends.Count > 0)
            {
                GenerateResourceTrendTable(sb, resultsWithResourceTrends, $"Resource Trends - {label}");
            }

            var roundTripResults = groupResults
                .Where(r => r.RoundTripValidation is not null)
                .ToList();
            if (roundTripResults.Count > 0)
            {
                GenerateRoundTripValidationTable(sb, roundTripResults, $"Round-Trip Validation - {label}");
            }

            var resultsWithErrorSamples = groupResults
                .Where(r => r.Throughput.ErrorSamples.Count > 0)
                .ToList();
            if (resultsWithErrorSamples.Count > 0)
            {
                GenerateErrorSamplesTable(sb, resultsWithErrorSamples, $"Error Samples - {label}");
            }
        }

        if (results.Results.Any(r => r.Client.Equals("Confluent", StringComparison.OrdinalIgnoreCase)))
        {
            sb.AppendLine("*Confluent.Kafka uses native librdkafka; .NET GC allocation counters exclude unmanaged allocations.*");
            sb.AppendLine();

            if (results.Results.Any(r => r.Scenario.Equals("consumer", StringComparison.OrdinalIgnoreCase)
                    && !r.Client.Equals("Confluent", StringComparison.OrdinalIgnoreCase)))
            {
                sb.AppendLine("*Consumer scenarios: Dekaf's ForHighThroughput preset uses 3 connections per broker (2 fetch paths); librdkafka has a single fetch connection and no knob to match. Recorded as ConsumerConnectionsPerBroker in the JSON results.*");
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static IOrderedEnumerable<IGrouping<(string Scenario, int BrokerCount), StressTestResult>>
        GroupByScenarioAndBrokers(IEnumerable<StressTestResult> results)
    {
        return results
            .GroupBy(r => (r.Scenario, r.BrokerCount))
            .OrderBy(g => g.Key.Scenario)
            .ThenBy(g => g.Key.BrokerCount);
    }

    private static string FormatGroupTitle(string title, int brokerCount)
    {
        return brokerCount > 1 ? $"{title}, {brokerCount} Brokers" : title;
    }

    private static int GetClientColumnWidth(List<StressTestResult> results)
    {
        return Math.Max(9, results.Max(r => r.Client.Length));
    }

    private static void GenerateThroughputTable(StringBuilder sb, string title, List<StressTestResult> results)
    {
        var messageSizes = results.Select(r => r.MessageSizeBytes).Distinct().ToList();
        int clientWidth = GetClientColumnWidth(results);

        foreach (int messageSize in messageSizes)
        {
            var sizeResults = results.Where(r => r.MessageSizeBytes == messageSize).ToList();
            if (sizeResults.Count == 0)
            {
                continue;
            }

            string messageSizeKb = messageSize >= 1024 ? $"{messageSize / 1024.0:F1}KB" : $"{messageSize}B";
            string measurementWindow = sizeResults.Select(r => r.RoundTripSteadySeconds).FirstOrDefault() is { } seconds
                ? $"{seconds}s measured producer window"
                : $"{sizeResults[0].DurationMinutes} minutes";
            sb.AppendLine($"## {title} ({measurementWindow}, {messageSizeKb} messages)");
            sb.AppendLine();
            sb.AppendLine($"| {"Client".PadRight(clientWidth)} | CPU μs/msg | CPU μs/request | Messages/sec | Median msg/s | Drift | Slope %/min | MB/sec | Accepted msg/s | Errors | Standing cores | Comparison Ratio |");
            sb.AppendLine($"|{new string('-', clientWidth + 2)}|------------|----------------|--------------|--------------|-------|-------------|--------|----------------|--------|----------------|------------------|");

            double baseline = sizeResults
                .Where(r => r.Client.Equals("Confluent", StringComparison.OrdinalIgnoreCase))
                .Select(ComparisonMessagesPerSecond)
                .FirstOrDefault();

            if (baseline == 0)
            {
                baseline = sizeResults.Min(ComparisonMessagesPerSecond);
            }

            foreach (StressTestResult result in OrderThroughputResults(sizeResults))
            {
                double rate = result.EffectiveMessagesPerSecond;
                double comparisonRate = ComparisonMessagesPerSecond(result);
                double ratio = baseline > 0 ? comparisonRate / baseline : 1.0;
                string median = result.MedianIntervalMessagesPerSecond is { } medianRate ? medianRate.ToString("N0") : "-";
                string drift = result.IntraRunDriftPercent is { } driftPercent ? $"{driftPercent:+0.0;-0.0;0.0}%" : "-";
                string slope = result.ThroughputSlopePercentPerMinute is { } slopePercent ? $"{slopePercent:+0.00;-0.00;0.00}%" : "-";
                string accepted = result.AcceptedMessagesPerSecond is { } acceptedRate ? acceptedRate.ToString("N0") : "-";
                string cpuPerMessage = result.CpuMicrosPerMessage is { } cpu ? $"{cpu:F2}" : "-";
                string cpuPerRequest = result.CpuMicrosPerRequest is { } requestCpu ? $"{requestCpu:F2}" : "-";
                string standingCores = result.StandingCores is { } cores ? $"{cores:F2}" : "-";
                // Errors column includes broker-side delivery failures so a run that lost
                // accepted messages can never render a clean zero; the "dlv" suffix keeps
                // "client loop broke" distinguishable from "broker rejected accepted messages".
                long deliveryErrors = result.Throughput.TotalDeliveryErrors;
                string errors = deliveryErrors > 0
                    ? $"{result.Throughput.TotalErrors} (+{deliveryErrors} dlv)"
                    : result.Throughput.TotalErrors.ToString()!;
                sb.AppendLine($"| {result.Client.PadRight(clientWidth)} | {cpuPerMessage,10} | {cpuPerRequest,14} | {rate,12:N0} | {median,12} | {drift,7} | {slope,11} | {result.EffectiveMegabytesPerSecond,6:F2} | {accepted,14} | {errors,6} | {standingCores,14} | {ratio:F2}x |");
            }

            sb.AppendLine();

            if (sizeResults.Any(r => r.MedianIntervalMessagesPerSecond is not null))
            {
                sb.AppendLine("*Median msg/s is the median sampled client-side throughput interval; it shows steady-state throughput without letting a short late-run stall dominate the whole-run average.*");
                sb.AppendLine();
                sb.AppendLine("*Rows and Comparison Ratio use Median msg/s when available; older result files without interval samples fall back to Messages/sec.*");
                sb.AppendLine();
            }

            if (sizeResults.Any(r => r.IntraRunDriftPercent is not null))
            {
                sb.AppendLine($"*Drift compares last-third with first-third average throughput. Runs of at least three minutes use one-minute trend windows; shorter runs use raw intervals. Slope is the normalized least-squares trend; steady-state below {StressTestResult.SteadyStatePeakThreshold:P0} of peak or slope below {StressTestResult.SlopePercentPerMinuteThreshold:F0}%/min fails the regression gate.*");
                sb.AppendLine();
            }

            if (sizeResults.Any(r => r.DeliveredMessages is not null))
            {
                sb.AppendLine("*Messages/sec counts broker-confirmed deliveries (end-offset delta). " +
                    "Accepted msg/s is the client-side append rate — a large gap means messages were " +
                    "buffered or dropped without ever reaching the broker. Every producer run fails " +
                    "on an unexplained shortfall between accepted and delivered.*");
                sb.AppendLine();
            }
        }
    }

    private static IOrderedEnumerable<StressTestResult> OrderThroughputResults(List<StressTestResult> results)
    {
        return results
            .OrderByDescending(ComparisonMessagesPerSecond)
            .ThenBy(r => r.CpuMicrosPerMessage ?? double.MaxValue);
    }

    private static void GenerateConnectionScaleTimeline(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ProducerDeliveryDiagnostics?.ConnectionScaleEvents ?? [])
                .Select(scaleEvent => (Result: result, Event: scaleEvent)))
            .OrderBy(row => row.Event.OccurredAtUtc)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        List<(StressTestResult Result, ProducerConnectionScaleDiagnostic Event)> displayedRows = SampleEvenly(rows, MaxTimelineRows);
        int omittedRows = rows.Count - displayedRows.Count;

        sb.AppendLine($"## Connection Scale Timeline - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Event UTC | Broker | Connections | Buffer | Pressure (buffer/send) | Observations / duration | Nearest throughput sample |");
        sb.AppendLine("|--------|-----------|-------:|-------------|-------:|------------------------|-------------------------|---------------------------|");
        foreach ((StressTestResult Result, ProducerConnectionScaleDiagnostic Event) row in displayedRows)
        {
            ThroughputIntervalSample? nearest = row.Result.Throughput.IntervalSamples
                .MinBy(sample => Math.Abs((sample.CapturedAtUtc - row.Event.OccurredAtUtc).TotalMilliseconds));
            string throughput = nearest is null
                ? "-"
                : $"{nearest.ElapsedSeconds:F1}s / {nearest.MessagesPerSecond:N0} msg/s";
            sb.AppendLine(
                $"| {row.Result.Client} | {row.Event.OccurredAtUtc:HH:mm:ss.fff} | " +
                $"{row.Event.BrokerId} | {row.Event.OldConnectionCount}→{row.Event.NewConnectionCount} | " +
                $"{row.Event.BufferUtilization * 100:F0}% | " +
                $"{row.Event.BufferPressureDelta:N0}/{row.Event.SendLoopPressureDelta:N0} | " +
                $"{row.Event.ObservationCount:N0} / {row.Event.ObservedDurationMs / 1000.0:F1}s | {throughput} |");
        }

        if (omittedRows > 0)
        {
            sb.AppendLine($"*{omittedRows:N0} scale event(s) omitted; rows sampled across the full timeline.*");
        }

        sb.AppendLine();
    }

    private static List<T> SampleEvenly<T>(IReadOnlyList<T> rows, int maximumRows)
    {
        if (rows.Count <= maximumRows)
        {
            return [.. rows];
        }

        var sampled = new List<T>(maximumRows);
        for (int i = 0; i < maximumRows; i++)
        {
            int index = (int)Math.Round(i * (rows.Count - 1d) / (maximumRows - 1d));
            sampled.Add(rows[index]);
        }

        return sampled;
    }

    private static void GenerateProducerRequestDiagnostics(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ProducerDeliveryDiagnostics?.BrokerProduceRequests ?? [])
                .Select(diagnostic => (Result: result, Diagnostic: diagnostic)))
            .OrderBy(row => row.Result.Client)
            .ThenBy(row => row.Diagnostic.BrokerId)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## Producer Request Diagnostics - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Broker | Requests | Requests/s | Avg bytes/request |");
        sb.AppendLine("|--------|-------:|---------:|-----------:|------------------:|");
        foreach ((StressTestResult Result, ProducerBrokerRequestDiagnostic Diagnostic) row in rows)
        {
            sb.AppendLine(
                $"| {row.Result.Client} | {row.Diagnostic.BrokerId} | " +
                $"{row.Diagnostic.RequestCount:N0} | {row.Diagnostic.RequestsPerSecond:F2} | " +
                $"{FormatDiagnosticBytes(row.Diagnostic.AverageRequestBytes)} |");
        }

        sb.AppendLine();
        sb.AppendLine("*Average bytes/request is Kafka ProduceRequest body bytes; smaller requests at higher request rates indicate batching fragmentation.*");
        sb.AppendLine();
    }

    private static void GenerateProducerBudgetTimeline(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ProducerDeliveryDiagnostics?.BrokerBudgetSamples ?? [])
                .Select(sample => (Result: result, Sample: sample)))
            .OrderBy(row => row.Sample.CapturedAtUtc)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        List<(StressTestResult Result, ProducerBrokerBudgetDiagnostic Sample)> displayedRows = SampleEvenly(rows, MaxTimelineRows);
        int omittedRows = rows.Count - displayedRows.Count;

        sb.AppendLine($"## Producer Budget Timeline - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Sample UTC | Broker | Budget / unacked | Max rate | Probe success/failure | Admission blocks | Nearest throughput sample |");
        sb.AppendLine("|--------|------------|-------:|------------------|---------:|----------------------:|-----------------:|---------------------------|");
        foreach ((StressTestResult Result, ProducerBrokerBudgetDiagnostic Sample) row in displayedRows)
        {
            ThroughputIntervalSample? nearest = row.Result.Throughput.IntervalSamples
                .MinBy(sample => Math.Abs((sample.CapturedAtUtc - row.Sample.CapturedAtUtc).TotalMilliseconds));
            string throughput = nearest is null
                ? "-"
                : $"{nearest.ElapsedSeconds:F1}s / {nearest.MessagesPerSecond:N0} msg/s";
            sb.AppendLine(
                $"| {row.Result.Client} | {row.Sample.CapturedAtUtc:HH:mm:ss.fff} | {row.Sample.BrokerId} | " +
                $"{row.Sample.BudgetBytes / 1_048_576.0:F1} MiB / {row.Sample.UnackedBytes / 1_048_576.0:F1} MiB | " +
                $"{row.Sample.MaxRateBytesPerSec / 1_000_000.0:F1} MB/s | " +
                $"{row.Sample.CapacityProbeSuccessCount:N0}/{row.Sample.CapacityProbeFailureCount:N0} | " +
                $"{row.Sample.AdmissionBlockCount:N0} | {throughput} |");
        }

        if (omittedRows > 0)
        {
            sb.AppendLine($"*{omittedRows:N0} budget sample(s) omitted; rows sampled across the full timeline.*");
        }

        sb.AppendLine();

        GenerateBudgetProbeTimeline(sb, results, label);
        GenerateAdmissionBlockHistogram(sb, results, label);
    }

    private static void GenerateBudgetProbeTimeline(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ProducerDeliveryDiagnostics?.BudgetProbeEvents ?? [])
                .Select(probeEvent => (Result: result, Event: probeEvent)))
            .OrderBy(row => row.Event.OccurredAtUtc)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        List<(StressTestResult Result, ProducerBudgetProbeDiagnostic Event)> displayedRows = SampleEvenly(rows, MaxTimelineRows);
        sb.AppendLine($"## Producer Budget Probe Events - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | UTC | Broker | Probe | Outcome | Duration | Budget / unacked |");
        sb.AppendLine("|--------|-----|-------:|-------|---------|---------:|------------------|");
        foreach ((StressTestResult Result, ProducerBudgetProbeDiagnostic Event) row in displayedRows)
        {
            sb.AppendLine(
                $"| {row.Result.Client} | {row.Event.OccurredAtUtc:HH:mm:ss.fff} | " +
                $"{row.Event.BrokerId} | {row.Event.ProbeType} | {row.Event.Outcome} | " +
                $"{row.Event.DurationMilliseconds:N0}ms | " +
                $"{row.Event.BudgetBytes / 1_048_576.0:F1} MiB / " +
                $"{row.Event.UnackedBytes / 1_048_576.0:F1} MiB |");
        }

        int omitted = rows.Count - displayedRows.Count;
        if (omitted > 0)
        {
            sb.AppendLine($"*{omitted:N0} probe event(s) omitted; rows sampled across the full timeline.*");
        }

        sb.AppendLine();
    }

    private static void GenerateAdmissionBlockHistogram(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ProducerDeliveryDiagnostics?.BrokerBudgets ?? [])
                .Select(budget => (
                    Budget: budget,
                    Histogram: budget.AdmissionBlockMicrosLog2Histogram ?? []))
                .SelectMany(row => row.Histogram.Select((count, bucket) => (
                    Result: result,
                    row.Budget,
                    Count: count,
                    Bucket: bucket,
                    TopBucket: row.Histogram.Length - 1))))
            .Where(row => row.Count > 0)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## Producer Admission Block Durations - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Broker | Duration bucket | Episodes |");
        sb.AppendLine("|--------|-------:|-----------------|---------:|");
        foreach ((StressTestResult Result, ProducerBrokerBudgetDiagnostic Budget, long Count, int Bucket, int TopBucket) row in rows)
        {
            long lowerMicros = 1L << row.Bucket;
            long? upperMicros = row.Bucket == row.TopBucket
                ? (long?)null
                : 1L << (row.Bucket + 1);
            string bucket = upperMicros is { } upper
                ? $"{lowerMicros / 1_000.0:F3}–{upper / 1_000.0:F3}ms"
                : $"≥{lowerMicros / 1_000.0:F3}ms";
            sb.AppendLine(
                $"| {row.Result.Client} | {row.Budget.BrokerId} | {bucket} | {row.Count:N0} |");
        }

        sb.AppendLine();
    }

    private static void GenerateConsumerFetchTimeline(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.ConsumerFetchDiagnostics?.Samples ?? [])
                .Select(sample => (Result: result, Sample: sample)))
            .OrderBy(row => row.Sample.CapturedAtUtc)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        List<(StressTestResult Result, ConsumerFetchDiagnosticSample Sample)> displayedRows = SampleEvenly(rows, MaxTimelineRows);
        int omittedRows = rows.Count - displayedRows.Count;

        sb.AppendLine($"## Consumer Fetch Timeline - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Interval end UTC | Fetch req/s | Bytes/fetch | Avg fetch RTT | Queues (pending / buffer / total) | Prefetched | Connection reaps | GC delta (0 / 1 / 2) | GC pause | Heap / heaps | GC mode | Nearest throughput |");
        sb.AppendLine("|--------|------------------|------------:|------------:|--------------:|----------------------------------:|-----------:|-----------------:|----------------------:|---------:|--------------:|---------|-------------------:|");
        foreach ((StressTestResult Result, ConsumerFetchDiagnosticSample Sample) row in displayedRows)
        {
            ThroughputIntervalSample? nearest = row.Result.Throughput.IntervalSamples
                .MinBy(sample => Math.Abs((sample.CapturedAtUtc - row.Sample.CapturedAtUtc).TotalMilliseconds));
            string throughput = nearest is null
                ? "-"
                : $"{nearest.ElapsedSeconds:F0}s / {nearest.MessagesPerSecond:N0} msg/s";
            DateTimeOffset intervalStart = row.Sample.CapturedAtUtc.AddSeconds(-row.Sample.IntervalSeconds);
            int reaps = row.Result.ConsumerFetchDiagnostics!.ConnectionReapEvents.Count(reap =>
                reap.OccurredAtUtc > intervalStart && reap.OccurredAtUtc <= row.Sample.CapturedAtUtc);
            string reapSummary = reaps == 0 ? "-" : $"{reaps} reap{(reaps == 1 ? "" : "s")}";
            string gcMode = $"{(row.Sample.ServerGc ? "Server" : "Workstation")} GC; " +
                $"DATAS={(row.Sample.GcDynamicAdaptationMode >= 0 ? row.Sample.GcDynamicAdaptationMode : "?")}";

            sb.AppendLine(
                $"| {row.Result.Client} | {row.Sample.CapturedAtUtc:HH:mm:ss} | " +
                $"{row.Sample.FetchRequestsPerSecond:F2} | {FormatDiagnosticBytes(row.Sample.BytesPerFetch)} | " +
                $"{row.Sample.AverageFetchRttMs:F2}ms | " +
                $"{row.Sample.PendingFetchDepth} / {row.Sample.PrefetchBufferDepth} / {row.Sample.PrefetchDepth} | " +
                $"{FormatDiagnosticBytes(row.Sample.PrefetchedBytes)} | {reapSummary} | " +
                $"{row.Sample.Gen0Collections} / {row.Sample.Gen1Collections} / {row.Sample.Gen2Collections} | " +
                $"{row.Sample.GcPauseDurationMs:F1}ms | " +
                $"{FormatDiagnosticBytes(row.Sample.GcHeapSizeBytes)} / " +
                $"{(row.Sample.GcHeapCount >= 0 ? row.Sample.GcHeapCount : "?")} | " +
                $"{gcMode} | {throughput} |");
        }

        if (omittedRows > 0)
        {
            sb.AppendLine($"*{omittedRows:N0} fetch sample(s) omitted; rows sampled across the full timeline.*");
        }

        sb.AppendLine();
        sb.AppendLine("*Bytes/fetch is consumed message payload bytes divided by completed fetch requests for the interval; queue depths, managed heap size, and active GC heap count are point-in-time samples. GC collection counts and pause time are interval deltas. DATAS is .NET dynamic GC adaptation mode.*");
        sb.AppendLine();
    }

    private static double ComparisonMessagesPerSecond(StressTestResult result)
    {
        return result.MedianIntervalMessagesPerSecond ?? result.EffectiveMessagesPerSecond;
    }

    private static void GenerateLatencyOutlierTimeline(
        StringBuilder sb,
        List<StressTestResult> results,
        string label)
    {
        var rows = results
            .SelectMany(result => (result.Latency?.OutlierSamples ?? [])
                .Select(sample => (Result: result, Sample: sample)))
            .OrderBy(row => row.Sample.StartedAtUtc)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        sb.AppendLine($"## Delivery Latency Outliers - {label}");
        sb.AppendLine();
        sb.AppendLine("| Client | Message | Started UTC | Latency | Correlated signal | Probe windows in stall | Scale events in stall | Throughput interval | GC interval delta |");
        sb.AppendLine("|--------|--------:|-------------|--------:|------------------|------------------------|-----------------------|---------------------|-------------------|");
        foreach ((StressTestResult Result, LatencyOutlierSample Sample) row in rows)
        {
            var scaleEvents = (row.Result.ProducerDeliveryDiagnostics?.ConnectionScaleEvents ?? [])
                .Where(scaleEvent =>
                    scaleEvent.OccurredAtUtc >= row.Sample.StartedAtUtc &&
                    scaleEvent.OccurredAtUtc <= row.Sample.CompletedAtUtc)
                .ToList();
            var probeEvents = (row.Result.ProducerDeliveryDiagnostics?.BudgetProbeEvents ?? [])
                .Where(probeEvent => ProbeOverlaps(probeEvent, row.Sample))
                .ToList();
            List<ThroughputIntervalSample> samples = row.Result.Throughput.IntervalSamples;
            ThroughputIntervalSample? throughputSample = samples.FirstOrDefault(sample => sample.CapturedAtUtc >= row.Sample.CompletedAtUtc)
                ?? samples.MinBy(sample => Math.Abs((sample.CapturedAtUtc - row.Sample.CompletedAtUtc).TotalMilliseconds));
            ThroughputIntervalSample? baselineSample = samples.LastOrDefault(sample => sample.CapturedAtUtc <= row.Sample.StartedAtUtc);
            int gen2Delta = throughputSample is null
                ? 0
                : throughputSample.Gen2Collections - (baselineSample?.Gen2Collections ?? 0);
            double pauseDeltaMs = throughputSample is null
                ? 0
                : Math.Max(0, throughputSample.GcPauseDurationMs - (baselineSample?.GcPauseDurationMs ?? 0));
            string signal = ClassifyLatencyOutlier(
                scaleEvents.Count,
                gen2Delta,
                pauseDeltaMs,
                throughputSample,
                row.Result.MedianIntervalMessagesPerSecond ?? row.Result.Throughput.AverageMessagesPerSecond);
            string scaleSummary = scaleEvents.Count == 0
                ? "-"
                : string.Join(", ", scaleEvents.Select(scaleEvent =>
                    $"{scaleEvent.BrokerId}:{scaleEvent.OldConnectionCount}→{scaleEvent.NewConnectionCount}"));
            string probeSummary = probeEvents.Count == 0
                ? "-"
                : string.Join(", ", probeEvents.Select(probeEvent =>
                    $"{probeEvent.BrokerId}:{probeEvent.ProbeType}/{probeEvent.Outcome}"));
            string throughputSummary = throughputSample is null
                ? "-"
                : $"{throughputSample.ElapsedSeconds:F1}s / {throughputSample.MessagesPerSecond:N0} msg/s";
            string gcSummary = throughputSample is null
                ? "-"
                : $"Gen2 +{gen2Delta:N0} / pause +{pauseDeltaMs:F1}ms";
            string messageIndex = row.Sample.MessageIndex?.ToString("N0") ?? "-";

            sb.AppendLine(
                $"| {row.Result.Client} | {messageIndex} | {row.Sample.StartedAtUtc:HH:mm:ss.fff} | " +
                $"{FormatLatencyUs(row.Sample.LatencyUs).Trim()} | {signal} | {probeSummary} | {scaleSummary} | " +
                $"{throughputSummary} | {gcSummary} |");
        }

        sb.AppendLine();
        sb.AppendLine("*Probe overlap is temporal correlation only. Compare no-probe outliers, admission-block durations, GC, and throughput before attributing a stall.*");
        sb.AppendLine();
        long dropped = results.Sum(result => result.Latency?.DroppedOutlierSamples ?? 0);
        if (dropped > 0)
        {
            sb.AppendLine($"*{dropped:N0} additional latency outlier sample(s) exceeded the bounded diagnostic capacity.*");
            sb.AppendLine();
        }
    }

    private static string ClassifyLatencyOutlier(
        int scaleEventCount,
        int gen2Delta,
        double pauseDeltaMs,
        ThroughputIntervalSample? throughputSample,
        double clientMessagesPerSecond)
    {
        if (scaleEventCount > 0)
        {
            return "connection transition";
        }

        if (gen2Delta > 0 || pauseDeltaMs >= 10)
        {
            return "GC pause";
        }

        if (throughputSample is not null &&
            throughputSample.MessagesPerSecond < clientMessagesPerSecond * 0.5)
        {
            return "throughput collapse";
        }

        return "broker/backlog (no scale or GC event)";
    }

    private static bool ProbeOverlaps(
        ProducerBudgetProbeDiagnostic probeEvent,
        LatencyOutlierSample outlier)
    {
        DateTimeOffset probeEnd = probeEvent.OccurredAtUtc;
        DateTimeOffset probeStart = probeEvent.DurationMilliseconds > 0
            ? probeEnd - TimeSpan.FromMilliseconds(probeEvent.DurationMilliseconds)
            : probeEnd;
        return probeStart <= outlier.CompletedAtUtc && probeEnd >= outlier.StartedAtUtc;
    }

    private static void GenerateLatencyTable(StringBuilder sb, List<StressTestResult> results, string title = "Latency Percentiles")
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | p50      | p95      | p99      | Max      |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|----------|----------|----------|----------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Latency!.P50Us))
        {
            LatencySnapshot latency = result.Latency!;
            sb.AppendLine($"| {result.Client.PadRight(clientWidth)} | {FormatLatencyUs(latency.P50Us)} | {FormatLatencyUs(latency.P95Us)} | {FormatLatencyUs(latency.P99Us)} | {FormatLatencyUs(latency.MaxUs)} |");
        }

        sb.AppendLine();
    }

    private static void GenerateGcTable(StringBuilder sb, List<StressTestResult> results, string title = "GC Statistics")
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | Gen0 | Gen1 | Gen2 | Total Allocated | Alloc/msg |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|------|------|------|-----------------|-----------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Client))
        {
            string allocatedPerMessage = result.AllocatedBytesPerMessage is { } bytes
                ? FormatBytes((long)Math.Round(bytes))
                : "N/A";
            sb.AppendLine($"| {result.Client.PadRight(clientWidth)} | {result.GcStats.Gen0Collections,4} | {result.GcStats.Gen1Collections,4} | {result.GcStats.Gen2Collections,4} | {result.GcStats.FormatAllocatedBytes(),9} | {allocatedPerMessage,9} |");
        }

        sb.AppendLine();
    }

    private static void GenerateTransactionVerificationTable(
        StringBuilder sb,
        List<StressTestResult> results,
        string title)
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | Accepted | Committed | Aborted | Delivered | Duplicates | Shortfall | Aborted leaks | Unexpected | Missing sentinels | Sentinel commit | Status |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|----------|-----------|---------|-----------|------------|-----------|---------------|------------|-------------------|-----------------|--------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Client))
        {
            TransactionVerificationSnapshot verification = result.TransactionVerification!;
            string status = verification.IsSuccessful ? "PASS" : "FAIL";
            sb.AppendLine(
                $"| {result.Client.PadRight(clientWidth)} | {verification.AcceptedMessages,8:N0} | " +
                $"{verification.CommittedMessages,9:N0} | {verification.AbortedMessages,7:N0} | " +
                $"{verification.DeliveredMessages,9:N0} | {verification.DuplicateMessages,10:N0} | " +
                $"{verification.ShortfallMessages,9:N0} | {verification.LeakedAbortedMessages,13:N0} | " +
                $"{verification.UnexpectedMessages,10:N0} | {verification.MissingSentinelPartitions,17:N0} | " +
                $"{(verification.SentinelCommitFailed ? "FAILED" : "OK"),15} | {status} |");
        }

        sb.AppendLine();
        var failureSamples = results
            .SelectMany(r => r.TransactionVerification!.FailureSamples.Select(sample => (r.Client, Sample: sample)))
            .ToList();
        if (failureSamples.Count == 0)
        {
            return;
        }

        sb.AppendLine("**Transaction verification failure samples:**");
        foreach ((string? client, string? sample) in failureSamples)
        {
            sb.AppendLine($"- {client}: {sample}");
        }

        sb.AppendLine();
    }

    private static void GenerateErrorSamplesTable(StringBuilder sb, List<StressTestResult> results, string title)
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | Error # | At | Message Index | Operation | Type | Message |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|---------|----|---------------|-----------|------|---------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Client))
        {
            foreach (ThroughputErrorSample sample in result.Throughput.ErrorSamples)
            {
                string messageIndex = sample.MessageIndex is { } index ? index.ToString("N0") : "-";
                string operation = EscapeTableCell(sample.Operation ?? "-");
                string type = EscapeTableCell(sample.ExceptionType);
                string message = EscapeTableCell(Truncate(sample.Message ?? "-", 180));

                sb.AppendLine(
                    $"| {result.Client.PadRight(clientWidth)} | {sample.ErrorNumber:N0} | " +
                    $"+{sample.ElapsedSeconds:F3}s | {messageIndex} | {operation} | {type} | {message} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("*Full exception details are serialized in the JSON results and printed in the failing CI log.*");
        sb.AppendLine();
    }

    private static void GenerateResourceTrendTable(StringBuilder sb, List<StressTestResult> results, string title)
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | Samples | Working Set MiB/h | GC Heap MiB/h | LOH MiB/h | Produced %/h | Consumed %/h | Consumed | Status |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|---------|-------------------|---------------|-----------|---------------|---------------|----------|--------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Client))
        {
            ResourceTrendAnalysis trend = result.ResourceTrend!.Analysis;
            string consumed = result.ConsumedMessages is { } count ? count.ToString("N0") : "-";
            string status = trend.Passed ? "PASS" : "FAIL";
            sb.AppendLine(
                $"| {result.Client.PadRight(clientWidth)} | {trend.SampleCount,7:N0} | " +
                $"{trend.WorkingSetSlopeMibPerHour,17:N2} | {trend.GcHeapSlopeMibPerHour,13:N2} | " +
                $"{trend.LohSlopeMibPerHour,9:N2} | {trend.ProducedThroughputSlopePercentPerHour,13:N2} | " +
                $"{trend.ConsumedThroughputSlopePercentPerHour,13:N2} | {consumed,8} | {status} |");

            foreach (string failure in trend.Failures)
            {
                sb.AppendLine($"| {new string(' ', clientWidth)} |  |  |  |  |  |  |  | {EscapeTableCell(failure)} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("*Memory slopes use post-warmup linear regression. LOH is sampled separately; LOH collections occur with Gen2 collections.*");
        sb.AppendLine();
    }

    private static void GenerateRoundTripValidationTable(
        StringBuilder sb,
        List<StressTestResult> results,
        string title)
    {
        int clientWidth = GetClientColumnWidth(results);

        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine($"| {"Client".PadRight(clientWidth)} | Produce msg/s | Consume msg/s | Expected | Consumed | Missing | Duplicates | Corrupt | Out of Order | Wrong Partition | Unexpected | Timed Out | Result |");
        sb.AppendLine($"|{new string('-', clientWidth + 2)}|--------------:|--------------:|----------|----------|---------|------------|---------|--------------|-----------------|------------|-----------|--------|");

        foreach (StressTestResult result in results.OrderBy(r => r.Client))
        {
            Scenarios.RoundTripValidationSnapshot validation = result.RoundTripValidation!;
            double? produceRate = result.RoundTripPhases?.ProduceMessagesPerSecond;
            double? consumeRate = result.RoundTripPhases?.ConsumeMessagesPerSecond;
            sb.AppendLine(
                $"| {result.Client.PadRight(clientWidth)} | {produceRate?.ToString("N0") ?? "-",13} | " +
                $"{consumeRate?.ToString("N0") ?? "-",13} | {validation.ExpectedMessages,8:N0} | " +
                $"{validation.ConsumedMessages,8:N0} | {validation.MissingMessages,7:N0} | " +
                $"{validation.DuplicateMessages,10:N0} | {validation.CorruptMessages,7:N0} | " +
                $"{validation.OutOfOrderMessages,12:N0} | {validation.MispartitionedMessages,15:N0} | " +
                $"{validation.UnexpectedMessages,10:N0} | {(validation.TimedOut ? "yes" : "no"),9} | " +
                $"{(validation.IsSuccess ? "PASS" : "FAIL")} |");
        }

        sb.AppendLine();
    }

    private static string FormatScenarioTitle(string scenario)
    {
        return scenario switch
        {
            "producer" => "Producer (Fire-and-Forget) Throughput",
            "producer-idempotent" => "Producer (Fire-and-Forget, Idempotent) Throughput",
            "producer-acks-all" => "Producer (Acks All) Throughput",
            "producer-async" => "Producer (Async) Throughput",
            "producer-async-idempotent" => "Producer (Async, Idempotent) Throughput",
            "producer-transactional" => "Producer (Transactional EOS) Throughput",
            "producer-roundtrip-steady" => "Producer → Consumer Round-Trip Steady-State Throughput",
            "consumer" => "Consumer Throughput",
            "consumer-batch" => "Consumer (Batch) Throughput",
            "consumer-raw" => "Consumer (Raw Bytes) Throughput",
            "consumer-raw-batch" => "Consumer (Raw Batch) Throughput",
            "outbox" => "EF Outbox Active Delivery Throughput",
            "soak" => "Mixed Produce/Consume Soak",
            _ => $"{scenario} Throughput"
        };
    }

    private static string FormatScenarioLabel(string scenario)
    {
        return scenario switch
        {
            "producer" => "Fire-and-Forget",
            "producer-idempotent" => "Fire-and-Forget (Idempotent)",
            "producer-acks-all" => "Acks All",
            "producer-async" => "Async",
            "producer-async-idempotent" => "Async (Idempotent)",
            "producer-transactional" => "Transactional EOS",
            "producer-roundtrip-steady" => "Producer → Consumer Round-Trip Steady State",
            "consumer" => "Consumer",
            "consumer-batch" => "Consumer (Batch)",
            "consumer-raw" => "Consumer (Raw Bytes)",
            "consumer-raw-batch" => "Consumer (Raw Batch)",
            "outbox" => "EF Outbox (Active Delivery)",
            "soak" => "Mixed Soak",
            _ => scenario
        };
    }

    private static string FormatBytes(long numBytes)
    {
        return FormatBytes(numBytes, 2, useBinaryPrefixes: false);
    }

    internal static string FormatDiagnosticBytes(double bytes)
    {
        return FormatBytes(bytes, 1, useBinaryPrefixes: true);
    }

    private static string FormatBytes(double bytes, int decimalPlaces, bool useBinaryPrefixes)
    {
        string format = $"F{decimalPlaces}";
        (double value, string? unit) = bytes switch
        {
            < 1024 => (bytes, "B"),
            < 1024 * 1024 => (bytes / 1024.0, useBinaryPrefixes ? "KiB" : "KB"),
            < 1024 * 1024 * 1024 => (bytes / (1024.0 * 1024), useBinaryPrefixes ? "MiB" : "MB"),
            _ => (bytes / (1024.0 * 1024 * 1024), useBinaryPrefixes ? "GiB" : "GB")
        };
        return unit == "B" ? $"{value:F0} {unit}" : $"{value.ToString(format)} {unit}";
    }

    private static string EscapeTableCell(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("|", "\\|")
            .Replace("\r\n", "<br>")
            .Replace("\n", "<br>")
            .Replace("\r", "<br>");
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : $"{value[..Math.Max(0, maxLength - 3)]}...";
    }

    private static string FormatLatencyUs(double us)
    {
        string formatted = us switch
        {
            < 1 => $"{us:F3}\u03bcs",
            < 10 => $"{us:F2}\u03bcs",
            < 1000 => $"{us:F0}\u03bcs",
            < 1_000_000 => $"{us / 1000.0:F2}ms",
            _ => $"{us / 1_000_000.0:F1}s"
        };

        return formatted.PadRight(9);
    }

    public static async Task WriteToFileAsync(StressTestResults results, string filePath)
    {
        string markdown = Generate(results);
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(filePath, markdown).ConfigureAwait(false);
    }

    public static async Task AppendToGitHubSummaryAsync(StressTestResults results)
    {
        string? summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(summaryPath))
        {
            Console.WriteLine("GITHUB_STEP_SUMMARY not set, skipping summary output");
            return;
        }

        string markdown = Generate(results);
        await File.AppendAllTextAsync(summaryPath, markdown).ConfigureAwait(false);
        Console.WriteLine($"Appended results to GitHub summary: {summaryPath}");
    }
}
