using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;
using AvroSchema = global::Avro.Schema;

namespace Dekaf.SchemaRegistry.Avro.Poco;

/// <summary>Schema Registry deserializer backed by a generated POCO Avro codec.</summary>
public sealed class AvroPocoSchemaRegistryDeserializer<T, TCodec>
    : IDeserializer<T>, IAsyncDeserializerPreparer<T>, IRecordHeaderAsyncDeserializerPreparer<T>,
      IRecordHeaderDeserializer<T>, ICallerOwnedHeaderDeserializer<T>, IRecordHeaderRoutingProvider,
      IAsyncDisposable
    where TCodec : struct, IAvroPocoCodec<T>
{
    private const int MaxAssociatedNameInvalidationRetries = 4;
    private const int GeneratedSubjectCacheSchemaId = 0;
    private const int MaxCachedPreparedRuleStates = 1024;
    private const int MaxCachedGuidSchemas = 1024;
    internal const int MaxCachedPlans = 256;
    private static readonly TimeSpan s_registryTimeout = TimeSpan.FromSeconds(30);

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly AvroDeserializerConfig _config;
    private readonly bool _ownsClient;
    private readonly ConcurrentDictionary<int, AvroPocoReaderPlan> _plans = new();
    private readonly ConcurrentDictionary<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>> _guidSchemaCache = new();
    private readonly ConcurrentQueue<KeyValuePair<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>>>
        _guidSchemaEvictionQueue = new();
    private int _cachedGuidSchemaCount;
    private readonly ConcurrentDictionary<int, PlanEntry> _inFlightPlans = new();
    private readonly ConcurrentQueue<KeyValuePair<int, AvroPocoReaderPlan>> _planEvictionQueue = new();
    private readonly ConcurrentDictionary<PreparedRuleKey, PreparedRuleState> _preparedRuleStates = new();
    private readonly ConcurrentQueue<PreparedRuleKey> _preparedRuleStateEvictionQueue = new();
    private readonly AvroTaggedFieldTransformerProvider _taggedFieldTransformers;
    private readonly SchemaRegistryMigrationRunner? _migrationRunner;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private readonly DeserializerSubjectNameCache? _subjectNames;
    private readonly bool _canUseSynchronousRuleCache;
    private readonly AvroInlineRuleValidatorProvider? _inlineRuleValidators;
    private PreparedRuleState? _lastPreparedRuleState;
    private long _lastInlineValidationDecision = -1;
    private int _cachedPlanCount;
    private int _cachedPreparedRuleStateCount;
    private int _nextGuidPlanId;

    internal int CachedPlanCount => Volatile.Read(ref _cachedPlanCount);
    internal long LastInlineValidationDecision => Volatile.Read(ref _lastInlineValidationDecision);

    /// <summary>Creates a generated POCO Avro deserializer.</summary>
    /// <remarks>
    /// In trimmed and NativeAOT apps, <see cref="AvroDeserializerConfig.RuleExecutor"/>,
    /// <see cref="AvroDeserializerConfig.ValidationRulesExecution"/> and
    /// <see cref="AvroDeserializerConfig.UseLatestVersion"/> (migrations) are not supported: rule processing
    /// parses schemas with Apache.Avro, which uses Newtonsoft.Json reflection. Without them the deserializer reaches no
    /// Apache.Avro code and publishes without trim or AOT warnings.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// Rules, inline validation or migrations are configured in a trimmed or NativeAOT app (see <c>DekafAvroPocoRulesSupport</c>).
    /// </exception>
    public AvroPocoSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        AvroDeserializerConfig? config = null,
        bool ownsClient = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _config = config ?? new AvroDeserializerConfig();
        ArgumentOutOfRangeException.ThrowIfLessThan(_config.MaxSchemaDocumentDepth, 1);
        if (_config.SchemaIdStrategy is not (
            SchemaIdDeserializerStrategy.Dual
            or SchemaIdDeserializerStrategy.Prefix
            or SchemaIdDeserializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(
                nameof(config),
                _config.SchemaIdStrategy,
                "Unknown schema identity strategy.");
        }

        _ownsClient = ownsClient;
        if (!string.IsNullOrEmpty(_config.ReaderSchema))
        {
            throw new ArgumentException(
                "Generated POCO codecs define their reader schema at compile time; ReaderSchema cannot be overridden.",
                nameof(config));
        }

        if (AvroPocoRuleSupport.IsSupported)
        {
            _taggedFieldTransformers = new AvroTaggedFieldTransformerProvider(_config.MaxSchemaDocumentDepth);
            _ruleExecutor = _config.RuleExecutor;
            _inlineRuleValidators = AvroValidationConfiguration.Create(
                schemaRegistry,
                _config.ValidationRulesExecution,
                _config.RuleExecutor,
                _config.MaxSchemaDocumentDepth);
            if (_config.UseLatestVersion)
            {
                (_migrationRunner, _ruleExecutor) = SchemaRegistryMigrationRunner.Create(
                    schemaRegistry,
                    _config.RuleExecutor,
                    s_registryTimeout);
            }
        }
        else
        {
            AvroPocoRuleSupport.ThrowIfConfigured(
                _config.RuleExecutor,
                _config.ValidationRulesExecution,
                _config.UseLatestVersion);
            _taggedFieldTransformers = null!;
        }

        if (_ruleExecutor is not null
            || _config.SchemaIdStrategy is not SchemaIdDeserializerStrategy.Prefix)
        {
            _subjectNames = DeserializerSubjectNameCache.Create(
                schemaRegistry,
                _config.SubjectNameStrategy,
                _config.CustomSubjectNameStrategy,
                _config.AsyncSubjectNameStrategy,
                _config.UseLegacySubjectNames,
                _config.MaxSchemaDocumentDepth);
        }

        _canUseSynchronousRuleCache = _migrationRunner is null && schemaRegistry is ISchemaRegistryCache;
    }

    /// <summary>Prepares a writer schema ID and its evolution plan.</summary>
    public async Task WarmupAsync(int schemaId, CancellationToken cancellationToken = default)
    {
        _ = await GetPlanAsync(schemaId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Prepares a writer schema ID and subject-scoped rule state.</summary>
    public async Task WarmupAsync(
        int schemaId,
        SerializationContext context,
        CancellationToken cancellationToken = default)
    {
        // Trimmed and NativeAOT publishes compile the feature check as false, removing the Apache.Avro rule paths below.
        if (!AvroPocoRuleSupport.IsSupported || _ruleExecutor is null)
        {
            await WarmupAsync(schemaId, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool isKey = context.Component == SerializationComponent.Key;
        if (_subjectNames is { RequiresPreparation: true })
        {
            await PrepareSubjectAndRulesAsync(schemaId, context, isKey, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var preparedSubject = new DeserializerSubjectNameCache.PreparedSubject(
            GetSubjectName(context.Topic, isKey),
            Generation: 0,
            State: null);
        _ = await PrepareRulesAsync(
                schemaId,
                preparedSubject,
                new PreparedRuleKey(schemaId, context.Topic, isKey),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Prepares a GUID-framed writer schema, its topic/component subject, and its evolution plan.
    /// Call this before <c>ConsumeBatchAsync</c>, whose records are deserialized synchronously.
    /// </summary>
    public async Task WarmupAsync(
        Guid schemaGuid,
        SerializationContext context,
        CancellationToken cancellationToken = default)
    {
        await PrepareGuidAsync(
                new GuidTopicKey(
                    schemaGuid,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    _subjectNames?.Generation ?? 0),
                context,
                cancellationToken)
            .ConfigureAwait(false);
    }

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

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out _);
        if (identity.SchemaGuid is { } schemaGuid)
        {
            return PrepareGuidAsync(
                new GuidTopicKey(
                    schemaGuid,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    _subjectNames?.Generation ?? 0),
                context,
                cancellationToken);
        }

        return PrepareSchemaIdAsync(identity.SchemaId!.Value, context, cancellationToken);
    }

    private ValueTask PrepareSchemaIdAsync(
        int schemaId,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        if (!AvroPocoRuleSupport.IsSupported || _ruleExecutor is null)
        {
            return TryGetCachedPlan(schemaId, out _)
                ? default
                : PreparePlanAsync(schemaId, cancellationToken);
        }

        bool isKey = context.Component == SerializationComponent.Key;
        DeserializerSubjectNameCache.PreparedSubject preparedSubject;
        if (_subjectNames is { RequiresPreparation: true } subjectNames)
        {
            if (!subjectNames.TryGetPreparedSubject(
                    GeneratedSubjectCacheSchemaId,
                    context.Topic,
                    isKey,
                    out preparedSubject))
            {
                return PrepareSubjectAndRulesAsync(schemaId, context, isKey, cancellationToken);
            }
        }
        else
        {
            preparedSubject = new DeserializerSubjectNameCache.PreparedSubject(
                GetSubjectName(context.Topic, isKey),
                Generation: 0,
                State: null);
        }

        var preparedKey = new PreparedRuleKey(schemaId, context.Topic, isKey);
        if (TryGetCachedPlan(schemaId, out _) &&
            TryGetPreparedRuleState(preparedKey, preparedSubject.Generation, out PreparedRuleState preparedState))
        {
            return _migrationRunner is null
                ? default
                : RefreshMigrationTargetsAsync(
                    schemaId,
                    preparedState,
                    cancellationToken);
        }

        return PrepareRulesWithRefreshAsync(
            schemaId,
            context,
            isKey,
            preparedKey,
            preparedSubject,
            cancellationToken);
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

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out int payloadOffset);
        int schemaId;
        if (identity.SchemaGuid is { } schemaGuid)
        {
            var key = new GuidTopicKey(
                schemaGuid,
                context.Topic,
                context.Component == SerializationComponent.Key,
                _subjectNames?.Generation ?? 0);
            if (!_guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? guidResolution)
                || !guidResolution.IsValueCreated
                || !guidResolution.Value.IsCompletedSuccessfully)
            {
                value = default!;
                return false;
            }

            schemaId = guidResolution.Value.Result.SchemaId;
        }
        else
        {
            schemaId = identity.SchemaId!.Value;
        }

        if (!TryGetCachedPlan(schemaId, out AvroPocoReaderPlan plan))
        {
            value = default!;
            return false;
        }

        if (AvroPocoRuleSupport.IsSupported && _ruleExecutor is not null)
        {
            bool isKey = context.Component == SerializationComponent.Key;
            int subjectGeneration = 0;
            if (_subjectNames is { RequiresPreparation: true } subjectNames)
            {
                if (!subjectNames.TryGetPreparedSubject(
                        GeneratedSubjectCacheSchemaId,
                        context.Topic,
                        isKey,
                        out DeserializerSubjectNameCache.PreparedSubject preparedSubject))
                {
                    value = default!;
                    return false;
                }

                subjectGeneration = preparedSubject.Generation;
            }

            PreparedRuleState? preparedState = Volatile.Read(ref _lastPreparedRuleState);
            if (preparedState is null ||
                !preparedState.Matches(schemaId, context.Topic, isKey, subjectGeneration))
            {
                if (!_preparedRuleStates.TryGetValue(
                        new PreparedRuleKey(schemaId, context.Topic, isKey),
                        out preparedState) ||
                    preparedState.Generation != subjectGeneration)
                {
                    value = default!;
                    return false;
                }

                Volatile.Write(ref _lastPreparedRuleState, preparedState);
            }

            if (_migrationRunner is not null &&
                !_migrationRunner.TryUsePreparedPlan(schemaId, preparedState.Subject, preparedState.Schema))
            {
                value = default!;
                return false;
            }

            value = DeserializePreparedWithRules(
                data[payloadOffset..],
                schemaId,
                context,
                preparedState.Subject,
                preparedState.Schema,
                plan);
            return true;
        }

        ReadOnlyMemory<byte> payload = data[payloadOffset..];
        GetInlineValidator(schemaId, plan)?.Validate(
            payload, schemaId, _config.ValidationRulesFailFast);
        var reader = new AvroValueReader(payload.Span);
        value = TCodec.Read(ref reader, plan);
        return true;
    }

    private async ValueTask PrepareSubjectAndRulesAsync(
        int schemaId,
        SerializationContext context,
        bool isKey,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaxAssociatedNameInvalidationRetries; attempt++)
        {
            await _subjectNames!.PrepareAsync(
                    _schemaRegistry,
                    schemaId,
                    context.Topic,
                    isKey,
                    TCodec.FullName,
                    cancellationToken,
                    cacheSchemaId: GeneratedSubjectCacheSchemaId)
                .ConfigureAwait(false);
            if (!_subjectNames.TryGetPreparedSubject(
                    GeneratedSubjectCacheSchemaId,
                    context.Topic,
                    isKey,
                    out DeserializerSubjectNameCache.PreparedSubject preparedSubject))
            {
                continue;
            }

            if (await PrepareRulesAsync(
                    schemaId,
                    preparedSubject,
                    new PreparedRuleKey(schemaId, context.Topic, isKey),
                    cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing generated Avro rules.");
    }

    private async ValueTask PrepareRulesWithRefreshAsync(
        int schemaId,
        SerializationContext context,
        bool isKey,
        PreparedRuleKey preparedKey,
        DeserializerSubjectNameCache.PreparedSubject preparedSubject,
        CancellationToken cancellationToken)
    {
        if (await PrepareRulesAsync(
                schemaId,
                preparedSubject,
                preparedKey,
                cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await PrepareSubjectAndRulesAsync(schemaId, context, isKey, cancellationToken)
            .ConfigureAwait(false);
    }
    private bool TryGetCachedPlan(int schemaId, out AvroPocoReaderPlan plan)
    {
        if (_plans.TryGetValue(schemaId, out plan!))
        {
            return true;
        }

        if (_schemaRegistry is ISchemaRegistryCache cache &&
            cache.TryGetCachedSchema(schemaId, out Schema schema) &&
            schema.References is not { Count: > 0 })
        {
            plan = BuildPlan(schemaId, schema);
            CacheSuccessfulPlan(schemaId, plan);
            return true;
        }

        plan = null!;
        return false;
    }

    /// <inheritdoc />
    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        return DeserializeCore(data, context, FindCallerIdentityHeader(context));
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
        return DeserializeCore(data, context, FindRoutedIdentityHeader(context, in headers));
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
        Header? identityHeader)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default!;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out int payloadOffset);
        int schemaId = identity.SchemaId ?? GetResolvedGuidSchemaId(
            new GuidTopicKey(
                identity.SchemaGuid!.Value,
                context.Topic,
                context.Component == SerializationComponent.Key,
                _subjectNames?.Generation ?? 0));
        ReadOnlyMemory<byte> payload = data[payloadOffset..];
        // The JIT folds the feature check away; trimmed and NativeAOT publishes fold it, removing the rule paths below.
        if (!AvroPocoRuleSupport.IsSupported ||
            (_ruleExecutor is null && _inlineRuleValidators is null))
        {
            var directReader = new AvroValueReader(payload.Span);
            return TCodec.Read(ref directReader, GetPlanCached(schemaId));
        }

        if (_ruleExecutor is null)
        {
            AvroPocoReaderPlan directPlan = GetPlanCached(schemaId);
            GetInlineValidator(schemaId, directPlan)?.Validate(
                payload, schemaId, _config.ValidationRulesFailFast);
            var directReader = new AvroValueReader(payload.Span);
            return TCodec.Read(ref directReader, directPlan);
        }

        if (_canUseSynchronousRuleCache)
        {
            return DeserializeWithRules(payload, schemaId, context);
        }

        return DeserializeWithPreparedRulesOrFallback(payload, schemaId, context);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AvroInlineRuleValidator? GetInlineValidator(int schemaId, AvroPocoReaderPlan plan)
    {
        if (!AvroPocoRuleSupport.IsSupported || _inlineRuleValidators is null)
        {
            return null;
        }

        long cached = Volatile.Read(ref _lastInlineValidationDecision);
        if (cached >= 0 && (int)(uint)(cached >> 1) == schemaId && (cached & 1) == 0)
        {
            return null;
        }

        AvroInlineRuleValidator validator = _inlineRuleValidators.Get(GetValidationSchema(schemaId, plan));
        bool hasRules = validator.HasAnyRules;
        Volatile.Write(
            ref _lastInlineValidationDecision,
            ((long)(uint)schemaId << 1) | (hasRules ? 1L : 0L));
        return hasRules ? validator : null;
    }

    private T DeserializeWithPreparedRulesOrFallback(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        SerializationContext context)
    {
        bool isKey = context.Component == SerializationComponent.Key;
        if (TryGetSubjectGeneration(context.Topic, isKey, out int subjectGeneration) &&
            TryGetPreparedRuleState(
                new PreparedRuleKey(schemaId, context.Topic, isKey),
                subjectGeneration,
                out PreparedRuleState preparedState) &&
            (_migrationRunner is null ||
             _migrationRunner.TryUsePreparedPlan(schemaId, preparedState.Subject, preparedState.Schema)))
        {
            return DeserializePreparedWithRules(
                payload,
                schemaId,
                context,
                preparedState.Subject,
                preparedState.Schema,
                preparedState.Plan);
        }

        return DeserializeWithRules(payload, schemaId, context);
    }

    private T DeserializeWithRules(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        SerializationContext context)
    {
        string subject = GetSubjectName(
            context.Topic,
            context.Component == SerializationComponent.Key);
        Schema scopedSchema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_registryTimeout);
        if (_migrationRunner is not null)
        {
            return DeserializeWithMigration(
                payload,
                schemaId,
                subject,
                scopedSchema,
                context);
        }

        AvroPocoReaderPlan plan = GetOrBuildPlanCached(schemaId, scopedSchema);
        if (scopedSchema.RuleSet is not null)
        {
            return DeserializeWithTaggedRules(payload, schemaId, subject, scopedSchema, context, plan);
        }

        var ruleContext = SchemaRegistryRuleContext.Rent(
            context.Topic,
            context.Component,
            schemaId,
            subject,
            scopedSchema,
            SchemaRegistryPayloadFormat.Avro);
        try
        {
            payload = TransformDeserializedPayload(
                payload,
                schemaId,
                scopedSchema,
                plan,
                ruleContext);
        }
        finally
        {
            ruleContext.Return();
        }

        var reader = new AvroValueReader(payload.Span);
        return TCodec.Read(ref reader, plan);
    }

    // Keep the direct and prepared bodies separate: a shared forwarding helper regresses this hot path.
    private T DeserializePreparedWithRules(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        SerializationContext context,
        string subject,
        Schema scopedSchema,
        AvroPocoReaderPlan plan)
    {
        if (_migrationRunner is not null)
        {
            return DeserializeWithMigration(
                payload,
                schemaId,
                subject,
                scopedSchema,
                context,
                skipLatestRefresh: true);
        }

        if (scopedSchema.RuleSet is not null)
        {
            return DeserializeWithTaggedRules(payload, schemaId, subject, scopedSchema, context, plan);
        }

        var ruleContext = SchemaRegistryRuleContext.Rent(
            context.Topic,
            context.Component,
            schemaId,
            subject,
            scopedSchema,
            SchemaRegistryPayloadFormat.Avro);
        try
        {
            payload = TransformDeserializedPayload(
                payload,
                schemaId,
                scopedSchema,
                plan,
                ruleContext);
        }
        finally
        {
            ruleContext.Return();
        }

        var reader = new AvroValueReader(payload.Span);
        return TCodec.Read(ref reader, plan);
    }

    private T DeserializeWithTaggedRules(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        string subject,
        Schema scopedSchema,
        SerializationContext context,
        AvroPocoReaderPlan plan)
    {
        AvroTaggedFieldTransformer.WorkspaceOperation taggedWorkspaceOperation = AvroTaggedFieldTransformerProvider.BeginOperation();
        try
        {
            var ruleContext = SchemaRegistryRuleContext.RentWithTaggedFieldTransformer(
                context.Topic,
                context.Component,
                schemaId,
                subject,
                scopedSchema,
                SchemaRegistryPayloadFormat.Avro,
                _taggedFieldTransformers.Get(scopedSchema));
            try
            {
                payload = TransformDeserializedPayload(
                    payload,
                    schemaId,
                    scopedSchema,
                    plan,
                    ruleContext);
            }
            finally
            {
                ruleContext.Return();
            }

            var reader = new AvroValueReader(payload.Span);
            return TCodec.Read(ref reader, plan);
        }
        finally
        {
            taggedWorkspaceOperation.Dispose();
        }
    }

    private T DeserializeWithMigration(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        string subject,
        Schema scopedSchema,
        SerializationContext context,
        bool skipLatestRefresh = false)
    {
        AvroTaggedFieldTransformer.WorkspaceOperation taggedWorkspaceOperation = AvroTaggedFieldTransformerProvider.BeginOperation();
        try
        {
            if (_inlineRuleValidators is not null)
            {
                AvroPocoReaderPlan writerPlan = GetOrBuildPlanCached(schemaId, scopedSchema);
                _inlineRuleValidators.Register(
                    scopedSchema,
                    GetRuleSchema(scopedSchema, writerPlan));
            }

            SchemaRegistryMigrationRunner.MigrationResult migration = _config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules
                ? _migrationRunner!.TransformWithBeforeDomainValidation(
                    payload,
                    schemaId,
                    subject,
                    scopedSchema,
                    context,
                    SchemaRegistryPayloadFormat.Avro,
                    _inlineRuleValidators!,
                    _config.ValidationRulesFailFast,
                    _taggedFieldTransformers,
                    skipLatestRefresh)
                : _migrationRunner!.Transform(
                    payload,
                    schemaId,
                    subject,
                    scopedSchema,
                    context,
                    SchemaRegistryPayloadFormat.Avro,
                    _taggedFieldTransformers,
                    skipLatestRefresh);
            var preparedKey = new PreparedRuleKey(
                schemaId,
                context.Topic,
                context.Component == SerializationComponent.Key);
            AvroPocoReaderPlan plan = skipLatestRefresh &&
                       TryGetSubjectGeneration(
                           context.Topic,
                           context.Component == SerializationComponent.Key,
                           out int subjectGeneration) &&
                       TryGetPreparedRuleState(preparedKey, subjectGeneration, out PreparedRuleState preparedState) &&
                       preparedState.TryGetPlan(migration.PayloadSchemaId, out AvroPocoReaderPlan preparedPlan)
                ? preparedPlan
                : GetOrBuildPlanCached(migration.PayloadSchemaId, migration.PayloadSchema);
            if (_inlineRuleValidators is not null)
            {
                AvroSchema validationSchema = GetRuleSchema(migration.PayloadSchema, plan);
                _inlineRuleValidators.Register(migration.PayloadSchema, validationSchema);
                if (_config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                {
                    ((IInlineValidationRuleExecutor)_inlineRuleValidators).Validate(
                        migration.Payload,
                        migration.PayloadSchemaId,
                        subject,
                        migration.PayloadSchema,
                        _config.ValidationRulesFailFast);
                }
            }

            var reader = new AvroValueReader(migration.Payload.Span);
            return TCodec.Read(ref reader, plan);
        }
        finally
        {
            taggedWorkspaceOperation.Dispose();
        }
    }

    private ReadOnlyMemory<byte> TransformDeserializedPayload(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        Schema scopedSchema,
        AvroPocoReaderPlan plan,
        SchemaRegistryRuleContext context)
    {
        if (_inlineRuleValidators is null ||
            _ruleExecutor is not SchemaRegistryRuleExecutor ruleExecutor)
        {
            return _ruleExecutor!.TransformDeserializedPayload(payload, context);
        }

        AvroInlineRuleValidator validator = _inlineRuleValidators.Register(
            scopedSchema,
            GetRuleSchema(scopedSchema, plan));
        payload = ruleExecutor.TransformDeserializedEncodingPayload(payload, context);
        if (_config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
        {
            validator.Validate(payload, schemaId, _config.ValidationRulesFailFast);
        }

        payload = ruleExecutor.TransformDeserializedDomainPayload(payload, context);
        if (_config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
        {
            validator.Validate(payload, schemaId, _config.ValidationRulesFailFast);
        }

        return payload;
    }

    private AvroSchema GetValidationSchema(int schemaId, AvroPocoReaderPlan plan)
    {
        return plan.ResolvedWriterSchema ??
        GetRuleSchema(_schemaRegistry.GetSchemaSync(schemaId, s_registryTimeout), plan);
    }

    /// <summary>
    /// Returns the Apache.Avro writer schema that rule processing needs, attached to <paramref name="plan"/>.
    /// Plans of referenced schemas get it from <see cref="AttachRuleSchemaAsync"/> when they are built.
    /// </summary>
    private AvroSchema GetRuleSchema(Schema schema, AvroPocoReaderPlan plan)
    {
        if (!AvroPocoRuleSupport.IsSupported)
        {
            throw AvroPocoRuleSupport.CreateNotSupportedException();
        }

        if (plan.ResolvedWriterSchema is { } resolved)
        {
            return resolved;
        }

        AvroSchema parsed = AvroSchemaParser.Parse(schema.SchemaString, _config.MaxSchemaDocumentDepth);
        plan.ResolvedWriterSchema = parsed;
        return parsed;
    }

    /// <summary>
    /// Resolves the Apache.Avro writer schema, including its references, for rule processing and
    /// attaches it to a plan built from <see cref="AvroWriterSchema"/>.
    /// </summary>
    private async Task AttachRuleSchemaAsync(
        Schema schema,
        AvroPocoReaderPlan plan,
        CancellationToken cancellationToken)
    {
        if (!AvroPocoRuleSupport.IsSupported)
        {
            throw AvroPocoRuleSupport.CreateNotSupportedException();
        }

        plan.ResolvedWriterSchema = await AvroSchemaReferenceResolver.ParseAsync(
                _schemaRegistry,
                schema,
                _config.MaxSchemaDocumentDepth,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private AvroPocoReaderPlan GetPlanCached(int schemaId)
    {
        if (TryGetCachedPlan(schemaId, out AvroPocoReaderPlan plan))
        {
            return plan;
        }

        throw new InvalidOperationException(
            $"Schema {schemaId} is not cached. Consume through an asynchronous consumer API or call WarmupAsync first.");
    }

    private async ValueTask PreparePlanAsync(int schemaId, CancellationToken cancellationToken)
    {
        _ = await GetPlanAsync(schemaId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> PrepareRulesAsync(
        int schemaId,
        DeserializerSubjectNameCache.PreparedSubject preparedSubject,
        PreparedRuleKey preparedKey,
        CancellationToken cancellationToken)
    {
        AvroPocoReaderPlan plan = await GetPlanAsync(schemaId, cancellationToken).ConfigureAwait(false);
        Schema scopedSchema = await _schemaRegistry.GetSchemaAsync(
                schemaId,
                preparedSubject.Subject,
                cancellationToken)
            .ConfigureAwait(false);
        if (scopedSchema.RuleSet is not null || _migrationRunner is not null)
        {
            PrepareTaggedTransformer(scopedSchema, plan);
        }

        Dictionary<int, AvroPocoReaderPlan>? migrationPlans = null;
        if (_migrationRunner is not null)
        {
            migrationPlans = await PrepareMigrationTargetPlansAsync(
                    schemaId,
                    preparedSubject.Subject,
                    scopedSchema,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return CachePreparedRuleState(
            preparedKey,
            preparedSubject,
            scopedSchema,
            plan,
            migrationPlans);
    }

    private async ValueTask RefreshMigrationTargetsAsync(
        int schemaId,
        PreparedRuleState preparedState,
        CancellationToken cancellationToken)
    {
        Dictionary<int, AvroPocoReaderPlan>? plans = await PrepareMigrationTargetPlansAsync(
                schemaId,
                preparedState.Subject,
                preparedState.Schema,
                cancellationToken)
            .ConfigureAwait(false);
        preparedState.SetMigrationPlans(plans);
    }

    private async ValueTask<Dictionary<int, AvroPocoReaderPlan>?> PrepareMigrationTargetPlansAsync(
        int schemaId,
        string subject,
        Schema writerSchema,
        CancellationToken cancellationToken)
    {
        SchemaRegistryMigrationRunner.PreparedTargetEnumerator targets = await _migrationRunner!.PrepareAsync(schemaId, subject, writerSchema, cancellationToken)
            .ConfigureAwait(false);
        Dictionary<int, AvroPocoReaderPlan>? plans = null;
        while (targets.MoveNext(out RegisteredSchema target))
        {
            AvroPocoReaderPlan plan = await GetPlanAsync(target.Id, cancellationToken).ConfigureAwait(false);
            PrepareTaggedTransformer(target.Schema, plan);
            if (_inlineRuleValidators is not null)
            {
                _inlineRuleValidators.Register(
                    target.Schema,
                    GetRuleSchema(target.Schema, plan));
            }

            (plans ??= []).Add(target.Id, plan);
        }

        return plans;
    }

    private void PrepareTaggedTransformer(Schema schema, AvroPocoReaderPlan plan)
    {
        _ = _taggedFieldTransformers.GetResolved(schema, GetRuleSchema(schema, plan));
    }

    private bool TryGetPreparedRuleState(
        PreparedRuleKey key,
        int subjectGeneration,
        out PreparedRuleState state)
    {
        state = Volatile.Read(ref _lastPreparedRuleState)!;
        if (state is not null && state.Matches(key.SchemaId, key.Topic, key.IsKey, subjectGeneration))
        {
            return true;
        }

        if (!_preparedRuleStates.TryGetValue(key, out state!) || state.Generation != subjectGeneration)
        {
            return false;
        }

        Volatile.Write(ref _lastPreparedRuleState, state);
        return true;
    }

    private bool CachePreparedRuleState(
        PreparedRuleKey key,
        DeserializerSubjectNameCache.PreparedSubject preparedSubject,
        Schema schema,
        AvroPocoReaderPlan plan,
        Dictionary<int, AvroPocoReaderPlan>? migrationPlans)
    {
        if (_subjectNames is not null && !_subjectNames.IsCurrent(in preparedSubject))
        {
            return false;
        }

        var state = new PreparedRuleState(
            key,
            preparedSubject.Subject,
            schema,
            plan,
            migrationPlans,
            preparedSubject.Generation);
        if (!_preparedRuleStates.TryAdd(key, state))
        {
            if (_preparedRuleStates.TryGetValue(key, out PreparedRuleState? cached))
            {
                if (cached.Generation == preparedSubject.Generation)
                {
                    cached.SetMigrationPlans(migrationPlans);
                    Volatile.Write(ref _lastPreparedRuleState, cached);
                    return true;
                }

                if (_preparedRuleStates.TryUpdate(key, state, cached))
                {
                    Volatile.Write(ref _lastPreparedRuleState, state);
                    return true;
                }
            }

            return false;
        }

        Volatile.Write(ref _lastPreparedRuleState, state);
        Interlocked.Increment(ref _cachedPreparedRuleStateCount);
        _preparedRuleStateEvictionQueue.Enqueue(key);
        TrimPreparedRuleStateCache();
        return true;
    }

    private bool TryGetSubjectGeneration(string topic, bool isKey, out int generation)
    {
        if (_subjectNames is { RequiresPreparation: true } subjectNames)
        {
            if (subjectNames.TryGetPreparedSubject(
                    GeneratedSubjectCacheSchemaId,
                    topic,
                    isKey,
                    out DeserializerSubjectNameCache.PreparedSubject preparedSubject))
            {
                generation = preparedSubject.Generation;
                return true;
            }

            generation = 0;
            return false;
        }

        generation = 0;
        return true;
    }

    private void TrimPreparedRuleStateCache()
    {
        while (true)
        {
            int count = Volatile.Read(ref _cachedPreparedRuleStateCount);
            if (count <= MaxCachedPreparedRuleStates)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _cachedPreparedRuleStateCount, count - 1, count) != count)
            {
                continue;
            }

            bool removed = false;
            while (_preparedRuleStateEvictionQueue.TryDequeue(out PreparedRuleKey oldest))
            {
                if (_preparedRuleStates.TryRemove(oldest, out _))
                {
                    removed = true;
                    break;
                }
            }

            if (!removed)
            {
                Interlocked.Increment(ref _cachedPreparedRuleStateCount);
                return;
            }
        }
    }

    private AvroPocoReaderPlan GetOrBuildPlanCached(int schemaId, Schema schema)
    {
        if (_plans.TryGetValue(schemaId, out AvroPocoReaderPlan? cached))
        {
            return cached;
        }

        // Resolving references is asynchronous; asynchronous preparation builds those plans.
        if (schema.References is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Schema {schemaId} has references and is not cached. Consume through an asynchronous consumer API or call WarmupAsync first.");
        }

        AvroPocoReaderPlan plan = BuildPlan(schemaId, schema);
        CacheSuccessfulPlan(schemaId, plan);
        return _plans.TryGetValue(schemaId, out cached) ? cached : plan;
    }

    private async Task<AvroPocoReaderPlan> GetPlanAsync(int schemaId, CancellationToken cancellationToken)
    {
        if (_plans.TryGetValue(schemaId, out AvroPocoReaderPlan? cached))
        {
            return cached;
        }

        cancellationToken.ThrowIfCancellationRequested();
        PlanEntry entry = GetOrAddInFlightPlan(schemaId);
        if (_plans.TryGetValue(schemaId, out cached))
        {
            RemoveInFlightPlan(schemaId, entry);
            return cached;
        }

        Task<AvroPocoReaderPlan> task = entry.Plan.Value;
        return task.IsCompletedSuccessfully
            ? task.Result
            : await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private PlanEntry GetOrAddInFlightPlan(int schemaId)
    {
        return _inFlightPlans.GetOrAdd(
            schemaId,
            static (id, owner) => PlanEntry.Create(owner, id),
            this);
    }

    private async Task<AvroPocoReaderPlan> FetchPlanAsync(int schemaId, PlanEntry entry)
    {
        try
        {
            AvroPocoReaderPlan plan = await SchemaRegistryOperationTimeout.ExecuteAsync(
                    cancellationToken => FetchAndBuildPlanAsync(schemaId, cancellationToken),
                    s_registryTimeout,
                    $"Schema Registry plan resolution for schema {schemaId} timed out.")
                .ConfigureAwait(false);
            CacheSuccessfulPlan(schemaId, plan);
            return plan;
        }
        finally
        {
            RemoveInFlightPlan(schemaId, entry);
        }
    }

    private async Task<AvroPocoReaderPlan> FetchAndBuildPlanAsync(
        int schemaId,
        CancellationToken cancellationToken)
    {
        Schema schema = await _schemaRegistry.GetSchemaAsync(schemaId, cancellationToken)
            .ConfigureAwait(false);
        if (schema.References is not { Count: > 0 })
        {
            return BuildPlan(schemaId, schema);
        }

        AvroPocoReaderPlan plan = await BuildReferencedPlanAsync(schemaId, schema, cancellationToken).ConfigureAwait(false);
        // Rule processing cannot parse a referenced schema later without its references.
        if (AvroPocoRuleSupport.IsSupported &&
            (_ruleExecutor is not null || _inlineRuleValidators is not null || _migrationRunner is not null))
        {
            await AttachRuleSchemaAsync(schema, plan, cancellationToken).ConfigureAwait(false);
        }

        return plan;
    }

    private async Task<AvroPocoReaderPlan> BuildReferencedPlanAsync(
        int schemaId,
        Schema schema,
        CancellationToken cancellationToken)
    {
        ValidateAvroSchema(schemaId, schema);
        AvroWriterSchemaNames writerNames = await AvroSchemaReferenceResolver.ResolveWriterSchemaNamesAsync(
                _schemaRegistry,
                schema,
                _config.MaxSchemaDocumentDepth,
                cancellationToken)
            .ConfigureAwait(false);
        return BuildPlan(schemaId, schema, writerNames);
    }

    private AvroPocoReaderPlan BuildPlan(
        int schemaId,
        Schema schema,
        AvroWriterSchemaNames? names = null)
    {
        ValidateAvroSchema(schemaId, schema);
        return AvroPocoReaderPlanBuilder.Build<T, TCodec>(schema.SchemaString, names, _config.MaxSchemaDocumentDepth);
    }

    private static void ValidateAvroSchema(int schemaId, Schema schema)
    {
        if (schema.SchemaType != SchemaType.Avro)
        {
            throw new InvalidOperationException($"Schema {schemaId} is {schema.SchemaType}, not Avro.");
        }
    }

    private void RemoveInFlightPlan(int schemaId, PlanEntry entry)
    {
        ((ICollection<KeyValuePair<int, PlanEntry>>)_inFlightPlans)
        .Remove(new KeyValuePair<int, PlanEntry>(schemaId, entry));
    }

    private void CacheSuccessfulPlan(int schemaId, AvroPocoReaderPlan plan)
    {
        if (!_plans.TryAdd(schemaId, plan))
        {
            return;
        }

        Interlocked.Increment(ref _cachedPlanCount);
        _planEvictionQueue.Enqueue(new KeyValuePair<int, AvroPocoReaderPlan>(schemaId, plan));
        TrimPlanCache();
    }

    private void TrimPlanCache()
    {
        while (true)
        {
            int count = Volatile.Read(ref _cachedPlanCount);
            if (count <= MaxCachedPlans)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _cachedPlanCount, count - 1, count) != count)
            {
                continue;
            }

            bool removed = false;
            while (_planEvictionQueue.TryDequeue(out KeyValuePair<int, AvroPocoReaderPlan> oldest))
            {
                if (((ICollection<KeyValuePair<int, AvroPocoReaderPlan>>)_plans).Remove(oldest))
                {
                    removed = true;
                    break;
                }
            }

            if (!removed)
            {
                Interlocked.Increment(ref _cachedPlanCount);
                return;
            }
        }
    }

    private string GetSubjectName(string topic, bool isKey)
    {
        return _subjectNames?.GetSubjectName(GeneratedSubjectCacheSchemaId, null, topic, isKey, TCodec.FullName)
        ?? SubjectNameResolver.GetTopicSubjectName(topic, isKey);
    }

    private async ValueTask PrepareGuidAsync(
        GuidTopicKey key,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        GuidResolvedSchema resolved = await GetGuidSchemaAsync(key, cancellationToken).ConfigureAwait(false);
        if (resolved.DirectPlan is { } directPlan)
        {
            CacheSuccessfulPlan(resolved.SchemaId, directPlan);
            return;
        }

        await PrepareSchemaIdAsync(resolved.SchemaId, context, cancellationToken).ConfigureAwait(false);
    }

    private int GetResolvedGuidSchemaId(GuidTopicKey key)
    {
        if (_guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? lazy)
            && lazy.IsValueCreated
            && lazy.Value.IsCompletedSuccessfully)
        {
            return lazy.Value.Result.SchemaId;
        }

        throw new InvalidOperationException(
            $"Schema GUID {key.SchemaGuid:D} is not cached. Consume through an asynchronous consumer API or call WarmupAsync first.");
    }

    private async Task<GuidResolvedSchema> GetGuidSchemaAsync(
        GuidTopicKey key,
        CancellationToken cancellationToken)
    {
        return await GetOrAddGuidSchemaLazy(key).Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Lazy<Task<GuidResolvedSchema>> GetOrAddGuidSchemaLazy(GuidTopicKey key)
    {
        if (_guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? cached))
        {
            return cached;
        }

        return _guidSchemaCache.GetOrAdd(
            key,
            static (cacheKey, deserializer) => new Lazy<Task<GuidResolvedSchema>>(
                () => deserializer.FetchGuidSchemaAsync(cacheKey)),
            this);
    }

    private async Task<GuidResolvedSchema> FetchGuidSchemaAsync(GuidTopicKey key)
    {
        try
        {
            GuidResolvedSchema resolved = await SchemaRegistryOperationTimeout.ExecuteAsync(
                    cancellationToken => FetchGuidSchemaCoreAsync(key, cancellationToken),
                    s_registryTimeout,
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
                $"Schema GUID {key.SchemaGuid:D} is {unscopedSchema.SchemaType}, not Avro.");
        }

        if (_ruleExecutor is null && _migrationRunner is null)
        {
            int schemaId = Interlocked.Decrement(ref _nextGuidPlanId);
            AvroPocoReaderPlan plan = unscopedSchema.References is { Count: > 0 }
                ? await BuildReferencedPlanAsync(schemaId, unscopedSchema, cancellationToken).ConfigureAwait(false)
                : BuildPlan(schemaId, unscopedSchema);
            // A GUID plan has a local schema ID that the registry cannot resolve later, so attach now.
            if (AvroPocoRuleSupport.IsSupported && _inlineRuleValidators is not null)
            {
                await AttachRuleSchemaAsync(unscopedSchema, plan, cancellationToken).ConfigureAwait(false);
            }

            CacheSuccessfulPlan(schemaId, plan);
            return new GuidResolvedSchema(schemaId, plan);
        }

        string subject = _subjectNames is null
            ? SubjectNameResolver.GetTopicSubjectName(key.Topic, key.IsKey)
            : await _subjectNames.ResolveSubjectNameAsync(
                    unscopedSchema,
                    key.Topic,
                    key.IsKey,
                    TCodec.FullName,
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

        var resolved = new GuidResolvedSchema(registered.Id, null);
        return resolved;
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

    private readonly record struct GuidTopicKey(
        Guid SchemaGuid,
        string Topic,
        bool IsKey,
        int SubjectGeneration);

    private sealed record GuidResolvedSchema(int SchemaId, AvroPocoReaderPlan? DirectPlan);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class PlanEntry
    {
        private PlanEntry()
        {
        }

        internal Lazy<Task<AvroPocoReaderPlan>> Plan
        {
            get; private set;
        } = null!;

        internal static PlanEntry Create(
            AvroPocoSchemaRegistryDeserializer<T, TCodec> owner,
            int schemaId)
        {
            var entry = new PlanEntry();
            entry.Plan = new Lazy<Task<AvroPocoReaderPlan>>(
                () => ObserveFault(owner.FetchPlanAsync(schemaId, entry)));
            return entry;
        }

        private static Task<AvroPocoReaderPlan> ObserveFault(Task<AvroPocoReaderPlan> task)
        {
            _ = task.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return task;
        }
    }

    private readonly record struct PreparedRuleKey(int SchemaId, string Topic, bool IsKey);

    private sealed class PreparedRuleState(
        PreparedRuleKey key,
        string subject,
        Schema schema,
        AvroPocoReaderPlan plan,
        Dictionary<int, AvroPocoReaderPlan>? migrationPlans,
        int generation)
    {
        internal PreparedRuleKey Key
        {
            get;
        } = key;
        internal string Subject
        {
            get;
        } = subject;
        internal Schema Schema
        {
            get;
        } = schema;
        internal AvroPocoReaderPlan Plan
        {
            get;
        } = plan;
        internal int Generation
        {
            get;
        } = generation;

        private Dictionary<int, AvroPocoReaderPlan>? _migrationPlans = migrationPlans;

        internal void SetMigrationPlans(Dictionary<int, AvroPocoReaderPlan>? plans)
        {
            Volatile.Write(ref _migrationPlans, plans);
        }

        internal bool TryGetPlan(int schemaId, out AvroPocoReaderPlan plan)
        {
            if (schemaId == Key.SchemaId)
            {
                plan = Plan;
                return true;
            }

            Dictionary<int, AvroPocoReaderPlan>? plans = Volatile.Read(ref _migrationPlans);
            if (plans is not null && plans.TryGetValue(schemaId, out plan!))
            {
                return true;
            }

            plan = null!;
            return false;
        }

        internal bool Matches(int schemaId, string topic, bool isKey, int generation)
        {
            return Key.SchemaId == schemaId &&
            Key.IsKey == isKey &&
            Generation == generation &&
            (ReferenceEquals(Key.Topic, topic) || string.Equals(Key.Topic, topic, StringComparison.Ordinal));
        }
    }
}
