using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Internal;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Steady-state cost of the byte-keyed string caches and header-routing lookups: the
/// caching key deserializer, the header-key/topic-name intern cache, header route value
/// lookup, and routed-header slot lookup.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 10, iterationCount: 10)]
public class CachingStringDeserializerBenchmarks
{
    // Long enough to exercise the observe-mode sampling and window-reset machinery,
    // while keeping total operations per invocation close to the original harness.
    private const int UniqueKeyCount = 512 * 1_024;
    private const int UniquePassCount = 2;
    private const int BoundedKeyCount = 1_000;
    private const int InternKeyCount = 8;
    private const int RouteCount = 8;

    private readonly SerializationContext _context = new()
    {
        Topic = "cache-benchmark",
        Component = SerializationComponent.Key
    };
    private readonly CachingStringDeserializer _repeatedDeserializer =
        new(Serializers.String,
            CachingStringDeserializer.DefaultKeyCacheMaxBytes,
            CachingStringDeserializer.DefaultKeyCacheMaxEntries);
    private readonly CachingStringDeserializer _boundedDeserializer =
        new(Serializers.String,
            CachingStringDeserializer.DefaultKeyCacheMaxBytes,
            CachingStringDeserializer.DefaultKeyCacheMaxEntries);
    private ReadOnlyMemory<byte>[] _uniqueKeys = null!;
    private ReadOnlyMemory<byte>[] _boundedKeys = null!;
    private ReadOnlyMemory<byte> _repeatedKey;
    private readonly Utf8StringInternCache _internCache = new(maxCachedEntries: 128, maxCachedBytes: 256);
    private byte[][] _internKeys = null!;
    private HeaderRoutingDeserializer<int> _router = null!;
    private Header[][] _routedHeaders = null!;
    private RecordHeaderRoutingPlan _twoNamePlan = null!;
    private string[] _decodedSlotNames = null!;

    [GlobalSetup]
    public void Setup()
    {
        _uniqueKeys = new ReadOnlyMemory<byte>[UniqueKeyCount];
        for (int i = 0; i < _uniqueKeys.Length; i++)
        {
            _uniqueKeys[i] = Encoding.UTF8.GetBytes($"unique-key-{i}");
        }

        _boundedKeys = new ReadOnlyMemory<byte>[BoundedKeyCount];
        for (int i = 0; i < _boundedKeys.Length; i++)
        {
            _boundedKeys[i] = Encoding.UTF8.GetBytes($"bounded-key-{i}");
        }

        // Promote the cache, then one more pass so every key is admitted and the
        // benchmark measures pure hits.
        CachingDeserializerWarmup.PromoteOrThrow(_boundedDeserializer, _context, _boundedKeys);
        for (int i = 0; i < _boundedKeys.Length; i++)
        {
            _boundedDeserializer.Deserialize(_boundedKeys[i], _context);
        }

        _repeatedKey = Encoding.UTF8.GetBytes("repeated-key");
        CachingDeserializerWarmup.PromoteOrThrow(_repeatedDeserializer, _context, [_repeatedKey]);

        _internKeys = new byte[InternKeyCount][];
        for (int i = 0; i < _internKeys.Length; i++)
        {
            _internKeys[i] = Encoding.UTF8.GetBytes($"header-key-{i}");
            _ = _internCache.Intern(_internKeys[i]);
        }

        var routes = new HeaderDeserializerRoute<int>[RouteCount];
        _routedHeaders = new Header[RouteCount][];
        for (int i = 0; i < routes.Length; i++)
        {
            byte[] routeValue = Encoding.UTF8.GetBytes($"com.example.Event{i}");
            routes[i] = new HeaderDeserializerRoute<int>(routeValue, Serializers.Int32);
            _routedHeaders[i] = [new Header("event-type", routeValue.ToArray())];
        }

        _router = new HeaderRoutingDeserializer<int>("event-type", Serializers.Int32, routes);

        var schemaRouter = new HeaderRoutingDeserializer<int>("schema", Serializers.Int32);
        var typeRouter = new HeaderRoutingDeserializer<int>(
            "event-type",
            schemaRouter,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), Serializers.Int32));
        _twoNamePlan = RecordHeaderRoutingPlan.Create(Serializers.Int32, typeRouter)!;
        // Decoded wire keys are equal to, but never the same instance as, configured names.
        _decodedSlotNames = [new string("event-type".AsSpan()), new string("schema".AsSpan()), new string("other".AsSpan())];
    }

    [Benchmark(OperationsPerInvoke = UniqueKeyCount * UniquePassCount)]
    public int UniqueKeys()
    {
        int characters = 0;
        for (int pass = 0; pass < UniquePassCount; pass++)
        {
            var deserializer = new CachingStringDeserializer(
                Serializers.String,
                CachingStringDeserializer.DefaultKeyCacheMaxBytes,
                CachingStringDeserializer.DefaultKeyCacheMaxEntries);
            for (int i = 0; i < _uniqueKeys.Length; i++)
            {
                characters += deserializer.Deserialize(_uniqueKeys[i], _context).Length;
            }
        }

        return characters;
    }

    [Benchmark(OperationsPerInvoke = BoundedKeyCount)]
    public int BoundedReusableKeys()
    {
        int characters = 0;
        for (int i = 0; i < _boundedKeys.Length; i++)
        {
            characters += _boundedDeserializer.Deserialize(_boundedKeys[i], _context).Length;
        }

        return characters;
    }

    [Benchmark]
    public string RepeatedKey()
    {
        return _repeatedDeserializer.Deserialize(_repeatedKey, _context);
    }

    [Benchmark(OperationsPerInvoke = InternKeyCount)]
    public int InternCachedKeys()
    {
        int characters = 0;
        for (int i = 0; i < _internKeys.Length; i++)
        {
            characters += _internCache.Intern(_internKeys[i]).Length;
        }

        return characters;
    }

    [Benchmark(OperationsPerInvoke = RouteCount)]
    public int HeaderRouteValueLookup()
    {
        int total = 0;
        ReadOnlyMemory<byte> data = _repeatedKey[..4];
        for (int i = 0; i < _routedHeaders.Length; i++)
        {
            total += _router.DeserializeWithHeaders(data, _context, _routedHeaders[i]);
        }

        return total;
    }

    [Benchmark(OperationsPerInvoke = 3)]
    public int RoutedHeaderSlotLookup()
    {
        int found = 0;
        for (int i = 0; i < _decodedSlotNames.Length; i++)
        {
            if (_twoNamePlan.TryGetSlot(_decodedSlotNames[i], out int slot))
            {
                found += slot + 1;
            }
        }

        return found;
    }
}
