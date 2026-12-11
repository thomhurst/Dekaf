namespace Dekaf.Producer;

/// <summary>
/// A reusable send budget owned by one send slot of the producer send loop. The loop
/// <see cref="Restart"/>s it before each send, and the send <see cref="Arm"/>s it only when it
/// is about to observe the token, so a send that completes without waiting never touches the
/// global timer queue.
/// </summary>
/// <remarks>
/// One send uses a slot at a time: the send loop awaits a slot's previous send before it
/// restarts the slot, so <see cref="Restart"/> and <see cref="Arm"/> never run concurrently.
/// A timer left running by an earlier send fires harmlessly when nothing observes the token;
/// the next <see cref="Arm"/> resets it, or replaces the source when it has already fired.
/// </remarks>
internal sealed class SendTimeout : IDisposable
{
    private readonly CancellationToken _shutdownToken;
    private readonly int _timeoutMs;
    private CancellationTokenSource _cts;
    private bool _armed;

    public SendTimeout(int timeoutMs, CancellationToken shutdownToken)
    {
        _shutdownToken = shutdownToken;
        _timeoutMs = timeoutMs;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
    }

    /// <summary>Whether the current send has started its budget.</summary>
    internal bool IsArmed => _armed;

    /// <summary>Starts a new send; its budget starts at its first <see cref="Arm"/>.</summary>
    public void Restart()
    {
        _armed = false;
    }

    /// <summary>
    /// Returns the current send's timeout token, starting the budget on the first call per send.
    /// The token is also cancelled when the shutdown token is.
    /// </summary>
    public CancellationToken Arm()
    {
        if (!_armed)
        {
            if (!_cts.TryReset())
            {
                _cts.Dispose();
                _cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
            }

            _cts.CancelAfter(_timeoutMs);
            _armed = true;
        }

        return _cts.Token;
    }

    /// <summary>Fires the current budget's timer now, as if its timeout had elapsed.</summary>
    internal void ExpireForTesting()
    {
        _cts.Cancel();
    }

    public void Dispose()
    {
        _cts.Dispose();
    }
}
