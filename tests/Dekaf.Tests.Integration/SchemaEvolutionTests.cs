using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for schema evolution and compatibility checking via Schema Registry.
/// </summary>
[Category("Serialization")]
[Timeout(120_000)]
[ClassDataSource<KafkaWithSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
public sealed class SchemaEvolutionTests(KafkaWithSchemaRegistryContainer testInfra)
{
    [Test]
    public async Task ExistingSubject_MissingVersion_ThrowsRegistryError(CancellationToken cancellationToken)
    {
        string subject = $"compat-missing-version-{Guid.NewGuid():N}-value";
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        var schema = new Schema { SchemaType = SchemaType.Avro, SchemaString = "\"string\"" };
        await registryClient.RegisterSchemaAsync(subject, schema, cancellationToken);

        SchemaRegistryException? exception = await Assert.ThrowsAsync<SchemaRegistryException>(
            () => registryClient.IsCompatibleAsync(subject, schema, "999", cancellationToken));

        await Assert.That(exception!.ErrorCode).IsEqualTo(40402);
        await Assert.That(exception.Message).Contains("999");
    }

    [Test]
    public async Task BackwardCompatible_AddOptionalField_IsCompatible(CancellationToken cancellationToken)
    {
        string subject = $"compat-backward-{Guid.NewGuid():N}-value";

        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });

        // Register v1 schema
        var v1Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "User",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "id", "type": "int" },
                        { "name": "name", "type": "string" }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v1Schema, cancellationToken);

        // v2 adds an optional field with default - backward compatible
        var v2Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "User",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "id", "type": "int" },
                        { "name": "name", "type": "string" },
                        { "name": "email", "type": ["null", "string"], "default": null }
                    ]
                }
                """
        };

        bool isCompatible = await registryClient.IsCompatibleAsync(subject, v2Schema, cancellationToken: cancellationToken);
        await Assert.That(isCompatible).IsTrue();
    }

    [Test]
    public async Task IncompatibleChange_ChangeFieldType_IsNotCompatible(CancellationToken cancellationToken)
    {
        string subject = $"compat-incompat-{Guid.NewGuid():N}-value";

        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });

        // Register v1 schema
        var v1Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Event",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "id", "type": "int" },
                        { "name": "name", "type": "string" }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v1Schema, cancellationToken);

        // v2 changes "name" from string to int - incompatible
        var v2Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Event",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "id", "type": "int" },
                        { "name": "name", "type": "int" }
                    ]
                }
                """
        };

        bool isCompatible = await registryClient.IsCompatibleAsync(subject, v2Schema, cancellationToken: cancellationToken);
        await Assert.That(isCompatible).IsFalse();
    }

    [Test]
    public async Task MultipleVersions_RegisterTwoVersions_BothTracked(CancellationToken cancellationToken)
    {
        string subject = $"compat-versions-{Guid.NewGuid():N}-value";

        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });

        // Register v1
        var v1Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Metric",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "name", "type": "string" },
                        { "name": "value", "type": "double" }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v1Schema, cancellationToken);

        // Register v2
        var v2Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Metric",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "name", "type": "string" },
                        { "name": "value", "type": "double" },
                        { "name": "unit", "type": ["null", "string"], "default": null }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v2Schema, cancellationToken);

        IReadOnlyList<int> versions = await registryClient.GetVersionsAsync(subject, cancellationToken);
        await Assert.That(versions).Count().IsEqualTo(2);
        await Assert.That(versions).Contains(1);
        await Assert.That(versions).Contains(2);
    }

    [Test]
    public async Task GetByVersion_SpecificVersion_ReturnsCorrectSchema(CancellationToken cancellationToken)
    {
        string subject = $"compat-getver-{Guid.NewGuid():N}-value";

        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });

        // Register v1
        var v1Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Config",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "key", "type": "string" }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v1Schema, cancellationToken);

        // Register v2
        var v2Schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {
                    "type": "record",
                    "name": "Config",
                    "namespace": "test.compat",
                    "fields": [
                        { "name": "key", "type": "string" },
                        { "name": "value", "type": ["null", "string"], "default": null }
                    ]
                }
                """
        };

        await registryClient.RegisterSchemaAsync(subject, v2Schema, cancellationToken);

        // Get v1
        RegisteredSchema registered1 = await registryClient.GetSchemaBySubjectAsync(subject, "1", cancellationToken);
        await Assert.That(registered1.Version).IsEqualTo(1);
        await Assert.That(registered1.Schema.SchemaString).Contains("\"key\"");
        await Assert.That(registered1.Schema.SchemaString).DoesNotContain("\"value\"");

        // Get latest (v2)
        RegisteredSchema registeredLatest = await registryClient.GetSchemaBySubjectAsync(subject, "latest", cancellationToken);
        await Assert.That(registeredLatest.Version).IsEqualTo(2);
        await Assert.That(registeredLatest.Schema.SchemaString).Contains("\"value\"");
    }
}
