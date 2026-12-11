using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dekaf.Internal;

namespace Dekaf.Producer;

internal enum BrokerBudgetProbeType
{
    MinimumRtt,
    Capacity
}

internal enum BrokerBudgetProbeOutcome
{
    Started,
    Succeeded,
    Failed
}

internal readonly record struct BrokerBudgetProbeEvent(
    BrokerBudgetProbeType ProbeType,
    BrokerBudgetProbeOutcome Outcome,
    DateTimeOffset OccurredAtUtc,
    long DurationMilliseconds,
    long BudgetBytes,
    long UnackedBytes);

/// <summary>
/// Per-broker logical-byte congestion window and admission gate.
/// <para>
/// A partition batch acquires fixed-size byte leases and records consume the credit locally.
/// Sealing refunds unused credit and transfers the exact logical batch bytes through
/// acknowledgement. Compressed bytes remain a separate socket-pipeline concern in
/// <see cref="BrokerSender"/>.
/// </para>
/// <para>
/// The batch gate is multi-writer and amortizes compare/exchange reservations across many
/// records. The adaptive controller is single-writer: only the owning broker response loop
/// calls <see cref="OnAcked"/>,
/// <see cref="CompleteAckedPass"/>, and <see cref="SetCap(long, long)"/>. It publishes one byte limit and
/// generation for appenders to read.
/// </para>
/// </summary>
internal sealed class BrokerUnackedByteBudget
{
    internal readonly record struct DeliverySnapshot(
        long SendTimestamp,
        bool AppLimited,
        long OldestBatchTimestamp,
        long UnackedBytesAtSend,
        long AdmissionGeneration);

    internal const int CapBatchMultiplier = 32;
    internal const int AdmissionBlockHistogramBucketCount = 24;

    private const int HistogramBucketCount = 16;
    private const int RequestSizeHistogramShift = 8;
    private const int MaxProbeDiagnosticEvents = 4_096;

    private readonly BrokerWindowController _controller;
    private readonly long _floorBytes;
    private readonly long[] _requestSizeLog2Histogram = new long[HistogramBucketCount];
    private readonly long[] _requestRttMicrosLog2Histogram = new long[HistogramBucketCount];
    private readonly long[]? _admissionBlockMicrosLog2Histogram;
    private readonly object? _probeDiagnosticsLock;
    private readonly Queue<BrokerBudgetProbeEvent>? _probeEvents;

    // Charged by appending threads and released by the sender; padded away from the read-mostly
    // budget and generation fields.
    private PaddedInt64 _unackedBytes;
    private long _budgetBytes;
    private long _generation;
    private long _admissionBlockEvents;
    private long _admissionWaitTicks;
    private long _admissionBlockedSinceTimestamp;
    private long _pendingOutstandingPeakBytes;
    private long _minimumRttMicros;
    private long _maxRateBytesPerSecond;
    private long _deliveryLatencyEwmaMicros;
    private long _capacityProbeSuccessCount;
    private long _capacityProbeFailureCount;
    private long _accountingUnderflowCount;
    private long _pipelineBatchCount;
    private long _admissionFlushClaim;
    private long _nextAdmissionFlushClaim;
    private long _probeStartedTimestamp;
    private double _latencyBudgetScale = 1;

    // Single-writer state. Production supplies one request wave here; the first successful
    // acknowledgement permanently hands admission back to the adaptive window controller.
    private long _coldStartBudgetBytes;
    private bool _awaitingInitialAcknowledgement;

