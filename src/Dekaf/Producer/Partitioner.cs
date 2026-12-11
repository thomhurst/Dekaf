using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Dekaf.Producer;

/// <summary>
/// Interface for message partitioners.
/// </summary>
public interface IPartitioner
{
    /// <summary>
    /// Selects a partition for a message.
    /// The key span is valid only for the duration of this call.
    /// </summary>
    int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount);
}

internal interface IBatchCompletionAwarePartitioner
{
    void OnBatchComplete(string topic, int partitionCount);
}

internal interface IUniformStickyPartitioner
{
    bool UsesStickyPartition(string topic, ReadOnlySpan<byte> key, bool keyIsNull);
    // Resolves the partition and reports whether sticky byte tracking applies, so the producer
    // evaluates the sticky decision once per record.
    int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount, out bool usesStickyPartition);
    void OnRecordAppended(string topic, int partition, int bytes, int partitionCount);
    void SetPartitionQueueByteProvider(Func<string, int, long> partitionQueueBytes);
    void SetRackLocalPartitionsProvider(Func<string, string, int, int[]> rackLocalPartitions);
    void SetAvailablePartitionsProvider(Func<string, int, int[]> availablePartitions);
}

internal sealed class StickyPartitionTracker
{
    private const int StateCacheSize = 16;
    private const int StateCacheMask = StateCacheSize - 1;

    // The state GetOrAssign last returned on this thread. The producer appends a record on the
    // thread that partitioned it, so OnRecordAppended normally reuses this state instead of
    // looking the topic up again. States name their tracker through _ownerToken rather than a
    // tracker reference, so after a producer is disposed a thread keeps at most this one small
    // state alive, never the producer.
    [ThreadStatic]
    private static StickyPartitionState? s_lastAssignedState;

    private readonly object _ownerToken = new();
    private readonly ConcurrentDictionary<string, StickyPartitionState> _partitions = new();
    // A state contains its topic, so each cache slot is published with one atomic reference
    // write. Multi-topic misses never serialize on a writer lock.
    private readonly StickyPartitionState?[] _stateCache = new StickyPartitionState?[StateCacheSize];
    private readonly bool _adaptivePartitioning;
    private readonly int _availabilityTimeoutMs;
    private readonly bool _rackAwarePartitioning;
    private readonly string? _clientRack;
    private readonly RandomPartitionSelector _randomPartitionSelector = new();
    private readonly ConcurrentDictionary<(string Topic, int Partition), PartitionAvailabilityState> _availability = new();
    private Func<string, int, long>? _partitionQueueBytes;
    private Func<string, string, int, int[]>? _rackLocalPartitions;
    private Func<string, int, int[]>? _availablePartitions;
#if NETSTANDARD2_0
    private int _counter;
#else
    private uint _counter;
#endif

    public StickyPartitionTracker(
        bool adaptivePartitioning = false,
        int availabilityTimeoutMs = 0,
        bool rackAwarePartitioning = false,
        string? clientRack = null)
    {
        if (availabilityTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(availabilityTimeoutMs), "Availability timeout cannot be negative");
        }

