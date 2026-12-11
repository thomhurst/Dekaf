using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace Dekaf.Consumer;

/// <summary>
/// Multi-producer single-consumer bounded ring buffer for PendingFetchData transfer
/// between prefetch threads and the consumer thread. Replaces Channel&lt;PendingFetchData&gt;
/// with lower overhead: no ValueTask wrappers, no async continuations, cache-line-padded
/// indices to eliminate false sharing.
///
/// Multiple prefetch tasks (one per broker) write concurrently via <see cref="TryWrite"/>,
/// while the single consumer thread reads via <see cref="TryRead"/>.
/// </summary>
internal sealed class MpscFetchBuffer
{
    private readonly PendingFetchData?[] _buffer;
    private readonly long[] _committedSequences;
    private readonly int _mask;

    private PaddedIndex _headReserved;
    private PaddedIndex _tail;

    private readonly ManualResetEventSlim _dataAvailable = new(false);
    private readonly SemaphoreSlim _spaceAvailable = new(0, int.MaxValue);
    private readonly object _dataAvailableWaiterLock = new();
    private readonly ReadWaiter _readWaiter;
    private readonly Action? _afterProducerWaiterCountIncrementedForTesting;
    private readonly Action? _beforeConsumerWaitSpinForTesting;
    private readonly Action<long>? _afterProducerSlotReservedForTesting;
    private readonly Action? _beforeConsumerTimeoutForTesting;
    private readonly Action? _afterConsumerTimeoutForTesting;
    private readonly Action? _beforeConsumerTimeoutCompletionForTesting;
    private readonly Action? _afterConsumerCancellationRegisteredForTesting;
    private bool _readWaiterActive;
    private int _producerWaiterCount;
    private int _consumerWaiting;
    // Set only while a synchronous WaitToRead blocks on _dataAvailable; async waits never use it.
    private int _syncConsumerWaiting;
    private int _producerSignalsDisposed;
    private volatile bool _completed;
    private volatile Exception? _completionError;

    public MpscFetchBuffer(int capacity)
        : this(
            capacity,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerWaitSpinForTesting: null,
            afterProducerSlotReservedForTesting: null,
            beforeConsumerTimeoutForTesting: null,
            afterConsumerTimeoutForTesting: null,
            beforeConsumerTimeoutCompletionForTesting: null,
            afterConsumerCancellationRegisteredForTesting: null)
    {
    }

