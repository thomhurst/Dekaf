using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Text;

namespace Dekaf.Internal;

/// <summary>
/// Bounded UTF-8 byte-keyed string intern cache.
/// Avoids allocating a string when repeated protocol names are already cached.
/// </summary>
/// <remarks>
/// A small direct-mapped table indexed by the low hash bits sits in front of the dictionary,
/// so a warmed lookup is one hash, one array load and one byte comparison. Slots are
/// overwritten on conflict; every hit is still verified against the entry's bytes, so a
/// stale or racing slot can only cost a dictionary probe, never return a wrong value.
/// </remarks>
internal sealed class Utf8StringInternCache
{
    /// <summary>Slots in the direct-mapped table: covers the common working set of
    /// header keys and topic names in 512 B per cache.</summary>
    internal const int FastTableSlots = 64;

    private readonly ConcurrentDictionary<ulong, CacheEntry> _cache = new();
    private readonly CacheEntry?[] _fastTable = new CacheEntry?[FastTableSlots];
    private readonly int _maxCachedEntries;
    private readonly int _maxCachedBytes;
    private readonly Func<string, string>? _canonicalize;
    private readonly bool _cacheLastEntry;
    private CacheEntry? _lastEntry;
    private int _count;

    internal Utf8StringInternCache(
        int maxCachedEntries,
        int maxCachedBytes,
        Func<string, string>? canonicalize = null,
        bool cacheLastEntry = false)
    {
        _maxCachedEntries = maxCachedEntries;
        _maxCachedBytes = maxCachedBytes;
        _canonicalize = canonicalize;
        _cacheLastEntry = cacheLastEntry;
    }

    internal string Intern(ReadOnlyMemory<byte> utf8Bytes)
    {
        return Intern(utf8Bytes.Span);
    }

    internal string Intern(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.Length == 0)
        {
            return string.Empty;
        }

        if (utf8Bytes.Length > _maxCachedBytes)
        {
            return Decode(utf8Bytes);
        }

        if (_cacheLastEntry)
        {
            CacheEntry? lastEntry = Volatile.Read(ref _lastEntry);
            if (lastEntry is not null && lastEntry.Matches(utf8Bytes))
            {
                return lastEntry.Value;
            }
        }

        ulong hash = Hash(utf8Bytes);
        if (TryGetEntry(utf8Bytes, hash, out CacheEntry? entry))
        {
            if (_cacheLastEntry)
            {
                Volatile.Write(ref _lastEntry, entry);
            }

            return entry.Value;
        }

        return InternUncached(utf8Bytes, hash);
    }

    /// <summary>Decodes a lookup miss using the hash returned by <see cref="TryGetCached"/>.</summary>
    internal string InternUncached(ReadOnlySpan<byte> utf8Bytes, ulong hash)
    {
        if (utf8Bytes.Length == 0)
        {
            return string.Empty;
        }

        if (utf8Bytes.Length > _maxCachedBytes)
        {
            return Decode(utf8Bytes);
        }

        string value = Decode(utf8Bytes);
        if (Volatile.Read(ref _count) >= _maxCachedEntries)
        {
            return value;
        }

        var newEntry = new CacheEntry(hash, utf8Bytes.ToArray(), value);
        if (_cache.TryAdd(hash, newEntry))
        {
            Interlocked.Increment(ref _count);
            SetFastSlot(hash, newEntry);
            if (_cacheLastEntry)
            {
                Volatile.Write(ref _lastEntry, newEntry);
            }
        }
        else if (TryGetEntry(utf8Bytes, hash, out CacheEntry? entry))
        {
            if (_cacheLastEntry)
            {
                Volatile.Write(ref _lastEntry, entry);
            }

            return entry.Value;
        }

        return value;
    }

    /// <summary>Looks up an existing value without decoding or populating the cache.</summary>
    internal bool TryGetCached(ReadOnlySpan<byte> utf8Bytes, out string value, out ulong hash)
    {
        hash = 0;
        if (utf8Bytes.Length == 0)
        {
            value = string.Empty;
            return true;
        }

        if (utf8Bytes.Length <= _maxCachedBytes)
        {
            hash = Hash(utf8Bytes);
            if (TryGetEntry(utf8Bytes, hash, out CacheEntry? entry))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Hash(ReadOnlySpan<byte> utf8Bytes)
    {
        return XxHash3.HashToUInt64(utf8Bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetEntry(ReadOnlySpan<byte> utf8Bytes, ulong hash, [NotNullWhen(true)] out CacheEntry? entry)
    {
        CacheEntry?[] fastTable = _fastTable;
        entry = fastTable[(int)hash & (fastTable.Length - 1)];
        if (entry is not null && entry.Hash == hash && entry.Matches(utf8Bytes))
        {
            return true;
        }

        return TryGetEntrySlow(utf8Bytes, hash, out entry);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetEntrySlow(ReadOnlySpan<byte> utf8Bytes, ulong hash, [NotNullWhen(true)] out CacheEntry? entry)
    {
        if (_cache.TryGetValue(hash, out entry) && entry.Matches(utf8Bytes))
        {
            SetFastSlot(hash, entry);
            return true;
        }

        entry = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetFastSlot(ulong hash, CacheEntry entry)
    {
        CacheEntry?[] fastTable = _fastTable;
        Volatile.Write(ref fastTable[(int)hash & (fastTable.Length - 1)], entry);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string Decode(ReadOnlySpan<byte> utf8Bytes)
    {
        string value = Encoding.UTF8.GetString(utf8Bytes);
        return _canonicalize is null ? value : _canonicalize(value);
    }

    private sealed class CacheEntry(ulong hash, byte[] utf8Bytes, string value)
    {
        private readonly byte[] _utf8Bytes = utf8Bytes;
        internal ulong Hash
        {
            get;
        } = hash;
        internal string Value
        {
            get;
        } = value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Matches(ReadOnlySpan<byte> utf8Bytes)
        {
            return utf8Bytes.SequenceEqual(_utf8Bytes);
        }
    }
}