        _adaptivePartitioning = adaptivePartitioning;
        _availabilityTimeoutMs = availabilityTimeoutMs;
        _rackAwarePartitioning = rackAwarePartitioning;
        _clientRack = clientRack;
    }

    public void SetPartitionQueueByteProvider(Func<string, int, long> partitionQueueBytes)
    {
        _partitionQueueBytes = partitionQueueBytes ?? throw new ArgumentNullException(nameof(partitionQueueBytes));
    }

    public void SetRackLocalPartitionsProvider(Func<string, string, int, int[]> rackLocalPartitions)
    {
        _rackLocalPartitions = rackLocalPartitions ?? throw new ArgumentNullException(nameof(rackLocalPartitions));
    }

    public void SetAvailablePartitionsProvider(Func<string, int, int[]> availablePartitions)
    {
        _availablePartitions = availablePartitions ?? throw new ArgumentNullException(nameof(availablePartitions));
    }

    public int GetOrAssign(string topic, int partitionCount)
    {
        StickyPartitionState state = GetOrCreateAssignedState(topic, partitionCount);
        s_lastAssignedState = state;

        while (true)
        {
            long packedState = Volatile.Read(ref state.PackedState);
            int partition = UnpackPartition(packedState);
            if (partition >= 0 && partition < partitionCount)
            {
                return partition;
            }

            int nextPartition = NextPartition(topic, partitionCount, currentPartition: null);
            long nextState = PackState(nextPartition, producedBytes: 0);
            if (Interlocked.CompareExchange(ref state.PackedState, nextState, packedState) == packedState)
            {
                return nextPartition;
            }
        }
    }

    public void Rotate(string topic, int partitionCount)
    {
        StickyPartitionState state = GetOrCreateAssignedState(topic, partitionCount);

        while (true)
        {
            long packedState = Volatile.Read(ref state.PackedState);
            int partition = UnpackPartition(packedState);
            int nextPartition = NextPartition(topic, partitionCount, partition);
            long nextState = PackState(nextPartition, producedBytes: 0);
            if (Interlocked.CompareExchange(ref state.PackedState, nextState, packedState) == packedState)
            {
                return;
            }
        }
    }

    public void OnRecordAppended(string topic, int partition, int bytes, int partitionCount, int stickyBatchSize)
    {
        if (partitionCount > 1 && bytes > 0)
        {
            RecordStickyBytes(topic, partition, bytes, partitionCount, stickyBatchSize);
        }
    }

    private void RecordStickyBytes(string topic, int partition, int bytes, int partitionCount, int stickyBatchSize)
    {
        StickyPartitionState? state = s_lastAssignedState;
        if (state is null
            || !ReferenceEquals(state.OwnerToken, _ownerToken)
            || !string.Equals(state.Topic, topic, StringComparison.Ordinal))
        {
            state = GetOrCreateStateWithPartition(topic, partition);
        }

        // A record resolved before the last rotation does not count toward the new partition.
        if (UnpackPartition(Volatile.Read(ref state.PackedState)) != partition)
        {
            return;
        }

        // One atomic add per record, like Java's BuiltInPartitioner. The byte count occupies the
        // low 32 bits and never carries into the partition: the count is rotated away once it
        // reaches stickyBatchSize (at most int.MaxValue), so it stays below 2^32 unless more
        // than 2 GiB of records race past the threshold at once. A record whose partition
        // rotated between the check above and this add counts toward the new partition, which
        // only brings its rotation forward by the few records in flight.
        long packedState = Interlocked.Add(ref state.PackedState, bytes);
        if (UnpackPartition(packedState) == partition && UnpackProducedBytes(packedState) >= (uint)stickyBatchSize)
        {
            RotateFull(state, topic, partition, partitionCount, stickyBatchSize);
        }
    }

    // Runs once per sticky batch. Concurrent adds only change the byte count, so the loop
    // retries the swap without choosing another partition, and stops once another thread rotates.
    private void RotateFull(StickyPartitionState state, string topic, int partition, int partitionCount, int stickyBatchSize)
    {
        int nextPartition = NextPartition(topic, partitionCount, partition);
        long nextState = PackState(nextPartition, producedBytes: 0);
        while (true)
        {
            long packedState = Volatile.Read(ref state.PackedState);
            if (UnpackPartition(packedState) != partition
                || UnpackProducedBytes(packedState) < (uint)stickyBatchSize)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref state.PackedState, nextState, packedState) == packedState)
            {
                return;
            }
        }
    }

#if NETSTANDARD2_0
    private int NextSequentialPartition(int partitionCount)
    {
        return (int)((uint)Interlocked.Increment(ref _counter) % (uint)partitionCount);
    }
#else
    private int NextSequentialPartition(int partitionCount)
    {
        return (int)(Interlocked.Increment(ref _counter) % (uint)partitionCount);
    }
