using System.Diagnostics;
using Dekaf.Producer;
using Dekaf.StressTests.Metrics;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.StressTests.Scenarios;

/// <summary>The same load loop and observers run during warmup and measurement.</summary>
internal static class ProducerWorkload
{
    internal static Task<ProducerWorkloadResult> RunAsync(
        IKafkaProducer<string, string> producer, StressTestOptions options, string client, string scenario,
        ThroughputTracker throughput, LatencyTracker latency, TimeSpan duration,
        bool awaitDelivery, CancellationToken cancellationToken, TimeSpan? drainTimeout = null,
        TimeProvider? ingressTimeProvider = null)
    {
        return MeasureAsync(options, throughput, latency, duration, client, scenario,
            (ingress, delivery) => ProduceDekafAsync(producer, options, throughput, latency, awaitDelivery, ingress, delivery),
            (timeout, token) => StressTestHelpers.FlushWithinDeadlineAsync(producer, throughput, timeout, token),
            !awaitDelivery, drainTimeout ?? StressTestHelpers.OperationTimeout, cancellationToken,
            () => StressTestHelpers.CaptureProducerDeliveryDiagnostics(producer, options), ingressTimeProvider);
    }

    // Separate overloads keep calls to each client direct inside the loop. Delegates below
    // run once per load phase, never once per message.
    private static async Task ProduceDekafAsync(
        IKafkaProducer<string, string> producer, StressTestOptions options,
        ThroughputTracker throughput, LatencyTracker latency, bool awaitDelivery,
        CancellationToken token, CancellationToken deliveryToken)
    {
        string value = new string('x', options.MessageSizeBytes);
        long index = 0L;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (awaitDelivery)
                {
                    long started = Stopwatch.GetTimestamp();
                    await producer.ProduceAsync(options.Topic, StressTestHelpers.GetKey(index), value, deliveryToken).ConfigureAwait(false);
                    latency.RecordTicks(Stopwatch.GetTimestamp() - started);
                }
                else if (index % StressTestHelpers.LatencySampleInterval == 0)
                {
                    StressTestHelpers.SampleDeliveryLatency(producer, options.Topic,
                        StressTestHelpers.GetKey(index), value, latency, throughput, index);
                }
                else
                {
                    await producer.FireAsync(options.Topic, StressTestHelpers.GetKey(index), value).ConfigureAwait(false);
                }

                throughput.RecordMessage(options.MessageSizeBytes);
                index++;
                if (index % 100_000 == 0)
                {
                    await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is Dekaf.Errors.KafkaException or TimeoutException)
            {
                // Expected client failures remain visible in the result. Harness bugs
                // and unexpected runtime failures must fault the workload instead.
                throughput.RecordError(error, "Produce loop", index);
            }
        }
    }

    internal static Task<ProducerWorkloadResult> RunAsync(
        ConfluentKafka.IProducer<string, string> producer, StressTestOptions options, string client, string scenario,
        ThroughputTracker throughput, LatencyTracker latency, TimeSpan duration,
        bool awaitDelivery, CancellationToken cancellationToken, TimeSpan? drainTimeout = null,
        TimeProvider? ingressTimeProvider = null)
    {
        return MeasureAsync(options, throughput, latency, duration, client, scenario,
            (ingress, delivery) => ProduceConfluentAsync(producer, options, throughput, latency, awaitDelivery, ingress, delivery),
            (timeout, _) =>
            {
                ConfluentStressTestHelpers.FlushWithTimeout(producer, throughput, timeout);
                return Task.CompletedTask;
            },
            !awaitDelivery, drainTimeout ?? StressTestHelpers.OperationTimeout, cancellationToken,
            ingressTimeProvider: ingressTimeProvider);
    }

    private static async Task ProduceConfluentAsync(
        ConfluentKafka.IProducer<string, string> producer, StressTestOptions options,
        ThroughputTracker throughput, LatencyTracker latency, bool awaitDelivery,
        CancellationToken token, CancellationToken deliveryToken)
    {
        string value = new string('x', options.MessageSizeBytes);
        // One reused envelope for the unsampled fire-and-forget path: without a delivery
        // handler librdkafka copies key and value during Produce, so nothing retains the
        // envelope (#5041). Awaited and latency-sampled sends still get a fresh message.
        var envelope = new ConfluentKafka.Message<string, string>
        {
            Value = value
        };
        long index = 0L;
        while (!token.IsCancellationRequested)
        {
            try
            {
                string key = StressTestHelpers.GetKey(index);
                if (awaitDelivery)
                {
                    long started = Stopwatch.GetTimestamp();
                    await producer.ProduceAsync(options.Topic, CreateMessage(key, value), deliveryToken).ConfigureAwait(false);
                    latency.RecordTicks(Stopwatch.GetTimestamp() - started);
                }
                else if (index % StressTestHelpers.LatencySampleInterval == 0)
                {
                    ConfluentStressTestHelpers.SampleDeliveryLatency(producer, options.Topic, CreateMessage(key, value),
                        latency, throughput, token, index);
                }
                else
                {
                    envelope.Key = key;
                    ConfluentStressTestHelpers.ProduceWithBackpressure(producer, options.Topic, envelope, null, token);
                }

                throughput.RecordMessage(options.MessageSizeBytes);
                index++;
                if (index % 100_000 == 0)
                {
                    await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is ConfluentKafka.KafkaException or TimeoutException)
            {
                throughput.RecordError(error, "Produce loop", index);
            }
        }
    }

    private static ConfluentKafka.Message<string, string> CreateMessage(string key, string value)
    {
        return new()
        {
            Key = key,
            Value = value
        };
    }

    private static async Task<ProducerWorkloadResult> MeasureAsync(
        StressTestOptions options, ThroughputTracker throughput, LatencyTracker latency, TimeSpan duration, string client, string scenario,
        Func<CancellationToken, CancellationToken, Task> produce, Func<TimeSpan, CancellationToken, Task> drain,
        bool flushAfterAdmission, TimeSpan drainTimeout, CancellationToken cancellationToken,
        Func<ProducerDeliveryDiagnosticsSnapshot?>? captureProducerDiagnostics = null,
        TimeProvider? ingressTimeProvider = null)
    {
        if (throughput.Warmup is not null)
        {
            // profile-stress-test.sh anchors trace windows to this measured-phase marker.
            Console.WriteLine($"  Running {client} {scenario} stress test for {options.DurationMinutes} minutes...");
        }

        latency.Reset();
        using var gc = new GcStats();
        using var ingress = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var sampling = new CancellationTokenSource();
        throughput.Start();
        // Tests control only ingress expiry; measurements and delivery deadlines
        // retain their real clocks. Normal runs use the system monotonic clock.
        Task stopIngress = StopIngressAsync(ingress, duration, ingressTimeProvider ?? TimeProvider.System);
        using IDisposable watchdog = options.ProgressWatchdog.Track(throughput, client, scenario, captureProducerDiagnostics);
        Task sampler = StressTestHelpers.RunSamplerAsync(throughput, sampling.Token);
        Task resources = StressTestHelpers.RunResourceMonitorAsync(sampling.Token);
        // Report from a timer so slow or stalled admission still emits throughput updates.
        var progress = new PeriodicProgressReporter(throughput);
        Task reporting = StressTestHelpers.RunPeriodicAsync(TimeSpan.FromSeconds(10), progress.RecordMessage, sampling.Token);
        Task producing = produce(ingress.Token, delivery.Token);
        double workloadSeconds;
        try
        {
            try
            {
                await producing.WaitAsync(ingress.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ingress.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Stop admission at the deadline, then observe the final in-flight send.
                // Canceling ProduceAsync here could hide a message already appended.
            }

            workloadSeconds = throughput.Elapsed.TotalSeconds;
            long drainStarted = Stopwatch.GetTimestamp();
            delivery.CancelAfter(drainTimeout);
            try
            {
                // The first flush can release buffer admission. A final FireAsync may
                // append after it returns, so drain again once ingress has fully exited.
                await FlushRemainingAsync().ConfigureAwait(false);
                await producing.WaitAsync(delivery.Token).ConfigureAwait(false);
                if (flushAfterAdmission)
                {
                    await FlushRemainingAsync().ConfigureAwait(false);
                }

                await latency.WaitForDeliverySamplesAsync().WaitAsync(delivery.Token).ConfigureAwait(false);
                delivery.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (delivery.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Preserve timeout counters and runtime samples in an explicitly failed
                // result. Caller cancellation still propagates; it is not a drain timeout.
                throughput.RecordError("DeliveryDrainTimeout", "Producer delivery drain exceeded its deadline", "Delivery drain");
            }

            Task FlushRemainingAsync()
            {
                TimeSpan remaining = drainTimeout - Stopwatch.GetElapsedTime(drainStarted);
                if (remaining <= TimeSpan.Zero)
                {
                    delivery.Cancel();
                }

                delivery.Token.ThrowIfCancellationRequested();
                return drain(remaining, delivery.Token);
            }
        }
        finally
        {
            ingress.Cancel();
            delivery.Cancel();
            // A producer ignoring cancellation may finish after a failed drain. Observe
            // that failure without holding up the bounded phase or retaining a task list.
            if (!producing.IsCompletedSuccessfully)
            {
                _ = producing.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            sampling.Cancel();
            await stopIngress.ConfigureAwait(false);
            await Task.WhenAll(sampler, resources, reporting).ConfigureAwait(false);
            throughput.Stop();
            gc.Capture();
        }

        return new ProducerWorkloadResult(workloadSeconds, throughput.GetSnapshot(), gc.ToSnapshot());
    }

    // Timer callbacks can arrive slightly before their nominal duration. Recheck an
    // elapsed monotonic clock instead of counting an early timer as full workload warmup.
    internal static async Task StopIngressAsync(CancellationTokenSource ingress, TimeSpan duration, TimeProvider timeProvider)
    {
        long started = timeProvider.GetTimestamp();
        try
        {
            while (!ingress.IsCancellationRequested)
            {
                TimeSpan remaining = duration - timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                TimeSpan delay = remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining;
                await Task.Delay(delay, timeProvider, ingress.Token).ConfigureAwait(false);
            }

            ingress.Cancel();
        }
        catch (OperationCanceledException) when (ingress.IsCancellationRequested)
        {
            // Phase cleanup cancels this delay after ingress has already stopped.
        }
    }
}

internal sealed record ProducerWorkloadResult(double WorkloadSeconds, ThroughputSnapshot Throughput, GcSnapshot Gc);
