using System.Buffers;
using System.Buffers.Binary;
using Avro;
using Avro.Generic;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>
/// Generated POCOs read time and timestamp values written in any unit of the same logical family,
/// and <see cref="AvroFieldAttribute.LogicalType"/> selects the unit the generated schema writes.
/// </summary>
public sealed class AvroPocoTemporalUnitTests
{
    // An instant after the Unix epoch with precision below one microsecond.
    private const long InstantTicks = 17_554_340_967_891_234L;

    // DateTime.MaxValue and DateTime.MinValue as ticks since the Unix epoch.
    private const long MaxDateTimeTicks = 3_155_378_975_999_999_999L - 621_355_968_000_000_000L;
    private const long MinDateTimeTicks = -621_355_968_000_000_000L;

    private const string DateType = "{\"type\":\"int\",\"logicalType\":\"date\"}";

    private static readonly DateTime s_instant = DateTime.UnixEpoch.AddTicks(InstantTicks);

    [Test]
    [Arguments("timestamp-millis", InstantTicks / 10_000, InstantTicks / 10_000 * 10_000)]
    [Arguments("timestamp-micros", InstantTicks / 10, InstantTicks / 10 * 10)]
    [Arguments("timestamp-nanos", InstantTicks * 100 + 99, InstantTicks)]
    [Arguments("timestamp-millis", -1L, -10_000L)]
    [Arguments("timestamp-nanos", -1L, -1L)]
    public async Task DefaultDateTime_ReadsEveryTimestampUnit(string writerLogicalType, long writerValue, long expectedTicks)
    {
        PocoTemporalUnitMicros actual = await DeserializeAsync<PocoTemporalUnitMicros, PocoTemporalUnitMicros.AvroCodec>(
            nameof(PocoTemporalUnitMicros), LongLogical(writerLogicalType), writerValue);

        await Assert.That(actual.Value).IsEqualTo(DateTime.UnixEpoch.AddTicks(expectedTicks));
        await Assert.That(actual.Value.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    [Arguments("timestamp-millis", InstantTicks / 10_000, InstantTicks / 10_000 * 10_000)]
    [Arguments("timestamp-micros", InstantTicks / 10, InstantTicks / 10 * 10)]
    [Arguments("timestamp-nanos", InstantTicks * 100, InstantTicks)]
    public async Task MillisDateTime_ReadsEveryTimestampUnit(string writerLogicalType, long writerValue, long expectedTicks)
    {
        PocoTemporalUnitMillis actual = await DeserializeAsync<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec>(
            nameof(PocoTemporalUnitMillis), LongLogical(writerLogicalType), writerValue);

        await Assert.That(actual.Value).IsEqualTo(DateTime.UnixEpoch.AddTicks(expectedTicks));
    }

    [Test]
    [Arguments("timestamp-millis", InstantTicks / 10_000, InstantTicks / 10_000 * 10_000)]
    [Arguments("timestamp-micros", InstantTicks / 10, InstantTicks / 10 * 10)]
    public async Task MillisDateTimeOffset_ReadsEveryTimestampUnit(string writerLogicalType, long writerValue, long expectedTicks)
    {
        PocoTemporalUnitOffsetMillis actual = await DeserializeAsync<PocoTemporalUnitOffsetMillis, PocoTemporalUnitOffsetMillis.AvroCodec>(
            nameof(PocoTemporalUnitOffsetMillis), LongLogical(writerLogicalType), writerValue);

        await Assert.That(actual.Value).IsEqualTo(DateTimeOffset.UnixEpoch.AddTicks(expectedTicks));
    }

    [Test]
    [Arguments("local-timestamp-millis", InstantTicks / 10_000, InstantTicks / 10_000 * 10_000)]
    [Arguments("local-timestamp-micros", InstantTicks / 10, InstantTicks / 10 * 10)]
    [Arguments("local-timestamp-nanos", InstantTicks * 100, InstantTicks)]
    public async Task LocalTimestamp_ReadsEveryUnitAsUnspecifiedDateTime(string writerLogicalType, long writerValue, long expectedTicks)
    {
        PocoTemporalUnitLocalMicros micros = await DeserializeAsync<PocoTemporalUnitLocalMicros, PocoTemporalUnitLocalMicros.AvroCodec>(
            nameof(PocoTemporalUnitLocalMicros), LongLogical(writerLogicalType), writerValue);
        PocoTemporalUnitLocalMillis millis = await DeserializeAsync<PocoTemporalUnitLocalMillis, PocoTemporalUnitLocalMillis.AvroCodec>(
            nameof(PocoTemporalUnitLocalMillis), LongLogical(writerLogicalType), writerValue);

        await Assert.That(micros.Value.Ticks).IsEqualTo(DateTime.UnixEpoch.Ticks + expectedTicks);
        await Assert.That(micros.Value.Kind).IsEqualTo(DateTimeKind.Unspecified);
        await Assert.That(millis.Value.Ticks).IsEqualTo(DateTime.UnixEpoch.Ticks + expectedTicks);
        await Assert.That(millis.Value.Kind).IsEqualTo(DateTimeKind.Unspecified);
    }

    [Test]
    public async Task PrimitiveLong_IsReadInTheReaderUnit()
    {
        PocoTemporalUnitMillis actual = await DeserializeAsync<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec>(
            nameof(PocoTemporalUnitMillis), "\"long\"", 1234);

        await Assert.That(actual.Value).IsEqualTo(DateTime.UnixEpoch.AddMilliseconds(1234));
    }

    [Test]
    [Arguments("local-timestamp-millis", nameof(PocoTemporalUnitMicros))]
    [Arguments("local-timestamp-micros", nameof(PocoTemporalUnitMillis))]
    [Arguments("timestamp-millis", nameof(PocoTemporalUnitLocalMicros))]
    [Arguments("time-micros", nameof(PocoTemporalUnitMicros))]
    public async Task TemporalValuesDoNotConvertAcrossFamilies(string writerLogicalType, string recordName)
    {
        Func<Task> read = recordName switch
        {
            nameof(PocoTemporalUnitMicros) => () => DeserializeAsync<PocoTemporalUnitMicros, PocoTemporalUnitMicros.AvroCodec>(
                recordName, LongLogical(writerLogicalType), 1),
            nameof(PocoTemporalUnitMillis) => () => DeserializeAsync<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec>(
                recordName, LongLogical(writerLogicalType), 1),
            _ => () => DeserializeAsync<PocoTemporalUnitLocalMicros, PocoTemporalUnitLocalMicros.AvroCodec>(
                recordName, LongLogical(writerLogicalType), 1)
        };

        await Assert.That(read)
            .Throws<InvalidOperationException>()
            .WithMessageContaining($"logical type '{writerLogicalType}' is incompatible");
    }

    [Test]
    [Arguments("{\"type\":\"int\",\"logicalType\":\"time-millis\"}", 45_296_789L, 452_967_890_000L)]
    [Arguments("{\"type\":\"long\",\"logicalType\":\"time-micros\"}", 45_296_789_123L, 452_967_891_230L)]
    [Arguments("\"int\"", 45_296_789L, 452_967_890_000L)]
    public async Task TimeMembers_ReadMillisAndMicros(string writerType, long writerValue, long expectedTicks)
    {
        bool writerIsMicros = writerType.Contains("time-micros", StringComparison.Ordinal);
        PocoTemporalUnitTimeMillis millis = await DeserializeAsync<PocoTemporalUnitTimeMillis, PocoTemporalUnitTimeMillis.AvroCodec>(
            nameof(PocoTemporalUnitTimeMillis), writerType, writerValue);

        await Assert.That(millis.Value).IsEqualTo(new TimeOnly(expectedTicks));
        if (writerIsMicros)
        {
            return;
        }

        PocoTemporalUnitTimeMicros micros = await DeserializeAsync<PocoTemporalUnitTimeMicros, PocoTemporalUnitTimeMicros.AvroCodec>(
            nameof(PocoTemporalUnitTimeMicros), "{\"type\":\"int\",\"logicalType\":\"time-millis\"}", writerValue);

        await Assert.That(micros.Value).IsEqualTo(TimeSpan.FromTicks(expectedTicks));
    }

    [Test]
    [Arguments(-1L)]
    [Arguments(86_400_000L)]
    public async Task TimeMillis_RejectsOutOfRangePayload(long milliseconds)
    {
        await Assert.That(() => DeserializeAsync<PocoTemporalUnitTimeMicros, PocoTemporalUnitTimeMicros.AvroCodec>(
                nameof(PocoTemporalUnitTimeMicros), "{\"type\":\"int\",\"logicalType\":\"time-millis\"}", milliseconds))
            .Throws<InvalidDataException>()
            .WithMessageContaining("time-millis");
    }

    [Test]
    [Arguments("timestamp-millis", long.MaxValue)]
    [Arguments("timestamp-millis", long.MinValue)]
    [Arguments("timestamp-millis", MaxDateTimeTicks / 10_000 + 1)]
    [Arguments("timestamp-millis", MinDateTimeTicks / 10_000 - 1)]
    [Arguments("timestamp-micros", long.MaxValue)]
    [Arguments("timestamp-micros", long.MinValue)]
    [Arguments("timestamp-micros", MaxDateTimeTicks / 10 + 1)]
    [Arguments("timestamp-micros", MinDateTimeTicks / 10 - 1)]
    public async Task Timestamp_RejectsValueOutsideDateTimeRange(string writerLogicalType, long writerValue)
    {
        string fieldType = LongLogical(writerLogicalType);
        string localFieldType = LongLogical("local-" + writerLogicalType);

        await AssertTimestampOutOfRange(() => DeserializeAsync<PocoTemporalUnitMicros, PocoTemporalUnitMicros.AvroCodec>(
            nameof(PocoTemporalUnitMicros), fieldType, writerValue));
        await AssertTimestampOutOfRange(() => DeserializeAsync<PocoTemporalUnitOffsetMillis, PocoTemporalUnitOffsetMillis.AvroCodec>(
            nameof(PocoTemporalUnitOffsetMillis), fieldType, writerValue));
        await AssertTimestampOutOfRange(() => DeserializeAsync<PocoTemporalUnitLocalMicros, PocoTemporalUnitLocalMicros.AvroCodec>(
            nameof(PocoTemporalUnitLocalMicros), localFieldType, writerValue));
    }

    [Test]
    [Arguments("timestamp-millis", MaxDateTimeTicks / 10_000, MaxDateTimeTicks / 10_000 * 10_000)]
    [Arguments("timestamp-millis", MinDateTimeTicks / 10_000, MinDateTimeTicks)]
    [Arguments("timestamp-micros", MaxDateTimeTicks / 10, MaxDateTimeTicks / 10 * 10)]
    [Arguments("timestamp-micros", MinDateTimeTicks / 10, MinDateTimeTicks)]
    [Arguments("timestamp-nanos", long.MaxValue, long.MaxValue / 100)]
    [Arguments("timestamp-nanos", long.MinValue, long.MinValue / 100 - 1)]
    public async Task Timestamp_ReadsValuesAtTheDateTimeRangeLimits(string writerLogicalType, long writerValue, long expectedTicks)
    {
        PocoTemporalUnitMicros actual = await DeserializeAsync<PocoTemporalUnitMicros, PocoTemporalUnitMicros.AvroCodec>(
            nameof(PocoTemporalUnitMicros), LongLogical(writerLogicalType), writerValue);

        await Assert.That(actual.Value.Ticks).IsEqualTo(DateTime.UnixEpoch.Ticks + expectedTicks);
    }

    [Test]
    [Arguments(int.MaxValue)]
    [Arguments(int.MinValue)]
    [Arguments(2_932_897)]
    [Arguments(-719_163)]
    public async Task Date_RejectsValueOutsideDateOnlyRange(long days)
    {
        await Assert.That(() => DeserializeAsync<PocoTemporalUnitDate, PocoTemporalUnitDate.AvroCodec>(
                nameof(PocoTemporalUnitDate), DateType, days))
            .ThrowsExactly<InvalidDataException>()
            .WithMessageContaining("date value is outside the range of DateOnly");
    }

    [Test]
    [Arguments(0L, 1970, 1, 1)]
    [Arguments(2_932_896L, 9999, 12, 31)]
    [Arguments(-719_162L, 1, 1, 1)]
    public async Task Date_ReadsDaysSinceTheUnixEpoch(long days, int year, int month, int day)
    {
        PocoTemporalUnitDate actual = await DeserializeAsync<PocoTemporalUnitDate, PocoTemporalUnitDate.AvroCodec>(
            nameof(PocoTemporalUnitDate), DateType, days);

        await Assert.That(actual.Value).IsEqualTo(new DateOnly(year, month, day));
    }

    [Test]
    public async Task LogicalTypeAttribute_SelectsTheGeneratedSchemaUnit()
    {
        await Assert.That(PocoTemporalUnitMillis.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"timestamp-millis\"}");
        await Assert.That(PocoTemporalUnitOffsetMillis.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"timestamp-millis\"}");
        await Assert.That(PocoTemporalUnitLocalMillis.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"local-timestamp-millis\"}");
        await Assert.That(PocoTemporalUnitLocalMicros.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"local-timestamp-micros\"}");
        await Assert.That(PocoTemporalUnitTimeMillis.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"int\",\"logicalType\":\"time-millis\"}");
        await Assert.That(PocoTemporalUnitTimeMicros.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"time-micros\"}");
        await Assert.That(PocoTemporalUnitMicros.AvroCodec.SchemaJson)
            .Contains("{\"type\":\"long\",\"logicalType\":\"timestamp-micros\"}");
    }

    [Test]
    [Arguments(InstantTicks, InstantTicks / 10_000)]
    [Arguments(-1L, -1L)]
    [Arguments(-10_000L, -1L)]
    [Arguments(-10_001L, -2L)]
    public async Task MillisMembers_WriteFlooredMilliseconds(long ticks, long expectedMilliseconds)
    {
        var utc = new PocoTemporalUnitMillis { Value = DateTime.UnixEpoch.AddTicks(ticks) };
        var offset = new PocoTemporalUnitOffsetMillis { Value = DateTimeOffset.UnixEpoch.AddTicks(ticks) };
        var local = new PocoTemporalUnitLocalMillis
        {
            Value = DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(ticks), DateTimeKind.Unspecified)
        };

        await Assert.That(ReadSingleLong<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec>(utc)).IsEqualTo(expectedMilliseconds);
        await Assert.That(ReadSingleLong<PocoTemporalUnitOffsetMillis, PocoTemporalUnitOffsetMillis.AvroCodec>(offset)).IsEqualTo(expectedMilliseconds);
        await Assert.That(ReadSingleLong<PocoTemporalUnitLocalMillis, PocoTemporalUnitLocalMillis.AvroCodec>(local)).IsEqualTo(expectedMilliseconds);
    }

    [Test]
    public async Task TimeMillisMember_WritesIntMilliseconds()
    {
        var value = new PocoTemporalUnitTimeMillis { Value = new TimeOnly(452_967_891_234L) };
        byte[] buffer = new byte[16];
        var writer = new AvroValueWriter(buffer);
        PocoTemporalUnitTimeMillis.AvroCodec.Write(ref writer, value);
        var reader = new AvroValueReader(buffer.AsSpan(0, writer.WrittenCount));

        await Assert.That(reader.ReadInt32()).IsEqualTo(45_296_789);
    }

    [Test]
    public async Task UtcMillisMember_RejectsNonUtcDateTime()
    {
        var value = new PocoTemporalUnitMillis { Value = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Unspecified) };

        await Assert.That(() => ReadSingleLong<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec>(value))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("timestamp-millis requires a UTC DateTime");
    }