#endif

    private int NextPartition(string topic, int partitionCount, int? currentPartition)
    {
        // Like Java's BuiltInPartitioner, choose among partitions that have a leader, and use all
        // partitions only when none (or all) of them have one.
        int[] localPartitions = GetRackLocalPartitions(topic, partitionCount);
        int[] availablePartitions = GetAvailablePartitions(topic, partitionCount);
        int? adaptivePartition = TryNextAdaptivePartition(
            topic,
            partitionCount,
            currentPartition,
            localPartitions,
            availablePartitions,
            out bool useLocalSequential);
        if (adaptivePartition is { } selected
            && (currentPartition != selected || (useLocalSequential && localPartitions.Length == 1)))
        {
            return selected;
        }

        // Candidate lists avoid the current partition themselves, so a single candidate stays selected.
        int[] candidates = useLocalSequential ? localPartitions : availablePartitions;
        if (candidates.Length > 0)
        {
            return NextLocalSequentialPartition(candidates, currentPartition);
        }

        int nextPartition = adaptivePartition ?? NextSequentialPartition(partitionCount);
        return partitionCount > 1 && currentPartition == nextPartition
            ? (nextPartition + 1) % partitionCount
            : nextPartition;
    }

    private int? TryNextAdaptivePartition(
        string topic,
        int partitionCount,
        int? currentPartition,
        int[] localPartitions,
        int[] availablePartitions,
        out bool useLocalSequential)
    {
        useLocalSequential = localPartitions.Length > 0;
        Func<string, int, long>? partitionQueueBytes = _partitionQueueBytes;
        if (!_adaptivePartitioning || partitionQueueBytes is null || partitionCount < 2)
        {
            return null;
        }

        if (partitionCount <= 64)
        {
            Span<long> queueSizes = stackalloc long[partitionCount];
            return TryNextAdaptivePartitionCore(
                topic,
                partitionCount,
                currentPartition,
                localPartitions,
                availablePartitions,
                partitionQueueBytes,
                queueSizes,
                out useLocalSequential);
        }

        long[] rentedQueueSizes = ArrayPool<long>.Shared.Rent(partitionCount);
        try
        {
            return TryNextAdaptivePartitionCore(
                topic,
                partitionCount,
                currentPartition,
                localPartitions,
                availablePartitions,
                partitionQueueBytes,
                rentedQueueSizes.AsSpan(0, partitionCount),
                out useLocalSequential);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(rentedQueueSizes);
        }
    }

    private int? TryNextAdaptivePartitionCore(
        string topic,
        int partitionCount,
        int? currentPartition,
        int[] localPartitions,
        int[] availablePartitions,
        Func<string, int, long> partitionQueueBytes,
        Span<long> queueSizes,
        out bool useLocalSequential)
    {
        useLocalSequential = localPartitions.Length > 0;
        int eligibleCount = 0;
        bool allEqual = true;
        long maxQueueSize = 0L;
        long? firstQueueSize = null;

        if (localPartitions.Length > 0)
        {
            for (int i = 0; i < localPartitions.Length; i++)
            {
                int partition = localPartitions[i];
                EvaluateAdaptivePartition(
                    topic,
                    partition,
                    currentPartition,
                    localPartitions.Length,
                    partitionQueueBytes,
                    queueSizes,
                    ref eligibleCount,
                    ref allEqual,
                    ref maxQueueSize,
                    ref firstQueueSize);
            }
        }
        else
        {
            EvaluateGlobalAdaptivePartitions(
                topic,
                partitionCount,
                currentPartition,
                availablePartitions,
                partitionQueueBytes,
                queueSizes,
                ref eligibleCount,
                ref allEqual,
                ref maxQueueSize,
                ref firstQueueSize);
        }

        if (eligibleCount == 0 && localPartitions.Length > 0)
        {
            useLocalSequential = false;
            allEqual = true;
            maxQueueSize = 0;
            firstQueueSize = null;
            queueSizes.Fill(-1);
            EvaluateGlobalAdaptivePartitions(
                topic,
                partitionCount,
                currentPartition,
                availablePartitions,
                partitionQueueBytes,
                queueSizes,
                ref eligibleCount,
                ref allEqual,
                ref maxQueueSize,
                ref firstQueueSize);
        }

        if (eligibleCount == 0)
        {
            // Every other partition has stayed backed up past the timeout. Fall back to
            // the weighted choice across all partitions with a leader; NextPartition still
            // prevents a no-op rotation if the current partition wins.
            if (availablePartitions.Length > 0)
            {
                for (int i = 0; i < availablePartitions.Length; i++)
                {
                    AddFallbackPartition(
                        topic, availablePartitions[i], partitionQueueBytes, queueSizes,
                        ref eligibleCount, ref allEqual, ref maxQueueSize, ref firstQueueSize);
                }
            }
            else
            {
                for (int partition = 0; partition < partitionCount; partition++)
                {
                    AddFallbackPartition(
                        topic, partition, partitionQueueBytes, queueSizes,
                        ref eligibleCount, ref allEqual, ref maxQueueSize, ref firstQueueSize);
                }
            }
        }

        int candidateCount = useLocalSequential
            ? localPartitions.Length
            : availablePartitions.Length > 0 ? availablePartitions.Length : partitionCount;
        if (allEqual && eligibleCount == candidateCount)
        {
            return null;
        }

        long maxWeightSource = maxQueueSize == long.MaxValue ? long.MaxValue : maxQueueSize + 1;
        long totalWeight = 0L;
        if (useLocalSequential)
        {
            for (int i = 0; i < localPartitions.Length; i++)
            {
                AddAdaptiveWeight(localPartitions[i], queueSizes, maxWeightSource, ref totalWeight);
            }
        }
        else
        {
            for (int partition = 0; partition < partitionCount; partition++)
            {
                AddAdaptiveWeight(partition, queueSizes, maxWeightSource, ref totalWeight);
            }
        }

        if (totalWeight <= 0)
        {
            return null;
        }

        long target = PositiveRandomLong(totalWeight);
        long cumulative = 0L;
        if (useLocalSequential)
        {
            for (int i = 0; i < localPartitions.Length; i++)
            {
                int? selected = TrySelectAdaptivePartition(
                    localPartitions[i], queueSizes, maxWeightSource, target, ref cumulative);
                if (selected is not null)
                {
                    return selected;
                }
            }
        }
        else
        {
            for (int partition = 0; partition < partitionCount; partition++)
            {
                int? selected = TrySelectAdaptivePartition(
                    partition, queueSizes, maxWeightSource, target, ref cumulative);
                if (selected is not null)
                {
                    return selected;
                }
            }
        }

        return null;
    }

    private void EvaluateGlobalAdaptivePartitions(
        string topic,
        int partitionCount,
        int? currentPartition,
        int[] availablePartitions,
        Func<string, int, long> partitionQueueBytes,
        Span<long> queueSizes,
        ref int eligibleCount,
        ref bool allEqual,
        ref long maxQueueSize,
        ref long? firstQueueSize)
    {
        if (availablePartitions.Length == 0)
        {
            for (int partition = 0; partition < partitionCount; partition++)
            {
                EvaluateAdaptivePartition(
                    topic, partition, currentPartition, localPartitionCount: 0, partitionQueueBytes, queueSizes,
                    ref eligibleCount, ref allEqual, ref maxQueueSize, ref firstQueueSize);
            }

            return;
        }

        // Leaderless partitions stay at -1, so the weighting loops skip them.
        queueSizes.Fill(-1);
        for (int i = 0; i < availablePartitions.Length; i++)
        {
            EvaluateAdaptivePartition(
                topic, availablePartitions[i], currentPartition, localPartitionCount: 0, partitionQueueBytes, queueSizes,
                ref eligibleCount, ref allEqual, ref maxQueueSize, ref firstQueueSize);
        }
    }

    private static void AddFallbackPartition(
        string topic,
        int partition,
        Func<string, int, long> partitionQueueBytes,
        Span<long> queueSizes,
        ref int eligibleCount,
        ref bool allEqual,
        ref long maxQueueSize,
        ref long? firstQueueSize)
    {
        long queueSize = Math.Max(0, partitionQueueBytes(topic, partition));
        queueSizes[partition] = queueSize;
        eligibleCount++;
        firstQueueSize ??= queueSize;
        if (queueSize != firstQueueSize.Value)
        {
            allEqual = false;
        }

        if (queueSize > maxQueueSize)
        {
            maxQueueSize = queueSize;
        }
    }

    private static void AddAdaptiveWeight(
        int partition,
        ReadOnlySpan<long> queueSizes,
        long maxWeightSource,
        ref long totalWeight)
    {
        long queueSize = queueSizes[partition];
        if (queueSize < 0)
        {
            return;
        }

        long weight = Math.Max(1L, maxWeightSource - queueSize);
        totalWeight = SaturatingAdd(totalWeight, weight);
    }

    private static int? TrySelectAdaptivePartition(
        int partition,
        ReadOnlySpan<long> queueSizes,
        long maxWeightSource,
        long target,
        ref long cumulative)
    {
        long queueSize = queueSizes[partition];
        if (queueSize < 0)
        {
            return null;
        }

        long weight = Math.Max(1L, maxWeightSource - queueSize);
        cumulative = SaturatingAdd(cumulative, weight);
        return target < cumulative ? partition : null;
    }

    private void EvaluateAdaptivePartition(
        string topic,
        int partition,
        int? currentPartition,
        int localPartitionCount,
        Func<string, int, long> partitionQueueBytes,
        Span<long> queueSizes,
        ref int eligibleCount,
        ref bool allEqual,
        ref long maxQueueSize,
        ref long? firstQueueSize)
    {
        if (currentPartition == partition && localPartitionCount != 1)
        {
            queueSizes[partition] = -1;
            return;
        }

        long queueSize = Math.Max(0, partitionQueueBytes(topic, partition));
        if (IsUnavailable(topic, partition, queueSize))
        {
            queueSizes[partition] = -1;
            return;
        }

        queueSizes[partition] = queueSize;
        eligibleCount++;
        firstQueueSize ??= queueSize;
        if (queueSize != firstQueueSize.Value)
        {
            allEqual = false;
        }

        if (queueSize > maxQueueSize)
        {
            maxQueueSize = queueSize;
        }
    }

    private int NextLocalSequentialPartition(int[] localPartitions, int? currentPartition)
    {
        int localOrdinal = NextSequentialPartition(localPartitions.Length);
        int partition = localPartitions[localOrdinal];
        return currentPartition == partition && localPartitions.Length > 1
            ? localPartitions[(localOrdinal + 1) % localPartitions.Length]
            : partition;
    }

    private int[] GetRackLocalPartitions(string topic, int partitionCount)
    {
        string? clientRack = _clientRack;
        return _rackAwarePartitioning
            && clientRack is { Length: > 0 }
            && _rackLocalPartitions is not null
                ? _rackLocalPartitions(topic, clientRack, partitionCount)
                : Array.Empty<int>();
    }

    private int[] GetAvailablePartitions(string topic, int partitionCount)
    {
        return _availablePartitions is { } availablePartitions
            ? availablePartitions(topic, partitionCount)
            : Array.Empty<int>();
    }

    private StickyPartitionState GetOrCreateAssignedState(string topic, int partitionCount)
    {
        if (TryGetCachedState(topic) is { } cached)
        {
            return cached;
        }

        if (_partitions.TryGetValue(topic, out StickyPartitionState? state))
        {
            CacheState(topic, state);
            return state;
        }

        var created = new StickyPartitionState(_ownerToken, topic, NextPartition(topic, partitionCount, currentPartition: null));
        state = _partitions.GetOrAdd(topic, created);
        CacheState(topic, state);
        return state;
    }

    private StickyPartitionState GetOrCreateStateWithPartition(string topic, int initialPartition)
    {
        if (TryGetCachedState(topic) is { } cached)
        {
            return cached;
        }

        if (_partitions.TryGetValue(topic, out StickyPartitionState? state))
        {
            CacheState(topic, state);
            return state;
        }

        var created = new StickyPartitionState(_ownerToken, topic, initialPartition);
        state = _partitions.GetOrAdd(topic, created);
        CacheState(topic, state);
        return state;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StickyPartitionState? TryGetCachedState(string topic)
    {
        StickyPartitionState? cachedState = Volatile.Read(ref _stateCache[GetStateCacheIndex(topic)]);
        return cachedState is not null
            && string.Equals(cachedState.Topic, topic, StringComparison.Ordinal)
                ? cachedState
                : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CacheState(string topic, StickyPartitionState state)
    {
        Volatile.Write(ref _stateCache[GetStateCacheIndex(topic)], state);
    }

    // Hashes content rather than identity, so equal topic strings from different instances
    // share a slot instead of evicting each other. Collisions only fall back to the dictionary.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetStateCacheIndex(string topic)
    {
        int length = topic.Length;
        if (length == 0)
        {
            return 0;
        }

        return (length + (topic[length - 1] * 7) + (topic[length >> 1] * 13)) & StateCacheMask;
    }

    private bool IsUnavailable(string topic, int partition, long queueSize)
    {
        if (_availabilityTimeoutMs <= 0)
        {
            return false;
        }

        (string topic, int partition) key = (topic, partition);
        if (queueSize <= 0)
        {
            _availability.TryRemove(key, out _);
            return false;
        }

        PartitionAvailabilityState state = _availability.GetOrAdd(key, static _ => new PartitionAvailabilityState(Stopwatch.GetTimestamp()));
        long elapsedMs = (Stopwatch.GetTimestamp() - Volatile.Read(ref state.BusySinceTimestamp)) * 1000 / Stopwatch.Frequency;
        return elapsedMs >= _availabilityTimeoutMs;
    }

    // Weights are summed as long, so the target must span the full 64-bit range; a 32-bit
    // draw leaves every cumulative interval above Int32.MaxValue unreachable.
    private long PositiveRandomLong(long upperExclusive)
    {
        return (long)(_randomPartitionSelector.NextUInt64() % (ulong)upperExclusive);
    }

    private static long PackState(int partition, int producedBytes)
    {
        return ((long)partition << 32) | (uint)producedBytes;
    }

    private static int UnpackPartition(long packedState)
    {
        return (int)(packedState >> 32);
    }

    private static uint UnpackProducedBytes(long packedState)
    {
        return unchecked((uint)packedState);
    }

    private static long SaturatingAdd(long left, long right)
    {
        long result = left + right;
        return result < left ? long.MaxValue : result;
    }

    private sealed class StickyPartitionState(object ownerToken, string topic, int partition)
    {
        public readonly object OwnerToken = ownerToken;
        public readonly string Topic = topic;
        public long PackedState = PackState(partition, producedBytes: 0);
    }

    private sealed class PartitionAvailabilityState(long busySinceTimestamp)
    {
        public long BusySinceTimestamp = busySinceTimestamp;
    }
}

/// <summary>
/// Default partitioner - uses murmur2 hash of key, or sticky partitioning for null keys.
/// </summary>
public sealed class DefaultPartitioner : IPartitioner, IBatchCompletionAwarePartitioner, IUniformStickyPartitioner
{
    private readonly StickyPartitionTracker _stickyPartitionTracker;
    private readonly int _stickyBatchSize;
    private readonly bool _ignoreKeys;
    private string? _lastRepartitionTopic;

    internal Func<string, bool>? HashEmptyKeysForTopic
    {
        get; init;
    }

    public DefaultPartitioner(
        int stickyBatchSize = int.MaxValue,
        bool adaptivePartitioning = false,
        int availabilityTimeoutMs = 0,
        bool ignoreKeys = false)
        : this(stickyBatchSize, adaptivePartitioning, availabilityTimeoutMs, ignoreKeys, false, null)
    {
    }

    public DefaultPartitioner(
        int stickyBatchSize,
        bool adaptivePartitioning,
        int availabilityTimeoutMs,
        bool ignoreKeys,
        bool rackAwarePartitioning = false,
        string? clientRack = null)
    {
        if (stickyBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(stickyBatchSize), "Sticky batch size must be at least 1 byte");
        }

        _stickyBatchSize = stickyBatchSize;
        _ignoreKeys = ignoreKeys;
        _stickyPartitionTracker = new StickyPartitionTracker(
            adaptivePartitioning,
            availabilityTimeoutMs,
            rackAwarePartitioning,
            clientRack);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return PartitionMultiple(topic, key, partitionCount, UsesStickyPartition(topic, key, keyIsNull));
    }

    /// <summary>
    /// Called when a batch is sent to switch to a new partition.
    /// </summary>
    public void OnBatchComplete(string topic, int partitionCount)
    {
        _stickyPartitionTracker.Rotate(topic, partitionCount);
    }

    bool IUniformStickyPartitioner.UsesStickyPartition(string topic, ReadOnlySpan<byte> key, bool keyIsNull)
    {
        return UsesStickyPartition(topic, key, keyIsNull);
    }

    int IUniformStickyPartitioner.Partition(
        string topic,
        ReadOnlySpan<byte> key,
        bool keyIsNull,
        int partitionCount,
        out bool usesStickyPartition)
    {
        usesStickyPartition = UsesStickyPartition(topic, key, keyIsNull);
        return partitionCount == 1 ? 0 : PartitionMultiple(topic, key, partitionCount, usesStickyPartition);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PartitionMultiple(string topic, ReadOnlySpan<byte> key, int partitionCount, bool usesStickyPartition)
    {
        if (usesStickyPartition)
        {
            return _stickyPartitionTracker.GetOrAssign(topic, partitionCount);
        }

        // Kafka-compatible Murmur2 partitioning for keyed messages.
        return key.IsEmpty ? Murmur2.PartitionEmptyKey(partitionCount) : Murmur2.Partition(key, partitionCount);
    }

    void IUniformStickyPartitioner.OnRecordAppended(string topic, int partition, int bytes, int partitionCount)
    {
        _stickyPartitionTracker.OnRecordAppended(topic, partition, bytes, partitionCount, _stickyBatchSize);
    }

    void IUniformStickyPartitioner.SetPartitionQueueByteProvider(Func<string, int, long> partitionQueueBytes)
    {
        _stickyPartitionTracker.SetPartitionQueueByteProvider(partitionQueueBytes);
    }

    void IUniformStickyPartitioner.SetRackLocalPartitionsProvider(Func<string, string, int, int[]> rackLocalPartitions)
    {
        _stickyPartitionTracker.SetRackLocalPartitionsProvider(rackLocalPartitions);
    }

    void IUniformStickyPartitioner.SetAvailablePartitionsProvider(Func<string, int, int[]> availablePartitions)
    {
        _stickyPartitionTracker.SetAvailablePartitionsProvider(availablePartitions);
    }

    private bool UsesStickyPartition(string topic, ReadOnlySpan<byte> key, bool keyIsNull)
    {
        return _ignoreKeys || keyIsNull || (key.IsEmpty && !IsRepartitionTopic(topic));
    }

    private bool IsRepartitionTopic(string topic)
    {
        // The topology is immutable. A concurrent writer can only evict a confirmed match.
        if (_lastRepartitionTopic is { } cached && ReferenceEquals(topic, cached))
        {
            return true;
        }

        if (HashEmptyKeysForTopic?.Invoke(topic) != true)
        {
            return false;
        }

        _lastRepartitionTopic = topic;
        return true;
    }
}

/// <summary>
/// Sticky partitioner - sticks to a partition for null keys until batch is full.
/// </summary>
public sealed class StickyPartitioner : IPartitioner, IBatchCompletionAwarePartitioner, IUniformStickyPartitioner
{
    private readonly StickyPartitionTracker _stickyPartitionTracker;
    private readonly int _stickyBatchSize;
    private readonly bool _ignoreKeys;

    public StickyPartitioner(
        int stickyBatchSize = int.MaxValue,
        bool adaptivePartitioning = false,
        int availabilityTimeoutMs = 0,
        bool ignoreKeys = false)
        : this(stickyBatchSize, adaptivePartitioning, availabilityTimeoutMs, ignoreKeys, false, null)
    {
    }

    public StickyPartitioner(
        int stickyBatchSize,
        bool adaptivePartitioning,
        int availabilityTimeoutMs,
        bool ignoreKeys,
        bool rackAwarePartitioning = false,
        string? clientRack = null)
    {
        if (stickyBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(stickyBatchSize), "Sticky batch size must be at least 1 byte");
        }

        _stickyBatchSize = stickyBatchSize;
        _ignoreKeys = ignoreKeys;
        _stickyPartitionTracker = new StickyPartitionTracker(
            adaptivePartitioning,
            availabilityTimeoutMs,
            rackAwarePartitioning,
            clientRack);
    }

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return PartitionMultiple(topic, key, partitionCount, UsesStickyPartition(key, keyIsNull));
    }

    /// <summary>
    /// Called when a batch is sent to switch to a new partition.
    /// </summary>
    public void OnBatchComplete(string topic, int partitionCount)
    {
        _stickyPartitionTracker.Rotate(topic, partitionCount);
    }

    bool IUniformStickyPartitioner.UsesStickyPartition(string topic, ReadOnlySpan<byte> key, bool keyIsNull)
    {
        return UsesStickyPartition(key, keyIsNull);
    }

    int IUniformStickyPartitioner.Partition(
        string topic,
        ReadOnlySpan<byte> key,
        bool keyIsNull,
        int partitionCount,
        out bool usesStickyPartition)
    {
        usesStickyPartition = UsesStickyPartition(key, keyIsNull);
        return partitionCount == 1 ? 0 : PartitionMultiple(topic, key, partitionCount, usesStickyPartition);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PartitionMultiple(string topic, ReadOnlySpan<byte> key, int partitionCount, bool usesStickyPartition)
    {
        return usesStickyPartition
            ? _stickyPartitionTracker.GetOrAssign(topic, partitionCount)
            : Murmur2.Partition(key, partitionCount);
    }

    void IUniformStickyPartitioner.OnRecordAppended(string topic, int partition, int bytes, int partitionCount)
    {
        _stickyPartitionTracker.OnRecordAppended(topic, partition, bytes, partitionCount, _stickyBatchSize);
    }

    void IUniformStickyPartitioner.SetPartitionQueueByteProvider(Func<string, int, long> partitionQueueBytes)
    {
        _stickyPartitionTracker.SetPartitionQueueByteProvider(partitionQueueBytes);
    }

    void IUniformStickyPartitioner.SetRackLocalPartitionsProvider(Func<string, string, int, int[]> rackLocalPartitions)
    {
        _stickyPartitionTracker.SetRackLocalPartitionsProvider(rackLocalPartitions);
    }

    void IUniformStickyPartitioner.SetAvailablePartitionsProvider(Func<string, int, int[]> availablePartitions)
    {
        _stickyPartitionTracker.SetAvailablePartitionsProvider(availablePartitions);
    }

    private bool UsesStickyPartition(ReadOnlySpan<byte> key, bool keyIsNull)
    {
        return _ignoreKeys || keyIsNull || key.Length == 0;
    }
}

