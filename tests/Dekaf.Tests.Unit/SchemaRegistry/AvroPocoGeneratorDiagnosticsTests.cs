using System.Collections.Immutable;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.SchemaRegistry.Avro.Poco.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroPocoGeneratorDiagnosticsTests
{
    private static readonly MetadataReference[] s_platformReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(static path => MetadataReference.CreateFromFile(path))
        .Append(MetadataReference.CreateFromFile(typeof(AvroRecordAttribute).Assembly.Location))
        .ToArray();

    [Test]
    public async Task Generator_ReportsInvalidShapesAtBuildTime()
    {
        (string Id, string Declaration)[] cases =
        [
            ("DKAVRO001", "[AvroRecord] public class Value { public int Id { get; set; } }"),
            ("DKAVRO002", "[AvroRecord] public partial class Value { public Uri Link { get; set; } = null!; }"),
            ("DKAVRO003", "[AvroRecord] public partial class Value { [AvroField(Order=0)] public int A { get; set; } [AvroField(Order=0)] public int B { get; set; } }"),
            ("DKAVRO004", "[AvroRecord] public partial class Value { [AvroField(DefaultJson=\"null\")] public int Id { get; set; } }"),
            ("DKAVRO004", "[AvroRecord] public partial class Value { [AvroField(DefaultJson=\"\\\"00000000-0000-0000-0000-000000000000\\\"\")] public Guid Id { get; set; } }"),
            ("DKAVRO005", "[AvroRecord] public partial class Value { public Value Next { get; set; } = null!; }"),
            ("DKAVRO006", "[AvroRecord] public partial class Value { public int Id { get; } }"),
            ("DKAVRO007", "[AvroRecord] public partial class Value<T> { public int Id { get; set; } }"),
            ("DKAVRO008", "[AvroRecord] public partial class Value { [AvroField(Name=\"same\")] public int A { get; set; } [AvroField(Name=\"same\")] public int B { get; set; } }"),
            ("DKAVRO009", "[AvroRecord] public partial class Value { [AvroField(UnionTypes=new[] { typeof(string), typeof(Guid) })] public object Data { get; set; } = null!; }"),
            ("DKAVRO010", "[AvroRecord(Name=\"not-valid\")] public partial class Value { public int Id { get; set; } }"),
            ("DKAVRO011", "[AvroRecord] public abstract partial class Value { public int Id { get; set; } }"),
            ("DKAVRO012", "[AvroRecord] public partial class Value { public First A { get; set; } = new(); public Second B { get; set; } = new(); } [AvroRecord(Name=\"Shared\", Namespace=\"Example\")] public partial class First { public int Id { get; set; } } [AvroRecord(Name=\"Shared\", Namespace=\"Example\")] public partial class Second { public string Name { get; set; } = string.Empty; }"),
            ("DKAVRO012", "[AvroRecord] public partial class Value { public Other.Status A { get; set; } public Collision B { get; set; } = new(); } [AvroRecord(Name=\"Status\", Namespace=\"Other\")] public partial class Collision { public int Id { get; set; } } namespace Other { public enum Status { Ready } }"),
            ("DKAVRO010", "[AvroRecord] public partial class Value { public Status State { get; set; } } public enum Status { Café }"),
            ("DKAVRO014", "[AvroRecord] public partial class Value { public Status State { get; set; } } public enum Status { First = 1, Second = 1 }"),
            ("DKAVRO015", "[AvroRecord] public partial class Value { public Status State { get; set; } } public enum Status { }"),
            ("DKAVRO009", "[AvroRecord] public partial class Value { [AvroField(UnionTypes=new[] { typeof(Base), typeof(Derived) })] public object Data { get; set; } = null!; } [AvroRecord] public partial class Base { public int Id { get; set; } } [AvroRecord] public partial class Derived : Base { public string Name { get; set; } = string.Empty; }"),
            ("DKAVRO002", "[AvroRecord] public partial class Value { [AvroField(UnionTypes=new[] { typeof(int), typeof(string) })] public object Data { get; set; } = null!; }"),
            ("DKAVRO002", "[AvroRecord] public partial class Value { [AvroField(UnionTypes=new Type[] { typeof(string), null })] public object Data { get; set; } = null!; }"),
            ("DKAVRO013", "public class Base { public int Id { get; set; } } [AvroRecord] public partial class Value : Base { public string Name { get; set; } = string.Empty; }")
        ];

        foreach ((string id, string declaration) in cases)
        {
            ImmutableArray<Diagnostic> diagnostics = RunGenerator(declaration);
            await Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == id))
                .IsTrue()
                .Because($"Expected {id}, got: {string.Join(", ", diagnostics.Select(static diagnostic => diagnostic.Id))}");
        }
    }

    [Test]
    [Arguments("int[,]")]
    [Arguments("byte[,]")]
    [Arguments("int[,,]")]
    [Arguments("int[][,]")]
    [Arguments("int[,][]")]
    [Arguments("System.Collections.Generic.List<byte[,]>")]
    [Arguments("System.Collections.Generic.Dictionary<string, int[,]>")]
    public async Task Generator_RejectsUnsupportedArrayShapes(string typeName)
    {
        GeneratorDriverRunResult result = RunGeneratorResult(
            $"[AvroRecord] public partial class Value {{ public {typeName} Items {{ get; set; }} = null!; }}");
        Diagnostic[] diagnostics = result.Diagnostics.Where(static diagnostic => diagnostic.Id == "DKAVRO002").ToArray();

        await Assert.That(diagnostics).IsNotEmpty();
        await Assert.That(diagnostics.Any(static diagnostic =>
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage().Contains("only single-dimensional zero-based (SZ) arrays are supported", StringComparison.Ordinal)))
            .IsTrue();
        await Assert.That(result.Results.Single().GeneratedSources).IsEmpty();
    }

    [Test]
    [Arguments("byte[][]")]
    [Arguments("int[][]")]
    [Arguments("int[][][]")]
    [Arguments("byte[]?[]?")]
    [Arguments("int?[][]")]
    [Arguments("System.Collections.Generic.List<int[][]>")]
    [Arguments("System.Collections.Generic.Dictionary<string, byte[][]>")]
    [Arguments("System.Collections.Generic.List<int[]>[]")]
    public async Task Generator_JaggedArrays_Compile(string typeName)
    {
        var compilation = CSharpCompilation.Create(
            "JaggedArrayCompilation",
            [CSharpSyntaxTree.ParseText(
                "using Dekaf.SchemaRegistry.Avro.Poco; " +
                $"[AvroRecord] public partial class Value {{ public {typeName} Items {{ get; set; }} = null!; }}")],
            s_platformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AvroPocoGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics);
        Diagnostic[] errors = output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(driver.GetRunResult().Results.Single().GeneratedSources.Length).IsEqualTo(1);
        await Assert.That(errors).IsEmpty().Because(string.Join(Environment.NewLine, errors.Select(static error => error.ToString())));
    }

    [Test]
    [Arguments("System.Collections.Generic.List<string?>?")]
    [Arguments("System.Collections.Generic.List<string?>")]
    [Arguments("string?[]?")]
    [Arguments("System.Collections.Generic.Dictionary<string, string?>?")]
    [Arguments("System.Collections.Generic.List<Child?>")]
    [Arguments("System.Collections.Generic.List<System.Collections.Generic.List<string?>?>")]
    [Arguments("System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string?>?>")]
    [Arguments("System.Collections.Generic.List<int?>")]
    public async Task Generator_NullableCollectionElements_CompileWithoutWarnings(string typeName)
    {
        var compilation = CSharpCompilation.Create(
            "NullableElementCompilation",
            [CSharpSyntaxTree.ParseText(
                "using Dekaf.SchemaRegistry.Avro.Poco; " +
                $"[AvroRecord] public partial class Value {{ public {typeName} Items {{ get; set; }} = null!; }} " +
                "[AvroRecord] public partial class Child { public int Id { get; set; } }")],
            s_platformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AvroPocoGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics);
        Diagnostic[] problems = output.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
            .ToArray();

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(problems).IsEmpty().Because(string.Join(Environment.NewLine, problems.Select(static problem => problem.ToString())));
    }

    [Test]
    [Arguments("public Child Item { get; set; } = new();", "[AvroRecord(Namespace = \"\")] public partial class Child { public int Id { get; set; } }", "Child")]
    [Arguments("public Child Item { get; set; } = new();", "[AvroRecord] public partial class Child { public int Id { get; set; } }", "Child")]
    [Arguments("public Models.Child Item { get; set; } = new();", "namespace Models { [AvroRecord(Namespace = \"\")] public partial class Child { public int Id { get; set; } } }", "Child")]
    [Arguments("public Status Item { get; set; }", "public enum Status { Ready }", "Status")]
    [Arguments("public Status? Item { get; set; }", "public enum Status { Ready }", "Status")]
    [Arguments("public Child[] Item { get; set; } = [];", "[AvroRecord] public partial class Child { public int Id { get; set; } }", "Child")]
    [Arguments("public System.Collections.Generic.List<Child> Item { get; set; } = [];", "[AvroRecord] public partial class Child { public int Id { get; set; } }", "Child")]
    [Arguments("public System.Collections.Generic.Dictionary<string, Status> Item { get; set; } = [];", "public enum Status { Ready }", "Status")]
    [Arguments("[AvroField(UnionTypes = new[] { typeof(Child), typeof(string) })] public object? Item { get; set; }", "[AvroRecord] public partial class Child { public int Id { get; set; } }", "Child")]
    public async Task Generator_RejectsNullNamespaceInsideNamespacedRecord(
        string member,
        string declaration,
        string fullName)
    {
        GeneratorDriverRunResult runResult = RunGeneratorResult(
            "[AvroRecord(Namespace = \"com.acme\")] public partial class Root { " + member + " } " + declaration);
        Diagnostic diagnostic = runResult.Diagnostics.Single(item => item.Id == "DKAVRO016");

        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostic.GetMessage()).IsEqualTo(
            $"Member 'Item' uses Avro type '{fullName}' with an empty namespace inside namespace 'com.acme'; " +
            "assign a non-empty namespace to the nested type or an empty namespace to the enclosing record");
        await Assert.That(diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan))
            .IsEqualTo("Item");
        await Assert.That(runResult.Results.Single().GeneratedSources.Any(static source =>
            source.HintName.StartsWith("global__Root_", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Generator_RejectsNullNamespaceReferenceAfterNamespaceChanges()
    {
        GeneratorDriverRunResult runResult = RunGeneratorResult(
            "[AvroRecord] public partial class Root { public Child First { get; set; } = new(); public Container Next { get; set; } = new(); } " +
            "[AvroRecord] public partial class Child { public int Id { get; set; } } " +
            "[AvroRecord(Namespace = \"com.acme\")] public partial class Container { public Child Item { get; set; } = new(); }");

        await Assert.That(runResult.Diagnostics.Any(static diagnostic => diagnostic.Id == "DKAVRO016")).IsTrue();
        await Assert.That(runResult.Results.Single().GeneratedSources.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments("DateTimeOffset", "local-timestamp-millis")]
    [Arguments("DateTime", "time-millis")]
    [Arguments("DateTime", "timestamp-nanos")]
    [Arguments("TimeOnly", "timestamp-millis")]
    [Arguments("TimeSpan", "local-timestamp-micros")]
    public async Task Generator_RejectsTemporalLogicalTypeForOtherClrType(string typeName, string logicalType)
    {
        ImmutableArray<Diagnostic> diagnostics = RunGenerator(
            $"[AvroRecord] public partial class Value {{ [AvroField(LogicalType = \"{logicalType}\")] public {typeName} When {{ get; set; }} }}");

        await Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Id == "DKAVRO002" &&
                diagnostic.GetMessage().Contains($"logical type '{logicalType}' is not supported for this CLR type", StringComparison.Ordinal)))
            .IsTrue()
            .Because(string.Join(", ", diagnostics.Select(static diagnostic => diagnostic.GetMessage())));
    }

    [Test]
    [Arguments("DateTime", "timestamp-millis")]
    [Arguments("DateTime", "local-timestamp-millis")]
    [Arguments("DateTime?", "local-timestamp-micros")]
    [Arguments("DateTimeOffset", "timestamp-millis")]
    [Arguments("TimeOnly", "time-millis")]
    [Arguments("TimeSpan", "time-micros")]
    public async Task Generator_AcceptsTemporalLogicalTypeUnits(string typeName, string logicalType)
    {
        ImmutableArray<Diagnostic> diagnostics = RunGenerator(
            $"[AvroRecord] public partial class Value {{ [AvroField(LogicalType = \"{logicalType}\")] public {typeName} When {{ get; set; }} }}");

        await Assert.That(diagnostics).IsEmpty();
    }

    [Test]
    public async Task Generator_SupportedPublicContract_ReportsNoDekafDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = RunGenerator(
            "[AvroRecord] public partial class Value { " +
            "private readonly int _state; public int Id { get; set; } " +
            "public string Hidden { get; private set; } = string.Empty; }");

        await Assert.That(diagnostics.Any(static diagnostic =>
                diagnostic.Id.StartsWith("DKAVRO", StringComparison.Ordinal)))
            .IsFalse()
            .Because($"Supported declaration must not report diagnostics, got: " +
                $"{string.Join(", ", diagnostics.Select(static diagnostic => diagnostic.Id))}");
    }

    [Test]
    public async Task Generator_UsesUniqueHintNamesForCollidingSanitizedTypeNames()
    {
        const string Declaration =
            "namespace A.B { [AvroRecord] public partial class C_D { public int Id { get; set; } } } " +
            "namespace A.B_C { [AvroRecord] public partial class D { public int Id { get; set; } } }";

        GeneratorDriverRunResult runResult = RunGeneratorResult(Declaration);
        ImmutableArray<GeneratedSourceResult> generatedSources = runResult.Results.Single().GeneratedSources;

        await Assert.That(runResult.Diagnostics).IsEmpty();
        await Assert.That(generatedSources.Count).IsEqualTo(2);
        await Assert.That(generatedSources.Select(static source => source.HintName).Distinct().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task Generator_StopsCollectionWritesAfterOverflow()
    {
        const string Declaration =
            "[AvroRecord] public partial class Collections { " +
            "public int[] Values { get; set; } = []; " +
            "public System.Collections.Generic.Dictionary<string, int> Mappings { get; set; } = []; }";

        GeneratorDriverRunResult runResult = RunGeneratorResult(Declaration);
        string generated = runResult.Results.Single().GeneratedSources.Single().SourceText.ToString();
        int overflowChecks = generated.Split(
            "if (writer.WrittenCount == int.MaxValue)",
            StringSplitOptions.None).Length - 1;

        await Assert.That(runResult.Diagnostics).IsEmpty();
        await Assert.That(overflowChecks).IsEqualTo(4);
    }

    [Test]
    public async Task Generator_OrdersImplicitMembersAcrossPartialDeclarations()
    {
        GeneratorDriverRunResult runResult = RunGeneratorResult(
            ("First.cs", "[AvroRecord] public partial class Value { public int Zeta { get; set; } }"),
            ("Second.cs", "public partial class Value { public int Alpha { get; set; } }"));
        string generated = runResult.Results.Single().GeneratedSources.Single().SourceText.ToString();

        await Assert.That(runResult.Diagnostics).IsEmpty();
        await Assert.That(generated.IndexOf("\\\"Zeta\\\"", StringComparison.Ordinal))
            .IsLessThan(generated.IndexOf("\\\"Alpha\\\"", StringComparison.Ordinal));
    }

    private static ImmutableArray<Diagnostic> RunGenerator(string declaration)
    {
        return RunGeneratorResult(declaration).Diagnostics;
    }

    private static GeneratorDriverRunResult RunGeneratorResult(string declaration)
    {
        return RunGeneratorResult(("Test.cs", declaration));
    }

    private static GeneratorDriverRunResult RunGeneratorResult(params (string Path, string Declaration)[] declarations)
    {
        IEnumerable<SyntaxTree> syntaxTrees = declarations.Select(static declaration => CSharpSyntaxTree.ParseText(
            "using System; using Dekaf.SchemaRegistry.Avro.Poco; " + declaration.Declaration,
            new CSharpParseOptions(LanguageVersion.Preview),
            declaration.Path));
        var compilation = CSharpCompilation.Create(
            "GeneratorDiagnostics",
            syntaxTrees,
            s_platformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AvroPocoGenerator());

        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }
}
