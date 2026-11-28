using System.Text;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryCelRuleTests
{
    [Test]
    public async Task SizeConditional_DefersValueProducingBranches()
    {
        var memberIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var memberPaths = new List<byte[][]>();
        var usedMemberIndexes = new HashSet<int>();
        var sizedMemberIndexes = new HashSet<int>();

        _ = CompiledValidationRule.Compile(
            new ValidationRule
            {
                Name = "conditional-size",
                Expr = "size(has(this.large) ? this.small : this.other) > 0"
            },
            memberIndexes,
            memberPaths,
            usedMemberIndexes,
            sizedMemberIndexes: sizedMemberIndexes);

        await Assert.That(sizedMemberIndexes).DoesNotContain(memberIndexes["large"]);
        await Assert.That(sizedMemberIndexes).DoesNotContain(memberIndexes["small"]);
        await Assert.That(sizedMemberIndexes).DoesNotContain(memberIndexes["other"]);
    }

    [Test]
    public async Task ConditionRule_AllowsPayload_WhenExpressionIsTrue()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "allow-payments",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            """
            topic == "orders" &&
            subject == "orders-value" &&
            schemaId == 42 &&
            component == "value" &&
            metadata("owner") == "payments" &&
            hasTag("$.card", "PII")
            """));

        byte[] payload = "approved"u8.ToArray();
        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(payload, CreateContext(schema));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task ConditionRule_BlocksPayload_WhenExpressionIsFalse()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "block-non-payments",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "metadata.owner == \"fraud\" || topic == \"audit\""));

        await Assert.That(() => executor.TransformSerializedPayload("payload"u8.ToArray(), CreateContext(schema)))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("block-non-payments")
            .And
            .WithMessageContaining("false");
    }

    [Test]
    public async Task TransformRule_ReturnsStringResult_WhenSupported()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "replace",
            SchemaRuleKind.Transform,
            SchemaRuleMode.Write,
            "metadata(\"replacement\")"));

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload("plain"u8.ToArray(), CreateContext(schema));

        await Assert.That(Encoding.UTF8.GetString(result.Span)).IsEqualTo("rewritten");
    }

    [Test]
    public async Task TransformRules_RespectWriteAndReadDirection()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(
            CreateCelRule("write-rule", SchemaRuleKind.Transform, SchemaRuleMode.Write, "\"write\""),
            CreateCelRule("read-rule", SchemaRuleKind.Transform, SchemaRuleMode.Read, "\"read\""));

        ReadOnlyMemory<byte> writeResult = executor.TransformSerializedPayload("payload"u8.ToArray(), CreateContext(schema));
        ReadOnlyMemory<byte> readResult = executor.TransformDeserializedPayload("payload"u8.ToArray(), CreateContext(schema));

        await Assert.That(Encoding.UTF8.GetString(writeResult.Span)).IsEqualTo("write");
        await Assert.That(Encoding.UTF8.GetString(readResult.Span)).IsEqualTo("read");
    }

    [Test]
    public async Task DisabledCelRule_IsIgnored()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "disabled",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "false",
            disabled: true));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(payload, CreateContext(schema));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task TransformRule_BooleanResult_FailsClearly()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "unsupported-transform",
            SchemaRuleKind.Transform,
            SchemaRuleMode.Write,
            "schemaId == 42"));

        await Assert.That(() => executor.TransformSerializedPayload("payload"u8.ToArray(), CreateContext(schema)))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("unsupported-transform")
            .And
            .WithMessageContaining("only string transform results are supported");
    }

    [Test]
    public async Task UnsupportedIdentifier_FailsClearly()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "unsupported-identifier",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "message.card == true"));

        await Assert.That(() => executor.TransformSerializedPayload("""{"card":true}"""u8.ToArray(), CreateContext(schema)))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("message.card");
    }

    [Test]
    public async Task MessageVariable_RequiresUtf8Payload()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "utf8",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "message == \"payload\""));

        await Assert.That(() => executor.TransformSerializedPayload(new byte[] { 0xFF }, CreateContext(schema)))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("valid UTF-8");
    }

    [Test]
    public async Task FunctionArguments_AreValidated()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "bad-function",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "metadata(\"owner\", \"extra\") == \"payments\""));

        await Assert.That(() => executor.TransformSerializedPayload("payload"u8.ToArray(), CreateContext(schema)))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("expects 1 argument");
    }

    [Test]
    public async Task LogicalOperators_ShortCircuitUnsupportedExpressions()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "short-circuit",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "true || unsupported.identifier == true"));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(payload, CreateContext(schema));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task StringFunctionsAndContextIdentifiers_AreEvaluated()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "context-check",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            """
            contains(message, "pay") &&
            startsWith(payload, "pay") &&
            endsWith(message, "load") &&
            hasMetadata("owner") &&
            format == "Json" &&
            payloadFormat == "Json" &&
            rule.name == "context-check" &&
            rule.type == "CEL" &&
            rule.mode == "Write" &&
            rule.kind == "Condition"
            """));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(payload, CreateContext(schema));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task Utf8MessageComparisons_AcceptFreshEqualContextStrings()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "fresh-context",
            SchemaRuleKind.Condition,
            SchemaRuleMode.Write,
            "message == topic && contains(message, topic) && startsWith(message, topic) && endsWith(message, topic)"));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(
            payload,
            CreateContext(schema, new string("payload".AsSpan())));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task Utf8Transform_ReusesFreshEqualContextStringByContent()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        Schema schema = CreateSchema(CreateCelRule(
            "fresh-context-transform",
            SchemaRuleKind.Transform,
            SchemaRuleMode.Write,
            "topic"));
        byte[] payload = "payload"u8.ToArray();

        _ = executor.TransformSerializedPayload(payload, CreateContext(schema, new string("payload".AsSpan())));
        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(
            payload,
            CreateContext(schema, new string("payload".AsSpan())));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task Utf8Transform_OutputSurvivesConditionCacheWraparound()
    {
        var executor = new SchemaRegistryRuleExecutor([new CelSchemaRegistryRuleHandler()]);
        var rules = new SchemaRule[10];
        rules[0] = CreateCelRule(
            "context-transform",
            SchemaRuleKind.Transform,
            SchemaRuleMode.Write,
            "topic");
        for (int index = 1; index < rules.Length; index++)
        {
            rules[index] = CreateCelRule(
                $"condition-{index}",
                SchemaRuleKind.Condition,
                SchemaRuleMode.Write,
                $"message != \"literal-{index}\"");
        }

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(
            "payload"u8.ToArray(),
            CreateContext(CreateSchema(rules), "transformed-topic"));

        await Assert.That(Encoding.UTF8.GetString(result.Span)).IsEqualTo("transformed-topic");
    }

    [Test]
    public async Task TransformDeserializedPayload_EvictedInputSlot_ReportsChanged()
    {
        // A dedicated thread starts with an empty eight-slot output cache.
        (string Before, string After, bool AliasesInput, bool PayloadChanged) result = await Task.Factory.StartNew(() =>
        {
            var handler = new CelSchemaRegistryRuleHandler();
            for (char literal = 'A'; literal <= 'H'; literal++)
            {
                _ = handler.TransformDeserializedPayload(
                    ReadOnlyMemory<byte>.Empty, CreateHandlerContext($"\"{literal}\""));
            }

            ReadOnlyMemory<byte> input = handler.TransformDeserializedPayload(
                ReadOnlyMemory<byte>.Empty, CreateHandlerContext("\"A\""));
            string before = Encoding.UTF8.GetString(input.Span);
            ReadOnlyMemory<byte> output = handler.TransformDeserializedPayload(
                input, CreateHandlerContext("\"I\""), out bool payloadChanged);
            return (Before: before, After: Encoding.UTF8.GetString(output.Span),
                AliasesInput: input.Equals(output), PayloadChanged: payloadChanged);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Assert.That(result.Before).IsEqualTo("A");
        await Assert.That(result.After).IsEqualTo("I");
        await Assert.That(result.AliasesInput).IsTrue();
        await Assert.That(result.PayloadChanged).IsTrue();
    }

    [Test]
    [Arguments("message", SchemaRuleKind.Transform)]
    [Arguments("payload", SchemaRuleKind.Transform)]
    [Arguments("true", SchemaRuleKind.Condition)]
    public async Task TransformDeserializedPayload_PreservedRepresentation_ReportsUnchanged(
        string expression, SchemaRuleKind kind)
    {
        var handler = new CelSchemaRegistryRuleHandler();
        byte[] input = "payload"u8.ToArray();
        ReadOnlyMemory<byte> output = handler.TransformDeserializedPayload(
            input, CreateHandlerContext(expression, kind), out bool payloadChanged);

        await Assert.That(payloadChanged).IsFalse();
        await Assert.That(output.Equals(input.AsMemory())).IsTrue();
    }

    private static SchemaRegistryRuleHandlerContext CreateHandlerContext(
        string expression, SchemaRuleKind kind = SchemaRuleKind.Transform)
    {
        SchemaRule rule = CreateCelRule("result", kind, SchemaRuleMode.Read, expression);
        return new SchemaRegistryRuleHandlerContext
        {
            PayloadContext = CreateContext(CreateSchema(rule)),
            Rule = rule,
            Direction = SchemaRegistryRuleDirection.Read
        };
    }

    private static SchemaRegistryRuleContext CreateContext(Schema schema, string topic = "orders")
    {
        return new()
        {
            Topic = topic,
            Component = SerializationComponent.Value,
            SchemaId = 42,
            Subject = "orders-value",
            Schema = schema,
            PayloadFormat = SchemaRegistryPayloadFormat.Json
        };
    }

    private static Schema CreateSchema(params SchemaRule[] rules)
    {
        return new()
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.card"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                },
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["owner"] = "payments",
                    ["replacement"] = "rewritten"
                }
            },
            RuleSet = new SchemaRuleSet
            {
                EncodingRules = rules
            }
        };
    }

    private static SchemaRule CreateCelRule(
        string name,
        SchemaRuleKind kind,
        SchemaRuleMode mode,
        string expression,
        bool disabled = false)
    {
        return new()
        {
            Name = name,
            Kind = kind,
            Mode = mode,
            Type = "CEL",
            Expr = expression,
            Disabled = disabled
        };
    }
}
