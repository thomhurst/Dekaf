using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;
using Dekaf.Streams;
using Dekaf.Streams.Internal;
using Dekaf.Streams.Testing;
using Dekaf.Tests.Unit.SchemaRegistry;
using ErrorResponse = Dekaf.Streams.ErrorResponse;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsSerdePreparationTests
{
    private static readonly ISerde<string> s_text = Serializers.String;

    [Test]
    public async Task ToTopic_PreparesASerializerThatUsesTopicAssociations()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "out", "governed");
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text)
            .Select(static (_, text) => text.Length)
            .ToTopic("out", s_text, serializer);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        TestOutputTopic<string, byte[]> output = driver.CreateOutputTopic("out", s_text, Serializers.ByteArray);
        input.Pipe("k", "abc");
        input.Pipe("k", "abcd");

        IReadOnlyList<Record<string, byte[]>> records = output.ReadAll();
        await Assert.That(records.Select(static r => BinaryPrimitives.ReadInt32BigEndian(r.Value.AsSpan(5))))
            .IsEquivalentTo([3, 4], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(client.AssociationLookupCallCount).IsEqualTo(1);
        await Assert.That(await client.GetAllSubjectsAsync()).Contains("governed");
    }

    [Test]
    public async Task StateStore_PreparesASerializerThatUsesTopicAssociations()
    {
        using var client = new MockSchemaRegistryClient();
        await AssociateAsync(client, "app-totals-changelog", "governed-state");
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);
        await using SchemaRegistryDeserializer<int> deserializer = SchemaRegistryDeserializer.Create(
            client,
            static (ReadOnlyMemory<byte> data, Schema _) => BinaryPrimitives.ReadInt32BigEndian(data.Span),
            new SchemaRegistryDeserializerConfig());
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text)
            .GroupByKey()
            .Aggregate("totals", static () => 0, static (_, text, total) => total + text.Length, Serde.Create(serializer, deserializer));

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", "abc");
        input.Pipe("k", "abcd");

        await Assert.That(driver.GetKeyValueStore<string, int>("totals").TryGet("k", out int total)).IsTrue();
        await Assert.That(total).IsEqualTo(7);
        await Assert.That(await client.GetAllSubjectsAsync()).Contains("governed-state");
    }

    [Test]
    public async Task EveryTopicAndStore_PreparesItsSerdes()
    {
        var serde = new PreparedSerde();
        var builder = new StreamsBuilder("app");
        ITable<string, string> table = builder.Table("names", "names-store", serde, serde);
        builder.Stream("in", serde, serde)
            .GroupBy(static (key, _) => key, serde, serde)
            .Reduce("latest", static (_, value) => value, serde)
            .ToStream()
            .Join(table, static (value, name) => $"{name}:{value}")
            .ToTopic("out", serde, serde);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("names", serde, serde).Pipe("k", "name");
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", serde, serde);
        input.Pipe("k", "first");
        input.Pipe("k", "second");

        // Another instance has to prepare its own reads.
        TestOutputTopic<string, string> output = driver.CreateOutputTopic("out", new PreparedSerde(), new PreparedSerde());
        await Assert.That(output.ReadAll().Select(static r => r.Value))
            .IsEquivalentTo(["name:first", "name:second"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        string[] topics = ["in", "names", "app-latest-repartition", "app-latest-changelog", "out"];
        await Assert.That(serde.Prepared.Where(static p => p.Write).Select(static p => p.Topic).Distinct()).IsEquivalentTo(topics);

        // Every topic and component is prepared once for writing and once for reading.
        await Assert.That(serde.Prepared.Distinct().Count()).IsEqualTo(serde.Prepared.Count);
    }

    [Test]
    public async Task WindowedSerde_PreparesTheInnerKey()
    {
        var inner = new PreparedSerde();
        var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(1));
        ISerde<Windowed<string>> windowed = WindowedSerde.Create(inner, windows.Size);
        var builder = new StreamsBuilder("app");
        builder.Stream("in", inner, s_text)
            .GroupByKey()
            .WindowedBy(windows.EmitOnClose())
            .Count("counts")
            .ToStream()
            .ToTopic("out", windowed, Serializers.Int64);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", "v", timestamp: 0);
        input.Pipe("k", "v", timestamp: 1_000);

        ISerde<Windowed<string>> reader = WindowedSerde.Create(new PreparedSerde(), windows.Size);
        Record<Windowed<string>, long> closed = driver.CreateOutputTopic("out", reader, Serializers.Int64).ReadAll().Single();
        await Assert.That(closed.Key).IsEqualTo(new Windowed<string>("k", 0, 1_000));
        await Assert.That(inner.Prepared).Contains(("out", SerializationComponent.Key, true));
        await Assert.That(WindowedSerde.Create(s_text, windows.Size) is IAsyncSerializerPreparer<Windowed<string>>).IsFalse();
    }

    [Test]
    public async Task NullKeysAndValues_AreNotPrepared()
    {
        var serde = new PreparedSerde();
        var builder = new StreamsBuilder("app");
        builder.Stream("in", serde, serde).ToTopic("out", serde, serde);
        builder.Table("names", "names-store", s_text, serde);

        using var driver = new TopologyTestDriver(builder.Build());
        driver.CreateInputTopic("in", serde, serde).Pipe(null!, null!);
        driver.CreateInputTopic("names", s_text, serde).Pipe("k", null!);

        Record<string, string> record = driver.CreateOutputTopic("out", serde, serde).ReadAll().Single();
        await Assert.That(record.IsKeyNull).IsTrue();
        await Assert.That(record.IsValueNull).IsTrue();
        await Assert.That(serde.Prepared).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FailedPreparation_GoesToTheErrorHandler(bool write)
    {
        var serde = new PreparedSerde { FailuresRemaining = 1 };
        var errors = new List<Exception>();
        var builder = new StreamsBuilder("app");
        builder.OnError(error =>
        {
            errors.Add(error.Exception);
            return ErrorResponse.DeadLetter("failed");
        });
        builder.Stream("in", s_text, write ? s_text : serde).ToTopic("out", s_text, write ? serde : s_text);

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", "first");
        input.Pipe("k", "second");

        await Assert.That(errors.Single()).IsTypeOf<HttpRequestException>();
        await Assert.That(driver.CreateOutputTopic("failed", s_text, s_text).ReadAll().Single().Value).IsEqualTo("first");
        await Assert.That(driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Single().Value).IsEqualTo("second");
    }

    [Test]
    public async Task Restore_PreparesTheSerdesOfATable()
    {
        var serde = new PreparedSerde();
        var builder = new StreamsBuilder("app");
        builder.Table("names", "names-store", serde, serde);
        using var task = new StreamTask(builder.Build(), 0, 0, new Collector());

        await Assert.That(task.Restore("names", Raw("k", "name"))).IsTrue();

        var store = (IReadOnlyKeyValueStore<string, string>)task.GetStore("names-store")!;
        await Assert.That(store.TryGet("k", out string? name)).IsTrue();
        await Assert.That(name).IsEqualTo("name");
        await Assert.That(serde.Prepared.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_EndsAPendingPreparationWithoutSkippingTheRecord(bool processorCatches)
    {
        var serde = new PreparedSerde { Blocked = true };
        bool handled = false;
        using var stop = new CancellationTokenSource();
        var builder = new StreamsBuilder("app");
        builder.OnError(_ =>
        {
            handled = true;
            return ErrorResponse.Continue;
        });
        builder.Stream("in", s_text, s_text)
            .Process("forward", () => new CatchingForwarder(processorCatches))
            .ToTopic("out", s_text, serde);
        var output = new Collector();
        using var task = new StreamTask(builder.Build(), 0, 0, output, stopping: stop.Token);

        Task processing = Task.Run(() => task.Process("in", Raw("k", "v")));
        await serde.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(task.IsInterrupted).IsFalse();
        await stop.CancelAsync();

        await Assert.That(async () => await processing.WaitAsync(TimeSpan.FromSeconds(30))).Throws<OperationCanceledException>();
        await Assert.That(task.IsInterrupted).IsTrue();
        await Assert.That(handled).IsFalse();
        await Assert.That(output.Records).IsEmpty();
    }

    [Test]
    public async Task Stop_EndsAPendingPreparationDuringRestore()
    {
        var serde = new PreparedSerde { Blocked = true };
        using var stop = new CancellationTokenSource();
        var builder = new StreamsBuilder("app");
        builder.OnError(static _ => ErrorResponse.Continue);
        builder.Table("names", "names-store", s_text, serde);
        using var task = new StreamTask(builder.Build(), 0, 0, new Collector(), stopping: stop.Token);

        Task restoring = Task.Run(() => task.Restore("names", Raw("k", "name")));
        await serde.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();

        await Assert.That(async () => await restoring.WaitAsync(TimeSpan.FromSeconds(30))).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Stop_WhileAClosedWindowIsWritten_EmitsItAfterTheRestart()
    {
        var blocked = new PreparedSerde { Blocked = true };
        using var stop = new CancellationTokenSource();
        var first = new Collector();
        using (var task = new StreamTask(BuildClosingTopology(blocked), 0, 0, first, stopping: stop.Token))
        {
            task.Process("in", Raw("k", "v", timestamp: 0));
            Task processing = Task.Run(() => task.Process("in", Raw("k", "v", timestamp: 1_000)));
            await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await stop.CancelAsync();
            await Assert.That(async () => await processing.WaitAsync(TimeSpan.FromSeconds(30))).Throws<OperationCanceledException>();
        }

        // Without a transaction, the changelog keeps what was written before the stop.
        var second = new Collector();
        using var restarted = new StreamTask(BuildClosingTopology(new PreparedSerde()), 0, 0, second);
        foreach ((string topic, byte[] key, byte[]? value) in first.Records)
        {
            restarted.Restore(topic, new RawRecord(key, false, value, value is null, 0, 0, headers: null));
        }

        restarted.Process("in", Raw("k", "v", timestamp: 1_000));
        await Assert.That(second.Records.Where(static r => r.Topic == "out").Select(static r => Encoding.UTF8.GetString(r.Value!)))
            .IsEquivalentTo(["v"]);

        static Topology BuildClosingTopology(ISerde<string> outputSerde)
        {
            var windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(1));
            var builder = new StreamsBuilder("app");
            builder.Stream("in", s_text, s_text)
                .GroupByKey()
                .WindowedBy(windows.EmitOnClose())
                .Aggregate("latest", static () => "", static (_, value, _) => value, s_text)
                .ToStream()
                .ToTopic("out", WindowedSerde.Create(s_text, windows.Size), outputSerde);
            return builder.Build();
        }
    }

    [Test]
    public async Task PreparedSerdes_AllocateNothing()
    {
        var serde = new PreparedNumberSerde();
        var builder = new StreamsBuilder("app");
        builder.Stream("in", serde, serde)
            .GroupByKey()
            .Reduce("latest", static (_, value) => value, Serde.Create<long>(serde, serde))
            .ToStream()
            .ToTopic("out", serde, serde);
        using var task = new StreamTask(builder.Build(), 0, 0, new DiscardingCollector());
        RawRecord record = new(new byte[sizeof(long)], false, new byte[sizeof(long)], false, 0, 0, headers: null);
        for (int i = 0; i < 2_000; i++)
        {
            task.Process("in", in record);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            task.Process("in", in record);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    [Arguments("topic")]
    [Arguments("type")]
    [Arguments("nested")]
    [Arguments("serde")]
    [Arguments("windowed")]
    public async Task Wrappers_SerializeInOneCallOncePrepared(string wrapper)
    {
        using var client = new MockSchemaRegistryClient();
        await using var inner = new SchemaRegistrySerializer<string>(
            client,
            static (value, destination) => destination.Write(Encoding.UTF8.GetBytes(value)),
            static () => new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"string\"}" });
        TypeRoutingSerializer<string> typeRouter = new TypeRoutingSerializer<string>().Register(inner).Freeze();

        if (wrapper == "windowed")
        {
            ISerde<Windowed<string>> windowed = WindowedSerde.Create(Serde.Create(inner, s_text), TimeSpan.FromSeconds(1));
            await AssertSerializesOncePreparedAsync(windowed, new Windowed<string>("k", 0, 1_000));
            return;
        }

        ISerializer<string> serializer = wrapper switch
        {
            "topic" => new TopicRoutingSerializer<string>().Register("out", inner).Freeze(),
            "type" => typeRouter,
            "nested" => new TopicRoutingSerializer<string>().Register("out", typeRouter).Freeze(),
            _ => Serde.Create(inner, s_text)
        };
        await AssertSerializesOncePreparedAsync(serializer, "k");
    }

    [Test]
    public async Task Router_PreparesARouteWithACustomPreparer()
    {
        var serde = new PreparedSerde();
        var builder = new StreamsBuilder("app");
        builder.Stream("in", s_text, s_text)
            .ToTopic("out", s_text, new TopicRoutingSerializer<string>().Register("out", serde).Freeze());

        using var driver = new TopologyTestDriver(builder.Build());
        TestInputTopic<string, string> input = driver.CreateInputTopic("in", s_text, s_text);
        input.Pipe("k", "first");
        input.Pipe("k", "second");

        await Assert.That(driver.CreateOutputTopic("out", s_text, s_text).ReadAll().Select(static r => r.Value))
            .IsEquivalentTo(["first", "second"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(serde.Prepared).Contains(("out", SerializationComponent.Value, true));
    }

    private static async Task AssertSerializesOncePreparedAsync<T>(ISerializer<T> serializer, T value)
    {
        var context = new SerializationContext { Topic = "out", Component = SerializationComponent.Value };
        var destination = new ArrayBufferWriter<byte>();

        await Assert.That(serializer.TrySerializePreparedForTest(value, destination, context)).IsFalse();
        await Assert.That(destination.WrittenCount).IsEqualTo(0);

        await ((IAsyncSerializerPreparer<T>)serializer).PrepareAsync(value, context);
        await Assert.That(serializer.TrySerializePreparedForTest(value, destination, context)).IsTrue();

        var expected = new ArrayBufferWriter<byte>();
        serializer.Serialize(value, ref expected, context);
        await Assert.That(destination.WrittenSpan.SequenceEqual(expected.WrittenSpan)).IsTrue();
    }

    [Test]
    public async Task SerdeCreate_OffersNoPreparationForPlainSerializers()
    {
        ISerde<string> plain = Serde.Create<string>(s_text, s_text);

        await Assert.That(((IRecordHeaderSerializer)plain).ProducesRecordHeaders).IsFalse();
        await Assert.That(plain is IAsyncSerializerPreparer<string>).IsFalse();
        await Assert.That(plain is IAsyncDeserializerPreparer<string>).IsFalse();
        await Assert.That(() => Serde.Create<string>(null!, s_text)).Throws<ArgumentNullException>();
        await Assert.That(() => Serde.Create<string>(s_text, null!)).Throws<ArgumentNullException>();
    }

    private static SchemaRegistrySerializer<int> CreateAssociatedSerializer(MockSchemaRegistryClient client)
    {
        return new SchemaRegistrySerializer<int>(
            client,
            static (value, destination) =>
            {
                BinaryPrimitives.WriteInt32BigEndian(destination.GetSpan(sizeof(int)), value);
                destination.Advance(sizeof(int));
            },
            static () => new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" },
            SubjectNameStrategy.AssociatedName);
    }

    private static Task AssociateAsync(MockSchemaRegistryClient client, string topic, string subject)
    {
        return client.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = topic,
            ResourceNamespace = "cluster",
            ResourceId = $"cluster:{topic}",
            ResourceType = "topic",
            Associations = [new AssociationCreateOrUpdateInfo { Subject = subject, AssociationType = "value", Lifecycle = "WEAK" }]
        });
    }

    private static RawRecord Raw(string key, string value, long timestamp = 0)
    {
        return new RawRecord(
            Encoding.UTF8.GetBytes(key), false, Encoding.UTF8.GetBytes(value), false, timestamp, offset: 0, headers: null);
    }

    /// <summary>Text that can be read or written for a topic only after an asynchronous preparation.</summary>
    private sealed class PreparedSerde : ISerde<string>, IAsyncSerializerPreparer<string>, IAsyncDeserializerPreparer<string>
    {
        public List<(string Topic, SerializationComponent Component, bool Write)> Prepared
        {
            get;
        } = [];

        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocked
        {
            get; init;
        }

        public int FailuresRemaining
        {
            get; set;
        }

        public ValueTask PrepareAsync(string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            return PrepareAsync((context.Topic, context.Component, true), cancellationToken);
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return PrepareAsync((context.Topic, context.Component, false), cancellationToken);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            if (!Prepared.Contains((context.Topic, context.Component, true)))
            {
                throw new InvalidOperationException("Not prepared.");
            }

            s_text.Serialize(value, ref destination, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            bool prepared = Prepared.Contains((context.Topic, context.Component, false));
            value = prepared ? s_text.Deserialize(data, context) : null!;
            return prepared;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            throw new InvalidOperationException("Not prepared.");
        }

        private async ValueTask PrepareAsync((string, SerializationComponent, bool) use, CancellationToken cancellationToken)
        {
            if (Prepared.Contains(use))
            {
                return;
            }

            await Task.Yield();
            Entered.TrySetResult();
            if (Blocked)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new HttpRequestException("The registry is not available.");
            }

            Prepared.Add(use);
        }
    }

    private sealed class PreparedNumberSerde : ISerde<long>, IAsyncSerializerPreparer<long>, IAsyncDeserializerPreparer<long>
    {
        public ValueTask PrepareAsync(long value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public void Serialize<TWriter>(long value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Serializers.Int64.Serialize(value, ref destination, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out long value)
        {
            value = Serializers.Int64.Deserialize(data, context);
            return true;
        }

        public long Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.Int64.Deserialize(data, context);
        }
    }

    private sealed class CatchingForwarder(bool catches) : IProcessor<string, string, string, string>
    {
        private IProcessorContext<string, string> _context = null!;

        public void Init(IProcessorContext<string, string> context)
        {
            _context = context;
        }

        public void Process(in Record<string, string> record)
        {
            try
            {
                _context.Forward(in record);
            }
            catch (Exception) when (catches)
            {
            }
        }
    }

    private sealed class Collector : IRecordCollector
    {
        public List<(string Topic, byte[] Key, byte[]? Value)> Records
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
            Records.Add((topic, key.ToArray(), valueIsNull ? null : value.ToArray()));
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
