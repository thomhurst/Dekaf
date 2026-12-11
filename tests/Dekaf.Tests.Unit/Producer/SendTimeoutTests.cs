using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

public sealed class SendTimeoutTests
{
    [Test]
    public async Task Restart_DoesNotStartTheBudget()
    {
        using var sendTimeout = new SendTimeout(timeoutMs: 1, CancellationToken.None);

        sendTimeout.Restart();

        await Assert.That(sendTimeout.IsArmed).IsFalse();
    }

    [Test]
    [Timeout(10_000)]
    public async Task Arm_CancelsTheTokenAfterTheTimeout(CancellationToken cancellationToken)
    {
        using var sendTimeout = new SendTimeout(timeoutMs: 1, CancellationToken.None);

        CancellationToken token = sendTimeout.Arm();

        await Assert.That(sendTimeout.IsArmed).IsTrue();
        await WaitUntilCancelledAsync(token, cancellationToken);
        await Assert.That(token.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task Arm_WithinOneSend_KeepsTheFirstBudget()
    {
        using var sendTimeout = new SendTimeout(timeoutMs: 60_000, CancellationToken.None);

        CancellationToken first = sendTimeout.Arm();
        CancellationToken second = sendTimeout.Arm();

        await Assert.That(second).IsEqualTo(first);
        await Assert.That(second.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task Arm_AfterAnEarlierBudgetFired_StartsAnUncancelledBudget()
    {
        // The long timeout keeps the replacement budget from firing before the assertions;
        // the earlier budget is expired explicitly instead of waiting for its timer.
        using var sendTimeout = new SendTimeout(timeoutMs: 60_000, CancellationToken.None);
        CancellationToken expired = sendTimeout.Arm();
        sendTimeout.ExpireForTesting();

        // An acked send that never waited leaves the earlier timer to fire unobserved.
        sendTimeout.Restart();
        CancellationToken next = sendTimeout.Arm();

        await Assert.That(expired.IsCancellationRequested).IsTrue();
        await Assert.That(next).IsNotEqualTo(expired);
        await Assert.That(next.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task Arm_AfterRestart_ReusesTheSourceWhileItsTimerHasNotFired()
    {
        using var sendTimeout = new SendTimeout(timeoutMs: 60_000, CancellationToken.None);
        CancellationToken first = sendTimeout.Arm();

        sendTimeout.Restart();
        CancellationToken second = sendTimeout.Arm();

        await Assert.That(second).IsEqualTo(first);
        await Assert.That(second.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task Arm_AfterShutdown_ReturnsACancelledToken()
    {
        using var shutdown = new CancellationTokenSource();
        using var sendTimeout = new SendTimeout(timeoutMs: 60_000, shutdown.Token);

        shutdown.Cancel();
        sendTimeout.Restart();

        await Assert.That(sendTimeout.Arm().IsCancellationRequested).IsTrue();
    }

    private static async Task WaitUntilCancelledAsync(CancellationToken token, CancellationToken testToken)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CancellationTokenRegistration registration = token.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            cancelled);
        await cancelled.Task.WaitAsync(testToken);
    }
}
