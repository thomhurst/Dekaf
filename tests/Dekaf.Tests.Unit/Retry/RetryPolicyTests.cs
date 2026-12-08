using Dekaf.Retry;

namespace Dekaf.Tests.Unit.Retry;

public class RetryPolicyTests
{
    private static readonly TimeSpan s_maxTaskDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    #region NoRetryPolicy Tests

    [Test]
    public async Task NoRetryPolicy_AlwaysReturnsNull()
    {
        NoRetryPolicy policy = NoRetryPolicy.Instance;
        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsNull();
        await Assert.That(policy.GetNextDelay(100, new InvalidOperationException("test"))).IsNull();
    }

    [Test]
    public async Task NoRetryPolicy_IsSingleton()
    {
        await Assert.That(NoRetryPolicy.Instance).IsSameReferenceAs(NoRetryPolicy.Instance);
    }

    #endregion

    #region FixedDelayRetryPolicy Tests

    [Test]
    public async Task FixedDelay_ReturnsConstantDelay()
    {
        var policy = new FixedDelayRetryPolicy { Delay = TimeSpan.FromSeconds(1), MaxAttempts = 3 };

        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(policy.GetNextDelay(2, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(policy.GetNextDelay(3, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task FixedDelay_ReturnsNullAfterMaxAttempts()
    {
        var policy = new FixedDelayRetryPolicy { Delay = TimeSpan.FromSeconds(1), MaxAttempts = 2 };

        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsNotNull();
        await Assert.That(policy.GetNextDelay(2, new InvalidOperationException("test"))).IsNotNull();
        await Assert.That(policy.GetNextDelay(3, new InvalidOperationException("test"))).IsNull();
    }

    [Test]
    public async Task FixedDelay_MaxAttemptsOne_RetriesOnce()
    {
        var policy = new FixedDelayRetryPolicy { Delay = TimeSpan.FromMilliseconds(100), MaxAttempts = 1 };

        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(policy.GetNextDelay(2, new InvalidOperationException("test"))).IsNull();
    }

    [Test]
    public async Task FixedDelay_DelayAtRangeLimits_IsAccepted()
    {
        foreach (TimeSpan delay in new[] { TimeSpan.Zero, s_maxTaskDelay })
        {
            var policy = new FixedDelayRetryPolicy { Delay = delay, MaxAttempts = 1 };

            await Assert.That(policy.Delay).IsEqualTo(delay);
            await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsEqualTo(delay);
        }
    }

    [Test]
    public async Task FixedDelay_LargestDelay_IsAcceptedByTaskDelay()
    {
        var policy = new FixedDelayRetryPolicy { Delay = s_maxTaskDelay, MaxAttempts = 1 };
        using var cancellation = new CancellationTokenSource();

        var wait = Task.Delay(policy.GetNextDelay(1, new InvalidOperationException("test"))!.Value, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.That(async () => await wait).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task FixedDelay_DelayOutsideRange_ThrowsNamingDelay()
    {
        TimeSpan[] invalidDelays =
        [
            TimeSpan.MinValue,
            TimeSpan.FromSeconds(-5),
            Timeout.InfiniteTimeSpan,
            TimeSpan.FromTicks(-1),
            s_maxTaskDelay + TimeSpan.FromTicks(1),
            TimeSpan.FromDays(60),
            TimeSpan.MaxValue
        ];

        foreach (TimeSpan delay in invalidDelays)
        {
            ArgumentOutOfRangeException? exception = await Assert
                .That(() => new FixedDelayRetryPolicy { Delay = delay, MaxAttempts = 3 })
                .Throws<ArgumentOutOfRangeException>();

            await Assert.That(exception!.ParamName).IsEqualTo(nameof(FixedDelayRetryPolicy.Delay));
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(int.MinValue)]
    public async Task FixedDelay_NegativeMaxAttempts_ThrowsNamingMaxAttempts(int maxAttempts)
    {
        ArgumentOutOfRangeException? exception = await Assert
            .That(() => new FixedDelayRetryPolicy { Delay = TimeSpan.Zero, MaxAttempts = maxAttempts })
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(exception!.ParamName).IsEqualTo(nameof(FixedDelayRetryPolicy.MaxAttempts));
    }

    [Test]
    public async Task FixedDelay_ZeroMaxAttempts_DisablesRetries()
    {
        var policy = new FixedDelayRetryPolicy { Delay = TimeSpan.FromSeconds(1), MaxAttempts = 0 };

        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsNull();
    }

    #endregion

    #region ExponentialBackoffRetryPolicy Tests

    [Test]
    public async Task ExponentialBackoff_DelaysGrowExponentially()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(60),
            MaxAttempts = 5,
            Jitter = false
        };

        await Assert.That(policy.GetNextDelay(1, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(policy.GetNextDelay(2, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(policy.GetNextDelay(3, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(4));
        await Assert.That(policy.GetNextDelay(4, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(8));
        await Assert.That(policy.GetNextDelay(5, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(16));
    }

    [Test]
    public async Task ExponentialBackoff_CapsAtMaxDelay()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(5),
            MaxAttempts = 10,
            Jitter = false
        };

        // 2^4 = 16 > 5, so attempt 5 should be capped at 5s
        await Assert.That(policy.GetNextDelay(5, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(policy.GetNextDelay(10, new InvalidOperationException("test"))).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ExponentialBackoff_ReturnsNullAfterMaxAttempts()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(30),
            MaxAttempts = 3,
            Jitter = false
        };

        await Assert.That(policy.GetNextDelay(3, new InvalidOperationException("test"))).IsNotNull();
        await Assert.That(policy.GetNextDelay(4, new InvalidOperationException("test"))).IsNull();
    }

    [Test]
    public async Task ExponentialBackoff_WithJitter_DelayIsWithinBounds()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(10),
            MaxDelay = TimeSpan.FromSeconds(600),
            MaxAttempts = 5,
            Jitter = true
        };

        // Run multiple times to exercise randomness
        for (int i = 0; i < 100; i++)
        {
            TimeSpan? delay = policy.GetNextDelay(1, new InvalidOperationException("test"));
            // Base delay for attempt 1 = 10s, jitter range: 0.5x to 1.5x = 5s to 15s
            await Assert.That(delay).IsNotNull();
            await Assert.That(delay!.Value.TotalSeconds).IsGreaterThanOrEqualTo(5.0);
            await Assert.That(delay!.Value.TotalSeconds).IsLessThanOrEqualTo(15.0);
        }
    }

    [Test]
    public async Task ExponentialBackoff_WithJitter_NeverExceedsMaxDelay()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(5),
            MaxAttempts = 10,
            Jitter = true
        };

        // At attempt 10, base delay = min(1*2^9=512, 5) = 5s
        // Jitter could produce up to 1.5x = 7.5s without the post-jitter clamp
        // Verify MaxDelay is a hard cap
        for (int i = 0; i < 200; i++)
        {
            TimeSpan? delay = policy.GetNextDelay(10, new InvalidOperationException("test"));
            await Assert.That(delay).IsNotNull();
            await Assert.That(delay!.Value).IsLessThanOrEqualTo(TimeSpan.FromSeconds(5));
            await Assert.That(delay!.Value.Ticks).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task ExponentialBackoff_LargeAttempt_HandlesOverflow()
    {
        var policy = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(30),
            MaxAttempts = 100,
            Jitter = false
        };

        // Attempt 64+ would overflow long shift; should clamp to MaxDelay
        TimeSpan? delay = policy.GetNextDelay(64, new InvalidOperationException("test"));
        await Assert.That(delay).IsNotNull();
        await Assert.That(delay!.Value).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    #endregion

    #region Interface Contract Tests

    [Test]
    public async Task AllPolicies_ImplementIRetryPolicy()
    {
        IRetryPolicy noRetry = NoRetryPolicy.Instance;
        IRetryPolicy fixedDelay = new FixedDelayRetryPolicy { Delay = TimeSpan.FromSeconds(1), MaxAttempts = 1 };
        IRetryPolicy exponential = new ExponentialBackoffRetryPolicy
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(30),
            MaxAttempts = 3
        };

        // All should be callable through the interface
        await Assert.That(noRetry.GetNextDelay(1, new InvalidOperationException("test"))).IsNull();
        await Assert.That(fixedDelay.GetNextDelay(1, new InvalidOperationException("test"))).IsNotNull();
        await Assert.That(exponential.GetNextDelay(1, new InvalidOperationException("test"))).IsNotNull();
    }

    #endregion
}
