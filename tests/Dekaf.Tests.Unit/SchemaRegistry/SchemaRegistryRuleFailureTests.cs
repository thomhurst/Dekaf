using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>Whether a failed Schema Registry rule counts as caused by the record in the hosted consumers.</summary>
public sealed class SchemaRegistryRuleFailureTests
{
    // Schema Registry responses have fixed rule collections, which the executor runs through a cached plan.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MissingHandler_IsNotCausedByRecord(bool fixedRules)
    {
        SchemaRegistryRuleException failure = FailRead([], "ENCRYPT", onFailure: null, fixedRules);

        await Assert.That(failure.Message).Contains("No Schema Registry rule handler is registered");
        await AssertStopsAsync(failure);
    }

    [Test]
    [Arguments("true", "AUDIT", null)]
    [Arguments("false", null, "AUDIT")]
    public async Task MissingAction_IsNotCausedByRecord(string expression, string? onSuccess, string? onFailure)
    {
        SchemaRegistryRuleException failure = FailRead(
            [new CelSchemaRegistryRuleHandler()], "CEL", onFailure,
            fixedRules: true, expression, onSuccess);

        await Assert.That(failure.Message).Contains("No Schema Registry rule action is registered");
        await AssertStopsAsync(failure);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FalseCondition_IsCausedByRecord(bool fixedRules)
    {
        SchemaRegistryRuleException failure = FailRead(
            [new CelSchemaRegistryRuleHandler()], "CEL", onFailure: null,
            fixedRules, expression: "false");

        await Assert.That(failure.Message).Contains("evaluated to false");
        await Assert.That(DeserializationFailure.IsCausedByRecord(Wrap(failure))).IsTrue();
        await Assert.That(DeserializationFailure.IsTransient(Wrap(failure))).IsFalse();
    }

    internal static SchemaRegistryRuleException FailMissingHandler()
    {
        return FailRead([], "ENCRYPT", onFailure: null, fixedRules: true);
    }

    internal static SchemaRegistryRuleException FailMissingAction()
    {
        return FailRead([], "ENCRYPT", onFailure: "AUDIT", fixedRules: true);
    }

    internal static async Task AssertStopsAsync(SchemaRegistryRuleException failure)
    {
        await Assert.That(DeserializationFailure.IsCausedByRecord(Wrap(failure))).IsFalse();
        await Assert.That(DeserializationFailure.IsTransient(Wrap(failure))).IsFalse();
    }

    private static SchemaRegistryRuleException FailRead(
        ISchemaRegistryRuleHandler[] handlers,
        string ruleType,
        string? onFailure,
        bool fixedRules,
        string? expression = null,
        string? onSuccess = null)
    {
        var executor = new SchemaRegistryRuleExecutor(handlers);
        var context = new SchemaRegistryRuleContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            SchemaId = 1,
            PayloadFormat = SchemaRegistryPayloadFormat.Json,
            Schema = new Schema
            {
                SchemaType = SchemaType.Json,
                SchemaString = "{}",
                RuleSet = new SchemaRuleSet
                {
                    HasFixedRuleCollections = fixedRules,
                    DomainRules =
                    [
                        new SchemaRule
                        {
                            Name = "orders-rule",
                            Kind = SchemaRuleKind.Condition,
                            Mode = SchemaRuleMode.Read,
                            Type = ruleType,
                            Expr = expression,
                            OnSuccess = onSuccess,
                            OnFailure = onFailure
                        }
                    ]
                }
            }
        };

        try
        {
            _ = executor.TransformDeserializedPayload("{}"u8.ToArray(), context);
        }
        catch (SchemaRegistryRuleException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("The rule did not fail.");
    }

    private static RecordDeserializationException Wrap(Exception cause)
    {
        return new RecordDeserializationException(DeserializationExceptionOrigin.Value, new TopicPartition("orders", 0),
            0, 0, TimestampType.CreateTime, null, null, [], cause);
    }
}
