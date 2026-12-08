using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
public sealed class TakeWhileDeliveryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const string Marker = "STOP";

    [Test]
    [Arguments(false, false, "")]
    [Arguments(true, false, "c,d")]
    [Arguments(false, true, "c,d")]
    [Timeout(120_000)]
    public async Task TakeWhile_SecondRun_ReadsMarkerAgainUnlessCommitted(
        bool commitAfterLoop, bool atMostOnce, string expectedSecondRun, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"take-while-{Guid.NewGuid():N}";
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync(cancellationToken))
        {
            foreach (string value in new[] { "a", "b", Marker, "c", "d", Marker })
            {
                await producer.ProduceAsync(topic, "key", value, cancellationToken);
            }
        }

        string firstRun = await RunAsync(topic, group, commitAfterLoop, atMostOnce, cancellationToken);
        string secondRun = await RunAsync(topic, group, commitAfterLoop, atMostOnce, cancellationToken);

        await Assert.That(firstRun).IsEqualTo("a,b");
        await Assert.That(secondRun).IsEqualTo(expectedSecondRun);
    }

    private async Task<string> RunAsync(
        string topic, string group, bool commitAfterLoop, bool atMostOnce, CancellationToken cancellationToken)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic);
        if (atMostOnce)
        {
            builder.WithAtMostOnceProcessing();
        }

        await using IKafkaConsumer<string, string> consumer = await builder.BuildAsync(cancellationToken);
        var values = new List<string>();

        // Passing the token selects Dekaf's TakeWhile instead of the System.Linq method.
        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken)
                           .TakeWhile(static record => record.Value != Marker, cancellationToken))
        {
            values.Add(record.Value);
        }

        if (commitAfterLoop)
        {
            await consumer.CommitAsync(cancellationToken);
        }

        await consumer.CloseAsync(cancellationToken);
        return string.Join(',', values);
    }
}
