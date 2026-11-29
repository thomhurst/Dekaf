using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Dekaf.SchemaRegistry.Protobuf;

internal sealed class ProtobufInlineRuleExecutor(
    ISchemaRegistryClient schemaRegistry,
    MessageDescriptor descriptor) : IInlineValidationRuleExecutor
{
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);
    private readonly ProtobufInlineRuleValidator _validator = new(descriptor, schemaRegistry);
    private readonly ConcurrentDictionary<int, Schema> _globalSchemas = [];
    private readonly ConcurrentDictionary<int, SchemaCacheEntry> _resolvedSchemas = [];
    private SchemaCacheEntry? _lastSchema;

    internal void Validate(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        Schema? schema,
        bool failFast)
    {
        Validate(payload, schemaId, subject: null, schema, failFast);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RequiresSubject(int schemaId, Schema? schema)
    {
        if (schema is null ||
            schemaRegistry is not IFormattedSchemaRegistryClient ||
            ProtobufInlineRuleValidator.IsSerializedDescriptor(schema.SchemaString))
        {
            return false;
        }

        SchemaCacheEntry? cached = Volatile.Read(ref _lastSchema);
        return (cached is not { SchemaId: var cachedSchemaId } || cachedSchemaId != schemaId) &&
               !_resolvedSchemas.ContainsKey(schemaId);
    }

    internal void Validate(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        string? subject,
        Schema? schema,
        bool failFast)
    {
        if (schema is null)
        {
            _validator.Validate(payload, schemaId, failFast);
            return;
        }

        Schema? resolved = ResolveSchema(schemaId, subject, schema);
        if (resolved is null)
        {
            _validator.Validate(payload, schemaId, failFast);
        }
        else
        {
            ((IInlineValidationRuleExecutor)_validator).Validate(
                payload,
                schemaId,
                subject,
                resolved,
                failFast);
        }
    }

    void IInlineValidationRuleExecutor.Validate(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        string? subject,
        Schema schema,
        bool failFast)
    {
        Validate(payload, schemaId, subject, schema, failFast);
    }

    private Schema? ResolveSchema(int schemaId, string? subject, Schema schema)
    {
        SchemaCacheEntry? cached = Volatile.Read(ref _lastSchema);
        if (cached is { SchemaId: var cachedSchemaId } && cachedSchemaId == schemaId)
        {
            return cached.Schema;
        }

        if (_resolvedSchemas.TryGetValue(schemaId, out cached))
        {
            Volatile.Write(ref _lastSchema, cached);
            return cached.Schema;
        }

        Schema candidate;
        try
        {
            candidate = ProtobufInlineRuleValidator.IsSerializedDescriptor(schema.SchemaString)
                ? schema
                : subject is not null && schemaRegistry is IFormattedSchemaRegistryClient formattedRegistry
                    ? GetSerializedSchema(formattedRegistry, schemaId, subject)
                    : _globalSchemas.GetOrAdd(
                    schemaId,
                    static (id, registry) => registry.GetSchemaSync(id, s_schemaRegistryTimeout),
                    schemaRegistry);
        }
        catch (Exception exception) when (exception is TimeoutException or
            HttpRequestException or SchemaRegistryException)
        {
            return null;
        }

        Schema? resolved = ProtobufInlineRuleValidator.IsSerializedDescriptor(candidate.SchemaString)
            ? candidate
            : null;
        if (resolved is null)
        {
            return null;
        }

        cached = _resolvedSchemas.GetOrAdd(
            schemaId,
            static (id, value) => new SchemaCacheEntry(id, value),
            resolved);
        Volatile.Write(ref _lastSchema, cached);
        return cached.Schema;
    }

    private static Schema GetSerializedSchema(
        IFormattedSchemaRegistryClient schemaRegistry,
        int schemaId,
        string subject)
    {
        using var timeout = new CancellationTokenSource(s_schemaRegistryTimeout);
        try
        {
            return schemaRegistry.GetSchemaWithFormatAsync(
                    schemaId,
                    subject,
                    ProtobufInlineRuleValidator.SerializedSchemaFormat,
                    timeout.Token)
                .WaitAsync(timeout.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Protobuf schema {schemaId} resolution timed out.",
                exception);
        }
    }

    private sealed record SchemaCacheEntry(int SchemaId, Schema Schema);
}

internal sealed class ProtobufInlineRuleValidator : IInlineValidationRuleExecutor
{
    internal const string SerializedSchemaFormat = "serialized";
    internal const int MaximumValidationDepth = 100;
    private static readonly TimeSpan s_referenceResolutionTimeout = TimeSpan.FromSeconds(30);
    private readonly ProtobufMessageRulePlan _root;
    private readonly string _rootMessageName;
    private readonly string _rootSchema;
    private readonly Dictionary<string, ByteString> _knownFiles;
    private readonly ISchemaRegistryClient? _schemaRegistry;
    private readonly ConcurrentDictionary<int, SchemaValidatorCacheEntry> _schemaValidators = [];
    private SchemaValidatorCacheEntry? _lastSchema;

    internal ProtobufInlineRuleValidator(
        MessageDescriptor descriptor,
        ISchemaRegistryClient? schemaRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        _rootMessageName = descriptor.FullName;
        _rootSchema = descriptor.File.SerializedData.ToBase64();
        _knownFiles = CreateKnownFileCatalog(descriptor.File);
        _schemaRegistry = schemaRegistry;
        var plans = new Dictionary<MessageDescriptor, ProtobufMessageRulePlan>();
        _root = ProtobufMessageRulePlan.Create(descriptor, plans);
        ProtobufMessageRulePlan.Complete(plans);
    }

    internal void Validate(ReadOnlyMemory<byte> payload, int schemaId, bool failFast)
    {
        List<ValidationRuleError>? violations = null;
        Span<char> initialPath = stackalloc char[256];
        var path = new ProtobufValidationPath(initialPath);
        try
        {
            _root.Validate(
                payload,
                schemaId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                failFast,
                ref violations,
                ref path,
                MaximumValidationDepth);
        }
        finally
        {
            path.Dispose();
        }

        if (violations is not null)
        {
            throw new ValidationRulesFailedException(violations);
        }
    }

    internal static bool IsSerializedDescriptor(ReadOnlySpan<char> schema)
    {
        for (int index = 0; index < schema.Length; index++)
        {
            char character = schema[index];
            if ((uint)(character - 'A') <= 'Z' - 'A' ||
                (uint)(character - 'a') <= 'z' - 'a' ||
                (uint)(character - '0') <= 9 ||
                character is '+' or '/' or '=' or ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            return false;
        }

        return schema.Length != 0;
    }

    void IInlineValidationRuleExecutor.Validate(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        string? subject,
        Schema schema,
        bool failFast)
    {
        SchemaValidatorCacheEntry? cached = Volatile.Read(ref _lastSchema);
        ProtobufInlineRuleValidator validator = cached is { SchemaId: var cachedSchemaId }
            && cachedSchemaId == schemaId
                ? cached.Validator
                : ResolveSchemaValidator(schemaId, schema);
        validator.Validate(payload, schemaId, failFast);
    }

    private ProtobufInlineRuleValidator ResolveSchemaValidator(int schemaId, Schema schema)
    {
        if (schema.SchemaType != SchemaType.Protobuf)
        {
            throw new SchemaRegistryRuleException(
                $"Schema {schemaId} is not a Protobuf schema (type: {schema.SchemaType}).");
        }

        SchemaValidatorCacheEntry cached = _schemaValidators.GetOrAdd(
            schemaId,
            static (id, state) => new SchemaValidatorCacheEntry(
                id,
                state.Owner.CreateSchemaValidator(state.Schema)),
            (Owner: this, Schema: schema));
        Volatile.Write(ref _lastSchema, cached);
        return cached.Validator;
    }

    private ProtobufInlineRuleValidator CreateSchemaValidator(Schema schema)
    {
        if (schema.References is not { Count: > 0 } &&
            string.Equals(schema.SchemaString, _rootSchema, StringComparison.Ordinal))
        {
            return this;
        }

        ByteString rootData;
        FileDescriptorProto rootProto;
        try
        {
            rootData = ByteString.FromBase64(schema.SchemaString);
            rootProto = FileDescriptorProto.Parser.ParseFrom(rootData);
        }
        catch (Exception exception) when (exception is FormatException or InvalidProtocolBufferException)
        {
            throw new SchemaRegistryRuleException(
                "Could not decode the registered Protobuf descriptor for inline validation.",
                exception);
        }

        var files = new List<ByteString>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, ByteString>? registeredFiles = ResolveReferences(schema);
        AddDependencies(rootProto, files, added, registeredFiles);
        files.Add(rootData);
        IReadOnlyList<FileDescriptor> descriptors;
        try
        {
            descriptors = FileDescriptor.BuildFromByteStrings(files);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidProtocolBufferException)
        {
            throw new SchemaRegistryRuleException(
                "Could not build the registered Protobuf descriptor for inline validation.",
                exception);
        }

        FileDescriptor? root = null;
        for (int index = 0; index < descriptors.Count; index++)
        {
            if (descriptors[index].Name == rootProto.Name)
            {
                root = descriptors[index];
                break;
            }
        }

        MessageDescriptor? message = root is null ? null : FindMessage(root.MessageTypes, _rootMessageName);
        if (message is null)
        {
            throw new SchemaRegistryRuleException(
                $"Registered Protobuf schema does not contain message '{_rootMessageName}'.");
        }

        return new ProtobufInlineRuleValidator(message, _schemaRegistry);
    }

    private void AddDependencies(
        FileDescriptorProto file,
        List<ByteString> files,
        HashSet<string> added,
        IReadOnlyDictionary<string, ByteString>? registeredFiles)
    {
        for (int index = 0; index < file.Dependency.Count; index++)
        {
            string name = file.Dependency[index];
            if (!added.Add(name))
            {
                continue;
            }

            if (registeredFiles is null || !registeredFiles.TryGetValue(name, out ByteString? data))
            {
                _knownFiles.TryGetValue(name, out data);
            }

            if (data is null)
            {
                throw new SchemaRegistryRuleException(
                    $"Registered Protobuf schema dependency '{name}' is unavailable for inline validation.");
            }

            FileDescriptorProto dependency = FileDescriptorProto.Parser.ParseFrom(data);
            AddDependencies(dependency, files, added, registeredFiles);
            files.Add(data);
        }
    }

    private Dictionary<string, ByteString>? ResolveReferences(Schema schema)
    {
        if (schema.References is not { Count: > 0 } references)
        {
            return null;
        }

        if (_schemaRegistry is null)
        {
            throw new SchemaRegistryRuleException(
                "Registered Protobuf schema references require a Schema Registry client.");
        }

        IFormattedSchemaRegistryClient formattedRegistry = _schemaRegistry as IFormattedSchemaRegistryClient
            ?? throw new SchemaRegistryRuleException(
                "Registered Protobuf schema references require formatted Schema Registry lookup.");
        var files = new Dictionary<string, ByteString>(StringComparer.Ordinal);
        var resolved = new Dictionary<(string Subject, int Version), ResolvedReference>();
        var expanded = new HashSet<(string Subject, int Version)>();
        ResolveReferences(references, formattedRegistry, files, resolved, expanded);
        return files;
    }

    private static void ResolveReferences(
        IReadOnlyList<SchemaReference> references,
        IFormattedSchemaRegistryClient schemaRegistry,
        Dictionary<string, ByteString> files,
        Dictionary<(string Subject, int Version), ResolvedReference> resolved,
        HashSet<(string Subject, int Version)> expanded)
    {
        for (int index = 0; index < references.Count; index++)
        {
            SchemaReference reference = references[index];
            (string Subject, int Version) key = (reference.Subject, reference.Version);
            if (!resolved.TryGetValue(key, out ResolvedReference resolvedReference))
            {
                RegisteredSchema registered;
                using var timeout = new CancellationTokenSource(s_referenceResolutionTimeout);
                try
                {
                    registered = schemaRegistry.GetSchemaBySubjectWithFormatAsync(
                            reference.Subject,
                            reference.Version.ToString(CultureInfo.InvariantCulture),
                            ignoreDeletedSchemas: true,
                            SerializedSchemaFormat,
                            timeout.Token)
                        .WaitAsync(timeout.Token)
                        .ConfigureAwait(false)
                        .GetAwaiter()
                        .GetResult();
                }
                catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Protobuf schema reference '{reference.Name}' resolution timed out.",
                        exception);
                }

                if (registered.Schema.SchemaType != SchemaType.Protobuf)
                {
                    throw new SchemaRegistryRuleException(
                        $"Protobuf schema reference '{reference.Name}' resolved to {registered.Schema.SchemaType}.");
                }

                ByteString data;
                try
                {
                    data = ByteString.FromBase64(registered.Schema.SchemaString);
                }
                catch (FormatException exception)
                {
                    throw new SchemaRegistryRuleException(
                        $"Could not decode Protobuf schema reference '{reference.Name}'.",
                        exception);
                }

                resolvedReference = new ResolvedReference(registered.Schema, data);
                resolved.Add(key, resolvedReference);
            }

            if (files.TryGetValue(reference.Name, out ByteString? existing) &&
                !existing.Span.SequenceEqual(resolvedReference.Data.Span))
            {
                throw new SchemaRegistryRuleException(
                    $"Protobuf schema reference '{reference.Name}' resolves to conflicting versions.");
            }

            files[reference.Name] = resolvedReference.Data;
            if (expanded.Add(key) && resolvedReference.Schema.References is { Count: > 0 } nested)
            {
                ResolveReferences(nested, schemaRegistry, files, resolved, expanded);
            }
        }
    }

    private readonly record struct ResolvedReference(Schema Schema, ByteString Data);

    private static Dictionary<string, ByteString> CreateKnownFileCatalog(FileDescriptor root)
    {
        var files = new Dictionary<string, ByteString>(StringComparer.Ordinal);
        AddFile(root, files);
        return files;

        static void AddFile(FileDescriptor file, Dictionary<string, ByteString> files)
        {
            if (!files.TryAdd(file.Name, file.SerializedData))
            {
                return;
            }

            for (int index = 0; index < file.Dependencies.Count; index++)
            {
                AddFile(file.Dependencies[index], files);
            }
        }
    }

    private static MessageDescriptor? FindMessage(
        IList<MessageDescriptor> messages,
        string fullName)
    {
        for (int index = 0; index < messages.Count; index++)
        {
            MessageDescriptor message = messages[index];
            if (message.FullName == fullName)
            {
                return message;
            }

            MessageDescriptor? nested = FindMessage(message.NestedTypes, fullName);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private sealed record SchemaValidatorCacheEntry(
        int SchemaId,
        ProtobufInlineRuleValidator Validator);
}

internal sealed class ProtobufMessageRulePlan
{
    private readonly MessageDescriptor _descriptor;
    private ProtobufCompiledRuleSet _messageRules = ProtobufCompiledRuleSet.Empty;
    private readonly Dictionary<int, ProtobufFieldRulePlan> _fields = [];
    private ProtobufFieldRulePlan[] _allFields = [];
    private ProtobufFieldRulePlan[] _ruleFields = [];
    private int _fieldSlotCount;
    private int _implicitRootSize;
    private int _oneofCount;
    private bool _usesSizes;
    private bool _hasMaps;
    private bool _hasCollectionChildren;
    private bool _requiresRuleSnapshots;

    internal bool HasAnyRules
    {
        get; private set;
    }

    private ProtobufMessageRulePlan(MessageDescriptor descriptor)
    {
        _descriptor = descriptor;
    }

    internal static ProtobufMessageRulePlan Create(
        MessageDescriptor descriptor,
        Dictionary<MessageDescriptor, ProtobufMessageRulePlan> plans)
    {
        if (plans.TryGetValue(descriptor, out ProtobufMessageRulePlan? existing))
        {
            return existing;
        }

        var plan = new ProtobufMessageRulePlan(descriptor);
        plans.Add(descriptor, plan);
        plan.Initialize(plans);
        return plan;
    }

    private void Initialize(Dictionary<MessageDescriptor, ProtobufMessageRulePlan> plans)
    {
        _messageRules = ProtobufCompiledRuleSet.Compile(
            ProtobufMetaRuleParser.ReadRules(_descriptor.GetOptions()),
            _descriptor);

        IList<FieldDescriptor> fields = _descriptor.Fields.InFieldNumberOrder();
        var allFields = new ProtobufFieldRulePlan[fields.Count];
        List<ProtobufFieldRulePlan>? ruleFields = null;
        int runtimeIndex = 0;
        for (int index = 0; index < fields.Count; index++)
        {
            FieldDescriptor descriptor = fields[index];
            var rules = ProtobufCompiledRuleSet.Compile(
                ProtobufMetaRuleParser.ReadRules(descriptor.GetOptions()),
                descriptor is { IsRepeated: false, FieldType: FieldType.Message or FieldType.Group }
                    ? descriptor.MessageType
                    : null,
                descriptor);
            FieldDescriptor? mapKey = descriptor.IsMap
                ? descriptor.MessageType.FindFieldByNumber(1)
                : null;
            FieldDescriptor? mapValue = descriptor.IsMap
                ? descriptor.MessageType.FindFieldByNumber(2)
                : null;
            MessageDescriptor? childDescriptor = mapValue is { FieldType: FieldType.Message or FieldType.Group }
                ? mapValue.MessageType
                : descriptor is { IsMap: false, FieldType: FieldType.Message or FieldType.Group }
                    ? descriptor.MessageType
                    : null;
            ProtobufMessageRulePlan? child = childDescriptor is null ? null : Create(childDescriptor, plans);
            var field = new ProtobufFieldRulePlan(
                descriptor,
                rules,
                child,
                mapKey,
                mapValue,
                runtimeIndex++,
                descriptor.ContainingOneof?.Index ?? -1);
            _fields.Add(descriptor.FieldNumber, field);
            allFields[index] = field;
            if (!rules.IsEmpty)
            {
                (ruleFields ??= []).Add(field);
            }

            _usesSizes |= descriptor.IsRepeated || rules.UsesSize;
            if (!descriptor.HasPresence)
            {
                _implicitRootSize++;
            }

            _hasMaps |= descriptor.IsMap;
            _requiresRuleSnapshots |= rules.RequiresMemberResolution;
        }

        _allFields = allFields;
        _ruleFields = ruleFields is null ? [] : [.. ruleFields];
        _fieldSlotCount = runtimeIndex;
        _oneofCount = _descriptor.Oneofs.Count;
        _usesSizes |= _messageRules.UsesSize;
        HasAnyRules = !_messageRules.IsEmpty || _ruleFields.Length != 0;
    }

    internal static void Complete(Dictionary<MessageDescriptor, ProtobufMessageRulePlan> plans)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (ProtobufMessageRulePlan plan in plans.Values)
            {
                if (plan.HasAnyRules)
                {
                    continue;
                }

                for (int index = 0; index < plan._allFields.Length; index++)
                {
                    if (plan._allFields[index].Child is not { HasAnyRules: true })
                    {
                        continue;
                    }

                    plan.HasAnyRules = true;
                    changed = true;
                    break;
                }
            }
        }

        foreach (ProtobufMessageRulePlan plan in plans.Values)
        {
            for (int index = 0; index < plan._allFields.Length; index++)
            {
                ProtobufFieldRulePlan field = plan._allFields[index];
                if (field.Descriptor.IsRepeated &&
                    field.Child is { HasAnyRules: true })
                {
                    plan._hasCollectionChildren = true;
                    break;
                }
            }
        }
    }

    internal void Validate(
        ReadOnlyMemory<byte> payload,
        int schemaId,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        ref ProtobufValidationPath path,
        int remainingDepth)
    {
        if (!HasAnyRules)
        {
            return;
        }

        if (remainingDepth == 0)
        {
            throw new SchemaRegistryRuleException(
                $"Could not evaluate Protobuf validation rules: message recursion exceeds {ProtobufInlineRuleValidator.MaximumValidationDepth} levels.");
        }

        if (!_messageRules.IsEmpty && !_messageRules.UsesRootSize)
        {
            _messageRules.Evaluate(
                ValidationCelValue.FromCollection(ValidationCelValueKind.Object, 0),
                payload,
                schemaId,
                now,
                failFast,
                ref violations,
                ref path);
            if (failFast && violations is not null)
            {
                return;
            }
        }

        if (_fields.Count == 0)
        {
            if (_messageRules.UsesRootSize)
            {
                _messageRules.Evaluate(
                    ValidationCelValue.FromCollection(ValidationCelValueKind.Object, 0),
                    payload,
                    schemaId,
                    now,
                    failFast,
                    ref violations,
                    ref path,
                    rootSize: 0);
            }

            return;
        }

        ValidationCelMemberValues values = CompiledValidationRule.GetMemberValues(_fieldSlotCount);
        ValidationCelSizeValues sizes = _usesSizes || _oneofCount != 0
            ? CompiledValidationRule.GetSizeValues(_fieldSlotCount + 1 + _oneofCount)
            : default;
        int oneofOffset = _fieldSlotCount + 1;
        var mergedMessages = new ProtobufMergedMessageBuffers(_fieldSlotCount);
        var reader = new ProtobufValidationWireReader(payload);
        int rootSize = _messageRules.UsesRootSize ? _implicitRootSize : -1;
        try
        {
            while (reader.TryRead(out ProtobufValidationWireField wireField))
            {
                if (!_fields.TryGetValue(wireField.Number, out ProtobufFieldRulePlan? field) ||
                    !field.Matches(wireField))
                {
                    continue;
                }

                if (rootSize >= 0 && field.AddsPresentRootMember(values, sizes, oneofOffset))
                {
                    rootSize++;
                }

                field.Observe(wireField, values, sizes, oneofOffset, ref mergedMessages);
            }

            if (_messageRules.UsesRootSize)
            {
                _messageRules.Evaluate(
                    ValidationCelValue.FromCollection(ValidationCelValueKind.Object, 0),
                    payload,
                    schemaId,
                    now,
                    failFast,
                    ref violations,
                    ref path,
                    rootSize);
                if (failFast && violations is not null)
                {
                    return;
                }
            }

            var singularChildren = new ProtobufSingularChildEntries(_allFields.Length);
            var mapEntries = new ProtobufMapEntries(GetMapEntryCount(sizes));
            try
            {
                singularChildren.Capture(_allFields, values);
                if (_hasMaps)
                {
                    reader = new ProtobufValidationWireReader(payload);
                    while (reader.TryRead(out ProtobufValidationWireField wireField))
                    {
                        if (!_fields.TryGetValue(wireField.Number, out ProtobufFieldRulePlan? field) ||
                            !field.Descriptor.IsMap ||
                            wireField.WireType != ProtobufWireType.LengthDelimited)
                        {
                            continue;
                        }

                        field.GetMapValue(
                            wireField.Payload,
                            out ValidationCelValue mapKey,
                            out ReadOnlyMemory<byte> mapPayload,
                            out byte[]? rentedMapPayload);
                        mapEntries.Add(field, mapKey, mapPayload, rentedMapPayload);
                    }

                    mapEntries.ApplyUniqueSizes(_allFields, sizes);
                }

                var ruleFields = new ProtobufRuleFieldEntries(
                    _ruleFields.Length,
                    _requiresRuleSnapshots);
                try
                {
                    ruleFields.Capture(_ruleFields, values, sizes);
                    for (int index = 0; index < _ruleFields.Length; index++)
                    {
                        ProtobufFieldRulePlan field = _ruleFields[index];
                        if (!ruleFields.TryGet(index, field, values, sizes, out ValidationCelValue ruleValue,
                                out ReadOnlyMemory<byte> messagePayload, out int collectionSize))
                        {
                            continue;
                        }

                        int mark = path.Length;
                        path.AppendField(field.Descriptor.Name);
                        field.Rules.Evaluate(
                            ruleValue,
                            field.Descriptor.IsRepeated ? payload : messagePayload,
                            schemaId,
                            now,
                            failFast,
                            ref violations,
                            ref path,
                            collectionSize);
                        path.Truncate(mark);
                        if (failFast && violations is not null)
                        {
                            return;
                        }
                    }
                }
                finally
                {
                    ruleFields.Dispose();
                }

                for (int index = 0; index < singularChildren.Count; index++)
                {
                    ref readonly ProtobufSingularChildEntry entry = ref singularChildren[index];

                    int mark = path.Length;
                    path.AppendField(entry.Field.Descriptor.Name);
                    entry.Field.Child!.Validate(
                        entry.Payload,
                        schemaId,
                        now,
                        failFast,
                        ref violations,
                        ref path,
                        remainingDepth - 1);
                    path.Truncate(mark);
                    if (failFast && violations is not null)
                    {
                        return;
                    }
                }

                if (_hasCollectionChildren)
                {
                    ValidateRepeatedChildren(
                        payload,
                        mapEntries,
                        schemaId,
                        now,
                        failFast,
                        ref violations,
                        ref path,
                        remainingDepth);
                }
            }
            finally
            {
                singularChildren.Dispose();
                mapEntries.Dispose();
            }
        }
        finally
        {
            mergedMessages.Dispose();
        }
    }

    private int GetMapEntryCount(ValidationCelSizeValues sizes)
    {
        if (!_hasMaps)
        {
            return 0;
        }

        int count = 0;
        for (int index = 0; index < _allFields.Length; index++)
        {
            ProtobufFieldRulePlan field = _allFields[index];
            if (field.Descriptor.IsMap && sizes.TryGet(field.RuntimeIndex + 1, out int fieldCount))
            {
                count = checked(count + fieldCount);
            }
        }

        return count;
    }

    private void ValidateRepeatedChildren(
        ReadOnlyMemory<byte> payload,
        ProtobufMapEntries mapEntries,
        int schemaId,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        ref ProtobufValidationPath path,
        int remainingDepth)
    {
        var reader = new ProtobufValidationWireReader(payload);
        Span<int> initialIndexes = stackalloc int[8];
        var repeatedIndexes = new ProtobufRepeatedIndexes(initialIndexes);
        try
        {
            while (reader.TryRead(out ProtobufValidationWireField wireField))
            {
                if (!_fields.TryGetValue(wireField.Number, out ProtobufFieldRulePlan? field) ||
                    field.Descriptor.IsMap ||
                    !field.Descriptor.IsRepeated ||
                    field.Child is not { HasAnyRules: true } ||
                    !ProtobufValidationValueDecoder.MatchesWireType(field.Descriptor, wireField.WireType))
                {
                    continue;
                }

                int mark = path.Length;
                path.AppendField(field.Descriptor.Name);
                path.AppendIndex(repeatedIndexes.Take(field.RuntimeIndex));
                field.Child.Validate(
                    wireField.Payload,
                    schemaId,
                    now,
                    failFast,
                    ref violations,
                    ref path,
                    remainingDepth - 1);
                path.Truncate(mark);
                if (failFast && violations is not null)
                {
                    return;
                }
            }

            for (int index = 0; index < mapEntries.Count; index++)
            {
                ref readonly ProtobufMapEntry entry = ref mapEntries[index];
                if (entry.Field.Child is not { HasAnyRules: true } child)
                {
                    continue;
                }

                int mark = path.Length;
                path.AppendField(entry.Field.Descriptor.Name);
                path.AppendMapKey(entry.Key);
                child.Validate(
                    entry.Payload,
                    schemaId,
                    now,
                    failFast,
                    ref violations,
                    ref path,
                    remainingDepth - 1);
                path.Truncate(mark);
                if (failFast && violations is not null)
                {
                    return;
                }
            }
        }
        finally
        {
            repeatedIndexes.Dispose();
        }
    }
}

