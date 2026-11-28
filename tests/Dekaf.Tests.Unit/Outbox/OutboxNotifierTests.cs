using Dekaf.Outbox;

namespace Dekaf.Tests.Unit.Outbox;

public sealed class OutboxNotifierTests
{
    [Test]
    public async Task LargeOwnershipSnapshot_FiltersRemoteHints_AndCopiesUnsortedInput()
    {
        using var notifier = new OutboxNotifier(new ManualTimeProvider(), 2048);
        int[] owned = Enumerable.Range(0, 512).Select(index => 1022 - 2 * index).ToArray();
        notifier.SetOwnedBuckets(owned);
        await Assert.That(owned[0]).IsEqualTo(1022);
        owned[0] = 1023;
        int[] output = new int[3];
        notifier.NotifyReceived(1023);
        await Assert.That(notifier.DrainHints(output, out _)).IsEqualTo(0);
        notifier.NotifyReceived(0);
        notifier.NotifyReceived(512);
        notifier.NotifyReceived(1022);
        await Assert.That(notifier.DrainHints(output, out bool unknown)).IsEqualTo(3);
        await Assert.That(unknown).IsFalse();
        await Assert.That(output).IsEquivalentTo([0, 512, 1022]);
        notifier.SetOwnedBuckets([]);
        notifier.NotifyReceived(1022);
        await Assert.That(notifier.DrainHints(output, out _)).IsEqualTo(0);
        notifier.NotifyReceived(-1);
        notifier.DrainHints(output, out unknown);
        await Assert.That(unknown).IsTrue();
    }

    [Test]
    public async Task BucketHints_FilterRemoteCommits_ButPreserveFallbackAndUnknownHints()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        int[] owned = [0, 65];
        notifier.SetOwnedBuckets(owned);
        owned[0] = 1; // Ownership is copied, not retained from the caller.
        using var cancellation = new CancellationTokenSource();
        ValueTask waiting = notifier.WaitAsync(TimeSpan.FromSeconds(1), cancellation.Token);
        for (int index = 0; index < 100; index++)
        {
            notifier.NotifyCommitted(new HashSet<int> { 1, 64 });
        }

        await Assert.That(waiting.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        notifier.NotifyCommitted(new HashSet<int> { 65 });
        ValueTask local = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(local.IsCompletedSuccessfully).IsTrue();
        await local;
        notifier.SetOwnedBuckets([]);
        notifier.NotifyCommitted();
        ValueTask unknown = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(unknown.IsCompletedSuccessfully).IsTrue();
        await unknown;
    }

    [Test]
    public async Task DefaultPollInterval_IsOneSecond_AndCanBeOverridden()
    {
        await Assert.That(new OutboxRelayOptions().PollInterval).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(new OutboxRelayOptions { PollInterval = TimeSpan.FromMilliseconds(20) }.PollInterval)
            .IsEqualTo(TimeSpan.FromMilliseconds(20));
    }

    [Test]
    public async Task NotificationsBeforeWait_CoalesceWithoutLosingPendingWork()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        for (int index = 0; index < 100; index++)
        {
            notifier.NotifyCommitted();
        }

        ValueTask first = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(first.IsCompletedSuccessfully).IsTrue();
        await first;

        ValueTask second = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(second.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        await second.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task CommitWhileWaiting_InterruptsWait_AndDisarmsPollingTimer()
    {
        var time = new ManualTimeProvider();
        using var notifier = new OutboxNotifier(time);
        ValueTask waiting = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await time.WaitForTimerAsync(TimeSpan.FromSeconds(1));
        notifier.NotifyCommitted();
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromSeconds(1));

        using var cancellation = new CancellationTokenSource();
        ValueTask next = notifier.WaitAsync(TimeSpan.FromSeconds(1), cancellation.Token);
        await Assert.That(next.IsCompleted).IsFalse();
        cancellation.Cancel();
        await Assert.That(async () => await next).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task CommitRacingWithTimerRegistration_IsNotLost()
    {
        var time = new NotifyingTimeProvider();
        using var notifier = new OutboxNotifier(time);
        time.OnSchedule = notifier.NotifyCommitted;
        await notifier.WaitAsync(TimeSpan.FromSeconds(1)).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(time.Schedules).IsEqualTo(1);
    }

    [Test]
    public async Task Cancellation_DoesNotConsumePendingNotification()
    {
        using var notifier = new OutboxNotifier(new ManualTimeProvider());
        notifier.NotifyCommitted();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await notifier.WaitAsync(TimeSpan.FromSeconds(1), cancellation.Token))
            .Throws<OperationCanceledException>();
        ValueTask waiting = notifier.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(waiting.IsCompletedSuccessfully).IsTrue();
        await waiting;
    }

    private sealed class NotifyingTimeProvider : TimeProvider
    {
        public Action? OnSchedule
        {
            get; set;
        }
        public int Schedules
        {
            get; private set;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return new NotifyingTimer(this);
        }

        private sealed class NotifyingTimer(NotifyingTimeProvider owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    owner.Schedules++;
                    owner.OnSchedule?.Invoke();
                }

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
}
