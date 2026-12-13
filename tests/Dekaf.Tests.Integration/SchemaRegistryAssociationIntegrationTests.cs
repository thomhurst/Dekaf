using System.Buffers.Binary;
using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Integration.Protos;
using Google.Protobuf;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Integration;

[Timeout(120_000)]
[ClassDataSource<KafkaWithAssociationSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
[Category("Serialization")]
public sealed class SchemaRegistryAssociationIntegrationTests(KafkaWithAssociationSchemaRegistryContainer testInfra)
{
    private const string AvroRecordSchema = """
        {
            "type": "record",
            "name": "AssociatedOrder",
            "namespace": "dekaf.associations",
            "fields": [{ "name": "id", "type": "int" }]
        }
        """;

    private const string JsonRecordSchema =
        "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"integer\"}}}";

    [Test]
    public async Task Association_CreateListDelete_RoundTripsAgainstSchemaRegistry(CancellationToken cancellationToken)
    {
        string suffix = Guid.NewGuid().ToString("N");
        string resourceName = $"orders-{suffix}";
        string resourceNamespace = $"cluster-{suffix}";
        string resourceId = $"{resourceNamespace}:{resourceName}";
        string subject = $"{resourceName}-value";
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        int schemaId = await client.RegisterSchemaAsync(subject, new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{\"type\":\"object\"}"
        }, cancellationToken);
        var request = new AssociationCreateOrUpdateRequest
        {
            ResourceName = resourceName,
            ResourceNamespace = resourceNamespace,
            ResourceId = resourceId,
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = subject,
                    AssociationType = "value",
                    Lifecycle = "WEAK",
                    Frozen = false
                }
            ]
        };

        AssociationResponse created = await client.CreateAssociationAsync(request, cancellationToken);
        try
        {
            IReadOnlyList<Association> found = await client.GetAssociationsByResourceNameAsync(
                resourceName,
                resourceNamespace: "-",
                resourceType: "topic",
                associationTypes: ["value"],
                lifecycle: "WEAK",
                cancellationToken: cancellationToken);

            await Assert.That(created.ResourceId).IsEqualTo(resourceId);
            await Assert.That(created.Associations).Count().IsEqualTo(1);
            await Assert.That(found).Count().IsEqualTo(1);
            await Assert.That(found[0].Subject).IsEqualTo(subject);

            await using var serializer = new SchemaRegistrySerializer<int>(
                client,
                static (_, _) =>
                {
                },
                static () => new Schema
                {
                    SchemaType = SchemaType.Json,
                    SchemaString = "{\"type\":\"object\"}"
                },
                SubjectNameStrategy.AssociatedName);
            ResolvedSchemaContext resolved = await serializer.PrepareAsync(resourceName, 42, cancellationToken: cancellationToken);
            await Assert.That(resolved.Subject).IsEqualTo(subject);

            var ruleExecutor = new CapturingRuleExecutor();
            await using var deserializer = SchemaRegistryDeserializer.Create<int>(
                client,
                static (_, _) => 42,
                new SchemaRegistryDeserializerConfig
                {
                    SubjectNameStrategy = SubjectNameStrategy.AssociatedName
                },
                ruleExecutor: ruleExecutor);
            var preparer = (IAsyncDeserializerPreparer<int>)deserializer;
            var context = new SerializationContext
            {
                Topic = resourceName,
                Component = SerializationComponent.Value
            };
            byte[] data = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(1), schemaId);

            await Assert.That(preparer.TryDeserialize(data, context, out _)).IsFalse();
            await preparer.PrepareAsync(data, context, cancellationToken);
            await Assert.That(preparer.TryDeserialize(data, context, out int value)).IsTrue();
            await Assert.That(value).IsEqualTo(42);
            await Assert.That(ruleExecutor.Subject).IsEqualTo(subject);
        }
        finally
        {
            await client.DeleteAssociationsAsync(
                resourceId,
                resourceType: "topic",
                associationTypes: ["value"],
                cancellationToken: CancellationToken.None);
        }

        IReadOnlyList<Association> remaining = await client.GetAssociationsByResourceNameAsync(resourceName, resourceNamespace, cancellationToken: cancellationToken);

        await Assert.That(remaining).IsEmpty();
    }

    [Test]
    public async Task AssociatedName_AllFormatSerializers_PrepareAgainstSchemaRegistry(CancellationToken cancellationToken)
    {
        string suffix = Guid.NewGuid().ToString("N");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        string avroTopic = $"associated-avro-{suffix}";
        string jsonTopic = $"associated-json-{suffix}";
        string protobufTopic = $"associated-protobuf-{suffix}";
        string avroSubject = $"{avroTopic}-governed";
        string jsonSubject = $"{jsonTopic}-governed";
        string protobufSubject = $"{protobufTopic}-governed";
        var associatedTopics = new List<string>(3);
        try
        {
            await RegisterAssociatedSchemaAsync(
                client,
                avroTopic,
                avroSubject,
                new Schema { SchemaType = SchemaType.Avro, SchemaString = AvroRecordSchema },
                associatedTopics,
                cancellationToken);
            await RegisterAssociatedSchemaAsync(
                client,
                jsonTopic,
                jsonSubject,
                new Schema
                {
                    SchemaType = SchemaType.Json,
                    SchemaString = JsonRecordSchema
                },
                associatedTopics,
                cancellationToken);
            await RegisterAssociatedSchemaAsync(
                client,
                protobufTopic,
                protobufSubject,
                new Schema
                {
                    SchemaType = SchemaType.Protobuf,
                    SchemaString = TestPerson.Descriptor.File.ToProto().ToByteString().ToBase64()
                },
                associatedTopics,
                cancellationToken);

            var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(AvroRecordSchema);
            var avroValue = new GenericRecord(avroSchema);
            avroValue.Add("id", 42);
            await using var avro = new AvroSchemaRegistrySerializer<GenericRecord>(
                client,
                new AvroSerializerConfig
                {
                    SubjectNameStrategy = SubjectNameStrategy.AssociatedName,
                    AutoRegisterSchemas = false,
                    UseLatestVersion = true
                });
            await using var json = new JsonSchemaRegistrySerializer<AssociatedJsonRecord>(
                client,
                JsonRecordSchema,
                JsonSchemaRegistryIntegrationJsonContext.Default.AssociatedJsonRecord,
                subjectNameStrategy: SubjectNameStrategy.AssociatedName,
                autoRegisterSchemas: false);
            await using var protobuf = new ProtobufSchemaRegistrySerializer<TestPerson>(
                client,
                new ProtobufSerializerConfig
                {
                    SubjectNameStrategy = SubjectNameStrategy.AssociatedName,
                    AutoRegisterSchemas = false,
                    UseLatestVersion = true
                });

            ResolvedSchemaContext avroPrepared = await avro.PrepareAsync(avroTopic, avroValue, cancellationToken: cancellationToken);
            ResolvedSchemaContext jsonPrepared = await json.PrepareAsync(jsonTopic, new AssociatedJsonRecord { Id = 42 }, cancellationToken: cancellationToken);
            ResolvedSchemaContext protobufPrepared = await protobuf.PrepareAsync(
                protobufTopic,
                new TestPerson { Id = 42, Name = "Associated" },
                cancellationToken: cancellationToken);

            await Assert.That(avroPrepared.Subject).IsEqualTo(avroSubject);
            await Assert.That(jsonPrepared.Subject).IsEqualTo(jsonSubject);
            await Assert.That(protobufPrepared.Subject).IsEqualTo(protobufSubject);
        }
        finally
        {
            var cleanup = new Task[associatedTopics.Count];
            for (int i = 0; i < associatedTopics.Count; i++)
            {
                cleanup[i] = DeleteAssociationAsync(client, associatedTopics[i], CancellationToken.None);
            }

            await Task.WhenAll(cleanup);
        }
    }

    [Test]
    public async Task AssociationCleanup_MissingAssociation_Completes(CancellationToken cancellationToken)
    {
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig { Url = testInfra.RegistryUrl });
        await DeleteAssociationAsync(client, $"uncreated-{Guid.NewGuid():N}", cancellationToken);
    }

    private async Task RegisterAssociatedSchemaAsync(
        ISchemaRegistryClient client,
        string topic,
        string subject,
        Schema schema,
        List<string> associatedTopics,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"Registering {schema.SchemaType} subject '{subject}' at {testInfra.RegistryUrl}");
        try
        {
            _ = await client.RegisterSchemaAsync(subject, schema, cancellationToken);
        }
        catch (SchemaRegistryException exception)
        {
            Console.WriteLine($"Registration failed: format={schema.SchemaType}, subject={subject}, " +
                $"registry={testInfra.RegistryUrl}, errorCode={exception.ErrorCode}, message={exception.Message}");
            Console.WriteLine(await testInfra.DescribeSchemaRegistryContainerAsync());
            throw;
        }

        // The server may commit even if cancellation or a lost response makes creation throw.
        associatedTopics.Add(topic);
        _ = await client.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = topic,
            ResourceNamespace = AssociatedNameStrategy.NamespaceWildcard,
            ResourceId = topic,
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
        }, cancellationToken);
    }

    private static async Task DeleteAssociationAsync(
        ISchemaRegistryClient client, string topic, CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteAssociationsAsync(topic, "topic", ["value"], cancellationToken: cancellationToken);
        }
        catch (SchemaRegistryException exception) when (exception.ErrorCode is 404 or >= 40400 and < 40500)
        {
            // An interrupted create may not have reached the server.
        }
    }

    private sealed class CapturingRuleExecutor : ISchemaRegistryRuleExecutor
    {
        internal string? Subject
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
}

internal sealed class AssociatedJsonRecord
{
    public int Id
    {
        get; init;
    }
}
