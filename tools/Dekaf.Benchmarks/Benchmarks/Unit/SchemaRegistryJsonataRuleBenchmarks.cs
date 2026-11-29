using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Jsonata;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Guards no-rule and disabled-rule allocations while reporting enabled JSONata cost separately.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class SchemaRegistryJsonataRuleBenchmarks
{
    private static readonly byte[] s_payload = """{"left":20,"right":22}"""u8.ToArray();

    private readonly SchemaRegistryRuleExecutor _executor =
        new([new JsonataSchemaRegistryRuleHandler()]);
    private readonly SchemaRegistryRuleContext _withoutRules = CreateContext(rule: null);
    private readonly SchemaRegistryRuleContext _disabledRule = CreateContext(CreateRule(disabled: true));
    private readonly SchemaRegistryRuleContext _activeRule = CreateContext(CreateRule(disabled: false));
    private readonly SchemaRegistryRuleContext _identityReadRule = CreateContext(new SchemaRule
    {
        Name = "jsonata-identity-benchmark",
        Kind = SchemaRuleKind.Transform,
        Mode = SchemaRuleMode.Read,
        Type = JsonataSchemaRegistryRuleHandler.RuleType,
        Expr = "$"
    });

    [GlobalSetup]
    public void WarmEnabledPath()
    {
        _ = ActiveJsonataRule();
        _ = IdentityJsonataReadRule();
    }

    [Benchmark(Baseline = true)]
    public ReadOnlyMemory<byte> NoJsonataRule()
    {
        return _executor.TransformSerializedPayload(s_payload, _withoutRules);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> DisabledJsonataRule()
    {
        return _executor.TransformSerializedPayload(s_payload, _disabledRule);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> ActiveJsonataRule()
    {
        return _executor.TransformSerializedPayload(s_payload, _activeRule);
    }

    [Benchmark]
    public ReadOnlyMemory<byte> IdentityJsonataReadRule()
    {
        return _executor.TransformDeserializedPayload(s_payload, _identityReadRule);
    }

    private static SchemaRegistryRuleContext CreateContext(SchemaRule? rule)
    {
        return new()
        {
            Topic = "benchmark-topic",
            Component = SerializationComponent.Value,
            SchemaId = 1,
            Subject = "benchmark-topic-value",
            Schema = new Schema
            {
                SchemaType = SchemaType.Json,
                SchemaString = "{}",
                RuleSet = rule is null
                    ? null
                    : new SchemaRuleSet
                    {
                        DomainRules = [rule],
                        HasFixedRuleCollections = true
                    }
            },
            PayloadFormat = SchemaRegistryPayloadFormat.Json
        };
    }

    private static SchemaRule CreateRule(bool disabled)
    {
        return new()
        {
            Name = "jsonata-benchmark",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.Write,
            Type = JsonataSchemaRegistryRuleHandler.RuleType,
            Expr = "$merge([$, {'sum': left + right}])",
            Disabled = disabled
        };
    }
}