    public BrokerUnackedByteBudget(
        double targetSeconds,
        long floorBytes,
        long initialCapBytes,
        double lingerSeconds = 0,
        bool enableDiagnostics = false,
        long initialRequestBytes = 0,
        long? coldStartBudgetBytes = null,
        int connectionCount = 1,
        int maxInFlightRequestsPerConnection = 0,
        long wireRequestBytes = 0)
    {
        long floor = Math.Max(1, floorBytes);
        _floorBytes = floor;
        long cap = Math.Max(floor, initialCapBytes);
        if (initialRequestBytes <= 0)
        {
            initialRequestBytes = Math.Clamp(64 * 1024, floor, cap);
        }

        // The latency governor shares the cold-start gate's arming condition (no explicit cap
        // override, acknowledgements exist to pace the slow start) plus a positive latency
        // target: with no target there is no delay budget for the descent bias to enforce.
        _controller = new BrokerWindowController(
            ComputeGovernedTargetSeconds(targetSeconds, lingerSeconds),
            floor,
            cap,
            initialRequestBytes,
            latencyGovernorEnabled: coldStartBudgetBytes is not null && targetSeconds > 0,
            connectionCount,
            maxInFlightRequestsPerConnection,
            wireRequestBytes);
        if (coldStartBudgetBytes is { } coldStartBudget)
        {
            _ = ArmColdStartWave(coldStartBudget);
            _awaitingInitialAcknowledgement = true;
        }

        Publish(GetPublishedBudget(_controller.WindowBytes), _controller.Generation);

        if (enableDiagnostics)
        {
            _admissionBlockMicrosLog2Histogram = new long[AdmissionBlockHistogramBucketCount];
            _probeDiagnosticsLock = new object();
            _probeEvents = new Queue<BrokerBudgetProbeEvent>();
        }
    }

    /// <summary>
    /// Converts the caller's end-to-end delivery-latency target into the queueing budget the
    /// window controller governs. Configured linger is the caller's chosen batching delay and
    /// is excluded from the governed delay sample, so it must also leave the target: a 10 ms
    /// target with 5 ms linger leaves 5 ms for controllable queueing. Otherwise the controller
    /// reports "on target" while callers observe target-plus-linger and no descent bias runs
    /// (weekly run 33948814595: three-broker windows parked at the eight-quantum floor with
    /// governed delay 7-11 ms against a 10 ms target while delivered p50 was 10-13.6 ms).
    /// The budget never drops below half the target, so a linger at or beyond the target
    /// still leaves the governor a positive delay budget instead of a zero or negative one.
    /// </summary>
    internal static double ComputeGovernedTargetSeconds(double targetSeconds, double lingerSeconds)
    {
        if (targetSeconds <= 0)
        {
            return targetSeconds;
        }

        double linger = Math.Max(0, lingerSeconds);
        return Math.Max(targetSeconds - linger, targetSeconds / 2);
    }

    internal long GovernedTargetDelayTicks => _controller.TargetDelayTicks;
    internal long WindowCapBytes => _controller.CapBytes;

    internal static long ComputeCap(int batchSize, int connectionCount)
    {
        return ComputeBudget(batchSize, connectionCount, CapBatchMultiplier);
    }

    internal static long ComputeColdStartBudget(int batchSize, int connectionCount)
    {
        return ComputeBudget(batchSize, connectionCount, batchMultiplier: 1);
    }

    internal long UnackedBytes => Volatile.Read(ref _unackedBytes.Value);
    internal long BudgetBytes => Volatile.Read(ref _budgetBytes);
    internal long CurrentGeneration => Volatile.Read(ref _generation);
    internal BrokerWindowPhase Phase => _controller.Phase;
    internal long AdmissionBlockEvents => Volatile.Read(ref _admissionBlockEvents);
    internal long MinimumRttMicros => Volatile.Read(ref _minimumRttMicros);
    internal long MaxRateBytesPerSecond => Volatile.Read(ref _maxRateBytesPerSecond);
    internal long CapacityProbeSuccessCount => Volatile.Read(ref _capacityProbeSuccessCount);
    internal long CapacityProbeFailureCount => Volatile.Read(ref _capacityProbeFailureCount);
    internal long AccountingUnderflowCount => Volatile.Read(ref _accountingUnderflowCount);
    internal long PipelineBatchCount => Volatile.Read(ref _pipelineBatchCount);
    internal long DeliveryLatencyEwmaMicros => Volatile.Read(ref _deliveryLatencyEwmaMicros);
    internal double LatencyBudgetScale => Volatile.Read(ref _latencyBudgetScale);

