using System.Diagnostics;
using Dekaf.Retry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Consumer;

/// <summary>
/// Refreshes metadata for a group assignment that names topic IDs this client does not know yet
/// (a topic created after the last refresh), off the heartbeat path. At most one refresh runs at
/// a time, and consecutive refreshes for the same unresolved assignment back off exponentially
/// from the retry backoff up to <see cref="MaxIntervalMs"/>, so a topic ID that never resolves
/// (a deleted topic, say) costs a Metadata request only rarely. Used by the KIP-848 and share
/// group coordinators, including deferred offset lookups with stale metadata. A request the
/// backoff holds back starts when the backoff ends, without waiting for another request, and the
/// owner learns when each refresh ends, so a topic that a second refresh finds is applied
/// promptly. Nothing here runs while the assignment and its offset lookups are healthy.
/// </summary>
/// <remarks>
/// Called only during assignment or offset-lookup recovery, so a plain lock guards the state;
/// steady-state delivery and heartbeats never reach this type.
/// </remarks>
internal sealed partial class UnresolvedAssignmentMetadataRefresher
{
    /// <summary>
    /// The longest wait between refreshes for one unresolved assignment, unless the configured
    /// maximum retry backoff is longer.
    /// </summary>
    internal const int MaxIntervalMs = 30_000;

    private readonly Func<CancellationToken, ValueTask> _refreshMetadata;
    private readonly Action? _refreshed;
    private readonly ILogger _logger;
    private readonly int _initialBackoffMs;
    private readonly int _maxBackoffMs;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();
    // Bound once, so starting a refresh allocates no delegate or closure.
    private readonly Func<Task> _refresh;

    // All fields below are guarded by _gate.
    private Task _task = Task.CompletedTask;
    private bool _inFlight;
    private bool _stopped;
    // A request for the current generation that has not started a refresh yet: one is in flight,
    // or the backoff holds it back and _timer starts it when the backoff ends.
    private bool _requestPending;
    // Created on the first request the backoff holds back.
    private Timer? _timer;
    // Bumped by Reset for each new assignment. A refresh started for an older generation neither
    // applies its backoff to the current one nor stands in for the refresh it asked for.
    private int _generation;
    // The generation the refresh in flight serves. Written only while no refresh is in flight.
    private int _refreshGeneration;
    // Refreshes completed for the current generation, and the Stopwatch timestamp before which
    // the next may not start.
    private int _attempts;
    private long _notBefore;

    /// <param name="refreshMetadata">Refreshes the metadata.</param>
    /// <param name="logger">Logs failed refreshes.</param>
    /// <param name="retryBackoffMs">The first backoff between refreshes.</param>
    /// <param name="retryBackoffMaxMs">The longest backoff, if above <see cref="MaxIntervalMs"/>.</param>
    /// <param name="refreshed">
    /// Called after each refresh ends, whether it succeeded or not (never after
    /// <see cref="StopAsync"/>), so the owner can apply what it resolved without waiting for its
    /// next heartbeat. Runs on a thread-pool thread without the lock held, and must not throw.
    /// </param>
    public UnresolvedAssignmentMetadataRefresher(
        Func<CancellationToken, ValueTask> refreshMetadata,
        ILogger logger,
        int retryBackoffMs,
        int retryBackoffMaxMs,
        Action? refreshed = null)
    {
        _refreshMetadata = refreshMetadata;
        _refreshed = refreshed;
        _logger = logger;
        _initialBackoffMs = Math.Max(retryBackoffMs, 1);
        _maxBackoffMs = Math.Max(retryBackoffMaxMs, MaxIntervalMs);
        _refresh = RefreshAsync;
    }

    /// <summary>
    /// The latest refresh (completed when none ran). Never faults.
    /// </summary>
    public Task Current
    {
        get
        {
            lock (_gate)
            {
                return _task;
            }
        }
    }

