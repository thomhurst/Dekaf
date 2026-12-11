using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class BrokerPrefetchSchedulerTests
{
    [Test]
    public async Task DrainCompleted_AllowsFastBrokerRestartWhileSlowBrokerRemainsInFlight()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var slowBrokerCanComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool slowStarted = scheduler.TryStart((BrokerId: 1, ConnectionIndex: 0), async () => await slowBrokerCanComplete.Task.ConfigureAwait(false));
        bool fastStarted = scheduler.TryStart(
            (BrokerId: 2, ConnectionIndex: 0),
            static () => Task.CompletedTask);

        await Assert.That(slowStarted).IsTrue();
        await Assert.That(fastStarted).IsTrue();
        await Assert.That(scheduler.InFlightCount).IsEqualTo(2);

        int drained = await scheduler.DrainCompletedAsync().ConfigureAwait(false);
        await Assert.That(drained).IsEqualTo(1);

        await Assert.That(scheduler.InFlightCount).IsEqualTo(1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task waitTask = scheduler.WaitForAnyAsync(cts.Token).AsTask();
        await Assert.That(waitTask.IsCompleted).IsFalse();

        slowBrokerCanComplete.SetResult();
        await waitTask.ConfigureAwait(false);

        await Assert.That(scheduler.TryStart((BrokerId: 2, ConnectionIndex: 0), static () => Task.CompletedTask)).IsTrue();
        await Assert.That(scheduler.TryStart((BrokerId: 1, ConnectionIndex: 0), static () => Task.CompletedTask)).IsFalse();

        await scheduler.DrainAllSafelyAsync(
            static _ =>
            {
            },
            static _ => false
        ).ConfigureAwait(false);
    }

    [Test]
    public async Task Start_TracksTaskUntilDrained()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        scheduler.Start((BrokerId: 1, ConnectionIndex: 0), completion.Task);
        bool inFlightBeforeCompletion = scheduler.IsInFlight((BrokerId: 1, ConnectionIndex: 0));
        bool otherKeyInFlight = scheduler.IsInFlight((BrokerId: 1, ConnectionIndex: 1));
        completion.SetResult();
        int drained = await scheduler.DrainCompletedAsync().ConfigureAwait(false);

        await Assert.That(inFlightBeforeCompletion).IsTrue();
        await Assert.That(otherKeyInFlight).IsFalse();
        await Assert.That(drained).IsEqualTo(1);
        await Assert.That(scheduler.IsInFlight((BrokerId: 1, ConnectionIndex: 0))).IsFalse();
    }

    [Test]
    public async Task WaitForAny_AfterDrainLeavesOneTask_WaitsOnItWithoutAllocating()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var remaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Start((BrokerId: 1, ConnectionIndex: 0), remaining.Task);
        scheduler.Start((BrokerId: 2, ConnectionIndex: 0), Task.CompletedTask);
        await scheduler.DrainCompletedAsync().ConfigureAwait(false);
        remaining.SetResult();

        // Warm up the wait path, then measure: the single-task path completes synchronously,
        // while waiting through Task.WhenAny would allocate.
        await scheduler.WaitForAnyAsync(CancellationToken.None).ConfigureAwait(false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        ValueTask wait = scheduler.WaitForAnyAsync(CancellationToken.None);
        bool completedSynchronously = wait.IsCompletedSuccessfully;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await wait.ConfigureAwait(false);

        await Assert.That(completedSynchronously).IsTrue();
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task WaitForAny_MultiplePendingTasks_CompletesWhenAnyCompletesAndCanRepeat()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Start((BrokerId: 1, ConnectionIndex: 0), first.Task);
        scheduler.Start((BrokerId: 2, ConnectionIndex: 0), second.Task);
        scheduler.Start((BrokerId: 3, ConnectionIndex: 0), third.Task);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task firstWait = scheduler.WaitForAnyAsync(cts.Token).AsTask();
        bool firstWaitPending = !firstWait.IsCompleted;
        second.SetResult();
        await firstWait.ConfigureAwait(false);
        int drained = await scheduler.DrainCompletedAsync().ConfigureAwait(false);

        Task secondWait = scheduler.WaitForAnyAsync(cts.Token).AsTask();
        bool secondWaitPending = !secondWait.IsCompleted;
        third.SetResult();
        await secondWait.ConfigureAwait(false);
        first.SetResult();
        await scheduler.DrainAllSafelyAsync(
            static _ =>
            {
            },
            static _ => false
        ).ConfigureAwait(false);

        await Assert.That(firstWaitPending).IsTrue();
        await Assert.That(drained).IsEqualTo(1);
        await Assert.That(secondWaitPending).IsTrue();
    }

    [Test]
    public async Task WaitForAny_DoesNotObserveCompletedTaskException()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var failure = new InvalidOperationException("broker failed");

        scheduler.TryStart((BrokerId: 1, ConnectionIndex: 0), () => Task.FromException(failure));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await scheduler.WaitForAnyAsync(cts.Token).ConfigureAwait(false);

        await Assert.That(async () => await scheduler.DrainCompletedAsync().ConfigureAwait(false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WaitForAny_SinglePendingTask_PropagatesWaitCancellation()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TryStart((BrokerId: 1, ConnectionIndex: 0), () => completion.Task);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.That(async () => await scheduler.WaitForAnyAsync(cts.Token).ConfigureAwait(false))
            .Throws<OperationCanceledException>();

        completion.SetResult();
        await scheduler.DrainAllSafelyAsync(
            static _ =>
            {
            },
            static _ => false
        ).ConfigureAwait(false);
    }

    [Test]
    public async Task WaitForAny_SinglePendingTask_DefersFaultToDrain()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("broker failed");
        scheduler.TryStart((BrokerId: 1, ConnectionIndex: 0), () => completion.Task);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task waitTask = scheduler.WaitForAnyAsync(cts.Token).AsTask();
        await Assert.That(waitTask.IsCompleted).IsFalse();

        completion.SetException(failure);
        await waitTask.ConfigureAwait(false);

        InvalidOperationException? exception = await Assert.That(async () => await scheduler.DrainCompletedAsync().ConfigureAwait(false))
            .Throws<InvalidOperationException>();
        await Assert.That(exception).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task DrainAllSafely_ReturnsFirstMatchingFailureAndObservesAll()
    {
        var scheduler = new BrokerPrefetchScheduler();
        var firstFailure = new InvalidOperationException("first");
        var secondFailure = new InvalidOperationException("second");
        var loggedFailures = new List<Exception>();

        scheduler.TryStart(
            (BrokerId: 1, ConnectionIndex: 0),
            () => Task.FromException(firstFailure));
        scheduler.TryStart(
            (BrokerId: 2, ConnectionIndex: 0),
            () => Task.FromException(secondFailure));

        Exception? drainedFailure = await scheduler.DrainAllSafelyAsync(
            loggedFailures.Add,
            exception => ReferenceEquals(exception, secondFailure)).ConfigureAwait(false);

        await Assert.That(drainedFailure).IsSameReferenceAs(secondFailure);
        await Assert.That(loggedFailures).Count().IsEqualTo(2);
        await Assert.That(loggedFailures[0]).IsSameReferenceAs(firstFailure);
        await Assert.That(loggedFailures[1]).IsSameReferenceAs(secondFailure);
        await Assert.That(scheduler.HasInFlight).IsFalse();
    }
}
