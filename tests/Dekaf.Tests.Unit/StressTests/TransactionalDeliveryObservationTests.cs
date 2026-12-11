using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class TransactionalDeliveryObservationTests
{
    [Test]
    public async Task ObserveDeliveriesAsync_AllAcknowledged_CountsEveryRecordAndClearsSlots()
    {
        var pending = new ValueTask<int>[3];
        var lateDelivery = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[0] = ValueTask.FromResult(1);
        pending[1] = new ValueTask<int>(lateDelivery.Task);
        pending[2] = ValueTask.FromResult(3);
        var throughput = new ThroughputTracker();

        Task<Exception?> observation = TransactionalProducerStressTest.ObserveDeliveriesAsync(
            pending,
            count: 3,
            throughput,
            messageSizeBytes: 10);
        await Assert.That(observation.IsCompleted).IsFalse();

        lateDelivery.SetResult(2);
        Exception? failure = await observation;

        await Assert.That(failure).IsNull();
        await Assert.That(throughput.MessageCount).IsEqualTo(3);
        await Assert.That(pending.All(delivery => delivery == default)).IsTrue();
    }

    [Test]
    public async Task ObserveDeliveriesAsync_FailedRecords_ObservesTheRestAndReturnsTheFirstFailure()
    {
        var firstFailure = new InvalidOperationException("first");
        var secondFailure = new TimeoutException("second");
        var pending = new ValueTask<int>[4];
        pending[0] = ValueTask.FromResult(1);
        pending[1] = ValueTask.FromException<int>(firstFailure);
        pending[2] = ValueTask.FromException<int>(secondFailure);
        pending[3] = ValueTask.FromResult(4);
        var throughput = new ThroughputTracker();

        Exception? failure = await TransactionalProducerStressTest.ObserveDeliveriesAsync(
            pending,
            count: 4,
            throughput,
            messageSizeBytes: 10);

        await Assert.That(failure).IsSameReferenceAs(firstFailure);
        await Assert.That(throughput.MessageCount).IsEqualTo(2);
        await Assert.That(pending.All(delivery => delivery == default)).IsTrue();
    }

    [Test]
    public async Task ObserveDeliveriesAsync_PartiallyEnqueued_ObservesOnlyTheEnqueuedRecords()
    {
        var unused = new TaskCompletionSource<int>();
        var pending = new ValueTask<int>[3];
        pending[0] = ValueTask.FromResult(1);
        pending[1] = ValueTask.FromResult(2);
        pending[2] = new ValueTask<int>(unused.Task);
        var throughput = new ThroughputTracker();

        Exception? failure = await TransactionalProducerStressTest.ObserveDeliveriesAsync(
            pending,
            count: 2,
            throughput,
            messageSizeBytes: 10);

        await Assert.That(failure).IsNull();
        await Assert.That(throughput.MessageCount).IsEqualTo(2);
        await Assert.That(pending[2] == default).IsFalse();
    }
}
