using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Dekaf.Producer;

/// <summary>
/// Poolable linked list node tracking a single in-flight batch for a partition.
/// Supports lazy TCS creation for coordinated retry on OutOfOrderSequenceNumber.
/// </summary>
internal sealed class InflightEntry
{
    public TopicPartition TopicPartition
    {
        get; private set;
    }
    public int BaseSequence
    {
        get; internal set;
    }
    public int RecordCount
    {
        get; private set;
    }

    /// <summary>
    /// Per-partition state, stored at registration to avoid dictionary lookup races with pruning.
    /// </summary>
    internal PartitionState? State
    {
        get; set;
    }

    internal InflightEntry? Previous
    {
        get; set;
    }
    internal InflightEntry? Next
    {
        get; set;
    }

    // Guard against double-return to pool when FailAll and Complete race.
    // Protected by the per-partition SpinLock — both Complete and FailAll acquire
    // the same lock before checking/clearing this flag, so plain bool is sufficient.
    internal bool InList;

    /// <summary>
    /// Set under the partition lock when the partition restarted its sequences under a new
    /// producer state while this entry, a batch of an earlier state, was still in flight (see
    /// <see cref="PartitionState.RestartFenced"/>). Cleared when the entry returns to the pool.
    /// </summary>
    internal bool PrecedesRestart;

    /// <summary>
    /// Set once this entry's batch failed with a retriable error (or lost its response) and is
    /// resent with its sequence unchanged: a split child, or a retry that kept its stamp. A
    /// successor answered with <c>OutOfOrderSequenceNumber</c> meanwhile is only behind the gap
    /// this batch may have left (<see cref="PartitionInflightTracker.HasResentBefore"/>). Written
    /// by the send loop that owns the batch and read under the partition lock; cleared on pool
    /// return.
    /// </summary>
    internal bool Resent;

    /// <summary>
    /// Checks and clears the InList flag under the partition lock.
    /// Returns true if this call performed the removal (was in list), false if already removed.
    /// Must be called while holding the partition SpinLock.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryRemoveFromList()
    {
        if (!InList)
        {
            return false;
        }

        InList = false;
        return true;
    }

    private TaskCompletionSource? _completionSignal;

    /// <summary>
    /// Initializes the entry for use. Called after renting from pool.
    /// </summary>
    public void Initialize(TopicPartition topicPartition, int baseSequence, int recordCount)
    {
        TopicPartition = topicPartition;
        BaseSequence = baseSequence;
        RecordCount = recordCount;
    }

    /// <summary>
    /// Gets or lazily creates the completion signal TCS.
    /// Only called on OutOfOrderSequenceNumber (failure path), so zero allocation in happy path.
    /// </summary>
    internal TaskCompletionSource GetOrCreateCompletionSignal()
    {
        return _completionSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Signals that this entry's batch has completed (success or failure).
    /// Wakes up any successor waiting via WaitForPredecessorAsync.
    /// </summary>
    internal void SignalComplete()
    {
        _completionSignal?.TrySetResult();
    }

    /// <summary>
    /// Signals that this entry's batch has failed with an exception.
    /// Wakes up any successor waiting via WaitForPredecessorAsync.
    /// </summary>
    internal void SignalFailed(Exception exception)
    {
        if (_completionSignal is not null)
        {
            _completionSignal.TrySetException(exception);
        }
    }

    /// <summary>
    /// Resets the entry for pool return. Clears all state.
    /// </summary>
    public void Reset()
    {
        TopicPartition = default;
        BaseSequence = 0;
        RecordCount = 0;
        State = null;
        Previous = null;
        Next = null;
        InList = false;
        PrecedesRestart = false;
        Resent = false;
        _completionSignal = null;
    }
}

/// <summary>
/// Per-partition state for the inflight tracker.
/// Uses a doubly-linked list of InflightEntry nodes with a SpinLock for synchronization.
/// SpinLock eliminates Monitor overhead (no kernel transition, no object header manipulation)
/// which is ideal for the very short critical sections here (~5-10 instructions of pointer manipulation).
/// </summary>
internal sealed class PartitionState
{
    // SpinLock instead of Monitor: avoids kernel transition and object allocation for the lock.
    // Critical sections are ~5-10 instructions (pointer manipulation only), so spinning is
    // significantly cheaper than blocking. trackThreadOwnership=false avoids Thread.CurrentThread
    // overhead on every Enter/Exit.
    // Do not copy this field — SpinLock is a mutable struct. Always access via the PartitionState reference.
    internal SpinLock Lock = new(enableThreadOwnerTracking: false);
    public InflightEntry? Head;
    public InflightEntry? Tail;
    public int Count;

