using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.ShareConsumer;

/// <summary>A header whose UTF-8 key and value borrow the enclosing batch's storage.</summary>
/// <remarks>Read or copy both fields before disposing the batch or advancing its polling iterator.</remarks>
public readonly record struct ShareBatchHeader(
    ReadOnlyMemory<byte> KeyUtf8, ReadOnlyMemory<byte> Value, bool IsValueNull);

/// <summary>A synchronous, allocation-free view of a batch record's headers.</summary>
/// <remarks>The view, its enumerators, and their memory slices share the enclosing batch's lifetime.</remarks>
public readonly struct ShareBatchHeaders
{
    private readonly ReadOnlyMemory<byte> _bytes;
    /// <summary>Gets the number of headers, including duplicate keys.</summary>
    public int Count
    {
        get;
    }

    internal ShareBatchHeaders(ReadOnlyMemory<byte> bytes, int count)
    {
        _bytes = bytes;
        Count = count;
    }

    /// <summary>Returns a struct enumerator over headers in wire order.</summary>
    public Enumerator GetEnumerator()
    {
        return new(_bytes, Count);
    }

    /// <summary>Enumerates borrowed header fields without decoding UTF-8 keys.</summary>
    public struct Enumerator
    {
        private readonly ReadOnlyMemory<byte> _bytes;
        private int _position;
        private int _remaining;
        internal Enumerator(ReadOnlyMemory<byte> bytes, int count)
        {
            _bytes = bytes;
            _remaining = count;
        }
        /// <summary>Gets the current borrowed header.</summary>
        public ShareBatchHeader Current
        {
            get; private set;
        }

        /// <summary>Advances to the next header.</summary>
        public bool MoveNext()
        {
            if (_remaining == 0)
            {
                return false;
            }

            // The record reader validated these bytes, so walk them in place without a reader.
            ReadOnlySpan<byte> bytes = _bytes.Span;
            int position = _position;
            int keyLength = KafkaProtocolReader.ReadVarInt(bytes, ref position);
            ReadOnlyMemory<byte> key = _bytes.Slice(position, keyLength);
            position += keyLength;
            int valueLength = KafkaProtocolReader.ReadVarInt(bytes, ref position);
            ReadOnlyMemory<byte> value = ReadOnlyMemory<byte>.Empty;
            if (valueLength > 0)
            {
                value = _bytes.Slice(position, valueLength);
                position += valueLength;
            }

            Current = new ShareBatchHeader(key, value, valueLength < 0);
            _position = position;
            _remaining--;
            return true;
        }
    }
}

