using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Dekaf.Producer;

/// <summary>
/// A poolable <see cref="IValueTaskSource{T}"/> implementation that wraps
/// <see cref="ManualResetValueTaskSourceCore{T}"/> for zero-allocation async completion.
/// </summary>
/// <remarks>
/// Unlike <see cref="TaskCompletionSource{T}"/>, this type can be reset and reused,
/// eliminating per-message allocations in the producer hot path.
///
/// Thread-safety: All completion methods (SetResult, SetException, TrySetResult, TrySetException,
/// TrySetCanceled) use CAS on _hasCompleted and are safe to race against each other only while
/// the caller has not yet consumed the result. Until then the first to complete wins and
/// subsequent calls are no-ops. Once GetResult runs, it resets _hasCompleted and returns the
/// instance to the pool, so a completion call that arrives later succeeds and completes whichever
/// operation re-rented the instance. Every holder must therefore stop completing a source as soon
/// as another party may have completed it; the CAS does not protect a late completer.
///
/// Ownership: a producer batch, append work item or pending append can still hold a reference
/// to this source after the awaiting caller has stopped waiting. A source completed by the
/// caller's own cancellation registration is therefore abandoned instead of reset and pooled:
/// the holder's later completion stays a no-op on it and can never reach another operation
/// that re-rented the instance (issue #3716). Only the cancellation path pays the replacement
/// allocation; normal completions reuse the source as before.
/// </remarks>
/// <typeparam name="T">The result type.</typeparam>
public sealed class PooledValueTaskSource<T> : IValueTaskSource<T>
{
    private ManualResetValueTaskSourceCore<T> _core = new() { RunContinuationsAsynchronously = true };
    private ValueTaskSourcePool<T>? _pool;
    private Action<T, Exception?>? _deliveryHandler;
    private CancellationTokenRegistration _cancellationRegistration;
#if !NET
    // netstandard2.0 only: token observed by the closure-free cancellation callback.
    private CancellationToken _registeredCancellationToken;
#endif
    private int _hasCompleted; // Pending, Completed or CanceledByRegistration

    /// <summary>
    /// Kafka timestamp of the appended record, written by the batch that takes the source and read
    /// when that batch completes. It lives here so a batch needs no timestamp array.
    /// </summary>
    internal long RecordTimestampMs;

    private const int Pending = 0;
    private const int Completed = 1;
    // Completed by the caller's cancellation registration while a producer-side holder may still
    // reference the source. GetResult leaves it completed and does not return it to the pool.
    private const int CanceledByRegistration = 2;

    /// <summary>
    /// Gets a <see cref="ValueTask{T}"/> bound to this source.
    /// </summary>
    public ValueTask<T> Task => new(this, _core.Version);

    /// <summary>
    /// Gets the current version token. Used to detect misuse (awaiting same source twice).
    /// </summary>
    public short Version => _core.Version;

    internal bool RunContinuationsAsynchronously => _core.RunContinuationsAsynchronously;

