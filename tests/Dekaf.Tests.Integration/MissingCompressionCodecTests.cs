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

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [SupportsKafka(420)]
    [Category("ShareConsumer")]
    public async Task ShareConsumer_RecordsWithUnregisteredCodec_ThrowsMessageNamingTheMissingPackage(bool pollBatches)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"missing-codec-share-{Guid.NewGuid():N}";
        await ProduceZstdRecordAsync(topic);
        await using (IAdminClient admin = KafkaContainer.CreateAdminClient())
        {
            await ShareConsumerPartitionErrorHelper.ConsumeFromEarliestAsync(admin, group, CancellationToken.None);
        }

        ConsumeException? exception;
        using (DefaultRegistryWithoutZstd())
        {
            await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            consumer.Subscribe(topic);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            exception = await Assert.That(async () =>
            {
                if (pollBatches)
                {
                    await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(timeout.Token))
                    {
                        batch.Dispose();
                    }
                }
                else
                {
                    await foreach (ShareConsumeResult<string, string> _ in consumer.PollAsync(timeout.Token))
                    {
                    }
                }
            }).Throws<ConsumeException>();
        }

        await Assert.That(exception!.Message).IsEqualTo(
            $"Records in {topic}-0 are compressed with Zstd, but no Zstd codec is registered. {ExpectedHint}");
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
