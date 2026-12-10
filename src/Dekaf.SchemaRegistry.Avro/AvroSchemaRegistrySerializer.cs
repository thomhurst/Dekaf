using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avro.Generic;
using Avro.Specific;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.SchemaRegistry.Avro;

/// <summary>
/// Avro serializer that integrates with Confluent Schema Registry.
/// Handles the wire format: [magic byte (0x00)] [4-byte schema ID] [Avro binary payload].
/// </summary>
/// <remarks>
/// <para>
/// This serializer uses lazy caching for schema IDs. The first time a schema is needed for a
/// particular subject, an async call to the Schema Registry is made. This call is wrapped in
/// <see cref="Lazy{T}"/> to ensure thread-safety: only one thread performs the fetch while
/// others wait for the result.
/// </para>
/// <para>
/// After the first fetch, subsequent serialization calls for the same subject use the cached
/// schema ID without any blocking or async overhead.
/// </para>
/// <para>
/// For high-throughput scenarios, use <see cref="WarmupAsync"/> to pre-warm the cache before
/// starting production. This ensures the synchronous <see cref="Serialize"/> method never
/// blocks on Schema Registry calls.
/// </para>
/// </remarks>
/// <typeparam name="T">
/// The type to serialize. Must be either a concrete Avro ISpecificRecord type with a statically
/// discoverable schema or GenericRecord. Runtime SpecificRecord type discovery is unsupported.
/// </typeparam>
public sealed class AvroSchemaRegistrySerializer<
    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicFields |
        DynamicallyAccessedMemberTypes.PublicProperties)] T>
    : ISerializer<T>, IAsyncSerializerPreparer<T>, IAsyncSerializerPreparationAdmission<T>,
      IPreparedSerializer<T>,
      IRecordHeaderSerializer, IAsyncDisposable
{
    private const byte MagicByte = 0x00;
    private const int WireHeaderSize = 5;
    private const int InitialAvroPayloadBufferSize = 1024;
    private const int MaxRetainedAvroPayloadBufferSize = 1024 * 1024;
    private const int MaxAssociatedNameInvalidationRetries = 4;
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);
    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly AvroSerializerConfig _config;
    private readonly SchemaIdSerializerStrategy _schemaIdStrategy;
    private readonly SchemaSelectionMode _schemaSelectionMode;
    private readonly IAsyncSubjectNameStrategy? _asyncSubjectNameStrategy;
    private readonly bool _ownsClient;
    private readonly SchemaResolutionCache<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> _schemaResolutionCache;
    private readonly SubjectSchemaIdCache _subjectSchemaIdCache = new();
    private readonly ConcurrentDictionary<DynamicSchemaKey, DynamicSchemaCache> _dynamicSchemaCaches =
        new(DynamicSchemaKeyComparer.Instance);
    private readonly ConcurrentDictionary<AvroSchema, DynamicSchemaCache> _dynamicSchemaCachesByReference =
        new(AvroSchemaReferenceComparer.Instance);
    private readonly ConcurrentDictionary<DynamicSchemaKey, DynamicSchemaCache> _overflowDynamicSchemaCaches =
        new(DynamicSchemaKeyComparer.Instance);
    private readonly ConditionalWeakTable<AvroSchema, DynamicSchemaCache> _weakDynamicSchemaCaches = new();
    private readonly Queue<DynamicSchemaKey> _overflowDynamicSchemaOrder = new();
    private readonly object _dynamicSchemaCacheMutationLock = new();
    private readonly int _maxCachedSchemas;
    private readonly int _maxOverflowLogicalSchemas;
    private readonly AllocationFreeSpecificRecordWriter<T>? _specificWriter;
    private readonly AvroSchema? _writerSchema;
    private readonly AvroTaggedFieldTransformerProvider _taggedFieldTransformers;
    private readonly AvroInlineRuleValidatorProvider? _inlineRuleValidators;
    private int _dynamicSchemaCacheCount;
    private int _overflowDynamicSchemaCacheCount;
    private int _hasEvictedOverflowLogicalSchemas;
    private DynamicSchemaCache? _lastDynamicSchemaCache;
    private DynamicSchemaCache? _previousDynamicSchemaCache;
    private SubjectSchemaIdCache? _associatedSubjectSchemaIdCache;
    private long _lastInlineValidationDecision = -1;

    bool IRecordHeaderSerializer.ProducesRecordHeaders =>
        _schemaIdStrategy == SchemaIdSerializerStrategy.Header;

    /// <summary>
    /// Creates a new Avro Schema Registry serializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional serializer configuration.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    public AvroSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        AvroSerializerConfig? config = null,
        bool ownsClient = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _config = config ?? new AvroSerializerConfig();
        ArgumentOutOfRangeException.ThrowIfLessThan(_config.MaxSchemaDocumentDepth, 1);
        _taggedFieldTransformers = new AvroTaggedFieldTransformerProvider(_config.MaxSchemaDocumentDepth);
        _schemaIdStrategy = _config.SchemaIdStrategy;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            _config.UseSchemaId,
            _config.UseLatestVersion,
            _config.AutoRegisterSchemas);
        if (_schemaIdStrategy is not (SchemaIdSerializerStrategy.Prefix or SchemaIdSerializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(config), _schemaIdStrategy, "Unknown schema identity strategy.");
        }

        _inlineRuleValidators = AvroValidationConfiguration.Create(
            schemaRegistry,
            _config.ValidationRulesExecution,
            _config.RuleExecutor,
            _config.MaxSchemaDocumentDepth);
        if (_config.CustomSubjectNameStrategy is null)
        {
            _asyncSubjectNameStrategy = _config.AsyncSubjectNameStrategy
                ?? (_config.SubjectNameStrategy == SubjectNameStrategy.AssociatedName
                    ? new AssociatedNameStrategy(schemaRegistry)
                    : null);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(_config.MaxCachedSchemas, 1);
        _maxCachedSchemas = _config.MaxCachedSchemas;
        _maxOverflowLogicalSchemas = Math.Max(3, _maxCachedSchemas);
        _schemaResolutionCache = new();
        _ownsClient = ownsClient;
        _associatedSubjectSchemaIdCache = _asyncSubjectNameStrategy is null
            ? null
            : new SubjectSchemaIdCache();

        // Try to get schema from type T if it's a specific record
        _writerSchema = GetSchemaFromType();
        if (_writerSchema is not null)
        {
            _specificWriter = AllocationFreeSpecificRecordWriter<T>.Create(_writerSchema);
        }
        else if (typeof(ISpecificRecord).IsAssignableFrom(typeof(T)))
        {
            throw new NotSupportedException(
                $"Allocation-free SpecificRecord serialization requires a concrete type with a statically discoverable schema; {typeof(T)} requires trimming-unsafe runtime type discovery.");
        }

        SubscribeToAssociatedNameInvalidation();
    }

    internal int CachedGenericWriterCount => _dynamicSchemaCaches.Count;
    internal int CachedSpecificWriterCount => _specificWriter is null ? 0 : 1;
    internal int CachedDynamicSubjectSchemaCount => _dynamicSchemaCaches.Count;
    internal int CachedOverflowLogicalSchemaCount => Volatile.Read(ref _overflowDynamicSchemaCacheCount);
    internal int CachedSchemaIdCount => _schemaResolutionCache.CachedEntryCount;

    /// <summary>
    /// Pre-warms the schema cache for a specific topic.
    /// </summary>
    /// <remarks>
    /// Call this method before starting production to ensure that the synchronous
    /// <see cref="Serialize"/> method never blocks on Schema Registry calls.
    /// After warmup, all serialization calls for the specified topic will use cached schema IDs.
    /// </remarks>
    /// <param name="topic">The topic name to warm up the cache for.</param>
    /// <param name="value">A sample value to extract the schema from. Required for GenericRecord types.</param>
    /// <param name="isKey">Whether this is for the key (true) or value (false) component.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The schema ID that will be used for serialization.</returns>
    public async Task<int> WarmupAsync(string topic, T value, bool isKey = false, CancellationToken cancellationToken = default)
    {
        ResolvedSchemaContext resolved = await PrepareAsync(topic, value, isKey, cancellationToken).ConfigureAwait(false);
        return resolved.SchemaId;
    }

    /// <summary>
    /// Resolves and caches the subject, schema ID, and schema for a serialization context.
    /// </summary>
    public ValueTask<ResolvedSchemaContext> PrepareAsync(
        string topic,
        T value,
        bool isKey = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        AvroSchema avroSchema = GetSchemaForValue(value);
        SubjectSchemaIdCache cache = GetSubjectSchemaIdCache(avroSchema);
        ValueTask<ResolvedSchemaContext> preparation = cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached)
            ? new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached))
            : PrepareCoreAsync(
                topic,
                isKey,
                avroSchema,
                cache,
                cancellationToken);
        return PrepareInlineValidationAsync(preparation, avroSchema, cancellationToken);
    }

    private ValueTask<ResolvedSchemaContext> PrepareInlineValidationAsync(
        ValueTask<ResolvedSchemaContext> preparation,
        AvroSchema runtimeSchema,
        CancellationToken cancellationToken)
    {
        if (_inlineRuleValidators is null)
        {
            return preparation;
        }

        if (preparation.IsCompletedSuccessfully)
        {
            ResolvedSchemaContext resolved = preparation.Result;
            long cached = Volatile.Read(ref _lastInlineValidationDecision);
            if (cached >= 0 && (int)(cached >> 1) == resolved.SchemaId)
            {
                return new ValueTask<ResolvedSchemaContext>(resolved);
            }

            ValueTask<AvroInlineRuleValidator> validationPreparation = _inlineRuleValidators.PrepareSerializerSchemaAsync(
                resolved.Schema,
                runtimeSchema,
                cancellationToken);
            if (validationPreparation.IsCompletedSuccessfully)
            {
                CacheInlineValidationDecision(resolved.SchemaId, validationPreparation.Result);
                return new ValueTask<ResolvedSchemaContext>(resolved);
            }

            return AwaitValidationCompletionAsync(this, resolved, validationPreparation);
        }

        return AwaitPreparationAndValidationAsync(this, preparation, runtimeSchema, cancellationToken);

        static async ValueTask<ResolvedSchemaContext> AwaitValidationCompletionAsync(
            AvroSchemaRegistrySerializer<T> serializer,
            ResolvedSchemaContext resolved,
            ValueTask<AvroInlineRuleValidator> pending)
        {
            AvroInlineRuleValidator validator = await pending.ConfigureAwait(false);
            serializer.CacheInlineValidationDecision(resolved.SchemaId, validator);
            return resolved;
        }

        static async ValueTask<ResolvedSchemaContext> AwaitPreparationAndValidationAsync(
            AvroSchemaRegistrySerializer<T> serializer,
            ValueTask<ResolvedSchemaContext> pending,
            AvroSchema runtimeSchema,
            CancellationToken cancellationToken)
        {
            ResolvedSchemaContext resolved = await pending.ConfigureAwait(false);
            long cached = Volatile.Read(ref serializer._lastInlineValidationDecision);
            if (cached >= 0 && (int)(cached >> 1) == resolved.SchemaId)
            {
                return resolved;
            }

            AvroInlineRuleValidator validator = await serializer._inlineRuleValidators!.PrepareSerializerSchemaAsync(
                    resolved.Schema,
                    runtimeSchema,
                    cancellationToken)
                .ConfigureAwait(false);
            serializer.CacheInlineValidationDecision(resolved.SchemaId, validator);
            return resolved;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Delegates to <see cref="WarmupAsync"/>. Returns a synchronously completed <see cref="ValueTask"/>
    /// with no allocation once the subject's schema ID is cached, so the producer's steady-state hot path
    /// stays fully synchronous and only the first value per subject pays the async schema fetch.
    /// </remarks>
    public ValueTask PrepareAsync(T value, SerializationContext context, CancellationToken cancellationToken = default)
    {
        bool isKey = context.Component == SerializationComponent.Key;
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(context.Topic, value, isKey, cancellationToken);
        if (preparation.IsCompletedSuccessfully)
        {
            _ = preparation.Result;
            return ValueTask.CompletedTask;
        }

        return AwaitPreparationAsync(preparation);

        static async ValueTask AwaitPreparationAsync(ValueTask<ResolvedSchemaContext> preparation)
        {
            _ = await preparation.ConfigureAwait(false);
        }
    }

    ValueTask<SerializerPreparationAdmission>
        IAsyncSerializerPreparationAdmission<T>.PrepareForSerializationAsync(
            T value,
            SerializationContext context,
            CancellationToken cancellationToken)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            value,
            context.Component == SerializationComponent.Key,
            cancellationToken);
        return preparation.IsCompletedSuccessfully
            ? new ValueTask<SerializerPreparationAdmission>(
                ToAdmission(preparation.Result))
            : AwaitAdmissionAsync(this, preparation);

        static async ValueTask<SerializerPreparationAdmission> AwaitAdmissionAsync(
            AvroSchemaRegistrySerializer<T> serializer,
            ValueTask<ResolvedSchemaContext> pending)
        {
            return serializer.ToAdmission(await pending.ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Serializes the value to the output buffer using Avro binary encoding
    /// with Schema Registry wire format.
    /// </summary>
    /// <remarks>
    /// This method uses cached schema IDs when available. If the schema is not yet cached,
    /// the first call will block while fetching from the Schema Registry. Subsequent calls
    /// for the same subject will use the cached value without blocking.
    /// For best performance, use <see cref="WarmupAsync"/> before starting production.
    /// </remarks>
    public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        ArgumentNullException.ThrowIfNull(value);

        AvroSchema avroSchema = GetSchemaForValue(value);
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = GetSchemaForContext(
            context.Topic,
            context.Component == SerializationComponent.Key,
            avroSchema);
        int schemaId = schemaEntry.SchemaId;

        AvroSerializationThreadState codecState = AvroCodecThreadStateCache.Serialization ??= new AvroSerializationThreadState();
        AvroInlineRuleValidator? inlineValidator = null;
        if (_config.RuleExecutor is null &&
            (_inlineRuleValidators is null ||
             (inlineValidator = GetInlineValidator(schemaId, schemaEntry.Schema!, avroSchema)) is null))
        {
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                SerializeDirect(value, ref destination, schemaId, codecState);
            }
            else
            {
                SerializeDirectWithHeader(value, ref destination, context, schemaEntry, codecState);
            }

            return;
        }

        SerializeWithRuleExecutor(
            value,
            ref destination,
            context,
            schemaEntry,
            schemaId,
            avroSchema,
            codecState,
            inlineValidator);
    }

    void IAsyncSerializerPreparationAdmission<T>.SerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        in SerializerPreparationAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(value);
        AvroSchema avroSchema = GetSchemaForValue(value);
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = SubjectSchemaIdCache.FromAdmission(
            context.Topic,
            context.Component == SerializationComponent.Key,
            admission);
        SerializeCore(value, ref destination, context, schemaEntry, avroSchema);
    }

    bool IPreparedSerializer<T>.TrySerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context)
    {
        ArgumentNullException.ThrowIfNull(value);

        // Inline validation is prepared per schema, which only PrepareAsync checks.
        if (_inlineRuleValidators is not null)
        {
            return false;
        }

        bool isKey = context.Component == SerializationComponent.Key;
        AvroSchema avroSchema = GetSchemaForValue(value);
        if (!GetSubjectSchemaIdCache(avroSchema).TryGet(
                context.Topic,
                isKey,
                out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry)
            && (_asyncSubjectNameStrategy is null
                || !GetAssociatedSubjectSchemaIdCache(avroSchema).TryGet(context.Topic, isKey, out schemaEntry)))
        {
            return false;
        }

        SerializeCore(value, ref destination, context, schemaEntry, avroSchema);
        return true;
    }

    // Keep the public Serialize body inline; routing it through this helper measured 5.5% slower.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeCore<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry,
        AvroSchema avroSchema)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int schemaId = schemaEntry.SchemaId;

        AvroSerializationThreadState codecState = AvroCodecThreadStateCache.Serialization ??= new AvroSerializationThreadState();
        AvroInlineRuleValidator? inlineValidator = null;
        if (_config.RuleExecutor is null &&
            (_inlineRuleValidators is null ||
             (inlineValidator = GetInlineValidator(schemaId, schemaEntry.Schema!, avroSchema)) is null))
        {
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                SerializeDirect(value, ref destination, schemaId, codecState);
            }
            else
            {
                SerializeDirectWithHeader(value, ref destination, context, schemaEntry, codecState);
            }

            return;
        }

        SerializeWithRuleExecutor(
            value,
            ref destination,
            context,
            schemaEntry,
            schemaId,
            avroSchema,
            codecState,
            inlineValidator);
    }

    private SerializerPreparationAdmission ToAdmission(in ResolvedSchemaContext context)
    {
        byte[]? schemaGuidFrame = _schemaIdStrategy == SchemaIdSerializerStrategy.Header
            ? context.SchemaGuidFrame
            : null;
        return new(context.Subject, context.SchemaId, context.Schema, schemaGuidFrame);
    }

    private void SerializeDirect<TWriter>(
        T value,
        ref TWriter destination,
        int schemaId,
        AvroSerializationThreadState codecState)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int payloadSizeHint = codecState.PayloadSizeHint;

        while (true)
        {
            Memory<byte> memory = destination.GetMemory(WireHeaderSize + payloadSizeHint);
            FixedMemoryStream stream = codecState.DirectStream;
            stream.Reset(memory.Slice(WireHeaderSize));

            try
            {
                WriteAvroValue(value, codecState.DirectEncoder);
                codecState.DirectEncoder.Flush();

                int payloadLength = stream.WrittenCount;
                Span<byte> span = memory.Span;
                span[0] = MagicByte;
                BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);

                destination.Advance(WireHeaderSize + payloadLength);
                codecState.PayloadSizeHint = payloadLength > MaxRetainedAvroPayloadBufferSize
                    ? InitialAvroPayloadBufferSize
                    : Math.Max(codecState.PayloadSizeHint, payloadLength);
                stream.Reset(default);
                return;
            }
            catch (FixedMemoryStreamOverflowException ex)
            {
                stream.Reset(default);
                payloadSizeHint = GrowPayloadSizeHint(payloadSizeHint, ex.RequiredCapacity);
            }
            catch
            {
                stream.Reset(default);
                throw;
            }
        }
    }

    private void SerializeDirectWithHeader<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry,
        AvroSerializationThreadState codecState)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int payloadSizeHint = codecState.PayloadSizeHint;

        while (true)
        {
            Memory<byte> memory = destination.GetMemory(payloadSizeHint);
            FixedMemoryStream stream = codecState.DirectStream;
            stream.Reset(memory);

            try
            {
                WriteAvroValue(value, codecState.DirectEncoder);
                codecState.DirectEncoder.Flush();

                int payloadLength = stream.WrittenCount;
                SchemaIdentitySerialization.WriteIdentity(
                    memory.Span,
                    context,
                    in schemaEntry,
                    SchemaIdSerializerStrategy.Header);

                destination.Advance(payloadLength);
                codecState.PayloadSizeHint = payloadLength > MaxRetainedAvroPayloadBufferSize
                    ? InitialAvroPayloadBufferSize
                    : Math.Max(codecState.PayloadSizeHint, payloadLength);
                stream.Reset(default);
                return;
            }
            catch (FixedMemoryStreamOverflowException ex)
            {
                stream.Reset(default);
                payloadSizeHint = GrowPayloadSizeHint(payloadSizeHint, ex.RequiredCapacity);
            }
            catch
            {
                stream.Reset(default);
                throw;
            }
        }
    }

    private void SerializeWithRuleExecutor<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry,
        int schemaId,
        AvroSchema avroSchema,
        AvroSerializationThreadState codecState,
        AvroInlineRuleValidator? inlineValidator)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        PooledMemoryStream memoryStream = codecState.BufferedStream;
        memoryStream.ResetForWriting(InitialAvroPayloadBufferSize);
        AvroTaggedFieldTransformer.WorkspaceOperation taggedWorkspaceOperation = AvroTaggedFieldTransformerProvider.BeginOperation();

        try
        {
            AllocationFreeBinaryEncoder encoder = codecState.BufferedEncoder;

            WriteAvroValue(value, encoder);
            encoder.Flush();

            int avroPayloadLength = (int)memoryStream.Position;
            var payload = new ReadOnlyMemory<byte>(memoryStream.GetBuffer(), 0, avroPayloadLength);
            if (_config.RuleExecutor is null)
            {
                inlineValidator!.Validate(
                    payload,
                    schemaId,
                    _config.ValidationRulesFailFast);
            }
            else
            {
                AvroTaggedFieldTransformer taggedFieldTransformer = _taggedFieldTransformers.Get(schemaEntry.Schema!, avroSchema);
                var ruleContext = SchemaRegistryRuleContext.RentWithTaggedFieldTransformer(
                    context.Topic,
                    context.Component,
                    schemaId,
                    schemaEntry.Subject,
                    schemaEntry.Schema,
                    SchemaRegistryPayloadFormat.Avro,
                    taggedFieldTransformer);
                try
                {
                    payload = TransformSerializedPayload(
                        payload,
                        ruleContext,
                        schemaId,
                        schemaEntry.Schema!,
                        avroSchema);
                }
                finally
                {
                    ruleContext.Return();
                }
            }

            int payloadOffset = SchemaIdentitySerialization.GetPayloadOffset(_schemaIdStrategy);
            int totalSize = payloadOffset + payload.Length;
            Span<byte> span = destination.GetSpan(totalSize);

            SchemaIdentitySerialization.WriteIdentity(
                span,
                context,
                in schemaEntry,
                _schemaIdStrategy);
            payload.Span.CopyTo(span[payloadOffset..]);

            destination.Advance(totalSize);
        }
        finally
        {
            taggedWorkspaceOperation.Dispose();
            if (memoryStream.Capacity > MaxRetainedAvroPayloadBufferSize)
            {
                memoryStream.DetachBuffer();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AvroInlineRuleValidator? GetInlineValidator(
        int schemaId,
        RegistrySchema registrySchema,
        AvroSchema avroSchema)
    {
        long cached = Volatile.Read(ref _lastInlineValidationDecision);
        if (cached >= 0 && (int)(cached >> 1) == schemaId && (cached & 1) == 0)
        {
            return null;
        }

        AvroInlineRuleValidator validator = _inlineRuleValidators!.RegisterSerializerSchema(registrySchema, avroSchema);
        bool hasRules = validator.HasAnyRules;
        CacheInlineValidationDecision(schemaId, validator);
        return hasRules ? validator : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CacheInlineValidationDecision(
        int schemaId,
        AvroInlineRuleValidator validator)
    {
        Volatile.Write(
            ref _lastInlineValidationDecision,
            ((long)schemaId << 1) | (validator.HasAnyRules ? 1L : 0L));
    }

    private ReadOnlyMemory<byte> TransformSerializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleContext context,
        int schemaId,
        Schema registrySchema,
        AvroSchema avroSchema)
    {
        if (_inlineRuleValidators is null ||
            _config.RuleExecutor is not SchemaRegistryRuleExecutor ruleExecutor)
        {
            return _config.RuleExecutor!.TransformSerializedPayload(payload, context);
        }

        AvroInlineRuleValidator? validator = GetInlineValidator(schemaId, registrySchema, avroSchema);
        if (validator is not null &&
            _config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
        {
            validator.Validate(payload, schemaId, _config.ValidationRulesFailFast);
        }

        payload = ruleExecutor.TransformSerializedDomainPayload(payload, context);
        if (validator is not null &&
            _config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
        {
            validator.Validate(payload, schemaId, _config.ValidationRulesFailFast);
        }

        return ruleExecutor.TransformSerializedEncodingPayload(payload, context);
    }

    private static int GrowPayloadSizeHint(int currentHint, int requiredCapacity)
    {
        int maxPayloadSize = Array.MaxLength - WireHeaderSize;
        if (requiredCapacity > maxPayloadSize)
        {
            throw new NotSupportedException($"Avro payloads larger than {maxPayloadSize} bytes are not supported.");
        }

        long nextHint = Math.Max((long)currentHint * 2, requiredCapacity);
        return (int)Math.Min(nextHint, maxPayloadSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContext(
        string topic,
        bool isKey,
        AvroSchema avroSchema)
    {
        SubjectSchemaIdCache cache = GetSubjectSchemaIdCache(avroSchema);
        if (cache.TryGetInline(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        return GetSchemaForContextSlow(topic, isKey, avroSchema, cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContextSlow(
        string topic,
        bool isKey,
        AvroSchema avroSchema,
        SubjectSchemaIdCache cache)
    {
        if (_asyncSubjectNameStrategy is not null)
        {
            SubjectSchemaIdCache associatedCache = GetAssociatedSubjectSchemaIdCache(avroSchema);
            if (associatedCache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry associated))
            {
                return associated;
            }

            throw new InvalidOperationException(
                "The asynchronous subject-name strategy requires PrepareAsync before serialization.");
        }

        var state = new SubjectSchemaIdState(this, avroSchema);
        return cache.GetOrAdd(
            topic,
            isKey,
            state,
            static (state, topic, isKey) => state.Serializer.GetSubjectName(topic, isKey, state.Schema),
            static (state, subject) => state.Serializer.GetSchemaIdCacheValue(subject, state.Schema));
    }

    private ValueTask<ResolvedSchemaContext> PrepareCoreAsync(
        string topic,
        bool isKey,
        AvroSchema avroSchema,
        SubjectSchemaIdCache cache,
        CancellationToken cancellationToken)
    {
        if (_asyncSubjectNameStrategy is not null)
        {
            cache = GetAssociatedSubjectSchemaIdCache(avroSchema);
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
            {
                return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
            }

            return PrepareAssociatedCoreAsync(
                topic,
                isKey,
                avroSchema,
                cache,
                cancellationToken);
        }

        string subject = GetSubjectName(topic, isKey, avroSchema);
        RegistrySchema schema = CreateRegistrySchema(avroSchema);
        ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolved = ResolveSchemaAsync(subject, schema, cancellationToken);
        if (resolved.IsCompletedSuccessfully)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = resolved.Result;
            return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(
                cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value)));
        }

        return AwaitSchemaAsync(topic, isKey, subject, cache, resolved);

        static async ValueTask<ResolvedSchemaContext> AwaitSchemaAsync(
            string topic,
            bool isKey,
            string subject,
            SubjectSchemaIdCache cache,
            ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolved)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await resolved.ConfigureAwait(false);
            return ToResolvedContext(
                cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value));
        }
    }

    private async ValueTask<ResolvedSchemaContext> PrepareAssociatedCoreAsync(
        string topic,
        bool isKey,
        AvroSchema avroSchema,
        SubjectSchemaIdCache cache,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaxAssociatedNameInvalidationRetries; attempt++)
        {
            string subject = await _asyncSubjectNameStrategy!.GetSubjectNameAsync(
                topic,
                GetRecordName(avroSchema),
                isKey,
                cancellationToken).ConfigureAwait(false);
            RegistrySchema schema = CreateRegistrySchema(avroSchema);
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await ResolveSchemaAsync(subject, schema, cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(cache, GetAssociatedSubjectSchemaIdCache(avroSchema)))
            {
                SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached = cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value);
                if (ReferenceEquals(cache, GetAssociatedSubjectSchemaIdCache(avroSchema)))
                {
                    return ToResolvedContext(cached);
                }
            }

            cache = GetAssociatedSubjectSchemaIdCache(avroSchema);
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry current))
            {
                return ToResolvedContext(current);
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing the Avro serializer.");
    }

    private static ResolvedSchemaContext ToResolvedContext(
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
    {
        return new(entry.Subject!, entry.SchemaId, entry.Schema!)
        {
            SchemaGuidFrame = entry.SchemaGuidFrame
        };
    }

    private readonly record struct SubjectSchemaIdState(
        AvroSchemaRegistrySerializer<T> Serializer,
        AvroSchema Schema);

    private SubjectSchemaIdCache.SubjectSchemaIdCacheValue GetSchemaIdCacheValue(
        string subject,
        AvroSchema avroSchema)
    {
        return ResolveSchemaCached(subject, CreateRegistrySchema(avroSchema));
    }

    private void WriteAvroValue(T value, AllocationFreeBinaryEncoder encoder)
    {
        switch (value)
        {
            case GenericRecord genericRecord:
                AllocationFreeGenericRecordWriter genericWriter = GetGenericWriter(genericRecord.Schema);
                genericWriter.Write(genericRecord, encoder);
                break;

            case ISpecificRecord:
                (_specificWriter ?? throw new InvalidOperationException(
                    $"SpecificRecord type {typeof(T)} does not have a prepared allocation-free writer."))
                    .Write(value, encoder);
                break;

            default:
                throw new InvalidOperationException(
                    $"Type {typeof(T)} is not supported. Must be ISpecificRecord or GenericRecord.");
        }
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheValue ResolveSchemaCached(
        string subject,
        RegistrySchema schema)
    {
        return _schemaResolutionCache.Resolve(
            subject,
            schema,
            this,
            static (serializer, resolvedSubject, resolvedSchema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, resolvedSchema),
            s_schemaRegistryTimeout);
    }

    private ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> ResolveSchemaAsync(
        string subject,
        RegistrySchema schema,
        CancellationToken cancellationToken = default)
    {
        return _schemaResolutionCache.ResolveAsync(
            subject,
            schema,
            this,
            static (serializer, resolvedSubject, resolvedSchema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, resolvedSchema),
            cancellationToken);
    }

    private Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaWithTimeoutAsync(
        string subject,
        RegistrySchema registrySchema)
    {
        return SchemaRegistryOperationTimeout.ExecuteAsync(
            cancellationToken => FetchSchemaAsync(subject, registrySchema, cancellationToken),
            s_schemaRegistryTimeout,
            "Schema Registry resolution timed out.");
    }

    private async Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaAsync(
        string subject,
        RegistrySchema registrySchema,
        CancellationToken cancellationToken)
    {
        if (_schemaSelectionMode == SchemaSelectionMode.ExplicitId)
        {
            int schemaId = _config.UseSchemaId!.Value;
            RegistrySchema explicitSchema = await _schemaRegistry.GetSchemaAsync(
                    schemaId,
                    subject,
                    cancellationToken)
                .ConfigureAwait(false);
            if (explicitSchema.SchemaType != SchemaType.Avro)
            {
                throw new InvalidOperationException(
                    $"Schema ID {schemaId} has format {explicitSchema.SchemaType}; expected {SchemaType.Avro}.");
            }

            await ValidateSelectedSchemaAsync(
                    explicitSchema,
                    registrySchema,
                    schemaId,
                    cancellationToken)
                .ConfigureAwait(false);

            return await CreateResolvedValueAsync(
                    subject,
                    schemaId,
                    explicitSchema,
                    registeredSchema: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (_schemaSelectionMode == SchemaSelectionMode.Latest)
        {
            RegisteredSchema registered = await _schemaRegistry.GetSchemaBySubjectAsync(
                    subject,
                    "latest",
                    cancellationToken)
                .ConfigureAwait(false);
            await ValidateSelectedSchemaAsync(
                    registered.Schema,
                    registrySchema,
                    registered.Id,
                    cancellationToken)
                .ConfigureAwait(false);
            return await CreateResolvedValueAsync(
                    subject,
                    registered.Id,
                    registered.Schema,
                    registered,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (_schemaSelectionMode == SchemaSelectionMode.AutoRegister)
        {
            int schemaId = _config.NormalizeSchemas
                ? await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    registrySchema,
                    normalize: true,
                    cancellationToken).ConfigureAwait(false)
                : await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    registrySchema,
                    cancellationToken).ConfigureAwait(false);
            RegistrySchema registeredSchema = _config.RuleExecutor is SchemaRegistryRuleExecutor ||
                                   _config.ValidationRulesExecution != ValidationRulesExecution.Disabled
                ? await _schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken).ConfigureAwait(false)
                : registrySchema;
            return await CreateResolvedValueAsync(
                    subject,
                    schemaId,
                    registeredSchema,
                    registeredSchema: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        RegisteredSchema existing = await LookupWriterSchemaAsync(subject, registrySchema, cancellationToken)
            .ConfigureAwait(false);
        return await CreateResolvedValueAsync(
                subject,
                existing.Id,
                existing.Schema,
                existing,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RegisteredSchema> LookupWriterSchemaAsync(
        string subject,
        RegistrySchema writerSchema,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _schemaRegistry.LookupSchemaAsync(
                    subject,
                    writerSchema,
                    ignoreDeletedSchemas: true,
                    normalize: _config.NormalizeSchemas,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchemaRegistryException exception) when (exception.ErrorCode is 404 or 40403)
        {
            // Schema Registry includes metadata and rules in lookup equality. Runtime Avro
            // schemas do not carry those fields, so recover the exact semantic schema and
            // retain its registered rule metadata on this cached cold path.
            AvroSchema parsedWriterSchema = AvroSchemaParser.Parse(writerSchema.SchemaString, _config.MaxSchemaDocumentDepth);
            IReadOnlyList<int> versions = await _schemaRegistry.GetVersionsAsync(subject, cancellationToken)
                .ConfigureAwait(false);
            for (int index = versions.Count - 1; index >= 0; index--)
            {
                RegisteredSchema candidate = await _schemaRegistry.GetSchemaBySubjectAsync(
                        subject,
                        versions[index].ToString(CultureInfo.InvariantCulture),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (await MatchesWriterSchemaAsync(candidate.Schema, parsedWriterSchema, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return candidate;
                }
            }

            throw;
        }
    }

    private Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> CreateResolvedValueAsync(
        string subject,
        int schemaId,
        RegistrySchema schema,
        RegisteredSchema? registeredSchema,
        CancellationToken cancellationToken)
    {
        return SchemaIdentityResolution.CreateSerializerValueAsync(
            _schemaRegistry,
            subject,
            schemaId,
            schema,
            _schemaIdStrategy,
            _config.NormalizeSchemas,
            registeredSchema,
            cancellationToken);
    }

    private static RegistrySchema CreateRegistrySchema(AvroSchema avroSchema)
    {
        return new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = avroSchema.ToString()
        };
    }

    private async Task ValidateSelectedSchemaAsync(
        RegistrySchema selectedSchema,
        RegistrySchema writerSchema,
        int schemaId,
        CancellationToken cancellationToken)
    {
        AvroSchema writer = AvroSchemaParser.Parse(writerSchema.SchemaString, _config.MaxSchemaDocumentDepth);
        if (!await MatchesWriterSchemaAsync(selectedSchema, writer, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Schema ID {schemaId} does not match the Avro writer schema.");
        }
    }

    private async Task<bool> MatchesWriterSchemaAsync(
        RegistrySchema selectedSchema,
        AvroSchema writerSchema,
        CancellationToken cancellationToken)
    {
        if (selectedSchema.SchemaType != SchemaType.Avro)
        {
            return false;
        }

        global::Avro.SchemaNames? names = selectedSchema.References is { Count: > 0 }
            ? await AvroSchemaReferenceResolver.ResolveAsync(
                    _schemaRegistry,
                    selectedSchema,
                    _config.MaxSchemaDocumentDepth,
                    cancellationToken)
                .ConfigureAwait(false)
            : null;
        AvroSchema selected = names is null
            ? AvroSchemaParser.Parse(selectedSchema.SchemaString, _config.MaxSchemaDocumentDepth)
            : AvroSchemaParser.Parse(selectedSchema.SchemaString, names, _config.MaxSchemaDocumentDepth);
        return string.Equals(
            global::Avro.SchemaNormalization.ToParsingForm(writerSchema),
            global::Avro.SchemaNormalization.ToParsingForm(selected),
            StringComparison.Ordinal);
    }

    private static AvroSchema GetSchemaFromValue(T value)
    {
        return value switch
        {
            ISpecificRecord specificRecord => specificRecord.Schema,
            GenericRecord genericRecord => genericRecord.Schema,
            _ => throw new InvalidOperationException(
                $"Cannot determine Avro schema for type {typeof(T)}")
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AvroSchema GetSchemaForValue(T value)
    {
        return _writerSchema ?? GetSchemaFromValue(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SubjectSchemaIdCache GetSubjectSchemaIdCache(AvroSchema schema)
    {
        if (_writerSchema is not null)
        {
            return _subjectSchemaIdCache;
        }

        DynamicSchemaCache? last = Volatile.Read(ref _lastDynamicSchemaCache);
        if (last is not null && ReferenceEquals(Volatile.Read(ref last.LastSeenSchema), schema))
        {
            return last.SubjectSchemaIdCache;
        }

        return GetDynamicSchemaCacheSlow(schema, last).SubjectSchemaIdCache;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SubjectSchemaIdCache GetAssociatedSubjectSchemaIdCache(AvroSchema schema)
    {
        if (_writerSchema is not null)
        {
            return Volatile.Read(ref _associatedSubjectSchemaIdCache)!;
        }

        DynamicSchemaCache? last = Volatile.Read(ref _lastDynamicSchemaCache);
        if (last is not null && ReferenceEquals(Volatile.Read(ref last.LastSeenSchema), schema))
        {
            return GetAssociatedSubjectSchemaIdCache(last);
        }

        return GetAssociatedSubjectSchemaIdCache(GetDynamicSchemaCacheSlow(schema, last));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SubjectSchemaIdCache GetAssociatedSubjectSchemaIdCache(DynamicSchemaCache cache)
    {
        SubjectSchemaIdCache? associatedCache = Volatile.Read(ref cache.AssociatedSubjectSchemaIdCache);
        if (associatedCache is not null)
        {
            return associatedCache;
        }

        var created = new SubjectSchemaIdCache();
        return Interlocked.CompareExchange(ref cache.AssociatedSubjectSchemaIdCache, created, null) ?? created;
    }

    private AllocationFreeGenericRecordWriter GetGenericWriter(AvroSchema schema)
    {
        return GetGenericDynamicSchemaCache(schema).Writer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DynamicSchemaCache GetGenericDynamicSchemaCache(AvroSchema schema)
    {
        DynamicSchemaCache? last = Volatile.Read(ref _lastDynamicSchemaCache);
        if (last is not null && ReferenceEquals(Volatile.Read(ref last.LastSeenSchema), schema))
        {
            return last;
        }

        return GetDynamicSchemaCacheSlow(schema, last);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private DynamicSchemaCache GetDynamicSchemaCacheSlow(
        AvroSchema schema,
        DynamicSchemaCache? last)
    {
        DynamicSchemaCache? previous = Volatile.Read(ref _previousDynamicSchemaCache);
        if (previous is not null && ReferenceEquals(Volatile.Read(ref previous.LastSeenSchema), schema))
        {
            return PublishOverflowDynamicSchemaCache(previous, schema);
        }

        if (_dynamicSchemaCachesByReference.TryGetValue(schema, out DynamicSchemaCache? strongEntry))
        {
            return PublishStrongDynamicSchemaCache(strongEntry, schema);
        }

        if (_weakDynamicSchemaCaches.TryGetValue(schema, out DynamicSchemaCache? weakEntry))
        {
            return PublishOverflowDynamicSchemaCache(weakEntry, schema);
        }

        if (last is not null &&
            AvroSchemaLogicalComparer.Instance.Equals(last.Key.Schema, schema))
        {
            IndexOverflowSchemaIdentity(last, schema);
            return PublishLastDynamicSchemaCache(last, schema);
        }

        if (previous is not null && AvroSchemaLogicalComparer.Instance.Equals(previous.Key.Schema, schema))
        {
            IndexOverflowSchemaIdentity(previous, schema);
            return PublishOverflowDynamicSchemaCache(previous, schema);
        }

        var key = DynamicSchemaKey.Create(schema);
        if (_dynamicSchemaCaches.TryGetValue(key, out DynamicSchemaCache? logicalEntry))
        {
            return PublishStrongDynamicSchemaCache(logicalEntry, schema);
        }

        if (_overflowDynamicSchemaCaches.TryGetValue(key, out DynamicSchemaCache? overflowEntry))
        {
            IndexOverflowSchemaIdentity(overflowEntry, schema);
            return PublishOverflowDynamicSchemaCache(overflowEntry, schema);
        }

        return AddDynamicSchemaCache(schema, key);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private DynamicSchemaCache AddDynamicSchemaCache(
        AvroSchema schema,
        DynamicSchemaKey key)
    {
        lock (_dynamicSchemaCacheMutationLock)
        {
            if (_dynamicSchemaCaches.TryGetValue(key, out DynamicSchemaCache? existingLogicalEntry))
            {
                return PublishStrongDynamicSchemaCache(existingLogicalEntry, schema);
            }

            if (_overflowDynamicSchemaCaches.TryGetValue(key, out DynamicSchemaCache? existingOverflowEntry))
            {
                IndexOverflowSchemaIdentity(existingOverflowEntry, schema);
                return PublishOverflowDynamicSchemaCache(existingOverflowEntry, schema);
            }

            if (_dynamicSchemaCacheCount < _maxCachedSchemas)
            {
                var created = new DynamicSchemaCache(key, isStrong: true);
                _dynamicSchemaCaches.TryAdd(key, created);
                _dynamicSchemaCachesByReference.TryAdd(schema, created);
                _dynamicSchemaCacheCount++;
                return PublishStrongDynamicSchemaCache(created, schema);
            }

            if (_overflowDynamicSchemaCacheCount == _maxOverflowLogicalSchemas)
            {
                DynamicSchemaKey oldest = _overflowDynamicSchemaOrder.Dequeue();
                Volatile.Write(ref _hasEvictedOverflowLogicalSchemas, 1);
                _overflowDynamicSchemaCaches.TryRemove(oldest, out DynamicSchemaCache? evicted);
                Volatile.Write(ref evicted!.IsLogicallyCached, false);
                _weakDynamicSchemaCaches.TryAdd(
                    Volatile.Read(ref evicted.LastSeenSchema),
                    evicted);
                _overflowDynamicSchemaCacheCount--;
            }

            var overflow = new DynamicSchemaCache(key, isStrong: false);
            _overflowDynamicSchemaCaches.TryAdd(key, overflow);
            _overflowDynamicSchemaOrder.Enqueue(key);
            _overflowDynamicSchemaCacheCount++;
            _weakDynamicSchemaCaches.TryAdd(schema, overflow);
            return PublishOverflowDynamicSchemaCache(overflow, schema);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DynamicSchemaCache PublishLastDynamicSchemaCache(
        DynamicSchemaCache entry,
        AvroSchema schema)
    {
        Volatile.Write(ref entry.LastSeenSchema, schema);
        return entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DynamicSchemaCache PublishStrongDynamicSchemaCache(DynamicSchemaCache entry, AvroSchema schema)
    {
        Volatile.Write(ref entry.LastSeenSchema, schema);
        DynamicSchemaCache? last = Volatile.Read(ref _lastDynamicSchemaCache);
        if (!ReferenceEquals(last, entry))
        {
            if (Volatile.Read(ref _hasEvictedOverflowLogicalSchemas) != 0)
            {
                IndexEvictedPreviousDynamicSchemaCache(entry);
            }

            Volatile.Write(ref _previousDynamicSchemaCache, last);
            Volatile.Write(ref _lastDynamicSchemaCache, entry);
        }

        return entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DynamicSchemaCache PublishOverflowDynamicSchemaCache(DynamicSchemaCache entry, AvroSchema schema)
    {
        if (entry.IsStrong)
        {
            return PublishStrongDynamicSchemaCache(entry, schema);
        }

        Volatile.Write(ref entry.LastSeenSchema, schema);
        DynamicSchemaCache? last = Volatile.Read(ref _lastDynamicSchemaCache);
        if (!ReferenceEquals(last, entry))
        {
            if (Volatile.Read(ref _hasEvictedOverflowLogicalSchemas) != 0)
            {
                IndexEvictedPreviousDynamicSchemaCache(entry);
            }

            Volatile.Write(ref _previousDynamicSchemaCache, last);
            Volatile.Write(ref _lastDynamicSchemaCache, entry);
        }

        return entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void IndexEvictedPreviousDynamicSchemaCache(DynamicSchemaCache entry)
    {
        DynamicSchemaCache? previous = Volatile.Read(ref _previousDynamicSchemaCache);
        if (previous is { IsStrong: false } &&
            !ReferenceEquals(previous, entry) &&
            !Volatile.Read(ref previous.IsLogicallyCached))
        {
            _weakDynamicSchemaCaches.TryAdd(
                Volatile.Read(ref previous.LastSeenSchema),
                previous);
        }
    }

    private void IndexOverflowSchemaIdentity(DynamicSchemaCache entry, AvroSchema schema)
    {
        if (!entry.IsStrong)
        {
            _weakDynamicSchemaCaches.TryAdd(schema, entry);
        }
    }

    private sealed class DynamicSchemaCache
    {
        internal DynamicSchemaCache(DynamicSchemaKey key, bool isStrong)
        {
            Key = key;
            LastSeenSchema = key.Schema;
            IsStrong = isStrong;
            IsLogicallyCached = true;
            SubjectSchemaIdCache = new SubjectSchemaIdCache();
            Writer = key.Schema is global::Avro.RecordSchema recordSchema
                ? new AllocationFreeGenericRecordWriter(recordSchema)
                : throw new global::Avro.AvroException(
                    $"GenericRecord serialization requires a record schema but received {key.Schema.Tag}.");
        }

        internal DynamicSchemaKey Key
        {
            get;
        }
        internal AvroSchema LastSeenSchema;
        internal bool IsStrong
        {
            get;
        }
        internal bool IsLogicallyCached;
        internal SubjectSchemaIdCache SubjectSchemaIdCache
        {
            get;
        }
        internal SubjectSchemaIdCache? AssociatedSubjectSchemaIdCache;
        internal AllocationFreeGenericRecordWriter Writer
        {
            get;
        }
    }

    private readonly record struct DynamicSchemaKey(AvroSchema Schema, int LogicalHashCode)
    {
        internal static DynamicSchemaKey Create(AvroSchema schema)
        {
            return new(schema, AvroSchemaLogicalComparer.Instance.GetHashCode(schema));
        }
    }

    private sealed class DynamicSchemaKeyComparer : IEqualityComparer<DynamicSchemaKey>
    {
        internal static readonly DynamicSchemaKeyComparer Instance = new();

        private DynamicSchemaKeyComparer()
        {
        }

        public bool Equals(DynamicSchemaKey x, DynamicSchemaKey y)
        {
            return x.LogicalHashCode == y.LogicalHashCode &&
            AvroSchemaLogicalComparer.Instance.Equals(x.Schema, y.Schema);
        }

        public int GetHashCode(DynamicSchemaKey obj)
        {
            return obj.LogicalHashCode;
        }
    }

    private static AvroSchema? GetSchemaFromType()
    {
        // Check if T implements ISpecificRecord and has a static Schema property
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

    private string GetSubjectName(string topic, bool isKey, AvroSchema schema)
    {
        string recordName = GetRecordName(schema);
        if (_config.CustomSubjectNameStrategy is not null)
        {
            return _config.CustomSubjectNameStrategy.GetSubjectName(topic, recordName, isKey);
        }

        return SubjectNameResolver.GetSubjectName(
            _config.SubjectNameStrategy,
            topic,
            recordName,
            isKey,
            _config.UseLegacySubjectNames);
    }

    private static string GetRecordName(AvroSchema schema)
    {
        return schema is global::Avro.RecordSchema recordSchema
            ? recordSchema.Fullname
            : typeof(T).FullName ?? typeof(T).Name;
    }

    /// <summary>
    /// Disposes the serializer and optionally the underlying Schema Registry client.
    /// </summary>
    private void SubscribeToAssociatedNameInvalidation()
    {
        if (_asyncSubjectNameStrategy is AssociatedNameStrategy associatedNameStrategy)
        {
            AssociatedNameCacheInvalidationTargetRegistration.Register(
                this,
                associatedNameStrategy,
                ClearSubjectSchemaIdCaches);
        }
    }

    private void ClearSubjectSchemaIdCaches()
    {
        InvalidateAssociatedCache(ref _associatedSubjectSchemaIdCache);
        var invalidated = new HashSet<DynamicSchemaCache>(ReferenceEqualityComparer.Instance);
        foreach (DynamicSchemaCache cache in _dynamicSchemaCaches.Values)
        {
            InvalidateAssociatedCache(cache, invalidated);
        }

        foreach (DynamicSchemaCache cache in _overflowDynamicSchemaCaches.Values)
        {
            InvalidateAssociatedCache(cache, invalidated);
        }

        foreach (KeyValuePair<AvroSchema, DynamicSchemaCache> cache in _weakDynamicSchemaCaches)
        {
            InvalidateAssociatedCache(cache.Value, invalidated);
        }
    }

    private static void InvalidateAssociatedCache(
        DynamicSchemaCache cache,
        HashSet<DynamicSchemaCache> invalidated)
    {
        if (!invalidated.Add(cache))
        {
            return;
        }

        InvalidateAssociatedCache(
            ref cache.AssociatedSubjectSchemaIdCache);
    }

    private static void InvalidateAssociatedCache(
        ref SubjectSchemaIdCache? currentCache)
    {
        Volatile.Write(ref currentCache, new SubjectSchemaIdCache());
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