internal sealed class ProtobufFieldRulePlan(
    FieldDescriptor descriptor,
    ProtobufCompiledRuleSet rules,
    ProtobufMessageRulePlan? child,
    FieldDescriptor? mapKey,
    FieldDescriptor? mapValue,
    int runtimeIndex,
    int oneofIndex)
{
    private readonly ValidationCelValue _defaultValue =
        ProtobufValidationValueDecoder.DeclaredDefault(descriptor);
    private readonly bool _isClosedEnum = descriptor.FieldType == FieldType.Enum &&
        ProtobufValidationValueDecoder.IsClosedEnum(descriptor);

    internal FieldDescriptor Descriptor
    {
        get;
    } = descriptor;
    internal ProtobufCompiledRuleSet Rules
    {
        get;
    } = rules;
    internal ProtobufMessageRulePlan? Child
    {
        get;
    } = child;
    internal int RuntimeIndex
    {
        get;
    } = runtimeIndex;

    internal bool AddsPresentRootMember(
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes,
        int oneofOffset)
    {
        return Descriptor.HasPresence &&
        !values.IsSet(RuntimeIndex) &&
        (oneofIndex < 0 || !sizes.TryGet(oneofOffset + oneofIndex, out _));
    }

    internal bool Matches(ProtobufValidationWireField field)
    {
        return ProtobufValidationValueDecoder.MatchesField(Descriptor, field, _isClosedEnum);
    }

    internal void GetMapValue(
        ReadOnlyMemory<byte> entryPayload,
        out ValidationCelValue key,
        out ReadOnlyMemory<byte> valuePayload,
        out byte[]? rentedValuePayload)
    {
        key = ProtobufValidationValueDecoder.Default(mapKey!);
        valuePayload = default;
        rentedValuePayload = null;
        bool valueObserved = false;
        int mergedLength = 0;
        try
        {
            var reader = new ProtobufValidationWireReader(entryPayload);
            while (reader.TryRead(out ProtobufValidationWireField field))
            {
                if (field.Number == mapKey!.FieldNumber &&
                    ProtobufValidationValueDecoder.MatchesWireType(mapKey, field.WireType))
                {
                    key = ProtobufValidationValueDecoder.Decode(mapKey, field);
                }
                else if (field.Number == mapValue!.FieldNumber &&
                         ProtobufValidationValueDecoder.MatchesWireType(mapValue, field.WireType))
                {
                    if (!valueObserved ||
                        mapValue.FieldType is not (FieldType.Message or FieldType.Group))
                    {
                        valuePayload = field.Payload;
                    }
                    else
                    {
                        int requiredLength = checked(valuePayload.Length + field.Payload.Length);
                        if (rentedValuePayload is null)
                        {
                            rentedValuePayload = ArrayPool<byte>.Shared.Rent(requiredLength);
                            valuePayload.Span.CopyTo(rentedValuePayload);
                            mergedLength = valuePayload.Length;
                        }
                        else if (rentedValuePayload.Length < requiredLength)
                        {
                            byte[] replacement = ArrayPool<byte>.Shared.Rent(requiredLength);
                            rentedValuePayload.AsSpan(0, mergedLength).CopyTo(replacement);
                            ArrayPool<byte>.Shared.Return(rentedValuePayload);
                            rentedValuePayload = replacement;
                        }

                        field.Payload.Span.CopyTo(rentedValuePayload.AsSpan(mergedLength));
                        mergedLength = requiredLength;
                        valuePayload = rentedValuePayload.AsMemory(0, mergedLength);
                    }

                    valueObserved = true;
                }
            }
        }
        catch
        {
            if (rentedValuePayload is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedValuePayload);
            }

            rentedValuePayload = null;
            throw;
        }
    }

    internal void Observe(
        ProtobufValidationWireField field,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes,
        int oneofOffset,
        ref ProtobufMergedMessageBuffers mergedMessages)
    {
        if (Descriptor.IsRepeated)
        {
            int count = field.WireType == ProtobufWireType.LengthDelimited &&
                        ProtobufValidationValueDecoder.IsPackable(Descriptor)
                ? ProtobufValidationValueDecoder.CountPacked(Descriptor, field.Payload, _isClosedEnum)
                : 1;
            if (!sizes.TryGet(RuntimeIndex + 1, out int current))
            {
                current = 0;
            }

            sizes.Set(RuntimeIndex + 1, checked(current + count));
            values.SetValue(
                RuntimeIndex,
                ValidationCelValue.FromCollection(ValidationCelValueKind.Array, RuntimeIndex + 1));
            return;
        }

        if (oneofIndex >= 0)
        {
            int oneofSlot = oneofOffset + oneofIndex;
            if (sizes.TryGet(oneofSlot, out int previous) && previous != RuntimeIndex)
            {
                values.Clear(previous);
                mergedMessages.Clear(previous);
            }

            sizes.Set(oneofSlot, RuntimeIndex);
        }

        ValidationCelValue decoded = ProtobufValidationValueDecoder.Decode(Descriptor, field);
        if (Descriptor.FieldType is FieldType.Message or FieldType.Group &&
            values.IsSet(RuntimeIndex))
        {
            decoded = ProtobufValidationValueDecoder.MergeMessage(
                Descriptor,
                field,
                values.GetValue(RuntimeIndex, default),
                decoded,
                RuntimeIndex,
                ref mergedMessages);
        }

        if (ProtobufValidationValueDecoder.IsImplicitDefault(Descriptor, decoded))
        {
            values.SetDefaultValue(RuntimeIndex, decoded);
        }
        else
        {
            values.SetValue(RuntimeIndex, decoded);
        }
    }

    internal void ApplyDefault(ValidationCelMemberValues values, ValidationCelSizeValues sizes)
    {
        if (values.IsSet(RuntimeIndex))
        {
            return;
        }

        if (Descriptor.IsRepeated)
        {
            sizes.Set(RuntimeIndex + 1, 0);
            values.SetValue(
                RuntimeIndex,
                ValidationCelValue.FromCollection(ValidationCelValueKind.Array, RuntimeIndex + 1));
        }
        else if (Descriptor.FieldType is not (FieldType.Message or FieldType.Group))
        {
            values.SetDefaultValue(RuntimeIndex, _defaultValue);
        }
    }

    internal bool ShouldValidate(ValidationCelMemberValues values)
    {
        return !Descriptor.HasPresence || values.IsPresent(RuntimeIndex);
    }

    internal ReadOnlyMemory<byte> GetMessagePayload(ValidationCelMemberValues values)
    {
        if (Descriptor is not { IsRepeated: false, FieldType: FieldType.Message or FieldType.Group } ||
            !values.IsSet(RuntimeIndex))
        {
            return default;
        }

        return values.GetValue(RuntimeIndex, default).Utf8Literal;
    }

    internal ValidationCelValue GetRuleValue(ValidationCelMemberValues values)
    {
        ValidationCelValue value = values.GetValue(RuntimeIndex, default);
        return Descriptor.IsRepeated ? value with
        {
            SizeIndex = 0
        } : value;
    }

    internal int GetCollectionSize(ValidationCelSizeValues sizes)
    {
        if (!Descriptor.IsRepeated)
        {
            return -1;
        }

        return sizes.TryGet(RuntimeIndex + 1, out int count) ? count : 0;
    }
}

