using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;
using Dekaf.Diagnostics;
using Dekaf.Internal;

namespace Dekaf.Networking;

/// <summary>
/// Combines frames from concurrent writers on one plain-TCP connection into one gathered send.
/// </summary>
/// <remarks>
/// <para>
/// A writer that finds <see cref="_writeLock"/> free writes its own frame exactly as before. A
/// writer that finds it held queues its pre-serialized frame instead of waiting on the lock.
/// When the lock holder finishes, it hands the lock to one queued writer, which sends its own
/// frame together with every frame queued behind it in one <c>sendmsg</c>/<c>WSASend</c> call
/// and completes the others. Under contention N writers therefore share a few syscalls instead
/// of waking one after another for N separate sends.
/// </para>
/// <para>
/// A queued writer keeps ownership of its frame buffers and returns them itself once its wait
/// ends, whether the frame was sent, the send failed or the writer withdrew. Until the lock
/// holder claims a queued frame, the writer's cancellation token withdraws it with nothing
/// written, as cancelling a wait for the lock did. Once claimed, the frame is part of a send
/// that is never cancelled mid-frame, and the writer waits for that send to finish or fail;
/// the lock holder's own timeout handling bounds a stuck send by aborting the connection.
/// TLS connections and injected test streams keep the plain lock wait.
/// </para>
/// </remarks>
public sealed partial class KafkaConnection
{
    // Bounds one gathered send, the lock holder's own frame included, so a lock holder under
    // sustained contention hands the lock on instead of draining arrivals indefinitely.
    internal const int MaxCoalescedFrameWrites = 64;

    private readonly ConcurrentQueue<QueuedFrameWrite> _queuedFrameWrites = new();
    private readonly ConcurrentQueue<QueuedFrameWrite> _queuedFrameWritePool = new();
    // At least the number of entries in _queuedFrameWrites: incremented before Enqueue,
    // decremented after TryDequeue. Lets the uncontended release skip the queue.
    private int _queuedFrameWriteCount;
    // Touched only by the write-lock holder.
    private List<QueuedFrameWrite>? _coalescedFrameWriteBatch;
    private int _coalescedSendCount;
    private int _coalescedFrameCount;

    /// <summary>Gathered sends that carried at least one queued frame.</summary>
    internal int CoalescedSendCount => Volatile.Read(ref _coalescedSendCount);

    /// <summary>Queued frames written by another writer's gathered send.</summary>
    internal int CoalescedFrameCount => Volatile.Read(ref _coalescedFrameCount);

    internal int QueuedFrameWriteCount => Volatile.Read(ref _queuedFrameWriteCount);

    private bool CanCoalesceWrites => !_isTls && _socket is not null;

    private bool HasQueuedFrameWrites => Volatile.Read(ref _queuedFrameWriteCount) != 0;

    /// <summary>
    /// Takes <see cref="_writeLock"/> for <paramref name="frame"/>. Completes with true when the
    /// caller holds the lock and must write the frame, or with false when another writer's
    /// gathered send already wrote it. The caller keeps ownership of the frame buffers in every
    /// outcome, including a thrown cancellation or send failure.
    /// </summary>
    private ValueTask<bool> AcquireWriteLockOrQueueFrameAsync(
        QueuedFrame frame,
        Action? requestWriteStarted,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_writeLock.Wait(0, CancellationToken.None))
        {
            return new ValueTask<bool>(true);
        }