/// <summary>
/// Round-robin partitioner - cycles through partitions.
/// </summary>
public sealed class RoundRobinPartitioner : IPartitioner
{
    // Non-atomic increment is intentional: occasional duplicate reads are benign,
    // and distribution remains even over time without Interlocked contention.
    private uint _counter;

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return (int)(++_counter % (uint)partitionCount);
    }
}

/// <summary>
/// Random partitioner - ignores keys and distributes across partitions.
/// </summary>
public sealed class RandomPartitioner : IPartitioner
{
    private readonly RandomPartitionSelector _randomPartitionSelector = new();

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        return _randomPartitionSelector.NextPartition(partitionCount);
    }
}

/// <summary>
/// librdkafka consistent partitioner - CRC32 hash of key.
/// Null and empty keys map to the same partition.
/// </summary>
public sealed class ConsistentPartitioner : IPartitioner
{
    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return LibrdkafkaCrc32.Partition(key, partitionCount);
    }
}

/// <summary>
/// librdkafka consistent_random partitioner - CRC32 for non-empty keys, random for null or empty keys.
/// </summary>
public sealed class ConsistentRandomPartitioner : IPartitioner
{
    private readonly RandomPartitionSelector _randomPartitionSelector = new();

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return key.Length == 0
            ? _randomPartitionSelector.NextPartition(partitionCount)
            : LibrdkafkaCrc32.Partition(key, partitionCount);
    }
}

