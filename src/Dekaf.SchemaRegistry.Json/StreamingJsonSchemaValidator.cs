using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.SchemaRegistry.Json;

/// <summary>
/// Configures compiled streaming JSON Schema validation.
/// </summary>
public sealed class StreamingJsonSchemaValidatorOptions
{
    /// <summary>Maximum time allowed to resolve each Schema Registry reference. Default is 30 seconds.</summary>
    /// <remarks>
    /// Must be greater than <see cref="TimeSpan.Zero"/> and at most 4,294,967,294 milliseconds (about 49.7 days).
    /// <see cref="Timeout.InfiniteTimeSpan"/> is not supported.
    /// </remarks>
    public TimeSpan ReferenceResolutionTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum compiled schema nesting depth. Default is 128.</summary>
    public int MaxSchemaDepth
    {
        get; init;
    } = 128;

    /// <summary>
    /// Maximum JSON nesting depth accepted when parsing a schema document, including referenced schemas.
    /// Payloads are validated up to the greater of 128 levels and this depth. Must be greater than zero.
    /// Default is 256.
    /// </summary>
    public int MaxSchemaDocumentDepth
    {
        get; init;
    } = SchemaDocumentDepth.DefaultMax;
}

/// <summary>
/// Compiles and weakly caches allocation-free streaming validators by Schema Registry schema identity.
/// </summary>
public sealed class StreamingJsonSchemaValidatorFactory : IJsonSchemaValidatorFactory
{
    private static readonly Uri s_rootRetrievalUri = new("https://schemas.dekaf.invalid/root.json");

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly StreamingJsonSchemaValidatorOptions _options;
    private readonly ConditionalWeakTable<RegistrySchema, IJsonSchemaValidator> _validators = new();
    private readonly ConditionalWeakTable<RegistrySchema, IJsonSchemaValidator>.CreateValueCallback _createValidator;
    private readonly int _maxPayloadDepth;

    /// <summary>Creates a streaming validator factory.</summary>
    public StreamingJsonSchemaValidatorFactory(
        ISchemaRegistryClient schemaRegistry,
        StreamingJsonSchemaValidatorOptions? options = null)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _options = options ?? new StreamingJsonSchemaValidatorOptions();
        if (_options.ReferenceResolutionTimeout <= TimeSpan.Zero ||
            _options.ReferenceResolutionTimeout > SchemaRegistryOperationTimeout.MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.ReferenceResolutionTimeout,
                $"{nameof(StreamingJsonSchemaValidatorOptions.ReferenceResolutionTimeout)} must be greater than zero and at most 4294967294 milliseconds.");
        }

        if (_options.MaxSchemaDepth is < 1 or > 512)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.MaxSchemaDepth,
                "Maximum schema depth must be between 1 and 512.");
        }

        if (_options.MaxSchemaDocumentDepth < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.MaxSchemaDocumentDepth,
                $"{nameof(StreamingJsonSchemaValidatorOptions.MaxSchemaDocumentDepth)} must be greater than zero.");
        }

        _maxPayloadDepth = Math.Max(StreamingJsonSchemaValidator.MinPayloadDepth, _options.MaxSchemaDocumentDepth);
        _createValidator = CreateValidator;
    }

    /// <inheritdoc />
    public IJsonSchemaValidator GetOrCreate(RegistrySchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.SchemaType != SchemaType.Json)
        {
            throw new ArgumentException("JSON Schema validation requires a JSON schema.", nameof(schema));
        }

        return _validators.GetValue(schema, _createValidator);
    }

    private IJsonSchemaValidator CreateValidator(RegistrySchema schema)
    {
        using var compiler = new SchemaCompiler(_schemaRegistry, _options);
        CompiledSchemaNode root = compiler.Compile(schema, s_rootRetrievalUri);
        return new StreamingJsonSchemaValidator(root, compiler.ValidationRulesDeclarationError, _maxPayloadDepth);
    }
}

