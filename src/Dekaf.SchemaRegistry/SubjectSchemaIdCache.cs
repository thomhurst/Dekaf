using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dekaf.Serialization;

namespace Dekaf.SchemaRegistry;

internal sealed class SubjectSchemaIdCache
{
    internal const int FixedOverflowCapacity = 9;
    internal const int TurnoverCapacity = 4;
    internal const int TurnoverRetentionCapacity = TurnoverCapacity * 2;

    // Match CachingStringDeserializer: fixed topic sets stay cached,
    // dynamic topic names cannot grow without bound.
    internal const int MaxCachedEntries = 16_384;

    private readonly ConcurrentDictionary<SubjectSchemaIdCacheKey, CachedEntry> _cache = new();
    private CachedEntry? _last;
    private CachedEntry? _overflowFirst;
    private CachedEntry? _overflowSecond;
    private CachedEntry? _overflowThird;
    private CachedEntry? _overflowFourth;
    private int _cacheCount;
    private int _turnoverCursor = -1;
    private readonly TurnoverEntry[] _turnover = CreateTurnoverSlots();
    private CachedEntry? _overflowFifth;
    private CachedEntry? _overflowSixth;
    private CachedEntry? _overflowSeventh;
    private CachedEntry? _overflowEighth;
    private CachedEntry? _overflowNinth;
    private int _turnoverCount;

    internal int CachedEntryCount => Volatile.Read(ref _cacheCount);

    internal SubjectSchemaIdCacheEntry GetOrAdd<TState>(
        string topic,
        bool isKey,
        TState state,
        Func<TState, string, bool, string> getSubjectName,
        Func<TState, string, SubjectSchemaIdCacheValue> getSchema)
    {
        var key = new SubjectSchemaIdCacheKey(topic, isKey);
        if (TryGetCached(key, out SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        string subject = getSubjectName(state, topic, isKey);
        SubjectSchemaIdCacheValue schema = getSchema(state, subject);
        return Cache(key, subject, schema.SchemaId, schema.Schema, schema.SchemaGuidFrame);
    }

    internal SubjectSchemaIdCacheEntry GetOrAdd<TState>(
        string topic,
        bool isKey,
        TState state,
        Func<TState, string, bool, SubjectSchemaIdCacheEntry> resolve)
    {
        var key = new SubjectSchemaIdCacheKey(topic, isKey);
        if (TryGetCached(key, out SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        SubjectSchemaIdCacheEntry resolved = resolve(state, topic, isKey);
        return Cache(
            key,
            resolved.Subject,
            resolved.SchemaId,
            resolved.Schema,
            resolved.SchemaGuidFrame);
    }

    internal bool TryGet(
        string topic,
        bool isKey,
        out SubjectSchemaIdCacheEntry entry)
    {
        return TryGetCached(new SubjectSchemaIdCacheKey(topic, isKey), out entry);
    }

    // Avro serialization benefits from expanding this outer lookup; forcing the
    // same expansion on every serializer regresses their measured fast paths.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetInline(
        string topic,
        bool isKey,
        out SubjectSchemaIdCacheEntry entry)
    {
        return TryGetCached(new SubjectSchemaIdCacheKey(topic, isKey), out entry);
    }

    // Preserve the four-slot fast path before the dictionary. Keep the secondary
    // and turnover tiers out of this method so common-path code size stays fixed.
    private bool TryGetCached(in SubjectSchemaIdCacheKey key, out SubjectSchemaIdCacheEntry entry)
    {
        CachedEntry? last = Volatile.Read(ref _last);
        if (last is not null && last.Key.Equals(key))
        {
            entry = last.Value;
            return true;
        }

        CachedEntry? overflowFirst = Volatile.Read(ref _overflowFirst);
        if (overflowFirst is not null && overflowFirst.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowFirst);
            entry = overflowFirst.Value;
            return true;
        }

        CachedEntry? overflowSecond = Volatile.Read(ref _overflowSecond);
        if (overflowSecond is not null && overflowSecond.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowSecond);
            entry = overflowSecond.Value;
            return true;
        }

        CachedEntry? overflowThird = Volatile.Read(ref _overflowThird);
        if (overflowThird is not null && overflowThird.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowThird);
            entry = overflowThird.Value;
            return true;
        }

        CachedEntry? overflowFourth = Volatile.Read(ref _overflowFourth);
        if (overflowFourth is not null && overflowFourth.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowFourth);
            entry = overflowFourth.Value;
            return true;
        }

