using Dekaf.Producer;

namespace Dekaf.Tests.Integration.NetworkPartition;

/// <summary>
/// Tests verifying producer behavior during network partitions.
/// Uses Docker pause/unpause to simulate network failures.
/// </summary>
[Category("NetworkPartition")]
[NotInParallel("NetworkPartitionKafkaContainer")]
[ClassDataSource<NetworkPartitionKafkaContainer>(Shared = SharedType.PerTestSession)]
public class ProducerNetworkPartitionTests(NetworkPartitionKafkaContainer kafka)
{
    [Test]
    public async Task Producer_RetriesAndSucceeds_AfterNetworkPartitionHeals()
    {
        // Arrange: short request timeout so failure is detected quickly
        string topic = await kafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-partition-retry")
            .WithAcks(Acks.All)
            .WithDeliveryTimeout(TimeSpan.FromSeconds(30))
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warmup: establish connection and cache metadata
        RecordMetadata warmup = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "warmup",
            Value = "warmup"
        }, CancellationToken.None);
        await Assert.That(warmup.Offset).IsGreaterThanOrEqualTo(0);

        // Act: pause container to simulate network partition
        await kafka.PauseAsync();

        try
        {
            // Start producing during partition - will block/retry until connection is restored
            Task<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "partition-key",
                Value = "partition-value"
            }, CancellationToken.None).AsTask();

            // Wait 6s to exceed the 5s request timeout, triggering retry logic
            await Task.Delay(TimeSpan.FromSeconds(6));
            await kafka.UnpauseAsync();

            // Assert: produce should eventually succeed after recovery
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            RecordMetadata result = await produceTask.WaitAsync(cts.Token);
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            await kafka.TryUnpauseAsync();
        }
    }

    [Test]
    public async Task Producer_DeliveryTimeout_FiresWhenPartitioned()
    {
        // Arrange: very short delivery timeout that will expire during partition
        string topic = await kafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-partition-timeout")
            .WithAcks(Acks.All)
            .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warmup: establish connection
        RecordMetadata warmup = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "warmup",
            Value = "warmup"
        }, CancellationToken.None);
        await Assert.That(warmup.Offset).IsGreaterThanOrEqualTo(0);

        // Act: pause container and do NOT unpause - delivery timeout should fire
        await kafka.PauseAsync();

        try
        {
            // This should throw once delivery timeout expires
            Exception? exception = await Assert.ThrowsAsync<Exception>(async () =>
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "timeout-key",
                    Value = "timeout-value"
                }, CancellationToken.None);
            });

            // Assert: should be a timeout or produce exception
            await Assert.That(exception).IsNotNull();
            bool isExpectedException = exception is TimeoutException
                or Errors.ProduceException
                or Errors.KafkaException;

            await Assert.That(isExpectedException).IsTrue()
                .Because($"Expected TimeoutException or ProduceException but got {exception!.GetType().Name}: {exception.Message}");
        }
        finally
        {
            await kafka.TryUnpauseAsync();
        }
    }
}
