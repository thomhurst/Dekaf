using System.Text;
using Avro;
using Avro.Generic;
using Avro.IO;
using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry.Avro;
using AvroSchema = Avro.Schema;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser(displayGenColumns: false)]
public class AvroInlineValidationBenchmarks
{
    private static readonly int[] s_twoItems = [1, 2];

    private AvroInlineRuleValidator _validator = null!;
    private ReadOnlyMemory<byte> _payload;
    private AvroInlineRuleValidator _arrayEqualityValidator = null!;
    private AvroInlineRuleValidator _conditionalArrayEqualityValidator = null!;
    private AvroInlineRuleValidator _conditionalArraySizeValidator = null!;
    private ReadOnlyMemory<byte> _conditionalArraySizePayload;
    private ReadOnlyMemory<byte> _equalArrayPayload;
    private ReadOnlyMemory<byte> _segmentedArrayPayload;
    private AvroInlineRuleValidator _unionArrayEqualityValidator = null!;
    private ReadOnlyMemory<byte> _equalUnionArrayControlPayload;
    private ReadOnlyMemory<byte> _equalUnionArrayReorderedPayload;
    private AvroInlineRuleValidator _unionConcreteArrayEqualityValidator = null!;
    private ReadOnlyMemory<byte> _equalUnionConcreteArrayPayload;
    private AvroInlineRuleValidator _mapEqualityValidator = null!;
    private ReadOnlyMemory<byte> _reorderedMapPayload;
    private AvroInlineRuleValidator _recordSizeValidator = null!;
    private ReadOnlyMemory<byte> _recordSizePayload;
    private AvroInlineRuleValidator _memberOnlyRecordValidator = null!;
    private ReadOnlyMemory<byte> _memberOnlyRecordPayload;
    private AvroInlineRuleValidator _nullableAggregateValidator = null!;
    private ReadOnlyMemory<byte> _nullableAggregatePayload;
    private AvroInlineRuleValidator _mixedFloatingValidator = null!;
    private ReadOnlyMemory<byte> _mixedFloatingPayload;
    private AvroInlineRuleValidator _mixedFloatingArithmeticValidator = null!;
    private ReadOnlyMemory<byte> _mixedFloatingArithmeticPayload;
    private AvroInlineRuleValidator _nanAggregateValidator = null!;
    private ReadOnlyMemory<byte> _nanAggregatePayload;
    private AvroInlineRuleValidator _rootNanAggregateValidator = null!;
    private ReadOnlyMemory<byte> _rootNanAggregatePayload;
    private AvroInlineRuleValidator _enumValidator = null!;
    private ReadOnlyMemory<byte> _enumPayload;
    private AvroInlineRuleValidator _rootArrayNestedValidator = null!;
    private ReadOnlyMemory<byte> _rootArrayNestedPayload;
    private AvroInlineRuleValidator _rootArrayHasValidator = null!;
    private AvroInlineRuleValidator _memberArrayHasValidator = null!;
    private AvroInlineRuleValidator _mapMemberNestedValidator = null!;
    private AvroInlineRuleValidator _mapMemberAggregateValidator = null!;
    private ReadOnlyMemory<byte> _mapMemberNestedPayload;
    private AvroInlineRuleValidator _unionMemberNestedValidator = null!;
    private ReadOnlyMemory<byte> _unionMemberNestedPayload;
    private AvroInlineRuleValidator _mixedRootMemberNestedValidator = null!;
    private ReadOnlyMemory<byte> _mixedRootMemberNestedPayload;
    private AvroInlineRuleValidator _mixedRootFieldRuleValidator = null!;
    private ReadOnlyMemory<byte> _mixedRootFieldRulePayload;
    private AvroInlineRuleValidator _fieldMemberNestedValidator = null!;
    private ReadOnlyMemory<byte> _fieldMemberNestedPayload;
    private AvroInlineRuleValidator _descendantFieldMemberNestedValidator = null!;
    private ReadOnlyMemory<byte> _descendantFieldMemberNestedPayload;
    private AvroInlineRuleValidator _unionMapFieldMemberNestedValidator = null!;
    private ReadOnlyMemory<byte> _unionMapFieldMemberNestedPayload;
    private AvroInlineRuleValidator _schemaRuledFieldSizeValidator = null!;
    private ReadOnlyMemory<byte> _schemaRuledFieldSizePayload;
    private AvroInlineRuleValidator _nestedMemberFrameValidator = null!;
    private ReadOnlyMemory<byte> _nestedMemberFramePayload;
    private AvroInlineRuleValidator _recursiveValidationValidator = null!;
    private ReadOnlyMemory<byte> _recursiveValidationPayload;
    private AvroInlineRuleValidator _recursivePrefixValidator = null!;
    private ReadOnlyMemory<byte> _recursivePrefixPayload;
    private AvroInlineRuleValidator _recursiveFieldRuleValidator = null!;
    private ReadOnlyMemory<byte> _recursiveFieldRulePayload;

