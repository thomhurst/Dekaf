using Dekaf.Internal;

namespace Dekaf.Tests.Unit.Internal;

// Full isolation (keyless NotInParallel): these tests assert exact shares of the
// process-global DekafMemoryBudget, which every producer/consumer Build() in the suite
// mutates. A constraint key only serializes the budget classes against each other, not
// against the hundreds of other tests that construct clients concurrently.
[NotInParallel]
public class DekafMemoryBudgetTests
{
    [Test]
    public async Task TotalBudget_DefaultsTo40PercentOfAvailableMemory()
    {
        DekafMemoryBudget.ResetForTesting();

        ulong available = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        ulong expected = (ulong)(available * 0.40);

        await Assert.That(DekafMemoryBudget.TotalBudget).IsEqualTo(expected);
    }

    [Test]
    public async Task SetBudget_WithExplicitBytes_OverridesDefault()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(1_073_741_824UL); // 1 GB

        await Assert.That(DekafMemoryBudget.TotalBudget).IsEqualTo(1_073_741_824UL);
    }

    [Test]
    public async Task SetBudget_WithPercent_ComputesFromAvailableMemory()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(percentOfAvailable: 0.20);

        ulong available = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        ulong expected = (ulong)(available * 0.20);

        await Assert.That(DekafMemoryBudget.TotalBudget).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-0.1)]
    [Arguments(1.5)]
    [Arguments(double.NaN)]
    [Arguments(double.NegativeInfinity)]
    [Arguments(double.PositiveInfinity)]
    public async Task SetBudget_WithInvalidPercent_ThrowsAndPreservesExplicitBudget(double percentOfAvailable)
    {
        DekafMemoryBudget.ResetForTesting();
        const ulong Budget = 1_073_741_824UL;
        DekafMemoryBudget.SetBudget(Budget);
        var instance = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(instance);
        int rebalanceCount = instance.RebalanceCount;

        try
        {
            await Assert.That(() => DekafMemoryBudget.SetBudget(percentOfAvailable))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(DekafMemoryBudget.TotalBudget).IsEqualTo(Budget);
            await Assert.That(instance.CurrentLimit).IsEqualTo(Budget / ProducerDivisor);
            await Assert.That(instance.RebalanceCount).IsEqualTo(rebalanceCount);
        }
        finally
        {
            DekafMemoryBudget.ResetForTesting();
        }
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-0.1)]
    [Arguments(1.5)]
    [Arguments(double.NaN)]
    [Arguments(double.NegativeInfinity)]
    [Arguments(double.PositiveInfinity)]
    public async Task ClientMemoryBudget_WithInvalidPercent_Throws(double percentOfAvailable)
    {
        await Assert.That(() => new ClientMemoryBudget(percentOfAvailable: percentOfAvailable))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SetBudget_WithPercent_ClearsPriorExplicitBudget()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(1_073_741_824UL); // 1 GB explicit
        DekafMemoryBudget.SetBudget(percentOfAvailable: 0.10);

        ulong available = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        ulong expected = (ulong)(available * 0.10);

        await Assert.That(DekafMemoryBudget.TotalBudget).IsEqualTo(expected);
    }

    [Test]
    public async Task SetBudget_WithZeroBytes_Throws()
    {
        DekafMemoryBudget.ResetForTesting();
        await Assert.That(() => DekafMemoryBudget.SetBudget(0UL))
            .Throws<ArgumentOutOfRangeException>();
    }

    private sealed class FakeInstance : IBudgetedInstance
    {
        public ulong CurrentLimit
        {
            get; private set;
        }
        public int RebalanceCount
        {
            get; private set;
        }

        public void OnBudgetChanged(ulong newLimit)
        {
            CurrentLimit = newLimit;
            RebalanceCount++;
        }
    }

    // BufferMemory is scaled down by an overhead divisor for producers (see
    // DekafMemoryBudget.ProducerOverheadDivisor) to account for the amplification between
    // auto-tuned BufferMemory and actual resident producer memory. Consumer limits have no
    // divisor. Budget chosen so per-instance math divides cleanly by 6 and by 2.
    private const ulong TestBudget = 1536UL * 1024 * 1024; // 1.5 GiB
    private const int ProducerDivisor = DekafMemoryBudget.ProducerOverheadDivisor;

    [Test]
    public async Task SingleProducer_GetsFullProducerShare()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        var p = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p);

        await Assert.That(p.CurrentLimit).IsEqualTo(TestBudget / ProducerDivisor);

        DekafMemoryBudget.UnregisterProducer(p);
    }

    [Test]
    public async Task ProducerAndConsumer_SplitSeventyFiveTwentyFive()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        var p = new FakeInstance();
        var c = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p);
        DekafMemoryBudget.RegisterConsumer(c);

        await Assert.That(p.CurrentLimit).IsEqualTo((ulong)(TestBudget * 0.75) / ProducerDivisor);
        await Assert.That(c.CurrentLimit).IsEqualTo((ulong)(TestBudget * 0.25));

        DekafMemoryBudget.UnregisterProducer(p);
        DekafMemoryBudget.UnregisterConsumer(c);
    }

    [Test]
    public async Task TwoProducers_SplitProducerShareEqually()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        var p1 = new FakeInstance();
        var p2 = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p1);
        DekafMemoryBudget.RegisterProducer(p2);

        await Assert.That(p1.CurrentLimit).IsEqualTo(TestBudget / 2 / ProducerDivisor);
        await Assert.That(p2.CurrentLimit).IsEqualTo(TestBudget / 2 / ProducerDivisor);

        DekafMemoryBudget.UnregisterProducer(p1);
        DekafMemoryBudget.UnregisterProducer(p2);
    }

    [Test]
    public async Task RegisterTriggersRebalanceOnExistingInstances()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        var p1 = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p1);
        await Assert.That(p1.CurrentLimit).IsEqualTo(TestBudget / ProducerDivisor);

        var p2 = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p2);

        await Assert.That(p1.CurrentLimit).IsEqualTo(TestBudget / 2 / ProducerDivisor);
        await Assert.That(p2.CurrentLimit).IsEqualTo(TestBudget / 2 / ProducerDivisor);

        DekafMemoryBudget.UnregisterProducer(p1);
        DekafMemoryBudget.UnregisterProducer(p2);
    }

    [Test]
    public async Task UnregisterTriggersRebalanceOnRemainingInstances()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        var p1 = new FakeInstance();
        var p2 = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p1);
        DekafMemoryBudget.RegisterProducer(p2);

        DekafMemoryBudget.UnregisterProducer(p2);

        await Assert.That(p1.CurrentLimit).IsEqualTo(TestBudget / ProducerDivisor);

        DekafMemoryBudget.UnregisterProducer(p1);
    }

    [Test]
    public async Task ExplicitOverride_SubtractedFromBudget_BeforeAutoSplit()
    {
        DekafMemoryBudget.ResetForTesting();
        // Budget 420 MiB, reserve 120 MiB → 300 MiB to auto. Producer gets 300 / 6 = 50 MiB.
        DekafMemoryBudget.SetBudget(420UL * 1024 * 1024);

        DekafMemoryBudget.ReserveExplicit(120UL * 1024 * 1024);

        var p = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p);

        await Assert.That(p.CurrentLimit).IsEqualTo(50UL * 1024 * 1024);

        DekafMemoryBudget.UnregisterProducer(p);
        DekafMemoryBudget.ReleaseExplicit(120UL * 1024 * 1024);
    }

    [Test]
    public async Task LargeBudget_ProducerBufferMemory_BoundedByDivisor()
    {
        // Regression guard for the stress-test OOM: on a 16 GiB simulated host a single
        // producer must never be assigned the entire share as BufferMemory. The divisor
        // keeps BufferMemory = share / ProducerOverheadDivisor so the producer's total
        // resident footprint (~divisor * BufferMemory) stays near the budget target.
        DekafMemoryBudget.ResetForTesting();
        const ulong Budget = 16UL * 1024 * 1024 * 1024; // 16 GiB
        DekafMemoryBudget.SetBudget(Budget);

        var p = new FakeInstance();
        var c = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p);
        DekafMemoryBudget.RegisterConsumer(c);

        ulong expectedProducer = (ulong)(Budget * 0.75) / (ulong)DekafMemoryBudget.ProducerOverheadDivisor;
        ulong expectedConsumer = (ulong)(Budget * 0.25);
        await Assert.That(p.CurrentLimit).IsEqualTo(expectedProducer);
        await Assert.That(c.CurrentLimit).IsEqualTo(expectedConsumer);

        DekafMemoryBudget.UnregisterProducer(p);
        DekafMemoryBudget.UnregisterConsumer(c);
    }

    [Test]
    public async Task MinimumFloor_AppliedWhenBudgetTooSmall()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(1_000_000UL);

        var p = new FakeInstance();
        DekafMemoryBudget.RegisterProducer(p);

        await Assert.That(p.CurrentLimit).IsEqualTo(32UL * 1024 * 1024);

        DekafMemoryBudget.UnregisterProducer(p);
    }
}
