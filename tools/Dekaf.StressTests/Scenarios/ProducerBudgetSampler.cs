using Dekaf.Producer;

namespace Dekaf.StressTests.Scenarios;

// Paired runs disable per-batch tracing. Read the controller's published counters
// on the throughput timer and materialize report objects only after measurement.
internal sealed class ProducerBudgetSampler(RecordAccumulator accumulator, int durationMinutes)
{
    private readonly List<Sample> _samples = new((int)Math.Min(4096L,
        3L * durationMinutes * 60 / StressTestHelpers.SamplerIntervalSeconds));

    internal void Capture(DateTimeOffset timestamp)
    {
        foreach ((int id, BrokerUnackedByteBudget budget) in accumulator.BrokerUnackedBudgets)
        {
            _samples.Add(new Sample(timestamp, id, budget.BudgetBytes, budget.UnackedBytes,
                budget.MinimumRttMicros, budget.MaxRateBytesPerSecond, budget.AdmissionBlockEvents,
                budget.CapacityProbeSuccessCount, budget.CapacityProbeFailureCount,
                budget.DeliveryLatencyEwmaMicros, budget.LatencyBudgetScale));
        }
    }

    internal void CopyTo(ProducerDeliveryDiagnosticsSnapshot snapshot)
    {
        foreach (Sample sample in _samples)
        {
            snapshot.BrokerBudgetSamples.Add(new ProducerBrokerBudgetDiagnostic
            {
                CapturedAtUtc = sample.Timestamp,
                BrokerId = sample.Id,
                BudgetBytes = sample.Budget,
                UnackedBytes = sample.Unacked,
                MinRttMicros = sample.MinRtt,
                MaxRateBytesPerSec = sample.MaxRate,
                AdmissionBlockCount = sample.Blocks,
                CapacityProbeSuccessCount = sample.Successes,
                CapacityProbeFailureCount = sample.Failures,
                DeliveryLatencyEwmaMicros = sample.Delay,
                LatencyBudgetScale = sample.Scale
            });
        }
    }

    private readonly record struct Sample(DateTimeOffset Timestamp, int Id, long Budget, long Unacked,
        long MinRtt, long MaxRate, long Blocks, long Successes, long Failures, long Delay, double Scale);
}
