using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Outbox;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Outbox;

/// <summary>
/// How the relay behaves while something keeps failing: a row Kafka never accepts, a store
/// that throttles, a renewal that throws, a notifier that throws.
/// </summary>
public sealed class OutboxRelayResilienceTests
{
    private static readonly TimeSpan s_signalTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task PoisonHeadRow_RowsBehindItAreDeliveredOnce_NotOnEveryRetry()
    {
        var store = new RowStore();
        store.Enqueue(Row(1), Row(2), Row(3), Row(4), Row(5));
        var publisher = new ConcurrentSendPublisher { AttemptsToAwait = 6 };
        publisher.Reject(1);

        using OutboxRelayService relay = CreateRelay(store, publisher, FastOptions());
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // Row 1 keeps failing. The publisher sends the whole batch at once, as the default
            // one does, so rows 2..5 reach Kafka on the first attempt although none is marked.
            await publisher.AttemptsReached.Task.WaitAsync(s_signalTimeout);

            for (long id = 2L; id <= 5; id++)
            {
                await Assert.That(publisher.Deliveries(id)).IsEqualTo(1);
            }

            await Assert.That(store.MarkedIds).IsEmpty();
            // After the first attempt the relay asks for the head row alone.
            await Assert.That(store.FetchSizes.Skip(1).All(size => size == 1)).IsTrue();

            publisher.Accept(1);
            await store.WaitForEmptyAsync(s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }

        // One batch of duplicates for the poison row, however long it was stuck.
        await Assert.That(publisher.Deliveries(1)).IsEqualTo(1);
        for (long id = 2L; id <= 5; id++)
        {
            await Assert.That(publisher.Deliveries(id)).IsEqualTo(2);
        }

        await Assert.That(string.Join(',', store.MarkedIds)).IsEqualTo("1,2,3,4,5");
    }