/// <summary>
/// librdkafka murmur2 partitioner - Java-compatible Murmur2 hash of key.
/// Null keys map to the hash of an empty key.
/// </summary>
public sealed class Murmur2Partitioner : IPartitioner
{
    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return Murmur2.Partition(key, partitionCount);
    }
}

/// <summary>
/// librdkafka murmur2_random partitioner - Murmur2 for non-null keys, random for null keys.
/// </summary>
public sealed class Murmur2RandomPartitioner : IPartitioner
{
    private readonly RandomPartitionSelector _randomPartitionSelector = new();

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return keyIsNull
            ? _randomPartitionSelector.NextPartition(partitionCount)
            : Murmur2.Partition(key, partitionCount);
    }
}

/// <summary>
/// librdkafka fnv1a partitioner - Sarama-compatible FNV-1a hash of key.
/// Null and empty keys map to the same partition.
/// </summary>
public sealed class Fnv1APartitioner : IPartitioner
{
    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return Fnv1A.Partition(key, partitionCount);
    }
}

/// <summary>
/// librdkafka fnv1a_random partitioner - FNV-1a for non-null keys, random for null keys.
/// </summary>
public sealed class Fnv1ARandomPartitioner : IPartitioner
{
    private readonly RandomPartitionSelector _randomPartitionSelector = new();

