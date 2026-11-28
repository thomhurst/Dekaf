using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit;

public sealed class KafkaFactoryTests
{
    [Test]
    public async Task CreateProducer_ReturnsBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task CreateProducer_BuilderCanBuildProducer()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(producer).IsAssignableTo<IKafkaProducer<string, string>>();
    }

    [Test]
    public async Task CreateProducer_BuilderCanBuildTopicProducer()
    {
        await using ITopicProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .BuildForTopic("my-topic");

        await Assert.That(producer).IsAssignableTo<ITopicProducer<string, string>>();
        await Assert.That(producer.Topic).IsEqualTo("my-topic");
    }

    [Test]
    public async Task CreateConsumer_ReturnsBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task CreateConsumer_BuilderCanBuildConsumerWithSubscription()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("my-group")
            .SubscribeTo("topic-a", "topic-b")
            .Build();

        await Assert.That(consumer).IsAssignableTo<IKafkaConsumer<string, string>>();
        await Assert.That(consumer.Subscription).Contains("topic-a");
        await Assert.That(consumer.Subscription).Contains("topic-b");
    }

    [Test]
    public async Task CreateShareConsumer_ReturnsBuilder()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task CreateShareConsumer_BuilderCanBuildShareConsumer()
    {
        await using IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("my-group")
            .SubscribeTo("topic-a")
            .Build();

        await Assert.That(consumer).IsAssignableTo<IKafkaShareConsumer<string, string>>();
    }

    [Test]
    public async Task CreateShareConsumer_BuilderConfiguresKip1206Options()
    {
        await using IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("my-group")
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .WithShareAcquireMode(ShareAcquireMode.RecordLimit)
            .Build();

        ShareConsumerOptions options = GetPrivateField<ShareConsumerOptions>(consumer, "_options");

        await Assert.That(options.AcknowledgementMode).IsEqualTo(ShareAcknowledgementMode.Explicit);
        await Assert.That(options.ShareAcquireMode).IsEqualTo(ShareAcquireMode.RecordLimit);
    }

    [Test]
    public async Task CreateAdminClient_ReturnsBuilder()
    {
        AdminClientBuilder builder = Kafka.CreateAdminClient();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task CreateAdminClient_BuilderCanBuildAdminClient()
    {
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(admin).IsAssignableTo<IAdminClient>();
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        return (T)field!.GetValue(target)!;
    }
}
