using Dekaf.Internal;

namespace Dekaf.Tests.Unit.Internal;

public sealed class Utf8StringInternCacheTests
{
    [Test]
    public async Task InternUncached_OversizedKeyRetainsDecodeOnlyBehavior()
    {
        var cache = new Utf8StringInternCache(maxCachedEntries: 1, maxCachedBytes: 4);
        bool hit = cache.TryGetCached("longer"u8, out _, out ulong hash);
        string first = cache.InternUncached("longer"u8, hash);
        string second = cache.InternUncached("longer"u8, hash);
        bool cached = cache.TryGetCached("longer"u8, out _, out _);

        await Assert.That(hit).IsFalse();
        await Assert.That(cached).IsFalse();
        await Assert.That(first).IsEqualTo("longer");
        await Assert.That(second).IsEqualTo(first);
        await Assert.That(second).IsNotSameReferenceAs(first);
    }

    [Test]
    public async Task InternUncached_UsesLookupHashAndPreservesCompetingAdmission()
    {
        var cache = new Utf8StringInternCache(maxCachedEntries: 3, maxCachedBytes: 64);
        bool miss = cache.TryGetCached("first"u8, out _, out ulong firstHash);
        string first = cache.InternUncached("first"u8, firstHash);
        string cached = cache.Intern("first"u8);
        bool secondMiss = cache.TryGetCached("second"u8, out _, out ulong secondHash);
        string competing = cache.Intern("second"u8);
        string second = cache.InternUncached("second"u8, secondHash);

        await Assert.That(miss).IsFalse();
        await Assert.That(secondMiss).IsFalse();
        await Assert.That(cached).IsSameReferenceAs(first);
        await Assert.That(second).IsSameReferenceAs(competing);
    }

    [Test]
    public async Task TryGetCached_MissesDoNotDecodeOrConsumeCapacity()
    {
        var cache = new Utf8StringInternCache(maxCachedEntries: 1, maxCachedBytes: 6);
        bool missing = cache.TryGetCached("absent"u8, out _, out _);
        bool tooLong = cache.TryGetCached("oversize"u8, out _, out _);
        bool empty = cache.TryGetCached([], out string emptyValue, out _);
        string first = cache.Intern("cached"u8);
        bool hit = cache.TryGetCached("cached"u8, out string cached, out _);
        _ = cache.Intern("filled"u8);
        bool overflow = cache.TryGetCached("filled"u8, out _, out _);

        await Assert.That(missing).IsFalse();
        await Assert.That(tooLong).IsFalse();
        await Assert.That(empty).IsTrue();
        await Assert.That(emptyValue).IsEqualTo(string.Empty);
        await Assert.That(hit).IsTrue();
        await Assert.That(cached).IsSameReferenceAs(first);
        await Assert.That(overflow).IsFalse();
    }

    [Test]
    public async Task Intern_EntryLimitExceeded_DecodesWithoutCaching()
    {
        var cache = new Utf8StringInternCache(maxCachedEntries: 1, maxCachedBytes: 64);
        byte[] cachedBytes = "cached"u8.ToArray();
        byte[] overflowBytes = "overflow"u8.ToArray();

        string cached = cache.Intern(cachedBytes);
        string cachedAgain = cache.Intern(cachedBytes);
        string overflow = cache.Intern(overflowBytes);
        string overflowAgain = cache.Intern(overflowBytes);

        await Assert.That(cachedAgain).IsSameReferenceAs(cached);
        await Assert.That(overflow).IsEqualTo("overflow");
        await Assert.That(overflowAgain).IsEqualTo("overflow");
        await Assert.That(overflowAgain).IsNotSameReferenceAs(overflow);
    }
}
