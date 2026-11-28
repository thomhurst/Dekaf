using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.NetworkPartition;

/// <summary>
/// Tests verifying client reconnection and metadata recovery after network interruptions.
/// </summary>
[Category("NetworkPartition")]
[NotInParallel("NetworkPartitionKafkaContainer")]
[ClassDataSource<NetworkPartitionKafkaContainer>(Shared = SharedType.PerTestSession)]
public class ConnectionRecoveryTests(NetworkPartitionKafkaContainer kafka)
{
    [Test]
    public async Task Client_ReconnectsAndProduces_AfterBriefNetworkInterruption()
    {
        // Arrange
        string topic = await kafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-reconnect-producer")
            .WithAcks(Acks.All)
            .WithDeliveryTimeout(TimeSpan.FromSeconds(30))
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce before partition
        RecordMetadata preResult = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "pre-key",
            Value = "pre-value"
        }, CancellationToken.None);
        await Assert.That(preResult.Offset).IsGreaterThanOrEqualTo(0);

        // Act: brief network interruption (3 seconds)
        await kafka.PauseAsync();

        try
        {
            // Brief 3s pause - shorter than the 5s request timeout
            await Task.Delay(TimeSpan.FromSeconds(3));
            await kafka.UnpauseAsync();

            // Allow time for TCP connection re-establishment
            await Task.Delay(TimeSpan.FromSeconds(2));

            // Produce again - should succeed after reconnection
            RecordMetadata postResult = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "post-key",
                Value = "post-value"
            }, CancellationToken.None);
            await Assert.That(postResult.Topic).IsEqualTo(topic);
            await Assert.That(postResult.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            await kafka.TryUnpauseAsync();
        }

        // Verify data integrity: consume both messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-reconnect-consumer")
            .WithGroupId($"reconnect-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var consumed = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add(msg.Value!);
            if (consumed.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(consumed).Contains("pre-value");
        await Assert.That(consumed).Contains("post-value");
    }

    [Test]
    public async Task MetadataRefresh_DiscoversNewTopic_AfterNetworkRecovery()
    {
        // Arrange: produce to topic1 to establish connection and cache metadata
        string topic1 = await kafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-metadata-refresh-producer")
            .WithAcks(Acks.All)
            .WithDeliveryTimeout(TimeSpan.FromSeconds(30))
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithMetadataMaxAge(TimeSpan.FromSeconds(3))
            .WithMaxBlock(TimeSpan.FromSeconds(15))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata result1 = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic1,
            Key = "t1-key",
            Value = "t1-value"
        }, CancellationToken.None);
        await Assert.That(result1.Offset).IsGreaterThanOrEqualTo(0);

        // Act: network interruption
        await kafka.PauseAsync();

        try
        {
            // Wait 5s to ensure partition is visible to the client
            await Task.Delay(TimeSpan.FromSeconds(5));
            await kafka.UnpauseAsync();

            // Wait 5s: 3s for metadata max age expiry + 2s for refresh to complete
            await Task.Delay(TimeSpan.FromSeconds(5));

            // Create a new topic after recovery
            string topic2 = await kafka.CreateTestTopicAsync();

            // Assert: producer should discover and produce to the new topic
            RecordMetadata result2 = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic2,
                Key = "t2-key",
                Value = "t2-value"
            }, CancellationToken.None);

            await Assert.That(result2.Topic).IsEqualTo(topic2);
            await Assert.That(result2.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            await kafka.TryUnpauseAsync();
        }
    }
}
