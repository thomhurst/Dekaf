using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry.ProtobufFixtures;
using Dekaf.Tests.Unit.SchemaRegistry.ProtobufFixtures.Confluent;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using NSubstitute;

namespace Dekaf.Tests.Unit.SchemaRegistry;

// Exact allocation assertions hold several same-size ArrayPool<byte/int>.Shared rentals at once;
// the extras live in shared per-core stacks that any concurrent test can drain.
[NotInParallel]
public sealed class ProtobufInlineRuleValidatorTests
{
    [Test]
    public async Task Validate_ValidNestedPayload_Succeeds()
    {
        ValidationEnvelope message = CreateValidMessage();
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        validator.Validate(message.ToByteArray(), schemaId: 17, failFast: false);

        await Assert.That(message.HasNickname).IsFalse();
    }

    [Test]
    public async Task Validate_UnsetOneofAndProto2Optional_SkipsPresenceRules()
    {
        ValidationEnvelope message = CreateValidMessage();
        message.ClearContact();
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);
        var proto2 = new Proto2ValidationMessage();
        var proto2Validator = new ProtobufInlineRuleValidator(Proto2ValidationMessage.Descriptor);

        validator.Validate(message.ToByteArray(), schemaId: 17, failFast: false);
        proto2Validator.Validate(proto2.ToByteArray(), schemaId: 18, failFast: false);