    /// <summary>
    /// Stopwatch ticks when this partition last became idle (Count dropped to 0).
    /// Set via Volatile.Write in Complete/FailAll; read by the pruning timer.
    /// Zero means the partition is active (has in-flight entries).
    /// </summary>
    public long LastIdleTicks;

    /// <summary>
    /// Set under <see cref="Lock"/> once the pruner has removed this state from the tracker's
    /// dictionary. A registration that resolved the state before the removal sees it under the
    /// same lock and retries against a fresh state, so no in-flight entry ever lives on a state
    /// that dictionary lookups (FailAll, GetInflightCount, the sequence-restart queries) cannot see.
    /// </summary>
    public bool Removed;

    /// <summary>
    /// Set under <see cref="Lock"/> when the partition restarted its sequences at 0 under a new
    /// producer state ahead of batches of an earlier state that were still in flight (a rejected
    /// head restarts it ahead of its unanswered successors); those entries are marked
    /// <see cref="InflightEntry.PrecedesRestart"/>. The successors are re-stamped behind the
    /// restart, so until they have been, no batch may claim a sequence ahead of them (#3385).
    /// Lifted lazily, by the next check that finds no marked entry left. False outside that
    /// recovery window, so the claim path pays one field read.
    /// </summary>
    public bool RestartFenced;
}

/// <summary>
/// Supplies the base sequence of a batch being registered, called under the partition's lock
/// before the entry is linked (see <see cref="PartitionInflightTracker.TryRegister{TClaim}"/>).
/// </summary>
internal interface IInflightSequenceClaim
{
    /// <summary>
    /// Supplies the base sequence for the entry being registered, or returns false to refuse the
    /// registration (nothing is claimed and the entry is not linked). <paramref name="partition"/>'s
    /// lock is held; its list holds every other in-flight entry of the partition.
    /// </summary>
    bool TryClaim(PartitionState partition, out int baseSequence);
}

/// <summary>A base sequence the caller assigned before registering.</summary>
internal readonly struct FixedSequence(int baseSequence) : IInflightSequenceClaim
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryClaim(PartitionState partition, out int sequence)
    {
        sequence = baseSequence;
        return true;
    }
}

/// <summary>
/// Reservoir-backed pool for InflightEntry objects.
/// Uses manual Rent/Return because entries remain owned across asynchronous send completion.
/// Default size 1024: with MaxInFlightRequestsPerConnection=5 and coalesced batches
/// containing 10-50 partitions each, the steady-state in-flight count can reach
/// 5 * 50 = 250 entries per connection. Multiple BrokerSenders multiply this further.
/// The previous size of 128 caused frequent pool misses under high-throughput idempotent
/// workloads, creating mid-lived InflightEntry objects that survived Gen0 and got
/// promoted to Gen2 before dying — contributing to pathological Gen2 GC pressure.
/// </summary>
internal sealed class InflightEntryPool
{
    private readonly Reservoir.ObjectPool<InflightEntry, InflightEntryPolicy> _pool;
    private long _misses;

    public InflightEntryPool(int maxPoolSize = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPoolSize);
        MaxPoolSize = maxPoolSize;
        _pool = new Reservoir.ObjectPool<InflightEntry, InflightEntryPolicy>(
            new InflightEntryPolicy(this),
            maxPoolSize);
    }

    public int MaxPoolSize
    {
        get;
    }

    public long Misses => Volatile.Read(ref _misses);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InflightEntry Rent()
    {
        return _pool.Rent();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(InflightEntry item)
    {
        _pool.Return(item);
    }

    public void PreWarm(int count)
    {
        count = Math.Min(count, MaxPoolSize);
        for (int i = 0; i < count; i++)
        {
            _pool.Return(new InflightEntry());
        }
    }

    private readonly struct InflightEntryPolicy(InflightEntryPool owner)
        : Reservoir.IPooledObjectPolicy<InflightEntry>, Reservoir.INonThrowingResetPolicy
    {
        public void Destroy(InflightEntry item)
        {
        }

        public InflightEntry Create()
        {
            Interlocked.Increment(ref owner._misses);
            return new InflightEntry();
        }

        public bool TryReset(InflightEntry item)
        {
            item.Reset();
            return true;
        }
    }
}