internal ref struct ProtobufMergedMessageBuffers
{
    private readonly int _fieldCount;
    private byte[][]? _buffers;
    private int[]? _lengths;

    internal ProtobufMergedMessageBuffers(int fieldCount)
    {
        _fieldCount = fieldCount;
        _buffers = null;
        _lengths = null;
    }

    internal ReadOnlyMemory<byte> Merge(
        int fieldIndex,
        ReadOnlyMemory<byte> previous,
        ReadOnlyMemory<byte> current)
    {
        EnsureSlots();
        byte[][] buffers = _buffers!;
        int[] lengths = _lengths!;
        byte[] buffer = buffers[fieldIndex];
        int previousLength = lengths[fieldIndex];
        if (buffer is null)
        {
            buffer = ArrayPool<byte>.Shared.Rent(checked(previous.Length + current.Length));
            previous.Span.CopyTo(buffer);
            previousLength = previous.Length;
            buffers[fieldIndex] = buffer;
        }
        else if (buffer.Length - previousLength < current.Length)
        {
            byte[] replacement = ArrayPool<byte>.Shared.Rent(checked(previousLength + current.Length));
            buffer.AsSpan(0, previousLength).CopyTo(replacement);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = replacement;
            buffers[fieldIndex] = buffer;
        }

        current.Span.CopyTo(buffer.AsSpan(previousLength));
        int length = checked(previousLength + current.Length);
        lengths[fieldIndex] = length;
        return buffer.AsMemory(0, length);
    }

    internal void Clear(int fieldIndex)
    {
        if (_buffers?[fieldIndex] is not { } buffer)
        {
            return;
        }

        ArrayPool<byte>.Shared.Return(buffer);
        _buffers[fieldIndex] = null!;
        _lengths![fieldIndex] = 0;
    }

    private void EnsureSlots()
    {
        if (_buffers is not null)
        {
            return;
        }

        _buffers = ArrayPool<byte[]>.Shared.Rent(_fieldCount);
        Array.Clear(_buffers, 0, _fieldCount);
        _lengths = ArrayPool<int>.Shared.Rent(_fieldCount);
        Array.Clear(_lengths, 0, _fieldCount);
    }

    public void Dispose()
    {
        if (_buffers is null)
        {
            return;
        }

        for (int index = 0; index < _fieldCount; index++)
        {
            if (_buffers[index] is { } buffer)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        ArrayPool<byte[]>.Shared.Return(_buffers, clearArray: true);
        ArrayPool<int>.Shared.Return(_lengths!);
        _buffers = null;
        _lengths = null;
    }
}

internal struct ProtobufMapEntry
{
    internal ProtobufFieldRulePlan Field;
    internal int FieldIndex;
    internal ValidationCelValue Key;
    internal ReadOnlyMemory<byte> Payload;
}

internal struct ProtobufSingularChildEntry
{
    internal ProtobufFieldRulePlan Field;
    internal ReadOnlyMemory<byte> Payload;
}

internal struct ProtobufRuleFieldEntry
{
    internal ValidationCelValue Value;
    internal ReadOnlyMemory<byte> MessagePayload;
    internal int CollectionSize;
    internal bool IsSet;
}

internal ref struct ProtobufRuleFieldEntries
{
    private readonly int _count;
    private bool _capture;
    private ProtobufRuleFieldEntry[]? _entries;

    internal ProtobufRuleFieldEntries(int count, bool capture)
    {
        _count = count;
        _capture = capture;
        _entries = null;
    }

    internal void Capture(
        ReadOnlySpan<ProtobufFieldRulePlan> fields,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes)
    {
        for (int index = 0; index < fields.Length; index++)
        {
            fields[index].ApplyDefault(values, sizes);
        }

        if (!_capture)
        {
            return;
        }

        _capture = false;
        for (int index = 0; index < fields.Length; index++)
        {
            ProtobufFieldRulePlan field = fields[index];
            if (field.Rules.RequiresMemberResolution && values.IsSet(field.RuntimeIndex))
            {
                _capture = true;
                break;
            }
        }

        if (!_capture)
        {
            return;
        }

        _entries = ArrayPool<ProtobufRuleFieldEntry>.Shared.Rent(_count);
        for (int index = 0; index < fields.Length; index++)
        {
            ProtobufFieldRulePlan field = fields[index];
            ref ProtobufRuleFieldEntry entry = ref _entries[index];
            entry.IsSet = field.ShouldValidate(values);
            if (!entry.IsSet)
            {
                continue;
            }

            entry.Value = field.GetRuleValue(values);
            entry.MessagePayload = field.GetMessagePayload(values);
            entry.CollectionSize = field.GetCollectionSize(sizes);
        }
    }

    internal bool TryGet(
        int index,
        ProtobufFieldRulePlan field,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes,
        out ValidationCelValue value,
        out ReadOnlyMemory<byte> messagePayload,
        out int collectionSize)
    {
        if (_capture)
        {
            ref readonly ProtobufRuleFieldEntry entry = ref _entries![index];
            value = entry.Value;
            messagePayload = entry.MessagePayload;
            collectionSize = entry.CollectionSize;
            return entry.IsSet;
        }

        if (!field.ShouldValidate(values))
        {
            value = default;
            messagePayload = default;
            collectionSize = default;
            return false;
        }

        value = field.GetRuleValue(values);
        messagePayload = field.GetMessagePayload(values);
        collectionSize = field.GetCollectionSize(sizes);
        return true;
    }

    public void Dispose()
    {
        if (_entries is not null)
        {
            ArrayPool<ProtobufRuleFieldEntry>.Shared.Return(_entries, clearArray: true);
        }

        _entries = null;
    }
}

internal ref struct ProtobufSingularChildEntries
{
    private readonly int _capacity;
    private ProtobufSingularChildEntry[]? _entries;

    internal ProtobufSingularChildEntries(int capacity)
    {
        _capacity = capacity;
        _entries = null;
        Count = 0;
    }

    internal int Count
    {
        get; private set;
    }

    internal ref readonly ProtobufSingularChildEntry this[int index]
    {
        get
        {
            return ref _entries![index];
        }
    }

    internal void Capture(
        ReadOnlySpan<ProtobufFieldRulePlan> fields,
        ValidationCelMemberValues values)
    {
        for (int index = 0; index < fields.Length; index++)
        {
            ProtobufFieldRulePlan field = fields[index];
            if (field.Descriptor.IsRepeated ||
                field.Child is not { HasAnyRules: true } ||
                !values.IsSet(field.RuntimeIndex))
            {
                continue;
            }

            _entries ??= ArrayPool<ProtobufSingularChildEntry>.Shared.Rent(_capacity);
            ref ProtobufSingularChildEntry entry = ref _entries[Count++];
            entry.Field = field;
            entry.Payload = field.GetMessagePayload(values);
        }
    }

    public void Dispose()
    {
        if (_entries is not null)
        {
            ArrayPool<ProtobufSingularChildEntry>.Shared.Return(_entries, clearArray: true);
        }

        _entries = null;
        Count = 0;
    }
}

internal ref struct ProtobufMapEntries
{
    private ProtobufMapEntry[]? _entries;
    private int[]? _buckets;
    private byte[][]? _rentedPayloads;
    private int _rentedPayloadCount;
    private int _bucketCount;

    internal ProtobufMapEntries(int capacity)
    {
        Count = 0;
        _rentedPayloads = null;
        _rentedPayloadCount = 0;
        if (capacity == 0)
        {
            _entries = null;
            _buckets = null;
            _bucketCount = 0;
            return;
        }

        _entries = ArrayPool<ProtobufMapEntry>.Shared.Rent(capacity);
        int bucketCount = 4;
        while (bucketCount < capacity * 2)
        {
            bucketCount <<= 1;
        }

        _buckets = ArrayPool<int>.Shared.Rent(bucketCount);
        _bucketCount = bucketCount;
        Array.Clear(_buckets, 0, _bucketCount);
    }

    internal int Count
    {
        get; private set;
    }

    internal ref readonly ProtobufMapEntry this[int index]
    {
        get
        {
            return ref _entries![index];
        }
    }

    internal void Add(
        ProtobufFieldRulePlan field,
        ValidationCelValue key,
        ReadOnlyMemory<byte> payload,
        byte[]? rentedPayload)
    {
        if (rentedPayload is not null)
        {
            TrackRentedPayload(rentedPayload);
        }

        EnsureCapacity(Count + 1);
        int[] buckets = _buckets!;
        int bucket = (int)(Hash(field.RuntimeIndex, key) & (uint)(_bucketCount - 1));
        while (buckets[bucket] != 0)
        {
            ref ProtobufMapEntry existing = ref _entries![buckets[bucket] - 1];
            if (existing.FieldIndex == field.RuntimeIndex && KeysEqual(existing.Key, key))
            {
                existing.Key = key;
                existing.Payload = payload;
                return;
            }

            bucket = (bucket + 1) & (_bucketCount - 1);
        }

        ref ProtobufMapEntry entry = ref _entries![Count];
        entry.Field = field;
        entry.FieldIndex = field.RuntimeIndex;
        entry.Key = key;
        entry.Payload = payload;
        buckets[bucket] = ++Count;
    }

    internal bool AddKey(int fieldIndex, ValidationCelValue key)
    {
        if (_buckets is not null)
        {
            int existingBucket = (int)(Hash(fieldIndex, key) & (uint)(_bucketCount - 1));
            while (_buckets[existingBucket] != 0)
            {
                ref readonly ProtobufMapEntry existing = ref _entries![_buckets[existingBucket] - 1];
                if (existing.FieldIndex == fieldIndex && KeysEqual(existing.Key, key))
                {
                    return false;
                }

                existingBucket = (existingBucket + 1) & (_bucketCount - 1);
            }
        }

        EnsureCapacity(Count + 1);
        int[] buckets = _buckets!;
        int bucket = (int)(Hash(fieldIndex, key) & (uint)(_bucketCount - 1));
        while (buckets[bucket] != 0)
        {
            bucket = (bucket + 1) & (_bucketCount - 1);
        }

        ref ProtobufMapEntry entry = ref _entries![Count];
        entry.FieldIndex = fieldIndex;
        entry.Key = key;
        buckets[bucket] = ++Count;
        return true;
    }

    private void TrackRentedPayload(byte[] payload)
    {
        if (_rentedPayloads is null)
        {
            _rentedPayloads = ArrayPool<byte[]>.Shared.Rent(1);
        }
        else if (_rentedPayloadCount == _rentedPayloads.Length)
        {
            byte[][] replacement = ArrayPool<byte[]>.Shared.Rent(_rentedPayloads.Length * 2);
            _rentedPayloads.AsSpan(0, _rentedPayloadCount).CopyTo(replacement);
            ArrayPool<byte[]>.Shared.Return(_rentedPayloads, clearArray: true);
            _rentedPayloads = replacement;
        }

        _rentedPayloads[_rentedPayloadCount++] = payload;
    }

    private void EnsureCapacity(int requiredCount)
    {
        if (_entries is not null &&
            requiredCount <= _entries.Length &&
            requiredCount * 2 <= _bucketCount)
        {
            return;
        }

        ProtobufMapEntry[] entries = ArrayPool<ProtobufMapEntry>.Shared.Rent(requiredCount);
        if (_entries is not null)
        {
            _entries.AsSpan(0, Count).CopyTo(entries);
        }

        int bucketCount = 4;
        while (bucketCount < requiredCount * 2)
        {
            bucketCount <<= 1;
        }

        int[] buckets = ArrayPool<int>.Shared.Rent(bucketCount);
        Array.Clear(buckets, 0, bucketCount);
        for (int index = 0; index < Count; index++)
        {
            ref readonly ProtobufMapEntry entry = ref entries[index];
            int bucket = (int)(Hash(entry.FieldIndex, entry.Key) & (uint)(bucketCount - 1));
            while (buckets[bucket] != 0)
            {
                bucket = (bucket + 1) & (bucketCount - 1);
            }

            buckets[bucket] = index + 1;
        }

        if (_entries is not null)
        {
            ArrayPool<ProtobufMapEntry>.Shared.Return(_entries, clearArray: true);
        }

        if (_buckets is not null)
        {
            ArrayPool<int>.Shared.Return(_buckets);
        }

        _entries = entries;
        _buckets = buckets;
        _bucketCount = bucketCount;
    }

    internal void ApplyUniqueSizes(
        ReadOnlySpan<ProtobufFieldRulePlan> fields,
        ValidationCelSizeValues sizes)
    {
        for (int index = 0; index < fields.Length; index++)
        {
            ProtobufFieldRulePlan field = fields[index];
            if (field.Descriptor.IsMap)
            {
                sizes.Set(field.RuntimeIndex + 1, 0);
            }
        }

        for (int index = 0; index < Count; index++)
        {
            int fieldIndex = _entries![index].Field.RuntimeIndex + 1;
            _ = sizes.TryGet(fieldIndex, out int count);
            sizes.Set(fieldIndex, count + 1);
        }
    }

    private static uint Hash(int fieldIndex, ValidationCelValue key)
    {
        uint hash = unchecked((uint)fieldIndex * 16777619u) ^ (uint)key.Kind;
        if (key.Kind == ValidationCelValueKind.Boolean)
        {
            return (hash ^ (key.Boolean ? 1u : 0u)) * 16777619u;
        }

        if (key.Kind == ValidationCelValueKind.Number)
        {
            return (hash ^ unchecked((uint)key.Number.GetHashCode())) * 16777619u;
        }

        ReadOnlySpan<byte> bytes = key.Utf8Literal.Span;
        for (int index = 0; index < bytes.Length; index++)
        {
            hash = (hash ^ bytes[index]) * 16777619u;
        }

        return hash;
    }

    private static bool KeysEqual(ValidationCelValue left, ValidationCelValue right)
    {
        if (left.Kind != right.Kind)
        {
            return false;
        }

        return left.Kind switch
        {
            ValidationCelValueKind.Boolean => left.Boolean == right.Boolean,
            ValidationCelValueKind.Number => left.Number == right.Number,
            ValidationCelValueKind.String or ValidationCelValueKind.Bytes =>
                left.Utf8Literal.Span.SequenceEqual(right.Utf8Literal.Span),
            _ => false
        };
    }

    public void Dispose()
    {
        if (_rentedPayloads is not null)
        {
            for (int index = 0; index < _rentedPayloadCount; index++)
            {
                ArrayPool<byte>.Shared.Return(_rentedPayloads[index]);
            }

            ArrayPool<byte[]>.Shared.Return(_rentedPayloads, clearArray: true);
        }

        if (_entries is not null)
        {
            ArrayPool<ProtobufMapEntry>.Shared.Return(_entries, clearArray: true);
        }

        if (_buckets is not null)
        {
            ArrayPool<int>.Shared.Return(_buckets);
        }

        _entries = null;
        _buckets = null;
        _rentedPayloads = null;
        _rentedPayloadCount = 0;
        _bucketCount = 0;
        Count = 0;
    }
}

internal sealed class ProtobufCompiledRuleSet
{
    internal static ProtobufCompiledRuleSet Empty
    {
        get;
    } = new([], null, null, null, false, false, false, 0);

    private readonly CompiledValidationRule[] _rules;
    private readonly ProtobufMemberResolver? _members;
    private readonly MessageDescriptor? _valueDescriptor;
    private readonly FieldDescriptor? _valueFieldDescriptor;
    private readonly bool _usesCachedEquality;
    private readonly int _memberCount;

    private ProtobufCompiledRuleSet(
        CompiledValidationRule[] rules,
        ProtobufMemberResolver? members,
        MessageDescriptor? valueDescriptor,
        FieldDescriptor? valueFieldDescriptor,
        bool usesSize,
        bool usesRootSize,
        bool usesCachedEquality,
        int memberCount)
    {
        _rules = rules;
        _members = members;
        _valueDescriptor = valueDescriptor;
        _valueFieldDescriptor = valueFieldDescriptor;
        UsesSize = usesSize;
        UsesRootSize = usesRootSize;
        _usesCachedEquality = usesCachedEquality;
        _memberCount = memberCount;
    }

    internal bool IsEmpty => _rules.Length == 0;
    internal bool UsesSize
    {
        get;
    }
    internal bool UsesRootSize
    {
        get;
    }
    internal bool RequiresMemberResolution => _members is not null;

    internal static ProtobufCompiledRuleSet Compile(
        IReadOnlyList<ValidationRule> rules,
        MessageDescriptor? valueDescriptor = null,
        FieldDescriptor? valueFieldDescriptor = null)
    {
        if (rules.Count == 0)
        {
            return Empty;
        }

        var memberIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var memberPaths = new List<byte[][]>();
        var usedMemberIndexes = new HashSet<int>();
        var compiled = new CompiledValidationRule[rules.Count];
        bool usesSize = false;
        bool usesRootSize = false;
        bool usesCachedEquality = false;
        int equalityIndexOffset = 0;
        for (int index = 0; index < rules.Count; index++)
        {
            var rule = CompiledValidationRule.Compile(
                rules[index],
                memberIndexes,
                memberPaths,
                usedMemberIndexes,
                equalityIndexOffset);
            compiled[index] = rule;
            usesSize |= rule.UsesSize;
            usesRootSize |= rule.UsesRootSize;
            usesCachedEquality |= rule.UsesCachedEquality;
            equalityIndexOffset += rule.EqualityPairs.Length;
        }

        ProtobufMemberResolver? members = usedMemberIndexes.Count == 0 || valueDescriptor is null
            ? null
            : ProtobufMemberResolver.Create(valueDescriptor, memberPaths, usedMemberIndexes);
        return new ProtobufCompiledRuleSet(
            compiled,
            members,
            valueDescriptor,
            valueFieldDescriptor,
            usesSize,
            usesRootSize,
            usesCachedEquality,
            memberPaths.Count);
    }

    internal static ProtobufCompiledRuleSet Compile(IReadOnlyList<ValidationRule> rules)
    {
        return Compile(rules, valueDescriptor: null, valueFieldDescriptor: null);
    }

    internal void Evaluate(
        ValidationCelValue value,
        ReadOnlyMemory<byte> messagePayload,
        int schemaId,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        ref ProtobufValidationPath path,
        int rootSize = -1)
    {
        if (_valueFieldDescriptor is { IsRepeated: true } && value.Kind == ValidationCelValueKind.Array)
        {
            value = value with
            {
                Utf8Literal = messagePayload
            };
        }

        ValidationCelMemberValues memberValues = _memberCount == 0
            ? default
            : CompiledValidationRule.GetMemberValues(_memberCount);
        ValidationCelSizeValues sizes = UsesSize || _members is not null
            ? CompiledValidationRule.GetSizeValues(_memberCount + 1)
            : default;
        if (rootSize >= 0 && UsesSize)
        {
            sizes.Set(0, rootSize);
        }

        if (_members is not null)
        {
            _members.Resolve(messagePayload, memberValues, sizes);
        }

        uint equalityGeneration = _usesCachedEquality
            ? CompiledValidationRule.BeginEqualityResolution()
            : 0;

        ValidationCelStrings.Begin(_memberCount + 1, messagePayload.Length);
        try
        {
            for (int index = 0; index < _rules.Length; index++)
            {
                CompiledValidationRule rule = _rules[index];
                try
                {
                    PrepareMessageEqualities(rule, value, memberValues, equalityGeneration);
                    ValidationResult result = rule.Evaluate(value, now, memberValues, sizes, equalityGeneration);
                    if (result.Kind == ValidationResultKind.Boolean ? result.Boolean : result.String!.Length == 0)
                    {
                        continue;
                    }

                    (violations ??= []).Add(new ValidationRuleError(
                        rule.Rule,
                        path.ToString(),
                        result.Kind == ValidationResultKind.String ? result.String : null));
                }
                catch (SchemaRegistryRuleException exception)
                {
                    (violations ??= []).Add(new ValidationRuleError(
                        rule.Rule,
                        path.ToString(),
                        cause: exception));
                }

                if (failFast && violations is not null)
                {
                    return;
                }
            }
        }
        finally
        {
            ValidationCelStrings.End();
        }
    }

    private void PrepareMessageEqualities(
        CompiledValidationRule rule,
        ValidationCelValue rootValue,
        ValidationCelMemberValues memberValues,
        uint equalityGeneration)
    {
        ValidationCelEqualityPair[] pairs = rule.EqualityPairs;
        for (int index = 0; index < pairs.Length; index++)
        {
            ValidationCelEqualityPair pair = pairs[index];
            ValidationCelValue left = GetValue(pair.LeftValueIndex, rootValue, memberValues);
            ValidationCelValue right = GetValue(pair.RightValueIndex, rootValue, memberValues);
            if (left.Kind != right.Kind || !left.Json.IsEmpty || !right.Json.IsEmpty)
            {
                continue;
            }

            bool equal = left.Kind switch
            {
                ValidationCelValueKind.Object => AreMessageValuesEqual(
                    pair,
                    left,
                    right),
                ValidationCelValueKind.Array => AreCollectionValuesEqual(
                    pair,
                    left,
                    right),
                _ => false
            };
            CompiledValidationRule.SetEquality(
                equalityGeneration,
                pair.EqualityIndex,
                equal);
        }
    }

    private bool AreMessageValuesEqual(
        ValidationCelEqualityPair pair,
        ValidationCelValue left,
        ValidationCelValue right)
    {
        MessageDescriptor? leftDescriptor = GetMessageDescriptor(pair.LeftValueIndex);
        MessageDescriptor? rightDescriptor = GetMessageDescriptor(pair.RightValueIndex);
        return leftDescriptor is not null &&
            ReferenceEquals(leftDescriptor, rightDescriptor) &&
            ProtobufSemanticEquality.AreEqual(
                leftDescriptor,
                left.Utf8Literal,
                right.Utf8Literal);
    }

    private bool AreCollectionValuesEqual(
        ValidationCelEqualityPair pair,
        ValidationCelValue left,
        ValidationCelValue right)
    {
        FieldDescriptor? leftDescriptor = GetFieldDescriptor(pair.LeftValueIndex);
        FieldDescriptor? rightDescriptor = GetFieldDescriptor(pair.RightValueIndex);
        return leftDescriptor is { IsRepeated: true } &&
            rightDescriptor is { IsRepeated: true } &&
            ProtobufSemanticEquality.AreRepeatedFieldValuesEqual(
                leftDescriptor,
                left.Utf8Literal,
                rightDescriptor,
                right.Utf8Literal);
    }

    private static ValidationCelValue GetValue(
        int valueIndex,
        ValidationCelValue rootValue,
        ValidationCelMemberValues memberValues)
    {
        return valueIndex == 0
            ? rootValue
            : memberValues.GetValue(valueIndex - 1, default);
    }

    private MessageDescriptor? GetMessageDescriptor(int valueIndex)
    {
        return valueIndex == 0
            ? _valueDescriptor
            : _members?.GetMessageDescriptor(valueIndex - 1);
    }

    private FieldDescriptor? GetFieldDescriptor(int valueIndex)
    {
        return valueIndex == 0
            ? _valueFieldDescriptor
            : _members?.GetFieldDescriptor(valueIndex - 1);
    }
}

internal sealed class ProtobufMemberResolver
{
    private readonly Dictionary<int, ProtobufMemberNode> _fields = [];
    private readonly int _oneofCount;
    private readonly FieldDescriptor?[] _memberDescriptors;
    private ProtobufMemberNode[] _nodes = [];
    private bool _hasMapMembers;

    private ProtobufMemberResolver(
        MessageDescriptor descriptor,
        FieldDescriptor?[] memberDescriptors)
    {
        _oneofCount = descriptor.Oneofs.Count;
        _memberDescriptors = memberDescriptors;
    }

    internal static ProtobufMemberResolver Create(
        MessageDescriptor descriptor,
        IReadOnlyList<byte[][]> paths,
        IReadOnlyCollection<int> usedIndexes)
    {
        var memberDescriptors = new FieldDescriptor?[paths.Count];
        var resolver = new ProtobufMemberResolver(descriptor, memberDescriptors);
        foreach (int memberIndex in usedIndexes)
        {
            resolver.Add(descriptor, paths[memberIndex], memberIndex, depth: 0);
        }

        resolver.Freeze();
        return resolver;
    }

    private void Freeze()
    {
        _nodes = [.. _fields.Values];
        for (int index = 0; index < _nodes.Length; index++)
        {
            ProtobufMemberNode node = _nodes[index];
            node.RuntimeIndex = index;
            _hasMapMembers |= node is { MemberIndex: >= 0, Descriptor: { IsMap: true } };
            node.Child?.Freeze();
        }
    }

    private void Add(MessageDescriptor descriptor, byte[][] path, int memberIndex, int depth)
    {
        if (depth >= ProtobufInlineRuleValidator.MaximumValidationDepth)
        {
            throw new SchemaRegistryRuleException(
                $"Protobuf validation member path exceeds {ProtobufInlineRuleValidator.MaximumValidationDepth} levels.");
        }

        string name = Encoding.UTF8.GetString(path[depth]);
        FieldDescriptor field = descriptor.FindFieldByName(name)
            ?? throw new SchemaRegistryRuleException(
                $"Protobuf validation rule refers to unknown field '{name}' on '{descriptor.FullName}'.");
        if (!_fields.TryGetValue(field.FieldNumber, out ProtobufMemberNode? node))
        {
            node = new ProtobufMemberNode(field);
            _fields.Add(field.FieldNumber, node);
        }

        if (field.ContainingOneof is { } oneof)
        {
            for (int index = 0; index < oneof.Fields.Count; index++)
            {
                FieldDescriptor sibling = oneof.Fields[index];
                _fields.TryAdd(sibling.FieldNumber, new ProtobufMemberNode(sibling));
            }
        }

        if (depth == path.Length - 1)
        {
            node.MemberIndex = memberIndex;
            _memberDescriptors[memberIndex] = field;
            return;
        }

        if (field is not { IsRepeated: false, FieldType: FieldType.Message or FieldType.Group })
        {
            throw new SchemaRegistryRuleException(
                $"Protobuf validation member path cannot descend through '{field.FullName}'.");
        }

        node.Child ??= new ProtobufMemberResolver(field.MessageType, _memberDescriptors);
        node.Child.Add(field.MessageType, path, memberIndex, depth + 1);
    }

    internal MessageDescriptor? GetMessageDescriptor(int memberIndex)
    {
        FieldDescriptor? descriptor = _memberDescriptors[memberIndex];
        return descriptor?.FieldType is FieldType.Message or FieldType.Group
            ? descriptor.MessageType
            : null;
    }

    internal FieldDescriptor? GetFieldDescriptor(int memberIndex)
    {
        return _memberDescriptors[memberIndex];
    }

    internal void Resolve(
        ReadOnlyMemory<byte> payload,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes)
    {
        if (_hasMapMembers)
        {
            ResolveWithMaps(payload, values, sizes);
            return;
        }

        var nestedPayloads = new ProtobufNestedMemberPayloads(_nodes.Length);
        Span<int> initialOneofs = stackalloc int[8];
        var oneofs = new ProtobufOneofSelections(_oneofCount, initialOneofs);
        var reader = new ProtobufValidationWireReader(payload);
        try
        {
            while (reader.TryRead(out ProtobufValidationWireField field))
            {
                if (!_fields.TryGetValue(field.Number, out ProtobufMemberNode? node) ||
                    !node.Matches(field))
                {
                    continue;
                }

                int previous = oneofs.Select(node.OneofIndex, node.RuntimeIndex);
                if (previous >= 0 && previous != node.RuntimeIndex)
                {
                    _nodes[previous].Clear(values, ref nestedPayloads);
                }

                node.Observe(field, values, sizes, ref nestedPayloads);
            }

            for (int index = 0; index < _nodes.Length; index++)
            {
                ProtobufMemberNode node = _nodes[index];
                node.ApplyDefault(payload, values, sizes);
                if (node.Child is not null)
                {
                    _ = nestedPayloads.TryGet(index, out ReadOnlyMemory<byte> childPayload);
                    node.Child.Resolve(childPayload, values, sizes);
                }
            }
        }
        finally
        {
            oneofs.Dispose();
            nestedPayloads.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ResolveWithMaps(
        ReadOnlyMemory<byte> payload,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes)
    {
        var nestedPayloads = new ProtobufNestedMemberPayloads(_nodes.Length);
        Span<int> initialOneofs = stackalloc int[8];
        var oneofs = new ProtobufOneofSelections(_oneofCount, initialOneofs);
        var mapKeys = new ProtobufMapEntries(capacity: 0);
        var reader = new ProtobufValidationWireReader(payload);
        try
        {
            while (reader.TryRead(out ProtobufValidationWireField field))
            {
                if (!_fields.TryGetValue(field.Number, out ProtobufMemberNode? node) ||
                    !node.Matches(field))
                {
                    continue;
                }

                int previous = oneofs.Select(node.OneofIndex, node.RuntimeIndex);
                if (previous >= 0 && previous != node.RuntimeIndex)
                {
                    _nodes[previous].Clear(values, ref nestedPayloads);
                }

                node.ObserveWithMaps(field, values, sizes, ref nestedPayloads, ref mapKeys);
            }

            for (int index = 0; index < _nodes.Length; index++)
            {
                ProtobufMemberNode node = _nodes[index];
                node.ApplyDefault(payload, values, sizes);
                if (node.Child is not null)
                {
                    _ = nestedPayloads.TryGet(index, out ReadOnlyMemory<byte> childPayload);
                    node.Child.Resolve(childPayload, values, sizes);
                }
            }
        }
        finally
        {
            mapKeys.Dispose();
            oneofs.Dispose();
            nestedPayloads.Dispose();
        }
    }
}

internal sealed class ProtobufMemberNode(FieldDescriptor descriptor)
{
    private readonly ValidationCelValue _defaultValue =
        ProtobufValidationValueDecoder.DeclaredDefault(descriptor);
    private readonly bool _isClosedEnum = descriptor.FieldType == FieldType.Enum &&
        ProtobufValidationValueDecoder.IsClosedEnum(descriptor);
    private readonly FieldDescriptor? _mapKey = descriptor.IsMap
        ? descriptor.MessageType.FindFieldByNumber(1)
        : null;

    internal FieldDescriptor Descriptor => descriptor;
    internal int MemberIndex
    {
        get; set;
    } = -1;
    internal int RuntimeIndex
    {
        get; set;
    }
    internal int OneofIndex
    {
        get;
    } = descriptor.ContainingOneof?.Index ?? -1;
    internal ProtobufMemberResolver? Child
    {
        get; set;
    }

    internal bool Matches(ProtobufValidationWireField field)
    {
        return ProtobufValidationValueDecoder.MatchesField(descriptor, field, _isClosedEnum);
    }

    internal void Observe(
        ProtobufValidationWireField field,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes,
        ref ProtobufNestedMemberPayloads nestedPayloads)
    {
        if (MemberIndex >= 0)
        {
            if (descriptor.IsRepeated)
            {
                int count = field.WireType == ProtobufWireType.LengthDelimited &&
                            ProtobufValidationValueDecoder.IsPackable(descriptor)
                    ? ProtobufValidationValueDecoder.CountPacked(descriptor, field.Payload, _isClosedEnum)
                    : 1;
                if (!sizes.TryGet(MemberIndex + 1, out int current))
                {
                    current = 0;
                }

                sizes.Set(MemberIndex + 1, checked(current + count));
                values.SetValue(
                    MemberIndex,
                    ValidationCelValue.FromCollection(ValidationCelValueKind.Array, MemberIndex + 1));
            }
            else
            {
                ValidationCelValue decoded = ProtobufValidationValueDecoder.Decode(descriptor, field);
                if (descriptor.FieldType is FieldType.Message or FieldType.Group &&
                    values.IsSet(MemberIndex))
                {
                    decoded = ProtobufValidationValueDecoder.MergeMessage(
                        descriptor,
                        field,
                        values.GetValue(MemberIndex, default),
                        decoded,
                        RuntimeIndex,
                        ref nestedPayloads);
                }

                if (ProtobufValidationValueDecoder.IsImplicitDefault(descriptor, decoded))
                {
                    values.SetDefaultValue(MemberIndex, decoded);
                }
                else
                {
                    values.SetValue(MemberIndex, decoded);
                }
            }
        }

        if (Child is not null &&
            field.WireType is ProtobufWireType.LengthDelimited or ProtobufWireType.StartGroup)
        {
            nestedPayloads.Observe(RuntimeIndex, field.Payload);
        }
    }

    internal void ApplyDefault(
        ReadOnlyMemory<byte> parentPayload,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes)
    {
        if (MemberIndex < 0)
        {
            return;
        }

        if (descriptor.IsRepeated)
        {
            if (!values.IsSet(MemberIndex))
            {
                sizes.Set(MemberIndex + 1, 0);
            }

            values.SetValue(
                MemberIndex,
                ValidationCelValue.FromCollection(
                    ValidationCelValueKind.Array,
                    MemberIndex + 1,
                    parentPayload));
        }
        else if (!values.IsSet(MemberIndex))
        {
            values.SetDefaultValue(MemberIndex, _defaultValue);
        }
    }

    internal void ObserveWithMaps(
        ProtobufValidationWireField field,
        ValidationCelMemberValues values,
        ValidationCelSizeValues sizes,
        ref ProtobufNestedMemberPayloads nestedPayloads,
        ref ProtobufMapEntries mapKeys)
    {
        if (!descriptor.IsMap || MemberIndex < 0)
        {
            Observe(field, values, sizes, ref nestedPayloads);
            return;
        }

        if (mapKeys.AddKey(RuntimeIndex, ReadMapKey(field.Payload)))
        {
            if (!sizes.TryGet(MemberIndex + 1, out int current))
            {
                current = 0;
            }

            sizes.Set(MemberIndex + 1, checked(current + 1));
        }

        values.SetValue(
            MemberIndex,
            ValidationCelValue.FromCollection(ValidationCelValueKind.Array, MemberIndex + 1));
    }

    internal void Clear(
        ValidationCelMemberValues values,
        ref ProtobufNestedMemberPayloads nestedPayloads)
    {
        if (MemberIndex >= 0)
        {
            values.Clear(MemberIndex);
        }

        nestedPayloads.Clear(RuntimeIndex);
    }

    private ValidationCelValue ReadMapKey(ReadOnlyMemory<byte> payload)
    {
        FieldDescriptor mapKey = _mapKey!;
        ValidationCelValue key = ProtobufValidationValueDecoder.Default(mapKey);
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field.Number == mapKey.FieldNumber &&
                ProtobufValidationValueDecoder.MatchesWireType(mapKey, field.WireType))
            {
                key = ProtobufValidationValueDecoder.Decode(mapKey, field);
            }
        }

        return key;
    }
}

internal ref struct ProtobufOneofSelections
{
    private Span<int> _selections;
    private int[]? _rented;

    internal ProtobufOneofSelections(int count, Span<int> initial)
    {
        if (count <= initial.Length)
        {
            _selections = initial[..count];
            _rented = null;
        }
        else
        {
            _rented = ArrayPool<int>.Shared.Rent(count);
            _selections = _rented.AsSpan(0, count);
        }

        _selections.Fill(-1);
    }

    internal int Select(int oneofIndex, int runtimeIndex)
    {
        if (oneofIndex < 0)
        {
            return -1;
        }

        ref int selected = ref _selections[oneofIndex];
        int previous = selected;
        selected = runtimeIndex;
        return previous;
    }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<int>.Shared.Return(_rented);
        }

        _rented = null;
        _selections = default;
    }
}

