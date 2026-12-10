using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.BenchmarkFixtures;

/// <summary>
/// Runs every unit benchmark fixture's <c>[GlobalSetup]</c> and <c>[GlobalCleanup]</c> once.
/// Many fixtures bind private product members by reflection; a changed signature still compiles
/// but fails at setup, which no other PR lane would otherwise notice.
/// </summary>
// Fixtures attach ActivityListeners, start producers and drain loops, and register arena pool allowances.
// The group keeps them away from the rest of the suite but lets them overlap each other: a few spend
// seconds in accumulator disposal, so running them one at a time would take about 30 seconds.
[ParallelGroup("UnitBenchmarkFixtures")]
public sealed class UnitBenchmarkSetupTests
{
    private const string UnitNamespace = "Dekaf.Benchmarks.Benchmarks.Unit";
    private const string AttributeNamespace = "BenchmarkDotNet.Attributes.";

    // The benchmarks compile their own copies of this project's protobuf fixtures, and Google.Protobuf
    // keeps process-wide state keyed by message name. Loading the fixtures, with Dekaf and every other
    // non-framework dependency, into their own context keeps those copies away from the rest of the suite.
    private static readonly Lazy<Assembly> s_benchmarksAssembly = new(() =>
        new FixtureLoadContext(AppContext.BaseDirectory)
            .LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "Dekaf.Benchmarks.dll")));

    // Unit fixtures that need a broker or Docker, by class name. Every current fixture runs in-process.
    private static readonly HashSet<string> s_externalDependencyFixtures = new(StringComparer.Ordinal);

    public static IEnumerable<string> UnitFixtures()
    {
        foreach (Type type in s_benchmarksAssembly.Value.GetTypes())
        {
            if (type.Namespace == UnitNamespace
                && type is { IsClass: true, IsAbstract: false, IsPublic: true, ContainsGenericParameters: false }
                && !s_externalDependencyFixtures.Contains(type.Name)
                && GetAttributedMethods(type, "BenchmarkAttribute").Length > 0)
            {
                yield return type.Name;
            }
        }
    }

    [Test]
    public async Task UnitFixtures_AreDiscovered()
    {
        // Guards against a discovery change that silently yields no test cases.
        await Assert.That(UnitFixtures()).Contains("AccumulatorAppendBenchmarks");
    }

    [Test]
    [MethodDataSource(nameof(UnitFixtures))]
    public async Task GlobalSetupAndCleanup_Succeed(string fixture)
    {
        Type type = s_benchmarksAssembly.Value.GetType($"{UnitNamespace}.{fixture}", throwOnError: true)!;
        MethodInfo[] setups = GetAttributedMethods(type, "GlobalSetupAttribute");
        MethodInfo[] cleanups = GetAttributedMethods(type, "GlobalCleanupAttribute");

        // BenchmarkDotNet uses a targeted setup or cleanup for a benchmark when one exists, otherwise the
        // untargeted one. Run each distinct pair once instead of once per benchmark method.
        HashSet<(MethodInfo? Setup, MethodInfo? Cleanup)> pairs = [];
        foreach (MethodInfo benchmark in GetAttributedMethods(type, "BenchmarkAttribute"))
        {
            pairs.Add((SelectFor(setups, "GlobalSetupAttribute", benchmark), SelectFor(cleanups, "GlobalCleanupAttribute", benchmark)));
        }

        foreach ((MethodInfo? setup, MethodInfo? cleanup) in pairs)
        {
            await RunOnceAsync(type, setup, cleanup);
        }
    }

    private static async Task RunOnceAsync(Type type, MethodInfo? setup, MethodInfo? cleanup)
    {
        object instance = Invoke(type, $"{type.Name} constructor", () => Activator.CreateInstance(type)!);
        try
        {
            AssignFirstParameterValues(type, instance);

            if (setup is not null)
            {
                await InvokeAsync(type, setup, instance);
            }
        }
        catch
        {
            // Release what a partial setup created.
            try
            {
                await CleanupAsync(type, cleanup, instance);
            }
            catch (Exception)
            {
                // The setup failure is the one to report.
            }

            throw;
        }

        await CleanupAsync(type, cleanup, instance);
    }

    private static async Task CleanupAsync(Type type, MethodInfo? cleanup, object instance)
    {
        try
        {
            if (cleanup is not null)
            {
                await InvokeAsync(type, cleanup, instance);
            }
        }
        finally
        {
            (instance as IDisposable)?.Dispose();
        }
    }

    private static void AssignFirstParameterValues(Type type, object instance)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (MemberInfo member in type.GetMembers(Flags))
        {
            Type? memberType = member switch
            {
                PropertyInfo property => property.PropertyType,
                FieldInfo field => field.FieldType,
                _ => null,
            };

            if (memberType is null)
            {
                continue;
            }

            object? value;
            if (FindAttribute(member, "ParamsAttribute") is { } values)
            {
                value = GetProperty<object?[]>(values, "Values")[0];
            }
            else if (FindAttribute(member, "ParamsSourceAttribute") is { } source)
            {
                value = FirstSourceValue(type, instance, GetProperty<string>(source, "Name"));
            }
            else if (FindAttribute(member, "ParamsAllValuesAttribute") is not null)
            {
                value = FirstOfAllValues(memberType);
            }
            else
            {
                continue;
            }

            value = ConvertParameterValue(value, memberType);
            if (member is PropertyInfo propertyInfo)
            {
                propertyInfo.SetValue(propertyInfo.SetMethod!.IsStatic ? null : instance, value);
            }
            else
            {
                var fieldInfo = (FieldInfo)member;
                fieldInfo.SetValue(fieldInfo.IsStatic ? null : instance, value);
            }
        }
    }

    private static object? FirstSourceValue(Type type, object instance, string name)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        MemberInfo source = type.GetMember(name, Flags).Single();
        object? values = source switch
        {
            MethodInfo method => method.Invoke(method.IsStatic ? null : instance, null),
            PropertyInfo property => property.GetValue(property.GetMethod!.IsStatic ? null : instance),
            FieldInfo field => field.GetValue(field.IsStatic ? null : instance),
            _ => throw new InvalidOperationException($"{type.Name}.{name} is not a supported [ParamsSource] member."),
        };

        IEnumerator enumerator = ((IEnumerable)values!).GetEnumerator();
        return enumerator.MoveNext()
            ? enumerator.Current
            : throw new InvalidOperationException($"{type.Name}.{name} returned no parameter values.");
    }

    // Mirrors the order BenchmarkDotNet enumerates [ParamsAllValues]: null, then false or the first enum value.
    private static object? FirstOfAllValues(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is not null)
        {
            return null;
        }

        if (type == typeof(bool))
        {
            return false;
        }

        if (type.IsEnum)
        {
            return Enum.GetValues(type).GetValue(0);
        }

        throw new InvalidOperationException($"[ParamsAllValues] does not support {type}.");
    }

    // [Params] stores attribute constants (for example int for a long or double member).
    private static object? ConvertParameterValue(object? value, Type memberType)
    {
        Type target = Nullable.GetUnderlyingType(memberType) ?? memberType;
        if (value is null || target.IsInstanceOfType(value))
        {
            return value;
        }

        return target.IsEnum ? Enum.ToObject(target, value) : Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task InvokeAsync(Type type, MethodInfo method, object instance)
    {
        object? result = Invoke(type, $"{type.Name}.{method.Name}", () => method.Invoke(instance, BindingFlags.DoNotWrapExceptions, null, null, null));
        try
        {
            switch (result)
            {
                case Task task:
                    await task;
                    break;
                case ValueTask valueTask:
                    await valueTask;
                    break;
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{type.Name}.{method.Name} failed: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    private static T Invoke<T>(Type type, string step, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            Exception cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            if (cause is TypeInitializationException { InnerException: { } initializerFailure })
            {
                cause = initializerFailure;
            }

            throw new InvalidOperationException($"{step} failed: {cause.GetType().Name}: {cause.Message}", cause);
        }
    }

    private static MethodInfo? SelectFor(MethodInfo[] candidates, string attributeName, MethodInfo benchmark)
    {
        MethodInfo? untargeted = null;
        foreach (MethodInfo candidate in candidates)
        {
            string[] targets = GetProperty<string[]?>(FindAttribute(candidate, attributeName)!, "Targets") ?? [];
            if (targets.Length == 0)
            {
                untargeted = candidate;
            }
            else if (Array.IndexOf(targets, benchmark.Name) >= 0)
            {
                return candidate;
            }
        }

        return untargeted;
    }

    private static MethodInfo[] GetAttributedMethods(Type type, string attributeName)
    {
        return type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => FindAttribute(method, attributeName) is not null)
            .ToArray();
    }

    // The fixtures' BenchmarkDotNet is a separate copy inside their load context, so match attributes by name.
    private static object? FindAttribute(MemberInfo member, string attributeName)
    {
        foreach (object attribute in member.GetCustomAttributes(inherit: true))
        {
            if (attribute.GetType().FullName == AttributeNamespace + attributeName)
            {
                return attribute;
            }
        }

        return null;
    }

    private static T GetProperty<T>(object attribute, string name)
    {
        return (T)attribute.GetType().GetProperty(name)!.GetValue(attribute)!;
    }

    private sealed class FixtureLoadContext(string directory) : AssemblyLoadContext("UnitBenchmarkFixtures")
    {
        private readonly string _frameworkDirectory = RuntimeEnvironment.GetRuntimeDirectory();

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Share framework assemblies with the default context; load every other dependency privately.
            string fileName = assemblyName.Name + ".dll";
            string path = Path.Combine(directory, fileName);
            return File.Exists(path) && !File.Exists(Path.Combine(_frameworkDirectory, fileName))
                ? LoadFromAssemblyPath(path)
                : null;
        }
    }
}