    /// <summary>
    /// Associates this source with a pool for automatic return on completion.
    /// </summary>
    internal void SetPool(ValueTaskSourcePool<T> pool)
    {
        _pool = pool;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetRunContinuationsAsynchronously(bool value)
    {
        _core.RunContinuationsAsynchronously = value;
    }

    /// <summary>
    /// Sets a delivery handler to be invoked when the operation completes.
    /// The handler receives the result (or default) and any exception that occurred.
    /// The handler is cleared after invocation.
    /// </summary>
    /// <param name="handler">The handler to invoke on completion.</param>
    public void SetDeliveryHandler(Action<T, Exception?>? handler)
    {
        _deliveryHandler = handler;
    }

    /// <summary>
    /// Completes the operation with a successful result.
    /// </summary>
    /// <param name="result">The result value.</param>
    public void SetResult(T result)
    {
        if (Interlocked.CompareExchange(ref _hasCompleted, Completed, Pending) != Pending)
        {
            return; // Already completed
        }

        _core.SetResult(result);
    }

    /// <summary>
    /// Attempts to complete the operation with a successful result.
    /// Returns false if already completed.
    /// </summary>
    /// <param name="result">The result value.</param>
    /// <returns>True if the result was set; false if already completed.</returns>
    public bool TrySetResult(T result)
    {
        // Check our own flag first to avoid the race in ManualResetValueTaskSourceCore
        // where _result is set before _completed is checked
        if (Interlocked.CompareExchange(ref _hasCompleted, Completed, Pending) != Pending)
        {
            return false;
        }

        _core.SetResult(result);
        return true;
    }

    /// <summary>
    /// Completes the operation with an exception.
    /// </summary>
    /// <param name="exception">The exception.</param>
    public void SetException(Exception exception)
    {
        if (Interlocked.CompareExchange(ref _hasCompleted, Completed, Pending) != Pending)
        {
            return; // Already completed
        }

        _core.SetException(exception);
    }

    /// <summary>
    /// Attempts to complete the operation with an exception.
    /// Returns false if already completed.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>True if the exception was set; false if already completed.</returns>
    public bool TrySetException(Exception exception)
    {
        // Check our own flag first to avoid the race in ManualResetValueTaskSourceCore
        // where _result is set before _completed is checked
        if (Interlocked.CompareExchange(ref _hasCompleted, Completed, Pending) != Pending)
        {
            return false;
        }

        _core.SetException(exception);
        return true;
    }

    /// <summary>
    /// Attempts to complete the operation as canceled.
    /// Returns false if already completed.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if cancellation was set; false if already completed.</returns>
    public bool TrySetCanceled(CancellationToken cancellationToken)
    {
        // Check our own flag first to avoid the race in ManualResetValueTaskSourceCore
        // where _result is set before _completed is checked
        if (Interlocked.CompareExchange(ref _hasCompleted, Completed, Pending) != Pending)
        {
            return false;
        }

        _core.SetException(new OperationCanceledException(cancellationToken));
        return true;
    }

    /// <summary>
    /// Cancellation-registration callback target. Completes the caller's wait as canceled and marks
    /// the source so GetResult abandons it rather than returning it to the pool.
    /// </summary>
    private void CancelFromRegistration(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _hasCompleted, CanceledByRegistration, Pending) != Pending)
        {
            return;
        }

        _core.SetException(new OperationCanceledException(cancellationToken));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RegisterCancellation(CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        _cancellationRegistration.Dispose();
#if NET
        _cancellationRegistration = cancellationToken.UnsafeRegister(
            static (state, token) => ((PooledValueTaskSource<T>)state!).CancelFromRegistration(token),
            this);
#else
        // netstandard2.0: the Polyfill package's UnsafeRegister shim wraps the (state, token)
        // callback in a per-call closure (~176 B per awaited produce, issue #2471). Use the BCL
        // single-state overload with a static delegate and carry the token in a field instead.
        // Deliberately NO ExecutionContext.SuppressFlow() here (unlike the shim and the NET
        // UnsafeRegister branch): under a non-default ambient context SuppressFlow shallow-clones
        // the ExecutionContext on every registration — a per-message heap allocation the
        // zero-alloc produce gate rejects. Register instead captures the caller's context by
        // reference (allocation-free); that capture only takes effect on the exceptional
        // cancellation-fire path, and the awaiting caller's own state machine already retains
        // the same context for the message's lifetime.
        //
        // Pool-reuse safety of the mutable token field: GetResult's finally disposes this
        // registration before the field is cleared and the source is re-rented, and on
        // .NET Framework CancellationTokenRegistration.Dispose is documented to deregister a
        // not-yet-started callback (it never runs) and to block until an executing callback
        // completes (unless called from that callback's own thread, which GetResult never is).
        // So no callback from a previous rental can fire after reuse on a compliant runtime.
        // The IsCancellationRequested guard below is defense-in-depth for runtimes that deviate
        // from those documented semantics: a stale fire re-reads the CURRENT field, which by
        // then holds default (cleared) or the next operation's token — uncancelled means no-op,
        // and a cancelled current token makes cancelling the current operation the correct
        // outcome anyway (its own registration would do the same; TrySetCanceled CAS makes the
        // race benign). On the legitimate fire path the guard is always true, so behavior is
        // unchanged there.
        _registeredCancellationToken = cancellationToken;
        _cancellationRegistration = cancellationToken.Register(
            static state =>
            {
                var source = (PooledValueTaskSource<T>)state!;
                CancellationToken token = source._registeredCancellationToken;
                if (token.IsCancellationRequested)
                {
                    source.CancelFromRegistration(token);
                }
            },
            this);
#endif
    }