/// <summary>
/// Tracks in-flight batches per partition using a doubly-linked list.
/// Enables coordinated retry: when a batch gets OutOfOrderSequenceNumber,
/// it waits for its predecessor to complete rather than blind backoff.
///
/// Happy path cost: 1 pool rent + SpinLock enter/exit + 2 pointer writes + pool return = ~50ns.
/// Zero heap allocation in steady state (InflightEntry pooled, TCS lazy).
/// SpinLock replaces Monitor lock to eliminate 5.2% CPU overhead from Monitor.Wait contention.
///
/// Idle partition states are pruned by a background timer (5-minute TTL) to prevent
/// unbounded dictionary growth in producers with dynamic topic routing.
/// </summary>
internal sealed class PartitionInflightTracker : IDisposable
{
    private static readonly long s_pruneTtlTicks = Stopwatch.Frequency * 300; // 5 minutes
    private static readonly TimeSpan s_pruneInterval = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<TopicPartition, PartitionState> _partitions = new();
    private readonly InflightEntryPool _pool;
    private readonly Timer? _pruneTimer;

    /// <summary>
    /// Wake-ups of send loops holding a sequence restart for another loop's batch
    /// (<see cref="AddCompletionWaiter"/>). Empty outside that recovery window, so
    /// <see cref="Complete"/> and <see cref="FailAll"/> pay one reference read and a length check.
    /// Replaced copy-on-write, never mutated in place.
    /// </summary>
    private Action[] _completionWaiters = [];

    public PartitionInflightTracker(InflightEntryPool? pool = null, bool enablePruning = true)
    {
        _pool = pool ?? new InflightEntryPool();
        if (enablePruning)
        {
            _pruneTimer = new Timer(
                static state => ((PartitionInflightTracker)state!).PruneStalePartitions(),
                this,
                s_pruneInterval,
                s_pruneInterval);
        }
    }

    /// <summary>
    /// Registers a batch as in-flight. Rents an entry from the pool and appends to partition's tail.
    /// Called from the single-threaded drain loop, so registration order matches sequence order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InflightEntry Register(TopicPartition topicPartition, int baseSequence, int recordCount)
    {
        var claim = new FixedSequence(baseSequence);
        return TryRegister(topicPartition, recordCount, ref claim)!;
    }

    /// <summary>
    /// Registers a batch whose base sequence <paramref name="claim"/> takes under the partition's
    /// lock, so the sequence is claimed and the entry becomes visible to every other send loop in
    /// one step: a loop deciding under the same lock whether the partition may restart its
    /// sequences sees every sequence already handed out that the broker could still receive
    /// (#3385). Returns null, with nothing claimed or registered, when the claim refuses. Same
    /// cost as <see cref="Register(TopicPartition, int, int)"/>; the claim is a struct, so the
    /// call is specialized and nothing is boxed.
    /// </summary>
    public InflightEntry? TryRegister<TClaim>(TopicPartition topicPartition, int recordCount, ref TClaim claim)
        where TClaim : struct, IInflightSequenceClaim
    {
        InflightEntry entry = _pool.Rent();
        entry.Initialize(topicPartition, -1, recordCount);

        // A state the pruner removed between GetOrAdd and the lock is refused before anything is
        // claimed; the retry resolves (or creates) the state now in the dictionary. Pruning only
        // removes states idle for the full TTL, so the loop body runs a second time only in that race.
        bool claimed;
        while (!TryAppend(_partitions.GetOrAdd(topicPartition, static _ => new PartitionState()), entry, ref claim, out claimed))
        {
        }

        if (claimed)
        {
            return entry;
        }

        // Refused: a sequence restart that must wait. Recovery only, never steady state.
        _pool.Return(entry);
        return null;
    }

