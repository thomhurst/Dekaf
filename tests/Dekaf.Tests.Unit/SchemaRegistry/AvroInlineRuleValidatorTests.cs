using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using Avro;
using Avro.Generic;
using Avro.IO;
using Avro.Specific;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;
using NSubstitute;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public partial class AvroInlineRuleValidatorTests
{
    private static readonly int[] s_twoItems = [1, 2];
    private static readonly int[] s_onePositiveItem = [3];
    private static readonly int[] s_threePositiveItems = [4, 5, 6];
    private static readonly float[] s_oneFloat = [1f];
    private static readonly float[] s_twoFloat = [2f];
    private static readonly string[] s_oneString = ["a"];
    private static readonly byte[][] s_oneBytes = [[(byte)'a']];

    private const string IntegrationSchema = """
        {
          "type": "record",
          "name": "IntegratedRuleRecord",
          "fields": [{
            "name": "age",
            "type": "int",
            "confluent:rules": [{ "name": "age", "expr": "this >= 0" }]
          }]
        }
        """;

    [Test]
    public async Task Validate_AggregatesRecordFieldArrayAndMapRules()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "InlineRuleRecord",
              "confluent:rules": [{ "name": "root", "expr": "this.name != 'forbidden'" }],
              "fields": [
                {
                  "name": "name",
                  "type": "string",
                  "confluent:rules": [{ "name": "name", "doc": "name required", "expr": "size(this) > 0" }]
                },
                {
                  "name": "items",
                  "type": {
                    "type": "array",
                    "items": {
                      "type": "int",
                      "confluent:rules": [{ "name": "positive", "expr": "this >= 0" }]
                    }
                  }
                },
                {
                  "name": "labels",
                  "type": {
                    "type": "map",
                    "values": {
                      "type": "string",
                      "confluent:rules": [{ "name": "label", "expr": "size(this) > 0" }]
                    }
                  }
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("name", "forbidden");
        record.Add("items", new[] { 1, -1 });
        record.Add("labels", new Dictionary<string, string> { ["region"] = "" });
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 17, failFast: false));
        ValidationRulesFailedException failFastException = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 17, failFast: true));

        await Assert.That(exception.Violations.Count).IsEqualTo(3);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("root");
        await Assert.That(exception.Message).Contains("$: root");
        await Assert.That(exception.Message).Contains("$.items[1]: positive");
        await Assert.That(exception.Message).Contains("$.labels[\"region\"]: label");
        await Assert.That(failFastException.Violations.Count).IsEqualTo(1);
        await Assert.That(failFastException.Violations[0].Rule.Name).IsEqualTo("root");
    }

    [Test]
    public async Task Validate_RootAggregateValueAndNestedRulesShareTraversal()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RootValueNestedRuleRecord",
              "confluent:rules": [{ "name": "root-size", "expr": "size(this) == 1" }],
              "fields": [{
                "name": "items",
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("items", s_twoItems);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("items", new[] { 1, -1 });
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");
    }

    [Test]
    public async Task Validate_MixedRootAndMemberRulesShareNestedTraversal()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "MixedRootMemberNestedRuleRecord",
              "confluent:rules": [{
                "name": "root-and-member",
                "expr": "size(this) == 1 && size(this.items) == 2"
              }],
              "fields": [{
                "name": "items",
                "confluent:rules": [{ "name": "field-size", "expr": "size(this) == 2" }],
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("items", s_twoItems);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("items", new[] { 1, -1 });
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");
    }

    [Test]
    public async Task Validate_AggregateFieldMemberAndNestedRulesShareTraversal()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "FieldMemberNestedRuleRecord",
              "fields": [{
                "name": "child",
                "confluent:rules": [{ "name": "field-member", "expr": "this.code > 0" }],
                "type": {
                  "type": "record",
                  "name": "FieldMemberNestedRuleChild",
                  "fields": [{
                    "name": "code",
                    "type": "int",
                    "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                  }]
                }
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)schema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", 1);
        var record = new GenericRecord(schema);
        record.Add("child", child);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 28, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 28, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        child.Add("code", -1);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 28, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations.Count).IsEqualTo(2);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("field-member");
        await Assert.That(exception.Violations[1].Rule.Name).IsEqualTo("positive");
    }

    [Test]
    public async Task Validate_DescendantFieldMemberAndNestedRulesShareTraversal()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "DescendantFieldMemberRuleRecord",
              "fields": [{
                "name": "container",
                "confluent:rules": [{ "name": "descendant", "expr": "this.child.code > 0" }],
                "type": {
                  "type": "record",
                  "name": "DescendantFieldMemberContainer",
                  "fields": [{
                    "name": "child",
                    "type": {
                      "type": "record",
                      "name": "DescendantFieldMemberChild",
                      "fields": [{
                        "name": "code",
                        "type": "int",
                        "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                      }]
                    }
                  }]
                }
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var containerSchema = (RecordSchema)schema.Fields[0].Schema;
        var childSchema = (RecordSchema)containerSchema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", 1);
        var container = new GenericRecord(containerSchema);
        container.Add("child", child);
        var record = new GenericRecord(schema);
        record.Add("container", container);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 30, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 30, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        child.Add("code", -1);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 30, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations.Count).IsEqualTo(2);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("descendant");
        await Assert.That(exception.Violations[1].Rule.Name).IsEqualTo("positive");
    }

    [Test]
    public async Task Validate_MixedParentAndNestedMemberRulesPreserveParentMembers()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ParentMemberFrameRecord",
              "confluent:rules": [{
                "name": "parent-members",
                "expr": "size(this) == 2 && this.name == 'allowed' && this.child.value == 1"
              }],
              "fields": [
                { "name": "name", "type": "string" },
                {
                  "name": "child",
                  "type": {
                    "type": "record",
                    "name": "NestedMemberFrameRecord",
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)schema.Fields[1].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("value", 1);
        var record = new GenericRecord(schema);
        record.Add("name", "allowed");
        record.Add("child", child);
        var validator = new AvroInlineRuleValidator(schema);
        byte[] payload = Serialize(record, schema);

        validator.Validate(payload, 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_RecordMemberFailFastRetainsOnlyFirstNestedViolation()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecordFailFastNestedRuleValue",
              "confluent:rules": [{ "name": "selected", "expr": "has(this.items)" }],
              "fields": [{
                "name": "items",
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var singleValue = new GenericRecord(schema);
        singleValue.Add("items", new[] { -1 });
        var manyValue = new GenericRecord(schema);
        manyValue.Add("items", Enumerable.Repeat(-1, 128).ToArray());
        byte[] singlePayload = Serialize(singleValue, schema);
        byte[] manyPayload = Serialize(manyValue, schema);
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(manyPayload, 18, failFast: true));
        AvroValueRulePlan plan = CreateRulePlan(schema);
        _ = MeasureFailFastTraversalAllocation(plan, singlePayload);
        _ = MeasureFailFastTraversalAllocation(plan, manyPayload);
        long singleAllocated = MeasureFailFastTraversalAllocation(plan, singlePayload);
        long manyAllocated = MeasureFailFastTraversalAllocation(plan, manyPayload);

        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");
        await Assert.That(manyAllocated).IsLessThanOrEqualTo(singleAllocated + 1024);
    }

    [Test]
    public async Task Validate_RootArrayAndMapValuesShareNestedTraversal()
    {
        const string ArraySchemaText = """
            {
              "type": "array",
              "confluent:rules": [{ "name": "array-size", "expr": "size(this) == 2" }],
              "items": {
                "type": "int",
                "confluent:rules": [{ "name": "positive-item", "expr": "this > 0" }]
              }
            }
            """;
        const string MapSchemaText = """
            {
              "type": "map",
              "confluent:rules": [{ "name": "map-size", "expr": "size(this) == 1" }],
              "values": {
                "type": "int",
                "confluent:rules": [{ "name": "positive-value", "expr": "this > 0" }]
              }
            }
            """;
        ReadOnlyMemory<byte> arrayPayload = new byte[] { 4, 2, 4, 0 };
        ReadOnlyMemory<byte> mapPayload = new byte[]
        {
            2, 12, (byte)'r', (byte)'e', (byte)'g', (byte)'i', (byte)'o', (byte)'n', 2, 0
        };
        var arrayValidator = new AvroInlineRuleValidator(AvroSchema.Parse(ArraySchemaText));
        var mapValidator = new AvroInlineRuleValidator(AvroSchema.Parse(MapSchemaText));

        arrayValidator.Validate(arrayPayload, 17, failFast: false);
        mapValidator.Validate(mapPayload, 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            arrayValidator.Validate(arrayPayload, 17, failFast: false);
            mapValidator.Validate(mapPayload, 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_RecordRulesResolveStringMapKeys()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "MapMemberRuleRecord",
              "confluent:rules": [{
                "name": "region",
                "expr": "this.labels.region == 'us' && !has(this.labels.missing)"
              }],
              "fields": [{ "name": "labels", "type": { "type": "map", "values": "string" } }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("labels", new Dictionary<string, string> { ["region"] = "us" });
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 17, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 17, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("labels", new Dictionary<string, string> { ["region"] = "eu" });
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 17, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("region");
    }

    [Test]
    public async Task Validate_RecordMemberAliasesAndNullableNestedRecord()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "AliasRuleRecord",
              "confluent:rules": [{ "name": "alias", "expr": "this.oldName == 'ok' && this.child.code == 7" }],
              "fields": [
                { "name": "name", "aliases": ["oldName"], "type": "string" },
                {
                  "name": "child",
                  "type": ["null", {
                    "type": "record",
                    "name": "Child",
                    "fields": [{ "name": "code", "type": "int" }]
                  }]
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)((UnionSchema)schema.Fields[1].Schema)[1];
        var child = new GenericRecord(childSchema);
        child.Add("code", 7);
        var record = new GenericRecord(schema);
        record.Add("name", "ok");
        record.Add("child", child);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(Serialize(record, schema), 18, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_NullableRecordFieldRuleResolvesSelectedBranchMembers()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NullableFieldRuleRecord",
              "fields": [{
                "name": "child",
                "type": ["null", {
                  "type": "record",
                  "name": "NullableFieldRuleChild",
                  "fields": [{
                    "name": "code",
                    "type": "int",
                    "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                  }]
                }],
                "confluent:rules": [{ "name": "code", "expr": "this.code == 7" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)((UnionSchema)schema.Fields[0].Schema)[1];
        var child = new GenericRecord(childSchema);
        var record = new GenericRecord(schema);
        record.Add("child", child);
        var validator = new AvroInlineRuleValidator(schema);

        child.Add("code", 7);
        byte[] payload = Serialize(record, schema);
        validator.Validate(payload, 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        child.Add("code", 8);
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 18, failFast: false));
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_RecordUnionFieldRuleResolvesEverySelectedBranch()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "MultiRecordUnionFieldRule",
              "fields": [{
                "name": "value",
                "type": [
                  { "type": "record", "name": "FirstUnionRuleBranch", "fields": [{ "name": "code", "type": "int" }] },
                  { "type": "record", "name": "SecondUnionRuleBranch", "fields": [{ "name": "code", "type": "int" }] }
                ],
                "confluent:rules": [{ "name": "code", "expr": "this.code > 0" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var union = (UnionSchema)schema.Fields[0].Schema;
        var record = new GenericRecord(schema);
        var validator = new AvroInlineRuleValidator(schema);

        for (int branchIndex = 0; branchIndex < union.Count; branchIndex++)
        {
            var branch = (RecordSchema)union[branchIndex];
            var value = new GenericRecord(branch);
            value.Add("code", 1);
            record.Add("value", value);
            validator.Validate(Serialize(record, schema), 18, failFast: false);

            value.Add("code", -1);
            Assert.Throws<ValidationRulesFailedException>(() =>
                validator.Validate(Serialize(record, schema), 18, failFast: false));
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_MapMemberAndNestedRulesPreserveParentFirstOrder()
    {
        const string SchemaText = """
            {
              "type": "map",
              "confluent:rules": [{ "name": "selected", "expr": "this.selected.code > 0" }],
              "values": {
                "type": "record",
                "name": "MapNestedRuleValue",
                "fields": [{
                  "name": "code",
                  "type": "int",
                  "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                }]
              }
            }
            """;
        var schema = (MapSchema)AvroSchema.Parse(SchemaText);
        var valueSchema = (RecordSchema)schema.ValueSchema;
        var invalidValue = new GenericRecord(valueSchema);
        invalidValue.Add("code", -1);
        byte[] payload = Serialize(
            new Dictionary<string, object> { ["selected"] = invalidValue },
            schema);
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException all = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload, 18, failFast: false));
        ValidationRulesFailedException first = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload, 18, failFast: true));

        await Assert.That(all.Violations).Count().IsEqualTo(2);
        await Assert.That(all.Violations[0].Rule.Name).IsEqualTo("selected");
        await Assert.That(all.Violations[1].Rule.Name).IsEqualTo("positive");
        await Assert.That(first.Violations).HasSingleItem();
        await Assert.That(first.Violations[0].Rule.Name).IsEqualTo("selected");
    }

    [Test]
    public async Task Validate_MapMemberFailFastRetainsOnlyFirstNestedViolation()
    {
        const string SchemaText = """
            {
              "type": "map",
              "confluent:rules": [{ "name": "selected", "expr": "has(this.selected)" }],
              "values": {
                "type": "record",
                "name": "MapFailFastNestedRuleValue",
                "fields": [{
                  "name": "code",
                  "type": "int",
                  "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                }]
              }
            }
            """;
        var schema = (MapSchema)AvroSchema.Parse(SchemaText);
        var valueSchema = (RecordSchema)schema.ValueSchema;
        var invalidValue = new GenericRecord(valueSchema);
        invalidValue.Add("code", -1);
        byte[] singlePayload = Serialize(
            new Dictionary<string, object> { ["selected"] = invalidValue },
            schema);
        var manyValues = new Dictionary<string, object>(128) { ["selected"] = invalidValue };
        for (int index = 1; index < 128; index++)
        {
            manyValues.Add($"entry-{index}", invalidValue);
        }

        byte[] manyPayload = Serialize(manyValues, schema);
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(manyPayload, 18, failFast: true));
        AvroValueRulePlan plan = CreateRulePlan(schema);
        _ = MeasureFailFastTraversalAllocation(plan, singlePayload);
        _ = MeasureFailFastTraversalAllocation(plan, manyPayload);
        long singleAllocated = MeasureFailFastTraversalAllocation(plan, singlePayload);
        long manyAllocated = MeasureFailFastTraversalAllocation(plan, manyPayload);

        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");
        await Assert.That(manyAllocated).IsLessThanOrEqualTo(singleAllocated + 1024);
    }

    [Test]
    public async Task Validate_MapMemberSizeDemandUsesMatchedEntrySize()
    {
        const string SchemaText = """
            {
              "type": "map",
              "confluent:rules": [{
                "name": "entry-sizes",
                "expr": "size(this.selected) == 2 && size(this.other) == 1"
              }],
              "values": {
                "type": "array",
                "items": {
                  "type": "int",
                  "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                }
              }
            }
            """;
        var schema = (MapSchema)AvroSchema.Parse(SchemaText);
        byte[] payload = Serialize(
            new Dictionary<string, object>
            {
                ["selected"] = s_twoItems,
                ["other"] = s_onePositiveItem,
                ["unreferenced"] = s_threePositiveItems
            },
            schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_UnionMemberAndNestedRulesPreserveParentFirstOrder()
    {
        const string SchemaText = """
            {
              "type": [
                "null",
                {
                  "type": "record",
                  "name": "UnionNestedRuleValue",
                  "fields": [{
                    "name": "code",
                    "type": "int",
                    "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                  }]
                }
              ],
              "confluent:rules": [{ "name": "selected", "expr": "this.code > 0" }]
            }
            """;
        var schema = (UnionSchema)AvroSchema.Parse(SchemaText);
        var valueSchema = (RecordSchema)schema[1];
        var invalidValue = new GenericRecord(valueSchema);
        invalidValue.Add("code", -1);
        byte[] payload = Serialize(invalidValue, schema);
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException all = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload, 18, failFast: false));
        ValidationRulesFailedException first = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(payload, 18, failFast: true));

        await Assert.That(all.Violations).Count().IsEqualTo(2);
        await Assert.That(all.Violations[0].Rule.Name).IsEqualTo("selected");
        await Assert.That(all.Violations[1].Rule.Name).IsEqualTo("positive");
        await Assert.That(first.Violations).HasSingleItem();
        await Assert.That(first.Violations[0].Rule.Name).IsEqualTo("selected");
    }

    [Test]
    public async Task Validate_UnionMemberFailFastRetainsOnlyFirstNestedViolation()
    {
        const string SchemaText = """
            {
              "type": [
                "null",
                {
                  "type": "record",
                  "name": "UnionFailFastNestedRuleValue",
                  "fields": [{
                    "name": "items",
                    "type": {
                      "type": "array",
                      "items": {
                        "type": "int",
                        "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                      }
                    }
                  }]
                }
              ],
              "confluent:rules": [{ "name": "selected", "expr": "has(this.items)" }]
            }
            """;
        var schema = (UnionSchema)AvroSchema.Parse(SchemaText);
        var valueSchema = (RecordSchema)schema[1];
        var singleValue = new GenericRecord(valueSchema);
        singleValue.Add("items", new[] { -1 });
        var manyValue = new GenericRecord(valueSchema);
        manyValue.Add("items", Enumerable.Repeat(-1, 128).ToArray());
        byte[] singlePayload = Serialize(singleValue, schema);
        byte[] manyPayload = Serialize(manyValue, schema);
        var validator = new AvroInlineRuleValidator(schema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(manyPayload, 18, failFast: true));
        AvroValueRulePlan plan = CreateRulePlan(schema);
        _ = MeasureFailFastTraversalAllocation(plan, singlePayload);
        _ = MeasureFailFastTraversalAllocation(plan, manyPayload);
        long singleAllocated = MeasureFailFastTraversalAllocation(plan, singlePayload);
        long manyAllocated = MeasureFailFastTraversalAllocation(plan, manyPayload);

        await Assert.That(exception.Violations).HasSingleItem();
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");
        await Assert.That(manyAllocated).IsLessThanOrEqualTo(singleAllocated + 1024);
    }

    [Test]
    public async Task Validate_LogicalSchemaRetainsInlineRules()
    {
        const string SchemaText = """
            {
              "type": "long",
              "logicalType": "timestamp-millis",
              "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));

        validator.Validate(new byte[] { 84 }, 18, failFast: false);
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(new byte[] { 1 }, 18, failFast: false));

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_RecordSizeUsesFieldCount()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "SizedRecord",
              "confluent:rules": [{ "name": "record-size", "expr": "size(this) == 2" }],
              "fields": [
                { "name": "id", "type": "int" },
                {
                  "name": "child",
                  "type": {
                    "type": "record",
                    "name": "SizedChild",
                    "fields": [{ "name": "name", "type": "string" }]
                  },
                  "confluent:rules": [{ "name": "child-size", "expr": "size(this) == 1" }]
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)schema.Fields[1].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("name", "value");
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("child", child);

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            18,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_NullableAggregateMemberSizesUseSelectedBranches()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NullableAggregateSizeRecord",
              "confluent:rules": [{
                "name": "sizes",
                "expr": "size(this.items) == 2 && size(this.labels) == 1 && size(this.child) == 1"
              }],
              "fields": [
                { "name": "items", "type": ["null", { "type": "array", "items": "int" }] },
                { "name": "labels", "type": ["null", { "type": "map", "values": "int" }] },
                {
                  "name": "child",
                  "type": ["null", {
                    "type": "record",
                    "name": "NullableAggregateSizeChild",
                    "fields": [{ "name": "code", "type": "int" }]
                  }]
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var childSchema = (RecordSchema)((UnionSchema)schema.Fields[2].Schema)[1];
        var child = new GenericRecord(childSchema);
        child.Add("code", 7);
        var record = new GenericRecord(schema);
        record.Add("items", s_twoItems);
        record.Add("labels", new Dictionary<string, object> { ["a"] = 1 });
        record.Add("child", child);

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            18,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_NullableAggregateFieldRuleAndParentSizeAllocateZeroBytes()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NullableAggregateFieldRuleRecord",
              "confluent:rules": [{
                "name": "member-size",
                "expr": "size(this) == 1 && size(this.items) == 128 && this.items == this.items"
              }],
              "fields": [{
                "name": "items",
                "type": ["null", { "type": "array", "items": "int" }],
                "confluent:rules": [{ "name": "field-present", "expr": "this == this" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("items", Enumerable.Range(1, 128).ToArray());
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);
        validator.Validate(payload, 38, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 38, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_UnionMapFieldMemberAndNestedRulesShareTraversal()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "UnionMapFieldMemberRecord",
              "fields": [{
                "name": "value",
                "type": ["null", {
                  "type": "map",
                  "values": {
                    "type": "record",
                    "name": "UnionMapFieldMemberValue",
                    "fields": [{
                      "name": "code",
                      "type": "int",
                      "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
                    }]
                  }
                }],
                "confluent:rules": [{ "name": "selected", "expr": "this.selected.code > 0" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var mapSchema = (MapSchema)((UnionSchema)schema.Fields[0].Schema)[1];
        var valueSchema = (RecordSchema)mapSchema.ValueSchema;
        var value = new GenericRecord(valueSchema);
        value.Add("code", 1);
        var map = new Dictionary<string, object> { ["selected"] = value };
        var record = new GenericRecord(schema);
        record.Add("value", map);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 30, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 30, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        value.Add("code", -1);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 30, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations.Count).IsEqualTo(2);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("selected");
        await Assert.That(exception.Violations[1].Rule.Name).IsEqualTo("positive");
    }

    [Test]
    public async Task Validate_SchemaRuledAggregateAndParentSizeAllocateZeroBytes()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "SchemaRuledAggregateSizeRecord",
              "confluent:rules": [{
                "name": "member-size",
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("items", Enumerable.Range(1, 128).ToArray());
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);
        validator.Validate(payload, 39, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 39, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_ConditionalSizeCountsOnlySelectedAggregate()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ConditionalAggregateSizeRecord",
              "confluent:rules": [{
                "name": "selected-size",
                "expr": "size(this.flag ? this.left : this.right) == 2"
              }],
              "fields": [
                { "name": "flag", "type": "boolean" },
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        int[] manyItems = Enumerable.Range(0, 128).ToArray();
        var selectLeft = new GenericRecord(schema);
        selectLeft.Add("flag", true);
        selectLeft.Add("left", s_twoItems);
        selectLeft.Add("right", manyItems);
        var selectRight = new GenericRecord(schema);
        selectRight.Add("flag", false);
        selectRight.Add("left", manyItems);
        selectRight.Add("right", s_twoItems);
        byte[] leftPayload = Serialize(selectLeft, schema);
        byte[] rightPayload = Serialize(selectRight, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(leftPayload, 18, failFast: false);
        validator.Validate(rightPayload, 18, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(leftPayload, 18, failFast: false);
            validator.Validate(rightPayload, 18, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_FloatingArithmeticPreservesFloatingOperands()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "FloatingRuleRecord",
              "fields": [{
                "name": "value",
                "type": "double",
                "confluent:rules": [{ "name": "arithmetic", "expr": "this + 1.0 > 0 && this - 1.0 < 0" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("value", 0.5d);

        var validator = new AvroInlineRuleValidator(schema);
        byte[] payload = Serialize(record, schema);
        validator.Validate(payload, 26, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 26, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MixedFloatingComparisonPreservesExactIntegerPrecision()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "FloatingPrecisionRuleRecord",
              "fields": [{
                "name": "value",
                "type": "double",
                "confluent:rules": [{
                  "name": "precision",
                  "expr": "this != 9007199254740993 && this < 9007199254740993 && 9007199254740993 > this"
                }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("value", 9007199254740992d);

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            26,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_MixedFloatingArithmeticPreservesExactIntegerPrecision()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "FloatingArithmeticPrecisionRuleRecord",
              "confluent:rules": [{
                "name": "precision",
                "expr": "this.exact - this.floating == 9007199254740992 && this.floating + this.exact == 9007199254740994"
              }],
              "fields": [
                { "name": "exact", "type": "long" },
                { "name": "floating", "type": "double" }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("exact", 9007199254740993L);
        record.Add("floating", 1d);

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            26,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_EqualAggregateMembersUseAvroValues()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "AggregateEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        int[] left = new[] { 1, 2 };
        int[] equalRight = new[] { 1, 2 };
        record.Add("left", left);
        record.Add("right", equalRight);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(Serialize(record, schema), 27, failFast: false);

        int[] unequalRight = new[] { 1, 3 };
        record.Add("right", unequalRight);
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 27, failFast: false));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_EqualRecordsMatchFieldsByName()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ReorderedRecordEquality",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                {
                  "name": "left",
                  "type": {
                    "type": "record",
                    "name": "LeftRecord",
                    "fields": [
                      { "name": "a", "type": "int" },
                      { "name": "b", "type": "string" }
                    ]
                  }
                },
                {
                  "name": "right",
                  "type": {
                    "type": "record",
                    "name": "RightRecord",
                    "fields": [
                      { "name": "b", "type": "string" },
                      { "name": "a", "type": "int" }
                    ]
                  }
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var leftSchema = (RecordSchema)schema.Fields[0].Schema;
        var rightSchema = (RecordSchema)schema.Fields[1].Schema;
        var left = new GenericRecord(leftSchema);
        left.Add("a", 1);
        left.Add("b", "value");
        var right = new GenericRecord(rightSchema);
        right.Add("b", "value");
        right.Add("a", 1);
        var record = new GenericRecord(schema);
        record.Add("left", left);
        record.Add("right", right);
        var validator = new AvroInlineRuleValidator(schema);
        byte[] payload = Serialize(record, schema);

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        right.Add("a", 2);
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 27, failFast: false));
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_IdenticallyEncodedAggregatesRequireCompatibleSchemas()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "AggregateSchemaEqualityRecord",
              "confluent:rules": [{ "name": "different", "expr": "this.strings != this.bytes" }],
              "fields": [
                { "name": "strings", "type": { "type": "array", "items": "string" } },
                { "name": "bytes", "type": { "type": "array", "items": "bytes" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("strings", s_oneString);
        record.Add("bytes", s_oneBytes);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EqualNumericArraysUseCelValueTypes()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NumericAggregateSchemaEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.ints == this.longs" }],
              "fields": [
                { "name": "ints", "type": { "type": "array", "items": "int" } },
                { "name": "longs", "type": { "type": "array", "items": "long" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("ints", s_twoItems);
        record.Add("longs", new long[] { 1, 2 });
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("longs", new long[] { 1, 3 });
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 27, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EqualUnionArraysIgnoreBranchOrdering()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "UnionOrderAggregateEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": ["int", "long"] } },
                { "name": "right", "type": { "type": "array", "items": ["long", "int"] } }
              ]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        ReadOnlyMemory<byte> payload = new byte[]
        {
            2, 0, 2, 0,
            2, 2, 2, 0
        };

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EqualUnionAndConcreteArraysUseSelectedBranch()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "UnionConcreteAggregateEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": ["null", "int"] } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        ReadOnlyMemory<byte> payload = new byte[]
        {
            2, 2, 2, 0,
            2, 2, 0
        };

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_OverlappingUnionComparerGroupsUsePairCompatibility()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "OverlappingUnionAggregateEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.bridge == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "bridge", "type": { "type": "array", "items": ["int", "string"] } },
                { "name": "right", "type": { "type": "array", "items": "string" } }
              ]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        ReadOnlyMemory<byte> payload = new byte[]
        {
            0,
            2, 2, 2, (byte)'x', 0,
            2, 2, (byte)'x', 0
        };

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_BytesLiteralDecodesHexEscapes()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "BytesLiteralRecord",
              "confluent:rules": [{ "name": "bytes", "expr": "this.payload == b'\\x00\\xFF'" }],
              "fields": [{ "name": "payload", "type": "bytes" }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("payload", new byte[] { 0, 255 });
        var validator = new AvroInlineRuleValidator(schema);
        byte[] payload = Serialize(record, schema);

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("payload", new byte[] { 0, 254 });
        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 27, failFast: false));
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EqualStringLikeArraysUseCelValueTypes()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "StringAggregateSchemaEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.enums == this.strings" }],
              "fields": [
                {
                  "name": "enums",
                  "type": {
                    "type": "array",
                    "items": { "type": "enum", "name": "StringAggregateEnum", "symbols": ["a", "b"] }
                  }
                },
                { "name": "strings", "type": { "type": "array", "items": "string" } }
              ]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        ReadOnlyMemory<byte> equalPayload = new byte[]
        {
            4, 0, 2, 0,
            4, 2, (byte)'a', 2, (byte)'b', 0
        };
        ReadOnlyMemory<byte> unequalPayload = new byte[]
        {
            4, 0, 2, 0,
            4, 2, (byte)'a', 2, (byte)'c', 0
        };

        validator.Validate(equalPayload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(equalPayload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(unequalPayload, 27, failFast: false));
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_EqualAggregateMembersIgnoreSchemaAnnotations()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "AnnotatedAggregateEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                {
                  "name": "left",
                  "type": {
                    "type": "array",
                    "items": "float",
                    "confluent:rules": [{ "name": "annotation", "expr": "true" }]
                  }
                },
                { "name": "right", "type": { "type": "array", "items": "float" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("left", s_oneFloat);
        record.Add("right", s_oneFloat);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(payload, 27, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 27, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("right", s_twoFloat);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 27, failFast: false));

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("equal");
    }

    [Test]
    public async Task Validate_EqualArraysIgnoreAvroBlockSegmentation()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ArrayBlockEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "int" } },
                { "name": "right", "type": { "type": "array", "items": "int" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        ReadOnlyMemory<byte> payload = new byte[]
        {
            4, 2, 4, 0,       // left: one two-item block [1, 2]
            2, 2, 2, 4, 0     // right: two one-item blocks [1], [2]
        };

        new AvroInlineRuleValidator(schema).Validate(payload, 30, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_EqualMapsIgnoreEntryOrder()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "MapOrderEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "map", "values": "int" } },
                { "name": "right", "type": { "type": "map", "values": "int" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        ReadOnlyMemory<byte> payload = new byte[]
        {
            4, 2, (byte)'a', 2, 2, (byte)'b', 4, 0,
            4, 2, (byte)'b', 4, 2, (byte)'a', 2, 0
        };

        new AvroInlineRuleValidator(schema).Validate(payload, 31, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_EqualMapsUsePooledIndexWithoutAllocating()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "PooledMapEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "map", "values": "int" } },
                { "name": "right", "type": { "type": "map", "values": "int" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var left = new Dictionary<string, object>();
        var right = new Dictionary<string, object>();
        for (int index = 0; index < 17; index++)
        {
            left.Add(index.ToString(CultureInfo.InvariantCulture), index);
        }

        for (int index = 16; index >= 0; index--)
        {
            right.Add(index.ToString(CultureInfo.InvariantCulture), index);
        }

        var record = new GenericRecord(schema);
        record.Add("left", left);
        record.Add("right", right);
        var validator = new AvroInlineRuleValidator(schema);
        byte[] payload = Serialize(record, schema);

        validator.Validate(payload, 31, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 31, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_MapEqualityRejectsOversizedEntryIndex()
    {
        var schema = AvroSchema.Parse("""{ "type": "map", "values": "null" }""");
        AvroAggregateEqualityComparer comparer = new AvroAggregateEqualityComparerFactory().Create(schema)!;
        ReadOnlyMemory<byte> payload = new byte[] { 0x82, 0x80, 0x80, 0x01 };

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            ((IValidationCelAggregateComparer)comparer).AreEqual(payload, comparer, default));

        await Assert.That(exception.Message).Contains("supported limit");
    }

    [Test]
    public async Task Validate_AggregateEqualityRejectsExcessiveRecursionDepth()
    {
        var schema = AvroSchema.Parse(
            """
            {
              "type": "record",
              "name": "RecursiveEqualityNode",
              "fields": [
                { "name": "value", "type": "double" },
                { "name": "children", "type": { "type": "map", "values": "RecursiveEqualityNode" } }
              ]
            }
            """);
        AvroAggregateEqualityComparer comparer = new AvroAggregateEqualityComparerFactory().Create(schema)!;
        var payload = new ArrayBufferWriter<byte>();
        for (int depth = 0; depth <= AvroAggregateEqualityComparer.MaximumComparisonDepth; depth++)
        {
            Span<byte> node = payload.GetSpan(sizeof(double));
            BinaryPrimitives.WriteDoubleLittleEndian(node, 1d);
            payload.Advance(sizeof(double));
            if (depth == AvroAggregateEqualityComparer.MaximumComparisonDepth)
            {
                payload.GetSpan(1)[0] = 0;
                payload.Advance(1);
                continue;
            }

            Span<byte> child = payload.GetSpan(3);
            child[0] = 2;
            child[1] = 2;
            child[2] = (byte)'x';
            payload.Advance(3);
        }

        payload.GetSpan(AvroAggregateEqualityComparer.MaximumComparisonDepth)
            [..AvroAggregateEqualityComparer.MaximumComparisonDepth]
            .Clear();
        payload.Advance(AvroAggregateEqualityComparer.MaximumComparisonDepth);

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            ((IValidationCelAggregateComparer)comparer).AreEqual(
                payload.WrittenMemory,
                comparer,
                payload.WrittenMemory));

        await Assert.That(exception.Message).Contains("recursion exceeds");
    }

    [Test]
    public async Task Validate_RecursivePayloadRejectsExcessiveValidationDepth()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursiveValidationNode",
              "fields": [
                {
                  "name": "value",
                  "type": "int",
                  "confluent:rules": [{ "name": "nonnegative", "expr": "this >= 0" }]
                },
                { "name": "next", "type": ["null", "RecursiveValidationNode"] }
              ]
            }
            """;
        var schema = AvroSchema.Parse(SchemaText);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(
            CreatePayload(AvroInlineRuleValidator.MaximumValidationDepth),
            31,
            failFast: false);
        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(
                CreatePayload(AvroInlineRuleValidator.MaximumValidationDepth + 1),
                31,
                failFast: false));

        await Assert.That(exception.Message).Contains(
            $"recursion exceeds {AvroInlineRuleValidator.MaximumValidationDepth} levels");

        static byte[] CreatePayload(int nodeCount)
        {
            byte[] payload = new byte[nodeCount * 2];
            for (int index = 0; index < nodeCount; index++)
            {
                payload[index * 2] = 0;
                payload[index * 2 + 1] = index == nodeCount - 1 ? (byte)0 : (byte)2;
            }

            return payload;
        }
    }

    [Test]
    public async Task Validate_RecursiveRecordPrefixRejectsExcessiveValidationDepth()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursivePrefixNode",
              "confluent:rules": [{ "name": "marker", "expr": "this.marker >= 0" }],
              "fields": [
                { "name": "next", "type": ["null", "RecursivePrefixNode"] },
                { "name": "marker", "type": "int" }
              ]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));

        validator.Validate(
            CreatePayload(AvroInlineRuleValidator.MaximumValidationDepth),
            32,
            failFast: false);
        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(
                CreatePayload(AvroInlineRuleValidator.MaximumValidationDepth + 1),
                32,
                failFast: false));

        await Assert.That(exception.Message).Contains(
            $"recursion exceeds {AvroInlineRuleValidator.MaximumValidationDepth} levels");

        static byte[] CreatePayload(int nodeCount)
        {
            byte[] payload = new byte[nodeCount * 2];
            payload.AsSpan(0, nodeCount - 1).Fill(2);
            return payload;
        }
    }

    [Test]
    public async Task Validate_RecursiveFieldRuleRejectsExcessiveValidationDepth()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursiveFieldWrapper",
              "fields": [{
                "name": "node",
                "type": {
                  "type": "record",
                  "name": "RecursiveFieldNode",
                  "fields": [
                    { "name": "next", "type": ["null", "RecursiveFieldNode"] }
                  ]
                },
                "confluent:rules": [{ "name": "self", "expr": "this == this" }]
              }]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));
        int maximumNodeCount = AvroInlineRuleValidator.MaximumValidationDepth - 1;

        validator.Validate(
            CreatePayload(maximumNodeCount),
            33,
            failFast: false);
        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(
                CreatePayload(maximumNodeCount + 1),
                33,
                failFast: false));

        await Assert.That(exception.Message).Contains(
            $"recursion exceeds {AvroInlineRuleValidator.MaximumValidationDepth} levels");

        static byte[] CreatePayload(int nodeCount)
        {
            byte[] payload = new byte[nodeCount];
            payload.AsSpan(0, nodeCount - 1).Fill(2);
            return payload;
        }
    }

    [Test]
    public async Task Validate_RecursiveAndFiniteAggregateSchemasCompareSelectedValues()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "RecursiveFiniteEqualityRecord",
              "confluent:rules": [{ "name": "equal", "expr": "this.left == this.right" }],
              "fields": [
                {
                  "name": "left",
                  "type": {
                    "type": "record",
                    "name": "RecursiveFiniteNode",
                    "fields": [
                      { "name": "value", "type": "int" },
                      { "name": "next", "type": ["null", "RecursiveFiniteNode"] }
                    ]
                  }
                },
                {
                  "name": "right",
                  "type": {
                    "type": "record",
                    "name": "FiniteNode",
                    "fields": [
                      { "name": "value", "type": "int" },
                      { "name": "next", "type": "null" }
                    ]
                  }
                }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var leftSchema = (RecordSchema)schema.Fields[0].Schema;
        var rightSchema = (RecordSchema)schema.Fields[1].Schema;
        var left = new GenericRecord(leftSchema);
        left.Add("value", 1);
        left.Add("next", null);
        var right = new GenericRecord(rightSchema);
        right.Add("value", 1);
        right.Add("next", null);
        var record = new GenericRecord(schema);
        record.Add("left", left);
        record.Add("right", right);
        var validator = new AvroInlineRuleValidator(schema);

        validator.Validate(Serialize(record, schema), 29, failFast: false);
        right.Add("value", 2);
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 29, failFast: false));

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("equal");
    }

    [Test]
    public async Task Validate_ConditionalAggregateEqualityUsesSelectedComparer()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ConditionalAggregateEqualityRecord",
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
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        ReadOnlyMemory<byte> payload = new byte[]
        {
            4, 2, 4, 0,
            2, 2, 2, 4, 0
        };

        new AvroInlineRuleValidator(schema).Validate(payload, 37, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_ConditionalAggregateEqualityPreservesNaNSemantics()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "ConditionalNaNAggregateEqualityRecord",
              "confluent:rules": [{
                "name": "not-equal",
                "expr": "(true ? this.left : this.right) != this.right"
              }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "double" } },
                { "name": "right", "type": { "type": "array", "items": "double" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("left", new[] { double.NaN });
        record.Add("right", new[] { double.NaN });

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            38,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_NaNIsUnequalAndUnordered()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NaNComparisonRecord",
              "fields": [{
                "name": "value",
                "type": "double",
                "confluent:rules": [{
                  "name": "nan",
                  "expr": "this != this && !(this < 0) && !(this <= 0) && !(this > 0) && !(this >= 0)"
                }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("value", double.NaN);

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            32,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_IdenticallyEncodedNaNAggregatesUseSemanticEquality()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NaNAggregateEqualityRecord",
              "confluent:rules": [{ "name": "not-equal", "expr": "this.left != this.right" }],
              "fields": [
                { "name": "left", "type": { "type": "array", "items": "double" } },
                { "name": "right", "type": { "type": "array", "items": "double" } }
              ]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("left", new[] { double.NaN });
        record.Add("right", new[] { double.NaN });

        new AvroInlineRuleValidator(schema).Validate(
            Serialize(record, schema),
            32,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_IdenticallyEncodedRootNaNAggregateUsesSemanticEquality()
    {
        const string SchemaText = """
            {
              "type": "array",
              "items": "double",
              "confluent:rules": [{ "name": "not-equal", "expr": "this != this" }]
            }
            """;
        var schema = (ArraySchema)AvroSchema.Parse(SchemaText);
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<object>(schema).Write(new[] { double.NaN }, encoder);
        encoder.Flush();

        new AvroInlineRuleValidator(schema).Validate(
            stream.ToArray(),
            36,
            failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_ArrayRuleWithoutSizeDoesNotRequireSizeStorage()
    {
        const string SchemaText = """
            {
              "type": "array",
              "items": "int",
              "confluent:rules": [{ "name": "always", "expr": "true" }]
            }
            """;
        var schema = (ArraySchema)AvroSchema.Parse(SchemaText);
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        int[] values = new[] { 1, 2 };
        new GenericDatumWriter<object>(schema).Write(values, encoder);
        encoder.Flush();

        new AvroInlineRuleValidator(schema).Validate(stream.ToArray(), 28, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_EnumRuleUsesSymbolName()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "EnumRuleRecord",
              "fields": [{
                "name": "status",
                "type": { "type": "enum", "name": "Status", "symbols": ["OPEN", "CLOSED"] },
                "confluent:rules": [{ "name": "open", "expr": "this == 'OPEN'" }]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var enumSchema = (EnumSchema)schema.Fields[0].Schema;
        var record = new GenericRecord(schema);
        var validator = new AvroInlineRuleValidator(schema);
        record.Add("status", new GenericEnum(enumSchema, "OPEN"));
        byte[] payload = Serialize(record, schema);

        validator.Validate(payload, 34, failFast: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 34, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        record.Add("status", new GenericEnum(enumSchema, "CLOSED"));
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, schema), 34, failFast: false));
        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(exception.Message).Contains("$.status: open");
    }

    [Test]
    public async Task Validate_InvalidEnumOrdinalIsRejected()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "InvalidEnumRuleRecord",
              "fields": [{
                "name": "status",
                "type": { "type": "enum", "name": "State", "symbols": ["ON", "OFF"] },
                "confluent:rules": [{ "name": "known", "expr": "true" }]
              }]
            }
            """;
        var validator = new AvroInlineRuleValidator(AvroSchema.Parse(SchemaText));

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            validator.Validate(new byte[] { 4 }, 35, failFast: false));

        await Assert.That(exception.Message).Contains("invalid enum index 2");
    }

    [Test]
    public async Task Validate_InvalidBooleanEncodingIsRejectedByReadAndSkipPaths()
    {
        const string ReadSchemaText = """
            {
              "type": "record",
              "name": "InvalidBooleanReadRecord",
              "fields": [{
                "name": "enabled",
                "type": "boolean",
                "confluent:rules": [{ "name": "enabled", "expr": "this == true" }]
              }]
            }
            """;
        const string SkipSchemaText = """
            {
              "type": "record",
              "name": "InvalidBooleanSkipRecord",
              "confluent:rules": [{ "name": "always", "expr": "true" }],
              "fields": [{ "name": "enabled", "type": "boolean" }]
            }
            """;
        var readValidator = new AvroInlineRuleValidator(AvroSchema.Parse(ReadSchemaText));
        var skipValidator = new AvroInlineRuleValidator(AvroSchema.Parse(SkipSchemaText));

        SchemaRegistryRuleException readException = Assert.Throws<SchemaRegistryRuleException>(() =>
            readValidator.Validate(new byte[] { 2 }, 35, failFast: false));
        SchemaRegistryRuleException skipException = Assert.Throws<SchemaRegistryRuleException>(() =>
            skipValidator.Validate(new byte[] { 2 }, 35, failFast: false));

        await Assert.That(readException.Message).Contains("invalid boolean value 2");
        await Assert.That(skipException.Message).Contains("invalid boolean value 2");
    }

    [Test]
    public async Task Validate_AggregateEqualityRejectsInvalidBooleanEncoding()
    {
        var schema = AvroSchema.Parse("""{ "type": "array", "items": "boolean" }""");
        AvroAggregateEqualityComparer comparer = new AvroAggregateEqualityComparerFactory().Create(schema)!;
        ReadOnlyMemory<byte> payload = new byte[] { 2, 2, 0 };

        SchemaRegistryRuleException exception = Assert.Throws<SchemaRegistryRuleException>(() =>
            ((IValidationCelAggregateComparer)comparer).AreEqual(payload, comparer, payload));

        await Assert.That(exception.Message).Contains("invalid boolean value 2");
    }

    [Test]
    public async Task Serializer_EnabledValidationRejectsInvalidGenericRecord()
    {
        var schema = (RecordSchema)AvroSchema.Parse(IntegrationSchema);
        var record = new GenericRecord(schema);
        record.Add("age", -1);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            new MockSchemaRegistryClient(),
            new AvroSerializerConfig
            {
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(record, ref destination, CreateContext()));

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serializer_UsesRulesFromResolvedRegistrySchema()
    {
        const string RuntimeSchemaText = """
            {
              "type": "record",
              "name": "IntegratedRuleRecord",
              "fields": [{ "name": "age", "type": "int" }]
            }
            """;
        using var registry = new MockSchemaRegistryClient();
        _ = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = IntegrationSchema
            });
        var runtimeSchema = (RecordSchema)AvroSchema.Parse(RuntimeSchemaText);
        var record = new GenericRecord(runtimeSchema);
        record.Add("age", -1);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                UseLatestVersion = true,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(record, ref destination, CreateContext()));

        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serializer_AutoRegisterUsesRulesFromExistingRegistrySchema()
    {
        const string RuntimeSchemaText = """
            {
              "type": "record",
              "name": "IntegratedRuleRecord",
              "fields": [{ "name": "age", "type": "int" }]
            }
            """;
        var registeredSchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = IntegrationSchema
        };
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        registry.GetOrRegisterSchemaAsync(
                "validation-topic-value",
                Arg.Any<Dekaf.SchemaRegistry.Schema>(),
                Arg.Any<CancellationToken>())
            .Returns(42);
        registry.GetSchemaAsync(
                42,
                "validation-topic-value",
                Arg.Any<CancellationToken>())
            .Returns(registeredSchema);
        var runtimeSchema = (RecordSchema)AvroSchema.Parse(RuntimeSchemaText);
        var record = new GenericRecord(runtimeSchema);
        record.Add("age", -1);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(record, ref destination, CreateContext()));

        await registry.Received(1).GetSchemaAsync(
            42,
            "validation-topic-value",
            Arg.Any<CancellationToken>());
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serializer_ResolvesReferencedRegistryRulesBeforeValidation()
    {
        const string RuntimeSchemaText = """
            {
              "type": "record",
              "name": "ReferenceRoot",
              "namespace": "Dekaf.Tests",
              "fields": [{
                "name": "child",
                "type": {
                  "type": "record",
                  "name": "ReferencedChild",
                  "fields": [{ "name": "code", "type": "int" }]
                }
              }]
            }
            """;
        const string RegisteredChildSchemaText = """
            {
              "type": "record",
              "name": "ReferencedChild",
              "namespace": "Dekaf.Tests",
              "fields": [{
                "name": "code",
                "type": "int",
                "confluent:rules": [{ "name": "positive", "expr": "this > 0" }]
              }]
            }
            """;
        const string RegisteredRootSchemaText = """
            {
              "type": "record",
              "name": "ReferenceRoot",
              "namespace": "Dekaf.Tests",
              "fields": [{ "name": "child", "type": "Dekaf.Tests.ReferencedChild" }]
            }
            """;
        using var registry = new MockSchemaRegistryClient();
        _ = await registry.RegisterSchemaAsync(
            "referenced-child",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = RegisteredChildSchemaText
            });
        _ = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = RegisteredRootSchemaText,
                References =
                [
                    new SchemaReference
                    {
                        Name = "Dekaf.Tests.ReferencedChild",
                        Subject = "referenced-child",
                        Version = 1
                    }
                ]
            });
        var runtimeSchema = (RecordSchema)AvroSchema.Parse(RuntimeSchemaText);
        var runtimeChildSchema = (RecordSchema)runtimeSchema.Fields[0].Schema;
        var child = new GenericRecord(runtimeChildSchema);
        child.Add("code", -1);
        var record = new GenericRecord(runtimeSchema);
        record.Add("child", child);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                UseLatestVersion = true,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        _ = await serializer.PrepareAsync("validation-topic", record);
        int schemaCallsAfterPreparation = registry.GetSchemaCallCount;

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(record, ref destination, CreateContext()));

        await Assert.That(exception.Message).Contains("$.child.code: positive");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
        await Assert.That(registry.GetSchemaCallCount).IsEqualTo(schemaCallsAfterPreparation);
    }

    [Test]
    public async Task Deserializer_EnabledValidationRejectsInvalidGenericRecord()
    {
        using var registry = new MockSchemaRegistryClient();
        var registrySchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = IntegrationSchema
        };
        int schemaId = await registry.RegisterSchemaAsync("validation-topic-value", registrySchema);
        var schema = (RecordSchema)AvroSchema.Parse(IntegrationSchema);
        var record = new GenericRecord(schema);
        record.Add("age", -1);
        byte[] payload = Serialize(record, schema);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            deserializer.Deserialize(CreateWireBytes(schemaId, payload), CreateContext()));

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("age");
    }

    [Test]
    public async Task InvalidExecutionModeAndCustomRuleExecutorAreRejected()
    {
        ArgumentOutOfRangeException invalidMode = Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new AvroSchemaRegistrySerializer<GenericRecord>(
                new MockSchemaRegistryClient(),
                new AvroSerializerConfig
                {
                    ValidationRulesExecution = (ValidationRulesExecution)int.MaxValue
                }));
        NotSupportedException customExecutor = Assert.Throws<NotSupportedException>(() =>
            _ = new AvroSchemaRegistryDeserializer<GenericRecord>(
                new MockSchemaRegistryClient(),
                new AvroDeserializerConfig
                {
                    RuleExecutor = new PassThroughRuleExecutor(),
                    ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
                }));

        await Assert.That(invalidMode.ParamName).IsEqualTo("execution");
        await Assert.That(customExecutor.Message).Contains("SchemaRegistryRuleExecutor");
    }

    [Test]
    public async Task PocoSerializerAndDeserializer_ApplyInlineRulesToGeneratedBytes()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = InlineRulePocoCodec.SchemaJson
            });
        var serializerConfig = new AvroSerializerConfig
        {
            AutoRegisterSchemas = false,
            ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
        };
        await using var serializer = new AvroPocoSchemaRegistrySerializer<
            InlineRulePoco,
            InlineRulePocoCodec>(registry, serializerConfig);
        var destination = new ArrayBufferWriter<byte>();

        Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(new InlineRulePoco(-1), ref destination, CreateContext()));

        // Avro zigzag varint 0x01 decodes to -1, which violates the age rule.
        byte[] payload = new byte[] { 1 };
        await using var deserializer = new AvroPocoSchemaRegistryDeserializer<
            InlineRulePoco,
            InlineRulePocoCodec>(
                registry,
                new AvroDeserializerConfig
                {
                    ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
                });
        Assert.Throws<ValidationRulesFailedException>(() =>
            deserializer.Deserialize(CreateWireBytes(schemaId, payload), CreateContext()));

        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task PocoPreparedDeserializer_AppliesInlineRules()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = InlineRulePocoCodec.SchemaJson
            });
        await using var deserializer = new AvroPocoSchemaRegistryDeserializer<
            InlineRulePoco,
            InlineRulePocoCodec>(
                registry,
                new AvroDeserializerConfig
                {
                    ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
                });
        await deserializer.WarmupAsync(schemaId);
        var preparer = (IAsyncDeserializerPreparer<InlineRulePoco>)deserializer;

        Assert.Throws<ValidationRulesFailedException>(() =>
            preparer.TryDeserialize(CreateWireBytes(schemaId, [1]), CreateContext(), out _));
    }

    [Test]
    public async Task InlineRules_RunAtConfiguredDomainAndEncodingBoundaries()
    {
        using var registry = new MockSchemaRegistryClient();
        var schema = (RecordSchema)AvroSchema.Parse(IntegrationSchema);
        var validRecord = new GenericRecord(schema);
        validRecord.Add("age", 1);
        var invalidRecord = new GenericRecord(schema);
        invalidRecord.Add("age", -1);
        byte[] validPayload = Serialize(validRecord, schema);
        byte[] invalidPayload = Serialize(invalidRecord, schema);
        var calls = new List<string>();
        int schemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = IntegrationSchema,
                RuleSet = new SchemaRuleSet
                {
                    DomainRules = [CreateRule("domain", "DOMAIN", SchemaRuleMode.WriteRead)],
                    EncodingRules = [CreateRule("encoding", "ENCODING", SchemaRuleMode.WriteRead)],
                    HasFixedRuleCollections = true
                }
            });
        var executor = new SchemaRegistryRuleExecutor([
            new ReplacingRuleHandler("DOMAIN", validPayload, validPayload, calls),
            new ReplacingRuleHandler("ENCODING", "encoded"u8.ToArray(), invalidPayload, calls)
        ]);
        await using var afterSerializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        afterSerializer.Serialize(invalidRecord, ref destination, CreateContext());

        await Assert.That(calls).IsEquivalentTo(["domain", "encoding"]);
        calls.Clear();
        await using var beforeSerializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var rejected = new ArrayBufferWriter<byte>();
        Assert.Throws<ValidationRulesFailedException>(() =>
            beforeSerializer.Serialize(invalidRecord, ref rejected, CreateContext()));
        await Assert.That(calls).IsEmpty();

        await using var afterDeserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });
        GenericRecord result = afterDeserializer.Deserialize(
            CreateWireBytes(schemaId, "encoded"u8),
            CreateContext());
        await Assert.That(result["age"]).IsEqualTo(1);
        await Assert.That(calls).IsEquivalentTo(["encoding", "domain"]);
        calls.Clear();
        await using var beforeDeserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        Assert.Throws<ValidationRulesFailedException>(() => beforeDeserializer.Deserialize(
            CreateWireBytes(schemaId, "encoded"u8),
            CreateContext()));
        await Assert.That(calls).IsEquivalentTo(["encoding"]);
    }

    [Test]
    public async Task Deserializer_InlineRulesHonorMigrationBoundary()
    {
        using var registry = new MockSchemaRegistryClient();
        var schema = (RecordSchema)AvroSchema.Parse(IntegrationSchema);
        var invalid = new GenericRecord(schema);
        invalid.Add("age", -1);
        var valid = new GenericRecord(schema);
        valid.Add("age", 1);
        int writerSchemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = IntegrationSchema
            });
        _ = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = IntegrationSchema,
                RuleSet = new SchemaRuleSet
                {
                    MigrationRules = [CreateRule("upgrade", "MIGRATION", SchemaRuleMode.Upgrade)]
                }
            });
        var calls = new List<string>();
        var executor = new SchemaRegistryRuleExecutor([
            new ReplacingRuleHandler("MIGRATION", Serialize(valid, schema), Serialize(valid, schema), calls)
        ]);
        byte[] wire = CreateWireBytes(writerSchemaId, Serialize(invalid, schema));
        await using var after = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
            });

        GenericRecord result = after.Deserialize(wire, CreateContext());

        await Assert.That(result["age"]).IsEqualTo(1);
        await Assert.That(calls).IsEquivalentTo(["upgrade"]);
        calls.Clear();
        await using var before = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        Assert.Throws<ValidationRulesFailedException>(() => before.Deserialize(wire, CreateContext()));
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task Deserializer_BeforeDomainMigrationResolvesTargetReferences()
    {
        const string ChildSchemaText = """
            {"type":"record","name":"ReferencedChild","namespace":"Dekaf.Tests","fields":[{"name":"code","type":"int","confluent:rules":[{"name":"code-positive","expr":"this > 0"}]}]}
            """;
        const string WriterSchemaText = """
            {"type":"record","name":"MigrationReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"age","type":"int"}]}
            """;
        const string TargetSchemaText = """
            {"type":"record","name":"MigrationReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"child","type":"Dekaf.Tests.ReferencedChild"}]}
            """;
        using var registry = new MockSchemaRegistryClient();
        _ = await registry.RegisterSchemaAsync(
            "referenced-child",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = ChildSchemaText
            });
        int writerSchemaId = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = WriterSchemaText
            });
        _ = await registry.RegisterSchemaAsync(
            "validation-topic-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = TargetSchemaText,
                References =
                [
                    new SchemaReference
                    {
                        Name = "Dekaf.Tests.ReferencedChild",
                        Subject = "referenced-child",
                        Version = 1
                    }
                ],
                RuleSet = new SchemaRuleSet
                {
                    MigrationRules = [CreateRule("upgrade", "MIGRATION", SchemaRuleMode.Upgrade)]
                }
            });
        var names = new SchemaNames();
        _ = AvroSchema.Parse(ChildSchemaText, names);
        var targetSchema = (RecordSchema)AvroSchema.Parse(TargetSchemaText, names);
        var childSchema = (RecordSchema)targetSchema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", 1);
        var target = new GenericRecord(targetSchema);
        target.Add("child", child);
        var writerSchema = (RecordSchema)AvroSchema.Parse(WriterSchemaText);
        var writer = new GenericRecord(writerSchema);
        writer.Add("age", 1);
        var calls = new List<string>();
        var executor = new SchemaRegistryRuleExecutor([
            new ReplacingRuleHandler(
                "MIGRATION",
                Serialize(target, targetSchema),
                Serialize(target, targetSchema),
                calls)
        ]);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = executor,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });

        byte[] wire = CreateWireBytes(writerSchemaId, Serialize(writer, writerSchema));
        SerializationContext context = CreateContext();
        var preparer = (IAsyncDeserializerPreparer<GenericRecord>)deserializer;
        await preparer.PrepareAsync(wire, context);
        await Assert.That(preparer.TryDeserialize(wire, context, out GenericRecord result)).IsTrue();

        await Assert.That(((GenericRecord)result["child"])["code"]).IsEqualTo(1);
        await Assert.That(calls).IsEquivalentTo(["upgrade"]);
    }

    [Test]
    public async Task Validate_WarmedValidPayloadAllocatesZeroBytes()
    {
        var schema = (RecordSchema)AvroSchema.Parse(IntegrationSchema);
        var record = new GenericRecord(schema);
        record.Add("age", 42);
        byte[] payload = Serialize(record, schema);
        var validator = new AvroInlineRuleValidator(schema);
        validator.Validate(payload, 23, failFast: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            validator.Validate(payload, 23, failFast: false);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validate_UnionBranchWithoutReferencedMemberTreatsItAsMissing()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "UnionMissingRecord",
              "confluent:rules": [{ "name": "missing", "expr": "!has(this.value.code)" }],
              "fields": [{
                "name": "value",
                "type": [
                  { "type": "record", "name": "WithCode", "fields": [{ "name": "code", "type": "int" }] },
                  { "type": "record", "name": "WithoutCode", "fields": [{ "name": "name", "type": "string" }] }
                ]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var branch = (RecordSchema)((UnionSchema)schema.Fields[0].Schema)[1];
        var value = new GenericRecord(branch);
        value.Add("name", "dekaf");
        var record = new GenericRecord(schema);
        record.Add("value", value);

        new AvroInlineRuleValidator(schema).Validate(Serialize(record, schema), 24, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_UnionBranchWithoutNestedReferencedMemberTreatsItAsMissing()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "NestedUnionMissingRecord",
              "confluent:rules": [{ "name": "missing", "expr": "!has(this.value.child.code)" }],
              "fields": [{
                "name": "value",
                "type": [
                  {
                    "type": "record",
                    "name": "WithNestedCode",
                    "fields": [{
                      "name": "child",
                      "type": {
                        "type": "record",
                        "name": "WithCodeChild",
                        "fields": [{ "name": "code", "type": "int" }]
                      }
                    }]
                  },
                  {
                    "type": "record",
                    "name": "WithoutNestedCode",
                    "fields": [{
                      "name": "child",
                      "type": {
                        "type": "record",
                        "name": "WithoutCodeChild",
                        "fields": [{ "name": "name", "type": "string" }]
                      }
                    }]
                  }
                ]
              }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var branch = (RecordSchema)((UnionSchema)schema.Fields[0].Schema)[1];
        var childSchema = (RecordSchema)branch.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("name", "dekaf");
        var value = new GenericRecord(branch);
        value.Add("child", child);
        var record = new GenericRecord(schema);
        record.Add("value", value);

        new AvroInlineRuleValidator(schema).Validate(Serialize(record, schema), 32, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_CanonicalAndAliasReferencesResolveSameField()
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "AliasedMemberRecord",
              "confluent:rules": [{ "name": "alias", "expr": "this.newName == this.oldName" }],
              "fields": [{ "name": "newName", "aliases": ["oldName"], "type": "string" }]
            }
            """;
        var schema = (RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(schema);
        record.Add("newName", "dekaf");

        new AvroInlineRuleValidator(schema).Validate(Serialize(record, schema), 33, failFast: false);

        await Task.CompletedTask;
    }

    [Test]
    public async Task Validate_ResolvedNamedReferenceUsesReferencedRules()
    {
        var names = new SchemaNames();
        _ = AvroSchema.Parse(
            """
            {"type":"record","name":"ReferencedChild","namespace":"Dekaf.Tests","fields":[{"name":"code","type":"int","confluent:rules":[{"name":"code","expr":"this > 0"}]}]}
            """,
            names);
        var schema = (RecordSchema)AvroSchema.Parse(
            """
            {"type":"record","name":"ReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"child","type":"Dekaf.Tests.ReferencedChild"}]}
            """,
            names);
        var childSchema = (RecordSchema)schema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", -1);
        var record = new GenericRecord(schema);
        record.Add("child", child);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            new AvroInlineRuleValidator(schema).Validate(Serialize(record, schema), 25, failFast: false));

        await Assert.That(exception.Message).Contains("$.child.code: code");
    }

    [Test]
    public async Task Provider_RegisteredSchemaPreservesResolvedReferenceRules()
    {
        const string ReferenceSchemaText = """
            {"type":"record","name":"ReferencedChild","namespace":"Dekaf.Tests","fields":[{"name":"code","type":"int","confluent:rules":[{"name":"code","expr":"this > 0"}]}]}
            """;
        const string RootSchemaText = """
            {"type":"record","name":"ReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"child","type":"Dekaf.Tests.ReferencedChild"}]}
            """;
        var names = new SchemaNames();
        _ = AvroSchema.Parse(ReferenceSchemaText, names);
        var resolvedSchema = (RecordSchema)AvroSchema.Parse(RootSchemaText, names);
        var registrySchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RootSchemaText,
            References =
            [
                new SchemaReference
                {
                    Name = "Dekaf.Tests.ReferencedChild",
                    Subject = "referenced-child",
                    Version = 1
                }
            ]
        };
        var childSchema = (RecordSchema)resolvedSchema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", -1);
        var record = new GenericRecord(resolvedSchema);
        record.Add("child", child);
        AvroInlineRuleValidator validator = new AvroInlineRuleValidatorProvider().Register(registrySchema, resolvedSchema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            validator.Validate(Serialize(record, resolvedSchema), 29, failFast: false));

        await Assert.That(exception.Message).Contains("$.child.code: code");
    }

    [Test]
    public async Task Provider_RegisteredSchemaIgnoresUnusedReference()
    {
        const string RootSchemaText = """
            {"type":"record","name":"ReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"code","type":"int","confluent:rules":[{"name":"code","expr":"this > 0"}]}]}
            """;
        var resolvedSchema = (RecordSchema)AvroSchema.Parse(RootSchemaText);
        var registrySchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RootSchemaText,
            References =
            [
                new SchemaReference
                {
                    Name = "Dekaf.Tests.UnusedChild",
                    Subject = "unused-child",
                    Version = 1
                }
            ]
        };
        var record = new GenericRecord(resolvedSchema);
        record.Add("code", 1);
        AvroInlineRuleValidator validator = new AvroInlineRuleValidatorProvider().Register(registrySchema, resolvedSchema);

        validator.Validate(Serialize(record, resolvedSchema), 30, failFast: false);

        await Assert.That(validator).IsNotNull();
    }

    [Test]
    public async Task Provider_ExecutorUsesRegisteredResolvedReferenceSchema()
    {
        const string ReferenceSchemaText = """
            {"type":"record","name":"ReferencedChild","namespace":"Dekaf.Tests","fields":[{"name":"code","type":"int","confluent:rules":[{"name":"code","expr":"this > 0"}]}]}
            """;
        const string RootSchemaText = """
            {"type":"record","name":"ReferenceRoot","namespace":"Dekaf.Tests","fields":[{"name":"child","type":"Dekaf.Tests.ReferencedChild"}]}
            """;
        var names = new SchemaNames();
        _ = AvroSchema.Parse(ReferenceSchemaText, names);
        var resolvedSchema = (RecordSchema)AvroSchema.Parse(RootSchemaText, names);
        var registrySchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RootSchemaText,
            References =
            [
                new SchemaReference
                {
                    Name = "Dekaf.Tests.ReferencedChild",
                    Subject = "referenced-child",
                    Version = 1
                }
            ]
        };
        var childSchema = (RecordSchema)resolvedSchema.Fields[0].Schema;
        var child = new GenericRecord(childSchema);
        child.Add("code", -1);
        var record = new GenericRecord(resolvedSchema);
        record.Add("child", child);
        var provider = new AvroInlineRuleValidatorProvider();
        _ = provider.Register(registrySchema, resolvedSchema);

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            ((IInlineValidationRuleExecutor)provider).Validate(
                Serialize(record, resolvedSchema),
                33,
                subject: null,
                registrySchema,
                failFast: false));

        await Assert.That(exception.Message).Contains("$.child.code: code");
    }

    [Test]
    public async Task SpecificRecordSerializer_UsesSameBinaryValidationPlan()
    {
        await using var serializer = new AvroSchemaRegistrySerializer<InlineSpecificRecord>(
            new MockSchemaRegistryClient(),
            new AvroSerializerConfig
            {
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var destination = new ArrayBufferWriter<byte>();

        Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(new InlineSpecificRecord { Age = -1 }, ref destination, CreateContext()));

        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Provider_WarmedRegisteredSchemaLookupAllocatesZeroBytes()
    {
        var avroSchema = AvroSchema.Parse(IntegrationSchema);
        var registrySchema = new Dekaf.SchemaRegistry.Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = IntegrationSchema
        };
        var provider = new AvroInlineRuleValidatorProvider();
        _ = provider.Register(registrySchema, avroSchema);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            _ = provider.Register(registrySchema, avroSchema);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    private static byte[] Serialize(GenericRecord record, RecordSchema schema)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<GenericRecord>(schema).Write(record, encoder);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] Serialize(object value, AvroSchema schema)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<object>(schema).Write(value, encoder);
        encoder.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// Measures a fail-fast traversal up to the point where <see cref="AvroInlineRuleValidator.Validate"/>
    /// throws. First-chance exception handlers run on the throwing thread, so a throw inside the window
    /// charges their allocations to the validator. Mutato's handler records each exception in a
    /// process-wide table, and growing that table costs hundreds of kilobytes.
    /// </summary>
    private static long MeasureFailFastTraversalAllocation(
        AvroValueRulePlan plan,
        ReadOnlyMemory<byte> payload)
    {
        List<ValidationRuleError>? violations = null;
        var path = new AvroValidationPath(new char[256]);
        var reader = new AvroValidationReader(payload);

        long before = GC.GetAllocatedBytesForCurrentThread();
        plan.Validate(ref reader, now: 0, failFast: true, ref violations, ref path);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        path.Dispose();

        return violations is { Count: 1 }
            ? allocated
            : throw new InvalidOperationException("Expected exactly one fail-fast violation.");
    }

    private static AvroValueRulePlan CreateRulePlan(AvroSchema schema)
    {
        var plans = new Dictionary<AvroSchema, AvroValueRulePlan>(AvroSchemaReferenceComparer.Instance);
        var plan = AvroValueRulePlan.Create(schema, plans);
        AvroValueRulePlan.Complete(plans);
        return plan;
    }

    private static byte[] CreateWireBytes(int schemaId, ReadOnlySpan<byte> payload)
    {
        byte[] result = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1, 4), schemaId);
        payload.CopyTo(result.AsSpan(5));
        return result;
    }

    private static SerializationContext CreateContext()
    {
        return new()
        {
            Topic = "validation-topic",
            Component = SerializationComponent.Value
        };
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

    private sealed class ReplacingRuleHandler(
        string type,
        ReadOnlyMemory<byte> serializedReplacement,
        ReadOnlyMemory<byte> deserializedReplacement,
        List<string> calls) : ISchemaRegistryRuleHandler
    {
        public string Type => type;

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Add(context.Rule.Name);
            return serializedReplacement;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Add(context.Rule.Name);
            return deserializedReplacement;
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
}

internal sealed record InlineRulePoco(int Age);

internal readonly struct InlineRulePocoCodec : IAvroPocoCodec<InlineRulePoco>
{
    private static readonly AvroPocoField[] s_fields =
    [
        new(
            "age",
            ReadOnlyMemory<string>.Empty,
            defaultJson: null,
            new AvroPocoType(AvroPocoTypeKind.Int))
    ];

    public static string SchemaJson =>
        """
        {"type":"record","name":"InlineRulePoco","namespace":"Dekaf.Tests","fields":[{"name":"age","type":"int","confluent:rules":[{"name":"age","expr":"this >= 0"}]}]}
        """;

    public static ReadOnlySpan<byte> SchemaUtf8 =>
        """{"type":"record","name":"InlineRulePoco","namespace":"Dekaf.Tests","fields":[{"name":"age","type":"int","confluent:rules":[{"name":"age","expr":"this >= 0"}]}]}"""u8;

    public static long ParsingFingerprint64 => 0;
    public static string FullName => "Dekaf.Tests.InlineRulePoco";
    public static ReadOnlyMemory<AvroPocoField> Fields => s_fields;

    public static void Write(ref AvroValueWriter writer, InlineRulePoco value)
    {
        writer.WriteInt32(value.Age);
    }

    public static InlineRulePoco Read(ref AvroValueReader reader, AvroPocoReaderPlan plan)
    {
        return new(reader.ReadInt32());
    }
}

internal sealed class InlineSpecificRecord : ISpecificRecord
{
    public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(
        """
        {"type":"record","name":"InlineSpecificRecord","namespace":"Dekaf.Tests","fields":[{"name":"age","type":"int","confluent:rules":[{"name":"age","expr":"this >= 0"}]}]}
        """);

    public int Age
    {
        get; set;
    }
    public AvroSchema Schema => _SCHEMA;

    public object Get(int fieldPos)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(fieldPos, 0);
        return Age;
    }

    public void Put(int fieldPos, object fieldValue)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(fieldPos, 0);
        Age = (int)fieldValue;
    }
}
