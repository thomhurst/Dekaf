using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// A partition that the consumer still owns after a second subscription, or after a switch to
/// manual assignment, keeps its position, as in <c>KafkaConsumer</c>.
/// </summary>
public sealed class InMemoryConsumerResubscribeTests
{
    private const string Group = "workers";
    private static readonly TopicPartition s_a = new("a", 0);
    private static readonly string[] s_firstValues = ["a0", "a1"];
    private static readonly string[] s_remainingValues = ["a2", "a3", "a4"];

    [Test]
    [MatrixDataSource]
    public async Task SubscribeAgain_ContinuesAfterTheLastReturnedRecord(
        [Matrix(AutoOffsetReset.Earliest, AutoOffsetReset.Latest)] AutoOffsetReset reset,
        [Matrix(OffsetCommitMode.Manual, OffsetCommitMode.Auto)] OffsetCommitMode commitMode,
        [Matrix("Same", "Added", "Filter", "Pattern", "Assign")] string second,
        [Matrix(false, true)] bool grouped)
    {
        if (second == "Pattern" && !grouped)
        {
            return;
        }

        (InMemoryKafkaCluster cluster, InMemoryConsumer<string, string> consumer) = await CreateAsync(reset, commitMode, grouped);
        await using InMemoryConsumer<string, string> _ = consumer;
        await Assert.That(await ReadAsync(consumer, 2)).IsEquivalentTo(s_firstValues);

        switch (second)
        {
            case "Same":
                consumer.Subscribe("a");
                break;
            case "Added":
                consumer.Subscribe("a", "b");
                break;
            case "Filter":
                consumer.Subscribe(static topic => topic is "a" or "b");
                break;
            case "Pattern":
                consumer.SubscribePattern("a|b");
                break;
            default:
                consumer.Assign(s_a);
                break;
        }

        await Assert.That(consumer.GetPosition(s_a)).IsEqualTo(2);
        string[] values = await ReadAsync(consumer, 10);
        await Assert.That(values.Where(static value => value[0] == 'a').ToArray()).IsEquivalentTo(s_remainingValues);
        if (grouped)
        {
            await consumer.CommitAsync();
            await Assert.That(cluster.GetCommittedOffset(Group, s_a)).IsEqualTo(5);
        }
    }

    [Test]
    [Arguments(OffsetCommitMode.Manual)]
    [Arguments(OffsetCommitMode.Auto)]
    public async Task SubscribeAgain_TopicRemoved_ReturnsNoMoreOfItsRecords(OffsetCommitMode commitMode)
    {
        (InMemoryKafkaCluster cluster, InMemoryConsumer<string, string> consumer) =
            await CreateAsync(AutoOffsetReset.Earliest, commitMode, grouped: true);
        await using InMemoryConsumer<string, string> _ = consumer;
        // The second read proves the first record processed.
        await Assert.That(await ReadAsync(consumer, 2)).Count().IsEqualTo(2);

        consumer.Subscribe("b");

        await Assert.That((await ReadAsync(consumer, 10)).Where(static value => value[0] == 'a')).IsEmpty();
        await Assert.That(cluster.GetCommittedOffset(Group, s_a))
            .IsEqualTo(commitMode == OffsetCommitMode.Auto ? 1L : null);
    }

    [Test]
    public async Task SubscribeAgain_KeepsStoredOffsetAndPause()
    {
        (InMemoryKafkaCluster cluster, InMemoryConsumer<string, string> consumer) =
            await CreateAsync(AutoOffsetReset.Earliest, OffsetCommitMode.Manual, grouped: true);
        await using InMemoryConsumer<string, string> _ = consumer;
        consumer.StoreOffset(new TopicPartitionOffset("a", 0, 3));
        consumer.Pause(s_a);

        consumer.Subscribe("a", "b");

        await Assert.That(consumer.Paused.Contains(s_a)).IsTrue();
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_a)).IsEqualTo(3);
    }

    private static async Task<(InMemoryKafkaCluster Cluster, InMemoryConsumer<string, string> Consumer)> CreateAsync(
        AutoOffsetReset reset,
        OffsetCommitMode commitMode,
        bool grouped)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("a", 1);
        cluster.CreateTopic("b", 1);
        var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = grouped ? Group : null,
            AutoOffsetReset = reset,
            OffsetCommitMode = commitMode
        });
        consumer.Subscribe("a");
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync("a", "key", $"a{i}");
        }

        await producer.ProduceAsync("b", "key", "b0");
        return (cluster, consumer);
    }

    private static async Task<string[]> ReadAsync(InMemoryConsumer<string, string> consumer, int count)
    {
        var values = new List<string>();
        while (values.Count < count && await consumer.ConsumeOneAsync(TimeSpan.Zero) is { } record)
        {
            values.Add(record.Value);
        }

        return [.. values];
    }
}
