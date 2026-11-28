using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerGroupLivenessTests
{
    [Test]
    public async Task ManualAssignmentWithConfiguredGroup_DoesNotReportGroupParticipation()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.Assign(new TopicPartition("test-topic", 0));

        ConsumerGroupLiveness liveness = ((IConsumerGroupLiveness)consumer).GroupLiveness;

        await Assert.That(liveness.HasConsumerGroup).IsFalse();
        await Assert.That(liveness.IsJoined).IsFalse();
    }

    [Test]
    public async Task SubscriptionWithConfiguredGroup_ReportsGroupParticipation()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.Subscribe("test-topic");

        ConsumerGroupLiveness liveness = ((IConsumerGroupLiveness)consumer).GroupLiveness;

        await Assert.That(liveness.HasConsumerGroup).IsTrue();
        await Assert.That(liveness.IsJoined).IsFalse();
    }

    [Test]
    public async Task TopicFilterSubscriptionWithConfiguredGroup_ReportsGroupParticipation()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.Subscribe(static _ => true);

        ConsumerGroupLiveness liveness = ((IConsumerGroupLiveness)consumer).GroupLiveness;

        await Assert.That(liveness.HasConsumerGroup).IsTrue();
        await Assert.That(liveness.IsJoined).IsFalse();
    }

    private static KafkaConsumer<string, string> CreateConsumer()
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "liveness-test-consumer",
                GroupId = "liveness-test-group"
            },
            Serializers.String,
            Serializers.String);
    }
}