    [Test]
    [Arguments(DateTimeKind.Unspecified)]
    [Arguments(DateTimeKind.Local)]
    [Arguments(DateTimeKind.Utc)]
    public async Task LocalTimestampMember_WritesWallClockTicksForAnyKind(DateTimeKind kind)
    {
        var value = new PocoTemporalUnitLocalMicros { Value = new DateTime(2026, 8, 17, 12, 34, 56, kind) };

        long micros = ReadSingleLong<PocoTemporalUnitLocalMicros, PocoTemporalUnitLocalMicros.AvroCodec>(value);

        await Assert.That(micros).IsEqualTo((new DateTime(2026, 8, 17, 12, 34, 56).Ticks - DateTime.UnixEpoch.Ticks) / 10);
    }

    [Test]
    public async Task GenericSerializerMillisSchema_RoundTripsIntoPocos()
    {
        const string WriterSchemaJson =
            """
            {"type":"record","name":"PocoTemporalUnitMicros","namespace":"Dekaf.Tests","fields":[{"name":"Value","type":{"type":"long","logicalType":"timestamp-millis"}}]}
            """;
        using var registry = new MockSchemaRegistryClient();
        await using var writer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);
        await using AvroPocoSchemaRegistryDeserializer<PocoTemporalUnitMicros, PocoTemporalUnitMicros.AvroCodec> reader =
            PocoTemporalUnitMicros.CreateAvroDeserializer(registry);
        var record = new GenericRecord((RecordSchema)Schema.Parse(WriterSchemaJson));
        record.Add("Value", s_instant);
        var context = new SerializationContext
        {
            Topic = "poco-temporal-generic-millis",
            Component = SerializationComponent.Value
        };
        var destination = new ArrayBufferWriter<byte>();

