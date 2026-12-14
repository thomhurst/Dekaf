using System.Runtime.ExceptionServices;

namespace Dekaf.Consumer;

public sealed partial class KafkaConsumer<TKey, TValue>
{
    /// <summary>
    /// Enumerator over <see cref="ConsumeAsyncCore{TRecordFilterMode, TRecordHeaderMode, TProofMode}"/>
    /// that delivers the next record of the current fetch without resuming the async iterator.
    /// </summary>
    /// <remarks>
    /// Resuming a compiler-generated async iterator costs a builder round trip, an execution context
    /// save and restore, and a copy of the yielded result on every record. While the iterator is
    /// suspended at its per-record yield with synchronous deserializers, it arms this enumerator with
    /// the fetch it is reading. <see cref="MoveNextAsync"/> then does the iterator's post-yield work and
    /// reads the next record itself, so a steady-state record completes synchronously. Anything else
    /// (a buffer clear, a due poll refresh, a filtered or final record, or an exception) resumes the
    /// iterator, which picks up the step the fast path stopped at.
    /// </remarks>
    private sealed class ConsumeAsyncEnumerator<TRecordFilterMode, TRecordHeaderMode, TProofMode>(
        KafkaConsumer<TKey, TValue> consumer,
        CancellationToken sourceToken)
        : IAsyncEnumerable<ConsumeResult<TKey, TValue>>, IAsyncEnumerator<ConsumeResult<TKey, TValue>>
        where TRecordFilterMode : struct
        where TRecordHeaderMode : struct
        where TProofMode : struct
    {
        /// <summary>The iterator's per-record state, shared with the fast path.</summary>
        internal ConsumeAsyncRecordState RecordState;

        /// <summary>Set when the fast path read a record that the iterator must finish.</summary>
        internal bool HasHandoff;

        /// <summary>The step the fast path read; valid while <see cref="HasHandoff"/> is set.</summary>
        internal ConsumeAsyncRecordStep HandoffStep;

        private IAsyncEnumerator<ConsumeResult<TKey, TValue>>? _inner;
        private PendingFetchData? _pending;
        private ExceptionDispatchInfo? _handoffException;
        private ConsumeResult<TKey, TValue> _current;
        private int _pendingFetchesVersion;
        private int _recordsUntilPollRefresh;
        private bool _armed;
        private bool _currentIsFast;

        public ConsumeResult<TKey, TValue> Current => _currentIsFast ? _current : _inner!.Current;

        public IAsyncEnumerator<ConsumeResult<TKey, TValue>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            ConsumeAsyncEnumerator<TRecordFilterMode, TRecordHeaderMode, TProofMode> enumerator = _inner is null
                ? this
                : new ConsumeAsyncEnumerator<TRecordFilterMode, TRecordHeaderMode, TProofMode>(consumer, sourceToken);
            enumerator._inner = consumer
                .ConsumeAsyncCore<TRecordFilterMode, TRecordHeaderMode, TProofMode>(enumerator, sourceToken)
                .GetAsyncEnumerator(cancellationToken);
            return enumerator;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            if (_armed && TryMoveNextSynchronously())
            {
                return new ValueTask<bool>(true);
            }

            _currentIsFast = false;
            return _inner!.MoveNextAsync();
        }

        public ValueTask DisposeAsync()
        {
            _armed = false;
            _pending = null;
            _currentIsFast = false;
            _current = default!;
            return _inner?.DisposeAsync() ?? default;
        }

        /// <summary>
        /// Called by the iterator just before it yields a record read with synchronous deserializers.
        /// </summary>
        internal void Arm(PendingFetchData pending, int pendingFetchesVersion, int recordsUntilPollRefresh)
        {
            _pending = pending;
            _pendingFetchesVersion = pendingFetchesVersion;
            _recordsUntilPollRefresh = recordsUntilPollRefresh;
            _armed = true;
        }

        /// <summary>
        /// Called by the iterator when it resumes after an armed yield, and only then: the countdown
        /// it returns is the one <see cref="Arm"/> stored. <see cref="HasHandoff"/> is only set while
        /// armed, so the iterator reads it straight after this call. Returns the poll refresh
        /// countdown after the records the fast path delivered, and rethrows a fast-path failure
        /// inside the iterator so its cleanup runs exactly as for a failure it hit itself.
        /// </summary>
        internal int Disarm()
        {
            _armed = false;
            _pending = null;
            if (_handoffException is { } failure)
            {
                _handoffException = null;
                failure.Throw();
            }

            return _recordsUntilPollRefresh;
        }

        /// <summary>
        /// Mirrors the iterator's post-yield work and next-record read. Returns false without
        /// changing any state when the iterator must do the post-yield work itself.
        /// </summary>
        private bool TryMoveNextSynchronously()
        {
            KafkaConsumer<TKey, TValue> owner = consumer;
            PendingFetchData pending = _pending!;

            // User code at the yield point may have cleared the buffer, and the countdown may be
            // due a poll refresh. A queued rebalance also needs the iterator's foreground poll,
            // even if the current partition is retained.
            if (Volatile.Read(ref owner._pendingFetchesVersion) != _pendingFetchesVersion
                || _recordsUntilPollRefresh == 1
                || owner._coordinator is { HasCallbacksForPoll: true })
            {
                return false;
            }

            // The caller asked for the next record, which proves the one yielded before it.
            if (typeof(TProofMode) == typeof(RecordProofMode))
            {
                pending.MarkYieldedProcessed();
            }
            else
            {
                RecordState.HasUnprovenBufferedRecords = pending.ProvenOffset != pending.LastYieldedOffset;
            }

            _recordsUntilPollRefresh--;

            ConsumeAsyncRecordStep step;
            try
            {
                step = owner.ConsumeNextRecordSynchronously<TRecordFilterMode, TRecordHeaderMode, TProofMode>(
                    pending,
                    ref RecordState,
                    out _current);
            }
            catch (Exception ex)
            {
                _handoffException = ExceptionDispatchInfo.Capture(ex);
                return false;
            }

            if (step == ConsumeAsyncRecordStep.Deliver)
            {
                _currentIsFast = true;
                return true;
            }

            HandoffStep = step;
            HasHandoff = true;
            return false;
        }
    }
}