    [Test]
    public async Task PoisonRowInOneBucket_DoesNotStopTheOtherBuckets()
    {
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0), Row(2, bucket: 0));
        var publisher = new ConcurrentSendPublisher { AttemptsToAwait = 4 };
        publisher.Reject(1);

        using OutboxRelayService relay = CreateRelay(store, publisher, FastOptions(bucketCount: 2));
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await publisher.AttemptsReached.Task.WaitAsync(s_signalTimeout);
            store.Enqueue(Row(10, bucket: 1), Row(11, bucket: 1));
            await store.WaitForBucketEmptyAsync(1, s_signalTimeout);

            await Assert.That(store.MarkedIds.Order().ToArray()).IsEquivalentTo(new long[] { 10, 11 });
            await Assert.That(publisher.Deliveries(2)).IsEqualTo(1);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowInOneBucket_DoesNotPaceTheBacklogOfTheOtherBuckets()
    {
        // The clock never moves, so any wait on the error backoff parks the relay for good.
        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0));
        store.Enqueue(Row(10, bucket: 1), Row(11, bucket: 1), Row(12, bucket: 1),
            Row(13, bucket: 1), Row(14, bucket: 1), Row(15, bucket: 1));
        var publisher = new ConcurrentSendPublisher();
        publisher.Reject(1);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            BatchSize = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(1),
            LeaseRenewInterval = TimeSpan.FromMinutes(5),
            LeaseDuration = TimeSpan.FromMinutes(10),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };

        using OutboxRelayService relay = CreateRelay(store, publisher, options, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // Three batches wait in bucket 1. A poison row in bucket 0 must hold back only
            // its own bucket: pacing the whole relay by it would drain every healthy bucket at
            // one batch per ErrorBackoff.
            await store.WaitForBucketEmptyAsync(1, s_signalTimeout);
            await Assert.That(store.MarkedIds.Order().ToArray()).IsEquivalentTo(new long[] { 10, 11, 12, 13, 14, 15 });

            // The poison row is not retried before its own backoff has passed.
            await time.WaitForTimerAsync(options.ErrorBackoff);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);
            publisher.Accept(1);
            time.Advance(options.ErrorBackoff);
            await store.WaitForEmptyAsync(s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowAsTheOnlyWork_ACommitToAnotherBucketStillWakesTheRelay()
    {
        // The clock only moves when the test moves it, so a row in bucket 1 is published
        // before the poison row's backoff ends only if the commit notification ends the wait.
        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0));
        var publisher = new ConcurrentSendPublisher();
        publisher.Reject(1);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(1),
            LeaseRenewInterval = TimeSpan.FromMinutes(5),
            LeaseDuration = TimeSpan.FromMinutes(10),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };
        using var notifier = new OutboxNotifier(time, options.BucketCount);
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // The relay waits until the poison row is due for its retry.
            await time.WaitForTimerAsync(options.ErrorBackoff);
            store.Enqueue(Row(10, bucket: 1));
            notifier.NotifyCommitted(new HashSet<int> { 1 });
            await store.WaitForBucketEmptyAsync(1, s_signalTimeout);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);

            // The healthy bucket can drain before the relay re-arms the poison row's retry.
            await time.WaitForArmedTimerAsync(options.ErrorBackoff);
            publisher.Accept(1);
            time.Advance(options.ErrorBackoff);
            await store.WaitForEmptyAsync(s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowAsTheOnlyWork_CommitsBehindItDoNotRunACyclePerCommit()
    {
        // The clock never moves, so every cycle after the first is one a commit started.
        string metricsName = "poison-commits-" + Guid.NewGuid().ToString("N");
        int cycles = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == OutboxDiagnostics.MeterName && instrument.Name == "dekaf.outbox.cycle.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (Equals(tag.Value, metricsName))
                {
                    Interlocked.Increment(ref cycles);
                }
            }
        });
        listener.Start();

        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0));
        var publisher = new ConcurrentSendPublisher();
        publisher.Reject(1);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(1),
            LeaseRenewInterval = TimeSpan.FromMinutes(5),
            LeaseDuration = TimeSpan.FromMinutes(10),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            MetricsName = metricsName,
            RelayId = "test-relay"
        };
        using var notifier = new OutboxNotifier(time, options.BucketCount);
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(options.ErrorBackoff);
            int cyclesBefore = Volatile.Read(ref cycles);

            // Writers keep committing behind the poison row. Its bucket is still backing off,
            // so each commit brings the relay nothing to do: it goes back to waiting for the
            // retry instead of running a cycle that skips the bucket again.
            for (int commit = 0; commit < 20; commit++)
            {
                store.Enqueue(Row(100 + commit, bucket: 0));
                notifier.NotifyCommitted(new HashSet<int> { 0 });
                await time.WaitForTimerAsync(options.ErrorBackoff);
            }

            await Assert.That(Volatile.Read(ref cycles) - cyclesBefore).IsEqualTo(0);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);

            // A commit to a healthy bucket still ends the wait at once.
            store.Enqueue(Row(10, bucket: 1));
            notifier.NotifyCommitted(new HashSet<int> { 1 });
            await store.WaitForBucketEmptyAsync(1, s_signalTimeout);
            await time.WaitForTimerAsync(options.ErrorBackoff);

            // The poison row is still retried once its own backoff has passed, and the rows
            // committed behind it follow.
            publisher.Accept(1);
            time.Advance(options.ErrorBackoff);
            await store.WaitForEmptyAsync(s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowBucket_LostAndRegained_DoesNotWaitOutTheOldRowsBackoff()
    {
        // The backoff outlasts several renewals. While the bucket is away, a peer publishes
        // the rejected row, so the row this relay backed off for is gone when it comes back.
        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0));
        var publisher = new ConcurrentSendPublisher();
        publisher.Reject(1);
        var renewal = TimeSpan.FromMinutes(1);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(10),
            LeaseRenewInterval = renewal,
            LeaseDuration = TimeSpan.FromMinutes(3),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };

        using OutboxRelayService relay = CreateRelay(store, publisher, options, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // The row is rejected, and the relay waits for its next renewal.
            await time.WaitForTimerAsync(renewal);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);

            // The bucket moves to a peer, which publishes the rejected row and a new one lands.
            store.SetOwnedBuckets([1]);
            time.Advance(renewal);
            await time.WaitForTimerAsync(renewal);
            store.Remove(1);
            store.Enqueue(Row(2, bucket: 0));

            // Back with this relay, the new row goes out at once, long before the old row's
            // backoff would have ended.
            store.SetOwnedBuckets([0, 1]);
            time.Advance(renewal);
            await store.WaitForBucketEmptyAsync(0, TimeSpan.FromSeconds(10));
            await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 2 });
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowBucket_LeftOutOfOneAcquisition_KeepsTheSameRowsBackoff()
    {
        // A store can leave a bucket out of one acquisition while its lease still names this
        // relay, as the EF Core store does with an expiry stored ahead of a clock set back.
        // Nobody else could publish the row meanwhile, so it must not be retried early.
        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0));
        var publisher = new ConcurrentSendPublisher();
        publisher.Reject(1);
        var renewal = TimeSpan.FromMinutes(1);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(10),
            LeaseRenewInterval = renewal,
            LeaseDuration = TimeSpan.FromMinutes(3),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };

        using OutboxRelayService relay = CreateRelay(store, publisher, options, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(renewal);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);

            store.SetOwnedBuckets([1]);
            time.Advance(renewal);
            await time.WaitForTimerAsync(renewal);

            // Back in the next acquisition with the same row at its head: the relay looks at
            // the row once and goes back to waiting out its backoff.
            store.SetOwnedBuckets([0, 1]);
            time.Advance(renewal);
            await time.WaitForTimerAsync(renewal);
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(1);
            await Assert.That(store.MarkedIds.IsEmpty).IsTrue();
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PoisonRowsInSeveralBuckets_ASlowLaterRejectionDoesNotDelayTheEarlierRetry()
    {
        // Bucket 0's row is rejected at once and bucket 1's only after 40 seconds, so bucket
        // 0 is due again 20 seconds after the cycle ends, not a full backoff after it.
        var time = new ManualTimeProvider();
        var store = new RowStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0), Row(2, bucket: 1));
        var publisher = new ConcurrentSendPublisher
        {
            BeforePublish = id =>
            {
                if (id == 2)
                {
                    time.Advance(TimeSpan.FromSeconds(40));
                }
            }
        };
        publisher.Reject(1);
        publisher.Reject(2);
        var options = new OutboxRelayOptions
        {
            BucketCount = 2,
            PollInterval = TimeSpan.FromMinutes(2),
            ErrorBackoff = TimeSpan.FromMinutes(1),
            LeaseRenewInterval = TimeSpan.FromMinutes(5),
            LeaseDuration = TimeSpan.FromMinutes(10),
            MaxPublishDuration = TimeSpan.FromMinutes(2),
            RelayId = "test-relay"
        };

        using OutboxRelayService relay = CreateRelay(store, publisher, options, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(20));
            await Assert.That(publisher.RejectedAttempts).IsEqualTo(2);

            publisher.Accept(1);
            time.Advance(TimeSpan.FromSeconds(20));
            await store.WaitForBucketEmptyAsync(0, s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task FruitlessFailures_BackOffExponentiallyWithJitter_AndKeepTheLeases()
    {
        const int Failures = 14;
        var time = new AutoAdvanceTimeProvider(fireLimit: Failures);
        var store = new RowStore { ProbeAlwaysFails = true };
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-backoff",
            BucketCount = 1,
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            ErrorBackoff = TimeSpan.FromSeconds(1),
            LeaseRenewInterval = TimeSpan.FromSeconds(10)
        };

        using OutboxRelayService relay = CreateRelay(store, new ConcurrentSendPublisher(), options, time);
        await relay.StartAsync(CancellationToken.None);
        await time.LimitReached.Task.WaitAsync(s_signalTimeout);
        await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);

        TimeSpan[] delays = time.Delays.Take(Failures).ToArray();
        await Assert.That(delays[0]).IsEqualTo(options.ErrorBackoff);
        for (int index = 0; index < delays.Length; index++)
        {
            var ceiling = TimeSpan.FromTicks(Math.Min(
                options.LeaseRenewInterval.Ticks, options.ErrorBackoff.Ticks << Math.Min(index, 20)));
            await Assert.That(delays[index]).IsGreaterThanOrEqualTo(options.ErrorBackoff);
            await Assert.That(delays[index]).IsLessThanOrEqualTo(ceiling);
        }

        // The ceiling is reached, and the waits under it are spread rather than equal.
        await Assert.That(delays.Max()).IsGreaterThan(options.ErrorBackoff * 4);
        await Assert.That(delays.Distinct().Count()).IsGreaterThan(Failures / 2);

        // A failed probe wrote no lease, so it is no reason to reacquire: the only
        // acquisitions are the ones the renew interval asks for.
        var elapsed = TimeSpan.FromTicks(delays.Sum(delay => delay.Ticks));
        await Assert.That(store.LeaseCalls).IsLessThanOrEqualTo(1 + (int)(elapsed / options.LeaseRenewInterval));
    }

    [Test]
    public async Task FruitlessFailures_NeverBackOffPastTheNextRenewal_SoAKeptLeaseDoesNotRunOut()
    {
        const int Failures = 40;
        var time = new AutoAdvanceTimeProvider(fireLimit: Failures);
        var store = new RowStore { ProbeAlwaysFails = true, Clock = time };
        // A renew interval this close to the lease duration leaves no room for a backoff that
        // ignores how old the kept lease already is: the ceiling alone is a whole interval.
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-backoff",
            BucketCount = 1,
            MaxPublishDuration = TimeSpan.FromMilliseconds(500),
            ErrorBackoff = TimeSpan.FromMilliseconds(500),
            LeaseRenewInterval = TimeSpan.FromSeconds(29),
            LeaseDuration = TimeSpan.FromSeconds(30)
        };

        using OutboxRelayService relay = CreateRelay(store, new ConcurrentSendPublisher(), options, time);
        await relay.StartAsync(CancellationToken.None);
        await time.LimitReached.Task.WaitAsync(s_signalTimeout);
        await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);

        long[] renewals = store.LeaseCallTimestamps.ToArray();
        await Assert.That(renewals.Length).IsGreaterThan(2);
        for (int index = 1; index < renewals.Length; index++)
        {
            await Assert.That(time.GetElapsedTime(renewals[index - 1], renewals[index]))
                .IsLessThan(options.LeaseDuration);
        }

        // Still a backoff: every wait is at least the configured one.
        await Assert.That(time.Delays.Take(Failures).Min()).IsGreaterThanOrEqualTo(options.ErrorBackoff);
    }

    [Test]
    public async Task BackoffStartsAgainAtTheConfiguredDelay_AfterACycleThatWorked()
    {
        var time = new AutoAdvanceTimeProvider(fireLimit: 5);
        // Probes 1 to 3 fail, the fourth finds nothing, the fifth fails again.
        var store = new RowStore { FailingProbes = [1, 2, 3, 5] };
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-backoff",
            BucketCount = 1,
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            ErrorBackoff = TimeSpan.FromSeconds(1),
            PollInterval = TimeSpan.FromMilliseconds(1500)
        };

        using OutboxRelayService relay = CreateRelay(store, new ConcurrentSendPublisher(), options, time);
        await relay.StartAsync(CancellationToken.None);
        await time.LimitReached.Task.WaitAsync(s_signalTimeout);
        await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);

        IReadOnlyList<TimeSpan> delays = time.Delays;
        await Assert.That(delays[3]).IsEqualTo(options.PollInterval);
        await Assert.That(delays[4]).IsEqualTo(options.ErrorBackoff);
    }

    [Test]
    public async Task SingleFailedCycle_LogsAWarning_NotAnError()
    {
        // The first probe fails, every later one finds nothing.
        string logs = await RunCyclesAsync(failingProbes: [1], timers: 3);

        await Assert.That(logs).IsEqualTo("Warning: Outbox relay cycle failed (1 in a row); backing off before retry");
    }

    [Test]
    public async Task FailedCyclesThatPersist_EscalateToError_AndTheRecoveryIsLoggedOnce()
    {
        // Probes 1 to 4 fail, every later one finds nothing.
        string logs = await RunCyclesAsync(failingProbes: [1, 2, 3, 4], timers: 6);

        await Assert.That(logs).IsEqualTo(string.Join('\n',
            "Warning: Outbox relay cycle failed (1 in a row); backing off before retry",
            "Warning: Outbox relay cycle failed (2 in a row); backing off before retry",
            "Error: Outbox relay cycle failed (3 in a row); backing off before retry",
            "Error: Outbox relay cycle failed (4 in a row); backing off before retry",
            "Information: Outbox relay cycle succeeded after 4 failed cycle(s) in a row"));
    }

    [Test]
    public async Task FailedCyclesThatStartAgain_CountFromOne_AfterACycleThatWorked()
    {
        // Two failures, a cycle that works, then two more: neither run reaches the error level.
        string logs = await RunCyclesAsync(failingProbes: [1, 2, 4, 5], timers: 6);

        await Assert.That(logs).IsEqualTo(string.Join('\n',
            "Warning: Outbox relay cycle failed (1 in a row); backing off before retry",
            "Warning: Outbox relay cycle failed (2 in a row); backing off before retry",
            "Warning: Outbox relay cycle failed (1 in a row); backing off before retry",
            "Warning: Outbox relay cycle failed (2 in a row); backing off before retry"));
    }

    [Test]
    public async Task FailedCycles_FollowedByACycleThatFailsWithoutThrowing_LogTheRecoveryOnlyOnceACycleWorks()
    {
        // Probes fail until a lease acquisition outlasts the lease, and once more after it. The
        // slow acquisition fails its cycle without throwing, so it neither ends the run of
        // failures nor adds to it.
        var time = new AutoAdvanceTimeProvider(fireLimit: 30);
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-logs",
            BucketCount = 1,
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            ErrorBackoff = TimeSpan.FromSeconds(1),
            PollInterval = TimeSpan.FromSeconds(1),
            LeaseRenewInterval = TimeSpan.FromSeconds(4),
            LeaseDuration = TimeSpan.FromSeconds(30)
        };
        int probesBeforeSlowAcquisition = 0;
        RowStore? store = null;
        store = new RowStore
        {
            ProbeFails = call =>
            {
                int before = Volatile.Read(ref probesBeforeSlowAcquisition);
                return before == 0 || call == before + 1;
            },
            OnLeaseCall = () =>
            {
                int probes = store!.ProbeCalls;
                if (probes >= 3 && Interlocked.CompareExchange(ref probesBeforeSlowAcquisition, probes, 0) == 0)
                {
                    time.Advance(options.LeaseDuration + TimeSpan.FromSeconds(1));
                }
            }
        };
        var logger = new CapturingLogger<OutboxRelayService>();

        using var relay = new OutboxRelayService(store, new ConcurrentSendPublisher(), options, logger, time);
        await relay.StartAsync(CancellationToken.None);
        await time.LimitReached.Task.WaitAsync(s_signalTimeout);
        await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);

        string[] logs = [.. logger.Messages
            .Where(static entry => entry.Message.StartsWith("Outbox relay cycle", StringComparison.Ordinal)
                || entry.Message.StartsWith("Lease acquisition took longer", StringComparison.Ordinal))
            .Select(static entry => $"{entry.Level}: {entry.Message}")];
        int failedBefore = Volatile.Read(ref probesBeforeSlowAcquisition);

        await Assert.That(failedBefore).IsGreaterThanOrEqualTo(3);
        await Assert.That(string.Join('\n', logs.Skip(failedBefore).Take(3))).IsEqualTo(string.Join('\n',
            "Warning: Lease acquisition took longer than LeaseDuration (00:00:30); the leases were expired before they could be used. Publishing is paused - raise LeaseDuration above the store's worst-case latency",
            $"Error: Outbox relay cycle failed ({failedBefore + 1} in a row); backing off before retry",
            $"Information: Outbox relay cycle succeeded after {failedBefore + 1} failed cycle(s) in a row"));
        await Assert.That(logs.Count(static line => line.Contains("succeeded after", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task RenewalThatThrows_WhileThePublishFinishesInsideTheLease_StillMarksTheRows()
    {
        var time = new ManualTimeProvider();
        var store = new RenewableStore(time) { ThrowingRenewals = 1 };
        var publisher = new PausedPublisher();
        using OutboxRelayService relay = CreateRenewingRelay(store, publisher, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await publisher.Entered.Task.WaitAsync(s_signalTimeout);
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(10));
            await store.RenewalAttempted.Task.WaitAsync(s_signalTimeout);

            // 10 s into a 30 s lease: a throttled renewal proves nothing about ownership.
            publisher.Completion.SetResult(new OutboxPublishResult(1, null));
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

            await Assert.That(store.MarkCount).IsEqualTo(1);
            // Ownership was still dropped, so the next cycle reacquires before publishing.
            time.Advance(TimeSpan.FromSeconds(1));
            await store.SecondAcquisition.Task.WaitAsync(s_signalTimeout);
        }
        finally
        {
            publisher.Completion.TrySetResult(new OutboxPublishResult(0, null));
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task RenewalThatThrows_WhileThePublishOutlivesTheLease_RetainsTheRows()
    {
        var time = new ManualTimeProvider();
        var store = new RenewableStore(time) { ThrowingRenewals = 1 };
        var publisher = new PausedPublisher();
        using OutboxRelayService relay = CreateRenewingRelay(store, publisher, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await publisher.Entered.Task.WaitAsync(s_signalTimeout);
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(10));
            await store.RenewalAttempted.Task.WaitAsync(s_signalTimeout);

            // The lease nobody could extend runs out before Kafka answers.
            time.Advance(TimeSpan.FromSeconds(25));
            publisher.Completion.SetResult(new OutboxPublishResult(1, null));
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

            await Assert.That(store.MarkCount).IsEqualTo(0);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task ThrowingNotifier_DoesNotStopTheRelay()
    {
        var store = new RowStore();
        var notifier = new ThrowingNotifier();
        using var relay = new OutboxRelayService(store, new ConcurrentSendPublisher(), FastOptions(),
            NullLogger<OutboxRelayService>.Instance, timeProvider: null, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // A relay that a notifier could stop has already faulted by the time it would wait.
            Task waited = notifier.Waited.Task;
            await Assert.That(await Task.WhenAny(waited, relay.ExecuteTask!).WaitAsync(s_signalTimeout))
                .IsSameReferenceAs(waited);
            store.Enqueue(Row(1));

            Task drained = store.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(await Task.WhenAny(drained, relay.ExecuteTask!)).IsSameReferenceAs(drained);
            await drained;
            await Assert.That(notifier.OwnershipCalls).IsGreaterThanOrEqualTo(1);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task NotifierThatFailsLate_FallsBackForTheRestOfTheDelay_NotAllOfItAgain()
    {
        var time = new ManualTimeProvider();
        var left = TimeSpan.FromMilliseconds(1234);
        var notifier = new LateFailingNotifier(time, left);
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-a",
            BucketCount = 1,
            PollInterval = TimeSpan.FromSeconds(5),
            LeaseRenewInterval = TimeSpan.FromSeconds(10),
            LeaseDuration = TimeSpan.FromSeconds(30),
            MaxPublishDuration = TimeSpan.FromSeconds(5)
        };
        using var relay = new OutboxRelayService(new RowStore(), new ConcurrentSendPublisher(), options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // The delay ends no later than the next renewal. Waiting all of it again after the
            // notifier used most of it would push the renewal towards the lease's expiry.
            await time.WaitForTimerAsync(left);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    private static OutboxRelayOptions FastOptions(int bucketCount = 1)
    {
        return new()
        {
            BucketCount = bucketCount,
            PollInterval = TimeSpan.FromMilliseconds(1),
            ErrorBackoff = TimeSpan.FromMilliseconds(1),
            // The ceiling of the error backoff: low, so a test that waits out several failures stays quick.
            LeaseDuration = TimeSpan.FromSeconds(60),
            LeaseRenewInterval = TimeSpan.FromMilliseconds(20),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };
    }

    private static OutboxRelayService CreateRelay(
        IOutboxStore store, IOutboxPublisher publisher, OutboxRelayOptions options, TimeProvider? time = null)
    {
        return new(store, publisher, options, NullLogger<OutboxRelayService>.Instance, time);
    }

    /// <summary>
    /// Runs the relay against a store whose listed probes throw, through
    /// <paramref name="timers"/> waits, and returns what it logged about its cycles, one
    /// <c>Level: message</c> line per entry.
    /// </summary>
    private static async Task<string> RunCyclesAsync(
        HashSet<int> failingProbes, int timers)
    {
        var time = new AutoAdvanceTimeProvider(fireLimit: timers);
        var store = new RowStore { FailingProbes = failingProbes };
        var logger = new CapturingLogger<OutboxRelayService>();
        var options = new OutboxRelayOptions
        {
            RelayId = "relay-logs",
            BucketCount = 1,
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            ErrorBackoff = TimeSpan.FromSeconds(1),
            PollInterval = TimeSpan.FromSeconds(1)
        };

        using var relay = new OutboxRelayService(store, new ConcurrentSendPublisher(), options, logger, time);
        await relay.StartAsync(CancellationToken.None);
        await time.LimitReached.Task.WaitAsync(s_signalTimeout);
        await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);

        return string.Join('\n', logger.Messages
            .Where(entry => entry.Message.StartsWith("Outbox relay cycle", StringComparison.Ordinal))
            .Select(entry => $"{entry.Level}: {entry.Message}"));
    }

    private static OutboxRelayService CreateRenewingRelay(IOutboxStore store, IOutboxPublisher publisher, TimeProvider time)
    {
        return new(store, publisher, new OutboxRelayOptions { RelayId = "relay-a", BucketCount = 1 },
            NullLogger<OutboxRelayService>.Instance, time);
    }

    private static OutboxMessage Row(long id, int bucket = 0)
    {
        return new()
        {
            Id = id,
            MessageId = Guid.NewGuid(),
            Bucket = bucket,
            Topic = "topic",
            Value = [1],
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
    }

    /// <summary>
    /// Fires every timer at once and moves the clock by its due time, so a relay that only
    /// waits between failures runs through them without real delays. Stops firing after
    /// <paramref name="fireLimit"/> timers, which parks the relay in its next wait.
    /// </summary>
    private sealed class AutoAdvanceTimeProvider(int fireLimit) : TimeProvider
    {
        private readonly List<TimeSpan> _delays = [];
        private long _ticks = TimeSpan.TicksPerSecond;

        public TaskCompletionSource LimitReached
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<TimeSpan> Delays
        {
            get
            {
                lock (_delays)
                {
                    return [.. _delays];
                }
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            return Interlocked.Read(ref _ticks);
        }
        public override DateTimeOffset GetUtcNow()
        {
            return DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            int count;
            lock (_delays)
            {
                _delays.Add(dueTime);
                count = _delays.Count;
            }

            if (count > fireLimit)
            {
                LimitReached.TrySetResult();
                return new InertTimer();
            }

            Interlocked.Add(ref _ticks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new InertTimer();
        }

        /// <summary>Moves the clock forward, as a slow store call would.</summary>
        public void Advance(TimeSpan by)
        {
            Interlocked.Add(ref _ticks, by.Ticks);
        }

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return true;
            }
            public void Dispose()
            {
            }
            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RowStore(IReadOnlyList<int>? ownedBuckets = null) : IOutboxStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<int, List<OutboxMessage>> _rows = [];
        private readonly List<(int Bucket, TaskCompletionSource Empty)> _bucketWaiters = [];
        private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IReadOnlyList<int> _ownedBuckets = ownedBuckets ?? [0];
        private int _leaseCalls;
        private int _probeCalls;

        public bool ProbeAlwaysFails
        {
            get; init;
        }
        public HashSet<int> FailingProbes
        {
            get; init;
        } = [];
        /// <summary>Decides, by call number, whether a probe throws.</summary>
        public Func<int, bool>? ProbeFails
        {
            get; init;
        }
        /// <summary>Runs inside every lease acquisition, before it returns.</summary>
        public Action? OnLeaseCall
        {
            get; init;
        }
        public int ProbeCalls => Volatile.Read(ref _probeCalls);
        public TimeProvider? Clock
        {
            get; init;
        }
        public ConcurrentQueue<long> LeaseCallTimestamps
        {
            get;
        } = [];
        public int LeaseCalls => Volatile.Read(ref _leaseCalls);
        public ConcurrentQueue<long> MarkedIds
        {
            get;
        } = [];
        public ConcurrentQueue<int> FetchSizes
        {
            get;
        } = [];

        private IReadOnlyList<int>? _owned;

        /// <summary>Replaces the buckets the next lease acquisition returns.</summary>
        public void SetOwnedBuckets(IReadOnlyList<int> buckets)
        {
            Volatile.Write(ref _owned, buckets);
        }

        /// <summary>Removes a row as a peer relay that published it would.</summary>
        public void Remove(long id)
        {
            lock (_lock)
            {
                foreach (List<OutboxMessage> list in _rows.Values)
                {
                    list.RemoveAll(row => row.Id == id);
                }
            }
        }

        public void Enqueue(params OutboxMessage[] rows)
        {
            lock (_lock)
            {
                foreach (OutboxMessage row in rows)
                {
                    if (!_rows.TryGetValue(row.Bucket, out List<OutboxMessage>? list))
                    {
                        _rows[row.Bucket] = list = [];
                    }

                    list.Add(row);
                }
            }
        }

        public Task WaitForEmptyAsync(TimeSpan timeout)
        {
            return _empty.Task.WaitAsync(timeout);
        }

        public Task WaitForBucketEmptyAsync(int bucket, TimeSpan timeout)
        {
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (!_rows.TryGetValue(bucket, out List<OutboxMessage>? list) || list.Count == 0)
                {
                    return Task.CompletedTask;
                }

                _bucketWaiters.Add((bucket, waiter));
            }

            return waiter.Task.WaitAsync(timeout);
        }

        public async ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(
            OutboxLeaseRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Interlocked.Increment(ref _leaseCalls);
            OnLeaseCall?.Invoke();
            if (Clock is not null)
            {
                LeaseCallTimestamps.Enqueue(Clock.GetTimestamp());
            }

            return Volatile.Read(ref _owned) ?? _ownedBuckets;
        }

        public async ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(
            IReadOnlyList<int> buckets, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            int call = Interlocked.Increment(ref _probeCalls);
            if (ProbeAlwaysFails || FailingProbes.Contains(call) || ProbeFails?.Invoke(call) == true)
            {
                throw new InvalidOperationException("Simulated throttled probe.");
            }

            lock (_lock)
            {
                return [.. buckets.Where(bucket => _rows.TryGetValue(bucket, out List<OutboxMessage>? list) && list.Count > 0)];
            }
        }

        public async ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(
            int bucket, int maxCount, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_lock)
            {
                if (!_rows.TryGetValue(bucket, out List<OutboxMessage>? list) || list.Count == 0)
                {
                    return [];
                }

                FetchSizes.Enqueue(maxCount);
                return list.GetRange(0, Math.Min(maxCount, list.Count));
            }
        }

        public async ValueTask MarkPublishedAsync(
            int bucket, IReadOnlyList<OutboxMessage> publishedMessages, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_lock)
            {
                List<OutboxMessage> list = _rows[bucket];
                foreach (OutboxMessage message in publishedMessages)
                {
                    MarkedIds.Enqueue(message.Id);
                    list.RemoveAll(row => row.Id == message.Id);
                }

                for (int index = _bucketWaiters.Count - 1; index >= 0; index--)
                {
                    if (_bucketWaiters[index].Bucket == bucket && list.Count == 0)
                    {
                        _bucketWaiters[index].Empty.TrySetResult();
                        _bucketWaiters.RemoveAt(index);
                    }
                }

                if (_rows.Values.All(rows => rows.Count == 0))
                {
                    _empty.TrySetResult();
                }
            }
        }
    }

    /// <summary>
    /// Behaves as <see cref="DekafOutboxPublisher"/> does: every row of the batch is sent at
    /// once, so the rows behind a rejected one are delivered although the acknowledged prefix
    /// stops in front of it.
    /// </summary>
    private sealed class ConcurrentSendPublisher : IOutboxPublisher
    {
        private readonly ConcurrentDictionary<long, int> _deliveries = new();
        private readonly ConcurrentDictionary<long, byte> _rejected = new();
        private int _rejectedAttempts;

        public int AttemptsToAwait
        {
            get; init;
        } = int.MaxValue;
        public Action<long>? BeforePublish
        {
            get; init;
        }
        public TaskCompletionSource AttemptsReached
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reject(long id)
        {
            _rejected[id] = 0;
        }
        public void Accept(long id)
        {
            _rejected.TryRemove(id, out _);
        }
        public int Deliveries(long id)
        {
            return _deliveries.GetValueOrDefault(id);
        }
        public int RejectedAttempts => Volatile.Read(ref _rejectedAttempts);

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask<OutboxPublishResult> PublishAsync(
            IReadOnlyList<OutboxMessage> messages, string messageIdHeaderName,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            int acked = 0;
            Exception? firstError = null;
            for (int index = 0; index < messages.Count; index++)
            {
                BeforePublish?.Invoke(messages[index].Id);
                if (_rejected.ContainsKey(messages[index].Id))
                {
                    firstError ??= new InvalidOperationException("Simulated MESSAGE_TOO_LARGE.");
                    if (Interlocked.Increment(ref _rejectedAttempts) >= AttemptsToAwait)
                    {
                        AttemptsReached.TrySetResult();
                    }

                    continue;
                }

                _deliveries.AddOrUpdate(messages[index].Id, 1, static (_, count) => count + 1);
                if (firstError is null)
                {
                    acked++;
                }
            }

            return new OutboxPublishResult(acked, firstError);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PausedPublisher : IOutboxPublisher
    {
        internal TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<OutboxPublishResult> Completion
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<OutboxPublishResult> PublishAsync(IReadOnlyList<OutboxMessage> messages,
            string messageIdHeaderName, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return new ValueTask<OutboxPublishResult>(Completion.Task);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RenewableStore(ManualTimeProvider time) : IOutboxStore, IOutboxLeaseRenewalStore
    {
        private static readonly IReadOnlyList<int> s_buckets = [0];
        private readonly OutboxMessage[] _batch = [new()
        { Id = 1, MessageId = Guid.NewGuid(), Bucket = 0, Topic = "topic", CreatedAtUtc = DateTimeOffset.UnixEpoch }];
        private int _markCount;
        private int _renewals;
        private int _acquisitions;

        internal int ThrowingRenewals
        {
            get; init;
        }
        internal int MarkCount => Volatile.Read(ref _markCount);
        internal TaskCompletionSource RenewalAttempted
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondAcquisition
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(OutboxLeaseRequest request,
            CancellationToken cancellationToken = default)
        {
            _ = time;
            if (Interlocked.Increment(ref _acquisitions) == 2)
            {
                SecondAcquisition.TrySetResult();
            }

            return ValueTask.FromResult(s_buckets);
        }

        public ValueTask<bool> RenewBucketLeasesAsync(OutboxLeaseRequest request, IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            bool throws = Interlocked.Increment(ref _renewals) <= ThrowingRenewals;
            RenewalAttempted.TrySetResult();
            return throws
                ? ValueTask.FromException<bool>(new InvalidOperationException("Simulated throttled renewal."))
                : ValueTask.FromResult(true);
        }

        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyList<int>>(MarkCount == 0 ? s_buckets : []);
        }

        public ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(int bucket, int maxCount,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(_batch);
        }

        public ValueTask MarkPublishedAsync(int bucket, IReadOnlyList<OutboxMessage> publishedMessages,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _markCount);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Fails once, when all but <paramref name="left"/> of the wait has passed.</summary>
    private sealed class LateFailingNotifier(ManualTimeProvider time, TimeSpan left) : IOutboxNotifier
    {
        private int _failed;

        public void NotifyCommitted()
        {
        }

        public async ValueTask WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                time.Advance(timeout - left);
                throw new InvalidOperationException("Simulated notifier failure.");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ThrowingNotifier : IOutboxBucketNotifier
    {
        private int _ownershipCalls;

        internal TaskCompletionSource Waited
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int OwnershipCalls => Volatile.Read(ref _ownershipCalls);

        public void NotifyCommitted()
        {
        }
        public void NotifyCommitted(IReadOnlySet<int> buckets)
        {
        }
        public void NotifyCommitted(int bucket)
        {
        }

        public void SetOwnedBuckets(IReadOnlyList<int> buckets)
        {
            Interlocked.Increment(ref _ownershipCalls);
            throw new InvalidOperationException("Simulated notifier failure.");
        }

        public ValueTask WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Waited.TrySetResult();
            throw new InvalidOperationException("Simulated notifier failure.");
        }
    }
}