    /// <summary>
    /// Gets the result of the operation. Called by the awaiter.
    /// After this call, the source is reset and returned to the pool, unless the caller's
    /// cancellation registration completed it (see the type remarks).
    /// </summary>
    T IValueTaskSource<T>.GetResult(short token)
    {
        // Capture values before reset
        Action<T, Exception?>? handler = _deliveryHandler;
        ValueTaskSourcePool<T>? pool = _pool;

        try
        {
            T result;
            try
            {
                result = _core.GetResult(token);
            }
            catch (Exception ex)
            {
                handler?.Invoke(default!, ex);
                throw;
            }

            // Only operation failures notify the error handler. A success handler's own
            // exception must propagate without invoking the handler a second time.
            handler?.Invoke(result, null);

            return result;
        }
        finally
        {
            _cancellationRegistration.Dispose();
            _cancellationRegistration = default;
#if !NET
            _registeredCancellationToken = default;
#endif

            // Clear handler before returning to pool
            _deliveryHandler = null;

            // A producer-side holder may still complete a source the caller's registration
            // cancelled. Leave it completed so that late completion is a no-op, and let GC
            // reclaim it instead of handing it to the next rental.
            if (Volatile.Read(ref _hasCompleted) != CanceledByRegistration)
            {
                // Reset completion flag and core for reuse
                Volatile.Write(ref _hasCompleted, Pending);
                _core.Reset();
                _core.RunContinuationsAsynchronously = true;
                pool?.Return(this);
            }
        }
    }

    /// <summary>
    /// Gets the status of the operation. Called by the awaiter.
    /// </summary>
    ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token)
    {
        return _core.GetStatus(token);
    }

    /// <summary>
    /// Observes this completion source for fire-and-forget scenarios.
    /// Ensures GetResult is called to invoke handlers and return to pool,
    /// without allocating an async state machine.
    /// </summary>
    /// <remarks>
    /// Call this instead of awaiting when you don't need the result.
    /// This is more efficient than creating an async Task just to swallow exceptions.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ObserveForFireAndForget()
    {
        ValueTaskSourceStatus status = _core.GetStatus(_core.Version);
        if (status == ValueTaskSourceStatus.Pending)
        {
            // Not yet complete - register callback to trigger GetResult when done
            _core.OnCompleted(
                s_fireAndForgetCallback,
                this,
                _core.Version,
                ValueTaskSourceOnCompletedFlags.None);
        }
        else
        {
            // Already completed - trigger GetResult directly
            TriggerGetResultForFireAndForget();
        }
    }

    /// <summary>
    /// Static callback for fire-and-forget - avoids closure allocation.
    /// </summary>
    private static readonly Action<object?> s_fireAndForgetCallback = static state =>
    {
        var source = (PooledValueTaskSource<T>)state!;
        source.TriggerGetResultForFireAndForget();
    };

    /// <summary>
    /// Triggers GetResult to invoke handlers and return to pool, swallowing any exception.
    /// </summary>
    private void TriggerGetResultForFireAndForget()
    {
        try
        {
            _ = ((IValueTaskSource<T>)this).GetResult(_core.Version);
        }
        catch
        {
            // Exception already handled in GetResult via delivery handler - swallow here
        }
    }

    /// <summary>
    /// Schedules continuation. Called by the awaiter.
    /// </summary>
    void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
    }
}
