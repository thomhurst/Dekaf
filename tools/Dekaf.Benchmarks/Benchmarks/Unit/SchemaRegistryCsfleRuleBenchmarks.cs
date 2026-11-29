using System.Collections.Frozen;
using Avro.Generic;
using Avro.IO;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Guards warmed CSFLE domain-rule transforms against per-message allocations.
/// </summary>
[MemoryDiagnoser]
public class SchemaRegistryCsfleRuleBenchmarks
{
    private const int RotatingDekCount = 65;
    private static readonly byte[] s_payload = "benchmark-payload"u8.ToArray();
    private static readonly byte[] s_jsonPayload = "{\"name\":\"Ada\",\"ssn\":\"123-45-6789\"}"u8.ToArray();
    private static readonly byte[] s_avroPayload = CreateAvroPayload();
    private static readonly byte[] s_largeAvroPayload = CreateAvroPayload(new string('x', 1024 * 1024 + 1));
    private const string TaggedAvroSchema = """
        {
            "type": "record",
            "name": "BenchmarkRecord",
            "fields": [
                { "name": "id", "type": "int" },
                { "name": "name", "type": "string" },
                { "name": "ssn", "type": "string", "confluent:tags": ["PII"] },
                { "name": "aliases", "type": { "type": "array", "items": "string" } },
                { "name": "attributes", "type": { "type": "map", "values": "bytes" } }
            ]
        }
        """;

    private SchemaRegistryRuleExecutor _executor = null!;
    private SchemaRegistryRuleContext _wholePayloadContext = null!;
    private SchemaRegistryRuleContext _mutableWholePayloadContext = null!;
    private SchemaRegistryRuleContext _deterministicContext = null!;
    private SchemaRegistryRuleContext _taggedJsonContext = null!;
    private SchemaRegistryRuleContext _mutableTaggedJsonContext = null!;
    private SchemaRegistryRuleContext _mutableSortedTaggedJsonContext = null!;
    private SchemaRegistryRuleContext _taggedAvroContext = null!;
    private SchemaRegistryRuleContext _mutableTaggedAvroContext = null!;
    private SchemaRegistryRuleContext[] _rotatingGcmContexts = null!;
    private SchemaRegistryRuleContext[] _rotatingSivContexts = null!;
    private byte[] _encryptedPayload = null!;
    private byte[] _mutableEncryptedPayload = null!;
    private byte[] _deterministicEncryptedPayload = null!;
    private byte[] _encryptedJsonPayload = null!;
    private byte[] _mutableEncryptedJsonPayload = null!;
    private byte[] _mutableSortedEncryptedJsonPayload = null!;
    private byte[] _encryptedAvroPayload = null!;
    private byte[] _mutableEncryptedAvroPayload = null!;

