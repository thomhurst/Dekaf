using Dekaf.Admin;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Pins the broker behavior that <c>InMemoryAdminClient.ListOffsetsAsync</c> reproduces.
/// </summary>
[Category("Admin")]
public class ListOffsetsIsolationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ListOffsetsAsync_TimestampQueries_ReturnOffsetAndTimestampOfRecord()
    {
        var partition = new TopicPartition(await KafkaContainer.CreateTestTopicAsync(), 0);
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await AssertOffsetAsync(admin, partition, OffsetSpec.MaxTimestamp, IsolationLevel.ReadUncommitted, -1, -1);
        foreach (long age in new[] { 3000, 1000, 2000 })
        {
            await producer.ProduceAsync(Message(partition, now - age));
        }

        foreach (IsolationLevel isolationLevel in new[] { IsolationLevel.ReadUncommitted, IsolationLevel.ReadCommitted })
        {
            await AssertOffsetAsync(admin, partition, OffsetSpec.MaxTimestamp, isolationLevel, 1, now - 1000);
            await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, isolationLevel, 1, now - 1000, now - 2500);
            await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, isolationLevel, -1, -1, now - 500);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ListOffsetsAsync_Transaction_HonorsIsolationLevelAndControlRecord(bool commit)
    {
        var partition = new TopicPartition(await KafkaContainer.CreateTestTopicAsync(), 0);
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync();
        await using IKafkaProducer<string, string> transactional = await CreateProducerAsync($"list-offsets-{Guid.NewGuid():N}");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await producer.ProduceAsync(Message(partition, now - 3000));
        await transactional.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactional.BeginTransaction();
        await transaction.ProduceAsync(Message(partition, now - 1000));
        await producer.ProduceAsync(Message(partition, now - 2000));

        await AssertOffsetAsync(admin, partition, OffsetSpec.Latest, IsolationLevel.ReadUncommitted, 3, -1);
        await AssertOffsetAsync(admin, partition, OffsetSpec.MaxTimestamp, IsolationLevel.ReadUncommitted, 1, now - 1000);
        await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, IsolationLevel.ReadUncommitted, 1, now - 1000, now - 2500);

        await AssertOffsetAsync(admin, partition, OffsetSpec.Latest, IsolationLevel.ReadCommitted, 1, -1);
        // The broker does not fall back to offset 0, the newest stable record.
        await AssertOffsetAsync(admin, partition, OffsetSpec.MaxTimestamp, IsolationLevel.ReadCommitted, -1, -1);
        await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, IsolationLevel.ReadCommitted, 0, now - 3000, now - 5000);
        await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, IsolationLevel.ReadCommitted, -1, -1, now - 2500);

        if (commit)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await transaction.AbortAsync();
        }

        // The broker can answer EndTxn before it writes the control record to the partition.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((await QueryAsync(admin, partition, OffsetSpec.Latest, IsolationLevel.ReadCommitted)).Offset != 4)
        {
            await Task.Delay(100, timeout.Token);
        }

        foreach (IsolationLevel isolationLevel in new[] { IsolationLevel.ReadUncommitted, IsolationLevel.ReadCommitted })
        {
            ListOffsetsResultInfo newest = await QueryAsync(admin, partition, OffsetSpec.MaxTimestamp, isolationLevel);
            await Assert.That(newest.Offset).IsEqualTo(3L);
            await Assert.That(newest.Timestamp).IsGreaterThan(now - 1000);
            await AssertOffsetAsync(admin, partition, OffsetSpec.Timestamp, isolationLevel, 3, newest.Timestamp, now - 999);
        }
    }

    private IAdminClient CreateAdminClient()
    {
        return new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    private async Task<IKafkaProducer<string, string>> CreateProducerAsync(string? transactionalId = null)
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
        if (transactionalId is not null)
        {
            builder = builder.WithTransactionalId(transactionalId);
        }

        return await builder.BuildAsync();
    }

    private static async Task AssertOffsetAsync(
        IAdminClient admin,
        TopicPartition partition,
        OffsetSpec spec,
        IsolationLevel isolationLevel,
        long offset,
        long timestamp,
        long? query = null)
    {
        ListOffsetsResultInfo result = await QueryAsync(admin, partition, spec, isolationLevel, query);

        await Assert.That(result.Offset).IsEqualTo(offset);
        await Assert.That(result.Timestamp).IsEqualTo(timestamp);
        await Assert.That(result.LeaderEpoch is null).IsEqualTo(offset < 0);
    }

    private static async Task<ListOffsetsResultInfo> QueryAsync(
        IAdminClient admin,
        TopicPartition partition,
        OffsetSpec spec,
        IsolationLevel isolationLevel,
        long? query = null)
    {
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = spec, Timestamp = query }],
            new ListOffsetsOptions { IsolationLevel = isolationLevel });
        return offsets[partition];
    }

    private static ProducerMessage<string, string> Message(TopicPartition partition, long timestamp)
    {
        return new()
        {
            Topic = partition.Topic,
            Partition = partition.Partition,
            Key = "key",
            Value = "value",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
        };
    }
}
