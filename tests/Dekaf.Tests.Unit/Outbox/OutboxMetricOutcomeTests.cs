using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Outbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Outbox;

public partial class OutboxMetricTests
{
    [Test]
    public async Task PartialAcknowledgementAndRetry_CountAttemptedPrefixesAndFailures()
    {
        using var capture = new MetricCapture("partial");
        var store = new MetricStore { Rows = [Row(1), Row(2), Row(3)] };
        bool first = true;
        var publisher = new MetricPublisher
        {
            Handler = (messages, _) =>
            {
                OutboxPublishResult result = first ? new OutboxPublishResult(1, new InvalidOperationException("publish failed"))
                    : new OutboxPublishResult(messages.Count, null);
                first = false;
                return new(result);
            }
        };
        var time = new FakeOutboxTimeProvider();
        using OutboxRelayService relay = Relay(store, publisher, "partial", time);
        Func<CancellationToken, Task> cycle = BindCycle(relay);
        await cycle(default);
        // The rejected row's bucket backs off for ErrorBackoff before its retry.
        time.Advance(new OutboxRelayOptions().ErrorBackoff);
        await cycle(default);
        await Assert.That(store.Rows.Count).IsEqualTo(0);
        await Assert.That(capture.Counter("dekaf.outbox.publish.acknowledged")).IsEqualTo(3);
        await Assert.That(capture.Counter("dekaf.outbox.publish.failures")).IsEqualTo(1);
        await Assert.That(capture.Samples("dekaf.outbox.publish.duration")).IsEqualTo(2);
        await Assert.That(capture.Samples("dekaf.outbox.cycle.duration")).IsEqualTo(2);
        capture.Observe();
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(1);
        await Assert.That(capture.UnexpectedTags).IsFalse();
    }

    [Test]
    public async Task DeleteFailure_ReportsAcknowledgementsAgainOnDuplicateAttempt()
    {
        using var capture = new MetricCapture("duplicate");
        var store = new MetricStore { Rows = [Row(1), Row(2)], DeleteFailures = 1 };
        using OutboxRelayService relay = Relay(store, new MetricPublisher(), "duplicate");
        Func<CancellationToken, Task> cycle = BindCycle(relay);
        await Assert.That(async () => await cycle(default)).Throws<InvalidOperationException>();
        await cycle(default);
        await Assert.That(capture.Counter("dekaf.outbox.publish.acknowledged")).IsEqualTo(4);
        await Assert.That(capture.Counter("dekaf.outbox.publish.failures")).IsEqualTo(0);
        await Assert.That(capture.Samples("dekaf.outbox.cycle.duration")).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublisherException_ExcludesCooperativeCancellationFromFailures(bool shutdown)
    {
        using var capture = new MetricCapture("exception");
        using var cancellation = new CancellationTokenSource();
        var publisher = new MetricPublisher
        {
            Handler = (_, _) =>
            {
                if (shutdown)
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                }

                throw new InvalidOperationException("publish failed");
            }
        };
        using OutboxRelayService relay = Relay(new MetricStore { Rows = [Row(1)] }, publisher, "exception");
        Func<CancellationToken, Task> cycle = BindCycle(relay);
        if (shutdown)
        {
            await Assert.That(async () => await cycle(cancellation.Token)).Throws<OperationCanceledException>();
        }
        else
        {
            await Assert.That(async () => await cycle(cancellation.Token)).Throws<InvalidOperationException>();
        }

        await Assert.That(capture.Counter("dekaf.outbox.publish.failures")).IsEqualTo(shutdown ? 0 : 1);
        await Assert.That(capture.Samples("dekaf.outbox.publish.duration")).IsEqualTo(1);
        await Assert.That(capture.Samples("dekaf.outbox.cycle.duration")).IsEqualTo(1);
    }

