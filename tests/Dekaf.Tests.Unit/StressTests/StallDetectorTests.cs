using System.Collections.Concurrent;
using Dekaf.StressTests.Diagnostics;
using Dekaf.StressTests.Metrics;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class StallDetectorTests
{
    private static readonly TimeSpan s_captureAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_exitAfter = TimeSpan.FromMinutes(5);

    [Test]
    public async Task Observe_BeforeCaptureThreshold_DoesNothing()
    {
        var detector = new StallDetector(s_captureAfter, s_exitAfter);
        detector.Reset(messageCount: 42, TimeSpan.Zero);

        StallAction action = detector.Observe(messageCount: 42, TimeSpan.FromSeconds(29));

        await Assert.That(action).IsEqualTo(StallAction.None);
    }

    [Test]
    public async Task Observe_Stalled_CapturesOnceUntilProgressResumes()
    {
        var detector = new StallDetector(s_captureAfter, s_exitAfter);
        detector.Reset(messageCount: 42, TimeSpan.Zero);

        StallAction first = detector.Observe(messageCount: 42, s_captureAfter);
        StallAction repeated = detector.Observe(messageCount: 42, TimeSpan.FromMinutes(1));
        StallAction resumed = detector.Observe(messageCount: 43, TimeSpan.FromMinutes(2));
        StallAction secondStall = detector.Observe(messageCount: 43, TimeSpan.FromMinutes(2.5));

        await Assert.That(first).IsEqualTo(StallAction.Capture);
        await Assert.That(repeated).IsEqualTo(StallAction.None);
        await Assert.That(resumed).IsEqualTo(StallAction.None);
        await Assert.That(secondStall).IsEqualTo(StallAction.Capture);
    }

    [Test]
    public async Task Observe_AtExitThreshold_CapturesAndExits()
    {
        var detector = new StallDetector(s_captureAfter, s_exitAfter);
        detector.Reset(messageCount: 42, TimeSpan.Zero);
        _ = detector.Observe(messageCount: 42, s_captureAfter);

        StallAction action = detector.Observe(messageCount: 42, s_exitAfter);

        await Assert.That(action).IsEqualTo(StallAction.CaptureAndExit);
    }

    [Test]
    public async Task Observe_FirstObservationAfterExitThreshold_CapturesBeforeExit()
    {
        var detector = new StallDetector(s_captureAfter, s_exitAfter);
        detector.Reset(messageCount: 42, TimeSpan.Zero);

        StallAction capture = detector.Observe(messageCount: 42, s_exitAfter);
        StallAction exit = detector.Observe(messageCount: 42, s_exitAfter);

        await Assert.That(capture).IsEqualTo(StallAction.Capture);
        await Assert.That(exit).IsEqualTo(StallAction.CaptureAndExit);
    }

    [Test]
    public async Task Watchdog_Stall_CapturesThreadStacksBeforeProducerDiagnostics()
    {
        string outputDirectory = CreateOutputDirectory();
        try
        {
            var throughput = new ThroughputTracker();
            var captureOrder = new ConcurrentQueue<string>();
            var producerCaptured = new WatchdogTestSignal();
            var stacksCaptured = new WatchdogTestSignal();
            var unexpectedExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watchdog = new ProgressWatchdog(
                outputDirectory,
                captureAfter: TimeSpan.FromMilliseconds(40),
                // Never reached: a delayed test must not see a fatal capture or exit.
                exitAfter: TimeSpan.FromHours(1),
                pollInterval: TimeSpan.FromMilliseconds(5),
                exitProcess: code => unexpectedExit.TrySetResult(code),
                captureManagedStackReport: () =>
                {
                    captureOrder.Enqueue("stacks");
                    stacksCaptured.Complete();
                    return "test managed stack";
                });
            using (watchdog.Track(
                throughput,
                "Dekaf",
                "producer",
                () =>
                {
                    captureOrder.Enqueue("producer");
                    producerCaptured.Complete();
                    return null;
                }))
            {
                await Task.WhenAll(producerCaptured.WaitAsync(), stacksCaptured.WaitAsync());
            }

            // The callbacks run before their artifacts are written. Disposal lets the worker
            // finish the capture in progress; join it so no artifact is still being written.
            watchdog.Dispose();
            await Assert.That(watchdog.WaitForWorkerExit(Timeout.InfiniteTimeSpan)).IsTrue();
            string diagnosticsDirectory = Path.Combine(outputDirectory, ProgressWatchdog.ArtifactsDirectoryName);
            await Assert.That(Directory.GetFiles(diagnosticsDirectory, "*-stacks.txt").Length).IsEqualTo(1);
            await Assert.That(Directory.GetFiles(diagnosticsDirectory, "*-producer.json").Length).IsEqualTo(1);

            string[] order = captureOrder.ToArray();
            await Assert.That(order.Length).IsEqualTo(2);
            await Assert.That(order[0]).IsEqualTo("stacks");
            await Assert.That(order[1]).IsEqualTo("producer");
            await Assert.That(File.ReadAllText(Directory.GetFiles(diagnosticsDirectory, "*-stacks.txt").Single()))
                .Contains("test managed stack");
            await Assert.That(File.ReadAllText(Directory.GetFiles(diagnosticsDirectory, "*-producer.json").Single()))
                .Contains("producerDeliveryDiagnostics");
            await Assert.That(unexpectedExit.Task.IsCompleted).IsFalse();
        }
        finally
        {
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Watchdog_FatalStall_CapturesStacksBeforeNonZeroExit()
    {
        string outputDirectory = CreateOutputDirectory();
        try
        {
            var exitCode = new WatchdogTestSignal();
            using var watchdog = new ProgressWatchdog(
                outputDirectory,
                captureAfter: TimeSpan.FromMilliseconds(30),
                exitAfter: TimeSpan.FromMilliseconds(80),
                pollInterval: TimeSpan.FromMilliseconds(5),
                exitProcess: exitCode.Complete,
                captureManagedStackReport: () => "test managed stack");
            using IDisposable registration = watchdog.Track(new ThroughputTracker(), "Dekaf", "consumer");

            int actualExitCode = await exitCode.WaitAsync();

            await Assert.That(actualExitCode).IsEqualTo(1);
            // The watchdog writes every fatal artifact before it calls exitProcess.
            string diagnosticsDirectory = Path.Combine(outputDirectory, ProgressWatchdog.ArtifactsDirectoryName);
            await Assert.That(Directory.GetFiles(diagnosticsDirectory, "*-fatal-stacks.txt").Length).IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    private static string CreateOutputDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dekaf-watchdog-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
