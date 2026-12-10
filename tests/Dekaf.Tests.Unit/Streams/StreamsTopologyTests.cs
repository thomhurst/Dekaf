using System.Buffers.Binary;
using System.Text.Json;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Testing;
using Dekaf.Tests.Unit.SchemaRegistry;
using ErrorResponse = Dekaf.Streams.ErrorResponse;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsTopologyTests
{
    private static readonly ISerde<string> s_text = Serializers.String;
    private static readonly ISerde<long> s_long = Serializers.Int64;

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    public async Task InputTopic_PipesSerializerHeadersWithTheRecord(bool writeKeyHeader, bool writeValueHeader, bool supplyHeaders)
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text).ToTopic("out", s_text, s_text);
        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic<string, string>(
            "in",
            writeKeyHeader ? new HeaderWritingSerializer("key") : s_text,
            writeValueHeader ? new HeaderWritingSerializer("value") : s_text);
        Headers? headers = supplyHeaders ? Headers.Create("original", "caller") : null;

        input.Pipe("k", "v", headers: headers);

        Record<string, string> record = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(record.Headers?.GetFirstAsString("key")).IsEqualTo(writeKeyHeader ? "k" : null);
        await Assert.That(record.Headers?.GetFirstAsString("value")).IsEqualTo(writeValueHeader ? "v" : null);
        await Assert.That(record.Headers?.GetFirstAsString("original")).IsEqualTo(supplyHeaders ? "caller" : null);
        await Assert.That(headers?.Count ?? 0).IsEqualTo(supplyHeaders ? 1 : 0);
    }

    [Test]
    public async Task StatelessOperators_TransformAndRouteRecords()
    {
        var builder = new StreamsBuilder("app");
        var peeked = new List<string>();
        IStream<string, string> lines = builder.Stream("lines", s_text, s_text);
        IStream<string, string> other = builder.Stream("other", s_text, s_text);

        lines
            .Where(static (_, line) => line.Length > 0)
            .SelectMany<string>(static (_, line, sink) =>
            {
                foreach (string word in line.Split(' '))
                {
                    sink.Add(word);
                }
            })
            .Merge(other)
            .Peek((_, word) => peeked.Add(word))
            .Select(static (_, word) => (long)word.Length)
            .ToTopic("lengths", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("lines", s_text, s_text);
        TestInputTopic<string, string> otherInput = driver.CreateInputTopic("other", s_text, s_text);
        TestOutputTopic<string, long> output = driver.CreateOutputTopic("lengths", s_text, s_long);

        input.Pipe("k1", "to be", timestamp: 5);
        input.Pipe("k2", "", timestamp: 6);
        otherInput.Pipe("k3", "merged", timestamp: 7);

        IReadOnlyList<Record<string, long>> records = output.ReadAll();
        await Assert.That(records.Select(static r => (r.Key, r.Value, r.Timestamp)))
            .IsEquivalentTo([("k1", 2L, 5L), ("k1", 2L, 5L), ("k3", 6L, 7L)]);
        await Assert.That(peeked).IsEquivalentTo(["to", "be", "merged"]);
    }

    [Test]
    public async Task OutputTopic_SnapshotsHeadersWhenEachRecordIsWritten()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text).ToTopic("out", s_text, s_text);
        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        byte[] bytes = [(byte)'a'];
        Headers headers = Headers.Create("tag", bytes).Add("tag", (byte[]?)null).Add("tag", Array.Empty<byte>());

        input.Pipe("k", "first", headers: headers);
        bytes[0] = (byte)'b';
        headers.Add("later", "added");
        input.Pipe("k", "second", headers: headers);

        IReadOnlyList<Record<string, string>> records = driver.CreateOutputTopic("out", s_text, s_text).ReadAll();
        Headers first = records[0].Headers!;
        await Assert.That(first.Count).IsEqualTo(3);
        await Assert.That(first[0].GetValueAsString()).IsEqualTo("a");
        await Assert.That(first[1].IsValueNull).IsTrue();
        await Assert.That(first[2].GetValueAsString()).IsEqualTo(string.Empty);
        await Assert.That(records[1].Headers![0].GetValueAsString()).IsEqualTo("b");
        await Assert.That(records[1].Headers!.GetFirstAsString("later")).IsEqualTo("added");
    }

    [Test]
    public async Task RepartitionTopic_RetainsHeadersWhenDownstreamProcessorChangesThem()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text)
            .Repartition("by-key", s_text, s_text)
            .Process<string, string, string>("edit", s_text,
                static (in Record<string, string> record, IValueState<string> _, IForwarder<string, string> output) =>
                {
                    record.Headers!.Remove("stage").Add("stage", "downstream");
                    output.Forward(in record);
                })
            .ToTopic("out", s_text, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", s_text, s_text).Pipe("k", "v", headers: Headers.Create("stage", "source"));

        Record<string, string> repartitioned = driver.CreateOutputTopic("app-by-key-repartition", s_text, s_text).ReadAll().Single();
        Record<string, string> output = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(repartitioned.Headers!.GetFirstAsString("stage")).IsEqualTo("source");
        await Assert.That(output.Headers!.GetFirstAsString("stage")).IsEqualTo("downstream");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ToTopic_SerializersWriteHeadersForTheirOwnOutput(bool keyWrites, bool valueWrites)
    {
        var builder = new StreamsBuilder("app");
        IStream<string, string> source = builder.Stream("in", s_text, s_text);
        var writer = new HeaderWritingSerde();
        source.ToTopic("out", keyWrites ? writer : s_text, valueWrites ? writer : s_text);
        source.ToTopic("copy", s_text, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        var original = Headers.Create("source", "original");
        input.Pipe("first", "one");
        input.Pipe("second", "two", headers: original);

        IReadOnlyList<Record<string, string>> output = driver.CreateOutputTopic("out", s_text, s_text).ReadAll();
        await Assert.That(output[0].Headers!.GetFirstAsString("key")).IsEqualTo(keyWrites ? "first" : null);
        await Assert.That(output[0].Headers!.GetFirstAsString("value")).IsEqualTo(valueWrites ? "one" : null);
        await Assert.That(output[1].Headers!.GetFirstAsString("key")).IsEqualTo(keyWrites ? "second" : null);
        await Assert.That(output[1].Headers!.GetFirstAsString("value")).IsEqualTo(valueWrites ? "two" : null);
        await Assert.That(output[1].Headers!.GetFirstAsString("source")).IsEqualTo("original");

        IReadOnlyList<Record<string, string>> copies = driver.CreateOutputTopic("copy", s_text, s_text).ReadAll();
        await Assert.That(copies[0].Headers).IsNull();
        Headers sibling = copies[1].Headers!;
        await Assert.That(sibling.Count).IsEqualTo(1);
        await Assert.That(sibling.GetFirstAsString("source")).IsEqualTo("original");
        await Assert.That(original.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ToTopic_WindowedSerdePreservesInnerKeyHeaders()
    {
        var builder = new StreamsBuilder("app");
        ISerde<Windowed<string>> windowed = WindowedSerde.Create(new HeaderWritingSerde(), TimeSpan.FromSeconds(1));
        builder.Stream("in", s_text, s_text)
            .SelectKey(static (key, _) => new Windowed<string>(key, 0, 1_000))
            .ToTopic("out", windowed, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", s_text, s_text).Pipe("k", "v");

        Record<Windowed<string>, string> output = driver.CreateOutputTopic("out", windowed, s_text).ReadAll().Single();
        await Assert.That(output.Key.Key).IsEqualTo("k");
        await Assert.That(output.Headers!.GetFirstAsString("key")).IsEqualTo("k");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ToTopic_NullComponentSkipsItsHeaderProducingSerializer(bool keyIsNull)
    {
        var builder = new StreamsBuilder("app");
        var writer = new HeaderWritingSerde();
        builder.Stream("in", s_text, s_text)
            .ToTopic("out", keyIsNull ? writer : s_text, keyIsNull ? s_text : writer);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", s_text, s_text).Pipe(keyIsNull ? null! : "key", keyIsNull ? "value" : null!);

        Record<string, string> record = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(record.IsKeyNull).IsEqualTo(keyIsNull);
        await Assert.That(record.IsValueNull).IsEqualTo(!keyIsNull);
        await Assert.That(record.Headers).IsNull();
    }

    [Test]
    public async Task WordCount_RepartitionsCountsAndLogsEveryUpdate()
    {
        var builder = new StreamsBuilder("word-count");
        builder.Stream("sentences", s_text, s_text)
            .SelectMany<string>(static (_, sentence, sink) =>
            {
                foreach (string word in sentence.Split(' '))
                {
                    sink.Add(word);
                }
            })
            .GroupBy(static (_, word) => word, s_text, s_text)
            .Count("counts")
            .ToStream()
            .ToTopic("word-counts", s_text, s_long);
        Topology topology = builder.Build();

        await Assert.That(topology.Subtopologies.Count).IsEqualTo(2);
        await Assert.That(topology.Subtopologies[0].RepartitionSinkTopics).IsEquivalentTo(["word-count-counts-repartition"]);
        await Assert.That(topology.Subtopologies[1].RepartitionSourceTopics).IsEquivalentTo(["word-count-counts-repartition"]);
        await Assert.That(topology.Subtopologies[1].ChangelogTopics).IsEquivalentTo(["word-count-counts-changelog"]);

        using var driver = new TopologyTestDriver(topology);
        TestInputTopic<string, string> input = driver.CreateInputTopic("sentences", s_text, s_text);
        input.Pipe("a", "hello streams");
        input.Pipe("b", "hello again");

        IReadOnlyList<Record<string, long>> counts = driver.CreateOutputTopic("word-counts", s_text, s_long).ReadAll();
        await Assert.That(counts.Select(static r => (r.Key, r.Value)))
            .IsEquivalentTo([("hello", 1L), ("streams", 1L), ("hello", 2L), ("again", 1L)]);

        IReadOnlyKeyValueStore<string, long> store = driver.GetKeyValueStore<string, long>("counts");
        await Assert.That(store.Count).IsEqualTo(3);
        await Assert.That(store.TryGet("hello", out long hello)).IsTrue();
        await Assert.That(hello).IsEqualTo(2);
        await Assert.That(store.TryGet("missing", out _)).IsFalse();

        IReadOnlyList<Record<string, long>> changelog = driver.CreateOutputTopic("word-count-counts-changelog", s_text, s_long).ReadAll();
        await Assert.That(changelog.Count).IsEqualTo(4);
        await Assert.That((changelog[2].Key, changelog[2].Value)).IsEqualTo(("hello", 2L));
    }

    [Test]
    public async Task AggregateAndReduce_KeepStatePerKey()
    {
        var builder = new StreamsBuilder("app");
        IStream<string, long> amounts = builder.Stream("amounts", s_text, s_long);
        amounts.GroupByKey()
            .Aggregate("totals", static () => 100L, static (_, amount, total) => total + amount, s_long)
            .ToStream()
            .ToTopic("totals-out", s_text, s_long);
        amounts.GroupByKey()
            .Reduce("max", static (current, next) => Math.Max(current, next), s_long)
            .ToStream()
            .ToTopic("max-out", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, long> input = driver.CreateInputTopic("amounts", s_text, s_long);
        input.Pipe("a", 5);
        input.Pipe("a", 3);
        input.Pipe("b", 1);
        input.Pipe(null!, 9);

        await Assert.That(driver.CreateOutputTopic("totals-out", s_text, s_long).ReadAll().Select(static r => (r.Key, r.Value)))
            .IsEquivalentTo([("a", 105L), ("a", 108L), ("b", 101L)]);
        await Assert.That(driver.CreateOutputTopic("max-out", s_text, s_long).ReadAll().Select(static r => (r.Key, r.Value)))
            .IsEquivalentTo([("a", 5L), ("a", 5L), ("b", 1L)]);

        // The null-key record is skipped by both aggregations.
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(2);
    }

    [Test]
    public async Task CountAndAggregate_SkipNullReferenceValues()
    {
        var builder = new StreamsBuilder("app");
        IGroupedStream<string, string> grouped = builder.Stream("in", s_text, s_text).GroupByKey();
        grouped.Count("counts").ToStream().ToTopic("counts-out", s_text, s_long);
        grouped.Aggregate("joined", static () => "", static (_, value, joined) => joined + (value ?? "null"), s_text)
            .ToStream()
            .ToTopic("joined-out", s_text, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", null!);
        await Assert.That(driver.GetKeyValueStore<string, long>("counts").Count).IsEqualTo(0);
        await Assert.That(driver.GetKeyValueStore<string, string>("joined").Count).IsEqualTo(0);

        input.Pipe("k", "a");
        input.Pipe("k", null!);
        input.Pipe("k", "b");

        await Assert.That(driver.CreateOutputTopic("counts-out", s_text, s_long).ReadAll().Select(static r => r.Value).SequenceEqual([1L, 2L])).IsTrue();
        await Assert.That(driver.CreateOutputTopic("joined-out", s_text, s_text).ReadAll().Select(static r => r.Value).SequenceEqual(["a", "ab"])).IsTrue();

        // Two null values, each skipped by both aggregations.
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(4);
    }

    [Test]
    public async Task CountAndAggregate_SkipNullButKeepDefaultValueTypeValues()
    {
        var builder = new StreamsBuilder("app");
        IGroupedStream<string, long> grouped = builder.Stream("in", s_text, s_long).GroupByKey();
        grouped.Count("counts").ToStream().ToTopic("counts-out", s_text, s_long);
        grouped.Aggregate("totals", static () => 100L, static (_, value, total) => total + value + 1, s_long)
            .ToStream()
            .ToTopic("totals-out", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        ISerializer<byte[]?> bytes = Serializers.ByteArray!;
        TestInputTopic<string, byte[]?> input = driver.CreateInputTopic("in", s_text, bytes);
        input.Pipe("k", null);
        input.Pipe("k", new byte[8]); // the number 0

        await Assert.That(driver.CreateOutputTopic("counts-out", s_text, s_long).ReadAll().Select(static r => r.Value).SequenceEqual([1L])).IsTrue();
        await Assert.That(driver.CreateOutputTopic("totals-out", s_text, s_long).ReadAll().Select(static r => r.Value).SequenceEqual([101L])).IsTrue();
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(2);
    }

    [Test]
    public async Task WindowedCountAndAggregate_SkipNullReferenceValuesWithoutAdvancingStreamTime()
    {
        var builder = new StreamsBuilder("app");
        var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(10));
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, windows.Size);
        IWindowedStream<string, string> windowed = builder.Stream("in", s_text, s_text).GroupByKey().WindowedBy(windows);
        windowed.Count("counts").ToStream().ToTopic("counts-out", serde, s_long);
        windowed.Aggregate("joined", static () => "", static (_, value, joined) => joined + (value ?? "null"), s_text)
            .ToStream()
            .ToTopic("joined-out", serde, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", "a", timestamp: 1_000);
        input.Pipe("k", null!, timestamp: 2_000);
        input.Pipe("k", null!, timestamp: 50_000); // would close window [0, 10s) if it advanced stream time
        input.Pipe("k", "b", timestamp: 3_000);

        await Assert.That(driver.CreateOutputTopic("counts-out", serde, s_long).ReadAll().Select(static r => (r.Key.Start, r.Value)).SequenceEqual([(0L, 1L), (0L, 2L)])).IsTrue();
        await Assert.That(driver.CreateOutputTopic("joined-out", serde, s_text).ReadAll().Select(static r => (r.Key.Start, r.Value)).SequenceEqual([(0L, "a"), (0L, "ab")])).IsTrue();
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(4);
    }

    [Test]
    public async Task WindowedCountAndAggregate_SkipNullButKeepDefaultValueTypeValues()
    {
        var builder = new StreamsBuilder("app");
        var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(10));
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, windows.Size);
        IWindowedStream<string, long> windowed = builder.Stream("in", s_text, s_long).GroupByKey().WindowedBy(windows);
        windowed.Count("counts").ToStream().ToTopic("counts-out", serde, s_long);
        windowed.Aggregate("totals", static () => 100L, static (_, value, total) => total + value + 1, s_long)
            .ToStream()
            .ToTopic("totals-out", serde, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        ISerializer<byte[]?> bytes = Serializers.ByteArray!;
        TestInputTopic<string, byte[]?> input = driver.CreateInputTopic("in", s_text, bytes);
        input.Pipe("k", null, timestamp: 50_000);
        input.Pipe("k", new byte[8], timestamp: 1_000); // the number 0

        await Assert.That(driver.CreateOutputTopic("counts-out", serde, s_long).ReadAll().Select(static r => (r.Key.Start, r.Value)).SequenceEqual([(0L, 1L)])).IsTrue();
        await Assert.That(driver.CreateOutputTopic("totals-out", serde, s_long).ReadAll().Select(static r => (r.Key.Start, r.Value)).SequenceEqual([(0L, 101L)])).IsTrue();
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(2);
    }

    [Test]
    public async Task StreamTableJoin_UsesTheLatestTableValueAndHonoursTombstones()
    {
        var builder = new StreamsBuilder("app");
        ITable<string, string> customers = builder.Table("customers", "customers-store", s_text, s_text);
        IStream<string, long> orders = builder.Stream("orders", s_text, s_long);
        orders.Join(customers, static (amount, name) => $"{name}:{amount}").ToTopic("joined", s_text, s_text);
        orders.LeftJoin(customers, static (amount, name, found) => found ? $"{name}:{amount}" : $"?:{amount}")
            .ToTopic("left-joined", s_text, s_text);
        Topology topology = builder.Build();

        // The stream and the table share a subtopology and must be co-partitioned.
        await Assert.That(topology.Subtopologies.Count).IsEqualTo(1);
        StreamsGroupSubtopology group = topology.ToStreamsGroupTopology().Subtopologies[0];
        await Assert.That(group.SourceTopics).IsEquivalentTo(["customers", "orders"]);
        await Assert.That(group.CopartitionGroups.Count).IsEqualTo(2);
        await Assert.That(group.CopartitionGroups[0].SourceTopics.Order()).IsEquivalentTo(new short[] { 0, 1 });
        await Assert.That(group.StateChangelogTopics.Count).IsEqualTo(0);

        using var driver = new TopologyTestDriver(topology);
        TestInputTopic<string, string> customerInput = driver.CreateInputTopic("customers", s_text, s_text);
        TestInputTopic<string, long> orderInput = driver.CreateInputTopic("orders", s_text, s_long);
        TestOutputTopic<string, string> joined = driver.CreateOutputTopic("joined", s_text, s_text);
        TestOutputTopic<string, string> leftJoined = driver.CreateOutputTopic("left-joined", s_text, s_text);

        orderInput.Pipe("c1", 10);
        customerInput.Pipe("c1", "Ada");
        orderInput.Pipe("c1", 20);
        customerInput.Pipe("c1", "Grace");
        orderInput.Pipe("c1", 30);
        customerInput.Pipe("c1", null!);
        orderInput.Pipe("c1", 40);

        await Assert.That(joined.ReadAll().Select(static r => r.Value)).IsEquivalentTo(["Ada:20", "Grace:30"]);
        await Assert.That(leftJoined.ReadAll().Select(static r => r.Value))
            .IsEquivalentTo(["?:10", "Ada:20", "Grace:30", "?:40"]);
        await Assert.That(driver.GetKeyValueStore<string, string>("customers-store").Count).IsEqualTo(0);
    }

    [Test]
    public async Task TumblingWindow_ForwardsEveryUpdateAndDropsLateRecords()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("clicks", s_text, s_text)
            .GroupByKey()
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromSeconds(10)).WithGrace(TimeSpan.FromSeconds(5)))
            .Count("clicks-per-window")
            .ToStream()
            .ToTopic("out", WindowedSerde.Create(s_text, TimeSpan.FromSeconds(10)), s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("clicks", s_text, s_text);
        TestOutputTopic<Windowed<string>, long> output = driver.CreateOutputTopic("out", WindowedSerde.Create(s_text, TimeSpan.FromSeconds(10)), s_long);

        input.Pipe("u", "x", timestamp: 1_000);
        input.Pipe("u", "x", timestamp: 9_999);
        input.Pipe("u", "x", timestamp: 12_000);
        input.Pipe("u", "x", timestamp: 8_000);  // out of order, inside grace: window [0, 10s) closes at 15s
        input.Pipe("u", "x", timestamp: 15_000); // closes window [0, 10s)
        input.Pipe("u", "x", timestamp: 9_000);  // late

        IEnumerable<(long Start, long End, long Value)> results = output.ReadAll().Select(static r => (r.Key.Start, r.Key.End, r.Value));
        await Assert.That(results).IsEquivalentTo(
        [
            (0L, 10_000L, 1L),
            (0L, 10_000L, 2L),
            (10_000L, 20_000L, 1L),
            (0L, 10_000L, 3L),
            (10_000L, 20_000L, 2L)
        ]);
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(1, long.MaxValue)]
    [Arguments(2, long.MaxValue - 1)]
    public async Task WindowCount_OverflowingWindowEndPreservesOpenWindow(int sizeMs, long timestamp)
    {
        // With size 2 the record also belongs to an older window whose end fits.
        var windows = TimeWindows.Hopping(TimeSpan.FromMilliseconds(sizeMs), TimeSpan.FromMilliseconds(1));
        using TopologyTestDriver driver = CreateWindowCountDriver(windows);
        TestInputTopic<string, string> input = driver.CreateInputTopic("clicks", s_text, s_text);
        TestOutputTopic<Windowed<string>, long> output = driver.CreateOutputTopic("out", WindowedSerde.Create(s_text, windows.Size), s_long);

        input.Pipe("u", "x", timestamp: 0);
        input.Pipe("u", "x", timestamp);
        input.Pipe("u", "x", timestamp: 0);

        await Assert.That(output.ReadAll().Select(static r => (r.Key.Start, r.Value)))
            .IsEquivalentTo([(0L, 1L), (0L, 2L)]);
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(1)]
    [Arguments(7)]
    public async Task TumblingWindow_AcceptsWindowEndingAtMaxTimestamp(int sizeMs)
    {
        var windows = TimeWindows.Tumbling(TimeSpan.FromMilliseconds(sizeMs));
        using TopologyTestDriver driver = CreateWindowCountDriver(windows);
        driver.CreateInputTopic("clicks", s_text, s_text).Pipe("u", "x", timestamp: long.MaxValue - 1);

        Record<Windowed<string>, long> record = driver.CreateOutputTopic("out", WindowedSerde.Create(s_text, windows.Size), s_long).ReadAll().Single();
        await Assert.That((record.Key.Start, record.Key.End, record.Value)).IsEqualTo((long.MaxValue - sizeMs, long.MaxValue, 1L));
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(0);
    }

    private static TopologyTestDriver CreateWindowCountDriver(TimeWindows windows)
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("clicks", s_text, s_text)
            .GroupByKey()
            .WindowedBy(windows)
            .Count("clicks-per-window")
            .ToStream()
            .ToTopic("out", WindowedSerde.Create(s_text, windows.Size), s_long);
        return new TopologyTestDriver(builder.Build());
    }

    [Test]
    public async Task EmitOnClose_ForwardsEachWindowOnceWhenItCloses()
    {
        var builder = new StreamsBuilder("app");
        TimeWindows windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(10)).WithGrace(TimeSpan.FromSeconds(2)).EmitOnClose();
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, windows.Size);
        builder.Stream("clicks", s_text, s_text)
            .GroupByKey()
            .WindowedBy(windows)
            .Count("final-counts")
            .ToStream()
            .ToTopic("out", serde, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("clicks", s_text, s_text);
        TestOutputTopic<Windowed<string>, long> output = driver.CreateOutputTopic("out", serde, s_long);

        input.Pipe("a", "x", timestamp: 1_000);
        input.Pipe("b", "x", timestamp: 2_000);
        input.Pipe("a", "x", timestamp: 11_000);
        await Assert.That(output.Count).IsEqualTo(0);

        input.Pipe("a", "x", timestamp: 12_000); // stream time reaches 10s + 2s grace
        IReadOnlyList<Record<Windowed<string>, long>> closed = output.ReadAll();
        await Assert.That(closed.Select(static r => (r.Key.Key, r.Key.Start, r.Value)))
            .IsEquivalentTo([("a", 0L, 1L), ("b", 0L, 1L)]);
        await Assert.That(closed[0].Timestamp).IsEqualTo(9_999);

        // Four updates, the record of how far windows are closed, and a tombstone per closed entry.
        IReadOnlyList<Record<ReadOnlyMemory<byte>, long>> changelog =
            driver.CreateOutputTopic("app-final-counts-changelog", Serializers.RawBytes, s_long).ReadAll();
        byte[] closedThroughKey = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(closedThroughKey, long.MaxValue);

        await Assert.That(changelog.Count(record => record.Key.Span.SequenceEqual(closedThroughKey))).IsEqualTo(1);
        await Assert.That(changelog.Count).IsEqualTo(7);
        await Assert.That(changelog.Count(static record => record.IsValueNull)).IsEqualTo(2);
    }

    [Test]
    public async Task HoppingWindow_UpdatesEveryWindowThatContainsTheRecord()
    {
        var builder = new StreamsBuilder("app");
        var windows = TimeWindows.Hopping(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, windows.Size);
        builder.Stream("clicks", s_text, s_text)
            .GroupByKey()
            .WindowedBy(windows)
            .Count("hopping")
            .ToStream()
            .ToTopic("out", serde, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("clicks", s_text, s_text).Pipe("a", "x", timestamp: 7_000);

        IEnumerable<long> starts = driver.CreateOutputTopic("out", serde, s_long).ReadAll().Select(static r => r.Key.Start);
        await Assert.That(starts).IsEquivalentTo([5_000L, 0L]);
    }

    [Test]
    public async Task StatefulHandler_KeepsStatePerKey()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("events", s_text, s_text)
            .Process<long, string, string>(
                "dedupe",
                s_long,
                static (in Record<string, string> record, IValueState<long> lastSeen, IForwarder<string, string> output) =>
                {
                    if (lastSeen.TryGet(out long timestamp) && timestamp >= record.Timestamp)
                    {
                        return;
                    }

                    lastSeen.Set(record.Timestamp);
                    output.Forward(in record);
                })
            .ToTopic("deduped", s_text, s_text);
        Topology topology = builder.Build();
        await Assert.That(topology.Subtopologies[0].ChangelogTopics).IsEquivalentTo(["app-dedupe-changelog"]);

        using var driver = new TopologyTestDriver(topology);
        TestInputTopic<string, string> input = driver.CreateInputTopic("events", s_text, s_text);
        input.Pipe("a", "first", timestamp: 10);
        input.Pipe("a", "replayed", timestamp: 10);
        input.Pipe("b", "other", timestamp: 5);
        input.Pipe("a", "second", timestamp: 11);

        await Assert.That(driver.CreateOutputTopic("deduped", s_text, s_text).ReadAll().Select(static r => r.Value))
            .IsEquivalentTo(["first", "other", "second"]);
        await Assert.That(driver.GetKeyValueStore<string, long>("dedupe").TryGet("a", out long last)).IsTrue();
        await Assert.That(last).IsEqualTo(11);
    }

    [Test]
    public async Task StatefulHandler_CountsSkippedNullKeys()
    {
        var builder = new StreamsBuilder("app");
        int calls = 0;
        builder.Stream("events", s_text, s_text)
            .Process<long, string, string>(
                "tracked",
                s_long,
                (in Record<string, string> record, IValueState<long> state, IForwarder<string, string> output) => calls++);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("events", s_text, s_text);
        input.Pipe(null!, "skipped");

        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(1);

        input.Pipe("key", "handled");

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(1);
    }

    [Test]
    public async Task Processor_UsesOnlyTheStoresItDeclared()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("events", s_text, s_long)
            .Process("running-total", static () => new RunningTotal(), Stores.KeyValue("totals", s_text, s_long))
            .ToTopic("out", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, long> input = driver.CreateInputTopic("events", s_text, s_long);
        input.Pipe("a", 2);
        input.Pipe("a", 3);

        await Assert.That(driver.CreateOutputTopic("out", s_text, s_long).ReadAll().Select(static r => r.Value))
            .IsEquivalentTo([2L, 5L]);

        var undeclared = new StreamsBuilder("app");
        undeclared.Stream("events", s_text, s_long)
            .Process("running-total", static () => new RunningTotal())
            .ToTopic("out", s_text, s_long);
        await Assert.That(() => new TopologyTestDriver(undeclared.Build())).Throws<StreamsException>();
    }

    [Test]
    public async Task Process_AcceptsOneStoreWithTheProcessorName()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("events", s_text, s_long)
            .Process("totals", static () => new RunningTotal(), Stores.KeyValue("totals", s_text, s_long))
            .ToTopic("out", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, long> input = driver.CreateInputTopic("events", s_text, s_long);
        input.Pipe("a", 2);
        input.Pipe("a", 3);

        await Assert.That(driver.CreateOutputTopic("out", s_text, s_long).ReadAll().Select(static r => r.Value))
            .IsEquivalentTo([2L, 5L]);
    }

    [Test]
    [Arguments("totals")]
    [Arguments("running-total")]
    public async Task Process_RejectsTwoStoresWithTheSameName(string processorName)
    {
        IStream<string, long> stream = new StreamsBuilder("app").Stream("events", s_text, s_long);

        await Assert.That(() => stream.Process(
                processorName,
                static () => new RunningTotal(),
                Stores.KeyValue("totals", s_text, s_long),
                Stores.KeyValue("totals", s_text, s_long)))
            .Throws<TopologyException>()
            .WithMessageContaining("The name 'totals' is used more than once.");
    }

    [Test]
    public async Task ErrorHandler_DecidesBetweenFailContinueAndDeadLetter()
    {
        static Topology Build(Func<ProcessingError, ErrorResponse>? handler)
        {
            var builder = new StreamsBuilder("app");
            if (handler is not null)
            {
                builder.OnError(handler);
            }

            builder.Stream("numbers", s_text, s_text)
                .Select(static (_, value) => long.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
                .ToTopic("parsed", s_text, s_long);
            return builder.Build();
        }

        using (var failing = new TopologyTestDriver(Build(null)))
        {
            TestInputTopic<string, string> input = failing.CreateInputTopic("numbers", s_text, s_text);
            StreamsException? thrown = await Assert.That(() => input.Pipe("k", "nope")).Throws<StreamsException>();
            await Assert.That(thrown!.InnerException).IsTypeOf<FormatException>();
        }

        ProcessingError seen = default;
        using (var skipping = new TopologyTestDriver(Build(error =>
        {
            seen = error;
            return ErrorResponse.Continue;
        })))
        {
            TestInputTopic<string, string> input = skipping.CreateInputTopic("numbers", s_text, s_text);
            input.Pipe("k", "1");
            input.Pipe("k", "nope");
            input.Pipe("k", "3");
            await Assert.That(skipping.CreateOutputTopic("parsed", s_text, s_long).ReadAll().Select(static r => r.Value))
                .IsEquivalentTo([1L, 3L]);
            await Assert.That((seen.Topic, seen.Partition, seen.Offset)).IsEqualTo(("numbers", 0, 1L));
        }

        using var deadLettering = new TopologyTestDriver(Build(static _ => ErrorResponse.DeadLetter("numbers-dlq")));
        deadLettering.CreateInputTopic("numbers", s_text, s_text).Pipe("k", "nope", timestamp: 42);
        IReadOnlyList<Record<string, string>> dead = deadLettering.CreateOutputTopic("numbers-dlq", s_text, s_text).ReadAll();
        await Assert.That(dead.Count).IsEqualTo(1);
        await Assert.That((dead[0].Key, dead[0].Value, dead[0].Timestamp)).IsEqualTo(("k", "nope", 42L));
    }

    [Test]
    public async Task Pipe_AfterAFailureDiscardsTheRecordsStillQueued()
    {
        using var driver = new TopologyTestDriver(BuildFailingWordCount(new StreamsBuilder("app")));
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", Serializers.String, Serializers.String);
        TestOutputTopic<string, long> output = driver.CreateOutputTopic("out", Serializers.String, Serializers.Int64);

        await Assert.That(() => input.Pipe("k", "before bad after")).Throws<StreamsException>();
        input.Pipe("k", "next");

        IReadOnlyKeyValueStore<string, long> store = driver.GetKeyValueStore<string, long>("counts");
        await Assert.That(store.TryGet("before", out _)).IsTrue();
        await Assert.That(store.TryGet("after", out _)).IsFalse();
        await Assert.That(store.TryGet("next", out _)).IsTrue();
        await Assert.That(output.ReadAll().Select(static record => record.Key)).IsEquivalentTo(["before", "next"]);
    }

    [Test]
    public async Task Pipe_WhenTheHandlerSkipsAFailureProcessesTheRecordsStillQueued()
    {
        var builder = new StreamsBuilder("app");
        builder.OnError(static _ => ErrorResponse.Continue);
        using var driver = new TopologyTestDriver(BuildFailingWordCount(builder));
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", Serializers.String, Serializers.String);
        TestOutputTopic<string, long> output = driver.CreateOutputTopic("out", Serializers.String, Serializers.Int64);

        input.Pipe("k", "before bad after");

        IReadOnlyKeyValueStore<string, long> store = driver.GetKeyValueStore<string, long>("counts");
        await Assert.That(store.TryGet("bad", out _)).IsFalse();
        await Assert.That(output.ReadAll().Select(static record => record.Key)).IsEquivalentTo(["before", "after"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeadLetter_WritesTheConsumedHeadersAfterAProcessorChangedThem(bool repartition)
    {
        var builder = new StreamsBuilder("app");
        builder.OnError(static _ => ErrorResponse.DeadLetter("dead"));
        IStream<string, string> source = builder.Stream("in", s_text, s_text);
        if (repartition)
        {
            source = source.Repartition("by-key", s_text, s_text);
        }

        source
            .Process<string, string, string>("edit", s_text,
                static (in Record<string, string> record, IValueState<string> _, IForwarder<string, string> output) =>
                {
                    record.Headers!.Remove("removed").Add("added", "new");
                    output.Forward(in record);
                })
            .Select(static (_, value) => value == "bad" ? throw new FormatException() : value)
            .ToTopic("out", s_text, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        Headers headers = new Headers()
            .Add("kept", "1")
            .Add("removed", "2")
            .Add("kept", (byte[]?)null)
            .Add("removed", Array.Empty<byte>());
        (string, string?)[] consumed = [("kept", "1"), ("removed", "2"), ("kept", null), ("removed", "")];
        input.Pipe("k", "bad", timestamp: 42, headers);
        input.Pipe("k", "good", timestamp: 43, headers);

        Record<string, string> dead = driver.CreateOutputTopic("dead", s_text, s_text).ReadAll().Single();
        await Assert.That((dead.Key, dead.Value, dead.Timestamp)).IsEqualTo(("k", "bad", 42L));
        await Assert.That(Describe(dead.Headers!)).IsEquivalentTo(consumed, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // The change reaches later steps, but not the headers the caller passed in.
        Record<string, string> output = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(Describe(output.Headers!)).IsEquivalentTo(
            [("kept", "1"), ("kept", null), ("added", "new")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Describe(headers)).IsEquivalentTo(consumed, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        static (string, string?)[] Describe(Headers headers)
        {
            return headers.Select(static h => (h.Key, h.GetValueAsString())).ToArray();
        }
    }

    [Test]
    public async Task OutputHeadersEditedWhileProcessing_DoNotChangeTheRecordReadDownstream()
    {
        TestOutputTopic<string, string>? middle = null;
        var builder = new StreamsBuilder("app");
        IStream<string, string> source = builder.Stream("in", s_text, s_text);
        source.ToTopic("middle", s_text, s_text);
        source
            .Select((_, value) =>
            {
                // "middle" has been written here, but its subtopology has not processed the record yet.
                if (!middle!.TryRead(out Record<string, string> written))
                {
                    throw new InvalidOperationException("The record was not written to the middle topic.");
                }

                written.Headers!.Remove("original").Add("edited", "2");
                return value;
            })
            .ToTopic("other", s_text, s_text);
        builder.Stream("middle", s_text, s_text).ToTopic("out", s_text, s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        middle = driver.CreateOutputTopic("middle", s_text, s_text);
        driver.CreateInputTopic("in", s_text, s_text).Pipe("k", "v", headers: new Headers().Add("original", "1"));

        Record<string, string> output = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(output.Headers!.Select(static h => (h.Key, h.GetValueAsString())))
            .IsEquivalentTo([("original", (string?)"1")]);
    }

    [Test]
    public async Task Build_RejectsTopologiesThatCannotRun()
    {
        await Assert.That(() => new StreamsBuilder("bad name")).Throws<TopologyException>();
        await Assert.That(() => new StreamsBuilder("..")).Throws<TopologyException>();
        await Assert.That(() => new StreamsBuilder("app").Table("t", ".", s_text, s_text)).Throws<TopologyException>();
        await Assert.That(() => new StreamsBuilder("app").Table("t", "..", s_text, s_text)).Throws<TopologyException>();
        await Assert.That(() => new StreamsBuilder("app").Build()).Throws<TopologyException>();

        var duplicateTopic = new StreamsBuilder("app");
        duplicateTopic.Stream("t", s_text, s_text);
        await Assert.That(() => duplicateTopic.Table("t", "store", s_text, s_text)).Throws<TopologyException>();

        var duplicateName = new StreamsBuilder("app");
        IStream<string, string> stream = duplicateName.Stream("t", s_text, s_text);
        stream.GroupByKey().Count("counts");
        await Assert.That(() => stream.GroupByKey().Count("counts")).Throws<TopologyException>();

        // After the key changes, records are not partitioned by it until they are repartitioned.
        IStream<string, string> rekeyed = new StreamsBuilder("app").Stream("t", s_text, s_text).SelectKey(static (_, value) => value);
        await Assert.That(() => rekeyed.GroupByKey()).Throws<TopologyException>();
        IStream<string, string> repartitioned = rekeyed.Repartition("by-value", s_text, s_text);
        await Assert.That(repartitioned.GroupByKey()).IsNotNull();

        var windowedBuilder = new StreamsBuilder("app");
        ITable<Windowed<string>, long> windowed = windowedBuilder.Stream("t", s_text, s_text)
            .GroupByKey()
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromSeconds(1)))
            .Count("windowed");
        await Assert.That(() => windowed.ToStream().Join(windowed, static (count, _) => count)).Throws<TopologyException>();

        var built = new StreamsBuilder("app");
        IStream<string, string> source = built.Stream("t", s_text, s_text);
        source.ToTopic("out", s_text, s_text);
        built.Build();
        await Assert.That(() => source.Where(static (_, _) => true)).Throws<TopologyException>();
    }

    [Test]
    [Arguments("table", true)]
    [Arguments("table", false)]
    [Arguments("count", true)]
    [Arguments("aggregate", true)]
    [Arguments("aggregate", false)]
    [Arguments("reduce", true)]
    [Arguments("reduce", false)]
    [Arguments("group-by", true)]
    [Arguments("windowed-count", true)]
    [Arguments("windowed-aggregate", true)]
    [Arguments("windowed-aggregate", false)]
    [Arguments("process-store", true)]
    [Arguments("process-store", false)]
    [Arguments("process-state", true)]
    [Arguments("process-state", false)]
    public async Task StateStore_RejectsASerdeThatWritesHeaders(string operation, bool writesKeyHeader)
    {
        ISerde<string> writer = Serde.Create(new HeaderWritingSerializer("id"), s_text);
        ISerde<string> keySerde = writesKeyHeader ? writer : s_text;
        ISerde<string> valueSerde = writesKeyHeader ? s_text : writer;

        TopologyException? exception = await Assert.That(() => DeclareStore(operation, keySerde, valueSerde))
            .Throws<TopologyException>();

        await Assert.That(exception!.Message).Contains("'state'");
        await Assert.That(exception.Message).Contains(writesKeyHeader ? "key serde" : "value serde");
        await Assert.That(exception.Message).Contains("SchemaIdSerializerStrategy.Prefix");

        // The same declaration is valid with serdes that write only the payload.
        DeclareStore(operation, s_text, s_text);
    }

    [Test]
    public async Task RepartitionTopics_AcceptASerdeThatWritesHeaders()
    {
        var writer = new HeaderWritingSerde();
        var builder = new StreamsBuilder("app");
        IStream<string, string> source = builder.Stream("in", s_text, s_text);
        source.Repartition("again", writer, writer).ToTopic("out", s_text, s_text);

        // The value serde of GroupBy is only used for the repartition topic, not for the store.
        source.GroupBy(static (key, _) => key, s_text, writer).Count("counts");

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", s_text, s_text).Pipe("k", "v");

        Record<string, string> record = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(record.Headers!.GetFirstAsString("key")).IsEqualTo("k");
        await Assert.That(record.Headers!.GetFirstAsString("value")).IsEqualTo("v");
        await Assert.That(driver.GetKeyValueStore<string, long>("counts").TryGet("k", out long count)).IsTrue();
        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task Table_ReadsHeaderFramedRecordsWithAPrefixSerializer()
    {
        const string Schema = """{"type":"integer"}""";
        using var registry = new MockSchemaRegistryClient();
        await using var headerSerializer = new JsonSchemaRegistrySerializer<int>(
            registry,
            Schema,
            (JsonSerializerOptions?)null,
            new JsonSchemaSerializerConfig { SchemaIdStrategy = SchemaIdSerializerStrategy.Header });
        await using var prefixSerializer = new JsonSchemaRegistrySerializer<int>(registry, Schema);
        await using var deserializer = new JsonSchemaRegistryDeserializer<int>(registry);
        ISerde<int> topicSerde = Serde.Create(headerSerializer, deserializer);
        ISerde<int> storeSerde = Serde.Create(prefixSerializer, deserializer);

        var rejected = new StreamsBuilder("app");
        await Assert.That(() => rejected.Table("in", "numbers", s_text, topicSerde)).Throws<TopologyException>();

        var builder = new StreamsBuilder("app");
        builder.Table("in", "numbers", s_text, storeSerde).ToStream().ToTopic("out", s_text, topicSerde);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", s_text, topicSerde).Pipe("k", 42);

        await Assert.That(driver.GetKeyValueStore<string, int>("numbers").TryGet("k", out int stored)).IsTrue();
        await Assert.That(stored).IsEqualTo(42);

        // The record is framed by its header: the payload has no schema ID prefix.
        Record<string, string> output = driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single();
        await Assert.That(output.Value).IsEqualTo("42");
    }

    [Test]
    public async Task OnError_AfterBuildIsRejected()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_long).ToTopic("out", s_text, s_long);
        builder.Build();

        await Assert.That(() => builder.OnError(static _ => ErrorResponse.Continue))
            .Throws<TopologyException>()
            .WithMessage("The topology is already built.");
    }

    [Test]
    public async Task ToStreamsGroupTopology_DescribesInternalTopicsAndTheProcessingGraph()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("clicks", s_text, s_text)
            .GroupBy(static (_, page) => page, s_text, s_text)
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromMinutes(1)).WithGrace(TimeSpan.FromSeconds(30)))
            .Count("per-page")
            .ToStream()
            .ToTopic("out", WindowedSerde.Create(s_text, TimeSpan.FromMinutes(1)), s_long);
        Topology topology = builder.Build();
        var group = topology.ToStreamsGroupTopology();

        await Assert.That(group.Subtopologies.Select(static s => s.SubtopologyId)).IsEquivalentTo(["0", "1"]);
        await Assert.That(group.Subtopologies[0].SourceTopics).IsEquivalentTo(["clicks"]);
        await Assert.That(group.Subtopologies[0].RepartitionSinkTopics).IsEquivalentTo(["app-per-page-repartition"]);

        StreamsGroupTopicInfo repartition = group.Subtopologies[1].RepartitionSourceTopics.Single();
        await Assert.That(repartition.Name).IsEqualTo("app-per-page-repartition");
        await Assert.That(repartition.TopicConfigs.Select(static c => (c.Key, c.Value)))
            .IsEquivalentTo([("cleanup.policy", "delete"), ("retention.ms", "-1")]);

        StreamsGroupTopicInfo changelog = group.Subtopologies[1].StateChangelogTopics.Single();
        await Assert.That(changelog.Name).IsEqualTo("app-per-page-changelog");
        await Assert.That(changelog.TopicConfigs.Select(static c => (c.Key, c.Value)))
            .IsEquivalentTo([("cleanup.policy", "compact"), ("retention.ms", "86490000")]);

        // A group that an earlier version created accepts only the settings it was created with.
        await Assert.That(topology.HasWindowStores).IsTrue();
        StreamsGroupSubtopology earlier = topology.ToStreamsGroupTopology(earlierWindowChangelogs: true).Subtopologies[1];
        await Assert.That(earlier.StateChangelogTopics.Single().TopicConfigs.Select(static c => (c.Key, c.Value)))
            .IsEquivalentTo([("cleanup.policy", "compact,delete"), ("retention.ms", "86490000")]);
        await Assert.That(earlier.RepartitionSourceTopics.Single().TopicConfigs.Select(static c => (c.Key, c.Value)))
            .IsEquivalentTo([("cleanup.policy", "delete"), ("retention.ms", "-1")]);

        IReadOnlyList<Dekaf.Admin.StreamsGroupTopologyNode> graph = group.Description!.Subtopologies[1].Nodes;
        await Assert.That(graph.Single(static n => n.Name == "per-page").Stores).IsEquivalentTo(["per-page"]);
        await Assert.That(graph[^1].SinkTopic).IsEqualTo("out");
        await Assert.That(topology.Describe()).Contains("Processor per-page (stores: per-page) --> ");
    }

    [Test]
    public async Task WithInternalTopicConfig_IsAddedToEveryInternalTopicInNameOrder()
    {
        var builder = new StreamsBuilder("app");
        builder.WithInternalTopicConfig("segment.ms", "1")
            .WithInternalTopicConfig("message.timestamp.after.max.ms", "5")
            .WithInternalTopicConfig("segment.ms", "2");
        builder.Stream("in", s_text, s_text)
            .GroupBy(static (_, value) => value, s_text, s_text)
            .Count("counts");
        Topology topology = builder.Build();
        StreamsGroupSubtopology subtopology = topology.ToStreamsGroupTopology().Subtopologies[1];

        await Assert.That(topology.HasWindowStores).IsFalse();
        await Assert.That(subtopology.RepartitionSourceTopics.Single().TopicConfigs.Select(static c => $"{c.Key}={c.Value}"))
            .IsEquivalentTo(
                ["cleanup.policy=delete", "retention.ms=-1", "message.timestamp.after.max.ms=5", "segment.ms=2"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(subtopology.StateChangelogTopics.Single().TopicConfigs.Select(static c => $"{c.Key}={c.Value}"))
            .IsEquivalentTo(
                ["cleanup.policy=compact", "message.timestamp.after.max.ms=5", "segment.ms=2"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(() => builder.WithInternalTopicConfig("segment.ms", "3")).Throws<TopologyException>();
    }

    [Test]
    [Arguments("cleanup.policy")]
    [Arguments("retention.ms")]
    [Arguments("retention.bytes")]
    public async Task WithInternalTopicConfig_RejectsSettingsThatDeleteRecords(string name)
    {
        await Assert.That(() => new StreamsBuilder("app").WithInternalTopicConfig(name, "1")).Throws<TopologyException>();
    }

    [Test]
    public async Task WithGrace_RejectsNegativeTicksAndAcceptsZeroAndOneMillisecond()
    {
        var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(1));
        var oneMillisecond = TimeSpan.FromMilliseconds(1);

        await Assert.That(() => windows.WithGrace(TimeSpan.FromTicks(-1))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(windows.WithGrace(TimeSpan.Zero).Grace).IsEqualTo(TimeSpan.Zero);
        await Assert.That(windows.WithGrace(oneMillisecond).Grace).IsEqualTo(oneMillisecond);
    }

    [Test]
    [Arguments(-1L)]
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    public async Task WindowedSerde_RejectsSizesBelowOneMillisecond(long ticks)
    {
        await Assert.That(() => WindowedSerde.Create(s_text, TimeSpan.FromTicks(ticks))).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WindowedSerde_WritesTheKeyThenTheBigEndianWindowStart()
    {
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, TimeSpan.FromMilliseconds(1));
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var context = new SerializationContext { Topic = "t", Component = SerializationComponent.Key };
        serde.Serialize(new Windowed<string>("ab", 258, 259), ref buffer, context);

        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { (byte)'a', (byte)'b', 0, 0, 0, 0, 0, 0, 1, 2 });
        await Assert.That(serde.Deserialize(buffer.WrittenMemory, context)).IsEqualTo(new Windowed<string>("ab", 258, 259));
        await Assert.That(() => serde.Deserialize(new byte[3], context)).Throws<StreamsException>();
    }

    [Test]
    public async Task WindowedSerde_DeserializesTheLargestRepresentableWindowEnd()
    {
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, TimeSpan.FromMilliseconds(1));
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, long.MaxValue - 1);

        Windowed<string> window = serde.Deserialize(bytes, default);

        await Assert.That(window).IsEqualTo(new Windowed<string>(string.Empty, long.MaxValue - 1, long.MaxValue));
    }

    [Test]
    public async Task WindowedSerde_RejectsAnUnrepresentableWindowEnd()
    {
        ISerde<Windowed<string>> serde = WindowedSerde.Create(s_text, TimeSpan.FromMilliseconds(1));
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, long.MaxValue);

        await Assert.That(() => serde.Deserialize(bytes, default)).Throws<StreamsException>();
    }

    [Test]
    public async Task NullKeysAndValues_StayNullForValueTypes()
    {
        var builder = new StreamsBuilder("app");
        IStream<long, long> numbers = builder.Stream("numbers", s_long, s_long);
        numbers.ToTopic("copy", s_long, s_long);
        numbers.GroupByKey().Count("counts");
        builder.Table("balances", "balances-store", s_text, s_long).ToStream().ToTopic("balance-changes", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        ISerializer<byte[]?> bytes = Serializers.ByteArray!;
        TestInputTopic<byte[]?, byte[]?> raw = driver.CreateInputTopic("numbers", bytes, bytes);
        raw.Pipe(null, new byte[8]);
        raw.Pipe(new byte[8], null);

        // A null key or value read as long is not 0: it is not counted, and it is written back as null.
        await Assert.That(driver.GetKeyValueStore<long, long>("counts").Count).IsEqualTo(0);
        await Assert.That(driver.DroppedRecordCount).IsEqualTo(2);
        IReadOnlyList<Record<long, long>> copies = driver.CreateOutputTopic("copy", s_long, s_long).ReadAll();
        await Assert.That(copies[0].IsKeyNull).IsTrue();
        await Assert.That(copies[0].IsValueNull).IsFalse();
        await Assert.That(copies[1].IsKeyNull).IsFalse();
        await Assert.That(copies[1].IsValueNull).IsTrue();

        // A tombstone on a table of longs deletes the key and is forwarded as a tombstone, not as 0.
        TestInputTopic<string, byte[]?> balances = driver.CreateInputTopic("balances", s_text, bytes);
        balances.Pipe("a", new byte[8]);
        balances.Pipe("a", null);
        IReadOnlyList<Record<string, long>> changes = driver.CreateOutputTopic("balance-changes", s_text, s_long).ReadAll();
        await Assert.That(changes[0].IsValueNull).IsFalse();
        await Assert.That(changes[1].IsValueNull).IsTrue();
        await Assert.That(driver.GetKeyValueStore<string, long>("balances-store").Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmitOnClose_AFailingResultDoesNotDiscardTheOthers()
    {
        var builder = new StreamsBuilder("app");
        builder.OnError(static _ => ErrorResponse.Continue);
        TimeWindows windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(10)).EmitOnClose();
        builder.Stream("clicks", s_text, s_text)
            .GroupByKey()
            .WindowedBy(windows)
            .Count("final")
            .ToStream()
            .Select(static (key, count) => key.Key == "bad" ? throw new InvalidOperationException("bad") : count)
            .SelectKey(static (key, _) => key.Key)
            .ToTopic("out", s_text, s_long);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("clicks", s_text, s_text);
        foreach (string key in new[] { "a", "bad", "b", "c" })
        {
            input.Pipe(key, "x", timestamp: 1_000);
        }

        // Closing the window fails on "bad". The record that closed it is skipped; the other results of the
        // window are still in the store and are emitted by the next record.
        input.Pipe("z", "x", timestamp: 10_000);
        input.Pipe("z", "x", timestamp: 10_001);

        string[] emitted = driver.CreateOutputTopic("out", s_text, s_long).ReadAll().Select(static r => r.Key).ToArray();
        await Assert.That(emitted.Order()).IsEquivalentTo(["a", "b", "c"]);
    }

    [Test]
    public async Task Stores_GiveValueSerdesTheKeyBytesAndTheTopicTheyAreRestoredFrom()
    {
        var serde = new RecordingSerde();
        var builder = new StreamsBuilder("app");
        ITable<string, string> table = builder.Table("customers", "customers-store", s_text, serde);
        builder.Stream("orders", s_text, s_text)
            .Join(table, static (order, customer) => $"{customer}:{order}")
            .ToTopic("out", s_text, s_text);
        builder.Stream("events", s_text, s_text)
            .GroupByKey()
            .Aggregate("latest", static () => "", static (_, value, _) => value, serde);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("customers", s_text, s_text).Pipe("c1", "Ada");
        driver.CreateInputTopic("orders", s_text, s_text).Pipe("c1", "o1");
        TestInputTopic<string, string> events = driver.CreateInputTopic("events", s_text, s_text);
        events.Pipe("e1", "first");
        events.Pipe("e1", "second");

        // The table is restored from its source topic, so its serdes work in that topic's context.
        await Assert.That(serde.Topics).Contains("customers");
        await Assert.That(serde.Topics).Contains("app-latest-changelog");
        await Assert.That(serde.Topics).DoesNotContain("customers-store");

        // Reads from a store pass the key bytes, as a read from the source does.
        await Assert.That(serde.ReadKeys).Contains("c1");
        await Assert.That(serde.ReadKeys).Contains("e1");
        await Assert.That(serde.ReadKeys).DoesNotContain("");
    }

    [Test]
    public async Task Merge_RequiresItsSourceTopicsToBeCopartitioned()
    {
        var builder = new StreamsBuilder("app");
        IStream<string, string> first = builder.Stream("first", s_text, s_text);
        IStream<string, string> second = builder.Stream("second", s_text, s_text);
        first.Merge(second).GroupByKey().Count("merged-counts");

        // Without this the same key could sit in different tasks and be counted twice over.
        StreamsGroupCopartitionGroup group = builder.Build().ToStreamsGroupTopology().Subtopologies.Single().CopartitionGroups.Single();
        await Assert.That(group.SourceTopics.Order()).IsEquivalentTo(new short[] { 0, 1 });

        // Branching a stream and merging it back reads one topic, which needs no constraint.
        var branched = new StreamsBuilder("app");
        IStream<string, string> source = branched.Stream("only", s_text, s_text);
        source.Where(static (_, value) => value.Length > 1).Merge(source.Where(static (_, value) => value.Length <= 1))
            .ToTopic("out", s_text, s_text);
        await Assert.That(branched.Build().ToStreamsGroupTopology().Subtopologies.Single().CopartitionGroups).IsEmpty();
    }

    [Test]
    public async Task HandlesFromAnotherBuilder_AreRejected()
    {
        var one = new StreamsBuilder("one");
        var other = new StreamsBuilder("other");
        IStream<string, string> stream = one.Stream("a", s_text, s_text);
        IStream<string, string> foreignStream = other.Stream("b", s_text, s_text);
        ITable<string, string> foreignTable = other.Table("c", "store", s_text, s_text);

        await Assert.That(() => stream.Merge(foreignStream)).Throws<TopologyException>();
        await Assert.That(() => stream.Join(foreignTable, static (left, right) => left + right)).Throws<TopologyException>();
    }

    /// <summary>Counts words through a repartition topic and fails on the word "bad".</summary>
    private static Topology BuildFailingWordCount(StreamsBuilder builder)
    {
        builder.Stream("in", Serializers.String, Serializers.String)
            .SelectMany<string>(static (key, text, words) =>
            {
                foreach (string word in text.Split(' '))
                {
                    words.Add(word);
                }
            })
            .GroupBy(static (key, word) => word, Serializers.String, Serializers.String)
            .Aggregate(
                "counts",
                static () => 0L,
                static (key, word, count) => word == "bad" ? throw new FormatException() : count + 1,
                Serializers.Int64)
            .ToStream()
            .ToTopic("out", Serializers.String, Serializers.Int64);

        return builder.Build();
    }

    private static void DeclareStore(string operation, ISerde<string> keySerde, ISerde<string> valueSerde)
    {
        var builder = new StreamsBuilder("app");
        if (operation == "table")
        {
            builder.Table("in", "state", keySerde, valueSerde);
            return;
        }

        IStream<string, string> stream = builder.Stream("in", keySerde, s_text);
        var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(1));
        switch (operation)
        {
            case "count":
                stream.GroupByKey().Count("state");
                break;
            case "aggregate":
                stream.GroupByKey().Aggregate("state", static () => "", static (_, value, _) => value, valueSerde);
                break;
            case "reduce":
                stream.GroupByKey().Reduce("state", static (_, value) => value, valueSerde);
                break;
            case "group-by":
                stream.GroupBy(static (_, value) => value, keySerde, s_text).Count("state");
                break;
            case "windowed-count":
                stream.GroupByKey().WindowedBy(windows).Count("state");
                break;
            case "windowed-aggregate":
                stream.GroupByKey().WindowedBy(windows)
                    .Aggregate("state", static () => "", static (_, value, _) => value, valueSerde);
                break;
            case "process-store":
                stream.Process<string, string>(
                    "processor",
                    static () => throw new NotSupportedException(),
                    Stores.KeyValue("state", keySerde, valueSerde));
                break;
            case "process-state":
                stream.Process<string, string, string>("state", valueSerde, static (in _, _, _) =>
                {
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    private sealed class HeaderWritingSerializer(string headerName) : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            (context.Headers ?? throw new InvalidOperationException("Missing input headers.")).Add(headerName, value);
            s_text.Serialize(value, ref destination, context);
        }
    }

    private sealed class HeaderWritingSerde : ISerde<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            Headers headers = context.Headers ?? throw new InvalidOperationException("Missing sink headers");
            headers.Add(context.Component == SerializationComponent.Key ? "key" : "value", value);
            s_text.Serialize(value, ref destination, context);
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return s_text.Deserialize(data, context);
        }
    }

    private sealed class RecordingSerde : ISerde<string>
    {
        public HashSet<string> Topics
        {
            get;
        } = [];

        public HashSet<string> ReadKeys
        {
            get;
        } = [];

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            Topics.Add(context.Topic);
            Serializers.String.Serialize(value, ref destination, context);
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            Topics.Add(context.Topic);
            ReadKeys.Add(System.Text.Encoding.UTF8.GetString(context.KeyData.Span));
            return Serializers.String.Deserialize(data, context);
        }
    }

    private sealed class RunningTotal : IProcessor<string, long, string, long>
    {
        private IProcessorContext<string, long> _context = null!;
        private IKeyValueStore<string, long> _totals = null!;

        public void Init(IProcessorContext<string, long> context)
        {
            _context = context;
            _totals = context.GetKeyValueStore<string, long>("totals");
        }

        public void Process(in Record<string, long> record)
        {
            _totals.TryGet(record.Key, out long total);
            total += record.Value;
            _totals.Put(record.Key, total);
            _context.Forward(record.WithValue(total));
        }
    }
}
