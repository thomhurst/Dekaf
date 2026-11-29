using System.Runtime.CompilerServices;
using System.Text;
using Jsonata.Net.Native;
using Jsonata.Net.Native.Json;

namespace Dekaf.SchemaRegistry.Jsonata;

/// <summary>
/// Executes Schema Registry JSONata transform and condition rules over JSON codec payloads.
/// </summary>
/// <remarks>
/// Compiled queries are cached per rule and are safe for concurrent evaluation. Binary Avro and
/// Protobuf payloads require codec-level object conversion and are rejected explicitly.
/// </remarks>
public sealed class JsonataSchemaRegistryRuleHandler : ISchemaRegistryRuleTransformResultHandler
{
    private const int MaxRetainedOutputBufferSize = 1024 * 1024;

    /// <summary>
    /// The Schema Registry rule type handled by this implementation.
    /// </summary>
    public const string RuleType = "JSONATA";

    private static readonly UTF8Encoding s_strictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [ThreadStatic]
    private static byte[]? s_threadOutputBuffer;

    private readonly ConditionalWeakTable<SchemaRule, CompiledRule> _rules = new();

    /// <inheritdoc />
    public string Type => RuleType;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> TransformSerializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleHandlerContext context)
    {
        return Transform(payload, context, out _);
    }

    /// <inheritdoc />
    public ReadOnlyMemory<byte> TransformDeserializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleHandlerContext context)
    {
        return Transform(payload, context, out _);
    }

    /// <inheritdoc />
    public ReadOnlyMemory<byte> TransformDeserializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleHandlerContext context,
        out bool payloadChanged)
    {
        return Transform(payload, context, out payloadChanged);
    }

    private ReadOnlyMemory<byte> Transform(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleHandlerContext context,
        out bool payloadChanged)
    {
        ArgumentNullException.ThrowIfNull(context);
        payloadChanged = false;

        SchemaRule rule = context.Rule;
        if (context.PayloadContext.PayloadFormat != SchemaRegistryPayloadFormat.Json)
        {
            throw new SchemaRegistryRuleException(
                $"JSONata rule '{rule.Name}' requires a JSON payload; " +
                $"'{context.PayloadContext.PayloadFormat}' is not supported.");
        }

        JToken result;
        try
        {
            var input = JToken.Parse(s_strictUtf8.GetString(payload.Span));
            CompiledRule compiledRule = _rules.GetValue(rule, static configuredRule => Compile(configuredRule));
            if (compiledRule.PreservesPayloadRepresentation)
            {
                return payload;
            }

            result = compiledRule.Query.Eval(input);
        }
        catch (DecoderFallbackException exception)
        {
            throw Failure(rule, "payload is not valid UTF-8", exception);
        }
        catch (JsonParseException exception)
        {
            throw Failure(rule, "payload is not valid JSON", exception);
        }
        catch (JsonataException exception)
        {
            string position = exception.Position is { } value
                ? $" at position {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : string.Empty;
            throw Failure(rule, $"evaluation failed with {exception.Code}{position}", exception);
        }

        if (rule.Kind == SchemaRuleKind.Condition)
        {
            if (result.Type != JTokenType.Boolean)
            {
                throw new SchemaRegistryRuleException(
                    $"JSONata condition rule '{rule.Name}' must evaluate to a boolean value, " +
                    $"but returned {FormatType(result.Type)}.");
            }

            if (!(bool)result)
            {
                throw new SchemaRegistryRuleException($"JSONata condition rule '{rule.Name}' evaluated to false.");
            }

            return payload;
        }

        if (result.Type == JTokenType.Undefined)
        {
            throw new SchemaRegistryRuleException(
                $"JSONata transform rule '{rule.Name}' evaluated to undefined.");
        }

        if (result.Type == JTokenType.Function)
        {
            throw new SchemaRegistryRuleException(
                $"JSONata transform rule '{rule.Name}' returned a function instead of a JSON value.");
        }

        // Encoding may overwrite the reusable buffer that also backs the input.
        // Only the compiled identity shortcut can certify transform preservation.
        payloadChanged = true;
        return Encode(result.ToFlatString());
    }

    private static CompiledRule Compile(SchemaRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Expr))
        {
            throw new SchemaRegistryRuleException($"JSONata rule '{rule.Name}' has no expression.");
        }

        try
        {
            ReadOnlySpan<char> expression = rule.Expr.AsSpan().Trim();
            return new CompiledRule(
                new JsonataQuery(rule.Expr),
                rule.Kind == SchemaRuleKind.Transform && expression is ['$']);
        }
        catch (JsonataException exception)
        {
            string position = exception.Position is { } value
                ? $" at position {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : string.Empty;
            throw Failure(rule, $"expression is invalid ({exception.Code}{position})", exception);
        }
    }

    private static ReadOnlyMemory<byte> Encode(string json)
    {
        int byteCount = s_strictUtf8.GetByteCount(json);
        byte[]? buffer = s_threadOutputBuffer;
        if (byteCount > MaxRetainedOutputBufferSize)
        {
            buffer = GC.AllocateUninitializedArray<byte>(byteCount);
        }
        else if (buffer is null || buffer.Length < byteCount)
        {
            buffer = GC.AllocateUninitializedArray<byte>(Math.Max(byteCount, 256));
            s_threadOutputBuffer = buffer;
        }

        int length = s_strictUtf8.GetBytes(json, buffer);
        return buffer.AsMemory(0, length);
    }

    private static SchemaRegistryRuleException Failure(
        SchemaRule rule,
        string reason,
        Exception exception)
    {
        return new($"JSONata rule '{rule.Name}' {reason}.", exception);
    }

    private static string FormatType(JTokenType type)
    {
        return type.ToString().ToLowerInvariant();
    }

    private sealed record CompiledRule(JsonataQuery Query, bool PreservesPayloadRepresentation);
}
