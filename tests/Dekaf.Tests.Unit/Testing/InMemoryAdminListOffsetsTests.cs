using Dekaf.Admin;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected values match a Kafka broker. <c>ListOffsetsIsolationTests</c> in the integration
/// suite checks the same transactional cases against one.
/// </summary>
public sealed class InMemoryAdminListOffsetsTests
{
    private static readonly TopicPartition s_partition = new("events", 0);

    [Test]
    [Arguments(IsolationLevel.ReadUncommitted)]
    [Arguments(IsolationLevel.ReadCommitted)]
    public async Task EmptyPartition_HasNoTimestampMatch(IsolationLevel isolationLevel)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        await using var admin = new InMemoryAdminClient(cluster);

        await AssertOffsetAsync(admin, OffsetSpec.Earliest, isolationLevel, 0, -1);
        await AssertOffsetAsync(admin, OffsetSpec.EarliestLocal, isolationLevel, 0, -1);
        await AssertOffsetAsync(admin, OffsetSpec.Latest, isolationLevel, 0, -1);
        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, isolationLevel, -1, -1);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, -1, -1, query: 0);
    }

    [Test]
    [Arguments(IsolationLevel.ReadUncommitted)]
    [Arguments(IsolationLevel.ReadCommitted)]
    public async Task TimestampQueries_ReturnOffsetAndTimestampOfRecord(IsolationLevel isolationLevel)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, 1000, 3000, 2000, 3000);
        await using var admin = new InMemoryAdminClient(cluster);

        // Offsets 1 and 3 share the highest timestamp; the first one wins.
        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, isolationLevel, 1, 3000);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, 0, 1000, query: 500);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, 1, 3000, query: 1500);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, -1, -1, query: 3001);
        await AssertOffsetAsync(admin, OffsetSpec.Latest, isolationLevel, 4, -1);
    }

    [Test]
    public async Task OpenTransaction_WithNewestRecord_IsHiddenFromReadCommitted()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, 1000);
        await using var transactional = new InMemoryProducer<string, string>(cluster);
        await transactional.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactional.BeginTransaction();
        await transaction.ProduceAsync(Message(3000));
        await ProduceAsync(producer, 2000);
        await using var admin = new InMemoryAdminClient(cluster);

        await AssertOffsetAsync(admin, OffsetSpec.Latest, IsolationLevel.ReadUncommitted, 3, -1);
        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, IsolationLevel.ReadUncommitted, 1, 3000);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, IsolationLevel.ReadUncommitted, 1, 3000, query: 1500);

        await AssertOffsetAsync(admin, OffsetSpec.Latest, IsolationLevel.ReadCommitted, 1, -1);
        // The broker does not fall back to offset 0, the newest stable record.
        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, IsolationLevel.ReadCommitted, -1, -1);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, IsolationLevel.ReadCommitted, 0, 1000, query: 500);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, IsolationLevel.ReadCommitted, -1, -1, query: 1500);
    }

    [Test]
    [Arguments(IsolationLevel.ReadUncommitted)]
    [Arguments(IsolationLevel.ReadCommitted)]
    public async Task OpenTransaction_AfterNewestRecord_ReturnsStableRecord(IsolationLevel isolationLevel)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, 3000);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Message(1000));
        await using var admin = new InMemoryAdminClient(cluster);

        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, isolationLevel, 0, 3000);
    }

    [Test]
    [Arguments(IsolationLevel.ReadUncommitted, true)]
    [Arguments(IsolationLevel.ReadUncommitted, false)]
    [Arguments(IsolationLevel.ReadCommitted, true)]
    [Arguments(IsolationLevel.ReadCommitted, false)]
    public async Task CompletedTransaction_TimestampQueriesIncludeControlRecord(
        IsolationLevel isolationLevel, bool commit)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Message(1000));
        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (commit)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await transaction.AbortAsync();
        }

        long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var admin = new InMemoryAdminClient(cluster);

        ListOffsetsResultInfo newest = await QueryAsync(admin, OffsetSpec.MaxTimestamp, isolationLevel);
        await Assert.That(newest.Offset).IsEqualTo(1L);
        await Assert.That(newest.Timestamp).IsBetween(before, after);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, 0, 1000, query: 500);
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, 1, newest.Timestamp, query: 1500);
        await AssertOffsetAsync(admin, OffsetSpec.Latest, isolationLevel, 2, -1);

        // A record with a later timestamp than the control record is the newest again.
        long future = after + 60_000;
        await using var ordinary = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(ordinary, future);
        await AssertOffsetAsync(admin, OffsetSpec.MaxTimestamp, isolationLevel, 2, future);

        await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [s_partition] = 2 });
        await AssertOffsetAsync(admin, OffsetSpec.Timestamp, isolationLevel, 2, future, query: 500);
    }

    private static async Task AssertOffsetAsync(
        InMemoryAdminClient admin,
        OffsetSpec spec,
        IsolationLevel isolationLevel,
        long offset,
        long timestamp,
        long? query = null)
    {
        ListOffsetsResultInfo result = await QueryAsync(admin, spec, isolationLevel, query);

        await Assert.That(result.Offset).IsEqualTo(offset);
        await Assert.That(result.Timestamp).IsEqualTo(timestamp);
        await Assert.That(result.LeaderEpoch).IsEqualTo(offset < 0 ? null : 0);
    }

    private static async Task<ListOffsetsResultInfo> QueryAsync(
        InMemoryAdminClient admin, OffsetSpec spec, IsolationLevel isolationLevel, long? query = null)
    {
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = s_partition, Spec = spec, Timestamp = query }],
            new ListOffsetsOptions { IsolationLevel = isolationLevel });
        return offsets[s_partition];
    }

    private static async Task ProduceAsync(InMemoryProducer<string, string> producer, params long[] timestamps)
    {
        foreach (long timestamp in timestamps)
        {
            await producer.ProduceAsync(Message(timestamp));
        }
    }

    private static ProducerMessage<string, string> Message(long timestamp)
    {
        return new()
        {
            Topic = s_partition.Topic,
            Partition = s_partition.Partition,
            Key = "key",
            Value = "value",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
        };
    }
}
