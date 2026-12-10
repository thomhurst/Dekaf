using System.Buffers;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.SchemaRegistry.Avro;

internal sealed class AvroTaggedFieldTransformer : ISchemaRegistryTaggedFieldTransformer
{
    [ThreadStatic]
    private static Workspace? s_threadWorkspace;

    [ThreadStatic]
    private static int s_threadOperationDepth;

    private static readonly ConditionalWeakTable<AvroSchema, SchemaTransformers> s_transformers = new();

    private readonly RegistrySchema _registrySchema;
    private readonly RulePlanCache _plans;

    private AvroTaggedFieldTransformer(
        AvroSchema schema,
        AvroSchema tagSchema,
        RegistrySchema registrySchema)
    {
        _registrySchema = registrySchema;
        _plans = new RulePlanCache(schema, tagSchema, registrySchema);
    }

    internal static AvroTaggedFieldTransformer Get(
        AvroSchema schema,
        RegistrySchema registrySchema,
        AvroSchema? tagSchema = null)
    {
        return s_transformers.GetValue(schema, static value => new SchemaTransformers(value))
            .Get(registrySchema, tagSchema ?? schema);
    }

    public ReadOnlyMemory<byte> Transform<TState>(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        RulePlan plan = _plans.Get(
            context.Rule,
            context.PayloadContext.Schema?.RuleSet?.HasFixedRuleCollections != true);
        plan.RefreshRuleTargets(context.Rule);
        Workspace workspace = GetWorkspace();
        try
        {
            workspace.Reset(payload.Span, payload.Length + 128);
            var reader = new AvroReader(payload);
            TransformValue(plan.Root, target: false, plan, ref reader, workspace, context, state, transform);
            if (!plan.HasTargets)
            {
                throw new SchemaRegistryRuleException(
                    $"Schema Registry rule '{context.Rule.Name}' did not match any Avro field tags.");
            }

            if (!reader.End)
            {
                throw new SchemaRegistryRuleException(
                    $"Schema Registry rule '{context.Rule.Name}' encountered trailing Avro payload bytes.");
            }

            return workspace.WrittenMemory;
        }
        finally
        {
            workspace.ReleaseOversizedTemporary();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Workspace GetWorkspace()
    {
        Workspace workspace = s_threadWorkspace ??= new Workspace();
        for (int depth = 1; depth < s_threadOperationDepth; depth++)
        {
            workspace = workspace.GetOrCreateNested();
        }

        return workspace;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static WorkspaceOperation BeginOperation()
    {
        int depth = s_threadOperationDepth + 1;
        s_threadOperationDepth = depth;
        return new WorkspaceOperation(depth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ReleaseOversizedOutputs()
    {
        GetCurrentWorkspace()?.ReleaseOversizedOutputs();
    }

    private static Workspace? GetCurrentWorkspace()
    {
        Workspace? workspace = s_threadWorkspace;
        for (int depth = 1; workspace is not null && depth < s_threadOperationDepth; depth++)
        {
            workspace = workspace.Nested;
        }

        return workspace;
    }

    internal readonly ref struct WorkspaceOperation(int depth)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (s_threadOperationDepth != depth)
            {
                throw new InvalidOperationException("Avro tagged-field workspace operations must be disposed in stack order.");
            }

            GetCurrentWorkspace()?.ReleaseOversizedOutputs();
            s_threadOperationDepth = depth - 1;
        }
    }

    private static void TransformValue<TState>(
        ValuePlan valuePlan,
        bool target,
        RulePlan plan,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        AvroSchema schema = valuePlan.Schema;

        switch (schema.Tag)
        {
            case AvroSchema.Type.Null:
                return;
            case AvroSchema.Type.Boolean:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                CopyFixed(ref reader, output, 1);
                return;
            case AvroSchema.Type.Int:
            case AvroSchema.Type.Long:
            case AvroSchema.Type.Enumeration:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                CopyLong(ref reader, output);
                return;
            case AvroSchema.Type.Float:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                CopyFixed(ref reader, output, sizeof(float));
                return;
            case AvroSchema.Type.Double:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                CopyFixed(ref reader, output, sizeof(double));
                return;
            case AvroSchema.Type.String:
                TransformLengthPrefixed(target, encodeBase64: true, ref reader, output, context, state, transform);
                return;
            case AvroSchema.Type.Bytes:
                TransformLengthPrefixed(target, encodeBase64: false, ref reader, output, context, state, transform);
                return;
            case AvroSchema.Type.Fixed:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                CopyFixed(ref reader, output, ((global::Avro.FixedSchema)schema).Size);
                return;
            case AvroSchema.Type.Record:
            case AvroSchema.Type.Error:
                if (target)
                {
                    ThrowUnsupported(context, schema.Tag);
                }

                TransformRecord(valuePlan, plan, ref reader, output, context, state, transform);
                return;
            case AvroSchema.Type.Array:
                TransformArray(valuePlan, target, plan, ref reader, output, context, state, transform);
                return;
            case AvroSchema.Type.Map:
                TransformMap(valuePlan, target, plan, ref reader, output, context, state, transform);
                return;
            case AvroSchema.Type.Union:
                TransformUnion(valuePlan, target, plan, ref reader, output, context, state, transform);
                return;
            default:
                throw new SchemaRegistryRuleException(
                    $"Schema Registry rule '{context.Rule.Name}' encountered unsupported Avro type {schema.Tag}.");
        }
    }

    private static void TransformRecord<TState>(
        ValuePlan valuePlan,
        RulePlan plan,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        var schema = (global::Avro.RecordSchema)valuePlan.Schema;
        List<global::Avro.Field> fields = schema.Fields;
        RecordTargets targets = valuePlan.RecordTargets!;
        ValuePlan[] children = valuePlan.Children!;
        for (int i = 0; i < fields.Count; i++)
        {
            global::Avro.Field field = fields[i];
            TransformValue(
                children[field.Pos],
                targets.IsTarget(field.Pos),
                plan,
                ref reader,
                output,
                context,
                state,
                transform);
        }
    }

    private static void TransformUnion<TState>(
        ValuePlan valuePlan,
        bool target,
        RulePlan plan,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        var schema = (global::Avro.UnionSchema)valuePlan.Schema;
        int start = reader.Position;
        long branch = reader.ReadLong();
        output.Append(reader.Slice(start).Span);
        if ((ulong)branch >= (ulong)schema.Count)
        {
            throw new SchemaRegistryRuleException(
                $"Schema Registry rule '{context.Rule.Name}' encountered invalid Avro union index {branch}.");
        }

        TransformValue(valuePlan.Children![(int)branch], target, plan, ref reader, output, context, state, transform);
    }

    private static void TransformArray<TState>(
        ValuePlan valuePlan,
        bool target,
        RulePlan plan,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        ValuePlan itemPlan = valuePlan.Children![0];
        while (true)
        {
            int countStart = reader.Position;
            long count = reader.ReadLong();
            if (count == 0)
            {
                output.Append(reader.Slice(countStart).Span);
                return;
            }

            if (count < 0)
            {
                if (count == long.MinValue)
                {
                    ThrowInvalidBlock(context);
                }

                count = -count;
                if (reader.ReadLength() > reader.Remaining)
                {
                    ThrowInvalidBlock(context);
                }

                output.WriteLong(count);
            }
            else
            {
                output.Append(reader.Slice(countStart).Span);
            }

            if (itemPlan.IsZeroWidth)
            {
                // Visit one item so targeted zero-width fields still fail closed and mutable targets refresh.
                // The remaining identical items cannot consume input or produce output.
                int itemStart = reader.Position;
                TransformValue(itemPlan, target, plan, ref reader, output, context, state, transform);
                if (reader.Position != itemStart)
                {
                    ThrowInvalidBlock(context);
                }

                continue;
            }

            if (count > reader.Remaining)
            {
                ThrowInvalidBlock(context);
            }

            for (long i = 0; i < count; i++)
            {
                TransformValue(itemPlan, target, plan, ref reader, output, context, state, transform);
            }
        }
    }

    private static void TransformMap<TState>(
        ValuePlan valuePlan,
        bool target,
        RulePlan plan,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        ValuePlan valueChildPlan = valuePlan.Children![0];
        while (true)
        {
            int countStart = reader.Position;
            long count = reader.ReadLong();
            if (count == 0)
            {
                output.Append(reader.Slice(countStart).Span);
                return;
            }

            if (count < 0)
            {
                if (count == long.MinValue)
                {
                    ThrowInvalidBlock(context);
                }

                count = -count;
                if (reader.ReadLength() > reader.Remaining)
                {
                    ThrowInvalidBlock(context);
                }

                output.WriteLong(count);
            }
            else
            {
                output.Append(reader.Slice(countStart).Span);
            }

            if (count > reader.Remaining)
            {
                ThrowInvalidBlock(context);
            }

            for (long i = 0; i < count; i++)
            {
                TransformLengthPrefixed(
                    target: false,
                    encodeBase64: false,
                    ref reader,
                    output,
                    context,
                    state,
                    transform);
                TransformValue(valueChildPlan, target, plan, ref reader, output, context, state, transform);
            }
        }
    }

    private static void TransformLengthPrefixed<TState>(
        bool target,
        bool encodeBase64,
        ref AvroReader reader,
        Workspace output,
        SchemaRegistryRuleHandlerContext context,
        TState state,
        SchemaRegistryFieldTransform<TState> transform)
    {
        int start = reader.Position;
        int length = reader.ReadLength();
        ReadOnlyMemory<byte> value = reader.Read(length);
        if (!target)
        {
            output.Append(reader.Slice(start).Span);
            return;
        }

        ReadOnlyMemory<byte> transformed;
        if (encodeBase64 && context.Direction == SchemaRegistryRuleDirection.Read)
        {
            ReadOnlyMemory<byte> decoded = output.DecodeBase64(value.Span, context.Rule.Name);
            transformed = transform(decoded, context, state);
        }
        else
        {
            transformed = transform(value, context, state);
        }

        if (encodeBase64 && context.Direction == SchemaRegistryRuleDirection.Write)
        {
            ReadOnlyMemory<byte> encoded = output.EncodeBase64(transformed.Span);
            output.WriteLong(encoded.Length);
            output.Append(encoded.Span);
        }
        else
        {
            output.WriteLong(transformed.Length);
            output.Append(transformed.Span);
        }
    }

    private static void CopyLong(ref AvroReader reader, Workspace output)
    {
        int start = reader.Position;
        _ = reader.ReadLong();
        output.Append(reader.Slice(start).Span);
    }

    private static void CopyFixed(ref AvroReader reader, Workspace output, int length)
    {
        output.Append(reader.Read(length).Span);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowUnsupported(SchemaRegistryRuleHandlerContext context, AvroSchema.Type type)
    {
        throw new SchemaRegistryRuleException(
            $"Schema Registry rule '{context.Rule.Name}' can only encrypt Avro string and bytes fields; tagged {type} is unsupported.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidBlock(SchemaRegistryRuleHandlerContext context)
    {
        throw new SchemaRegistryRuleException(
            $"Schema Registry rule '{context.Rule.Name}' encountered an invalid Avro collection block.");
    }

    internal static bool GlobMatches(string pattern, string value)
    {
        return RulePlan.GlobMatches(pattern, value);
    }

    private sealed class SchemaTransformers
    {
        private readonly ConditionalWeakTable<RegistrySchema, AvroTaggedFieldTransformer> _values = new();
        private readonly AvroSchema _schema;

        public SchemaTransformers(AvroSchema schema)
        {
            _schema = schema;
        }

        public AvroTaggedFieldTransformer Get(RegistrySchema registrySchema, AvroSchema tagSchema)
        {
            if (_values.TryGetValue(registrySchema, out AvroTaggedFieldTransformer? transformer))
            {
                return transformer;
            }

            return GetSlow(registrySchema, tagSchema);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private AvroTaggedFieldTransformer GetSlow(RegistrySchema registrySchema, AvroSchema tagSchema)
        {
            return _values.GetValue(registrySchema, value =>
                new AvroTaggedFieldTransformer(_schema, tagSchema, value));
        }
    }

    private sealed class RulePlanCache
    {
        private readonly AvroSchema _schema;
        private readonly AvroSchema _tagSchema;
        private readonly RegistrySchema _registrySchema;
        private readonly ConditionalWeakTable<SchemaRule, RulePlan> _fixedPlans = new();
        private readonly ConditionalWeakTable<SchemaRule, MutableRulePlan> _mutablePlans = new();
        private readonly ConditionalWeakTable<SchemaRule, RulePlan>.CreateValueCallback _createFixedPlan;
        private readonly ConditionalWeakTable<SchemaRule, MutableRulePlan>.CreateValueCallback _createMutablePlan;

        public RulePlanCache(
            AvroSchema schema,
            AvroSchema tagSchema,
            RegistrySchema registrySchema)
        {
            _schema = schema;
            _tagSchema = tagSchema;
            _registrySchema = registrySchema;
            _createFixedPlan = CreateFixedPlan;
            _createMutablePlan = CreateMutablePlan;
        }

        public RulePlan Get(SchemaRule rule, bool mutableTags)
        {
            return mutableTags
            ? _mutablePlans.GetValue(rule, _createMutablePlan).Get()
            : _fixedPlans.GetValue(rule, _createFixedPlan);
        }

        private RulePlan CreateFixedPlan(SchemaRule rule)
        {
            return RulePlan.Create(_schema, _tagSchema, _registrySchema, rule, mutableTags: false);
        }

        private MutableRulePlan CreateMutablePlan(SchemaRule rule)
        {
            return new(_schema, _tagSchema, _registrySchema, rule);
        }
    }

    private sealed class MutableRulePlan
    {
        private readonly object _gate = new();
        private readonly AvroSchema _schema;
        private readonly AvroSchema _tagSchema;
        private readonly RegistrySchema _registrySchema;
        private readonly SchemaRule _rule;
        private PlanState _state;

        public MutableRulePlan(
            AvroSchema schema,
            AvroSchema tagSchema,
            RegistrySchema registrySchema,
            SchemaRule rule)
        {
            _schema = schema;
            _tagSchema = tagSchema;
            _registrySchema = registrySchema;
            _rule = rule;
            _state = CreateState();
        }

        public RulePlan Get()
        {
            PlanState state = Volatile.Read(ref _state);
            if (MetadataIsCurrent(state))
            {
                return state.Plan;
            }

            lock (_gate)
            {
                state = Volatile.Read(ref _state);
                if (!MetadataIsCurrent(state))
                {
                    state = CreateState();
                    Volatile.Write(ref _state, state);
                }

                return state.Plan;
            }
        }

        private bool MetadataIsCurrent(PlanState state)
        {
            IReadOnlyDictionary<string, IReadOnlySet<string>>? tags = _registrySchema.Metadata?.Tags;
            if (tags is null)
            {
                return state.MetadataKind == MetadataTagsKind.None;
            }

            if (tags.Count != state.MetadataCount)
            {
                return false;
            }

            return state.MetadataKind switch
            {
                MetadataTagsKind.Dictionary =>
                    tags is Dictionary<string, IReadOnlySet<string>> dictionary
                    && Volatile.Read(ref GetDictionaryVersion(dictionary)) == state.MetadataVersion,
                MetadataTagsKind.SortedDictionary =>
                    tags is SortedDictionary<string, IReadOnlySet<string>> && SortedMetadataIsCurrent(state),
                MetadataTagsKind.Immutable =>
                    tags is FrozenDictionary<string, IReadOnlySet<string>>
                        or IImmutableDictionary<string, IReadOnlySet<string>>,
                _ => false
            };
        }

        private PlanState CreateState()
        {
            var plan = RulePlan.Create(_schema, _tagSchema, _registrySchema, _rule, mutableTags: true);
            IReadOnlyDictionary<string, IReadOnlySet<string>>? tags = _registrySchema.Metadata?.Tags;
            if (tags is null)
            {
                return new PlanState(plan, MetadataTagsKind.None, 0, 0, default);
            }

            return tags switch
            {
                Dictionary<string, IReadOnlySet<string>> dictionary => new PlanState(
                    plan,
                    MetadataTagsKind.Dictionary,
                    tags.Count,
                    Volatile.Read(ref GetDictionaryVersion(dictionary)),
                    default),
                SortedDictionary<string, IReadOnlySet<string>> sortedDictionary => CreateSortedState(
                    plan,
                    sortedDictionary),
                FrozenDictionary<string, IReadOnlySet<string>> or
                    IImmutableDictionary<string, IReadOnlySet<string>> => new PlanState(
                        plan,
                        MetadataTagsKind.Immutable,
                        tags.Count,
                        0,
                        default),
                _ => throw new SchemaRegistryRuleException(
                    $"Caller-owned Avro CSFLE metadata tag map type '{tags.GetType().FullName}' cannot be tracked for mutation without a per-message scan. " +
                    "Use Dictionary<string, IReadOnlySet<string>>, SortedDictionary<string, IReadOnlySet<string>>, " +
                    "FrozenDictionary<string, IReadOnlySet<string>>, or IImmutableDictionary<string, IReadOnlySet<string>>.")
            };
        }

        private static PlanState CreateSortedState(
            RulePlan plan,
            SortedDictionary<string, IReadOnlySet<string>> tags)
        {
            SortedDictionary<string, IReadOnlySet<string>>.Enumerator version = tags.GetEnumerator();
            while (version.MoveNext())
            {
                _ = version.Current;
            }

            return new PlanState(plan, MetadataTagsKind.SortedDictionary, tags.Count, 0, version);
        }

        private static bool SortedMetadataIsCurrent(PlanState state)
        {
            try
            {
                SortedDictionary<string, IReadOnlySet<string>>.Enumerator version = state.SortedMetadataVersion;
                return !version.MoveNext();
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private sealed class PlanState(
            RulePlan plan,
            MetadataTagsKind metadataKind,
            int metadataCount,
            int metadataVersion,
            SortedDictionary<string, IReadOnlySet<string>>.Enumerator sortedMetadataVersion)
        {
            public RulePlan Plan
            {
                get;
            } = plan;
            public MetadataTagsKind MetadataKind
            {
                get;
            } = metadataKind;
            public int MetadataCount
            {
                get;
            } = metadataCount;
            public int MetadataVersion
            {
                get;
            } = metadataVersion;
            public SortedDictionary<string, IReadOnlySet<string>>.Enumerator SortedMetadataVersion
            {
                get;
            } =
                sortedMetadataVersion;
        }
    }

    private enum MetadataTagsKind : byte
    {
        None,
        Dictionary,
        SortedDictionary,
        Immutable
    }

    private sealed class ValuePlan(AvroSchema schema)
    {
        public AvroSchema Schema
        {
            get;
        } = schema;
        public bool IsZeroWidth
        {
            get; set;
        } = schema.Tag == AvroSchema.Type.Null;
        public RecordTargets? RecordTargets
        {
            get; set;
        }
        public ValuePlan[]? Children
        {
            get; set;
        }
    }

    private sealed class RulePlan(
        ValuePlan root,
        MutableFieldTarget[]? mutableTargets,
        bool hasFixedTargets,
        SchemaRule rule)
    {
        private readonly object _ruleTagsGate = new();
        private readonly TargetCounter? _targetCounter = CreateTargetCounter(mutableTargets);
        private int _ruleTagsVersion = mutableTargets is null ? 0 : GetSetVersion(rule.Tags!);

        public bool HasTargets => _targetCounter?.HasTargets ?? hasFixedTargets;

        public ValuePlan Root
        {
            get;
        } = root;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RefreshRuleTargets(SchemaRule rule)
        {
            if (mutableTargets is not null)
            {
                RefreshRuleTargetsSlow(rule);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RefreshRuleTargetsSlow(SchemaRule rule)
        {
            MutableFieldTarget[] targets = mutableTargets!;
            int version = GetSetVersion(rule.Tags!);
            if (version == Volatile.Read(ref _ruleTagsVersion))
            {
                return;
            }

            lock (_ruleTagsGate)
            {
                version = GetSetVersion(rule.Tags!);
                if (version == Volatile.Read(ref _ruleTagsVersion))
                {
                    return;
                }

                for (int i = 0; i < targets.Length; i++)
                {
                    targets[i].Refresh(rule);
                }

                Volatile.Write(ref _ruleTagsVersion, version);
            }
        }

        private static TargetCounter? CreateTargetCounter(MutableFieldTarget[]? targets)
        {
            if (targets is null)
            {
                return null;
            }

            int count = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                count += targets[i].IsTarget ? 1 : 0;
            }

            var counter = new TargetCounter(count);
            for (int i = 0; i < targets.Length; i++)
            {
                targets[i].SetCounter(counter);
            }

            return counter;
        }

        public static RulePlan Create(
            AvroSchema schema,
            AvroSchema tagSchema,
            RegistrySchema registrySchema,
            SchemaRule rule,
            bool mutableTags)
        {
            var plans = new Dictionary<SchemaVisit, ValuePlan>(SchemaVisitReferenceComparer.Instance);
            List<MutableFieldTarget>? mutableTargets = mutableTags ? [] : null;
            bool hasTargets = false;
            ValuePlan root = BuildValuePlan(
                schema,
                tagSchema,
                registrySchema.Metadata?.Tags,
                rule,
                mutableTags,
                plans,
                mutableTargets,
                ref hasTargets);
            return new RulePlan(root, mutableTargets?.ToArray(), hasTargets, rule);
        }

        private static ValuePlan BuildValuePlan(
            AvroSchema schema,
            AvroSchema? tagSchema,
            IReadOnlyDictionary<string, IReadOnlySet<string>>? metadata,
            SchemaRule rule,
            bool mutableTags,
            Dictionary<SchemaVisit, ValuePlan> plans,
            List<MutableFieldTarget>? mutableTargets,
            ref bool hasTargets)
        {
            if (schema is global::Avro.LogicalSchema logical)
            {
                schema = logical.BaseSchema;
            }

            if (tagSchema is global::Avro.LogicalSchema tagLogical)
            {
                tagSchema = tagLogical.BaseSchema;
            }

            if (tagSchema is global::Avro.UnionSchema ownerUnion &&
                schema is not global::Avro.UnionSchema)
            {
                tagSchema = FindMatchingTagSchema(schema, ownerUnion);
            }

            var visit = new SchemaVisit(schema, tagSchema);
            if (plans.TryGetValue(visit, out ValuePlan? cached))
            {
                return cached;
            }

            var valuePlan = new ValuePlan(schema);
            plans.Add(visit, valuePlan);

            switch (schema)
            {
                case global::Avro.RecordSchema record:
                    var tagRecord = tagSchema as global::Avro.RecordSchema;
                    List<global::Avro.Field> fields = record.Fields;
                    bool[] targets = new bool[fields.Count];
                    MutableFieldTarget?[]? mutableRecordTargets = mutableTags
                        ? new MutableFieldTarget?[fields.Count]
                        : null;
                    valuePlan.RecordTargets = new RecordTargets(targets, mutableRecordTargets);
                    var fieldPlans = new ValuePlan[fields.Count];
                    valuePlan.Children = fieldPlans;
                    for (int i = 0; i < fields.Count; i++)
                    {
                        global::Avro.Field field = fields[i];
                        global::Avro.Field? tagField = FindTagField(tagRecord, field.Name);
                        if (tagField is not null)
                        {
                            string fullName = tagRecord!.Fullname + "." + tagField.Name;
                            if (mutableTags)
                            {
                                var target = MutableFieldTarget.Create(tagField, metadata, fullName, rule);
                                if (target is not null)
                                {
                                    mutableRecordTargets![field.Pos] = target;
                                    mutableTargets!.Add(target);
                                    targets[field.Pos] = target.IsTarget;
                                    hasTargets |= target.IsTarget;
                                }
                            }
                            else
                            {
                                bool target = InlineTagsOverlap(tagField, rule.Tags!)
                                    || MetadataTagsOverlap(metadata, fullName, rule.Tags!);
                                targets[field.Pos] = target;
                                hasTargets |= target;
                            }
                        }

                        fieldPlans[field.Pos] = BuildValuePlan(
                            field.Schema,
                            tagField?.Schema,
                            metadata,
                            rule,
                            mutableTags,
                            plans,
                            mutableTargets,
                            ref hasTargets);
                    }

                    bool isZeroWidth = true;
                    for (int i = 0; i < fieldPlans.Length; i++)
                    {
                        isZeroWidth &= fieldPlans[i].IsZeroWidth;
                    }

                    valuePlan.IsZeroWidth = isZeroWidth;
                    break;
                case global::Avro.ArraySchema array:
                    valuePlan.Children =
                    [
                        BuildValuePlan(
                            array.ItemSchema,
                            (tagSchema as global::Avro.ArraySchema)?.ItemSchema,
                            metadata,
                            rule,
                            mutableTags,
                            plans,
                            mutableTargets,
                            ref hasTargets)
                    ];
                    break;
                case global::Avro.MapSchema map:
                    valuePlan.Children =
                    [
                        BuildValuePlan(
                            map.ValueSchema,
                            (tagSchema as global::Avro.MapSchema)?.ValueSchema,
                            metadata,
                            rule,
                            mutableTags,
                            plans,
                            mutableTargets,
                            ref hasTargets)
                    ];
                    break;
                case global::Avro.UnionSchema union:
                    var branchPlans = new ValuePlan[union.Count];
                    valuePlan.Children = branchPlans;
                    for (int i = 0; i < union.Count; i++)
                    {
                        branchPlans[i] = BuildValuePlan(
                            union[i],
                            FindMatchingTagSchema(union[i], tagSchema),
                            metadata,
                            rule,
                            mutableTags,
                            plans,
                            mutableTargets,
                            ref hasTargets);
                    }

                    break;
            }

            return valuePlan;
        }

        private readonly record struct SchemaVisit(AvroSchema Schema, AvroSchema? TagSchema);

        private sealed class SchemaVisitReferenceComparer : IEqualityComparer<SchemaVisit>
        {
            internal static readonly SchemaVisitReferenceComparer Instance = new();

            private SchemaVisitReferenceComparer()
            {
            }

            public bool Equals(SchemaVisit x, SchemaVisit y)
            {
                return ReferenceEquals(x.Schema, y.Schema) && ReferenceEquals(x.TagSchema, y.TagSchema);
            }

            public int GetHashCode(SchemaVisit value)
            {
                return HashCode.Combine(
                RuntimeHelpers.GetHashCode(value.Schema),
                value.TagSchema is null ? 0 : RuntimeHelpers.GetHashCode(value.TagSchema));
            }
        }

        private static global::Avro.Field? FindTagField(
            global::Avro.RecordSchema? record,
            string payloadFieldName)
        {
            if (record is null)
            {
                return null;
            }

            if (record.TryGetField(payloadFieldName, out global::Avro.Field field))
            {
                return field;
            }

            List<global::Avro.Field> fields = record.Fields;
            for (int i = 0; i < fields.Count; i++)
            {
                global::Avro.Field candidate = fields[i];
                IList<string> aliases = candidate.Aliases;
                if (aliases is null)
                {
                    continue;
                }

                for (int aliasIndex = 0; aliasIndex < aliases.Count; aliasIndex++)
                {
                    if (string.Equals(aliases[aliasIndex], payloadFieldName, StringComparison.Ordinal))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        private static AvroSchema? FindMatchingTagSchema(
            AvroSchema branch,
            AvroSchema? tagSchema)
        {
            if (tagSchema is global::Avro.UnionSchema tagUnion)
            {
                for (int i = 0; i < tagUnion.Count; i++)
                {
                    AvroSchema candidate = tagUnion[i];
                    if (SchemasMatch(branch, candidate))
                    {
                        return candidate;
                    }
                }

                return null;
            }

            return tagSchema is not null && SchemasMatch(branch, tagSchema) ? tagSchema : null;
        }

        private static bool SchemasMatch(AvroSchema payload, AvroSchema ruleOwner)
        {
            return payload.Tag == ruleOwner.Tag &&
            (payload is not global::Avro.NamedSchema namedPayload ||
             ruleOwner is not global::Avro.NamedSchema namedRuleOwner ||
             NamedSchemaMatches(namedPayload, namedRuleOwner));
        }

        private static bool NamedSchemaMatches(
            global::Avro.NamedSchema payloadBranch,
            global::Avro.NamedSchema ruleOwnerBranch)
        {
            if (string.Equals(payloadBranch.Fullname, ruleOwnerBranch.Fullname, StringComparison.Ordinal))
            {
                return true;
            }

            IList<global::Avro.SchemaName>? aliases = AvroSchemaLogicalAccessors.GetAliases(ruleOwnerBranch);
            if (aliases is null)
            {
                return false;
            }

            for (int i = 0; i < aliases.Count; i++)
            {
                if (string.Equals(payloadBranch.Fullname, aliases[i].Fullname, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool InlineTagsOverlap(global::Avro.Field? field, IReadOnlySet<string> ruleTags)
        {
            string? tagsJson = field?.GetProperty("confluent:tags");
            if (string.IsNullOrEmpty(tagsJson))
            {
                return false;
            }

            using var document = JsonDocument.Parse(tagsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (JsonElement tag in document.RootElement.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String && ruleTags.Contains(tag.GetString()!))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MetadataTagsOverlap(
            IReadOnlyDictionary<string, IReadOnlySet<string>>? metadata,
            string fullName,
            IReadOnlySet<string> ruleTags)
        {
            if (metadata is null)
            {
                return false;
            }

            foreach ((string pattern, IReadOnlySet<string> tags) in metadata)
            {
                if (GlobMatches(pattern, fullName) && TagsOverlap(tags, ruleTags))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool TagsOverlap(IReadOnlySet<string> left, IReadOnlySet<string> right)
        {
            IReadOnlySet<string> smaller = left.Count <= right.Count ? left : right;
            IReadOnlySet<string> larger = ReferenceEquals(smaller, left) ? right : left;
            foreach (string tag in smaller)
            {
                if (larger.Contains(tag))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool GlobMatches(string pattern, string value)
        {
            int rowLength = value.Length + 1;
            Span<bool> rows = rowLength <= 256
                ? stackalloc bool[rowLength * 2]
                : new bool[rowLength * 2];
            rows.Clear();
            Span<bool> previous = rows[..rowLength];
            Span<bool> current = rows[rowLength..];
            previous[0] = true;

            for (int patternIndex = 0; patternIndex < pattern.Length; patternIndex++)
            {
                current.Clear();
                char token = pattern[patternIndex];

                if (token == '*')
                {
                    bool crossesSegments = patternIndex + 1 < pattern.Length && pattern[patternIndex + 1] == '*';
                    if (crossesSegments)
                    {
                        patternIndex++;
                    }

                    current[0] = previous[0];
                    for (int valueIndex = 1; valueIndex < rowLength; valueIndex++)
                    {
                        current[valueIndex] = previous[valueIndex]
                            || (current[valueIndex - 1]
                                && (crossesSegments || value[valueIndex - 1] != '.'));
                    }
                }
                else
                {
                    for (int valueIndex = 1; valueIndex < rowLength; valueIndex++)
                    {
                        current[valueIndex] = previous[valueIndex - 1]
                            && (token == '?'
                                ? value[valueIndex - 1] != '.'
                                : token == value[valueIndex - 1]);
                    }
                }

                Span<bool> swap = previous;
                previous = current;
                current = swap;
            }

            return previous[value.Length];
        }
    }

    private sealed class RecordTargets(bool[] targets, MutableFieldTarget?[]? mutableTargets)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsTarget(int position)
        {
            MutableFieldTarget? mutableTarget = mutableTargets?[position];
            return mutableTarget is null ? targets[position] : mutableTarget.IsTarget;
        }
    }

    private sealed class TargetCounter(int count)
    {
        private int _count = count;

        public bool HasTargets => Volatile.Read(ref _count) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(int delta)
        {
            Interlocked.Add(ref _count, delta);
        }
    }

    private sealed class MutableFieldTarget(
        string[] inlineTags,
        IReadOnlySet<string>[] metadataTags,
        SchemaRule rule)
    {
        private int _isTarget =
            TagsOverlap(inlineTags, rule.Tags!) || MetadataTagsOverlap(metadataTags, rule.Tags!) ? 1 : 0;
        private TargetCounter? _counter;

        public bool IsTarget => Volatile.Read(ref _isTarget) != 0;

        public static MutableFieldTarget? Create(
            global::Avro.Field? field,
            IReadOnlyDictionary<string, IReadOnlySet<string>>? metadata,
            string fullName,
            SchemaRule rule)
        {
            string[] inlineTags = ReadInlineTags(field);
            List<IReadOnlySet<string>>? matchingMetadata = null;
            if (metadata is not null)
            {
                foreach ((string pattern, IReadOnlySet<string> tags) in metadata)
                {
                    if (!RulePlan.GlobMatches(pattern, fullName))
                    {
                        continue;
                    }

                    if (tags is not (FrozenSet<string> or IImmutableSet<string>))
                    {
                        throw new SchemaRegistryRuleException(
                            $"Caller-owned Avro CSFLE metadata tags for field '{fullName}' " +
                            "cannot be mutated in place without a per-message scan. Use FrozenSet<string> or " +
                            "IImmutableSet<string>, and remove then re-add the metadata dictionary entry to update tags.");
                    }

                    (matchingMetadata ??= []).Add(tags);
                }
            }

            if (inlineTags.Length == 0 && matchingMetadata is null)
            {
                return null;
            }

            _ = GetSetVersion(rule.Tags!);
            return new MutableFieldTarget(inlineTags, matchingMetadata?.ToArray() ?? [], rule);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetCounter(TargetCounter counter)
        {
            _counter = counter;
        }

        public void Refresh(SchemaRule rule)
        {
            IReadOnlySet<string> ruleTags = rule.Tags!;
            bool previous = IsTarget;
            bool current = TagsOverlap(inlineTags, ruleTags) || MetadataTagsOverlap(metadataTags, ruleTags);
            Volatile.Write(ref _isTarget, current ? 1 : 0);
            if (current != previous)
            {
                _counter!.Add(current ? 1 : -1);
            }
        }

        private static string[] ReadInlineTags(global::Avro.Field? field)
        {
            string? tagsJson = field?.GetProperty("confluent:tags");
            if (string.IsNullOrEmpty(tagsJson))
            {
                return [];
            }

            using var document = JsonDocument.Parse(tagsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var tags = new List<string>();
            foreach (JsonElement tag in document.RootElement.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String)
                {
                    tags.Add(tag.GetString()!);
                }
            }

            return tags.ToArray();
        }

        private static bool MetadataTagsOverlap(
            IReadOnlySet<string>[] metadataTags,
            IReadOnlySet<string> ruleTags)
        {
            for (int i = 0; i < metadataTags.Length; i++)
            {
                if (RulePlan.TagsOverlap(metadataTags[i], ruleTags))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TagsOverlap(string[] tags, IReadOnlySet<string> ruleTags)
        {
            for (int i = 0; i < tags.Length; i++)
            {
                if (ruleTags.Contains(tags[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static int GetSetVersion(IReadOnlySet<string> tags)
    {
        return tags switch
        {
            HashSet<string> hashSet => Volatile.Read(ref GetHashSetVersion(hashSet)),
            SortedSet<string> sortedSet => Volatile.Read(ref GetSortedSetVersion(sortedSet)),
            FrozenSet<string> or IImmutableSet<string> => 0,
            _ => throw new SchemaRegistryRuleException(
                $"Caller-owned Avro CSFLE tag set type '{tags.GetType().FullName}' cannot be tracked for mutation without a per-message scan. " +
                "Use HashSet<string>, SortedSet<string>, FrozenSet<string>, or IImmutableSet<string>.")
        };
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int GetDictionaryVersion(Dictionary<string, IReadOnlySet<string>> dictionary);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
    private static extern ref int GetHashSetVersion(HashSet<string> hashSet);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "version")]
    private static extern ref int GetSortedSetVersion(SortedSet<string> sortedSet);

    private sealed class Workspace
    {
        private const int MaxRetainedBufferSize = 1024 * 1024;
        private readonly byte[]?[] _outputs = new byte[2][];
        private readonly int[] _outputLengths = new int[2];
        private byte[]? _temporary;
        private int _outputSlot;
        private int _oversizedOutputMask;
        private int _length;
        private int _temporaryLength;

        internal Workspace? Nested
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> WrittenMemory
        {
            get
            {
                byte[] output = _outputs[_outputSlot]!;
                return new ReadOnlyMemory<byte>(output, 0, _length);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Workspace GetOrCreateNested()
        {
            return Nested ??= new Workspace();
        }

        public void Reset(ReadOnlySpan<byte> input, int minimumCapacity)
        {
            if (_oversizedOutputMask != 0)
            {
                ReleaseInactiveOversizedOutputs(input);
            }

            int nextSlot = _outputSlot;
            if (_outputs[nextSlot] is not null && input.Overlaps(_outputs[nextSlot]))
            {
                nextSlot ^= 1;
            }

            _outputSlot = nextSlot;

            byte[]? output = _outputs[_outputSlot];
            int outputLength = _outputLengths[_outputSlot];
            if (output is not null && outputLength > 0)
            {
                CryptographicOperations.ZeroMemory(output.AsSpan(0, outputLength));
            }

            _outputLengths[_outputSlot] = 0;
            _length = 0;
            EnsureOutput(minimumCapacity);
        }

        private void ReleaseInactiveOversizedOutputs(ReadOnlySpan<byte> input)
        {
            for (int i = 0; i < _outputs.Length; i++)
            {
                int slotMask = 1 << i;
                if ((_oversizedOutputMask & slotMask) == 0)
                {
                    continue;
                }

                byte[]? output = _outputs[i];
                if (input.Overlaps(output))
                {
                    continue;
                }

                _outputs[i] = null;
                _outputLengths[i] = 0;
                _oversizedOutputMask &= ~slotMask;
                ArrayPool<byte>.Shared.Return(output!, clearArray: true);
            }
        }

        public void Append(ReadOnlySpan<byte> value)
        {
            EnsureOutput(checked(_length + value.Length));
            value.CopyTo(_outputs[_outputSlot].AsSpan(_length));
            _length += value.Length;
            _outputLengths[_outputSlot] = _length;
        }

        public void WriteLong(long value)
        {
            EnsureOutput(checked(_length + 10));
            ulong encoded = (ulong)((value << 1) ^ (value >> 63));
            while ((encoded & ~0x7FUL) != 0)
            {
                _outputs[_outputSlot]![_length++] = (byte)((encoded & 0x7F) | 0x80);
                encoded >>= 7;
            }

            _outputs[_outputSlot]![_length++] = (byte)encoded;
            _outputLengths[_outputSlot] = _length;
        }

        public ReadOnlyMemory<byte> DecodeBase64(ReadOnlySpan<byte> value, string ruleName)
        {
            Span<byte> temporary = GetTemporary(Base64.GetMaxDecodedFromUtf8Length(value.Length));
            OperationStatus status = Base64.DecodeFromUtf8(value, temporary, out int consumed, out int written);
            if (status != OperationStatus.Done || consumed != value.Length)
            {
                throw new SchemaRegistryRuleException(
                    $"Schema Registry rule '{ruleName}' encountered invalid Base64 in an encrypted Avro string field.");
            }

            _temporaryLength = written;
            return new ReadOnlyMemory<byte>(_temporary!, 0, written);
        }

        public ReadOnlyMemory<byte> EncodeBase64(ReadOnlySpan<byte> value)
        {
            Span<byte> temporary = GetTemporary(Base64.GetMaxEncodedToUtf8Length(value.Length));
            OperationStatus status = Base64.EncodeToUtf8(value, temporary, out int consumed, out int written);
            if (status != OperationStatus.Done || consumed != value.Length)
            {
                throw new InvalidOperationException("Could not encode the encrypted Avro string field as Base64.");
            }

            _temporaryLength = written;
            return new ReadOnlyMemory<byte>(_temporary!, 0, written);
        }

        public void ReleaseOversizedTemporary()
        {
            byte[]? temporary = _temporary;
            if (temporary is null || temporary.Length <= MaxRetainedBufferSize)
            {
                return;
            }

            _temporary = null;
            _temporaryLength = 0;
            ArrayPool<byte>.Shared.Return(temporary, clearArray: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReleaseOversizedOutputs()
        {
            if (_oversizedOutputMask != 0)
            {
                ReleaseOversizedOutputsSlow();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReleaseOversizedOutputsSlow()
        {
            for (int i = 0; i < _outputs.Length; i++)
            {
                int slotMask = 1 << i;
                if ((_oversizedOutputMask & slotMask) == 0)
                {
                    continue;
                }

                byte[] output = _outputs[i]!;
                _outputs[i] = null;
                _outputLengths[i] = 0;
                ArrayPool<byte>.Shared.Return(output, clearArray: true);
            }

            _oversizedOutputMask = 0;
        }

        private Span<byte> GetTemporary(int minimumLength)
        {
            if (_temporary is not null && _temporaryLength > 0)
            {
                CryptographicOperations.ZeroMemory(_temporary.AsSpan(0, _temporaryLength));
            }

            _temporaryLength = 0;
            if (_temporary is null || _temporary.Length < minimumLength)
            {
                if (_temporary is not null)
                {
                    ArrayPool<byte>.Shared.Return(_temporary, clearArray: true);
                }

                _temporary = ArrayPool<byte>.Shared.Rent(minimumLength);
            }

            return _temporary.AsSpan(0, minimumLength);
        }

        private void EnsureOutput(int minimumLength)
        {
            byte[]? output = _outputs[_outputSlot];
            if (output is not null && output.Length >= minimumLength)
            {
                return;
            }

            byte[] replacement = ArrayPool<byte>.Shared.Rent(minimumLength);
            if (output is not null)
            {
                output.AsSpan(0, _length).CopyTo(replacement);
                ArrayPool<byte>.Shared.Return(output, clearArray: true);
            }

            _outputs[_outputSlot] = replacement;
            int slotMask = 1 << _outputSlot;
            if (replacement.Length > MaxRetainedBufferSize)
            {
                _oversizedOutputMask |= slotMask;
            }
            else
            {
                _oversizedOutputMask &= ~slotMask;
            }
        }
    }

    private ref struct AvroReader(ReadOnlyMemory<byte> payload)
    {
        private readonly ReadOnlyMemory<byte> _payload = payload;

        public int Position
        {
            get; private set;
        }

        public bool End => Position == _payload.Length;

        public int Remaining => _payload.Length - Position;

        public ReadOnlyMemory<byte> Read(int length)
        {
            if (length < 0 || length > _payload.Length - Position)
            {
                throw new SchemaRegistryRuleException("Avro payload ended before the tagged field transform completed.");
            }

            ReadOnlyMemory<byte> value = _payload.Slice(Position, length);
            Position += length;
            return value;
        }

        public int ReadLength()
        {
            long length = ReadLong();
            if ((ulong)length > int.MaxValue)
            {
                throw new SchemaRegistryRuleException($"Invalid Avro length {length}.");
            }

            return (int)length;
        }

        public long ReadLong()
        {
            ulong encoded = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                if (Position >= _payload.Length)
                {
                    throw new SchemaRegistryRuleException("Avro payload ended inside a variable-length integer.");
                }

                byte current = _payload.Span[Position++];
                if (shift == 63 && current > 1)
                {
                    throw new SchemaRegistryRuleException("Avro payload contains an invalid variable-length integer.");
                }

                encoded |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                {
                    return (long)(encoded >> 1) ^ -((long)encoded & 1);
                }
            }

            throw new SchemaRegistryRuleException("Avro payload contains an invalid variable-length integer.");
        }

        public ReadOnlyMemory<byte> Slice(int start)
        {
            return _payload.Slice(start, Position - start);
        }
    }
}

internal sealed class AvroTaggedFieldTransformerProvider : ISchemaRegistryTaggedFieldTransformerProvider
{
    private readonly ConditionalWeakTable<AvroSchema, SerializerPayloadTransformers> _serializerPayloads = new();
    private readonly ConditionalWeakTable<RegistrySchema, PayloadSchemaTransformers> _payloadSchemas = new();
    private readonly ConditionalWeakTable<RegistrySchema, AvroSchema> _resolvedSchemas = new();
    private readonly ConditionalWeakTable<RegistrySchema, PayloadSchemaTransformers>.CreateValueCallback
        _createPayloadTransformers;
    private readonly ConditionalWeakTable<AvroSchema, SerializerPayloadTransformers>.CreateValueCallback
        _createSerializerPayloadTransformers;
    private readonly int _maxSchemaDepth;
    private SerializerTransformerEntry? _lastSerializerTransformer;
    private PayloadSchemaTransformers? _lastPayloadSchema;

    internal AvroTaggedFieldTransformerProvider(int maxSchemaDepth = SchemaDocumentDepth.DefaultMax)
    {
        _maxSchemaDepth = maxSchemaDepth;
        _createPayloadTransformers = CreatePayloadTransformers;
        _createSerializerPayloadTransformers = CreateSerializerPayloadTransformers;
    }

    public ISchemaRegistryTaggedFieldTransformer Get(
        RegistrySchema payloadSchema,
        RegistrySchema? ruleOwnerSchema = null)
    {
        PayloadSchemaTransformers? payloadTransformers = Volatile.Read(ref _lastPayloadSchema);
        if (payloadTransformers is null ||
            !ReferenceEquals(payloadTransformers.PayloadSchema, payloadSchema))
        {
            payloadTransformers = _payloadSchemas.GetValue(
                payloadSchema,
                _createPayloadTransformers);
            Volatile.Write(ref _lastPayloadSchema, payloadTransformers);
        }

        return payloadTransformers.Get(ruleOwnerSchema ?? payloadSchema);
    }

    private PayloadSchemaTransformers CreatePayloadTransformers(RegistrySchema payloadSchema)
    {
        return new(payloadSchema, ResolveSchema(payloadSchema), this);
    }

    private AvroSchema ResolveSchema(RegistrySchema schema)
    {
        if (_resolvedSchemas.TryGetValue(schema, out AvroSchema? resolved))
        {
            return resolved;
        }

        if (schema.References is { Count: > 0 })
        {
            throw new SchemaRegistryRuleException(
                "Referenced Avro schema is not prepared. Consume through an asynchronous API or call WarmupAsync first.");
        }

        resolved = AvroSchemaParser.Parse(schema.SchemaString, _maxSchemaDepth);
        _resolvedSchemas.AddOrUpdate(schema, resolved);
        return _resolvedSchemas.GetValue(
            schema,
            static _ => throw new InvalidOperationException("Resolved Avro schema cache changed unexpectedly."));
    }

    internal ISchemaRegistryTaggedFieldTransformer GetResolved(
        RegistrySchema payloadSchema,
        AvroSchema avroSchema,
        RegistrySchema? ruleOwnerSchema = null)
    {
        _resolvedSchemas.AddOrUpdate(payloadSchema, avroSchema);
        PayloadSchemaTransformers? payloadTransformers = Volatile.Read(ref _lastPayloadSchema);
        if (payloadTransformers is null ||
            !ReferenceEquals(payloadTransformers.PayloadSchema, payloadSchema))
        {
            if (!_payloadSchemas.TryGetValue(payloadSchema, out payloadTransformers))
            {
                payloadTransformers = new PayloadSchemaTransformers(
                    payloadSchema,
                    avroSchema,
                    this);
                _payloadSchemas.AddOrUpdate(payloadSchema, payloadTransformers);
            }

            Volatile.Write(ref _lastPayloadSchema, payloadTransformers);
        }

        return payloadTransformers.Get(ruleOwnerSchema ?? payloadSchema);
    }

    internal AvroTaggedFieldTransformer Get(RegistrySchema schema, AvroSchema avroSchema)
    {
        SerializerTransformerEntry? entry = Volatile.Read(ref _lastSerializerTransformer);
        if (entry is not null &&
            ReferenceEquals(entry.Schema, schema) &&
            ReferenceEquals(entry.PayloadSchema, avroSchema))
        {
            return entry.Transformer;
        }

        entry = _serializerPayloads.GetValue(
                avroSchema,
                _createSerializerPayloadTransformers)
            .Get(schema);
        Volatile.Write(ref _lastSerializerTransformer, entry);
        return entry.Transformer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ReleaseOversizedOutputs()
    {
        AvroTaggedFieldTransformer.ReleaseOversizedOutputs();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static AvroTaggedFieldTransformer.WorkspaceOperation BeginOperation()
    {
        return AvroTaggedFieldTransformer.BeginOperation();
    }

    private SerializerPayloadTransformers CreateSerializerPayloadTransformers(AvroSchema payloadSchema)
    {
        return new(payloadSchema, _maxSchemaDepth);
    }

    private sealed class SerializerPayloadTransformers
    {
        private readonly ConditionalWeakTable<RegistrySchema, SerializerTransformerEntry> _owners = new();
        private readonly ConditionalWeakTable<RegistrySchema, SerializerTransformerEntry>.CreateValueCallback _create;
        private readonly AvroSchema _payloadSchema;
        private readonly int _maxSchemaDepth;
        private SerializerTransformerEntry? _lastOwner;

        public SerializerPayloadTransformers(AvroSchema payloadSchema, int maxSchemaDepth)
        {
            _payloadSchema = payloadSchema;
            _maxSchemaDepth = maxSchemaDepth;
            _create = Create;
        }

        public SerializerTransformerEntry Get(RegistrySchema owner)
        {
            SerializerTransformerEntry? entry = Volatile.Read(ref _lastOwner);
            if (entry is null || !ReferenceEquals(entry.Schema, owner))
            {
                entry = _owners.GetValue(owner, _create);
                Volatile.Write(ref _lastOwner, entry);
            }

            return entry;
        }

        private SerializerTransformerEntry Create(RegistrySchema owner)
        {
            return new(
            owner,
            _payloadSchema,
            AvroTaggedFieldTransformer.Get(
                _payloadSchema,
                owner,
                AvroSchemaParser.Parse(owner.SchemaString, _maxSchemaDepth)));
        }
    }

    private sealed class PayloadSchemaTransformers
    {
        private readonly AvroSchema _payloadSchema;
        private readonly AvroTaggedFieldTransformerProvider _provider;
        private readonly ConditionalWeakTable<RegistrySchema, TransformerEntry> _owners = new();
        private readonly ConditionalWeakTable<RegistrySchema, TransformerEntry>.CreateValueCallback _create;
        private TransformerEntry? _lastOwner;

        public PayloadSchemaTransformers(
            RegistrySchema payloadSchema,
            AvroSchema avroSchema,
            AvroTaggedFieldTransformerProvider provider)
        {
            PayloadSchema = payloadSchema;
            _payloadSchema = avroSchema;
            _provider = provider;
            _create = Create;
        }

        public RegistrySchema PayloadSchema
        {
            get;
        }

        public AvroTaggedFieldTransformer Get(RegistrySchema owner)
        {
            TransformerEntry? entry = Volatile.Read(ref _lastOwner);
            if (entry is null || !ReferenceEquals(entry.Schema, owner))
            {
                entry = _owners.GetValue(owner, _create);
                Volatile.Write(ref _lastOwner, entry);
            }

            return entry.Transformer;
        }

        private TransformerEntry Create(RegistrySchema owner)
        {
            return new(
            owner,
            AvroTaggedFieldTransformer.Get(
                _payloadSchema,
                owner,
                ReferenceEquals(owner, PayloadSchema)
                    ? _payloadSchema
                    : _provider.ResolveSchema(owner)));
        }
    }

    private sealed class TransformerEntry(
        RegistrySchema schema,
        AvroTaggedFieldTransformer transformer)
    {
        public RegistrySchema Schema
        {
            get;
        } = schema;

        public AvroTaggedFieldTransformer Transformer
        {
            get;
        } = transformer;
    }

    private sealed class SerializerTransformerEntry(
        RegistrySchema schema,
        AvroSchema payloadSchema,
        AvroTaggedFieldTransformer transformer)
    {
        public RegistrySchema Schema
        {
            get;
        } = schema;

        public AvroSchema PayloadSchema
        {
            get;
        } = payloadSchema;

        public AvroTaggedFieldTransformer Transformer
        {
            get;
        } = transformer;
    }
}