/// <summary>A value-type view of an acquired record owned by a share batch.</summary>
/// <remarks>
/// The view is valid until its batch is disposed, its polling iterator advances or is disposed,
/// or the consumer closes or unsubscribes. Copy data needed after that boundary. Deserializers
/// may return objects that borrow key/value memory, so their results share this lifetime unless
/// the deserializer explicitly returns independent storage.
/// </remarks>
public readonly struct ShareBatchRecord<TKey, TValue>
{
    private readonly ShareConsumeBatch<TKey, TValue> _batch;
    private readonly int _index;
    internal ShareBatchRecord(ShareConsumeBatch<TKey, TValue> batch, int index)
    {
        _batch = batch;
        _index = index;
    }
    internal ShareConsumeBatch<TKey, TValue> Batch => _batch;
    internal int Index => _index;
    /// <summary>Gets the topic name.</summary>
    public string Topic => _batch.TopicPartition.Topic;
    /// <summary>Gets the partition number.</summary>
    public int Partition => _batch.TopicPartition.Partition;
    /// <summary>Gets the absolute Kafka offset.</summary>
    public long Offset => _batch.BaseOffset + _batch.GetEntry(_index).Raw.OffsetDelta;
    /// <summary>Gets the record timestamp in milliseconds since the Unix epoch.</summary>
    public long TimestampMs => _batch.GetRecordTimestamp(_batch.GetEntry(_index).Raw.TimestampDelta);
    /// <summary>Gets the broker-reported acquisition delivery count.</summary>
    public int DeliveryCount => _batch.GetEntry(_index).DeliveryCount;
    /// <summary>Gets the deserialized key.</summary>
    public TKey? Key => _batch.GetEntry(_index).Key;
    /// <summary>Gets the deserialized value.</summary>
    public TValue Value => _batch.GetEntry(_index).Value;
    /// <summary>Gets whether the Kafka key is null.</summary>
    public bool IsKeyNull => _batch.GetEntry(_index).Raw.IsKeyNull;
    /// <summary>Gets whether the Kafka value is null.</summary>
    public bool IsValueNull => _batch.GetEntry(_index).Raw.IsValueNull;
    /// <summary>Gets the borrowed serialized key bytes; use IsKeyNull to distinguish null from empty.</summary>
    public ReadOnlyMemory<byte> KeyBytes => _batch.GetEntry(_index).Raw.Key;
    /// <summary>Gets the borrowed serialized value bytes; use IsValueNull to distinguish null from empty.</summary>
    public ReadOnlyMemory<byte> ValueBytes => _batch.GetEntry(_index).Raw.Value;
    /// <summary>Gets the borrowed headers in wire order without allocating strings.</summary>
    public ShareBatchHeaders Headers
    {
        get
        {
            ref readonly ShareBatchEntry<TKey, TValue> entry = ref _batch.GetEntry(_index);
            return new ShareBatchHeaders(entry.Raw.HeaderBytes, entry.Raw.HeaderCount);
        }
    }
}

/// <summary>A borrowed batch of acquired share records with indexed acknowledgement state.</summary>
/// <remarks>
/// Enumerate synchronously with foreach. Enumeration is forward-only across all enumerators;
/// only records actually enumerated count as delivered. Acknowledge records before the lease
/// ends. Advancing or disposing the outer polling iterator, closing the consumer, or calling
/// Unsubscribe disposes this lease. Dispose releases local storage ownership; it does not accept
/// records or send acknowledgements. In implicit mode the next poll or CommitAsync accepts
/// delivered records, while CloseAsync releases implicit dispositions that were never submitted.
/// This type is not thread-safe; synchronize its use with all consumer operations.
/// </remarks>
public sealed class ShareConsumeBatch<TKey, TValue> : IDisposable
{
    private readonly ShareBatchStorage<TKey, TValue> _storage;
    private readonly int[]? _replayIndices;
    private readonly int _count;
    // Keep disposal in the cursor's sign bit. The saved word offsets the storage's
    // tracker index without increasing the allocation of an acquired batch/lease pair.
    private int _nextIndex;
    private bool IsDisposed => _nextIndex < 0;

    internal ShareConsumeBatch(ShareBatchStorage<TKey, TValue> storage)
    {
        _storage = storage;
        _count = storage.Count;
    }

    internal ShareConsumeBatch(ShareBatchStorage<TKey, TValue> storage, int[] replayIndices, int count)
    {
        _storage = storage;
        _replayIndices = replayIndices;
        _count = count;
        storage.OpenLease();
    }
    /// <summary>Gets the topic and partition shared by all records in this batch.</summary>
    public TopicPartition TopicPartition => _storage.TopicPartition;

    /// <summary>Gets the acquired topic ID, or <see cref="Guid.Empty"/> when unavailable.</summary>
    public Guid TopicId => _storage.AcquisitionTopic?.TopicId ?? Guid.Empty;
    internal long BaseOffset => _storage.BaseOffset;
    internal long GetRecordTimestamp(long timestampDelta)
    {
        return _storage.GetRecordTimestamp(timestampDelta);
    }
    /// <summary>Gets the number of available records in this lease.</summary>
    public int Count => _count;
    /// <summary>Gets the number of records enumerated from this lease.</summary>
    public int DeliveredCount => _nextIndex & int.MaxValue;
    internal ShareBatchStorage<TKey, TValue> Storage => _storage;
    /// <summary>Returns a struct enumerator that resumes at the next undelivered record.</summary>
    public Enumerator GetEnumerator()
    {
        return new(this);
    }