    /// <summary>
    /// Atomically reserves logical bytes. One reservation larger than the current window may
    /// exceed it alongside at most one window of existing traffic. Once admitted, its own
    /// charge keeps every later reservation blocked until enough bytes are acknowledged. This
    /// bounded overshoot prevents a valid large record from starving behind continuous traffic.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReserve(long bytes, out long generation)
    {
        if (bytes <= 0)
        {
            generation = CurrentGeneration;
            return true;
        }

        while (true)
        {
            long generationBefore = Volatile.Read(ref _generation);
            long used = Volatile.Read(ref _unackedBytes.Value);
            long limit = Volatile.Read(ref _budgetBytes);
            bool oversized = bytes > limit;
            if (oversized ? used > limit : used > limit - bytes)
            {
                generation = 0;
                return false;
            }

            if (bytes > long.MaxValue - used)
            {
                generation = 0;
                return false;
            }

            if (Interlocked.CompareExchange(ref _unackedBytes.Value, used + bytes, used) != used)
            {
                continue;
            }

            long generationAfter = Volatile.Read(ref _generation);
            generation = generationBefore == generationAfter ? generationAfter : 0;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOverBudget()
    {
        return Volatile.Read(ref _unackedBytes.Value) >= Volatile.Read(ref _budgetBytes);
    }

    /// <summary>
    /// Unconditional ownership transfer used only when a live batch is rerouted. New appends
    /// must use <see cref="TryReserve"/>; already-admitted data cannot be rejected mid-flight.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Charge(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _unackedBytes.Value, bytes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Release(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        long remaining = Interlocked.Add(ref _unackedBytes.Value, -bytes);
        if (remaining < 0)
        {
            Interlocked.Increment(ref _accountingUnderflowCount);
            remaining = ClampNegativeAccountingToZero(remaining);
        }

        if (_admissionBlockMicrosLog2Histogram is not null
            && remaining < Volatile.Read(ref _budgetBytes))
        {
            RecordAdmissionAvailable(Stopwatch.GetTimestamp());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ClampNegativeAccountingToZero(long observed)
    {
        while (observed < 0)
        {
            long prior = Interlocked.CompareExchange(ref _unackedBytes.Value, 0, observed);
            if (prior == observed)
            {
                return 0;
            }

            observed = prior;
        }

        return observed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordAdmissionBlock(long nowTicks = 0)
    {
        Interlocked.Increment(ref _admissionBlockEvents);
        if (_admissionBlockMicrosLog2Histogram is null)
        {
            return;
        }

        if (nowTicks == 0)
        {
            nowTicks = Stopwatch.GetTimestamp();
        }

        _ = Interlocked.CompareExchange(ref _admissionBlockedSinceTimestamp, nowTicks, 0);
    }

    /// <summary>
    /// Records the wait a blocked append actually paid before it was admitted. The per-epoch
    /// sum feeds the window controller's governed delay as a load-scaled average, so callers
    /// queueing outside the window are visible to the same target the in-window pipeline is
    /// held to. A sum, not a peak: one outlier block must not swamp the paired-experiment
    /// delay comparison the way a per-epoch maximum did (run 29552281754, A-B-A REGRESSION).
    /// Multi-writer; slow path only (a wait was already paid).
    /// </summary>
    public void RecordAdmissionWait(long waitTicks)
    {
        if (waitTicks > 0)
        {
            Interlocked.Add(ref _admissionWaitTicks, waitTicks);
        }
    }

    /// <summary>
    /// Claims the right to force one partial batch into the broker pipeline. A claim is only
    /// needed when all charged bytes are held by open batches; an existing pipeline batch can
    /// already acknowledge bytes and wake blocked appenders without fragmenting every partition.
    /// </summary>
    internal bool TryClaimAdmissionFlush(out long claim)
    {
        claim = 0;
        if (Volatile.Read(ref _pipelineBatchCount) != 0)
        {
            return false;
        }

        long requestedClaim = Interlocked.Increment(ref _nextAdmissionFlushClaim);
        if (requestedClaim == 0)
        {
            requestedClaim = Interlocked.Increment(ref _nextAdmissionFlushClaim);
        }

        if (Interlocked.CompareExchange(ref _admissionFlushClaim, requestedClaim, 0) != 0)
        {
            return false;
        }

        // Close the race with a batch entering the pipeline after the first count read.
        if (Volatile.Read(ref _pipelineBatchCount) == 0)
        {
            claim = requestedClaim;
            return true;
        }

        ReleaseAdmissionFlushClaim(requestedClaim);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsAdmissionFlushClaimActive(long claim)
    {
        return claim != 0
        && Volatile.Read(ref _admissionFlushClaim) == claim
        && Volatile.Read(ref _pipelineBatchCount) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReleaseAdmissionFlushClaim(long claim)
    {
        if (claim != 0)
        {
            _ = Interlocked.CompareExchange(ref _admissionFlushClaim, 0, claim);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RecordPipelineBatchEntered()
    {
        Interlocked.Increment(ref _pipelineBatchCount);
        // Pipeline progress supersedes a forced-flush claim. Its owner verifies the claim
        // before sealing and will keep the partial batch open when this cancellation wins.
        Interlocked.Exchange(ref _admissionFlushClaim, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RecordPipelineBatchExited()
    {
        long remaining = Interlocked.Decrement(ref _pipelineBatchCount);
        Debug.Assert(remaining >= 0, "Broker pipeline batch count went negative.");
    }

    public void ObserveWrittenUnackedBytes(long bytes)
    {
        InterlockedHelper.RatchetUp(ref _pendingOutstandingPeakBytes, bytes);
    }

    public void SetCap(long capBytes, long nowTicks)
    {
        SetCap(capBytes, coldStartBudgetBytes: null, nowTicks);
    }

    public void SetCap(
        long capBytes,
        long? coldStartBudgetBytes,
        long nowTicks,
        int connectionCount = 1)
    {
        _ = nowTicks;
        BrokerWindowDecision decision = _controller.SetCap(capBytes, connectionCount);
        if (_awaitingInitialAcknowledgement && coldStartBudgetBytes is { } coldStartBudget)
        {
            decision = ArmColdStartWave(coldStartBudget);
        }

        Publish(GetPublishedBudget(decision.WindowBytes), decision.Generation);
    }

    /// <summary>
    /// Raises the pre-ack window to carry one cold-start wave at the current routing width
    /// and clamps the pre-ack budget to it. The wave spans all connections while the
    /// slow-start entry is denominated in single-connection quanta, so without this the
    /// slow start's pessimistic floor would shrink the wave the cold gate intends to admit.
    /// </summary>
    private BrokerWindowDecision ArmColdStartWave(long coldStartBudget)
    {
        BrokerWindowDecision decision = _controller.NoteColdStartWave(coldStartBudget);
        _coldStartBudgetBytes = Math.Clamp(coldStartBudget, _floorBytes, decision.WindowBytes);
        return decision;
    }

    internal DeliverySnapshot SnapshotDelivery(
        long sendTimestamp,
        bool appLimited,
        long oldestBatchTimestamp = 0,
        long admissionGeneration = 0)
    {
        return new(
            sendTimestamp,
            appLimited,
            oldestBatchTimestamp,
            Volatile.Read(ref _unackedBytes.Value),
            admissionGeneration);
    }

    /// <summary>
    /// Records one fully successful request using logical bytes. Controller publication is
    /// batched by <see cref="CompleteAckedPass"/> to keep acknowledgement cost constant.
    /// </summary>
    public void OnAcked(long ackedBytes, DeliverySnapshot sendSnapshot, long nowTicks)
    {
        long rttTicks = nowTicks - sendSnapshot.SendTimestamp;
        if (ackedBytes <= 0 || rttTicks <= 0)
        {
            return;
        }

        long sealToSendTicks = sendSnapshot.OldestBatchTimestamp > 0
            && sendSnapshot.OldestBatchTimestamp < sendSnapshot.SendTimestamp
                ? sendSnapshot.SendTimestamp - sendSnapshot.OldestBatchTimestamp
                : 0;
        _controller.RecordAcknowledgement(
            ackedBytes,
            rttTicks,
            sealToSendTicks,
            sendSnapshot.AppLimited,
            sendSnapshot.AdmissionGeneration,
            nowTicks);
        EndColdStartGate();
        RecordRequestHistograms(ackedBytes, rttTicks);
    }

    /// <summary>
    /// Ends the cold-start phase when a response delivered at least one partition but not all
    /// of them. <see cref="OnAcked"/> only runs for fully successful responses, so without
    /// this a broker whose first responses carry one churning partition (for example
    /// NotLeaderOrFollower during startup elections) would stay clamped to a single request
    /// wave despite demonstrably draining data. Single-writer: owning send loop only.
    /// </summary>
    public void NotePartialDeliverySuccess()
    {
        EndColdStartGate();
    }

    private void EndColdStartGate()
    {
        if (!_awaitingInitialAcknowledgement)
        {
            return;
        }

        _awaitingInitialAcknowledgement = false;
        Publish(_controller.WindowBytes, _controller.Generation);
    }

    public void CompleteAckedPass(long nowTicks)
    {
        long outstandingPeak = Math.Max(
            Interlocked.Exchange(ref _pendingOutstandingPeakBytes, 0),
            Volatile.Read(ref _unackedBytes.Value));
        BrokerWindowDecision decision = _controller.CompleteInterval(
            AdmissionBlockEvents,
            outstandingPeak,
            nowTicks,
            Interlocked.Exchange(ref _admissionWaitTicks, 0));
        PublishDecision(decision, nowTicks);
        if (!IsOverBudget())
        {
            RecordAdmissionAvailable(nowTicks);
        }
    }

    internal long[] CopyRequestSizeHistogram()
    {
        return CopyHistogram(_requestSizeLog2Histogram);
    }
    internal long[] CopyRequestRttMicrosHistogram()
    {
        return CopyHistogram(_requestRttMicrosLog2Histogram);
    }

    internal long[] CopyAdmissionBlockMicrosHistogram()
    {
        return _admissionBlockMicrosLog2Histogram is { } histogram
            ? CopyHistogram(histogram)
            : [];
    }

    internal BrokerBudgetProbeEvent[] CopyProbeEvents()
    {
        if (_probeEvents is null)
        {
            return [];
        }

        lock (_probeDiagnosticsLock!)
        {
            return [.. _probeEvents];
        }
    }

    internal void ResetDiagnostics(long nowTicks = 0)
    {
        ClearHistogram(_requestSizeLog2Histogram);
        ClearHistogram(_requestRttMicrosLog2Histogram);
        if (_admissionBlockMicrosLog2Histogram is { } histogram)
        {
            ClearHistogram(histogram);
        }

        if (_probeEvents is not null)
        {
            lock (_probeDiagnosticsLock!)
            {
                _probeEvents.Clear();
            }
        }

        if (nowTicks == 0)
        {
            nowTicks = Stopwatch.GetTimestamp();
        }

        if (IsOverBudget())
        {
            Volatile.Write(ref _admissionBlockedSinceTimestamp, nowTicks);
        }
        else
        {
            Volatile.Write(ref _admissionBlockedSinceTimestamp, 0);
        }
    }

    internal long GetCurrentAdmissionBlockDurationMicros(long nowTicks)
    {
        long startedAt = Volatile.Read(ref _admissionBlockedSinceTimestamp);
        return startedAt == 0 || nowTicks <= startedAt
            ? 0
            : (long)((nowTicks - startedAt) * 1_000_000.0 / Stopwatch.Frequency);
    }

    private void PublishDecision(BrokerWindowDecision decision, long nowTicks)
    {
        Publish(GetPublishedBudget(decision.WindowBytes), decision.Generation);
        Volatile.Write(
            ref _minimumRttMicros,
            _controller.MinimumRttTicks * 1_000_000 / Stopwatch.Frequency);
        Volatile.Write(ref _maxRateBytesPerSecond, _controller.MaximumGoodputBytesPerSecond);
        Volatile.Write(
            ref _deliveryLatencyEwmaMicros,
            _controller.GovernedDelayEwmaTicks * 1_000_000 / Stopwatch.Frequency);
        Volatile.Write(ref _latencyBudgetScale, _controller.WindowScale);
        Volatile.Write(ref _capacityProbeSuccessCount, _controller.CapacityProbeSuccessCount);
        Volatile.Write(ref _capacityProbeFailureCount, _controller.CapacityProbeFailureCount);

        if (decision.ProbeType is { } probeType && decision.ProbeOutcome is { } outcome)
        {
            RecordProbeEvent(probeType, outcome, nowTicks);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Publish(long budgetBytes, long generation)
    {
        Volatile.Write(ref _budgetBytes, budgetBytes);
        Volatile.Write(ref _generation, generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetPublishedBudget(long controllerWindowBytes)
    {
        return _awaitingInitialAcknowledgement
            ? Math.Min(_coldStartBudgetBytes, controllerWindowBytes)
            : controllerWindowBytes;
    }

    private static long ComputeBudget(
        int batchSize,
        int connectionCount,
        int batchMultiplier)
    {
        long requestWaveBytes = (long)Math.Max(1, batchSize) * Math.Max(1, connectionCount);
        return requestWaveBytes > long.MaxValue / batchMultiplier
            ? long.MaxValue
            : requestWaveBytes * batchMultiplier;
    }

    private void RecordProbeEvent(
        BrokerBudgetProbeType probeType,
        BrokerBudgetProbeOutcome outcome,
        long nowTicks)
    {
        if (_probeEvents is null)
        {
            return;
        }

        long durationMilliseconds = 0;
        if (outcome == BrokerBudgetProbeOutcome.Started)
        {
            _probeStartedTimestamp = nowTicks;
        }
        else if (_probeStartedTimestamp > 0 && nowTicks > _probeStartedTimestamp)
        {
            durationMilliseconds = (long)((nowTicks - _probeStartedTimestamp)
                * 1_000.0 / Stopwatch.Frequency);
            _probeStartedTimestamp = 0;
        }

        var probeEvent = new BrokerBudgetProbeEvent(
            probeType,
            outcome,
            DateTimeOffset.UtcNow,
            durationMilliseconds,
            BudgetBytes,
            UnackedBytes);
        lock (_probeDiagnosticsLock!)
        {
            if (_probeEvents.Count >= MaxProbeDiagnosticEvents)
            {
                _ = _probeEvents.Dequeue();
            }

            _probeEvents.Enqueue(probeEvent);
        }
    }

    private void RecordAdmissionAvailable(long nowTicks)
    {
        long[]? histogram = _admissionBlockMicrosLog2Histogram;
        if (histogram is null)
        {
            return;
        }

        long startedAt = Interlocked.Exchange(ref _admissionBlockedSinceTimestamp, 0);
        if (startedAt == 0 || nowTicks <= startedAt)
        {
            return;
        }

        ulong durationMicros = (ulong)Math.Max(
            1,
            (long)((nowTicks - startedAt) * 1_000_000.0 / Stopwatch.Frequency));
        int bucket = Math.Min(
            BitOperations.Log2(durationMicros),
            AdmissionBlockHistogramBucketCount - 1);
        Interlocked.Increment(ref histogram[bucket]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordRequestHistograms(long ackedBytes, long rttTicks)
    {
        int sizeBucket = Math.Clamp(
            BitOperations.Log2((ulong)ackedBytes | 1) - RequestSizeHistogramShift,
            0,
            HistogramBucketCount - 1);
        _requestSizeLog2Histogram[sizeBucket]++;

        ulong rttMicros = (ulong)Math.Max(
            1,
            rttTicks * 1_000_000.0 / Stopwatch.Frequency);
        int rttBucket = Math.Min(
            BitOperations.Log2(rttMicros),
            HistogramBucketCount - 1);
        _requestRttMicrosLog2Histogram[rttBucket]++;
    }

    private static long[] CopyHistogram(long[] source)
    {
        long[] copy = new long[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            copy[i] = Volatile.Read(ref source[i]);
        }

        return copy;
    }

    private static void ClearHistogram(long[] histogram)
    {
        for (int i = 0; i < histogram.Length; i++)
        {
            Interlocked.Exchange(ref histogram[i], 0);
        }
    }
}
