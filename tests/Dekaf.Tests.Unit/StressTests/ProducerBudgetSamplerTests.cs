using Dekaf.Producer;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class ProducerBudgetSamplerTests
{
    [Test]
    public async Task PairedSamples_KeepIntervalStateAndDiscoverNewBrokersWithoutDeliveryTracing()
    {
        await using var accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            DeliveryLatencyTargetMs = 10,
            BufferMemory = ulong.MaxValue
        }, resolveLeaderId: static (_, _) => 1);
        BrokerUnackedByteBudget first = accumulator.GetBrokerUnackedBudget(1)!;
        first.Charge(600);
        first.RecordAdmissionBlock();
        var tracker = new ThroughputTracker();
        var sampler = new ProducerBudgetSampler(accumulator, 1);
        tracker.IntervalObserver = sampler.Capture;
        tracker.Start();
        tracker.TakeSample();
        first.Release(600);
        first.RecordAdmissionBlock();
        accumulator.GetBrokerUnackedBudget(2)!.Charge(300);
        tracker.TakeSample();
        tracker.Stop();

        ProducerDeliveryDiagnosticsSnapshot snapshot = accumulator.GetDeliveryDiagnosticsSnapshot();
        sampler.CopyTo(snapshot);
        await Assert.That(snapshot.DiagnosticsEnabled).IsFalse();
        await Assert.That(snapshot.Batches).IsEmpty();
        await Assert.That(snapshot.BrokerBudgetSamples.Count).IsEqualTo(3);
        List<ThroughputIntervalSample> intervals = tracker.GetSnapshot().IntervalSamples;
        ProducerBrokerBudgetDiagnostic[] samples = snapshot.BrokerBudgetSamples.Where(sample => sample.BrokerId == 1).ToArray();
        await Assert.That(samples[0].CapturedAtUtc).IsEqualTo(intervals[0].CapturedAtUtc);
        await Assert.That(samples[0].BudgetBytes).IsEqualTo(first.BudgetBytes);
        await Assert.That(samples[0].UnackedBytes).IsEqualTo(600);
        await Assert.That(samples[0].AdmissionBlockCount).IsEqualTo(1);
        await Assert.That(samples[1].UnackedBytes).IsEqualTo(0);
        await Assert.That(samples[1].AdmissionBlockCount).IsEqualTo(2);
        ProducerBrokerBudgetDiagnostic second = snapshot.BrokerBudgetSamples.Single(sample => sample.BrokerId == 2);
        await Assert.That(second.CapturedAtUtc).IsEqualTo(intervals[1].CapturedAtUtc);
        await Assert.That(second.UnackedBytes).IsEqualTo(300);
        await Assert.That(second.AdmissionBlockMicrosLog2Histogram).IsNull();
    }
}