    /// <summary>
    /// Appends <paramref name="entry"/> to <paramref name="state"/>'s list unless the pruner has
    /// already removed the state from the dictionary. Internal for deterministic race tests.
    /// </summary>
    internal static bool TryAppend(PartitionState state, InflightEntry entry)
    {
        var claim = new FixedSequence(entry.BaseSequence);
        return TryAppend(state, entry, ref claim, out _);
    }

    /// <summary>
    /// False when the pruner removed <paramref name="state"/> (the caller retries on the
    /// dictionary's current state); otherwise true, with <paramref name="claimed"/> reporting
    /// whether the claim supplied a sequence and the entry was linked.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryAppend<TClaim>(PartitionState state, InflightEntry entry, ref TClaim claim, out bool claimed)
        where TClaim : struct, IInflightSequenceClaim
    {
        claimed = false;
        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);

            if (state.Removed)
            {
                return false;
            }

            if (!claim.TryClaim(state, out int baseSequence))
            {
                return true;
            }

            claimed = true;
            entry.BaseSequence = baseSequence;
            entry.State = state;
            entry.InList = true;

            // Clear idle timestamp — partition is now active
            Volatile.Write(ref state.LastIdleTicks, 0);

            if (state.Tail is null)
            {
                // Empty list
                state.Head = entry;
                state.Tail = entry;
            }
            else
            {
                // Append to tail
                entry.Previous = state.Tail;
                state.Tail.Next = entry;
                state.Tail = entry;
            }

            state.Count++;
            return true;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// Marks a batch as complete. Removes from linked list, signals TCS if exists, returns to pool.
    /// Uses the stored PartitionState reference to avoid dictionary lookup races with pruning.
    /// </summary>
    public void Complete(InflightEntry entry)
    {
        PartitionState? state = entry.State;
        if (state is null)
        {
            return;
        }

        bool becameIdle = false;
        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);

            // Guard against double-return when FailAll and Complete race.
            // Both Complete and FailAll acquire the same SpinLock, so TryRemoveFromList
            // is already serialised: exactly one caller will see InList == true.
            if (!entry.TryRemoveFromList())
            {
                return;
            }

            // Unlink from doubly-linked list
            if (entry.Previous is not null)
            {
                entry.Previous.Next = entry.Next;
            }
            else
            {
                // Entry is head
                state.Head = entry.Next;
            }

            if (entry.Next is not null)
            {
                entry.Next.Previous = entry.Previous;
            }
            else
            {
                // Entry is tail
                state.Tail = entry.Previous;
            }

