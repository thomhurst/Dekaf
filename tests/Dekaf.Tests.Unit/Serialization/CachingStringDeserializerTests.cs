using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Serialization;

public class CachingStringDeserializerTests
{
    private const int KeyCacheMaxEntries = 16_384;
    private const int ValueCacheMaxEntries = 128;

    private static SerializationContext KeyContext(string topic = "test")
    {
        return new()
        {
            Topic = topic,
            Component = SerializationComponent.Key
        };
    }

    private static SerializationContext ValueContext(string topic = "test")
    {
        return new()
        {
            Topic = topic,
            Component = SerializationComponent.Value
        };
    }

    private static ReadOnlyMemory<byte> ToUtf8(string value)
    {
        return Encoding.UTF8.GetBytes(value);
    }

    private static CachingStringDeserializer CreateKeyCache()
    {
        return new(Serializers.String, maxCachedBytes: 128, maxCachedEntries: KeyCacheMaxEntries);
    }

    private static CachingStringDeserializer CreateValueCache()
    {
        return new(Serializers.String, maxCachedBytes: 4 * 1024, maxCachedEntries: ValueCacheMaxEntries);
    }

    /// <summary>
    /// Cycles a bounded key set through the deserializer until sampled reuse promotes
    /// the cache. One pass of hits contributes about keys/stride samples, so the
    /// promotion threshold is reached in a bounded number of passes.
    /// </summary>
    private static void PromoteWithBoundedKeys(
        CachingStringDeserializer deserializer,
        SerializationContext context,
        ReadOnlyMemory<byte>[] keys)
    {
        int maxPasses = 8 * CachingStringDeserializer.ObserveSampleStride
            * CachingStringDeserializer.PromoteSampledHits / keys.Length + 16;
        for (int pass = 0; pass < maxPasses && !deserializer.IsCacheEnabled; pass++)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                deserializer.Deserialize(keys[i], context);
            }
        }

        if (!deserializer.IsCacheEnabled)
        {
            throw new InvalidOperationException("Bounded key reuse did not promote the cache.");
        }
    }

    private static ReadOnlyMemory<byte>[] CreateKeys(string prefix, int count)
    {
        var keys = new ReadOnlyMemory<byte>[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = ToUtf8($"{prefix}-{i}");
        }

        return keys;
    }

    private static IDeserializer<string> GetDeserializerField(
        IKafkaConsumer<string, string> consumer,
        string fieldName)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{fieldName} field not found.");

        return (IDeserializer<string>)field.GetValue(consumer)!;
    }

    [Test]
    public async Task Cache_Uses128BitHashKeys()
    {
        FieldInfo cacheField = typeof(CachingStringDeserializer).GetField(
            "_cache",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_cache field not found.");
        FieldInfo entriesField = cacheField.FieldType.GetField(
            "Entries",
            BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Cache entries field not found.");

        Type keyType = entriesField.FieldType.GetGenericArguments()[0];

        FieldInfo[] keyWords = keyType
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(field => field.FieldType == typeof(ulong))
            .ToArray();

        await Assert.That(keyWords).Count().IsEqualTo(2);
    }

    [Test]
    public async Task ComputeHash_UsesFull128BitXxHash()
    {
        byte[] data = "partition-key-42"u8.ToArray();
        UInt128 expected = System.IO.Hashing.XxHash128.HashToUInt128(data);

        CachingStringDeserializer.Hash128Key key = CachingStringDeserializer.ComputeHash(data);

        await Assert.That(key.Low).IsEqualTo((ulong)expected);
        await Assert.That(key.High).IsEqualTo((ulong)(expected >> 64));
        await Assert.That(key.GetHashCode()).IsEqualTo(unchecked((int)(ulong)expected));
    }

    [Test]
    public async Task Hash128Key_EqualHashCodesWithDifferentHighWordsStayDistinct()
    {
        var first = new CachingStringDeserializer.Hash128Key(0x1234_5678UL, 1);
        var second = new CachingStringDeserializer.Hash128Key(0x1234_5678UL, 2);
        var entries = new Dictionary<CachingStringDeserializer.Hash128Key, string>
        {
            [first] = "first",
            [second] = "second"
        };

        await Assert.That(first.GetHashCode()).IsEqualTo(second.GetHashCode());
        await Assert.That(first.Equals(second)).IsFalse();
        await Assert.That(first.Equals((object)new CachingStringDeserializer.Hash128Key(0x1234_5678UL, 1))).IsTrue();
        await Assert.That(entries[first]).IsEqualTo("first");
        await Assert.That(entries[second]).IsEqualTo("second");
    }

    [Test]
    public async Task NewDeserializer_StartsDisabled_PlainDecodes()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte> data = ToUtf8("my-key");

        string first = sut.Deserialize(data, context);
        string second = sut.Deserialize(data, context);

        await Assert.That(sut.IsCacheEnabled).IsFalse();
        await Assert.That(first).IsEqualTo("my-key");
        // Observe mode decodes plainly; no cached instance is returned yet.
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
    }

    [Test]
    public async Task BoundedReuse_PromotesCache_ThenReturnsCachedReferences()
    {
        const int KeyCount = 1_000;
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte>[] keys = CreateKeys("bounded", KeyCount);

        PromoteWithBoundedKeys(sut, context, keys);

        // One pass fills the freshly promoted cache; the next pass must hit it.
        string[] references = new string[KeyCount];
        for (int i = 0; i < KeyCount; i++)
        {
            references[i] = sut.Deserialize(keys[i], context);
        }

        bool allReferencesCached = true;
        for (int i = 0; i < KeyCount; i++)
        {
            allReferencesCached &= ReferenceEquals(references[i], sut.Deserialize(keys[i], context));
        }

        await Assert.That(allReferencesCached).IsTrue();
    }

    [Test]
    public async Task MidCardinalityBoundedReuse_WithinCapacity_Promotes()
    {
        // 8,000 recurring keys: more than the observe window, well within the
        // 16,384-entry capacity. The reuse-detection table is sized to capacity, so
        // this working set must produce promotion evidence.
        const int KeyCount = 8_000;
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte>[] keys = CreateKeys("mid", KeyCount);

        PromoteWithBoundedKeys(sut, context, keys);

        await Assert.That(sut.IsCacheEnabled).IsTrue();
    }

    [Test]
    public async Task UniqueKeys_NeverPromote()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();

        for (int i = 0; i < 50_000; i++)
        {
            sut.Deserialize(ToUtf8($"unique-{i}"), context);
        }

        await Assert.That(sut.IsCacheEnabled).IsFalse();
    }

    [Test]
    public async Task ReuseDisappearing_DemotesCache()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        PromoteWithBoundedKeys(sut, context, CreateKeys("demote-warm", 64));

        // Admissions count as productive, so unique traffic must exhaust the cache
        // capacity before a window can score unproductive; then one more window
        // demotes, with slack.
        int uniqueLookups = KeyCacheMaxEntries + 3 * CachingStringDeserializer.DemoteWindowLookups;
        for (int i = 0; i < uniqueLookups; i++)
        {
            sut.Deserialize(ToUtf8($"demote-unique-{i}"), context);
        }

        await Assert.That(sut.IsCacheEnabled).IsFalse();
    }

    [Test]
    public async Task DemotedCache_RepromotesWhenReuseReturns()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte>[] keys = CreateKeys("cycle", 64);
        PromoteWithBoundedKeys(sut, context, keys);

        int uniqueLookups = KeyCacheMaxEntries + 3 * CachingStringDeserializer.DemoteWindowLookups;
        for (int i = 0; i < uniqueLookups; i++)
        {
            sut.Deserialize(ToUtf8($"cycle-unique-{i}"), context);
        }

        await Assert.That(sut.IsCacheEnabled).IsFalse();

        PromoteWithBoundedKeys(sut, context, keys);

        await Assert.That(sut.IsCacheEnabled).IsTrue();
    }

    [Test]
    public async Task CapacityStarvedReuse_DoesNotPromote()
    {
        // 500 recurring keys against a 16-entry cache: the reuse-detection radius is
        // scaled to capacity, so this must stay in plain-decode mode instead of
        // flapping through promote/demote cycles.
        var sut = new CachingStringDeserializer(
            Serializers.String,
            maxCachedBytes: 128,
            maxCachedEntries: 16);
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte>[] keys = CreateKeys("starved", 500);

        for (int pass = 0; pass < 100; pass++)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                sut.Deserialize(keys[i], context);
            }
        }

        await Assert.That(sut.IsCacheEnabled).IsFalse();
    }

    [Test]
    public async Task MaxCachedEntries_StopsNewEntries()
    {
        const int MaxEntries = 16;
        var sut = new CachingStringDeserializer(
            Serializers.String,
            maxCachedBytes: 128,
            maxCachedEntries: MaxEntries);
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte>[] keys = CreateKeys("cap", 8);

        PromoteWithBoundedKeys(sut, context, keys);

        // Promotion can land mid-pass, so admit the warm set explicitly, then fill
        // the remaining capacity with a second batch of distinct keys.
        for (int i = 0; i < keys.Length; i++)
        {
            sut.Deserialize(keys[i], context);
        }

        for (int i = 0; i < 8; i++)
        {
            ReadOnlyMemory<byte> data = ToUtf8($"cap-fill-{i}");
            sut.Deserialize(data, context);
        }

        // The next unique key should still return the correct value but not be cached.
        ReadOnlyMemory<byte> overflow = ToUtf8("overflow-key");
        string first = sut.Deserialize(overflow, context);
        string second = sut.Deserialize(overflow, context);

        await Assert.That(first).IsEqualTo("overflow-key");
        await Assert.That(second).IsEqualTo("overflow-key");
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
    }

    [Test]
    public async Task KeyLongerThan128Bytes_BypassesCache()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        string longKey = new string('x', 129); // 129 ASCII chars = 129 UTF-8 bytes
        ReadOnlyMemory<byte> data = ToUtf8(longKey);

        string first = sut.Deserialize(data, context);
        string second = sut.Deserialize(data, context);

        await Assert.That(first).IsEqualTo(longKey);
        // Oversized payloads are never observed or cached; plain decode each time.
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
    }

    [Test]
    public async Task OversizedKeys_DoNotContributePromotionEvidence()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        ReadOnlyMemory<byte> oversized = ToUtf8(new string('x', 129));

        for (int i = 0; i < 20_000; i++)
        {
            sut.Deserialize(oversized, context);
        }

        await Assert.That(sut.IsCacheEnabled).IsFalse();
    }

    [Test]
    public async Task EmptyData_BypassesCache()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();

        string result = sut.Deserialize(ReadOnlyMemory<byte>.Empty, context);

        await Assert.That(result).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task ObserveMode_AllocatesOnlyTheDecodedString()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        // Distinct warmup and measurement key ranges: replaying the warmup keys would
        // be genuine reuse and could legitimately promote the cache mid-measurement.
        ReadOnlyMemory<byte>[] warmupKeys = CreateKeys("alloc-warm", 8_192);
        ReadOnlyMemory<byte>[] keys = CreateKeys("alloc", 8_192);

        // Warm the code paths so JIT/tiering allocations do not pollute the measurement.
        for (int i = 0; i < warmupKeys.Length; i++)
        {
            sut.Deserialize(warmupKeys[i], context);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < keys.Length; i++)
        {
            sut.Deserialize(keys[i], context);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Each lookup allocates one short string (~40 B); sampling and the recent-hash
        // table must add nothing per lookup.
        await Assert.That(allocated).IsLessThan(keys.Length * 80L);
    }

    [Test]
    public async Task ConcurrentAccess_ReturnsCorrectValues()
    {
        CachingStringDeserializer sut = CreateKeyCache();
        SerializationContext context = KeyContext();
        string[] keys = Enumerable.Range(0, 100).Select(i => $"concurrent-key-{i}").ToArray();

        // Run concurrent deserialization from multiple threads.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 1000),
            new ParallelOptions { MaxDegreeOfParallelism = 8 },
            (i, _) =>
            {
                string key = keys[i % keys.Length];
                ReadOnlyMemory<byte> data = ToUtf8(key);
                string result = sut.Deserialize(data, context);
                if (result != key)
                {
                    throw new InvalidOperationException($"Expected '{key}' but got '{result}'");
                }

                return ValueTask.CompletedTask;
            });

        // Verify all keys still decode correctly after concurrent access.
        foreach (string key in keys)
        {
            string result = sut.Deserialize(ToUtf8(key), context);
            await Assert.That(result).IsEqualTo(key);
        }
    }

    [Test]
    public async Task ValueCache_RepeatedPayload_CachesAfterPromotion()
    {
        CachingStringDeserializer sut = CreateValueCache();
        SerializationContext context = ValueContext();
        string payload = new string('x', 1000);
        ReadOnlyMemory<byte> data = ToUtf8(payload);

        PromoteWithBoundedKeys(sut, context, [data]);

        string first = sut.Deserialize(data, context);
        string second = sut.Deserialize(data, context);

        await Assert.That(first).IsEqualTo(payload);
        await Assert.That(ReferenceEquals(first, second)).IsTrue();
    }

    [Test]
    public async Task ValueLongerThan4096Bytes_BypassesCache()
    {
        CachingStringDeserializer sut = CreateValueCache();
        SerializationContext context = ValueContext();
        string payload = new string('x', 4097);
        ReadOnlyMemory<byte> data = ToUtf8(payload);

        string first = sut.Deserialize(data, context);
        string second = sut.Deserialize(data, context);

        await Assert.That(first).IsEqualTo(payload);
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
    }

    [Test]
    public async Task ConsumerBuilder_DefaultStringKeyDeserializer_StartsInObserveMode()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("cache-test")
            .Build();

        IDeserializer<string> deserializer = GetDeserializerField(consumer, "_keyDeserializer");

        var caching = deserializer as CachingStringDeserializer;
        await Assert.That(caching).IsNotNull();
        await Assert.That(caching!.IsCacheEnabled).IsFalse();
    }

    [Test]
    public async Task ConsumerBuilder_DefaultStringValueDeserializer_DoesNotCacheValues()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("cache-test")
            .Build();

        IDeserializer<string> deserializer = GetDeserializerField(consumer, "_valueDeserializer");
        SerializationContext context = ValueContext();
        string payload = new string('x', 1000);
        ReadOnlyMemory<byte> data = ToUtf8(payload);

        string first = deserializer.Deserialize(data, context);
        string second = deserializer.Deserialize(data, context);

        await Assert.That(first).IsEqualTo(payload);
        await Assert.That(ReferenceEquals(first, second)).IsFalse();
    }

    [Test]
    public async Task ConsumerBuilder_WithCachedStringValues_CachesAfterPromotion()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("cache-test")
            .WithCachedStringValues()
            .Build();

        var deserializer = (CachingStringDeserializer)GetDeserializerField(consumer, "_valueDeserializer");
        SerializationContext context = ValueContext();
        string payload = new string('x', 1000);
        ReadOnlyMemory<byte> data = ToUtf8(payload);

        PromoteWithBoundedKeys(deserializer, context, [data]);

        string first = deserializer.Deserialize(data, context);
        string second = deserializer.Deserialize(data, context);

        await Assert.That(first).IsEqualTo(payload);
        await Assert.That(ReferenceEquals(first, second)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ConsumerBuilder_WithCachedStringValues_PreservesCustomDeserializer(bool cacheFirst)
    {
        var custom = new CountingStringDeserializer();
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("cache-test");

        await using IKafkaConsumer<string, string> consumer = cacheFirst
            ? builder.WithCachedStringValues().WithValueDeserializer(custom).Build()
            : builder.WithValueDeserializer(custom).WithCachedStringValues().Build();

        IDeserializer<string> deserializer = GetDeserializerField(consumer, "_valueDeserializer");
        SerializationContext context = ValueContext();
        ReadOnlyMemory<byte> data = ToUtf8("payload");

        string first = deserializer.Deserialize(data, context);
        string second = deserializer.Deserialize(data, context);

        await Assert.That(first).IsEqualTo("1:payload");
        await Assert.That(second).IsEqualTo("2:payload");
    }

    private sealed class CountingStringDeserializer : IDeserializer<string>
    {
        private int _calls;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return $"{++_calls}:{Encoding.UTF8.GetString(data.Span)}";
        }
    }
}
