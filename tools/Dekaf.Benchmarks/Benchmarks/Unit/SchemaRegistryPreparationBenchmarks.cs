using System.Buffers;
using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Protects generic and JSON Schema Registry cached preparation and serialization.
/// Registry resolution is completed during setup.
/// </summary>
[MemoryDiagnoser(displayGenColumns: false)]
[ShortRunJob]
public class SchemaRegistryPreparationBenchmarks
{
    private const int DistinctDataContractCount = 128;
    private const int ResolutionTurnoverCapacity = 16;
    private const int ResolutionTurnoverWorkingSetSize = ResolutionTurnoverCapacity * 2;
    private const int SubjectTurnoverWorkingSetSize = 14;
    private readonly ArrayBufferWriter<byte> _genericDestination = new(64);
    private readonly ArrayBufferWriter<byte> _jsonDestination = new(128);
    private readonly SchemaResolutionCache<int> _equivalentDataContractCache = new(maxCachedEntries: 1);
    private readonly SchemaResolutionCache<int> _distinctDataContractCache = new();
    private readonly SchemaResolutionCache<int> _referencedSchemaCache = new();
    private readonly SchemaResolutionCache<int> _resolutionTurnoverCache = new(ResolutionTurnoverCapacity);
    private readonly SubjectSchemaIdCache _subjectTurnoverCache = new();
    private SchemaRegistrySerializer<int> _genericSerializer = null!;
    private SchemaRegistrySerializer<int> _genericOverflowSerializer = null!;
    private JsonSchemaRegistrySerializer<BenchmarkPayload> _jsonSerializer = null!;
    private SerializationContext _context;
    private SerializationContext _overflowContextA;
    private SerializationContext _overflowContextB;
    private SerializationContext _overflowContextC;
    private SerializationContext _overflowContextD;
    private SerializationContext _overflowContextE;
    private SerializationContext[] _overflowContexts = null!;
    private int _overflowContextIndex;
    private int _resolutionTurnoverIndex;
    private int _subjectTurnoverIndex;
    private int _equivalentDataContractIndex;
    private int _distinctDataContractIndex;
    private BenchmarkPayload _jsonValue = null!;
    private Schema _dataContractSchemaA = null!;
    private Schema _dataContractSchemaB = null!;
    private Schema[] _distinctDataContractSchemas = null!;
    private Schema _referencedSchema = null!;
    private string[] _resolutionTurnoverSubjects = null!;
    private string[] _subjectTurnoverTopics = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var registry = new BenchmarkSchemaRegistryClient();
        var genericSchema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{\"type\":\"integer\"}"
        };
        _genericSerializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            () => genericSchema);
        _genericOverflowSerializer = new SchemaRegistrySerializer<int>(
            registry,
            static (value, writer) =>
            {
                Span<byte> span = writer.GetSpan(sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(span, value);
                writer.Advance(sizeof(int));
            },
            static _ => CreateDataContractSchema(),
            subjectNameStrategy: SubjectNameStrategy.TopicName);
        _jsonSerializer = new JsonSchemaRegistrySerializer<BenchmarkPayload>(
            registry,
            "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"integer\"}}}");
        _jsonValue = new BenchmarkPayload { Id = 42 };
        _dataContractSchemaA = CreateDataContractSchema();
        _dataContractSchemaB = CreateDataContractSchema();
        _distinctDataContractSchemas = new Schema[DistinctDataContractCount];
        for (int index = 0; index < _distinctDataContractSchemas.Length; index++)
        {
            Schema schema = CreateDataContractSchema($"owner-{index}");
            _distinctDataContractSchemas[index] = schema;
            await _distinctDataContractCache.ResolveAsync(
                "data-contract-value",
                schema,
                index,
                static (schemaId, _, _) => Task.FromResult(schemaId),
                CancellationToken.None).ConfigureAwait(false);
        }

        _referencedSchema = CreateReferencedSchema();
        _context = new SerializationContext
        {
            Topic = "schema-preparation-benchmark",
            Component = SerializationComponent.Value
        };
        _overflowContextA = new SerializationContext
        {
            Topic = "schema-preparation-overflow-a",
            Component = SerializationComponent.Value
        };
        _overflowContextB = new SerializationContext
        {
            Topic = "schema-preparation-overflow-b",
            Component = SerializationComponent.Value
        };
        _overflowContextC = new SerializationContext
        {
            Topic = "schema-preparation-overflow-c",
            Component = SerializationComponent.Value
        };
        _overflowContextD = new SerializationContext
        {
            Topic = "schema-preparation-overflow-d",
            Component = SerializationComponent.Value
        };
        _overflowContextE = new SerializationContext
        {
            Topic = "schema-preparation-overflow-e",
            Component = SerializationComponent.Value
        };

        await _genericSerializer.PrepareAsync(42, _context).ConfigureAwait(false);
        await _jsonSerializer.PrepareAsync(_jsonValue, _context).ConfigureAwait(false);
        await InitializeGenericOverflowAsync().ConfigureAwait(false);
        await InitializeResolutionTurnoverAsync().ConfigureAwait(false);
        InitializeSubjectTurnover();
        await _equivalentDataContractCache.ResolveAsync(
            "data-contract-value",
            _dataContractSchemaA,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None).ConfigureAwait(false);
        await _referencedSchemaCache.ResolveAsync(
            "referenced-value",
            _referencedSchema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None).ConfigureAwait(false);
        ArrayBufferWriter<byte> genericDestination = _genericDestination;
        _genericSerializer.Serialize(42, ref genericDestination, _context);
        ArrayBufferWriter<byte> jsonDestination = _jsonDestination;
        _jsonSerializer.Serialize(_jsonValue, ref jsonDestination, _context);
    }

    private async Task InitializeGenericOverflowAsync()
    {
        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            await _genericOverflowSerializer.PrepareAsync(
                42,
                new SerializationContext
                {
                    Topic = $"schema-preparation-seed-{index}",
                    Component = SerializationComponent.Value
                }).ConfigureAwait(false);
        }

        _overflowContexts = new SerializationContext[14];
        _overflowContexts[0] = _overflowContextA;
        _overflowContexts[1] = _overflowContextB;
        _overflowContexts[2] = _overflowContextC;
        _overflowContexts[3] = _overflowContextD;
        _overflowContexts[4] = _overflowContextE;
        for (int index = 5; index < _overflowContexts.Length; index++)
        {
            _overflowContexts[index] = new SerializationContext
            {
                Topic = $"schema-preparation-overflow-{index}",
                Component = SerializationComponent.Value
            };
        }

        for (int index = 0; index < _overflowContexts.Length; index++)
        {
            await _genericOverflowSerializer
                .PrepareAsync(42, _overflowContexts[index])
                .ConfigureAwait(false);
        }
    }

    private void InitializeSubjectTurnover()
    {
        _subjectTurnoverTopics = new string[SubjectTurnoverWorkingSetSize];
        for (int index = 0; index < SubjectSchemaIdCache.MaxCachedEntries; index++)
        {
            _ = _subjectTurnoverCache.GetOrAdd(
                $"subject-cache-seed-{index}",
                isKey: false,
                state: 0,
                static (_, topic, _) => topic,
                static (_, subject) => new SubjectSchemaIdCache.SubjectSchemaIdCacheValue(subject.Length, null));
        }

        for (int index = 0; index < _subjectTurnoverTopics.Length; index++)
        {
            string topic = $"subject-cache-overflow-{index}";
            _subjectTurnoverTopics[index] = topic;
            _ = _subjectTurnoverCache.GetOrAdd(
                topic,
                isKey: false,
                state: 0,
                static (_, candidate, _) => candidate,
                static (_, subject) => new SubjectSchemaIdCache.SubjectSchemaIdCacheValue(subject.Length, null));
        }
    }

    private async Task InitializeResolutionTurnoverAsync()
    {
        _resolutionTurnoverSubjects = new string[ResolutionTurnoverWorkingSetSize];
        for (int index = 0; index < _resolutionTurnoverSubjects.Length; index++)
        {
            string subject = $"resolution-cache-turnover-{index}";
            _resolutionTurnoverSubjects[index] = subject;
            if (index < ResolutionTurnoverCapacity)
            {
                _ = await _resolutionTurnoverCache.ResolveAsync(
                    subject,
                    _dataContractSchemaA,
                    subject.Length,
                    static (value, _, _) => Task.FromResult(value),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _genericSerializer.DisposeAsync().ConfigureAwait(false);
        await _genericOverflowSerializer.DisposeAsync().ConfigureAwait(false);
        await _jsonSerializer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark]
    public ValueTask PrepareGenericCached()
    {
        return _genericSerializer.PrepareAsync(42, _context);
    }

    [Benchmark]
    public ValueTask PrepareGenericAlternatingAfterSubjectCacheTurnover()
    {
        SerializationContext context = (_overflowContextIndex++ & 1) == 0
            ? _overflowContextA
            : _overflowContextB;
        return _genericOverflowSerializer.PrepareAsync(42, context);
    }

    [Benchmark]
    public ValueTask PrepareGenericThreeWayAfterSubjectCacheTurnover()
    {
        SerializationContext context = (_overflowContextIndex++ % 3) switch
        {
            0 => _overflowContextA,
            1 => _overflowContextB,
            _ => _overflowContextC
        };
        return _genericOverflowSerializer.PrepareAsync(42, context);
    }

    [Benchmark]
    public ValueTask PrepareGenericNewestAfterSubjectCacheTurnover()
    {
        return _genericOverflowSerializer.PrepareAsync(42, _overflowContextE);
    }

    [Benchmark]
    public ValueTask PrepareGenericFiveWayAfterSubjectCacheTurnover()
    {
        SerializationContext context = (_overflowContextIndex++ % 5) switch
        {
            0 => _overflowContextA,
            1 => _overflowContextB,
            2 => _overflowContextC,
            3 => _overflowContextD,
            _ => _overflowContextE
        };
        return _genericOverflowSerializer.PrepareAsync(42, context);
    }

    [Benchmark]
    public ValueTask PrepareGenericThirteenWayAfterSubjectCacheTurnover()
    {
        SerializationContext context = _overflowContexts[_overflowContextIndex++ % 13];
        return _genericOverflowSerializer.PrepareAsync(42, context);
    }

    [Benchmark]
    public ValueTask PrepareGenericFourteenWayAfterSubjectCacheTurnover()
    {
        SerializationContext context = _overflowContexts[_overflowContextIndex++ % _overflowContexts.Length];
        return _genericOverflowSerializer.PrepareAsync(42, context);
    }

    [Benchmark]
    public int RotateSubjectSchemaIdOverflow()
    {
        string topic = _subjectTurnoverTopics[_subjectTurnoverIndex++ % _subjectTurnoverTopics.Length];
        return _subjectTurnoverCache.GetOrAdd(
            topic,
            isKey: false,
            state: 0,
            static (_, candidate, _) => candidate,
            static (_, subject) => new SubjectSchemaIdCache.SubjectSchemaIdCacheValue(subject.Length, null)).SchemaId;
    }

    [Benchmark]
    public ValueTask<int> RotateResolutionCache()
    {
        string subject = _resolutionTurnoverSubjects[
            _resolutionTurnoverIndex++ % _resolutionTurnoverSubjects.Length];
        return _resolutionTurnoverCache.ResolveAsync(
            subject,
            _dataContractSchemaA,
            subject.Length,
            static (value, _, _) => Task.FromResult(value),
            CancellationToken.None);
    }

    [Benchmark]
    public ValueTask<int> ResolveEquivalentDataContractSchema()
    {
        Schema schema = (_equivalentDataContractIndex++ & 1) == 0
            ? _dataContractSchemaA
            : _dataContractSchemaB;
        return _equivalentDataContractCache.ResolveAsync(
            "data-contract-value",
            schema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None);
    }

    [Benchmark]
    public ValueTask<int> ResolveDistinctDataContractSchema()
    {
        Schema schema = _distinctDataContractSchemas[
            _distinctDataContractIndex++ & (DistinctDataContractCount - 1)];
        return _distinctDataContractCache.ResolveAsync(
            "data-contract-value",
            schema,
            0,
            static (_, _, _) => Task.FromResult(0),
            CancellationToken.None);
    }

    [Benchmark]
    public ValueTask<int> ResolveReferencedSchemaCached()
    {
        return _referencedSchemaCache.ResolveAsync(
            "referenced-value",
            _referencedSchema,
            0,
            static (_, _, _) => Task.FromResult(1),
            CancellationToken.None);
    }

    [Benchmark]
    public void SerializeGenericPrepared()
    {
        _genericDestination.Clear();
        ArrayBufferWriter<byte> destination = _genericDestination;
        _genericSerializer.Serialize(42, ref destination, _context);
    }

    [Benchmark]
    public ValueTask PrepareJsonCached()
    {
        return _jsonSerializer.PrepareAsync(_jsonValue, _context);
    }

    [Benchmark]
    public void SerializeJsonPrepared()
    {
        _jsonDestination.Clear();
        ArrayBufferWriter<byte> destination = _jsonDestination;
        _jsonSerializer.Serialize(_jsonValue, ref destination, _context);
    }

    private sealed class BenchmarkPayload
    {
        public int Id
        {
            get; init;
        }
    }

    private static Schema CreateDataContractSchema(string owner = "payments")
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
                EncodingRules =
                [
                    new SchemaRule
                    {
                        Name = "encrypt-id",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.WriteRead,
                        Type = "ENCRYPT",
                        Tags = new HashSet<string>(["PII"], StringComparer.Ordinal),
                        Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["encrypt.kek.name"] = "orders-kek"
                        }
                    }
                ]
            }
        };
    }

    private static Schema CreateReferencedSchema()
    {
        var references = new SchemaReference[32];
        for (int index = 0; index < references.Length; index++)
        {
            references[index] = new SchemaReference
            {
                Name = $"dependency-{index}.proto",
                Subject = $"dependency-{index}.proto",
                Version = index + 1
            };
        }

        return new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "root",
            References = references
        };
    }

    private sealed class BenchmarkSchemaRegistryClient : ISchemaRegistryClient
    {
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
            throw new NotSupportedException();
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
