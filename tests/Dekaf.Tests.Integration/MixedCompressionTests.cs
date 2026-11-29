using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Tests verifying consumer behavior when reading messages produced with different
/// compression codecs. Covers mixed-compression scenarios on the same topic,
/// mixing compressed and uncompressed batches, all-codec interoperability,
/// and large compressed batch decompression.
/// </summary>
[Category("Compression")]
public sealed class MixedCompressionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(CompressionType.Zstd)]
    [Arguments(CompressionType.Lz4)]
    [Arguments(CompressionType.Snappy)]
    public async Task Compression_AboveProducerPoolCap_RoundTrips(CompressionType compression)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string value = new string('x', 5 * 1024 * 1024);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseCompression(compression)
            .WithMaxRequestSize(8 * 1024 * 1024)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "above-pool-cap",
            Value = value
        });

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"compression-pool-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo(value);
    }

    [Test]
    public async Task MixedCompressionTypes_SameTopic_ConsumerHandlesAll()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Produce messages with Gzip compression
        await using IKafkaProducer<string, string> gzipProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages with Zstd compression
        await using IKafkaProducer<string, string> zstdProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseZstdCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send messages with Gzip
        for (int i = 0; i < 5; i++)
        {
            await gzipProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"gzip-{i}",
                Value = $"gzip-value-{i}"
            }, CancellationToken.None);
        }

        // Flush Gzip producer to ensure batches are sent before Zstd messages
        await gzipProducer.FlushWithTimeoutAsync();

        // Send messages with Zstd
        for (int i = 0; i < 5; i++)
        {
            await zstdProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"zstd-{i}",
                Value = $"zstd-value-{i}"
            }, CancellationToken.None);
        }

        await zstdProducer.FlushWithTimeoutAsync();

        // Consumer should handle both compression types transparently
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"mixed-compression-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 10)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(10);

        // Verify all Gzip messages are present and correct
        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string> gzipMsg = messages.First(m => m.Key == $"gzip-{i}");
            await Assert.That(gzipMsg.Value).IsEqualTo($"gzip-value-{i}");
        }

        // Verify all Zstd messages are present and correct
        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string> zstdMsg = messages.First(m => m.Key == $"zstd-{i}");
            await Assert.That(zstdMsg.Value).IsEqualTo($"zstd-value-{i}");
        }
    }

    [Test]
    public async Task CompressedAndUncompressed_SameTopic_ConsumerHandlesAll()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Producer without compression
        await using IKafkaProducer<string, string> plainProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Producer with Gzip compression
        await using IKafkaProducer<string, string> gzipProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send uncompressed messages
        for (int i = 0; i < 5; i++)
        {
            await plainProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"plain-{i}",
                Value = $"plain-value-{i}"
            }, CancellationToken.None);
        }

        await plainProducer.FlushWithTimeoutAsync();

        // Send compressed messages
        for (int i = 0; i < 5; i++)
        {
            await gzipProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"gzip-{i}",
                Value = $"gzip-value-{i}"
            }, CancellationToken.None);
        }

        await gzipProducer.FlushWithTimeoutAsync();

        // Consumer should handle both compressed and uncompressed batches
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"mixed-plain-compressed-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 10)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(10);

        // Verify uncompressed messages
        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string> plainMsg = messages.First(m => m.Key == $"plain-{i}");
            await Assert.That(plainMsg.Value).IsEqualTo($"plain-value-{i}");
        }

        // Verify compressed messages
        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string> gzipMsg = messages.First(m => m.Key == $"gzip-{i}");
            await Assert.That(gzipMsg.Value).IsEqualTo($"gzip-value-{i}");
        }
    }

    [Test]
    public async Task AllCodecsRegistered_ConsumerReadsAnyCompression()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Create producers for each proven compression type plus uncompressed.
        // Gzip and Zstd are validated by existing integration tests.
        // Uncompressed is included to verify mixed-codec consumption in one consumer session.
        await using IKafkaProducer<string, string> gzipProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseGzipCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaProducer<string, string> zstdProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseZstdCompression()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaProducer<string, string> plainProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce with each codec/mode
        await gzipProducer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "codec-gzip",
            Value = "value-from-gzip"
        }, CancellationToken.None);
        await gzipProducer.FlushWithTimeoutAsync();

        await zstdProducer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "codec-zstd",
            Value = "value-from-zstd"
        }, CancellationToken.None);
        await zstdProducer.FlushWithTimeoutAsync();

        await plainProducer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "codec-none",
            Value = "value-from-none"
        }, CancellationToken.None);
        await plainProducer.FlushWithTimeoutAsync();

        // A single consumer with all codecs registered should read all messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"all-codecs-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(3);

        var messagesByKey = messages.ToDictionary(m => m.Key!, m => m.Value);
        await Assert.That(messagesByKey["codec-gzip"]).IsEqualTo("value-from-gzip");
        await Assert.That(messagesByKey["codec-zstd"]).IsEqualTo("value-from-zstd");
        await Assert.That(messagesByKey["codec-none"]).IsEqualTo("value-from-none");
    }

    [Test]
    public async Task LargeCompressedBatch_ConsumerDecompressesSuccessfully()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 200;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .UseZstdCompression()
            .WithLinger(TimeSpan.FromMilliseconds(50)) // Encourage batching
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce many messages to create large compressed batches
        var pendingTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            pendingTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"large-batch-{i}",
                Value = $"compressed-payload-{i}-{new string('D', 500)}" // Compressible repeated data
            }, CancellationToken.None));
        }

        foreach (ValueTask<RecordMetadata> task in pendingTasks)
        {
            await task;
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"large-batch-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        // Verify all messages were decompressed correctly
        var messagesByKey = messages.ToDictionary(m => m.Key!, m => m.Value);
        for (int i = 0; i < MessageCount; i++)
        {
            string key = $"large-batch-{i}";
            await Assert.That(messagesByKey.ContainsKey(key)).IsTrue();
            await Assert.That(messagesByKey[key]).StartsWith($"compressed-payload-{i}-");
            await Assert.That(messagesByKey[key].Length).IsEqualTo($"compressed-payload-{i}-".Length + 500);
        }
    }
}
