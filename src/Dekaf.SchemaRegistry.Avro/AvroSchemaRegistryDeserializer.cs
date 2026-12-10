using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avro.Generic;
using Avro.IO;
using Avro.Specific;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;

namespace Dekaf.SchemaRegistry.Avro;

/// <summary>
/// Avro deserializer that integrates with Confluent Schema Registry.
/// Handles the wire format: [magic byte (0x00)] [4-byte schema ID] [Avro binary payload].
/// </summary>
/// <remarks>
/// <para>
/// This deserializer uses lazy caching for writer schemas. The first time a schema ID is
/// encountered, an async call to the Schema Registry is made. This call is wrapped in
/// <see cref="Lazy{T}"/> to ensure thread-safety: only one thread performs the fetch while
/// others wait for the result.
/// </para>
/// <para>
/// After the first fetch, subsequent deserialization calls for the same schema ID use the
/// cached schema without any blocking or async overhead.
/// </para>
/// <para>
/// Kafka value tombstones return <see langword="default"/> without reading Confluent framing
/// or contacting Schema Registry. This is <see langword="null"/> for reference and nullable
/// types; non-nullable value types receive their normal default value.
/// </para>
/// <para>
/// For high-throughput scenarios where you know the schema IDs in advance, use
/// <see cref="WarmupAsync"/> to pre-warm the cache before starting consumption. This ensures
/// the synchronous <see cref="Deserialize"/> method never blocks on Schema Registry calls.
/// </para>
/// </remarks>
/// <typeparam name="T">The type to deserialize. Must be either an Avro ISpecificRecord or GenericRecord.</typeparam>
public sealed class AvroSchemaRegistryDeserializer<
    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicFields |
        DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>
    : IDeserializer<T>, IRecordHeaderDeserializer<T>, ICallerOwnedHeaderDeserializer<T>,
      IRecordHeaderRoutingProvider,
      IAsyncDeserializerPreparer<T>,
      IRecordHeaderAsyncDeserializerPreparer<T>,
      IAsyncDeserializerPreparationRequirement,
      IAsyncDisposable
{
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);
    private const int MaxCachedGuidSchemas = 1024;
    private const int MaxCachedDatumReaders = 1024;
    private static readonly string s_fallbackRecordName = typeof(T).FullName ?? typeof(T).Name;

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly AvroDeserializerConfig _config;
    private readonly bool _ownsClient;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private readonly ConcurrentDictionary<int, Lazy<Task<AvroSchema>>> _schemaCache = new();
    private readonly ConcurrentDictionary<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>> _guidSchemaCache = new();
    private readonly ConcurrentQueue<KeyValuePair<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>>>
        _guidSchemaEvictionQueue = new();
    private int _cachedGuidSchemaCount;
    private int _nextGuidSchemaId;
    private readonly ConcurrentDictionary<AvroSchemaPair, GenericDatumReader<GenericRecord>> _genericReaders =
        new(AvroSchemaPairReferenceComparer.Instance);
    private readonly ConcurrentDictionary<AvroSchemaPair, SpecificDatumReader<T>> _specificReaders =
        new(AvroSchemaPairReferenceComparer.Instance);
    private readonly ConcurrentQueue<KeyValuePair<AvroSchemaPair, GenericDatumReader<GenericRecord>>>
        _genericReaderEvictionQueue = new();
    private readonly ConcurrentQueue<KeyValuePair<AvroSchemaPair, SpecificDatumReader<T>>>
        _specificReaderEvictionQueue = new();
    private int _cachedGenericReaderCount;
    private int _cachedSpecificReaderCount;
    private readonly ConcurrentDictionary<AvroSchema, byte> _validatedSpecificMigrationSchemas =
        new(AvroSchemaReferenceComparer.Instance);
    private readonly AvroSchema? _readerSchema;
    private readonly DeserializerSubjectNameCache? _subjectNames;
    private readonly SchemaRegistryMigrationRunner? _migrationRunner;
    private readonly AvroTaggedFieldTransformerProvider _taggedFieldTransformers;
    private readonly AvroInlineRuleValidatorProvider? _inlineRuleValidators;
    private long _lastInlineValidationDecision = -1;

    /// <summary>
    /// Creates a new Avro Schema Registry deserializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional deserializer configuration.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    public AvroSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        AvroDeserializerConfig? config = null,
        bool ownsClient = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _config = config ?? new AvroDeserializerConfig();
        ArgumentOutOfRangeException.ThrowIfLessThan(_config.MaxSchemaDocumentDepth, 1);
        _taggedFieldTransformers = new AvroTaggedFieldTransformerProvider(_config.MaxSchemaDocumentDepth);
        if (_config.SchemaIdStrategy is not (SchemaIdDeserializerStrategy.Dual or SchemaIdDeserializerStrategy.Prefix or SchemaIdDeserializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(config), _config.SchemaIdStrategy, "Unknown schema identity strategy.");
        }

        _ruleExecutor = _config.RuleExecutor;
        _inlineRuleValidators = AvroValidationConfiguration.Create(
            schemaRegistry,
            _config.ValidationRulesExecution,
            _config.RuleExecutor,
            _config.MaxSchemaDocumentDepth);
        _ownsClient = ownsClient;
        if (_config.UseLatestVersion && !string.IsNullOrEmpty(_config.ReaderSchema))
        {
            throw new ArgumentException(
                $"{nameof(AvroDeserializerConfig.UseLatestVersion)} and {nameof(AvroDeserializerConfig.ReaderSchema)} cannot both be configured.",
                nameof(config));
        }

        _subjectNames = DeserializerSubjectNameCache.Create(
            schemaRegistry,
            _config.SubjectNameStrategy,
            _config.CustomSubjectNameStrategy,
            _config.AsyncSubjectNameStrategy,
            _config.UseLegacySubjectNames,
            _config.MaxSchemaDocumentDepth);
        if (_config.UseLatestVersion)
        {
            (_migrationRunner, _ruleExecutor) = SchemaRegistryMigrationRunner.Create(
                schemaRegistry,
                _config.RuleExecutor,
                s_schemaRegistryTimeout);
        }

        // Parse custom reader schema if provided, otherwise derive from type
        _readerSchema = GetReaderSchema();
    }

    internal int CachedGenericReaderCount => _genericReaders.Count;
    internal int CachedSpecificReaderCount => _specificReaders.Count;

    bool IAsyncDeserializerPreparationRequirement.RequiresPreparation =>
        _config.SchemaIdStrategy != SchemaIdDeserializerStrategy.Prefix
        || _migrationRunner is not null
        || _ruleExecutor is not null && _subjectNames is { RequiresPreparation: true };

    ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        return PrepareCoreAsync(data, context, FindCallerIdentityHeader(context), cancellationToken);
    }

    ValueTask IRecordHeaderAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headers,
        CancellationToken cancellationToken)
    {
        return PrepareCoreAsync(data, context, FindRoutedIdentityHeader(context, in headers), cancellationToken);
    }

    private ValueTask PrepareCoreAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        CancellationToken cancellationToken)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default;
        }

        if (_config.SchemaIdStrategy == SchemaIdDeserializerStrategy.Prefix)
        {
            if (!DeserializerSubjectNameCache.TryReadSchemaId(data, out int prefixSchemaId))
            {
                return default;
            }

            if (_migrationRunner is not null)
            {
                return PrepareMigrationAsync(prefixSchemaId, context, cancellationToken);
            }

            return _ruleExecutor is not null
                && _subjectNames is { RequiresPreparation: true } prefixSubjectNames
                ? prefixSubjectNames.PrepareAsync(
                    _schemaRegistry,
                    prefixSchemaId,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    s_fallbackRecordName,
                    cancellationToken)
                : default;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out _);
        if (identity.SchemaGuid is { } schemaGuid)
        {
            Task<GuidResolvedSchema> resolution = GetGuidSchemaAsync(
                new GuidTopicKey(
                    schemaGuid,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    _subjectNames?.Generation ?? 0),
                cancellationToken);
            return _migrationRunner is null
                ? new ValueTask(resolution)
                : PrepareGuidMigrationAsync(resolution, context, cancellationToken);
        }

        if (_migrationRunner is not null)
        {
            return PrepareMigrationAsync(identity.SchemaId!.Value, context, cancellationToken);
        }

        return _ruleExecutor is not null
            && _subjectNames is { RequiresPreparation: true } subjectNames
            ? subjectNames.PrepareAsync(
                _schemaRegistry,
                identity.SchemaId!.Value,
                context.Topic,
                context.Component == SerializationComponent.Key,
                s_fallbackRecordName,
                cancellationToken)
            : default;
    }

    private async ValueTask PrepareGuidMigrationAsync(
        Task<GuidResolvedSchema> resolution,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        GuidResolvedSchema resolved = await resolution.ConfigureAwait(false);
        await PrepareMigrationSchemasAsync(
                resolved.SchemaId,
                resolved.Subject!,
                resolved.Schema,
                resolved.WriterSchema,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask PrepareMigrationAsync(
        int schemaId,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        Schema unscopedSchema = await _schemaRegistry.GetSchemaAsync(schemaId, cancellationToken)
            .ConfigureAwait(false);
        if (_subjectNames is { RequiresPreparation: true } subjectNames)
        {
            await subjectNames.PrepareAsync(
                    _schemaRegistry,
                    schemaId,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    s_fallbackRecordName,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        string subject = GetSubjectName(schemaId, unscopedSchema, context);
        Schema scopedSchema = await _schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken)
            .ConfigureAwait(false);
        AvroSchema writerSchema = await AvroSchemaReferenceResolver.ParseAsync(
                _schemaRegistry,
                scopedSchema,
                _config.MaxSchemaDocumentDepth,
                cancellationToken)
            .ConfigureAwait(false);
        await PrepareMigrationSchemasAsync(
                schemaId,
                subject,
                scopedSchema,
                writerSchema,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask PrepareMigrationSchemasAsync(
        int schemaId,
        string subject,
        Schema writerRegistrySchema,
        AvroSchema writerSchema,
        CancellationToken cancellationToken)
    {
        _ = _taggedFieldTransformers.GetResolved(writerRegistrySchema, writerSchema);
        _inlineRuleValidators?.Register(writerRegistrySchema, writerSchema);
        SchemaRegistryMigrationRunner.PreparedTargetEnumerator targets = await _migrationRunner!.PrepareAsync(
                schemaId,
                subject,
                writerRegistrySchema,
                cancellationToken)
            .ConfigureAwait(false);
        await PrepareMigrationSchemaAsync(targets.ReaderSchema.Schema, cancellationToken)
            .ConfigureAwait(false);
        while (targets.MoveNext(out RegisteredSchema target))
        {
            await PrepareMigrationSchemaAsync(target.Schema, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask PrepareMigrationSchemaAsync(
        Schema registrySchema,
        CancellationToken cancellationToken)
    {
        AvroSchema resolved = await AvroSchemaReferenceResolver.ParseAsync(
                _schemaRegistry,
                registrySchema,
                _config.MaxSchemaDocumentDepth,
                cancellationToken)
            .ConfigureAwait(false);
        _ = _taggedFieldTransformers.GetResolved(registrySchema, resolved);
        _inlineRuleValidators?.Register(registrySchema, resolved);
    }

    bool IAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        out T value)
    {
        return TryDeserializeCore(data, context, FindCallerIdentityHeader(context), out value);
    }

    bool IRecordHeaderAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers,
        out T value)
    {
        return TryDeserializeCore(data, context, FindRoutedIdentityHeader(context, in headers), out value);
    }

    private bool TryDeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        out T value)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            value = default!;
            return true;
        }

        string? preparedSubject = null;
        SchemaIdentity identity = default;
        int payloadOffset = 0;
        if (_config.SchemaIdStrategy != SchemaIdDeserializerStrategy.Prefix)
        {
            identity = ReadIdentity(data, identityHeader, out payloadOffset);
            if (identity.SchemaGuid is { } schemaGuid)
            {
                var key = new GuidTopicKey(
                    schemaGuid,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    _subjectNames?.Generation ?? 0);
                if (!HasResolvedGuidSchema(key))
                {
                    value = default!;
                    return false;
                }
            }
            else if (_ruleExecutor is not null
                     && _subjectNames is { RequiresPreparation: true } subjectNames)
            {
                if (!subjectNames.TryGetPreparedSubject(
                        identity.SchemaId!.Value,
                        context.Topic,
                        context.Component == SerializationComponent.Key,
                        out DeserializerSubjectNameCache.PreparedSubject prepared))
                {
                    value = default!;
                    return false;
                }

                preparedSubject = prepared.Subject;
            }
        }
        else if (_ruleExecutor is not null
                 && _subjectNames is { RequiresPreparation: true } prefixSubjectNames
                 && DeserializerSubjectNameCache.TryReadSchemaId(data, out int prefixSchemaId))
        {
            if (!prefixSubjectNames.TryGetPreparedSubject(
                    prefixSchemaId,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    out DeserializerSubjectNameCache.PreparedSubject prepared))
            {
                value = default!;
                return false;
            }

            preparedSubject = prepared.Subject;
        }

        value = _config.SchemaIdStrategy == SchemaIdDeserializerStrategy.Prefix
            ? DeserializeCore(data, context, identityHeader, preparedSubject)
            : DeserializeCore(data, context, identity, payloadOffset, preparedSubject);
        return true;
    }

    /// <summary>
    /// Pre-warms the schema cache for a specific schema ID.
    /// </summary>
    /// <remarks>
    /// Call this method before starting consumption if you know the schema IDs in advance.
    /// This ensures that the synchronous <see cref="Deserialize"/> method never blocks on
    /// Schema Registry calls for the specified schema ID.
    /// </remarks>
    /// <param name="schemaId">The schema ID to warm up.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The parsed Avro schema.</returns>
    public async Task<AvroSchema> WarmupAsync(int schemaId, CancellationToken cancellationToken = default)
    {
        return await GetOrFetchWriterSchemaAsync(schemaId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deserializes data from the input buffer using Avro binary decoding
    /// with Schema Registry wire format.
    /// </summary>
    /// <remarks>
    /// This method uses cached schemas when available. If the schema is not yet cached,
    /// the first call will block while fetching from the Schema Registry. Subsequent calls
    /// for the same schema ID will use the cached value without blocking.
    /// For best performance, use <see cref="WarmupAsync"/> before starting consumption.
    /// </remarks>
    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        return DeserializeCore(data, context, FindCallerIdentityHeader(context), preparedSubject: null);
    }

    T ICallerOwnedHeaderDeserializer<T>.DeserializeCallerOwned(
        ReadOnlyMemory<byte> data,
        SerializationContext context)
    {
        return Deserialize(data, context);
    }

    T IRecordHeaderDeserializer<T>.Deserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        return DeserializeCore(
            data,
            context,
            FindRoutedIdentityHeader(context, in headers),
            preparedSubject: null);
    }

    void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
    {
        if (_config.SchemaIdStrategy == SchemaIdDeserializerStrategy.Prefix)
        {
            return;
        }

        AddHeaderName(names, SchemaIdentityHeaderNames.Key);
        AddHeaderName(names, SchemaIdentityHeaderNames.Value);
    }

    private T DeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        string? preparedSubject)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default!;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out int payloadOffset);
        return DeserializeCore(data, context, identity, payloadOffset, preparedSubject);
    }

    private T DeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        SchemaIdentity identity,
        int payloadOffset,
        string? preparedSubject)
    {
        GuidResolvedSchema? guidSchema = identity.SchemaGuid is { } schemaGuid
            ? GetGuidSchemaCached(schemaGuid, context)
            : null;
        int schemaId = guidSchema?.SchemaId ?? identity.SchemaId!.Value;

        // Get writer schema from registry (cached with lazy initialization)
        AvroSchema writerSchema = guidSchema?.WriterSchema ?? GetWriterSchemaCached(schemaId);

        // Extract Avro payload. Array-backed payloads decode in place; other memory falls back to a pooled copy.
        ReadOnlyMemory<byte> payloadMemory = data[payloadOffset..];
        AvroSchema? migrationReaderSchema = null;
        if (_ruleExecutor is null)
        {
            GetInlineValidator(schemaId, writerSchema)?.Validate(
                payloadMemory, schemaId, _config.ValidationRulesFailFast);
            AvroDeserializationThreadState codecState = AvroCodecThreadStateCache.Deserialization ??= new AvroDeserializationThreadState();
            return ReadAvroPayload(
                payloadMemory,
                writerSchema,
                migrationReaderSchema: null,
                codecState);
        }

        AvroTaggedFieldTransformer.WorkspaceOperation taggedWorkspaceOperation = AvroTaggedFieldTransformerProvider.BeginOperation();
        try
        {
            string subject;
            Schema schema;
            if (guidSchema is not null)
            {
                schemaId = guidSchema.SchemaId;
                subject = guidSchema.Subject!;
                schema = guidSchema.Schema;
            }
            else if (preparedSubject is not null)
            {
                subject = preparedSubject;
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }
            else if (_subjectNames is null)
            {
                subject = SubjectNameResolver.GetTopicSubjectName(
                    context.Topic,
                    context.Component == SerializationComponent.Key);
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }
            else
            {
                Schema unscopedSchema = _schemaRegistry.GetSchemaSync(schemaId, s_schemaRegistryTimeout);
                subject = GetSubjectName(schemaId, unscopedSchema, context);
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }

            if (_migrationRunner is null)
            {
                var ruleContext = SchemaRegistryRuleContext.RentWithTaggedFieldTransformer(
                    context.Topic,
                    context.Component,
                    schemaId,
                    subject,
                    schema,
                    SchemaRegistryPayloadFormat.Avro,
                    _taggedFieldTransformers.Get(schema, writerSchema));
                try
                {
                    if (_inlineRuleValidators is not null &&
                        _ruleExecutor is SchemaRegistryRuleExecutor builtInRuleExecutor)
                    {
                        AvroInlineRuleValidator validator = _inlineRuleValidators.Register(schema, writerSchema);
                        payloadMemory = builtInRuleExecutor.TransformDeserializedEncodingPayload(
                            payloadMemory,
                            ruleContext);
                        if (_config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                        {
                            validator.Validate(
                                payloadMemory,
                                schemaId,
                                _config.ValidationRulesFailFast);
                        }

                        payloadMemory = builtInRuleExecutor.TransformDeserializedDomainPayload(
                            payloadMemory,
                            ruleContext);
                        if (_config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                        {
                            validator.Validate(
                                payloadMemory,
                                schemaId,
                                _config.ValidationRulesFailFast);
                        }
                    }
                    else
                    {
                        payloadMemory = _ruleExecutor.TransformDeserializedPayload(payloadMemory, ruleContext);
                    }
                }
                finally
                {
                    ruleContext.Return();
                }
            }
            else
            {
                _inlineRuleValidators?.Register(schema, writerSchema);
                SchemaRegistryMigrationRunner.MigrationResult migration = _config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules
                    ? _migrationRunner.TransformWithBeforeDomainValidation(
                        payloadMemory,
                        schemaId,
                        subject,
                        schema,
                        context,
                        SchemaRegistryPayloadFormat.Avro,
                        _inlineRuleValidators!,
                        _config.ValidationRulesFailFast,
                        _taggedFieldTransformers)
                    : _migrationRunner.Transform(
                        payloadMemory,
                        schemaId,
                        subject,
                        schema,
                        context,
                        SchemaRegistryPayloadFormat.Avro,
                        _taggedFieldTransformers);
                payloadMemory = migration.Payload;
                writerSchema = _inlineRuleValidators?.GetResolvedSchema(migration.PayloadSchema)
                    ?? GetWriterSchemaCached(migration.PayloadSchemaId);
                _inlineRuleValidators?.Register(migration.PayloadSchema, writerSchema);
                if (_config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                {
                    ((IInlineValidationRuleExecutor)_inlineRuleValidators!).Validate(
                        payloadMemory,
                        migration.PayloadSchemaId,
                        subject,
                        migration.PayloadSchema,
                        _config.ValidationRulesFailFast);
                }

                migrationReaderSchema = _inlineRuleValidators?.GetResolvedSchema(migration.ReaderSchema.Schema)
                    ?? GetWriterSchemaCached(migration.ReaderSchema.Id);
            }

            AvroDeserializationThreadState codecState = AvroCodecThreadStateCache.Deserialization ??= new AvroDeserializationThreadState();
            return ReadAvroPayload(payloadMemory, writerSchema, migrationReaderSchema, codecState);
        }
        finally
        {
            taggedWorkspaceOperation.Dispose();
        }
    }

    private GuidResolvedSchema GetGuidSchemaCached(Guid schemaGuid, SerializationContext context)
    {
        var key = new GuidTopicKey(
            schemaGuid,
            context.Topic,
            context.Component == SerializationComponent.Key,
            _subjectNames?.Generation ?? 0);
        if (!_guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? lazy))
        {
            lazy = _guidSchemaCache.GetOrAdd(
                key,
                static (cacheKey, deserializer) => deserializer.CreateGuidSchemaLazy(cacheKey),
                this);
        }

        Task<GuidResolvedSchema> task = lazy.Value;
        return task.IsCompletedSuccessfully
            ? task.Result
            : task.WaitAsync(s_schemaRegistryTimeout).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private bool HasResolvedGuidSchema(GuidTopicKey key)
    {
        return _guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? lazy)
        && lazy.IsValueCreated
        && lazy.Value.IsCompletedSuccessfully;
    }

    private Task<GuidResolvedSchema> GetGuidSchemaAsync(
        GuidTopicKey key,
        CancellationToken cancellationToken)
    {
        Lazy<Task<GuidResolvedSchema>> lazy = _guidSchemaCache.GetOrAdd(
            key,
            static (cacheKey, deserializer) => deserializer.CreateGuidSchemaLazy(cacheKey),
            this);
        return lazy.Value.WaitAsync(cancellationToken);
    }

    private Lazy<Task<GuidResolvedSchema>> CreateGuidSchemaLazy(GuidTopicKey key)
    {
        return new(() => TaskFaultObserver.Observe(FetchGuidSchemaAsync(key)));
    }

    private async Task<GuidResolvedSchema> FetchGuidSchemaAsync(GuidTopicKey key)
    {
        try
        {
            GuidResolvedSchema resolved = await SchemaRegistryOperationTimeout.ExecuteAsync(
                    cancellationToken => FetchGuidSchemaCoreAsync(key, cancellationToken),
                    s_schemaRegistryTimeout,
                    $"Schema GUID {key.SchemaGuid:D} resolution timed out.")
                .ConfigureAwait(false);
            BoundedSchemaIdentityCache.RecordSuccessfulResolution(
                _guidSchemaCache,
                _guidSchemaEvictionQueue,
                key,
                ref _cachedGuidSchemaCount,
                MaxCachedGuidSchemas);
            return resolved;
        }
        catch
        {
            _guidSchemaCache.TryRemove(key, out _);
            throw;
        }
    }

    private async Task<GuidResolvedSchema> FetchGuidSchemaCoreAsync(
        GuidTopicKey key,
        CancellationToken cancellationToken)
    {
        Schema unscopedSchema = await _schemaRegistry.GetSchemaByGuidAsync(
                key.SchemaGuid.ToString("D"),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (unscopedSchema.SchemaType != SchemaType.Avro)
        {
            throw new InvalidOperationException(
                $"Schema with GUID {key.SchemaGuid:D} is not an Avro schema. Type: {unscopedSchema.SchemaType}");
        }

        if (_ruleExecutor is null && _migrationRunner is null)
        {
            global::Avro.SchemaNames? unscopedNames = unscopedSchema.References is { Count: > 0 }
                ? await AvroSchemaReferenceResolver.ResolveAsync(
                        _schemaRegistry,
                        unscopedSchema,
                        _config.MaxSchemaDocumentDepth,
                        cancellationToken)
                    .ConfigureAwait(false)
                : null;
            AvroSchema unscopedWriterSchema = unscopedNames is null
                ? AvroSchemaParser.Parse(unscopedSchema.SchemaString, _config.MaxSchemaDocumentDepth)
                : AvroSchemaParser.Parse(unscopedSchema.SchemaString, unscopedNames, _config.MaxSchemaDocumentDepth);
            return new GuidResolvedSchema(
                Interlocked.Decrement(ref _nextGuidSchemaId),
                null,
                unscopedSchema,
                unscopedWriterSchema);
        }

        string subject = _subjectNames is null
            ? SubjectNameResolver.GetTopicSubjectName(key.Topic, key.IsKey)
            : await _subjectNames.ResolveSubjectNameAsync(
                    unscopedSchema,
                    key.Topic,
                    key.IsKey,
                    s_fallbackRecordName,
                    cancellationToken)
                .ConfigureAwait(false);
        RegisteredSchema registered = await _schemaRegistry.LookupSchemaAsync(
                subject,
                unscopedSchema,
                ignoreDeletedSchemas: true,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!Guid.TryParse(registered.Guid, out Guid registeredGuid) || registeredGuid != key.SchemaGuid)
        {
            throw new InvalidDataException(
                $"Schema Registry returned a conflicting GUID for subject '{subject}'.");
        }

        global::Avro.SchemaNames? names = registered.Schema.References is { Count: > 0 }
            ? await AvroSchemaReferenceResolver.ResolveAsync(
                    _schemaRegistry,
                    registered.Schema,
                    _config.MaxSchemaDocumentDepth,
                    cancellationToken)
                .ConfigureAwait(false)
            : null;
        AvroSchema writerSchema = names is null
            ? AvroSchemaParser.Parse(registered.Schema.SchemaString, _config.MaxSchemaDocumentDepth)
            : AvroSchemaParser.Parse(registered.Schema.SchemaString, names, _config.MaxSchemaDocumentDepth);
        var resolved = new GuidResolvedSchema(
            registered.Id,
            subject,
            registered.Schema,
            writerSchema);
        return resolved;
    }

    private static void AddHeaderName(List<string> names, string name)
    {
        if (!names.Contains(name))
        {
            names.Add(name);
        }
    }

    private static string GetIdentityHeaderName(SerializationComponent component)
    {
        return component switch
        {
            SerializationComponent.Key => SchemaIdentityHeaderNames.Key,
            SerializationComponent.Value => SchemaIdentityHeaderNames.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(component), component, "Unknown serialization component.")
        };
    }

    private Header? FindCallerIdentityHeader(SerializationContext context)
    {
        if (_config.SchemaIdStrategy == SchemaIdDeserializerStrategy.Prefix
            || context.Headers is not { } headers)
        {
            return null;
        }

        return headers.TryGetLastSchemaIdentity(context.Component, out Header header)
            ? header
            : null;
    }

    private Header? FindRoutedIdentityHeader(
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        return _config.SchemaIdStrategy != SchemaIdDeserializerStrategy.Prefix
        && headers.TryGetLast(GetIdentityHeaderName(context.Component), out Header header)
            ? header
            : null;
    }

    private SchemaIdentity ReadIdentity(
        ReadOnlyMemory<byte> data,
        Header? identityHeader,
        out int payloadOffset)
    {
        SchemaIdentity identity = SchemaIdentityFraming.Read(
            data.Span,
            identityHeader,
            _config.SchemaIdStrategy,
            out payloadOffset,
            out ReadOnlyMemory<byte> trailingHeaderData);
        if (!trailingHeaderData.IsEmpty)
        {
            throw new InvalidDataException("Avro schema identity headers cannot contain trailing data.");
        }

        return identity;
    }

    private readonly record struct GuidTopicKey(
        Guid SchemaGuid,
        string Topic,
        bool IsKey,
        int SubjectGeneration);

    private sealed record GuidResolvedSchema(
        int SchemaId,
        string? Subject,
        Schema Schema,
        AvroSchema WriterSchema);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal AvroInlineRuleValidator? GetInlineValidator(int schemaId, AvroSchema writerSchema)
    {
        if (_inlineRuleValidators is null)
        {
            return null;
        }

        long cached = Volatile.Read(ref _lastInlineValidationDecision);
        if (cached >= 0 && (int)(uint)(cached >> 1) == schemaId && (cached & 1) == 0)
        {
            return null;
        }

        AvroInlineRuleValidator validator = _inlineRuleValidators.Get(writerSchema);
        bool hasRules = validator.HasAnyRules;
        Volatile.Write(
            ref _lastInlineValidationDecision,
            ((long)(uint)schemaId << 1) | (hasRules ? 1L : 0L));
        return hasRules ? validator : null;
    }

    private string GetSubjectName(int schemaId, Schema schema, SerializationContext context)
    {
        bool isKey = context.Component == SerializationComponent.Key;
        return _subjectNames?.GetSubjectName(
                schemaId,
                schema,
                context.Topic,
                isKey,
                s_fallbackRecordName)
            ?? SubjectNameResolver.GetTopicSubjectName(context.Topic, isKey);
    }

    private T ReadAvroPayload(
        ReadOnlyMemory<byte> payloadMemory,
        AvroSchema writerSchema,
        AvroSchema? migrationReaderSchema,
        AvroDeserializationThreadState codecState)
    {
        PooledMemoryStream memoryStream = codecState.Stream;

        if (MemoryMarshal.TryGetArray(payloadMemory, out ArraySegment<byte> segment) && segment.Array is not null)
        {
            memoryStream.Reset(segment.Array, segment.Offset, segment.Count);
            try
            {
                return ReadAvroValue(writerSchema, migrationReaderSchema, codecState.Decoder);
            }
            finally
            {
                memoryStream.DetachBuffer();
            }
        }

        ReadOnlySpan<byte> payload = payloadMemory.Span;
        byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(payload.Length);
        try
        {
            payload.CopyTo(rentedBuffer);
            memoryStream.Reset(rentedBuffer, payload.Length);

            return ReadAvroValue(writerSchema, migrationReaderSchema, codecState.Decoder);
        }
        finally
        {
            memoryStream.DetachBuffer();
            ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    private T ReadAvroValue(
        AvroSchema writerSchema,
        AvroSchema? migrationReaderSchema,
        BinaryDecoder decoder)
    {
        if (typeof(T) == typeof(GenericRecord))
        {
            AvroSchema readerSchema = migrationReaderSchema ?? _readerSchema ?? writerSchema;
            var key = new AvroSchemaPair(writerSchema, readerSchema);
            if (!_genericReaders.TryGetValue(key, out GenericDatumReader<GenericRecord>? reader))
            {
                reader = GetOrAddDatumReader(
                    _genericReaders,
                    _genericReaderEvictionQueue,
                    ref _cachedGenericReaderCount,
                    key,
                    static pair => new GenericDatumReader<GenericRecord>(pair.WriterSchema, pair.ReaderSchema));
            }

            GenericRecord result = reader.Read(default!, decoder);
            return (T)(object)result;
        }

        if (typeof(ISpecificRecord).IsAssignableFrom(typeof(T)))
        {
            AvroSchema readerSchema = _readerSchema ?? throw new InvalidOperationException(
                $"Specific Avro type {typeof(T)} does not expose a static _SCHEMA field.");
            if (migrationReaderSchema is not null &&
                !_validatedSpecificMigrationSchemas.TryGetValue(migrationReaderSchema, out _))
            {
                if (!readerSchema.CanRead(migrationReaderSchema))
                {
                    throw new InvalidOperationException(
                        $"The latest Schema Registry schema is incompatible with specific Avro type {typeof(T)}.");
                }

                _validatedSpecificMigrationSchemas.TryAdd(migrationReaderSchema, 0);
            }

            var key = new AvroSchemaPair(writerSchema, readerSchema);
            if (!_specificReaders.TryGetValue(key, out SpecificDatumReader<T>? reader))
            {
                reader = GetOrAddDatumReader(
                    _specificReaders,
                    _specificReaderEvictionQueue,
                    ref _cachedSpecificReaderCount,
                    key,
                    static pair => new SpecificDatumReader<T>(pair.WriterSchema, pair.ReaderSchema));
            }

            return reader.Read(default!, decoder);
        }

        throw new InvalidOperationException(
            $"Type {typeof(T)} is not supported. Must be ISpecificRecord or GenericRecord.");
    }

    private static TReader GetOrAddDatumReader<TReader>(
        ConcurrentDictionary<AvroSchemaPair, TReader> readers,
        ConcurrentQueue<KeyValuePair<AvroSchemaPair, TReader>> evictionQueue,
        ref int cachedCount,
        AvroSchemaPair key,
        Func<AvroSchemaPair, TReader> factory)
        where TReader : class
    {
        if (readers.TryGetValue(key, out TReader? cached))
        {
            return cached;
        }

        TReader reader = factory(key);
        while (!readers.TryAdd(key, reader))
        {
            if (readers.TryGetValue(key, out cached))
            {
                return cached;
            }
        }

        // Only the winning insertion records eviction work. Keep the exact reader instance
        // so an eviction cannot remove a replacement inserted concurrently for the same pair.
        Interlocked.Increment(ref cachedCount);
        evictionQueue.Enqueue(new KeyValuePair<AvroSchemaPair, TReader>(key, reader));
        while (Volatile.Read(ref cachedCount) > MaxCachedDatumReaders
               && evictionQueue.TryDequeue(out KeyValuePair<AvroSchemaPair, TReader> oldest))
        {
            if (((ICollection<KeyValuePair<AvroSchemaPair, TReader>>)readers).Remove(oldest))
            {
                Interlocked.Decrement(ref cachedCount);
            }
        }

        return reader;
    }

    private AvroSchema GetWriterSchemaCached(int schemaId)
    {
        Lazy<Task<AvroSchema>> lazyTask = GetOrAddWriterSchemaLazy(schemaId);

        // If the task is already completed, this returns immediately without blocking.
        // If this is the first access, it will block waiting for the schema fetch.
        // The Lazy ensures that only ONE thread ever blocks for a given schema ID.
        Task<AvroSchema> task = lazyTask.Value;

        if (task.IsCompletedSuccessfully)
        {
            // Fast path: schema already cached, no blocking
            return task.Result;
        }

        // Slow path: first fetch or concurrent access during first fetch.
        // This blocks the calling thread, but only happens once per schema ID.
        // Add timeout to prevent indefinite hanging.
        return task.WaitAsync(s_schemaRegistryTimeout).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private async Task<AvroSchema> GetOrFetchWriterSchemaAsync(int schemaId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Lazy<Task<AvroSchema>> lazyTask = GetOrAddWriterSchemaLazy(schemaId);

        return await lazyTask.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Lazy<Task<AvroSchema>> GetOrAddWriterSchemaLazy(int schemaId)
    {
        if (_schemaCache.TryGetValue(schemaId, out Lazy<Task<AvroSchema>>? cached))
        {
            return cached;
        }

        return _schemaCache.GetOrAdd(
            schemaId,
            static (id, deserializer) => deserializer.CreateWriterSchemaLazy(id),
            this);
    }

    private Lazy<Task<AvroSchema>> CreateWriterSchemaLazy(int schemaId)
    {
        return new(() => TaskFaultObserver.Observe(FetchWriterSchemaAsync(schemaId)));
    }

    private async Task<AvroSchema> FetchWriterSchemaAsync(int schemaId)
    {
        try
        {
            Schema registrySchema = await _schemaRegistry.GetSchemaAsync(schemaId, CancellationToken.None)
                .ConfigureAwait(false);

            if (registrySchema.SchemaType != SchemaType.Avro)
            {
                throw new InvalidOperationException(
                    $"Schema with ID {schemaId} is not an Avro schema. Type: {registrySchema.SchemaType}");
            }

            return await Poco.AvroSchemaReferenceResolver.ParseAsync(
                    _schemaRegistry,
                    registrySchema,
                    _config.MaxSchemaDocumentDepth,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            _schemaCache.TryRemove(schemaId, out _);
            throw;
        }
    }

    private AvroSchema? GetReaderSchema()
    {
        // If custom reader schema is provided, parse and use it
        if (!string.IsNullOrEmpty(_config.ReaderSchema))
        {
            return AvroSchemaParser.Parse(_config.ReaderSchema, _config.MaxSchemaDocumentDepth);
        }

        // For specific records, try to get schema from type
        if (!typeof(ISpecificRecord).IsAssignableFrom(typeof(T)))
        {
            return null;
        }

        // Avro generated classes have a static _SCHEMA field (cached lookup)
        System.Reflection.FieldInfo? schemaField = AvroSchemaFieldCache.GetSchemaField(typeof(T));

        if (schemaField?.GetValue(null) is AvroSchema schema)
        {
            return schema;
        }

        return null;
    }

    /// <summary>
    /// Disposes the deserializer and optionally the underlying Schema Registry client.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