internal ref struct ProtobufNestedMemberPayloads
{
    private readonly int _count;
    private ReadOnlyMemory<byte>[]? _payloads;
    private byte[]? _observed;
    private ProtobufMergedMessageBuffers _childMerged;
    private ProtobufMergedMessageBuffers _memberMerged;

    internal ProtobufNestedMemberPayloads(int count)
    {
        _count = count;
        _payloads = null;
        _observed = null;
        _childMerged = new ProtobufMergedMessageBuffers(count);
        _memberMerged = new ProtobufMergedMessageBuffers(count);
    }

    internal void Observe(int index, ReadOnlyMemory<byte> payload)
    {
        EnsurePayloads();
        ref ReadOnlyMemory<byte> current = ref _payloads![index];
        current = _observed![index] == 0
            ? payload
            : _childMerged.Merge(index, current, payload);
        _observed[index] = 1;
    }

    internal ReadOnlyMemory<byte> Merge(
        int index,
        ReadOnlyMemory<byte> previous,
        ReadOnlyMemory<byte> current)
    {
        return _memberMerged.Merge(index, previous, current);
    }

    internal void Clear(int index)
    {
        if (_payloads is not null)
        {
            _payloads[index] = default;
            _observed![index] = 0;
        }

        _childMerged.Clear(index);
        _memberMerged.Clear(index);
    }

    internal bool TryGet(int index, out ReadOnlyMemory<byte> payload)
    {
        if (_payloads is null || _observed![index] == 0)
        {
            payload = default;
            return false;
        }

        payload = _payloads[index];
        return true;
    }

    private void EnsurePayloads()
    {
        if (_payloads is not null)
        {
            return;
        }

        _payloads = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(_count);
        Array.Clear(_payloads, 0, _count);
        _observed = ArrayPool<byte>.Shared.Rent(_count);
        Array.Clear(_observed, 0, _count);
    }

    public void Dispose()
    {
        _childMerged.Dispose();
        _memberMerged.Dispose();
        if (_payloads is not null)
        {
            ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(_payloads, clearArray: true);
        }

        if (_observed is not null)
        {
            ArrayPool<byte>.Shared.Return(_observed);
        }

        _payloads = null;
        _observed = null;
    }
}

internal static class ProtobufValidationValueDecoder
{
    private static readonly ConditionalWeakTable<EnumDescriptor, EnumClosure> s_editionEnumClosures = new();

