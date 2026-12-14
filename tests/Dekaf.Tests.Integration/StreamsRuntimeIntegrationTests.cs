using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json.Serialization;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Serialization.Json;
using Dekaf.Streams;
using Dekaf.Streams.Internal.Runtime;
using Dekaf.Streams.Storage.ZoneTree;
using Microsoft.Extensions.Logging;
using static Dekaf.Admin.AdminClientStreamsGroupDescriptionExtensions;
using static Dekaf.Admin.AdminClientStreamsGroupManagementExtensions;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Runs Dekaf.Streams topologies against a real broker. The streams group protocol needs Kafka 4.4 for
/// the features the host uses.
/// </summary>
[Category("Streams")]
[SupportsKafka(440)]
public sealed class StreamsRuntimeIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(90);

    [Test]
    [Arguments(ProcessingGuarantee.ExactlyOnce)]
    [Arguments(ProcessingGuarantee.AtLeastOnce)]
    public async Task WordCount_ProducesCountsThroughARepartitionTopic(ProcessingGuarantee guarantee, CancellationToken cancellationToken)
    {
        string input = await CreateTopicAsync(partitions: 3);
        string output = await CreateTopicAsync(partitions: 3);
        string applicationId = $"streams-wordcount-{Guid.NewGuid():N}";

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await using RunningApp app = Start(WordCount(applicationId, input, output), b => b.WithProcessingGuarantee(guarantee));
        await ProduceAsync(input, ("a", "hello streams"), ("b", "hello dekaf"), ("c", "streams streams"));

        Dictionary<string, long> counts = await ReadLatestAsync(output, latest =>
            latest.GetValueOrDefault("hello") == 2
            && latest.GetValueOrDefault("streams") == 3
            && latest.GetValueOrDefault("dekaf") == 1);
        await Assert.That(counts.Count).IsEqualTo(3);

        await app.StopAsync();
        await Assert.That(app.Streams.State).IsEqualTo(KafkaStreamsState.Stopped);
    }

    [Test]
    public async Task GroupBy_EmptySerializedKey_CountsEveryRecordInOnePartition(CancellationToken cancellationToken)
    {
        const int RecordCount = 32;
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-empty-key-{Guid.NewGuid():N}";
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupBy(static (_, _) => string.Empty, Serializers.String, Serializers.String)
            .Count("counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await using RunningApp app = Start(builder.Build(), static b => b.WithProcessingGuarantee(ProcessingGuarantee.AtLeastOnce));
        // Cross the producer's sticky partition threshold several times on the repartition topic.
        await ProduceAsync(input, Enumerable.Repeat(("k", new string('v', 100_000)), RecordCount).ToArray());

        List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, records => records.Count == RecordCount);
        await Assert.That(counts).IsEquivalentTo(
            Enumerable.Range(1, RecordCount).Select(static i => (string.Empty, (long)i)), EqualityComparer<(string, long)>.Default, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await app.StopAsync();
    }

    [Test]
    public async Task ToTopic_WritesSerializerHeadersToKafka()
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        var builder = new StreamsBuilder($"streams-headers-{Guid.NewGuid():N}");
        builder.Stream(input, Serializers.String, Serializers.String)
            .ToTopic(output, Serializers.String, new HeaderWritingSerializer());

        await using RunningApp app = Start(builder.Build());
        await ProduceAsync(input, ("k", "first"), ("k", "second"));
        await using IKafkaConsumer<string, string> reader = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .BuildAsync();
        reader.Subscribe(output);

        List<ConsumeResult<string, string>> records = await ConsumeMessagesAsync(reader, 2);
        await Assert.That(records.Count).IsEqualTo(2);
        foreach (ConsumeResult<string, string> record in records)
        {
            await Assert.That(record.Headers.Single(h => h.Key == "written").GetValueAsString()).IsEqualTo(record.Value);
        }

        await app.StopAsync();
    }

    [Test]
    public async Task ToTopic_PreparesItsSerializerFirst()
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        var serializer = new PreparedSerializer();
        serializer.Release.SetResult();
        var builder = new StreamsBuilder($"streams-prepare-{Guid.NewGuid():N}");
        builder.Stream(input, Serializers.String, Serializers.String)
            .ToTopic(output, Serializers.String, serializer);

        await using RunningApp app = Start(builder.Build());
        await ProduceAsync(input, ("k", "first"), ("k", "second"));

        List<(string Key, string Value)> records = await ReadAsync(output, Serializers.String, static records => records.Count == 2);
        await Assert.That(records.Select(static r => r.Value))
            .IsEquivalentTo(["first", "second"], StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await app.StopAsync();
    }

    [Test]
    public async Task Stop_WhileASerializerIsPrepared_ProcessesTheRecordOnceAfterTheRestart()
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string applicationId = $"streams-prepare-stop-{Guid.NewGuid():N}";
        var blocked = new PreparedSerializer();
        await ProduceAsync(input, ("k", "v"));
        await using (RunningApp first = Start(Count(blocked)))
        {
            await Task.WhenAny(blocked.Entered.Task, first.Run).WaitAsync(s_timeout);

            // The count is already written to the changelog, in the transaction that is open.
            await first.StopAsync().WaitAsync(s_timeout);
            await Assert.That(blocked.Entered.Task.IsCompletedSuccessfully).IsTrue();
            await Assert.That(first.Streams.State).IsEqualTo(KafkaStreamsState.Stopped);
        }

        var prepared = new PreparedSerializer();
        prepared.Release.SetResult();
        await using RunningApp second = Start(Count(prepared));
        List<(string Key, string Value)> counts = await ReadAsync(output, Serializers.String, static records => records.Count == 1);
        await Assert.That(counts.Single()).IsEqualTo(("k", "1"));
        await second.StopAsync();

        Topology Count(ISerializer<string> serializer)
        {
            // A handler that skips failures must not skip the record that the stop interrupted.
            var builder = new StreamsBuilder(applicationId);
            builder.OnError(static _ => ErrorResponse.Continue);
            builder.Stream(input, Serializers.String, Serializers.String)
                .GroupByKey()
                .Count("counts")
                .ToStream()
                .Select(static (_, count) => count.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ToTopic(output, Serializers.String, serializer);
            return builder.Build();
        }
    }

    [Test]
    public async Task TimestampAfterTheYear9999_IsKeptInOutputAndDeadLetterRecords()
    {
        string input = await CreateTopicForAnyTimestampAsync();
        string output = await CreateTopicForAnyTimestampAsync();
        string deadLetters = await CreateTopicForAnyTimestampAsync();
        var builder = new StreamsBuilder($"streams-large-timestamp-{Guid.NewGuid():N}");
        builder.OnError(_ => ErrorResponse.DeadLetter(deadLetters));
        builder.Stream(input, Serializers.String, Serializers.String)
            .Select(static (_, value) => value == "bad" ? throw new FormatException("bad") : value)
            .ToTopic(output, Serializers.String, Serializers.String);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long micros = now * 1000;
        await ProduceWithTimestampsAsync(
            input, ("k", "before", now), ("k", "micros", micros), ("k", "bad", micros + 1), ("k", "after", now));

        await using RunningApp app = Start(builder.Build());
        await Assert.That(await ReadTimestampsAsync(output, 3, app.Run)).IsEquivalentTo(
            [("before", now), ("micros", micros), ("after", now)], EqualityComparer<(string, long)>.Default, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await ReadTimestampsAsync(deadLetters, 1, app.Run)).IsEquivalentTo([("bad", micros + 1)], EqualityComparer<(string, long)>.Default);
        await app.StopAsync();
    }

    [Test]
    public async Task TimestampAfterTheYear9999_IsKeptInRepartitionAndChangelogRecords()
    {
        string input = await CreateTopicForAnyTimestampAsync();
        string output = await CreateTopicForAnyTimestampAsync();
        string applicationId = $"streams-large-internal-{Guid.NewGuid():N}";
        // The coordinator creates internal topics with the broker's limit, so create them first.
        await CreateTopicForAnyTimestampAsync($"{applicationId}-counts-repartition");
        string changelog = await CreateTopicForAnyTimestampAsync($"{applicationId}-counts-changelog");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long micros = now * 1000;
        await ProduceWithTimestampsAsync(input, ("a", "word", now), ("b", "word", micros), ("c", "word", now));

        await using (RunningApp first = Start(WordCount(applicationId, input, output)))
        {
            // The count is read from the repartition topic, so its timestamp comes from there.
            foreach (string topic in new[] { output, changelog })
            {
                await Assert.That((await ReadTimestampsAsync(topic, 3, first.Run)).Select(static r => r.TimestampMs))
                    .IsEquivalentTo([now, micros, now], EqualityComparer<long>.Default, TUnit.Assertions.Enums.CollectionOrdering.Matching);
            }

            await first.StopAsync();
        }

        await using RunningApp second = Start(WordCount(applicationId, input, output));
        await ProduceWithTimestampsAsync(input, ("d", "word", micros));
        await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("word") == 4);
        await second.StopAsync();
    }

    [Test]
    public async Task DeadLetter_WritesTheConsumedHeadersAfterAProcessorChangedThem()
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string deadLetter = await CreateTopicAsync();
        var builder = new StreamsBuilder($"streams-dead-letter-{Guid.NewGuid():N}");
        builder.OnError(_ => ErrorResponse.DeadLetter(deadLetter));
        builder.Stream(input, Serializers.String, Serializers.String)
            .Process("edit-headers", static () => new HeaderEditingProcessor())
            .Select(static (_, value) => value == "bad" ? throw new FormatException() : value)
            .ToTopic(output, Serializers.String, Serializers.String);

        await using RunningApp app = Start(builder.Build());
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync())
        {
            foreach (string value in (string[])["bad", "good"])
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = input,
                    Key = "k",
                    Value = value,
                    Headers = new Headers().Add("first", "1").Add("removed", "2").Add("last", "3")
                });
            }
        }

        await Assert.That(await ReadHeadersAsync(deadLetter, "bad")).IsEqualTo("first=1,removed=2,last=3");
        await Assert.That(await ReadHeadersAsync(output, "good")).IsEqualTo("first=1,last=3,added=4");
        await app.StopAsync();

        async Task<string> ReadHeadersAsync(string topic, string expectedValue)
        {
            await using IKafkaConsumer<string, string> reader = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId($"reader-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .BuildAsync();
            reader.Subscribe(topic);

            ConsumeResult<string, string> record = (await ConsumeMessagesAsync(reader, 1)).Single();
            await Assert.That(record.Value).IsEqualTo(expectedValue);

            // Trace headers depend on which listeners other tests registered, not on the topology.
            return string.Join(',', record.Headers
                .Where(static h => h.Key is not ("traceparent" or "tracestate"))
                .Select(static h => $"{h.Key}={h.GetValueAsString()}"));
        }
    }

    [Test]
    public async Task Restart_RestoresStateFromTheChangelogAndResumesAtTheCommittedOffsets()
    {
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-restart-{Guid.NewGuid():N}";

        await using (RunningApp first = Start(WordCount(applicationId, input, output)))
        {
            await ProduceAsync(input, ("a", "one two"), ("b", "two three"));
            await ReadLatestAsync(output, latest => latest.GetValueOrDefault("two") == 2 && latest.ContainsKey("three"));
            await first.StopAsync();
        }

        // A new instance has empty stores. Counting on from 2 proves the state came back from the changelog;
        // not recounting the first records proves it resumed at the committed offsets.
        await using RunningApp second = Start(WordCount(applicationId, input, output));
        await ProduceAsync(input, ("c", "two"));

        Dictionary<string, long> counts = await ReadLatestAsync(output, latest => latest.GetValueOrDefault("two") == 3);
        await Assert.That(counts["one"]).IsEqualTo(1);
        await Assert.That(counts["three"]).IsEqualTo(1);
        await second.StopAsync();
    }

    [Test]
    public async Task PersistentState_SurvivesARestart()
    {
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-persistent-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);
        try
        {
            await using (RunningApp first = Start(
                             WordCount(applicationId, input, output),
                             b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(input, ("a", "one two"), ("b", "two three"));
                await ReadLatestAsync(output, latest => latest.GetValueOrDefault("two") == 2 && latest.ContainsKey("three"));
                await first.StopAsync();
            }

            // A clean stop leaves a checkpoint beside each task's stores.
            string[] checkpoints = Directory.GetFiles(stateDirectory, ".checkpoint", SearchOption.AllDirectories);
            await Assert.That(checkpoints.Length).IsGreaterThan(0);

            await using RunningApp second = Start(
                WordCount(applicationId, input, output),
                b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(input, ("c", "two three"));
            Dictionary<string, long> counts = await ReadLatestAsync(output, latest =>
                latest.GetValueOrDefault("two") == 3 && latest.GetValueOrDefault("three") == 2);
            await Assert.That(counts["one"]).IsEqualTo(1);
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task Restart_AfterTheNextInputRecordWasDeleted_ContinuesAtTheOldestRecordLeft()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-deleted-input-{Guid.NewGuid():N}";

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        await using (RunningApp first = Start(Build()))
        {
            await ProduceAsync(input, ("k", "a0"), ("k", "a1"));
            await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 2);
            await first.StopAsync();
        }

        // The group committed offset 2, which is b0.
        await ProduceAsync(input, ("k", "b0"), ("k", "b1"), ("k", "b2"));
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [new TopicPartition(input, 0)] = 3 });

        await using RunningApp second = Start(Build());
        List<(string Key, string Value)> records = await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 4);
        await Assert.That(string.Join(",", records.Select(static r => r.Value))).IsEqualTo("a0,a1,b1,b2");
        await second.StopAsync();
    }

    [Test]
    public async Task PersistentState_OlderThanTheStartOfItsChangelog_IsRebuiltFromTheRecordsLeft()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-old-checkpoint-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-event-count-changelog";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .Process<long, string, string>(
                    "event-count",
                    Serializers.Int64,
                    static (in Record<string, string> record, IValueState<long> count, IForwarder<string, string> forward) =>
                    {
                        if (record.Value == "clear")
                        {
                            count.Clear();
                            return;
                        }

                        count.TryGet(out long seen);
                        count.Set(seen + 1);
                        forward.Forward(record.WithValue($"{record.Key}{seen + 1}"));
                    })
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        try
        {
            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(input, ("cleared", "e"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 1);
                await first.StopAsync();
            }

            // Another instance takes the task over, so the changelog moves on from the checkpoint on disk.
            await using (RunningApp elsewhere = Start(Build()))
            {
                await ProduceAsync(input, ("cleared", "clear"), ("kept", "e"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 2);
                await elsewhere.StopAsync();
            }

            // Delete everything before the record of "kept", which includes the delete of "cleared". The
            // broker only deletes records of a topic whose cleanup policy includes delete.
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await admin.IncrementalAlterConfigsAsync(new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>>
            {
                [Admin.ConfigResource.Topic(changelog)] = [Admin.ConfigAlter.Set("cleanup.policy", "compact,delete")]
            });
            long keptOffset = await FindOffsetAsync(changelog, "kept");
            await DeleteRecordsOnceAllowedAsync(admin, new TopicPartition(changelog, 0), keptOffset);

            await using RunningApp second = Start(Build(), b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(input, ("kept", "e"), ("cleared", "e"));
            List<(string Key, string Value)> records = await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 4);

            // "kept2" needs the record that is left; "cleared1" needs the old state on disk to be gone.
            await Assert.That(string.Join(",", records.Select(static r => r.Value))).IsEqualTo("cleared1,kept1,kept2,cleared1");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task PersistentTable_KeepsItsRowsWhenOnlyUnprocessedRecordsWereDeleted()
    {
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string loaded = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-table-deleted-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            ITable<string, string> table = builder.Table(customers, "customers", Serializers.String, Serializers.String);
            table.ToStream().ToTopic(loaded, Serializers.String, Serializers.String);
            builder.Stream(orders, Serializers.String, Serializers.String)
                .LeftJoin(table, static (order, customer, found) => found ? $"{order}:{customer}" : $"{order}:none")
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        try
        {
            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(customers, ("k1", "Ada"));
                await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 1);
                await first.StopAsync();
            }

            // The checkpoint and the committed offset are both 1, and the topic then starts at 2.
            await ProduceAsync(customers, ("k2", "Bob"), ("k3", "Cy"));
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [new TopicPartition(customers, 0)] = 2 });

            await using RunningApp second = Start(Build(), b => b.UseZoneTreeState(stateDirectory));
            List<(string Key, string Value)> rows = await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 2);
            await Assert.That(string.Join(",", rows.Select(static r => r.Value))).IsEqualTo("Ada,Cy");

            await ProduceAsync(orders, ("k1", "o1"), ("k2", "o2"), ("k3", "o3"));
            List<(string Key, string Value)> joined = await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 3);
            await Assert.That(string.Join(",", joined.Select(static r => r.Value))).IsEqualTo("o1:Ada,o2:none,o3:Cy");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task PersistentTable_KeepsItsRowsWhenAnotherStoreOfTheTaskIsRebuilt()
    {
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string loaded = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-table-kept-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-order-count-changelog";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            ITable<string, string> table = builder.Table(customers, "customers", Serializers.String, Serializers.String);
            table.ToStream().ToTopic(loaded, Serializers.String, Serializers.String);
            builder.Stream(orders, Serializers.String, Serializers.String)
                .LeftJoin(table, static (order, customer, found) => found ? $"{order}:{customer}" : $"{order}:none")
                .Process<long, string, string>(
                    "order-count",
                    Serializers.Int64,
                    static (in Record<string, string> record, IValueState<long> count, IForwarder<string, string> forward) =>
                    {
                        if (record.Value.StartsWith("clear", StringComparison.Ordinal))
                        {
                            count.Clear();
                            return;
                        }

                        count.TryGet(out long seen);
                        count.Set(seen + 1);
                        forward.Forward(record.WithValue($"{record.Value}:{seen + 1}"));
                    })
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        try
        {
            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(customers, ("k1", "Ada"));
                await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 1);
                await ProduceAsync(orders, ("k1", "o1"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 1);
                await first.StopAsync();
            }

            // Another instance moves the changelog on. The table stays at its committed offset.
            await using (RunningApp elsewhere = Start(Build()))
            {
                await ProduceAsync(orders, ("k1", "clear"), ("k2", "o2"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 2);
                await elsewhere.StopAsync();
            }

            // The changelog loses the delete of "k1", and the table's topic loses a row that only the disk still has.
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await admin.IncrementalAlterConfigsAsync(new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>>
            {
                [Admin.ConfigResource.Topic(changelog)] = [Admin.ConfigAlter.Set("cleanup.policy", "compact,delete")]
            });
            await DeleteRecordsOnceAllowedAsync(admin, new TopicPartition(changelog, 0), await FindOffsetAsync(changelog, "k2"));
            await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [new TopicPartition(customers, 0)] = 1 });

            await using RunningApp second = Start(Build(), b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(orders, ("k1", "o3"), ("k2", "o4"));
            List<(string Key, string Value)> records = await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 4);

            // "Ada" needs the table's state on disk; the count of 1 after it needs the other store's to be gone.
            await Assert.That(string.Join(",", records.Select(static r => r.Value))).IsEqualTo("o1:Ada:1,o2:none:1,o3:Ada:1,o4:none:2");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    [Arguments(0, true, true, "", 3)]
    [Arguments(2, true, true, "customers,order-count", 5)]
    [Arguments(null, true, true, "customers,order-count", 5)]
    [Arguments(2, true, false, "order-count", 3)]
    [Arguments(2, false, false, "", 0)]
    public async Task PersistentState_OlderThanTheDeleteRetention_IsRebuiltWhenItsTopicMovedOn(
        int? checkpointAgeDays,
        bool ordersMoved,
        bool customersMoved,
        string expectedDiscarded,
        long expectedRestored)
    {
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string loaded = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-delete-retention-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            ITable<string, string> table = builder.Table(customers, "customers", Serializers.String, Serializers.String);
            table.ToStream().ToTopic(loaded, Serializers.String, Serializers.String);
            builder.Stream(orders, Serializers.String, Serializers.String)
                .LeftJoin(table, static (order, customer, found) => found ? $"{order}:{customer}" : $"{order}:none")
                .Process<long, string, string>(
                    "order-count",
                    Serializers.Int64,
                    static (in Record<string, string> record, IValueState<long> count, IForwarder<string, string> forward) =>
                    {
                        if (record.Value.StartsWith("clear", StringComparison.Ordinal))
                        {
                            count.Clear();
                            return;
                        }

                        count.TryGet(out long seen);
                        count.Set(seen + 1);
                        forward.Forward(record.WithValue($"{record.Value}:{seen + 1}"));
                    })
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        try
        {
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await admin.IncrementalAlterConfigsAsync(new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>>
            {
                [Admin.ConfigResource.Topic(customers)] = [Admin.ConfigAlter.Set("cleanup.policy", "compact")]
            });

            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(customers, ("k1", "Ada"));
                await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 1);
                await ProduceAsync(orders, ("k1", "o1"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 1);
                await first.StopAsync();
            }

            if (ordersMoved)
            {
                await using RunningApp elsewhere = Start(Build());
                if (customersMoved)
                {
                    await ProduceAsync(customers, ("k3", "Cy"));
                    await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 2);
                }

                await ProduceAsync(orders, ("k1", "clear"), ("k2", "o2"));
                await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 2);
                await elsewhere.StopAsync();
            }

            // Make the checkpoint older, or remove its time.
            string checkpoint = Directory.GetFiles(stateDirectory, ".checkpoint", SearchOption.AllDirectories).Single();
            string[] lines = await File.ReadAllLinesAsync(checkpoint);
            string timeLine = lines.Single(static line => line.EndsWith(" checkpoint time", StringComparison.Ordinal));
            var edited = lines.Where(line => line != timeLine).ToList();
            if (checkpointAgeDays is { } days)
            {
                long time = long.Parse(timeLine.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
                edited.Add($"{Guid.Empty:D} {time - (long)TimeSpan.FromDays(days).TotalMilliseconds} checkpoint time");
            }

            await File.WriteAllLinesAsync(checkpoint, edited);

            using var logs = new CapturingLoggerProvider();
            using ILoggerFactory loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(logs));
            await using RunningApp second = Start(Build(), b => b.UseZoneTreeState(stateDirectory).WithLoggerFactory(loggerFactory));
            await ProduceAsync(orders, ("k1", "o3"));
            int expectedOutputs = ordersMoved ? 3 : 2;
            List<(string Key, string Value)> records = await ReadAsync<string>(output, Serializers.String, records => records.Count >= expectedOutputs);
            await second.StopAsync();

            await Assert.That(records[^1].Value).IsEqualTo(ordersMoved ? "o3:Ada:1" : "o3:Ada:2");
            IEnumerable<string?> discarded = logs.Entries
                .Where(static entry => entry.EventId.Name == "LogOldStateDiscarded")
                .Select(static entry => entry.TryGetProperty("Store", out string? store) ? store : null)
                .Order(StringComparer.Ordinal);
            await Assert.That(string.Join(",", discarded)).IsEqualTo(expectedDiscarded);

            // A kept store reads only what was written since its checkpoint; a discarded one reads everything.
            long restored = logs.Entries
                .Where(static entry => entry.EventId.Name == "LogRestored")
                .Sum(static entry => entry.TryGetProperty("Records", out long count) ? count : 0);
            await Assert.That(restored).IsEqualTo(expectedRestored);
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task PersistentState_RestartWithoutAReset_RestoresNothingItAlreadyHas()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-resume-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);
        try
        {
            await using (RunningApp first = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(input, ("k", "a"), ("k", "b"), ("k", "c"));
                await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("k") == 3);
                await first.StopAsync();
            }

            using var metrics = new StreamsMetricRecorder();
            await using RunningApp second = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(input, ("k", "d"));
            await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("k") == 4);
            await second.StopAsync();
            await Assert.That(metrics.Total("dekaf.streams.records.processed")).IsEqualTo(1);
            await Assert.That(metrics.Total("dekaf.streams.records.restored")).IsEqualTo(0);
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task PersistentState_AfterAnApplicationReset_CountsFromZero()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-reset-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);
        try
        {
            await using (RunningApp first = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(input, ("k", "a"), ("k", "b"), ("k", "c"));
                await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("k") == 3);
                await first.StopAsync();
            }

            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await DeleteGroupAsync(admin, applicationId);
            await DeleteTopicAsync(admin, $"{applicationId}-counts-changelog");

            await using RunningApp second = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory));
            List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, static records => records.Count >= 6);
            await Assert.That(string.Join(",", counts.Select(static r => r.Value))).IsEqualTo("1,2,3,1,2,3");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task PersistentState_AfterAReset_IsDiscardedWhenTheNewChangelogIsLongerThanTheCheckpoint()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-reset-longer-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-counts-changelog";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);
        try
        {
            await using (RunningApp first = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(input, ("old", "a"), ("old", "b"), ("old", "c"));
                await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("old") == 3);
                await first.StopAsync();
            }

            string checkpoint = File.ReadAllText(Path.Combine(stateDirectory, applicationId, "0_0", ".checkpoint"));
            long checkpointOffset = long.Parse(checkpoint.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);

            // Only the state on disk still has "old" after this.
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            await DeleteGroupAsync(admin, applicationId);
            await DeleteTopicAsync(admin, changelog);
            await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [new TopicPartition(input, 0)] = 3 });

            // Another instance makes the new changelog longer than the old checkpoint.
            await using (RunningApp elsewhere = Start(CountPerKey(applicationId, input, output)))
            {
                await ProduceAsync(input, [.. Enumerable.Range(0, 20).Select(static i => ("new", $"v{i}"))]);
                await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("new") == 20);
                await elsewhere.StopAsync();
            }

            await Assert.That(await FindOffsetAsync(changelog, "new")).IsLessThan(checkpointOffset);
            await Assert.That(checkpointOffset).IsLessThan(20);

            await using RunningApp second = Start(CountPerKey(applicationId, input, output), b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(input, ("old", "d"), ("new", "d"));
            List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, static records => records.Count >= 25);
            await Assert.That(string.Join(",", counts.TakeLast(2).Select(static r => $"{r.Key}{r.Value}"))).IsEqualTo("old1,new21");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PersistentTable_LosesItsOldRowsWhenItsGroupOrItsTopicWasDeleted(bool deleteTopic)
    {
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string loaded = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-table-reset-{Guid.NewGuid():N}";
        string stateDirectory = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            ITable<string, string> table = builder.Table(customers, "customers", Serializers.String, Serializers.String);
            table.ToStream().ToTopic(loaded, Serializers.String, Serializers.String);
            builder.Stream(orders, Serializers.String, Serializers.String)
                .LeftJoin(table, static (order, customer, found) => found ? $"{order}:{customer}" : $"{order}:none")
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        try
        {
            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(stateDirectory)))
            {
                await ProduceAsync(customers, ("k1", "Ada"));
                await ReadAsync<string>(loaded, Serializers.String, static records => records.Count >= 1);
                await first.StopAsync();
            }

            // Either way "Ada" is only on disk after this.
            await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
            if (deleteTopic)
            {
                await DeleteTopicAsync(admin, customers);
                await admin.CreateTopicsAsync([new Admin.NewTopic { Name = customers, NumPartitions = 1, ReplicationFactor = 1 }]);
            }
            else
            {
                await DeleteGroupAsync(admin, applicationId);
                await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [new TopicPartition(customers, 0)] = 1 });
            }

            await using RunningApp second = Start(Build(), b => b.UseZoneTreeState(stateDirectory));
            await ProduceAsync(orders, ("k1", "o1"));
            List<(string Key, string Value)> joined = await ReadAsync<string>(output, Serializers.String, static records => records.Count >= 1);
            await Assert.That(joined[0].Value).IsEqualTo("o1:none");
            await second.StopAsync();
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }
        }
    }

    [Test]
    public async Task Stop_CheckpointFailureReleasesBothTaskDirectoriesAndReportsTheFailure()
    {
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-checkpoint-{Guid.NewGuid():N}";
        string root = Path.Combine(Path.GetTempPath(), applicationId);
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupByKey().Count("counts").ToStream().ToTopic(output, Serializers.String, Serializers.Int64);

        try
        {
            await using RunningApp app = Start(builder.Build(), b => b.UseZoneTreeState(root));
            await ProduceAsync(input, ("key", "value"));
            await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("key") == 1);

            string failed = Path.Combine(root, applicationId, "0_0");
            string healthy = Path.Combine(root, applicationId, "0_1");
            // Hold the temporary file so only the first task's checkpoint write fails.
            using FileStream blocked = File.Open(Path.Combine(failed, ".checkpoint.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await Assert.That(async () => await app.StopAsync()).Throws<IOException>();
            await Assert.That(app.Streams.State).IsEqualTo(KafkaStreamsState.Failed);
            await Assert.That(File.Exists(Path.Combine(failed, ".checkpoint"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(healthy, ".checkpoint"))).IsTrue();

            using FileStream first = File.Open(Path.Combine(failed, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using FileStream second = File.Open(Path.Combine(healthy, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task Start_FailureKeepsTheCheckpointOfATaskWhoseStoresWereNotOpened()
    {
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-failed-start-{Guid.NewGuid():N}";
        string root = Path.Combine(Path.GetTempPath(), applicationId);

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .GroupByKey().Count("counts").ToStream().ToTopic(output, Serializers.String, Serializers.Int64);
            return builder.Build();
        }

        try
        {
            await using (RunningApp first = Start(Build(), b => b.UseZoneTreeState(root)))
            {
                await ProduceAsync(input, ("key", "value"));
                await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("key") == 1);
                await first.StopAsync();
            }

            string[] checkpoints =
            [
                Path.Combine(root, applicationId, "0_0", ".checkpoint"),
                Path.Combine(root, applicationId, "0_1", ".checkpoint")
            ];
            string[] before = [.. checkpoints.Select(File.ReadAllText)];

            // The first task fails while it opens its store, so the second never opens one.
            var engine = new FailingStoreEngine();
            await using RunningApp second = Start(Build(), b => b.WithPersistentState(root, engine));
            await Assert.That(async () => await second.Run.WaitAsync(s_timeout)).Throws<IOException>();

            int failed = engine.FailedPartition;
            await Assert.That(File.Exists(checkpoints[failed])).IsFalse();
            await Assert.That(File.ReadAllText(checkpoints[1 - failed])).IsEqualTo(before[1 - failed]);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task TwoInstances_ShareTasksAndTheSurvivorTakesOver()
    {
        string input = await CreateTopicAsync(partitions: 4);
        string output = await CreateTopicAsync(partitions: 4);
        string applicationId = $"streams-rebalance-{Guid.NewGuid():N}";

        await using RunningApp first = Start(WordCount(applicationId, input, output));
        await ProduceAsync(input, Sentences(0, 40));
        await ReadLatestAsync(output, latest => latest.GetValueOrDefault("word") == 40);

        await using RunningApp second = Start(WordCount(applicationId, input, output));
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();

        // Both members own tasks once the first has handed some over.
        await TestWait.WaitForConditionAsync(
            async () =>
            {
                Admin.StreamsGroupDescription group = (await admin.DescribeStreamsGroupsAsync([applicationId]))[applicationId];
                return group.Members.Select(member => member.Assignment.ActiveTasks.Sum(tasks => tasks.Partitions.Count)).ToArray();
            },
            owned => owned.Length == 2 && owned.All(count => count > 0) && owned.Sum() == 8,
            maxRetries: 60,
            description: "both streams members own tasks",
            formatObserved: static owned => $"[{string.Join(", ", owned)}]");

        await ProduceAsync(input, Sentences(40, 40));
        await ReadLatestAsync(output, latest => latest.GetValueOrDefault("word") == 80);

        // The first instance leaves; its tasks move with their state, and nothing is counted twice or lost.
        await first.StopAsync();
        await ProduceAsync(input, Sentences(80, 40));
        // Exact totals for every key: a duplicate or a lost record would leave one of them off.
        Dictionary<string, long> counts = await ReadLatestAsync(output, latest =>
            latest.GetValueOrDefault("word") == 120
            && Enumerable.Range(0, 8).All(key => latest.GetValueOrDefault($"k{key}") == 15));
        await Assert.That(counts.Count).IsEqualTo(9);

        await second.StopAsync();
    }

    [Test]
    public async Task NewTask_RestoresAChangelogTransactionThatCompletesAfterTheTaskWasAssigned()
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string applicationId = $"streams-open-changelog-txn-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-counts-changelog";

        await using (RunningApp first = Start(CountPerKey(applicationId, input, output)))
        {
            await ProduceAsync(input, ("key", "value"));
            await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("key") == 1);
            await first.StopAsync();
        }

        // A previous owner's last transaction on the changelog: committed only once the next owner has the task,
        // as when the commit markers of an owner that just stopped are still being written.
        await using IKafkaProducer<string, long> previousOwner = await Kafka.CreateProducer<string, long>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"previous-owner-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithValueSerializer(Serializers.Int64)
            .BuildAsync();
        await previousOwner.InitTransactionsAsync();
        await using ITransaction<string, long> transaction = previousOwner.BeginTransaction();
        await transaction.ProduceAsync(
            new ProducerMessage<string, long> { Topic = changelog, Partition = 0, Key = "key", Value = 41 },
            CancellationToken.None);

        // Commit only once the new owner's restore has seen the open transaction, so the test fails without the wait.
        var restoreWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (entry.EventId.Name == "LogWaitingForChangelogTransactions")
            {
                restoreWaiting.TrySetResult();
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        await using RunningApp second = Start(CountPerKey(applicationId, input, output), b => b.WithLoggerFactory(loggerFactory));
        await ProduceAsync(input, ("key", "value"));
        await restoreWaiting.Task.WaitAsync(s_timeout);
        await transaction.CommitAsync();

        Dictionary<string, long> counts = await ReadLatestAsync(output, static latest => latest.GetValueOrDefault("key") == 42);
        await Assert.That(counts["key"]).IsEqualTo(42L);
        await second.StopAsync();
    }

    [Test]
    public async Task StreamTableJoinAndWindowedCount_RunOnTheBroker()
    {
        string orders = await CreateTopicAsync(partitions: 2);
        string customers = await CreateTopicAsync(partitions: 2);
        string joined = await CreateTopicAsync(partitions: 2);
        string windowed = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-join-{Guid.NewGuid():N}";

        var builder = new StreamsBuilder(applicationId);
        ITable<string, string> customerTable = builder.Table(customers, "customers", Serializers.String, Serializers.String);
        IStream<string, string> orderStream = builder.Stream(orders, Serializers.String, Serializers.String);
        orderStream
            .Join(customerTable, static (order, customer) => $"{customer}:{order}")
            .ToTopic(joined, Serializers.String, Serializers.String);
        TimeWindows windows = TimeWindows.Tumbling(TimeSpan.FromSeconds(10)).EmitOnClose();
        orderStream
            .GroupByKey()
            .WindowedBy(windows)
            .Count("orders-per-window")
            .ToStream()
            .Select(static (key, count) => count)
            .SelectKey(static (key, _) => $"{key.Key}@{key.Start}")
            .ToTopic(windowed, Serializers.String, Serializers.Int64);

        using var metrics = new StreamsMetricRecorder();
        await using RunningApp app = Start(builder.Build());
        await ProduceAsync(customers, ("c1", "Ada"));
        // The table must hold the customer before the orders are joined against it.
        await metrics.WaitForProcessedAsync(1, app.Run);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync())
        {
            foreach ((string? value, long timestamp) in new[] { ("o1", 1_000L), ("o2", 2_000L), ("o3", 11_000L) })
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = orders,
                    Key = "c1",
                    Value = value,
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
                });
            }
        }

        List<(string Key, string Value)> joinedValues = await ReadAsync<string>(joined, Serializers.String, values => values.Count >= 3);
        await Assert.That(joinedValues.Select(static r => r.Value)).IsEquivalentTo(["Ada:o1", "Ada:o2", "Ada:o3"], StringComparer.Ordinal);

        // The record at 11s closes the window [0s, 10s), which then emits its final count once.
        List<(string Key, long Value)> closed = await ReadAsync<long>(windowed, Serializers.Int64, values => values.Count >= 1);
        await Assert.That((closed[0].Key, closed[0].Value)).IsEqualTo(("c1@0", 2L));
        await app.StopAsync();
    }

    [Test]
    public async Task OpenWindow_WithOldRecords_KeepsItsStateAfterKafkaAppliedRetention(CancellationToken cancellationToken)
    {
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        string input = await CreateTopicAsync(admin, ("retention.ms", "-1"));
        string output = await CreateTopicAsync(admin, ("retention.ms", "-1"));
        string applicationId = $"streams-old-window-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-counts-changelog";
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-3);

        await ProduceAtAsync(input, old, "1", "2", "3");
        await using (RunningApp first = Start(WindowedCount(applicationId, input, output), AtLeastOnce))
        {
            await ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 3);
            await first.StopAsync();
        }

        await Assert.That(await ReadTopicConfigAsync(admin, changelog, "cleanup.policy")).IsEqualTo("compact");

        // These topics have the settings the changelog used to have. The broker checks all topics in one pass, in
        // any order. The second record is deleted by a later pass than the first, so by then the pass that
        // deleted the first one is complete and has checked the changelog too.
        for (int pass = 0; pass < 2; pass++)
        {
            string expiring = await CreateTopicAsync(admin, ("cleanup.policy", "compact,delete"), ("retention.ms", "90000000"));
            await ProduceAtAsync(expiring, old, "expired");
            await WaitForStartOffsetAsync(admin, new TopicPartition(expiring, 0), 1, cancellationToken);
        }

        await ProduceAtAsync(input, old, "4");
        await using RunningApp second = Start(WindowedCount(applicationId, input, output), AtLeastOnce);
        List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 4);

        await Assert.That(counts.Select(static r => r.Value))
            .IsEquivalentTo([1L, 2L, 3L, 4L], EqualityComparer<long>.Default, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await second.StopAsync();
    }

    [Test]
    public async Task WindowedCount_JoinsAGroupThatAnEarlierVersionCreated(CancellationToken cancellationToken)
    {
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string applicationId = $"streams-earlier-{Guid.NewGuid():N}";
        string changelog = $"{applicationId}-counts-changelog";
        Topology topology = WindowedCount(applicationId, input, output);
        await JoinAsEarlierVersionAsync(admin, topology, changelog, cancellationToken);

        await using RunningApp app = Start(topology);
        await ProduceAsync(input, ("k", "1"));
        List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 1);

        await Assert.That(counts[0].Value).IsEqualTo(1);
        await Assert.That(await ReadTopicConfigAsync(admin, changelog, "cleanup.policy")).IsEqualTo("compact,delete");
        await app.StopAsync();

        // What the documentation tells the owner of such a group to do. The group does not compare the topic itself.
        await admin.IncrementalAlterConfigsAsync(
            new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>>
            {
                [Admin.ConfigResource.Topic(changelog)] = [Admin.ConfigAlter.Set("cleanup.policy", "compact")]
            },
            cancellationToken: cancellationToken);
        // The broker applies an acknowledged change a moment later.
        await TestWait.WaitForConditionAsync(
            () => ReadTopicConfigAsync(admin, changelog, "cleanup.policy"),
            static policy => policy == "compact",
            maxRetries: 20,
            description: "the broker applies the new cleanup policy");
        await using RunningApp restarted = Start(WindowedCount(applicationId, input, output));
        await ProduceAsync(input, ("k", "2"));
        await ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 2);
        await Assert.That(await ReadTopicConfigAsync(admin, changelog, "cleanup.policy")).IsEqualTo("compact");
        await restarted.StopAsync();
    }

    [Test]
    [Arguments(2, 0)]
    [Arguments(1, 1)]
    public async Task ChangedWindowDuration_UnderTheSameApplicationId_FailsWithAnExplanation(int sizeHours, int graceHours)
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string applicationId = $"streams-changed-window-{Guid.NewGuid():N}";
        await using (RunningApp original = Start(WindowedCount(applicationId, input, output)))
        {
            await ProduceAsync(input, ("k", "1"));
            await ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 1);
            await original.StopAsync();
        }

        TimeWindows windows = TimeWindows.Tumbling(TimeSpan.FromHours(sizeHours)).WithGrace(TimeSpan.FromHours(graceHours));
        await using RunningApp changed = Start(WindowedCount(applicationId, input, output, windows));

        StreamsException? failure = await Assert.That(async () => await changed.Run.WaitAsync(s_timeout)).Throws<StreamsException>();
        await Assert.That(failure!.Message).Contains("rejected the topology");
    }

    [Test]
    public async Task InternalTopicConfig_LetsARecordFromTheFutureThrough(CancellationToken cancellationToken)
    {
        const string Setting = "message.timestamp.after.max.ms";
        string unlimited = long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        string input = await CreateTopicAsync(admin, (Setting, unlimited));
        string output = await CreateTopicAsync(admin, (Setting, unlimited));
        string applicationId = $"streams-future-{Guid.NewGuid():N}";
        var builder = new StreamsBuilder(applicationId);
        builder.WithInternalTopicConfig(Setting, unlimited);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupBy(static (_, value) => value, Serializers.String, Serializers.String)
            .Count("counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);

        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await using RunningApp app = Start(builder.Build());
        await ProduceAtAsync(input, DateTimeOffset.UtcNow.AddHours(2), "word");

        // ReadAsync would only time out if the application stopped.
        Task<List<(string Key, long Value)>> read = ReadAsync<long>(output, Serializers.Int64, static records => records.Count == 1);
        await await Task.WhenAny(read, app.Run);
        await Assert.That((await read)[0]).IsEqualTo(("word", 1L));
        await app.StopAsync();
    }

    [Test]
    public async Task Count_SkipsTombstonesReadThroughARepartitionTopic(CancellationToken cancellationToken)
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-null-values-{Guid.NewGuid():N}";
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupBy(static (key, _) => key, Serializers.String, Serializers.String)
            .Count("counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await using RunningApp app = Start(builder.Build());
        await ProduceAsync(input, ("k", "a"), ("k", null!), ("k", "b"), ("end", "c"));

        // The last record marks the end of the input, so an extra count for the tombstone would be read before it.
        List<(string Key, long Value)> counts = await ReadAsync<long>(output, Serializers.Int64, static records => records[^1].Key == "end");
        await Assert.That(counts).IsEquivalentTo(
            [("k", 1L), ("k", 2L), ("end", 1L)], EqualityComparer<(string, long)>.Default, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await app.StopAsync();
    }

    [Test]
    public async Task Deletes_AreWrittenAsTombstonesAndStayDeletedAfterARestart()
    {
        string events = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-deletes-{Guid.NewGuid():N}";

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            ITable<string, string> customerTable = builder.Table(customers, "customers", Serializers.String, Serializers.String);
            builder.Stream(events, Serializers.String, Serializers.String)
                // Counts events per key in a changelog-backed state value; "clear" deletes it.
                .Process<long, string, string>(
                    "event-count",
                    Serializers.Int64,
                    static (in Record<string, string> record, IValueState<long> count, IForwarder<string, string> forward) =>
                    {
                        if (record.Value == "clear")
                        {
                            count.Clear();
                            return;
                        }

                        count.TryGet(out long seen);
                        count.Set(seen + 1);
                        forward.Forward(record.WithValue($"{seen + 1}"));
                    })
                .Repartition("by-key", Serializers.String, Serializers.String)
                .LeftJoin(customerTable, static (count, customer, found) => found ? $"{customer}:{count}" : $"none:{count}")
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        using (var metrics = new StreamsMetricRecorder())
        await using (RunningApp first = Start(Build()))
        {
            await ProduceAsync(customers, ("k", "Ada"));
            await metrics.WaitForProcessedAsync(1, first.Run);
            await ProduceAsync(events, ("k", "e"), ("k", "e"), ("k", "clear"));
            List<(string Key, string Value)> before = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 2);
            await Assert.That(before.Select(static r => r.Value)).IsEquivalentTo(["Ada:1", "Ada:2"], StringComparer.Ordinal);

            // The customer, three events and two repartitioned counts come before the delete, which the table
            // must apply before the instance stops.
            await metrics.WaitForProcessedAsync(6, first.Run);
            await ProduceAsync(customers, ("k", null!));
            await metrics.WaitForProcessedAsync(7, first.Run);
            await first.StopAsync();
        }

        // Both stores are rebuilt from Kafka. A delete restored as an empty value would count on from a
        // broken state value and would still find a customer.
        await using RunningApp second = Start(Build());
        await ProduceAsync(events, ("k", "e"));
        List<(string Key, string Value)> after = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 3);
        await Assert.That(after[2].Value).IsEqualTo("none:1");
        await second.StopAsync();
    }

    [Test]
    public async Task SkippedTableRecord_StaysOutOfTheTableAfterARestart()
    {
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-bad-table-record-{Guid.NewGuid():N}";

        (Topology Topology, Task Skipped) Build()
        {
            var skipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = new StreamsBuilder(applicationId);
            ITable<string, long> customerTable = builder.Table(customers, "customers-store", Serializers.String, Serializers.Int64);
            builder.Stream(orders, Serializers.String, Serializers.String)
                .Join(customerTable, static (order, customer) => $"{order}:{customer}")
                .ToTopic(output, Serializers.String, Serializers.String);
            builder.OnError(error =>
            {
                if (error.Topic == customers && error.Offset == 1)
                {
                    skipped.TrySetResult();
                    return ErrorResponse.Continue;
                }

                return ErrorResponse.Fail;
            });
            return (builder.Build(), skipped.Task);
        }

        await using (IKafkaProducer<string, long> producer = await Kafka.CreateProducer<string, long>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync())
        {
            await producer.ProduceAsync(customers, "k", 42L);
        }

        await ProduceAsync(customers, ("k", "bad"));

        (Topology topology, Task skippedWhileProcessing) = Build();
        await using (RunningApp first = Start(topology))
        {
            // The bad record follows the good one, so the table holds 42 once it was skipped.
            await skippedWhileProcessing.WaitAsync(s_timeout);
            await ProduceAsync(orders, ("k", "order1"));
            List<(string Key, string Value)> before = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 1);
            await Assert.That(before[0].Value).IsEqualTo("order1:42");
            await first.StopAsync();
        }

        (Topology restartedTopology, Task skippedWhileRestoring) = Build();
        await using RunningApp second = Start(restartedTopology);
        await ProduceAsync(orders, ("k", "order2"));
        await skippedWhileRestoring.WaitAsync(s_timeout);
        List<(string Key, string Value)> after = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 2);
        await Assert.That(after.Select(static r => r.Value)).IsEquivalentTo(["order1:42", "order2:42"], StringComparer.Ordinal);
        await second.StopAsync();
    }

    [Test]
    public async Task TableKeyInAnotherEncoding_IsFoundAfterARestart()
    {
        // The table's serializer writes this key without the space.
        const string Key = """{"id": 1}""";
        string orders = await CreateTopicAsync(partitions: 1);
        string customers = await CreateTopicAsync(partitions: 1);
        string applied = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-table-key-encoding-{Guid.NewGuid():N}";

        Topology Build()
        {
            var key = new JsonSerializer<StreamsCustomerKey>(StreamsRuntimeJsonContext.Default.StreamsCustomerKey);
            var builder = new StreamsBuilder(applicationId);
            ITable<StreamsCustomerKey, string> customerTable = builder.Table(customers, "customers-store", key, Serializers.String);
            customerTable.ToStream().ToTopic(applied, key, Serializers.String);
            builder.Stream(orders, key, Serializers.String)
                .LeftJoin(customerTable, static (order, customer, found) => found ? $"{order}:{customer}" : $"{order}:not found")
                .ToTopic(output, key, Serializers.String);
            return builder.Build();
        }

        await ProduceAsync(customers, (Key, "Ada"));
        await using (RunningApp first = Start(Build()))
        {
            // The table forwards a record after it stored it, so the order below finds the customer.
            await ReadAsync<string>(applied, Serializers.String, static records => records.Count >= 1);
            await ProduceAsync(orders, (Key, "order1"));
            List<(string Key, string Value)> before = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 1);
            await Assert.That(before[0].Value).IsEqualTo("order1:Ada");
            await first.StopAsync();
        }

        await using RunningApp second = Start(Build());
        await ProduceAsync(orders, (Key, "order2"));
        List<(string Key, string Value)> after = await ReadAsync<string>(output, Serializers.String, records => records.Count >= 2);
        await Assert.That(after[1].Value).IsEqualTo("order2:Ada");
        await second.StopAsync();
    }

    [Test]
    public async Task ChangedTopology_UnderTheSameApplicationId_FailsWithAnExplanation()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-changed-{Guid.NewGuid():N}";

        await using (RunningApp original = Start(WordCount(applicationId, input, output)))
        {
            await ProduceAsync(input, ("a", "one"));
            await ReadLatestAsync(output, latest => latest.ContainsKey("one"));
            await original.StopAsync();
        }

        var changed = new StreamsBuilder(applicationId);
        changed.Stream(input, Serializers.String, Serializers.String)
            .GroupByKey()
            .Count("other-counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);

        await using RunningApp app = Start(changed.Build());
        StreamsException? failure = await Assert.That(async () => await app.Run.WaitAsync(s_timeout)).Throws<StreamsException>();
        await Assert.That(failure!.Message).Contains("topology");
        await Assert.That(app.Streams.State).IsEqualTo(KafkaStreamsState.Failed);
    }

    [Test]
    public async Task MergedTopicsOfDifferentSizes_GetNoTasksUntilTheyAreRepartitioned()
    {
        string small = await CreateTopicAsync(partitions: 1);
        string large = await CreateTopicAsync(partitions: 3);
        string output = await CreateTopicAsync(partitions: 3);
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();

        // Merged as they are, the same key could land in different tasks, so the coordinator holds the
        // group back instead of assigning tasks.
        string mismatchedId = $"streams-merge-{Guid.NewGuid():N}";
        var mismatched = new StreamsBuilder(mismatchedId);
        mismatched.Stream(small, Serializers.String, Serializers.String)
            .Merge(mismatched.Stream(large, Serializers.String, Serializers.String))
            .ToTopic(output, Serializers.String, Serializers.String);
        await using (RunningApp blocked = Start(mismatched.Build()))
        {
            // The group exists only after the member's first heartbeat, so an early poll can see
            // GroupIdNotFound; count that as no members yet.
            await TestWait.WaitForConditionAsync(
                async () =>
                {
                    try
                    {
                        return (await admin.DescribeStreamsGroupsAsync([mismatchedId]))[mismatchedId].Members.Count;
                    }
                    catch (Errors.GroupException exception) when (exception.ErrorCode == ErrorCode.GroupIdNotFound)
                    {
                        return 0;
                    }
                },
                static memberCount => memberCount == 1,
                maxRetries: 60,
                description: "the member joined");
            await Task.Delay(TimeSpan.FromSeconds(3));
            IReadOnlyList<Admin.StreamsGroupMemberDescription> members = (await admin.DescribeStreamsGroupsAsync([mismatchedId]))[mismatchedId].Members;
            await Assert.That(members.Sum(static member => member.Assignment.ActiveTasks.Count)).IsEqualTo(0);
            await blocked.StopAsync();
        }

        // Repartitioning the small side gives both inputs of the merge the same shape.
        var builder = new StreamsBuilder($"streams-merge-{Guid.NewGuid():N}");
        builder.Stream(large, Serializers.String, Serializers.String)
            .Merge(builder.Stream(small, Serializers.String, Serializers.String)
                .Repartition("small-by-key", Serializers.String, Serializers.String))
            .GroupByKey()
            .Count("merged-counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);
        await using RunningApp app = Start(builder.Build());
        await ProduceAsync(small, Sentences(0, 8));
        await ProduceAsync(large, Sentences(8, 24));

        // One combined count per key across both topics.
        Dictionary<string, long> counts = await ReadLatestAsync(output, static latest =>
            latest.Count == 8 && latest.Values.All(static count => count == 4));
        await Assert.That(counts.Count).IsEqualTo(8);
        await app.StopAsync();
    }

    [Test]
    public async Task FencedMember_DiscardsItsUncommittedWorkAndRecoversExactlyOnce()
    {
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 2);
        string applicationId = $"streams-fenced-{Guid.NewGuid():N}";

        await using RunningApp app = Start(WordCount(applicationId, input, output));
        await ProduceAsync(input, Sentences(0, 40));
        await ReadLatestAsync(output, latest => latest.GetValueOrDefault("word") == 40);

        // Remove the member behind its back, as a session expiry would. It keeps processing until a
        // heartbeat or a commit tells it; that work must be discarded and redone from committed state.
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        string memberId = (await admin.DescribeStreamsGroupsAsync([applicationId]))[applicationId].Members.Single().MemberId;
        await ForceLeaveAsync(applicationId, memberId);
        await ProduceAsync(input, Sentences(40, 40));

        Dictionary<string, long> counts = await ReadLatestAsync(output, latest =>
            latest.GetValueOrDefault("word") == 80
            && Enumerable.Range(0, 8).All(key => latest.GetValueOrDefault($"k{key}") == 10));
        await Assert.That(counts.Count).IsEqualTo(9);

        Admin.StreamsGroupMemberDescription rejoined = (await admin.DescribeStreamsGroupsAsync([applicationId]))[applicationId].Members.Single();
        await Assert.That(rejoined.Assignment.ActiveTasks.Sum(static tasks => tasks.Partitions.Count)).IsEqualTo(4);
        await app.StopAsync();
    }

    [Test]
    public async Task SourceReader_ResetWhileARecordArrives_ReadsEveryRecordAgain(CancellationToken cancellationToken)
    {
        const int Partitions = 4;
        string input = await CreateTopicAsync(Partitions);
        await ProduceAsync(input, Sentences(0, 1_000));

        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> consumer = await client
            .CreateConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>()
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(Serializers.RawBytes)
            .WithValueDeserializer(Serializers.RawBytes)
            .BuildAsync(cancellationToken);
        var kafkaConsumer = (KafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>)consumer;
        await using var reader = new SourceReader(consumer);
        List<TopicPartition> partitions = [.. Enumerable.Range(0, Partitions).Select(partition => new TopicPartition(input, partition))];
        List<TopicPartitionOffset> start = [.. partitions.Select(static partition => new TopicPartitionOffset(partition.Topic, partition.Partition, 0))];
        var random = new Random(4485);
        await reader.AssignAsync(start);

        // As after an aborted commit: the partitions are given up and read again from the same offsets, at the
        // moment when fetched records reach the pending read.
        for (int round = 0; round < 100; round++)
        {
            Task<bool> read = reader.ReadAsync(cancellationToken);
            long deadline = Environment.TickCount64 + 1_000;
            while (!read.IsCompleted
                   && kafkaConsumer.CaptureDiagnosticSnapshot().PrefetchBufferDepth == 0
                   && Environment.TickCount64 < deadline)
            {
                Thread.SpinWait(5);
            }

            Thread.SpinWait(random.Next(300));
            await reader.UnassignAsync(partitions);
            await reader.AssignAsync(start);
        }

        long[] next = new long[Partitions];
        while (next.Sum() < 1_000)
        {
            Task<bool> read = reader.ReadAsync(cancellationToken);
            await Assert.That(await read.WaitAsync(s_timeout, cancellationToken)).IsTrue();
            reader.Take();
            ConsumeRawBatch batch = reader.Current;
            var offsets = new List<long>();
            foreach (ConsumeRawRecord record in batch)
            {
                offsets.Add(record.Offset);
            }

            foreach (long offset in offsets)
            {
                await Assert.That(offset).IsEqualTo(next[batch.Partition]++);
            }
        }
    }

    [Test]
    public async Task DroppedRecordsMetric_CountsOperatorDropsOncePerCompletedCommit(CancellationToken cancellationToken)
    {
        string input = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-dropped-{Guid.NewGuid():N}";
        var builder = new StreamsBuilder(applicationId);
        builder.OnError(static _ => ErrorResponse.Continue);
        builder.Stream(input, Serializers.String, Serializers.String)
            .Select(static (_, value) => value == "poison" ? throw new InvalidOperationException("poison") : value)
            .GroupByKey()
            .Count("counts");

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        using var metrics = new StreamsMetricRecorder();
        await using RunningApp app = Start(builder.Build());

        // The record skipped by OnError is processed but not dropped by an operator.
        await ProduceAsync(input, (null!, "dropped"), ("k", "poison"), ("k", "counted"));
        await metrics.WaitForProcessedAsync(3, app.Run);
        await ProduceAsync(input, (null!, "dropped"));
        await metrics.WaitForProcessedAsync(4, app.Run);
        await app.StopAsync();

        await Assert.That(metrics.Total("dekaf.streams.records.dropped")).IsEqualTo(2);
        await Assert.That(metrics.Total("dekaf.streams.records.processed")).IsEqualTo(4);
    }

    [Test]
    [Arguments(ProcessingGuarantee.ExactlyOnce)]
    [Arguments(ProcessingGuarantee.AtLeastOnce)]
    public async Task DroppedRecordsMetric_AbortedCommit_CountsTheReprocessedRecordOnce(
        ProcessingGuarantee guarantee,
        CancellationToken cancellationToken)
    {
        string input = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-dropped-abort-{Guid.NewGuid():N}";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int attempts = 0;
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .Select((_, value) =>
            {
                // Hold the first attempt until the member is removed, so the commit that follows it is aborted.
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    reached.SetResult();
                    if (!release.Wait(s_timeout))
                    {
                        throw new TimeoutException("The test did not release the first attempt.");
                    }
                }

                return value;
            })
            .GroupByKey()
            .Count("counts");

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        using var metrics = new StreamsMetricRecorder();

        // A commit is due as soon as the record is processed, before the thread looks at its membership again.
        await using RunningApp app = Start(
            builder.Build(),
            b => b.WithProcessingGuarantee(guarantee).WithCommitInterval(TimeSpan.FromMilliseconds(1)));
        try
        {
            await ProduceAsync(input, (null!, "dropped"));
            await reached.Task.WaitAsync(s_timeout, cancellationToken);
            string memberId = (await admin.DescribeStreamsGroupsAsync([applicationId], cancellationToken: cancellationToken))[applicationId].Members.Single().MemberId;
            await ForceLeaveAsync(applicationId, memberId);
        }
        finally
        {
            release.Set();
        }

        await metrics.WaitForProcessedAsync(1, app.Run);
        await app.StopAsync();

        // The rebuilt task can abort again until a heartbeat reports the removal, so only a minimum is known.
        await Assert.That(Volatile.Read(ref attempts)).IsGreaterThanOrEqualTo(2);
        await Assert.That(metrics.Total("dekaf.streams.commits.aborted")).IsGreaterThanOrEqualTo(1);
        await Assert.That(metrics.Total("dekaf.streams.records.processed")).IsEqualTo(1);
        await Assert.That(metrics.Total("dekaf.streams.records.dropped")).IsEqualTo(1);
    }

    [Test]
    public async Task ProcessingFailure_StopsTheInstanceAndARestartCountsEveryRecordOnce()
    {
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-poison-{Guid.NewGuid():N}";
        bool skipPoison = false;

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            builder.OnError(_ => Volatile.Read(ref skipPoison) ? ErrorResponse.Continue : ErrorResponse.Fail);
            builder.Stream(input, Serializers.String, Serializers.String)
                .Select(static (_, value) => value == "poison" ? throw new InvalidOperationException("poison") : value)
                .GroupByKey()
                .Count("counts")
                .ToStream()
                .ToTopic(output, Serializers.String, Serializers.Int64);
            return builder.Build();
        }

        // The good records and the poison record are fetched together, so the counts they produced are
        // still uncommitted when the failure aborts the transaction.
        await ProduceAsync(input, [.. Enumerable.Range(0, 20).Select(static i => ("k", $"v{i}")), ("k", "poison")]);
        await using (RunningApp failing = Start(Build()))
        {
            StreamsException? failure = await Assert.That(async () => await failing.Run.WaitAsync(s_timeout)).Throws<StreamsException>();
            await Assert.That(failure!.InnerException).IsTypeOf<InvalidOperationException>();
            await Assert.That(failing.Streams.State).IsEqualTo(KafkaStreamsState.Failed);
        }

        Volatile.Write(ref skipPoison, true);
        await using RunningApp recovered = Start(Build());
        await ProduceAsync(input, ("k", "after"));

        // 20 good records before the poison record and one after it, each counted once.
        Dictionary<string, long> counts = await ReadLatestAsync(output, latest => latest.GetValueOrDefault("k") >= 21);
        await Assert.That(counts["k"]).IsEqualTo(21);
        await recovered.StopAsync();
    }

    [Test]
    public async Task SlowRecords_CommitWithinTheTransactionTimeoutAndAreProcessedOnce(CancellationToken cancellationToken)
    {
        // The broker looks for expired transactions every 10 seconds, so the slow records must take longer
        // than that plus the transaction timeout. They start in the middle of the batch.
        const int FastRecords = 50;
        const int SlowRecords = 100;
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-slow-{Guid.NewGuid():N}";
        var processed = new ConcurrentQueue<string>();
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .Peek((_, value) =>
            {
                processed.Enqueue(value);
                if (processed.Count > FastRecords)
                {
                    Thread.Sleep(150);
                }
            })
            .ToTopic(output, Serializers.String, Serializers.String);

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        string[] values = [.. Enumerable.Range(0, FastRecords + SlowRecords).Select(static i => $"v{i}")];
        await ProduceAsync(input, [.. values.Select(static value => ("k", value))]);
        using var metrics = new StreamsMetricRecorder();
        await using RunningApp app = Start(builder.Build(), static b => b.WithTransactionTimeout(TimeSpan.FromSeconds(2)));

        List<(string Key, string Value)> committed = await ReadAsync(output, Serializers.String, records => records.Count == values.Length);
        await app.StopAsync();

        await Assert.That(committed.Select(static record => record.Value)).IsEquivalentTo(values, StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(processed).IsEquivalentTo(values, StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(metrics.Total("dekaf.streams.commits.aborted")).IsEqualTo(0);
    }

    [Test]
    [Arguments(ProcessingGuarantee.ExactlyOnce)]
    [Arguments(ProcessingGuarantee.AtLeastOnce)]
    public async Task Stop_InTheMiddleOfABatch_LeavesTheRestForTheNextStart(ProcessingGuarantee guarantee, CancellationToken cancellationToken)
    {
        const int StopAt = 10;
        string input = await CreateTopicAsync(partitions: 1);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-stop-{Guid.NewGuid():N}";
        var processed = new ConcurrentQueue<string>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        Topology Build()
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .Peek((_, value) =>
                {
                    processed.Enqueue(value);
                    if (processed.Count == StopAt)
                    {
                        // Hold this record until the application is cancelled.
                        reached.SetResult();
                        if (!release.Wait(s_timeout))
                        {
                            throw new TimeoutException("The test did not release the record.");
                        }
                    }
                })
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        string[] values = [.. Enumerable.Range(0, 100).Select(static i => $"v{i}")];
        await ProduceAsync(input, [.. values.Select(static value => ("k", value))]);

        await using (RunningApp first = Start(Build(), b => b.WithProcessingGuarantee(guarantee)))
        {
            try
            {
                await reached.Task.WaitAsync(s_timeout, cancellationToken);
                await first.CancelAsync();
            }
            finally
            {
                release.Set();
            }

            await first.StopAsync().WaitAsync(s_timeout, cancellationToken);
        }

        await Assert.That(processed.Count).IsEqualTo(StopAt);

        await using RunningApp second = Start(Build(), b => b.WithProcessingGuarantee(guarantee));
        List<(string Key, string Value)> committed = await ReadAsync(output, Serializers.String, records => records.Count == values.Length);
        await second.StopAsync();

        await Assert.That(committed.Select(static record => record.Value)).IsEquivalentTo(values, StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(processed).IsEquivalentTo(values, StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 0)]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 1)]
    [Arguments(ProcessingGuarantee.AtLeastOnce, 0)]
    [Arguments(ProcessingGuarantee.AtLeastOnce, 1)]
    public async Task Rebalance_InTheMiddleOfABatch_MovesTheTaskBeforeTheBatchEnds(
        ProcessingGuarantee guarantee,
        int heldPartition,
        CancellationToken cancellationToken)
    {
        // The assignor decides which task moves, so the batch belongs to each partition in turn: in one case its
        // task moves, in the other it stays.
        const int HoldAt = 10;
        const int RecordsPerPartition = 300;
        const int Limit = 150;
        string input = await CreateTopicAsync(partitions: 2);
        string output = await CreateTopicAsync(partitions: 1);
        string applicationId = $"streams-move-{Guid.NewGuid():N}";
        var first = new ConcurrentQueue<string>();
        var second = new ConcurrentQueue<string>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moved = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        Topology Build(Action<string> process)
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .Peek((_, value) => process(value))
                .ToTopic(output, Serializers.String, Serializers.String);
            return builder.Build();
        }

        void ProcessFirst(string value)
        {
            first.Enqueue(value);
            if (first.Count == HoldAt)
            {
                // Hold this record until the coordinator has changed the assignment.
                reached.SetResult();
                if (!release.Wait(s_timeout, cancellationToken))
                {
                    throw new TimeoutException("The test did not release the record.");
                }
            }
            else if (first.Count > HoldAt && !moved.Task.IsCompleted)
            {
                Thread.Sleep(100);
            }
        }

        void ProcessSecond(string value)
        {
            second.Enqueue(value);
            moved.TrySetResult(first.Count);
        }

        static string[] Values(int partition)
        {
            return [.. Enumerable.Range(0, RecordsPerPartition).Select(i => $"p{partition}-{i}")];
        }

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await ProduceToPartitionAsync(input, heldPartition, Values(heldPartition));
        await using RunningApp firstApp = Start(Build(ProcessFirst), b => b.WithProcessingGuarantee(guarantee));
        try
        {
            await reached.Task.WaitAsync(s_timeout, cancellationToken);

            // Written only now, so the first instance has not processed any of them if this partition moves.
            await ProduceToPartitionAsync(input, 1 - heldPartition, Values(1 - heldPartition));
            await using RunningApp secondApp = Start(Build(ProcessSecond), b => b.WithProcessingGuarantee(guarantee));
            await TestWait.WaitForConditionAsync(
                async () =>
                {
                    Admin.StreamsGroupDescription group = (await admin.DescribeStreamsGroupsAsync([applicationId]))[applicationId];
                    return group.Members.Select(static member => member.Assignment.ActiveTasks.Sum(static tasks => tasks.Partitions.Count)).ToArray();
                },
                static tasks => tasks.Length == 2 && tasks.All(static count => count <= 1),
                maxRetries: 60,
                description: "the coordinator takes a task from the first instance",
                formatObserved: static tasks => $"[{string.Join(", ", tasks)}]");
            release.Set();

            // The new owner is told with its next heartbeat, up to five seconds after the task was given up.
            int processedBeforeMove = await moved.Task.WaitAsync(s_timeout, cancellationToken);
            await Assert.That(processedBeforeMove).IsLessThan(Limit);

            string[] expected = [.. Values(0), .. Values(1)];
            List<(string Key, string Value)> committed = await ReadAsync(output, Serializers.String, records => records.Count == expected.Length);
            await firstApp.StopAsync();
            await secondApp.StopAsync();

            await Assert.That(committed.Select(static record => record.Value)).IsEquivalentTo(expected, StringComparer.Ordinal);
            await Assert.That(first.Concat(second)).IsEquivalentTo(expected, StringComparer.Ordinal);
        }
        finally
        {
            release.Set();
        }
    }

    [Test]
    public async Task TwoThreads_RunAsTwoMembersOfOneInstance()
    {
        string input = await CreateTopicAsync(partitions: 4);
        string output = await CreateTopicAsync(partitions: 4);
        string applicationId = $"streams-threads-{Guid.NewGuid():N}";

        await using RunningApp app = Start(WordCount(applicationId, input, output), static b => b.WithThreads(2));
        await ProduceAsync(input, Sentences(0, 80));
        Dictionary<string, long> counts = await ReadLatestAsync(output, latest =>
            latest.GetValueOrDefault("word") == 80
            && Enumerable.Range(0, 8).All(key => latest.GetValueOrDefault($"k{key}") == 10));
        await Assert.That(counts.Count).IsEqualTo(9);

        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using Admin.IAdminClient admin = client.CreateAdminClient().Build();
        int[] owned = await TestWait.WaitForConditionAsync(
            async () =>
            {
                Admin.StreamsGroupDescription group = (await admin.DescribeStreamsGroupsAsync([applicationId]))[applicationId];
                return group.Members.Select(member => member.Assignment.ActiveTasks.Sum(tasks => tasks.Partitions.Count)).ToArray();
            },
            static tasks => tasks.Length == 2 && tasks.All(static count => count > 0) && tasks.Sum() == 8,
            maxRetries: 60,
            description: "both threads own tasks",
            formatObserved: static tasks => $"[{string.Join(", ", tasks)}]");
        await Assert.That(owned.Length).IsEqualTo(2);
        await app.StopAsync();
    }

    [Test]
    public async Task StaticInstance_RestartedWithinTheSessionTimeout_KeepsItsTasks(CancellationToken cancellationToken)
    {
        const int Partitions = 6;
        const int RecordsPerRound = 10;
        string input = await CreateTopicAsync(Partitions);
        string output = await CreateTopicAsync();
        string applicationId = $"streams-static-{Guid.NewGuid():N}";
        var processedByOther = new ConcurrentQueue<string>();

        Topology Build(Action<string> process)
        {
            var builder = new StreamsBuilder(applicationId);
            builder.Stream(input, Serializers.String, Serializers.String)
                .Peek((key, _) => process(key))
                .GroupByKey()
                .Count("counts")
                .ToStream()
                .ToTopic(output, Serializers.String, Serializers.Int64);
            return builder.Build();
        }

        RunningApp StartRestarting()
        {
            return Start(
                Build(static _ =>
                {
                }),
                static b => b.WithInstanceId("restarting").WithThreads(2)
            );
        }

        // The key names the partition, so the records an instance processes show which tasks it ran.
        async Task ProduceRoundAsync()
        {
            for (int partition = 0; partition < Partitions; partition++)
            {
                await ProduceToPartitionAsync(input, partition, [.. Enumerable.Repeat("v", RecordsPerRound)], $"p{partition}");
            }
        }

        Task ReadCountsAsync(int rounds, IEnumerable<string> keys)
        {
            return ReadLatestAsync(output, latest => keys.All(key => latest.GetValueOrDefault(key) == rounds * RecordsPerRound));
        }

        string[] allKeys = [.. Enumerable.Range(0, Partitions).Select(static partition => $"p{partition}")];
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        // The test broker expires a streams member after two seconds, which a restart on a busy machine can exceed.
        await SetSessionTimeoutAsync(admin, applicationId, TimeSpan.FromSeconds(60), cancellationToken);

        await using RunningApp other = Start(Build(processedByOther.Enqueue), static b => b.WithInstanceId("other"));
        await using RunningApp beforeRestart = StartRestarting();
        await ProduceRoundAsync();
        await ReadCountsAsync(1, allKeys);

        // Each thread is a static member of its own, named after the instance and the thread number.
        string[] members = ["other-0", "restarting-0", "restarting-1"];
        Admin.StreamsGroupDescription settled = await WaitForSettledTasksAsync(admin, applicationId, members, Partitions);
        Dictionary<string, string> tasks = ActiveTasksByInstance(settled);
        await Assert.That(tasks.Values.All(static owned => owned.Length > 0)).IsTrue();
        string[] otherKeys = [.. settled.Members.Single(static member => member.InstanceId == "other-0")
            .Assignment.ActiveTasks.SelectMany(static set => set.Partitions).Select(static partition => $"p{partition}")];
        // Until the group settled, the other instance could own any task. From here on it must keep to its own.
        processedByOther.Clear();

        await beforeRestart.StopAsync();
        await ProduceRoundAsync();
        await ReadCountsAsync(2, otherKeys);

        // A task can only move in a new group epoch, so an unchanged one means that none moved and came back.
        Admin.StreamsGroupDescription whileStopped = (await admin.DescribeStreamsGroupsAsync([applicationId], cancellationToken: cancellationToken))[applicationId];
        await Assert.That(whileStopped.GroupEpoch).IsEqualTo(settled.GroupEpoch);
        await Assert.That(ActiveTasksByInstance(whileStopped)).IsEquivalentTo(tasks, EqualityComparer<KeyValuePair<string, string>>.Default);

        await using RunningApp afterRestart = StartRestarting();
        await ProduceRoundAsync();
        await ReadCountsAsync(3, allKeys);
        Admin.StreamsGroupDescription restarted = await WaitForSettledTasksAsync(admin, applicationId, members, Partitions);
        await Assert.That(ActiveTasksByInstance(restarted)).IsEquivalentTo(tasks, EqualityComparer<KeyValuePair<string, string>>.Default);

        await afterRestart.StopAsync();
        await other.StopAsync();
        await Assert.That(processedByOther.Distinct()).IsEquivalentTo(otherKeys, StringComparer.Ordinal);

        // Both instances have stopped, so the marker is the last record. Every count before it appears once.
        await using (IKafkaProducer<string, long> producer = await Kafka.CreateProducer<string, long>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(output, "end", 0, cancellationToken);
        }

        List<(string Key, long Value)> counts = await ReadAsync(output, Serializers.Int64, static records => records[^1].Key == "end");
        foreach (string key in allKeys)
        {
            await Assert.That(counts.Where(record => record.Key == key).Select(static record => record.Value))
                .IsEquivalentTo(Enumerable.Range(1, 3 * RecordsPerRound).Select(static count => (long)count), EqualityComparer<long>.Default);
        }
    }

    [Test]
    public async Task StaticInstance_RestartedAfterACrash_WaitsUntilItsInstanceIdIsReleased(CancellationToken cancellationToken)
    {
        string input = await CreateTopicAsync();
        string output = await CreateTopicAsync();
        string applicationId = $"streams-static-crash-{Guid.NewGuid():N}";
        Topology topology = CountPerKey(applicationId, input, output);
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, applicationId, cancellationToken);
        await SetSessionTimeoutAsync(admin, applicationId, TimeSpan.FromSeconds(10), cancellationToken);
        await ProduceAsync(input, ("a", "v"));

        // Like a crashed process, this member stops its heartbeats without telling the coordinator.
        await using KafkaClient client = Kafka.Connect(KafkaContainer.BootstrapServers);
        await using IStreamsGroupMember crashed = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = applicationId,
            InstanceId = "crashed-0"
        });
        await crashed.InitializeAsync(cancellationToken);
        await crashed.JoinAsync(
            new StreamsGroupMemberUpdate
            {
                Topology = topology.ToStreamsGroupTopology(),
                ActiveTasks = [],
                StandbyTasks = [],
                WarmupTasks = [],
                ProcessId = "crashed-process",
                ClientTags = []
            },
            cancellationToken);
        await crashed.CloseAsync(
            new StreamsGroupCloseOptions { GroupMembershipOperation = StreamsGroupMembershipOperation.RemainInGroup },
            cancellationToken);

        // One join attempt ends long before the session does, as with the defaults: 30 against 45 seconds.
        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var streams = new KafkaStreams(topology, new StreamsConfig
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            InstanceId = "crashed",
            RebalanceTimeout = TimeSpan.FromSeconds(1),
            LoggerFactory = loggerFactory
        });
        var stop = new CancellationTokenSource();
        await using var app = new RunningApp(streams, streams.RunAsync(stop.Token), stop);
        Task<Dictionary<string, long>> read = ReadLatestAsync(output, static latest => latest.GetValueOrDefault("a") == 1);
        if (await Task.WhenAny(read, app.Run) == app.Run)
        {
            await app.Run;
        }

        await read;
        await app.StopAsync();
        await Assert.That(logs.Entries.Any(static entry => entry.LogLevel == LogLevel.Warning
            && entry.Message.Contains("instance id crashed-0", StringComparison.Ordinal))).IsTrue();
    }

    /// <summary>Sets the session timeout of one streams group, and waits until the broker uses it.</summary>
    private static async Task SetSessionTimeoutAsync(
        Admin.IAdminClient admin,
        string groupId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        const string Name = "streams.session.timeout.ms";
        string value = ((long)timeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var resource = new Admin.ConfigResource { Type = Admin.ConfigResourceType.Group, Name = groupId };
        await admin.IncrementalAlterConfigsAsync(
            new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>> { [resource] = [Admin.ConfigAlter.Set(Name, value)] },
            cancellationToken: cancellationToken);
        await TestWait.WaitForConditionAsync(
            async () => (await admin.DescribeConfigsAsync([resource], cancellationToken: cancellationToken))[resource]
                .FirstOrDefault(static entry => entry.Name == Name)?.Value,
            observed => observed == value,
            description: $"group '{groupId}' has a session timeout of {timeout}");
    }

    /// <summary>Waits until exactly these static members own all tasks and the coordinator plans no further move.</summary>
    private static Task<Admin.StreamsGroupDescription> WaitForSettledTasksAsync(
        Admin.IAdminClient admin,
        string groupId,
        string[] instanceIds,
        int taskCount)
    {
        return TestWait.WaitForConditionAsync(
            async () => (await admin.DescribeStreamsGroupsAsync([groupId]))[groupId],
            group => group.GroupState == "Stable"
                && group.Members.Select(static member => member.InstanceId).Order().SequenceEqual(instanceIds)
                && group.Members.Sum(static member => member.Assignment.ActiveTasks.Sum(static set => set.Partitions.Count)) == taskCount
                && group.Members.All(member => member.MemberEpoch == group.GroupEpoch
                    && Describe(member.Assignment) == Describe(member.TargetAssignment)),
            maxRetries: 60,
            description: "the static members own all tasks",
            formatObserved: static group => $"{group.GroupState} epoch {group.GroupEpoch}: " + string.Join(
                ", ",
                group.Members.Select(static member => $"{member.InstanceId} epoch {member.MemberEpoch} [{Describe(member.Assignment)}]")));
    }

    private static Dictionary<string, string> ActiveTasksByInstance(Admin.StreamsGroupDescription group)
    {
        return group.Members.ToDictionary(static member => member.InstanceId!, static member => Describe(member.Assignment));
    }

    private static string Describe(Admin.StreamsGroupMemberAssignment assignment)
    {
        return string.Join(", ", assignment.ActiveTasks
            .SelectMany(static set => set.Partitions.Select(partition => $"{set.SubtopologyId}_{partition}"))
            .Order());
    }

    /// <summary>Sends the leave heartbeat for a member from outside it, which removes it from the group.</summary>
    private async Task ForceLeaveAsync(string groupId, string memberId)
    {
        await using var pool = new ConnectionPool(
            "streams-runtime-fencing-test",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(10) },
            loggerFactory: null);
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
        IKafkaConnection bootstrap = await pool.GetConnectionAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        short findVersion = ((IKafkaCapabilityProvider)bootstrap).Capabilities.NegotiateVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        Coordinator coordinator = (await bootstrap.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            new FindCoordinatorRequest { Key = groupId, KeyType = CoordinatorType.Group },
            findVersion,
            CancellationToken.None)).Coordinators.Single();
        pool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);
        IKafkaConnection connection = await pool.GetConnectionAsync(coordinator.NodeId, CancellationToken.None);
        short heartbeatVersion = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
            ApiKey.StreamsGroupHeartbeat,
            StreamsGroupHeartbeatRequest.LowestSupportedVersion,
            StreamsGroupHeartbeatRequest.HighestSupportedVersion);
        StreamsGroupHeartbeatResponse leave = await connection.SendAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
            new StreamsGroupHeartbeatRequest { GroupId = groupId, MemberId = memberId, MemberEpoch = -1 },
            heartbeatVersion,
            CancellationToken.None);
        await Assert.That(leave.ErrorCode).IsEqualTo(ErrorCode.None);
    }

    /// <summary>Creates the group and its internal topics with the settings that versions before #4474 sent.</summary>
    private async Task JoinAsEarlierVersionAsync(
        Admin.IAdminClient admin, Topology topology, string changelog, CancellationToken cancellationToken)
    {
        var current = topology.ToStreamsGroupTopology();
        StreamsGroupSubtopology subtopology = current.Subtopologies.Single();
        var earlier = new StreamsGroupTopology
        {
            Epoch = current.Epoch,
            Description = current.Description,
            Subtopologies =
            [
                new StreamsGroupSubtopology
                {
                    SubtopologyId = subtopology.SubtopologyId,
                    SourceTopics = subtopology.SourceTopics,
                    SourceTopicRegex = subtopology.SourceTopicRegex,
                    RepartitionSinkTopics = subtopology.RepartitionSinkTopics,
                    RepartitionSourceTopics = subtopology.RepartitionSourceTopics,
                    CopartitionGroups = subtopology.CopartitionGroups,
                    StateChangelogTopics =
                    [
                        new StreamsGroupTopicInfo
                        {
                            Name = changelog,
                            TopicConfigs =
                            [
                                new StreamsGroupKeyValue { Key = "cleanup.policy", Value = "compact,delete" },
                                // One hour for the window and 24 hours on top.
                                new StreamsGroupKeyValue { Key = "retention.ms", Value = "90000000" }
                            ]
                        }
                    ]
                }
            ]
        };

        await WaitForGroupCoordinatorAsync(admin, topology.ApplicationId, cancellationToken);
        await using KafkaClient client = Kafka.Connect(
            KafkaContainer.BootstrapServers, static b => b.WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(
            new StreamsGroupMemberOptions { GroupId = topology.ApplicationId });
        await member.InitializeAsync(cancellationToken);
        await member.JoinAsync(
            new StreamsGroupMemberUpdate
            {
                Topology = earlier,
                ActiveTasks = [],
                StandbyTasks = [],
                WarmupTasks = [],
                ProcessId = "earlier-version",
                ClientTags = []
            },
            cancellationToken);
        await KafkaContainer.WaitForTopicReadyAsync(changelog);
        await member.CloseAsync(
            new StreamsGroupCloseOptions { GroupMembershipOperation = StreamsGroupMembershipOperation.LeaveGroup },
            cancellationToken);
    }

    private static void AtLeastOnce(KafkaStreamsBuilder builder)
    {
        builder.WithProcessingGuarantee(ProcessingGuarantee.AtLeastOnce);
    }

    private static Topology WindowedCount(string applicationId, string input, string output, TimeWindows? windows = null)
    {
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupByKey()
            .WindowedBy(windows ?? TimeWindows.Tumbling(TimeSpan.FromHours(1)))
            .Count("counts")
            .ToStream()
            .SelectKey(static (key, _) => key.Key)
            .ToTopic(output, Serializers.String, Serializers.Int64);
        return builder.Build();
    }

    private static async Task<string> CreateTopicAsync(Admin.IAdminClient admin, params (string Name, string Value)[] configs)
    {
        string topic = $"test-topic-{Guid.NewGuid():N}";
        await admin.CreateTopicsAsync([
            new Admin.NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = configs.ToDictionary(static c => c.Name, static c => c.Value)
            }
        ]);
        return topic;
    }

    private static async Task<string?> ReadTopicConfigAsync(Admin.IAdminClient admin, string topic, string name)
    {
        var resource = Admin.ConfigResource.Topic(topic);
        return (await admin.DescribeConfigsAsync([resource]))[resource].Single(entry => entry.Name == name).Value;
    }

    private static async Task WaitForStartOffsetAsync(
        Admin.IAdminClient admin, TopicPartition partition, long offset, CancellationToken cancellationToken)
    {
        await TestWait.WaitForConditionAsync(
            async () => (await admin.ListOffsetsAsync(
                [new Admin.TopicPartitionOffsetSpec { TopicPartition = partition, Spec = Admin.OffsetSpec.Earliest }],
                cancellationToken: cancellationToken))[partition].Offset,
            start => start >= offset,
            maxRetries: 120,
            description: "the broker deletes expired records");
    }

    private async Task ProduceAtAsync(string topic, DateTimeOffset timestamp, params string[] values)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        foreach (string value in values)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "k",
                Value = value,
                Timestamp = timestamp
            });
        }
    }

    private static Topology WordCount(string applicationId, string input, string output)
    {
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .SelectMany<string>(static (_, sentence, sink) =>
            {
                foreach (string word in sentence.Split(' '))
                {
                    sink.Add(word);
                }
            })
            .GroupBy(static (_, word) => word, Serializers.String, Serializers.String)
            .Count("counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);
        return builder.Build();
    }

    private static Topology CountPerKey(string applicationId, string input, string output)
    {
        var builder = new StreamsBuilder(applicationId);
        builder.Stream(input, Serializers.String, Serializers.String)
            .GroupByKey()
            .Count("counts")
            .ToStream()
            .ToTopic(output, Serializers.String, Serializers.Int64);
        return builder.Build();
    }

    private static async Task DeleteGroupAsync(Admin.IAdminClient admin, string groupId)
    {
        IReadOnlyDictionary<string, Admin.DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([groupId]);
        await Assert.That(results[groupId].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    /// <summary>Deletes a topic and waits until the broker no longer knows it.</summary>
    private static async Task DeleteTopicAsync(Admin.IAdminClient admin, string topic)
    {
        await admin.DeleteTopicsAsync([topic]);
        await TestWait.WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<string, Admin.TopicDescription> topics = await admin.DescribeTopicsAsync([topic]);
                return !topics.TryGetValue(topic, out Admin.TopicDescription? description)
                    || description.ErrorCode == ErrorCode.UnknownTopicOrPartition;
            },
            static deleted => deleted,
            maxRetries: 60,
            description: $"topic '{topic}' is deleted");
    }

    // Every sentence adds one to "word" and one to its key's own word, spread over eight keys.
    private static (string Key, string Value)[] Sentences(int from, int count)
    {
        return Enumerable.Range(from, count).Select(i => ($"k{i % 8}", $"word k{i % 8}")).ToArray();
    }

    private RunningApp Start(Topology topology, Action<KafkaStreamsBuilder>? configure = null)
    {
        KafkaStreamsBuilder builder = KafkaStreams.Create(topology)
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
        configure?.Invoke(builder);
        KafkaStreams streams = builder.Build();
        var stop = new CancellationTokenSource();
        return new RunningApp(streams, streams.RunAsync(stop.Token), stop);
    }

    private async Task ProduceAsync(string topic, params (string Key, string Value)[] records)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        foreach ((string key, string value) in records)
        {
            await producer.ProduceAsync(topic, key, value);
        }
    }

    /// <summary>
    /// Creates a topic that keeps its records. The broker deletes records after 30 seconds by default, and a
    /// test on a busy machine can wait longer than that for its output.
    /// </summary>
    private async Task<string> CreateTopicAsync(int partitions = 1)
    {
        string topic = $"streams-test-{Guid.NewGuid():N}";
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await admin.CreateTopicsAsync([
            new Admin.NewTopic
            {
                Name = topic,
                NumPartitions = partitions,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["retention.ms"] = "-1" }
            }
        ]);
        return topic;
    }

    /// <summary>Creates a topic that accepts every timestamp: Kafka 4.4 rejects one over an hour ahead by default.</summary>
    private async Task<string> CreateTopicForAnyTimestampAsync(string? topic = null)
    {
        topic ??= $"any-timestamp-{Guid.NewGuid():N}";
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        await admin.CreateTopicsAsync([
            new Admin.NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string>
                {
                    ["message.timestamp.after.max.ms"] = "9223372036854775807"
                }
            }
        ]);
        return topic;
    }

    private async Task ProduceWithTimestampsAsync(string topic, params (string Key, string Value, long TimestampMs)[] records)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        var kafkaProducer = (KafkaProducer<string, string>)producer;
        foreach ((string key, string value, long timestampMs) in records)
        {
            // The public API takes a DateTimeOffset, which cannot hold a timestamp after the year 9999.
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await kafkaProducer.FireWithTimestampMsAsync(topic, key, value, headers: null, partition: 0, timestampMs, (_, exception) =>
            {
                if (exception is null)
                {
                    delivered.TrySetResult();
                }
                else
                {
                    delivered.TrySetException(exception);
                }
            });
            await delivered.Task.WaitAsync(s_timeout);
        }
    }

    /// <summary>Reads <paramref name="count"/> committed records, or rethrows what the application failed with.</summary>
    private async Task<List<(string Value, long TimestampMs)>> ReadTimestampsAsync(string topic, int count, Task run)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"streams-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .BuildAsync();
        consumer.Subscribe(topic);
        var records = new List<(string Value, long TimestampMs)>();
        using var timeout = new CancellationTokenSource(s_timeout);
        var read = Task.Run(async () =>
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(timeout.Token))
            {
                records.Add((record.Value, record.TimestampMs));
                if (records.Count == count)
                {
                    return;
                }
            }
        });
        if (await Task.WhenAny(read, run) == run)
        {
            await timeout.CancelAsync();
            try
            {
                await read;
            }
            catch (OperationCanceledException)
            {
            }

            await run;
        }

        await read;
        return records;
    }

    private async Task<long> FindOffsetAsync(string topic, string key)
    {
        await using IKafkaConsumer<string, byte[]> consumer = await Kafka.CreateConsumer<string, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        var partition = new TopicPartition(topic, 0);
        consumer.Partitions.Assign([partition]);
        consumer.Positions.SeekToBeginning([partition]);
        using var timeout = new CancellationTokenSource(s_timeout);
        await foreach (ConsumeResult<string, byte[]> record in consumer.ConsumeSnapshotAsync(timeout.Token))
        {
            if (record.Key == key)
            {
                return record.Offset;
            }
        }

        throw new InvalidOperationException($"Topic '{topic}' has no record with key '{key}'.");
    }

    /// <summary>Deletes records of a topic whose cleanup policy was just changed, once the broker applied the change.</summary>
    private static async Task DeleteRecordsOnceAllowedAsync(Admin.IAdminClient admin, TopicPartition partition, long beforeOffset)
    {
        await TestWait.WaitForConditionAsync(
            async () =>
            {
                try
                {
                    await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [partition] = beforeOffset });
                    return true;
                }
                catch (Errors.KafkaException exception) when (exception.ErrorCode == ErrorCode.PolicyViolation)
                {
                    return false;
                }
            },
            static deleted => deleted,
            maxRetries: 60,
            description: "the broker accepts deleting records");
    }

    private async Task ProduceToPartitionAsync(string topic, int partition, string[] values, string key = "k")
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        foreach (string value in values)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = key,
                Value = value
            });
        }
    }

    /// <summary>Reads committed output until the latest value per key satisfies <paramref name="done"/>.</summary>
    private async Task<Dictionary<string, long>> ReadLatestAsync(string topic, Func<Dictionary<string, long>, bool> done)
    {
        var latest = new Dictionary<string, long>();
        await ReadAsync<long>(topic, Serializers.Int64, records =>
        {
            (string Key, long Value) record = records[^1];
            latest[record.Key] = record.Value;
            return done(latest);
        });
        return latest;
    }

    private async Task<List<(string Key, TValue Value)>> ReadAsync<TValue>(
        string topic,
        IDeserializer<TValue> valueDeserializer,
        Func<List<(string Key, TValue Value)>, bool> done)
    {
        await using IKafkaConsumer<string, TValue> consumer = await Kafka.CreateConsumer<string, TValue>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"streams-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithValueDeserializer(valueDeserializer)
            .BuildAsync();
        consumer.Subscribe(topic);

        var records = new List<(string Key, TValue Value)>();
        using var timeout = new CancellationTokenSource(s_timeout);
        try
        {
            await foreach (ConsumeResult<string, TValue> record in consumer.ConsumeAsync(timeout.Token))
            {
                records.Add((record.Key!, record.Value));
                if (done(records))
                {
                    return records;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
        }

        // The latest value of every key shows the state of all of them; the tail shows how it got there.
        var latest = new Dictionary<string, TValue>();
        foreach ((string key, TValue value) in records)
        {
            latest[key] = value;
        }

        throw new TimeoutException(
            $"Topic '{topic}' did not reach the expected output within {s_timeout}. Read {records.Count} records. " +
            $"Latest per key: {string.Join(", ", latest.OrderBy(static entry => entry.Key, StringComparer.Ordinal).Select(static entry => $"{entry.Key}={entry.Value}"))}. " +
            $"Last 20: {string.Join(", ", records.TakeLast(20).Select(static r => $"{r.Key}={r.Value}"))}");
    }

    private sealed class HeaderWritingSerializer : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            context.Headers!.Add("written", value);
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    /// <summary>
    /// Sums the counters of the application started after it in the same test. The meter is shared by the
    /// process and its instruments have no tags, so other tests are told apart by their execution context.
    /// </summary>
    private sealed class StreamsMetricRecorder : IDisposable
    {
        private readonly AsyncLocal<bool> _inScope = new();
        private readonly ConcurrentDictionary<string, long> _totals = new();
        private readonly MeterListener _listener = new();

        public StreamsMetricRecorder()
        {
            _inScope.Value = true;
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Dekaf.Streams")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            {
                if (_inScope.Value)
                {
                    _totals.AddOrUpdate(instrument.Name, measurement, (_, total) => total + measurement);
                }
            });
            _listener.Start();
        }

        public long Total(string instrument)
        {
            return _totals.GetValueOrDefault(instrument);
        }

        public async Task WaitForProcessedAsync(long count, Task run)
        {
            using var timeout = new CancellationTokenSource(s_timeout);
            while (Total("dekaf.streams.records.processed") < count)
            {
                if (run.IsCompleted)
                {
                    await run;
                    throw new InvalidOperationException($"The application stopped before it committed {count} records.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }

    private sealed class FailingStoreEngine : IStateStoreEngine
    {
        public int FailedPartition
        {
            get; private set;
        } = -1;

        public IKeyValueBytesStore CreateKeyValueStore(StateStoreContext context)
        {
            FailedPartition = context.Partition;
            throw new IOException("The store cannot be opened.");
        }

        public IWindowBytesStore CreateWindowStore(StateStoreContext context)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class HeaderEditingProcessor : IProcessor<string, string, string, string>
    {
        private IProcessorContext<string, string> _context = null!;

        public void Init(IProcessorContext<string, string> context)
        {
            _context = context;
        }

        public void Process(in Record<string, string> record)
        {
            record.Headers!.Remove("removed").Add("added", "4");
            _context.Forward(in record);
        }
    }

    /// <summary>Fails unless it was prepared, like a Schema Registry serializer that looks up its subject.</summary>
    private sealed class PreparedSerializer : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        private volatile bool _prepared;

        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask PrepareAsync(string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            if (!_prepared)
            {
                await Task.Yield();
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                _prepared = true;
            }
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            if (!_prepared)
            {
                throw new InvalidOperationException("The serializer was not prepared.");
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class RunningApp(KafkaStreams streams, Task run, CancellationTokenSource stop) : IAsyncDisposable
    {
        public KafkaStreams Streams => streams;

        public Task Run => run;

        /// <summary>Requests the stop. Once this completes, the processing threads see the cancellation.</summary>
        public Task CancelAsync()
        {
            return stop.CancelAsync();
        }

        /// <summary>Stops the instance and rethrows anything it failed with.</summary>
        public async Task StopAsync()
        {
            await stop.CancelAsync();
            await run;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                await run;
            }
            catch (Exception)
            {
                // A failure was already reported by StopAsync or by the assertion that ended the test.
            }

            stop.Dispose();
        }
    }
}

internal sealed record StreamsCustomerKey(int Id);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StreamsCustomerKey))]
internal sealed partial class StreamsRuntimeJsonContext : JsonSerializerContext;
