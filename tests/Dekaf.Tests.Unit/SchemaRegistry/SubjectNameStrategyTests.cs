using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SubjectNameStrategyTests
{
    // --- TopicNameStrategy Tests ---

    [Test]
    public async Task TopicNameStrategy_Value_ReturnsTopicDashValue()
    {
        var strategy = new TopicNameStrategy();
        string result = strategy.GetSubjectName("my-topic", "com.example.MyRecord", isKey: false);
        await Assert.That(result).IsEqualTo("my-topic-value");
    }

    [Test]
    public async Task TopicNameStrategy_Key_ReturnsTopicDashKey()
    {
        var strategy = new TopicNameStrategy();
        string result = strategy.GetSubjectName("my-topic", "com.example.MyRecord", isKey: true);
        await Assert.That(result).IsEqualTo("my-topic-key");
    }

    [Test]
    public async Task TopicNameStrategy_IgnoresRecordType()
    {
        var strategy = new TopicNameStrategy();
        string resultWithRecord = strategy.GetSubjectName("orders", "com.example.Order", isKey: false);
        string resultWithNull = strategy.GetSubjectName("orders", null, isKey: false);
        await Assert.That(resultWithRecord).IsEqualTo("orders-value");
        await Assert.That(resultWithNull).IsEqualTo("orders-value");
    }

    // --- RecordNameStrategy Tests ---

    [Test]
    public async Task RecordNameStrategy_ReturnsRecordTypeName()
    {
        var strategy = new RecordNameStrategy();
        string result = strategy.GetSubjectName("my-topic", "com.example.MyRecord", isKey: false);
        await Assert.That(result).IsEqualTo("com.example.MyRecord");
    }

    [Test]
    public async Task RecordNameStrategy_IgnoresTopic()
    {
        var strategy = new RecordNameStrategy();
        string result1 = strategy.GetSubjectName("topic-a", "com.example.MyRecord", isKey: false);
        string result2 = strategy.GetSubjectName("topic-b", "com.example.MyRecord", isKey: true);
        await Assert.That(result1).IsEqualTo("com.example.MyRecord");
        await Assert.That(result2).IsEqualTo("com.example.MyRecord");
    }

    [Test]
    public async Task RecordNameStrategy_ThrowsWhenRecordTypeIsNull()
    {
        var strategy = new RecordNameStrategy();
        await Assert.That(() => strategy.GetSubjectName("my-topic", null, isKey: false))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("RecordNameStrategy requires a record type name");
    }

    [Test]
    public async Task RecordNameStrategy_ThrowsWhenRecordTypeIsEmpty()
    {
        var strategy = new RecordNameStrategy();
        await Assert.That(() => strategy.GetSubjectName("my-topic", "", isKey: false))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("RecordNameStrategy requires a record type name");
    }

    // --- TopicRecordNameStrategy Tests ---

    [Test]
    public async Task TopicRecordNameStrategy_Value_ReturnsTopicDashRecordType()
    {
        var strategy = new TopicRecordNameStrategy();
        string result = strategy.GetSubjectName("my-topic", "com.example.MyRecord", isKey: false);
        await Assert.That(result).IsEqualTo("my-topic-com.example.MyRecord");
    }

    [Test]
    public async Task TopicRecordNameStrategy_Key_ReturnsTopicDashRecordType()
    {
        var strategy = new TopicRecordNameStrategy();
        string result = strategy.GetSubjectName("my-topic", "com.example.MyRecord", isKey: true);
        await Assert.That(result).IsEqualTo("my-topic-com.example.MyRecord");
    }

    [Test]
    public async Task TopicRecordNameStrategy_ThrowsWhenRecordTypeIsNull()
    {
        var strategy = new TopicRecordNameStrategy();
        await Assert.That(() => strategy.GetSubjectName("my-topic", null, isKey: false))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("TopicRecordNameStrategy requires a record type name");
    }

    [Test]
    public async Task TopicRecordNameStrategy_ThrowsWhenRecordTypeIsEmpty()
    {
        var strategy = new TopicRecordNameStrategy();
        await Assert.That(() => strategy.GetSubjectName("my-topic", "", isKey: false))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("TopicRecordNameStrategy requires a record type name");
    }

    // --- SubjectNameStrategies Static Accessor Tests ---

    [Test]
    public async Task SubjectNameStrategies_Topic_IsTopicNameStrategy()
    {
        ISubjectNameStrategy strategy = SubjectNameStrategies.Topic;
        await Assert.That(strategy).IsTypeOf<TopicNameStrategy>();
    }

    [Test]
    public async Task SubjectNameStrategies_Record_IsRecordNameStrategy()
    {
        ISubjectNameStrategy strategy = SubjectNameStrategies.Record;
        await Assert.That(strategy).IsTypeOf<RecordNameStrategy>();
    }

    [Test]
    public async Task SubjectNameStrategies_TopicRecord_IsTopicRecordNameStrategy()
    {
        ISubjectNameStrategy strategy = SubjectNameStrategies.TopicRecord;
        await Assert.That(strategy).IsTypeOf<TopicRecordNameStrategy>();
    }

    // --- Custom ISubjectNameStrategy Tests ---

    [Test]
    public async Task CustomStrategy_IsUsedBySchemaRegistrySerializer()
    {
        var customStrategy = new PrefixedSubjectNameStrategy("staging");
        string result = customStrategy.GetSubjectName("orders", "com.example.Order", isKey: false);
        await Assert.That(result).IsEqualTo("staging.orders-value");
    }

    [Test]
    public async Task CustomStrategy_HandlesIsKeyCorrectly()
    {
        var customStrategy = new PrefixedSubjectNameStrategy("prod");
        string keyResult = customStrategy.GetSubjectName("events", "com.example.Event", isKey: true);
        string valueResult = customStrategy.GetSubjectName("events", "com.example.Event", isKey: false);
        await Assert.That(keyResult).IsEqualTo("prod.events-key");
        await Assert.That(valueResult).IsEqualTo("prod.events-value");
    }

    // --- Config Default Tests ---

    [Test]
    public async Task AvroSerializerConfig_SubjectNameStrategy_DefaultsToTopicName()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.SubjectNameStrategy).IsEqualTo(SubjectNameStrategy.TopicName);
    }

    [Test]
    public async Task AvroSerializerConfig_CustomSubjectNameStrategy_DefaultsToNull()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.CustomSubjectNameStrategy).IsNull();
    }

    [Test]
    public async Task AvroSerializerConfig_AutoRegisterSchemas_DefaultsToTrue()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.AutoRegisterSchemas).IsTrue();
    }

    [Test]
    public async Task AvroSerializerConfig_MaxCachedSchemas_DefaultsToOneThousand()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.MaxCachedSchemas).IsEqualTo(1000);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task AvroSerializer_MaxCachedSchemasMustBePositive(int maxCachedSchemas)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = maxCachedSchemas };
        Func<AvroSchemaRegistrySerializer<GenericRecord>> create = () => new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        await Assert.That(create).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AvroSerializerConfig_UseLatestVersion_DefaultsToFalse()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.UseLatestVersion).IsFalse();
    }

    [Test]
    public async Task AvroSerializerConfig_UseLegacySubjectNames_DefaultsToFalse()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.UseLegacySubjectNames).IsFalse();
    }

    [Test]
    public async Task ProtobufSerializerConfig_SubjectNameStrategy_DefaultsToTopicName()
    {
        var config = new ProtobufSerializerConfig();
        await Assert.That(config.SubjectNameStrategy).IsEqualTo(SubjectNameStrategy.TopicName);
    }

    [Test]
    public async Task ProtobufSerializerConfig_CustomSubjectNameStrategy_DefaultsToNull()
    {
        var config = new ProtobufSerializerConfig();
        await Assert.That(config.CustomSubjectNameStrategy).IsNull();
    }

    [Test]
    public async Task ProtobufSerializerConfig_AutoRegisterSchemas_DefaultsToTrue()
    {
        var config = new ProtobufSerializerConfig();
        await Assert.That(config.AutoRegisterSchemas).IsTrue();
    }

    [Test]
    public async Task ProtobufSerializerConfig_UseLatestVersion_DefaultsToFalse()
    {
        var config = new ProtobufSerializerConfig();
        await Assert.That(config.UseLatestVersion).IsFalse();
    }

    [Test]
    public async Task ProtobufSerializerConfig_UseLegacySubjectNames_DefaultsToFalse()
    {
        var config = new ProtobufSerializerConfig();
        await Assert.That(config.UseLegacySubjectNames).IsFalse();
    }

    [Test]
    public async Task SchemaRegistryConfigs_RetainConfiguredAsyncStrategy()
    {
        var strategy = new FixedAsyncSubjectNameStrategy();
        var genericDeserializer = new SchemaRegistryDeserializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };
        var avroSerializer = new AvroSerializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };
        var avroDeserializer = new AvroDeserializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };
        var protobufSerializer = new ProtobufSerializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };
        var protobufDeserializer = new ProtobufDeserializerConfig
        {
            AsyncSubjectNameStrategy = strategy
        };

        await Assert.That(genericDeserializer.AsyncSubjectNameStrategy).IsSameReferenceAs(strategy);
        await Assert.That(avroSerializer.AsyncSubjectNameStrategy).IsSameReferenceAs(strategy);
        await Assert.That(avroDeserializer.AsyncSubjectNameStrategy).IsSameReferenceAs(strategy);
        await Assert.That(protobufSerializer.AsyncSubjectNameStrategy).IsSameReferenceAs(strategy);
        await Assert.That(protobufDeserializer.AsyncSubjectNameStrategy).IsSameReferenceAs(strategy);
    }

    // --- Integration with AvroSchemaRegistrySerializer ---

    private const string SimpleRecordSchema = """
        {
            "type": "record",
            "name": "SimpleRecord",
            "namespace": "test",
            "fields": [
                { "name": "id", "type": "int" },
                { "name": "name", "type": "string" }
            ]
        }
        """;

    private const string AlternateRecordSchema = """
        {
            "type": "record",
            "name": "AlternateRecord",
            "namespace": "test",
            "fields": [
                { "name": "id", "type": "int" }
            ]
        }
        """;

    private const string RecursiveRecordSchema = """
        {
            "type": "record",
            "name": "Node",
            "namespace": "test",
            "fields": [
                { "name": "value", "type": "int" },
                { "name": "next", "type": ["null", "test.Node"], "default": null }
            ]
        }
        """;

    private static SerializationContext CreateContext(string topic = "test-topic", bool isKey = false)
    {
        return new()
        {
            Topic = topic,
            Component = isKey ? SerializationComponent.Key : SerializationComponent.Value
        };
    }

    [Test]
    public async Task AvroSerializer_RecordNameStrategy_RegistersUnderRecordName()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.RecordName
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic");

        // Act
        serializer.Serialize(record, ref buffer, context);

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("test.SimpleRecord");
    }

    [Test]
    public async Task AvroSerializer_TopicRecordNameStrategy_RegistersUnderTopicRecordName()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.TopicRecordName
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic");

        // Act
        serializer.Serialize(record, ref buffer, context);

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("my-topic-test.SimpleRecord");
    }

    [Test]
    public async Task AvroSerializer_LegacyRecordNameStrategy_RetainsSuffix()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.RecordName,
            UseLegacySubjectNames = true
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, CreateContext("my-topic"));

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("test.SimpleRecord-value");
    }

    [Test]
    [Arguments(SubjectNameStrategy.TopicName)]
    [Arguments(SubjectNameStrategy.RecordName)]
    [Arguments(SubjectNameStrategy.TopicRecordName)]
    public async Task AvroSerializer_RuntimeSchemasOnSameTopic_UseDistinctSchemaIds(
        SubjectNameStrategy subjectNameStrategy)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { SubjectNameStrategy = subjectNameStrategy };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var firstSchema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var firstRecord = new GenericRecord(firstSchema);
        firstRecord.Add("id", 1);
        firstRecord.Add("name", "first");

        var secondSchema = (Avro.RecordSchema)AvroSchema.Parse(AlternateRecordSchema);
        var secondRecord = new GenericRecord(secondSchema);
        secondRecord.Add("id", 2);

        var firstBuffer = new ArrayBufferWriter<byte>();
        var secondBuffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("shared-topic");
        serializer.Serialize(firstRecord, ref firstBuffer, context);
        serializer.Serialize(secondRecord, ref secondBuffer, context);

        int firstId = BinaryPrimitives.ReadInt32BigEndian(firstBuffer.WrittenSpan.Slice(1, 4));
        int secondId = BinaryPrimitives.ReadInt32BigEndian(secondBuffer.WrittenSpan.Slice(1, 4));
        await Assert.That(secondId).IsNotEqualTo(firstId);
    }

    [Test]
    public async Task AvroSerializer_ConcurrentRuntimeSchemas_KeepSchemaAndCachePaired()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.RecordName };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var firstSchema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var firstRecord = new GenericRecord(firstSchema);
        firstRecord.Add("id", 1);
        firstRecord.Add("name", "first");

        var secondSchema = (Avro.RecordSchema)AvroSchema.Parse(AlternateRecordSchema);
        var secondRecord = new GenericRecord(secondSchema);
        secondRecord.Add("id", 2);

        SerializationContext context = CreateContext("shared-topic");
        int firstId = await serializer.WarmupAsync(context.Topic, firstRecord);
        int secondId = await serializer.WarmupAsync(context.Topic, secondRecord);
        await Assert.That(secondId).IsNotEqualTo(firstId);
        int mismatches = 0;
        using var start = new Barrier(2);

        Task RunAsync(GenericRecord record, int expectedId)
        {
            return Task.Factory.StartNew(() =>
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    start.SignalAndWait();
                    for (int i = 0; i < 10_000; i++)
                    {
                        buffer.ResetWrittenCount();
                        serializer.Serialize(record, ref buffer, context);
                        int actualId = BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4));
                        if (actualId != expectedId)
                        {
                            Interlocked.Increment(ref mismatches);
                        }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        await Task.WhenAll(
            RunAsync(firstRecord, firstId),
            RunAsync(secondRecord, secondId));

        await Assert.That(mismatches).IsEqualTo(0);
    }

    [Test]
    public async Task AvroSerializer_EquivalentRuntimeSchemaInstances_ReuseSubjectCache()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        SerializationContext context = CreateContext("shared-topic");
        GenericRecord stableRecord = CreateEquivalentRecord(0);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(stableRecord, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(CreateEquivalentRecord(1), ref buffer, context);

        // Warm both lookup shapes (same instance and equivalent instance) before measuring.
        buffer.ResetWrittenCount();
        serializer.Serialize(stableRecord, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(CreateEquivalentRecord(2), ref buffer, context);

        // GC.GetAllocatedBytesForCurrentThread also counts one-off runtime allocations that
        // happen to land on this thread inside a window (CI saw a single 1,600 B charge in one
        // 98-call window and 0 B in the next). A per-call allocation shows up in every round,
        // so keep the smallest count of several rounds instead of trusting a single window.
        // Each round builds new schema instances before its windows, so every measured call
        // is the first time the serializer sees that instance and a per-instance allocation
        // still shows up in every round.
        var prepareRecords = new GenericRecord[EquivalentCallsPerRound];
        var equivalentRecords = new GenericRecord[EquivalentCallsPerRound];
        long minPrepareAllocated = long.MaxValue;
        long minStableAllocated = long.MaxValue;
        long minEquivalentAllocated = long.MaxValue;
        for (int round = 0; round < AllocationMeasurementRounds; round++)
        {
            for (int i = 0; i < EquivalentCallsPerRound; i++)
            {
                prepareRecords[i] = CreateEquivalentRecord(i);
                equivalentRecords[i] = CreateEquivalentRecord(i);
            }

            long prepareBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < prepareRecords.Length; i++)
            {
                serializer.PrepareAsync(prepareRecords[i], context).GetAwaiter().GetResult();
            }

            minPrepareAllocated = Math.Min(
                minPrepareAllocated,
                GC.GetAllocatedBytesForCurrentThread() - prepareBefore);

            long stableBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < EquivalentCallsPerRound; i++)
            {
                buffer.ResetWrittenCount();
                serializer.Serialize(stableRecord, ref buffer, context);
            }

            minStableAllocated = Math.Min(
                minStableAllocated,
                GC.GetAllocatedBytesForCurrentThread() - stableBefore);

            long equivalentBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < equivalentRecords.Length; i++)
            {
                buffer.ResetWrittenCount();
                serializer.Serialize(equivalentRecords[i], ref buffer, context);
            }

            minEquivalentAllocated = Math.Min(
                minEquivalentAllocated,
                GC.GetAllocatedBytesForCurrentThread() - equivalentBefore);
        }

        await Assert.That(serializer.CachedDynamicSubjectSchemaCount).IsEqualTo(1);
        await Assert.That(serializer.CachedGenericWriterCount).IsEqualTo(1);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
        await Assert.That(minPrepareAllocated).IsEqualTo(0);
        await Assert.That(minStableAllocated).IsEqualTo(0);
        await Assert.That(minEquivalentAllocated).IsEqualTo(0);

        static GenericRecord CreateEquivalentRecord(int id)
        {
            var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
            var record = new GenericRecord(schema);
            record.Add("id", id);
            record.Add("name", "equivalent");
            return record;
        }
    }

    private const int AllocationMeasurementRounds = 5;
    private const int EquivalentCallsPerRound = 98;

    [Test]
    public async Task AvroSerializer_EquivalentRecursiveSchemas_ReuseSubjectCache()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        SerializationContext context = CreateContext("recursive-topic");
        var buffer = new ArrayBufferWriter<byte>();

        for (int i = 0; i < 2; i++)
        {
            var schema = (Avro.RecordSchema)AvroSchema.Parse(RecursiveRecordSchema);
            var record = new GenericRecord(schema);
            record.Add("value", i);
            record.Add("next", null);
            buffer.ResetWrittenCount();
            serializer.Serialize(record, ref buffer, context);
        }

        await Assert.That(serializer.CachedDynamicSubjectSchemaCount).IsEqualTo(1);
        await Assert.That(serializer.CachedGenericWriterCount).IsEqualTo(1);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task AvroSerializer_RuntimeSchemaCaches_StayWithinConfiguredBound_WithoutShrinkingResolutionCache()
    {
        const int maxCachedSchemas = 4;
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = maxCachedSchemas };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("bounded-topic");
        var buffer = new ArrayBufferWriter<byte>();
        GenericRecord? firstRecord = null;
        GenericRecord? overflowRecord = null;
        int firstSchemaId = 0;
        int overflowSchemaId = 0;

        for (int i = 0; i < 10; i++)
        {
            var schema = (Avro.RecordSchema)AvroSchema.Parse(
                $$"""
                {
                  "type": "record",
                  "name": "BoundedRecord{{i}}",
                  "namespace": "test",
                  "fields": [{ "name": "id", "type": "int" }]
                }
                """);
            var record = new GenericRecord(schema);
            record.Add("id", i);
            firstRecord ??= record;

            buffer.ResetWrittenCount();
            serializer.Serialize(record, ref buffer, context);
            int schemaId = BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4));
            if (i == 0)
            {
                firstSchemaId = schemaId;
            }

            if (i == 9)
            {
                overflowRecord = record;
                overflowSchemaId = schemaId;
            }
        }

        await Assert.That(serializer.CachedDynamicSubjectSchemaCount).IsLessThanOrEqualTo(maxCachedSchemas);
        await Assert.That(serializer.CachedOverflowLogicalSchemaCount).IsLessThanOrEqualTo(maxCachedSchemas);
        await Assert.That(serializer.CachedGenericWriterCount).IsLessThanOrEqualTo(maxCachedSchemas);
        await Assert.That(serializer.CachedSchemaIdCount).IsEqualTo(10);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(10);

        buffer.ResetWrittenCount();
        serializer.Serialize(firstRecord!, ref buffer, context);

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4)))
            .IsEqualTo(firstSchemaId);

        buffer.ResetWrittenCount();
        serializer.Serialize(overflowRecord!, ref buffer, context);

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4)))
            .IsEqualTo(overflowSchemaId);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(10);
    }

    [Test]
    public async Task AvroSerializer_EquivalentOverflowSchemas_ReuseSubjectCache()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("equivalent-overflow-topic");
        var buffer = new ArrayBufferWriter<byte>();
        var retainedSchema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var retainedRecord = new GenericRecord(retainedSchema);
        retainedRecord.Add("id", 1);
        retainedRecord.Add("name", "retained");
        serializer.Serialize(retainedRecord, ref buffer, context);

        for (int i = 0; i < 3; i++)
        {
            var schema = (Avro.RecordSchema)AvroSchema.Parse(
                """
                {
                  "type": "record",
                  "name": "EquivalentOverflowRecord",
                  "namespace": "test",
                  "fields": [{ "name": "id", "type": "int" }]
                }
                """);
            var record = new GenericRecord(schema);
            record.Add("id", i);
            buffer.ResetWrittenCount();
            serializer.Serialize(record, ref buffer, context);
        }

        await Assert.That(serializer.CachedDynamicSubjectSchemaCount).IsEqualTo(1);
        await Assert.That(serializer.CachedGenericWriterCount).IsEqualTo(1);
        await Assert.That(serializer.CachedSchemaIdCount).IsEqualTo(2);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task AvroSerializer_LogicallyMatchedOverflowInstance_ReusesWeakIdentityCacheAfterEviction()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("matched-overflow-topic");
        var buffer = new ArrayBufferWriter<byte>();
        GenericRecord retained = RuntimeGenericRecord.Create("RetainedMatchedOverflowRecord", 0);
        GenericRecord original = RuntimeGenericRecord.Create("MatchedOverflowRecord", 1);
        GenericRecord matched = RuntimeGenericRecord.Create("MatchedOverflowRecord", 2);

        serializer.Serialize(retained, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(original, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(matched, ref buffer, context);

        for (int i = 0; i < 3; i++)
        {
            buffer.ResetWrittenCount();
            serializer.Serialize(RuntimeGenericRecord.Create($"MatchedOverflowEviction{i}", i), ref buffer, context);
        }

        buffer.ResetWrittenCount();
        serializer.Serialize(matched, ref buffer, context);

        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(5);
    }

    [Test]
    public async Task AvroSerializer_IntermediateOverflowIdentity_ReusesWriterAfterEviction()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("intermediate-overflow-topic");
        var buffer = new ArrayBufferWriter<byte>();
        GenericRecord retained = RuntimeGenericRecord.Create("RetainedIntermediateOverflowRecord", 0);
        GenericRecord first = RuntimeGenericRecord.Create("IntermediateOverflowRecord", 1);
        GenericRecord intermediate = RuntimeGenericRecord.Create("IntermediateOverflowRecord", 2);
        GenericRecord last = RuntimeGenericRecord.Create("IntermediateOverflowRecord", 3);

        serializer.Serialize(retained, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(first, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(intermediate, ref buffer, context);
        buffer.ResetWrittenCount();
        serializer.Serialize(last, ref buffer, context);

        for (int i = 0; i < 3; i++)
        {
            buffer.ResetWrittenCount();
            serializer.Serialize(RuntimeGenericRecord.Create($"IntermediateOverflowEviction{i}", i), ref buffer, context);
        }

        buffer.ResetWrittenCount();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        serializer.Serialize(intermediate, ref buffer, context);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(5);
    }

    [Test]
    public async Task AvroSerializer_ThreeRotatingOverflowSchemas_ReuseSubjectCaches()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("alternating-equivalent-overflow-topic");
        var buffer = new ArrayBufferWriter<byte>();
        GenericRecord retainedRecord = RuntimeGenericRecord.Create("RetainedOverflowRecord", 0);
        serializer.Serialize(retainedRecord, ref buffer, context);

        for (int i = 0; i < 100; i++)
        {
            string recordName = (i % 3) switch
            {
                0 => "RotatingOverflowA",
                1 => "RotatingOverflowB",
                _ => "RotatingOverflowC"
            };
            GenericRecord record = RuntimeGenericRecord.Create(recordName, i);
            buffer.ResetWrittenCount();
            serializer.Serialize(record, ref buffer, context);
        }

        await Assert.That(serializer.CachedDynamicSubjectSchemaCount).IsEqualTo(1);
        await Assert.That(serializer.CachedOverflowLogicalSchemaCount).IsEqualTo(3);
        await Assert.That(serializer.CachedGenericWriterCount).IsEqualTo(1);
        await Assert.That(serializer.CachedSchemaIdCount).IsEqualTo(4);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(4);
    }

    [Test]
    public async Task AvroSerializer_CoalescesConcurrentOverflowSchemaIdResolution()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        GenericRecord retained = RuntimeGenericRecord.Create("RetainedSchemaIdRecord", 0);
        GenericRecord overflow = RuntimeGenericRecord.Create("OverflowSchemaIdRecord", 1);
        await serializer.WarmupAsync("overflow-single-flight", retained);

        schemaRegistry.BlockNextGetOrRegisterSchema();
        Task<int> first = serializer.WarmupAsync("overflow-single-flight", overflow);
        await schemaRegistry.WaitForBlockedGetOrRegisterSchemaAsync();
        Task<int> second = serializer.WarmupAsync("overflow-single-flight", overflow);

        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(2);
        schemaRegistry.ReleaseBlockedGetOrRegisterSchema();
        int[] schemaIds = await Task.WhenAll(first, second);

        await Assert.That(schemaIds[0]).IsEqualTo(schemaIds[1]);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task AvroSerializer_RuntimeSchemaCache_DoesNotRetainRecords()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        WeakReference<GenericRecord> recordReference = SerializeTransientRecord(serializer, CreateContext("retention-topic"));

        for (int i = 0; i < 3; i++)
        {
            ForceFullCollection();
        }

        await Assert.That(recordReference.TryGetTarget(out _)).IsFalse();
    }

    [Test]
    public async Task AvroSerializer_WeakOverflowCache_DoesNotRetainSchema()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig { MaxCachedSchemas = 1 };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        SerializationContext context = CreateContext("weak-overflow-topic");
        var retainedSchema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var retainedRecord = new GenericRecord(retainedSchema);
        retainedRecord.Add("id", 1);
        retainedRecord.Add("name", "retained");
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(retainedRecord, ref buffer, context);
        (WeakReference<GenericRecord> Record, WeakReference<AvroSchema> Schema) overflowReferences = SerializeTransientOverflowRecord(serializer, context);

        buffer.ResetWrittenCount();
        serializer.Serialize(retainedRecord, ref buffer, context);
        for (int i = 0; i < 3; i++)
        {
            buffer.ResetWrittenCount();
            serializer.Serialize(RuntimeGenericRecord.Create($"OverflowEvictionRecord{i}", i), ref buffer, context);
        }

        for (int i = 0; i < 3; i++)
        {
            ForceFullCollection();
        }

        await Assert.That(overflowReferences.Record.TryGetTarget(out _)).IsFalse();
        await Assert.That(overflowReferences.Schema.TryGetTarget(out _)).IsFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<GenericRecord> SerializeTransientRecord(
        AvroSchemaRegistrySerializer<GenericRecord> serializer,
        SerializationContext context)
    {
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "transient");
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, context);
        return new WeakReference<GenericRecord>(record);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<GenericRecord> Record, WeakReference<AvroSchema> Schema)
        SerializeTransientOverflowRecord(
            AvroSchemaRegistrySerializer<GenericRecord> serializer,
            SerializationContext context)
    {
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            """
            {
              "type": "record",
              "name": "TransientOverflowRecord",
              "namespace": "test",
              "fields": [{ "name": "id", "type": "int" }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("id", 2);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, context);
        return (new WeakReference<GenericRecord>(record), new WeakReference<AvroSchema>(schema));
    }

    private static void ForceFullCollection()
    {
        // lgtm[cs/call-to-gc] Weak-reference tests require deterministic full collection.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        // lgtm[cs/call-to-gc] Collect objects finalized by the first pass.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
    }

    [Test]
    public async Task JsonSerializer_RecordNameStrategy_UsesSchemaTitle()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            schemaRegistry,
            """{ "title": "com.example.JsonRecord", "type": "string" }""",
            subjectNameStrategy: SubjectNameStrategy.RecordName);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize("value", ref buffer, CreateContext("my-topic"));

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("com.example.JsonRecord");
    }

    [Test]
    public async Task JsonSerializer_LegacyTopicRecordNameStrategy_RetainsSuffix()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            schemaRegistry,
            """{ "title": "com.example.JsonRecord", "type": "string" }""",
            subjectNameStrategy: SubjectNameStrategy.TopicRecordName,
            useLegacySubjectNames: true);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize("value", ref buffer, CreateContext("my-topic", isKey: true));

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("my-topic-com.example.JsonRecord-key");
    }

    [Test]
    public async Task GenericSerializer_RecordNameStrategy_UsesRuntimeSchemaName()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var requestedSubjects = new List<string>();
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        await using var serializer = new SchemaRegistrySerializer<string>(
            schemaRegistry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    span[i] = (byte)value[i];
                }

                writer.Advance(value.Length);
            },
            subject =>
            {
                requestedSubjects.Add(subject);
                return schema;
            },
            SubjectNameStrategy.RecordName);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize("value", ref buffer, CreateContext("my-topic"));

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("test.SimpleRecord");
        await Assert.That(requestedSubjects).Count().IsEqualTo(2);
        await Assert.That(requestedSubjects).IsEquivalentTo(["System.String", "test.SimpleRecord"]);
    }

    [Test]
    public async Task GenericSerializer_SubjectIndependentSchemaFactory_ResolvesSchemaOnce()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        int calls = 0;
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        await using var serializer = new SchemaRegistrySerializer<string>(
            schemaRegistry,
            static (_, writer) => writer.Advance(0),
            () =>
            {
                calls++;
                return schema;
            },
            SubjectNameStrategy.RecordName);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize("value", ref buffer, CreateContext("my-topic"));

        await Assert.That(calls).IsEqualTo(1);
        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("test.SimpleRecord");
    }

    [Test]
    public async Task GenericSerializer_LegacyRecordNameStrategy_RetainsSuffix()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        await using var serializer = new SchemaRegistrySerializer<string>(
            schemaRegistry,
            static (value, writer) =>
            {
                writer.GetSpan(1)[0] = (byte)value[0];
                writer.Advance(1);
            },
            _ => schema,
            useLegacySubjectNames: true,
            subjectNameStrategy: SubjectNameStrategy.RecordName);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize("value", ref buffer, CreateContext("my-topic", isKey: true));

        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("test.SimpleRecord-key");
    }

    [Test]
    public async Task UnknownEnumStrategy_PreservesTopicNameFallback()
    {
        string subject = SubjectNameResolver.GetSubjectName(
            (SubjectNameStrategy)int.MaxValue,
            "my-topic",
            "com.example.Record",
            isKey: false,
            useLegacySubjectNames: false);

        await Assert.That(subject).IsEqualTo("my-topic-value");
    }

    [Test]
    public async Task JsonBooleanSchema_RecordNameFallsBackToClrType()
    {
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "true"
        };

        string recordName = SubjectNameResolver.GetRecordName(schema, "com.example.Record");

        await Assert.That(recordName).IsEqualTo("com.example.Record");
    }

    [Test]
    public async Task AvroSerializer_CustomStrategy_RegistersUnderCustomSubjectName()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig
        {
            CustomSubjectNameStrategy = new PrefixedSubjectNameStrategy("staging")
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic");

        // Act
        serializer.Serialize(record, ref buffer, context);

        // Assert - custom strategy adds "staging." prefix
        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("staging.my-topic-value");
    }

    [Test]
    public async Task AvroSerializer_CustomStrategy_TakesPrecedenceOverEnum()
    {
        // Arrange - set both enum and custom strategy
        using var schemaRegistry = new MockSchemaRegistryClient();
        var config = new AvroSerializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.RecordName,
            CustomSubjectNameStrategy = new PrefixedSubjectNameStrategy("override")
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic");

        // Act
        serializer.Serialize(record, ref buffer, context);

        // Assert - custom strategy should win over enum
        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("override.my-topic-value");
    }

    // --- Test helper: custom strategy implementation ---

    /// <summary>
    /// A test custom subject name strategy that adds an environment prefix.
    /// </summary>
    private sealed class PrefixedSubjectNameStrategy : ISubjectNameStrategy
    {
        private readonly string _prefix;

        public PrefixedSubjectNameStrategy(string prefix)
        {
            _prefix = prefix;
        }

        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            string suffix = isKey ? "key" : "value";
            return $"{_prefix}.{topic}-{suffix}";
        }
    }

    private sealed class FixedAsyncSubjectNameStrategy : IAsyncSubjectNameStrategy
    {
        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            return new("configured-subject");
        }
    }

    private static class RuntimeGenericRecord
    {
        internal static GenericRecord Create(string recordName, int id)
        {
            var schema = (Avro.RecordSchema)AvroSchema.Parse(
                $$"""
                {
                  "type": "record",
                  "name": "{{recordName}}",
                  "namespace": "test",
                  "fields": [{ "name": "id", "type": "int" }]
                }
                """);
            var record = new GenericRecord(schema);
            record.Add("id", id);
            return record;
        }
    }
}
