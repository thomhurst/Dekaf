using System.Buffers;
using System.Buffers.Binary;
using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AssociatedNameStrategyTests
{
    private const string ClusterId = "lkc-test";

    [Test]
    public async Task PrefixOnlyDeserializers_DoNotRequestHeaderRouting()
    {
        using var client = new MockSchemaRegistryClient();
        await using var json = new JsonSchemaRegistryDeserializer<int>(
            client,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });
        await using var avro = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });
        await using var protobuf = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            client,
            new ProtobufDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });
        await using AvroPocoSchemaRegistryDeserializer<PocoWireRecord, PocoWireRecord.AvroCodec> poco = PocoWireRecord.CreateAvroDeserializer(
            client,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });

        await Assert.That(RecordHeaderRoutingPlan.Create<string, int>(null, json)).IsNull();
        await Assert.That(RecordHeaderRoutingPlan.Create<string, GenericRecord>(null, avro)).IsNull();
        await Assert.That(RecordHeaderRoutingPlan.Create<string, TestMessage>(null, protobuf)).IsNull();
        await Assert.That(RecordHeaderRoutingPlan.Create<string, PocoWireRecord>(null, poco)).IsNull();
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Dual)]
    [Arguments(SchemaIdDeserializerStrategy.Header)]
    public async Task GenericDeserializer_RejectsUnsupportedIdentityStrategy(
        SchemaIdDeserializerStrategy strategy)
    {
        using var client = new MockSchemaRegistryClient();

        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            SchemaRegistryDeserializer.Create(
                client,
                static (ReadOnlyMemory<byte> _, Schema _) => 42,
                new SchemaRegistryDeserializerConfig { SchemaIdStrategy = strategy }));

        await Assert.That(exception.Message).Contains(nameof(SchemaRegistryDeserializerConfig.SchemaIdStrategy));
    }

    [Test]
    public async Task GenericDeserializer_DefaultConfigRetainsImplicitPrefixFraming()
    {
        using var client = new MockSchemaRegistryClient();

        await using var deserializer = SchemaRegistryDeserializer.Create(
            client,
            static (ReadOnlyMemory<byte> _, Schema _) => 42,
            new SchemaRegistryDeserializerConfig());

        await Assert.That(deserializer).IsNotNull();
    }

    [Test]
    public async Task ClearCache_AdvancesDeserializerSubjectGeneration()
    {
        using var client = new MockSchemaRegistryClient();
        AssociatedNameStrategy strategy = CreateResolver(client);
        DeserializerSubjectNameCache cache = DeserializerSubjectNameCache.Create(
            client,
            SubjectNameStrategy.AssociatedName,
            customStrategy: null,
            strategy,
            useLegacySubjectNames: false)!;
        int generation = cache.Generation;

        strategy.ClearCache();

        await Assert.That(cache.Generation).IsGreaterThan(generation);
    }

    [Test]
    public async Task GetSubjectNameAsync_AssociationCachesSynchronousWarmResult()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-value");
        AssociatedNameStrategy resolver = CreateResolver(client);

        string first = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        ValueTask<string> warm = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);

        await Assert.That(first).IsEqualTo("orders-associated-value");
        await Assert.That(warm.IsCompletedSuccessfully).IsTrue();
        await Assert.That(warm.Result).IsEqualTo("orders-associated-value");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(1);
    }

    [Test]
    public async Task GetSubjectNameAsync_ConcurrentMissesCoalesce()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-key", isKey: true);
        client.BlockNextAssociationLookup();
        AssociatedNameStrategy resolver = CreateResolver(client);
        var resolutions = new ValueTask<string>[32];

        for (int index = 0; index < resolutions.Length; index++)
        {
            resolutions[index] = resolver.GetSubjectNameAsync("orders", "Order", isKey: true);
        }

        await client.WaitForBlockedAssociationLookupAsync();
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
        client.ReleaseBlockedAssociationLookup();

        for (int index = 0; index < resolutions.Length; index++)
        {
            await Assert.That(await resolutions[index]).IsEqualTo("orders-associated-key");
        }

        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task GetSubjectNameAsync_CancelledWaiterDoesNotCancelSharedLookup()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-value");
        client.BlockNextAssociationLookup();
        AssociatedNameStrategy resolver = CreateResolver(client);
        using var cancellation = new CancellationTokenSource();
        ValueTask<string> cancelledWaiter = resolver.GetSubjectNameAsync(
            "orders", "Order", isKey: false, cancellation.Token);
        ValueTask<string> sharedWaiter = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await client.WaitForBlockedAssociationLookupAsync();

        await cancellation.CancelAsync();
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => cancelledWaiter.AsTask());
        client.ReleaseBlockedAssociationLookup();

        await Assert.That(await sharedWaiter).IsEqualTo("orders-associated-value");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
        await Assert.That(resolver.GetSubjectNameAsync("orders", "Order", isKey: false).IsCompletedSuccessfully)
            .IsTrue();
    }

    [Test]
    public async Task GetSubjectNameAsync_AssociationDoesNotRequireFallbackRecordType()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-value");
        AssociatedNameStrategy resolver = CreateResolver(client, fallback: AssociatedNameFallbackStrategy.RecordName);

        string actual = await resolver.GetSubjectNameAsync("orders", recordType: null, isKey: false);

        await Assert.That(actual).IsEqualTo("orders-associated-value");
    }

    [Test]
    public async Task GetSubjectNameAsync_DefaultNamespaceMatchesAnyCluster()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-value");
        var resolver = new AssociatedNameStrategy(client);

        string actual = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);

        await Assert.That(actual).IsEqualTo("orders-associated-value");
    }

    [Test]
    [Arguments(AssociatedNameFallbackStrategy.TopicName, "orders-value")]
    [Arguments(AssociatedNameFallbackStrategy.RecordName, "Order")]
    [Arguments(AssociatedNameFallbackStrategy.TopicRecordName, "orders-Order")]
    public async Task GetSubjectNameAsync_MissingAssociationUsesConfiguredFallback(
        AssociatedNameFallbackStrategy fallback,
        string expected)
    {
        using var client = new MockSchemaRegistryClient();
        AssociatedNameStrategy resolver = CreateResolver(client, fallback: fallback);

        string actual = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);

        await Assert.That(actual).IsEqualTo(expected);
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task GetSubjectNameAsync_NoFallbackRejectsMissingAssociationWithoutCaching()
    {
        using var client = new MockSchemaRegistryClient();
        AssociatedNameStrategy resolver = CreateResolver(client, fallback: AssociatedNameFallbackStrategy.None);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetSubjectNameAsync("orders", "Order", isKey: false).AsTask());
        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetSubjectNameAsync("orders", "Order", isKey: false).AsTask());

        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(0);
    }

    [Test]
    public async Task GetSubjectNameAsync_AmbiguousAssociationRejectsWithoutCaching()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-a");
        await AssociateAsync(client, "orders", "orders-b");
        AssociatedNameStrategy resolver = CreateResolver(client);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetSubjectNameAsync("orders", "Order", isKey: false).AsTask());
        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetSubjectNameAsync("orders", "Order", isKey: false).AsTask());

        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(0);
    }

    [Test]
    public async Task GetSubjectNameAsync_FailureIsRecoverableAndNotCached()
    {
        using var client = new MockSchemaRegistryClient { AssociationLookupFailuresRemaining = 1 };
        AssociatedNameStrategy resolver = CreateResolver(client);

        _ = await Assert.ThrowsAsync<SchemaRegistryException>(
            () => resolver.GetSubjectNameAsync("orders", "Order", isKey: false).AsTask());
        string recovered = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);

        await Assert.That(recovered).IsEqualTo("orders-value");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(1);
    }

    [Test]
    public async Task RefreshAndInvalidate_ExposeAssociationChangesAndDeletion()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-v1");

        await client.DeleteAssociationsAsync(
            ResourceId("orders"),
            "topic",
            ["value"]);
        await AssociateAsync(client, "orders", "orders-v2");

        await Assert.That(await resolver.GetSubjectNameAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-v1");
        await Assert.That(await resolver.RefreshAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-v2");

        await client.DeleteAssociationsAsync(
            ResourceId("orders"),
            "topic",
            ["value"]);
        await Assert.That(await resolver.RefreshAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-value");
        await Assert.That(resolver.Invalidate("orders", "Order", isKey: false)).IsTrue();
        await Assert.That(resolver.Invalidate("orders", "Order", isKey: false)).IsFalse();

        _ = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        resolver.ClearCache();
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(0);
    }

    [Test]
    public async Task RefreshAsync_InvalidatesRecordNameAliases()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            resolver,
            static _ => new Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = """{"type":"record","name":"OrderRecord","fields":[]}"""
            });

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", 42);
        await ReplaceAssociationAsync(client, "orders", "orders-v2");
        _ = await resolver.RefreshAsync("orders", typeof(int).FullName, isKey: false);
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", 42);

        await Assert.That(first.Subject).IsEqualTo("orders-v1");
        await Assert.That(refreshed.Subject).IsEqualTo("orders-v2");
    }

    [Test]
    public async Task Invalidate_RemovesRecordNameAliases()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);

        await Assert.That(await resolver.GetSubjectNameAsync("orders", "OrderRecord", isKey: false))
            .IsEqualTo("orders-v1");
        await ReplaceAssociationAsync(client, "orders", "orders-v2");

        await Assert.That(resolver.Invalidate("orders", typeof(int).FullName, isKey: false)).IsTrue();
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "OrderRecord", isKey: false))
            .IsEqualTo("orders-v2");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task RefreshAsync_DoesNotJoinOlderNormalLookup()
    {
        using var client = new MockSchemaRegistryClient();
        var staleResponse = new TaskCompletionSource<IReadOnlyList<Association>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.EnqueueAssociationLookup(staleResponse.Task);
        client.EnqueueAssociationLookup(Task.FromResult<IReadOnlyList<Association>>(
            [CreateAssociation("orders", "orders-v2")]));
        AssociatedNameStrategy resolver = CreateResolver(client);

        ValueTask<string> normalLookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await TestWait.UntilAsync(() => client.AssociationLookupCallCount == 1, CancellationToken.None);
        ValueTask<string> refresh = resolver.RefreshAsync("orders", "Order", isKey: false);

        await Assert.That(await refresh).IsEqualTo("orders-v2");
        staleResponse.SetResult([CreateAssociation("orders", "orders-v1")]);
        await Assert.That(await normalLookup).IsEqualTo("orders-v1");
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-v2");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task RefreshAsync_PreventsPendingAliasFromRepublishingStaleAssociation()
    {
        using var client = new MockSchemaRegistryClient();
        var staleAliasResponse = new TaskCompletionSource<IReadOnlyList<Association>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.EnqueueAssociationLookup(staleAliasResponse.Task);
        client.EnqueueAssociationLookup(Task.FromResult<IReadOnlyList<Association>>(
            [CreateAssociation("orders", "orders-v2")]));
        client.EnqueueAssociationLookup(Task.FromResult<IReadOnlyList<Association>>(
            [CreateAssociation("orders", "orders-v2")]));
        AssociatedNameStrategy resolver = CreateResolver(client);

        ValueTask<string> staleAliasLookup = resolver.GetSubjectNameAsync("orders", "OrderRecord", isKey: false);
        await TestWait.UntilAsync(() => client.AssociationLookupCallCount == 1, CancellationToken.None);
        ValueTask<string> refresh = resolver.RefreshAsync("orders", typeof(int).FullName, isKey: false);

        await Assert.That(await refresh).IsEqualTo("orders-v2");
        staleAliasResponse.SetResult([CreateAssociation("orders", "orders-v1")]);
        await Assert.That(await staleAliasLookup).IsEqualTo("orders-v1");
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "OrderRecord", isKey: false))
            .IsEqualTo("orders-v2");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(3);
    }

    [Test]
    public async Task GetSubjectNameAsync_InternalTimeoutClearsPendingLookup()
    {
        using var client = new MockSchemaRegistryClient();
        client.BlockNextAssociationLookup();
        AssociatedNameStrategy resolver = CreateResolver(client, lookupTimeout: TimeSpan.FromMilliseconds(250));

        // The lookup starts on the thread pool and the timeout starts with it, so the lookup
        // times out whether or not a starved pool has let it reach the blocked client yet.
        ValueTask<string> lookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        try
        {
            _ = await Assert.ThrowsAsync<TimeoutException>(() => lookup.AsTask());
        }
        finally
        {
            client.ReleaseBlockedAssociationLookup();
        }

        int lookupsBeforeRecovery = client.AssociationLookupCallCount;
        await AssociateAsync(client, "orders", "orders-recovered");
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-recovered");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(lookupsBeforeRecovery + 1);
    }

    [Test]
    public async Task GenericSerializer_PrepareAsync_ResolvesAssociatedSubject()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-associated-value");
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            static () => new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" },
            SubjectNameStrategy.AssociatedName);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 42);

        await Assert.That(resolved.Subject).IsEqualTo("orders-associated-value");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task GenericSerializer_PrepareAsync_ObservesAssociationCacheInvalidation()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            resolver,
            static () => new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" });

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", 42);

        await ReplaceAssociationAsync(client, "orders", "orders-v2");
        _ = await resolver.RefreshAsync("orders", typeof(int).FullName, isKey: false);
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", 42);

        await ReplaceAssociationAsync(client, "orders", "orders-v3");
        await Assert.That(resolver.Invalidate("orders", typeof(int).FullName, isKey: false)).IsTrue();
        ResolvedSchemaContext invalidated = await serializer.PrepareAsync("orders", 42);

        await ReplaceAssociationAsync(client, "orders", "orders-v4");
        resolver.ClearCache();
        ResolvedSchemaContext cleared = await serializer.PrepareAsync("orders", 42);

        await Assert.That(first.Subject).IsEqualTo("orders-v1");
        await Assert.That(refreshed.Subject).IsEqualTo("orders-v2");
        await Assert.That(invalidated.Subject).IsEqualTo("orders-v3");
        await Assert.That(cleared.Subject).IsEqualTo("orders-v4");
    }

    [Test]
    public async Task GenericSerializer_InvalidationRejectsStaleSynchronousSerialization()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            resolver,
            static () => new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" });
        ResolvedSchemaContext prepared = await serializer.PrepareAsync("orders", 42);
        var destination = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var admissionSerializer = (IAsyncSerializerPreparationAdmission<int>)serializer;
        SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync(42, context);

        await ReplaceAssociationAsync(client, "orders", "orders-v2");
        resolver.ClearCache();
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Serialize(42, ref destination, context));
        var admittedDestination = new ArrayBufferWriter<byte>();
        admissionSerializer.SerializePrepared(42, ref admittedDestination, context, in admission);
        var preparedDestination = new ArrayBufferWriter<byte>();
        bool serializedStale = serializer.TrySerializePreparedForTest(42, preparedDestination, context);
        int staleCount = preparedDestination.WrittenCount;
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", 42);
        serializer.Serialize(42, ref destination, context);
        bool serializedRefreshed = serializer.TrySerializePreparedForTest(42, preparedDestination, context);

        await Assert.That(serializedStale).IsFalse();
        await Assert.That(staleCount).IsEqualTo(0);
        await Assert.That(serializedRefreshed).IsTrue();
        await Assert.That(preparedDestination.WrittenSpan.SequenceEqual(destination.WrittenSpan)).IsTrue();

        await Assert.That(destination.WrittenCount).IsEqualTo(5);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(admittedDestination.WrittenSpan.Slice(1)))
            .IsEqualTo(prepared.SchemaId);
        await Assert.That(refreshed.Subject).IsEqualTo("orders-v2");
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan.Slice(1)))
            .IsEqualTo(refreshed.SchemaId)
            .And.IsNotEqualTo(prepared.SchemaId);
    }

    [Test]
    public async Task JsonSerializer_PrepareAsync_ObservesAssociationCacheInvalidation()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "json-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var serializer = new JsonSchemaRegistrySerializer<int>(
            client,
            resolver,
            """{"type":"integer"}""");

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", 42);
        await ReplaceAssociationAsync(client, "orders", "json-v2");
        resolver.ClearCache();
        ResolvedSchemaContext second = await serializer.PrepareAsync("orders", 42);

        await Assert.That(first.Subject).IsEqualTo("json-v1");
        await Assert.That(second.Subject).IsEqualTo("json-v2");
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task JsonSerializer_ConfigAssociatedName_PreparesSubject(bool useTypeInfo)
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "json-associated");
        var config = new JsonSchemaSerializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.AssociatedName
        };
        JsonSchemaRegistrySerializer<int> serializer = useTypeInfo
            ? new JsonSchemaRegistrySerializer<int>(
                client,
                """{"type":"integer"}""",
                (System.Text.Json.Serialization.Metadata.JsonTypeInfo<int>)System.Text.Json.JsonSerializerOptions.Default.GetTypeInfo(typeof(int)),
                config)
            : new JsonSchemaRegistrySerializer<int>(
                client,
                """{"type":"integer"}""",
                jsonOptions: null,
                config);
        await using (serializer)
        {
            ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 42);

            await Assert.That(resolved.Subject).IsEqualTo("json-associated");
        }
    }

    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Test]
    public async Task JsonDeserializer_GuidHeader_PreparesColdSchema(
        bool configureAsyncSubject,
        bool useRoutedHeaders)
    {
        string subject = configureAsyncSubject ? "configured-associated" : "orders-value";
        using var client = new MockSchemaRegistryClient();
        int schemaId = await client.RegisterSchemaAsync(subject, new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"integer"}"""
        });
        FixedAsyncSubjectNameStrategy? strategy = configureAsyncSubject ? new FixedAsyncSubjectNameStrategy(subject) : null;
        await using var deserializer = new JsonSchemaRegistryDeserializer<int>(
            client,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                AsyncSubjectNameStrategy = strategy
            },
            ruleExecutor: configureAsyncSubject ? new CapturingRuleExecutor() : null);
        var identityHeader = new Header(
            SchemaIdentityHeaderNames.Value,
            SchemaIdentityFraming.CreateSchemaGuidFrame(
                new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)));
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            Headers = useRoutedHeaders ? null : new Headers(1).Add(identityHeader)
        };
        byte[] data = "42"u8.ToArray();
        var preparer = (IAsyncDeserializerPreparer<int>)deserializer;

        await Assert.That(((IAsyncDeserializerPreparationRequirement)deserializer).RequiresPreparation).IsTrue();
        int value;
        if (useRoutedHeaders)
        {
            var headerPreparer = (IRecordHeaderAsyncDeserializerPreparer<int>)deserializer;
            Header[] headers = new[] { identityHeader };
            RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create<string, int>(null, deserializer)!;
            var lookup = new RecordHeaderRoutingLookup(
                plan,
                headers,
                headers.Length,
                firstIndex: 0,
                secondIndex: 1,
                routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
            await Assert.That(headerPreparer.TryDeserialize(data, context, in lookup, out _)).IsFalse();
            await headerPreparer.PrepareAsync(data, context, lookup, CancellationToken.None);
            await Assert.That(headerPreparer.TryDeserialize(data, context, in lookup, out value)).IsTrue();
        }
        else
        {
            await Assert.That(preparer.TryDeserialize(data, context, out _)).IsFalse();
            await preparer.PrepareAsync(data, context);
            await Assert.That(preparer.TryDeserialize(data, context, out value)).IsTrue();
        }

        await Assert.That(value).IsEqualTo(42);
        await Assert.That(strategy?.CallCount ?? 0).IsEqualTo(configureAsyncSubject ? 1 : 0);
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task AvroDeserializer_GuidHeader_PreparesFromRoutedHeaders(bool configureAsyncSubject)
    {
        string subject = configureAsyncSubject ? "configured-associated" : "orders-value";
        const string SchemaString =
            """{"type":"record","name":"Order","fields":[{"name":"id","type":"int"}]}""";
        using var client = new MockSchemaRegistryClient();
        int schemaId = await client.RegisterSchemaAsync(subject, new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaString
        });
        FixedAsyncSubjectNameStrategy? strategy = configureAsyncSubject ? new FixedAsyncSubjectNameStrategy(subject) : null;
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                AsyncSubjectNameStrategy = strategy,
                RuleExecutor = configureAsyncSubject ? new CapturingRuleExecutor() : null
            });
        var identityHeader = new Header(
            SchemaIdentityHeaderNames.Value,
            SchemaIdentityFraming.CreateSchemaGuidFrame(
                new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)));
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            Headers = null
        };
        Header[] headers = new[] { identityHeader };
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create<string, GenericRecord>(null, deserializer)!;
        var lookup = new RecordHeaderRoutingLookup(
            plan,
            headers,
            headers.Length,
            firstIndex: 0,
            secondIndex: 1,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
        var preparer = (IRecordHeaderAsyncDeserializerPreparer<GenericRecord>)deserializer;
        byte[] data = new byte[] { 84 };

        await Assert.That(((IAsyncDeserializerPreparationRequirement)deserializer).RequiresPreparation).IsTrue();
        await Assert.That(preparer.TryDeserialize(data, context, in lookup, out _)).IsFalse();
        await preparer.PrepareAsync(data, context, lookup, CancellationToken.None);
        await Assert.That(preparer.TryDeserialize(data, context, in lookup, out GenericRecord value)).IsTrue();

        await Assert.That(value["id"]).IsEqualTo(42);
        await Assert.That(strategy?.CallCount ?? 0).IsEqualTo(configureAsyncSubject ? 1 : 0);
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task ProtobufDeserializer_GuidHeader_PreparesFromRoutedHeaders(bool configureAsyncSubject)
    {
        string subject = configureAsyncSubject ? "configured-associated" : "orders-value";
        using var client = new MockSchemaRegistryClient();
        int schemaId = await client.RegisterSchemaAsync(subject, new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = TestMessage.Descriptor.File.SerializedData.ToBase64()
        });
        FixedAsyncSubjectNameStrategy? strategy = configureAsyncSubject ? new FixedAsyncSubjectNameStrategy(subject) : null;
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            client,
            new ProtobufDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                AsyncSubjectNameStrategy = strategy,
                RuleExecutor = configureAsyncSubject ? new CapturingRuleExecutor() : null
            });
        byte[] identityFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(
            new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        byte[] identityAndIndexes = new byte[identityFrame.Length + 1];
        identityFrame.CopyTo(identityAndIndexes, 0);
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            Headers = null
        };
        var identityHeader = new Header(SchemaIdentityHeaderNames.Value, identityAndIndexes);
        Header[] headers = new[] { identityHeader };
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create<string, TestMessage>(null, deserializer)!;
        var lookup = new RecordHeaderRoutingLookup(
            plan,
            headers,
            headers.Length,
            firstIndex: 0,
            secondIndex: 1,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
        var preparer = (IRecordHeaderAsyncDeserializerPreparer<TestMessage>)deserializer;
        byte[] data = new byte[] { 8, 42 };

        await Assert.That(((IAsyncDeserializerPreparationRequirement)deserializer).RequiresPreparation).IsTrue();
        await Assert.That(preparer.TryDeserialize(data, context, in lookup, out _)).IsFalse();
        await preparer.PrepareAsync(data, context, lookup, CancellationToken.None);
        await Assert.That(preparer.TryDeserialize(data, context, in lookup, out TestMessage value)).IsTrue();

        await Assert.That(value.Id).IsEqualTo(42);
        await Assert.That(strategy?.CallCount ?? 0).IsEqualTo(configureAsyncSubject ? 1 : 0);
    }

    [Test]
    public async Task JsonDeserializer_AsyncSubject_TombstoneDoesNotRequireIdentity()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = new JsonSchemaRegistryDeserializer<string>(
            client,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                AsyncSubjectNameStrategy = new FixedAsyncSubjectNameStrategy("unused")
            });
        var preparer = (IAsyncDeserializerPreparer<string>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            IsNull = true
        };

        await Assert.That(preparer.TryDeserialize(ReadOnlyMemory<byte>.Empty, context, out string value)).IsTrue();
        await Assert.That(value).IsNull();
    }

    [Test]
    public async Task JsonSerializer_InvalidationRejectsStaleSynchronousSerialization()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "json-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var serializer = new JsonSchemaRegistrySerializer<int>(
            client,
            resolver,
            """{"type":"integer"}""");
        ResolvedSchemaContext prepared = await serializer.PrepareAsync("orders", 42);
        var destination = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var admissionSerializer = (IAsyncSerializerPreparationAdmission<int>)serializer;
        SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync(42, context);

        await ReplaceAssociationAsync(client, "orders", "json-v2");
        resolver.ClearCache();
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Serialize(42, ref destination, context));
        var admittedDestination = new ArrayBufferWriter<byte>();
        admissionSerializer.SerializePrepared(42, ref admittedDestination, context, in admission);
        var preparedDestination = new ArrayBufferWriter<byte>();
        bool serializedStale = serializer.TrySerializePreparedForTest(42, preparedDestination, context);
        int staleCount = preparedDestination.WrittenCount;
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", 42);
        serializer.Serialize(42, ref destination, context);
        bool serializedRefreshed = serializer.TrySerializePreparedForTest(42, preparedDestination, context);

        await Assert.That(serializedStale).IsFalse();
        await Assert.That(staleCount).IsEqualTo(0);
        await Assert.That(serializedRefreshed).IsTrue();
        await Assert.That(preparedDestination.WrittenSpan.SequenceEqual(destination.WrittenSpan)).IsTrue();

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(admittedDestination.WrittenSpan.Slice(1)))
            .IsEqualTo(prepared.SchemaId);
        await Assert.That(refreshed.Subject).IsEqualTo("json-v2");
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan.Slice(1)))
            .IsEqualTo(refreshed.SchemaId)
            .And.IsNotEqualTo(prepared.SchemaId);
    }

    [Test]
    public async Task AvroSerializer_PrepareAsync_ObservesAssociationCacheInvalidation()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "avro-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        var schema = (global::Avro.RecordSchema)global::Avro.Schema.Parse(
            """{"type":"record","name":"Order","fields":[{"name":"id","type":"int"}]}""");
        var value = new GenericRecord(schema);
        value.Add("id", 42);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AsyncSubjectNameStrategy = resolver });

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", value);
        await ReplaceAssociationAsync(client, "orders", "avro-v2");
        resolver.ClearCache();
        ResolvedSchemaContext second = await serializer.PrepareAsync("orders", value);

        await Assert.That(first.Subject).IsEqualTo("avro-v1");
        await Assert.That(second.Subject).IsEqualTo("avro-v2");
    }

    [Test]
    public async Task AvroSerializer_InvalidationRejectsStaleSynchronousSerialization()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "avro-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        var schema = (global::Avro.RecordSchema)global::Avro.Schema.Parse(
            """{"type":"record","name":"Order","fields":[{"name":"id","type":"int"}]}""");
        var value = new GenericRecord(schema);
        value.Add("id", 42);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AsyncSubjectNameStrategy = resolver });
        ResolvedSchemaContext prepared = await serializer.PrepareAsync("orders", value);
        var destination = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var admissionSerializer =
            (IAsyncSerializerPreparationAdmission<GenericRecord>)serializer;
        SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync(value, context);

        await ReplaceAssociationAsync(client, "orders", "avro-v2");
        resolver.ClearCache();
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Serialize(value, ref destination, context));
        var admittedDestination = new ArrayBufferWriter<byte>();
        admissionSerializer.SerializePrepared(value, ref admittedDestination, context, in admission);
        var preparedDestination = new ArrayBufferWriter<byte>();
        bool serializedStale = serializer.TrySerializePreparedForTest(value, preparedDestination, context);
        int staleCount = preparedDestination.WrittenCount;
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", value);
        serializer.Serialize(value, ref destination, context);
        bool serializedRefreshed = serializer.TrySerializePreparedForTest(value, preparedDestination, context);

        await Assert.That(serializedStale).IsFalse();
        await Assert.That(staleCount).IsEqualTo(0);
        await Assert.That(serializedRefreshed).IsTrue();
        await Assert.That(preparedDestination.WrittenSpan.SequenceEqual(destination.WrittenSpan)).IsTrue();

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(admittedDestination.WrittenSpan.Slice(1)))
            .IsEqualTo(prepared.SchemaId);
        await Assert.That(refreshed.Subject).IsEqualTo("avro-v2");
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan.Slice(1)))
            .IsEqualTo(refreshed.SchemaId)
            .And.IsNotEqualTo(prepared.SchemaId);
    }

    [Test]
    public async Task ProtobufSerializer_PrepareAsync_ObservesAssociationCacheInvalidation()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "protobuf-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        var value = new TestMessage { Id = 42 };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            client,
            new ProtobufSerializerConfig { AsyncSubjectNameStrategy = resolver });

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", value);
        await ReplaceAssociationAsync(client, "orders", "protobuf-v2");
        resolver.ClearCache();
        ResolvedSchemaContext second = await serializer.PrepareAsync("orders", value);

        await Assert.That(first.Subject).IsEqualTo("protobuf-v1");
        await Assert.That(second.Subject).IsEqualTo("protobuf-v2");
    }

    [Test]
    public async Task ProtobufSerializer_InvalidationRejectsStaleSynchronousSerialization()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "protobuf-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        var value = new TestMessage { Id = 42 };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            client,
            new ProtobufSerializerConfig { AsyncSubjectNameStrategy = resolver });
        ResolvedSchemaContext prepared = await serializer.PrepareAsync("orders", value);
        var destination = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var admissionSerializer =
            (IAsyncSerializerPreparationAdmission<TestMessage>)serializer;
        SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync(value, context);

        await ReplaceAssociationAsync(client, "orders", "protobuf-v2");
        resolver.ClearCache();
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Serialize(value, ref destination, context));
        var admittedDestination = new ArrayBufferWriter<byte>();
        admissionSerializer.SerializePrepared(value, ref admittedDestination, context, in admission);
        var preparedDestination = new ArrayBufferWriter<byte>();
        bool serializedStale = serializer.TrySerializePreparedForTest(value, preparedDestination, context);
        int staleCount = preparedDestination.WrittenCount;
        ResolvedSchemaContext refreshed = await serializer.PrepareAsync("orders", value);
        serializer.Serialize(value, ref destination, context);
        bool serializedRefreshed = serializer.TrySerializePreparedForTest(value, preparedDestination, context);

        await Assert.That(serializedStale).IsFalse();
        await Assert.That(staleCount).IsEqualTo(0);
        await Assert.That(serializedRefreshed).IsTrue();
        await Assert.That(preparedDestination.WrittenSpan.SequenceEqual(destination.WrittenSpan)).IsTrue();

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(admittedDestination.WrittenSpan.Slice(1)))
            .IsEqualTo(prepared.SchemaId);
        await Assert.That(refreshed.Subject).IsEqualTo("protobuf-v2");
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan.Slice(1)))
            .IsEqualTo(refreshed.SchemaId)
            .And.IsNotEqualTo(prepared.SchemaId);
    }

    [Test]
    public async Task DeserializerCache_ObservesAssociationCacheInvalidation()
    {
        using var client = new MockSchemaRegistryClient();
        int schemaId = await client.RegisterSchemaAsync("schema-subject", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{\"type\":\"integer\"}"
        });
        client.AddSchemaSubject(schemaId, "orders-v1");
        client.AddSchemaSubject(schemaId, "orders-v2");
        await AssociateAsync(client, "orders", "orders-v1");
        AssociatedNameStrategy resolver = CreateResolver(client);
        DeserializerSubjectNameCache subjects = DeserializerSubjectNameCache.Create(
            client,
            new SchemaRegistryDeserializerConfig { AsyncSubjectNameStrategy = resolver })!;

        await subjects.PrepareAsync(
            client,
            schemaId,
            "orders",
            isKey: false,
            typeof(int).FullName!,
            CancellationToken.None);
        await Assert.That(client.GetSchemaCallCount).IsEqualTo(2);
        string first = subjects.GetSubjectName(
            schemaId,
            schema: null,
            "orders",
            isKey: false,
            typeof(int).FullName!);

        await ReplaceAssociationAsync(client, "orders", "orders-v2");
        _ = await resolver.RefreshAsync("orders", typeof(int).FullName, isKey: false);

        await Assert.That(subjects.IsPrepared(schemaId, "orders", isKey: false)).IsFalse();
        await subjects.PrepareAsync(
            client,
            schemaId,
            "orders",
            isKey: false,
            typeof(int).FullName!,
            CancellationToken.None);
        string refreshed = subjects.GetSubjectName(
            schemaId,
            schema: null,
            "orders",
            isKey: false,
            typeof(int).FullName!);

        await Assert.That(first).IsEqualTo("orders-v1");
        await Assert.That(refreshed).IsEqualTo("orders-v2");
    }

    [Test]
    public async Task DeserializerCache_InvalidationDuringPreparationRetriesLookup()
    {
        using var client = new MockSchemaRegistryClient();
        int schemaId = await client.RegisterSchemaAsync("schema-subject", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{\"type\":\"integer\"}"
        });
        client.AddSchemaSubject(schemaId, "orders-v1");
        client.AddSchemaSubject(schemaId, "orders-v2");
        await AssociateAsync(client, "orders", "orders-v1");
        var staleResponse = new TaskCompletionSource<IReadOnlyList<Association>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.EnqueueAssociationLookup(staleResponse.Task);
        client.EnqueueAssociationLookup(Task.FromResult<IReadOnlyList<Association>>(
            [CreateAssociation("orders", "orders-v2")]));
        AssociatedNameStrategy resolver = CreateResolver(client);
        DeserializerSubjectNameCache subjects = DeserializerSubjectNameCache.Create(
            client,
            new SchemaRegistryDeserializerConfig { AsyncSubjectNameStrategy = resolver })!;
        ValueTask preparation = subjects.PrepareAsync(
            client,
            schemaId,
            "orders",
            isKey: false,
            typeof(int).FullName!,
            CancellationToken.None);
        await TestWait.UntilAsync(() => client.AssociationLookupCallCount == 1, CancellationToken.None);

        await Assert.That(resolver.Invalidate("orders", typeof(int).FullName, isKey: false)).IsFalse();
        staleResponse.SetResult([CreateAssociation("orders", "orders-v1")]);
        await preparation;

        await Assert.That(subjects.IsPrepared(schemaId, "orders", isKey: false)).IsTrue();
        await Assert.That(subjects.GetSubjectName(
            schemaId,
            schema: null,
            "orders",
            isKey: false,
            typeof(int).FullName!)).IsEqualTo("orders-v2");
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task GenericDeserializer_TombstoneReturnsDefaultWithoutReadingFrame()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = SchemaRegistryDeserializer.Create<string>(
            client,
            static (_, _) => throw new InvalidOperationException("Delegate must not run for a tombstone."));
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            IsNull = true
        };

        string value = deserializer.Deserialize(ReadOnlyMemory<byte>.Empty, context);

        await Assert.That(value).IsNull();
    }

    [Test]
    public async Task GenericDeserializer_PreparedTombstoneReturnsDefaultWithoutPreparation()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = new SchemaRegistryDeserializer<string>(
            client,
            static (_, _) => throw new InvalidOperationException("Delegate must not run for a tombstone."),
            ownsClient: false,
            new CapturingRuleExecutor(),
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix,
                SubjectNameStrategy = SubjectNameStrategy.AssociatedName
            });
        var preparer = (IAsyncDeserializerPreparer<string>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            IsNull = true
        };

        await preparer.PrepareAsync(ReadOnlyMemory<byte>.Empty, context);
        bool deserialized = preparer.TryDeserialize(ReadOnlyMemory<byte>.Empty, context, out string value);

        await Assert.That(deserialized).IsTrue();
        await Assert.That(value).IsNull();
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task GenericDeserializer_AssociatedNamePreparesBeforeReadRules()
    {
        using var client = new MockSchemaRegistryClient();
        const string Subject = "orders-associated-value";
        int schemaId = await client.RegisterSchemaAsync(Subject, new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"integer"}"""
        });
        await AssociateAsync(client, "orders", Subject);
        var executor = new CapturingRuleExecutor();
        await using var deserializer = new SchemaRegistryDeserializer<int>(
            client,
            static (_, _) => 42,
            ownsClient: false,
            executor,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix,
                SubjectNameStrategy = SubjectNameStrategy.AssociatedName
            });
        var preparer = (IAsyncDeserializerPreparer<int>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        byte[] data = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);

        bool cold = preparer.TryDeserialize(data, context, out _);
        await preparer.PrepareAsync(data, context);
        bool warm = preparer.TryDeserialize(data, context, out int value);

        await Assert.That(((IAsyncDeserializerPreparationRequirement)preparer).RequiresPreparation).IsTrue();
        await Assert.That(cold).IsFalse();
        await Assert.That(warm).IsTrue();
        await Assert.That(value).IsEqualTo(42);
        await Assert.That(executor.Subject).IsEqualTo(Subject);
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task GenericDeserializer_InvalidationAfterAdmissionUsesPreparedSubject()
    {
        using var client = new MockSchemaRegistryClient();
        const string Subject = "orders-associated-value";
        int schemaId = await client.RegisterSchemaAsync(Subject, new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"integer"}"""
        });
        await AssociateAsync(client, "orders", Subject);
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var deserializer = new SchemaRegistryDeserializer<int>(
            client,
            static (_, _) => 42,
            ownsClient: false,
            new CapturingRuleExecutor(),
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix,
                AsyncSubjectNameStrategy = resolver
            });
        var preparer = (IAsyncDeserializerPreparer<int>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        byte[] data = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);
        await preparer.PrepareAsync(data, context);
        client.BeforeTryGetCachedSchema = () =>
        {
            client.BeforeTryGetCachedSchema = null;
            resolver.ClearCache();
        };

        bool deserialized = preparer.TryDeserialize(data, context, out int value);

        await Assert.That(deserialized).IsTrue();
        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task JsonDeserializer_InvalidationAfterAdmissionUsesPreparedSubject()
    {
        using var client = new MockSchemaRegistryClient();
        const string Subject = "orders-associated-value";
        int schemaId = await client.RegisterSchemaAsync(Subject, new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"integer"}"""
        });
        await AssociateAsync(client, "orders", Subject);
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var deserializer = new JsonSchemaRegistryDeserializer<int>(
            client,
            jsonOptions: null,
            config: new SchemaRegistryDeserializerConfig { AsyncSubjectNameStrategy = resolver },
            ownsClient: false,
            ruleExecutor: new CapturingRuleExecutor());
        var preparer = (IAsyncDeserializerPreparer<int>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        byte[] data = new byte[7];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);
        data[5] = (byte)'4';
        data[6] = (byte)'2';
        await preparer.PrepareAsync(data, context);
        client.BeforeTryGetCachedSchema = () =>
        {
            client.BeforeTryGetCachedSchema = null;
            resolver.ClearCache();
        };

        bool deserialized = preparer.TryDeserialize(data, context, out int value);

        await Assert.That(deserialized).IsTrue();
        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task AvroDeserializer_InvalidationAfterAdmissionUsesPreparedSubject()
    {
        using var client = new MockSchemaRegistryClient();
        const string Subject = "orders-associated-value";
        const string SchemaString =
            """{"type":"record","name":"Order","fields":[{"name":"id","type":"int"}]}""";
        int schemaId = await client.RegisterSchemaAsync(Subject, new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaString
        });
        await AssociateAsync(client, "orders", Subject);
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig
            {
                AsyncSubjectNameStrategy = resolver,
                RuleExecutor = new CapturingRuleExecutor()
            });
        var preparer = (IAsyncDeserializerPreparer<GenericRecord>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        byte[] data = new byte[6];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);
        data[5] = 84;
        await preparer.PrepareAsync(data, context);
        client.BeforeTryGetCachedSchema = () =>
        {
            client.BeforeTryGetCachedSchema = null;
            resolver.ClearCache();
        };

        bool deserialized = preparer.TryDeserialize(data, context, out GenericRecord value);

        await Assert.That(deserialized).IsTrue();
        await Assert.That(value["id"]).IsEqualTo(42);
    }

    [Test]
    public async Task ProtobufDeserializer_InvalidationAfterAdmissionUsesPreparedSubject()
    {
        using var client = new MockSchemaRegistryClient();
        const string Subject = "orders-associated-value";
        int schemaId = await client.RegisterSchemaAsync(Subject, new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = TestMessage.Descriptor.File.SerializedData.ToBase64()
        });
        await AssociateAsync(client, "orders", Subject);
        AssociatedNameStrategy resolver = CreateResolver(client);
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            client,
            new ProtobufDeserializerConfig
            {
                AsyncSubjectNameStrategy = resolver,
                RuleExecutor = new CapturingRuleExecutor()
            });
        var preparer = (IAsyncDeserializerPreparer<TestMessage>)deserializer;
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        byte[] data = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);
        data[5] = 0;
        data[6] = 8;
        data[7] = 42;
        await preparer.PrepareAsync(data, context);
        client.BeforeTryGetCachedSchema = () =>
        {
            client.BeforeTryGetCachedSchema = null;
            resolver.ClearCache();
        };

        bool deserialized = preparer.TryDeserialize(data, context, out TestMessage value);

        await Assert.That(deserialized).IsTrue();
        await Assert.That(value.Id).IsEqualTo(42);
    }

    [Test]
    public async Task GenericDeserializer_SynchronousStrategyDisablesPreparationPath()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = new SchemaRegistryDeserializer<int>(
            client,
            static (_, _) => 42,
            ownsClient: false,
            ruleExecutor: new CapturingRuleExecutor(),
            config: new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix
            });

        var preparer = (IAsyncDeserializerPreparer<int>)deserializer;

        await Assert.That(((IAsyncDeserializerPreparationRequirement)preparer).RequiresPreparation).IsFalse();
    }

    [Test]
    public async Task SchemaDeserializers_ConfiguredAsyncStrategyEnablesPreparation()
    {
        using var client = new MockSchemaRegistryClient();
        var strategy = new FixedAsyncSubjectNameStrategy("configured-associated");
        var executor = new CapturingRuleExecutor();
        var genericConfig = new SchemaRegistryDeserializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };
        await using var json = new JsonSchemaRegistryDeserializer<int>(
            client,
            jsonOptions: null,
            config: genericConfig,
            ownsClient: false,
            ruleExecutor: executor);
        await using var avro = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig
            {
                AsyncSubjectNameStrategy = strategy,
                RuleExecutor = executor
            });
        await using var protobuf = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            client,
            new ProtobufDeserializerConfig
            {
                AsyncSubjectNameStrategy = strategy,
                RuleExecutor = executor
            });

        await Assert.That(((IAsyncDeserializerPreparationRequirement)json).RequiresPreparation).IsTrue();
        await Assert.That(((IAsyncDeserializerPreparationRequirement)avro).RequiresPreparation).IsTrue();
        await Assert.That(((IAsyncDeserializerPreparationRequirement)protobuf).RequiresPreparation).IsTrue();
    }

    [Test]
    public async Task GenericSerializer_ConfiguredAsyncStrategyIsUsed()
    {
        using var client = new MockSchemaRegistryClient();
        var strategy = new FixedAsyncSubjectNameStrategy("configured-associated");
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            strategy,
            static () => new Schema
            {
                SchemaType = SchemaType.Json,
                SchemaString = """{"type":"integer"}"""
            });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 42);

        await Assert.That(resolved.Subject).IsEqualTo("configured-associated");
        await Assert.That(strategy.CallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Cache_EvictsOldestSuccessfulResolutionAtConfiguredBound()
    {
        using var client = new MockSchemaRegistryClient();
        AssociatedNameStrategy resolver = CreateResolver(client, maxCachedSubjects: 2);

        _ = await resolver.GetSubjectNameAsync("one", "Record", isKey: false);
        _ = await resolver.GetSubjectNameAsync("two", "Record", isKey: false);
        _ = await resolver.GetSubjectNameAsync("three", "Record", isKey: false);

        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(2);
        _ = await resolver.GetSubjectNameAsync("one", "Record", isKey: false);
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(4);
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(2);
    }

    [Test]
    public async Task Invalidate_DuringLookupPreventsStalePublication()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "orders", "orders-v1");
        client.BlockNextAssociationLookup();
        AssociatedNameStrategy resolver = CreateResolver(client);
        ValueTask<string> lookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await client.WaitForBlockedAssociationLookupAsync();

        await Assert.That(resolver.Invalidate("orders", "Order", isKey: false)).IsFalse();
        client.ReleaseBlockedAssociationLookup();
        await Assert.That(await lookup).IsEqualTo("orders-v1");
        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(0);

        _ = await resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task Invalidate_DuringLookupStartsFreshLookupForNewCaller()
    {
        using var client = new MockSchemaRegistryClient();
        var staleResponse = new TaskCompletionSource<IReadOnlyList<Association>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.EnqueueAssociationLookup(staleResponse.Task);
        client.EnqueueAssociationLookup(Task.FromResult<IReadOnlyList<Association>>(
            [CreateAssociation("orders", "orders-v2")]));
        AssociatedNameStrategy resolver = CreateResolver(client);
        ValueTask<string> staleLookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await TestWait.UntilAsync(() => client.AssociationLookupCallCount == 1, CancellationToken.None);

        await Assert.That(resolver.Invalidate("orders", "Order", isKey: false)).IsFalse();
        ValueTask<string> freshLookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        try
        {
            await TestWait.UntilAsync(() => client.AssociationLookupCallCount == 2, CancellationToken.None);
        }
        finally
        {
            staleResponse.TrySetResult([CreateAssociation("orders", "orders-v1")]);
        }

        await Assert.That(await staleLookup).IsEqualTo("orders-v1");
        await Assert.That(await freshLookup).IsEqualTo("orders-v2");
        await Assert.That(await resolver.GetSubjectNameAsync("orders", "Order", isKey: false))
            .IsEqualTo("orders-v2");
    }

    [Test]
    public async Task Invalidate_DoesNotSuppressUnrelatedInFlightPublication()
    {
        using var client = new MockSchemaRegistryClient();
        client.BlockNextAssociationLookup();
        AssociatedNameStrategy resolver = CreateResolver(client);
        ValueTask<string> lookup = resolver.GetSubjectNameAsync("orders", "Order", isKey: false);
        await client.WaitForBlockedAssociationLookupAsync();

        await Assert.That(resolver.Invalidate("payments", "Payment", isKey: false)).IsFalse();
        client.ReleaseBlockedAssociationLookup();
        await Assert.That(await lookup).IsEqualTo("orders-value");

        await Assert.That(resolver.CachedSubjectCount).IsEqualTo(1);
        await Assert.That(resolver.GetSubjectNameAsync("orders", "Order", isKey: false).IsCompletedSuccessfully)
            .IsTrue();
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task ConstructorAndResolution_RejectInvalidConfiguration()
    {
        using var client = new MockSchemaRegistryClient();

        await Assert.That(() => new AssociatedNameStrategy(client, new AssociatedNameStrategyOptions
        {
            MaxCachedSubjects = 0
        })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new AssociatedNameStrategy(client, new AssociatedNameStrategyOptions
        {
            FallbackStrategy = (AssociatedNameFallbackStrategy)int.MaxValue
        })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new AssociatedNameStrategy(client, new AssociatedNameStrategyOptions
        {
            LookupTimeout = TimeSpan.Zero
        })).Throws<ArgumentOutOfRangeException>();
        AssociatedNameStrategy resolver = CreateResolver(client, fallback: AssociatedNameFallbackStrategy.RecordName);
        await Assert.That(() =>
            {
                _ = resolver.GetSubjectNameAsync(" ", "Order", isKey: false);
            })
            .Throws<ArgumentException>();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.GetSubjectNameAsync("orders", recordType: null, isKey: false).AsTask());
    }

    [Test]
    public async Task AssociatedName_RequiresAsyncResolution()
    {
        await Assert.That(() => SubjectNameResolver.GetSubjectName(
                SubjectNameStrategy.AssociatedName,
                "orders",
                "Order",
                isKey: false,
                useLegacySubjectNames: false))
            .Throws<InvalidOperationException>();
    }

    private static AssociatedNameStrategy CreateResolver(
        ISchemaRegistryClient client,
        AssociatedNameFallbackStrategy fallback = AssociatedNameFallbackStrategy.TopicName,
        int maxCachedSubjects = 1000,
        TimeSpan? lookupTimeout = null)
    {
        return new(client, new AssociatedNameStrategyOptions
        {
            KafkaClusterId = ClusterId,
            FallbackStrategy = fallback,
            MaxCachedSubjects = maxCachedSubjects,
            LookupTimeout = lookupTimeout ?? TimeSpan.FromSeconds(30)
        });
    }

    private static async Task ReplaceAssociationAsync(
        MockSchemaRegistryClient client,
        string topic,
        string subject)
    {
        await client.DeleteAssociationsAsync(ResourceId(topic), "topic", ["value"]);
        await AssociateAsync(client, topic, subject);
    }

    private static Association CreateAssociation(string topic, string subject)
    {
        return new()
        {
            Subject = subject,
            Guid = $"guid-{subject}",
            ResourceName = topic,
            ResourceNamespace = ClusterId,
            ResourceId = ResourceId(topic),
            ResourceType = "topic",
            AssociationType = "value",
            Lifecycle = "WEAK"
        };
    }

    private static Task<AssociationResponse> AssociateAsync(
        ISchemaRegistryClient client,
        string topic,
        string subject,
        bool isKey = false)
    {
        return client.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = topic,
            ResourceNamespace = ClusterId,
            ResourceId = ResourceId(topic),
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = subject,
                    AssociationType = isKey ? "key" : "value",
                    Lifecycle = "WEAK"
                }
            ]
        });
    }

    private static string ResourceId(string topic)
    {
        return $"{ClusterId}:{topic}";
    }

    private sealed class CapturingRuleExecutor : ISchemaRegistryRuleExecutor
    {
        public string? Subject
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            return payload;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            Subject = context.Subject;
            return payload;
        }
    }

    private sealed class FixedAsyncSubjectNameStrategy(string subject) : IAsyncSubjectNameStrategy
    {
        public int CallCount
        {
            get; private set;
        }

        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return new ValueTask<string>(subject);
        }
    }
}
