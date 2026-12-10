using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Avro;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.SchemaRegistry.Avro.Poco;

/// <summary>Schema Registry serializer backed by a generated POCO Avro codec.</summary>
public sealed class AvroPocoSchemaRegistrySerializer<T, TCodec>
    : ISerializer<T>, IAsyncSerializerPreparer<T>, IAsyncSerializerPreparationAdmission<T>,
      IPreparedSerializer<T>,
      IRecordHeaderSerializer, IAsyncDisposable
    where TCodec : struct, IAvroPocoCodec<T>
{
    private const byte MagicByte = 0;
    private const int WireHeaderSize = 5;
    private const int MaxAssociatedNameInvalidationRetries = 4;
    private const int InitialPayloadSize = 256;
    private const int MaxRetainedPayloadSize = 1024 * 1024;
    private const byte StableRetainedPayloadPattern = 0;
    private const byte StableOversizedPayloadPattern = 2;
    private const byte OversizedThenRetainedPayloadPattern = 3;
    private const byte RetainedThenOversizedPayloadPattern = 4;
    private static readonly TimeSpan s_registryTimeout = TimeSpan.FromSeconds(30);

    [ThreadStatic]
    private static int s_threadRetainedPayloadSizeHint;

    [ThreadStatic]
    private static int s_threadOversizedPayloadSizeHint;

    [ThreadStatic]
    private static byte s_threadPayloadPattern;

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly AvroSerializerConfig _config;
    private readonly SchemaIdSerializerStrategy _schemaIdStrategy;
    private readonly SchemaSelectionMode _schemaSelectionMode;
    private readonly IAsyncSubjectNameStrategy? _asyncSubjectNameStrategy;
    private readonly bool _ownsClient;
    private readonly RegistrySchema _schema;
    private readonly SubjectSchemaIdCache _subjectCache = new();
    private readonly SchemaResolutionCache<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> _resolutionCache = new();
    private readonly AvroTaggedFieldTransformerProvider _taggedFieldTransformers;
    private readonly AvroInlineRuleValidatorProvider? _inlineRuleValidators;
    private long _lastInlineValidationDecision = -1;
    private AvroPocoSerializerBufferState? _primaryRuleBuffer;
    private ConditionalWeakTable<Thread, AvroPocoSerializerBufferState>? _additionalRuleBuffers;
    private SubjectSchemaIdCache? _associatedSubjectCache;

    bool IRecordHeaderSerializer.ProducesRecordHeaders =>
        _schemaIdStrategy == SchemaIdSerializerStrategy.Header;

    /// <summary>Creates a generated POCO Avro serializer.</summary>
    /// <remarks>
    /// In trimmed and NativeAOT apps, <see cref="AvroSerializerConfig.RuleExecutor"/> and
    /// <see cref="AvroSerializerConfig.ValidationRulesExecution"/> are not supported: rule processing parses
    /// schemas with Apache.Avro, which uses Newtonsoft.Json reflection. Without them the serializer reaches no
    /// Apache.Avro code and publishes without trim or AOT warnings.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// Rules or inline validation are configured in a trimmed or NativeAOT app (see <c>DekafAvroPocoRulesSupport</c>).
    /// </exception>
    public AvroPocoSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        AvroSerializerConfig? config = null,
        bool ownsClient = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _config = config ?? new AvroSerializerConfig();
        ArgumentOutOfRangeException.ThrowIfLessThan(_config.MaxSchemaDocumentDepth, 1);
        _schemaIdStrategy = _config.SchemaIdStrategy;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            _config.UseSchemaId,
            _config.UseLatestVersion,
            _config.AutoRegisterSchemas);
        if (_schemaIdStrategy is not (SchemaIdSerializerStrategy.Prefix or SchemaIdSerializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(config), _schemaIdStrategy, "Unknown schema identity strategy.");
        }

        if (AvroPocoRuleSupport.IsSupported)
        {
            _taggedFieldTransformers = new AvroTaggedFieldTransformerProvider(_config.MaxSchemaDocumentDepth);
            _inlineRuleValidators = AvroValidationConfiguration.Create(
                schemaRegistry,
                _config.ValidationRulesExecution,
                _config.RuleExecutor,
                _config.MaxSchemaDocumentDepth);
        }
        else
        {
            AvroPocoRuleSupport.ThrowIfConfigured(
                _config.RuleExecutor,
                _config.ValidationRulesExecution,
                migrations: false);
            _taggedFieldTransformers = null!;
        }

        if (_config.CustomSubjectNameStrategy is null)
        {
            _asyncSubjectNameStrategy = _config.AsyncSubjectNameStrategy
                ?? (_config.SubjectNameStrategy == SubjectNameStrategy.AssociatedName
                    ? new AssociatedNameStrategy(schemaRegistry)
                    : null);
        }

        _ownsClient = ownsClient;
        _schema = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = TCodec.SchemaJson
        };
        if (_asyncSubjectNameStrategy is not null)
        {
            _associatedSubjectCache = new SubjectSchemaIdCache();
        }

        if (_asyncSubjectNameStrategy is AssociatedNameStrategy associatedNameStrategy)
        {
            AssociatedNameCacheInvalidationTargetRegistration.Register(
                this,
                associatedNameStrategy,
                InvalidateAssociatedSubjectSchemaCache);
        }
    }

    /// <summary>Prepares one topic/component and returns its Schema Registry ID.</summary>
    public async Task<int> WarmupAsync(
        string topic,
        bool isKey = false,
        CancellationToken cancellationToken = default)
    {
        ResolvedSchemaContext resolved = await PrepareAsync(topic, isKey, cancellationToken).ConfigureAwait(false);
        return resolved.SchemaId;
    }

    /// <summary>Resolves the subject and schema ID asynchronously.</summary>
    public ValueTask<ResolvedSchemaContext> PrepareAsync(
        string topic,
        bool isKey = false,
        CancellationToken cancellationToken = default)
    {
        SubjectSchemaIdCache cache = _subjectCache;
        ValueTask<ResolvedSchemaContext> preparation;
        if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            preparation = new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
            return PrepareInlineValidationAsync(preparation, cancellationToken);
        }

        if (_asyncSubjectNameStrategy is not null)
        {
            cache = Volatile.Read(ref _associatedSubjectCache)!;
            if (cache.TryGet(topic, isKey, out cached))
            {
                preparation = new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
            }
            else
            {
                preparation = PrepareAssociatedCoreAsync(
                    topic,
                    isKey,
                    cache,
                    cancellationToken);
            }

            return PrepareInlineValidationAsync(preparation, cancellationToken);
        }

        string subject = GetSubjectName(topic, isKey);
        ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolution = ResolveSchemaAsync(subject, cancellationToken);
        if (resolution.IsCompletedSuccessfully)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = resolution.Result;
            preparation = new ValueTask<ResolvedSchemaContext>(ToResolvedContext(
                cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value)));
        }
        else
        {
            preparation = AwaitResolutionAsync(topic, isKey, subject, cache, resolution);
        }

        return PrepareInlineValidationAsync(preparation, cancellationToken);
    }

    private ValueTask<ResolvedSchemaContext> PrepareInlineValidationAsync(
        ValueTask<ResolvedSchemaContext> preparation,
        CancellationToken cancellationToken)
    {
        // Trimmed and NativeAOT publishes compile the feature check as false, removing the Apache.Avro validation path.
        if (!AvroPocoRuleSupport.IsSupported || _inlineRuleValidators is null)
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
                GeneratedSchema.Value,
                cancellationToken);
            if (validationPreparation.IsCompletedSuccessfully)
            {
                CacheInlineValidationDecision(resolved.SchemaId, validationPreparation.Result);
                return new ValueTask<ResolvedSchemaContext>(resolved);
            }

            return AwaitValidationCompletionAsync(this, resolved, validationPreparation);
        }

        return AwaitPreparationAndValidationAsync(this, preparation, cancellationToken);

        static async ValueTask<ResolvedSchemaContext> AwaitValidationCompletionAsync(
            AvroPocoSchemaRegistrySerializer<T, TCodec> serializer,
            ResolvedSchemaContext resolved,
            ValueTask<AvroInlineRuleValidator> pending)
        {
            AvroInlineRuleValidator validator = await pending.ConfigureAwait(false);
            serializer.CacheInlineValidationDecision(resolved.SchemaId, validator);
            return resolved;
        }

        static async ValueTask<ResolvedSchemaContext> AwaitPreparationAndValidationAsync(
            AvroPocoSchemaRegistrySerializer<T, TCodec> serializer,
            ValueTask<ResolvedSchemaContext> pending,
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
                    GeneratedSchema.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            serializer.CacheInlineValidationDecision(resolved.SchemaId, validator);
            return resolved;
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
            string subject = await _asyncSubjectNameStrategy!.GetSubjectNameAsync(
                    topic,
                    TCodec.FullName,
                    isKey,
                    cancellationToken)
                .ConfigureAwait(false);
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await ResolveSchemaAsync(subject, cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(cache, Volatile.Read(ref _associatedSubjectCache)))
            {
                SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached = cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value);
                if (ReferenceEquals(cache, Volatile.Read(ref _associatedSubjectCache)))
                {
                    return ToResolvedContext(cached);
                }
            }

            cache = Volatile.Read(ref _associatedSubjectCache)!;
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry current))
            {
                return ToResolvedContext(current);
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing the generated Avro serializer.");
    }

    /// <inheritdoc />
    public ValueTask PrepareAsync(
        T value,
        SerializationContext context,
        CancellationToken cancellationToken = default)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            context.Component == SerializationComponent.Key,
            cancellationToken);
        if (preparation.IsCompletedSuccessfully)
        {
            _ = preparation.Result;
            return ValueTask.CompletedTask;
        }

        return AwaitPreparationAsync(preparation);
    }

    ValueTask<SerializerPreparationAdmission>
        IAsyncSerializerPreparationAdmission<T>.PrepareForSerializationAsync(
            T value,
            SerializationContext context,
            CancellationToken cancellationToken)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            context.Component == SerializationComponent.Key,
            cancellationToken);
        return preparation.IsCompletedSuccessfully
            ? new ValueTask<SerializerPreparationAdmission>(
                ToAdmission(preparation.Result))
            : AwaitAdmissionAsync(this, preparation);

        static async ValueTask<SerializerPreparationAdmission> AwaitAdmissionAsync(
            AvroPocoSchemaRegistrySerializer<T, TCodec> serializer,
            ValueTask<ResolvedSchemaContext> pending)
        {
            return serializer.ToAdmission(await pending.ConfigureAwait(false));
        }
    }

    /// <inheritdoc />
    public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        if (default(T) is null && value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry = GetSchemaForContext(
            context.Topic,
            context.Component == SerializationComponent.Key);
        AvroInlineRuleValidator? inlineValidator = null;
        // The JIT folds the feature check away; trimmed and NativeAOT publishes fold it, removing the rule paths below.
        if (!AvroPocoRuleSupport.IsSupported ||
            (_config.RuleExecutor is null &&
             (_inlineRuleValidators is null ||
              (inlineValidator = GetInlineValidator(entry.SchemaId, entry.Schema!)) is null)))
        {
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                SerializeDirect(value, ref destination, entry.SchemaId);
            }
            else
            {
                SerializeDirectWithHeader(value, ref destination, context, entry);
            }

            return;
        }

        if (_config.RuleExecutor is null || entry.Schema!.RuleSet is null)
        {
            SerializeWithRules(value, ref destination, context, entry, _config.RuleExecutor, inlineValidator);
            return;
        }

        SerializeWithTaggedRules(
            value,
            ref destination,
            context,
            entry,
            _config.RuleExecutor!,
            _taggedFieldTransformers);
    }

    void IAsyncSerializerPreparationAdmission<T>.SerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        in SerializerPreparationAdmission admission)
    {
        if (default(T) is null && value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry = SubjectSchemaIdCache.FromAdmission(
            context.Topic,
            context.Component == SerializationComponent.Key,
            admission);
        SerializeCore(value, ref destination, context, entry);
    }

    bool IPreparedSerializer<T>.TrySerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context)
    {
        if (default(T) is null && value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        // Inline validation is prepared per schema, which only PrepareAsync checks.
        if (AvroPocoRuleSupport.IsSupported && _inlineRuleValidators is not null)
        {
            return false;
        }

        bool isKey = context.Component == SerializationComponent.Key;
        if (!_subjectCache.TryGet(context.Topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
            && (_asyncSubjectNameStrategy is null
                || !Volatile.Read(ref _associatedSubjectCache)!.TryGet(context.Topic, isKey, out entry)))
        {
            return false;
        }

        SerializeCore(value, ref destination, context, entry);
        return true;
    }

    // Keep the public Serialize body inline; routing it through this helper measured 5.5% slower.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeCore<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        AvroInlineRuleValidator? inlineValidator = null;
        // The JIT folds the feature check away; trimmed and NativeAOT publishes fold it, removing the rule paths below.
        if (!AvroPocoRuleSupport.IsSupported ||
            (_config.RuleExecutor is null &&
             (_inlineRuleValidators is null ||
              (inlineValidator = GetInlineValidator(entry.SchemaId, entry.Schema!)) is null)))
        {
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                SerializeDirect(value, ref destination, entry.SchemaId);
            }
            else
            {
                SerializeDirectWithHeader(value, ref destination, context, entry);
            }

            return;
        }

        if (_config.RuleExecutor is null || entry.Schema!.RuleSet is null)
        {
            SerializeWithRules(value, ref destination, context, entry, _config.RuleExecutor, inlineValidator);
            return;
        }

        SerializeWithTaggedRules(
            value,
            ref destination,
            context,
            entry,
            _config.RuleExecutor!,
            _taggedFieldTransformers);
    }

    private SerializerPreparationAdmission ToAdmission(in ResolvedSchemaContext context)
    {
        byte[]? schemaGuidFrame = _schemaIdStrategy == SchemaIdSerializerStrategy.Header
            ? context.SchemaGuidFrame
            : null;
        return new(context.Subject, context.SchemaId, context.Schema, schemaGuidFrame);
    }

    private static async ValueTask AwaitPreparationAsync(ValueTask<ResolvedSchemaContext> preparation)
    {
        _ = await preparation.ConfigureAwait(false);
    }

    private static async ValueTask<ResolvedSchemaContext> AwaitResolutionAsync(
        string topic,
        bool isKey,
        string subject,
        SubjectSchemaIdCache cache,
        ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolution)
    {
        SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await resolution.ConfigureAwait(false);
        return ToResolvedContext(
            cache.CacheEntry(
                topic,
                isKey,
                subject,
                in value));
    }

    private static ResolvedSchemaContext ToResolvedContext(SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
    {
        return new(entry.Subject!, entry.SchemaId, entry.Schema!)
        {
            SchemaGuidFrame = entry.SchemaGuidFrame
        };
    }

    private static void SerializeDirect<TWriter>(T value, ref TWriter destination, int schemaId)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int payloadSize = GetPredictedDirectPayloadSize();
        while (true)
        {
            Memory<byte> memory = destination.GetMemory(WireHeaderSize + payloadSize);
            var writer = new AvroValueWriter(memory.Span.Slice(WireHeaderSize));
            TCodec.Write(ref writer, value);
            if (!writer.IsComplete)
            {
                payloadSize = Grow(payloadSize);
                continue;
            }

            Span<byte> span = memory.Span;
            span[0] = MagicByte;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);
            destination.Advance(WireHeaderSize + writer.WrittenCount);
            RecordDirectPayloadLength(writer.WrittenCount);
            return;
        }
    }

    private static void SerializeDirectWithHeader<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int payloadSize = GetPredictedDirectPayloadSize();
        while (true)
        {
            Memory<byte> memory = destination.GetMemory(payloadSize);
            var writer = new AvroValueWriter(memory.Span);
            TCodec.Write(ref writer, value);
            if (!writer.IsComplete)
            {
                payloadSize = Grow(payloadSize);
                continue;
            }

            SchemaIdentitySerialization.WriteIdentity(
                memory.Span,
                context,
                in entry,
                SchemaIdSerializerStrategy.Header);
            destination.Advance(writer.WrittenCount);
            RecordDirectPayloadLength(writer.WrittenCount);
            return;
        }
    }

    private static int GetPredictedDirectPayloadSize()
    {
        byte pattern = s_threadPayloadPattern;
        int sizeHint = pattern is StableOversizedPayloadPattern or OversizedThenRetainedPayloadPattern
            ? s_threadOversizedPayloadSizeHint
            : s_threadRetainedPayloadSizeHint;
        return sizeHint is > 0 ? sizeHint : InitialPayloadSize;
    }

    private static void RecordDirectPayloadLength(int length)
    {
        byte pattern = s_threadPayloadPattern;
        if (length > MaxRetainedPayloadSize)
        {
            s_threadOversizedPayloadSizeHint = length;
            if (pattern != StableOversizedPayloadPattern)
            {
                s_threadPayloadPattern =
                    pattern is OversizedThenRetainedPayloadPattern or StableRetainedPayloadPattern
                        ? RetainedThenOversizedPayloadPattern
                        : StableOversizedPayloadPattern;
            }

            return;
        }

        s_threadRetainedPayloadSizeHint = Math.Max(InitialPayloadSize, length);
        if (pattern != StableRetainedPayloadPattern)
        {
            s_threadPayloadPattern =
                pattern is StableOversizedPayloadPattern or RetainedThenOversizedPayloadPattern
                    ? OversizedThenRetainedPayloadPattern
                    : StableRetainedPayloadPattern;
        }
    }

    private void SerializeWithRules<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry,
        ISchemaRegistryRuleExecutor? ruleExecutor,
        AvroInlineRuleValidator? inlineValidator)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        AvroPocoSerializerBufferState bufferState = GetRuleBufferState();
        byte[] buffer = GetRuleBuffer(bufferState, out bool bufferIsPooled, out bool ownsBufferLease);
        try
        {
            int length;
            while (true)
            {
                var writer = new AvroValueWriter(buffer);
                TCodec.Write(ref writer, value);
                if (writer.IsComplete)
                {
                    length = writer.WrittenCount;
                    RecordRulePayloadLength(bufferState, length);
                    break;
                }

                int nextLength = Grow(buffer.Length);
                bool nextBufferIsPooled = bufferIsPooled || nextLength > MaxRetainedPayloadSize;
                byte[] nextBuffer = nextBufferIsPooled
                    ? ArrayPool<byte>.Shared.Rent(nextLength)
                    : GC.AllocateUninitializedArray<byte>(nextLength);
                if (bufferIsPooled)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                else if (!nextBufferIsPooled)
                {
                    RetainRuleBuffer(bufferState, nextBuffer);
                }

                buffer = nextBuffer;
                bufferIsPooled = nextBufferIsPooled;
            }

            var payload = new ReadOnlyMemory<byte>(buffer, 0, length);
            if (ruleExecutor is null)
            {
                inlineValidator!.Validate(
                    payload,
                    entry.SchemaId,
                    _config.ValidationRulesFailFast);
            }
            else
            {
                var ruleContext = SchemaRegistryRuleContext.Rent(
                    context.Topic,
                    context.Component,
                    entry.SchemaId,
                    entry.Subject!,
                    entry.Schema!,
                    SchemaRegistryPayloadFormat.Avro);
                try
                {
                    payload = TransformSerializedPayload(payload, ruleContext, entry);
                }
                finally
                {
                    ruleContext.Return();
                }
            }

            int payloadOffset = SchemaIdentitySerialization.GetPayloadOffset(_schemaIdStrategy);
            Span<byte> output = destination.GetSpan(payloadOffset + payload.Length);
            SchemaIdentitySerialization.WriteIdentity(
                output,
                context,
                in entry,
                _schemaIdStrategy);
            payload.Span.CopyTo(output[payloadOffset..]);
            destination.Advance(payloadOffset + payload.Length);
        }
        finally
        {
            if (ownsBufferLease)
            {
                bufferState.RuleBufferInUse = false;
            }

            if (bufferIsPooled)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AvroInlineRuleValidator? GetInlineValidator(int schemaId, RegistrySchema registrySchema)
    {
        long cached = Volatile.Read(ref _lastInlineValidationDecision);
        if (cached >= 0 && (int)(cached >> 1) == schemaId && (cached & 1) == 0)
        {
            return null;
        }

        AvroInlineRuleValidator validator = _inlineRuleValidators!.RegisterSerializerSchema(registrySchema, GeneratedSchema.Value);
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

    private void SerializeWithTaggedRules<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry,
        ISchemaRegistryRuleExecutor ruleExecutor,
        AvroTaggedFieldTransformerProvider taggedFieldTransformers)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        AvroPocoSerializerBufferState bufferState = GetRuleBufferState();
        byte[] buffer = GetRuleBuffer(bufferState, out bool bufferIsPooled, out bool ownsBufferLease);
        try
        {
            int length;
            while (true)
            {
                var writer = new AvroValueWriter(buffer);
                TCodec.Write(ref writer, value);
                if (writer.IsComplete)
                {
                    length = writer.WrittenCount;
                    RecordRulePayloadLength(bufferState, length);
                    break;
                }

                int nextLength = Grow(buffer.Length);
                bool nextBufferIsPooled = bufferIsPooled || nextLength > MaxRetainedPayloadSize;
                byte[] nextBuffer = nextBufferIsPooled
                    ? ArrayPool<byte>.Shared.Rent(nextLength)
                    : GC.AllocateUninitializedArray<byte>(nextLength);
                if (bufferIsPooled)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                else if (!nextBufferIsPooled)
                {
                    RetainRuleBuffer(bufferState, nextBuffer);
                }

                buffer = nextBuffer;
                bufferIsPooled = nextBufferIsPooled;
            }

            var payload = new ReadOnlyMemory<byte>(buffer, 0, length);
            payload = TransformWithTaggedFields(
                payload,
                context,
                entry,
                ruleExecutor,
                taggedFieldTransformers);

            int payloadOffset = SchemaIdentitySerialization.GetPayloadOffset(_schemaIdStrategy);
            Span<byte> output = destination.GetSpan(payloadOffset + payload.Length);
            SchemaIdentitySerialization.WriteIdentity(
                output,
                context,
                in entry,
                _schemaIdStrategy);
            payload.Span.CopyTo(output[payloadOffset..]);
            destination.Advance(payloadOffset + payload.Length);
        }
        finally
        {
            if (ownsBufferLease)
            {
                bufferState.RuleBufferInUse = false;
            }

            if (bufferIsPooled)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private ReadOnlyMemory<byte> TransformWithTaggedFields(
        ReadOnlyMemory<byte> payload,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry,
        ISchemaRegistryRuleExecutor ruleExecutor,
        AvroTaggedFieldTransformerProvider taggedFieldTransformers)
    {
        AvroTaggedFieldTransformer.WorkspaceOperation taggedWorkspaceOperation = AvroTaggedFieldTransformerProvider.BeginOperation();
        try
        {
            var ruleContext = SchemaRegistryRuleContext.RentWithTaggedFieldTransformer(
                context.Topic,
                context.Component,
                entry.SchemaId,
                entry.Subject!,
                entry.Schema!,
                SchemaRegistryPayloadFormat.Avro,
                taggedFieldTransformers.Get(entry.Schema!, GeneratedSchema.Value));
            try
            {
                return TransformSerializedPayload(payload, ruleContext, entry);
            }
            finally
            {
                ruleContext.Return();
            }
        }
        finally
        {
            taggedWorkspaceOperation.Dispose();
        }
    }

    private ReadOnlyMemory<byte> TransformSerializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
    {
        if (_inlineRuleValidators is null ||
            _config.RuleExecutor is not SchemaRegistryRuleExecutor ruleExecutor)
        {
            return _config.RuleExecutor!.TransformSerializedPayload(payload, context);
        }

        AvroInlineRuleValidator? validator = GetInlineValidator(entry.SchemaId, entry.Schema!);
        if (validator is not null &&
            _config.ValidationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
        {
            validator.Validate(payload, entry.SchemaId, _config.ValidationRulesFailFast);
        }

        payload = ruleExecutor.TransformSerializedDomainPayload(payload, context);
        if (validator is not null &&
            _config.ValidationRulesExecution == ValidationRulesExecution.AfterDomainRules)
        {
            validator.Validate(payload, entry.SchemaId, _config.ValidationRulesFailFast);
        }

        return ruleExecutor.TransformSerializedEncodingPayload(payload, context);
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContext(string topic, bool isKey)
    {
        if (_subjectCache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        return GetSchemaForContextSlow(topic, isKey);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContextSlow(string topic, bool isKey)
    {
        SubjectSchemaIdCache cache = _asyncSubjectNameStrategy is null
            ? _subjectCache
            : Volatile.Read(ref _associatedSubjectCache)!;
        if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        if (_asyncSubjectNameStrategy is not null)
        {
            throw new InvalidOperationException(
                "The asynchronous subject-name strategy requires PrepareAsync before serialization.");
        }

        return cache.GetOrAdd(
            topic,
            isKey,
            this,
            static (serializer, currentTopic, currentIsKey) =>
                serializer.ResolveSchemaCached(currentTopic, currentIsKey));
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry ResolveSchemaCached(string topic, bool isKey)
    {
        string subject = GetSubjectName(topic, isKey);
        SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = _resolutionCache.Resolve(
            subject,
            _schema,
            this,
            static (serializer, resolvedSubject, schema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, schema),
            s_registryTimeout);
        return new SubjectSchemaIdCache.SubjectSchemaIdCacheEntry(
            new SubjectSchemaIdCache.SubjectSchemaIdCacheKey(topic, isKey),
            subject,
            value.SchemaId,
            value.Schema,
            value.SchemaGuidFrame);
    }

    private ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> ResolveSchemaAsync(
        string subject,
        CancellationToken cancellationToken)
    {
        return _resolutionCache.ResolveAsync(
            subject,
            _schema,
            this,
            static (serializer, resolvedSubject, schema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, schema),
            cancellationToken);
    }

    private Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaWithTimeoutAsync(
        string subject,
        RegistrySchema schema)
    {
        return SchemaRegistryOperationTimeout.ExecuteAsync(
            cancellationToken => FetchSchemaAsync(subject, schema, cancellationToken),
            s_registryTimeout,
            "Schema Registry resolution timed out.");
    }

    private async Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaAsync(
        string subject,
        RegistrySchema schema,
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
            await ValidateSelectedSchemaAsync(explicitSchema, $"Schema ID {schemaId}", cancellationToken).ConfigureAwait(false);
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
            return await ValidateLatestSchemaAsync(registered, cancellationToken).ConfigureAwait(false);
        }

        if (_schemaSelectionMode == SchemaSelectionMode.AutoRegister)
        {
            int schemaId = _config.NormalizeSchemas
                ? await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    normalize: true,
                    cancellationToken).ConfigureAwait(false)
                : await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    cancellationToken).ConfigureAwait(false);
            RegistrySchema registeredSchema = _config.RuleExecutor is SchemaRegistryRuleExecutor ||
                                   _config.ValidationRulesExecution != ValidationRulesExecution.Disabled
                ? await _schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken).ConfigureAwait(false)
                : schema;
            return await CreateResolvedValueAsync(
                    subject,
                    schemaId,
                    registeredSchema,
                    registeredSchema: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        RegisteredSchema existing = await _schemaRegistry.LookupSchemaAsync(
                subject,
                schema,
                ignoreDeletedSchemas: true,
                normalize: _config.NormalizeSchemas,
                cancellationToken)
            .ConfigureAwait(false);
        return await CreateResolvedValueAsync(
                subject,
                existing.Id,
                existing.Schema,
                existing,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> ValidateLatestSchemaAsync(
        RegisteredSchema registered,
        CancellationToken cancellationToken)
    {
        await ValidateSelectedSchemaAsync(
                registered.Schema,
                $"Latest schema version {registered.Version} for subject '{registered.Subject}'",
                cancellationToken)
            .ConfigureAwait(false);

        return await CreateResolvedValueAsync(
                registered.Subject,
                registered.Id,
                registered.Schema,
                registered,
                cancellationToken)
            .ConfigureAwait(false);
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

    private async Task ValidateSelectedSchemaAsync(
        RegistrySchema registrySchema,
        string selection,
        CancellationToken cancellationToken)
    {
        AvroWriterSchema? selectedSchema = null;
        if (registrySchema.SchemaType == SchemaType.Avro)
        {
            AvroWriterSchemaNames? names = registrySchema.References is { Count: > 0 }
                ? await AvroSchemaReferenceResolver.ResolveWriterSchemaNamesAsync(
                        _schemaRegistry,
                        registrySchema,
                        _config.MaxSchemaDocumentDepth,
                        cancellationToken)
                    .ConfigureAwait(false)
                : null;
            selectedSchema = AvroWriterSchema.Parse(registrySchema.SchemaString, names, _config.MaxSchemaDocumentDepth);
        }

        if (selectedSchema is null ||
            !AvroWriterSchemaComparer.SchemaEquals(GeneratedWriterSchema.Value, selectedSchema))
        {
            throw new InvalidOperationException(
                $"{selection} does not match generated POCO schema '{TCodec.FullName}'.");
        }
    }

    /// <summary>Generated schema as Apache.Avro parses it, for rule processing only.</summary>
    private static class GeneratedSchema
    {
        internal static readonly AvroSchema Value = AvroSchemaParser.Parse(TCodec.SchemaJson, SchemaDocumentDepth.DefaultMax);
    }

    private static class GeneratedWriterSchema
    {
        internal static readonly AvroWriterSchema Value = AvroWriterSchema.Parse(TCodec.SchemaJson);
    }

    private string GetSubjectName(string topic, bool isKey)
    {
        return _config.CustomSubjectNameStrategy?.GetSubjectName(topic, TCodec.FullName, isKey)
        ?? SubjectNameResolver.GetSubjectName(
            _config.SubjectNameStrategy,
            topic,
            TCodec.FullName,
            isKey,
            _config.UseLegacySubjectNames);
    }

    private static int Grow(int current)
    {
        int maximum = Array.MaxLength - WireHeaderSize;
        if (current >= maximum)
        {
            throw new NotSupportedException($"Avro payloads larger than {maximum} bytes are not supported.");
        }

        return (int)Math.Min((long)current * 2, maximum);
    }

    private AvroPocoSerializerBufferState GetRuleBufferState()
    {
        int threadId = Environment.CurrentManagedThreadId;
        AvroPocoSerializerBufferState? primary = Volatile.Read(ref _primaryRuleBuffer);
        if (primary is not null && primary.ThreadId == threadId)
        {
            return primary;
        }

        return GetRuleBufferStateSlow(threadId, primary);
    }

    private AvroPocoSerializerBufferState GetRuleBufferStateSlow(
        int threadId,
        AvroPocoSerializerBufferState? primary)
    {
        if (primary is null)
        {
            var created = new AvroPocoSerializerBufferState(threadId);
            primary = Interlocked.CompareExchange(ref _primaryRuleBuffer, created, null);
            if (primary is null)
            {
                return created;
            }

            if (primary.ThreadId == threadId)
            {
                return primary;
            }
        }

        ConditionalWeakTable<Thread, AvroPocoSerializerBufferState>? additional = Volatile.Read(ref _additionalRuleBuffers);
        if (additional is null)
        {
            var created = new ConditionalWeakTable<Thread, AvroPocoSerializerBufferState>();
            additional = Interlocked.CompareExchange(ref _additionalRuleBuffers, created, null) ?? created;
        }

        return additional.GetValue(
            Thread.CurrentThread,
            static currentThread => new AvroPocoSerializerBufferState(currentThread.ManagedThreadId));
    }

    private static byte[] GetRuleBuffer(
        AvroPocoSerializerBufferState state,
        out bool bufferIsPooled,
        out bool ownsBufferLease)
    {
        int sizeHint = GetPredictedRulePayloadSize(state);
        if (state.RuleBufferInUse)
        {
            bufferIsPooled = true;
            ownsBufferLease = false;
            return ArrayPool<byte>.Shared.Rent(Math.Max(1024, sizeHint));
        }

        byte[] buffer;
        if (sizeHint > MaxRetainedPayloadSize)
        {
            bufferIsPooled = true;
            buffer = ArrayPool<byte>.Shared.Rent(sizeHint);
        }
        else
        {
            bufferIsPooled = false;
            buffer = state.RuleBuffer ??= GC.AllocateUninitializedArray<byte>(1024);
        }

        state.RuleBufferInUse = true;
        ownsBufferLease = true;
        return buffer;
    }

    private static int GetPredictedRulePayloadSize(AvroPocoSerializerBufferState state)
    {
        byte pattern = state.RulePayloadPattern;
        return pattern is StableOversizedPayloadPattern or OversizedThenRetainedPayloadPattern
            ? state.OversizedRulePayloadSizeHint
            : state.RetainedRulePayloadSizeHint;
    }

    private static void RecordRulePayloadLength(AvroPocoSerializerBufferState state, int length)
    {
        byte pattern = state.RulePayloadPattern;
        bool oversized = length > MaxRetainedPayloadSize;
        if (oversized)
        {
            state.OversizedRulePayloadSizeHint = length;
            if (pattern != StableOversizedPayloadPattern)
            {
                state.RulePayloadPattern =
                    pattern is OversizedThenRetainedPayloadPattern or StableRetainedPayloadPattern
                        ? RetainedThenOversizedPayloadPattern
                        : StableOversizedPayloadPattern;
            }

            return;
        }

        state.RetainedRulePayloadSizeHint = Math.Max(InitialPayloadSize, length);
        if (pattern != StableRetainedPayloadPattern)
        {
            state.RulePayloadPattern =
                pattern is StableOversizedPayloadPattern or RetainedThenOversizedPayloadPattern
                    ? OversizedThenRetainedPayloadPattern
                    : StableRetainedPayloadPattern;
        }
    }

    private static void RetainRuleBuffer(AvroPocoSerializerBufferState state, byte[] buffer)
    {
        state.RuleBuffer = buffer;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private void InvalidateAssociatedSubjectSchemaCache()
    {
        Volatile.Write(ref _associatedSubjectCache, new SubjectSchemaIdCache());
    }
}

/// <summary>Rules buffer and sizing state for one serializer on one thread.</summary>
internal sealed class AvroPocoSerializerBufferState
{
    internal AvroPocoSerializerBufferState(int threadId)
    {
        ThreadId = threadId;
    }

    internal int ThreadId
    {
        get;
    }

    internal byte[]? RuleBuffer;

    internal int RetainedRulePayloadSizeHint;

    internal int OversizedRulePayloadSizeHint;

    // Predicts from the prior two retained/oversized outcomes, covering stable and alternating traffic.
    internal byte RulePayloadPattern;

    internal bool RuleBufferInUse;
}