internal sealed class StreamingJsonSchemaValidator(
    CompiledSchemaNode root,
    string? validationRulesDeclarationError,
    int maxPayloadDepth) : IJsonSchemaValidator
{
    /// <summary>Payload nesting depth accepted regardless of the configured schema document depth.</summary>
    internal const int MinPayloadDepth = 128;
    private const int MaxReferenceDepth = 128;
    private const int InitialCompositionMatchCapacity = 32;
    private const int InitialRetainedCompositionStorageCapacity = 4;
    private const int MaxAggregatePropertyLookahead = 8;

    public void Validate(ReadOnlySpan<byte> payload, int schemaId)
    {
        var path = new JsonPathBuilder();
        var reader = new Utf8JsonReader(payload, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = maxPayloadDepth
        });

        try
        {
            if (!reader.Read())
            {
                ThrowFailure(schemaId, "$parse", "$", null);
            }

            if (!ValidateNode(ref reader, payload, root, ref path, schemaId, out JsonSchemaValidationException? failure))
            {
                while (reader.Read())
                {
                    reader.Skip();
                }

                throw failure!;
            }

            if (reader.Read())
            {
                ThrowFailure(schemaId, "$parse", "$", null);
            }
        }
        catch (JsonException exception)
        {
            throw new JsonSchemaValidationException(
                schemaId,
                "$parse",
                exception.Path ?? "$",
                $"JSON Schema validation failed for schema ID {schemaId} at '{exception.Path ?? "$"}' (keyword '$parse').",
                exception);
        }
    }

    public void ValidateRules(ReadOnlyMemory<byte> payload, int schemaId, bool failFast)
    {
        if (validationRulesDeclarationError is not null)
        {
            ThrowInvalidValidationRulesDeclaration(validationRulesDeclarationError);
        }

        var reader = new Utf8JsonReader(payload.Span, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = maxPayloadDepth
        });
        var path = new ValidationPathBuilder();
        List<ValidationRuleError>? violations = null;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        CompiledValidationRule.BeginMemberResolution();
        var compositionMatches = new ValidationCompositionMatchCache(payload.Span);
        var valueSlice = new ValidationValueSlice();
        try
        {
            if (!reader.Read())
            {
                ThrowFailure(schemaId, "$parse", "$", null);
            }

            bool completed = WalkValidationRules(
                ref reader,
                payload,
                root,
                schemaId,
                ref path,
                now,
                failFast,
                ref violations,
                ref compositionMatches,
                ref valueSlice);
            if (completed && reader.Read())
            {
                ThrowFailure(schemaId, "$parse", "$", null);
            }
        }
        catch (JsonException exception)
        {
            throw new JsonSchemaValidationException(
                schemaId,
                "$parse",
                exception.Path ?? "$",
                $"JSON Schema validation failed for schema ID {schemaId} at '{exception.Path ?? "$"}' (keyword '$parse').",
                exception);
        }
        finally
        {
            compositionMatches.Dispose();
        }

        if (violations is not null)
        {
            throw new ValidationRulesFailedException(violations);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidValidationRulesDeclaration(string message)
    {
        throw new InvalidOperationException(message);
    }

    private static bool WalkValidationRules(
        ref Utf8JsonReader reader,
        ReadOnlyMemory<byte> payload,
        CompiledSchemaNode node,
        int schemaId,
        scoped ref ValidationPathBuilder path,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        scoped ref ValidationValueSlice valueSlice,
        int referenceDepth = 0)
    {
        CompiledValidationRule[] rules = node.ValidationRules;
        if (reader.TokenType != JsonTokenType.Null && rules.Length != 0)
        {
            ReadOnlyMemory<byte> value = valueSlice.GetOrCreate(ref reader, payload);
            int memberCount = node.ValidationRuleMembers?.Count ?? 0;
            ValidationCelMemberValues memberValues = memberCount == 0
                ? default
                : node.SharesValidationRuleMembers
                    ? CompiledValidationRule.GetOrResolveMemberValues(
                        node.ValidationRuleMembers!,
                        node.ValidationRuleMemberGroupId,
                        checked((int)reader.TokenStartIndex),
                        value)
                    : ResolveMembers(node.ValidationRuleMembers!, memberCount, value);
            ValidationCelSizeValues sizes = node.ValidationRulesUseSize
                ? node.SharesValidationRuleSizes
                    ? valueSlice.GetOrCreateSizes(memberCount + 1)
                    : CompiledValidationRule.GetSizeValues(memberCount + 1)
                : default;
            uint equalityGeneration = node.ValidationRulesUseCachedEquality
                ? valueSlice.GetOrCreateEqualityGeneration()
                : 0;

            ValidationCelStrings.Begin(memberCount + 1, value.Length);
            try
            {
                for (int index = 0; index < rules.Length; index++)
                {
                    CompiledValidationRule compiledRule = rules[index];
                    try
                    {
                        ValidationResult result = compiledRule.Evaluate(
                            value,
                            now,
                            memberValues,
                            sizes,
                            equalityGeneration);
                        if (result.Kind == ValidationResultKind.Boolean ? !result.Boolean : result.String!.Length != 0)
                        {
                            if (!compositionMatches.CollectViolations)
                            {
                                return false;
                            }

                            (violations ??= []).Add(new ValidationRuleError(
                                compiledRule.Rule,
                                path.ToString(),
                                result.Kind == ValidationResultKind.String ? result.String : null));
                            if (failFast)
                            {
                                return false;
                            }
                        }
                    }
                    catch (SchemaRegistryRuleException exception)
                    {
                        if (!compositionMatches.CollectViolations)
                        {
                            return false;
                        }

                        (violations ??= []).Add(new ValidationRuleError(
                            compiledRule.Rule,
                            path.ToString(),
                            cause: exception));
                        if (failFast)
                        {
                            return false;
                        }
                    }
                }
            }
            finally
            {
                ValidationCelStrings.End();
            }
        }

        if (node.Reference is not null)
        {
            if (referenceDepth == MaxReferenceDepth)
            {
                throw new SchemaRegistryRuleException("Inline validation reference depth exceeded 128.");
            }

            Utf8JsonReader referencedReader = reader;
            if (!WalkValidationRules(
                    ref referencedReader,
                    payload,
                    node.Reference,
                    schemaId,
                    ref path,
                    now,
                    failFast,
                    ref violations,
                    ref compositionMatches,
                    ref valueSlice,
                    referenceDepth + 1))
            {
                return false;
            }

            if (!node.HasLocalValidationTraversal)
            {
                reader = referencedReader;
                return true;
            }
        }

        bool hasValueTraversal = node.Properties is not null || node.AdditionalProperties is not null ||
            node.Items is not null || node.PrefixItems.Length != 0;
        if (node.AllOf is { Length: > 0 } allOf)
        {
            Utf8JsonReader traversedReader = reader;
            for (int index = 0; index < allOf.Length; index++)
            {
                Utf8JsonReader branchReader = reader;
                if (!WalkValidationRules(
                        ref branchReader,
                        payload,
                        allOf[index],
                        schemaId,
                        ref path,
                        now,
                        failFast,
                        ref violations,
                        ref compositionMatches,
                        ref valueSlice,
                        referenceDepth))
                {
                    return false;
                }

                traversedReader = branchReader;
            }

            // An allOf-only wrapper has no remaining work on this value. Preserve one branch's
            // final position instead of walking the same object or array again at every nesting
            // level. Multiple branches still run independently because each may contain rules.
            if (!node.HasAnyOf && !node.HasOneOf && !hasValueTraversal)
            {
                reader = traversedReader;
                return true;
            }
        }

        if (node.HasAnyOf && !WalkMatchingBranches(
                ref reader,
                payload,
                node.AnyOf,
                oneOnly: false,
                node.AnyOfRequiresCompositionMatchCache,
                preserveAdvancedReader: !node.HasOneOf && !hasValueTraversal,
                schemaId,
                ref path,
                now,
                failFast,
                ref violations,
                ref compositionMatches,
                ref valueSlice,
                referenceDepth))
        {
            return false;
        }

        if (node.HasOneOf && !WalkMatchingBranches(
                ref reader,
                payload,
                node.OneOf,
                oneOnly: true,
                node.OneOfRequiresCompositionMatchCache,
                preserveAdvancedReader: !hasValueTraversal,
                schemaId,
                ref path,
                now,
                failFast,
                ref violations,
                ref compositionMatches,
                ref valueSlice,
                referenceDepth))
        {
            return false;
        }

        return reader.TokenType switch
        {
            JsonTokenType.StartObject when node.Properties is null && node.AdditionalProperties is null =>
                SkipValue(ref reader),
            JsonTokenType.StartObject => WalkValidationObject(
                ref reader, payload, node, schemaId, ref path, now, failFast, ref violations,
                ref compositionMatches, referenceDepth),
            JsonTokenType.StartArray when node.Items is null && node.PrefixItems.Length == 0 =>
                SkipValue(ref reader),
            JsonTokenType.StartArray => WalkValidationArray(
                ref reader, payload, node, schemaId, ref path, now, failFast, ref violations,
                ref compositionMatches, referenceDepth),
            _ => true
        };
    }

    private static bool SkipValue(ref Utf8JsonReader reader)
    {
        reader.Skip();
        return true;
    }

    private static bool WalkMatchingBranches(
        ref Utf8JsonReader reader,
        ReadOnlyMemory<byte> payload,
        CompiledSchemaNode[] branches,
        bool oneOnly,
        bool requiresCompositionMatchCache,
        bool preserveAdvancedReader,
        int schemaId,
        scoped ref ValidationPathBuilder path,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        scoped ref ValidationValueSlice valueSlice,
        int referenceDepth)
    {
        if (!compositionMatches.HasPendingMatches && !requiresCompositionMatchCache)
        {
            int directMatchingBranch = -1;
            Utf8JsonReader directTraversedReader = reader;
            for (int index = 0; index < branches.Length; index++)
            {
                Utf8JsonReader branchReader = reader;
                if (!MatchesValidationShapeLastPropertyWins(
                        ref branchReader,
                        branches[index],
                        referenceDepth,
                        ref compositionMatches))
                {
                    continue;
                }

                if (oneOnly)
                {
                    if (directMatchingBranch >= 0)
                    {
                        return FailCompositionMatch(
                            compositionMatches.CollectViolations,
                            schemaId,
                            "oneOf",
                            ref path);
                    }

                    directMatchingBranch = index;
                    continue;
                }

                directMatchingBranch = index;
                branchReader = reader;
                if (!WalkValidationRules(
                        ref branchReader,
                        payload,
                        branches[index],
                        schemaId,
                        ref path,
                        now,
                        failFast,
                        ref violations,
                        ref compositionMatches,
                        ref valueSlice,
                        referenceDepth))
                {
                    return false;
                }

                directTraversedReader = branchReader;
            }

            if (!oneOnly)
            {
                if (directMatchingBranch < 0)
                {
                    return FailCompositionMatch(
                        compositionMatches.CollectViolations,
                        schemaId,
                        "anyOf",
                        ref path);
                }

                if (preserveAdvancedReader)
                {
                    reader = directTraversedReader;
                }

                return true;
            }

            if (directMatchingBranch < 0)
            {
                return FailCompositionMatch(
                    compositionMatches.CollectViolations,
                    schemaId,
                    "oneOf",
                    ref path);
            }

            Utf8JsonReader directSelectedReader = reader;
            bool directCompleted = WalkValidationRules(
                ref directSelectedReader,
                payload,
                branches[directMatchingBranch],
                schemaId,
                ref path,
                now,
                failFast,
                ref violations,
                ref compositionMatches,
                ref valueSlice,
                referenceDepth);
            if (directCompleted && preserveAdvancedReader)
            {
                reader = directSelectedReader;
            }

            return directCompleted;
        }

        if (!compositionMatches.HasPendingMatches)
        {
            compositionMatches.Reset();
            for (int index = 0; index < branches.Length; index++)
            {
                int matchIndex = compositionMatches.BeginBranch(index);
                Utf8JsonReader branchReader = reader;
                bool matched = MatchesValidationShapeAndRecordCompositionMatches(
                    ref branchReader,
                    branches[index],
                    referenceDepth,
                    ref compositionMatches);
                compositionMatches.EndBranch(matchIndex, matched);
            }

            compositionMatches.BeginRead();
        }

        int matchingBranch = -1;
        int selectedMatchIndex = -1;
        Utf8JsonReader traversedReader = reader;
        int compositionEnd = compositionMatches.ReadIndex;
        for (int index = 0; index < branches.Length; index++)
        {
            ValidationCompositionBranchMatch match = compositionMatches.ReadBranch(index, out int matchIndex);
            compositionEnd = match.EndIndex;
            if (match.Matched)
            {
                if (oneOnly)
                {
                    if (matchingBranch >= 0)
                    {
                        return FailCompositionMatch(
                            compositionMatches.CollectViolations,
                            schemaId,
                            "oneOf",
                            ref path);
                    }

                    matchingBranch = index;
                    selectedMatchIndex = matchIndex;
                }
                else
                {
                    matchingBranch = index;

                    Utf8JsonReader branchReader = reader;
                    if (!WalkValidationRules(
                            ref branchReader,
                            payload,
                            branches[index],
                            schemaId,
                            ref path,
                            now,
                            failFast,
                            ref violations,
                            ref compositionMatches,
                            ref valueSlice,
                            referenceDepth))
                    {
                        return false;
                    }

                    traversedReader = branchReader;
                }
            }

            compositionMatches.SkipTo(match.EndIndex);
        }

        if (!oneOnly)
        {
            if (matchingBranch < 0)
            {
                return FailCompositionMatch(
                    compositionMatches.CollectViolations,
                    schemaId,
                    "anyOf",
                    ref path);
            }

            if (preserveAdvancedReader)
            {
                reader = traversedReader;
            }

            return true;
        }

        if (matchingBranch < 0)
        {
            return FailCompositionMatch(
                compositionMatches.CollectViolations,
                schemaId,
                "oneOf",
                ref path);
        }

        compositionMatches.SkipTo(selectedMatchIndex + 1);
        Utf8JsonReader selectedReader = reader;
        bool completed = WalkValidationRules(
            ref selectedReader,
            payload,
            branches[matchingBranch],
            schemaId,
            ref path,
            now,
            failFast,
            ref violations,
            ref compositionMatches,
            ref valueSlice,
            referenceDepth);
        compositionMatches.SkipTo(compositionEnd);
        if (completed && preserveAdvancedReader)
        {
            reader = selectedReader;
        }

        return completed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FailCompositionMatch(
        bool collectViolations,
        int schemaId,
        string keyword,
        scoped ref ValidationPathBuilder path)
    {
        if (collectViolations)
        {
            ThrowFailure(schemaId, keyword, path.ToString(), innerException: null);
        }

        return false;
    }

    private static bool MatchesValidationShapeLastPropertyWins(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        int referenceDepth,
        scoped ref ValidationCompositionMatchCache compositionMatches)
    {
        var path = new JsonPathBuilder();
        bool lastPropertyWins = compositionMatches.LastPropertyWins;
        compositionMatches.LastPropertyWins = true;
        try
        {
            return ValidateNodeCore(
                ref reader,
                node,
                ref path,
                schemaId: null,
                out _,
                ref compositionMatches,
                recordCompositionMatches: false,
                referenceDepth);
        }
        finally
        {
            compositionMatches.LastPropertyWins = lastPropertyWins;
        }
    }

    private static bool MatchesValidationShapeAndRecordCompositionMatches(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        int referenceDepth,
        scoped ref ValidationCompositionMatchCache compositionMatches)
    {
        var path = new JsonPathBuilder();
        bool lastPropertyWins = compositionMatches.LastPropertyWins;
        compositionMatches.LastPropertyWins = true;
        try
        {
            return ValidateNodeAndRecordCompositionMatches(
                ref reader,
                node,
                ref path,
                schemaId: null,
                out _,
                ref compositionMatches,
                referenceDepth);
        }
        finally
        {
            compositionMatches.LastPropertyWins = lastPropertyWins;
        }
    }

    private static bool WalkValidationObject(
        ref Utf8JsonReader reader,
        ReadOnlyMemory<byte> payload,
        CompiledSchemaNode node,
        int schemaId,
        scoped ref ValidationPathBuilder path,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        int referenceDepth)
    {
        Utf8JsonReader objectReader = reader;
        JsonObjectPropertyIndex finalProperties = default;
        bool hasFinalProperties = false;
        try
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return true;
                }

                if (hasFinalProperties && !finalProperties.IsLast(ref reader, payload.Span))
                {
                    if (!reader.Read())
                    {
                        return true;
                    }

                    reader.Skip();
                    continue;
                }

                int pathMark = path.Length;
                Utf8JsonReader propertyReader = reader;
                CompiledProperty? property = node.Properties?.Find(ref reader);
                if (property is not null)
                {
                    path.AppendProperty(property.Name);
                }
                else if (node.AdditionalProperties is not null)
                {
                    path.AppendMapKey(ref reader);
                }

                if (!reader.Read())
                {
                    return true;
                }

                CompiledSchemaNode? child = property?.IsDeclared == true ? property.Schema : node.AdditionalProperties;
                if (child is not null)
                {
                    var childValueSlice = new ValidationValueSlice();
                    Utf8JsonReader validationReader = reader;
                    int validationPathMark = path.Length;
                    ValidationCompositionMatchCheckpoint compositionCheckpoint = compositionMatches.CaptureCheckpoint();
                    compositionMatches.CollectViolations = false;
                    bool isValid = WalkValidationRules(
                            ref validationReader,
                            payload,
                            child,
                            schemaId,
                            ref path,
                            now,
                            failFast: true,
                            ref violations,
                            ref compositionMatches,
                            ref childValueSlice,
                            referenceDepth);
                    path.Truncate(validationPathMark);
                    if (isValid)
                    {
                        compositionMatches.DiscardCheckpoint(compositionCheckpoint);
                        compositionMatches.CollectViolations = compositionCheckpoint.CollectViolations;
                        reader = validationReader;
                    }
                    else
                    {
                        compositionMatches.Restore(compositionCheckpoint);
                        Utf8JsonReader valueEndReader = reader;
                        valueEndReader.Skip();
                        bool collectCurrentViolations = true;
                        if (!hasFinalProperties)
                        {
                            AggregatePropertyLookahead lookahead = FindLaterProperty(
                                ref valueEndReader,
                                ref propertyReader,
                                property,
                                node.Properties,
                                payload.Span);
                            collectCurrentViolations = lookahead == AggregatePropertyLookahead.NotFound;
                            if (lookahead == AggregatePropertyLookahead.LimitReached)
                            {
                                finalProperties = new JsonObjectPropertyIndex();
                                finalProperties.Build(ref objectReader, payload.Span);
                                hasFinalProperties = true;
                                collectCurrentViolations = finalProperties.IsLast(
                                    ref propertyReader,
                                    payload.Span);
                            }
                        }

                        if (collectCurrentViolations)
                        {
                            if (!WalkValidationRules(
                                    ref reader,
                                    payload,
                                    child,
                                    schemaId,
                                    ref path,
                                    now,
                                    failFast,
                                    ref violations,
                                    ref compositionMatches,
                                    ref childValueSlice,
                                    referenceDepth))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            reader = valueEndReader;
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }

                path.Truncate(pathMark);
            }

            return true;
        }
        finally
        {
            if (hasFinalProperties)
            {
                finalProperties.Dispose();
            }
        }
    }

    private static AggregatePropertyLookahead FindLaterProperty(
        ref Utf8JsonReader reader,
        ref Utf8JsonReader propertyReader,
        CompiledProperty? property,
        CompiledPropertyTable? properties,
        ReadOnlySpan<byte> source)
    {
        Utf8JsonReader scan = reader;
        for (int inspected = 0; scan.Read() && scan.TokenType != JsonTokenType.EndObject; inspected++)
        {
            if (scan.TokenType != JsonTokenType.PropertyName)
            {
                return AggregatePropertyLookahead.NotFound;
            }

            bool matches = property is not null
                ? ReferenceEquals(property, properties!.Find(ref scan))
                : JsonObjectPropertyIndex.NamesEqual(source, ref propertyReader, ref scan);
            if (matches)
            {
                return AggregatePropertyLookahead.Found;
            }

            if (inspected + 1 >= MaxAggregatePropertyLookahead)
            {
                return AggregatePropertyLookahead.LimitReached;
            }

            if (!scan.Read())
            {
                return AggregatePropertyLookahead.NotFound;
            }

            scan.Skip();
        }

        return AggregatePropertyLookahead.NotFound;
    }

    private static bool WalkValidationArray(
        ref Utf8JsonReader reader,
        ReadOnlyMemory<byte> payload,
        CompiledSchemaNode node,
        int schemaId,
        scoped ref ValidationPathBuilder path,
        long now,
        bool failFast,
        ref List<ValidationRuleError>? violations,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        int referenceDepth)
    {
        int index = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            CompiledSchemaNode? child = index < node.PrefixItems.Length ? node.PrefixItems[index] : node.Items;
            int pathMark = path.Length;
            path.AppendIndex(index);
            if (child is not null)
            {
                var childValueSlice = new ValidationValueSlice();
                if (!WalkValidationRules(
                        ref reader,
                        payload,
                        child,
                        schemaId,
                        ref path,
                        now,
                        failFast,
                        ref violations,
                        ref compositionMatches,
                        ref childValueSlice,
                        referenceDepth))
                {
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }

            path.Truncate(pathMark);
            index++;
        }

        return true;
    }

    private static ReadOnlyMemory<byte> GetCurrentValue(
        ref Utf8JsonReader reader,
        ReadOnlyMemory<byte> payload)
    {
        int start = checked((int)reader.TokenStartIndex);
        Utf8JsonReader endReader = reader;
        endReader.Skip();
        return payload.Slice(start, checked((int)endReader.BytesConsumed) - start);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValidationCelMemberValues ResolveMembers(
        ValidationCelMemberTable memberTable,
        int memberCount,
        ReadOnlyMemory<byte> value)
    {
        ValidationCelMemberValues memberValues = CompiledValidationRule.GetMemberValues(memberCount);
        memberTable.Resolve(value, memberValues);
        return memberValues;
    }

    private struct ValidationValueSlice
    {
        private ReadOnlyMemory<byte> _value;
        private ValidationCelSizeValues _sizes;
        private bool _hasSizes;
        private uint _equalityGeneration;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlyMemory<byte> GetOrCreate(
            ref Utf8JsonReader reader,
            ReadOnlyMemory<byte> payload)
        {
            if (_value.IsEmpty)
            {
                _value = GetCurrentValue(ref reader, payload);
            }

            return _value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValidationCelSizeValues GetOrCreateSizes(int count)
        {
            if (!_hasSizes)
            {
                _sizes = CompiledValidationRule.GetSizeValues(count);
                _hasSizes = true;
            }
            else if (_sizes.Capacity < count)
            {
                _sizes = CompiledValidationRule.GrowSizeValues(_sizes, count);
            }

            return _sizes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint GetOrCreateEqualityGeneration()
        {
            if (_equalityGeneration == 0)
            {
                _equalityGeneration = CompiledValidationRule.BeginEqualityResolution();
            }

            return _equalityGeneration;
        }
    }

    private static bool ValidateNode(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> source,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure,
        int referenceDepth = 0)
    {
        var compositionMatches = new ValidationCompositionMatchCache(source);
        return ValidateNodeCore(
            ref reader,
            node,
            ref path,
            schemaId,
            out failure,
            ref compositionMatches,
            recordCompositionMatches: false,
            referenceDepth);
    }

    private static bool ValidateNodeAndRecordCompositionMatches(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        int referenceDepth)
    {
        return ValidateNodeCore(
            ref reader,
            node,
            ref path,
            schemaId,
            out failure,
            ref compositionMatches,
            recordCompositionMatches: true,
            referenceDepth);
    }

    private static bool ValidateNodeCore(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        bool recordCompositionMatches,
        int referenceDepth)
    {
        if (node.IsFalse)
        {
            return Fail(schemaId, "$schema", ref path, out failure);
        }

        if (node.Reference is not null)
        {
            if (referenceDepth == MaxReferenceDepth)
            {
                return Fail(schemaId, "$ref", ref path, out failure);
            }

            Utf8JsonReader referencedReader = reader;
            if (!ValidateNodeCore(
                    ref referencedReader,
                    node.Reference,
                    ref path,
                    schemaId,
                    out failure,
                    ref compositionMatches,
                    recordCompositionMatches,
                    referenceDepth + 1))
            {
                return false;
            }

            if (!node.HasLocalAssertions)
            {
                reader = referencedReader;
                return true;
            }
        }

        for (int index = 0; index < node.AllOf.Length; index++)
        {
            Utf8JsonReader branchReader = reader;
            if (!ValidateNodeCore(
                    ref branchReader,
                    node.AllOf[index],
                    ref path,
                    schemaId,
                    out failure,
                    ref compositionMatches,
                    recordCompositionMatches,
                    referenceDepth))
            {
                return false;
            }
        }

        if (node.HasAnyOf)
        {
            bool matched = false;
            int pathMark = path.Length;
            for (int index = 0; index < node.AnyOf.Length; index++)
            {
                int matchIndex = recordCompositionMatches
                    ? compositionMatches.BeginBranch(index)
                    : -1;
                Utf8JsonReader branchReader = reader;
                bool branchMatched = ValidateNodeCore(
                        ref branchReader,
                        node.AnyOf[index],
                        ref path,
                        schemaId: null,
                        out _,
                        ref compositionMatches,
                        recordCompositionMatches,
                        referenceDepth);
                if (recordCompositionMatches)
                {
                    compositionMatches.EndBranch(matchIndex, branchMatched);
                }

                path.Truncate(pathMark);
                matched |= branchMatched;
                if (matched && !recordCompositionMatches)
                {
                    break;
                }
            }

            if (!matched)
            {
                return Fail(schemaId, "anyOf", ref path, out failure);
            }
        }

        if (node.HasOneOf)
        {
            int matches = 0;
            int pathMark = path.Length;
            for (int index = 0; index < node.OneOf.Length; index++)
            {
                int matchIndex = recordCompositionMatches
                    ? compositionMatches.BeginBranch(index)
                    : -1;
                Utf8JsonReader branchReader = reader;
                bool matched = ValidateNodeCore(
                        ref branchReader,
                        node.OneOf[index],
                        ref path,
                        schemaId: null,
                        out _,
                        ref compositionMatches,
                        recordCompositionMatches,
                        referenceDepth);
                if (recordCompositionMatches)
                {
                    compositionMatches.EndBranch(matchIndex, matched);
                }

                path.Truncate(pathMark);
                if (matched && ++matches > 1)
                {
                    break;
                }
            }

            if (matches != 1)
            {
                return Fail(schemaId, "oneOf", ref path, out failure);
            }
        }

        if (!MatchesType(ref reader, node.Types))
        {
            return Fail(schemaId, "type", ref path, out failure);
        }

        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                return ValidateObject(
                    ref reader,
                    node,
                    ref path,
                    schemaId,
                    out failure,
                    ref compositionMatches,
                    recordCompositionMatches,
                    referenceDepth);
            case JsonTokenType.StartArray:
                return ValidateArray(
                    ref reader,
                    node,
                    ref path,
                    schemaId,
                    out failure,
                    ref compositionMatches,
                    recordCompositionMatches,
                    referenceDepth);
            case JsonTokenType.String:
                return ValidateString(ref reader, node, ref path, schemaId, out failure);
            case JsonTokenType.Number:
                return ValidateNumber(ref reader, node, ref path, schemaId, out failure);
            default:
                failure = null;
                return true;
        }
    }

    private static bool ValidateObject(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        bool recordCompositionMatches,
        int referenceDepth)
    {
        bool lastPropertyWins = compositionMatches.LastPropertyWins;
        int requiredWordCount = (node.RequiredCount + 63) >> 6;
        Span<ulong> seenRequired = requiredWordCount == 0
            ? default
            : stackalloc ulong[requiredWordCount];
        seenRequired.Clear();
        int missingRequired = node.RequiredCount;
        int propertyCount = 0;
        JsonObjectPropertyIndex properties = default;
        if (lastPropertyWins)
        {
            properties = new JsonObjectPropertyIndex();
            properties.Build(ref reader, compositionMatches.Source);
        }

        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (missingRequired != 0)
                    {
                        return Fail(schemaId, "required", ref path, out failure);
                    }

                    if (propertyCount < node.MinProperties)
                    {
                        return Fail(schemaId, "minProperties", ref path, out failure);
                    }

                    if (propertyCount > node.MaxProperties)
                    {
                        return Fail(schemaId, "maxProperties", ref path, out failure);
                    }

                    failure = null;
                    return true;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return Fail(schemaId, "$parse", ref path, out failure);
                }

                if (lastPropertyWins && !properties.IsLast(ref reader, compositionMatches.Source))
                {
                    if (!reader.Read())
                    {
                        return Fail(schemaId, "$parse", ref path, out failure);
                    }

                    reader.Skip();
                    continue;
                }

                propertyCount++;
                CompiledProperty? property = node.Properties?.Find(ref reader);
                int pathMark = path.Length;
                bool pathAppended = property is not null ||
                    !node.AllowsAdditionalProperties ||
                    node.AdditionalProperties is not null;
                if (property is not null)
                {
                    path.AppendProperty(property.Name);
                }
                else if (pathAppended)
                {
                    path.AppendProperty(ref reader);
                }

                if (property is { RequiredIndex: >= 0 })
                {
                    int word = property.RequiredIndex >> 6;
                    ulong bit = 1UL << (property.RequiredIndex & 63);
                    if ((seenRequired[word] & bit) == 0)
                    {
                        seenRequired[word] |= bit;
                        missingRequired--;
                    }
                }

                if (!reader.Read())
                {
                    return Fail(schemaId, "$parse", ref path, out failure);
                }

                bool declaredProperty = property?.IsDeclared == true;
                CompiledSchemaNode? propertySchema = declaredProperty ? property!.Schema : node.AdditionalProperties;
                if (!declaredProperty && !node.AllowsAdditionalProperties)
                {
                    return Fail(schemaId, "additionalProperties", ref path, out failure);
                }

                if (propertySchema is not null)
                {
                    if (!ValidateNodeCore(
                            ref reader,
                            propertySchema,
                            ref path,
                            schemaId,
                            out failure,
                            ref compositionMatches,
                            recordCompositionMatches,
                            referenceDepth))
                    {
                        return false;
                    }
                }
                else
                {
                    reader.Skip();
                }

                if (pathAppended)
                {
                    path.Truncate(pathMark);
                }
            }

            return Fail(schemaId, "$parse", ref path, out failure);
        }
        finally
        {
            if (lastPropertyWins)
            {
                properties.Dispose();
            }
        }
    }

    private static bool ValidateArray(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure,
        scoped ref ValidationCompositionMatchCache compositionMatches,
        bool recordCompositionMatches,
        int referenceDepth)
    {
        int index = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (index < node.MinItems)
                {
                    return Fail(schemaId, "minItems", ref path, out failure);
                }

                if (index > node.MaxItems)
                {
                    return Fail(schemaId, "maxItems", ref path, out failure);
                }

                failure = null;
                return true;
            }

            CompiledSchemaNode? itemSchema = index < node.PrefixItems.Length
                ? node.PrefixItems[index]
                : node.Items;
            int pathMark = path.Length;
            path.AppendIndex(index);
            if (itemSchema is not null)
            {
                if (!ValidateNodeCore(
                        ref reader,
                        itemSchema,
                        ref path,
                        schemaId,
                        out failure,
                        ref compositionMatches,
                        recordCompositionMatches,
                        referenceDepth))
                {
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }

            path.Truncate(pathMark);
            index++;
        }

        return Fail(schemaId, "$parse", ref path, out failure);
    }

    private static bool ValidateString(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure)
    {
        if (node.MinLength == 0 && node.MaxLength == int.MaxValue)
        {
            failure = null;
            return true;
        }

        int length = GetStringScalarCount(ref reader);
        if (length < node.MinLength)
        {
            return Fail(schemaId, "minLength", ref path, out failure);
        }

        if (length > node.MaxLength)
        {
            return Fail(schemaId, "maxLength", ref path, out failure);
        }

        failure = null;
        return true;
    }

    private static bool ValidateNumber(
        ref Utf8JsonReader reader,
        CompiledSchemaNode node,
        scoped ref JsonPathBuilder path,
        int? schemaId,
        out JsonSchemaValidationException? failure)
    {
        if (!node.HasNumericAssertions)
        {
            failure = null;
            return true;
        }

        var value = new JsonNumberView(reader.ValueSpan);
        if (node.Minimum is { } minimum)
        {
            int comparison = value.CompareTo(minimum);
            if (comparison < 0 || (node.ExclusiveMinimum && comparison == 0))
            {
                return Fail(schemaId, node.ExclusiveMinimum ? "exclusiveMinimum" : "minimum", ref path, out failure);
            }
        }

        if (node.Maximum is { } maximum)
        {
            int comparison = value.CompareTo(maximum);
            if (comparison > 0 || (node.ExclusiveMaximum && comparison == 0))
            {
                return Fail(schemaId, node.ExclusiveMaximum ? "exclusiveMaximum" : "maximum", ref path, out failure);
            }
        }

        if (node.MultipleOf is { } multipleOf && !value.IsMultipleOf(multipleOf))
        {
            return Fail(schemaId, "multipleOf", ref path, out failure);
        }

        failure = null;
        return true;
    }

    private static bool MatchesType(ref Utf8JsonReader reader, JsonSchemaType allowed)
    {
        if (allowed == JsonSchemaType.Any)
        {
            return true;
        }

        return reader.TokenType switch
        {
            JsonTokenType.StartObject => (allowed & JsonSchemaType.Object) != 0,
            JsonTokenType.StartArray => (allowed & JsonSchemaType.Array) != 0,
            JsonTokenType.String => (allowed & JsonSchemaType.String) != 0,
            JsonTokenType.True or JsonTokenType.False => (allowed & JsonSchemaType.Boolean) != 0,
            JsonTokenType.Null => (allowed & JsonSchemaType.Null) != 0,
            JsonTokenType.Number => (allowed & JsonSchemaType.Number) != 0 ||
                ((allowed & JsonSchemaType.Integer) != 0 && IsInteger(ref reader)),
            _ => false
        };
    }

    private static bool IsInteger(ref Utf8JsonReader reader)
    {
        ReadOnlySpan<byte> token = reader.ValueSpan;
        for (int i = 0; i < token.Length; i++)
        {
            if (token[i] is (byte)'.' or (byte)'e' or (byte)'E')
            {
                var value = new JsonNumberView(token);
                return value.Sign == 0 || value.Exponent >= 0;
            }
        }

        return true;
    }

    private static int GetStringScalarCount(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped)
        {
            return CountUtf8Scalars(reader.ValueSpan);
        }

        int maximumLength = reader.ValueSpan.Length;
        byte[]? rented = null;
        Span<byte> decoded = maximumLength <= 512
            ? stackalloc byte[maximumLength]
            : (rented = ArrayPool<byte>.Shared.Rent(maximumLength));
        try
        {
            int written = reader.CopyString(decoded);
            return CountUtf8Scalars(decoded[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int CountUtf8Scalars(ReadOnlySpan<byte> value)
    {
        int count = 0;
        while (!value.IsEmpty)
        {
            OperationStatus status = Rune.DecodeFromUtf8(value, out _, out int consumed);
            if (status != OperationStatus.Done)
            {
                throw new JsonException("Invalid UTF-8 JSON string.");
            }

            value = value[consumed..];
            count++;
        }

        return count;
    }

    private struct ValidationCompositionBranchMatch
    {
        internal int BranchIndex;
        internal int EndIndex;
        internal bool Matched;
    }

    private readonly record struct ValidationCompositionMatchCheckpoint(
        ValidationCompositionBranchMatch[]? RentedMatches,
        int Count,
        int ReadIndex,
        int ReadEnd,
        bool LastPropertyWins,
        bool CollectViolations,
        int Depth);

    private enum AggregatePropertyLookahead : byte
    {
        NotFound,
        Found,
        LimitReached
    }

    [InlineArray(InitialCompositionMatchCapacity)]
    private struct InitialValidationCompositionMatches
    {
        private ValidationCompositionBranchMatch _element0;
    }

    private struct RetainedValidationCompositionStorage
    {
        internal ValidationCompositionBranchMatch[]? Matches;
        internal int References;
    }

    [InlineArray(InitialRetainedCompositionStorageCapacity)]
    private struct InitialRetainedValidationCompositionStorage
    {
        private RetainedValidationCompositionStorage _element0;
    }

    private ref struct ValidationCompositionMatchCache
    {
        private readonly InitialValidationCompositionMatches _initialMatches;
        private readonly InitialRetainedValidationCompositionStorage _initialRetainedStorage;
        private readonly ReadOnlySpan<byte> _source;
        private ValidationCompositionBranchMatch[]? _rentedMatches;
        private RetainedValidationCompositionStorage[]? _rentedRetainedStorage;
        private int _count;
        private int _readIndex;
        private int _readEnd;
        private int _checkpointDepth;
        private int _currentStorageCheckpointReferences;
        private int _retainedStorageCount;

        public ValidationCompositionMatchCache(ReadOnlySpan<byte> source, bool lastPropertyWins = false)
        {
            Unsafe.SkipInit(out _initialMatches);
            Unsafe.SkipInit(out _initialRetainedStorage);
            _source = source;
            _rentedMatches = null;
            _rentedRetainedStorage = null;
            _count = 0;
            _readIndex = 0;
            _readEnd = 0;
            _checkpointDepth = 0;
            _currentStorageCheckpointReferences = 0;
            _retainedStorageCount = 0;
            LastPropertyWins = lastPropertyWins;
            CollectViolations = true;
        }

        internal readonly ReadOnlySpan<byte> Source => _source;
        internal bool LastPropertyWins
        {
            get; set;
        }
        internal bool CollectViolations
        {
            get; set;
        }
        internal readonly int ReadIndex => _readIndex;
        internal readonly bool HasPendingMatches => _readIndex < _readEnd;

        internal ValidationCompositionMatchCheckpoint CaptureCheckpoint()
        {
            int depth = _checkpointDepth++;
            if (_rentedMatches is not null)
            {
                _currentStorageCheckpointReferences++;
            }

            return new ValidationCompositionMatchCheckpoint(
                _rentedMatches,
                _count,
                _readIndex,
                _readEnd,
                LastPropertyWins,
                CollectViolations,
                depth);
        }

        internal void Restore(ValidationCompositionMatchCheckpoint checkpoint)
        {
            ReleaseCheckpoint(checkpoint);
            _count = checkpoint.Count;
            _readIndex = checkpoint.ReadIndex;
            _readEnd = checkpoint.ReadEnd;
            LastPropertyWins = checkpoint.LastPropertyWins;
            CollectViolations = checkpoint.CollectViolations;
        }

        internal void DiscardCheckpoint(ValidationCompositionMatchCheckpoint checkpoint)
        {
            ReleaseCheckpoint(checkpoint);
        }

        internal int BeginBranch(int branchIndex)
        {
            EnsureCapacity();
            int matchIndex = _count++;
            if (_rentedMatches is null)
            {
                Unsafe.AsRef(in _initialMatches[matchIndex]).BranchIndex = branchIndex;
            }
            else
            {
                _rentedMatches[matchIndex].BranchIndex = branchIndex;
            }

            return matchIndex;
        }

        internal void EndBranch(int matchIndex, bool matched)
        {
            if (_rentedMatches is null)
            {
                ref ValidationCompositionBranchMatch match = ref Unsafe.AsRef(in _initialMatches[matchIndex]);
                match.Matched = matched;
                match.EndIndex = _count;
            }
            else
            {
                _rentedMatches[matchIndex].Matched = matched;
                _rentedMatches[matchIndex].EndIndex = _count;
            }
        }

        internal void BeginRead()
        {
            _readIndex = 0;
            _readEnd = _count;
        }

        internal ValidationCompositionBranchMatch ReadBranch(int expectedBranchIndex, out int matchIndex)
        {
            if ((uint)_readIndex >= (uint)_readEnd)
            {
                throw new InvalidOperationException("Cached composition matches were exhausted early.");
            }

            matchIndex = _readIndex++;
            ValidationCompositionBranchMatch match = _rentedMatches is null
                ? _initialMatches[matchIndex]
                : _rentedMatches[matchIndex];
            if (match.BranchIndex != expectedBranchIndex)
            {
                throw new InvalidOperationException(
                    $"Expected cached composition branch {expectedBranchIndex} but found {match.BranchIndex}.");
            }

            return match;
        }

        internal void SkipTo(int matchIndex)
        {
            _readIndex = matchIndex;
        }

        internal void Reset()
        {
            _count = 0;
            _readIndex = 0;
            _readEnd = 0;
        }

        internal void Dispose()
        {
            for (int index = 0; index < _retainedStorageCount; index++)
            {
                ValidationCompositionBranchMatch[]? matches = GetRetainedStorage(index).Matches;
                if (matches is not null)
                {
                    ArrayPool<ValidationCompositionBranchMatch>.Shared.Return(matches);
                }
            }

            if (_rentedMatches is not null)
            {
                ArrayPool<ValidationCompositionBranchMatch>.Shared.Return(_rentedMatches);
            }

            if (_rentedRetainedStorage is not null)
            {
                ArrayPool<RetainedValidationCompositionStorage>.Shared.Return(
                    _rentedRetainedStorage,
                    clearArray: true);
            }
        }

        private void EnsureCapacity()
        {
            int capacity = _rentedMatches?.Length ?? InitialCompositionMatchCapacity;
            if (_count < capacity)
            {
                return;
            }

            ValidationCompositionBranchMatch[] rentedMatches = ArrayPool<ValidationCompositionBranchMatch>.Shared.Rent(
                capacity * 2);
            if (_rentedMatches is null)
            {
                ReadOnlySpan<ValidationCompositionBranchMatch> initialMatches = _initialMatches;
                initialMatches.CopyTo(rentedMatches);
            }
            else
            {
                _rentedMatches.AsSpan(0, _count).CopyTo(rentedMatches);
                if (_currentStorageCheckpointReferences == 0)
                {
                    ArrayPool<ValidationCompositionBranchMatch>.Shared.Return(_rentedMatches);
                }
                else
                {
                    RetainStorage(_rentedMatches, _currentStorageCheckpointReferences);
                }
            }

            _rentedMatches = rentedMatches;
            _currentStorageCheckpointReferences = 0;
        }

        private void ReleaseCheckpoint(ValidationCompositionMatchCheckpoint checkpoint)
        {
            if (checkpoint.Depth != _checkpointDepth - 1)
            {
                throw new InvalidOperationException("Composition checkpoints must be released in stack order.");
            }

            _checkpointDepth--;
            if (checkpoint.RentedMatches is null)
            {
                return;
            }

            if (ReferenceEquals(checkpoint.RentedMatches, _rentedMatches))
            {
                _currentStorageCheckpointReferences--;
                return;
            }

            for (int index = 0; index < _retainedStorageCount; index++)
            {
                ref RetainedValidationCompositionStorage retained = ref GetRetainedStorage(index);
                if (!ReferenceEquals(retained.Matches, checkpoint.RentedMatches))
                {
                    continue;
                }

                if (--retained.References != 0)
                {
                    return;
                }

                ArrayPool<ValidationCompositionBranchMatch>.Shared.Return(checkpoint.RentedMatches);
                int lastIndex = --_retainedStorageCount;
                if (index != lastIndex)
                {
                    retained = GetRetainedStorage(lastIndex);
                }

                GetRetainedStorage(lastIndex) = default;
                return;
            }

            throw new InvalidOperationException("Composition checkpoint storage ownership was lost.");
        }

        private void RetainStorage(ValidationCompositionBranchMatch[] matches, int references)
        {
            EnsureRetainedStorageCapacity();
            GetRetainedStorage(_retainedStorageCount++) = new RetainedValidationCompositionStorage
            {
                Matches = matches,
                References = references
            };
        }

        private void EnsureRetainedStorageCapacity()
        {
            int capacity = _rentedRetainedStorage?.Length ?? InitialRetainedCompositionStorageCapacity;
            if (_retainedStorageCount < capacity)
            {
                return;
            }

            RetainedValidationCompositionStorage[] storage = ArrayPool<RetainedValidationCompositionStorage>.Shared.Rent(capacity * 2);
            for (int index = 0; index < _retainedStorageCount; index++)
            {
                storage[index] = GetRetainedStorage(index);
            }

            if (_rentedRetainedStorage is not null)
            {
                ArrayPool<RetainedValidationCompositionStorage>.Shared.Return(
                    _rentedRetainedStorage,
                    clearArray: true);
            }

            _rentedRetainedStorage = storage;
        }

        private ref RetainedValidationCompositionStorage GetRetainedStorage(int index)
        {
            return ref
            _rentedRetainedStorage is null
                ? ref Unsafe.AsRef(in _initialRetainedStorage[index])
                : ref _rentedRetainedStorage[index];
        }
    }

    private static bool Fail(
        int? schemaId,
        string keyword,
        scoped ref JsonPathBuilder path,
        out JsonSchemaValidationException? failure)
    {
        if (schemaId is null)
        {
            failure = null;
            return false;
        }

        string jsonPath = path.ToString();
        failure = new JsonSchemaValidationException(
            schemaId.Value,
            keyword,
            jsonPath,
            $"JSON Schema validation failed for schema ID {schemaId.Value} at '{jsonPath}' (keyword '{keyword}').");
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFailure(int schemaId, string keyword, string path, Exception? innerException)
    {
        throw new JsonSchemaValidationException(
            schemaId,
            keyword,
            path,
            $"JSON Schema validation failed for schema ID {schemaId} at '{path}' (keyword '{keyword}').",
            innerException);
    }
}

internal sealed class SchemaCompiler : IDisposable
{
    private const int MaxRequiredProperties = 4_096;

    private static readonly HashSet<string> s_unsupportedAssertions = new(StringComparer.Ordinal)
    {
        "not", "if", "then", "else", "contains", "minContains",
        "maxContains", "uniqueItems", "pattern", "patternProperties", "propertyNames",
        "additionalItems", "dependentSchemas", "dependentRequired", "dependencies", "unevaluatedItems",
        "unevaluatedProperties", "enum", "const"
    };

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly StreamingJsonSchemaValidatorOptions _options;
    private readonly List<JsonDocument> _documents = [];
    private readonly Dictionary<string, SchemaResource> _resourcesByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SchemaAnchor> _anchorsByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _dynamicAnchorCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recursiveAnchorResources = new(StringComparer.Ordinal);
    private readonly Dictionary<NodeKey, CompiledSchemaNode> _compiledNodes = [];
    private readonly List<CompiledSchemaNode> _compiledNodeList = [];
    private readonly Dictionary<string, int> _validationMemberIndexes = new(StringComparer.Ordinal);
    private readonly List<byte[][]> _validationMemberPaths = [];
    private readonly Dictionary<ValidationCelEqualityOperands, int> _validationEqualityIndexes = [];
    private int _nextDocumentId;

    internal SchemaCompiler(
        ISchemaRegistryClient schemaRegistry,
        StreamingJsonSchemaValidatorOptions options)
    {
        _schemaRegistry = schemaRegistry;
        _options = options;
    }

    internal string? ValidationRulesDeclarationError
    {
        get; private set;
    }

    internal CompiledSchemaNode Compile(RegistrySchema schema, Uri retrievalUri)
    {
        SchemaDocument root = AddDocument(schema, retrievalUri);
        var visited = new HashSet<SchemaReferenceKey>();
        RegisterReferences(root, schema, visited);
        CompiledSchemaNode compiled = CompileNode(
            root,
            root.Document.RootElement,
            string.Empty,
            root.EffectiveBaseUri,
            GetDialect(root.Document.RootElement, SchemaDialect.Draft7),
            0,
            baseUriIsResolved: true);
        AssignValidationRuleMemberTables();
        return compiled;
    }

    public void Dispose()
    {
        for (int i = 0; i < _documents.Count; i++)
        {
            _documents[i].Dispose();
        }
    }

    private SchemaDocument AddDocument(RegistrySchema schema, Uri retrievalUri)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                schema.SchemaString,
                new JsonDocumentOptions { MaxDepth = _options.MaxSchemaDocumentDepth });
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Registered JSON Schema is not valid JSON.", exception);
        }

        _documents.Add(document);
        Uri effectiveBaseUri = GetEffectiveBaseUri(document.RootElement, retrievalUri);
        var schemaDocument = new SchemaDocument(_nextDocumentId++, document, effectiveBaseUri);
        SchemaDialect dialect = GetDialect(document.RootElement, SchemaDialect.Draft7);
        var root = new SchemaResource(
            schemaDocument,
            document.RootElement,
            string.Empty,
            effectiveBaseUri,
            dialect);
        _resourcesByUri[WithoutFragment(retrievalUri).AbsoluteUri] = root;
        IndexSchemaResources(schemaDocument, document.RootElement, string.Empty, retrievalUri, dialect);
        return schemaDocument;
    }

    private void RegisterReferences(
        SchemaDocument parent,
        RegistrySchema schema,
        HashSet<SchemaReferenceKey> visited)
    {
        IReadOnlyList<SchemaReference>? references = schema.References;
        if (references is null)
        {
            return;
        }

        for (int i = 0; i < references.Count; i++)
        {
            SchemaReference reference = references[i];
            Uri referenceUri = ResolveUri(parent.EffectiveBaseUri, reference.Name);
            var key = new SchemaReferenceKey(reference.Subject, reference.Version, referenceUri.AbsoluteUri);
            if (!visited.Add(key))
            {
                continue;
            }

            RegisteredSchema registered = ResolveReference(reference);
            if (registered.Schema.SchemaType != SchemaType.Json)
            {
                throw new InvalidOperationException(
                    $"JSON Schema reference '{reference.Name}' resolved to {registered.Schema.SchemaType}.");
            }

            SchemaDocument child = AddDocument(registered.Schema, referenceUri);
            RegisterReferences(child, registered.Schema, visited);
        }
    }

    private RegisteredSchema ResolveReference(SchemaReference reference)
    {
        using var timeoutSource = new CancellationTokenSource(_options.ReferenceResolutionTimeout);
        try
        {
            return _schemaRegistry.GetSchemaBySubjectAsync(
                    reference.Subject,
                    reference.Version.ToString(CultureInfo.InvariantCulture),
                    timeoutSource.Token)
                .WaitAsync(timeoutSource.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException exception) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"JSON Schema reference '{reference.Name}' resolution timed out.",
                exception);
        }
    }

    private void IndexSchemaResources(
        SchemaDocument document,
        JsonElement schema,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect)
    {
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        bool declaresResource = schema.TryGetProperty("$id", out _);
        baseUri = GetEffectiveBaseUri(schema, baseUri);
        dialect = GetDialect(schema, dialect);
        if (pointer.Length == 0 || declaresResource)
        {
            _resourcesByUri[WithoutFragment(baseUri).AbsoluteUri] = new SchemaResource(
                document,
                schema,
                pointer,
                baseUri,
                dialect);
        }

        IndexAnchors(document, schema, pointer, baseUri, dialect);
        IndexSchemaMap(document, schema, "$defs", pointer, baseUri, dialect);
        IndexSchemaMap(document, schema, "definitions", pointer, baseUri, dialect);
        IndexSchemaMap(document, schema, "properties", pointer, baseUri, dialect);
        IndexSchemaMap(document, schema, "patternProperties", pointer, baseUri, dialect);
        IndexSchemaMap(document, schema, "dependentSchemas", pointer, baseUri, dialect);

        IndexSchemaValue(document, schema, "additionalProperties", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "unevaluatedProperties", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "propertyNames", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "contains", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "not", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "if", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "then", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "else", pointer, baseUri, dialect);
        IndexSchemaValue(document, schema, "items", pointer, baseUri, dialect);

        IndexSchemaArray(document, schema, "prefixItems", pointer, baseUri, dialect);
        IndexSchemaArray(document, schema, "allOf", pointer, baseUri, dialect);
        IndexSchemaArray(document, schema, "anyOf", pointer, baseUri, dialect);
        IndexSchemaArray(document, schema, "oneOf", pointer, baseUri, dialect);
    }

    private void IndexAnchors(
        SchemaDocument document,
        JsonElement schema,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect)
    {
        if (dialect == SchemaDialect.Draft7)
        {
            return;
        }

        var target = new ReferenceTarget(document, schema, pointer, baseUri, dialect);
        if (schema.TryGetProperty("$anchor", out JsonElement anchor))
        {
            AddAnchor(target, "$anchor", anchor, isDynamic: false);
        }

        // Dynamic anchors are counted per distinct resource URI, so a document registered under two
        // reference names still counts once when deciding whether a dynamic reference is static.
        if (dialect == SchemaDialect.Draft202012 &&
            schema.TryGetProperty("$dynamicAnchor", out JsonElement dynamicAnchor))
        {
            AddAnchor(target, "$dynamicAnchor", dynamicAnchor, isDynamic: true);
        }

        if (dialect == SchemaDialect.Draft201909 &&
            schema.TryGetProperty("$recursiveAnchor", out JsonElement recursiveAnchor) &&
            recursiveAnchor.ValueKind == JsonValueKind.True)
        {
            _recursiveAnchorResources.Add(WithoutFragment(baseUri).AbsoluteUri);
        }
    }

    private void AddAnchor(ReferenceTarget target, string keyword, JsonElement anchor, bool isDynamic)
    {
        string name = anchor.GetString()
            ?? throw new InvalidOperationException($"JSON Schema {keyword} must be a string.");
        string key = WithoutFragment(target.BaseUri).AbsoluteUri + "#" + name;
        bool exists = _anchorsByUri.TryGetValue(key, out SchemaAnchor existing);
        if (!exists)
        {
            existing = new SchemaAnchor(target, false);
        }

        if (isDynamic && !existing.IsDynamic)
        {
            _dynamicAnchorCounts[name] = _dynamicAnchorCounts.GetValueOrDefault(name) + 1;
        }

        _anchorsByUri[key] = existing with
        {
            IsDynamic = existing.IsDynamic || isDynamic
        };
    }

    private void IndexSchemaMap(
        SchemaDocument document,
        JsonElement schema,
        string keyword,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect)
    {
        if (!schema.TryGetProperty(keyword, out JsonElement map) || map.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string mapPointer = AppendPointer(pointer, keyword);
        foreach (JsonProperty property in map.EnumerateObject())
        {
            IndexSchemaResources(
                document,
                property.Value,
                AppendPointer(mapPointer, property.Name),
                baseUri,
                dialect);
        }
    }

    private void IndexSchemaValue(
        SchemaDocument document,
        JsonElement schema,
        string keyword,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect)
    {
        if (!schema.TryGetProperty(keyword, out JsonElement value))
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            IndexSchemaArray(document, schema, keyword, pointer, baseUri, dialect);
            return;
        }

        IndexSchemaResources(document, value, AppendPointer(pointer, keyword), baseUri, dialect);
    }

    private void IndexSchemaArray(
        SchemaDocument document,
        JsonElement schema,
        string keyword,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect)
    {
        if (!schema.TryGetProperty(keyword, out JsonElement values) || values.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        string arrayPointer = AppendPointer(pointer, keyword);
        int index = 0;
        foreach (JsonElement value in values.EnumerateArray())
        {
            IndexSchemaResources(
                document,
                value,
                AppendPointer(arrayPointer, index.ToString(CultureInfo.InvariantCulture)),
                baseUri,
                dialect);
            index++;
        }
    }

    private CompiledSchemaNode CompileNode(
        SchemaDocument document,
        JsonElement schema,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect,
        int depth,
        bool baseUriIsResolved = false)
    {
        if (depth > _options.MaxSchemaDepth)
        {
            throw new InvalidOperationException($"JSON Schema exceeds maximum depth {_options.MaxSchemaDepth}.");
        }

        var key = new NodeKey(document.Id, pointer);
        if (_compiledNodes.TryGetValue(key, out CompiledSchemaNode? existing))
        {
            return existing;
        }

        var node = new CompiledSchemaNode
        {
            CompilationIndex = _compiledNodeList.Count
        };
        _compiledNodes.Add(key, node);
        _compiledNodeList.Add(node);

        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            node.IsFalse = schema.ValueKind == JsonValueKind.False;
            return node;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"JSON Schema at '{pointer}' must be an object or boolean.");
        }

        // Indexed reference targets and the document root already include this node's $id.
        // Structural children still inherit their parent's base and must resolve their own $id.
        if (!baseUriIsResolved)
        {
            baseUri = GetEffectiveBaseUri(schema, baseUri);
        }

        dialect = GetDialect(schema, dialect);
        if (schema.TryGetProperty("$ref", out JsonElement referenceElement))
        {
            string referenceText = referenceElement.GetString()
                ?? throw new InvalidOperationException("JSON Schema $ref must be a string.");
            ReferenceTarget target = ResolveTarget(baseUri, referenceText);
            node.Reference = CompileNode(
                target.Document,
                target.Element,
                target.Pointer,
                target.BaseUri,
                target.Dialect,
                depth + 1,
                baseUriIsResolved: true);

            if (dialect == SchemaDialect.Draft7)
            {
                node.ContainsCompositionTraversal = true;
                return node;
            }
        }

        node.ValidationRules = CompileValidationRules(
            schema,
            out int[] validationRuleMemberIndexes,
            out bool validationRulesUseSize,
            out bool validationRulesUseCachedEquality);
        node.ValidationRuleMemberIndexes = validationRuleMemberIndexes;
        node.ValidationRulesUseSize = validationRulesUseSize;
        node.ValidationRulesUseCachedEquality = validationRulesUseCachedEquality;

        node.Types = ParseTypes(schema);
        node.MinProperties = GetNonNegativeInt32(schema, "minProperties", 0);
        node.MaxProperties = GetNonNegativeInt32(schema, "maxProperties", int.MaxValue);
        node.MinItems = GetNonNegativeInt32(schema, "minItems", 0);
        node.MaxItems = GetNonNegativeInt32(schema, "maxItems", int.MaxValue);
        node.MinLength = GetNonNegativeInt32(schema, "minLength", 0);
        node.MaxLength = GetNonNegativeInt32(schema, "maxLength", int.MaxValue);
        ParseNumericAssertions(schema, node);
        node.AllOf = CompileSchemaArray(document, schema, "allOf", pointer, baseUri, dialect, depth);
        if (dialect == SchemaDialect.Draft202012)
        {
            AttachDynamicReference(node, CompileDynamicReference(schema, baseUri, depth));
        }
        else if (dialect == SchemaDialect.Draft201909)
        {
            AttachDynamicReference(node, CompileRecursiveReference(schema, baseUri, depth));
        }

        node.HasAnyOf = schema.TryGetProperty("anyOf", out _);
        node.AnyOf = CompileSchemaArray(document, schema, "anyOf", pointer, baseUri, dialect, depth);
        node.HasOneOf = schema.TryGetProperty("oneOf", out _);
        node.OneOf = CompileSchemaArray(document, schema, "oneOf", pointer, baseUri, dialect, depth);
        CompileObjectKeywords(document, schema, pointer, baseUri, dialect, depth, node);
        CompileArrayKeywords(document, schema, pointer, baseUri, dialect, depth, node);
        RejectUnsupportedAssertions(schema, pointer);
        node.HasLocalAssertions = HasLocalAssertions(node);
        node.HasLocalValidationTraversal = node.ValidationRules.Length != 0 ||
            node.AllOf.Length != 0 || node.HasAnyOf || node.HasOneOf ||
            node.Properties is not null || node.AdditionalProperties is not null ||
            node.Items is not null || node.PrefixItems.Length != 0;
        node.AnyOfRequiresCompositionMatchCache = ContainsCompositionTraversal(node.AnyOf);
        node.OneOfRequiresCompositionMatchCache = ContainsCompositionTraversal(node.OneOf);
        node.ContainsCompositionTraversal = node.Reference is not null ||
            node.HasAnyOf || node.HasOneOf ||
            ContainsCompositionTraversal(node.AllOf) ||
            node.Properties?.ContainsCompositionTraversal == true ||
            node.AdditionalProperties?.ContainsCompositionTraversal == true ||
            node.Items?.ContainsCompositionTraversal == true ||
            ContainsCompositionTraversal(node.PrefixItems);
        return node;
    }

    private static void AttachDynamicReference(CompiledSchemaNode node, CompiledSchemaNode? reference)
    {
        if (reference is null)
        {
            return;
        }

        if (node.Reference is null)
        {
            node.Reference = reference;
        }
        else
        {
            node.AllOf = [.. node.AllOf, reference];
        }
    }

    // The validator compiles a static graph, so $dynamicRef is supported only when it cannot resolve
    // through the dynamic scope: its initial target is not a $dynamicAnchor, or no other resource
    // declares a $dynamicAnchor with the same name. Then it behaves exactly like $ref.
    private CompiledSchemaNode? CompileDynamicReference(JsonElement schema, Uri baseUri, int depth)
    {
        if (!schema.TryGetProperty("$dynamicRef", out JsonElement referenceElement))
        {
            return null;
        }

        string referenceText = referenceElement.GetString()
            ?? throw new InvalidOperationException("JSON Schema $dynamicRef must be a string.");
        ReferenceTarget target = ResolveTarget(baseUri, referenceText, out bool isDynamicAnchor);
        if (isDynamicAnchor)
        {
            string name = Uri.UnescapeDataString(ResolveUri(baseUri, referenceText).Fragment)[1..];
            if (_dynamicAnchorCounts[name] > 1)
            {
                throw new NotSupportedException(
                    $"JSON Schema $dynamicRef '{referenceText}' resolves through the dynamic scope because more than one resource declares $dynamicAnchor '{name}'.");
            }
        }

        return CompileNode(target.Document, target.Element, target.Pointer, target.BaseUri, target.Dialect, depth + 1,
            baseUriIsResolved: true);
    }

    // 2019-09 $recursiveRef has the same static rule: it is a plain $ref to the current resource
    // root unless that root sets $recursiveAnchor and another resource also sets it.
    private CompiledSchemaNode? CompileRecursiveReference(JsonElement schema, Uri baseUri, int depth)
    {
        if (!schema.TryGetProperty("$recursiveRef", out JsonElement referenceElement))
        {
            return null;
        }

        string referenceText = referenceElement.GetString()
            ?? throw new InvalidOperationException("JSON Schema $recursiveRef must be a string.");
        if (referenceText != "#")
        {
            throw new NotSupportedException($"JSON Schema $recursiveRef '{referenceText}' is not supported; only '#' is defined.");
        }

        ReferenceTarget target = ResolveTarget(baseUri, referenceText);
        if (_recursiveAnchorResources.Count > 1 &&
            target.Element.TryGetProperty("$recursiveAnchor", out JsonElement recursiveAnchor) &&
            recursiveAnchor.ValueKind == JsonValueKind.True)
        {
            throw new NotSupportedException(
                "JSON Schema $recursiveRef resolves through the dynamic scope because more than one resource sets $recursiveAnchor.");
        }

        return CompileNode(target.Document, target.Element, target.Pointer, target.BaseUri, target.Dialect, depth + 1,
            baseUriIsResolved: true);
    }

    private static bool ContainsCompositionTraversal(CompiledSchemaNode[] nodes)
    {
        for (int index = 0; index < nodes.Length; index++)
        {
            if (nodes[index].ContainsCompositionTraversal)
            {
                return true;
            }
        }

        return false;
    }

    private CompiledSchemaNode[] CompileSchemaArray(
        SchemaDocument document,
        JsonElement schema,
        string keyword,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect,
        int depth)
    {
        if (!schema.TryGetProperty(keyword, out JsonElement elements))
        {
            return [];
        }

        if (elements.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"JSON Schema '{keyword}' at '{pointer}' must be an array.");
        }

        var compiled = new List<CompiledSchemaNode>();
        int index = 0;
        foreach (JsonElement element in elements.EnumerateArray())
        {
            compiled.Add(CompileNode(
                document,
                element,
                AppendPointer(AppendPointer(pointer, keyword), index.ToString(CultureInfo.InvariantCulture)),
                baseUri,
                dialect,
                depth + 1));
            index++;
        }

        return [.. compiled];
    }

    private CompiledValidationRule[] CompileValidationRules(
        JsonElement schema,
        out int[] memberIndexes,
        out bool usesSize,
        out bool usesCachedEquality)
    {
        memberIndexes = [];
        usesSize = false;
        usesCachedEquality = false;
        if (!schema.TryGetProperty("confluent:rules", out JsonElement rules))
        {
            return [];
        }

        if (rules.ValueKind != JsonValueKind.Array)
        {
            ValidationRulesDeclarationError ??= "JSON Schema 'confluent:rules' must be an array.";
            return [];
        }

        foreach (JsonElement element in rules.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                ValidationRulesDeclarationError ??=
                    "JSON Schema 'confluent:rules' entries must be objects.";
                return [];
            }
        }

        var compiled = new List<CompiledValidationRule>();
        var usedMemberIndexes = new HashSet<int>();
        foreach (JsonElement element in rules.EnumerateArray())
        {
            var rule = new ValidationRule
            {
                Name = GetOptionalString(element, "name"),
                Doc = GetOptionalString(element, "doc"),
                Expr = GetOptionalString(element, "expr"),
                Sql = GetOptionalString(element, "sql")
            };
            var compiledRule = CompiledValidationRule.Compile(
                rule,
                _validationMemberIndexes,
                _validationMemberPaths,
                usedMemberIndexes,
                equalityIndexes: _validationEqualityIndexes);
            usesSize |= compiledRule.UsesSize;
            usesCachedEquality |= compiledRule.UsesCachedEquality;
            compiled.Add(compiledRule);
        }

        if (usedMemberIndexes.Count != 0)
        {
            memberIndexes = [.. usedMemberIndexes];
            Array.Sort(memberIndexes);
        }

        return [.. compiled];

        static string? GetOptionalString(JsonElement owner, string name)
        {
            return owner.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
    }

    private void AssignValidationRuleMemberTables()
    {
        int[] parents = CreateValidationMemberParents();
        UnionValidationMemberNodes(parents);
        Dictionary<int, HashSet<int>> membersByRoot = CollectValidationMembers(parents, out Dictionary<int, int> memberNodeCounts);
        Dictionary<int, ValidationCelMemberTable> tablesByRoot = CreateValidationMemberTables(membersByRoot);
        int[] sizeNodeCounts = CountValidationSizeNodes(parents);
        ApplyValidationMemberTables(parents, memberNodeCounts, tablesByRoot, sizeNodeCounts);
    }

    private int[] CreateValidationMemberParents()
    {
        int[] parents = new int[_compiledNodeList.Count];
        for (int index = 0; index < parents.Length; index++)
        {
            parents[index] = index;
        }

        return parents;
    }

    private void UnionValidationMemberNodes(int[] parents)
    {
        for (int index = 0; index < _compiledNodeList.Count; index++)
        {
            CompiledSchemaNode node = _compiledNodeList[index];
            UnionValidationMemberNode(parents, index, node.Reference);
            UnionValidationMemberNodes(parents, index, node.AllOf);
            UnionValidationMemberNodes(parents, index, node.AnyOf);
            UnionValidationMemberNodes(parents, index, node.OneOf);
        }
    }

    private static void UnionValidationMemberNode(
        int[] parents,
        int index,
        CompiledSchemaNode? other)
    {
        if (other is not null)
        {
            UnionValidationMemberIndexes(parents, index, other.CompilationIndex);
        }
    }

    private static void UnionValidationMemberNodes(
        int[] parents,
        int index,
        CompiledSchemaNode[] others)
    {
        for (int otherIndex = 0; otherIndex < others.Length; otherIndex++)
        {
            UnionValidationMemberIndexes(parents, index, others[otherIndex].CompilationIndex);
        }
    }

    private Dictionary<int, HashSet<int>> CollectValidationMembers(
        int[] parents,
        out Dictionary<int, int> memberNodeCounts)
    {
        var membersByRoot = new Dictionary<int, HashSet<int>>();
        memberNodeCounts = new Dictionary<int, int>();
        for (int index = 0; index < _compiledNodeList.Count; index++)
        {
            int[] localMembers = _compiledNodeList[index].ValidationRuleMemberIndexes;
            if (localMembers.Length == 0)
            {
                continue;
            }

            int root = FindValidationMemberRoot(parents, index);
            if (!membersByRoot.TryGetValue(root, out HashSet<int>? groupMembers))
            {
                membersByRoot.Add(root, groupMembers = []);
            }

            groupMembers.UnionWith(localMembers);
            memberNodeCounts[root] = memberNodeCounts.GetValueOrDefault(root) + 1;
        }

        return membersByRoot;
    }

    private Dictionary<int, ValidationCelMemberTable> CreateValidationMemberTables(
        Dictionary<int, HashSet<int>> membersByRoot)
    {
        var tablesByRoot = new Dictionary<int, ValidationCelMemberTable>(membersByRoot.Count);
        foreach ((int root, HashSet<int> members) in membersByRoot)
        {
            int[] indexes = members.ToArray();
            Array.Sort(indexes);
            tablesByRoot.Add(
                root,
                new ValidationCelMemberTable(
                    _validationMemberPaths,
                    indexes,
                    _validationMemberPaths.Count));
        }

        return tablesByRoot;
    }

    private int[] CountValidationSizeNodes(int[] parents)
    {
        int[] counts = new int[parents.Length];
        for (int index = 0; index < _compiledNodeList.Count; index++)
        {
            if (_compiledNodeList[index].ValidationRulesUseSize)
            {
                counts[FindValidationMemberRoot(parents, index)]++;
            }
        }

        return counts;
    }

    private void ApplyValidationMemberTables(
        int[] parents,
        Dictionary<int, int> memberNodeCounts,
        Dictionary<int, ValidationCelMemberTable> tablesByRoot,
        int[] sizeNodeCounts)
    {
        for (int index = 0; index < _compiledNodeList.Count; index++)
        {
            CompiledSchemaNode node = _compiledNodeList[index];
            int root = FindValidationMemberRoot(parents, index);
            if (node.ValidationRuleMemberIndexes.Length != 0 &&
                tablesByRoot.TryGetValue(root, out ValidationCelMemberTable? table))
            {
                node.ValidationRuleMembers = table;
                node.SharesValidationRuleMembers = memberNodeCounts[root] > 1;
                node.ValidationRuleMemberGroupId = root + 1;
            }

            node.SharesValidationRuleSizes = sizeNodeCounts[root] > 1;
            node.ValidationRuleMemberIndexes = [];
        }
    }

    private static int FindValidationMemberRoot(int[] parents, int index)
    {
        int root = index;
        while (parents[root] != root)
        {
            root = parents[root];
        }

        while (parents[index] != index)
        {
            int parent = parents[index];
            parents[index] = root;
            index = parent;
        }

        return root;
    }

    private static void UnionValidationMemberIndexes(int[] parents, int left, int right)
    {
        int leftRoot = FindValidationMemberRoot(parents, left);
        int rightRoot = FindValidationMemberRoot(parents, right);
        if (leftRoot != rightRoot)
        {
            parents[rightRoot] = leftRoot;
        }
    }

    private void CompileObjectKeywords(
        SchemaDocument document,
        JsonElement schema,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect,
        int depth,
        CompiledSchemaNode node)
    {
        HashSet<string>? required = null;
        if (schema.TryGetProperty("required", out JsonElement requiredElement))
        {
            if (requiredElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"JSON Schema 'required' at '{pointer}' must be an array.");
            }

            required = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement item in requiredElement.EnumerateArray())
            {
                string name = item.GetString()
                    ?? throw new InvalidOperationException("JSON Schema required names must be strings.");
                if (!required.Add(name))
                {
                    throw new InvalidOperationException($"JSON Schema required name '{name}' is duplicated.");
                }

                if (required.Count > MaxRequiredProperties)
                {
                    throw new NotSupportedException(
                        $"JSON Schema has more than {MaxRequiredProperties} required properties.");
                }
            }
        }

        var entries = new List<CompiledProperty>();
        if (schema.TryGetProperty("properties", out JsonElement propertiesElement))
        {
            if (propertiesElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"JSON Schema 'properties' at '{pointer}' must be an object.");
            }

            foreach (JsonProperty property in propertiesElement.EnumerateObject())
            {
                string propertyPointer = AppendPointer(AppendPointer(pointer, "properties"), property.Name);
                entries.Add(new CompiledProperty(
                    property.Name,
                    CompileNode(document, property.Value, propertyPointer, baseUri, dialect, depth + 1)));
            }
        }

        if (required is not null)
        {
            foreach (string name in required)
            {
                bool found = false;
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Name == name)
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    entries.Add(new CompiledProperty(name, null, isDeclared: false));
                }
            }

            int requiredIndex = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (required.Contains(entries[i].Name))
                {
                    entries[i].RequiredIndex = requiredIndex++;
                }
            }

            node.RequiredCount = requiredIndex;
        }

        if (entries.Count != 0)
        {
            node.Properties = new CompiledPropertyTable(entries);
        }

        if (!schema.TryGetProperty("additionalProperties", out JsonElement additionalProperties))
        {
            return;
        }

        if (additionalProperties.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            node.AllowsAdditionalProperties = additionalProperties.ValueKind == JsonValueKind.True;
            return;
        }

        node.AdditionalProperties = CompileNode(
            document,
            additionalProperties,
            AppendPointer(pointer, "additionalProperties"),
            baseUri,
            dialect,
            depth + 1);
    }

    private void CompileArrayKeywords(
        SchemaDocument document,
        JsonElement schema,
        string pointer,
        Uri baseUri,
        SchemaDialect dialect,
        int depth,
        CompiledSchemaNode node)
    {
        bool hasPrefixItems = schema.TryGetProperty("prefixItems", out JsonElement prefixItems);
        bool hasItems = schema.TryGetProperty("items", out JsonElement items);
        // Draft 2019-09 is always declared explicitly and defines no 'prefixItems', so the keyword is
        // ignored there. Elsewhere the mix is ambiguous (an undeclared schema defaults to draft 7).
        if (hasPrefixItems && hasItems && items.ValueKind == JsonValueKind.Array &&
            dialect != SchemaDialect.Draft201909)
        {
            throw new NotSupportedException(
                $"JSON Schema at '{pointer}' cannot combine 'prefixItems' with array-form 'items'.");
        }

        if (hasPrefixItems && dialect == SchemaDialect.Draft202012)
        {
            if (prefixItems.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"JSON Schema 'prefixItems' at '{pointer}' must be an array.");
            }

            var prefixNodes = new CompiledSchemaNode[prefixItems.GetArrayLength()];
            int index = 0;
            foreach (JsonElement item in prefixItems.EnumerateArray())
            {
                prefixNodes[index] = CompileNode(
                    document,
                    item,
                    AppendPointer(AppendPointer(pointer, "prefixItems"), index.ToString(CultureInfo.InvariantCulture)),
                    baseUri,
                    dialect,
                    depth + 1);
                index++;
            }

            node.PrefixItems = prefixNodes;
        }

        if (hasItems)
        {
            if (items.ValueKind == JsonValueKind.Array)
            {
                if (dialect == SchemaDialect.Draft202012)
                {
                    throw new InvalidOperationException(
                        $"JSON Schema array-form 'items' at '{pointer}' is not valid in draft 2020-12.");
                }

                var itemNodes = new CompiledSchemaNode[items.GetArrayLength()];
                int index = 0;
                foreach (JsonElement item in items.EnumerateArray())
                {
                    itemNodes[index] = CompileNode(
                        document,
                        item,
                        AppendPointer(AppendPointer(pointer, "items"), index.ToString(CultureInfo.InvariantCulture)),
                        baseUri,
                        dialect,
                        depth + 1);
                    index++;
                }

                node.PrefixItems = itemNodes;
            }
            else
            {
                node.Items = CompileNode(document, items, AppendPointer(pointer, "items"), baseUri, dialect, depth + 1);
            }
        }
    }

    private ReferenceTarget ResolveTarget(Uri baseUri, string reference)
    {
        return ResolveTarget(baseUri, reference, out _);
    }

    private ReferenceTarget ResolveTarget(Uri baseUri, string reference, out bool isDynamicAnchor)
    {
        isDynamicAnchor = false;
        Uri targetUri = ResolveUri(baseUri, reference);
        if (!_resourcesByUri.TryGetValue(WithoutFragment(targetUri).AbsoluteUri, out SchemaResource resource))
        {
            throw new InvalidOperationException($"JSON Schema reference '{reference}' was not registered.");
        }

        string pointer = Uri.UnescapeDataString(targetUri.Fragment);
        if (pointer.Length == 0)
        {
            return new ReferenceTarget(
                resource.Document,
                resource.Element,
                resource.Pointer,
                resource.BaseUri,
                resource.Dialect);
        }

        if (pointer[0] != '#')
        {
            throw new InvalidOperationException($"JSON Schema reference '{reference}' has an invalid fragment.");
        }

        pointer = pointer[1..];
        if (pointer.Length == 0)
        {
            return new ReferenceTarget(
                resource.Document,
                resource.Element,
                resource.Pointer,
                resource.BaseUri,
                resource.Dialect);
        }

        if (pointer[0] != '/')
        {
            if (resource.Dialect == SchemaDialect.Draft7 ||
                !_anchorsByUri.TryGetValue(WithoutFragment(resource.BaseUri).AbsoluteUri + "#" + pointer, out SchemaAnchor anchor))
            {
                throw new NotSupportedException($"JSON Schema anchor reference '{reference}' is not supported.");
            }

            isDynamicAnchor = anchor.IsDynamic;
            return anchor.Target;
        }

        JsonElement current = resource.Element;
        Uri currentBase = resource.BaseUri;
        SchemaDialect currentDialect = resource.Dialect;
        string absolutePointer = resource.Pointer;
        int position = 1;
        while (position <= pointer.Length)
        {
            int separator = pointer.IndexOf('/', position);
            int end = separator < 0 ? pointer.Length : separator;
            string segment = pointer[position..end]
                .Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object)
            {
                if (!current.TryGetProperty(segment, out current))
                {
                    throw new InvalidOperationException($"JSON Schema reference '{reference}' was not found.");
                }
            }
            else if (current.ValueKind == JsonValueKind.Array &&
                     int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                     index >= 0 && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                throw new InvalidOperationException($"JSON Schema reference '{reference}' was not found.");
            }

            currentBase = GetEffectiveBaseUri(current, currentBase);
            currentDialect = GetDialect(current, currentDialect);
            absolutePointer = AppendPointer(absolutePointer, segment);
            if (separator < 0)
            {
                break;
            }

            position = separator + 1;
        }

        return new ReferenceTarget(resource.Document, current, absolutePointer, currentBase, currentDialect);
    }

    private static JsonSchemaType ParseTypes(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out JsonElement typeElement))
        {
            return JsonSchemaType.Any;
        }

        if (typeElement.ValueKind == JsonValueKind.String)
        {
            return ParseType(typeElement.GetString()!);
        }

        if (typeElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("JSON Schema 'type' must be a string or array.");
        }

        JsonSchemaType types = JsonSchemaType.None;
        foreach (JsonElement item in typeElement.EnumerateArray())
        {
            types |= ParseType(item.GetString() ?? throw new InvalidOperationException("JSON Schema types must be strings."));
        }

        return types;
    }

    private static JsonSchemaType ParseType(string type)
    {
        return type switch
        {
            "object" => JsonSchemaType.Object,
            "array" => JsonSchemaType.Array,
            "string" => JsonSchemaType.String,
            "number" => JsonSchemaType.Number,
            "integer" => JsonSchemaType.Integer,
            "boolean" => JsonSchemaType.Boolean,
            "null" => JsonSchemaType.Null,
            _ => throw new InvalidOperationException($"Unknown JSON Schema type '{type}'.")
        };
    }

    private static void ParseNumericAssertions(JsonElement schema, CompiledSchemaNode node)
    {
        if (schema.TryGetProperty("minimum", out JsonElement minimum))
        {
            SetMinimum(node, CompiledJsonNumber.Parse(minimum), exclusive: false);
        }

        if (schema.TryGetProperty("maximum", out JsonElement maximum))
        {
            SetMaximum(node, CompiledJsonNumber.Parse(maximum), exclusive: false);
        }

        if (schema.TryGetProperty("exclusiveMinimum", out JsonElement exclusiveMinimum))
        {
            if (exclusiveMinimum.ValueKind == JsonValueKind.Number)
            {
                SetMinimum(node, CompiledJsonNumber.Parse(exclusiveMinimum), exclusive: true);
            }
            else if (exclusiveMinimum.ValueKind == JsonValueKind.True && node.Minimum is not null)
            {
                node.ExclusiveMinimum = true;
            }
        }

        if (schema.TryGetProperty("exclusiveMaximum", out JsonElement exclusiveMaximum))
        {
            if (exclusiveMaximum.ValueKind == JsonValueKind.Number)
            {
                SetMaximum(node, CompiledJsonNumber.Parse(exclusiveMaximum), exclusive: true);
            }
            else if (exclusiveMaximum.ValueKind == JsonValueKind.True && node.Maximum is not null)
            {
                node.ExclusiveMaximum = true;
            }
        }

        if (schema.TryGetProperty("multipleOf", out JsonElement multipleOf))
        {
            var compiled = CompiledJsonNumber.Parse(multipleOf, requireCoefficient: true);
            if (compiled.Sign <= 0)
            {
                throw new InvalidOperationException("JSON Schema 'multipleOf' must be greater than zero.");
            }

            node.MultipleOf = compiled;
        }

        node.HasNumericAssertions = node.Minimum is not null ||
            node.Maximum is not null || node.MultipleOf is not null;
    }

    private static void SetMinimum(CompiledSchemaNode node, CompiledJsonNumber candidate, bool exclusive)
    {
        if (node.Minimum is not { } current)
        {
            node.Minimum = candidate;
            node.ExclusiveMinimum = exclusive;
            return;
        }

        int comparison = candidate.CompareTo(current);
        if (comparison > 0)
        {
            node.Minimum = candidate;
            node.ExclusiveMinimum = exclusive;
        }
        else if (comparison == 0)
        {
            node.ExclusiveMinimum |= exclusive;
        }
    }

    private static void SetMaximum(CompiledSchemaNode node, CompiledJsonNumber candidate, bool exclusive)
    {
        if (node.Maximum is not { } current)
        {
            node.Maximum = candidate;
            node.ExclusiveMaximum = exclusive;
            return;
        }

        int comparison = candidate.CompareTo(current);
        if (comparison < 0)
        {
            node.Maximum = candidate;
            node.ExclusiveMaximum = exclusive;
        }
        else if (comparison == 0)
        {
            node.ExclusiveMaximum |= exclusive;
        }
    }

    private static void RejectUnsupportedAssertions(JsonElement schema, string pointer)
    {
        foreach (JsonProperty property in schema.EnumerateObject()
                     .Where(static property => s_unsupportedAssertions.Contains(property.Name)))
        {
            throw new NotSupportedException(
                $"JSON Schema assertion '{property.Name}' at '{pointer}' is not supported by the streaming validator.");
        }
    }

    private static bool HasLocalAssertions(CompiledSchemaNode node)
    {
        return node.Types != JsonSchemaType.Any ||
        node.AllOf.Length != 0 ||
        node.HasAnyOf ||
        node.HasOneOf ||
        node.Properties is not null ||
        node.RequiredCount != 0 ||
        !node.AllowsAdditionalProperties ||
        node.AdditionalProperties is not null ||
        node.Items is not null ||
        node.PrefixItems.Length != 0 ||
        node.MinProperties != 0 || node.MaxProperties != int.MaxValue ||
        node.MinItems != 0 || node.MaxItems != int.MaxValue ||
        node.MinLength != 0 || node.MaxLength != int.MaxValue ||
        node.HasNumericAssertions;
    }

    private static int GetNonNegativeInt32(JsonElement schema, string propertyName, int defaultValue)
    {
        if (!schema.TryGetProperty(propertyName, out JsonElement value))
        {
            return defaultValue;
        }

        if (!value.TryGetInt32(out int result) || result < 0)
        {
            throw new InvalidOperationException($"JSON Schema '{propertyName}' must be a non-negative integer.");
        }

        return result;
    }

    private static Uri GetEffectiveBaseUri(JsonElement schema, Uri baseUri)
    {
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$id", out JsonElement id))
        {
            string idText = id.GetString() ?? throw new InvalidOperationException("JSON Schema $id must be a string.");
            return ResolveUri(baseUri, idText);
        }

        return baseUri;
    }

    private static SchemaDialect GetDialect(JsonElement schema, SchemaDialect inherited)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("$schema", out JsonElement declaration))
        {
            return inherited;
        }

        string value = declaration.GetString()
            ?? throw new InvalidOperationException("JSON Schema $schema must be a string.");
        if (value.Contains("draft-04", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("draft-06", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("draft-07", StringComparison.OrdinalIgnoreCase))
        {
            return SchemaDialect.Draft7;
        }

        if (value.Contains("2019-09", StringComparison.OrdinalIgnoreCase))
        {
            return SchemaDialect.Draft201909;
        }

        if (value.Contains("2020-12", StringComparison.OrdinalIgnoreCase))
        {
            return SchemaDialect.Draft202012;
        }

        throw new NotSupportedException($"JSON Schema dialect '{value}' is not supported.");
    }

    private static Uri ResolveUri(Uri baseUri, string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? absolute))
        {
            return absolute;
        }

        return new Uri(baseUri, value);
    }

    private static Uri WithoutFragment(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Fragment))
        {
            return uri;
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri;
    }

    private static string AppendPointer(string pointer, string segment)
    {
        return $"{pointer}/{segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)}";
    }

    private sealed record SchemaDocument(int Id, JsonDocument Document, Uri EffectiveBaseUri);

    private readonly record struct SchemaResource(
        SchemaDocument Document,
        JsonElement Element,
        string Pointer,
        Uri BaseUri,
        SchemaDialect Dialect);

    private readonly record struct SchemaReferenceKey(string Subject, int Version, string Uri);

    private readonly record struct NodeKey(int DocumentId, string Pointer);

    private readonly record struct ReferenceTarget(
        SchemaDocument Document,
        JsonElement Element,
        string Pointer,
        Uri BaseUri,
        SchemaDialect Dialect);

    private readonly record struct SchemaAnchor(ReferenceTarget Target, bool IsDynamic);
}

