using System.Threading.Channels;
using Dekaf.Outbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Outbox;

/// <summary>
/// A lease renewal that keeps the same buckets is routine: it must not add a pending-bucket
/// probe to the poll interval, drop readiness the relay already knows, or leave a renewal
/// timer counting from the lease it replaced.
/// </summary>
public sealed class OutboxSteadyRenewalTests
{
    private static readonly TimeSpan s_renewInterval = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(NotifierKind.None)]
    [Arguments(NotifierKind.BucketHints)]
    public async Task SteadyRenewal_DoesNotProbeBeforePollInterval(NotifierKind notifier)
    {
        using var fixture = new Fixture(notifier, pollInterval: TimeSpan.FromMinutes(5));
        await fixture.Cycle();
        await Assert.That(fixture.Store.Probes).IsEqualTo(1);

        for (int renewal = 1; renewal <= 3; renewal++)
        {
            fixture.Time.Advance(s_renewInterval);
            await fixture.Cycle();
        }

        await Assert.That(fixture.Store.Acquisitions).IsEqualTo(4);
        await Assert.That(fixture.Store.Probes).IsEqualTo(1);

        fixture.Time.Advance(TimeSpan.FromMinutes(5) - (3 * s_renewInterval));
        await fixture.Cycle();
        await Assert.That(fixture.Store.Probes).IsEqualTo(2);
    }

    [Test]
    public async Task CustomNotifier_StillProbesEmptyReadyListOnEveryCycle()
    {
        // A custom notifier's wake-up names no bucket, so an empty ready list is probed.
        using var fixture = new Fixture(NotifierKind.Custom, pollInterval: TimeSpan.FromMinutes(5));
        await fixture.Cycle();
        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();
        await Assert.That(fixture.Store.Probes).IsEqualTo(2);
        // The same buckets need no new ownership snapshot.
        await Assert.That(fixture.Custom!.OwnedSnapshots).IsEqualTo(1);
    }

    [Test]
    public async Task FailedOwnershipSnapshot_IsSentAgainAtNextSteadyRenewal()
    {
        using var fixture = new Fixture(NotifierKind.Custom, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Custom!.FailSnapshots = 1;
        await fixture.Cycle();
        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();
        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();

        // The failed one, its retry, and nothing for the renewal after that.
        await Assert.That(fixture.Custom.OwnedSnapshots).IsEqualTo(2);
    }

    [Test]
    public async Task FirstAcquisition_WithNoBuckets_SendsEmptyOwnershipSnapshot()
    {
        // A standby relay owns nothing. Until it says so, the notifier treats every bucket as
        // owned and wakes the standby for commits to other relays' buckets.
        using var fixture = new Fixture(NotifierKind.Custom, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Store.Owned = [];
        await fixture.Cycle();
        await Assert.That(fixture.Custom!.OwnedSnapshots).IsEqualTo(1);

        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();
        await Assert.That(fixture.Custom.OwnedSnapshots).IsEqualTo(1);
    }

    [Test]
    [Arguments(NotifierKind.None)]
    [Arguments(NotifierKind.BucketHints)]
    [Arguments(NotifierKind.Custom)]
    public async Task RenewalThatGainsBucket_Probes(NotifierKind notifier)
    {
        using var fixture = new Fixture(notifier, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Store.Owned = [0];
        fixture.Add(0, 1);
        await fixture.Cycle();
        await Assert.That(fixture.Store.Probes).IsEqualTo(1);

        fixture.Add(1, 1);
        fixture.Store.Owned = [0, 1];
        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();

        await Assert.That(fixture.Store.Probes).IsEqualTo(2);
        await Assert.That(fixture.Store.Rows[1]).IsEmpty();
        await Assert.That(fixture.Custom?.OwnedSnapshots ?? 2).IsEqualTo(2);
    }

    [Test]
    [Arguments(NotifierKind.None)]
    [Arguments(NotifierKind.BucketHints)]
    [Arguments(NotifierKind.Custom)]
    public async Task SteadyRenewal_KeepsFullBucketReady(NotifierKind notifier)
    {
        using var fixture = new Fixture(notifier, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Add(0, 3 * Fixture.BatchSize);
        await fixture.Cycle();
        await Assert.That(fixture.Store.Probes).IsEqualTo(1);
        await Assert.That(fixture.Store.Rows[0].Count).IsEqualTo(2 * Fixture.BatchSize);

        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();

        await Assert.That(fixture.Store.Acquisitions).IsEqualTo(2);
        await Assert.That(fixture.Store.Probes).IsEqualTo(1);
        await Assert.That(fixture.Store.Rows[0].Count).IsEqualTo(Fixture.BatchSize);
    }

    [Test]
    public async Task RenewalThatLosesBucket_DropsOnlyThatBucketsReadiness()
    {
        using var fixture = new Fixture(NotifierKind.None, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Add(0, 2 * Fixture.BatchSize);
        fixture.Add(1, 2 * Fixture.BatchSize);
        await fixture.Cycle();
        await Assert.That(fixture.Store.Fetches).IsEqualTo(2);

        fixture.Store.Owned = [1];
        fixture.Time.Advance(s_renewInterval);
        await fixture.Cycle();

        await Assert.That(fixture.Store.Probes).IsEqualTo(1);
        await Assert.That(fixture.Store.FetchedBuckets[^1]).IsEqualTo(1);
        await Assert.That(fixture.Store.Rows[0].Count).IsEqualTo(Fixture.BatchSize);
        await Assert.That(fixture.Store.Rows[1]).IsEmpty();
    }

    [Test]
    public async Task ExpiredLease_ReacquiringSameBuckets_Probes()
    {
        using var fixture = new Fixture(NotifierKind.None, pollInterval: TimeSpan.FromMinutes(5));
        fixture.Add(0, 2 * Fixture.BatchSize);
        await fixture.Cycle();

        // The relay stalled past LeaseDuration: a peer may have drained or refilled the bucket.
        fixture.Time.Advance(TimeSpan.FromSeconds(31));
        await fixture.Cycle();

        await Assert.That(fixture.Store.Probes).IsEqualTo(2);
    }

    [Test]
    public async Task NoNotifier_IdleWaitEndsAtPollIntervalAfterLastProbe()
    {
        var time = new ManualTimeProvider();
        var store = new Store();
        using var relay = new OutboxRelayService(store, new Publisher(), new OutboxRelayOptions
        {
            RelayId = "relay-a",
            BucketCount = 2,
            PollInterval = TimeSpan.FromSeconds(15)
        }, NullLogger<OutboxRelayService>.Instance, time);
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await Assert.That(await store.ProbeSignals.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).IsEqualTo(1);
            // Renewal is due before the poll.
            await time.WaitForArmedTimerAsync(s_renewInterval);
            time.Advance(s_renewInterval);
            // The renewal cycle does not probe, and the poll is due 15 s after the last probe.
            await time.WaitForArmedTimerAsync(TimeSpan.FromSeconds(5));
            await Assert.That(store.Probes).IsEqualTo(1);
            time.Advance(TimeSpan.FromSeconds(5));
            await Assert.That(await store.ProbeSignals.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).IsEqualTo(2);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task CarriedRenewalTimer_FiredAfterLeaseRefresh_DoesNotForceRenewal()
    {
        var time = new ManualTimeProvider();
        var store = new Store();
        var publisher = new Publisher { Held = true };
        using var relay = new OutboxRelayService(store, publisher,
            new OutboxRelayOptions { RelayId = "relay-a", BucketCount = 1 },
            NullLogger<OutboxRelayService>.Instance, time);
        store.Owned = [0];
        Func<Task> cycle = OutboxTestCycle.Bind(relay);
        store.Add(0, 1);
        await CycleWithHeldPublishAsync(cycle, publisher, time);
        await Assert.That(store.Rows[0]).IsEmpty();

        // The carried timer, armed by that publish, fires after the next refresh renewed
        // the leases. It counts from the old lease, so it must not renew them again.
        time.Advance(s_renewInterval);
        store.Add(0, 1);
        await CycleWithHeldPublishAsync(cycle, publisher, time);

        await Assert.That(store.Acquisitions).IsEqualTo(2);
        await Assert.That(store.Renewals).IsEqualTo(0);
        await Assert.That(store.Rows[0]).IsEmpty();
    }

    [Test]
    public async Task CarriedRenewalTimer_FiredWhileIdleAfterLeaseRefresh_DoesNotForceRenewal()
    {
        var time = new ManualTimeProvider();
        var store = new Store();
        var publisher = new Publisher { Held = true };
        using var relay = new OutboxRelayService(store, publisher,
            new OutboxRelayOptions { RelayId = "relay-a", BucketCount = 1, PollInterval = TimeSpan.FromMilliseconds(100) },
            NullLogger<OutboxRelayService>.Instance, time);
        store.Owned = [0];
        Func<Task> cycle = OutboxTestCycle.Bind(relay);
        await cycle();

        // A publish halfway through the lease arms the carried timer for 10 s later.
        time.Advance(TimeSpan.FromSeconds(5));
        store.Add(0, 1);
        await CycleWithHeldPublishAsync(cycle, publisher, time);
        // The refresh renews the leases before that timer is due; it then fires while idle.
        time.Advance(TimeSpan.FromSeconds(5));
        await cycle();
        time.Advance(TimeSpan.FromSeconds(6));
        store.Add(0, 1);
        await CycleWithHeldPublishAsync(cycle, publisher, time);

        await Assert.That(store.Acquisitions).IsEqualTo(2);
        await Assert.That(store.Renewals).IsEqualTo(0);
        await Assert.That(store.Rows[0]).IsEmpty();
    }

    /// <summary>
    /// Runs a cycle whose publish stays pending until the relay has armed a renewal timer for
    /// it, so the relay always waits on that timer rather than finding the publish complete.
    /// </summary>
    private static async Task CycleWithHeldPublishAsync(Func<Task> cycle, Publisher publisher, ManualTimeProvider time)
    {
        Task run = cycle();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Action release = await publisher.HeldPublishes.Reader.ReadAsync(timeout.Token);
        await time.WaitForArmedTimerAsync(s_renewInterval);
        release();
        await run;
    }

    public enum NotifierKind
    {
        None,
        BucketHints,
        Custom
    }

    private sealed class Fixture : IDisposable
    {
        public const int BatchSize = 4;
        private readonly OutboxRelayService _relay;
        private readonly OutboxNotifier? _hints;

        public Fixture(NotifierKind notifier, TimeSpan pollInterval)
        {
            IOutboxNotifier? relayNotifier = null;
            if (notifier == NotifierKind.BucketHints)
            {
                relayNotifier = _hints = new OutboxNotifier(Time, 2);
            }
            else if (notifier == NotifierKind.Custom)
            {
                relayNotifier = Custom = new CustomNotifier();
            }

            _relay = new OutboxRelayService(Store, new Publisher(),
                new OutboxRelayOptions { RelayId = "relay-a", BucketCount = 2, BatchSize = BatchSize, PollInterval = pollInterval },
                NullLogger<OutboxRelayService>.Instance, Time, relayNotifier);
            Cycle = OutboxTestCycle.Bind(_relay);
        }

        public FakeOutboxTimeProvider Time
        {
            get;
        } = new();

        public Store Store
        {
            get;
        } = new();

        public CustomNotifier? Custom
        {
            get;
        }

        public Func<Task> Cycle
        {
            get;
        }

        public void Add(int bucket, int count)
        {
            Store.Add(bucket, count);
        }

        public void Dispose()
        {
            _relay.Dispose();
            _hints?.Dispose();
        }
    }

    /// <summary>A notifier whose wake-ups carry no bucket, counting ownership snapshots.</summary>
    private sealed class CustomNotifier : IOutboxBucketNotifier
    {
        public int OwnedSnapshots;
        public int FailSnapshots;

        public void SetOwnedBuckets(IReadOnlyList<int> buckets)
        {
            OwnedSnapshots++;
            if (FailSnapshots > 0)
            {
                FailSnapshots--;
                throw new InvalidOperationException("snapshot failed");
            }
        }

        public void NotifyCommitted()
        {
        }

        public void NotifyCommitted(int bucket)
        {
        }

        public void NotifyCommitted(IReadOnlySet<int> buckets)
        {
        }

        public ValueTask WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Store : IOutboxStore, IOutboxLeaseRenewalStore
    {
        private long _id;
        public List<OutboxMessage>[] Rows
        {
            get;
        } = [[], []];
        public IReadOnlyList<int> Owned
        {
            get; set;
        } = [0, 1];
        public List<int> FetchedBuckets
        {
            get;
        } = [];
        public Channel<int> ProbeSignals
        {
            get;
        } = Channel.CreateUnbounded<int>();
        private int _probes;
        public int Probes => Volatile.Read(ref _probes);
        public int Acquisitions;
        public int Renewals;
        public int Fetches;

        public void Add(int bucket, int count)
        {
            for (int index = 0; index < count; index++)
            {
                Rows[bucket].Add(new OutboxMessage
                {
                    Id = ++_id,
                    MessageId = Guid.NewGuid(),
                    Bucket = bucket,
                    Topic = "test",
                    CreatedAtUtc = DateTimeOffset.UnixEpoch
                });
            }
        }

        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(OutboxLeaseRequest request, CancellationToken cancellationToken = default)
        {
            Acquisitions++;
            return new(Owned);
        }

        public ValueTask<bool> RenewBucketLeasesAsync(OutboxLeaseRequest request, IReadOnlyList<int> buckets, CancellationToken cancellationToken = default)
        {
            Renewals++;
            return new(true);
        }

        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(IReadOnlyList<int> buckets, CancellationToken cancellationToken = default)
        {
            ProbeSignals.Writer.TryWrite(Interlocked.Increment(ref _probes));
            return new(buckets.Where(bucket => Rows[bucket].Count > 0).ToArray());
        }

        public ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(int bucket, int maxCount, CancellationToken cancellationToken = default)
        {
            Fetches++;
            FetchedBuckets.Add(bucket);
            return new(Rows[bucket].Take(maxCount).ToArray());
        }

        public ValueTask MarkPublishedAsync(int bucket, IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken = default)
        {
            Rows[bucket].RemoveRange(0, messages.Count);
            return default;
        }
    }

    private sealed class Publisher : IOutboxPublisher
    {
        // Leaves each publish pending until the test releases it, so the relay waits on its
        // renewal timer while publication is in flight.
        public bool Held
        {
            get; init;
        }

        public Channel<Action> HeldPublishes
        {
            get;
        } = Channel.CreateUnbounded<Action>();

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask DisposeAsync()
        {
            return default;
        }

        public ValueTask<OutboxPublishResult> PublishAsync(IReadOnlyList<OutboxMessage> messages, string messageIdHeaderName, CancellationToken cancellationToken = default)
        {
            var result = new OutboxPublishResult(messages.Count, null);
            if (!Held)
            {
                return new(result);
            }

            var pending = new TaskCompletionSource<OutboxPublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            HeldPublishes.Writer.TryWrite(() => pending.TrySetResult(result));
            return new(pending.Task);
        }
    }
}