        if (_cache.TryGetValue(key, out CachedEntry? cached))
        {
            Volatile.Write(ref _last, cached);
            entry = cached.Value;
            return true;
        }

        return TryGetSecondary(key, out entry);
    }

    private bool TryGetSecondary(
        in SubjectSchemaIdCacheKey key,
        out SubjectSchemaIdCacheEntry entry)
    {
        CachedEntry? overflowFifth = Volatile.Read(ref _overflowFifth);
        if (overflowFifth is not null && overflowFifth.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowFifth);
            entry = overflowFifth.Value;
            return true;
        }

        CachedEntry? overflowSixth = Volatile.Read(ref _overflowSixth);
        if (overflowSixth is not null && overflowSixth.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowSixth);
            entry = overflowSixth.Value;
            return true;
        }

        CachedEntry? overflowSeventh = Volatile.Read(ref _overflowSeventh);
        if (overflowSeventh is not null && overflowSeventh.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowSeventh);
            entry = overflowSeventh.Value;
            return true;
        }

        CachedEntry? overflowEighth = Volatile.Read(ref _overflowEighth);
        if (overflowEighth is not null && overflowEighth.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowEighth);
            entry = overflowEighth.Value;
            return true;
        }

        CachedEntry? overflowNinth = Volatile.Read(ref _overflowNinth);
        if (overflowNinth is not null && overflowNinth.Key.Equals(key))
        {
            Volatile.Write(ref _last, overflowNinth);
            entry = overflowNinth.Value;
            return true;
        }

        int hashCode = key.GetHashCode();
        for (int index = 0; index < TurnoverCapacity; index++)
        {
            if (_turnover[index].TryGet(key, hashCode, out entry))
            {
                return true;
            }
        }

        return TryGetRetained(key, hashCode, out entry);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetRetained(
        in SubjectSchemaIdCacheKey key,
        int hashCode,
        out SubjectSchemaIdCacheEntry entry)
    {
        for (int index = 0; index < TurnoverCapacity; index++)
        {
            if (_turnover[index].TryGetRetained(key, hashCode, out entry))
            {
                return true;
            }
        }

        entry = default;
        return false;
    }

    internal SubjectSchemaIdCacheEntry CacheEntry(
        string topic,
        bool isKey,
        string subject,
        in SubjectSchemaIdCacheValue value)
    {
        return Cache(
            new SubjectSchemaIdCacheKey(topic, isKey),
            subject,
            value.SchemaId,
            value.Schema,
            value.SchemaGuidFrame);
    }

    internal SubjectSchemaIdCacheEntry CacheEntry(
        string topic,
        bool isKey,
        string subject,
        int schemaId,
        Schema schema,
        byte[]? schemaGuidFrame = null)
    {
        return Cache(new SubjectSchemaIdCacheKey(topic, isKey), subject, schemaId, schema, schemaGuidFrame);
    }

    internal static SubjectSchemaIdCacheEntry FromAdmission(
        string topic,
        bool isKey,
        in SerializerPreparationAdmission admission)
    {
        return new(
            new SubjectSchemaIdCacheKey(topic, isKey),
            admission.Subject!,
            admission.SchemaId,
            (Schema)admission.Schema!,
            admission.SchemaGuidFrame);
    }

    private SubjectSchemaIdCacheEntry Cache(
        SubjectSchemaIdCacheKey key,
        string? subject,
        int schemaId,
        Schema? schema,
        byte[]? schemaGuidFrame)
    {
        if (TryGetCached(key, out SubjectSchemaIdCacheEntry existing))
        {
            return existing;
        }

        var entry = new SubjectSchemaIdCacheEntry(key, subject, schemaId, schema, schemaGuidFrame);
        if (TryReserveCacheSlot())
        {
            var cached = new CachedEntry(entry);
            if (_cache.TryAdd(key, cached))
            {
                Volatile.Write(ref _last, cached);
                return entry;
            }

            Interlocked.Decrement(ref _cacheCount);
            if (TryGetCached(key, out existing))
            {
                return existing;
            }
        }

        return PublishOverflow(entry);
    }

    private SubjectSchemaIdCacheEntry PublishOverflow(SubjectSchemaIdCacheEntry entry)
    {
        CachedEntry? candidate = null;
        if (TryPublishFixed(ref _overflowFirst, entry, ref candidate, out SubjectSchemaIdCacheEntry cached) ||
            TryPublishFixed(ref _overflowSecond, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowThird, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowFourth, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowFifth, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowSixth, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowSeventh, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowEighth, entry, ref candidate, out cached) ||
            TryPublishFixed(ref _overflowNinth, entry, ref candidate, out cached))
        {
            return cached;
        }

        int hashCode = entry.Key.GetHashCode();
        if (Volatile.Read(ref _turnoverCount) >= TurnoverCapacity)
        {
            for (int index = 0; index < TurnoverCapacity; index++)
            {
                if (_turnover[index].TryGet(entry.Key, hashCode, out cached))
                {
                    return cached;
                }
            }

            if (TryGetRetained(entry.Key, hashCode, out cached))
            {
                return cached;
            }

            return PublishTurnover(entry, hashCode);
        }

        for (int index = 0; index < TurnoverCapacity; index++)
        {
            TurnoverEntry turnover = _turnover[index];
            if (turnover.TryGet(entry.Key, hashCode, out cached))
            {
                return cached;
            }

            if (turnover.TryPublishEmpty(entry, hashCode))
            {
                Interlocked.Increment(ref _turnoverCount);
                return entry;
            }

            if (turnover.TryGet(entry.Key, hashCode, out cached))
            {
                return cached;
            }
        }

        return PublishTurnover(entry, hashCode);
    }

    private SubjectSchemaIdCacheEntry PublishTurnover(
        SubjectSchemaIdCacheEntry entry,
        int hashCode)
    {
        int startIndex = Interlocked.Increment(ref _turnoverCursor);
        for (int attempt = 0; attempt < TurnoverCapacity; attempt++)
        {
            int index = (startIndex + attempt) & (TurnoverCapacity - 1);
            if (_turnover[index].TryPublish(entry, hashCode))
            {
                break;
            }
        }

        return entry;
    }

    private bool TryPublishFixed(
        ref CachedEntry? slot,
        SubjectSchemaIdCacheEntry entry,
        ref CachedEntry? candidate,
        out SubjectSchemaIdCacheEntry cachedEntry)
    {
        CachedEntry? cached = Volatile.Read(ref slot);
        if (cached is null)
        {
            candidate ??= new CachedEntry(entry);
            cached = Interlocked.CompareExchange(ref slot, candidate, null);
            if (cached is null)
            {
                Volatile.Write(ref _last, candidate);
                cachedEntry = entry;
                return true;
            }
        }

        if (cached.Key.Equals(entry.Key))
        {
            Volatile.Write(ref _last, cached);
            cachedEntry = cached.Value;
            return true;
        }

        cachedEntry = default;
        return false;
    }

    private static TurnoverEntry[] CreateTurnoverSlots()
    {
        var slots = new TurnoverEntry[TurnoverCapacity];
        for (int index = 0; index < slots.Length; index++)
        {
            slots[index] = new TurnoverEntry();
        }

        return slots;
    }

    private bool TryReserveCacheSlot()
    {
        while (true)
        {
            int count = Volatile.Read(ref _cacheCount);
            if (count >= MaxCachedEntries)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _cacheCount, count + 1, count) == count)
            {
                return true;
            }
        }
    }

    internal readonly record struct SubjectSchemaIdCacheKey(string Topic, bool IsKey);

    internal readonly record struct SubjectSchemaIdCacheValue(
        int SchemaId,
        Schema? Schema,
        byte[]? SchemaGuidFrame = null);

    internal readonly record struct SubjectSchemaIdCacheEntry(
        SubjectSchemaIdCacheKey Key,
        string? Subject,
        int SchemaId,
        Schema? Schema,
        byte[]? SchemaGuidFrame = null);

    private sealed class CachedEntry(SubjectSchemaIdCacheEntry value)
    {
        internal SubjectSchemaIdCacheKey Key => Value.Key;
        internal SubjectSchemaIdCacheEntry Value
        {
            get;
        } = value;
    }

    private sealed class TurnoverEntry
    {
        private SubjectSchemaIdCacheEntry _firstValue;
        private SubjectSchemaIdCacheEntry _secondValue;
        private int _firstHashCode;
        private int _secondHashCode;
        private int _activeIndex;
        private int _version;

        internal bool TryGet(
            in SubjectSchemaIdCacheKey key,
            int hashCode,
            out SubjectSchemaIdCacheEntry value)
        {
            int version = Volatile.Read(ref _version);
            if (version is 0 or 1)
            {
                value = default;
                return false;
            }

            int activeIndex = Volatile.Read(ref _activeIndex);
            int candidateHashCode = activeIndex == 0 ? _firstHashCode : _secondHashCode;
            if (candidateHashCode != hashCode)
            {
                value = default;
                return false;
            }

            SubjectSchemaIdCacheEntry candidate = activeIndex == 0 ? _firstValue : _secondValue;
            ReadBarrier();
            if (activeIndex != Volatile.Read(ref _activeIndex)
                || version != Volatile.Read(ref _version)
                || !candidate.Key.Equals(key))
            {
                value = default;
                return false;
            }

            value = candidate;
            return true;
        }

        internal bool TryGetRetained(
            in SubjectSchemaIdCacheKey key,
            int hashCode,
            out SubjectSchemaIdCacheEntry value)
        {
            int version = Volatile.Read(ref _version);
            if (version == 0 || (version & 1) != 0)
            {
                value = default;
                return false;
            }

            int activeIndex = Volatile.Read(ref _activeIndex);
            int retainedIndex = activeIndex ^ 1;
            int candidateHashCode = retainedIndex == 0 ? _firstHashCode : _secondHashCode;
            if (candidateHashCode != hashCode)
            {
                value = default;
                return false;
            }

            SubjectSchemaIdCacheEntry candidate = retainedIndex == 0 ? _firstValue : _secondValue;
            ReadBarrier();
            if (activeIndex != Volatile.Read(ref _activeIndex)
                || version != Volatile.Read(ref _version)
                || !candidate.Key.Equals(key))
            {
                value = default;
                return false;
            }

            value = candidate;
            return true;
        }

        // The candidate copy is a multi-word plain load. A volatile read is only an acquire, so on
        // weakly ordered CPUs (ARM64) those earlier loads may complete after the validating re-reads
        // of _activeIndex/_version and observe a concurrent publish, tearing the entry. This barrier
        // orders the copy before validation. It runs only on turnover lookups whose hash matched.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadBarrier()
        {
            Volatile.ReadBarrier();
        }

        internal bool TryPublish(SubjectSchemaIdCacheEntry value, int hashCode)
        {
            int version = Volatile.Read(ref _version);
            if ((version & 1) != 0
                || Interlocked.CompareExchange(ref _version, unchecked(version + 1), version) != version)
            {
                return false;
            }

            // Readers keep using the active buffer while this inactive buffer is populated.
            int nextIndex = Volatile.Read(ref _activeIndex) ^ 1;
            if (nextIndex == 0)
            {
                _firstValue = value;
                _firstHashCode = hashCode;
            }
            else
            {
                _secondValue = value;
                _secondHashCode = hashCode;
            }

            Volatile.Write(ref _activeIndex, nextIndex);
            int publishedVersion = unchecked(version + 2);
            Volatile.Write(ref _version, publishedVersion == 0 ? 2 : publishedVersion);
            return true;
        }

        internal bool TryPublishEmpty(SubjectSchemaIdCacheEntry value, int hashCode)
        {
            if (Interlocked.CompareExchange(ref _version, 1, 0) != 0)
            {
                return false;
            }

            _firstValue = value;
            _firstHashCode = hashCode;
            Volatile.Write(ref _activeIndex, 0);
            Volatile.Write(ref _version, 2);
            return true;
        }
    }
}
