using System.Diagnostics;

namespace Dekaf.Consumer;

/// <summary>
/// What the fetch path records about one assigned partition for the per-partition gauges. One
/// instance per assignment of the partition: a fetch that outlives it releases its records
/// from the instance it was counted in, never from the next owner's.
/// </summary>
/// <remarks>
/// Written once per partition response, fetched partition batch and commit, never per record.
/// Read when metrics are collected.
/// </remarks>
internal sealed class PartitionFetchState
{
    private const long NoVisibleEndOffset = long.MinValue;
    private const long NoCommittedOffset = -1;

    private long _visibleEndOffset = NoVisibleEndOffset;
    private long _lastProgressTimestamp = Stopwatch.GetTimestamp();
    private long _committedOffset = NoCommittedOffset;
    private long _bufferedRecords;
    private long _bufferedBytes;
    private int _lastFetchFailed;
    private int _consecutiveLeaderErrors;

    /// <summary>Fetched records the consumer has not finished delivering.</summary>
    public long BufferedRecords => Volatile.Read(ref _bufferedRecords);

    /// <summary>Encoded size of the batches that hold <see cref="BufferedRecords"/>.</summary>
    public long BufferedBytes => Volatile.Read(ref _bufferedBytes);

    /// <summary>Whether the latest fetch failed, for the partition or for its whole request.</summary>
    public bool LastFetchFailed => Volatile.Read(ref _lastFetchFailed) != 0;

    /// <summary>The last committed offset this consumer knows; null before it knows one.</summary>
    public long? CommittedOffset
    {
        get
        {
            long offset = Volatile.Read(ref _committedOffset);
            return offset >= 0 ? offset : null;
        }
    }

    /// <summary>
    /// Time since a fetch last returned records, or since the assignment when none has.
    /// </summary>
    public TimeSpan GetTimeSinceProgress(long now)
    {
        long elapsed = Math.Max(0, now - Volatile.Read(ref _lastProgressTimestamp));
        return TimeSpan.FromSeconds(elapsed / (double)Stopwatch.Frequency);
    }

    /// <summary>The visible end offset of the latest successful fetch; false before the first one.</summary>
    public bool TryGetVisibleEndOffset(out long offset)
    {
        offset = Volatile.Read(ref _visibleEndOffset);
        return offset != NoVisibleEndOffset;
    }

    public void RecordSuccess(long visibleEndOffset, bool hasRecords)
    {
        Volatile.Write(ref _visibleEndOffset, visibleEndOffset);
        if (hasRecords)
        {
            Volatile.Write(ref _lastProgressTimestamp, Stopwatch.GetTimestamp());
        }

        if (Volatile.Read(ref _lastFetchFailed) != 0)
        {
            Volatile.Write(ref _lastFetchFailed, 0);
            Volatile.Write(ref _consecutiveLeaderErrors, 0);
        }
    }

    public void RecordFailure()
    {
        Volatile.Write(ref _lastFetchFailed, 1);
    }

    /// <summary>
    /// Records a fetch error that means the leader moved (each one triggers a metadata refresh)
    /// and returns how many the partition has had since it last fetched successfully.
    /// </summary>
    public int RecordLeaderError()
    {
        Volatile.Write(ref _lastFetchFailed, 1);
        return Interlocked.Increment(ref _consecutiveLeaderErrors);
    }

    public void RecordCommit(long offset)
    {
        Volatile.Write(ref _committedOffset, offset);
    }

    /// <summary>
    /// Sets the committed offset a lookup returned, unless one is known: a commit can complete
    /// while the lookup is in flight, and is newer than its result.
    /// </summary>
    public void SeedCommittedOffset(long offset)
    {
        Interlocked.CompareExchange(ref _committedOffset, offset, NoCommittedOffset);
    }

    /// <summary>Forgets the visible end and committed offsets, which belonged to a replaced log.</summary>
    public void ClearLogOffsets()
    {
        Volatile.Write(ref _visibleEndOffset, NoVisibleEndOffset);
        Volatile.Write(ref _committedOffset, NoCommittedOffset);
    }

    public void AddBuffered(long records, long bytes)
    {
        Interlocked.Add(ref _bufferedRecords, records);
        Interlocked.Add(ref _bufferedBytes, bytes);
    }

    public void RemoveBuffered(long records, long bytes)
    {
        Interlocked.Add(ref _bufferedRecords, -records);
        Interlocked.Add(ref _bufferedBytes, -bytes);
    }
}

/// <summary>
/// Values of the <c>dekaf.consumer.partition.fetch_state</c> gauge. Dashboards and alerts depend
/// on the numbers and <c>observability.md</c> documents them: never renumber.
/// </summary>
internal enum PartitionFetchStatus
{
    /// <summary>Assigned and ready to fetch, but no fetch has succeeded yet.</summary>
    NotStarted = 0,

    /// <summary>The latest fetch succeeded.</summary>
    Active = 1,

    /// <summary>Paused by the application.</summary>
    Paused = 2,

    /// <summary>The fetch position is not known yet.</summary>
    ResolvingPosition = 3,

    /// <summary>The cluster metadata names no available leader.</summary>
    WaitingForLeader = 4,

    /// <summary>The log diverged after a leader change and the position reset is pending.</summary>
    ValidatingEpoch = 5,

    /// <summary>The latest fetch failed and is retried.</summary>
    Backoff = 6,

    /// <summary>Fetching stopped until the consumer drops data buffered before a revocation or position change.</summary>
    Stopping = 7
}

/// <summary>Fetch state of one assigned partition at metric collection.</summary>
internal readonly record struct PartitionFetchSnapshot(
    TagList Tags,
    PartitionFetchStatus Status,
    TimeSpan TimeSinceProgress,
    long BufferedRecords,
    long BufferedBytes,
    long? CommittedOffset,
    int LeaderId);