        return CanCoalesceWrites
            ? QueueFrameWriteAsync(frame, requestWriteStarted, cancellationToken)
            : WaitForWriteLockAsync(cancellationToken);
    }

    private async ValueTask<bool> WaitForWriteLockAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Queues the frame and returns the pooled entry's own <see cref="ValueTask{TResult}"/>, so
    /// a queued wait allocates no state machine. The entry releases the waiter's reference and
    /// the cancellation registration when that task's result is read.
    /// </summary>
    private ValueTask<bool> QueueFrameWriteAsync(
        QueuedFrame frame,
        Action? requestWriteStarted,
        CancellationToken cancellationToken)
    {
        if (!_queuedFrameWritePool.TryDequeue(out QueuedFrameWrite? entry))
        {
            entry = new QueuedFrameWrite(this);
        }

        // Registered before the entry is visible, so the registration is in place before any
        // holder can complete the entry and its result can be read.
        entry.Prepare(frame, requestWriteStarted, cancellationToken);
        Interlocked.Increment(ref _queuedFrameWriteCount);
        _queuedFrameWrites.Enqueue(entry);

        // The holder may have released the lock before it could see this entry; take it then.
        if (_writeLock.Wait(0, CancellationToken.None))
        {
            if (entry.TryClaimForOwner())
            {
                entry.ReleaseWaiterWithoutResult();
                return new ValueTask<bool>(true);
            }

            // A holder that ran before this writer took the lock already claimed the frame, or
            // the token withdrew it.
            ReleaseWriteLock();
        }

        return entry.AsValueTask();
    }

    private void ReleaseQueuedFrameWriteReference(QueuedFrameWrite entry)
    {
        if (entry.ReleaseReference())
        {
            _queuedFrameWritePool.Enqueue(entry);
        }
    }

    /// <summary>
    /// Releases <see cref="_writeLock"/>, or hands it straight to a queued writer. The handoff
    /// keeps the lock held, so the next gathered send starts without another writer slipping a
    /// lone frame in between. After a plain release the queue is checked once more: a writer
    /// that queued while the lock was being released may have tried the lock too early.
    /// </summary>
    private void ReleaseWriteLock()
    {
        while (true)
        {
            if (HasQueuedFrameWrites && TryHandOffWriteLock())
            {
                return;
            }

            SemaphoreHelper.ReleaseSafely(_writeLock);

            // Pairs with the Enqueue in QueueFrameWriteAsync, which precedes that writer's own
            // Wait(0): either it sees the released lock or this read sees its entry. The queue
            // is checked, not just the count: a writer counted but not yet enqueued takes the
            // lock itself after enqueueing, so retrying on the count alone would spin until a
            // preempted writer runs again. Monitor.Exit inside Release is only a release fence,
            // so the store-load ordering needs this full barrier.
            Interlocked.MemoryBarrier();
            if (!HasQueuedFrameWrites
                || _queuedFrameWrites.IsEmpty
                || !_writeLock.Wait(0, CancellationToken.None))
            {
                return;
            }
        }
    }

    private bool TryHandOffWriteLock()
    {
        while (_queuedFrameWrites.TryDequeue(out QueuedFrameWrite? entry))
        {
            Interlocked.Decrement(ref _queuedFrameWriteCount);
            bool claimed = entry.TryClaimForOwner();
            if (claimed)
            {
                entry.SignalOwner();
            }

            ReleaseQueuedFrameWriteReference(entry);
            if (claimed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes the lock holder's frame together with the frames queued behind it in one gathered
    /// send, completes the queued writers, then releases or hands on the lock. Like
    /// <see cref="WriteFrameHoldingLockAsync"/>, the socket write is not cancellable. Each frame's
    /// write-started callback runs just before the first socket call that carries the frame. A
    /// failure aborts the connection and fails every frame not yet completely written; frames
    /// that were completely written before it succeed, as they would have on their own.
    /// </summary>
    private async ValueTask WriteCoalescedFramesHoldingLockAsync(QueuedFrame ownFrame, Action? requestWriteStarted)
    {
        List<QueuedFrameWrite> batch = _coalescedFrameWriteBatch ??= new List<QueuedFrameWrite>(MaxCoalescedFrameWrites);
        SocketScatterGatherSender? sender = null;
        bool senderClaimed = false;
        Exception? failure = null;
        int ownSegmentCount = ownFrame.SegmentCount;
        // Pending segments completely sent so far; frames ending at or before it are written.
        int writtenSegmentEnd = 0;
        try
        {
            int segmentCount = ownSegmentCount;
            while (batch.Count < MaxCoalescedFrameWrites - 1
                && _queuedFrameWrites.TryDequeue(out QueuedFrameWrite? entry))
            {
                Interlocked.Decrement(ref _queuedFrameWriteCount);
                if (entry.TryClaimForWrite())
                {
                    batch.Add(entry);
                    segmentCount += entry.Frame.SegmentCount;
                    entry.EndSegment = segmentCount;
                }
                else
                {
                    // Withdrawn by its writer, or claimed by a writer that took the lock itself.
                    ReleaseQueuedFrameWriteReference(entry);
                }
            }

            Socket socket = _socket ?? throw new InvalidOperationException("Not connected");

            // A previous write may have faulted mid-frame; see WriteFrameHoldingLockAsync.
            if (Volatile.Read(ref _disposed) != 0
                || Interlocked.CompareExchange(
                    ref _scatterGatherSenderState,
                    ScatterGatherSenderActive,
                    ScatterGatherSenderIdle) != ScatterGatherSenderIdle)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            senderClaimed = true;
            sender = _scatterGatherSender ??= new SocketScatterGatherSender(segmentCount);
            sender.EnsurePendingSegmentCapacity(segmentCount);
            List<ArraySegment<byte>> pendingSegments = sender.PendingSegments;
            // The holder's frame goes first, then queued frames in queue order. Concurrent
            // writers on one connection never had a defined order between them.
            ownFrame.AddSegments(pendingSegments);
            for (int i = 0; i < batch.Count; i++)
            {
                batch[i].Frame.AddSegments(pendingSegments);
            }

            // The holder's frame starts at segment 0, so the first send always carries it.
            requestWriteStarted?.Invoke();
            int startedFrames = 0;
            sender.BeginPendingSend();
            while (sender.HasPendingSegments)
            {
                sender.LoadSendWindow();

                // A queued frame starts where the previous one ends. Signal it only once a send
                // window reaches it, so a failure before then leaves it provably unsent.
                int windowEnd = sender.SendWindowEndSegment;
                while (startedFrames < batch.Count
                    && (startedFrames == 0 ? ownSegmentCount : batch[startedFrames - 1].EndSegment) < windowEnd)
                {
                    batch[startedFrames].WriteStarted?.Invoke();
                    batch[startedFrames].Frame.Pending?.MarkWriteStarted();
                    startedFrames++;
                }

                int bytesSent = await sender.SendAsync(socket).ConfigureAwait(false);
                if (bytesSent <= 0)
                {
                    throw new IOException("Socket closed while writing a Kafka request frame.");
                }

                sender.ConsumeSentBytes(bytesSent);
                writtenSegmentEnd = sender.PendingSegmentIndex;
            }

            if (batch.Count > 0)
            {
                _coalescedSendCount++;
                _coalescedFrameCount += batch.Count;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            AbortConnection(DisconnectReason.IoError);

            // The holder's own frame went out whole before a later frame failed: its write
            // succeeded, as it would have without the queued frames behind it.
            if (writtenSegmentEnd < ownSegmentCount)
            {
                throw;
            }
        }
        finally
        {
            if (senderClaimed)
            {
                if (sender is not null)
                {
                    sender.Segments.Clear();
                    sender.PendingSegments.Clear();
                }

                if (Interlocked.CompareExchange(
                        ref _scatterGatherSenderState,
                        ScatterGatherSenderIdle,
                        ScatterGatherSenderActive) == ScatterGatherSenderDisposed)
                {
                    sender?.Dispose();
                }
            }

            ownFrame.Return();
            for (int i = 0; i < batch.Count; i++)
            {
                QueuedFrameWrite entry = batch[i];
                if (failure is null || entry.EndSegment <= writtenSegmentEnd)
                {
                    entry.SignalWritten();
                }
                else
                {
                    entry.SignalFailed(failure);
                }

                ReleaseQueuedFrameWriteReference(entry);
            }

            batch.Clear();
            ReleaseWriteLock();
        }
    }

    /// <summary>A pre-serialized frame: one contiguous pooled buffer or a segmented Produce frame.</summary>
    private readonly struct QueuedFrame
    {
        private readonly byte[]? _buffer;
        private readonly int _length;
        private readonly bool _clearBuffer;
        private readonly SegmentedFrame _segmented;

        private QueuedFrame(
            byte[]? buffer,
            int length,
            bool clearBuffer,
            SegmentedFrame segmented,
            PooledPendingRequest? pending)
        {
            Pending = pending;
            _buffer = buffer;
            _length = length;
            _clearBuffer = clearBuffer;
            _segmented = segmented;
        }

        public static QueuedFrame Contiguous(
            byte[] buffer,
            int length,
            bool clearBuffer,
            PooledPendingRequest? pending)
        {
            return new QueuedFrame(buffer, length, clearBuffer, default, pending);
        }

        public static QueuedFrame Segmented(SegmentedFrame frame, PooledPendingRequest? pending)
        {
            return new QueuedFrame(null, 0, false, frame, pending);
        }

        /// <summary>
        /// The request whose duration starts when this frame's write does, or null when it is not
        /// measured. Only the frame's own writer, or a lock holder that claimed the frame and so
        /// keeps that writer waiting, may use it: an abandoned write outlives the pooled request.
        /// </summary>
        public PooledPendingRequest? Pending
        {
            get;
        }

        public int SegmentCount => _buffer is null ? _segmented.SegmentCount : 1;

        public void AddSegments(List<ArraySegment<byte>> segments)
        {
            if (_buffer is not null)
            {
                segments.Add(new ArraySegment<byte>(_buffer, 0, _length));
                return;
            }

            for (int i = 0; i < _segmented.SegmentCount; i++)
            {
                segments.Add(_segmented.GetSegment(i));
            }
        }

        public void Return()
        {
            if (_buffer is not null)
            {
                DekafPools.SerializationBuffers.Return(_buffer, clearArray: _clearBuffer);
            }
            else
            {
                _segmented.Return();
            }
        }
    }

    /// <summary>
    /// A frame waiting for the write-lock holder, pooled per connection. Two references keep it
    /// alive: the queue's, released by whoever dequeues it, and the waiting writer's, released
    /// after its wait ends. The last release returns it to the pool.
    /// </summary>
    private sealed class QueuedFrameWrite : IValueTaskSource<bool>
    {
        private const int StateQueued = 0;
        private const int StateOwner = 1;
        private const int StateWriting = 2;
        private const int StateWithdrawn = 3;

        private static readonly Action<object?> s_withdrawCallback = static state => ((QueuedFrameWrite)state!).TryWithdraw();

        private ManualResetValueTaskSourceCore<bool> _core = new()
        {
            RunContinuationsAsynchronously = true
        };
        private readonly KafkaConnection _connection;
        private int _state;
        private int _references;
        private CancellationToken _cancellationToken;
        private CancellationTokenRegistration _registration;

        public QueuedFrameWrite(KafkaConnection connection)
        {
            _connection = connection;
        }

        public QueuedFrame Frame
        {
            get; private set;
        }

        public Action? WriteStarted
        {
            get; private set;
        }

        /// <summary>
        /// Exclusive end of this frame in the gathered send's pending segments. Set and read only
        /// by the write-lock holder that claimed the frame.
        /// </summary>
        public int EndSegment
        {
            get; set;
        }

        public void Prepare(QueuedFrame frame, Action? writeStarted, CancellationToken cancellationToken)
        {
            _core.Reset();
            Frame = frame;
            WriteStarted = writeStarted;
            _cancellationToken = cancellationToken;
            _references = 2;
            Volatile.Write(ref _state, StateQueued);
            _registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_withdrawCallback, this)
                : default;
        }

        /// <summary>The waiter took the lock itself and never reads the task's result.</summary>
        public void ReleaseWaiterWithoutResult()
        {
            ReleaseWaiter();
        }

        private void ReleaseWaiter()
        {
            _registration.Dispose();
            _registration = default;
            _connection.ReleaseQueuedFrameWriteReference(this);
        }

        public ValueTask<bool> AsValueTask()
        {
            return new ValueTask<bool>(this, _core.Version);
        }

        /// <summary>The waiting writer now holds the lock and writes its own frame.</summary>
        public bool TryClaimForOwner()
        {
            return Interlocked.CompareExchange(ref _state, StateOwner, StateQueued) == StateQueued;
        }

        /// <summary>The lock holder sends this frame in its gathered send.</summary>
        public bool TryClaimForWrite()
        {
            return Interlocked.CompareExchange(ref _state, StateWriting, StateQueued) == StateQueued;
        }

        public void SignalOwner()
        {
            _core.SetResult(true);
        }

        public void SignalWritten()
        {
            _core.SetResult(false);
        }

        public void SignalFailed(Exception exception)
        {
            _core.SetException(exception);
        }

        private void TryWithdraw()
        {
            if (Interlocked.CompareExchange(ref _state, StateWithdrawn, StateQueued) == StateQueued)
            {
                _core.SetException(new OperationCanceledException(_cancellationToken));
            }
        }

        /// <summary>Returns true when this was the last reference and the entry can be pooled.</summary>
        public bool ReleaseReference()
        {
            if (Interlocked.Decrement(ref _references) != 0)
            {
                return false;
            }

            Frame = default;
            WriteStarted = null;
            _cancellationToken = default;
            return true;
        }

        public bool GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                ReleaseWaiter();
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }
    }
}
