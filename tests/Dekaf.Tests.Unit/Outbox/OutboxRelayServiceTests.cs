using System.Collections.Concurrent;
using Dekaf.Outbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Outbox;

public class OutboxRelayServiceTests
{
    private static readonly TimeSpan s_signalTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_maximumTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    [Test]
    public async Task Restart_DrainsPersistedRowsWithoutNotification()
    {
        var time = new ManualTimeProvider();
        var store = new FakeStore();
        var options = new OutboxRelayOptions { MaxPublishDuration = TimeSpan.FromSeconds(5) };
        using (var notifier = new OutboxNotifier(time))
        using (var first = new OutboxRelayService(store, new FakePublisher(), options,
            NullLogger<OutboxRelayService>.Instance, time, notifier))
        {
            await first.StartAsync(CancellationToken.None);
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(1));
            await first.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }

        store.Enqueue(Row(1));
        using var restartedNotifier = new OutboxNotifier(time);
        var publisher = new FakePublisher();
        using var restarted = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, restartedNotifier);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1 });
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task IdlePolling_UsesConfiguredCadence()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new FakeStore();
        var options = new OutboxRelayOptions
        {
            PollInterval = TimeSpan.FromSeconds(2),
            MaxPublishDuration = TimeSpan.FromSeconds(5)
        };
        using var relay = new OutboxRelayService(store, new FakePublisher(), options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            for (int expected = 1; expected <= 3; expected++)
            {
                await time.WaitForTimerAsync(options.PollInterval);
                await Assert.That(store.ProbeCalls).IsEqualTo(expected);
                time.Advance(TimeSpan.FromSeconds(1));
                await Assert.That(store.ProbeCalls).IsEqualTo(expected);
                time.Advance(TimeSpan.FromSeconds(1));
            }
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task IdleRelay_DiscoversCommitImmediatelyOrThroughFallback(bool notify)
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new FakeStore();
        var publisher = new FakePublisher();
        var options = new OutboxRelayOptions { BatchSize = 2, MaxPublishDuration = TimeSpan.FromSeconds(5) };
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(1));
            await Assert.That(store.ProbeCalls).IsEqualTo(1);
            store.Enqueue(Row(1), Row(2), Row(3));
            if (notify)
            {
                notifier.NotifyCommitted();
            }
            else
            {
                time.Advance(TimeSpan.FromMilliseconds(999));
                await Assert.That(store.ProbeCalls).IsEqualTo(1);
                await Assert.That(publisher.PublishCalls).IsEqualTo(0);
                time.Advance(TimeSpan.FromMilliseconds(1));
            }

            await store.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2, 3 });
            await Assert.That(publisher.PublishCalls).IsEqualTo(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task CommitNotifications_DoNotBringAFailedBucketsRetryForward()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new FakeStore();
        store.Enqueue(Row(1));
        var publisher = new FakePublisher { FailFirstCalls = 1 };
        // A poll interval past the backoff, so the only timer the relay waits on is the retry.
        var options = new OutboxRelayOptions
        {
            ErrorBackoff = TimeSpan.FromSeconds(3),
            PollInterval = TimeSpan.FromMinutes(1),
            MaxPublishDuration = TimeSpan.FromSeconds(5)
        };
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(TimeSpan.FromSeconds(3));
            // Each commit wakes the parked relay, which runs a cycle that skips the backing-off
            // bucket and parks again on a fresh 3s wait. Send the next commit only once that
            // wait is armed: the relay computes the wait from the clock and arms it later, so
            // advancing the clock while a cycle is still running would arm the retry a whole
            // step late, past the last Advance, and the retry would never fire.
            for (int index = 0; index < 100; index++)
            {
                notifier.NotifyCommitted();
                await time.WaitForTimerAsync(TimeSpan.FromSeconds(3));
            }

            time.Advance(TimeSpan.FromSeconds(2));
            await Assert.That(publisher.PublishCalls).IsEqualTo(1);
            await Assert.That(store.Rows(0).Count).IsEqualTo(1);
            time.Advance(TimeSpan.FromSeconds(1));
            await store.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishCalls).IsEqualTo(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(60 * 24 * 60)] // 60 days, longer than a timer accepts
    public async Task IdleRelay_ConfiguredPollingPreservesLeaseRenewalDeadline(int pollMinutes)
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new FakeStore();
        var options = new OutboxRelayOptions
        {
            PollInterval = TimeSpan.FromMinutes(pollMinutes),
            MaxPublishDuration = TimeSpan.FromSeconds(5)
        };
        using var relay = new OutboxRelayService(store, new FakePublisher(), options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(options.LeaseRenewInterval);
            await Assert.That(store.LeaseCalls).IsEqualTo(1);
            time.Advance(options.LeaseRenewInterval);
            await time.WaitForTimerAsync(options.LeaseRenewInterval);
            await Assert.That(store.LeaseCalls).IsEqualTo(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task PendingProbeOutlastingLease_PreservesErrorBackoffDespiteNotifications()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new FakeStore();
        store.Enqueue(Row(1));
        store.OnPendingReturned = () =>
        {
            store.OnPendingReturned = null;
            time.Advance(TimeSpan.FromSeconds(65));
        };
        var publisher = new FakePublisher();
        var options = new OutboxRelayOptions
        {
            ErrorBackoff = TimeSpan.FromSeconds(3),
            LeaseDuration = TimeSpan.FromSeconds(60),
            MaxPublishDuration = TimeSpan.FromSeconds(5)
        };
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(options.ErrorBackoff);
            notifier.NotifyCommitted();
            time.Advance(TimeSpan.FromSeconds(2));
            await Assert.That(store.LeaseCalls).IsEqualTo(1);
            await Assert.That(publisher.PublishCalls).IsEqualTo(0);
            time.Advance(TimeSpan.FromSeconds(1));
            await store.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(store.LeaseCalls).IsEqualTo(2);
            await Assert.That(publisher.PublishCalls).IsEqualTo(1);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    private static OutboxRelayOptions FastOptions(int bucketCount = 1, int batchSize = 500)
    {
        return new()
        {
            BucketCount = bucketCount,
            BatchSize = batchSize,
            PollInterval = TimeSpan.FromMilliseconds(1),
            ErrorBackoff = TimeSpan.FromMilliseconds(1),
            LeaseDuration = TimeSpan.FromSeconds(60),
            LeaseRenewInterval = TimeSpan.FromSeconds(20),
            MaxPublishDuration = TimeSpan.FromSeconds(5),
            RelayId = "test-relay"
        };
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

    [Test]
    public async Task Constructor_RenewIntervalNotBelowLeaseDuration_Throws()
    {
        var options = new OutboxRelayOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(5),
            LeaseRenewInterval = TimeSpan.FromSeconds(5)
        };

        await Assert.That(() => new OutboxRelayService(
                new FakeStore(), new FakePublisher(), options,
                NullLogger<OutboxRelayService>.Instance))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments(nameof(OutboxRelayOptions.ErrorBackoff))]
    [Arguments(nameof(OutboxRelayOptions.LeaseRenewInterval))]
    public async Task Constructor_DelayBeyondTimerLimit_Throws(string option)
    {
        TimeSpan tooLong = s_maximumTimerDuration + TimeSpan.FromTicks(1);

        ArgumentOutOfRangeException? exception = await Assert.That(() => new OutboxRelayService(
            new FakeStore(), new FakePublisher(), CreateDelayOptions(option, tooLong),
            NullLogger<OutboxRelayService>.Instance)).Throws<ArgumentOutOfRangeException>();

        await Assert.That(exception!.ParamName).IsEqualTo(option);
    }

    [Test]
    [Arguments(nameof(OutboxRelayOptions.ErrorBackoff))]
    [Arguments(nameof(OutboxRelayOptions.LeaseRenewInterval))]
    public async Task Options_MaximumDelayCanCreateRuntimeTimer(string option)
    {
        OutboxRelayOptions options = CreateDelayOptions(option, s_maximumTimerDuration);
        options.Validate();

        using var cancellation = new CancellationTokenSource();
        TimeSpan configured = option == nameof(OutboxRelayOptions.ErrorBackoff)
            ? options.ErrorBackoff
            : options.LeaseRenewInterval;
        var delay = Task.Delay(configured, TimeProvider.System, cancellation.Token);
        cancellation.Cancel();
        await Assert.That(async () => await delay).Throws<OperationCanceledException>();
    }

    private static OutboxRelayOptions CreateDelayOptions(string option, TimeSpan value)
    {
        return option == nameof(OutboxRelayOptions.ErrorBackoff)
            ? new OutboxRelayOptions { ErrorBackoff = value, MaxPublishDuration = TimeSpan.FromSeconds(1) }
            : new OutboxRelayOptions
            {
                LeaseRenewInterval = value,
                LeaseDuration = TimeSpan.FromDays(120),
                MaxPublishDuration = TimeSpan.FromSeconds(1)
            };
    }

    [Test]
    public async Task Constructor_RelayIdOverContractBound_Throws()
    {
        // An oversized relay id must fail at startup: stores size their lease/heartbeat
        // columns to MaxRelayIdLength, so it could never be written and the relay would
        // otherwise back off forever.
        var options = new OutboxRelayOptions
        {
            RelayId = new string('r', OutboxRelayOptions.MaxRelayIdLength + 1)
        };

        await Assert.That(() => new OutboxRelayService(
                new FakeStore(), new FakePublisher(), options,
                NullLogger<OutboxRelayService>.Instance))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Relay_PublishesBatchAndMarksAllIds()
    {
        var store = new FakeStore();
        store.Enqueue(Row(1), Row(2), Row(3));
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2, 3 });
        await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2, 3 });
        await Assert.That(store.Rows(0)).IsEmpty();
    }

    [Test]
    public async Task Relay_PartialAck_MarksOnlyContiguousPrefix()
    {
        var store = new FakeStore();
        store.Enqueue(Row(1), Row(2), Row(3));
        // Row 3 permanently fails, so only the contiguous prefix 1,2 may ever be marked.
        var publisher = new FakePublisher { FailIds = [3] };

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.Marked.Task.WaitAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
        await Assert.That(store.Rows(0).Count).IsEqualTo(1);
        await Assert.That(store.Rows(0)[0].Id).IsEqualTo(3L);
    }

    [Test]
    public async Task Relay_FailedRowsRetryNextCycleInOrder()
    {
        var store = new FakeStore();
        store.Enqueue(Row(1), Row(2));
        // First publish call acks nothing; every later call acks everything.
        var publisher = new FakePublisher { FailFirstCalls = 1 };

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
        await Assert.That(publisher.PublishCalls).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task Relay_PublisherInitFailure_RetriesInsteadOfFaulting()
    {
        var store = new FakeStore();
        store.Enqueue(Row(1));
        // Broker unreachable at process start: the relay must back off and retry, not fault.
        var publisher = new FakePublisher { FailFirstInitCalls = 2 };

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1 });
        await Assert.That(publisher.InitCalls).IsEqualTo(3);
    }

    [Test]
    public async Task Relay_StoreFailure_BacksOffAndRecovers()
    {
        var store = new FakeStore { FailFirstLeaseCalls = 2 };
        store.Enqueue(Row(1));
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1 });
        await Assert.That(store.LeaseCalls).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task Relay_MultipleBuckets_EachDrainedIndependently()
    {
        var store = new FakeStore(ownedBuckets: [0, 1]);
        store.Enqueue(Row(1, bucket: 0), Row(2, bucket: 1), Row(3, bucket: 1));
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions(bucketCount: 2)))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        long[] marked = store.MarkedIds.ToArray();
        Array.Sort(marked);
        await Assert.That(marked).IsEquivalentTo(new long[] { 1, 2, 3 });
    }

    [Test]
    public async Task Relay_LongBacklog_RenewsLeaseBetweenBatches()
    {
        var time = new FakeOutboxTimeProvider();
        var store = new FakeStore();
        store.Enqueue(Row(1), Row(2));
        // Each served batch jumps past the renew interval (20s < 60s lease duration): the
        // drain loop must stop so the next cycle renews before the lease can expire, instead
        // of publishing a long backlog on an aging lease.
        int leaseCallsAtLastBatch = 0;
        store.OnBatchReturned = () =>
        {
            leaseCallsAtLastBatch = store.LeaseCalls;
            time.Advance(TimeSpan.FromSeconds(25));
        };
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions(batchSize: 1), time))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
        // The second single-row batch must only have been fetched after a lease renewal.
        await Assert.That(leaseCallsAtLastBatch).IsEqualTo(2);
    }

    [Test]
    public async Task Relay_SlowLeaseRenewal_StillPublishes_NoLivelock()
    {
        var time = new FakeOutboxTimeProvider();
        var store = new FakeStore();
        store.Enqueue(Row(1), Row(2));
        // Every acquisition takes longer than the renew interval (25s > 20s, < 60s lease
        // duration), so each lease is already renewal-due the moment it is acquired. The
        // relay must still publish - one batch per cycle - instead of renewing forever.
        store.OnLeaseAcquired = () => time.Advance(TimeSpan.FromSeconds(25));
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions(batchSize: 1), time))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
    }

    [Test]
    public async Task Relay_AcquisitionOutlastingLeaseDuration_PausesInsteadOfPublishingDead()
    {
        var time = new FakeOutboxTimeProvider();
        var store = new FakeStore();
        store.Enqueue(Row(1));
        // The first two acquisitions take longer than the whole 60s lease duration: their
        // leases are dead on arrival and publishing under them would break single-writer.
        // The relay must pause (no publish) and recover once the store speeds up.
        int acquisitions = 0;
        store.OnLeaseAcquired = () =>
        {
            if (++acquisitions <= 2)
            {
                time.Advance(TimeSpan.FromSeconds(65));
            }
        };
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions(), time))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1 });
        // Exactly one publish: nothing was published under the two dead leases.
        await Assert.That(publisher.PublishCalls).IsEqualTo(1);
        await Assert.That(store.LeaseCalls).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task Relay_BatchFetchOutlastingLease_DiscardsBatchInsteadOfPublishing()
    {
        var time = new FakeOutboxTimeProvider();
        var store = new FakeStore();
        store.Enqueue(Row(1));
        // The first two batch fetches stall past the whole 60s lease: their rows must be
        // discarded unpublished (a peer may own the bucket) and republished after recovery.
        int fetches = 0;
        store.OnBatchReturned = () =>
        {
            if (++fetches <= 2)
            {
                time.Advance(TimeSpan.FromSeconds(65));
            }
        };
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions(), time))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        await Assert.That(store.MarkedIds.ToArray()).IsEquivalentTo(new long[] { 1 });
        // Exactly one publish: the two stalled fetches never reached the publisher.
        await Assert.That(publisher.PublishCalls).IsEqualTo(1);
    }

    [Test]
    public async Task Relay_MarksSameInstancesReturnedByStore_SoStoresCanSubclass()
    {
        // NoSQL stores identify rows by downcasting to their own OutboxMessage subclass;
        // that only works if the relay passes back the exact instances the store returned.
        var store = new FakeStore();
        var first = new SubclassedRow { MessageId = Guid.NewGuid(), Bucket = 0, Topic = "topic", Value = [1], CreatedAtUtc = DateTimeOffset.UnixEpoch, Id = 1, NativeId = "doc-1" };
        var second = new SubclassedRow { MessageId = Guid.NewGuid(), Bucket = 0, Topic = "topic", Value = [1], CreatedAtUtc = DateTimeOffset.UnixEpoch, Id = 2, NativeId = "doc-2" };
        store.Enqueue(first, second);
        var publisher = new FakePublisher();

        await using (await StartRelayAsync(store, publisher, FastOptions()))
        {
            await store.WaitForEmptyAsync(s_signalTimeout);
        }

        OutboxMessage[] marked = store.MarkedMessages.ToArray();
        await Assert.That(marked.Length).IsEqualTo(2);
        await Assert.That(ReferenceEquals(marked[0], first)).IsTrue();
        await Assert.That(ReferenceEquals(marked[1], second)).IsTrue();
        await Assert.That(((SubclassedRow)marked[0]).NativeId).IsEqualTo("doc-1");
    }

    [Test]
    public async Task ShortBatch_WithHasMore_IsReadAgainWithoutWaitingForThePollInterval()
    {
        // The clock never moves, so only an immediate re-read can drain the rows behind the
        // first page.
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new PagedStore(pageSize: 2, reportsMore: true);
        store.Inner.Enqueue(Row(1), Row(2), Row(3), Row(4), Row(5));
        var publisher = new FakePublisher();
        using var relay = new OutboxRelayService(store, publisher, new OutboxRelayOptions { MaxPublishDuration = TimeSpan.FromSeconds(5) },
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await store.Inner.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2, 3, 4, 5 });
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task ShortBatch_WithoutHasMore_WaitsForThePollInterval()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        var store = new PagedStore(pageSize: 2, reportsMore: false);
        store.Inner.Enqueue(Row(1), Row(2), Row(3));
        var options = new OutboxRelayOptions { MaxPublishDuration = TimeSpan.FromSeconds(5) };
        using var relay = new OutboxRelayService(store, new FakePublisher(), options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            // A short batch that reports nothing more ends the bucket's sweep until the next poll.
            await time.WaitForTimerAsync(options.PollInterval);
            await Assert.That(store.Inner.Rows(0).Count).IsEqualTo(1);
            time.Advance(options.PollInterval);
            await store.Inner.WaitForEmptyAsync(s_signalTimeout);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task EmptyBatch_WithHasMore_IsReadAgainAtOnce()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        // The first read is cut to nothing, as when a row commits in front of everything a
        // read returned; the rows are still pending.
        var store = new PagedStore(pageSize: 10, reportsMore: true) { EmptyReads = 1 };
        store.Inner.Enqueue(Row(1), Row(2));
        var publisher = new FakePublisher();
        using var relay = new OutboxRelayService(store, publisher, new OutboxRelayOptions { MaxPublishDuration = TimeSpan.FromSeconds(5) },
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await store.Inner.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    [Test]
    public async Task RepeatedEmptyBatches_WithHasMore_AreReadTwicePerPollInterval()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        // A store that keeps cutting every read to nothing while reporting more rows must not
        // spin the relay: two reads, then the bucket waits for the next poll.
        var store = new PagedStore(pageSize: 10, reportsMore: true) { EmptyReads = 4 };
        store.Inner.Enqueue(Row(1), Row(2));
        var publisher = new FakePublisher();
        var options = new OutboxRelayOptions { MaxPublishDuration = TimeSpan.FromSeconds(5) };
        using var relay = new OutboxRelayService(store, publisher, options,
            NullLogger<OutboxRelayService>.Instance, time, notifier);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await time.WaitForTimerAsync(options.PollInterval);
            await Assert.That(store.Reads).IsEqualTo(2);
            await Assert.That(store.Inner.Rows(0).Count).IsEqualTo(2);

            time.Advance(options.PollInterval);
            await time.WaitForTimerAsync(options.PollInterval);
            await Assert.That(store.Reads).IsEqualTo(4);
            await Assert.That(store.Inner.Rows(0).Count).IsEqualTo(2);

            time.Advance(options.PollInterval);
            await store.Inner.WaitForEmptyAsync(s_signalTimeout);
            await Assert.That(publisher.PublishedIds.ToArray()).IsEquivalentTo(new long[] { 1, 2 });
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None).WaitAsync(s_signalTimeout);
        }
    }

    /// <summary>
    /// Returns at most <c>pageSize</c> rows per fetch, as a store bounded by a page size does.
    /// </summary>
    private sealed class PagedStore(int pageSize, bool reportsMore) : IOutboxStore, IOutboxBatchStore
    {
        private int _reads;

        public FakeStore Inner
        {
            get;
        } = new();

        public int EmptyReads
        {
            get; set;
        }

        public int Reads => Volatile.Read(ref _reads);

        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(
            OutboxLeaseRequest request, CancellationToken cancellationToken = default)
        {
            return Inner.AcquireBucketLeasesAsync(request, cancellationToken);
        }

        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(
            IReadOnlyList<int> buckets, CancellationToken cancellationToken = default)
        {
            return Inner.GetBucketsWithPendingAsync(buckets, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(
            int bucket, int maxCount, CancellationToken cancellationToken = default)
        {
            return (await GetNextBatchWithContinuationAsync(bucket, maxCount, cancellationToken)).Messages;
        }

        public async ValueTask<OutboxBatch> GetNextBatchWithContinuationAsync(
            int bucket, int maxCount, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (EmptyReads > 0)
            {
                EmptyReads--;
                return new OutboxBatch([], hasMore: true);
            }

            IReadOnlyList<OutboxMessage> batch = await Inner.GetNextBatchAsync(bucket, Math.Min(maxCount, pageSize), cancellationToken);
            return new OutboxBatch(batch, reportsMore && Inner.Rows(bucket).Count > batch.Count);
        }

        public ValueTask MarkPublishedAsync(
            int bucket, IReadOnlyList<OutboxMessage> publishedMessages, CancellationToken cancellationToken = default)
        {
            return Inner.MarkPublishedAsync(bucket, publishedMessages, cancellationToken);
        }
    }

    private sealed class SubclassedRow : OutboxMessage
    {
        public required string NativeId
        {
            get; init;
        }
    }

    private static async Task<RelayHandle> StartRelayAsync(
        FakeStore store, FakePublisher publisher, OutboxRelayOptions options, TimeProvider? timeProvider = null)
    {
        var relay = new OutboxRelayService(
            store, publisher, options, NullLogger<OutboxRelayService>.Instance, timeProvider);
        await relay.StartAsync(CancellationToken.None);
        return new RelayHandle(relay);
    }

    private sealed class RelayHandle(OutboxRelayService relay) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(s_signalTimeout);
            await relay.StopAsync(cts.Token);
            relay.Dispose();
        }
    }

    private sealed class FakeStore : IOutboxStore
    {
        private readonly object _lock = new();
        private readonly Dictionary<int, List<OutboxMessage>> _rows = [];
        private readonly IReadOnlyList<int> _ownedBuckets;
        private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _leaseCalls;
        private int _probeCalls;

        public FakeStore(IReadOnlyList<int>? ownedBuckets = null)
        {
            _ownedBuckets = ownedBuckets ?? [0];
        }

        public TaskCompletionSource Marked
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<long> MarkedIds
        {
            get;
        } = [];
        public ConcurrentQueue<OutboxMessage> MarkedMessages
        {
            get;
        } = [];
        public int FailFirstLeaseCalls
        {
            get; init;
        }
        public int LeaseCalls => Volatile.Read(ref _leaseCalls);
        public int ProbeCalls => Volatile.Read(ref _probeCalls);

        /// <summary>Invoked after each non-empty batch is served (e.g. to advance a fake clock).</summary>
        public Action? OnBatchReturned
        {
            get; set;
        }

        /// <summary>Invoked inside each successful lease acquisition (e.g. to simulate a slow store).</summary>
        public Action? OnLeaseAcquired
        {
            get; set;
        }

        public Action? OnPendingReturned
        {
            get; set;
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

        public IReadOnlyList<OutboxMessage> Rows(int bucket)
        {
            lock (_lock)
            {
                return _rows.TryGetValue(bucket, out List<OutboxMessage>? list) ? [.. list] : [];
            }
        }

        public async Task WaitForEmptyAsync(TimeSpan timeout)
        {
            await _empty.Task.WaitAsync(timeout);
        }

        public async ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(
            OutboxLeaseRequest request, CancellationToken cancellationToken = default)
        {
            // Yield so a permanently-busy relay cannot spin synchronously inside StartAsync.
            await Task.Yield();
            int call = Interlocked.Increment(ref _leaseCalls);
            if (call <= FailFirstLeaseCalls)
            {
                throw new InvalidOperationException("Simulated lease store outage.");
            }

            OnLeaseAcquired?.Invoke();
            return _ownedBuckets;
        }

        public async ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(
            IReadOnlyList<int> buckets, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Interlocked.Increment(ref _probeCalls);
            OnPendingReturned?.Invoke();
            lock (_lock)
            {
                var pending = new List<int>();
                for (int i = 0; i < buckets.Count; i++)
                {
                    if (_rows.TryGetValue(buckets[i], out List<OutboxMessage>? list) && list.Count > 0)
                    {
                        pending.Add(buckets[i]);
                    }
                }

                return pending;
            }
        }

        public async ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(
            int bucket, int maxCount, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            List<OutboxMessage> batch;
            lock (_lock)
            {
                if (!_rows.TryGetValue(bucket, out List<OutboxMessage>? list))
                {
                    return [];
                }

                batch = list.GetRange(0, Math.Min(maxCount, list.Count));
            }

            if (batch.Count > 0)
            {
                OnBatchReturned?.Invoke();
            }

            return batch;
        }

        public async ValueTask MarkPublishedAsync(
            int bucket, IReadOnlyList<OutboxMessage> publishedMessages, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_lock)
            {
                List<OutboxMessage> list = _rows[bucket];
                for (int i = 0; i < publishedMessages.Count; i++)
                {
                    long id = publishedMessages[i].Id;
                    MarkedIds.Enqueue(id);
                    MarkedMessages.Enqueue(publishedMessages[i]);
                    list.RemoveAll(r => r.Id == id);
                }

                bool anyLeft = false;
                foreach (List<OutboxMessage> rows in _rows.Values)
                {
                    anyLeft |= rows.Count > 0;
                }

                if (!anyLeft)
                {
                    _empty.TrySetResult();
                }
            }

            Marked.TrySetResult();
        }
    }

    private sealed class FakePublisher : IOutboxPublisher
    {
        private int _publishCalls;
        private int _initCalls;

        /// <summary>Ids that permanently fail; acking stops at the first one encountered.</summary>
        public HashSet<long> FailIds
        {
            get; init;
        } = [];

        /// <summary>The first N publish calls ack nothing and report a failure.</summary>
        public int FailFirstCalls
        {
            get; init;
        }

        /// <summary>The first N initialization attempts throw (broker unreachable at start).</summary>
        public int FailFirstInitCalls
        {
            get; init;
        }

        public int PublishCalls => Volatile.Read(ref _publishCalls);
        public int InitCalls => Volatile.Read(ref _initCalls);
        public ConcurrentQueue<long> PublishedIds
        {
            get;
        } = [];

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _initCalls) <= FailFirstInitCalls)
            {
                return ValueTask.FromException(new InvalidOperationException("Simulated broker unreachable."));
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask<OutboxPublishResult> PublishAsync(
            IReadOnlyList<OutboxMessage> messages, string messageIdHeaderName,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            int call = Interlocked.Increment(ref _publishCalls);
            if (call <= FailFirstCalls)
            {
                return new OutboxPublishResult(0, new InvalidOperationException("Simulated broker outage."));
            }

            int acked = 0;
            for (int i = 0; i < messages.Count; i++)
            {
                if (FailIds.Contains(messages[i].Id))
                {
                    return new OutboxPublishResult(acked, new InvalidOperationException("Simulated per-record failure."));
                }

                PublishedIds.Enqueue(messages[i].Id);
                acked++;
            }

            return new OutboxPublishResult(acked, null);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
