using System.Collections.Concurrent;
using System.Globalization;
using Dekaf.Producer;
using Dekaf.StressTests.Diagnostics;
using Dekaf.StressTests.FaultInjection;
using Dekaf.StressTests.Infrastructure;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.StressTests;

/// <summary>
/// Dekaf Stress Test Runner - Sustained throughput comparison between Dekaf and Confluent.Kafka
///
/// Usage:
///   dotnet run -c Release -- [options]
///
/// Options:
///   --duration &lt;minutes&gt;    Test duration in minutes (default: 5)
///   --message-size &lt;bytes&gt;  Message size in bytes (default: 1000)
///   --scenario &lt;name&gt;       Run specific scenario: producer, producer-idempotent, producer-acks-all, producer-async, producer-async-idempotent, producer-transactional, producer-roundtrip-steady, consumer, consumer-batch, consumer-raw, consumer-raw-batch, consumer-keyed, consumer-follower-recovery, hosted-share, hosted-share-telemetry, outbox, all (default: all)
///   --client &lt;name&gt;         Run specific client: dekaf, confluent, all (default: all)
///   --output &lt;path&gt;         Output directory for results (default: ./results)
///   --brokers &lt;count&gt;      Number of Kafka brokers (default: 1, use 3 for multi-broker)
///   --producer-delivery-diagnostics  Capture Dekaf producer delivery diagnostics on message loss and watchdog stalls
///   --consumer-fetch-diagnostics  Capture Dekaf consumer fetch diagnostics (debug runs only; adds Dekaf-only overhead)
///   --roundtrip-steady-seconds &lt;seconds&gt;  Measured producer duration for producer-roundtrip-steady (default: 60)
///   report --input &lt;path&gt;   Generate report from existing results
///   fault [options]          Run fault-injection correctness suite
///
/// Environment Variables:
///   KAFKA_BOOTSTRAP_SERVERS - Use external Kafka instead of Testcontainers
///
/// Examples:
///   dotnet run -c Release -- --duration 15 --message-size 1000
///   dotnet run -c Release -- --scenario producer --client dekaf --duration 5
///   dotnet run -c Release -- fault --fault-profile network --brokers 1
///   dotnet run -c Release -- report --input ./results
/// </summary>
public static class Program
{
    private const int ConsumerSeedBatchSizeBytes = 16 * 1024;
    private static readonly ConcurrentQueue<Exception> s_unobservedTaskExceptions = new();

    public static async Task<int> Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.WriteLine($"UNHANDLED EXCEPTION: {e.ExceptionObject}");