    [Test]
    public async Task ExpiredAcquisition_ReportsOneEventAndClearsOwnership()
    {
        using var capture = new MetricCapture("expired");
        var time = new FakeOutboxTimeProvider();
        var store = new MetricStore
        {
            Rows = [Row(1)],
            OnAcquire = () => time.Advance(TimeSpan.FromSeconds(61))
        };
        var publisher = new MetricPublisher();
        using OutboxRelayService relay = Relay(store, publisher, "expired", time);
        await BindCycle(relay)(default);
        capture.Observe();
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(0);
        await Assert.That(publisher.PublishCalls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RefreshCrossingExpiry_ReportsPreviousLeaseBeforeReplacingOwnership(bool retainsOwnership)
    {
        string name = $"refresh-expired-{retainsOwnership}";
        using var capture = new MetricCapture(name);
        var time = new FakeOutboxTimeProvider();
        int acquisitions = 0;
        var store = new MetricStore
        {
            OnAcquire = () =>
            {
                if (++acquisitions == 2)
                {
                    time.Advance(TimeSpan.FromSeconds(41));
                }
            }
        };
        using OutboxRelayService relay = Relay(store, new MetricPublisher(), name, time);
        Func<CancellationToken, Task> cycle = BindCycle(relay);
        await cycle(default);
        time.Advance(TimeSpan.FromSeconds(20));
        store.Acquired = retainsOwnership ? [0] : [];

        await cycle(default);
        capture.Observe();
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(retainsOwnership ? 1 : 0);
        await cycle(default);
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
    }

    [Test]
    public async Task BatchFetchCrossingExpiry_ReportsOnceAndRetainsRowsUntilReacquired()
    {
        using var capture = new MetricCapture("fetch-expired");
        var time = new FakeOutboxTimeProvider();
        int fetches = 0;
        var store = new MetricStore
        {
            Rows = [Row(1)],
            OnBatchReturned = () =>
            {
                if (++fetches == 1)
                {
                    time.Advance(TimeSpan.FromSeconds(61));
                }
            }
        };
        var publisher = new MetricPublisher();
        using OutboxRelayService relay = Relay(store, publisher, "fetch-expired", time);
        Func<CancellationToken, Task> cycle = BindCycle(relay);

        await cycle(default);
        capture.Observe();
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(0);
        await Assert.That(publisher.PublishCalls).IsEqualTo(0);
        await Assert.That(store.Rows.Count).IsEqualTo(1);

        await cycle(default);
        await Assert.That(publisher.PublishCalls).IsEqualTo(1);
        await Assert.That(store.Rows.Count).IsEqualTo(0);
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingPublisher_RecordsOutcomeAndDurationsAfterCompletion(bool fails)
    {
        using var capture = new MetricCapture("pending-publish");
        var completion = new TaskCompletionSource<OutboxPublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new MetricStore { Rows = [Row(1), Row(2)] };
        var publisher = new MetricPublisher { Handler = (_, _) => new(completion.Task) };
        using OutboxRelayService relay = Relay(store, publisher, "pending-publish");
        Task cycle = BindCycle(relay)(default);
        await Assert.That(cycle.IsCompleted).IsFalse();
        await Assert.That(capture.Samples("dekaf.outbox.cycle.duration")).IsEqualTo(0);
        if (fails)
        {
            completion.SetException(new InvalidOperationException("pending publish failed"));
            await Assert.That(async () => await cycle).Throws<InvalidOperationException>();
        }
        else
        {
            completion.SetResult(new OutboxPublishResult(2, null));
            await cycle;
        }

        await Assert.That(store.Rows.Count).IsEqualTo(fails ? 2 : 0);
        await Assert.That(capture.Counter("dekaf.outbox.publish.acknowledged")).IsEqualTo(fails ? 0 : 2);
        await Assert.That(capture.Counter("dekaf.outbox.publish.failures")).IsEqualTo(fails ? 1 : 0);
        await Assert.That(capture.Samples("dekaf.outbox.publish.duration")).IsEqualTo(1);
        await Assert.That(capture.Samples("dekaf.outbox.cycle.duration")).IsEqualTo(1);
    }

    [Test]
    public async Task ThrowingMetricListener_DoesNotChangePublishingOrDeletion()
    {
        using var capture = new MetricCapture("throwing") { ThrowOnMeasurement = true };
        var store = new MetricStore { Rows = [Row(1), Row(2)] };
        using OutboxRelayService relay = Relay(store, new MetricPublisher(), "throwing");
        await BindCycle(relay)(default);
        await Assert.That(store.Rows.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(11)]
    [Arguments(61)]
    public async Task SlowAcknowledgementListener_DoesNotExtendPublishDurationButStillAgesLease(int delaySeconds)
    {
        var time = new FakeOutboxTimeProvider();
        double? duration = null;
        using var capture = new MetricCapture("slow-listener")
        {
            OnCounter = (name, _) =>
            {
                if (name == "dekaf.outbox.publish.acknowledged")
                {
                    time.Advance(TimeSpan.FromSeconds(delaySeconds));
                }
            },
            OnHistogram = (name, value) =>
            {
                if (name == "dekaf.outbox.publish.duration")
                {
                    duration = value;
                }
            }
        };
        var store = new MetricStore { Rows = [Row(1)] };
        using OutboxRelayService relay = Relay(store, new MetricPublisher(), "slow-listener", time);

        await BindCycle(relay)(default);

        await Assert.That(duration).IsEqualTo(0);
        await Assert.That(capture.Counter("dekaf.outbox.publish.acknowledged")).IsEqualTo(1);
        await Assert.That(store.Rows.Count).IsEqualTo(delaySeconds >= 60 ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingPublisher_ReportsCompletionWhileLeaseRenewalIsStillBlocked(bool boundedPublish)
    {
        string metricsName = $"blocked-renewal-{boundedPublish}";
        var observed = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capture = new MetricCapture(metricsName)
        {
            OnHistogram = (name, value) =>
            {
                if (name == "dekaf.outbox.publish.duration")
                {
                    observed.TrySetResult(value);
                }
            }
        };
        var time = new ManualTimeProvider();
        var store = new BlockedMetricRenewalStore { Rows = [Row(1)] };
        var completion = new TaskCompletionSource<OutboxPublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new MetricPublisher { Handler = (_, _) => new(completion.Task) };
        using var relay = new OutboxRelayService(store, publisher, new OutboxRelayOptions
        {
            MetricsName = metricsName,
            RelayId = "metric-relay",
            BucketCount = 1,
            BatchSize = 100,
            LeaseDuration = TimeSpan.FromSeconds(60),
            LeaseRenewInterval = TimeSpan.FromSeconds(20),
            MaxPublishDuration = boundedPublish ? TimeSpan.FromSeconds(30) : null
        }, NullLogger<OutboxRelayService>.Instance, time);
        Task cycle = BindCycle(relay)(default);
        try
        {
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(20));
            time.Advance(TimeSpan.FromSeconds(20));
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            completion.SetResult(new OutboxPublishResult(1, null));
            double duration = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(duration).IsEqualTo(20);
            await Assert.That(capture.Counter("dekaf.outbox.publish.acknowledged")).IsEqualTo(1);
            await Assert.That(cycle.IsCompleted).IsFalse();
            await Assert.That(store.Rows.Count).IsEqualTo(1);
            // The publisher met its 30-second budget even if renewing the lease
            // completes after that budget. Lease ownership is still valid here.
            if (boundedPublish)
            {
                time.Advance(TimeSpan.FromSeconds(20));
            }
        }
        finally
        {
            completion.TrySetResult(new OutboxPublishResult(1, null));
            store.Release.TrySetResult(true);
            await cycle.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await Assert.That(store.Rows.Count).IsEqualTo(0);
        await Assert.That(capture.Samples("dekaf.outbox.publish.duration")).IsEqualTo(1);
    }

    [Test]
    public async Task ExpiryBetweenCycles_IsCountedBeforeReacquisition()
    {
        using var capture = new MetricCapture("paused");
        var time = new FakeOutboxTimeProvider();
        using OutboxRelayService relay = Relay(new MetricStore(), new MetricPublisher(), "paused", time);
        Func<CancellationToken, Task> cycle = BindCycle(relay);
        await cycle(default);
        time.Advance(TimeSpan.FromSeconds(61));
        await cycle(default);
        await cycle(default);
        capture.Observe();
        await Assert.That(capture.Counter("dekaf.outbox.lease.expirations")).IsEqualTo(1);
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(1);
    }

    [Test]
    public async Task WholeStoreSnapshots_AreNotSummedAcrossReplicas()
    {
        using var capture = new MetricCapture("replicas");
        var time = new FakeOutboxTimeProvider();
        using var first = new OutboxMetricState("replicas", time)
        {
            OwnedBuckets = 2,
            Pending = new OutboxPendingMetrics(7, time.GetUtcNow().AddSeconds(-20))
        };
        using var second = new OutboxMetricState("replicas", time)
        {
            OwnedBuckets = 3,
            Pending = new OutboxPendingMetrics(7, time.GetUtcNow().AddSeconds(-10))
        };
        OutboxMetrics.Register(first);
        OutboxMetrics.Register(second);
        capture.Observe();
        await Assert.That(capture.Gauge("dekaf.outbox.owned_buckets")).IsEqualTo(5);
        await Assert.That(capture.Gauge("dekaf.outbox.pending.messages")).IsEqualTo(7);
        await Assert.That(capture.Gauge("dekaf.outbox.pending.oldest_age")).IsEqualTo(20);
        first.Pending = new OutboxPendingMetrics(0, time.GetUtcNow().AddSeconds(-20));
        second.Pending = new OutboxPendingMetrics(7, null);
        capture.Observe();
        await Assert.That(capture.Gauge("dekaf.outbox.pending.oldest_age")).IsNull();
    }

    private static OutboxMessage Row(long id)
    {
        return new()
        {
            Id = id,
            MessageId = Guid.NewGuid(),
            Bucket = 0,
            Topic = "metric-topic",
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
            Value = [1]
        };
    }

    private static OutboxRelayOptions Options(string name, bool sampleOnEveryRelay = false)
    {
        return new()
        {
            MetricsName = name,
            RelayId = "metric-relay",
            BucketCount = 1,
            BatchSize = 100,
            LeaseDuration = TimeSpan.FromSeconds(60),
            LeaseRenewInterval = TimeSpan.FromSeconds(20),
            MaxPublishDuration = TimeSpan.FromSeconds(10),
            PollInterval = TimeSpan.FromMinutes(1),
            MetricsCollectionInterval = TimeSpan.FromSeconds(30),
            MetricsCollectionTimeout = TimeSpan.FromSeconds(5),
            CollectMetricsOnBucketZeroOwnerOnly = !sampleOnEveryRelay
        };
    }

    private static OutboxRelayService Relay(IOutboxStore store, IOutboxPublisher publisher,
        string name, TimeProvider? time = null, bool sampleOnEveryRelay = false)
    {
        return new(store, publisher, Options(name, sampleOnEveryRelay), NullLogger<OutboxRelayService>.Instance, time);
    }

    private static Func<CancellationToken, Task> BindCycle(OutboxRelayService relay)
    {
        MethodInfo method = typeof(OutboxRelayService).GetMethod("RunCycleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Func<CancellationToken, Task>)typeof(OutboxMetricTests)
            .GetMethod(nameof(BindValueTaskCycle), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0])
            .Invoke(null, [relay, method])!;
    }

    private static Func<CancellationToken, Task> BindValueTaskCycle<TResult>(OutboxRelayService relay, MethodInfo method)
    {
        Func<CancellationToken, ValueTask<TResult>> cycle = method.CreateDelegate<Func<CancellationToken, ValueTask<TResult>>>(relay);
        return token => cycle(token).AsTask();
    }

    private class MetricStore : IOutboxStore
    {
        private static readonly int[] s_owned = [0];
        internal IReadOnlyList<OutboxMessage> Rows
        {
            get; set;
        } = [];
        internal IReadOnlyList<int> Acquired
        {
            get; set;
        } = s_owned;
        internal Action? OnAcquire
        {
            get; init;
        }
        internal Action? OnBatchReturned
        {
            get; init;
        }
        internal int DeleteFailures
        {
            get; set;
        }
        internal TaskCompletionSource Marked
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(OutboxLeaseRequest request,
            CancellationToken cancellationToken = default)
        {
            OnAcquire?.Invoke();
            return new(Acquired);
        }
        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            return new(Rows.Count == 0 ? [] : s_owned);
        }
        public ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(int bucket, int maxCount,
            CancellationToken cancellationToken = default)
        {
            OnBatchReturned?.Invoke();
            return new(Rows);
        }
        public ValueTask MarkPublishedAsync(int bucket, IReadOnlyList<OutboxMessage> messages,
            CancellationToken cancellationToken = default)
        {
            if (DeleteFailures > 0)
            {
                DeleteFailures--;
                throw new InvalidOperationException("delete failed");
            }

            Rows = Rows.Skip(messages.Count).ToArray();
            Marked.TrySetResult();
            return default;
        }
    }

    private sealed class BlockedMetricRenewalStore : MetricStore, IOutboxLeaseRenewalStore
    {
        internal TaskCompletionSource Started
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<bool> RenewBucketLeasesAsync(OutboxLeaseRequest request, IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return new(Release.Task);
        }
    }

    private sealed class MetricPublisher : IOutboxPublisher
    {
        internal Task Initialization
        {
            get; init;
        } = Task.CompletedTask;
        internal Func<IReadOnlyList<OutboxMessage>, CancellationToken, ValueTask<OutboxPublishResult>>? Handler
        {
            get; init;
        }
        internal int PublishCalls;
        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return new(Initialization.WaitAsync(cancellationToken));
        }
        public ValueTask<OutboxPublishResult> PublishAsync(IReadOnlyList<OutboxMessage> messages,
            string messageIdHeaderName, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref PublishCalls);
            return Handler?.Invoke(messages, cancellationToken) ?? new(new OutboxPublishResult(messages.Count, null));
        }
        public ValueTask DisposeAsync()
        {
            return default;
        }
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, long> _counters = new();
        private readonly ConcurrentDictionary<string, double> _gauges = new();
        private readonly ConcurrentDictionary<string, int> _samples = new();
        internal bool ThrowOnMeasurement
        {
            get; init;
        }
        internal Action<string, double>? OnHistogram
        {
            get; init;
        }
        internal Action<string, long>? OnCounter
        {
            get; init;
        }
        internal bool UnexpectedTags
        {
            get; private set;
        }

        internal MetricCapture(string name)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OutboxDiagnostics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (!Matches(tags, name))
                {
                    return;
                }

                if (ThrowOnMeasurement)
                {
                    throw new InvalidOperationException("listener failed");
                }

                if (instrument.IsObservable)
                {
                    _gauges[instrument.Name] = value;
                }
                else
                {
                    _counters.AddOrUpdate(instrument.Name, value, (_, total) => total + value);
                    OnCounter?.Invoke(instrument.Name, value);
                }
            });
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (!Matches(tags, name))
                {
                    return;
                }

                if (ThrowOnMeasurement)
                {
                    throw new InvalidOperationException("listener failed");
                }

                if (instrument.IsObservable)
                {
                    _gauges[instrument.Name] = value;
                }
                else
                {
                    _samples.AddOrUpdate(instrument.Name, 1, static (_, count) => count + 1);
                    OnHistogram?.Invoke(instrument.Name, value);
                }
            });
            _listener.Start();
        }

        private bool Matches(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
        {
            if (tags.Length == 0 || !Equals(tags[0].Value, name))
            {
                return false;
            }

            UnexpectedTags |= tags.Length != 1 || tags[0].Key != "outbox.name";
            return true;
        }
        internal long Counter(string name)
        {
            return _counters.GetValueOrDefault(name);
        }
        internal int Samples(string name)
        {
            return _samples.GetValueOrDefault(name);
        }
        internal double? Gauge(string name)
        {
            return _gauges.TryGetValue(name, out double value) ? value : null;
        }
        internal void Observe()
        {
            _gauges.Clear();
            _listener.RecordObservableInstruments();
        }
        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
