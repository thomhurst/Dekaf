using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.ShareConsumer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// Records that the real producer or a broker rejects. <c>RecordValidationTests</c> in the integration tests pins
/// the same results against Kafka.
/// </summary>
public sealed class InMemoryRecordValidationTests
{
    private const string Topic = "plain-topic1";
    private const string CompactedTopic = "compacted";
    private const string SmallTopic = "small";
    private static readonly string s_largeValue = new('x', 2_000_000);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Produce_AboveDefaultMaxRequestSize_FailsWithoutStoring(bool delayed)
    {
        InMemoryKafkaCluster cluster = CreateCluster(delayed);
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(Topic, "k", s_largeValue)).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(Topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(exception.Message).Contains("exceeds MaxRequestSize of 1048576 bytes");
        await Assert.That(cluster.ReadRecords(Topic)).IsEmpty();
    }

    [Test]
    public async Task Produce_WithMaxRequestSize_AppliesTheRealProducersRequestSize()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(
            cluster,
            new InMemoryProducerOptions { MaxRequestSize = 500 });

        // Kafka 4.4.0 accepts 390 characters on a topic with a 12-character name, and rejects 391.
        await producer.ProduceAsync(Topic, "k", new string('x', 390));
        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(Topic, "k", new string('x', 391))).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(cluster.ReadRecords(Topic).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Produce_AboveMaxMessageBytes_FailsAfterARaisedMaxRequestSize()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        cluster.CreateTopic("large", configs: new Dictionary<string, string> { ["max.message.bytes"] = "3000000" });
        await using var producer = new InMemoryProducer<string, string>(
            cluster,
            new InMemoryProducerOptions { MaxRequestSize = 10_000_000 });

        // The broker's default max.message.bytes is 1048588: the batch of one record fits with 1048515 characters.
        await producer.ProduceAsync(Topic, "k", new string('x', 1_048_515));
        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync(Topic, "k", new string('x', 1_048_516))).Throws<ProduceException>();
        await producer.ProduceAsync("large", "k", s_largeValue);

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(Topic);
        await Assert.That(exception.Message).IsEqualTo("Produce failed: MessageTooLarge");
        await Assert.That(cluster.ReadRecords(Topic).Count).IsEqualTo(1);
        await Assert.That(cluster.ReadRecords("large").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(929, true)]
    [Arguments(930, false)]
    public async Task Produce_ChecksTheTopicsMaxMessageBytes(int valueLength, bool accepted)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);

        // With max.message.bytes=1000, the batch of a record with a 1-byte key holds at most 929 value bytes.
        Func<Task> produce = async () => await producer.ProduceAsync(SmallTopic, "k", new string('x', valueLength));

        if (accepted)
        {
            await produce();
            await Assert.That(cluster.ReadRecords(SmallTopic).Count).IsEqualTo(1);
        }
        else
        {
            ProduceException? exception = await Assert.That(produce).Throws<ProduceException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
            await Assert.That(cluster.ReadRecords(SmallTopic)).IsEmpty();
        }
    }

    [Test]
    [Arguments("compact", false)]
    [Arguments("delete, compact", false)]
    [Arguments("compact", true)]
    public async Task Produce_WithoutKeyToCompactedTopic_FailsWithInvalidRecord(string cleanupPolicy, bool delayed)
    {
        InMemoryKafkaCluster cluster = CreateCluster(delayed);
        cluster.CreateTopic("policy", configs: new Dictionary<string, string> { ["cleanup.policy"] = cleanupPolicy });
        await using var producer = new InMemoryProducer<string, string?>(cluster);

        KafkaException? record = await Assert.That(async () =>
            await producer.ProduceAsync("policy", null, "v")).Throws<KafkaException>();
        KafkaException? tombstone = await Assert.That(async () =>
            await producer.ProduceAsync("policy", null, null)).Throws<KafkaException>();

        await Assert.That(record!.ErrorCode).IsEqualTo(ErrorCode.InvalidRecord);
        await Assert.That(record).IsNotTypeOf<ProduceException>();
        await Assert.That(tombstone!.ErrorCode).IsEqualTo(ErrorCode.InvalidRecord);
        await Assert.That(cluster.ReadRecords("policy")).IsEmpty();
    }

    [Test]
    public async Task Produce_WithKeyToCompactedTopic_IsStoredAndNeverCompacted()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string?>(cluster);

        // An empty key is a key.
        await producer.ProduceAsync(CompactedTopic, "", "v");
        await producer.ProduceAsync(CompactedTopic, "k", "v1");
        await producer.ProduceAsync(CompactedTopic, "k", "v2");
        await producer.ProduceAsync(CompactedTopic, "k", null);

        await Assert.That(cluster.ReadRecords(CompactedTopic).Count).IsEqualTo(4);
    }

    [Test]
    public async Task Produce_WithoutKeyAboveMaxMessageBytes_ReportsTheSizeFirst()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        cluster.CreateTopic("both", configs: new Dictionary<string, string>
        {
            ["cleanup.policy"] = "compact",
            ["max.message.bytes"] = "1000"
        });
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? exception = await Assert.That(async () =>
            await producer.ProduceAsync("both", null, new string('x', 5000))).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
    }

    [Test]
    [Arguments(Topic)]
    [Arguments(CompactedTopic)]
    [Arguments(SmallTopic)]
    public async Task Fire_ReportsTheFailureOnlyToTheDeliveryHandler(string topic)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        (string? key, string value) = InvalidRecord(topic);
        var message = new ProducerMessage<string, string> { Topic = topic, Key = key, Value = value };
        Exception? reported = null;
        string? reportedTopic = "unset";

        await producer.FireAsync(topic, key, value);
        await producer.FireAsync(message);
        await producer.FireAsync(message, (metadata, exception) =>
        {
            reportedTopic = metadata.Topic;
            reported = exception;
        });

        await Assert.That(reported).IsAssignableTo<KafkaException>();
        await Assert.That(((KafkaException)reported!).ErrorCode).IsEqualTo(ExpectedError(topic));
        await Assert.That(reportedTopic).IsNull();
        await Assert.That(cluster.ReadRecords(topic)).IsEmpty();
    }

    [Test]
    [Arguments(Topic)]
    [Arguments(CompactedTopic)]
    [Arguments(SmallTopic)]
    public async Task ProduceAll_SendsTheOtherRecordsAndThrowsTheFailure(string topic)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        (string? key, string value) = InvalidRecord(topic);

        KafkaException? exception = await Assert.That(async () => await producer.ProduceAllAsync(
            topic,
            [("a", "1"), (key, value), ("b", "2")])).Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ExpectedError(topic));
        IReadOnlyList<InMemoryRecord> records = cluster.ReadRecords(topic);
        await Assert.That(records.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(Topic, false)]
    [Arguments(Topic, true)]
    [Arguments(CompactedTopic, false)]
    [Arguments(CompactedTopic, true)]
    [Arguments(SmallTopic, false)]
    [Arguments(SmallTopic, true)]
    public async Task Transaction_WithRejectedRecord_MustBeAborted(string topic, bool producesValidRecordFirst)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var producer = new InMemoryProducer<string, string>(
            cluster,
            new InMemoryProducerOptions { TransactionalId = "tx" });
        await producer.InitTransactionsAsync();
        (string? key, string value) = InvalidRecord(topic);
        ErrorCode expected = ExpectedError(topic);

        // The broker adds the partition to the transaction before it rejects a record. The size check of the
        // producer runs before that.
        bool reachedPartition = producesValidRecordFirst || topic != Topic;

        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            if (producesValidRecordFirst)
            {
                await transaction.ProduceAsync(topic, "k", "v");
            }

            KafkaException? rejected = await Assert.That(async () =>
                await transaction.ProduceAsync(topic, key, value)).Throws<KafkaException>();
            AbortableTransactionException? next = await Assert.That(async () =>
                await transaction.ProduceAsync(topic, "k", "v")).Throws<AbortableTransactionException>();
            AbortableTransactionException? commit = await Assert.That(async () =>
                await transaction.CommitAsync()).Throws<AbortableTransactionException>();
            TransactionDescription open = (await admin.DescribeTransactionsAsync(["tx"]))["tx"];
            await transaction.AbortAsync();

            await Assert.That(rejected!.ErrorCode).IsEqualTo(expected);
            await Assert.That(next!.ErrorCode).IsEqualTo(expected);
            await Assert.That(commit!.ErrorCode).IsEqualTo(expected);
            await Assert.That(commit.InnerException).IsSameReferenceAs(rejected);

            await Assert.That(open.TransactionState).IsEqualTo(reachedPartition ? "Ongoing" : "Empty");
            await Assert.That(open.TopicPartitions.Count).IsEqualTo(reachedPartition ? 1 : 0);
        }

        await using ITransaction<string, string> nextTransaction = producer.BeginTransaction();
        RecordMetadata metadata = await nextTransaction.ProduceAsync(topic, "k", "v");
        await nextTransaction.CommitAsync();
        // The offset shows the marker of the aborted transaction.
        await Assert.That(metadata.Offset).IsEqualTo(producesValidRecordFirst ? 2L : reachedPartition ? 1L : 0L);
    }

    [Test]
    [Arguments("compact", "1048588", false, false)]
    [Arguments("compact", "1048588", true, true)]
    [Arguments("delete", "400", false, true)]
    [Arguments("delete", "400", true, false)]
    public async Task ShareDeadLetter_RejectedByTheTopic_IsNotWritten(
        string cleanupPolicy,
        string maxMessageBytes,
        bool copyRecord,
        bool written)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        cluster.CreateTopic("dlq", configs: new Dictionary<string, string>
        {
            ["errors.deadletterqueue.group.enable"] = "true",
            ["cleanup.policy"] = cleanupPolicy,
            ["max.message.bytes"] = maxMessageBytes
        });
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(Topic, "key", new string('v', 300));
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            GroupId = "group",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            DeadLetterQueueTopic = "dlq",
            DeadLetterQueueCopyRecord = copyRecord
        });
        consumer.Subscribe(Topic);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync(timeout.Token);

        // A broker does not fail the acknowledgement. The record is archived without a dead-letter record.
        await Assert.That(cluster.ReadRecords("dlq").Count).IsEqualTo(written ? 1 : 0);
    }

    [Test]
    public async Task Options_RejectANonPositiveMaxRequestSize()
    {
        await Assert.That(() => new InMemoryProducerOptions { MaxRequestSize = 0 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(new InMemoryProducerOptions().MaxRequestSize).IsEqualTo(1_048_576);
    }

    private static InMemoryKafkaCluster CreateCluster(bool delayed = false)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic);
        cluster.CreateTopic(CompactedTopic, configs: new Dictionary<string, string> { ["cleanup.policy"] = "compact" });
        cluster.CreateTopic(SmallTopic, configs: new Dictionary<string, string> { ["max.message.bytes"] = "1000" });
        if (delayed)
        {
            // A delay takes the asynchronous append path.
            cluster.ProduceLatency = TimeSpan.FromMilliseconds(1);
        }

        return cluster;
    }

    private static (string? Key, string Value) InvalidRecord(string topic)
    {
        return topic switch
        {
            Topic => ("k", s_largeValue),
            CompactedTopic => (null, "v"),
            _ => ("k", new string('x', 5000))
        };
    }

    private static ErrorCode ExpectedError(string topic)
    {
        return topic == CompactedTopic ? ErrorCode.InvalidRecord : ErrorCode.MessageTooLarge;
    }
}
