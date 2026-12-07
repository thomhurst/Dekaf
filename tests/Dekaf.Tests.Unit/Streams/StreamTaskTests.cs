using System.Buffers.Binary;
using System.Globalization;
using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Internal;
using Dekaf.Streams.Internal.Runtime;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamTaskTests
{
    private static readonly ISerde<long> s_long = Serializers.Int64;

    [Test]
    public async Task Restore_RebuildsStoresFromTheirChangelogs()
    {
        Topology topology = BuildCountingTopology();
        var changelog = new RecordingCollector();
        using (var original = new StreamTask(topology, subtopology: 0, partition: 3, changelog))
        {
            for (int i = 0; i < 6; i++)
            {
                original.Process("numbers", Raw(key: i % 2, value: i, timestamp: i * 1_000));
            }
        }

        using var restored = new StreamTask(topology, subtopology: 0, partition: 3, new RecordingCollector());
        foreach (Sent record in changelog.Records)
        {
            if (record.Topic.EndsWith("-changelog", StringComparison.Ordinal))
            {
                // Changelog records are written to the task's own partition.
                await Assert.That(record.Partition).IsEqualTo(3);
                restored.Restore(record.Topic, Raw(record));
            }
        }

        var counts = (IReadOnlyKeyValueStore<long, long>)restored.GetStore("counts")!;
        await Assert.That(counts.Count).IsEqualTo(2);
        await Assert.That(counts.TryGet(1, out long odd)).IsTrue();
        await Assert.That(odd).IsEqualTo(3);

        // The window [0, 2s) closed at stream time 2s and was removed by its tombstone, so the restored
        // store continues from the open windows only.
        var output = new RecordingCollector();
        using var continued = new StreamTask(topology, subtopology: 0, partition: 3, output);
        foreach (Sent record in changelog.Records.Where(static r => r.Topic == "app-windowed-changelog"))
        {
            continued.Restore(record.Topic, Raw(record));
        }

        continued.Process("numbers", Raw(key: 1, value: 0, timestamp: 5_500));
        Sent update = output.Records.Single(static r => r.Topic == "windowed-out");
        await Assert.That(BinaryPrimitives.ReadInt64BigEndian(update.Value)).IsEqualTo(2);
    }

    [Test]
    public async Task Restore_KeepsClosedWindowsClosed()
    {
        Topology topology = BuildCountingTopology();
        var changelog = new RecordingCollector();
        using (var original = new StreamTask(topology, 0, 0, changelog))
        {
            original.Process("numbers", Raw(key: 1, value: 0, timestamp: 1_000));
            original.Process("numbers", Raw(key: 1, value: 0, timestamp: 20_000));
        }

        var output = new RecordingCollector();
        using var restored = new StreamTask(topology, 0, 0, output);
        foreach (Sent record in changelog.Records.Where(static r => r.Topic.EndsWith("-changelog", StringComparison.Ordinal)))
        {
            restored.Restore(record.Topic, Raw(record));
        }

        // The window [0s, 2s) closed before the restart. A record for it is late, not the start of a new window.
        restored.Process("numbers", Raw(key: 1, value: 0, timestamp: 1_500));
        await Assert.That(output.Records.Any(static r => r.Topic == "windowed-out")).IsFalse();
        await Assert.That(restored.DroppedRecords).IsEqualTo(1);

        restored.Process("numbers", Raw(key: 1, value: 0, timestamp: 20_500));
        Sent update = output.Records.Single(static r => r.Topic == "windowed-out");
        await Assert.That(BinaryPrimitives.ReadInt64BigEndian(update.Value)).IsEqualTo(2);
    }

    [Test]
    public async Task TakeDroppedRecords_ReturnsOnlyTheDropsSinceTheLastCall()
    {
        using var task = new StreamTask(BuildCountingTopology(), 0, 0, new RecordingCollector());
        var active = new ActiveTask(new TaskId(0, 0), task, directory: null);

        task.Process("numbers", Raw(key: 1, value: 0, timestamp: 20_000));
        await Assert.That(active.TakeDroppedRecords()).IsEqualTo(0);

        // Both records are late for their window.
        task.Process("numbers", Raw(key: 1, value: 0, timestamp: 1_000));
        task.Process("numbers", Raw(key: 1, value: 0, timestamp: 1_500));
        await Assert.That(active.TakeDroppedRecords()).IsEqualTo(2);
        await Assert.That(active.TakeDroppedRecords()).IsEqualTo(0);

        task.Process("numbers", Raw(key: 1, value: 0, timestamp: 1_500));
        await Assert.That(active.TakeDroppedRecords()).IsEqualTo(1);
        await Assert.That(task.DroppedRecords).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Restore_LeavesOutTableRecordsTheHandlerSkips(bool deadLetter)
    {
        var errors = new List<ProcessingError>();
        Topology topology = BuildTableTopology(error =>
        {
            errors.Add(error);
            return deadLetter ? ErrorResponse.DeadLetter("dead") : ErrorResponse.Continue;
        });
        var output = new RecordingCollector();
        using var task = new StreamTask(topology, subtopology: 0, partition: 3, output);

        await Assert.That(task.Restore("customers", Raw(key: 1, value: 42, timestamp: 0))).IsTrue();
        await Assert.That(task.Restore("customers", Raw(key: 2, value: 43, timestamp: 0))).IsTrue();
        await Assert.That(task.Restore("customers", Raw(Bytes(1), "bad"u8.ToArray(), offset: 7))).IsFalse();
        await Assert.That(task.Restore("customers", Raw("bad"u8.ToArray(), Bytes(44), offset: 8))).IsFalse();
        await Assert.That(task.Restore("customers", Raw("bad"u8.ToArray(), value: null, offset: 9))).IsFalse();
        await Assert.That(task.Restore("customers", Raw(Bytes(2), value: null, offset: 10))).IsTrue();

        var customers = (IReadOnlyKeyValueStore<long, long>)task.GetStore("customers-store")!;
        await Assert.That(customers.Count).IsEqualTo(1);
        await Assert.That(customers.TryGet(1, out long kept)).IsTrue();
        await Assert.That(kept).IsEqualTo(42);
        await Assert.That(errors.Select(static e => (e.Topic, e.Partition, e.Offset)))
            .IsEquivalentTo([("customers", 3, 7L), ("customers", 3, 8L), ("customers", 3, 9L)]);

        // The record was dead-lettered when it was processed. Restoring it must not do so again.
        await Assert.That(output.Records).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Restore_FailsOnATableRecordTheHandlerDoesNotSkip(bool hasHandler)
    {
        Topology topology = BuildTableTopology(hasHandler ? static _ => ErrorResponse.Fail : null);
        using var task = new StreamTask(topology, 0, 0, new RecordingCollector());

        await Assert.That(() => task.Restore("customers", Raw(Bytes(1), "bad"u8.ToArray(), offset: 7)))
            .Throws<StreamsException>();
    }

    [Test]
    public async Task Restore_ReadsTableRecordsWithTheirHeadersAndDeletesOnANullResult()
    {
        var serde = new HeaderReadingSerde();
        var builder = new StreamsBuilder("app");
        builder.Table("customers", "customers-store", s_long, serde);
        using var task = new StreamTask(builder.Build(), 0, 0, new RecordingCollector());
        var headers = new Headers { { "format", "text" } };

        task.Restore("customers", Raw(Bytes(1), "Ada"u8.ToArray(), offset: 0, headers));
        var customers = (IReadOnlyKeyValueStore<long, string?>)task.GetStore("customers-store")!;
        await Assert.That(serde.SeenFormat).IsEqualTo("text");
        await Assert.That(customers.Count).IsEqualTo(1);

        // Processing a value that reads as null deletes the key, so restoring it does too.
        task.Restore("customers", Raw(Bytes(1), "null"u8.ToArray(), offset: 1, headers));
        await Assert.That(customers.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("1")]
    [Arguments(" 1")]
    public async Task Restore_WritesTableRecordsWithTheSerdesOfTheTable(string laterKey)
    {
        var builder = new StreamsBuilder("app");
        builder.Table("customers", "customers-store", new TextNumberSerde(), new HeaderReadingSerde());
        using var task = new StreamTask(builder.Build(), 0, 0, new RecordingCollector());
        var customers = (IReadOnlyKeyValueStore<long, string?>)task.GetStore("customers-store")!;
        var hex = new Headers { { "format", "hex" } };

        // The store keeps no headers, so a value that needs them is only readable when it is written again.
        task.Restore("customers", Raw(" 1"u8.ToArray(), "416461"u8.ToArray(), offset: 0, hex));
        await Assert.That(customers.TryGet(1, out string? restored)).IsTrue();
        await Assert.That(restored).IsEqualTo("Ada");

        // Every encoding of a key is the same row.
        byte[] later = System.Text.Encoding.UTF8.GetBytes(laterKey);
        task.Restore("customers", Raw(later, "Grace"u8.ToArray(), offset: 1));
        await Assert.That(customers.Count).IsEqualTo(1);
        await Assert.That(customers.TryGet(1, out restored)).IsTrue();
        await Assert.That(restored).IsEqualTo("Grace");

        task.Restore("customers", Raw("+1"u8.ToArray(), value: null, offset: 2));
        await Assert.That(customers.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Restore_LeavesOutTableRecordsThatCannotBeSerialized(bool deadLetter)
    {
        var errors = new List<ProcessingError>();
        var output = new RecordingCollector();
        using StreamTask task = BuildUnwritableTableTask(
            error =>
            {
                errors.Add(error);
                return deadLetter ? ErrorResponse.DeadLetter("dead") : ErrorResponse.Continue;
            },
            output);

        await Assert.That(task.Restore("customers", Raw("1"u8.ToArray(), "42"u8.ToArray(), offset: 6))).IsTrue();
        await Assert.That(task.Restore("customers", Raw("1"u8.ToArray(), "13"u8.ToArray(), offset: 7))).IsFalse();
        await Assert.That(task.Restore("customers", Raw("13"u8.ToArray(), "43"u8.ToArray(), offset: 8))).IsFalse();
        await Assert.That(task.Restore("customers", Raw("13"u8.ToArray(), value: null, offset: 9))).IsFalse();

        var customers = (IReadOnlyKeyValueStore<long, long>)task.GetStore("customers-store")!;
        await Assert.That(customers.Count).IsEqualTo(1);
        await Assert.That(customers.TryGet(1, out long kept)).IsTrue();
        await Assert.That(kept).IsEqualTo(42);
        await Assert.That(errors.Select(static e => e.Offset)).IsEquivalentTo([7L, 8L, 9L]);
        await Assert.That(errors.All(static e => e.Exception is NotSupportedException)).IsTrue();
        await Assert.That(output.Records).IsEmpty();
    }

    [Test]
    [Arguments("1", "13")]
    [Arguments("13", "42")]
    public async Task Restore_FailsOnATableRecordThatCannotBeSerialized(string key, string value)
    {
        using StreamTask task = BuildUnwritableTableTask(static _ => ErrorResponse.Fail, new RecordingCollector());
        RawRecord record = Raw(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(value), offset: 7);

        StreamsException? error = await Assert.That(() => task.Restore("customers", in record)).Throws<StreamsException>();
        await Assert.That(error!.InnerException).IsTypeOf<NotSupportedException>();
    }

    [Test]
    public async Task Restore_DoesNotDeserializeAChangelog()
    {
        using var task = new StreamTask(BuildCountingTopology(), 0, 0, new RecordingCollector());

        await Assert.That(task.Restore("app-counts-changelog", Raw("bad"u8.ToArray(), "bad"u8.ToArray(), offset: 0))).IsTrue();
        await Assert.That(((IReadOnlyKeyValueStore<long, long>)task.GetStore("counts")!).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Construction_ClosesTheStoresItOpenedWhenAProcessorFails(bool disposalFails)
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("numbers", s_long, s_long)
            .Process<long, long>(
                "failing",
                static () => throw new InvalidOperationException("factory"),
                Stores.KeyValue("first", s_long, s_long),
                Stores.KeyValue("second", s_long, s_long));
        var engine = new CountingEngine(disposalFails ? ["first"] : []);
        Topology topology = builder.Build();
        Action construct = () => _ = new StreamTask(topology, 0, 0, new RecordingCollector(), engine);

        if (disposalFails)
        {
            AggregateException? error = await Assert.That(construct).Throws<AggregateException>();
            await Assert.That(error!.InnerExceptions.Select(static e => e.Message)).IsEquivalentTo(["factory", "first"]);
        }
        else
        {
            await Assert.That(construct).Throws<InvalidOperationException>();
        }

        await Assert.That(engine.Disposed).IsEquivalentTo(["first", "second"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Dispose_AttemptsEveryStoreAndReportsEachFailure(bool secondStoreFails)
    {
        var builder = new StreamsBuilder("app");
        IStream<long, long> numbers = builder.Stream("numbers", s_long, s_long);
        numbers.GroupByKey().Count("first");
        numbers.GroupByKey().Count("second");
        var engine = new CountingEngine(secondStoreFails ? ["first", "second"] : ["first"]);
        var task = new StreamTask(builder.Build(), 0, 0, new RecordingCollector(), engine);

        if (secondStoreFails)
        {
            AggregateException? error = await Assert.That(() => task.Dispose()).Throws<AggregateException>();
            await Assert.That(error!.InnerExceptions.Select(static e => e.Message)).IsEquivalentTo(["first", "second"]);
        }
        else
        {
            IOException? error = await Assert.That(() => task.Dispose()).Throws<IOException>();
            await Assert.That(error!.Message).IsEqualTo("first");
        }

        await Assert.That(engine.Disposed).IsEquivalentTo(["first", "second"]);
        task.Dispose();
        await Assert.That(engine.Disposed.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Process_RejectsATopicTheSubtopologyDoesNotRead()
    {
        using var task = new StreamTask(BuildCountingTopology(), 0, 0, new RecordingCollector());
        await Assert.That(() => task.Process("elsewhere", Raw(1, 1, 0))).Throws<StreamsException>();
        await Assert.That(() => task.Restore("elsewhere", Raw(1, 1, 0))).Throws<StreamsException>();
    }

    [Test]
    public async Task SteadyStateProcessing_AllocatesNothing()
    {
        var builder = new StreamsBuilder("app");
        IStream<long, long> numbers = builder.Stream("numbers", s_long, s_long);
        numbers
            .Where(static (_, value) => value >= 0)
            .Select(static (_, value) => value * 2)
            .ToTopic("doubled", s_long, s_long);
        numbers.GroupByKey().Count("counts").ToStream().ToTopic("counts-out", s_long, s_long);
        numbers.GroupByKey()
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromHours(1)))
            .Aggregate("sums", static () => 0L, static (_, value, sum) => sum + value, s_long);

        using var task = new StreamTask(builder.Build(), 0, 0, new DiscardingCollector());
        var records = new RawRecord[64];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = Raw(key: i % 8, value: i, timestamp: i);
        }

        // Warm-up creates the store entries and compiles the path.
        for (int round = 0; round < 50; round++)
        {
            foreach (ref readonly RawRecord record in records.AsSpan())
            {
                task.Process("numbers", in record);
            }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < 20; round++)
        {
            foreach (ref readonly RawRecord record in records.AsSpan())
            {
                task.Process("numbers", in record);
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0);
    }

    private static Topology BuildCountingTopology()
    {
        var builder = new StreamsBuilder("app");
        IStream<long, long> numbers = builder.Stream("numbers", s_long, s_long);
        numbers.GroupByKey().Count("counts");
        numbers.GroupByKey()
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromSeconds(2)))
            .Count("windowed")
            .ToStream()
            .ToTopic("windowed-out", WindowedSerde.Create(s_long, TimeSpan.FromSeconds(2)), s_long);
        return builder.Build();
    }

    private static Topology BuildTableTopology(Func<ProcessingError, ErrorResponse>? onError)
    {
        var builder = new StreamsBuilder("app");
        builder.Table("customers", "customers-store", s_long, s_long);
        if (onError is not null)
        {
            builder.OnError(onError);
        }

        return builder.Build();
    }

    /// <summary>Builds a task for a table whose serdes read the number 13 but cannot write it.</summary>
    private static StreamTask BuildUnwritableTableTask(Func<ProcessingError, ErrorResponse> onError, RecordingCollector output)
    {
        var serde = new TextNumberSerde(unwritable: 13);
        var builder = new StreamsBuilder("app");
        builder.Table("customers", "customers-store", serde, serde);
        builder.OnError(onError);
        return new StreamTask(builder.Build(), 0, 0, output);
    }

    private static RawRecord Raw(long key, long value, long timestamp)
    {
        return new RawRecord(Bytes(key), false, Bytes(value), false, timestamp, offset: 0, headers: null);
    }

    private static RawRecord Raw(byte[] key, byte[]? value, long offset, Headers? headers = null)
    {
        return new RawRecord(key, false, value, value is null, timestamp: 0, offset, headers);
    }

    private static RawRecord Raw(Sent record)
    {
        return Raw(record.Key, record.Value, offset: 0);
    }

    private static byte[] Bytes(long value)
    {
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private sealed class HeaderReadingSerde : ISerde<string?>
    {
        public string? SeenFormat
        {
            get; private set;
        }

        public void Serialize<TWriter>(string? value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            Serializers.String.Serialize(value!, ref destination, context);
        }

        public string? Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            SeenFormat = context.Headers?.GetFirstAsString("format");
            string text = Serializers.String.Deserialize(data, context);
            if (SeenFormat == "hex")
            {
                return System.Text.Encoding.UTF8.GetString(Convert.FromHexString(text));
            }

            return text == "null" ? null : text;
        }
    }

    /// <summary>Reads several encodings of a number, such as "1", " 1" and "+1", and writes only the first.</summary>
    private sealed class TextNumberSerde(long? unwritable = null) : ISerde<long>
    {
        public void Serialize<TWriter>(long value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            if (value == unwritable)
            {
                throw new NotSupportedException($"Cannot write {value}.");
            }

            Serializers.String.Serialize(value.ToString(CultureInfo.InvariantCulture), ref destination, context);
        }

        public long Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return long.Parse(Serializers.String.Deserialize(data, context), CultureInfo.InvariantCulture);
        }
    }

    private sealed record Sent(string Topic, int Partition, byte[] Key, byte[]? Value);

    private sealed class RecordingCollector : IRecordCollector
    {
        public List<Sent> Records
        {
            get;
        } = [];

        public void Send(
            string topic,
            int partition,
            ReadOnlySpan<byte> key,
            bool keyIsNull,
            ReadOnlySpan<byte> value,
            bool valueIsNull,
            long timestamp,
            Headers? headers)
        {
            Records.Add(new Sent(topic, partition, key.ToArray(), valueIsNull ? null : value.ToArray()));
        }
    }

    private sealed class CountingEngine(string[] failingStores) : IStateStoreEngine
    {
        public List<string> Disposed
        {
            get;
        } = [];

        public IKeyValueBytesStore CreateKeyValueStore(StateStoreContext context)
        {
            return new Store(this, context.StoreName, failingStores.Contains(context.StoreName));
        }

        public IWindowBytesStore CreateWindowStore(StateStoreContext context)
        {
            throw new NotSupportedException();
        }

        private sealed class Store(CountingEngine engine, string name, bool failOnDispose) : IKeyValueBytesStore
        {
            public long Count => 0;

            public bool TryGet(ReadOnlySpan<byte> key, out ReadOnlyMemory<byte> value)
            {
                value = default;
                return false;
            }

            public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
            {
            }

            public bool Delete(ReadOnlySpan<byte> key)
            {
                return false;
            }

            public void Dispose()
            {
                engine.Disposed.Add(name);

                if (failOnDispose)
                {
                    throw new IOException(name);
                }
            }
        }
    }

    private sealed class DiscardingCollector : IRecordCollector
    {
        public void Send(
            string topic,
            int partition,
            ReadOnlySpan<byte> key,
            bool keyIsNull,
            ReadOnlySpan<byte> value,
            bool valueIsNull,
            long timestamp,
            Headers? headers)
        {
        }
    }
}
