using Dekaf.StressTests.Scenarios;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class ConfluentStressTestHelpersTests
{
    [Test]
    public async Task QueryTotalEndOffsetWithRetriesAsync_SucceedsAfterTransientFailures()
    {
        int attempts = 0;

        long? result = await ConfluentStressTestHelpers.QueryTotalEndOffsetWithRetriesAsync(
            () =>
            {
                attempts++;

                if (attempts < 3)
                {
                    throw new InvalidOperationException("Local: Broker handle destroyed without termination");
                }

                return 42_000L;
            },
            maxAttempts: 3,
            retryDelay: TimeSpan.Zero);

        await Assert.That(result).IsEqualTo(42_000L);
        await Assert.That(attempts).IsEqualTo(3);
    }

    [Test]
    public async Task QueryTotalEndOffsetWithRetriesAsync_ReturnsNullWhenAllAttemptsFail()
    {
        int attempts = 0;

        long? result = await ConfluentStressTestHelpers.QueryTotalEndOffsetWithRetriesAsync(
            () =>
            {
                attempts++;
                throw new InvalidOperationException("broker unreachable");
            },
            maxAttempts: 3,
            retryDelay: TimeSpan.Zero);

        await Assert.That(result).IsNull();
        await Assert.That(attempts).IsEqualTo(3);
    }

    [Test]
    public async Task QueryTotalEndOffsetWithRetriesAsync_DoesNotRetryAfterFirstSuccess()
    {
        int attempts = 0;

        long? result = await ConfluentStressTestHelpers.QueryTotalEndOffsetWithRetriesAsync(
            () =>
            {
                attempts++;
                return 123L;
            },
            maxAttempts: 3,
            retryDelay: TimeSpan.Zero);

        await Assert.That(result).IsEqualTo(123L);
        await Assert.That(attempts).IsEqualTo(1);
    }
}
