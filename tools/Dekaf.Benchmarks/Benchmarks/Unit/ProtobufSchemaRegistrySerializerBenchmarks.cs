using System.Buffers;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry.ProtobufFixtures;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Protects cached Protobuf Schema Registry serialization from steady-state allocations.
/// Descriptor traversal and registration are deliberately completed during setup.
/// </summary>
[MemoryDiagnoser(displayGenColumns: false)]
[ShortRunJob]
public class ProtobufSchemaRegistrySerializerBenchmarks
{
    private readonly ArrayBufferWriter<byte> _destination = new(256);
    private ProtobufSchemaRegistrySerializer<StringValue> _serializer = null!;
    private ProtobufSchemaRegistrySerializer<StringValue> _headerSerializer = null!;
    private ProtobufSchemaRegistrySerializer<StringValue> _latestSerializer = null!;
    private ProtobufSchemaRegistrySerializer<ValidationEnvelope> _validatedSerializer = null!;
    private ProtobufSchemaRegistrySerializer<ValidationEnvelope> _validationBaselineSerializer = null!;
    private StringValue _value = null!;
    private ValidationEnvelope _validatedValue = null!;
    private SerializationContext _context;
    private SerializationContext _headerContext;

    [GlobalSetup]
    public void Setup()
    {
        _serializer = new ProtobufSchemaRegistrySerializer<StringValue>(new BenchmarkSchemaRegistryClient());
        _headerSerializer = new ProtobufSchemaRegistrySerializer<StringValue>(
            new BenchmarkSchemaRegistryClient(),
            new ProtobufSerializerConfig { SchemaIdStrategy = SchemaIdSerializerStrategy.Header });
        _latestSerializer = new ProtobufSchemaRegistrySerializer<StringValue>(
            new BenchmarkSchemaRegistryClient(),
            new ProtobufSerializerConfig { AutoRegisterSchemas = false, UseLatestVersion = true });
        _validatedSerializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(
            new BenchmarkSchemaRegistryClient(),
            new ProtobufSerializerConfig
            {
                UseSchemaReferences = false,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        _validationBaselineSerializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(
            new BenchmarkSchemaRegistryClient(),
            new ProtobufSerializerConfig { UseSchemaReferences = false });
        _value = new StringValue { Value = "protobuf-benchmark" };
        _validatedValue = CreateValidatedValue();
        _context = new SerializationContext
        {
            Topic = "protobuf-benchmark",
            Component = SerializationComponent.Value
        };
        _headerContext = new SerializationContext
        {
            Topic = "protobuf-benchmark",
            Component = SerializationComponent.Value,
            Headers = new Headers(1)
        };

        ArrayBufferWriter<byte> destination = _destination;
        _serializer.Serialize(_value, ref destination, _context);
        destination.Clear();
        _headerSerializer.Serialize(_value, ref destination, _headerContext);
        _headerContext.Headers!.Clear();
        destination.Clear();
        _latestSerializer.Serialize(_value, ref destination, _context);
        destination.Clear();
        _validatedSerializer.Serialize(_validatedValue, ref destination, _context);
        destination.Clear();
        _validationBaselineSerializer.Serialize(_validatedValue, ref destination, _context);
        destination.Clear();
    }

    [GlobalCleanup]
    public async ValueTask Cleanup()
    {
        await _serializer.DisposeAsync().ConfigureAwait(false);
        await _headerSerializer.DisposeAsync().ConfigureAwait(false);
        await _latestSerializer.DisposeAsync().ConfigureAwait(false);
        await _validatedSerializer.DisposeAsync().ConfigureAwait(false);
        await _validationBaselineSerializer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public void SerializeCached()
    {
        _destination.Clear();
        ArrayBufferWriter<byte> destination = _destination;
        _serializer.Serialize(_value, ref destination, _context);
    }

    [Benchmark]
    public void SerializeCachedHeader()
    {
        _destination.Clear();
        _headerContext.Headers!.Clear();
        ArrayBufferWriter<byte> destination = _destination;
        _headerSerializer.Serialize(_value, ref destination, _headerContext);
    }

    [Benchmark]
    public void SerializeCachedLatestVersion()
    {
        _destination.Clear();
        ArrayBufferWriter<byte> destination = _destination;
        _latestSerializer.Serialize(_value, ref destination, _context);
    }

    [Benchmark]
    public void SerializeCachedWithInlineValidation()
    {
        _destination.Clear();
        ArrayBufferWriter<byte> destination = _destination;
        _validatedSerializer.Serialize(_validatedValue, ref destination, _context);
    }

    [Benchmark]
    public void SerializeCachedWithoutInlineValidation()
    {
        _destination.Clear();
        ArrayBufferWriter<byte> destination = _destination;
        _validationBaselineSerializer.Serialize(_validatedValue, ref destination, _context);
    }

    [Benchmark]
    public ValueTask PrepareCached()
    {
        return _serializer.PrepareAsync(_value, _context);
    }

    private static ValidationEnvelope CreateValidatedValue()
    {
        var value = new ValidationEnvelope
        {
            Age = 42,
            Name = new string('x', 16 * 1024),
            Email = "test@example.com",
            Token = ByteString.CopyFromUtf8("abc"),
            Status = ValidationStatus.Active,
            CreatedAt = Timestamp.FromDateTime(
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Score = 7
        };
        value.Tags.Add("fast");
        value.Tags.Add("native");
        value.Children.Add(new ValidationChild { Value = 1 });
        value.Codes.Add(1);
        value.Codes.Add(2);
        value.Codes.Add(3);
        return value;
    }

    private sealed class BenchmarkSchemaRegistryClient : ISchemaRegistryClient
    {
        private static readonly Schema s_latestSchema = new()
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = StringValue.Descriptor.File.SerializedData.ToBase64()
        };

        public Task<int> RegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(1);
        }

        public Task<Schema> GetSchemaAsync(int id, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new RegisteredSchema
            {
                Id = 1,
                Subject = subject,
                Version = 1,
                Schema = s_latestSchema
            });
        }

        public Task<RegisteredSchema> LookupSchemaAsync(
            string subject,
            Schema schema,
            bool ignoreDeletedSchemas = true,
            bool normalize = false,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new RegisteredSchema
            {
                Id = 1,
                Guid = "89791762-2336-4186-9674-299b90a802e2",
                Subject = subject,
                Version = 1,
                Schema = schema
            });
        }

        public Task<int> GetOrRegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(1);
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(CancellationToken cancellationToken = default)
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
            Schema schema,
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