internal enum SchemaDialect : byte
{
    Draft7,
    Draft201909,
    Draft202012
}

[Flags]
internal enum JsonSchemaType : byte
{
    None = 0,
    Object = 1,
    Array = 2,
    String = 4,
    Number = 8,
    Integer = 16,
    Boolean = 32,
    Null = 64,
    Any = Object | Array | String | Number | Integer | Boolean | Null
}

internal sealed class CompiledSchemaNode
{
    internal int CompilationIndex
    {
        get; init;
    }
    internal bool IsFalse
    {
        get; set;
    }
    internal bool HasLocalAssertions
    {
        get; set;
    }
    internal JsonSchemaType Types
    {
        get; set;
    } = JsonSchemaType.Any;
    internal CompiledSchemaNode? Reference
    {
        get; set;
    }
    internal CompiledValidationRule[] ValidationRules
    {
        get; set;
    } = [];
    internal bool ValidationRulesUseSize
    {
        get; set;
    }
    internal bool ValidationRulesUseCachedEquality
    {
        get; set;
    }
    internal bool SharesValidationRuleSizes
    {
        get; set;
    }
    internal int[] ValidationRuleMemberIndexes
    {
        get; set;
    } = [];
    internal ValidationCelMemberTable? ValidationRuleMembers
    {
        get; set;
    }
    internal bool SharesValidationRuleMembers
    {
        get; set;
    }
    internal int ValidationRuleMemberGroupId
    {
        get; set;
    }
    internal CompiledSchemaNode[] AllOf
    {
        get; set;
    } = [];
    internal bool HasAnyOf
    {
        get; set;
    }
    internal CompiledSchemaNode[] AnyOf
    {
        get; set;
    } = [];
    internal bool AnyOfRequiresCompositionMatchCache
    {
        get; set;
    }
    internal bool HasOneOf
    {
        get; set;
    }
    internal CompiledSchemaNode[] OneOf
    {
        get; set;
    } = [];
    internal bool OneOfRequiresCompositionMatchCache
    {
        get; set;
    }
    internal bool ContainsCompositionTraversal
    {
        get; set;
    }
    internal bool HasLocalValidationTraversal
    {
        get; set;
    }
    internal CompiledPropertyTable? Properties
    {
        get; set;
    }
    internal int RequiredCount
    {
        get; set;
    }
    internal bool AllowsAdditionalProperties
    {
        get; set;
    } = true;
    internal CompiledSchemaNode? AdditionalProperties
    {
        get; set;
    }
    internal CompiledSchemaNode? Items
    {
        get; set;
    }
    internal CompiledSchemaNode[] PrefixItems
    {
        get; set;
    } = [];
    internal int MinProperties
    {
        get; set;
    }
    internal int MaxProperties
    {
        get; set;
    } = int.MaxValue;
    internal int MinItems
    {
        get; set;
    }
    internal int MaxItems
    {
        get; set;
    } = int.MaxValue;
    internal int MinLength
    {
        get; set;
    }
    internal int MaxLength
    {
        get; set;
    } = int.MaxValue;
    internal CompiledJsonNumber? Minimum
    {
        get; set;
    }
    internal CompiledJsonNumber? Maximum
    {
        get; set;
    }
    internal bool ExclusiveMinimum
    {
        get; set;
    }
    internal bool ExclusiveMaximum
    {
        get; set;
    }
    internal CompiledJsonNumber? MultipleOf
    {
        get; set;
    }
    internal bool HasNumericAssertions
    {
        get; set;
    }
}