            state.Count--;
            becameIdle = state.Count == 0;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }

        // Written outside the lock (unlike Register's write inside the lock) because
        // becameIdle was already determined atomically with Count-- under the SpinLock.
        if (becameIdle)
        {
            Volatile.Write(ref state.LastIdleTicks, Stopwatch.GetTimestamp());
        }

        // Signal completion outside lock to avoid holding lock during continuations
        entry.SignalComplete();

        _pool.Return(entry);
        WakeCompletionWaiters();
    }

    /// <summary>
    /// Asks <see cref="Complete"/> and <see cref="FailAll"/> to invoke <paramref name="wake"/>
    /// whenever an entry leaves the tracker. A send loop holds a partition's sequence restart
    /// while an older batch of the partition is in flight, and that batch may belong to another
    /// send loop (#3385), whose response does not reach the holding loop's own wake-ups. The
    /// holder registers before it checks the tracker, so an entry answered after the check
    /// still wakes it. Idempotent; recovery only, so the copy-on-write allocation is per hold.
    /// </summary>
    internal void AddCompletionWaiter(Action wake)
    {
        while (true)
        {
            Action[] current = Volatile.Read(ref _completionWaiters);
            if (IndexOfWaiter(current, wake) >= 0)
            {
                return;
            }

            var updated = new Action[current.Length + 1];
            current.CopyTo(updated, 0);
            updated[^1] = wake;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _completionWaiters, updated, current), current))
            {
                return;
            }
        }
    }

    /// <summary>Stops invoking <paramref name="wake"/>; see <see cref="AddCompletionWaiter"/>.</summary>
    internal void RemoveCompletionWaiter(Action wake)
    {
        while (true)
        {
            Action[] current = Volatile.Read(ref _completionWaiters);
            int index = IndexOfWaiter(current, wake);
            if (index < 0)
            {
                return;
            }

            Action[] updated;
            if (current.Length == 1)
            {
                updated = [];
            }
            else
            {
                updated = new Action[current.Length - 1];
                Array.Copy(current, 0, updated, 0, index);
                Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _completionWaiters, updated, current), current))
            {
                return;
            }
        }
    }

    private static int IndexOfWaiter(Action[] waiters, Action wake)
    {
        for (int i = 0; i < waiters.Length; i++)
        {
            if (ReferenceEquals(waiters[i], wake))
            {
                return i;
            }
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WakeCompletionWaiters()
    {
        Action[] waiters = Volatile.Read(ref _completionWaiters);
        if (waiters.Length != 0)
        {
            WakeCompletionWaitersSlow(waiters);
        }
    }

    private static void WakeCompletionWaitersSlow(Action[] waiters)
    {
        foreach (Action wake in waiters)
        {
            wake();
        }
    }

    /// <summary>
    /// Waits for the predecessor batch to complete. If no predecessor exists, completes immediately.
    /// Only called on OutOfOrderSequenceNumber (failure path), so lazy TCS allocation is acceptable.
    /// Uses the stored PartitionState reference to avoid dictionary lookup races with pruning.
    /// </summary>
#pragma warning disable CA1822 // Instance method for API consistency — operates on tracker's entries
    public async ValueTask WaitForPredecessorAsync(InflightEntry entry, CancellationToken cancellationToken)
#pragma warning restore CA1822
    {
        Task? predecessorTask = null;

        PartitionState? state = entry.State;
        if (state is null)
        {
            return;
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);

            // If the entry was removed by FailAll (e.g. epoch bump cleared
            // all entries), return immediately. Without this check, entry.Previous
            // could reference a pooled/reset entry whose TCS would never be signaled.
            if (!entry.InList)
            {
                return;
            }

            InflightEntry? predecessor = entry.Previous;
            if (predecessor is null)
            {
                // No predecessor — nothing to wait for
                return;
            }

            // Lazy TCS creation on predecessor (failure path only)
            predecessorTask = predecessor.GetOrCreateCompletionSignal().Task;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }

        // Await outside lock with ConfigureAwait(false)
        await predecessorTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fails all in-flight entries for a partition. Signals all with exception, clears list, returns to pool.
    /// Used during fatal errors or producer shutdown.
    /// Uses dictionary lookup (not entry.State) because it targets a whole partition by key,
    /// not an individual entry. Safe against pruning: the pruner only removes partitions
    /// with Count == 0, and FailAll only acts on partitions that have in-flight entries.
    /// </summary>
    public void FailAll(TopicPartition topicPartition, Exception exception)
    {
        if (!_partitions.TryGetValue(topicPartition, out PartitionState? state))
        {
            return;
        }

        List<InflightEntry> entries;

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);

            if (state.Head is null)
            {
                return;
            }

            // Collect all entries under lock, then process outside
            entries = new List<InflightEntry>(state.Count);
            InflightEntry? current = state.Head;
            while (current is not null)
            {
                current.TryRemoveFromList();
                entries.Add(current);
                current = current.Next;
            }

            // Clear list
            state.Head = null;
            state.Tail = null;
            state.Count = 0;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }

        Volatile.Write(ref state.LastIdleTicks, Stopwatch.GetTimestamp());

        // Signal and return outside lock
        foreach (InflightEntry entry in entries)
        {
            entry.SignalFailed(exception);
            _pool.Return(entry);
        }

        WakeCompletionWaiters();
    }

    /// <summary>
    /// Returns true if the entry is head-of-line (no predecessor) for its partition.
    /// Uses the stored PartitionState reference to avoid dictionary lookup races with pruning.
    /// Used by epoch bump recovery to determine if a batch can trigger the bump.
    /// </summary>
#pragma warning disable CA1822 // Instance method for API consistency — operates on tracker's entries
    public bool IsHeadOfLine(InflightEntry entry)
