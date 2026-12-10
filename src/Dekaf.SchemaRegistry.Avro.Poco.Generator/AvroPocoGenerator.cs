using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Dekaf.SchemaRegistry.Avro.Poco.Generator;

[Generator(LanguageNames.CSharp)]
internal sealed class AvroPocoGenerator : IIncrementalGenerator
{
    private const int WriteOverflowCheckInterval = 512;
    private const int UnboundedDecodedAllocationSize = int.MaxValue / 2;
    private const int MinimumReferenceObjectSize = 24;
    private const int PrechargedReferencePayloadSize = 16;
    private const string RecordAttribute = "Dekaf.SchemaRegistry.Avro.Poco.AvroRecordAttribute";
    private const string FieldAttribute = "Dekaf.SchemaRegistry.Avro.Poco.AvroFieldAttribute";
    private const string IgnoreAttribute = "Dekaf.SchemaRegistry.Avro.Poco.AvroIgnoreAttribute";

    private static readonly DiagnosticDescriptor s_partialRequired = new(
        "DKAVRO001",
        "Avro POCO must be partial",
        "Type '{0}' must be partial to receive its generated Avro codec",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unsupportedType = new(
        "DKAVRO002",
        "Unsupported Avro POCO member",
        "Member '{0}' has unsupported Avro type '{1}': {2}",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_duplicateOrder = new(
        "DKAVRO003",
        "Duplicate Avro field order",
        "Type '{0}' uses Avro field order {1} more than once",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_invalidDefault = new(
        "DKAVRO004",
        "Invalid Avro field default",
        "Member '{0}' has invalid DefaultJson: {1}",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_recursiveShape = new(
        "DKAVRO005",
        "Recursive Avro POCO shape",
        "Type '{0}' contains a recursive by-value record path; recursive generated POCO records are not supported",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_invalidMember = new(
        "DKAVRO006",
        "Avro POCO member cannot be generated",
        "Member '{0}' must have a readable value and an assignable field, setter, or init accessor",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unsupportedDeclaration = new(
        "DKAVRO007",
        "Unsupported Avro POCO declaration",
        "Type '{0}' must be a non-generic, top-level class, record, or struct",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_duplicateFieldName = new(
        "DKAVRO008",
        "Duplicate Avro field name",
        "Type '{0}' maps more than one member or alias to Avro field name '{1}'",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_ambiguousUnion = new(
        "DKAVRO009",
        "Ambiguous Avro union",
        "Member '{0}' has ambiguous Avro union branches: {1}",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_invalidAvroName = new(
        "DKAVRO010",
        "Invalid Avro name",
        "'{0}' is not a valid Avro {1}",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unsupportedConstruction = new(
        "DKAVRO011",
        "Avro POCO cannot be constructed",
        "Type '{0}' must be concrete and provide a parameterless constructor for generated deserialization",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_duplicateFullName = new(
        "DKAVRO012",
        "Duplicate Avro full name",
        "Types '{0}' and '{1}' both map to Avro full name '{2}'",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unsupportedInheritance = new(
        "DKAVRO013",
        "Inherited Avro POCO members are unsupported",
        "Type '{0}' derives from '{1}'; generated Avro records do not support inherited instance members",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_duplicateEnumValue = new(
        "DKAVRO014",
        "Duplicate Avro enum value",
        "Enum '{0}' maps symbols '{1}' and '{2}' to the same CLR value; Avro enum aliases are unsupported",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_emptyEnum = new(
        "DKAVRO015",
        "Empty Avro enum",
        "Enum '{0}' has no symbols; Avro enums require at least one symbol",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_nestedEmptyNamespace = new(
        "DKAVRO016",
        "Nested Avro type has an empty namespace",
        "Member '{0}' uses Avro type '{1}' with an empty namespace inside namespace '{2}'; " +
        "assign a non-empty namespace to the nested type or an empty namespace to the enclosing record",
        "Dekaf.Avro",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<INamedTypeSymbol> records = context.SyntaxProvider.ForAttributeWithMetadataName(
            RecordAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, _) => (INamedTypeSymbol)attributeContext.TargetSymbol);

        context.RegisterSourceOutput(records, static (productionContext, symbol) =>
            Generate(productionContext, symbol));
    }

    private static void Generate(SourceProductionContext context, INamedTypeSymbol symbol)
    {
        if (symbol.IsGenericType || symbol.ContainingType is not null ||
            symbol.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            symbol.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                s_unsupportedDeclaration,
                symbol.Locations.FirstOrDefault(),
                symbol.ToDisplayString()));
            return;
        }

        if (symbol.IsAbstract || symbol.TypeKind == TypeKind.Class &&
            !symbol.InstanceConstructors.Any(static constructor => constructor.Parameters.Length == 0))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                s_unsupportedConstruction,
                symbol.Locations.FirstOrDefault(),
                symbol.ToDisplayString()));
            return;
        }

        if (!symbol.DeclaringSyntaxReferences.Any(static syntax =>
                syntax.GetSyntax() is TypeDeclarationSyntax declaration &&
                declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                s_partialRequired,
                symbol.Locations.FirstOrDefault(),
                symbol.ToDisplayString()));
            return;
        }

        var builder = new ModelBuilder(context);
        RecordModel? model = builder.BuildRecord(symbol);
        if (model is null || builder.HasErrors)
        {
            return;
        }

        var emitter = new CodecEmitter(model);
        string source = emitter.Emit();
        string hintName = CreateHintName(symbol);
        context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
    }

    private static string CreateHintName(INamedTypeSymbol symbol)
    {
        string identity = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return Sanitize(identity) + '_' + StableHash(identity).ToString("x16", CultureInfo.InvariantCulture) +
            ".AvroPoco.g.cs";
    }

    private static ulong StableHash(string value)
    {
        const ulong OffsetBasis = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong hash = OffsetBasis;
        unchecked
        {
            foreach (char character in value)
            {
                hash ^= character;
                hash *= Prime;
            }
        }

        return hash;
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : '_');
        }

        return builder.ToString();
    }

    private static readonly SymbolDisplayFormat s_nullableAnnotatedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private sealed class ModelBuilder
    {
        private readonly SourceProductionContext _context;
        private readonly Dictionary<INamedTypeSymbol, RecordModel> _records =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<string, INamedTypeSymbol> _namedTypesByFullName =
            new(StringComparer.Ordinal);
        private readonly HashSet<INamedTypeSymbol> _building = new(SymbolEqualityComparer.Default);

        internal ModelBuilder(SourceProductionContext context)
        {
            _context = context;
        }

        internal bool HasErrors
        {
            get; private set;
        }

        internal RecordModel? BuildRecord(INamedTypeSymbol symbol)
        {
            if (_records.TryGetValue(symbol, out RecordModel existing))
            {
                return existing;
            }

            if (!_building.Add(symbol))
            {
                Error(s_recursiveShape, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString());
                return null;
            }

            if (symbol.TypeKind == TypeKind.Class &&
                symbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
            {
                Error(
                    s_unsupportedInheritance,
                    symbol.Locations.FirstOrDefault(),
                    symbol.ToDisplayString(),
                    baseType.ToDisplayString());
                _building.Remove(symbol);
                return null;
            }

            AttributeData recordAttribute = GetAttribute(symbol, RecordAttribute)!;
            string avroName = GetNamedString(recordAttribute, "Name") ?? symbol.Name;
            string avroNamespace = GetNamedString(recordAttribute, "Namespace") ??
                (symbol.ContainingNamespace.IsGlobalNamespace
                    ? string.Empty
                    : symbol.ContainingNamespace.ToDisplayString());
            if (!IsAvroName(avroName) || !IsAvroNamespace(avroNamespace))
            {
                Error(
                    s_invalidAvroName,
                    symbol.Locations.FirstOrDefault(),
                    !IsAvroName(avroName) ? avroName : avroNamespace,
                    !IsAvroName(avroName) ? "record name" : "namespace");
                _building.Remove(symbol);
                return null;
            }

            string fullName = string.IsNullOrEmpty(avroNamespace)
                ? avroName
                : avroNamespace + "." + avroName;
            if (!TryRegisterNamedType(fullName, symbol, symbol.Locations.FirstOrDefault()))
            {
                _building.Remove(symbol);
                return null;
            }

            var members = new List<MemberModel>();
            bool hasBoundedConstructionAllocations = HasBoundedConstructionAllocations(symbol);
            foreach (ISymbol member in symbol.GetMembers())
            {
                if (member.IsStatic || GetAttribute(member, IgnoreAttribute) is not null)
                {
                    continue;
                }

                if (member is IPropertySymbol or IFieldSymbol &&
                    member.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                ITypeSymbol? memberType = null;
                long sourceOrder = long.MaxValue;
                switch (member)
                {
                    case IPropertySymbol property when !property.IsIndexer && !property.IsImplicitlyDeclared:
                        if (property.GetMethod is null || property.SetMethod is null)
                        {
                            Error(s_invalidMember, property.Locations.FirstOrDefault(), property.Name);
                            continue;
                        }

                        if (property.GetMethod.DeclaredAccessibility != Accessibility.Public ||
                            property.SetMethod.DeclaredAccessibility != Accessibility.Public)
                        {
                            continue;
                        }

                        memberType = property.Type;
                        sourceOrder = GetSourceOrder(property);
                        hasBoundedConstructionAllocations &= HasBoundedSetter(property);
                        break;
                    case IFieldSymbol field when !field.IsImplicitlyDeclared && !field.IsConst:
                        if (field.IsReadOnly)
                        {
                            Error(s_invalidMember, field.Locations.FirstOrDefault(), field.Name);
                            continue;
                        }

                        memberType = field.Type;
                        sourceOrder = GetSourceOrder(field);
                        break;
                }

                if (memberType is null)
                {
                    continue;
                }

                AttributeData? attribute = GetAttribute(member, FieldAttribute);
                ImmutableArray<ITypeSymbol> unionTypes = GetNamedTypes(attribute, "UnionTypes");
                int precision = GetNamedInt(attribute, "Precision");
                int scale = GetNamedInt(attribute, "Scale");
                string? logicalType = GetNamedString(attribute, "LogicalType");
                TypeModel? type = BuildType(memberType, unionTypes, logicalType, precision, scale, member, avroNamespace);
                if (type is null)
                {
                    continue;
                }

                string? defaultJson = GetNamedString(attribute, "DefaultJson");
                if (defaultJson is not null)
                {
                    try
                    {
                        using var document = JsonDocument.Parse(defaultJson);
                        if (!TryValidateDefault(type, document.RootElement, out string defaultError))
                        {
                            Error(s_invalidDefault, member.Locations.FirstOrDefault(), member.Name, defaultError);
                            continue;
                        }
                    }
                    catch (JsonException exception)
                    {
                        Error(s_invalidDefault, member.Locations.FirstOrDefault(), member.Name, exception.Message);
                        continue;
                    }
                }

                string avroFieldName = GetNamedString(attribute, "Name") ?? member.Name;
                ImmutableArray<string> aliases = GetNamedStrings(attribute, "Aliases");
                if (!IsAvroName(avroFieldName))
                {
                    Error(s_invalidAvroName, member.Locations.FirstOrDefault(), avroFieldName, "field name");
                    continue;
                }

                bool hasInvalidAlias = false;
                foreach (string alias in aliases)
                {
                    if (IsAvroName(alias))
                    {
                        continue;
                    }

                    Error(s_invalidAvroName, member.Locations.FirstOrDefault(), alias ?? "<null>", "field alias");
                    hasInvalidAlias = true;
                }

                if (hasInvalidAlias)
                {
                    continue;
                }

                members.Add(new MemberModel(
                    member.Name,
                    avroFieldName,
                    aliases,
                    defaultJson,
                    GetNamedInt(attribute, "Order", -1),
                    sourceOrder,
                    GetClrType(memberType),
                    type));
            }

            if (members.Count == 0)
            {
                Error(s_unsupportedType, symbol.Locations.FirstOrDefault(), symbol.Name, symbol.Name,
                    "record has no assignable instance members");
                _building.Remove(symbol);
                return null;
            }

            var explicitOrders = new HashSet<int>();
            var avroNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (MemberModel member in members)
            {
                if (member.Order >= 0 && !explicitOrders.Add(member.Order))
                {
                    Error(s_duplicateOrder, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString(), member.Order);
                }

                if (!avroNames.Add(member.AvroName))
                {
                    Error(s_duplicateFieldName, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString(), member.AvroName);
                }

                foreach (string alias in member.Aliases)
                {
                    if (!avroNames.Add(alias))
                    {
                        Error(s_duplicateFieldName, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString(), alias);
                    }
                }
            }

            members.Sort(static (left, right) =>
            {
                int leftOrder = left.Order >= 0 ? left.Order : int.MaxValue;
                int rightOrder = right.Order >= 0 ? right.Order : int.MaxValue;
                int order = leftOrder.CompareTo(rightOrder);
                if (order != 0)
                {
                    return order;
                }

                int sourceOrder = left.SourceOrder.CompareTo(right.SourceOrder);
                return sourceOrder != 0
                    ? sourceOrder
                    : string.CompareOrdinal(left.ClrName, right.ClrName);
            });

            var model = new RecordModel(
                symbol,
                avroName,
                avroNamespace,
                fullName,
                members.ToImmutableArray(),
                hasBoundedConstructionAllocations);
            _records.Add(symbol, model);
            _building.Remove(symbol);
            return model;
        }

        private static bool HasBoundedConstructionAllocations(INamedTypeSymbol symbol)
        {
            if (!symbol.Locations.Any(static location => location.IsInSource))
            {
                return false;
            }

            IMethodSymbol? constructor = symbol.InstanceConstructors.FirstOrDefault(static candidate => candidate.Parameters.Length == 0);
            if (constructor is null || !HasBoundedConstructor(constructor))
            {
                return false;
            }

            foreach (ISymbol member in symbol.GetMembers())
            {
                if (member.IsStatic)
                {
                    continue;
                }

                foreach (SyntaxReference syntaxReference in member.DeclaringSyntaxReferences)
                {
                    ExpressionSyntax? initializer = syntaxReference.GetSyntax() switch
                    {
                        VariableDeclaratorSyntax variable => variable.Initializer?.Value,
                        PropertyDeclarationSyntax property => property.Initializer?.Value,
                        _ => null
                    };
                    if (initializer is not null && !IsAllocationFreeInitializer(initializer))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool HasBoundedConstructor(IMethodSymbol constructor)
        {
            if (constructor.IsImplicitlyDeclared)
            {
                return true;
            }

            return constructor.DeclaringSyntaxReferences.Length == 1 &&
                   constructor.DeclaringSyntaxReferences[0].GetSyntax() is ConstructorDeclarationSyntax
                   {
                       Initializer: null,
                       ExpressionBody: null,
                       Body.Statements.Count: 0
                   };
        }

        private static bool IsAllocationFreeInitializer(ExpressionSyntax expression)
        {
            return expression switch
            {
                LiteralExpressionSyntax => true,
                DefaultExpressionSyntax => true,
                ParenthesizedExpressionSyntax parenthesized => IsAllocationFreeInitializer(parenthesized.Expression),
                PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression) =>
                    IsAllocationFreeInitializer(postfix.Operand),
                PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.UnaryMinusExpression) ||
                                                        prefix.IsKind(SyntaxKind.UnaryPlusExpression) =>
                    IsAllocationFreeInitializer(prefix.Operand),
                MemberAccessExpressionSyntax
                {
                    Expression: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.StringKeyword },
                    Name.Identifier.ValueText: "Empty"
                } => true,
                _ => false
            };
        }

        private static bool HasBoundedSetter(IPropertySymbol property)
        {
            if (property.DeclaringSyntaxReferences.Length != 1 ||
                property.DeclaringSyntaxReferences[0].GetSyntax() is not PropertyDeclarationSyntax declaration)
            {
                return false;
            }

            AccessorDeclarationSyntax? accessor = declaration.AccessorList?.Accessors.FirstOrDefault(static candidate =>
                candidate.IsKind(SyntaxKind.SetAccessorDeclaration) ||
                candidate.IsKind(SyntaxKind.InitAccessorDeclaration));
            return accessor is { Body: null, ExpressionBody: null };
        }

        private TypeModel? BuildType(
            ITypeSymbol symbol,
            ImmutableArray<ITypeSymbol> unionTypes,
            string? logicalType,
            int precision,
            int scale,
            ISymbol member,
            string enclosingNamespace)
        {
            if (!unionTypes.IsDefaultOrEmpty)
            {
                if (symbol.SpecialType != SpecialType.System_Object && symbol.TypeKind != TypeKind.Interface)
                {
                    Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name,
                        symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        "explicit unions require an object or interface member");
                    return null;
                }

                ImmutableArray<TypeModel>.Builder branches = ImmutableArray.CreateBuilder<TypeModel>();
                if (symbol.NullableAnnotation == NullableAnnotation.Annotated)
                {
                    branches.Add(TypeModel.Primitive(TypeKindModel.Null));
                }

                foreach (ITypeSymbol unionType in unionTypes)
                {
                    if (unionType is null)
                    {
                        Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name,
                            "<null>", "union branch types cannot be null");
                        return null;
                    }
                }

                for (int left = 0; left < unionTypes.Length; left++)
                {
                    for (int right = left + 1; right < unionTypes.Length; right++)
                    {
                        if (!IsAssignableTo(unionTypes[left], unionTypes[right]) &&
                            !IsAssignableTo(unionTypes[right], unionTypes[left]))
                        {
                            continue;
                        }

                        Error(
                            s_ambiguousUnion,
                            member.Locations.FirstOrDefault(),
                            member.Name,
                            $"overlapping CLR branches '{unionTypes[left].ToDisplayString()}' and " +
                            $"'{unionTypes[right].ToDisplayString()}'");
                        return null;
                    }
                }

                foreach (ITypeSymbol unionType in unionTypes)
                {
                    if (symbol.TypeKind == TypeKind.Interface && !IsAssignableTo(unionType, symbol))
                    {
                        Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name,
                            unionType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                            $"union branch does not implement '{symbol.ToDisplayString()}'");
                        return null;
                    }

                    TypeModel? branch = BuildType(unionType, default, null, 0, 0, member, enclosingNamespace);
                    if (branch is null)
                    {
                        return null;
                    }

                    branches.Add(branch.WithoutNullable());
                }

                var identities = new HashSet<string>(StringComparer.Ordinal);
                foreach (TypeModel branch in branches)
                {
                    string identity = GetUnionIdentity(branch);
                    if (!identities.Add(identity))
                    {
                        Error(s_ambiguousUnion, member.Locations.FirstOrDefault(), member.Name,
                            $"duplicate Avro branch '{identity}'");
                        return null;
                    }
                }

                foreach (ITypeSymbol unionType in unionTypes)
                {
                    if (!symbol.IsReferenceType || unionType is null || !unionType.IsValueType)
                    {
                        continue;
                    }

                    Error(
                        s_unsupportedType,
                        member.Locations.FirstOrDefault(),
                        member.Name,
                        unionType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        "value-type union branches cannot use a reference-type carrier because deserialization would box each value");
                    return null;
                }

                return TypeModel.Union(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), branches.ToImmutable());
            }

            if (symbol is INamedTypeSymbol named &&
                named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                TypeModel? inner = BuildType(named.TypeArguments[0], default, logicalType, precision, scale, member, enclosingNamespace);
                return inner is null ? null : TypeModel.Nullable(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), inner);
            }

            // Keep nested nullable annotations (List<string?>) so generated locals and
            // collection constructions match the member type; the top-level annotation is
            // represented by the Nullable wrapper below.
            string display = symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(s_nullableAnnotatedFormat);
            TypeModel? model = symbol.SpecialType switch
            {
                SpecialType.System_Boolean => TypeModel.Primitive(TypeKindModel.Boolean, display),
                SpecialType.System_Int32 => TypeModel.Primitive(TypeKindModel.Int, display),
                SpecialType.System_Int64 => TypeModel.Primitive(TypeKindModel.Long, display),
                SpecialType.System_Single => TypeModel.Primitive(TypeKindModel.Float, display),
                SpecialType.System_Double => TypeModel.Primitive(TypeKindModel.Double, display),
                SpecialType.System_String => TypeModel.Primitive(TypeKindModel.String, display),
                SpecialType.System_Decimal when precision is > 0 and <= 29 && scale >= 0 && scale <= 28 && scale <= precision =>
                    TypeModel.Decimal(display, precision, scale),
                _ => null
            };

            if (model is null && symbol is IArrayTypeSymbol array)
            {
                if (!array.IsSZArray)
                {
                    Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name, display,
                        "only single-dimensional zero-based (SZ) arrays are supported");
                    return null;
                }

                if (array.ElementType.SpecialType == SpecialType.System_Byte)
                {
                    model = TypeModel.Primitive(TypeKindModel.Bytes, display);
                }
                else
                {
                    TypeModel? item = BuildType(array.ElementType, default, null, 0, 0, member, enclosingNamespace);
                    if (item is not null)
                    {
                        model = TypeModel.Collection(TypeKindModel.Array, display, item);
                    }
                }
            }

            if (model is null && symbol is INamedTypeSymbol generic && generic.IsGenericType)
            {
                string genericName = generic.OriginalDefinition.ToDisplayString();
                if (genericName == "System.Collections.Generic.List<T>")
                {
                    TypeModel? item = BuildType(generic.TypeArguments[0], default, null, 0, 0, member, enclosingNamespace);
                    if (item is not null)
                    {
                        model = TypeModel.Collection(TypeKindModel.List, display, item);
                    }
                }
                else if (genericName == "System.Collections.Generic.Dictionary<TKey, TValue>" &&
                         generic.TypeArguments[0].SpecialType == SpecialType.System_String)
                {
                    TypeModel? item = BuildType(generic.TypeArguments[1], default, null, 0, 0, member, enclosingNamespace);
                    if (item is not null)
                    {
                        model = TypeModel.Collection(TypeKindModel.Map, display, item);
                    }
                }
            }

            if (model is null && symbol.TypeKind == TypeKind.Enum && symbol is INamedTypeSymbol enumSymbol)
            {
                string enumNamespace = enumSymbol.ContainingNamespace.IsGlobalNamespace
                    ? string.Empty
                    : enumSymbol.ContainingNamespace.ToDisplayString();
                if (!IsAvroName(enumSymbol.Name) || !IsAvroNamespace(enumNamespace))
                {
                    Error(
                        s_invalidAvroName,
                        member.Locations.FirstOrDefault(),
                        !IsAvroName(enumSymbol.Name) ? enumSymbol.Name : enumNamespace,
                        !IsAvroName(enumSymbol.Name) ? "enum name" : "enum namespace");
                    return null;
                }

                var enumFields = enumSymbol.GetMembers()
                    .OfType<IFieldSymbol>()
                    .Where(static field => field.HasConstantValue)
                    .OrderBy(GetSourceOrder)
                    .ToImmutableArray();
                if (enumFields.IsEmpty)
                {
                    Error(
                        s_emptyEnum,
                        member.Locations.FirstOrDefault(),
                        enumSymbol.ToDisplayString());
                    return null;
                }

                for (int left = 0; left < enumFields.Length; left++)
                {
                    for (int right = left + 1; right < enumFields.Length; right++)
                    {
                        if (!Equals(enumFields[left].ConstantValue, enumFields[right].ConstantValue))
                        {
                            continue;
                        }

                        Error(
                            s_duplicateEnumValue,
                            member.Locations.FirstOrDefault(),
                            enumSymbol.ToDisplayString(),
                            enumFields[left].Name,
                            enumFields[right].Name);
                        return null;
                    }
                }

                var symbols = enumFields.Select(static field => field.Name).ToImmutableArray();
                foreach (string enumValue in symbols)
                {
                    if (IsAvroName(enumValue))
                    {
                        continue;
                    }

                    Error(s_invalidAvroName, member.Locations.FirstOrDefault(), enumValue, "enum symbol");
                    return null;
                }

                string fullName = GetFullName(enumSymbol);
                if (!TryRegisterNamedType(fullName, enumSymbol, member.Locations.FirstOrDefault()))
                {
                    return null;
                }

                model = TypeModel.Enum(display, fullName, symbols);
            }

            if (model is null && symbol is INamedTypeSymbol recordSymbol &&
                GetAttribute(recordSymbol, RecordAttribute) is not null)
            {
                RecordModel? nested = BuildRecord(recordSymbol);
                if (nested is not null)
                {
                    model = TypeModel.CreateRecord(display, nested, recordSymbol.IsValueType);
                }
            }

            if (model is null)
            {
                model = display switch
                {
                    "global::System.Guid" => TypeModel.Primitive(TypeKindModel.Uuid, display),
                    "global::System.DateOnly" => TypeModel.Primitive(TypeKindModel.Date, display),
                    "global::System.TimeOnly" or "global::System.TimeSpan" or
                        "global::System.DateTime" or "global::System.DateTimeOffset" =>
                        TypeModel.Primitive(GetTemporalKind(display, logicalType), display),
                    "decimal" when precision is > 0 and <= 29 && scale >= 0 && scale <= 28 && scale <= precision =>
                        TypeModel.Decimal(display, precision, scale),
                    _ => null
                };
            }

            if (model is null)
            {
                Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name, display,
                    symbol.SpecialType == SpecialType.System_Decimal
                        ? "decimal fields require Precision between 1 and 29 and Scale between 0 and min(Precision, 28)"
                        : "use a supported primitive, enum, array, List<T>, Dictionary<string,T>, union, or [AvroRecord] type");
                return null;
            }

            // Apache.Avro inherits the enclosing namespace even for an explicit empty namespace.
            // Check every use, including references to records already built in another namespace.
            if (enclosingNamespace.Length != 0 &&
                model.Kind is TypeKindModel.Record or TypeKindModel.Enum &&
                model.FullName!.IndexOf('.') < 0)
            {
                Error(s_nestedEmptyNamespace, member.Locations.FirstOrDefault(), member.Name,
                    model.FullName, enclosingNamespace);
                return null;
            }

            if (model.Kind != TypeKindModel.Decimal && (precision != 0 || scale != 0))
            {
                Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name, display,
                    "Precision and Scale are supported only for decimal members");
                return null;
            }

            if (!string.IsNullOrEmpty(logicalType) && !string.Equals(model.LogicalTypeName, logicalType, StringComparison.Ordinal))
            {
                Error(s_unsupportedType, member.Locations.FirstOrDefault(), member.Name, display,
                    model.IsTemporal
                        ? $"logical type '{logicalType}' is not supported for this CLR type; use {GetTemporalLogicalTypeNames(display)}"
                        : $"logical type '{logicalType}' does not match its CLR mapping");
                return null;
            }

            if (symbol.NullableAnnotation == NullableAnnotation.Annotated && symbol.IsReferenceType)
            {
                return TypeModel.Nullable(display + "?", model);
            }

            return model;
        }

        private void Error(DiagnosticDescriptor descriptor, Location? location, params object[] arguments)
        {
            HasErrors = true;
            _context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
        }

        private bool TryRegisterNamedType(
            string fullName,
            INamedTypeSymbol symbol,
            Location? location)
        {
            if (_namedTypesByFullName.TryGetValue(fullName, out INamedTypeSymbol existingSymbol))
            {
                if (SymbolEqualityComparer.Default.Equals(existingSymbol, symbol))
                {
                    return true;
                }

                Error(
                    s_duplicateFullName,
                    location,
                    existingSymbol.ToDisplayString(),
                    symbol.ToDisplayString(),
                    fullName);
                return false;
            }

            _namedTypesByFullName.Add(fullName, symbol);
            return true;
        }

        private static bool IsAssignableTo(ITypeSymbol source, ITypeSymbol target)
        {
            if (SymbolEqualityComparer.Default.Equals(source, target))
            {
                return true;
            }

            if (source is not INamedTypeSymbol namedSource)
            {
                return false;
            }

            if (target.TypeKind == TypeKind.Interface && namedSource.AllInterfaces.Any(candidate =>
                    SymbolEqualityComparer.Default.Equals(candidate, target)))
            {
                return true;
            }

            for (INamedTypeSymbol? baseType = namedSource.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(baseType, target))
                {
                    return true;
                }
            }

            return false;
        }