internal struct ValidationPathBuilder
{
    [ThreadStatic]
    private static char[]? s_threadBuffer;

    private char[] _buffer;

    public ValidationPathBuilder()
    {
        _buffer = s_threadBuffer ??= new char[256];
        Length = 1;
        _buffer[0] = '$';
    }

    internal int Length
    {
        get; private set;
    }

    internal void AppendProperty(string name)
    {
        if (IsSimplePropertyName(name))
        {
            EnsureCapacity(name.Length + 1);
            _buffer[Length++] = '.';
            name.AsSpan().CopyTo(_buffer.AsSpan(Length));
            Length += name.Length;
            return;
        }

        EnsureCapacity((name.Length * 6) + 4);
        _buffer[Length++] = '[';
        _buffer[Length++] = '"';
        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            switch (character)
            {
                case '\\' or '"':
                    _buffer[Length++] = '\\';
                    _buffer[Length++] = character;
                    break;
                case '\b':
                    AppendEscape('b');
                    break;
                case '\f':
                    AppendEscape('f');
                    break;
                case '\n':
                    AppendEscape('n');
                    break;
                case '\r':
                    AppendEscape('r');
                    break;
                case '\t':
                    AppendEscape('t');
                    break;
                case < ' ':
                    _buffer[Length++] = '\\';
                    _buffer[Length++] = 'u';
                    _buffer[Length++] = '0';
                    _buffer[Length++] = '0';
                    _buffer[Length++] = ToHex(character >> 4);
                    _buffer[Length++] = ToHex(character & 0x0f);
                    break;
                default:
                    _buffer[Length++] = character;
                    break;
            }
        }

