using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.StressTests.Diagnostics;
using Dekaf.StressTests.Metrics;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class ProgressWatchdogTests
{
    [Test]
    // Real watchdog deadlines include artifact capture; keep unrelated tests off its budget.
    [NotInParallel]
    public async Task Track_Stall_CapturesStacksAndProducerDiagnosticsThenExits()
    {
        string outputDirectory = CreateOutputDirectory();
        ProgressWatchdog? watchdog = null;
        IDisposable? registration = null;
        try
        {
            var exited = new WatchdogTestSignal();
            int exitCount = 0;
            int exitThreadId = 0;
            var throughput = new ThroughputTracker();
            throughput.Start();

            watchdog = new ProgressWatchdog(
                outputDirectory,
                captureAfter: TimeSpan.FromMilliseconds(40),
                exitAfter: TimeSpan.FromMilliseconds(500),
                pollInterval: TimeSpan.FromMilliseconds(10),
                exitProcess: code =>
                {
                    Volatile.Write(ref exitThreadId, Environment.CurrentManagedThreadId);
                    Interlocked.Increment(ref exitCount);
                    exited.Complete(code);
                },
                captureManagedStackReport: () => "fake managed stack");
            registration = watchdog.Track(
                throughput,
                "Dekaf",
                "producer",
                () => new ProducerDeliveryDiagnosticsSnapshot
                {
                    DiagnosticsEnabled = true,
                    CapturedAtUtc = DateTimeOffset.UtcNow
                },
                CreateConsumerSnapshot);

            int exitCode = await exited.WaitAsync();
            await Assert.That(Environment.CurrentManagedThreadId).IsNotEqualTo(Volatile.Read(ref exitThreadId));
            await Assert.That(watchdog.WaitForWorkerExit(Timeout.InfiniteTimeSpan)).IsTrue();
            registration.Dispose();
            registration = null;
            watchdog.Dispose();
            watchdog = null;

            await Assert.That(exitCode).IsEqualTo(1);
            await Assert.That(exitCount).IsEqualTo(1);
            string diagnosticsDirectory = GetDiagnosticsDirectory(outputDirectory);
            string[] stackArtifacts = Directory.GetFiles(diagnosticsDirectory, "*-stacks.txt");
            string[] producerArtifacts = Directory.GetFiles(diagnosticsDirectory, "*-producer.json");
            string[] consumerArtifacts = Directory.GetFiles(diagnosticsDirectory, "*-consumer.json");
            await Assert.That(stackArtifacts.Length).IsEqualTo(2);
            await Assert.That(producerArtifacts.Length).IsEqualTo(2);
            await Assert.That(consumerArtifacts.Length).IsEqualTo(2);
            await Assert.That(Directory.GetFiles(outputDirectory, "*.json")).IsEmpty();
            await Assert.That(await File.ReadAllTextAsync(stackArtifacts[0])).Contains("fake managed stack");
            await Assert.That(await File.ReadAllTextAsync(producerArtifacts[0])).Contains("\"diagnosticsEnabled\": true");
            string consumerJson = await File.ReadAllTextAsync(consumerArtifacts[0]);
            await Assert.That(consumerJson).Contains("\"fetchPositions\"");
            await Assert.That(consumerJson).Contains("\"prefetchedBytes\": 1024");
            await Assert.That(consumerJson).Contains("\"fetchBufferEpoch\": 7");
        }
        finally
        {
            registration?.Dispose();
            watchdog?.Dispose();
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Track_FatalStall_ExitsWhenStackCaptureFails()
    {
        string outputDirectory = CreateOutputDirectory();
        ProgressWatchdog? watchdog = null;
        IDisposable? registration = null;
        try
        {
            var exited = new WatchdogTestSignal();
            var throughput = new ThroughputTracker();
            throughput.Start();

            watchdog = new ProgressWatchdog(
                outputDirectory,
                captureAfter: TimeSpan.FromMilliseconds(20),
                exitAfter: TimeSpan.FromMilliseconds(60),
                pollInterval: TimeSpan.FromMilliseconds(10),
                exitProcess: exited.Complete,
                captureManagedStackReport: () => throw new InvalidOperationException("capture unavailable"));
            registration = watchdog.Track(throughput, "Dekaf", "consumer");

            int exitCode = await exited.WaitAsync();
            registration.Dispose();
            registration = null;
            watchdog.Dispose();
            watchdog = null;

            await Assert.That(exitCode).IsEqualTo(1);
            string fatalArtifact = Directory.GetFiles(
                GetDiagnosticsDirectory(outputDirectory),
                "*-fatal-stacks.txt").Single();
            await Assert.That(await File.ReadAllTextAsync(fatalArtifact)).Contains("capture unavailable");
        }
        finally
        {
            registration?.Dispose();
            watchdog?.Dispose();
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Track_FatalStall_ExitsWhenProducerDiagnosticsBlocks()
    {
        string outputDirectory = CreateOutputDirectory();
        using var releaseCapture = new ManualResetEventSlim(initialState: false);
        using var capturesCompleted = new CountdownEvent(initialCount: 2);
        ProgressWatchdog? watchdog = null;
        IDisposable? registration = null;
        try
        {
            var exited = new WatchdogTestSignal();
            var throughput = new ThroughputTracker();
            throughput.Start();

            watchdog = new ProgressWatchdog(
                outputDirectory,
                captureAfter: TimeSpan.FromMilliseconds(20),
                exitAfter: TimeSpan.FromMilliseconds(100),
                pollInterval: TimeSpan.FromMilliseconds(10),
                exitProcess: exited.Complete,
                captureManagedStackReport: () => "fake managed stack",
                producerDiagnosticsTimeout: TimeSpan.FromMilliseconds(30));
            registration = watchdog.Track(
                throughput,
                "Dekaf",
                "producer",
                () =>
                {
                    releaseCapture.Wait();
                    capturesCompleted.Signal();
                    return null;
                });

            int exitCode = await exited.WaitAsync();
            registration.Dispose();
            registration = null;
            releaseCapture.Set();
            capturesCompleted.Wait();
            watchdog.Dispose();
            watchdog = null;

            await Assert.That(exitCode).IsEqualTo(1);
            string diagnosticsDirectory = GetDiagnosticsDirectory(outputDirectory);
            string fatalStackArtifact = Directory.GetFiles(diagnosticsDirectory, "*-fatal-stacks.txt").Single();
            string fatalProducerArtifact = Directory.GetFiles(diagnosticsDirectory, "*-fatal-producer.json").Single();
            await Assert.That(await File.ReadAllTextAsync(fatalStackArtifact)).Contains("fake managed stack");
            await Assert.That(await File.ReadAllTextAsync(fatalProducerArtifact)).Contains("timed out");
        }
        finally
        {
            registration?.Dispose();
            releaseCapture.Set();
            bool capturesStopped = capturesCompleted.Wait(TimeSpan.FromSeconds(5));
            watchdog?.Dispose();
            if (capturesStopped)
            {
                Directory.Delete(outputDirectory, recursive: true);
            }
        }
    }

    [Test]
    public void Track_SequentialPhases_ReusesWatchdog()
    {
        string outputDirectory = CreateOutputDirectory();
        ProgressWatchdog? watchdog = null;
        try
        {
            watchdog = new ProgressWatchdog(outputDirectory);
            var produceProgress = new ThroughputTracker();
            var consumeProgress = new ThroughputTracker();

            using (watchdog.Track(produceProgress, "Dekaf", "producer-roundtrip"))
            {
            }

            using (watchdog.Track(consumeProgress, "Dekaf", "producer-roundtrip-consume"))
            {
            }

            watchdog.Dispose();
            watchdog = null;
        }
        finally
        {
            watchdog?.Dispose();
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    private static string CreateOutputDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dekaf-watchdog-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string GetDiagnosticsDirectory(string outputDirectory)
    {
        return Path.Combine(outputDirectory, ProgressWatchdog.ArtifactsDirectoryName);
    }

    private static ConsumerDiagnosticSnapshot CreateConsumerSnapshot()
    {
        return new()
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            FetchPositions = [new ConsumerPartitionOffsetDiagnostic("topic", 0, 42)],
            Assignment = [new ConsumerTopicPartitionDiagnostic("topic", 0)],
            PrefetchedBytes = 1_024,
            PendingFetchDepth = 1,
            PrefetchBufferDepth = 2,
            PrefetchDepth = 3,
            PendingRevocations = [new ConsumerTopicPartitionDiagnostic("topic", 1)],
            PendingRevocationMarkerPresent = true,
            PendingRevocationClearPending = true,
            PendingDivergingEpochResets = [],
            FetchBufferEpoch = 7,
            MinimumFetchBufferEpoch = 6,
            MinimumFetchBufferEpochsByPartition = [new ConsumerPartitionEpochDiagnostic("topic", 0, 6)],
            AdaptivePartitionFetchBytes = 1_048_576,
            AdaptiveFetchMaxBytes = 50_000_000
        };
    }
}
