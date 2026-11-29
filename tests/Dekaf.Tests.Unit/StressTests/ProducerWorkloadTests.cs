using System.Text.Json;
using Dekaf.Producer;
using Dekaf.StressTests.Diagnostics;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Scenarios;
using NSubstitute;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class ProducerWorkloadTests
{
    // Tests that complete delivery themselves must not race a real drain deadline:
    // under CPU contention the test can resume after any short deadline expires.
    private static readonly TimeSpan s_noDrainDeadline = TimeSpan.FromHours(1);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FinalFireAppend_IsDrainedOrReportsDeadlineBeforeMeasurementStops(bool drainExpires)
    {
        var time = new ManualTimeProvider();
        var duration = TimeSpan.FromMilliseconds(100);
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var throughput = new ThroughputTracker();
            IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
            producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(default(RecordMetadata)));
            producer.FireAsync("test", Arg.Any<string>(), Arg.Any<string>())
                .Returns(_ =>
                {
                    // Expire ingress only after the final append is actually in flight.
                    time.Advance(duration);
                    return new ValueTask(admission.Task);
                });
            int flushes = 0;
            producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                if (Interlocked.Increment(ref flushes) == 1)
                {
                    firstFlush.TrySetResult();
                    return ValueTask.CompletedTask;
                }

                finalFlush.TrySetResult();
                return new ValueTask(finalDelivery.Task);
            });
            Task<ProducerWorkloadResult> run = ProducerWorkload.RunAsync(producer, options, "Dekaf", "producer", throughput, new LatencyTracker(),
                duration, awaitDelivery: false, CancellationToken.None,
                drainTimeout: s_noDrainDeadline, ingressTimeProvider: time);
            try
            {
                await firstFlush.Task;
                admission.TrySetResult();
                await finalFlush.Task;
                await Assert.That(throughput.MessageCount).IsEqualTo(2);
                await Assert.That(run.IsCompleted).IsFalse();
                // An expired final flush faults with the timeout its bounded wait reports.
                // The real drain deadline is covered by DrainTimeout_ReturnsSerializableFailureWithRuntimeSamples.
                if (drainExpires)
                {
                    finalDelivery.TrySetException(new TimeoutException("Controlled final flush timeout"));
                }
                else
                {
                    finalDelivery.TrySetResult();
                }

                ProducerWorkloadResult result = await run;
                await Assert.That(flushes).IsEqualTo(2);
                // The flush timeout and shared drain cancellation can expire in either order.
                await Assert.That(result.Throughput.ErrorSamples.Any(sample =>
                    sample.ExceptionType is "DeliveryDrainTimeout" or "FlushTimeout")).IsEqualTo(drainExpires);
                if (!drainExpires)
                {
                    await Assert.That(result.Throughput.TotalErrors).IsEqualTo(0);
                }

                await Assert.That(result.WorkloadSeconds).IsLessThan(result.Throughput.ElapsedSeconds);
            }
            finally
            {
                admission.TrySetResult();
                finalDelivery.TrySetResult();
                await run;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task FlushTimeout_IsRecordedBeforeDeliveryCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
        producer.FlushAsync(cancellation.Token)
            .Returns(ValueTask.FromException(new TimeoutException("Controlled flush timeout")));
        var throughput = new ThroughputTracker();

        await StressTestHelpers.FlushWithinDeadlineAsync(producer, throughput,
            TimeSpan.FromSeconds(30), cancellation.Token);

        ThroughputSnapshot result = throughput.GetSnapshot();
        await Assert.That(cancellation.IsCancellationRequested).IsFalse();
        await Assert.That(result.TotalErrors).IsEqualTo(1);
        await Assert.That(result.ErrorSamples.Single().ExceptionType).IsEqualTo("FlushTimeout");
    }

    [Test]
    public async Task ConfluentWorkload_WithUndeliveredMessages_FlushesAndRecordsTimeout()
    {
        var time = new ManualTimeProvider();
        var duration = TimeSpan.FromMilliseconds(100);
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
            producer.ProduceAsync("test", Arg.Any<ConfluentKafka.Message<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    time.Advance(duration);
                    return Task.FromResult(new ConfluentKafka.DeliveryResult<string, string>());
                });
            producer.Flush(Arg.Any<TimeSpan>()).Returns(1);
            var drainTimeout = TimeSpan.FromSeconds(30);

            // Finish ingress and delivery explicitly; no deadline expiry is needed to reach Flush.
            ProducerWorkloadResult result = await ProducerWorkload.RunAsync(producer, options, "Confluent", "producer-async",
                new ThroughputTracker(), new LatencyTracker(), duration, awaitDelivery: true,
                CancellationToken.None, drainTimeout: drainTimeout, ingressTimeProvider: time);

            producer.Received(1).Flush(Arg.Is<TimeSpan>(timeout => timeout > TimeSpan.Zero && timeout <= drainTimeout));
            await Assert.That(result.Throughput.TotalErrors).IsEqualTo(1);
            await Assert.That(result.Throughput.ErrorSamples.Single().ExceptionType).IsEqualTo("FlushTimeout");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false, 100)]
    [Arguments(true, 100)]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    // Exercise the real drain deadline without unrelated suite-wide scheduling pressure.
    [NotInParallel]
    public async Task DrainTimeout_ReturnsSerializableFailureWithRuntimeSamples(bool confluent, int drainTimeoutMs)
    {
        var time = new ManualTimeProvider();
        var duration = TimeSpan.FromMilliseconds(100);
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            var throughput = new ThroughputTracker();
            bool flushed = false;
            Task<ProducerWorkloadResult> run;
            if (confluent)
            {
                CancellationToken deliveryToken = CancellationToken.None;
                ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<ConfluentKafka.Message<string, string>>(), Arg.Any<CancellationToken>())
                    .Returns(async call =>
                    {
                        deliveryToken = call.Arg<CancellationToken>();
                        throughput.TakeSample();
                        time.Advance(duration);
                        await Task.Delay(Timeout.InfiniteTimeSpan, deliveryToken);
                        return new ConfluentKafka.DeliveryResult<string, string>();
                    });
                producer.Flush(Arg.Any<TimeSpan>()).Returns(_ =>
                {
                    flushed = true;
                    // Flush returns only after the drain deadline cancels delivery.
                    deliveryToken.WaitHandle.WaitOne();
                    return 1;
                });
                run = ProducerWorkload.RunAsync(producer, options, "Confluent", "producer-async", throughput, new LatencyTracker(),
                    duration, awaitDelivery: true, CancellationToken.None, drainTimeout: TimeSpan.FromMilliseconds(drainTimeoutMs), ingressTimeProvider: time);
            }
            else
            {
                IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call =>
                    {
                        Task<RecordMetadata> pending = WaitForCancellationAsync(call.Arg<CancellationToken>());
                        // Capture before ingress expires: an expired drain can skip FlushAsync.
                        throughput.TakeSample();
                        time.Advance(duration);
                        return new ValueTask<RecordMetadata>(pending);
                    });
                producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(call =>
                {
                    flushed = true;
                    return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>()));
                });
                run = ProducerWorkload.RunAsync(producer, options, "Dekaf", "producer-async", throughput, new LatencyTracker(),
                    duration, awaitDelivery: true, CancellationToken.None, drainTimeout: TimeSpan.FromMilliseconds(drainTimeoutMs), ingressTimeProvider: time);
            }

            ProducerWorkloadResult result = await run;
            await Assert.That(result.Throughput.TotalErrors).IsGreaterThan(0);
            await Assert.That(result.Throughput.ErrorSamples.Any(sample => sample.ExceptionType == "DeliveryDrainTimeout")).IsTrue();
            if (drainTimeoutMs == 0)
            {
                await Assert.That(flushed).IsFalse();
            }

            if (confluent)
            {
                await Assert.That(result.Throughput.ErrorSamples.Any(sample => sample.ExceptionType == "FlushTimeout")).IsEqualTo(flushed);
            }

            string json = JsonSerializer.Serialize(result.Throughput, JsonSerializerOptions.Web);
            using var document = JsonDocument.Parse(json);
            await Assert.That(document.RootElement.GetProperty("runtimeEnd").ValueKind).IsEqualTo(JsonValueKind.Object);
            await Assert.That(document.RootElement.GetProperty("intervalSamples").GetArrayLength()).IsGreaterThan(0);
            await Assert.That(document.RootElement.GetProperty("totalErrors").GetInt64()).IsGreaterThan(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StalledWorkload_ReportsClientAndScenario(bool confluent)
    {
        string client = confluent ? "Confluent" : "Dekaf";
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        var exited = new WatchdogTestSignal();
        using var cancellation = new CancellationTokenSource();
        try
        {
            using var watchdog = new ProgressWatchdog(directory,
                captureAfter: TimeSpan.FromMilliseconds(20), exitAfter: TimeSpan.FromMilliseconds(60),
                pollInterval: TimeSpan.FromMilliseconds(10), exitProcess: exited.Complete,
                captureManagedStackReport: () => "controlled stalled producer");
            Task<ProducerWorkloadResult>? run = null;
            try
            {
                var options = new StressTestOptions
                {
                    BootstrapServers = "unused:9092",
                    Topic = "test",
                    MessageSizeBytes = 1000,
                    DurationMinutes = 1,
                    ProgressWatchdog = watchdog
                };
                if (confluent)
                {
                    ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
                    producer.ProduceAsync("test", Arg.Any<ConfluentKafka.Message<string, string>>(), Arg.Any<CancellationToken>())
                        .Returns(async call =>
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                            return new ConfluentKafka.DeliveryResult<string, string>();
                        });
                    run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", new ThroughputTracker(), new LatencyTracker(),
                        TimeSpan.FromMinutes(1), awaitDelivery: true, cancellation.Token);
                }
                else
                {
                    IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
                    producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                        .Returns(call => new ValueTask<RecordMetadata>(WaitForCancellationAsync(call.Arg<CancellationToken>())));
                    run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", new ThroughputTracker(), new LatencyTracker(),
                        TimeSpan.FromMinutes(1), awaitDelivery: true, cancellation.Token);
                }

                await exited.WaitAsync();
                await Assert.That(watchdog.WaitForWorkerExit(Timeout.InfiniteTimeSpan)).IsTrue();
                string[] artifacts = Directory.GetFiles(Path.Join(directory, ProgressWatchdog.ArtifactsDirectoryName), "*-stacks.txt");
                await Assert.That(artifacts.Length).IsEqualTo(2);
                foreach (string artifact in artifacts)
                {
                    string text = await File.ReadAllTextAsync(artifact);
                    await Assert.That(text).Contains($"Client: {(confluent ? "Confluent" : "Dekaf")}");
                    await Assert.That(text).Contains("Scenario: producer-async-idempotent");
                }
            }
            finally
            {
                cancellation.Cancel();
                if (run is not null)
                {
                    await Assert.That(async () => await run).Throws<OperationCanceledException>();
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<RecordMetadata> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return default;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FireAndForget_StopsIngressAndWaitsForSampledDeliveryAfterFlush(bool confluent)
    {
        var time = new ManualTimeProvider();
        var duration = TimeSpan.FromMilliseconds(100);
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            var throughput = new ThroughputTracker();
            var latency = new LatencyTracker();
            // Reuse a drained warmup histogram. Measurement must clear its samples and rearm its wait.
            latency.Record(6000);
            await latency.WaitForDeliverySamplesAsync();
            var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ProducerWorkloadResult> run;
            Action completeDelivery;
            if (confluent)
            {
                Action<ConfluentKafka.DeliveryReport<string, string>>? deliveryHandler = null;
                ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
                producer.When(p => p.Produce("test", Arg.Any<ConfluentKafka.Message<string, string>>(),
                    Arg.Any<Action<ConfluentKafka.DeliveryReport<string, string>>>())).Do(call =>
                {
                    Action<ConfluentKafka.DeliveryReport<string, string>> handler = call.Arg<Action<ConfluentKafka.DeliveryReport<string, string>>>();
                    if (handler is not null)
                    {
                        deliveryHandler = handler;
                        return;
                    }
                    // Keep unsampled sends under backpressure until ingress expires.
                    time.Advance(duration);
                    throw new ConfluentKafka.ProduceException<string, string>(
                        new ConfluentKafka.Error(ConfluentKafka.ErrorCode.Local_QueueFull),
                        new ConfluentKafka.DeliveryResult<string, string>());
                });
                producer.Flush(Arg.Any<TimeSpan>()).Returns(_ =>
                {
                    flushStarted.TrySetResult();
                    return 0;
                });
                completeDelivery = () => Interlocked.Exchange(ref deliveryHandler, null)?.Invoke(
                    new ConfluentKafka.DeliveryReport<string, string>
                    {
                        Error = new ConfluentKafka.Error(ConfluentKafka.ErrorCode.NoError)
                    });
                run = ProducerWorkload.RunAsync(producer, options, "Confluent", "producer", throughput, latency,
                    duration, awaitDelivery: false, CancellationToken.None, drainTimeout: s_noDrainDeadline, ingressTimeProvider: time);
            }
            else
            {
                var sampledDelivery = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
                var bufferedSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ => new ValueTask<RecordMetadata>(sampledDelivery.Task));
                producer.FireAsync("test", Arg.Any<string>(), Arg.Any<string>())
                    .Returns(_ =>
                    {
                        time.Advance(duration);
                        return new ValueTask(bufferedSend.Task);
                    });
                producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(_ =>
                {
                    bufferedSend.TrySetResult();
                    flushStarted.TrySetResult();
                    return ValueTask.CompletedTask;
                });
                completeDelivery = () => sampledDelivery.TrySetResult(default);
                run = ProducerWorkload.RunAsync(producer, options, "Dekaf", "producer", throughput, latency,
                    duration, awaitDelivery: false, CancellationToken.None, drainTimeout: s_noDrainDeadline, ingressTimeProvider: time);
            }

            try
            {
                await flushStarted.Task;
                await Assert.That(run.IsCompleted).IsFalse();
                completeDelivery();
                ProducerWorkloadResult result = await run;
                await Assert.That(result.Throughput.TotalMessages).IsEqualTo(confluent ? 1 : 2);
                await Assert.That(result.Throughput.TotalErrors).IsEqualTo(0);
                await Assert.That(result.Throughput.TotalDeliveryErrors).IsEqualTo(0);
                await Assert.That(latency.GetSnapshot().Count).IsEqualTo(1);
                await Assert.That(result.WorkloadSeconds).IsLessThan(result.Throughput.ElapsedSeconds);
            }
            finally
            {
                completeDelivery();
                await run;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task AwaitedSend_StopsIngressBeforeFinalDeliveryAndRecordsOutcome(bool confluent, bool fails)
    {
        var time = new ManualTimeProvider();
        var duration = TimeSpan.FromSeconds(1);
        string client = confluent ? "Confluent" : "Dekaf";
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            var throughput = new ThroughputTracker();
            var latency = new LatencyTracker();
            // Reuse a drained warmup histogram. Measurement must clear its samples and rearm its wait.
            latency.Record(6000);
            await latency.WaitForDeliverySamplesAsync();
            var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ProducerWorkloadResult> run;
            Action completeDelivery;
            if (confluent)
            {
                var delivery = new TaskCompletionSource<ConfluentKafka.DeliveryResult<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<ConfluentKafka.Message<string, string>>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        time.Advance(duration);
                        return delivery.Task;
                    });
                producer.Flush(Arg.Any<TimeSpan>()).Returns(_ =>
                {
                    flushStarted.TrySetResult();
                    return 0;
                });
                completeDelivery = () =>
                {
                    if (fails)
                    {
                        delivery.TrySetException(new ConfluentKafka.KafkaException(
                        new ConfluentKafka.Error(ConfluentKafka.ErrorCode.Local_MsgTimedOut)));
                    }
                    else
                    {
                        delivery.TrySetResult(new ConfluentKafka.DeliveryResult<string, string>());
                    }
                };
                run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", throughput, latency,
                    duration, awaitDelivery: true, CancellationToken.None, drainTimeout: s_noDrainDeadline, ingressTimeProvider: time);
            }
            else
            {
                var delivery = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
                IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        time.Advance(duration);
                        return new ValueTask<RecordMetadata>(delivery.Task);
                    });
                producer.FlushAsync(Arg.Any<CancellationToken>()).Returns(_ =>
                {
                    flushStarted.TrySetResult();
                    return ValueTask.CompletedTask;
                });
                completeDelivery = () =>
                {
                    if (fails)
                    {
                        delivery.TrySetException(new Dekaf.Errors.KafkaException("delivery failed"));
                    }
                    else
                    {
                        delivery.TrySetResult(default);
                    }
                };
                run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", throughput, latency,
                    duration, awaitDelivery: true, CancellationToken.None, drainTimeout: s_noDrainDeadline, ingressTimeProvider: time);
            }

            try
            {
                await flushStarted.Task;
                await Assert.That(run.IsCompleted).IsFalse();
                completeDelivery();
                ProducerWorkloadResult result = await run;
                await Assert.That(result.Throughput.TotalMessages).IsEqualTo(fails ? 0 : 1);
                await Assert.That(result.Throughput.TotalErrors).IsEqualTo(fails ? 1 : 0);
                await Assert.That(latency.GetSnapshot().Count).IsEqualTo(fails ? 0 : 1);
                await Assert.That(result.WorkloadSeconds).IsLessThan(result.Throughput.ElapsedSeconds);
            }
            finally
            {
                completeDelivery();
                await run;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnexpectedSendException_FaultsWorkload(bool confluent)
    {
        string client = confluent ? "Confluent" : "Dekaf";
        string directory = Path.Join(Path.GetTempPath(), "dekaf-workload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var watchdog = new ProgressWatchdog(directory);
            var options = new StressTestOptions
            {
                BootstrapServers = "unused:9092",
                Topic = "test",
                DurationMinutes = 1,
                MessageSizeBytes = 1000,
                ProgressWatchdog = watchdog
            };
            var error = new InvalidOperationException("unexpected harness failure");
            Task<ProducerWorkloadResult> run;
            if (confluent)
            {
                ConfluentKafka.IProducer<string, string> producer = Substitute.For<ConfluentKafka.IProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<ConfluentKafka.Message<string, string>>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromException<ConfluentKafka.DeliveryResult<string, string>>(error));
                run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", new ThroughputTracker(), new LatencyTracker(),
                    TimeSpan.FromMinutes(1), awaitDelivery: true, CancellationToken.None);
            }
            else
            {
                IKafkaProducer<string, string> producer = Substitute.For<IKafkaProducer<string, string>>();
                producer.ProduceAsync("test", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ => ValueTask.FromException<RecordMetadata>(error));
                run = ProducerWorkload.RunAsync(producer, options, client, "producer-async-idempotent", new ThroughputTracker(), new LatencyTracker(),
                    TimeSpan.FromMinutes(1), awaitDelivery: true, CancellationToken.None);
            }

            await Assert.That(async () => await run)
                .Throws<InvalidOperationException>();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