        _buffer[Length++] = '"';
        _buffer[Length++] = ']';
    }

    private void AppendEscape(char character)
    {
        _buffer[Length++] = '\\';
        _buffer[Length++] = character;
    }

    private static char ToHex(int value)
    {
        return (char)(value < 10 ? '0' + value : 'a' + value - 10);
    }

    private static bool IsSimplePropertyName(string name)
    {
        if (name.Length == 0 || !IsAsciiIdentifierStart(name[0]))
        {
            return false;
        }

        for (int index = 1; index < name.Length; index++)
        {
            if (!IsAsciiIdentifierStart(name[index]) && name[index] is not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiIdentifierStart(char value)
    {
        return value is '_' or '$' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
    }

    internal void AppendMapKey(ref Utf8JsonReader reader)
    {
        int maximumLength = reader.ValueSpan.Length;
        EnsureCapacity(maximumLength + 4);
        _buffer[Length++] = '[';
        _buffer[Length++] = '"';
        int contentStart = Length;
        // ValueSpan excludes the JSON string delimiters but retains its escapes. Transcoding
        // directly keeps the path valid without a second decode-and-re-escape pass.
        int written = Encoding.UTF8.GetChars(
            reader.ValueSpan,
            _buffer.AsSpan(contentStart, maximumLength));
        Length = contentStart + written;
        _buffer[Length++] = '"';
        _buffer[Length++] = ']';
    }

    internal void AppendIndex(int index)
    {
        EnsureCapacity(13);
        _buffer[Length++] = '[';
        _ = index.TryFormat(_buffer.AsSpan(Length), out int written, provider: CultureInfo.InvariantCulture);
        Length += written;
        _buffer[Length++] = ']';
    }

    internal void Truncate(int length)
    {
        Length = length;
    }

    public override string ToString()
    {
        return new(_buffer, 0, Length);
    }

    private void EnsureCapacity(int additionalLength)
    {
        if (Length + additionalLength <= _buffer.Length)
        {
            return;
        }

        char[] expanded = new char[Math.Max(Length + additionalLength, _buffer.Length * 2)];
        _buffer.AsSpan(0, Length).CopyTo(expanded);
        _buffer = expanded;
        s_threadBuffer = expanded;
    }
}

internal readonly struct CompiledJsonNumber
{
    private CompiledJsonNumber(int sign, byte[] digits, long exponent, UInt128 coefficient)
    {
        Sign = sign;
        Digits = digits;
        Exponent = exponent;
        Coefficient = coefficient;
    }

    internal int Sign
    {
        get;
    }
    internal byte[] Digits
    {
        get;
    }
    internal long Exponent
    {
        get;
    }
    internal UInt128 Coefficient
    {
        get;
    }

    internal static CompiledJsonNumber Parse(JsonElement element, bool requireCoefficient = false)
    {
        if (element.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidOperationException("JSON Schema numeric assertions must be numbers.");
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(element.GetRawText());
        var value = new JsonNumberView(utf8);
        byte[] digits = new byte[value.DigitCount];
        value.CopyDigitsTo(digits);
        bool hasCoefficient = TryParseCoefficient(digits, out UInt128 coefficient);
        if (requireCoefficient && !hasCoefficient)
        {
            throw new NotSupportedException(
                "JSON Schema 'multipleOf' coefficients larger than UInt128 are not supported.");
        }

        return new CompiledJsonNumber(value.Sign, digits, value.Exponent, coefficient);
    }

    internal int CompareTo(CompiledJsonNumber other)
    {
        if (Sign != other.Sign)
        {
            return Sign.CompareTo(other.Sign);
        }

        if (Sign == 0)
        {
            return 0;
        }

        int comparison = JsonNumberMath.CompareMagnitude(
            Digits,
            Exponent,
            other.Digits,
            other.Exponent);
        return Sign > 0 ? comparison : -comparison;
    }

    private static bool TryParseCoefficient(ReadOnlySpan<byte> digits, out UInt128 coefficient)
    {
        coefficient = 0;
        for (int i = 0; i < digits.Length; i++)
        {
            uint digit = (uint)(digits[i] - (byte)'0');
            if (coefficient > (UInt128.MaxValue - digit) / 10)
            {
                return false;
            }

            coefficient = (coefficient * 10) + digit;
        }

        return true;
    }
}

internal readonly ref struct JsonNumberView
{
    private readonly ReadOnlySpan<byte> _value;
    private readonly int _firstDigit;
    private readonly int _lastDigit;

    internal JsonNumberView(ReadOnlySpan<byte> value)
    {
        _value = value;
        int mantissaStart = value[0] == (byte)'-' ? 1 : 0;
        int mantissaEnd = value.Length;
        int decimalPoint = -1;
        long exponent = 0L;
        int firstDigit = -1;
        int lastDigit = -1;
        int significantLength = 0;
        int digitCount = 0;

        for (int i = mantissaStart; i < value.Length; i++)
        {
            if (value[i] == (byte)'.')
            {
                decimalPoint = i;
            }
            else if (value[i] is (byte)'e' or (byte)'E')
            {
                mantissaEnd = i;
                exponent = ParseExponent(value[(i + 1)..]);
                break;
            }
            else if (value[i] != (byte)'0')
            {
                firstDigit = firstDigit < 0 ? i : firstDigit;
                significantLength++;
                digitCount = significantLength;
                lastDigit = i;
            }
            else if (firstDigit >= 0)
            {
                significantLength++;
            }
        }

        if (firstDigit < 0)
        {
            Sign = 0;
            DigitCount = 0;
            Exponent = 0;
            _firstDigit = 0;
            _lastDigit = -1;
            return;
        }

        int fractionalDigits = decimalPoint < 0 ? 0 : mantissaEnd - decimalPoint - 1;
        int trailingZeros = significantLength - digitCount;

        Sign = mantissaStart == 0 ? 1 : -1;
        DigitCount = digitCount;
        Exponent = JsonNumberMath.SaturatingAdd(
            JsonNumberMath.SaturatingAdd(exponent, -fractionalDigits),
            trailingZeros);
        _firstDigit = firstDigit;
        _lastDigit = lastDigit;
    }

    internal int Sign
    {
        get;
    }
    internal int DigitCount
    {
        get;
    }
    internal long Exponent
    {
        get;
    }

    internal int CompareTo(CompiledJsonNumber other)
    {
        if (Sign != other.Sign)
        {
            return Sign.CompareTo(other.Sign);
        }

        if (Sign == 0)
        {
            return 0;
        }

        long order = JsonNumberMath.SaturatingAdd(Exponent, DigitCount);
        long otherOrder = JsonNumberMath.SaturatingAdd(other.Exponent, other.Digits.Length);
        int comparison = order.CompareTo(otherOrder);
        if (comparison == 0)
        {
            JsonDigitEnumerator digits = GetDigits();
            int count = Math.Max(DigitCount, other.Digits.Length);
            for (int i = 0; i < count; i++)
            {
                byte digit = i < DigitCount && digits.MoveNext() ? digits.Current : (byte)'0';
                byte otherDigit = i < other.Digits.Length ? other.Digits[i] : (byte)'0';
                comparison = digit.CompareTo(otherDigit);
                if (comparison != 0)
                {
                    break;
                }
            }
        }

        return Sign > 0 ? comparison : -comparison;
    }

    internal bool IsMultipleOf(CompiledJsonNumber divisor)
    {
        if (Sign == 0)
        {
            return true;
        }

        if (Exponent < divisor.Exponent)
        {
            return false;
        }

        UInt128 modulus = divisor.Coefficient;
        if (modulus == 1)
        {
            return true;
        }

        var remainder = (UInt128)0;
        JsonDigitEnumerator digits = GetDigits();
        while (digits.MoveNext())
        {
            remainder = JsonNumberMath.MultiplyByTenModulo(remainder, modulus);
            remainder = JsonNumberMath.AddModulo(
                remainder,
                (uint)(digits.Current - (byte)'0') % modulus,
                modulus);
        }

        if (remainder == 0)
        {
            return true;
        }

        long exponentDifference = JsonNumberMath.PositiveDifference(Exponent, divisor.Exponent);
        UInt128 power = JsonNumberMath.Pow10Modulo(exponentDifference, modulus);
        return JsonNumberMath.MultiplyModulo(remainder, power, modulus) == 0;
    }

    internal void CopyDigitsTo(Span<byte> destination)
    {
        JsonDigitEnumerator digits = GetDigits();
        int index = 0;
        while (digits.MoveNext())
        {
            destination[index++] = digits.Current;
        }
    }

    private JsonDigitEnumerator GetDigits()
    {
        return new(_value, _firstDigit, _lastDigit);
    }

    private static long ParseExponent(ReadOnlySpan<byte> value)
    {
        bool negative = value[0] == (byte)'-';
        int position = value[0] is (byte)'+' or (byte)'-' ? 1 : 0;
        long result = 0L;
        for (; position < value.Length; position++)
        {
            int digit = value[position] - (byte)'0';
            if (result > (long.MaxValue - digit) / 10)
            {
                return negative ? long.MinValue : long.MaxValue;
            }

            result = (result * 10) + digit;
        }

        return negative ? -result : result;
    }

    private ref struct JsonDigitEnumerator
    {
        private readonly ReadOnlySpan<byte> _value;
        private readonly int _last;
        private int _position;

        internal JsonDigitEnumerator(ReadOnlySpan<byte> value, int first, int last)
        {
            _value = value;
            _last = last;
            _position = first - 1;
            Current = 0;
        }

        internal byte Current
        {
            get; private set;
        }

        internal bool MoveNext()
        {
            while (++_position <= _last)
            {
                if (_value[_position] == (byte)'.')
                {
                    continue;
                }

                Current = _value[_position];
                return true;
            }

            return false;
        }
    }
}

internal static class JsonNumberMath
{
    internal static int CompareMagnitude(
        ReadOnlySpan<byte> leftDigits,
        long leftExponent,
        ReadOnlySpan<byte> rightDigits,
        long rightExponent)
    {
        long leftOrder = SaturatingAdd(leftExponent, leftDigits.Length);
        long rightOrder = SaturatingAdd(rightExponent, rightDigits.Length);
        int comparison = leftOrder.CompareTo(rightOrder);
        if (comparison != 0)
        {
            return comparison;
        }

        int count = Math.Max(leftDigits.Length, rightDigits.Length);
        for (int i = 0; i < count; i++)
        {
            byte left = i < leftDigits.Length ? leftDigits[i] : (byte)'0';
            byte right = i < rightDigits.Length ? rightDigits[i] : (byte)'0';
            comparison = left.CompareTo(right);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    internal static long SaturatingAdd(long value, long addend)
    {
        if (addend > 0 && value > long.MaxValue - addend)
        {
            return long.MaxValue;
        }

        if (addend < 0 && value < long.MinValue - addend)
        {
            return long.MinValue;
        }

        return value + addend;
    }

    internal static long PositiveDifference(long left, long right)
    {
        if (right < 0 && left > long.MaxValue + right)
        {
            return long.MaxValue;
        }

        return left - right;
    }

    internal static UInt128 AddModulo(UInt128 left, UInt128 right, UInt128 modulus)
    {
        return left >= modulus - right ? left - (modulus - right) : left + right;
    }

    internal static UInt128 MultiplyByTenModulo(UInt128 value, UInt128 modulus)
    {
        UInt128 doubled = AddModulo(value, value, modulus);
        UInt128 quadrupled = AddModulo(doubled, doubled, modulus);
        UInt128 octupled = AddModulo(quadrupled, quadrupled, modulus);
        return AddModulo(octupled, doubled, modulus);
    }

    internal static UInt128 MultiplyModulo(UInt128 left, UInt128 right, UInt128 modulus)
    {
        var result = (UInt128)0;
        while (right != 0)
        {
            if ((right & 1) != 0)
            {
                result = AddModulo(result, left, modulus);
            }

            right >>= 1;
            if (right != 0)
            {
                left = AddModulo(left, left, modulus);
            }
        }

        return result;
    }

    internal static UInt128 Pow10Modulo(long exponent, UInt128 modulus)
    {
        UInt128 result = (UInt128)1 % modulus;
        UInt128 value = (UInt128)10 % modulus;
        while (exponent != 0)
        {
            if ((exponent & 1) != 0)
            {
                result = MultiplyModulo(result, value, modulus);
            }

            exponent >>= 1;
            if (exponent != 0)
            {
                value = MultiplyModulo(value, value, modulus);
            }
        }

        return result;
    }
}

internal sealed class CompiledProperty
{
    internal CompiledProperty(string name, CompiledSchemaNode? schema, bool isDeclared = true)
    {
        Name = name;
        Schema = schema;
        IsDeclared = isDeclared;
        Utf8Name = Encoding.UTF8.GetBytes(name);
        Hash = CompiledPropertyTable.Hash(Utf8Name);
    }

    internal string Name
    {
        get;
    }
    internal byte[] Utf8Name
    {
        get;
    }
    internal uint Hash
    {
        get;
    }
    internal CompiledSchemaNode? Schema
    {
        get;
    }
    internal bool IsDeclared
    {
        get;
    }
    internal int RequiredIndex
    {
        get; set;
    } = -1;
}

internal sealed class CompiledPropertyTable
{
    private readonly CompiledProperty[] _properties;
    private readonly int[] _buckets;

    internal CompiledPropertyTable(List<CompiledProperty> properties)
    {
        _properties = [.. properties];
        int capacity = 4;
        while (capacity < properties.Count * 2)
        {
            capacity <<= 1;
        }

        _buckets = new int[capacity];
        for (int i = 0; i < _properties.Length; i++)
        {
            ContainsCompositionTraversal |=
                _properties[i].Schema?.ContainsCompositionTraversal == true;
            int bucket = (int)(_properties[i].Hash & (uint)(capacity - 1));
            while (_buckets[bucket] != 0)
            {
                bucket = (bucket + 1) & (capacity - 1);
            }

            _buckets[bucket] = i + 1;
        }
    }

    internal bool ContainsCompositionTraversal
    {
        get;
    }
    internal CompiledProperty? Find(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped)
        {
            return Find(reader.ValueSpan);
        }

        int maximumLength = reader.ValueSpan.Length;
        byte[]? rented = null;
        Span<byte> decoded = maximumLength <= 256
            ? stackalloc byte[maximumLength]
            : (rented = ArrayPool<byte>.Shared.Rent(maximumLength));
        try
        {
            int written = reader.CopyString(decoded);
            return Find(decoded[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private CompiledProperty? Find(ReadOnlySpan<byte> name)
    {
        if (_properties.Length == 1)
        {
            return name.SequenceEqual(_properties[0].Utf8Name) ? _properties[0] : null;
        }

        uint hash = Hash(name);
        int bucket = (int)(hash & (uint)(_buckets.Length - 1));
        while (true)
        {
            int stored = _buckets[bucket];
            if (stored == 0)
            {
                return null;
            }

            CompiledProperty property = _properties[stored - 1];
            if (property.Hash == hash && name.SequenceEqual(property.Utf8Name))
            {
                return property;
            }

            bucket = (bucket + 1) & (_buckets.Length - 1);
        }
    }

    internal static uint Hash(ReadOnlySpan<byte> value)
    {
        const uint Offset = 2166136261;
        const uint Prime = 16777619;
        uint hash = Offset;
        for (int i = 0; i < value.Length; i++)
        {
            hash = (hash ^ value[i]) * Prime;
        }

        return hash;
    }
}

internal struct JsonPathBuilder
{
    [ThreadStatic]
    private static char[]? s_threadBuffer;

    private char[] _buffer;

    public JsonPathBuilder()
    {
        _buffer = s_threadBuffer ??= new char[256];
        Length = 1;
        _buffer[0] = '$';
    }

    internal int Length
    {
        get; private set;
    }

    internal void AppendProperty(string name)
    {
        EnsureCapacity(name.Length + 4);
        _buffer[Length++] = '[';
        _buffer[Length++] = '\'';
        for (int i = 0; i < name.Length; i++)
        {
            char character = name[i];
            if (character is '\\' or '\'')
            {
                EnsureCapacity(1);
                _buffer[Length++] = '\\';
            }

            EnsureCapacity(1);
            _buffer[Length++] = character;
        }

        EnsureCapacity(2);
        _buffer[Length++] = '\'';
        _buffer[Length++] = ']';
    }

    internal void AppendProperty(ref Utf8JsonReader reader)
    {
        int maximumLength = reader.ValueSpan.Length;
        EnsureCapacity((maximumLength * 2) + 4);
        _buffer[Length++] = '[';
        _buffer[Length++] = '\'';
        int contentStart = Length;
        int written = reader.CopyString(_buffer.AsSpan(contentStart, maximumLength));
        int escapes = 0;
        for (int i = 0; i < written; i++)
        {
            if (_buffer[contentStart + i] is '\\' or '\'')
            {
                escapes++;
            }
        }

        int destination = contentStart + written + escapes - 1;
        for (int source = contentStart + written - 1; source >= contentStart; source--)
        {
            char character = _buffer[source];
            _buffer[destination--] = character;
            if (character is '\\' or '\'')
            {
                _buffer[destination--] = '\\';
            }
        }

        Length = contentStart + written + escapes;
        _buffer[Length++] = '\'';
        _buffer[Length++] = ']';
    }

    internal void AppendIndex(int index)
    {
        EnsureCapacity(13);
        _buffer[Length++] = '[';
        _ = index.TryFormat(_buffer.AsSpan(Length), out int written, provider: CultureInfo.InvariantCulture);
        Length += written;
        _buffer[Length++] = ']';
    }

    internal void Truncate(int length)
    {
        Length = length;
    }

    public override string ToString()
    {
        return new(_buffer, 0, Length);
    }

    private void EnsureCapacity(int additionalLength)
    {
        if (Length + additionalLength <= _buffer.Length)
        {
            return;
        }

        char[] expanded = new char[Math.Max(Length + additionalLength, _buffer.Length * 2)];
        _buffer.AsSpan(0, Length).CopyTo(expanded);
        _buffer = expanded;
        s_threadBuffer = expanded;
    }
}