        private static long GetSourceOrder(ISymbol symbol)
        {
            SyntaxReference? syntax = symbol.DeclaringSyntaxReferences.FirstOrDefault();
            if (syntax is null || symbol.ContainingType is null)
            {
                return long.MaxValue;
            }

            ImmutableArray<SyntaxReference> declarations = symbol.ContainingType.DeclaringSyntaxReferences;
            int treeOrder = declarations.Length;
            for (int index = 0; index < declarations.Length; index++)
            {
                if (!ReferenceEquals(declarations[index].SyntaxTree, syntax.SyntaxTree))
                {
                    continue;
                }

                treeOrder = index;
                break;
            }

            return ((long)(uint)treeOrder << 32) | (uint)syntax.Span.Start;
        }

        private static bool IsAvroNamespace(string value)
        {
            if (value.Length == 0)
            {
                return true;
            }

            string[] segments = value.Split('.');
            for (int index = 0; index < segments.Length; index++)
            {
                if (!IsAvroName(segments[index]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAvroName(string? value)
        {
            if (value is null || value.Length == 0 || !IsAvroNameStart(value[0]))
            {
                return false;
            }

            for (int index = 1; index < value.Length; index++)
            {
                char character = value[index];
                if (!IsAvroNameStart(character) && character is not (>= '0' and <= '9'))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAvroNameStart(char value)
        {
            return value is '_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
        }

        private static string GetClrType(ITypeSymbol symbol)
        {
            return symbol.ToDisplayString(s_nullableAnnotatedFormat);
        }

        private static TypeKindModel GetTemporalKind(string clrType, string? logicalType)
        {
            bool isTime = clrType is "global::System.TimeOnly" or "global::System.TimeSpan";
            return logicalType switch
            {
                "time-millis" when isTime => TypeKindModel.TimeMilliseconds,
                "timestamp-millis" when !isTime => TypeKindModel.TimestampMilliseconds,
                "local-timestamp-millis" when clrType == "global::System.DateTime" =>
                    TypeKindModel.LocalTimestampMilliseconds,
                "local-timestamp-micros" when clrType == "global::System.DateTime" =>
                    TypeKindModel.LocalTimestampMicroseconds,
                _ => isTime ? TypeKindModel.TimeMicroseconds : TypeKindModel.TimestampMicroseconds
            };
        }

        private static string GetTemporalLogicalTypeNames(string clrType)
        {
            return clrType switch
            {
                "global::System.TimeOnly" or "global::System.TimeSpan" => "'time-millis' or 'time-micros'",
                "global::System.DateTime" =>
                    "'timestamp-millis', 'timestamp-micros', 'local-timestamp-millis' or 'local-timestamp-micros'",
                _ => "'timestamp-millis' or 'timestamp-micros'"
            };
        }

        private static string GetUnionIdentity(TypeModel type)
        {
            return type.Kind switch
            {
                TypeKindModel.Null => "null",
                TypeKindModel.Boolean => "boolean",
                TypeKindModel.Int or TypeKindModel.Date or TypeKindModel.TimeMilliseconds => "int",
                TypeKindModel.Long or TypeKindModel.TimeMicroseconds or TypeKindModel.TimestampMilliseconds or
                    TypeKindModel.TimestampMicroseconds or TypeKindModel.LocalTimestampMilliseconds or
                    TypeKindModel.LocalTimestampMicroseconds => "long",
                TypeKindModel.Float => "float",
                TypeKindModel.Double => "double",
                TypeKindModel.Bytes or TypeKindModel.Decimal => "bytes",
                TypeKindModel.String or TypeKindModel.Uuid => "string",
                TypeKindModel.Record or TypeKindModel.Enum => type.FullName!,
                TypeKindModel.Array or TypeKindModel.List => "array",
                TypeKindModel.Map => "map",
                _ => type.Kind.ToString()
            };
        }

        private static bool TryValidateDefault(TypeModel type, JsonElement value, out string error)
        {
            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                return TryValidateDefault(type.Branches[0], value, out error);
            }

            bool valid = type.Kind switch
            {
                TypeKindModel.Null => value.ValueKind == JsonValueKind.Null,
                TypeKindModel.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                TypeKindModel.Int => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                TypeKindModel.Long => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                TypeKindModel.Float => value.ValueKind == JsonValueKind.Number &&
                    value.TryGetSingle(out float single) && !float.IsInfinity(single) && !float.IsNaN(single),
                TypeKindModel.Double => value.ValueKind == JsonValueKind.Number &&
                    value.TryGetDouble(out double @double) && !double.IsInfinity(@double) && !double.IsNaN(@double),
                TypeKindModel.String => value.ValueKind == JsonValueKind.String,
                TypeKindModel.Bytes => value.ValueKind == JsonValueKind.String && IsValidBytesDefault(value.GetString()!),
                TypeKindModel.Enum => value.ValueKind == JsonValueKind.String && value.GetString() is { } symbol &&
                    type.Symbols.Contains(symbol, StringComparer.Ordinal),
                _ => false
            };
            error = valid
                ? string.Empty
                : $"value is incompatible with the first Avro branch '{GetUnionIdentity(type)}' or uses an unsupported complex default";
            return valid;
        }

        private static bool IsValidBytesDefault(string value)
        {
            for (int index = 0; index < value.Length; index++)
            {
                if (value[index] > byte.MaxValue)
                {
                    return false;
                }
            }

            return true;
        }

        private static string GetFullName(INamedTypeSymbol symbol)
        {
            AttributeData? attribute = GetAttribute(symbol, RecordAttribute);
            string name = GetNamedString(attribute, "Name") ?? symbol.Name;
            string @namespace = GetNamedString(attribute, "Namespace") ??
                (symbol.ContainingNamespace.IsGlobalNamespace
                    ? string.Empty
                    : symbol.ContainingNamespace.ToDisplayString());
            return string.IsNullOrEmpty(@namespace) ? name : @namespace + "." + name;
        }
    }

    private sealed class CodecEmitter
    {
        private readonly RecordModel _record;
        private int _localId;

        internal CodecEmitter(RecordModel record)
        {
            _record = record;
        }

        internal string Emit()
        {
            string schema = BuildSchema(_record);
            string parsingCanonicalForm = BuildParsingCanonicalForm(_record);
            long parsingFingerprint64 = ComputeParsingFingerprint64(parsingCanonicalForm);
            var code = new StringBuilder(32_768);
            code.AppendLine("// <auto-generated />");
            code.AppendLine("#nullable enable");
            if (!_record.Symbol.ContainingNamespace.IsGlobalNamespace)
            {
                code.Append("namespace ").Append(_record.Symbol.ContainingNamespace.ToDisplayString())
                    .AppendLine(";").AppendLine();
            }

            code.Append(GetAccessibility(_record.Symbol)).Append(' ')
                .Append(GetDeclaration(_record.Symbol)).Append(' ')
                .Append(EscapeIdentifier(_record.Symbol.Name)).AppendLine();
            code.AppendLine("{");
            code.AppendLine("    /// <summary>Generated allocation-safe Avro codec.</summary>");
            code.Append("    public readonly struct AvroCodec : global::Dekaf.SchemaRegistry.Avro.Poco.IAvroPocoCodec<")
                .Append(_record.TypeName).AppendLine(">");
            code.AppendLine("    {");
            EmitMetadata(code, schema, parsingFingerprint64);
            EmitWrite(code);
            EmitRead(code);
            code.AppendLine("    }");
            EmitFactories(code);
            code.AppendLine("}");
            EmitExtensions(code);
            return code.ToString();
        }

        private void EmitMetadata(StringBuilder code, string schema, long parsingFingerprint64)
        {
            code.AppendLine("        private static readonly global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoField[] s_fields =");
            code.AppendLine("        [");
            foreach (MemberModel member in _record.Members)
            {
                code.Append("            new(")
                    .Append(Literal(member.AvroName)).Append(", ")
                    .Append(EmitStringArray(member.Aliases)).Append(", ")
                    .Append(member.DefaultJson is null ? "null" : Literal(member.DefaultJson)).Append(", ")
                    .Append(EmitTypeMetadata(member.Type)).AppendLine("),");
            }

            code.AppendLine("        ];");
            code.Append("        public static string SchemaJson => ").Append(Literal(schema)).AppendLine(";");
            code.Append("        public static global::System.ReadOnlySpan<byte> SchemaUtf8 => ")
                .Append(Literal(schema)).AppendLine("u8;");
            code.Append("        public static long ParsingFingerprint64 => unchecked((long)0x")
                .Append(unchecked((ulong)parsingFingerprint64).ToString("X16", CultureInfo.InvariantCulture))
                .AppendLine("UL);");
            code.Append("        public static string FullName => ").Append(Literal(_record.FullName)).AppendLine(";");
            code.AppendLine("        public static global::System.ReadOnlyMemory<global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoField> Fields => s_fields;");
            code.AppendLine();
        }

        private void EmitWrite(StringBuilder code)
        {
            code.Append("        public static void Write(ref global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueWriter writer, ")
                .Append(_record.TypeName).AppendLine(" value)");
            code.AppendLine("        {");
            if (_record.Symbol.IsReferenceType)
            {
                code.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(value);");
            }

            for (int index = 0; index < _record.Members.Length; index++)
            {
                MemberModel member = _record.Members[index];
                string local = "__value" + index.ToString(CultureInfo.InvariantCulture);
                code.Append("            var ").Append(local).Append(" = value.")
                    .Append(EscapeIdentifier(member.ClrName)).AppendLine(";");
                EmitWriteValue(code, member.Type, local, "            ",
                    stopOnOverflow: index != _record.Members.Length - 1);
                if (index != _record.Members.Length - 1 && NeedsOverflowShortCircuit(member.Type))
                {
                    code.AppendLine("            if (writer.WrittenCount == int.MaxValue)");
                    code.AppendLine("                return;");
                }
            }

            code.AppendLine("        }");
            code.AppendLine();
        }

        private static bool NeedsOverflowShortCircuit(TypeModel type)
        {
            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                return type.Branches.Any(NeedsOverflowShortCircuit);
            }

            return type.Kind is TypeKindModel.String or TypeKindModel.Bytes or TypeKindModel.Record or
                TypeKindModel.Array or TypeKindModel.List or TypeKindModel.Map or TypeKindModel.Uuid or
                TypeKindModel.Decimal;
        }

        private void EmitRead(StringBuilder code)
        {
            bool hasVariableDecodedAllocation =
                _record.Members.Any(static member => HasVariableDecodedAllocation(member.Type));
            code.Append("        public static ").Append(_record.TypeName)
                .AppendLine(" Read(ref global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader reader, global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoReaderPlan plan)");
            code.AppendLine("        {");
            if (hasVariableDecodedAllocation)
            {
                code.AppendLine("            if (!reader.TryReserveRemainingDecodedPayload(2))");
                code.AppendLine("                return ReadWithAllocationBudget(ref reader, plan);");
                code.AppendLine();
            }

            code.AppendLine("            return plan.RequiresWriterUnionDispatch");
            code.AppendLine("                ? ReadWithWriterUnions(ref reader, plan)");
            code.AppendLine("                : ReadFast(ref reader, plan);");
            code.AppendLine("        }");
            code.AppendLine();
            EmitReadCore(code, "ReadFast", resolveWriterUnions: false, trackDecodedReferences: false);
            code.AppendLine();
            EmitReadCore(code, "ReadWithWriterUnions", resolveWriterUnions: true, trackDecodedReferences: false);

            if (!hasVariableDecodedAllocation)
            {
                return;
            }

            code.AppendLine();
            code.AppendLine("        [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            code.Append("        public static ").Append(_record.TypeName)
                .AppendLine(" ReadWithAllocationBudget(ref global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader reader, global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoReaderPlan plan)");
            code.AppendLine("        {");
            code.AppendLine("            return plan.RequiresWriterUnionDispatch");
            code.AppendLine("                ? ReadWithWriterUnionsAndAllocationBudget(ref reader, plan)");
            code.AppendLine("                : ReadFastWithAllocationBudget(ref reader, plan);");
            code.AppendLine("        }");
            code.AppendLine();
            EmitReadCore(code, "ReadFastWithAllocationBudget", resolveWriterUnions: false, trackDecodedReferences: true);
            code.AppendLine();
            EmitReadCore(code, "ReadWithWriterUnionsAndAllocationBudget", resolveWriterUnions: true, trackDecodedReferences: true);
        }

        private void EmitReadCore(
            StringBuilder code,
            string methodName,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            code.Append("        private static ").Append(_record.TypeName).Append(' ').Append(methodName)
                .AppendLine("(ref global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader reader, global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoReaderPlan plan)");
            code.AppendLine("        {");
            for (int index = 0; index < _record.Members.Length; index++)
            {
                code.Append("            ").Append(_record.Members[index].ClrType)
                    .Append(" __field").Append(index).AppendLine(" = default!;");
                if (_record.Members[index].DefaultJson is not null)
                {
                    code.Append("            var __seen").Append(index).AppendLine(" = false;");
                }
            }

            code.AppendLine("            for (var __writerIndex = 0; __writerIndex < plan.WriterFieldCount; __writerIndex++)");
            code.AppendLine("            {");
            code.AppendLine("                var __operation = plan.GetOperation(__writerIndex);");
            code.AppendLine("                switch (__operation.ReaderFieldIndex)");
            code.AppendLine("                {");
            for (int index = 0; index < _record.Members.Length; index++)
            {
                code.Append("                    case ").Append(index).AppendLine(":");
                EmitReadValue(code, _record.Members[index].Type, "__operation.WriterType", "__field" + index,
                    "                        ", resolveWriterUnions, trackDecodedReferences);
                if (_record.Members[index].DefaultJson is not null)
                {
                    code.Append("                        __seen").Append(index).AppendLine(" = true;");
                }

                code.AppendLine("                        break;");
            }

            code.AppendLine("                    default:");
            code.AppendLine("                        reader.Skip(__operation.WriterType);");
            code.AppendLine("                        break;");
            code.AppendLine("                }");
            code.AppendLine("            }");
            for (int index = 0; index < _record.Members.Length; index++)
            {
                MemberModel member = _record.Members[index];
                if (member.DefaultJson is null)
                {
                    continue;
                }

                code.Append("            if (!__seen").Append(index).AppendLine(")");
                code.Append("                __field").Append(index).Append(" = ")
                    .Append(EmitDefault(member.Type, member.DefaultJson)).AppendLine(";");
            }

            code.Append("            return new ").Append(_record.TypeName).AppendLine();
            code.AppendLine("            {");
            for (int index = 0; index < _record.Members.Length; index++)
            {
                code.Append("                ").Append(EscapeIdentifier(_record.Members[index].ClrName))
                    .Append(" = __field").Append(index).AppendLine(",");
            }

            code.AppendLine("            };");
            code.AppendLine("        }");
        }

        private void EmitFactories(StringBuilder code)
        {
            code.AppendLine();
            code.AppendLine("    /// <summary>Creates a Schema Registry serializer using the generated codec.</summary>");
            code.Append("    public static global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoSchemaRegistrySerializer<")
                .Append(_record.TypeName).Append(", AvroCodec> CreateAvroSerializer(")
                .AppendLine("global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroSerializerConfig? config = null, bool ownsClient = false) =>");
            code.Append("        new(schemaRegistry, config, ownsClient);").AppendLine();
            code.AppendLine();
            code.AppendLine("    /// <summary>Creates a Schema Registry deserializer using the generated codec.</summary>");
            code.Append("    public static global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoSchemaRegistryDeserializer<")
                .Append(_record.TypeName).Append(", AvroCodec> CreateAvroDeserializer(")
                .AppendLine("global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroDeserializerConfig? config = null, bool ownsClient = false) =>");
            code.Append("        new(schemaRegistry, config, ownsClient);").AppendLine();
        }

        private void EmitExtensions(StringBuilder code)
        {
            string extensionName = Sanitize(_record.Symbol.ToDisplayString()) + "AvroPocoExtensions";
            code.AppendLine();
            code.Append(GetAccessibility(_record.Symbol)).Append(" static class ")
                .Append(extensionName).AppendLine();
            code.AppendLine("{");
            code.Append("    public static global::Dekaf.ProducerBuilder<TKey, ").Append(_record.TypeName)
                .Append("> UseAvroPocoSchemaRegistry<TKey>(this global::Dekaf.ProducerBuilder<TKey, ")
                .Append(_record.TypeName).AppendLine("> builder, global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroSerializerConfig? config = null) =>");
            code.Append("        builder.WithValueSerializer(").Append(_record.TypeName).AppendLine(".CreateAvroSerializer(schemaRegistry, config));");
            code.AppendLine();
            code.Append("    public static global::Dekaf.ConsumerBuilder<TKey, ").Append(_record.TypeName)
                .Append("> UseAvroPocoSchemaRegistry<TKey>(this global::Dekaf.ConsumerBuilder<TKey, ")
                .Append(_record.TypeName).AppendLine("> builder, global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroDeserializerConfig? config = null) =>");
            code.Append("        builder.WithValueDeserializer(").Append(_record.TypeName).AppendLine(".CreateAvroDeserializer(schemaRegistry, config));");
            code.AppendLine();
            code.Append("    public static global::Dekaf.ProducerBuilder<").Append(_record.TypeName)
                .Append(", TValue> UseAvroPocoSchemaRegistryKey<TValue>(this global::Dekaf.ProducerBuilder<")
                .Append(_record.TypeName).AppendLine(", TValue> builder, global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroSerializerConfig? config = null) =>");
            code.Append("        builder.WithKeySerializer(").Append(_record.TypeName).AppendLine(".CreateAvroSerializer(schemaRegistry, config));");
            code.AppendLine();
            code.Append("    public static global::Dekaf.ConsumerBuilder<").Append(_record.TypeName)
                .Append(", TValue> UseAvroPocoSchemaRegistryKey<TValue>(this global::Dekaf.ConsumerBuilder<")
                .Append(_record.TypeName).AppendLine(", TValue> builder, global::Dekaf.SchemaRegistry.ISchemaRegistryClient schemaRegistry, global::Dekaf.SchemaRegistry.Avro.AvroDeserializerConfig? config = null) =>");
            code.Append("        builder.WithKeyDeserializer(").Append(_record.TypeName).AppendLine(".CreateAvroDeserializer(schemaRegistry, config));");
            code.AppendLine("}");
        }

        private void EmitWriteValue(
            StringBuilder code,
            TypeModel type,
            string value,
            string indent,
            bool stopOnOverflow = false)
        {
            if (type.Kind == TypeKindModel.Nullable || type.Kind == TypeKindModel.Union)
            {
                if (!SyntaxFacts.IsValidIdentifier(value))
                {
                    // Nullable flow analysis does not track element accesses such as
                    // items[i], so test and write one local instead of the expression.
                    string local = "__nullableValue" + _localId++;
                    code.Append(indent).Append("var ").Append(local).Append(" = ").Append(value).AppendLine(";");
                    value = local;
                }

                ImmutableArray<TypeModel> branches = type.Branches;
                int nullIndex = FindKind(branches, TypeKindModel.Null);
                code.Append(indent).Append("if (").Append(value).AppendLine(" is null)");
                code.Append(indent).AppendLine("{");
                if (nullIndex >= 0)
                {
                    code.Append(indent).Append(stopOnOverflow ? "    if (!writer.TryWriteIndex(" : "    writer.WriteIndex(")
                        .Append(nullIndex).AppendLine(stopOnOverflow ? ")) return;" : ");");
                }
                else
                {
                    code.Append(indent).AppendLine("    throw new global::System.InvalidOperationException(\"Non-nullable POCO union value cannot be null.\");");
                }

                code.Append(indent).AppendLine("}");
                code.Append(indent).AppendLine("else");
                code.Append(indent).AppendLine("{");
                if (type.Kind == TypeKindModel.Nullable)
                {
                    int nonNullIndex = nullIndex == 0 ? 1 : 0;
                    code.Append(indent).Append(stopOnOverflow ? "    if (!writer.TryWriteIndex(" : "    writer.WriteIndex(")
                        .Append(nonNullIndex).AppendLine(stopOnOverflow ? ")) return;" : ");");
                    string innerValue = type.SymbolType.EndsWith("?", StringComparison.Ordinal) &&
                                     type.Branches[nonNullIndex].IsValueType
                        ? value + ".Value"
                        : value;
                    EmitWriteValue(code, type.Branches[nonNullIndex], innerValue, indent + "    ", stopOnOverflow);
                }
                else
                {
                    for (int index = 0; index < branches.Length; index++)
                    {
                        if (branches[index].Kind == TypeKindModel.Null)
                        {
                            continue;
                        }

                        code.Append(indent).Append(index == (nullIndex == 0 ? 1 : 0) ? "    if" : "    else if")
                            .Append(" (").Append(value).Append(" is ").Append(branches[index].SymbolType)
                            .Append(" __union").Append(_localId).AppendLine(")");
                        code.Append(indent).AppendLine("    {");
                        code.Append(indent).Append(stopOnOverflow ? "        if (!writer.TryWriteIndex(" : "        writer.WriteIndex(")
                            .Append(index).AppendLine(stopOnOverflow ? ")) return;" : ");");
                        EmitWriteValue(code, branches[index], "__union" + _localId, indent + "        ", stopOnOverflow);
                        code.Append(indent).AppendLine("    }");
                        _localId++;
                    }

                    code.Append(indent).AppendLine("    else");
                    code.Append(indent).AppendLine("    {");
                    code.Append(indent).AppendLine("        throw new global::System.InvalidOperationException(\"POCO union value has no configured Avro branch.\");");
                    code.Append(indent).AppendLine("    }");
                }

                code.Append(indent).AppendLine("}");
                return;
            }

            switch (type.Kind)
            {
                case TypeKindModel.Null:
                    code.Append(indent).AppendLine("global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueWriter.WriteNull();");
                    break;
                case TypeKindModel.Boolean:
                    EmitFixedWrite(code, "Boolean", value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Int:
                    EmitFixedWrite(code, "Int32", value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Long:
                    EmitFixedWrite(code, "Int64", value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Float:
                    EmitFixedWrite(code, "Single", value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Double:
                    EmitFixedWrite(code, "Double", value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Bytes:
                    code.Append(indent).Append("global::System.ArgumentNullException.ThrowIfNull(")
                        .Append(value).AppendLine(");");
                    code.Append(indent).Append("writer.WriteBytes(").Append(value).AppendLine(");");
                    break;
                case TypeKindModel.String:
                    code.Append(indent).Append("writer.WriteString(").Append(value).AppendLine(");");
                    break;
                case TypeKindModel.Enum:
                    EmitWriteEnum(code, type, value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Record:
                    code.Append(indent).Append(type.SymbolType).Append(".AvroCodec.Write(ref writer, ")
                        .Append(value).AppendLine(");");
                    break;
                case TypeKindModel.Array:
                case TypeKindModel.List:
                    EmitWriteCollection(code, type, value, indent);
                    break;
                case TypeKindModel.Map:
                    EmitWriteMap(code, type, value, indent);
                    break;
                case TypeKindModel.Date:
                    EmitFixedWrite(code, "Int32", value +
                        ".DayNumber - global::System.DateOnly.FromDateTime(global::System.DateTime.UnixEpoch).DayNumber",
                        indent, stopOnOverflow);
                    break;
                case TypeKindModel.TimeMilliseconds:
                case TypeKindModel.TimeMicroseconds:
                    if (type.SymbolType == "global::System.TimeSpan")
                    {
                        code.Append(indent).Append("if (").Append(value)
                            .Append(".Ticks < 0 || ").Append(value)
                            .AppendLine(".Ticks >= global::System.TimeSpan.TicksPerDay)");
                        code.Append(indent).Append("    throw new global::System.InvalidOperationException(\"Avro ")
                            .Append(type.LogicalTypeName)
                            .AppendLine(" requires a TimeSpan from zero through less than 24 hours.\");");
                    }

                    if (type.Kind == TypeKindModel.TimeMilliseconds)
                    {
                        EmitFixedWrite(code, "Int32", "(int)(" + value + ".Ticks / global::System.TimeSpan.TicksPerMillisecond)",
                            indent, stopOnOverflow);
                    }
                    else
                    {
                        EmitFixedWrite(code, "Int64", value + ".Ticks / 10L", indent, stopOnOverflow);
                    }

                    break;
                case TypeKindModel.TimestampMilliseconds:
                case TypeKindModel.TimestampMicroseconds:
                    if (type.SymbolType != "global::System.DateTimeOffset")
                    {
                        code.Append(indent).Append("if (").Append(value)
                            .AppendLine(".Kind != global::System.DateTimeKind.Utc)");
                        code.Append(indent).Append("    throw new global::System.InvalidOperationException(\"Avro ")
                            .Append(type.LogicalTypeName).AppendLine(" requires a UTC DateTime.\");");
                    }

                    EmitTimestampWrite(code, type, value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.LocalTimestampMilliseconds:
                case TypeKindModel.LocalTimestampMicroseconds:
                    EmitTimestampWrite(code, type, value, indent, stopOnOverflow);
                    break;
                case TypeKindModel.Uuid:
                    code.Append(indent).Append("writer.WriteUuid(").Append(value).AppendLine(");");
                    break;
                case TypeKindModel.Decimal:
                    code.Append(indent).Append("global::Dekaf.SchemaRegistry.Avro.Poco.AvroDecimalCodec.Write(ref writer, ")
                        .Append(value).Append(", ").Append(type.Precision).Append(", ").Append(type.Scale).AppendLine(");");
                    break;
                default:
                    throw new InvalidOperationException("Unsupported generated write type.");
            }
        }

        private void EmitReadValue(
            StringBuilder code,
            TypeModel type,
            string node,
            string target,
            string indent,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                string branch = "__branch" + _localId++;
                code.Append(indent).Append("var ").Append(branch).Append(" = ").Append(node).AppendLine(";");
                code.Append(indent).Append("if (").Append(branch).AppendLine(".Kind == global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Union)");
                code.Append(indent).AppendLine("{");
                string branchIndex = "__branchIndex" + _localId++;
                code.Append(indent).Append("    var ").Append(branchIndex).Append(" = reader.ReadIndex(")
                    .Append(branch).AppendLine(".Branches.Length);");
                code.Append(indent).Append("    ").Append(branch).Append(" = ").Append(branch)
                    .Append(".Branches.Span[").Append(branchIndex).AppendLine("];");
                code.Append(indent).Append("    if (").Append(branch).AppendLine(".ReaderUnionBranchIndex < 0)");
                code.Append(indent).AppendLine("        throw new global::System.IO.InvalidDataException(\"Writer union branch has no generated POCO target.\");");
                code.Append(indent).AppendLine("}");
                code.Append(indent).Append("if (").Append(branch)
                    .AppendLine(".Kind == global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Null)");
                code.Append(indent).AppendLine("{");
                code.Append(indent).Append("    ").Append(target).AppendLine(" = default!;");
                code.Append(indent).AppendLine("}");
                code.Append(indent).AppendLine("else");
                code.Append(indent).AppendLine("{");
                TypeModel nonNull = type.Branches.First(static branchType => branchType.Kind != TypeKindModel.Null);
                if (type.Kind == TypeKindModel.Nullable)
                {
                    string temp = "__nullable" + _localId++;
                    code.Append(indent).Append("    ").Append(nonNull.SymbolType).Append(' ').Append(temp).AppendLine(" = default!;");
                    EmitReadValue(code, nonNull, branch, temp, indent + "    ", resolveWriterUnions,
                        trackDecodedReferences);
                    code.Append(indent).Append("    ").Append(target).Append(" = ").Append(temp).AppendLine(";");
                }
                else
                {
                    bool first = true;
                    foreach (TypeModel unionBranch in type.Branches)
                    {
                        if (unionBranch.Kind == TypeKindModel.Null)
                        {
                            continue;
                        }

                        int readerBranchIndex = FindBranchIndex(type.Branches, unionBranch);
                        code.Append(indent).Append(first ? "    if" : "    else if").Append(" (")
                            .Append(branch).Append(".ReaderUnionBranchIndex == ").Append(readerBranchIndex).AppendLine(")");
                        code.Append(indent).AppendLine("    {");
                        string temp = "__unionRead" + _localId++;
                        code.Append(indent).Append("        ").Append(unionBranch.SymbolType).Append(' ')
                            .Append(temp).AppendLine(" = default!;");
                        EmitReadValue(code, unionBranch, branch, temp, indent + "        ", resolveWriterUnions,
                            trackDecodedReferences);
                        code.Append(indent).Append("        ").Append(target).Append(" = ").Append(temp).AppendLine(";");
                        code.Append(indent).AppendLine("    }");
                        first = false;
                    }

                    code.Append(indent).AppendLine("    else");
                    code.Append(indent).AppendLine("    {");
                    code.Append(indent).AppendLine("        throw new global::System.IO.InvalidDataException(\"Writer union branch has no generated POCO target.\");");
                    code.Append(indent).AppendLine("    }");
                }

                code.Append(indent).AppendLine("}");
                return;
            }

            if (resolveWriterUnions)
            {
                string branch = "__writerBranch" + _localId++;
                code.Append(indent).Append("var ").Append(branch).Append(" = ").Append(node).AppendLine(";");
                code.Append(indent).Append("if (").Append(branch)
                    .AppendLine(".Kind == global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Union)");
                code.Append(indent).AppendLine("{");
                string branchIndex = "__writerBranchIndex" + _localId++;
                code.Append(indent).Append("    var ").Append(branchIndex).Append(" = reader.ReadIndex(")
                    .Append(branch).AppendLine(".Branches.Length);");
                code.Append(indent).Append("    ").Append(branch).Append(" = ").Append(branch)
                    .Append(".Branches.Span[").Append(branchIndex).AppendLine("];");
                code.Append(indent).Append("    if (").Append(branch).AppendLine(".ReaderUnionBranchIndex < 0)");
                code.Append(indent).AppendLine("        throw new global::System.IO.InvalidDataException(\"Writer union branch has no generated POCO target.\");");
                code.Append(indent).AppendLine("}");
                node = branch;
            }

            switch (type.Kind)
            {
                case TypeKindModel.Boolean:
                    Assign(code, target, "reader.ReadBoolean()", indent);
                    break;
                case TypeKindModel.Int:
                    Assign(code, target, "reader.ReadInt32()", indent);
                    break;
                case TypeKindModel.Long:
                    Assign(code, target, node + ".Kind == global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Int ? reader.ReadInt32() : reader.ReadInt64()", indent);
                    break;
                case TypeKindModel.Float:
                    Assign(code, target, node + ".Kind switch { global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Float => reader.ReadSingle(), global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Int => reader.ReadInt32(), _ => (float)reader.ReadInt64() }", indent);
                    break;
                case TypeKindModel.Double:
                    Assign(code, target, node + ".Kind switch { global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Double => reader.ReadDouble(), global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Float => reader.ReadSingle(), global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Int => reader.ReadInt32(), _ => reader.ReadInt64() }", indent);
                    break;
                case TypeKindModel.Bytes:
                    string readStringBytes = trackDecodedReferences
                        ? "reader.ReadStringBytesWithAllocationBudget(16)"
                        : "reader.ReadStringBytes()";
                    string readBytes = trackDecodedReferences
                        ? "reader.ReadBytesWithAllocationBudget(16)"
                        : "reader.ReadBytes()";
                    Assign(code, target, node + ".Kind is global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.String or global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind.Uuid ? " + readStringBytes + " : " + readBytes, indent);
                    break;
                case TypeKindModel.String:
                    Assign(code, target, trackDecodedReferences
                        ? "reader.ReadStringWithAllocationBudget(16)"
                        : "reader.ReadString()", indent);
                    break;
                case TypeKindModel.Enum:
                    EmitReadEnum(code, type, node, target, indent);
                    break;
                case TypeKindModel.Record:
                    string readMethod = trackDecodedReferences && HasVariableDecodedAllocation(type)
                        ? "ReadWithAllocationBudget"
                        : "Read";
                    Assign(code, target, type.SymbolType + ".AvroCodec." + readMethod + "(ref reader, " +
                                         node + ".RecordPlan!)", indent);
                    break;
                case TypeKindModel.Array:
                case TypeKindModel.List:
                    EmitReadCollection(code, type, node, target, indent, resolveWriterUnions,
                        trackDecodedReferences);
                    break;
                case TypeKindModel.Map:
                    EmitReadMap(code, type, node, target, indent, resolveWriterUnions,
                        trackDecodedReferences);
                    break;
                case TypeKindModel.Date:
                    Assign(code, target, "global::System.DateOnly.FromDateTime(global::System.DateTime.UnixEpoch).AddDays(reader.ReadInt32())", indent);
                    break;
                case TypeKindModel.TimeMilliseconds:
                case TypeKindModel.TimeMicroseconds:
                    string timeTicks = "reader.ReadTimeTicks(" + node + ".Kind)";
                    Assign(code, target, type.SymbolType == "global::System.TimeOnly"
                        ? "new global::System.TimeOnly(" + timeTicks + ")"
                        : "global::System.TimeSpan.FromTicks(" + timeTicks + ")", indent);
                    break;
                case TypeKindModel.TimestampMilliseconds:
                case TypeKindModel.TimestampMicroseconds:
                    string timestampTicks = "reader.ReadTimestampTicks(" + node + ".Kind)";
                    Assign(code, target, type.SymbolType == "global::System.DateTimeOffset"
                        ? "global::System.DateTimeOffset.UnixEpoch.AddTicks(" + timestampTicks + ")"
                        : "global::System.DateTime.UnixEpoch.AddTicks(" + timestampTicks + ")", indent);
                    break;
                case TypeKindModel.LocalTimestampMilliseconds:
                case TypeKindModel.LocalTimestampMicroseconds:
                    Assign(code, target,
                        "global::System.DateTime.SpecifyKind(global::System.DateTime.UnixEpoch.AddTicks(reader.ReadTimestampTicks(" +
                        node + ".Kind)), global::System.DateTimeKind.Unspecified)", indent);
                    break;
                case TypeKindModel.Uuid:
                    Assign(code, target, "reader.ReadUuid()", indent);
                    break;
                case TypeKindModel.Decimal:
                    Assign(code, target, "global::Dekaf.SchemaRegistry.Avro.Poco.AvroDecimalCodec.Read(ref reader, " + type.Precision + ", " + type.Scale + ", " + node + ")", indent);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported generated read type.");
            }
        }

        private static void EmitFixedWrite(
            StringBuilder code,
            string method,
            string value,
            string indent,
            bool stopOnOverflow)
        {
            code.Append(indent);
            if (stopOnOverflow)
            {
                code.Append("if (!writer.TryWrite").Append(method).Append('(').Append(value).AppendLine(")) return;");
            }
            else
            {
                code.Append("writer.Write").Append(method).Append('(').Append(value).AppendLine(");");
            }
        }

        /// <summary>Writes ticks since the Unix epoch in the logical unit, flooring sub-unit precision.</summary>
        private void EmitTimestampWrite(
            StringBuilder code,
            TypeModel type,
            string value,
            string indent,
            bool stopOnOverflow)
        {
            string ticks = "__timestampTicks" + _localId++;
            string units = "__timestampUnits" + _localId++;
            string ticksPerUnit = type.Kind is TypeKindModel.TimestampMilliseconds or TypeKindModel.LocalTimestampMilliseconds
                ? "global::System.TimeSpan.TicksPerMillisecond"
                : "10L";
            string ticksExpression = type.SymbolType == "global::System.DateTimeOffset"
                ? value + ".UtcTicks - global::System.DateTimeOffset.UnixEpoch.UtcTicks"
                : value + ".Ticks - global::System.DateTime.UnixEpoch.Ticks";
            code.Append(indent).Append("var ").Append(ticks).Append(" = ")
                .Append(ticksExpression).AppendLine(";");
            code.Append(indent).Append("var ").Append(units).Append(" = ")
                .Append(ticks).Append(" / ").Append(ticksPerUnit).AppendLine(";");
            code.Append(indent).Append("if (").Append(ticks).Append(" < 0 && ")
                .Append(ticks).Append(" % ").Append(ticksPerUnit).AppendLine(" != 0)");
            code.Append(indent).Append("    ").Append(units).AppendLine("--;");
            EmitFixedWrite(code, "Int64", units, indent, stopOnOverflow);
        }

        private void EmitWriteEnum(
            StringBuilder code,
            TypeModel type,
            string value,
            string indent,
            bool stopOnOverflow)
        {
            string? enumIndex = stopOnOverflow ? "__enumIndex" + _localId++ : null;
            code.Append(indent);
            if (enumIndex is not null)
            {
                code.Append("var ").Append(enumIndex).Append(" = ");
            }
            else
            {
                code.Append("writer.WriteIndex(");
            }

            code.AppendLine(value + " switch");
            code.Append(indent).AppendLine("{");
            for (int index = 0; index < type.Symbols.Length; index++)
            {
                code.Append(indent).Append("    ").Append(type.SymbolType).Append('.')
                    .Append(EscapeIdentifier(type.Symbols[index])).Append(" => ").Append(index).AppendLine(",");
            }

            code.Append(indent).AppendLine("    _ => throw new global::System.InvalidOperationException(\"Enum value is not declared in the generated Avro schema.\")");
            code.Append(indent).AppendLine(enumIndex is not null ? "};" : "});");
            if (enumIndex is not null)
            {
                code.Append(indent).Append("if (!writer.TryWriteIndex(").Append(enumIndex).AppendLine(")) return;");
            }
        }

        private void EmitReadEnum(StringBuilder code, TypeModel type, string node, string target, string indent)
        {
            string writerIndex = "__enumWriter" + _localId++;
            string readerIndex = "__enumReader" + _localId++;
            code.Append(indent).Append("var ").Append(writerIndex).Append(" = reader.ReadIndex(")
                .Append(node).AppendLine(".EnumMap.Length);");
            code.Append(indent).Append("var ").Append(readerIndex).Append(" = ").Append(node)
                .Append(".EnumMap.Span[").Append(writerIndex).AppendLine("];");
            code.Append(indent).Append(target).Append(" = ").Append(readerIndex).AppendLine(" switch");
            code.Append(indent).AppendLine("{");
            for (int index = 0; index < type.Symbols.Length; index++)
            {
                code.Append(indent).Append("    ").Append(index).Append(" => ").Append(type.SymbolType)
                    .Append('.').Append(EscapeIdentifier(type.Symbols[index])).AppendLine(",");
            }

            code.Append(indent).AppendLine("    _ => throw new global::System.IO.InvalidDataException(\"Writer enum symbol has no generated POCO target.\")");
            code.Append(indent).AppendLine("};");
        }

        private void EmitWriteCollection(StringBuilder code, TypeModel type, string value, string indent)
        {
            string index = "__index" + _localId++;
            string end = "__end" + _localId++;
            string count = type.Kind == TypeKindModel.Array ? ".Length" : ".Count";
            code.Append(indent).Append("if (").Append(value).Append(count).AppendLine(" != 0)");
            code.Append(indent).AppendLine("{");
            code.Append(indent).Append("    if (!writer.TryWriteBlockCount(").Append(value).Append(count)
                .AppendLine(")) return;");
            code.Append(indent).Append("    var ").Append(index).AppendLine(" = 0;");
            code.Append(indent).Append("    while (").Append(index).Append(" < ").Append(value).Append(count)
                .AppendLine(")");
            code.Append(indent).AppendLine("    {");
            code.Append(indent).Append("        var ").Append(end).Append(" = global::System.Math.Min(")
                .Append(index).Append(" + ").Append(WriteOverflowCheckInterval).Append(", ")
                .Append(value).Append(count).AppendLine(");");
            code.Append(indent).AppendLine("        do");
            code.Append(indent).AppendLine("        {");
            EmitWriteValue(code, type.Item!, value + "[" + index + "]", indent + "            ");
            if (NeedsOverflowShortCircuit(type.Item!))
            {
                code.Append(indent).AppendLine("            if (writer.WrittenCount == int.MaxValue)");
                code.Append(indent).AppendLine("                return;");
            }

            code.Append(indent).Append("            ").Append(index).AppendLine("++;");
            code.Append(indent).Append("        } while (").Append(index).Append(" < ").Append(end).AppendLine(");");
            code.Append(indent).AppendLine("        if (writer.WrittenCount == int.MaxValue)");
            code.Append(indent).AppendLine("            break;");
            code.Append(indent).AppendLine("    }");
            code.Append(indent).AppendLine("}");
            code.Append(indent).AppendLine("writer.WriteBlockEnd();");
        }

        private void EmitWriteMap(StringBuilder code, TypeModel type, string value, string indent)
        {
            string pair = "__pair" + _localId++;
            code.Append(indent).Append("if (").Append(value).AppendLine(".Count != 0)");
            code.Append(indent).AppendLine("{");
            code.Append(indent).Append("    if (!writer.TryWriteBlockCount(").Append(value).AppendLine(".Count)) return;");
            code.Append(indent).Append("    foreach (var ").Append(pair).Append(" in ").Append(value).AppendLine(")");
            code.Append(indent).AppendLine("    {");
            code.Append(indent).Append("        writer.WriteString(").Append(pair).AppendLine(".Key);");
            code.Append(indent).AppendLine("        if (writer.WrittenCount == int.MaxValue)");
            code.Append(indent).AppendLine("            return;");
            EmitWriteValue(code, type.Item!, pair + ".Value", indent + "        ");
            code.Append(indent).AppendLine("        if (writer.WrittenCount == int.MaxValue)");
            code.Append(indent).AppendLine("            break;");
            code.Append(indent).AppendLine("    }");
            code.Append(indent).AppendLine("}");
            code.Append(indent).AppendLine("writer.WriteBlockEnd();");
        }

        private void EmitReadCollection(
            StringBuilder code,
            TypeModel type,
            string node,
            string target,
            string indent,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            string count = "__count" + _localId++;
            string result = "__collection" + _localId++;
            string offset = "__offset" + _localId++;
            string block = "__block" + _localId++;
            string total = "__total" + _localId++;
            string index = "__index" + _localId++;
            code.Append(indent).Append("var ").Append(block).AppendLine(" = reader.ReadBlockCount();");
            code.Append(indent).Append("var ").Append(total).Append(" = ").Append(block).AppendLine(";");
            code.Append(indent).Append("var ").Append(count).Append(" = reader.GetCollectionCapacity(")
                .Append(block).AppendLine(");");
            code.Append(indent).Append("reader.ValidateCollectionAllocation<")
                .Append(type.Item!.SymbolType).Append(">(").Append(block).Append(", ")
                .Append(block).Append(", ")
                .Append(GetMinimumDecodedAllocationSize(type.Item)).AppendLine(");");
            code.Append(indent).Append("var ").Append(result).Append(" = ")
                .Append(type.Kind == TypeKindModel.Array
                    ? EmitArrayCreation(type, count)
                    : "new " + type.SymbolType + "(" + count + ")")
                .AppendLine(";");
            if (type.Kind == TypeKindModel.Array)
            {
                code.Append(indent).Append("var ").Append(offset).AppendLine(" = 0;");
            }

            code.Append(indent).Append("while (").Append(block).AppendLine(" != 0)");
            code.Append(indent).AppendLine("{");
            if (type.Kind == TypeKindModel.Array)
            {
                string capacity = "__capacity" + _localId++;
                code.Append(indent).Append("    if (").Append(block).Append(" > ").Append(result)
                    .Append(".Length - ").Append(offset).AppendLine(")");
                code.Append(indent).AppendLine("    {");
                code.Append(indent).Append("        var ").Append(capacity)
                    .Append(" = global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader.GetExpandedCollectionCapacity(")
                    .Append(result).Append(".Length, ").Append(total).AppendLine(");");
                code.Append(indent).Append("        global::System.Array.Resize(ref ").Append(result)
                    .Append(", ").Append(capacity).AppendLine(");");
                code.Append(indent).AppendLine("    }");
            }

            EmitReadCollectionItems(code, type, node, result, offset, block, index, indent + "    ",
                resolveWriterUnions, trackDecodedReferences);
            code.Append(indent).Append("    ").Append(block).AppendLine(" = reader.ReadBlockCount();");
            code.Append(indent).Append("    if (").Append(block).AppendLine(" != 0)");
            code.Append(indent).AppendLine("    {");
            code.Append(indent).Append("        ").Append(total)
                .Append(" = global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader.AddCollectionCount(")
                .Append(total).Append(", ").Append(block).AppendLine(");");
            code.Append(indent).Append("        reader.ValidateCollectionAllocation<")
                .Append(type.Item.SymbolType).Append(">(").Append(total).Append(", ")
                .Append(block).Append(", ")
                .Append(GetMinimumDecodedAllocationSize(type.Item)).AppendLine(");");
            code.Append(indent).AppendLine("    }");
            code.Append(indent).AppendLine("}");
            if (type.Kind == TypeKindModel.Array)
            {
                code.Append(indent).Append("if (").Append(result).Append(".Length != ").Append(offset)
                    .AppendLine(")");
                code.Append(indent).Append("    global::System.Array.Resize(ref ").Append(result)
                    .Append(", ").Append(offset).AppendLine(");");
            }

            code.Append(indent).Append(target).Append(" = ").Append(result).AppendLine(";");
        }

        private static string EmitArrayCreation(TypeModel type, string count)
        {
            var arrayType = (ArrayTypeSyntax)SyntaxFactory.ParseTypeName(type.SymbolType);
            ArrayRankSpecifierSyntax outerRank = arrayType.RankSpecifiers[0];
            ArrayRankSpecifierSyntax sizedRank = outerRank.WithSizes(SyntaxFactory.SingletonSeparatedList<ExpressionSyntax>(
                SyntaxFactory.IdentifierName(count)));
            return "new " + arrayType.WithRankSpecifiers(arrayType.RankSpecifiers.Replace(outerRank, sizedRank));
        }

        private void EmitReadCollectionItems(
            StringBuilder code,
            TypeModel type,
            string node,
            string result,
            string offset,
            string block,
            string index,
            string indent,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            code.Append(indent).Append("for (var ").Append(index).Append(" = 0; ").Append(index)
                .Append(" < ").Append(block).Append("; ").Append(index).AppendLine("++)");
            code.Append(indent).AppendLine("{");
            string item = "__item" + _localId++;
            code.Append(indent).Append("    ").Append(type.Item!.SymbolType).Append(' ').Append(item)
                .AppendLine(" = default!;");
            EmitReadValue(code, type.Item, node + ".Item!", item, indent + "    ", resolveWriterUnions,
                trackDecodedReferences);
            if (type.Kind == TypeKindModel.Array)
            {
                code.Append(indent).Append("    ").Append(result).Append('[').Append(offset).Append("++] = ")
                    .Append(item).AppendLine(";");
            }
            else
            {
                code.Append(indent).Append("    ").Append(result).Append(".Add(").Append(item).AppendLine(");");
            }

            code.Append(indent).AppendLine("}");
        }

        private void EmitReadMap(
            StringBuilder code,
            TypeModel type,
            string node,
            string target,
            string indent,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            string count = "__count" + _localId++;
            string result = "__map" + _localId++;
            string block = "__block" + _localId++;
            string total = "__total" + _localId++;
            string index = "__index" + _localId++;
            code.Append(indent).Append("var ").Append(block).AppendLine(" = reader.ReadBlockCount();");
            code.Append(indent).Append("var ").Append(total).Append(" = ").Append(block).AppendLine(";");
            code.Append(indent).Append("var ").Append(count).Append(" = reader.GetCollectionCapacity(")
                .Append(block).AppendLine(");");
            code.Append(indent).Append("reader.ValidateMapAllocation<")
                .Append(type.Item!.SymbolType).Append('>').Append('(').Append(count).Append(", ")
                .Append(count).Append(", ")
                .Append(GetMinimumDecodedAllocationSize(type.Item)).AppendLine(");");
            code.Append(indent).Append("var ").Append(result).Append(" = new ").Append(type.SymbolType)
                .Append('(').Append(count).AppendLine(");");
            code.Append(indent).Append("while (").Append(block).AppendLine(" != 0)");
            code.Append(indent).AppendLine("{");
            EmitReadMapItems(code, type, node, result, block, index, indent + "    ", resolveWriterUnions,
                trackDecodedReferences);
            code.Append(indent).Append("    ").Append(block).AppendLine(" = reader.ReadBlockCount();");
            code.Append(indent).Append("    if (").Append(block).AppendLine(" != 0)");
            code.Append(indent).AppendLine("    {");
            code.Append(indent).Append("        ").Append(total)
                .Append(" = global::Dekaf.SchemaRegistry.Avro.Poco.AvroValueReader.AddCollectionCount(")
                .Append(total).Append(", ").Append(block).AppendLine(");");
            code.Append(indent).Append("        reader.ValidateMapAllocation<")
                .Append(type.Item.SymbolType).Append('>').Append('(').Append(total).Append(", ")
                .Append(block).Append(", ")
                .Append(GetMinimumDecodedAllocationSize(type.Item)).AppendLine(");");
            code.Append(indent).AppendLine("    }");
            code.Append(indent).AppendLine("}");
            code.Append(indent).Append(target).Append(" = ").Append(result).AppendLine(";");
        }

        private void EmitReadMapItems(
            StringBuilder code,
            TypeModel type,
            string node,
            string result,
            string block,
            string index,
            string indent,
            bool resolveWriterUnions,
            bool trackDecodedReferences)
        {
            code.Append(indent).Append("for (var ").Append(index).Append(" = 0; ").Append(index)
                .Append(" < ").Append(block).Append("; ").Append(index).AppendLine("++)");
            code.Append(indent).AppendLine("{");
            string key = "__key" + _localId++;
            code.Append(indent).Append("    var ").Append(key).Append(" = reader.")
                .AppendLine(trackDecodedReferences
                    ? "ReadStringWithAllocationBudget(16);"
                    : "ReadString();");
            string item = "__item" + _localId++;
            code.Append(indent).Append("    ").Append(type.Item!.SymbolType).Append(' ').Append(item)
                .AppendLine(" = default!;");
            EmitReadValue(code, type.Item, node + ".Item!", item, indent + "    ", resolveWriterUnions,
                trackDecodedReferences);
            code.Append(indent).Append("    ").Append(result).Append(".Add(").Append(key).Append(", ")
                .Append(item).AppendLine(");");
            code.Append(indent).AppendLine("}");
        }

        private static bool HasVariableDecodedAllocation(TypeModel type)
        {
            if (type.Kind is TypeKindModel.String or TypeKindModel.Bytes or TypeKindModel.Map)
            {
                return true;
            }

            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                return type.Branches.Any(HasVariableDecodedAllocation);
            }

            if (type.Kind is TypeKindModel.Array or TypeKindModel.List)
            {
                return HasVariableDecodedAllocation(type.Item!);
            }

            return type.Kind == TypeKindModel.Record &&
                   type.Record!.Members.Any(static member => HasVariableDecodedAllocation(member.Type));
        }

        private static int GetMinimumDecodedAllocationSize(TypeModel type)
        {
            if (type.Kind == TypeKindModel.Nullable)
            {
                return GetMinimumDecodedAllocationSize(type.WithoutNullable());
            }

            if (type.Kind == TypeKindModel.Union)
            {
                int maximum = 0;
                foreach (TypeModel branch in type.Branches)
                {
                    maximum = Math.Max(maximum, GetMinimumDecodedAllocationSize(branch));
                }

                return maximum;
            }

            if (type.Kind != TypeKindModel.Record)
            {
                return type.Kind switch
                {
                    TypeKindModel.String or TypeKindModel.Bytes =>
                        MinimumReferenceObjectSize + PrechargedReferencePayloadSize,
                    TypeKindModel.Array => 24,
                    TypeKindModel.List => 32,
                    TypeKindModel.Map => 80,
                    _ => 0
                };
            }

            if (!type.Record!.HasBoundedConstructionAllocations)
            {
                return UnboundedDecodedAllocationSize;
            }

            int allocation = type.IsValueType ? 0 : GetMinimumRecordObjectSize(type.Record);
            foreach (MemberModel member in type.Record!.Members)
            {
                int memberAllocation = Math.Max(
                    GetMinimumDecodedAllocationSize(member.Type),
                    GetMinimumDefaultAllocationSize(member));
                if (memberAllocation >= UnboundedDecodedAllocationSize ||
                    allocation >= UnboundedDecodedAllocationSize - memberAllocation)
                {
                    return UnboundedDecodedAllocationSize;
                }

                allocation += memberAllocation;
            }

            return allocation;
        }

        private static int GetMinimumRecordObjectSize(RecordModel record)
        {
            const int ObjectHeaderSize = 16;
            int size = ObjectHeaderSize;
            foreach (MemberModel member in record.Members)
            {
                size = checked(size + GetMinimumFieldStorageSize(member.Type));
            }

            return (size + 7) & ~7;
        }

        private static int GetMinimumFieldStorageSize(TypeModel type)
        {
            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                int maximum = 0;
                foreach (TypeModel branch in type.Branches)
                {
                    maximum = Math.Max(maximum, GetMinimumFieldStorageSize(branch));
                }

                return maximum;
            }

            if (type.Kind == TypeKindModel.Record && type.IsValueType)
            {
                int size = 0;
                foreach (MemberModel member in type.Record!.Members)
                {
                    size = checked(size + GetMinimumFieldStorageSize(member.Type));
                }

                return Math.Max(8, size);
            }

            return type.Kind is TypeKindModel.Decimal or TypeKindModel.Uuid
                ? 16
                : 8;
        }

        private static int GetMinimumDefaultAllocationSize(MemberModel member)
        {
            if (member.DefaultJson is null)
            {
                return 0;
            }

            using var document = JsonDocument.Parse(member.DefaultJson);
            return GetMinimumDefaultAllocationSize(member.Type, document.RootElement);
        }

        private static int GetMinimumDefaultAllocationSize(TypeModel type, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                return 0;
            }

            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                return GetMinimumDefaultAllocationSize(type.Branches[0], value);
            }

            if (type.Kind != TypeKindModel.Bytes)
            {
                return 0;
            }

            return checked(MinimumReferenceObjectSize + ((value.GetString()!.Length + 7) & ~7));
        }

        private static void Assign(StringBuilder code, string target, string expression, string indent)
        {
            code.Append(indent).Append(target).Append(" = ").Append(expression).AppendLine(";");
        }

        private static int FindKind(ImmutableArray<TypeModel> branches, TypeKindModel kind)
        {
            for (int index = 0; index < branches.Length; index++)
            {
                if (branches[index].Kind == kind)
                {
                    return index;
                }
            }

            return -1;
        }

        private static int FindBranchIndex(ImmutableArray<TypeModel> branches, TypeModel branch)
        {
            for (int index = 0; index < branches.Length; index++)
            {
                if (ReferenceEquals(branches[index], branch))
                {
                    return index;
                }
            }

            return -1;
        }

        private static string BuildSchema(RecordModel root)
        {
            var builder = new StringBuilder();
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            AppendRecordSchema(builder, root, emitted);
            return builder.ToString();
        }

        private static string BuildParsingCanonicalForm(RecordModel root)
        {
            var builder = new StringBuilder();
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            AppendCanonicalRecord(builder, root, emitted);
            return builder.ToString();
        }

        private static void AppendCanonicalRecord(StringBuilder builder, RecordModel record, HashSet<string> emitted)
        {
            if (!emitted.Add(record.FullName))
            {
                AppendJsonString(builder, record.FullName);
                return;
            }

            builder.Append("{\"name\":");
            AppendJsonString(builder, record.FullName);
            builder.Append(",\"type\":\"record\",\"fields\":[");
            for (int index = 0; index < record.Members.Length; index++)
            {
                if (index != 0)
                {
                    builder.Append(',');
                }

                builder.Append("{\"name\":");
                AppendJsonString(builder, record.Members[index].AvroName);
                builder.Append(",\"type\":");
                AppendCanonicalType(builder, record.Members[index].Type, emitted);
                builder.Append('}');
            }

            builder.Append("]}");
        }

        private static void AppendCanonicalType(StringBuilder builder, TypeModel type, HashSet<string> emitted)
        {
            switch (type.Kind)
            {
                case TypeKindModel.Null:
                    builder.Append("\"null\"");
                    return;
                case TypeKindModel.Boolean:
                    builder.Append("\"boolean\"");
                    return;
                case TypeKindModel.Int:
                case TypeKindModel.Date:
                case TypeKindModel.TimeMilliseconds:
                    builder.Append("\"int\"");
                    return;
                case TypeKindModel.Long:
                case TypeKindModel.TimeMicroseconds:
                case TypeKindModel.TimestampMilliseconds:
                case TypeKindModel.TimestampMicroseconds:
                case TypeKindModel.LocalTimestampMilliseconds:
                case TypeKindModel.LocalTimestampMicroseconds:
                    builder.Append("\"long\"");
                    return;
                case TypeKindModel.Float:
                    builder.Append("\"float\"");
                    return;
                case TypeKindModel.Double:
                    builder.Append("\"double\"");
                    return;
                case TypeKindModel.Bytes:
                case TypeKindModel.Decimal:
                    builder.Append("\"bytes\"");
                    return;
                case TypeKindModel.String:
                case TypeKindModel.Uuid:
                    builder.Append("\"string\"");
                    return;
                case TypeKindModel.Array:
                case TypeKindModel.List:
                    builder.Append("{\"type\":\"array\",\"items\":");
                    AppendCanonicalType(builder, type.Item!, emitted);
                    builder.Append('}');
                    return;
                case TypeKindModel.Map:
                    builder.Append("{\"type\":\"map\",\"values\":");
                    AppendCanonicalType(builder, type.Item!, emitted);
                    builder.Append('}');
                    return;
                case TypeKindModel.Nullable:
                case TypeKindModel.Union:
                    builder.Append('[');
                    for (int index = 0; index < type.Branches.Length; index++)
                    {
                        if (index != 0)
                        {
                            builder.Append(',');
                        }

                        AppendCanonicalType(builder, type.Branches[index], emitted);
                    }

                    builder.Append(']');
                    return;
                case TypeKindModel.Record:
                    AppendCanonicalRecord(builder, type.Record!, emitted);
                    return;
                case TypeKindModel.Enum:
                    if (!emitted.Add(type.FullName!))
                    {
                        AppendJsonString(builder, type.FullName!);
                        return;
                    }

                    builder.Append("{\"name\":");
                    AppendJsonString(builder, type.FullName!);
                    builder.Append(",\"type\":\"enum\",\"symbols\":[");
                    for (int index = 0; index < type.Symbols.Length; index++)
                    {
                        if (index != 0)
                        {
                            builder.Append(',');
                        }

                        AppendJsonString(builder, type.Symbols[index]);
                    }

                    builder.Append("]}");
                    return;
                default:
                    throw new InvalidOperationException("Unsupported canonical schema type.");
            }
        }

        private static long ComputeParsingFingerprint64(string parsingCanonicalForm)
        {
            const ulong Empty = 0xC15D213AA4D7A795UL;
            Span<ulong> table = stackalloc ulong[256];
            for (int index = 0; index < table.Length; index++)
            {
                ulong value = (ulong)index;
                for (int bit = 0; bit < 8; bit++)
                {
                    value = (value >> 1) ^ (Empty & unchecked(0UL - (value & 1)));
                }

                table[index] = value;
            }

            ulong fingerprint = Empty;
            foreach (byte value in Encoding.UTF8.GetBytes(parsingCanonicalForm))
            {
                fingerprint = (fingerprint >> 8) ^ table[(byte)(fingerprint ^ value)];
            }

            return unchecked((long)fingerprint);
        }

        private static void AppendRecordSchema(StringBuilder builder, RecordModel record, HashSet<string> emitted)
        {
            if (!emitted.Add(record.FullName))
            {
                AppendJsonString(builder, record.FullName);
                return;
            }

            builder.Append("{\"type\":\"record\",\"name\":");
            AppendJsonString(builder, record.AvroName);
            if (!string.IsNullOrEmpty(record.AvroNamespace))
            {
                builder.Append(",\"namespace\":");
                AppendJsonString(builder, record.AvroNamespace);
            }

            builder.Append(",\"fields\":[");
            for (int index = 0; index < record.Members.Length; index++)
            {
                if (index != 0)
                {
                    builder.Append(',');
                }

                MemberModel member = record.Members[index];
                builder.Append("{\"name\":");
                AppendJsonString(builder, member.AvroName);
                builder.Append(",\"type\":");
                AppendTypeSchema(builder, member.Type, emitted);
                if (!member.Aliases.IsDefaultOrEmpty)
                {
                    builder.Append(",\"aliases\":[");
                    for (int aliasIndex = 0; aliasIndex < member.Aliases.Length; aliasIndex++)
                    {
                        if (aliasIndex != 0)
                        {
                            builder.Append(',');
                        }

                        AppendJsonString(builder, member.Aliases[aliasIndex]);
                    }

                    builder.Append(']');
                }

                if (member.DefaultJson is not null)
                {
                    builder.Append(",\"default\":").Append(member.DefaultJson);
                }

                builder.Append('}');
            }

            builder.Append("]}");
        }

        private static void AppendTypeSchema(StringBuilder builder, TypeModel type, HashSet<string> emitted)
        {
            switch (type.Kind)
            {
                case TypeKindModel.Boolean:
                    builder.Append("\"boolean\"");
                    return;
                case TypeKindModel.Int:
                    builder.Append("\"int\"");
                    return;
                case TypeKindModel.Long:
                    builder.Append("\"long\"");
                    return;
                case TypeKindModel.Float:
                    builder.Append("\"float\"");
                    return;
                case TypeKindModel.Double:
                    builder.Append("\"double\"");
                    return;
                case TypeKindModel.Bytes:
                    builder.Append("\"bytes\"");
                    return;
                case TypeKindModel.String:
                    builder.Append("\"string\"");
                    return;
                case TypeKindModel.Null:
                    builder.Append("\"null\"");
                    return;
                case TypeKindModel.Array:
                case TypeKindModel.List:
                    builder.Append("{\"type\":\"array\",\"items\":");
                    AppendTypeSchema(builder, type.Item!, emitted);
                    builder.Append('}');
                    return;
                case TypeKindModel.Map:
                    builder.Append("{\"type\":\"map\",\"values\":");
                    AppendTypeSchema(builder, type.Item!, emitted);
                    builder.Append('}');
                    return;
                case TypeKindModel.Nullable:
                case TypeKindModel.Union:
                    builder.Append('[');
                    for (int index = 0; index < type.Branches.Length; index++)
                    {
                        if (index != 0)
                        {
                            builder.Append(',');
                        }

                        AppendTypeSchema(builder, type.Branches[index], emitted);
                    }

                    builder.Append(']');
                    return;
                case TypeKindModel.Record:
                    AppendRecordSchema(builder, type.Record!, emitted);
                    return;
                case TypeKindModel.Enum:
                    if (!emitted.Add(type.FullName!))
                    {
                        AppendJsonString(builder, type.FullName!);
                        return;
                    }

                    int separator = type.FullName!.LastIndexOf('.');
                    string enumName = separator < 0 ? type.FullName : type.FullName.Substring(separator + 1);
                    string enumNamespace = separator < 0 ? string.Empty : type.FullName.Substring(0, separator);
                    builder.Append("{\"type\":\"enum\",\"name\":");
                    AppendJsonString(builder, enumName!);
                    if (enumNamespace.Length != 0)
                    {
                        builder.Append(",\"namespace\":");
                        AppendJsonString(builder, enumNamespace);
                    }

                    builder.Append(",\"symbols\":[");
                    for (int index = 0; index < type.Symbols.Length; index++)
                    {
                        if (index != 0)
                        {
                            builder.Append(',');
                        }

                        AppendJsonString(builder, type.Symbols[index]);
                    }

                    builder.Append("]}");
                    return;
                case TypeKindModel.Date:
                    builder.Append("{\"type\":\"int\",\"logicalType\":\"date\"}");
                    return;
                case TypeKindModel.TimeMilliseconds:
                    builder.Append("{\"type\":\"int\",\"logicalType\":\"time-millis\"}");
                    return;
                case TypeKindModel.TimeMicroseconds:
                case TypeKindModel.TimestampMilliseconds:
                case TypeKindModel.TimestampMicroseconds:
                case TypeKindModel.LocalTimestampMilliseconds:
                case TypeKindModel.LocalTimestampMicroseconds:
                    builder.Append("{\"type\":\"long\",\"logicalType\":\"").Append(type.LogicalTypeName).Append("\"}");
                    return;
                case TypeKindModel.Uuid:
                    builder.Append("{\"type\":\"string\",\"logicalType\":\"uuid\"}");
                    return;
                case TypeKindModel.Decimal:
                    builder.Append("{\"type\":\"bytes\",\"logicalType\":\"decimal\",\"precision\":")
                        .Append(type.Precision).Append(",\"scale\":").Append(type.Scale).Append('}');
                    return;
                default:
                    throw new InvalidOperationException("Unsupported schema type.");
            }
        }

        private static string EmitTypeMetadata(TypeModel type)
        {
            var builder = new StringBuilder();
            builder.Append("new global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoType(")
                .Append(KindExpression(type.Kind));
            if (type.Item is not null)
            {
                builder.Append(", item: ").Append(EmitTypeMetadata(type.Item));
            }

            if (!type.Branches.IsDefaultOrEmpty)
            {
                builder.Append(", branches: new global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoType[] { ");
                foreach (TypeModel branch in type.Branches)
                {
                    builder.Append(EmitTypeMetadata(branch)).Append(", ");
                }

                builder.Append('}');
            }

            if (type.FullName is not null)
            {
                builder.Append(", fullName: ").Append(Literal(type.FullName));
            }

            if (type.Record is not null)
            {
                builder.Append(", fields: ").Append(type.SymbolType).Append(".AvroCodec.Fields");
            }

            if (!type.Symbols.IsDefaultOrEmpty)
            {
                builder.Append(", symbols: ").Append(EmitStringArray(type.Symbols));
            }

            if (type.Kind == TypeKindModel.Decimal)
            {
                builder.Append(", precision: ").Append(type.Precision).Append(", scale: ").Append(type.Scale);
            }

            builder.Append(')');
            return builder.ToString();
        }

        private static string KindExpression(TypeKindModel kind)
        {
            string runtimeKind = kind switch
            {
                TypeKindModel.List => "Array",
                TypeKindModel.Nullable => "Union",
                _ => kind.ToString()
            };
            return "global::Dekaf.SchemaRegistry.Avro.Poco.AvroPocoTypeKind." + runtimeKind;
        }

        private static string EmitDefault(TypeModel type, string json)
        {
            using var document = JsonDocument.Parse(json);
            return EmitDefault(type, document.RootElement);
        }

        private static string EmitDefault(TypeModel type, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                return "default!";
            }

            if (type.Kind is TypeKindModel.Nullable or TypeKindModel.Union)
            {
                return EmitDefault(type.Branches[0], value);
            }

            return type.Kind switch
            {
                TypeKindModel.Boolean => value.GetBoolean() ? "true" : "false",
                TypeKindModel.Int => value.GetInt32().ToString(CultureInfo.InvariantCulture),
                TypeKindModel.Long => value.GetInt64().ToString(CultureInfo.InvariantCulture) + "L",
                TypeKindModel.Float => value.GetSingle().ToString("R", CultureInfo.InvariantCulture) + "F",
                TypeKindModel.Double => value.GetDouble().ToString("R", CultureInfo.InvariantCulture) + "D",
                TypeKindModel.String => Literal(value.GetString()!),
                TypeKindModel.Bytes => EmitBytesDefault(value.GetString()!),
                TypeKindModel.Enum => type.SymbolType + "." + EscapeIdentifier(value.GetString()!),
                _ => throw new InvalidOperationException("Collection, record, union, and logical defaults require an explicit supported scalar default.")
            };
        }

        private static string EmitBytesDefault(string value)
        {
            var builder = new StringBuilder("new byte[] { ");
            for (int index = 0; index < value.Length; index++)
            {
                if (value[index] > byte.MaxValue)
                {
                    throw new InvalidOperationException("Avro bytes defaults must contain only Unicode code points 0 through 255.");
                }

                if (index != 0)
                {
                    builder.Append(", ");
                }

                builder.Append("(byte)").Append((int)value[index]);
            }

            return builder.Append(" }").ToString();
        }

        private static void AppendJsonString(StringBuilder builder, string value)
        {
            builder.Append('"');
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (character < ' ')
                        {
                            builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(character);
                        }

                        break;
                }
            }

            builder.Append('"');
        }

        private static string Literal(string value)
        {
            return SymbolDisplay.FormatLiteral(value, quote: true);
        }

        private static string EmitStringArray(ImmutableArray<string> values)
        {
            return values.IsDefaultOrEmpty
                ? "global::System.Array.Empty<string>()"
                : "new string[] { " + string.Join(", ", values.Select(Literal)) + " }";
        }

        private static string GetAccessibility(INamedTypeSymbol symbol)
        {
            return symbol.DeclaredAccessibility switch
            {
                Accessibility.Public => "public",
                Accessibility.Internal => "internal",
                _ => "internal"
            };
        }

        private static string GetDeclaration(INamedTypeSymbol symbol)
        {
            if (symbol.IsRecord)
            {
                if (symbol.TypeKind != TypeKind.Struct)
                {
                    return "partial record";
                }

                return symbol.IsReadOnly ? "readonly partial record struct" : "partial record struct";
            }

            if (symbol.TypeKind == TypeKind.Struct)
            {
                return symbol.IsReadOnly ? "readonly partial struct" : "partial struct";
            }

            return "partial class";
        }

        private static string EscapeIdentifier(string name)
        {
            return "@" + name;
        }
    }

    private sealed class RecordModel
    {
        internal RecordModel(
            INamedTypeSymbol symbol,
            string avroName,
            string avroNamespace,
            string fullName,
            ImmutableArray<MemberModel> members,
            bool hasBoundedConstructionAllocations)
        {
            Symbol = symbol;
            AvroName = avroName;
            AvroNamespace = avroNamespace;
            FullName = fullName;
            Members = members;
            HasBoundedConstructionAllocations = hasBoundedConstructionAllocations;
            TypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        internal INamedTypeSymbol Symbol
        {
            get;
        }
        internal string AvroName
        {
            get;
        }
        internal string AvroNamespace
        {
            get;
        }
        internal string FullName
        {
            get;
        }
        internal ImmutableArray<MemberModel> Members
        {
            get;
        }
        internal bool HasBoundedConstructionAllocations
        {
            get;
        }
        internal string TypeName
        {
            get;
        }
    }

    private sealed class MemberModel
    {
        internal MemberModel(
            string clrName,
            string avroName,
            ImmutableArray<string> aliases,
            string? defaultJson,
            int order,
            long sourceOrder,
            string clrType,
            TypeModel type)
        {
            ClrName = clrName;
            AvroName = avroName;
            Aliases = aliases;
            DefaultJson = defaultJson;
            Order = order;
            SourceOrder = sourceOrder;
            ClrType = clrType;
            Type = type;
        }

        internal string ClrName
        {
            get;
        }
        internal string AvroName
        {
            get;
        }
        internal ImmutableArray<string> Aliases
        {
            get;
        }
        internal string? DefaultJson
        {
            get;
        }
        internal int Order
        {
            get;
        }
        internal long SourceOrder
        {
            get;
        }
        internal string ClrType
        {
            get;
        }
        internal TypeModel Type
        {
            get;
        }
    }

    private sealed class TypeModel
    {
        private TypeModel(TypeKindModel kind, string symbolType)
        {
            Kind = kind;
            SymbolType = symbolType;
        }

        internal TypeKindModel Kind
        {
            get; private set;
        }
        internal string SymbolType
        {
            get;
        }
        internal TypeModel? Item
        {
            get; private set;
        }
        internal ImmutableArray<TypeModel> Branches
        {
            get; private set;
        }
        internal RecordModel? Record
        {
            get; private set;
        }
        internal string? FullName
        {
            get; private set;
        }
        internal ImmutableArray<string> Symbols
        {
            get; private set;
        }
        internal int Precision
        {
            get; private set;
        }
        internal int Scale
        {
            get; private set;
        }
        internal bool IsValueType => IsValueTypeOverride ??
            Kind is not (TypeKindModel.String or TypeKindModel.Bytes or TypeKindModel.Record or TypeKindModel.Array or TypeKindModel.List or TypeKindModel.Map or TypeKindModel.Union);
        private bool? IsValueTypeOverride
        {
            get; set;
        }
        internal string? LogicalTypeName => Kind switch
        {
            TypeKindModel.Date => "date",
            TypeKindModel.TimeMilliseconds => "time-millis",
            TypeKindModel.TimeMicroseconds => "time-micros",
            TypeKindModel.TimestampMilliseconds => "timestamp-millis",
            TypeKindModel.TimestampMicroseconds => "timestamp-micros",
            TypeKindModel.LocalTimestampMilliseconds => "local-timestamp-millis",
            TypeKindModel.LocalTimestampMicroseconds => "local-timestamp-micros",
            TypeKindModel.Uuid => "uuid",
            TypeKindModel.Decimal => "decimal",
            _ => null
        };

        internal bool IsTemporal => Kind is TypeKindModel.TimeMilliseconds or TypeKindModel.TimeMicroseconds or
            TypeKindModel.TimestampMilliseconds or TypeKindModel.TimestampMicroseconds or
            TypeKindModel.LocalTimestampMilliseconds or TypeKindModel.LocalTimestampMicroseconds;

        internal static TypeModel Primitive(TypeKindModel kind, string symbolType = "global::System.Object")
        {
            return new(kind, symbolType);
        }

        internal static TypeModel Collection(TypeKindModel kind, string symbolType, TypeModel item)
        {
            return new(kind, symbolType)
            {
                Item = item
            };
        }

        internal static TypeModel Nullable(string symbolType, TypeModel inner)
        {
            return new(TypeKindModel.Nullable, symbolType)
            {
                Branches = ImmutableArray.Create(Primitive(TypeKindModel.Null), inner.WithoutNullable())
            };
        }

        internal static TypeModel Union(string symbolType, ImmutableArray<TypeModel> branches)
        {
            return new(TypeKindModel.Union, symbolType)
            {
                Branches = branches
            };
        }

        internal static TypeModel CreateRecord(string symbolType, RecordModel record, bool isValueType)
        {
            return new(TypeKindModel.Record, symbolType)
            {
                Record = record,
                FullName = record.FullName,
                IsValueTypeOverride = isValueType
            };
        }

        internal static TypeModel Enum(string symbolType, string fullName, ImmutableArray<string> symbols)
        {
            return new(TypeKindModel.Enum, symbolType)
            {
                FullName = fullName,
                Symbols = symbols
            };
        }

        internal static TypeModel Decimal(string symbolType, int precision, int scale)
        {
            return new(TypeKindModel.Decimal, symbolType)
            {
                Precision = precision,
                Scale = scale
            };
        }

        internal TypeModel WithoutNullable()
        {
            return Kind == TypeKindModel.Nullable
            ? Branches.First(static branch => branch.Kind != TypeKindModel.Null)
            : this;
        }
    }

    private enum TypeKindModel
    {
        Null,
        Boolean,
        Int,
        Long,
        Float,
        Double,
        Bytes,
        String,
        Record,
        Enum,
        Array,
        List,
        Map,
        Nullable,
        Union,
        Date,
        // Temporal names match AvroPocoTypeKind members, which KindExpression emits by name.
        TimeMilliseconds,
        TimeMicroseconds,
        TimestampMilliseconds,
        TimestampMicroseconds,
        LocalTimestampMilliseconds,
        LocalTimestampMicroseconds,
        Uuid,
        Decimal
    }

    private static AttributeData? GetAttribute(ISymbol symbol, string metadataName)
    {
        return symbol.GetAttributes().FirstOrDefault(attribute =>
            string.Equals(attribute.AttributeClass?.ToDisplayString(), metadataName, StringComparison.Ordinal));
    }

    private static string? GetNamedString(AttributeData? attribute, string name)
    {
        return attribute?.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value.Value as string;
    }

    private static int GetNamedInt(AttributeData? attribute, string name, int fallback = 0)
    {
        if (attribute is null)
        {
            return fallback;
        }

        foreach (KeyValuePair<string, TypedConstant> pair in attribute.NamedArguments)
        {
            if (pair.Key == name && pair.Value.Value is int value)
            {
                return value;
            }
        }

        return fallback;
    }

    private static ImmutableArray<string> GetNamedStrings(AttributeData? attribute, string name)
    {
        if (attribute is null)
        {
            return ImmutableArray<string>.Empty;
        }

        foreach (KeyValuePair<string, TypedConstant> pair in attribute.NamedArguments)
        {
            if (pair.Key != name || pair.Value.Kind != TypedConstantKind.Array)
            {
                continue;
            }

            return pair.Value.Values.Select(static value => (string)value.Value!).ToImmutableArray();
        }

        return ImmutableArray<string>.Empty;
    }

    private static ImmutableArray<ITypeSymbol> GetNamedTypes(AttributeData? attribute, string name)
    {
        if (attribute is null)
        {
            return ImmutableArray<ITypeSymbol>.Empty;
        }

        foreach (KeyValuePair<string, TypedConstant> pair in attribute.NamedArguments)
        {
            if (pair.Key != name || pair.Value.Kind != TypedConstantKind.Array)
            {
                continue;
            }

            return pair.Value.Values.Select(static value => (ITypeSymbol)value.Value!).ToImmutableArray();
        }

        return ImmutableArray<ITypeSymbol>.Empty;
    }
}
