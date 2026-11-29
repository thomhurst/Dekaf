using System.Buffers.Binary;
using Avro.Generic;
using Avro.IO;
using Avro.Specific;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures prepared generic/specific datum-reader caches and schema migration overhead.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class AvroSchemaRegistryMigrationBenchmarks
{
    internal const string GeneratedSchema = """
        {
          "type": "record",
          "name": "MigrationSpecificBenchmarkRecord",
          "namespace": "Dekaf.Benchmarks.Benchmarks.Unit",
          "fields": [
            { "name": "name", "type": "string" },
            { "name": "age", "type": "int" }
          ]
        }
        """;

    private const string ReorderedLatestSchema = """
        {
          "type": "record",
          "name": "MigrationSpecificBenchmarkRecord",
          "namespace": "Dekaf.Benchmarks.Benchmarks.Unit",
          "fields": [
            { "name": "age", "type": "int" },
            { "name": "name", "type": "string" }
          ]
        }
        """;

    private static readonly SerializationContext s_context = new()
    {
        Topic = "benchmark-topic",
        Component = SerializationComponent.Value
    };

    private AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord> _baseline = null!;
    private AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord> _latest = null!;
    private AvroSchemaRegistryDeserializer<GenericRecord> _generic = null!;
    private AvroSchemaRegistryDeserializer<GenericRecord> _headerGeneric = null!;
    private AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord> _headerSpecific = null!;
    private SerializationContext _headerContext;
    private byte[] _payload = null!;
    private byte[] _wire = null!;

    [GlobalSetup]
    public void Setup()
    {
        var registry = new MigrationBenchmarkRegistryClient();
        _baseline = new AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord>(registry);
        _latest = new AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord>(
            registry,
            new AvroDeserializerConfig { UseLatestVersion = true });
        _generic = new AvroSchemaRegistryDeserializer<GenericRecord>(registry);
        var headerConfig = new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header };
        _headerGeneric = new AvroSchemaRegistryDeserializer<GenericRecord>(registry, headerConfig);
        _headerSpecific = new AvroSchemaRegistryDeserializer<MigrationSpecificBenchmarkRecord>(registry, headerConfig);
        _headerContext = new SerializationContext
        {
            Topic = s_context.Topic,
            Component = SerializationComponent.Value,
            Headers = new Headers().Add(new Header(
                SchemaIdentityHeaderNames.Value,
                SchemaIdentityFraming.CreateSchemaGuidFrame(
                    Guid.Parse("89791762-2336-4186-9674-299b90a802e2"))))
        };
        _wire = CreateWirePayload();
        _payload = _wire.AsSpan(5).ToArray();

        _ = Baseline();
        _ = UseLatestVersion();
        _ = Generic();
        _ = HeaderGeneric();
        _ = HeaderSpecific();
    }

    [Benchmark(Baseline = true)]
    public MigrationSpecificBenchmarkRecord Baseline()
    {
        return _baseline.Deserialize(_wire, s_context);
    }

    [Benchmark]
    public MigrationSpecificBenchmarkRecord UseLatestVersion()
    {
        return _latest.Deserialize(_wire, s_context);
    }

    [Benchmark]
    public GenericRecord Generic()
    {
        return _generic.Deserialize(_wire, s_context);
    }

    [Benchmark]
    public GenericRecord HeaderGeneric()
    {
        return _headerGeneric.Deserialize(_payload, _headerContext);
    }

    [Benchmark]
    public MigrationSpecificBenchmarkRecord HeaderSpecific()
    {
        return _headerSpecific.Deserialize(_payload, _headerContext);
    }

    private static byte[] CreateWirePayload()
    {
        using var stream = new MemoryStream();
        var record = new MigrationSpecificBenchmarkRecord { Name = "Ada", Age = 36 };
        var writer = new SpecificDefaultWriter(record.Schema);
        writer.Write(record.Schema, record, new BinaryEncoder(stream));
        byte[] payload = stream.ToArray();
        byte[] wire = new byte[payload.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), 1);
        payload.CopyTo(wire.AsSpan(5));
        return wire;
    }

    private sealed class MigrationBenchmarkRegistryClient : ISchemaRegistryClient, ISchemaRegistryCache
    {
        private static readonly RegistrySchema s_writerSchema = new()
        {
            SchemaType = SchemaType.Avro,
            SchemaString = GeneratedSchema
        };
        private static readonly RegistrySchema s_readerSchema = new()
        {
            SchemaType = SchemaType.Avro,
            SchemaString = ReorderedLatestSchema
        };
        private static readonly RegisteredSchema s_writer = new()
        {
            Id = 1,
            Subject = "benchmark-topic-value",
            Version = 1,
            Schema = s_writerSchema
        };
        private static readonly RegisteredSchema s_reader = new()
        {
            Id = 2,
            Subject = "benchmark-topic-value",
            Version = 2,
            Schema = s_readerSchema
        };

        public Task<RegistrySchema> GetSchemaByGuidAsync(
            string guid,
            string? format = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(s_writerSchema);
        }

        public Task<RegistrySchema> GetSchemaAsync(
            int id,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(id == 1 ? s_writerSchema : s_readerSchema);
        }

        public Task<RegistrySchema> GetSchemaAsync(
            int id,
            string subject,
            CancellationToken cancellationToken = default)
        {
            return GetSchemaAsync(id, cancellationToken);
        }

        public bool TryGetCachedSchema(int id, out RegistrySchema schema)
        {
            schema = id == 1 ? s_writerSchema : s_readerSchema;
            return true;
        }

        public bool TryGetCachedSchema(int id, string subject, out RegistrySchema schema)
        {
            return TryGetCachedSchema(id, out schema);
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(s_reader);
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version,
            bool ignoreDeletedSchemas,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(s_reader);
        }

        public Task<RegisteredSchema> LookupSchemaAsync(
            string subject,
            RegistrySchema schema,
            bool ignoreDeletedSchemas = true,
            bool normalize = false,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(s_writer);
        }

        public Task<int> RegisterSchemaAsync(
            string subject,
            RegistrySchema schema,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<int> GetOrRegisterSchemaAsync(
            string subject,
            RegistrySchema schema,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<int>> GetVersionsAsync(
            string subject,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<bool> IsCompatibleAsync(
            string subject,
            RegistrySchema schema,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<int>> DeleteSubjectAsync(
            string subject,
            bool permanent = false,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public void Dispose()
        {
        }
    }
}

public sealed class MigrationSpecificBenchmarkRecord : ISpecificRecord
{
    public static readonly AvroSchema _SCHEMA =
        AvroSchema.Parse(AvroSchemaRegistryMigrationBenchmarks.GeneratedSchema);

    public string Name
    {
        get; set;
    } = string.Empty;
    public int Age
    {
        get; set;
    }
    public AvroSchema Schema => _SCHEMA;

    public object Get(int fieldPos)
    {
        return fieldPos switch
        {
            0 => Name,
            1 => Age,
            _ => throw new ArgumentOutOfRangeException(nameof(fieldPos))
        };
    }

    public void Put(int fieldPos, object fieldValue)
    {
        switch (fieldPos)
        {
            case 0:
                Name = (string)fieldValue;
                break;
            case 1:
                Age = (int)fieldValue;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
    }
}