    internal ref readonly ShareBatchEntry<TKey, TValue> GetEntry(int index)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return ref _storage.Entries[index];
    }

    /// <summary>Sets a delivered record's disposition without allocating per-record tracking state.</summary>
    /// <remarks>
    /// Renew requires explicit acknowledgement mode and broker ShareFetch/ShareAcknowledge v2.
    /// A successful renewal retains the payload for replay through a new batch lease. Terminal
    /// acknowledgement success, a new acquisition of the same offset, or lost assignment ends
    /// the old acquisition. A newer disposition takes precedence when an older request fails.
    /// </remarks>
    public void Acknowledge(ShareBatchRecord<TKey, TValue> record, AcknowledgeType type = AcknowledgeType.Accept)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!ReferenceEquals(record.Batch, this))
        {
            throw new ArgumentException("The record does not belong to this batch.", nameof(record));
        }

        _storage.Acknowledge(record.Index, type);
    }

    /// <summary>Ends this lease and invalidates its record views without sending acknowledgements.</summary>
    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        _nextIndex |= int.MinValue;
        if (_replayIndices is not null)
        {
            ArrayPool<int>.Shared.Return(_replayIndices);
        }

        _storage.CloseLease(isReplay: _replayIndices is not null);
    }

    /// <summary>Enumerates records synchronously and tracks delivery once per acquired record.</summary>
    public struct Enumerator
    {
        private readonly ShareConsumeBatch<TKey, TValue> _batch;
        internal Enumerator(ShareConsumeBatch<TKey, TValue> batch)
        {
            _batch = batch;
        }
        /// <summary>Gets the current borrowed record view.</summary>
        public ShareBatchRecord<TKey, TValue> Current
        {
            get; private set;
        }

        /// <summary>Advances to the next record and marks it delivered.</summary>
        public bool MoveNext()
        {
            ObjectDisposedException.ThrowIf(_batch.IsDisposed, _batch);
            if (_batch._nextIndex == _batch.Count)
            {
                return false;
            }

            int position = _batch._nextIndex++;
            int index = _batch._replayIndices is null ? position : _batch._replayIndices[position];
            _batch._storage.Deliver(index);
            if (_batch._replayIndices is not null)
            {
                _batch._storage.Tracker?.RecordReplay();
            }

            Current = new ShareBatchRecord<TKey, TValue>(_batch, index);
            return true;
        }
    }
}

internal struct ShareBatchEntry<TKey, TValue>
{
    internal ShareBatchRecordData Raw;
    internal TKey? Key;
    internal TValue Value;
    internal int DeliveryCount;
    internal byte PendingAcknowledgement;
    internal bool Delivered;
    internal bool Renewed;
    // The existing wire array is unique to one flush. Reuse it as submission
    // identity instead of retaining only a disposition counter for this offset.
    internal byte[]? SubmittedAcknowledgements;
    internal byte SubmittedAcknowledgement;
    internal bool Settled;
    internal bool Superseded;
}

internal sealed class ShareBatchStorage<TKey, TValue>
{
    internal const byte ImplicitDelivery = byte.MaxValue;
    private readonly RecordBatch _source;
    // The sign bit records explicit mode; the remaining 31 bits hold the replay
    // cursor. Sharing this existing word avoids adding 8 B to each storage object.
    private int _modeAndReplayStart;
    private int _references = 1;
    internal readonly ShareBatchEntry<TKey, TValue>[] Entries;

    private object _topic;
    private readonly int _partition;

