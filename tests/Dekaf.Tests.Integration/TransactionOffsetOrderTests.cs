using Dekaf.Admin;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

// InMemoryTransactionOffsetOrderTests expects the same results from the in-memory cluster.
[Category("Transaction")]
public sealed class TransactionOffsetOrderTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false, 5)]
    [Arguments(true, 3)]
    public async Task Commit_KeepsOnlyOffsetCommittedAfterLastSend(
        bool sendAgain, long expected, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"offset-order-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 3)], group, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 5)], cancellationToken);
        if (sendAgain)
        {
            await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 3)], group, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        await Assert.That(await GetStableOffsetAsync(admin, group, topic, cancellationToken)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true, true, 3)]
    [Arguments(false, true, 3)]
    [Arguments(true, false, 5)]
    [Arguments(false, false, 5)]
    public async Task TwoTransactions_OffsetSentLastWins(
        bool firstEndsFirst, bool commitSecond, long expected, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"offset-order-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaProducer<string, string> firstProducer = await CreateProducerAsync(cancellationToken);
        await using IKafkaProducer<string, string> secondProducer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> first = firstProducer.BeginTransaction();
        await using ITransaction<string, string> second = secondProducer.BeginTransaction();
        await first.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 5)], group, cancellationToken);
        await second.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 3)], group, cancellationToken);

        if (firstEndsFirst)
        {
            await first.CommitAsync(cancellationToken);
        }

        await (commitSecond ? second.CommitAsync(cancellationToken) : second.AbortAsync(cancellationToken));
        if (!firstEndsFirst)
        {
            await first.CommitAsync(cancellationToken);
        }

        await Assert.That(await GetStableOffsetAsync(admin, group, topic, cancellationToken)).IsEqualTo(expected);
    }

    [Test]
    public async Task SendOffsets_NegativeOffset_ThrowsAndKeepsCommittedOffset(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"offset-order-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdmin();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 2)], cancellationToken);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(topic, "key", "value", cancellationToken);

        await Assert.That(async () => await transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset(topic, 0, -1)], group, cancellationToken))
            .Throws<ArgumentOutOfRangeException>();
        await transaction.CommitAsync(cancellationToken);

        await Assert.That(await GetStableOffsetAsync(admin, group, topic, cancellationToken)).IsEqualTo(2);
    }

    private IAdminClient CreateAdmin()
    {
        return Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
    }

    private async Task<IKafkaProducer<string, string>> CreateProducerAsync(CancellationToken cancellationToken)
    {
        IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"offset-order-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        return producer;
    }

    // The coordinator can apply the end of a transaction after the producer call returns, so wait for a stable offset.
    private static async Task<long?> GetStableOffsetAsync(
        IAdminClient admin, string group, string topic, CancellationToken cancellationToken)
    {
        var partition = new TopicPartition(topic, 0);
        ConsumerGroupOffsetsResult result = (await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [group] = new() { TopicPartitions = [partition] } },
            new ListConsumerGroupOffsetsOptions { RequireStable = true, TimeoutMs = 30_000 },
            cancellationToken))[group];
        return result.Offsets[partition].Offset?.Offset;
    }
}
