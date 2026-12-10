using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Compression;
using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Consuming records compressed with a codec whose package the consumer has not registered.
/// Consumers decompress with the process-wide <see cref="CompressionCodecRegistry.Default"/>, so each
/// test removes Zstd from it after producing and runs alone: no other test may see it missing.
/// </summary>
[Category("Compression")]
[NotInParallel]
public sealed class MissingCompressionCodecTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const string ExpectedHint =
        "Add the Dekaf.Compression.Zstd package and call CompressionCodecRegistry.Default.AddZstd() before creating clients.";

    [Test]
    public async Task Consumer_RecordsWithUnregisteredCodec_ThrowsMessageNamingTheMissingPackage()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await ProduceZstdRecordAsync(topic);

        ConsumeException? exception;
        using (DefaultRegistryWithoutZstd())
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId($"missing-codec-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            consumer.Subscribe(topic);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            exception = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token))
                .Throws<ConsumeException>();
        }

        await Assert.That(exception!.Message).IsEqualTo(
            $"Records in {topic}-0 are compressed with Zstd, but no Zstd codec is registered. {ExpectedHint}");
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    // A gzip record, then a Zstd one, in one fetch response: the consumer delivers the gzip record first,
    // then throws for the Zstd batch, and throws again while the codec is still missing.
    [Test]
    public async Task Consumer_BatchesBeforeOneWithUnregisteredCodec_AreDeliveredBeforeTheError()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using (IKafkaProducer<string, string> gzip = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await ProduceAsync(gzip, topic, "gzip");
        }

        await ProduceZstdRecordAsync(topic);

        ConsumeResult<string, string>? first;
        ConsumeException? exception;
        ConsumeException? again;
        using (DefaultRegistryWithoutZstd())
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId($"missing-codec-prefix-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            consumer.Subscribe(topic);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);
            exception = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token))
                .Throws<ConsumeException>();
            again = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token))
                .Throws<ConsumeException>();
        }

        await Assert.That(first?.Value).IsEqualTo("gzip");
        await Assert.That(first?.Offset).IsEqualTo(0);
        await Assert.That(exception!.Message).IsEqualTo(
            $"Records in {topic}-0 are compressed with Zstd, but no Zstd codec is registered. {ExpectedHint}");
        await Assert.That(((CompressionCodecNotRegisteredException)exception.InnerException!).BaseOffset).IsEqualTo(1);
        await Assert.That(again!.Message).IsEqualTo(exception.Message);
    }

    // "before" and "after" are uncompressed batches around a Zstd one. The consumer delivers the record
    // before it, throws, delivers the record after it, and releases the Zstd batch: the broker delivers it
    // again, so the error comes back long before the record lock (raised to 60 seconds here) expires.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [SupportsKafka(420)]
    [Category("ShareConsumer")]
    public async Task ShareConsumer_BatchWithUnregisteredCodec_DeliversRecordsAroundItAndReleasesIt(bool pollBatches)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"missing-codec-share-{Guid.NewGuid():N}";
        await using (IKafkaProducer<string, string> plain = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await ProduceAsync(plain, topic, "before");
            await ProduceZstdRecordAsync(topic);
            await ProduceAsync(plain, topic, "after");
        }

        await using (IAdminClient admin = KafkaContainer.CreateAdminClient())
        {
            await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
            {
                [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [
                    ConfigAlter.Set("share.auto.offset.reset", "earliest"),
                    ConfigAlter.Set("share.record.lock.duration.ms", "60000")
                ]
            });
        }

        var received = new List<string>();
        var errors = new List<ConsumeException>();
        int receivedBeforeFirstError = -1;
        using (DefaultRegistryWithoutZstd())
        {
            await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            consumer.Subscribe(topic);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (!received.Contains("after") || errors.Count < 2)
            {
                // Both polling APIs can end without throwing when the token is cancelled, so fail at the deadline
                // here instead of polling again with a cancelled token.
                timeout.Token.ThrowIfCancellationRequested();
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
                        }
                    }
                    else
                    {
                        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
                        {
                            received.Add(record.Value!);
                        }
                    }
                }
                catch (ConsumeException ex)
                {
                    if (errors.Count == 0)
                    {
                        receivedBeforeFirstError = received.Count;
                    }

                    errors.Add(ex);
                }
            }
        }

        await Assert.That(received).IsEquivalentTo(["before", "after"]);
        await Assert.That(receivedBeforeFirstError).IsEqualTo(1);
        await Assert.That(errors[0].Message).IsEqualTo(
            $"Records in {topic}-0 are compressed with Zstd, but no Zstd codec is registered. {ExpectedHint} "
            + "The records after it are delivered; the batch goes back to the broker, which delivers it again "
            + "and archives it at the share group's delivery count limit.");
        await Assert.That(errors[1].Message).IsEqualTo(errors[0].Message);
    }

    private static async Task ProduceAsync(IKafkaProducer<string, string> producer, string topic, string value)
    {
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = value,
            Value = value
        }, CancellationToken.None);
    }

    private async Task ProduceZstdRecordAsync(string topic)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseZstdCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = "key",
            Value = "zstd-compressed-value"
        }, CancellationToken.None);
    }

    private static RegistryRestore DefaultRegistryWithoutZstd()
    {
        var codecs = (ConcurrentDictionary<CompressionType, ICompressionCodec>)typeof(CompressionCodecRegistry)
            .GetField("_codecs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(CompressionCodecRegistry.Default)!;
        codecs.TryRemove(CompressionType.Zstd, out ICompressionCodec? removed);
        return new RegistryRestore(codecs, removed);
    }

    private readonly struct RegistryRestore(
        ConcurrentDictionary<CompressionType, ICompressionCodec> codecs,
        ICompressionCodec? removed) : IDisposable
    {
        public void Dispose()
        {
            if (removed is not null)
            {
                codecs[removed.Type] = removed;
            }
        }
    }
}