    internal MpscFetchBuffer(
        int capacity,
        Action? afterProducerWaiterCountIncrementedForTesting,
        Action? beforeConsumerWaitSpinForTesting = null,
        Action<long>? afterProducerSlotReservedForTesting = null,
        Action? beforeConsumerTimeoutForTesting = null,
        Action? afterConsumerTimeoutForTesting = null,
        Action? beforeConsumerTimeoutCompletionForTesting = null,
        Action? afterConsumerCancellationRegisteredForTesting = null)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        }

        const int MaxPowerOfTwoCapacity = 1 << 30;
        if (capacity > MaxPowerOfTwoCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), $"Capacity must be <= {MaxPowerOfTwoCapacity}.");
        }

        // Round up to next power of 2 for mask-based indexing
        int size = 1;
        while (size < capacity)
        {
            size <<= 1;
        }

        _buffer = new PendingFetchData?[size];
        _committedSequences = new long[size];
        _mask = size - 1;
        _afterProducerWaiterCountIncrementedForTesting = afterProducerWaiterCountIncrementedForTesting;
        _beforeConsumerWaitSpinForTesting = beforeConsumerWaitSpinForTesting;
        _afterProducerSlotReservedForTesting = afterProducerSlotReservedForTesting;
        _beforeConsumerTimeoutForTesting = beforeConsumerTimeoutForTesting;
        _afterConsumerTimeoutForTesting = afterConsumerTimeoutForTesting;
        _beforeConsumerTimeoutCompletionForTesting = beforeConsumerTimeoutCompletionForTesting;
        _afterConsumerCancellationRegisteredForTesting = afterConsumerCancellationRegisteredForTesting;
        _readWaiter = new ReadWaiter(this);
    }

    internal int Capacity => _buffer.Length;

    internal int Count
    {
        get
        {
            long head = Volatile.Read(ref _headReserved.Value);
            long tail = Volatile.Read(ref _tail.Value);
            return (int)Math.Clamp(head - tail, 0, _buffer.Length);
        }
    }

    internal int ProducerWaiterCount => Volatile.Read(ref _producerWaiterCount);

    internal bool ProducerSignalsDisposedForTesting => Volatile.Read(ref _producerSignalsDisposed) != 0;

    /// <summary>
    /// Attempts to write an item. Safe for concurrent callers (multiple prefetch tasks).
    /// Uses CAS on the head reservation index, then publishes a per-slot sequence so the
    /// reader sees the item only after it is fully written. Later producers never wait for
    /// an earlier reserved slot to commit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(PendingFetchData item)
    {
        while (true)
        {
            long head = Volatile.Read(ref _headReserved.Value);
            long tail = Volatile.Read(ref _tail.Value);

            if (head - tail >= _buffer.Length)
            {
                return false; // Full
            }

            if (Interlocked.CompareExchange(ref _headReserved.Value, head + 1, head) != head)
            {
                continue;
            }

            _afterProducerSlotReservedForTesting?.Invoke(head);

            int index = (int)(head & _mask);
            _buffer[index] = item;
            Volatile.Write(ref _committedSequences[index], head + 1);

            // StoreLoad fence: the item publication must precede observing the waiter flag,
            // otherwise a producer and consumer can both miss each other's publication.
            Interlocked.MemoryBarrier();

            // A later reservation may commit first, but the consumer can only read its current
            // tail. Let that tail producer own the wake so waits cannot complete spuriously.
            if (head == Volatile.Read(ref _tail.Value)
                && Volatile.Read(ref _consumerWaiting) != 0)
            {
                SignalConsumerWaitingForData();
            }

            return true;
        }
    }

    /// <summary>
    /// Waits asynchronously until space is available or cancellation is requested.
    /// Used by the prefetch path to avoid blocking a thread-pool thread.
    /// </summary>
    public async ValueTask WaitToWriteAsync(CancellationToken cancellationToken)
    {
        // Fast path: space already available
        if (HasSpaceAvailable())
        {
            return;
        }

        // Slow path: wait for the consumer to drain
        Interlocked.Increment(ref _producerWaiterCount);
        try
        {
            _afterProducerWaiterCountIncrementedForTesting?.Invoke();

            // Re-check after setting flag to avoid missed signal
            if (HasSpaceAvailable())
            {
                // Concurrent TryRead calls may have released permits for this waiter after
                // it incremented _producerWaiterCount but before it registered with
                // SemaphoreSlim. Drain every stale permit non-blockingly so future waiters
                // are not spuriously woken while the buffer is full.
                DrainAvailableSpaceSignals();
                return;
            }

            await _spaceAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _producerWaiterCount);
        }
    }

    /// <summary>
    /// Attempts to read an item. Called only from the single consumer thread.
    /// Reads only a slot whose sequence matches the next tail position, ensuring items are
    /// returned in reservation order after they are fully written.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead([NotNullWhen(true)] out PendingFetchData? item)
    {
        long tail = Volatile.Read(ref _tail.Value);
        int index = (int)(tail & _mask);

        if (Volatile.Read(ref _committedSequences[index]) != tail + 1)
        {
            item = null;
            return false; // Empty
        }

        item = _buffer[index]!;
        _buffer[index] = null;
        Volatile.Write(ref _tail.Value, tail + 1);

        // StoreLoad fence pairs slot release with the producer-waiter check, preventing a
        // producer from publishing its waiter count while this consumer misses it.
        Interlocked.MemoryBarrier();

        if (Volatile.Read(ref _producerWaiterCount) > 0)
        {
            _spaceAvailable.Release();
        }

        return true;
    }

    /// <summary>
    /// Reads up to <paramref name="maxItems"/> items in order into <paramref name="sink"/>. Called
    /// only from the single consumer thread. Unlike repeated <see cref="TryRead"/> calls, the slots
    /// are released together: one tail update, one fence and at most one producer wake per drain.
    /// </summary>
    /// <returns>The number of items read.</returns>
    public int TryDrain<TSink>(int maxItems, ref TSink sink)
        where TSink : struct, IFetchBufferDrainSink
    {
        // Only this thread writes the tail.
        long start = Volatile.Read(ref _tail.Value);
        long tail = start;
        try
        {
            while (tail - start < maxItems)
            {
                int index = (int)(tail & _mask);
                if (Volatile.Read(ref _committedSequences[index]) != tail + 1)
                {
                    break;
                }

                PendingFetchData item = _buffer[index]!;
                _buffer[index] = null;
                tail++;
                sink.Add(item);
            }
        }
        finally
        {
            if (tail != start)
            {
                Volatile.Write(ref _tail.Value, tail);

                // StoreLoad fence pairs slot release with the producer-waiter check, preventing a
                // producer from publishing its waiter count while this consumer misses it.
                Interlocked.MemoryBarrier();

                int waiters = Volatile.Read(ref _producerWaiterCount);
                if (waiters > 0)
                {
                    // One permit per freed slot, as TryRead releases, capped at the waiters.
                    _spaceAvailable.Release((int)Math.Min(tail - start, waiters));
                }
            }
        }

        return (int)(tail - start);
    }

    /// <summary>
    /// Waits until data is available or the buffer is completed.
    /// Returns false if the buffer is completed and empty.
    /// </summary>
    public bool WaitToRead(int timeoutMs, CancellationToken cancellationToken)
    {
        // Fast check: data already available?
        if (HasDataAvailable())
        {
            return true;
        }

        if (_completed)
        {
            if (_completionError is not null)
            {
                throw _completionError;
            }

            return HasDataAvailable();
        }

        // Slow path: wait for signal
        _dataAvailable.Reset();
        Volatile.Write(ref _syncConsumerWaiting, 1);
        Volatile.Write(ref _consumerWaiting, 1);

        try
        {
            Interlocked.MemoryBarrier();

            // Re-check after reset to avoid missed signal
            if (HasDataAvailable())
            {
                return true;
            }

            if (_completed)
            {
                if (_completionError is not null)
                {
                    throw _completionError;
                }

                return HasDataAvailable();
            }

            _dataAvailable.Wait(timeoutMs, cancellationToken);

            if (_completionError is not null)
            {
                throw _completionError;
            }

            return HasDataAvailable();
        }
        finally
        {
            Volatile.Write(ref _consumerWaiting, 0);
            Volatile.Write(ref _syncConsumerWaiting, 0);
        }
    }

    /// <summary>
    /// Waits asynchronously until data is available or the buffer is completed.
    /// Returns false if the wait times out or the buffer is completed and empty.
    /// </summary>
    public ValueTask<bool> WaitToReadAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        if (timeoutMs < Timeout.Infinite)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "Timeout must be non-negative or Timeout.Infinite.");
        }

        // Fast check: data already available?
        if (HasDataAvailable())
        {
            return new ValueTask<bool>(true);
        }

        if (_completed)
        {
            if (_completionError is not null)
            {
                throw _completionError;
            }

            return new ValueTask<bool>(HasDataAvailable());
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (timeoutMs == 0)
        {
            if (_completionError is not null)
            {
                throw _completionError;
            }

            return new ValueTask<bool>(HasDataAvailable());
        }

        // Catch near-simultaneous producer arrivals without publishing a TCS and forcing its
        // continuation through the ThreadPool. Stop before SpinWait would yield or sleep so the
        // optimization remains bounded and does not delay unrelated work on a busy host.
        _beforeConsumerWaitSpinForTesting?.Invoke();
        var spin = new SpinWait();
        while (!spin.NextSpinWillYield)
        {
            if (HasDataAvailable())
            {
                return new ValueTask<bool>(true);
            }

            spin.SpinOnce();
        }

        if (!_readWaiter.TryClaim())
        {
            return new ValueTask<bool>(false);
        }

        bool waitInstalled = false;
        try
        {
            if (!_readWaiter.TrySetCancellationToken(cancellationToken))
            {
                return new ValueTask<bool>(false);
            }

            _afterConsumerCancellationRegisteredForTesting?.Invoke();
            Volatile.Write(ref _consumerWaiting, 1);
            Interlocked.MemoryBarrier();

            lock (_dataAvailableWaiterLock)
            {
                // Re-check after publishing the waiter flag to avoid missed signals.
                if (HasDataAvailable())
                {
                    Volatile.Write(ref _consumerWaiting, 0);
                    return new ValueTask<bool>(true);
                }

                if (_completed)
                {
                    Volatile.Write(ref _consumerWaiting, 0);
                    if (_completionError is not null)
                    {
                        throw _completionError;
                    }

                    return new ValueTask<bool>(HasDataAvailable());
                }

                if (_readWaiter.IsDisposed)
                {
                    Volatile.Write(ref _consumerWaiting, 0);
                    return new ValueTask<bool>(false);
                }

                ValueTask<bool> wait = _readWaiter.Prepare(timeoutMs);
                _readWaiterActive = true;
                waitInstalled = true;
                return wait;
            }
        }
        finally
        {
            if (!waitInstalled)
            {
                _readWaiter.ReleaseClaim();
            }
        }
    }

    /// <summary>
    /// Signals that no more items will be written. Idempotent — only the first call
    /// takes effect, matching ChannelWriter.TryComplete semantics. This ensures that
    /// a fatal error passed via the first call is not overwritten by a subsequent
    /// null-error call (e.g., from a finally block).
    /// </summary>
    public void Complete(Exception? error = null)
    {
        if (_completed)
        {
            return;
        }

        _completionError = error;
        _completed = true;
        // StoreLoad fence: publish completion before reading the waiter flags.
        Interlocked.MemoryBarrier();
        SignalConsumerWaitingForData();
    }

    public bool IsCompleted => _completed;

    /// <summary>
    /// Throws the error the producer completed the buffer with, if any. A reader that does not read
    /// the buffer (for example while it has no assigned partitions) still observes a fatal failure.
    /// </summary>
    internal void ThrowIfCompletedWithError()
    {
        Exception? error = _completionError;
        if (error is not null)
        {
            throw error;
        }
    }

    /// <summary>
    /// Wakes the single reader for a control-plane change that may make externally
    /// retained data readable without publishing a new buffer item.
    /// </summary>
    internal void SignalReader()
    {
        // StoreLoad fence: the caller's published state must precede reading the waiter flags.
        Interlocked.MemoryBarrier();
        SignalConsumerWaitingForData();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasDataAvailable()
    {
        long tail = Volatile.Read(ref _tail.Value);
        return Volatile.Read(ref _committedSequences[tail & _mask]) == tail + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasSpaceAvailable()
    {
        return Volatile.Read(ref _headReserved.Value) - Volatile.Read(ref _tail.Value) < _buffer.Length;
    }

    private void SignalConsumerWaitingForData()
    {
        // Only a synchronous WaitToRead blocks on the event. Every caller fences between its
        // publication and this read, and the waiter fences between its flag and its re-check.
        if (Volatile.Read(ref _syncConsumerWaiting) != 0)
        {
            _dataAvailable.Set();
        }

        bool signaled;
        lock (_dataAvailableWaiterLock)
        {
            signaled = _readWaiterActive && _readWaiter.TryMarkSignaled();
        }

        // Queue the completion after releasing the lock, as the timeout path does: the waiter's
        // continuation must not run, or be scheduled, while this thread holds the waiter lock.
        if (signaled)
        {
            _readWaiter.QueueCompletion();
        }
    }

    internal void Dispose(Task? producerTask = null)
    {
        _readWaiter.Dispose();

        if (producerTask is { IsCompleted: false })
        {
            _ = producerTask.ContinueWith(
                static (task, state) =>
                {
                    _ = task.Exception;
                    ((MpscFetchBuffer)state!).DisposeProducerSignals();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        if (producerTask?.IsFaulted is true)
        {
            _ = producerTask.Exception;
        }

        DisposeProducerSignals();
    }

    private void DisposeProducerSignals()
    {
        if (Interlocked.Exchange(ref _producerSignalsDisposed, 1) != 0)
        {
            return;
        }

        _dataAvailable.Dispose();
        _spaceAvailable.Dispose();
    }

    private void DrainAvailableSpaceSignals()
    {
        while (_spaceAvailable.Wait(0, CancellationToken.None))
        {
        }
    }

    private sealed class ReadWaiter : IValueTaskSource<bool>, IDisposable
#if NET10_0_OR_GREATER
        , IThreadPoolWorkItem
#endif
    {
        private readonly MpscFetchBuffer _owner;
        private readonly object _registrationGate = new();
        private readonly TimerCallback _timeoutCallback;
        private ManualResetValueTaskSourceCore<bool> _core;
        private Timer? _timeoutTimer;
        private CancellationTokenRegistration _cancellationRegistration;
        private CancellationToken _cancellationToken;
        private long _timeoutDeadline;
        private bool _completed;
        private bool _queuedResult;
        private Exception? _queuedException;
        private int _cancellationRequested;
        private int _claimed;
        private bool _disposed;

        public ReadWaiter(MpscFetchBuffer owner)
        {
            _owner = owner;
            _core.RunContinuationsAsynchronously = false;
            _timeoutCallback = static state => ((ReadWaiter)state!).OnTimeout();
        }

        public bool IsDisposed => _disposed;

        public bool TryClaim()
        {
            return Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
        }

        public void ReleaseClaim()
        {
            Volatile.Write(ref _claimed, 0);
        }

        public bool TrySetCancellationToken(CancellationToken cancellationToken)
        {
            lock (_registrationGate)
            {
                if (_disposed)
                {
                    return false;
                }

                // CancellationTokenSource.TryReset clears registrations without changing token
                // identity, so equality cannot prove that the previous registration is still live.
                _cancellationRegistration.Dispose();
                _cancellationToken = cancellationToken;
                Volatile.Write(ref _cancellationRequested, cancellationToken.IsCancellationRequested ? 1 : 0);
                _cancellationRegistration = cancellationToken.CanBeCanceled
                    ? cancellationToken.UnsafeRegister(static state => ((ReadWaiter)state!).OnCancellation(), this)
                    : default;
                return true;
            }
        }

        public ValueTask<bool> Prepare(int timeoutMs)
        {
            _core.Reset();
            _completed = false;

            if (Volatile.Read(ref _cancellationRequested) != 0)
            {
                TrySetException(new OperationCanceledException(_cancellationToken));
                return new ValueTask<bool>(this, _core.Version);
            }

            if (timeoutMs != Timeout.Infinite)
            {
                _timeoutDeadline = Stopwatch.GetTimestamp()
                    + timeoutMs * Stopwatch.Frequency / 1_000;
                if (_timeoutTimer is null)
                {
                    _timeoutTimer = new Timer(_timeoutCallback, this, timeoutMs, Timeout.Infinite);
                }
                else
                {
                    _timeoutTimer.Change(timeoutMs, Timeout.Infinite);
                }
            }
            else
            {
                _timeoutDeadline = long.MaxValue;
            }

            return new ValueTask<bool>(this, _core.Version);
        }

        public void TrySetSignal()
        {
            if (TryMarkSignaled())
            {
                QueueCompletion();
            }
        }

        /// <summary>
        /// Records a data signal under the owner's waiter lock; the caller then calls
        /// <see cref="QueueCompletion"/> after releasing it.
        /// </summary>
        public bool TryMarkSignaled()
        {
            if (_completed)
            {
                return false;
            }

            _completed = true;
            _queuedResult = true;
            _queuedException = null;
            return true;
        }

        private void TrySetException(Exception exception)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _queuedResult = false;
            _queuedException = exception;
            QueueCompletion();
        }

        public void QueueCompletion()
        {
#if NET10_0_OR_GREATER
            if (!ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false))
            {
                ExecuteQueuedCompletion();
            }
#else
            // The compatibility reference asset cannot access IThreadPoolWorkItem. Dekaf's
            // supported .NET 10+ runtime selects the allocation-free net10.0 asset above.
            if (!ThreadPool.QueueUserWorkItem(static state => ((ReadWaiter)state!).ExecuteQueuedCompletion(), this))
            {
                ExecuteQueuedCompletion();
            }
#endif
        }

        private void ExecuteQueuedCompletion()
        {
            Exception? exception = _queuedException;
            _queuedException = null;
            if (exception is not null)
            {
                _core.SetException(exception);
            }
            else
            {
                _core.SetResult(_queuedResult);
            }
        }

#if NET10_0_OR_GREATER
        void IThreadPoolWorkItem.Execute()
        {
            ExecuteQueuedCompletion();
        }
#endif

        private void OnCancellation()
        {
            Volatile.Write(ref _cancellationRequested, 1);
            lock (_owner._dataAvailableWaiterLock)
            {
                if (_owner._readWaiterActive)
                {
                    TrySetException(new OperationCanceledException(_cancellationToken));
                }
            }
        }

        private void OnTimeout()
        {
            _owner._beforeConsumerTimeoutForTesting?.Invoke();
            try
            {
                lock (_owner._dataAvailableWaiterLock)
                {
                    if (!_owner._readWaiterActive || _completed || _timeoutDeadline == long.MaxValue)
                    {
                        return;
                    }

                    long remainingTicks = _timeoutDeadline - Stopwatch.GetTimestamp();
                    if (remainingTicks > 0)
                    {
                        int remainingMs = Math.Max(
                            1,
                            (int)((remainingTicks * 1_000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency));
                        _timeoutTimer!.Change(remainingMs, Timeout.Infinite);
                        return;
                    }

                    _completed = true;
                    _queuedResult = false;
                    _queuedException = null;
                }

                // Completing inline while holding the owner lock can deadlock: the continuation
                // may dispose a linked CTS and wait for a cancellation callback that needs the
                // same lock. Publish completion only after releasing it.
                _owner._beforeConsumerTimeoutCompletionForTesting?.Invoke();
                QueueCompletion();
            }
            finally
            {
                _owner._afterConsumerTimeoutForTesting?.Invoke();
            }
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            try
            {
                bool signaled = _core.GetResult(token);
                if (!signaled)
                {
                    return false;
                }

                if (_owner._completionError is not null)
                {
                    throw _owner._completionError;
                }

                return _owner.HasDataAvailable();
            }
            finally
            {
                lock (_owner._dataAvailableWaiterLock)
                {
                    _timeoutTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _owner._readWaiterActive = false;
                }

                Volatile.Write(ref _owner._consumerWaiting, 0);
                ReleaseClaim();
            }
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        void IValueTaskSource<bool>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }

        public void Dispose()
        {
            lock (_registrationGate)
            {
                CancellationTokenRegistration cancellationRegistration;
                Timer? timeoutTimer;

                lock (_owner._dataAvailableWaiterLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;

                    // Dispose may race the caller consuming the pending ValueTask. Complete it
                    // before tearing down its only wake-up sources, then detach the timer so the
                    // eventual GetResult cleanup cannot call Change on a disposed instance.
                    if (_owner._readWaiterActive)
                    {
                        TrySetSignal();
                    }

                    cancellationRegistration = _cancellationRegistration;
                    _cancellationRegistration = default;
                    timeoutTimer = _timeoutTimer;
                    _timeoutTimer = null;
                }

                cancellationRegistration.Dispose();
                timeoutTimer?.Dispose();
            }
        }
    }

    /// <summary>
    /// Cache-line-padded index to prevent false sharing between producer and consumer.
    /// The value sits 64 bytes into a 128-byte struct, so neither the fields laid out before it
    /// nor those after it can share its 64-byte cache line.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedIndex
    {
        [FieldOffset(64)]
        public long Value;
    }
}

/// <summary>Receives the items of <see cref="MpscFetchBuffer.TryDrain{TSink}"/> in order.</summary>
internal interface IFetchBufferDrainSink
{
    void Add(PendingFetchData item);
}