    internal ShareBatchStorage(TopicPartition partition, RecordBatch source, int capacity, ShareAcknowledgementMode mode)
    {
        _topic = partition.Topic;
        _partition = partition.Partition;
        _source = source;
        _modeAndReplayStart = mode == ShareAcknowledgementMode.Explicit ? int.MinValue : 0;
        Entries = ArrayPool<ShareBatchEntry<TKey, TValue>>.Shared.Rent(Math.Max(1, capacity));
    }

    internal Metadata.TopicInfo? AcquisitionTopic
    {
        get
        {
            return _topic as Metadata.TopicInfo;
        }
        set
        {
            _topic = value ?? _topic;
        }
    }

    internal TopicPartition TopicPartition => new(_topic is Metadata.TopicInfo topic ? topic.Name : (string)_topic, _partition);
    internal long BaseOffset => _source.BaseOffset;
    internal long BaseTimestamp => _source.BaseTimestamp;
    internal long GetRecordTimestamp(long timestampDelta)
    {
        return _source.GetRecordTimestamp(timestampDelta);
    }
    internal int Count
    {
        get; set;
    }
    // The source batch declared more records than its bytes held.
    internal bool TruncatedRecords
    {
        get; set;
    }
    internal int PendingCount
    {
        get; private set;
    }
    internal int OpenLeases
    {
        get; private set;
    } = 1;
    internal int TrackedCount
    {
        get; set;
    }
    internal int ReplayStart
    {
        get
        {
            return _modeAndReplayStart & int.MaxValue;
        }
        set
        {
            _modeAndReplayStart = (_modeAndReplayStart & int.MinValue) | value;
        }
    }
    internal int TrackerIndex
    {
        get; set;
    }
    internal ShareBatchAcknowledgements<TKey, TValue>.PartitionIndex? PartitionIndex
    {
        get; set;
    }
    internal ShareBatchAcknowledgements<TKey, TValue>? Tracker => PartitionIndex?.Owner;

    internal void CloseLease(bool isReplay)
    {
        OpenLeases--;
        // Replay entries remain renewed, pending or submitted until acknowledgement
        // completion removes them. Only the original lease can leave unread or
        // unacknowledged entries.
        if (!isReplay && TrackedCount != 0 && PendingCount != TrackedCount)
        {
            PartitionIndex?.PruneClosedLease(this);
        }

        Release();
    }

    internal void OpenLease()
    {
        Retain();
        OpenLeases++;
    }

    // IKafkaShareConsumer requires serialized access to its operations, batch disposal included,
    // as ShareRecordBatchOwner relies on for its references.
    internal void Retain()
    {
        _references++;
    }

    internal void Release()
    {
        if (--_references != 0)
        {
            return;
        }

        // Only the first Count entries were written; the rest of the rented array is already clear.
        Entries.AsSpan(0, Count).Clear();
        ArrayPool<ShareBatchEntry<TKey, TValue>>.Shared.Return(Entries, clearArray: false);
        _source.DisposeAndReturnUnownedConsumerBatch();
    }

    // Consumer operations are serialized. Notify the tracker only when this batch
    // crosses zero; acknowledgement entries keep their existing allocation-free layout.
    private void AddPending(int index)
    {
        PartitionIndex?.AddPending(BaseOffset + Entries[index].Raw.OffsetDelta);
        if (PendingCount++ == 0)
        {
            Tracker?.AddPendingStorage();
        }
    }

    private void RemovePending()
    {
        PartitionIndex?.RemovePending();
        if (--PendingCount == 0)
        {
            Tracker?.RemovePendingStorage();
        }
    }

    internal void Deliver(int index)
    {
        ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
        if (entry.Delivered)
        {
            return;
        }

        entry.Delivered = true;
        if (_modeAndReplayStart >= 0 && entry.PendingAcknowledgement == 0)
        {
            entry.PendingAcknowledgement = ImplicitDelivery;
            AddPending(index);
        }
    }

