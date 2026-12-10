using System.Buffers.Binary;
using Dekaf.Admin;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Internal;
using Dekaf.Streams.Internal.Runtime;
using Dekaf.Streams.Storage.ZoneTree;
using NSubstitute;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsStateTests
{
    [Test]
    public async Task StateDirectory_HandsOutACheckpointOnceAndDiscardsStateWithoutOne()
    {
        using var root = new TemporaryDirectory();
        var directory = new StateDirectory(root.Path, "app");
        var id = new TaskId(1, 3);

        TaskDirectory first = await directory.OpenAsync(id, CancellationToken.None);
        await Assert.That(first.Path).IsEqualTo(Path.Combine(root.Path, "app", "1_3"));
        await Assert.That(first.CheckpointOf("changelog")).IsEqualTo(-1);
        Directory.CreateDirectory(Path.Combine(first.Path, "store"));
        File.WriteAllText(Path.Combine(first.Path, "store", "data"), "state");
        var changelogId = Guid.NewGuid();
        first.SetTopicId("changelog", changelogId);
        first.SetTopicId("topic with spaces", Guid.NewGuid());
        first.Close(new Dictionary<string, long> { ["changelog"] = 42, ["topic with spaces"] = 7 });

        // A clean close left a checkpoint: the state is kept and the offsets come back.
        TaskDirectory second = await directory.OpenAsync(id, CancellationToken.None);
        await Assert.That(second.CheckpointOf("changelog")).IsEqualTo(42);
        await Assert.That(second.CheckpointOf("topic with spaces")).IsEqualTo(7);
        await Assert.That(second.SetTopicId("changelog", changelogId)).IsTrue();
        await Assert.That(second.SetTopicId("topic with spaces", Guid.NewGuid())).IsFalse();
        await Assert.That(File.Exists(Path.Combine(second.Path, "store", "data"))).IsTrue();

        // The checkpoint was taken on open, so a crash from here on leaves none behind.
        await Assert.That(File.Exists(Path.Combine(second.Path, TaskDirectory.CheckpointFile))).IsFalse();
        second.Close(offsets: null);

        TaskDirectory third = await directory.OpenAsync(id, CancellationToken.None);
        await Assert.That(third.CheckpointOf("changelog")).IsEqualTo(-1);
        await Assert.That(Directory.Exists(Path.Combine(third.Path, "store"))).IsFalse();
        third.Close(offsets: null);
    }

    [Test]
    public async Task TaskDirectory_Discard_DeletesOneStoreAndItsCheckpointOnly()
    {
        using var root = new TemporaryDirectory();
        var directory = new StateDirectory(root.Path, "app");
        var id = new TaskId(0, 0);
        TaskDirectory first = await directory.OpenAsync(id, CancellationToken.None);
        foreach (string store in new[] { "outdated", "current" })
        {
            Directory.CreateDirectory(Path.Combine(first.Path, store));
            File.WriteAllText(Path.Combine(first.Path, store, "data"), "state");
        }

        var currentId = Guid.NewGuid();
        first.SetTopicId("outdated-changelog", Guid.NewGuid());
        first.SetTopicId("current-topic", currentId);
        first.Close(new Dictionary<string, long> { ["outdated-changelog"] = 42, ["current-topic"] = 7 });

        TaskDirectory second = await directory.OpenAsync(id, CancellationToken.None);
        try
        {
            // The ids of the next checkpoint must not end up in the one that is put back.
            await Assert.That(second.SetTopicId("current-topic", Guid.NewGuid())).IsFalse();
            second.Discard("outdated", "outdated-changelog");
            await AssertOnlyCurrentIsLeftAsync(second);
        }
        finally
        {
            second.CloseUnopened();
        }

        // The stores were never opened, so the next start still resumes the store that was kept.
        TaskDirectory third = await directory.OpenAsync(id, CancellationToken.None);
        try
        {
            await AssertOnlyCurrentIsLeftAsync(third);
            await Assert.That(third.SetTopicId("current-topic", currentId)).IsTrue();
        }
        finally
        {
            third.Close(offsets: null);
        }

        static async Task AssertOnlyCurrentIsLeftAsync(TaskDirectory task)
        {
            await Assert.That(task.CheckpointOf("outdated-changelog")).IsEqualTo(-1);
            await Assert.That(task.CheckpointOf("current-topic")).IsEqualTo(7);
            await Assert.That(Directory.Exists(Path.Combine(task.Path, "outdated"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(task.Path, "current", "data"))).IsTrue();
        }
    }

    [Test]
    public async Task TaskDirectory_KeepsTheCheckpointTimeUntilANewCheckpointIsTaken()
    {
        const long Written = 1_000_000;
        using var root = new TemporaryDirectory();
        var directory = new StateDirectory(root.Path, "app");
        var id = new TaskId(0, 0);
        TaskDirectory first = await directory.OpenAsync(id, CancellationToken.None);
        first.CheckpointTimeMs = Written;
        first.SetTopicId("changelog", Guid.NewGuid());
        first.Close(new Dictionary<string, long> { ["changelog"] = 42 });

        // A start that fails before the stores open must not make the checkpoint look newer.
        TaskDirectory second = await directory.OpenAsync(id, CancellationToken.None);
        second.CloseUnopened();

        TaskDirectory third = await directory.OpenAsync(id, CancellationToken.None);
        third.Close(offsets: null);
        await Assert.That(third.CheckpointOf("changelog")).IsEqualTo(42);
        await Assert.That(third.CheckpointAgeMs(Written + 500)).IsEqualTo(500);

        // The clock was set back, so the age is unknown.
        await Assert.That(third.CheckpointAgeMs(Written - 1)).IsEqualTo(long.MaxValue);
    }

    [Test]
    public async Task StateDirectory_ReadsACheckpointWithoutATime()
    {
        using var root = new TemporaryDirectory();
        string path = Path.Combine(root.Path, "app", "0_0");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, TaskDirectory.CheckpointFile), $"{Guid.NewGuid():D} 42 changelog\n");

        TaskDirectory opened = await new StateDirectory(root.Path, "app").OpenAsync(new TaskId(0, 0), CancellationToken.None);
        opened.Close(offsets: null);

        await Assert.That(opened.CheckpointOf("changelog")).IsEqualTo(42);
        await Assert.That(opened.CheckpointAgeMs(1_000_000)).IsEqualTo(long.MaxValue);
    }

    [Test]
    [Arguments("compact", "500", 500L)]
    [Arguments("compact,delete", "500", 500L)]
    [Arguments("compact", null, StreamThread.DefaultDeleteRetentionMs)]
    [Arguments("delete", "500", null)]
    [Arguments("", "500", null)]
    public async Task DeleteRetentionOf_AppliesToCompactedTopicsOnly(string policy, string? retention, long? expected)
    {
        ConfigEntry[] configs =
        [
            new() { Name = "delete.retention.ms", Value = retention },
            new() { Name = "cleanup.policy", Value = policy }
        ];

        await Assert.That(StreamThread.DeleteRetentionOf(configs)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("not-a-number changelog")]
    [Arguments("42 changelog")] // Written by versions that did not store the topic id.
    [Arguments("42 changelog with spaces")]
    [Arguments("42 changelog\n1000000 checkpoint time")] // Written by versions that stored the time but not the topic id.
    public async Task StateDirectory_TreatsAnUnreadableCheckpointAsMissingAndLocksTheTask(string checkpoint)
    {
        using var root = new TemporaryDirectory();
        var directory = new StateDirectory(root.Path, "app");
        var id = new TaskId(0, 0);
        string path = Path.Combine(root.Path, "app", "0_0");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, TaskDirectory.CheckpointFile), checkpoint + "\n");
        File.WriteAllText(Path.Combine(path, "leftover"), "state");

        TaskDirectory opened = await directory.OpenAsync(id, CancellationToken.None);
        await Assert.That(opened.CheckpointOf("changelog")).IsEqualTo(-1);
        await Assert.That(File.Exists(Path.Combine(path, "leftover"))).IsFalse();

        // A second owner waits for the lock instead of sharing the directory.
        using var waiting = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.That(async () => await directory.OpenAsync(id, waiting.Token)).Throws<OperationCanceledException>();

        opened.Close(offsets: null);
        TaskDirectory next = await directory.OpenAsync(id, CancellationToken.None);
        next.Close(offsets: null);
    }

    [Test]
    public async Task CloseTasks_UnlocksEveryDirectoryAndOnlyCheckpointsSuccessfulTasks()
    {
        using var root = new TemporaryDirectory();
        var directory = new StateDirectory(root.Path, "app");
        var builder = new StreamsBuilder("app");
        builder.Table("numbers", "counts", Serializers.Int64, Serializers.Int64);
        Topology topology = builder.Build();
        var failure = new IOException("Failed to dispose the first store");
        IKeyValueBytesStore failingStore = Substitute.For<IKeyValueBytesStore>();
        failingStore.When(static store => store.Dispose()).Do(_ => throw failure);
        IStateStoreEngine engine = Substitute.For<IStateStoreEngine>();
        engine.CreateKeyValueStore(Arg.Any<StateStoreContext>()).Returns(failingStore, Substitute.For<IKeyValueBytesStore>());
        var tasks = new List<ActiveTask>();
        var ends = new Dictionary<TopicPartition, long>();

        try
        {
            for (int partition = 0; partition < 2; partition++)
            {
                var id = new TaskId(0, partition);
                TaskDirectory opened = await directory.OpenAsync(id, CancellationToken.None);
                opened.SetTopicId("numbers", Guid.NewGuid());
                var task = new StreamTask(topology, 0, partition, new RecordingCollector(), engine, opened.Path);
                tasks.Add(new ActiveTask(id, task, opened));
                ends[new TopicPartition("numbers", partition)] = 42;
            }

            IOException? thrown = await Assert.That(() => StreamThread.CloseTasks(tasks, ends)).Throws<IOException>();
            await Assert.That(thrown).IsSameReferenceAs(failure);
            await Assert.That(File.Exists(Path.Combine(tasks[0].Directory!.Path, TaskDirectory.CheckpointFile))).IsFalse();

            // A cancelled token makes the first lock conflict fail immediately.
            foreach (ActiveTask task in tasks)
            {
                TaskDirectory reopened = await directory.OpenAsync(task.Id, new CancellationToken(canceled: true));
                try
                {
                    await Assert.That(reopened.CheckpointOf("numbers")).IsEqualTo(task.Id.Partition == 0 ? -1L : 42L);
                }
                finally
                {
                    reopened.Close(offsets: null);
                }
            }
        }
        finally
        {
            foreach (ActiveTask task in tasks)
            {
                task.Directory!.Close(offsets: null);
            }
        }
    }

    [Test]
    public async Task ZoneTreeKeyValueStore_KeepsItsDataAcrossAReopen()
    {
        using var root = new TemporaryDirectory();
        var context = new StateStoreContext("app", "store", "0", 0, Path.Combine(root.Path, "store"));
        byte[] key = [1, 2], other = [9];

        using (IKeyValueBytesStore store = ZoneTreeStateStoreEngine.Instance.CreateKeyValueStore(context))
        {
            await Assert.That(store.TryGet(key, out _)).IsFalse();
            store.Put(key, [10, 20, 30]);
            store.Put(other, []);
            store.Put(key, [40]);
            await Assert.That(store.TryGet(key, out ReadOnlyMemory<byte> value)).IsTrue();
            await Assert.That(value.ToArray()).IsEquivalentTo(new byte[] { 40 });

            // An empty value is a value, not a delete.
            await Assert.That(store.TryGet(other, out ReadOnlyMemory<byte> empty)).IsTrue();
            await Assert.That(empty.Length).IsEqualTo(0);
            await Assert.That(store.Count).IsEqualTo(2);
            await Assert.That(store.Delete(other)).IsTrue();
            await Assert.That(store.Delete(other)).IsFalse();
        }

        using IKeyValueBytesStore reopened = ZoneTreeStateStoreEngine.Instance.CreateKeyValueStore(context);
        await Assert.That(reopened.TryGet(key, out ReadOnlyMemory<byte> kept)).IsTrue();
        await Assert.That(kept.ToArray()).IsEquivalentTo(new byte[] { 40 });
        await Assert.That(reopened.TryGet(other, out _)).IsFalse();
        await Assert.That(reopened.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ZoneTreeWindowStore_RemovesClosedWindowsInWindowOrder()
    {
        using var root = new TemporaryDirectory();
        var context = new StateStoreContext("app", "windows", "0", 0, Path.Combine(root.Path, "windows"));
        byte[] a = [1], b = [2];
        var visitor = new RecordingVisitor();

        using (IWindowBytesStore store = ZoneTreeStateStoreEngine.Instance.CreateWindowStore(context))
        {
            store.Put(b, 2_000, [22]);
            store.Put(a, 1_000, [11]);
            store.Put(a, 3_000, [13]);
            store.Put(a, 1_000, [12]);
            await Assert.That(store.TryGet(a, 1_000, out ReadOnlyMemory<byte> value)).IsTrue();
            await Assert.That(value.ToArray()).IsEquivalentTo(new byte[] { 12 });
            await Assert.That(store.TryGet(b, 1_000, out _)).IsFalse();

            store.RemoveThrough(500, visitor);
            await Assert.That(visitor.Visited).IsEmpty();

            store.RemoveThrough(2_000, visitor);
            await Assert.That(visitor.Visited).IsEquivalentTo([(1, 1_000L, 12), (2, 2_000L, 22)]);
            await Assert.That(store.TryGet(a, 1_000, out _)).IsFalse();
            await Assert.That(store.Delete(b, 2_000)).IsFalse();
            await Assert.That(store.Count).IsEqualTo(1);
        }

        // A reopened store finds its earliest window again, so the next close still sees it.
        using IWindowBytesStore reopened = ZoneTreeStateStoreEngine.Instance.CreateWindowStore(context);
        visitor.Visited.Clear();
        reopened.RemoveThrough(3_000, visitor);
        await Assert.That(visitor.Visited).IsEquivalentTo([(1, 3_000L, 13)]);
        await Assert.That(reopened.Count).IsEqualTo(0);
    }

    [Test]
    public async Task StreamTask_WithZoneTreeState_ResumesFromItsDirectoryWithoutAChangelogReplay()
    {
        using var root = new TemporaryDirectory();
        var builder = new StreamsBuilder("app");
        IStream<long, long> numbers = builder.Stream("numbers", Serializers.Int64, Serializers.Int64);
        numbers.GroupByKey().Count("counts");
        numbers.GroupByKey()
            .WindowedBy(TimeWindows.Tumbling(TimeSpan.FromSeconds(10)))
            .Count("windowed")
            .ToStream()
            .ToTopic("windowed-out", WindowedSerde.Create(Serializers.Int64, TimeSpan.FromSeconds(10)), Serializers.Int64);
        Topology topology = builder.Build();

        using (var task = new StreamTask(topology, 0, 0, new RecordingCollector(), ZoneTreeStateStoreEngine.Instance, root.Path))
        {
            for (int i = 0; i < 5; i++)
            {
                task.Process("numbers", Raw(key: 7, value: i, timestamp: 1_000 + i));
            }
        }

        var output = new RecordingCollector();
        using var resumed = new StreamTask(topology, 0, 0, output, ZoneTreeStateStoreEngine.Instance, root.Path);
        var counts = (IReadOnlyKeyValueStore<long, long>)resumed.GetStore("counts")!;
        await Assert.That(counts.TryGet(7, out long count)).IsTrue();
        await Assert.That(count).IsEqualTo(5);

        resumed.Process("numbers", Raw(key: 7, value: 0, timestamp: 2_000));
        (string Topic, byte[] Value) update = output.Sent.Single(static record => record.Topic == "windowed-out");
        await Assert.That(BinaryPrimitives.ReadInt64BigEndian(update.Value)).IsEqualTo(6);
    }

    [Test]
    public async Task OutputArena_KeepsCopiesStableUntilResetAndReusesItsChunks()
    {
        using var arena = new OutputArena();
        byte[] scratch = new byte[] { 1, 2, 3 };
        ReadOnlyMemory<byte> first = arena.Copy(scratch);
        scratch[0] = 99;
        ReadOnlyMemory<byte> second = arena.Copy(scratch);
        ReadOnlyMemory<byte> large = arena.Copy(new byte[200_000]);

        await Assert.That(first.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(second.ToArray()).IsEquivalentTo(new byte[] { 99, 2, 3 });
        await Assert.That(large.Length).IsEqualTo(200_000);
        await Assert.That(arena.Copy([]).IsEmpty).IsTrue();

        // More than one chunk, then a reset: the next copy starts at the first chunk again.
        for (int i = 0; i < 40; i++)
        {
            arena.Copy(new byte[4_096]);
        }

        arena.Reset();
        ReadOnlyMemory<byte> afterReset = arena.Copy(new byte[] { 5 });
        await Assert.That(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(afterReset, out ArraySegment<byte> segment)).IsTrue();
        await Assert.That(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(first, out ArraySegment<byte> original)).IsTrue();
        await Assert.That(segment.Array).IsSameReferenceAs(original.Array);
        await Assert.That(segment.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task ProducerCollector_ReusesWritableHeadersOnlyAfterAPendingSendDrains()
    {
        IKafkaProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?> producer = Substitute.For<IKafkaProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>();
        var appended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.FireAsync(
                Arg.Any<ProducerMessage<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>(),
                Arg.Any<Action<RecordMetadata, Exception?>>())
            .Returns(new ValueTask(appended.Task));
        using var collector = new ProducerCollector(producer);
        Headers first = collector.GetWritableHeaders().Add("source", "first");
        collector.Send("out", -1, [1], false, [2], false, 0, first);

        Headers second = collector.GetWritableHeaders().Add("source", "second");
        await Assert.That(second).IsNotSameReferenceAs(first);
        await Assert.That(first.GetFirstAsString("source")).IsEqualTo("first");
        appended.SetResult();
        await collector.DrainAsync();

        Headers reused = collector.GetWritableHeaders();
        await Assert.That(reused).IsSameReferenceAs(first);
        await Assert.That(reused.Count).IsZero();
    }

    [Test]
    public async Task ProducerCollector_KeepsSendFailuresForTheCommitInsteadOfThrowingIntoTheTask()
    {
        IKafkaProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?> producer = Substitute.For<IKafkaProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>();
        var sent = new List<ProducerMessage<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>();
        Action<RecordMetadata, Exception?>? onDelivery = null;
        producer.FireAsync(
                Arg.Do<ProducerMessage<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>(sent.Add),
                Arg.Do<Action<RecordMetadata, Exception?>>(handler => onDelivery = handler))
            .Returns(ValueTask.CompletedTask);
        using var collector = new ProducerCollector(producer);

        collector.Send("out", partition: -1, [1], false, default, true, timestamp: 5, headers: null);
        collector.Send("changelog", partition: 3, default, true, [], false, timestamp: 6, headers: null);
        await Assert.That(collector.Failure).IsNull();
        await Assert.That(sent[0].Key!.Value.ToArray()).IsEquivalentTo(new byte[] { 1 });
        await Assert.That(sent[0].Value).IsNull();
        await Assert.That(sent[0].Partition).IsNull();
        await Assert.That(sent[0].Timestamp).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(5));
        await Assert.That(sent[1].Key).IsNull();
        await Assert.That(sent[1].Value!.Value.IsEmpty).IsTrue();
        await Assert.That(sent[1].Partition).IsEqualTo(3);

        // A failed delivery is reported on a producer thread; the collector keeps the first one.
        var deliveryFailure = new InvalidOperationException("delivery");
        onDelivery!(default, deliveryFailure);
        onDelivery(default, new InvalidOperationException("later"));
        await Assert.That(collector.Failure).IsSameReferenceAs(deliveryFailure);

        // After a failure nothing more is sent: the commit will abort anyway.
        collector.Send("out", -1, [2], false, [2], false, 7, null);
        await Assert.That(sent.Count).IsEqualTo(2);

        collector.Reset();
        await Assert.That(collector.Failure).IsNull();

        var sendFailure = new InvalidOperationException("send");
        producer.FireAsync(
                Arg.Any<ProducerMessage<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>>(),
                Arg.Any<Action<RecordMetadata, Exception?>>())
            .Returns(_ => throw sendFailure);
        collector.Send("out", -1, [3], false, [3], false, 8, null);
        await Assert.That(collector.Failure).IsSameReferenceAs(sendFailure);
    }

    [Test]
    public async Task InMemoryWindowStore_ClosesALargeWindowInOnePassAndKeepsWhatAFailedVisitDidNotReach()
    {
        using var store = new InMemoryWindowBytesStore();
        const int Keys = 50_000;
        byte[] key = new byte[sizeof(int)];
        for (int i = 0; i < Keys; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(key, i);
            store.Put(key, 1_000, [1]);
        }

        // The fifth visit fails: five entries are gone, the rest stay for the next call.
        var failing = new CountingVisitor(failAt: 5);
        await Assert.That(() => store.RemoveThrough(1_000, failing)).Throws<InvalidOperationException>();
        await Assert.That(store.Count).IsEqualTo(Keys - 5);

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var visitor = new CountingVisitor(failAt: -1);
        store.RemoveThrough(1_000, visitor);
        await Assert.That(visitor.Visits).IsEqualTo(Keys - 5);
        await Assert.That(store.Count).IsEqualTo(0);

        // A quadratic scan of this window takes seconds; one pass takes milliseconds.
        await Assert.That(System.Diagnostics.Stopwatch.GetElapsedTime(started)).IsLessThan(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task NullableBytesSerde_TellsNullFromEmpty()
    {
        NullableBytesSerde serde = NullableBytesSerde.Instance;
        var context = new SerializationContext { Topic = "t", Component = SerializationComponent.Value };

        await Assert.That(serde.Deserialize(default, context with
        {
            IsNull = true
        })).IsNull();
        ReadOnlyMemory<byte>? empty = serde.Deserialize(default, context);
        await Assert.That(empty.HasValue).IsTrue();
        await Assert.That(empty!.Value.IsEmpty).IsTrue();

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        serde.Serialize(new byte[] { 4, 5 }, ref buffer, context);
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 4, 5 });
    }

    private static RawRecord Raw(long key, long value, long timestamp)
    {
        byte[] keyBytes = new byte[sizeof(long)];
        byte[] valueBytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(keyBytes, key);
        BinaryPrimitives.WriteInt64BigEndian(valueBytes, value);
        return new RawRecord(keyBytes, false, valueBytes, false, timestamp, offset: 0, headers: null);
    }

    private sealed class CountingVisitor(int failAt) : IWindowEntryVisitor
    {
        public int Visits
        {
            get; private set;
        }

        public void Visit(ReadOnlyMemory<byte> key, long windowStart, ReadOnlyMemory<byte> value)
        {
            if (++Visits == failAt)
            {
                throw new InvalidOperationException("visit");
            }
        }
    }

    private sealed class RecordingVisitor : IWindowEntryVisitor
    {
        public List<(int Key, long Start, int Value)> Visited
        {
            get;
        } = [];

        public void Visit(ReadOnlyMemory<byte> key, long windowStart, ReadOnlyMemory<byte> value)
        {
            Visited.Add((key.Span[0], windowStart, value.Span[0]));
        }
    }

    private sealed class RecordingCollector : IRecordCollector
    {
        public List<(string Topic, byte[] Value)> Sent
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
            Sent.Add((topic, value.ToArray()));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path
        {
            get;
        } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dekaf-streams-{Guid.NewGuid():N}");

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
