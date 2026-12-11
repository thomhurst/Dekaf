using System.Diagnostics;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Deterministic tests for the atomic admission gate and knee-seeking broker window.
/// All controller time is explicit; no test sleeps or depends on wall-clock scheduling.
/// </summary>
public sealed class BrokerUnackedByteBudgetTests
{
    private static readonly long s_t0 = Stopwatch.Frequency;

    private static long Seconds(double seconds)
    {
        return (long)(seconds * Stopwatch.Frequency);
    }

    [Test]
    public async Task InitialWindow_IsSixteenFixedRequestQuanta()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);

        await Assert.That(budget.BudgetBytes).IsEqualTo(1_600);
        await Assert.That(budget.Phase).IsEqualTo(BrokerWindowPhase.Steady);
    }

    [Test]
    [Arguments(0.010, 0.000, 0.010)]
    [Arguments(0.010, 0.005, 0.005)]
    [Arguments(0.010, 0.002, 0.008)]
    [Arguments(0.010, 0.010, 0.005)]
    [Arguments(0.010, 0.100, 0.005)]
    [Arguments(0.010, -0.001, 0.010)]
    [Arguments(0.000, 0.005, 0.000)]
    public async Task GovernedTarget_DeductsConfiguredLingerButKeepsHalfTheTarget(
        double targetSeconds,
        double lingerSeconds,
        double expectedSeconds)
    {
        double governed = BrokerUnackedByteBudget.ComputeGovernedTargetSeconds(
            targetSeconds,
            lingerSeconds);

        await Assert.That(governed).IsEqualTo(expectedSeconds).Within(1e-12);
    }

    [Test]
    public async Task GovernedTarget_BudgetPassesLingerDeductedTargetToController()
    {
        var withoutLinger = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: 10_000,
            initialRequestBytes: 100);
        var withLinger = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: 10_000,
            lingerSeconds: 0.005,
            initialRequestBytes: 100);

        await Assert.That(withoutLinger.GovernedTargetDelayTicks).IsEqualTo(Seconds(0.010));
        await Assert.That(withLinger.GovernedTargetDelayTicks).IsEqualTo(Seconds(0.005));
    }

    [Test]
    public async Task GovernedTarget_LingerDeductionEnablesDescentBiasAtSameGovernedDelay()
    {
        // 7ms of controllable delay: on target against the full 10ms budget, over target once
        // a 5ms linger leaves only 5ms for queueing. Same delay samples, different verdicts.
        var full = new BrokerWindowController(
            targetSeconds: BrokerUnackedByteBudget.ComputeGovernedTargetSeconds(0.010, 0),
            floorBytes: 1,
            capBytes: 10_000,
            initialRequestBytes: 100,
            latencyGovernorEnabled: true);
        var deducted = new BrokerWindowController(
            targetSeconds: BrokerUnackedByteBudget.ComputeGovernedTargetSeconds(0.010, 0.005),
            floorBytes: 1,
            capBytes: 10_000,
            initialRequestBytes: 100,
            latencyGovernorEnabled: true);

        long now = s_t0;
        long admissionBlocks = 0L;
        for (int i = 0; i < 64; i++)
        {
            _ = DriveControllerEpoch(full, ref now, ref admissionBlocks, sealToSendSeconds: 0.007);
            _ = DriveControllerEpoch(deducted, ref now, ref admissionBlocks, sealToSendSeconds: 0.007);
        }

        await Assert.That(full.DelayOverTargetForTest).IsFalse();
        await Assert.That(deducted.DelayOverTargetForTest).IsTrue();
    }

    [Test]
    public async Task ColdStartAdmission_UsesOneRequestWaveUntilFirstAcknowledgement()
    {
        BrokerUnackedByteBudget budget = CreateColdStartBudget();

        await Assert.That(budget.BudgetBytes).IsEqualTo(100);
        await Assert.That(budget.TryReserve(100, out _)).IsTrue();
        await Assert.That(budget.TryReserve(1, out _)).IsFalse();

        // The first acknowledgement ends the gate at the slow-start window, not the full
        // optimistic initial size — a cold broker never receives one unmeasured burst.
        long now = s_t0 + Seconds(0.001);
        budget.OnAcked(
            ackedBytes: 100,
            budget.SnapshotDelivery(now - Seconds(0.001), appLimited: false),
            now);
        await Assert.That(budget.BudgetBytes).IsEqualTo(200);

        // Each fully acknowledged response pass doubles the window toward the optimistic
        // sixteen-quantum start, then the doubling stops.
        budget.CompleteAckedPass(now);
        await Assert.That(budget.BudgetBytes).IsEqualTo(400);
        budget.CompleteAckedPass(now);
        await Assert.That(budget.BudgetBytes).IsEqualTo(800);
        budget.CompleteAckedPass(now);
        await Assert.That(budget.BudgetBytes).IsEqualTo(1_600);
        budget.CompleteAckedPass(now);
        await Assert.That(budget.BudgetBytes).IsEqualTo(1_600);
        budget.Release(100);
    }

    [Test]
    public async Task ColdStartAdmission_TracksCurrentConnectionWidthBeforeFirstAck()
    {
        BrokerUnackedByteBudget budget = CreateColdStartBudget();

        budget.SetCap(capBytes: 30_000, coldStartBudgetBytes: 300, nowTicks: s_t0);
        await Assert.That(budget.BudgetBytes).IsEqualTo(300);

        budget.SetCap(capBytes: 10_000, coldStartBudgetBytes: 100, nowTicks: s_t0);
        await Assert.That(budget.BudgetBytes).IsEqualTo(100);
    }

    [Test]
    public async Task ColdStartBudget_UsesSharedBatchAndConnectionFormula()
    {
        await Assert.That(BrokerUnackedByteBudget.ComputeColdStartBudget(1_000, 3))
            .IsEqualTo(3_000);
        await Assert.That(BrokerUnackedByteBudget.ComputeCap(1_000, 3))
            .IsEqualTo(96_000);
    }

    [Test]
    public async Task NotePartialDeliverySuccess_EndsColdStartClampWithoutRateSample()
    {
        BrokerUnackedByteBudget budget = CreateColdStartBudget();
        await Assert.That(budget.BudgetBytes).IsEqualTo(100);

        budget.NotePartialDeliverySuccess();

        // No rate was measured, so the window opens only to the pessimistic two-quantum
        // start — but admission is no longer serialized on one request wave per round trip.
        await Assert.That(budget.BudgetBytes).IsEqualTo(200);

        budget.NotePartialDeliverySuccess();
        await Assert.That(budget.BudgetBytes).IsEqualTo(200);

        // Slow start still owns subsequent growth once clean acknowledged passes complete.
        long now = s_t0 + Seconds(0.001);
        budget.OnAcked(
            ackedBytes: 100,
            budget.SnapshotDelivery(now - Seconds(0.001), appLimited: false),
            now);
        budget.CompleteAckedPass(now);

        await Assert.That(budget.BudgetBytes).IsEqualTo(400);
    }

    [Test]
    public async Task DelayOverTarget_DescendsBelowLegacyFloorThenWithholdsGrowth()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // Controllable delay proportional to the window (12ms at the descent floor, 96ms at
        // the optimistic window) against a 10ms target: every descent step demonstrably buys
        // latency, so the biased walk reaches the two-quantum floor instead of parking at
        // the legacy eight-quantum one.
        for (int i = 0; i < 2_000 && controller.WindowBytes > 200; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.00006 * controller.WindowBytes);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(200);

        // Let the experiment that reached the floor finish before pinning the schedule.
        for (int i = 0; i < 100 && controller.Phase != BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.00006 * controller.WindowBytes);
        }

        // At the floor and still over target: growth is withheld, so no further experiment
        // starts in either direction.
        long successes = controller.CapacityProbeSuccessCount;
        for (int i = 0; i < 100; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.00006 * controller.WindowBytes);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(200);
        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.Steady);
        await Assert.That(controller.CapacityProbeSuccessCount).IsEqualTo(successes);
    }

    [Test]
    public async Task DelayOverTarget_ProbesDownByQuarterWindow()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;

        // A fixed ambient delay lets slow start reach its optimistic 16-quantum window. Once
        // slow start ends, the still-missed target must use the accelerated 25% treatment
        // (16 -> 12), not the normal 12.5% knee-maintenance step (16 -> 14).
        for (int pass = 0; pass < 4; pass++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.050), false, controller.Generation, now);
            _ = controller.CompleteInterval(0, 0, now, 0);
        }

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.050);
        }

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
        await Assert.That(controller.WindowBytes).IsEqualTo(1_200);
    }

    [Test]
    public async Task CapBelowAcceleratedThreshold_UsesNormalStep()
    {
        var controller = new BrokerWindowController(
            targetSeconds: 0.010,
            floorBytes: 1,
            capBytes: 1_000,
            initialRequestBytes: 100,
            latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;

        for (int pass = 0; pass < 4; pass++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.050), false, controller.Generation, now);
            _ = controller.CompleteInterval(0, 0, now, 0);
        }

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);

        // The 10-quantum cap is below the 11-quantum accelerated threshold. Cap clamping
        // must not turn that threshold into 10 and permit the coarse 10 -> 7 treatment.
        await Assert.That(controller.WindowBytes).IsEqualTo(800);
    }

    [Test]
    public async Task AcceleratedDescent_StopsAtNormalPipelineFloor()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;

        for (int pass = 0; pass < 4; pass++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.050), false, controller.Generation, now);
            _ = controller.CompleteInterval(0, 0, now, 0);
        }

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);
        await Assert.That(controller.WindowBytes).IsEqualTo(1_200);
        _ = CompleteActiveProbe(
            controller,
            baselineWindow: 1_600,
            ref now,
            ref admissionBlocks,
            candidateSealToSendSeconds: 0.050,
            baselineSealToSendSeconds: 0.050);

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);
        await Assert.That(controller.WindowBytes).IsEqualTo(900);
        _ = CompleteActiveProbe(
            controller,
            baselineWindow: 1_200,
            ref now,
            ref admissionBlocks,
            candidateSealToSendSeconds: 0.050,
            baselineSealToSendSeconds: 0.050);

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);

        // The 25% treatment would jump 9 -> 6 quanta. Once that candidate would cross the
        // normal eight-quantum floor, use the 12.5% step (9 -> 7) for deep descent instead.
        await Assert.That(controller.WindowBytes).IsEqualTo(700);
    }

    [Test]
    public async Task RejectedAcceleratedDescent_RetriesWithNormalStep()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;

        for (int pass = 0; pass < 4; pass++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.050), false, controller.Generation, now);
            _ = controller.CompleteInterval(0, 0, now, 0);
        }

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.050);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(1_200);

        _ = CompleteActiveProbe(
            controller,
            baselineWindow: 1_600,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 50,
            candidateSealToSendSeconds: 0.050,
            baselineSealToSendSeconds: 0.050);

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.050);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(1_400);
    }

    [Test]
    public async Task DeepDescent_RequiresDemonstratedDelayGain()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // Delay is over target but window-independent (a fixed 50ms): shrinking below the
        // legacy floor cannot help, so every sub-floor experiment fails its delay-gain
        // requirement and the window holds at the legacy floor.
        for (int i = 0; i < 2_000; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.050);
        }

        await Assert.That(controller.WindowBytes).IsGreaterThanOrEqualTo(800);
    }

    [Test]
    public async Task DelayUnderTarget_KeepsLegacyFloor()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // On-target delay keeps the legacy eight-quantum floor: the governor's deep descent
        // is justified only by a missed latency target.
        for (int i = 0; i < 1_000; i++)
        {
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks);
        }

        await Assert.That(controller.WindowBytes).IsGreaterThanOrEqualTo(800);
    }

    [Test]
    public async Task BlockedDemand_RecoversWindowWithoutGoodputGain()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // Flat goodput walks the window down to the legacy floor; sustained admission
        // blocking then lets up-probes pass at "not worse" goodput, so the window recovers
        // instead of staying trapped under the +3% growth bar it can never clear on noise.
        for (int i = 0; i < 5_000; i++)
        {
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks);
        }

        await Assert.That(controller.WindowBytes).IsGreaterThan(1_600);
    }

    [Test]
    public async Task SlowStart_StopsDoublingWhenDelayGrowsOverTarget()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;

        // First pass: on-target delay records the baseline and doubles (200 -> 400).
        for (int i = 0; i < 8; i++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.003), false, controller.Generation, now);
        }

        _ = controller.CompleteInterval(0, 0, now, 0);
        await Assert.That(controller.WindowBytes).IsEqualTo(400);

        // Second pass: the doubling manufactured queueing (delay over target and well past
        // 1.5x the recorded baseline) — slow start ends without doubling again.
        for (int i = 0; i < 8; i++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.020), false, controller.Generation, now);
        }

        _ = controller.CompleteInterval(0, 0, now, 0);
        await Assert.That(controller.WindowBytes).IsEqualTo(400);

        // Slow start stays ended: further passes no longer double.
        _ = controller.CompleteInterval(0, 0, now, 0);
        await Assert.That(controller.WindowBytes).IsEqualTo(400);
    }

    [Test]
    public async Task SlowStart_AmbientOverTargetDelayKeepsDoubling()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;

        // A fixed 50ms delay that does not respond to the window (slow broker, long link)
        // is over target from the first acknowledgement but shows no growth between
        // doublings — it must not strangle the opening window.
        for (int pass = 0; pass < 4; pass++)
        {
            controller.RecordAcknowledgement(
                100, Seconds(0.001), Seconds(0.050), false, controller.Generation, now);
            _ = controller.CompleteInterval(0, 0, now, 0);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(1_600);
    }

    [Test]
    public async Task AdmissionWait_AloneDrivesDescentBelowLegacyFloor()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // The in-window pipeline reads as idle (no post-seal delay, RTT at minimum) while
        // blocked appends pay a wait proportional to the window. Only the admission-wait
        // channel can justify descent here; before it fed the governed delay this exact
        // shape parked at the legacy floor with callers queueing outside the window.
        for (int i = 0; i < 2_000 && controller.WindowBytes > 200; i++)
        {
            now += Seconds(0.510);
            admissionBlocks++;
            controller.RecordAcknowledgement(
                100, Seconds(0.001), 0, false, controller.Generation, now);
            _ = controller.CompleteInterval(
                admissionBlocks,
                controller.WindowBytes,
                now,
                admissionWaitTicks: Seconds(0.00006) * controller.WindowBytes);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(200);
    }

    [Test]
    public async Task AdmissionWait_SurfacesInPublishedDeliveryLatencyEwma()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        budget.CompleteAckedPass(s_t0);

        budget.RecordAdmissionWait(Seconds(0.050));
        DriveBudgetEpoch(budget, s_t0 + Seconds(0.510), 100, 0.001);

        await Assert.That(budget.DeliveryLatencyEwmaMicros).IsGreaterThan(40_000);
    }

    [Test]
    public async Task ProbeFailures_BackOffTheProbeSchedule()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        // Two consecutive failed experiments: each doubles the wait before the next probe.
        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        int epochsToSecondProbe = CountEpochsUntilProbe(controller, ref now, ref admissionBlocks);
        _ = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 50);
        int epochsToThirdProbe = CountEpochsUntilProbe(controller, ref now, ref admissionBlocks);

        await Assert.That(epochsToSecondProbe).IsGreaterThanOrEqualTo(120);
        await Assert.That(epochsToThirdProbe).IsGreaterThanOrEqualTo(240);
    }

    [Test]
    public async Task OverTargetProbeFailures_DoNotBackOffTheSchedule()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(0, 0, now, 0);

        // Window-independent 50ms delay keeps the target missed forever; sub-floor descents
        // repeatedly fail their delay-gain requirement.
        for (int i = 0; i < 4_000 && controller.CapacityProbeFailureCount < 2; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.050);
        }

        await Assert.That(controller.CapacityProbeFailureCount).IsGreaterThanOrEqualTo(2);

        // While the target is missed, failed experiments are the escape search: the next one
        // must arrive on the normal schedule, not a 4x/8x backed-off one (run 29552281754
        // froze the window at the slow-start ceiling for most of a run this way).
        int epochsToNextProbe = CountEpochsUntilProbe(
            controller,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);
        await Assert.That(epochsToNextProbe).IsLessThanOrEqualTo(100);
    }

    [Test]
    public async Task MultiConnection_OnTargetFloorScalesWithConnectionCount()
    {
        BrokerWindowController single = CreateController(latencyGovernorEnabled: true);
        BrokerWindowController multi = CreateController(latencyGovernorEnabled: true);
        _ = multi.SetCap(10_000, connectionCount: 3);

        // One connection keeps the legacy eight-quantum floor; three connections keep five
        // quanta per connection instead of sharing that floor (run 48772487105 walked a
        // three-connection broker down to ~3 quanta per connection with delay on target).
        await Assert.That(MinimumOnTargetWindowUnderGoodputNoise(single)).IsEqualTo(800);
        await Assert.That(MinimumOnTargetWindowUnderGoodputNoise(multi)).IsEqualTo(1_500);
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task BlockedDemandWithSpareDelay_ProbesUpInsteadOfDown(int connectionCount)
    {
        BrokerWindowController controller = CreateController(
            latencyGovernorEnabled: true,
            connectionCount: connectionCount);
        long now = s_t0;
        long admissionBlocks = 0L;

        // Callers block every epoch while delay sits far below target: shrinking the window
        // cannot buy latency at any routing width, so the first probe grows it instead
        // (#5065: one-connection brokers walked 16 -> 9 MiB under blocked demand).
        StartNextProbe(controller, BrokerWindowPhase.ProbeUp, ref now, ref admissionBlocks);

        await Assert.That(controller.WindowBytes).IsGreaterThan(1_600);
    }

    [Test]
    [Arguments(1, 700)]
    [Arguments(3, 2_100)]
    public async Task WireCeiling_BoundsGovernedWindowByInFlightRequests(
        int connectionCount,
        long expectedCap)
    {
        // MaxInFlight = 5 per connection: the governed window holds the in-flight requests plus
        // one sealing and one filling request per connection, never a ready-queue overhang
        // behind the in-flight limit (#5065: 16-18 quanta in front of a five-request wire).
        BrokerWindowController controller = CreateController(
            latencyGovernorEnabled: true,
            connectionCount: connectionCount,
            maxInFlightRequestsPerConnection: 5);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        long maximumWindow = 0;
        for (int i = 0; i < 600; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: 100 + i);
            maximumWindow = Math.Max(maximumWindow, controller.WindowBytes);
        }

        await Assert.That(controller.CapBytes).IsEqualTo(expectedCap);
        await Assert.That(maximumWindow).IsEqualTo(expectedCap);
        await Assert.That(controller.WindowBytes).IsEqualTo(expectedCap);
    }

    [Test]
    public async Task WireCeiling_TracksConnectionScalingAndRequestSize()
    {
        BrokerWindowController controller = CreateController(
            latencyGovernorEnabled: true,
            maxInFlightRequestsPerConnection: 5,
            wireRequestBytes: 200);

        // Requests coalesce batches up to the request size, so the ceiling counts requests of
        // that size rather than batch quanta.
        await Assert.That(controller.CapBytes).IsEqualTo(1_400);

        _ = controller.SetCap(10_000, connectionCount: 3);
        await Assert.That(controller.CapBytes).IsEqualTo(4_200);

        _ = controller.SetCap(10_000, connectionCount: 1);
        await Assert.That(controller.CapBytes).IsEqualTo(1_400);
    }

    [Test]
    public async Task WireCeiling_LeavesUngovernedCapUnchanged()
    {
        BrokerWindowController controller = CreateController(maxInFlightRequestsPerConnection: 5);

        await Assert.That(controller.CapBytes).IsEqualTo(10_000);
        await Assert.That(controller.WindowBytes).IsEqualTo(1_600);
    }

    [Test]
    public async Task WireCeiling_BudgetPassesInFlightLimitToController()
    {
        var budget = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: 10_000,
            initialRequestBytes: 100,
            coldStartBudgetBytes: 100,
            maxInFlightRequestsPerConnection: 5,
            wireRequestBytes: 100);

        await Assert.That(budget.WindowCapBytes).IsEqualTo(700);

        budget.SetCap(10_000, coldStartBudgetBytes: 300, s_t0, connectionCount: 3);
        await Assert.That(budget.WindowCapBytes).IsEqualTo(2_100);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task OnTargetDownProbe_UnderBlockedDemandRejectsGoodputLoss(
        bool recordAdmissionBlock,
        bool expectSuccess)
    {
        // Ungoverned, so the spare-delay withholding cannot skip the down-probe itself.
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            recordAdmissionBlock: recordAdmissionBlock);

        // A 0.5% goodput loss passes the 0.99 down-probe guard, but while callers are blocked
        // and delay meets the target that loss buys nothing: repeated noise-level passes
        // ratcheted one-connection windows down across a steady run (#5065).
        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 995,
            baselineLogicalBytes: 1_000,
            recordAdmissionBlock: recordAdmissionBlock);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(
            expectSuccess ? BrokerBudgetProbeOutcome.Succeeded : BrokerBudgetProbeOutcome.Failed);
    }

    [Test]
    public async Task BlockedDemandOnTarget_DoesNotRatchetSingleConnectionWindowDown()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        CompleteSlowStart(controller, ref now, ref admissionBlocks);

        // Five minutes of blocked demand with delay on target (6 ms against 10 ms) and
        // goodput that dips 0.5% whenever the window shrinks: noise-level shrinks must not
        // walk the window down (#5065: 16 -> 9 MiB, -1.07 to -1.28 %/min).
        long minimumWindow = long.MaxValue;
        for (int i = 0; i < 600; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: controller.WindowBytes < 1_600 ? 995 : 1_000,
                sealToSendSeconds: 0.006);
            if (controller.Phase == BrokerWindowPhase.Steady)
            {
                minimumWindow = Math.Min(minimumWindow, controller.WindowBytes);
            }
        }

        // Treatments may dip below 1,600 while they run, but no shrink is ever kept.
        await Assert.That(minimumWindow).IsGreaterThanOrEqualTo(1_600);
        await Assert.That(controller.CapacityProbeFailureCount).IsGreaterThan(0);
    }

    [Test]
    public async Task StarvedWindow_RecoversToOnTargetFloorOnceDelayMeetsTarget()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        DescendToLatencyFloor(controller, ref now, ref admissionBlocks);

        // The startup spike passes: delay is back on target while callers keep blocking.
        // The two-quantum window returns to the eight-quantum on-target floor within a few
        // seconds instead of climbing one sparse up-probe at a time (#5065: brokers stuck at
        // 3-5 MiB beside 16 MiB peers with hundreds of thousands of admission blocks).
        int epochs = 0;
        while (epochs < 40 && controller.WindowBytes < 800)
        {
            epochs++;
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(800);
        await Assert.That(epochs).IsLessThanOrEqualTo(30);
    }

    [Test]
    public async Task StarvedWindow_QuietEpochsBreakTheRecoveryStreak()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        DescendToLatencyFloor(controller, ref now, ref admissionBlocks);

        // Delay is on target, but every fourth epoch is quiet: no caller blocks and nothing is
        // acknowledged or outstanding. Recovery needs four consecutive blocked on-target epochs, so three
        // blocked epochs on each side of a quiet one must never restore the on-target floor.
        long maximumWindow = 0;
        for (int i = 0; i < 40; i++)
        {
            bool quiet = i % 4 == 3;
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: quiet ? 0 : 100,
                recordAdmissionBlock: !quiet,
                observedOutstandingBytes: quiet ? 0 : null);
            maximumWindow = Math.Max(maximumWindow, controller.WindowBytes);
        }

        await Assert.That(maximumWindow).IsLessThan(800);
    }

    [Test]
    public async Task WireCeiling_BetweenQuantaStillLeavesSlowStartAndGovernsDelay()
    {
        // Requests of 1.1 quanta with five in flight put the wire ceiling at 770 bytes, between
        // quanta. Windows take whole quanta, so the cap is 700: an unreachable 770 kept slow
        // start waiting for its optimistic window forever, so the governor never descended on
        // a missed target and never recovered a starved window.
        BrokerWindowController controller = CreateController(
            latencyGovernorEnabled: true,
            maxInFlightRequestsPerConnection: 5,
            wireRequestBytes: 110);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        await Assert.That(controller.CapBytes).IsEqualTo(700);

        DescendToLatencyFloor(controller, ref now, ref admissionBlocks);
        int epochs = 0;
        while (epochs < 40 && controller.WindowBytes < 700)
        {
            epochs++;
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(700);
        await Assert.That(epochs).IsLessThanOrEqualTo(30);
    }

    [Test]
    public async Task StarvedWindow_StaysBelowFloorWithoutBlockedDemand()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        DescendToLatencyFloor(controller, ref now, ref admissionBlocks);

        // Delay meets the target but no caller blocks: the small window clips no demand.
        for (int i = 0; i < 20; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                recordAdmissionBlock: false);
        }

        await Assert.That(controller.WindowBytes).IsEqualTo(200);
    }

    [Test]
    public async Task UpProbe_RejectsGrowthThatInflatesDelayTailUnderOnTargetMean()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        // The larger window lifts goodput 10% with a byte-weighted mean delay well under the
        // 10 ms target, but one request per epoch now waits 30 ms. The mean alone hid
        // 20-35 ms tails beneath a 5-9 ms mean (#5065); growth must not buy goodput that way.
        BrokerWindowDecision decision = default;
        for (int i = 0; i < 100 && controller.Phase != BrokerWindowPhase.Steady; i++)
        {
            bool candidateActive = controller.WindowBytes != baselineWindow;
            now += Seconds(0.510);
            admissionBlocks++;
            controller.RecordAcknowledgement(
                candidateActive ? 1_100 : 1_000,
                rttTicks: Seconds(0.001),
                sealToSendTicks: 0,
                appLimited: false,
                controller.Generation,
                now);
            if (candidateActive)
            {
                controller.RecordAcknowledgement(
                    10,
                    rttTicks: Seconds(0.001),
                    sealToSendTicks: Seconds(0.030),
                    appLimited: false,
                    controller.Generation,
                    now);
            }

            decision = controller.CompleteInterval(
                admissionBlocks,
                controller.WindowBytes,
                now,
                admissionWaitTicks: 0);
        }

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
    }

    [Test]
    public async Task UpProbe_IgnoresDelayTailOfEarlierGenerationAcknowledgements()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        // The candidate window lifts goodput 10% at a 1 ms delay. The 30 ms acknowledgement
        // each epoch belongs to a request admitted under an earlier window: it must not veto
        // the window on trial, just as it is excluded from the generation-qualified mean.
        BrokerWindowDecision decision = default;
        for (int i = 0; i < 100 && controller.Phase != BrokerWindowPhase.Steady; i++)
        {
            bool candidateActive = controller.WindowBytes != baselineWindow;
            now += Seconds(0.510);
            admissionBlocks++;
            controller.RecordAcknowledgement(
                candidateActive ? 1_100 : 1_000,
                rttTicks: Seconds(0.001),
                sealToSendTicks: 0,
                appLimited: false,
                controller.Generation,
                now);
            if (candidateActive)
            {
                controller.RecordAcknowledgement(
                    10,
                    rttTicks: Seconds(0.001),
                    sealToSendTicks: Seconds(0.030),
                    appLimited: false,
                    controller.Generation - 1,
                    now);
            }

            decision = controller.CompleteInterval(
                admissionBlocks,
                controller.WindowBytes,
                now,
                admissionWaitTicks: 0);
        }

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Succeeded);
        await Assert.That(controller.WindowBytes).IsGreaterThan(baselineWindow);
    }

    [Test]
    public async Task OnTargetBackoff_ClampsAsSoonAsDelayCrossesTarget()
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        CompleteSlowStart(controller, ref now, ref admissionBlocks);

        // An on-target failure backs the next probe off to 120 epochs.
        FailNextDownProbe(controller, ref now, ref admissionBlocks);

        // A standing queue then pushes delay over target: the backed-off schedule must not
        // hold the window for another minute (run 48772487105 held 16 quanta for eight
        // minutes at p95 34 ms); descent starts within a few seconds.
        int epochsToProbe = CountEpochsUntilProbe(
            controller,
            ref now,
            ref admissionBlocks,
            sealToSendSeconds: 0.050);

        await Assert.That(epochsToProbe).IsLessThanOrEqualTo(8);
        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
    }

    [Test]
    [Arguments(104, false)]
    [Arguments(110, true)]
    public async Task BlockedUpProbe_DelayClimbTowardTargetRequiresCommensurateGoodput(
        int candidateLogicalBytes,
        bool expectSuccess)
    {
        BrokerWindowController controller = CreateController(latencyGovernorEnabled: true);
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        CompleteSlowStart(controller, ref now, ref admissionBlocks);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        // Blocked demand alone accepts "not worse" goodput, but this treatment also climbs
        // from 0 to 4 ms of delay against a 10 ms target. A 12.5% larger window must now buy
        // at least half that growth in goodput: +4% is noise, +10% pays for the queue.
        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: candidateLogicalBytes,
            candidateSealToSendSeconds: 0.004);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(
            expectSuccess ? BrokerBudgetProbeOutcome.Succeeded : BrokerBudgetProbeOutcome.Failed);
    }

    [Test]
    public async Task UpProbeTreatment_AbortsEarlyOnDelayBlowThrough()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        // The treatment blows through twice the target and twice the entry delay: the
        // experiment cannot pass the final delay veto, so it aborts on the first qualified
        // treatment epoch instead of holding the inflated window for the full sandwich.
        BrokerWindowDecision decision = default;
        for (int i = 0; i < 3 && controller.Phase != BrokerWindowPhase.Steady; i++)
        {
            decision = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.200);
        }

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.Steady);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
    }

    [Test]
    public async Task ColdStartWave_WiderThanSlowStartEntry_RaisesPreAckWindow()
    {
        // Three connections per broker produce a cold-start wave of three single-connection
        // quanta; the pre-ack window must carry the whole wave even though slow start now
        // enters at two quanta of one connection.
        var budget = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: 10_000,
            initialRequestBytes: 100,
            coldStartBudgetBytes: 300);

        await Assert.That(budget.BudgetBytes).IsEqualTo(300);
        await Assert.That(budget.TryReserve(300, out _)).IsTrue();
        await Assert.That(budget.TryReserve(1, out _)).IsFalse();
        budget.Release(300);
    }

    [Test]
    public async Task InitialWindow_SlowStartsFromFloorOnlyWhileGovernorEnabled()
    {
        BrokerWindowController governed = CreateController(latencyGovernorEnabled: true);
        await Assert.That(governed.WindowBytes).IsEqualTo(200);

        BrokerWindowController legacy = CreateController();
        await Assert.That(legacy.WindowBytes).IsEqualTo(1_600);
    }

    [Test]
    public async Task TryReserve_AtomicallyEnforcesWindow()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);

        await Assert.That(budget.TryReserve(1_000, out long firstGeneration)).IsTrue();
        await Assert.That(budget.TryReserve(600, out long secondGeneration)).IsTrue();
        await Assert.That(budget.TryReserve(1, out _)).IsFalse();
        await Assert.That(budget.UnackedBytes).IsEqualTo(1_600);
        await Assert.That(firstGeneration).IsEqualTo(budget.CurrentGeneration);
        await Assert.That(secondGeneration).IsEqualTo(budget.CurrentGeneration);

        budget.Release(1_600);
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task TryReserve_OversizedRequestCannotStarveBehindWindowOccupancy()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 400, initialRequestBytes: 100);

        await Assert.That(budget.TryReserve(400, out _)).IsTrue();
        await Assert.That(budget.TryReserve(500, out _)).IsTrue();
        await Assert.That(budget.TryReserve(1, out _)).IsFalse();
        await Assert.That(budget.TryReserve(500, out _)).IsFalse();
        await Assert.That(budget.UnackedBytes).IsEqualTo(900);

        budget.Release(500);
        await Assert.That(budget.UnackedBytes).IsEqualTo(400);
        budget.Release(400);
    }

    [Test]
    public async Task Release_UnderflowClampsAccountingAndRecordsDiagnostic()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);

        await Assert.That(budget.TryReserve(100, out _)).IsTrue();
        budget.Release(101);

        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
        await Assert.That(budget.AccountingUnderflowCount).IsEqualTo(1);
        await Assert.That(budget.TryReserve(budget.BudgetBytes, out _)).IsTrue();
        budget.Release(budget.BudgetBytes);
    }

    [Test]
    public async Task ConcurrentReservations_CannotOvershootWindow()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        int successes = 0;

        Parallel.For(0, 256, _ =>
        {
            if (budget.TryReserve(10, out _))
            {
                Interlocked.Increment(ref successes);
            }
        });

        await Assert.That(successes).IsEqualTo(160);
        await Assert.That(budget.UnackedBytes).IsEqualTo(budget.BudgetBytes);
        budget.Release(successes * 10L);
    }

    [Test]
    public async Task AdmissionFlushClaim_RequiresBrokerWithoutPipelineProgress()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);

        await Assert.That(budget.TryClaimAdmissionFlush(out long firstClaim)).IsTrue();
        await Assert.That(budget.TryClaimAdmissionFlush(out _)).IsFalse();
        await Assert.That(budget.IsAdmissionFlushClaimActive(firstClaim)).IsTrue();

        budget.RecordPipelineBatchEntered();

        await Assert.That(budget.PipelineBatchCount).IsEqualTo(1);
        await Assert.That(budget.IsAdmissionFlushClaimActive(firstClaim)).IsFalse();
        await Assert.That(budget.TryClaimAdmissionFlush(out _)).IsFalse();

        budget.RecordPipelineBatchExited();

        await Assert.That(budget.PipelineBatchCount).IsEqualTo(0);
        await Assert.That(budget.TryClaimAdmissionFlush(out long nextClaim)).IsTrue();
        await Assert.That(nextClaim).IsNotEqualTo(firstClaim);
        budget.ReleaseAdmissionFlushClaim(nextClaim);
    }

    [Test]
    public async Task AdmissionFlushClaim_StaleReleaseCannotCancelNewOwner()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);

        await Assert.That(budget.TryClaimAdmissionFlush(out long staleClaim)).IsTrue();
        budget.RecordPipelineBatchEntered();
        budget.RecordPipelineBatchExited();
        await Assert.That(budget.TryClaimAdmissionFlush(out long activeClaim)).IsTrue();

        budget.ReleaseAdmissionFlushClaim(staleClaim);

        await Assert.That(budget.IsAdmissionFlushClaimActive(activeClaim)).IsTrue();
        budget.ReleaseAdmissionFlushClaim(activeClaim);
    }

    [Test]
    public async Task SetCap_ClampsWindowAndAdvancesGeneration()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        long generation = budget.CurrentGeneration;

        budget.SetCap(250, s_t0);

        await Assert.That(budget.BudgetBytes).IsEqualTo(250);
        await Assert.That(budget.CurrentGeneration).IsGreaterThan(generation);
    }

    [Test]
    public async Task FragmentedAcknowledgements_DoNotRedefineWindowQuantum()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        budget.CompleteAckedPass(s_t0);

        long now = s_t0;
        for (int i = 0; i < 4; i++)
        {
            now += Seconds(0.510);
            DriveBudgetEpoch(budget, now, logicalBytes: 10, rttSeconds: 0.001);
        }

        await Assert.That(budget.BudgetBytes).IsEqualTo(1_600);
        await Assert.That(budget.MaxRateBytesPerSecond).IsGreaterThan(0);
    }

    [Test]
    public async Task StaleGenerationFeedback_DoesNotMoveWindow()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        long initialGeneration = budget.CurrentGeneration;
        budget.CompleteAckedPass(s_t0);
        long initialWindow = budget.BudgetBytes;

        DriveBudgetEpoch(
            budget,
            s_t0 + Seconds(0.510),
            100,
            0.001,
            admissionGeneration: initialGeneration - 1);

        await Assert.That(budget.BudgetBytes).IsEqualTo(initialWindow);
    }

    [Test]
    public async Task IdleAppLimitedTraffic_DoesNotStartCapacityProbe()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        long initialWindow = controller.WindowBytes;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        for (int i = 0; i < 100; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                appLimited: true,
                recordAdmissionBlock: false,
                observedOutstandingBytes: 0);
        }

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.Steady);
        await Assert.That(controller.WindowBytes).IsEqualTo(initialWindow);
    }

    [Test]
    public async Task OccupancyPressure_AloneStartsCapacityProbe()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                appLimited: true,
                recordAdmissionBlock: false,
                observedOutstandingBytes: controller.WindowBytes);
        }

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
    }

    [Test]
    public async Task AdmissionPressure_AloneStartsCapacityProbe()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                appLimited: true,
                observedOutstandingBytes: 0);
        }

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
    }

    [Test]
    public async Task LoadedEpoch_AloneStartsCapacityProbe()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        for (int i = 0; i < 100 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                recordAdmissionBlock: false,
                observedOutstandingBytes: 0);
        }

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
    }

    [Test]
    public async Task PersistentQueueDelay_DoesNotBypassSettledProbeSchedule()
    {
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        budget.CompleteAckedPass(s_t0);
        DriveBudgetEpoch(budget, s_t0 + Seconds(0.510), 100, 0.001);
        long initialWindow = budget.BudgetBytes;

        DriveBudgetEpoch(budget, s_t0 + Seconds(1.020), 100, 0.030);
        DriveBudgetEpoch(budget, s_t0 + Seconds(1.530), 100, 0.030);
        DriveBudgetEpoch(budget, s_t0 + Seconds(2.040), 100, 0.030);

        await Assert.That(budget.Phase).IsEqualTo(BrokerWindowPhase.Steady);
        await Assert.That(budget.BudgetBytes).IsEqualTo(initialWindow);
        await Assert.That(budget.DeliveryLatencyEwmaMicros).IsGreaterThan(0);
    }

    [Test]
    public async Task DownProbe_KeepsSmallerWindowWhenGoodputIsPreserved()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        ReachSteady(controller, ref now, ref admissionBlocks);

        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks);

        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.ProbeDown);
        await Assert.That(controller.WindowBytes).IsLessThan(baselineWindow);
        long probedWindow = controller.WindowBytes;

        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Succeeded);
        await Assert.That(controller.WindowBytes).IsEqualTo(probedWindow);
        await Assert.That(controller.CapacityProbeSuccessCount).IsEqualTo(1);
    }

    [Test]
    public async Task DownProbe_RevertsSmallerWindowWhenGoodputFalls()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        long baselineWindow = controller.WindowBytes;

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks);

        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 50);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
        await Assert.That(controller.CapacityProbeFailureCount).IsEqualTo(1);
    }

    [Test]
    public async Task DownProbe_DoesNotUseIncompletePostSealDelayAsVeto()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        long baselineWindow = controller.WindowBytes;

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks);

        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateSealToSendSeconds: 0.050);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Succeeded);
        await Assert.That(controller.WindowBytes).IsLessThan(baselineWindow);
    }

    [Test]
    public async Task ActiveProbe_MixedGenerationsAbortAndRestoreBaseline()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        long baselineWindow = controller.WindowBytes;

        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks);

        BrokerWindowDecision decision = default;
        for (int i = 0; i < 4; i++)
        {
            decision = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                admissionGeneration: 0);
        }

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.Phase).IsEqualTo(BrokerWindowPhase.Steady);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
        await Assert.That(controller.CapacityProbeFailureCount).IsEqualTo(1);
    }

    [Test]
    public async Task UpProbe_RejectsWindowGrowthWithoutGoodputGrowth()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        ReachSteady(controller, ref now, ref admissionBlocks);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        // No admission blocking during the experiment: unblocked flat goodput must not buy
        // a larger window (blocked demand relaxes this bar — see
        // BlockedDemand_RecoversWindowWithoutGoodputGain).
        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            recordAdmissionBlock: false);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
        await Assert.That(controller.CapacityProbeFailureCount).IsEqualTo(2);
    }

    [Test]
    public async Task UpProbe_KeepsLargerWindowWhenGoodputGrows()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);
        long probedWindow = controller.WindowBytes;

        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 120);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Succeeded);
        await Assert.That(controller.WindowBytes).IsEqualTo(probedWindow);
        await Assert.That(controller.CapacityProbeSuccessCount).IsEqualTo(1);
    }

    [Test]
    public async Task UpProbe_RejectsGoodputGrowthWithControlledDelayInflation()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        BrokerWindowDecision decision = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 120,
            candidateSealToSendSeconds: 0.050);

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
    }

    [Test]
    public async Task UpProbe_SandwichCancelsLinearRunnerTrend()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);

        FailNextDownProbe(controller, ref now, ref admissionBlocks);
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeUp,
            ref now,
            ref admissionBlocks);

        BrokerWindowDecision decision = default;
        int epoch = 0;
        while (controller.Phase == BrokerWindowPhase.ProbeUp && epoch < 100)
        {
            decision = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: 100 + epoch++,
                recordAdmissionBlock: false);
        }

        await Assert.That(decision.ProbeOutcome).IsEqualTo(BrokerBudgetProbeOutcome.Failed);
        await Assert.That(controller.WindowBytes).IsEqualTo(baselineWindow);
    }

    [Test]
    public async Task CapacityProbes_NeverShrinkBelowFixedPipelineFloor()
    {
        BrokerWindowController controller = CreateController();
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks, rttSeconds: 0.001);
        for (int i = 0; i < 1_000; i++)
        {
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks, rttSeconds: 0.050);
        }

        await Assert.That(controller.RequestQuantumBytes).IsEqualTo(100);
        await Assert.That(controller.WindowBytes).IsGreaterThanOrEqualTo(800);
    }

    [Test]
    public async Task PartitionBatch_RefundsEstimateAndTransfersReservation()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1_024
        };
        var batch = new PartitionBatch(new TopicPartition("topic", 0), options);
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        const int LeaseBytes = 1_024;
        await Assert.That(budget.TryReserve(LeaseBytes, out long generation)).IsTrue();

        RecordAppendResult append = batch.TryAppendFromSpans(
            timestamp: 1,
            keyData: ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            valueData: new byte[10],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize: 200);
        batch.AddAdmissionLease(budget, generation, LeaseBytes);
        ReadyBatch ready = batch.Complete()!;

        await Assert.That(append.Success).IsTrue();
        await Assert.That(ready.UnackedReservedBytes).IsEqualTo(ready.DataSize);
        await Assert.That(budget.UnackedBytes).IsEqualTo(ready.DataSize);

        ready.Fail(new InvalidOperationException("test cleanup"));
        ready.Reset();
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionBatch_MultipleRecordsReuseOneBrokerLease()
    {
        var batch = new PartitionBatch(
            new TopicPartition("topic", 0),
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                BatchSize = 1_024
            });
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        await Assert.That(budget.TryReserve(1_024, out long generation)).IsTrue();
        batch.AddAdmissionLease(budget, generation, 1_024);

        for (int i = 0; i < 2; i++)
        {
            RecordAppendResult append = batch.TryAppendFromSpans(
                timestamp: i + 1,
                keyData: ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                valueData: new byte[10],
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                estimatedSize: 64);
            await Assert.That(append.Success).IsTrue();
            await Assert.That(budget.UnackedBytes).IsEqualTo(1_024);
        }

        ReadyBatch ready = batch.Complete()!;
        await Assert.That(budget.UnackedBytes).IsEqualTo(ready.DataSize);
        ready.Fail(new InvalidOperationException("test cleanup"));
        ready.Reset();
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionBatch_MixedLeaseGenerationsClearAdmissionGeneration()
    {
        var batch = new PartitionBatch(
            new TopicPartition("topic", 0),
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                BatchSize = 1_024
            });
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        const int LeaseBytes = 1_024;
        await Assert.That(budget.TryReserve(LeaseBytes, out long generation)).IsTrue();

        batch.AddAdmissionLease(budget, generation, LeaseBytes / 2);
        batch.AddAdmissionLease(budget, generation + 1, LeaseBytes / 2);
        RecordAppendResult append = batch.TryAppendFromSpans(
            timestamp: 1,
            keyData: ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            valueData: new byte[10],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize: 200);
        ReadyBatch ready = batch.Complete()!;

        await Assert.That(append.Success).IsTrue();
        await Assert.That(ready.AdmissionGeneration).IsEqualTo(0);
        await Assert.That(ready.UnackedReservedBytes).IsEqualTo(ready.DataSize);
        await Assert.That(budget.UnackedBytes).IsEqualTo(ready.DataSize);

        ready.Fail(new InvalidOperationException("test cleanup"));
        ready.Reset();
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionBatch_UnderReservedTopUpClearsAdmissionGeneration()
    {
        var batch = new PartitionBatch(
            new TopicPartition("topic", 0),
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                BatchSize = 1_024
            });
        BrokerUnackedByteBudget budget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        const int LeaseBytes = 64;
        await Assert.That(budget.TryReserve(LeaseBytes, out long generation)).IsTrue();
        batch.AddAdmissionLease(budget, generation, LeaseBytes);

        RecordAppendResult append = batch.TryAppendFromSpans(
            timestamp: 1,
            keyData: ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            valueData: new byte[128],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize: 200);
        ReadyBatch ready = batch.Complete()!;

        await Assert.That(append.Success).IsTrue();
        await Assert.That(ready.DataSize).IsGreaterThan(LeaseBytes);
        await Assert.That(ready.AdmissionGeneration).IsEqualTo(0);
        await Assert.That(ready.UnackedReservedBytes).IsEqualTo(ready.DataSize);
        await Assert.That(budget.UnackedBytes).IsEqualTo(ready.DataSize);

        ready.Fail(new InvalidOperationException("test cleanup"));
        ready.Reset();
        await Assert.That(budget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionBatch_LeaderChangeTransfersExistingReservation()
    {
        var batch = new PartitionBatch(
            new TopicPartition("topic", 0),
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                BatchSize = 1_024
            });
        BrokerUnackedByteBudget oldBudget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        BrokerUnackedByteBudget newBudget = CreateBudget(capBytes: 10_000, initialRequestBytes: 100);
        _ = oldBudget.TryReserve(1_024, out long oldGeneration);
        _ = newBudget.TryReserve(1_024, out long newGeneration);

        batch.AddAdmissionLease(oldBudget, oldGeneration, 1_024);
        batch.AddAdmissionLease(newBudget, newGeneration, 1_024);

        await Assert.That(oldBudget.UnackedBytes).IsEqualTo(0);
        await Assert.That(newBudget.UnackedBytes).IsEqualTo(2_048);
        await Assert.That(batch.Complete()).IsNull();
        await Assert.That(newBudget.UnackedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task CommonAdmissionGeneration_RejectsMixedRequests()
    {
        var first = new ReadyBatch { AdmissionGeneration = 7 };
        var second = new ReadyBatch { AdmissionGeneration = 7 };
        ReadyBatch[] batches = [first, second];

        await Assert.That(BrokerSender.GetCommonAdmissionGeneration(batches, 2)).IsEqualTo(7);

        second.AdmissionGeneration = 8;
        await Assert.That(BrokerSender.GetCommonAdmissionGeneration(batches, 2)).IsEqualTo(0);
    }

    private static BrokerUnackedByteBudget CreateBudget(long capBytes, long initialRequestBytes)
    {
        return new(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: capBytes,
            initialRequestBytes: initialRequestBytes);
    }

    private static BrokerWindowController CreateController(
        bool latencyGovernorEnabled = false,
        int connectionCount = 1,
        int maxInFlightRequestsPerConnection = 0,
        long wireRequestBytes = 0)
    {
        return new(
            targetSeconds: 0.010,
            floorBytes: 1,
            capBytes: 10_000,
            initialRequestBytes: 100,
            latencyGovernorEnabled: latencyGovernorEnabled,
            connectionCount: connectionCount,
            maxInFlightRequestsPerConnection: maxInFlightRequestsPerConnection,
            wireRequestBytes: wireRequestBytes);
    }

    private static void DescendToLatencyFloor(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks)
    {
        // Delay proportional to the window keeps the target missed until the two-quantum
        // descent floor, as in DelayOverTarget_DescendsBelowLegacyFloorThenWithholdsGrowth.
        for (int i = 0; i < 2_000
            && (controller.WindowBytes > 200 || controller.Phase != BrokerWindowPhase.Steady); i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: 0.00006 * controller.WindowBytes);
        }

        if (controller.WindowBytes != 200 || controller.Phase != BrokerWindowPhase.Steady)
        {
            throw new InvalidOperationException("Controller did not settle at the descent floor.");
        }
    }

    private static void CompleteSlowStart(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks)
    {
        // Slow start doubles from the two-quantum floor to the 16-quantum optimistic window.
        for (int i = 0; i < 10 && controller.WindowBytes < 1_600; i++)
        {
            _ = DriveControllerEpoch(controller, ref now, ref admissionBlocks);
        }

        if (controller.WindowBytes != 1_600 || controller.Phase != BrokerWindowPhase.Steady)
        {
            throw new InvalidOperationException("Slow start did not reach the optimistic window.");
        }
    }

    private static long MinimumOnTargetWindowUnderGoodputNoise(BrokerWindowController controller)
    {
        long now = s_t0;
        long admissionBlocks = 0L;
        _ = controller.CompleteInterval(admissionBlocks, 0, now, 0);
        long minimumWindow = long.MaxValue;
        for (int i = 0; i < 3_000; i++)
        {
            // +/-2% goodput noise with delay on target and no blocked callers: down-probes pass
            // on noise, so only the on-target floor bounds the walk.
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: i % 2 == 0 ? 102 : 98,
                recordAdmissionBlock: false);
            if (i >= 10)
            {
                minimumWindow = Math.Min(minimumWindow, controller.WindowBytes);
            }
        }

        return minimumWindow;
    }

    private static BrokerUnackedByteBudget CreateColdStartBudget()
    {
        return new(
            targetSeconds: 0.010,
            floorBytes: 1,
            initialCapBytes: 10_000,
            initialRequestBytes: 100,
            coldStartBudgetBytes: 100);
    }

    private static void DriveBudgetEpoch(
        BrokerUnackedByteBudget budget,
        long now,
        long logicalBytes,
        double rttSeconds,
        long? admissionGeneration = null)
    {
        long rttTicks = Seconds(rttSeconds);
        budget.RecordAdmissionBlock(now);
        budget.ObserveWrittenUnackedBytes(budget.BudgetBytes);
        budget.OnAcked(
            logicalBytes,
            budget.SnapshotDelivery(
                now - rttTicks,
                appLimited: false,
                oldestBatchTimestamp: now - rttTicks,
                admissionGeneration ?? budget.CurrentGeneration),
            now);
        budget.CompleteAckedPass(now);
    }

    private static void ReachSteady(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks)
    {
        if (controller.Phase != BrokerWindowPhase.Steady)
        {
            throw new InvalidOperationException("Controller did not leave startup.");
        }
    }

    private static void StartNextProbe(
        BrokerWindowController controller,
        BrokerWindowPhase expectedPhase,
        ref long now,
        ref long admissionBlocks,
        double sealToSendSeconds = 0,
        bool recordAdmissionBlock = true)
    {
        // Consecutive probe failures back the schedule off exponentially (up to 8x the
        // 60-epoch interval), so allow the longest backed-off wait before giving up.
        for (int i = 0; i < 600 && controller.Phase == BrokerWindowPhase.Steady; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: sealToSendSeconds,
                recordAdmissionBlock: recordAdmissionBlock);
        }

        if (controller.Phase != expectedPhase)
        {
            throw new InvalidOperationException(
                $"Expected {expectedPhase}, reached {controller.Phase}.");
        }
    }

    private static BrokerWindowDecision CompleteActiveProbe(
        BrokerWindowController controller,
        long baselineWindow,
        ref long now,
        ref long admissionBlocks,
        long candidateLogicalBytes = 100,
        long baselineLogicalBytes = 100,
        double candidateSealToSendSeconds = 0,
        double baselineSealToSendSeconds = 0,
        bool recordAdmissionBlock = true)
    {
        BrokerWindowDecision decision = default;
        for (int i = 0; i < 100 && controller.Phase != BrokerWindowPhase.Steady; i++)
        {
            bool candidateActive = controller.WindowBytes != baselineWindow;
            decision = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                logicalBytes: candidateActive ? candidateLogicalBytes : baselineLogicalBytes,
                sealToSendSeconds: candidateActive
                    ? candidateSealToSendSeconds
                    : baselineSealToSendSeconds,
                recordAdmissionBlock: recordAdmissionBlock);
        }

        if (controller.Phase != BrokerWindowPhase.Steady)
        {
            throw new InvalidOperationException("Capacity probe did not complete.");
        }

        return decision;
    }

    private static int CountEpochsUntilProbe(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks,
        double sealToSendSeconds = 0)
    {
        for (int i = 1; i <= 1_000; i++)
        {
            _ = DriveControllerEpoch(
                controller,
                ref now,
                ref admissionBlocks,
                sealToSendSeconds: sealToSendSeconds);
            if (controller.Phase != BrokerWindowPhase.Steady)
            {
                return i;
            }
        }

        throw new InvalidOperationException("No probe started within 1,000 epochs.");
    }

    private static void FailNextDownProbe(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks)
    {
        // Without blocked callers, so governed controllers do not withhold the speculative
        // down-probe for spare delay.
        long baselineWindow = controller.WindowBytes;
        StartNextProbe(
            controller,
            BrokerWindowPhase.ProbeDown,
            ref now,
            ref admissionBlocks,
            recordAdmissionBlock: false);
        _ = CompleteActiveProbe(
            controller,
            baselineWindow,
            ref now,
            ref admissionBlocks,
            candidateLogicalBytes: 50,
            recordAdmissionBlock: false);
    }

    private static BrokerWindowDecision DriveControllerEpoch(
        BrokerWindowController controller,
        ref long now,
        ref long admissionBlocks,
        double rttSeconds = 0.001,
        long logicalBytes = 100,
        long? admissionGeneration = null,
        double sealToSendSeconds = 0,
        bool appLimited = false,
        bool recordAdmissionBlock = true,
        long? observedOutstandingBytes = null)
    {
        now += Seconds(0.510);
        if (recordAdmissionBlock)
        {
            admissionBlocks++;
        }

        controller.RecordAcknowledgement(
            logicalBytes,
            rttTicks: Seconds(rttSeconds),
            sealToSendTicks: Seconds(sealToSendSeconds),
            appLimited,
            admissionGeneration ?? controller.Generation,
            now);
        return controller.CompleteInterval(
            admissionBlocks,
            observedOutstandingBytes ?? controller.WindowBytes,
            now,
            admissionWaitTicks: 0);
    }
}