#pragma warning restore CA1822
    {
        PartitionState? state = entry.State;
        if (state is null)
        {
            return true; // Not tracked — treat as head-of-line
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);
            return entry.Previous is null;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// True when the partition has an in-flight batch whose base sequence comes before
    /// <paramref name="baseSequence"/>, or any in-flight batch at all when
    /// <paramref name="baseSequence"/> is negative (a batch that was never sent). The tracker is
    /// shared by every send loop, so this sees batches another loop sent, or has rerouted after a
    /// leader move. Walks the partition's list under its lock: sequence-restart recovery only.
    /// </summary>
    public bool HasInflightBefore(TopicPartition topicPartition, int baseSequence)
    {
        if (!_partitions.TryGetValue(topicPartition, out PartitionState? state))
        {
            return false;
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);
            return HasInflightBeforeLocked(state, baseSequence);
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// True when the partition has an in-flight batch marked <see cref="InflightEntry.Resent"/>
    /// whose base sequence comes before <paramref name="baseSequence"/>: a batch the broker
    /// rejected without appending it, now resent with its sequence unchanged. Walks the
    /// partition's list under its lock: <c>OutOfOrderSequenceNumber</c> handling only.
    /// Entries carry no producer ID or epoch, unlike the carry-over check in
    /// <c>BrokerSender.HasRejectedPredecessor</c>. None is needed: a re-stamp registers the new
    /// entry and completes the old one, and a batch whose re-stamp claim is refused keeps its
    /// old entry only while the restart fence stops every later batch of the partition from
    /// claiming a sequence, so no batch under the new stamp is in flight to be judged against it.
    /// </summary>
    public bool HasResentBefore(TopicPartition topicPartition, int baseSequence)
    {
        if (!_partitions.TryGetValue(topicPartition, out PartitionState? state))
        {
            return false;
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);
            for (InflightEntry? entry = state.Head; entry is not null; entry = entry.Next)
            {
                if (Volatile.Read(ref entry.Resent)
                    && !RecordAccumulator.IsSequenceAtOrAfter(entry.BaseSequence, baseSequence))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// <see cref="HasInflightBefore"/> for a caller that already holds <paramref name="state"/>'s
    /// lock (an <see cref="IInflightSequenceClaim"/>).
    /// </summary>
    internal static bool HasInflightBeforeLocked(PartitionState state, int baseSequence)
    {
        for (InflightEntry? entry = state.Head; entry is not null; entry = entry.Next)
        {
            if (baseSequence < 0 || !RecordAccumulator.IsSequenceAtOrAfter(entry.BaseSequence, baseSequence))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Marks every entry in <paramref name="state"/>'s list as a batch that precedes the
    /// partition's sequence restart, and fences the partition until they are resolved (see
    /// <see cref="PartitionState.RestartFenced"/>). Called under the lock by the claim that
    /// restarts the partition, before its own entry is linked. Recovery only.
    /// </summary>
    internal static void FenceRestartLocked(PartitionState state)
    {
        if (state.Head is null)
        {
            return;
        }

        for (InflightEntry? entry = state.Head; entry is not null; entry = entry.Next)
        {
            entry.PrecedesRestart = true;
        }

        Volatile.Write(ref state.RestartFenced, true);
    }

    /// <summary>
    /// True when a batch that preceded the partition's sequence restart is still in flight ahead
    /// of a batch about to claim a sequence: any such batch for one never sent (negative
    /// <paramref name="baseSequence"/>), or one with an earlier sequence of the same earlier state
    /// for a successor being re-stamped, so successors are re-stamped in their original order.
    /// Lifts the fence once no marked entry is left. The caller holds <paramref name="state"/>'s
    /// lock. Recovery only.
    /// </summary>
    internal static bool IsRestartFencedLocked(PartitionState state, int baseSequence)
    {
        bool anyMarked = false;
        for (InflightEntry? entry = state.Head; entry is not null; entry = entry.Next)
        {
            if (!entry.PrecedesRestart)
            {
                continue;
            }

            if (baseSequence < 0 || !RecordAccumulator.IsSequenceAtOrAfter(entry.BaseSequence, baseSequence))
            {
                return true;
            }

            anyMarked = true;
        }

        if (!anyMarked)
        {
            Volatile.Write(ref state.RestartFenced, false);
        }

        return false;
    }

    /// <summary>
    /// <see cref="IsRestartFencedLocked"/> for a partition by key, taking its lock only while the
    /// fence is up.
    /// </summary>
    public bool IsRestartFencedBefore(TopicPartition topicPartition, int baseSequence)
    {
        return _partitions.TryGetValue(topicPartition, out PartitionState? state) && IsRestartFenced(state, baseSequence);
    }

    private static bool IsRestartFenced(PartitionState state, int baseSequence)
    {
        if (!Volatile.Read(ref state.RestartFenced))
        {
            return false;
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);
            return IsRestartFencedLocked(state, baseSequence);
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// True when any partition with an in-flight batch satisfies <paramref name="predicate"/> or
    /// is fenced behind batches that preceded its sequence restart
    /// (<see cref="PartitionState.RestartFenced"/>). Enumerates every tracked partition:
    /// sequence-restart recovery only, never steady state.
    /// </summary>
    public bool AnyInflightPartition<TArg>(Func<TopicPartition, TArg, bool> predicate, TArg arg)
    {
        foreach (KeyValuePair<TopicPartition, PartitionState> kvp in _partitions)
        {
            // Count is written under the partition lock; the lock release publishes it.
            PartitionState state = kvp.Value;
            if (Volatile.Read(ref state.Count) > 0
                && (IsRestartFenced(state, baseSequence: -1) || predicate(kvp.Key, arg)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the number of in-flight batches for a partition. Diagnostic/testing only.
    /// </summary>
    public int GetInflightCount(TopicPartition topicPartition)
    {
        if (!_partitions.TryGetValue(topicPartition, out PartitionState? state))
        {
            return 0;
        }

        bool lockTaken = false;
        try
        {
            state.Lock.Enter(ref lockTaken);
            return state.Count;
        }
        finally
        {
            if (lockTaken)
            {
                state.Lock.Exit();
            }
        }
    }

    /// <summary>
    /// Gets the number of tracked partitions in the dictionary. Diagnostic/testing only.
    /// </summary>
    public int GetTrackedPartitionCount()
    {
        return _partitions.Count;
    }

    /// <summary>
    /// Prunes partition states that have been idle for longer than the TTL.
    /// Called by the background timer every 5 minutes.
    /// </summary>
    private void PruneStalePartitions()
    {
        try
        {
            PruneWithCutoff(Stopwatch.GetTimestamp() - s_pruneTtlTicks);
        }
        catch (Exception)
        {
            // Swallow to keep the timer alive; an unhandled exception from a Timer
            // callback crashes the process and permanently stops pruning.
        }
    }

    /// <summary>
    /// Prunes partition states idle before <paramref name="cutoffTicks"/>.
    /// Exposed for deterministic testing — production code uses <see cref="PruneStalePartitions"/>.
    /// </summary>
    internal void PruneWithCutoff(long cutoffTicks)
    {
        foreach (KeyValuePair<TopicPartition, PartitionState> kvp in _partitions)
        {
            PartitionState state = kvp.Value;
            long lastIdle = Volatile.Read(ref state.LastIdleTicks);

            // Skip active partitions (LastIdleTicks == 0 means in-flight entries exist)
            // or partitions that became idle after the cutoff.
            if (lastIdle == 0 || lastIdle > cutoffTicks)
            {
                continue;
            }

            // Double-check under lock: a concurrent Register may have reactivated this partition.
            // TryRemove and the Removed flag are set inside the lock, so a Register whose
            // GetOrAdd resolved this state before the removal sees Removed under the same lock
            // and retries against the dictionary's current state: an active entry never lives
            // on a state that dictionary lookups (FailAll, GetInflightCount, HasInflightBefore,
            // AnyInflightPartition) cannot see.
            bool lockTaken = false;
            try
            {
                state.Lock.Enter(ref lockTaken);

                if (state.Count != 0)
                {
                    continue;
                }

                // Re-read inside the lock in case Register cleared it concurrently
                lastIdle = Volatile.Read(ref state.LastIdleTicks);
                if (lastIdle == 0 || lastIdle > cutoffTicks)
                {
                    continue;
                }

                if (_partitions.TryRemove(kvp))
                {
                    state.Removed = true;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    state.Lock.Exit();
                }
            }
        }
    }

    public void Dispose()
    {
        _pruneTimer?.Dispose();
    }
}