    public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        return keyIsNull
            ? _randomPartitionSelector.NextPartition(partitionCount)
            : Fnv1A.Partition(key, partitionCount);
    }
}

// Draws from Random.Shared's per-thread generators on .NET 6+, so producer threads never contend
// on one counter. netstandard2.0 has no thread-safe shared generator and keeps an atomic Weyl
// sequence.
internal sealed class RandomPartitionSelector
{
#if NET6_0_OR_GREATER
    // Instance methods keep one call shape with the netstandard2.0 build, which needs state.
#pragma warning disable CA1822
    public int NextPartition(int partitionCount)
    {
        return partitionCount == 1 ? 0 : Random.Shared.Next(partitionCount);
    }

    public ulong NextUInt64()
    {
        return unchecked((ulong)Random.Shared.NextInt64(long.MinValue, long.MaxValue));
    }
#pragma warning restore CA1822
#else
    private const int GoldenRatioIncrement = unchecked((int)0x9e3779b9);
    private const uint MixMultiplier1 = 0x7feb352d;
    private const uint MixMultiplier2 = 0x846ca68b;

    private const long GoldenRatioIncrement64 = unchecked((long)0x9e3779b97f4a7c15);
    private const ulong MixMultiplier64A = 0xbf58476d1ce4e5b9;
    private const ulong MixMultiplier64B = 0x94d049bb133111eb;