    [GlobalSetup]
    public void Setup()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ValidationBenchmarkRecord",
              "confluent:rules": [{ "name": "root-size", "expr": "size(this) == 2" }],
              "fields": [
                {
                  "name": "name",
                  "type": "string",
                  "confluent:rules": [{ "name": "name", "expr": "size(this) > 0" }]
                },
                {
                  "name": "age",
                  "type": "int",
                  "confluent:rules": [{ "name": "age", "expr": "this >= 0" }]
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("name", "dekaf");
        record.Add("age", 42);
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<GenericRecord>(schema).Write(record, encoder);
        encoder.Flush();
        _payload = stream.ToArray();
        _validator = new AvroInlineRuleValidator(schema);
        _validator.Validate(_payload, 1, failFast: false);

        const string ArrayEqualitySchema = """
            {
              "type": "record",
              "name": "ArrayEqualityBenchmarkRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        _arrayEqualityValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(ArrayEqualitySchema));
        _equalArrayPayload = new byte[] { 4, 2, 4, 0, 4, 2, 4, 0 };
        _segmentedArrayPayload = new byte[] { 4, 2, 4, 0, 2, 2, 2, 4, 0 };
        _arrayEqualityValidator.Validate(_equalArrayPayload, 2, failFast: false);
        _arrayEqualityValidator.Validate(_segmentedArrayPayload, 2, failFast: false);

        const string ConditionalArrayEqualitySchema = """
            {
              "type": "record",
              "name": "ConditionalArrayEqualityBenchmarkRecord",
              "confluent:rules": [{
                "name": "equal",
                "expr": "(true ? this.left : this.right) == this.right"
              }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        _conditionalArrayEqualityValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(ConditionalArrayEqualitySchema));
        _conditionalArrayEqualityValidator.Validate(_segmentedArrayPayload, 10, failFast: false);

        const string ConditionalArraySizeSchema = """
            {
              "type": "record",
              "name": "ConditionalArraySizeBenchmarkRecord",
              "confluent:rules": [{
                "name": "size",
                "expr": "size(this.flag ? this.left : this.right) == 128"
              }],
              "fields": [
                { "name": "flag", "type": "boolean" },
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        var conditionalSizeSchema = (RecordSchema)AvroSchema.Parse(ConditionalArraySizeSchema);
        var conditionalSizeRecord = new GenericRecord(conditionalSizeSchema);
        int[] conditionalSizeItems = Enumerable.Range(0, 128).ToArray();
        conditionalSizeRecord.Add("flag", true);
        conditionalSizeRecord.Add("left", conditionalSizeItems);
        conditionalSizeRecord.Add("right", conditionalSizeItems);
        using var conditionalSizeStream = new MemoryStream();
        var conditionalSizeEncoder = new BinaryEncoder(conditionalSizeStream);
        new GenericDatumWriter<GenericRecord>(conditionalSizeSchema).Write(
            conditionalSizeRecord,
            conditionalSizeEncoder);
        conditionalSizeEncoder.Flush();
        _conditionalArraySizePayload = conditionalSizeStream.ToArray();
        _conditionalArraySizeValidator = new AvroInlineRuleValidator(conditionalSizeSchema);
        _conditionalArraySizeValidator.Validate(
            _conditionalArraySizePayload,
            21,
            failFast: false);

        const string UnionArrayEqualitySchema = """
            {
              "type": "record",
              "name": "UnionArrayEqualityBenchmarkRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": ["int", "long"] } },
                { "name": "right", "type": { "type": "array", "items": ["long", "int"] } }
              ]
            }
            """;
        _unionArrayEqualityValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(UnionArrayEqualitySchema));
        _equalUnionArrayControlPayload = new byte[] { 2, 0, 2, 0, 2, 0, 2, 0 };
        _equalUnionArrayReorderedPayload = new byte[] { 2, 0, 2, 0, 2, 2, 2, 0 };
        _unionArrayEqualityValidator.Validate(
            _equalUnionArrayControlPayload,
            17,
            failFast: false);

        const string UnionConcreteArrayEqualitySchema = """
            {
              "type": "record",
              "name": "UnionConcreteArrayEqualityBenchmarkRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": ["null", "int"] } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        _unionConcreteArrayEqualityValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(UnionConcreteArrayEqualitySchema));
        _equalUnionConcreteArrayPayload = new byte[] { 2, 2, 2, 0, 2, 2, 0 };
        _unionConcreteArrayEqualityValidator.Validate(
            _equalUnionConcreteArrayPayload,
            20,
            failFast: false);

        const string MapEqualitySchema = """
            {
              "type": "record",
              "name": "MapEqualityBenchmarkRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "map", "values": "int" } },
                { "name": "right", "type": { "type": "map", "values": "int" } }
              ]
            }
            """;
        _mapEqualityValidator = new AvroInlineRuleValidator(AvroSchema.Parse(MapEqualitySchema));
        _reorderedMapPayload = new byte[]
        {
            4, 2, (byte)'a', 2, 2, (byte)'b', 4, 0,
            4, 2, (byte)'b', 4, 2, (byte)'a', 2, 0
        };
        _mapEqualityValidator.Validate(_reorderedMapPayload, 3, failFast: false);

        const string RecordSizeSchema = """
            {
              "type": "record",
              "name": "RecordSizeBenchmarkRecord",
              "confluent:rules": [{ "name": "size", "expr": "size(this) == 2" }],
              "fields": [
                { "name": "name", "type": "string" },
                { "name": "age", "type": "int" }
              ]
            }
            """;
        var sizedSchema = (RecordSchema)AvroSchema.Parse(RecordSizeSchema);
        var sizedRecord = new GenericRecord(sizedSchema);
        sizedRecord.Add("name", "dekaf");
        sizedRecord.Add("age", 42);
        using var sizedStream = new MemoryStream();
        var sizedEncoder = new BinaryEncoder(sizedStream);
        new GenericDatumWriter<GenericRecord>(sizedSchema).Write(sizedRecord, sizedEncoder);
        sizedEncoder.Flush();
        _recordSizePayload = sizedStream.ToArray();
        _recordSizeValidator = new AvroInlineRuleValidator(sizedSchema);
        _recordSizeValidator.Validate(_recordSizePayload, 4, failFast: false);

        const string MemberOnlyRecordSchema = """
            {
              "type": "record",
              "name": "MemberOnlyRecordBenchmarkRecord",
              "confluent:rules": [{ "name": "name", "expr": "this.name == 'dekaf'" }],
              "fields": [
                { "name": "name", "type": "string" },
                { "name": "age", "type": "int" }
              ]
            }
            """;
        var memberOnlySchema = (RecordSchema)AvroSchema.Parse(MemberOnlyRecordSchema);
        var memberOnlyRecord = new GenericRecord(memberOnlySchema);
        memberOnlyRecord.Add("name", "dekaf");
        memberOnlyRecord.Add("age", 42);
        using var memberOnlyStream = new MemoryStream();
        var memberOnlyEncoder = new BinaryEncoder(memberOnlyStream);
        new GenericDatumWriter<GenericRecord>(memberOnlySchema).Write(memberOnlyRecord, memberOnlyEncoder);
        memberOnlyEncoder.Flush();
        _memberOnlyRecordPayload = memberOnlyStream.ToArray();
        _memberOnlyRecordValidator = new AvroInlineRuleValidator(memberOnlySchema);
        _memberOnlyRecordValidator.Validate(_memberOnlyRecordPayload, 11, failFast: false);

        const string NullableAggregateSchema = """
            {
              "type": "record",
              "name": "NullableAggregateBenchmarkRecord",
              "confluent:rules": [{ "name": "size", "expr": "size(this.items) == 2 && this.child.code == 7" }],
              "fields": [
                { "name": "items", "type": ["null", { "type": "array", "items": "int" }] },
                {
                  "name": "child",
                  "type": ["null", {
                    "type": "record",
                    "name": "NullableAggregateBenchmarkChild",
                    "fields": [{ "name": "code", "type": "int" }]
                  }],
                  "confluent:rules": [{ "name": "code", "expr": "this.code == 7" }]
                }
              ]
            }
            """;
        var nullableSchema = (RecordSchema)AvroSchema.Parse(NullableAggregateSchema);
        var nullableChildSchema = (RecordSchema)((UnionSchema)nullableSchema.Fields[1].Schema)[1];
        var nullableChild = new GenericRecord(nullableChildSchema);
        nullableChild.Add("code", 7);
        var nullableRecord = new GenericRecord(nullableSchema);
        nullableRecord.Add("items", s_twoItems);
        nullableRecord.Add("child", nullableChild);
        using var nullableStream = new MemoryStream();
        var nullableEncoder = new BinaryEncoder(nullableStream);
        new GenericDatumWriter<GenericRecord>(nullableSchema).Write(nullableRecord, nullableEncoder);
        nullableEncoder.Flush();
        _nullableAggregatePayload = nullableStream.ToArray();
        _nullableAggregateValidator = new AvroInlineRuleValidator(nullableSchema);
        _nullableAggregateValidator.Validate(_nullableAggregatePayload, 5, failFast: false);

        const string MixedFloatingSchema = """
            {
              "type": "double",
              "confluent:rules": [{
                "name": "precision",
                "expr": "this != 9007199254740993 && this < 9007199254740993"
              }]
            }
            """;
        var floatingSchema = AvroSchema.Parse(MixedFloatingSchema);
        using var floatingStream = new MemoryStream();
        var floatingEncoder = new BinaryEncoder(floatingStream);
        new GenericDatumWriter<double>(floatingSchema).Write(9007199254740992d, floatingEncoder);
        floatingEncoder.Flush();
        _mixedFloatingPayload = floatingStream.ToArray();
        _mixedFloatingValidator = new AvroInlineRuleValidator(floatingSchema);
        _mixedFloatingValidator.Validate(_mixedFloatingPayload, 6, failFast: false);

        const string MixedFloatingArithmeticSchema = """
            {
              "type": "record",
              "name": "MixedFloatingArithmeticBenchmarkRecord",
              "confluent:rules": [{
                "name": "arithmetic",
                "expr": "this.exact + this.floating == 2 && this.exact - this.floating == 0"
              }],
              "fields": [
                { "name": "exact", "type": "long" },
                { "name": "floating", "type": "double" }
              ]
            }
            """;
        var arithmeticSchema = (RecordSchema)AvroSchema.Parse(MixedFloatingArithmeticSchema);
        var arithmeticRecord = new GenericRecord(arithmeticSchema);
        arithmeticRecord.Add("exact", 1L);
        arithmeticRecord.Add("floating", 1d);
        using var arithmeticStream = new MemoryStream();
        var arithmeticEncoder = new BinaryEncoder(arithmeticStream);
        new GenericDatumWriter<GenericRecord>(arithmeticSchema).Write(arithmeticRecord, arithmeticEncoder);
        arithmeticEncoder.Flush();
        _mixedFloatingArithmeticPayload = arithmeticStream.ToArray();
        _mixedFloatingArithmeticValidator = new AvroInlineRuleValidator(arithmeticSchema);
        _mixedFloatingArithmeticValidator.Validate(
            _mixedFloatingArithmeticPayload,
            14,
            failFast: false);

        const string NanAggregateSchema = """
            {
              "type": "record",
              "name": "NaNAggregateBenchmarkRecord",
              "confluent:rules": [{ "name": "not-equal", "expr": "this.left != this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "double" } },
                { "name": "right", "type": { "type": "array", "items": "double" } }
              ]
            }
            """;
        var nanSchema = (RecordSchema)AvroSchema.Parse(NanAggregateSchema);
        var nanRecord = new GenericRecord(nanSchema);
        nanRecord.Add("left", new[] { double.NaN });
        nanRecord.Add("right", new[] { double.NaN });
        using var nanStream = new MemoryStream();
        var nanEncoder = new BinaryEncoder(nanStream);
        new GenericDatumWriter<GenericRecord>(nanSchema).Write(nanRecord, nanEncoder);
        nanEncoder.Flush();
        _nanAggregatePayload = nanStream.ToArray();
        _nanAggregateValidator = new AvroInlineRuleValidator(nanSchema);
        _nanAggregateValidator.Validate(_nanAggregatePayload, 7, failFast: false);

        const string RootNanAggregateSchema = """
            {
              "type": "array",
              "items": "double",
              "confluent:rules": [{ "name": "not-equal", "expr": "this != this" }]
            }
            """;
        var rootNanSchema = (ArraySchema)AvroSchema.Parse(RootNanAggregateSchema);
        using var rootNanStream = new MemoryStream();
        var rootNanEncoder = new BinaryEncoder(rootNanStream);
        new GenericDatumWriter<object>(rootNanSchema).Write(new[] { double.NaN }, rootNanEncoder);
        rootNanEncoder.Flush();
        _rootNanAggregatePayload = rootNanStream.ToArray();
        _rootNanAggregateValidator = new AvroInlineRuleValidator(rootNanSchema);
        _rootNanAggregateValidator.Validate(_rootNanAggregatePayload, 8, failFast: false);

        const string EnumSchemaText = """
            {
              "type": "record",
              "name": "EnumBenchmarkRecord",
              "fields": [{
                "name": "status",
                "type": { "type": "enum", "name": "BenchmarkStatus", "symbols": ["OPEN", "CLOSED"] },
                "confluent:rules": [{ "name": "open", "expr": "this == 'OPEN'" }]
              }]
            }
            """;
        var enumSchema = (RecordSchema)AvroSchema.Parse(EnumSchemaText);
        var statusSchema = (EnumSchema)enumSchema.Fields[0].Schema;
        var enumRecord = new GenericRecord(enumSchema);
        enumRecord.Add("status", new GenericEnum(statusSchema, "OPEN"));
        using var enumStream = new MemoryStream();
        var enumEncoder = new BinaryEncoder(enumStream);
        new GenericDatumWriter<GenericRecord>(enumSchema).Write(enumRecord, enumEncoder);
        enumEncoder.Flush();
        _enumPayload = enumStream.ToArray();
        _enumValidator = new AvroInlineRuleValidator(enumSchema);
        _enumValidator.Validate(_enumPayload, 9, failFast: false);

        const string RootArrayNestedSchemaText = """
            {
              "type": "array",
              "confluent:rules": [{ "name": "size", "expr": "size(this) == 128" }],
              "items": {
                "type": "int",
                "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
              }
            }
            """;
        var rootArrayNestedSchema = (ArraySchema)AvroSchema.Parse(RootArrayNestedSchemaText);
        int[] rootArrayNestedItems = new int[128];
        Array.Fill(rootArrayNestedItems, 1);
        using var rootArrayNestedStream = new MemoryStream();
        var rootArrayNestedEncoder = new BinaryEncoder(rootArrayNestedStream);
        new GenericDatumWriter<object>(rootArrayNestedSchema).Write(
            rootArrayNestedItems,
            rootArrayNestedEncoder);
        rootArrayNestedEncoder.Flush();
        _rootArrayNestedPayload = rootArrayNestedStream.ToArray();
        _rootArrayNestedValidator = new AvroInlineRuleValidator(rootArrayNestedSchema);
        _rootArrayNestedValidator.Validate(_rootArrayNestedPayload, 12, failFast: false);

        const string RootArrayHasSchemaText = """
            {
              "type": "array",
              "confluent:rules": [{ "name": "present", "expr": "has(this)" }],
              "items": "int"
            }
            """;
        _rootArrayHasValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(RootArrayHasSchemaText));
        _rootArrayHasValidator.Validate(_rootArrayNestedPayload, 18, failFast: false);

        const string MemberArrayHasSchemaText = """
            {
              "type": "record",
              "name": "MemberArrayHasBenchmarkRecord",
              "confluent:rules": [{ "name": "present", "expr": "has(this.items)" }],
              "fields": [{ "name": "items", "type": { "type": "array", "items": "int" } }]
            }
            """;
        _memberArrayHasValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(MemberArrayHasSchemaText));
        _memberArrayHasValidator.Validate(_rootArrayNestedPayload, 19, failFast: false);

        const string MapMemberNestedSchemaText = """
            {
              "type": "map",
              "confluent:rules": [{ "name": "selected", "expr": "this.selected.code > 0" }],
              "values": {
                "type": "record",
                "name": "MapMemberNestedBenchmarkValue",
                "fields": [{
                  "name": "code",
                  "type": "int",
                  "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                }]
              }
            }
            """;
        var mapMemberNestedSchema = (MapSchema)AvroSchema.Parse(MapMemberNestedSchemaText);
        var mapMemberNestedValueSchema = (RecordSchema)mapMemberNestedSchema.ValueSchema;
        var mapMemberNestedValues = new Dictionary<string, object>(128);
        for (int index = 0; index < 127; index++)
        {
            var mapValue = new GenericRecord(mapMemberNestedValueSchema);
            mapValue.Add("code", 1);
            mapMemberNestedValues.Add($"entry-{index}", mapValue);
        }

        var selectedMapValue = new GenericRecord(mapMemberNestedValueSchema);
        selectedMapValue.Add("code", 1);
        mapMemberNestedValues.Add("selected", selectedMapValue);
        using var mapMemberNestedStream = new MemoryStream();
        var mapMemberNestedEncoder = new BinaryEncoder(mapMemberNestedStream);
        new GenericDatumWriter<object>(mapMemberNestedSchema).Write(
            mapMemberNestedValues,
            mapMemberNestedEncoder);
        mapMemberNestedEncoder.Flush();
        _mapMemberNestedPayload = mapMemberNestedStream.ToArray();
        _mapMemberNestedValidator = new AvroInlineRuleValidator(mapMemberNestedSchema);
        _mapMemberNestedValidator.Validate(_mapMemberNestedPayload, 13, failFast: false);

        const string MapMemberAggregateSchemaText = """
            {
              "type": "map",
              "confluent:rules": [{ "name": "selected", "expr": "this.selected.code > 0" }],
              "values": {
                "type": "record",
                "name": "MapMemberAggregateBenchmarkValue",
                "confluent:rules": [{ "name": "present", "expr": "has(this.code)" }],
                "fields": [{ "name": "code", "type": "int" }]
              }
            }
            """;
        _mapMemberAggregateValidator = new AvroInlineRuleValidator(
            AvroSchema.Parse(MapMemberAggregateSchemaText));
        _mapMemberAggregateValidator.Validate(_mapMemberNestedPayload, 20, failFast: false);

        var unionSchemaText = new StringBuilder(
            "{\"type\":[\"null\",{\"type\":\"record\",\"name\":\"UnionMemberNestedBenchmarkValue\",\"fields\":[");
        for (int index = 0; index < 128; index++)
        {
            if (index != 0)
            {
                unionSchemaText.Append(',');
            }

            unionSchemaText.Append("{\"name\":\"field").Append(index).Append("\",\"type\":\"int\"");
            if (index == 0)
            {
                unionSchemaText.Append(
                    ",\"confluent:rules\":[{\"name\":\"positive\",\"expr\":\"this > 0\"}]");
            }

            unionSchemaText.Append('}');
        }

        unionSchemaText.Append(
            "]}],\"confluent:rules\":[{\"name\":\"selected\",\"expr\":\"this.field127 > 0\"}]}");
        var unionMemberNestedSchema = (UnionSchema)AvroSchema.Parse(unionSchemaText.ToString());
        var unionMemberNestedValueSchema = (RecordSchema)unionMemberNestedSchema[1];
        var unionMemberNestedValue = new GenericRecord(unionMemberNestedValueSchema);
        for (int index = 0; index < 128; index++)
        {
            unionMemberNestedValue.Add($"field{index}", 1);
        }

        using var unionMemberNestedStream = new MemoryStream();
        var unionMemberNestedEncoder = new BinaryEncoder(unionMemberNestedStream);
        new GenericDatumWriter<object>(unionMemberNestedSchema).Write(
            unionMemberNestedValue,
            unionMemberNestedEncoder);
        unionMemberNestedEncoder.Flush();
        _unionMemberNestedPayload = unionMemberNestedStream.ToArray();
        _unionMemberNestedValidator = new AvroInlineRuleValidator(unionMemberNestedSchema);
        _unionMemberNestedValidator.Validate(_unionMemberNestedPayload, 14, failFast: false);

        const string MixedRootMemberNestedSchemaText = """
            {
              "type": "record",
              "name": "MixedRootMemberNestedBenchmarkRecord",
              "confluent:rules": [{
                "name": "root-and-member",
                "expr": "size(this) == 1 && size(this.items) == 128"
              }],
              "fields": [{
                "name": "items",
                "confluent:rules": [{ "name": "field-size", "expr": "size(this) == 128" }],
                "type": {
                  "type": "array",
                  "items": {
                    "type": "int",
                    "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                  }
                }
              }]
            }
            """;
        var mixedRootMemberNestedSchema = (RecordSchema)AvroSchema.Parse(
            MixedRootMemberNestedSchemaText);
        var mixedRootMemberNestedRecord = new GenericRecord(mixedRootMemberNestedSchema);
        mixedRootMemberNestedRecord.Add("items", Enumerable.Range(1, 128).ToArray());
        using var mixedRootMemberNestedStream = new MemoryStream();
        var mixedRootMemberNestedEncoder = new BinaryEncoder(mixedRootMemberNestedStream);
        new GenericDatumWriter<GenericRecord>(mixedRootMemberNestedSchema).Write(
            mixedRootMemberNestedRecord,
            mixedRootMemberNestedEncoder);
        mixedRootMemberNestedEncoder.Flush();
        _mixedRootMemberNestedPayload = mixedRootMemberNestedStream.ToArray();
        _mixedRootMemberNestedValidator = new AvroInlineRuleValidator(mixedRootMemberNestedSchema);
        _mixedRootMemberNestedValidator.Validate(
            _mixedRootMemberNestedPayload,
            15,
            failFast: false);

        const string MixedRootFieldRuleSchemaText = """
            {
              "type": "record",
              "name": "MixedRootFieldRuleBenchmarkRecord",
              "confluent:rules": [{
                "name": "root-and-member",
                "expr": "this == this && has(this.items)"
              }],
              "fields": [{
                "name": "items",
                "confluent:rules": [{ "name": "field-size", "expr": "size(this) == 128" }],
                "type": { "type": "array", "items": "int" }
              }]
            }
            """;
        var mixedRootFieldRuleSchema = (RecordSchema)AvroSchema.Parse(MixedRootFieldRuleSchemaText);
        var mixedRootFieldRuleRecord = new GenericRecord(mixedRootFieldRuleSchema);
        mixedRootFieldRuleRecord.Add("items", Enumerable.Range(1, 128).ToArray());
        using var mixedRootFieldRuleStream = new MemoryStream();
        var mixedRootFieldRuleEncoder = new BinaryEncoder(mixedRootFieldRuleStream);
        new GenericDatumWriter<GenericRecord>(mixedRootFieldRuleSchema).Write(
            mixedRootFieldRuleRecord,
            mixedRootFieldRuleEncoder);
        mixedRootFieldRuleEncoder.Flush();
        _mixedRootFieldRulePayload = mixedRootFieldRuleStream.ToArray();
        _mixedRootFieldRuleValidator = new AvroInlineRuleValidator(mixedRootFieldRuleSchema);
        _mixedRootFieldRuleValidator.Validate(_mixedRootFieldRulePayload, 21, failFast: false);

        const string FieldMemberNestedSchemaText = """
            {
              "type": "record",
              "name": "FieldMemberNestedBenchmarkRecord",
              "fields": [{
                "name": "child",
                "confluent:rules": [{ "name": "selected", "expr": "this.code == 1" }],
                "type": {
                  "type": "record",
                  "name": "FieldMemberNestedBenchmarkChild",
                  "fields": [
                    { "name": "code", "type": "int" },
                    {
                      "name": "items",
                      "type": {
                        "type": "array",
                        "items": {
                          "type": "int",
                          "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                        }
                      }
                    }
                  ]
                }
              }]
            }
            """;
        var fieldMemberNestedSchema = (RecordSchema)AvroSchema.Parse(FieldMemberNestedSchemaText);
        var fieldMemberNestedChildSchema = (RecordSchema)fieldMemberNestedSchema.Fields[0].Schema;
        var fieldMemberNestedChild = new GenericRecord(fieldMemberNestedChildSchema);
        fieldMemberNestedChild.Add("code", 1);
        fieldMemberNestedChild.Add("items", Enumerable.Range(1, 128).ToArray());
        var fieldMemberNestedRecord = new GenericRecord(fieldMemberNestedSchema);
        fieldMemberNestedRecord.Add("child", fieldMemberNestedChild);
        using var fieldMemberNestedStream = new MemoryStream();
        var fieldMemberNestedEncoder = new BinaryEncoder(fieldMemberNestedStream);
        new GenericDatumWriter<GenericRecord>(fieldMemberNestedSchema).Write(
            fieldMemberNestedRecord,
            fieldMemberNestedEncoder);
        fieldMemberNestedEncoder.Flush();
        _fieldMemberNestedPayload = fieldMemberNestedStream.ToArray();
        _fieldMemberNestedValidator = new AvroInlineRuleValidator(fieldMemberNestedSchema);
        _fieldMemberNestedValidator.Validate(_fieldMemberNestedPayload, 28, failFast: false);

        const string DescendantFieldMemberNestedSchemaText = """
            {
              "type": "record",
              "name": "DescendantFieldMemberNestedBenchmarkRecord",
              "fields": [{
                "name": "container",
                "confluent:rules": [{ "name": "selected", "expr": "this.child.code == 1" }],
                "type": {
                  "type": "record",
                  "name": "DescendantFieldMemberNestedBenchmarkContainer",
                  "fields": [{
                    "name": "child",
                    "type": {
                      "type": "record",
                      "name": "DescendantFieldMemberNestedBenchmarkChild",
                      "fields": [
                        {
                          "name": "items",
                          "type": { "type": "array", "items": "int" }
                        },
                        { "name": "code", "type": "int" },
                        {
                          "name": "guard",
                          "type": "int",
                          "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                        }
                      ]
                    }
                  }]
                }
              }]
            }
            """;
        var descendantSchema = (RecordSchema)AvroSchema.Parse(
            DescendantFieldMemberNestedSchemaText);
        var descendantContainerSchema = (RecordSchema)descendantSchema.Fields[0].Schema;
        var descendantChildSchema = (RecordSchema)descendantContainerSchema.Fields[0].Schema;
        var descendantChild = new GenericRecord(descendantChildSchema);
        descendantChild.Add("items", Enumerable.Range(1, 1024).ToArray());
        descendantChild.Add("code", 1);
        descendantChild.Add("guard", 1);
        var descendantContainer = new GenericRecord(descendantContainerSchema);
        descendantContainer.Add("child", descendantChild);
        var descendantRecord = new GenericRecord(descendantSchema);
        descendantRecord.Add("container", descendantContainer);
        using var descendantStream = new MemoryStream();
        var descendantEncoder = new BinaryEncoder(descendantStream);
        new GenericDatumWriter<GenericRecord>(descendantSchema).Write(
            descendantRecord,
            descendantEncoder);
        descendantEncoder.Flush();
        _descendantFieldMemberNestedPayload = descendantStream.ToArray();
        _descendantFieldMemberNestedValidator = new AvroInlineRuleValidator(descendantSchema);
        _descendantFieldMemberNestedValidator.Validate(
            _descendantFieldMemberNestedPayload,
            30,
            failFast: false);

        const string UnionMapFieldMemberNestedSchemaText = """
            {
              "type": "record",
              "name": "UnionMapFieldMemberNestedBenchmarkRecord",
              "fields": [{
                "name": "value",
                "type": ["null", {
                  "type": "map",
                  "values": "int"
                }],
                "confluent:rules": [{ "name": "selected", "expr": "this.selected == 1" }]
              }]
            }
            """;
        var unionMapSchema = (RecordSchema)AvroSchema.Parse(UnionMapFieldMemberNestedSchemaText);
        var unionMapValues = new Dictionary<string, object>(1024);
        for (int index = 0; index < 1023; index++)
        {
            unionMapValues.Add($"item-{index}", 1);
        }

        unionMapValues.Add("selected", 1);
        var unionMapRecord = new GenericRecord(unionMapSchema);
        unionMapRecord.Add("value", unionMapValues);
        using var unionMapStream = new MemoryStream();
        var unionMapEncoder = new BinaryEncoder(unionMapStream);
        new GenericDatumWriter<GenericRecord>(unionMapSchema).Write(unionMapRecord, unionMapEncoder);
        unionMapEncoder.Flush();
        _unionMapFieldMemberNestedPayload = unionMapStream.ToArray();
        _unionMapFieldMemberNestedValidator = new AvroInlineRuleValidator(unionMapSchema);
        _unionMapFieldMemberNestedValidator.Validate(
            _unionMapFieldMemberNestedPayload,
            30,
            failFast: false);

        const string SchemaRuledFieldSizeSchemaText = """
            {
              "type": "record",
              "name": "SchemaRuledFieldSizeBenchmarkRecord",
              "confluent:rules": [{
                "name": "root-and-member-size",
                "expr": "size(this) == 1 && size(this.items) == 128"
              }],
              "fields": [{
                "name": "items",
                "type": {
                  "type": "array",
                  "items": "int",
                  "confluent:rules": [{ "name": "schema-present", "expr": "this == this" }]
                }
              }]
            }
            """;
        var schemaRuledFieldSizeSchema = (RecordSchema)AvroSchema.Parse(SchemaRuledFieldSizeSchemaText);
        var schemaRuledFieldSizeRecord = new GenericRecord(schemaRuledFieldSizeSchema);
        schemaRuledFieldSizeRecord.Add("items", Enumerable.Range(1, 128).ToArray());
        using var schemaRuledFieldSizeStream = new MemoryStream();
        var schemaRuledFieldSizeEncoder = new BinaryEncoder(schemaRuledFieldSizeStream);
        new GenericDatumWriter<GenericRecord>(schemaRuledFieldSizeSchema).Write(
            schemaRuledFieldSizeRecord,
            schemaRuledFieldSizeEncoder);
        schemaRuledFieldSizeEncoder.Flush();
        _schemaRuledFieldSizePayload = schemaRuledFieldSizeStream.ToArray();
        _schemaRuledFieldSizeValidator = new AvroInlineRuleValidator(schemaRuledFieldSizeSchema);
        _schemaRuledFieldSizeValidator.Validate(_schemaRuledFieldSizePayload, 22, failFast: false);

        const string NestedMemberFrameSchemaText = """
            {
              "type": "record",
              "name": "NestedMemberFrameBenchmarkRecord",
              "confluent:rules": [{
                "name": "parent-members",
                "expr": "size(this) == 2 && this.name == 'dekaf' && this.child.value == 1"
              }],
              "fields": [
                { "name": "name", "type": "string" },
                {
                  "name": "child",
                  "type": {
                    "type": "record",
                    "name": "NestedMemberFrameBenchmarkChild",
                    "confluent:rules": [{
                      "name": "child-member",
                      "expr": "size(this) == 1 && this.value == 1"
                    }],
                    "fields": [{ "name": "value", "type": "int" }]
                  }
                }
              ]
            }
            """;
        var nestedMemberFrameSchema = (RecordSchema)AvroSchema.Parse(
            NestedMemberFrameSchemaText);
        var nestedMemberFrameChildSchema = (RecordSchema)nestedMemberFrameSchema.Fields[1].Schema;
        var nestedMemberFrameChild = new GenericRecord(nestedMemberFrameChildSchema);
        nestedMemberFrameChild.Add("value", 1);
        var nestedMemberFrameRecord = new GenericRecord(nestedMemberFrameSchema);
        nestedMemberFrameRecord.Add("name", "dekaf");
        nestedMemberFrameRecord.Add("child", nestedMemberFrameChild);
        using var nestedMemberFrameStream = new MemoryStream();
        var nestedMemberFrameEncoder = new BinaryEncoder(nestedMemberFrameStream);
        new GenericDatumWriter<GenericRecord>(nestedMemberFrameSchema).Write(
            nestedMemberFrameRecord,
            nestedMemberFrameEncoder);
        nestedMemberFrameEncoder.Flush();
        _nestedMemberFramePayload = nestedMemberFrameStream.ToArray();
        _nestedMemberFrameValidator = new AvroInlineRuleValidator(nestedMemberFrameSchema);
        _nestedMemberFrameValidator.Validate(_nestedMemberFramePayload, 16, failFast: false);

        SetupRecursiveValidationBenchmark();
        SetupRecursivePrefixBenchmark();
        SetupRecursiveFieldRuleBenchmark();
    }

    private void SetupRecursiveValidationBenchmark()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursiveValidationBenchmarkNode",
              "fields": [
                {
                  "name": "value",
                  "type": "int",
                  "confluent:rules": [{ "name": "nonnegative", "expr": "this >= 0" }]
                },
                { "name": "next", "type": ["null", "RecursiveValidationBenchmarkNode"] }
              ]
            }
            """;
        var schema = AvroSchema.Parse(SchemaText);
        byte[] payload = new byte[16];
        for (int index = 0; index < 7; index++)
        {
            payload[index * 2 + 1] = 2;
        }

        _recursiveValidationPayload = payload;
        _recursiveValidationValidator = new AvroInlineRuleValidator(schema);
        _recursiveValidationValidator.Validate(
            _recursiveValidationPayload,
            31,
            failFast: false);
    }

    private void SetupRecursivePrefixBenchmark()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursivePrefixBenchmarkNode",
              "confluent:rules": [{ "name": "marker", "expr": "this.marker >= 0" }],
              "fields": [
                { "name": "next", "type": ["null", "RecursivePrefixBenchmarkNode"] },
                { "name": "marker", "type": "int" }
              ]
            }
            """;
        byte[] payload = new byte[16];
        payload.AsSpan(0, 7).Fill(2);
        _recursivePrefixPayload = payload;
        _recursivePrefixValidator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        _recursivePrefixValidator.Validate(_recursivePrefixPayload, 32, failFast: false);
    }

    private void SetupRecursiveFieldRuleBenchmark()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursiveFieldBenchmarkWrapper",
              "fields": [{
                "name": "node",
                "type": {
                  "type": "record",
                  "name": "RecursiveFieldBenchmarkNode",
                  "fields": [
                    { "name": "next", "type": ["null", "RecursiveFieldBenchmarkNode"] }
                  ]
                },
                "confluent:rules": [{ "name": "self", "expr": "this == this" }]
              }]
            }
            """;
        byte[] payload = new byte[8];
        payload.AsSpan(0, 7).Fill(2);
        _recursiveFieldRulePayload = payload;
        _recursiveFieldRuleValidator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        _recursiveFieldRuleValidator.Validate(_recursiveFieldRulePayload, 33, failFast: false);
    }

    [Benchmark]
    public void ValidateWarmedValidPayload()
    {
        _validator.Validate(_payload, 1, failFast: false);
    }

    [Benchmark]
    public void ValidateEqualArraysWithIdenticalEncoding()
    {
        _arrayEqualityValidator.Validate(_equalArrayPayload, 2, failFast: false);
    }

    [Benchmark]
    public void ValidateEqualArraysWithDifferentBlocks()
    {
        _arrayEqualityValidator.Validate(_segmentedArrayPayload, 2, failFast: false);
    }

    [Benchmark]
    public void ValidateConditionalEqualArraysWithDifferentBlocks()
    {
        _conditionalArrayEqualityValidator.Validate(_segmentedArrayPayload, 10, failFast: false);
    }

    [Benchmark]
    public void ValidateConditionalArraySize()
    {
        _conditionalArraySizeValidator.Validate(
            _conditionalArraySizePayload,
            21,
            failFast: false);
    }

    [Benchmark]
    public void ValidateEqualUnionArraysControl()
    {
        _unionArrayEqualityValidator.Validate(
            _equalUnionArrayControlPayload,
            17,
            failFast: false);
    }

    [Benchmark]
    public void ValidateEqualUnionArraysWithDifferentOrdering()
    {
        _unionArrayEqualityValidator.Validate(
            _equalUnionArrayReorderedPayload,
            17,
            failFast: false);
    }

    [Benchmark]
    public void ValidateEqualUnionAndConcreteArrays()
    {
        _unionConcreteArrayEqualityValidator.Validate(
            _equalUnionConcreteArrayPayload,
            20,
            failFast: false);
    }

    [Benchmark]
    public void ValidateEqualMapsWithDifferentOrder()
    {
        _mapEqualityValidator.Validate(_reorderedMapPayload, 3, failFast: false);
    }

    [Benchmark]
    public void ValidateRecordSize()
    {
        _recordSizeValidator.Validate(_recordSizePayload, 4, failFast: false);
    }

    [Benchmark]
    public void ValidateMemberOnlyRecordRule()
    {
        _memberOnlyRecordValidator.Validate(_memberOnlyRecordPayload, 11, failFast: false);
    }

    [Benchmark]
    public void ValidateNullableAggregateMembers()
    {
        _nullableAggregateValidator.Validate(_nullableAggregatePayload, 5, failFast: false);
    }

    [Benchmark]
    public void ValidateMixedFloatingComparison()
    {
        _mixedFloatingValidator.Validate(_mixedFloatingPayload, 6, failFast: false);
    }

    [Benchmark]
    public void ValidateMixedFloatingArithmetic()
    {
        _mixedFloatingArithmeticValidator.Validate(
            _mixedFloatingArithmeticPayload,
            14,
            failFast: false);
    }

    [Benchmark]
    public void ValidateNaNAggregateInequality()
    {
        _nanAggregateValidator.Validate(_nanAggregatePayload, 7, failFast: false);
    }

    [Benchmark]
    public void ValidateRootNaNAggregateInequality()
    {
        _rootNanAggregateValidator.Validate(_rootNanAggregatePayload, 8, failFast: false);
    }

    [Benchmark]
    public void ValidateEnumRule()
    {
        _enumValidator.Validate(_enumPayload, 9, failFast: false);
    }

    [Benchmark]
    public void ValidateRootArrayWithNestedRules()
    {
        _rootArrayNestedValidator.Validate(_rootArrayNestedPayload, 12, failFast: false);
    }

    [Benchmark]
    public void ValidateRootArrayWithoutSizeDemand()
    {
        _rootArrayHasValidator.Validate(_rootArrayNestedPayload, 18, failFast: false);
    }

    [Benchmark]
    public void ValidateMemberArrayWithoutSizeDemand()
    {
        _memberArrayHasValidator.Validate(_rootArrayNestedPayload, 19, failFast: false);
    }

    [Benchmark]
    public void ValidateMapMemberWithNestedRules()
    {
        _mapMemberNestedValidator.Validate(_mapMemberNestedPayload, 13, failFast: false);
    }

    [Benchmark]
    public void ValidateMapMemberWithoutSizeDemand()
    {
        _mapMemberAggregateValidator.Validate(_mapMemberNestedPayload, 20, failFast: false);
    }

    [Benchmark]
    public void ValidateUnionMemberWithNestedRules()
    {
        _unionMemberNestedValidator.Validate(_unionMemberNestedPayload, 14, failFast: false);
    }

    [Benchmark]
    public void ValidateMixedRootMemberWithNestedRules()
    {
        _mixedRootMemberNestedValidator.Validate(
            _mixedRootMemberNestedPayload,
            15,
            failFast: false);
    }

    [Benchmark]
    public void ValidateMixedRootWithAggregateFieldRule()
    {
        _mixedRootFieldRuleValidator.Validate(_mixedRootFieldRulePayload, 21, failFast: false);
    }

    [Benchmark]
    public void ValidateAggregateFieldMemberWithNestedRules()
    {
        _fieldMemberNestedValidator.Validate(_fieldMemberNestedPayload, 28, failFast: false);
    }

    [Benchmark]
    public void ValidateDescendantFieldMemberWithNestedRules()
    {
        _descendantFieldMemberNestedValidator.Validate(
            _descendantFieldMemberNestedPayload,
            30,
            failFast: false);
    }

    [Benchmark]
    public void ValidateUnionMapFieldMemberWithNestedRules()
    {
        _unionMapFieldMemberNestedValidator.Validate(
            _unionMapFieldMemberNestedPayload,
            30,
            failFast: false);
    }

    [Benchmark]
    public void ValidateSchemaRuledAggregateFieldSize()
    {
        _schemaRuledFieldSizeValidator.Validate(_schemaRuledFieldSizePayload, 22, failFast: false);
    }

    [Benchmark]
    public void ValidateNestedMemberFrames()
    {
        _nestedMemberFrameValidator.Validate(_nestedMemberFramePayload, 16, failFast: false);
    }

    [Benchmark]
    public void ValidateRecursivePayload()
    {
        _recursiveValidationValidator.Validate(_recursiveValidationPayload, 31, failFast: false);
    }

    [Benchmark]
    public void ValidateRecursivePrefix()
    {
        _recursivePrefixValidator.Validate(_recursivePrefixPayload, 32, failFast: false);
    }

    [Benchmark]
    public void ValidateRecursiveFieldRule()
    {
        _recursiveFieldRuleValidator.Validate(_recursiveFieldRulePayload, 33, failFast: false);
    }
}
