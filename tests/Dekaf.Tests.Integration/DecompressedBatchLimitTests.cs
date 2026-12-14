using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// A batch that is small on the wire but decompresses to more than the consumer allows fails with an
/// error naming its offsets, after the records before it, and the consumer reads on once the
/// application seeks to the error's skip offset.
/// </summary>
[Category("Compression")]
public sealed class DecompressedBatchLimitTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int Limit = 1024 * 1024;

    [Test]
    public async Task Consumer_BatchOverTheLimit_FailsAfterTheRecordsBeforeItAndResumesAtTheSkipOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await ProduceAroundAnOversizedBatchAsync(topic);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"decompressed-limit-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithMaxDecompressedBatchBytes(Limit)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? before = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);
        await Assert.That(before).IsNotNull();
        await Assert.That(before!.Value.Offset).IsEqualTo(0);
        await Assert.That(before.Value.Value).IsEqualTo("before");

        ConsumeException? exception = await Assert.That(async () =>
                await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token))
            .Throws<ConsumeException>();

        await Assert.That(exception!.Message).IsEqualTo(
            $"The record batch at offsets 1 to 1 in {topic}-0 needs more than {Limit} bytes to decompress, "
            + "the consumer's MaxDecompressedBatchBytes. Raise the limit if its producer writes batches that large, "
            + "or seek to offset 2 (SkipOffset) to skip the batch.");
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.SkipOffset).IsEqualTo(new TopicPartitionOffset(topic, 0, 2));

        consumer.Seek(exception.SkipOffset!.Value);
        ConsumeResult<string, string>? next = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);

        await Assert.That(next).IsNotNull();
        await Assert.That(next!.Value.Offset).IsEqualTo(2);
        await Assert.That(next.Value.Value).IsEqualTo("small");
    }

    [Test]
    public async Task ReadCommittedConsumer_OversizedBatchOfAnAbortedTransaction_IsSkippedWithoutError()
    {
        // The consumer never delivers an aborted transaction's records, so its oversized batch must
        // not stop the partition.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using (IKafkaProducer<string, string> transactional = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"decompressed-limit-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .UseGzipCompression()
            .WithMaxRequestSize(8 * 1024 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await transactional.InitTransactionsAsync();
            await using ITransaction<string, string> transaction = transactional.BeginTransaction();
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = "aborted",
                Value = new string('x', 2 * Limit)
            }, CancellationToken.None);
            await transaction.AbortAsync();
        }

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = "after",
                Value = "after"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"decompressed-limit-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithMaxDecompressedBatchBytes(Limit)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? next = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);

        await Assert.That(next).IsNotNull();
        await Assert.That(next!.Value.Value).IsEqualTo("after");
    }

    [Test]
    public async Task ReadCommittedConsumer_AbortedGzipTransactionBeforeACommittedOne_DeliversOnlyTheCommittedRecords()
    {
        // One producer aborts a transaction of several gzip batches, then commits the next. The parser drops
        // the aborted batches' records without decompressing them; the abort marker must end that transaction
        // so the committed one that follows is still delivered, in order.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using (IKafkaProducer<string, string> transactional = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"aborted-gzip-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .UseGzipCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await transactional.InitTransactionsAsync();
            await ProduceInTransactionAsync(transactional, topic, "aborted", commit: false);
            await ProduceInTransactionAsync(transactional, topic, "committed", commit: true);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"aborted-gzip-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var values = new List<string>();
        for (int index = 0; index < 3; index++)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);
            await Assert.That(result).IsNotNull();
            values.Add(result!.Value.Value);
        }

        await Assert.That(string.Join(",", values)).IsEqualTo("committed-0,committed-1,committed-2");
    }

    // Three records, each acknowledged before the next is sent so each lands in a gzip batch of its own.
    private static async Task ProduceInTransactionAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        string prefix,
        bool commit)
    {
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        for (int index = 0; index < 3; index++)
        {
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = prefix,
                Value = $"{prefix}-{index}"
            }, CancellationToken.None);
        }

        if (commit)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await transaction.AbortAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [SupportsKafka(420)]
    [Category("ShareConsumer")]
    public async Task ShareConsumer_BatchOverTheLimit_FailsBetweenTheRecordsAroundIt(bool pollBatches)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"decompressed-limit-share-{Guid.NewGuid():N}";
        await ProduceAroundAnOversizedBatchAsync(topic);
        await using (IAdminClient admin = KafkaContainer.CreateAdminClient())
        {
            await ShareConsumerPartitionErrorHelper.ConsumeFromEarliestAsync(admin, group, CancellationToken.None);
        }

        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithMaxDecompressedBatchBytes(Limit)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);

        // The record before the oversized batch comes first, then the error, then the record after it:
        // the error neither drops the records around the batch nor holds them until a lock expires.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var received = new List<string>();
        ConsumeException? exception = null;
        int receivedBeforeError = -1;
        while (!received.Contains("small"))
        {
            try
            {
                if (pollBatches)
                {
                    await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(timeout.Token))
                    {
                        using (batch)
                        {
                            foreach (ShareBatchRecord<string, string> record in batch)
                            {
                                received.Add(record.Value!);
                            }
                        }

                        if (received.Contains("small"))
                        {
                            break;
                        }
                    }
                }
                else
                {
                    await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
                    {
                        received.Add(record.Value!);
                        if (record.Value == "small")
                        {
                            break;
                        }
                    }
                }
            }
            catch (ConsumeException ex) when (exception is null)
            {
                exception = ex;
                receivedBeforeError = received.Count;
            }
        }

        await Assert.That(received).IsEquivalentTo(["before", "small"], StringComparer.Ordinal);
        await Assert.That(receivedBeforeError).IsEqualTo(1);
        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).StartsWith($"The record batch at offsets 1 to 1 in {topic}-0 needs more than");
        await Assert.That(exception.Message).EndsWith("and archives it at the share group's delivery count limit.");
        await Assert.That(exception.SkipOffset).IsNull();
    }

    // Three batches, each produced after the one before is acknowledged so it lands in a batch of its
    // own: "before" at offset 0, one record at offset 1 whose 2 MiB value gzips to a few kilobytes, and
    // "small" at offset 2.
    [Test]
    public async Task Consumer_FetchBudgetFilledByDecompressedBatches_StillDeliversEveryRecordInOrder()
    {
        // 40 gzip batches of 256 KiB each: a 1 MiB fetch carries all of them, a 1 MiB budget holds two or
        // three decompressed. Each response is kept whole and decompressed as delivery reaches it, past the
        // budget, and the consumer fetches no more until the application has drained it.
        const int Count = 40;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithMaxRequestSize(8 * 1024 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            for (int index = 0; index < Count; index++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Value = new string((char)('a' + (index % 26)), 256 * 1024)
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"decompressed-budget-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMaxBytes(1024 * 1024)
            .WithMaxPartitionFetchBytes(1024 * 1024)
            .WithFetchBufferMemory(1024 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        for (int index = 0; index < Count; index++)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);
            await Assert.That(result).IsNotNull();
            await Assert.That(result!.Value.Offset).IsEqualTo(index);
            await Assert.That(result.Value.Value.Length).IsEqualTo(256 * 1024);
            await Assert.That(result.Value.Value[0]).IsEqualTo((char)('a' + (index % 26)));
        }
    }

    private async Task ProduceAroundAnOversizedBatchAsync(string topic)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithMaxRequestSize(8 * 1024 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = "before",
            Value = "before"
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = "oversized",
            Value = new string('x', 2 * Limit)
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = "small",
            Value = "small"
        }, CancellationToken.None);
    }
}
