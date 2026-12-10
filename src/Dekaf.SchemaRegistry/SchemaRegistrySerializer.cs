using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dekaf.Serialization;

namespace Dekaf.SchemaRegistry;

/// <summary>
/// Base serializer that integrates with Schema Registry.
/// Handles the wire format: [magic byte (0)] [schema ID (4 bytes)] [payload].
/// </summary>
/// <remarks>
/// <para>
/// This serializer caches schema IDs in a bounded concurrent cache.
/// The first time a schema is needed for a particular subject, a synchronous blocking call to the
/// Schema Registry is made. After the first fetch, subsequent serialization calls for the same subject
/// use the cached schema ID without any blocking or allocation. Multiple subjects are cached concurrently.
/// </para>
/// <para>
/// The blocking call includes a timeout to prevent indefinite hangs. If the timeout is exceeded,
/// a <see cref="TimeoutException"/> is thrown.
/// </para>
/// </remarks>
/// <typeparam name="T">The type to serialize.</typeparam>
public sealed class SchemaRegistrySerializer<T> :
    ISerializer<T>,
    IAsyncSerializerPreparer<T>,
    IAsyncSerializerPreparationAdmission<T>,
    IPreparedSerializer<T>,
    IAsyncDisposable,
    IAssociatedNameCacheInvalidationTarget
{
    private const byte MagicByte = 0x00;
    private const int MaxAssociatedNameInvalidationRetries = 4;

    /// <summary>
    /// Default timeout for Schema Registry operations (30 seconds).
    /// </summary>
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly Action<T, IBufferWriter<byte>> _serialize;
    private readonly Func<string, Schema> _getSchema;
    private readonly bool _schemaFactoryIgnoresSubject;
    private readonly SubjectNameStrategy _subjectNameStrategy;
    private readonly ISubjectNameStrategy? _customSubjectNameStrategy;
    private readonly IAsyncSubjectNameStrategy? _asyncSubjectNameStrategy;
    private readonly bool _autoRegisterSchemas;
    private readonly bool _normalizeSchemas;
    private readonly bool _useLegacySubjectNames;
    private readonly bool _ownsClient;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private CachedFactorySchema? _subjectIndependentSchema;

    private readonly SchemaResolutionCache<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> _schemaResolutionCache = new();
    private readonly SubjectSchemaCache? _subjectSchemaCache;
    private SubjectSchemaIdCache _subjectSchemaIdCache = new();

    /// <summary>
    /// Creates a new Schema Registry serializer.
    /// </summary>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        Func<string, Schema> getSchema,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            serialize,
            getSchema,
            useLegacySubjectNames: false,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
    }

    /// <summary>
    /// Creates a new Schema Registry serializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="serialize">Action to serialize the value by writing to the provided buffer (without wire format).</param>
    /// <param name="getSchema">Function to get the schema for a type.</param>
    /// <param name="subjectNameStrategy">Strategy for determining subject names.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    /// <param name="useLegacySubjectNames">Whether RecordName and TopicRecordName should use Dekaf's legacy -key/-value suffixes.</param>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        Func<string, Schema> getSchema,
        bool useLegacySubjectNames,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _getSchema = getSchema ?? throw new ArgumentNullException(nameof(getSchema));
        _subjectSchemaCache = new SubjectSchemaCache();
        _subjectNameStrategy = subjectNameStrategy;
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategy(schemaRegistry, subjectNameStrategy);
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _useLegacySubjectNames = useLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        RegisterAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a new Schema Registry serializer whose schema factory is independent of the subject name.
    /// </summary>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        Func<Schema> getSchema,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            serialize,
            getSchema,
            useLegacySubjectNames: false,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
    }

    /// <summary>
    /// Creates a new Schema Registry serializer whose schema factory is independent of the subject name.
    /// </summary>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        Func<Schema> getSchema,
        bool useLegacySubjectNames,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        ArgumentNullException.ThrowIfNull(getSchema);
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _getSchema = _ => getSchema();
        _schemaFactoryIgnoresSubject = true;
        _subjectNameStrategy = subjectNameStrategy;
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategy(schemaRegistry, subjectNameStrategy);
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _useLegacySubjectNames = useLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        RegisterAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a new Schema Registry serializer with a custom subject name strategy.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="serialize">Action to serialize the value by writing to the provided buffer (without wire format).</param>
    /// <param name="getSchema">Function to get the schema for a type.</param>
    /// <param name="customSubjectNameStrategy">Custom strategy for determining subject names.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        Func<string, Schema> getSchema,
        ISubjectNameStrategy customSubjectNameStrategy,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _getSchema = getSchema ?? throw new ArgumentNullException(nameof(getSchema));
        _subjectSchemaCache = new SubjectSchemaCache();
        _customSubjectNameStrategy = customSubjectNameStrategy ?? throw new ArgumentNullException(nameof(customSubjectNameStrategy));
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
    }

    /// <summary>
    /// Creates a new Schema Registry serializer with an asynchronous subject-name strategy.
    /// </summary>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        Func<string, Schema> getSchema,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _getSchema = getSchema ?? throw new ArgumentNullException(nameof(getSchema));
        _subjectSchemaCache = new SubjectSchemaCache();
        _asyncSubjectNameStrategy = asyncSubjectNameStrategy
            ?? throw new ArgumentNullException(nameof(asyncSubjectNameStrategy));
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        RegisterAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a new Schema Registry serializer with a subject-independent schema factory and
    /// an asynchronous subject-name strategy.
    /// </summary>
    public SchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        Action<T, IBufferWriter<byte>> serialize,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        Func<Schema> getSchema,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        ArgumentNullException.ThrowIfNull(getSchema);
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _getSchema = _ => getSchema();
        _schemaFactoryIgnoresSubject = true;
        _asyncSubjectNameStrategy = asyncSubjectNameStrategy
            ?? throw new ArgumentNullException(nameof(asyncSubjectNameStrategy));
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        RegisterAssociatedNameInvalidation();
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
        SubjectSchemaIdCache cache = Volatile.Read(ref _subjectSchemaIdCache);
        if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
        }

        return PrepareCoreAsync(topic, isKey, cache, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask PrepareAsync(
        T value,
        SerializationContext context,
        CancellationToken cancellationToken = default)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            value,
            context.Component == SerializationComponent.Key,
            cancellationToken);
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
            ? new ValueTask<SerializerPreparationAdmission>(ToAdmission(preparation.Result))
            : AwaitAdmissionAsync(preparation);

        static async ValueTask<SerializerPreparationAdmission> AwaitAdmissionAsync(
            ValueTask<ResolvedSchemaContext> pending)
        {
            return ToAdmission(await pending.ConfigureAwait(false));
        }
    }

    public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = GetSchemaForContext(context.Topic, context.Component == SerializationComponent.Key);
        int schemaId = schemaEntry.SchemaId;

        using var payloadLease = new SchemaRegistryBuffers.Lease();
        ArrayBufferWriter<byte> payloadBuffer = payloadLease.Buffer;
        _serialize(value, payloadBuffer);

        ReadOnlyMemory<byte> payload = payloadBuffer.WrittenMemory;
        if (_ruleExecutor is not null)
        {
            var ruleContext = SchemaRegistryRuleContext.Rent(
                context.Topic,
                context.Component,
                schemaId,
                schemaEntry.Subject,
                schemaEntry.Schema,
                SchemaRegistryPayloadFormat.Custom);
            try
            {
                payload = _ruleExecutor.TransformSerializedPayload(payload, ruleContext);
            }
            finally
            {
                ruleContext.Return();
            }
        }

        int totalSize = 1 + 4 + payload.Length;
        Span<byte> span = destination.GetSpan(totalSize);
        span[0] = MagicByte;
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);
        payload.Span.CopyTo(span.Slice(5));
        destination.Advance(totalSize);
    }

    void IAsyncSerializerPreparationAdmission<T>.SerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        in SerializerPreparationAdmission admission)
    {
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = SubjectSchemaIdCache.FromAdmission(
            context.Topic,
            context.Component == SerializationComponent.Key,
            admission);
        SerializeCore(value, ref destination, context, schemaEntry);
    }

    bool IPreparedSerializer<T>.TrySerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context)
    {
        if (!Volatile.Read(ref _subjectSchemaIdCache).TryGet(
            context.Topic,
            context.Component == SerializationComponent.Key,
            out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry))
        {
            return false;
        }

        SerializeCore(value, ref destination, context, schemaEntry);
        return true;
    }

    // Keep the public Serialize body inline; routing it through this helper measured 5.5% slower.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeCore<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int schemaId = schemaEntry.SchemaId;

        using var payloadLease = new SchemaRegistryBuffers.Lease();
        ArrayBufferWriter<byte> payloadBuffer = payloadLease.Buffer;
        _serialize(value, payloadBuffer);

        ReadOnlyMemory<byte> payload = payloadBuffer.WrittenMemory;
        if (_ruleExecutor is not null)
        {
            var ruleContext = SchemaRegistryRuleContext.Rent(
                context.Topic,
                context.Component,
                schemaId,
                schemaEntry.Subject,
                schemaEntry.Schema,
                SchemaRegistryPayloadFormat.Custom);
            try
            {
                payload = _ruleExecutor.TransformSerializedPayload(payload, ruleContext);
            }
            finally
            {
                ruleContext.Return();
            }
        }

        // Write wire format: [0x00] [schema ID] [payload]
        int totalSize = 1 + 4 + payload.Length;
        Span<byte> span = destination.GetSpan(totalSize);

        span[0] = MagicByte;
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);
        payload.Span.CopyTo(span.Slice(5));

        destination.Advance(totalSize);
    }

    private static SerializerPreparationAdmission ToAdmission(
        in ResolvedSchemaContext context)
    {
        return new(context.Subject, context.SchemaId, context.Schema);
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContext(string topic, bool isKey)
    {
        return Volatile.Read(ref _subjectSchemaIdCache).GetOrAdd(
            topic,
            isKey,
            this,
            static (serializer, topic, isKey) => serializer.ResolveSchemaForContext(topic, isKey));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry ResolveSchemaForContext(string topic, bool isKey)
    {
        if (_asyncSubjectNameStrategy is not null)
        {
            throw new InvalidOperationException(
                "The asynchronous subject-name strategy requires PrepareAsync before serialization.");
        }

        return ResolveSchema(topic, isKey);
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry ResolveSchema(string topic, bool isKey)
    {
        ResolvedSubjectSchema resolved = ResolveSubjectAndSchema(topic, isKey);
        SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = ResolveSchemaCached(resolved.Subject, resolved.Schema);
        return new SubjectSchemaIdCache.SubjectSchemaIdCacheEntry(
            new SubjectSchemaIdCache.SubjectSchemaIdCacheKey(topic, isKey),
            resolved.Subject,
            value.SchemaId,
            value.Schema,
            value.SchemaGuidFrame);
    }

    private ValueTask<ResolvedSchemaContext> PrepareCoreAsync(
        string topic,
        bool isKey,
        SubjectSchemaIdCache cache,
        CancellationToken cancellationToken)
    {
        if (_asyncSubjectNameStrategy is not null)
        {
            return PrepareAssociatedCoreAsync(topic, isKey, cache, cancellationToken);
        }

        ResolvedSubjectSchema resolved = ResolveSubjectAndSchema(topic, isKey);
        ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolution = ResolveSchemaAsync(
            resolved.Subject,
            resolved.Schema,
            cancellationToken);
        if (resolution.IsCompletedSuccessfully)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = resolution.Result;
            return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(
                cache.CacheEntry(
                    topic,
                    isKey,
                    resolved.Subject,
                    in value)));
        }

        return AwaitSchemaAsync(topic, isKey, resolved.Subject, cache, resolution);

        static async ValueTask<ResolvedSchemaContext> AwaitSchemaAsync(
            string topic,
            bool isKey,
            string subject,
            SubjectSchemaIdCache cache,
            ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolution)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await resolution.ConfigureAwait(false);
            return ToResolvedContext(cache.CacheEntry(
                topic,
                isKey,
                subject,
                in value));
        }
    }

    private async ValueTask<ResolvedSchemaContext> PrepareAssociatedCoreAsync(
        string topic,
        bool isKey,
        SubjectSchemaIdCache cache,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaxAssociatedNameInvalidationRetries; attempt++)
        {
            ResolvedSubjectSchema resolved = await ResolveAssociatedSubjectAndSchemaAsync(topic, isKey, cancellationToken)
                .ConfigureAwait(false);
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await ResolveSchemaAsync(resolved.Subject, resolved.Schema, cancellationToken)
                .ConfigureAwait(false);
            if (ReferenceEquals(cache, Volatile.Read(ref _subjectSchemaIdCache)))
            {
                SubjectSchemaIdCache.SubjectSchemaIdCacheEntry preparedEntry = cache.CacheEntry(
                    topic,
                    isKey,
                    resolved.Subject,
                    in value);
                if (ReferenceEquals(cache, Volatile.Read(ref _subjectSchemaIdCache)))
                {
                    return ToResolvedContext(preparedEntry);
                }
            }

            cache = Volatile.Read(ref _subjectSchemaIdCache);
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
            {
                return ToResolvedContext(cached);
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing the serializer.");
    }

    private async ValueTask<ResolvedSubjectSchema> ResolveAssociatedSubjectAndSchemaAsync(
        string topic,
        bool isKey,
        CancellationToken cancellationToken)
    {
        string fallbackRecordName = typeof(T).FullName ?? typeof(T).Name;
        string subject = await _asyncSubjectNameStrategy!.GetSubjectNameAsync(
            topic,
            fallbackRecordName,
            isKey,
            cancellationToken).ConfigureAwait(false);

        for (int attempt = 0; attempt < 4; attempt++)
        {
            FactorySchema factorySchema = GetSchema(subject, fallbackRecordName);
            Schema schema = factorySchema.Schema;
            string recordName = factorySchema.RecordName;
            string resolvedSubject = string.Equals(recordName, fallbackRecordName, StringComparison.Ordinal)
                ? subject
                : await _asyncSubjectNameStrategy.GetSubjectNameAsync(
                    topic,
                    recordName,
                    isKey,
                    cancellationToken).ConfigureAwait(false);

            if (_schemaFactoryIgnoresSubject || string.Equals(resolvedSubject, subject, StringComparison.Ordinal))
            {
                return new ResolvedSubjectSchema(resolvedSubject, schema);
            }

            subject = resolvedSubject;
        }

        throw new InvalidOperationException("The schema callback did not resolve to a stable subject name.");
    }

    private ResolvedSubjectSchema ResolveSubjectAndSchema(string topic, bool isKey)
    {
        string fallbackRecordName = typeof(T).FullName ?? typeof(T).Name;
        string subject = GetSubjectName(topic, fallbackRecordName, isKey);

        for (int attempt = 0; attempt < 4; attempt++)
        {
            FactorySchema factorySchema = GetSchema(subject, fallbackRecordName);
            Schema schema = factorySchema.Schema;
            string recordName = factorySchema.RecordName;
            string resolvedSubject = string.Equals(recordName, fallbackRecordName, StringComparison.Ordinal)
                ? subject
                : GetSubjectName(topic, recordName, isKey);

            if (_schemaFactoryIgnoresSubject || string.Equals(resolvedSubject, subject, StringComparison.Ordinal))
            {
                return new ResolvedSubjectSchema(resolvedSubject, schema);
            }

            subject = resolvedSubject;
        }

        throw new InvalidOperationException("The schema callback did not resolve to a stable subject name.");
    }

    private FactorySchema GetSchema(string subject, string fallbackRecordName)
    {
        if (!_schemaFactoryIgnoresSubject)
        {
            return _subjectSchemaCache!.GetOrAdd(subject, fallbackRecordName, _getSchema);
        }

        CachedFactorySchema? cached = Volatile.Read(ref _subjectIndependentSchema);
        if (cached is not null)
        {
            return cached.Value;
        }

        Schema schema = _getSchema(subject);
        var candidate = new CachedFactorySchema(new FactorySchema(
            schema,
            SubjectNameResolver.GetRecordName(schema, fallbackRecordName)));
        return (Interlocked.CompareExchange(ref _subjectIndependentSchema, candidate, null) ?? candidate).Value;
    }

    private sealed class SubjectSchemaCache
    {
        private const int FixedOverflowCapacity = 9;
        private const int TurnoverCapacity = 4;
        private readonly ConcurrentDictionary<string, FactorySchema> _cache = new(StringComparer.Ordinal);
        private readonly CachedSubjectSchema?[] _overflow = new CachedSubjectSchema?[FixedOverflowCapacity];
        private int _cacheCount;
        private int _turnoverCursor = -1;
        private readonly TurnoverSubjectSchema[] _turnover = CreateTurnoverSlots();
        private int _turnoverCount;

        internal FactorySchema GetOrAdd(
            string subject,
            string fallbackRecordName,
            Func<string, Schema> schemaFactory)
        {
            if (_cache.TryGetValue(subject, out FactorySchema cached))
            {
                return cached;
            }

            if (TryGetOverflow(subject, out cached))
            {
                return cached;
            }

            Schema schema = schemaFactory(subject);
            var factorySchema = new FactorySchema(
                schema,
                SubjectNameResolver.GetRecordName(schema, fallbackRecordName));
            if (!TryReserveSlot())
            {
                return PublishOverflow(subject, factorySchema);
            }

            if (_cache.TryAdd(subject, factorySchema))
            {
                return factorySchema;
            }

            Interlocked.Decrement(ref _cacheCount);
            return _cache.TryGetValue(subject, out cached)
                ? cached
                : PublishOverflow(subject, factorySchema);
        }

        private bool TryGetOverflow(string subject, out FactorySchema factorySchema)
        {
            for (int index = 0; index < FixedOverflowCapacity; index++)
            {
                CachedSubjectSchema? cached = Volatile.Read(ref _overflow[index]);
                if (cached is not null && string.Equals(cached.Subject, subject, StringComparison.Ordinal))
                {
                    factorySchema = cached.Value;
                    return true;
                }
            }

            for (int index = 0; index < TurnoverCapacity; index++)
            {
                if (_turnover[index].TryGet(subject, out factorySchema))
                {
                    return true;
                }
            }

            return TryGetRetainedOverflow(subject, out factorySchema);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryGetRetainedOverflow(string subject, out FactorySchema factorySchema)
        {
            for (int index = 0; index < TurnoverCapacity; index++)
            {
                if (_turnover[index].TryGetRetained(subject, out factorySchema))
                {
                    return true;
                }
            }

            factorySchema = default;
            return false;
        }

        private FactorySchema PublishOverflow(string subject, FactorySchema factorySchema)
        {
            CachedSubjectSchema? candidate = null;
            for (int index = 0; index < FixedOverflowCapacity; index++)
            {
                CachedSubjectSchema? cached = Volatile.Read(ref _overflow[index]);
                if (cached is null)
                {
                    candidate ??= new CachedSubjectSchema(subject, factorySchema);
                    cached = Interlocked.CompareExchange(ref _overflow[index], candidate, null);
                    if (cached is null)
                    {
                        return factorySchema;
                    }
                }

                if (string.Equals(cached.Subject, subject, StringComparison.Ordinal))
                {
                    return cached.Value;
                }
            }

            if (Volatile.Read(ref _turnoverCount) >= TurnoverCapacity)
            {
                for (int index = 0; index < TurnoverCapacity; index++)
                {
                    if (_turnover[index].TryGet(subject, out FactorySchema cached))
                    {
                        return cached;
                    }
                }

                if (TryGetRetainedOverflow(subject, out FactorySchema retained))
                {
                    return retained;
                }

                return PublishTurnover(subject, factorySchema);
            }

            for (int index = 0; index < TurnoverCapacity; index++)
            {
                TurnoverSubjectSchema turnover = _turnover[index];
                if (turnover.TryGet(subject, out FactorySchema cached))
                {
                    return cached;
                }

                if (turnover.TryPublishEmpty(subject, factorySchema))
                {
                    Interlocked.Increment(ref _turnoverCount);
                    return factorySchema;
                }

                if (turnover.TryGet(subject, out cached))
                {
                    return cached;
                }
            }

            return PublishTurnover(subject, factorySchema);
        }

        private FactorySchema PublishTurnover(string subject, FactorySchema factorySchema)
        {
            int startIndex = Interlocked.Increment(ref _turnoverCursor);
            for (int attempt = 0; attempt < TurnoverCapacity; attempt++)
            {
                int index = (startIndex + attempt) & (TurnoverCapacity - 1);
                if (_turnover[index].TryPublish(subject, factorySchema))
                {
                    break;
                }
            }

            return factorySchema;
        }

        private static TurnoverSubjectSchema[] CreateTurnoverSlots()
        {
            var slots = new TurnoverSubjectSchema[TurnoverCapacity];
            for (int index = 0; index < slots.Length; index++)
            {
                slots[index] = new TurnoverSubjectSchema();
            }

            return slots;
        }

        private bool TryReserveSlot()
        {
            while (true)
            {
                int count = Volatile.Read(ref _cacheCount);
                if (count >= SubjectSchemaIdCache.MaxCachedEntries)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _cacheCount, count + 1, count) == count)
                {
                    return true;
                }
            }
        }
    }

    private readonly record struct FactorySchema(Schema Schema, string RecordName);

    private sealed class CachedFactorySchema(FactorySchema value)
    {
        internal FactorySchema Value
        {
            get;
        } = value;
    }

    private sealed class CachedSubjectSchema(string subject, FactorySchema value)
    {
        internal string Subject
        {
            get;
        } = subject;
        internal FactorySchema Value
        {
            get;
        } = value;
    }

    private sealed class TurnoverSubjectSchema
    {
        private string? _firstSubject;
        private string? _secondSubject;
        private FactorySchema _firstValue;
        private FactorySchema _secondValue;
        private int _activeIndex;
        private int _version;

        internal bool TryGet(string subject, out FactorySchema value)
        {
            int version = Volatile.Read(ref _version);
            if (version is 0 or 1)
            {
                value = default;
                return false;
            }

            int activeIndex = Volatile.Read(ref _activeIndex);
            string? candidateSubject = activeIndex == 0 ? _firstSubject : _secondSubject;
            FactorySchema candidateValue = activeIndex == 0 ? _firstValue : _secondValue;
            if (activeIndex != Volatile.Read(ref _activeIndex)
                || version != Volatile.Read(ref _version)
                || !string.Equals(candidateSubject, subject, StringComparison.Ordinal))
            {
                value = default;
                return false;
            }

            value = candidateValue;
            return true;
        }

        internal bool TryGetRetained(string subject, out FactorySchema value)
        {
            int version = Volatile.Read(ref _version);
            if (version == 0 || (version & 1) != 0)
            {
                value = default;
                return false;
            }

            int activeIndex = Volatile.Read(ref _activeIndex);
            int retainedIndex = activeIndex ^ 1;
            string? candidateSubject = retainedIndex == 0 ? _firstSubject : _secondSubject;
            FactorySchema candidateValue = retainedIndex == 0 ? _firstValue : _secondValue;
            if (activeIndex != Volatile.Read(ref _activeIndex)
                || version != Volatile.Read(ref _version)
                || !string.Equals(candidateSubject, subject, StringComparison.Ordinal))
            {
                value = default;
                return false;
            }

            value = candidateValue;
            return true;
        }

        internal bool TryPublish(string subject, FactorySchema value)
        {
            int version = Volatile.Read(ref _version);
            if ((version & 1) != 0
                || Interlocked.CompareExchange(ref _version, unchecked(version + 1), version) != version)
            {
                return false;
            }

            // Readers keep using the active buffer while this inactive buffer is populated.
            int nextIndex = Volatile.Read(ref _activeIndex) ^ 1;
            if (nextIndex == 0)
            {
                _firstSubject = subject;
                _firstValue = value;
            }
            else
            {
                _secondSubject = subject;
                _secondValue = value;
            }

            Volatile.Write(ref _activeIndex, nextIndex);
            int publishedVersion = unchecked(version + 2);
            Volatile.Write(ref _version, publishedVersion == 0 ? 2 : publishedVersion);
            return true;
        }

        internal bool TryPublishEmpty(string subject, FactorySchema value)
        {
            if (Interlocked.CompareExchange(ref _version, 1, 0) != 0)
            {
                return false;
            }

            _firstSubject = subject;
            _firstValue = value;
            Volatile.Write(ref _activeIndex, 0);
            Volatile.Write(ref _version, 2);
            return true;
        }
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheValue ResolveSchemaCached(string subject, Schema schema)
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
        Schema schema,
        CancellationToken cancellationToken)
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
        Schema schema)
    {
        return SchemaRegistryOperationTimeout.ExecuteAsync(
            cancellationToken => FetchSchemaAsync(subject, schema, cancellationToken),
            s_schemaRegistryTimeout,
            "Schema Registry resolution timed out.");
    }

    private async Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaAsync(
        string subject,
        Schema schema,
        CancellationToken cancellationToken)
    {
        if (_autoRegisterSchemas)
        {
            int schemaId = _normalizeSchemas
                ? await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    normalize: true,
                    cancellationToken).ConfigureAwait(false)
                : await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    cancellationToken).ConfigureAwait(false);
            Schema registeredSchema = _ruleExecutor is SchemaRegistryRuleExecutor
                ? await _schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken).ConfigureAwait(false)
                : schema;
            return new SubjectSchemaIdCache.SubjectSchemaIdCacheValue(schemaId, registeredSchema);
        }

        RegisteredSchema registered = await _schemaRegistry.GetSchemaBySubjectAsync(
                subject,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new SubjectSchemaIdCache.SubjectSchemaIdCacheValue(
            registered.Id,
            registered.Schema);
    }

    private static ResolvedSchemaContext ToResolvedContext(
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
    {
        return new(entry.Subject!, entry.SchemaId, entry.Schema!);
    }

    private readonly record struct ResolvedSubjectSchema(string Subject, Schema Schema);

    private string GetSubjectName(string topic, string recordName, bool isKey)
    {
        if (_customSubjectNameStrategy is not null)
        {
            return _customSubjectNameStrategy.GetSubjectName(topic, recordName, isKey);
        }

        return SubjectNameResolver.GetSubjectName(
            _subjectNameStrategy,
            topic,
            recordName,
            isKey,
            _useLegacySubjectNames);
    }

    private static IAsyncSubjectNameStrategy? CreateAsyncSubjectNameStrategy(
        ISchemaRegistryClient schemaRegistry,
        SubjectNameStrategy strategy)
    {
        return strategy == SubjectNameStrategy.AssociatedName
            ? new AssociatedNameStrategy(schemaRegistry)
            : null;
    }

    private void RegisterAssociatedNameInvalidation()
    {
        IAsyncSubjectNameStrategy? strategy = _asyncSubjectNameStrategy;
        while (strategy is IDelegatingAsyncSubjectNameStrategy delegating)
        {
            strategy = delegating.InnerStrategy;
        }

        if (strategy is AssociatedNameStrategy associatedNameStrategy)
        {
            associatedNameStrategy.RegisterCacheInvalidationTarget(this);
        }
    }

    void IAssociatedNameCacheInvalidationTarget.InvalidateAssociatedNameCache()
    {
        Volatile.Write(ref _subjectSchemaIdCache, new SubjectSchemaIdCache());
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

/// Non-generic holder for the thread-local serialization buffer.
/// Kept outside SchemaRegistrySerializer&lt;T&gt; so all generic instantiations
/// share one buffer per thread rather than one per (type × thread).
internal static class SchemaRegistryBuffers
{
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? s_threadPayloadBuffer;

    // Remove active storage from the cache until every user callback has completed.
    // Nested calls, including other T and JSON serializers, borrow independent storage.
    internal readonly struct Lease : IDisposable
    {
        internal ArrayBufferWriter<byte> Buffer
        {
            get;
        }

        // Avoid an out-of-line struct constructor and its checked reference write on every message.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Lease()
        {
            Buffer = s_threadPayloadBuffer ?? new ArrayBufferWriter<byte>(initialCapacity: 4096);
            s_threadPayloadBuffer = null;
            Buffer.ResetWrittenCount();
        }

        public void Dispose()
        {
            s_threadPayloadBuffer = Buffer.Capacity <= 1024 * 1024 ? Buffer : null;
        }
    }
}

/// <summary>
/// Base deserializer that integrates with Schema Registry.
/// Handles the wire format: [magic byte (0)] [schema ID (4 bytes)] [payload].
/// </summary>
/// <remarks>
/// <para>
/// This deserializer fetches the schema from Schema Registry on first access for each schema ID.
/// Schemas are cached internally by the Schema Registry client after first fetch.
/// </para>
/// <para>
/// The blocking call includes a timeout to prevent indefinite hangs. If the timeout is exceeded,
/// a <see cref="TimeoutException"/> is thrown.
/// </para>
/// </remarks>
/// <typeparam name="T">The type to deserialize.</typeparam>
public sealed class SchemaRegistryDeserializer<T> :
    IDeserializer<T>,
    IAsyncDeserializerPreparer<T>,
    IAsyncDeserializerPreparationRequirement,
    IAsyncDisposable
{
    private const byte MagicByte = 0x00;
    private static readonly string s_fallbackRecordName = typeof(T).FullName ?? typeof(T).Name;

    /// <summary>
    /// Default timeout for Schema Registry operations (30 seconds).
    /// </summary>
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly Func<ReadOnlyMemory<byte>, Schema, T> _deserialize;
    private readonly bool _ownsClient;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private readonly DeserializerSubjectNameCache? _subjectNames;
    private readonly SchemaRegistryMigrationRunner? _migrationRunner;

    /// <summary>
    /// Creates a new Schema Registry deserializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="deserialize">Function to deserialize bytes to value using the schema.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    public SchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        Func<byte[], Schema, T> deserialize,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(
            schemaRegistry,
            (ReadOnlyMemory<byte> payload, Schema schema) => deserialize(payload.ToArray(), schema),
            ownsClient,
            ruleExecutor,
            config: null)
    {
    }

    /// <summary>
    /// Creates a new Schema Registry deserializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="deserialize">Function to deserialize bytes to value using the schema.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    internal SchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        Func<ReadOnlyMemory<byte>, Schema, T> deserialize,
        bool ownsClient,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        SchemaRegistryDeserializerConfig? config = null)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _deserialize = deserialize ?? throw new ArgumentNullException(nameof(deserialize));
        if (config is
            {
                IsSchemaIdStrategyConfigured: true,
                SchemaIdStrategy: not SchemaIdDeserializerStrategy.Prefix
            })
        {
            throw new ArgumentException(
                $"{nameof(SchemaRegistryDeserializerConfig.SchemaIdStrategy)} must be Prefix for the generic deserializer.",
                nameof(config));
        }

        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _subjectNames = DeserializerSubjectNameCache.Create(schemaRegistry, config);
        if (config?.UseLatestVersion == true)
        {
            (_migrationRunner, _ruleExecutor) = SchemaRegistryMigrationRunner.Create(
                schemaRegistry,
                ruleExecutor,
                s_schemaRegistryTimeout);
        }
    }

    bool IAsyncDeserializerPreparationRequirement.RequiresPreparation =>
        _ruleExecutor is not null && _subjectNames is { RequiresPreparation: true };

    ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value }
            || _ruleExecutor is null
            || _subjectNames is not { RequiresPreparation: true }
            || !DeserializerSubjectNameCache.TryReadSchemaId(data, out int schemaId))
        {
            return default;
        }

        return _subjectNames.PrepareAsync(
            _schemaRegistry,
            schemaId,
            context.Topic,
            context.Component == SerializationComponent.Key,
            s_fallbackRecordName,
            cancellationToken);
    }

    bool IAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        out T value)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            value = default!;
            return true;
        }

        string? preparedSubject = null;
        if (_ruleExecutor is not null
            && _subjectNames is { RequiresPreparation: true } subjectNames
            && DeserializerSubjectNameCache.TryReadSchemaId(data, out int schemaId))
        {
            if (!subjectNames.TryGetPreparedSubject(
                    schemaId,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    out DeserializerSubjectNameCache.PreparedSubject prepared))
            {
                value = default!;
                return false;
            }

            preparedSubject = prepared.Subject;
        }

        value = preparedSubject is null
            ? Deserialize(data, context)
            : DeserializePrepared(data, context, preparedSubject);
        return true;
    }

    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default!;
        }

        ReadOnlySpan<byte> span = data.Span;

        if (span.Length < 5)
        {
            throw new InvalidOperationException("Message too short to contain Schema Registry wire format");
        }

        if (span[0] != MagicByte)
        {
            throw new InvalidOperationException($"Unknown magic byte: {span[0]}. Expected Schema Registry format.");
        }

        int schemaId = BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4));

        ReadOnlyMemory<byte> payload = data.Slice(5);
        Schema schema;
        if (_ruleExecutor is not null)
        {
            string subject;
            if (_subjectNames is null)
            {
                subject = SubjectNameResolver.GetTopicSubjectName(
                    context.Topic,
                    context.Component == SerializationComponent.Key);
            }
            else
            {
                schema = _schemaRegistry.GetSchemaSync(schemaId, s_schemaRegistryTimeout);
                subject = GetSubjectName(schemaId, schema, context);
            }

            schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            if (_migrationRunner is null)
            {
                var ruleContext = SchemaRegistryRuleContext.Rent(
                    context.Topic,
                    context.Component,
                    schemaId,
                    subject,
                    schema,
                    SchemaRegistryPayloadFormat.Custom);
                try
                {
                    payload = _ruleExecutor!.TransformDeserializedPayload(payload, ruleContext);
                }
                finally
                {
                    ruleContext.Return();
                }
            }
            else
            {
                SchemaRegistryMigrationRunner.MigrationResult migration = _migrationRunner.Transform(
                    payload,
                    schemaId,
                    subject,
                    schema,
                    context,
                    SchemaRegistryPayloadFormat.Custom);
                payload = migration.Payload;
                schema = migration.ReaderSchema.Schema;
            }
        }
        else
        {
            schema = _schemaRegistry.GetSchemaSync(schemaId, s_schemaRegistryTimeout);
        }

        return _deserialize(payload, schema);
    }

    private T DeserializePrepared(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        string subject)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default!;
        }

        ReadOnlySpan<byte> span = data.Span;

        if (span.Length < 5)
        {
            throw new InvalidOperationException("Message too short to contain Schema Registry wire format");
        }

        if (span[0] != MagicByte)
        {
            throw new InvalidOperationException($"Unknown magic byte: {span[0]}. Expected Schema Registry format.");
        }

        int schemaId = BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4));
        ReadOnlyMemory<byte> payload = data.Slice(5);
        Schema schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
        if (_migrationRunner is null)
        {
            var ruleContext = SchemaRegistryRuleContext.Rent(
                context.Topic,
                context.Component,
                schemaId,
                subject,
                schema,
                SchemaRegistryPayloadFormat.Custom);
            try
            {
                payload = _ruleExecutor!.TransformDeserializedPayload(payload, ruleContext);
            }
            finally
            {
                ruleContext.Return();
            }
        }
        else
        {
            SchemaRegistryMigrationRunner.MigrationResult migration = _migrationRunner.Transform(
                payload,
                schemaId,
                subject,
                schema,
                context,
                SchemaRegistryPayloadFormat.Custom);
            payload = migration.Payload;
            schema = migration.ReaderSchema.Schema;
        }

        return _deserialize(payload, schema);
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

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Factory methods for Schema Registry deserializers.
/// </summary>
public static class SchemaRegistryDeserializer
{
    /// <summary>
    /// Creates a Schema Registry deserializer that receives the payload as ReadOnlyMemory without copying it.
    /// </summary>
    /// <typeparam name="T">The type to deserialize.</typeparam>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="deserialize">Function to deserialize bytes to value using the schema.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    /// <returns>The deserializer.</returns>
    public static SchemaRegistryDeserializer<T> Create<T>(
        ISchemaRegistryClient schemaRegistry,
        Func<ReadOnlyMemory<byte>, Schema, T> deserialize,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
    {
        return new(schemaRegistry, deserialize, ownsClient, ruleExecutor);
    }

    /// <summary>
    /// Creates a zero-copy Schema Registry deserializer with subject-name configuration for read rules.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="config" /> explicitly selects an identity strategy other than
    /// <see cref="SchemaIdDeserializerStrategy.Prefix" />.
    /// </exception>
    public static SchemaRegistryDeserializer<T> Create<T>(
        ISchemaRegistryClient schemaRegistry,
        Func<ReadOnlyMemory<byte>, Schema, T> deserialize,
        SchemaRegistryDeserializerConfig config,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new SchemaRegistryDeserializer<T>(schemaRegistry, deserialize, ownsClient, ruleExecutor, config);
    }
}

/// <summary>
/// Strategy for determining the subject name.
/// </summary>
public enum SubjectNameStrategy
{
    /// <summary>
    /// Subject name is the topic name with -key or -value suffix.
    /// </summary>
    TopicName,

    /// <summary>
    /// Subject name is the fully qualified record name.
    /// </summary>
    RecordName,

    /// <summary>
    /// Subject name is topic-recordname.
    /// </summary>
    TopicRecordName,

    /// <summary>
    /// Resolve the subject asynchronously from a Schema Registry topic association.
    /// A custom strategy takes precedence when both are configured.
    /// </summary>
    AssociatedName
}
