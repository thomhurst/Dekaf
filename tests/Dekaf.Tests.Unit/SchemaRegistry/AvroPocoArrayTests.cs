using System.Buffers;
using System.Text.Json;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroPocoArrayTests
{
    [Test]
    [Arguments(1_048_577)]
    [Arguments(int.MaxValue)]
    public async Task GetExpandedCollectionCapacity_RequiredCapacityAboveLimit_Throws(int requiredCapacity)
    {
        await Assert.That(() => AvroValueReader.GetExpandedCollectionCapacity(524_288, requiredCapacity))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(524_288, 1_048_576)]
    [Arguments(600_000, 600_001)]
    public async Task GetExpandedCollectionCapacity_GrowthReachesLimit_ReturnsLimit(int currentCapacity, int requiredCapacity)
    {
        int capacity = AvroValueReader.GetExpandedCollectionCapacity(currentCapacity, requiredCapacity);

        await Assert.That(capacity).IsEqualTo(1_048_576);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GeneratedCodec_RoundTripsJaggedArrays(bool empty)
    {
        using var registry = new MockSchemaRegistryClient();
        await using AvroPocoSchemaRegistrySerializer<PocoJaggedArrays, PocoJaggedArrays.AvroCodec> serializer = PocoJaggedArrays.CreateAvroSerializer(registry);
        await using AvroPocoSchemaRegistryDeserializer<PocoJaggedArrays, PocoJaggedArrays.AvroCodec> deserializer = PocoJaggedArrays.CreateAvroDeserializer(registry);
        PocoJaggedArrays expected = empty ? new PocoJaggedArrays() : new PocoJaggedArrays
        {
            Bytes = [[1, 2], [], [255]],
            Values = [[1, -2], [], [3]],
            Deep = [[[4, 5], []], [], [[6]]],
            Lists = [[[7, 8], []], []],
            Map = new Dictionary<string, byte[][]> { ["data"] = [[9, 10], []], ["empty"] = [] },
            ArrayOfLists = [[new[] { 11, 12 }, Array.Empty<int>()], []],
            NullableItems = [null, [], [13]]
        };
        var context = new SerializationContext { Topic = "poco-jagged", Component = SerializationComponent.Value };
        var destination = new ArrayBufferWriter<byte>();
        await serializer.WarmupAsync(context.Topic);

        serializer.Serialize(expected, ref destination, context);
        PocoJaggedArrays actual = deserializer.Deserialize(destination.WrittenMemory, context);

        await Assert.That(JsonSerializer.Serialize(actual)).IsEqualTo(JsonSerializer.Serialize(expected));
    }
}

[AvroRecord(Namespace = "Dekaf.Tests")]
internal sealed partial class PocoJaggedArrays
{
    public byte[][] Bytes
    {
        get; set;
    } = [];
    public int[][] Values
    {
        get; set;
    } = [];
    public int[][][] Deep
    {
        get; set;
    } = [];
    public List<int[][]> Lists
    {
        get; set;
    } = [];
    public Dictionary<string, byte[][]> Map
    {
        get; set;
    } = [];
    public List<int[]>[] ArrayOfLists
    {
        get; set;
    } = [];
    public byte[]?[] NullableItems
    {
        get; set;
    } = [];
}