        // A task exception nobody awaited means a background failure escaped every
        // error path — collected here and escalated to a run failure at the end.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            s_unobservedTaskExceptions.Enqueue(e.Exception);
            e.SetObserved();
        };

        Console.CancelKeyPress += (_, e) => Console.WriteLine("CANCEL KEY PRESSED");

        try
        {
            Console.WriteLine($"Process started at {DateTime.UtcNow:HH:mm:ss.fff} UTC, PID: {Environment.ProcessId}");

            CliOptions options = ParseArgs(args);

            if (options.IsReport)
            {
                return await RunReportAsync(options).ConfigureAwait(false);
            }

            int fixedWorkers = FixedWorkerPool.Initialize(options.OutputPath);
            if (options.IsWorkerPoolCheck)
            {
                if (fixedWorkers == 0)
                {
                    throw new ArgumentException("check-worker-pool requires a positive DEKAF_STRESS_FIXED_WORKER_THREADS value.");
                }
                // Exceed the runtime's default 20-second idle retirement interval.
                Thread.Sleep(TimeSpan.FromSeconds(25));
                FixedWorkerPool.VerifyWorkerCount(fixedWorkers);
                Console.WriteLine($"Fixed worker pool retained {fixedWorkers} workers after 25 seconds idle.");
                return 0;
            }

            if (options.IsFaultInjection)
            {
                int exitCode = await FaultInjectionRunner.RunAsync(new FaultInjectionOptions
                {
                    Profile = options.FaultProfile,
                    BrokerCount = options.Brokers,
                    PartitionCount = options.Partitions,
                    MessageSizeBytes = options.MessageSizeBytes,
                    FaultDuration = TimeSpan.FromSeconds(options.FaultDurationSeconds),
                    MessagesBeforeFault = options.MessagesBeforeFault,
                    MaxMessagesDuringFault = options.MaxMessagesDuringFault,
                    MessagesAfterFault = options.MessagesAfterFault,
                    OutputPath = options.OutputPath,
                    AllowedFailureWindows = options.AllowedFailureWindows
                }).ConfigureAwait(false);

                return CompleteRun(exitCode);
            }

            return await RunStressTestsAsync(options).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Operation was cancelled");
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunStressTestsAsync(CliOptions options)
    {
        if (options.Scenario == "consumer-keyed")
        {
            KeyedConsumerWorkload.Validate(options.KeyedShape, options.Partitions, options.KeyedRecordsPerPartition, options.MessageSizeBytes);
        }

        Console.WriteLine("Dekaf Stress Test Runner");
        Console.WriteLine($"Duration: {options.DurationMinutes} minutes");
        Console.WriteLine($"Message Size: {options.MessageSizeBytes} bytes");
        Console.WriteLine($"Scenario: {options.Scenario}");
        Console.WriteLine($"Client: {options.Client}");
        if (options.Client.Equals("all", StringComparison.OrdinalIgnoreCase) &&
            Environment.GetEnvironmentVariable("STRESS_CLIENT_ORDER") is { Length: > 0 } clientOrder)
        {
            Console.WriteLine($"Client Order: {clientOrder}");
        }

        Console.WriteLine($"Compression: {options.Compression}");
        Console.WriteLine($"Brokers: {options.Brokers}");
        if (options.Scenario.Equals("soak", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(options.SoakUnbounded
                ? "Soak target rate: unbounded"
                : $"Soak target rate: {options.SoakMessagesPerSecond:N0} msg/s");
            Console.WriteLine($"Resource sample interval: {options.ResourceSampleIntervalSeconds:N0} seconds");
        }

        Console.WriteLine($"Producer delivery diagnostics: {(options.EnableProducerDeliveryDiagnostics ? "enabled" : "disabled")}");
        Console.WriteLine($"Consumer fetch diagnostics: {(options.EnableConsumerFetchDiagnostics ? "enabled (adds Dekaf-only overhead)" : "disabled")}");
        Console.WriteLine($"Dekaf client logs: {StressClientLogging.MinimumLevel}+ " +
            $"(set {StressClientLogging.LogLevelEnvironmentVariable}=Debug for verbose diagnostics)");
        Console.WriteLine($"Progress watchdog: stacks at {ProgressWatchdog.DefaultCaptureAfter.TotalSeconds:F0}s; " +
            $"fail at {ProgressWatchdog.DefaultExitAfter.TotalMinutes:F0} minutes");
        if (options.ConnectionsPerBroker > 1)
        {
            Console.WriteLine($"Multi-connection: {options.ConnectionsPerBroker} connections per broker (Dekaf only)");
        }
        // Adaptive scaling is only effective on the single-connection pass; the 3-connection
        // control pass pins its count even when the flag is forwarded to it (see
        // StressTestOptions.AdaptiveConnections below), so the banner mirrors that condition.
        if (options.AdaptiveConnections && options.ConnectionsPerBroker == 1)
        {
            Console.WriteLine("Adaptive connections: Dekaf producer scaling left at the library default (Dekaf only)");
        }
        else if (options.AdaptiveConnections)
        {
            Console.WriteLine("Adaptive connections: requested but pinned for this multi-connection pass");
        }

        Console.WriteLine(new string('-', 50));

        Directory.CreateDirectory(options.OutputPath);
        using var progressWatchdog = new ProgressWatchdog(options.OutputPath);

        bool followerRecovery = options.Scenario == "consumer-follower-recovery";
        await using KafkaEnvironment kafka = await KafkaEnvironment.CreateAsync(options.Brokers,
            enableShareGroups: options.Scenario is "hosted-share" or "hosted-share-telemetry",
            enableFollowerRecovery: followerRecovery, enableTelemetryReceiver: options.Scenario == "hosted-share-telemetry").ConfigureAwait(false);
        List<IStressTestScenario> scenarios = GetScenarios(options);

        string producerTopic = $"stress-producer-{Guid.NewGuid():N}";
        string consumerTopic = $"stress-consumer-{Guid.NewGuid():N}";
        var transactionalTopics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int replicationFactor = Math.Min(options.Brokers, 3);
        var replayTopicConfigs = new Dictionary<string, string>
        {
            ["retention.ms"] = "-1",
            ["retention.bytes"] = "-1"
        };
        await kafka.CreateTopicAsync(producerTopic, options.Partitions, replicationFactor).ConfigureAwait(false);
        foreach (string client in scenarios
                     .Where(scenario => scenario.Name.Equals(
                         "producer-transactional",
                         StringComparison.OrdinalIgnoreCase))
                     .Select(scenario => scenario.Client)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string transactionalTopic =
                $"stress-transactional-{client.ToLowerInvariant()}-{Guid.NewGuid():N}";
            await kafka.CreateTopicAsync(
                transactionalTopic,
                options.Partitions,
                replicationFactor,
                replayTopicConfigs).ConfigureAwait(false);
            transactionalTopics.Add(client, transactionalTopic);
        }
        // Transaction verification reads from earliest after the workload, while consumer
        // scenarios replay their seeded data. Broker retention must not delete either data set.
        if (followerRecovery)
        {
            await kafka.CreateFollowerRecoveryTopicAsync(consumerTopic, options.Partitions, replayTopicConfigs).ConfigureAwait(false);
        }
        else
        {
            await kafka.CreateTopicAsync(
                consumerTopic,
                options.Partitions,
                replicationFactor,
                replayTopicConfigs).ConfigureAwait(false);
        }

        if (options.Scenario is "consumer" or "consumer-batch" or "consumer-raw" or "consumer-raw-batch" or "consumer-follower-recovery" or "all")
        {
            await SeedConsumerTopicAsync(kafka.BootstrapServers, consumerTopic, options).ConfigureAwait(false);
        }

        if (options.Scenario == "consumer-keyed")
        {
            await KeyedConsumerStressTest.SeedAsync(kafka.BootstrapServers, consumerTopic, options.KeyedShape,
                options.Partitions, options.KeyedRecordsPerPartition, options.MessageSizeBytes).ConfigureAwait(false);
        }

        var results = new List<StressTestResult>();
        DateTime runStartedAt = DateTime.UtcNow;

        // Round-trip scenarios get a fresh per-run topic from RunScenarioAsync instead.
        string ResolveScenarioTopic(IStressTestScenario scenario)
        {
            if (scenario.Name.Equals("producer-transactional", StringComparison.OrdinalIgnoreCase))
            {
                return transactionalTopics.TryGetValue(scenario.Client, out string? transactionalTopic)
                    ? transactionalTopic
                    : throw new InvalidOperationException(
                        $"Transactional topic was not created for {scenario.Client}.");
            }

            return UsesProducerTopic(scenario.Name)
                ? producerTopic
                : consumerTopic;
        }

        // The steady round-trip produce phase must fit the broker log dir because its
        // topic disables retention. Budget two-thirds of the CI-declared tmpfs, leaving
        // headroom for estimate error, warmup records, and internal topics; local runs
        // without STRESS_BROKER_TMPFS use the conservative default.
        long roundTripSteadyMaxLogBytes = KafkaEnvironment.BrokerTmpfsSizeBytes is { } tmpfsBytes
            ? tmpfsBytes * 2 / 3
            : StressTestOptions.DefaultRoundTripSteadyMaxLogBytes;

        StressTestOptions BuildTestOptions(IStressTestScenario scenario, int connectionsPerBroker, string topic)
        {
            return new()
            {
                OutputDirectory = options.OutputPath,
                TelemetryReceiverEndpoint = kafka.TelemetryReceiverEndpoint,
                BootstrapServers = kafka.BootstrapServers,
                Topic = topic,
                DurationMinutes = options.DurationMinutes,
                ProducerWarmupSeconds = options.ProducerWarmupSeconds,
                MessageSizeBytes = options.MessageSizeBytes,
                Partitions = options.Partitions,
                KeyedShape = options.KeyedShape,
                KeyedRecordsPerPartition = options.KeyedRecordsPerPartition,
                LingerMs = options.LingerMs,
                BatchSize = options.BatchSize,
                ConsumerSeedBatchSizeBytes = UsesProducerTopic(scenario.Name) ? null : ConsumerSeedBatchSizeBytes,
                Compression = options.Compression,
                BrokerCount = options.Brokers,
                ConnectionsPerBroker = connectionsPerBroker,
                AdaptiveConnections = options.AdaptiveConnections && connectionsPerBroker == 1,
                RoundTripSteadySeconds = options.RoundTripSteadySeconds,
                RoundTripSteadyMaxLogBytes = roundTripSteadyMaxLogBytes,
                EnableProducerDeliveryDiagnostics = options.EnableProducerDeliveryDiagnostics,
                EnableConsumerFetchDiagnostics = options.EnableConsumerFetchDiagnostics,
                ProgressWatchdog = progressWatchdog,
                SoakMessagesPerSecond = options.SoakMessagesPerSecond,
                ResourceSampleIntervalSeconds = options.ResourceSampleIntervalSeconds,
                ResourceTrendThresholds = new ResourceTrendThresholds
                {
                    WarmupMinutes = options.SoakWarmupMinutes,
                    MinimumSampleCount = options.SoakMinimumSamples,
                    MaxWorkingSetSlopeMibPerHour = options.MaxWorkingSetSlopeMibPerHour,
                    MaxGcHeapSlopeMibPerHour = options.MaxGcHeapSlopeMibPerHour,
                    MaxLohSlopeMibPerHour = options.MaxLohSlopeMibPerHour,
                    MaxThroughputDecayPercentPerHour = options.MaxThroughputDecayPercentPerHour
                }
            };
        }

        async Task<StressTestResult> RunScenarioAsync(IStressTestScenario scenario, int connectionsPerBroker)
        {
            if (!IsRoundTripScenario(scenario.Name))
            {
                return await scenario.RunAsync(
                    BuildTestOptions(scenario, connectionsPerBroker, ResolveScenarioTopic(scenario)),
                    CancellationToken.None).ConfigureAwait(false);
            }

            // Round-trip validation must consume every produced byte, so this topic
            // disables retention. The scenario's log-byte budget bounds what lands on
            // disk, and deleting the topic afterwards returns that space before the
            // next client's phase.
            string roundTripTopic = $"stress-roundtrip-{scenario.Client.ToLowerInvariant()}-{Guid.NewGuid():N}";
            await kafka.CreateTopicAsync(roundTripTopic, options.Partitions, replicationFactor, replayTopicConfigs)
                .ConfigureAwait(false);

            try
            {
                return await scenario.RunAsync(
                    BuildTestOptions(scenario, connectionsPerBroker, roundTripTopic),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await kafka.DeleteTopicAsync(roundTripTopic).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A leaked retention-free topic leaves its data on the broker's
                    // fixed-size log dir, so a later round-trip phase may hit its log
                    // budget against less free space. Warn loudly but keep the run:
                    // the remaining scenarios are still valid.
                    Console.WriteLine($"Warning: failed to delete round-trip topic {roundTripTopic}: {ex.Message}");
                }
            }
        }

        if (options.ConnectionsPerBroker == 1)
        {
            // Baseline pass: single connection for fair comparison with Confluent. The
            // Dekaf producer scenarios also pin WithoutAdaptiveConnections() so this stays
            // true under backpressure; the multi-connection pass below measures the
            // parallel-connection advantage separately and labels it "Dekaf (Nconn)".
            foreach (IStressTestScenario scenario in scenarios)
            {
                Console.WriteLine();
                Console.WriteLine($"=== Running: {scenario.Client} {scenario.Name} ===");

                StressTestResult result = await RunScenarioAsync(scenario, connectionsPerBroker: 1).ConfigureAwait(false);
                if (options.AdaptiveConnections && scenario.Client == "Dekaf" && UsesProducerTopic(scenario.Name))
                {
                    result.Client = "Dekaf (adaptive)";
                }

                results.Add(result);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }
        else
        {
            // Multi-connection pass: Dekaf-only producer scenarios with explicit
            // ConnectionsPerBroker to measure parallel TCP connection throughput.
            var multiConnScenarios = scenarios
                .Where(s => s.Client == "Dekaf" && UsesProducerTopic(s.Name))
                .ToList();
            foreach (IStressTestScenario scenario in multiConnScenarios)
            {
                int connectionsPerBroker = scenario.Name.Equals("producer-transactional", StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : options.ConnectionsPerBroker;
                string connectionLabel = connectionsPerBroker > 1 ? $" ({connectionsPerBroker}conn)" : "";
                Console.WriteLine();
                Console.WriteLine($"=== Running: {scenario.Client} {scenario.Name}{connectionLabel} ===");

                StressTestResult result = await RunScenarioAsync(scenario, connectionsPerBroker).ConfigureAwait(false);
                if (connectionsPerBroker > 1)
                {
                    result.Client = $"Dekaf ({connectionsPerBroker}conn)";
                }

                results.Add(result);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }

        DateTime runCompletedAt = DateTime.UtcNow;

        // The consumer and transactional topics disable retention, and 1-broker CI lanes
        // reuse one external broker across harness processes. Each paired sample seeds its
        // own consumer topic, so a leaked one would leave its data on the fixed-size log
        // dir and the next sample's seed could fill it.
        foreach (string replayTopic in transactionalTopics.Values.Append(consumerTopic))
        {
            try
            {
                await kafka.DeleteTopicAsync(replayTopic).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: failed to delete retention-free topic {replayTopic}: {ex.Message}");
            }
        }

        string? pairedClientOrder = options.Client.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? NormalizePairedClientOrder(Environment.GetEnvironmentVariable("STRESS_CLIENT_ORDER"))
            : null;

        var hostCpu = HostCpuInfo.Read();
        string? laneJob = Environment.GetEnvironmentVariable("STRESS_LANE_JOB");
        laneJob = string.IsNullOrWhiteSpace(laneJob) ? null : laneJob.Trim();
        if (laneJob is not null)
        {
            // A separate job's Confluent pass is that VM's control, not a sample of the
            // paired lane's Confluent client; its own label keeps the two from merging.
            foreach (StressTestResult result in results)
            {
                if (result.Client == "Confluent")
                {
                    result.Client = $"Confluent ({laneJob} control)";
                }
            }
        }

        var allResults = new StressTestResults
        {
            RunStartedAtUtc = runStartedAt,
            RunCompletedAtUtc = runCompletedAt,
            MachineName = Environment.MachineName,
            ProcessorCount = Environment.ProcessorCount,
            HostCpuModel = hostCpu.ModelName,
            HostL3CacheSize = hostCpu.L3CacheSize,
            PairedClientOrder = pairedClientOrder,
            PairedSampleIndex = pairedClientOrder is not null
                ? ReadPositiveEnvironmentInteger("STRESS_PAIRED_SAMPLE_INDEX")
                : null,
            PairedSampleCount = pairedClientOrder is not null
                ? ReadPositiveEnvironmentInteger("STRESS_PAIRED_SAMPLE_COUNT")
                : null,
            LaneJob = laneJob,
            Results = results
        };

        string outputDir = options.OutputPath;

        // Broker/connection counts are part of the name so runs of the same
        // client+scenario (e.g. 1-broker vs 3-broker CI matrix jobs, which can start
        // within the same second) never produce identically named files — flattening
        // their outputs into one directory would silently overwrite one.
        string connSuffix = options.ConnectionsPerBroker > 1 ? $"-{options.ConnectionsPerBroker}conn" : "";
        string fileSuffix = options.Scenario != "all" || options.Client != "all"
            ? $"-{options.Client}-{options.Scenario}-{options.Brokers}brokers{connSuffix}-{runStartedAt:yyyyMMdd-HHmmss}"
            : $"-{runStartedAt:yyyyMMdd-HHmmss}";
        string jsonPath = Path.Combine(outputDir, $"stress-test-results{fileSuffix}.json");
        string mdPath = Path.Combine(outputDir, $"stress-test-results{fileSuffix}.md");

        await allResults.SaveAsync(jsonPath).ConfigureAwait(false);
        await MarkdownReporter.WriteToFileAsync(allResults, mdPath).ConfigureAwait(false);
        await MarkdownReporter.AppendToGitHubSummaryAsync(allResults).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"Results saved to: {jsonPath}");
        Console.WriteLine($"Markdown report: {mdPath}");

        Console.WriteLine();
        Console.WriteLine(MarkdownReporter.Generate(allResults));

        bool failed = CheckForFailures(results);
        failed |= CheckForResourceTrendFailures(results);
        return failed ? 1 : 0;
    }

    private static string? NormalizePairedClientOrder(string? clientOrder)
    {
        string? normalized = clientOrder?.ToLowerInvariant();
        return normalized is "dekaf-first" or "confluent-first" ? normalized : null;
    }

    private static int? ReadPositiveEnvironmentInteger(string variableName)
    {
        return int.TryParse(Environment.GetEnvironmentVariable(variableName), out int value) && value > 0
            ? value
            : null;
    }

    private static bool CheckForResourceTrendFailures(List<StressTestResult> results)
    {
        var failures = results
            .Where(result => result.ResourceTrend?.Analysis.Passed == false)
            .ToList();

        if (failures.Count == 0)
        {
            return false;
        }

        Console.WriteLine();
        Console.WriteLine("RESOURCE TREND REGRESSION DETECTED - failing the run:");
        foreach (StressTestResult result in failures)
        {
            Console.WriteLine($"  {result.Client} {result.Scenario} ({result.BrokerCount} broker(s)):");
            foreach (string failure in result.ResourceTrend!.Analysis.Failures)
            {
                Console.WriteLine($"    - {failure}");
            }
        }

        return true;
    }

    private static bool UsesProducerTopic(string scenarioName)
    {
        return scenarioName.StartsWith("producer", StringComparison.OrdinalIgnoreCase) ||
        scenarioName.Equals("soak", StringComparison.OrdinalIgnoreCase) ||
        scenarioName.Equals("outbox", StringComparison.OrdinalIgnoreCase) ||
        scenarioName.Equals("hosted-share", StringComparison.OrdinalIgnoreCase) ||
        scenarioName.Equals("hosted-share-telemetry", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRoundTripScenario(string scenarioName)
    {
        return scenarioName.StartsWith("producer-roundtrip", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Maximum consecutive seconds with zero client progress before the run is failed as
    /// stalled. A healthy broker never starves a producer or consumer for 30 straight
    /// seconds; a stall that long is a hang that happened to recover. Converted to a
    /// sample count via <see cref="StressTestHelpers.SamplerIntervalSeconds"/>.
    /// </summary>
    private const int StallThresholdSeconds = 30;

    private const int StallThresholdSamples = StallThresholdSeconds / StressTestHelpers.SamplerIntervalSeconds;

    /// <summary>
    /// The stress environment (healthy broker, tmpfs logs, no restarts) never justifies a
    /// dropped message, an error, a stall, or a hung shutdown, so all of them fail the run:
    /// - Any loop error (append/consume failures) or delivery error (broker-side failure of
    ///   an accepted message, observed via the producer error metric or delivery reports).
    /// - Undelivered shortfall: accepted minus broker-confirmed delivered minus delivery
    ///   errors for non-transactional runs; committed minus delivered for transactional
    ///   runs, where aborted records are intentionally invisible to read-committed consumers.
    /// - Duplicate delivery in idempotent scenarios (delivered exceeding accepted), which
    ///   means broker-side deduplication of retries is broken. Non-idempotent scenarios
    ///   skip this check because retry duplicates are legitimate there.
    /// - Round-trip checksum, partition, sequence, duplicate, gap, and timeout violations.
    /// - A duration-bounded run that ended measurably earlier than its configured duration
    ///   (a swallowed cancellation or crashed loop would otherwise pass with a fraction of
    ///   the load). Message-bounded round-trip runs are exempt from this duration guard.
    /// - A sustained mid-run stall (see <see cref="StallThresholdSeconds"/>).
    /// - Task exceptions nobody observed, surfaced after a final finalizer sweep.
    /// Results are already saved at this point; the non-zero exit only fails the CI job.
    /// </summary>
    internal static bool CheckForFailures(List<StressTestResult> results)
    {
        bool anyFailure = false;

        void MarkFailure()
        {
            if (!anyFailure)
            {
                Console.WriteLine();
                Console.WriteLine("CORRECTNESS FAILURES DETECTED - failing the run:");
                anyFailure = true;
            }
        }

        foreach (StressTestResult result in results)
        {
            var reasons = new List<string>();
            long errors = result.Throughput.TotalErrors;
            long deliveryErrors = result.Throughput.TotalDeliveryErrors;
            long accepted = result.Throughput.TotalMessages;
            TransactionVerificationSnapshot? transactionVerification = result.TransactionVerification;
            long lost = 0L;

            if (result.GcStats.AllocatedBytes is null)
            {
                reasons.Add("managed allocation measurement unavailable");
            }

            if (errors > 0)
            {
                reasons.Add($"{errors:N0} errors");
            }

            if (deliveryErrors > 0)
            {
                reasons.Add($"{deliveryErrors:N0} delivery errors");
            }

            if (result.DeliveredMessages is { } delivered)
            {
                long expectedDelivered = transactionVerification?.CommittedMessages ?? accepted;
                lost = Math.Max(0, expectedDelivered - delivered - deliveryErrors);
                if (lost > 0)
                {
                    reasons.Add(transactionVerification is null
                        ? $"{lost:N0} undelivered messages"
                        : $"{lost:N0} committed messages undelivered");
                }

                // Idempotent producers rely on broker-side retry deduplication, so any
                // overage means that guarantee is broken.
                if (result.Idempotent && delivered > accepted)
                {
                    reasons.Add($"{delivered - accepted:N0} duplicate deliveries (idempotence violated)");
                }
            }

            if (result.RoundTripValidation is { IsSuccess: false })
            {
                reasons.Add("round-trip validation failed");
            }

            if (StressRunCompletionPolicy.EndedEarly(
                    result.Throughput.ElapsedSeconds + (result.Outbox?.Idle.ElapsedSeconds ?? 0),
                    result.DurationMinutes,
                    isSelfBounded: result.RoundTripSteadySeconds is not null))
            {
                int expectedSeconds = result.DurationMinutes * 60;
                reasons.Add(
                    $"run ended early ({result.Throughput.ElapsedSeconds:N0}s of {expectedSeconds:N0}s)");
            }

            if (result.Scenario == "consumer-keyed" && (result.KeyedConsumer is not { } keyed
                || keyed.CompletedPasses <= 0 || keyed.CompletedRecords != accepted
                || keyed.CompletedRecords != keyed.CompletedPasses * keyed.Partitions * keyed.RecordsPerPartition))
            {
                reasons.Add("keyed consumer replay did not complete every seeded pass");
            }

            if (result.Outbox is { } outbox
                && (!outbox.HasCompleteDuration(result.DurationMinutes, result.Throughput.ElapsedSeconds)
                    || outbox.CommittedMessages != accepted || outbox.UniqueConsumedMessages != accepted
                    || outbox.ActiveOperations.Published != accepted || outbox.ActiveOperations.Errors != 0
                    || outbox.Idle.Operations.Published != 0 || outbox.Idle.Operations.Errors != 0))
            {
                reasons.Add("outbox phases or committed publication/drain counts are incomplete");
            }

            int maxStall = MaxConsecutiveZeroSamples(result.Throughput.MessagesPerSecondSamples);
            if (maxStall >= StallThresholdSamples)
            {
                reasons.Add($"stalled for {maxStall * StressTestHelpers.SamplerIntervalSeconds:N0} consecutive seconds with zero progress");
            }

            if (transactionVerification is { IsSuccessful: false })
            {
                reasons.Add("transaction verification failed");
            }

            if (reasons.Count == 0)
            {
                continue;
            }

            MarkFailure();

            string deliveredText = result.DeliveredMessages is { } d ? d.ToString("N0") : "n/a";
            Console.WriteLine(
                $"  {result.Client} {result.Scenario}: {string.Join("; ", reasons)} " +
                $"[accepted={accepted:N0}, delivered={deliveredText}, " +
                $"errors={errors:N0}, deliveryErrors={deliveryErrors:N0}]");

            if (result.Throughput.ErrorSamples.Count > 0)
            {
                PrintErrorSamples(result.Throughput.ErrorSamples);
            }
            else if (errors > 0 || deliveryErrors > 0)
            {
                Console.WriteLine("    No exception samples captured for these errors.");
            }

            if (lost > 0)
            {
                PrintProducerDeliveryDiagnostics(result.ProducerDeliveryDiagnostics);
            }

            if (transactionVerification is { IsSuccessful: false })
            {
                PrintTransactionVerificationFailure(transactionVerification);
            }

            if (result.RoundTripValidation is { } validation)
            {
                PrintRoundTripValidation(validation);
            }
        }

        return CompleteRun(anyFailure ? 1 : 0) != 0;
    }

    private static int CompleteRun(int exitCode)
    {
        // Drain finalizers so exceptions from abandoned tasks surface before the verdict.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        return EscalateUnobservedTaskExceptions(exitCode, s_unobservedTaskExceptions);
    }

    internal static int EscalateUnobservedTaskExceptions(
        int exitCode,
        IReadOnlyCollection<Exception> exceptions)
    {
        if (exceptions.Count == 0)
        {
            return exitCode;
        }

        Console.WriteLine($"  {exceptions.Count:N0} unobserved task exception(s):");
        int printed = 0;
        foreach (Exception exception in exceptions)
        {
            Console.WriteLine($"    - {exception}");
            if (++printed >= 5)
            {
                Console.WriteLine("    (further exceptions omitted)");
                break;
            }
        }

        return 1;
    }

    private static int MaxConsecutiveZeroSamples(List<double> samples)
    {
        int max = 0;
        int current = 0;
        foreach (double sample in samples)
        {
            current = sample <= 0 ? current + 1 : 0;
            max = Math.Max(max, current);
        }

        return max;
    }

    private static void PrintTransactionVerificationFailure(TransactionVerificationSnapshot verification)
    {
        Console.WriteLine(
            "    Transaction verification: " +
            $"accepted={verification.AcceptedMessages:N0}, " +
            $"committed={verification.CommittedMessages:N0}, " +
            $"aborted={verification.AbortedMessages:N0}, " +
            $"delivered={verification.DeliveredMessages:N0}, " +
            $"duplicates={verification.DuplicateMessages:N0}, " +
            $"shortfall={verification.ShortfallMessages:N0}, " +
            $"leakedAborted={verification.LeakedAbortedMessages:N0}, " +
            $"unexpected={verification.UnexpectedMessages:N0}, " +
            $"missingSentinels={verification.MissingSentinelPartitions:N0}, " +
            $"sentinelCommitFailed={verification.SentinelCommitFailed}");

        foreach (string sample in verification.FailureSamples)
        {
            Console.WriteLine($"      - {sample}");
        }
    }

    private static void PrintRoundTripValidation(RoundTripValidationSnapshot validation)
    {
        Console.WriteLine(
            $"    round-trip: expected={validation.ExpectedMessages:N0}, " +
            $"consumed={validation.ConsumedMessages:N0}, missing={validation.MissingMessages:N0}, " +
            $"duplicates={validation.DuplicateMessages:N0}, corrupt={validation.CorruptMessages:N0}, " +
            $"out-of-order={validation.OutOfOrderMessages:N0}, " +
            $"mispartitioned={validation.MispartitionedMessages:N0}, " +
            $"unexpected={validation.UnexpectedMessages:N0}, timed-out={validation.TimedOut}");
    }

    private static void PrintProducerDeliveryDiagnostics(ProducerDeliveryDiagnosticsSnapshot? snapshot)
    {
        Console.WriteLine("    Producer delivery diagnostics:");
        if (snapshot is null)
        {
            Console.WriteLine("      Not captured. Pass --producer-delivery-diagnostics to enable.");
            return;
        }

        if (!snapshot.DiagnosticsEnabled)
        {
            Console.WriteLine("      Disabled.");
            return;
        }

        Console.WriteLine(
            $"      capturedAtUtc={snapshot.CapturedAtUtc:O} " +
            $"inFlight={snapshot.InFlightBatchCount:N0} batches={snapshot.Batches.Count:N0}");

        foreach (ProducerBrokerBudgetDiagnostic budget in snapshot.BrokerBudgets)
        {
            long completedBlocks = budget.AdmissionBlockMicrosLog2Histogram?.Sum() ?? 0;
            Console.WriteLine(
                $"      broker={budget.BrokerId} admissionBlockEpisodes={completedBlocks:N0} " +
                $"currentAdmissionBlock={budget.CurrentAdmissionBlockMicros / 1_000.0:F3}ms");
        }

        foreach (ProducerBudgetProbeDiagnostic probeEvent in snapshot.BudgetProbeEvents.TakeLast(32))
        {
            Console.WriteLine(
                $"      probe={probeEvent.ProbeType}/{probeEvent.Outcome} " +
                $"broker={probeEvent.BrokerId} at={probeEvent.OccurredAtUtc:O} " +
                $"duration={probeEvent.DurationMilliseconds:N0}ms " +
                $"budget={probeEvent.BudgetBytes:N0} unacked={probeEvent.UnackedBytes:N0}");
        }

        if (snapshot.Batches.Count == 0)
        {
            Console.WriteLine("      No live in-flight batches remained when diagnostics were captured.");
            return;
        }

        foreach (ProducerBatchDeliveryDiagnostic batch in snapshot.Batches)
        {
            Console.WriteLine(
                $"      - {batch.Topic}-{batch.Partition} " +
                $"records={batch.RecordCount:N0} " +
                $"dataSize={batch.DataSize:N0} encodedSize={batch.EncodedSize:N0} " +
                $"state={batch.LifecycleState} trace={batch.Trace} last={batch.LastTouchedBy}");
            Console.WriteLine(
                $"        readyBatchId={batch.ReadyBatchId} recordBatchId={FormatNullableInt(batch.RecordBatchId)} " +
                $"arenaId={FormatNullableInt(batch.ArenaId)} " +
                $"generation={batch.PipelineGeneration}/{batch.CurrentGeneration} " +
                $"stale={batch.IsStale} " +
                $"preSerialized={batch.IsPreSerialized} sendCompleted={batch.IsSendCompleted} " +
                $"doneTaskCompleted={batch.IsDoneTaskCompleted} memoryReleased={batch.IsMemoryReleased} " +
                $"returnedToPool={batch.IsReturnedToPool} inFlightLinked={batch.InFlightLinked}");
        }
    }

    private static string FormatNullableInt(int? value)
    {
        return value?.ToString() ?? "null";
    }

    private static void PrintErrorSamples(List<ThroughputErrorSample> samples)
    {
        Console.WriteLine($"    Error samples (first {samples.Count:N0}):");
        foreach (ThroughputErrorSample sample in samples)
        {
            string messageIndex = sample.MessageIndex is { } index ? index.ToString("N0") : "unknown";
            string operation = string.IsNullOrWhiteSpace(sample.Operation) ? "unknown" : sample.Operation;

            Console.WriteLine(
                $"    - error #{sample.ErrorNumber:N0} at +{sample.ElapsedSeconds:F3}s " +
                $"accepted={sample.AcceptedMessagesAtError:N0} " +
                $"messageIndex={messageIndex} operation={operation}");
            Console.WriteLine($"      {sample.ExceptionType}: {sample.Message}");

            if (!string.IsNullOrWhiteSpace(sample.Details))
            {
                Console.WriteLine("      Details:");
                WriteIndentedBlock(sample.Details, "        ");
            }
        }
    }

    private static void WriteIndentedBlock(string text, string indent)
    {
        foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            Console.WriteLine($"{indent}{line}");
        }
    }

    private static async Task SeedConsumerTopicAsync(string bootstrapServers, string topic, CliOptions options)
    {
        Console.WriteLine($"Seeding consumer topic with messages...");

        string messageValue = new string('x', options.MessageSizeBytes);
        // Consumer scenarios loop over this data set (seek to beginning when drained),
        // so it only needs to be large enough that rewind overhead is negligible.
        int totalMessages = options.SeedMessages;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("stress-seeder")
            .WithAcks(options.Scenario == "consumer-follower-recovery" ? Acks.All : Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithBatchSize(ConsumerSeedBatchSizeBytes)
            .BuildAsync();

        int batchSize = 10_000;
        int batches = totalMessages / batchSize;

        for (int batch = 0; batch < batches; batch++)
        {
            for (int i = 0; i < batchSize; i++)
            {
                int messageIndex = batch * batchSize + i;
                await producer.FireAsync(topic, StressTestHelpers.GetKey(messageIndex), messageValue).ConfigureAwait(false);
            }

            // Flush every batch to avoid overwhelming the buffer with backpressure
            // Each batch is 10K messages × 1KB = 10MB, buffer is 1GB
            await producer.FlushAsync(CancellationToken.None).ConfigureAwait(false);

            if (batch % 10 == 0)
            {
                Console.WriteLine($"  Seeded {(batch + 1) * batchSize:N0} / {totalMessages:N0} messages");
            }
        }

        await producer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine($"  Seeding complete: {totalMessages:N0} messages");
    }

    private static List<IStressTestScenario> GetScenarios(CliOptions options)
    {
        var scenarios = CreateAllScenarios()
            .Where(s => options.Scenario == "all"
                ? !s.Name.Equals("soak", StringComparison.OrdinalIgnoreCase)
                    && !s.Name.Equals("hosted-share", StringComparison.OrdinalIgnoreCase)
                    && !s.Name.Equals("hosted-share-telemetry", StringComparison.OrdinalIgnoreCase)
                    && !s.Name.Equals("outbox", StringComparison.OrdinalIgnoreCase)
                    && !s.Name.Equals("consumer-follower-recovery", StringComparison.OrdinalIgnoreCase)
                    && !s.Name.Equals("consumer-keyed", StringComparison.OrdinalIgnoreCase)
                : s.Name.Equals(options.Scenario, StringComparison.OrdinalIgnoreCase))
            .Where(s => options.Client == "all" || s.Client.Equals(options.Client, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (scenarios.Count == 0)
        {
            throw new ArgumentException(
                $"No stress scenario matched --scenario {options.Scenario} --client {options.Client}.");
        }

        return ApplyClientOrder(scenarios, options.Client);
    }

    internal static IReadOnlyList<IStressTestScenario> CreateAllScenarios()
    {
        return [
            new ProducerStressTest(),
            new ConfluentProducerStressTest(),
            new ProducerIdempotentStressTest(),
            new ConfluentProducerIdempotentStressTest(),
            new ProducerAsyncStressTest(),
            new ConfluentProducerAsyncStressTest(),
            new ProducerAcksAllStressTest(),
            new ConfluentProducerAcksAllStressTest(),
            new ProducerAsyncIdempotentStressTest(),
            new ConfluentProducerAsyncIdempotentStressTest(),
            new TransactionalProducerStressTest(),
            new ConfluentTransactionalProducerStressTest(),
            new ProducerRoundTripStressTest(),
            new ConfluentProducerRoundTripStressTest(),
            new ConsumerStressTest(),
            new KeyedConsumerStressTest(),
            new ConsumerBatchStressTest(),
            new ConsumerRawStressTest(),
            new ConsumerRawBatchStressTest(),
            new ConfluentConsumerStressTest(),
            new SoakStressTest(),
            new HostedShareStressTest(),
            new HostedShareStressTest(telemetryEnabled: true),
            new OutboxStressTest(),
            new ConsumerFollowerRecoveryStressTest()
        ];
    }

    private static List<IStressTestScenario> ApplyClientOrder(List<IStressTestScenario> scenarios, string requestedClient)
    {
        if (!requestedClient.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return scenarios;
        }

        string? clientOrder = Environment.GetEnvironmentVariable("STRESS_CLIENT_ORDER");
        if (!string.Equals(clientOrder, "confluent-first", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(clientOrder, "dekaf-first", StringComparison.OrdinalIgnoreCase))
        {
            return scenarios;
        }

        bool confluentFirst = string.Equals(clientOrder, "confluent-first", StringComparison.OrdinalIgnoreCase);
        return scenarios
            .GroupBy(s => s.Name)
            .SelectMany(group => group.OrderBy(s => ClientOrderIndex(s.Client, confluentFirst)))
            .ToList();
    }

    private static int ClientOrderIndex(string client, bool confluentFirst)
    {
        if (client.Equals("Confluent", StringComparison.OrdinalIgnoreCase))
        {
            return confluentFirst ? 0 : 1;
        }

        if (client.Equals("Dekaf", StringComparison.OrdinalIgnoreCase))
        {
            return confluentFirst ? 1 : 0;
        }

        return 2;
    }

    private static async Task<int> RunReportAsync(CliOptions options)
    {
        Console.WriteLine($"Generating report from: {options.InputPath}");

        string[] jsonFiles = Directory.GetFiles(options.InputPath, "stress-test-results*.json");
        if (jsonFiles.Length == 0)
        {
            Console.WriteLine("No stress-test result JSON files found");
            return 1;
        }

        string latestFile = jsonFiles.OrderByDescending(f => f).First();
        Console.WriteLine($"Using: {latestFile}");

        StressTestResults? results = await StressTestResults.LoadAsync(latestFile).ConfigureAwait(false);
        if (results is null)
        {
            Console.WriteLine("Failed to load results");
            return 1;
        }

        string markdown = MarkdownReporter.Generate(results);
        Console.WriteLine(markdown);

        await MarkdownReporter.AppendToGitHubSummaryAsync(results).ConfigureAwait(false);

        return 0;
    }

    private static CliOptions ParseArgs(string[] args)
    {
        var options = new CliOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();

            switch (arg)
            {
                case "report":
                    options.IsReport = true;
                    break;
                case "fault":
                    options.IsFaultInjection = true;
                    break;
                case "check-worker-pool":
                    options.IsWorkerPoolCheck = true;
                    break;
                case "--duration":
                    options.DurationMinutes = int.Parse(args[++i]);
                    break;
                case "--keyed-shape":
                    options.KeyedShape = args[++i];
                    _ = KeyedConsumerWorkload.KeySize(options.KeyedShape);
                    break;
                case "--keyed-records-per-partition":
                    options.KeyedRecordsPerPartition = ParsePositiveInt(args[++i], arg);
                    break;
                case "--producer-warmup-seconds":
                    options.ProducerWarmupSeconds = ParsePositiveInt(args[++i], "--producer-warmup-seconds");
                    ArgumentOutOfRangeException.ThrowIfLessThan(options.ProducerWarmupSeconds, ProducerWarmup.MinimumSeconds);
                    break;
                case "--message-size":
                    options.MessageSizeBytes = int.Parse(args[++i]);
                    break;
                case "--scenario":
                    options.Scenario = args[++i].ToLowerInvariant();
                    break;
                case "--client":
                    options.Client = args[++i].ToLowerInvariant();
                    break;
                case "--output":
                    options.OutputPath = args[++i];
                    break;
                case "--input":
                    options.InputPath = args[++i];
                    break;
                case "--partitions":
                    options.Partitions = int.Parse(args[++i]);
                    break;
                case "--linger-ms":
                    options.LingerMs = int.Parse(args[++i]);
                    break;
                case "--batch-size":
                    options.BatchSize = int.Parse(args[++i]);
                    break;
                case "--compression":
                    options.Compression = args[++i].ToLowerInvariant();
                    break;
                case "--brokers":
                    options.Brokers = int.Parse(args[++i]);
                    if (options.Brokers < 1)
                    {
                        throw new ArgumentException("--brokers must be at least 1");
                    }

                    break;
                case "--connections-per-broker":
                    options.ConnectionsPerBroker = int.Parse(args[++i]);
                    if (options.ConnectionsPerBroker < 1)
                    {
                        throw new ArgumentException("--connections-per-broker must be at least 1");
                    }

                    break;
                case "--seed-messages":
                    options.SeedMessages = int.Parse(args[++i]);
                    if (options.SeedMessages < 1)
                    {
                        throw new ArgumentException("--seed-messages must be at least 1");
                    }

                    break;
                case "--roundtrip-steady-seconds":
                    options.RoundTripSteadySeconds = ParsePositiveInt(args[++i], "--roundtrip-steady-seconds");
                    break;
                case "--adaptive-connections":
                    options.AdaptiveConnections = true;
                    break;
                case "--producer-delivery-diagnostics":
                    options.EnableProducerDeliveryDiagnostics = true;
                    break;
                case "--consumer-fetch-diagnostics":
                    options.EnableConsumerFetchDiagnostics = true;
                    break;
                case "--fault-profile":
                    options.FaultProfile = args[++i].ToLowerInvariant();
                    break;
                case "--allowed-failure-windows":
                    foreach (string window in args[++i].Split(
                                 ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        options.AllowedFailureWindows.Add(window);
                    }

                    break;
                case "--fault-duration-seconds":
                    options.FaultDurationSeconds = ParsePositiveInt(args[++i], "--fault-duration-seconds");
                    break;
                case "--messages-before-fault":
                    options.MessagesBeforeFault = ParsePositiveInt(args[++i], "--messages-before-fault");
                    break;
                case "--max-messages-during-fault":
                    options.MaxMessagesDuringFault = ParsePositiveInt(args[++i], "--max-messages-during-fault");
                    break;
                case "--messages-after-fault":
                    options.MessagesAfterFault = ParsePositiveInt(args[++i], "--messages-after-fault");
                    break;
                case "--soak-messages-per-second":
                    options.SoakMessagesPerSecond = ParseNonNegativeInt(args[++i], arg);
                    break;
                case "--resource-sample-seconds":
                    options.ResourceSampleIntervalSeconds = ParsePositiveDouble(args[++i], arg);
                    break;
                case "--soak-warmup-minutes":
                    options.SoakWarmupMinutes = ParseNonNegativeDouble(args[++i], arg);
                    break;
                case "--soak-minimum-samples":
                    options.SoakMinimumSamples = ParsePositiveInt(args[++i], arg);
                    if (options.SoakMinimumSamples < 2)
                    {
                        throw new ArgumentException("--soak-minimum-samples must be at least 2");
                    }

                    break;
                case "--max-working-set-slope-mib-per-hour":
                    options.MaxWorkingSetSlopeMibPerHour = ParseNonNegativeDouble(args[++i], arg);
                    break;
                case "--max-gc-heap-slope-mib-per-hour":
                    options.MaxGcHeapSlopeMibPerHour = ParseNonNegativeDouble(args[++i], arg);
                    break;
                case "--max-loh-slope-mib-per-hour":
                    options.MaxLohSlopeMibPerHour = ParseNonNegativeDouble(args[++i], arg);
                    break;
                case "--max-throughput-decay-percent-per-hour":
                    options.MaxThroughputDecayPercentPerHour = ParsePositiveDouble(args[++i], arg);
                    break;
                case "--help":
                case "-h":
                    PrintHelp();
                    Environment.Exit(0);
                    break;
            }
        }

        return options;
    }

    private static int ParsePositiveInt(string value, string optionName)
    {
        int parsed = int.Parse(value, CultureInfo.InvariantCulture);
        if (parsed < 1)
        {
            throw new ArgumentException($"{optionName} must be at least 1");
        }

        return parsed;
    }

    private static int ParseNonNegativeInt(string value, string optionName)
    {
        int parsed = int.Parse(value, CultureInfo.InvariantCulture);
        if (parsed < 0)
        {
            throw new ArgumentException($"{optionName} must be at least 0");
        }

        return parsed;
    }

    private static double ParsePositiveDouble(string value, string option)
    {
        double parsed = double.Parse(value, CultureInfo.InvariantCulture);
        return parsed > 0 && double.IsFinite(parsed)
            ? parsed
            : throw new ArgumentException($"{option} must be finite and greater than zero");
    }

    private static double ParseNonNegativeDouble(string value, string option)
    {
        double parsed = double.Parse(value, CultureInfo.InvariantCulture);
        return parsed >= 0 && double.IsFinite(parsed)
            ? parsed
            : throw new ArgumentException($"{option} must be finite and non-negative");
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
            Dekaf Stress Test Runner

            Usage:
              dotnet run -c Release -- [options]

            Options:
              --duration <minutes>    Test duration in minutes (default: 5)
              --producer-warmup-seconds <n>  Producer and consumer replay workload warmup (default: {ProducerWarmup.DefaultSeconds}; minimum: {ProducerWarmup.MinimumSeconds})
              --message-size <bytes>  Message size in bytes (default: 1000)
              --scenario <name>       Run specific scenario: producer, producer-idempotent, producer-acks-all, producer-async, producer-async-idempotent, producer-transactional, producer-roundtrip-steady, consumer, consumer-batch, consumer-raw, consumer-raw-batch, consumer-keyed, consumer-follower-recovery, hosted-share, hosted-share-telemetry, outbox, soak, all (default: all; all excludes consumer-keyed, hosted-share, hosted-share-telemetry, outbox, consumer-follower-recovery and soak)
              --client <name>         Run specific client: dekaf, confluent, all (default: all)
              --output <path>         Output directory for results (default: ./results)
              --partitions <count>    Number of topic partitions (default: 6)
              --linger-ms <ms>        Producer linger time (default: 5)
              --batch-size <bytes>    Producer batch size (default: 1048576)
              --compression <type>   Compression type: none, lz4, snappy, zstd (default: none)
              --brokers <count>      Number of Kafka brokers (default: 1, use 3 for multi-broker)
              --connections-per-broker <n>  TCP connections per broker (default: 1, pass 3 for multi-connection comparison)
              --adaptive-connections  Keep Dekaf's default adaptive connection scaling (results labelled "Dekaf (adaptive)")
              --keyed-shape <name>    consumer-keyed only: scalar, binary, large-distinct, large-colliding (default: scalar)
              --keyed-records-per-partition <n>  Keyed replay size, multiple of 32 (default: 32768; maximum: 65536)
              --seed-messages <count> Messages pre-seeded into the consumer topic (default: 2000000)
              --producer-delivery-diagnostics  Capture Dekaf producer delivery diagnostics on message loss and watchdog stalls
              --consumer-fetch-diagnostics  Capture Dekaf consumer fetch diagnostics (debug runs only; adds Dekaf-only overhead)
              --soak-messages-per-second <n>   Mixed soak target rate; 0 = unbounded (default: 5000)
              --resource-sample-seconds <n>    Soak resource sample interval (default: 60)
              --soak-warmup-minutes <n>        Samples excluded before trend analysis (default: 60)
              --soak-minimum-samples <n>       Minimum post-warmup trend samples (default: 30)
              --max-working-set-slope-mib-per-hour <n>  Working-set growth limit (default: 8)
              --max-gc-heap-slope-mib-per-hour <n>      GC-heap growth limit (default: 4)
              --max-loh-slope-mib-per-hour <n>          LOH growth limit (default: 4)
              --max-throughput-decay-percent-per-hour <n> Throughput decay limit (default: 5)
              --roundtrip-steady-seconds <seconds>  Measured producer duration for producer-roundtrip-steady (default: 60)
              report --input <path>   Generate report from existing results
              check-worker-pool      Verify configured fixed workers survive 25 seconds idle; no Kafka workload

            Fault injection:
              fault                    Run fault-injection correctness suite
              --fault-profile <name>   network, broker, or all (default: all)
              --allowed-failure-windows <names>  Comma-separated window names that may fail
              --fault-duration-seconds <n>  Active duration of each fault (default: 5)
              --messages-before-fault <n>   Messages produced before activation (default: 2000)
              --max-messages-during-fault <n>  Maximum buffered during active fault (default: 20000)
              --messages-after-fault <n>    Messages proving post-heal recovery (default: 2000)
              --brokers <count>        Fault mode accepts 1 or 3 brokers

            Environment Variables:
              KAFKA_BOOTSTRAP_SERVERS - Use external Kafka instead of Testcontainers
              STRESS_CLIENT_ORDER      - For --client all, run paired clients as dekaf-first or confluent-first
              STRESS_BROKER_CPUSET    - Pin Testcontainers brokers to CPU cores (e.g. "0-5") so the client keeps dedicated cores
              STRESS_BROKER_TMPFS     - Mount broker log dirs on tmpfs of this size (e.g. "6g") so disk I/O never caps ingestion

            Examples:
              dotnet run -c Release -- --duration 15 --message-size 1000
              dotnet run -c Release -- --scenario producer --client dekaf --duration 5
              dotnet run -c Release -- --scenario producer-transactional --client dekaf --duration 15
              dotnet run -c Release -- --scenario soak --client dekaf --duration 1440 --brokers 1
              dotnet run -c Release -- report --input ./results
              dotnet run -c Release -- fault --fault-profile broker --brokers 3
            """);
    }

    private sealed class CliOptions
    {
        public bool IsReport
        {
            get; set;
        }
        public bool IsWorkerPoolCheck
        {
            get; set;
        }
        public bool IsFaultInjection
        {
            get; set;
        }
        public int DurationMinutes
        {
            get; set;
        } = 5;
        public int ProducerWarmupSeconds
        {
            get; set;
        } = ProducerWarmup.DefaultSeconds;
        public int MessageSizeBytes
        {
            get; set;
        } = 1000;
        public string Scenario
        {
            get; set;
        } = "all";
        public string Client
        {
            get; set;
        } = "all";
        public string OutputPath
        {
            get; set;
        } = "./results";
        public string InputPath
        {
            get; set;
        } = "./results";
        public int Partitions
        {
            get; set;
        } = 6;
        public int LingerMs
        {
            get; set;
        } = 5;
        public int BatchSize
        {
            get; set;
        } = 1048576;
        public string Compression
        {
            get; set;
        } = "none";
        public int Brokers
        {
            get; set;
        } = 1;
        public int ConnectionsPerBroker
        {
            get; set;
        } = 1;
        public bool AdaptiveConnections
        {
            get; set;
        }
        public int SeedMessages
        {
            get; set;
        } = 2_000_000;
        public string KeyedShape
        {
            get; set;
        } = "scalar";
        public int KeyedRecordsPerPartition
        {
            get; set;
        } = KeyedConsumerWorkload.DefaultRecordsPerPartition;
        public int RoundTripSteadySeconds
        {
            get; set;
        } = 60;
        public bool EnableProducerDeliveryDiagnostics
        {
            get; set;
        }
        public bool EnableConsumerFetchDiagnostics
        {
            get; set;
        }
        public string FaultProfile
        {
            get; set;
        } = "all";
        public int FaultDurationSeconds
        {
            get; set;
        } = 5;
        public int MessagesBeforeFault
        {
            get; set;
        } = 2_000;
        public int MaxMessagesDuringFault
        {
            get; set;
        } = 20_000;
        public int MessagesAfterFault
        {
            get; set;
        } = 2_000;
        public HashSet<string> AllowedFailureWindows
        {
            get;
        } = new(StringComparer.OrdinalIgnoreCase);
        public int SoakMessagesPerSecond
        {
            get; set;
        } = 5_000;
        public bool SoakUnbounded => SoakMessagesPerSecond == 0;
        public double ResourceSampleIntervalSeconds
        {
            get; set;
        } = 60;
        public double SoakWarmupMinutes
        {
            get; set;
        } = 60;
        public int SoakMinimumSamples
        {
            get; set;
        } = 30;
        public double MaxWorkingSetSlopeMibPerHour
        {
            get; set;
        } = 8;
        public double MaxGcHeapSlopeMibPerHour
        {
            get; set;
        } = 4;
        public double MaxLohSlopeMibPerHour
        {
            get; set;
        } = 4;
        public double MaxThroughputDecayPercentPerHour
        {
            get; set;
        } = 5;
    }
}
