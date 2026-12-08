using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
public sealed class TakeDeliveryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(1)]
    [Arguments(1000)]
    [Timeout(120_000)]
    public async Task Take_NextRunContinuesAfterLastRecord(int queuedMinMessages, CancellationToken cancellationToken)
    {
        string topic = await CreateTopicWithRecordsAsync(9, cancellationToken);
        string group = $"take-{Guid.NewGuid():N}";
        var offsets = new List<long>();

        // The third run takes the last available records, so waiting for another one would time out.
        for (int run = 0; run < 3; run++)
        {
            await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(topic, group, queuedMinMessages, cancellationToken);
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken).Take(3))
            {
                offsets.Add(record.Offset);
            }

            await consumer.CloseAsync(cancellationToken);
        }

        await Assert.That(offsets.SequenceEqual(Enumerable.Range(0, 9).Select(static offset => (long)offset))).IsTrue();
    }

    [Test]
    [Timeout(120_000)]
    public async Task Take_FailureOnLastRecord_NextRunReadsItAgain(CancellationToken cancellationToken)
    {
        string topic = await CreateTopicWithRecordsAsync(5, cancellationToken);
        string group = $"take-failure-{Guid.NewGuid():N}";
        await using (IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(topic, group, 1000, cancellationToken))
        {
            await Assert.That(async () =>
            {
                await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken).Take(3))
                {
                    if (record.Offset == 2)
                    {
                        throw new InvalidOperationException("processing failed");
                    }
                }
            }).Throws<InvalidOperationException>();
            await consumer.CloseAsync(cancellationToken);
        }

        await using IKafkaConsumer<string, string> restart = await CreateConsumerAsync(topic, group, 1000, cancellationToken);
        ConsumeResult<string, string>? replayed = await restart.ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(replayed!.Value.Offset).IsEqualTo(2L);
    }

    private async Task<string> CreateTopicWithRecordsAsync(int count, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync(topic, "key", $"value-{i}", cancellationToken);
        }

        return topic;
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(
        string topic, string group, int queuedMinMessages, CancellationToken cancellationToken)
    {
        return await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(queuedMinMessages)
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);
    }
}