    private int _state = Environment.TickCount;
    private long _state64 = Environment.TickCount;

    public int NextPartition(int partitionCount)
    {
        if (partitionCount == 1)
        {
            return 0;
        }

        uint value = unchecked((uint)Interlocked.Add(ref _state, GoldenRatioIncrement));
        value ^= value >> 16;
        value *= MixMultiplier1;
        value ^= value >> 15;
        value *= MixMultiplier2;
        value ^= value >> 16;
        return (int)(value % (uint)partitionCount);
    }

    // SplitMix64 over an atomically advanced Weyl sequence.
    public ulong NextUInt64()
    {
        ulong value = unchecked((ulong)Interlocked.Add(ref _state64, GoldenRatioIncrement64));
        value = (value ^ (value >> 30)) * MixMultiplier64A;
        value = (value ^ (value >> 27)) * MixMultiplier64B;
        return value ^ (value >> 31);
    }
#endif
}

internal static class LibrdkafkaCrc32
{
    public static int Partition(ReadOnlySpan<byte> key, int partitionCount)
    {
        return (int)(Hash(key) % (uint)partitionCount);
    }

    public static uint Hash(ReadOnlySpan<byte> key)
    {
        return Crc32.HashToUInt32(key);
    }
}

internal static class Fnv1A
{
    private const uint Offset = 0x811c9dc5;
    private const uint Prime = 0x01000193;

