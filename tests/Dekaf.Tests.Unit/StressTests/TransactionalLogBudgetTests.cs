using Dekaf.StressTests.Diagnostics;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class TransactionalLogBudgetTests
{
    private const string RunId = "tx-0123456789abcdef0123456789abcdef";

    [Test]
    public async Task EstimateTransactionLogBytes_BoundsMeasuredBrokerLogPerTransaction()
    {
        long estimate = TransactionalProducerStressTest.EstimateTransactionLogBytes(RunId, messageSizeBytes: 1000, partitions: 6);

        // The CI brokers measured ~1,130 log bytes per 1000-byte record (Confluent, the larger
        // of the two clients); the estimate must stay above that or the budget would overfill.
        await Assert.That(estimate).IsGreaterThanOrEqualTo(TransactionalProducerStressTest.RecordsPerTransaction * 1_130L);
    }

    [Test]
    public async Task EstimateTransactionLogBytes_CountsKeyForWidestOrdinal()
    {
        long estimate = TransactionalProducerStressTest.EstimateTransactionLogBytes(RunId, messageSizeBytes: 0, partitions: 1);
        int widestKeyLength = TransactionalSequenceOracle.CommittedKey(RunId, long.MaxValue).Length;

        await Assert.That(estimate).IsGreaterThanOrEqualTo(TransactionalProducerStressTest.RecordsPerTransaction * (long)widestKeyLength);
    }

    [Test]
    public async Task HasReachedLogBudget_StopsOnceCompletedTransactionsFillTheBudget()
    {
        string directory = Path.Join(Path.GetTempPath(), "dekaf-tx-budget-" + Guid.NewGuid().ToString("N"));
        using var watchdog = new ProgressWatchdog(directory);
        var options = new StressTestOptions
        {
            BootstrapServers = "unused:9092",
            Topic = "test",
            DurationMinutes = 5,
            MessageSizeBytes = 1000,
            ProgressWatchdog = watchdog,
            RetentionFreeMaxLogBytes = 1_000_000
        };
        const long TransactionLogBytes = 100_000;

        await Assert.That(TransactionalProducerStressTest.HasReachedLogBudget(options, 0, TransactionLogBytes)).IsFalse();
        await Assert.That(TransactionalProducerStressTest.HasReachedLogBudget(options, 9, TransactionLogBytes)).IsFalse();
        await Assert.That(TransactionalProducerStressTest.HasReachedLogBudget(options, 10, TransactionLogBytes)).IsTrue();
    }

    [Test]
    public async Task LogBudgetEnd_ReportsWhetherTheBudgetEndedTheWorkload()
    {
        // A budget-ended workload is shorter than --duration by design; the result carries this
        // so the completion check does not report it as a run that ended early.
        string directory = Path.Join(Path.GetTempPath(), "dekaf-tx-budget-" + Guid.NewGuid().ToString("N"));
        using var watchdog = new ProgressWatchdog(directory);
        var options = new StressTestOptions
        {
            BootstrapServers = "unused:9092",
            Topic = "test",
            DurationMinutes = 5,
            MessageSizeBytes = 1000,
            ProgressWatchdog = watchdog,
            RetentionFreeMaxLogBytes = 1_000_000
        };
        const long TransactionLogBytes = 100_000;

        await Assert.That(TransactionalProducerStressTest.LogBudgetEnd(options, 9, TransactionLogBytes, TimeSpan.FromMinutes(5))).IsFalse();
        await Assert.That(TransactionalProducerStressTest.LogBudgetEnd(options, 10, TransactionLogBytes, TimeSpan.FromSeconds(219))).IsTrue();
    }
}
