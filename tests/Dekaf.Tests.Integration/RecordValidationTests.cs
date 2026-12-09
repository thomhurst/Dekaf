using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Records that the producer or the broker rejects. <c>InMemoryRecordValidationTests</c> in the unit tests covers
/// the same cases for the in-memory producer.
/// </summary>
[Category("Producer")]
public class RecordValidationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Produce_WithMaxRequestSize_RejectsARecordThatNeedsALargerRequest()
    {
        string topic = await CreateTopicAsync([]);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithMaxRequestSize(500)
            .BuildAsync();

        // The test setup adds a trace header to each record, so the sizes stay clear of the limit. The unit
        // tests pin the exact limit, which Kafka 4.4.0 confirmed for records without headers.
        await producer.ProduceAsync(topic, "k", new string('x', 200));
        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(topic, "k", new string('x', 500))).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(await GetEndOffsetAsync(topic)).IsEqualTo(1L);
    }

    [Test]
    public async Task Produce_AboveMaxMessageBytes_IsRejectedByTheBroker()
    {
        string topic = await CreateTopicAsync(new Dictionary<string, string> { ["max.message.bytes"] = "1000" });
        await using IKafkaProducer<string, string> producer = await BuildProducerAsync();

        await producer.ProduceAsync(topic, "k", new string('x', 500));
        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(topic, "k", new string('x', 1000))).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(await GetEndOffsetAsync(topic)).IsEqualTo(1L);
    }

    [Test]
    [Arguments("compact")]
    [Arguments("delete,compact")]
    public async Task Produce_WithoutKeyToCompactedTopic_FailsWithInvalidRecord(string cleanupPolicy)
    {
        string topic = await CreateTopicAsync(new Dictionary<string, string> { ["cleanup.policy"] = cleanupPolicy });
        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();

        KafkaException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(topic, null, "v")).Throws<KafkaException>();
        await producer.ProduceAsync(topic, "", "v");

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidRecord);
        await Assert.That(exception).IsNotTypeOf<ProduceException>();
        await Assert.That(await GetEndOffsetAsync(topic)).IsEqualTo(1L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Transaction_WithRecordRejectedByTheBroker_MustBeAbortedAndGetsAMarker(bool tooLarge)
    {
        string topic = await CreateTopicAsync(tooLarge
            ? new Dictionary<string, string> { ["max.message.bytes"] = "1000" }
            : new Dictionary<string, string> { ["cleanup.policy"] = "compact" });
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"record-validation-{Guid.NewGuid():N}")
            .BuildAsync();
        await producer.InitTransactionsAsync();
        ErrorCode expected = tooLarge ? ErrorCode.MessageTooLarge : ErrorCode.InvalidRecord;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaException? rejected = await Assert.That(async () => await transaction.ProduceAsync(
            topic, tooLarge ? "k" : null, new string('x', tooLarge ? 5000 : 1))).Throws<KafkaException>();
        AbortableTransactionException? commit = await Assert.That(async () =>
            await transaction.CommitAsync()).Throws<AbortableTransactionException>();
        await transaction.AbortAsync();

        await Assert.That(rejected!.ErrorCode).IsEqualTo(expected);
        await Assert.That(commit!.ErrorCode).IsEqualTo(expected);
        // The broker added the partition to the transaction, so the abort wrote a marker at offset 0.
        await Assert.That(await ProduceInNextTransactionAsync(producer, topic)).IsEqualTo(1L);
    }

    [Test]
    public async Task Transaction_WithRecordAboveMaxRequestSize_MustBeAbortedWithoutAMarker()
    {
        string topic = await CreateTopicAsync([]);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"record-validation-{Guid.NewGuid():N}")
            .BuildAsync();
        await producer.InitTransactionsAsync();

        ITransaction<string, string> transaction = producer.BeginTransaction();
        ProduceException? rejected = await Assert.That(async () =>
            await transaction.ProduceAsync(topic, "k", new string('x', 2_000_000))).Throws<ProduceException>();
        AbortableTransactionException? commit = await Assert.That(async () =>
            await transaction.CommitAsync()).Throws<AbortableTransactionException>();
        await transaction.AbortAsync();

        await Assert.That(rejected!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(commit!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(await ProduceInNextTransactionAsync(producer, topic)).IsEqualTo(0L);
    }

    // The partition accepts the record only after the markers of the earlier transaction, so its offset shows them.
    private static async Task<long> ProduceInNextTransactionAsync(IKafkaProducer<string, string> producer, string topic)
    {
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        RecordMetadata metadata = await transaction.ProduceAsync(topic, "k", "v");
        await transaction.CommitAsync();
        return metadata.Offset;
    }

    private Task<IKafkaProducer<string, string>> BuildProducerAsync()
    {
        return Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync().AsTask();
    }

    private async Task<string> CreateTopicAsync(Dictionary<string, string> configs)
    {
        string topic = $"record-validation-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.CreateTopicsAsync([new NewTopic { Name = topic, NumPartitions = 1, ReplicationFactor = 1, Configs = configs }]);
        await admin.WaitForTopicsAsync([topic]);
        return topic;
    }

    private async Task<long> GetEndOffsetAsync(string topic)
    {
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        var partition = new TopicPartition(topic, 0);
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest }]);
        return offsets[partition].Offset;
    }
}