    public static int Partition(ReadOnlySpan<byte> key, int partitionCount)
    {
        return (int)(Hash(key) % (uint)partitionCount);
    }

    public static uint Hash(ReadOnlySpan<byte> key)
    {
        uint hash = Offset;

        foreach (byte value in key)
        {
            hash ^= value;
            hash *= Prime;
        }

        int signedHash = unchecked((int)hash);
        return signedHash < 0
            ? unchecked((uint)-signedHash)
            : hash;
    }
}

/// <summary>
/// Murmur2 hash implementation (same as Java Kafka client).
/// </summary>
internal static class Murmur2
{
    private const uint Seed = 0x9747b28c;
    private const int M = 0x5bd1e995;
    private const int R = 24;
    private const uint PositiveMask = 0x7fff_ffff;
    private static readonly uint s_positiveEmptyKeyHash = Hash([]) & PositiveMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PartitionEmptyKey(int partitionCount)
    {
        return (int)(s_positiveEmptyKeyHash % (uint)partitionCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Partition(ReadOnlySpan<byte> key, int partitionCount)
    {
        return (int)((Hash(key) & PositiveMask) % (uint)partitionCount);
    }

    public static uint Hash(ReadOnlySpan<byte> data)
    {
        int length = data.Length;
        uint h = Seed ^ (uint)length;

        // Reads through the span's reference: offsets stay below length & ~3 (words) and length
        // (tail), so the bounds checks that span indexing would repeat per word are not needed.
        ref byte start = ref MemoryMarshal.GetReference(data);
        nint offset = 0;
        nint wordsEnd = length & ~3;

        while (offset < wordsEnd)
        {
            // Java reads each word little-endian regardless of the host's byte order.
            uint k = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref start, offset));
            if (!BitConverter.IsLittleEndian)
            {
                k = BinaryPrimitives.ReverseEndianness(k);
            }

            k *= M;
            k ^= k >> R;
            k *= M;

            h *= M;
            h ^= k;

            offset += 4;
        }

        switch (length & 3)
        {
            case 3:
                h ^= (uint)Unsafe.Add(ref start, offset + 2) << 16;
                goto case 2;
            case 2:
                h ^= (uint)Unsafe.Add(ref start, offset + 1) << 8;
                goto case 1;
            case 1:
                h ^= Unsafe.Add(ref start, offset);
                h *= M;
                break;
        }

        h ^= h >> 13;
        h *= M;
        h ^= h >> 15;

        return h;
    }
}
