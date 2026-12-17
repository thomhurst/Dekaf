using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;

namespace Dekaf.Tests.Unit.Serialization;

public sealed class HeaderRoutingDeserializerTests
{
    [Test]
    public async Task Deserialize_KnownHeaderValueUsesMatchingChild()
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        Header[] headers = new[] { new Header("event-type", "created"u8.ToArray()) };

        string result = router.DeserializeWithHeaders("payload"u8.ToArray(), CreateContext(), headers);

        await Assert.That(result).IsEqualTo("created:payload");
    }

    [Test]
    public async Task Deserialize_SerializationContextHeadersUsesMatchingChild()
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("event-type", "created");

        string result = router.Deserialize("payload"u8.ToArray(), context);

        await Assert.That(result).IsEqualTo("created:payload");
    }

    [Test]
    public async Task Deserialize_ReusedRouteBufferPreservesOriginalRoute()
    {
        byte[] buffer = "[cat]"u8.ToArray();
        Memory<byte> routeValue = buffer.AsMemory(1, 3);
        var router = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(routeValue, new PrefixDeserializer("child")));

        "dog"u8.CopyTo(routeValue.Span);

        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("event-type", "cat");
        string original = router.Deserialize("payload"u8.ToArray(), context);
        context.Headers = Headers.Create("event-type", "dog");
        string replacement = router.Deserialize("payload"u8.ToArray(), context);

        await Assert.That(original).IsEqualTo("child:payload");
        await Assert.That(replacement).IsEqualTo("fallback:payload");
    }

    [Test]
    [Arguments("created")]
    [Arguments("unknown")]
    public async Task Deserialize_ClearsCallerOwnedHeadersBeforeLeaf(string routeValue)
    {
        var leaf = new HeaderPresenceDeserializer();
        var router = new HeaderRoutingDeserializer<string>(
            "event-type",
            leaf,
            new HeaderDeserializerRoute<string>("created"u8.ToArray(), leaf));
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("event-type", routeValue);

        string result = router.Deserialize("payload"u8.ToArray(), context);

        await Assert.That(result).IsEqualTo("no-headers");
        await Assert.That(context.Headers!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Deserialize_PreservesHeadersThroughNestedRouterThenClearsLeaf()
    {
        var inner = new HeaderRoutingDeserializer<string>(
            "schema",
            new PrefixDeserializer("inner-fallback"),
            new HeaderDeserializerRoute<string>("v2"u8.ToArray(), new HeaderPresenceDeserializer()));
        var outer = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("outer-fallback"),
            new HeaderDeserializerRoute<string>("created"u8.ToArray(), inner));
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("event-type", "created").Add("schema", "v2");

        string result = outer.Deserialize("payload"u8.ToArray(), context);

        await Assert.That(result).IsEqualTo("no-headers");
        await Assert.That(context.Headers!.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Deserialize_PreservesCallerHeadersThroughRoutingWrapper(bool schemaIdRouter)
    {
        var inner = new HeaderRoutingDeserializer<string>(
            "schema",
            new PrefixDeserializer("inner-fallback"),
            new HeaderDeserializerRoute<string>("v2"u8.ToArray(), new HeaderPresenceDeserializer()));
        IDeserializer<string> wrapper = schemaIdRouter
            ? new SchemaIdRoutingDeserializer<string>().Register(42, inner).Freeze()
            : new TopicRoutingDeserializer<string>().Register("events", inner).Freeze();
        var outer = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("outer-fallback"),
            new HeaderDeserializerRoute<string>("created"u8.ToArray(), wrapper));
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("event-type", "created").Add("schema", "v2");
        byte[] data = schemaIdRouter ? Frame(42, "payload"u8.ToArray()) : "payload"u8.ToArray();

        string result = outer.Deserialize(data, context);

        await Assert.That(result).IsEqualTo("no-headers");
        await Assert.That(context.Headers).Count().IsEqualTo(2);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ConsumeResult_RoutingWrapperClearsCallerHeadersBeforeOrdinaryLeaf(
        bool schemaIdRouter, bool includeHeaders)
    {
        var headerRouter = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>("created"u8.ToArray(), new PrefixDeserializer("created")));
        IDeserializer<string> wrapper = schemaIdRouter
            ? new SchemaIdRoutingDeserializer<string>()
                .Register(42, new HeaderPresenceDeserializer())
                .Register(43, headerRouter)
                .Freeze()
            : new TopicRoutingDeserializer<string>()
                .Register("events", new HeaderPresenceDeserializer())
                .Register("header-events", headerRouter)
                .Freeze();
        byte[] data = schemaIdRouter ? Frame(42, "payload"u8.ToArray()) : "payload"u8.ToArray();
        Header[]? headers = includeHeaders ? [new Header("event-type", "created"u8.ToArray())] : null;

        var result = new ConsumeResult<string, string>(
            "events",
            partition: 0,
            offset: 0,
            keyData: ReadOnlyMemory<byte>.Empty,
            isKeyNull: true,
            valueData: data,
            isValueNull: false,
            headers,
            timestampMs: 0,
            timestampType: TimestampType.CreateTime,
            leaderEpoch: null,
            keyDeserializer: null,
            valueDeserializer: wrapper);

        await Assert.That(result.Value).IsEqualTo("no-headers");
        await Assert.That(result.Headers).Count().IsEqualTo(includeHeaders ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Deserialize_MissingOrNullHeaderUsesFallback(bool includeNullHeader)
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        Header[] headers = includeNullHeader
            ? new[] { new Header("event-type", (byte[]?)null) }
            : [];

        string result = router.DeserializeWithHeaders("payload"u8.ToArray(), CreateContext(), headers);

        await Assert.That(result).IsEqualTo("fallback:payload");
    }

    [Test]
    public async Task Deserialize_RegisteredEmptyRouteDistinguishesNullFromEmptyUsingLastHeader()
    {
        var router = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(ReadOnlyMemory<byte>.Empty, new PrefixDeserializer("empty")));
        var empty = new Header("event-type", Array.Empty<byte>());
        var nullHeader = new Header("event-type", (byte[]?)null);
        byte[] payload = "payload"u8.ToArray();

        await AssertRouteAsync([empty], "empty:payload");
        await AssertRouteAsync([nullHeader], "fallback:payload");
        await AssertRouteAsync([empty, nullHeader], "fallback:payload");
        await AssertRouteAsync([nullHeader, empty], "empty:payload");

        async Task AssertRouteAsync(Header[] headers, string expected)
        {
            SerializationContext context = CreateContext();
            context.Headers = new Headers(headers);

            await Assert.That(router.Deserialize(payload, context)).IsEqualTo(expected);
            await Assert.That(router.DeserializeWithHeaders(payload, CreateContext(), headers)).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments(true, "created:payload")]
    [Arguments(false, "fallback:payload")]
    public async Task Deserialize_IgnoresDifferentlyCasedHeaderName(bool includeExactMatch, string expected)
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        var differentCase = new Header("Event-Type", "deleted"u8.ToArray());
        Header[] headers = includeExactMatch
            ? [new Header("event-type", "created"u8.ToArray()), differentCase]
            : [differentCase];
        SerializationContext context = CreateContext();
        context.Headers = new Headers(headers);
        byte[] payload = "payload"u8.ToArray();

        await Assert.That(router.Deserialize(payload, context)).IsEqualTo(expected);
        await Assert.That(router.DeserializeWithHeaders(payload, CreateContext(), headers)).IsEqualTo(expected);
    }

    [Test]
    public async Task Deserialize_DuplicateHeadersUsesLastValue()
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        Header[] headers = new[]
        {
            new Header("event-type", "created"u8.ToArray()),
            new Header("event-type", "deleted"u8.ToArray())
        };

        string result = router.DeserializeWithHeaders("payload"u8.ToArray(), CreateContext(), headers);

        await Assert.That(result).IsEqualTo("deleted:payload");
    }

    [Test]
    public async Task Deserialize_UnknownNewestDuplicateUsesFallback()
    {
        HeaderRoutingDeserializer<string> router = CreateRouter();
        Header[] headers = new[]
        {
            new Header("event-type", "created"u8.ToArray()),
            new Header("event-type", "unknown"u8.ToArray())
        };

        string result = router.DeserializeWithHeaders("payload"u8.ToArray(), CreateContext(), headers);

        await Assert.That(result).IsEqualTo("fallback:payload");
    }

    [Test]
    public async Task Deserialize_ParsedNestedRoutingUsesPooledHeaderIndex()
    {
        var leaf = new HeaderPresenceDeserializer();
        HeaderRoutingDeserializer<string> route4 = CreateNestedRouter("route-4", "hit"u8.ToArray(), leaf);
        HeaderRoutingDeserializer<string> route3 = CreateNestedRouter("route-3", "next"u8.ToArray(), route4);
        HeaderRoutingDeserializer<string> route2 = CreateNestedRouter("route-2", "next"u8.ToArray(), route3);
        HeaderRoutingDeserializer<string> root = CreateNestedRouter("route-1", "next"u8.ToArray(), route2);
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(Serializers.String, root)!;
        var record = new Record
        {
            Value = "payload"u8.ToArray(),
            Headers =
            [
                new Header("route-1", "next"u8.ToArray()),
                new Header("route-2", "next"u8.ToArray()),
                new Header("route-3", "next"u8.ToArray()),
                new Header("route-4", "hit"u8.ToArray())
            ],
            HeaderCount = 4
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        record.Write(ref writer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsed = Record.Read(ref reader, plan);
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("caller", "owned");

        string result;
        try
        {
            RecordHeaderRoutingLookup lookup = parsed.CreateHeaderRoutingLookup(plan);
            result = RecordHeaderDeserializer.Deserialize(
                root,
                parsed.Value,
                context,
                in lookup);
        }
        finally
        {
            ArrayPool<Header>.Shared.Return(parsed.Headers!, clearArray: true);
        }

        await Assert.That(result).IsEqualTo("no-headers");
        await Assert.That(context.Headers!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task LazyRecordList_AttachingPlanAfterParsingBuildsCompletePooledHeaderIndex()
    {
        const int RouteCount = 18;
        (RecordHeaderRoutingPlan plan, Header[] headers) = CreateNestedHeaderRoutingPlan(RouteCount);
        var record = new Record
        {
            Value = "payload"u8.ToArray(),
            Headers = headers,
            HeaderCount = headers.Length
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        record.Write(ref writer);
        using var records = LazyRecordList.Create(buffer.WrittenMemory, count: 1);
        records.EnsureAllParsed();

        records.ConfigureHeaderRouting(plan);
        Record parsed = records[0];
        parsed.Headers![RouteCount - 1] = default;
        RecordHeaderRoutingLookup lookup = parsed.CreateHeaderRoutingLookup(plan);

        bool found = lookup.TryGetLast($"route-{RouteCount - 1}", out Header indexedHeader);

        await Assert.That(found).IsTrue();
        await Assert.That(indexedHeader.Key).IsEqualTo($"route-{RouteCount - 1}");
    }

    [Test]
    public async Task RecordBatch_AttachingPlanAfterPartialParsingBuildsCompletePooledHeaderIndex()
    {
        const int RouteCount = 18;
        (RecordHeaderRoutingPlan plan, Header[] headers) = CreateNestedHeaderRoutingPlan(RouteCount);
        var record = new Record
        {
            Value = "payload"u8.ToArray(),
            Headers = headers,
            HeaderCount = headers.Length
        };
        using var source = new RecordBatch { Records = [record, record] };
        var buffer = new ArrayBufferWriter<byte>();
        source.Write(buffer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var batch = RecordBatch.Read(ref reader);
        Record[] slab = ArrayPool<Record>.Shared.Rent(3);
        slab.AsSpan().Clear();
        try
        {
            using (batch)
            {
                batch.UseParsedRecordSlab(slab, offset: 1);
                _ = batch.Records[0];

                batch.ConfigureHeaderRouting(plan);
                Record parsedBeforeAttach = batch.Records[0];
                Record parsedAfterAttach = batch.Records[1];
                parsedBeforeAttach.Headers![RouteCount - 1] = default;
                parsedAfterAttach.Headers![RouteCount - 1] = default;
                RecordHeaderRoutingLookup lookupBeforeAttach = parsedBeforeAttach.CreateHeaderRoutingLookup(plan);
                RecordHeaderRoutingLookup lookupAfterAttach = parsedAfterAttach.CreateHeaderRoutingLookup(plan);

                bool foundBeforeAttach = lookupBeforeAttach.TryGetLast(
                    $"route-{RouteCount - 1}",
                    out Header indexedBeforeAttach);
                bool foundAfterAttach = lookupAfterAttach.TryGetLast(
                    $"route-{RouteCount - 1}",
                    out Header indexedAfterAttach);

                await Assert.That(foundBeforeAttach).IsTrue();
                await Assert.That(indexedBeforeAttach.Key).IsEqualTo($"route-{RouteCount - 1}");
                await Assert.That(foundAfterAttach).IsTrue();
                await Assert.That(indexedAfterAttach.Key).IsEqualTo($"route-{RouteCount - 1}");
            }
        }
        finally
        {
            ArrayPool<Record>.Shared.Return(slab, clearArray: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Deserialize_OuterRouterPropagatesLookupAndClearsLeaf(
        bool schemaIdRouter,
        bool selectHeaderRouter)
    {
        var headerRouter = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(
                "created"u8.ToArray(),
                new HeaderPresenceDeserializer()));
        IDeserializer<string> selected = selectHeaderRouter
            ? headerRouter
            : new HeaderPresenceDeserializer();
        IDeserializer<string> root = schemaIdRouter
            ? new SchemaIdRoutingDeserializer<string>()
                .Register(42, selected)
                .Register(43, headerRouter)
                .Freeze()
            : new TopicRoutingDeserializer<string>()
                .Register("events", selected)
                .Register("header-events", headerRouter)
                .Freeze();
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(Serializers.String, root)!;
        byte[] value = schemaIdRouter ? Frame(42, "payload"u8.ToArray()) : "payload"u8.ToArray();
        var record = new Record
        {
            Value = value,
            Headers = [new Header("event-type", "created"u8.ToArray())],
            HeaderCount = 1
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        record.Write(ref writer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var parsed = Record.Read(ref reader, plan);
        SerializationContext context = CreateContext();
        context.Headers = Headers.Create("caller", "owned");

        string result;
        try
        {
            RecordHeaderRoutingLookup lookup = parsed.CreateHeaderRoutingLookup(plan);
            result = RecordHeaderDeserializer.Deserialize(root, parsed.Value, context, in lookup);
        }
        finally
        {
            ArrayPool<Header>.Shared.Return(parsed.Headers!, clearArray: true);
        }

        await Assert.That(result).IsEqualTo("no-headers");
        await Assert.That(context.Headers).Count().IsEqualTo(1);
    }

    [Test]
    public async Task HeaderRoutingPlan_OuterRouterWithoutHeaderChildrenReturnsNull()
    {
        TopicRoutingDeserializer<string> router = new TopicRoutingDeserializer<string>()
            .Register("events", Serializers.String)
            .Freeze();

        var plan = RecordHeaderRoutingPlan.Create(Serializers.String, router);

        await Assert.That(plan).IsNull();
    }

    [Test]
    public async Task HeaderRoutingPlan_NestedPublicDecoratorMaterializesHeaders()
    {
        var decorated = new PublicHeaderDeserializerDecorator(new HeaderPresenceDeserializer());
        TopicRoutingDeserializer<string> router = new TopicRoutingDeserializer<string>()
            .Register("events", decorated)
            .Freeze();
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(Serializers.String, router)!;
        Header[] headers = new[] { new Header("event-type", "created"u8.ToArray()) };
        var lookup = new RecordHeaderRoutingLookup(
            plan,
            headers,
            headerCount: 1,
            firstIndex: 0,
            secondIndex: 0,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);

        string result = RecordHeaderDeserializer.Deserialize(
            router,
            "payload"u8.ToArray(),
            CreateContext(),
            in lookup);

        await Assert.That(result).IsEqualTo("headers");
    }

    [Test]
    public async Task Constructor_DuplicateRouteValuesThrows()
    {
        await Assert.That(() => new HeaderRoutingDeserializer<string>(
                "event-type",
                new PrefixDeserializer("fallback"),
                new HeaderDeserializerRoute<string>("same"u8.ToArray(), new PrefixDeserializer("first")),
                new HeaderDeserializerRoute<string>("same"u8.ToArray(), new PrefixDeserializer("second"))))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Constructor_DefaultRouteThrows()
    {
        await Assert.That(() => new HeaderRoutingDeserializer<string>(
                "event-type",
                new PrefixDeserializer("fallback"),
                default(HeaderDeserializerRoute<string>)))
            .Throws<ArgumentException>();
    }

    private static HeaderRoutingDeserializer<string> CreateRouter()
    {
        return new(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>("created"u8.ToArray(), new PrefixDeserializer("created")),
            new HeaderDeserializerRoute<string>("deleted"u8.ToArray(), new PrefixDeserializer("deleted")));
    }

    private static HeaderRoutingDeserializer<string> CreateNestedRouter(
        string headerName,
        byte[] routeValue,
        IDeserializer<string> child)
    {
        return new(
            headerName,
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(routeValue, child));
    }

    private static (RecordHeaderRoutingPlan Plan, Header[] Headers) CreateNestedHeaderRoutingPlan(
        int routeCount)
    {
        IDeserializer<string> root = new HeaderPresenceDeserializer();
        var headers = new Header[routeCount];
        for (int index = routeCount - 1; index >= 0; index--)
        {
            string headerName = $"route-{index}";
            root = CreateNestedRouter(headerName, "next"u8.ToArray(), root);
            headers[index] = new Header(headerName, "next"u8.ToArray());
        }

        return (RecordHeaderRoutingPlan.Create(Serializers.String, root)!, headers);
    }

    private static byte[] Frame(int schemaId, ReadOnlySpan<byte> payload)
    {
        byte[] frame = new byte[sizeof(byte) + sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), schemaId);
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    private static SerializationContext CreateContext()
    {
        return new()
        {
            Topic = "events",
            Component = SerializationComponent.Value
        };
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(64)]
    public async Task Deserialize_EveryRouteResolvesAcrossProbeCollisions(int routeCount)
    {
        // Route tables hold at most half their slots, so dozens of routes force shared
        // probe sequences; every value must still find its own child.
        var routes = new HeaderDeserializerRoute<string>[routeCount];
        for (int i = 0; i < routeCount; i++)
        {
            routes[i] = new HeaderDeserializerRoute<string>(
                Encoding.UTF8.GetBytes($"type-{i}"),
                new PrefixDeserializer($"route-{i}"));
        }

        var router = new HeaderRoutingDeserializer<string>("event-type", new PrefixDeserializer("fallback"), routes);
        SerializationContext context = CreateContext();

        for (int i = 0; i < routeCount; i++)
        {
            Header[] headers = [new Header("event-type", Encoding.UTF8.GetBytes($"type-{i}"))];
            await Assert.That(router.DeserializeWithHeaders("payload"u8.ToArray(), context, headers))
                .IsEqualTo($"route-{i}:payload");
        }

        Header[] unknown = [new Header("event-type", Encoding.UTF8.GetBytes($"type-{routeCount}"))];
        Header[] empty = [new Header("event-type", Array.Empty<byte>())];
        await Assert.That(router.DeserializeWithHeaders("payload"u8.ToArray(), context, unknown))
            .IsEqualTo("fallback:payload");
        await Assert.That(router.DeserializeWithHeaders("payload"u8.ToArray(), context, empty))
            .IsEqualTo("fallback:payload");
    }

    [Test]
    public async Task Constructor_DuplicateRouteValuesThrow()
    {
        await Assert.That(() => new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>("a"u8.ToArray(), new PrefixDeserializer("first")),
            new HeaderDeserializerRoute<string>("b"u8.ToArray(), new PrefixDeserializer("second")),
            new HeaderDeserializerRoute<string>("a"u8.ToArray(), new PrefixDeserializer("third"))))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RoutingPlan_TryGetSlotMatchesEqualNamesByValue(int nameCount)
    {
        IDeserializer<string> router = new PrefixDeserializer("leaf");
        for (int i = nameCount - 1; i >= 0; i--)
        {
            router = new HeaderRoutingDeserializer<string>($"name-{i}", router);
        }

        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(new PrefixDeserializer("key"), router)!;

        await Assert.That(plan.Count).IsEqualTo(nameCount);
        for (int i = 0; i < nameCount; i++)
        {
            // Decoded wire keys are equal to, but never the same instance as, configured names.
            string decoded = new string($"name-{i}".AsSpan());
            await Assert.That(plan.TryGetSlot(decoded, out int slot)).IsTrue();
            await Assert.That(slot).IsEqualTo(i);
        }

        await Assert.That(plan.TryGetSlot($"name-{nameCount}", out _)).IsFalse();
        await Assert.That(plan.TryGetSlot("name", out _)).IsFalse();
    }

    private sealed class PrefixDeserializer(string prefix) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return $"{prefix}:{Encoding.UTF8.GetString(data.Span)}";
        }
    }

    private sealed class HeaderPresenceDeserializer : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return context.Headers is null ? "no-headers" : "headers";
        }
    }

    private sealed class PublicHeaderDeserializerDecorator(IDeserializer<string> inner) :
        IDeserializer<string>,
        IRecordHeaderDeserializer
    {
        public bool ConsumesRecordHeaders => true;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return inner.Deserialize(data, context);
        }
    }
}
