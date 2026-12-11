using System.Buffers;
using System.Text;
using Dekaf.Internal;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareBatchHeaderRoutingTests
{
    [Test]
    [Arguments(8)]
    [Arguments(256)]
    [Arguments(257)]
    [Arguments(512)]
    public async Task ConfiguredNames_ReuseRetainedStringForBorrowedSlices(int nameLength)
    {
        string name = new string('r', nameLength);
        var router = new HeaderRoutingDeserializer<int>(name, Serializers.Int32,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), Serializers.Int32));
        var keys = new ShareBatchHeaderKeys(RecordHeaderRoutingPlan.Create(Serializers.Int32, router)!);
        byte[] bytes = Encoding.UTF8.GetBytes($"before{name}after");
        Memory<byte> slice = bytes.AsMemory(6, nameLength);

        await Assert.That(ReferenceEquals(keys.Get(slice), name)).IsTrue();
        await Assert.That(ReferenceEquals(keys.Get(slice.ToArray()), name)).IsTrue();

        bytes[6] = (byte)'s';
        await Assert.That(keys.Get(slice)).IsEqualTo("s" + name[1..]);
    }

    [Test]
    public async Task ConfiguredNames_DistinguishCollidingDictionaryHashes()
    {
        const string First = "collision-38125";
        const string Second = "collision-85061";
        byte[] firstBytes = Encoding.UTF8.GetBytes(First);
        byte[] secondBytes = Encoding.UTF8.GetBytes(Second);
        await Assert.That(unchecked((int)Utf8StringInternCache.Hash(firstBytes)))
            .IsEqualTo(unchecked((int)Utf8StringInternCache.Hash(secondBytes)));

        var firstRouter = new HeaderRoutingDeserializer<int>(First, Serializers.Int32,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), Serializers.Int32));
        var secondRouter = new HeaderRoutingDeserializer<int>(Second, Serializers.Int32,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), firstRouter));
        var keys = new ShareBatchHeaderKeys(RecordHeaderRoutingPlan.Create(Serializers.Int32, secondRouter)!);

        await Assert.That(keys.Get(firstBytes)).IsEqualTo(First);
        await Assert.That(keys.Get(secondBytes)).IsEqualTo(Second);
    }

    [Test]
    [Arguments(8, 257)]
    [Arguments(512, 257)]
    [Arguments(512, 512)]
    [Arguments(512, 4096)]
    public async Task OversizedUnrelatedNames_PreserveDecodedName(int configuredLength, int unrelatedLength)
    {
        string name = new string('r', configuredLength);
        var router = new HeaderRoutingDeserializer<int>(name, Serializers.Int32,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), Serializers.Int32));
        var keys = new ShareBatchHeaderKeys(RecordHeaderRoutingPlan.Create(Serializers.Int32, router)!);
        string unrelated = new string('u', unrelatedLength);
        byte[] bytes = Encoding.UTF8.GetBytes($"before{unrelated}after");

        await Assert.That(keys.Get(bytes.AsMemory(6, unrelatedLength))).IsEqualTo(unrelated);
        await Assert.That(ReferenceEquals(keys.Get(Encoding.UTF8.GetBytes(name)), name)).IsTrue();
    }

    [Test]
    public async Task OversizedConfiguredNames_UseUtf8LengthsAcrossNestedRoutes()
    {
        string[] names = [new('r', 257), new('路', 100), new('s', 512)];
        IDeserializer<int> router = Serializers.Int32;
        foreach (string name in names)
        {
            router = new HeaderRoutingDeserializer<int>(name, Serializers.Int32,
                new HeaderDeserializerRoute<int>("selected"u8.ToArray(), router));
        }

        var keys = new ShareBatchHeaderKeys(RecordHeaderRoutingPlan.Create(Serializers.Int32, router)!);

        foreach (string name in names)
        {
            await Assert.That(ReferenceEquals(keys.Get(Encoding.UTF8.GetBytes(name)), name)).IsTrue();
        }

        // This byte length falls between configured lengths but is not itself configured.
        string unrelated = new string('u', 400);
        await Assert.That(keys.Get(Encoding.UTF8.GetBytes(unrelated))).IsEqualTo(unrelated);
    }

    [Test]
    public async Task ConfiguredNames_DoNotPopulateTheSharedHeaderCache()
    {
        string prefix = Guid.NewGuid().ToString("N");
        byte[][] names = new byte[129][];
        IDeserializer<int> router = Serializers.Int32;
        for (int index = 0; index < names.Length; index++)
        {
            string name = $"{prefix}-{index}";
            names[index] = Encoding.UTF8.GetBytes(name);
            router = new HeaderRoutingDeserializer<int>(name, Serializers.Int32,
                new HeaderDeserializerRoute<int>("selected"u8.ToArray(), router));
        }

        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create(Serializers.Int32, router)!;
        var keys = new ShareBatchHeaderKeys(plan);
        foreach (byte[] name in names)
        {
            await Assert.That(HeaderProtocol.TryGetCachedKey(name, out _, out _)).IsFalse();
            await Assert.That(keys.Get(name)).IsEqualTo(Encoding.UTF8.GetString(name));
            await Assert.That(HeaderProtocol.TryGetCachedKey(name, out _, out _)).IsFalse();
        }
    }

    [Test]
    [Arguments('x', 8)]
    [Arguments('x', 256)]
    [Arguments('x', 257)]
    [Arguments('x', 512)]
    [Arguments('x', 1024)]
    [Arguments('路', 85)]
    [Arguments('路', 86)]
    public async Task ConfiguredNames_DoNotAllocatePerRecord(char character, int nameLength)
    {
        string name = new string(character, nameLength);
        var router = new HeaderRoutingDeserializer<int>(name, Serializers.Int32,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), Serializers.Int32));
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(router);
        ReadOnlyMemory<byte> small = CreateBytes(name, 1);
        ReadOnlyMemory<byte> large = CreateBytes(name, 64);
        ShareFetchAcquiredRecords[] acquired = [new() { FirstOffset = 0, LastOffset = 63, DeliveryCount = 1 }];
        Parse(consumer, ReadBatch(small), acquired);
        Parse(consumer, ReadBatch(large), acquired);

        // RecordBatch instances come from a process-wide pool that parallel tests can empty, and
        // a miss allocates one. Read both batches before measuring so only parsing is counted.
        RecordBatch smallBatch = ReadBatch(small);
        RecordBatch largeBatch = ReadBatch(large);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Parse(consumer, smallBatch, acquired);
        long smallAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        Parse(consumer, largeBatch, acquired);
        long largeAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(largeAllocation).IsEqualTo(smallAllocation);
    }

    [Test]
    [Arguments("route")]
    [Arguments("routé-路")]
    [Arguments("replacement-\uFFFD")]
    public async Task Routing_PreservesDuplicatesNullsAndRawHeaders(string name)
    {
        var selected = new ConstantDeserializer(42);
        var fallback = new ConstantDeserializer(-1);
        var router = new HeaderRoutingDeserializer<int>(name, fallback,
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), selected));
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(router);
        ReadOnlyMemory<byte> bytes = CreateBytes(name, 3, duplicateNull: true);
        var reader = new KafkaProtocolReader(bytes);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(new TopicPartition("routing", 0),
            RecordBatch.Read(ref reader), [new() { FirstOffset = 0, LastOffset = 2, DeliveryCount = 2 }], 3, default);
        int count = 0;
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            await Assert.That(record.Value).IsEqualTo(count == 1 ? -1 : 42);
            await Assert.That(record.DeliveryCount).IsEqualTo(2);
            await Assert.That(record.Headers.Count).IsEqualTo(count == 1 ? 3 : 2);
            ShareBatchHeaders.Enumerator headers = record.Headers.GetEnumerator();
            await Assert.That(headers.MoveNext()).IsTrue();
            await Assert.That(Encoding.UTF8.GetString(headers.Current.KeyUtf8.Span)).IsEqualTo(name);
            count++;
        }

        await Assert.That(count).IsEqualTo(3);
    }

    [Test]
    [Arguments(4)]
    [Arguments(129)]
    public async Task NestedRoutingNames_UseEveryConfiguredName(int count)
    {
        IDeserializer<int> router = new ConstantDeserializer(42);
        string[] names = new string[count];
        for (int index = 0; index < count; index++)
        {
            names[index] = new string('r', 512) + index;
            router = new HeaderRoutingDeserializer<int>(names[index], new ConstantDeserializer(-1),
                new HeaderDeserializerRoute<int>("selected"u8.ToArray(), router));
        }

        var headers = new Header[count];
        for (int index = 0; index < count; index++)
        {
            headers[index] = new Header(names[index], "selected"u8.ToArray());
        }

        using var source = new RecordBatch
        {
            Records = [new Record { IsKeyNull = true, Value = new byte[4], Headers = headers, HeaderCount = count }]
        };
        var output = new ArrayBufferWriter<byte>();
        source.Write(output);
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(router);
        var reader = new KafkaProtocolReader(output.WrittenMemory);
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(new TopicPartition("routing", 0),
            RecordBatch.Read(ref reader), [new() { FirstOffset = 0, LastOffset = 0, DeliveryCount = 1 }], 1, default);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        await Assert.That(records.Current.Value).IsEqualTo(42);
        await Assert.That(records.Current.Headers.Count).IsEqualTo(count);
    }

    [Test]
    [Arguments(0)]
    [Arguments(256)]
    public async Task InvalidConfiguredSurrogate_DoesNotMatchReplacementEncodedWireName(int padding)
    {
        string invalidName = new string('x', padding) + "invalid-\uD800";
        var router = new HeaderRoutingDeserializer<int>(invalidName, new ConstantDeserializer(-1),
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), new ConstantDeserializer(42)));
        await using KafkaShareConsumer<int, int> consumer = CreateConsumer(router);
        var reader = new KafkaProtocolReader(CreateBytes(invalidName, 1));
        using ShareConsumeBatch<int, int> batch = await consumer.ParseRecordBatchAsync(new TopicPartition("routing", 0),
            RecordBatch.Read(ref reader), [new() { FirstOffset = 0, LastOffset = 0, DeliveryCount = 1 }], 1, default);
        ShareConsumeBatch<int, int>.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        await Assert.That(records.Current.Value).IsEqualTo(-1);
    }

    private static KafkaShareConsumer<int, int> CreateConsumer(IDeserializer<int> value)
    {
        return new(new ShareConsumerOptions { BootstrapServers = ["localhost:9092"], GroupId = "routing" },
            Serializers.Int32, value);
    }

    private static ReadOnlyMemory<byte> CreateBytes(string name, int count, bool duplicateNull = false)
    {
        var records = new Record[count];
        for (int index = 0; index < count; index++)
        {
            Header[] headers = duplicateNull && index == 1
                ? [new(name, "selected"u8.ToArray()), new("unrelated", "other"u8.ToArray()), new(name, (byte[]?)null)]
                : [new(name, "selected"u8.ToArray()), new("unrelated", "other"u8.ToArray())];
            records[index] = new Record
            {
                OffsetDelta = index,
                IsKeyNull = true,
                Value = new byte[4],
                Headers = headers,
                HeaderCount = headers.Length
            };
        }

        using var source = new RecordBatch { Records = records };
        var output = new ArrayBufferWriter<byte>();
        source.Write(output);
        return output.WrittenMemory;
    }

    private static RecordBatch ReadBatch(ReadOnlyMemory<byte> bytes)
    {
        var reader = new KafkaProtocolReader(bytes);
        return RecordBatch.Read(ref reader);
    }

    private static void Parse(KafkaShareConsumer<int, int> consumer, RecordBatch source,
        ShareFetchAcquiredRecords[] acquired)
    {
        ValueTask<ShareConsumeBatch<int, int>> operation = consumer.ParseRecordBatchAsync(new TopicPartition("routing", 0),
            source, acquired, 64, default);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("The prepared parser must complete synchronously.");
        }

        using ShareConsumeBatch<int, int> batch = operation.GetAwaiter().GetResult();
        foreach (ShareBatchRecord<int, int> record in batch)
        {
            _ = record.Value;
        }
    }

    private sealed class ConstantDeserializer(int value) : IDeserializer<int>
    {
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return value;
        }
    }
}