    [GlobalSetup]
    public void Setup()
    {
        var client = new BenchmarkSchemaRegistryClient();
        _executor = new SchemaRegistryRuleExecutor([new SchemaRegistryCsfleRuleHandler(client, [])]);
        _wholePayloadContext = CreateContext(CreateSchema(CreateRule()));
        _mutableWholePayloadContext = CreateContext(CreateSchema(CreateRule(), fixedCollections: false));
        _deterministicContext = CreateContext(CreateSchema(CreateRule(algorithm: "AES256_SIV")));
        _rotatingGcmContexts = CreateRotatingContexts("benchmark-gcm", algorithm: null);
        _rotatingSivContexts = CreateRotatingContexts("benchmark-siv", "AES256_SIV");

        SchemaRule taggedRule = CreateRule(new HashSet<string>(StringComparer.Ordinal) { "PII" });
        _taggedJsonContext = CreateContext(
            CreateSchema(
                taggedRule,
                new SchemaMetadata
                {
                    Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                    {
                        ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                    }
                }),
            SchemaRegistryPayloadFormat.Json);
        _mutableTaggedJsonContext = CreateContext(
            CreateSchema(
                taggedRule,
                new SchemaMetadata
                {
                    Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                    {
                        ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                    }
                },
                fixedCollections: false),
            SchemaRegistryPayloadFormat.Json);
        SchemaRule sortedTaggedRule = CreateRule(new SortedSet<string>(StringComparer.Ordinal) { "PII" });
        _mutableSortedTaggedJsonContext = CreateContext(
            CreateSchema(
                sortedTaggedRule,
                new SchemaMetadata
                {
                    Tags = new SortedDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                    {
                        ["$.ssn"] = new SortedSet<string>(StringComparer.Ordinal) { "PII" }
                    }
                },
                fixedCollections: false),
            SchemaRegistryPayloadFormat.Json);
        SchemaRule avroRule = CreateRule(new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var avroSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = TaggedAvroSchema,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [avroRule],
                HasFixedRuleCollections = true
            }
        };
        _taggedAvroContext = CreateContext(
            avroSchema,
            SchemaRegistryPayloadFormat.Avro,
            AvroTaggedFieldTransformer.Get(AvroSchema.Parse(TaggedAvroSchema), avroSchema));
        var mutableAvroSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = TaggedAvroSchema,
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["BenchmarkRecord.ssn"] = FrozenSet.ToFrozenSet(["PII"], StringComparer.Ordinal),
                    ["BenchmarkRecord.s?n"] = FrozenSet.ToFrozenSet(["PII"], StringComparer.Ordinal),
                    ["BenchmarkRecord.s*"] = FrozenSet.ToFrozenSet(["PII"], StringComparer.Ordinal)
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [avroRule] }
        };
        _mutableTaggedAvroContext = CreateContext(
            mutableAvroSchema,
            SchemaRegistryPayloadFormat.Avro,
            AvroTaggedFieldTransformer.Get(AvroSchema.Parse(TaggedAvroSchema), mutableAvroSchema));
        _encryptedPayload = _executor.TransformSerializedPayload(s_payload, _wholePayloadContext).ToArray();
        _mutableEncryptedPayload = _executor.TransformSerializedPayload(s_payload, _mutableWholePayloadContext).ToArray();
        _deterministicEncryptedPayload = _executor.TransformSerializedPayload(s_payload, _deterministicContext).ToArray();
        _encryptedJsonPayload = _executor.TransformSerializedPayload(s_jsonPayload, _taggedJsonContext).ToArray();
        _mutableEncryptedJsonPayload = _executor.TransformSerializedPayload(s_jsonPayload, _mutableTaggedJsonContext).ToArray();
        _mutableSortedEncryptedJsonPayload = _executor
            .TransformSerializedPayload(s_jsonPayload, _mutableSortedTaggedJsonContext)
            .ToArray();
        _encryptedAvroPayload = _executor.TransformSerializedPayload(s_avroPayload, _taggedAvroContext).ToArray();
        _mutableEncryptedAvroPayload = _executor
            .TransformSerializedPayload(s_avroPayload, _mutableTaggedAvroContext)
            .ToArray();

        Warm();
        Warm();
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptWholePayload()
    {
        return _executor.TransformSerializedPayload(s_payload, _wholePayloadContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptWholePayload()
    {
        return _executor.TransformDeserializedPayload(_encryptedPayload, _wholePayloadContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptMutableWholePayload()
    {
        return _executor.TransformSerializedPayload(s_payload, _mutableWholePayloadContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptMutableWholePayload()
    {
        return _executor.TransformDeserializedPayload(_mutableEncryptedPayload, _mutableWholePayloadContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptDeterministicWholePayload()
    {
        return _executor.TransformSerializedPayload(s_payload, _deterministicContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptDeterministicWholePayload()
    {
        return _executor.TransformDeserializedPayload(_deterministicEncryptedPayload, _deterministicContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptTaggedJsonField()
    {
        return _executor.TransformSerializedPayload(s_jsonPayload, _taggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptTaggedJsonField()
    {
        return _executor.TransformDeserializedPayload(_encryptedJsonPayload, _taggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptMutableTaggedJsonField()
    {
        return _executor.TransformSerializedPayload(s_jsonPayload, _mutableTaggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptMutableTaggedJsonField()
    {
        return _executor.TransformDeserializedPayload(_mutableEncryptedJsonPayload, _mutableTaggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptMutableSortedTaggedJsonField()
    {
        return _executor.TransformSerializedPayload(s_jsonPayload, _mutableSortedTaggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptMutableSortedTaggedJsonField()
    {
        return _executor.TransformDeserializedPayload(_mutableSortedEncryptedJsonPayload, _mutableSortedTaggedJsonContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptTaggedAvroField()
    {
        return _executor.TransformSerializedPayload(s_avroPayload, _taggedAvroContext);
    }

    [Benchmark]
    public byte EncryptTaggedAvroFieldInSerializerOperation()
    {
        AvroTaggedFieldTransformer.WorkspaceOperation operation = AvroTaggedFieldTransformerProvider.BeginOperation();
        try
        {
            return _executor.TransformSerializedPayload(s_avroPayload, _taggedAvroContext).Span[0];
        }
        finally
        {
            operation.Dispose();
        }
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptTaggedAvroField()
    {
        return _executor.TransformDeserializedPayload(_encryptedAvroPayload, _taggedAvroContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptMutableTaggedAvroField()
    {
        return _executor.TransformSerializedPayload(s_avroPayload, _mutableTaggedAvroContext);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DecryptMutableTaggedAvroField()
    {
        return _executor.TransformDeserializedPayload(_mutableEncryptedAvroPayload, _mutableTaggedAvroContext);
    }

    [Benchmark]
    public byte EncryptLargeTaggedAvroField()
    {
        try
        {
            return _executor.TransformSerializedPayload(s_largeAvroPayload, _taggedAvroContext).Span[0];
        }
        finally
        {
            AvroTaggedFieldTransformerProvider.ReleaseOversizedOutputs();
        }
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptRotatingGcmDeks()
    {
        return EncryptRotating(_rotatingGcmContexts);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> EncryptRotatingSivDeks()
    {
        return EncryptRotating(_rotatingSivContexts);
    }

    private void Warm()
    {
        EncryptWholePayload();
        DecryptWholePayload();
        EncryptMutableWholePayload();
        DecryptMutableWholePayload();
        EncryptDeterministicWholePayload();
        DecryptDeterministicWholePayload();
        EncryptTaggedJsonField();
        DecryptTaggedJsonField();
        EncryptMutableTaggedJsonField();
        DecryptMutableTaggedJsonField();
        EncryptMutableSortedTaggedJsonField();
        DecryptMutableSortedTaggedJsonField();
        EncryptTaggedAvroField();
        DecryptTaggedAvroField();
        EncryptMutableTaggedAvroField();
        DecryptMutableTaggedAvroField();
        EncryptRotating(_rotatingGcmContexts);
        EncryptRotating(_rotatingSivContexts);
    }

    private static byte[] CreateAvroPayload(string ssn = "123-45-6789")
    {
        var schema = (Avro.RecordSchema)AvroSchema.Parse(TaggedAvroSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 42);
        record.Add("name", "Ada");
        record.Add("ssn", ssn);
        record.Add("aliases", new object[] { "x" });
        record.Add("attributes", new Dictionary<string, object> { ["k"] = "v"u8.ToArray() });
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<GenericRecord>(schema).Write(record, encoder);
        encoder.Flush();
        return stream.ToArray();
    }

    private ReadOnlyMemory<byte> EncryptRotating(SchemaRegistryRuleContext[] contexts)
    {
        ReadOnlyMemory<byte> result = default;
        for (int i = 0; i < contexts.Length; i++)
        {
            result = _executor.TransformSerializedPayload(s_payload, contexts[i]);
        }

        return result;
    }

    private static SchemaRegistryRuleContext[] CreateRotatingContexts(string subjectPrefix, string? algorithm)
    {
        Schema schema = CreateSchema(CreateRule(algorithm: algorithm));
        var contexts = new SchemaRegistryRuleContext[RotatingDekCount];
        for (int i = 0; i < contexts.Length; i++)
        {
            contexts[i] = CreateContext(schema, subject: $"{subjectPrefix}-{i}-value");
        }

        return contexts;
    }

    private static SchemaRule CreateRule(IReadOnlySet<string>? tags = null, string? algorithm = null)
    {
        return new()
        {
            Name = "benchmark-encrypt",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.WriteRead,
            Type = SchemaRegistryCsfleRuleHandler.EncryptRuleType,
            Tags = tags,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "benchmark-kek",
                ["encrypt.dek.algorithm"] = algorithm ?? "AES256_GCM"
            }
        };
    }

    private static Schema CreateSchema(
        SchemaRule rule,
        SchemaMetadata? metadata = null,
        bool fixedCollections = true)
    {
        return new()
        {
            SchemaType = metadata is null ? SchemaType.Avro : SchemaType.Json,
            SchemaString = "{}",
            Metadata = metadata,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [rule],
                HasFixedRuleCollections = fixedCollections
            }
        };
    }

    private static SchemaRegistryRuleContext CreateContext(
        Schema schema,
        SchemaRegistryPayloadFormat format = SchemaRegistryPayloadFormat.Custom,
        ISchemaRegistryTaggedFieldTransformer? taggedFieldTransformer = null,
        string subject = "benchmark-topic-value")
    {
        return new()
        {
            Topic = "benchmark-topic",
            Component = SerializationComponent.Value,
            SchemaId = 1,
            Subject = subject,
            Schema = schema,
            PayloadFormat = format,
            TaggedFieldTransformer = taggedFieldTransformer
        };
    }

    private sealed class BenchmarkSchemaRegistryClient : ISchemaRegistryClient
    {
        private static readonly Kek s_benchmarkKek = new()
        {
            Name = "benchmark-kek",
            KmsType = "local-kms",
            KmsKeyId = "benchmark-key"
        };

        private static readonly Dek s_benchmarkGcmDek = new()
        {
            KekName = "benchmark-kek",
            Subject = "benchmark-topic-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(new byte[32]),
            Timestamp = 0
        };

        private static readonly Dek s_benchmarkSivDek = new()
        {
            KekName = "benchmark-kek",
            Subject = "benchmark-topic-value",
            Version = 2,
            Algorithm = DekAlgorithm.Aes256Siv,
            KeyMaterial = Convert.ToBase64String(new byte[64]),
            Timestamp = 0
        };

        private static readonly IReadOnlyDictionary<string, Dek> s_rotatingGcmDeks =
            CreateRotatingDeks("benchmark-gcm", DekAlgorithm.Aes256Gcm, keySize: 32, version: 1);

        private static readonly IReadOnlyDictionary<string, Dek> s_rotatingSivDeks =
            CreateRotatingDeks("benchmark-siv", DekAlgorithm.Aes256Siv, keySize: 64, version: 2);

        public Task<Kek> GetKekAsync(
            string name,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(s_benchmarkKek);
        }

        public Task<Dek> GetDekAsync(
            string kekName,
            string subject,
            DekAlgorithm? algorithm = null,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, Dek> rotatingDeks = algorithm == DekAlgorithm.Aes256Siv
                ? s_rotatingSivDeks
                : s_rotatingGcmDeks;
            if (rotatingDeks.TryGetValue(subject, out Dek? rotatingDek))
            {
                return Task.FromResult(rotatingDek);
            }

            return Task.FromResult(
                algorithm == DekAlgorithm.Aes256Siv ? s_benchmarkSivDek : s_benchmarkGcmDek);
        }

        public Task<Dek> GetDekAsync(
            string kekName,
            string subject,
            int version,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(version == s_benchmarkSivDek.Version ? s_benchmarkSivDek : s_benchmarkGcmDek);
        }

        public Task<int> RegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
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
            throw new NotSupportedException();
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

        private static IReadOnlyDictionary<string, Dek> CreateRotatingDeks(
            string subjectPrefix,
            DekAlgorithm algorithm,
            int keySize,
            int version)
        {
            var deks = new Dictionary<string, Dek>(RotatingDekCount, StringComparer.Ordinal);
            for (int i = 0; i < RotatingDekCount; i++)
            {
                byte[] key = new byte[keySize];
                key[0] = (byte)(i + 1);
                string subject = $"{subjectPrefix}-{i}-value";
                deks.Add(subject, new Dek
                {
                    KekName = "benchmark-kek",
                    Subject = subject,
                    Version = version,
                    Algorithm = algorithm,
                    KeyMaterial = Convert.ToBase64String(key),
                    Timestamp = 0
                });
            }

            return deks;
        }
    }
}