    /// <summary>
    /// Whether a request waits for its refresh to start (behind one in flight or the backoff).
    /// Lets tests observe it.
    /// </summary>
    internal bool HasPendingRequest
    {
        get
        {
            lock (_gate)
            {
                return _requestPending;
            }
        }
    }

    /// <summary>
    /// Starts a refresh unless the owner stopped. When the backoff has not elapsed, the refresh
    /// starts as soon as it has; while one is running, another starts when it ends (after the
    /// backoff, unless the running one served an earlier generation). Returns without waiting.
    /// </summary>
    public void Request()
    {
        lock (_gate)
        {
            _requestPending = true;
            StartIfDueLocked();
        }
    }

    /// <summary>
    /// A new assignment arrived, or the pending one was dropped: later refreshes start without the
    /// backoff the previous one built up, and a refresh still running for it neither counts for
    /// the next assignment nor starts a follow-up.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _attempts = 0;
            _notBefore = 0;
            // A request the backoff held back was for the previous assignment.
            _requestPending = false;
        }
    }

    /// <summary>
    /// Cancels a running refresh and waits for it. No refresh starts afterwards.
    /// </summary>
    public async ValueTask StopAsync()
    {
        Task task;
        lock (_gate)
        {
            // Starting a refresh and publishing its task happen under the lock, so the task read
            // here is the last one that will ever run.
            _stopped = true;
            task = _task;
            _timer?.Dispose();
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        await task.ConfigureAwait(false);
        // Not disposed: a heartbeat racing its owner's disposal may still read the token, and a
        // source without timers or linked registrations holds nothing to release.
    }

    private void StartIfDueLocked()
    {
        if (_stopped || _inFlight)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (now < _notBefore)
        {
            // Start it when the backoff ends instead of waiting for the next request, which may
            // be a whole heartbeat interval away. Rounded up, so the timer never fires early.
            long dueMs = (((_notBefore - now) * 1000) + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
            _timer ??= new Timer(
                static state => ((UnresolvedAssignmentMetadataRefresher)state!).OnBackoffElapsed(),
                this,
                Timeout.Infinite,
                Timeout.Infinite);
            _timer.Change(Math.Min(dueMs, int.MaxValue), Timeout.Infinite);
            return;
        }

        _requestPending = false;
        _inFlight = true;
        _refreshGeneration = _generation;
        // Task.Run: the refresh may wait for the metadata refresh lock or a slow broker, and none
        // of that may run inline on the heartbeat. Only queues the work, so it is safe under the lock.
        // One task per refresh: at most one runs at a time, backoff-limited, and only while an
        // assignment is unresolved, so the steady heartbeat never gets here.
        _task = Task.Run(_refresh);
    }

    private async Task RefreshAsync()
    {
        int generation;
        lock (_gate)
        {
            generation = _refreshGeneration;
        }

        CancellationToken cancellationToken = _cts.Token;
        try
        {
            await _refreshMetadata(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The owner is disposing.
        }
        catch (Exception ex)
        {
            // Best effort: the assignment stays pending and a later heartbeat requests again.
            LogRefreshFailed(_logger, ex);
        }
        finally
        {
            Complete(generation);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            _refreshed?.Invoke();
        }
    }

    private void OnBackoffElapsed()
    {
        lock (_gate)
        {
            if (_requestPending)
            {
                StartIfDueLocked();
            }
        }
    }

    private void Complete(int generation)
    {
        lock (_gate)
        {
            _inFlight = false;
            if (generation == _generation)
            {
                int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _initialBackoffMs, _maxBackoffMs, ++_attempts);
                _notBefore = Stopwatch.GetTimestamp() + (delayMs * Stopwatch.Frequency / 1000);
            }

            // A request arrived while this refresh ran and found the refresher busy: start it
            // rather than wait for a later heartbeat. For a newer assignment that is now; for the
            // same one, once the backoff just applied has elapsed.
            if (_requestPending)
            {
                StartIfDueLocked();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Metadata refresh for an assignment with unknown topic IDs failed; a later heartbeat retries")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);
}