    internal static ValidationCelValue MergeMessage(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field,
        ValidationCelValue previous,
        ValidationCelValue current,
        int runtimeIndex,
        ref ProtobufMergedMessageBuffers mergedMessages)
    {
        if (IsWrapper(descriptor.MessageType.FullName))
        {
            return HasWrapperValue(descriptor.MessageType, field.Payload) ? current : previous;
        }

        ReadOnlyMemory<byte> mergedPayload = mergedMessages.Merge(
            runtimeIndex,
            previous.Utf8Literal,
            current.Utf8Literal);
        return DecodeMergedMessage(descriptor.MessageType, current, mergedPayload);
    }

    internal static ValidationCelValue MergeMessage(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field,
        ValidationCelValue previous,
        ValidationCelValue current,
        int runtimeIndex,
        ref ProtobufNestedMemberPayloads mergedMessages)
    {
        if (IsWrapper(descriptor.MessageType.FullName))
        {
            return HasWrapperValue(descriptor.MessageType, field.Payload) ? current : previous;
        }

        ReadOnlyMemory<byte> mergedPayload = mergedMessages.Merge(
            runtimeIndex,
            previous.Utf8Literal,
            current.Utf8Literal);
        return DecodeMergedMessage(descriptor.MessageType, current, mergedPayload);
    }

    private static ValidationCelValue DecodeMergedMessage(
        MessageDescriptor descriptor,
        ValidationCelValue current,
        ReadOnlyMemory<byte> mergedPayload)
    {
        return descriptor.FullName is
            "google.protobuf.Timestamp" or "google.protobuf.Duration"
        ? DecodeMessage(descriptor, mergedPayload)
        : current with
        {
            Utf8Literal = mergedPayload
        };
    }

    internal static ValidationCelValue Decode(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field)
    {
        if (descriptor.FieldType is FieldType.Message or FieldType.Group)
        {
            return DecodeMessage(descriptor.MessageType, field.Payload);
        }

        return descriptor.FieldType switch
        {
            FieldType.Double => ValidationCelValue.FromFloating(
                BitConverter.Int64BitsToDouble(unchecked((long)field.Fixed64))),
            FieldType.Float => ValidationCelValue.FromFloating(
                BitConverter.Int32BitsToSingle(unchecked((int)field.Fixed32))),
            FieldType.Int64 => ValidationCelValue.FromNumber(unchecked((long)field.Varint)),
            FieldType.UInt64 => ValidationCelValue.FromNumber(field.Varint),
            FieldType.Int32 => ValidationCelValue.FromNumber(unchecked((int)field.Varint)),
            FieldType.Fixed64 => ValidationCelValue.FromNumber(field.Fixed64),
            FieldType.Fixed32 => ValidationCelValue.FromNumber(field.Fixed32),
            FieldType.Bool => ValidationCelValue.FromBoolean(field.Varint != 0),
            FieldType.String => ValidationCelValue.FromUtf8String(field.Payload),
            FieldType.Bytes => ValidationCelValue.FromBytes(field.Payload),
            FieldType.UInt32 => ValidationCelValue.FromNumber(unchecked((uint)field.Varint)),
            FieldType.SFixed32 => ValidationCelValue.FromNumber(unchecked((int)field.Fixed32)),
            FieldType.SFixed64 => ValidationCelValue.FromNumber(unchecked((long)field.Fixed64)),
            FieldType.SInt32 => ValidationCelValue.FromNumber(DecodeZigZag32(field.Varint)),
            FieldType.SInt64 => ValidationCelValue.FromNumber(DecodeZigZag64(field.Varint)),
            FieldType.Enum => ValidationCelValue.FromNumber(unchecked((int)field.Varint)),
            _ => ValidationCelValue.Missing
        };
    }

    internal static ValidationCelValue Default(FieldDescriptor descriptor)
    {
        return descriptor.FieldType switch
        {
            FieldType.Double or FieldType.Float => ValidationCelValue.FromFloating(0),
            FieldType.Int64 or FieldType.UInt64 or FieldType.Int32 or FieldType.Fixed64 or
                FieldType.Fixed32 or FieldType.UInt32 or FieldType.SFixed32 or FieldType.SFixed64 or
                FieldType.SInt32 or FieldType.SInt64 or FieldType.Enum => ValidationCelValue.FromNumber(0),
            FieldType.Bool => ValidationCelValue.False,
            FieldType.String => ValidationCelValue.FromUtf8String(default),
            FieldType.Bytes => ValidationCelValue.FromBytes(default),
            _ => ValidationCelValue.Missing
        };
    }

    internal static bool IsImplicitDefault(
        FieldDescriptor descriptor,
        ValidationCelValue value)
    {
        if (descriptor.HasPresence)
        {
            return false;
        }

        return descriptor.FieldType switch
        {
            FieldType.Double or FieldType.Float => value.Floating.Equals(0d),
            FieldType.Int64 or FieldType.UInt64 or FieldType.Int32 or FieldType.Fixed64 or
                FieldType.Fixed32 or FieldType.UInt32 or FieldType.SFixed32 or FieldType.SFixed64 or
                FieldType.SInt32 or FieldType.SInt64 or FieldType.Enum => value.Number == 0,
            FieldType.Bool => !value.Boolean,
            FieldType.String or FieldType.Bytes => value.Utf8Literal.IsEmpty,
            _ => false
        };
    }

    internal static ValidationCelValue DeclaredDefault(FieldDescriptor descriptor)
    {
        if (descriptor.IsRepeated)
        {
            return Default(descriptor);
        }

        if (descriptor.FieldType is FieldType.Message or FieldType.Group)
        {
            return IsWrapper(descriptor.MessageType.FullName)
                ? ValidationCelValue.Null
                : DecodeMessage(descriptor.MessageType, default);
        }

        FieldDescriptorProto proto = descriptor.ToProto();
        if (!proto.HasDefaultValue)
        {
            return Default(descriptor);
        }

        string value = proto.DefaultValue;
        return descriptor.FieldType switch
        {
            FieldType.Double or FieldType.Float => ValidationCelValue.FromFloating(ParseFloating(value)),
            FieldType.Int64 or FieldType.Int32 or FieldType.SFixed32 or FieldType.SFixed64 or
                FieldType.SInt32 or FieldType.SInt64 => ValidationCelValue.FromNumber(ParseSignedInteger(value)),
            FieldType.UInt64 or FieldType.Fixed64 or FieldType.Fixed32 or FieldType.UInt32 =>
                ValidationCelValue.FromNumber(ParseUnsignedInteger(value)),
            FieldType.Enum => ValidationCelValue.FromNumber(
                (descriptor.EnumType.FindValueByName(value) ?? throw new SchemaRegistryRuleException(
                    $"Unknown Protobuf enum default '{value}' for '{descriptor.FullName}'.")).Number),
            FieldType.Bool => ValidationCelValue.FromBoolean(bool.Parse(value)),
            FieldType.String => ValidationCelValue.FromString(value),
            FieldType.Bytes => ValidationCelValue.FromBytes(ParseBytesDefault(value)),
            _ => ValidationCelValue.Missing
        };
    }

    internal static int CountPacked(FieldDescriptor descriptor, ReadOnlyMemory<byte> payload)
    {
        return CountPacked(
            descriptor,
            payload,
            descriptor.FieldType == FieldType.Enum && IsClosedEnum(descriptor));
    }

    internal static int CountPacked(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> payload,
        bool isClosedEnum)
    {
        FieldType fieldType = descriptor.FieldType;
        ProtobufWireType wireType = fieldType switch
        {
            FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => ProtobufWireType.Fixed64,
            FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => ProtobufWireType.Fixed32,
            _ => ProtobufWireType.Varint
        };
        if (wireType == ProtobufWireType.Fixed64)
        {
            return payload.Length / sizeof(ulong);
        }

        if (wireType == ProtobufWireType.Fixed32)
        {
            return payload.Length / sizeof(uint);
        }

        int count = 0;
        ReadOnlySpan<byte> span = payload.Span;
        int offset = 0;
        if (isClosedEnum)
        {
            while (offset < span.Length)
            {
                ulong value = ProtobufValidationWireReader.ReadVarint(span, ref offset);
                if (descriptor.EnumType.FindValueByNumber(unchecked((int)value)) is not null)
                {
                    count++;
                }
            }

            return count;
        }

        while (offset < span.Length)
        {
            _ = ProtobufValidationWireReader.ReadVarint(span, ref offset);
            count++;
        }

        return count;
    }

    internal static bool IsPackable(FieldDescriptor descriptor)
    {
        return descriptor.FieldType is
        FieldType.Double or FieldType.Float or FieldType.Int64 or FieldType.UInt64 or
        FieldType.Int32 or FieldType.Fixed64 or FieldType.Fixed32 or FieldType.Bool or
        FieldType.UInt32 or FieldType.Enum or FieldType.SFixed32 or FieldType.SFixed64 or
        FieldType.SInt32 or FieldType.SInt64;
    }

    internal static bool MatchesWireType(
        FieldDescriptor descriptor,
        ProtobufWireType wireType)
    {
        if (descriptor.IsRepeated && IsPackable(descriptor) &&
            wireType == ProtobufWireType.LengthDelimited)
        {
            return true;
        }

        return wireType == descriptor.FieldType switch
        {
            FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => ProtobufWireType.Fixed64,
            FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => ProtobufWireType.Fixed32,
            FieldType.String or FieldType.Bytes or FieldType.Message => ProtobufWireType.LengthDelimited,
            FieldType.Group => ProtobufWireType.StartGroup,
            _ => ProtobufWireType.Varint
        };
    }

    internal static bool MatchesField(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field)
    {
        return MatchesField(
            descriptor,
            field,
            descriptor.FieldType == FieldType.Enum && IsClosedEnum(descriptor));
    }

    internal static bool MatchesField(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field,
        bool isClosedEnum)
    {
        return MatchesWireType(descriptor, field.WireType) &&
        !(isClosedEnum && field.WireType == ProtobufWireType.Varint &&
          descriptor.EnumType.FindValueByNumber(unchecked((int)field.Varint)) is null);
    }

    internal static bool IsUnknownClosedEnumValue(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field)
    {
        return IsUnknownClosedEnumValue(
            descriptor,
            field,
            descriptor.FieldType == FieldType.Enum && IsClosedEnum(descriptor));
    }

    internal static bool IsUnknownClosedEnumValue(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field,
        bool isClosedEnum)
    {
        return isClosedEnum &&
        field.WireType == ProtobufWireType.Varint &&
        descriptor.EnumType.FindValueByNumber(unchecked((int)field.Varint)) is null;
    }

    internal static ulong NormalizeEnumVarint(ulong value)
    {
        return unchecked((ulong)(long)(int)value);
    }

    internal static bool IsClosedEnum(FieldDescriptor descriptor)
    {
#pragma warning disable CS0618 // Google.Protobuf exposes no public inherited enum-feature API.
        Syntax syntax = descriptor.EnumType.File.Syntax;
        if (syntax != Syntax.Editions)
        {
            return syntax == Syntax.Proto2;
        }
#pragma warning restore CS0618

        return s_editionEnumClosures.GetValue(
            descriptor.EnumType,
            static enumDescriptor => new EnumClosure(ResolveEditionEnumClosure(enumDescriptor))).IsClosed;
    }

    private static bool ResolveEditionEnumClosure(EnumDescriptor descriptor)
    {
        FeatureSet? features = descriptor.ToProto().Options?.Features;
        if (features is { HasEnumType: true })
        {
            return features.EnumType == FeatureSet.Types.EnumType.Closed;
        }

        features = descriptor.File.ToProto().Options?.Features;
        return features is
        {
            HasEnumType: true,
            EnumType: FeatureSet.Types.EnumType.Closed
        };
    }

    private sealed class EnumClosure(bool isClosed)
    {
        internal bool IsClosed
        {
            get;
        } = isClosed;
    }

    private static ValidationCelValue DecodeMessage(
        MessageDescriptor descriptor,
        ReadOnlyMemory<byte> payload)
    {
        if (descriptor.FullName is "google.protobuf.Timestamp" or "google.protobuf.Duration")
        {
            return ValidationCelValue.FromNumber(ReadSecondsAndNanos(payload)) with
            {
                Utf8Literal = payload
            };
        }

        if (IsWrapper(descriptor.FullName) && descriptor.FindFieldByNumber(1) is { } valueField)
        {
            var reader = new ProtobufValidationWireReader(payload);
            ValidationCelValue value = Default(valueField);
            while (reader.TryRead(out ProtobufValidationWireField field))
            {
                if (field.Number == 1 && MatchesWireType(valueField, field.WireType))
                {
                    value = Decode(valueField, field);
                }
            }

            return value;
        }

        return new ValidationCelValue(
            ValidationCelValueKind.Object,
            default,
            false,
            0,
            null,
            payload);
    }

    private static bool HasWrapperValue(
        MessageDescriptor descriptor,
        ReadOnlyMemory<byte> payload)
    {
        FieldDescriptor valueField = descriptor.FindFieldByNumber(1)!;
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field.Number == 1 && MatchesWireType(valueField, field.WireType))
            {
                return true;
            }
        }

        return false;
    }

    private static double ParseFloating(string value)
    {
        return value switch
        {
            "inf" => double.PositiveInfinity,
            "-inf" => double.NegativeInfinity,
            "nan" => double.NaN,
            _ => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture)
        };
    }

    private static decimal ParseSignedInteger(string value)
    {
        bool negative = value.Length != 0 && value[0] == '-';
        ulong magnitude = ParseUnsignedIntegerMagnitude(
            value.AsSpan(negative || value.Length != 0 && value[0] == '+' ? 1 : 0));
        return negative ? -(decimal)magnitude : magnitude;
    }

    private static decimal ParseUnsignedInteger(string value)
    {
        return ParseUnsignedIntegerMagnitude(value.AsSpan(value.Length != 0 && value[0] == '+' ? 1 : 0));
    }

    private static ulong ParseUnsignedIntegerMagnitude(ReadOnlySpan<char> value)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        if (value.Length > 1 && value[0] == '0')
        {
            ulong result = 0;
            for (int index = 1; index < value.Length; index++)
            {
                if (value[index] is not (>= '0' and <= '7'))
                {
                    throw new SchemaRegistryRuleException($"Invalid octal Protobuf default '{value.ToString()}'.");
                }

                result = checked(result * 8 + (uint)(value[index] - '0'));
            }

            return result;
        }

        return ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static byte[] ParseBytesDefault(string value)
    {
        var bytes = new List<byte>(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (current != '\\')
            {
                bytes.Add(checked((byte)current));
                continue;
            }

            if (++index == value.Length)
            {
                throw new SchemaRegistryRuleException("Protobuf bytes default ends with an escape prefix.");
            }

            current = value[index];
            if (current is >= '0' and <= '7')
            {
                int octal = current - '0';
                for (int digit = 1; digit < 3 && index + 1 < value.Length &&
                     value[index + 1] is >= '0' and <= '7'; digit++)
                {
                    octal = octal * 8 + value[++index] - '0';
                }

                bytes.Add(checked((byte)octal));
                continue;
            }

            if (current is 'x' or 'X')
            {
                if (++index == value.Length || !TryParseHex(value[index], out int parsed))
                {
                    throw new SchemaRegistryRuleException("Protobuf bytes default has an invalid hexadecimal escape.");
                }

                if (index + 1 < value.Length && TryParseHex(value[index + 1], out int low))
                {
                    parsed = parsed * 16 + low;
                    index++;
                }

                bytes.Add(checked((byte)parsed));
                continue;
            }

            bytes.Add(current switch
            {
                'a' => (byte)'\a',
                'b' => (byte)'\b',
                'f' => (byte)'\f',
                'n' => (byte)'\n',
                'r' => (byte)'\r',
                't' => (byte)'\t',
                'v' => (byte)'\v',
                '\\' => (byte)'\\',
                '\'' => (byte)'\'',
                '"' => (byte)'"',
                _ => throw new SchemaRegistryRuleException(
                    $"Invalid Protobuf bytes default escape '\\{current}'.")
            });
        }

        return [.. bytes];
    }

    private static bool TryParseHex(char value, out int result)
    {
        result = value switch
        {
            >= '0' and <= '9' => value - '0',
            >= 'a' and <= 'f' => value - 'a' + 10,
            >= 'A' and <= 'F' => value - 'A' + 10,
            _ => -1
        };
        return result >= 0;
    }

    private static decimal ReadSecondsAndNanos(ReadOnlyMemory<byte> payload)
    {
        long seconds = 0;
        int nanos = 0;
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field is { Number: 1, WireType: ProtobufWireType.Varint })
            {
                seconds = unchecked((long)field.Varint);
            }
            else if (field is { Number: 2, WireType: ProtobufWireType.Varint })
            {
                nanos = unchecked((int)field.Varint);
            }
        }

        return seconds * 1_000m + nanos / 1_000_000m;
    }

    private static bool IsWrapper(string fullName)
    {
        return fullName is
        "google.protobuf.DoubleValue" or
        "google.protobuf.FloatValue" or
        "google.protobuf.Int64Value" or
        "google.protobuf.UInt64Value" or
        "google.protobuf.Int32Value" or
        "google.protobuf.UInt32Value" or
        "google.protobuf.BoolValue" or
        "google.protobuf.StringValue" or
        "google.protobuf.BytesValue";
    }

    private static int DecodeZigZag32(ulong value)
    {
        uint truncated = unchecked((uint)value);
        return unchecked((int)(truncated >> 1) ^ -(int)(truncated & 1));
    }

    private static long DecodeZigZag64(ulong value)
    {
        return unchecked((long)((value >> 1) ^ (ulong)-(long)(value & 1)));
    }
}

internal static class ProtobufSemanticEquality
{
    internal static bool AreEqual(
        MessageDescriptor descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right)
    {
        return AreEqual(descriptor, left, right, ProtobufInlineRuleValidator.MaximumValidationDepth);
    }