        writer.Serialize(record, ref destination, context);
        PocoTemporalUnitMicros actual = reader.Deserialize(destination.WrittenMemory, context);

        await Assert.That(actual.Value).IsEqualTo(DateTime.UnixEpoch.AddMilliseconds(InstantTicks / 10_000));
    }

    [Test]
    public async Task MillisPoco_RoundTripsThroughGenericDeserializer()
    {
        using var registry = new MockSchemaRegistryClient();
        await using AvroPocoSchemaRegistrySerializer<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec> writer =
            PocoTemporalUnitMillis.CreateAvroSerializer(registry);
        await using AvroPocoSchemaRegistryDeserializer<PocoTemporalUnitMillis, PocoTemporalUnitMillis.AvroCodec> pocoReader =
            PocoTemporalUnitMillis.CreateAvroDeserializer(registry);
        await using var genericReader = new AvroSchemaRegistryDeserializer<GenericRecord>(registry);
        var context = new SerializationContext
        {
            Topic = "poco-temporal-millis-generic",
            Component = SerializationComponent.Value
        };
        var destination = new ArrayBufferWriter<byte>();

        writer.Serialize(new PocoTemporalUnitMillis { Value = s_instant }, ref destination, context);
        GenericRecord generic = genericReader.Deserialize(destination.WrittenMemory, context);
        PocoTemporalUnitMillis poco = pocoReader.Deserialize(destination.WrittenMemory, context);

        DateTime expected = DateTime.UnixEpoch.AddMilliseconds(InstantTicks / 10_000);
        await Assert.That((DateTime)generic["Value"]).IsEqualTo(expected);
        await Assert.That(poco.Value).IsEqualTo(expected);
    }

    private static async Task AssertTimestampOutOfRange(Func<Task> read)
    {
        await Assert.That(read)
            .ThrowsExactly<InvalidDataException>()
            .WithMessageContaining("timestamp value is outside the range of DateTime");
    }

    private static string LongLogical(string logicalType)
    {
        return logicalType.StartsWith("time-millis", StringComparison.Ordinal)
            ? $"{{\"type\":\"int\",\"logicalType\":\"{logicalType}\"}}"
            : $"{{\"type\":\"long\",\"logicalType\":\"{logicalType}\"}}";
    }

    private static async Task<T> DeserializeAsync<T, TCodec>(string recordName, string fieldTypeJson, long rawValue)
        where TCodec : struct, IAvroPocoCodec<T>
    {
        string schemaJson =
            $"{{\"type\":\"record\",\"name\":\"{recordName}\",\"namespace\":\"Dekaf.Tests\",\"fields\":[{{\"name\":\"Value\",\"type\":{fieldTypeJson}}}]}}";
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "poco-temporal-unit-value",
            new Dekaf.SchemaRegistry.Schema
            {
                SchemaType = Dekaf.SchemaRegistry.SchemaType.Avro,
                SchemaString = schemaJson
            });
        await using var reader = new AvroPocoSchemaRegistryDeserializer<T, TCodec>(registry);
        byte[] payload = new byte[15];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), schemaId);
        var writer = new AvroValueWriter(payload.AsSpan(5));
        writer.WriteInt64(rawValue);
        var context = new SerializationContext
        {
            Topic = "poco-temporal-unit",
            Component = SerializationComponent.Value
        };

        return reader.Deserialize(payload.AsMemory(0, 5 + writer.WrittenCount), context);
    }

    private static long ReadSingleLong<T, TCodec>(T value)
        where TCodec : struct, IAvroPocoCodec<T>
    {
        byte[] buffer = new byte[16];
        var writer = new AvroValueWriter(buffer);
        TCodec.Write(ref writer, value);
        var reader = new AvroValueReader(buffer.AsSpan(0, writer.WrittenCount));
        return reader.ReadInt64();
    }
}

[AvroRecord(Name = "PocoTemporalUnitMicros", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitMicros
{
    public DateTime Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitMillis", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitMillis
{
    [AvroField(LogicalType = "timestamp-millis")]
    public DateTime Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitOffsetMillis", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitOffsetMillis
{
    [AvroField(LogicalType = "timestamp-millis")]
    public DateTimeOffset Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitLocalMillis", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitLocalMillis
{
    [AvroField(LogicalType = "local-timestamp-millis")]
    public DateTime Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitLocalMicros", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitLocalMicros
{
    [AvroField(LogicalType = "local-timestamp-micros")]
    public DateTime Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitTimeMillis", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitTimeMillis
{
    [AvroField(LogicalType = "time-millis")]
    public TimeOnly Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitTimeMicros", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitTimeMicros
{
    public TimeSpan Value
    {
        get; init;
    }
}

[AvroRecord(Name = "PocoTemporalUnitDate", Namespace = "Dekaf.Tests")]
internal sealed partial class PocoTemporalUnitDate
{
    public DateOnly Value
    {
        get; init;
    }
}
