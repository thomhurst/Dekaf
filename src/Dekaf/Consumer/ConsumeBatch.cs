using System.Collections;
using System.Runtime.CompilerServices;
using Dekaf.Errors;
using Dekaf.Serialization;

namespace Dekaf.Consumer;

internal sealed class BatchIterationEpoch
{
    // Seqlock: even versions are stable; odd versions mean assignment/revocation state
    // is being published and must not be adopted by a batch iterator.
    private readonly object _publicationLock = new();
    public int Version;
    // One-read hot-path marker. Cleared only after ConsumeOne applies every change from
    // a stable epoch, so validating one partition cannot hide a change for another.
    public int ConsumeOneDeliveryChangesPending;
    // Set only when a batch iterator stops before reading because its partition paused.
    // Batch completion probes once to distinguish a remaining record from exhaustion.
    public int BatchExhaustionProbePending;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Invalidate()
    {
        lock (_publicationLock)
        {
            Volatile.Write(ref ConsumeOneDeliveryChangesPending, 1);
            Interlocked.Add(ref Version, 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginPublication()
    {
        Monitor.Enter(_publicationLock);
        Volatile.Write(ref ConsumeOneDeliveryChangesPending, 1);
        // Snapshot delivery can reserve the odd epoch without entering this monitor.
        // Wait until that tiny position-publication section completes, then claim the
        // epoch with CAS so publication cannot overlap it.
        var spin = new SpinWait();
        while (true)
        {
            int version = Volatile.Read(ref Version);
            if ((version & 1) == 0
                && Interlocked.CompareExchange(ref Version, version + 1, version) == version)
            {
                return;
            }

            spin.SpinOnce();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndPublication()
    {
        Interlocked.Increment(ref Version);
        Monitor.Exit(_publicationLock);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryBeginSnapshotDelivery(int expectedVersion)
    {
        return (expectedVersion & 1) == 0
        && Interlocked.CompareExchange(
            ref Version,
            expectedVersion + 1,
            expectedVersion) == expectedVersion;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EndSnapshotDelivery(int deliveryVersion)
    {
        int stableVersion = deliveryVersion + 2;
        Volatile.Write(ref Version, stableVersion);
        return stableVersion;
    }

    public int CaptureStableVersion()
    {
        var spin = new SpinWait();
        while (true)
        {
            int version = Volatile.Read(ref Version);
            if ((version & 1) == 0)
            {
                return version;
            }

            spin.SpinOnce();
        }
    }

    public bool TryAcknowledgeConsumeOneDeliveryChanges(int expectedVersion)
    {
        lock (_publicationLock)
        {
            if (Version != expectedVersion)
            {
                return false;
            }

            Volatile.Write(ref ConsumeOneDeliveryChangesPending, 0);
            return true;
        }
    }
}

internal enum BatchIterationStatus : byte
{
    Continue,
    Paused,
    Stopped
}

internal delegate BatchIterationStatus BatchIterationContinuation(TopicPartition partition);

internal readonly struct BatchIterationGuard
{
    // Keep references together to avoid padding between the reference fields.
    private readonly BatchIterationEpoch? _epoch;
    private readonly BatchIterationContinuation? _getStatus;
    private readonly int _capturedVersion;

    public BatchIterationGuard(BatchIterationEpoch? epoch, int capturedVersion,
        BatchIterationContinuation? getStatus = null)
    {
        _epoch = epoch;
        _getStatus = getStatus;
        _capturedVersion = capturedVersion;
    }

    public int CapturedVersion => _capturedVersion;

    public bool CanStart(TopicPartition partition, ref int observedVersion)
    {
        if (_epoch is null)
        {
            return _getStatus is null || _getStatus(partition) == BatchIterationStatus.Continue;
        }

        if (_getStatus is null)
        {
            int currentVersion = Volatile.Read(ref _epoch.Version);
            return (currentVersion & 1) == 0 && currentVersion == observedVersion;
        }

        var spin = new SpinWait();
        while (true)
        {
            int currentVersion = Volatile.Read(ref _epoch.Version);
            if ((currentVersion & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            BatchIterationStatus status = _getStatus(partition);
            if (status != BatchIterationStatus.Continue)
            {
                if (status == BatchIterationStatus.Paused)
                {
                    Volatile.Write(ref _epoch.BatchExhaustionProbePending, 1);
                }

                return false;
            }

            if (Volatile.Read(ref _epoch.Version) == currentVersion)
            {
                observedVersion = currentVersion;
                return true;
            }
        }
    }

    /// <summary>
    /// Whether the batch may deliver the partition's next record. Per record, only an unchanged
    /// stable (even) version is checked inline: equality proves no writer ran since it was
    /// observed. A guard with neither epoch nor status callback (an unguarded batch) also returns inline.
    /// A change, a writer in progress or a status callback without an epoch takes the outlined loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCurrent(TopicPartition partition, ref int observedVersion)
    {
        if (_epoch is null)
        {
            if (_getStatus is null)
            {
                return true;
            }
        }
        else if ((observedVersion & 1) == 0 && Volatile.Read(ref _epoch.Version) == observedVersion)
        {
            return true;
        }

        // The slow path gets a copy: passing the caller's field by reference to a call that is
        // not inlined address-exposes the whole enumerator struct and stops its promotion.
        int version = observedVersion;
        bool isCurrent = IsCurrentSlow(partition, ref version);
        observedVersion = version;
        return isCurrent;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsCurrentSlow(TopicPartition partition, ref int observedVersion)
    {
        if (_epoch is null)
        {
            return _getStatus is null || _getStatus(partition) == BatchIterationStatus.Continue;
        }

        var spin = new SpinWait();
        while (true)
        {
            int currentVersion = Volatile.Read(ref _epoch.Version);
            if ((currentVersion & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            if (currentVersion == observedVersion)
            {
                return true;
            }

            BatchIterationStatus status = _getStatus?.Invoke(partition) ?? BatchIterationStatus.Stopped;
            if (status != BatchIterationStatus.Continue)
            {
                if (status == BatchIterationStatus.Paused)
                {
                    Volatile.Write(ref _epoch.BatchExhaustionProbePending, 1);
                }

                return false;
            }

            if (Volatile.Read(ref _epoch.Version) == currentVersion)
            {
                observedVersion = currentVersion;
                return true;
            }
        }
    }

    /// <summary>
    /// Whether a record read after <see cref="IsCurrent"/> may still be delivered. Per record, only
    /// the unchanged version is checked inline, as in <see cref="IsCurrent"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BatchIterationStatus GetStatusAfterRead(TopicPartition partition, ref int observedVersion)
    {
        if (_epoch is null)
        {
            if (_getStatus is null)
            {
                return BatchIterationStatus.Continue;
            }
        }
        else if ((observedVersion & 1) == 0 && Volatile.Read(ref _epoch.Version) == observedVersion)
        {
            return BatchIterationStatus.Continue;
        }

        // A copy for the same reason as in IsCurrent.
        int version = observedVersion;
        BatchIterationStatus status = GetStatusAfterReadSlow(partition, ref version);
        observedVersion = version;
        return status;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private BatchIterationStatus GetStatusAfterReadSlow(TopicPartition partition, ref int observedVersion)
    {
        if (_epoch is null)
        {
            return _getStatus?.Invoke(partition) ?? BatchIterationStatus.Continue;
        }

        var spin = new SpinWait();
        while (true)
        {
            int currentVersion = Volatile.Read(ref _epoch.Version);
            if ((currentVersion & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            if (currentVersion == observedVersion)
            {
                return BatchIterationStatus.Continue;
            }

            BatchIterationStatus status = _getStatus?.Invoke(partition) ?? BatchIterationStatus.Stopped;
            if (Volatile.Read(ref _epoch.Version) == currentVersion)
            {
                if (status == BatchIterationStatus.Continue)
                {
                    observedVersion = currentVersion;
                }

                return status;
            }
        }
    }
}

// The batch iterator's OnConsume interceptor chain. Takes the result by reference so the
// per-record call does not copy the whole result struct.
internal delegate ConsumeResult<TKey, TValue> ConsumeResultTransform<TKey, TValue>(
    in ConsumeResult<TKey, TValue> result);

/// <summary>
/// Represents a batch of consume results from a single partition fetch response.
/// Records within the batch are iterated synchronously, eliminating async state machine
/// overhead per message. Typically contains ~1000 messages per batch.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed class ConsumeBatch<TKey, TValue> : IEnumerable<ConsumeResult<TKey, TValue>>
{
    private const int MaxRejectedRecordsPerBatch = 64;

    private readonly PendingFetchData _pendingFetchData;
    private readonly IDeserializer<TKey>? _keyDeserializer;
    private readonly IDeserializer<TValue>? _valueDeserializer;
    private readonly bool _usesRawValues;
    private readonly bool _usesBuiltInDeserializers;
    private readonly bool _ignoresKeys;
    private readonly bool _hasRecordHeaderDeserializers;
    private readonly RecordHeaderRoutingPlan? _recordHeaderRoutingPlan;
    private readonly Headers? _recordHeaderDeserializationHeaders;
    private readonly BatchIterationGuard _iterationGuard;
    private readonly Action<PendingFetchData, long, int>? _storeOffsetOnDelivery;
    private readonly Action<PendingFetchData, long>? _rewindAfterDeliveryFailure;
    private readonly IConsumerRecordFilter? _recordFilter;
    private readonly Func<bool>? _tryRecordPollFast;
    private readonly ConsumeResultTransform<TKey, TValue>? _onConsume;
    private readonly bool _useFastPath;
    private readonly int _maxRecords;
    private long _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ConsumeBatch(PendingFetchData pendingFetchData,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer,
        BatchIterationGuard iterationGuard = default,
        Action<PendingFetchData, long, int>? storeOffsetOnDelivery = null,
        int maxRecords = int.MaxValue,
        Action<PendingFetchData, long>? rewindAfterDeliveryFailure = null,
        IConsumerRecordFilter? recordFilter = null,
        RecordHeaderRoutingPlan? recordHeaderRoutingPlan = null,
        Func<bool>? tryRecordPollFast = null,
        ConsumeResultTransform<TKey, TValue>? onConsume = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        _pendingFetchData = pendingFetchData;
        _keyDeserializer = keyDeserializer;
        _valueDeserializer = valueDeserializer;
        // Resolve built-in selection once per batch; custom deserializers keep
        // their normal per-record call and SerializationContext behavior.
        _usesRawValues = typeof(TValue) == typeof(ReadOnlyMemory<byte>)
            && ReferenceEquals(valueDeserializer, Serializers.RawBytes);
        _ignoresKeys = keyDeserializer is null
            || typeof(TKey) == typeof(Ignore) && ReferenceEquals(keyDeserializer, Serializers.Ignore);
        _usesBuiltInDeserializers = BuiltInDeserializerFastPath.IsBuiltIn(keyDeserializer)
                                    && BuiltInDeserializerFastPath.IsBuiltIn(valueDeserializer);
        _iterationGuard = iterationGuard;
        pendingFetchData.BeginCheckpointWindow(this);
        _storeOffsetOnDelivery = storeOffsetOnDelivery;
        // Capture the bound while the fetch is valid. Routing may run after an
        // assignment change has invalidated and released the borrowed fetch.
        _maxRecords = pendingFetchData.GetMaximumRecordCount(maxRecords);
        _rewindAfterDeliveryFailure = rewindAfterDeliveryFailure;
        _recordFilter = recordFilter;
        _tryRecordPollFast = tryRecordPollFast;
        _onConsume = onConsume;
        _recordHeaderRoutingPlan = recordHeaderRoutingPlan
                                   ?? RecordHeaderRoutingPlan.Create(
                                       keyDeserializer,
                                       valueDeserializer);
        _hasRecordHeaderDeserializers = _recordHeaderRoutingPlan is not null;
        _useFastPath = recordFilter is null && !_hasRecordHeaderDeserializers && onConsume is null;
        _recordHeaderDeserializationHeaders =
            _recordHeaderRoutingPlan?.NeedsMaterializedHeaders is true
                ? new Headers(2)
                : null;
        if (_recordHeaderRoutingPlan is not null)
        {
            pendingFetchData.ConfigureHeaderRouting(_recordHeaderRoutingPlan);
        }
    }

    /// <summary>
    /// The topic this batch was fetched from.
    /// </summary>
    public string Topic => _pendingFetchData.Topic;

    /// <summary>
    /// The partition this batch was fetched from.
    /// </summary>
    public int Partition => _pendingFetchData.PartitionIndex;

    /// <summary>
    /// The topic-partition this batch was fetched from.
    /// </summary>
    public TopicPartition TopicPartition => _pendingFetchData.TopicPartition;

    /// <summary>
    /// Gets the number of messages yielded from this batch after enumeration.
    /// This value is only accurate after the batch has been fully enumerated.
    /// </summary>
    public long Count => _count;

    internal int MaximumRecordCount => _maxRecords;

    /// <summary>
    /// Captures the next consumed offset and its leader epoch for this batch window.
    /// Returns false before any progress, or after seek, revocation, disposal, or advancing
    /// the outer batch enumerator. A paused partition retains its consumed checkpoint.
    /// </summary>
    /// <remarks>
    /// Partial enumeration covers only delivered or deliberately filtered records. Fully
    /// traversing the window also includes trailing control, aborted, and compacted offsets.
    /// MaxPollRecords never includes a buffered, undisclosed record. Empty/control-only
    /// progress becomes available after enumeration; an EOF notification alone is not progress.
    /// The returned value owns no pooled storage and remains valid after this batch expires.
    /// Capture it before requesting another batch and commit only after processing succeeds.
    /// Calling this method neither stores nor commits offsets and does not prove processing.
    /// </remarks>
    /// <param name="checkpoint">A value snapshot suitable for explicit or transactional offset commits.</param>
    /// <returns>Whether this window has a checkpoint that can currently be captured.</returns>
    public bool TryGetNextOffset(out TopicPartitionOffset checkpoint)
    {
        return BatchCheckpointAccess.TryGetNextOffset(_pendingFetchData, _iterationGuard, this, out checkpoint);
    }

    /// <summary>
    /// Indicates whether this zero-record batch marks the current end offset of its partition.
    /// Emitted only when partition EOF reporting is enabled.
    /// </summary>
    public bool IsPartitionEof => _pendingFetchData.IsPartitionEof;

    /// <summary>
    /// Gets the partition end offset for an EOF batch, or <see langword="null"/> for a data batch.
    /// </summary>
    public long? PartitionEofOffset => _pendingFetchData.PartitionEofOffset;

    /// <summary>
    /// Returns a struct enumerator that avoids boxing allocation.
    /// </summary>
    public Enumerator GetEnumerator()
    {
        return new Enumerator(this);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowAfterDeserializationFailure(PendingFetchData pending, long offset, Exception exception)
    {
        if (exception is not OperationCanceledException)
        {
            ref readonly Protocol.Records.Record record = ref pending.CurrentRecord;
            exception = ConsumeResult<TKey, TValue>.CreateDeserializationException(
                ConsumeResult<TKey, TValue>.LastDeserializationOrigin,
                pending.Topic,
                pending.PartitionIndex,
                offset,
                pending.GetRecordTimestamp(record.TimestampDelta),
                pending.CurrentTimestampType,
                record.Key,
                record.IsKeyNull,
                record.Value,
                record.IsValueNull,
                headers: null,
                record.Headers,
                record.HeaderCount,
                exception);
        }

        _rewindAfterDeliveryFailure?.Invoke(pending, offset);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
    }

    IEnumerator<ConsumeResult<TKey, TValue>> IEnumerable<ConsumeResult<TKey, TValue>>.GetEnumerator()
    {
        return GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    /// <summary>
    /// Struct enumerator for zero-allocation foreach over batch records.
    /// Each <see cref="MoveNext"/> call advances the underlying <see cref="PendingFetchData"/>
    /// and constructs a <see cref="ConsumeResult{TKey, TValue}"/> with eager deserialization.
    /// </summary>
    public struct Enumerator : IEnumerator<ConsumeResult<TKey, TValue>>
    {
        private readonly ConsumeBatch<TKey, TValue> _batch;
        private bool _canContinue;
        private int _observedVersion;
        private int _recordsExamined;
        private int _rejectedRecordsExamined;
        private bool _hasYieldedResult;

        internal Enumerator(ConsumeBatch<TKey, TValue> batch)
        {
            _batch = batch;
            _observedVersion = batch._iterationGuard.CapturedVersion;
            _canContinue = batch._iterationGuard.CanStart(
                batch._pendingFetchData.TopicPartition,
                ref _observedVersion);
            _recordsExamined = 0;
            _rejectedRecordsExamined = 0;
            _hasYieldedResult = batch._count != 0;
            Current = default!;
        }

        /// <summary>
        /// Gets the current consume result.
        /// </summary>
        public ConsumeResult<TKey, TValue> Current
        {
            readonly get; private set;
        }

        readonly object IEnumerator.Current => Current;

        /// <summary>
        /// Advances to the next record, constructing a <see cref="ConsumeResult{TKey, TValue}"/>
        /// with eager deserialization. This mirrors the per-record logic in
        /// <c>KafkaConsumer.ConsumeAsync</c>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            PendingFetchData pending = _batch._pendingFetchData;

            if (!_canContinue)
            {
                return false;
            }

            return _batch._useFastPath
                ? MoveNextFast(pending)
                : MoveNextFilteredOrRouted(pending);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MoveNextFast(PendingFetchData pending)
        {
            if (!_batch._iterationGuard.IsCurrent(pending.TopicPartition, ref _observedVersion))
            {
                _canContinue = false;
                return false;
            }

            if (_recordsExamined >= _batch._maxRecords)
            {
                pending.TryBufferNext();
                _canContinue = false;
                return false;
            }

            if (!pending.MoveNext())
            {
                _canContinue = false;
                return false;
            }

            // `record` references pooled batch storage; every read below happens in
            // constructor-argument evaluation, before the ctor body runs user
            // deserializers. Do not touch `record` after the constructor call.
            ref readonly Protocol.Records.Record record = ref pending.CurrentRecord;

            long offset = pending.CurrentBaseOffset + record.OffsetDelta;
            long timestampMs = pending.GetRecordTimestamp(record.TimestampDelta);

            TimestampType timestampType = pending.CurrentTimestampType;

            int messageBytes = (record.IsKeyNull ? 0 : record.Key.Length) +
                               (record.IsValueNull ? 0 : record.Value.Length);

            try
            {
                // Built-in deserializers ignore SerializationContext, so they decode inline. Input
                // they reject (a short integer) falls through to the deserializer itself, which
                // throws with its key or value origin and rewinds like any other failure.
                if (_batch._usesBuiltInDeserializers
                    && BuiltInDeserializerFastPath.TryDeserializeKey(record.Key, record.IsKeyNull, out TKey? key)
                    && BuiltInDeserializerFastPath.TryDeserialize(
                        record.IsValueNull ? ReadOnlyMemory<byte>.Empty : record.Value,
                        out TValue value))
                {
                    Current = new ConsumeResult<TKey, TValue>(pending.Topic, pending.PartitionIndex,
                        offset, key, value, record.Headers, record.HeaderCount, pending, timestampMs,
                        timestampType,
                        pending.CurrentPartitionLeaderEpoch >= 0 ? pending.CurrentPartitionLeaderEpoch : null,
                        isKeyNull: record.IsKeyNull);
                }
                else if (_batch._usesRawValues && (record.IsKeyNull || _batch._ignoresKeys))
                {
                    ReadOnlyMemory<byte> rawValue = record.IsValueNull ? ReadOnlyMemory<byte>.Empty : record.Value;
                    Current = new ConsumeResult<TKey, TValue>(pending.Topic, pending.PartitionIndex,
                        offset, default, Unsafe.As<ReadOnlyMemory<byte>, TValue>(ref rawValue),
                        record.Headers, record.HeaderCount, pending, timestampMs, timestampType,
                        pending.CurrentPartitionLeaderEpoch >= 0 ? pending.CurrentPartitionLeaderEpoch : null,
                        isKeyNull: record.IsKeyNull);
                }
                else
                {
                    Current = new ConsumeResult<TKey, TValue>(
                        topic: pending.Topic,
                        partition: pending.PartitionIndex,
                        offset: offset,
                        keyData: record.Key,
                        isKeyNull: record.IsKeyNull,
                        valueData: record.Value,
                        isValueNull: record.IsValueNull,
                        pooledHeaders: record.Headers,
                        pooledHeaderCount: record.HeaderCount,
                        headerOwner: pending,
                        timestampMs: timestampMs,
                        timestampType: timestampType,
                        leaderEpoch: pending.CurrentPartitionLeaderEpoch >= 0 ? pending.CurrentPartitionLeaderEpoch : null,
                        keyDeserializer: _batch._keyDeserializer,
                        valueDeserializer: _batch._valueDeserializer);
                }
            }
            catch (Exception ex)
            {
                _canContinue = false;
                _batch.ThrowAfterDeserializationFailure(pending, offset, ex);
                return false;
            }

            BatchIterationStatus iterationStatus = _batch._iterationGuard.GetStatusAfterRead(
                pending.TopicPartition,
                ref _observedVersion);
            if (iterationStatus != BatchIterationStatus.Continue)
            {
                _canContinue = false;
                if (iterationStatus == BatchIterationStatus.Paused)
                {
                    pending.BufferCurrentForRedelivery();
                }

                return false;
            }

            pending.TrackConsumed(offset, messageBytes);
            _batch._storeOffsetOnDelivery?.Invoke(
                pending,
                offset + 1,
                pending.LastYieldedLeaderEpoch);
            _recordsExamined++;
            _batch._count++;

            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool MoveNextFilteredOrRouted(PendingFetchData pending)
        {
            while (true)
            {
                if (!_batch._iterationGuard.IsCurrent(pending.TopicPartition, ref _observedVersion))
                {
                    _canContinue = false;
                    return false;
                }

                if (_recordsExamined >= _batch._maxRecords)
                {
                    pending.TryBufferNext();
                    _canContinue = false;
                    return false;
                }

                if (!pending.MoveNext())
                {
                    _canContinue = false;
                    return false;
                }

                ref readonly Protocol.Records.Record record = ref pending.CurrentRecord;
                long offset = pending.CurrentBaseOffset + record.OffsetDelta;
                long timestampMs = pending.GetRecordTimestamp(record.TimestampDelta);
                TimestampType timestampType = pending.CurrentTimestampType;
                int? leaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0
                    ? (int?)pending.CurrentPartitionLeaderEpoch
                    : null;
                ReadOnlyMemory<byte> keyData = record.Key;
                ReadOnlyMemory<byte> valueData = record.Value;
                bool isKeyNull = record.IsKeyNull;
                bool isValueNull = record.IsValueNull;
                Header[]? pooledHeaders = record.Headers;
                int pooledHeaderCount = record.HeaderCount;
                RecordHeaderRoutingLookup headerRouting = record.CreateHeaderRoutingLookup(
                    _batch._recordHeaderRoutingPlan);
                int messageBytes = (isKeyNull ? 0 : keyData.Length) +
                                   (isValueNull ? 0 : valueData.Length);

                if (_batch._recordFilter is { } filter)
                {
                    bool shouldDeserialize;
                    using PendingFetchData.RetentionLease retention = pending.RetainForIteration();
                    try
                    {
                        var context = new ConsumerRecordFilterContext(
                            pending.Topic,
                            pending.PartitionIndex,
                            offset,
                            timestampMs,
                            timestampType,
                            leaderEpoch,
                            keyData,
                            isKeyNull,
                            valueData,
                            isValueNull,
                            pooledHeaders.AsSpan(0, pooledHeaderCount));
                        shouldDeserialize = filter.ShouldDeserialize(in context);
                    }
                    // lgtm[cs/catch-of-all-exceptions] Arbitrary user filter failures must rewind.
                    catch
                    {
                        _canContinue = false;
                        _batch._rewindAfterDeliveryFailure?.Invoke(pending, offset);
                        throw;
                    }

                    BatchIterationStatus filterIterationStatus = _batch._iterationGuard.GetStatusAfterRead(
                        pending.TopicPartition,
                        ref _observedVersion);
                    if (filterIterationStatus != BatchIterationStatus.Continue)
                    {
                        _canContinue = false;
                        if (filterIterationStatus == BatchIterationStatus.Paused)
                        {
                            pending.BufferCurrentForRedelivery();
                        }

                        return false;
                    }

                    if (!shouldDeserialize)
                    {
                        if (!CompleteRecord(pending, offset, messageBytes, proveProcessed: true))
                        {
                            return false;
                        }

                        if (++_rejectedRecordsExamined >= MaxRejectedRecordsPerBatch)
                        {
                            _rejectedRecordsExamined = 0;
                            // Refresh inline when the coordinator can prove the current poll
                            // generation is healthy. Expired/slow-path states end the batch so
                            // the outer async iterator can run RecordPollAsync.
                            if (_batch._tryRecordPollFast is null
                                || !_batch._tryRecordPollFast())
                            {
                                _canContinue = false;
                                return false;
                            }
                        }

                        continue;
                    }
                }

                try
                {
                    Current = _batch._hasRecordHeaderDeserializers
                        ? ConsumeResult<TKey, TValue>.CreateWithHeaderRouting(
                            pending.Topic,
                            pending.PartitionIndex,
                            offset,
                            keyData,
                            isKeyNull,
                            valueData,
                            isValueNull,
                            pooledHeaders,
                            pooledHeaderCount,
                            in headerRouting,
                            pending,
                            timestampMs,
                            timestampType,
                            leaderEpoch,
                            _batch._recordHeaderDeserializationHeaders,
                            _batch._keyDeserializer,
                            _batch._valueDeserializer)
                        : new ConsumeResult<TKey, TValue>(
                            topic: pending.Topic,
                            partition: pending.PartitionIndex,
                            offset: offset,
                            keyData: keyData,
                            isKeyNull: isKeyNull,
                            valueData: valueData,
                            isValueNull: isValueNull,
                            pooledHeaders: pooledHeaders,
                            pooledHeaderCount: pooledHeaderCount,
                            headerOwner: pending,
                            timestampMs: timestampMs,
                            timestampType: timestampType,
                            leaderEpoch: leaderEpoch,
                            keyDeserializer: _batch._keyDeserializer,
                            valueDeserializer: _batch._valueDeserializer);
                }
                catch (Exception ex)
                {
                    _canContinue = false;
                    _batch.ThrowAfterDeserializationFailure(pending, offset, ex);
                    return false;
                }

                if (_batch._onConsume is { } onConsume)
                {
                    if (!CanDeliverRecord(pending))
                    {
                        return false;
                    }

                    ConsumeResult<TKey, TValue> original = Current;
                    Current = onConsume(in original).WithBrokerIdentityFrom(in original);
                    if (!CompleteRecord(pending, offset, messageBytes, proveProcessed: false))
                    {
                        return false;
                    }
                }
                else if (!CompleteRecord(pending, offset, messageBytes, proveProcessed: false))
                {
                    return false;
                }

                _hasYieldedResult = true;
                _batch._count++;
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CompleteRecord(
            PendingFetchData pending,
            long offset,
            int messageBytes,
            bool proveProcessed)
        {
            if (!CanDeliverRecord(pending))
            {
                return false;
            }

            pending.TrackConsumed(offset, messageBytes);
            if (proveProcessed && !_hasYieldedResult)
            {
                pending.MarkYieldedProcessed();
            }

            _batch._storeOffsetOnDelivery?.Invoke(
                pending,
                offset + 1,
                pending.LastYieldedLeaderEpoch);
            _recordsExamined++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanDeliverRecord(PendingFetchData pending)
        {
            BatchIterationStatus iterationStatus = _batch._iterationGuard.GetStatusAfterRead(
                pending.TopicPartition,
                ref _observedVersion);
            if (iterationStatus != BatchIterationStatus.Continue)
            {
                _canContinue = false;
                if (iterationStatus == BatchIterationStatus.Paused)
                {
                    pending.BufferCurrentForRedelivery();
                }

                return false;
            }

            return true;
        }

        public readonly void Reset()
        {
            throw new NotSupportedException();
        }

        public readonly void Dispose()
        {
        }
    }
}