    internal static bool AreRepeatedFieldValuesEqual(
        FieldDescriptor leftDescriptor,
        ReadOnlyMemory<byte> left,
        FieldDescriptor rightDescriptor,
        ReadOnlyMemory<byte> right)
    {
        if (!AreRepeatedDescriptorsCompatible(leftDescriptor, rightDescriptor))
        {
            return false;
        }

        if (leftDescriptor.IsMap)
        {
            return AreMapValuesEqual(
                leftDescriptor,
                left,
                rightDescriptor,
                right,
                ProtobufInlineRuleValidator.MaximumValidationDepth);
        }

        if (leftDescriptor.FieldType == FieldType.Enum &&
            ProtobufValidationValueDecoder.IsClosedEnum(leftDescriptor))
        {
            return AreClosedEnumRepeatedValuesEqual(
                leftDescriptor,
                left,
                rightDescriptor,
                right);
        }

        return AreRepeatedValuesEqual(
            leftDescriptor,
            left,
            rightDescriptor,
            right,
            ProtobufInlineRuleValidator.MaximumValidationDepth);
    }

    private static bool AreRepeatedDescriptorsCompatible(
        FieldDescriptor left,
        FieldDescriptor right)
    {
        if (!left.IsRepeated || !right.IsRepeated || left.IsMap != right.IsMap)
        {
            return false;
        }

        if (!left.IsMap)
        {
            return AreValueDescriptorsCompatible(left, right);
        }

        return AreValueDescriptorsCompatible(
                left.MessageType.FindFieldByNumber(1),
                right.MessageType.FindFieldByNumber(1)) &&
            AreValueDescriptorsCompatible(
                left.MessageType.FindFieldByNumber(2),
                right.MessageType.FindFieldByNumber(2));
    }

    private static bool AreValueDescriptorsCompatible(
        FieldDescriptor left,
        FieldDescriptor right)
    {
        if (left.FieldType != right.FieldType)
        {
            return false;
        }

        return left.FieldType switch
        {
            FieldType.Message or FieldType.Group =>
                ReferenceEquals(left.MessageType, right.MessageType),
            FieldType.Enum => ReferenceEquals(left.EnumType, right.EnumType),
            _ => true
        };
    }

    internal static bool AreUnknownFieldsEqual(
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        return AreUnknownFieldsEqual(
            descriptor: null,
            left,
            right,
            remainingDepth);
    }

    private static bool AreUnknownFieldsEqual(
        MessageDescriptor? descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        if (left.Span.SequenceEqual(right.Span))
        {
            return true;
        }

        if (remainingDepth <= 0)
        {
            throw new SchemaRegistryRuleException(
                $"Could not evaluate Protobuf validation rules: message recursion exceeds {ProtobufInlineRuleValidator.MaximumValidationDepth} levels.");
        }

        var leftState = new ProtobufUnknownFieldSetState();
        try
        {
            leftState.Add(descriptor, left);
            var rightState = new ProtobufUnknownFieldSetState();
            try
            {
                rightState.Add(descriptor, right);
                return leftState.AreEqual(ref rightState, remainingDepth);
            }
            finally
            {
                rightState.Dispose();
            }
        }
        finally
        {
            leftState.Dispose();
        }
    }

    private static bool AreEqual(
        MessageDescriptor descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        if (left.Span.SequenceEqual(right.Span))
        {
            return true;
        }

        if (remainingDepth == 0)
        {
            throw new SchemaRegistryRuleException(
                $"Could not evaluate Protobuf validation rules: message recursion exceeds {ProtobufInlineRuleValidator.MaximumValidationDepth} levels.");
        }

        var leftState = new ProtobufSemanticMessageState(descriptor, left);
        try
        {
            var rightState = new ProtobufSemanticMessageState(descriptor, right);
            try
            {
                if ((leftState.HasUnknownFields || rightState.HasUnknownFields) &&
                    !AreUnknownFieldsEqual(descriptor, left, right, remainingDepth))
                {
                    return false;
                }

                if (IsProto2(descriptor))
                {
                    return AreProto2FieldsEqual(
                        descriptor,
                        ref leftState,
                        ref rightState,
                        left,
                        right,
                        remainingDepth);
                }

                IList<FieldDescriptor> fields = descriptor.Fields.InFieldNumberOrder();
                for (int index = 0; index < fields.Count; index++)
                {
                    FieldDescriptor field = fields[index];
                    if (field.IsRepeated)
                    {
                        bool areEqual = field.IsMap
                            ? AreMapValuesEqual(field, left, right, remainingDepth)
                            : field.FieldType == FieldType.Enum &&
                              ProtobufValidationValueDecoder.IsClosedEnum(field)
                                ? AreClosedEnumRepeatedValuesEqual(field, left, right)
                                : AreRepeatedValuesEqual(field, left, right, remainingDepth);
                        if (!areEqual)
                        {
                            return false;
                        }

                        continue;
                    }

                    ref readonly ProtobufSemanticFieldState leftField = ref leftState[field.Index];
                    ref readonly ProtobufSemanticFieldState rightField = ref rightState[field.Index];
                    if (!AreSingularValuesEqual(field, leftField, rightField, remainingDepth))
                    {
                        return false;
                    }
                }

                return true;
            }
            finally
            {
                rightState.Dispose();
            }
        }
        finally
        {
            leftState.Dispose();
        }
    }