    internal void Acknowledge(int index, AcknowledgeType type)
    {
        if (type is < AcknowledgeType.Accept or > AcknowledgeType.Renew)
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        if (type == AcknowledgeType.Renew && _modeAndReplayStart >= 0)
        {
            throw new InvalidOperationException("Renew acknowledgements require explicit acknowledgement mode.");
        }

        ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
        Tracker?.ThrowIfDisposed();
        if (entry.Settled || entry.Superseded)
        {
            throw new InvalidOperationException("The record acquisition is no longer active.");
        }

        if (!entry.Delivered)
        {
            throw new InvalidOperationException("The record has not been delivered.");
        }

        if (entry.PendingAcknowledgement == 0)
        {
            AddPending(index);
        }

        entry.PendingAcknowledgement = (byte)type;
        entry.Renewed = false;
        if (type == AcknowledgeType.Renew)
        {
            Tracker?.RecordRenewal(TopicPartition, BaseOffset + entry.Raw.OffsetDelta);
        }
    }

    // The storage of a record that could not be deserialized outlives its lease through the exception.
    // Once the outcome is settled, the pooled entry no longer belongs to this record.
    internal void AcknowledgeFailure(AcknowledgeType type)
    {
        if (Tracker is null)
        {
            throw new InvalidOperationException("The record acquisition is no longer active.");
        }

        Acknowledge(0, type);
    }

    internal void Submit(int index, byte type, byte[] acknowledgements)
    {
        ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
        entry.SubmittedAcknowledgements = acknowledgements;
        entry.SubmittedAcknowledgement = type;
        entry.PendingAcknowledgement = 0;
        RemovePending();
    }

    // Unsubscribe releases every tracked acquisition without an outcome, including
    // records the caller has not enumerated. Explicit, implicit and in-flight outcomes
    // are kept, as on close; the flush releases implicit deliveries. This scan runs
    // once when leaving the subscription.
    internal void ReleaseActiveAcquisitions()
    {
        for (int index = 0; index < Count; index++)
        {
            ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
            if (entry.Settled || entry.Superseded
                || entry.PendingAcknowledgement != 0 || entry.SubmittedAcknowledgement != 0)
            {
                continue;
            }

            AddPending(index);
            entry.PendingAcknowledgement = (byte)AcknowledgeType.Release;
            entry.Renewed = false;
        }
    }

    internal void Complete(int index, byte type, byte[] acknowledgements, bool successful, bool dropRenewal = false)
    {
        ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
        if (!ReferenceEquals(entry.SubmittedAcknowledgements, acknowledgements)
            || entry.SubmittedAcknowledgement != type || entry.Superseded)
        {
            return;
        }

        entry.SubmittedAcknowledgement = 0;
        entry.SubmittedAcknowledgements = null;
        if (entry.PendingAcknowledgement != 0)
        {
            return;
        }

        if (!successful)
        {
            // The record keeps its acquisition until the lock expires; the caller can still
            // acknowledge it with another type.
            if (dropRenewal && type == (byte)AcknowledgeType.Renew)
            {
                entry.Renewed = false;
                return;
            }

            entry.PendingAcknowledgement = type;
            AddPending(index);
            return;
        }

        entry.Renewed = type == (byte)AcknowledgeType.Renew;
        entry.Settled = !entry.Renewed;
        if (entry.Renewed && index < ReplayStart)
        {
            ReplayStart = index;
        }
    }

    internal void Supersede(int index)
    {
        ref ShareBatchEntry<TKey, TValue> entry = ref Entries[index];
        entry.Superseded = true;
        entry.Renewed = false;
        if (entry.PendingAcknowledgement != 0)
        {
            entry.PendingAcknowledgement = 0;
            RemovePending();
        }

        entry.SubmittedAcknowledgement = 0;
        entry.SubmittedAcknowledgements = null;
    }
}
