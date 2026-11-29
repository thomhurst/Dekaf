using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using Avro.Generic;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaPreparationTests
{
    private const string AvroSchemaText = """
        {
          "type": "record",
          "name": "PreparedRecord",
          "namespace": "dekaf.tests",
          "fields": [{ "name": "id", "type": "int" }]
        }
        """;

    [Test]
    public async Task Generic_PrepareAsync_ReturnsContextAndCachesSynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(registry, schema);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 42);
        ValueTask<ResolvedSchemaContext> cached = serializer.PrepareAsync("orders", 42);

        await Assert.That(resolved.Subject).IsEqualTo("orders-value");
        await Assert.That(resolved.SchemaId).IsEqualTo(1);
        await Assert.That(resolved.Schema).IsSameReferenceAs(schema);
        await Assert.That(cached.IsCompletedSuccessfully).IsTrue();
        await Assert.That((await cached).SchemaId).IsEqualTo(resolved.SchemaId);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Generic_PrepareAsync_SubjectCacheTurnoverCompletesFromResolvedSchemaSynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaFactoryCalls = 0;
        await using var serializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            () =>
            {
                Interlocked.Increment(ref schemaFactoryCalls);
                return CreateReferencedSchema(version: 1);
            },
            subjectNameStrategy: SubjectNameStrategy.RecordName);

        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            _ = await serializer.PrepareAsync($"topic-{index}", 42);
        }

        ValueTask<ResolvedSchemaContext> overflow = serializer.PrepareAsync("overflow-a", 42);

        await Assert.That(overflow.IsCompletedSuccessfully).IsTrue();
        await Assert.That((await overflow).SchemaId).IsEqualTo(1);
        await Assert.That(schemaFactoryCalls).IsEqualTo(1);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Generic_PrepareAsync_SubjectDependentFactoryCachesSchemaBeforeContextTurnover()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaFactoryCalls = 0;
        await using var serializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            _ =>
            {
                Interlocked.Increment(ref schemaFactoryCalls);
                return CreateDataContractSchema(owner: "payments");
            },
            subjectNameStrategy: SubjectNameStrategy.RecordName);

        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            _ = await serializer.PrepareAsync($"topic-{index}", 42);
        }

        for (int index = 0; index < 6; index++)
        {
            ValueTask<ResolvedSchemaContext> overflow = serializer.PrepareAsync($"overflow-{index % 3}", 42);
            await Assert.That(overflow.IsCompletedSuccessfully).IsTrue();
            await Assert.That((await overflow).SchemaId).IsEqualTo(1);
        }

        await Assert.That(schemaFactoryCalls).IsEqualTo(1);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Generic_PrepareAsync_SubjectFactoryRetainsNewestOverflowSubject()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaFactoryCalls = 0;
        await using var serializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            _ =>
            {
                Interlocked.Increment(ref schemaFactoryCalls);
                return CreateDataContractSchema(owner: "payments");
            },
            subjectNameStrategy: SubjectNameStrategy.TopicName);

        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            _ = await serializer.PrepareAsync($"topic-{index}", 42);
        }

        for (int index = 0; index < 4; index++)
        {
            _ = await serializer.PrepareAsync($"overflow-{index}", 42);
        }

        for (int index = 0; index < 30; index++)
        {
            _ = await serializer.PrepareAsync("overflow-4", 42);
        }

        await Assert.That(schemaFactoryCalls)
            .IsEqualTo(SubjectSchemaIdCache.MaxCachedEntries + 5);
    }

    [Test]
    public async Task Generic_PrepareAsync_SubjectFactoryRetainsFourteenOverflowSubjects()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaFactoryCalls = 0;
        await using var serializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            _ =>
            {
                Interlocked.Increment(ref schemaFactoryCalls);
                return CreateDataContractSchema(owner: "payments");
            },
            subjectNameStrategy: SubjectNameStrategy.TopicName);

        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            _ = await serializer.PrepareAsync($"topic-{index}", 42);
        }

        for (int index = 0; index < 56; index++)
        {
            _ = await serializer.PrepareAsync($"overflow-{index % 14}", 42);
        }

        await Assert.That(schemaFactoryCalls)
            .IsEqualTo(SubjectSchemaIdCache.MaxCachedEntries + 14);
    }

    [Test]
    public async Task Json_PrepareAsync_ReturnsKeyContextAndPreventsSerializeRefetch()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<PreparationPayload>(
            registry,
            "{\"type\":\"object\"}");

        ResolvedSchemaContext resolved = await serializer.PrepareAsync(
            "orders",
            new PreparationPayload { Id = 42 },
            isKey: true);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(
            new PreparationPayload { Id = 42 },
            ref buffer,
            new SerializationContext { Topic = "orders", Component = SerializationComponent.Key });

        await Assert.That(resolved.Subject).IsEqualTo("orders-key");
        await Assert.That(resolved.Schema.SchemaType).IsEqualTo(SchemaType.Json);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4)))
            .IsEqualTo(resolved.SchemaId);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Json_PrepareAsync_AssociatedNameUsesRegistryAssociation()
    {
        using var registry = new MockSchemaRegistryClient();
        await AssociateSubjectAsync(registry, "orders", "json-associated");
        await using var serializer = new JsonSchemaRegistrySerializer<PreparationPayload>(
            registry,
            "{\"type\":\"object\"}",
            subjectNameStrategy: SubjectNameStrategy.AssociatedName);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", new PreparationPayload { Id = 42 });

        await Assert.That(resolved.Subject).IsEqualTo("json-associated");
    }

    [Test]
    public async Task Json_PrepareAsync_LookupReturnsExactRegisteredSchemaWhenNewerVersionExists()
    {
        using var registry = new MockSchemaRegistryClient();
        var registeredSchema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"object","required":["id"]}"""
        };
        int schemaId = await registry.RegisterSchemaAsync("orders-value", registeredSchema);
        int latestSchemaId = await registry.RegisterSchemaAsync("orders-value", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"object","required":["id","name"]}"""
        });
        await using var serializer = new JsonSchemaRegistrySerializer<PreparationPayload>(
            registry,
            registeredSchema.SchemaString,
            autoRegisterSchemas: false);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", new PreparationPayload { Id = 42 });
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(
            new PreparationPayload { Id = 42 },
            ref buffer,
            new SerializationContext { Topic = "orders", Component = SerializationComponent.Value });

        await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
        await Assert.That(resolved.Schema).IsSameReferenceAs(registeredSchema);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4)))
            .IsEqualTo(schemaId)
            .And.IsNotEqualTo(latestSchemaId);
    }

    [Test]
    public async Task Generic_PrepareAsync_LookupReturnsRegisteredSchema()
    {
        using var registry = new MockSchemaRegistryClient();
        var registeredSchema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "registered-schema"
        };
        int schemaId = await registry.RegisterSchemaAsync("orders-value", registeredSchema);
        var factorySchema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "factory-schema"
        };
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(
            registry,
            factorySchema,
            autoRegisterSchemas: false);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 42);

        await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
        await Assert.That(resolved.Schema).IsSameReferenceAs(registeredSchema);
    }

    [Test]
    public async Task Avro_WarmupAsync_DelegatesToResolvedContext()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);
        GenericRecord record = CreateAvroRecord(42);

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", record);
        int warmedId = await serializer.WarmupAsync("orders", record);

        await Assert.That(resolved.Subject).IsEqualTo("orders-value");
        await Assert.That(resolved.SchemaId).IsEqualTo(warmedId);
        await Assert.That(resolved.Schema.SchemaType).IsEqualTo(SchemaType.Avro);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Avro_PrepareAsync_AssociatedNameUsesRegistryAssociation()
    {
        using var registry = new MockSchemaRegistryClient();
        await AssociateSubjectAsync(registry, "orders", "avro-associated");
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.AssociatedName });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", CreateAvroRecord(42));

        await Assert.That(resolved.Subject).IsEqualTo("avro-associated");
    }

    [Test]
    public async Task Avro_PrepareAsync_UseLatestVersion_ReturnsRegisteredSchema()
    {
        using var registry = new MockSchemaRegistryClient();
        var registeredSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = AvroSchemaText
        };
        int schemaId = await registry.RegisterSchemaAsync("orders-value", registeredSchema);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig { UseLatestVersion = true });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", CreateAvroRecord(42));

        await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
        await Assert.That(resolved.Schema).IsSameReferenceAs(registeredSchema);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Protobuf_PrepareAsync_UseLatestVersion_ReturnsRegisteredSchema()
    {
        using var registry = new MockSchemaRegistryClient();
        var registeredSchema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = TestMessage.Descriptor.File.SerializedData.ToBase64()
        };
        int schemaId = await registry.RegisterSchemaAsync("orders-value", registeredSchema);
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { UseLatestVersion = true });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", new TestMessage { Id = 42 });

        await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
        await Assert.That(resolved.Schema).IsSameReferenceAs(registeredSchema);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Protobuf_PrepareAsync_ReturnsContextAndPreventsSerializeRefetch()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry);
        var value = new TestMessage { Id = 42, Name = "prepared" };

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", value, isKey: true);
        ValueTask<ResolvedSchemaContext> cached = serializer.PrepareAsync("orders", value, isKey: true);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(
            value,
            ref buffer,
            new SerializationContext { Topic = "orders", Component = SerializationComponent.Key });

        await Assert.That(resolved.Subject).IsEqualTo("orders-key");
        await Assert.That(resolved.Schema.SchemaType).IsEqualTo(SchemaType.Protobuf);
        await Assert.That(cached.IsCompletedSuccessfully).IsTrue();
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4)))
            .IsEqualTo(resolved.SchemaId);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Protobuf_PrepareAsync_AssociatedNameUsesRegistryAssociation()
    {
        using var registry = new MockSchemaRegistryClient();
        await AssociateSubjectAsync(registry, "orders", "protobuf-associated");
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.AssociatedName });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", new TestMessage { Id = 42 });

        await Assert.That(resolved.Subject).IsEqualTo("protobuf-associated");
    }

    [Test]
    public async Task Generic_PrepareAsync_DifferentTopicsAndComponents_DoNotCollide()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(
            registry,
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" });

        ResolvedSchemaContext firstValue = await serializer.PrepareAsync("orders-a", 1);
        ResolvedSchemaContext firstKey = await serializer.PrepareAsync("orders-a", 1, isKey: true);
        ResolvedSchemaContext secondValue = await serializer.PrepareAsync("orders-b", 1);

        await Assert.That(firstValue.Subject).IsEqualTo("orders-a-value");
        await Assert.That(firstKey.Subject).IsEqualTo("orders-a-key");
        await Assert.That(secondValue.Subject).IsEqualTo("orders-b-value");
        await Assert.That(new[] { firstValue.SchemaId, firstKey.SchemaId, secondValue.SchemaId }.Distinct().Count())
            .IsEqualTo(3);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(3);
    }

    [Test]
    public async Task Protobuf_PrepareAsync_DifferentTopicsAndComponents_DoNotCollide()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry);
        var value = new TestMessage { Id = 42 };

        ResolvedSchemaContext firstValue = await serializer.PrepareAsync("orders-a", value);
        ResolvedSchemaContext firstKey = await serializer.PrepareAsync("orders-a", value, isKey: true);
        ResolvedSchemaContext secondValue = await serializer.PrepareAsync("orders-b", value);

        await Assert.That(firstValue.Subject).IsEqualTo("orders-a-value");
        await Assert.That(firstKey.Subject).IsEqualTo("orders-a-key");
        await Assert.That(secondValue.Subject).IsEqualTo("orders-b-value");
        await Assert.That(new[] { firstValue.SchemaId, firstKey.SchemaId, secondValue.SchemaId }.Distinct().Count())
            .IsEqualTo(3);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(3);
    }

    [Test]
    public async Task Generic_ProducerFirstUse_PreparesAsynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(
            registry,
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" });

        await AssertProducerPreparationIsAsync(registry, serializer, 42);
    }

    [Test]
    public async Task Json_ProducerFirstUse_PreparesAsynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<PreparationPayload>(
            registry,
            "{\"type\":\"object\"}");

        await AssertProducerPreparationIsAsync(
            registry,
            serializer,
            new PreparationPayload { Id = 42 });
    }

    [Test]
    public async Task Avro_ProducerFirstUse_PreparesAsynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);

        await AssertProducerPreparationIsAsync(registry, serializer, CreateAvroRecord(42));
    }

    [Test]
    public async Task Protobuf_ProducerFirstUse_PreparesAsynchronously()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry);

        await AssertProducerPreparationIsAsync(
            registry,
            serializer,
            new TestMessage { Id = 42, Name = "prepared" });
    }

    [Test]
    public async Task Generic_PrepareAsync_ConcurrentFirstUse_IsSingleFlight()
    {
        using var registry = new MockSchemaRegistryClient();
        registry.BlockNextGetOrRegisterSchema();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(registry, schema);

        ValueTask<ResolvedSchemaContext> first = serializer.PrepareAsync("orders", 1);
        await registry.WaitForBlockedGetOrRegisterSchemaAsync();
        ValueTask<ResolvedSchemaContext> second = serializer.PrepareAsync("orders", 2);

        await Assert.That(first.IsCompleted).IsFalse();
        await Assert.That(second.IsCompleted).IsFalse();
        registry.ReleaseBlockedGetOrRegisterSchema();
        ResolvedSchemaContext[] results = await Task.WhenAll(first.AsTask(), second.AsTask());

        await Assert.That(results[0]).IsEqualTo(results[1]);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Generic_PrepareAsync_FailureDoesNotPoisonRetry()
    {
        using var registry = new MockSchemaRegistryClient { GetOrRegisterSchemaFailuresRemaining = 1 };
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(registry, schema);

        await Assert.That(async () => await serializer.PrepareAsync("orders", 1))
            .Throws<SchemaRegistryException>();
        ResolvedSchemaContext resolved = await serializer.PrepareAsync("orders", 1);

        await Assert.That(resolved.SchemaId).IsGreaterThan(0);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task Generic_PrepareAsync_CanceledWaiterDoesNotCancelSharedResolution()
    {
        using var registry = new MockSchemaRegistryClient();
        registry.BlockNextGetOrRegisterSchema();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(registry, schema);
        using var cancellation = new CancellationTokenSource();

        ValueTask<ResolvedSchemaContext> canceledWaiter = serializer.PrepareAsync("orders", 1, cancellationToken: cancellation.Token);
        await registry.WaitForBlockedGetOrRegisterSchemaAsync();
        ValueTask<ResolvedSchemaContext> successfulWaiter = serializer.PrepareAsync("orders", 2);
        cancellation.Cancel();

        try
        {
            await Assert.That(async () => await canceledWaiter).Throws<OperationCanceledException>();
            await Assert.That(registry.LastGetOrRegisterSchemaCancellationToken.CanBeCanceled).IsTrue();
            await Assert.That(registry.LastGetOrRegisterSchemaCancellationToken.IsCancellationRequested).IsFalse();
        }
        finally
        {
            registry.ReleaseBlockedGetOrRegisterSchema();
        }

        await Assert.That((await successfulWaiter).SchemaId).IsGreaterThan(0);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Generic_PrepareAsync_UsesIndependentRegistryTimeout()
    {
        using var registry = new MockSchemaRegistryClient();
        registry.BlockNextGetOrRegisterSchema();
        await using SchemaRegistrySerializer<int> serializer = CreateGenericSerializer(
            registry,
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" });

        await AssertRegistryResolutionUsesIndependentTimeoutAsync(registry, serializer, 42);
    }

    [Test]
    public async Task Json_PrepareAsync_UsesIndependentRegistryTimeout()
    {
        using var registry = new MockSchemaRegistryClient();
        registry.BlockNextGetOrRegisterSchema();
        await using var serializer = new JsonSchemaRegistrySerializer<PreparationPayload>(
            registry,
            "{\"type\":\"object\"}");

        await AssertRegistryResolutionUsesIndependentTimeoutAsync(
            registry,
            serializer,
            new PreparationPayload { Id = 42 });
    }

    [Test]
    public async Task Avro_PrepareAsync_UsesIndependentRegistryTimeout()
    {
        using var registry = new MockSchemaRegistryClient();
        registry.BlockNextGetOrRegisterSchema();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);

        await AssertRegistryResolutionUsesIndependentTimeoutAsync(
            registry,
            serializer,
            CreateAvroRecord(42));
    }

    [Test]
    public async Task ResolutionCache_DeduplicatesEquivalentReferencesWithoutCollidingVersions()
    {
        var cache = new SchemaResolutionCache<int>();
        var counter = new ResolutionCounter();
        Schema firstSchema = CreateReferencedSchema(version: 1);
        Schema equivalentSchema = CreateReferencedSchema(version: 1);
        Schema differentSchema = CreateReferencedSchema(version: 2);

        int first = await cache.ResolveAsync(
            "orders-value",
            firstSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        int equivalent = await cache.ResolveAsync(
            "orders-value",
            equivalentSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        int different = await cache.ResolveAsync(
            "orders-value",
            differentSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);

        await Assert.That(equivalent).IsEqualTo(first);
        await Assert.That(different).IsNotEqualTo(first);
        await Assert.That(counter.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ResolutionCache_ComputesReferenceFingerprintOncePerSchema()
    {
        var cache = new SchemaResolutionCache<int>();
        var references = new CountingSchemaReferenceList(
            [new SchemaReference { Name = "dependency.proto", Subject = "dependency.proto", Version = 1 }]);
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "root",
            References = references
        };

        _ = await cache.ResolveAsync(
            "orders-value",
            schema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None);
        int readsAfterResolution = references.IndexerReadCount;
        for (int index = 0; index < 100; index++)
        {
            _ = await cache.ResolveAsync(
                "orders-value",
                schema,
                0,
                static (_, _, _) => Task.FromResult(2),
                CancellationToken.None);
        }

        await Assert.That(readsAfterResolution).IsGreaterThan(0);
        await Assert.That(references.IndexerReadCount).IsEqualTo(readsAfterResolution);
    }

    [Test]
    public async Task ResolutionCache_DeduplicatesEquivalentMetadataAndRulesWithoutCollidingContents()
    {
        var cache = new SchemaResolutionCache<int>();
        var counter = new ResolutionCounter();
        Schema firstSchema = CreateDataContractSchema(owner: "payments");
        Schema equivalentSchema = CreateDataContractSchema(owner: "payments");
        Schema differentSchema = CreateDataContractSchema(owner: "fraud");

        int first = await cache.ResolveAsync(
            "orders-value",
            firstSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        int equivalent = await cache.ResolveAsync(
            "orders-value",
            equivalentSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        int different = await cache.ResolveAsync(
            "orders-value",
            differentSchema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);

        await Assert.That(equivalent).IsEqualTo(first);
        await Assert.That(different).IsNotEqualTo(first);
        await Assert.That(counter.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ResolutionCache_FingerprintIncludesMetadataAndRules()
    {
        Schema firstSchema = CreateDataContractSchema(owner: "payments");
        Schema equivalentSchema = CreateDataContractSchema(owner: "payments");
        Schema differentMetadataSchema = CreateDataContractSchema(owner: "fraud");
        Schema differentRuleSchema = CreateDataContractSchema(owner: "payments", ruleType: "CEL");

        int firstFingerprint = SchemaDataContractFingerprintCache.GetHashCode(firstSchema);
        int equivalentFingerprint = SchemaDataContractFingerprintCache.GetHashCode(equivalentSchema);
        int differentMetadataFingerprint = SchemaDataContractFingerprintCache.GetHashCode(differentMetadataSchema);
        int differentRuleFingerprint = SchemaDataContractFingerprintCache.GetHashCode(differentRuleSchema);

        await Assert.That(equivalentFingerprint).IsEqualTo(firstFingerprint);
        await Assert.That(differentMetadataFingerprint).IsNotEqualTo(firstFingerprint);
        await Assert.That(differentRuleFingerprint).IsNotEqualTo(firstFingerprint);
        await Assert.That(SchemaDataContractFingerprintCache.GetHashCode(firstSchema)).IsEqualTo(firstFingerprint);
    }

    [Test]
    public async Task ResolutionCache_WarmHitCompletesDespiteCanceledWaiter()
    {
        var cache = new SchemaResolutionCache<int>();
        var counter = new ResolutionCounter();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };

        _ = await cache.ResolveAsync(
            "orders-value",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        ValueTask<int> cached = cache.ResolveAsync(
            "orders-value",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            cancellation.Token);

        await Assert.That(cached.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await cached).IsEqualTo(1);
        await Assert.That(counter.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ResolutionCache_ColdMissHonorsCanceledWaiterBeforeStartingResolution()
    {
        var cache = new SchemaResolutionCache<int>();
        var counter = new ResolutionCounter();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () => await cache.ResolveAsync(
                "orders-value",
                schema,
                counter,
                static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
                cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(counter.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ResolutionCache_EvictsOldestCompletedEntryAtCapacity()
    {
        var cache = new SchemaResolutionCache<int>(maxCachedEntries: 2);
        var counter = new ResolutionCounter();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };

        await cache.ResolveAsync(
            "orders-a",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        await cache.ResolveAsync(
            "orders-b",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        await cache.ResolveAsync(
            "orders-c",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        int reloaded = await cache.ResolveAsync(
            "orders-a",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);
        ValueTask<int> retained = cache.ResolveAsync(
            "orders-c",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);

        await Assert.That(reloaded).IsEqualTo(4);
        await Assert.That(retained.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await retained).IsEqualTo(3);
        await Assert.That(counter.Count).IsEqualTo(4);
        await Assert.That(cache.CachedEntryCount).IsEqualTo(2);
    }

    [Test]
    public async Task ResolutionCache_ExactRemoval_AllowsReplacement()
    {
        var cache = new SchemaResolutionCache<int>();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        int first = await cache.ResolveAsync(
            "orders-value",
            schema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None);

        bool removed = cache.TryRemove("orders-value", schema, first);
        bool removedAgain = cache.TryRemove("orders-value", schema, first);
        int replacement = await cache.ResolveAsync(
            "orders-value",
            schema,
            0,
            static (_, _, _) => Task.FromResult(2),
            CancellationToken.None);

        await Assert.That(removed).IsTrue();
        await Assert.That(removedAgain).IsFalse();
        await Assert.That(replacement).IsEqualTo(2);
        await Assert.That(cache.CachedEntryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolutionCache_CoalescesConcurrentMissWhenAtCapacity()
    {
        var cache = new SchemaResolutionCache<int>(maxCachedEntries: 1);
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        await cache.ResolveAsync(
            "cached",
            schema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None);

        var counter = new ResolutionCounter();
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        (ResolutionCounter Counter, TaskCompletionSource<int> Completion) state = (Counter: counter, Completion: completion);
        Task<int> first = cache.ResolveAsync(
            "new",
            schema,
            state,
            static (arguments, _, _) =>
            {
                Interlocked.Increment(ref arguments.Counter.Count);
                return arguments.Completion.Task;
            },
            CancellationToken.None).AsTask();
        Task<int> second = cache.ResolveAsync(
            "new",
            schema,
            state,
            static (arguments, _, _) =>
            {
                Interlocked.Increment(ref arguments.Counter.Count);
                return arguments.Completion.Task;
            },
            CancellationToken.None).AsTask();

        await Assert.That(counter.Count).IsEqualTo(1);
        completion.SetResult(42);
        await Task.WhenAll(first, second);
        ValueTask<int> cached = cache.ResolveAsync(
            "new",
            schema,
            state,
            static (arguments, _, _) =>
            {
                Interlocked.Increment(ref arguments.Counter.Count);
                return arguments.Completion.Task;
            },
            CancellationToken.None);

        await Assert.That(first.Result).IsEqualTo(42);
        await Assert.That(second.Result).IsEqualTo(42);
        await Assert.That(cached.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await cached).IsEqualTo(42);
        await Assert.That(counter.Count).IsEqualTo(1);
        await Assert.That(cache.CachedEntryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolutionCache_ConcurrentTurnoverStaysBounded()
    {
        const int Capacity = 16;
        var cache = new SchemaResolutionCache<int>(Capacity);
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolutions = new Task<int>[1_024];
        for (int index = 0; index < resolutions.Length; index++)
        {
            resolutions[index] = cache.ResolveAsync(
                $"orders-{index}",
                schema,
                (Value: index, Gate: gate),
                static async (state, _, _) =>
                {
                    await state.Gate.Task;
                    return state.Value;
                },
                CancellationToken.None).AsTask();
        }

        gate.SetResult();
        await Task.WhenAll(resolutions);

        await Assert.That(cache.CachedEntryCount).IsEqualTo(Capacity);
    }

    [Test]
    public async Task ResolutionCache_CanceledResolutionDoesNotPoisonRetry()
    {
        var cache = new SchemaResolutionCache<int>();
        var counter = new ResolutionCounter();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" };

        await Assert.That(async () => await cache.ResolveAsync(
                "orders-value",
                schema,
                counter,
                static (state, _, _) =>
                {
                    int attempt = Interlocked.Increment(ref state.Count);
                    return attempt == 1
                        ? Task.FromCanceled<int>(new CancellationToken(canceled: true))
                        : Task.FromResult(attempt);
                },
                CancellationToken.None))
            .Throws<OperationCanceledException>();
        int resolved = await cache.ResolveAsync(
            "orders-value",
            schema,
            counter,
            static (state, _, _) => Task.FromResult(Interlocked.Increment(ref state.Count)),
            CancellationToken.None);

        await Assert.That(resolved).IsEqualTo(2);
        await Assert.That(counter.Count).IsEqualTo(2);
    }

    [Test]
    public async Task OperationTimeout_BoundsOperationThatIgnoresCancellation()
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> operation = SchemaRegistryOperationTimeout.ExecuteAsync(
            _ => completion.Task,
            TimeSpan.FromMilliseconds(20),
            "timed out");

        try
        {
            await Assert.That(async () => await operation.WaitAsync(TimeSpan.FromSeconds(2)))
                .Throws<TimeoutException>();
        }
        finally
        {
            completion.TrySetResult(42);
        }
    }

    private static SchemaRegistrySerializer<int> CreateGenericSerializer(
        ISchemaRegistryClient registry,
        Schema schema,
        bool autoRegisterSchemas = true)
    {
        return new(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            () => schema,
            autoRegisterSchemas: autoRegisterSchemas);
    }

    private static GenericRecord CreateAvroRecord(int id)
    {
        var schema = (Avro.RecordSchema)AvroSchema.Parse(AvroSchemaText);
        var record = new GenericRecord(schema);
        record.Add("id", id);
        return record;
    }

    private static async Task AssertProducerPreparationIsAsync<TValue>(
        MockSchemaRegistryClient registry,
        ISerializer<TValue> serializer,
        TValue value)
    {
        registry.BlockNextGetOrRegisterSchema();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "schema-preparation-test",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };
        await using var producer = new KafkaProducer<string, TValue>(
            options,
            Serializers.String,
            serializer);
        await producer.StopSenderLoopsForTestingAsync();
        SetField(producer, "_initialized", true);
        using var cancellation = new CancellationTokenSource();

        Task<RecordMetadata> produce = producer.ProduceAsync(
            new ProducerMessage<string, TValue>
            {
                Topic = "orders",
                Key = "key",
                Value = value
            },
            cancellation.Token).AsTask();

        await registry.WaitForBlockedGetOrRegisterSchemaAsync();
        await Assert.That(produce.IsCompleted).IsFalse();
        cancellation.Cancel();

        try
        {
            await Assert.That(async () => await produce).Throws<OperationCanceledException>();
        }
        finally
        {
            registry.ReleaseBlockedGetOrRegisterSchema();
        }

        var preparer = (IAsyncSerializerPreparer<TValue>)serializer;
        await preparer.PrepareAsync(
            value,
            new SerializationContext
            {
                Topic = "orders",
                Component = SerializationComponent.Value
            });
    }

    private static async Task AssertRegistryResolutionUsesIndependentTimeoutAsync<TValue>(
        MockSchemaRegistryClient registry,
        IAsyncSerializerPreparer<TValue> serializer,
        TValue value)
    {
        ValueTask preparation = serializer.PrepareAsync(
            value,
            new SerializationContext
            {
                Topic = "orders",
                Component = SerializationComponent.Value
            });
        await registry.WaitForBlockedGetOrRegisterSchemaAsync();

        try
        {
            await Assert.That(registry.LastGetOrRegisterSchemaCancellationToken.CanBeCanceled).IsTrue();
        }
        finally
        {
            registry.ReleaseBlockedGetOrRegisterSchema();
        }

        await preparation;
    }

    private static async Task AssociateSubjectAsync(
        ISchemaRegistryClient registry,
        string topic,
        string subject)
    {
        _ = await registry.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = topic,
            ResourceNamespace = "test-cluster",
            ResourceId = $"test-cluster:{topic}",
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = subject,
                    AssociationType = "value",
                    Lifecycle = "WEAK"
                }
            ]
        });
    }

    private static void SetField<T>(object target, string name, T value)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        target.GetType().GetField(name, Flags)!.SetValue(target, value);
    }

    private static Schema CreateReferencedSchema(int version)
    {
        return new()
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "root",
            References =
            [
                new SchemaReference
                {
                    Name = "dependency.proto",
                    Subject = "dependency.proto",
                    Version = version
                }
            ]
        };
    }

    private static Schema CreateDataContractSchema(string owner, string ruleType = "ENCRYPT")
    {
        return new()
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.id"] = new HashSet<string>(["PII"], StringComparer.Ordinal)
                },
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["owner"] = owner
                },
                Sensitive = new HashSet<string>(["owner"], StringComparer.Ordinal)
            },
            RuleSet = new SchemaRuleSet
            {
                EnableAt = "1",
                EncodingRules =
                [
                    new SchemaRule
                    {
                        Name = "encrypt-id",
                        Doc = "Encrypt the identifier.",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.WriteRead,
                        Type = ruleType,
                        Tags = new HashSet<string>(["PII"], StringComparer.Ordinal),
                        Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["encrypt.kek.name"] = "orders-kek"
                        },
                        Expr = "true",
                        OnSuccess = "NONE",
                        OnFailure = "ERROR"
                    }
                ]
            }
        };
    }

    private sealed class ResolutionCounter
    {
        internal int Count;
    }

    private sealed class CountingSchemaReferenceList(IReadOnlyList<SchemaReference> values) :
        IReadOnlyList<SchemaReference>
    {
        private int _indexerReadCount;

        internal int IndexerReadCount => Volatile.Read(ref _indexerReadCount);

        public int Count => values.Count;

        public SchemaReference this[int index]
        {
            get
            {
                Interlocked.Increment(ref _indexerReadCount);
                return values[index];
            }
        }

        public IEnumerator<SchemaReference> GetEnumerator()
        {
            return values.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    private sealed class PreparationPayload
    {
        public int Id
        {
            get; init;
        }
    }
}