    private static bool AreProto2FieldsEqual(
        MessageDescriptor descriptor,
        ref ProtobufSemanticMessageState leftState,
        ref ProtobufSemanticMessageState rightState,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        IList<FieldDescriptor> fields = descriptor.Fields.InFieldNumberOrder();
        for (int index = 0; index < fields.Count; index++)
        {
            FieldDescriptor field = fields[index];
            if (field.IsRepeated)
            {
                bool areEqual = field.IsMap
                    ? AreMapValuesEqual(field, left, right, remainingDepth)
                    : field.FieldType == FieldType.Enum
                        ? AreClosedEnumRepeatedValuesEqual(field, left, right)
                        : AreRepeatedValuesEqual(field, left, right, remainingDepth);
                if (!areEqual)
                {
                    return false;
                }

                continue;
            }

            ref readonly ProtobufSemanticFieldState leftField = ref leftState[field.Index];
            ref readonly ProtobufSemanticFieldState rightField = ref rightState[field.Index];
            if (!AreSingularValuesEqual(field, leftField, rightField, remainingDepth))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsProto2(MessageDescriptor descriptor)
    {
#pragma warning disable CS0618 // Google.Protobuf exposes no public inherited enum-feature API.
        return descriptor.File.Syntax == Syntax.Proto2;
#pragma warning restore CS0618
    }

    private static bool AreSingularValuesEqual(
        FieldDescriptor descriptor,
        in ProtobufSemanticFieldState left,
        in ProtobufSemanticFieldState right,
        int remainingDepth)
    {
        return AreSingularValuesEqual(
            descriptor,
            left,
            descriptor,
            right,
            remainingDepth);
    }

    private static bool AreSingularValuesEqual(
        FieldDescriptor leftDescriptor,
        in ProtobufSemanticFieldState left,
        FieldDescriptor rightDescriptor,
        in ProtobufSemanticFieldState right,
        int remainingDepth)
    {
        if (left.IsSet != right.IsSet)
        {
            if (leftDescriptor.HasPresence || rightDescriptor.HasPresence)
            {
                return false;
            }

            ProtobufValidationWireField present = left.IsSet ? left.Field : right.Field;
            FieldDescriptor presentDescriptor = left.IsSet ? leftDescriptor : rightDescriptor;
            return IsScalarDefaultValue(presentDescriptor, present);
        }

        if (!left.IsSet)
        {
            return true;
        }

        if (leftDescriptor.FieldType is FieldType.Message or FieldType.Group)
        {
            return AreEqual(
                leftDescriptor.MessageType,
                left.Field.Payload,
                right.Field.Payload,
                remainingDepth - 1);
        }

        return AreScalarFieldsEqual(
            leftDescriptor,
            left.Field,
            rightDescriptor,
            right.Field);
    }

    private static bool AreRepeatedValuesEqual(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        return AreRepeatedValuesEqual(
            descriptor,
            left,
            descriptor,
            right,
            remainingDepth);
    }

    private static bool AreRepeatedValuesEqual(
        FieldDescriptor leftDescriptor,
        ReadOnlyMemory<byte> left,
        FieldDescriptor rightDescriptor,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        var leftReader = new ProtobufRepeatedValueReader(left, leftDescriptor);
        var rightReader = new ProtobufRepeatedValueReader(right, rightDescriptor);
        while (true)
        {
            bool hasLeft = leftReader.TryRead(out ProtobufValidationWireField leftField);
            bool hasRight = rightReader.TryRead(out ProtobufValidationWireField rightField);
            if (!hasLeft || !hasRight)
            {
                return hasLeft == hasRight;
            }

            if (leftDescriptor.FieldType is FieldType.Message or FieldType.Group)
            {
                if (!AreEqual(
                        leftDescriptor.MessageType,
                        leftField.Payload,
                        rightField.Payload,
                        remainingDepth - 1))
                {
                    return false;
                }
            }
            else if (!AreScalarFieldsEqual(
                         leftDescriptor,
                         leftField,
                         rightDescriptor,
                         rightField))
            {
                return false;
            }
        }
    }

    private static bool AreClosedEnumRepeatedValuesEqual(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right)
    {
        return AreClosedEnumRepeatedValuesEqual(
            descriptor,
            left,
            descriptor,
            right);
    }

    private static bool AreClosedEnumRepeatedValuesEqual(
        FieldDescriptor leftDescriptor,
        ReadOnlyMemory<byte> left,
        FieldDescriptor rightDescriptor,
        ReadOnlyMemory<byte> right)
    {
        var leftReader = new ProtobufClosedEnumRepeatedValueReader(left, leftDescriptor);
        var rightReader = new ProtobufClosedEnumRepeatedValueReader(right, rightDescriptor);
        while (true)
        {
            bool hasLeft = leftReader.TryRead(out ProtobufValidationWireField leftField);
            bool hasRight = rightReader.TryRead(out ProtobufValidationWireField rightField);
            if (!hasLeft || !hasRight)
            {
                return hasLeft == hasRight;
            }

            if (unchecked((int)leftField.Varint) != unchecked((int)rightField.Varint))
            {
                return false;
            }
        }
    }

    private static bool AreMapValuesEqual(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> left,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        return AreMapValuesEqual(
            descriptor,
            left,
            descriptor,
            right,
            remainingDepth);
    }

    private static bool AreMapValuesEqual(
        FieldDescriptor leftDescriptor,
        ReadOnlyMemory<byte> left,
        FieldDescriptor rightDescriptor,
        ReadOnlyMemory<byte> right,
        int remainingDepth)
    {
        var leftMap = new ProtobufSemanticMapState(leftDescriptor, left);
        try
        {
            var rightMap = new ProtobufSemanticMapState(rightDescriptor, right);
            try
            {
                if (leftMap.Count != rightMap.Count)
                {
                    return false;
                }

                FieldDescriptor leftValueDescriptor = leftDescriptor.MessageType.FindFieldByNumber(2);
                FieldDescriptor rightValueDescriptor = rightDescriptor.MessageType.FindFieldByNumber(2);
                for (int index = 0; index < leftMap.Count; index++)
                {
                    ProtobufSemanticMapEntry entry = leftMap[index];
                    if (!rightMap.TryGet(entry.Key, out ProtobufSemanticFieldState rightValue) ||
                        !AreSingularValuesEqual(
                            leftValueDescriptor,
                            entry.Value,
                            rightValueDescriptor,
                            rightValue,
                            remainingDepth))
                    {
                        return false;
                    }
                }

                return true;
            }
            finally
            {
                rightMap.Dispose();
            }
        }
        finally
        {
            leftMap.Dispose();
        }
    }

    private static bool IsScalarDefaultValue(
        FieldDescriptor descriptor,
        ProtobufValidationWireField field)
    {
        return descriptor.FieldType switch
        {
            FieldType.Double => field.Fixed64 == 0,
            FieldType.Float => field.Fixed32 == 0,
            _ => AreScalarValuesEqual(
                ProtobufValidationValueDecoder.Decode(descriptor, field),
                ProtobufValidationValueDecoder.Default(descriptor))
        };
    }

    private static bool AreScalarFieldsEqual(
        FieldDescriptor descriptor,
        ProtobufValidationWireField left,
        ProtobufValidationWireField right)
    {
        return AreScalarFieldsEqual(
            descriptor,
            left,
            descriptor,
            right);
    }

    private static bool AreScalarFieldsEqual(
        FieldDescriptor leftDescriptor,
        ProtobufValidationWireField left,
        FieldDescriptor rightDescriptor,
        ProtobufValidationWireField right)
    {
        return leftDescriptor.FieldType switch
        {
            FieldType.Double => left.Fixed64 == right.Fixed64,
            FieldType.Float => left.Fixed32 == right.Fixed32,
            _ => AreScalarValuesEqual(
                ProtobufValidationValueDecoder.Decode(leftDescriptor, left),
                ProtobufValidationValueDecoder.Decode(rightDescriptor, right))
        };
    }

    private static bool AreScalarValuesEqual(ValidationCelValue left, ValidationCelValue right)
    {
        if (left.Kind != right.Kind)
        {
            return false;
        }

        return left.Kind switch
        {
            ValidationCelValueKind.Boolean => left.Boolean == right.Boolean,
            ValidationCelValueKind.Number when left.IsFloating || right.IsFloating =>
                left.IsFloating && right.IsFloating && left.Floating.Equals(right.Floating),
            ValidationCelValueKind.Number => left.Number == right.Number,
            ValidationCelValueKind.String or ValidationCelValueKind.Bytes =>
                left.Utf8Literal.Span.SequenceEqual(right.Utf8Literal.Span),
            _ => false
        };
    }
}

internal ref struct ProtobufSemanticMessageState
{
    private ProtobufSemanticFieldState[]? _fields;
    private readonly int _fieldCount;
    private readonly int _bufferDepth;
    private ProtobufMergedMessageBuffers _mergedMessages;

    internal ProtobufSemanticMessageState(
        MessageDescriptor descriptor,
        ReadOnlyMemory<byte> payload)
    {
        int fieldCount = descriptor.Fields.InDeclarationOrder().Count;
        _fields = ProtobufSemanticFieldBuffers.Rent(fieldCount, out _bufferDepth);
        _fieldCount = fieldCount;
        _mergedMessages = new ProtobufMergedMessageBuffers(fieldCount);
        HasUnknownFields = false;

        try
        {
            Span<int> initialOneofs = stackalloc int[8];
            var oneofs = new ProtobufOneofSelections(descriptor.Oneofs.Count, initialOneofs);
            try
            {
                var reader = new ProtobufValidationWireReader(payload);
                while (reader.TryRead(out ProtobufValidationWireField wireField))
                {
                    FieldDescriptor field = descriptor.FindFieldByNumber(wireField.Number);
                    if (field is null)
                    {
                        HasUnknownFields = true;
                        continue;
                    }

                    if (!ProtobufValidationValueDecoder.MatchesField(field, wireField))
                    {
                        HasUnknownFields = true;
                        continue;
                    }

                    if (field.IsRepeated &&
                        wireField.WireType == ProtobufWireType.LengthDelimited &&
                        field.FieldType == FieldType.Enum &&
                        ProtobufValidationValueDecoder.IsClosedEnum(field) &&
                        ContainsUnknownPackedEnumValue(field, wireField.Payload))
                    {
                        HasUnknownFields = true;
                    }

                    if (field.IsRepeated)
                    {
                        continue;
                    }

                    int previous = oneofs.Select(field.ContainingOneof?.Index ?? -1, field.Index);
                    if (previous >= 0 && previous != field.Index)
                    {
                        _fields[previous] = default;
                        _mergedMessages.Clear(previous);
                    }

                    ref ProtobufSemanticFieldState state = ref _fields[field.Index];
                    if (state.IsSet && field.FieldType is FieldType.Message or FieldType.Group)
                    {
                        wireField = wireField with
                        {
                            Payload = _mergedMessages.Merge(
                                field.Index,
                                state.Field.Payload,
                                wireField.Payload)
                        };
                    }

                    state = new ProtobufSemanticFieldState(wireField, true);
                }
            }
            finally
            {
                oneofs.Dispose();
            }
        }
        catch
        {
            _mergedMessages.Dispose();
            ProtobufSemanticFieldBuffers.Return(_fields, _fieldCount, _bufferDepth);
            _fields = null;
            throw;
        }
    }

    internal bool HasUnknownFields
    {
        get;
    }

    internal ref readonly ProtobufSemanticFieldState this[int index]
    {
        get
        {
            return ref _fields![index];
        }
    }

    private static bool ContainsUnknownPackedEnumValue(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> payload)
    {
        ReadOnlySpan<byte> span = payload.Span;
        int offset = 0;
        while (offset < span.Length)
        {
            ulong value = ProtobufValidationWireReader.ReadVarint(span, ref offset);
            if (descriptor.EnumType.FindValueByNumber(unchecked((int)value)) is null)
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        _mergedMessages.Dispose();
        if (_fields is not null)
        {
            ProtobufSemanticFieldBuffers.Return(_fields, _fieldCount, _bufferDepth);
        }

        _fields = null;
    }
}

internal static class ProtobufSemanticFieldBuffers
{
    [ThreadStatic]
    private static ProtobufSemanticFieldState[][]? s_threadBuffers;

    [ThreadStatic]
    private static int s_threadDepth;

    internal static ProtobufSemanticFieldState[] Rent(int count, out int depth)
    {
        depth = s_threadDepth++;
        ProtobufSemanticFieldState[][]? buffers = s_threadBuffers;
        if (buffers is null)
        {
            s_threadBuffers = buffers = new ProtobufSemanticFieldState[4][];
        }
        else if (depth >= buffers.Length)
        {
            Array.Resize(ref buffers, buffers.Length * 2);
            s_threadBuffers = buffers;
        }

        ProtobufSemanticFieldState[] fields = buffers[depth];
        if (fields is null || fields.Length < count)
        {
            buffers[depth] = fields = new ProtobufSemanticFieldState[Math.Max(count, 8)];
        }
        else
        {
            Array.Clear(fields, 0, count);
        }

        return fields;
    }

    internal static void Return(ProtobufSemanticFieldState[] fields, int count, int depth)
    {
        Array.Clear(fields, 0, count);
        if (depth != --s_threadDepth)
        {
            throw new InvalidOperationException("Protobuf semantic equality buffers were returned out of order.");
        }
    }
}

internal ref struct ProtobufUnknownFieldSetState
{
    private const int InitialEntryCapacity = 8;
    private const int InitialBucketCapacity = InitialEntryCapacity * 2;
    private const int InitialValueCapacity = 8;

    private struct Entry
    {
        internal int Number;
        internal ProtobufWireType WireType;
        internal int FirstValue;
        internal int LastValue;
        internal int Count;
    }

    private struct Value
    {
        internal ProtobufValidationWireField Field;
        internal int Next;
    }

    [InlineArray(InitialEntryCapacity)]
    private struct InitialEntries
    {
        private Entry _element0;
    }

    [InlineArray(InitialBucketCapacity)]
    private struct InitialBuckets
    {
        private int _element0;
    }

    [InlineArray(InitialValueCapacity)]
    private struct InitialValues
    {
        private Value _element0;
    }

    private InitialEntries _initialEntries;
    private InitialBuckets _initialBuckets;
    private InitialValues _initialValues;
    private Entry[]? _rentedEntries;
    private int[]? _rentedBuckets;
    private Value[]? _rentedValues;
    private int _entryCapacity;
    private int _bucketCapacity;
    private int _valueCapacity;
    private int _entryCount;
    private int _valueCount;

    public ProtobufUnknownFieldSetState()
    {
        _initialEntries = default;
        _initialBuckets = default;
        _initialValues = default;
        _rentedEntries = null;
        _rentedBuckets = null;
        _rentedValues = null;
        _entryCapacity = InitialEntryCapacity;
        _bucketCapacity = InitialBucketCapacity;
        _valueCapacity = InitialValueCapacity;
        _entryCount = 0;
        _valueCount = 0;
        Span<int> buckets = _initialBuckets;
        buckets.Fill(-1);
    }

    internal void Add(MessageDescriptor? descriptor, ReadOnlyMemory<byte> payload)
    {
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            FieldDescriptor? known = descriptor?.FindFieldByNumber(field.Number);
            bool isClosedEnum = known?.FieldType == FieldType.Enum &&
                ProtobufValidationValueDecoder.IsClosedEnum(known);
            if (known is null ||
                !ProtobufValidationValueDecoder.MatchesField(known, field, isClosedEnum))
            {
                if (known is not null &&
                    ProtobufValidationValueDecoder.IsUnknownClosedEnumValue(
                        known,
                        field,
                        isClosedEnum))
                {
                    field = field with
                    {
                        Varint = ProtobufValidationValueDecoder.NormalizeEnumVarint(field.Varint)
                    };
                }

                Add(field);
                continue;
            }

            if (isClosedEnum &&
                known.IsRepeated &&
                field.WireType == ProtobufWireType.LengthDelimited)
            {
                AddUnknownPackedEnumValues(known, field);
            }
        }
    }

    private void AddUnknownPackedEnumValues(
        FieldDescriptor descriptor,
        ProtobufValidationWireField packedField)
    {
        ReadOnlySpan<byte> span = packedField.Payload.Span;
        int offset = 0;
        while (offset < span.Length)
        {
            ulong value = ProtobufValidationWireReader.ReadVarint(span, ref offset);
            if (descriptor.EnumType.FindValueByNumber(unchecked((int)value)) is null)
            {
                Add(new ProtobufValidationWireField(
                    packedField.Number,
                    ProtobufWireType.Varint,
                    default,
                    ProtobufValidationValueDecoder.NormalizeEnumVarint(value),
                    0,
                    0));
            }
        }
    }

    internal void Add(ProtobufValidationWireField field)
    {
        int bucket = FindBucket(field.Number, field.WireType);
        int entryIndex = GetBucket(bucket);
        if (entryIndex >= 0)
        {
            int valueIndex = AppendValue(field);
            Entry entry = GetEntry(entryIndex);
            Value last = GetValue(entry.LastValue);
            last.Next = valueIndex;
            SetValue(entry.LastValue, last);
            entry.LastValue = valueIndex;
            entry.Count++;
            SetEntry(entryIndex, entry);
            return;
        }

        EnsureEntryCapacity(_entryCount + 1);
        bucket = FindBucket(field.Number, field.WireType);
        int firstValue = AppendValue(field);
        SetEntry(_entryCount, new Entry
        {
            Number = field.Number,
            WireType = field.WireType,
            FirstValue = firstValue,
            LastValue = firstValue,
            Count = 1
        });
        SetBucket(bucket, _entryCount++);
    }

    internal bool AreEqual(
        ref ProtobufUnknownFieldSetState other,
        int remainingDepth)
    {
        if (_entryCount != other._entryCount || _valueCount != other._valueCount)
        {
            return false;
        }

        for (int index = 0; index < _entryCount; index++)
        {
            Entry leftEntry = GetEntry(index);
            if (!other.TryGetEntry(leftEntry.Number, leftEntry.WireType, out Entry rightEntry) ||
                leftEntry.Count != rightEntry.Count)
            {
                return false;
            }

            int leftValue = leftEntry.FirstValue;
            int rightValue = rightEntry.FirstValue;
            while (leftValue >= 0 && rightValue >= 0)
            {
                Value left = GetValue(leftValue);
                Value right = other.GetValue(rightValue);
                if (!ValuesEqual(left.Field, right.Field, remainingDepth))
                {
                    return false;
                }

                leftValue = left.Next;
                rightValue = right.Next;
            }

            if (leftValue >= 0 || rightValue >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryGetEntry(
        int number,
        ProtobufWireType wireType,
        out Entry entry)
    {
        int entryIndex = GetBucket(FindBucket(number, wireType));
        if (entryIndex >= 0)
        {
            entry = GetEntry(entryIndex);
            return true;
        }

        entry = default;
        return false;
    }

    private int FindBucket(int number, ProtobufWireType wireType)
    {
        int bucket = (int)(Hash(number, wireType) & (uint)(_bucketCapacity - 1));
        while (GetBucket(bucket) is var entryIndex && entryIndex >= 0)
        {
            Entry entry = GetEntry(entryIndex);
            if (entry.Number == number && entry.WireType == wireType)
            {
                return bucket;
            }

            bucket = (bucket + 1) & (_bucketCapacity - 1);
        }

        return bucket;
    }

    private int AppendValue(ProtobufValidationWireField field)
    {
        EnsureValueCapacity(_valueCount + 1);
        int index = _valueCount++;
        SetValue(index, new Value { Field = field, Next = -1 });
        return index;
    }

    private void EnsureEntryCapacity(int requiredCount)
    {
        if (requiredCount <= _entryCapacity)
        {
            return;
        }

        int entryCapacity = Math.Max(requiredCount, _entryCapacity * 2);
        int bucketCapacity = entryCapacity * 2;
        Entry[] entries = ArrayPool<Entry>.Shared.Rent(entryCapacity);
        for (int index = 0; index < _entryCount; index++)
        {
            entries[index] = GetEntry(index);
        }

        int[] buckets = ArrayPool<int>.Shared.Rent(bucketCapacity);
        buckets.AsSpan(0, bucketCapacity).Fill(-1);
        for (int index = 0; index < _entryCount; index++)
        {
            Entry entry = entries[index];
            int bucket = (int)(Hash(entry.Number, entry.WireType) & (uint)(bucketCapacity - 1));
            while (buckets[bucket] >= 0)
            {
                bucket = (bucket + 1) & (bucketCapacity - 1);
            }

            buckets[bucket] = index;
        }

        if (_rentedEntries is not null)
        {
            ArrayPool<Entry>.Shared.Return(_rentedEntries);
        }

        if (_rentedBuckets is not null)
        {
            ArrayPool<int>.Shared.Return(_rentedBuckets);
        }

        _rentedEntries = entries;
        _rentedBuckets = buckets;
        _entryCapacity = entryCapacity;
        _bucketCapacity = bucketCapacity;
    }

    private void EnsureValueCapacity(int requiredCount)
    {
        if (requiredCount <= _valueCapacity)
        {
            return;
        }

        int valueCapacity = Math.Max(requiredCount, _valueCapacity * 2);
        Value[] values = ArrayPool<Value>.Shared.Rent(valueCapacity);
        for (int index = 0; index < _valueCount; index++)
        {
            values[index] = GetValue(index);
        }

        if (_rentedValues is not null)
        {
            ArrayPool<Value>.Shared.Return(_rentedValues, clearArray: true);
        }

        _rentedValues = values;
        _valueCapacity = valueCapacity;
    }

    private readonly Entry GetEntry(int index)
    {
        return _rentedEntries is null ? _initialEntries[index] : _rentedEntries[index];
    }

    private void SetEntry(int index, Entry entry)
    {
        if (_rentedEntries is null)
        {
            _initialEntries[index] = entry;
        }
        else
        {
            _rentedEntries[index] = entry;
        }
    }

    private readonly int GetBucket(int index)
    {
        return _rentedBuckets is null ? _initialBuckets[index] : _rentedBuckets[index];
    }

    private void SetBucket(int index, int value)
    {
        if (_rentedBuckets is null)
        {
            _initialBuckets[index] = value;
        }
        else
        {
            _rentedBuckets[index] = value;
        }
    }

    private readonly Value GetValue(int index)
    {
        return _rentedValues is null ? _initialValues[index] : _rentedValues[index];
    }

    private void SetValue(int index, Value value)
    {
        if (_rentedValues is null)
        {
            _initialValues[index] = value;
        }
        else
        {
            _rentedValues[index] = value;
        }
    }

    private static bool ValuesEqual(
        ProtobufValidationWireField left,
        ProtobufValidationWireField right,
        int remainingDepth)
    {
        return left.WireType switch
        {
            ProtobufWireType.Varint => left.Varint == right.Varint,
            ProtobufWireType.Fixed64 => left.Fixed64 == right.Fixed64,
            ProtobufWireType.LengthDelimited => left.Payload.Span.SequenceEqual(right.Payload.Span),
            ProtobufWireType.StartGroup => ProtobufSemanticEquality.AreUnknownFieldsEqual(
                left.Payload,
                right.Payload,
                remainingDepth - 1),
            ProtobufWireType.Fixed32 => left.Fixed32 == right.Fixed32,
            _ => false
        };
    }

    private static uint Hash(int number, ProtobufWireType wireType)
    {
        return unchecked((uint)number * 16777619u ^ (uint)wireType);
    }

    public void Dispose()
    {
        if (_rentedEntries is not null)
        {
            ArrayPool<Entry>.Shared.Return(_rentedEntries);
        }

        if (_rentedBuckets is not null)
        {
            ArrayPool<int>.Shared.Return(_rentedBuckets);
        }

        if (_rentedValues is not null)
        {
            ArrayPool<Value>.Shared.Return(_rentedValues, clearArray: true);
        }

        _rentedEntries = null;
        _rentedBuckets = null;
        _rentedValues = null;
    }
}

internal readonly record struct ProtobufSemanticFieldState(
    ProtobufValidationWireField Field,
    bool IsSet);

internal struct ProtobufSemanticMapEntry
{
    internal ValidationCelValue Key;
    internal ProtobufSemanticFieldState Value;
    internal byte[]? RentedValuePayload;
}

internal ref struct ProtobufSemanticMapState
{
    private const int InitialEntryCapacity = 8;
    private const int InitialBucketCapacity = InitialEntryCapacity * 2;

    [InlineArray(InitialEntryCapacity)]
    private struct InitialEntries
    {
        private ProtobufSemanticMapEntry _element0;
    }

    [InlineArray(InitialBucketCapacity)]
    private struct InitialBuckets
    {
        private int _element0;
    }

    private InitialEntries _initialEntries;
    private InitialBuckets _initialBuckets;
    private ProtobufSemanticMapEntry[]? _rentedEntries;
    private int[]? _rentedBuckets;
    private int _entryCapacity;
    private int _bucketCapacity;
    private int _rentedValuePayloadCount;

    internal ProtobufSemanticMapState(
        FieldDescriptor descriptor,
        ReadOnlyMemory<byte> payload)
    {
        _initialEntries = default;
        _initialBuckets = default;
        _rentedEntries = null;
        _rentedBuckets = null;
        _entryCapacity = InitialEntryCapacity;
        _bucketCapacity = InitialBucketCapacity;
        _rentedValuePayloadCount = 0;
        Count = 0;
        Span<int> initialBuckets = _initialBuckets;
        initialBuckets.Fill(-1);

        FieldDescriptor keyDescriptor = descriptor.MessageType.FindFieldByNumber(1);
        FieldDescriptor valueDescriptor = descriptor.MessageType.FindFieldByNumber(2);
        try
        {
            var reader = new ProtobufValidationWireReader(payload);
            while (reader.TryRead(out ProtobufValidationWireField field))
            {
                if (field.Number != descriptor.FieldNumber ||
                    !ProtobufValidationValueDecoder.MatchesWireType(descriptor, field.WireType))
                {
                    continue;
                }

                ValidationCelValue key = ProtobufValidationValueDecoder.Default(keyDescriptor);
                var value = default(ProtobufSemanticFieldState);
                byte[]? rentedValuePayload = null;
                int mergedLength = 0;
                try
                {
                    var entryReader = new ProtobufValidationWireReader(field.Payload);
                    while (entryReader.TryRead(out ProtobufValidationWireField entryField))
                    {
                        if (entryField.Number == keyDescriptor.FieldNumber &&
                            ProtobufValidationValueDecoder.MatchesWireType(keyDescriptor, entryField.WireType))
                        {
                            key = ProtobufValidationValueDecoder.Decode(keyDescriptor, entryField);
                        }
                        else if (entryField.Number == valueDescriptor.FieldNumber &&
                                 ProtobufValidationValueDecoder.MatchesWireType(valueDescriptor, entryField.WireType))
                        {
                            if (value.IsSet &&
                                valueDescriptor.FieldType is FieldType.Message or FieldType.Group)
                            {
                                int requiredLength = checked(value.Field.Payload.Length + entryField.Payload.Length);
                                if (rentedValuePayload is null)
                                {
                                    rentedValuePayload = ArrayPool<byte>.Shared.Rent(requiredLength);
                                    value.Field.Payload.Span.CopyTo(rentedValuePayload);
                                    mergedLength = value.Field.Payload.Length;
                                }
                                else if (rentedValuePayload.Length < requiredLength)
                                {
                                    byte[] replacement = ArrayPool<byte>.Shared.Rent(requiredLength);
                                    rentedValuePayload.AsSpan(0, mergedLength).CopyTo(replacement);
                                    ArrayPool<byte>.Shared.Return(rentedValuePayload);
                                    rentedValuePayload = replacement;
                                }

                                entryField.Payload.Span.CopyTo(rentedValuePayload.AsSpan(mergedLength));
                                mergedLength = requiredLength;
                                entryField = entryField with
                                {
                                    Payload = rentedValuePayload.AsMemory(0, mergedLength)
                                };
                            }

                            value = new ProtobufSemanticFieldState(entryField, true);
                        }
                    }

                    if (!value.IsSet && valueDescriptor.FieldType == FieldType.Message)
                    {
                        value = new ProtobufSemanticFieldState(
                            new ProtobufValidationWireField(
                                valueDescriptor.FieldNumber,
                                ProtobufWireType.LengthDelimited,
                                default,
                                0,
                                0,
                                0),
                            true);
                    }

                    AddOrReplace(key, value, rentedValuePayload);
                    rentedValuePayload = null;
                }
                finally
                {
                    if (rentedValuePayload is not null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedValuePayload);
                    }
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal int Count
    {
        get; private set;
    }

    internal readonly ProtobufSemanticMapEntry this[int index]
    {
        get
        {
            return _rentedEntries is null ? _initialEntries[index] : _rentedEntries[index];
        }
    }

    internal bool TryGet(ValidationCelValue key, out ProtobufSemanticFieldState value)
    {
        int bucket = (int)(Hash(key) & (uint)(_bucketCapacity - 1));
        while (GetBucket(bucket) >= 0)
        {
            ProtobufSemanticMapEntry entry = this[GetBucket(bucket)];
            if (KeysEqual(entry.Key, key))
            {
                value = entry.Value;
                return true;
            }

            bucket = (bucket + 1) & (_bucketCapacity - 1);
        }

        value = default;
        return false;
    }

    private void AddOrReplace(
        ValidationCelValue key,
        ProtobufSemanticFieldState value,
        byte[]? rentedValuePayload)
    {
        EnsureCapacity(Count + 1);
        int bucket = (int)(Hash(key) & (uint)(_bucketCapacity - 1));
        while (GetBucket(bucket) >= 0)
        {
            int entryIndex = GetBucket(bucket);
            ProtobufSemanticMapEntry existing = this[entryIndex];
            if (KeysEqual(existing.Key, key))
            {
                if (existing.RentedValuePayload is not null)
                {
                    ArrayPool<byte>.Shared.Return(existing.RentedValuePayload);
                    _rentedValuePayloadCount--;
                }

                existing.Key = key;
                existing.Value = value;
                existing.RentedValuePayload = rentedValuePayload;
                if (rentedValuePayload is not null)
                {
                    _rentedValuePayloadCount++;
                }

                SetEntry(entryIndex, existing);
                return;
            }

            bucket = (bucket + 1) & (_bucketCapacity - 1);
        }

        SetEntry(Count, new ProtobufSemanticMapEntry
        {
            Key = key,
            Value = value,
            RentedValuePayload = rentedValuePayload
        });
        if (rentedValuePayload is not null)
        {
            _rentedValuePayloadCount++;
        }

        SetBucket(bucket, Count++);
    }

    private void EnsureCapacity(int requiredCount)
    {
        if (requiredCount <= _entryCapacity)
        {
            return;
        }

        int entryCapacity = Math.Max(requiredCount, _entryCapacity * 2);
        int bucketCount = entryCapacity * 2;
        ProtobufSemanticMapEntry[] entries = ArrayPool<ProtobufSemanticMapEntry>.Shared.Rent(entryCapacity);
        for (int index = 0; index < Count; index++)
        {
            entries[index] = this[index];
        }

        int[] buckets = ArrayPool<int>.Shared.Rent(bucketCount);
        buckets.AsSpan(0, bucketCount).Fill(-1);
        for (int index = 0; index < Count; index++)
        {
            int bucket = (int)(Hash(entries[index].Key) & (uint)(bucketCount - 1));
            while (buckets[bucket] >= 0)
            {
                bucket = (bucket + 1) & (bucketCount - 1);
            }

            buckets[bucket] = index;
        }

        if (_rentedEntries is not null)
        {
            ArrayPool<ProtobufSemanticMapEntry>.Shared.Return(_rentedEntries, clearArray: true);
        }

        if (_rentedBuckets is not null)
        {
            ArrayPool<int>.Shared.Return(_rentedBuckets);
        }

        _rentedEntries = entries;
        _rentedBuckets = buckets;
        _entryCapacity = entryCapacity;
        _bucketCapacity = bucketCount;
    }

    private void SetEntry(int index, ProtobufSemanticMapEntry entry)
    {
        if (_rentedEntries is null)
        {
            _initialEntries[index] = entry;
        }
        else
        {
            _rentedEntries[index] = entry;
        }
    }

    private readonly int GetBucket(int index)
    {
        return _rentedBuckets is null
        ? _initialBuckets[index]
        : _rentedBuckets[index];
    }

    private void SetBucket(int index, int value)
    {
        if (_rentedBuckets is null)
        {
            _initialBuckets[index] = value;
        }
        else
        {
            _rentedBuckets[index] = value;
        }
    }

    private static uint Hash(ValidationCelValue key)
    {
        uint hash = 2166136261u ^ (uint)key.Kind;
        if (key.Kind == ValidationCelValueKind.Boolean)
        {
            return (hash ^ (key.Boolean ? 1u : 0u)) * 16777619u;
        }

        if (key.Kind == ValidationCelValueKind.Number)
        {
            return (hash ^ unchecked((uint)key.Number.GetHashCode())) * 16777619u;
        }

        ReadOnlySpan<byte> bytes = key.Utf8Literal.Span;
        for (int index = 0; index < bytes.Length; index++)
        {
            hash = (hash ^ bytes[index]) * 16777619u;
        }

        return hash;
    }

    private static bool KeysEqual(ValidationCelValue left, ValidationCelValue right)
    {
        if (left.Kind != right.Kind)
        {
            return false;
        }

        return left.Kind switch
        {
            ValidationCelValueKind.Boolean => left.Boolean == right.Boolean,
            ValidationCelValueKind.Number => left.Number == right.Number,
            ValidationCelValueKind.String => left.Utf8Literal.Span.SequenceEqual(right.Utf8Literal.Span),
            _ => false
        };
    }

    public void Dispose()
    {
        if (_rentedValuePayloadCount != 0)
        {
            for (int index = 0; index < Count; index++)
            {
                ProtobufSemanticMapEntry entry = this[index];
                if (entry.RentedValuePayload is not null)
                {
                    ArrayPool<byte>.Shared.Return(entry.RentedValuePayload);
                }

                SetEntry(index, default);
            }
        }

        if (_rentedEntries is not null)
        {
            ArrayPool<ProtobufSemanticMapEntry>.Shared.Return(_rentedEntries, clearArray: true);
        }

        if (_rentedBuckets is not null)
        {
            ArrayPool<int>.Shared.Return(_rentedBuckets);
        }

        _rentedEntries = null;
        _rentedBuckets = null;
        _entryCapacity = InitialEntryCapacity;
        _bucketCapacity = InitialBucketCapacity;
        _rentedValuePayloadCount = 0;
        Count = 0;
    }
}

internal ref struct ProtobufRepeatedValueReader(
    ReadOnlyMemory<byte> payload,
    FieldDescriptor descriptor)
{
    private ProtobufValidationWireReader _reader = new(payload);
    private ReadOnlyMemory<byte> _packed;
    private int _packedOffset;

    internal bool TryRead(out ProtobufValidationWireField field)
    {
        while (true)
        {
            if (_packedOffset < _packed.Length)
            {
                field = ReadPackedValue();
                return true;
            }

            if (!_reader.TryRead(out field))
            {
                field = default;
                return false;
            }

            if (field.Number != descriptor.FieldNumber)
            {
                continue;
            }

            if (!ProtobufValidationValueDecoder.MatchesField(descriptor, field))
            {
                continue;
            }

            if (field.WireType != ProtobufWireType.LengthDelimited ||
                !ProtobufValidationValueDecoder.IsPackable(descriptor))
            {
                return true;
            }

            _packed = field.Payload;
            _packedOffset = 0;
        }
    }

    private ProtobufValidationWireField ReadPackedValue()
    {
        ReadOnlySpan<byte> span = _packed.Span;
        switch (descriptor.FieldType)
        {
            case FieldType.Double:
            case FieldType.Fixed64:
            case FieldType.SFixed64:
                EnsurePackedRemaining(sizeof(ulong));
                ulong fixed64 = BinaryPrimitives.ReadUInt64LittleEndian(span[_packedOffset..]);
                _packedOffset += sizeof(ulong);
                return new(descriptor.FieldNumber, ProtobufWireType.Fixed64, default, 0, fixed64, 0);
            case FieldType.Float:
            case FieldType.Fixed32:
            case FieldType.SFixed32:
                EnsurePackedRemaining(sizeof(uint));
                uint fixed32 = BinaryPrimitives.ReadUInt32LittleEndian(span[_packedOffset..]);
                _packedOffset += sizeof(uint);
                return new(descriptor.FieldNumber, ProtobufWireType.Fixed32, default, 0, 0, fixed32);
            default:
                ulong varint = ProtobufValidationWireReader.ReadVarint(span, ref _packedOffset);
                return new(descriptor.FieldNumber, ProtobufWireType.Varint, default, varint, 0, 0);
        }
    }

    private void EnsurePackedRemaining(int length)
    {
        if (_packedOffset > _packed.Length - length)
        {
            throw new SchemaRegistryRuleException(
                "Could not evaluate Protobuf validation rules: truncated packed field.");
        }
    }
}

internal ref struct ProtobufClosedEnumRepeatedValueReader(
    ReadOnlyMemory<byte> payload,
    FieldDescriptor descriptor)
{
    private ProtobufRepeatedValueReader _reader = new(payload, descriptor);

    internal bool TryRead(out ProtobufValidationWireField field)
    {
        while (_reader.TryRead(out field))
        {
            if (!ProtobufValidationValueDecoder.IsUnknownClosedEnumValue(descriptor, field))
            {
                return true;
            }
        }

        return false;
    }
}

internal static class ProtobufMetaRuleParser
{
    private const int MetaExtensionNumber = 1088;

    internal static IReadOnlyList<ValidationRule> ReadRules(IMessage? options)
    {
        if (options is null)
        {
            return [];
        }

        byte[] data = options.ToByteArray();
        var reader = new ProtobufValidationWireReader(data);
        List<ValidationRule>? rules = null;
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field is { Number: MetaExtensionNumber, WireType: ProtobufWireType.LengthDelimited })
            {
                ReadMeta(field.Payload, ref rules);
            }
        }

        return rules ?? [];
    }

    private static void ReadMeta(ReadOnlyMemory<byte> payload, ref List<ValidationRule>? rules)
    {
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field is { Number: 4, WireType: ProtobufWireType.LengthDelimited })
            {
                (rules ??= []).Add(ReadRule(field.Payload));
            }
        }
    }

    private static ValidationRule ReadRule(ReadOnlyMemory<byte> payload)
    {
        string? name = null;
        string? doc = null;
        string? expression = null;
        string? sql = null;
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out ProtobufValidationWireField field))
        {
            if (field.WireType != ProtobufWireType.LengthDelimited)
            {
                continue;
            }

            string value = Encoding.UTF8.GetString(field.Payload.Span);
            switch (field.Number)
            {
                case 1:
                    name = value;
                    break;
                case 2:
                    doc = value;
                    break;
                case 3:
                    expression = value;
                    break;
                case 4:
                    sql = value;
                    break;
            }
        }

        return new ValidationRule { Name = name, Doc = doc, Expr = expression, Sql = sql };
    }
}

internal enum ProtobufWireType : byte
{
    Varint = 0,
    Fixed64 = 1,
    LengthDelimited = 2,
    StartGroup = 3,
    EndGroup = 4,
    Fixed32 = 5
}

internal readonly record struct ProtobufValidationWireField(
    int Number,
    ProtobufWireType WireType,
    ReadOnlyMemory<byte> Payload,
    ulong Varint,
    ulong Fixed64,
    uint Fixed32);

internal ref struct ProtobufValidationWireReader
{
    private readonly ReadOnlyMemory<byte> _source;
    private int _offset;

    internal ProtobufValidationWireReader(ReadOnlyMemory<byte> source)
    {
        _source = source;
        _offset = 0;
    }

    internal bool TryRead(out ProtobufValidationWireField field)
    {
        ReadOnlySpan<byte> span = _source.Span;
        if (_offset == span.Length)
        {
            field = default;
            return false;
        }

        uint tag = unchecked((uint)ReadVarint(span, ref _offset));
        int number = ReadFieldNumber(tag);
        var wireType = (ProtobufWireType)(tag & 7);
        if (number == 0)
        {
            throw InvalidPayload("field number 0");
        }

        switch (wireType)
        {
            case ProtobufWireType.Varint:
                field = new(number, wireType, default, ReadVarint(span, ref _offset), 0, 0);
                return true;
            case ProtobufWireType.Fixed64:
                EnsureRemaining(span, sizeof(ulong));
                ulong fixed64 = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(_offset, sizeof(ulong)));
                _offset += sizeof(ulong);
                field = new(number, wireType, default, 0, fixed64, 0);
                return true;
            case ProtobufWireType.LengthDelimited:
                ulong length = ReadVarint(span, ref _offset);
                if (length > int.MaxValue)
                {
                    throw InvalidPayload("length exceeds Int32.MaxValue");
                }

                EnsureRemaining(span, (int)length);
                ReadOnlyMemory<byte> payload = _source.Slice(_offset, (int)length);
                _offset += (int)length;
                field = new(number, wireType, payload, 0, 0, 0);
                return true;
            case ProtobufWireType.Fixed32:
                EnsureRemaining(span, sizeof(uint));
                uint fixed32 = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(_offset, sizeof(uint)));
                _offset += sizeof(uint);
                field = new(number, wireType, default, 0, 0, fixed32);
                return true;
            case ProtobufWireType.StartGroup:
                field = new(
                    number,
                    wireType,
                    ReadGroupPayload(span, number, ProtobufInlineRuleValidator.MaximumValidationDepth),
                    0,
                    0,
                    0);
                return true;
            case ProtobufWireType.EndGroup:
                throw InvalidPayload("unexpected end-group tag");
            default:
                throw InvalidPayload("unknown wire type");
        }
    }