        proto2.Value = 0;
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            proto2Validator.Validate(proto2.ToByteArray(), schemaId: 18, failFast: false));
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive-when-present");
        await Assert.That(exception.Violations[0].FieldPath).IsEqualTo("value");
    }

    [Test]
    public async Task Validate_KnownFieldWithWrongWireTypeRemainsUnknown()
    {
        byte[] payload = new byte[] { 10, 1, 0 };
        var validator = new ProtobufInlineRuleValidator(Proto2ValidationMessage.Descriptor);

        validator.Validate(payload, schemaId: 18, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_AbsentPresenceAwareScalarsUseDefaults()
    {
        var proto3Validator = new ProtobufInlineRuleValidator(ValidationPresenceEnvelope.Descriptor);
        var proto2Validator = new ProtobufInlineRuleValidator(Proto2PresenceValidationMessage.Descriptor);
        byte[] explicitEmptyWrapper = new byte[] { 42, 0 };
        proto3Validator.Validate(
            ReadOnlyMemory<byte>.Empty,
            schemaId: 17,
            failFast: false);
        proto3Validator.Validate(explicitEmptyWrapper, schemaId: 17, failFast: false);
        proto2Validator.Validate(
            ReadOnlyMemory<byte>.Empty,
            schemaId: 18,
            failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            proto3Validator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 17, failFast: false);
            proto3Validator.Validate(explicitEmptyWrapper, schemaId: 17, failFast: false);
            proto2Validator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MessageRootSizeCountsExposedFieldsWithoutAllocating()
    {
        var validator = new ProtobufInlineRuleValidator(ValidationRootSizeEnvelope.Descriptor);
        var populated = new ValidationRootSizeEnvelope
        {
            Nickname = string.Empty,
            Email = string.Empty
        };
        byte[] populatedPayload = populated.ToByteArray();

        validator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 17, failFast: false);
        validator.Validate(populatedPayload, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 17, failFast: false);
            validator.Validate(populatedPayload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_UnknownClosedEnumValueUsesDeclaredDefault()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, 6u << 3);
        WriteVarint(payload, 99);
        var validator = new ProtobufInlineRuleValidator(Proto2PresenceValidationMessage.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_PackedUnknownClosedEnumValueIsExcludedFromCollection()
    {
        var packed = new ArrayBufferWriter<byte>();
        WriteVarint(packed, 1);
        WriteVarint(packed, 99);
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, packed.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(Proto2PackedEnumValidationMessage.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_PackedUnknownClosedEnumValuesUseUnknownFieldEquality()
    {
        var leftPacked = new ArrayBufferWriter<byte>();
        WriteVarint(leftPacked, 1);
        WriteVarint(leftPacked, 99);
        var left = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(left, fieldNumber: 1, leftPacked.WrittenSpan);

        var rightPacked = new ArrayBufferWriter<byte>();
        WriteVarint(rightPacked, 99);
        WriteVarint(rightPacked, 1);
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 1, rightPacked.WrittenSpan);

        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(Proto2PackedEnumEqualityEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        rightPacked.Clear();
        WriteVarint(rightPacked, 100);
        WriteVarint(rightPacked, 1);
        right.Clear();
        WriteLengthDelimited(right, fieldNumber: 1, rightPacked.WrittenSpan);
        payload.Clear();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name)
            .IsEqualTo("packed-enum-message-equality");
    }

    [Test]
    public async Task Validate_Proto2FieldUsesImportedProto3EnumOpenness()
    {
        var packed = new ArrayBufferWriter<byte>();
        WriteVarint(packed, 1);
        WriteVarint(packed, 99);
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, 1u << 3);
        WriteVarint(payload, 99);
        WriteLengthDelimited(payload, fieldNumber: 2, packed.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(Proto2ImportedOpenEnumValidationMessage.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EncodedProto3DefaultUsesImplicitAbsence()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, 4u << 3);
        WriteVarint(payload, 0);
        var validator = new ProtobufInlineRuleValidator(ValidationPresenceEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var nonDefault = new ArrayBufferWriter<byte>();
        WriteVarint(nonDefault, 4u << 3);
        WriteVarint(nonDefault, 1);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(nonDefault.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name)
            .IsEqualTo("implicit-default-scalars-are-absent");
    }

    [Test]
    public async Task Validate_InvalidPayload_AggregatesPrecisePaths()
    {
        ValidationEnvelope message = CreateValidMessage();
        message.Age = 151;
        message.Name = string.Empty;
        message.Tags.Add("third");
        message.Children[0].Value = 0;
        message.ChildrenByName["primary"].Value = -1;
        message.ChildrenByName.Add("secondary", new ValidationChild { Value = 1 });
        message.Token = ByteString.CopyFrom([1, 2]);
        message.CreatedAt = Timestamp.FromDateTime(
            new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        message.Score = -1;
        message.Codes.Add(4);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        ValidationRulesFailedException exception = (await Assert.That(() =>
                validator.Validate(message.ToByteArray(), schemaId: 17, failFast: false))
            .Throws<ValidationRulesFailedException>())!;

        var failures = exception.Violations
            .Select(static violation => (violation.Rule.Name, violation.FieldPath))
            .ToHashSet();
        await Assert.That(failures).Contains(("age-upper-bound", ""));
        await Assert.That(failures).Contains(("name-required", "name"));
        await Assert.That(failures).Contains(("tag-limit", "tags"));
        await Assert.That(failures).Contains(("positive-child-value", "children[0]"));
        await Assert.That(failures).Contains(("positive-child-value", "children_by_name[\"primary\"]"));
        await Assert.That(failures).Contains(("child-map-size", "children_by_name"));
        await Assert.That(failures).Contains(("token-size", "token"));
        await Assert.That(failures).Contains(("token-value", "token"));
        await Assert.That(failures).Contains(("modern-date", "created_at"));
        await Assert.That(failures).Contains(("score-not-negative", "score"));
        await Assert.That(failures).Contains(("packed-code-count", "codes"));
    }

    [Test]
    public async Task Validate_FailFast_StopsAtMessageRule()
    {
        ValidationEnvelope message = CreateValidMessage();
        message.Age = 151;
        message.Name = string.Empty;
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        ValidationRulesFailedException exception = (await Assert.That(() =>
                validator.Validate(message.ToByteArray(), schemaId: 17, failFast: true))
            .Throws<ValidationRulesFailedException>())!;

        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age-upper-bound");
        await Assert.That(exception.Violations[0].FieldPath).IsEmpty();
    }

    [Test]
    public async Task Validate_MapMessageRule_EscapesStringKeyPath()
    {
        ValidationEnvelope message = CreateValidMessage();
        message.ChildrenByName.Clear();
        message.ChildrenByName.Add("quoted\"\\key", new ValidationChild { Value = 0 });
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        ValidationRulesFailedException exception = (await Assert.That(() =>
                validator.Validate(message.ToByteArray(), schemaId: 17, failFast: false))
            .Throws<ValidationRulesFailedException>())!;

        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].FieldPath)
            .IsEqualTo("children_by_name[\"quoted\\\"\\\\key\"]");
    }

    [Test]
    public async Task Validate_MapOnlyMessageGraphValidatesChildRules()
    {
        byte[] valid = new ValidationMapOnlyEnvelope
        {
            Children = { ["primary"] = new ValidationChild { Value = 1 } }
        }.ToByteArray();
        byte[] invalid = new ValidationMapOnlyEnvelope
        {
            Children = { ["primary"] = new ValidationChild { Value = 0 } }
        }.ToByteArray();
        var validator = new ProtobufInlineRuleValidator(ValidationMapOnlyEnvelope.Descriptor);

        validator.Validate(valid, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(valid, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        ValidationRulesFailedException exception = (await Assert.That(() =>
                validator.Validate(invalid, schemaId: 17, failFast: false))
            .Throws<ValidationRulesFailedException>())!;

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive-child-value");
        await Assert.That(exception.Violations[0].FieldPath).IsEqualTo("children[\"primary\"]");
    }

    [Test]
    public async Task Validate_MapMessageValueMergesRepeatedOccurrences()
    {
        var entry = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(entry, fieldNumber: 1, "merged"u8);
        WriteLengthDelimited(entry, fieldNumber: 2, [8, 1]);
        WriteLengthDelimited(entry, fieldNumber: 2, []);
        ValidationEnvelope message = CreateValidMessage();
        message.ChildrenByName.Clear();
        var payload = new ArrayBufferWriter<byte>();
        message.WriteTo(payload);
        WriteLengthDelimited(payload, fieldNumber: 6, entry.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_FloatingArithmeticPreservesFloatingOperands()
    {
        ValidationResult result = EvaluateTypedRule(
            "this + 1.0 > 0 && this - 1.0 < 0",
            ValidationCelValue.FromFloating(0.5d));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_FloatingValuesUseDoubleLiteralSemantics()
    {
        ValidationResult decimalFraction = EvaluateTypedRule(
            "this == 0.1 && this == 1e-1 && this != 0.10000000000000002",
            ValidationCelValue.FromFloating(0.1d));
        ValidationResult subnormal = EvaluateTypedRule(
            "this == 5e-324 && this > 0",
            ValidationCelValue.FromFloating(double.Epsilon));

        await Assert.That(decimalFraction.Boolean).IsTrue();
        await Assert.That(subnormal.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_NaNComparisonsAreAlwaysFalse()
    {
        ValidationResult result = EvaluateTypedRule(
            "this != this && !(this < 0) && !(this <= 0) && !(this > 0) && !(this >= 0)",
            ValidationCelValue.FromFloating(double.NaN));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_BytesLiteralDecodesHexEscapes()
    {
        ValidationResult result = EvaluateTypedRule(
            "this == b'\\xff\\x00'",
            ValidationCelValue.FromBytes(new byte[] { 0xff, 0x00 }));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_BytesLiteralDecodesEightDigitUnicodeEscapes()
    {
        ValidationResult result = EvaluateTypedRule(
            "this == b'\\U0001F600'",
            ValidationCelValue.FromBytes("😀"u8.ToArray()));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_TimestampIgnoresComponentsWithWrongWireType()
    {
        var timestamp = new ArrayBufferWriter<byte>();
        WriteVarint(timestamp, 1u << 3);
        WriteVarint(timestamp, 1_700_000_000);
        WriteLengthDelimited(timestamp, fieldNumber: 1, []);
        ValidationEnvelope message = CreateValidMessage();
        message.CreatedAt = null;
        var payload = new ArrayBufferWriter<byte>();
        message.WriteTo(payload);
        WriteLengthDelimited(payload, fieldNumber: 11, timestamp.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);

        await Assert.That(payload.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Validate_TimestampLiteralPreservesNanosecondPrecision()
    {
        ValidationResult oneNanosecond = EvaluateTypedRule(
            "this == timestamp('1970-01-01T00:00:00.000000001Z')",
            ValidationCelValue.FromNumber(0.000001m));
        ValidationResult oneHundredNanoseconds = EvaluateTypedRule(
            "this == timestamp('2020-01-01T01:00:00.0000001+01:00')",
            ValidationCelValue.FromNumber(1_577_836_800_000.0001m));

        await Assert.That(oneNanosecond.Boolean).IsTrue();
        await Assert.That(oneHundredNanoseconds.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_TemporalMessagesMergeComponentsAcrossOuterOccurrences()
    {
        var seconds = new ArrayBufferWriter<byte>();
        WriteVarint(seconds, 1u << 3);
        WriteVarint(seconds, 1_700_000_000);
        var nanos = new ArrayBufferWriter<byte>();
        WriteVarint(nanos, 2u << 3);
        WriteVarint(nanos, 5);
        var durationSeconds = new ArrayBufferWriter<byte>();
        WriteVarint(durationSeconds, 1u << 3);
        WriteVarint(durationSeconds, 1);

        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, seconds.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 1, nanos.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, durationSeconds.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, nanos.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationTemporalEnvelope.Descriptor);
        ValidationTemporalEnvelope parsed = ValidationTemporalEnvelope.Parser.ParseFrom(payload.WrittenSpan.ToArray());

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(parsed.CreatedAt.Seconds).IsEqualTo(1_700_000_000);
        await Assert.That(parsed.CreatedAt.Nanos).IsEqualTo(5);
        await Assert.That(parsed.Elapsed.Seconds).IsEqualTo(1);
        await Assert.That(parsed.Elapsed.Nanos).IsEqualTo(5);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MixedFloatingComparisonsPreserveExactIntegerBounds()
    {
        ValidationResult aboveTwoToThe53 = EvaluateTypedRule(
            "9007199254740993 > 9007199254740992.0",
            ValidationCelValue.FromNumber(0));
        ValidationResult belowTwoToThe64 = EvaluateTypedRule(
            "18446744073709551615 < 18446744073709551616.0",
            ValidationCelValue.FromNumber(0));
        ValidationResult exactAndSubnormal = EvaluateTypedRule(
            "9007199254740992 == 9007199254740992.0 && 0 < 5e-324 && -5e-324 < 0",
            ValidationCelValue.FromNumber(0));

        await Assert.That(aboveTwoToThe53.Boolean).IsTrue();
        await Assert.That(belowTwoToThe64.Boolean).IsTrue();
        await Assert.That(exactAndSubnormal.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_ProtobufMessageEqualityUsesWirePayload()
    {
        byte[] payload = new byte[] { 8, 1 };
        ValidationResult result = EvaluateTypedRule(
            "this == this",
            new ValidationCelValue(
                ValidationCelValueKind.Object,
                default,
                false,
                0,
                null,
                payload));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_JsonEqualityWithoutGenerationBypassesCache()
    {
        ValidationResult result = EvaluateTypedRule(
            "this == this",
            ValidationCelValue.FromJson("{\"value\":1}"u8.ToArray()));

        await Assert.That(result.Boolean).IsTrue();
    }

    [Test]
    public async Task Validate_ProtobufMergeAndOneofSemantics_AreAppliedBeforeRules()
    {
        ValidationEnvelope valid = CreateValidMessage();
        valid.ChildrenByName.Clear();
        var payload = new ArrayBufferWriter<byte>();
        valid.WriteTo(payload);
        WriteLengthDelimited(payload, fieldNumber: 14, [8, 1]);
        WriteLengthDelimited(payload, fieldNumber: 14, []);
        WriteLengthDelimited(payload, fieldNumber: 7, []);
        WriteLengthDelimited(payload, fieldNumber: 8, "active"u8);
        WriteLengthDelimited(payload, fieldNumber: 6, CreateMapEntry("duplicate", [8, 0]));
        WriteLengthDelimited(payload, fieldNumber: 6, CreateMapEntry("duplicate", [8, 1]));
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);

        await Assert.That(payload.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Validate_MessageEqualityUsesDecodedValues()
    {
        var left = new ArrayBufferWriter<byte>();
        WriteVarint(left, 8);
        WriteVarint(left, 1);
        WriteLengthDelimited(left, fieldNumber: 2, [8, 2]);
        WriteLengthDelimited(left, fieldNumber: 3, [1, 2]);
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 2, [8, 2]);
        WriteVarint(right, 8);
        WriteVarint(right, 0);
        WriteVarint(right, 8);
        WriteVarint(right, 1);
        WriteVarint(right, 3u << 3);
        WriteVarint(right, 1);
        WriteVarint(right, 3u << 3);
        WriteVarint(right, 2);
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationMessageEqualityEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(payload.WrittenCount).IsGreaterThan(0);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MessageEqualityUsesBitwiseFloatingSemantics()
    {
        var validator = new ProtobufInlineRuleValidator(ValidationMessageEqualityEnvelope.Descriptor);
        var positiveZero = new ArrayBufferWriter<byte>();
        WriteFixed64(positiveZero, fieldNumber: 4, 0x0000_0000_0000_0000);
        var negativeZero = new ArrayBufferWriter<byte>();
        WriteFixed64(negativeZero, fieldNumber: 4, 0x8000_0000_0000_0000);
        byte[] signedZeroPayload = CreateMessageEqualityPayload(positiveZero.WrittenSpan, negativeZero.WrittenSpan);
        var firstNaN = new ArrayBufferWriter<byte>();
        WriteFixed32(firstNaN, fieldNumber: 5, 0x7fc0_0001);
        var secondNaN = new ArrayBufferWriter<byte>();
        WriteFixed32(secondNaN, fieldNumber: 5, 0x7fc0_0002);
        byte[] nanPayload = CreateMessageEqualityPayload(firstNaN.WrittenSpan, secondNaN.WrittenSpan);

        ValidationRulesFailedException signedZeroException = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(signedZeroPayload, schemaId: 17, failFast: false));
        ValidationRulesFailedException nanException = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(nanPayload, schemaId: 17, failFast: false));

        await Assert.That(signedZeroException.Violations[0].Rule.Name)
            .IsEqualTo("child-message-equality");
        await Assert.That(nanException.Violations[0].Rule.Name)
            .IsEqualTo("child-message-equality");
    }

    [Test]
    public async Task Validate_MessageEqualityUsesUnknownFieldSetSemantics()
    {
        byte[] payload = CreateUnknownFieldEqualityPayload(reverseRepeatedValues: false);
        var validator = new ProtobufInlineRuleValidator(ValidationMessageEqualityEnvelope.Descriptor);

        validator.Validate(payload, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        byte[] unequalPayload = CreateUnknownFieldEqualityPayload(reverseRepeatedValues: true);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(unequalPayload, schemaId: 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("child-message-equality");
    }

    [Test]
    public async Task Validate_MessageEqualityUsesMapSemantics()
    {
        var left = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(left, fieldNumber: 1, CreateInt32MapEntry("a", 0));
        WriteLengthDelimited(left, fieldNumber: 1, CreateInt32MapEntry("b", 2));
        WriteLengthDelimited(left, fieldNumber: 1, CreateInt32MapEntry("a", 1));
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 1, CreateInt32MapEntry("a", 1));
        WriteLengthDelimited(right, fieldNumber: 1, CreateInt32MapEntry("b", 2));
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationMapEqualityEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var unequalRight = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(unequalRight, fieldNumber: 1, CreateInt32MapEntry("a", 1));
        WriteLengthDelimited(unequalRight, fieldNumber: 1, CreateInt32MapEntry("b", 3));
        var unequalPayload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(unequalPayload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(unequalPayload, fieldNumber: 2, unequalRight.WrittenSpan);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(unequalPayload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("map-message-equality");
    }

    [Test]
    public async Task Validate_CollectionsUseParsedEqualityAndMapSizeSemantics()
    {
        byte[] payload = CreateCollectionEqualityPayload();
        var validator = new ProtobufInlineRuleValidator(ValidationCollectionEnvelope.Descriptor);

        validator.Validate(payload, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        ValidationRulesFailedException reorderedTags = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(
                CreateCollectionEqualityPayload(reverseRightTags: true),
                schemaId: 17,
                failFast: false));
        ValidationRulesFailedException unequalMap = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(
                CreateCollectionEqualityPayload(rightB: 3),
                schemaId: 17,
                failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(reorderedTags.Violations[0].Rule.Name)
            .IsEqualTo("collection-member-equality");
        await Assert.That(unequalMap.Violations[0].Rule.Name)
            .IsEqualTo("collection-member-equality");
    }

    [Test]
    public async Task Validate_MapMessageEqualityMergesRepeatedValueFields()
    {
        var firstValue = new ArrayBufferWriter<byte>();
        WriteVarint(firstValue, 1u << 3);
        WriteVarint(firstValue, 1);
        var secondValue = new ArrayBufferWriter<byte>();
        WriteVarint(secondValue, 3u << 3);
        WriteVarint(secondValue, 2);
        var mergedValue = new ArrayBufferWriter<byte>();
        mergedValue.Write(firstValue.WrittenSpan);
        mergedValue.Write(secondValue.WrittenSpan);

        var left = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(left, fieldNumber: 2,
            CreateMessageMapEntry("child", firstValue.WrittenMemory, secondValue.WrittenMemory));
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 2,
            CreateMessageMapEntry("child", mergedValue.WrittenMemory));
        byte[] payload = CreateMessageEqualityPayload(left.WrittenSpan, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationMapEqualityEnvelope.Descriptor);

        validator.Validate(payload, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MapMessageEqualityTreatsAbsentValueAsEmptyMessage()
    {
        var left = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(left, fieldNumber: 2, CreateMessageMapEntry("child"));
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 2,
            CreateMessageMapEntry("child", ReadOnlyMemory<byte>.Empty));
        byte[] payload = CreateMessageEqualityPayload(left.WrittenSpan, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationMapEqualityEnvelope.Descriptor);

        validator.Validate(payload, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MessageEqualityRejectsExcessiveRecursion()
    {
        byte[] left = [8, 1];
        byte[] right = [8, 0, 8, 1];
        for (int depth = 0; depth <= ProtobufInlineRuleValidator.MaximumValidationDepth; depth++)
        {
            var nextLeft = new ArrayBufferWriter<byte>();
            WriteVarint(nextLeft, 8);
            WriteVarint(nextLeft, 1);
            WriteLengthDelimited(nextLeft, fieldNumber: 2, left);
            left = nextLeft.WrittenSpan.ToArray();

            var nextRight = new ArrayBufferWriter<byte>();
            WriteLengthDelimited(nextRight, fieldNumber: 2, right);
            WriteVarint(nextRight, 8);
            WriteVarint(nextRight, 1);
            right = nextRight.WrittenSpan.ToArray();
        }

        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left);
        WriteLengthDelimited(payload, fieldNumber: 2, right);
        var validator = new ProtobufInlineRuleValidator(ValidationMessageEqualityEnvelope.Descriptor);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Violations[0].Cause).IsTypeOf<SchemaRegistryRuleException>();
        await Assert.That(exception.Violations[0].Cause!.Message).Contains("message recursion exceeds");
    }

    [Test]
    public async Task Validate_Proto2GroupPreservesNestedPayload()
    {
        var invalid = new ArrayBufferWriter<byte>();
        WriteVarint(invalid, 2u << 3 | 3u);
        WriteVarint(invalid, 3u << 3);
        WriteVarint(invalid, 0);
        WriteVarint(invalid, 2u << 3 | 4u);
        var validator = new ProtobufInlineRuleValidator(Proto2ValidationMessage.Descriptor);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(invalid.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Violations.Select(static violation => violation.Rule.Name))
            .Contains("group-value-positive");
    }

    [Test]
    public async Task Validate_GroupsRejectExcessiveNesting()
    {
        var payload = new ArrayBufferWriter<byte>();
        for (int depth = 0; depth <= ProtobufInlineRuleValidator.MaximumValidationDepth; depth++)
        {
            WriteVarint(payload, 99u << 3 | 3u);
        }

        for (int depth = 0; depth <= ProtobufInlineRuleValidator.MaximumValidationDepth; depth++)
        {
            WriteVarint(payload, 99u << 3 | 4u);
        }

        var validator = new ProtobufInlineRuleValidator(Proto2ValidationMessage.Descriptor);

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Message).Contains("group nesting exceeds");
    }

    [Test]
    public async Task Validate_WrapperUsesLastValueOccurrence()
    {
        var wrapper = new ArrayBufferWriter<byte>();
        WriteVarint(wrapper, 8);
        WriteVarint(wrapper, 5);
        WriteVarint(wrapper, 8);
        WriteVarint(wrapper, ulong.MaxValue);
        var payload = new ArrayBufferWriter<byte>();
        CreateValidMessage().WriteTo(payload);
        WriteLengthDelimited(payload, fieldNumber: 12, wrapper.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Violations.Select(static violation => violation.Rule.Name))
            .Contains("score-not-negative");
    }

    [Test]
    public async Task Validate_WrapperUsesLastOuterOccurrence()
    {
        var first = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(first, fieldNumber: 1, "a"u8);
        var second = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(second, fieldNumber: 1, "b"u8);
        var payload = new ArrayBufferWriter<byte>();
        CreateValidMessage().WriteTo(payload);
        WriteLengthDelimited(payload, fieldNumber: 15, first.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 15, second.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(payload.WrittenCount).IsGreaterThan(0);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_AbsentMessagesUseDefaultInstances()
    {
        var messageValidator = new ProtobufInlineRuleValidator(
            ValidationMessageEqualityEnvelope.Descriptor);
        var groupValidator = new ProtobufInlineRuleValidator(
            Proto2AbsentGroupValidationMessage.Descriptor);

        messageValidator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 17, failFast: false);
        groupValidator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            messageValidator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 17, failFast: false);
            groupValidator.Validate(ReadOnlyMemory<byte>.Empty, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EditionsClosedEnumExcludesUnknownPackedValues()
    {
        var packed = new ArrayBufferWriter<byte>();
        WriteVarint(packed, 99);
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, packed.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(
            ValidationEditionClosedEnumEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EditionsClosedEnumEqualityIgnoresUnknownValueOrder()
    {
        var leftValues = new ArrayBufferWriter<byte>();
        WriteVarint(leftValues, 1);
        WriteVarint(leftValues, 99);
        var left = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(left, fieldNumber: 1, leftValues.WrittenSpan);
        var rightValues = new ArrayBufferWriter<byte>();
        WriteVarint(rightValues, 99);
        WriteVarint(rightValues, 1);
        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 1, rightValues.WrittenSpan);
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(
            ValidationEditionClosedEnumEqualityEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EditionsClosedEnumMapIncludesUnknownEntries()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, CreateInt32MapEntry("unknown", 99));
        ValidationEditionClosedEnumMapEnvelope parsed = ValidationEditionClosedEnumMapEnvelope.Parser.ParseFrom(payload.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(
            ValidationEditionClosedEnumMapEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(parsed.Left.Count).IsEqualTo(1);
        await Assert.That((int)parsed.Left["unknown"]).IsEqualTo(99);
        await Assert.That(parsed.Right.Count).IsEqualTo(0);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_UnknownClosedEnumsNormalizeOverlongVarintsForEquality()
    {
        var left = new ArrayBufferWriter<byte>();
        WriteVarint(left, 1u << 3);
        WriteVarint(left, 99);
        var right = new ArrayBufferWriter<byte>();
        WriteVarint(right, 1u << 3);
        WriteVarint(right, 0x1_0000_0063);
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        ValidationEditionClosedEnumEqualityEnvelope parsed = ValidationEditionClosedEnumEqualityEnvelope.Parser.ParseFrom(
            payload.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(
            ValidationEditionClosedEnumEqualityEnvelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(parsed.Left).IsEqualTo(parsed.Right);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_SInt32TruncatesOverlongVarintBeforeZigZagDecoding()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, 1u << 3);
        WriteVarint(payload, 0x1_0000_0000);
        ValidationSint32Envelope parsed = ValidationSint32Envelope.Parser.ParseFrom(payload.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationSint32Envelope.Descriptor);

        validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(parsed.Value).IsEqualTo(0);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_OverlongZeroTagReportsFieldZero()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, ((ulong)int.MaxValue + 1) << 3);
        WriteVarint(payload, 0);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Message).Contains("field number 0");
    }

    [Test]
    public async Task Validate_OverlongTagUsesLowUInt32Bits()
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteVarint(payload, 0x1_0000_0008);
        WriteVarint(payload, 151);
        ValidationEnvelope parsed = ValidationEnvelope.Parser.ParseFrom(payload.WrittenSpan);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(parsed.Age).IsEqualTo(151);
        await Assert.That(exception.Violations.Select(static violation => violation.Rule.Name))
            .Contains("age-upper-bound");
    }

    [Test]
    public async Task ValidationWireReader_MalformedPayloads_ReportPreciseErrors()
    {
        (byte[] Payload, string Reason)[] cases =
        [
            ([0x80], "truncated varint"),
            (
                [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80],
                "varint exceeds 10 bytes"),
            ([0x09, 1, 2, 3, 4, 5, 6, 7], "truncated field"),
            ([0x0d, 1, 2, 3], "truncated field"),
            ([0x0a, 2, 1], "truncated field"),
            ([0x0a, 0x80, 0x80, 0x80, 0x80, 0x08], "length exceeds Int32.MaxValue"),
            ([0x0e], "unknown wire type"),
            ([0x00], "field number 0"),
            ([0x0c], "unexpected end-group tag"),
            ([0x0b], "unterminated group"),
            ([0x0b, 0x14], "mismatched end-group tag")
        ];

        foreach ((byte[] payload, string reason) in cases)
        {
            SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
                ReadAllWireFields(payload));

            await Assert.That(exception.Message).Contains(reason);
        }
    }

    [Test]
    public async Task Validate_RecursiveMessagesRejectExcessiveDepth()
    {
        byte[] child = [8, 1];
        for (int depth = 0; depth <= ProtobufInlineRuleValidator.MaximumValidationDepth; depth++)
        {
            var nested = new ArrayBufferWriter<byte>();
            WriteLengthDelimited(nested, fieldNumber: 2, child);
            child = nested.WrittenSpan.ToArray();
        }

        var envelope = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(envelope, fieldNumber: 5, child);
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(envelope.WrittenMemory, schemaId: 17, failFast: false));

        await Assert.That(exception.Message).Contains("recursion exceeds");
    }

    [Test]
    public async Task Compile_RecursiveMemberPathRejectsExcessiveDepth()
    {
        FileDescriptorProto descriptorProto = FileDescriptorProto.Parser.ParseFrom(
            ValidationChild.Descriptor.File.SerializedData);
        DescriptorProto message = descriptorProto.MessageType[0];
        Meta meta = ValidationChild.Descriptor.GetOptions()!
            .GetExtension(MetaExtensions.MessageMeta)
            .Clone();
        meta.Rules[0].Expr = $"this.{string.Join('.', Enumerable.Repeat(
            "child",
            ProtobufInlineRuleValidator.MaximumValidationDepth))}.value > 0";
        message.Options.SetExtension(MetaExtensions.MessageMeta, meta);
        IReadOnlyList<FileDescriptor> descriptors = FileDescriptor.BuildFromByteStrings([
            DescriptorReflection.Descriptor.SerializedData,
            MetaReflection.Descriptor.SerializedData,
            descriptorProto.ToByteString()
        ]);
        MessageDescriptor descriptor = descriptors.Single(static file =>
            file.Name == "protobuf_validation_child.proto").MessageTypes[0];

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            _ = new ProtobufInlineRuleValidator(descriptor));

        await Assert.That(exception.Message).Contains("member path exceeds");
    }

    [Test]
    public async Task Validate_RegisteredReferenceUsesExactSubjectVersion()
    {
        using var backingRegistry = new MockSchemaRegistryClient();
        FileDescriptorProto child = ValidationChild.Descriptor.File.ToProto();
        _ = await backingRegistry.RegisterSchemaAsync(
            "validation-child",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = child.ToByteString().ToBase64() });
        FileDescriptorProto stricterChild = child.Clone();
        Meta meta = stricterChild.MessageType[0].Options.GetExtension(MetaExtensions.MessageMeta).Clone();
        meta.Rules[0].Expr = "this.value > 10";
        stricterChild.MessageType[0].Options.SetExtension(MetaExtensions.MessageMeta, meta);
        _ = await backingRegistry.RegisterSchemaAsync(
            "validation-child",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = stricterChild.ToByteString().ToBase64() });
        RegisteredSchema serializedReference = await backingRegistry.GetSchemaBySubjectAsync(
            "validation-child",
            "2");
        IFormattedSchemaRegistryClient registry = Substitute.For<IFormattedSchemaRegistryClient>();
        registry.GetSchemaBySubjectAsync(
                "validation-child",
                "2",
                Arg.Any<CancellationToken>())
            .Returns(new RegisteredSchema
            {
                Id = serializedReference.Id,
                Subject = serializedReference.Subject,
                Version = serializedReference.Version,
                Schema = new Schema
                {
                    SchemaType = SchemaType.Protobuf,
                    SchemaString = "syntax = \"proto3\";"
                }
            });
        registry.GetSchemaBySubjectWithFormatAsync(
                "validation-child",
                "2",
                true,
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(serializedReference);
        var root = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = ValidationEnvelope.Descriptor.File.SerializedData.ToBase64(),
            References =
            [
                new SchemaReference
                {
                    Name = "protobuf_validation_child.proto",
                    Subject = "validation-child",
                    Version = 2
                }
            ]
        };
        IInlineValidationRuleExecutor validator =
            new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor, registry);
        ValidationEnvelope message = CreateValidMessage();

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(
                message.ToByteArray(),
                schemaId: 91,
                subject: null,
                root,
                failFast: false));

        await registry.Received(1).GetSchemaBySubjectWithFormatAsync(
            "validation-child",
            "2",
            true,
            "serialized",
            Arg.Any<CancellationToken>());
        await Assert.That(exception.Violations.Select(static violation => violation.Rule.Name))
            .Contains("positive-child-value");
    }

    [Test]
    public async Task Validate_WarmedValidPayload_AllocatesZeroBytes()
    {
        byte[] payload = CreateValidMessage().ToByteArray();
        var validator = new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);
        validator.Validate(payload, schemaId: 17, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_RegisteredDescriptorWithReferences_CompilesOnceAndAllocatesZeroBytes()
    {
        FileDescriptorProto descriptor = FileDescriptorProto.Parser.ParseFrom(
            ValidationEnvelope.Descriptor.File.SerializedData);
        descriptor.SourceCodeInfo = new SourceCodeInfo();
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = descriptor.ToByteString().ToBase64()
        };
        IInlineValidationRuleExecutor validator =
            new ProtobufInlineRuleValidator(ValidationEnvelope.Descriptor);
        byte[] payload = CreateValidMessage().ToByteArray();
        validator.Validate(payload, schemaId: 19, subject: null, schema, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, schemaId: 19, subject: null, schema, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_AlternatingRegisteredSchemasAllocatesZeroBytes()
    {
        using var registry = new MockSchemaRegistryClient();
        var executor = new ProtobufInlineRuleExecutor(registry, ValidationEnvelope.Descriptor);
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = ValidationEnvelope.Descriptor.File.SerializedData.ToBase64()
        };
        byte[] payload = CreateValidMessage().ToByteArray();
        executor.Validate(payload, schemaId: 19, schema, failFast: false);
        executor.Validate(payload, schemaId: 20, schema, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            executor.Validate(payload, schemaId: index % 2 == 0 ? 19 : 20, schema, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_TransientDescriptorLookupFailureIsRetried()
    {
        FileDescriptorProto descriptor = ValidationEnvelope.Descriptor.File.ToProto();
        Meta meta = descriptor.MessageType[0].Options.GetExtension(MetaExtensions.MessageMeta).Clone();
        meta.Rules[0].Expr = "this.age <= 0";
        descriptor.MessageType[0].Options.SetExtension(MetaExtensions.MessageMeta, meta);
        var resolved = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = descriptor.ToByteString().ToBase64()
        };
        using var registry = new TransientSchemaRegistryClient(resolved);
        var executor = new ProtobufInlineRuleExecutor(registry, ValidationEnvelope.Descriptor);
        var unresolved = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";"
        };
        byte[] payload = CreateValidMessage().ToByteArray();

        executor.Validate(payload, schemaId: 21, unresolved, failFast: false);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            executor.Validate(payload, schemaId: 21, unresolved, failFast: false));

        await Assert.That(registry.GetSchemaCalls).IsEqualTo(2);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age-upper-bound");
    }

    [Test]
    public async Task Validate_TextSchemaRequestsSubjectScopedSerializedDescriptor()
    {
        Schema resolved = CreateValidationSchema("this.age <= 0");
        IFormattedSchemaRegistryClient registry = Substitute.For<IFormattedSchemaRegistryClient>();
        registry.GetSchemaWithFormatAsync(
                22,
                "validation-topic-value",
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(resolved);
        var executor = new ProtobufInlineRuleExecutor(registry, ValidationEnvelope.Descriptor);
        var textual = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";"
        };
        byte[] payload = CreateValidMessage().ToByteArray();

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            executor.Validate(
                payload,
                schemaId: 22,
                "validation-topic-value",
                textual,
                failFast: false));

        await registry.Received(1).GetSchemaWithFormatAsync(
            22,
            "validation-topic-value",
            "serialized",
            Arg.Any<CancellationToken>());
        await Assert.That(executor.RequiresSubject(22, textual)).IsFalse();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age-upper-bound");
    }

    [Test]
    public async Task Serializer_EnabledValidation_RejectsInvalidMessage()
    {
        var registry = new MockSchemaRegistryClient();
        var config = new ProtobufSerializerConfig
        {
            UseSchemaReferences = false,
            ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(registry, config);
        ValidationEnvelope message = CreateValidMessage();
        message.Age = 151;
        var destination = new ArrayBufferWriter<byte>();

        ValidationRulesFailedException exception = (await Assert.That(() => serializer.Serialize(
                message,
                ref destination,
                CreateContext()))
            .Throws<ValidationRulesFailedException>())!;

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age-upper-bound");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serializer_EnabledValidation_WritesIntoDestinationMemory()
    {
        var registry = new MockSchemaRegistryClient();
        var config = new ProtobufSerializerConfig
        {
            UseSchemaReferences = false,
            ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(registry, config);
        var destination = new TrackingMemoryBufferWriter(256);

        serializer.Serialize(CreateValidMessage(), ref destination, CreateContext());

        await Assert.That(destination.GetMemoryCallCount).IsEqualTo(1);
        await Assert.That(destination.GetSpanCallCount).IsEqualTo(0);
        await Assert.That(destination.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Deserializer_EnabledValidation_RejectsInvalidPayload()
    {
        var config = new ProtobufDeserializerConfig
        {
            SkipSchemaValidation = true,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            new MockSchemaRegistryClient(),
            config);
        ValidationEnvelope message = CreateValidMessage();
        message.Name = string.Empty;

        ValidationRulesFailedException exception = (await Assert.That(() => deserializer.Deserialize(
                CreateWireBytes(schemaId: 17, message),
                CreateContext()))
            .Throws<ValidationRulesFailedException>())!;

        await Assert.That(exception.Violations.Select(static error => error.Rule.Name))
            .Contains("name-required");
    }

    [Test]
    public async Task Deserializer_TextSchemaUsesSubjectScopedSerializedRules()
    {
        var textual = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";"
        };
        IFormattedSchemaRegistryClient registry = Substitute.For<IFormattedSchemaRegistryClient>();
        registry.GetSchemaAsync(23, Arg.Any<CancellationToken>()).Returns(textual);
        registry.GetSchemaWithFormatAsync(
                23,
                "validation-topic-value",
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(CreateValidationSchema("this.age <= 0"));
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            registry,
            new ProtobufDeserializerConfig
            {
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            deserializer.Deserialize(CreateWireBytes(23, CreateValidMessage()), CreateContext()));

        await registry.Received(1).GetSchemaWithFormatAsync(
            23,
            "validation-topic-value",
            "serialized",
            Arg.Any<CancellationToken>());
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age-upper-bound");
    }

    [Test]
    public async Task Deserializer_GuidInlineValidationUsesRegisteredDescriptor()
    {
        using var registry = new MockSchemaRegistryClient();
        FileDescriptorProto descriptor = ValidationEnvelope.Descriptor.File.ToProto();
        FieldDescriptorProto age = descriptor.MessageType[0].Field[0];
        Meta meta = age.Options.GetExtension(MetaExtensions.FieldMeta).Clone();
        meta.Rules[0].Expr = "this <= 0";
        age.Options.SetExtension(MetaExtensions.FieldMeta, meta);
        int schemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = descriptor.ToByteString().ToBase64()
            });
        var guid = new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        byte[] headerValue = new byte[SchemaIdentityFraming.SchemaGuidFrameSize + 1];
        SchemaIdentityFraming.CreateSchemaGuidFrame(guid).CopyTo(headerValue, 0);
        var context = new SerializationContext
        {
            Topic = "validation-topic",
            Component = SerializationComponent.Value,
            Headers = new Headers(1).Add(SchemaIdentityHeaderNames.Value, headerValue)
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            registry,
            new ProtobufDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                SkipSchemaValidation = true,
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            deserializer.Deserialize(CreateValidMessage().ToByteArray(), context));

        await Assert.That(exception.Violations.Select(static error => error.Rule.Name))
            .Contains("age-lower-bound");
        await Assert.That(registry.LookupSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Deserializer_DisabledValidation_PreservesExistingBehavior()
    {
        var config = new ProtobufDeserializerConfig { SkipSchemaValidation = true };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            new MockSchemaRegistryClient(),
            config);
        ValidationEnvelope message = CreateValidMessage();
        message.Name = string.Empty;

        ValidationEnvelope result = deserializer.Deserialize(CreateWireBytes(schemaId: 17, message), CreateContext());

        await Assert.That(result.Name).IsEmpty();
    }

    [Test]
    public async Task Serializer_InvalidValidationMode_IsRejected()
    {
        var config = new ProtobufSerializerConfig
        {
            ValidationRulesExecution = (ValidationRulesExecution)int.MaxValue
        };

        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(
                new MockSchemaRegistryClient(),
                config));

        await Assert.That(exception.ParamName).IsEqualTo("execution");
    }

    [Test]
    public async Task Serializer_CustomRuleExecutorWithInlineValidation_IsRejected()
    {
        var config = new ProtobufSerializerConfig
        {
            RuleExecutor = new PassThroughRuleExecutor(),
            ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
        };

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            _ = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(
                new MockSchemaRegistryClient(),
                config));

        await Assert.That(exception.Message).Contains("SchemaRegistryRuleExecutor");
    }

    [Test]
    public async Task Serializer_InlineRulesRunBetweenDomainAndEncodingRules()
    {
        using var registry = new MockSchemaRegistryClient();
        ValidationEnvelope valid = CreateValidMessage();
        var calls = new List<string>();
        int schemaId = await RegisterValidationSchema(registry, SchemaRuleMode.Write);
        SchemaRegistryRuleExecutor executor = CreateReplacingExecutor(calls, valid.ToByteArray(), "encoded"u8.ToArray());
        var config = new ProtobufSerializerConfig
        {
            AutoRegisterSchemas = false,
            UseSchemaReferences = false,
            RuleExecutor = executor,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(registry, config);
        ValidationEnvelope invalid = CreateValidMessage();
        invalid.Age = 151;
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(invalid, ref destination, CreateContext());

        await Assert.That(schemaId).IsEqualTo(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]));
        await Assert.That(calls).IsEquivalentTo(["domain", "encoding"]);
        await Assert.That(destination.WrittenSpan[6..].ToArray()).IsEquivalentTo("encoded"u8.ToArray());

        calls.Clear();
        await using var beforeSerializer = new ProtobufSchemaRegistrySerializer<ValidationEnvelope>(
            registry,
            new ProtobufSerializerConfig
            {
                AutoRegisterSchemas = false,
                UseSchemaReferences = false,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var beforeDestination = new ArrayBufferWriter<byte>();
        Assert.Throws<ValidationRulesFailedException>(
            () => beforeSerializer.Serialize(invalid, ref beforeDestination, CreateContext()));
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task Deserializer_InlineRulesRunAfterEncodingAtConfiguredDomainBoundary()
    {
        using var registry = new MockSchemaRegistryClient();
        ValidationEnvelope valid = CreateValidMessage();
        ValidationEnvelope invalid = CreateValidMessage();
        invalid.Age = 151;
        var calls = new List<string>();
        int schemaId = await RegisterValidationSchema(registry, SchemaRuleMode.Read);
        SchemaRegistryRuleExecutor executor = CreateReplacingExecutor(calls, valid.ToByteArray(), invalid.ToByteArray());
        var config = new ProtobufDeserializerConfig
        {
            RuleExecutor = executor,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(registry, config);

        ValidationEnvelope result = deserializer.Deserialize(CreateWireBytes(schemaId, "encoded"u8.ToArray()), CreateContext());

        await Assert.That(result.Age).IsEqualTo(valid.Age);
        await Assert.That(calls).IsEquivalentTo(["encoding", "domain"]);

        calls.Clear();
        await using var beforeDeserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            registry,
            new ProtobufDeserializerConfig
            {
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        Assert.Throws<ValidationRulesFailedException>(() => beforeDeserializer.Deserialize(
            CreateWireBytes(schemaId, "encoded"u8.ToArray()),
            CreateContext()));
        await Assert.That(calls).IsEquivalentTo(["encoding"]);
    }

    [Test]
    public async Task Deserializer_InlineRulesHonorMigrationBoundary()
    {
        using var registry = new MockSchemaRegistryClient();
        string schemaString = ValidationEnvelope.Descriptor.File.SerializedData.ToBase64();
        int writerSchemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = schemaString });
        ValidationEnvelope valid = CreateValidMessage();
        var calls = new List<string>();
        _ = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = schemaString,
                RuleSet = new SchemaRuleSet
                {
                    MigrationRules =
                    [
                        new SchemaRule
                        {
                            Name = "upgrade",
                            Type = "MIGRATION",
                            Kind = SchemaRuleKind.Transform,
                            Mode = SchemaRuleMode.Upgrade
                        }
                    ]
                }
            });
        var executor = new SchemaRegistryRuleExecutor(
            [new ReplacingRuleHandler("MIGRATION", valid.ToByteArray(), calls)]);
        ValidationEnvelope invalid = CreateValidMessage();
        invalid.Age = 151;
        byte[] wireBytes = CreateWireBytes(writerSchemaId, invalid);
        await using var afterDeserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            registry,
            new ProtobufDeserializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });

        ValidationEnvelope result = afterDeserializer.Deserialize(wireBytes, CreateContext());

        await Assert.That(result.Age).IsEqualTo(valid.Age);
        await Assert.That(calls).IsEquivalentTo(["upgrade"]);

        calls.Clear();
        await using var beforeDeserializer = new ProtobufSchemaRegistryDeserializer<ValidationEnvelope>(
            registry,
            new ProtobufDeserializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        Assert.Throws<ValidationRulesFailedException>(() =>
            beforeDeserializer.Deserialize(wireBytes, CreateContext()));
        await Assert.That(calls).IsEmpty();
    }

    private static SerializationContext CreateContext()
    {
        return new()
        {
            Topic = "validation-topic",
            Component = SerializationComponent.Value
        };
    }

    private static Schema CreateValidationSchema(string ageExpression)
    {
        FileDescriptorProto descriptor = ValidationEnvelope.Descriptor.File.ToProto();
        Meta meta = descriptor.MessageType[0].Options.GetExtension(MetaExtensions.MessageMeta).Clone();
        meta.Rules[0].Expr = ageExpression;
        descriptor.MessageType[0].Options.SetExtension(MetaExtensions.MessageMeta, meta);
        return new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = descriptor.ToByteString().ToBase64()
        };
    }

    private static ValidationResult EvaluateTypedRule(string expression, ValidationCelValue value)
    {
        var rule = CompiledValidationRule.Compile(
            new ValidationRule { Name = "protobuf-edge-case", Expr = expression },
            new Dictionary<string, int>(StringComparer.Ordinal),
            [],
            []);
        return rule.Evaluate(
            value,
            nowUnixMilliseconds: 0,
            default,
            default,
            equalityGeneration: 0);
    }

    private static byte[] CreateWireBytes(int schemaId, ValidationEnvelope message)
    {
        return CreateWireBytes(schemaId, message.ToByteArray());
    }

    private static byte[] CreateWireBytes(int schemaId, ReadOnlySpan<byte> payload)
    {
        byte[] wireBytes = new byte[6 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), schemaId);
        wireBytes[5] = 0;
        payload.CopyTo(wireBytes.AsSpan(6));
        return wireBytes;
    }

    private static byte[] CreateMapEntry(string key, ReadOnlySpan<byte> value)
    {
        var entry = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(entry, fieldNumber: 1, Encoding.UTF8.GetBytes(key));
        WriteLengthDelimited(entry, fieldNumber: 2, value);
        return entry.WrittenSpan.ToArray();
    }

    private static byte[] CreateInt32MapEntry(string key, ulong value)
    {
        var entry = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(entry, fieldNumber: 1, Encoding.UTF8.GetBytes(key));
        WriteVarint(entry, 2u << 3);
        WriteVarint(entry, value);
        return entry.WrittenSpan.ToArray();
    }

    private static byte[] CreateCollectionEqualityPayload(
        bool reverseRightTags = false,
        ulong rightB = 2)
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, "first"u8);
        WriteLengthDelimited(payload, fieldNumber: 1, "second"u8);
        WriteLengthDelimited(payload, fieldNumber: 2, reverseRightTags ? "second"u8 : "first"u8);
        WriteLengthDelimited(payload, fieldNumber: 2, reverseRightTags ? "first"u8 : "second"u8);
        WriteLengthDelimited(payload, fieldNumber: 3, CreateInt32MapEntry("a", 0));
        WriteLengthDelimited(payload, fieldNumber: 3, CreateInt32MapEntry("b", 2));
        WriteLengthDelimited(payload, fieldNumber: 3, CreateInt32MapEntry("a", 1));
        WriteLengthDelimited(payload, fieldNumber: 4, CreateInt32MapEntry("b", rightB));
        WriteLengthDelimited(payload, fieldNumber: 4, CreateInt32MapEntry("a", 1));
        return payload.WrittenSpan.ToArray();
    }

    private static byte[] CreateMessageEqualityPayload(
        ReadOnlySpan<byte> left,
        ReadOnlySpan<byte> right)
    {
        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left);
        WriteLengthDelimited(payload, fieldNumber: 2, right);
        return payload.WrittenSpan.ToArray();
    }

    private static void WriteLengthDelimited(
        IBufferWriter<byte> writer,
        int fieldNumber,
        ReadOnlySpan<byte> value)
    {
        WriteVarint(writer, (uint)(fieldNumber << 3 | 2));
        WriteVarint(writer, (uint)value.Length);
        writer.Write(value);
    }

    private static void WriteUnknownGroup(IBufferWriter<byte> writer, bool reverseFields)
    {
        uint first = reverseFields ? 2u : 1u;
        uint second = reverseFields ? 1u : 2u;
        WriteVarint(writer, 101u << 3 | 3u);
        WriteVarint(writer, first << 3);
        WriteVarint(writer, first);
        WriteVarint(writer, second << 3);
        WriteVarint(writer, second);
        WriteVarint(writer, 101u << 3 | 4u);
    }

    private static void WriteUnknownVarintFields(
        IBufferWriter<byte> writer,
        int start,
        int end,
        int step)
    {
        for (int fieldNumber = start; fieldNumber != end + step; fieldNumber += step)
        {
            WriteVarint(writer, (uint)fieldNumber << 3);
            WriteVarint(writer, (uint)fieldNumber);
        }
    }

    private static byte[] CreateUnknownFieldEqualityPayload(bool reverseRepeatedValues)
    {
        var left = new ArrayBufferWriter<byte>();
        WriteVarint(left, 1u << 3);
        WriteVarint(left, 1);
        WriteUnknownVarintFields(left, start: 90, end: 98, step: 1);
        WriteVarint(left, 99u << 3);
        WriteVarint(left, 7);
        WriteLengthDelimited(left, fieldNumber: 100, "unknown"u8);
        WriteVarint(left, 99u << 3);
        WriteVarint(left, 8);
        WriteUnknownGroup(left, reverseFields: false);

        var right = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(right, fieldNumber: 100, "unknown"u8);
        WriteVarint(right, 99u << 3);
        WriteVarint(right, reverseRepeatedValues ? 8u : 7u);
        WriteVarint(right, 99u << 3);
        WriteVarint(right, reverseRepeatedValues ? 7u : 8u);
        WriteUnknownVarintFields(right, start: 98, end: 90, step: -1);
        WriteUnknownGroup(right, reverseFields: true);
        WriteVarint(right, 1u << 3);
        WriteVarint(right, 1);

        var payload = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, left.WrittenSpan);
        WriteLengthDelimited(payload, fieldNumber: 2, right.WrittenSpan);
        return payload.WrittenSpan.ToArray();
    }

    private static byte[] CreateMessageMapEntry(
        string key,
        params ReadOnlyMemory<byte>[] values)
    {
        var entry = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(entry, fieldNumber: 1, Encoding.UTF8.GetBytes(key));
        for (int index = 0; index < values.Length; index++)
        {
            WriteLengthDelimited(entry, fieldNumber: 2, values[index].Span);
        }

        return entry.WrittenSpan.ToArray();
    }

    private static void WriteFixed32(IBufferWriter<byte> writer, int fieldNumber, uint value)
    {
        WriteVarint(writer, (uint)(fieldNumber << 3 | 5));
        Span<byte> span = writer.GetSpan(sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        writer.Advance(sizeof(uint));
    }

    private static void WriteFixed64(IBufferWriter<byte> writer, int fieldNumber, ulong value)
    {
        WriteVarint(writer, (uint)(fieldNumber << 3 | 1));
        Span<byte> span = writer.GetSpan(sizeof(ulong));
        BinaryPrimitives.WriteUInt64LittleEndian(span, value);
        writer.Advance(sizeof(ulong));
    }

    private static void WriteVarint(IBufferWriter<byte> writer, ulong value)
    {
        do
        {
            Span<byte> span = writer.GetSpan(1);
            byte current = (byte)(value & 0x7f);
            value >>= 7;
            span[0] = value == 0 ? current : (byte)(current | 0x80);
            writer.Advance(1);
        } while (value != 0);
    }

    private static void ReadAllWireFields(ReadOnlyMemory<byte> payload)
    {
        var reader = new ProtobufValidationWireReader(payload);
        while (reader.TryRead(out _))
        {
            // Drain all fields; reader validation is the assertion.
        }
    }

    private static async Task<int> RegisterValidationSchema(
        MockSchemaRegistryClient registry,
        SchemaRuleMode mode)
    {
        return await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = ValidationEnvelope.Descriptor.File.SerializedData.ToBase64(),
                RuleSet = new SchemaRuleSet
                {
                    DomainRules = [CreateRule("domain", "DOMAIN", mode)],
                    EncodingRules = [CreateRule("encoding", "ENCODING", mode)],
                    HasFixedRuleCollections = true
                }
            });
    }

    private static SchemaRegistryRuleExecutor CreateReplacingExecutor(
        List<string> calls,
        ReadOnlyMemory<byte> domainReplacement,
        ReadOnlyMemory<byte> encodingReplacement)
    {
        return new([
            new ReplacingRuleHandler("DOMAIN", domainReplacement, calls),
            new ReplacingRuleHandler("ENCODING", encodingReplacement, calls)
        ]);
    }

    private static SchemaRule CreateRule(string name, string type, SchemaRuleMode mode)
    {
        return new()
        {
            Name = name,
            Type = type,
            Kind = SchemaRuleKind.Transform,
            Mode = mode
        };
    }

    private static ValidationEnvelope CreateValidMessage()
    {
        var message = new ValidationEnvelope
        {
            Age = 42,
            Name = "Dekaf",
            Email = "test@example.com",
            Token = ByteString.CopyFromUtf8("abc"),
            Status = ValidationStatus.Active,
            CreatedAt = Timestamp.FromDateTime(
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Score = 7
        };
        message.Tags.Add("fast");
        message.Tags.Add("native");
        message.Children.Add(new ValidationChild { Value = 1 });
        message.ChildrenByName.Add("primary", new ValidationChild { Value = 2 });
        message.Codes.Add(1);
        message.Codes.Add(2);
        message.Codes.Add(3);
        return message;
    }

    private sealed class ReplacingRuleHandler(
        string type,
        ReadOnlyMemory<byte> replacement,
        List<string> calls) : ISchemaRegistryRuleHandler
    {
        public string Type => type;

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Add(context.Rule.Name);
            return replacement;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Add(context.Rule.Name);
            return replacement;
        }
    }

    private sealed class PassThroughRuleExecutor : ISchemaRegistryRuleExecutor
    {
        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            return payload;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            return payload;
        }
    }

    private sealed class TrackingMemoryBufferWriter(int capacity) : IBufferWriter<byte>
    {
        private readonly byte[] _buffer = new byte[capacity];

        internal int GetMemoryCallCount
        {
            get; private set;
        }
        internal int GetSpanCallCount
        {
            get; private set;
        }
        internal int WrittenCount
        {
            get; private set;
        }

        public void Advance(int count)
        {
            WrittenCount += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            GetMemoryCallCount++;
            return _buffer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            GetSpanCallCount++;
            return _buffer.AsSpan(WrittenCount);
        }
    }

    private sealed class TransientSchemaRegistryClient(Schema schema) : ISchemaRegistryClient
    {
        internal int GetSchemaCalls
        {
            get; private set;
        }

        public Task<Schema> GetSchemaAsync(int id, CancellationToken cancellationToken = default)
        {
            GetSchemaCalls++;
            return GetSchemaCalls == 1
                ? Task.FromException<Schema>(new HttpRequestException("transient"))
                : Task.FromResult(schema);
        }

        public Task<int> RegisterSchemaAsync(
            string subject,
            Schema value,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<int> GetOrRegisterSchemaAsync(
            string subject,
            Schema value,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<int>> GetVersionsAsync(
            string subject,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<bool> IsCompatibleAsync(
            string subject,
            Schema value,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<int>> DeleteSubjectAsync(
            string subject,
            bool permanent = false,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public void Dispose()
        {
        }
    }
}
