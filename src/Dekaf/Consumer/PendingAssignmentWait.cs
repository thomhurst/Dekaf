using System.Diagnostics;

namespace Dekaf.Consumer;

/// <summary>
/// How long a group assignment has waited for metadata to resolve its unknown topic IDs, so the
/// coordinator logs a new topic ID at Debug and warns only when one stays unknown for
/// <see cref="WarningDelay"/>. A topic created or recreated moments before the assignment is
/// routine and resolves on the next metadata refresh. Shared by the KIP-848 and share group
/// coordinators; only the assignment processing path, which runs one assignment at a time,
/// touches it.
/// </summary>
internal sealed class PendingAssignmentWait
{
    /// <summary>
    /// How long an unknown topic ID stays unresolved before it is logged at Warning.
    /// </summary>
    internal static readonly TimeSpan DefaultWarningDelay = TimeSpan.FromSeconds(30);

    private long _startedAt;

    /// <summary>
    /// How long a topic ID stays unknown before the wait is logged at Warning. Tests shorten it.
    /// </summary>
    internal TimeSpan WarningDelay
    {
        get;
        set;
    } = DefaultWarningDelay;

    /// <summary>
    /// Whether this wait has logged its Warning.
    /// </summary>
    public bool Warned
    {
        get;
        private set;
    }

    /// <summary>
    /// How long the wait has lasted, in milliseconds.
    /// </summary>
    public long ElapsedMs => (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;

    /// <summary>
    /// Starts the wait for a new assignment that names unknown topic IDs.
    /// </summary>
    public void Start()
    {
        _startedAt = Stopwatch.GetTimestamp();
        Warned = false;
    }

    /// <summary>
    /// Whether the wait has lasted <see cref="WarningDelay"/> without logging its Warning yet.
    /// </summary>
    public bool IsWarningDue()
    {
        return !Warned && Stopwatch.GetElapsedTime(_startedAt) >= WarningDelay;
    }

    /// <summary>
    /// Records that the wait logged its Warning.
    /// </summary>
    public void MarkWarned()
    {
        Warned = true;
    }
}