    internal static ulong ReadVarint(ReadOnlySpan<byte> source, ref int offset)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if ((uint)offset >= (uint)source.Length)
            {
                throw InvalidPayload("truncated varint");
            }

            byte current = source[offset++];
            value |= (ulong)(current & 0x7f) << shift;
            if ((current & 0x80) == 0)
            {
                return value;
            }
        }

        throw InvalidPayload("varint exceeds 10 bytes");
    }

    private ReadOnlyMemory<byte> ReadGroupPayload(
        ReadOnlySpan<byte> source,
        int groupNumber,
        int remainingDepth)
    {
        if (remainingDepth == 0)
        {
            throw InvalidPayload(
                $"group nesting exceeds {ProtobufInlineRuleValidator.MaximumValidationDepth} levels");
        }

        int payloadStart = _offset;
        while (_offset < source.Length)
        {
            int tagStart = _offset;
            uint tag = unchecked((uint)ReadVarint(source, ref _offset));
            int number = ReadFieldNumber(tag);
            var wireType = (ProtobufWireType)(tag & 7);
            if (wireType == ProtobufWireType.EndGroup)
            {
                if (number != groupNumber)
                {
                    throw InvalidPayload("mismatched end-group tag");
                }

                return _source.Slice(payloadStart, tagStart - payloadStart);
            }

            SkipValue(source, number, wireType, remainingDepth);
        }

        throw InvalidPayload("unterminated group");
    }

    private void SkipValue(
        ReadOnlySpan<byte> source,
        int number,
        ProtobufWireType wireType,
        int remainingDepth)
    {
        switch (wireType)
        {
            case ProtobufWireType.Varint:
                _ = ReadVarint(source, ref _offset);
                break;
            case ProtobufWireType.Fixed64:
                EnsureRemaining(source, sizeof(ulong));
                _offset += sizeof(ulong);
                break;
            case ProtobufWireType.LengthDelimited:
                ulong length = ReadVarint(source, ref _offset);
                if (length > int.MaxValue)
                {
                    throw InvalidPayload("length exceeds Int32.MaxValue");
                }

                EnsureRemaining(source, (int)length);
                _offset += (int)length;
                break;
            case ProtobufWireType.StartGroup:
                _ = ReadGroupPayload(source, number, remainingDepth - 1);
                break;
            case ProtobufWireType.Fixed32:
                EnsureRemaining(source, sizeof(uint));
                _offset += sizeof(uint);
                break;
            default:
                throw InvalidPayload("unknown wire type");
        }
    }

    private void EnsureRemaining(ReadOnlySpan<byte> source, int length)
    {
        if (length < 0 || _offset > source.Length - length)
        {
            throw InvalidPayload("truncated field");
        }
    }

    private static SchemaRegistryRuleException InvalidPayload(string reason)
    {
        return new($"Could not evaluate Protobuf validation rules: {reason}.");
    }

    private static int ReadFieldNumber(uint tag)
    {
        return (int)(tag >> 3);
    }
}

internal ref struct ProtobufValidationPath
{
    private Span<char> _buffer;
    private char[]? _rented;

    internal ProtobufValidationPath(Span<char> initialBuffer)
    {
        _buffer = initialBuffer;
        _rented = null;
        Length = 0;
    }

    internal int Length
    {
        get; private set;
    }

    internal void AppendField(string name)
    {
        int separatorLength = Length == 0 ? 0 : 1;
        EnsureCapacity(separatorLength + name.Length);
        if (separatorLength != 0)
        {
            _buffer[Length++] = '.';
        }

        name.AsSpan().CopyTo(_buffer[Length..]);
        Length += name.Length;
    }

    internal void AppendIndex(int index)
    {
        Span<char> digits = stackalloc char[11];
        if (!index.TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("Could not format Protobuf validation path index.");
        }

        EnsureCapacity(written + 2);
        _buffer[Length++] = '[';
        digits[..written].CopyTo(_buffer[Length..]);
        Length += written;
        _buffer[Length++] = ']';
    }

    internal void AppendMapKey(ValidationCelValue key)
    {
        if (key.Kind == ValidationCelValueKind.String)
        {
            AppendStringMapKey(key.Utf8Literal.Span);
            return;
        }

        Span<char> formatted = stackalloc char[32];
        bool success;
        int written;
        if (key.Kind == ValidationCelValueKind.Boolean)
        {
            string value = key.Boolean ? "true" : "false";
            value.AsSpan().CopyTo(formatted);
            written = value.Length;
            success = true;
        }
        else
        {
            success = key.Number.TryFormat(
                formatted,
                out written,
                provider: CultureInfo.InvariantCulture);
        }

        if (!success)
        {
            throw new InvalidOperationException("Could not format Protobuf validation map key.");
        }

        EnsureCapacity(written + 2);
        _buffer[Length++] = '[';
        formatted[..written].CopyTo(_buffer[Length..]);
        Length += written;
        _buffer[Length++] = ']';
    }

    private void AppendStringMapKey(ReadOnlySpan<byte> utf8)
    {
        int characterCount = Encoding.UTF8.GetCharCount(utf8);
        EnsureCapacity(checked(characterCount * 2 + 4));
        _buffer[Length++] = '[';
        _buffer[Length++] = '"';
        int start = Length;
        int decoded = Encoding.UTF8.GetChars(utf8, _buffer[start..]);
        int escapes = 0;
        for (int index = 0; index < decoded; index++)
        {
            if (_buffer[start + index] is '"' or '\\')
            {
                escapes++;
            }
        }

        int source = start + decoded - 1;
        int destination = start + decoded + escapes - 1;
        while (source >= start)
        {
            char character = _buffer[source--];
            _buffer[destination--] = character;
            if (character is '"' or '\\')
            {
                _buffer[destination--] = '\\';
            }
        }

        Length = start + decoded + escapes;
        _buffer[Length++] = '"';
        _buffer[Length++] = ']';
    }

    internal void Truncate(int length)
    {
        Length = length;
    }

    public override string ToString()
    {
        return new(_buffer[..Length]);
    }

    internal void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<char>.Shared.Return(_rented);
        }

        _rented = null;
        _buffer = default;
    }

    private void EnsureCapacity(int additionalLength)
    {
        int required = checked(Length + additionalLength);
        if (required <= _buffer.Length)
        {
            return;
        }

        char[] replacement = ArrayPool<char>.Shared.Rent(Math.Max(required, _buffer.Length * 2));
        _buffer[..Length].CopyTo(replacement);
        if (_rented is not null)
        {
            ArrayPool<char>.Shared.Return(_rented);
        }

        _rented = replacement;
        _buffer = replacement;
    }
}

internal ref struct ProtobufRepeatedIndexes
{
    private Span<int> _indexes;
    private int[]? _rented;

    internal ProtobufRepeatedIndexes(Span<int> initialIndexes)
    {
        _indexes = initialIndexes;
        _indexes.Clear();
        _rented = null;
    }

    internal int Take(int index)
    {
        EnsureCapacity(index + 1);
        return _indexes[index]++;
    }

    internal void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<int>.Shared.Return(_rented, clearArray: true);
        }

        _rented = null;
        _indexes = default;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _indexes.Length)
        {
            return;
        }

        int[] replacement = ArrayPool<int>.Shared.Rent(Math.Max(required, _indexes.Length * 2));
        replacement.AsSpan().Clear();
        _indexes.CopyTo(replacement);
        if (_rented is not null)
        {
            ArrayPool<int>.Shared.Return(_rented, clearArray: true);
        }

        _rented = replacement;
        _indexes = replacement;
    }
}
